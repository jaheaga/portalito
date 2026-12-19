using Jellyfin.Plugin.Portalito.Api;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class QuietCheckTests
{
    [Fact]
    public void Nobody_watching_is_quiet()
    {
        var status = PortalitoAdminController.QuietCheck(Array.Empty<string>(), string.Empty);

        Assert.True(status.Quiet);
        Assert.Empty(status.Watching);
    }

    [Fact]
    public void Only_allowed_people_watching_is_quiet_in_any_case_and_separator()
    {
        var status = PortalitoAdminController.QuietCheck(new[] { "ana", "Luis", "ANA" }, " Ana; luis ,");

        Assert.True(status.Quiet);
        Assert.Equal(new[] { "ana", "Luis" }, status.Watching);
        Assert.Empty(status.Others);
    }

    [Fact]
    public void Anyone_else_watching_is_named()
    {
        var status = PortalitoAdminController.QuietCheck(new[] { "Eva", "Ana", "Zoe" }, "Ana");

        Assert.False(status.Quiet);
        Assert.Equal(new[] { "Eva", "Zoe" }, status.Others);
    }
}
