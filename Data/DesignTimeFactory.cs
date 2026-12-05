using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.AspNetCore.Identity;

namespace SimpleBudget.Data;

public class DesignTimeFactory : IDesignTimeDbContextFactory<ApplicationDbContext>
{
    private static readonly IServiceProvider IdentityOptions = new ServiceCollection().AddOptions()
        .Configure<IdentityOptions>(o => { o.Stores.SchemaVersion = IdentitySchemaVersions.Version3; o.Stores.MaxLengthForKeys = 128; }).BuildServiceProvider();
    public static DbContextOptions<ApplicationDbContext> Options(string connection) => new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseApplicationServiceProvider(IdentityOptions).UseNpgsql(connection).Options;
    public ApplicationDbContext CreateDbContext(string[] args) => new(Options(Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
            ?? "Host=localhost;Database=simplebudget;Username=simplebudget;Password=configure-me"));
}
