using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace M2M.Engine.Rpc;

// ---------------------------------------------------------------------------
// Envelope
// ---------------------------------------------------------------------------

/// <summary>
/// A single wire frame. JSON-RPC 2.0 shape. Requests carry an id; notifications
/// do not. We deliberately keep params/result as JsonNode so the envelope layer
/// never needs to know the method set -- adding an operation touches a handler
/// and the contract doc, never this file.
/// </summary>
public sealed class RpcMessage
{
    [JsonPropertyName("jsonrpc")] public string JsonRpc { get; set; } = "2.0";
    [JsonPropertyName("id")] public long? Id { get; set; }
    [JsonPropertyName("method")] public string? Method { get; set; }
    [JsonPropertyName("params")] public JsonNode? Params { get; set; }
    [JsonPropertyName("result")] public JsonNode? Result { get; set; }
    [JsonPropertyName("error")] public RpcError? Error { get; set; }
}

public sealed class RpcError
{
    [JsonPropertyName("code")] public int Code { get; set; }
    [JsonPropertyName("message")] public string Message { get; set; } = "";
    [JsonPropertyName("data")] public RpcErrorData? Data { get; set; }
}

public sealed class RpcErrorData
{
    /// <summary>Stable machine-readable discriminator. The UI switches on this, never on Message.</summary>
    [JsonPropertyName("kind")] public string Kind { get; set; } = ErrorKind.Internal;

    /// <summary>Operator-facing detail. Safe to log, not necessarily safe to show verbatim.</summary>
    [JsonPropertyName("detail")] public string? Detail { get; set; }

    /// <summary>What the user can actually do about it. Shown in error states.</summary>
    [JsonPropertyName("remedy")] public string? Remedy { get; set; }

    /// <summary>True when re-issuing the identical request could plausibly succeed.</summary>
    [JsonPropertyName("retryable")] public bool Retryable { get; set; }

    [JsonPropertyName("win32")] public int? Win32 { get; set; }
}

public static class ErrorKind
{
    public const string Cancelled          = "Cancelled";
    public const string AccessDenied       = "AccessDenied";
    public const string NotFound           = "NotFound";
    public const string Busy               = "Busy";
    public const string Unsupported        = "Unsupported";
    public const string BadRequest         = "BadRequest";
    public const string ElevationDeclined  = "ElevationDeclined";
    public const string ElevationFailed    = "ElevationFailed";
    public const string RestorePointBlocked= "RestorePointBlocked";
    public const string PartialFailure     = "PartialFailure";
    public const string Internal           = "Internal";
}

public static class RpcCode
{
    public const int ParseError     = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams  = -32602;
    public const int InternalError  = -32603;
    /// <summary>Everything domain-level. The `kind` field carries the meaning.</summary>
    public const int DomainError    = -32001;
}

// ---------------------------------------------------------------------------
// session.*
// ---------------------------------------------------------------------------

public sealed class HandshakeResult
{
    [JsonPropertyName("protocol")] public ProtocolVersion Protocol { get; set; } = ProtocolVersion.Current;
    [JsonPropertyName("engine")] public EngineIdentity Engine { get; set; } = new();
    /// <summary>
    /// Additive feature flags. The UI must degrade gracefully when one is absent
    /// rather than assume presence -- this is how minor versions stay additive.
    /// </summary>
    [JsonPropertyName("capabilities")] public List<string> Capabilities { get; set; } = new();
}

public sealed class ProtocolVersion
{
    [JsonPropertyName("major")] public int Major { get; set; }
    [JsonPropertyName("minor")] public int Minor { get; set; }
    public static ProtocolVersion Current => new() { Major = 1, Minor = 0 };
}

public sealed class EngineIdentity
{
    [JsonPropertyName("version")] public string Version { get; set; } = "1.0.0";
    [JsonPropertyName("arch")] public string Arch { get; set; } = "x64";
    [JsonPropertyName("pid")] public int Pid { get; set; }
    /// <summary>Always false for the broker instance. Section 2.3.</summary>
    [JsonPropertyName("elevated")] public bool Elevated { get; set; }
}

