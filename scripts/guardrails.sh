#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT_DIR"

MODE="${GUARDRAILS_MODE:-changed}" # changed|full
BASE_REF="${GUARDRAILS_BASE_REF:-origin/main}"
BUILD_CONFIG="${GUARDRAILS_BUILD_CONFIG:-Debug}"
HEAD_SHA="${GUARDRAILS_HEAD_SHA:-HEAD}"
INCLUDE_WORKTREE="${GUARDRAILS_INCLUDE_WORKTREE:-1}"

case "$MODE" in changed|full) ;; *) echo "Invalid guardrails mode: $MODE" >&2; exit 1 ;; esac

resolve_test_framework() {
  if [[ -n "${GUARDRAILS_TEST_TFM:-}" ]]; then
    printf '%s' "$GUARDRAILS_TEST_TFM"
    return
  fi

  local tests_csproj="DeezSpoTag.Tests/DeezSpoTag.Tests.csproj"
  if [[ -f "$tests_csproj" ]]; then
    local target_framework
    target_framework="$(sed -n 's:.*<TargetFramework>\(.*\)</TargetFramework>.*:\1:p' "$tests_csproj" | head -n1)"
    if [[ -z "$target_framework" ]]; then
      local target_frameworks
      target_frameworks="$(sed -n 's:.*<TargetFrameworks>\(.*\)</TargetFrameworks>.*:\1:p' "$tests_csproj" | head -n1)"
      target_framework="${target_frameworks%%;*}"
    fi

    if [[ -n "$target_framework" ]]; then
      printf '%s' "$target_framework"
      return
    fi
  fi

  printf 'net10.0'
}

TEST_FRAMEWORK="$(resolve_test_framework)"

log() {
  printf '[guardrails] %s\n' "$*"
}

resolve_diff_base() {
  if [[ -n "${GUARDRAILS_BASE_SHA:-}" ]]; then
    printf '%s' "$GUARDRAILS_BASE_SHA"
    return
  fi

  if git rev-parse --verify "$BASE_REF" >/dev/null 2>&1; then
    git merge-base HEAD "$BASE_REF"
    return
  fi

  if git rev-parse --verify HEAD~1 >/dev/null 2>&1; then
    git rev-parse HEAD~1
    return
  fi

  git rev-parse HEAD
}

BASE_SHA="$(resolve_diff_base)"
if [[ "$MODE" == "full" ]]; then
  CHANGED_FILES="$(git ls-files)"
else
  committed_changes="$(git diff --name-only "$BASE_SHA" "$HEAD_SHA")"
  unstaged_changes=""
  staged_changes=""
  untracked_changes=""
  if [[ "$INCLUDE_WORKTREE" == "1" ]]; then
    unstaged_changes="$(git diff --name-only)"
    staged_changes="$(git diff --cached --name-only)"
    untracked_changes="$(git ls-files --others --exclude-standard)"
  fi
  CHANGED_FILES="$(
    printf '%s\n%s\n%s\n%s\n' \
      "$committed_changes" \
      "$unstaged_changes" \
      "$staged_changes" \
      "$untracked_changes" \
      | sed '/^$/d' \
      | sort -u
  )"
fi

log "Base: ${BASE_SHA}"
log "Mode: ${MODE}"


# Map affected areas to existing test classes. A changed test selects its own class;
# changing an unmapped source requires adding a mapping, never an unrelated smoke run.
mapfile -t test_files < <(git ls-files --cached --others --exclude-standard 'DeezSpoTag.Tests/*Test.cs' | sort -u)
selected=()
unmapped=()
# Selectors must target real test-class fully-qualified names. The history filter
# renamed several test files (Zarz* prefix) without renaming their classes, so the
# class name is always resolved from the file content instead of the file stem.
add_selected_file() {
  local test_file="$1" class_name
  while IFS= read -r class_name || [[ -n "$class_name" ]]; do
    [[ -z "$class_name" ]] && continue
    # Only xUnit test classes are selectable; helper and collection-fixture
    # classes in the same file produce selectors that never match anything.
    [[ "$class_name" =~ (Test|GuardrailTest)$ ]] || continue
    selected+=("$class_name")
  done < <(sed -n 's/^public \([a-z]* \)*class \([A-Za-z_][A-Za-z0-9_]*\).*$/\2/p' "$test_file")
}
add_tests_matching() {
  local pattern="$1" test_file name
  for test_file in "${test_files[@]}"; do
    name="${test_file##*/}"
    name="${name%.cs}"
    if [[ "$name" =~ $pattern ]]; then add_selected_file "$test_file"; fi
  done
}

# Some behavioral fixtures are a second class inside an existing *Test.cs file, so
# file-name derived selection cannot see them. Add those class names explicitly.
add_test_names() {
  local name
  for name in "$@"; do selected+=("$name"); done
}

