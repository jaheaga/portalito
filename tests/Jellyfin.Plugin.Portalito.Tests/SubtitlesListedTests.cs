using Jellyfin.Plugin.Portalito.Following;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class SubtitlesListedTests
{
    private static MediaStream External(string path) => new() { Type = MediaStreamType.Subtitle, IsExternal = true, Path = path };

    [Fact]
    public void A_file_beside_the_episode_that_it_doesnt_list_is_unlisted()
    {
        var streams = new[] { new MediaStream { Type = MediaStreamType.Audio } };
        Assert.True(EpisodePreparer.Unlisted(streams, new[] { "/x/Season 01/S01E02.spa.srt" }));
    }

    [Fact]
    public void Files_the_episode_lists_are_not_unlisted()
    {
        var streams = new[] { new MediaStream { Type = MediaStreamType.Audio }, External("/x/Season 01/S01E02.spa.srt") };
        Assert.False(EpisodePreparer.Unlisted(streams, new[] { "/x/Season 01/S01E02.spa.srt" }));
        Assert.False(EpisodePreparer.Unlisted(streams, Array.Empty<string>()));
        Assert.True(EpisodePreparer.Unlisted(streams, new[] { "/x/Season 01/S01E02.spa.srt", "/x/Season 01/S01E02.eng.srt" }));
    }

    [Fact]
    public void Only_the_episodes_own_subtitle_files_are_beside_it()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var name in new[] { "S01E02.strm", "S01E02.nfo", "S01E02-thumb.jpg", "S01E02.spa.srt", "S01E02.eng.vtt", "S01E03.spa.srt" })
            {
                File.WriteAllText(Path.Combine(dir.FullName, name), string.Empty);
            }

            var found = FollowSubtitles.Beside(Path.Combine(dir.FullName, "S01E02.strm")).Select(Path.GetFileName).Order().ToArray();
            Assert.Equal(new[] { "S01E02.eng.vtt", "S01E02.spa.srt" }, found);
            Assert.Empty(FollowSubtitles.Beside(Path.Combine(dir.FullName, "missing", "S01E01.strm")));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}
