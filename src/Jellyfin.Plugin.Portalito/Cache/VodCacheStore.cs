using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Jellyfin.Plugin.Portalito.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Cache;

/// <summary>One title's file kept on disk.</summary>
public sealed record CachedVod(string ContentId, string SeriesId, string Path, long Length, DateTimeOffset SavedAt, DateTimeOffset LastUsed, string Reason)
{
    /// <summary>Gets when somebody last had a use for it (in progress, up next...); it is deleted some time after.</summary>
    public DateTimeOffset WantedAt { get; init; } = SavedAt;

    /// <summary>
    /// Gets what the portal said about the title when it was saved -- its container ("ts" or "mp4") -- so a start
    /// doesn't have to ask again; null when it wasn't known, and then a start asks the portal as usual.
    /// </summary>
    public string? Container { get; init; }

    /// <summary>Gets the title's subtitle files at the portal, as noted with <see cref="Container"/>.</summary>
    public IReadOnlyList<Portal.SubtitleFile> Subtitles { get; init; } = [];

    /// <summary>Gets when the portal last said it (<see cref="Container"/>, <see cref="Subtitles"/>); null when never.</summary>
    public DateTimeOffset? ToldAt { get; init; }
}

/// <summary>How saving a title ended.</summary>
public enum VodSaveResult
{
    /// <summary>The whole file is on disk.</summary>
    Saved,

    /// <summary>The setting is off.</summary>
    Off,

    /// <summary>The file doesn't fit: the cache is at its size limit, or the disk is nearly full.</summary>
    NoRoom,

    /// <summary>The CDN didn't hand over the whole file; what arrived stays for the next try.</summary>
    Failed,
}

/// <summary>
/// Whole VOD files kept on disk (setting <c>VodCache</c>), so a title somebody is about to play starts from the
/// server's own disk and doesn't depend on the portal or its CDN at that moment. A file is one portal content id:
/// <c>{id}.ts</c> with a small <c>{id}.json</c> beside it, and <c>{id}.part</c> while it downloads. A part file is
/// never served, and a download that breaks carries on from where it stopped.
/// </summary>
public sealed class VodCacheStore
{
    /// <summary>Never fills the disk past this: a download is refused when it would leave less free space.</summary>
    internal const long FreeFloorBytes = 50L * 1024 * 1024 * 1024;

    /// <summary>How long the CDN may send nothing before a download's connection is given up and reopened.</summary>
    internal static readonly TimeSpan StallAfter = TimeSpan.FromSeconds(30);

    /// <summary>How many times a broken download reopens the file from its next byte before it gives up for now.</summary>
    internal const int MaxReopens = 5;

    /// <summary>Nothing smaller is taken for a title's file: an error page answered as if it were one.</summary>
    internal long MinFileBytes { get; set; } = 1024 * 1024;

    // The first byte of every MPEG-TS packet, which is what these files are.
    private const byte TsSync = 0x47;

    // A "last used" stamp is rewritten at most this often: a player asks for hundreds of ranges of one file.
    private static readonly TimeSpan TouchEvery = TimeSpan.FromMinutes(10);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly string _defaultRoot;
    private readonly Func<PluginConfiguration> _config;
    private readonly ILogger<VodCacheStore> _logger;
    private readonly TimeProvider _clock;
    private readonly Func<string, long> _freeBytes;
    private readonly ConcurrentDictionary<string, Lazy<Task<VodSaveResult>>> _saving = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private Dictionary<string, CachedVod>? _entries;
    private string? _loadedRoot;
    private bool _loadedFolder;

    public VodCacheStore(string defaultRoot, Func<PluginConfiguration> config, ILogger<VodCacheStore> logger, TimeProvider? clock = null, Func<string, long>? freeBytes = null)
    {
        _defaultRoot = defaultRoot;
        _config = config;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _freeBytes = freeBytes ?? (path => new DriveInfo(System.IO.Path.GetFullPath(path)).AvailableFreeSpace);
    }

    /// <summary>The cache's own folder inside a <c>VodCachePath</c>.</summary>
    internal const string OwnFolder = "portalito-video-cache";

    /// <summary>Whether the setting is on.</summary>
    public bool Enabled => _config().VodCache;

