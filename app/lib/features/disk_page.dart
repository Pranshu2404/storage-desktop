import 'package:flutter/widgets.dart';

import '../design/icons.dart';
import '../design/tokens.dart';
import '../design/widgets.dart';
import '../ipc/protocol.dart';
import '../state/controllers.dart';
import 'treemap.dart';

class DiskPage extends StatelessWidget {
  const DiskPage({super.key, required this.session, required this.scan});

  final SessionController session;
  final ScanController scan;

  @override
  Widget build(BuildContext context) {
    return AnimatedBuilder(
      animation: Listenable.merge([session, scan]),
      builder: (context, _) {
        return Column(
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            _Header(session: session, scan: scan),
            const Rule(),
            Expanded(child: _Body(session: session, scan: scan)),
            if (scan.scanId != null) ...[
              const Rule(),
              _Readout(scan: scan),
            ],
          ],
        );
      },
    );
  }
}

// ---------------------------------------------------------------------------

class _Header extends StatelessWidget {
  const _Header({required this.session, required this.scan});
  final SessionController session;
  final ScanController scan;

  @override
  Widget build(BuildContext context) {
    final volume = session.selected;

    return Padding(
      padding: const EdgeInsets.fromLTRB(S.x3, S.xxl, S.x3, S.xl),
      child: Row(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Expanded(
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                const Eyebrow('Storage survey'),
                const SizedBox(height: S.lg),
                if (scan.path.isNotEmpty)
                  _Breadcrumb(scan: scan)
                else
                  Text(volume == null ? 'No volume' : '${volume.label} (${volume.path})',
                      style: T.title),
              ],
            ),
          ),
          const SizedBox(width: S.xl),
          if (scan.isRunning)
            AppButton('Stop scan', glyph: Glyph.stop, tone: ButtonTone.ghost, onPressed: scan.cancel)
          else ...[
            if (scan.scanId != null)
              AppButton('New scan', glyph: Glyph.refresh, tone: ButtonTone.ghost, onPressed: scan.reset),
            const SizedBox(width: S.md),
            if (volume != null)
              AppButton(
                'Scan ${volume.path.replaceAll(r'\', '')}',
                glyph: Glyph.disk,
                tone: ButtonTone.primary,
                onPressed: () => scan.start(volume),
              ),
          ],
        ],
      ),
    );
  }
}

class _Breadcrumb extends StatelessWidget {
  const _Breadcrumb({required this.scan});
  final ScanController scan;

  @override
  Widget build(BuildContext context) {
    // Deep paths collapse in the middle: the root and the last three levels are
    // what people navigate by.
    final segments = scan.path;
    final show = <int>[];
    if (segments.length <= 5) {
      show.addAll(List.generate(segments.length, (i) => i));
    } else {
      show.addAll([0, -1, segments.length - 3, segments.length - 2, segments.length - 1]);
    }

    return SizedBox(
      height: 26,
      child: ListView.builder(
        scrollDirection: Axis.horizontal,
        itemCount: show.length,
        itemBuilder: (context, i) {
          final index = show[i];
          if (index == -1) {
            return const Padding(
              padding: EdgeInsets.symmetric(horizontal: S.sm),
              child: Center(child: Text('…', style: T.title)),
            );
          }
          final node = segments[index];
          final last = index == segments.length - 1;
          return Row(
            children: [
              if (i > 0)
                const Padding(
                  padding: EdgeInsets.symmetric(horizontal: S.xs),
                  child: AppIcon(Glyph.chevronRight, size: 13, color: C.textFaint),
                ),
              HoverBuilder(
                onTap: last ? null : () => scan.drillTo(index),
                builder: (context, hovered) => Text(
                  node.name.isEmpty ? '\\' : node.name,
                  style: (last ? T.title : T.title.copyWith(color: hovered ? C.textHigh : C.textLow)),
                ),
              ),
            ],
          );
        },
      ),
    );
  }
}

// ---------------------------------------------------------------------------

class _Body extends StatelessWidget {
  const _Body({required this.session, required this.scan});
  final SessionController session;
  final ScanController scan;

