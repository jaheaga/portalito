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
    public void Only_just_released_titles_lead_and_at_most_two()
    {
        var titles = Titles(100)
            .Append(("New1", Today.Date.AddDays(-3)))
            .Append(("New2", Today.Date.AddDays(-10)))
            .Append(("New3", Today.Date.AddDays(-20)))
            .Append(("Old", Today.Date.AddDays(-45)))
            .ToList();

        var front = Rotation.Front(titles, "genre-action", Today);

        Assert.Equal(Rotation.Size, front.Count);
        Assert.Equal(new[] { "New1", "New2" }, front.Take(Rotation.Lead));
        Assert.Equal(front.Count, front.Distinct().Count());

        // Nothing just released: the whole front is drawn.
        Assert.DoesNotContain("T100", Rotation.Front(Titles(100), "genre-action", Today).Take(1));
    }

    [Fact]
    public void The_draw_is_the_same_all_day_and_changes_the_next()
    {
        var titles = Titles(100);

        Assert.Equal(Rotation.Front(titles, "genre-action", Today), Rotation.Front(titles, "genre-action", Today.AddHours(15)));
        Assert.NotEqual(Rotation.Front(titles, "genre-action", Today), Rotation.Front(titles, "genre-action", Today.AddDays(1)));
        Assert.NotEqual(Rotation.Front(titles, "genre-action", Today), Rotation.Front(titles, "genre-comedy", Today));
    }

    [Fact]
    public void About_a_third_of_the_front_changes_each_day_and_its_order_is_new()
    {
        var titles = Titles(150);
        var days = Enumerable.Range(0, 60).Select(d => Rotation.Front(titles, "platform-x", Today.AddDays(d))).ToList();

        var changed = days.Zip(days.Skip(1), (a, b) => b.Count(id => !a.Contains(id))).ToList();
        var sameOrder = days.Zip(days.Skip(1), (a, b) => a.Intersect(b).SequenceEqual(b.Intersect(a))).Count(x => x);

        // Every day something new, never the whole row; on average about a third.
        Assert.All(changed, c => Assert.InRange(c, 1, Rotation.Size - 2));
        Assert.InRange(changed.Average(), Rotation.Size * 0.2, Rotation.Size * 0.45);
        Assert.True(sameOrder < 5, $"the order stayed the same on {sameOrder} of 59 days");

        // A title keeps its place for a few days, not one.
        var runs = titles.SelectMany(t => Runs(days.Select(f => f.Contains(t.Id)))).ToList();
        Assert.InRange(runs.Average(), 2.0, 4.5);
    }

    [Fact]
    public void A_ranked_row_moves_a_few_places_a_day_and_keeps_the_best_near_the_top()
    {
        var ranked = Enumerable.Range(0, 60).Select(i => "R" + i).ToList();

        var today = Rotation.Jitter(ranked, "novedades-peliculas", Today);
        var later = Rotation.Jitter(ranked, "novedades-peliculas", Today.AddHours(15));
        var tomorrow = Rotation.Jitter(ranked, "novedades-peliculas", Today.AddDays(1));

        Assert.Equal(Enumerable.Range(0, 60), today.Values.OrderBy(p => p));
        Assert.Equal(today, later);
        Assert.NotEqual(ranked.Select(id => today[id]), ranked.Select(id => tomorrow[id]));
        Assert.All(ranked, id => Assert.InRange(today[id] - int.Parse(id[1..]), -(int)Rotation.Spread, (int)Rotation.Spread));
        Assert.True(today["R0"] < Rotation.Spread);
    }

    private static IEnumerable<int> Runs(IEnumerable<bool> present)
    {
        var run = 0;
        foreach (var p in present)
        {
            if (p)
            {
                run++;
            }
            else if (run > 0)
            {
                yield return run;
                run = 0;
            }
        }

        if (run > 0)
        {
            yield return run;
        }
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
        Assert.Equal("2026-12-06 12:00:00", Added(front[0]));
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