// ---------------------------------------------------------------------------
// Operations (long-running work)
// ---------------------------------------------------------------------------

/// <summary>
/// Every long-running method returns exactly this and nothing else. Progress and
/// terminal outcome arrive as notifications keyed by opId. Uniformity here is the
/// reason a new operation costs one handler and zero protocol changes.
/// </summary>
public sealed class OperationHandle
{
    [JsonPropertyName("opId")] public string OpId { get; set; } = "";
}

public sealed class CancelParams
{
    [JsonPropertyName("opId")] public string OpId { get; set; } = "";
}

// ---------------------------------------------------------------------------
// system.*
// ---------------------------------------------------------------------------

public sealed class VolumeInfo
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("fileSystem")] public string FileSystem { get; set; } = "";
    [JsonPropertyName("driveType")] public string DriveType { get; set; } = "";
    [JsonPropertyName("mediaType")] public string MediaType { get; set; } = "unknown"; // ssd | hdd | unknown
    [JsonPropertyName("totalBytes")] public long TotalBytes { get; set; }
    [JsonPropertyName("freeBytes")] public long FreeBytes { get; set; }
    [JsonPropertyName("clusterBytes")] public int ClusterBytes { get; set; }
    /// <summary>NTFS and fixed. Only these support the elevated MFT fast path.</summary>
    [JsonPropertyName("supportsFastScan")] public bool SupportsFastScan { get; set; }
    [JsonPropertyName("isSystemVolume")] public bool IsSystemVolume { get; set; }
}

public sealed class VolumeListResult
{
    [JsonPropertyName("volumes")] public List<VolumeInfo> Volumes { get; set; } = new();
}

public sealed class ProtectionStatus
{
    [JsonPropertyName("volume")] public string Volume { get; set; } = "";
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
    [JsonPropertyName("remedy")] public string? Remedy { get; set; }
    /// <summary>
    /// Windows silently no-ops SRSetRestorePoint when one was made inside the
    /// throttle window. The UI needs to know so it can explain the fast success.
    /// </summary>
    [JsonPropertyName("throttleMinutes")] public int ThrottleMinutes { get; set; }
    [JsonPropertyName("lastRestorePointUtc")] public string? LastRestorePointUtc { get; set; }
}

// ---------------------------------------------------------------------------
// disk.*
// ---------------------------------------------------------------------------

public sealed class ScanStartParams
{
    [JsonPropertyName("volume")] public string Volume { get; set; } = "";
    /// <summary>"standard" (unelevated) | "fast" (elevated MFT). See SUBMISSION-NOTES.</summary>
    [JsonPropertyName("mode")] public string Mode { get; set; } = "standard";
}

public sealed class ScanProgress
{
    [JsonPropertyName("opId")] public string OpId { get; set; } = "";
    [JsonPropertyName("scanId")] public string ScanId { get; set; } = "";
    [JsonPropertyName("phase")] public string Phase { get; set; } = "enumerating";
    [JsonPropertyName("dirsScanned")] public long DirsScanned { get; set; }
    [JsonPropertyName("filesScanned")] public long FilesScanned { get; set; }
    [JsonPropertyName("bytesFound")] public long BytesFound { get; set; }
    [JsonPropertyName("deniedCount")] public long DeniedCount { get; set; }
    [JsonPropertyName("currentPath")] public string? CurrentPath { get; set; }
    [JsonPropertyName("elapsedMs")] public long ElapsedMs { get; set; }
    /// <summary>
    /// Node ids whose aggregate size changed since the last progress tick, capped.
    /// The UI refetches only the ones it is currently showing. This is what makes
    /// progressive rendering possible without pushing the tree across the wire.
    /// </summary>
    [JsonPropertyName("dirtyNodes")] public List<long> DirtyNodes { get; set; } = new();
}

