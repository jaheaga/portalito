using System.Collections.Concurrent;
using System.Text.Json;
using Jellyfin.Extensions.Json;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Portalito.Channels;

/// <summary>
/// The tracks probed from each title's file (<see cref="ProbedTracks"/>), kept on disk so they survive a restart: a
/// title's audio and subtitle tracks are known from its first probe on, and a probe is a portal call plus seconds of
/// its CDN. One small file per portal title, in folders by the id's first two characters. A file doesn't change under
/// its id often, so what is kept is used for <see cref="KeepFor"/> and then probed again. Titles of the IPTV source
/// (keys with a ':') stay in memory only: their ids belong to whichever provider is configured.
/// </summary>
public sealed class TrackStore
{
    /// <summary>How long a title's kept tracks are used before it is probed again.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(30);

    // In memory, the titles used lately: a start asks several times.
    private const int MemoryLimit = 4000;

    private readonly string? _directory;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, Kept> _memory = new(StringComparer.Ordinal);

    private sealed record Kept(ProbedTracks Tracks, DateTimeOffset At);

    private sealed record Saved(DateTimeOffset At, long? RunTimeTicks, int? Bitrate, List<MediaStream> Streams);

    /// <param name="directory">Where the files go; null keeps the tracks in memory only (tests).</param>
    public TrackStore(string? directory, TimeProvider? clock = null)
    {
        _directory = directory;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>The title's kept tracks, unless there are none or they are older than <see cref="KeepFor"/>.</summary>
    public bool TryGet(string key, out ProbedTracks tracks)
    {
        var now = _clock.GetUtcNow();
        if (!_memory.TryGetValue(key, out var kept) && Read(key) is { } read)
        {
            kept = Remember(key, read);
        }

        if (kept is not null && now - kept.At < KeepFor)
        {
            // A copy of each stream: callers mark defaults and renumber on the list they get.
            tracks = kept.Tracks with { Streams = kept.Tracks.Streams.Select(Copy).ToList() };
            return true;
        }

        tracks = null!;
        return false;
    }

    /// <summary>Keeps a title's tracks, in memory and on disk. A disk problem only costs the next restart its copy.</summary>
    public void Set(string key, ProbedTracks tracks)
    {
        var kept = Remember(key, new Kept(tracks with { Streams = tracks.Streams.Select(Copy).ToList() }, _clock.GetUtcNow()));
        if (PathOf(key) is not { } path)
        {
            return;
        }

        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temp, JsonSerializer.Serialize(new Saved(kept.At, tracks.RunTimeTicks, tracks.Bitrate, kept.Tracks.Streams.ToList()), JsonDefaults.Options));
            File.Move(temp, path, overwrite: true);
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
    }

    private Kept Remember(string key, Kept kept)
    {
        if (_memory.Count >= MemoryLimit)
        {
            // Rare. What is on disk is dropped from memory (it is read again when asked for); what lives only in
            // memory -- the IPTV titles -- stays unless it alone fills it.
            foreach (var known in _memory.Keys.Where(k => PathOf(k) is not null).ToList())
            {
                _memory.TryRemove(known, out _);
            }

            if (_memory.Count >= MemoryLimit)
            {
                _memory.Clear();
            }
        }

        _memory[key] = kept;
        return kept;
    }

