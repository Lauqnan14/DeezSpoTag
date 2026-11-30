using System.Text.Json;
using System.Text.Json.Nodes;
using DeezSpoTag.Core.Models.Settings;

namespace DeezSpoTag.Services.Download.Shared;

/// <summary>
/// Captures the source-routing settings at enqueue time so retries can
/// resolve fallback order against the original user preferences.
/// </summary>
public sealed class QueueSourceSettingsSnapshot
{
    public string? Service { get; set; }
    public int? MaxBitrate { get; set; }
    public string? TidalQuality { get; set; }
    public string? QobuzQuality { get; set; }
    public string? ApplePreferredAudioProfile { get; set; }
    public bool? FallbackBitrate { get; set; }
    public bool? FallbackSearch { get; set; }
    public string? DeezerCountry { get; set; }
    public string? DeezerLanguage { get; set; }
    public MultiQualityDownloadSettings? MultiQuality { get; set; }
    public DownloadEngineOrderSettings? DownloadEngineOrder { get; set; }
    public bool? SyncedLyrics { get; set; }
    public bool? SaveLyrics { get; set; }
    public string? LrcType { get; set; }
    public string? LrcFormat { get; set; }
    public string? LyricsTypeOrder { get; set; }
    public bool? SynthesizeLrcFromTtml { get; set; }
    public bool? SynthesizeTtmlFromLrc { get; set; }
    public bool? PreferEnhancedLrc { get; set; }
    public string? LrcTimingPreference { get; set; }
    public bool? LyricsFallbackEnabled { get; set; }
    public string? LyricsFallbackOrder { get; set; }

    public bool HasValues =>
        !string.IsNullOrWhiteSpace(Service)
        || MaxBitrate.HasValue
        || !string.IsNullOrWhiteSpace(TidalQuality)
        || !string.IsNullOrWhiteSpace(QobuzQuality)
        || !string.IsNullOrWhiteSpace(ApplePreferredAudioProfile)
        || FallbackBitrate.HasValue
        || FallbackSearch.HasValue
        || !string.IsNullOrWhiteSpace(DeezerCountry)
        || !string.IsNullOrWhiteSpace(DeezerLanguage)
        || MultiQuality != null
        || DownloadEngineOrder != null
        || SyncedLyrics.HasValue
        || SaveLyrics.HasValue
        || !string.IsNullOrWhiteSpace(LrcType)
        || !string.IsNullOrWhiteSpace(LrcFormat)
        || !string.IsNullOrWhiteSpace(LyricsTypeOrder)
        || SynthesizeLrcFromTtml.HasValue
        || SynthesizeTtmlFromLrc.HasValue
        || PreferEnhancedLrc.HasValue
        || !string.IsNullOrWhiteSpace(LrcTimingPreference)
        || LyricsFallbackEnabled.HasValue
        || !string.IsNullOrWhiteSpace(LyricsFallbackOrder);

    public static QueueSourceSettingsSnapshot Capture(DeezSpoTagSettings? settings)
    {
        settings ??= new DeezSpoTagSettings();
        return new QueueSourceSettingsSnapshot
        {
            Service = NormalizeString(settings.Service),
            MaxBitrate = settings.MaxBitrate,
            TidalQuality = NormalizeString(settings.TidalQuality),
            QobuzQuality = NormalizeString(settings.QobuzQuality),
            ApplePreferredAudioProfile = NormalizeString(settings.AppleMusic?.PreferredAudioProfile),
            FallbackBitrate = settings.FallbackBitrate,
            FallbackSearch = settings.FallbackSearch,
            DeezerCountry = NormalizeString(settings.DeezerCountry),
            DeezerLanguage = NormalizeString(settings.DeezerLanguage),
            MultiQuality = CloneMultiQuality(settings.MultiQuality),
            DownloadEngineOrder = CloneDownloadEngineOrder(settings.DownloadEngineOrder),
            SyncedLyrics = settings.SyncedLyrics,
            SaveLyrics = settings.SaveLyrics,
            LrcType = NormalizeString(settings.LrcType),
            LrcFormat = NormalizeString(settings.LrcFormat),
            LyricsTypeOrder = NormalizeString(settings.LyricsTypeOrder),
            SynthesizeLrcFromTtml = settings.SynthesizeLrcFromTtml,
            SynthesizeTtmlFromLrc = settings.SynthesizeTtmlFromLrc,
            PreferEnhancedLrc = settings.PreferEnhancedLrc,
            LrcTimingPreference = NormalizeString(settings.LrcTimingPreference),
            LyricsFallbackEnabled = settings.LyricsFallbackEnabled,
            LyricsFallbackOrder = NormalizeString(settings.LyricsFallbackOrder)
        };
    }