public sealed class ScanCompleted
{
    [JsonPropertyName("opId")] public string OpId { get; set; } = "";
    [JsonPropertyName("scanId")] public string ScanId { get; set; } = "";
    [JsonPropertyName("rootId")] public long RootId { get; set; }
    [JsonPropertyName("totalBytes")] public long TotalBytes { get; set; }
    [JsonPropertyName("totalFiles")] public long TotalFiles { get; set; }
    [JsonPropertyName("totalDirs")] public long TotalDirs { get; set; }
    [JsonPropertyName("deniedCount")] public long DeniedCount { get; set; }
    [JsonPropertyName("elapsedMs")] public long ElapsedMs { get; set; }
    [JsonPropertyName("cancelled")] public bool Cancelled { get; set; }
    [JsonPropertyName("mode")] public string Mode { get; set; } = "standard";
}

public sealed class ChildrenParams
{
    [JsonPropertyName("scanId")] public string ScanId { get; set; } = "";
    [JsonPropertyName("nodeId")] public long NodeId { get; set; }
    [JsonPropertyName("offset")] public int Offset { get; set; }
    [JsonPropertyName("limit")] public int Limit { get; set; } = 200;
    /// <summary>"size" | "name" | "count"</summary>
    [JsonPropertyName("sort")] public string Sort { get; set; } = "size";
    /// <summary>Collapse the long tail below this fraction of the parent into one synthetic node.</summary>
    [JsonPropertyName("tailFraction")] public double TailFraction { get; set; } = 0.0;
}

public sealed class NodeDto
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("isDirectory")] public bool IsDirectory { get; set; }
    /// <summary>Actual on-disk allocation, cluster-rounded. Not logical length.</summary>
    [JsonPropertyName("allocBytes")] public long AllocBytes { get; set; }
    [JsonPropertyName("logicalBytes")] public long LogicalBytes { get; set; }
    [JsonPropertyName("childCount")] public int ChildCount { get; set; }
    [JsonPropertyName("fileCount")] public long FileCount { get; set; }
    /// <summary>Coarse bucket used purely for treemap colour. Data, not logic.</summary>
    [JsonPropertyName("category")] public string Category { get; set; } = "other";
    [JsonPropertyName("denied")] public bool Denied { get; set; }
    /// <summary>Synthetic aggregate node produced by tail collapsing.</summary>
    [JsonPropertyName("synthetic")] public bool Synthetic { get; set; }
    [JsonPropertyName("modifiedUtc")] public string? ModifiedUtc { get; set; }
}

public sealed class ChildrenResult
{
    [JsonPropertyName("scanId")] public string ScanId { get; set; } = "";
    [JsonPropertyName("nodeId")] public long NodeId { get; set; }
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("totalChildren")] public int TotalChildren { get; set; }
    [JsonPropertyName("offset")] public int Offset { get; set; }
    [JsonPropertyName("complete")] public bool Complete { get; set; }
    [JsonPropertyName("items")] public List<NodeDto> Items { get; set; } = new();
}

public sealed class NodePathParams
{
    [JsonPropertyName("scanId")] public string ScanId { get; set; } = "";
    [JsonPropertyName("nodeId")] public long NodeId { get; set; }
}

public sealed class BreadcrumbResult
{
    [JsonPropertyName("segments")] public List<NodeDto> Segments { get; set; } = new();
}

// ---------------------------------------------------------------------------
// packages.*
// ---------------------------------------------------------------------------

public sealed class PackageScope
{
    /// <summary>Installed into at least one user's package repository.</summary>
    [JsonPropertyName("perUser")] public bool PerUser { get; set; }
    /// <summary>Staged in the system image; every NEW profile receives it.</summary>
    [JsonPropertyName("provisioned")] public bool Provisioned { get; set; }
    /// <summary>SIDs of users with the package installed (resolved to names where possible).</summary>
    [JsonPropertyName("installedFor")] public List<string> InstalledFor { get; set; } = new();
    /// <summary>Already in the Deprovisioned deny-list.</summary>
    [JsonPropertyName("deprovisioned")] public bool Deprovisioned { get; set; }
}

