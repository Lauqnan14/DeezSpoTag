using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Browser regression for the Settings "Jump to section" control. The menu is
/// built from the real section markup (so it can never drift from the page),
/// and a selection must reuse the accordion: open the section, settle any
/// running animation, scroll the heading into view and focus it - without
/// touching any setting value.
/// </summary>
public sealed class SettingsJumpNavigationBrowserTest
{
    private static string View => File.ReadAllText(Path.Join(
        TestSourcePaths.RepositoryRoot, "DeezSpoTag.Web", "Views", "Settings", "Index.cshtml"));

    private static string SettingsCss => File.ReadAllText(Path.Join(
        TestSourcePaths.RepositoryRoot, "DeezSpoTag.Web", "wwwroot", "css", "settings.css"));

    private static string DropdownCss => File.ReadAllText(Path.Join(
        TestSourcePaths.RepositoryRoot, "DeezSpoTag.Web", "wwwroot", "css", "dropdown-select.css"));

    private static List<string> HeaderHtml(string view) => Regex
        .Matches(view, "<h2 class=\"settings-header\">.*?</h2>", RegexOptions.Singleline)
        .Select(match => match.Value)
        .ToList();

    private static List<(string? Id, string Title)> Sections(string view)
    {
        var headers = HeaderHtml(view)
            .Select(html => Normalize(html))
            .ToList();
        var starts = Regex
            .Matches(view, "^        <div class=\"settings-section[^>]*>", RegexOptions.Multiline)
            .Select(match =>
            {
                var id = Regex.Match(match.Value, "id=\"([^\"]+)\"");
                return id.Success ? id.Groups[1].Value : null;
            })
            .ToList();

        Assert.Equal(headers.Count, starts.Count);
        return starts.Zip(headers, (id, title) => (id, title)).ToList();
    }

