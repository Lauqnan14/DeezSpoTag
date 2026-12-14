namespace DeezSpoTag.Services.Genre;

using DeezSpoTag.Core.Utils;

/// <summary>
/// Which point in the AutoTag workflow a file snapshot was taken at.
/// </summary>
public enum GenreSnapshotStage
{
    /// <summary>The file's own tags, read before the first AutoTag platform ran.</summary>
    PreAutoTag,

    /// <summary>The file's tags after the AutoTag platforms wrote theirs.</summary>
    PostAutoTag,

    /// <summary>Evidence captured by the removed provider-based implementation.</summary>
    Legacy
}

public enum PersonalGenreTaxonKind
{
    Genre,
    Style,
    /// <summary>
    /// Legacy storage value. Musical sub-genre is <see cref="Style"/>. This member
    /// remains so older JSON and database rows still deserialize. New
    /// classification does not emit it.
    /// </summary>
    Substyle,
    Context,
    Scene,
    Language,
    /// <summary>
    /// Affective mood (the MOOD/TMOO tag). Appended after the legacy values so
    /// stored integers keep their meaning. Mood is its own dimension beside
    /// Genre and Style; a word that is both a Style and a Mood is resolved by
    /// the saved overlap preference, never by lookup order.
    /// </summary>
    Mood
}

/// <summary>
/// Where a semantic observation came from within the AutoTag workflow.
///
/// This is a workflow position, not a metadata-provider identity. The resolver
/// has no opinion about which service produced a value; the only thing it can
/// legitimately know is whether the value was present before AutoTag ran or
/// appeared because AutoTag wrote it.
/// </summary>
public enum GenreObservationOrigin
{
    /// <summary>Read from the audio file after the AutoTag platforms wrote their tags.</summary>
    PostPlatform,

    /// <summary>
    /// Present in the pre-AutoTag semantic snapshot and not replaced by any
    /// platform. It is carried forward so a personal value is never erased just
    /// because the taxonomy does not know it.
    /// </summary>
    PreservedOriginal
}

/// <summary>
/// One taxonomy term.
///
/// <para>
/// <paramref name="Regions"/> is organizational metadata only: it says which regional
/// vocabulary views this term belongs to, using the slugs in
/// <see cref="PersonalGenreRegions"/>. It never gates resolution. A null or empty
/// collection means the term is unscoped, which is how every universal genre
/// (Pop, Rock, Hip-Hop) is expressed and how every pre-region custom term keeps
/// working unchanged.
/// </para>
/// <para>
/// Region membership is many-to-many on purpose. A term such as Rai belongs to both
/// Africa and MENA, because those groupings overlap; giving it one owner would either
/// duplicate the canonical term or force a false choice. Universal terms are not
/// duplicated per region, so the same <c>hip-hop</c> entry is visible from several
/// region views while remaining exactly one taxonomy entry.
/// </para>
/// </summary>
public sealed record PersonalGenreTaxon(
    string Id,
    string Name,
    PersonalGenreTaxonKind Kind,
    IReadOnlyList<string>? ParentIds = null,
    bool ContextOnly = false,
    IReadOnlyList<string>? Aliases = null,
    IReadOnlyList<string>? Regions = null);

