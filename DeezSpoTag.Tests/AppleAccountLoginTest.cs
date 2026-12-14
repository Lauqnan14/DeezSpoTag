using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download.Apple.Account;
using DeezSpoTag.Services.Download.Apple.FairPlay;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Fake-HTTP login scenarios ported from amcore-hiro-go v1.2.0
/// account/store_login_test.go and account/auth_test.go cookie behavior.
/// </summary>
public sealed class AppleAccountLoginTest
{
    private sealed class FakeHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request);
    }

    private static AppleAccountDeviceProfile TestProfile() => new()
    {
        AndroidId = "0123456789abcdef",
        DeviceId = "00000000-0000-4000-8000-000000000001",
        StoreGuid = "0123456789AB",
        Guid = "00112233445566778899aabbccddeeff0011.22334455.66778899.aabbccdd.eeff0011.22334455",
        Storefront = "143441-1,29",
        State = new AppleAccountStateBody
        {
            Profile = AppleAccountStateBody.ProfileStore,
            ProfileData = new byte[60],
            Secondary = new byte[272],
            EncryptedSeed = new byte[32],
            ExtraData = new byte[8],
        },
    };

    private static AppleSapSession ReadySap()
        => AppleSapSession.CreateReadyForTests(new byte[16], new byte[448]);

    private static HttpResponseMessage PlistResponse(Dictionary<string, object?> doc, Action<HttpResponseMessage>? configure = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(AppleFairPlayPlist.MarshalXml(doc)),
        };
        configure?.Invoke(response);
        return response;
    }

    private static AppleAccountStoreClient MockClient(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder, bool firstBoot = false)
    {
        var handler = new FakeHandler(responder);
        var http = new HttpClient(handler, disposeHandler: false);
        var noRedirect = new HttpClient(handler, disposeHandler: false);
        AppleAccountStoreClient client;
        if (firstBoot)
        {
            var identity = AppleFairPlayIdentity.IdentityFromUsername("user@example.com");
            client = AppleAccountStoreClient.CreateFirstBoot(http, identity, "143441-1,29", noRedirect);
        }
        else
        {
            client = new AppleAccountStoreClient(http, TestProfile(), noRedirect);
        }

        client.SetSap(ReadySap());
        return client;
    }

    private static Dictionary<string, object?> BagDoc() => new()
    {
        ["urlBag"] = new Dictionary<string, object?>
        {
            ["authenticateAccount"] = "https://buy.itunes.apple.com/WebObjects/MZFinance.woa/wa/authenticate",
        },
    };

    [Fact]
    public async Task Login_direct_confirmation_and_body_cookies()
    {
        var client = MockClient(request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("bag.xml"))
            {
                return Task.FromResult(PlistResponse(BagDoc()));
            }

            if (request.RequestUri.AbsolutePath.Contains("authenticate"))
            {
                return Task.FromResult(PlistResponse(new Dictionary<string, object?>
                {
                    ["m-allowed"] = true,
                    ["dsPersonId"] = "99887766",
                    ["passwordToken"] = "pw-direct-tok",
                    ["cookies"] = new Dictionary<string, object?>
                    {
                        ["myacinfo"] = new Dictionary<string, object?>
                        {
                            ["value"] = "body-cookie-val",
                            ["domain"] = ".apple.com",
                            ["path"] = "/",
                            ["expires"] = "Wed, 01 Jan 2031 00:00:00 GMT",
                        },
                        ["hostonly"] = new Dictionary<string, object?> { ["value"] = "fallback-host-val" },
                        ["emptyval"] = new Dictionary<string, object?> { ["value"] = "" },
                    },
                }, response =>
                {
                    response.Headers.Add("Set-Cookie", "itspod=12; Domain=.apple.com; Path=/");
                    response.Headers.TryAddWithoutValidation("X-Set-Apple-Store-Front", "143462-1,31");
                }));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var session = await client.LoginAsync("user@example.com", "secret", null);
        Assert.Equal("99887766", session.Dsid);
        Assert.Equal("pw-direct-tok", session.PasswordToken);
        Assert.Equal("143462-1,31", session.Storefront);
        var header = session.Cookies.HeaderFor("https://buy.itunes.apple.com/WebObjects/MZFinance.woa/wa/authenticate");
        Assert.Contains("itspod=12", header);
        Assert.Contains("myacinfo=body-cookie-val", header);
        Assert.Contains("hostonly=fallback-host-val", header);
        Assert.DoesNotContain("emptyval=", header);
    }

    [Fact]
    public async Task Login_two_factor_callback_then_success()
    {
        var attempts = 0;
        string? secondPassword = null;
        string? secondAttempt = null;
        var callbackCalls = 0;
        var client = MockClient(async request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("bag.xml"))
            {
                return PlistResponse(BagDoc());
            }

            attempts++;
            var bodyText = await request.Content!.ReadAsStringAsync();
            var doc = AppleFairPlayPlist.UnmarshalXmlDict(Encoding.UTF8.GetBytes(bodyText));
            if (attempts == 1)
            {
                Assert.Equal("1", doc["attempt"]);
                return PlistResponse(new Dictionary<string, object?> { ["errorCode"] = "-22947" });
            }

            secondAttempt = doc["attempt"] as string;
            secondPassword = doc["password"] as string;
            return PlistResponse(new Dictionary<string, object?>
            {
                ["m-allowed"] = true,
                ["dsPersonId"] = "99887766",
                ["passwordToken"] = "pw-2fa-tok",
            });
        });

        var session = await client.LoginAsync("user@example.com", "secret", null, () =>
        {
            callbackCalls++;
            return Task.FromResult("123456");
        });
        Assert.Equal("pw-2fa-tok", session.PasswordToken);
        Assert.Equal(1, callbackCalls);
        Assert.Equal("2", secondAttempt);
        Assert.Equal("secret123456", secondPassword);
    }

    [Fact]
    public async Task Login_two_factor_code_rejected_throws_sentinel()
    {
        var client = MockClient(request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("bag.xml"))
            {
                return Task.FromResult(PlistResponse(BagDoc()));
            }

            return Task.FromResult(PlistResponse(new Dictionary<string, object?> { ["errorCode"] = "-22947" }));
        });

        await Assert.ThrowsAsync<AppleTwoFactorCodeRejectedException>(
            () => client.LoginAsync("user@example.com", "secret", "000000"));
    }

    [Fact]
    public async Task Login_first_boot_sp_challenge_adopts_profile()
    {
        var expectedSpim = Enumerable.Range(1, 40).Select(i => (byte)i).ToArray();
        var attempts = 0;
        byte[]? capturedSpim = null;
        var provisionerCalls = 0;
        var client = MockClient(request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("bag.xml"))
            {
                return Task.FromResult(PlistResponse(BagDoc()));
            }

            attempts++;
            if (attempts == 1)
            {
                return Task.FromResult(PlistResponse(
                    new Dictionary<string, object?> { ["customerMessage"] = "AMD-Action::SP" },
                    response => response.Headers.TryAddWithoutValidation(
                        AppleAccountStoreClient.AmdDataHeader, Convert.ToBase64String(expectedSpim))));
            }

            return Task.FromResult(PlistResponse(new Dictionary<string, object?>
            {
                ["m-allowed"] = true,
                ["action"] = new Dictionary<string, object?> { ["kind"] = "SetUserAndReset" },
                ["dsPersonId"] = "99887766",
                ["passwordToken"] = "pw-sp-tok",
            }));
        }, firstBoot: true);
        client.SetProvisioner((spim, _, _, _) =>
        {
            provisionerCalls++;
            capturedSpim = spim;
            return Task.FromResult(TestProfile());
        });

        var session = await client.LoginAsync("user@example.com", "secret", null);
        Assert.Equal("pw-sp-tok", session.PasswordToken);
        Assert.Equal(1, provisionerCalls);
        Assert.Equal(expectedSpim, capturedSpim);
        Assert.NotNull(client.Profile());
    }

    [Fact]
    public void Cookie_jar_header_orders_longer_paths_first()
    {
        var jar = new AppleAccountCookieJar();
        var headers = new HttpResponseMessage().Headers;
        headers.Add("Set-Cookie", "itspod=42; Domain=.apple.com; Path=/");
        headers.Add("Set-Cookie", "mz_at0-123=tokval; Domain=.itunes.apple.com; Path=/WebObjects");
        jar.UpdateFromHeaders("https://play.itunes.apple.com/WebObjects/MZPlay.woa/music/fps", headers);
        Assert.Equal(
            "mz_at0-123=tokval; itspod=42",
            jar.HeaderFor("https://play.itunes.apple.com/WebObjects/MZPlay.woa/music/fps"));
    }

    [Fact]
    public void Store_session_unmarshal_flat_and_nested()
    {
        var flat = Encoding.UTF8.GetBytes(
            "{\"dsid\":\"12345\",\"passwordToken\":\"tok\",\"storefront\":\"143441-1,29\",\"guid\":\"abc\",\"cookies\":[{\"name\":\"a\",\"value\":\"b\",\"domain\":\".apple.com\",\"path\":\"/\"}]}");
        var session = AppleAccountStoreSession.UnmarshalStoreSession(flat);
        Assert.Equal("12345", session.Dsid);
        Assert.Equal("tok", session.PasswordToken);
        Assert.Equal("abc", session.Guid);

        var nested = Encoding.UTF8.GetBytes(
            "{\"guid\":\"xyz\",\"storefront\":\"143441\",\"account\":{\"dsPersonId\":99999,\"passwordToken\":\"ptok\"},\"cookies\":{\"list\":[{\"name\":\"k\",\"value\":\"v\"}]}}");
        var nestedSession = AppleAccountStoreSession.UnmarshalStoreSession(nested);
        Assert.Equal("99999", nestedSession.Dsid);
        Assert.Equal("ptok", nestedSession.PasswordToken);
        Assert.Equal("xyz", nestedSession.Guid);
    }
}
