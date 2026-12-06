using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Portalito.Api;

/// <summary>
/// Scripts the plugin adds to the web client (<see cref="Web.HomeTitlesMiddleware"/> puts them in its index.html):
/// public, like the web client's own files, since the page loads them before anyone signs in.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("Portalito/Web")]
public class PortalitoWebController : ControllerBase
{
    /// <summary>The "Destacados" banner of the home screen (<c>FeaturedRow</c>).</summary>
    [HttpGet("banner.js")]
    public IActionResult Banner()
    {
        var stream = typeof(PortalitoWebController).Assembly.GetManifestResourceStream("Jellyfin.Plugin.Portalito.Web.banner.js");
        if (stream is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-cache";
        return File(stream, "text/javascript; charset=utf-8");
    }
}