/// <summary>
/// One semantic value Genre Intelligence actually read out of an audio file tag.
///
/// An observation records what was in the file, in which field, and in which
/// order. It carries no provider identity, no weight and no authority: the file
/// is the source of truth for this stage, so there is nothing to weigh it
/// against.
///
/// <para>
/// <paramref name="RawValue"/> is the spelling the cleanup engine classifies. Once
/// the shared normalization preferences have run, that is the spelling the user's
/// configuration produces, and <paramref name="OriginalValue"/> is what the file
/// actually held. Keeping both is what lets a run say "the file said Hip Hop, the
/// saved preference writes Hip-Hop" instead of losing one of the two facts.
/// </para>
/// </summary>
public sealed record GenreTagObservation(
    string RawValue,
    PersonalGenreTaxonKind InputField,
    int Order = 0,
    GenreObservationOrigin Origin = GenreObservationOrigin.PostPlatform)
{
    /// <summary>
    /// The value as it was found in the file, before the shared normalization
    /// preferences ran. Null means no normalization changed it, so
    /// <see cref="RawValue"/> is both the original and the current spelling.
    /// </summary>
    public string? OriginalValue { get; init; }

    /// <summary>The user explicitly asked for this value to be kept as one literal tag.</summary>
    public bool KeepCombined { get; init; }

    /// <summary>
    /// Whether the shared normalization preferences changed this value's spelling.
    /// </summary>
    public bool WasNormalized
        => OriginalValue is not null
           && !string.Equals(OriginalValue, RawValue, StringComparison.Ordinal);

    /// <summary>
    /// The physical tag this value was read from, such as STYLE or SUBGENRE.
    /// Null means the semantic <see cref="InputField"/> is the only location known.
    /// Style and sub-genre names are storage locations for one musical dimension.
    /// </summary>
    public string? PhysicalTag { get; init; }
}

/// <summary>
/// The semantic state of one audio file as read from its tags, before any
/// resolution or rewrite happened.
/// </summary>
public sealed record GenreSemanticSnapshot(
    IReadOnlyList<GenreTagObservation> Observations,
    DateTimeOffset ReadAtUtc);

/// <summary>
/// Optional geographic context for disambiguating a value that is already in
/// the file. Genre Intelligence never creates a term from this: a location can
/// support a value the file already contains and nothing more.
/// </summary>
public sealed record GenreArtistLocationContext(
    string? Country,
    string? Region,
    string? City,
    bool IsMainArtist = true);

public enum PersonalGenreMappingAction
{
    Map,
    ContextOnly,
    Ignore,
    Ambiguous
}

/// <summary>
/// How one value found in a file should be interpreted. Matching is scoped to
/// the file field the value was read from, not to a metadata provider.
/// </summary>
public sealed record PersonalGenreMapping(
    long Id,
    string MatchValue,
    string TargetTaxonId,
    PersonalGenreTaxonKind? InputField = null,
    int Priority = 100,
    bool Enabled = true,
    PersonalGenreMappingAction Action = PersonalGenreMappingAction.Map);

/// <summary>
/// An explicit user instruction about one observed value. Rules outrank
/// provider-equivalent mappings and built-in taxonomy matching.
/// </summary>
public sealed record PersonalGenreRule(
    long Id,
    string MatchValue,
    string TargetTaxonId,
    PersonalGenreTaxonKind? InputField = null,
    int Priority = 1000,
    bool Enabled = true);

/// <summary>
/// One Style Construction decision: what to do when a value is observed in a
/// file field.
/// </summary>
/// <remarks>
/// This is the unified storage shape for what used to be two tables. A tag
/// mapping and a user rule are the same kind of instruction — "when this value
/// appears here, decide this about it" — so they are one row here with an
/// explicit <see cref="Action"/> and <see cref="Priority"/>. The action numbers
/// are the existing <see cref="PersonalGenreMappingAction"/> values; no new
/// action vocabulary is introduced.
///
/// <para>
/// <see cref="Origin"/> is decision strength: "mapping" is an interpretation and
/// "rule" is an explicit override. Rules outrank interpretations at any priority,
/// preserving the old Tag Mappings and User Rules precedence after the merge.
/// The compatibility endpoints use it to keep showing their original rows.
/// </para>
/// </remarks>
public sealed record PersonalGenreDecision(
    long Id,
    string SourceValue,
    string? TargetTaxonId = null,
    PersonalGenreTaxonKind? InputField = null,
    int Priority = 100,
    bool Enabled = true,
    PersonalGenreMappingAction Action = PersonalGenreMappingAction.Map,
    string Origin = "mapping");

public sealed record PersonalGenreLock(
    long TrackId,
    string TaxonId,
    bool Enabled = true,
    DateTimeOffset? UpdatedAtUtc = null,
    string? ScopeType = null,
    long? ScopeId = null);

public sealed record PersonalGenreScopedLock(
    string ScopeType,
    long ScopeId,
    string TaxonId,
    bool Enabled = true,
    DateTimeOffset? UpdatedAtUtc = null);

