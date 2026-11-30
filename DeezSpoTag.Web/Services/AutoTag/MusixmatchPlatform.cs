namespace DeezSpoTag.Web.Services.AutoTag;

public sealed class MusixmatchPlatform : AutoTagPlatformBase
{
    public MusixmatchPlatform(IWebHostEnvironment environment) : base(environment) { }

    public override AutoTagPlatformDescriptor Describe()
    {
        var info = new PlatformInfo
        {
            Id = "musixmatch",
            Name = "Musixmatch",
            Description = "Fetch lyrics from the largest lyrics platform in the world",
            Version = "1.0.0",
            MaxThreads = 1,
            RequiresAuth = false,
            SupportedTags = new List<SupportedTag>
            {
                SupportedTag.SyncedLyrics,
                SupportedTag.UnsyncedLyrics,
                SupportedTag.TtmlLyrics
            },
            CustomOptions = new PlatformCustomOptions
            {
                Options = new List<PlatformCustomOption>
                {
                    NumberOption("duration_tolerance_seconds", "Duration tolerance (seconds)",
                        new(0, 60, 1, 10, Slider: true),
                        "Maximum difference between the file duration and a Musixmatch candidate's length for the candidate to stay eligible."),
                    NumberOption("search_page_size", "Search results per query",
                        new(1, 100, 1, 10, Slider: true),
                        "How many candidates the Musixmatch track search may return. Higher values find more matches but take longer."),
                    NumberOption("richsync_max_deviation_seconds", "Word-sync drift allowance (seconds)",
                        new(0, 60, 1, 10, Slider: true),
                        "How far word-level synchronisation may drift from the track length before Musixmatch refuses to serve it."),
                    new()
                    {
                        Id = "require_lyrics",
                        Label = "Require lyrics on Musixmatch results",
                        Tooltip = "When enabled, the Musixmatch search is restricted to recordings that have lyrics. Disable to also match recordings without lyrics.",
                        Value = new PlatformCustomOptionBoolean { Value = true }
                    },
                    new()
                    {
                        Id = "subtitle_max_deviation_seconds",
                        Label = "Line-sync drift allowance (seconds)",
                        Tooltip = "The same allowance for line-level (subtitle) synchronisation.",
                        Value = new PlatformCustomOptionNumber
                        {
                            Min = 0,
                            Max = 60,
                            Step = 1,
                            Value = 10,
                            Slider = true
                        }
                    }
                }
            }
        };

        return CreateDescriptor(info, "musixmatch.png");
    }
}