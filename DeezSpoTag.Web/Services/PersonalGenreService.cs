using System.Text.RegularExpressions;
using System.Text.Json;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Services.AutoTag;

namespace DeezSpoTag.Web.Services;

/// <summary>
/// Orchestrates Genre Intelligence around the audio file.
///
/// The file is the only semantic input. A run reads the file's own tags, asks
/// the resolver what they mean under the user's taxonomy, records both the
/// observed and the resolved state, and writes the result back. There is no
/// provider evidence, no Vibe evidence and no confidence fusion anywhere in this
/// path.
/// </summary>
public sealed class PersonalGenreService
{
    /// <summary>
    /// Bumped when the on-disk configuration shape changed.
    ///
    /// Version 1 files carried provider <c>source</c> filters; they are still
    /// imported, with any source filter dropped, because a provider name is not a
    /// file field.
    ///
    /// Version 3 adds the optional per-taxon <c>Regions</c> list. It is purely
    /// additive: a version 1 or 2 payload simply has no Regions, which is read as
    /// unscoped, so both remain importable unchanged.
    ///
    /// Version 4 adds the optional <c>Decisions</c> list. The legacy Mappings and
    /// Rules lists stay in the payload, so a version 1-3 file still imports; a
    /// version 4 file round-trips its decisions exactly.
    ///
    /// Version 5 identifies the library whose track and scope ids a lock refers
    /// to. Locks from another library are skipped instead of being attached to
    /// unrelated records.
    ///
    /// Version 6 adds the optional configured split separators on settings and
    /// the recorded per-component outcomes on composite proposals. Both lists
    /// are additive, so older exports still import unchanged.
    /// </summary>
    private const int ConfigurationSchemaVersion = 6;

    private const int SupportedConfigurationSchemaVersion = 1;

    private readonly PersonalGenreStore _store;
    private readonly LibraryRepository _repository;
    private readonly GenreNormalizationProvider? _normalizationProvider;
    private readonly ILogger<PersonalGenreService> _logger;
    private readonly ArtistLocation.ArtistLocationResolver? _artistLocations;
    private readonly DeezSpoTag.Services.Library.ArtistLocationOverrideStore? _artistLocationOverrides;
    private readonly TaggingProfileService? _taggingProfiles;
    private readonly Action? _beforeCommitFailure;
    private readonly Func<PersonalGenreStore.WriteScope, CancellationToken, Task>? _beforeRepairSave;
    private readonly SemaphoreSlim _commaListRepairGate = new(1, 1);

    public PersonalGenreService(
        PersonalGenreStore store,
        LibraryRepository repository,
        ILogger<PersonalGenreService> logger,
        GenreNormalizationProvider? normalizationProvider = null,
        ArtistLocation.ArtistLocationResolver? artistLocations = null,
        DeezSpoTag.Services.Library.ArtistLocationOverrideStore? artistLocationOverrides = null,
        TaggingProfileService? taggingProfiles = null,
        Action? beforeCommitFailure = null,
        Func<PersonalGenreStore.WriteScope, CancellationToken, Task>? beforeRepairSave = null)
    {
        _store = store;
        _repository = repository;
        _normalizationProvider = normalizationProvider;
        _logger = logger;
        _artistLocations = artistLocations;
        _artistLocationOverrides = artistLocationOverrides;
        _taggingProfiles = taggingProfiles;
        _beforeCommitFailure = beforeCommitFailure;
        _beforeRepairSave = beforeRepairSave;
    }

    public async Task<IReadOnlyList<PersonalGenreTaxon>> GetTaxonomyAsync(
        CancellationToken cancellationToken = default)
    {
        var custom = await _store.GetCustomTaxaAsync(cancellationToken);
        var settings = await _store.GetSettingsAsync(cancellationToken);
        return new PersonalGenreCatalog(custom, settings.TermEdits).Taxa;
    }

    /// <summary>
    /// The closed lists the vocabulary row editors may select from. Built from
    /// the shipped catalogs plus the user's own taxonomy and option additions.
    /// </summary>
    public async Task<GenrePickerOptions> GetVocabularyOptionsAsync(
        CancellationToken cancellationToken = default)
    {
        var custom = await _store.GetCustomTaxaAsync(cancellationToken);
        var settings = await _store.GetSettingsAsync(cancellationToken);
        var catalog = new PersonalGenreCatalog(custom, settings.TermEdits);
        return PersonalGenreOptions.Build(catalog, settings.ControlledVocabulary, settings.TermEdits);
    }

    public async Task<IReadOnlyList<PersonalGenreCompositeProposal>> GetCompositeProposalsAsync(
        string? status = null,
        CancellationToken cancellationToken = default)
    {
        // Flagged Tags are a live view of what the taxonomy does not yet know.
        // Reconcile first so a term the vocabulary has since learned (added,
        // mapped, blocked, or shipped by an update) never lingers as pending.
        await ReconcilePendingProposalsAsync(cancellationToken);
        return await _store.GetCompositeProposalsAsync(status, cancellationToken);
    }