public sealed record PersonalGenreTrackScope(
    long TrackId,
    long AlbumId,
    long ArtistId);

/// <summary>
/// Aggregated per-track genre/style/mood counts for discovery surfaces.
/// Kind is one of "genre", "style" or "mood"; the representative fields
/// describe one track carrying the taxon (for artwork/context display).
/// </summary>
public sealed record PersonalGenreTaxonCount(
    string Kind,
    string Name,
    int TrackCount,
    long ArtistId,
    string? ArtistName,
    long AlbumId,
    string? AlbumTitle,
    string? CoverPath);

/// <summary>
/// One user-defined spelling preference: a value the file may contain, and the
/// form the user wants instead.
///
/// This is deliberately not a taxonomy alias. A taxonomy alias is part of the
/// term's definition and is fixed once the term exists; a normalization rule is an
/// editable preference about how the user's files are written, and has to stay
/// editable for as long as the user can edit it.
/// </summary>
public sealed record PersonalGenreAliasRule(
    string Alias,
    string Canonical,
    bool Enabled = true);

/// <summary>
/// A user's edit of one existing term. The id stays. A null list means that
/// part was not edited. <see cref="MergedInto"/> hides this term and keeps its
/// name as an alias of the target.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Kind"/> lets a user reclassify a term, most commonly to move a Genre
/// to Style or back. It is an override of the vocabulary, not of the field a value
/// arrived in, so the effective catalog and every consumer of it see the new kind.
/// </para>
/// <para>
/// <see cref="Research"/> is a display override for the research notes. Research is
/// shipped read-only data; storing an override in the user's preferences keeps that
/// source intact while letting the user correct what the vocabulary page shows.
/// </para>
/// <para>
/// <see cref="OriginalName"/> is the spelling written to files. Renaming a term
/// preserves its previous name as an alias, so every existing variant continues to
/// resolve to the same identity and is written with the updated original name.
/// </para>
/// </remarks>
public sealed record PersonalGenreTermEdit(
    string TaxonId,
    string? OriginalName = null,
    IReadOnlyList<string>? Aliases = null,
    IReadOnlyList<string>? ParentIds = null,
    string? MergedInto = null,
    PersonalGenreTaxonKind? Kind = null,
    PersonalGenreResearchEdit? Research = null,
    // Set only when the name was generated by a migration from an alias rule.
    // An independently chosen name keeps this null and is never reverted.
    string? GeneratedFromRule = null,
    // The exact generated name, which may differ from the rule canonical when a
    // shared spelling rewrote part of a compound term.
    string? GeneratedName = null);

/// <summary>
/// A user's override of the research notes shown for one term.
/// </summary>
/// <remarks>
/// A null field means "keep the shipped value"; an empty string or an empty list
/// clears it. Locations are stored as display names rather than slugs: the notes
/// are a user-facing annotation, and inventing a geography slug would pretend a
/// precision the user did not supply. The editor renders them exactly as written.
/// </remarks>
public sealed record PersonalGenreResearchEdit(
    string? Status = null,
    string? Label = null,
    string? Era = null,
    IReadOnlyList<string>? RegionTokens = null,
    IReadOnlyList<string>? Places = null,
    IReadOnlyList<string>? Countries = null,
    IReadOnlyList<string>? Labels = null);

/// <summary>
/// One shared spelling. <see cref="Key"/> is the lookup key of the word, such as
/// hiphop. <see cref="Spelling"/> is what should be written wherever that word
/// appears. It does not merge the terms that contain the word.
/// </summary>
/// <summary>
/// A shared spelling. <paramref name="GeneratedFromRule"/> marks a convention
/// derived from an alias rule; an independent choice leaves it null and is never
/// removed when that rule is disabled or deleted.
/// </summary>
public sealed record PersonalGenreSpellingConvention(
    string Key,
    string Spelling,
    string? GeneratedFromRule = null);

/// <summary>
/// One value the vocabulary editor may select. <see cref="Slug"/> is the stored
/// identity and <see cref="Name"/> is what the user reads.
/// </summary>
public sealed record PersonalGenreVocabularyOption(string Slug, string Name);

