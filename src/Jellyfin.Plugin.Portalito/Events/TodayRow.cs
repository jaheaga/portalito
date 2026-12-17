using System.Globalization;
using System.Xml.Linq;
using Jellyfin.Plugin.Portalito.Following;
using Jellyfin.Plugin.Portalito.Recent;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Events;

/// <summary>
/// The files of the "Hoy en vivo" library (<see cref="RecentLibraries.Today"/>): one card per featured event showing now
/// or later today, soonest first, for the apps that have no "Destacados" banner. Each is a copy of its channel's
/// "En vivo" file (the same <c>.strm</c>, so it plays as the channel does) under the event's title, with a card cut from
/// the event's picture (<see cref="Collage.CollageRenderer.RenderEventCard"/>): square as its primary image, wide as its
/// thumb, redrawn when the picture changes ("PRÓXIMO" to "EN VIVO" at the start). An event for some people only stays out
/// (a library is shared whole), and so does one on a Live TV channel (no file to copy).
/// </summary>
public sealed class TodayRow
{
    /// <summary>The extension of the file that records which picture a card was cut from, and when that picture was written.</summary>
    public const string SourceExtension = ".source";

    private readonly FeaturedEvents _events;
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly IFileSystem _fileSystem;
    private readonly ILogger _logger;
    private string? _lastSaid;

    // Files written but not yet seen by a scan that worked: kept across looks, so a scan that failed (or found no library
    // yet) is done on the next one.
    private bool _dirty;

    // Jellyfin's data folder, from the last look (for the logo cards kept aside under it).
    private string? _dataPath;

    // Pictures that didn't decode, by their source line: not read again every look.
    private readonly HashSet<string> _undecodable = new(StringComparer.Ordinal);

    public TodayRow(FeaturedEvents events, ILibraryManager library, IUserManager users, IFileSystem fileSystem, ILogger<TodayRow> logger)
    {
        _events = events;
        _library = library;
        _users = users;
        _fileSystem = fileSystem;
        _logger = logger;
    }

