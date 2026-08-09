import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';

import 'protocol.dart';

/// Owns the engine process and the channel to it.
///
/// Section 2.1: this class does no privileged work, makes no Windows API call,
/// and enumerates no filesystem. It starts a process, writes frames, reads
/// frames. Everything the app knows about the machine arrives through here as
/// JSON.
///
/// T7 is largely this file's job:
///   * the engine dying is detected three ways (stdout EOF, exit code, write
///     failure) and always surfaces as one thing the UI can render;
///   * the engine cannot outlive the UI, because it exits on stdin EOF and also
///     watches our PID;
///   * a declined UAC prompt arrives as an ordinary typed error, not a hang.
class EngineClient {
  EngineClient({this.executablePath});

  /// Defaults to the engine bundled next to the app executable.
  final String? executablePath;

  Process? _process;
  StreamSubscription<List<int>>? _stdoutSub;
  Uint8List _pending = Uint8List(0);

  int _nextId = 0;
  final _calls = <int, Completer<Object?>>{};

  final _notifications = StreamController<EngineNotification>.broadcast();
  final _lifecycle = StreamController<EngineLifecycle>.broadcast();

  Stream<EngineNotification> get notifications => _notifications.stream;
  Stream<EngineLifecycle> get lifecycle => _lifecycle.stream;

  Handshake? handshake;
  bool get isRunning => _process != null;

  // -------------------------------------------------------------------------
  // Lifecycle
  // -------------------------------------------------------------------------

  String _resolveEnginePath() {
    if (executablePath != null) return executablePath!;
    final dir = File(Platform.resolvedExecutable).parent.path;
    // Bundled by the Windows build under runner/Release/engine/.
    final candidates = [
      '$dir\\engine\\m2m-engine.exe',
      '$dir\\m2m-engine.exe',
      // Convenience for `flutter run` from a dev checkout.
      '${Directory.current.path}\\..\\engine\\bin\\Release\\net8.0-windows\\win-x64\\publish\\m2m-engine.exe',
    ];
    return candidates.firstWhere((p) => File(p).existsSync(), orElse: () => candidates.first);
  }

  Future<Handshake> start() async {
    final path = _resolveEnginePath();

    if (!File(path).existsSync()) {
      throw EngineException(
        ErrorKind.notFound,
        'The engine could not be found next to the application.',
        remedy: 'Reinstall the app, or build the engine and copy m2m-engine.exe into the engine folder '
            'beside the executable. Expected at:\n$path',
      );
    }

    try {
      _process = await Process.start(path, const [], runInShell: false);
    } on ProcessException catch (e) {
      throw EngineException(ErrorKind.internal, 'The engine failed to start.',
          remedy: 'Check that the file is not blocked by SmartScreen or an endpoint agent.\n${e.message}');
    }

    _stdoutSub = _process!.stdout.listen(_onData, onDone: _onStdoutClosed, onError: (_) => _onStdoutClosed());

    // Engine stderr is diagnostic only; it must never reach the user as UI.
    _process!.stderr.transform(utf8.decoder).listen((line) {
      // ignore: avoid_print
      print('[engine] $line');
    });

    unawaited(_process!.exitCode.then(_onExit));

    final result = await call('session.handshake', null).timeout(
      const Duration(seconds: 5),
      onTimeout: () => throw EngineException(
        ErrorKind.internal,
        'The engine started but did not answer.',
        remedy: 'Close the app and open it again. If it keeps happening, the engine binary may be mismatched.',
        retryable: true,
      ),
    );

    handshake = Handshake.fromJson((result as Map).cast());

    if (!handshake!.compatible) {
      throw EngineException(
        ErrorKind.unsupported,
        'The engine speaks protocol ${handshake!.major}.${handshake!.minor}; this app expects $protocolMajor.x.',
        remedy: 'Update the application and the engine together.',
      );
    }

    return handshake!;
  }

  /// Called on window close. The engine also exits on stdin EOF, so this is
  /// belt-and-braces rather than the only mechanism.
  Future<void> dispose() async {
    await _stdoutSub?.cancel();
    _stdoutSub = null;

    final p = _process;
    _process = null;
    if (p == null) return;

    try {
      await p.stdin.close();
    } catch (_) {/* already gone */}

    // Give it a moment to unwind cleanly, then insist.
    final exited = await p.exitCode.timeout(const Duration(seconds: 2), onTimeout: () => -1);
    if (exited == -1) p.kill(ProcessSignal.sigkill);

    await _notifications.close();
    await _lifecycle.close();
  }

  void _onStdoutClosed() => _fail(EngineException(
        ErrorKind.engineLost,
        'The background engine stopped unexpectedly.',
        remedy: 'Nothing further was changed. Restart the engine to continue.',
        retryable: true,
      ));

  void _onExit(int code) {
    if (_process == null) return; // ordinary shutdown
    _fail(EngineException(
      ErrorKind.engineLost,
      'The background engine exited (code $code).',
      remedy: 'Nothing further was changed. Restart the engine to continue.',
      retryable: true,
    ));
  }

  void _fail(EngineException error) {
    if (_process == null && _calls.isEmpty) return;
    _process = null;

    // Every in-flight request fails now. Leaving them pending is how a UI hangs
    // instead of recovering.
    for (final completer in _calls.values) {
      if (!completer.isCompleted) completer.completeError(error);
    }
    _calls.clear();

    if (!_lifecycle.isClosed) _lifecycle.add(EngineLifecycle.lost(error));
  }

