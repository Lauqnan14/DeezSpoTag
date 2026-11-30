using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Matching;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Section 11.6 holdout corpus. These recordings were NOT used to choose any production rule;
/// they verify that rejection dispositions and terminal meaning depend only on identity facts,
/// not on a particular title, artist, id or ISRC. No runtime fixture exception exists.
/// </summary>
public sealed class HoldoutCorpusTest
{
    public sealed record Case(
        string Name,
        TrackMatchSource Source,
        TrackMatchCandidate Candidate,
        bool CompleteNativeIdentity,
        LookupCandidateDisposition Expected);

    private static IEnumerable<Case> Cases()
    {
        // Three unrelated absent-style recordings: a definitively different ISRC closes each.
        yield return new Case("absent-a",
            new TrackMatchSource("USAAA0000001", "Harbour Lights", "Kofi Mensah", null, 201000),
            new TrackMatchCandidate("p-a", "USAAA9999001", "Harbour Lights", "Kofi Mensah", null, 201000),
            true, LookupCandidateDisposition.DefinitivelyDifferent);
        yield return new Case("absent-b",
            new TrackMatchSource("USAAA0000002", "River Stone", "Amara Diallo", null, 184000),
            new TrackMatchCandidate("p-b", "USAAA9999002", "River Stone", "Other Singer", null, 184000),
            true, LookupCandidateDisposition.DefinitivelyDifferent);
        yield return new Case("absent-c",
            new TrackMatchSource("USAAA0000003", "Night Bus", "The Travellers", null, 232000),
            new TrackMatchCandidate("p-c", "USAAA9999003", "Night Bus (Reprise)", "The Travellers", null, 232000),
            true, LookupCandidateDisposition.DefinitivelyDifferent);

        // Three valid identities reached through different routes.
        yield return new Case("valid-isrc",
            new TrackMatchSource("USBBB0000001", "Copper Sky", "Nia Brown", null, 195000),
            new TrackMatchCandidate("p-d", "USBBB0000001", "Copper Sky", "Nia Brown", null, 195000),
            true, LookupCandidateDisposition.Accepted);
        yield return new Case("valid-metadata",
            new TrackMatchSource(null, "Copper Sky", "Nia Brown", "Atlas", 195000),
            new TrackMatchCandidate("p-e", null, "Copper Sky", "Nia Brown", "Atlas", 195000),
            false, LookupCandidateDisposition.Accepted);
        yield return new Case("valid-alias",
            new TrackMatchSource("USBBB0000002", "Glass House", "The Five Friends", null, 210000),
            new TrackMatchCandidate("p-f", "USBBB0000002", "Glass House", "Five Friends", null, 210000),
            true, LookupCandidateDisposition.Accepted);

        yield return new Case("studio-live",
            new TrackMatchSource("USCCC0000001", "Open Road (Live)", "Sana Will", null, 240000),
            new TrackMatchCandidate("p-g", "USCCC0000001", "Open Road", "Sana Will", null, 240000),
            true, LookupCandidateDisposition.DefinitivelyDifferent);
        yield return new Case("original-remix",
            new TrackMatchSource("USCCC0000002", "Golden Hour", "Ivo Reed", null, 203000),
            new TrackMatchCandidate("p-h", "USCCC0000002", "Golden Hour (Remix)", "Ivo Reed", null, 203000),
            true, LookupCandidateDisposition.DefinitivelyDifferent);
        yield return new Case("compilation-discrepancy",
            new TrackMatchSource(null, "Winter Song", "Various Artists", "Winter Collection", 188000),
            new TrackMatchCandidate("p-i", null, "Winter Song", "Unknown Artist", null, null),
            false, LookupCandidateDisposition.Unresolved);
        yield return new Case("truncated-credits",
            new TrackMatchSource(null, "Coastline", "Various Artists &more", null, 197000),
            new TrackMatchCandidate("p-j", null, "Coastline", "Solo Singer &more", null, 197000),
            false, LookupCandidateDisposition.Accepted);
        yield return new Case("missing-duration",
            new TrackMatchSource(null, "Slow Train", "Bello", null, 221000),
            new TrackMatchCandidate("p-k", null, "Slow Train", "Bello", null, null),
            true, LookupCandidateDisposition.Accepted);
        yield return new Case("missing-candidate-id",
            new TrackMatchSource(null, "River Bend", "Ada Nkemelu", null, 206000),
            new TrackMatchCandidate("", null, "River Bend", "Ada Nkemelu", null, 206000),
            true, LookupCandidateDisposition.Unresolved);

        // A route-specific 403 or origin-wide 429 is an operational failure, never an absence.
        yield return new Case("route-403",
            new TrackMatchSource("USDDD0000001", "Blue Window", "Marta Fields", null, 179000),
            new TrackMatchCandidate("p-l", "USDDD0000001", "Blue Window", "Marta Fields", null, 179000),
            false, LookupCandidateDisposition.Accepted);
        yield return new Case("origin-429",
            new TrackMatchSource("USDDD0000002", "Paper Boat", "Timo Lake", null, 213000),
            new TrackMatchCandidate("p-m", "USDDD0000002", "Paper Boat", "Timo Lake", null, 213000),
            false, LookupCandidateDisposition.Accepted);
    }