  @override
  Widget build(BuildContext context) {
    // ---- Error -----------------------------------------------------------
    if (scan.phase == ScanPhase.failed && scan.error != null) {
      return StateBlock(
        kind: StateKind.error,
        headline: 'The scan stopped',
        body: scan.error!.message,
        remedy: scan.error!.remedy ?? 'Try the scan again. If it keeps failing, try a different volume.',
        action: AppButton('Try again',
            tone: ButtonTone.primary,
            onPressed: session.selected == null ? null : () => scan.start(session.selected!)),
        secondaryAction: AppButton('Clear', tone: ButtonTone.ghost, onPressed: scan.reset),
      );
    }

    // ---- Empty -----------------------------------------------------------
    if (scan.phase == ScanPhase.idle) {
      return _VolumePicker(session: session, scan: scan);
    }

    // ---- Loading, before the first tile ----------------------------------
    if (scan.level == null && scan.levelLoading || scan.scanId == null) {
      return const StateBlock(
        kind: StateKind.loading,
        headline: 'Opening the volume',
        body: 'Reading the root directory. The map appears as soon as there is something to draw.',
      );
    }

    final level = scan.level;
    final nodes = level?.items ?? const <Node>[];

    // ---- Partial: scan finished but this folder is genuinely empty --------
    if (nodes.isEmpty) {
      final stillRunning = scan.isRunning;
      return StateBlock(
        kind: stillRunning ? StateKind.loading : StateKind.empty,
        headline: stillRunning ? 'Nothing here yet' : 'This folder is empty',
        body: stillRunning
            ? 'The scan has not reached this folder. It will fill in as the survey works through the tree.'
            : 'Nothing in this folder occupies space on disk.',
        action: scan.path.length > 1
            ? AppButton('Go up a level', glyph: Glyph.arrowUp, onPressed: scan.drillUp)
            : null,
      );
    }

    return Column(
      children: [
        if (scan.isRunning) _ScanBanner(scan: scan),
        // ---- Cancelled: keep the partial map, say what it is ---------------
        if (scan.phase == ScanPhase.cancelled) _CancelledBanner(scan: scan, session: session),
        if (!scan.isRunning && (scan.completed?.denied ?? 0) > 0) _DeniedBanner(scan: scan),
        Expanded(
          child: Padding(
            padding: const EdgeInsets.fromLTRB(S.x3, S.md, S.x3, S.md),
            child: ClipRRect(
              borderRadius: R.card,
              child: Treemap(
                nodes: nodes,
                hovered: scan.hovered,
                live: scan.isRunning,
                onHover: scan.setHovered,
                onDrill: scan.drillInto,
              ),
            ),
          ),
        ),
      ],
    );
  }
}

class _VolumePicker extends StatelessWidget {
  const _VolumePicker({required this.session, required this.scan});
  final SessionController session;
  final ScanController scan;

  @override
  Widget build(BuildContext context) {
    if (session.volumes.isEmpty) {
      return StateBlock(
        kind: StateKind.empty,
        headline: 'No volumes are available',
        body: 'Nothing on this machine reported as a ready fixed or removable drive.',
        action: AppButton('Look again', tone: ButtonTone.primary, onPressed: session.loadVolumes),
      );
    }

    return Center(
      child: ConstrainedBox(
        constraints: const BoxConstraints(maxWidth: 560),
        child: SingleChildScrollView(
          padding: const EdgeInsets.all(S.x3),
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.stretch,
            children: [
              Text('Choose a volume to survey', style: T.title),
              const SizedBox(height: S.md),
              Text(
                'The survey runs without administrator rights. It reads directory entries only, '
                'and it can be stopped at any point.',
                style: T.body,
              ),
              const SizedBox(height: S.x3),
              for (final volume in session.volumes) ...[
                _VolumeRow(
                  volume: volume,
                  selected: volume.path == session.selected?.path,
                  onTap: () => session.selectVolume(volume),
                  onScan: () {
                    session.selectVolume(volume);
                    scan.start(volume);
                  },
                ),
                const SizedBox(height: S.md),
              ],
              const SizedBox(height: S.md),
              if (session.selected?.supportsFastScan ?? false) _FastScanNote(session: session, scan: scan),
            ],
          ),
        ),
      ),
    );
  }
}

