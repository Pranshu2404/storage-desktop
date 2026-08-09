import 'dart:io';
import 'package:flutter/material.dart' show MaterialApp, ThemeData, Brightness, NoSplash;
import 'package:flutter/widgets.dart';
import 'package:flutter/services.dart';
import 'package:flutter/scheduler.dart';

import 'design/icons.dart';
import 'design/tokens.dart';
import 'design/widgets.dart';
import 'ipc/engine_client.dart';
import 'ipc/protocol.dart';
import 'state/controllers.dart';
import 'features/disk_page.dart';
import 'features/packages_page.dart';
import 'features/shred_page.dart';

void main() {
  WidgetsFlutterBinding.ensureInitialized();
  runApp(const M2MApp());
}

class M2MApp extends StatefulWidget {
  const M2MApp({super.key});

  @override
  State<M2MApp> createState() => _M2MAppState();
}

class _M2MAppState extends State<M2MApp> with WidgetsBindingObserver {
  late final EngineClient _engine;
  late final SessionController _session;
  late final ScanController _scan;
  late final PackagesController _packages;
  late final ShredController _shred;

  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addObserver(this);

    _engine = EngineClient();
    _session = SessionController(_engine);
    _scan = ScanController(_engine);
    _packages = PackagesController(_engine);
    _shred = ShredController(_engine);

    // Boot after first frame so the shell paints immediately -- the <3s cold
    // start budget is spent on the engine spawn, not on a blank window.
    SchedulerBinding.instance.addPostFrameCallback((_) => _session.boot());
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    // The engine also exits on stdin EOF and via its parent watchdog; this is
    // the third belt on T7's "no orphaned engine".
    if (state == AppLifecycleState.detached) {
      _engine.dispose();
    }
  }

  @override
  void dispose() {
    WidgetsBinding.instance.removeObserver(this);
    _scan.dispose();
    _packages.dispose();
    _shred.dispose();
    _session.dispose();
    _engine.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    // MaterialApp is used only for its infrastructure -- Navigator, Overlay (which
    // EditableText and SelectableText require for selection handles), MediaQuery,
    // Directionality. None of its visual chrome is used: every widget in this app
    // is custom-drawn against the design tokens, and the theme below only sets the
    // canvas colour and the two font families so nothing falls back to Roboto.
    return MaterialApp(
      title: 'Storage Instrument',
      debugShowCheckedModeBanner: false,
      theme: ThemeData(
        brightness: Brightness.dark,
        scaffoldBackgroundColor: C.ground,
        canvasColor: C.ground,
        fontFamily: 'Inter',
        splashFactory: NoSplash.splashFactory,
        useMaterial3: true,
      ),
      home: _Root(
        session: _session,
        scan: _scan,
        packages: _packages,
        shred: _shred,
      ),
    );
  }
}

class _Root extends StatefulWidget {
  const _Root({required this.session, required this.scan, required this.packages, required this.shred});
  final SessionController session;
  final ScanController scan;
  final PackagesController packages;
  final ShredController shred;

  @override
  State<_Root> createState() => _RootState();
}

enum Destination { disk, packages, shred }

class _RootState extends State<_Root> {
  Destination _active = Destination.disk;

  @override
  Widget build(BuildContext context) {
    return DefaultTextStyle(
      style: T.body,
      child: Directionality(
        textDirection: TextDirection.ltr,
        child: Container(
          color: C.ground,
          child: MediaQuery(
            // Clamp text scaling to a band the layout is designed for. Windows
            // display scaling still enlarges the whole surface; this only stops a
            // user-set font scale from breaking dense rows.
            data: MediaQuery.of(context).copyWith(
              textScaler: MediaQuery.of(context).textScaler.clamp(minScaleFactor: 1.0, maxScaleFactor: 1.3),
            ),
            child: AnimatedBuilder(
              animation: widget.session,
              builder: (context, _) => _shell(context),
            ),
          ),
        ),
      ),
    );
  }

  Widget _shell(BuildContext context) {
    final session = widget.session;

    // ---- Boot / fatal connection states --------------------------------
    if (session.booting) {
      return const _BootScreen();
    }

    if (!session.connected && session.engineError != null) {
      return _FatalScreen(session: session);
    }

    return Stack(
      children: [
        Row(
          children: [
            _NavRail(
              active: _active,
              onSelect: (d) => setState(() => _active = d),
              engine: session.handshake,
            ),
            const VerticalLine(),
            Expanded(
              child: Container(
                color: C.ground,
                child: _page(),
              ),
            ),
          ],
        ),

        // ---- T7: the engine died mid-session. This overlays everything so an
        // in-flight operation cannot be interacted with as if it were still live,
        // and it recovers in place rather than forcing an app restart. ---------
        if (!session.connected && session.engineError != null)
          _EngineLostOverlay(session: session),
      ],
    );
  }

