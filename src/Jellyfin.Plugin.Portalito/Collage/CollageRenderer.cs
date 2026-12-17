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

    /// <summary>
    /// A featured event's picture (<c>Events</c>), 1920x1080 JPEG, laid out for a banner whose title and text sit at the
    /// bottom left (the web's "Destacados", Wholphin's header): the left side stays dark and clear. With a
    /// <paramref name="photo"/> it is that photo darkened toward the left and bottom; without one, the
    /// <paramref name="background"/> (a team's art, blurred) or the two team colors, with the two badges facing each other
    /// at the right. Either way, at the top right, the league and channel logos and a red "EN VIVO" mark with the
    /// <paramref name="when"/> line -- or, before it starts (<paramref name="live"/> false), a blue "PRÓXIMO" mark.
    /// Images that don't decode are left out.
    /// </summary>
    public static byte[] RenderEvent(
        byte[]? photo,
        byte[]? background,
        byte[]? homeBadge,
        byte[]? awayBadge,
        byte[]? league,
        byte[]? channel,
        string? when,
        SKColor? homeColor = null,
        SKColor? awayColor = null,
        bool live = true)
    {
        const int width = 1920, height = 1080;
        using var shot = photo is null ? null : TryDecode(photo);
        using var back = background is null ? null : TryDecode(background);
        using var home = homeBadge is null ? null : TryDecode(homeBadge);
        using var away = awayBadge is null ? null : TryDecode(awayBadge);
        using var leagueMark = league is null ? null : TryDecode(league);
        using var channelMark = channel is null ? null : TryDecode(channel);
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        var canvas = surface.Canvas;
        canvas.Clear(Background);
        var whole = SKRect.Create(0, 0, width, height);

        if (shot is not null)
        {
            DrawInto(canvas, shot, whole, CollageFit.Cover);
        }
        else
        {
            // The two clubs' colors, left to right, under a blurred team picture when there is one.
            var leftColor = homeColor ?? new SKColor(0x1b, 0x3a, 0x6b);
            var rightColor = awayColor ?? new SKColor(0x8a, 0x10, 0x1c);
            using (var colors = new SKPaint { Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(width, height), new[] { leftColor, rightColor }, SKShaderTileMode.Clamp) })
            {
                canvas.DrawRect(whole, colors);
            }

            if (back is not null)
            {
                using var blurred = new SKPaint { ImageFilter = SKImageFilter.CreateBlur(18, 18), Color = new SKColor(255, 255, 255, 110) };
                using var image = SKImage.FromBitmap(back);
                var scale = Math.Max(width / (float)back.Width, height / (float)back.Height);
                var source = SKRect.Create((back.Width - (width / scale)) / 2, (back.Height - (height / scale)) / 2, width / scale, height / scale);
                canvas.DrawImage(image, source, whole, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), blurred);
            }

            // The badges facing each other on the right, a "VS" between them.
            var size = 380f;
            var y = (height - size) / 2 - 40;
            if (home is not null)
            {
                DrawContained(canvas, home, SKRect.Create(width * 0.47f, y, size, size));
            }

            if (away is not null)
            {
                DrawContained(canvas, away, SKRect.Create(width * 0.47f + size + 220, y, size, size));
            }

            using var vsFace = SKTypeface.FromFamilyName("DejaVu Sans", SKFontStyle.Bold) ?? SKTypeface.Default;
            using var vsFont = new SKFont(vsFace, 110);
            using var vsPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };
            var vsWidth = vsFont.MeasureText("VS");
            canvas.DrawText("VS", (width * 0.47f) + size + 110 - (vsWidth / 2), y + (size / 2) + (vsFont.Metrics.CapHeight / 2), vsFont, vsPaint);
        }

        // Dark toward the left and the bottom, where the banner writes its text.
        using (var fade = new SKPaint { Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(width * 0.6f, 0), new[] { new SKColor(0, 0, 0, 210), new SKColor(0, 0, 0, 0) }, SKShaderTileMode.Clamp) })
        {
            canvas.DrawRect(whole, fade);
        }

        using (var fade = new SKPaint { Shader = SKShader.CreateLinearGradient(new SKPoint(0, height), new SKPoint(0, height * 0.55f), new[] { new SKColor(0, 0, 0, 200), new SKColor(0, 0, 0, 0) }, SKShaderTileMode.Clamp) })
        {
            canvas.DrawRect(whole, fade);
        }

        // At the top right, away from the banner's own text: the league and channel logos, and under them a red
        // "EN VIVO" mark with the time on a dark band.
        using var face = SKTypeface.FromFamilyName("DejaVu Sans", SKFontStyle.Bold) ?? SKTypeface.Default;
        using var white = new SKPaint { Color = SKColors.White, IsAntialias = true };
        var right = width - 80f;
        var logoRight = right;
        if (channelMark is not null)
        {
            DrawContained(canvas, channelMark, SKRect.Create(logoRight - 260, 50, 260, 120), alignRight: true);
            logoRight -= 300;
        }

        if (leagueMark is not null)
        {
            DrawContained(canvas, leagueMark, SKRect.Create(logoRight - 200, 50, 200, 120), alignRight: true);
        }

        using var font = new SKFont(face, 44);
        var mark = live ? "EN VIVO" : "PRÓXIMO";
        var liveWidth = font.MeasureText(mark) + (live ? 100 : 70);
        var top = channelMark is null && leagueMark is null ? 60f : 200f;
        var whenText = string.IsNullOrWhiteSpace(when) ? null : when.Trim();
        var whenWidth = whenText is null ? 0 : font.MeasureText(whenText) + 60;
        if (whenText is not null)
        {
            using var band = new SKPaint { Color = new SKColor(0, 0, 0, 170), IsAntialias = true };
            canvas.DrawRoundRect(new SKRoundRect(SKRect.Create(right - whenWidth - liveWidth + 30, top, whenWidth + liveWidth - 30, 74), 37), band);
            canvas.DrawText(whenText, right - whenWidth + 25, top + 37 + (font.Metrics.CapHeight / 2), font, white);
        }

        var pillLeft = right - whenWidth - liveWidth;
        using (var pill = new SKPaint { Color = live ? new SKColor(0xe5, 0x09, 0x14) : new SKColor(0x15, 0x65, 0xc0), IsAntialias = true })
        {
            canvas.DrawRoundRect(new SKRoundRect(SKRect.Create(pillLeft, top, liveWidth, 74), 37), pill);
        }

        if (live)
        {
            canvas.DrawCircle(pillLeft + 38, top + 37, 10, white);
        }

        canvas.DrawText(mark, pillLeft + (live ? 62 : 35), top + 37 + (font.Metrics.CapHeight / 2), font, white);

        using var snapshot = surface.Snapshot();
        using var data = snapshot.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    /// <summary>Where an event's picture (<see cref="RenderEvent"/>) keeps its badges, logos and mark: its right side, from this share of its width.</summary>
    public const float EventContentLeft = 840f / 1920f;

    /// <summary>
    /// A card for one event, made from its banner picture (<see cref="RenderEvent"/>, whose left side is left dark for
    /// the banner's text): the right side, which holds the badges, the logos and the "EN VIVO" / "PRÓXIMO" mark, centered.
    /// Square: that side alone, filling the card (<paramref name="width"/> = <paramref name="height"/>). Wide: that side
    /// in the middle, over itself blurred and darkened. Null when the picture doesn't decode.
    /// </summary>
    public static byte[]? RenderEventCard(byte[] banner, int width, int height)
    {
        using var picture = TryDecode(banner);
        if (picture is null || picture.Width < 2 || picture.Height < 2)
        {
            return null;
        }

        var left = (float)Math.Floor(picture.Width * EventContentLeft);
        var content = SKRect.Create(left, 0, picture.Width - left, picture.Height);
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        var canvas = surface.Canvas;
        canvas.Clear(Background);
        using var image = SKImage.FromBitmap(picture);
        var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
        var whole = SKRect.Create(0, 0, width, height);

        // The content scaled to the card's height (cropped to its width when the card is narrower), centered.
        var scale = height / content.Height;
        var shownWidth = Math.Min(content.Width * scale, width);
        var source = SKRect.Create(content.MidX - (shownWidth / scale / 2), content.Top, shownWidth / scale, content.Height);
        var target = SKRect.Create((width - shownWidth) / 2, 0, shownWidth, height);
        if (shownWidth < width)
        {
            // The same side, blurred, behind it: both edges match (the picture's own left side is dark).
            var cover = Math.Max(width / content.Width, height / content.Height);
            var back = SKRect.Create(content.MidX - (width / cover / 2), content.MidY - (height / cover / 2), width / cover, height / cover);
            using (var blurred = new SKPaint { ImageFilter = SKImageFilter.CreateBlur(28, 28) })
            {
                canvas.DrawImage(image, back, whole, sampling, blurred);
            }

            using var dim = new SKPaint { Color = new SKColor(0, 0, 0, 120) };
            canvas.DrawRect(whole, dim);
        }

        using (var paint = new SKPaint { IsAntialias = true })
        {
            canvas.DrawImage(image, source, target, sampling, paint);
        }

        if (shownWidth < width)
        {
            // Soft edges where the sharp part meets the blur.
            foreach (var (from, to) in new[] { (target.Left, target.Left + 60), (target.Right, target.Right - 60) })
            {
                using var edge = new SKPaint { Shader = SKShader.CreateLinearGradient(new SKPoint(from, 0), new SKPoint(to, 0), new[] { new SKColor(0, 0, 0, 110), new SKColor(0, 0, 0, 0) }, SKShaderTileMode.Clamp) };
                canvas.DrawRect(SKRect.Create(Math.Min(from, to), 0, 60, height), edge);
            }
        }

        using var snapshot = surface.Snapshot();
        using var data = snapshot.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    /// <summary>
    /// A live channel's card showing what's on now (<c>LiveThumbChannels</c>), <paramref name="width"/> x
    /// <paramref name="height"/> JPEG: a <paramref name="frame"/> of the channel filling it, darkened toward the bottom;
    /// the channel's own logo card (<paramref name="logoCard"/>) in a rounded box at the top left; and at the bottom left a
    /// red "AHORA" mark with the programme on now (<paramref name="programme"/>), or "EN VIVO" without one. Null when the
    /// frame doesn't decode.
    /// </summary>
    public static byte[]? RenderLiveNow(byte[] frame, byte[]? logoCard, string? programme, int width, int height)
    {
        using var shot = TryDecode(frame);
        if (shot is null || shot.Width < 2 || shot.Height < 2)
        {
            return null;
        }

        using var logo = logoCard is null ? null : TryDecode(logoCard);
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        var canvas = surface.Canvas;
        canvas.Clear(Background);
        var whole = SKRect.Create(0, 0, width, height);
        DrawInto(canvas, shot, whole, CollageFit.Cover);

        using (var fade = new SKPaint { Shader = SKShader.CreateLinearGradient(new SKPoint(0, height), new SKPoint(0, height * 0.4f), new[] { new SKColor(0, 0, 0, 235), new SKColor(0, 0, 0, 0) }, SKShaderTileMode.Clamp) })
        {
            canvas.DrawRect(whole, fade);
        }

        var unit = Math.Min(width, height);
        var margin = unit * 0.05f;
        if (logo is not null)
        {
            // The channel's logo card, in a rounded box with a thin light edge.
            var size = unit * 0.26f;
            var box = new SKRoundRect(SKRect.Create(margin, margin, size, size), size * 0.12f);
            canvas.Save();
            canvas.ClipRoundRect(box, antialias: true);

            // The card's middle: a logo card keeps its logo well inside a dark margin, which would leave it tiny here.
            var crop = SKRect.Create(logo.Width * 0.2f, logo.Height * 0.2f, logo.Width * 0.6f, logo.Height * 0.6f);
            using (var image = SKImage.FromBitmap(logo))
            using (var paint = new SKPaint { IsAntialias = true })
            {
                canvas.DrawImage(image, crop, box.Rect, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
            }

            canvas.Restore();
            using var edge = new SKPaint { Color = new SKColor(255, 255, 255, 90), IsStroke = true, StrokeWidth = Math.Max(2, unit * 0.004f), IsAntialias = true };
            canvas.DrawRoundRect(box, edge);
        }

        using var face = SKTypeface.FromFamilyName("DejaVu Sans", SKFontStyle.Bold) ?? SKTypeface.Default;
        using var white = new SKPaint { Color = SKColors.White, IsAntialias = true };
        var hasProgramme = !string.IsNullOrWhiteSpace(programme);
        var mark = hasProgramme ? "AHORA" : "EN VIVO";
        using var markFont = new SKFont(face, unit * 0.055f);
        var pillHeight = unit * 0.085f;
        var pillWidth = markFont.MeasureText(mark) + (pillHeight * 1.3f);
        var textFont = new SKFont(face, unit * 0.072f);
        var textBottom = height - margin;
        var pillTop = hasProgramme ? textBottom - (unit * 0.09f) - pillHeight - (unit * 0.02f) : textBottom - pillHeight;
        using (var pill = new SKPaint { Color = new SKColor(0xe5, 0x09, 0x14), IsAntialias = true })
        {
            canvas.DrawRoundRect(new SKRoundRect(SKRect.Create(margin, pillTop, pillWidth, pillHeight), pillHeight / 2), pill);
        }

        canvas.DrawCircle(margin + (pillHeight * 0.45f), pillTop + (pillHeight / 2), pillHeight * 0.13f, white);
        canvas.DrawText(mark, margin + (pillHeight * 0.8f), pillTop + (pillHeight / 2) + (markFont.Metrics.CapHeight / 2), markFont, white);
        if (hasProgramme)
        {
            // One line, shortened with "…" to fit.
            var text = programme!.Trim();
            var room = width - (2 * margin);
            if (textFont.MeasureText(text) > room)
            {
                while (text.Length > 1 && textFont.MeasureText(text + "…") > room)
                {
                    text = text[..^1].TrimEnd();
                }

                text += "…";
            }

            canvas.DrawText(text, margin, textBottom - (unit * 0.015f), textFont, white);
        }

        textFont.Dispose();
        using var snapshot = surface.Snapshot();
        using var data = snapshot.Encode(SKEncodedImageFormat.Jpeg, 88);
        return data.ToArray();
    }

    /// <summary>A color from <c>#rrggbb</c> or <c>rrggbb</c>; null when it doesn't read.</summary>
    public static SKColor? ParseColor(string? hex)
        => hex is { Length: > 0 } && SKColor.TryParse(hex.StartsWith('#') ? hex : "#" + hex, out var color) ? color : null;

    private static void DrawContained(SKCanvas canvas, SKBitmap bitmap, SKRect box, bool alignRight = false)
    {
        var scale = Math.Min(box.Width / bitmap.Width, box.Height / bitmap.Height);
        var w = bitmap.Width * scale;
        var h = bitmap.Height * scale;
        var target = SKRect.Create(alignRight ? box.Right - w : box.MidX - (w / 2), box.MidY - (h / 2), w, h);
        using var image = SKImage.FromBitmap(bitmap);
        using var paint = new SKPaint { IsAntialias = true };
        canvas.DrawImage(image, target, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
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
