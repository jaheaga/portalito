using System.Diagnostics;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Portalito.Following;
using Jellyfin.Plugin.Portalito.Recent;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Live;

/// <summary>
/// The "what's on now" cards of the main feed of each channel named in <c>LiveThumbChannels</c> (after the old server's
/// live thumbnails, but one feed per channel): drawn by <see cref="LiveCheckTask"/> from the segment its check of the
/// feed just read -- no extra stream is opened -- with the programme on now from the portal's guide or the IPTV
/// account's. The card replaces the channel's own logo cards in its "En vivo" folder (square and wide); those are kept
/// aside under <c>portalito/live-thumbs</c> and put back when the feed stops being the main one or no frame came for
/// <see cref="Stale"/>.
/// </summary>
public sealed partial class LiveThumbs
{
    /// <summary>A card older than this goes back to the logo: an old frame says nothing about now.</summary>
    public static readonly TimeSpan Stale = TimeSpan.FromHours(2);

    private static readonly TimeSpan GuideKept = TimeSpan.FromHours(3);
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(20);

    // Words that don't make another channel of a feed: quality and country marks.
    private static readonly HashSet<string> FeedWords = new(StringComparer.Ordinal) { "HD", "FHD", "UHD", "SD", "4K", "COL", "CO", "AR", "US", "MX", "ES", "PC", "LAT", "LATAM", "HEVC" };