  Widget _page() {
    switch (_active) {
      case Destination.disk:
        return DiskPage(session: widget.session, scan: widget.scan);
      case Destination.packages:
        return PackagesPage(controller: widget.packages);
      case Destination.shred:
        return ShredPage(controller: widget.shred);
    }
  }
}

// ---------------------------------------------------------------------------
// Navigation
// ---------------------------------------------------------------------------

class _NavRail extends StatelessWidget {
  const _NavRail({required this.active, required this.onSelect, required this.engine});
  final Destination active;
  final ValueChanged<Destination> onSelect;
  final Handshake? engine;

  @override
  Widget build(BuildContext context) {
    return Container(
      width: 216,
      color: C.surface,
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          const SizedBox(height: S.x3),
          Padding(
            padding: const EdgeInsets.symmetric(horizontal: S.xl),
            child: Row(
              children: [
                _Mark(),
                const SizedBox(width: S.lg),
                Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Text('Instrument', style: T.heading),
                    Text('storage · packages · erase', style: T.micro),
                  ],
                ),
              ],
            ),
          ),
          const SizedBox(height: S.x4),
          _NavItem(
            glyph: Glyph.disk,
            label: 'Storage',
            hint: 'Survey a volume',
            selected: active == Destination.disk,
            onTap: () => onSelect(Destination.disk),
          ),
          _NavItem(
            glyph: Glyph.packages,
            label: 'Packages',
            hint: 'Installed apps',
            selected: active == Destination.packages,
            onTap: () => onSelect(Destination.packages),
          ),
          _NavItem(
            glyph: Glyph.shred,
            label: 'Secure erase',
            hint: 'Overwrite & delete',
            selected: active == Destination.shred,
            onTap: () => onSelect(Destination.shred),
          ),
          const Spacer(),
          if (engine != null) _EngineFooter(engine: engine!),
          const SizedBox(height: S.lg),
        ],
      ),
    );
  }
}

class _Mark extends StatelessWidget {
  @override
  Widget build(BuildContext context) => Container(
        width: 34,
        height: 34,
        decoration: BoxDecoration(
          color: C.surfaceHigh,
          borderRadius: R.control,
          border: Border.all(color: C.accentLine),
        ),
        child: const Center(child: AppIcon(Glyph.layers, size: 18, color: C.accent)),
      );
}

class _NavItem extends StatelessWidget {
  const _NavItem({
    required this.glyph,
    required this.label,
    required this.hint,
    required this.selected,
    required this.onTap,
  });

  final Glyph glyph;
  final String label, hint;
  final bool selected;
  final VoidCallback onTap;

  @override
  Widget build(BuildContext context) {
    return HoverBuilder(
      onTap: onTap,
      builder: (context, hovered) => AnimatedContainer(
        duration: M.of(context, M.micro),
        margin: const EdgeInsets.symmetric(horizontal: S.lg, vertical: 2),
        padding: const EdgeInsets.symmetric(horizontal: S.lg, vertical: S.lg),
        decoration: BoxDecoration(
          color: selected ? C.surfaceHigh : (hovered ? C.surfaceHigh.withValues(alpha: 0.5) : null),
          borderRadius: R.control,
          border: Border.all(color: selected ? C.line : const Color(0x00000000)),
        ),
        child: Row(
          children: [
            // Selection is carried by the brass edge, the one accent use on this
            // surface.
            AnimatedContainer(
              duration: M.of(context, M.micro),
              width: 2.5,
              height: 26,
              margin: const EdgeInsets.only(right: S.lg),
              decoration: BoxDecoration(
                color: selected ? C.accent : const Color(0x00000000),
                borderRadius: BorderRadius.circular(2),
              ),
            ),
            AppIcon(glyph, size: 18, color: selected ? C.textHigh : C.textLow),
            const SizedBox(width: S.lg),
            Expanded(
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  Text(label, style: T.body.copyWith(color: selected ? C.textHigh : C.textMid, fontWeight: FontWeight.w500)),
                  Text(hint, style: T.micro),
                ],
              ),
            ),
          ],
        ),
      ),
    );
  }
}

