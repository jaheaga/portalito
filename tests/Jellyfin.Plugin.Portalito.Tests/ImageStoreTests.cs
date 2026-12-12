using Jellyfin.Plugin.Portalito.Following;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class ImageStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "image-store-tests-" + Guid.NewGuid().ToString("N"));
    private readonly ManualClock _clock = new(DateTimeOffset.UtcNow);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    // A picture: these start like a JPEG.
    private static byte[] Jpeg(params byte[] rest) => [0xFF, 0xD8, 0xFF, .. rest];

    private static Func<CancellationToken, Task<byte[]?>> Download(byte[]? image, Action called)
        => _ =>
        {
            called();
            return Task.FromResult(image);
        };

    [Fact]
    public async Task An_image_is_downloaded_once_and_read_from_disk_after()
    {
        var store = new ImageStore(_dir, clock: _clock);
        var image = Jpeg(1, 2, 3, 4);
        var downloads = 0;

        Assert.Equal(image, await store.GetAsync("http://img.test/a.jpg", Download(image, () => downloads++), default));
        Assert.Equal(image, await store.GetAsync("http://img.test/a.jpg", Download(null, () => downloads++), default));
        Assert.Equal(image, await new ImageStore(_dir, clock: _clock).GetAsync("http://img.test/a.jpg", Download(null, () => downloads++), default));

        Assert.Equal(1, downloads);
    }

    [Fact]
    public async Task Each_address_is_its_own_image_and_a_failed_download_keeps_nothing()
    {
        var store = new ImageStore(_dir, clock: _clock);
        var downloads = 0;

        Assert.Null(await store.GetAsync("http://img.test/missing.jpg", Download(null, () => downloads++), default));
        Assert.Empty(await store.GetAsync("http://img.test/empty.jpg", Download([], () => downloads++), default) ?? []);
        Assert.Equal(Jpeg(7), await store.GetAsync("http://img.test/b.jpg", Download(Jpeg(7), () => downloads++), default));
        Assert.Equal(Jpeg(8), await store.GetAsync("http://img.test/b.jpg?x=1", Download(Jpeg(8), () => downloads++), default));

        // The two that brought nothing are asked for again.
        await store.GetAsync("http://img.test/missing.jpg", Download(null, () => downloads++), default);
        await store.GetAsync("http://img.test/empty.jpg", Download([], () => downloads++), default);
        Assert.Equal(6, downloads);
        Assert.Equal(2, Directory.GetFiles(_dir, "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task An_image_is_downloaded_again_a_month_after_its_download_however_often_it_was_read()
    {
        var store = new ImageStore(_dir, clock: _clock);
        var downloads = 0;
        await store.GetAsync("http://img.test/logo.png", Download(Jpeg(1), () => downloads++), default);

        _clock.Now += TimeSpan.FromDays(20);
        Assert.Equal(Jpeg(1), await store.GetAsync("http://img.test/logo.png", Download(Jpeg(2), () => downloads++), default));
        _clock.Now += TimeSpan.FromDays(11);

        // The address may hold another picture by now.
        Assert.Equal(Jpeg(2), await store.GetAsync("http://img.test/logo.png", Download(Jpeg(2), () => downloads++), default));
        Assert.Equal(2, downloads);
    }

    [Fact]
    public async Task What_does_not_start_like_a_picture_is_handed_back_but_never_kept()
    {
        var store = new ImageStore(_dir, clock: _clock);
        var page = "<html>error</html>"u8.ToArray();
        var downloads = 0;

        Assert.Equal(page, await store.GetAsync("http://img.test/a.jpg", Download(page, () => downloads++), default));
        Assert.Equal(Jpeg(5), await store.GetAsync("http://img.test/a.jpg", Download(Jpeg(5), () => downloads++), default));
        Assert.Equal(2, downloads);

        Assert.True(ImageStore.LooksLikeImage([0x89, (byte)'P', (byte)'N', (byte)'G', 1]));
        Assert.True(ImageStore.LooksLikeImage("GIF89a"u8));
        Assert.False(ImageStore.LooksLikeImage([]));
    }

    [Fact]
    public async Task The_sweep_deletes_what_is_past_its_month_and_stale_temporary_files()
    {
        var store = new ImageStore(_dir, clock: _clock);
        await store.GetAsync("http://img.test/old.jpg", Download(Jpeg(1), () => { }), default);
        _clock.Now += TimeSpan.FromDays(25);
        await store.GetAsync("http://img.test/new.jpg", Download(Jpeg(2), () => { }), default);
        var temp = Path.Combine(_dir, "zz", "left.tmp");
        Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
        File.WriteAllBytes(temp, [1]);
        File.SetLastWriteTimeUtc(temp, _clock.Now.UtcDateTime.AddHours(-2));
        _clock.Now += TimeSpan.FromDays(6);

        Assert.True(store.Sweep(_clock.Now));

        Assert.Single(Directory.GetFiles(_dir, "*", SearchOption.AllDirectories));
        var downloads = 0;
        await store.GetAsync("http://img.test/new.jpg", Download(Jpeg(9), () => downloads++), default);
        Assert.Equal(0, downloads);
    }

    [Fact]
    public async Task Past_the_size_limit_the_oldest_go_first()
    {
        var store = new ImageStore(_dir, clock: _clock, maxBytes: 250);
        foreach (var name in new[] { "a", "b", "c" })
        {
            await store.GetAsync($"http://img.test/{name}.jpg", Download(Jpeg(new byte[97]), () => { }), default);
            _clock.Now += TimeSpan.FromHours(2);
        }

        store.Sweep(_clock.Now);

        var downloads = 0;
        await store.GetAsync("http://img.test/c.jpg", Download(Jpeg(1), () => downloads++), default);
        await store.GetAsync("http://img.test/b.jpg", Download(Jpeg(1), () => downloads++), default);
        Assert.Equal(0, downloads);
        await store.GetAsync("http://img.test/a.jpg", Download(Jpeg(1), () => downloads++), default);
        Assert.Equal(1, downloads);
    }

    [Fact]
    public async Task A_download_that_throws_is_the_callers_to_handle_and_keeps_nothing()
    {
        var store = new ImageStore(_dir, clock: _clock);

        await Assert.ThrowsAsync<HttpRequestException>(() => store.GetAsync("http://img.test/a.jpg", _ => throw new HttpRequestException("down"), default));
        Assert.False(Directory.Exists(_dir) && Directory.GetFiles(_dir, "*", SearchOption.AllDirectories).Length > 0);
    }
}
