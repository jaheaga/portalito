using System.Net;
using System.Text;
using Jellyfin.Plugin.Portalito.Portal;
using Jellyfin.Plugin.Portalito.Proxy;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public class LiveIdentityPoolTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 9, 8, 0, 0, TimeSpan.Zero);

    private static LiveIdentityPool Pool(int count)
        => new(Enumerable.Range(0, count).Select(_ => (IStreamResolver)new FakeResolver()).ToList());

    // One request: acquire, then leave at the same moment.
    private static LiveLease? Ask(LiveIdentityPool pool, string channel, DateTimeOffset at, bool playlist = true)
    {
        var lease = pool.Acquire(channel, at, playlist);
        if (lease is not null)
        {
            pool.Leave(lease, at);
        }

        return lease;
    }

    [Theory]
    [InlineData("v4/startPlayLive failed (portal error aaa100083: signed in elsewhere)", true)]
    [InlineData("v4/startPlayLive failed (portal error aaa100027: session expired)", true)]
    [InlineData("v8/login failed (portal error aaa100010: wrong password)", true)]
    [InlineData("v8/active failed (portal error aaa100080: snToken invalid)", true)]
    [InlineData("v8/active failed (connection refused)", false)]
    [InlineData("The portal issued an snToken but no device serial, and no snToken salt is configured to derive one.", true)]
    [InlineData("v4/startPlayLive failed (portal error aaa200001: channel unavailable)", false)]
    [InlineData("v4/startPlayLive failed (timed out)", false)]
    public void Only_a_dead_or_refused_session_or_sign_in_counts_against_an_identity(string message, bool identity)
        => Assert.Equal(identity, PortalClient.IsIdentityError(new PortalException(message)));

    [Fact]
    public void A_fault_of_the_channel_or_a_lost_route_never_counts_against_an_identity()
    {
        Assert.False(PortalClient.IsIdentityError(new LiveChannelException("play_live returned no liveAddressList license (portal error aaa100083)")));
        Assert.False(PortalClient.IsIdentityError(new LiveIdentityLostException("v8/active failed")));
    }

    [Theory]
    [InlineData("v4/startPlayLive failed (portal error aaa100083: signed in elsewhere)", 10)]
    [InlineData("The portal issued an snToken but no device serial, and no snToken salt is configured to derive one.", 10)]
    [InlineData("v8/active failed (portal error aaa999999: busy)", 1)]
    public void A_dead_session_is_left_out_long_a_refused_sign_in_briefly(string message, int minutes)
        => Assert.Equal(TimeSpan.FromMinutes(minutes), PortalClient.IdentityFailurePause(new PortalException(message)));

    [Fact]
    public void A_request_from_an_earlier_turn_does_not_end_a_later_ones()
    {
        var pool = Pool(2);
        var oldTurn = pool.Acquire("a", T0)!;                   // a slow request on identity 0
        pool.Failed(oldTurn, T0);
        var onOne = Ask(pool, "a", T0.AddSeconds(1))!;          // a moves to identity 1
        var back = T0 + LiveIdentityPool.FailedPause;
        pool.Failed(onOne, back);
        var newTurn = pool.Acquire("a", back.AddSeconds(1))!;   // and back to identity 0, a new turn with a request in progress
        Assert.Equal(0, newTurn.Index);

        pool.Leave(oldTurn, back.AddSeconds(2));                // the old slow request ends

        // The new turn's request is still in progress: never released, never taken over.
        Assert.Equal(new Dictionary<string, int> { ["a"] = 0 }, pool.Holders(back + LiveIdentityPool.IdleRelease * 3));
    }

    [Fact]
    public void A_brief_failure_never_cuts_a_lasting_one_short()
    {
        var pool = Pool(2);
        var a = Ask(pool, "a", T0)!;
        pool.Failed(a, T0);                                       // signed out: 10 min
        pool.Failed(a, T0.AddSeconds(5), TimeSpan.FromMinutes(1)); // then its sign-in refused: 1 min

        // a has gone (idle); two minutes on, identity 0 is still left out while identity 1 is healthy.
        Assert.Equal(1, Ask(pool, "b", T0.AddMinutes(2))!.Index);
    }

    [Fact]
    public void A_checked_channel_gives_its_identity_back_at_once_but_not_while_a_request_runs()
    {
        var pool = Pool(1);
        var running = pool.Acquire("a", T0)!;

        Assert.False(pool.Release("a"));            // its request is still running
        pool.Leave(running, T0);
        Assert.True(pool.Release("a"));
        Assert.False(pool.Release("a"));            // holds none now
        Assert.Equal(0, Ask(pool, "b", T0.AddSeconds(1))!.Index); // free for another channel right away
    }

    [Fact]
    public void Resizing_keeps_the_channels_on_identities_that_remain()
    {
        var resolvers = Enumerable.Range(0, 3).Select(_ => (IStreamResolver)new FakeResolver()).ToList();
        var pool = new LiveIdentityPool(resolvers);
        Ask(pool, "a", T0);
        Ask(pool, "b", T0);
        Ask(pool, "c", T0);

        pool.Resize(resolvers.Take(2).ToList());

        Assert.Equal(2, pool.Count);
        Assert.Equal(new Dictionary<string, int> { ["a"] = 0, ["b"] = 1 }, pool.Holders(T0.AddSeconds(1)));
        Assert.Null(Ask(pool, "c", T0.AddSeconds(1)));

        pool.Resize(resolvers.Concat(new[] { (IStreamResolver)new FakeResolver() }).ToList());
        Assert.Equal(2, Ask(pool, "c", T0.AddSeconds(2))!.Index);
    }

    [Fact]
    public void The_same_channel_keeps_its_identity()
    {
        var pool = Pool(3);

        var first = Ask(pool, "a", T0)!;
        var again = Ask(pool, "a", T0.AddSeconds(5))!;

        Assert.Equal(first.Index, again.Index);
        Assert.Equal(first.Since, again.Since);
        Assert.Same(first.Resolver, again.Resolver);
    }

    [Fact]
    public void Different_channels_get_different_identities()
    {
        var pool = Pool(3);

        var indexes = new[] { "a", "b", "c" }.Select(c => Ask(pool, c, T0)!.Index).ToList();

        Assert.Equal(new[] { 0, 1, 2 }, indexes);
    }

    [Fact]
    public void When_every_identity_is_playing_a_new_channel_gets_none_and_nobody_loses_theirs()
    {
        var pool = Pool(2);
        Ask(pool, "a", T0);
        Ask(pool, "b", T0);

        Assert.Null(Ask(pool, "c", T0.AddSeconds(1)));
        Assert.Equal(new Dictionary<string, int> { ["a"] = 0, ["b"] = 1 }, pool.Holders(T0.AddSeconds(1)));
    }

    [Fact]
    public void A_channel_nobody_asks_for_gives_its_identity_back()
    {
        var pool = Pool(2);
        Ask(pool, "a", T0);

        Assert.Equal(new Dictionary<string, int> { ["a"] = 0 }, pool.Holders(T0 + LiveIdentityPool.IdleRelease - TimeSpan.FromSeconds(1)));
        Assert.Empty(pool.Holders(T0 + LiveIdentityPool.IdleRelease));
    }

    [Fact]
    public void While_its_channel_keeps_asking_an_identity_is_never_taken()
    {
        var pool = Pool(1);
        for (var s = 0; s <= 300; s += 10)
        {
            Ask(pool, "a", T0.AddSeconds(s));
            Assert.Null(Ask(pool, "b", T0.AddSeconds(s + 5)));
        }
    }

    [Fact]
    public void A_channel_with_a_request_in_progress_is_never_taken_over_or_released_however_long_it_takes()
    {
        // A CDN stalling a segment open for a minute: the channel is quiet, but its viewer is still watching.
        var pool = Pool(1);
        var slow = pool.Acquire("a", T0)!;

        Assert.Null(Ask(pool, "b", T0 + LiveIdentityPool.IdleRelease + TimeSpan.FromSeconds(30)));
        pool.Leave(slow, T0.AddSeconds(95));

        Assert.Null(Ask(pool, "b", T0.AddSeconds(95) + LiveIdentityPool.ReclaimAfter - TimeSpan.FromSeconds(1)));
        Assert.Equal(0, Ask(pool, "b", T0.AddSeconds(95) + LiveIdentityPool.ReclaimAfter)!.Index);
    }

    [Fact]
    public void With_every_identity_busy_a_new_channel_takes_one_whose_channel_went_quiet()
    {
        // Somebody flipping channels: each old one would otherwise hold its identity for a whole minute.
        var pool = Pool(2);
        Ask(pool, "a", T0);
        Ask(pool, "b", T0.AddSeconds(10));

        Assert.Null(Ask(pool, "c", T0 + LiveIdentityPool.ReclaimAfter - TimeSpan.FromSeconds(1)));
        var c = Ask(pool, "c", T0 + LiveIdentityPool.ReclaimAfter);

        Assert.Equal(0, c!.Index);
        Assert.Equal(new Dictionary<string, int> { ["b"] = 1, ["c"] = 0 }, pool.Holders(T0 + LiveIdentityPool.ReclaimAfter));
    }

    [Fact]
    public void A_segment_request_takes_only_a_healthy_free_identity_never_one_in_use()
    {
        var pool = Pool(2);
        Ask(pool, "a", T0);

        Assert.Equal(1, Ask(pool, "b", T0, playlist: false)!.Index);
        Assert.Null(Ask(pool, "c", T0 + LiveIdentityPool.ReclaimAfter, playlist: false));
        Assert.Equal(new Dictionary<string, int> { ["a"] = 0, ["b"] = 1 }, pool.Holders(T0 + LiveIdentityPool.ReclaimAfter));
    }

    [Fact]
    public void A_channel_moves_off_a_failed_identity_when_a_healthy_one_is_free()
    {
        var pool = Pool(2);
        var a = Ask(pool, "a", T0)!;
        pool.Failed(a, T0);

        var moved = Ask(pool, "a", T0.AddSeconds(1))!;

        Assert.Equal(1, moved.Index);
        Assert.False(pool.Holds("a", 0));
        Assert.Equal(0, Ask(pool, "b", T0 + LiveIdentityPool.FailedPause)!.Index);
    }

    [Fact]
    public void A_channel_keeps_a_failed_identity_when_no_healthy_one_is_free_so_nobody_can_snatch_it()
    {
        var pool = Pool(2);
        Ask(pool, "a", T0);
        var b = Ask(pool, "b", T0)!;
        pool.Failed(b, T0);

        Assert.Null(Ask(pool, "c", T0.AddSeconds(1)));
        Assert.Equal(1, Ask(pool, "b", T0.AddSeconds(2))!.Index);
    }

    [Fact]
    public void A_failure_reported_by_a_request_whose_channel_has_moved_off_is_ignored()
    {
        var pool = Pool(2);
        var a = Ask(pool, "a", T0)!;
        pool.Failed(a, T0);
        Ask(pool, "a", T0.AddSeconds(1));                    // a moves to identity 1
        var b = Ask(pool, "b", T0 + LiveIdentityPool.FailedPause)!; // b on identity 0, healthy again

        pool.Failed(a, T0 + LiveIdentityPool.FailedPause);    // a late report from a's old request on identity 0

        Assert.Equal(0, Ask(pool, "b", T0 + LiveIdentityPool.FailedPause + TimeSpan.FromSeconds(1))!.Index);
        Assert.Equal(0, b.Index);
    }

    [Fact]
    public async Task A_resolve_for_a_channel_that_moved_off_its_identity_is_refused()
    {
        var pool = Pool(2);
        var a = Ask(pool, "a", T0)!;
        pool.Failed(a, T0);
        Ask(pool, "a", T0.AddSeconds(1));

        await Assert.ThrowsAsync<LiveIdentityLostException>(() => pool.ResolveAsync(a, default));
        Assert.Equal(0, ((FakeResolver)a.Resolver).LiveCalls);
    }
}