    private static string Normalize(string html)
    {
        html = Regex.Replace(html, "<span class=\"material-icons\"[^>]*>.*?</span>", string.Empty, RegexOptions.Singleline);
        html = Regex.Replace(html, "<[^>]+>", string.Empty);
        return string.Join(' ', html.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string JumpControl(string view)
    {
        var start = view.IndexOf("<div class=\"settings-jump\">", StringComparison.Ordinal);
        Assert.True(start >= 0, "The Jump to section control is missing from the Settings page.");
        var end = view.IndexOf("<div class=\"settings-section\"", start, StringComparison.Ordinal);
        Assert.True(end > start, "The Jump to section control has no following section boundary.");
        return view[start..end];
    }

    private static string Function(string view, string startMarker, string endMarker)
    {
        var start = view.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing script marker: {startMarker}");
        var end = view.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"Missing end marker '{endMarker}' after '{startMarker}'");
        return view[start..end];
    }

    private static string JumpScripts(string view)
    {
        return string.Join('\n',
            Function(view, "function setupAccordionToggle() {", "\nfunction setupTemplateVariableHelpers"),
            Function(view, "function setupSettingsJumpNavigation() {", "\nasync function jumpToSettingsSection"),
            Function(view, "async function jumpToSettingsSection(", "\nfunction waitForAccordionSettle"),
            Function(view, "function waitForAccordionSettle(", "\nfunction getFixedTopInset"),
            Function(view, "function getFixedTopInset(", "\nfunction "),
            Function(view, "function initDownloadSourceDropdowns() {", "\nfunction updateQualityDropdownVisibility"));
    }

    private static string ActionBar(string view)
    {
        var start = view.IndexOf("<div class=\"btn-group settings-actions\">", StringComparison.Ordinal);
        Assert.True(start >= 0, "The floating settings actions are missing.");
        var end = view.IndexOf("</div>", start, StringComparison.Ordinal);
        Assert.True(end > start, "The floating settings actions are not closed.");
        return view[start..(end + "</div>".Length)];
    }

    private static async Task<IPage> CreateFixturePageAsync(
        IBrowser browser, bool reducedMotion = false, int width = 1200, int height = 800)
    {
        var view = View;
        var headers = HeaderHtml(view);
        var sections = Sections(view);
        var fixtureSections = sections.Select((section, index) => $"""
            <div class="settings-section"{(section.Id is null ? string.Empty : $" id=\"{section.Id}\"")}>
              {headers[index]}
              <div class="settings-content">
                <input type="text" id="fixture-input-{index}" value="value-{index}">
                <div style="height:600px">panel {index}</div>
                {(index == 0 ? """
                    <div class="settings-section settings-section--toggle-style">
                      <h2 class="settings-header"><button type="button" class="settings-header-button">Nested Subsection</button></h2>
                      <div class="settings-content"><p>nested</p></div>
                    </div>
                    """ : string.Empty)}
              </div>
            </div>
            """);

        var page = await browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = width, Height = height },
            ReducedMotion = reducedMotion ? ReducedMotion.Reduce : ReducedMotion.NoPreference
        });
        await page.SetContentAsync(
            "<div class=\"settings-page\"><div class=\"settings-width\">"
            + JumpControl(view)
            + string.Concat(fixtureSections)
            + "</div>"
            + ActionBar(view)
            + "</div>");
        await page.AddStyleTagAsync(new PageAddStyleTagOptions { Content = SettingsCss });
        await page.AddStyleTagAsync(new PageAddStyleTagOptions { Content = DropdownCss });
        await page.AddStyleTagAsync(new PageAddStyleTagOptions
        {
            Content = """
                * { box-sizing: border-box; }
                body { margin: 0; }
                :root {
                  --bg-primary:#000; --bg-secondary:#111; --bg-tertiary:#222; --bg-quaternary:#333;
                  --primary-color:#4da3ff; --secondary-color:#999; --text-primary:#fff;
                  --text-secondary:#ccc; --text-muted:#999; --border-primary:#444; --border-secondary:#555;
                  --warning-color:#ffca28; --success-color:#00e676; --error-color:#ef5350;
                }
                """
        });
        await page.EvaluateAsync("(() => {" + JumpScripts(view) + """
            updateQualityDropdownVisibility = () => {};
            syncAtmosSourceControls = () => {};
            setupAccordionToggle();
            setupSettingsJumpNavigation();
            initDownloadSourceDropdowns();
            window.__scrolls = [];
            const realScroll = window.scrollTo.bind(window);
            window.scrollTo = (options) => {
                window.__scrolls.push(options);
                if (typeof options === 'object') realScroll({ ...options, behavior: 'instant' });
                else realScroll(options);
            };
            })()
            """);
        return page;
    }

    private static async Task<Tuple<IPlaywright, IBrowser>> LaunchAsync()
    {
        var playwright = await Playwright.CreateAsync();
        var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        return Tuple.Create(playwright, browser);
    }

    [Fact]
    public async Task MenuListsEveryTopLevelSectionOnceInPageOrder()
    {
        var (playwright, browser) = await LaunchAsync();
        using var _playwright = playwright;
        await using var _browser = browser;
        await using var page = await CreateFixturePageAsync(browser);

        var expected = Sections(View).Select(section => section.Title).ToList();

        var result = await page.EvaluateAsync<string[]>("""
            () => [...document.querySelectorAll('#settingsJumpMenu .dropdown-option')].map(option => {
                const section = document.getElementById(option.dataset.sectionTarget);
                return `${option.textContent.trim()}|${option.dataset.sectionTarget}|${section ? section.querySelector(':scope > .settings-header .settings-header-button').textContent.trim() : 'MISSING'}`;
            })
            """);
        Assert.Equal(expected.Count, result.Length);
        var labels = result.Select(entry => entry.Split('|')[0]).ToList();
        Assert.Equal(expected, labels);
        Assert.DoesNotContain("Nested Subsection", labels);

        var targets = result.Select(entry => entry.Split('|')[1]).ToList();
        Assert.Equal(targets.Count, targets.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task SelectingAClosedSectionOpensAndFocusesIt()
    {
        var (playwright, browser) = await LaunchAsync();
        using var _playwright = playwright;
        await using var _browser = browser;
        await using var page = await CreateFixturePageAsync(browser);

        await page.ClickAsync("#settingsJumpTrigger");
        await page.Locator("#settingsJumpMenu .dropdown-option").Nth(2).ClickAsync();
        await page.WaitForFunctionAsync("""
            () => {
                const section = document.querySelectorAll('.settings-width > .settings-section')[2];
                return section.querySelector(':scope > .settings-content').classList.contains('active')
                    && !document.querySelector('.settings-content--animating')
                    && document.activeElement === section.querySelector(':scope > .settings-header');
            }
            """);

        var state = await page.EvaluateAsync<string[]>("""
            () => {
                const sections = [...document.querySelectorAll('.settings-width > .settings-section')];
                const header = sections[2].querySelector(':scope > .settings-header');
                return [
                    String(sections[2].querySelector(':scope > .settings-content').classList.contains('active')),
                    String(sections[0].querySelector(':scope > .settings-content').classList.contains('active')),
                    sections[2].querySelector('.settings-header-button').getAttribute('aria-expanded'),
                    String(document.activeElement === header),
                    String(Math.abs(header.getBoundingClientRect().top
                        - (document.querySelector('.settings-jump').getBoundingClientRect().bottom + 12)) <= 2)
                ];
            }
            """);
        Assert.Equal(new[] { "true", "false", "true", "true", "true" }, state);
    }

    [Fact]
    public async Task SelectingAnOpenSectionKeepsItOpenAndWorksRepeatedly()
    {
        var (playwright, browser) = await LaunchAsync();
        using var _playwright = playwright;
        await using var _browser = browser;
        await using var page = await CreateFixturePageAsync(browser);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            await page.ClickAsync("#settingsJumpTrigger");
            await page.Locator("#settingsJumpMenu .dropdown-option").Nth(0).ClickAsync();
            await page.WaitForFunctionAsync(
                "() => document.activeElement === document.querySelector('.settings-width > .settings-section .settings-header')");

            var stillOpen = await page.EvaluateAsync<bool>(
                "() => document.querySelector('.settings-width > .settings-section .settings-content').classList.contains('active')");
            Assert.True(stillOpen, "Jumping to an already-open section must not close it.");
        }
    }

    [Fact]
    public async Task RapidSelectionsSettleOnTheFinalChoice()
    {
        var (playwright, browser) = await LaunchAsync();
        using var _playwright = playwright;
        await using var _browser = browser;
        await using var page = await CreateFixturePageAsync(browser);

        // Both selections happen synchronously, while the first accordion
        // animation is still running.
        await page.EvaluateAsync("""
            () => {
                const options = [...document.querySelectorAll('#settingsJumpMenu .dropdown-option')];
                options[2].click();
                options[4].click();
            }
            """);
        await page.WaitForFunctionAsync("""
            () => {
                const sections = [...document.querySelectorAll('.settings-width > .settings-section')];
                return sections[4].querySelector(':scope > .settings-content').classList.contains('active')
                    && !document.querySelector('.settings-content--animating')
                    && document.activeElement === sections[4].querySelector(':scope > .settings-header');
            }
            """);

        var active = await page.EvaluateAsync<int[]>(
            "() => [...document.querySelectorAll('.settings-width > .settings-section')].map((s, i) => s.querySelector(':scope > .settings-content').classList.contains('active') ? i : -1).filter(i => i >= 0)");
        Assert.Equal(new[] { 4 }, active);
    }

    [Fact]
    public async Task KeyboardAndNarrowScreenKeepTheJumpUsable()
    {
        var (playwright, browser) = await LaunchAsync();
        using var _playwright = playwright;
        await using var _browser = browser;
        await using var page = await CreateFixturePageAsync(browser, width: 380, height: 800);

        var layout = await page.EvaluateAsync<bool>("""
            () => {
                const jump = document.querySelector('.settings-jump');
                const rect = jump.getBoundingClientRect();
                return rect.width > 0 && rect.width <= 380 && rect.height > 0;
            }
            """);
        Assert.True(layout, "The jump control must stay visible and fit a narrow screen.");

        await page.FocusAsync("#settingsJumpTrigger");
        await page.Keyboard.PressAsync("ArrowDown");
        Assert.Equal("true", await page.EvaluateAsync<string>(
            "() => document.getElementById('settingsJumpTrigger').getAttribute('aria-expanded')"));
        Assert.Equal("true", await page.EvaluateAsync<string>(
            "() => String(document.activeElement === document.querySelector('#settingsJumpMenu .dropdown-option'))"));

        await page.Keyboard.PressAsync("ArrowDown");
        await page.Keyboard.PressAsync("Enter");
        await page.WaitForFunctionAsync("""
            () => {
                const sections = [...document.querySelectorAll('.settings-width > .settings-section')];
                return sections[1].querySelector(':scope > .settings-content').classList.contains('active')
                    && document.activeElement === sections[1].querySelector(':scope > .settings-header');
            }
            """);
        Assert.Equal("false", await page.EvaluateAsync<string>(
            "() => document.getElementById('settingsJumpTrigger').getAttribute('aria-expanded')"));
    }

    [Fact]
    public async Task ReturningToAClosingSectionReopensIt()
    {
        var (playwright, browser) = await LaunchAsync();
        using var _playwright = playwright;
        await using var _browser = browser;
        await using var page = await CreateFixturePageAsync(browser);

        // Download Settings (index 0) is open. Select section 2, then select
        // Download Settings again while it is still animating closed.
        await page.EvaluateAsync("""
            () => {
                const options = [...document.querySelectorAll('#settingsJumpMenu .dropdown-option')];
                options[2].click();
                options[0].click();
            }
            """);
        await page.WaitForFunctionAsync("""
            () => {
                const sections = [...document.querySelectorAll('.settings-width > .settings-section')];
                return sections[0].querySelector(':scope > .settings-content').classList.contains('active')
                    && !document.querySelector('.settings-content--animating')
                    && document.activeElement === sections[0].querySelector(':scope > .settings-header');
            }
            """);

        var active = await page.EvaluateAsync<int[]>(
            "() => [...document.querySelectorAll('.settings-width > .settings-section')].map((s, i) => s.querySelector(':scope > .settings-content').classList.contains('active') ? i : -1).filter(i => i >= 0)");
        Assert.Equal(new[] { 0 }, active);
    }

    [Fact]
    public async Task JumpControlStaysVisibleAndClearOfSaveControlsWhileScrolling()
    {
        var (playwright, browser) = await LaunchAsync();
        using var _playwright = playwright;
        await using var _browser = browser;
        await using var page = await CreateFixturePageAsync(browser);

        await page.EvaluateAsync("() => window.scrollTo({ top: document.body.scrollHeight, behavior: 'instant' })");
        await page.WaitForFunctionAsync("() => window.scrollY > 100");

        var state = await page.EvaluateAsync<string[]>("""
            () => {
                const jumpElement = document.querySelector('.settings-jump');
                const jump = jumpElement.getBoundingClientRect();
                const save = document.querySelector('.settings-actions').getBoundingClientRect();
                const overlaps = !(jump.right <= save.left || jump.left >= save.right
                    || jump.bottom <= save.top || jump.top >= save.bottom);
                return [
                    getComputedStyle(jumpElement).position,
                    String(jump.top >= 0 && jump.bottom <= innerHeight),
                    String(!overlaps)
                ];
            }
            """);
        Assert.Equal(new[] { "sticky", "true", "true" }, state);
    }

    [Fact]
    public async Task MenuStaysWithinTheViewportOnDesktopAndNarrowScreens()
    {
        var (playwright, browser) = await LaunchAsync();
        using var _playwright = playwright;
        await using var _browser = browser;

        foreach (var width in new[] { 1200, 380 })
        {
            await using var page = await CreateFixturePageAsync(browser, width: width, height: 800);
            await page.ClickAsync("#settingsJumpTrigger");
            var layout = await page.EvaluateAsync<string[]>("""
                () => {
                    const menuElement = document.getElementById('settingsJumpMenu');
                    const menu = menuElement.getBoundingClientRect();
                    return [
                        String(menu.width > 0 && menu.height > 0),
                        String(menu.top >= 0 && menu.left >= 0
                            && menu.right <= innerWidth + 0.5 && menu.bottom <= innerHeight + 0.5),
                        getComputedStyle(menuElement).overflowY
                    ];
                }
                """);
            Assert.Equal(new[] { "true", "true", "auto" }, layout);
        }
    }

    [Fact]
    public async Task MenuFlipsUpWhenThereIsNoRoomBelow()
    {
        var (playwright, browser) = await LaunchAsync();
        using var _playwright = playwright;
        await using var _browser = browser;
        await using var page = await CreateFixturePageAsync(browser, width: 1200, height: 800);

        // Park the control near the bottom edge of the viewport.
        await page.EvaluateAsync(
            "() => { const jump = document.querySelector('.settings-jump'); jump.style.position = 'absolute'; jump.style.top = '700px'; }");
        await page.ClickAsync("#settingsJumpTrigger");

        var state = await page.EvaluateAsync<string[]>("""
            () => {
                const trigger = document.getElementById('settingsJumpTrigger').getBoundingClientRect();
                const menuElement = document.getElementById('settingsJumpMenu');
                const menu = menuElement.getBoundingClientRect();
                return [
                    String(menuElement.classList.contains('dropdown-menu--up')),
                    String(menu.bottom <= trigger.top && menu.top >= 0),
                    String(menu.right <= innerWidth + 0.5)
                ];
            }
            """);
        Assert.Equal(new[] { "true", "true", "true" }, state);
    }

    [Fact]
    public async Task SelectingASectionLeavesItsHeadingVisibleBelowTheJumpControl()
    {
        var (playwright, browser) = await LaunchAsync();
        using var _playwright = playwright;
        await using var _browser = browser;
        await using var page = await CreateFixturePageAsync(browser);

        await page.ClickAsync("#settingsJumpTrigger");
        await page.Locator("#settingsJumpMenu .dropdown-option").Nth(4).ClickAsync();
        await page.WaitForFunctionAsync("""
            () => {
                const sections = [...document.querySelectorAll('.settings-width > .settings-section')];
                return sections[4].querySelector(':scope > .settings-content').classList.contains('active')
                    && document.activeElement === sections[4].querySelector(':scope > .settings-header');
            }
            """);

        var visible = await page.EvaluateAsync<bool>("""
            () => {
                const header = document.querySelectorAll('.settings-width > .settings-section')[4]
                    .querySelector(':scope > .settings-header').getBoundingClientRect();
                const jump = document.querySelector('.settings-jump').getBoundingClientRect();
                return header.top >= jump.bottom - 1 && header.top >= 0 && header.bottom <= innerHeight;
            }
            """);
        Assert.True(visible, "The selected heading must land below the sticky jump control, inside the viewport.");
    }

    [Fact]
    public async Task ReducedMotionJumpsImmediatelyAndPreservesUnsavedValues()
    {
        var (playwright, browser) = await LaunchAsync();
        using var _playwright = playwright;
        await using var _browser = browser;
        await using var page = await CreateFixturePageAsync(browser, reducedMotion: true);

        await page.EvaluateAsync(
            "() => { document.getElementById('fixture-input-3').value = 'unsaved edits'; }");

        await page.EvaluateAsync("() => document.querySelectorAll('#settingsJumpMenu .dropdown-option')[3].click()");

        var state = await page.EvaluateAsync<string[]>("""
            () => {
                const sections = [...document.querySelectorAll('.settings-width > .settings-section')];
                return [
                    String(sections[3].querySelector(':scope > .settings-content').classList.contains('active')),
                    String(document.querySelector('.settings-content--animating') !== null),
                    document.getElementById('fixture-input-3').value
                ];
            }
            """);
        Assert.Equal(new[] { "true", "false", "unsaved edits" }, state);

        await page.WaitForFunctionAsync(
            "() => document.activeElement === document.querySelectorAll('.settings-width > .settings-section')[3].querySelector(':scope > .settings-header')");
        var behavior = await page.EvaluateAsync<string>("() => window.__scrolls.at(-1)?.behavior");
        Assert.Equal("auto", behavior);
    }
}
