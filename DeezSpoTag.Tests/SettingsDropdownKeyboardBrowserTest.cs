using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Browser regression for the custom dropdown keyboard model. The dropdowns
/// are div/button constructions, so without explicit ARIA state and key
/// handling a keyboard or screen-reader user cannot tell whether the menu is
/// open, cannot reach the options without tabbing through every one of them,
/// and cannot dismiss the menu with Escape.
/// </summary>
public sealed class SettingsDropdownKeyboardBrowserTest
{
    private static string View => File.ReadAllText(Path.Join(
        TestSourcePaths.RepositoryRoot, "DeezSpoTag.Web", "Views", "Settings", "Index.cshtml"));

    private static string DropdownScript(string view)
    {
        var start = view.IndexOf("function initDownloadSourceDropdowns() {", StringComparison.Ordinal);
        var end = view.IndexOf("\nfunction updateQualityDropdownVisibility", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "initDownloadSourceDropdowns is missing.");
        return view[start..end];
    }

    [Fact]
    public async Task DropdownIsALabelledListboxOperableFromTheKeyboard()
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        await using var page = await browser.NewPageAsync();
        await page.SetContentAsync("""
            <div class="settings-page">
              <div class="settings-section">
                <div class="form-group">
                  <label for="fixtureTrigger">Source</label>
                  <div class="dropdown-select" data-dropdown="fixture">
                    <button type="button" class="dropdown-trigger" id="fixtureTrigger">One</button>
                    <div class="dropdown-menu" id="fixtureMenu">
                      <button type="button" class="dropdown-option" data-value="one">One</button>
                      <button type="button" class="dropdown-option" data-value="two">Two</button>
                      <button type="button" class="dropdown-option" data-value="three">Three</button>
                    </div>
                    <input type="hidden" id="fixtureSelect" value="one">
                  </div>
                </div>
              </div>
            </div>
            """);
        await page.AddStyleTagAsync(new PageAddStyleTagOptions
        {
            Content = File.ReadAllText(Path.Join(
                TestSourcePaths.RepositoryRoot, "DeezSpoTag.Web", "wwwroot", "css", "dropdown-select.css"))
        });
        await page.EvaluateAsync(
            "(() => { window.updateQualityDropdownVisibility = () => {}; " + DropdownScript(View) + "; initDownloadSourceDropdowns(); })()");

        // The trigger and menu expose their roles and state.
        var semantics = await page.EvaluateAsync<bool>("""
            () => {
                const trigger = document.getElementById('fixtureTrigger');
                const menu = document.getElementById('fixtureMenu');
                return trigger.getAttribute('aria-haspopup') === 'listbox'
                    && trigger.getAttribute('aria-expanded') === 'false'
                    && menu.getAttribute('role') === 'listbox'
                    && [...menu.querySelectorAll('.dropdown-option')].every(option => option.getAttribute('role') === 'option');
            }
            """);
        Assert.True(semantics, "Dropdown must expose listbox semantics and its expanded state.");

        // ArrowDown on the trigger opens the menu and moves focus to the first option.
        var opened = await page.EvaluateAsync<bool>("""
            () => {
                const trigger = document.getElementById('fixtureTrigger');
                trigger.focus();
                trigger.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true, cancelable: true }));
                const options = [...document.querySelectorAll('#fixtureMenu .dropdown-option')];
                return trigger.getAttribute('aria-expanded') === 'true'
                    && document.getElementById('fixtureMenu').classList.contains('open')
                    && document.activeElement === options[0];
            }
            """);
        Assert.True(opened, "ArrowDown must open the menu and focus the first option.");

        // ArrowDown inside the menu moves to the next option.
        var moved = await page.EvaluateAsync<bool>("""
            () => {
                const menu = document.getElementById('fixtureMenu');
                menu.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true, cancelable: true }));
                return document.activeElement === menu.querySelectorAll('.dropdown-option')[1];
            }
            """);
        Assert.True(moved, "ArrowDown must move focus to the next option.");

        // Choosing an option writes the value, closes the menu and restores focus.
        var selected = await page.EvaluateAsync<bool>("""
            () => {
                document.querySelectorAll('#fixtureMenu .dropdown-option')[1].click();
                const trigger = document.getElementById('fixtureTrigger');
                return document.getElementById('fixtureSelect').value === 'two'
                    && trigger.textContent.trim() === 'Two'
                    && trigger.getAttribute('aria-expanded') === 'false'
                    && document.activeElement === trigger
                    && document.querySelectorAll('#fixtureMenu .dropdown-option')[1].getAttribute('aria-selected') === 'true';
            }
            """);
        Assert.True(selected, "Selecting an option must update the value, close the menu and restore focus.");

        // ArrowUp opens on the last option, and Escape dismisses back to the trigger.
        var escaped = await page.EvaluateAsync<bool>("""
            () => {
                const trigger = document.getElementById('fixtureTrigger');
                const menu = document.getElementById('fixtureMenu');
                trigger.focus();
                trigger.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowUp', bubbles: true, cancelable: true }));
                const options = [...menu.querySelectorAll('.dropdown-option')];
                const openedOnLast = document.activeElement === options[options.length - 1];
                menu.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
                return openedOnLast
                    && !menu.classList.contains('open')
                    && trigger.getAttribute('aria-expanded') === 'false'
                    && document.activeElement === trigger;
            }
            """);
        Assert.True(escaped, "ArrowUp must open on the last option and Escape must close back to the trigger.");
    }
}