    /// <summary>
    /// The events the row holds at <paramref name="now"/>: today's, from the start of the day (Colombia's) whatever their
    /// lead, and any still on, until they end; for everyone; soonest first.
    /// </summary>
    public static IReadOnlyList<FeaturedEvent> Pick(IEnumerable<FeaturedEvent> all, DateTimeOffset now)
    {
        var today = now.ToOffset(FeaturedEvents.DefaultOffset).Date;
        return all
            .Where(e => now < e.End && e.Users is not { Count: > 0 } && (e.LiveAt(now) || e.Start.ToOffset(FeaturedEvents.DefaultOffset).Date == today))
            .OrderBy(e => e.Start)
            .ThenBy(e => e.Id, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>A time as the family reads it: "3:00 p. m." (Colombia's time).</summary>
    public static string Time(DateTimeOffset at)
    {
        var local = at.ToOffset(FeaturedEvents.DefaultOffset);
        var hour = local.Hour % 12 == 0 ? 12 : local.Hour % 12;
        return hour.ToString(CultureInfo.InvariantCulture) + ":" + local.Minute.ToString("00", CultureInfo.InvariantCulture) + (local.Hour < 12 ? " a. m." : " p. m.");
    }

    /// <summary>The card's line: "En vivo ahora · Ida · Win Sports+" once it started, else "Hoy 7:30 p. m. · Ida · Win Sports+".</summary>
    public static string Line(FeaturedEvent featured, DateTimeOffset now)
        => (featured.LiveAt(now) ? "En vivo ahora" : "Hoy " + Time(featured.Start))
           + (string.IsNullOrWhiteSpace(featured.Subtitle) ? string.Empty : " · " + featured.Subtitle.Trim());

    /// <summary>The event's NFO: its title, its line as the plot, and <paramref name="added"/> to keep the row's order.</summary>
    public static string Nfo(FeaturedEvent featured, DateTimeOffset now, DateTime added)
        => FollowFiles.Serialize(new XElement(
            "movie",
            new XElement("title", featured.Title),
            new XElement("plot", Line(featured, now)),
            new XElement("genre", "En vivo"),
            new XElement("dateadded", added.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)),
            new XElement("uniqueid", new XAttribute("type", FollowFiles.ProviderKey), new XAttribute("default", "true"), "event-" + featured.Id),
            new XElement("tag", FollowFiles.HiddenTag)));

    /// <summary>
    /// Writes the row's files for <paramref name="now"/> and scans the library when any changed (or a scan is still owed).
    /// Nothing when the library is switched off or not created yet (the sync creates it), or while the sync or the
    /// cleaner holds it. Never throws.
    /// </summary>
    public async Task SyncAsync(DateTimeOffset now, string dataPath, CancellationToken cancellationToken)
    {
        // The library's lock, as the sync and the cleaner take it: a library being switched off isn't written into.
        _dataPath = dataPath;
        var gate = LibraryCleaner.Lock(RecentLibraries.Today.MarkerFile);
        if (!await gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            if (Plugin.Instance?.Configuration is not { } config
                || !config.LibrariesEnabled
                || LibraryPresets.Disabled(config.DisabledLibraries).Contains(RecentLibraries.TodayKey))
            {
                return;
            }

            var root = RecentLibraries.TodayRoot(config, dataPath);
            if (!File.Exists(Path.Combine(root, RecentLibraries.Today.MarkerFile)))
            {
                return;
            }

            var liveRoot = RecentLibraries.LiveRoot(config, dataPath) + Path.DirectorySeparatorChar;
            var changed = false;
            var wanted = new HashSet<string>(StringComparer.Ordinal);
            var day = now.ToOffset(FeaturedEvents.DefaultOffset).DateTime;
            foreach (var featured in Pick(_events.All, now))
            {
                if (_library.GetItemById(featured.ChannelItemId) is not Video channel
                    || channel.Path is not { Length: > 0 } channelPath
                    || !channelPath.StartsWith(liveRoot, StringComparison.Ordinal)
                    || channelPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                    || !File.Exists(channelPath)
                    || FollowFiles.ShowIdOfFolder(Path.GetFileNameWithoutExtension(channelPath)) is not { } code)
                {
                    continue;
                }

                var stem = FollowFiles.ShowFolder(featured.Title, code);
                if (!wanted.Add(stem))
                {
                    continue;
                }

                changed |= WriteIfChanged(Path.Combine(root, stem + ".strm"), await File.ReadAllTextAsync(channelPath, cancellationToken).ConfigureAwait(false));
                changed |= WriteIfChanged(Path.Combine(root, stem + ".nfo"), Nfo(featured, now, RecentPlanner.RankAdded(day, wanted.Count - 1)));
                changed |= await CardAsync(featured, now, root, stem, channelPath, cancellationToken).ConfigureAwait(false);
            }

            foreach (var stale in LiveFiles.Stale(Directory.EnumerateFiles(root).Select(Path.GetFileName).OfType<string>().ToList(), wanted))
            {
                File.Delete(Path.Combine(root, stale));
                changed = true;
            }

            _dirty |= changed;
            var host = new FollowLibrary(_library, _users, _logger, RecentLibraries.Today);
            if (host.Find(root) is not { } library)
            {
                return; // not created yet: the files wait for it (_dirty stays)
            }

            if (!_dirty)
            {
                // As the "En vivo" sync does: a library that lists fewer videos than it has files is scanned again.
                var indexed = _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { Jellyfin.Data.Enums.BaseItemKind.Video }, AncestorIds = new[] { library.Id } }).Count;
                if (indexed == wanted.Count)
                {
                    return;
                }
            }

            await host.ScanAsync(library, new DirectoryService(_fileSystem), cancellationToken).ConfigureAwait(false);
            LiveFiles.RemoveCardPhotos(_library, library);
            _dirty = false;

            var said = string.Join(", ", wanted);
            if (said != _lastSaid)
            {
                _lastSaid = said;
                _logger.LogInformation("Events: \"{Library}\" now holds {Count} events{List}", RecentLibraries.Today.Name, wanted.Count, wanted.Count > 0 ? ": " + said : string.Empty);
            }
        }
        catch (Exception ex)
        {
            // Anything, a cancellation from inside Jellyfin's scan too: the clock's look (and an administrator's save
            // waiting on it) must go on.
            _logger.LogWarning(ex, "Events: the \"{Library}\" row couldn't be written; trying again shortly", RecentLibraries.Today.Name);
        }
        finally
        {
            gate.Release();
        }
    }

