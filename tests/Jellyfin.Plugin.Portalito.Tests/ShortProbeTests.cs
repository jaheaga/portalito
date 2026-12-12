using Jellyfin.Plugin.Portalito.Channels;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public class ShortProbeTests
{
    private static MediaInfoRequest Request(string? path, int? window = null)
        => new() { MediaSource = new MediaSourceInfo { Path = path, AnalyzeDurationMs = window } };

    [Theory]
    [InlineData("http://127.0.0.1:8096/Portalito/play/ABC123?s=aa", true)]
    [InlineData("http://127.0.0.1:8096/Portalito/vod/ABC123?e=1&s=aa", true)]
    [InlineData("https://server.test/Portalito/vodts/ABC123.ts?s=aa", true)]
    [InlineData("/mnt/media/Movies/A film (2020)/A film.mkv", false)]
    [InlineData("http://127.0.0.1:8096/Portalito/xvod/9.mkv?k=movie", false)]
    [InlineData("http://127.0.0.1:8096/Portalito/live/chan1.m3u8", false)]
    [InlineData(null, false)]
    public void Only_a_portal_titles_file_gets_the_short_window(string? path, bool shortened)
    {
        var request = Request(path);

        ShortProbe.Shorten(request);

        Assert.Equal(shortened ? JellyfinVodTrackProbe.ProbeAnalyzeDurationMs : null, request.MediaSource.AnalyzeDurationMs);
    }

    [Fact]
    public void A_reading_that_names_its_own_window_keeps_it()
    {
        var request = Request("http://127.0.0.1:8096/Portalito/play/ABC123?s=aa", 3000);

        ShortProbe.Shorten(request);

        Assert.Equal(3000, request.MediaSource.AnalyzeDurationMs);
        ShortProbe.Shorten(null);
        ShortProbe.Shorten(new MediaInfoRequest());
    }

    /// <summary>A stand-in for the server's encoder: records the reading it was asked for, or throws.</summary>
    public class FakeEncoder : System.Reflection.DispatchProxy
    {
        public static MediaInfoRequest? Asked { get; set; }

        public static bool Throw { get; set; }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IMediaEncoder.GetMediaInfo))
            {
                if (Throw)
                {
                    throw new InvalidOperationException("no reading");
                }

                Asked = args![0] as MediaInfoRequest;
                return Task.FromResult(new MediaBrowser.Model.MediaInfo.MediaInfo());
            }

            return targetMethod?.ReturnType == typeof(string) ? "ffmpeg-path" : null;
        }
    }

    [Fact]
    public async Task Every_call_still_reaches_the_servers_encoder()
    {
        var encoder = ShortProbe.Around(System.Reflection.DispatchProxy.Create<IMediaEncoder, FakeEncoder>());

        Assert.IsAssignableFrom<ShortProbe>(encoder);
        Assert.Equal("ffmpeg-path", encoder.EncoderPath);

        FakeEncoder.Throw = false;
        var portal = Request("http://127.0.0.1:8096/Portalito/play/ABC123?s=aa");
        await encoder.GetMediaInfo(portal, default);
        Assert.Same(portal, FakeEncoder.Asked);
        Assert.Equal(JellyfinVodTrackProbe.ProbeAnalyzeDurationMs, portal.MediaSource.AnalyzeDurationMs);

        var local = Request("/mnt/media/a.mkv");
        await encoder.GetMediaInfo(local, default);
        Assert.Null(local.MediaSource.AnalyzeDurationMs);

        // What the real one throws arrives as it threw it.
        FakeEncoder.Throw = true;
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => encoder.GetMediaInfo(local, default));
        }
        finally
        {
            FakeEncoder.Throw = false;
        }
    }

    [Fact]
    public void An_encoder_registered_another_way_is_left_alone()
    {
        var instance = System.Reflection.DispatchProxy.Create<IMediaEncoder, FakeEncoder>();
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, instance);

        ShortProbe.Wrap(services);
        using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);

        Assert.Same(instance, Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<IMediaEncoder>(provider));

        // And with none at all nothing is registered.
        var empty = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        ShortProbe.Wrap(empty);
        Assert.Empty(empty);
    }
}
