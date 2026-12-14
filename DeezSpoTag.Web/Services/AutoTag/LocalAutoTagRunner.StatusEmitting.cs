using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DeezSpoTag.Core.Models;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Core.Security;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Apple;
using DeezSpoTag.Services.Download.Apple;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Utils;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using TagLib;
using IOFile = System.IO.File;
using DownloadLyricsService = DeezSpoTag.Services.Download.Utils.LyricsService;
using LyricsProviderRegistry = DeezSpoTag.Services.Download.Utils.LyricsProviderRegistry;

namespace DeezSpoTag.Web.Services.AutoTag;

public sealed partial class LocalAutoTagRunner : IAutoTagRunner
{

    private sealed record StatusEmissionDetails
    {
        public string? Message { get; init; }
        public double? Accuracy { get; init; }
        public bool UsedShazam { get; init; }
        public AutoTagReviewMetadata? Review { get; init; }
        public string? Outcome { get; init; }
        public ProviderTagPlan? TagPlan { get; init; }
        public AutoTagMatchResult? Match { get; init; }
        public IReadOnlyCollection<SupportedTag>? ReturnedTags { get; init; }
        public IReadOnlyCollection<SupportedTag>? WrittenTags { get; init; }
        public IReadOnlyCollection<SupportedTag>? MissingTags { get; init; }
    }

    private static void HandleRejectedManualRelease(
        AutoTagFileRunContext context,
        AutoTagAudioInfo source,
        AutoTagTrack candidate,
        string reason,
        bool usedShazam,
        ProviderTagPlan tagPlan,
        AutoTagMatchResult match)
    {
        if (IsLastPlatform(context) && !WasTaggedByAnyPlatform(context))
        {
            EmitReviewStatus(
                context,
                reason,
                usedShazam,
                AutoTagReviewMetadata.FromMatch(source, candidate),
                "rejected",
                tagPlan,
                match);
            context.Plan.ReviewedFiles.Add(context.File);
            return;
        }

        EmitSkippedStatus(context, reason, usedShazam, "rejected", tagPlan, match);
    }

    private static void EmitSkippedStatus(
        AutoTagFileRunContext context,
        string message,
        bool usedShazam = false,
        string? outcome = null,
        ProviderTagPlan? tagPlan = null,
        AutoTagMatchResult? match = null)
    {
        EmitStatus(context, "skipped", new StatusEmissionDetails
        {
            Message = message,
            Accuracy = null,
            UsedShazam = usedShazam,
            Outcome = outcome,
            TagPlan = tagPlan,
            Match = match
        });
    }

    private static void EmitErrorStatus(
        AutoTagFileRunContext context,
        string message,
        bool usedShazam,
        string? outcome = null,
        ProviderTagPlan? tagPlan = null,
        AutoTagMatchResult? match = null)
    {
        EmitStatus(context, "error", new StatusEmissionDetails
        {
            Message = message,
            UsedShazam = usedShazam,
            Outcome = outcome,
            TagPlan = tagPlan,
            Match = match
        });
    }

    private static void EmitReviewStatus(
        AutoTagFileRunContext context,
        string message,
        bool usedShazam,
        AutoTagReviewMetadata? review,
        string? outcome = null,
        ProviderTagPlan? tagPlan = null,
        AutoTagMatchResult? match = null)
    {
        EmitStatus(context, "review", new StatusEmissionDetails
        {
            Message = message,
            UsedShazam = usedShazam,
            Review = review,
            Outcome = outcome,
            TagPlan = tagPlan,
            Match = match
        });
    }

    private static void EmitTaggingStatus(AutoTagFileRunContext context, double? accuracy, bool usedShazam)
    {
        EmitStatus(context, "tagging", new StatusEmissionDetails
        {
            Accuracy = accuracy,
            UsedShazam = usedShazam
        });
    }

    private static void EmitTaggedStatus(
        AutoTagFileRunContext context,
        StatusEmissionDetails details)
        => EmitStatus(context, "tagged", details);

