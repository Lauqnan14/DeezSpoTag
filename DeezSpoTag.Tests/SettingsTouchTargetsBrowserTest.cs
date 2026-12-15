using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Browser regression for Settings touch targets on phone-width viewports.
/// Two defects made the toggles nearly untappable at ≤768px: the global
/// mobile checkbox sizing in site.css shrank the invisible input inside
/// pill switches to a 22px corner (the rest of the track hit a dead span),
/// and the Watchlist switch row also carried the Plex checkbox group, so
/// at phone widths the pill was squeezed out of its own card. Plain
/// checkbox cards had the same flavour of dead zone: only the small box
/// and the label text responded, and the Discovery Spotlight labels were
/// not linked to their inputs at all. The fixture extracts the Watchlist
/// section and representative checkbox rows from the real view and loads
/// the real stylesheets, then taps at actual coordinates.
/// </summary>
public sealed class SettingsTouchTargetsBrowserTest
{
    private static string View => File.ReadAllText(Path.Join(
        TestSourcePaths.RepositoryRoot,
        "DeezSpoTag.Web",
        "Views",
        "Settings",
        "Index.cshtml"));

    private static string Css(string name) => File.ReadAllText(Path.Join(
        TestSourcePaths.RepositoryRoot,
        "DeezSpoTag.Web",
        "wwwroot",
        "css",
        name));

    private static string InlineCss(string view)
    {
        var styleStart = view.IndexOf("<style>", StringComparison.Ordinal);
        var styleEnd = view.IndexOf("</style>", styleStart, StringComparison.Ordinal);
        Assert.True(styleStart >= 0 && styleEnd > styleStart, "Settings inline style block is missing.");
        // The view is Razor: @@media reaches the browser as @media.
        return view.Substring(styleStart + "<style>".Length, styleEnd - styleStart - "<style>".Length)
            .Replace("@@", "@", StringComparison.Ordinal);
    }

    private static string WatchlistSection(string view)
    {
        var header = view.IndexOf("Watchlist Settings", StringComparison.Ordinal);
        Assert.True(header > 0, "Watchlist Settings section is missing.");
        var start = view.LastIndexOf("<div class=\"settings-section settings-section--toggle-style\">", header, StringComparison.Ordinal);
        var end = view.IndexOf("<div class=\"settings-section\" id=\"video-settings\">", header, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "Watchlist section boundaries are missing.");
        return view.Substring(start, end - start).Trim();
    }

    private static string LineContaining(string view, string marker)
    {
        foreach (var line in view.Split('\n'))
        {
            if (line.Contains(marker, StringComparison.Ordinal))
            {
                return line.Trim();
            }
        }

        throw new InvalidOperationException($"No view line contains '{marker}'.");
    }

