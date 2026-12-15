namespace DeezSpoTag.Services.Download.Tidal;

/// <summary>
/// Quality facts established for one saved Tidal track identity: its catalog quality
/// tier, media tags, and audio modes. Captured once by the identity matrix so later
/// audio steps can answer whether the saved track can satisfy a requested stereo
/// quality without dispatching a doomed request or searching for another track.
/// </summary>
public sealed record TidalTrackQualityFacts(
    string AudioQuality,
    IReadOnlyList<string> MediaTags,
    IReadOnlyList<string> AudioModes);
