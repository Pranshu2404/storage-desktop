import 'package:flutter/widgets.dart';

import '../design/icons.dart';
import '../design/tokens.dart';
import '../design/widgets.dart';
import '../ipc/protocol.dart';
import '../state/controllers.dart';

/// The T4/T5 surface. Four distinct states, each designed:
///   * loading   -- checking protection and building the plan
///   * blocked   -- a restore point cannot be made, or the package is protected;
///                  there is NO proceed control, by construction
///   * confirm   -- the plan, the consequence, and a two-stage arm+execute
///   * running   -- five honest steps, restore point wait shown as elapsed time
///   * result    -- success, partial, or failure, each phrased for what happened
class RemovalSheet extends StatelessWidget {
  const RemovalSheet({super.key, required this.controller});
  final PackagesController controller;

  @override
  Widget build(BuildContext context) {
    return _Scrim(
      onDismiss: controller.removing ? null : controller.cancelRemovalFlow,
      child: ConstrainedBox(
        constraints: const BoxConstraints(maxWidth: 540, maxHeight: 640),
        child: Container(
          decoration: BoxDecoration(
            color: C.surface,
            borderRadius: R.sheet,
            border: Border.all(color: C.line),
            boxShadow: const [BoxShadow(color: Color(0x66000000), blurRadius: 40, offset: Offset(0, 16))],
          ),
          child: _content(context),
        ),
      ),
    );
  }

  Widget _content(BuildContext context) {
    if (controller.removalResult != null) return _ResultView(controller: controller);
    if (controller.removing) return _RunningView(controller: controller);
    if (controller.preflightLoading) return const _LoadingView();
    if (controller.removalError != null && controller.preflight == null) {
      return _PreflightErrorView(controller: controller);
    }
    if (controller.preflight != null) return _ConfirmView(controller: controller);
    return const SizedBox.shrink();
  }
}

class _LoadingView extends StatelessWidget {
  const _LoadingView();

  @override
  Widget build(BuildContext context) => const Padding(
        padding: EdgeInsets.all(S.x3),
        child: StateBlock(
          kind: StateKind.loading,
          headline: 'Checking the machine',
          body: 'Confirming System Protection is on and building the removal plan.',
          compact: true,
        ),
      );
}

class _PreflightErrorView extends StatelessWidget {
  const _PreflightErrorView({required this.controller});
  final PackagesController controller;

  @override
  Widget build(BuildContext context) => Padding(
        padding: const EdgeInsets.all(S.x3),
        child: StateBlock(
          kind: StateKind.error,
          headline: 'Could not prepare the removal',
          body: controller.removalError!.message,
          remedy: controller.removalError!.remedy,
          action: AppButton('Close', tone: ButtonTone.neutral, onPressed: controller.cancelRemovalFlow),
          compact: true,
        ),
      );
}

// ---------------------------------------------------------------------------
// Blocked + confirm
// ---------------------------------------------------------------------------

class _ConfirmView extends StatefulWidget {
  const _ConfirmView({required this.controller});
  final PackagesController controller;

  @override
  State<_ConfirmView> createState() => _ConfirmViewState();
}

class _ConfirmViewState extends State<_ConfirmView> {
  bool _armed = false;

  @override
  Widget build(BuildContext context) {
    final pf = widget.controller.preflight!;
    final blocked = pf.blocked;

    return Column(
      mainAxisSize: MainAxisSize.min,
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        _SheetHeader(
          title: 'Remove ${pf.displayName}',
          subtitle: blocked ? 'This cannot proceed yet' : 'Completely, for every user on this machine',
          onClose: widget.controller.cancelRemovalFlow,
        ),
        Flexible(
          child: SingleChildScrollView(
            padding: const EdgeInsets.fromLTRB(S.x3, S.md, S.x3, S.x3),
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.stretch,
              children: [
                // A blocker renders as a hard stop. There is deliberately no
                // "proceed anyway" anywhere below when this is present. T5.
                if (blocked) ...[
                  for (final b in pf.blockers) _BlockerCard(blocker: b),
                ] else ...[
                  _PlanList(steps: pf.steps),
                  const SizedBox(height: S.xl),
                  _ConsequenceCard(displayName: pf.displayName),
                  const SizedBox(height: S.xl),
                  _ArmToggle(
                    armed: _armed,
                    displayName: pf.displayName,
                    onChanged: (v) => setState(() => _armed = v),
                  ),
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
              const Spacer(),
              AppButton(blocked ? 'Close' : 'Cancel',
                  tone: ButtonTone.ghost, onPressed: widget.controller.cancelRemovalFlow),
              if (!blocked) ...[
                const SizedBox(width: S.md),
                // The execute control only becomes available after the arm step.
                // No single action reaches execution.
                AppButton(
                  'Remove now',
                  glyph: Glyph.trash,
                  tone: ButtonTone.danger,
                  onPressed: _armed ? widget.controller.confirmRemoval : null,
                ),
              ],
            ],
          ),
        ),
      ],
    );
  }
}

