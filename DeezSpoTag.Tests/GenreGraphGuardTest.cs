using System;
using System.Collections.Generic;
using System.Linq;
using DeezSpoTag.Services.Genre;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Caller-level proof for the extracted genre parent-cycle guard shared by the researched
/// and effective catalogs. Each catalog supplies its own roots, parent lookup and wording;
/// the guard must preserve acyclic traversal and throw the caller's diagnostic on a real cycle.
/// </summary>
public sealed class GenreGraphGuardTest
{
    [Fact]
    public void AcyclicGraph_WithSharedAncestor_CompletesWithoutThrowing()
    {
        var parents = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["detroit-techno"] = ["techno"],
            ["minimal-techno"] = ["techno"],
            ["techno"] = ["electronic"],
            ["electronic"] = []
        };

        GenreGraphGuard.EnsureAcyclic(
            ["detroit-techno", "minimal-techno"],
            id => parents.TryGetValue(id, out var value) ? value : [],
            cycle => "unexpected cycle: " + string.Join(" -> ", cycle));
    }

    [Fact]
    public void TwoNodeCycle_ThrowsWithCallerWordingAndFullPath()
    {
        var parents = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["a"] = ["b"],
            ["b"] = ["a"]
        };

        var error = Assert.Throws<InvalidOperationException>(() => GenreGraphGuard.EnsureAcyclic(
            ["a"],
            id => parents[id],
            cycle => "cycle detected: " + string.Join(" -> ", cycle)));

        Assert.Contains("cycle detected:", error.Message, StringComparison.Ordinal);
        Assert.Contains("a", error.Message, StringComparison.Ordinal);
        Assert.Contains("b", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SelfLoop_IsDetectedCaseInsensitively()
    {
        var parents = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["Ambient"] = ["ambient"]
        };

        var error = Assert.Throws<InvalidOperationException>(() => GenreGraphGuard.EnsureAcyclic(
            ["ambient"],
            id => parents[id],
            cycle => string.Join(" -> ", cycle)));

        Assert.Equal(2, error.Message.Split(" -> ").Length);
    }

    [Fact]
    public void MissingParentLookup_DoesNotCreateAFalseCycle()
    {
        GenreGraphGuard.EnsureAcyclic(
            ["orphan"],
            _ => [],
            cycle => throw new InvalidOperationException("unexpected cycle: " + string.Join(" -> ", cycle)));
    }
}
