using MediCare.Data;
using MediCare.Utilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace MediCare.Configuration;

public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>();

        if (args.Contains("--offline-migrations", StringComparer.Ordinal))
        {
            // Metadata-only tooling uses a fixed server version and no application credentials.
            MySqlContextOptions.Configure(options,
                "Server=127.0.0.1;Port=1;Database=metadata_only;User=metadata_only;Pooling=false",
                new MySqlServerVersion(new Version(8, 0, 36)));
            return new AppDbContext(options.Options);
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ApplicationName = typeof(DesignTimeDbContextFactory).Assembly.GetName().Name,
            ContentRootPath = ApplicationPaths.DefaultContentRoot()
        });
        var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException(
                "Database connection string is missing. Configure User Secrets or environment variables.");

        MySqlContextOptions.Configure(options, connectionString);
        return new AppDbContext(options.Options);
    }
}
