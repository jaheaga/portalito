using System.Reflection;
using System.Runtime.ExceptionServices;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Channels;

/// <summary>
/// Gives Jellyfin's own reading of a portal title (ffprobe) the short analysis window the channel already uses
/// (<see cref="JellyfinVodTrackProbe.ProbeAnalyzeDurationMs"/>). Jellyfin reads a library copy -- a <c>.strm</c> -- again
/// at every start, with the server's default window of 200 s: about 67 MB of the file from the CDN each time, read
/// again right after to play it. With 10 s it is about 6 MB and finds the same tracks, runtime and bitrate (measured
/// 2026-12-12). Only readings of this plugin's own stream addresses are touched: the server-wide setting would do
/// the same to local files, where it loses the picture size of image subtitles (11 of 62 files measured).
/// </summary>
/// <remarks>
/// Jellyfin builds that reading itself, with no setting per item, so its media encoder service is wrapped: every call
/// goes through to the real one, and a reading request for one of our addresses that names no window gets ours first.
/// </remarks>
public class ShortProbe : DispatchProxy
{
    private IMediaEncoder? _inner;

    /// <summary>
    /// Wraps the server's <see cref="IMediaEncoder"/> registration. Nothing changes if it isn't registered the way
    /// expected (by type): then readings keep the server's window.
    /// </summary>
    public static void Wrap(IServiceCollection services)
    {
        var registered = services.LastOrDefault(d => d.ServiceType == typeof(IMediaEncoder));
        if (registered is not { ImplementationType: { } implementation, Lifetime: ServiceLifetime.Singleton })
        {
            return;
        }

        services.Remove(registered);
        services.AddSingleton(implementation);
        services.AddSingleton(sp =>
        {
            var real = (IMediaEncoder)sp.GetRequiredService(implementation);
            try
            {
                var wrapped = Create<IMediaEncoder, ShortProbe>();
                ((ShortProbe)(object)wrapped)._inner = real;
                return wrapped;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                sp.GetService<ILoggerFactory>()?.CreateLogger<ShortProbe>()
                    .LogWarning("Portal titles are read with the server's own analysis window ({Reason})", ex.Message);
                return real;
            }
        });
    }

    /// <summary>Whether a path is one of the plugin's addresses for a portal title's file.</summary>
    internal static bool IsPortalTitle(string? path)
        => path is not null
            && (path.Contains("/Portalito/play/", StringComparison.Ordinal)
                || path.Contains("/Portalito/vod/", StringComparison.Ordinal)
                || path.Contains("/Portalito/vodts/", StringComparison.Ordinal));

    /// <summary>Gives a reading request for a portal title the short window, unless it names one.</summary>
    internal static void Shorten(MediaInfoRequest? request)
    {
        if (request?.MediaSource is { } source && source.AnalyzeDurationMs is null or <= 0 && IsPortalTitle(source.Path))
        {
            source.AnalyzeDurationMs = JellyfinVodTrackProbe.ProbeAnalyzeDurationMs;
        }
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod is null)
        {
            return null;
        }

        if (targetMethod.Name == nameof(IMediaEncoder.GetMediaInfo) && args is { Length: > 0 })
        {
            try
            {
                Shorten(args[0] as MediaInfoRequest);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The reading goes on with the server's window.
            }
        }

        try
        {
            return targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            // As the real service threw it, not wrapped.
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }
}
