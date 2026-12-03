using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Portalito.Following;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Portalito.Recent;

/// <summary>
/// Who gets a "Para ti" library: every enabled user who can open the Portalito VOD channel (the same rule that shares the
/// plugin's other libraries, <see cref="FollowLibrary.HideAndShareAsync"/>). Someone who can't would get a library of
/// titles they're blocked from.
/// </summary>
public static class ForYouAudience
{
    public static IReadOnlyList<ForYouUser> Users(IUserManager users, ILibraryManager library)
    {
        var channel = library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Channel }, Name = "Portalito VOD" })
            .Select(c => (Guid?)c.Id)
            .FirstOrDefault();
        return FollowLibrary.AllUsers(users)
            .Where(u => !u.HasPermission(PermissionKind.IsDisabled))
            .Where(u => u.HasPermission(PermissionKind.EnableAllChannels)
                        || (channel is { } id
                            ? u.GetPreferenceValues<Guid>(PreferenceKind.EnabledChannels).Contains(id)
                            // The channel not indexed yet (early at startup): anyone given channels keeps theirs, rather
                            // than a cleanup removing it.
                            : u.GetPreferenceValues<Guid>(PreferenceKind.EnabledChannels).Length > 0))
            .OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase)
            .Select(u => new ForYouUser(u.Id, u.Username))
            .ToList();
    }
}
