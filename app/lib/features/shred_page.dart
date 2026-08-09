import 'package:desktop_drop/desktop_drop.dart';
import 'package:flutter/widgets.dart';
import 'package:flutter/services.dart';

import '../design/icons.dart';
import '../design/tokens.dart';
import '../design/widgets.dart';
import '../ipc/protocol.dart';
import '../state/controllers.dart';

class ShredPage extends StatelessWidget {
  const ShredPage({super.key, required this.controller});
  final ShredController controller;

  @override
  Widget build(BuildContext context) {
    return AnimatedBuilder(
      animation: controller,
      builder: (context, _) {
        return Column(
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            const Padding(
              padding: EdgeInsets.fromLTRB(S.x3, S.xxl, S.x3, S.xl),
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  Eyebrow('Secure erase'),
                  SizedBox(height: S.lg),
                  Text('Overwrite and delete', style: T.title),
                ],
              ),
            ),
            const Rule(),
            Expanded(child: _Body(controller: controller)),
          ],
        );
      },
    );
  }
}

class _Body extends StatelessWidget {
  const _Body({required this.controller});
  final ShredController controller;

  @override
  Widget build(BuildContext context) {
    return switch (controller.stage) {
      ShredStage.idle => _DropZone(controller: controller),
      ShredStage.checking => const StateBlock(
          kind: StateKind.loading,
          headline: 'Inspecting the files',
          body: 'Checking sizes, encryption, alternate data streams, and whether anything is open elsewhere.',
        ),
      ShredStage.review || ShredStage.confirming => _Review(controller: controller),
      ShredStage.running => _Running(controller: controller),
      ShredStage.done => _Result(controller: controller),
    };
  }
}

// ---------------------------------------------------------------------------
// Drop zone (T6 invocation)
// ---------------------------------------------------------------------------

class _DropZone extends StatefulWidget {
  const _DropZone({required this.controller});
  final ShredController controller;

  @override
  State<_DropZone> createState() => _DropZoneState();
}

class _DropZoneState extends State<_DropZone> {
  bool _hovering = false;

  @override
  Widget build(BuildContext context) {
    return Padding(
      padding: const EdgeInsets.all(S.x3),
      child: DropTarget(
        // The plugin yields strings only. Nothing is read here; every path goes
        // straight to the engine, which validates it independently.
        onDragEntered: (_) => setState(() => _hovering = true),
        onDragExited: (_) => setState(() => _hovering = false),
        onDragDone: (detail) {
          setState(() => _hovering = false);
          final paths = detail.files.map((f) => f.path).where((p) => p.isNotEmpty).toList();
          if (paths.isNotEmpty) widget.controller.accept(paths);
        },
        child: AnimatedContainer(
          duration: M.of(context, M.micro),
          decoration: BoxDecoration(
            color: _hovering ? C.accentSoft : C.surfaceSunken,
            borderRadius: R.card,
            border: Border.all(
              color: _hovering ? C.accent : C.line,
              width: _hovering ? 2 : 1,
            ),
          ),
          child: Center(
            child: Column(
              mainAxisSize: MainAxisSize.min,
              children: [
                AnimatedScale(
                  duration: M.of(context, M.micro),
                  scale: _hovering ? 1.06 : 1,
                  child: Container(
                    width: 64,
                    height: 64,
                    decoration: BoxDecoration(
                      color: (_hovering ? C.accent : C.textFaint).withValues(alpha: 0.10),
                      borderRadius: R.card,
                      border: Border.all(color: (_hovering ? C.accent : C.textFaint).withValues(alpha: 0.3)),
                    ),
                    child: Center(child: AppIcon(Glyph.shred, size: 30, color: _hovering ? C.accent : C.textLow)),
                  ),
                ),
                const SizedBox(height: S.xl),
                Text(_hovering ? 'Release to inspect' : 'Drag files here to erase them', style: T.title),
                const SizedBox(height: S.md),
                ConstrainedBox(
                  constraints: const BoxConstraints(maxWidth: 380),
                  child: Text(
                    'Files are overwritten several times, then deleted, so consumer recovery tools cannot bring '
                    'them back. Nothing happens until you review and confirm.',
                    style: T.body,
                    textAlign: TextAlign.center,
                  ),
                ),
                const SizedBox(height: S.xl),
                _PasteButton(controller: widget.controller),
              ],
            ),
          ),
        ),
      ),
    );
  }
}

