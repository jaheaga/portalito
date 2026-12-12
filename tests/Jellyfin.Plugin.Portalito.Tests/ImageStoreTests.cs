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
        var image = new byte[] { 1, 2, 3, 4 };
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
        Assert.Equal([7], await store.GetAsync("http://img.test/b.jpg", Download([7], () => downloads++), default));
        Assert.Equal([8], await store.GetAsync("http://img.test/b.jpg?x=1", Download([8], () => downloads++), default));

        // The two that brought nothing are asked for again.
        await store.GetAsync("http://img.test/missing.jpg", Download(null, () => downloads++), default);
        await store.GetAsync("http://img.test/empty.jpg", Download([], () => downloads++), default);
        Assert.Equal(6, downloads);
        Assert.Equal(2, Directory.GetFiles(_dir, "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task What_nobody_asked_for_in_a_month_goes_and_what_is_used_stays()
    {
        var store = new ImageStore(_dir, clock: _clock);
        await store.GetAsync("http://img.test/old.jpg", Download([1], () => { }), default);
        await store.GetAsync("http://img.test/used.jpg", Download([2], () => { }), default);

        _clock.Now += TimeSpan.FromDays(20);
        await store.GetAsync("http://img.test/used.jpg", Download(null, () => { }), default);
        _clock.Now += TimeSpan.FromDays(15);
        store.Sweep(_clock.Now);

        var downloads = 0;
        Assert.Equal([2], await store.GetAsync("http://img.test/used.jpg", Download([9], () => downloads++), default));
        Assert.Equal([9], await store.GetAsync("http://img.test/old.jpg", Download([9], () => downloads++), default));
        Assert.Equal(1, downloads);
    }

    [Fact]
    public async Task Past_the_size_limit_the_oldest_go_first()
    {
        var store = new ImageStore(_dir, clock: _clock, maxBytes: 250);
        foreach (var name in new[] { "a", "b", "c" })
        {
            await store.GetAsync($"http://img.test/{name}.jpg", Download(new byte[100], () => { }), default);
            _clock.Now += TimeSpan.FromHours(2);
        }

        store.Sweep(_clock.Now);

        var downloads = 0;
        await store.GetAsync("http://img.test/c.jpg", Download(new byte[100], () => downloads++), default);
        await store.GetAsync("http://img.test/b.jpg", Download(new byte[100], () => downloads++), default);
        Assert.Equal(0, downloads);
        await store.GetAsync("http://img.test/a.jpg", Download(new byte[100], () => downloads++), default);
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
