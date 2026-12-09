namespace Jellyfin.Plugin.Portalito.Portal;

/// <summary>
/// A live channel the portal can't serve as asked (no license in its play answer, no usable CDN): a fault of the channel,
/// not of the identity that asked, so the live identity pool doesn't hold it against that identity.
/// </summary>
public sealed class LiveChannelException : PortalException
{
    public LiveChannelException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// A live request queued behind a resolve on an identity its channel has since moved off: resolving there would take the
/// license of whatever channel plays on it now. Neither the channel's nor the identity's fault; the request is re-routed.
/// </summary>
public sealed class LiveIdentityLostException : PortalException
{
    public LiveIdentityLostException(string message)
        : base(message)
    {
    }
}