class _BlockerCard extends StatelessWidget {
  const _BlockerCard({required this.blocker});
  final Blocker blocker;

  @override
  Widget build(BuildContext context) => Container(
        margin: const EdgeInsets.only(bottom: S.lg),
        padding: const EdgeInsets.all(S.xl),
        decoration: BoxDecoration(
          color: C.surfaceSunken,
          borderRadius: R.card,
          border: Border.all(color: C.caution.withValues(alpha: 0.4)),
        ),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Row(
              children: [
                const AppIcon(Glyph.shield, size: 18, color: C.caution),
                const SizedBox(width: S.lg),
                Expanded(child: Text(blocker.message, style: T.heading)),
              ],
            ),
            const SizedBox(height: S.lg),
            Container(
              width: double.infinity,
              padding: const EdgeInsets.all(S.lg),
              decoration: BoxDecoration(
                color: C.ground,
                borderRadius: R.control,
                border: const Border(left: BorderSide(color: C.caution, width: 2)),
              ),
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  Text('WHAT TO DO', style: T.micro.copyWith(color: C.caution)),
                  const SizedBox(height: S.sm),
                  Text(blocker.remedy, style: T.body.copyWith(color: C.textHigh, height: 1.55)),
                ],
              ),
            ),
          ],
        ),
      );
}

class _PlanList extends StatelessWidget {
  const _PlanList({required this.steps});
  final List<RemovalStep> steps;

  @override
  Widget build(BuildContext context) => Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Text('WHAT WILL HAPPEN', style: T.micro),
          const SizedBox(height: S.lg),
          for (var i = 0; i < steps.length; i++) ...[
            Row(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                _StepNumber(i + 1),
                const SizedBox(width: S.lg),
                Expanded(
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      Text(steps[i].title, style: T.bodyHigh.copyWith(fontWeight: FontWeight.w600)),
                      const SizedBox(height: 2),
                      Text(steps[i].detail, style: T.body),
                    ],
                  ),
                ),
              ],
            ),
            if (i < steps.length - 1) const SizedBox(height: S.lg),
          ],
        ],
      );
}

class _StepNumber extends StatelessWidget {
  const _StepNumber(this.n);
  final int n;

  @override
  Widget build(BuildContext context) => Container(
        width: 22,
        height: 22,
        decoration: BoxDecoration(
          color: C.surfaceHigh,
          borderRadius: BorderRadius.circular(6),
          border: Border.all(color: C.line),
        ),
        alignment: Alignment.center,
        child: Text('$n', style: T.monoSmall.copyWith(color: C.textMid)),
      );
}

class _ConsequenceCard extends StatelessWidget {
  const _ConsequenceCard({required this.displayName});
  final String displayName;

  @override
  Widget build(BuildContext context) => Container(
        padding: const EdgeInsets.all(S.lg),
        decoration: BoxDecoration(
          color: C.dangerSoft,
          borderRadius: R.control,
          border: Border(left: BorderSide(color: C.danger.withValues(alpha: 0.6), width: 2)),
        ),
        child: Row(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            const AppIcon(Glyph.alert, size: 16, color: C.danger),
            const SizedBox(width: S.lg),
            Expanded(
              child: Text(
                'This removes $displayName from every profile and stops it returning on new profiles. '
                'A restore point is made first, so it can be undone — but not from inside this app.',
                style: T.body.copyWith(color: C.textHigh, height: 1.5),
              ),
            ),
          ],
        ),
      );
}