/// Plugin-free fallback so the feature is reachable without desktop_drop: paste
/// newline-separated paths from the clipboard. The engine still validates each.
class _PasteButton extends StatelessWidget {
  const _PasteButton({required this.controller});
  final ShredController controller;

  @override
  Widget build(BuildContext context) => AppButton(
        'Paste file paths instead',
        tone: ButtonTone.ghost,
        compact: true,
        onPressed: () async {
          final data = await Clipboard.getData(Clipboard.kTextPlain);
          final text = data?.text ?? '';
          final paths = text
              .split(RegExp(r'[\r\n]+'))
              .map((s) => s.trim().replaceAll('"', ''))
              .where((s) => s.isNotEmpty)
              .toList();
          if (paths.isNotEmpty) controller.accept(paths);
        },
      );
}

// ---------------------------------------------------------------------------
// Review (the confirmation, with named lock holders)
// ---------------------------------------------------------------------------

class _Review extends StatelessWidget {
  const _Review({required this.controller});
  final ShredController controller;

  @override
  Widget build(BuildContext context) {
    final pf = controller.preflight!;
    final erasable = pf.items.where((i) => i.exists).toList();
    final canProceed = controller.armed && erasable.isNotEmpty;

    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        Expanded(
          child: CustomScrollView(
            slivers: [
              SliverToBoxAdapter(child: _ReviewSummary(pf: pf)),
              if (pf.advisories.isNotEmpty)
                SliverToBoxAdapter(child: _Advisories(advisories: pf.advisories)),
              SliverPadding(
                padding: const EdgeInsets.fromLTRB(S.x3, 0, S.x3, S.md),
                sliver: SliverList.separated(
                  itemCount: pf.items.length,
                  separatorBuilder: (_, __) => const SizedBox(height: S.md),
                  itemBuilder: (context, i) => _TargetRow(target: pf.items[i]),
                ),
              ),
            ],
          ),
        ),
        const Rule(),
        _ReviewFooter(controller: controller, canProceed: canProceed, hasLocked: pf.anyLocked),
      ],
    );
  }
}

class _ReviewSummary extends StatelessWidget {
  const _ReviewSummary({required this.pf});
  final ShredPreflight pf;

  @override
  Widget build(BuildContext context) => Padding(
        padding: const EdgeInsets.fromLTRB(S.x3, S.xl, S.x3, S.lg),
        child: Row(
          children: [
            _Stat(label: 'Items', value: formatCount(pf.items.length)),
            const SizedBox(width: S.x4),
            _Stat(label: 'Files', value: formatCount(pf.totalFiles)),
            const SizedBox(width: S.x4),
            _Stat(label: 'Total size', value: formatBytes(pf.totalBytes)),
            const Spacer(),
            if (pf.anyLocked) const StatusChip('Some files in use', tone: ChipTone.caution, glyph: Glyph.lock),
          ],
        ),
      );
}

class _Stat extends StatelessWidget {
  const _Stat({required this.label, required this.value});
  final String label, value;

  @override
  Widget build(BuildContext context) => Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Text(label.toUpperCase(), style: T.micro),
          const SizedBox(height: 2),
          Text(value, style: T.monoLarge.copyWith(fontSize: 18)),
        ],
      );
}

class _Advisories extends StatelessWidget {
  const _Advisories({required this.advisories});
  final List<Blocker> advisories;

