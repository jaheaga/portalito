using System.Globalization;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Portalito.Events;
using Jellyfin.Plugin.Portalito.Sports;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Api;

/// <summary>What the events script reads on each run: the saved rules (null: none saved) and the events not to publish again.</summary>
public sealed record SportsRulesAnswer(SportsRules? Rules, IReadOnlyList<string> Skip);

/// <summary>What the page sends to keep an automatic event from coming back.</summary>
public sealed record SportsSkipRequest
{
    public string Key { get; init; } = string.Empty;

    public string? Title { get; init; }

    public DateTimeOffset? Start { get; init; }
}

/// <summary>
/// The "Sports" page's server side, for administrators: the rules an operator's events script follows
/// (<see cref="SportsRules"/>), the teams and matches of a league from the public results source, the script's last
/// report, and the automatic events not to publish again. The plugin publishes nothing from here: the script does,
/// through <see cref="PortalitoEventsController"/>.
/// </summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("Portalito/Sports")]
public class PortalitoSportsController : ControllerBase
{
    private readonly SportsStore _store;
    private readonly ResultsSource _results;
    private readonly ILogger<PortalitoSportsController> _logger;

    public PortalitoSportsController(SportsStore store, ResultsSource results, ILogger<PortalitoSportsController> logger)
    {
        _store = store;
        _results = results;
        _logger = logger;
    }

    /// <summary>The saved rules and the skipped events' keys.</summary>
    [HttpGet("Rules")]
    public ActionResult<SportsRulesAnswer> Rules()
        => Ok(new SportsRulesAnswer(SportsRulesJson.Parse(Plugin.Instance?.Configuration.SportsRules), _store.Skips().Select(s => s.Key).ToList()));

    /// <summary>Saves the rules (tidied); 400 with every problem when they don't hold together.</summary>
    [HttpPost("Rules")]
    public ActionResult<SportsRules> SaveRules([FromBody] SportsRules rules)
    {
        if (Plugin.Instance is not { } plugin)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var (clean, problems) = SportsRulesJson.Clean(rules);
        if (problems.Count > 0)
        {
            return BadRequest(string.Join("\n", problems));
        }

        plugin.Configuration.SportsRules = SportsRulesJson.Write(clean);
        plugin.SaveConfiguration();
        _logger.LogInformation("Sports: rules saved ({Leagues} leagues, {On} on)", clean.Leagues.Count, clean.Leagues.Count(l => l.On));
        return Ok(clean);
    }

    /// <summary>A league's teams, from the results source (502 when it doesn't answer).</summary>
    [HttpGet("Teams")]
    public async Task<ActionResult<IReadOnlyList<SportsTeamInfo>>> Teams([FromQuery] string league, CancellationToken cancellationToken)
    {
        if (!SportsRulesJson.IsCode(league))
        {
            return BadRequest("Not a league code.");
        }

        try
        {
            return Ok(await _results.TeamsAsync(league, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            _logger.LogWarning("Sports: the results source didn't list the teams of {League} ({Reason})", league, ex.Message);
            return StatusCode(StatusCodes.Status502BadGateway, "The results source didn't answer.");
        }
    }

    /// <summary>A league's matches starting on <paramref name="date"/> (<c>yyyy-MM-dd</c>, the events' time zone).</summary>
    [HttpGet("Matches")]
    public async Task<ActionResult<IReadOnlyList<SportsMatch>>> Matches([FromQuery] string league, [FromQuery] string date, CancellationToken cancellationToken)
    {
        if (!SportsRulesJson.IsCode(league))
        {
            return BadRequest("Not a league code.");
        }

        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            return BadRequest("The date must read as yyyy-MM-dd.");
        }

        try
        {
            return Ok(await _results.MatchesAsync(league, day, FeaturedEvents.DefaultOffset, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            _logger.LogWarning("Sports: the results source didn't list the matches of {League} on {Date} ({Reason})", league, date, ex.Message);
            return StatusCode(StatusCodes.Status502BadGateway, "The results source didn't answer.");
        }
    }

    /// <summary>The script's last report (204 before the first).</summary>
    [HttpGet("Report")]
    public ActionResult Report()
        => _store.Report() is { } report ? Content(report.ToJsonString(), "application/json") : NoContent();

    /// <summary>The script leaves its run's report (a JSON object, at most <see cref="SportsStore.MaxReportBytes"/>).</summary>
    [HttpPost("Report")]
    public ActionResult SaveReport([FromBody] JsonNode? report)
        => _store.SaveReport(report) ? NoContent() : BadRequest("A JSON object of at most 512 KB.");

    /// <summary>The automatic events not to publish again.</summary>
    [HttpGet("Skip")]
    public ActionResult<IReadOnlyList<SportsSkip>> Skips() => Ok(_store.Skips());

    /// <summary>Keeps an automatic event from being published again (the page removes the event itself).</summary>
    [HttpPost("Skip")]
    public ActionResult<SportsSkip> Skip([FromBody] SportsSkipRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Key) || request.Key.Length > 200)
        {
            return BadRequest("A key is needed.");
        }

        var skip = _store.AddSkip(request.Key, request.Title, request.Start);
        _logger.LogInformation("Sports: {Key} ({Title}) won't be published again", skip.Key, skip.Title);
        return Ok(skip);
    }

    /// <summary>Lets the script publish a skipped event again.</summary>
    [HttpDelete("Skip")]
    public ActionResult Unskip([FromQuery] string key)
        => _store.RemoveSkip(key ?? string.Empty) ? NoContent() : NotFound();
}
