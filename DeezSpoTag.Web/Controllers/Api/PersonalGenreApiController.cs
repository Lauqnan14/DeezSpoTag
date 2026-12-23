using DeezSpoTag.Services.Genre;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace DeezSpoTag.Web.Controllers.Api;

[Route("api/personal-genre")]
[ApiController]
[Authorize]
[AutoValidateAntiforgeryToken]
public sealed class PersonalGenreApiController : ControllerBase
{
    private readonly PersonalGenreService _service;

    public PersonalGenreApiController(PersonalGenreService service)
    {
        _service = service;
    }

    internal static string FormatVocabularyDisplayName(string name)
        => DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner.CapitalizeGenre(name);

    [HttpGet("taxonomy")]
    public async Task<IActionResult> GetTaxonomy(CancellationToken cancellationToken, bool includeResearch = false)
    {
        var taxa = await _service.GetTaxonomyAsync(cancellationToken);

        // Research notes are shipped read-only data, but the vocabulary editor can
        // store a per-term override. Build the lookup once so a page of thousands of
        // terms does not re-scan the edits for every row.
        var settings = await _service.GetSettingsAsync(cancellationToken);
        var researchEdits = (settings.TermEdits ?? [])
            .Where(item => item.Research is not null)
            .ToDictionary(item => item.TaxonId, item => item.Research!, StringComparer.OrdinalIgnoreCase);

        // Three provenances, because "built in" no longer says enough: the original
        // 156 protected terms and the 3,745 generated from the researched master are
        // both protected, but they came from different places and the user should be
        // able to tell which is which. Only a term the user created is editable.
        var customIds = (await _service.GetCustomTaxaAsync(cancellationToken))
            .Select(item => item.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var coreIds = PersonalGenreTaxonomy.GetDefaultTaxa()
            .Select(item => item.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var editedIds = (settings.TermEdits ?? [])
            .Select(item => item.TaxonId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var normalizationTargetIds = (settings.Consolidations ?? [])
            .Select(rule => rule.TargetTaxonId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var normalizationValues = (settings.SplitRules ?? []).SelectMany(rule => rule.KeepCombined
                ? [rule.SourceValue] : rule.Parts)
            .Concat(PersonalAliasRules(settings).Select(rule => rule.Canonical));
        foreach (var value in normalizationValues)
        {
            var key = DeezSpoTag.Core.Utils.GenreTagAliasNormalizer.ToLookupKey(value);
            var target = taxa.FirstOrDefault(taxon => new[] { taxon.Id, taxon.Name }
                .Concat(taxon.Aliases ?? []).Any(label => DeezSpoTag.Core.Utils.GenreTagAliasNormalizer.ToLookupKey(label) == key));
            if (target is not null) normalizationTargetIds.Add(target.Id);
        }

        var researched = DeezSpoTag.Services.Genre.ResearchedGenreCatalog.Current;
        var geo = GenreResearchGeoCatalog.Current;

        return Ok(new
        {
            version = PersonalGenreResolver.Version,
            // The researched vocabulary that supplies Genre and Style recognition,
            // with the source it was generated from, so a user can see which
            // vocabulary a classification was actually made against.
            researched = new
            {
                researched.Version,
                researched.Genres,
                researched.Styles,
                researched.ParentEdges,
                researched.MultiParentTerms,
                AliasCount = researched.Aliases.Count,
                ExclusionCount = researched.ExclusionReasons.Count,
                AmbiguityCount = researched.AmbiguityReasons.Count,
                SourceSha256 = researched.SourceSha256,
                Sources = researched.Sources
            },
            // Explains where the values this stage interprets actually come from.
            input = "audio-file-tags",
            // The one authoritative source for the region vocabulary. The client
            // builds its navigation from this rather than repeating the names, so a
            // region added on the server appears without a matching client change.
            regions = PersonalGenreRegions.All.Select(region => new
            {
                slug = region.Slug,
                name = region.Name,
                order = region.Order,
                icon = region.Icon
            }),
            browseContinents = geo.BrowseContinents,
            countries = geo.Countries.Select(pair => new
            {
                slug = pair.Key,
                name = pair.Value,
                browseTab = geo.BrowseTabForCountry(pair.Key),
                // The existing SVG identifies Kosovo with the commonly used XK code.
                code = pair.Key == "kosovo" ? "XK" : geo.CountryDetails.GetValueOrDefault(pair.Key)?.Alpha2
            }).OrderBy(country => country.name, StringComparer.OrdinalIgnoreCase),
            taxa = taxa.Select(item =>
            {
                var shipped = researched.TryGetById(item.Id, out var term) ? term.Research : null;
                researchEdits.TryGetValue(item.Id, out var user);
                var countryIds = (user?.Countries ?? shipped?.MemberCountries ?? [])
                    .Select(geo.ResolveCountry).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var regionIds = (user?.RegionTokens ?? shipped?.RegionTokens ?? [])
                    .Select(geo.ResolveRegion).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                return new
                {
                    item.Id,
                    item.Name,
                    displayName = item.Kind is PersonalGenreTaxonKind.Genre or PersonalGenreTaxonKind.Style
                        ? FormatVocabularyDisplayName(item.Name)
                        : item.Name,
                    kind = item.Kind.ToString().ToLowerInvariant(),
                    item.ParentIds,
                    item.ContextOnly,
                    item.Aliases,
                    // Regional organization metadata. Null or empty means unscoped, which
                    // is how every universal term is expressed. It never affects resolution.
                    item.Regions,
                    // Core is the legacy protected vocabulary, Researched is the generated
                    // master, Custom is the user's own. Both protected origins are
                    // read-only; only Custom offers Edit and Delete.
                    origin = customIds.Contains(item.Id) || editedIds.Contains(item.Id) || normalizationTargetIds.Contains(item.Id)
                        ? "custom"
                        : (coreIds.Contains(item.Id) ? "core" : "researched"),
                    editable = customIds.Contains(item.Id),
                    builtIn = !customIds.Contains(item.Id),
                    countryIds,
                    browseScopes = geo.BrowseScopesFor(item.Regions, regionIds, countryIds),
                    research = includeResearch ? TryProjectResearch(shipped, user, countryIds, regionIds, geo) : null
                };
            })
        });
    }

    /// <summary>
    /// Projects the research notes for one term. A shipped record and a user
    /// override are merged field by field, so changing one note does not discard
    /// the others. An empty string or list in an override clears that field.
    /// </summary>
    private static object? TryProjectResearch(
        ResearchedGenreResearch? shipped,
        PersonalGenreResearchEdit? user,
        IReadOnlyList<string> countryIds,
        IReadOnlyList<string> regionIds,
        GenreResearchGeoCatalog geo)
    {
        if (shipped is null && user is null)
        {
            return null;
        }

        var labels = user?.Labels is { Count: > 0 }
            ? user.Labels
            : user?.Label is not null
                ? DeezSpoTag.Services.Genre.GenreAssociationCleaner.CleanLabels(user.Label)
                : shipped?.Labels?.Count > 0
                    ? shipped.Labels
                    : DeezSpoTag.Services.Genre.GenreAssociationCleaner.CleanLabels(shipped?.Label);
        var eraRanges = user?.Era is null
            ? shipped?.Era?.Ranges ?? []
            : DeezSpoTag.Services.Genre.ResearchedGenreCatalog.EraRangesFor(user.Era);
        var era = eraRanges.Count > 0
            ? DeezSpoTag.Services.Genre.GenreAssociationCleaner.FormatEra(eraRanges)
            : DeezSpoTag.Services.Genre.GenreAssociationCleaner.CleanEraLabel(user?.Era ?? shipped?.Era?.Label);
        var ranges = eraRanges
            .Select(range => new { range.Start, range.End }).ToArray();
        // Keep Places' existing display and override behavior.
        var places = user?.Places is { } userPlaces
            ? userPlaces.Select(place => new { slug = place, name = place }).ToArray()
            : shipped?.Places.Select(slug => new { slug, name = geo.PlaceName(slug) }).ToArray() ?? [];
        var countries = countryIds
            .Select(slug => new { slug, name = geo.CountryName(slug) }).ToArray();

        return new
        {
            Status = user?.Status ?? shipped?.Status,
            Label = user?.Label ?? shipped?.Label,
            Labels = labels,
            Era = string.IsNullOrWhiteSpace(era) ? null : new { Label = era, Ranges = ranges },
            RegionTokens = regionIds,
            Places = places,
            Countries = countries,
            shipped?.ResearchedKind,
            // Findings are read-only from the audited catalog. Sources are never
            // projected: they are not allowed in the app.
            Finding = shipped?.Finding
        };
    }

    [HttpGet("taxonomy/custom")]
    public async Task<IActionResult> GetCustomTaxa(CancellationToken cancellationToken)
        => Ok(await _service.GetCustomTaxaAsync(cancellationToken));

    [HttpPost("taxonomy/custom")]
    public async Task<IActionResult> UpsertCustomTaxon(
        [FromBody] PersonalGenreTaxon taxon,
        CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _service.UpsertCustomTaxonAsync(taxon, cancellationToken));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpDelete("taxonomy/custom/{taxonId}")]
    public async Task<IActionResult> DeleteCustomTaxon(
        string taxonId,
        CancellationToken cancellationToken)
    {
        try
        {
            await _service.DeleteCustomTaxonAsync(taxonId, cancellationToken);
            return NoContent();
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Read-only preview of the normalization review for one saved Genre/Style
    /// taxonomy row. It writes nothing; the returned revision must be echoed by
    /// the approval.
    /// </summary>
    [HttpGet("taxonomy/{taxonId}/normalization-review")]
    public async Task<IActionResult> GetTaxonNormalizationReview(
        string taxonId,
        CancellationToken cancellationToken)
    {
        try
        {
            var review = await _service.GetTaxonNormalizationReviewAsync(taxonId, cancellationToken);
            return review is null ? NotFound() : Ok(review);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }
    }

    [HttpGet("settings")]
    public async Task<IActionResult> GetSettings(CancellationToken cancellationToken)
    {
        // Contents and token come from the same row read, never from two reads
        // that a concurrent save could slip between.
        var (settings, revision) = await _service.GetSettingsWithRevisionAsync(cancellationToken);
        return Ok(new
        {
            settings.Enabled,
            settings.MaxGenres,
            settings.PreserveUnmappedTags,
            settings.IncludeParentGenres,
            // Genre normalization is owned here. The alias rules and block list are
            // returned as plain pairs/values so the client does not have to know
            // the storage shape, and so an empty list stays an empty list.
            settings.NormalizeGenreTags,
            genreTagAliasRules = settings.GenreTagAliasRules?
                .Select(rule => new { rule.Alias, rule.Canonical, rule.Enabled })
                .ToArray() ?? [],
            customGenreTagAliasRules = PersonalAliasRules(settings).ToArray(),
            genreTagBlockList = settings.EffectiveBlockList,
            termEdits = settings.TermEdits ?? [],
            spellingConventions = settings.SpellingConventions ?? [],
            advancedCompositeNormalization = settings.AdvancedCompositeNormalization,
            autoSplitKnownTags = settings.AutoSplitKnownTags,
            moodStyleOverlapBehavior = settings.EffectiveMoodStyleOverlapBehavior,
            splitRules = settings.SplitRules ?? [],
            consolidations = settings.Consolidations ?? [],
            compositeSeparators = settings.EffectiveCompositeSeparators,
            dataIssues = settings.DataIssues,
            dataIssuesRecovered = settings.DataIssuesRecoveredFromLastGood,
            revision = revision
        });
    }

    private static IEnumerable<PersonalGenreAliasRule> PersonalAliasRules(PersonalGenreSettings settings)
        => (settings.GenreTagAliasRules ?? []).Where(rule => settings.NormalizeGenreTags
            || !PersonalGenreSettings.DefaultAliasRules.Any(stock =>
                DeezSpoTag.Core.Utils.GenreTagAliasNormalizer.ToLookupKey(stock.Alias)
                    == DeezSpoTag.Core.Utils.GenreTagAliasNormalizer.ToLookupKey(rule.Alias)
                && string.Equals(stock.Canonical, rule.Canonical, StringComparison.Ordinal)));

    [HttpPost("settings")]
    public async Task<IActionResult> UpdateSettings(
        [FromBody] PersonalGenreSettingsRequest request,
        CancellationToken cancellationToken)
    {
        // Every field is nullable so an omitted one can be told apart from a
        // deliberate value. Without this, a client that only means to change the
        // genre count would send no normalization fields, and binding those onto
        // the settings record would read their defaults as an instruction: the
        // toggle would be turned off and the rules would be reset.
        var current = await _service.GetSettingsAsync(cancellationToken);

        if (request.MoodStyleOverlapBehavior is not null
            && !string.Equals(request.MoodStyleOverlapBehavior.Trim(), PersonalGenreSettings.MoodStyleOverlapReview, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(request.MoodStyleOverlapBehavior.Trim(), PersonalGenreSettings.MoodStyleOverlapBoth, StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new { error = "Mood/Style overlap behavior must be 'review' or 'both'." });
        }

        // Separators are a closed set of single characters. ":" is opt-in so a
        // colon value is offered for review only when the user enabled it.
        if (request.CompositeSeparators is not null
            && request.CompositeSeparators.Any(value => string.IsNullOrWhiteSpace(value)
                || value.Trim().Length != 1
                || !PersonalGenreSettings.AllowedCompositeSeparators.Contains(value.Trim())))
        {
            return BadRequest(new { error = "Composite separators must be single characters: / \\ & :." });
        }

        // A term edit may only reference values the app actually knows. The row
        // editor offers closed lists; this is the matching server-side guard.
        if (request.TermEdits is not null)
        {
            var edits = request.TermEdits.ToArray();
            var custom = await _service.GetCustomTaxaAsync(cancellationToken);
            PersonalGenreCatalog catalog;
            try
            {
                catalog = new PersonalGenreCatalog(custom, edits);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(new { error = ex.Message });
            }
            // Legacy compatibility comes from what is already stored, not from
            // the incoming payload, or a client could seed its own allowed values.
            var options = PersonalGenreOptions.Build(catalog, current.ControlledVocabulary, current.TermEdits);
            var invalid = PersonalGenreOptions.FirstInvalidValue(edits, options);
            if (invalid is not null)
            {
                return BadRequest(new { error = invalid });
            }
            foreach (var edit in edits.Where(item => !string.IsNullOrWhiteSpace(item.OriginalName)))
            {
                if (!catalog.TryGetById(edit.TaxonId, out var taxon)
                    || !string.Equals(taxon.Name, edit.OriginalName, StringComparison.Ordinal))
                {
                    return BadRequest(new
                    {
                        error = $"Original name '{edit.OriginalName}' is already used by another term."
                    });
                }
            }
        }

        // Split and consolidation targets come from closed pickers; enforce that
        // every stored preference still points at real musical terms.
        if (request.SplitRules is not null || request.Consolidations is not null)
        {
            var custom = await _service.GetCustomTaxaAsync(cancellationToken);
            PersonalGenreCatalog catalog;
            try
            {
                catalog = new PersonalGenreCatalog(
                    custom, request.TermEdits?.ToArray() ?? current.TermEdits);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(new { error = ex.Message });
            }
            foreach (var rule in request.SplitRules ?? [])
            {
                // Rules already stored verbatim (save/toggle/delete management
                // re-sends the whole collection) stay manageable exactly as
                // stored, including one-part outcomes and preserved unknown
                // parts created internally. New or changed rules below are
                // still validated strictly.
                var isExistingRule = (current.SplitRules ?? []).Any(existing =>
                    string.Equals(existing.SourceValue, rule.SourceValue, StringComparison.OrdinalIgnoreCase)
                    && existing.KeepCombined == rule.KeepCombined
                    && existing.Parts.SequenceEqual(rule.Parts, StringComparer.OrdinalIgnoreCase));
                if (isExistingRule) continue;
                if (string.IsNullOrWhiteSpace(rule.SourceValue) || (!rule.KeepCombined && rule.Parts.Count < 2))
                {
                    return BadRequest(new { error = "A split rule needs a source value and at least two parts." });
                }
                foreach (var part in rule.Parts)
                {
                    if (!catalog.TryMatch(part, out var taxon)
                        || taxon.Kind is not (PersonalGenreTaxonKind.Genre or PersonalGenreTaxonKind.Style))
                    {
                        return BadRequest(new { error = $"Split part '{part}' is not a known Genre or Style." });
                    }
                }
            }
            foreach (var consolidation in request.Consolidations ?? [])
            {
                if (!catalog.TryGetById(consolidation.TargetTaxonId, out var target)
                    || target.Kind is not (PersonalGenreTaxonKind.Genre or PersonalGenreTaxonKind.Style))
                {
                    return BadRequest(new { error = $"Consolidation target '{consolidation.TargetTaxonId}' is not a known Genre or Style." });
                }
            }
        }

        var merged = new PersonalGenreSettings(
            request.Enabled ?? current.Enabled,
            request.MaxGenres ?? current.MaxGenres,
            request.PreserveUnmappedTags ?? current.PreserveUnmappedTags,
            request.IncludeParentGenres ?? current.IncludeParentGenres,
            request.NormalizeGenreTags ?? current.NormalizeGenreTags,
            request.GenreTagAliasRules?.ToArray() ?? current.GenreTagAliasRules,
            request.GenreTagBlockList?.ToArray() ?? current.GenreTagBlockList,
            request.TermEdits?.ToArray() ?? current.TermEdits,
            request.SpellingConventions?.ToArray() ?? current.SpellingConventions,
            current.ControlledVocabulary,
            request.AdvancedCompositeNormalization ?? current.AdvancedCompositeNormalization,
            request.SplitRules?.ToArray() ?? current.SplitRules,
            request.Consolidations?.ToArray() ?? current.Consolidations,
            request.CompositeSeparators is null
                ? current.CompositeSeparators
                : request.CompositeSeparators.Select(value => value.Trim()).Distinct().ToArray(),
            AutoSplitKnownTags: request.AutoSplitKnownTags ?? current.AutoSplitKnownTags,
            MoodStyleOverlapBehavior: request.MoodStyleOverlapBehavior ?? current.MoodStyleOverlapBehavior);

        try
        {
            await _service.SaveSettingsAsync(merged, cancellationToken, request.ExpectedRevision);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }
        return await GetSettings(cancellationToken);
    }

    /// <summary>
    /// Combined values flagged for an optional, user-approved split. Component
    /// reviews are computed from the stored raw values, including older Unknown
    /// rows that were recorded without split parts.
    /// </summary>
    [HttpGet("composite-proposals")]
    public async Task<IActionResult> GetCompositeProposals(
        [FromQuery] string? status = null,
        CancellationToken cancellationToken = default)
    {
        var proposals = await _service.GetCompositeProposalsAsync(status, cancellationToken);
        var reviews = (await _service.GetSplitReviewsAsync(proposals, cancellationToken))
            .ToDictionary(item => item.Signature, StringComparer.Ordinal);
        return Ok(proposals.Select(item =>
        {
            reviews.TryGetValue(item.Signature, out var review);
            return new
            {
                item.Signature,
                item.RawValue,
                item.Parts,
                item.Occurrences,
                item.Fields,
                item.FirstSeenUtc,
                item.LastSeenUtc,
                item.Status,
                item.SourceValues,
                item.Kind,
                item.ComponentDecisions,
                components = review?.Components ?? [],
                splitSuggested = review?.SplitSuggested ?? false
            };
        }));
    }

    /// <summary>
    /// Applies one independent decision per component of a split review in a single
    /// revision-checked write. A missing component is a validation error, never an
    /// implicit drop. Exactly one source discriminator identifies the review: the
    /// proposal signature for flagged values, or the taxonomy row id for an
    /// explicit normalization.
    /// </summary>
    [HttpPost("composite-proposals/apply-split")]
    public async Task<IActionResult> ApplySplit(
        [FromBody] PersonalGenreSplitApplyRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null || request.Components is null || request.Components.Count == 0)
        {
            return BadRequest(new { error = "A split review needs a source and a decision for every component." });
        }

        var hasSignature = !string.IsNullOrWhiteSpace(request.Signature);
        var hasSourceTaxon = !string.IsNullOrWhiteSpace(request.SourceTaxonId);
        if (hasSignature == hasSourceTaxon)
        {
            return BadRequest(new
            {
                error = "A split review needs exactly one source: a proposal signature or a taxonomy row."
            });
        }
        if (hasSourceTaxon && string.IsNullOrWhiteSpace(request.ExpectedRevision))
        {
            return BadRequest(new
            {
                error = "A taxonomy normalization needs the revision returned by its preview."
            });
        }

        var decisions = request.Components.Select(component => new PersonalGenreComponentDecision(
            component.Raw ?? string.Empty,
            component.Action ?? string.Empty,
            component.TargetTaxonId,
            component.Name,
            component.Kind,
            component.ParentIds,
            component.Aliases,
            component.Regions)).ToArray();
        try
        {
            var applied = hasSourceTaxon
                ? await _service.ApplyTaxonNormalizationAsync(
                    request.SourceTaxonId!, decisions, request.ExpectedRevision!, cancellationToken)
                : await _service.ApplySplitDecisionsAsync(
                    request.Signature!, decisions, request.ExpectedRevision, cancellationToken);
            return applied ? Ok() : NotFound();
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Applies Auto-Split Known Tags to one pending proposal (the save-time
    /// analysis the UI animates tag by tag). Unknown pieces remain flagged as
    /// their own proposals; the whole composite is closed as accepted.
    /// </summary>
    [HttpPost("composite-proposals/auto-split")]
    public async Task<IActionResult> AutoSplitProposal(
        [FromBody] PersonalGenreAutoSplitRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Signature))
        {
            return BadRequest(new { error = "An auto-split needs a proposal signature." });
        }

        var outcome = await _service.ApplyAutoSplitProposalAsync(request.Signature, cancellationToken);
        return Ok(new
        {
            signature = request.Signature,
            applied = outcome.Applied,
            hasUnknownPieces = outcome.HasUnknownPieces,
            unknownPieces = outcome.UnknownPieces,
            parts = outcome.Parts
        });
    }

    [HttpPost("composite-proposals/accept")]
    public async Task<IActionResult> AcceptCompositeProposal(
        [FromBody] PersonalGenreCompositeProposalDecision request,
        CancellationToken cancellationToken)
    {
        var accepted = await _service.AcceptCompositeProposalAsync(
            request.Signature ?? string.Empty, cancellationToken);
        return accepted ? Ok() : NotFound();
    }

    [HttpPost("composite-proposals/keep")]
    public async Task<IActionResult> KeepCompositeProposalCombined(
        [FromBody] PersonalGenreCompositeProposalDecision request,
        CancellationToken cancellationToken)
    {
        var kept = await _service.KeepCompositeProposalCombinedAsync(
            request.Signature ?? string.Empty, cancellationToken);
        return kept ? Ok() : NotFound();
    }

    [HttpPost("composite-proposals/ignore")]
    public async Task<IActionResult> IgnoreCompositeProposal(
        [FromBody] PersonalGenreCompositeProposalDecision request,
        CancellationToken cancellationToken)
    {
        var ignored = await _service.IgnoreCompositeProposalAsync(
            request.Signature ?? string.Empty, cancellationToken);
        return ignored ? Ok() : NotFound();
    }

    /// <summary>Decisions for an observed unknown term in the same review table.</summary>
    [HttpPost("composite-proposals/add-genre")]
    public async Task<IActionResult> AddUnknownAsGenre(
        [FromBody] PersonalGenreCompositeProposalDecision request,
        CancellationToken cancellationToken)
    {
        try
        {
            var added = await _service.AddUnknownAsTaxonAsync(
                request.Signature ?? string.Empty, PersonalGenreTaxonKind.Genre,
                request.ExpectedRevision, cancellationToken);
            return added ? Ok() : NotFound();
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }
    }

    [HttpPost("composite-proposals/add-style")]
    public async Task<IActionResult> AddUnknownAsStyle(
        [FromBody] PersonalGenreCompositeProposalDecision request,
        CancellationToken cancellationToken)
    {
        try
        {
            var added = await _service.AddUnknownAsTaxonAsync(
                request.Signature ?? string.Empty, PersonalGenreTaxonKind.Style,
                request.ExpectedRevision, cancellationToken);
            return added ? Ok() : NotFound();
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }
    }

    /// <summary>Decisions for an observed unknown term in the same review table.</summary>
    [HttpPost("composite-proposals/add-mood")]
    public async Task<IActionResult> AddUnknownAsMood(
        [FromBody] PersonalGenreCompositeProposalDecision request,
        CancellationToken cancellationToken)
    {
        try
        {
            var added = await _service.AddUnknownAsTaxonAsync(
                request.Signature ?? string.Empty, PersonalGenreTaxonKind.Mood,
                request.ExpectedRevision, cancellationToken);
            return added ? Ok() : NotFound();
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }
    }

    /// <summary>Records a Both decision: the term is a Style and a Mood.</summary>
    [HttpPost("composite-proposals/add-both")]
    public async Task<IActionResult> AddUnknownAsBoth(
        [FromBody] PersonalGenreCompositeProposalDecision request,
        CancellationToken cancellationToken)
    {
        try
        {
            var added = await _service.AddUnknownAsBothAsync(
                request.Signature ?? string.Empty,
                request.ExpectedRevision, cancellationToken);
            return added ? Ok() : NotFound();
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }
    }

    [HttpPost("composite-proposals/map")]
    public async Task<IActionResult> MapUnknown(
        [FromBody] PersonalGenreCompositeProposalDecision request,
        CancellationToken cancellationToken)
    {
        try
        {
            var mapped = await _service.MapUnknownToTaxonAsync(
                request.Signature ?? string.Empty, request.TargetTaxonId ?? string.Empty,
                request.ExpectedRevision, cancellationToken);
            return mapped ? Ok() : BadRequest(new { error = "Unknown proposal or mapping target." });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }
    }

    [HttpPost("composite-proposals/block")]
    public async Task<IActionResult> BlockProposal(
        [FromBody] PersonalGenreCompositeProposalDecision request,
        CancellationToken cancellationToken)
    {
        try
        {
            var blocked = await _service.BlockProposalAsync(
                request.Signature ?? string.Empty, request.ExpectedRevision, cancellationToken);
            return blocked ? Ok() : NotFound();
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }
    }

    /// <summary>The closed lists the vocabulary row editors select from.</summary>
    [HttpGet("vocabulary-options")]
    public async Task<IActionResult> GetVocabularyOptions(CancellationToken cancellationToken)
        => Ok(await _service.GetVocabularyOptionsAsync(cancellationToken));

    /// <summary>
    /// Step one of adding a value: create it in the user's controlled vocabulary
    /// so it can then be selected in a row.
    /// </summary>
    [HttpPost("vocabulary-options")]
    public async Task<IActionResult> AddVocabularyOption(
        [FromBody] PersonalGenreVocabularyOptionRequest request,
        CancellationToken cancellationToken)
    {
        var kind = request.Kind?.Trim().ToLowerInvariant();
        var slug = request.Slug?.Trim();
        var name = request.Name?.Trim();
        if (kind is not ("label" or "era" or "region" or "place" or "country"))
        {
            return BadRequest(new { error = "Unknown vocabulary option kind." });
        }
        if (string.IsNullOrWhiteSpace(slug) || string.IsNullOrWhiteSpace(name))
        {
            return BadRequest(new { error = "An ID and a display name are required." });
        }

        var current = await _service.GetSettingsAsync(cancellationToken);
        var existing = current.ControlledVocabulary ?? new PersonalGenreControlledVocabulary();
        var option = new PersonalGenreVocabularyOption(slug, name);

        IReadOnlyList<PersonalGenreVocabularyOption>? labels = existing.Labels;
        IReadOnlyList<PersonalGenreVocabularyOption>? eras = existing.Eras;
        IReadOnlyList<PersonalGenreVocabularyOption>? regions = existing.Regions;
        IReadOnlyList<PersonalGenreVocabularyOption>? places = existing.Places;
        IReadOnlyList<PersonalGenreVocabularyOption>? countries = existing.Countries;
        switch (kind)
        {
            case "label": labels = Add(labels, option); break;
            case "era": eras = Add(eras, option); break;
            case "region": regions = Add(regions, option); break;
            case "place": places = Add(places, option); break;
            case "country": countries = Add(countries, option); break;
        }

        await _service.SaveSettingsAsync(current with
        {
            ControlledVocabulary = new PersonalGenreControlledVocabulary(labels, eras, regions, places, countries)
        }, cancellationToken);
        return Ok(await _service.GetVocabularyOptionsAsync(cancellationToken));
    }

    private static IReadOnlyList<PersonalGenreVocabularyOption> Add(
        IReadOnlyList<PersonalGenreVocabularyOption>? existing,
        PersonalGenreVocabularyOption option)
        => (existing ?? [])
            .Append(option)
            .GroupBy(item => item.Slug, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.Last())
            .ToArray();

    [HttpGet("mappings")]
    public async Task<IActionResult> GetMappings(CancellationToken cancellationToken)
        => Ok(await _service.GetMappingsAsync(cancellationToken));

    [HttpPost("mappings")]
    public async Task<IActionResult> UpsertMapping(
        [FromBody] PersonalGenreMapping mapping,
        CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _service.UpsertMappingAsync(mapping, cancellationToken));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpDelete("mappings/{id:long}")]
    public async Task<IActionResult> DeleteMapping(long id, CancellationToken cancellationToken)
    {
        await _service.DeleteMappingAsync(id, cancellationToken);
        return NoContent();
    }

    [HttpGet("rules")]
    public async Task<IActionResult> GetRules(CancellationToken cancellationToken)
        => Ok(await _service.GetRulesAsync(cancellationToken));

    [HttpPost("rules")]
    public async Task<IActionResult> UpsertRule(
        [FromBody] PersonalGenreRule rule,
        CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _service.UpsertRuleAsync(rule, cancellationToken));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpDelete("rules/{id:long}")]
    public async Task<IActionResult> DeleteRule(long id, CancellationToken cancellationToken)
    {
        await _service.DeleteRuleAsync(id, cancellationToken);
        return NoContent();
    }

    /// <summary>
    /// Style Construction decisions. This is the unified replacement for the
    /// mapping and rule tables above; those endpoints remain as compatibility
    /// views of the same rows.
    /// </summary>
    [HttpGet("decisions")]
    public async Task<IActionResult> GetDecisions(CancellationToken cancellationToken)
        => Ok((await _service.GetDecisionsAsync(cancellationToken)).Select(ProjectDecision).ToArray());

    [HttpPost("decisions")]
    public async Task<IActionResult> UpsertDecision(
        [FromBody] PersonalGenreDecisionRequest request,
        CancellationToken cancellationToken)
    {
        // The wire action is the existing PersonalGenreMappingAction value:
        // 0 Map, 1 ContextOnly, 2 Ignore, 3 Ambiguous. No new numbers.
        if (request.Action is < 0 or > 3)
        {
            return BadRequest(new { error = "Unknown decision action." });
        }

        PersonalGenreTaxonKind? inputField = null;
        if (!string.IsNullOrWhiteSpace(request.InputField))
        {
            if (!Enum.TryParse<PersonalGenreTaxonKind>(request.InputField.Trim(), ignoreCase: true, out var parsed))
            {
                return BadRequest(new { error = $"Unknown decision input field '{request.InputField}'." });
            }

            inputField = parsed;
        }

        try
        {
            var saved = await _service.UpsertDecisionAsync(
                new PersonalGenreDecision(
                    request.Id,
                    request.SourceValue ?? string.Empty,
                    request.TargetTaxonId,
                    inputField,
                    request.Priority,
                    request.Enabled ?? true,
                    (PersonalGenreMappingAction)request.Action,
                    string.Equals(request.Origin, "rule", StringComparison.OrdinalIgnoreCase) ? "rule" : "mapping"),
                cancellationToken);
            return Ok(ProjectDecision(saved));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpDelete("decisions/{id:long}")]
    public async Task<IActionResult> DeleteDecision(long id, CancellationToken cancellationToken)
    {
        await _service.DeleteDecisionAsync(id, cancellationToken);
        return NoContent();
    }

    /// <summary>
    /// The fixed UI contract: action is an int, inputField is a lower-case string
    /// or null, and origin is "mapping" or "rule".
    /// </summary>
    internal static object ProjectDecision(PersonalGenreDecision decision)
        => new
        {
            id = decision.Id,
            sourceValue = decision.SourceValue,
            inputField = decision.InputField?.ToString().ToLowerInvariant(),
            targetTaxonId = decision.TargetTaxonId,
            action = (int)decision.Action,
            origin = decision.Origin,
            priority = decision.Priority,
            enabled = decision.Enabled
        };

    [HttpGet("configuration/export")]
    public async Task<IActionResult> ExportConfiguration(CancellationToken cancellationToken)
        => Ok(await _service.ExportConfigurationAsync(cancellationToken));

    [HttpPost("configuration/import")]
    public async Task<IActionResult> ImportConfiguration(
        [FromBody] PersonalGenreConfiguration configuration,
        CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _service.ImportConfigurationAsync(configuration, cancellationToken));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpGet("scopes/{scopeType}/{scopeId:long}/locks")]
    public async Task<IActionResult> GetScopedLocks(
        string scopeType,
        long scopeId,
        CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _service.GetScopedLocksAsync(scopeType, scopeId, cancellationToken));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPost("scopes/{scopeType}/{scopeId:long}/locks")]
    public async Task<IActionResult> SaveScopedLock(
        string scopeType,
        long scopeId,
        [FromBody] PersonalGenreLockRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _service.SaveScopedLockAsync(
                new PersonalGenreScopedLock(scopeType, scopeId, request.TaxonId, request.Enabled ?? true),
                cancellationToken));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpDelete("scopes/{scopeType}/{scopeId:long}/locks/{taxonId}")]
    public async Task<IActionResult> DeleteScopedLock(
        string scopeType,
        long scopeId,
        string taxonId,
        CancellationToken cancellationToken)
    {
        try
        {
            await _service.DeleteScopedLockAsync(scopeType, scopeId, taxonId, cancellationToken);
            return NoContent();
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpGet("tracks/{trackId:long}/scope")]
    public async Task<IActionResult> GetTrackScope(long trackId, CancellationToken cancellationToken)
    {
        var scope = await _service.GetTrackScopeAsync(trackId, cancellationToken);
        return scope is null ? NotFound() : Ok(scope);
    }

    [HttpGet("tracks/{trackId:long}/history")]
    public async Task<IActionResult> GetTrackHistory(
        long trackId,
        [FromQuery] int limit = 20,
        CancellationToken cancellationToken = default)
        => Ok(await _service.GetTrackHistoryAsync(trackId, limit, cancellationToken));

    [HttpPost("rebuild")]
    public async Task<IActionResult> Rebuild(
        [FromQuery] long afterTrackId = 0,
        [FromQuery] int batchSize = 200,
        CancellationToken cancellationToken = default)
        => Ok(await _service.RebuildBatchAsync(afterTrackId, batchSize, cancellationToken));

    [HttpGet("tracks/{trackId:long}/locks")]
    public async Task<IActionResult> GetLocks(long trackId, CancellationToken cancellationToken)
        => Ok(await _service.GetLocksAsync(trackId, cancellationToken));

    [HttpPost("tracks/{trackId:long}/locks")]
    public async Task<IActionResult> SaveLock(
        long trackId,
        [FromBody] PersonalGenreLockRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _service.SaveLockAndResolveAsync(
                new PersonalGenreLock(trackId, request.TaxonId, request.Enabled ?? true),
                cancellationToken);
            return result is null ? NotFound() : Ok(result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpDelete("tracks/{trackId:long}/locks/{taxonId}")]
    public async Task<IActionResult> DeleteLock(
        long trackId,
        string taxonId,
        CancellationToken cancellationToken)
    {
        var result = await _service.DeleteLockAndResolveAsync(trackId, taxonId, cancellationToken);
        return result is null ? NotFound() : Ok(result);
    }

    [HttpGet("tracks/{trackId:long}")]
    public async Task<IActionResult> GetTrack(long trackId, CancellationToken cancellationToken)
    {
        var result = await _service.GetTrackResultAsync(trackId, cancellationToken);
        return result is null ? NotFound() : Ok(result);
    }

    /// <summary>
    /// Reports what Genre Cleanup would change in a file's tags, without writing it.
    /// </summary>
    /// <remarks>
    /// This is the review surface for the cleanup decision: what the file holds now,
    /// what it would hold afterwards, and which values moved, were canonicalized,
    /// were removed or were preserved as unknown. It reads the file and produces no
    /// side effect; the write stays where it already was, in an enabled AutoTag run.
    /// </remarks>
    [HttpGet("tracks/{trackId:long}/cleanup-preview")]
    public async Task<IActionResult> GetCleanupPreview(
        long trackId, CancellationToken cancellationToken, [FromQuery] string? profileId = null)
    {
        var preview = await _service.GetCleanupPreviewAsync(trackId, cancellationToken, profileId);
        return preview is null ? NotFound() : Ok(preview);
    }

    /// <summary>Returns auditable construction decisions without writing tags or saving a resolution.</summary>
    [HttpGet("tracks/{trackId:long}/construction-preview")]
    public async Task<IActionResult> GetStyleConstructionPreview(long trackId, CancellationToken cancellationToken)
    {
        var preview = await _service.GetStyleConstructionPreviewAsync(trackId, cancellationToken);
        return preview is null ? NotFound() : Ok(preview);
    }

    /// <summary>
    /// Re-resolves a track from its audio file.
    ///
    /// This reads the file's tags. It does not consult analysis results, provider
    /// metadata or any stored evidence, so what it reports always describes the
    /// file as it is now.
    /// </summary>
    [HttpPost("tracks/{trackId:long}/resolve")]
    public async Task<IActionResult> ResolveTrack(long trackId, CancellationToken cancellationToken)
    {
        var result = await _service.ResolveTrackAsync(trackId, cancellationToken);
        return result is null ? NotFound() : Ok(result);
    }
}

public sealed class PersonalGenreLockRequest
{
    public string TaxonId { get; set; } = string.Empty;
    public bool? Enabled { get; set; }
}

/// <summary>
/// The settings write request, with every field optional.
/// </summary>
/// <remarks>
/// This is deliberately not <see cref="PersonalGenreSettings"/>. That record is
/// fully populated, so an omitted field would bind to its default and be
/// indistinguishable from a value the user actually chose — which for
/// <c>NormalizeGenreTags</c> means false. A partial write has to be able to say
/// "I am not touching this one", so the transport type is where nullability
/// belongs.
/// </remarks>
public sealed class PersonalGenreSettingsRequest
{
    public bool? Enabled { get; set; }

    public int? MaxGenres { get; set; }

    public bool? PreserveUnmappedTags { get; set; }

    public bool? IncludeParentGenres { get; set; }

    public bool? NormalizeGenreTags { get; set; }

    public List<PersonalGenreAliasRule>? GenreTagAliasRules { get; set; }

    public List<string>? GenreTagBlockList { get; set; }

    public List<PersonalGenreTermEdit>? TermEdits { get; set; }

    public List<PersonalGenreSpellingConvention>? SpellingConventions { get; set; }

    public bool? AdvancedCompositeNormalization { get; set; }

    public bool? AutoSplitKnownTags { get; set; }

    /// <summary>"review" (flag overlaps) or "both" (write Style and Mood). Null leaves the stored choice alone.</summary>
    public string? MoodStyleOverlapBehavior { get; set; }

    public List<PersonalGenreSplitRule>? SplitRules { get; set; }

    public List<PersonalGenreConsolidation>? Consolidations { get; set; }

    /// <summary>Single-character split triggers; null leaves the stored choice alone.</summary>
    public List<string>? CompositeSeparators { get; set; }

    /// <summary>
    /// The revision returned by the last GET. When supplied, the write is rejected
    /// with 409 if another tab or host saved in the meantime.
    /// </summary>
    public string? ExpectedRevision { get; set; }
}

/// <summary>
/// The write shape for one Style Construction decision. Id zero creates, a
/// positive id updates. A null inputField means the decision applies in any
/// field; action uses the existing mapping-action numbers (0-3).
/// </summary>
public sealed class PersonalGenreDecisionRequest
{
    public long Id { get; set; }

    public string? SourceValue { get; set; }

    public string? InputField { get; set; }

    public string? TargetTaxonId { get; set; }

    public int Action { get; set; }

    /// <summary>"mapping" for an interpretation, "rule" for an explicit override.</summary>
    public string? Origin { get; set; }

    public int Priority { get; set; } = 100;

    public bool? Enabled { get; set; }
}

/// <summary>Request to apply Auto-Split Known Tags to one pending proposal.</summary>
public sealed class PersonalGenreAutoSplitRequest
{
    public string? Signature { get; set; }
}

/// <summary>A decision about one proposed combined-value split.</summary>
public sealed class PersonalGenreCompositeProposalDecision
{
    public string? Signature { get; set; }

    /// <summary>Proposal kind from the review row: combined (default) or unknown.</summary>
    public string? Kind { get; set; }

    /// <summary>Target taxon for a Map decision on an unknown term.</summary>
    public string? TargetTaxonId { get; set; }

    /// <summary>Settings revision observed when the review row was rendered.</summary>
    public string? ExpectedRevision { get; set; }
}

/// <summary>One independent decision in an approved split review.</summary>
public sealed class PersonalGenreSplitApplyRequest
{
    /// <summary>Flagged-proposal discriminator. Mutually exclusive with SourceTaxonId.</summary>
    public string? Signature { get; set; }

    /// <summary>Taxonomy-row discriminator. Mutually exclusive with Signature.</summary>
    public string? SourceTaxonId { get; set; }

    /// <summary>Required for a taxonomy row: the revision its preview returned.</summary>
    public string? ExpectedRevision { get; set; }

    public List<PersonalGenreComponentDecisionRequest>? Components { get; set; }
}

public sealed class PersonalGenreComponentDecisionRequest
{
    public string? Raw { get; set; }

    public string? Action { get; set; }

    /// <summary>The editor's ID for an add, or the existing taxon ID for a map.</summary>
    public string? TargetTaxonId { get; set; }

    public string? Name { get; set; }

    public string? Kind { get; set; }

    public List<string>? ParentIds { get; set; }

    public List<string>? Aliases { get; set; }

    public List<string>? Regions { get; set; }
}

/// <summary>A value the user is adding to one of the closed pickers.</summary>
public sealed class PersonalGenreVocabularyOptionRequest
{
    public string? Kind { get; set; }
    public string? Slug { get; set; }
    public string? Name { get; set; }
}
