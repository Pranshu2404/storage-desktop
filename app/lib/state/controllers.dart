import 'dart:async';
import 'package:flutter/foundation.dart';

import '../ipc/engine_client.dart';
import '../ipc/protocol.dart';

/// Session-level state: the engine connection itself, plus the volume list.
///
/// The engine's health is state the whole app reads, not an exception that
/// happens to be thrown somewhere. That is what makes T7 recovery a designed
/// screen rather than a stuck spinner.
class SessionController extends ChangeNotifier {
  SessionController(this.engine) {
    _lifecycle = engine.lifecycle.listen((event) {
      if (event.lost) {
        engineError = event.error;
        connected = false;
      } else {
        engineError = null;
        connected = true;
      }
      notifyListeners();
    });
  }

  final EngineClient engine;
  late final StreamSubscription<EngineLifecycle> _lifecycle;

  bool booting = true;
  bool connected = false;
  EngineException? engineError;
  Handshake? handshake;

  List<Volume> volumes = const [];
  Volume? selected;

  Future<void> boot() async {
    booting = true;
    engineError = null;
    notifyListeners();

    try {
      handshake = await engine.start();
      connected = true;
      await loadVolumes();
    } on EngineException catch (e) {
      engineError = e;
      connected = false;
    } catch (e) {
      engineError = EngineException(ErrorKind.internal, e.toString());
      connected = false;
    } finally {
      booting = false;
      notifyListeners();
    }
  }

  Future<void> reconnect() async {
    booting = true;
    engineError = null;
    notifyListeners();
    try {
      handshake = await engine.restart();
      connected = true;
      await loadVolumes();
    } on EngineException catch (e) {
      engineError = e;
      connected = false;
    } finally {
      booting = false;
      notifyListeners();
    }
  }

  Future<void> loadVolumes() async {
    final result = await engine.call('system.volumes.list', null) as Map;
    volumes = ((result['volumes'] as List?) ?? const [])
        .map((e) => Volume.fromJson((e as Map).cast()))
        .toList();
    if (selected == null) {
      final system = volumes.where((v) => v.isSystemVolume);
      selected = system.isNotEmpty ? system.first : (volumes.isNotEmpty ? volumes.first : null);
    }
    notifyListeners();
  }

  void selectVolume(Volume v) {
    selected = v;
    notifyListeners();
  }

  @override
  void dispose() {
    _lifecycle.cancel();
    super.dispose();
  }
}

enum ScanPhase { idle, running, done, cancelled, failed }

/// Owns one scan at a time. Node data is NEVER accumulated into a full tree
/// here: only the currently visible level is cached, keyed by node id, and it is
/// evicted on drill. The tree lives in the engine.
class ScanController extends ChangeNotifier {
  ScanController(this.engine) {
    _sub = engine.notifications.listen(_onNotification);
  }

  final EngineClient engine;
  late final StreamSubscription<EngineNotification> _sub;

  ScanPhase phase = ScanPhase.idle;
  String? opId;
  String? scanId;
  String mode = 'standard';
  String? volumePath;

  ScanProgress? progress;
  ScanCompleted? completed;
  EngineException? error;

  /// Breadcrumb of node ids, root first.
  List<Node> path = const [];
  NodeChildren? level;
  bool levelLoading = false;
  Node? hovered;

  int _pendingLevelRequest = 0;
  Timer? _refreshDebounce;

  bool get isRunning => phase == ScanPhase.running;
  int get currentNodeId => path.isEmpty ? 0 : path.last.id;

  Future<void> start(Volume volume, {String scanMode = 'standard'}) async {
    reset();
    phase = ScanPhase.running;
    mode = scanMode;
    volumePath = volume.path;
    notifyListeners();

    try {
      final result = await engine.call('disk.scan.start', {
        'volume': volume.path,
        'mode': scanMode,
      }) as Map;
      opId = result['opId'] as String?;
    } on EngineException catch (e) {
      phase = ScanPhase.failed;
      error = e;
      notifyListeners();
    }
  }

