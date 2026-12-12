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

    private static MediaStream Copy(MediaStream stream)
        => JsonSerializer.Deserialize<MediaStream>(JsonSerializer.Serialize(stream, JsonDefaults.Options), JsonDefaults.Options)!;
}
