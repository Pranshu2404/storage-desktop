import 'dart:math' as math;
import 'package:flutter/widgets.dart';
import 'package:flutter/services.dart';
// SelectableText is a Material-library widget; the rest of the app is custom, so
// pull in just this one. It relies on the Overlay that MaterialApp provides.
import 'package:flutter/material.dart' show SelectableText;
import 'icons.dart';
import 'tokens.dart';

// ---------------------------------------------------------------------------
// Buttons
// ---------------------------------------------------------------------------

enum ButtonTone { neutral, primary, danger, ghost }

class AppButton extends StatefulWidget {
  const AppButton(
    this.label, {
    super.key,
    this.onPressed,
    this.tone = ButtonTone.neutral,
    this.glyph,
    this.compact = false,
    this.expand = false,
  });

  final String label;
  final VoidCallback? onPressed;
  final ButtonTone tone;
  final Glyph? glyph;
  final bool compact;
  final bool expand;

  @override
  State<AppButton> createState() => _AppButtonState();
}

class _AppButtonState extends State<AppButton> {
  bool _hover = false;
  bool _down = false;
  bool _focused = false;

  @override
  Widget build(BuildContext context) {
    final enabled = widget.onPressed != null;

    late Color bg, fg, border;
    switch (widget.tone) {
      case ButtonTone.primary:
        bg = _hover ? const Color(0xFFEDC25A) : C.accent;
        fg = const Color(0xFF1A1408);
        border = C.accent;
      case ButtonTone.danger:
        bg = _hover ? const Color(0xFF2A1A18) : C.dangerSoft;
        fg = C.danger;
        border = const Color(0x55E2604F);
      case ButtonTone.ghost:
        bg = _hover ? C.surfaceHigh : const Color(0x00000000);
        fg = C.textMid;
        border = const Color(0x00000000);
      case ButtonTone.neutral:
        bg = _hover ? C.surfaceHigh : C.surface;
        fg = C.textHigh;
        border = C.line;
    }

    if (!enabled) {
      bg = C.surface;
      fg = C.textFaint;
      border = C.lineSoft;
    }

    final child = AnimatedContainer(
      duration: M.of(context, M.micro),
      curve: M.enter,
      height: widget.compact ? 28 : 34,
      padding: EdgeInsets.symmetric(horizontal: widget.compact ? S.lg : S.xl),
      decoration: BoxDecoration(
        color: bg,
        borderRadius: R.control,
        border: Border.all(color: border, width: 1),
      ),
      transform: _down ? (Matrix4.identity()..scale(0.985)) : Matrix4.identity(),
      transformAlignment: Alignment.center,
      child: Row(
        mainAxisSize: widget.expand ? MainAxisSize.max : MainAxisSize.min,
        mainAxisAlignment: MainAxisAlignment.center,
        children: [
          if (widget.glyph != null) ...[
            AppIcon(widget.glyph!, size: 15, color: fg),
            const SizedBox(width: S.md),
          ],
          Text(widget.label, style: T.label.copyWith(color: fg, fontWeight: FontWeight.w500)),
        ],
      ),
    );

    return Semantics(
      button: true,
      enabled: enabled,
      label: widget.label,
      child: MouseRegion(
        cursor: enabled ? SystemMouseCursors.click : SystemMouseCursors.basic,
        onEnter: (_) => setState(() => _hover = true),
        onExit: (_) => setState(() => _hover = false),
        child: GestureDetector(
          onTapDown: enabled ? (_) => setState(() => _down = true) : null,
          onTapUp: enabled ? (_) => setState(() => _down = false) : null,
          onTapCancel: enabled ? () => setState(() => _down = false) : null,
          onTap: widget.onPressed,
          child: FocusableActionDetector(
            enabled: enabled,
            // Documented pattern: the highlight callback drives a state flag, so
            // the focus ring rebuilds when keyboard focus moves.
            onShowFocusHighlight: (value) => setState(() => _focused = value),
            actions: {
              ActivateIntent: CallbackAction<ActivateIntent>(
                onInvoke: (_) {
                  widget.onPressed?.call();
                  return null;
                },
              ),
            },
            child: Container(
              decoration: BoxDecoration(
                borderRadius: R.control,
                // Visible keyboard focus is a quality floor, not a feature.
                border: Border.all(
                  color: _focused ? C.accent : const Color(0x00000000),
                  width: 2,
                ),
              ),
              padding: const EdgeInsets.all(1),
              child: child,
            ),
          ),
        ),
      ),
    );
  }
}