  @override
  Widget build(BuildContext context) => Padding(
        padding: const EdgeInsets.fromLTRB(S.x3, 0, S.x3, S.lg),
        child: Column(
          children: [
            for (final a in advisories)
              Container(
                margin: const EdgeInsets.only(bottom: S.md),
                padding: const EdgeInsets.all(S.lg),
                decoration: BoxDecoration(
                  color: C.surfaceSunken,
                  borderRadius: R.control,
                  border: Border(left: BorderSide(color: C.caution.withValues(alpha: 0.6), width: 2)),
                ),
                child: Row(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    const AppIcon(Glyph.info, size: 15, color: C.caution),
                    const SizedBox(width: S.lg),
                    Expanded(
                      child: Column(
                        crossAxisAlignment: CrossAxisAlignment.start,
                        children: [
                          Text(a.message, style: T.bodyHigh.copyWith(fontWeight: FontWeight.w500)),
                          const SizedBox(height: 2),
                          Text(a.remedy, style: T.body),
                        ],
                      ),
                    ),
                  ],
                ),
              ),
          ],
        ),
      );
}

class _TargetRow extends StatelessWidget {
  const _TargetRow({required this.target});
  final ShredTarget target;

  @override
  Widget build(BuildContext context) {
    final missing = !target.exists;
    return Container(
      padding: const EdgeInsets.all(S.lg),
      decoration: BoxDecoration(
        color: C.surface,
        borderRadius: R.control,
        border: Border.all(color: target.locked ? C.caution.withValues(alpha: 0.4) : C.lineSoft),
      ),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Row(
            children: [
              AppIcon(target.isDirectory ? Glyph.folder : Glyph.shred,
                  size: 16, color: missing ? C.textFaint : C.textMid),
              const SizedBox(width: S.lg),
              Expanded(
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Text(target.name.isEmpty ? target.path : target.name,
                        style: T.bodyHigh.copyWith(
                          fontWeight: FontWeight.w500,
                          decoration: missing ? TextDecoration.lineThrough : null,
                          color: missing ? C.textFaint : C.textHigh,
                        ),
                        maxLines: 1,
                        overflow: TextOverflow.ellipsis),
                    const SizedBox(height: 1),
                    Text(target.path, style: T.monoSmall.copyWith(color: C.textFaint),
                        maxLines: 1, overflow: TextOverflow.ellipsis),
                  ],
                ),
              ),
              const SizedBox(width: S.lg),
              if (missing)
                const StatusChip('No longer here', tone: ChipTone.neutral)
              else ...[
                if (target.isDirectory)
                  Text('${formatCount(target.fileCount)} files', style: T.monoSmall)
                else
                  Text(formatBytes(target.sizeBytes), style: T.monoSmall),
              ],
            ],
          ),
          // Attribute chips: only shown when they change what happens.
          if (!missing && (target.encrypted || target.compressed || target.alternateStreams.isNotEmpty)) ...[
            const SizedBox(height: S.md),
            Wrap(
              spacing: S.sm,
              children: [
                if (target.encrypted) const StatusChip('Encrypted', tone: ChipTone.neutral),
                if (target.compressed) const StatusChip('Compressed', tone: ChipTone.neutral),
                if (target.alternateStreams.isNotEmpty)
                  StatusChip('${target.alternateStreams.length} hidden stream(s)', tone: ChipTone.neutral),
              ],
            ),
          ],
          // The assessed path: locked files name their holders, not "in use".
          if (target.locked) ...[
            const SizedBox(height: S.md),
            _LockHolders(target: target),
          ],
        ],
      ),
    );
  }
}

class _LockHolders extends StatelessWidget {
  const _LockHolders({required this.target});
  final ShredTarget target;