public sealed class PackageDto
{
    [JsonPropertyName("familyName")] public string FamilyName { get; set; } = "";
    [JsonPropertyName("fullName")] public string FullName { get; set; } = "";
    [JsonPropertyName("displayName")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("publisher")] public string Publisher { get; set; } = "";
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
    [JsonPropertyName("category")] public string Category { get; set; } = "other";
    [JsonPropertyName("iconPath")] public string? IconPath { get; set; }
    [JsonPropertyName("installPath")] public string? InstallPath { get; set; }
    [JsonPropertyName("sizeBytes")] public long SizeBytes { get; set; }
    [JsonPropertyName("scope")] public PackageScope Scope { get; set; } = new();
    /// <summary>"safe" | "review" | "protected" -- sourced from the catalogue, never inferred in code.</summary>
    [JsonPropertyName("removalClass")] public string RemovalClass { get; set; } = "review";
    [JsonPropertyName("removalNote")] public string? RemovalNote { get; set; }
    [JsonPropertyName("catalogued")] public bool Catalogued { get; set; }
}

public sealed class PackageListResult
{
    [JsonPropertyName("items")] public List<PackageDto> Items { get; set; } = new();
    [JsonPropertyName("catalogVersion")] public string CatalogVersion { get; set; } = "";
    [JsonPropertyName("warnings")] public List<string> Warnings { get; set; } = new();
}

public sealed class PreflightParams
{
    [JsonPropertyName("familyName")] public string FamilyName { get; set; } = "";
}

public sealed class RemovalStepDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("detail")] public string Detail { get; set; } = "";
    [JsonPropertyName("required")] public bool Required { get; set; } = true;
    [JsonPropertyName("expectedMs")] public int ExpectedMs { get; set; }
}

public sealed class PreflightResult
{
    [JsonPropertyName("familyName")] public string FamilyName { get; set; } = "";
    [JsonPropertyName("displayName")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("steps")] public List<RemovalStepDto> Steps { get; set; } = new();
    [JsonPropertyName("protection")] public ProtectionStatus Protection { get; set; } = new();
    /// <summary>Non-empty means the UI must not offer a proceed affordance at all.</summary>
    [JsonPropertyName("blockers")] public List<PreflightBlocker> Blockers { get; set; } = new();
    /// <summary>Echoed back by packages.remove.start. Prevents a stale confirm racing a changed system state.</summary>
    [JsonPropertyName("confirmToken")] public string ConfirmToken { get; set; } = "";
}

public sealed class PreflightBlocker
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("message")] public string Message { get; set; } = "";
    [JsonPropertyName("remedy")] public string Remedy { get; set; } = "";
}

public sealed class RemovalStartParams
{
    [JsonPropertyName("familyName")] public string FamilyName { get; set; } = "";
    [JsonPropertyName("confirmToken")] public string ConfirmToken { get; set; } = "";
}

public sealed class StepProgress
{
    [JsonPropertyName("opId")] public string OpId { get; set; } = "";
    [JsonPropertyName("stepId")] public string StepId { get; set; } = "";
    /// <summary>"pending" | "running" | "succeeded" | "failed" | "skipped"</summary>
    [JsonPropertyName("status")] public string Status { get; set; } = "running";
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("elapsedMs")] public long ElapsedMs { get; set; }
    /// <summary>Historical median for this step. Feeds honest waiting copy, never a fake percentage.</summary>
    [JsonPropertyName("expectedMs")] public int ExpectedMs { get; set; }
    [JsonPropertyName("detail")] public string? Detail { get; set; }
}

public sealed class RemovalCompleted
{
    [JsonPropertyName("opId")] public string OpId { get; set; } = "";
    [JsonPropertyName("familyName")] public string FamilyName { get; set; } = "";
    [JsonPropertyName("succeeded")] public bool Succeeded { get; set; }
    [JsonPropertyName("restorePointSequence")] public long RestorePointSequence { get; set; }
    [JsonPropertyName("steps")] public List<StepProgress> Steps { get; set; } = new();
    /// <summary>Present when some steps landed and others did not. Drives the partial-state UI.</summary>
    [JsonPropertyName("partial")] public bool Partial { get; set; }
    [JsonPropertyName("rollbackHint")] public string? RollbackHint { get; set; }
    [JsonPropertyName("elapsedMs")] public long ElapsedMs { get; set; }
}

// ---------------------------------------------------------------------------
// shred.*
// ---------------------------------------------------------------------------

