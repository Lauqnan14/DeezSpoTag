using System;
using System.Diagnostics;
using System.IO;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>Executes the actual capture script with a controlled browser and recognition endpoint.</summary>
public sealed class ShazamRateLimitClientTest
{
    [Fact]
    public void RateLimitedUploadAndLogoAttempts_WarnWithoutLeakingDetailsOrRetrying()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Directory.Build.props")))
        {
            root = root.Parent;
        }
        Assert.NotNull(root);
        var path = Path.Combine(root!.FullName, "DeezSpoTag.Web", "wwwroot", "js", "shazam-listen.js");
        var script = File.ReadAllText(path);
        const string boot = "    void init();";
        Assert.Contains(boot, script, StringComparison.Ordinal);
        script = script.Replace(boot, """
                config.useCenteredOverlay = false;
                globalThis.captureUnderTest = {
                    upload: runRecognitionFromBlob,
                    early: runEarlyAttempt,
                    logoAttempt: runLogoRecognitionAttempt,
                    stop: stopAndSearch,
                    cancel: cancelCapture,
                    setSession(id) {
                        captureSessionId = id;
                        activeLogoSession = { id, completed: false };
                        sampleRate = 12;
                        buffers = [Float32Array.from({ length: 144 }, (_, i) => Math.sin(i * 2.1) * 0.4)];
                        setState('listening');
                    },
                    state: () => state
                };
            """, StringComparison.Ordinal);

        var harness = """
            const assert = require('node:assert/strict');
            const vm = require('node:vm');
            const script = Buffer.from('SCRIPT_BASE64', 'base64').toString('utf8');
            const notifications = [];
            const requests = [];
            const warnings = [];
            const stored = [];
            let respond;
            const logo = { setAttribute() {}, classList: { add() {}, remove() {} } };
            const context = {
                console: { info() {}, warn: (...args) => warnings.push(args), debug() {}, error: console.error },
                document: {
                    getElementById: id => id === 'logoIcon' ? logo : null,
                    querySelector: () => null,
                    currentScript: null
                },
                navigator: { mediaDevices: {} },
                location: { hostname: 'localhost', origin: 'http://localhost', href: '' },
                DeezSpoTag: { showNotification: (message, type) => notifications.push({ message, type }) },
                sessionStorage: { setItem: (...args) => stored.push(args) },
                FormData, Headers, Blob, AbortController, DOMException, URLSearchParams, performance,
                setTimeout: () => 1,
                clearTimeout() {},
                fetch: (url, options) => {
                    requests.push({ url, options });
                    return new Promise(resolve => { respond = resolve; });
                }
            };
            context.globalThis = context;
            vm.runInNewContext(script, context, { filename: 'shazam-listen.js' });
            const client = context.captureUnderTest;
            const upstream = 'https://amp.shazam.com/tag?secret=upstream';
            function rateLimited() {
                respond({
                    ok: false, status: 429, statusText: 'Too Many Requests',
                    headers: { get: () => 'application/json' },
                    json: async () => ({ reason: 'rate_limited', error: upstream })
                });
            }
            function noMatch() {
                respond({
                    ok: true, status: 200, statusText: 'OK',
                    headers: { get: () => 'application/json' },
                    json: async () => ({ matched: false, reason: 'no_match' })
                });
            }
            async function waitForRequest(count) {
                for (let i = 0; i < 30 && requests.length < count; i++) await new Promise(resolve => setImmediate(resolve));
                assert.equal(requests.length, count, 'recognition request was sent');
            }
            function assertSafeWarning() {
                assert.equal(notifications.length, 1);
                assert.equal(notifications[0].type, 'warning');
                assert.match(notifications[0].message, /rate limited/i);
                assert.doesNotMatch(notifications[0].message, /shazam\.com|secret|upstream/i);
                assert.ok(warnings.length > 0 && stored.length > 0);
                assert.doesNotMatch(JSON.stringify(warnings), /shazam\.com|secret=upstream/);
                assert.doesNotMatch(JSON.stringify(stored), /shazam\.com|secret=upstream/);
            }
            (async () => {
                // Uploaded audio must report throttling without displaying the upstream diagnostic URL.
                const upload = client.upload(new Blob(['audio']), 'clip.wav');
                await waitForRequest(1);
                rateLimited();
                await upload;
                assertSafeWarning();
                assert.equal(client.state(), 'error');

                // An early logo throttle stops capture and prevents a final API attempt.
                notifications.length = 0;
                client.setSession(1);
                const early = client.early();
                await waitForRequest(2);
                assert.equal(requests[1].options.body.get('captureAttempt'), 'early');
                rateLimited();
                await early;
                assertSafeWarning();
                assert.equal(client.state(), 'error');
                await client.stop();
                assert.equal(requests.length, 2, 'no final attempt after host throttling');

                // A late response for a cancelled logo session must not show a warning.
                notifications.length = 0;
                client.setSession(2);
                const stale = client.logoAttempt(2, 'early', [new Float32Array([0.1, -0.1])], 12);
                await waitForRequest(3);
                await client.cancel();
                rateLimited();
                await stale;
                assert.deepEqual(notifications, []);
                assert.equal(client.state(), 'idle');
                assert.equal(requests.length, 3);

                // A final logo throttle gives the same safe warning as an upload or early attempt.
                client.setSession(3);
                const final = client.stop();
                await waitForRequest(4);
                assert.equal(requests[3].options.body.get('captureAttempt'), 'final');
                rateLimited();
                await final;
                assertSafeWarning();
                assert.equal(client.state(), 'error');

                // Ordinary early no-match stays silent and leaves the final upload available.
                notifications.length = 0;
                client.setSession(4);
                const unmatchedEarly = client.early();
                await waitForRequest(5);
                assert.equal(requests[4].options.body.get('captureAttempt'), 'early');
                noMatch();
                await unmatchedEarly;
                assert.deepEqual(notifications, []);
                assert.equal(client.state(), 'listening');
                const unmatchedFinal = client.stop();
                await waitForRequest(6);
                assert.equal(requests[5].options.body.get('captureAttempt'), 'final');
                noMatch();
                await unmatchedFinal;
                assert.equal(requests.length, 6);
                assert.equal(client.state(), 'error');
                assert.match(notifications[0].message, /no shazam match/i);
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """;

        using var probe = Process.Start(new ProcessStartInfo("node", "--version")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        Assert.NotNull(probe);
        Assert.True(probe!.WaitForExit(10000) && probe.ExitCode == 0, "Node.js is required for the client behavior test.");
        using var process = Process.Start(new ProcessStartInfo("node")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        Assert.NotNull(process);
        process!.StandardInput.Write(harness.Replace(
            "SCRIPT_BASE64",
            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(script)),
            StringComparison.Ordinal));
        process.StandardInput.Close();
        Assert.True(process.WaitForExit(30000), "Shazam client behavior harness timed out.");
        Assert.True(process.ExitCode == 0, process.StandardError.ReadToEnd());
    }
}