    private readonly ILibraryManager _library;
    private readonly IPortalitoServicesProvider _services;
    private readonly ILogger _logger;
    private readonly Func<string?> _ffmpeg;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset At, IReadOnlyList<(string Title, DateTimeOffset Start, DateTimeOffset End)> Guide)> _guides = new(StringComparer.Ordinal);

    public LiveThumbs(ILibraryManager library, IPortalitoServicesProvider services, ILogger logger, Func<string?> ffmpeg)
    {
        _library = library;
        _services = services;
        _logger = logger;
        _ffmpeg = ffmpeg;
    }

    /// <summary>
    /// A feed's name as a channel's: its <see cref="RecentLibraries.MatchKey"/> without feed numbers ("#2"), brackets, and
    /// quality or country words -- "CARACOL COL FHD" and "CARACOL HD" are " CARACOL ", "CARACOL HD2" stays itself.
    /// </summary>
    public static string ChannelKey(string name)
    {
        var words = RecentLibraries.MatchKey(FeedNumber().Replace(name, " "))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => !FeedWords.Contains(w));
        return " " + string.Join(' ', words) + " ";
    }

    /// <summary>
    /// A feed's name as people would write the channel's: without feed numbers ("#2"), brackets, and quality or country
    /// words, case and accents kept -- "Caracol COL FHD" is "Caracol". Its <see cref="ChannelKey"/> is the feed's.
    /// </summary>
    public static string DisplayName(string name)
    {
        var words = FeedNumber().Replace(name, " ")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(w => RecentLibraries.MatchKey(w).Trim() is { Length: > 0 } key && !FeedWords.Contains(key));
        return string.Join(' ', words);
    }

    /// <summary>
    /// A feed's name as a part of a name that still matches it (<c>IptvEventChannels</c> matches parts): without feed
    /// numbers and brackets, and without quality or country words at its end only -- "DAZN ES 1 FHD" is "DAZN ES 1", whose
    /// <see cref="RecentLibraries.MatchKey"/> is inside the feed's.
    /// </summary>
    public static string PartName(string name)
    {
        var words = FeedNumber().Replace(name, " ").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        while (words.Count > 0 && RecentLibraries.MatchKey(words[^1]).Trim() is var key && (key.Length == 0 || FeedWords.Contains(key)))
        {
            words.RemoveAt(words.Count - 1);
        }

        return string.Join(' ', words);
    }

    /// <summary>
    /// The IPTV account's channels of <paramref name="files"/> as parts of names (<see cref="PartName"/>), once each, A-Z:
    /// what the settings page offers for <c>IptvEventChannels</c>, which is matched against the IPTV account only.
    /// </summary>
    public static IReadOnlyList<string> IptvPartNames(IEnumerable<LiveChannelFile> files)
        => files
            .Where(f => f.Iptv)
            .Select(f => PartName(f.Name))
            .Where(n => n.Length > 0 && n.IndexOfAny(new[] { ';', ',' }) < 0 && RecentLibraries.MatchKey(n).Length > 0)
            .GroupBy(RecentLibraries.MatchKey, StringComparer.Ordinal)
            .Select(g => g.OrderBy(n => n, StringComparer.Ordinal).First())
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// The channels of <paramref name="files"/> by name, one per <see cref="ChannelKey"/>: the <see cref="DisplayName"/>
    /// most of its feeds share (the shortest on a tie), A-Z. What the settings page offers for the settings that name
    /// channels (<c>LiveThumbChannels</c>, <c>IptvEventChannels</c>). Names with a list separator in them are left out:
    /// they can't be written in those settings.
    /// </summary>
    public static IReadOnlyList<string> ChannelNames(IEnumerable<LiveChannelFile> files)
        => files
            .Select(f => DisplayName(f.Name))
            .Where(n => n.Length > 0 && n.IndexOfAny(new[] { ';', ',' }) < 0 && ChannelKey(n).Trim().Length > 0)
            .GroupBy(ChannelKey, StringComparer.Ordinal)
            .Select(g => g.GroupBy(n => n, StringComparer.Ordinal)
                .OrderByDescending(v => v.Count())
                .ThenBy(v => v.Key.Length)
                .ThenBy(v => v.Key, StringComparer.Ordinal)
                .First().Key)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// The main feed of each channel named in <paramref name="configured"/> (parsed like <c>IptvEventChannels</c>): of the
    /// feeds whose <see cref="ChannelKey"/> is the name's, the first by these, in order -- not failing its checks, the
    /// portal's before the IPTV account's, one without a feed number ("#2") before one with, the plain one before another
    /// country's ("· AR"), full HD before HD before the rest, then by name. A name no feed matches plainly
    /// gets none. Channels on air only during matches are left out. One feed per name, a feed once.
    /// </summary>
    public static IReadOnlyList<LiveChannelFile> MainFeeds(IReadOnlyList<LiveChannelFile> channels, string? configured, IReadOnlyDictionary<string, LiveCheckEntry> checks)
    {
        var mains = new List<LiveChannelFile>();
        foreach (var name in RecentLibraries.ParseIptvEventChannels(configured))
        {
            var key = ChannelKey(name);
            var main = channels
                .Where(c => !c.EventsOnly && ChannelKey(c.Name) == key && mains.All(m => m.Code != c.Code))
                .OrderBy(c => checks.TryGetValue(c.Code, out var e) && (e.Hidden || e.Failures > 0))
                .ThenBy(c => c.Iptv)
                .ThenBy(c => Numbered().IsMatch(c.Name))
                .ThenBy(c => Foreign(c.Name))
                .ThenBy(c => Quality(c.Name))
                .ThenBy(c => c.Name, StringComparer.Ordinal)
                .FirstOrDefault();
            if (main is not null)
            {
                mains.Add(main);
            }
        }

        return mains;
    }

    /// <summary>
    /// A live row's channels with the important ones first: of the row's own feeds, each named channel's main one
    /// (<see cref="MainFeeds"/> over this row, in <paramref name="configured"/>'s order), then the rest as they were.
    /// </summary>
    public static IReadOnlyList<LiveChannelEntry> ImportantFirst(IReadOnlyList<LiveChannelEntry> row, string folder, string? configured, IReadOnlyDictionary<string, LiveCheckEntry> checks)
    {
        var mains = MainFeeds(row.Select(c => new LiveChannelFile(c.Code, c.Name, folder, string.Empty)).ToList(), configured, checks)
            .Select(m => m.Code)
            .ToList();
        if (mains.Count == 0)
        {
            return row;
        }

        var byCode = row.GroupBy(c => c.Code, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        return mains.Select(code => byCode[code]).Concat(row.Where(c => !mains.Contains(c.Code))).ToList();
    }

    /// <summary>The programme on at <paramref name="now"/> in <paramref name="guide"/>; null when none.</summary>
    public static string? OnNow(IEnumerable<(string Title, DateTimeOffset Start, DateTimeOffset End)> guide, DateTimeOffset now)
        => guide.FirstOrDefault(p => p.Start <= now && now < p.End && p.Title.Length > 0).Title;

    /// <summary>
    /// Every channel file of the "En vivo" folders under <paramref name="liveRoot"/>, a channel in several folders once per
    /// folder ("Hoy en vivo" left out: its files are events). The stem is the file's path without extension.
    /// </summary>
    public static IReadOnlyList<LiveCardFile> AllFiles(string liveRoot)
    {
        if (!Directory.Exists(liveRoot))
        {
            return Array.Empty<LiveCardFile>();
        }

        return Directory.EnumerateDirectories(liveRoot)
            .Where(d => Path.GetFileName(d) != RecentLibraries.TodayFolder)
            .OrderBy(d => d, StringComparer.Ordinal)
            .SelectMany(d => Directory.EnumerateFiles(d, "*.strm").OrderBy(f => f, StringComparer.Ordinal).Select(f =>
            {
                var stem = Path.GetFileNameWithoutExtension(f);
                return FollowFiles.ShowIdOfFolder(stem) is { } code
                    ? new LiveCardFile(code, LiveCheckTask.ChannelName(stem), Path.GetFileName(d), Path.Combine(d, stem))
                    : null;
            }))
            .OfType<LiveCardFile>()
            .ToList();
    }

    /// <summary>
    /// The files showing the same broadcast as <paramref name="main"/>, which get its card: its own copies in every folder,
    /// and its backups -- feeds of the same channel (<see cref="ChannelKey"/>) for the same country ("WIN Sports HD" with
    /// "WIN Sports COL HD", "… #2"), not another country's ("ESPN 2 · AR", whose programmes differ) nor channels on air
    /// only during matches.
    /// </summary>
    public static IReadOnlyList<LiveCardFile> SameBroadcast(IReadOnlyList<LiveCardFile> files, LiveChannelFile main)
    {
        var key = ChannelKey(main.Name);
        var country = CountryOf(main.Name);
        return files
            .Where(f => f.Code == main.Code
                        || (ChannelKey(f.Name) == key && CountryOf(f.Name) == country && !new LiveChannelFile(f.Code, f.Name, f.Folder, string.Empty).EventsOnly))
            .ToList();
    }

    private static (DateTime At, string Root, IReadOnlyList<LiveCardFile> Files) _backupFiles = (DateTime.MinValue, string.Empty, Array.Empty<LiveCardFile>());

    /// <summary>
    /// The IPTV stream ids of the other feeds of the IPTV channel <paramref name="streamId"/>'s broadcast
    /// (<see cref="SameBroadcast"/>) in the "En vivo" folders under <paramref name="liveRoot"/>: what its playlist goes over
    /// to when the panel stalls. Not the hidden ones (<paramref name="hidden"/>), nor the portal's (another source
    /// altogether); plain names and HD first. The folders are listed at most once a minute.
    /// </summary>
    public static IReadOnlyList<int> BackupStreams(string liveRoot, string streamId, IReadOnlySet<string> hidden)
    {
        var cached = _backupFiles;
        if (cached.Root != liveRoot || DateTime.UtcNow - cached.At > TimeSpan.FromMinutes(1))
        {
            cached = (DateTime.UtcNow, liveRoot, AllFiles(liveRoot));
            _backupFiles = cached;
        }

        var code = "x" + streamId;
        if (cached.Files.FirstOrDefault(f => f.Code == code) is not { } own)
        {
            return Array.Empty<int>();
        }

        return SameBroadcast(cached.Files, new LiveChannelFile(own.Code, own.Name, own.Folder, string.Empty))
            .Where(f => f.Code != code && !hidden.Contains(f.Code) && f.Folder.StartsWith(IptvLive.FolderPrefix, StringComparison.Ordinal))
            .GroupBy(f => f.Code, StringComparer.Ordinal)
            .Select(g => g.First())
            .OrderBy(f => Numbered().IsMatch(f.Name))
            .ThenBy(f => Quality(f.Name))
            .ThenBy(f => f.Name, StringComparer.Ordinal)
            .Select(f => int.TryParse(IptvLive.StreamId(f.Code), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) ? id : -1)
            .Where(id => id > 0)
            .ToList();
    }

    /// <summary>
    /// Draws <paramref name="channel"/>'s card from <paramref name="segment"/> (the start of its newest segment) and puts it
    /// in place of the logo cards of every file of the same broadcast (<see cref="SameBroadcast"/>), each file's logo cards
    /// kept aside first. Returns whether it did; never throws but on cancellation.
    /// </summary>
    public async Task<bool> DrawAsync(LiveChannelFile channel, byte[] segment, IReadOnlyList<LiveCardFile> files, string dataPath, CancellationToken cancellationToken)
    {
        try
        {
            var targets = SameBroadcast(files, channel);
            var own = targets.FirstOrDefault(f => f.Code == channel.Code);
            if (own is null || await FrameAsync(segment, cancellationToken).ConfigureAwait(false) is not { } frame)
            {
                return false;
            }

            // The logo: the one kept aside, else the channel's own card (no live picture yet).
            var (keptSquare, _) = Kept(dataPath, channel.Code);
            var logoFile = File.Exists(keptSquare) ? keptSquare : own.Stem + ".jpg";
            var logo = File.Exists(logoFile) ? await File.ReadAllBytesAsync(logoFile, cancellationToken).ConfigureAwait(false) : null;
            var programme = await ProgrammeAsync(channel, dataPath, cancellationToken).ConfigureAwait(false);
            var squareCard = Collage.CollageRenderer.RenderLiveNow(frame, logo, programme, Collage.CollageRenderer.SquareSize, Collage.CollageRenderer.SquareSize);
            var wideCard = Collage.CollageRenderer.RenderLiveNow(frame, logo, programme, Collage.CollageRenderer.CardWidth, Collage.CollageRenderer.CardHeight);
            if (squareCard is null || wideCard is null)
            {
                return false;
            }

            foreach (var file in targets)
            {
                var square = file.Stem + ".jpg";
                var wide = file.Stem + LiveFiles.ThumbSuffix + ".jpg";
                if (!File.Exists(file.Stem + ".strm"))
                {
                    continue;
                }

                // Drawn: this file's logo cards are kept aside now, once per channel (the sync writes cards only when missing).
                var (fileSquare, fileWide) = Kept(dataPath, file.Code);
                Directory.CreateDirectory(Path.GetDirectoryName(fileSquare)!);
                if (!File.Exists(fileSquare) && File.Exists(square))
                {
                    File.Copy(square, fileSquare);
                }

                if (!File.Exists(fileWide) && File.Exists(wide))
                {
                    File.Copy(wide, fileWide);
                }

                await File.WriteAllBytesAsync(square, squareCard, cancellationToken).ConfigureAwait(false);
                await File.WriteAllBytesAsync(wide, wideCard, cancellationToken).ConfigureAwait(false);
                await RefreshAsync(file.Stem + ".strm", square, wide).ConfigureAwait(false);
            }

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Live pictures: {Channel}'s card couldn't be drawn", channel.Name);
            return false;
        }
    }

    /// <summary>
    /// Puts the logo cards back on every file of a channel that has a live card and whose broadcast isn't pictured any more
    /// (<paramref name="pictured"/>: the codes of the main feeds' broadcasts), or whose card is older than
    /// <see cref="Stale"/>. Returns the names put back. Never throws.
    /// </summary>
    /// <param name="keep">Channels whose card stays however old (someone is watching: the check that draws it was skipped).</param>
    public async Task<IReadOnlyList<string>> RestoreAsync(IReadOnlyList<LiveCardFile> files, IReadOnlySet<string> pictured, string dataPath, DateTimeOffset now, IReadOnlySet<string>? keep = null)
    {
        var restored = new List<string>();
        var folder = Path.Combine(dataPath, "portalito", "live-thumbs");
        if (!Directory.Exists(folder))
        {
            return restored;
        }

        foreach (var kept in Directory.EnumerateFiles(folder, "*.logo.jpg").ToList())
        {
            var code = Path.GetFileName(kept)[..^".logo.jpg".Length];
            try
            {
                var copies = files.Where(f => f.Code == code).ToList();
                var (keptSquare, keptWide) = Kept(dataPath, code);
                if (copies.Count == 0)
                {
                    // Not listed this time (a file being rewritten, a channel gone): kept, and dropped only weeks later.
                    if (now - File.GetLastWriteTimeUtc(keptSquare) > TimeSpan.FromDays(14))
                    {
                        File.Delete(keptSquare);
                        File.Delete(keptWide);
                    }

                    continue;
                }

                var fresh = copies.Any(f => File.Exists(f.Stem + ".jpg") && now - File.GetLastWriteTimeUtc(f.Stem + ".jpg") < Stale);
                if (pictured.Contains(code) && (fresh || keep?.Contains(code) == true))
                {
                    continue;
                }

                foreach (var copy in copies.Where(c => File.Exists(c.Stem + ".strm")))
                {
                    // Not for a copy whose channel file went meanwhile: lone images would be listed as photos.
                    File.Copy(keptSquare, copy.Stem + ".jpg", overwrite: true);
                    if (File.Exists(keptWide))
                    {
                        File.Copy(keptWide, copy.Stem + LiveFiles.ThumbSuffix + ".jpg", overwrite: true);
                    }

                    await RefreshAsync(copy.Stem + ".strm", copy.Stem + ".jpg", copy.Stem + LiveFiles.ThumbSuffix + ".jpg").ConfigureAwait(false);
                }

                File.Delete(keptSquare);
                File.Delete(keptWide);
                restored.Add(copies[0].Name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Live pictures: the logo card of {Code} couldn't be put back", code);
            }
        }

        return restored;
    }

    // Another country's feed ("ESPN 2 · AR HD", "FOX SPORTS 1 USA") after the plain one.
    private static readonly HashSet<string> Countries = new(StringComparer.Ordinal) { "AR", "US", "USA", "MX", "ES", "PE", "EC", "UY", "CL", "BR", "VE", "PY", "BO" };

    internal static bool Foreign(string name) => CountryOf(name).Length > 0;

    // The other countries a feed's name marks ("AR", "MX US"); empty for a home feed.
    private static string CountryOf(string name)
        => string.Join(' ', RecentLibraries.MatchKey(name).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(Countries.Contains).Order(StringComparer.Ordinal));

    // Full HD first, then HD, then the rest.
    private static int Quality(string name)
    {
        var key = RecentLibraries.MatchKey(name);
        return key.Contains(" FHD ", StringComparison.Ordinal) ? 0 : key.Contains(" HD ", StringComparison.Ordinal) ? 1 : 2;
    }

    /// <summary>Where a channel's logo cards are kept aside while its card shows a live picture.</summary>
    public static (string Square, string Wide) Kept(string dataPath, string code)
    {
        var folder = Path.Combine(dataPath, "portalito", "live-thumbs");
        return (Path.Combine(folder, code + ".logo.jpg"), Path.Combine(folder, code + ".logo-thumb.jpg"));
    }

    // The item's own primary and thumb, read again: same files, new content.
    private async Task RefreshAsync(string strm, string square, string wide)
    {
        if (_library.FindByPath(strm, false) is not BaseItem item)
        {
            return;
        }

        var changed = false;
        foreach (var (type, file) in new[] { (ImageType.Primary, square), (ImageType.Thumb, wide) })
        {
            var images = item.GetImages(type).ToList();
            var index = images.FindIndex(i => string.Equals(i.Path, file, StringComparison.Ordinal));
            if (index >= 0 && File.Exists(file))
            {
                item.SetImagePath(type, index, new MediaBrowser.Model.IO.FileSystemMetadata { FullName = file, LastWriteTimeUtc = File.GetLastWriteTimeUtc(file), Exists = true });
                changed = true;
            }
        }

        if (changed)
        {
            await item.UpdateToRepositoryAsync(ItemUpdateType.ImageUpdate, CancellationToken.None).ConfigureAwait(false);
        }
    }

    // The programme on now, from the guide kept for GuideKept: the IPTV account's short guide, or the portal's.
    // Then the public guide another process keeps (PublicGuideFile), when the portal and the account have none.
    private async Task<string?> ProgrammeAsync(LiveChannelFile channel, string dataPath, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (!_guides.TryGetValue(channel.Code, out var kept) || now - kept.At > GuideKept || OnNow(kept.Guide, now) is null)
        {
            kept = (now, await GuideAsync(channel, now, cancellationToken).ConfigureAwait(false));
            _guides[channel.Code] = kept;
        }

        return OnNow(kept.Guide, now) ?? OnNow(PublicGuide(Path.Combine(dataPath, "portalito", PublicGuideFile), channel.Name), now);
    }

    /// <summary>
    /// The file (under <c>portalito</c> in Jellyfin's data folder) a process outside the plugin may write with a public TV
    /// guide: <c>{"caracol": [["2026-12-17T15:00:00+00:00", "2026-12-17T16:00:00+00:00", "Día a Día"], ...], ...}</c>,
    /// keyed by channel name in lowercase without accents, quality or country marks (as <see cref="ChannelKey"/> reads it).
    /// </summary>
    public const string PublicGuideFile = "public-guide.json";

    /// <summary>The programmes the public guide file at <paramref name="path"/> lists for the channel called <paramref name="name"/>; empty without one.</summary>
    public static IReadOnlyList<(string Title, DateTimeOffset Start, DateTimeOffset End)> PublicGuide(string path, string name)
    {
        try
        {
            if (!File.Exists(path)
                || System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, List<List<string>>>>(File.ReadAllText(path)) is not { } guide
                || !guide.TryGetValue(ChannelKey(name).Trim().ToLowerInvariant(), out var programmes))
            {
                return Array.Empty<(string, DateTimeOffset, DateTimeOffset)>();
            }

            return programmes
                .Where(p => p is { Count: >= 3 } && p[2] is not null && DateTimeOffset.TryParse(p[0], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _) && DateTimeOffset.TryParse(p[1], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _))
                .Select(p => (p[2], DateTimeOffset.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture), DateTimeOffset.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture)))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return Array.Empty<(string, DateTimeOffset, DateTimeOffset)>();
        }
    }

    private async Task<IReadOnlyList<(string Title, DateTimeOffset Start, DateTimeOffset End)>> GuideAsync(LiveChannelFile channel, DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            var services = _services.Get();
            if (channel.Iptv)
            {
                return services.Xtream is { } xtream && int.TryParse(IptvLive.StreamId(channel.Code), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)
                    ? await xtream.Client.GetShortEpgAsync(id, 4, cancellationToken).ConfigureAwait(false)
                    : Array.Empty<(string, DateTimeOffset, DateTimeOffset)>();
            }

            var response = await services.Portal.EpgAsync(channel.Code, cancellationToken: cancellationToken).ConfigureAwait(false);
            return response.IsSuccess
                ? EpgMapper.Map(response.Data!, channel.Code, services.EpgTimeZone ?? TimeZoneInfo.Local, now.UtcDateTime.AddHours(-6), now.UtcDateTime.AddHours(12))
                    .Select(p => (p.Name ?? string.Empty, new DateTimeOffset(p.StartDate, TimeSpan.Zero), new DateTimeOffset(p.EndDate, TimeSpan.Zero)))
                    .ToList()
                : Array.Empty<(string, DateTimeOffset, DateTimeOffset)>();
        }
        catch (Exception ex) when (ex is Portal.PortalException or Xtream.XtreamException or HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException)
        {
            // A card without the programme, not no card.
            _logger.LogDebug(ex, "Live pictures: no guide for {Channel}", channel.Name);
            return Array.Empty<(string, DateTimeOffset, DateTimeOffset)>();
        }
    }

    // One frame of the segment, as JPEG, by the server's own ffmpeg (no hardware: a decode of one frame).
    private async Task<byte[]?> FrameAsync(byte[] segment, CancellationToken cancellationToken)
    {
        if (_ffmpeg() is not { Length: > 0 } ffmpeg)
        {
            return null;
        }

        var start = new ProcessStartInfo(ffmpeg) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in new[] { "-hide_banner", "-loglevel", "error", "-f", "mpegts", "-i", "pipe:0", "-frames:v", "1", "-vf", "scale=1280:-2", "-q:v", "3", "-f", "image2", "-c:v", "mjpeg", "pipe:1" })
        {
            start.ArgumentList.Add(argument);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(FrameTimeout);
        using var process = Process.Start(start);
        if (process is null)
        {
            return null;
        }

        try
        {
            var feed = Task.Run(
                async () =>
                {
                    try
                    {
                        await process.StandardInput.BaseStream.WriteAsync(segment, deadline.Token).ConfigureAwait(false);
                    }
                    catch (IOException)
                    {
                        // ffmpeg had its frame and stopped reading.
                    }
                    finally
                    {
                        try
                        {
                            process.StandardInput.Close();
                        }
                        catch (IOException)
                        {
                            // Same: the pipe is closed already.
                        }
                    }
                },
                deadline.Token);
            using var output = new MemoryStream();
            var read = process.StandardOutput.BaseStream.CopyToAsync(output, deadline.Token);
            var errors = process.StandardError.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            await read.ConfigureAwait(false);
            await feed.ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            return process.ExitCode == 0 && output.Length > 1000 ? output.ToArray() : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null; // took too long
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }

    [GeneratedRegex(@"#\s*\d+|\([^)]*\)")]
    private static partial Regex FeedNumber();

    [GeneratedRegex(@"#\s*\d+")]
    private static partial Regex Numbered();
}

/// <summary>One channel file of an "En vivo" folder: its code, name, folder, and path without extension.</summary>
public sealed record LiveCardFile(string Code, string Name, string Folder, string Stem);