class _ArmToggle extends StatelessWidget {
  const _ArmToggle({required this.armed, required this.displayName, required this.onChanged});
  final bool armed;
  final String displayName;
  final ValueChanged<bool> onChanged;

  @override
  Widget build(BuildContext context) => HoverBuilder(
        onTap: () => onChanged(!armed),
        builder: (context, hovered) => Container(
          padding: const EdgeInsets.all(S.lg),
          decoration: BoxDecoration(
            color: armed ? C.accentSoft : (hovered ? C.surfaceHigh : C.surfaceSunken),
            borderRadius: R.control,
            border: Border.all(color: armed ? C.accentLine : C.line),
          ),
          child: Row(
            children: [
              AnimatedContainer(
                duration: M.of(context, M.micro),
                width: 20,
                height: 20,
                decoration: BoxDecoration(
                  color: armed ? C.accent : const Color(0x00000000),
                  borderRadius: BorderRadius.circular(5),
                  border: Border.all(color: armed ? C.accent : C.lineStrong, width: 1.5),
                ),
                child: armed ? const AppIcon(Glyph.check, size: 14, color: Color(0xFF1A1408)) : null,
              ),
              const SizedBox(width: S.lg),
              Expanded(
                child: Text(
                  'I understand this removes $displayName for all users',
                  style: T.body.copyWith(color: C.textHigh),
                ),
              ),
            ],
          ),
        ),
      );
}

// ---------------------------------------------------------------------------
// Running
// ---------------------------------------------------------------------------

class _RunningView extends StatelessWidget {
  const _RunningView({required this.controller});
  final PackagesController controller;

  @override
  Widget build(BuildContext context) {
    final pf = controller.preflight!;
    return Column(
      mainAxisSize: MainAxisSize.min,
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        _SheetHeader(
          title: 'Removing ${pf.displayName}',
          subtitle: 'Do not close the app while this runs',
          onClose: null,
        ),
        Flexible(
          child: SingleChildScrollView(
            padding: const EdgeInsets.fromLTRB(S.x3, S.md, S.x3, S.x3),
            child: Column(
              children: [
                for (final step in pf.steps)
                  _StepRow(step: step, state: controller.stepStates[step.id]),
              ],
            ),
          ),
        ),
      ],
    );
  }
}

class _StepRow extends StatelessWidget {
  const _StepRow({required this.step, required this.state});
  final RemovalStep step;
  final StepProgress? state;

  @override
  Widget build(BuildContext context) {
    final status = state?.status ?? 'pending';
    final running = status == 'running';
    final isRestorePoint = step.id == 'restorePoint';

    final (glyph, tint) = switch (status) {
      'succeeded' => (Glyph.check, C.positive),
      'failed' => (Glyph.close, C.danger),
      'skipped' => (Glyph.check, C.textLow),
      'running' => (Glyph.clock, C.accent),
      _ => (Glyph.clock, C.textFaint),
    };

    return Container(
      margin: const EdgeInsets.only(bottom: S.md),
      padding: const EdgeInsets.all(S.lg),
      decoration: BoxDecoration(
        color: running ? C.surfaceHigh : C.surfaceSunken,
        borderRadius: R.control,
        border: Border.all(color: running ? C.accentLine : C.lineSoft),
      ),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Row(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Container(
                width: 24,
                height: 24,
                decoration: BoxDecoration(
                  color: tint.withValues(alpha: 0.12),
                  borderRadius: BorderRadius.circular(7),
                ),
                child: Center(child: AppIcon(glyph, size: 14, color: tint)),
              ),
              const SizedBox(width: S.lg),
              Expanded(
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Text(step.title, style: T.bodyHigh.copyWith(fontWeight: FontWeight.w600)),
                    if (state?.detail != null) ...[
                      const SizedBox(height: 2),
                      Text(state!.detail!, style: T.body),
                    ] else if (state?.message != null) ...[
                      const SizedBox(height: 2),
                      Text(state!.message!, style: T.body.copyWith(color: running ? C.accent : C.textMid)),
                    ] else if (status == 'pending') ...[
                      const SizedBox(height: 2),
                      Text(step.detail, style: T.body.copyWith(color: C.textFaint)),
                    ],
                  ],
                ),
              ),
              if (running && (state?.elapsedMs ?? 0) > 0)
                Text(formatElapsed(state!.elapsedMs), style: T.monoSmall.copyWith(color: C.accent)),
            ],
          ),
          // The restore-point step is the long one. It shows elapsed time against
          // the published expectation and a moving sweep -- never a bare spinner,
          // and never a fake percentage, because SRSetRestorePoint reports neither.
          if (running && isRestorePoint) ...[
            const SizedBox(height: S.lg),
            const SweepBar(),
            const SizedBox(height: S.md),
            Text(
              _restorePointWaitCopy(state?.elapsedMs ?? 0, step.expectedMs),
              style: T.monoSmall.copyWith(color: C.textLow),
            ),
          ] else if (running) ...[
            const SizedBox(height: S.lg),
            const SweepBar(height: 2),
          ],
        ],
      ),
    );
  }

  String _restorePointWaitCopy(int elapsedMs, int expectedMs) {
    if (expectedMs <= 0) return 'Waiting on Volume Shadow Copy…';
    if (elapsedMs < expectedMs) {
      return 'Volume Shadow Copy is working. This usually takes about ${formatElapsed(expectedMs)}.';
    }
    return 'Still working — larger volumes take longer. It has not stalled.';
  }
}