if [[ "$MODE" == "changed" ]]; then
  while IFS= read -r file; do
    [[ -z "$file" ]] && continue
    before=${#selected[@]}
    # Browser security tests cover escaping, URL validation, safe SVGs and handlers.
    # Keep the existing feature mappings below as well.
    case "$file" in
      DeezSpoTag.Web/Services/WatchlistEngine.cs)
        add_tests_matching '^(PlaylistSyncTargetAggregation|PlaylistPlatformSnapshot|WatchlistQueueAdmissionService|WatchlistQueueCoordinationGuardrail|WatchlistRunCoordinatorHardening|WatchlistSettingsBehavior|WatchlistDurabilityRepository|MonitoredPlaylistPresentationGuardrail)Test$' ;;
      DeezSpoTag.Web/Services/SpotifyMetadataService.cs)
        add_tests_matching '^(SpotifyPlaylistPagingGuardrail|TidalSpotifyResolutionGuardrail)Test$' ;;
      DeezSpoTag.Services/Library/LibraryRepository.cs|DeezSpoTag.Services/Library/Models.cs)
        add_tests_matching '^(WatchlistDurabilityRepository|WatchlistApiContract)Test$' ;;
    esac
    # Non-DJ gap-closure candidates: map each changed path to the behavioral
    # suites that exercise its real callers, never a class-name smoke match.
    case "$file" in
      docs/notifications/openwa-templates.txt|docs/notifications/openwa-user-guide.md)
        add_tests_matching '^GroupedNotificationDeliveryTest$' ;;
      .githooks/pre-commit)
        add_tests_matching '^PublishingWorkflowGuardrailTest$' ;;
      DeezSpoTag.Integrations/Deezer/DeezerApiService.cs)
        add_tests_matching '^(DeezerAuthenticationPathGuardrail|DeezerLoginStatusBehavior|ApiControllerDeezerRecovery|DeezerFallbackBitrateParity|EngineFallbackCoordinatorProviderFailure)Test$' ;;
      DeezSpoTag.Integrations/Jellyfin/JellyfinPlaylistEntryDiff.cs)
        add_tests_matching '^(JellyfinPlaylistBatching|PlatformPlaylistSyncTarget|PlaylistSyncEngine)Test$' ;;
      DeezSpoTag.Web/Services/AutoTag/LocalAutoTagRunner.Shazam.cs|DeezSpoTag.Web/Services/AutoTag/LocalAutoTagRunner.RunOrchestration.cs|DeezSpoTag.Web/Services/AutoTag/LocalAutoTagRunner.NestedTypes.cs|DeezSpoTag.Web/Services/AutoTag/LocalAutoTagRunner.PlatformMatching.cs|DeezSpoTag.Web/Services/AutoTag/ShazamMatcher.cs|DeezSpoTag.Web/Services/ShazamRecognitionService.cs|DeezSpoTag.Web/Services/AutoTagService.DiffSnapshots.cs|DeezSpoTag.Web/Services/AutoTagService.StagePipeline.cs|DeezSpoTag.Web/Services/AutoTagService.JobLifecycle.cs)
        add_tests_matching '^(ShazamRecognitionReliability|ShazamTrackIdentity|ShazamMatcherPrivateHelpers|ShazamSignatureWindow|EnhancementFingerprintRecoveryGuardrail|PreTagAlbumOrganizationBoundary|AutoTagSharedSongDetails|AutoTagConsistencyLifecycle|AutoTagServiceEligibility|AutoTagTitleIdentity|AutoTagVariantTitleGuard|AutoTagRunnerMultiArtistHandling|ProviderAlbumIdentityReconciliation)Test$'
        add_test_names 'AutoTagReviewRoutingTest' ;;
      DeezSpoTag.Web/Services/FfmpegPathResolver.cs)
        add_tests_matching '^(ShazamRecognitionReliability)Test$' ;;
      DeezSpoTag.Web/Services/AutoTagService.Resume.cs|DeezSpoTag.Web/Services/AutoTagService.cs)
        add_tests_matching '^(AutoTagServiceEligibility|ManualEnhancementStartContract|AutoTagResumeTriggerPolicy)Test$'
        add_test_names 'AutoTagReviewBundleRoutingTest' ;;
      DeezSpoTag.Web/Services/AutoTagDownloadMoveService.cs)
        add_tests_matching '^(AutoTagDownloadMoveServicePayloadPath|DownloadOrchestrationPendingMutation|ManualUnavailableRetryLifecycle|(Zarz)?PublicApiEnhancedDownload)Test$' ;;
      DeezSpoTag.Web/Services/SpotifyBlobService.cs|DeezSpoTag.Web/Services/SpotifyLyricsAuthProvider.cs)
        add_tests_matching '^(SpotifyLyricsAuthFallback|CredentialProtection|ResourceLifetimeRegression|LyricsResolutionBudget|TidalSpotifyResolutionGuardrail)Test$' ;;
      DeezSpoTag.Core/Utils/ArtistNameNormalizer.cs)
        add_tests_matching '^(ArtistNameNormalizer|ArtistAliasService|AutoTagRunnerMultiArtistHandling|ShazamTrackIdentity|ShazamRecognitionReliability|PreTagAlbumOrganizationBoundary)Test$' ;;
      DeezSpoTag.Core/Utils/TrackTitleMatcher.cs)
        add_tests_matching '^(TrackTitleMatcher|AutoTagTitleIdentity|AutoTagVariantTitleGuard|ShazamTrackIdentity|ShazamRecognitionReliability|PreTagAlbumOrganizationBoundary)Test$' ;;
      DeezSpoTag.Core/Models/Track.cs)
        add_tests_matching '^(GenrePreferredSpellingWriter|GenreIntelligenceSharedAuthority|FeaturedTitleMoveMode|TrackFeaturedToTitleMode|RemoveFeaturedFromAlbumTitle|FeaturedToTitleLabelGuardrail)Test$' ;;
      DeezSpoTag.Web/Services/QobuzMetadataResolver.cs)
        add_tests_matching '^(QobuzMetadataService|DownloadTagSourceHelper|DownloadTagSourceIdentityGuard)Test$' ;;
      DeezSpoTag.Integrations/Qobuz/QobuzApiModels.cs)
        add_tests_matching '^(QobuzMetadataService|QobuzTrackResolver)Test$' ;;
      DeezSpoTag.Integrations/Qobuz/QobuzApiConfig.cs)
        add_tests_matching '^(QobuzMetadataService|QobuzTrackResolver|QobuzRequestSigner)Test$' ;;
      DeezSpoTag.Integrations/Tidal/TidalAuthentication.cs)
        add_tests_matching '^(TidalAccessTokenProvider|TidalSpotifyResolutionGuardrail)Test$' ;;
      DeezSpoTag.Services/Download/DownloadServiceExtensions.cs)
        add_tests_matching '^(SpotifyIdResolverIdentity|ProviderIntegrationSurface|EngineFallbackCoordinatorProviderFailure)Test$' ;;
      DeezSpoTag.Services/Download/QualityCatalog.cs)
        add_tests_matching '^(DownloadQualityOrderMonotonicity|SoundCloudApiSurface|SoulseekQualityNormalization|ActualDownloadQualityLabel)Test$' ;;
      DeezSpoTag.Services/Metadata/Qobuz/QobuzDiscoveryContext.cs)
        add_tests_matching '^(QobuzTrackResolver|QobuzFallbackSearchPreferenceRegression)Test$' ;;
      DeezSpoTag.Tests/MatrixReliabilityCohortFixture.cs)
        add_tests_matching '^(DownloadQueuePreResolutionRepository|SixProviderMatrix|HoldoutCorpus)Test$' ;;
      DeezSpoTag.Web/Areas/Identity/Pages/_Layout.cshtml)
        add_tests_matching '^(LoginViewPresentation|IdentityLoginAntiforgeryGuardrail|AssetUrlGuardrail)Test$' ;;
      DeezSpoTag.Web/Controllers/Api/AppleTracklistApiController.cs)
        add_tests_matching '^(AppleTracklistNativePlaybackGuardrail|AppleBrowse)Test$' ;;
      DeezSpoTag.Web/Controllers/Api/MetadataAgentApiController.cs)
        add_tests_matching '^(MetadataAgentArtistResolution|NavidromeApiClientArtistLookup)Test$' ;;
      DeezSpoTag.Web/Controllers/Api/LibraryPlaylistWatchlistApiController.cs)
        add_tests_matching '^(WatchlistApiContract|PlaylistSyncTargetAggregation|WatchlistStoredIdentitySyncGate|WatchlistBlockedBulk|MonitoredPlaylistPresentationGuardrail)Test$' ;;
      DeezSpoTag.Web/Hubs/CrossDeviceSyncHub.cs)
        add_tests_matching '^(NotificationSinkDispatch|NotificationTransportAdapter|SpotifyHomeFeedMvcActivation|SpotifyHomeFeedLoading)Test$' ;;
      DeezSpoTag.Web/Services/AppleVideoAtmosCapabilityService.cs)
        add_tests_matching '^(AtmosPipelineGuardrail|AppleAtmosVariantSelection)Test$' ;;
      DeezSpoTag.Web/Services/ArtistWatchService.cs)
        add_tests_matching '^(ArtistWatchAlbumGroupSelection|PlaylistSyncTargetAggregation|WatchlistRunCoordinatorHardening|WatchlistSettingsBehavior)Test$' ;;
      DeezSpoTag.Web/Services/AudioCollisionDedupe.cs)
        add_tests_matching '^DuplicateQualityPreferenceTest$' ;;
      DeezSpoTag.Web/Services/BoomplayMetadataService.cs)
        add_tests_matching '^(BoomplayClassificationMetadata|BoomplayReliabilityGuard)Test$' ;;
      DeezSpoTag.Web/Services/CoverPort/CoverArtArchiveCoverSource.cs|DeezSpoTag.Web/Services/CoverPort/DeezerCoverSource.cs|DeezSpoTag.Web/Services/CoverPort/DiscogsCoverSource.cs|DeezSpoTag.Web/Services/CoverPort/ItunesCoverSource.cs|DeezSpoTag.Web/Services/CoverPort/LastFmCoverSource.cs)
        add_tests_matching '^(CoverSourceErrorPolicy|ArtworkFallbackHelper|DownloadEngineArtworkHelper)Test$' ;;
      DeezSpoTag.Web/Services/Favorites/QobuzFavoritesService.cs)
        add_tests_matching '^(FavoritesProviderGuardrail|FavoritesProviderRegistry)Test$' ;;
      DeezSpoTag.Web/Services/FfmpegProcessFactory.cs)
        add_tests_matching '^(DuplicateQualityPreference|TrackAnalysisBackgroundServiceGuardrail)Test$' ;;
      DeezSpoTag.Web/Services/PublicProviderRegistryBase.cs)
        add_tests_matching '^(PublicProviderRegistryShared|FavoritesProviderRegistry|ProviderHealthClassification|(Zarz)?PublicApiParity|PublicApiDefinitionCatalog)Test$' ;;
      DeezSpoTag.Web/Services/DeezerPublicProviderRegistry.cs)
        add_tests_matching '^(PublicProviderRegistryShared|DeezerPublicDownload|PublicApiDefinitionCatalog)Test$' ;;
      DeezSpoTag.Web/Services/Updates/PublicApiUpdateService.cs|DeezSpoTag.Web/Services/Updates/PublicApiUpdateHostedService.cs|DeezSpoTag.Web/Controllers/Api/PublicApiUpdatesController.cs)
        add_tests_matching '^(PublicApiUpdateService|PublicApiDefinitionCatalog)Test$' ;;
      DeezSpoTag.Web/Views/Settings/Index.cshtml)
        add_tests_matching '(Settings|PublicApiUpdateService|PublicApiProviderRendering)' ;;
      DeezSpoTag.Web/Services/PublicApiVerificationRetry.cs|DeezSpoTag.Web/Services/WatchlistPublicApiReadinessService.cs)
        add_tests_matching '^(PublicApiVerificationStart|VerificationRetryService|PublicApiSessionRecoveryTrigger|NotificationPreferenceWiring|NotificationStore|WatchlistNotificationEvent|WatchlistQueueAdmissionService)Test$' ;;
      DeezSpoTag.Web/Services/DeezerConnectionStateNotifier.cs)
        add_tests_matching '^(PublicApiSessionRecoveryTrigger|PublicApiProviderRenderingGuardrail|DeezerLoginStatusBehavior)Test$' ;;
      DeezSpoTag.Web/Services/QobuzPublicProviderRegistry.cs)
        add_tests_matching '^(PublicProviderRegistryShared|QobuzQualityFallback)Test$' ;;
      DeezSpoTag.Web/Services/QualityScannerService.cs)
        add_tests_matching '^(QualityChecksLibraryScope|QualityChecksSingleLibraryRun|DeliveredAudioQualityGuard)Test$' ;;
      DeezSpoTag.Web/Services/TidalPublicProviderRegistry.cs)
        add_tests_matching '^(PublicProviderRegistryShared|TidalApiProviderSource)Test$' ;;
      DeezSpoTag.Web/Views/Login/Index.cshtml)
        add_tests_matching '^(LoginViewPresentation|IdentityLoginAntiforgeryGuardrail|PublicApiProviderRenderingGuardrail|PublicDownloadSessionFreshness|AppleMusicAccountLoginTab)Test$' ;;
      DeezSpoTag.Web/Views/Shared/_LoginPlatformIdentityScripts.cshtml)
        add_tests_matching '^(LoginViewPresentation|TabPreferenceConsolidationGuardrail)Test$' ;;
      DeezSpoTag.Web/Views/Shared/_TrackQuickDownloadStyles.cshtml)
        add_tests_matching '^(YouTubeBrowse|AppleTracklistNativePlaybackGuardrail|MediaSessionGuardrail)Test$' ;;
      DeezSpoTag.Web/wwwroot/js/video-preview.js)
        add_tests_matching '^(DuplicationConsolidation|AppleBrowse|AssetUrlGuardrail|MediaSessionGuardrail)Test$' ;;
      DeezSpoTag.Web/wwwroot/sw.js)
        add_tests_matching '^(PwaInstallSupportGuardrail|AssetUrlGuardrail|SecurityHardeningGuardrail)Test$' ;;
      DeezSpoTag.Services/Download/AuthenticatedDeezerService.cs)
        add_tests_matching '^(DeezerAuthenticationPathGuardrail|TrackIdentityTrust|SoundCloudDeezerMapping|DeezerNullMetadataFallback)Test$' ;;
      DeezSpoTag.Services/Extensions/ServiceCollectionExtensions.cs)
        add_tests_matching '^DiscoverySpotlightServiceTest$' ;;
      DeezSpoTag.Web/appsettings.json)
        add_tests_matching '^(AppSettingsSecretGuardrail|PublicApiUpdateService)Test$' ;;
      DeezSpoTag.Web/Controllers/Api/DiscoverySpotlightApiController.cs|DeezSpoTag.Web/Controllers/HomeController.cs)
        add_tests_matching '^(DiscoverySpotlightService|DiscoverySpotlightGuardrail)Test$' ;;
      DeezSpoTag.Web/Controllers/Api/PlatformRegistryApiController.cs)
        add_tests_matching '^(AppleMusicIconTheme|BoomplayLoginUiGuardrail|LyricsProviderRegistry|BeatportAuthentication|PlaylistRemovalSafety|BoomplayTaggingDisabled)Test$' ;;
      DeezSpoTag.Web/Services/Favorites/AppleMusicFavoritesService.cs)
        add_tests_matching '^(FavoritesProviderGuardrail|AppleMusicIconTheme)Test$' ;;
      DeezSpoTag.Web/Services/LinkMapping/DeezerLinkDescriptor.cs)
        add_tests_matching '^(AudiomackBrowse|SoundCloudDeezerMapping)Test$' ;;
      DeezSpoTag.Web/Services/MediaServerSoundtrackModels.cs)
        add_tests_matching '^(MediaServerSoundtrackCacheRepository|MediaServerSoundtrackTvUnit|MediaServerSoundtrackProviderOrder|MediaServerSoundtrackEpisodeIdentity)Test$' ;;
      DeezSpoTag.Web/Services/MediaServerSoundtrackMonitorService.cs|DeezSpoTag.Web/Services/MediaServerSoundtrackService.cs)
        add_tests_matching '^(MediaServerSoundtrackCacheRepository|MediaServerSoundtrackProviderOrder|LibraryScanTriggerGuardrail)Test$' ;;
      DeezSpoTag.Web/Services/DiscoverySpotlight/*)
        add_tests_matching '^(DiscoverySpotlightService|DiscoverySpotlightGuardrail)Test$' ;;
      DeezSpoTag.Web/Views/About/Index.cshtml)
        add_tests_matching '^PublishingWorkflowGuardrailTest$' ;;
      DeezSpoTag.Web/Views/MediaManagement/Index.cshtml)
        add_tests_matching '^(MediaManagementSettingsTabRemovalGuardrail|TabPreferenceConsolidationGuardrail)Test$' ;;
      DeezSpoTag.Web/wwwroot/css/discovery-spotlight.css|DeezSpoTag.Web/wwwroot/js/discovery-spotlight.js|DeezSpoTag.Web/wwwroot/js/vendor/*)
        add_tests_matching '^DiscoverySpotlightGuardrailTest$' ;;
      scripts/scan.sh)
        add_tests_matching '^SonarGuardrailParityTest$' ;;
      scripts/gen_amcore_*.py|scripts/transpile_amcore_*.py)
        add_tests_matching '^(AppleFairPlayIdentity|AppleFairPlaySpc|AppleFairPlaySbsync|AppleAccountAdi|AppleAccountSap|AppleAccountLogin)Test$' ;;
    esac
    # Mornye/ public API parity: precise mappings before the broad provider globs.
    case "$file" in
      DeezSpoTag.Services/Download/Shared/ZarzSignedSessionCoordinator.cs|DeezSpoTag.Services/Download/Shared/ZarzSessionClient.cs|DeezSpoTag.Services/Download/Shared/PublicApiDefinitionCatalog.cs)
        add_tests_matching '^((Zarz)?SignedSessionCoordinator|(Zarz)?SessionClientShared|(Zarz)?PublicApiParity|ProviderIntegrationSurface|FallbackFailureClassificationGuardrail|EngineFallbackCoordinatorProviderFailure|DownloadLifecycleCheckpoint|PublicProviderResilience|PublicApiDefinitionCatalog|DeezerPublicDownload)Test$' ;;
      DeezSpoTag.Services/Download/Deezer/DeezerPublicDownloadService.cs|DeezSpoTag.Services/Download/Deezer/DeezerEngineProcessor.cs)
        add_tests_matching '^(DeezerPublicDownload|DeezerFallback|DeezerNullMetadataFallback|(Zarz)?PublicApiParity|PublicProviderRegistryShared|(Zarz)?PublicApiEnhancedDownload)Test$' ;;
      DeezSpoTag.Services/Download/Fallback/FallbackFailureClassifier.cs|DeezSpoTag.Services/Download/Fallback/PublicApiVerificationBlocks.cs)
        add_tests_matching '^(FallbackFailureClassificationGuardrail|(Zarz)?PublicApiParity|EngineFallbackCoordinatorProviderFailure|(Zarz)?SignedSessionCoordinator|(Zarz)?SessionClientShared|ProviderIntegrationSurface|VerificationRetryService|DeezerNullMetadataFallback|(Zarz)?PublicApiEnhancedDownload|RetryPolicy|DownloadIntentFallbackParity|QobuzFallbackSearchPreferenceRegression)Test$' ;;
      DeezSpoTag.Services/Download/Amazon/AmazonDownloadService.cs|DeezSpoTag.Services/Download/Amazon/IAmazonDownloadService.cs)
        add_tests_matching '^(AmazonAcquisitionRootCause|AmazonMusicMetadataApiGuardrail|(Zarz)?PublicApiParity|(Zarz)?SessionClientShared|(Zarz)?SignedSessionCoordinator|ProviderIntegrationSurface)Test$' ;;
      DeezSpoTag.Services/Download/Qobuz/QobuzDownloadService.cs)
        add_tests_matching '^(QobuzQualityFallback|QobuzCooldownRecovery|QobuzResolutionGuardrail|(Zarz)?PublicApiParity|(Zarz)?SessionClientShared|(Zarz)?SignedSessionCoordinator|ProviderIntegrationSurface|(Zarz)?PublicApiEnhancedDownload)Test$' ;;
      DeezSpoTag.Services/Download/Tidal/TidalDownloadService.cs)
        add_tests_matching '^(TidalStereoQualitySeparation|TidalApiProviderSource|TidalManifestCacheExpiry|(Zarz)?PublicApiParity|(Zarz)?SessionClientShared|(Zarz)?SignedSessionCoordinator|ProviderIntegrationSurface)Test$' ;;
      DeezSpoTag.Integrations/Amazon/AmazonPublicProviderRegistry.cs|DeezSpoTag.Integrations/Qobuz/QobuzPublicProviderRegistry.cs|DeezSpoTag.Integrations/Tidal/TidalAuthentication.cs|DeezSpoTag.Integrations/Deezer/DeezerPublicProviderRegistry.cs)
        add_tests_matching '^(PublicProviderRegistryShared|(Zarz)?PublicApiParity|QobuzCooldownRecovery|TidalApiProviderSource|DeezerPublicDownload|PublicApiDefinitionCatalog)Test$' ;;
      DeezSpoTag.Web/Services/ProviderHealthPayloadClassifier.cs)
        add_tests_matching '^(ProviderHealthClassification|PublicProviderRegistryShared|(Zarz)?PublicApiParity|(Zarz)?SignedSessionCoordinator|(Zarz)?SessionClientShared|ProviderIntegrationSurface)Test$' ;;
      DeezSpoTag.Web/Controllers/Api/AmazonDownloadApiController.cs|DeezSpoTag.Web/Controllers/Api/QobuzDownloadApiController.cs|DeezSpoTag.Web/Controllers/Api/TidalDownloadApiController.cs|DeezSpoTag.Web/Controllers/Api/PlatformAuthApiController.cs|DeezSpoTag.Web/Controllers/Api/DeezerDownloadApiController.cs|DeezSpoTag.Web/Controllers/Api/PublicApiUpdatesController.cs|DeezSpoTag.Web/Controllers/Api/EngineDownloadControllerCommon.cs|DeezSpoTag.Web/Controllers/Api/EngineDownloadRequestModels.cs)
        add_tests_matching '^(PublicApiVerificationStart|PublicApiProviderRenderingGuardrail|LoginViewPresentation|(Zarz)?PublicApiParity|WatchlistNotificationEvent|(Zarz)?SignedSessionCoordinator|(Zarz)?SessionClientShared|ProviderIntegrationSurface|PublicApiSessionStatusController|PublicApiUpdateService|PublicApiSidebarStatus|DownloadQueueRequestAbortGuardrail|DownloadSourceOrderFallbackParity|ManualQueueDuringEnrichmentGuardrail)Test$' ;;
    esac
    case "$file" in
      DeezSpoTag.Web/wwwroot/js/auto-playlists.js|DeezSpoTag.Web/wwwroot/js/home-index.js|DeezSpoTag.Web/wwwroot/js/home-view-helpers.js|DeezSpoTag.Web/wwwroot/js/library-artist-hero.js|DeezSpoTag.Web/wwwroot/js/library-watchlists.js|DeezSpoTag.Web/wwwroot/js/library.js|DeezSpoTag.Web/wwwroot/js/lrc-editor.js|DeezSpoTag.Web/wwwroot/js/personal-genre.js|DeezSpoTag.Web/wwwroot/js/site.js)
        add_tests_matching '^(SecurityHardeningGuardrail|LibraryArtistCatalogueBrowser|NotificationPreferenceWiring|PublicApiProviderRenderingGuardrail)Test$' ;;
    esac
    # Page-header consistency contract: supplemental to the main mapping below
    # (which keeps owning each file's broader affected tests). Home is excluded
    # on purpose -- it keeps .header/.welcome-title and home-index.css.
    case "$file" in
      DeezSpoTag.Web/wwwroot/css/site.css|DeezSpoTag.Web/wwwroot/css/library.css|DeezSpoTag.Web/wwwroot/css/shazam.css|DeezSpoTag.Web/wwwroot/css/autotag.css|DeezSpoTag.Web/wwwroot/css/futuristic-glass.css|DeezSpoTag.Web/wwwroot/css/lrc-editor.css|DeezSpoTag.Web/wwwroot/css/quicktag.css|DeezSpoTag.Web/wwwroot/css/library-artist-hero.css|DeezSpoTag.Web/wwwroot/js/autotag.js|DeezSpoTag.Web/Views/Settings/Index.cshtml|DeezSpoTag.Web/Views/Activities/Index.cshtml|DeezSpoTag.Web/Views/MediaManagement/Index.cshtml|DeezSpoTag.Web/Views/SpotifyBrowse/Index.cshtml|DeezSpoTag.Web/Views/SpotifyBrowse/PopularRadio.cshtml|DeezSpoTag.Web/Views/Categories/Index.cshtml|DeezSpoTag.Web/Views/Shazam/Results.cshtml|DeezSpoTag.Web/Views/Library/Index.cshtml|DeezSpoTag.Web/Views/Library/Artist.cshtml|DeezSpoTag.Web/Views/Library/Album.cshtml|DeezSpoTag.Web/Views/Library/TrackAnalysis.cshtml|DeezSpoTag.Web/Views/Statistics/Index.cshtml|DeezSpoTag.Web/Views/About/Index.cshtml|DeezSpoTag.Web/Views/AutoTag/Index.cshtml|DeezSpoTag.Web/Views/AutoTag/QuickTag.cshtml|DeezSpoTag.Web/Views/Search/Index.cshtml|DeezSpoTag.Web/Views/Login/Index.cshtml|DeezSpoTag.Web/Views/Login/InfoArl.cshtml|DeezSpoTag.Web/Views/Lrc/Index.cshtml|DeezSpoTag.Web/Views/Artist/Index.cshtml|DeezSpoTag.Web/Views/Tracklist/Index.cshtml|DeezSpoTag.Web/Views/Home/Connect.cshtml|DeezSpoTag.Web/Views/Shared/Error.cshtml|DeezSpoTag.Web/Areas/Identity/Pages/Account/Login.cshtml|DeezSpoTag.Web/Areas/Identity/Pages/Account/Logout.cshtml)
        add_tests_matching '^(PageHeaderConsistency|AutoTagStickyContentBrowser)Test$' ;;
    esac
    # Audiomack browse surface: market-aware charts, categories, tracklists, link routing.
    case "$file" in
      DeezSpoTag.Web/Services/Audiomack/AudiomackBrowseModels.cs|DeezSpoTag.Web/Services/Audiomack/AudiomackMarketResolver.cs|DeezSpoTag.Web/Services/Audiomack/AudiomackIdNormalizer.cs|DeezSpoTag.Web/Controllers/Api/AudiomackBrowseApiController.cs|DeezSpoTag.Web/Services/LinkMapping/ExternalLinkClassifier.cs|DeezSpoTag.Web/Services/LinkMapping/ExternalLinkSource.cs|DeezSpoTag.Web/Services/LinkMapping/DeezerLinkMappingService.cs|DeezSpoTag.Web/wwwroot/images/availability/audiomack.svg|DeezSpoTag.Web/Views/Categories/Index.cshtml)
        add_tests_matching '^(AudiomackBrowse|AudiomackHomeCategoriesGuardrail)Test$' ;;
    esac
    case "$file" in
      DeezSpoTag.Web/wwwroot/js/home-index.js|DeezSpoTag.Web/wwwroot/js/home-view-helpers.js|DeezSpoTag.Web/Views/Home/Index.cshtml|DeezSpoTag.Web/Views/Search/Index.cshtml|DeezSpoTag.Web/Views/Tracklist/Index.cshtml)
        add_tests_matching '^AudiomackHomeCategoriesGuardrailTest$' ;;
    esac
    # Homepage server-cache refresh: base feed, per-market browse workers, shared schedules.
    case "$file" in
      DeezSpoTag.Integrations/Deezer/DeezerGatewayService.cs|DeezSpoTag.Web/Controllers/ApiController.cs)
        add_tests_matching '^(HomeCacheRefresh|ApiControllerDeezerRecovery)Test$' ;;
      DeezSpoTag.Web/Services/BrowseRefreshSchedule.cs|DeezSpoTag.Web/Services/HomeCacheRefreshHostedService.cs|DeezSpoTag.Web/Services/HomeCacheRefreshRegistry.cs)
        add_tests_matching '^(HomeCacheRefresh|AppleBrowse)Test$' ;;
      DeezSpoTag.Web/Services/Audiomack/AudiomackBrowseRefreshHostedService.cs|DeezSpoTag.Web/Services/Audiomack/AudiomackHomeBrowseRegistry.cs)
        add_tests_matching '^AudiomackBrowseTest$' ;;
      DeezSpoTag.Tests/RecordingMemoryCache.cs)
        add_tests_matching '^(AppleBrowse|AudiomackBrowse|YouTubeBrowse)Test$' ;;
    esac
    # Discovery Spotlight: server generators, hero UI, prefs and artwork proxy.
    case "$file" in
      DeezSpoTag.Web/Services/DiscoverySpotlight/*.cs|DeezSpoTag.Web/Controllers/Api/DiscoverySpotlightApiController.cs|DeezSpoTag.Web/Controllers/Api/ExternalImagesApiController.cs|DeezSpoTag.Web/wwwroot/css/discovery-spotlight.css|DeezSpoTag.Web/wwwroot/js/discovery-spotlight.js|DeezSpoTag.Web/Views/Home/Index.cshtml|DeezSpoTag.Web/Controllers/HomeController.cs|DeezSpoTag.Web/Views/Settings/Index.cshtml|DeezSpoTag.Core/Models/Settings/DeezSpoTagSettings.cs|DeezSpoTag.Services/Genre/PersonalGenreStore.cs|DeezSpoTag.Services/Genre/PersonalGenreModels.cs)
        add_tests_matching '^(DiscoverySpotlightService|DiscoverySpotlightGuardrail|PublishingWorkflowGuardrail)Test$' ;;
    esac
    case "$file" in
      DeezSpoTag.Tests/*Test.cs)
        # Removed tests have nothing left to execute; CI still checks the full suite.
        if [[ -f "$file" ]]; then
          add_selected_file "$file"
        fi
        continue ;;
      DeezSpoTag.Core/Models/AudioFeaturesBase.cs|DeezSpoTag.Core/Models/Settings/TagSettings.cs|DeezSpoTag.Core/Models/Settings/UnifiedTagConfig.cs|DeezSpoTag.Web/Services/DownloadTagSettingsConverter.cs|DeezSpoTag.Web/Services/DownloadTagSettingsResolver.cs|DeezSpoTag.Web/Services/TaggingProfileCanonicalizer.cs|DeezSpoTag.Web/Services/TaggingProfileSettingsMapper.cs|DeezSpoTag.Web/Controllers/Api/TaggingProfilesApiController.cs)
        add_tests_matching '^(AutoTagCreditRole|AutoTagCreditRoleFileRoundTrip|TaggingProfileCanonicalizer|TaggingProfileSettingsMapper|AutoTagConfigBuilder|AutoTagProviderCapabilityContract)Test$' ;;
      Directory.Build.props)
        add_tests_matching '^(AppVersionChannel|PublishingWorkflowGuardrail)Test$' ;;
      *.md|.gitignore|LICENSE*|docs/*)
        add_tests_matching '^PublishingWorkflowGuardrailTest$' ;;
      *.png|*.jpg|*.jpeg|*.webp|*.gif|*.svg|*.ico)
        add_tests_matching '^AssetUrlGuardrailTest$' ;;
      scripts/guardrails.sh|.githooks/pre-push|.github/workflows/*|.gitea/workflows/*|.github/codeql/codeql-config.yml|Dockerfile*|docker-compose.yml|.dockerignore|scripts/docker-dev.sh|scripts/docker-parity-smoke.sh)
        add_tests_matching '^PublishingWorkflowGuardrailTest$' ;;
      DeezSpoTag.Core/Models/Album.cs|DeezSpoTag.Core/Utils/AlbumTitleNormalizer.cs)
        add_tests_matching '^AlbumAwarenessTest$' ;;
      DeezSpoTag.Core/Utils/FeaturedTitleMarker.cs)
        add_tests_matching '^(FeaturedTitleMoveMode|ArtistAliasService)Test$' ;;
      DeezSpoTag.Core/Models/Settings/DeezSpoTagSettings.cs|DeezSpoTag.Core/Models/Settings/MultiQualityDownloadSettings.cs|DeezSpoTag.Services/Settings/DeezSpoTagSettingsService.cs)
        add_tests_matching '^(DailyRecommendationSettings|DownloadEngineSettingsHelper|DeezSpoTagSettingsServiceLyricsFallbackOrder|LyricsSettingsPolicy)Test$' ;;
      DeezSpoTag.Core/Models/Settings/TechnicalTagSettings.cs)
        add_tests_matching '^(TechnicalLyricsSettingsApplier|DeezSpoTagSettingsServiceProfileOverlay|TaggingProfileLyricsMigration)Test$' ;;
      DeezSpoTag.Services/Settings/TaggingProfileSettingsOverlay.cs)
        add_tests_matching '^(DeezSpoTagSettingsServiceProfileOverlay|TaggingProfileLyricsMigration)Test$' ;;
      DeezSpoTag.Web/Services/TagSettingsMigrationService.cs)
        add_tests_matching '^(TaggingProfileLyricsMigration|DeezSpoTagSettingsServiceProfileOverlay)Test$' ;;
      DeezSpoTag.Web/Services/QuickTagService.cs|DeezSpoTag.Web/Services/AutoTag/GenreSemanticTagIo.cs)
        add_tests_matching '^(GenrePreferredSpellingWriter|GenreSemanticTagIo|GenreDisplaySpelling|GenreVocabularyEdit|BoomplayTaggingDisabled)Test$' ;;
      DeezSpoTag.Web/Services/QuickTagTagSourceService.cs|DeezSpoTag.Web/wwwroot/js/quicktag.js|DeezSpoTag.Web/Views/AutoTag/QuickTag.cshtml)
        add_tests_matching '^(BoomplayTaggingDisabled|QuickTagInitialization)Test$' ;;
      DeezSpoTag.Integrations/Deezer/DeezerClient.cs|DeezSpoTag.Integrations/Deezer/DeezerSessionManager.cs)
        add_tests_matching '^(DeezerAuthenticationPathGuardrail|DeezerLoginStatusBehavior|ApiControllerDeezerRecovery)Test$' ;;
      DeezSpoTag.Web/Controllers/Api/AutoPlaylistsApiController.cs)
        add_tests_matching '^(AutoPlaylistsControllerBehavior|RecommendationCacheServing)Test$' ;;
      DeezSpoTag.Web/Services/Audiomack/AudiomackApiClient.cs|DeezSpoTag.Web/Services/Audiomack/AudiomackNextDataExtractor.cs|DeezSpoTag.Web/Services/AutoTag/AudiomackMatcher.cs|DeezSpoTag.Web/Services/Audiomack/AudiomackVibeMetadataService.cs)
        add_tests_matching '^(AudiomackPlatform|AudiomackBrowse|AutoTagMoodLeakage|VibeAudiomackPayload|VibeAudiomackMatching|AudiomackArtistLocation|ArtistMetadataAliasLookup)Test$' ;;
      DeezSpoTag.Web/Services/PlatformSyncConnectionProvider.cs)
        add_tests_matching '^(PlaylistSyncReadiness|PlatformPlaylistSyncTarget|NavidromeApiClientPlaylist)Test$' ;;
      DeezSpoTag.Web/Controllers/Api/ShazamApiController.cs|DeezSpoTag.Web/Controllers/Api/ShazamDiscoveryApiController.cs|DeezSpoTag.Web/Services/Shazam*.cs|DeezSpoTag.Web/Tools/shazam_port/discover.py|DeezSpoTag.Web/Tools/shazam_port/recognize.py|DeezSpoTag.Web/wwwroot/js/shazam-listen.js|DeezSpoTag.Web/Tools/shazam_related/*|DeezSpoTag.Web/Views/Shazam/Results.cshtml)
        add_tests_matching '^(Shazam|AutoTagSharedSongDetails|DailyRecommendationSettings|RecommendationCacheServing)' ;;
      DeezSpoTag.Web/Tools/spotify_librespot/deezspot-spotizerr-phoenix/deezspot_spotizerr_phoenix.egg-info/*)
        add_tests_matching '^(SpotifyCredentialsGenerationGuardrail|TidalSpotifyResolutionGuardrail)Test$' ;;
      DeezSpoTag.Web/Views/Artist/Index.cshtml)
        add_tests_matching '^LibraryArtistCatalogueBrowserTest$' ;;
      DeezSpoTag.Web/Views/Library/Artist.cshtml|DeezSpoTag.Web/wwwroot/css/library-artist-hero.css|DeezSpoTag.Web/wwwroot/css/library.css)
        add_tests_matching '^(ArtistMetadataAliasLookup|ArtistVisualPickerNoDeletionGuardrail|ArtistMetadataAutomationResilience|LibraryArtistCatalogueBrowser|LibraryAlbumMerge|PlaylistRemovalSafety)Test$' ;;
      DeezSpoTag.Web/wwwroot/css/themes.css)
        add_tests_matching '^(NotificationPreferenceWiring|NotificationSinkDispatch|FuturisticGlassTheme)Test$' ;;
      DeezSpoTag.Web/wwwroot/css/atmosphere.css|DeezSpoTag.Web/wwwroot/css/futuristic-glass.css|DeezSpoTag.Web/wwwroot/js/themes.js|DeezSpoTag.Web/Views/Shared/_Atmosphere.cshtml|DeezSpoTag.Web/Views/Shared/_CommonHeadAssets.cshtml|DeezSpoTag.Web/Views/Shared/_Layout.cshtml|DeezSpoTag.Web/Views/Shared/_AuthLayout.cshtml|DeezSpoTag.Web/Services/UserPreferencesStore.cs)
        add_tests_matching '^FuturisticGlassThemeTest$' ;;
      DeezSpoTag.Web/wwwroot/js/user-preferences.js)
        add_tests_matching '^(ArtistMetadataAutomationResilience|TabPreferenceConsolidationGuardrail|DailyRecommendationSettings)Test$' ;;
      DeezSpoTag.Web/wwwroot/js/tab-preferences.js)
        add_tests_matching '^(TabPreferenceGuardrail|TabPreferenceConsolidationGuardrail)Test$' ;;
      'DeezSpoTag.Services/Download/Apple/FairPlay/'*)
        add_tests_matching '^(AppleFairPlayIdentity|AppleFairPlaySpc|AppleFairPlaySbsync)' ;;
      'DeezSpoTag.Services/Download/Apple/Account/'*)
        add_tests_matching '^(AppleAccountAdi|AppleAccountSap|AppleAccountLogin)' ;;
      DeezSpoTag.Services/Download/Apple/AppleMp4SampleDecryptor.cs|DeezSpoTag.Services/Download/Apple/AppleDownloadService.cs|DeezSpoTag.Services/Download/Apple/AppleEngineProcessor.cs|DeezSpoTag.Web/Services/AppleMusicAccountService.cs|DeezSpoTag.Web/Controllers/Api/AppleMusicAccountApiController.cs)
        add_tests_matching '^(AppleMp4SampleDecryptor|AppleAccountLogin|AppleFairPlaySpc|AppleAacVariantSelection|AppleAtmosVariantSelection|DownloadEngineCancellationScenarios|AppleMusicAccountSession|AppleMusicAccountLoginTab|AppleMusicAccountApiControllerStatus)Test$' ;;
      'navidrome plugin/deezspotag-metadata/'*)
        add_tests_matching '^(MetadataAgentArtistResolution|NavidromeApiClientArtistLookup)Test$' ;;
      DeezSpoTag.Integrations/Qobuz/QobuzApiClient.cs|DeezSpoTag.Services/Metadata/Qobuz/IQobuzMetadataService.cs|DeezSpoTag.Services/Metadata/Qobuz/QobuzArtistService.cs)
        add_tests_matching '^(QobuzMetadataService|QobuzTrackResolver)Test$' ;;
      DeezSpoTag.Services/Download/Identity/TrackIdentityResolution.cs|DeezSpoTag.Web/Services/TrackIdentityResolver.cs)
        add_tests_matching '^(TrackIdentityTrust|QobuzTrackResolver|DownloadIntentPayloadPopulation|SixProviderMatrix|PlatformTrackIdentityResolver|QueuePreResolutionPayload|QueueIdentityPreparationService)Test$' ;;
      DeezSpoTag.Web/wwwroot/js/download-client.js)
        add_tests_matching '^(NotificationPreferenceWiring|YouTubeBrowse)Test$' ;;
      DeezSpoTag.Integrations/TargetPlaylistLookup.cs)
        add_tests_matching '^(PlaylistSyncEngine|PlaylistSyncLinkService|PlaylistSyncSchedule|PlaylistSyncReadiness|ArtistMetadataUpdaterReliability)Test$' ;;
      DeezSpoTag.Web/Services/PlaylistCandidateContract.cs)
        add_tests_matching '^(WatchlistDurabilityRepository|WatchlistIdentityResolverGuardrail|WatchlistRunCoordinatorHardening|WatchlistSettingsBehavior|MonitoredPlaylistPresentationGuardrail)Test$' ;;
      DeezSpoTag.Web/Services/PlaylistVisualService.cs)
        add_tests_matching '^AnimatedArtworkSizeBudgetTest$' ;;
      DeezSpoTag.Services/Download/DownloadSourceOrder.cs)
        add_tests_matching '^(DownloadSourceOrderFallbackParity|DownloadIntentFallbackParity|DownloadQualityOrderMonotonicity|EngineFallbackCoordinator|AtmosPipelineGuardrail|SoundCloudIntentAndFallback)Test$' ;;
      scripts/setup-youtube-playback-runtime.sh|DeezSpoTag.Web/DeezSpoTag.Web.csproj)
        add_tests_matching '^(YouTubePlaybackTest|PublishingWorkflowGuardrailTest)$' ;;
      DeezSpoTag.Web/Views/Search/Index.cshtml)
        add_tests_matching '^(YouTubeBrowseTest|AppleTracklistNativePlaybackGuardrailTest)$' ;;
      DeezSpoTag.Web/Views/Tracklist/Index.cshtml)
        add_tests_matching '^(YouTubeBrowseTest|AppleTracklistNativePlaybackGuardrailTest|SpotifyIncrementalPlaybackGuardrailTest|MediaSessionGuardrailTest|TracklistCoverProxyGuardrailTest)$' ;;
      DeezSpoTag.Integrations/Plex/PlexApiClient.cs)
        add_tests_matching '^(Plex|PlaylistSyncReadiness|NavidromeIdentityReconciliation|LibraryScanTriggerGuardrail)' ;;
      DeezSpoTag.Integrations/Jellyfin/JellyfinApiClient.cs)
        add_tests_matching '^(Jellyfin|PlaylistSyncReadiness|NavidromeIdentityReconciliation|LibraryScanTriggerGuardrail)' ;;
      DeezSpoTag.Integrations/Navidrome/NavidromeApiClient.cs)
        add_tests_matching '^(Navidrome|PlaylistSyncReadiness|LibraryScanTriggerGuardrail)' ;;
      DeezSpoTag.Integrations/Jellyfin/JellyfinPlaylistSyncTarget.cs)
        add_tests_matching '^(PlatformPlaylistSyncTarget|JellyfinPlaylistBatching|WatchlistPlaylistVerificationSafety)Test$' ;;
      DeezSpoTag.Integrations/Navidrome/NavidromePlaylistSyncTarget.cs)
        add_tests_matching '^(PlatformPlaylistSyncTarget|NavidromeApiClientPlaylist|WatchlistPlaylistVerificationSafety)Test$' ;;
      DeezSpoTag.Web/Controllers/Api/MediaServerScanApiController.cs)
        add_tests_matching '^(PlexDestinationScan|LibraryScanTriggerGuardrail)Test$' ;;
      DeezSpoTag.Web/Services/MediaServerLibraryRefreshService.cs|DeezSpoTag.Web/Services/MediaServerRefreshOutboxService.cs)
        add_tests_matching '^(NavidromeIdentityReconciliation|LibraryScanTriggerGuardrail|LibraryRepositoryCoverage|PlaylistSyncReadiness)Test$' ;;
      DeezSpoTag.Web/wwwroot/js/library-apple-extras.js)
        add_tests_matching '^(LibraryScanTriggerGuardrail|SecurityHardeningGuardrail)Test$' ;;
      DeezSpoTag.API/Program.cs|DeezSpoTag.Workers/Program.cs)
        add_tests_matching '^(StartupBackgroundWorkGuardrail|AppVersionChannel|PublishingWorkflowGuardrail)Test$' ;;
      DeezSpoTag.Core/Utils/GenreSpellingConventions.cs)
        add_tests_matching '^(GenrePreferredSpellingWriter|GenreDisplaySpelling|GenreVocabularyEdit)Test$' ;;
      DeezSpoTag.Core/Utils/GenreTagFieldNames.cs)
        add_tests_matching '^(GenreSemanticTagIo|AutoTagGenreOrderPreservation|GenreNormalizationParity)Test$' ;;
      DeezSpoTag.Core/Utils/GenreValueTokenizer.cs)
        add_tests_matching '^(GenreNormalizationConsolidation|GenreResearchFinding|GenreTaxonomyIntegrity)Test$' ;;
      DeezSpoTag.Services/Download/DownloadSourceCatalog.cs)
        add_tests_matching '^(DownloadIntentFallbackParity|DownloadQualityOrderMonotonicity|DownloadExecutionPlan)Test$' ;;
      DeezSpoTag.Services/Download/TrackDownloader.cs)
        add_tests_matching '^(TrackDownloaderEmbeddedCoverPath|TrackDownloaderMetadataMerge|DownloadEngineArtworkHelper|DeezerFallback|DeezerPublicDownload)Test$' ;;
      DeezSpoTag.Services/Crypto/DecryptionStreamProcessor.cs)
        add_tests_matching '^(DecryptionStreamProcessor|DeezerPublicDownload)Test$' ;;
      DeezSpoTag.Web/Controllers/ArtistController.cs)
        add_tests_matching '^(ArtistMetadataAliasLookup|LibraryArtistCatalogueBrowser|ArtistMetadataAutomationResilience)Test$' ;;
      DeezSpoTag.Web/Properties/AssemblyInfo.cs)
        add_tests_matching '^(AppVersionChannel|PublishingWorkflowGuardrail)Test$' ;;
      DeezSpoTag.Web/Services/Audiomack/AudiomackTaxonomy.cs)
        add_tests_matching '^(AudiomackPlatform|AutoTagMoodLeakage|VibeAudiomackPayload|VibeAudiomackMatching|AudiomackArtistLocation|ArtistMetadataAliasLookup)Test$' ;;
      DeezSpoTag.Web/wwwroot/css/settings.css)
        add_tests_matching '^(AssetUrlGuardrail|PublishingWorkflowGuardrail|SettingsTouchTargetsBrowser)Test$' ;;
      DeezSpoTag.Web/wwwroot/css/site.css)
        add_tests_matching '^(AssetUrlGuardrail|PwaInstallSupportGuardrail|SettingsTouchTargetsBrowser)Test$' ;;
      DeezSpoTag.Web/wwwroot/js/library-track-analysis-page.js)
        add_tests_matching '^(TrackAnalysisBackgroundServiceGuardrail|TrackAnalysisRepositoryOrdering|AssetUrlGuardrail)Test$' ;;
      scripts/genre/clean_association_research.py|scripts/genre/clean_findings.py)
        add_tests_matching '^(GenreResearchFinding|GenreNormalizationConsolidation)Test$' ;;
      scripts/genre/import_research_findings.py)
        add_tests_matching '^(GenreResearchFinding|GenreTaxonomyResearchV170Import)Test$' ;;
      *Amazon*) add_tests_matching '^(Amazon|DownloadIntentFallbackParity|EngineFallbackCoordinator)' ;;
      *YouTube*) add_tests_matching '^(YouTube|FavoritesProvider|PublicDownloadProviderBoundary)' ;;
      *Apple*Browse*|*AppleMusicCatalog*|*AppleCatalogJson*) add_tests_matching '^(AppleBrowse|ApplePlaylistPagination|AppleTracklistNativePlayback)' ;;
      *Security*|*LogSanitizer*|*OutboundUrlGuard*) add_tests_matching '(Security|Secret|CodeQlCleanup)' ;;
      DeezSpoTag.Web/Services/PlaylistPlatformSnapshotCoordinator.cs)
        add_tests_matching '^(PlaylistPlatformSnapshotTest|WatchlistPlatformProgressTest)$' ;;
      DeezSpoTag.Web/Services/DeferredHostedService.cs|DeezSpoTag.Web/Services/WatchlistRunCoordinator.cs)
        add_tests_matching '^(DeferredHostedService|WatchlistRunCoordinatorHardening|WatchlistSettingsBehavior|MonitoredPlaylistPresentationGuardrail)Test$' ;;
      *Recommendation*|*Pathfinder*) add_tests_matching '(Recommendation|WeeklyPathfinder)' ;;
      DeezSpoTag.Services/Genre/*) add_tests_matching '(Genre|PersonalGenre|ResearchedGenre)' ;;
      DeezSpoTag.Services/DeezSpoTag.Services.csproj)
        add_tests_matching '^(GenreResearchGeo|GenreTaxonomyCatalog)Test$' ;;
      DeezSpoTag.Services/Utils/SqliteSchemaUtils.cs)
        add_tests_matching '^(PersonalGenreClassificationHistorySchema|GenreNormalizationMigration)Test$' ;;
      DeezSpoTag.Services/Utils/AppDataPathResolver.cs)
        add_tests_matching '^AppDataPathsTest$' ;;
      DeezSpoTag.Web/Controllers/Api/PersonalGenreApiController.cs|DeezSpoTag.Web/Services/PersonalGenreService.cs)
        add_tests_matching '^(GenreVocabularySurface|GenreVocabularyEdit|GenreTaxonomyRegion|GenreNormalizationMigration|GenreCommaListMigration|StyleConstructionPreview|GenreAutoSplitKnownTags)Test$' ;;
      DeezSpoTag.Web/Services/GenreIntelligenceResolutionContext.cs)
        add_tests_matching '^GenreIntelligenceResolutionParityTest$' ;;
      scripts/genre/build_genre_taxonomy.py)
        add_tests_matching '^GenreEraTest$' ;;
      scripts/genre/apply_flagged_tag_research.py|DeezSpoTag_Flagged_Tag_Research_v170_2026-12-11_Updated_02.xlsx)
        add_tests_matching '^(GenreTaxonomyFlaggedResearch|GenreTaxonomyFlaggedResearch02|GenreTaxonomyCatalog)Test$' ;;
      DeezSpoTag.Web/Services/MelodayService.cs|DeezSpoTag.Web/Resources/meloday/assets/moodmap.json|DeezSpoTag.Services/Genre/Data/music-mood-vocabulary.json)
        add_tests_matching '^(MelodayBothModeScheduling|MelodayDjIntegration|MelodayGuardrail|MelodayRatingFilter|MoodGenreIntelligence)Test$' ;;
      scripts/genre/merge_regional_taxonomy.py)
        add_tests_matching '^(GenreEra|GenreResearchGeo)Test$' ;;
      scripts/genre/world_geography.py|scripts/genre/test_world_geography.py|scripts/genre/un-m49-*.tsv)
        add_tests_matching '^GenreResearchGeoTest$' ;;
      DeezSpoTag.Web/Views/Shared/_GenreIntelligence.cshtml)
        add_tests_matching '^(GenreIntelligenceAutoTagTest|GenreVocabularySurfaceTest|GenreRegionUiGuardrailTest)$' ;;
      *AutoTag*|*autotag*) add_tests_matching '(AutoTag|OneTagger|AlbumIdentity|ManualEnhancement|LastFmAutoTag)' ;;
      DeezSpoTag.Web/Services/ArtistArtworkCatalogService.cs|DeezSpoTag.Web/Services/ArtistArtworkCatalogService.Matching.cs|DeezSpoTag.Web/Services/ArtistArtworkCatalogService.Matching.Overlap.cs|DeezSpoTag.Web/Services/ArtistArtworkTextInspector.cs)
        add_tests_matching '^(ArtistMetadataUpdaterServicePlexPush|ArtistMetadataTargetSelectionGuardrail|DeezerPlaceholderArtwork|ArtistArtworkCatalogService|ArtistMetadataAliasLookup|LogForgingSanitization)Test$' ;;
      DeezSpoTag.Web/Services/ArtistLocation/MusicBrainzArtistLocationService.cs)
        add_tests_matching '^(MusicBrainzArtistLocation|ArtistLocationResolver)' ;;
      DeezSpoTag.Web/Services/PersistentArtistQueueStore.cs)
        add_tests_matching '^ArtistMetadataQueueRecoveryTest$' ;;
      DeezSpoTag.Services/Download/Shared/Models/INotificationSink.cs)
        add_tests_matching '^(NotificationSinkDispatch|DownloadResidualContract|DownloadOrchestrationPendingMutation|EngineFallbackCoordinatorProviderFailure|UpdateCheckService|PublicProviderRegistryShared|WatchlistNotificationEvent|NotificationPreferenceWiring)Test$' ;;
      DeezSpoTag.Web/Controllers/Api/NotificationsApiController.cs|DeezSpoTag.Web/Services/Notifications/*.cs|DeezSpoTag.Web/Services/SignalRDeezSpoTagListener.cs|DeezSpoTag.Web/Views/Settings/_NotificationEventRows.cshtml)
        add_tests_matching '^(NotificationSinkDispatch|NotificationStore|NotificationApiContract|NotificationEventCatalog|NotificationMigration|NotificationWebhookOutbox|NotificationTransportAdapter|NotificationPreferenceWiring|WatchlistNotificationEvent|ActivitiesControllerContract)Test$' ;;
      DeezSpoTag.Web/Services/ArtistMetadata*.cs)
        add_tests_matching '^ArtistMetadata' ;;
      DeezSpoTag.Web/Services/Audiomack/AudiomackArtistLocationService.cs)
        add_tests_matching '^(AudiomackArtistLocation|ArtistLocationResolver)' ;;
      DeezSpoTag.Web/Services/LocalLibraryScanner.cs)
        add_tests_matching '^(LibraryScanTriggerGuardrail|TrackAnalysisBackgroundServiceGuardrail|AudioFileQualityRanker|EmbeddedVibeMetadataReader|VibeOrchestration)Test$' ;;
      DeezSpoTag.Web/Services/TaggingProfileService.cs)
        add_tests_matching '^(TaggingProfile|EmbeddedVibeMetadataReader|VibeAnalyzerGenreEvidence)' ;;
      DeezSpoTag.Web/Services/Vibe/VibeSemanticEvidence.cs)
        add_tests_matching '^(VibeSemanticResolver|VibeAnalyzerGenreEvidence|VibeOrchestration|EmbeddedVibeMetadataReader)Test$' ;;
      DeezSpoTag.Web/Tools/vibe_analyzer.py)
        add_tests_matching '^(VibeAnalyzerWorker|VibeAnalyzerGenreEvidence|SonicEmbeddingModelContract|SonicEmbeddingPooling)Test$' ;;
      DeezSpoTag.Web/Controllers/ActivitiesController.cs)
        add_tests_matching '^(ActivitiesControllerContract|QueueItemErrorLine|WatchlistSettingsBehavior)Test$' ;;
      DeezSpoTag.Services/Download/Queue/DownloadQueueRepository.cs|DeezSpoTag.Services/Download/Queue/DownloadQueueRecoveryPolicy.cs)
        add_tests_matching '^(WatchlistApiContract|WatchlistDurabilityRepository|WatchlistLoadingPerformanceRegression|DownloadQueueRepositoryDuplicate|DownloadQueuePreResolutionRepository|QueueIdentityPreparationService|QueuePreResolutionPlanner)Test$' ;;
      DeezSpoTag.Services/Download/Shared/DeezSpoTagApp.cs|DeezSpoTag.Services/Download/Shared/DeezSpoTagServiceExtensions.cs)
        add_tests_matching '^(DownloadQueueEnqueueHelper|DownloadCancellationRegistry|ManualUnavailableRetryLifecycle|DownloadResidualContract|ActivitiesControllerContract|EngineFallbackCoordinatorProviderFailure|DeezerNullMetadataFallback|QueueIdentityPreparationService|(Zarz)?PublicApiEnhancedDownload)Test$' ;;
      DeezSpoTag.Services/Download/Queue/VerificationRetryService.cs)
        add_tests_matching '^(VerificationRetryService|DownloadOrchestrationPendingMutation|PublicApiVerificationStart)Test$' ;;
      DeezSpoTag.Web/Services/PublicApiVerificationStart.cs)
        add_tests_matching '^(PublicApiVerificationStart|(Zarz)?PublicApiParity)Test$' ;;
      DeezSpoTag.Web/Services/DownloadOrchestrationService.cs)
        add_tests_matching '^(DownloadOrchestrationPendingMutation|VerificationRetryService|DownloadWorkloadWindow)Test$' ;;
      DeezSpoTag.Web/Services/KnownLibraryFileIngestionService.cs|DeezSpoTag.Web/Services/KnownLibraryFilePathSet.cs)
        add_tests_matching '^(DownloadOrchestrationPendingMutation|LibraryScanTriggerGuardrail)Test$' ;;
      DeezSpoTag.Web/Services/ManualUnavailableRetryService.cs)
        add_tests_matching '^ManualUnavailableRetryLifecycleTest$' ;;
      DeezSpoTag.Web/Views/Activities/Index.cshtml)
        add_tests_matching '^(ActivitiesControllerContract|SonicAnalysisSettingsAndPanel|ArtistMetadataAutomationResilience|ReviewTabJs)Test$' ;;
      DeezSpoTag.Web/Services/Review/*|DeezSpoTag.Web/Controllers/Api/ReviewApiController.cs|DeezSpoTag.Web/wwwroot/js/review.js)
        add_tests_matching '^(ReviewStore|ReviewTabJs|ReviewApiControllerAction|AutoTagServiceEligibility)Test$'
        add_test_names 'AutoTagReviewBundleRoutingTest' ;;
      DeezSpoTag.Web/Services/WatchlistFinalizationService.cs)
        add_tests_matching '^(ReviewStore|AutoTagServiceEligibility|WatchlistFinalizationRecovery)Test$' ;;
      DeezSpoTag.Web/Services/AutoTagService.PathHelpers.cs|DeezSpoTag.Web/Services/AutoTagService.RunReports.cs)
        add_tests_matching '^(AutoTagServiceEligibility|ReviewStore|AutoTagConsistencyLifecycle)Test$' ;;
      *ArtistAlias*) add_tests_matching '(ArtistAlias|AliasGroup|ArtistMetadataAlias)' ;;
      DeezSpoTag.Services/Library/*|DeezSpoTag.Web/Services/Library*|DeezSpoTag.Web/Controllers/Api/Library*)
        add_tests_matching '^Library' ;;
      *Playlist*Sync*|*Playlist*Write*|*Playlist*Target*) add_tests_matching '(PlaylistSync|PlaylistMembership|PlaylistRemoval|PlaylistProvisioning|PlaylistPlatform|PlaylistTarget|PlaylistMetadata|PlaylistBatching)' ;;
      DeezSpoTag.Web/Controllers/Api/PlatformAuthApiController.cs)
        add_tests_matching '^(SoulseekConnectionService|SlskdClientContract)Test$' ;;
      DeezSpoTag.Web/wwwroot/js/soulseek.js)
        add_tests_matching '^SoulseekUiGuardrailTest$' ;;
      *Soulseek*|*Slskd*) add_tests_matching '^Soulseek' ;;
      *Spotify*) add_tests_matching '^Spotify' ;;
      *Lyrics*|*lyrics*) add_tests_matching '(Lyrics|Lrc|Ttml)' ;;
      DeezSpoTag.Web/Services/QueueIdentityPreparationService.cs)
        add_tests_matching '^(QueueIdentityPreparationService|QueuePreResolutionPlanner|DownloadQueueWakeSignal|DownloadQueuePreResolutionRepository|DownloadIntentFallbackParity)Test$' ;;
      DeezSpoTag.Services/Download/Queue/QueuePreResolutionPayload.cs)
        add_tests_matching '^(QueuePreResolutionPayload|QueueIdentityPreparationService|DownloadQueuePreResolutionRepository|DownloadIntentFallbackParity|RetryPolicy)Test$' ;;
      DeezSpoTag.Services/Download/Shared/DownloadStageMetrics.cs)
        add_tests_matching '^(DownloadStageMetrics|(Zarz)?PublicApiEnhancedDownload)Test$' ;;
      DeezSpoTag.Services/Download/Queue/QueuePreResolutionPlanner.cs)
        add_tests_matching '^(QueuePreResolutionPlanner|QueueIdentityPreparationService)Test$' ;;
      DeezSpoTag.Services/Download/Fallback/EngineFallbackCoordinator.cs)
        add_tests_matching '^(EngineFallbackCoordinatorProviderFailure|EngineFallbackSearchActivation|FallbackFailureClassificationGuardrail|DownloadIntentFallbackParity|QobuzFallbackSearchPreferenceRegression)Test$' ;;
      DeezSpoTag.Services/Download/Shared/EngineQueueItemBase.cs)
        add_tests_matching '^(QueuePreResolutionPayload|QueueIdentityPreparationService|DownloadIntentFallbackParity|FallbackFailureClassificationGuardrail)Test$' ;;
      DeezSpoTag.Web/Services/DownloadIntentService.cs)
        add_tests_matching '^(DownloadIntentFallbackParity|MatrixOnlyIdentityLookup|QueueArtworkRetention|QueueIdentityPreparationService|FallbackFailureClassificationGuardrail|RetryPolicy|DownloadSourceOrderFallbackParity|QobuzQualityFallback|DeezerFallbackBitrateParity|EngineFallbackCoordinatorProviderFailure|EngineFallbackSearchActivation)Test$' ;;
      *Download/Queue/*|*VerificationRetry*|*PublicApiVerification*|*DownloadIntent*|*DownloadOrchestration*|*DownloadQueueEnqueue*|*DownloadApiController*)
        add_tests_matching '(DownloadQueue|DownloadIntent|VerificationRetry|EngineFallback|PublicApiDownload|PublicDownloadProvider|LogForgingSanitization|DownloadFailureSummaryBuilder|DownloadWorkloadWindow|DownloadOrchestrationPendingMutation)' ;;
      *Download/Fallback/*) add_tests_matching '(Fallback|DownloadIntent)' ;;
      *Download/Apple/*) add_tests_matching '^Apple' ;;
      *Download/Tidal/*|*TidalCatalog*) add_tests_matching '^Tidal' ;;
      *Download/Qobuz/*) add_tests_matching '^Qobuz' ;;
      *Download/Deezer/*) add_tests_matching '^Deezer' ;;
      *SoundCloud*) add_tests_matching '^SoundCloud' ;;
      *Download/Utils/*|*Download/Shared/*)
        add_tests_matching '(AudioTagger|ArtworkFallback|LyricsSettingsPolicy|TechnicalLyricsSettingsApplier|DownloadIntentFallbackParity)' ;;
      *Watchlist*|*watchlist*) add_tests_matching '(Watchlist|MonitoredPlaylist|GroupedToastSummary)' ;;
      *GroupedToastSummaryBuilder*|*DownloadFailureSummaryBuilder*) add_tests_matching '(DownloadFailureSummaryBuilder|NotificationSinkDispatch|WatchlistRunSummaryBuilder)' ;;
      DeezSpoTag.Web/wwwroot/js/home-*|DeezSpoTag.Web/wwwroot/css/home-*|DeezSpoTag.Web/Views/Categories/*|DeezSpoTag.Web/Views/Home/*)
        add_tests_matching '^(AppleBrowse|YouTubeBrowse|AssetUrlGuardrail)' ;;
      *manifest.webmanifest|DeezSpoTag.Web/wwwroot/js/site.js|*CommonFooterScripts*|*CommonHeadAssets*|*Views/Shared/_Layout*)
        add_tests_matching '(PwaInstall|TabPreference|AssetUrlGuardrail)' ;;
      *Views/Settings/*) add_tests_matching '(Settings|AuthenticationStatus|PublicApiProviderRendering)' ;;
      DeezSpoTag.Web/Program.cs) add_tests_matching '(StartupBackgroundWork|PwaInstall|LocalApiAccessSecurity|AssetUrlGuardrail|BoomplayTaggingDisabled|LibraryAlbumMerge)' ;;
      scripts/vibe-runtime-requirements.txt)
        add_tests_matching '^PublishingWorkflowGuardrailTest$' ;;
      DeezSpoTag.Web/Tools/shazam_port/requirements-modern.txt)
        add_tests_matching '^(ShazamRecognitionReliability|ShazamRelatedRuntime)Test$' ;;
      DeezSpoTag.Web/Tools/spotify_librespot/spotizerr-phoenix/requirements.txt)
        add_tests_matching '^(SpotifyCredentialsGenerationGuardrail|TidalSpotifyResolutionGuardrail)Test$' ;;
      DeezSpoTag.Web/Tools/spotify_librespot/*|DeezSpoTag.Web/Tools/spotify_librespot_worker.py)
        add_tests_matching '^(SpotifyCredentialsGenerationGuardrail|TidalSpotifyResolutionGuardrail|SpotifyIncrementalPlaybackGuardrail|SpotifyBlobServiceBlobKind|CredentialProtection)Test$' ;;
      DeezSpoTag.Services/Crypto/PythonDownloadHelper.py)
        add_tests_matching '^(CredentialProtection|DownloadIntentFallbackParity)Test$' ;;
      scripts/genre/*)
        add_tests_matching '^(GenreEra|GenreResearchGeo|GenreRegionUiGuardrail|GenreTaxonomyHierarchy)Test$' ;;
      scripts/docker-parity-smoke.sh)
        add_tests_matching '^(TrackAnalysisBackgroundServiceGuardrail|AppleMusicAccountLoginTab)Test$' ;;
      scripts/gen_amcore_*.py|scripts/transpile_amcore_*.py)
        add_tests_matching '^PublishingWorkflowGuardrailTest$' ;;
      *.csproj)
        add_tests_matching '^PublishingWorkflowGuardrailTest$' ;;
    esac
    # Reuse conventional source-to-test names in addition to the area mappings.
    stem="${file##*/}"
    stem="${stem%.cs}"
    if [[ "$stem" =~ ^[A-Za-z_][A-Za-z0-9_]*$ ]]; then
      add_tests_matching "^${stem}(Test|.*GuardrailTest)$"
    fi
    if [[ ${#selected[@]} -eq "$before" ]]; then unmapped+=("$file"); fi
    # Supplement mapped areas without treating global security checks as feature coverage.
    case "$file" in
      DeezSpoTag.Web/*.cs|DeezSpoTag.Services/*.cs)
        add_tests_matching '^CodeQlCleanupRegressionGuardrailTest$' ;;
    esac
  done <<< "$CHANGED_FILES"

  if [[ ${#unmapped[@]} -gt 0 ]]; then
    
    log "Unmapped changes: add affected-test mappings in scripts/guardrails.sh before pushing."
    printf '  - %s\n' "${unmapped[@]}" >&2
    exit 1
  fi
fi

# Build the test project (including its web dependencies) once, then reuse outputs.
if [[ "$MODE" == "full" || ${#selected[@]} -gt 0 ]]; then
  log "Running build gate..."
  dotnet build DeezSpoTag.Tests/DeezSpoTag.Tests.csproj -c "$BUILD_CONFIG" -f "$TEST_FRAMEWORK" --nologo
  test_args=(--no-build --no-restore -c "$BUILD_CONFIG" -f "$TEST_FRAMEWORK" --nologo --verbosity minimal)
  if [[ "$MODE" == "changed" ]]; then
    mapfile -t selected < <(printf '%s\n' "${selected[@]}" | sort -u)
    filter=""
    for name in "${selected[@]}"; do
      filter+="${filter:+|}FullyQualifiedName~DeezSpoTag.Tests.${name}."
    done
    log "Selected ${#selected[@]} affected test classes: ${selected[*]}"
    test_args+=(--filter "$filter")
  else
    log "Running full test suite..."
  fi
  dotnet test DeezSpoTag.Tests/DeezSpoTag.Tests.csproj "${test_args[@]}"
else
  log "No affected tests selected; running build gate only."
  dotnet build DeezSpoTag.Web/DeezSpoTag.Web.csproj -c "$BUILD_CONFIG" --nologo
fi
log "Guardrails passed."
