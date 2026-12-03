using Microsoft.EntityFrameworkCore;
using Signora.Core.Devices;
using Signora.Testing;

namespace Signora.Core.Tests.Devices;

/// <summary>database-schema.md §5: the derived status, computed in the query.</summary>
public sealed class DeviceStatusProjectionTests(PostgresFixture postgres)
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly DeviceStatusThresholds Thresholds = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, DeviceStatus> Cases => new()
    {
        { "never claimed", DeviceStatus.Pending },
        { "revoked", DeviceStatus.Revoked },
        { "revoked while online", DeviceStatus.Revoked },
        { "no check-in yet", DeviceStatus.Offline },
        { "seen 91 s ago", DeviceStatus.Offline },
        { "seen 89 s ago", DeviceStatus.Online },
        { "sync failed", DeviceStatus.Degraded },
        { "fallback", DeviceStatus.Degraded },
        { "player error", DeviceStatus.Degraded },
        { "playback error 9 min ago", DeviceStatus.Degraded },
        { "playback error 11 min ago", DeviceStatus.Online },
        { "display disconnected", DeviceStatus.Degraded },
        { "display unknown", DeviceStatus.Online },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Status_follows_the_device_and_its_reported_state(string scenario, DeviceStatus expected)
    {
        var tenant = await postgres.TenantAsync();
        var device = new Device { Name = "Screen", ActivatedAt = Now.AddDays(-1) };
        DeviceState? state = new DeviceState { DeviceId = device.Id, LastSeenAt = Now.AddSeconds(-10), PlayerStatus = PlayerStatus.Playing, DisplayConnected = true };
        switch (scenario)
        {
            case "never claimed": device.ActivatedAt = null; state = null; break;
            case "revoked": device.RevokedAt = Now.AddHours(-1); state = null; break;
            case "revoked while online": device.RevokedAt = Now.AddSeconds(-5); break;
            case "no check-in yet": state = null; break;
            case "seen 91 s ago": state.LastSeenAt = Now.AddSeconds(-91); break;
            case "seen 89 s ago": state.LastSeenAt = Now.AddSeconds(-89); break;
            case "sync failed": state.SyncState = SyncState.Failed; break;
            case "fallback": state.PlayerStatus = PlayerStatus.Fallback; break;
            case "player error": state.PlayerStatus = PlayerStatus.Error; break;
            case "playback error 9 min ago": state.LastPlaybackErrorAt = Now.AddMinutes(-9); break;
            case "playback error 11 min ago": state.LastPlaybackErrorAt = Now.AddMinutes(-11); break;
            case "display disconnected": state.DisplayConnected = false; break;
            case "display unknown": state.DisplayConnected = null; break;
        }

        await using (var db = postgres.CreateContext(tenant.Organization.Id))
        {
            db.Devices.Add(device);
            if (state is not null)
            {
                db.DeviceStates.Add(state);
            }

            await db.SaveChangesAsync(Ct);
        }

        await using var read = postgres.CreateContext(tenant.Organization.Id);
        var row = await read.DevicesWithStatus(Now, Thresholds).SingleAsync(r => r.Device.Id == device.Id, Ct);
        Assert.Equal(expected, row.Status);
        // The status filter runs in the database too.
        Assert.True(await read.DevicesWithStatus(Now, Thresholds).AnyAsync(r => r.Device.Id == device.Id && r.Status == expected, Ct));
    }
}
