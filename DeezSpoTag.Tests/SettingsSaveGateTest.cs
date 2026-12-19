using System;
using System.IO;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Save and Reset must not run before the page has loaded the persisted
/// settings: a save at that point posts markup defaults and overwrites the
/// stored configuration. These tests execute the extracted view functions in
/// Node with stubbed DOM/fetch and assert the gate, the button state and the
/// error reporting.
/// </summary>
public sealed class SettingsSaveGateTest
{
    [Fact]
    public async System.Threading.Tasks.Task SaveIsBlockedUntilSettingsHaveLoaded()
    {
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const source=fs.readFileSync('DeezSpoTag.Web/Views/Settings/Index.cshtml','utf8');
            const start=source.indexOf('async function saveSettings(');
            const end=source.indexOf('\nfunction publishDownloadSourceSetting',start);
            assert.ok(start>=0&&end>start,'saveSettings must exist');
            const fn=source.slice(start,end);
            let fetched=0,response={ok:true,status:200,text:async()=>''};
            const toasts=[];
            const context={settingsReady:false,settingsSaveInFlight:false,settingsSaveQueued:false,settingsSaveQueuedToast:false,
                updateDailyRecommendationAllocation:()=>true,updateWeeklyRecommendationTotal:()=>true,
                collectFormData:()=>({service:'deezer'}),currentSettings:{},
                fetch:async()=>{fetched++;return response;},
                window:{DeezSpoTagDownload:null,dispatchEvent(){},setTimeout:fn=>fn()},
                CustomEvent:class{constructor(type,options){this.type=type;this.detail=options?.detail;}},
                publishDownloadSourceSetting(){},persistAppleNotificationPreference(){},
                notificationPreferencesReady:Promise.resolve(null),saveLibraryScanSettings:async()=>{},
                showToast:(message,type)=>toasts.push({message,type})};
            vm.createContext(context);vm.runInContext(fn,context);
            (async()=>{
                await context.saveSettings(false);
                assert.equal(fetched,0,'save must not reach the API before the settings loaded');
                assert.equal(toasts.at(-1).type,'warning');

                context.settingsReady=true;
                await context.saveSettings(false);
                assert.equal(fetched,1,'save must run once the settings are ready');

                response={ok:false,status:500,text:async()=>'{"error":"boom"}'};
                await context.saveSettings(false);
                assert.equal(toasts.at(-1).type,'error');
                assert.match(toasts.at(-1).message,/boom/);
            })().catch(error=>{console.error(error);process.exitCode=1});
            """;
        await RunNodeAsync(script);
    }

    [Fact]
    public async System.Threading.Tasks.Task LoadStateControlsButtonAvailabilityAndReportsErrors()
    {
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const source=fs.readFileSync('DeezSpoTag.Web/Views/Settings/Index.cshtml','utf8');
            const start=source.indexOf('function setSettingsLoadState(');
            const end=source.indexOf('\nfunction mergeWithDefaults',start);
            assert.ok(start>=0&&end>start,'setSettingsLoadState must exist');
            const fn=source.slice(start,end);

            // The only assignment to settingsReady (besides its declaration) must live in this gate.
            assert.equal((source.match(/(?<!let )settingsReady\s*=/g)||[]).length,1,'settingsReady must only be set by the load-state gate');

            const saveButton={disabled:true},resetButton={disabled:true};
            const status={hidden:true,textContent:'',children:[],replaceChildren(){this.children=[];},appendChild(child){this.children.push(child);}};
            const context={settingsReady:false,
                document:{getElementById:id=>({saveSettingsBtn:saveButton,resetSettingsBtn:resetButton,settingsLoadStatus:status})[id]||null,
                    createElement:()=>({addEventListener(){},disabled:false})}};
            vm.createContext(context);vm.runInContext(fn,context);

            context.setSettingsLoadState('loading');
            assert.equal(context.settingsReady,false);
            assert.equal(saveButton.disabled,true);
            assert.equal(resetButton.disabled,true);
            assert.equal(status.hidden,false);

            context.setSettingsLoadState('error',new Error('service down'));
            assert.equal(context.settingsReady,false);
            assert.equal(saveButton.disabled,true);
            assert.match(status.textContent,/service down/);
            assert.equal(status.children.length,1,'an error state must offer a retry');

            context.setSettingsLoadState('ready');
            assert.equal(context.settingsReady,true);
            assert.equal(saveButton.disabled,false);
            assert.equal(resetButton.disabled,false);
            assert.equal(status.hidden,true);
            """;
        await RunNodeAsync(script);
    }

    [Fact]
    public void ResetAndSaveButtonsStartDisabledInMarkup()
    {
        var view = File.ReadAllText(Path.Join(TestSourcePaths.RepositoryRoot, "DeezSpoTag.Web", "Views", "Settings", "Index.cshtml"));
        Assert.Contains("id=\"saveSettingsBtn\"", view, StringComparison.Ordinal);
        Assert.Contains("id=\"resetSettingsBtn\"", view, StringComparison.Ordinal);
        Assert.Contains("id=\"settingsLoadStatus\" role=\"status\" aria-live=\"polite\" hidden", view, StringComparison.Ordinal);
        foreach (var id in new[] { "saveSettingsBtn", "resetSettingsBtn" })
        {
            var tagStart = view.IndexOf($"id=\"{id}\"", StringComparison.Ordinal);
            var tagEnd = view.IndexOf('>', tagStart);
            Assert.True(tagStart >= 0 && tagEnd > tagStart);
            Assert.Contains("disabled", view[tagStart..tagEnd], StringComparison.Ordinal);
        }
    }

    private static async System.Threading.Tasks.Task RunNodeAsync(string script)
    {
        using var process = new System.Diagnostics.Process
        {
            StartInfo = new("node")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = TestSourcePaths.RepositoryRoot,
                UseShellExecute = false
            }
        };
        Assert.True(process.Start());
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(script);
        process.StandardInput.Close();
        using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(15));
        try { await process.WaitForExitAsync(timeout.Token); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        Assert.True(process.ExitCode == 0, await error + await output);
    }
}
