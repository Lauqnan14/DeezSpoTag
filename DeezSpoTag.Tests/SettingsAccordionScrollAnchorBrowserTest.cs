using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Browser regression for the Settings accordion displacement: expanding a
/// section below the currently open one collapses that open section above
/// the clicked header, which used to carry the header (and the whole view)
/// up by the collapsed section's full height. The clicked header must stay
/// exactly where the user clicked it, with the new panel animated in below
/// it. Runs the view's actual inline styles, settings.css and the extracted
/// setupAccordionToggle script against a tall fixture taller than the
/// viewport on both sides so scroll compensation is never clamped at 0.
/// The fixture also reproduces Bootstrap's `:root { scroll-behavior: smooth }`
/// from the live page: smooth scroll corrections lag and overshoot per frame,
/// so the header must be sampled during the animation, not only after it.
/// </summary>
public sealed class SettingsAccordionScrollAnchorBrowserTest
{
    private static string View => File.ReadAllText(Path.Join(
        TestSourcePaths.RepositoryRoot,
        "DeezSpoTag.Web",
        "Views",
        "Settings",
        "Index.cshtml"));

    private static string AccordionScript(string view)
    {
        var start = view.IndexOf("function setupAccordionToggle() {", StringComparison.Ordinal);
        var end = view.IndexOf("\nfunction setupTemplateVariableHelpers", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "Settings accordion setup is missing.");
        return view.Substring(start, end - start);
    }