    public DeezSpoTagSettings ApplyTo(DeezSpoTagSettings? fallbackSettings)
    {
        var effective = fallbackSettings ?? new DeezSpoTagSettings();
        effective.AppleMusic ??= new AppleMusicSettings();
        effective.Service = Service ?? effective.Service;
        effective.MaxBitrate = MaxBitrate ?? effective.MaxBitrate;
        effective.TidalQuality = TidalQuality ?? effective.TidalQuality;
        effective.QobuzQuality = QobuzQuality ?? effective.QobuzQuality;
        effective.FallbackBitrate = FallbackBitrate ?? effective.FallbackBitrate;
        effective.FallbackSearch = FallbackSearch ?? effective.FallbackSearch;
        effective.DeezerCountry = DeezerCountry ?? effective.DeezerCountry;
        effective.DeezerLanguage = DeezerLanguage ?? effective.DeezerLanguage;
        if (!string.IsNullOrWhiteSpace(ApplePreferredAudioProfile))
        {
            effective.AppleMusic.PreferredAudioProfile = ApplePreferredAudioProfile;
        }
        if (MultiQuality != null)
        {
            effective.MultiQuality = CloneMultiQuality(MultiQuality)!;
        }
        if (DownloadEngineOrder != null)
        {
            effective.DownloadEngineOrder = CloneDownloadEngineOrder(DownloadEngineOrder);
        }
        effective.SyncedLyrics = SyncedLyrics ?? effective.SyncedLyrics;
        effective.SaveLyrics = SaveLyrics ?? effective.SaveLyrics;
        effective.LrcType = LrcType ?? effective.LrcType;
        effective.LrcFormat = LrcFormat ?? effective.LrcFormat;
        // A legacy snapshot captured before the field existed must not inherit a
        // later reordered global preference: it keeps the legacy default priority.
        effective.LyricsTypeOrder = !string.IsNullOrWhiteSpace(LyricsTypeOrder)
            ? LyricsSettingsPolicy.NormalizeLyricsTypeOrder(LyricsTypeOrder)
            : LyricsSettingsPolicy.DefaultLyricsTypeOrder;
        effective.SynthesizeLrcFromTtml = SynthesizeLrcFromTtml ?? effective.SynthesizeLrcFromTtml;
        effective.SynthesizeTtmlFromLrc = SynthesizeTtmlFromLrc ?? effective.SynthesizeTtmlFromLrc;
        effective.PreferEnhancedLrc = PreferEnhancedLrc ?? effective.PreferEnhancedLrc;
        if (!string.IsNullOrWhiteSpace(LrcTimingPreference))
        {
            effective.LrcTimingPreference = LrcTimingModes.Normalize(LrcTimingPreference, effective.PreferEnhancedLrc);
            effective.PreferEnhancedLrc = LrcTimingModes.ImpliesEnhanced(effective.LrcTimingPreference);
        }
        else
        {
            effective.LrcTimingPreference = LrcTimingModes.Normalize(
                effective.LrcTimingPreference,
                effective.PreferEnhancedLrc);
        }
        effective.LyricsFallbackEnabled = LyricsFallbackEnabled ?? effective.LyricsFallbackEnabled;
        effective.LyricsFallbackOrder = LyricsFallbackOrder ?? effective.LyricsFallbackOrder;

        return effective;
    }

    /// <summary>
    /// The retry generation a persisted payload is currently executing. Payloads written
    /// before generations existed report zero, which matches any payload that has never
    /// been retried, so legacy evidence keeps its original meaning.
    /// </summary>
    public static int ReadRetryGeneration(JsonObject payloadObj)
    {
        if (payloadObj == null)
        {
            return 0;
        }

        var node = payloadObj["RetryGeneration"] ?? payloadObj["retryGeneration"];
        return node is JsonValue value && value.TryGetValue<int>(out var generation)
            ? generation
            : 0;
    }