    [Theory]
    [MemberData(nameof(CaseData))]
    public void HoldoutDispositionMatchesExpected(Case item)
    {
        var actual = Disposition(item.Source, item.Candidate, item.CompleteNativeIdentity);
        Assert.True(actual == item.Expected,
            $"{item.Name}: expected {item.Expected}, actual {actual}");
    }

    public static IEnumerable<object[]> CaseData()
    {
        foreach (var item in Cases())
        {
            yield return new object[] { item };
        }
    }

    [Theory]
    [MemberData(nameof(CaseData))]
    public void RenamedHoldoutKeepsTheSameDisposition(Case original)
    {
        var source = original.Source;
        var candidate = original.Candidate;
        // Artists stay fixed: alias matching is a string rule and renaming it consistently
        // would change the very facts under test. Titles, albums, ids and ISRCs are renamed.
        var renamedSource = new TrackMatchSource(
            RotateIsrc(source.Isrc), "Renamed Track " + source.Title, source.Artist,
            "Renamed Album " + source.Album, source.DurationMs);
        var renamedCandidate = new TrackMatchCandidate(
            string.IsNullOrEmpty(candidate.ProviderId) ? string.Empty : "renamed-" + candidate.ProviderId,
            RotateIsrc(candidate.Isrc),
            "Renamed Track " + candidate.Title, candidate.Artist,
            "Renamed Album " + candidate.Album, candidate.DurationMs);

        Assert.Equal(
            Disposition(source, candidate, original.CompleteNativeIdentity),
            Disposition(renamedSource, renamedCandidate, original.CompleteNativeIdentity));
    }

    public static IEnumerable<object[]> NativeCaseData()
    {
        foreach (var item in Cases())
        foreach (var provider in new[] { "spotify", "deezer", "apple", "qobuz", "tidal", "amazon" })
            yield return new object[] { provider, item };
    }