/// <summary>
/// User-created values that extend the app's closed vocabularies. Shipped values
/// stay read-only in their own catalogs; these are additive overrides stored with
/// the rest of the user's Genre Intelligence preferences.
/// </summary>
public sealed record PersonalGenreControlledVocabulary(
    IReadOnlyList<PersonalGenreVocabularyOption>? Labels = null,
    IReadOnlyList<PersonalGenreVocabularyOption>? Eras = null,
    IReadOnlyList<PersonalGenreVocabularyOption>? Regions = null,
    IReadOnlyList<PersonalGenreVocabularyOption>? Places = null,
    IReadOnlyList<PersonalGenreVocabularyOption>? Countries = null);

/// <summary>
/// A user's explicit decision that one value is another genre. Unlike a spelling
/// alias, this may cross taxonomy identities: Rap can be written as HipHop and
/// Rhythm &amp; Blues as R&amp;B. An explicit preference is what permits the
/// rename that the normalizer otherwise refuses.
/// </summary>
/// <remarks>
/// <see cref="WrittenSpelling"/> is retained for compatibility with saved rules.
/// The target term's effective Original name is authoritative when a catalog is
/// available, so renaming the target updates every consolidation that points to it.
/// </remarks>
public sealed record PersonalGenreConsolidation(
    string SourceValue,
    string TargetTaxonId,
    string WrittenSpelling,
    bool Enabled = true,
    bool PreserveWrittenSpelling = false);

/// <summary>
/// A spelling or composite value observed in the user's files for a genre they
/// opted into learning. Candidates are proposed only; nothing is applied until
/// the user accepts it, which then writes a taxonomy alias on the target term.
/// </summary>
public sealed record PersonalGenreLearnedVariant(
    string RawValue,
    string TargetTaxonId,
    int Occurrences = 1,
    IReadOnlyList<string>? Fields = null,
    DateTimeOffset? FirstSeenUtc = null,
    DateTimeOffset? LastSeenUtc = null,
    string Status = "pending");

/// <summary>An approved split of one combined value into multiple genres.</summary>
public sealed record PersonalGenreSplitRule(
    string SourceValue,
    IReadOnlyList<string> Parts,
    bool Enabled = true,
    bool KeepCombined = false);

/// <summary>
/// A combined value found in the user's files. Separator variants share one
/// signature, so Soul &amp; Funk, Soul and Funk and Soul/Funk are one proposal.
/// </summary>
public sealed record PersonalGenreCompositeProposal(
    string Signature,
    string RawValue,
    IReadOnlyList<string> Parts,
    int Occurrences = 1,
    IReadOnlyList<string>? Fields = null,
    DateTimeOffset? FirstSeenUtc = null,
    DateTimeOffset? LastSeenUtc = null,
    string Status = "pending",
    IReadOnlyList<string>? SourceValues = null,
    // Additive discriminator. Older rows read as combined. Unknown proposals carry
    // no split parts and use a separate signature prefix so they cannot collide.
    string Kind = "combined",
    // Recorded once the user approves a split. A null value means an older row or
    // a proposal decided with a whole-term action; it is never read as "no parts".
    IReadOnlyList<PersonalGenreComponentDecision>? ComponentDecisions = null)
{
    public const string CombinedKind = "combined";
    public const string UnknownKind = "unknown";
    public const string BlockedStatus = "blocked";
}

/// <summary>One component shown for an independent split decision.</summary>
/// <param name="Raw">The component exactly as it appeared inside the observed value.</param>
/// <param name="TaxonId">Recognised taxonomy id, or null when unresolved.</param>
/// <param name="Name">Canonical Original name when a taxonomy identity matched.</param>
/// <param name="Kind">Genre or Style when a taxonomy identity matched.</param>
/// <param name="MatchedBy">How the identity matched, for the review's provenance text.</param>
/// <param name="Atomic">
/// True when the component itself contains a configured separator but is one known
/// term (R&amp;B): the separator belongs to the name and is not a split point.
/// </param>
/// <param name="Blocked">
/// True when the component's expanded blocklist identity matches, whether or not
/// it also resolves to a taxonomy term. Blocked wins over identity at write time.
/// </param>
public sealed record PersonalGenreReviewComponent(
    string Raw,
    string? TaxonId,
    string? Name,
    string? Kind,
    string? MatchedBy,
    bool Atomic,
    bool Blocked = false)
{
    public bool Resolved => !string.IsNullOrWhiteSpace(TaxonId);
}