// ---------------------------------------------------------------------------
// Status chip
// ---------------------------------------------------------------------------

enum ChipTone { neutral, positive, caution, danger, accent }

class StatusChip extends StatelessWidget {
  const StatusChip(this.label, {super.key, this.tone = ChipTone.neutral, this.glyph});

  final String label;
  final ChipTone tone;
  final Glyph? glyph;

  @override
  Widget build(BuildContext context) {
    final (fg, bg) = switch (tone) {
      ChipTone.positive => (C.positive, const Color(0x186FBF9B)),
      ChipTone.caution => (C.caution, const Color(0x18E08A4A)),
      ChipTone.danger => (C.danger, C.dangerSoft),
      ChipTone.accent => (C.accent, C.accentSoft),
      ChipTone.neutral => (C.textLow, const Color(0x14FFFFFF)),
    };

    return Container(
      padding: const EdgeInsets.symmetric(horizontal: S.md, vertical: 3),
      decoration: BoxDecoration(color: bg, borderRadius: R.chip),
      child: Row(
        mainAxisSize: MainAxisSize.min,
        children: [
          if (glyph != null) ...[
            AppIcon(glyph!, size: 11, color: fg, strokeWidth: 1.8),
            const SizedBox(width: S.xs),
          ],
          Text(label, style: T.micro.copyWith(color: fg, letterSpacing: 0.4)),
        ],
      ),
    );
  }
}

// ---------------------------------------------------------------------------
// Section scaffolding
// ---------------------------------------------------------------------------

class Eyebrow extends StatelessWidget {
  const Eyebrow(this.text, {super.key, this.trailing});
  final String text;
  final Widget? trailing;

  @override
  Widget build(BuildContext context) => Row(
        children: [
          Text(text.toUpperCase(), style: T.micro),
          const SizedBox(width: S.lg),
          const Expanded(child: Rule()),
          if (trailing != null) ...[const SizedBox(width: S.lg), trailing!],
        ],
      );
}

class Rule extends StatelessWidget {
  const Rule({super.key, this.color});
  final Color? color;

  @override
  Widget build(BuildContext context) => Container(height: 1, color: color ?? C.lineSoft);
}

class Panel extends StatelessWidget {
  const Panel({super.key, required this.child, this.padding = const EdgeInsets.all(S.xxl), this.sunken = false});

  final Widget child;
  final EdgeInsets padding;
  final bool sunken;

  @override
  Widget build(BuildContext context) => Container(
        padding: padding,
        decoration: BoxDecoration(
          color: sunken ? C.surfaceSunken : C.surface,
          borderRadius: R.card,
          border: Border.all(color: C.lineSoft),
        ),
        child: child,
      );
}

// ---------------------------------------------------------------------------
// THE FOUR STATES
//
// "Empty states, loading states, partial states, and error states are designed,
// not defaults. These are where most submissions fail, and they are weighted
// accordingly."
//
// So they get a first-class component rather than an inline SizedBox with a
// spinner. Rules encoded here:
//   * every state names what is true, not how the code feels about it
//   * every state that a person can act on carries the action
//   * errors state the cause and the remedy as separate lines, because the user
//     needs to know what to fix, not just that something broke
//   * loading is never a bare spinner where a real quantity exists
// ---------------------------------------------------------------------------

enum StateKind { empty, loading, error, partial, blocked }

class StateBlock extends StatelessWidget {
  const StateBlock({
    super.key,
    required this.kind,
    required this.headline,
    this.body,
    this.remedy,
    this.action,
    this.secondaryAction,
    this.detail,
    this.compact = false,
  });

  final StateKind kind;
  final String headline;
  final String? body;

  /// For errors and blocks: what the person should do about it. Rendered
  /// distinctly from the cause so the two are never confused.
  final String? remedy;

  final Widget? action;
  final Widget? secondaryAction;

  /// Machine detail, folded away. Present for support, absent from the reading line.
  final String? detail;
  final bool compact;

