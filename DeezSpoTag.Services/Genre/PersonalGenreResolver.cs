namespace DeezSpoTag.Services.Genre;

/// <summary>
/// Interprets the semantic tags read from an audio file.
///
/// The resolver is deliberately provider-agnostic. It never learns which service
/// produced a value, because by the time it runs the file is the only input:
/// AutoTag has already written whatever its platforms decided, and the job here
/// is to say what those values <em>mean</em> under the user's taxonomy.
///
/// What survives from the earlier provider-based design is the precedence chain
/// and the user's own vocabulary. What is gone is the authority model: there is
/// no way to weigh one source against another, because there are no sources.
///
/// <para><b>The stages, in the order they actually run.</b></para>
///
/// <para>PREPROCESS, performed by <see cref="GenreNormalizationPreprocessor"/>
/// before this resolver is called at all and never inside it:</para>
/// <list type="number">
/// <item>Shared Genre Normalization: the user's alias preferences, composite
/// splitting and deduplication.</item>
/// <item>Shared block rules: the user's blocked values, including the shipped
/// defaults.</item>
/// </list>
///
/// <para>THEN CLASSIFY, in this order:</para>
/// <list type="number">
/// <item>Unified Style Construction decision: one user instruction, ordered by
/// priority, with Map, ContextOnly, Ignore or Ambiguous as its action. Migrated
/// rules keep their priority and still report an applied rule id.</item>
/// <item>Researched exclusion: the master decided this is not a Genre or a Style.</item>
/// <item>Researched ambiguity: the master has held this term.</item>
/// <item>Canonical and alias recognition against the taxonomy.</item>
/// <item>Preserved unknown.</item>
/// </list>
///
/// <para>A blocked identity is removed before classification and cannot be recreated
/// by an alias, a mapping, a rule, or parent derivation. A lock is an explicit user
/// assignment and may still place that identity. The final filter drops every other
/// blocked classification before the resolution becomes authoritative.</para>
///
/// <para>POST-CLASSIFICATION:</para>
/// <list type="bullet">
/// <item>Locks, at track over album over artist precedence.</item>
/// <item>Parent-genre derivation, when the user asked for it.</item>
/// </list>
///
/// <para>No stage constructs a Style from metadata. Location, era, label and the
/// rest are recorded against a decision for auditing only; inferring a term from them
/// is a separate objective and is deliberately absent.</para>
/// </summary>
public static class PersonalGenreResolver
{
    public const string Version = "personal-genre-file-v2";

    /// <summary>
    /// Storage provenance of a decision row. Kept distinct from the action and
    /// priority so a migrated rule is still reported as an applied rule.
    /// </summary>
    private const string RuleOrigin = "rule";