/// <summary>A server-computed review of one pending proposal.</summary>
public sealed record PersonalGenreSplitReview(
    string Signature,
    string RawValue,
    IReadOnlyList<PersonalGenreReviewComponent> Components,
    bool SplitSuggested);

/// <summary>
/// The outcome chosen for one component of an approved split. Every component in
/// the review must have exactly one decision; a missing one is an error, never an
/// implicit drop.
/// </summary>
public sealed record PersonalGenreComponentDecision(
    string Raw,
    string Action,
    string? TargetTaxonId = null,
    string? Name = null,
    string? Kind = null,
    IReadOnlyList<string>? ParentIds = null,
    IReadOnlyList<string>? Aliases = null,
    IReadOnlyList<string>? Regions = null)
{
    public const string UseIdentity = "identity";
    public const string Map = "map";
    public const string Add = "add";
    public const string Block = "block";
    /// <summary>Auto-split only: the piece is written exactly as found and
    /// remains flagged as its own unknown proposal.</summary>
    public const string Preserve = "preserve";
}

/// <summary>The outcome of applying Auto-Split to one pending proposal.</summary>
public sealed record PersonalGenreAutoSplitOutcome(
    bool Applied,
    bool HasUnknownPieces,
    IReadOnlyList<string> UnknownPieces,
    IReadOnlyList<string> Parts);