  /// Cancellation stops the work in the engine. The UI does not simply stop
  /// listening -- the notification loop keeps running until the engine confirms,
  /// and partial results stay on screen because they are real.
  void cancel() {
    final id = opId;
    if (id != null) engine.cancel(id);
  }

  void reset() {
    if (scanId != null) {
      // Let the engine free the node store rather than holding a million nodes
      // for a scan nobody is looking at.
      engine.call('disk.scan.release', {'scanId': scanId}).ignore();
    }
    phase = ScanPhase.idle;
    opId = null;
    scanId = null;
    progress = null;
    completed = null;
    error = null;
    path = const [];
    level = null;
    hovered = null;
  }

  void _onNotification(EngineNotification n) {
    switch (n.method) {
      case 'disk.scan.progress':
        final p = ScanProgress.fromJson(n.map);
        if (opId != null && p.opId != opId) return;
        progress = p;

        if (scanId == null && p.scanId.isNotEmpty) {
          scanId = p.scanId;
          // Root children become requestable the instant the scan id exists.
          _openRoot();
        }

        // Progressive rendering: refetch only when a node we are actually
        // looking at changed. Refetching on every tick regardless would be a
        // 4 Hz round trip for data that did not move.
        final visible = level?.nodeId;
        if (visible != null && (p.dirtyNodes.contains(visible) || p.dirtyNodes.isEmpty)) {
          _scheduleRefresh();
        }
        notifyListeners();

      case 'disk.scan.completed':
        final c = ScanCompleted.fromJson(n.map);
        if (scanId != null && c.scanId != scanId) return;
        completed = c;
        phase = c.cancelled ? ScanPhase.cancelled : ScanPhase.done;
        _loadLevel(currentNodeId, force: true);
        notifyListeners();

      case 'disk.scan.failed':
        phase = ScanPhase.failed;
        error = EngineException(
          ErrorKind.internal,
          n.map['message'] as String? ?? 'The scan could not run.',
          remedy: n.map['detail'] as String?,
          retryable: true,
        );
        notifyListeners();
    }
  }

  void _scheduleRefresh() {
    _refreshDebounce?.cancel();
    _refreshDebounce = Timer(const Duration(milliseconds: 350), () {
      if (level != null) _loadLevel(level!.nodeId, silent: true);
    });
  }

  Future<void> _openRoot() async {
    final rootId = 0;
    path = const [];
    await _loadLevel(rootId, force: true);
    await _loadBreadcrumb(rootId);
  }

  Future<void> drillInto(Node node) async {
    if (!node.isDirectory || node.synthetic) return;
    hovered = null;
    await _loadLevel(node.id, force: true);
    await _loadBreadcrumb(node.id);
  }

  Future<void> drillTo(int index) async {
    if (index < 0 || index >= path.length) return;
    final node = path[index];
    await _loadLevel(node.id, force: true);
    await _loadBreadcrumb(node.id);
  }

  Future<void> drillUp() async {
    if (path.length < 2) return;
    await drillTo(path.length - 2);
  }

  Future<void> _loadBreadcrumb(int nodeId) async {
    if (scanId == null) return;
    try {
      final result = await engine.call('disk.node.path', {'scanId': scanId, 'nodeId': nodeId}) as Map;
      path = ((result['segments'] as List?) ?? const [])
          .map((e) => Node.fromJson((e as Map).cast()))
          .toList();
      notifyListeners();
    } on EngineException {
      // A stale breadcrumb is cosmetic; the level below is what matters.
    }
  }