class _VolumeRow extends StatelessWidget {
  const _VolumeRow({
    required this.volume,
    required this.selected,
    required this.onTap,
    required this.onScan,
  });

  final Volume volume;
  final bool selected;
  final VoidCallback onTap;
  final VoidCallback onScan;

  @override
  Widget build(BuildContext context) {
    return HoverBuilder(
      onTap: onTap,
      builder: (context, hovered) => AnimatedContainer(
        duration: M.of(context, M.micro),
        padding: const EdgeInsets.all(S.xl),
        decoration: BoxDecoration(
          color: hovered ? C.surfaceHigh : C.surface,
          borderRadius: R.card,
          border: Border.all(color: selected ? C.accentLine : C.lineSoft),
        ),
        child: Row(
          children: [
            AppIcon(Glyph.drive, size: 20, color: selected ? C.accent : C.textLow),
            const SizedBox(width: S.xl),
            Expanded(
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  Row(
                    children: [
                      Text(volume.label, style: T.heading),
                      const SizedBox(width: S.md),
                      Text(volume.path, style: T.monoSmall),
                      if (volume.isSystemVolume) ...[
                        const SizedBox(width: S.md),
                        const StatusChip('System', tone: ChipTone.neutral),
                      ],
                    ],
                  ),
                  const SizedBox(height: S.md),
                  MeterBar(
                    value: volume.usedFraction,
                    tone: volume.usedFraction > 0.9 ? C.caution : C.lineStrong,
                  ),
                  const SizedBox(height: S.sm),
                  Text(
                    '${formatBytes(volume.usedBytes)} of ${formatBytes(volume.totalBytes)} used'
                    '  ·  ${volume.fileSystem}'
                    '${volume.mediaType == 'unknown' ? '' : '  ·  ${volume.mediaType.toUpperCase()}'}',
                    style: T.monoSmall,
                  ),
                ],
              ),
            ),
            const SizedBox(width: S.xl),
            AppButton('Scan', compact: true, onPressed: onScan),
          ],
        ),
      ),
    );
  }
}

/// The elevation trade-off, surfaced as a user choice rather than buried.
class _FastScanNote extends StatelessWidget {
  const _FastScanNote({required this.session, required this.scan});
  final SessionController session;
  final ScanController scan;

  @override
  Widget build(BuildContext context) {
    final volume = session.selected!;
    return Panel(
      sunken: true,
      padding: const EdgeInsets.all(S.xl),
      child: Row(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          const AppIcon(Glyph.bolt, size: 17, color: C.accent),
          const SizedBox(width: S.lg),
          Expanded(
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Text('Fast scan is available for ${volume.path}', style: T.label.copyWith(color: C.textHigh)),
                const SizedBox(height: S.sm),
                Text(
                  'Reading the NTFS master file table directly is roughly thirty times faster, but it needs '
                  'administrator rights for that step alone. You will see one prompt, and the helper closes '
                  'as soon as the read finishes.',
                  style: T.body,
                ),
                const SizedBox(height: S.lg),
                AppButton(
                  'Fast scan with administrator',
                  compact: true,
                  glyph: Glyph.shield,
                  onPressed: () => scan.start(volume, scanMode: 'fast'),
                ),
              ],
            ),
          ),
        ],
      ),
    );
  }
}

// ---------------------------------------------------------------------------
// Banners
// ---------------------------------------------------------------------------

class _ScanBanner extends StatelessWidget {
  const _ScanBanner({required this.scan});
  final ScanController scan;

  @override
  Widget build(BuildContext context) {
    final p = scan.progress;
    return Container(
      padding: const EdgeInsets.fromLTRB(S.x3, S.lg, S.x3, S.lg),
      color: C.surface,
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          Row(
            children: [
              Text(scan.mode == 'fast' ? 'Reading the master file table' : 'Surveying',
                  style: T.label.copyWith(color: C.textHigh)),
              const SizedBox(width: S.lg),
              // No percentage: the total is unknown until the walk finishes, and
              // a made-up denominator is worse than none.
              Text(
                '${formatCount(p?.files ?? 0)} files  ·  ${formatCount(p?.dirs ?? 0)} folders  ·  '
                '${formatBytes(p?.bytes ?? 0)}',
                style: T.monoSmall,
              ),
              const Spacer(),
              Text(formatElapsed(p?.elapsedMs ?? 0), style: T.monoSmall),
            ],
          ),
          const SizedBox(height: S.md),
          const SweepBar(),
          if (p?.currentPath != null) ...[
            const SizedBox(height: S.md),
            Text(
              p!.currentPath!,
              style: T.monoSmall.copyWith(color: C.textFaint),
              maxLines: 1,
              overflow: TextOverflow.ellipsis,
            ),
          ],
        ],
      ),
    );
  }
}