class _EngineFooter extends StatelessWidget {
  const _EngineFooter({required this.engine});
  final Handshake engine;

  @override
  Widget build(BuildContext context) {
    // If the broker is ever elevated, Section 2.3 was violated at launch. Say so
    // rather than hiding it.
    final brokerElevated = engine.has('warning.brokerElevated');
    return Padding(
      padding: const EdgeInsets.symmetric(horizontal: S.xl),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          const Rule(),
          const SizedBox(height: S.lg),
          Row(
            children: [
              Container(
                width: 7,
                height: 7,
                decoration: BoxDecoration(
                  color: brokerElevated ? C.danger : C.positive,
                  borderRadius: BorderRadius.circular(4),
                ),
              ),
              const SizedBox(width: S.md),
              Text(
                brokerElevated ? 'Engine elevated (unexpected)' : 'Engine connected',
                style: T.micro.copyWith(color: brokerElevated ? C.danger : C.textLow),
              ),
            ],
          ),
          const SizedBox(height: S.xs),
          Text('v${engine.version} · pid ${engine.pid} · not elevated', style: T.micro.copyWith(color: C.textFaint)),
        ],
      ),
    );
  }
}

// ---------------------------------------------------------------------------
// Boot / fatal / T7 recovery
// ---------------------------------------------------------------------------

class _BootScreen extends StatelessWidget {
  const _BootScreen();

  @override
  Widget build(BuildContext context) => Container(
        color: C.ground,
        child: Center(
          child: Column(
            mainAxisSize: MainAxisSize.min,
            children: [
              Container(
                width: 48,
                height: 48,
                decoration: BoxDecoration(
                  color: C.surfaceHigh,
                  borderRadius: R.card,
                  border: Border.all(color: C.accentLine),
                ),
                child: const Center(child: AppIcon(Glyph.layers, size: 24, color: C.accent)),
              ),
              const SizedBox(height: S.xl),
              Text('Starting the engine', style: T.heading),
              const SizedBox(height: S.md),
              Text('Spawning the background process and connecting.', style: T.body),
              const SizedBox(height: S.xl),
              const SizedBox(width: 180, child: SweepBar()),
            ],
          ),
        ),
      );
}

class _FatalScreen extends StatelessWidget {
  const _FatalScreen({required this.session});
  final SessionController session;

  @override
  Widget build(BuildContext context) {
    final e = session.engineError!;
    return Container(
      color: C.ground,
      child: StateBlock(
        kind: StateKind.error,
        headline: 'The engine could not start',
        body: e.message,
        remedy: e.remedy ?? 'Reinstall the application so the engine is placed next to it.',
        detail: e.win32 != null ? 'Win32 error ${e.win32}' : null,
        action: AppButton('Retry', tone: ButtonTone.primary, onPressed: session.reconnect),
        secondaryAction: AppButton('Quit', tone: ButtonTone.ghost, onPressed: () => exit(0)),
      ),
    );
  }
}

/// T7 in its most visible form. The engine died while the app kept running. This
/// tells the user honestly, does not pretend the previous scan survived, and
/// restarts the engine in place.
class _EngineLostOverlay extends StatelessWidget {
  const _EngineLostOverlay({required this.session});
  final SessionController session;

  @override
  Widget build(BuildContext context) {
    final e = session.engineError!;
    return Container(
      color: const Color(0xCC05090B),
      child: Center(
        child: ConstrainedBox(
          constraints: const BoxConstraints(maxWidth: 460),
          child: Container(
            margin: const EdgeInsets.all(S.x3),
            decoration: BoxDecoration(
              color: C.surface,
              borderRadius: R.sheet,
              border: Border.all(color: C.line),
              boxShadow: const [BoxShadow(color: Color(0x66000000), blurRadius: 40, offset: Offset(0, 16))],
            ),
            child: StateBlock(
              kind: StateKind.error,
              headline: 'The background engine stopped',
              body: e.message,
              remedy: 'Restart the engine to keep working. Any scan in progress is gone and will need to be run again — '
                  'nothing on your machine was changed.',
              action: AppButton('Restart engine', tone: ButtonTone.primary, onPressed: session.reconnect),
              secondaryAction: AppButton('Quit', tone: ButtonTone.ghost, onPressed: () => exit(0)),
              compact: true,
            ),
          ),
        ),
      ),
    );
  }
}

class VerticalLine extends StatelessWidget {
  const VerticalLine({super.key});
  @override
  Widget build(BuildContext context) => Container(width: 1, color: C.lineSoft);
}