/// <summary>
/// Shared Genre Intelligence configuration.
///
/// The three normalization fields are owned here rather than in the general
/// application settings. They are applied before classification, as a spelling
/// step, so moving their ownership does not change what they mean to any
/// consumer.
/// </summary>
public sealed record PersonalGenreSettings(
    bool Enabled = true,
    // Retired stored value. Older profiles and the database column still carry
    // it. Nothing in cleanup, preview, or file writing reads it to drop or hide
    // genres. Do not apply it as a display cap or a cleanup cap.
    int MaxGenres = 3,
    bool PreserveUnmappedTags = true,
    bool IncludeParentGenres = false,
    bool NormalizeGenreTags = false,
    IReadOnlyList<PersonalGenreAliasRule>? GenreTagAliasRules = null,
    IReadOnlyList<string>? GenreTagBlockList = null,
    IReadOnlyList<PersonalGenreTermEdit>? TermEdits = null,
    IReadOnlyList<PersonalGenreSpellingConvention>? SpellingConventions = null,
    PersonalGenreControlledVocabulary? ControlledVocabulary = null,
    bool AdvancedCompositeNormalization = false,
    IReadOnlyList<PersonalGenreSplitRule>? SplitRules = null,
    IReadOnlyList<PersonalGenreConsolidation>? Consolidations = null,
    // NULL means "never configured": the shipped split characters stay in force.
    // An explicit list may add ":" to offer a review for values such as
    // "World Music: Afro Beat". Only single-character entries are accepted.
    IReadOnlyList<string>? CompositeSeparators = null,
    // Shared learning preference, like AdvancedCompositeNormalization. Off by
    // default so an update changes nothing for existing users until they opt in.
    bool AutoSplitKnownTags = false,
    // What happens to an untyped value that is genuinely both a Style and a
    // Mood: "review" flags it for a decision, "both" writes it to each enabled
    // field. Review is the safe shipped default; a saved per-term decision
    // always outranks this preference.
    string MoodStyleOverlapBehavior = "review")
{
    /// <summary>
    /// The effective alias rules, falling back to the shipped defaults when a user
    /// has never configured any. Kept as a property so a record comparison does
    /// not see null and an empty list as different intents.
    /// </summary>
    public IReadOnlyList<PersonalGenreAliasRule> EffectiveAliasRules
        => GenreTagAliasRules ?? DefaultAliasRules;

    /// <summary>
    /// A null list means "never configured" and gets the shipped defaults. An
    /// explicit list wins, so a user can remove even a default value.
    /// </summary>
    public IReadOnlyList<string> EffectiveBlockList
        => GenreTagBlockList ?? GenreTagAliasNormalizer.DefaultBlockedGenres;

    /// <summary>The separators offered for split review, as single characters.</summary>
    public IReadOnlyList<string> EffectiveCompositeSeparators
        => CompositeSeparators ?? DefaultCompositeSeparators;

    public const string MoodStyleOverlapReview = "review";
    public const string MoodStyleOverlapBoth = "both";

    /// <summary>
    /// The normalized Mood/Style overlap preference. Anything unrecognized is
    /// treated as Review, so a damaged stored value can never silently turn on
    /// double-writing.
    /// </summary>
    public string EffectiveMoodStyleOverlapBehavior
        => string.Equals((MoodStyleOverlapBehavior ?? string.Empty).Trim(), MoodStyleOverlapBoth, StringComparison.OrdinalIgnoreCase)
            ? MoodStyleOverlapBoth
            : MoodStyleOverlapReview;

    /// <summary>The shipped separators. Colon is opt-in, never a hidden default.</summary>
    public static IReadOnlyList<string> DefaultCompositeSeparators { get; } = ["/", "\\", "&"];

    /// <summary>Only these characters can ever open a split review.</summary>
    public static IReadOnlySet<string> AllowedCompositeSeparators { get; } =
        new HashSet<string>(["/", "\\", "&", ":"], StringComparer.Ordinal);

    /// <summary>
    /// Preference columns whose stored JSON could not be read. Corruption must be
    /// reported instead of being silently treated as an intentional empty list.
    /// </summary>
    public IReadOnlyList<string> DataIssues { get; init; } = [];

    /// <summary>
    /// True when the reported issues were recovered from previously loaded
    /// preferences. False on a cold start means only defaults are available.
    /// </summary>
    public bool DataIssuesRecoveredFromLastGood { get; init; }

    /// <summary>
    /// The aliases DeezSpoTag ships with. They are the values a user starts from,
    /// not a floor: a user who edits the list is expected to see their own values
    /// back, so an explicitly emptied list stays empty.
    /// </summary>
    public static IReadOnlyList<PersonalGenreAliasRule> DefaultAliasRules { get; } =
    [
        new("Afro-Pop", "Afropop"),
        new("Afro Pop", "Afropop"),
        new("Hip-Hop", "HipHop"),
        new("Hip Hop", "HipHop")
    ];
}

/// <summary>
/// One taxon Genre Intelligence decided about, together with the file fields it
/// was observed in. <see cref="OriginFields"/> is what makes a field correction
/// legible: a value read from GENRE that resolves to a Style shows up as Genre
/// in its origin fields and Style in its kind.
/// </summary>
public sealed record PersonalGenreClassification(
    string TaxonId,
    string Name,
    PersonalGenreTaxonKind Kind,
    IReadOnlyList<PersonalGenreTaxonKind> OriginFields,
    bool UserLocked = false,
    string Status = "suggested");

/// <summary>
/// A value found in the file that the taxonomy does not (yet) know, kept intact
/// so it is written back to the field it came from.
///
/// This is deliberately not a taxon. It is not classified, it does not compete
/// for the genre slots and it carries no confidence. It exists so the user can
/// see it and then create a custom taxon, an alias, a mapping or a rule for it.
/// </summary>
public sealed record PreservedTagValue(
    string Value,
    PersonalGenreTaxonKind InputField,
    int Order,
    GenreObservationOrigin Origin,
    string? PhysicalTag = null);

