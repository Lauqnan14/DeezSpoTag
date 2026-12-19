using System;
using System.IO;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// The Public API provider tooltip must describe what actually changed.
/// It used to say "Update available: &lt;app version&gt;" even when the
/// installed app version was identical and only the extension moved on.
/// </summary>
public sealed class PublicApiUpdateStatusTextTest
{
    [Fact]
    public async System.Threading.Tasks.Task StatusTextNamesTheExtensionDeltaInsteadOfRepeatingTheAppVersion()
    {
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const source=fs.readFileSync('DeezSpoTag.Web/Views/Settings/Index.cshtml','utf8');
            const start=source.indexOf('function statusText(provider)');
            const end=source.indexOf('\n    }',start)+6;
            assert.ok(start>=0&&end>start,'statusText must exist');
            const context={};vm.createContext(context);vm.runInContext(source.slice(start,end),context);

            assert.equal(context.statusText({updateAvailable:false}),'Up to date');
            assert.equal(context.statusText({updateAvailable:true,currentExtensionVersion:'2.3.21',latestExtensionVersion:'2.3.23'}),
                'Extension update available: 2.3.21 → 2.3.23');
            assert.equal(context.statusText({updateAvailable:true,protocolBlocked:true}),
                'Needs a newer DeezSpoTag version before it can update');
            assert.equal(context.statusText({updateAvailable:true,error:'registry unreachable'}),'Check failed: registry unreachable');
            assert.match(context.statusText({updateAvailable:true,latestAppVersion:'x@1.0'}),/Update available: x@1\.0/);

            const tooltip=source.indexOf("upsertSettingsTooltip(title, `Installed: ${current}");
            assert.ok(tooltip>=0,'provider tooltip must lead with the installed version');
            assert.ok(source.indexOf('Current: ${current}')<0,'old ambiguous wording must be gone');
            """;
        await RunNodeAsync(script);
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