public class LiveIdentityPoolProxyTests
{
    private const string Token = "00112233445566778899aabbccddeeff";
    private const string BaseAuth = "user_id=1&sign_type=cfl&token=" + Token;

    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero));
    private readonly FakeUpstream _upstream = new();
    private readonly FakeResolver[] _identities = { new(), new() };
    private readonly PortalitoProxyService _service;

    public LiveIdentityPoolProxyTests()
    {
        for (var i = 0; i < _identities.Length; i++)
        {
            // The CDN code names the identity, so a playlist request shows whose session it used.
            var (code, license) = ("id" + i, "LIC-" + i);
            _identities[i].Live = _ => new LiveStream(code, "cfl.test", BaseAuth, license, Token, null);
        }

        _service = new PortalitoProxyService(
            new HttpClient(_upstream),
            _identities[0],
            new ProxyUrlSigner("unit-test-secret", "http://127.0.0.1:8096", _clock),
            TestContentAuth.Signer(),
            new ProxyIdentity("com.example.app", "12345", "ua"),
            _clock,
            pool: new LiveIdentityPool(_identities));
        _upstream.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("#EXTM3U\n#EXTINF:5,\nseg1.ts\n", Encoding.UTF8) };
    }


    [Fact]
    public async Task Two_channels_play_on_two_identities_each_resolved_once()
    {
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await _service.GetLivePlaylistAsync("chanA", default)).Status);
            Assert.Equal(HttpStatusCode.OK, (await _service.GetLivePlaylistAsync("chanB", default)).Status);
            _clock.Now += TimeSpan.FromSeconds(5);
        }

        Assert.Equal(1, _identities[0].LiveCalls);
        Assert.Equal(1, _identities[1].LiveCalls);
        Assert.All(_upstream.Requests, r => Assert.Equal(r.Uri.AbsolutePath.EndsWith("/id0.m3u8", StringComparison.Ordinal) ? "LIC-0" : "LIC-1", r.Header("Content-License")));
    }

    [Fact]
    public async Task A_channel_past_the_last_identity_is_refused_without_touching_the_others()
    {
        await _service.GetLivePlaylistAsync("chanA", default);
        await _service.GetLivePlaylistAsync("chanB", default);
        var before = _upstream.Requests.Count;

        var third = await _service.GetLivePlaylistAsync("chanC", default);

        Assert.True(third.NoFreeIdentity);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, third.Status);
        Assert.Equal(before, _upstream.Requests.Count);
        Assert.Equal(1, _identities[0].LiveCalls);
        Assert.Equal(1, _identities[1].LiveCalls);
    }

    [Fact]
    public async Task Segments_use_the_license_of_their_channels_identity()
    {
        await _service.GetLivePlaylistAsync("chanA", default);
        await _service.GetLivePlaylistAsync("chanB", default);

        using (await _service.OpenSegmentAsync("chanB", new Uri("http://cfl.test/live/chanB/seg1.ts"), default))
        {
        }

        Assert.Equal("LIC-1", _upstream.Requests.Last().Header("Content-License"));
        Assert.Equal(1, _identities[1].LiveCalls);
    }

    [Fact]
    public async Task A_channel_back_on_an_identity_that_played_another_one_meanwhile_gets_a_new_license()
    {
        await _service.GetLivePlaylistAsync("chanA", default);           // A on identity 0
        _clock.Now += LiveIdentityPool.IdleRelease;
        await _service.GetLivePlaylistAsync("chanB", default);           // A idle: B takes identity 0
        _clock.Now += LiveIdentityPool.IdleRelease;
        await _service.GetLivePlaylistAsync("chanA", default);           // B idle: A back on identity 0

        Assert.Equal(3, _identities[0].LiveCalls);
        Assert.Equal(0, _identities[1].LiveCalls);
    }

    [Fact]
    public async Task An_identity_signed_out_elsewhere_hands_the_channel_to_another_in_the_same_request()
    {
        _identities[0].Live = _ => throw new PortalException("v4/startPlayLive failed (portal error aaa100083: signed in elsewhere)");

        var result = await _service.GetLivePlaylistAsync("chanA", default);

        Assert.Equal(HttpStatusCode.OK, result.Status);
        Assert.Equal("LIC-1", _upstream.Requests.Last().Header("Content-License"));
    }

    [Fact]
    public async Task A_409_re_resolves_on_the_same_identity_without_taking_another_channels()
    {
        await _service.GetLivePlaylistAsync("chanB", default);           // B on identity 0
        _upstream.Respond = r => r.Uri.AbsolutePath.EndsWith("/id1.m3u8", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.Conflict)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("#EXTM3U\n", Encoding.UTF8) };

        await _service.GetLivePlaylistAsync("chanA", default);           // A on identity 1: 409, one re-resolve

        Assert.Equal(1, _identities[0].LiveCalls);
        Assert.Equal(2, _identities[1].LiveCalls);
    }

    [Fact]
    public async Task A_lasting_409_moves_the_channel_to_another_identity_in_the_same_request()
    {
        _upstream.Respond = r => r.Uri.AbsolutePath.EndsWith("/id0.m3u8", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.Conflict)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("#EXTM3U\n", Encoding.UTF8) };

        var result = await _service.GetLivePlaylistAsync("chanA", default);

        Assert.Equal(HttpStatusCode.OK, result.Status);
        Assert.Equal(2, _identities[0].LiveCalls);
        Assert.Equal(1, _identities[1].LiveCalls);
    }

    [Fact]
    public async Task A_409_with_no_fresh_license_of_its_own_does_not_count_against_the_identity()
    {
        // The first 409 re-resolves (and is cured); a second within the backoff can't re-resolve, so it may just be a
        // concurrent request's newer license: the identity is not held responsible.
        var conflicts = 1;
        _upstream.Respond = _ => conflicts-- > 0
            ? new HttpResponseMessage(HttpStatusCode.Conflict)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("#EXTM3U\n", Encoding.UTF8) };
        await _service.GetLivePlaylistAsync("chanA", default);
        conflicts = 2;

        await _service.GetLivePlaylistAsync("chanA", default);
        await _service.GetLivePlaylistAsync("chanA", default);

        Assert.Equal(0, _identities[1].LiveCalls);
    }

    [Fact]
    public async Task A_whole_live_segment_is_read_on_its_channels_identity_and_holds_it_meanwhile()
    {
        await _service.GetLivePlaylistAsync("chanA", default);
        await _service.GetLivePlaylistAsync("chanB", default);
        _upstream.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[188]) };

        var segment = await _service.FetchLiveSegmentAsync("chanB", new Uri("http://cfl.test/live/id1/seg1.ts"), default);

        Assert.Equal(HttpStatusCode.OK, segment.Status);
        Assert.Equal(188, segment.Body!.Length);
        Assert.Equal("LIC-1", _upstream.Requests.Last().Header("Content-License"));
    }

    [Fact]
    public async Task A_live_segment_with_every_identity_in_use_by_other_channels_is_refused()
    {
        await _service.GetLivePlaylistAsync("chanA", default);
        await _service.GetLivePlaylistAsync("chanB", default);

        var segment = await _service.FetchLiveSegmentAsync("chanZ", new Uri("http://cfl.test/live/x/seg1.ts"), default);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, segment.Status);
    }

    [Fact]
    public async Task A_network_error_is_not_held_against_the_identity()
    {
        var calls = 0;
        _identities[0].Live = _ => ++calls == 1
            ? throw new PortalException("v4/startPlayLive failed (connection refused)")
            : new LiveStream("id0", "cfl.test", BaseAuth, "LIC-0", Token, null);

        await Assert.ThrowsAsync<PortalException>(() => _service.GetLivePlaylistAsync("chanA", default));
        await _service.GetLivePlaylistAsync("chanA", default);

        Assert.Equal(2, _identities[0].LiveCalls);
        Assert.Equal(0, _identities[1].LiveCalls);
    }

    [Fact]
    public async Task A_segment_of_a_channel_holding_no_identity_never_pushes_another_channel_out()
    {
        await _service.GetLivePlaylistAsync("chanA", default);
        await _service.GetLivePlaylistAsync("chanB", default);
        var response = await _service.OpenSegmentAsync("chanZ", new Uri("http://cfl.test/live/x/seg1.ts"), default);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(2, _identities[0].LiveCalls + _identities[1].LiveCalls);
    }

    [Fact]
    public async Task A_fault_of_the_channel_is_not_held_against_its_identity()
    {
        var calls = 0;
        _identities[0].Live = _ => ++calls == 1
            ? throw new LiveChannelException("get_slb has no cfl CDN entry for live with a 32-hex token")
            : new LiveStream("id0", "cfl.test", BaseAuth, "LIC-0", Token, null);

        await Assert.ThrowsAsync<LiveChannelException>(() => _service.GetLivePlaylistAsync("chanA", default));
        await _service.GetLivePlaylistAsync("chanA", default);

        Assert.Equal(2, _identities[0].LiveCalls);
        Assert.Equal(0, _identities[1].LiveCalls);
    }
}