// ---------------------------------------------------------------------------
// Result
// ---------------------------------------------------------------------------

class _ResultView extends StatelessWidget {
  const _ResultView({required this.controller});
  final PackagesController controller;

  @override
  Widget build(BuildContext context) {
    final result = controller.removalResult!;
    final pf = controller.preflight;

    final (kind, headline, body) = result.succeeded
        ? (
            StateKind.empty,
            'Removed',
            'The package is gone from every profile and will not return on new profiles.'
          )
        : result.partial
            ? (
                StateKind.partial,
                'Partly removed',
                'Some steps completed and others did not. The detail below shows exactly where it stopped.'
              )
            : (
                StateKind.error,
                'Removal did not run',
                'Nothing was changed. The first step that could not complete is shown below.'
              );

    return Column(
      mainAxisSize: MainAxisSize.min,
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        _SheetHeader(
          title: pf?.displayName ?? result.familyName,
          subtitle: headline,
          onClose: controller.cancelRemovalFlow,
        ),
        Flexible(
          child: SingleChildScrollView(
            padding: const EdgeInsets.fromLTRB(S.x3, S.md, S.x3, S.x3),
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.stretch,
              children: [
                _ResultBadge(kind: kind, headline: headline, body: body),
                const SizedBox(height: S.xl),
                for (final step in result.steps) _ResultStepRow(step: step),
                if (result.rollbackHint != null) ...[
                  const SizedBox(height: S.lg),
                  _RollbackCard(hint: result.rollbackHint!, sequence: result.restorePointSequence),
                ],
                if (result.succeeded) ...[
                  const SizedBox(height: S.lg),
                  _GateReminder(),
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
              Text('Completed in ${formatElapsed(result.elapsedMs)}', style: T.monoSmall),
              const Spacer(),
              AppButton('Done', tone: ButtonTone.primary, onPressed: controller.cancelRemovalFlow),
            ],
          ),
        ),
      ],
    );
  }
}

class _ResultBadge extends StatelessWidget {
  const _ResultBadge({required this.kind, required this.headline, required this.body});
  final StateKind kind;
  final String headline, body;