  @override
  Widget build(BuildContext context) {
    final (glyph, tint) = switch (kind) {
      StateKind.empty => (Glyph.layers, C.textFaint),
      StateKind.loading => (Glyph.clock, C.accent),
      StateKind.error => (Glyph.alert, C.danger),
      StateKind.partial => (Glyph.info, C.caution),
      StateKind.blocked => (Glyph.shield, C.caution),
    };

    return Center(
      child: ConstrainedBox(
        constraints: const BoxConstraints(maxWidth: 420),
        child: Padding(
          padding: EdgeInsets.symmetric(horizontal: S.x3, vertical: compact ? S.x3 : S.x6),
          child: Column(
            mainAxisSize: MainAxisSize.min,
            crossAxisAlignment: CrossAxisAlignment.center,
            children: [
              Container(
                width: 44,
                height: 44,
                decoration: BoxDecoration(
                  color: tint.withValues(alpha: 0.10),
                  borderRadius: R.control,
                  border: Border.all(color: tint.withValues(alpha: 0.26)),
                ),
                child: Center(child: AppIcon(glyph, size: 21, color: tint)),
              ),
              const SizedBox(height: S.xl),
              Text(headline, style: T.heading, textAlign: TextAlign.center),
              if (body != null) ...[
                const SizedBox(height: S.md),
                Text(body!, style: T.body, textAlign: TextAlign.center),
              ],
              if (remedy != null) ...[
                const SizedBox(height: S.xl),
                Container(
                  width: double.infinity,
                  padding: const EdgeInsets.all(S.lg),
                  decoration: BoxDecoration(
                    color: C.surfaceSunken,
                    borderRadius: R.control,
                    border: Border(left: BorderSide(color: tint.withValues(alpha: 0.6), width: 2)),
                  ),
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      Text('WHAT TO DO', style: T.micro.copyWith(color: tint)),
                      const SizedBox(height: S.sm),
                      Text(remedy!, style: T.body.copyWith(color: C.textHigh, height: 1.55)),
                    ],
                  ),
                ),
              ],
              if (action != null || secondaryAction != null) ...[
                const SizedBox(height: S.x3),
                Row(
                  mainAxisSize: MainAxisSize.min,
                  children: [
                    if (secondaryAction != null) ...[secondaryAction!, const SizedBox(width: S.md)],
                    if (action != null) action!,
                  ],
                ),
              ],
              if (detail != null) ...[
                const SizedBox(height: S.xl),
                _DetailDisclosure(detail!),
              ],
            ],
          ),
        ),
      ),
    );
  }
}

class _DetailDisclosure extends StatefulWidget {
  const _DetailDisclosure(this.detail);
  final String detail;

  @override
  State<_DetailDisclosure> createState() => _DetailDisclosureState();
}

class _DetailDisclosureState extends State<_DetailDisclosure> {
  bool _open = false;

  @override
  Widget build(BuildContext context) => Column(
        children: [
          GestureDetector(
            onTap: () => setState(() => _open = !_open),
            child: MouseRegion(
              cursor: SystemMouseCursors.click,
              child: Row(
                mainAxisSize: MainAxisSize.min,
                children: [
                  AppIcon(_open ? Glyph.chevronDown : Glyph.chevronRight, size: 12, color: C.textLow),
                  const SizedBox(width: S.xs),
                  Text(_open ? 'Hide technical detail' : 'Technical detail', style: T.label.copyWith(color: C.textLow)),
                ],
              ),
            ),
          ),
          AnimatedSize(
            duration: M.of(context, M.micro),
            curve: M.enter,
            child: _open
                ? Container(
                    width: double.infinity,
                    margin: const EdgeInsets.only(top: S.md),
                    padding: const EdgeInsets.all(S.lg),
                    decoration: BoxDecoration(color: C.surfaceSunken, borderRadius: R.control),
                    child: SelectableText(widget.detail, style: T.monoSmall),
                  )
                : const SizedBox(width: double.infinity),
          ),
        ],
      );
}

// ---------------------------------------------------------------------------
// Progress
// ---------------------------------------------------------------------------

/// Determinate bar. Only used where a real fraction exists.
class MeterBar extends StatelessWidget {
  const MeterBar({super.key, required this.value, this.tone, this.height = 4});

  final double value;
  final Color? tone;
  final double height;