class _CancelledBanner extends StatelessWidget {
  const _CancelledBanner({required this.scan, required this.session});
  final ScanController scan;
  final SessionController session;

  @override
  Widget build(BuildContext context) {
    final c = scan.completed;
    return Container(
      padding: const EdgeInsets.symmetric(horizontal: S.x3, vertical: S.lg),
      color: const Color(0x14E08A4A),
      child: Row(
        children: [
          const AppIcon(Glyph.info, size: 16, color: C.caution),
          const SizedBox(width: S.lg),
          Expanded(
            child: Text(
              'Scan stopped. What you see is everything counted before you stopped it — '
              '${formatCount(c?.totalFiles ?? 0)} files, ${formatBytes(c?.totalBytes ?? 0)}. '
              'Folders not yet reached are missing, not empty.',
              style: T.body.copyWith(color: C.textHigh),
            ),
          ),
          const SizedBox(width: S.xl),
          AppButton(
            'Scan again',
            compact: true,
            onPressed: session.selected == null ? null : () => scan.start(session.selected!),
          ),
        ],
      ),
    );
  }
}

class _DeniedBanner extends StatelessWidget {
  const _DeniedBanner({required this.scan});
  final ScanController scan;

  @override
  Widget build(BuildContext context) => Container(
        padding: const EdgeInsets.symmetric(horizontal: S.x3, vertical: S.md),
        color: C.surface,
        child: Row(
          children: [
            const AppIcon(Glyph.lock, size: 14, color: C.textLow),
            const SizedBox(width: S.lg),
            Expanded(
              child: Text(
                '${formatCount(scan.completed!.denied)} folders could not be read and are shown hatched. '
                'Their contents are not included in the totals.',
                style: T.label,
              ),
            ),
          ],
        ),
      );
}

// ---------------------------------------------------------------------------
// The readout strip: the signature element's other half.
// ---------------------------------------------------------------------------

class _Readout extends StatelessWidget {
  const _Readout({required this.scan});
  final ScanController scan;

  @override
  Widget build(BuildContext context) {
    final node = scan.hovered;
    final level = scan.level;
    final parentBytes = scan.path.isEmpty ? 0 : scan.path.last.allocBytes;

    final share = (node == null || parentBytes == 0) ? null : node.allocBytes / parentBytes;

    return Container(
      height: 46,
      color: C.surface,
      padding: const EdgeInsets.symmetric(horizontal: S.x3),
      child: Row(
        children: [
          Container(
            width: 9,
            height: 9,
            decoration: BoxDecoration(
              color: node == null ? C.lineStrong : C.strataFor(node.category),
              borderRadius: BorderRadius.circular(2),
            ),
          ),
          const SizedBox(width: S.lg),
          Expanded(
            child: Text(
              node?.name ?? (level?.path ?? ''),
              style: T.mono.copyWith(color: node == null ? C.textFaint : C.textHigh),
              maxLines: 1,
              overflow: TextOverflow.ellipsis,
            ),
          ),
          if (node != null) ...[
            const SizedBox(width: S.xl),
            if (node.isDirectory && node.fileCount > 0) ...[
              Text('${formatCount(node.fileCount)} files', style: T.monoSmall),
              const SizedBox(width: S.xl),
            ],
            if (share != null) ...[
              Text('${(share * 100).toStringAsFixed(share < 0.1 ? 2 : 1)}%',
                  style: T.monoSmall.copyWith(color: C.accent)),
              const SizedBox(width: S.xl),
            ],
            Text(formatBytes(node.allocBytes, precise: true), style: T.mono),
          ] else if (level != null)
            Text('${formatCount(level.totalChildren)} items', style: T.monoSmall),
        ],
      ),
    );
  }
}