    /// <summary>The folder the files live in: <see cref="OwnFolder"/> inside the <c>VodCachePath</c> setting, or the plugin's own folder.</summary>
    public string Root
    {
        get
        {
            var configured = _config().VodCachePath?.Trim();
            // Always absolute: a file is served by its full path, and a relative one would follow the working directory.
            // A folder of its own inside the one chosen: every .ts in it is taken for a kept title (and deleted when
            // nobody wants it), and the one chosen may hold other things.
            return System.IO.Path.GetFullPath(string.IsNullOrEmpty(configured) ? _defaultRoot : System.IO.Path.Combine(configured, OwnFolder));
        }
    }

    /// <summary>The size limit in bytes (<c>VodCacheMaxGb</c>).</summary>
    public long MaxBytes => Math.Max(0, _config().VodCacheMaxGb) * 1024L * 1024 * 1024;

    /// <summary>Titles being downloaded right now.</summary>
    public IReadOnlyCollection<string> Saving => _saving.Keys.ToList();

    /// <summary>
    /// The title's complete file, or null: the setting is off, it was never saved, or its file is gone or not the size
    /// it was saved with (then it is forgotten). Marks it as just used.
    /// </summary>
    public CachedVod? Find(string contentId)
    {
        if (!Enabled || !IsSafeId(contentId))
        {
            return null;
        }

        CachedVod? entry;
        lock (_gate)
        {
            if (!Load().TryGetValue(contentId, out entry))
            {
                return null;
            }
        }

        FileInfo file;
        try
        {
            file = new FileInfo(entry.Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }

        if (!file.Exists || file.Length != entry.Length)
        {
            _logger.LogWarning("Video cache: {Content}'s file is missing or not the size it was saved with; forgotten", contentId);
            Remove(contentId);
            return null;
        }

        var now = _clock.GetUtcNow();
        if (now - entry.LastUsed < TouchEvery)
        {
            return entry;
        }

        lock (_gate)
        {
            // Against what is there now: it may have been deleted or marked wanted meanwhile.
            var entries = Load();
            if (!entries.TryGetValue(contentId, out var current))
            {
                return null;
            }

            entries[contentId] = entry = current with { LastUsed = now };
            TryWriteMeta(entry);
        }

        return entry;
    }

    /// <summary>
    /// Notes that the kept titles in <paramref name="wanted"/> (content id to why) still have a use, as of now. Written
    /// to disk at most every <see cref="TouchEvery"/> per title, or when the reason changes.
    /// </summary>
    public void MarkWanted(IReadOnlyDictionary<string, string> wanted)
    {
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            var entries = Load();
            foreach (var (contentId, reason) in wanted)
            {
                if (entries.TryGetValue(contentId, out var entry)
                    && (now - entry.WantedAt >= TouchEvery || !string.Equals(entry.Reason, reason, StringComparison.Ordinal)))
                {
                    entries[contentId] = entry = entry with { WantedAt = now, Reason = reason };
                    TryWriteMeta(entry);
                }
            }
        }
    }

    /// <summary>
    /// Notes what the portal says about a kept title now -- its container and subtitle files -- so its next start
    /// needs nothing from the portal and offers the subtitles there are today. Nothing happens for a title not kept.
    /// </summary>
    public void Tell(string contentId, Portal.VodStream told)
    {
        if (!Enabled || !IsSafeId(contentId))
        {
            return;
        }

        lock (_gate)
        {
            var entries = Load();
            if (entries.TryGetValue(contentId, out var entry))
            {
                // The container is the file's, noted once. An answer without subtitles doesn't erase the ones
                // known: the portal client can't tell "none" from an answer that left them out.
                entries[contentId] = entry = entry with
                {
                    Container = entry.Container ?? ContainerOf(told),
                    Subtitles = told.Subtitles is { Count: > 0 } files ? files : entry.Subtitles,
                    ToldAt = _clock.GetUtcNow(),
                };
                TryWriteMeta(entry);
            }
        }
    }

    /// <summary>How long what the portal said about a kept title is used before it is asked again.</summary>
    internal static readonly TimeSpan NoteFor = TimeSpan.FromHours(24);