    private static string ShazamCard(string view)
    {
        var lines = view.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Contains("id=\"shazamEnabled\"", StringComparison.Ordinal))
            {
                return lines[i].Trim() + "\n" + lines[i + 1].Trim();
            }
        }

        throw new InvalidOperationException("Shazam checkbox card is missing.");
    }

    private static async Task<IPage> CreateFixturePageAsync(IBrowser browser)
    {
        var view = View;
        var page = await browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = 390, Height = 844 }
        });
        await page.SetContentAsync($"""
            <main style="padding:60px 16px 16px">
              <div class="settings-page">
                <div class="settings-width">
                  {WatchlistSection(view)}
                  <div class="settings-section">
                    <div class="settings-header">Discovery</div>
                    <div class="settings-content">
                      <div class="checkbox-group">{LineContaining(view, "data-category=\"watchlist\"")}</div>
                    </div>
                  </div>
                  <div class="settings-section">
                    <div class="settings-header">Shazam</div>
                    <div class="settings-content">
                      <div class="checkbox-group">{ShazamCard(view)}</div>
                    </div>
                  </div>
                </div>
              </div>
            </main>
            """);
        await page.AddStyleTagAsync(new PageAddStyleTagOptions { Content = Css("site.css") });
        await page.AddStyleTagAsync(new PageAddStyleTagOptions { Content = Css("settings.css") });
        await page.AddStyleTagAsync(new PageAddStyleTagOptions { Content = InlineCss(view) });
        await page.AddStyleTagAsync(new PageAddStyleTagOptions
        {
            Content = """
                * { box-sizing: border-box; }
                body { margin: 0; }
                :root {
                  --bg-primary:#000; --bg-secondary:#111; --bg-tertiary:#222; --bg-quaternary:#333;
                  --primary-color:#4da3ff; --secondary-color:#999; --text-primary:#fff;
                  --text-secondary:#ccc; --text-muted:#999; --border-primary:#444; --border-secondary:#555;
                }
                """
        });
        await page.EvaluateAsync("""
            () => document.querySelectorAll('.settings-content')
                .forEach(content => content.classList.add('active'));
            """);
        return page;
    }

    private static async Task<(IPlaywright Playwright, IBrowser Browser, IPage Page)> LaunchFixtureAsync()
    {
        var playwright = await Playwright.CreateAsync();
        var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        var page = await CreateFixturePageAsync(browser);
        return (playwright, browser, page);
    }

    private static async Task<LocatorBoundingBoxResult> CenterOnAsync(IPage page, string selector)
    {
        var locator = page.Locator(selector).First;
        await locator.ScrollIntoViewIfNeededAsync();
        return await locator.BoundingBoxAsync()
            ?? throw new InvalidOperationException($"'{selector}' has no bounding box.");
    }

    [Fact]
    public async Task PhoneWidthTapsToggleWatchlistSwitchAcrossThePill()
    {
        var (playwright, browser, page) = await LaunchFixtureAsync();
        using var _playwright = playwright;
        await using var _browser = browser;
        await using var _page = page;

        var state = await page.EvaluateAsync<SwitchState>("""
            () => {
                const input = document.getElementById('watchEnabled');
                input.scrollIntoView({ block: 'center' });
                const pill = input.closest('.switch').getBoundingClientRect();
                const inputRect = input.getBoundingClientRect();
                const row = input.closest('.switch-row').getBoundingClientRect();
                const label = document.querySelector('label[for="watchEnabled"]').getBoundingClientRect();
                return {
                    inputWidth: inputRect.width,
                    inputHeight: inputRect.height,
                    pillWidth: pill.width,
                    pillHeight: pill.height,
                    pillRight: pill.right,
                    rowRight: row.right,
                    labelHeight: label.height,
                    centerX: pill.x + pill.width / 2,
                    centerY: pill.y + pill.height / 2,
                    rightX: pill.right - 8,
                    labelCenterX: label.x + label.width / 2,
                    labelCenterY: label.y + label.height / 2
                };
            }
            """);

        // The invisible input must cover the whole pill, not a 22px corner,
        // and the pill must sit inside its card at phone width.
        Assert.True(state.InputWidth >= state.PillWidth - 1,
            $"Watchlist input is {state.InputWidth:0.#}px wide against a {state.PillWidth:0.#}px pill; most of the track is dead.");
        Assert.True(state.InputHeight >= state.PillHeight - 1,
            $"Watchlist input is {state.InputHeight:0.#}px high against a {state.PillHeight:0.#}px pill.");
        Assert.True(state.PillRight <= state.RowRight + 1,
            $"Watchlist pill ends at {state.PillRight:0.#}px, outside its card ending at {state.RowRight:0.#}px.");
        Assert.True(state.LabelHeight >= 44,
            $"Watchlist label tap target is only {state.LabelHeight:0.#}px high.");

        var watchlist = page.Locator("#watchEnabled");
        Assert.False(await watchlist.IsCheckedAsync());
        await page.Mouse.ClickAsync((float)state.CenterX, (float)state.CenterY);
        Assert.True(await watchlist.IsCheckedAsync(), "Tapping the centre of the Watchlist pill did not toggle it.");
        await page.Mouse.ClickAsync((float)state.RightX, (float)state.CenterY);
        Assert.False(await watchlist.IsCheckedAsync(), "Tapping the right end of the Watchlist pill did not toggle it back.");
        await page.Mouse.ClickAsync((float)state.LabelCenterX, (float)state.LabelCenterY);
        Assert.True(await watchlist.IsCheckedAsync(), "Tapping the Enable Watchlist label did not toggle it.");
    }

    [Fact]
    public async Task PhoneWidthTapsToggleCheckboxCardsAndTheirLabels()
    {
        var (playwright, browser, page) = await LaunchFixtureAsync();
        using var _playwright = playwright;
        await using var _browser = browser;
        await using var _page = page;

        // A plain linked checkbox card: a tap in the card's top-right,
        // past and above the label text, must toggle (the label stretches
        // to fill the card instead of hugging its text).
        var card = await CenterOnAsync(page, "#shazamEnabled");
        var shazam = page.Locator("#shazamEnabled");
        Assert.False(await shazam.IsCheckedAsync());
        await page.Mouse.ClickAsync(card.X + card.Width - 16, card.Y + 12);
        Assert.True(await shazam.IsCheckedAsync(), "Tapping the far side of a checkbox card did not toggle it.");

        // The Discovery Spotlight rows: tapping the far end of the row's
        // text must toggle its checkbox (the label wraps the input). The
        // point is well clear of the small checkbox itself.
        var discoveryInput = page.Locator(".discovery-spotlight-category[data-category=\"watchlist\"]");
        var discoveryRow = await page.EvaluateAsync<LocatorBoundingBoxResult>("""
            () => {
                const input = document.querySelector('.discovery-spotlight-category[data-category="watchlist"]');
                input.scrollIntoView({ block: 'center' });
                const rect = input.closest('label').getBoundingClientRect();
                return { x: rect.x, y: rect.y, width: rect.width, height: rect.height };
            }
            """);
        Assert.False(await discoveryInput.IsCheckedAsync());
        await page.Mouse.ClickAsync(discoveryRow.X + discoveryRow.Width - 16, discoveryRow.Y + discoveryRow.Height / 2);
        Assert.True(await discoveryInput.IsCheckedAsync(), "Tapping a Discovery Spotlight label did not toggle its checkbox.");
    }

    [Fact]
    public void EngineOrderRowsKeepLabelsLinkedToTheirCheckboxes()
    {
        var view = View;

        // JS-generated rows cannot run in the fixture above, so guard the
        // template structure directly: quality labels wrap their inputs and
        // the engine title is a label for the master checkbox.
        Assert.DoesNotContain("<label>${escapeHtml(quality.label)}</label>", view, StringComparison.Ordinal);
        Assert.Contains(
            "<label class=\"checkbox-item\"><input type=\"checkbox\" class=\"engine-quality-enabled\"",
            view,
            StringComparison.Ordinal);
        Assert.Contains(
            "<label class=\"engine-order-title\" for=\"engine-order-enabled-${escapeHtml(engine.engine)}\">",
            view,
            StringComparison.Ordinal);
    }

    private sealed class SwitchState
    {
        public double InputWidth { get; set; }
        public double InputHeight { get; set; }
        public double PillWidth { get; set; }
        public double PillHeight { get; set; }
        public double PillRight { get; set; }
        public double RowRight { get; set; }
        public double LabelHeight { get; set; }
        public double CenterX { get; set; }
        public double CenterY { get; set; }
        public double RightX { get; set; }
        public double LabelCenterX { get; set; }
        public double LabelCenterY { get; set; }
    }
}
