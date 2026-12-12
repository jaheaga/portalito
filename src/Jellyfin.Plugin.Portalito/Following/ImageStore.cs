using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Following;

/// <summary>
/// The images the libraries are written with (posters, backdrops, episode stills), kept once by their address. Each
/// library folder holds its own copy of a title's images, so a show in three libraries was downloaded three times, and
/// again whenever a folder was written anew: 2 GB of images in a day, most of them already on disk elsewhere (measured
/// 2026-12-12). An image downloaded once is now read from here for every other folder that wants it.
/// </summary>
/// <remarks>
/// A file per address, named by its hash, in folders by the hash's first two characters. An image is used for
/// <see cref="KeepFor"/> from its download and then downloaded again (an address can come to hold another picture: a
/// channel's logo, a replaced poster); the oldest go first when the whole passes <see cref="MaxBytes"/>. The library
/// folders' own copies are untouched by that. Only what starts like an image is kept: an error page answered as one
/// must not be handed to every folder. Never throws for a disk problem: the image is just downloaded.
/// </remarks>
public sealed class ImageStore
{
    /// <summary>How long an image is used after its download.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(30);

    /// <summary>The most disk the kept images may use.</summary>
    public const long MaxBytes = 10L * 1024 * 1024 * 1024;

    private static readonly TimeSpan SweepEvery = TimeSpan.FromHours(24);
    private static readonly TimeSpan TempFor = TimeSpan.FromHours(1);
    private static readonly TimeSpan ReportEvery = TimeSpan.FromMinutes(30);

    private readonly string _root;
    private readonly ILogger? _logger;
    private readonly TimeProvider _clock;
    private readonly long _maxBytes;
    private readonly object _gate = new();
    private DateTimeOffset _swept = DateTimeOffset.MinValue;
    private bool _sweeping;
    private DateTimeOffset _reported;
    private long _fromDisk;
    private long _downloaded;
    private long _bytesSaved;

    /// <summary>The store the libraries' writers share; null until the plugin's services are registered (and in tests).</summary>
    public static ImageStore? Shared { get; set; }

    public ImageStore(string root, ILogger? logger = null, TimeProvider? clock = null, long maxBytes = MaxBytes)
    {
        _root = root;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _maxBytes = maxBytes;
        _reported = _clock.GetUtcNow();
    }

    /// <summary>
    /// The image at <paramref name="url"/>: from the store when it is there, else through <paramref name="download"/>
    /// (and kept when that brings one). Null when the download brings none.
    /// </summary>
    public async Task<byte[]?> GetAsync(string url, Func<CancellationToken, Task<byte[]?>> download, CancellationToken cancellationToken)
    {
        var path = PathOf(url);
        try
        {
            var kept = new FileInfo(path);
            if (kept is { Exists: true, Length: > 0 } && _clock.GetUtcNow() - kept.LastWriteTimeUtc < KeepFor)
            {
                var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
                if (LooksLikeImage(bytes))
                {
                    Count(fromDisk: true, bytes.Length);
                    return bytes;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        var image = await download(cancellationToken).ConfigureAwait(false);
        if (image is { Length: > 0 })
        {
            if (LooksLikeImage(image))
            {
                Save(path, image);
            }

            Count(fromDisk: false, image.Length);
        }

        return image;
    }

    /// <summary>Whether the bytes start like a picture (JPEG, PNG, WebP, GIF, BMP).</summary>
    internal static bool LooksLikeImage(ReadOnlySpan<byte> head)
        => head.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF })
            || head.StartsWith(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' })
            || (head.Length >= 12 && head.StartsWith("RIFF"u8) && head.Slice(8, 4).SequenceEqual("WEBP"u8))
            || head.StartsWith("GIF8"u8)
            || head.StartsWith("BM"u8);

    private void Save(string path, byte[] image)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(temp, image);
            File.Move(temp, path, overwrite: true);
            File.SetLastWriteTimeUtc(path, _clock.GetUtcNow().UtcDateTime);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException)
            {
            }
        }

        SweepIfDue();
    }

    private void Count(bool fromDisk, long bytes)
    {
        long disk, down, saved;
        lock (_gate)
        {
            if (fromDisk)
            {
                _fromDisk++;
                _bytesSaved += bytes;
            }
            else
            {
                _downloaded++;
            }

            Portal.PortalMeter.Add(Portal.PortalMeter.Images, fromDisk ? "disk" : "downloaded");

            var now = _clock.GetUtcNow();
            if (now - _reported < ReportEvery)
            {
                return;
            }

            (disk, down, saved) = (_fromDisk, _downloaded, _bytesSaved);
            (_fromDisk, _downloaded, _bytesSaved, _reported) = (0, 0, 0, now);
        }

        _logger?.LogInformation(
            "Image store: {Disk} images taken from disk ({Mb:0} MB not downloaded again), {Downloaded} downloaded",
            disk,
            saved / (1024.0 * 1024),
            down);
    }

    /// <summary>Tidies the folder once a day, in the background: never on a download's own time.</summary>
    private void SweepIfDue()
    {
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            if (_sweeping || now - _swept < SweepEvery)
            {
                return;
            }

            _sweeping = true;
        }

        _ = Task.Run(() =>
        {
            var done = Sweep(now);
            lock (_gate)
            {
                _sweeping = false;
                if (done)
                {
                    _swept = now;
                }
            }
        });
    }

    /// <summary>
    /// Deletes the images past <see cref="KeepFor"/> and the temporary files left by a stop mid-save, then the oldest
    /// while over the size limit. A file that vanishes or won't delete is skipped. False when the folder couldn't be
    /// listed (tried again at the next save).
    /// </summary>
    internal bool Sweep(DateTimeOffset now)
    {
        List<(string Path, DateTime At, long Length)> files;
        try
        {
            if (!Directory.Exists(_root))
            {
                return true;
            }

            files = new List<(string, DateTime, long)>();
            foreach (var file in new DirectoryInfo(_root).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                try
                {
                    files.Add((file.FullName, file.LastWriteTimeUtc, file.Length));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Renamed or deleted since it was listed.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogDebug("Image store: couldn't list {Root} ({Reason})", _root, ex.Message);
            return false;
        }

        long total = 0;
        var kept = new List<(string Path, DateTime At, long Length)>();
        foreach (var file in files)
        {
            var temp = file.Path.EndsWith(".tmp", StringComparison.Ordinal);
            if (temp ? now - file.At >= TempFor : now - file.At >= KeepFor)
            {
                TryDelete(file.Path);
            }
            else if (!temp)
            {
                kept.Add(file);
                total += file.Length;
            }
        }

        foreach (var file in kept.OrderBy(f => f.At))
        {
            if (total <= _maxBytes)
            {
                break;
            }

            if (TryDelete(file.Path))
            {
                total -= file.Length;
            }
        }

        return true;
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private string PathOf(string url)
    {
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..40].ToLowerInvariant();
        return Path.Combine(_root, name[..2], name);
    }
}
