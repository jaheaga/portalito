using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Portalito.Configuration;
using Jellyfin.Plugin.Portalito.Recent;
using Jint;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

/// <summary>
/// The config page is plain HTML/JS that Jellyfin serves from an embedded resource; nothing in the build checks that it
/// lines up with <see cref="PluginConfiguration"/>. These tests catch the mismatches that would otherwise only show up as
/// an empty or non-saving page in a running Jellyfin. The page's script loads, saves, imports and exports every setting
/// through one field registry (<c>var fields = [...]</c>), so most checks are about that registry.
/// </summary>
public class ConfigPageTests
{
    // Set programmatically (generated on first use / a one-time migration flag / learned), deliberately not on the page.
    private static readonly string[] NotOnThePage = { nameof(PluginConfiguration.ProxySigningSecret), nameof(PluginConfiguration.FeaturedRowsSeeded), nameof(PluginConfiguration.TrackScanResized), nameof(PluginConfiguration.DiscoveredSeeds), nameof(PluginConfiguration.LiveDeviceSerials), nameof(PluginConfiguration.SportsRules) };

    private static readonly Lazy<string> Html = new(() =>
    {
        var path = PluginWithoutHost().GetPages().First().EmbeddedResourcePath;
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream(path)
            ?? throw new InvalidOperationException($"Embedded resource '{path}' not found. Resources: {string.Join(", ", typeof(Plugin).Assembly.GetManifestResourceNames())}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    // GetPages/Id only read constants; the constructor just needs Jellyfin's services.
    private static Plugin PluginWithoutHost() => (Plugin)RuntimeHelpers.GetUninitializedObject(typeof(Plugin));

    /// <summary>The registry: (id, type) for every setting the script handles.</summary>
    private static (string Id, string Type)[] Registry()
    {
        var list = Regex.Match(Html.Value, @"var fields = \[(.*?)\]\.map", RegexOptions.Singleline).Groups[1].Value;
        return Regex.Matches(list, @"\['(\w+)', '(\w+)'\]").Select(m => (m.Groups[1].Value, m.Groups[2].Value)).ToArray();
    }

    /// <summary>The selects the script builds itself (the Novedades catalog pickers), by id.</summary>
    private static string[] ScriptedSelects()
    {
        var map = Regex.Match(Html.Value, @"var novedadesCatalog = \{(.*?)\};").Groups[1].Value;
        return Regex.Matches(map, @":\s*'(\w+)'").Select(m => m.Groups[1].Value).ToArray();
    }

    /// <summary>Elements with an id and their tag/type: input (with its type), select, textarea.</summary>
    private static Dictionary<string, string> Controls()
    {
        var controls = new Dictionary<string, string>();
        foreach (Match m in Regex.Matches(Html.Value, @"<input\s+id=""(\w+)""\s+type=""(\w+)"""))
        {
            controls[m.Groups[1].Value] = m.Groups[2].Value;
        }

        foreach (Match m in Regex.Matches(Html.Value, @"<(select|textarea)\s+id=""(\w+)"""))
        {
            controls[m.Groups[2].Value] = m.Groups[1].Value;
        }

        foreach (var id in ScriptedSelects())
        {
            controls[id] = "select";
        }

        return controls;
    }

    private static HashSet<string> Properties()
        => typeof(PluginConfiguration).GetProperties().Select(p => p.Name).ToHashSet();

    private static string[] EditableProperties()
        => typeof(PluginConfiguration)
            .GetProperties()
            .Where(p => p.DeclaringType == typeof(PluginConfiguration) && p.CanWrite)
            .Select(p => p.Name)
            .Except(NotOnThePage)
            .ToArray();

    [Fact]
    public void The_page_resources_named_by_GetPages_are_embedded_in_the_assembly()
    {
        var pages = PluginWithoutHost().GetPages().ToList();

        Assert.All(pages, page => Assert.NotNull(typeof(Plugin).Assembly.GetManifestResourceStream(page.EmbeddedResourcePath)));
        Assert.Equal(new[] { "Portalito", "PortalitoEnVivo", "PortalitoDeportes" }, pages.Select(p => p.Name));
        Assert.True(pages[1].EnableInMainMenu);
        Assert.True(pages[2].EnableInMainMenu);
    }

    [Fact]
    public void The_page_uses_the_plugin_id()
        => Assert.Contains($"var pluginId = '{PluginWithoutHost().Id}';", Html.Value);

    [Fact]
    public void Every_editable_configuration_property_is_in_the_field_registry()
    {
        Assert.NotEmpty(Registry());
        Assert.Empty(EditableProperties().Except(Registry().Select(f => f.Id)));
    }

    [Fact]
    public void Every_registry_field_is_a_configuration_property_listed_once()
    {
        var ids = Registry().Select(f => f.Id).ToArray();

        Assert.All(ids, id => Assert.Contains(id, Properties()));
        Assert.Equal(ids.Length, ids.Distinct().Count());
    }

    [Fact]
    public void Every_registry_field_has_a_control_of_its_kind()
    {
        var controls = Controls();
        foreach (var (id, type) in Registry())
        {
            Assert.True(controls.TryGetValue(id, out var control), $"{id} has no control on the page");
            var expected = type switch
            {
                "bool" => new[] { "checkbox" },
                "text" => new[] { "text", "password", "url", "hidden" },
                "list" => new[] { "textarea" },
                "select" => new[] { "select" },
                "number" => new[] { "number" },
                _ => Array.Empty<string>(),
            };
            Assert.Contains(control, expected);
            var property = typeof(PluginConfiguration).GetProperty(id)!.PropertyType;
            Assert.Equal(type switch { "bool" => typeof(bool), "number" => typeof(int), _ => typeof(string) }, property);
        }
    }

    [Fact]
    public void Every_settings_control_on_the_page_is_in_the_registry()
    {
        var registered = Registry().Select(f => f.Id).ToHashSet();
        var settingsControls = Controls().Keys.Where(Properties().Contains);

        Assert.All(settingsControls, id => Assert.Contains(id, registered));
    }

    [Fact]
    public void Every_env_example_key_is_a_setting_on_the_page()
    {
        static string Normalize(string key) => Regex.Replace(key.ToUpperInvariant().Replace("PORTALITO_", string.Empty, StringComparison.Ordinal), "[^A-Z0-9]", string.Empty);
        var envExample = Path.Combine(RepoRoot(), ".env.example");
        var keys = File.ReadAllLines(envExample)
            .Select(l => Regex.Match(l, @"^(PORTALITO_\w+)="))
            .Where(m => m.Success)
            .Select(m => Normalize(m.Groups[1].Value))
            .ToHashSet();
        var registry = Registry().Select(f => Normalize(f.Id)).ToHashSet();

        // Learned by the plugin itself (not on the page; listed in .env.example only for reference).
        keys.Remove(Normalize(nameof(PluginConfiguration.DiscoveredSeeds)));
        keys.Remove(Normalize(nameof(PluginConfiguration.LiveDeviceSerials)));
        Assert.Empty(keys.Except(registry));
        Assert.Empty(registry.Except(keys));
    }

    [Fact]
    public void The_bulk_import_export_controls_are_wired()
    {
        Assert.Contains(@"id=""ImportExportText""", Html.Value);
        Assert.Contains("el('PortalitoImportButton').addEventListener('click'", Html.Value);
        Assert.Contains("el('PortalitoExportButton').addEventListener('click'", Html.Value);
    }

    [Fact]
    public void Secrets_are_masked_inputs()
    {
        foreach (var id in new[]
                 {
                     nameof(PluginConfiguration.TripleDesKeyHex), nameof(PluginConfiguration.DeviceSn), nameof(PluginConfiguration.DeviceToken),
                     nameof(PluginConfiguration.AccountPassword), nameof(PluginConfiguration.TmdbApiKey), nameof(PluginConfiguration.RequestSignSecret),
                     nameof(PluginConfiguration.DiscoveryAesKey), nameof(PluginConfiguration.LoginPasswordSalt), nameof(PluginConfiguration.SnTokenSalt),
                     nameof(PluginConfiguration.ContentAuthSaltHex), nameof(PluginConfiguration.XtreamPassword),
                 })
        {
            Assert.Matches($@"<input\s+id=""{id}""\s+type=""password""", Html.Value);
        }
    }

    [Fact]
    public void The_tabs_and_panels_match()
    {
        var tabs = Regex.Matches(Html.Value, @"role=""tab"" id=""ptl-tab-(\w+)"" aria-controls=""ptl-panel-(\w+)""").ToArray();
        var panels = Regex.Matches(Html.Value, @"role=""tabpanel"" id=""ptl-panel-(\w+)"" aria-labelledby=""ptl-tab-(\w+)""").ToArray();

        Assert.NotEmpty(tabs);
        Assert.All(tabs, t => Assert.Equal(t.Groups[1].Value, t.Groups[2].Value));
        Assert.Equal(tabs.Select(t => t.Groups[1].Value), panels.Select(p => p.Groups[1].Value));
        Assert.All(panels, p => Assert.Equal(p.Groups[1].Value, p.Groups[2].Value));
    }

    [Fact]
    public void Every_built_in_library_group_has_a_card_and_every_novedades_library_a_catalog_picker()
    {
        foreach (var group in Enum.GetValues<LibraryGroup>().Where(g => g != LibraryGroup.Custom))
        {
            Assert.Matches($@"\b{group}: \{{ title:", Html.Value);
        }

        var pickers = Regex.Matches(Regex.Match(Html.Value, @"var novedadesCatalog = \{(.*?)\};").Groups[1].Value, @"'([\w-]+)':").Select(m => m.Groups[1].Value);
        Assert.Equal(LibraryPresets.All.Where(p => p.Group == LibraryGroup.Novedades).Select(p => p.Key).Order(), pickers.Order());
    }

    // ---- The page's script, run for real (Jint) ----

    private static string Script() => Regex.Match(Html.Value, @"<script type=""text/javascript"">(.*?)</script>", RegexOptions.Singleline).Groups[1].Value;

    /// <summary>An engine with the page's pure helpers loaded (the <c>// &lt;pure&gt;</c> block), as <c>PortalitoConfig</c>.</summary>
    private static Engine Pure()
    {
        var block = Regex.Match(Script(), @"// <pure>(.*?)// </pure>", RegexOptions.Singleline);
        Assert.True(block.Success, "the page's script lost its <pure> block");
        return new Engine().Execute(block.Groups[1].Value);
    }

    private static string EnvExample() => File.ReadAllText(Path.Combine(RepoRoot(), ".env.example"));

    [Fact]
    public void The_whole_page_script_parses()
        => Engine.PrepareScript(Script()); // a syntax error would leave the page dead in Jellyfin

    [Fact]
    public void Importing_env_example_gives_every_setting_its_default()
    {
        var engine = Pure();
        engine.SetValue("text", EnvExample());
        var pairs = engine.Evaluate("JSON.stringify(PortalitoConfig.parseEnv(text))").AsString();
        var values = System.Text.Json.JsonSerializer.Deserialize<string[][]>(pairs)!.ToDictionary(p => p[0], p => p[1]);
        var defaults = new PluginConfiguration();

        // Trailing "# comments" are never part of a value: that turned libraries off and switched some off by name.
        Assert.All(values, kv => Assert.DoesNotContain(" #", kv.Value));
        Assert.Equal("true", values["PORTALITO_LIBRARIES_ENABLED"]);
        Assert.Equal(string.Empty, values["PORTALITO_DISABLED_LIBRARIES"]);
        Assert.Equal(string.Empty, values["PORTALITO_CATEGORY_LIBRARIES"]);
        Assert.Equal(string.Empty, values["PORTALITO_RECENT_MOVIES_CATALOG"]);
        Assert.Equal(defaults.FeaturedRows, values["PORTALITO_FEATURED_ROWS"]);
        foreach (var bool_ in typeof(PluginConfiguration).GetProperties().Where(p => p.PropertyType == typeof(bool) && p.CanWrite))
        {
            var key = engine.Evaluate($"PortalitoConfig.envKey('{bool_.Name}')").AsString();
            if (values.TryGetValue(key, out var value) && value.Length > 0)
            {
                Assert.Equal((bool)bool_.GetValue(defaults)!, engine.Evaluate($"PortalitoConfig.parseBool('{value}', false)").AsBoolean());
            }
        }
    }

    [Fact]
    public void Export_writes_the_keys_env_example_uses()
    {
        var engine = Pure();
        var keys = Regex.Matches(EnvExample(), @"^(PORTALITO_\w+)=", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToHashSet();

        Assert.All(Registry(), f => Assert.Contains(engine.Evaluate($"PortalitoConfig.envKey('{f.Id}')").AsString(), keys));
    }

    [Theory]
    [InlineData("value   # a comment", "value")]
    [InlineData("pa#ss", "pa#ss")]
    [InlineData("\"a # b\"", "a # b")]
    [InlineData("'x y'  # note", "x y")]
    [InlineData("", "")]
    [InlineData("             # blank, with a comment", "")]
    public void Env_values_lose_comments_and_quotes(string raw, string expected)
    {
        var engine = Pure();
        engine.SetValue("raw", raw);
        Assert.Equal(expected, engine.Evaluate("PortalitoConfig.envValue(raw)").AsString());
    }

    [Fact]
    public void A_blank_imported_boolean_means_its_default()
    {
        var engine = Pure();
        Assert.True(engine.Evaluate("PortalitoConfig.parseBool('', true)").AsBoolean());
        Assert.False(engine.Evaluate("PortalitoConfig.parseBool('', false)").AsBoolean());
        Assert.False(engine.Evaluate("PortalitoConfig.parseBool('false', true)").AsBoolean());
        Assert.True(engine.Evaluate("PortalitoConfig.parseBool('Yes', false)").AsBoolean());
    }

    [Fact]
    public void Catalogs_parse_and_resolve_as_the_server_does()
    {
        var engine = Pure();
        Assert.Equal("[{\"code\":\"a\",\"label\":\"Uno\"},{\"code\":\"b\",\"label\":\"Dos\"}]", engine.Evaluate("JSON.stringify(PortalitoConfig.parseCatalogs('a:Uno, :NoCode, nolabel:, plain\\nb:Dos'))").AsString());

        // A code match wins over a label match, as RecentLibraries.FindCatalog does.
        var list = "PortalitoConfig.parseCatalogs('series:Foo, anime:series')";
        Assert.Equal("series", engine.Evaluate($"PortalitoConfig.findCatalog({list}, 'SERIES').code").AsString());
        Assert.Equal("series", engine.Evaluate($"PortalitoConfig.findCatalog({list}, 'foo').code").AsString());
        Assert.True(engine.Evaluate($"PortalitoConfig.findCatalog({list}, 'nada')").IsNull());
    }

    [Fact]
    public void Checkboxes_keep_disabled_keys_the_page_does_not_show()
    {
        var engine = Pure();
        var merged = engine.Evaluate("PortalitoConfig.mergeDisabled('Genre-Horror, future-key', ['genre-horror', 'genre-action'], ['genre-action'])").AsString();

        Assert.Equal("future-key,genre-action", merged);
        Assert.Equal("[\"genre-horror\",\"x\"]", engine.Evaluate("JSON.stringify(PortalitoConfig.disabledKeys('Genre-Horror; x'))").AsString());
    }

    [Fact]
    public void Page_defaults_match_the_settings_defaults()
    {
        var map = Regex.Match(Html.Value, @"var defaults = \{(.*?)\};").Groups[1].Value;
        // Values are bare booleans or single-quoted strings (which may contain spaces, e.g. SeasonalLibraries).
        var pageDefaults = Regex.Matches(map, @"(\w+): (true|false|'[^']*')").ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value.Trim('\''));
        var config = new PluginConfiguration();

        foreach (var (id, type) in Registry().Where(f => f.Type == "bool"))
        {
            var expected = (bool)typeof(PluginConfiguration).GetProperty(id)!.GetValue(config)!;
            Assert.Equal(expected, pageDefaults.TryGetValue(id, out var v) && v == "true");
        }

        Assert.Equal(config.PlaybackSource, pageDefaults[nameof(PluginConfiguration.PlaybackSource)]);
        Assert.Equal(config.SeasonalLibraries, pageDefaults[nameof(PluginConfiguration.SeasonalLibraries)]);
    }

    [Fact]
    public void Picked_names_are_written_as_the_server_reads_them()
    {
        var engine = Pure();

        // ',' or ';' between names, as LocalFillTask.Names and StreamSubtitlesFilter.Includes split them.
        Assert.Equal("Ana|Luis|*", engine.Evaluate("PortalitoConfig.names(' Ana; Luis ,, * ').join('|')").AsString());
        Assert.Equal("Ana, Luis, Eva", engine.Evaluate("PortalitoConfig.toggleName('Ana, Luis', 'Eva', true)").AsString());
        // Names compare in any case, the others keep their order, and none is listed twice.
        Assert.Equal("Luis", engine.Evaluate("PortalitoConfig.toggleName('Ana, Luis', 'ANA', false)").AsString());
        Assert.Equal("Luis, ana", engine.Evaluate("PortalitoConfig.toggleName('Ana, Luis', 'ana', true)").AsString());
        // "Everyone" is the name '*': on or off, the people picked one by one stay in the list.
        Assert.Equal("Ana, Luis, *", engine.Evaluate("PortalitoConfig.toggleName('Ana; Luis', '*', true)").AsString());
        Assert.Equal("Ana, Luis", engine.Evaluate("PortalitoConfig.toggleName('Ana, *, Luis', '*', false)").AsString());
        Assert.Equal(string.Empty, engine.Evaluate("PortalitoConfig.toggleName('Ana', 'Ana', false)").AsString());
        // Channel settings are read by ';' only.
        Assert.Equal("Caracol; RCN; ESPN 2", engine.Evaluate("PortalitoConfig.toggleName('Caracol; RCN', 'ESPN 2', true, '; ', PortalitoConfig.channelNames)").AsString());
        // A ',' is part of a channel's name there, and names compare without accents.
        Assert.Equal("Fox, Sports|RCN", engine.Evaluate("PortalitoConfig.channelNames('Fox, Sports;\\nRCN').join('|')").AsString());
        Assert.Equal("Fox, Sports", engine.Evaluate("PortalitoConfig.toggleName('Fox, Sports; Telepacifico', 'Telepacífico', false, '; ', PortalitoConfig.channelNames)").AsString());
    }

    [Fact]
    public void The_search_wants_every_word_in_any_case_and_without_accents()
    {
        var engine = Pure();

        Assert.True(engine.Evaluate("PortalitoConfig.matches('Películas de anime: up to 150 titles', 'ANIME peliculas')").AsBoolean());
        Assert.False(engine.Evaluate("PortalitoConfig.matches('Películas de anime', 'anime series')").AsBoolean());
        Assert.True(engine.Evaluate("PortalitoConfig.matches('Direct playback DirectHlsUsers', 'directhls')").AsBoolean());
    }

    /// <summary>The values of <paramref name="attribute"/> on the page's markup.</summary>
    private static string[] Tagged(string attribute)
        => Regex.Matches(Html.Value, $@"<\w+[^>]*\s{attribute}=""(\w+)""").Select(m => m.Groups[1].Value).ToArray();

    [Fact]
    public void A_setting_that_waits_on_another_names_a_switch_or_a_key_on_the_page()
    {
        var registry = Registry().ToDictionary(f => f.Id, f => f.Type);

        Assert.NotEmpty(Tagged("data-needs"));
        Assert.All(Tagged("data-needs"), id => Assert.Equal("bool", registry.GetValueOrDefault(id)));
        Assert.NotEmpty(Tagged("data-needs-key"));
        Assert.All(Tagged("data-needs-key"), id => Assert.Equal("text", registry.GetValueOrDefault(id)));
        // The script marks the cards of the libraries TMDB builds with the same key.
        Assert.Contains("desc.setAttribute('data-needs-key', 'TmdbApiKey')", Html.Value);
    }

    [Fact]
    public void Pickers_are_on_text_settings_and_offer_everyone_only_where_the_server_reads_it()
    {
        var registry = Registry().ToDictionary(f => f.Id, f => f.Type);
        var pickers = Regex.Matches(Html.Value, @"<input\s+id=""(\w+)""\s+type=""text""[^>]*\sdata-pick=""(\w+)""([^>]*)>")
            .Select(m => (Id: m.Groups[1].Value, Kind: m.Groups[2].Value, Everyone: m.Groups[3].Value.Contains("data-everyone", StringComparison.Ordinal)))
            .ToArray();

        Assert.Equal(Tagged("data-pick").Length, pickers.Length); // each one is a text input, id and type first
        Assert.All(pickers, p => Assert.Equal("text", registry.GetValueOrDefault(p.Id)));
        Assert.Equal(
            new[] { nameof(PluginConfiguration.DirectHlsUsers), nameof(PluginConfiguration.DirectLiveUsers), nameof(PluginConfiguration.KeyframeHlsUsers), nameof(PluginConfiguration.LiveFirstUsers), nameof(PluginConfiguration.RestartAllowedUsers), nameof(PluginConfiguration.StreamSubtitlesUsers) },
            pickers.Where(p => p.Kind == "users").Select(p => p.Id).Order());
        // The channel settings, read by ';' only (RecentLibraries.ParseIptvEventChannels), which the picker writes.
        Assert.Equal(
            new[] { nameof(PluginConfiguration.IptvEventChannels), nameof(PluginConfiguration.LiveThumbChannels) },
            pickers.Where(p => p.Kind == "channels").Select(p => p.Id).Order());
        // AdminOnlyLibraries was read by ';' only before 1.3.22: the libraries picker writes ';' too.
        Assert.Contains("var pickSeparators = { channels: '; ', libraries: '; ' };", Html.Value);
        Assert.Equal(
            new[] { nameof(PluginConfiguration.AdminOnlyLibraries), nameof(PluginConfiguration.LocalDuplicateLibraries), nameof(PluginConfiguration.LocalFillLibraries) },
            pickers.Where(p => p.Kind == "libraries").Select(p => p.Id).Order());
        // "*" means everyone to StreamSubtitlesFilter.Includes, which reads these three; the live-first list is plain names.
        Assert.Equal(
            new[] { nameof(PluginConfiguration.DirectHlsUsers), nameof(PluginConfiguration.DirectLiveUsers), nameof(PluginConfiguration.KeyframeHlsUsers), nameof(PluginConfiguration.StreamSubtitlesUsers) },
            pickers.Where(p => p.Everyone).Select(p => p.Id).Order());
    }

    [Fact]
    public void Every_visible_setting_is_a_row_the_search_can_find()
    {
        // The search and the card layout go by the ptl-setting class on a control's container (inputContainer,
        // checkboxContainer, selectContainer). The hidden inputs and the catalog pickers are placed by the script.
        var hidden = Controls().Where(c => c.Value == "hidden").Select(c => c.Key).ToHashSet();
        var scripted = ScriptedSelects().ToHashSet();
        foreach (var (id, _) in Registry().Where(f => !hidden.Contains(f.Id) && !scripted.Contains(f.Id)))
        {
            var at = Regex.Match(Html.Value, $@"<(input|select|textarea)\s+id=""{id}""").Index;
            var container = Regex.Match(Html.Value[..at], @"<div class=""([^""]*Container[^""]*)""", RegexOptions.RightToLeft);
            Assert.True(container.Success && container.Groups[1].Value.Split(' ').Contains("ptl-setting"), $"{id} is not inside a ptl-setting container");
        }
    }

    [Fact]
    public void Playback_source_options_are_the_modes()
    {
        var select = Regex.Match(Html.Value, @"<select id=""PlaybackSource"".*?</select>", RegexOptions.Singleline).Value;
        var options = Regex.Matches(select, @"<option value=""(\w+)""").Select(m => m.Groups[1].Value);

        Assert.Equal(Enum.GetNames<PlaybackSourceMode>().Order(), options.Order());
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, ".env.example")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException(".env.example not found above " + AppContext.BaseDirectory);
    }
}