public sealed class ShredPreflightParams
{
    [JsonPropertyName("paths")] public List<string> Paths { get; set; } = new();
}

public sealed class LockHolder
{
    [JsonPropertyName("pid")] public int Pid { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "process";
    [JsonPropertyName("startedUtc")] public string? StartedUtc { get; set; }
    [JsonPropertyName("canTerminate")] public bool CanTerminate { get; set; }
}

public sealed class ShredTargetDto
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("isDirectory")] public bool IsDirectory { get; set; }
    [JsonPropertyName("sizeBytes")] public long SizeBytes { get; set; }
    [JsonPropertyName("fileCount")] public long FileCount { get; set; }
    [JsonPropertyName("exists")] public bool Exists { get; set; }
    [JsonPropertyName("locked")] public bool Locked { get; set; }
    [JsonPropertyName("holders")] public List<LockHolder> Holders { get; set; } = new();
    [JsonPropertyName("readOnly")] public bool ReadOnly { get; set; }
    [JsonPropertyName("compressed")] public bool Compressed { get; set; }
    [JsonPropertyName("encrypted")] public bool Encrypted { get; set; }
    [JsonPropertyName("sparse")] public bool Sparse { get; set; }
    [JsonPropertyName("alternateStreams")] public List<string> AlternateStreams { get; set; } = new();
    [JsonPropertyName("requiresElevation")] public bool RequiresElevation { get; set; }
    [JsonPropertyName("mediaType")] public string MediaType { get; set; } = "unknown";
}

public sealed class ShredPreflightResult
{
    [JsonPropertyName("items")] public List<ShredTargetDto> Items { get; set; } = new();
    [JsonPropertyName("totalBytes")] public long TotalBytes { get; set; }
    [JsonPropertyName("totalFiles")] public long TotalFiles { get; set; }
    [JsonPropertyName("advisories")] public List<PreflightBlocker> Advisories { get; set; } = new();
    [JsonPropertyName("confirmToken")] public string ConfirmToken { get; set; } = "";
}

public sealed class ShredStartParams
{
    [JsonPropertyName("paths")] public List<string> Paths { get; set; } = new();
    [JsonPropertyName("passes")] public int Passes { get; set; } = 3;
    [JsonPropertyName("confirmToken")] public string ConfirmToken { get; set; } = "";
    /// <summary>Set only after the user explicitly acknowledged the elevated retry.</summary>
    [JsonPropertyName("elevate")] public bool Elevate { get; set; }
}

public sealed class ShredProgress
{
    [JsonPropertyName("opId")] public string OpId { get; set; } = "";
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("fileIndex")] public int FileIndex { get; set; }
    [JsonPropertyName("fileTotal")] public int FileTotal { get; set; }
    [JsonPropertyName("pass")] public int Pass { get; set; }
    [JsonPropertyName("passTotal")] public int PassTotal { get; set; }
    [JsonPropertyName("bytesWritten")] public long BytesWritten { get; set; }
    [JsonPropertyName("bytesTotal")] public long BytesTotal { get; set; }
    [JsonPropertyName("elapsedMs")] public long ElapsedMs { get; set; }
}

public sealed class ShredOutcome
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "erased"; // erased|locked|denied|failed|skipped
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("holders")] public List<LockHolder> Holders { get; set; } = new();
}

public sealed class ShredCompleted
{
    [JsonPropertyName("opId")] public string OpId { get; set; } = "";
    [JsonPropertyName("cancelled")] public bool Cancelled { get; set; }
    [JsonPropertyName("erased")] public int Erased { get; set; }
    [JsonPropertyName("failed")] public int Failed { get; set; }
    [JsonPropertyName("bytesOverwritten")] public long BytesOverwritten { get; set; }
    [JsonPropertyName("elapsedMs")] public long ElapsedMs { get; set; }
    [JsonPropertyName("outcomes")] public List<ShredOutcome> Outcomes { get; set; } = new();
}

// ---------------------------------------------------------------------------
// Catalogue file shape (data/packages.json) -- T3 "schema matters more than count"
// ---------------------------------------------------------------------------