  Future<void> _loadLevel(int nodeId, {bool force = false, bool silent = false}) async {
    if (scanId == null) return;
    final token = ++_pendingLevelRequest;

    if (!silent) {
      levelLoading = true;
      if (force) level = null;
      notifyListeners();
    }

    try {
      final result = await engine.call('disk.node.children', {
        'scanId': scanId,
        'nodeId': nodeId,
        'offset': 0,
        // A treemap cannot usefully render more than a few hundred tiles; asking
        // for more would be paging in data to throw away.
        'limit': 400,
        'sort': 'size',
        // Fold anything under 0.15% of the parent into one aggregate tile.
        'tailFraction': 0.0015,
      }) as Map;

      if (token != _pendingLevelRequest) return; // superseded by a newer drill
      level = NodeChildren.fromJson(result.cast());
      error = null;
    } on EngineException catch (e) {
      if (token != _pendingLevelRequest) return;
      if (e.kind != ErrorKind.notFound) error = e;
    } finally {
      if (token == _pendingLevelRequest) {
        levelLoading = false;
        notifyListeners();
      }
    }
  }

  void setHovered(Node? node) {
    if (identical(node, hovered)) return;
    hovered = node;
    notifyListeners();
  }

  @override
  void dispose() {
    _refreshDebounce?.cancel();
    _sub.cancel();
    super.dispose();
  }
}

/// Package inventory plus the removal flow.
class PackagesController extends ChangeNotifier {
  PackagesController(this.engine) {
    _sub = engine.notifications.listen(_onNotification);
  }

  final EngineClient engine;
  late final StreamSubscription<EngineNotification> _sub;

  bool loading = false;
  EngineException? error;
  List<AppPackage> items = const [];
  List<String> warnings = const [];
  String? expandedFamily;
  String query = '';

  // Removal flow
  Preflight? preflight;
  bool preflightLoading = false;
  String? removalOpId;
  final Map<String, StepProgress> stepStates = {};
  RemovalResult? removalResult;
  EngineException? removalError;
  bool removing = false;

  List<AppPackage> get visible {
    if (query.trim().isEmpty) return items;
    final q = query.toLowerCase();
    return items
        .where((p) =>
            p.displayName.toLowerCase().contains(q) ||
            p.summary.toLowerCase().contains(q) ||
            p.familyName.toLowerCase().contains(q))
        .toList();
  }

  Future<void> load() async {
    loading = true;
    error = null;
    notifyListeners();
    try {
      final result = await engine.call('packages.list', null) as Map;
      items = ((result['items'] as List?) ?? const [])
          .map((e) => AppPackage.fromJson((e as Map).cast()))
          .toList();
      warnings = ((result['warnings'] as List?) ?? const []).cast<String>();
    } on EngineException catch (e) {
      error = e;
    } finally {
      loading = false;
      notifyListeners();
    }
  }

  void toggleExpanded(String familyName) {
    expandedFamily = expandedFamily == familyName ? null : familyName;
    notifyListeners();
  }

  void setQuery(String value) {
    query = value;
    notifyListeners();
  }

  Future<void> beginRemoval(AppPackage pkg) async {
    preflight = null;
    preflightLoading = true;
    removalResult = null;
    removalError = null;
    stepStates.clear();
    notifyListeners();

    try {
      final result = await engine.call('packages.remove.preflight', {'familyName': pkg.familyName}) as Map;
      preflight = Preflight.fromJson(result.cast());
    } on EngineException catch (e) {
      removalError = e;
    } finally {
      preflightLoading = false;
      notifyListeners();
    }
  }

  void cancelRemovalFlow() {
    if (removing && removalOpId != null) engine.cancel(removalOpId!);
    preflight = null;
    removalOpId = null;
    removalResult = null;
    removalError = null;
    removing = false;
    stepStates.clear();
    notifyListeners();
  }

