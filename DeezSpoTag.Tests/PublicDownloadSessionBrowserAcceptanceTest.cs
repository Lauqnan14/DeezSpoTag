using System;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Opt-in isolated browser acceptance for the public-download status panel. Set
/// DEEZSPOTAG_BROWSER_ACCEPTANCE_URL to a running local app base URL (for example
/// http://localhost:8668) to execute; otherwise this test records no browser claim.
/// </summary>
public sealed class PublicDownloadSessionBrowserAcceptanceTest
{
    [Fact]
    public async Task DesktopAndNarrowViews_RenderCurrentSessionStatus()
    {
        var url = Environment.GetEnvironmentVariable("DEEZSPOTAG_BROWSER_ACCEPTANCE_URL");
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });

        foreach (var (name, width, height) in new[] { ("desktop", 1440, 900), ("narrow", 390, 844) })
        {
            await using var page = await browser.NewPageAsync(new BrowserNewPageOptions
            {
                ViewportSize = new ViewportSize { Width = width, Height = height }
            });
            var pageErrors = 0;
            page.PageError += (_, _) => pageErrors++;
            await page.GotoAsync(url.TrimEnd('/') + "/Login", new PageGotoOptions { Timeout = 60_000 });
            string? readiness = null;
            for (var attempt = 0; attempt < 60 && readiness != "function"; attempt++)
            {
                readiness = await page.EvaluateAsync<string>("typeof setPublicSessionPanelVisibility");
                if (readiness != "function")
                {
                    await page.WaitForTimeoutAsync(250);
                }
            }
            var body = await page.Locator("body").InnerTextAsync();
            Assert.True(readiness == "function",
                $"url={page.Url}, title={await page.TitleAsync()}, body={body[..Math.Min(160, body.Length)]}");

            const string script = """
                async () => {
                    const calls = [];
                    const originalFetch = window.fetch;
                    window.fetch = async (request) => {
                        calls.push(String(request));
                        return {
                            ok: true,
                            json: async () => ({
                                authenticated: true,
                                status: 'verified',
                                expiresAtUtc: new Date(Date.now() + 1000).toISOString(),
                                checkedAtUtc: new Date().toISOString(),
                                downloadEntitlementConfirmedAtUtc: new Date().toISOString()
                            })
                        };
                    };
                    try {
                        setPublicSessionPanelVisibility('qobuz', true);
                        for (let attempt = 0; attempt < 40 && calls.length === 0; attempt++) {
                            await new Promise(resolve => setTimeout(resolve, 25));
                        }
                        const element = document.getElementById('qobuzPublicDownloadSessionStatus');
                        return {
                            calls: calls.length,
                            text: element ? element.textContent : '',
                            expiresKnown: getPublicApiProviderState('qobuz').sessionExpiresAtMs !== null,
                            overflow: document.documentElement.scrollWidth - window.innerWidth
                        };
                    } finally {
                        window.fetch = originalFetch;
                    }
                }
                """;
            var result = await page.EvaluateAsync<AcceptanceResult>(script);

            Assert.True(result.Calls >= 1, $"{name}: no status request was issued");
            Assert.Contains("confirmed by the gateway", result.Text, StringComparison.OrdinalIgnoreCase);
            Assert.True(result.ExpiresKnown, $"{name}: server expiry was not applied to the panel");
            Assert.True(result.Overflow <= 2, $"{name}: horizontal overflow of {result.Overflow}px");
            Assert.Equal(0, pageErrors);
        }
    }

    private sealed class AcceptanceResult
    {
        public int Calls { get; set; }
        public string Text { get; set; } = string.Empty;
        public bool ExpiresKnown { get; set; }
        public int Overflow { get; set; }
    }
}