    private Kept? Read(string key)
    {
        if (PathOf(key) is not { } path || !File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Saved>(File.ReadAllText(path), JsonDefaults.Options) is { Streams.Count: > 0 } saved
                ? new Kept(new ProbedTracks(saved.Streams, saved.RunTimeTicks, saved.Bitrate), saved.At)
                : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The title's file; null in memory-only mode and for a key that isn't a plain name (the IPTV keys have a ':').</summary>
    private string? PathOf(string key)
    {
        var name = key;
        return _directory is null || name.Length < 2 || name.Length > 160 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? null
            : Path.Combine(_directory, name[..2].ToLowerInvariant(), name + ".json");
    }

    // ---- a library copy's tracks ----

    /// <summary>How long a library copy's kept tracks are used: small, and what a re-created folder is filled in from.</summary>
    public static readonly TimeSpan LibraryKeepFor = TimeSpan.FromDays(180);

    /// <summary>What a library copy of a title carries once Jellyfin has read it, kept by the title's portal id.</summary>
    public sealed record LibraryTracks(IReadOnlyList<MediaStream> Streams, long? RunTimeTicks, int? Bitrate);

    private sealed record SavedLibrary(DateTimeOffset At, long? RunTimeTicks, int? Bitrate, List<MediaStream> Streams, List<string?> SubtitleFiles);

    /// <summary>
    /// Keeps what Jellyfin read of a library copy -- its streams as Jellyfin saved them, its subtitle files included
    /// -- so another copy of the title, or this one written anew, is filled in without reading the file from the CDN
    /// again. The subtitle files beside <paramref name="strmPath"/> are copied here. Nothing is kept without an audio
    /// track, in memory-only mode, or for a key that isn't a plain portal id.
    /// </summary>
    public void SetLibrary(string contentId, string strmPath, IReadOnlyList<MediaStream> streams, long? runTimeTicks, int? bitrate)
    {
        if (LibraryPathOf(contentId) is not { } path || !streams.Any(s => s.Type == MediaStreamType.Audio))
        {
            return;
        }

        try
        {
            var stem = Path.Combine(Path.GetDirectoryName(strmPath)!, Path.GetFileNameWithoutExtension(strmPath));
            var folder = Path.ChangeExtension(path, ".subs");
            var kept = new List<MediaStream>();
            var files = new List<string?>();
            foreach (var stream in streams)
            {
                string? file = null;
                if (stream.IsExternal)
                {
                    // Only a subtitle file of this copy's own (named after it): its ending is what names it for another.
                    if (stream.Path is not { } source || !source.StartsWith(stem + ".", StringComparison.Ordinal) || !File.Exists(source))
                    {
                        continue;
                    }

                    file = source[stem.Length..];
                    Directory.CreateDirectory(folder);
                    File.Copy(source, Path.Combine(folder, file.TrimStart('.')), overwrite: true);
                }

                kept.Add(Copy(stream));
                files.Add(file);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new SavedLibrary(_clock.GetUtcNow(), runTimeTicks, bitrate, kept, files), JsonDefaults.Options));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            // Nothing kept this time; a half-written note must not pile up.
            try
            {
                foreach (var left in Directory.Exists(Path.GetDirectoryName(path)) ? Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".*.tmp") : [])
                {
                    File.Delete(left);
                }
            }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// Whether what was just read of a copy should be kept: nothing is kept for the title, what is kept is past
    /// <see cref="LibraryKeepFor"/>, or its tracks are not the ones read now (the portal replaced the file).
    /// </summary>
    public bool LibraryIsStale(string contentId, IReadOnlyList<MediaStream> streams)
    {
        if (LibraryPathOf(contentId) is not { } path)
        {
            return false;
        }

        try
        {
            if (!File.Exists(path) || JsonSerializer.Deserialize<SavedLibrary>(File.ReadAllText(path), JsonDefaults.Options) is not { Streams: { } kept } saved
                || _clock.GetUtcNow() - saved.At >= LibraryKeepFor)
            {
                return true;
            }

            static IEnumerable<string> Shape(IEnumerable<MediaStream> list)
                => list.Where(s => s is not null && !s.IsExternal).Select(s => $"{s.Type}|{s.Codec}|{s.Language}|{s.Channels}|{s.Width}x{s.Height}");
            return !Shape(kept).SequenceEqual(Shape(streams), StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return true;
        }
    }

    /// <summary>
    /// A title's kept library tracks made ready for the copy at <paramref name="strmPath"/>: its subtitle files are
    /// written beside it (unless they are there) and the subtitle streams point at them. Null when nothing is kept,
    /// it is older than <see cref="LibraryKeepFor"/>, or it can't be read; a subtitle file that is missing here is
    /// left out with its stream.
    /// </summary>
    public LibraryTracks? LibraryFor(string contentId, string strmPath)
    {
        if (LibraryPathOf(contentId) is not { } path || !File.Exists(path))
        {
            return null;
        }

        try
        {
            if (JsonSerializer.Deserialize<SavedLibrary>(File.ReadAllText(path), JsonDefaults.Options) is not { Streams.Count: > 0, SubtitleFiles: { } names } saved
                || _clock.GetUtcNow() - saved.At >= LibraryKeepFor
                || names.Count != saved.Streams.Count
                || saved.Streams.Any(s => s is null))
            {
                return null;
            }

            var stem = Path.Combine(Path.GetDirectoryName(strmPath)!, Path.GetFileNameWithoutExtension(strmPath));
            var folder = Path.ChangeExtension(path, ".subs");
            var streams = new List<MediaStream>();
            for (var i = 0; i < saved.Streams.Count; i++)
            {
                var stream = saved.Streams[i];
                if (saved.SubtitleFiles[i] is { } file)
                {
                    var kept = Path.Combine(folder, file.TrimStart('.'));
                    var beside = stem + file;
                    if (!File.Exists(beside))
                    {
                        if (!File.Exists(kept))
                        {
                            continue;
                        }

                        try
                        {
                            File.Copy(kept, beside);
                        }
                        catch (IOException) when (File.Exists(beside))
                        {
                            // Another reading of the same copy wrote it a moment ago.
                        }
                    }

                    stream.Path = beside;
                }

                stream.Index = streams.Count;
                streams.Add(stream);
            }

            return streams.Any(s => s.Type == MediaStreamType.Audio) ? new LibraryTracks(streams, saved.RunTimeTicks, saved.Bitrate) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private string? LibraryPathOf(string contentId)
        => PathOf(contentId) is { } path ? Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + ".library.json") : null;

    private static MediaStream Copy(MediaStream stream)
        => JsonSerializer.Deserialize<MediaStream>(JsonSerializer.Serialize(stream, JsonDefaults.Options), JsonDefaults.Options)!;
}
