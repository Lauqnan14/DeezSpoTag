using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Pins the signed Qobuz public-search request contract. A bare x-app-id search is what the
/// Qobuz edge now scores as bot-like (intermittent 403s), which is how the identity matrix
/// stopped minting Qobuz IDs for every queued item. These tests pin the bootstrap parsers and
/// the signature algorithm (md5 of route label + sorted params + request_ts + app_secret) so a
/// refactor cannot silently drop the signed shape.
/// </summary>
public sealed class QobuzRequestSignerTest
{
    // Precomputed with md5("catalogsearch" + "limit10offset0queryIntentions Justin Bieber" + "1700000000" + secret).
    private const string Secret = "589be88e4538daea11f509d29e4a23b1";

    [Fact]
    public void NormalizeRoute_StripsSlashes()
    {
        Assert.Equal("catalogsearch", DeezSpoTag.Integrations.Qobuz.QobuzRequestSigner.NormalizeRoute("catalog/search"));
        Assert.Equal("tracksearch", DeezSpoTag.Integrations.Qobuz.QobuzRequestSigner.NormalizeRoute("track/search"));
        Assert.Equal("albumsearch", DeezSpoTag.Integrations.Qobuz.QobuzRequestSigner.NormalizeRoute("/album/search/"));
    }

    [Fact]
    public void BuildSignature_MatchesPinnedLiteral()
    {
        var signature = DeezSpoTag.Integrations.Qobuz.QobuzRequestSigner.BuildSignature(
            "catalog/search",
            new Dictionary<string, string>
            {
                ["query"] = "Intentions Justin Bieber",
                ["limit"] = "10",
                ["offset"] = "0"
            },
            "1700000000",
            Secret);
        Assert.Equal("164c4c59b78c856459d457f911350a4f", signature);
    }

    [Fact]
    public void BuildSignature_IgnoresSignatureKeysAndParamOrder()
    {
        var withExtra = DeezSpoTag.Integrations.Qobuz.QobuzRequestSigner.BuildSignature(
            "track/search",
            new Dictionary<string, string>
            {
                ["app_id"] = "999999999",
                ["request_ts"] = "0",
                ["request_sig"] = "tampered",
                ["query"] = "test",
                ["limit"] = "1",
                ["offset"] = "0"
            },
            "1700000001",
            Secret);
        var clean = DeezSpoTag.Integrations.Qobuz.QobuzRequestSigner.BuildSignature(
            "track/search",
            new Dictionary<string, string>
            {
                ["query"] = "test",
                ["limit"] = "1",
                ["offset"] = "0"
            },
            "1700000001",
            Secret);
        Assert.Equal("d5bc28aefd0f545deedb6f25313f704e", clean);
        Assert.Equal(clean, withExtra);
    }

    [Fact]
    public void BuildSignedQuery_CarriesSortedArgsAndCredentialTriple()
    {
        var query = DeezSpoTag.Integrations.Qobuz.QobuzRequestSigner.BuildSignedQuery(
            "track/search",
            new Dictionary<string, string>
            {
                ["query"] = "a b/c",
                ["limit"] = "1",
                ["offset"] = "0"
            },
            "712109809",
            Secret,
            "1700000001");
        // Escaped args are present, and the credential triple is appended.
        Assert.Contains("query=a%20b%2Fc", query);
        Assert.Contains("limit=1", query);
        Assert.Contains("offset=0", query);
        Assert.Contains("app_id=712109809", query);
        Assert.Contains("request_ts=1700000001", query);
        var signature = query[(query.IndexOf("request_sig=", StringComparison.Ordinal) + "request_sig=".Length)..];
        var expected = DeezSpoTag.Integrations.Qobuz.QobuzRequestSigner.BuildSignature(
            "track/search",
            new Dictionary<string, string>
            {
                ["query"] = "a b/c",
                ["limit"] = "1",
                ["offset"] = "0"
            },
            "1700000001",
            Secret);
        Assert.Equal(expected, signature);
    }

    [Fact]
    public void ParseSearchCredentialsFromMainJs_ExtractsBundlePair()
    {
        var js = """
            (function(){var production={api:{appId:"377257687",appSecret:"05a4851e74ee47fda346f50cfdfc4f09"}};
            var searchApp={app_id:"712109809",app_secret:"589be88e4538daea11f509d29e4a23b1",section:"search"};})();
            """;
        var credentials = DeezSpoTag.Integrations.Qobuz.QobuzRequestSigner.ParseSearchCredentialsFromMainJs(js);
        Assert.NotNull(credentials);
        Assert.Equal("712109809", credentials!.Value.AppId);
        Assert.Equal("589be88e4538daea11f509d29e4a23b1", credentials.Value.AppSecret);
        Assert.Null(DeezSpoTag.Integrations.Qobuz.QobuzRequestSigner.ParseSearchCredentialsFromMainJs("no credentials here"));
    }

    [Fact]
    public void ExtractMainJsScriptUrl_ResolvesBundlePath()
    {
        var html = """
            <html><head><script src="/js/chunk-vendors.js"></script>
            <script src="/resources/2.2.3/js/main.js" defer></script></head></html>
            """;
        var url = DeezSpoTag.Integrations.Qobuz.QobuzRequestSigner.ExtractMainJsScriptUrl(html);
        Assert.Equal("https://open.qobuz.com/resources/2.2.3/js/main.js", url);
        Assert.Null(DeezSpoTag.Integrations.Qobuz.QobuzRequestSigner.ExtractMainJsScriptUrl("<html></html>"));
    }

    /// <summary>
    /// Source contract: the four public search routes must all issue signed URLs, and a 403
    /// must invalidate the cached pair so a rotated secret re-bootstraps instead of repeating
    /// the refusal. This is the regression for the queue-wide missing-Qobuz-ID incident.
    /// </summary>
    [Fact]
    public void QobuzApiClient_SearchRoutesAreSigned()
    {
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Integrations/Qobuz/QobuzApiClient.cs"));
        Assert.Contains("BuildSignedSearchUrlAsync", source, StringComparison.Ordinal);
        foreach (var route in new[] { "catalog/search", "track/search", "album/search", "artist/search" })
        {
            Assert.Contains($"\"{route}\"", source, StringComparison.Ordinal);
        }
        Assert.Contains("ResolveSearchCredentialsAsync", source, StringComparison.Ordinal);
        // 403 invalidation lives inside the failure handling in EnsureSuccessWithRetryAfter.
        Assert.Contains("_searchCredentials = null;", source, StringComparison.Ordinal);
        var methodStart = source.IndexOf("private void EnsureSuccessWithRetryAfter", StringComparison.Ordinal);
        Assert.True(methodStart >= 0, "EnsureSuccessWithRetryAfter must exist");
        var methodEnd = source.IndexOf("\n    }", methodStart, StringComparison.Ordinal);
        var invalidateIndex = source.IndexOf("_searchCredentials = null;", methodStart, StringComparison.Ordinal);
        Assert.True(invalidateIndex > methodStart && (methodEnd < 0 || invalidateIndex < methodEnd),
            "403 invalidation must sit inside EnsureSuccessWithRetryAfter's failure handling");
    }
}