    /// <summary>How long after asking again -- answered or not -- before the next try.</summary>
    internal static readonly TimeSpan AskAgainAfter = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _asked = new(StringComparer.Ordinal);

    /// <summary>
    /// Asks the portal about a kept title again when its note is older than <see cref="NoteFor"/> -- it may list
    /// subtitles it didn't have when the file was saved -- in the background, for the next start. One try per title
    /// per <see cref="AskAgainAfter"/>, whatever the answer. Returns the background work (tests), or null when there
    /// was nothing to do.
    /// </summary>
    public Task? AskAgain(CachedVod kept, Func<CancellationToken, Task<Portal.VodStream>> resolve, Func<Portal.VodStream, CancellationToken, Task>? then = null)
    {
        var now = _clock.GetUtcNow();
        if (now - (kept.ToldAt ?? kept.SavedAt) < NoteFor)
        {
            return null;
        }

        // One caller wins when two starts arrive together.
        if (_asked.TryGetValue(kept.ContentId, out var at)
            ? now - at < AskAgainAfter || !_asked.TryUpdate(kept.ContentId, now, at)
            : !_asked.TryAdd(kept.ContentId, now))
        {
            return null;
        }

        return Task.Run(async () =>
        {
            try
            {
                using var asking = Portal.PortalMeter.As("cache-note");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                var told = await resolve(timeout.Token).ConfigureAwait(false);
                Tell(kept.ContentId, told);
                if (then is not null)
                {
                    await then(told, timeout.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogDebug("Video cache: couldn't ask the portal about {Content} again ({Reason})", kept.ContentId, ex.Message);
            }
        });
    }

    private static string ContainerOf(Portal.VodStream told) => told.VideoFormat == "ts" ? "ts" : "mp4";

    /// <summary>Forgets the kept titles whose file is gone (deleted by hand), so they can be saved again; returns how many.</summary>
    public int Prune()
        => Entries().Count(entry => !File.Exists(entry.Path) && Remove(entry.ContentId));

    /// <summary>The titles with a download left half-way (not the ones downloading now), with when each last grew.</summary>
    public IReadOnlyList<(string ContentId, DateTimeOffset At)> Parts()
    {
        try
        {
            return Directory.Exists(Root)
                ? new DirectoryInfo(Root).EnumerateFiles("*.part")
                    .Select(f => (ContentId: System.IO.Path.GetFileNameWithoutExtension(f.Name), At: new DateTimeOffset(f.LastWriteTimeUtc, TimeSpan.Zero)))
                    .Where(part => !_saving.ContainsKey(part.ContentId))
                    .ToList()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Every complete file, whatever the setting says (so a cache turned off can still be listed and emptied).</summary>
    public IReadOnlyList<CachedVod> Entries()
    {
        lock (_gate)
        {
            return Load().Values.ToList();
        }
    }

    /// <summary>Bytes on disk: the complete files plus the parts still downloading.</summary>
    public long UsedBytes()
    {
        var complete = Entries().Sum(e => e.Length);
        try
        {
            return complete + (Directory.Exists(Root) ? new DirectoryInfo(Root).EnumerateFiles("*.part").Sum(f => f.Length) : 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return complete;
        }
    }

    /// <summary>Deletes one title's files (complete or part); false when there was nothing or it is downloading.</summary>
    public bool Remove(string contentId)
    {
        if (!IsSafeId(contentId) || _saving.ContainsKey(contentId))
        {
            return false;
        }

        bool known;
        lock (_gate)
        {
            known = Load().Remove(contentId);
        }

        _asked.TryRemove(contentId, out _);

        var root = Root;
        var deleted = false;
        foreach (var name in new[] { contentId + ".ts", contentId + ".json", contentId + ".part", contentId + ".size" })
        {
            deleted |= TryDelete(System.IO.Path.Combine(root, name));
        }

        return known || deleted;
    }

    /// <summary>Deletes everything not being downloaded; returns how many titles went.</summary>
    public int Clear()
    {
        var removed = Entries().Count(entry => Remove(entry.ContentId));
        try
        {
            if (Directory.Exists(Root))
            {
                foreach (var part in new DirectoryInfo(Root).EnumerateFiles("*.part"))
                {
                    removed += Remove(System.IO.Path.GetFileNameWithoutExtension(part.Name)) ? 1 : 0;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Video cache: couldn't list {Root} to empty it ({Reason})", Root, ex.Message);
        }

        return removed;
    }

    /// <summary>
    /// Downloads the title's whole file unless it is already there. <paramref name="open"/> opens the file at the CDN
    /// from a byte range ("bytes=N-"). One download per title at a time: a second caller gets the first one's result.
    /// Never throws for a portal, CDN or disk problem; cancelling stops the download and keeps what arrived.
    /// </summary>
    /// <param name="session">
    /// Called once the file has started to arrive, for what the portal said about the title (its container and
    /// subtitles), which is kept with the file; null, or a null answer, keeps the file without it.
    /// </param>
    public Task<VodSaveResult> SaveAsync(string contentId, string seriesId, string reason, Func<string, CancellationToken, Task<HttpResponseMessage>> open, CancellationToken cancellationToken, Func<Portal.VodStream?>? session = null)
    {
        if (!Enabled || !IsSafeId(contentId))
        {
            return Task.FromResult(VodSaveResult.Off);
        }

        var flight = _saving.GetOrAdd(contentId, id => new Lazy<Task<VodSaveResult>>(() => RunAsync(id, seriesId, reason, open, session, cancellationToken)));
        return flight.Value;
    }

    private async Task<VodSaveResult> RunAsync(string contentId, string seriesId, string reason, Func<string, CancellationToken, Task<HttpResponseMessage>> open, Func<Portal.VodStream?>? session, CancellationToken cancellationToken)
    {
        await Task.Yield();
        try
        {
            if (Find(contentId) is not null)
            {
                return VodSaveResult.Saved;
            }

            return await DownloadAsync(contentId, seriesId, reason, open, session, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return VodSaveResult.Failed;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning("Video cache: saving {Content} failed ({Reason}); what arrived is kept for the next try", contentId, ex.Message);
            return VodSaveResult.Failed;
        }
        finally
        {
            _saving.TryRemove(contentId, out _);
        }
    }

    private async Task<VodSaveResult> DownloadAsync(string contentId, string seriesId, string reason, Func<string, CancellationToken, Task<HttpResponseMessage>> open, Func<Portal.VodStream?>? session, CancellationToken cancellationToken)
    {
        var root = Root;
        Directory.CreateDirectory(root);
        var part = System.IO.Path.Combine(root, contentId + ".part");
        var sizeNote = System.IO.Path.Combine(root, contentId + ".size");
        var started = _clock.GetUtcNow();
        Portal.VodStream? told = null;

        // What an earlier run was told the whole file measures: a part is only carried on while that still holds.
        long? total = File.Exists(part) && File.Exists(sizeNote) && long.TryParse(File.ReadAllText(sizeNote), out var noted) ? noted : null;
        if (total is null)
        {
            TryDelete(part);
        }

        for (var attempt = 0; attempt <= MaxReopens; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var have = File.Exists(part) ? new FileInfo(part).Length : 0;
            using var response = await open($"bytes={have}-", cancellationToken).ConfigureAwait(false);

            // Asking from the file's very end: the part was complete already.
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && have > 0)
            {
                if (response.Content.Headers.ContentRange?.Length == have && total == have)
                {
                    break;
                }

                // The part is as long as the file or longer and nothing confirms it: start over.
                TryDelete(part);
                total = null;
                continue;
            }

            var size = response.StatusCode switch
            {
                HttpStatusCode.PartialContent when response.Content.Headers.ContentRange is { From: { } from, Length: { } length } && from == have => length,
                // An edge that ignores ranges sends the whole file: start over.
                HttpStatusCode.OK when response.Content.Headers.ContentLength is { } length => length,
                _ => (long?)null,
            };
            var type = response.Content.Headers.ContentType?.MediaType;
            if (size < MinFileBytes || (type is not null && (type.Equals("text/html", StringComparison.OrdinalIgnoreCase) || type.Equals("text/plain", StringComparison.OrdinalIgnoreCase) || type.EndsWith("json", StringComparison.OrdinalIgnoreCase))))
            {
                // An error page with a good status: not the file, and no reason to doubt the part.
                size = null;
            }

            if (size is null)
            {
                _logger.LogInformation("Video cache: the CDN answered {Status} for {Content}; not saved now", (int)response.StatusCode, contentId);
                return VodSaveResult.Failed;
            }

            if (total is { } before && before != size)
            {
                // The portal now serves another file under this id: what arrived belongs to the old one.
                TryDelete(part);
                total = null;
                continue;
            }

            if (total is null)
            {
                File.WriteAllText(sizeNote, size.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            total = size;

            // Now, while the session that opened the file is fresh: a long download outlives it.
            told ??= session?.Invoke();
            var restart = response.StatusCode == HttpStatusCode.OK;
            if (restart)
            {
                have = 0;
            }

            if (!HasRoom(root, size.Value - have))
            {
                _logger.LogInformation("Video cache: no room for {Content} ({Mb} MB)", contentId, size.Value / (1024 * 1024));
                return VodSaveResult.NoRoom;
            }

            if (await CopyAsync(response, part, restart, cancellationToken).ConfigureAwait(false) && new FileInfo(part).Length >= size)
            {
                break;
            }
        }

        if (total is null || !File.Exists(part) || new FileInfo(part).Length != total)
        {
            // Longer than announced can't be trusted; shorter carries on next time.
            if (total is { } expected && File.Exists(part) && new FileInfo(part).Length > expected)
            {
                TryDelete(part);
            }

            return VodSaveResult.Failed;
        }

        var path = System.IO.Path.Combine(root, contentId + ".ts");
        var now = _clock.GetUtcNow();
        var entry = new CachedVod(contentId, seriesId, path, total.Value, now, now, reason)
        {
            Container = told is null ? null : ContainerOf(told),
            Subtitles = told?.Subtitles ?? [],
            ToldAt = told is null ? null : now,
        };
        lock (_gate)
        {
            // The note first: the file only gets its final name once it is whole and described.
            TryWriteMeta(entry);
            File.Move(part, path, overwrite: true);
            TryDelete(sizeNote);
            Load()[contentId] = entry;
        }

        _logger.LogInformation(
            "Video cache: saved {Content} ({Mb} MB in {Seconds:0} s, {Reason})",
            contentId,
            total.Value / (1024 * 1024),
            (now - started).TotalSeconds,
            reason);
        return VodSaveResult.Saved;
    }

    /// <summary>Appends the response's body to the part file; false when the connection broke or went quiet (what arrived stays).</summary>
    private async Task<bool> CopyAsync(HttpResponseMessage response, string part, bool restart, CancellationToken cancellationToken)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (body.ConfigureAwait(false))
            {
                var file = new FileStream(part, restart ? FileMode.Create : FileMode.Append, FileAccess.Write, FileShare.Read, 1 << 20, useAsync: true);
                await using (file.ConfigureAwait(false))
                {
                    var buffer = new byte[1 << 20];
                    while (true)
                    {
                        stall.CancelAfter(StallAfter);
                        var n = await body.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
                        if (n == 0)
                        {
                            // On the disk before it can be renamed to a whole file: after a power cut, a file with
                            // the final name must not be short.
                            file.Flush(flushToDisk: true);
                            return true;
                        }

                        if (file.Position == 0 && !LooksLikeVideo(buffer.AsSpan(0, n)))
                        {
                            throw new InvalidDataException("what the CDN sent is not a video file");
                        }

                        await file.WriteAsync(buffer.AsMemory(0, n), cancellationToken).ConfigureAwait(false);
                        Portal.PortalMeter.AddCdnBytes("cache", n);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return false;
        }
    }

    /// <summary>Whether a file's first bytes are a video's: an MPEG-TS packet, or an MP4's first box. Too few to tell passes.</summary>
    internal static bool LooksLikeVideo(ReadOnlySpan<byte> start)
        => start.Length < 8 || start[0] == TsSync || start[4..8].SequenceEqual("ftyp"u8);

    private bool HasRoom(string root, long more)
    {
        if (UsedBytes() + more > MaxBytes)
        {
            return false;
        }

        try
        {
            return _freeBytes(root) - more >= FreeFloorBytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    // How soon the folder is read again after part of it couldn't be read.
    private static readonly TimeSpan ReadAgainAfter = TimeSpan.FromMinutes(5);

    private DateTimeOffset? _readAgainAt;

    /// <summary>
    /// Under _gate. Reads the folder once; again when the folder setting changes, while the folder isn't there (a disk
    /// mounted late), and <see cref="ReadAgainAfter"/> after a read that couldn't see everything. A <c>.ts</c> is only
    /// ever a whole file (a download is renamed to it once complete), so one whose note is missing or isn't a note is
    /// kept, with a new note; nothing is deleted here.
    /// </summary>
    private Dictionary<string, CachedVod> Load()
    {
        var root = Root;
        var now = _clock.GetUtcNow();
        if (_entries is not null && string.Equals(_loadedRoot, root, StringComparison.Ordinal)
            && (_loadedFolder || !Directory.Exists(root))
            && !(_readAgainAt is { } again && now >= again))
        {
            return _entries;
        }

        var entries = new Dictionary<string, CachedVod>(StringComparer.Ordinal);
        var readAll = true;
        var folder = false;
        try
        {
            folder = Directory.Exists(root);
            foreach (var file in folder ? new DirectoryInfo(root).EnumerateFiles("*.ts") : [])
            {
                var id = System.IO.Path.GetFileNameWithoutExtension(file.Name);
                if (!IsSafeId(id))
                {
                    continue;
                }

                // What is in memory is newer than the note (a write that failed) and survives a second read.
                if (string.Equals(_loadedRoot, root, StringComparison.Ordinal) && _entries is not null && _entries.TryGetValue(id, out var known))
                {
                    entries[id] = known;
                    continue;
                }

                CachedVod? saved = null;
                var note = System.IO.Path.ChangeExtension(file.FullName, ".json");
                try
                {
                    if (File.Exists(note))
                    {
                        saved = JsonSerializer.Deserialize<CachedVod>(File.ReadAllText(note));
                    }
                }
                catch (JsonException)
                {
                    // Not a note (another version's, or damaged): the file is still whole.
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    readAll = false;
                    _logger.LogWarning("Video cache: couldn't read {File} ({Reason}); tried again in a few minutes", note, ex.Message);
                    continue;
                }

                if (saved is not null && string.Equals(saved.ContentId, id, StringComparison.Ordinal))
                {
                    // The folder may have been moved: the file is the one beside its note.
                    entries[id] = saved with { Path = file.FullName };
                }
                else
                {
                    var at = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero);
                    var adopted = new CachedVod(id, string.Empty, file.FullName, file.Length, at, at, "kept");
                    entries[id] = adopted;
                    TryWriteMeta(adopted);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            readAll = false;
            _logger.LogWarning("Video cache: couldn't read {Root} ({Reason}); tried again in a few minutes", root, ex.Message);
            if (_entries is not null && string.Equals(_loadedRoot, root, StringComparison.Ordinal))
            {
                // Half a listing is worse than the last whole one.
                _readAgainAt = now + ReadAgainAfter;
                return _entries;
            }
        }

        if (readAll && folder)
        {
            // Notes left without their file (deleted by hand, or a stop between the note and the rename).
            try
            {
                foreach (var note in Directory.EnumerateFiles(root, "*.json*"))
                {
                    var id = System.IO.Path.GetFileName(note).Split('.')[0];
                    if (!entries.ContainsKey(id) && !File.Exists(System.IO.Path.Combine(root, id + ".part")))
                    {
                        TryDelete(note);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug("Video cache: couldn't tidy {Root} ({Reason})", root, ex.Message);
            }
        }

        _entries = entries;
        _loadedRoot = root;
        _loadedFolder = folder;
        _readAgainAt = readAll ? null : now + ReadAgainAfter;
        return entries;
    }

    private void TryWriteMeta(CachedVod entry)
    {
        try
        {
            var path = System.IO.Path.ChangeExtension(entry.Path, ".json");
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(entry, Json));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Video cache: couldn't write {Content}'s note ({Reason})", entry.ContentId, ex.Message);
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>A content id that is safe as a file name: letters, digits, '-' and '_' only.</summary>
    internal static bool IsSafeId(string? id)
        => !string.IsNullOrEmpty(id) && id.Length <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
