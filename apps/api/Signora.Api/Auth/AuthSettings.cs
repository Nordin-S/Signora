namespace Signora.Api.Auth;

/// <summary>
/// OIDC client settings (infrastructure.md §7). <c>Oidc:Authority</c>, <c>Oidc:ClientId</c> and
/// <c>Signora:PublicAppUrl</c> are always required. The client secret is read from
/// <c>Oidc:ClientSecretFile</c>, required outside Development; in Development, without one, the
/// dashboard is a public client (PKCE only).
/// </summary>
internal sealed record AuthSettings(string Authority, string ClientId, string? ClientSecret, string PublicAppUrl)
{
    public static AuthSettings From(IConfiguration configuration, IHostEnvironment environment)
    {
        var development = environment.IsDevelopment();
        var secretFile = configuration["Oidc:ClientSecretFile"];
        if (string.IsNullOrEmpty(secretFile) && !development)
        {
            throw new InvalidOperationException("Oidc:ClientSecretFile must be set outside Development.");
        }

        var publicAppUrl = Required(configuration, "Signora:PublicAppUrl").TrimEnd('/');
        if (!Uri.TryCreate(publicAppUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && !(development && uri.Scheme == Uri.UriSchemeHttp)))
        {
            throw new InvalidOperationException("Signora:PublicAppUrl must be an absolute https URL (http only in Development).");
        }

        return new AuthSettings(
            Required(configuration, "Oidc:Authority"),
            Required(configuration, "Oidc:ClientId"),
            // Secret files usually end with a newline.
            string.IsNullOrEmpty(secretFile) ? null : File.ReadAllText(secretFile).TrimEnd('\r', '\n'),
            publicAppUrl);
    }

    private static string Required(IConfiguration configuration, string key) =>
        configuration[key] is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"{key} is not configured.");
}