    private static void EmitStatus(
        AutoTagFileRunContext context,
        string status,
        StatusEmissionDetails details)
    {
        var message = details.Message;
        var accuracy = details.Accuracy;
        var usedShazam = details.UsedShazam;
        var review = details.Review;
        var outcome = details.Outcome;
        var tagPlan = details.TagPlan;
        var match = details.Match;
        var returnedTags = details.ReturnedTags;
        var writtenTags = details.WrittenTags;
        var missingTags = details.MissingTags;
        var isLyricsPlatform = string.Equals(context.Platform, LyricsPlatform, StringComparison.OrdinalIgnoreCase);
        context.StatusCallback(new TaggingStatusWrap
        {
            Platform = context.Platform,
            Progress = context.Progress,
            PlatformIndex = context.PlatformIndex,
            PlatformCount = context.Plan.PlatformCount,
            FileIndex = context.FileIndex,
            FileCount = context.Plan.FileCount,
            NextPlatformIndex = context.NextPlatformIndex,
            NextFileIndex = context.NextFileIndex,
            BatchNumber = context.BatchNumber,
            BatchCount = context.BatchCount,
            BatchSize = context.BatchSize,
            BatchProcessed = context.BatchProcessed,
            Status = new TaggingStatus
            {
                Status = status,
                Path = context.File,
                Message = message,
                Accuracy = accuracy,
                UsedShazam = usedShazam,
                Outcome = outcome,
                RecognitionStrategy = ResolveRecognitionStrategy(match),
                RequestedTags = (tagPlan?.Requested.AsEnumerable() ?? Enumerable.Empty<SupportedTag>()).Select(ToTagKey).OrderBy(tag => tag, StringComparer.Ordinal).ToList(),
                ReturnedTags = (returnedTags ?? Array.Empty<SupportedTag>()).Select(ToTagKey).OrderBy(tag => tag, StringComparer.Ordinal).ToList(),
                WrittenTags = (writtenTags ?? Array.Empty<SupportedTag>()).Select(ToTagKey).OrderBy(tag => tag, StringComparer.Ordinal).ToList(),
                RetainedTags = (tagPlan?.Retained.AsEnumerable() ?? Enumerable.Empty<SupportedTag>()).Select(ToTagKey).OrderBy(tag => tag, StringComparer.Ordinal).ToList(),
                MissingTags = (missingTags?.AsEnumerable() ?? tagPlan?.Eligible.AsEnumerable() ?? Enumerable.Empty<SupportedTag>()).Select(ToTagKey).OrderBy(tag => tag, StringComparer.Ordinal).ToList(),
                ReviewReason = review?.Reason ?? message,
                LyricsBadges = isLyricsPlatform
                    ? ResolveLyricsTimingBadges(context.File)
                    : new List<string>(),
                ArtworkBadges = ResolveAnimatedArtworkBadges(context.File, context.Plan.Settings),
                LyricsCoverUrl = isLyricsPlatform ? ResolveLyricsRowCoverUrl(context.File) : null,
                SourceTitle = isLyricsPlatform
                    ? (match?.Track.Title ?? review?.SourceTitle)
                    : review?.SourceTitle,
                SourceArtist = isLyricsPlatform
                    ? (match?.Track.Artists.FirstOrDefault() ?? review?.SourceArtist)
                    : review?.SourceArtist,
                SourceIsrc = review?.SourceIsrc,
                SourceDurationSeconds = review?.SourceDurationSeconds,
                SourceAlbum = isLyricsPlatform
                    ? (match?.Track.Album ?? review?.SourceAlbum)
                    : review?.SourceAlbum,
                CandidateTitle = review?.CandidateTitle,
                CandidateArtist = review?.CandidateArtist,
                CandidateAlbum = review?.CandidateAlbum,
                CandidateIsrc = review?.CandidateIsrc,
                CandidateDurationSeconds = review?.CandidateDurationSeconds,
                DestinationFolderId = context.Plan.Config.ManualDestinationFolderId
                    ?? context.Plan.Config.DestinationFolderId
                    ?? context.Plan.Config.DestinationFolderScopes?.FirstOrDefault()?.Id
            }
        });
    }
}