  @override
  Widget build(BuildContext context) {
    return Container(
      width: double.infinity,
      padding: const EdgeInsets.all(S.lg),
      decoration: BoxDecoration(
        color: C.surfaceSunken,
        borderRadius: R.control,
        border: Border(left: BorderSide(color: C.caution.withValues(alpha: 0.6), width: 2)),
      ),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Row(
            children: [
              const AppIcon(Glyph.lock, size: 13, color: C.caution),
              const SizedBox(width: S.md),
              Text(
                target.holders.isEmpty ? 'Open in another program' : 'Held open by',
                style: T.label.copyWith(color: C.caution),
              ),
            ],
          ),
          if (target.holders.isEmpty && target.requiresElevation) ...[
            const SizedBox(height: S.sm),
            Text(
              'A process in another session is using it. Erasing it needs administrator rights.',
              style: T.body,
            ),
          ],
          for (final holder in target.holders) ...[
            const SizedBox(height: S.sm),
            Row(
              children: [
                Text(holder.name, style: T.bodyHigh.copyWith(fontWeight: FontWeight.w500)),
                const SizedBox(width: S.md),
                Text('PID ${holder.pid}', style: T.monoSmall.copyWith(color: C.textFaint)),
                if (holder.kind == 'critical' || holder.kind == 'explorer') ...[
                  const SizedBox(width: S.md),
                  const StatusChip('system', tone: ChipTone.neutral),
                ],
              ],
            ),
          ],
          const SizedBox(height: S.sm),
          Text(
            'Close it and re-check, or continue — locked files are reported as skipped, not force-closed.',
            style: T.body.copyWith(color: C.textLow),
          ),
        ],
      ),
    );
  }
}

class _ReviewFooter extends StatelessWidget {
  const _ReviewFooter({required this.controller, required this.canProceed, required this.hasLocked});
  final ShredController controller;
  final bool canProceed;
  final bool hasLocked;

  @override
  Widget build(BuildContext context) {
    final needsElevation = controller.preflight?.needsElevation ?? false;
    return Padding(
      padding: const EdgeInsets.all(S.xl),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          Row(
            children: [
              _PassSelector(controller: controller),
              const Spacer(),
              Text('Final pass is random data', style: T.monoSmall.copyWith(color: C.textFaint)),
            ],
          ),
          const SizedBox(height: S.lg),
          // Stage one of two: acknowledge. The execute control does not appear
          // until this is checked.
          HoverBuilder(
            onTap: () => controller.arm(!controller.armed),
            builder: (context, hovered) => Container(
              padding: const EdgeInsets.all(S.lg),
              decoration: BoxDecoration(
                color: controller.armed ? C.dangerSoft : (hovered ? C.surfaceHigh : C.surfaceSunken),
                borderRadius: R.control,
                border: Border.all(color: controller.armed ? C.danger.withValues(alpha: 0.5) : C.line),
              ),
              child: Row(
                children: [
                  AnimatedContainer(
                    duration: M.of(context, M.micro),
                    width: 20,
                    height: 20,
                    decoration: BoxDecoration(
                      color: controller.armed ? C.danger : const Color(0x00000000),
                      borderRadius: BorderRadius.circular(5),
                      border: Border.all(color: controller.armed ? C.danger : C.lineStrong, width: 1.5),
                    ),
                    child: controller.armed
                        ? const AppIcon(Glyph.check, size: 14, color: Color(0xFFF5EAE8))
                        : null,
                  ),
                  const SizedBox(width: S.lg),
                  Expanded(
                    child: Text(
                      'I understand these files cannot be recovered afterwards',
                      style: T.body.copyWith(color: C.textHigh),
                    ),
                  ),
                ],
              ),
            ),
          ),
          const SizedBox(height: S.lg),
          Row(
            children: [
              AppButton('Cancel', tone: ButtonTone.ghost, onPressed: controller.clear),
              if (hasLocked) ...[
                const SizedBox(width: S.md),
                AppButton('Re-check', glyph: Glyph.refresh, tone: ButtonTone.neutral, onPressed: controller.recheck),
              ],
              const Spacer(),
              // Stage two of two: execute. Disabled until armed.
              AppButton(
                needsElevation ? 'Erase with administrator' : 'Erase now',
                glyph: needsElevation ? Glyph.shield : Glyph.shred,
                tone: ButtonTone.danger,
                onPressed: canProceed ? () => controller.execute(elevate: needsElevation) : null,
              ),
            ],
          ),
        ],
      ),
    );
  }
}