  Future<void> confirmRemoval() async {
    final pf = preflight;
    if (pf == null || pf.blocked) return;

    removing = true;
    removalError = null;
    removalResult = null;
    stepStates.clear();
    for (final s in pf.steps) {
      stepStates[s.id] = StepProgress(s.id, 'pending', null, null, 0, s.expectedMs);
    }
    notifyListeners();

    try {
      final result = await engine.call('packages.remove.start', {
        'familyName': pf.familyName,
        'confirmToken': pf.confirmToken,
      }) as Map;
      removalOpId = result['opId'] as String?;
    } on EngineException catch (e) {
      removing = false;
      removalError = e;
      notifyListeners();
    }
  }

  void _onNotification(EngineNotification n) {
    switch (n.method) {
      case 'packages.remove.progress':
        final step = StepProgress.fromJson(n.map);
        stepStates[step.stepId] = step;
        notifyListeners();

      case 'packages.remove.completed':
      case 'packages.remove.failed':
        removalResult = RemovalResult.fromJson(n.map);
        removing = false;
        for (final s in removalResult!.steps) {
          stepStates[s.stepId] = s;
        }
        notifyListeners();
        // The inventory has changed underneath us.
        load();
    }
  }

  @override
  void dispose() {
    _sub.cancel();
    super.dispose();
  }
}

enum ShredStage { idle, checking, review, confirming, running, done }

class ShredController extends ChangeNotifier {
  ShredController(this.engine) {
    _sub = engine.notifications.listen(_onNotification);
  }

  final EngineClient engine;
  late final StreamSubscription<EngineNotification> _sub;

  ShredStage stage = ShredStage.idle;
  List<String> dropped = const [];
  ShredPreflight? preflight;
  ShredProgress? progress;
  ShredResult? result;
  EngineException? error;
  String? opId;
  int passes = 3;

  /// Two-stage confirmation. `armed` is only true once the user has explicitly
  /// acknowledged the consequence text; the execute control does not exist before
  /// that. There is no single action anywhere that reaches execution.
  bool armed = false;

  Future<void> accept(List<String> paths) async {
    if (paths.isEmpty) return;
    dropped = paths;
    stage = ShredStage.checking;
    error = null;
    result = null;
    armed = false;
    notifyListeners();

    try {
      final r = await engine.call('shred.preflight', {'paths': paths}) as Map;
      preflight = ShredPreflight.fromJson(r.cast());
      stage = ShredStage.review;
    } on EngineException catch (e) {
      error = e;
      stage = ShredStage.idle;
    } finally {
      notifyListeners();
    }
  }

  Future<void> recheck() async {
    if (dropped.isEmpty) return;
    await accept(dropped);
  }

  void arm(bool value) {
    armed = value;
    notifyListeners();
  }

  void setPasses(int value) {
    passes = value;
    notifyListeners();
  }

  Future<void> execute({bool elevate = false}) async {
    final pf = preflight;
    if (pf == null || !armed) return;

    stage = ShredStage.running;
    progress = null;
    error = null;
    notifyListeners();

    try {
      final r = await engine.call('shred.start', {
        'paths': dropped,
        'passes': passes,
        'confirmToken': pf.confirmToken,
        'elevate': elevate,
      }) as Map;
      opId = r['opId'] as String?;
    } on EngineException catch (e) {
      error = e;
      stage = ShredStage.review;
      // The token is single-use; get a fresh one so a retry is possible.
      unawaited(recheck());
      notifyListeners();
    }
  }

  void cancel() {
    final id = opId;
    if (id != null) engine.cancel(id);
  }

  void clear() {
    stage = ShredStage.idle;
    dropped = const [];
    preflight = null;
    progress = null;
    result = null;
    error = null;
    armed = false;
    notifyListeners();
  }

  void _onNotification(EngineNotification n) {
    switch (n.method) {
      case 'shred.progress':
        progress = ShredProgress.fromJson(n.map);
        notifyListeners();

      case 'shred.completed':
      case 'shred.failed':
        result = ShredResult.fromJson(n.map);
        stage = ShredStage.done;
        notifyListeners();
    }
  }

  @override
  void dispose() {
    _sub.cancel();
    super.dispose();
  }
}
