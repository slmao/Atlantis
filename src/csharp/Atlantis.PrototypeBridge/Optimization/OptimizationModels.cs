using System;
using System.Collections.Generic;
using System.Linq;

namespace Atlantis.PrototypeBridge.Optimization;

public sealed record OptimizationOptions(
    string Platform = "windows",
    string Profile = "balanced",
    IReadOnlyCollection<string>? EnabledPasses = null,
    IReadOnlyCollection<string>? DisabledPasses = null,
    bool DisableAll = false,
    bool DryRun = false,
    bool Overwrite = false,
    string? CacheDir = null,
    int MaxCandidates = 6)
{
    public const string ConverterVersion = "atlantis.opt/1.0";
    public static readonly string[] AllSupportedPasses = { "O1", "O2", "O3", "O4", "O5" };

    public bool IsPassEnabled(string passId)
    {
        if (DisableAll) return false;
        if (DisabledPasses is not null && DisabledPasses.Contains(passId, StringComparer.OrdinalIgnoreCase)) return false;
        if (EnabledPasses is not null && EnabledPasses.Count > 0)
            return EnabledPasses.Contains(passId, StringComparer.OrdinalIgnoreCase);
        return true;
    }

    public string[] ResolveActivePasses() =>
        AllSupportedPasses.Where(IsPassEnabled).ToArray();
}

public sealed record OptimizationDependencyNode(
    string EntityGuid,
    int NodeId,
    string? ParentToken,
    string? MeshGuid,
    string? MaterialGuid,
    bool IsProtected,
    bool IsWritable,
    bool IsTransparent,
    bool IsTriggerZone);

public sealed record OptimizationOpportunity(
    string PassId,
    string TargetId,
    string Action,
    string Status,
    string Reason,
    long CurrentBytes,
    long EstimatedSavedBytes);

public sealed record OptimizationAssetStats(
    int NodeCount,
    int UniqueMeshes,
    int DuplicateMeshes,
    int UniqueMaterials,
    int DuplicateMaterials,
    int UniqueTextures,
    int DuplicateTextures,
    int UnreferencedAssets,
    long TotalAssetBytes,
    string TextureFormatPolicy);

public sealed record OptimizationAnalysisReport(
    string Schema,
    string ProjectName,
    string Platform,
    string Profile,
    string InputClosureSha256,
    string CrossPlatformCacheKey,
    string DeviceCacheKey,
    OptimizationAssetStats Stats,
    IReadOnlyList<OptimizationDependencyNode> Nodes,
    IReadOnlyList<OptimizationOpportunity> Opportunities)
{
    public const string SchemaId = "atlantis.optimization_analysis/1";
}

public sealed record OptimizationPlanStep(
    int Order,
    string PassId,
    string TargetId,
    string InputDigest,
    string Precondition,
    string ExpectedImpact,
    string Risk,
    string Rollback,
    string AcceptanceMetric);

public sealed record OptimizationPlan(
    string Schema,
    string ProjectName,
    string Platform,
    string Profile,
    bool DisableAll,
    string CrossPlatformCacheKey,
    string DeviceCacheKey,
    IReadOnlyList<OptimizationPlanStep> Steps,
    IReadOnlyList<OptimizationOpportunity> UnsupportedPasses)
{
    public const string SchemaId = "atlantis.optimization_plan/1";
}

public sealed record OptimizationRemapEntry(
    string PassId,
    string AssetType,
    string FromGuid,
    string ToGuid,
    string FromPath,
    string ToPath,
    long SavedBytes,
    string Reason);

public sealed record OptimizationApplyReport(
    string Schema,
    string ProjectName,
    string SourceProjectDir,
    string OutputProjectDir,
    bool AlreadyOptimized,
    bool DisableAll,
    bool CacheHit,
    string CrossPlatformCacheKey,
    string DeviceCacheKey,
    IReadOnlyList<string> AppliedPasses,
    IReadOnlyList<string> SkippedPasses,
    IReadOnlyList<OptimizationOpportunity> UnsupportedPasses,
    IReadOnlyList<OptimizationRemapEntry> Remaps,
    IReadOnlyList<string> PrunedFiles,
    long BeforeBytes,
    long AfterBytes,
    int BeforeUniqueMeshes,
    int AfterUniqueMeshes,
    int BeforeUniqueMaterials,
    int AfterUniqueMaterials,
    int BeforeUniqueTextures,
    int AfterUniqueTextures,
    string TextureFormatPolicy)
{
    public const string SchemaId = "atlantis.optimization_report/1";
}

public sealed record OptimizationVerifyReport(
    string Schema,
    string Verdict,
    bool SemanticPassed,
    bool AssetClosurePassed,
    bool ProtectionIntact,
    int VerifiedPolicies,
    int DivergentTicks,
    long BeforeBytes,
    long AfterBytes,
    double O1N0Ms,
    double O1N1Ms,
    double O1SpeedupPct,
    long O1SteadyStateAllocBytes,
    IReadOnlyList<string> Errors,
    int VerifiedWorkloads = 0,
    int VerifiedInputStreams = 0,
    bool O1EnabledInN0 = false,
    bool O1EnabledInN1 = false)
{
    public const string SchemaId = "atlantis.optimization_verify/1";
}

public sealed record OptimizationCandidateEvaluation(
    string CandidateDir,
    string Verdict,
    bool Accepted,
    double Score,
    string Reason,
    OptimizationVerifyReport Verify);

public sealed record OptimizationSelectReport(
    string Schema,
    string BaselineDir,
    string? SelectedCandidateDir,
    bool RetainedBaselineN0,
    int EvaluatedCount,
    int RejectedCount,
    IReadOnlyList<OptimizationCandidateEvaluation> Candidates)
{
    public const string SchemaId = "atlantis.optimization_select/1";
}
