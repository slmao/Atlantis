using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Atlantis.Animation.Authoring;

public enum AnimClipLockTargetKind
{
    Clip = 0,
    Slice = 1,
    EventTrack = 2,
}

public sealed class AnimClipSliceDoc
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public float StartSeconds { get; set; }
    public float EndSeconds { get; set; }
    public bool Loop { get; set; } = true;
    public float PreviewSpeed { get; set; } = 1.0f;

    public AnimClipSliceDoc Clone() => new()
    {
        Id = Id, Name = Name, StartSeconds = StartSeconds, EndSeconds = EndSeconds,
        Loop = Loop, PreviewSpeed = PreviewSpeed,
    };
}

public sealed class AnimClipEventDoc
{
    public string Id { get; set; } = string.Empty;
    public string TrackName { get; set; } = "default";
    public float TimeSeconds { get; set; }
    public int EventId { get; set; }
    public int Payload { get; set; }
    public string Name { get; set; } = string.Empty;

    public AnimClipEventDoc Clone() => new()
    {
        Id = Id, TrackName = TrackName, TimeSeconds = TimeSeconds,
        EventId = EventId, Payload = Payload, Name = Name,
    };
}

public sealed class AnimClipLockEntry
{
    public AnimClipLockTargetKind TargetKind { get; set; }
    public string TargetId { get; set; } = string.Empty;
    public string? TrackName { get; set; }
    public string Owner { get; set; } = "Human";
    public string Reason { get; set; } = string.Empty;

    public AnimClipLockEntry Clone() => new()
    {
        TargetKind = TargetKind, TargetId = TargetId, TrackName = TrackName, Owner = Owner, Reason = Reason,
    };
}

public sealed class AnimClipValidationReport
{
    public IReadOnlyList<AnimDiagnostic> Errors { get; init; } = Array.Empty<AnimDiagnostic>();
    public IReadOnlyList<AnimDiagnostic> Warnings { get; init; } = Array.Empty<AnimDiagnostic>();
    public bool IsValid => Errors.Count == 0;
    public IReadOnlyList<AnimDiagnostic> AllDiagnostics => Errors.Concat(Warnings).ToArray();
}

public sealed class ClipMetadataReimportResult
{
    public bool ClipFound { get; init; }
    public bool BlocksPublish { get; init; }
    public AnimationClipMetadataDocument UpdatedMetadata { get; init; } = new();
    public IReadOnlyList<AnimDiagnostic> Diagnostics { get; init; } = Array.Empty<AnimDiagnostic>();
}

// Versioned clip metadata sidecar (atlantis.anim_clip_meta/1) keyed by persistent ClipId (Spec 0276 A2 / ADR 0313).
public sealed class AnimationClipMetadataDocument
{
    public const string CurrentSchemaVersion = "atlantis.anim_clip_meta/1";
    public const float DuplicateEventTimeTolerance = 1e-4f;
    public const float LoopSeamTranslationThreshold = 1e-2f;
    public const float LoopSeamRotationRadThreshold = 0.05f;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public string SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string DocumentId { get; set; } = string.Empty;
    public string ClipId { get; set; } = string.Empty;
    public string SourceGuid { get; set; } = string.Empty;
    public string ClipName { get; set; } = string.Empty;
    public float SourceDurationSeconds { get; set; }
    public float PreviewFps { get; set; } = 30.0f;
    public bool LoopDefault { get; set; } = true;
    public float LoopSeamDeltaTranslation { get; set; }
    public float LoopSeamDeltaRotationRad { get; set; }
    public ulong Revision { get; set; } = 1UL;
    public List<AnimClipSliceDoc> Slices { get; set; } = new();
    public List<AnimClipEventDoc> Events { get; set; } = new();
    public List<AnimClipLockEntry> Locks { get; set; } = new();

    public AnimationClipMetadataDocument Clone() => new()
    {
        SchemaVersion = SchemaVersion,
        DocumentId = DocumentId,
        ClipId = ClipId,
        SourceGuid = SourceGuid,
        ClipName = ClipName,
        SourceDurationSeconds = SourceDurationSeconds,
        PreviewFps = PreviewFps,
        LoopDefault = LoopDefault,
        LoopSeamDeltaTranslation = LoopSeamDeltaTranslation,
        LoopSeamDeltaRotationRad = LoopSeamDeltaRotationRad,
        Revision = Revision,
        Slices = Slices.Select(static s => s.Clone()).ToList(),
        Events = Events.Select(static e => e.Clone()).ToList(),
        Locks = Locks.Select(static l => l.Clone()).ToList(),
    };

