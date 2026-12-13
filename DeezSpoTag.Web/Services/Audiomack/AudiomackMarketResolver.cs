using System.Text.RegularExpressions;

namespace DeezSpoTag.Web.Services.Audiomack;

/// <summary>
/// The market Audiomack browse content should be localized to, and where the
/// answer came from: the browser timezone, the configured app country, or the
/// US default. Surfaced in API responses so a fallback is never passed off as
/// a timezone-derived local chart.
/// </summary>
public sealed record AudiomackMarketResolution(string CountryCode, string Source, string? TimeZone)
{
    public const string TimezoneSource = "timezone";
    public const string SettingsSource = "settings";
    public const string DefaultSource = "default";
}

/// <summary>
/// Resolves an Audiomack market from the browser's IANA timezone.
/// Audiomack's chart endpoints accept an uppercase ISO country code and
/// return genuinely different charts per code, but a timezone does not always
/// identify exactly one country (generic zones like UTC/EST, or zones reused
/// across borders). Unambiguous zones map directly; anything else falls back
/// to the configured <c>DeezerCountry</c> setting, then to US — always
/// labelled with its source. The server/container timezone is never used.
/// </summary>
public static class AudiomackMarketResolver
{
    private const string DefaultCountryCode = "US";
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly Regex CountryCodeRegex = new("^[A-Z]{2}$", RegexOptions.CultureInvariant, RegexTimeout);

    public static AudiomackMarketResolution Resolve(string? timeZone, string? configuredCountry)
    {
        var normalizedTimeZone = string.IsNullOrWhiteSpace(timeZone) ? null : timeZone.Trim();

        if (normalizedTimeZone is not null
            && TimeZoneCountries.TryGetValue(normalizedTimeZone, out var countryCode))
        {
            return new AudiomackMarketResolution(countryCode, AudiomackMarketResolution.TimezoneSource, normalizedTimeZone);
        }

        var configured = NormalizeConfiguredCountry(configuredCountry);
        if (configured is not null)
        {
            return new AudiomackMarketResolution(configured, AudiomackMarketResolution.SettingsSource, normalizedTimeZone);
        }

        return new AudiomackMarketResolution(DefaultCountryCode, AudiomackMarketResolution.DefaultSource, normalizedTimeZone);
    }

    /// <summary>Validates a configured country setting as an Audiomack chart code (uppercase ISO-2 only).</summary>
    internal static string? NormalizeConfiguredCountry(string? configuredCountry)
    {
        if (string.IsNullOrWhiteSpace(configuredCountry))
        {
            return null;
        }

        var normalized = configuredCountry.Trim().ToUpperInvariant();
        return CountryCodeRegex.IsMatch(normalized) ? normalized : null;
    }