    [Theory]
    [MemberData(nameof(NativeCaseData))]
    public async Task NativeProviderTransports_PreserveHoldoutMeaning(
        string provider,
        Case item)
    {
        var result = await SixProviderMatrixTest.ResolveNativeHoldoutAsync(provider, item);
        var candidate = result.Candidates.Single(value =>
            string.Equals(value.Platform, provider, StringComparison.OrdinalIgnoreCase));

        var evidence = candidate.LookupEvidence ?? [];
        var details = $"{provider}/{item.Name}: accepted={candidate.Accepted}, reason={candidate.Reason}, evidence=" +
            string.Join(" | ", evidence.Select(route =>
                $"{route.RouteKey}:c={route.Completed}:e={route.Exhausted}:f={route.FailureClass}:{route.Detail}:candidates=" +
                string.Join(",", (route.Candidates ?? []).Select(value => $"{value.Disposition}/{value.Reason}"))));
        var status = FallbackFailureClassifier.ResolveLookupStatus(candidate.Accepted, evidence);

        if (item.Name is "route-403" or "origin-429")
        {
            // No recording row was supplied in these native responses. The operational failure
            // must remain unanswered rather than being mistaken for either a match or an absence.
            Assert.False(candidate.Accepted, details);
            Assert.Equal(EngineLookupStatus.Failed, status);
            Assert.Contains(evidence, route =>
                route.RequiredForNegative && (!route.Completed || !string.IsNullOrWhiteSpace(route.FailureClass)));
            return;
        }

        if (item.Name == "missing-duration"
            && provider is "deezer" or "qobuz" or "tidal")
        {
            // These providers' existing native contracts require a candidate duration when the
            // source has one. The shared default validator accepts the same row, but relaxing
            // that provider safeguard is not part of this replay. Prove the conservative native
            // outcome stays unanswered rather than becoming a false match or absence.
            Assert.False(candidate.Accepted, details);
            Assert.NotEqual(EngineLookupStatus.CompletedEmpty, status);
            Assert.NotEqual(EngineLookupStatus.Resolved, status);
            Assert.Contains(evidence.SelectMany(route => route.Candidates ?? []), value =>
                value.Disposition == LookupCandidateDisposition.Unresolved
                && value.Reason == "missing_candidate_duration");
            return;
        }

        Assert.True(candidate.Accepted == (item.Expected == LookupCandidateDisposition.Accepted), details);
        if (item.Expected == LookupCandidateDisposition.Accepted)
        {
            Assert.Equal(EngineLookupStatus.Resolved, status);
        }
        else if (item.Expected == LookupCandidateDisposition.Unresolved)
        {
            Assert.NotEqual(EngineLookupStatus.CompletedEmpty, status);
            Assert.NotEqual(EngineLookupStatus.Resolved, status);
        }
        else
        {
            // A definitively different row rejects the recording. Whole-plan absence still
            // requires exhaustive native coverage, so incomplete pages correctly remain Failed.
            Assert.NotEqual(EngineLookupStatus.Resolved, status);
            Assert.True(evidence.SelectMany(route => route.Candidates ?? []).Any(value =>
                value.Disposition == LookupCandidateDisposition.DefinitivelyDifferent), details);
        }
    }

    [Fact]
    public async Task AppleNativeVariantIsrc_StillAcceptsTheSameAlbumAndRecording()
    {
        var item = new Case(
            "apple-variant-isrc",
            new TrackMatchSource("USUG12000657", "In Your Eyes", "The Weeknd", "After Hours", 238000),
            new TrackMatchCandidate("1700315779", "USUG12000658", "In Your Eyes", "The Weeknd", "After Hours", 238000),
            true,
            LookupCandidateDisposition.Accepted);

        var result = await SixProviderMatrixTest.ResolveNativeHoldoutAsync("apple", item);
        var candidate = Assert.Single(result.Candidates, value => value.Platform == "apple");

        Assert.True(candidate.Accepted, candidate.Reason);
        Assert.False(string.IsNullOrWhiteSpace(candidate.Id));
    }

    private static LookupCandidateDisposition Disposition(
        TrackMatchSource source, TrackMatchCandidate candidate, bool complete)
    {
        var validation = TrackCandidateValidator.Validate(source, candidate);
        return FallbackFailureClassifier.ClassifyCandidateRejection(source, candidate, validation, complete);
    }

    private static string? RotateIsrc(string? isrc)
        => string.IsNullOrWhiteSpace(isrc) || isrc.Length < 3
            ? isrc
            : isrc[..2] + "X" + isrc[3..];
}
