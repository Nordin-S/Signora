namespace Signora.Core.Auth;

/// <summary>
/// Claims the API puts on its principals: the management session (api-spec.md §3) and the device
/// access token (sync-protocol.md §3). The audit actor is read from them.
/// </summary>
public static class SignoraClaimTypes
{
    public const string UserId = "signora:user_id";
    public const string DeviceId = "signora:device_id";
    public const string OrganizationId = "signora:organization_id";

    /// <summary><c>"true"</c> for <c>app_user.is_platform_admin</c>; absent otherwise.</summary>
    public const string PlatformAdmin = "signora:platform_admin";
}
