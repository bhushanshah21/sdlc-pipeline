using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Factory.Orchestrator.Persistence;

/// <summary>
/// Used only by the dotnet-ef tool (migrations add / database update / migrations script).
/// Reads the connection from FACTORY_DB_CONNECTION, falling back to the docker-compose SQL Server.
/// </summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<FactoryDbContext>
{
    public const string DefaultConnection =
        "Server=localhost,1433;Database=EnterpriseFactory;User Id=sa;Password=Factory_Dev_Passw0rd!;TrustServerCertificate=True;Encrypt=True";

    public FactoryDbContext CreateDbContext(string[] args)
    {
        var connection = Environment.GetEnvironmentVariable("FACTORY_DB_CONNECTION");
        var options = new DbContextOptionsBuilder<FactoryDbContext>()
            .UseSqlServer(string.IsNullOrWhiteSpace(connection) ? DefaultConnection : connection,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "factory"))
            .Options;
        return new FactoryDbContext(options);
    }
}