    private static async Task<IPage> CreateFixturePageAsync(IBrowser browser, bool reducedMotion)
    {
        var view = View;
        var page = await browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = 1200, Height = 800 },
            ReducedMotion = reducedMotion ? ReducedMotion.Reduce : ReducedMotion.NoPreference
        });
        await page.SetContentAsync("""
            <div class="settings-page">
              <div style="height:2000px">Above the sections</div>
              <div class="settings-width">
                <div class="settings-section" id="first-settings">
                  <h2 class="settings-header"><button type="button" class="settings-header-button">First</button></h2>
                  <div class="settings-content"><div style="height:900px">Tall first panel</div></div>
                </div>
                <div class="settings-section" id="second-settings">
                  <h2 class="settings-header"><button type="button" class="settings-header-button">Second</button></h2>
                  <div class="settings-content"><div style="height:500px">Second panel</div></div>
                </div>
                <div class="settings-section" id="third-settings">
                  <h2 class="settings-header"><button type="button" class="settings-header-button">Third</button></h2>
                  <div class="settings-content"><div style="height:300px">Third panel</div></div>
                </div>
              </div>
              <div style="height:2000px">Below the sections</div>
            </div>
            """);
        await page.AddStyleTagAsync(new PageAddStyleTagOptions
        {
            Content = File.ReadAllText(Path.Join(
                TestSourcePaths.RepositoryRoot, "DeezSpoTag.Web", "wwwroot", "css", "settings.css"))
        });
        await page.AddStyleTagAsync(new PageAddStyleTagOptions
        {
            Content = """
                * { box-sizing: border-box; }
                html { scroll-behavior: smooth; }
                body { margin: 0; }
                :root {
                  --bg-primary:#000; --bg-secondary:#111; --bg-tertiary:#222; --bg-quaternary:#333;
                  --primary-color:#4da3ff; --secondary-color:#999; --text-primary:#fff;
                  --text-secondary:#ccc; --text-muted:#999; --border-primary:#444; --border-secondary:#555;
                }
                """
        });
        await page.EvaluateAsync("(() => {" + AccordionScript(view) + "setupAccordionToggle(); })()");
        return page;
    }

    private static async Task<AnchorState> ScrollHeaderToAnchorAsync(IPage page, int sectionIndex)
    {
        return await page.EvaluateAsync<AnchorState>("""
            (index) => {
                const header = document.querySelectorAll('.settings-header')[index];
                window.scrollTo({ top: header.getBoundingClientRect().top + window.scrollY - 260, behavior: 'instant' });
                return { top: header.getBoundingClientRect().top, scrollY: window.scrollY };
            }
            """, sectionIndex);
    }

    private static async Task<SectionState[]> ReadSectionsAsync(IPage page)
    {
        return await page.EvaluateAsync<SectionState[]>("""
            () => [...document.querySelectorAll('.settings-section')].map((section, index) => {
                const content = section.querySelector('.settings-content');
                return {
                    index,
                    headerTop: section.querySelector('.settings-header').getBoundingClientRect().top,
                    contentActive: content.classList.contains('active'),
                    contentDisplay: getComputedStyle(content).display,
                    contentHeight: content.offsetHeight,
                    inlineHeight: content.style.height
                };
            })
            """);
    }

    private static async Task<(IPlaywright Playwright, IBrowser Browser, IPage Page)> LaunchFixtureAsync(bool reducedMotion)
    {
        var playwright = await Playwright.CreateAsync();
        var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        var page = await CreateFixturePageAsync(browser, reducedMotion);
        return (playwright, browser, page);
    }

    [Fact]
    public async Task ExpandingSectionBelowOpenOneKeepsClickedHeaderInPlace()
    {
        var (playwright, browser, page) = await LaunchFixtureAsync(reducedMotion: false);
        using var _playwright = playwright;
        await using var _browser = browser;
        await using var _page = page;

        // setupAccordionToggle opens the first section.
        var initial = await ReadSectionsAsync(page);
        Assert.True(initial[0].ContentActive);
        Assert.True(initial[0].ContentHeight > 900);

        var before = await ScrollHeaderToAnchorAsync(page, 1);
        var clickSample = await page.EvaluateAsync<ClickSample>("""
            (index) => new Promise(resolve => {
                const header = document.querySelectorAll('.settings-header')[index];
                const beforeTop = header.getBoundingClientRect().top;
                let maxDeviation = 0;
                const startedAt = performance.now();
                header.querySelector('.settings-header-button').click();
                const sample = () => {
                    const deviation = Math.abs(header.getBoundingClientRect().top - beforeTop);
                    maxDeviation = Math.max(maxDeviation, deviation);
                    if (performance.now() - startedAt < 700) {
                        requestAnimationFrame(sample);
                    } else {
                        resolve({
                            maxDeviation,
                            finalTop: header.getBoundingClientRect().top,
                            beforeTop
                        });
                    }
                };
                requestAnimationFrame(sample);
            })
            """, 1);
        Assert.True(clickSample.MaxDeviation <= 25,
            $"Clicked header moved {clickSample.MaxDeviation:0.#}px during the animation; it must stay pinned in place.");
        Assert.InRange(Math.Abs(clickSample.FinalTop - clickSample.BeforeTop), 0, 2);
        await page.WaitForFunctionAsync("""
            () => {
                const contents = [...document.querySelectorAll('.settings-content')];
                return contents[1].classList.contains('active')
                    && contents[1].style.height === ''
                    && !contents[0].classList.contains('active')
                    && getComputedStyle(contents[0]).display === 'none';
            }
            """);

        var after = await ReadSectionsAsync(page);
        Assert.InRange(Math.Abs(after[1].HeaderTop - before.Top), 0, 2);
        Assert.False(after[0].ContentActive);
        Assert.Equal("none", after[0].ContentDisplay);
        Assert.True(after[1].ContentActive);
        // 500px fixture body + 40px panel padding + 2px borders.
        Assert.InRange(after[1].ContentHeight, 540, 545);
        Assert.Equal("", after[1].InlineHeight);

        // Expanding the next section below the now-open second one must
        // likewise leave the clicked third header where it was clicked.
        var beforeThird = await ScrollHeaderToAnchorAsync(page, 2);
        await page.Locator(".settings-section").Nth(2).Locator(".settings-header-button").ClickAsync();
        await page.WaitForFunctionAsync("""
            () => {
                const contents = [...document.querySelectorAll('.settings-content')];
                return contents[2].classList.contains('active')
                    && contents[2].style.height === ''
                    && !contents[1].classList.contains('active')
                    && getComputedStyle(contents[1]).display === 'none';
            }
            """);

        var afterThird = await ReadSectionsAsync(page);
        Assert.InRange(Math.Abs(afterThird[2].HeaderTop - beforeThird.Top), 0, 2);
        Assert.True(afterThird[2].ContentActive);

        // Closing the open section from its own header must not move it either.
        var beforeClose = await ReadSectionsAsync(page);
        await page.Locator(".settings-section").Nth(2).Locator(".settings-header-button").ClickAsync();
        await page.WaitForFunctionAsync("""
            () => {
                const content = document.querySelectorAll('.settings-content')[2];
                return !content.classList.contains('active')
                    && content.style.height === ''
                    && getComputedStyle(content).display === 'none';
            }
            """);

        var afterClose = await ReadSectionsAsync(page);
        Assert.InRange(Math.Abs(afterClose[2].HeaderTop - beforeClose[2].HeaderTop), 0, 2);
        Assert.False(afterClose[2].ContentActive);
    }

    [Fact]
    public async Task ReducedMotionToggleIsInstantAndKeepsClickedHeaderInPlace()
    {
        var (playwright, browser, page) = await LaunchFixtureAsync(reducedMotion: true);
        using var _playwright = playwright;
        await using var _browser = browser;
        await using var _page = page;

        var before = await ScrollHeaderToAnchorAsync(page, 1);
        await page.Locator(".settings-section").Nth(1).Locator(".settings-header-button").ClickAsync();

        var after = await ReadSectionsAsync(page);
        Assert.InRange(Math.Abs(after[1].HeaderTop - before.Top), 0, 2);
        Assert.False(after[0].ContentActive);
        Assert.Equal("none", after[0].ContentDisplay);
        Assert.True(after[1].ContentActive);
        Assert.Equal("", after[1].InlineHeight);
    }

    [Fact]
    public async Task HeadersAreKeyboardOperableAndExposeExpandedState()
    {
        var (playwright, browser, page) = await LaunchFixtureAsync(reducedMotion: true);
        using var _playwright = playwright;
        await using var _browser = browser;
        await using var _page = page;

        // Every header is a heading wrapping a native button that controls its panel.
        var semanticsValid = await page.EvaluateAsync<bool>("""
            () => [...document.querySelectorAll('.settings-header')].every(header => {
                const button = header.querySelector('.settings-header-button');
                const panelId = button && button.getAttribute('aria-controls');
                const panel = panelId && document.getElementById(panelId);
                return header.tagName === 'H2'
                    && button && button.tagName === 'BUTTON'
                    && panel && panel.classList.contains('settings-content');
            })
            """);
        Assert.True(semanticsValid, "Every settings header must be a heading wrapping a disclosure button over its own panel.");

        // setupAccordionToggle opens the first section, so it starts expanded.
        var initial = await page.EvaluateAsync<string[]>(
            "() => [...document.querySelectorAll('.settings-header-button')].map(b => b.getAttribute('aria-expanded'))");
        Assert.Equal(new[] { "true", "false", "false" }, initial);

        // Enter opens the focused section and closes the previously open one.
        await page.Locator(".settings-header-button").Nth(1).FocusAsync();
        await page.Keyboard.PressAsync("Enter");
        var afterEnter = await page.EvaluateAsync<string[]>(
            "() => [...document.querySelectorAll('.settings-header-button')].map(b => b.getAttribute('aria-expanded'))");
        Assert.Equal(new[] { "false", "true", "false" }, afterEnter);

        // Space closes it again.
        await page.Locator(".settings-header-button").Nth(1).FocusAsync();
        await page.Keyboard.PressAsync("Space");
        var afterSpace = await page.EvaluateAsync<string[]>(
            "() => [...document.querySelectorAll('.settings-header-button')].map(b => b.getAttribute('aria-expanded'))");
        Assert.Equal(new[] { "false", "false", "false" }, afterSpace);
    }

    private sealed class AnchorState
    {
        public double Top { get; set; }
        public double ScrollY { get; set; }
    }

    private sealed class ClickSample
    {
        public double MaxDeviation { get; set; }
        public double FinalTop { get; set; }
        public double BeforeTop { get; set; }
    }

    private sealed class SectionState
    {
        public int Index { get; set; }
        public double HeaderTop { get; set; }
        public bool ContentActive { get; set; }
        public string ContentDisplay { get; set; } = "";
        public double ContentHeight { get; set; }
        public string InlineHeight { get; set; } = "";
    }
}
