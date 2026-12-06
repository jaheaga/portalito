using SkiaSharp;

namespace Jellyfin.Plugin.Portalito.Collage;

/// <summary>How each image fills its cell.</summary>
public enum CollageFit
{
    /// <summary>Posters: scaled to cover the cell, center-cropped.</summary>
    Cover,

    /// <summary>Channel logos: scaled to fit whole inside the cell, on the dark background.</summary>
    Contain,
}

/// <summary>
/// Draws a folder thumbnail: a 2x2 grid of the folder's own images with its name on a band across the bottom (owner
/// choice 2026-09-24). Portrait, poster-shaped, so it sits in the same grid as the titles. Jellyfin's own
/// <c>CreateImageCollage</c> only does a plain grid or a wide strip, so this draws with the SkiaSharp Jellyfin ships.
/// </summary>
public static class CollageRenderer
{
    public const int Width = 600;
    public const int Height = 900;

    private const int BandHeight = 150;
    private static readonly SKColor Background = new(0x14, 0x18, 0x1c);

    /// <summary>
    /// JPEG bytes. Up to four images, repeated to fill the grid when there are fewer; ones that don't decode are
    /// skipped. With none at all the tile is just the name on the dark background, so every folder gets a thumbnail.
    /// </summary>
    public static byte[] Render(IReadOnlyList<byte[]> images, string label, CollageFit fit)
    {
        var bitmaps = images.Select(TryDecode).OfType<SKBitmap>().Take(4).ToList();
        try
        {
            using var surface = SKSurface.Create(new SKImageInfo(Width, Height));
            var canvas = surface.Canvas;
            canvas.Clear(Background);

            if (bitmaps.Count > 0)
            {
                // Posters run under the band (it only darkens them); logos stay above it, whole.
                const int cellWidth = Width / 2;
                var cellHeight = (fit == CollageFit.Contain ? Height - BandHeight : Height) / 2;
                for (var cell = 0; cell < 4; cell++)
                {
                    var target = SKRect.Create(cell % 2 * cellWidth, cell / 2 * cellHeight, cellWidth, cellHeight);
                    DrawInto(canvas, bitmaps[cell % bitmaps.Count], target, fit);
                }
            }

            DrawBand(canvas, label);

            using var image = surface.Snapshot();
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, 88);
            return data.ToArray();
        }
        finally
        {
            foreach (var bitmap in bitmaps)
            {
                bitmap.Dispose();
            }
        }
    }

    /// <summary>A live channel's wide card (16:9): its thumb, for clients and views that show wide cards.</summary>
    public const int CardWidth = 1280;
    public const int CardHeight = 720;

    /// <summary>
    /// A live channel's square card: its primary image. jellyfin-web draws a home-videos library's "Recently added" home
    /// row with square cards (homesections: "music" or "homevideos" -> square, measured in 10.11's bundle 2026-12-02), and
    /// a logo sits well in a square.
    /// </summary>
    public const int SquareSize = 800;

    /// <summary>
    /// A live channel's card of <paramref name="width"/> x <paramref name="height"/>: its logo whole on the dark
    /// background -- clients print the channel's name under the card already -- or, without a logo that decodes, its
    /// name on a band so the card isn't blank. JPEG bytes.
    /// </summary>
    public static byte[] RenderCard(byte[]? logo, string label, int width = CardWidth, int height = CardHeight)
    {
        using var bitmap = logo is null ? null : TryDecode(logo);
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        var canvas = surface.Canvas;
        canvas.Clear(Background);
        if (bitmap is not null)
        {
            var side = width * 0.12f;
            DrawInto(canvas, bitmap, SKRect.Create(side, height * 0.08f, width - (2 * side), height * 0.84f), CollageFit.Contain);
        }
        else
        {
            DrawBand(canvas, label, width, height, height / 5, 0.13f * Math.Min(width, height * 16 / 9f));
        }

        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 88);
        return data.ToArray();
    }

    /// <summary>
    /// A "Top 10" card: <paramref name="art"/> (a landscape image) with its place, <paramref name="rank"/>, drawn large and
    /// outlined at the left, as streaming services do. 1280x720 JPEG; null when the image doesn't decode.
    /// </summary>
    public static byte[]? RenderRanked(byte[] art, int rank)
    {
        using var bitmap = TryDecode(art);
        if (bitmap is null)
        {
            return null;
        }

        // The place on a dark strip at the left, the title's image whole at the right: neither covers the other (a
        // landscape image often carries the title's name).
        const int width = 1280, height = 720;
        const float strip = width * 0.27f;
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        var canvas = surface.Canvas;
        canvas.Clear(new SKColor(12, 12, 12));

        var room = SKRect.Create(strip, 0, width - strip, height);
        var scale = Math.Min(room.Width / bitmap.Width, room.Height / bitmap.Height);
        var target = SKRect.Create(room.MidX - (bitmap.Width * scale / 2), room.MidY - (bitmap.Height * scale / 2), bitmap.Width * scale, bitmap.Height * scale);
        using (var image = SKImage.FromBitmap(bitmap))
        using (var paint = new SKPaint { IsAntialias = true })
        {
            canvas.DrawImage(image, target, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
        }

        var label = rank.ToString(System.Globalization.CultureInfo.InvariantCulture);
        using var typeface = SKTypeface.FromFamilyName("DejaVu Sans", SKFontStyle.Bold) ?? SKTypeface.Default;
        using var font = new SKFont(typeface, height * 0.6f);
        var measured = font.MeasureText(label);
        if (measured > strip * 0.9f)
        {
            font.Size *= strip * 0.9f / measured;
            measured = font.MeasureText(label);
        }

        var x = (strip - measured) / 2f;
        var baseline = (height / 2f) + (font.Metrics.CapHeight / 2f);
        using (var outline = new SKPaint { Color = new SKColor(255, 255, 255, 235), IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = height * 0.012f })
        {
            canvas.DrawText(label, x, baseline, SKTextAlign.Left, font, outline);
        }

        using (var fill = new SKPaint { Color = new SKColor(12, 12, 12), IsAntialias = true })
        {
            canvas.DrawText(label, x, baseline, SKTextAlign.Left, font, fill);
        }

        using var snapshot = surface.Snapshot();
        using var data = snapshot.Encode(SKEncodedImageFormat.Jpeg, 88);
        return data.ToArray();
    }

    /// <summary>
    /// A landscape card from a backdrop without text: the backdrop, darkened toward the bottom left, with the title's
    /// <paramref name="logo"/> there, as streaming services draw theirs. 1280x720 JPEG; null when either image doesn't decode.
    /// </summary>
    public static byte[]? RenderWithLogo(byte[] backdrop, byte[] logo)
    {
        using var back = TryDecode(backdrop);
        using var mark = TryDecode(logo);
        if (back is null || mark is null)
        {
            return null;
        }

        const int width = 1280, height = 720;
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        var canvas = surface.Canvas;
        canvas.Clear(Background);
        DrawInto(canvas, back, SKRect.Create(0, 0, width, height), CollageFit.Cover);
        using (var fade = new SKPaint
               {
                   Shader = SKShader.CreateLinearGradient(new SKPoint(0, height), new SKPoint(width * 0.55f, height * 0.35f), new[] { new SKColor(0, 0, 0, 200), new SKColor(0, 0, 0, 0) }, SKShaderTileMode.Clamp),
               })
        {
            canvas.DrawRect(SKRect.Create(0, 0, width, height), fade);
        }

        var box = SKRect.Create(width * 0.05f, height * 0.55f, width * 0.42f, height * 0.33f);
        var scale = Math.Min(box.Width / mark.Width, box.Height / mark.Height);
        var target = SKRect.Create(box.Left, box.Bottom - (mark.Height * scale), mark.Width * scale, mark.Height * scale);
        using (var image = SKImage.FromBitmap(mark))
        using (var paint = new SKPaint { IsAntialias = true })
        {
            canvas.DrawImage(image, target, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
        }

        using var snapshot = surface.Snapshot();
        using var data = snapshot.Encode(SKEncodedImageFormat.Jpeg, 88);
        return data.ToArray();
    }

    private static SKBitmap? TryDecode(byte[] bytes)
    {
        try
        {
            return SKBitmap.Decode(bytes);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static void DrawInto(SKCanvas canvas, SKBitmap bitmap, SKRect cell, CollageFit fit)
    {
        using var paint = new SKPaint { IsAntialias = true };
        var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
        if (fit == CollageFit.Cover)
        {
            // Crop the source to the cell's aspect ratio, centered, then scale it to the cell.
            var scale = Math.Max(cell.Width / bitmap.Width, cell.Height / bitmap.Height);
            var sourceWidth = cell.Width / scale;
            var sourceHeight = cell.Height / scale;
            var source = SKRect.Create((bitmap.Width - sourceWidth) / 2, (bitmap.Height - sourceHeight) / 2, sourceWidth, sourceHeight);
            using var image = SKImage.FromBitmap(bitmap);
            canvas.DrawImage(image, source, cell, sampling, paint);
        }
        else
        {
            var inner = SKRect.Inflate(cell, -cell.Width * 0.12f, -cell.Height * 0.12f);
            var scale = Math.Min(inner.Width / bitmap.Width, inner.Height / bitmap.Height);
            var width = bitmap.Width * scale;
            var height = bitmap.Height * scale;
            var target = SKRect.Create(inner.MidX - (width / 2), inner.MidY - (height / 2), width, height);
            using var image = SKImage.FromBitmap(bitmap);
            canvas.DrawImage(image, target, sampling, paint);
        }
    }

    private static void DrawBand(SKCanvas canvas, string label) => DrawBand(canvas, label, Width, Height, BandHeight, 72);

    private static void DrawBand(SKCanvas canvas, string label, int width, int height, int bandHeight, float size)
    {
        using (var band = new SKPaint { Color = new SKColor(0, 0, 0, 190) })
        {
            canvas.DrawRect(SKRect.Create(0, height - bandHeight, width, bandHeight), band);
        }

        // DejaVu Sans is what the Jellyfin container has (and covers Spanish accents); the default face otherwise.
        using var typeface = SKTypeface.FromFamilyName("DejaVu Sans", SKFontStyle.Bold) ?? SKTypeface.Default;
        using var font = new SKFont(typeface, size);
        using var text = new SKPaint { Color = SKColors.White, IsAntialias = true };
        float maxWidth = width - 48;
        var measured = font.MeasureText(label);
        if (measured > maxWidth)
        {
            font.Size *= maxWidth / measured;
            measured = font.MeasureText(label);
        }

        var baseline = height - (bandHeight / 2f) + (font.Metrics.CapHeight / 2f);
        canvas.DrawText(label, (width - measured) / 2f, baseline, SKTextAlign.Left, font, text);
    }
}
