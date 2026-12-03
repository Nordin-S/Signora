using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.EntityFrameworkCore;
using Signora.Core.Data;

namespace Signora.Api.Hosting;

/// <summary>
/// The Data Protection key ring in <c>data_protection_key</c> (database-schema.md §2.10): the
/// container's root is read-only, and a ring lost at every restart would sign everyone out. The
/// interface is synchronous, so each call uses its own scope and DbContext, and blocks on it.
/// </summary>
internal sealed class DataProtectionKeyRepository(IServiceScopeFactory scopes) : IXmlRepository
{
    public IReadOnlyCollection<XElement> GetAllElements()
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SignoraDbContext>();
        return db.DataProtectionKeys
            .AsNoTracking()
            .OrderBy(k => k.CreatedAt).ThenBy(k => k.Id)
            .Select(k => k.Xml)
            .ToList()
            .Select(xml => XElement.Parse(xml))
            .ToList();
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SignoraDbContext>();
        db.DataProtectionKeys.Add(new DataProtectionKey { FriendlyName = friendlyName, Xml = element.ToString(SaveOptions.DisableFormatting) });
        db.SaveChanges();
    }
}

internal static class DataProtectionSetup
{
    /// <summary>Same application name = same ring, so replicas share it. Keys are not encrypted at rest (security.md WEB-8, R11).</summary>
    public static IServiceCollection AddSignoraDataProtection(this IServiceCollection services)
    {
        services.AddSingleton<DataProtectionKeyRepository>();
        services.AddDataProtection().SetApplicationName("Signora");
        services.AddOptions<KeyManagementOptions>()
            .Configure<DataProtectionKeyRepository>((options, repository) => options.XmlRepository = repository);
        return services;
    }
}
