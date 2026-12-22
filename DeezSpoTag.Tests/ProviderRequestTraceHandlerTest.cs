using DeezSpoTag.Web.Services;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Covers the temporary investigation trace handler's query redaction: provider search
/// parameters stay readable while credential-shaped values never reach the trace file.
/// </summary>
public sealed class ProviderRequestTraceHandlerTest
{
    [Fact]
    public void RedactQuery_KeepsSearchParametersAndMasksCredentials()
    {
        var query = ProviderRequestTraceHandler.RedactQuery(
            "?q=Sailors+254+Si+Ni+Mbegu&isrc=USA2P2699533&api_key=abc123&access_token=xyz&sig=deadbeef&limit=25&jwt=eyJhbGciOiJIUzI1NiJ9.payload.signature");

        Assert.Equal("Sailors 254 Si Ni Mbegu", query["q"]!.GetValue<string>());
        Assert.Equal("USA2P2699533", query["isrc"]!.GetValue<string>());
        Assert.Equal("25", query["limit"]!.GetValue<string>());
        Assert.Equal("***", query["api_key"]!.GetValue<string>());
        Assert.Equal("***", query["access_token"]!.GetValue<string>());
        Assert.Equal("***", query["sig"]!.GetValue<string>());
        Assert.Equal("***", query["jwt"]!.GetValue<string>());
    }

    [Fact]
    public void RedactQuery_EmptyQueryYieldsEmptyObject()
    {
        Assert.Empty(ProviderRequestTraceHandler.RedactQuery(null));
        Assert.Empty(ProviderRequestTraceHandler.RedactQuery("?"));
    }
}