class _PassSelector extends StatelessWidget {
  const _PassSelector({required this.controller});
  final ShredController controller;

  @override
  Widget build(BuildContext context) => Row(
        children: [
          Text('PASSES', style: T.micro),
          const SizedBox(width: S.lg),
          for (final n in const [1, 3, 7]) ...[
            HoverBuilder(
              onTap: () => controller.setPasses(n),
              builder: (context, hovered) => Container(
                margin: const EdgeInsets.only(right: S.sm),
                width: 32,
                height: 28,
                decoration: BoxDecoration(
                  color: controller.passes == n ? C.accentSoft : (hovered ? C.surfaceHigh : C.surface),
                  borderRadius: R.control,
                  border: Border.all(color: controller.passes == n ? C.accentLine : C.line),
                ),
                alignment: Alignment.center,
                child: Text('$n',
                    style: T.mono.copyWith(color: controller.passes == n ? C.accent : C.textMid)),
              ),
            ),
          ],
        ],
      );
}

// ---------------------------------------------------------------------------
// Running
// ---------------------------------------------------------------------------

class _Running extends StatelessWidget {
  const _Running({required this.controller});
  final ShredController controller;

  @override
  Widget build(BuildContext context) {
    final p = controller.progress;
    return Padding(
      padding: const EdgeInsets.all(S.x3),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          const Spacer(),
          Center(
            child: Container(
              width: 56,
              height: 56,
              decoration: BoxDecoration(color: C.accentSoft, borderRadius: R.card),
              child: const Center(child: AppIcon(Glyph.shred, size: 26, color: C.accent)),
            ),
          ),
          const SizedBox(height: S.xl),
          Center(child: Text('Overwriting', style: T.title)),
          const SizedBox(height: S.md),
          Center(
            child: Text(
              p == null
                  ? 'Starting…'
                  : 'File ${p.fileIndex} of ${p.fileTotal}  ·  pass ${p.pass} of ${p.passTotal}',
              style: T.monoSmall,
            ),
          ),
          const SizedBox(height: S.xl),
          ConstrainedBox(
            constraints: const BoxConstraints(maxWidth: 460),
            child: Column(
              children: [
                // A real fraction exists here (bytes written of bytes total across
                // all passes), so this is a determinate bar, not a sweep.
                MeterBar(value: p?.fraction ?? 0, height: 6),
                const SizedBox(height: S.md),
                Row(
                  mainAxisAlignment: MainAxisAlignment.spaceBetween,
                  children: [
                    Text(p == null ? '' : formatBytes(p.bytesWritten), style: T.monoSmall),
                    Text(p == null ? '' : '${((p.fraction) * 100).toStringAsFixed(0)}%',
                        style: T.monoSmall.copyWith(color: C.accent)),
                    Text(p == null ? '' : formatElapsed(p.elapsedMs), style: T.monoSmall),
                  ],
                ),
                if (p != null) ...[
                  const SizedBox(height: S.md),
                  Text(p.path, style: T.monoSmall.copyWith(color: C.textFaint),
                      maxLines: 1, overflow: TextOverflow.ellipsis, textAlign: TextAlign.center),
                ],
              ],
            ),
          ),
          const SizedBox(height: S.xl),
          Center(child: AppButton('Stop', glyph: Glyph.stop, tone: ButtonTone.ghost, onPressed: controller.cancel)),
          const Spacer(),
        ],
      ),
    );
  }
}

// ---------------------------------------------------------------------------
// Result
// ---------------------------------------------------------------------------

class _Result extends StatelessWidget {
  const _Result({required this.controller});
  final ShredController controller;

