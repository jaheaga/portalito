using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediaBrowser.Common.Configuration;

namespace Jellyfin.Plugin.Portalito.Events;

/// <summary>
/// A live event shown first in "Destacados" while it lasts (owner decision 2026-12-13): a match on a live channel, with
/// its own title, line and picture. Kept in <see cref="FeaturedEvents"/>, apart from the plugin settings, so adding one
/// never starts a library sync.
/// </summary>
public sealed record FeaturedEvent
{
    /// <summary>Gets the event's id (a short slug of its title and start).</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>Gets the title shown instead of the channel's name ("Final: Santa Fe vs. Bucaramanga").</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>Gets the line under the title ("Vuelta · 7:30 p. m. · Win Sports+").</summary>
    public string? Subtitle { get; init; }

    /// <summary>Gets the name of the live channel the event plays on, as Jellyfin lists it.</summary>
    public string Channel { get; init; } = string.Empty;

    /// <summary>Gets the channel item the name resolved to when the event was saved.</summary>
    public Guid ChannelItemId { get; init; }

    /// <summary>Gets when the event starts.</summary>
    public DateTimeOffset Start { get; init; }

    /// <summary>Gets when the event ends: it leaves "Destacados" then.</summary>
    public DateTimeOffset End { get; init; }

    /// <summary>Gets how many minutes before <see cref="Start"/> it shows up.</summary>
    public int LeadMinutes { get; init; } = FeaturedEvents.DefaultLeadMinutes;

    /// <summary>Gets the user names it is for; empty means everyone who can watch live TV.</summary>
    public IReadOnlyList<string> Users { get; init; } = Array.Empty<string>();

    /// <summary>Gets a value indicating whether a notice goes out at <see cref="Start"/> to people in the app watching nothing.</summary>
    public bool Notify { get; init; }

    /// <summary>Gets a value indicating whether that notice went out.</summary>
    public bool Notified { get; init; }

    /// <summary>Gets the event's picture file (16:9 JPEG) under <see cref="FeaturedEvents.ImageFolder"/>, if any.</summary>
    public string? Image { get; init; }

    /// <summary>Gets the picture for the hours before the start ("PRÓXIMO"), if any; <see cref="Image"/> from the start.</summary>
    public string? ImageSoon { get; init; }

    /// <summary>Gets where the picture came from (page, image, card, channel), for the list.</summary>
    public string? ImageSource { get; init; }

    /// <summary>Gets a value indicating whether the picture is on the channel item right now (<see cref="EventClock"/>).</summary>
    public bool Applied { get; init; }

    /// <summary>Whether the event has started at <paramref name="now"/>.</summary>
    public bool LiveAt(DateTimeOffset now) => now >= Start;

    /// <summary>Whether the event shows at <paramref name="now"/>: from <see cref="LeadMinutes"/> before its start to its end.</summary>
    public bool ShownAt(DateTimeOffset now) => now >= Start.AddMinutes(-Math.Max(LeadMinutes, 0)) && now < End;