  @override
  Widget build(BuildContext context) {
    final (glyph, tint) = switch (kind) {
      StateKind.empty => (Glyph.check, C.positive),
      StateKind.partial => (Glyph.info, C.caution),
      _ => (Glyph.alert, C.danger),
    };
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
            width: 38,
            height: 38,
            decoration: BoxDecoration(color: tint.withValues(alpha: 0.14), borderRadius: R.control),
            child: Center(child: AppIcon(glyph, size: 20, color: tint)),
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

class _ResultStepRow extends StatelessWidget {
  const _ResultStepRow({required this.step});
  final StepProgress step;

  @override
  Widget build(BuildContext context) {
    final (glyph, tint) = switch (step.status) {
      'succeeded' => (Glyph.check, C.positive),
      'skipped' => (Glyph.check, C.textLow),
      'failed' => (Glyph.close, C.danger),
      _ => (Glyph.clock, C.textFaint),
    };
    return Padding(
      padding: const EdgeInsets.symmetric(vertical: S.sm),
      child: Row(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          AppIcon(glyph, size: 15, color: tint),
          const SizedBox(width: S.lg),
          Expanded(
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Text(_title(step.stepId),
                    style: T.body.copyWith(color: C.textHigh, fontWeight: FontWeight.w500)),
                if (step.detail != null || step.message != null) ...[
                  const SizedBox(height: 1),
                  Text(step.detail ?? step.message!, style: T.monoSmall),
                ],
              ],
            ),
          ),
          if (step.status == 'skipped')
            Text('not needed', style: T.micro.copyWith(color: C.textLow)),
        ],
      ),
    );
  }

  static String _title(String id) => switch (id) {
        'restorePoint' => 'Restore point',
        'deprovision' => 'Removed from system image',
        'removeAllUsers' => 'Removed for all users',
        'guards' => 'Reinstatement blocked',
        'verify' => 'Verified',
        'elevation' => 'Administrator access',
        _ => id,
      };
}

class _RollbackCard extends StatelessWidget {
  const _RollbackCard({required this.hint, required this.sequence});
  final String hint;
  final int sequence;

  @override
  Widget build(BuildContext context) => Container(
        padding: const EdgeInsets.all(S.lg),
        decoration: BoxDecoration(
          color: C.surfaceSunken,
          borderRadius: R.control,
          border: Border.all(color: C.lineSoft),
        ),
        child: Row(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            const AppIcon(Glyph.clock, size: 15, color: C.textLow),
            const SizedBox(width: S.lg),
            Expanded(child: Text(hint, style: T.body)),
          ],
        ),
      );
}

/// The gate is verified by the assessor, not the app, but the app should point
/// at it so the person knows the test exists and how to run it.
class _GateReminder extends StatelessWidget {
  @override
  Widget build(BuildContext context) => Container(
        padding: const EdgeInsets.all(S.lg),
        decoration: BoxDecoration(
          color: C.surfaceSunken,
          borderRadius: R.control,
          border: Border.all(color: C.lineSoft),
        ),
        child: Row(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            const AppIcon(Glyph.user, size: 15, color: C.textLow),
            const SizedBox(width: S.lg),
            Expanded(
              child: Text(
                'To confirm it stays gone: create a new local Windows user, sign in, and check the Start menu. '
                'The package should not be there.',
                style: T.body,
              ),
            ),
          ],
        ),
      );
}

// ---------------------------------------------------------------------------
// Shared chrome
// ---------------------------------------------------------------------------

class _SheetHeader extends StatelessWidget {
  const _SheetHeader({required this.title, required this.subtitle, required this.onClose});
  final String title, subtitle;
  final VoidCallback? onClose;

  @override
  Widget build(BuildContext context) => Padding(
        padding: const EdgeInsets.fromLTRB(S.x3, S.xl, S.xl, S.lg),
        child: Row(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Expanded(
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  Text(subtitle.toUpperCase(), style: T.micro),
                  const SizedBox(height: S.xs),
                  Text(title, style: T.title),
                ],
              ),
            ),
            if (onClose != null)
              HoverBuilder(
                onTap: onClose,
                builder: (context, hovered) => Container(
                  width: 30,
                  height: 30,
                  decoration: BoxDecoration(
                    color: hovered ? C.surfaceHigh : const Color(0x00000000),
                    borderRadius: R.control,
                  ),
                  child: const Center(child: AppIcon(Glyph.close, size: 16, color: C.textMid)),
                ),
              ),
          ],
        ),
      );
}

class _Scrim extends StatelessWidget {
  const _Scrim({required this.child, this.onDismiss});
  final Widget child;
  final VoidCallback? onDismiss;

  @override
  Widget build(BuildContext context) => Stack(
        children: [
          GestureDetector(
            onTap: onDismiss,
            child: Container(color: const Color(0xAA05090B)),
          ),
          Center(
            child: Padding(
              padding: const EdgeInsets.all(S.x3),
              // Swallow taps on the sheet so they don't dismiss it.
              child: GestureDetector(onTap: () {}, child: child),
            ),
          ),
        ],
      );
}
