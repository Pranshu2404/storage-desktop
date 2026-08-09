/// Dart mirror of the engine's wire contract. Kept deliberately dumb: parsing
/// only, no behaviour, so a contract change is a diff in one file on each side.
///
/// Every model tolerates a missing field. That is what makes the minor version
/// additive in practice rather than only on paper -- a newer engine can add
/// fields to any of these payloads and this UI keeps working.
library;

const protocolMajor = 1;
const protocolMinor = 0;

class ErrorKind {
  static const cancelled = 'Cancelled';
  static const accessDenied = 'AccessDenied';
  static const notFound = 'NotFound';
  static const busy = 'Busy';
  static const unsupported = 'Unsupported';
  static const badRequest = 'BadRequest';
  static const elevationDeclined = 'ElevationDeclined';
  static const elevationFailed = 'ElevationFailed';
  static const restorePointBlocked = 'RestorePointBlocked';
  static const partialFailure = 'PartialFailure';
  static const internal = 'Internal';
  static const engineLost = 'EngineLost'; // synthesised UI-side, see EngineClient
}

class EngineException implements Exception {
  EngineException(this.kind, this.message, {this.remedy, this.retryable = false, this.win32});

  final String kind;
  final String message;
  final String? remedy;
  final bool retryable;
  final int? win32;

  @override
  String toString() => '$kind: $message';
}

class Handshake {
  Handshake(this.major, this.minor, this.version, this.pid, this.elevated, this.capabilities);

  final int major, minor;
  final String version;
  final int pid;
  final bool elevated;
  final List<String> capabilities;

  bool has(String capability) => capabilities.contains(capability);
  String? get catalogWarning => capabilities
      .cast<String?>()
      .firstWhere((c) => c!.startsWith('warning.catalog:'), orElse: () => null)
      ?.substring('warning.catalog:'.length);

  /// A major mismatch means the shapes changed; refuse rather than misread.
  bool get compatible => major == protocolMajor;

  factory Handshake.fromJson(Map<String, dynamic> j) {
    final p = (j['protocol'] as Map?) ?? const {};
    final e = (j['engine'] as Map?) ?? const {};
    return Handshake(
      (p['major'] as num?)?.toInt() ?? 0,
      (p['minor'] as num?)?.toInt() ?? 0,
      e['version'] as String? ?? '?',
      (e['pid'] as num?)?.toInt() ?? 0,
      e['elevated'] as bool? ?? false,
      ((j['capabilities'] as List?) ?? const []).cast<String>(),
    );
  }
}

class Volume {
  Volume(this.path, this.label, this.fileSystem, this.driveType, this.mediaType, this.totalBytes,
      this.freeBytes, this.clusterBytes, this.supportsFastScan, this.isSystemVolume);

  final String path, label, fileSystem, driveType, mediaType;
  final int totalBytes, freeBytes, clusterBytes;
  final bool supportsFastScan, isSystemVolume;

  int get usedBytes => totalBytes - freeBytes;
  double get usedFraction => totalBytes == 0 ? 0 : usedBytes / totalBytes;

  factory Volume.fromJson(Map<String, dynamic> j) => Volume(
        j['path'] as String? ?? '',
        j['label'] as String? ?? '',
        j['fileSystem'] as String? ?? '',
        j['driveType'] as String? ?? '',
        j['mediaType'] as String? ?? 'unknown',
        (j['totalBytes'] as num?)?.toInt() ?? 0,
        (j['freeBytes'] as num?)?.toInt() ?? 0,
        (j['clusterBytes'] as num?)?.toInt() ?? 4096,
        j['supportsFastScan'] as bool? ?? false,
        j['isSystemVolume'] as bool? ?? false,
      );
}

class ScanProgress {
  ScanProgress(this.opId, this.scanId, this.phase, this.dirs, this.files, this.bytes, this.denied,
      this.currentPath, this.elapsedMs, this.dirtyNodes);

  final String opId, scanId, phase;
  final int dirs, files, bytes, denied, elapsedMs;
  final String? currentPath;
  final List<int> dirtyNodes;

  factory ScanProgress.fromJson(Map<String, dynamic> j) => ScanProgress(
        j['opId'] as String? ?? '',
        j['scanId'] as String? ?? '',
        j['phase'] as String? ?? 'enumerating',
        (j['dirsScanned'] as num?)?.toInt() ?? 0,
        (j['filesScanned'] as num?)?.toInt() ?? 0,
        (j['bytesFound'] as num?)?.toInt() ?? 0,
        (j['deniedCount'] as num?)?.toInt() ?? 0,
        j['currentPath'] as String?,
        (j['elapsedMs'] as num?)?.toInt() ?? 0,
        ((j['dirtyNodes'] as List?) ?? const []).map((e) => (e as num).toInt()).toList(),
      );
}

