using System.Globalization;

namespace Jellyfin.Plugin.Portalito.Recent;

/// <summary>
/// Landscape cards that say what they are (<c>LogoOnCards</c>; owner decision 2026-12-06): when a title has no landscape
/// image of its own -- its card is then its backdrop, with no name on it -- its logo is drawn on it
/// (<see cref="Collage.CollageRenderer.RenderWithLogo"/>). Wide home rows (Para ti, Top 10, Wholphin's) show these.
/// </summary>
public static class LogoCards
{
    /// <summary>The file in a title's folder that holds the size of the card drawn, so it isn't drawn twice and a fresh download is noticed.</summary>
    public const string Mark = ".portalito-logo-card";

    /// <summary>Draws the logo on every title of the library at <paramref name="root"/> whose card is its backdrop. Whether a file changed.</summary>
    public static bool Apply(string root, IReadOnlyDictionary<string, string> folders)
    {
        var changed = false;
        foreach (var folder in folders.Values)
        {
            var dir = Path.Combine(root, folder);
            if (Find(dir, "landscape") is not { } landscape || Find(dir, "logo") is not { } logo || Find(dir, "backdrop") is not { } backdrop)
            {
                continue;
            }

            var mark = Path.Combine(dir, Mark);
            var length = new FileInfo(landscape).Length;
            if (File.Exists(mark) && File.ReadAllText(mark) == length.ToString(CultureInfo.InvariantCulture))
            {
                continue; // drawn already
            }

            // The card is the backdrop itself: no landscape image of its own.
            if (length != new FileInfo(backdrop).Length || !File.ReadAllBytes(landscape).AsSpan().SequenceEqual(File.ReadAllBytes(backdrop)))
            {
                continue;
            }

            if (Collage.CollageRenderer.RenderWithLogo(File.ReadAllBytes(backdrop), File.ReadAllBytes(logo)) is not { } card)
            {
                continue;
            }

            var target = Path.Combine(dir, "landscape.jpg");
            if (!string.Equals(landscape, target, StringComparison.Ordinal))
            {
                File.Delete(landscape);
            }

            File.WriteAllBytes(target, card);
            File.WriteAllText(mark, card.LongLength.ToString(CultureInfo.InvariantCulture));
            changed = true;
        }

        return changed;
    }

    private static string? Find(string dir, string name)
        => Directory.Exists(dir) ? Directory.EnumerateFiles(dir, name + ".*").FirstOrDefault() : null;
}