public sealed class CatalogFile
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; }
    [JsonPropertyName("catalogVersion")] public string CatalogVersion { get; set; } = "";
    [JsonPropertyName("defaults")] public CatalogDefaults Defaults { get; set; } = new();
    [JsonPropertyName("packages")] public List<CatalogEntry> Packages { get; set; } = new();
}

public sealed class CatalogDefaults
{
    [JsonPropertyName("removalClass")] public string RemovalClass { get; set; } = "review";
    [JsonPropertyName("category")] public string Category { get; set; } = "other";
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
}

public sealed class CatalogEntry
{
    [JsonPropertyName("familyName")] public string FamilyName { get; set; } = "";
    [JsonPropertyName("displayName")] public string? DisplayName { get; set; }
    [JsonPropertyName("summary")] public string? Summary { get; set; }
    [JsonPropertyName("category")] public string? Category { get; set; }
    [JsonPropertyName("removalClass")] public string? RemovalClass { get; set; }
    [JsonPropertyName("removalNote")] public string? RemovalNote { get; set; }
    /// <summary>
    /// Reinstatement vectors specific to this package. Data, not conditional logic:
    /// the remover walks this list, it does not contain a switch on package name.
    /// </summary>
    [JsonPropertyName("reinstatementGuards")] public List<GuardEntry> ReinstatementGuards { get; set; } = new();
}

public sealed class GuardEntry
{
    /// <summary>"scheduledTask" | "registryValue" | "service"</summary>
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("target")] public string Target { get; set; } = "";
    [JsonPropertyName("valueName")] public string? ValueName { get; set; }
    [JsonPropertyName("valueKind")] public string? ValueKind { get; set; } // dword | string
    [JsonPropertyName("value")] public string? Value { get; set; }
    [JsonPropertyName("optional")] public bool Optional { get; set; }
}

// ---------------------------------------------------------------------------
// AOT serializer context. Every type crossing the wire is registered here.
// Nothing is serialized by reflection -- that would fail under NativeAOT.
// ---------------------------------------------------------------------------

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    GenerationMode = JsonSourceGenerationMode.Default)]
[JsonSerializable(typeof(RpcMessage))]
[JsonSerializable(typeof(RpcError))]
[JsonSerializable(typeof(RpcErrorData))]
[JsonSerializable(typeof(HandshakeResult))]
[JsonSerializable(typeof(OperationHandle))]
[JsonSerializable(typeof(CancelParams))]
[JsonSerializable(typeof(VolumeListResult))]
[JsonSerializable(typeof(VolumeInfo))]
[JsonSerializable(typeof(ProtectionStatus))]
[JsonSerializable(typeof(ScanStartParams))]
[JsonSerializable(typeof(ScanProgress))]
[JsonSerializable(typeof(ScanCompleted))]
[JsonSerializable(typeof(ChildrenParams))]
[JsonSerializable(typeof(ChildrenResult))]
[JsonSerializable(typeof(NodePathParams))]
[JsonSerializable(typeof(BreadcrumbResult))]
[JsonSerializable(typeof(NodeDto))]
[JsonSerializable(typeof(PackageListResult))]
[JsonSerializable(typeof(PackageDto))]
[JsonSerializable(typeof(PreflightParams))]
[JsonSerializable(typeof(PreflightResult))]
[JsonSerializable(typeof(RemovalStartParams))]
[JsonSerializable(typeof(StepProgress))]
[JsonSerializable(typeof(RemovalCompleted))]
[JsonSerializable(typeof(ShredPreflightParams))]
[JsonSerializable(typeof(ShredPreflightResult))]
[JsonSerializable(typeof(ShredStartParams))]
[JsonSerializable(typeof(ShredProgress))]
[JsonSerializable(typeof(ShredCompleted))]
[JsonSerializable(typeof(ShredOutcome))]
[JsonSerializable(typeof(CatalogFile))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(List<string>))]
// Options configuration lives on the [JsonSourceGenerationOptions] attribute above
// the [JsonSerializable] list. A hand-rolled static Options field would hide
// JsonSerializerContext.Options (CS0108); use EngineJson.Default.Options instead.
public sealed partial class EngineJson : JsonSerializerContext
{
}
