using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Portalito.Users;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class AdminOnlyLibrariesTests
{
    private static readonly Guid Movies = Guid.NewGuid();
    private static readonly Guid Series = Guid.NewGuid();
    private static readonly Guid Private4K = Guid.NewGuid();
    private static readonly Guid[] Libraries = { Movies, Series, Private4K };
    private static readonly HashSet<Guid> AdminOnly = new() { Private4K };

    private static User Person(bool all, params Guid[] folders)
    {
        var user = new User("someone", "default", "default");
        user.SetPermission(PermissionKind.EnableAllFolders, all);
        user.SetPreference(PreferenceKind.EnabledFolders, folders);
        return user;
    }

    [Fact]
    public void All_libraries_becomes_every_library_but_the_admin_only_ones()
    {
        var user = Person(all: true);
        Assert.True(UserSetup.KeepOut(user, AdminOnly, Libraries, Array.Empty<Guid>()));
        Assert.False(user.HasPermission(PermissionKind.EnableAllFolders));
        Assert.Equal(new[] { Movies, Series }, user.GetPreferenceValues<Guid>(PreferenceKind.EnabledFolders));
    }

    [Fact]
    public void A_list_only_loses_the_admin_only_ones_and_keeps_its_own_choices()
    {
        var user = Person(all: false, Series, Private4K);
        Assert.True(UserSetup.KeepOut(user, AdminOnly, Libraries, Array.Empty<Guid>()));
        Assert.Equal(new[] { Series }, user.GetPreferenceValues<Guid>(PreferenceKind.EnabledFolders));
    }

    [Fact]
    public void Nothing_to_change_reports_no_change_so_the_save_loop_ends()
    {
        var user = Person(all: false, Series);
        Assert.False(UserSetup.KeepOut(user, AdminOnly, Libraries, Array.Empty<Guid>()));
    }

    [Fact]
    public void A_new_library_joins_every_list_but_never_an_admin_only_one()
    {
        var added = Guid.NewGuid();
        var user = Person(all: false, Series);
        Assert.True(UserSetup.KeepOut(user, AdminOnly, Libraries.Append(added).ToArray(), new[] { added, Private4K }));
        Assert.Equal(new[] { Series, added }, user.GetPreferenceValues<Guid>(PreferenceKind.EnabledFolders));
        Assert.False(UserSetup.KeepOut(user, AdminOnly, Libraries.Append(added).ToArray(), new[] { added }));
    }

    [Fact]
    public void An_administrator_is_left_alone()
    {
        var admin = Person(all: true);
        admin.SetPermission(PermissionKind.IsAdministrator, true);
        Assert.False(UserSetup.KeepOut(admin, AdminOnly, Libraries, Array.Empty<Guid>()));
        Assert.True(admin.HasPermission(PermissionKind.EnableAllFolders));
    }

    [Fact]
    public void Without_admin_only_libraries_all_libraries_stays()
    {
        var user = Person(all: true);
        Assert.False(UserSetup.KeepOut(user, new HashSet<Guid>(), Libraries, Array.Empty<Guid>()));
        Assert.True(user.HasPermission(PermissionKind.EnableAllFolders));
    }

    [Fact]
    public void Admin_only_names_are_read_by_semicolon_comma_or_line()
    {
        Assert.Equal(new[] { "Movies 4K", "TV Shows 4K", "One Pace" }, UserSetup.AdminOnlyNames("Movies 4K;TV Shows 4K, One Pace"));
        Assert.Equal(new[] { "A", "B" }, UserSetup.AdminOnlyNames(" A \n B ;"));
        Assert.Empty(UserSetup.AdminOnlyNames(null));
    }
}
