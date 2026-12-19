using System;
using System.Diagnostics;
using System.IO;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// The Apple Music login tab must speak the native account vocabulary and
/// must never lock the sign-in form because no external wrapper is running.
/// </summary>
public sealed class AppleMusicAccountLoginTabTest
{
    [Fact]
    public void AppleTab_UsesNativeAccountEndpointAndHasNoWrapperControls()
    {
        var source = ReadLoginView();

        Assert.Contains("/api/apple-music/account/login", source, StringComparison.Ordinal);
        Assert.Contains("/api/apple-music/account/2fa", source, StringComparison.Ordinal);
        Assert.Contains("/api/apple-music/account/status", source, StringComparison.Ordinal);
        Assert.DoesNotContain("wrapper-ref", source, StringComparison.Ordinal);
        Assert.DoesNotContain("appleMusicExternalMode", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Check Wrapper", source, StringComparison.Ordinal);
        Assert.DoesNotContain("externalMode", source, StringComparison.Ordinal);
        Assert.Contains("id=\"appleMusic2faSection\" class=\"hidden\"", source, StringComparison.Ordinal);
    }

    [Fact]
    public void RetiredWrapperSurface_IsNotReintroduced()
    {
        var root = ResolveSrcRoot();
        string Read(params string[] parts) => File.ReadAllText(Path.Join(root, Path.Join(parts)));

        Assert.False(Directory.Exists(Path.Join(root, "Tools", "AppleMusicWrapper")));
        Assert.DoesNotContain("DEEZSPOTAG_APPLE_WRAPPER", Read("DeezSpoTag.Web", "Program.cs"), StringComparison.Ordinal);
        Assert.DoesNotContain("DEEZSPOTAG_APPLE_WRAPPER", Read(".gitea", "workflows", "candidate-validation.yml"), StringComparison.Ordinal);
        Assert.DoesNotContain("DEEZSPOTAG_APPLE_WRAPPER", Read("DeezSpoTag.Web", "Properties", "launchSettings.json"), StringComparison.Ordinal);
        Assert.DoesNotContain("Tools/AppleMusicWrapper", Read(".gitignore"), StringComparison.Ordinal);
        Assert.DoesNotContain("Tools/AppleMusicWrapper", Read("scripts", "guardrails.sh"), StringComparison.Ordinal);
        Assert.DoesNotContain("apple-wrapper", Read("scripts", "docker-parity-smoke.sh"), StringComparison.Ordinal);
    }

    [Fact]
    public void AppleTab_SignedOutStatusKeepsSignInFormUsable()
    {
        var root = ResolveSrcRoot();
        const string script = """
            const fs=require('node:fs'),vm=require('node:vm'),assert=require('node:assert/strict'),path=require('node:path');
            const source=fs.readFileSync(path.join(process.argv[1],'DeezSpoTag.Web/Views/Login/Index.cshtml'),'utf8');
            function extract(name){
              const match=source.match(new RegExp('(?:async )?function '+name+'\\('));
              assert(match,name+' must exist in the login view');
              let depth=0,started=false;
              for(let i=match.index;i<source.length;i++){
                if(source[i]==='{'){depth++;started=true;}
                else if(source[i]==='}'){depth--;if(started&&depth===0)return source.slice(match.index,i+1);}
              }
              throw new Error('unbalanced '+name);
            }
            const elements=new Map();
            function element(id){
              if(!elements.has(id))elements.set(id,{id,disabled:false,value:'',textContent:'',classList:{hidden:false,toggle(name,on){if(name==='hidden')this.hidden=Boolean(on);},add(name){if(name==='hidden')this.hidden=true;},remove(name){if(name==='hidden')this.hidden=false;}}});
              return elements.get(id);
            }
            const loginStates=[];
            const context={
              console,
              document:{getElementById:element},
              showToast:()=>{},
              queueConnectedPlatformsRefresh:()=>{},
              refreshConnectedPlatformsSidebar:()=>{},
              setStatus:()=>{},
              renderAppleMusicInfo:()=>{},
              togglePlatformLoginState:(platform,connected)=>loginStates.push([platform,connected]),
              setTimeout,clearTimeout,setInterval,clearInterval
            };
            vm.createContext(context);
            vm.runInContext("let appleMusicLoginInProgress=false,appleMusic2faSubmitting=false,appleMusicStatusPoll=null,appleMusicPassiveStatusPoll=null,appleMusicLoginRequestPending=false,appleMusicStatusRequestInFlight=false,appleMusicLastSyncSignature='';",context);
            for(const name of ['setAppleMusicLoginState','setAppleMusicConnectionText','setAppleMusicCredentialsEnabled','setAppleMusicLoginEnabled','setAppleMusicLoggedInStatus','showAppleMusic2fa','hideAppleMusic2fa','setAppleMusic2faEnabled','stopAppleMusicStatusPolling','handleAppleMusicStatus'])vm.runInContext(extract(name),context);
            context.handleAppleMusicStatus({status:'missing',message:'Not signed in.'});
            assert.equal(element('appleMusicEmail').disabled,false,'signed-out Apple ID field must be usable');
            assert.equal(element('appleMusicPassword').disabled,false,'signed-out password field must be usable');
            assert.equal(element('appleMusicLoginBtn').disabled,false,'signed-out sign-in button must be usable');
            assert.equal(element('appleMusic2faSection').classList.hidden,true,'2FA step is hidden when not waiting');
            context.handleAppleMusicStatus({status:'waitingForTwoFactor',needsTwoFactor:true,message:'Enter the code'});
            assert.equal(element('appleMusic2faSection').classList.hidden,false,'2FA step appears while waiting');
            assert.equal(element('appleMusicEmail').disabled,true,'credentials lock during 2FA');
            assert.equal(element('appleMusic2fa').disabled,false,'2FA input is usable while waiting');
            context.handleAppleMusicStatus({status:'success',signedIn:true,email:'listener@example.com'});
            assert.equal(element('appleMusic2faSection').classList.hidden,true,'2FA step closes on success');
            assert.equal(loginStates.at(-1)[1],true,'signed-in status must reach the connected card');
            """;

        var start = new ProcessStartInfo("node") { RedirectStandardError = true };
        start.ArgumentList.Add("-e");
        start.ArgumentList.Add(script);
        start.ArgumentList.Add(root);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start node.");
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, stderr);
    }

    private static string ReadLoginView()
        => File.ReadAllText(Path.Join(ResolveSrcRoot(), "DeezSpoTag.Web", "Views", "Login", "Index.cshtml"));

    private static string ResolveSrcRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null
               && !File.Exists(Path.Join(root.FullName, "DeezSpoTag.Web", "Views", "Login", "Index.cshtml")))
        {
            root = root.Parent;
        }

        return root?.FullName ?? throw new DirectoryNotFoundException("Could not locate the repository root.");
    }
}