  /// T7 recovery: bring the engine back without restarting the app. Any scan
  /// held by the previous engine is gone, which the UI states plainly rather
  /// than pretending the session survived.
  Future<Handshake> restart() async {
    _process?.kill();
    _process = null;
    _calls.clear();
    _pending = Uint8List(0);
    final hs = await start();
    if (!_lifecycle.isClosed) _lifecycle.add(EngineLifecycle.restarted(hs));
    return hs;
  }

  // -------------------------------------------------------------------------
  // Framing
  // -------------------------------------------------------------------------

  static final _headerTerminator = utf8.encode('\r\n\r\n');

  void _onData(List<int> chunk) {
    // Accumulate; frames may span chunk boundaries. Copying per chunk is fine at
    // notification volumes -- progress ticks are small and 4 Hz.
    final combined = Uint8List(_pending.length + chunk.length)
      ..setRange(0, _pending.length, _pending)
      ..setRange(_pending.length, _pending.length + chunk.length, chunk);
    _pending = combined;

    while (true) {
      final headerEnd = _indexOf(_pending, _headerTerminator);
      if (headerEnd < 0) return;

      final header = ascii.decode(_pending.sublist(0, headerEnd));
      final match = RegExp(r'Content-Length:\s*(\d+)', caseSensitive: false).firstMatch(header);
      if (match == null) {
        // Unrecoverable stream desync. Better to drop the engine than to
        // misinterpret bytes as a system-modifying instruction.
        _fail(EngineException(ErrorKind.internal, 'The engine sent a malformed frame.',
            remedy: 'Restart the engine.', retryable: true));
        return;
      }

      final length = int.parse(match.group(1)!);
      final bodyStart = headerEnd + _headerTerminator.length;
      if (_pending.length < bodyStart + length) return; // wait for the rest

      final body = _pending.sublist(bodyStart, bodyStart + length);
      _pending = Uint8List.sublistView(_pending, bodyStart + length);

      try {
        _dispatch(jsonDecode(utf8.decode(body)) as Map<String, dynamic>);
      } catch (_) {
        // A single unparseable message is not worth tearing down the channel.
      }
    }
  }

  static int _indexOf(Uint8List haystack, List<int> needle) {
    outer:
    for (var i = 0; i + needle.length <= haystack.length; i++) {
      for (var j = 0; j < needle.length; j++) {
        if (haystack[i + j] != needle[j]) continue outer;
      }
      return i;
    }
    return -1;
  }

  void _dispatch(Map<String, dynamic> message) {
    final id = message['id'];

    if (id is int) {
      final completer = _calls.remove(id);
      if (completer == null || completer.isCompleted) return;

      final error = message['error'];
      if (error is Map) {
        final data = (error['data'] as Map?) ?? const {};
        completer.completeError(EngineException(
          data['kind'] as String? ?? ErrorKind.internal,
          error['message'] as String? ?? 'The engine reported an error.',
          remedy: data['remedy'] as String?,
          retryable: data['retryable'] as bool? ?? false,
          win32: (data['win32'] as num?)?.toInt(),
        ));
      } else {
        completer.complete(message['result']);
      }
      return;
    }

    final method = message['method'];
    if (method is String && !_notifications.isClosed) {
      _notifications.add(EngineNotification(method, message['params']));
    }
  }

  // -------------------------------------------------------------------------
  // Calls
  // -------------------------------------------------------------------------

  Future<Object?> call(String method, Object? params) {
    final process = _process;
    if (process == null) {
      return Future.error(EngineException(
        ErrorKind.engineLost,
        'The engine is not running.',
        remedy: 'Restart the engine to continue.',
        retryable: true,
      ));
    }

    final id = ++_nextId;
    final completer = Completer<Object?>();
    _calls[id] = completer;

    try {
      _write({'jsonrpc': '2.0', 'id': id, 'method': method, 'params': params});
    } catch (e) {
      _calls.remove(id);
      return Future.error(EngineException(ErrorKind.engineLost, 'The engine channel is closed.',
          remedy: 'Restart the engine to continue.', retryable: true));
    }

    return completer.future;
  }

  void notify(String method, Object? params) {
    if (_process == null) return;
    try {
      _write({'jsonrpc': '2.0', 'method': method, 'params': params});
    } catch (_) {/* peer gone; _fail will have fired */}
  }

  /// Cancellation is a notification, not a request: it must not queue behind the
  /// operation it is trying to stop.
  void cancel(String opId) => notify(r'$/cancel', {'opId': opId});

  void _write(Map<String, Object?> message) {
    final body = utf8.encode(jsonEncode(message));
    final sink = _process!.stdin;
    sink.add(ascii.encode('Content-Length: ${body.length}\r\n\r\n'));
    sink.add(body);
  }
}

class EngineNotification {
  EngineNotification(this.method, this.params);
  final String method;
  final Object? params;

  Map<String, dynamic> get map => (params as Map?)?.cast<String, dynamic>() ?? const {};
}

class EngineLifecycle {
  EngineLifecycle._(this.lost, this.error, this.handshake);
  factory EngineLifecycle.lost(EngineException e) => EngineLifecycle._(true, e, null);
  factory EngineLifecycle.restarted(Handshake h) => EngineLifecycle._(false, null, h);

  final bool lost;
  final EngineException? error;
  final Handshake? handshake;
}
