using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace NutriPath.Api.Data;

/// <summary>
/// Used only by the EF Core tools (migrations, bundles). It needs nothing but a connection string,
/// so migration bundles can be built in Docker without the app's secrets. The connection string
/// comes from the usual places: user secrets in development, then ConnectionStrings__Default.
/// A bundle is given the real connection string when it runs (--connection).
/// </summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<NutriPathDbContext>
{
    public NutriPathDbContext CreateDbContext(string[] args)
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(Directory.GetCurrentDirectory())
            .AddJsonFile("appsettings.json", optional: true)
            .AddUserSecrets<DesignTimeDbContextFactory>(optional: true)
            .AddEnvironmentVariables()
            .Build();
        var connection = configuration.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(connection))
            connection = "Host=localhost;Database=nutripath_design_time"; // never opened while building a bundle
        return new NutriPathDbContext(new DbContextOptionsBuilder<NutriPathDbContext>().UseNpgsql(connection).Options);
    }
}