  @override
  Widget build(BuildContext context) {
    final r = controller.result!;
    final anyFailed = r.failed > 0;
    final skipped = r.outcomes.where((o) => o.status != 'erased').toList();

    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        Expanded(
          child: SingleChildScrollView(
            padding: const EdgeInsets.all(S.x3),
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.stretch,
              children: [
                _ResultHeader(result: r, cancelled: r.cancelled, anyFailed: anyFailed),
                if (skipped.isNotEmpty) ...[
                  const SizedBox(height: S.xl),
                  Text('NOT ERASED', style: T.micro),
                  const SizedBox(height: S.md),
                  for (final o in skipped) _OutcomeRow(outcome: o),
                ],
              ],
            ),
          ),
        ),
        const Rule(),
        Padding(
          padding: const EdgeInsets.all(S.xl),
          child: Row(
            children: [
              Text(
                '${formatBytes(r.bytesOverwritten)} overwritten in ${formatElapsed(r.elapsedMs)}',
                style: T.monoSmall,
              ),
              const Spacer(),
              AppButton('Erase more', tone: ButtonTone.primary, onPressed: controller.clear),
            ],
          ),
        ),
      ],
    );
  }
}

class _ResultHeader extends StatelessWidget {
  const _ResultHeader({required this.result, required this.cancelled, required this.anyFailed});
  final ShredResult result;
  final bool cancelled, anyFailed;

  @override
  Widget build(BuildContext context) {
    final (glyph, tint, headline, body) = cancelled
        ? (Glyph.stop, C.caution, 'Stopped', 'Files already overwritten cannot be recovered. The rest were left alone.')
        : anyFailed
            ? (Glyph.info, C.caution, 'Done, with exceptions',
                '${formatCount(result.erased)} erased. ${formatCount(result.failed)} could not be and are listed below.')
            : (Glyph.check, C.positive, 'Erased',
                '${formatCount(result.erased)} item(s) overwritten and deleted beyond consumer recovery.');

    return Container(
      padding: const EdgeInsets.all(S.xl),
      decoration: BoxDecoration(
        color: tint.withValues(alpha: 0.08),
        borderRadius: R.card,
        border: Border.all(color: tint.withValues(alpha: 0.3)),
      ),
      child: Row(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Container(
            width: 40,
            height: 40,
            decoration: BoxDecoration(color: tint.withValues(alpha: 0.14), borderRadius: R.control),
            child: Center(child: AppIcon(glyph, size: 21, color: tint)),
          ),
          const SizedBox(width: S.lg),
          Expanded(
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Text(headline, style: T.heading),
                const SizedBox(height: S.xs),
                Text(body, style: T.body),
              ],
            ),
          ),
        ],
      ),
    );
  }
}

class _OutcomeRow extends StatelessWidget {
  const _OutcomeRow({required this.outcome});
  final ShredOutcome outcome;

  @override
  Widget build(BuildContext context) {
    return Container(
      margin: const EdgeInsets.only(bottom: S.md),
      padding: const EdgeInsets.all(S.lg),
      decoration: BoxDecoration(
        color: C.surface,
        borderRadius: R.control,
        border: Border.all(color: C.lineSoft),
      ),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Row(
            children: [
              AppIcon(
                outcome.status == 'locked' ? Glyph.lock : Glyph.info,
                size: 14,
                color: C.caution,
              ),
              const SizedBox(width: S.md),
              Expanded(
                child: Text(outcome.path, style: T.monoSmall.copyWith(color: C.textHigh),
                    maxLines: 1, overflow: TextOverflow.ellipsis),
              ),
              StatusChip(outcome.status, tone: ChipTone.caution),
            ],
          ),
          if (outcome.message != null) ...[
            const SizedBox(height: S.sm),
            Text(outcome.message!, style: T.body),
          ],
          for (final h in outcome.holders) ...[
            const SizedBox(height: S.xs),
            Text('Held by ${h.name} (PID ${h.pid})', style: T.monoSmall.copyWith(color: C.textLow)),
          ],
        ],
      ),
    );
  }
}
