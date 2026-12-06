using Jellyfin.Plugin.Portalito.Collage;
using Jellyfin.Plugin.Portalito.Recent;
using SkiaSharp;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class RankedCardsTests : IDisposable
{
    private static readonly DateTime Today = new(2026, 12, 6, 4, 0, 0);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ptl-ranked-" + Guid.NewGuid().ToString("N"));

    private static byte[] Solid(SKColor color)
    {
        using var bitmap = new SKBitmap(640, 360);
        bitmap.Erase(color);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private Dictionary<string, string> Library(int count)
    {
        var folders = new Dictionary<string, string>();
        for (var i = 0; i < count; i++)
        {
            var dir = Path.Combine(_root, "T" + i);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, RecentFiles.MovieStem + ".nfo"), $"<movie><dateadded>{RecentPlanner.RankAdded(Today, i):yyyy-MM-dd HH:mm:ss}</dateadded></movie>");
            File.WriteAllBytes(Path.Combine(dir, "landscape.png"), Solid(new SKColor((byte)(i * 20), 40, 90)));
            folders["T" + i] = "T" + i;
        }

        return folders;
    }

    [Fact]
    public void The_card_carries_its_place_and_stays_landscape()
    {
        var card = CollageRenderer.RenderRanked(Solid(SKColors.SteelBlue), 3)!;
        using var bitmap = SKBitmap.Decode(card);

        Assert.Equal(1280, bitmap.Width);
        Assert.Equal(720, bitmap.Height);
        Assert.Null(CollageRenderer.RenderRanked(new byte[] { 1, 2, 3 }, 1));
    }

    [Fact]
    public void The_ten_get_numbers_others_keep_their_image_and_a_new_day_redraws_only_moved_ones()
    {
        var folders = Library(12);

        Assert.True(RankedCards.Apply(_root, folders, Today, 10));
        Assert.True(File.Exists(Path.Combine(_root, "T0", "landscape.jpg")));
        Assert.False(File.Exists(Path.Combine(_root, "T0", "landscape.png")));
        Assert.Equal("1", File.ReadAllText(Path.Combine(_root, "T0", RankedCards.RankMark)).Split('|')[0].Split(':')[1]);
        Assert.True(File.Exists(Path.Combine(_root, "T10", "landscape.png")));
        Assert.False(File.Exists(Path.Combine(_root, "T10", RankedCards.SourceMark)));

        // Nothing moved: nothing redrawn.
        Assert.False(RankedCards.Apply(_root, folders, Today, 10));

        // T0 falls out of the ten (dated after them): its own image comes back.
        File.WriteAllText(Path.Combine(_root, "T0", RecentFiles.MovieStem + ".nfo"), $"<movie><dateadded>{RecentPlanner.RankAdded(Today, 30):yyyy-MM-dd HH:mm:ss}</dateadded></movie>");
        Assert.True(RankedCards.Apply(_root, folders, Today, 10));
        Assert.False(File.Exists(Path.Combine(_root, "T0", RankedCards.SourceMark)));
        Assert.Equal(Solid(new SKColor(0, 40, 90)), File.ReadAllBytes(Path.Combine(_root, "T0", "landscape.png")));
        Assert.False(File.Exists(Path.Combine(_root, "T0", "landscape.jpg")));
        Assert.Equal("1", File.ReadAllText(Path.Combine(_root, "T1", RankedCards.RankMark)).Split('|')[0].Split(':')[1]);
    }

    [Fact]
    public void A_card_that_is_just_the_backdrop_gets_the_logo_once()
    {
        var dir = Path.Combine(_root, "S");
        Directory.CreateDirectory(dir);
        var backdrop = Solid(SKColors.DarkGreen);
        File.WriteAllBytes(Path.Combine(dir, "backdrop.png"), backdrop);
        File.WriteAllBytes(Path.Combine(dir, "landscape.png"), backdrop);
        File.WriteAllBytes(Path.Combine(dir, "logo.png"), Solid(SKColors.White));
        var other = Path.Combine(_root, "O");
        Directory.CreateDirectory(other);
        File.WriteAllBytes(Path.Combine(other, "backdrop.png"), backdrop);
        File.WriteAllBytes(Path.Combine(other, "landscape.png"), Solid(SKColors.Red));
        File.WriteAllBytes(Path.Combine(other, "logo.png"), Solid(SKColors.White));
        var folders = new Dictionary<string, string> { ["S"] = "S", ["O"] = "O" };

        Assert.True(LogoCards.Apply(_root, folders));
        Assert.True(File.Exists(Path.Combine(dir, "landscape.jpg")));
        Assert.False(File.Exists(Path.Combine(dir, "landscape.png")));
        Assert.True(File.Exists(Path.Combine(other, "landscape.png")));
        Assert.False(LogoCards.Apply(_root, folders));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }
}
