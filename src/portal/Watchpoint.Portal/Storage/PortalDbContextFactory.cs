using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Watchpoint.Portal.Storage;

/// <summary>For <c>dotnet ef migrations add</c> only; it needs no database.</summary>
internal sealed class PortalDbContextFactory : IDesignTimeDbContextFactory<PortalDbContext>
{
    public PortalDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<PortalDbContext>();
        PortalDbContext.Configure(options, "Host=localhost");
        return new PortalDbContext(options.Options);
    }
}
