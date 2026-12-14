// Ported from amcore-hiro-go v1.2.0 account/storefront.go (logic; tables in
// AppleAccountStorefrontTables.cs). SyngUp/amcore-hiro-go commit
// b7345e4325ddd281b621d4f9f2cde5058dc361b0. Modified 2026-12-12: translated
// from Go to C#. Upstream is licensed under the GNU AGPL v3; see
// LICENSE.amcore-hiro-go.txt in the sibling FairPlay directory.

namespace DeezSpoTag.Services.Download.Apple.Account;

public static class AppleAccountStorefront
{
    /// <summary>
    /// Derives a lowercase 2-letter region code from a storefront header
    /// like "143441-1,29" or "143462".
    /// </summary>
    public static string RegionFromStorefront(string? storefront)
    {
        var value = storefront?.Trim() ?? string.Empty;
        if (value.Length == 0)
        {
            return string.Empty;
        }

        if (value.Length == 2 && IsAsciiAlpha(value))
        {
            return value.ToLowerInvariant();
        }

        var numeric = value.Split('-')[0].Split(',')[0].Trim();
        if (AppleAccountStorefrontTables.Regions.TryGetValue(numeric, out var region))
        {
            return region;
        }

        return numeric.Length == 2 && IsAsciiAlpha(numeric)
            ? numeric.ToLowerInvariant()
            : string.Empty;
    }

    private static bool IsAsciiAlpha(string value)
        => value.Length > 0 && value.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z'));

    /// <summary>
    /// Converts a 2-letter region code to Apple's numeric storefront header
    /// (e.g. "us" -> "143441-1,29"); numeric values pass through unchanged.
    /// </summary>
    public static string ToNumericStorefront(string? storefront)
    {
        var value = storefront?.Trim() ?? string.Empty;
        if (value.Length == 0)
        {
            return "143441-1,29";
        }

        if (value.Length == 2 && IsAsciiAlpha(value))
        {
            var code = value.ToLowerInvariant();
            foreach (var (numeric, region) in AppleAccountStorefrontTables.Regions)
            {
                if (region == code)
                {
                    return numeric + "-1,29";
                }
            }

            return "143441-1,29";
        }

        return value;
    }

    /// <summary>
    /// Returns the (locale, IANA timeZone) pair matching the storefront,
    /// falling back to en_US / America/New_York.
    /// </summary>
    public static (string Locale, string TimeZone) StorefrontRegion(string? storefront)
    {
        var country = RegionFromStorefront(storefront);
        if (AppleAccountStorefrontTables.RegionInfos.TryGetValue(country, out var info))
        {
            return (info.Locale, info.TimeZone);
        }

        var fallback = AppleAccountStorefrontTables.RegionInfos["us"];
        return (fallback.Locale, fallback.TimeZone);
    }
}
