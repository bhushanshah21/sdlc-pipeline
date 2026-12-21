using Factory.Orchestrator.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Factory.Tests.Infrastructure;

/// <summary>
/// EF Core on SQLite: a real relational provider (constraints, transactions, concurrency tokens) without a SQL Server.
/// Each factory owns a temporary database file in WAL mode and every DbContext gets its own connection, so the
/// background workers, the curator and the test thread can use the database at the same time, as they do with
/// SQL Server. (One shared in-memory connection is not thread-safe and made the dashboard tests flaky.)
/// </summary>
public sealed class SqliteDbContextFactory : IDbContextFactory<FactoryDbContext>, IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"factory-tests-{Guid.NewGuid():N}.db");
    private readonly DbContextOptions<FactoryDbContext> _options;

    public SqliteDbContextFactory()
    {
        var connection = new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false, DefaultTimeout = 30 }.ToString();
        _options = new DbContextOptionsBuilder<FactoryDbContext>().UseSqlite(connection).Options;
        using var db = new FactoryDbContext(_options);
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
    }

    public DbContextOptions<FactoryDbContext> Options => _options;

    public FactoryDbContext CreateDbContext() => new(_options);

    public void Dispose()
    {
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
                // A worker may still hold the file for a moment; it is in the temp folder.
            }
        }
    }
}