    /// <summary>
    /// Closes pending proposals the current taxonomy, preferences and saved
    /// decisions already settle: a now-known Genre/Style/Mood term closes as
    /// accepted, a now-blocked term as blocked. A genuine Mood/Style overlap
    /// stays pending in Review mode and closes in Both mode. Unknown and
    /// combined values the taxonomy still cannot settle stay pending.
    /// Best-effort bookkeeping: a failure here never fails the caller.
    /// </summary>
    internal async Task ReconcilePendingProposalsAsync(
        CancellationToken cancellationToken = default,
        PersonalGenreStore.WriteScope? scope = null)
    {
        try
        {
            var pending = await _store.GetCompositeProposalsAsync("pending", cancellationToken, scope);
            if (pending.Count == 0)
            {
                return;
            }

            var settings = await _store.GetSettingsAsync(cancellationToken, scope);
            var catalog = new PersonalGenreCatalog(
                await _store.GetCustomTaxaAsync(cancellationToken, scope), settings.TermEdits);
            var normalization = GenreNormalizationSnapshot.Create(settings, catalog);
            var blockedKeys = normalization.BlockList
                .Select(GenreTagAliasNormalizer.ToLookupKey)
                .Where(key => key.Length > 0)
                .ToHashSet(StringComparer.Ordinal);
            var decidedKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var decision in await _store.GetDecisionsAsync(cancellationToken, scope))
            {
                if (decision.Enabled)
                {
                    var key = GenreTagAliasNormalizer.ToLookupKey(decision.SourceValue);
                    if (key.Length > 0) decidedKeys.Add(key);
                }
            }

            foreach (var rule in settings.SplitRules ?? [])
            {
                var key = GenreTagAliasNormalizer.ToLookupKey(rule.SourceValue);
                if (key.Length > 0) decidedKeys.Add(key);
            }

            foreach (var consolidation in settings.Consolidations ?? [])
            {
                if (!consolidation.Enabled) continue;
                var key = GenreTagAliasNormalizer.ToLookupKey(consolidation.SourceValue);
                if (key.Length > 0) decidedKeys.Add(key);
            }

            var writeBoth = string.Equals(
                settings.EffectiveMoodStyleOverlapBehavior,
                PersonalGenreSettings.MoodStyleOverlapBoth, StringComparison.Ordinal);

            foreach (var proposal in pending)
            {
                var raw = proposal.RawValue?.Trim() ?? string.Empty;
                var key = GenreTagAliasNormalizer.ToLookupKey(raw);
                if (key.Length == 0)
                {
                    continue;
                }

                if (blockedKeys.Contains(key))
                {
                    await _store.SetCompositeProposalStatusAsync(
                        proposal.Signature, PersonalGenreCompositeProposal.BlockedStatus, cancellationToken, scope);
                    continue;
                }

                if (decidedKeys.Contains(key))
                {
                    await _store.SetCompositeProposalStatusAsync(proposal.Signature, "accepted", cancellationToken, scope);
                    continue;
                }

                // A joined list value recorded before Mood pieces were judged
                // individually ("Love, Mellow") settles when every piece is
                // settled on its own. Blocked pieces count as settled: the
                // preprocessor drops them either way.
                var pieces = raw.Split([',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (pieces.Length > 1 && pieces.All(piece => IsSettledPiece(piece)))
                {
                    await _store.SetCompositeProposalStatusAsync(proposal.Signature, "accepted", cancellationToken, scope);
                    continue;
                }

                bool IsSettledPiece(string piece)
                {
                    var pieceKey = GenreTagAliasNormalizer.ToLookupKey(piece);
                    if (pieceKey.Length == 0 || blockedKeys.Contains(pieceKey) || decidedKeys.Contains(pieceKey))
                    {
                        return pieceKey.Length > 0;
                    }

                    var pieceCandidates = catalog.LookupLabel(piece).Candidates;
                    var pieceIsOverlap = pieceCandidates.Any(item => item.Kind == PersonalGenreTaxonKind.Style)
                        && pieceCandidates.Any(item => item.Kind == PersonalGenreTaxonKind.Mood
                            && !string.Equals(item.Id, "mood-inspirational", StringComparison.OrdinalIgnoreCase));
                    if (pieceIsOverlap)
                    {
                        return writeBoth;
                    }

                    return pieceCandidates.Count > 0
                        || GenreTermRecognizer.IsWholeValueRecognized(piece, catalog, normalization);
                }

                var candidates = catalog.LookupLabel(raw).Candidates;
                var isOverlap = candidates.Any(item => item.Kind == PersonalGenreTaxonKind.Style)
                    && candidates.Any(item => item.Kind == PersonalGenreTaxonKind.Mood
                        && !string.Equals(item.Id, "mood-inspirational", StringComparison.OrdinalIgnoreCase));
                if (isOverlap)
                {
                    if (writeBoth)
                    {
                        await _store.SetCompositeProposalStatusAsync(proposal.Signature, "accepted", cancellationToken, scope);
                    }

                    continue;
                }

                if (candidates.Count > 0
                    || GenreTermRecognizer.IsWholeValueRecognized(raw, catalog, normalization)
                    || normalization.AliasMap.ContainsKey(key)
                    || normalization.AtomicKeys.Contains(key))
                {
                    await _store.SetCompositeProposalStatusAsync(proposal.Signature, "accepted", cancellationToken, scope);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not reconcile pending genre proposals with the current taxonomy.");
        }
    }

    /// <summary>
    /// Computes the review components for pending proposals. The analysis is always
    /// done from the stored raw value, so a previously recorded Unknown row such as
    /// World/African/Bongo-Flava becomes reviewable without rewriting old data.
    /// </summary>
    public async Task<IReadOnlyList<PersonalGenreSplitReview>> GetSplitReviewsAsync(
        IReadOnlyList<PersonalGenreCompositeProposal> proposals,
        CancellationToken cancellationToken = default)
    {
        var settings = await _store.GetSettingsAsync(cancellationToken);
        var catalog = new PersonalGenreCatalog(
            await _store.GetCustomTaxaAsync(cancellationToken), settings.TermEdits);
        var normalization = GenreNormalizationSnapshot.Create(settings, catalog);
        var separators = ConfiguredSeparators(settings);

        var reviews = new List<PersonalGenreSplitReview>(proposals.Count);
        foreach (var proposal in proposals)
        {
            var suggested = GenreCompositeDetector.TrySplitForReview(
                proposal.RawValue, catalog, normalization, separators, out var components);
            reviews.Add(new PersonalGenreSplitReview(
                proposal.Signature, proposal.RawValue, components, suggested));
        }
        return reviews;
    }

    /// <summary>
    /// Applies every component decision of an approved split in one write scope.
    /// A component that is missing, duplicated or invalid rejects the whole review;
    /// nothing is committed until all writes and the proposal outcome succeed.
    /// </summary>
    public async Task<bool> ApplySplitDecisionsAsync(
        string signature,
        IReadOnlyList<PersonalGenreComponentDecision> decisions,
        string? expectedRevision = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(signature))
        {
            return false;
        }
        if (decisions is null || decisions.Count == 0)
        {
            throw new ArgumentException("Every component needs a decision.", nameof(decisions));
        }

        await using var scope = await _store.BeginWriteScopeAsync(cancellationToken);
        if (expectedRevision is not null)
        {
            var current = await _store.GetSettingsRevisionAsync(cancellationToken, scope);
            if (!string.Equals(current, expectedRevision, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "Personal Genre settings changed in another tab or host. Reload before saving.");
            }
        }

        var proposal = (await _store.GetCompositeProposalsAsync("pending", cancellationToken, scope))
            .SingleOrDefault(item => string.Equals(item.Signature, signature, StringComparison.Ordinal));
        if (proposal is null)
        {
            return false;
        }

        var settings = await _store.GetSettingsAsync(cancellationToken, scope);
        var custom = await _store.GetCustomTaxaAsync(cancellationToken, scope);
        var catalog = new PersonalGenreCatalog(custom, settings.TermEdits);
        var normalization = GenreNormalizationSnapshot.Create(settings, catalog);
        if (!GenreCompositeDetector.TrySplitForReview(
                proposal.RawValue, catalog, normalization, ConfiguredSeparators(settings), out var components))
        {
            throw new ArgumentException("This value is no longer offered for a split review.");
        }

        var sources = (proposal.SourceValues ?? [proposal.RawValue])
            .Concat([proposal.RawValue])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        await ApplySplitComponentDecisionsAsync(
            settings, proposal.RawValue, sources, components, decisions, expectedRevision, scope, cancellationToken);

        if (!await _store.SetCompositeProposalOutcomeAsync(
                signature, "accepted", decisions, cancellationToken, scope))
        {
            return false;
        }

        _beforeCommitFailure?.Invoke();
        await scope.CommitAsync(cancellationToken);
        await RefreshNormalizationAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Read-only preview of an explicit normalization review for one saved
    /// Genre/Style taxonomy row. Nothing is written: no proposal, no preference
    /// and no taxonomy record. The returned revision is the one approval must
    /// echo back.
    /// </summary>
    public async Task<PersonalGenreTaxonNormalizationReview?> GetTaxonNormalizationReviewAsync(
        string taxonId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(taxonId))
        {
            return null;
        }

        // Settings and catalog must describe one revision. A save between the
        // reads would let the preview offer components that the approval
        // revision no longer describes, so retry a bounded number of times and
        // then reject instead of pairing mismatched reads.
        for (var attempt = 0; ; attempt++)
        {
            var (settings, revision) = await _store.GetSettingsWithRevisionAsync(cancellationToken);
            var custom = await _store.GetCustomTaxaAsync(cancellationToken);
            var confirmed = await _store.GetSettingsRevisionAsync(cancellationToken);
            if (!string.Equals(revision, confirmed, StringComparison.Ordinal))
            {
                if (attempt < 2)
                {
                    continue;
                }
                throw new InvalidOperationException(
                    "Personal Genre settings changed while the review was prepared. Reload and try again.");
            }

            var catalog = new PersonalGenreCatalog(custom, settings.TermEdits);
            if (!catalog.TryGetById(taxonId, out var source))
            {
                return null;
            }
            if (source.Kind is not (PersonalGenreTaxonKind.Genre or PersonalGenreTaxonKind.Style))
            {
                throw new ArgumentException(
                    "Only Genre and Style taxonomy rows can be normalized.", nameof(taxonId));
            }

            var normalization = GenreNormalizationSnapshot.Create(settings, catalog);
            if (!GenreCompositeDetector.TrySplitTaxonomyValueForReview(
                    source.Name, catalog, normalization, ConfiguredSeparators(settings), out var components))
            {
                throw new ArgumentException(
                    $"'{source.Name}' has no separator-bearing components that can be reviewed.");
            }

            return new PersonalGenreTaxonNormalizationReview(
                source.Id,
                new PersonalGenreSplitReview(source.Id, source.Name, components, true),
                revision ?? string.Empty);
        }
    }

    /// <summary>
    /// Approves a taxonomy normalization review in one revision-checked write.
    /// The saved row is the authority for source spelling, kind and components;
    /// the caller only supplies one decision per previewed component.
    /// </summary>
    public async Task<bool> ApplyTaxonNormalizationAsync(
        string taxonId,
        IReadOnlyList<PersonalGenreComponentDecision> decisions,
        string expectedRevision,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(taxonId))
        {
            return false;
        }
        if (decisions is null || decisions.Count == 0)
        {
            throw new ArgumentException("Every component needs a decision.", nameof(decisions));
        }
        if (string.IsNullOrWhiteSpace(expectedRevision))
        {
            throw new ArgumentException(
                "A taxonomy normalization needs the revision from its preview.", nameof(expectedRevision));
        }

        await using var scope = await _store.BeginWriteScopeAsync(cancellationToken);
        var current = await _store.GetSettingsRevisionAsync(cancellationToken, scope);
        if (!string.Equals(current, expectedRevision, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Personal Genre settings changed in another tab or host. Reload before saving.");
        }

        var settings = await _store.GetSettingsAsync(cancellationToken, scope);
        var catalog = new PersonalGenreCatalog(
            await _store.GetCustomTaxaAsync(cancellationToken, scope), settings.TermEdits);
        if (!catalog.TryGetById(taxonId, out var source))
        {
            return false;
        }
        if (source.Kind is not (PersonalGenreTaxonKind.Genre or PersonalGenreTaxonKind.Style))
        {
            throw new ArgumentException(
                "Only Genre and Style taxonomy rows can be normalized.", nameof(taxonId));
        }

        var normalization = GenreNormalizationSnapshot.Create(settings, catalog);
        if (!GenreCompositeDetector.TrySplitTaxonomyValueForReview(
                source.Name, catalog, normalization, ConfiguredSeparators(settings), out var components))
        {
            throw new ArgumentException(
                $"'{source.Name}' has no separator-bearing components that can be reviewed.");
        }

        await ApplySplitComponentDecisionsAsync(
            settings, source.Name, [source.Name], components, decisions, expectedRevision, scope, cancellationToken);

        _beforeCommitFailure?.Invoke();
        await scope.CommitAsync(cancellationToken);
        await RefreshNormalizationAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// The one validation and persistence path for an approved component review.
    /// Flagged proposals and taxonomy rows differ only in where the source and the
    /// components came from and in whether a proposal outcome is written by the
    /// caller; everything that touches the vocabulary happens here.
    /// </summary>
    private async Task ApplySplitComponentDecisionsAsync(
        PersonalGenreSettings settings,
        string aggregateSource,
        IReadOnlyList<string> sources,
        IReadOnlyList<PersonalGenreReviewComponent> components,
        IReadOnlyList<PersonalGenreComponentDecision> decisions,
        string? expectedRevision,
        PersonalGenreStore.WriteScope scope,
        CancellationToken cancellationToken)
    {
        if (decisions.Count != components.Count)
        {
            throw new ArgumentException("Every component needs exactly one decision.");
        }

        var custom = await _store.GetCustomTaxaAsync(cancellationToken, scope);
        var catalog = new PersonalGenreCatalog(custom, settings.TermEdits);
        var parts = new List<string>();
        var newTaxa = new List<PersonalGenreTaxon>();
        var newConsolidations = new List<PersonalGenreConsolidation>();
        var mappedKeys = new HashSet<string>(StringComparer.Ordinal);
        var blocked = settings.EffectiveBlockList.ToList();
        var knownBlocked = blocked.Select(GenreTagAliasNormalizer.ToLookupKey)
            .ToHashSet(StringComparer.Ordinal);

        for (var index = 0; index < components.Count; index++)
        {
            var component = components[index];
            var decision = decisions[index];
            if (!string.Equals(decision.Raw, component.Raw, StringComparison.Ordinal))
            {
                throw new ArgumentException("Component decisions must follow the observed order.");
            }

            switch (decision.Action)
            {
                case PersonalGenreComponentDecision.UseIdentity:
                    if (!component.Resolved || !catalog.TryGetById(component.TaxonId!, out var identity)
                        || identity.Kind is not (PersonalGenreTaxonKind.Genre or PersonalGenreTaxonKind.Style))
                    {
                        throw new ArgumentException("Component '" + component.Raw + "' has no recognized identity.");
                    }
                    parts.Add(identity.Name);
                    break;

                case PersonalGenreComponentDecision.Map:
                    if (string.IsNullOrWhiteSpace(decision.TargetTaxonId)
                        || !catalog.TryGetById(decision.TargetTaxonId, out var target)
                        || target.Kind is not (PersonalGenreTaxonKind.Genre or PersonalGenreTaxonKind.Style))
                    {
                        throw new ArgumentException("Component '" + component.Raw + "' has an unknown mapping target.");
                    }
                    newConsolidations.Add(new PersonalGenreConsolidation(
                        component.Raw, target.Id, target.Name));
                    mappedKeys.Add(GenreTagAliasNormalizer.ToLookupKey(component.Raw));
                    parts.Add(target.Name);
                    break;

                case PersonalGenreComponentDecision.Add:
                    var name = decision.Name?.Trim();
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        throw new ArgumentException("Added term '" + component.Raw + "' needs an Original name.");
                    }
                    if (!Enum.TryParse<PersonalGenreTaxonKind>(decision.Kind, ignoreCase: true, out var kind)
                        || kind is not (PersonalGenreTaxonKind.Genre or PersonalGenreTaxonKind.Style))
                    {
                        throw new ArgumentException("Added term '" + name + "' must be a Genre or a Style.");
                    }
                    var key = GenreTagAliasNormalizer.ToLookupKey(name);
                    var id = string.IsNullOrWhiteSpace(decision.TargetTaxonId)
                        ? "custom-" + (string.IsNullOrWhiteSpace(key) ? "term" : key)
                        : decision.TargetTaxonId.Trim();
                    if (catalog.TryGetById(id, out _)
                        || newTaxa.Any(taxon => string.Equals(taxon.Id, id, StringComparison.OrdinalIgnoreCase))
                        || custom.Any(taxon => string.Equals(taxon.Name, name, StringComparison.OrdinalIgnoreCase))
                        || newTaxa.Any(taxon => string.Equals(taxon.Name, name, StringComparison.OrdinalIgnoreCase)))
                    {
                        throw new ArgumentException("That label or ID already exists in the vocabulary.");
                    }
                    newTaxa.Add(new PersonalGenreTaxon(
                        id,
                        name,
                        kind,
                        decision.ParentIds ?? [],
                        Aliases: decision.Aliases ?? [],
                        Regions: decision.Regions ?? []));
                    parts.Add(name);
                    break;

                case PersonalGenreComponentDecision.Block:
                    var blockKey = GenreTagAliasNormalizer.ToLookupKey(component.Raw);
                    if (blockKey.Length > 0 && knownBlocked.Add(blockKey))
                    {
                        blocked.Add(component.Raw);
                    }
                    break;

                default:
                    throw new ArgumentException("Unknown component decision '" + decision.Action + "'.");
            }
        }

        foreach (var taxon in newTaxa)
        {
            await _store.UpsertCustomTaxonAsync(taxon, cancellationToken, scope);
        }

        var sourceKeys = sources.Select(GenreTagAliasNormalizer.ToLookupKey)
            .ToHashSet(StringComparer.Ordinal);
        // A stored list is not one composite: its individual tags are normalized
        // and flagged on their own. Replacing the aggregate rule with another
        // whole-list rule would recreate the defect, so only the aggregate key is
        // retired and no joined-list rule is written.
        var isStoredList = DecodeStoredListValues(aggregateSource, catalog).Count > 1;
        var retiredKeys = isStoredList
            ? new HashSet<string>(StringComparer.Ordinal)
                { GenreTagAliasNormalizer.ToLookupKey(aggregateSource) }
            : sourceKeys;
        var splitRules = (settings.SplitRules ?? [])
            .Where(rule => !retiredKeys.Contains(GenreTagAliasNormalizer.ToLookupKey(rule.SourceValue)))
            .ToList();
        // An all-blocked review records the decision but writes no split rule: an
        // empty rule would be meaningless, and no component was silently dropped.
        if (parts.Count > 0 && !isStoredList)
        {
            splitRules.AddRange(sources.Select(source =>
                new PersonalGenreSplitRule(source, parts.ToArray(), Enabled: true)));
        }

        var consolidations = (settings.Consolidations ?? [])
            .Where(item => !mappedKeys.Contains(GenreTagAliasNormalizer.ToLookupKey(item.SourceValue)))
            .Concat(newConsolidations)
            .ToArray();

        await _store.SaveSettingsAsync(
            settings with
            {
                SplitRules = splitRules,
                Consolidations = consolidations,
                GenreTagBlockList = blocked
            },
            cancellationToken, scope, expectedRevision, isInternalSave: true);
    }

    private static IReadOnlyList<char> ConfiguredSeparators(PersonalGenreSettings settings)
        => settings.EffectiveCompositeSeparators
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim()[0])
            .Where(value => PersonalGenreSettings.AllowedCompositeSeparators.Contains(value.ToString()))
            .Distinct()
            .ToArray();

    /// <summary>
    /// Approves a composite split. Every observed separator variant becomes a
    /// split rule, and a conflicting consolidation is removed so the value cannot
    /// become atomic again.
    /// </summary>
    public async Task<bool> AcceptCompositeProposalAsync(
        string signature,
        CancellationToken cancellationToken = default)
    {
        var proposal = (await _store.GetCompositeProposalsAsync("pending", cancellationToken))
            .SingleOrDefault(item => item.Signature == signature);
        if (proposal is null || proposal.Parts.Count < 2)
        {
            return false;
        }

        var settings = await _store.GetSettingsAsync(cancellationToken);
        var catalog = new PersonalGenreCatalog(
            await _store.GetCustomTaxaAsync(cancellationToken), settings.TermEdits);
        foreach (var part in proposal.Parts)
        {
            if (!catalog.TryMatch(part, out var taxon)
                || taxon.Kind is not (PersonalGenreTaxonKind.Genre or PersonalGenreTaxonKind.Style))
            {
                return false;
            }
        }

        var sources = (proposal.SourceValues ?? [proposal.RawValue])
            .Concat([proposal.RawValue])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var sourceKeys = sources.Select(GenreTagAliasNormalizer.ToLookupKey).ToHashSet(StringComparer.Ordinal);
        var splitRules = (settings.SplitRules ?? [])
            .Where(rule => !sourceKeys.Contains(GenreTagAliasNormalizer.ToLookupKey(rule.SourceValue)))
            .ToList();
        splitRules.AddRange(sources.Select(source =>
            new PersonalGenreSplitRule(source, proposal.Parts, Enabled: true)));
        var consolidations = (settings.Consolidations ?? [])
            .Where(item => !sourceKeys.Contains(GenreTagAliasNormalizer.ToLookupKey(item.SourceValue)))
            .ToList();

        return await SaveCompositeDecisionAsync(settings with
        {
            SplitRules = splitRules,
            Consolidations = consolidations
        }, signature, "accepted", cancellationToken);
    }

    public async Task<bool> KeepCompositeProposalCombinedAsync(
        string signature,
        CancellationToken cancellationToken = default)
    {
        var proposal = (await _store.GetCompositeProposalsAsync("pending", cancellationToken))
            .SingleOrDefault(item => item.Signature == signature);
        if (proposal is null || proposal.Parts.Count < 2)
        {
            return false;
        }

        var settings = await _store.GetSettingsAsync(cancellationToken);
        var sources = (proposal.SourceValues ?? [proposal.RawValue])
            .Concat([proposal.RawValue])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var sourceKeys = sources.Select(GenreTagAliasNormalizer.ToLookupKey).ToHashSet(StringComparer.Ordinal);
        return await SaveCompositeDecisionAsync(settings with
        {
            SplitRules = (settings.SplitRules ?? [])
                .Where(rule => !sourceKeys.Contains(GenreTagAliasNormalizer.ToLookupKey(rule.SourceValue)))
                .Concat(sources.Select(source => new PersonalGenreSplitRule(source, [], KeepCombined: true)))
                .ToArray(),
            Consolidations = (settings.Consolidations ?? [])
                .Where(item => !sourceKeys.Contains(GenreTagAliasNormalizer.ToLookupKey(item.SourceValue)))
                .ToArray()
        }, signature, "kept", cancellationToken);
    }

    /// <summary>
    /// Adds an observed unknown term to the user's taxonomy as a Genre, Style
    /// or Mood. The whole term becomes one taxon; no separator analysis is
    /// performed.
    /// </summary>
    public async Task<bool> AddUnknownAsTaxonAsync(
        string signature,
        PersonalGenreTaxonKind kind,
        string? expectedRevision = null,
        CancellationToken cancellationToken = default)
    {
        if (kind is not (PersonalGenreTaxonKind.Genre or PersonalGenreTaxonKind.Style or PersonalGenreTaxonKind.Mood))
        {
            throw new ArgumentException("Unknown proposal kind.", nameof(kind));
        }

        await using var scope = await _store.BeginWriteScopeAsync(cancellationToken);
        if (expectedRevision is not null)
        {
            var currentRevision = await _store.GetSettingsRevisionAsync(cancellationToken, scope);
            if (!string.Equals(currentRevision, expectedRevision, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "Personal Genre settings changed in another tab or host. Reload before saving.");
            }
        }

        var proposal = (await _store.GetCompositeProposalsAsync("pending", cancellationToken, scope))
            .SingleOrDefault(item => string.Equals(item.Signature, signature, StringComparison.Ordinal)
                && string.Equals(item.Kind, PersonalGenreCompositeProposal.UnknownKind, StringComparison.Ordinal));
        if (proposal is null)
        {
            return false;
        }

        var existing = await _store.GetCustomTaxaAsync(cancellationToken, scope);
        if (existing.Any(item => string.Equals(item.Name, proposal.RawValue, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("That label already exists in the vocabulary.");
        }

        // A shipped term of the same kind (including a seeded Mood term) is
        // already the identity for this label; creating a second one would
        // only make the lookup ambiguous.
        var catalogForCheck = new PersonalGenreCatalog(existing);
        if (catalogForCheck.LookupLabel(proposal.RawValue).Candidates
                .Any(item => item.Kind == kind))
        {
            throw new ArgumentException(
                $"That label already exists in the vocabulary as a {kind}. Use Map to existing or Both instead.");
        }

        var key = GenreTagAliasNormalizer.ToLookupKey(proposal.RawValue);
        var id = "custom-" + (string.IsNullOrWhiteSpace(key) ? "term" : key);
        var suffix = 2;
        while (existing.Any(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase)))
        {
            id = "custom-" + key + "-" + suffix++;
        }

        var taxon = new PersonalGenreTaxon(
            id,
            proposal.RawValue,
            kind,
            Aliases: (proposal.SourceValues ?? []).ToArray());
        await _store.UpsertCustomTaxonAsync(taxon, cancellationToken, scope);
        if (!await _store.SetCompositeProposalStatusAsync(signature, "accepted", cancellationToken, scope))
        {
            return false;
        }

        _beforeCommitFailure?.Invoke();
        await scope.CommitAsync(cancellationToken);
        await RefreshNormalizationAsync(cancellationToken);
        return true;
    }

    /// <summary>Maps an observed unknown term onto an existing Genre or Style.</summary>
    public async Task<bool> MapUnknownToTaxonAsync(
        string signature,
        string targetTaxonId,
        string? expectedRevision = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(targetTaxonId))
        {
            return false;
        }

        // Proposal, settings and target are all read through the same write scope so
        // a concurrent save cannot slip between validation and the decision write.
        await using var scope = await _store.BeginWriteScopeAsync(cancellationToken);
        if (expectedRevision is not null)
        {
            var currentRevision = await _store.GetSettingsRevisionAsync(cancellationToken, scope);
            if (!string.Equals(currentRevision, expectedRevision, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "Personal Genre settings changed in another tab or host. Reload before saving.");
            }
        }

        var settings = await _store.GetSettingsAsync(cancellationToken, scope);
        var proposal = (await _store.GetCompositeProposalsAsync("pending", cancellationToken, scope))
            .SingleOrDefault(item => string.Equals(item.Signature, signature, StringComparison.Ordinal)
                && string.Equals(item.Kind, PersonalGenreCompositeProposal.UnknownKind, StringComparison.Ordinal));
        if (proposal is null)
        {
            return false;
        }

        var catalog = new PersonalGenreCatalog(
            await _store.GetCustomTaxaAsync(cancellationToken, scope), settings.TermEdits);
        if (!catalog.TryGetById(targetTaxonId, out var target)
            || target.Kind is not (PersonalGenreTaxonKind.Genre or PersonalGenreTaxonKind.Style or PersonalGenreTaxonKind.Mood))
        {
            return false;
        }

        var sources = (proposal.SourceValues ?? [proposal.RawValue])
            .Concat([proposal.RawValue])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var consolidations = (settings.Consolidations ?? [])
            .Where(item => !sources.Any(source =>
                string.Equals(GenreTagAliasNormalizer.ToLookupKey(item.SourceValue),
                    GenreTagAliasNormalizer.ToLookupKey(source), StringComparison.Ordinal)))
            .ToList();
        consolidations.AddRange(sources.Select(source =>
            new PersonalGenreConsolidation(source, target.Id, target.Name)));

        await _store.SaveSettingsAsync(
            settings with { Consolidations = consolidations },
            cancellationToken, scope, expectedRevision, isInternalSave: true);
        if (!await _store.SetCompositeProposalStatusAsync(signature, "accepted", cancellationToken, scope))
        {
            return false;
        }

        _beforeCommitFailure?.Invoke();
        await scope.CommitAsync(cancellationToken);
        await RefreshNormalizationAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Records a Both decision for an observed term that is a Style and a
    /// Mood: one explicit rule decision to the Style identity and one to the
    /// Mood identity. When only one identity exists the missing one is added
    /// as a custom term first, so Both always means exactly those two writes.
    /// </summary>
    public async Task<bool> AddUnknownAsBothAsync(
        string signature,
        string? expectedRevision = null,
        CancellationToken cancellationToken = default)
    {
        await using var scope = await _store.BeginWriteScopeAsync(cancellationToken);
        if (expectedRevision is not null)
        {
            var currentRevision = await _store.GetSettingsRevisionAsync(cancellationToken, scope);
            if (!string.Equals(currentRevision, expectedRevision, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "Personal Genre settings changed in another tab or host. Reload before saving.");
            }
        }

        var proposal = (await _store.GetCompositeProposalsAsync("pending", cancellationToken, scope))
            .SingleOrDefault(item => string.Equals(item.Signature, signature, StringComparison.Ordinal)
                && string.Equals(item.Kind, PersonalGenreCompositeProposal.UnknownKind, StringComparison.Ordinal));
        if (proposal is null)
        {
            return false;
        }

        var settings = await _store.GetSettingsAsync(cancellationToken, scope);
        var custom = await _store.GetCustomTaxaAsync(cancellationToken, scope);
        var catalog = new PersonalGenreCatalog(custom, settings.TermEdits);
        var candidates = catalog.LookupLabel(proposal.RawValue).Candidates;
        var styleTarget = candidates.FirstOrDefault(item => item.Kind == PersonalGenreTaxonKind.Style);
        var moodTarget = candidates.FirstOrDefault(item => item.Kind == PersonalGenreTaxonKind.Mood);

        PersonalGenreTaxon EnsureTarget(PersonalGenreTaxon? existing, PersonalGenreTaxonKind kind, string idSuffix)
        {
            if (existing is not null)
            {
                return existing;
            }

            var key = GenreTagAliasNormalizer.ToLookupKey(proposal.RawValue);
            var id = "custom-" + (string.IsNullOrWhiteSpace(key) ? "term" : key) + idSuffix;
            var suffix = 2;
            while (catalog.TryGetById(id, out _)
                || custom.Any(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase)))
            {
                id = "custom-" + key + idSuffix + "-" + suffix++;
            }

            return new PersonalGenreTaxon(id, proposal.RawValue, kind,
                Aliases: (proposal.SourceValues ?? []).ToArray());
        }

        styleTarget = EnsureTarget(styleTarget, PersonalGenreTaxonKind.Style, "-style");
        moodTarget = EnsureTarget(moodTarget, PersonalGenreTaxonKind.Mood, "-mood");
        if (catalog.TryGetById(styleTarget.Id, out _) is false
            && custom.All(item => !string.Equals(item.Id, styleTarget.Id, StringComparison.OrdinalIgnoreCase)))
        {
            await _store.UpsertCustomTaxonAsync(styleTarget, cancellationToken, scope);
        }

        if (catalog.TryGetById(moodTarget.Id, out _) is false
            && custom.All(item => !string.Equals(item.Id, moodTarget.Id, StringComparison.OrdinalIgnoreCase)))
        {
            await _store.UpsertCustomTaxonAsync(moodTarget, cancellationToken, scope);
        }

        var sources = (proposal.SourceValues ?? [proposal.RawValue])
            .Concat([proposal.RawValue])
            .Select(value => value?.Trim())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (var source in sources)
        {
            foreach (var targetId in new[] { styleTarget.Id, moodTarget.Id })
            {
                await _store.UpsertDecisionAsync(
                    new PersonalGenreDecision(
                        0, source!, targetId, InputField: null, Priority: 1000,
                        Enabled: true, Action: PersonalGenreMappingAction.Map, Origin: "rule"),
                    cancellationToken, scope);
            }
        }

        if (!await _store.SetCompositeProposalStatusAsync(signature, "accepted", cancellationToken, scope))
        {
            return false;
        }

        _beforeCommitFailure?.Invoke();
        await scope.CommitAsync(cancellationToken);
        await RefreshNormalizationAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Blocks the observed whole term(s). A combined term blocks only its whole
    /// spelling; its individual components stay usable. The proposal is removed
    /// from pending only after the settings write and disposition commit together.
    /// </summary>
    public async Task<bool> BlockProposalAsync(
        string signature,
        string? expectedRevision = null,
        CancellationToken cancellationToken = default)
    {
        var proposal = (await _store.GetCompositeProposalsAsync("pending", cancellationToken))
            .SingleOrDefault(item => string.Equals(item.Signature, signature, StringComparison.Ordinal));
        if (proposal is null || proposal.Status != "pending")
        {
            return false;
        }

        await using var scope = await _store.BeginWriteScopeAsync(cancellationToken);
        if (expectedRevision is not null)
        {
            var current = await _store.GetSettingsRevisionAsync(cancellationToken, scope);
            if (!string.Equals(current, expectedRevision, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "Personal Genre settings changed in another tab or host. Reload before saving.");
            }
        }

        var settings = await _store.GetSettingsAsync(cancellationToken, scope);
        // EffectiveBlockList keeps shipped defaults for a never-configured (null) list and
        // keeps an explicitly empty list empty. Starting from the raw list would silently
        // drop defaults on the first Block decision.
        var blocked = settings.EffectiveBlockList.ToList();
        var knownKeys = blocked.Select(GenreTagAliasNormalizer.ToLookupKey)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var source in (proposal.SourceValues ?? [proposal.RawValue])
                     .Concat([proposal.RawValue])
                     .Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            var value = source.Trim();
            var key = GenreTagAliasNormalizer.ToLookupKey(value);
            if (key.Length > 0 && knownKeys.Add(key))
            {
                blocked.Add(value);
            }
        }

        if (!await _store.SetCompositeProposalStatusAsync(
                signature, PersonalGenreCompositeProposal.BlockedStatus, cancellationToken, scope))
        {
            return false;
        }

        await _store.SaveSettingsAsync(
            settings with { GenreTagBlockList = blocked },
            cancellationToken, scope, expectedRevision, isInternalSave: true);
        _beforeCommitFailure?.Invoke();
        await scope.CommitAsync(cancellationToken);
        await RefreshNormalizationAsync(cancellationToken);
        return true;
    }

    private async Task<bool> IsSuppressedForObservationAsync(
        string signature,
        string raw,
        GenreNormalizationSnapshot normalization,
        CancellationToken cancellationToken,
        PersonalGenreStore.WriteScope? scope = null,
        bool reopenBlocked = true)
    {
        if (!await _store.IsCompositeProposalSuppressedAsync(signature, cancellationToken, scope))
        {
            return false;
        }

        var blocked = (await _store.GetCompositeProposalsAsync("blocked", cancellationToken, scope))
            .SingleOrDefault(item => string.Equals(item.Signature, signature, StringComparison.Ordinal));
        if (blocked is null)
        {
            return true;
        }

        var key = GenreTagAliasNormalizer.ToLookupKey(raw);
        var stillBlocked = (blocked.SourceValues ?? [blocked.RawValue])
            .Concat([blocked.RawValue])
            .Any(source => normalization.BlockList.Any(entry =>
                string.Equals(GenreTagAliasNormalizer.ToLookupKey(entry),
                    GenreTagAliasNormalizer.ToLookupKey(source), StringComparison.Ordinal)));
        if (stillBlocked || key.Length == 0 || !reopenBlocked)
        {
            return true;
        }

        await _store.ReopenBlockedProposalAsync(signature, cancellationToken, scope);
        return false;
    }

    private async Task RefreshNormalizationAsync(CancellationToken cancellationToken)
    {
        if (_normalizationProvider is not null)
        {
            await _normalizationProvider.RefreshAsync(cancellationToken);
        }

        // Every taxonomy-affecting save funnels through here after commit, so
        // flagged entries settle immediately instead of lingering until the
        // next AutoTag run records proposals again.
        await ReconcilePendingProposalsAsync(cancellationToken);
    }

    private async Task<PersonalGenreCompositeProposal?> FindPendingUnknownAsync(
        string signature, CancellationToken cancellationToken)
        => (await _store.GetCompositeProposalsAsync("pending", cancellationToken))
            .SingleOrDefault(item => string.Equals(item.Signature, signature, StringComparison.Ordinal)
                && string.Equals(item.Kind, PersonalGenreCompositeProposal.UnknownKind, StringComparison.Ordinal));

    private async Task<bool> SaveCompositeDecisionAsync(
        PersonalGenreSettings settings, string signature, string status, CancellationToken cancellationToken)
    {
        await using var scope = await _store.BeginWriteScopeAsync(cancellationToken);
        if (!await _store.SetCompositeProposalStatusAsync(signature, status, cancellationToken, scope))
        {
            return false;
        }
        await _store.SaveSettingsAsync(settings, cancellationToken, scope);
        await scope.CommitAsync(cancellationToken);
        if (_normalizationProvider is not null)
        {
            await _normalizationProvider.RefreshAsync(cancellationToken);
        }
        return true;
    }

    public Task<bool> IgnoreCompositeProposalAsync(
        string signature,
        CancellationToken cancellationToken = default)
        => _store.SetCompositeProposalStatusAsync(signature, "ignored", cancellationToken);

    public Task<IReadOnlyList<PersonalGenreTaxon>> GetCustomTaxaAsync(
        CancellationToken cancellationToken = default)
        => _store.GetCustomTaxaAsync(cancellationToken);

    public async Task<PersonalGenreTaxon> UpsertCustomTaxonAsync(
        PersonalGenreTaxon taxon,
        CancellationToken cancellationToken = default)
    {
        var saved = await _store.UpsertCustomTaxonAsync(taxon, cancellationToken);
        await RefreshNormalizationAsync(cancellationToken);
        return saved;
    }

    public async Task DeleteCustomTaxonAsync(
        string taxonId,
        CancellationToken cancellationToken = default)
    {
        await _store.DeleteCustomTaxonAsync(taxonId, cancellationToken);
        await RefreshNormalizationAsync(cancellationToken);
    }

    public Task<PersonalGenreSettings> GetSettingsAsync(CancellationToken cancellationToken = default)
        => _store.GetSettingsAsync(cancellationToken);

    public Task<(PersonalGenreSettings Settings, string? Revision)> GetSettingsWithRevisionAsync(
        CancellationToken cancellationToken = default)
        => _store.GetSettingsWithRevisionAsync(cancellationToken);

    public Task<string?> GetSettingsRevisionAsync(CancellationToken cancellationToken = default)
        => _store.GetSettingsRevisionAsync(cancellationToken);

    public async Task<PersonalGenreSettings> SaveSettingsAsync(
        PersonalGenreSettings settings,
        CancellationToken cancellationToken = default,
        string? expectedRevision = null)
    {
        var saved = await _store.SaveSettingsAsync(settings, cancellationToken, null, expectedRevision);
        // The tag-writing paths read the preferences through the provider, so a
        // save has to refresh it. Otherwise a change would not reach a download or
        // a QuickTag write until the process restarted.
        if (_normalizationProvider is not null)
        {
            await _normalizationProvider.RefreshAsync(cancellationToken);
        }

        return saved;
    }

    public Task<IReadOnlyList<PersonalGenreMapping>> GetMappingsAsync(CancellationToken cancellationToken = default)
        => _store.GetMappingsAsync(cancellationToken);

    public Task<PersonalGenreMapping> UpsertMappingAsync(
        PersonalGenreMapping mapping,
        CancellationToken cancellationToken = default)
        => _store.UpsertMappingAsync(mapping, cancellationToken);

    public Task DeleteMappingAsync(long id, CancellationToken cancellationToken = default)
        => _store.DeleteMappingAsync(id, cancellationToken);

    public Task<IReadOnlyList<PersonalGenreRule>> GetRulesAsync(CancellationToken cancellationToken = default)
        => _store.GetRulesAsync(cancellationToken);

    public Task<PersonalGenreRule> UpsertRuleAsync(
        PersonalGenreRule rule,
        CancellationToken cancellationToken = default)
        => _store.UpsertRuleAsync(rule, cancellationToken);

    public Task DeleteRuleAsync(long id, CancellationToken cancellationToken = default)
        => _store.DeleteRuleAsync(id, cancellationToken);

    public Task<IReadOnlyList<PersonalGenreDecision>> GetDecisionsAsync(CancellationToken cancellationToken = default)
        => _store.GetDecisionsAsync(cancellationToken);

    public Task<PersonalGenreDecision> UpsertDecisionAsync(
        PersonalGenreDecision decision,
        CancellationToken cancellationToken = default)
        => _store.UpsertDecisionAsync(decision, cancellationToken);

    public Task DeleteDecisionAsync(long id, CancellationToken cancellationToken = default)
        => _store.DeleteDecisionAsync(id, cancellationToken);

    public async Task<PersonalGenreTrackResult?> GetTrackResultAsync(
        long trackId,
        CancellationToken cancellationToken = default)
    {
        var current = await _store.GetTrackResultAsync(trackId, cancellationToken);
        var path = await _repository.GetTrackPrimaryFilePathAsync(trackId, cancellationToken);
        var autoTag = path is null ? null : await _store.GetLatestAutoTagResultAsync(trackId, path, cancellationToken);
        return autoTag != null && (current is null || autoTag.ResolvedAtUtc > current.ResolvedAtUtc) ? autoTag : current;
    }

    public Task<IReadOnlyList<PersonalGenreLock>> GetLocksAsync(
        long trackId,
        CancellationToken cancellationToken = default)
        => _store.GetLocksAsync(trackId, cancellationToken);

    public Task<IReadOnlyList<PersonalGenreScopedLock>> GetScopedLocksAsync(
        string scopeType,
        long scopeId,
        CancellationToken cancellationToken = default)
        => _store.GetScopedLocksAsync(scopeType, scopeId, cancellationToken);

    public Task<PersonalGenreScopedLock> SaveScopedLockAsync(
        PersonalGenreScopedLock item,
        CancellationToken cancellationToken = default)
        => _store.SaveScopedLockAsync(item, cancellationToken);

    public Task DeleteScopedLockAsync(
        string scopeType,
        long scopeId,
        string taxonId,
        CancellationToken cancellationToken = default)
        => _store.DeleteScopedLockAsync(scopeType, scopeId, taxonId, cancellationToken);

    public Task<IReadOnlyList<PersonalGenreResolutionHistoryItem>> GetTrackHistoryAsync(
        long trackId,
        int limit = 20,
        CancellationToken cancellationToken = default)
        => _store.GetTrackHistoryAsync(trackId, limit, cancellationToken);

    public Task<PersonalGenreTrackScope?> GetTrackScopeAsync(
        long trackId,
        CancellationToken cancellationToken = default)
        => _store.GetTrackScopeAsync(trackId, cancellationToken);

    public async Task<PersonalGenreTrackResult?> SaveLockAndResolveAsync(
        PersonalGenreLock item,
        CancellationToken cancellationToken = default)
    {
        await _store.SaveLockAsync(item, cancellationToken);
        return await ResolveTrackAsync(item.TrackId, cancellationToken);
    }

    public async Task<PersonalGenreTrackResult?> DeleteLockAndResolveAsync(
        long trackId,
        string taxonId,
        CancellationToken cancellationToken = default)
    {
        await _store.DeleteLockAsync(trackId, taxonId, cancellationToken);
        return await ResolveTrackAsync(trackId, cancellationToken);
    }

    public async Task<PersonalGenreConfiguration> ExportConfigurationAsync(
        CancellationToken cancellationToken = default)
    {
        var lockLibraryId = await _store.GetLockLibraryIdentityAsync(cancellationToken);
        var settings = await _store.GetSettingsAsync(cancellationToken);
        var customTaxa = await _store.GetCustomTaxaAsync(cancellationToken);
        var mappings = await _store.GetMappingsAsync(cancellationToken);
        var rules = await _store.GetRulesAsync(cancellationToken);
        var decisions = await _store.GetDecisionsAsync(cancellationToken);
        var locks = await _store.GetAllLocksAsync(cancellationToken);
        var scopedLocks = await _store.GetAllScopedLocksAsync(cancellationToken);
        var learnedVariants = await _store.GetLearnedVariantsAsync(status: null, cancellationToken: cancellationToken);
        var compositeProposals = await _store.GetCompositeProposalsAsync(status: null, cancellationToken: cancellationToken);

        // Mappings and Rules are kept for readers on an older build. Decisions is
        // the authoritative list for this build; ids are cleared on export so an
        // import into another library assigns its own identities.
        return new PersonalGenreConfiguration(
            ConfigurationSchemaVersion,
            PersonalGenreTaxonomy.Version,
            DateTimeOffset.UtcNow,
            settings,
            customTaxa,
            mappings.Select(item => item with { Id = 0 }).ToArray(),
            rules.Select(item => item with { Id = 0 }).ToArray(),
            decisions.Select(item => item with { Id = 0 }).ToArray(),
            locks.ToArray(),
            scopedLocks.ToArray(),
            learnedVariants.ToArray(),
            compositeProposals.ToArray(),
            lockLibraryId);
    }

    public async Task<PersonalGenreImportResult> ImportConfigurationAsync(
        PersonalGenreConfiguration configuration,
        CancellationToken cancellationToken = default)
    {
        if (configuration.SchemaVersion is < SupportedConfigurationSchemaVersion or > ConfigurationSchemaVersion)
        {
            throw new ArgumentException(
                $"Unsupported Personal Genre configuration schema version {configuration.SchemaVersion}.",
                nameof(configuration));
        }

        var hasLocalLocks = configuration.Locks is { Count: > 0 } || configuration.ScopedLocks is { Count: > 0 };
        await using var scope = await _store.BeginWriteScopeAsync(cancellationToken);
        try
        {
        var sameLockLibrary = hasLocalLocks && await _store.IsLockLibraryAsync(configuration.LockLibraryId, scope, cancellationToken);

        var customTaxaImported = 0;
        var pendingTaxa = (configuration.CustomTaxa ?? Array.Empty<PersonalGenreTaxon>())
            .GroupBy(item => item.Id ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.Last())
            .ToList();
        var existingCustomTaxa = await _store.GetCustomTaxaAsync(cancellationToken);
        // Import has to accept the same parents the vocabulary editor accepts.
        // The 156-term built-in array omits the researched taxonomy that a user
        // can already select as a parent in the UI, so the effective catalog is
        // the authority here.
        var availableTaxonIds = PersonalGenreCatalog.Default.Taxa
            .Select(item => item.Id)
            .Concat(existingCustomTaxa.Select(item => item.Id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Parents may be declared after their children in a hand-edited file, so
        // taxa are imported in dependency order and a cycle is reported by name
        // rather than silently dropping a branch.
        while (pendingTaxa.Count > 0)
        {
            var importedThisPass = 0;
            foreach (var taxon in pendingTaxa.ToArray())
            {
                var parents = taxon.ParentIds ?? Array.Empty<string>();
                if (parents.Any(parentId => !availableTaxonIds.Contains(parentId)))
                {
                    continue;
                }

                var saved = await _store.UpsertCustomTaxonAsync(taxon, cancellationToken, scope);
                availableTaxonIds.Add(saved.Id);
                pendingTaxa.Remove(taxon);
                customTaxaImported++;
                importedThisPass++;
            }

            if (importedThisPass > 0)
            {
                continue;
            }

            var unresolved = pendingTaxa
                .SelectMany(item => item.ParentIds ?? Array.Empty<string>())
                .Where(parentId => !availableTaxonIds.Contains(parentId))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(item => item, StringComparer.OrdinalIgnoreCase);
            throw new ArgumentException(
                $"Custom taxonomy contains unresolved or cyclic parent references: {string.Join(", ", unresolved)}.",
                nameof(configuration));
        }

        // Save settings only after their referenced custom taxa exist in the same
        // transaction. A merge into a term declared in this file is valid even
        // though it could not be validated against the database before import.
        await _store.SaveSettingsAsync(configuration.Settings, cancellationToken, scope);

        var existingDecisions = (await _store.GetDecisionsAsync(cancellationToken)).ToList();
        var mappingsImported = 0;
        var rulesImported = 0;
        var decisionsImported = 0;
        var duplicatesSkipped = 0;

        if (configuration.Decisions is not null)
        {
            // New shape. Only Decisions is imported: Mappings and Rules in the
            // same file are the compatibility projection of these very rows, so
            // importing both would duplicate every instruction.
            foreach (var decision in configuration.Decisions)
            {
                if (existingDecisions.Any(existing => SameDecisionIdentity(existing, decision)))
                {
                    duplicatesSkipped++;
                    continue;
                }

                var saved = await _store.UpsertDecisionAsync(decision with { Id = 0 }, cancellationToken, scope);
                existingDecisions.Add(saved);
                decisionsImported++;
                // Keep the legacy counters meaningful for an older UI reading the
                // ***REMOVED***sult: they describe the same rows by provenance.
                if (string.Equals(saved.Origin, "rule", StringComparison.Ordinal))
                {
                    rulesImported++;
                }
                else
                {
                    mappingsImported++;
                }
            }
        }
        else
        {
            // Legacy shape. The compatibility write methods keep the original
            // origin kind, so the rows still appear in the old endpoints.
            foreach (var mapping in configuration.Mappings ?? Array.Empty<PersonalGenreMapping>())
            {
                var legacyMapping = new PersonalGenreDecision(
                    0, mapping.MatchValue, mapping.TargetTaxonId, mapping.InputField,
                    mapping.Priority, mapping.Enabled, mapping.Action, "mapping");
                if (existingDecisions.Any(existing => SameDecisionIdentity(existing, legacyMapping)))
                {
                    duplicatesSkipped++;
                    continue;
                }

                var saved = await _store.UpsertMappingAsync(mapping with { Id = 0 }, cancellationToken, scope);
                existingDecisions.Add(new PersonalGenreDecision(
                    saved.Id, saved.MatchValue, saved.TargetTaxonId, saved.InputField,
                    saved.Priority, saved.Enabled, saved.Action, "mapping"));
                mappingsImported++;
            }

            foreach (var rule in configuration.Rules ?? Array.Empty<PersonalGenreRule>())
            {
                var legacyRule = new PersonalGenreDecision(
                    0, rule.MatchValue, rule.TargetTaxonId, rule.InputField,
                    rule.Priority, rule.Enabled, PersonalGenreMappingAction.Map, "rule");
                if (existingDecisions.Any(existing => SameDecisionIdentity(existing, legacyRule)))
                {
                    duplicatesSkipped++;
                    continue;
                }

                var saved = await _store.UpsertRuleAsync(rule with { Id = 0 }, cancellationToken, scope);
                existingDecisions.Add(new PersonalGenreDecision(
                    saved.Id, saved.MatchValue, saved.TargetTaxonId, saved.InputField,
                    saved.Priority, saved.Enabled, PersonalGenreMappingAction.Map, "rule"));
                rulesImported++;
            }
        }

        // The remaining preference-bearing tables used to be left behind on
        // import. They are additive: a lock, learned variant or composite
        // decision in the file is restored without disturbing existing rows.
        var preferenceRowsImported = 0;
        var lockRowsSkipped = 0;
        foreach (var lockItem in configuration.Locks ?? [])
        {
            if (!sameLockLibrary || !await _store.LockEntityExistsAsync("track", lockItem.TrackId, scope, cancellationToken))
            {
                lockRowsSkipped++;
                continue;
            }
            await _store.SaveLockAsync(lockItem, cancellationToken, scope);
            preferenceRowsImported++;
        }
        foreach (var scopedLock in configuration.ScopedLocks ?? [])
        {
            if (!sameLockLibrary || !await _store.LockEntityExistsAsync(scopedLock.ScopeType, scopedLock.ScopeId, scope, cancellationToken))
            {
                lockRowsSkipped++;
                continue;
            }
            await _store.SaveScopedLockAsync(scopedLock, cancellationToken, scope);
            preferenceRowsImported++;
        }
        foreach (var variant in configuration.LearnedVariants ?? [])
        {
            await _store.UpsertLearnedVariantAsync(variant, cancellationToken, scope);
            preferenceRowsImported++;
        }
        foreach (var proposal in configuration.CompositeProposals ?? [])
        {
            await _store.UpsertCompositeProposalAsync(proposal, cancellationToken, scope);
            preferenceRowsImported++;
        }

        // An older export can still carry whole-list aggregate rules and
        // proposals. Run the same repair inside this import transaction so a
        // configuration imported after the startup marker cannot reintroduce
        // the defect. Import is already atomic, so no backup or marker is added.
        await ApplyCommaListRepairAsync(
            scope,
            takeBackup: false,
            invokeCommitHook: false,
            beforeSave: null,
            cancellationToken);

        // The whole import shares one transaction. Reject a graph that would break
        // every later catalog read before anything becomes durable.
        await _store.EnsureEffectiveGraphIsSafeAsync(scope, configuration.Settings.TermEdits, cancellationToken);
        await scope.CommitAsync(cancellationToken);
        // Refresh only after the commit, so the writer cache sees the whole import.
        if (_normalizationProvider is not null)
        {
            await _normalizationProvider.RefreshAsync(cancellationToken);
        }
        return new PersonalGenreImportResult(
            customTaxaImported,
            mappingsImported,
            rulesImported,
            duplicatesSkipped,
            decisionsImported,
            preferenceRowsImported,
            lockRowsSkipped);
        }
        catch
        {
            // Nothing from this import is kept when any part fails.
            await scope.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<PersonalGenreRebuildResult> RebuildBatchAsync(
        long afterTrackId,
        int batchSize,
        CancellationToken cancellationToken = default)
    {
        var pageSize = Math.Clamp(batchSize, 1, 500);
        var ids = await _store.GetResolvableTrackIdsAfterAsync(
            Math.Max(0, afterTrackId),
            pageSize + 1,
            cancellationToken);

        var hasMore = ids.Count > pageSize;
        var page = ids.Take(pageSize).ToArray();
        var resolved = 0;
        var skipped = 0;
        long lastTrackId = afterTrackId;

        foreach (var trackId in page)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lastTrackId = trackId;
            var result = await ResolveTrackAsync(trackId, cancellationToken);
            if (result is null)
            {
                skipped++;
            }
            else
            {
                resolved++;
            }
        }

        return new PersonalGenreRebuildResult(
            page.Length,
            resolved,
            skipped,
            Math.Max(0, lastTrackId),
            hasMore);
    }

    /// <summary>
    /// Re-resolves a track by reading its audio file.
    ///
    /// Nothing here consults analysis results. A track resolves from whatever its
    /// tags currently say, so a rebuilt classification always describes the file
    /// rather than a provider's opinion recorded weeks earlier.
    /// </summary>
    public async Task<PersonalGenreTrackResult?> ResolveTrackAsync(
        long trackId,
        CancellationToken cancellationToken = default)
    {
        var settings = await _store.GetSettingsAsync(cancellationToken);
        if (!settings.Enabled)
        {
            return null;
        }

        var path = await _repository.GetTrackPrimaryFilePathAsync(trackId, cancellationToken);
        if (path is null || !File.Exists(path))
        {
            return null;
        }

        var postSnapshot = await ReadFileSnapshotAsync(path, settings, cancellationToken);
        var resolution = await ResolveAndStoreAsync(
            trackId, postSnapshot, preSnapshot: null, GenreIntelligenceLocationPolicy.ProviderChain,
            cancellationToken);
        return resolution.Result;
    }

    /// <summary>
    /// Resolves one AutoTag file from its observed state.
    ///
    /// The post-AutoTag snapshot is the input. The pre-AutoTag snapshot is
    /// reconciled against it so a personal value the platforms did not replace
    /// is carried into the resolution instead of being lost when the file is
    /// rewritten.
    /// </summary>
    public async Task<GenreIntelligenceFileResolution> ResolveFileAsync(
        long? trackId,
        string filePath,
        GenreSemanticSnapshot postSnapshot,
        GenreSemanticSnapshot? preSnapshot,
        AutoTagGenreIntelligenceSettings options,
        CancellationToken cancellationToken,
        Action<string>? onFinding = null)
    {
        // An AutoTag run is the only caller allowed to resolve location through the
        // provider chain. Runtime choices override the profile, but shared taxonomy
        // edits and normalization preferences must survive that override.
        var settings = (await _store.GetSettingsAsync(cancellationToken)) with
        {
            Enabled = true,
            MaxGenres = Math.Clamp(options.MaxGenres, 1, 10),
            PreserveUnmappedTags = options.PreserveUnmappedTags,
            IncludeParentGenres = options.IncludeParentGenres
        };

        return await ResolveAndStoreAsync(
            trackId,
            postSnapshot,
            preSnapshot,
            GenreIntelligenceLocationPolicy.ProviderChain,
            cancellationToken, filePath, runSettings: settings, onFinding);
    }

    /// <summary>
    /// Reads a file's semantic tags using the same reader AutoTag writes with.
    /// </summary>
    /// <param name="stylesTagName">
    /// The physical tag the user's configuration uses for Style. AutoTag lets
    /// this be a custom name per container, so the reader has to be told which
    /// one rather than assuming.
    /// </param>
    public static GenreSemanticSnapshot ReadFileSnapshot(
        string path,
        string stylesTagName = "STYLE",
        PersonalGenreCatalog? catalog = null,
        GenreNormalizationSnapshot? normalization = null)
    {
        var extension = Path.GetExtension(path);
        using var file = TagLib.File.Create(path);
        return GenreSemanticTagIo.ReadSnapshot(file, extension, stylesTagName, catalog, normalization);
    }

    private async Task<GenreSemanticSnapshot> ReadFileSnapshotAsync(
        string path,
        PersonalGenreSettings settings,
        CancellationToken cancellationToken,
        string stylesTagName = "STYLE")
    {
        var custom = await _store.GetCustomTaxaAsync(cancellationToken);
        var catalog = new PersonalGenreCatalog(custom, settings.TermEdits);
        var normalization = await ResolveNormalizationAsync(cancellationToken);
        return ReadFileSnapshot(path, stylesTagName, catalog, normalization);
    }

    /// <summary>
    /// Obtains the artist-location evidence a caller is allowed to use.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="GenreIntelligenceLocationPolicy.ProviderChain"/> is the existing
    /// behaviour: manual override, then MusicBrainz, then Audiomack. Only an
    /// AutoTag run uses it, because that run already spends network budget on
    /// metadata for the same file.
    /// </para>
    /// <para>
    /// <see cref="GenreIntelligenceLocationPolicy.StoredOnly"/> reads just the
    /// manual override table. A preview endpoint uses it, so rendering a preview can
    /// never start an outbound request. When nothing is stored the result is empty,
    /// which costs one sentence of annotation and changes no classification: the
    /// resolver reads location only to append provenance text to a reason string.
    /// </para>
    /// </remarks>
    private async Task<GenreArtistLocationProvenance?> ResolveArtistLocationAsync(
        long? trackId,
        GenreIntelligenceLocationPolicy policy,
        CancellationToken cancellationToken,
        string? filePath = null)
    {
        if (!_repository.IsConfigured || (_artistLocations is null && _artistLocationOverrides is null))
            return null;

        if (!trackId.HasValue && !string.IsNullOrWhiteSpace(filePath))
            trackId = await _repository.GetTrackIdForFilePathAsync(filePath, cancellationToken);
        long? artistId = null;
        if (trackId.HasValue)
            artistId = await _repository.GetArtistIdForTrackAsync(trackId.Value, cancellationToken);
        else if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
        {
            using var file = TagLib.File.Create(filePath);
            var mainArtist = file.Tag.FirstPerformer;
            if (!string.IsNullOrWhiteSpace(mainArtist))
                artistId = await _repository.FindArtistIdByNameAsync(mainArtist, cancellationToken);
        }
        if (!artistId.HasValue) return null;

        if (policy == GenreIntelligenceLocationPolicy.StoredOnly)
            return await ReadStoredArtistLocationAsync(artistId.Value, cancellationToken);

        if (_artistLocations is null) return null;
        var artistName = trackId.HasValue
            ? await _repository.GetArtistNameForTrackAsync(trackId.Value, cancellationToken)
            : (await _repository.GetArtistAsync(artistId.Value, cancellationToken))?.Name;
        if (string.IsNullOrWhiteSpace(artistName)) return null;

        var location = await _artistLocations.ResolveAsync(artistId.Value, artistName, cancellationToken);
        return location is null ? null : new GenreArtistLocationProvenance(
            location.Country, location.City, location.Region, location.Source,
            location.SourceReference, location.KnownAt, location.ResolutionMethod);
    }

    /// <summary>
    /// Reads the manual override row directly, with no provider lookup.
    /// </summary>
    private async Task<GenreArtistLocationProvenance?> ReadStoredArtistLocationAsync(
        long artistId,
        CancellationToken cancellationToken)
    {
        if (_artistLocationOverrides is null) return null;
        var stored = await _artistLocationOverrides.GetAsync(artistId, cancellationToken);
        if (stored is null) return null;
        return new GenreArtistLocationProvenance(
            stored.Country,
            stored.City,
            null,
            ArtistLocation.ArtistLocationResolver.ManualSourceName,
            $"artist-location-override:{artistId}",
            stored.UpdatedAt,
            "manual-override");
    }

    /// <summary>
    /// The single place resolver inputs are assembled.
    /// </summary>
    /// <remarks>
    /// Every caller goes through here, which is what stops the AutoTag terminal
    /// stage, the cleanup preview and the Style Construction preview from each
    /// constructing a slightly different set of arguments. It reads state only: no
    /// file is opened, nothing is written and nothing is persisted, so a preview
    /// endpoint can call it and stay read-only.
    /// </remarks>
    private async Task<GenreIntelligenceResolutionContext> BuildResolutionContextAsync(
        PersonalGenreSettings settings,
        GenreSemanticSnapshot postSnapshot,
        GenreSemanticSnapshot? preSnapshot,
        GenreIntelligenceLocationPolicy locationPolicy,
        long? trackId,
        CancellationToken cancellationToken,
        string? filePath = null)
    {
        // The shared Genre Normalization preferences are preprocessing, so they run
        // before anything is classified and identically on every path. The snapshot
        // comes from the one provider that also serves downloads, QuickTag and the
        // AutoTag provider stage, so a value the user's block list forbids is
        // forbidden here too rather than being handled by a second rule set.
        var normalization = await ResolveNormalizationAsync(cancellationToken);
        var customTaxa = await _store.GetCustomTaxaAsync(cancellationToken);
        var catalog = new PersonalGenreCatalog(customTaxa, settings.TermEdits);
        var decisions = await _store.GetDecisionsAsync(cancellationToken);
        var decisionKeys = decisions.Where(item => item.Enabled)
            .Select(item => GenreTagAliasNormalizer.ToLookupKey(item.SourceValue)).ToHashSet(StringComparer.Ordinal);
        // Auto-Split runs first inside this stage: separator pieces are judged
        // whole against the taxonomy/blocklist before normalization and
        // classification, so even the first file with a new composite is split
        // in its own run. Learning afterwards only records the rule.
        var autoSplitPost = settings.AutoSplitKnownTags
            ? GenreAutoSplitExpander.Expand(postSnapshot, catalog, normalization, ConfiguredSeparators(settings))
            : null;
        var autoSplitPre = settings.AutoSplitKnownTags && preSnapshot is not null
            ? GenreAutoSplitExpander.Expand(preSnapshot, catalog, normalization, ConfiguredSeparators(settings))
            : null;
        var normalizedPost = GenreNormalizationPreprocessor.Apply(
            autoSplitPost?.Snapshot ?? postSnapshot, normalization, catalog, decisionKeys);
        if (autoSplitPost is { Removed.Count: > 0 })
        {
            normalizedPost = normalizedPost with
            {
                Removed = autoSplitPost.Removed.Concat(normalizedPost.Removed).ToArray()
            };
        }

        var normalizedPre = preSnapshot is null
            ? null
            : GenreNormalizationPreprocessor.Apply(
                autoSplitPre?.Snapshot ?? preSnapshot, normalization, catalog, decisionKeys);
        if (normalizedPre is not null && autoSplitPre is { Removed.Count: > 0 })
        {
            normalizedPre = normalizedPre with
            {
                Removed = autoSplitPre.Removed.Concat(normalizedPre.Removed).ToArray()
            };
        }

        var location = await ResolveArtistLocationAsync(trackId, locationPolicy, cancellationToken, filePath);

        return new GenreIntelligenceResolutionContext(
            settings,
            normalization,
            postSnapshot,
            normalizedPost,
            normalizedPre,
            CollectRemovals(normalizedPost, normalizedPre),
            await _store.GetMappingsAsync(cancellationToken),
            await _store.GetRulesAsync(cancellationToken),
            decisions,
            trackId.HasValue
                ? await _store.GetEffectiveLocksAsync(trackId.Value, cancellationToken)
                : [],
            customTaxa,
            location?.ToGenreContext() ?? []);
    }

    private sealed class ObservationGroup
    {
        public ObservationGroup(string rawValue, IReadOnlyList<string> parts, string kind)
        {
            RawValue = rawValue;
            Parts = parts;
            Kind = kind;
        }

        public string RawValue { get; }
        public IReadOnlyList<string> Parts { get; }
        public string Kind { get; }
        public HashSet<string> Fields { get; } = new(StringComparer.OrdinalIgnoreCase);
        // Raw spellings are evidence. Case variants stay distinct; normalization
        // deduplication still happens through the lookup-key-based signature.
        public HashSet<string> Sources { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Spellings { get; } = new(StringComparer.Ordinal);

        public void Add(string raw, PersonalGenreTaxonKind field, IEnumerable<string> sources)
        {
            Fields.Add(field.ToString());
            Sources.Add(raw);
            foreach (var source in sources)
            {
                if (!string.IsNullOrWhiteSpace(source)) Sources.Add(source.Trim());
            }

            Spellings.Add(raw);
        }
    }

    private static ObservationGroup GetOrAddGroup(
        Dictionary<string, ObservationGroup> groups,
        string signature,
        string raw,
        IReadOnlyList<string> parts,
        string kind)
    {
        if (!groups.TryGetValue(signature, out var group))
        {
            group = new ObservationGroup(raw, parts, kind);
            groups[signature] = group;
        }

        return group;
    }

    /// <summary>
    /// Flags safe combined values found in a real run. Detection is deterministic:
    /// the whole value must not be atomic, and every proposed part must resolve
    /// to a known Genre or Style. Nothing is applied until the user approves it.
    /// </summary>
    internal Task RecordCompositeProposalsAsync(
        PersonalGenreSettings settings,
        GenreSemanticSnapshot snapshot,
        CancellationToken cancellationToken,
        Action<string>? onFinding = null)
        => RecordCompositeProposalsCoreAsync(
            settings, snapshot, cancellationToken, onFinding, swallowErrors: true);

    /// <summary>
    /// The learning body shared by a tag run and by save-time processing of an
    /// existing flagged list. A caller that is already handling one stored entry
    /// sets <paramref name="swallowErrors"/> to false so a failure keeps the
    /// aggregate entry instead of silently dropping it after a partial write.
    /// </summary>
    private async Task RecordCompositeProposalsCoreAsync(
        PersonalGenreSettings settings,
        GenreSemanticSnapshot snapshot,
        CancellationToken cancellationToken,
        Action<string>? onFinding,
        bool swallowErrors,
        PersonalGenreStore.WriteScope? scope = null,
        List<PersonalGenreSplitRule>? pendingSplitRules = null,
        bool reopenBlocked = true)
    {
        if (snapshot.Observations.Count == 0)
        {
            return;
        }

        try
        {
            var catalog = new PersonalGenreCatalog(
                await _store.GetCustomTaxaAsync(cancellationToken, scope), settings.TermEdits);
            var normalization = GenreNormalizationSnapshot.Create(settings, catalog: catalog);
            // Collect every observation before writing. A later observation of the same
            // signature must add its field and spelling variant, not be skipped by a
            // "seen" set. Occurrences count distinct observed spellings per snapshot,
            // so a duplicate raw value cannot inflate the count.
            var groups = new Dictionary<string, ObservationGroup>(StringComparer.Ordinal);
            // Auto-Split candidates are tracked by lookup key alongside the groups
            // above. They are evaluated only when the shared opt-in is on; the
            // group/proposal flow below is unchanged either way.
            var autoCandidates = new Dictionary<string, (string Raw, HashSet<string> Sources, HashSet<PersonalGenreTaxonKind> Fields)>(StringComparer.Ordinal);
            // A saved decision for a Mood/Style overlap (including Both) ends
            // the review: the value is no longer flagged on every run.
            var savedDecisionKeys = (await _store.GetDecisionsAsync(cancellationToken, scope))
                .Where(item => item.Enabled)
                .Select(item => GenreTagAliasNormalizer.ToLookupKey(item.SourceValue))
                .Where(key => key.Length > 0)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var observation in snapshot.Observations
                         .Where(item => item.InputField is PersonalGenreTaxonKind.Genre
                             or PersonalGenreTaxonKind.Style
                             or PersonalGenreTaxonKind.Mood))
            {
                // Observations arrive already tokenized per piece (a stored list
                // such as "Love, Mellow" reads as several observations sharing
                // that OriginalValue). Judge each piece, not the joined original,
                // or a whole list becomes one unknown term and Auto-Split can
                // persist it as a global list rule. OriginalValue stays
                // provenance for the file value the token came from.
                var raw = (observation.RawValue ?? string.Empty).Trim();
                if (raw.Length == 0)
                {
                    continue;
                }

                // Unknown terms are collected independently of the combined-value setting.
                // Whole-term/atomic lookup runs first, so R&B, Hip-Hop/Rap and known aliases
                // are never mistaken for a new term merely because they contain punctuation.
                var key = GenreTagAliasNormalizer.ToLookupKey(raw);
                var recognized = GenreTermRecognizer.IsWholeValueRecognized(raw, catalog, normalization)
                    || catalog.LookupLabel(raw).Status == PersonalGenreCatalog.LabelLookupStatus.Ambiguous
                    || normalization.AliasMap.ContainsKey(key)
                    || normalization.AtomicKeys.Contains(key)
                    || normalization.BlockList.Any(blocked =>
                        string.Equals(GenreTagAliasNormalizer.ToLookupKey(blocked), key, StringComparison.Ordinal));
                var isCombinedCandidate = GenreCompositeDetector.TryDetect(
                    raw, catalog, normalization, out var split);
                // A genuine Style+Mood overlap is only "recognized" when the
                // user opted into writing both. In Review mode it is flagged
                // like an unknown so the user can choose Style, Mood or Both;
                // a saved decision for the term suppresses the flag.
                var lookupCandidates = catalog.LookupLabel(raw).Candidates;
                // Inspirational is resolved contextually by field evidence
                // (see the resolver), so it is never flagged as an overlap.
                var isMoodStyleOverlap = lookupCandidates.Any(item => item.Kind == PersonalGenreTaxonKind.Style)
                    && lookupCandidates.Any(item => item.Kind == PersonalGenreTaxonKind.Mood
                        && !string.Equals(item.Id, "mood-inspirational", StringComparison.OrdinalIgnoreCase));
                if (isMoodStyleOverlap
                    && !string.Equals(settings.EffectiveMoodStyleOverlapBehavior, PersonalGenreSettings.MoodStyleOverlapBoth, StringComparison.Ordinal)
                    && !savedDecisionKeys.Contains(key))
                {
                    recognized = false;
                }
                if (!recognized)
                {
                    var candidateKey = GenreTagAliasNormalizer.ToLookupKey(raw);
                    if (!autoCandidates.TryGetValue(candidateKey, out var candidate))
                    {
                        candidate = (raw, new HashSet<string>(StringComparer.OrdinalIgnoreCase), []);
                        autoCandidates[candidateKey] = candidate;
                    }

                    candidate.Sources.Add(raw);
                    candidate.Fields.Add(observation.InputField);
                    if (isCombinedCandidate)
                    {
                        foreach (var source in split.SourceValues) candidate.Sources.Add(source);
                    }
                }

                if (!recognized && !isCombinedCandidate)
                {
                    var signature = PersonalGenreCompositeProposal.UnknownKind + ":" + key;
                    var group = GetOrAddGroup(groups, signature, raw, [],
                        PersonalGenreCompositeProposal.UnknownKind);
                    group.Add(raw, observation.InputField, [raw]);
                }
                else if (settings.AdvancedCompositeNormalization && isCombinedCandidate)
                {
                    var group = GetOrAddGroup(groups, split.Signature, raw, split.Parts, "combined");
                    group.Add(raw, observation.InputField, split.SourceValues);
                }
            }

            var autoResults = new Dictionary<string, AutoSplitOutcome>(StringComparer.Ordinal);
            if (settings.AutoSplitKnownTags)
            {
                foreach (var (candidateKey, candidate) in autoCandidates)
                {
                    try
                    {
                        autoResults[candidateKey] = await ApplyAutoSplitCandidateAsync(
                            candidate.Raw, candidate.Sources, catalog, normalization,
                            ConfiguredSeparators(settings), settings.PreserveUnmappedTags, cancellationToken,
                            scope, pendingSplitRules);
                    }
                    catch (Exception ex) when (swallowErrors && ex is not OperationCanceledException)
                    {
                        // Auto-split is learning bookkeeping, never a tag-run failure.
                        _logger.LogWarning(ex, "Auto-split could not be recorded for '{Raw}'.", candidate.Raw);
                    }
                }
            }

            var upsertedSignatures = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (signature, group) in groups)
            {
                if (await IsSuppressedForObservationAsync(
                        signature, group.RawValue, normalization, cancellationToken, scope, reopenBlocked))
                {
                    continue;
                }

                upsertedSignatures.Add(signature);

                onFinding?.Invoke(signature);
                // One insert/update per snapshot, with the number of distinct raw
                // spellings observed. Insert and conflict update use the same count.
                await _store.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
                    signature,
                    group.RawValue,
                    group.Parts,
                    group.Spellings.Count,
                    group.Fields.ToArray(),
                    SourceValues: group.Sources.ToArray(),
                    Kind: group.Kind),
                    cancellationToken, scope);
            }

            // A qualified composite that auto-split could not apply (for
            // example a one-part outcome, which cannot be saved as a split
            // rule) must still be flagged for a manual decision, even when
            // Flag New tags is off and no group was collected for it above.
            foreach (var (candidateKey, outcome) in autoResults)
            {
                if (outcome.Applied || !outcome.Qualified) continue;
                if (groups.Values.Any(group =>
                        string.Equals(GenreTagAliasNormalizer.ToLookupKey(group.RawValue), candidateKey, StringComparison.Ordinal)))
                {
                    continue;
                }

                var candidate = autoCandidates[candidateKey];
                var signature = PersonalGenreCompositeProposal.UnknownKind + ":" + candidateKey;
                if (await IsSuppressedForObservationAsync(
                        signature, candidate.Raw, normalization, cancellationToken, scope, reopenBlocked))
                {
                    continue;
                }

                onFinding?.Invoke(signature);
                await _store.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
                    signature,
                    candidate.Raw,
                    [],
                    candidate.Sources.Count,
                    candidate.Fields.Select(field => field.ToString()).ToArray(),
                    SourceValues: candidate.Sources.ToArray(),
                    Kind: PersonalGenreCompositeProposal.UnknownKind),
                    cancellationToken, scope);
            }

            // An applied auto-split closes the whole-value proposal. Known and
            // blocked pieces are settled by the rule; each unknown piece is
            // re-flagged as its own unknown proposal (the only remainder left
            // in Needs your decision), preserved exactly as found.
            foreach (var (candidateKey, outcome) in autoResults)
            {
                if (!outcome.Applied) continue;
                foreach (var (signature, group) in groups)
                {
                    if (!upsertedSignatures.Contains(signature)
                        || !string.Equals(
                            GenreTagAliasNormalizer.ToLookupKey(group.RawValue), candidateKey, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    foreach (var piece in outcome.UnknownPieces)
                    {
                        await _store.UpsertCompositeProposalAsync(
                            AutoSplitRemainderProposal(piece, group.Fields.ToArray()),
                            cancellationToken, scope);
                    }

                    await _store.SetCompositeProposalOutcomeAsync(
                        signature, "accepted", outcome.Decisions, cancellationToken, scope);
                }
            }

            // Anything recorded by earlier runs that the taxonomy has since
            // learned settles now, instead of lingering in Flagged Tags. A
            // caller that owns a write scope defers this until after its commit.
            if (scope is null)
            {
                await ReconcilePendingProposalsAsync(cancellationToken);
            }
        }
        catch (Exception ex) when (swallowErrors && ex is not OperationCanceledException)
        {
            // Proposal bookkeeping is optional and must never fail the tag run.
            _logger.LogWarning(ex, "Could not record genre composite proposals.");
        }
    }

    private sealed record AutoSplitOutcome(
        bool Applied,
        bool Qualified,
        bool HasUnknownPieces,
        IReadOnlyList<PersonalGenreComponentDecision> Decisions,
        IReadOnlyList<string> UnknownPieces);

    /// <summary>
    /// Builds the written parts and the component decisions for one auto-split:
    /// blocked pieces are omitted, known pieces contribute their canonical
    /// name, and unknown pieces contribute their exact spelling only while
    /// Preserve Unrecognizable Tags is on (they always stay flagged).
    /// </summary>
    private static (List<string> Parts, List<PersonalGenreComponentDecision> Decisions, List<string> UnknownPieces)
        BuildAutoSplitParts(IReadOnlyList<PersonalGenreReviewComponent> pieces, bool preserveUnmappedTags)
    {
        var parts = new List<string>();
        var decisions = new List<PersonalGenreComponentDecision>();
        var unknownPieces = new List<string>();
        foreach (var piece in pieces)
        {
            if (piece.Blocked)
            {
                decisions.Add(new PersonalGenreComponentDecision(piece.Raw, PersonalGenreComponentDecision.Block));
            }
            else if (piece.Resolved)
            {
                if (!parts.Contains(piece.Name!, StringComparer.OrdinalIgnoreCase))
                {
                    parts.Add(piece.Name!);
                }

                decisions.Add(new PersonalGenreComponentDecision(piece.Raw, PersonalGenreComponentDecision.UseIdentity));
            }
            else
            {
                unknownPieces.Add(piece.Raw);
                decisions.Add(new PersonalGenreComponentDecision(piece.Raw, PersonalGenreComponentDecision.Preserve));
                if (preserveUnmappedTags
                    && !parts.Contains(piece.Raw, StringComparer.OrdinalIgnoreCase))
                {
                    parts.Add(piece.Raw);
                }
            }
        }

        return (parts, decisions, unknownPieces);
    }

    private static PersonalGenreCompositeProposal AutoSplitRemainderProposal(
        string pieceRaw,
        IReadOnlyList<string>? fields)
        => new(
            PersonalGenreCompositeProposal.UnknownKind + ":" + GenreTagAliasNormalizer.ToLookupKey(pieceRaw),
            pieceRaw,
            [],
            Occurrences: 1,
            Fields: fields,
            SourceValues: [pieceRaw],
            Kind: PersonalGenreCompositeProposal.UnknownKind,
            ComponentDecisions: [new PersonalGenreComponentDecision(pieceRaw, PersonalGenreComponentDecision.Preserve)]);

    /// <summary>
    /// Records one auto-split as an ordinary Genre Normalization split rule.
    /// Existing user preferences always win: a source with any saved rule
    /// (enabled or disabled), an enabled consolidation, or a keep-combined
    /// preference is left exactly as it is. The blocklist is only read here;
    /// blocked pieces are omitted from the parts and never written back.
    /// </summary>
    private async Task<AutoSplitOutcome> ApplyAutoSplitCandidateAsync(
        string raw,
        IReadOnlyCollection<string> sources,
        PersonalGenreCatalog catalog,
        GenreNormalizationSnapshot normalization,
        IReadOnlyList<char> separators,
        bool preserveUnmappedTags,
        CancellationToken cancellationToken,
        PersonalGenreStore.WriteScope? scope = null,
        List<PersonalGenreSplitRule>? pendingSplitRules = null)
    {
        if (!GenreCompositeDetector.TryAutoSplitKnownTags(
                raw, catalog, normalization, separators, out var pieces))
        {
            return new AutoSplitOutcome(false, false, false, [], []);
        }

        var (parts, decisions, unknownPieces) = BuildAutoSplitParts(pieces, preserveUnmappedTags);
        var hasUnknownPieces = unknownPieces.Count > 0;
        // Split rules require at least two parts (the settings API enforces it
        // for every saved rule). A single-part outcome stays flagged for a
        // manual decision instead of creating a rule that could not be saved.
        if (parts.Count < 2)
        {
            return new AutoSplitOutcome(false, true, hasUnknownPieces, decisions, unknownPieces);
        }

        var sourceValues = sources
            .Concat([raw])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var sourceKeys = sourceValues
            .Select(GenreTagAliasNormalizer.ToLookupKey)
            .ToHashSet(StringComparer.Ordinal);

        if (scope is not null)
        {
            // A caller that already owns a transaction collects the rule instead
            // of opening a second, independently committed write scope.
            if (pendingSplitRules is null)
            {
                throw new InvalidOperationException(
                    "A scoped auto-split must supply the collection for its pending split rules.");
            }

            var scopedSettings = await _store.GetSettingsAsync(cancellationToken, scope);
            var effectiveRules = (scopedSettings.SplitRules ?? []).Concat(pendingSplitRules).ToList();
            if (effectiveRules.Any(rule =>
                    sourceKeys.Contains(GenreTagAliasNormalizer.ToLookupKey(rule.SourceValue)))
                || (scopedSettings.Consolidations ?? []).Any(rule =>
                    rule.Enabled && sourceKeys.Contains(GenreTagAliasNormalizer.ToLookupKey(rule.SourceValue)))
                || GenreTagAliasNormalizer.IsKeptCombined(raw, normalization.AliasMap))
            {
                return new AutoSplitOutcome(false, true, hasUnknownPieces, decisions, unknownPieces);
            }

            foreach (var source in sourceValues)
            {
                var key = GenreTagAliasNormalizer.ToLookupKey(source);
                if (!pendingSplitRules.Any(rule =>
                        string.Equals(GenreTagAliasNormalizer.ToLookupKey(rule.SourceValue), key, StringComparison.Ordinal)))
                {
                    pendingSplitRules.Add(new PersonalGenreSplitRule(source, parts.ToArray(), Enabled: true));
                }
            }

            return new AutoSplitOutcome(true, true, hasUnknownPieces, decisions, unknownPieces);
        }

        // Skip-checks and the write itself use the settings as stored right now,
        // so a rule another host saved in the meantime always wins.
        await using var ownedScope = await _store.BeginWriteScopeAsync(cancellationToken);
        var settings = await _store.GetSettingsAsync(cancellationToken, ownedScope);
        if ((settings.SplitRules ?? []).Any(rule =>
                sourceKeys.Contains(GenreTagAliasNormalizer.ToLookupKey(rule.SourceValue)))
            || (settings.Consolidations ?? []).Any(rule =>
                rule.Enabled && sourceKeys.Contains(GenreTagAliasNormalizer.ToLookupKey(rule.SourceValue)))
            || GenreTagAliasNormalizer.IsKeptCombined(raw, normalization.AliasMap))
        {
            return new AutoSplitOutcome(false, true, hasUnknownPieces, decisions, unknownPieces);
        }

        var splitRules = (settings.SplitRules ?? []).ToList();
        splitRules.AddRange(sourceValues.Select(source =>
            new PersonalGenreSplitRule(source, parts.ToArray(), Enabled: true)));
        var revision = await _store.GetSettingsRevisionAsync(cancellationToken, ownedScope);
        await _store.SaveSettingsAsync(
            settings with { SplitRules = splitRules },
            cancellationToken, ownedScope, revision, isInternalSave: true);
        await ownedScope.CommitAsync(cancellationToken);
        await RefreshNormalizationAsync(cancellationToken);
        return new AutoSplitOutcome(true, true, hasUnknownPieces, decisions, unknownPieces);
    }

    /// <summary>
    /// Applies Auto-Split to one pending proposal (the save-time analysis the
    /// UI animates tag by tag). Known pieces are applied and blocked pieces
    /// omitted via a new Genre Normalization split rule; unknown pieces are
    /// preserved exactly as found (when that preference is on) and re-flagged
    /// as their own unknown proposals, while the whole composite is closed.
    /// Existing user preferences for the source always win.
    /// </summary>
    public async Task<PersonalGenreAutoSplitOutcome> ApplyAutoSplitProposalAsync(
        string signature,
        CancellationToken cancellationToken = default)
    {
        var noChange = new PersonalGenreAutoSplitOutcome(false, false, [], []);
        var proposal = (await _store.GetCompositeProposalsAsync("pending", cancellationToken))
            .SingleOrDefault(item => string.Equals(item.Signature, signature, StringComparison.Ordinal));
        if (proposal is null)
        {
            return noChange;
        }

        var settings = await _store.GetSettingsAsync(cancellationToken);
        if (!settings.AutoSplitKnownTags)
        {
            return noChange;
        }

        var catalog = new PersonalGenreCatalog(
            await _store.GetCustomTaxaAsync(cancellationToken), settings.TermEdits);
        var normalization = GenreNormalizationSnapshot.Create(settings, catalog);

        // An older flagged entry can hold a whole stored list. Judge its tags
        // one by one through the same learning path as a fresh observation,
        // then close the aggregate. Never turn the list itself into a rule.
        var individualValues = DecodeStoredListValues(proposal.RawValue, catalog);
        if (individualValues.Count > 1 && ProposalAppliesToGenreOrStyle(proposal))
        {
            return await ApplyAutoSplitToListProposalAsync(
                proposal, individualValues, settings, cancellationToken);
        }

        await using var scope = await _store.BeginWriteScopeAsync(cancellationToken);
        settings = await _store.GetSettingsAsync(cancellationToken, scope);
        if (!settings.AutoSplitKnownTags)
        {
            return noChange;
        }

        catalog = new PersonalGenreCatalog(
            await _store.GetCustomTaxaAsync(cancellationToken), settings.TermEdits);
        normalization = GenreNormalizationSnapshot.Create(settings, catalog);
        if (!GenreCompositeDetector.TryAutoSplitKnownTags(
                proposal.RawValue, catalog, normalization, ConfiguredSeparators(settings), out var pieces))
        {
            return noChange;
        }

        var (parts, decisions, unknownPieces) = BuildAutoSplitParts(pieces, settings.PreserveUnmappedTags);
        if (parts.Count < 2)
        {
            return new PersonalGenreAutoSplitOutcome(false, unknownPieces.Count > 0, unknownPieces, []);
        }

        var sourceValues = (proposal.SourceValues ?? [proposal.RawValue])
            .Concat([proposal.RawValue])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var sourceKeys = sourceValues
            .Select(GenreTagAliasNormalizer.ToLookupKey)
            .ToHashSet(StringComparer.Ordinal);
        if ((settings.SplitRules ?? []).Any(rule =>
                sourceKeys.Contains(GenreTagAliasNormalizer.ToLookupKey(rule.SourceValue)))
            || (settings.Consolidations ?? []).Any(rule =>
                rule.Enabled && sourceKeys.Contains(GenreTagAliasNormalizer.ToLookupKey(rule.SourceValue)))
            || GenreTagAliasNormalizer.IsKeptCombined(proposal.RawValue, normalization.AliasMap))
        {
            return new PersonalGenreAutoSplitOutcome(false, unknownPieces.Count > 0, unknownPieces, []);
        }

        var splitRules = (settings.SplitRules ?? []).ToList();
        splitRules.AddRange(sourceValues.Select(source =>
            new PersonalGenreSplitRule(source, parts.ToArray(), Enabled: true)));
        var revision = await _store.GetSettingsRevisionAsync(cancellationToken, scope);
        await _store.SaveSettingsAsync(
            settings with { SplitRules = splitRules },
            cancellationToken, scope, revision, isInternalSave: true);
        foreach (var piece in unknownPieces)
        {
            await _store.UpsertCompositeProposalAsync(
                AutoSplitRemainderProposal(piece, proposal.Fields),
                cancellationToken, scope);
        }

        if (!await _store.SetCompositeProposalOutcomeAsync(
                signature, "accepted", decisions, cancellationToken, scope))
        {
            return noChange;
        }

        await scope.CommitAsync(cancellationToken);
        await RefreshNormalizationAsync(cancellationToken);
        return new PersonalGenreAutoSplitOutcome(true, unknownPieces.Count > 0, unknownPieces, parts);
    }

    /// <summary>
    /// Decodes a stored proposal value into the individual tags a container
    /// list held. Comma and semicolon are treated as storage separators, and a
    /// segment is kept whole only when it is a literal catalog spelling: a
    /// punctuation-stripped lookup match is not proof of one name.
    /// </summary>
    private static List<string> DecodeStoredListValues(
        string? rawValue,
        PersonalGenreCatalog catalog)
    {
        var value = rawValue?.Trim() ?? string.Empty;
        if (value.Length == 0)
        {
            return [];
        }

        var atomic = new Func<string, bool>(candidate =>
        {
            var trimmed = candidate.Trim();
            if (trimmed.Length == 0 || trimmed.IndexOf(';') >= 0)
            {
                return false;
            }

            return catalog.TryMatch(trimmed, out _, out var match)
                && string.Equals(match.MatchedValue.Trim(), trimmed, StringComparison.OrdinalIgnoreCase);
        });
        return GenreValueTokenizer.DecodeStorageList(
            value,
            new GenreValueTokenizer.StorageDecodingContext(
                Extension: null,
                Separator: ",",
                IsAtomic: atomic));
    }

    private static IReadOnlyList<PersonalGenreTaxonKind> ParseProposalFields(
        PersonalGenreCompositeProposal proposal)
    {
        var fields = new List<PersonalGenreTaxonKind>();
        foreach (var field in proposal.Fields ?? [])
        {
            if (Enum.TryParse<PersonalGenreTaxonKind>(field, ignoreCase: true, out var kind)
                && !fields.Contains(kind))
            {
                fields.Add(kind);
            }
        }

        return fields;
    }

    private static bool ProposalAppliesToGenreOrStyle(PersonalGenreCompositeProposal proposal)
    {
        var fields = ParseProposalFields(proposal);
        return fields.Count == 0
            || fields.Any(field => field is PersonalGenreTaxonKind.Genre or PersonalGenreTaxonKind.Style);
    }

    /// <summary>
    /// Save-time processing of one existing flagged list: every decoded tag is
    /// judged by the ordinary learning path, so a known tag normalizes, a
    /// genuine composite obeys Auto-Split and an unknown tag is flagged on its
    /// own. The aggregate entry is closed only after all of them were processed.
    /// </summary>
    private async Task<PersonalGenreAutoSplitOutcome> ApplyAutoSplitToListProposalAsync(
        PersonalGenreCompositeProposal proposal,
        IReadOnlyList<string> values,
        PersonalGenreSettings settings,
        CancellationToken cancellationToken)
    {
        var fields = ParseProposalFields(proposal);
        if (fields.Count == 0)
        {
            fields = [PersonalGenreTaxonKind.Genre];
        }

        var observations = new List<GenreTagObservation>(values.Count * fields.Count);
        var order = 0;
        foreach (var value in values)
        {
            foreach (var field in fields)
            {
                observations.Add(new GenreTagObservation(value, field, order++)
                {
                    OriginalValue = proposal.RawValue
                });
            }
        }

        await RecordCompositeProposalsCoreAsync(
            settings,
            new GenreSemanticSnapshot(observations, DateTimeOffset.UtcNow),
            cancellationToken,
            onFinding: null,
            swallowErrors: false);

        if (!await CloseProcessedListProposalAsync(proposal.Signature, cancellationToken))
        {
            return new PersonalGenreAutoSplitOutcome(false, false, [], []);
        }

        var valueKeys = values
            .Select(GenreTagAliasNormalizer.ToLookupKey)
            .ToHashSet(StringComparer.Ordinal);
        var unknownPieces = (await _store.GetCompositeProposalsAsync("pending", cancellationToken))
            .Where(item => valueKeys.Contains(GenreTagAliasNormalizer.ToLookupKey(item.RawValue)))
            .Select(item => item.RawValue)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new PersonalGenreAutoSplitOutcome(true, unknownPieces.Length > 0, unknownPieces, values);
    }

    private async Task<bool> CloseProcessedListProposalAsync(
        string signature,
        CancellationToken cancellationToken)
    {
        await using var scope = await _store.BeginWriteScopeAsync(cancellationToken);
        var closed = await _store.SetCompositeProposalOutcomeAsync(
            signature, "accepted", [], cancellationToken, scope);
        if (!closed)
        {
            // Reconciliation may already have settled the aggregate; that still
            // means its individual tags were processed. A row that is still
            // pending is never dropped.
            var stillPending = (await _store.GetCompositeProposalsAsync(
                    "pending", cancellationToken, scope))
                .Any(item => string.Equals(item.Signature, signature, StringComparison.Ordinal));
            if (stillPending)
            {
                await scope.RollbackAsync(CancellationToken.None);
                return false;
            }
        }

        await scope.CommitAsync(cancellationToken);
        await RefreshNormalizationAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// The marker of the one-time repair of stored comma-joined list aggregates.
    /// It lives in the existing <c>personal_genre_migration</c> table, so a
    /// repaired database is never repaired again and a rolled-back one retries.
    /// </summary>
    public const string CommaListRepairMigrationName = "genre-comma-list-repair-v2";

    /// <summary>
    /// Repairs existing Normalized Tags and Flagged Tags that hold whole
    /// comma-joined lists.
    ///
    /// One write scope covers both lists and the migration marker: the
    /// aggregate split rules are removed, each individual tag is processed
    /// through the ordinary learning path (known tags normalize, enabled
    /// Auto-Split applies to genuine composites, remaining unknowns are flagged
    /// individually) and the obsolete whole-list proposals are removed. A
    /// failure rolls the whole scope back, so the prior lists stay intact and
    /// the marker stays absent. The database is backed up with SQLite's backup
    /// API before the first mutation; a backup failure means no repair.
    /// </summary>
    public async Task RepairCommaJoinedListsAsync(CancellationToken cancellationToken = default)
    {
        await _commaListRepairGate.WaitAsync(cancellationToken);
        try
        {
            if (await _store.HasMigrationAsync(CommaListRepairMigrationName, cancellationToken))
            {
                return;
            }

            await using var scope = await _store.BeginWriteScopeAsync(cancellationToken);
            if (await _store.HasMigrationAsync(CommaListRepairMigrationName, cancellationToken, scope))
            {
                await scope.RollbackAsync(CancellationToken.None);
                return;
            }

            var outcome = await ApplyCommaListRepairAsync(
                scope,
                takeBackup: true,
                invokeCommitHook: true,
                beforeSave: _beforeRepairSave,
                cancellationToken);

            var detail = JsonSerializer.Serialize(new
            {
                backup = outcome.BackupPath,
                repairedLists = outcome.RepairedLists,
                removedAggregateRules = outcome.RemovedRules,
                removedAggregateProposals = outcome.RemovedProposals,
                autoSplitRulesAdded = outcome.AutoSplitRulesAdded,
                pendingBefore = outcome.PendingBefore,
                pendingAfter = outcome.PendingAfter,
                preserved = outcome.Preserved,
                unresolved = outcome.Unresolved
            });

            // The marker is written in the same transaction as both list
            // updates. Losing a cross-host race rolls this attempt back whole.
            if (!await _store.TryMarkMigrationAsync(
                    CommaListRepairMigrationName, detail, cancellationToken, scope))
            {
                await scope.RollbackAsync(CancellationToken.None);
                return;
            }

            await scope.CommitAsync(cancellationToken);
            if (outcome.RepairedLists > 0 || outcome.AutoSplitRulesAdded > 0)
            {
                // Refresh only after commit: publishing the cache before the
                // preferences are durable would advertise a rolled-back repair.
                await RefreshNormalizationAsync(cancellationToken);
            }

            if (outcome.Unresolved.Count > 0)
            {
                _logger.LogInformation(
                    "Comma-list repair left {Count} stored entries unresolved for review: {Entries}",
                    outcome.Unresolved.Count, string.Join("; ", outcome.Unresolved));
            }
        }
        finally
        {
            _commaListRepairGate.Release();
        }
    }

    private sealed record CommaListAggregateRepair(
        string RawValue,
        IReadOnlyList<string> Values,
        IReadOnlyList<PersonalGenreTaxonKind> Fields);

    private sealed record CommaListRepairPlan(
        IReadOnlyList<CommaListAggregateRepair> Aggregates,
        IReadOnlyList<string> Preserved,
        IReadOnlyList<string> Unresolved,
        IReadOnlySet<string> RuleKeysToRemove,
        IReadOnlySet<string> ProposalSignaturesToRemove,
        IReadOnlyList<GenreTagObservation> Observations);

    private sealed record CommaListRepairOutcome(
        string? BackupPath,
        int RepairedLists,
        int RemovedRules,
        int RemovedProposals,
        int AutoSplitRulesAdded,
        int PendingBefore,
        int PendingAfter,
        IReadOnlyList<string> Preserved,
        IReadOnlyList<string> Unresolved);

    /// <summary>
    /// The shared repair body. The startup repair calls it with a backup and the
    /// migration marker; an import calls it without either so the imported
    /// configuration can never reintroduce an aggregate entry after the marker.
    /// </summary>
    private async Task<CommaListRepairOutcome> ApplyCommaListRepairAsync(
        PersonalGenreStore.WriteScope scope,
        bool takeBackup,
        bool invokeCommitHook,
        Func<PersonalGenreStore.WriteScope, CancellationToken, Task>? beforeSave,
        CancellationToken cancellationToken)
    {
        var (settings, revision) = await _store.GetSettingsWithRevisionAsync(cancellationToken, scope);
        if (settings.DataIssues.Count > 0)
        {
            // Preferences that could not be read are not an empty configuration.
            throw new InvalidOperationException(
                "Stored Personal Genre preferences are unreadable ("
                + string.Join(", ", settings.DataIssues)
                + "); the comma-list repair is refused.");
        }

        var catalog = new PersonalGenreCatalog(
            await _store.GetCustomTaxaAsync(cancellationToken, scope), settings.TermEdits);
        var normalization = GenreNormalizationSnapshot.Create(settings, catalog);
        var decisions = await _store.GetDecisionsAsync(cancellationToken, scope);
        var proposals = await _store.GetCompositeProposalsAsync(null, cancellationToken, scope);
        var separators = ConfiguredSeparators(settings);
        var plan = BuildCommaListRepairPlan(
            settings, catalog, normalization, decisions, proposals, separators);

        string? backupPath = null;
        if (takeBackup && plan.Aggregates.Count > 0)
        {
            // A failed backup throws here, before any list was changed.
            backupPath = await _store.BackupDatabaseAsync(null, cancellationToken);
        }

        var pendingBefore = proposals.Count(item =>
            string.Equals(item.Status, "pending", StringComparison.Ordinal));
        var pendingRules = new List<PersonalGenreSplitRule>();
        if (plan.Observations.Count > 0)
        {
            await RecordCompositeProposalsCoreAsync(
                settings,
                new GenreSemanticSnapshot(plan.Observations, DateTimeOffset.UtcNow),
                cancellationToken,
                onFinding: null,
                swallowErrors: false,
                scope: scope,
                pendingSplitRules: pendingRules,
                // A blocked child whose block was removed is still an explicit
                // earlier decision; repair never reopens it as a new flag.
                reopenBlocked: false);
        }

        var remainingRules = (settings.SplitRules ?? [])
            .Where(rule => rule is null
                || !plan.RuleKeysToRemove.Contains(GenreTagAliasNormalizer.ToLookupKey(rule.SourceValue)))
            .ToList();
        foreach (var rule in pendingRules)
        {
            var key = GenreTagAliasNormalizer.ToLookupKey(rule.SourceValue);
            if (!remainingRules.Any(existing => string.Equals(
                    GenreTagAliasNormalizer.ToLookupKey(existing.SourceValue), key, StringComparison.Ordinal)))
            {
                remainingRules.Add(rule);
            }
        }

        if (!SameSplitRules(settings.SplitRules ?? [], remainingRules))
        {
            if (beforeSave is not null)
            {
                await beforeSave(scope, cancellationToken);
            }

            await _store.SaveSettingsAsync(
                settings with { SplitRules = remainingRules },
                cancellationToken, scope, revision, isInternalSave: true);
            if (invokeCommitHook)
            {
                // Injected failure point: the rules are written, the flag
                // cleanup and the marker are not. The test proves both roll back.
                _beforeCommitFailure?.Invoke();
            }
        }

        var removedProposals = 0;
        foreach (var signature in plan.ProposalSignaturesToRemove)
        {
            if (await _store.RemoveObsoleteListProposalAsync(signature, scope, cancellationToken))
            {
                removedProposals++;
            }
        }

        var pendingAfter = (await _store.GetCompositeProposalsAsync(
            "pending", cancellationToken, scope)).Count;
        return new CommaListRepairOutcome(
            backupPath,
            plan.Aggregates.Count,
            plan.RuleKeysToRemove.Count,
            removedProposals,
            pendingRules.Count,
            pendingBefore,
            pendingAfter,
            plan.Preserved,
            plan.Unresolved);
    }

    private static bool SameSplitRules(
        IReadOnlyList<PersonalGenreSplitRule> left,
        IReadOnlyList<PersonalGenreSplitRule> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var index = 0; index < left.Count; index++)
        {
            if (left[index] is null || right[index] is null)
            {
                if (left[index] is not null || right[index] is not null)
                {
                    return false;
                }
                continue;
            }

            if (!string.Equals(left[index].SourceValue, right[index].SourceValue, StringComparison.Ordinal)
                || left[index].Enabled != right[index].Enabled
                || left[index].KeepCombined != right[index].KeepCombined
                || !left[index].Parts.SequenceEqual(right[index].Parts, StringComparer.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Classifies stored rule/proposal entries that hold a comma-joined list.
    ///
    /// A value is only treated as a list when the shared storage decoder yields
    /// more than one tag and at least one tag is evidence (a known/blocked/
    /// decided term). An entry with no evidence at all could be one unknown
    /// literal name containing a comma, so it is reported unresolved and left
    /// exactly as found for review.
    ///
    /// Only real evidence of an explicit decision preserves an entry: a
    /// keep-combined or disabled rule, a mapping/block/ignore/consolidation for
    /// the exact source, an alias, or manual map/add/block component decisions.
    /// An "accepted" proposal status is not such evidence: accepted rows
    /// normally carry identity-only decisions (or none for older rows), and
    /// they are repaired like pending ones.
    /// </summary>
    private static CommaListRepairPlan BuildCommaListRepairPlan(
        PersonalGenreSettings settings,
        PersonalGenreCatalog catalog,
        GenreNormalizationSnapshot normalization,
        IReadOnlyList<PersonalGenreDecision> decisions,
        IReadOnlyList<PersonalGenreCompositeProposal> proposals,
        IReadOnlyList<char> separators)
    {
        static HashSet<string> Keys(IEnumerable<string?> values) => values
            .Select(value => GenreTagAliasNormalizer.ToLookupKey(value ?? string.Empty))
            .Where(key => key.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

        var decisionKeys = Keys(decisions.Select(item => item.SourceValue));
        var splitKeys = Keys((settings.SplitRules ?? []).Select(item => item?.SourceValue));
        var consolidationKeys = Keys((settings.Consolidations ?? []).Select(item => item.SourceValue));
        var blockedKeys = Keys(normalization.BlockList);
        var proposalKeys = Keys(proposals.Select(item => item.RawValue));
        // Status "accepted" is the outcome of processing a list, not proof that
        // a user chose to keep the aggregate: an accepted row normally carries
        // only identity decisions (or none at all for older rows). Only a
        // whole-value outcome that *is* an explicit decision protects it, and
        // a component decision protects it only when the user actually mapped,
        // added or blocked something. Keep-combined and disabled rules are
        // handled by the rule loop; exact-source mappings, blocks, ignores and
        // consolidations are handled by the decision keys below.
        var explicitProposalKeys = proposals
            .Where(item => item.Status is "kept" or "ignored" or "blocked")
            .Select(item => GenreTagAliasNormalizer.ToLookupKey(item.RawValue))
            .Where(key => key.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
        var manualProposalKeys = proposals
            .Where(item => (item.ComponentDecisions ?? []).Any(decision =>
                decision.Action is PersonalGenreComponentDecision.Map or PersonalGenreComponentDecision.Add
                // Blocking a term the saved block list already blocks is what
                // Auto-Split itself records, so it is an automatic outcome,
                // not evidence of a manual choice.
                || (decision.Action == PersonalGenreComponentDecision.Block
                    && !blockedKeys.Contains(GenreTagAliasNormalizer.ToLookupKey(decision.Raw)))))
            .Select(item => GenreTagAliasNormalizer.ToLookupKey(item.RawValue))
            .Where(key => key.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

        var aggregates = new List<CommaListAggregateRepair>();
        var preserved = new List<string>();
        var unresolved = new List<string>();
        var ruleKeysToRemove = new HashSet<string>(StringComparer.Ordinal);
        var proposalSignaturesToRemove = new HashSet<string>(StringComparer.Ordinal);

        bool HasAnchor(IReadOnlyList<string> values) => values.Any(value =>
        {
            var key = GenreTagAliasNormalizer.ToLookupKey(value);
            return key.Length > 0
                && (catalog.TryMatch(value, out _)
                    || normalization.AliasMap.ContainsKey(key)
                    || normalization.AtomicKeys.Contains(key)
                    || decisionKeys.Contains(key)
                    || splitKeys.Contains(key)
                    || consolidationKeys.Contains(key)
                    || blockedKeys.Contains(key)
                    || proposalKeys.Contains(key));
        });

        string? PreservationReason(string key, bool isRule)
        {
            if (key.Length == 0)
            {
                return "empty identity";
            }

            if (decisionKeys.Contains(key))
            {
                return "mapping or decision for the exact source";
            }

            if (consolidationKeys.Contains(key))
            {
                return "consolidation for the exact source";
            }

            if (blockedKeys.Contains(key))
            {
                return "blocked exact source";
            }

            if (normalization.AliasMap.ContainsKey(key))
            {
                return "alias for the exact source";
            }

            if (explicitProposalKeys.Contains(key))
            {
                return "explicit whole-value proposal outcome";
            }

            if (manualProposalKeys.Contains(key))
            {
                return "manual component decisions";
            }

            if (!isRule && splitKeys.Contains(key) && !ruleKeysToRemove.Contains(key))
            {
                return "existing approved split rule";
            }

            return null;
        }

        void Inspect(
            string rawValue,
            IReadOnlyList<PersonalGenreTaxonKind> fields,
            bool isRule,
            string? signature)
        {
            var key = GenreTagAliasNormalizer.ToLookupKey(rawValue);
            var values = DecodeRepairListValues(rawValue, catalog, separators);
            if (values.Count <= 1)
            {
                return;
            }

            var reason = PreservationReason(key, isRule);
            if (reason is not null)
            {
                preserved.Add($"{rawValue}: {reason}");
                return;
            }

            if (!HasAnchor(values))
            {
                unresolved.Add($"{rawValue}: undecodable list boundary");
                return;
            }

            // Every decoded tag is processed by the same normalization path, so
            // retiring the aggregate keeps each tag's effective outcome: known
            // tags normalize, genuine composites obey Auto-Split, the rest stay
            // flagged individually. The stored rule's parts are not authoritative
            // (they were produced by the same buggy split this repairs).
            aggregates.Add(new CommaListAggregateRepair(rawValue, values, fields));
            if (isRule)
            {
                ruleKeysToRemove.Add(key);
            }
            else if (signature is not null)
            {
                proposalSignaturesToRemove.Add(signature);
            }
        }

        foreach (var rule in settings.SplitRules ?? [])
        {
            if (rule is null)
            {
                continue;
            }

            if (rule.KeepCombined)
            {
                preserved.Add($"{rule.SourceValue}: keep-combined rule");
                continue;
            }

            if (!rule.Enabled)
            {
                preserved.Add($"{rule.SourceValue}: disabled rule");
                continue;
            }

            // A rule has no stored field identity; an empty list asks the
            // observation loop to infer it from the tags themselves.
            Inspect(rule.SourceValue, [], isRule: true, signature: null);
        }

        foreach (var proposal in proposals)
        {
            if (!string.Equals(proposal.Status, "pending", StringComparison.Ordinal)
                || !ProposalAppliesToGenreOrStyle(proposal))
            {
                continue;
            }

            var fields = ParseProposalFields(proposal);
            if (fields.Count == 0)
            {
                fields = [PersonalGenreTaxonKind.Genre];
            }

            Inspect(
                proposal.RawValue,
                fields,
                isRule: false,
                signature: proposal.Signature);
        }

        // Existing child rows are evidence, not work: a token that already has a
        // proposal of any status is left exactly as recorded. Skipping it keeps
        // its own field identity authoritative over the aggregate's field union
        // and avoids inflating its occurrence count. The union stored on an old
        // aggregate proposal cannot be undone; it is used only when neither the
        // token's taxonomy identity nor a child row supplies better evidence.
        var childProposals = proposals
            .Where(item => !proposalSignaturesToRemove.Contains(item.Signature))
            .GroupBy(item => GenreTagAliasNormalizer.ToLookupKey(item.RawValue), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        var observations = new List<GenreTagObservation>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var order = 0;
        foreach (var aggregate in aggregates)
        {
            var fallbackFields = aggregate.Fields.Count > 0
                ? aggregate.Fields
                : InferListFields(aggregate.Values, childProposals, catalog);
            foreach (var value in aggregate.Values)
            {
                var key = GenreTagAliasNormalizer.ToLookupKey(value);
                if (key.Length == 0
                    || decisionKeys.Contains(key)
                    || splitKeys.Contains(key)
                    || consolidationKeys.Contains(key)
                    || blockedKeys.Contains(key)
                    || childProposals.ContainsKey(key))
                {
                    // Known/blocked/ignored/kept children and saved decisions
                    // must not become new pending flags.
                    continue;
                }

                // Per-token evidence (what the tag actually is) outranks the
                // aggregate's stored union; the union is only the fallback.
                var fields = TokenFieldEvidence(value, catalog) ?? fallbackFields;
                foreach (var field in fields)
                {
                    if (seen.Add(key + "\u001f" + field))
                    {
                        observations.Add(new GenreTagObservation(value, field, order++)
                        {
                            OriginalValue = aggregate.RawValue
                        });
                    }
                }
            }
        }

        return new CommaListRepairPlan(
            aggregates, preserved, unresolved, ruleKeysToRemove, proposalSignaturesToRemove, observations);
    }

    /// <summary>
    /// The field a tag actually belongs to, when the taxonomy settles it. A
    /// value that is not exactly one Genre/Style/Mood returns null so the
    /// caller can fall back to stored evidence.
    /// </summary>
    private static IReadOnlyList<PersonalGenreTaxonKind>? TokenFieldEvidence(
        string value,
        PersonalGenreCatalog catalog)
    {
        if (catalog.TryMatch(value, out var taxon)
            && taxon.Kind is PersonalGenreTaxonKind.Genre
                or PersonalGenreTaxonKind.Style
                or PersonalGenreTaxonKind.Mood)
        {
            return [taxon.Kind];
        }

        return null;
    }

    /// <summary>
    /// A field guess for a list whose tokens have no individual identity: use
    /// the one kind every known token and existing child row agrees on, or the
    /// neutral Genre field when they do not agree. A rule carries no stored
    /// field list, so this is the only evidence available for it.
    /// </summary>
    private static IReadOnlyList<PersonalGenreTaxonKind> InferListFields(
        IReadOnlyList<string> values,
        IReadOnlyDictionary<string, PersonalGenreCompositeProposal> childProposals,
        PersonalGenreCatalog catalog)
    {
        var kinds = new List<PersonalGenreTaxonKind>();
        void Add(IEnumerable<PersonalGenreTaxonKind>? evidence)
        {
            foreach (var kind in evidence ?? [])
            {
                if (!kinds.Contains(kind))
                {
                    kinds.Add(kind);
                }
            }
        }

        foreach (var value in values)
        {
            Add(TokenFieldEvidence(value, catalog));
            if (childProposals.TryGetValue(GenreTagAliasNormalizer.ToLookupKey(value), out var child))
            {
                Add(ParseProposalFields(child));
            }
        }

        return kinds.Count == 1 ? kinds : [PersonalGenreTaxonKind.Genre];
    }

    /// <summary>
    /// Decodes one stored list for repair with the shared storage tokenizer,
    /// then drops leading composite separators (the "&amp;" of "&amp; Country"
    /// belongs to the previous join) and duplicate labels.
    /// </summary>
    private static List<string> DecodeRepairListValues(
        string rawValue,
        PersonalGenreCatalog catalog,
        IReadOnlyList<char> separators)
    {
        var separatorChars = separators.Count == 0 ? ['/', '\\', '&'] : separators.ToArray();
        return DecodeStoredListValues(rawValue, catalog)
            .Select(value => value.Trim().TrimStart(separatorChars).Trim())
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task<GenreIntelligenceFileResolution> ResolveAndStoreAsync(
        long? trackId,
        GenreSemanticSnapshot postSnapshot,
        GenreSemanticSnapshot? preSnapshot,
        GenreIntelligenceLocationPolicy locationPolicy,
        CancellationToken cancellationToken,
        string? filePath = null,
        PersonalGenreSettings? runSettings = null,
        Action<string>? onFinding = null)
    {
        var settings = runSettings ?? await _store.GetSettingsAsync(cancellationToken);
        var context = await BuildResolutionContextAsync(
            settings, postSnapshot, preSnapshot, locationPolicy, trackId, cancellationToken, filePath);
        var resolution = context.Resolve();
        // Learning is a shared preference, not a per-profile run setting. An
        // AutoTag run supplies its own settings for classification, so read the
        // stored profile once here rather than losing the opt-in.
        var learningSettings = runSettings is null
            ? settings
            : await _store.GetSettingsAsync(cancellationToken);
        await RecordCompositeProposalsAsync(learningSettings, postSnapshot, cancellationToken, onFinding);

        var result = new PersonalGenreTrackResult(
            trackId ?? 0,
            resolution,
            DateTimeOffset.UtcNow,
            preSnapshot,
            postSnapshot);

        if (trackId.HasValue)
        {
            await _store.SaveTrackResultAsync(result, cancellationToken);
        }

        return new GenreIntelligenceFileResolution(trackId, result, context);
    }

    /// <summary>
    /// Produces the inspectable cleanup result for one file, without writing it.
    /// </summary>
    /// <remarks>
    /// This reads the file and reports what would change. It never writes, so it is
    /// safe to call as a preview, and it reports the same plan the terminal stage
    /// would consume rather than a second opinion about it.
    /// </remarks>
    public async Task<GenreCleanupPreview?> GetCleanupPreviewAsync(
        long trackId,
        CancellationToken cancellationToken = default,
        string? profileId = null)
    {
        var path = await _repository.GetTrackPrimaryFilePathAsync(trackId, cancellationToken);
        if (path is null || !File.Exists(path))
        {
            return null;
        }

        var settings = await _store.GetSettingsAsync(cancellationToken);
        if (!settings.Enabled)
        {
            return null;
        }

        var profile = await ReadCleanupProfileAsync(path, profileId, cancellationToken);
        var stylesTagName = profile is null
            ? "STYLE"
            : LocalAutoTagRunner.ResolveStylesTagName(profile, Path.GetExtension(path));
        if (profile?.GenreIntelligence is { } runtime)
        {
            settings = settings with
            {
                PreserveUnmappedTags = runtime.PreserveUnmappedTags,
                IncludeParentGenres = runtime.IncludeParentGenres
            };
        }

        // The same context the AutoTag stage builds, so the answer here is the answer
        // a run would write. Two inputs are deliberately absent, and both are stated
        // rather than forgotten:
        //   - the pre-AutoTag snapshot, which is keyed by AutoTag job id and file path
        //     and does not exist for a track page, so carry-forward cannot apply;
        //   - a provider lookup, because StoredOnly keeps a preview offline.
        // Neither can change a classification: carry-forward only re-admits values
        // this resolver cannot interpret, and location only annotates a reason.
        var context = await BuildResolutionContextAsync(
            settings,
            await ReadFileSnapshotAsync(path, settings, cancellationToken, stylesTagName),
            preSnapshot: null,
            GenreIntelligenceLocationPolicy.StoredOnly,
            trackId,
            cancellationToken);

        return GenreCleanupPreviewBuilder.Build(new GenreCleanupPreviewBuilder.GenreCleanupPreviewOptions
        {
            Resolution = context.Resolve(),
            BeforeObservations = context.PostSnapshot.Observations,
            RemovedByNormalization = context.RemovedByNormalization,
            CapitalizeGenres = profile?.CapitalizeGenres ?? true,
            CanonicalStyleField = stylesTagName,
            Normalization = context.Normalization,
            Catalog = new PersonalGenreCatalog(context.CustomTaxa, context.Settings.TermEdits),
            SpellingConventions = context.Settings.SpellingConventions
        });
    }

    private async Task<LocalAutoTagRunner.AutoTagRunnerConfig?> ReadCleanupProfileAsync(
        string path, string? profileId, CancellationToken cancellationToken)
    {
        if (_taggingProfiles is null) return null;

        var profiles = await _taggingProfiles.LoadReadOnlyAsync(cancellationToken);
        if (profiles.Count == 0) return null;
        var folder = (await _repository.GetFoldersAsync(cancellationToken))
            .Where(item => item.Enabled && PathComparisonHelper.IsPathUnderRoot(item.RootPath, path))
            .OrderByDescending(item => item.RootPath.Length)
            .FirstOrDefault();
        var selected = TaggingProfileService.FindByIdOrName(profiles, profileId)
            ?? TaggingProfileService.FindByIdOrName(profiles, folder?.AutoTagProfileId)
            ?? TaggingProfileService.ResolveFallback(profiles);
        return CleanupProfileConfig(selected);
    }

    internal static LocalAutoTagRunner.AutoTagRunnerConfig? CleanupProfileConfig(TaggingProfile? profile)
    {
        if (profile?.AutoTag?.Data is not { } data) return null;
        // Read only the relevant settings; malformed unrelated fields should
        // not prevent a read-only preview.
        var keys = new[] { "capitalizeGenres", "stylesCustomTag", "genreIntelligence" };
        var subset = keys.Where(data.ContainsKey).ToDictionary(key => key, key => data[key]);
        return JsonSerializer.SerializeToElement(subset)
            .Deserialize<LocalAutoTagRunner.AutoTagRunnerConfig>(JsonSerializerOptions.Web);
    }

    /// <summary>Evaluates construction research against current cleaned file evidence without saving or writing.</summary>
    public async Task<StyleConstructionPreview?> GetStyleConstructionPreviewAsync(
        long trackId, CancellationToken cancellationToken = default)
    {
        var path = await _repository.GetTrackPrimaryFilePathAsync(trackId, cancellationToken);
        if (path is null || !File.Exists(path)) return null;
        var settings = await _store.GetSettingsAsync(cancellationToken);
        if (!settings.Enabled) return null;

        // Shares the cleanup stage with AutoTag and the cleanup preview, so the
        // evidence below describes the same cleanup those two would produce. The same
        // two documented absences apply: no AutoTag job context to carry forward from,
        // and no provider lookup.
        var context = await BuildResolutionContextAsync(
            settings,
            await ReadFileSnapshotAsync(path, settings, cancellationToken),
            preSnapshot: null,
            GenreIntelligenceLocationPolicy.StoredOnly,
            trackId,
            cancellationToken);

        var catalog = new PersonalGenreCatalog(context.CustomTaxa, context.Settings.TermEdits);
        var cleanup = context.Resolve();
        var snapshot = StyleConstructionEvidenceBuilder.Build(
            trackId, context.PostSnapshot, cleanup, catalog, context.Locks, context.Mappings, context.Rules,
            await BuildArtistIdentityAsync(trackId, cancellationToken),
            await BuildArtistLocationProvenanceAsync(trackId, cancellationToken));
        return StyleConstructionEvaluator.Evaluate(snapshot, StyleConstructionRuleCatalog.Default, catalog);
    }

    /// <summary>
    /// The track's artist identity, for construction evidence.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Production artist-scoped Style Construction evidence is currently
    /// entirely ineligible.</b> DeezSpoTag has no structured track-level
    /// artist-credit source carrying Main/Featured roles. The library binds a track
    /// to exactly one artist and does so through the album:
    /// <c>track → album → album.artist_id</c>. That identifies an <i>album</i>
    /// artist, which is not the track's main artist — a compilation credits every
    /// track to one album artist while each track has its own performer. Inferring
    /// <c>Main</c> from it would state something the data does not say, so
    /// <see cref="StyleConstructionArtistIdentity.Role"/> stays
    /// <see cref="ConstructionArtistRole.Unknown"/>.
    /// </para>
    /// <para>
    /// The consequence is stronger than "role-qualified predicates fail". Because
    /// this method also reports <see cref="ConstructionEvidenceScope.Artist"/>, and
    /// the evaluator requires a proven binding for any artist-scoped fact, every
    /// fact produced from an identity built here is rejected: by the scope gate when
    /// a rule allows only track scope, and by the artist-binding gate when a rule
    /// allows artist scope. Artist evidence therefore fails closed in production
    /// today, and this wiring exists so the identity and its provenance are
    /// inspectable and so a genuine track-credit source can be attached without
    /// changing the builder or the evaluator.
    /// </para>
    /// <para>
    /// The binding reference records how the artist was reached, so a later consumer
    /// can tell this weak album-artist binding from a genuine track-performer one.
    /// </para>
    /// </remarks>
    private async Task<StyleConstructionArtistIdentity?> BuildArtistIdentityAsync(
        long trackId,
        CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured) return null;
        var artistId = await _repository.GetArtistIdForTrackAsync(trackId, cancellationToken);
        if (artistId is not > 0) return null;

        return new StyleConstructionArtistIdentity(
            artistId.Value,
            ConstructionArtistRole.Unknown,
            $"library-album-artist:{artistId.Value}",
            ConstructionEvidenceScope.Artist);
    }

    /// <summary>
    /// Stored artist-location provenance for construction evidence.
    /// </summary>
    /// <remarks>
    /// Reads the manual override row only. No provider lookup, so rendering a
    /// preview stays read-only and offline. The provenance travels with the evidence
    /// so a future consumer can reason about where it came from; nothing today
    /// derives a term from it and no production rule is enabled.
    /// </remarks>
    private async Task<StyleConstructionArtistLocation?> BuildArtistLocationProvenanceAsync(
        long trackId,
        CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured || _artistLocationOverrides is null) return null;
        var artistId = await _repository.GetArtistIdForTrackAsync(trackId, cancellationToken);
        if (artistId is not > 0) return null;

        var stored = await _artistLocationOverrides.GetAsync(artistId.Value, cancellationToken);
        if (stored is null) return null;

        return new StyleConstructionArtistLocation(
            stored.Country, stored.City, null,
            ArtistLocation.ArtistLocationResolver.ManualSourceName,
            $"artist-location-override:{artistId.Value}",
            stored.UpdatedAt,
            "manual-override");
    }

    /// <summary>
    /// Resolves the shared genre-normalization preferences for this call.
    /// </summary>
    /// <remarks>
    /// The cached snapshot is used once it exists, which keeps the per-file AutoTag
    /// hot path off the database. Before that, and whenever the cache has failed to
    /// load, the store is read directly instead of falling back to the shipped
    /// defaults: silently reverting to defaults would let a user's block list stop
    /// applying, which is exactly the defect this preprocessing exists to remove.
    /// </remarks>
    private async Task<GenreNormalizationSnapshot> ResolveNormalizationAsync(CancellationToken cancellationToken)
    {
        if (_normalizationProvider is { IsLoaded: true })
        {
            return _normalizationProvider.Current;
        }

        try
        {
            var settings = await _store.GetSettingsAsync(cancellationToken);
            var custom = await _store.GetCustomTaxaAsync(cancellationToken);
            return GenreNormalizationSnapshot.Create(
                settings, catalog: new PersonalGenreCatalog(custom, settings.TermEdits));
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            // A database that cannot be read must not stop a classification. The
            // defaults are inert rather than destructive: no alias rewriting, and
            // the standard block list still applied.
            _logger.LogWarning(ex, "Genre normalization preferences could not be read; using defaults.");
            return GenreNormalizationSnapshot.Default;
        }
    }

    /// <summary>
    /// Merges the removals from both snapshots into one reportable list.
    /// </summary>
    /// <remarks>
    /// The same blocked value commonly appears in the file before and after
    /// AutoTag, and reporting it twice would make the decision trail read as if two
    /// separate tags had been dropped. The first occurrence wins, and the post-run
    /// state is checked first because that is the state being written.
    /// </remarks>
    private static IReadOnlyList<RemovedGenreTagValue> CollectRemovals(
        GenreNormalizationResult post,
        GenreNormalizationResult? pre)
    {
        // The composite key collapses the pair exactly as the earlier
        // "InputField:Value" string did, so distinct-by keeps the first
        // occurrence per key in encounter order.
        return post.Removed
            .Concat(pre?.Removed ?? Array.Empty<RemovedGenreTagValue>())
            .DistinctBy(
                removal => $"{removal.InputField}:{removal.Value}",
                StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The import identity of a decision: source value, target, field and action.
    /// Priority is deliberately excluded, matching the old mapping identity, so
    /// importing a preference edit does not create a second instruction.
    /// </summary>
    private static bool SameDecisionIdentity(
        PersonalGenreDecision left,
        PersonalGenreDecision right)
        => string.Equals(
               PersonalGenreTaxonomy.Normalize(left.SourceValue),
               PersonalGenreTaxonomy.Normalize(right.SourceValue),
               StringComparison.Ordinal)
           && string.Equals(
               (left.TargetTaxonId ?? string.Empty).Trim(),
               (right.TargetTaxonId ?? string.Empty).Trim(),
               StringComparison.OrdinalIgnoreCase)
           && left.InputField == right.InputField
           && left.Action == right.Action;
}

/// <summary>
/// A read-only normalization preview for one saved taxonomy row. The revision is
/// the settings revision the preview was computed from and must be echoed by the
/// approval, so a change made in another tab or host is rejected instead of
/// silently applied to a different vocabulary state.
/// </summary>
public sealed record PersonalGenreTaxonNormalizationReview(
    string SourceTaxonId,
    PersonalGenreSplitReview Review,
    string Revision);