/// <summary>
/// Why one value found in a file ended up where it did.
/// </summary>
/// <param name="ObservationIndex">Position in the file's own field ordering.</param>
/// <param name="RawValue">
/// The value exactly as the file held it. This deliberately keeps its original
/// meaning so history written before normalization ran stays readable.
/// </param>
/// <param name="InputField">The file field it was read from.</param>
/// <param name="Outcome">
/// The outcome as a stable token, e.g. <c>canonical_match</c>, <c>alias_match</c>,
/// <c>preserved_unmapped</c>, <c>blocked</c>.
/// </param>
/// <param name="TaxonId">The taxonomy term it resolved to, when it resolved to one.</param>
/// <param name="Reason">A human-readable explanation of the outcome.</param>
/// <param name="NormalizedValue">
/// The spelling the shared Genre Normalization preferences produced from
/// <paramref name="RawValue"/>, when they changed it. Null when they did not.
/// </param>
/// <param name="CanonicalValue">
/// The canonical term name the value was recognised as. Null when the value was
/// not recognised, or when it was deliberately not classified.
/// </param>
public sealed record PersonalGenreEvidenceDecision(
    int ObservationIndex,
    string RawValue,
    PersonalGenreTaxonKind InputField,
    string Outcome,
    string? TaxonId,
    string Reason,
    string? NormalizedValue = null,
    string? CanonicalValue = null);

public sealed record PersonalGenreResolution(
    string? PrimaryGenre,
    IReadOnlyList<string> Genres,
    IReadOnlyList<string> Styles,
    IReadOnlyList<string> Substyles,
    IReadOnlyList<string> Contexts,
    IReadOnlyList<string> Scenes,
    IReadOnlyList<string> Languages,
    IReadOnlyList<PreservedTagValue> Preserved,
    IReadOnlyList<PersonalGenreClassification> Classifications,
    IReadOnlyList<PersonalGenreEvidenceDecision> Decisions,
    IReadOnlyList<string> AppliedRuleIds,
    IReadOnlyList<GenreTagObservation> Observations,
    string ResolverVersion)
{
    /// <summary>
    /// The resolved Mood dimension. An init property rather than a positional
    /// parameter so resolutions persisted before Mood existed still deserialize
    /// with an empty list instead of failing to construct.
    /// </summary>
    public IReadOnlyList<string> Moods { get; init; } = [];
}

public sealed record PersonalGenreTrackResult(
    long TrackId,
    PersonalGenreResolution Resolution,
    DateTimeOffset ResolvedAtUtc,
    GenreSemanticSnapshot? PreAutoTagSnapshot = null,
    GenreSemanticSnapshot? PostAutoTagSnapshot = null);


public sealed record PersonalGenreConfiguration(
    int SchemaVersion,
    string TaxonomyVersion,
    DateTimeOffset ExportedAtUtc,
    PersonalGenreSettings Settings,
    IReadOnlyList<PersonalGenreTaxon> CustomTaxa,
    IReadOnlyList<PersonalGenreMapping> Mappings,
    IReadOnlyList<PersonalGenreRule> Rules,
    // Optional so an export from before decisions existed still imports. A null
    // value means "old shape: use Mappings and Rules"; an empty list means "new
    // shape with no decisions".
    IReadOnlyList<PersonalGenreDecision>? Decisions = null,
    // Optional so an older export still imports. These are the remaining
    // preference-bearing tables: without them a user's locks, learned variants
    // and composite decisions were lost when moving to another library.
    IReadOnlyList<PersonalGenreLock>? Locks = null,
    IReadOnlyList<PersonalGenreScopedLock>? ScopedLocks = null,
    IReadOnlyList<PersonalGenreLearnedVariant>? LearnedVariants = null,
    IReadOnlyList<PersonalGenreCompositeProposal>? CompositeProposals = null,
    string? LockLibraryId = null);

public sealed record PersonalGenreImportResult(
    int CustomTaxaImported,
    int MappingsImported,
    int RulesImported,
    int DuplicatesSkipped,
    int DecisionsImported = 0,
    int PreferenceRowsImported = 0,
    int LockRowsSkipped = 0);


public sealed record PersonalGenreRebuildResult(
    int Processed,
    int Resolved,
    int Skipped,
    long LastTrackId,
    bool HasMore);


public sealed record PersonalGenreResolutionHistoryItem(
    long Id,
    long TrackId,
    string? PrimaryGenre,
    string ResolverVersion,
    DateTimeOffset ResolvedAtUtc,
    int ObservationCount,
    int ClassificationCount,
    IReadOnlyList<PersonalGenreEvidenceDecision> Decisions);