    /// <summary>Whether the event is for the user called <paramref name="userName"/>.</summary>
    public bool IsFor(string userName) => Users is not { Count: > 0 } users || users.Any(u => string.Equals(u?.Trim(), userName, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// The featured events (<see cref="FeaturedEvent"/>): <c>portalito/eventos.json</c> under Jellyfin's data folder, with
/// their pictures in <c>portalito/eventos/</c>. Read once, kept in memory, written whole on every change (temp file and
/// move), so the "Destacados" endpoint never touches the disk.
/// </summary>
public sealed class FeaturedEvents
{
    /// <summary>Minutes an event shows up before its start, unless it says otherwise: from the morning of an evening match (owner, 2026-12-13).</summary>
    public const int DefaultLeadMinutes = 12 * 60;

    /// <summary>An event this long over is dropped with its picture.</summary>
    public static readonly TimeSpan KeepAfterEnd = TimeSpan.FromDays(7);

    /// <summary>Colombia's offset: times given without one are read in it (the owner's and the family's time).</summary>
    public static readonly TimeSpan DefaultOffset = TimeSpan.FromHours(-5);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly object _gate = new();
    private readonly string _file;
    private List<FeaturedEvent>? _events;

    public FeaturedEvents(IApplicationPaths paths)
        : this(Path.Combine(paths.DataPath, "portalito"))
    {
    }

    /// <summary>Initializes a new instance of the <see cref="FeaturedEvents"/> class over <paramref name="folder"/> (tests).</summary>
    public FeaturedEvents(string folder)
    {
        _file = Path.Combine(folder, "eventos.json");
        ImageFolder = Path.Combine(folder, "eventos");
    }

    /// <summary>Gets the folder the events' pictures are kept in.</summary>
    public string ImageFolder { get; }

    /// <summary>Gets every event, soonest first.</summary>
    public IReadOnlyList<FeaturedEvent> All
    {
        get
        {
            lock (_gate)
            {
                return Load().OrderBy(e => e.Start).ToList();
            }
        }
    }

    /// <summary>
    /// The events showing at <paramref name="now"/> for <paramref name="userName"/>, soonest first, one per channel
    /// (<see cref="OnePerChannel"/>).
    /// </summary>
    public IReadOnlyList<FeaturedEvent> Shown(DateTimeOffset now, string userName)
        => OnePerChannel(All.Where(e => e.ShownAt(now) && e.IsFor(userName)), now);

    /// <summary>
    /// Of the events showing at once on the same channel (one still on while the next one's lead has begun), the one that
    /// counts: the one already started (the latest to start), else the soonest. Its picture is the channel's, and it alone
    /// is listed (two items with the same id in one row would confuse a client).
    /// </summary>
    public static IReadOnlyList<FeaturedEvent> OnePerChannel(IEnumerable<FeaturedEvent> shown, DateTimeOffset now)
        => shown
            .GroupBy(e => e.ChannelItemId)
            .Select(g => g.Where(e => e.Start <= now).OrderByDescending(e => e.Start).FirstOrDefault() ?? g.OrderBy(e => e.Start).First())
            .OrderBy(e => e.Start)
            .ToList();

    /// <summary>The event with <paramref name="id"/>, if any.</summary>
    public FeaturedEvent? Get(string id) => All.FirstOrDefault(e => e.Id == id);

    /// <summary>Adds the event, or replaces the one with its id.</summary>
    public void Put(FeaturedEvent featured)
    {
        lock (_gate)
        {
            var list = Load();
            list.RemoveAll(e => e.Id == featured.Id);
            list.Add(featured);
            Save(list);
        }
    }

    /// <summary>Changes the event with <paramref name="id"/>, if it's still there.</summary>
    public FeaturedEvent? Update(string id, Func<FeaturedEvent, FeaturedEvent> change)
    {
        lock (_gate)
        {
            var list = Load();
            var at = list.FindIndex(e => e.Id == id);
            if (at < 0)
            {
                return null;
            }

            list[at] = change(list[at]);
            Save(list);
            return list[at];
        }
    }

    /// <summary>Removes the event with <paramref name="id"/>; returns it, if it was there.</summary>
    public FeaturedEvent? Remove(string id)
    {
        lock (_gate)
        {
            var list = Load();
            var gone = list.FirstOrDefault(e => e.Id == id);
            if (gone is not null)
            {
                list.Remove(gone);
                Save(list);
            }

            return gone;
        }
    }

    /// <summary>The full path of an event's picture, if it has one.</summary>
    public string? ImagePath(FeaturedEvent featured) => Picture(featured.Image);

    /// <summary>The picture the event shows at <paramref name="now"/>: "PRÓXIMO" before its start (when it has one), "EN VIVO" after.</summary>
    public string? ImagePathAt(FeaturedEvent featured, DateTimeOffset now) => (featured.LiveAt(now) ? null : Picture(featured.ImageSoon)) ?? Picture(featured.Image);

    /// <summary>Every picture file of the event.</summary>
    public IReadOnlyList<string> ImagePaths(FeaturedEvent featured) => new[] { Picture(featured.Image), Picture(featured.ImageSoon) }.OfType<string>().ToList();

    private string? Picture(string? name) => name is { Length: > 0 } ? Path.Combine(ImageFolder, Path.GetFileName(name)) : null;

    /// <summary>
    /// Reads a time: ISO 8601 with an offset, or <c>yyyy-MM-dd HH:mm</c> in Colombia's time (<see cref="DefaultOffset"/>).
    /// Null when it doesn't read.
    /// </summary>
    public static DateTimeOffset? ParseTime(string? text)
    {
        var value = text?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (DateTime.TryParseExact(value, new[] { "yyyy-MM-dd HH:mm", "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            return new DateTimeOffset(local, DefaultOffset);
        }

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) && HasOffset(value) ? parsed : null;
    }

    private static bool HasOffset(string value)
        => value.EndsWith('Z') || value.EndsWith('z') || (value.Length > 6 && (value[^6] is '+' or '-') && value[^3] == ':');

    /// <summary>An id for an event: its title's letters and digits, and its start day and time (<c>final-santa-fe-20261216-1830</c>).</summary>
    public static string MakeId(string title, DateTimeOffset start)
    {
        var slug = new string(Recent.RecentLibraries.Slug(title).Take(40).ToArray()).Trim('-');
        return (slug.Length == 0 ? "evento" : slug) + "-" + start.ToOffset(DefaultOffset).ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
    }

    /// <summary>The events as JSON (tests and the file).</summary>
    public static string Write(IEnumerable<FeaturedEvent> events) => JsonSerializer.Serialize(events, Json);

    /// <summary>Events read back from <see cref="Write"/>; an unreadable text reads as none.</summary>
    public static List<FeaturedEvent> Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new List<FeaturedEvent>();
        }

        try
        {
            return (JsonSerializer.Deserialize<List<FeaturedEvent>>(json, Json) ?? new List<FeaturedEvent>())
                .Where(e => e is not null && e.Id.Length > 0)
                .ToList();
        }
        catch (JsonException)
        {
            return new List<FeaturedEvent>();
        }
    }

    private List<FeaturedEvent> Load()
    {
        if (_events is null)
        {
            try
            {
                _events = File.Exists(_file) ? Read(File.ReadAllText(_file)) : new List<FeaturedEvent>();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _events = new List<FeaturedEvent>();
            }
        }

        return _events;
    }

    private void Save(List<FeaturedEvent> list)
    {
        _events = list;
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        var temp = _file + ".tmp";
        File.WriteAllText(temp, Write(list));
        File.Move(temp, _file, overwrite: true);
    }
}