    public static PersonalGenreResolution Resolve(
        IReadOnlyList<GenreTagObservation>? observations,
        IReadOnlyList<PersonalGenreMapping>? mappings = null,
        IReadOnlyList<PersonalGenreRule>? rules = null,
        IReadOnlyList<PersonalGenreLock>? locks = null,
        IReadOnlyList<PersonalGenreTaxon>? customTaxa = null,
        PersonalGenreSettings? settings = null,
        IReadOnlyList<GenreArtistLocationContext>? artistLocations = null,
        IReadOnlyList<GenreTagObservation>? originalObservations = null,
        IReadOnlyList<RemovedGenreTagValue>? removedByNormalization = null,
        IReadOnlyCollection<string>? blockedIdentities = null,
        IReadOnlyList<PersonalGenreTermEdit>? termEdits = null,
        // The unified input, last so every caller written before this model
        // existed keeps its positional arguments. When supplied, decisions are
        // the only user overrides consulted; mappings and rules stay accepted
        // as a compatibility input.
        IReadOnlyList<PersonalGenreDecision>? decisions = null)
    {
        settings ??= new PersonalGenreSettings();
        var blockedKeys = BuildBlockedKeys(blockedIdentities);
        var effective = (observations ?? Array.Empty<GenreTagObservation>())
            .Where(item => !string.IsNullOrWhiteSpace(item.RawValue))
            .Select((item, index) => item with
            {
                RawValue = item.RawValue.Trim(),
                Order = item.Order == 0 ? index : item.Order
            })
            .ToList();

        var catalog = new PersonalGenreCatalog(customTaxa, termEdits);
        var effectiveDecisions = decisions?.ToArray()
            ?? (mappings ?? Array.Empty<PersonalGenreMapping>())
                .Select(item => new PersonalGenreDecision(
                    item.Id, item.MatchValue, item.TargetTaxonId, item.InputField,
                    item.Priority, item.Enabled, item.Action, "mapping"))
                .Concat((rules ?? Array.Empty<PersonalGenreRule>())
                .Select(item => new PersonalGenreDecision(
                    item.Id, item.MatchValue, item.TargetTaxonId, item.InputField,
                    item.Priority, item.Enabled, PersonalGenreMappingAction.Map, RuleOrigin)))
                .ToArray();

        // Values the shared Genre Normalization preferences removed are recorded
        // before classification runs, so a blocked value appears in the decision
        // trail as a deliberate removal rather than simply being absent. Index
        // continues past the surviving values so a decision index keeps pointing at
        // the same observation it always did.
        var removalDecisions = new List<PersonalGenreEvidenceDecision>();
        var removalOffset = effective.Count;
        var removalIndex = 0;
        foreach (var removed in removedByNormalization ?? Array.Empty<RemovedGenreTagValue>())
        {
            removalDecisions.Add(new PersonalGenreEvidenceDecision(
                removalOffset + removalIndex++,
                removed.Value,
                removed.InputField,
                "blocked",
                null,
                removed.Reason,
                NormalizedValue: null,
                CanonicalValue: null));
        }

        // Values the file had before AutoTag ran, and that no platform replaced.
        // Only the ones this resolver cannot interpret are carried forward: a
        // platform replacing a value the taxonomy understands is a legitimate
        // correction, whereas dropping a value nobody recognises would silently
        // delete something the user wrote themselves.
        var carried = CarryForwardUninterpreted(
            originalObservations ?? Array.Empty<GenreTagObservation>(),
            effective,
            effectiveDecisions,
            catalog,
            (removedByNormalization ?? Array.Empty<RemovedGenreTagValue>())
                .Select(item => item.Value)
                .ToArray(),
            settings);
        var offset = effective.Count;
        for (var index = 0; index < carried.Count; index++)
        {
            effective.Add(carried[index] with { Order = offset + index });
        }
        var appliedRuleIds = new List<string>();
        var candidates = new List<Candidate>();
        var preserved = new List<PreservedTagValue>();
        var evidenceDecisions = new List<PersonalGenreEvidenceDecision>(effective.Count);

        for (var index = 0; index < effective.Count; index++)
        {
            var observation = effective[index];
            var attempt = ResolveObservation(observation, effectiveDecisions, catalog, blockedKeys, settings);
            var reason = artistLocations is { Count: > 0 }
                ? attempt.Reason + " " + DescribeLocationSupport(observation.RawValue, artistLocations)
                : attempt.Reason;
            // The decision reports the value the file held, so history written
            // before normalization ran keeps the same meaning, and separately the
            // spelling the saved preferences produced and the canonical term it was
            // recognised as.
            evidenceDecisions.Add(new PersonalGenreEvidenceDecision(
                index,
                observation.OriginalValue ?? observation.RawValue,
                observation.InputField,
                attempt.Outcome,
                attempt.Taxon?.Id,
                reason,
                observation.WasNormalized ? observation.RawValue : null,
                attempt.Taxon?.Name));

            if (attempt.AppliedRuleId.HasValue)
            {
                appliedRuleIds.Add(attempt.AppliedRuleId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            // A value nothing could decide stays exactly where the user put it.
            // "Unmapped", "ambiguous" and "excluded" all mean the taxonomy does not
            // offer this value as a Genre or a Style, so the value itself is kept in
            // its original field and the reason it was not classified is recorded.
            // "ignored" means the user explicitly answered, so it is honoured and
            // dropped. A resolved value is never preserved — it is written to the
            // dimension its classification implies, not the one it was found in.
            if (attempt.Taxon is null)
            {
                // A joined mood value already sitting in the MOOD field
                // ("Happy, Sad" as providers write it) is known mood evidence
                // piece by piece, even though the joined string is not a term.
                // It stays exactly where it is regardless of the preservation
                // setting, which governs unmapped musical values; dropping it
                // here would let the terminal writer clear a mood the file
                // legitimately carries.
                if (attempt.Outcome == "kept_combined"
                    || IsJoinedMoodEvidence(observation, catalog)
                    || (settings.PreserveUnmappedTags
                        && attempt.Outcome is "unmapped" or "ambiguous" or "excluded"))
                {
                    evidenceDecisions[index] = evidenceDecisions[index] with
                    {
                        Outcome = attempt.Outcome switch
                        {
                            "kept_combined" => "kept_combined",
                            "excluded" => "preserved_excluded",
                            _ => "preserved_unmapped"
                        },
                        Reason = attempt.Reason + " It is returned to " + observation.InputField + " unchanged."
                    };
                    preserved.Add(new PreservedTagValue(
                        observation.RawValue,
                        observation.InputField,
                        observation.Order,
                        observation.Origin,
                        observation.PhysicalTag));
                }

                continue;
            }

            if (IsBlocked(attempt.Taxon, blockedKeys))
            {
                evidenceDecisions[index] = evidenceDecisions[index] with
                {
                    Outcome = "blocked",
                    TaxonId = null,
                    CanonicalValue = null,
                    Reason = $"'{attempt.Taxon.Name}' is blocked. A mapping, alias or classification cannot recreate it."
                };
                continue;
            }

            var taxon = UnifyKind(attempt.Taxon);
            candidates.Add(new Candidate(taxon, Unify(observation.InputField), observation.Order, index));
            // A Mood/Style overlap resolved as Both produces two candidates for
            // one observation. Each is filtered by the block list on its own,
            // so blocking one identity never silently drops the other.
            if (attempt.ExtraTaxa is { Count: > 0 })
            {
                foreach (var extra in attempt.ExtraTaxa)
                {
                    var extraTaxon = UnifyKind(extra);
                    if (!IsBlocked(extraTaxon, blockedKeys))
                    {
                        candidates.Add(new Candidate(extraTaxon, Unify(observation.InputField), observation.Order, index));
                    }
                }
            }
        }

        var classifications = Collect(candidates);
        classifications = ApplyLocks(classifications, locks ?? Array.Empty<PersonalGenreLock>(), catalog, blockedKeys);
        classifications = IncludeParentGenresIfRequested(
            classifications, locks ?? Array.Empty<PersonalGenreLock>(), settings, catalog, blockedKeys);
        classifications = classifications
            .Where(item => !IsBlocked(item, catalog, blockedKeys))
            .ToList();

        var ordered = classifications
            .OrderByDescending(item => item.UserLocked)
            .ThenBy(item => FirstOrder(item, candidates))
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var marked = MarkLocksAndParents(ordered, candidates);
        // MaxGenres is a retired stored setting. It is not read here.
        var genres = marked
            .Where(item => item.Kind == PersonalGenreTaxonKind.Genre)
            .Select(item => item.Name)
            .ToList();
        var styles = marked
            .Where(item => item.Kind is PersonalGenreTaxonKind.Style or PersonalGenreTaxonKind.Substyle)
            .Select(item => item.Name)
            .ToList();
        var substyles = Array.Empty<string>();
        var contexts = marked.Where(item => item.Kind == PersonalGenreTaxonKind.Context).Select(item => item.Name).ToList();
        var scenes = marked.Where(item => item.Kind == PersonalGenreTaxonKind.Scene).Select(item => item.Name).ToList();
        var languages = marked.Where(item => item.Kind == PersonalGenreTaxonKind.Language).Select(item => item.Name).ToList();
        var moods = marked.Where(item => item.Kind == PersonalGenreTaxonKind.Mood).Select(item => item.Name).ToList();

        // Removal decisions follow the classification decisions so the trail reads
        // in the order the values were handled: every surviving value first, then
        // every value the shared preferences removed.
        var allDecisions = new List<PersonalGenreEvidenceDecision>(evidenceDecisions.Count + removalDecisions.Count);
        allDecisions.AddRange(evidenceDecisions);
        allDecisions.AddRange(removalDecisions);

        return new PersonalGenreResolution(
            genres.FirstOrDefault(),
            genres,
            styles,
            substyles,
            contexts,
            scenes,
            languages,
            preserved,
            marked,
            allDecisions,
            appliedRuleIds.Distinct(StringComparer.Ordinal).ToArray(),
            effective,
            Version)
        {
            Moods = moods
        };
    }

    /// <summary>
    /// Records the file state the resolver is about to interpret.
    ///
    /// Both the value and the field are kept, and the order within each field is
    /// preserved, so a run can show exactly what the file contained before
    /// anything was rewritten.
    /// </summary>
    public static GenreSemanticSnapshot ReadSnapshot(IReadOnlyList<GenreTagObservation> observations)
        => new(
            (observations ?? Array.Empty<GenreTagObservation>())
                .Select((item, index) => item with { Order = item.Order == 0 ? index : item.Order })
                .ToList(),
            DateTimeOffset.UtcNow);

    /// <summary>
    /// Notes, in the audit trail, whether a main artist's stored location
    /// corroborates a term that is already present in the file's value.
    ///
    /// This is read-only corroboration. The function cannot introduce, rename or
    /// reclassify anything: an artist located in Atlanta facing a plain
    /// "Hip-Hop" tag produces no geographic term, because the value never
    /// mentioned Atlanta. Only a value that already contains the location is
    /// annotated. Featured, remix and guest credits are ignored by construction,
    /// because only <see cref="GenreArtistLocationContext.IsMainArtist"/> entries
    /// are consulted.
    /// </summary>
    private static string DescribeLocationSupport(
        string rawValue,
        IReadOnlyList<GenreArtistLocationContext> locations)
    {
        var matched = locations
            .Where(item => item.IsMainArtist)
            .SelectMany(Describe)
            .Where(value => value.Length > 0)
            .Where(value => rawValue.Contains(value, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return matched.Count == 0
            ? "Location context did not add or change this classification."
            : $"Location context corroborated the existing term(s): {string.Join(", ", matched)}.";
    }

    private static IEnumerable<string> Describe(GenreArtistLocationContext location)
    {
        if (!string.IsNullOrWhiteSpace(location.City)) yield return location.City.Trim();
        if (!string.IsNullOrWhiteSpace(location.Region)) yield return location.Region.Trim();
        if (!string.IsNullOrWhiteSpace(location.Country)) yield return location.Country.Trim();
    }

    /// <summary>
    /// Selects the pre-AutoTag values that must survive into the resolution.
    ///
    /// A value is carried forward when both of the following hold:
    /// it still appears nowhere in the post-AutoTag file state, so no platform
    /// replaced or preserved it anywhere; and this resolver cannot interpret it,
    /// so nothing else would put it back.
    ///
    /// The second condition is what keeps this from fighting AutoTag. If a
    /// platform replaced "Pop" with "Bongo Flava", "Pop" is gone and stays gone —
    /// the platform made a correction the taxonomy understands. But if a platform
    /// overwrote a field and took "My Personal Genre" with it, that value is
    /// uninterpretable and would be silently destroyed, so it is kept.
    /// </summary>
    private static List<GenreTagObservation> CarryForwardUninterpreted(
        IReadOnlyList<GenreTagObservation> originalObservations,
        IReadOnlyList<GenreTagObservation> postPlatform,
        IReadOnlyList<PersonalGenreDecision> decisions,
        PersonalGenreCatalog catalog,
        IReadOnlyCollection<string>? removedByNormalization = null,
        PersonalGenreSettings? settings = null)
    {
        if (originalObservations.Count == 0)
        {
            return [];
        }

        var present = postPlatform
            .Select(item => PersonalGenreTaxonomy.Normalize(item.RawValue))
            .ToHashSet(StringComparer.Ordinal);

        // A value the user's block list removed must stay removed. Carrying the
        // pre-AutoTag copy forward because it is uninterpretable would resurrect
        // exactly the value the user asked to have gone, which is the one outcome
        // carry-forward must never produce.
        var blocked = (removedByNormalization ?? Array.Empty<string>())
            .Select(PersonalGenreTaxonomy.Normalize)
            .Where(key => key.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

        var carried = new List<GenreTagObservation>();
        foreach (var original in originalObservations)
        {
            var normalized = PersonalGenreTaxonomy.Normalize(original.RawValue);
            if (normalized.Length == 0 || present.Contains(normalized) || blocked.Contains(normalized))
            {
                continue;
            }

            var probe = new GenreTagObservation(
                original.RawValue.Trim(),
                original.InputField,
                0,
                GenreObservationOrigin.PreservedOriginal)
            {
                PhysicalTag = original.PhysicalTag,
                OriginalValue = original.OriginalValue,
                KeepCombined = original.KeepCombined
            };
            if (ResolveObservation(probe, decisions, catalog, settings: settings).Taxon is not null)
            {
                // The taxonomy understands this value. A platform replacing it is
                // a deliberate correction, not a loss.
                continue;
            }

            present.Add(normalized);
            carried.Add(probe);
        }

        return carried;
    }

    private static ResolutionAttempt ResolveObservation(
        GenreTagObservation observation,
        IReadOnlyList<PersonalGenreDecision> decisions,
        PersonalGenreCatalog catalog,
        HashSet<string>? blockedKeys = null,
        PersonalGenreSettings? settings = null)
    {
        blockedKeys ??= new HashSet<string>(StringComparer.Ordinal);
        var normalized = PersonalGenreTaxonomy.Normalize(observation.RawValue);
        var originalKey = PersonalGenreTaxonomy.Normalize(observation.OriginalValue ?? observation.RawValue);
        if (normalized.Length == 0)
        {
            return new ResolutionAttempt(null, null, "unmapped", "The value contained no usable characters.");
        }

        // An overloaded label is chosen by the input field before a user rule.
        // When the field does not identify one identity, a rule or mapping may.
        // Otherwise the value stays ambiguous. Insertion order never chooses.
        string? overloadedAmbiguity = null;
        var scopedDecisions = decisions
            .Where(item => item.Enabled && InputFieldMatches(item.InputField, observation.InputField))
            .Select(item => (Decision: item, Key: PersonalGenreTaxonomy.Normalize(item.SourceValue)))
            .Where(item => item.Key == originalKey || item.Key == normalized)
            .ToArray();
        var hasOriginalDecision = originalKey != normalized && scopedDecisions.Any(item => item.Key == originalKey);
        var label = catalog.LookupLabel(observation.RawValue);
        // A saved Map/ContextOnly decision for this exact value outranks the
        // field pick below; that is what lets a per-term Both decision (one
        // Style target plus one Mood target) or a single Mood/Style choice
        // take effect on an overloaded label.
        var hasScopedMapDecision = scopedDecisions.Any(item =>
            item.Decision.Action is PersonalGenreMappingAction.Map or PersonalGenreMappingAction.ContextOnly
            && !string.IsNullOrWhiteSpace(item.Decision.TargetTaxonId));

        // A label that is genuinely both a Style and a Mood is the user's
        // overlap preference, not a field pick: old AutoTag runs wrote
        // untyped provider tags into STYLE, so the field the value sits in
        // cannot distinguish intent. Review keeps it ambiguous (and therefore
        // flagged, preserved where it was found); Both writes it to each
        // dimension. A saved decision above always wins over both.
        // Inspirational is the researched exception to the overlap rule: it is
        // a Christian-repertoire Style and a mood meaning, resolved by the
        // evidence context instead. A MOOD field (explicit mood evidence) or a
        // musical field both settle below via the field pick; an untyped
        // provider label never reaches the resolver as a Mood/Style choice
        // because Audiomack leaves it unresolved. It must never be rejected
        // as a mood merely because the musical taxonomy also knows the label.
        if (!hasScopedMapDecision && !observation.KeepCombined
            && label.Status == PersonalGenreCatalog.LabelLookupStatus.Ambiguous
            && TryMoodStyleOverlap(label.Candidates, out var overlapStyle, out var overlapMood)
            && !string.Equals(overlapMood.Id, "mood-inspirational", StringComparison.OrdinalIgnoreCase)
            && !IsBlocked(overlapStyle, blockedKeys)
            && !IsBlocked(overlapMood, blockedKeys))
        {
            if (string.Equals(settings?.EffectiveMoodStyleOverlapBehavior, PersonalGenreSettings.MoodStyleOverlapBoth, StringComparison.Ordinal))
            {
                var primary = Unify(observation.InputField) == PersonalGenreTaxonKind.Mood
                    ? overlapMood
                    : overlapStyle;
                var extra = string.Equals(primary.Id, overlapMood.Id, StringComparison.OrdinalIgnoreCase)
                    ? overlapStyle
                    : overlapMood;
                return new ResolutionAttempt(
                    primary,
                    null,
                    "canonical_match_both",
                    $"'{observation.RawValue}' is both a Style and a Mood term. The saved overlap preference writes it to both.")
                {
                    ExtraTaxa = [extra]
                };
            }

            return new ResolutionAttempt(
                null,
                null,
                "ambiguous",
                $"'{observation.RawValue}' is both a Style and a Mood term. Choose Style, Mood or Both in Flagged Tags.");
        }

        if (!hasOriginalDecision && !hasScopedMapDecision && !observation.KeepCombined
            && label.Status == PersonalGenreCatalog.LabelLookupStatus.Ambiguous
            && GenreTaxonomyReconciliations.TrySelect(observation.InputField, label.Candidates, out var selected, out var selectionReason))
        {
            if (selected is not null)
            {
                if (IsBlocked(selected, blockedKeys))
                {
                    return new ResolutionAttempt(
                        null,
                        null,
                        "blocked",
                        $"'{selected.Name}' is blocked. A mapping, alias or classification cannot recreate it.");
                }

                return new ResolutionAttempt(selected, null, "canonical_match", selectionReason);
            }

            overloadedAmbiguity = selectionReason;
        }

        // One precedence chain for every user instruction. Priority decides
        // within a class. Across classes a rule still outranks a mapping at any
        // priority — that is the existing behaviour, and migrated rules carry
        // their original priority, including values below a mapping's. Field
        // scoping and enabled state are unchanged.
        var candidates = scopedDecisions
            .OrderBy(item => item.Key == originalKey ? 0 : 1)
            .ThenBy(item => string.Equals(item.Decision.Origin, RuleOrigin, StringComparison.Ordinal) ? 0 : 1)
            .ThenByDescending(item => item.Decision.Priority)
            .ThenBy(item => item.Decision.Id)
            .Select(item => item.Decision)
            .ToArray();

        // A saved Both decision is stored as one Map decision to a Style term
        // and one to a Mood term for the same value. Collecting only happens
        // when live targets of both kinds are present; every other decision
        // keeps the original first-match precedence exactly.
        var collectStyleAndMood = false;
        {
            var hasStyleMap = false;
            var hasMoodMap = false;
            foreach (var candidate in candidates)
            {
                if (candidate.Action != PersonalGenreMappingAction.Map
                    || string.IsNullOrWhiteSpace(candidate.TargetTaxonId)
                    || !catalog.TryGetById(candidate.TargetTaxonId, out var liveTarget))
                {
                    continue;
                }

                var kind = UnifyKind(liveTarget).Kind;
                hasStyleMap |= kind == PersonalGenreTaxonKind.Style;
                hasMoodMap |= kind == PersonalGenreTaxonKind.Mood;
            }

            collectStyleAndMood = hasStyleMap && hasMoodMap;
        }
        PersonalGenreTaxon? firstMapTarget = null;
        long? firstMapRuleId = null;
        var firstMapOutcome = "mapping_applied";
        var firstMapReason = string.Empty;
        PersonalGenreTaxon? collectedStyle = null;
        PersonalGenreTaxon? collectedMood = null;

        foreach (var decision in candidates)
        {
            var isRule = string.Equals(decision.Origin, RuleOrigin, StringComparison.Ordinal);
            if (decision.Action == PersonalGenreMappingAction.Ignore)
            {
                if (collectStyleAndMood && firstMapTarget is not null)
                {
                    continue;
                }

                return new ResolutionAttempt(null, null, "ignored", $"Rule {decision.Id} deliberately ignores this value.");
            }

            if (decision.Action == PersonalGenreMappingAction.Ambiguous)
            {
                if (collectStyleAndMood && firstMapTarget is not null)
                {
                    continue;
                }

                return new ResolutionAttempt(null, null, "ambiguous", $"Rule {decision.Id} marks this value as ambiguous.");
            }

            // Map and ContextOnly need a live target. A row whose target has
            // since been removed is skipped, so the next decision gets a say,
            // exactly as an unresolvable rule used to fall through to a mapping.
            if (string.IsNullOrWhiteSpace(decision.TargetTaxonId)
                || !catalog.TryGetById(decision.TargetTaxonId, out var target))
            {
                continue;
            }

            if (IsBlocked(target, blockedKeys))
            {
                return new ResolutionAttempt(
                    null,
                    isRule ? decision.Id : null,
                    "blocked",
                    $"User {(isRule ? "rule" : "mapping")} {decision.Id} targets '{target.Name}', which is blocked.");
            }

            if (decision.Action == PersonalGenreMappingAction.ContextOnly)
            {
                if (collectStyleAndMood && firstMapTarget is not null)
                {
                    continue;
                }

                return new ResolutionAttempt(
                    target with { Kind = PersonalGenreTaxonKind.Context, ContextOnly = true },
                    null,
                    "context_only",
                    $"Rule {decision.Id} restricts this value to Context.");
            }

            var unifiedTarget = UnifyKind(target);
            if (collectStyleAndMood)
            {
                if (unifiedTarget.Kind == PersonalGenreTaxonKind.Style && collectedStyle is null)
                {
                    collectedStyle = unifiedTarget;
                }
                else if (unifiedTarget.Kind == PersonalGenreTaxonKind.Mood && collectedMood is null)
                {
                    collectedMood = unifiedTarget;
                }
                else
                {
                    continue;
                }

                if (firstMapTarget is null)
                {
                    firstMapTarget = unifiedTarget;
                    firstMapRuleId = isRule ? decision.Id : null;
                    firstMapOutcome = isRule ? "rule_applied" : "mapping_applied";
                    firstMapReason = DescribeIdentityChange(
                        observation, catalog, target,
                        isRule ? $"Explicit user rule {decision.Id}" : $"Explicit user mapping {decision.Id}");
                }

                if (collectedStyle is not null && collectedMood is not null)
                {
                    var extra = string.Equals(firstMapTarget.Id, collectedStyle.Id, StringComparison.OrdinalIgnoreCase)
                        ? collectedMood
                        : collectedStyle;
                    return new ResolutionAttempt(firstMapTarget, firstMapRuleId, firstMapOutcome, firstMapReason)
                    {
                        ExtraTaxa = [extra]
                    };
                }

                continue;
            }

            if (isRule)
            {
                return new ResolutionAttempt(
                    unifiedTarget,
                    decision.Id,
                    "rule_applied",
                    DescribeIdentityChange(observation, catalog, target, $"Explicit user rule {decision.Id}"));
            }

            return new ResolutionAttempt(
                unifiedTarget,
                null,
                "mapping_applied",
                DescribeIdentityChange(observation, catalog, target, $"Explicit user mapping {decision.Id}"));
        }

        if (collectStyleAndMood && firstMapTarget is not null)
        {
            return new ResolutionAttempt(firstMapTarget, firstMapRuleId, firstMapOutcome, firstMapReason);
        }

        if (observation.KeepCombined)
        {
            return new ResolutionAttempt(null, null, "kept_combined", "The user chose to keep this combined tag.");
        }

        if (overloadedAmbiguity is not null)
        {
            return new ResolutionAttempt(null, null, "ambiguous", overloadedAmbiguity);
        }

        // The researched catalog is consulted before the built-in vocabulary because
        // it decides what a value *is*. A term the research declared not to be a
        // Genre or a Style is excluded from those fields even if a legacy entry would
        // otherwise match it, and a term the research has held is not forced into
        // either. Neither of those is the same as being unknown, so both are
        // reported with the reason the research gave.
        if (catalog.IsResearchedExclusion(observation.RawValue))
        {
            return new ResolutionAttempt(
                null,
                null,
                "excluded",
                catalog.ResearchedExclusionReason(observation.RawValue) is { } exclusionReason
                    ? "The researched master excludes this value: " + exclusionReason
                    : "The researched master excludes this value as not a Genre or a Style.");
        }

        if (catalog.IsResearchedAmbiguity(observation.RawValue))
        {
            return new ResolutionAttempt(
                null,
                null,
                "ambiguous",
                catalog.ResearchedAmbiguityReason(observation.RawValue) is { } ambiguityReason
                    ? "The researched master has not established this term: " + ambiguityReason
                    : "The researched master has not established this term.");
        }

        // The taxonomy outcome distinguishes canonical from personal, alias and
        // direct matches. They resolve to the same taxon, but the history has to be
        // able to say which, because "the user's own term matched" and "a built-in
        // term matched" are different reasons for the same result.
        if (catalog.TryMatch(observation.RawValue, out var matched, out var match))
        {
            if (matched.ContextOnly)
            {
                return new ResolutionAttempt(
                    matched,
                    null,
                    "context_only",
                    match.IsCustom
                        ? $"Matched the personal term '{match.MatchedValue}', which is a non-genre dimension."
                        : $"Matched the canonical term '{match.MatchedValue}', which is a non-genre dimension.");
            }

            var outcome = match switch
            {
                { IsCustom: true, ViaAlias: true } => "alias_match",
                { IsCustom: true } => "personal_taxonomy_match",
                { ViaAlias: true } => "alias_match",
                _ => "canonical_match"
            };

            var located = observation.PhysicalTag is { Length: > 0 }
                ? $" Read from {observation.PhysicalTag}."
                : string.Empty;
            return new ResolutionAttempt(
                UnifyKind(matched),
                null,
                outcome,
                (match.ViaAlias
                    ? $"'{observation.RawValue}' is an alias of {matched.Name}."
                    : $"Matched {(match.IsCustom ? "personal" : "canonical")} term {matched.Name}.") + located);
        }

        return new ResolutionAttempt(
            null,
            null,
            "unmapped",
            "No user rule, user mapping, custom taxon or alias matched this value.");
    }

    private static List<PersonalGenreClassification> Collect(IReadOnlyList<Candidate> candidates)
    {
        var output = new List<PersonalGenreClassification>();
        foreach (var group in candidates.GroupBy(item => item.Taxon.Id, StringComparer.OrdinalIgnoreCase))
        {
            var taxon = UnifyKind(group.First().Taxon);
            var fields = group
                .Select(item => item.InputField)
                .Distinct()
                .OrderBy(field => field)
                .ToArray();
            output.Add(new PersonalGenreClassification(
                taxon.Id,
                taxon.Name,
                taxon.Kind == PersonalGenreTaxonKind.Substyle
                    ? PersonalGenreTaxonKind.Style
                    : taxon.Kind,
                fields,
                UserLocked: false,
                Status: "suggested"));
        }

        return output;
    }

    /// <summary>
    /// Records which classifications were a user's explicit decision rather than
    /// an automatic reading of the file.
    ///
    /// A lock is the strongest statement the user can make, so it is marked
    /// separately from an automatic classification. A parent genre is derived from
    /// another term the user has in the file, which is a different reason again.
    /// </summary>
    private static List<PersonalGenreClassification> MarkLocksAndParents(
        IReadOnlyList<PersonalGenreClassification> classifications,
        IReadOnlyList<Candidate> candidates)
    {
        var observed = candidates
            .Select(item => item.Taxon.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return classifications
            .Select(item => item switch
            {
                { UserLocked: true } => item with { Status = "locked" },
                _ when !observed.Contains(item.TaxonId) => item with { Status = "derived_parent" },
                _ => item
            })
            .ToList();
    }

    private static List<PersonalGenreClassification> ApplyLocks(
        IReadOnlyList<PersonalGenreClassification> classifications,
        IReadOnlyList<PersonalGenreLock> locks,
        PersonalGenreCatalog catalog,
        HashSet<string> blockedKeys)
    {
        var effectiveLocks = GetMostSpecificLocks(locks, catalog)
            .Where(item => !IsBlocked(item.Taxon, blockedKeys))
            .ToList();
        if (effectiveLocks.Count == 0)
        {
            return classifications.ToList();
        }

        var lockedKinds = effectiveLocks.Select(item => item.Taxon.Kind).ToHashSet();
        var output = classifications.Where(item => !lockedKinds.Contains(item.Kind)).ToList();

        foreach (var item in effectiveLocks
            .GroupBy(item => item.Taxon.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First()))
        {
            output.Add(new PersonalGenreClassification(
                item.Taxon.Id,
                item.Taxon.Name,
                item.Taxon.Kind,
                [item.Taxon.Kind],
                UserLocked: true,
                Status: "locked"));
        }

        return output;
    }

    private static List<PersonalGenreClassification> IncludeParentGenresIfRequested(
        IReadOnlyList<PersonalGenreClassification> classifications,
        IReadOnlyList<PersonalGenreLock> locks,
        PersonalGenreSettings settings,
        PersonalGenreCatalog catalog,
        HashSet<string> blockedKeys)
    {
        // One walk covers built-in and researched parents. They are already one
        // effective taxonomy. The walk adds Genre ancestors only, which is the
        // output rule this setting has always had. It is not Style Construction:
        // a parent edge never creates the child style.
        if (!settings.IncludeParentGenres)
        {
            return classifications.ToList();
        }

        var hasGenreLock = GetMostSpecificLocks(locks, catalog)
            .Any(item => item.Taxon.Kind == PersonalGenreTaxonKind.Genre
                && !IsBlocked(item.Taxon, blockedKeys));
        if (hasGenreLock)
        {
            return classifications.ToList();
        }

        var output = classifications.ToList();
        var present = output
            .Select(item => item.TaxonId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var classification in classifications
            .Where(item => item.Kind is PersonalGenreTaxonKind.Style or PersonalGenreTaxonKind.Substyle))
        {
            var stack = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { classification.TaxonId };
            ExpandGenreAncestors(classification.TaxonId, classification.OriginFields, stack);
        }

        return output;

        void ExpandGenreAncestors(
            string taxonId,
            IReadOnlyList<PersonalGenreTaxonKind> originFields,
            HashSet<string> stack)
        {
            if (!catalog.TryGetById(taxonId, out var taxon) || taxon.ParentIds is not { Count: > 0 })
            {
                return;
            }

            foreach (var parentId in taxon.ParentIds)
            {
                // Catalog validation rejects cycles. The stack still stops a cycle
                // from turning parent expansion into an unbounded walk.
                if (!stack.Add(parentId))
                {
                    continue;
                }

                if (!catalog.TryGetById(parentId, out var parent) || IsBlocked(parent, blockedKeys))
                {
                    stack.Remove(parentId);
                    continue;
                }

                if (parent.Kind == PersonalGenreTaxonKind.Genre && present.Add(parent.Id))
                {
                    output.Add(new PersonalGenreClassification(
                        parent.Id,
                        parent.Name,
                        parent.Kind,
                        originFields));
                }

                if (parent.Kind is PersonalGenreTaxonKind.Genre or PersonalGenreTaxonKind.Style
                    or PersonalGenreTaxonKind.Substyle)
                {
                    ExpandGenreAncestors(parent.Id, originFields, stack);
                }

                stack.Remove(parentId);
            }
        }
    }

    private static List<(PersonalGenreLock Lock, PersonalGenreTaxon Taxon)> GetMostSpecificLocks(
        IReadOnlyList<PersonalGenreLock> locks,
        PersonalGenreCatalog catalog)
    {
        var valid = locks
            .Where(item => item.Enabled)
            .Select(item => catalog.TryGetById(item.TaxonId, out var taxon)
                ? (Lock: item, Taxon: taxon)
                : ((PersonalGenreLock Lock, PersonalGenreTaxon Taxon)?)null)
            .Where(item => item.HasValue)
            .Select(item => item!.Value)
            .ToList();

        if (valid.Count == 0)
        {
            return [];
        }

        var output = new List<(PersonalGenreLock Lock, PersonalGenreTaxon Taxon)>();
        foreach (var kindGroup in valid.GroupBy(item => item.Taxon.Kind))
        {
            var highestRank = kindGroup.Max(item => LockScopeRank(item.Lock.ScopeType));
            output.AddRange(kindGroup.Where(item => LockScopeRank(item.Lock.ScopeType) == highestRank));
        }

        return output;
    }

    private static int FirstOrder(PersonalGenreClassification classification, IReadOnlyList<Candidate> candidates)
    {
        if (classification.UserLocked)
        {
            return int.MinValue;
        }

        var match = candidates
            .Where(item => string.Equals(item.Taxon.Id, classification.TaxonId, StringComparison.OrdinalIgnoreCase))
            .Select(item => item.Order)
            .DefaultIfEmpty(int.MaxValue)
            .Min();
        return match;
    }

    private static int LockScopeRank(string? scopeType)
        => NormalizeLockScope(scopeType) switch
        {
            "track" => 3,
            "album" => 2,
            "artist" => 1,
            _ => 0
        };

    private static string NormalizeLockScope(string? scopeType)
    {
        var normalized = (scopeType ?? "track").Trim().ToLowerInvariant();
        return normalized is "artist" or "album" or "track" ? normalized : "track";
    }

    private static bool InputFieldMatches(PersonalGenreTaxonKind? configured, PersonalGenreTaxonKind observed)
        => configured is null || Unify(configured.Value) == Unify(observed);

    private static PersonalGenreTaxonKind Unify(PersonalGenreTaxonKind kind)
        => kind == PersonalGenreTaxonKind.Substyle ? PersonalGenreTaxonKind.Style : kind;

    private static PersonalGenreTaxon UnifyKind(PersonalGenreTaxon taxon)
        => taxon.Kind == PersonalGenreTaxonKind.Substyle
            ? taxon with { Kind = PersonalGenreTaxonKind.Style }
            : taxon;

    private static HashSet<string> BuildBlockedKeys(IReadOnlyCollection<string>? blockedIdentities)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (blockedIdentities == null)
        {
            return keys;
        }

        keys.UnionWith(blockedIdentities
            .Select(PersonalGenreTaxonomy.Normalize)
            .Where(key => key.Length > 0));

        return keys;
    }

    private static bool IsBlocked(PersonalGenreTaxon taxon, HashSet<string> blockedKeys)
    {
        if (blockedKeys.Count == 0)
        {
            return false;
        }

        if (blockedKeys.Contains(PersonalGenreTaxonomy.Normalize(taxon.Name))
            || blockedKeys.Contains(PersonalGenreTaxonomy.Normalize(taxon.Id)))
        {
            return true;
        }

        return taxon.Aliases?.Any(alias => blockedKeys.Contains(PersonalGenreTaxonomy.Normalize(alias))) == true;
    }

    private static bool IsBlocked(
        PersonalGenreClassification classification,
        PersonalGenreCatalog catalog,
        HashSet<string> blockedKeys)
        => catalog.TryGetById(classification.TaxonId, out var taxon)
           && IsBlocked(taxon, blockedKeys);

    private static string DescribeIdentityChange(
        GenreTagObservation observation,
        PersonalGenreCatalog catalog,
        PersonalGenreTaxon target,
        string actor)
    {
        catalog.TryMatch(observation.RawValue, out var source);
        var from = source is null
            ? observation.RawValue
            : $"{source.Name}/{Unify(source.Kind)}";
        var located = observation.PhysicalTag is { Length: > 0 }
            ? $" Read from {observation.PhysicalTag}."
            : string.Empty;
        return $"{actor} changed canonical identity from {from} to {target.Name}/{Unify(target.Kind)}.{located}";
    }

    /// <summary>
    /// Whether a MOOD-field value is a list of pieces that are each known mood
    /// evidence. Providers join multiple moods into one MOOD entry
    /// ("Happy, Sad"); the joined string is not a taxonomy term, but every
    /// piece is. Such a value is already in the right field and must survive
    /// even when unmapped musical tags are not preserved.
    /// </summary>
    private static bool IsJoinedMoodEvidence(GenreTagObservation observation, PersonalGenreCatalog catalog)
    {
        if (observation.InputField != PersonalGenreTaxonKind.Mood)
        {
            return false;
        }

        var pieces = (observation.RawValue ?? string.Empty)
            .Split([',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return pieces.Length > 1 && pieces.All(piece =>
            catalog.LookupLabel(piece).Candidates.Any(item => item.Kind == PersonalGenreTaxonKind.Mood)
            || MusicMoodVocabulary.IsMoodEvidence(piece));
    }

    private static bool TryMoodStyleOverlap(
        IReadOnlyList<PersonalGenreTaxon> candidates,
        out PersonalGenreTaxon style,
        out PersonalGenreTaxon mood)
    {
        style = null!;
        mood = null!;
        var distinct = candidates
            .GroupBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
        var styles = distinct.Where(item => item.Kind == PersonalGenreTaxonKind.Style).ToList();
        var moods = distinct.Where(item => item.Kind == PersonalGenreTaxonKind.Mood).ToList();
        if (styles.Count != 1 || moods.Count != 1)
        {
            return false;
        }

        style = styles[0];
        mood = moods[0];
        return true;
    }

    private sealed record ResolutionAttempt(
        PersonalGenreTaxon? Taxon,
        long? AppliedRuleId,
        string Outcome,
        string Reason)
    {
        /// <summary>A second identity for the same observation (Mood/Style Both).</summary>
        public IReadOnlyList<PersonalGenreTaxon>? ExtraTaxa { get; init; }
    }

    private sealed record Candidate(
        PersonalGenreTaxon Taxon,
        PersonalGenreTaxonKind InputField,
        int Order,
        int ObservationIndex);
}
