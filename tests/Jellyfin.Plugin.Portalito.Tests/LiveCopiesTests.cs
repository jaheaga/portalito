using Jellyfin.Plugin.Portalito.Events;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class LiveCopiesTests
{
    private static string Touch(string root, string folder, string name)
    {
        Directory.CreateDirectory(Path.Combine(root, folder));
        var path = Path.Combine(root, folder, name);
        File.WriteAllText(path, string.Empty);
        return path;
    }

    [Fact]
    public void The_copies_of_a_portal_channel_are_its_tagged_strm_files_in_portal_folders_in_order()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var deportes = Touch(root, "deportes", "Sports+ HD [portalito-cyx_177].strm");
            var colombia = Touch(root, "colombia", "Sports+ HD [portalito-cyx_177].strm");
            Touch(root, "colombia", "Sports+ HD [portalito-cyx_177].nfo");
            Touch(root, "colombia", "Sports+ HD [portalito-cyx_177]-thumb.jpg");
            Touch(root, "colombia", "Other [portalito-cyx_1770].strm");
            Touch(root, "iptv__eventos", "Sports+ [portalito-cyx_177].strm");

            Assert.Equal(new[] { colombia, deportes }, LiveCopies.Paths(root, "cyx_177"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void No_copy_for_an_unknown_code_an_unsafe_code_or_a_missing_root()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Touch(root, "deportes", "Sports+ HD [portalito-cyx_177].strm");
            Assert.Empty(LiveCopies.Paths(root, "cyx_999"));
            Assert.Empty(LiveCopies.Paths(root, "*"));
            Assert.Empty(LiveCopies.Paths(root, string.Empty));
            Assert.Empty(LiveCopies.Paths(Path.Combine(root, "missing"), "cyx_177"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Only_a_live_tv_channel_has_a_copy()
    {
        Assert.Null(LiveCopies.Of(null!, "/nowhere", new MediaBrowser.Controller.Entities.Video { Name = "Sports+ HD" }));
        Assert.Null(LiveCopies.Of(null!, "/nowhere", null));
    }
}
