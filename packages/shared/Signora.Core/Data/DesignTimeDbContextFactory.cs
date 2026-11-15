using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Signora.Core.Data;

/// <summary>
/// For <c>dotnet ef</c>. <c>migrations add</c> needs no database; commands that do take
/// <c>--connection</c> (as signora_owner, which owns the schema).
/// </summary>
internal sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<SignoraDbContext>
{
    public SignoraDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<SignoraDbContext>();
        DatabaseSetup.Configure(options, "Host=localhost;Database=signora;Username=signora_owner", new TimestampInterceptor(TimeProvider.System));
        return new SignoraDbContext(options.Options, new Tenancy.TenantContext());
    }
}
