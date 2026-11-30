using System.Collections.Generic;

namespace DeezSpoTag.Tests;

/// <summary>
/// Frozen, sanitized description of the twelve observed queue items. This is a test fixture,
/// not evidence of current live catalogue truth: identities are quoted from the private
/// research snapshot and no runtime code may key off these ids.
/// </summary>
public static class MatrixReliabilityCohortFixture
{
    public sealed record Item(
        string QueueUuid,
        string Title,
        IReadOnlyList<(string Engine, string Quality)> SavedPlan,
        string? Isrc = null,
        string? DeezerId = null,
        string? AppleId = null,
        string? AmazonId = null,
        string? SpotifyId = null);

    private static readonly (string, string)[] SixStepPlan =
    [
        ("qobuz", "7"), ("tidal", "HI_RES"), ("amazon", "ULTRA_HD_FLAC"),
        ("qobuz", "6"), ("tidal", "LOSSLESS"), ("amazon", "HD_FLAC")
    ];

    public static IReadOnlyList<Item> Items { get; } =
    [
        new("afro", "Afro", [("deezer", "1")], "ZAQN32102421", "2655468492"),
        new("anajua", "Anajua", SixStepPlan, "UK43Q2634787", "4345872512", "6822420657"),
        new("mutt", "Mutt Rmx", SixStepPlan, "FR8GV2612730", "4036331851", AmazonId: "B0DF9F8WJ6"),
        new("natamani", "Natamani", SixStepPlan, "QZHN82398772", "2236149137", "1682179279"),
        new("jay", "Jay By My Side", SixStepPlan, "GBKYA1003293", "632365022", "384409039"),
        new("girlie", "Girlie Girlie", SixStepPlan, "AUV401433657", "133555324", "6802832378"),
        new("siskii", "Siskii", SixStepPlan, "ZAQN32102421", SpotifyId: "7puSVBxqYL4iHE3s6Xu7dx"),
        new("overseas", "Overseas", SixStepPlan, "QZNMV2347012", "2390270305", "1700315779"),
        new("mwananchi", "Common Mwananchi", SixStepPlan, "QT6EB2521562", "3653028312", "1850346812"),
        new("live", "Specific Dopamine live", SixStepPlan, "KEAAX2600002", SpotifyId: "7apYrqMUvufwTWuaDjYBns"),
        new("fatuma", "Fatuma", SixStepPlan, "QZDA72400612", "1445952752", "1578399969", "B09B93HVG2", "68uYhVVJysbT2AQTvh9KJw"),
        new("comeover", "Come Over", SixStepPlan, "US4R31007646", "26428111", "386702322")
    ];
}
