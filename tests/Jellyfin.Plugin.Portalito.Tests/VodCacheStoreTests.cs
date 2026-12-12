using System.Net;
using System.Net.Http.Headers;
using Jellyfin.Plugin.Portalito.Cache;
using Jellyfin.Plugin.Portalito.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class VodCacheStoreTests : IDisposable
{
    private const long Gb = 1024L * 1024 * 1024;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vod-cache-tests-" + Guid.NewGuid().ToString("N"));
    private readonly PluginConfiguration _config = new() { VodCache = true, VodCacheMaxGb = 1 };
    private readonly ManualClock _clock = new(DateTimeOffset.FromUnixTimeSeconds(1_786_000_000));
    private long _free = 500 * Gb;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private VodCacheStore Store() => new(_root, () => _config, NullLogger<VodCacheStore>.Instance, _clock, _ => _free) { MinFileBytes = 1 };

    // Starts like a video file does (the MPEG-TS sync byte).
    private static byte[] Bytes(int length) => Enumerable.Range(0, length).Select(i => i == 0 ? (byte)0x47 : (byte)(i % 251)).ToArray();

    /// <summary>A CDN serving <paramref name="file"/> with ranges; each answer's body stops after <paramref name="cutAfter"/> bytes when given.</summary>
    private static Func<string, CancellationToken, Task<HttpResponseMessage>> Cdn(byte[] file, List<string> asked, int? cutAfter = null)
        => (range, _) =>
        {
            asked.Add(range);
            var from = long.Parse(range["bytes=".Length..^1]);
            if (from >= file.Length)
            {
                var past = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) { Content = new ByteArrayContent([]) };
                past.Content.Headers.ContentRange = new ContentRangeHeaderValue(file.Length);
                return Task.FromResult(past);
            }

            var rest = file.AsSpan((int)from).ToArray();
            var body = cutAfter is { } cut && cut < rest.Length ? rest[..cut] : rest;
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(body) };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, file.Length - 1, file.Length);
            return Task.FromResult(response);
        };

    [Fact]
    public async Task Saves_a_whole_file_and_finds_it()
    {
        var store = Store();
        var file = Bytes(300_000);
        var asked = new List<string>();

        Assert.Null(store.Find("abc123"));
        Assert.Equal(VodSaveResult.Saved, await store.SaveAsync("abc123", "show1", "asked", Cdn(file, asked), CancellationToken.None));

        var kept = store.Find("abc123");
        Assert.NotNull(kept);
        Assert.Equal(file, File.ReadAllBytes(kept.Path));
        Assert.Equal("show1", kept.SeriesId);
        Assert.Equal(["bytes=0-"], asked);
        Assert.False(File.Exists(Path.Combine(_root, "abc123.part")));
        Assert.Equal(file.Length, store.UsedBytes());
    }

    [Fact]
    public async Task A_title_already_kept_is_not_downloaded_again()
    {
        var store = Store();
        var asked = new List<string>();
        await store.SaveAsync("abc123", string.Empty, "asked", Cdn(Bytes(1000), asked), CancellationToken.None);

        Assert.Equal(VodSaveResult.Saved, await store.SaveAsync("abc123", string.Empty, "asked", Cdn(Bytes(1000), asked), CancellationToken.None));
        Assert.Single(asked);
    }

    [Fact]
    public async Task A_download_that_breaks_carries_on_from_the_next_byte()
    {
        var store = Store();
        var file = Bytes(250_000);
        var asked = new List<string>();

        Assert.Equal(VodSaveResult.Saved, await store.SaveAsync("abc123", string.Empty, "asked", Cdn(file, asked, cutAfter: 100_000), CancellationToken.None));

        Assert.Equal(["bytes=0-", "bytes=100000-", "bytes=200000-"], asked);
        Assert.Equal(file, File.ReadAllBytes(store.Find("abc123")!.Path));
    }

    [Fact]
    public async Task A_part_file_is_never_found_and_is_resumed_by_the_next_save()
    {
        var store = Store();
        var file = Bytes(900_000);
        var asked = new List<string>();

        // Each connection gives 100 000 bytes: the reopens run out before the file is whole.
        Assert.Equal(VodSaveResult.Failed, await store.SaveAsync("abc123", string.Empty, "asked", Cdn(file, asked, cutAfter: 100_000), CancellationToken.None));
        Assert.Null(store.Find("abc123"));
        Assert.Equal((VodCacheStore.MaxReopens + 1) * 100_000, new FileInfo(Path.Combine(_root, "abc123.part")).Length);

        asked.Clear();
        Assert.Equal(VodSaveResult.Saved, await store.SaveAsync("abc123", string.Empty, "asked", Cdn(file, asked), CancellationToken.None));
        Assert.Equal(["bytes=600000-"], asked);
        Assert.Equal(file, File.ReadAllBytes(store.Find("abc123")!.Path));
    }

    [Fact]
    public async Task A_part_that_was_already_whole_is_completed_without_downloading()
    {
        var store = Store();
        var file = Bytes(5000);
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(Path.Combine(_root, "abc123.part"), file);
        File.WriteAllText(Path.Combine(_root, "abc123.size"), "5000");

        Assert.Equal(VodSaveResult.Saved, await store.SaveAsync("abc123", string.Empty, "asked", Cdn(file, []), CancellationToken.None));
        Assert.Equal(file, File.ReadAllBytes(store.Find("abc123")!.Path));
    }

    [Fact]
    public async Task An_edge_that_ignores_ranges_starts_the_file_over()
    {
        var store = Store();
        var file = Bytes(5000);
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(Path.Combine(_root, "abc123.part"), new byte[1234]);
        File.WriteAllText(Path.Combine(_root, "abc123.size"), "5000");

        var result = await store.SaveAsync(
            "abc123",
            string.Empty,
            "asked",
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(file) }),
            CancellationToken.None);

        Assert.Equal(VodSaveResult.Saved, result);
        Assert.Equal(file, File.ReadAllBytes(store.Find("abc123")!.Path));
    }

    [Fact]
    public async Task An_error_answer_saves_nothing()
    {
        var store = Store();

        var result = await store.SaveAsync(
            "abc123",
            string.Empty,
            "asked",
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("no") }),
            CancellationToken.None);

        Assert.Equal(VodSaveResult.Failed, result);
        Assert.False(File.Exists(Path.Combine(_root, "abc123.part")));
    }

    [Fact]
    public async Task A_failing_open_is_a_failure_not_an_exception()
    {
        var store = Store();

        Assert.Equal(VodSaveResult.Failed, await store.SaveAsync("abc123", string.Empty, "asked", (_, _) => throw new HttpRequestException("down"), CancellationToken.None));
        Assert.Empty(store.Saving);
    }

    [Fact]
    public async Task Nothing_is_saved_past_the_size_limit()
    {
        _config.VodCacheMaxGb = 0;
        var store = Store();

        Assert.Equal(VodSaveResult.NoRoom, await store.SaveAsync("abc123", string.Empty, "asked", Cdn(Bytes(1000), []), CancellationToken.None));
        Assert.Null(store.Find("abc123"));
    }

    [Fact]
    public async Task Nothing_is_saved_when_the_disk_would_be_left_nearly_full()
    {
        _free = VodCacheStore.FreeFloorBytes + 500;
        var store = Store();

        Assert.Equal(VodSaveResult.NoRoom, await store.SaveAsync("abc123", string.Empty, "asked", Cdn(Bytes(1000), []), CancellationToken.None));

        _free = VodCacheStore.FreeFloorBytes + 5000;
        Assert.Equal(VodSaveResult.Saved, await store.SaveAsync("abc123", string.Empty, "asked", Cdn(Bytes(1000), []), CancellationToken.None));
    }

    [Fact]
    public async Task Off_saves_and_finds_nothing_but_still_lists_and_empties()
    {
        var store = Store();
        await store.SaveAsync("abc123", string.Empty, "asked", Cdn(Bytes(1000), []), CancellationToken.None);

        _config.VodCache = false;
        Assert.Null(store.Find("abc123"));
        Assert.Equal(VodSaveResult.Off, await store.SaveAsync("other", string.Empty, "asked", Cdn(Bytes(1000), []), CancellationToken.None));
        Assert.Single(store.Entries());
        Assert.Equal(1, store.Clear());
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task Kept_titles_survive_a_restart()
    {
        var file = Bytes(4000);
        await Store().SaveAsync("abc123", "show1", "next", Cdn(file, []), CancellationToken.None);

        var kept = Store().Find("abc123");
        Assert.NotNull(kept);
        Assert.Equal("next", kept.Reason);
        Assert.Equal(file.Length, kept.Length);
    }

    [Fact]
    public async Task A_file_that_is_gone_or_another_size_is_forgotten()
    {
        var store = Store();
        await store.SaveAsync("abc123", string.Empty, "asked", Cdn(Bytes(4000), []), CancellationToken.None);
        File.WriteAllBytes(Path.Combine(_root, "abc123.ts"), new byte[10]);

        Assert.Null(store.Find("abc123"));
        Assert.Empty(store.Entries());
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task Finding_a_title_marks_it_used_at_most_every_ten_minutes()
    {
        var store = Store();
        await store.SaveAsync("abc123", string.Empty, "asked", Cdn(Bytes(100), []), CancellationToken.None);
        var saved = store.Find("abc123")!.LastUsed;

        _clock.Now += TimeSpan.FromMinutes(5);
        Assert.Equal(saved, store.Find("abc123")!.LastUsed);

        _clock.Now += TimeSpan.FromMinutes(6);
        Assert.Equal(_clock.Now, store.Find("abc123")!.LastUsed);
        Assert.Equal(_clock.Now, Store().Find("abc123")!.LastUsed);
    }

    [Fact]
    public async Task Marking_a_title_wanted_is_remembered_across_a_restart()
    {
        var store = Store();
        await store.SaveAsync("abc123", string.Empty, "next", Cdn(Bytes(100), []), CancellationToken.None);
        Assert.Equal(_clock.Now, store.Entries().Single().WantedAt);

        _clock.Now += TimeSpan.FromHours(3);
        store.MarkWanted(new Dictionary<string, string> { ["abc123"] = "progress", ["not-kept"] = "next" });

        var kept = Store().Entries().Single();
        Assert.Equal(_clock.Now, kept.WantedAt);
        Assert.Equal("progress", kept.Reason);
    }

    [Fact]
    public async Task A_part_of_a_file_the_portal_has_since_replaced_is_started_over()
    {
        var store = Store();
        var old = Bytes(900_000);
        await store.SaveAsync("abc123", string.Empty, "asked", Cdn(old, [], cutAfter: 100_000), CancellationToken.None);
        Assert.True(File.Exists(Path.Combine(_root, "abc123.part")));

        var replaced = Enumerable.Repeat((byte)0x47, 950_000).ToArray();
        var asked = new List<string>();
        Assert.Equal(VodSaveResult.Saved, await store.SaveAsync("abc123", string.Empty, "asked", Cdn(replaced, asked), CancellationToken.None));

        Assert.Equal(["bytes=600000-", "bytes=0-"], asked);
        Assert.Equal(replaced, File.ReadAllBytes(store.Find("abc123")!.Path));
        Assert.False(File.Exists(Path.Combine(_root, "abc123.size")));
    }

    [Fact]
    public async Task A_part_longer_than_the_file_now_served_is_started_over()
    {
        var store = Store();
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(Path.Combine(_root, "abc123.part"), new byte[9000]);
        File.WriteAllText(Path.Combine(_root, "abc123.size"), "9000");
        var file = Bytes(5000);
        var asked = new List<string>();

        Assert.Equal(VodSaveResult.Saved, await store.SaveAsync("abc123", string.Empty, "asked", Cdn(file, asked), CancellationToken.None));

        Assert.Equal(["bytes=9000-", "bytes=0-"], asked);
        Assert.Equal(file, File.ReadAllBytes(store.Find("abc123")!.Path));
    }

    [Fact]
    public async Task A_part_with_no_note_of_its_size_is_not_trusted()
    {
        var store = Store();
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(Path.Combine(_root, "abc123.part"), new byte[1234]);
        var asked = new List<string>();

        await store.SaveAsync("abc123", string.Empty, "asked", Cdn(Bytes(5000), asked), CancellationToken.None);

        Assert.Equal(["bytes=0-"], asked);
    }

    [Fact]
    public async Task Half_downloads_are_listed_and_a_kept_title_whose_file_is_gone_is_pruned()
    {
        var store = Store();
        await store.SaveAsync("part1", string.Empty, "asked", Cdn(Bytes(900_000), [], cutAfter: 100_000), CancellationToken.None);
        await store.SaveAsync("whole", string.Empty, "asked", Cdn(Bytes(100), []), CancellationToken.None);

        Assert.Equal(["part1"], store.Parts().Select(p => p.ContentId));
        Assert.Equal(0, store.Prune());

        File.Delete(Path.Combine(_root, "whole.ts"));
        Assert.Equal(1, store.Prune());
        Assert.Empty(store.Entries());

        Assert.True(store.Remove("part1"));
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public void A_relative_folder_setting_becomes_a_full_path()
    {
        _config.VodCachePath = "video-cache";

        Assert.True(Path.IsPathRooted(Store().Root));
        Assert.EndsWith(Path.Combine("video-cache", VodCacheStore.OwnFolder), Store().Root);
    }

    [Fact]
    public async Task An_error_page_answered_as_ok_is_not_kept_and_does_not_cost_the_part()
    {
        var store = Store();
        await store.SaveAsync("abc123", string.Empty, "asked", Cdn(Bytes(900_000), [], cutAfter: 100_000), CancellationToken.None);
        var part = new FileInfo(Path.Combine(_root, "abc123.part")).Length;

        HttpResponseMessage Page(string type, byte[] body)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue(type);
            return response;
        }

        Assert.Equal(VodSaveResult.Failed, await store.SaveAsync("abc123", string.Empty, "asked", (_, _) => Task.FromResult(Page("text/html", new byte[5000])), CancellationToken.None));
        Assert.Equal(part, new FileInfo(Path.Combine(_root, "abc123.part")).Length);

        // No type to go by: what arrives doesn't start like a video file.
        Assert.Equal(VodSaveResult.Failed, await store.SaveAsync("other", string.Empty, "asked", (_, _) => Task.FromResult(Page("application/octet-stream", Enumerable.Repeat((byte)'<', 5000).ToArray())), CancellationToken.None));
        Assert.Null(store.Find("other"));

        var real = Store();
        real.MinFileBytes = 1024 * 1024;
        Assert.Equal(VodSaveResult.Failed, await real.SaveAsync("small", string.Empty, "asked", Cdn(Bytes(5000), []), CancellationToken.None));
    }

    [Fact]
    public async Task A_folder_that_appears_later_is_read_then()
    {
        var store = Store();
        Assert.Empty(store.Entries());

        await Store().SaveAsync("abc123", string.Empty, "asked", Cdn(Bytes(100), []), CancellationToken.None);

        Assert.Single(store.Entries());
    }

    [Fact]
    public async Task What_the_portal_said_about_the_title_is_kept_with_it()
    {
        var told = new Portal.VodStream("M", "h", "a", "l", null, "ts", [new Portal.SubtitleFile("es", "http://subs.test/a.srt", "srt")]);
        await Store().SaveAsync("abc123", string.Empty, "asked", Cdn(Bytes(100), []), CancellationToken.None, () => told);
        await Store().SaveAsync("bare", string.Empty, "asked", Cdn(Bytes(100), []), CancellationToken.None);

        var store = Store();
        Assert.Equal("ts", store.Find("abc123")!.Container);
        Assert.Equal("http://subs.test/a.srt", Assert.Single(store.Find("abc123")!.Subtitles).Url);
        Assert.Null(store.Find("bare")!.Container);
        Assert.Empty(store.Find("bare")!.Subtitles);
    }

    [Fact]
    public async Task A_kept_title_is_told_what_the_portal_says_later()
    {
        await Store().SaveAsync("bare", string.Empty, "asked", Cdn(Bytes(100), []), CancellationToken.None);
        var store = Store();

        _clock.Now += TimeSpan.FromHours(1);
        store.Tell("bare", new Portal.VodStream("M", "h", "a", "l", null, null, [new Portal.SubtitleFile("en", "http://subs.test/b.vtt", "vtt")]));

        // The file's container is noted once, and an answer without subtitles keeps the ones known.
        store.Tell("bare", new Portal.VodStream("M", "h", "a", "l", null, "ts"));
        store.Tell("not-kept", new Portal.VodStream("M", "h", "a", "l", null, "ts"));

        var kept = Store().Find("bare")!;
        Assert.Equal("mp4", kept.Container);
        Assert.Single(kept.Subtitles);
        Assert.Equal(_clock.Now, kept.ToldAt);
        Assert.Single(Store().Entries());
    }

    [Fact]
    public void A_video_starts_like_a_transport_stream_or_an_mp4()
    {
        Assert.True(VodCacheStore.LooksLikeVideo([0x47, 1, 2, 3, 4, 5, 6, 7, 8]));
        Assert.True(VodCacheStore.LooksLikeVideo([0, 0, 0, 0x20, (byte)'f', (byte)'t', (byte)'y', (byte)'p', 1]));
        Assert.False(VodCacheStore.LooksLikeVideo("<!DOCTYPE html>"u8));
        Assert.True(VodCacheStore.LooksLikeVideo([1, 2]));
    }

    [Fact]
    public async Task A_file_whose_note_is_damaged_or_missing_is_kept_with_a_new_note()
    {
        await Store().SaveAsync("damaged", "show1", "next", Cdn(Bytes(100), []), CancellationToken.None);
        await Store().SaveAsync("missing", "show1", "next", Cdn(Bytes(200), []), CancellationToken.None);
        File.WriteAllText(Path.Combine(_root, "damaged.json"), "{ not json");
        File.Delete(Path.Combine(_root, "missing.json"));

        var store = Store();
        Assert.Equal(100, store.Find("damaged")!.Length);
        Assert.Equal(200, store.Find("missing")!.Length);
        Assert.Null(store.Find("missing")!.Container);

        // The new notes are real ones.
        Assert.Equal(2, Store().Entries().Count);
        Assert.Equal(4, Directory.GetFiles(_root).Length);

        // And a note whose file is gone goes too.
        File.Delete(Path.Combine(_root, "missing.ts"));
        Assert.Single(Store().Entries());
        Assert.Equal(2, Directory.GetFiles(_root).Length);
    }

    [Fact]
    public async Task A_kept_title_is_asked_about_again_once_a_day_and_not_more_than_hourly()
    {
        var told = new Portal.VodStream("M", "h", "a", "l", null, "ts");
        await Store().SaveAsync("abc123", string.Empty, "asked", Cdn(Bytes(100), []), CancellationToken.None, () => told);
        var store = Store();
        var asked = 0;
        Func<CancellationToken, Task<Portal.VodStream>> resolve = _ =>
        {
            asked++;
            return Task.FromResult(new Portal.VodStream("M", "h", "a", "l", null, "ts", [new Portal.SubtitleFile("es", "http://subs.test/a.srt", "srt")]));
        };

        Assert.Null(store.AskAgain(store.Find("abc123")!, resolve));

        _clock.Now += TimeSpan.FromHours(25);
        await store.AskAgain(store.Find("abc123")!, resolve)!;
        Assert.Single(store.Find("abc123")!.Subtitles);
        Assert.Null(store.AskAgain(store.Find("abc123")!, resolve));

        // A portal that is down is asked once an hour, not at every start.
        _clock.Now += TimeSpan.FromHours(25);
        await store.AskAgain(store.Find("abc123")!, _ => throw new HttpRequestException("down"))!;
        Assert.Null(store.AskAgain(store.Find("abc123")!, resolve));
        _clock.Now += TimeSpan.FromMinutes(61);
        await store.AskAgain(store.Find("abc123")!, resolve)!;
        Assert.Equal(2, asked);
    }

    [Fact]
    public async Task Two_saves_of_one_title_share_one_download()
    {
        var store = Store();
        var gate = new TaskCompletionSource();
        var opens = 0;
        var file = Bytes(1000);
        Func<string, CancellationToken, Task<HttpResponseMessage>> open = async (range, ct) =>
        {
            Interlocked.Increment(ref opens);
            await gate.Task;
            return await Cdn(file, [])(range, ct);
        };

        var first = store.SaveAsync("abc123", string.Empty, "asked", open, CancellationToken.None);
        var second = store.SaveAsync("abc123", string.Empty, "asked", open, CancellationToken.None);
        Assert.Contains("abc123", store.Saving);
        Assert.False(store.Remove("abc123"));
        gate.SetResult();

        Assert.Equal(VodSaveResult.Saved, await first);
        Assert.Equal(VodSaveResult.Saved, await second);
        Assert.Equal(1, opens);
    }

    [Theory]
    [InlineData("../etc")]
    [InlineData("a/b")]
    [InlineData("a.b")]
    [InlineData("")]
    public async Task An_id_that_is_not_a_plain_name_is_refused(string id)
    {
        var store = Store();

        Assert.Null(store.Find(id));
        Assert.False(store.Remove(id));
        Assert.Equal(VodSaveResult.Off, await store.SaveAsync(id, string.Empty, "asked", Cdn(Bytes(10), []), CancellationToken.None));
    }
}