    // The card cut from the picture the event shows now, redrawn only when that picture changed; the channel's own cards
    // when the event has no picture. Returns whether a file changed.
    private async Task<bool> CardAsync(FeaturedEvent featured, DateTimeOffset now, string root, string stem, string channelPath, CancellationToken cancellationToken)
    {
        var square = Path.Combine(root, stem + ".jpg");
        var wide = Path.Combine(root, stem + LiveFiles.ThumbSuffix + ".jpg");
        var sourceFile = Path.Combine(root, stem + SourceExtension);
        var picture = _events.ImagePathAt(featured, now) is { } at && File.Exists(at) ? at : _events.ImagePath(featured);
        var source = string.Empty;
        byte[]? squareBytes = null, wideBytes = null;
        if (picture is not null && File.Exists(picture))
        {
            source = picture + "|" + File.GetLastWriteTimeUtc(picture).Ticks.ToString(CultureInfo.InvariantCulture);
            if (Current(sourceFile, source, square, wide))
            {
                return false;
            }

            if (!_undecodable.Contains(source))
            {
                var banner = await File.ReadAllBytesAsync(picture, cancellationToken).ConfigureAwait(false);
                squareBytes = Collage.CollageRenderer.RenderEventCard(banner, Collage.CollageRenderer.SquareSize, Collage.CollageRenderer.SquareSize);
                wideBytes = Collage.CollageRenderer.RenderEventCard(banner, Collage.CollageRenderer.CardWidth, Collage.CollageRenderer.CardHeight);
                if (squareBytes is null || wideBytes is null)
                {
                    _undecodable.Add(source);
                }
            }
        }
        if (squareBytes is null || wideBytes is null)
        {
            // The channel's own cards, next to its file (redrawn when the channel's card is: a logo found later).
            var channelStem = Path.Combine(Path.GetDirectoryName(channelPath)!, Path.GetFileNameWithoutExtension(channelPath));

            // Its logo cards, not a live picture (Live.LiveThumbs keeps the logo ones aside meanwhile).
            var code = FollowFiles.ShowIdOfFolder(Path.GetFileNameWithoutExtension(channelPath));
            var (keptSquare, keptWide) = code is null || _dataPath is null ? (string.Empty, string.Empty) : Live.LiveThumbs.Kept(_dataPath, code);
            var channelCard = File.Exists(keptSquare) ? keptSquare : channelStem + ".jpg";
            var channelWide = File.Exists(keptWide) ? keptWide : channelStem + LiveFiles.ThumbSuffix + ".jpg";
            source = "channel|" + channelPath + "|" + (File.Exists(channelCard) ? File.GetLastWriteTimeUtc(channelCard).Ticks.ToString(CultureInfo.InvariantCulture) : "-");
            if (Current(sourceFile, source, square, wide))
            {
                return false;
            }

            squareBytes = File.Exists(channelCard) ? await File.ReadAllBytesAsync(channelCard, cancellationToken).ConfigureAwait(false) : null;
            wideBytes = File.Exists(channelWide) ? await File.ReadAllBytesAsync(channelWide, cancellationToken).ConfigureAwait(false) : null;
            if (squareBytes is null || wideBytes is null)
            {
                return false;
            }
        }

        await File.WriteAllBytesAsync(square, squareBytes, cancellationToken).ConfigureAwait(false);
        await File.WriteAllBytesAsync(wide, wideBytes, cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(sourceFile, source, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static bool Current(string sourceFile, string source, string square, string wide)
        => File.Exists(square) && File.Exists(wide) && File.Exists(sourceFile) && File.ReadAllText(sourceFile) == source;

    private static bool WriteIfChanged(string path, string content)
    {
        if (File.Exists(path) && File.ReadAllText(path) == content)
        {
            return false;
        }

        File.WriteAllText(path, content);
        return true;
    }
}