  @override
  Widget build(BuildContext context) => ClipRRect(
        borderRadius: BorderRadius.circular(height),
        child: Container(
          height: height,
          color: C.surfaceHigh,
          child: AnimatedFractionallySizedBox(
            duration: M.of(context, M.settle),
            curve: M.enter,
            alignment: Alignment.centerLeft,
            widthFactor: value.clamp(0.0, 1.0),
            child: Container(color: tone ?? C.accent),
          ),
        ),
      );
}

/// Indeterminate activity, used ONLY where no quantity exists to show. A slow
/// travelling hairline rather than a spinner: it reads as an instrument sweeping
/// rather than as a page that has hung.
class SweepBar extends StatefulWidget {
  const SweepBar({super.key, this.tone, this.height = 2});
  final Color? tone;
  final double height;

  @override
  State<SweepBar> createState() => _SweepBarState();
}

class _SweepBarState extends State<SweepBar> with SingleTickerProviderStateMixin {
  late final AnimationController _c =
      AnimationController(vsync: this, duration: const Duration(milliseconds: 1600))..repeat();

  @override
  void dispose() {
    _c.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    if (MediaQuery.maybeDisableAnimationsOf(context) == true) {
      return Container(height: widget.height, color: (widget.tone ?? C.accent).withValues(alpha: 0.4));
    }
    return SizedBox(
      height: widget.height,
      child: ClipRRect(
        borderRadius: BorderRadius.circular(widget.height),
        child: Stack(
          children: [
            Container(color: C.surfaceHigh),
            AnimatedBuilder(
              animation: _c,
              builder: (context, _) {
                final t = Curves.easeInOut.transform(_c.value);
                return Align(
                  alignment: Alignment(-1 + t * 2.6, 0),
                  child: FractionallySizedBox(
                    widthFactor: 0.3,
                    child: Container(
                      decoration: BoxDecoration(
                        gradient: LinearGradient(colors: [
                          (widget.tone ?? C.accent).withValues(alpha: 0),
                          widget.tone ?? C.accent,
                          (widget.tone ?? C.accent).withValues(alpha: 0),
                        ]),
                      ),
                    ),
                  ),
                );
              },
            ),
          ],
        ),
      ),
    );
  }
}

// ---------------------------------------------------------------------------
// Misc
// ---------------------------------------------------------------------------

/// Deterministic monogram tile. Used when a package's real logo cannot be read
/// out of the ACL-protected WindowsApps folder. Consistent placeholders read as
/// a decision; broken image glyphs read as a bug.
class Monogram extends StatelessWidget {
  const Monogram({super.key, required this.name, required this.category, this.size = 34});

  final String name;
  final String category;
  final double size;

  @override
  Widget build(BuildContext context) {
    final tint = C.packageTint[category] ?? C.packageTint['other']!;
    final letters = name.trim().isEmpty
        ? '?'
        : name
            .trim()
            .split(RegExp(r'[\s.]+'))
            .where((w) => w.isNotEmpty)
            .take(2)
            .map((w) => w[0].toUpperCase())
            .join();

    return Container(
      width: size,
      height: size,
      decoration: BoxDecoration(
        color: tint.withValues(alpha: 0.16),
        borderRadius: BorderRadius.circular(size * 0.26),
        border: Border.all(color: tint.withValues(alpha: 0.34)),
      ),
      alignment: Alignment.center,
      child: Text(
        letters,
        style: T.label.copyWith(color: tint, fontWeight: FontWeight.w600, fontSize: size * 0.36),
      ),
    );
  }
}

class HoverBuilder extends StatefulWidget {
  const HoverBuilder({super.key, required this.builder, this.onTap});
  final Widget Function(BuildContext, bool hovered) builder;
  final VoidCallback? onTap;

  @override
  State<HoverBuilder> createState() => _HoverBuilderState();
}

class _HoverBuilderState extends State<HoverBuilder> {
  bool _hover = false;

  @override
  Widget build(BuildContext context) => MouseRegion(
        cursor: widget.onTap != null ? SystemMouseCursors.click : MouseCursor.defer,
        onEnter: (_) => setState(() => _hover = true),
        onExit: (_) => setState(() => _hover = false),
        child: GestureDetector(onTap: widget.onTap, child: widget.builder(context, _hover)),
      );
}

/// Rotates through the visible glyphs; used nowhere decorative, only to show a
/// long operation is genuinely still moving.
double pulse(double t) => 0.5 + 0.5 * math.sin(t * math.pi * 2);