    public string Serialize() => JsonSerializer.Serialize(this, JsonOptions);

    public static AnimationClipMetadataDocument Deserialize(string json)
    {
        AnimationClipMetadataDocument? doc = JsonSerializer.Deserialize<AnimationClipMetadataDocument>(json, JsonOptions);
        if (doc is null) throw new InvalidOperationException("Failed to deserialize AnimationClipMetadataDocument.");
        doc.Slices ??= new();
        doc.Events ??= new();
        doc.Locks ??= new();
        return doc;
    }

    // Revision-invariant SHA-256 digest of authored clip semantics (slices, events, fps, loop).
    public string ComputeSemanticHash()
    {
        var semantic = new
        {
            SchemaVersion,
            ClipId,
            SourceGuid,
            SourceDurationSeconds,
            PreviewFps,
            LoopDefault,
            Slices,
            Events = Events.OrderBy(static e => e.TimeSeconds)
                .ThenBy(static e => e.TrackName, StringComparer.Ordinal)
                .ThenBy(static e => e.EventId)
                .ThenBy(static e => e.Id, StringComparer.Ordinal)
                .ToArray(),
        };
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(semantic, JsonOptions));
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    public static float SecondsToNormalized(float seconds, float startSeconds, float endSeconds)
    {
        float span = endSeconds - startSeconds;
        if (span <= 1e-6f || !float.IsFinite(seconds)) return 0.0f;
        return Math.Clamp((seconds - startSeconds) / span, 0.0f, 1.0f);
    }

    public static float NormalizedToSeconds(float normalized, float startSeconds, float endSeconds)
    {
        float span = MathF.Max(0.0f, endSeconds - startSeconds);
        return startSeconds + Math.Clamp(normalized, 0.0f, 1.0f) * span;
    }

    public static int SecondsToFrame(float seconds, float previewFps)
    {
        if (!float.IsFinite(seconds) || !float.IsFinite(previewFps) || previewFps <= 0.0f) return 0;
        return (int)MathF.Round(seconds * previewFps);
    }

    public static string FormatTimeReadout(float seconds, float startSeconds, float endSeconds, float previewFps)
    {
        float norm = SecondsToNormalized(seconds, startSeconds, endSeconds);
        int frame = SecondsToFrame(seconds, previewFps);
        return string.Create(CultureInfo.InvariantCulture,
            $"{seconds:F3}s | {norm * 100.0f:F1}% | f{frame} @ {previewFps:0.#}fps");
    }

