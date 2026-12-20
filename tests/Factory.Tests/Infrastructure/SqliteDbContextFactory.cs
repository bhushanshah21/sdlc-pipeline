using Factory.Orchestrator.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Factory.Tests.Infrastructure;

/// <summary>
/// EF Core on SQLite in-memory: a real relational provider (constraints, transactions, concurrency tokens)
/// without a SQL Server. The connection stays open for the life of the factory so the database survives.
/// </summary>
public sealed class SqliteDbContextFactory : IDbContextFactory<FactoryDbContext>, IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<FactoryDbContext> _options;

    public SqliteDbContextFactory()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<FactoryDbContext>().UseSqlite(_connection).Options;
        using var db = new FactoryDbContext(_options);
        db.Database.EnsureCreated();
    }

    public DbContextOptions<FactoryDbContext> Options => _options;

    public FactoryDbContext CreateDbContext() => new(_options);

    public void Dispose() => _connection.Dispose();
}
