using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace RoleStage.Data.SqlServer;

public static class SqlServerSetup
{
    /// <summary>以 SQL Server 設定 <see cref="RoleStageDb"/>，遷移放在這個組件。</summary>
    public static DbContextOptionsBuilder UseRoleStageSqlServer(this DbContextOptionsBuilder o, string connectionString)
        => o.UseSqlServer(connectionString, x =>
        {
            x.MigrationsAssembly(typeof(SqlServerSetup).Assembly.GetName().Name);
            x.EnableRetryOnFailure(3);
        });

    /// <summary>沒有 LocalDB 的平台（Linux、macOS、Docker）傳回 false。</summary>
    public static bool LocalDbAvailable => OperatingSystem.IsWindows();

    public const string LocalDbConnectionString =
        "Server=(localdb)\\MSSQLLocalDB;Database=RoleStage;Integrated Security=true;TrustServerCertificate=True";
}

/// <summary>給 dotnet ef 產生遷移用。</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<RoleStageDb>
{
    public RoleStageDb CreateDbContext(string[] args)
    {
        var cs = Environment.GetEnvironmentVariable("ROLESTAGE_DESIGN_DB") ?? SqlServerSetup.LocalDbConnectionString;
        var builder = new DbContextOptionsBuilder<RoleStageDb>();
        builder.UseRoleStageSqlServer(cs);
        return new RoleStageDb(builder.Options);
    }
}
