using System.Xml.Linq;
using Jellyfin.Plugin.Portalito.Recent;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class RotationTests : IDisposable
{
    private static readonly DateTime Today = new(2026, 12, 6, 4, 0, 0);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ptl-rotation-" + Guid.NewGuid().ToString("N"));

    private static IReadOnlyList<(string Id, DateTime Released)> Titles(int count)
        => Enumerable.Range(1, count).Select(i => ("T" + i, new DateTime(2020, 1, 1).AddDays(i))).ToList();

    [Fact]
    public void The_newest_titles_lead_then_the_days_picks()
    {
        var front = Rotation.Front(Titles(100), "genre-action", Today);

        Assert.Equal(Rotation.Lead + Rotation.Picks, front.Count);
        Assert.Equal(new[] { "T100", "T99", "T98", "T97" }, front.Take(Rotation.Lead));
        Assert.Equal(front.Count, front.Distinct().Count());
    }

    [Fact]
    public void The_draw_is_the_same_all_day_and_changes_the_next()
    {
        var titles = Titles(100);

        Assert.Equal(Rotation.Front(titles, "genre-action", Today), Rotation.Front(titles, "genre-action", Today.AddHours(15)));
        Assert.NotEqual(Rotation.Front(titles, "genre-action", Today).Skip(Rotation.Lead), Rotation.Front(titles, "genre-action", Today.AddDays(1)).Skip(Rotation.Lead));
        Assert.NotEqual(Rotation.Front(titles, "genre-action", Today).Skip(Rotation.Lead), Rotation.Front(titles, "genre-comedy", Today).Skip(Rotation.Lead));
    }

    [Fact]
    public void A_small_library_puts_everything_in_front()
        => Assert.Equal(3, Rotation.Front(Titles(3), "x", Today).Count);

    [Fact]
    public void Titles_at_the_front_are_redated_and_go_back_to_their_own_date_when_they_leave()
    {
        var folders = new Dictionary<string, string>();
        for (var i = 1; i <= 30; i++)
        {
            var folder = "M" + i;
            Directory.CreateDirectory(Path.Combine(_root, folder));
            File.WriteAllText(Path.Combine(_root, folder, RecentFiles.MovieStem + ".nfo"), $"<movie><title>M{i}</title><dateadded>{new DateTime(2020, 1, 1).AddDays(i):yyyy-MM-dd} 00:00:00</dateadded></movie>");
            folders["M" + i] = folder;
        }

        Assert.True(Rotation.Apply(_root, folders, "lib", Today));
        var front = Rotation.Front(folders.Keys.Select(id => (id, new DateTime(2020, 1, 1).AddDays(int.Parse(id[1..])))).ToList(), "lib", Today);
        Assert.Equal("2026-12-06 12:00:00", Added("M30"));
        Assert.Equal(RecentPlanner.RankAdded(Today, 5).ToString("yyyy-MM-dd HH:mm:ss"), Added(front[5]));
        Assert.True(File.Exists(Path.Combine(_root, front[5], Rotation.NaturalMark)));

        // Same day again: nothing to do.
        Assert.False(Rotation.Apply(_root, folders, "lib", Today.AddHours(2)));

        // Next day: whoever left the front is back on its own date, its mark gone.
        Rotation.Apply(_root, folders, "lib", Today.AddDays(1));
        var next = Rotation.Front(folders.Keys.Select(id => (id, new DateTime(2020, 1, 1).AddDays(int.Parse(id[1..])))).ToList(), "lib", Today.AddDays(1));
        var left = front.First(id => !next.Contains(id));
        Assert.Equal(new DateTime(2020, 1, 1).AddDays(int.Parse(left[1..])).ToString("yyyy-MM-dd HH:mm:ss"), Added(left));
        Assert.False(File.Exists(Path.Combine(_root, left, Rotation.NaturalMark)));
    }

    private string? Added(string folder)
        => XDocument.Load(Path.Combine(_root, folder, RecentFiles.MovieStem + ".nfo")).Root?.Element("dateadded")?.Value;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }
}
