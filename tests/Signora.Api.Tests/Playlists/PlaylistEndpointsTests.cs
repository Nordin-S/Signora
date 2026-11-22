using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Signora.Core.Advertisements;
using Signora.Core.Data;
using Signora.Core.Deployments;
using Signora.Core.Media;
using Signora.Core.Organizations;
using Signora.Core.Playlists;
using Signora.Testing;

namespace Signora.Api.Tests.Playlists;

/// <summary>api-spec.md §4.5: playlists in the management API, and the guards of database-schema.md §4.2.</summary>
public sealed class PlaylistEndpointsTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- Create and read

    [Fact]
    public async Task An_editor_creates_a_playlist_with_effective_durations_and_warnings()
    {
        await using var api = await Api.StartAsync(postgres);
        var image = await api.AdvertisementAsync(MediaKind.Image, durationSeconds: 15);
        var video = await api.AdvertisementAsync(MediaKind.Video, videoRenditionMs: 20_001);
        var disabled = await api.AdvertisementAsync(MediaKind.Image, durationSeconds: 8, enabled: false);

        using var response = await api.SendAsync(HttpMethod.Post, "/playlists", new
        {
            name = "  Reception ",
            items = new object[]
            {
                new { advertisementId = image, durationSecondsOverride = (int?)null },
                new { advertisementId = video },
                new { advertisementId = image, durationSecondsOverride = 20 },
                new { advertisementId = disabled },
            },
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Matches("^\"[0-9]+\"$", response.Headers.ETag?.Tag);
        var playlist = await ReadAsync(response);
        var id = playlist.GetProperty("id").GetGuid();
        Assert.Equal($"/api/v1/playlists/{id}", response.Headers.Location?.ToString());
        Assert.Equal("Reception", playlist.GetProperty("name").GetString());
        var items = playlist.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal([0, 1, 2, 3], items.Select(i => i.GetProperty("position").GetInt32()));
        // Images: override, else the advertisement's; videos: the rendition's length rounded up.
        Assert.Equal([15, 21, 20, 8], items.Select(i => i.GetProperty("effectiveDurationSeconds").GetInt32()));
        Assert.Equal(JsonValueKind.Null, items[0].GetProperty("durationSecondsOverride").ValueKind);
        Assert.Equal(20, items[2].GetProperty("durationSecondsOverride").GetInt32());
        Assert.Equal(["image", "video", "image", "image"], items.Select(i => i.GetProperty("advertisement").GetProperty("kind").GetString()));
        Assert.Equal(64, playlist.GetProperty("totalDurationSeconds").GetInt32());
        var warning = Assert.Single(playlist.GetProperty("warnings").EnumerateArray());
        Assert.Equal("advertisement_disabled", warning.GetProperty("code").GetString());
        Assert.Equal(items[3].GetProperty("id").GetGuid(), warning.GetProperty("itemId").GetGuid());
        Assert.Empty(playlist.GetProperty("usedByCampaigns").EnumerateArray());

        await using var db = api.Db();
        Assert.Equal(api.Tenant.User.Id, (await db.Playlists.SingleAsync(p => p.Id == id, Ct)).CreatedBy);
        Assert.Equal(["playlist.created"], await db.AuditLog.Where(a => a.TargetId == id).Select(a => a.Action).ToListAsync(Ct));
    }

    [Fact]
    public async Task The_detail_has_a_stable_etag_and_lists_the_campaigns_that_use_the_playlist()
    {
        await using var api = await Api.StartAsync(postgres);
        var playlist = await api.CreatePlaylistAsync("Lobby");
        await using (var db = api.Db())
        {
            db.Campaigns.Add(new Campaign { Name = "Spring", PlaylistId = playlist });
            await db.SaveChangesAsync(Ct);
        }

        using var first = await api.SendAsync(HttpMethod.Get, $"/playlists/{playlist}");
        using var again = await api.SendAsync(HttpMethod.Get, $"/playlists/{playlist}");

        Assert.Equal(first.Headers.ETag, again.Headers.ETag);
        var campaign = Assert.Single((await ReadAsync(first)).GetProperty("usedByCampaigns").EnumerateArray());
        Assert.Equal("Spring", campaign.GetProperty("name").GetString());
    }

    [Fact]
    public async Task The_list_has_item_counts_and_total_durations_sorted_by_name_with_a_cursor()
    {
        await using var api = await Api.StartAsync(postgres);
        var image = await api.AdvertisementAsync(MediaKind.Image, durationSeconds: 15);
        var video = await api.AdvertisementAsync(MediaKind.Video, videoRenditionMs: 9_000);
        await api.CreatePlaylistAsync("B", image, video);
        await api.CreatePlaylistAsync("A");
        await api.CreatePlaylistAsync("C", image);

        using var response = await api.SendAsync(HttpMethod.Get, "/playlists?limit=2");
        var page = await ReadAsync(response);
        var items = page.GetProperty("items").EnumerateArray().ToList();

        Assert.Equal(["A", "B"], items.Select(i => i.GetProperty("name").GetString()));
        Assert.Equal([0, 2], items.Select(i => i.GetProperty("itemCount").GetInt32()));
        Assert.Equal([0, 24], items.Select(i => i.GetProperty("totalDurationSeconds").GetInt32()));
        var cursor = page.GetProperty("nextCursor").GetString();
        using var next = await api.SendAsync(HttpMethod.Get, $"/playlists?limit=2&cursor={Uri.EscapeDataString(cursor!)}");
        var rest = await ReadAsync(next);
        Assert.Equal(["C"], rest.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()));
        Assert.Equal(JsonValueKind.Null, rest.GetProperty("nextCursor").ValueKind);

        using var bad = await api.SendAsync(HttpMethod.Get, "/playlists?limit=0&cursor=x");
        var problem = await AssertInvalidAsync(bad, "limit");
        Assert.True(problem.GetProperty("errors").TryGetProperty("cursor", out _));
    }

    [Fact]
    public async Task A_viewer_reads_but_cannot_write()
    {
        await using var api = await Api.StartAsync(postgres, Role.Viewer);
        var playlist = await api.SeedPlaylistAsync();

        using var list = await api.SendAsync(HttpMethod.Get, "/playlists");
        using var get = await api.SendAsync(HttpMethod.Get, $"/playlists/{playlist}");
        using var create = await api.SendAsync(HttpMethod.Post, "/playlists", new { name = "X", items = Array.Empty<object>() });
        using var put = await api.SendAsync(HttpMethod.Put, $"/playlists/{playlist}", new { name = "X", items = Array.Empty<object>() }, r => r.Headers.IfMatch.ParseAdd("\"1\""));
        using var delete = await api.SendAsync(HttpMethod.Delete, $"/playlists/{playlist}");

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK], [list.StatusCode, get.StatusCode]);
        Assert.All([create, put, delete], r => Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode));
    }

    // ---- PUT

    [Fact]
    public async Task Put_replaces_name_and_items_keeps_ids_and_rewrites_positions_from_zero()
    {
        await using var api = await Api.StartAsync(postgres);
        var a = await api.AdvertisementAsync(MediaKind.Image, durationSeconds: 10);
        var b = await api.AdvertisementAsync(MediaKind.Image, durationSeconds: 5);
        var playlist = await api.CreatePlaylistAsync("Old", a, b, a);
        var before = await api.GetAsync(playlist);
        var ids = before.Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToList();

        // Swap the first two, drop the third, add a new one.
        using var response = await api.SendAsync(HttpMethod.Put, $"/playlists/{playlist}", new
        {
            name = "New",
            items = new object[]
            {
                new { id = ids[1], advertisementId = b },
                new { id = ids[0], advertisementId = a, durationSecondsOverride = 30 },
                new { advertisementId = b },
            },
        }, r => r.Headers.IfMatch.ParseAdd(before.ETag));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotEqual(before.ETag, response.Headers.ETag?.Tag);
        var after = await ReadAsync(response);
        Assert.Equal("New", after.GetProperty("name").GetString());
        var items = after.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal([0, 1, 2], items.Select(i => i.GetProperty("position").GetInt32()));
        Assert.Equal([ids[1], ids[0]], items.Take(2).Select(i => i.GetProperty("id").GetGuid()));
        Assert.DoesNotContain(ids[2], items.Select(i => i.GetProperty("id").GetGuid()));
        Assert.Equal([5, 30, 5], items.Select(i => i.GetProperty("effectiveDurationSeconds").GetInt32()));

        await using var db = api.Db();
        Assert.Equal([0, 1, 2], await db.PlaylistItems.Where(i => i.PlaylistId == playlist).OrderBy(i => i.Position).Select(i => i.Position).ToListAsync(Ct));
        Assert.True(await db.AuditLog.AnyAsync(x => x.TargetId == playlist && x.Action == "playlist.updated", Ct));
        // The ETag the GET now sends is the one the PUT returned.
        Assert.Equal(response.Headers.ETag?.Tag, (await api.GetAsync(playlist)).ETag);
    }

    [Fact]
    public async Task Put_with_only_item_changes_still_changes_the_etag()
    {
        await using var api = await Api.StartAsync(postgres);
        var a = await api.AdvertisementAsync(MediaKind.Image, durationSeconds: 10);
        var playlist = await api.CreatePlaylistAsync("Same", a);
        var before = await api.GetAsync(playlist);

        using var response = await api.SendAsync(HttpMethod.Put, $"/playlists/{playlist}", new { name = "Same", items = Array.Empty<object>() }, r => r.Headers.IfMatch.ParseAdd(before.ETag));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotEqual(before.ETag, response.Headers.ETag?.Tag);
        Assert.Empty((await ReadAsync(response)).GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Put_needs_if_match_and_a_stale_one_is_412()
    {
        await using var api = await Api.StartAsync(postgres);
        var playlist = await api.CreatePlaylistAsync("P");
        var etag = (await api.GetAsync(playlist)).ETag;
        var body = new { name = "Q", items = Array.Empty<object>() };

        using var without = await api.SendAsync(HttpMethod.Put, $"/playlists/{playlist}", body);
        using var first = await api.SendAsync(HttpMethod.Put, $"/playlists/{playlist}", body, r => r.Headers.IfMatch.ParseAdd(etag));
        using var stale = await api.SendAsync(HttpMethod.Put, $"/playlists/{playlist}", new { name = "R", items = Array.Empty<object>() }, r => r.Headers.IfMatch.ParseAdd(etag));
        using var missing = await api.SendAsync(HttpMethod.Put, $"/playlists/{Guid.CreateVersion7()}", body);

        Assert.Equal(HttpStatusCode.PreconditionRequired, without.StatusCode);
        Assert.Equal("precondition_required", (await ReadAsync(without)).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal("precondition_failed", (await ReadAsync(stale)).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("Q", (await api.GetAsync(playlist)).Json.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Put_with_a_blank_if_match_is_428()
    {
        await using var api = await Api.StartAsync(postgres);
        var playlist = await api.CreatePlaylistAsync("P");

        using var empty = await api.SendAsync(HttpMethod.Put, $"/playlists/{playlist}", new { name = "Q", items = Array.Empty<object>() }, r => r.Headers.TryAddWithoutValidation("If-Match", ""));
        using var blank = await api.SendAsync(HttpMethod.Put, $"/playlists/{playlist}", new { name = "Q", items = Array.Empty<object>() }, r => r.Headers.TryAddWithoutValidation("If-Match", " "));

        Assert.Equal(HttpStatusCode.PreconditionRequired, empty.StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionRequired, blank.StatusCode);
        Assert.Equal("P", (await api.GetAsync(playlist)).Json.GetProperty("name").GetString());
    }

    // ---- Validation

    [Fact]
    public async Task A_duration_override_on_a_video_item_is_400()
    {
        await using var api = await Api.StartAsync(postgres);
        var video = await api.AdvertisementAsync(MediaKind.Video, videoRenditionMs: 5_000);

        using var response = await api.SendAsync(HttpMethod.Post, "/playlists", new
        {
            name = "P",
            items = new object[] { new { advertisementId = video, durationSecondsOverride = 5 } },
        });

        await AssertInvalidAsync(response, "items[0].durationSecondsOverride");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3601)]
    public async Task An_override_outside_1_to_3600_is_400(int seconds)
    {
        await using var api = await Api.StartAsync(postgres);
        var image = await api.AdvertisementAsync(MediaKind.Image, durationSeconds: 10);

        using var response = await api.SendAsync(HttpMethod.Post, "/playlists", new
        {
            name = "P",
            items = new object[] { new { advertisementId = image, durationSecondsOverride = seconds } },
        });

        await AssertInvalidAsync(response, "items[0].durationSecondsOverride");
    }

    /// <summary>An advertisement of another organization answers exactly like one that does not exist (database-schema.md §3).</summary>
    [Fact]
    public async Task An_unknown_and_a_foreign_advertisement_are_the_same_400()
    {
        await using var api = await Api.StartAsync(postgres);
        var other = await postgres.TenantAsync(Role.Owner);
        var (_, foreign) = await postgres.PlaylistAsync(other.Organization.Id);

        using var unknown = await api.SendAsync(HttpMethod.Post, "/playlists", new { name = "P", items = new object[] { new { advertisementId = Guid.CreateVersion7() } } });
        using var foreignResponse = await api.SendAsync(HttpMethod.Post, "/playlists", new { name = "P", items = new object[] { new { advertisementId = foreign.Id } } });

        var unknownErrors = (await AssertInvalidAsync(unknown, "items[0].advertisementId")).GetProperty("errors").GetRawText();
        var foreignErrors = (await AssertInvalidAsync(foreignResponse, "items[0].advertisementId")).GetProperty("errors").GetRawText();
        Assert.Equal(unknownErrors, foreignErrors);
    }

    [Theory]
    [InlineData("""{"name": "", "items": []}""", "name")]
    [InlineData("""{"name": "   ", "items": []}""", "name")]
    [InlineData("""{"name": "A\u0000", "items": []}""", "name")]
    [InlineData("""{"name": "A\nB", "items": []}""", "name")]
    [InlineData("""{"items": []}""", "name")]
    [InlineData("""{"name": "A"}""", "items")]
    [InlineData("""{"name": "A", "items": [null]}""", "items[0]")]
    [InlineData("""{"name": "A", "items": [{}]}""", "items[0].advertisementId")]
    [InlineData("""{"name": "A", "items": [{"id": "0193f2a0-0000-7000-8000-000000000000", "advertisementId": "AD"}]}""", "items[0].id")]
    public async Task Invalid_bodies_are_400(string body, string field)
    {
        await using var api = await Api.StartAsync(postgres);
        var ad = await api.AdvertisementAsync(MediaKind.Image, durationSeconds: 10);

        using var response = await api.SendAsync(HttpMethod.Post, "/playlists", Json(body.Replace("AD", ad.ToString(), StringComparison.Ordinal)));

        await AssertInvalidAsync(response, field);
    }

    [Fact]
    public async Task A_name_over_200_characters_is_400_but_200_beyond_the_bmp_are_valid()
    {
        await using var api = await Api.StartAsync(postgres);

        using var tooLong = await api.SendAsync(HttpMethod.Post, "/playlists", new { name = new string('x', 201), items = Array.Empty<object>() });
        var emoji = string.Concat(Enumerable.Repeat("\U0001F600", 200));
        using var fine = await api.SendAsync(HttpMethod.Post, "/playlists", new { name = emoji, items = Array.Empty<object>() });

        await AssertInvalidAsync(tooLong, "name");
        Assert.Equal(HttpStatusCode.Created, fine.StatusCode);
    }

    [Fact]
    public async Task Item_ids_must_belong_to_the_playlist_and_appear_once()
    {
        await using var api = await Api.StartAsync(postgres);
        var ad = await api.AdvertisementAsync(MediaKind.Image, durationSeconds: 10);
        var one = await api.CreatePlaylistAsync("One", ad);
        var two = await api.CreatePlaylistAsync("Two", ad);
        var before = await api.GetAsync(one);
        var oneItem = before.Json.GetProperty("items")[0].GetProperty("id").GetGuid();
        var twoItem = (await api.GetAsync(two)).Json.GetProperty("items")[0].GetProperty("id").GetGuid();

        using var foreignItem = await api.SendAsync(HttpMethod.Put, $"/playlists/{one}", new { name = "One", items = new object[] { new { id = twoItem, advertisementId = ad } } }, r => r.Headers.IfMatch.ParseAdd(before.ETag));
        using var twice = await api.SendAsync(HttpMethod.Put, $"/playlists/{one}", new { name = "One", items = new object[] { new { id = oneItem, advertisementId = ad }, new { id = oneItem, advertisementId = ad } } }, r => r.Headers.IfMatch.ParseAdd(before.ETag));

        await AssertInvalidAsync(foreignItem, "items[0].id");
        await AssertInvalidAsync(twice, "items[1].id");
        // Nothing was written.
        Assert.Equal(before.ETag, (await api.GetAsync(one)).ETag);
    }

    // ---- Deletion guards

    [Fact]
    public async Task Delete_removes_the_playlist_and_its_items_and_is_audited()
    {
        await using var api = await Api.StartAsync(postgres);
        var ad = await api.AdvertisementAsync(MediaKind.Image, durationSeconds: 10);
        var playlist = await api.CreatePlaylistAsync("Gone", ad);

        using var response = await api.SendAsync(HttpMethod.Delete, $"/playlists/{playlist}");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        await using var db = api.Db();
        Assert.False(await db.Playlists.AnyAsync(p => p.Id == playlist, Ct));
        Assert.False(await db.PlaylistItems.AnyAsync(i => i.PlaylistId == playlist, Ct));
        Assert.True(await db.AuditLog.AnyAsync(a => a.TargetId == playlist && a.Action == "playlist.deleted", Ct));
        using var again = await api.SendAsync(HttpMethod.Delete, $"/playlists/{playlist}");
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
    }

    [Fact]
    public async Task Delete_honors_if_match_when_sent()
    {
        await using var api = await Api.StartAsync(postgres);
        var playlist = await api.CreatePlaylistAsync("P");

        using var stale = await api.SendAsync(HttpMethod.Delete, $"/playlists/{playlist}", configure: r => r.Headers.IfMatch.ParseAdd("\"1\""));

        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
    }

    [Fact]
    public async Task A_playlist_used_by_a_campaign_cannot_be_deleted()
    {
        await using var api = await Api.StartAsync(postgres);
        var playlist = await api.CreatePlaylistAsync("Used");
        Guid campaign;
        await using (var db = api.Db())
        {
            var row = new Campaign { Name = "Spring", PlaylistId = playlist };
            db.Campaigns.Add(row);
            await db.SaveChangesAsync(Ct);
            campaign = row.Id;
        }

        using var response = await api.SendAsync(HttpMethod.Delete, $"/playlists/{playlist}");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await ReadAsync(response);
        Assert.Equal("in_use", problem.GetProperty("code").GetString());
        var reference = Assert.Single(problem.GetProperty("references").EnumerateArray());
        Assert.Equal("campaign", reference.GetProperty("type").GetString());
        Assert.Equal(campaign, reference.GetProperty("id").GetGuid());
        await using var check = api.Db();
        Assert.True(await check.Playlists.AnyAsync(p => p.Id == playlist, Ct));
    }

    [Fact]
    public async Task An_advertisement_in_a_playlist_cannot_be_deleted_until_it_is_removed()
    {
        await using var api = await Api.StartAsync(postgres);
        var ad = await api.AdvertisementAsync(MediaKind.Image, durationSeconds: 10);
        var playlist = await api.CreatePlaylistAsync("Uses it", ad, ad);

        using var blocked = await api.SendAsync(HttpMethod.Delete, $"/advertisements/{ad}");

        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        var problem = await ReadAsync(blocked);
        Assert.Equal("in_use", problem.GetProperty("code").GetString());
        var reference = Assert.Single(problem.GetProperty("references").EnumerateArray());
        Assert.Equal("playlist", reference.GetProperty("type").GetString());
        Assert.Equal(playlist, reference.GetProperty("id").GetGuid());

        var etag = (await api.GetAsync(playlist)).ETag;
        using var emptied = await api.SendAsync(HttpMethod.Put, $"/playlists/{playlist}", new { name = "Uses it", items = Array.Empty<object>() }, r => r.Headers.IfMatch.ParseAdd(etag));
        using var allowed = await api.SendAsync(HttpMethod.Delete, $"/advertisements/{ad}");
        Assert.Equal(HttpStatusCode.OK, emptied.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, allowed.StatusCode);
    }

    [Fact]
    public async Task The_media_of_an_advertisement_in_a_playlist_cannot_be_deleted()
    {
        await using var api = await Api.StartAsync(postgres);
        var ad = await api.AdvertisementAsync(MediaKind.Image, durationSeconds: 10);
        await api.CreatePlaylistAsync("Uses it", ad);
        await using var db = api.Db();
        var asset = await db.Advertisements.Where(a => a.Id == ad).Select(a => a.MediaAssetId).SingleAsync(Ct);

        using var response = await api.SendAsync(HttpMethod.Delete, $"/media/{asset}");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("in_use", (await ReadAsync(response)).GetProperty("code").GetString());
    }

    // ---- Image to video swap

    [Fact]
    public async Task An_advertisement_with_an_overridden_playlist_item_cannot_become_a_video()
    {
        await using var api = await Api.StartAsync(postgres);
        var ad = await api.AdvertisementAsync(MediaKind.Image, durationSeconds: 10);
        var video = await api.VideoAssetAsync();
        var playlist = await api.CreatePlaylistWithOverrideAsync("P", ad, 20);

        using var refused = await api.SendAsync(HttpMethod.Patch, $"/advertisements/{ad}", new { mediaAssetId = video, durationSeconds = (int?)null });

        var problem = await AssertInvalidAsync(refused, "mediaAssetId");
        Assert.Contains("Remove the override", problem.GetProperty("errors").GetProperty("mediaAssetId")[0].GetString(), StringComparison.Ordinal);
        await using (var db = api.Db())
        {
            Assert.NotEqual(video, (await db.Advertisements.SingleAsync(a => a.Id == ad, Ct)).MediaAssetId);
        }

        // Without the override the swap goes through, even with the advertisement still in the playlist.
        var etag = (await api.GetAsync(playlist)).ETag;
        using var cleared = await api.SendAsync(HttpMethod.Put, $"/playlists/{playlist}", new { name = "P", items = new object[] { new { advertisementId = ad } } }, r => r.Headers.IfMatch.ParseAdd(etag));
        using var allowed = await api.SendAsync(HttpMethod.Patch, $"/advertisements/{ad}", new { mediaAssetId = video, durationSeconds = (int?)null });
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    /// <summary>A playlist write that holds the share lock and adds an override: the PATCH waits for it, then sees the override.</summary>
    [Fact]
    public async Task A_video_swap_waits_for_a_playlist_write_and_then_sees_its_override()
    {
        await using var api = await Api.StartAsync(postgres);
        var ad = await api.AdvertisementAsync(MediaKind.Image, durationSeconds: 10);
        var video = await api.VideoAssetAsync();
        var playlist = await api.SeedPlaylistAsync();

        await using var writing = api.Db();
        await using var transaction = await writing.Database.BeginTransactionAsync(Ct);
        await writing.Database.ExecuteSqlAsync($"SELECT 1 FROM advertisement WHERE id = {ad} FOR SHARE", Ct);
        writing.PlaylistItems.Add(new PlaylistItem { PlaylistId = playlist, AdvertisementId = ad, Position = 0, DurationSecondsOverride = 15 });
        await writing.SaveChangesAsync(Ct);

        var patch = api.SendAsync(HttpMethod.Patch, $"/advertisements/{ad}", new { mediaAssetId = video, durationSeconds = (int?)null });
        await Task.Delay(500, Ct);
        Assert.False(patch.IsCompleted);
        await transaction.CommitAsync(Ct);

        using var response = await patch;
        await AssertInvalidAsync(response, "mediaAssetId");
    }

    // ---- Concurrency

    /// <summary>
    /// An advertisement delete holds the row lock; a playlist write that wants the advertisement waits
    /// for it, then finds it gone, rather than adding an item the delete never saw (§4.2).
    /// </summary>
    [Fact]
    public async Task A_playlist_write_waits_for_a_concurrent_advertisement_delete_and_then_refuses_it()
    {
        await using var api = await Api.StartAsync(postgres);
        var ad = await api.AdvertisementAsync(MediaKind.Image, durationSeconds: 10);

        await using var deleting = api.Db();
        await using var transaction = await deleting.Database.BeginTransactionAsync(Ct);
        Assert.Equal(1, await deleting.Advertisements.Where(a => a.Id == ad).ExecuteDeleteAsync(Ct));

        var create = api.SendAsync(HttpMethod.Post, "/playlists", new { name = "Racing", items = new object[] { new { advertisementId = ad } } });
        await Task.Delay(500, Ct);
        Assert.False(create.IsCompleted);
        await transaction.CommitAsync(Ct);

        using var response = await create;
        await AssertInvalidAsync(response, "items[0].advertisementId");
    }

    /// <summary>The other way round: a playlist write holds the share lock, so the advertisement delete waits and then sees the item.</summary>
    [Fact]
    public async Task An_advertisement_delete_waits_for_a_playlist_write_and_then_sees_its_item()
    {
        await using var api = await Api.StartAsync(postgres);
        var ad = await api.AdvertisementAsync(MediaKind.Image, durationSeconds: 10);
        var playlist = await api.SeedPlaylistAsync();

        await using var writing = api.Db();
        await using var transaction = await writing.Database.BeginTransactionAsync(Ct);
        // What a playlist write does first: share-lock the advertisement, then insert the item.
        await writing.Database.ExecuteSqlAsync($"SELECT 1 FROM advertisement WHERE id = {ad} FOR SHARE", Ct);
        writing.PlaylistItems.Add(new PlaylistItem { PlaylistId = playlist, AdvertisementId = ad, Position = 0 });
        await writing.SaveChangesAsync(Ct);

        var delete = api.SendAsync(HttpMethod.Delete, $"/advertisements/{ad}");
        await Task.Delay(500, Ct);
        Assert.False(delete.IsCompleted);
        await transaction.CommitAsync(Ct);

        using var response = await delete;
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    private static StringContent Json(string json) => new(json, System.Text.Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<JsonElement> AssertInvalidAsync(HttpResponseMessage response, string field)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await ReadAsync(response);
        Assert.Equal("validation_failed", problem.GetProperty("code").GetString());
        Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _), problem.GetRawText());
        return problem;
    }

    private sealed class Api(WebApplication app, PostgresFixture postgres, SeededTenant tenant) : IAsyncDisposable
    {
        private readonly HttpClient _client = app.GetTestClient();

        public SeededTenant Tenant => tenant;

        public static async Task<Api> StartAsync(PostgresFixture postgres, Role role = Role.Editor)
        {
            var tenant = await postgres.TenantAsync(role);
            var app = await TestApi.StartAsync(connectionString: postgres.AppConnectionString, testAuth: true);
            return new Api(app, postgres, tenant);
        }

        public SignoraDbContext Db() => postgres.CreateContext(tenant.Organization.Id);

        /// <summary>An advertisement of this tenant with its ready asset (and, for a video, a rendition of the given length).</summary>
        public async Task<Guid> AdvertisementAsync(MediaKind kind, int? durationSeconds = null, bool enabled = true, int? videoRenditionMs = null)
        {
            var asset = new MediaAsset
            {
                Kind = kind,
                Name = kind == MediaKind.Video ? "clip.mp4" : "poster.jpg",
                OriginalFilename = kind == MediaKind.Video ? "clip.mp4" : "poster.jpg",
                MimeType = kind == MediaKind.Video ? "video/mp4" : "image/jpeg",
                SizeBytes = 123_456,
                StorageKey = $"originals/{tenant.Organization.Id}/{Guid.CreateVersion7()}",
                Width = 1920,
                Height = 1080,
                DurationMs = kind == MediaKind.Video ? 30_000 : null,
                Status = MediaAssetStatus.Ready,
            };
            var ad = new Advertisement
            {
                Name = "Ad " + Guid.CreateVersion7().ToString("N")[^6..],
                MediaAssetId = asset.Id,
                DurationSeconds = durationSeconds,
                Enabled = enabled,
            };
            await using var db = Db();
            db.AddRange(asset, ad);
            if (kind == MediaKind.Video)
            {
                var checksum = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
                db.MediaRenditions.Add(new MediaRendition
                {
                    MediaAssetId = asset.Id,
                    Profile = RenditionProfile.H264_1080p30,
                    StorageKey = $"renditions/{tenant.Organization.Id}/{checksum}.mp4",
                    ChecksumSha256 = checksum,
                    SizeBytes = 1_000,
                    MimeType = "video/mp4",
                    Width = 1920,
                    Height = 1080,
                    DurationMs = videoRenditionMs,
                });
            }

            await db.SaveChangesAsync(Ct);
            return ad.Id;
        }

        /// <summary>A ready video asset of this tenant, not yet used by an advertisement.</summary>
        public async Task<Guid> VideoAssetAsync()
        {
            var ad = await AdvertisementAsync(MediaKind.Video, videoRenditionMs: 5_000);
            await using var db = Db();
            var asset = await db.Advertisements.Where(a => a.Id == ad).Select(a => a.MediaAssetId).SingleAsync(Ct);
            await db.Advertisements.Where(a => a.Id == ad).ExecuteDeleteAsync(Ct);
            return asset;
        }

        public async Task<Guid> CreatePlaylistWithOverrideAsync(string name, Guid advertisement, int seconds)
        {
            using var response = await SendAsync(HttpMethod.Post, "/playlists", new
            {
                name,
                items = new object[] { new { advertisementId = advertisement, durationSecondsOverride = seconds } },
            });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return (await ReadAsync(response)).GetProperty("id").GetGuid();
        }

        public async Task<Guid> CreatePlaylistAsync(string name, params Guid[] advertisements)
        {
            using var response = await SendAsync(HttpMethod.Post, "/playlists", new
            {
                name,
                items = advertisements.Select(a => new { advertisementId = a }).ToArray(),
            });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return (await ReadAsync(response)).GetProperty("id").GetGuid();
        }

        /// <summary>An empty playlist written directly, for tests whose member may not create one.</summary>
        public async Task<Guid> SeedPlaylistAsync()
        {
            var playlist = new Playlist { Name = "Seeded" };
            await using var db = Db();
            db.Playlists.Add(playlist);
            await db.SaveChangesAsync(Ct);
            return playlist.Id;
        }

        public async Task<(JsonElement Json, string ETag)> GetAsync(Guid playlist)
        {
            using var response = await SendAsync(HttpMethod.Get, $"/playlists/{playlist}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await ReadAsync(response), response.Headers.ETag!.Tag);
        }

        public Task<HttpResponseMessage> SendAsync(
            HttpMethod method,
            string path,
            object? body = null,
            Action<HttpRequestMessage>? configure = null)
        {
            var request = new HttpRequestMessage(method, TestApi.AppHost + "/api/v1" + path)
            {
                Content = body switch
                {
                    null => null,
                    HttpContent content => content,
                    _ => JsonContent.Create(body),
                },
            };
            TestAuth.SignIn(request.Headers, tenant.User.Id, tenant.Organization.Id);
            request.Headers.Add(TestAuth.RoleHeader, tenant.Membership.Role.ToString().ToLowerInvariant());
            if (method != HttpMethod.Get)
            {
                TestAuth.AddAntiforgery(request, app, tenant.User.Id);
            }

            configure?.Invoke(request);
            return _client.SendAsync(request, Ct);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await app.DisposeAsync();
        }
    }
}
