namespace DeezSpoTag.Web.Services.AutoTag;

/// <summary>
/// Single switch for Boomplay's tagging support.
///
/// Boomplay's API currently cannot supply reliable tagging metadata, so its AutoTag
/// and QuickTag tagging surfaces are disabled. No Boomplay implementation is deleted:
/// the platform descriptor, matcher, reliability guards and QuickTag source stay in
/// place. Set <see cref="Enabled"/> to <c>true</c> once the API gap is fixed to
/// restore the backend paths, then restore the Boomplay entries removed from
/// autotag.js, quicktag.js and Views/AutoTag/QuickTag.cshtml.
///
/// Non-tagging Boomplay features (watchlist, tracklist, downloads, Deezer mapping,
/// login/session) do not use this switch.
/// </summary>
public static class BoomplayAutoTagFeature
{
    public static readonly bool Enabled = false;
}
