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
/// A file per address, named by its hash, in folders by the hash's first two characters. One not asked for in
/// <see cref="KeepFor"/> is deleted, and the oldest go first when the whole passes <see cref="MaxBytes"/>; the library
/// folders' own copies are untouched by that. Never throws for a disk problem: the image is just downloaded.
/// </remarks>
public sealed class ImageStore
{
    /// <summary>How long an image nobody asked for is kept.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(30);

    /// <summary>The most disk the kept images may use.</summary>
    public const long MaxBytes = 10L * 1024 * 1024 * 1024;

    private static readonly TimeSpan SweepEvery = TimeSpan.FromHours(24);
    private static readonly TimeSpan TouchEvery = TimeSpan.FromDays(1);
    private static readonly TimeSpan ReportEvery = TimeSpan.FromMinutes(30);

    private readonly string _root;
    private readonly ILogger? _logger;
    private readonly TimeProvider _clock;
    private readonly long _maxBytes;
    private readonly object _gate = new();
    private DateTimeOffset _swept = DateTimeOffset.MinValue;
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
            if (kept is { Exists: true, Length: > 0 })
            {
                var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
                if (_clock.GetUtcNow() - kept.LastWriteTimeUtc >= TouchEvery)
                {
                    File.SetLastWriteTimeUtc(path, _clock.GetUtcNow().UtcDateTime);
                }

                Count(fromDisk: true, bytes.Length);
                return bytes;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        var image = await download(cancellationToken).ConfigureAwait(false);
        if (image is { Length: > 0 })
        {
            Save(path, image);
            Count(fromDisk: false, image.Length);
        }

        return image;
    }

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

    /// <summary>Deletes what wasn't asked for in <see cref="KeepFor"/>, then the oldest while over the size limit; once a day.</summary>
    private void SweepIfDue()
    {
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            if (now - _swept < SweepEvery)
            {
                return;
            }

            _swept = now;
        }

        Sweep(now);
    }

    internal void Sweep(DateTimeOffset now)
    {
        try
        {
            if (!Directory.Exists(_root))
            {
                return;
            }

            var files = new DirectoryInfo(_root).EnumerateFiles("*", SearchOption.AllDirectories).OrderBy(f => f.LastWriteTimeUtc).ToList();
            var total = files.Sum(f => f.Length);
            foreach (var file in files)
            {
                var old = now - file.LastWriteTimeUtc >= KeepFor || file.Name.EndsWith(".tmp", StringComparison.Ordinal);
                if (!old && total <= _maxBytes)
                {
                    break;
                }

                total -= file.Length;
                file.Delete();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogDebug("Image store: couldn't tidy {Root} ({Reason})", _root, ex.Message);
        }
    }

    private string PathOf(string url)
    {
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..40].ToLowerInvariant();
        return Path.Combine(_root, name[..2], name);
    }
}