class ScanCompleted {
  ScanCompleted(this.scanId, this.rootId, this.totalBytes, this.totalFiles, this.totalDirs,
      this.denied, this.elapsedMs, this.cancelled, this.mode);

  final String scanId, mode;
  final int rootId, totalBytes, totalFiles, totalDirs, denied, elapsedMs;
  final bool cancelled;

  factory ScanCompleted.fromJson(Map<String, dynamic> j) => ScanCompleted(
        j['scanId'] as String? ?? '',
        (j['rootId'] as num?)?.toInt() ?? 0,
        (j['totalBytes'] as num?)?.toInt() ?? 0,
        (j['totalFiles'] as num?)?.toInt() ?? 0,
        (j['totalDirs'] as num?)?.toInt() ?? 0,
        (j['deniedCount'] as num?)?.toInt() ?? 0,
        (j['elapsedMs'] as num?)?.toInt() ?? 0,
        j['cancelled'] as bool? ?? false,
        j['mode'] as String? ?? 'standard',
      );
}

class Node {
  Node(this.id, this.name, this.isDirectory, this.allocBytes, this.logicalBytes, this.childCount,
      this.fileCount, this.category, this.denied, this.synthetic);

  final int id;
  final String name, category;
  final bool isDirectory, denied, synthetic;
  final int allocBytes, logicalBytes, childCount, fileCount;

  factory Node.fromJson(Map<String, dynamic> j) => Node(
        (j['id'] as num?)?.toInt() ?? -1,
        j['name'] as String? ?? '',
        j['isDirectory'] as bool? ?? false,
        (j['allocBytes'] as num?)?.toInt() ?? 0,
        (j['logicalBytes'] as num?)?.toInt() ?? 0,
        (j['childCount'] as num?)?.toInt() ?? 0,
        (j['fileCount'] as num?)?.toInt() ?? 0,
        j['category'] as String? ?? 'other',
        j['denied'] as bool? ?? false,
        j['synthetic'] as bool? ?? false,
      );
}

class NodeChildren {
  NodeChildren(this.scanId, this.nodeId, this.path, this.totalChildren, this.complete, this.items);

  final String scanId, path;
  final int nodeId, totalChildren;
  final bool complete;
  final List<Node> items;

  factory NodeChildren.fromJson(Map<String, dynamic> j) => NodeChildren(
        j['scanId'] as String? ?? '',
        (j['nodeId'] as num?)?.toInt() ?? 0,
        j['path'] as String? ?? '',
        (j['totalChildren'] as num?)?.toInt() ?? 0,
        j['complete'] as bool? ?? true,
        ((j['items'] as List?) ?? const []).map((e) => Node.fromJson((e as Map).cast())).toList(),
      );
}

class PackageScope {
  PackageScope(this.perUser, this.provisioned, this.installedFor, this.deprovisioned);

  final bool perUser, provisioned, deprovisioned;
  final List<String> installedFor;

  factory PackageScope.fromJson(Map<String, dynamic> j) => PackageScope(
        j['perUser'] as bool? ?? false,
        j['provisioned'] as bool? ?? false,
        ((j['installedFor'] as List?) ?? const []).cast<String>(),
        j['deprovisioned'] as bool? ?? false,
      );
}

class AppPackage {
  AppPackage(this.familyName, this.fullName, this.displayName, this.publisher, this.version,
      this.summary, this.category, this.iconPath, this.installPath, this.scope, this.removalClass,
      this.removalNote, this.catalogued);

  final String familyName, fullName, displayName, publisher, version, summary, category, removalClass;
  final String? iconPath, installPath, removalNote;
  final PackageScope scope;
  final bool catalogued;

  bool get isProtected => removalClass == 'protected';

  /// The one-line scope sentence shown in the list. This is the distinction the
  /// brief calls out, so it gets plain language rather than jargon.
  String get scopeLabel {
    if (scope.provisioned && scope.perUser) return 'Installed and staged for new users';
    if (scope.provisioned) return 'Staged for new users only';
    if (scope.perUser) {
      final n = scope.installedFor.length;
      return n <= 1 ? 'Installed for this user' : 'Installed for $n users';
    }
    return 'Present but not installed';
  }