    public static QueueSourceSettingsSnapshot? ReadFromPayload(JsonObject payloadObj)
    {
        if (payloadObj == null)
        {
            return null;
        }

        var node = payloadObj["SourceSettingsSnapshot"] ?? payloadObj["sourceSettingsSnapshot"];
        if (node is not JsonObject snapshotObj)
        {
            return null;
        }

        var snapshot = new QueueSourceSettingsSnapshot
        {
            Service = ReadString(snapshotObj, "Service", "service"),
            MaxBitrate = ReadInt(snapshotObj, "MaxBitrate", "maxBitrate"),
            TidalQuality = ReadString(snapshotObj, "TidalQuality", "tidalQuality"),
            QobuzQuality = ReadString(snapshotObj, "QobuzQuality", "qobuzQuality"),
            ApplePreferredAudioProfile = ReadString(snapshotObj, "ApplePreferredAudioProfile", "applePreferredAudioProfile"),
            FallbackBitrate = ReadBool(snapshotObj, "FallbackBitrate", "fallbackBitrate"),
            FallbackSearch = ReadBool(snapshotObj, "FallbackSearch", "fallbackSearch"),
            DeezerCountry = ReadString(snapshotObj, "DeezerCountry", "deezerCountry"),
            DeezerLanguage = ReadString(snapshotObj, "DeezerLanguage", "deezerLanguage"),
            MultiQuality = ReadMultiQuality(snapshotObj),
            DownloadEngineOrder = ReadDownloadEngineOrder(snapshotObj),
            SyncedLyrics = ReadBool(snapshotObj, "SyncedLyrics", "syncedLyrics"),
            SaveLyrics = ReadBool(snapshotObj, "SaveLyrics", "saveLyrics"),
            LrcType = ReadString(snapshotObj, "LrcType", "lrcType"),
            LrcFormat = ReadString(snapshotObj, "LrcFormat", "lrcFormat"),
            LyricsTypeOrder = ReadString(snapshotObj, "LyricsTypeOrder", "lyricsTypeOrder"),
            SynthesizeLrcFromTtml = ReadBool(snapshotObj, "SynthesizeLrcFromTtml", "synthesizeLrcFromTtml"),
            SynthesizeTtmlFromLrc = ReadBool(snapshotObj, "SynthesizeTtmlFromLrc", "synthesizeTtmlFromLrc"),
            PreferEnhancedLrc = ReadBool(snapshotObj, "PreferEnhancedLrc", "preferEnhancedLrc"),
            LrcTimingPreference = ReadString(snapshotObj, "LrcTimingPreference", "lrcTimingPreference"),
            LyricsFallbackEnabled = ReadBool(snapshotObj, "LyricsFallbackEnabled", "lyricsFallbackEnabled"),
            LyricsFallbackOrder = ReadString(snapshotObj, "LyricsFallbackOrder", "lyricsFallbackOrder")
        };

        return snapshot.HasValues ? snapshot : null;
    }

    private static DownloadEngineOrderSettings? ReadDownloadEngineOrder(JsonObject obj)
    {
        var node = obj[nameof(DownloadEngineOrder)] ?? obj["downloadEngineOrder"];
        if (node == null)
        {
            return null;
        }

        try
        {
            return node.Deserialize<DownloadEngineOrderSettings>();
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            return null;
        }
    }

    private static MultiQualityDownloadSettings? ReadMultiQuality(JsonObject obj)
    {
        var node = obj[nameof(MultiQuality)] ?? obj["multiQuality"];
        if (node == null)
        {
            return null;
        }

        try
        {
            return node.Deserialize<MultiQualityDownloadSettings>();
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            return null;
        }
    }

    private static DownloadEngineOrderSettings CloneDownloadEngineOrder(DownloadEngineOrderSettings? settings)
    {
        return DownloadSourceOrder.NormalizeDownloadEngineOrderSettings(settings);
    }

    private static MultiQualityDownloadSettings? CloneMultiQuality(MultiQualityDownloadSettings? settings)
    {
        if (settings == null)
        {
            return null;
        }

        return new MultiQualityDownloadSettings
        {
            Enabled = settings.Enabled,
            SecondaryEnabled = settings.SecondaryEnabled,
            PrimaryDestinationFolderId = settings.PrimaryDestinationFolderId,
            SecondaryDestinationFolderId = settings.SecondaryDestinationFolderId,
            AtmosEngine = settings.AtmosEngine,
            AtmosFallbackEnabled = settings.AtmosFallbackEnabled
        };
    }

    private static string? ReadString(JsonObject obj, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (obj[key] is not JsonNode node)
            {
                continue;
            }

            var value = NormalizeString(node.ToString());
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    private static int? ReadInt(JsonObject obj, params string[] keys)
    {
        foreach (var raw in keys.Select(key => ReadString(obj, key)))
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            if (int.TryParse(raw, out var value))
            {
                return value;
            }
        }

        return null;
    }

    private static bool? ReadBool(JsonObject obj, params string[] keys)
    {
        foreach (var raw in keys.Select(key => ReadString(obj, key)))
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            if (bool.TryParse(raw, out var value))
            {
                return value;
            }
        }

        return null;
    }

    private static string? NormalizeString(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