    // IANA zones that identify exactly one country. Zones spanning several
    // countries (and generic Etc/GMT, EST, HST-style fixed zones) are absent
    // on purpose: they resolve through the configured-country fallback.
    private static readonly Dictionary<string, string> TimeZoneCountries = new(StringComparer.Ordinal)
    {
        // Africa
        ["Africa/Abidjan"] = "CI", ["Africa/Accra"] = "GH", ["Africa/Addis_Ababa"] = "ET",
        ["Africa/Algiers"] = "DZ", ["Africa/Asmara"] = "ER", ["Africa/Bamako"] = "ML",
        ["Africa/Bangui"] = "CF", ["Africa/Banjul"] = "GM", ["Africa/Bissau"] = "GW",
        ["Africa/Blantyre"] = "MW", ["Africa/Brazzaville"] = "CG", ["Africa/Bujumbura"] = "BI",
        ["Africa/Cairo"] = "EG", ["Africa/Casablanca"] = "MA", ["Africa/Ceuta"] = "ES",
        ["Africa/Conakry"] = "GN", ["Africa/Dakar"] = "SN", ["Africa/Dar_es_Salaam"] = "TZ",
        ["Africa/Djibouti"] = "DJ", ["Africa/Douala"] = "CM", ["Africa/El_Aaiun"] = "MA",
        ["Africa/Freetown"] = "SL", ["Africa/Gaborone"] = "BW", ["Africa/Harare"] = "ZW",
        ["Africa/Johannesburg"] = "ZA", ["Africa/Juba"] = "SS", ["Africa/Kampala"] = "UG",
        ["Africa/Khartoum"] = "SD", ["Africa/Kigali"] = "RW", ["Africa/Kinshasa"] = "CD",
        ["Africa/Lagos"] = "NG", ["Africa/Libreville"] = "GA", ["Africa/Lome"] = "TG",
        ["Africa/Luanda"] = "AO", ["Africa/Lubumbashi"] = "CD", ["Africa/Lusaka"] = "ZM",
        ["Africa/Malabo"] = "GQ", ["Africa/Maputo"] = "MZ", ["Africa/Maseru"] = "LS",
        ["Africa/Mbabane"] = "SZ", ["Africa/Mogadishu"] = "SO", ["Africa/Monrovia"] = "LR",
        ["Africa/Nairobi"] = "KE", ["Africa/Ndjamena"] = "TD", ["Africa/Niamey"] = "NE",
        ["Africa/Nouakchott"] = "MR", ["Africa/Ouagadougou"] = "BF", ["Africa/Porto-Novo"] = "BJ",
        ["Africa/Rabat"] = "MA", ["Africa/Sao_Tome"] = "ST", ["Africa/Timbuktu"] = "ML",
        ["Africa/Tripoli"] = "LY", ["Africa/Tunis"] = "TN", ["Africa/Windhoek"] = "NA",
        ["Africa/Antananarivo"] = "MG", ["Africa/Port_Louis"] = "MU",

        // Americas — United States
        ["America/New_York"] = "US", ["America/Chicago"] = "US", ["America/Denver"] = "US",
        ["America/Los_Angeles"] = "US", ["America/Phoenix"] = "US", ["America/Anchorage"] = "US",
        ["America/Juneau"] = "US", ["America/Sitka"] = "US", ["America/Yakutat"] = "US",
        ["America/Nome"] = "US", ["America/Adak"] = "US", ["America/Boise"] = "US",
        ["America/Detroit"] = "US", ["America/Indiana/Indianapolis"] = "US",
        ["America/Indiana/Knox"] = "US", ["America/Indiana/Marengo"] = "US",
        ["America/Indiana/Petersburg"] = "US", ["America/Indiana/Vevay"] = "US",
        ["America/Indiana/Winamac"] = "US", ["America/Indiana/Vincennes"] = "US",
        ["America/Kentucky/Louisville"] = "US", ["America/Kentucky/Monticello"] = "US",
        ["America/North_Dakota/Center"] = "US", ["America/North_Dakota/New_Salem"] = "US",
        ["America/North_Dakota/Beulah"] = "US", ["America/Menominee"] = "US",
        ["America/Shiprock"] = "US", ["America/Punta_Arenas"] = "CL",

        // Americas — Canada and other North/Latin America
        ["America/Toronto"] = "CA", ["America/Montreal"] = "CA", ["America/Vancouver"] = "CA",
        ["America/Winnipeg"] = "CA", ["America/Edmonton"] = "CA", ["America/Regina"] = "CA",
        ["America/St_Johns"] = "CA", ["America/Halifax"] = "CA", ["America/Moncton"] = "CA",
        ["America/Goose_Bay"] = "CA", ["America/Blanc-Sablon"] = "CA", ["America/Atikokan"] = "CA",
        ["America/Iqaluit"] = "CA", ["America/Yellowknife"] = "CA", ["America/Whitehorse"] = "CA",
        ["America/Cambridge_Bay"] = "CA", ["America/Inuvik"] = "CA", ["America/Dawson"] = "CA",
        ["America/Creston"] = "CA", ["America/Nassau"] = "BS", ["America/Havana"] = "CU",
        ["America/Jamaica"] = "JM", ["America/Port-au-Prince"] = "HT", ["America/Santo_Domingo"] = "DO",
        ["America/Puerto_Rico"] = "PR", ["America/Panama"] = "PA", ["America/Belize"] = "BZ",
        ["America/Guatemala"] = "GT", ["America/Tegucigalpa"] = "HN", ["America/Managua"] = "NI",
        ["America/Costa_Rica"] = "CR", ["America/El_Salvador"] = "SV", ["America/Nuuk"] = "GL",
        ["America/Scoresbysund"] = "GL", ["America/Miquelon"] = "PM",
        ["America/Mexico_City"] = "MX", ["America/Cancun"] = "MX", ["America/Merida"] = "MX",
        ["America/Monterrey"] = "MX", ["America/Tijuana"] = "MX", ["America/Ensenada"] = "MX",
        ["America/Hermosillo"] = "MX", ["America/Mazatlan"] = "MX", ["America/Chihuahua"] = "MX",
        ["America/Ojinaga"] = "MX", ["America/Matamoros"] = "MX", ["America/Ciudad_Juarez"] = "MX",
        ["America/Bahia_Banderas"] = "MX", ["America/Bogota"] = "CO", ["America/Lima"] = "PE",
        ["America/Santiago"] = "CL", ["America/Guayaquil"] = "EC", ["America/La_Paz"] = "BO",
        ["America/Asuncion"] = "PY", ["America/Montevideo"] = "UY", ["America/Caracas"] = "VE",
        ["America/Guyana"] = "GY", ["America/Paramaribo"] = "SR", ["America/Cayenne"] = "GF",
        ["America/Argentina/Buenos_Aires"] = "AR", ["America/Argentina/Cordoba"] = "AR",
        ["America/Argentina/Tucuman"] = "AR", ["America/Argentina/Jujuy"] = "AR",
        ["America/Argentina/Catamarca"] = "AR", ["America/Argentina/La_Rioja"] = "AR",
        ["America/Argentina/Rio_Gallegos"] = "AR", ["America/Argentina/Ushuaia"] = "AR",
        ["America/Argentina/San_Juan"] = "AR", ["America/Argentina/Mendoza"] = "AR",
        ["America/Argentina/Salta"] = "AR", ["America/Argentina/San_Luis"] = "AR",
        ["America/Sao_Paulo"] = "BR", ["America/Noronha"] = "BR", ["America/Rio_Branco"] = "BR",
        ["America/Manaus"] = "BR", ["America/Belem"] = "BR", ["America/Fortaleza"] = "BR",
        ["America/Recife"] = "BR", ["America/Salvador"] = "BR", ["America/Maceio"] = "BR",
        ["America/Araguaina"] = "BR", ["America/Eirunepe"] = "BR", ["America/Porto_Velho"] = "BR",
        ["America/Boa_Vista"] = "BR", ["America/Santarem"] = "BR", ["America/Campo_Grande"] = "BR",
        ["America/Cuiaba"] = "BR",

        // Europe
        ["Europe/London"] = "GB", ["Europe/Dublin"] = "IE", ["Europe/Lisbon"] = "PT",
        ["Europe/Madrid"] = "ES", ["Europe/Paris"] = "FR", ["Europe/Brussels"] = "BE",
        ["Europe/Berlin"] = "DE", ["Europe/Busingen"] = "DE", ["Europe/Amsterdam"] = "NL",
        ["Europe/Luxembourg"] = "LU", ["Europe/Monaco"] = "MC", ["Europe/Zurich"] = "CH",
        ["Europe/Vienna"] = "AT", ["Europe/Rome"] = "IT", ["Europe/Stockholm"] = "SE",
        ["Europe/Oslo"] = "NO", ["Europe/Copenhagen"] = "DK", ["Europe/Helsinki"] = "FI",
        ["Europe/Warsaw"] = "PL", ["Europe/Prague"] = "CZ", ["Europe/Budapest"] = "HU",
        ["Europe/Bratislava"] = "SK", ["Europe/Ljubljana"] = "SI", ["Europe/Zagreb"] = "HR",
        ["Europe/Belgrade"] = "RS", ["Europe/Sarajevo"] = "BA", ["Europe/Tirane"] = "AL",
        ["Europe/Podgorica"] = "ME", ["Europe/Athens"] = "GR", ["Europe/Bucharest"] = "RO",
        ["Europe/Sofia"] = "BG", ["Europe/Kyiv"] = "UA", ["Europe/Kiev"] = "UA",
        ["Europe/Minsk"] = "BY", ["Europe/Moscow"] = "RU", ["Europe/Istanbul"] = "TR",
        ["Europe/Nicosia"] = "CY", ["Europe/Valletta"] = "MT", ["Europe/Reykjavik"] = "IS",
        ["Europe/Tallinn"] = "EE", ["Europe/Riga"] = "LV", ["Europe/Vilnius"] = "LT",
        ["Europe/Chisinau"] = "MD", ["Europe/Gibraltar"] = "GI", ["Europe/Andorra"] = "AD",
        ["Europe/Vaduz"] = "LI", ["Europe/San_Marino"] = "SM", ["Europe/Vatican"] = "VA",
        ["Europe/Torshavn"] = "FO", ["Europe/Mariehamn"] = "AX",

        // Asia
        ["Asia/Shanghai"] = "CN", ["Asia/Urumqi"] = "CN", ["Asia/Hong_Kong"] = "HK",
        ["Asia/Macau"] = "MO", ["Asia/Taipei"] = "TW", ["Asia/Singapore"] = "SG",
        ["Asia/Kuala_Lumpur"] = "MY", ["Asia/Kuching"] = "MY", ["Asia/Jakarta"] = "ID",
        ["Asia/Pontianak"] = "ID", ["Asia/Makassar"] = "ID", ["Asia/Jayapura"] = "ID",
        ["Asia/Bangkok"] = "TH", ["Asia/Ho_Chi_Minh"] = "VN", ["Asia/Manila"] = "PH",
        ["Asia/Tokyo"] = "JP", ["Asia/Seoul"] = "KR", ["Asia/Pyongyang"] = "KP",
        ["Asia/Ulaanbaatar"] = "MN", ["Asia/Choibalsan"] = "MN", ["Asia/Hovd"] = "MN",
        ["Asia/Kathmandu"] = "NP", ["Asia/Katmandu"] = "NP", ["Asia/Kolkata"] = "IN",
        ["Asia/Colombo"] = "LK", ["Asia/Dhaka"] = "BD", ["Asia/Karachi"] = "PK",
        ["Asia/Lahore"] = "PK", ["Asia/Islamabad"] = "PK", ["Asia/Kabul"] = "AF",
        ["Asia/Tashkent"] = "UZ", ["Asia/Almaty"] = "KZ", ["Asia/Bishkek"] = "KG",
        ["Asia/Dushanbe"] = "TJ", ["Asia/Ashgabat"] = "TM", ["Asia/Baku"] = "AZ",
        ["Asia/Tbilisi"] = "GE", ["Asia/Yerevan"] = "AM", ["Asia/Beirut"] = "LB",
        ["Asia/Jerusalem"] = "IL", ["Asia/Tel_Aviv"] = "IL", ["Asia/Hebron"] = "PS",
        ["Asia/Amman"] = "JO", ["Asia/Damascus"] = "SY", ["Asia/Baghdad"] = "IQ",
        ["Asia/Riyadh"] = "SA", ["Asia/Qatar"] = "QA", ["Asia/Dubai"] = "AE",
        ["Asia/Abu_Dhabi"] = "AE", ["Asia/Muscat"] = "OM", ["Asia/Tehran"] = "IR",
        ["Asia/Aden"] = "YE", ["Asia/Bahrain"] = "BH", ["Asia/Kuwait"] = "KW",
        ["Asia/Nicosia"] = "CY", ["Asia/Famagusta"] = "CY", ["Asia/Brunei"] = "BN",
        ["Asia/Dili"] = "TL", ["Asia/Thimphu"] = "BT", ["Asia/Malé"] = "MV",
        ["Asia/Yangon"] = "MM", ["Asia/Phnom_Penh"] = "KH", ["Asia/Vientiane"] = "LA",
        ["Asia/Vladivostok"] = "RU", ["Asia/Magadan"] = "RU", ["Asia/Sakhalin"] = "RU",
        ["Asia/Kamchatka"] = "RU", ["Asia/Anadyr"] = "RU", ["Asia/Barnaul"] = "RU",
        ["Asia/Novosibirsk"] = "RU", ["Asia/Krasnoyarsk"] = "RU", ["Asia/Irkutsk"] = "RU",
        ["Asia/Yakutsk"] = "RU", ["Asia/Chita"] = "RU", ["Asia/Khandyga"] = "RU",
        ["Asia/Omsk"] = "RU", ["Asia/Tomsk"] = "RU", ["Asia/Novokuznetsk"] = "RU",
        ["Asia/Yekaterinburg"] = "RU", ["Asia/Aqtobe"] = "KZ", ["Asia/Aqtau"] = "KZ",
        ["Asia/Atyrau"] = "KZ", ["Asia/Oral"] = "KZ", ["Asia/Qostanay"] = "KZ",
        ["Asia/Qyzylorda"] = "KZ", ["Asia/Samarkand"] = "UZ",

        // Oceania / Pacific
        ["Australia/Sydney"] = "AU", ["Australia/Melbourne"] = "AU", ["Australia/Brisbane"] = "AU",
        ["Australia/Adelaide"] = "AU", ["Australia/Darwin"] = "AU", ["Australia/Perth"] = "AU",
        ["Australia/Hobart"] = "AU", ["Australia/Canberra"] = "AU", ["Australia/Currie"] = "AU",
        ["Australia/Eucla"] = "AU", ["Australia/Lindeman"] = "AU", ["Australia/Broken_Hill"] = "AU",
        ["Australia/Lord_Howe"] = "AU", ["Pacific/Auckland"] = "NZ", ["Pacific/Chatham"] = "NZ",
        ["Pacific/Fiji"] = "FJ", ["Pacific/Port_Moresby"] = "PG", ["Pacific/Noumea"] = "NC",
        ["Pacific/Tongatapu"] = "TO", ["Pacific/Apia"] = "WS", ["Pacific/Pago_Pago"] = "AS",
        ["Pacific/Honolulu"] = "US", ["Pacific/Johnston"] = "US", ["Pacific/Kiritimati"] = "KI",
        ["Pacific/Tarawa"] = "KI", ["Pacific/Majuro"] = "MH", ["Pacific/Kwajalein"] = "MH",
        ["Pacific/Chuuk"] = "FM", ["Pacific/Pohnpei"] = "FM", ["Pacific/Kosrae"] = "FM",
        ["Pacific/Guam"] = "GU", ["Pacific/Saipan"] = "MP", ["Pacific/Palau"] = "PW",
        ["Pacific/Nauru"] = "NR", ["Pacific/Funafuti"] = "TV", ["Pacific/Wallis"] = "WF",
        ["Pacific/Niue"] = "NU", ["Pacific/Rarotonga"] = "CK", ["Pacific/Tahiti"] = "PF",
        ["Pacific/Marquesas"] = "PF", ["Pacific/Gambier"] = "PF", ["Pacific/Easter"] = "CL",
        ["Pacific/Galapagos"] = "EC", ["Pacific/Pitcairn"] = "PN"
    };
}
