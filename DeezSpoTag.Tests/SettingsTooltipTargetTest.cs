using System;
using System.IO;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Tooltip target resolution: a helper text may only be converted when a
/// meaningful local target exists. Section-level explanations belong on the
/// section header; unrelated controls elsewhere in the section must never
/// receive them.
/// </summary>
public sealed class SettingsTooltipTargetTest
{
    [Fact]
    public async System.Threading.Tasks.Task SectionLevelExplanationFallsBackToItsOwnSectionHeader()
    {
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const source=fs.readFileSync('DeezSpoTag.Web/Views/Settings/Index.cshtml','utf8');
            const start=source.indexOf('function resolveTooltipTarget(');
            const end=source.indexOf('\nfunction ',start+1);
            assert.ok(start>=0&&end>start,'resolveTooltipTarget must exist');
            const context={document:{getElementById:()=>null,querySelector:()=>null}};
            vm.createContext(context);vm.runInContext(source.slice(start,end),context);

            const header={kind:'header'};
            const section={querySelector:(selector)=>selector===':scope > .settings-header'?header:null};
            const warning={getAttribute:()=>null,previousElementSibling:null,parentElement:null,classList:{contains:()=>false},
                closest:(selector)=>selector==='.settings-section'?section:null};
            assert.equal(context.resolveTooltipTarget(warning),header);

            const sibling={matches:(selector)=>selector.includes('.form-label'),querySelector:()=>null,classList:{contains:()=>false}};
            const localWarning={getAttribute:()=>null,previousElementSibling:sibling,parentElement:null,classList:{contains:()=>false},closest:()=>null};
            assert.equal(context.resolveTooltipTarget(localWarning),sibling);

            const orphan={getAttribute:()=>null,previousElementSibling:null,parentElement:null,classList:{contains:()=>false},closest:()=>null};
            assert.equal(context.resolveTooltipTarget(orphan),null);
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