    public static AnimClipValidationReport Validate(AnimationClipMetadataDocument doc)
    {
        var errors = new List<AnimDiagnostic>();
        var warnings = new List<AnimDiagnostic>();

        if (!string.Equals(doc.SchemaVersion, CurrentSchemaVersion, StringComparison.Ordinal))
        {
            errors.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, doc.DocumentId, "schemaVersion",
                Expected: CurrentSchemaVersion, Actual: doc.SchemaVersion,
                Suggestion: $"Set schemaVersion to '{CurrentSchemaVersion}'.",
                Message: $"Unsupported clip metadata schema '{doc.SchemaVersion}'."));
        }
        if (string.IsNullOrWhiteSpace(doc.ClipId))
        {
            errors.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, doc.DocumentId, "clipId",
                Suggestion: "Bind metadata to a persistent ClipId.", Message: "ClipId is required."));
        }
        if (!float.IsFinite(doc.SourceDurationSeconds) || doc.SourceDurationSeconds < 0.0f)
        {
            errors.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, doc.DocumentId, "sourceDurationSeconds",
                Expected: ">= 0", Actual: doc.SourceDurationSeconds.ToString(CultureInfo.InvariantCulture),
                Message: "SourceDurationSeconds must be finite and non-negative."));
        }
        if (!float.IsFinite(doc.PreviewFps) || doc.PreviewFps <= 0.0f)
        {
            errors.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, doc.DocumentId, "previewFps",
                Expected: "> 0", Actual: doc.PreviewFps.ToString(CultureInfo.InvariantCulture),
                Suggestion: "Use 24, 30, or 60 fps.", Message: "PreviewFps must be finite and > 0."));
        }

        var sliceIds = new HashSet<string>(StringComparer.Ordinal);
        var sliceNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (AnimClipSliceDoc s in doc.Slices)
        {
            if (string.IsNullOrWhiteSpace(s.Id) || !sliceIds.Add(s.Id))
                errors.Add(new AnimDiagnostic(AnimErrorCode.DuplicateId, s.Id, "id", Message: $"Invalid or duplicate slice id '{s.Id}'."));
            if (string.IsNullOrWhiteSpace(s.Name) || !sliceNames.Add(s.Name))
                errors.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, s.Id, "name", Message: $"Invalid or duplicate slice name '{s.Name}'."));
            if (!float.IsFinite(s.StartSeconds) || !float.IsFinite(s.EndSeconds) ||
                s.StartSeconds < 0.0f || s.EndSeconds > doc.SourceDurationSeconds + 1e-5f || s.StartSeconds >= s.EndSeconds)
            {
                errors.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, s.Id, "range",
                    Expected: $"0 <= start < end <= {doc.SourceDurationSeconds.ToString(CultureInfo.InvariantCulture)}",
                    Actual: $"[{s.StartSeconds.ToString(CultureInfo.InvariantCulture)}, {s.EndSeconds.ToString(CultureInfo.InvariantCulture)}]",
                    Suggestion: "Adjust slice start/end within clip duration.",
                    Message: $"Slice '{s.Name}' range [{s.StartSeconds}, {s.EndSeconds}] is invalid for duration {doc.SourceDurationSeconds}."));
            }
            if (!float.IsFinite(s.PreviewSpeed) || s.PreviewSpeed <= 0.0f)
            {
                errors.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, s.Id, "previewSpeed",
                    Expected: "> 0", Actual: s.PreviewSpeed.ToString(CultureInfo.InvariantCulture),
                    Message: $"Slice '{s.Name}' previewSpeed must be > 0."));
            }
        }

        var eventIds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < doc.Events.Count; ++i)
        {
            AnimClipEventDoc e = doc.Events[i];
            if (string.IsNullOrWhiteSpace(e.Id) || !eventIds.Add(e.Id))
                errors.Add(new AnimDiagnostic(AnimErrorCode.DuplicateId, e.Id, "id", Message: $"Invalid or duplicate event id '{e.Id}'."));
            if (string.IsNullOrWhiteSpace(e.TrackName))
                errors.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, e.Id, "trackName", Message: $"Event '{e.Id}' requires a trackName."));
            if (!float.IsFinite(e.TimeSeconds) || e.TimeSeconds < 0.0f || e.TimeSeconds > doc.SourceDurationSeconds + 1e-5f)
            {
                errors.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, e.Id, "timeSeconds",
                    Expected: $"[0, {doc.SourceDurationSeconds.ToString(CultureInfo.InvariantCulture)}]",
                    Actual: e.TimeSeconds.ToString(CultureInfo.InvariantCulture),
                    Suggestion: "Move or remove out-of-range event marker.",
                    Message: $"Event '{e.Id}' time {e.TimeSeconds}s lies outside clip duration [0, {doc.SourceDurationSeconds}s]."));
            }
            for (int j = i + 1; j < doc.Events.Count; ++j)
            {
                AnimClipEventDoc other = doc.Events[j];
                if (string.Equals(e.TrackName, other.TrackName, StringComparison.Ordinal) &&
                    e.EventId == other.EventId &&
                    MathF.Abs(e.TimeSeconds - other.TimeSeconds) <= DuplicateEventTimeTolerance)
                {
                    warnings.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, other.Id, "duplicateEvent",
                        Expected: "unique event timestamp per track",
                        Actual: $"{other.TrackName}@{other.TimeSeconds.ToString(CultureInfo.InvariantCulture)}s (eventId={other.EventId})",
                        Suggestion: $"Remove duplicate event '{other.Id}' or shift its timestamp.",
                        Message: $"Duplicate event '{other.Id}' coincides with '{e.Id}' on track '{other.TrackName}' at {other.TimeSeconds:F3}s."));
                }
            }
        }

        if (doc.LoopDefault &&
            (doc.LoopSeamDeltaTranslation > LoopSeamTranslationThreshold ||
             doc.LoopSeamDeltaRotationRad > LoopSeamRotationRadThreshold))
        {
            warnings.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, doc.DocumentId, "loopSeam",
                Expected: $"translation <= {LoopSeamTranslationThreshold}m and rotation <= {LoopSeamRotationRadThreshold}rad",
                Actual: $"dT={doc.LoopSeamDeltaTranslation:F4}m, dR={doc.LoopSeamDeltaRotationRad:F4}rad",
                Suggestion: "Disable loopDefault or author a non-destructive loop slice with matching start/end pose.",
                Message: $"Loop seam detected on clip '{doc.ClipName}' (dT={doc.LoopSeamDeltaTranslation:F4}m, dR={doc.LoopSeamDeltaRotationRad:F4}rad)."));
        }

        return new AnimClipValidationReport { Errors = errors, Warnings = warnings };
    }

    // Reconciles authored slices, event markers, and locks against a reimported AnimationLibrary by persistent ClipId (Spec 0276 A2 R2).
    public static ClipMetadataReimportResult ReconcileClipMetadataWithLibrary(
        AnimationClipMetadataDocument metadata,
        AnimationLibraryDocument updatedLibrary)
    {
        AnimationClipMetadataDocument updated = metadata.Clone();
        var diags = new List<AnimDiagnostic>();

        AnimationLibraryClipDoc? matched = updatedLibrary.Clips.Find(
            c => string.Equals(c.ClipId, metadata.ClipId, StringComparison.Ordinal));
        if (matched is null)
        {
            diags.Add(new AnimDiagnostic(AnimErrorCode.ObjectNotFound, metadata.DocumentId, "clipId",
                Actual: metadata.ClipId,
                Suggestion: "Remap clip metadata to a replacement ClipId from the updated library; existing markers were preserved.",
                Message: $"ClipId '{metadata.ClipId}' ('{metadata.ClipName}') not found in reimported library '{updatedLibrary.SourceGuid}'."));
            return new ClipMetadataReimportResult
            {
                ClipFound = false,
                BlocksPublish = true,
                UpdatedMetadata = updated,
                Diagnostics = diags,
            };
        }

        updated.SourceGuid = updatedLibrary.SourceGuid;
        updated.ClipName = matched.Name;
        updated.SourceDurationSeconds = matched.DurationSeconds;

        bool blocksPublish = false;
        foreach (AnimClipSliceDoc s in updated.Slices)
        {
            if (s.EndSeconds > matched.DurationSeconds + 1e-5f || s.StartSeconds >= matched.DurationSeconds)
            {
                blocksPublish = true;
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, s.Id, "range",
                    Expected: $"<= {matched.DurationSeconds.ToString(CultureInfo.InvariantCulture)}s",
                    Actual: $"[{s.StartSeconds.ToString(CultureInfo.InvariantCulture)}, {s.EndSeconds.ToString(CultureInfo.InvariantCulture)}]",
                    Suggestion: "Trim slice range to fit updated clip duration; marker preserved for review.",
                    Message: $"Slice '{s.Name}' exceeds updated clip duration ({matched.DurationSeconds:F3}s) after reimport."));
            }
        }
        foreach (AnimClipEventDoc e in updated.Events)
        {
            if (e.TimeSeconds > matched.DurationSeconds + 1e-5f)
            {
                blocksPublish = true;
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, e.Id, "timeSeconds",
                    Expected: $"[0, {matched.DurationSeconds.ToString(CultureInfo.InvariantCulture)}s]",
                    Actual: $"{e.TimeSeconds.ToString(CultureInfo.InvariantCulture)}s",
                    Suggestion: "Move or remove out-of-bounds event marker after reimport; marker preserved for review.",
                    Message: $"Event '{e.Id}' ({e.TimeSeconds:F3}s) exceeds updated clip duration ({matched.DurationSeconds:F3}s) after reimport."));
            }
        }

        return new ClipMetadataReimportResult
        {
            ClipFound = true,
            BlocksPublish = blocksPublish,
            UpdatedMetadata = updated,
            Diagnostics = diags,
        };
    }
}