  factory AppPackage.fromJson(Map<String, dynamic> j) => AppPackage(
        j['familyName'] as String? ?? '',
        j['fullName'] as String? ?? '',
        j['displayName'] as String? ?? '',
        j['publisher'] as String? ?? '',
        j['version'] as String? ?? '',
        j['summary'] as String? ?? '',
        j['category'] as String? ?? 'other',
        j['iconPath'] as String?,
        j['installPath'] as String?,
        PackageScope.fromJson(((j['scope'] as Map?) ?? const {}).cast()),
        j['removalClass'] as String? ?? 'review',
        j['removalNote'] as String?,
        j['catalogued'] as bool? ?? false,
      );
}

class Blocker {
  Blocker(this.kind, this.message, this.remedy);
  final String kind, message, remedy;

  factory Blocker.fromJson(Map<String, dynamic> j) => Blocker(
        j['kind'] as String? ?? '',
        j['message'] as String? ?? '',
        j['remedy'] as String? ?? '',
      );
}

class RemovalStep {
  RemovalStep(this.id, this.title, this.detail, this.expectedMs);
  final String id, title, detail;
  final int expectedMs;

  factory RemovalStep.fromJson(Map<String, dynamic> j) => RemovalStep(
        j['id'] as String? ?? '',
        j['title'] as String? ?? '',
        j['detail'] as String? ?? '',
        (j['expectedMs'] as num?)?.toInt() ?? 0,
      );
}

class Preflight {
  Preflight(this.familyName, this.displayName, this.steps, this.blockers, this.confirmToken,
      this.protectionEnabled, this.protectionReason, this.protectionRemedy);

  final String familyName, displayName, confirmToken;
  final List<RemovalStep> steps;
  final List<Blocker> blockers;
  final bool protectionEnabled;
  final String? protectionReason, protectionRemedy;

  bool get blocked => blockers.isNotEmpty;

  factory Preflight.fromJson(Map<String, dynamic> j) {
    final p = ((j['protection'] as Map?) ?? const {}).cast<String, dynamic>();
    return Preflight(
      j['familyName'] as String? ?? '',
      j['displayName'] as String? ?? '',
      ((j['steps'] as List?) ?? const []).map((e) => RemovalStep.fromJson((e as Map).cast())).toList(),
      ((j['blockers'] as List?) ?? const []).map((e) => Blocker.fromJson((e as Map).cast())).toList(),
      j['confirmToken'] as String? ?? '',
      p['enabled'] as bool? ?? false,
      p['reason'] as String?,
      p['remedy'] as String?,
    );
  }
}

class StepProgress {
  StepProgress(this.stepId, this.status, this.message, this.detail, this.elapsedMs, this.expectedMs);

  final String stepId, status;
  final String? message, detail;
  final int elapsedMs, expectedMs;

  factory StepProgress.fromJson(Map<String, dynamic> j) => StepProgress(
        j['stepId'] as String? ?? '',
        j['status'] as String? ?? 'pending',
        j['message'] as String?,
        j['detail'] as String?,
        (j['elapsedMs'] as num?)?.toInt() ?? 0,
        (j['expectedMs'] as num?)?.toInt() ?? 0,
      );
}

class RemovalResult {
  RemovalResult(this.familyName, this.succeeded, this.partial, this.restorePointSequence,
      this.rollbackHint, this.steps, this.elapsedMs);

  final String familyName;
  final bool succeeded, partial;
  final int restorePointSequence, elapsedMs;
  final String? rollbackHint;
  final List<StepProgress> steps;

  factory RemovalResult.fromJson(Map<String, dynamic> j) => RemovalResult(
        j['familyName'] as String? ?? '',
        j['succeeded'] as bool? ?? false,
        j['partial'] as bool? ?? false,
        (j['restorePointSequence'] as num?)?.toInt() ?? 0,
        j['rollbackHint'] as String?,
        ((j['steps'] as List?) ?? const []).map((e) => StepProgress.fromJson((e as Map).cast())).toList(),
        (j['elapsedMs'] as num?)?.toInt() ?? 0,
      );
}

class LockHolder {
  LockHolder(this.pid, this.name, this.kind, this.canTerminate);
  final int pid;
  final String name, kind;
  final bool canTerminate;

  factory LockHolder.fromJson(Map<String, dynamic> j) => LockHolder(
        (j['pid'] as num?)?.toInt() ?? 0,
        j['name'] as String? ?? '',
        j['kind'] as String? ?? 'process',
        j['canTerminate'] as bool? ?? false,
      );
}

class ShredTarget {
  ShredTarget(this.path, this.name, this.isDirectory, this.sizeBytes, this.fileCount, this.exists,
      this.locked, this.holders, this.encrypted, this.compressed, this.alternateStreams,
      this.requiresElevation, this.mediaType);

  final String path, name, mediaType;
  final bool isDirectory, exists, locked, encrypted, compressed, requiresElevation;
  final int sizeBytes, fileCount;
  final List<LockHolder> holders;
  final List<String> alternateStreams;

  factory ShredTarget.fromJson(Map<String, dynamic> j) => ShredTarget(
        j['path'] as String? ?? '',
        j['name'] as String? ?? '',
        j['isDirectory'] as bool? ?? false,
        (j['sizeBytes'] as num?)?.toInt() ?? 0,
        (j['fileCount'] as num?)?.toInt() ?? 0,
        j['exists'] as bool? ?? false,
        j['locked'] as bool? ?? false,
        ((j['holders'] as List?) ?? const []).map((e) => LockHolder.fromJson((e as Map).cast())).toList(),
        j['encrypted'] as bool? ?? false,
        j['compressed'] as bool? ?? false,
        ((j['alternateStreams'] as List?) ?? const []).cast<String>(),
        j['requiresElevation'] as bool? ?? false,
        j['mediaType'] as String? ?? 'unknown',
      );
}

class ShredPreflight {
  ShredPreflight(this.items, this.totalBytes, this.totalFiles, this.advisories, this.confirmToken);

  final List<ShredTarget> items;
  final int totalBytes, totalFiles;
  final List<Blocker> advisories;
  final String confirmToken;

  bool get anyLocked => items.any((i) => i.locked);
  bool get anyMissing => items.any((i) => !i.exists);
  bool get needsElevation => items.any((i) => i.requiresElevation);

  factory ShredPreflight.fromJson(Map<String, dynamic> j) => ShredPreflight(
        ((j['items'] as List?) ?? const []).map((e) => ShredTarget.fromJson((e as Map).cast())).toList(),
        (j['totalBytes'] as num?)?.toInt() ?? 0,
        (j['totalFiles'] as num?)?.toInt() ?? 0,
        ((j['advisories'] as List?) ?? const []).map((e) => Blocker.fromJson((e as Map).cast())).toList(),
        j['confirmToken'] as String? ?? '',
      );
}

class ShredProgress {
  ShredProgress(this.path, this.fileIndex, this.fileTotal, this.pass, this.passTotal,
      this.bytesWritten, this.bytesTotal, this.elapsedMs);

  final String path;
  final int fileIndex, fileTotal, pass, passTotal, bytesWritten, bytesTotal, elapsedMs;

  double get fraction => bytesTotal == 0 ? 0 : (bytesWritten / bytesTotal).clamp(0.0, 1.0);

  factory ShredProgress.fromJson(Map<String, dynamic> j) => ShredProgress(
        j['path'] as String? ?? '',
        (j['fileIndex'] as num?)?.toInt() ?? 0,
        (j['fileTotal'] as num?)?.toInt() ?? 0,
        (j['pass'] as num?)?.toInt() ?? 0,
        (j['passTotal'] as num?)?.toInt() ?? 0,
        (j['bytesWritten'] as num?)?.toInt() ?? 0,
        (j['bytesTotal'] as num?)?.toInt() ?? 0,
        (j['elapsedMs'] as num?)?.toInt() ?? 0,
      );
}

class ShredOutcome {
  ShredOutcome(this.path, this.status, this.message, this.holders);
  final String path, status;
  final String? message;
  final List<LockHolder> holders;

  factory ShredOutcome.fromJson(Map<String, dynamic> j) => ShredOutcome(
        j['path'] as String? ?? '',
        j['status'] as String? ?? 'failed',
        j['message'] as String?,
        ((j['holders'] as List?) ?? const []).map((e) => LockHolder.fromJson((e as Map).cast())).toList(),
      );
}

class ShredResult {
  ShredResult(this.cancelled, this.erased, this.failed, this.bytesOverwritten, this.elapsedMs, this.outcomes);

  final bool cancelled;
  final int erased, failed, bytesOverwritten, elapsedMs;
  final List<ShredOutcome> outcomes;

  factory ShredResult.fromJson(Map<String, dynamic> j) => ShredResult(
        j['cancelled'] as bool? ?? false,
        (j['erased'] as num?)?.toInt() ?? 0,
        (j['failed'] as num?)?.toInt() ?? 0,
        (j['bytesOverwritten'] as num?)?.toInt() ?? 0,
        (j['elapsedMs'] as num?)?.toInt() ?? 0,
        ((j['outcomes'] as List?) ?? const []).map((e) => ShredOutcome.fromJson((e as Map).cast())).toList(),
      );
}
