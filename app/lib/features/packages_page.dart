import 'dart:io';
import 'package:flutter/widgets.dart';
import 'package:flutter/services.dart';
import 'package:flutter/material.dart' show SelectableText;

import '../design/icons.dart';
import '../design/tokens.dart';
import '../design/widgets.dart';
import '../ipc/protocol.dart';
import '../state/controllers.dart';
import 'removal_sheet.dart';

class PackagesPage extends StatefulWidget {
  const PackagesPage({super.key, required this.controller});
  final PackagesController controller;

  @override
  State<PackagesPage> createState() => _PackagesPageState();
}

class _PackagesPageState extends State<PackagesPage> {
  final _search = TextEditingController();

  @override
  void initState() {
    super.initState();
    if (widget.controller.items.isEmpty && !widget.controller.loading) {
      widget.controller.load();
    }
  }

  @override
  void dispose() {
    _search.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final c = widget.controller;
    return AnimatedBuilder(
      animation: c,
      builder: (context, _) {
        return Stack(
          children: [
            Column(
              crossAxisAlignment: CrossAxisAlignment.stretch,
              children: [
                _Header(controller: c, search: _search),
                const Rule(),
                Expanded(child: _Body(controller: c)),
              ],
            ),
            // The removal flow is a modal surface layered over the list, so the
            // list state is preserved underneath and returns intact on close.
            if (c.preflight != null || c.preflightLoading || c.removing || c.removalResult != null)
              RemovalSheet(controller: c),
          ],
        );
      },
    );
  }
}

class _Header extends StatelessWidget {
  const _Header({required this.controller, required this.search});
  final PackagesController controller;
  final TextEditingController search;

  @override
  Widget build(BuildContext context) {
    return Padding(
      padding: const EdgeInsets.fromLTRB(S.x3, S.xxl, S.x3, S.xl),
      child: Row(
        crossAxisAlignment: CrossAxisAlignment.end,
        children: [
          Expanded(
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                const Eyebrow('Installed packages'),
                const SizedBox(height: S.lg),
                Row(
                  crossAxisAlignment: CrossAxisAlignment.baseline,
                  textBaseline: TextBaseline.alphabetic,
                  children: [
                    Text('Store apps', style: T.title),
                    const SizedBox(width: S.lg),
                    if (!controller.loading)
                      Text('${controller.visible.length} shown', style: T.monoSmall),
                  ],
                ),
              ],
            ),
          ),
          const SizedBox(width: S.xl),
          _SearchField(search: search, controller: controller),
          const SizedBox(width: S.md),
          AppButton('Refresh',
              glyph: Glyph.refresh, tone: ButtonTone.ghost, onPressed: controller.loading ? null : controller.load),
        ],
      ),
    );
  }
}

class _SearchField extends StatefulWidget {
  const _SearchField({required this.search, required this.controller});
  final TextEditingController search;
  final PackagesController controller;

  @override
  State<_SearchField> createState() => _SearchFieldState();
}

class _SearchFieldState extends State<_SearchField> {
  final _focus = FocusNode();

  @override
  void dispose() {
    _focus.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final controller = widget.controller;
    return SizedBox(
      width: 220,
      height: 34,
      child: GestureDetector(
        onTap: _focus.requestFocus,
        child: Container(
          padding: const EdgeInsets.symmetric(horizontal: S.lg),
          decoration: BoxDecoration(
            color: C.surfaceSunken,
            borderRadius: R.control,
            border: Border.all(color: _focus.hasFocus ? C.accentLine : C.line),
          ),
          child: Row(
            children: [
              const AppIcon(Glyph.disk, size: 14, color: C.textFaint),
              const SizedBox(width: S.md),
              Expanded(
                child: EditableText(
                  controller: widget.search,
                  focusNode: _focus,
                  style: T.body.copyWith(color: C.textHigh),
                  cursorColor: C.accent,
                  backgroundCursorColor: C.lineSoft,
                  onChanged: controller.setQuery,
                  selectionColor: C.accentSoft,
                ),
              ),
              if (controller.query.isNotEmpty)
                HoverBuilder(
                  onTap: () {
                    widget.search.clear();
                    controller.setQuery('');
                  },
                  builder: (context, _) => const AppIcon(Glyph.close, size: 13, color: C.textLow),
                ),
            ],
          ),
        ),
      ),
    );
  }
}

class _Body extends StatelessWidget {
  const _Body({required this.controller});
  final PackagesController controller;

  @override
  Widget build(BuildContext context) {
    if (controller.loading && controller.items.isEmpty) {
      return const StateBlock(
        kind: StateKind.loading,
        headline: 'Reading the package registry',
        body: 'Collecting installed and provisioned packages and matching them against the catalogue.',
      );
    }

    if (controller.error != null && controller.items.isEmpty) {
      return StateBlock(
        kind: StateKind.error,
        headline: 'The package list could not be read',
        body: controller.error!.message,
        remedy: controller.error!.remedy ?? 'Try refreshing. Some scope information needs the registry to be readable.',
        action: AppButton('Try again', tone: ButtonTone.primary, onPressed: controller.load),
      );
    }

    final items = controller.visible;
    if (items.isEmpty) {
      return StateBlock(
        kind: StateKind.empty,
        headline: controller.query.isEmpty ? 'No packages found' : 'Nothing matches "${controller.query}"',
        body: controller.query.isEmpty
            ? 'No AppX or MSIX packages are installed or staged on this machine.'
            : 'Try a different search, or clear it to see everything.',
      );
    }

    return CustomScrollView(
      slivers: [
        if (controller.warnings.isNotEmpty)
          SliverToBoxAdapter(child: _Warnings(warnings: controller.warnings)),
        SliverPadding(
          padding: const EdgeInsets.fromLTRB(S.x3, S.md, S.x3, S.x5),
          sliver: SliverList.separated(
            itemCount: items.length,
            separatorBuilder: (_, __) => const SizedBox(height: S.md),
            itemBuilder: (context, i) {
              final pkg = items[i];
              return PackageRow(
                package: pkg,
                expanded: controller.expandedFamily == pkg.familyName,
                onToggle: () => controller.toggleExpanded(pkg.familyName),
                onRemove: () => controller.beginRemoval(pkg),
              );
            },
          ),
        ),
      ],
    );
  }
}

class _Warnings extends StatelessWidget {
  const _Warnings({required this.warnings});
  final List<String> warnings;

  @override
  Widget build(BuildContext context) => Container(
        margin: const EdgeInsets.fromLTRB(S.x3, S.md, S.x3, 0),
        padding: const EdgeInsets.all(S.lg),
        decoration: BoxDecoration(
          color: const Color(0x14E08A4A),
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
                  for (final w in warnings)
                    Padding(
                      padding: const EdgeInsets.symmetric(vertical: 1),
                      child: Text(w, style: T.body.copyWith(color: C.textHigh)),
                    ),
                ],
              ),
            ),
          ],
        ),
      );
}

// ---------------------------------------------------------------------------
// The list row: icon, name, description, scope, status chip, expandable detail.
// The identifier appears ONLY in the expanded detail, never in the primary row.
// ---------------------------------------------------------------------------

class PackageRow extends StatelessWidget {
  const PackageRow({
    super.key,
    required this.package,
    required this.expanded,
    required this.onToggle,
    required this.onRemove,
  });

  final AppPackage package;
  final bool expanded;
  final VoidCallback onToggle;
  final VoidCallback onRemove;

  @override
  Widget build(BuildContext context) {
    return AnimatedContainer(
      duration: M.of(context, M.micro),
      decoration: BoxDecoration(
        color: C.surface,
        borderRadius: R.card,
        border: Border.all(color: expanded ? C.line : C.lineSoft),
      ),
      child: Column(
        children: [
          HoverBuilder(
            onTap: onToggle,
            builder: (context, hovered) => Container(
              padding: const EdgeInsets.all(S.xl),
              decoration: BoxDecoration(
                color: hovered && !expanded ? C.surfaceHigh : null,
                borderRadius: R.card,
              ),
              child: Row(
                children: [
                  _Logo(package: package),
                  const SizedBox(width: S.xl),
                  Expanded(
                    child: Column(
                      crossAxisAlignment: CrossAxisAlignment.start,
                      children: [
                        Row(
                          children: [
                            Flexible(child: Text(package.displayName, style: T.heading, overflow: TextOverflow.ellipsis)),
                            const SizedBox(width: S.lg),
                            _ScopeChip(package: package),
                          ],
                        ),
                        const SizedBox(height: S.xs),
                        Text(
                          package.summary,
                          style: T.body,
                          maxLines: 1,
                          overflow: TextOverflow.ellipsis,
                        ),
                      ],
                    ),
                  ),
                  const SizedBox(width: S.xl),
                  _RemovalClassChip(package: package),
                  const SizedBox(width: S.lg),
                  AnimatedRotation(
                    duration: M.of(context, M.micro),
                    turns: expanded ? 0.25 : 0,
                    child: const AppIcon(Glyph.chevronRight, size: 16, color: C.textLow),
                  ),
                ],
              ),
            ),
          ),
          AnimatedSize(
            duration: M.of(context, M.surface),
            curve: M.enter,
            alignment: Alignment.topCenter,
            child: expanded
                ? _Detail(package: package, onRemove: onRemove)
                : const SizedBox(width: double.infinity),
          ),
        ],
      ),
    );
  }
}

class _Logo extends StatelessWidget {
  const _Logo({required this.package});
  final AppPackage package;

  @override
  Widget build(BuildContext context) {
    final path = package.iconPath;
    if (path != null && File(path).existsSync()) {
      return ClipRRect(
        borderRadius: BorderRadius.circular(9),
        child: Image.file(
          File(path),
          width: 34,
          height: 34,
          fit: BoxFit.cover,
          // A logo that fails to decode falls back to the monogram rather than
          // showing a broken-image glyph.
          errorBuilder: (_, __, ___) => Monogram(name: package.displayName, category: package.category),
        ),
      );
    }
    return Monogram(name: package.displayName, category: package.category);
  }
}

class _ScopeChip extends StatelessWidget {
  const _ScopeChip({required this.package});
  final AppPackage package;

  @override
  Widget build(BuildContext context) {
    // The scope distinction is the assessed part of T3, so it reads in plain
    // language on the row rather than being hidden in the detail.
    final s = package.scope;
    if (s.provisioned && s.perUser) {
      return const StatusChip('Installed + staged', tone: ChipTone.accent);
    }
    if (s.provisioned) return const StatusChip('Staged for new users', tone: ChipTone.caution);
    if (s.perUser) return const StatusChip('Installed', tone: ChipTone.neutral);
    return const StatusChip('Not installed', tone: ChipTone.neutral);
  }
}

class _RemovalClassChip extends StatelessWidget {
  const _RemovalClassChip({required this.package});
  final AppPackage package;

  @override
  Widget build(BuildContext context) => switch (package.removalClass) {
        'protected' => const StatusChip('Protected', tone: ChipTone.danger, glyph: Glyph.shield),
        'safe' => const StatusChip('Safe to remove', tone: ChipTone.positive),
        _ => const StatusChip('Review', tone: ChipTone.caution),
      };
}

class _Detail extends StatelessWidget {
  const _Detail({required this.package, required this.onRemove});
  final AppPackage package;
  final VoidCallback onRemove;

  @override
  Widget build(BuildContext context) {
    return Container(
      width: double.infinity,
      padding: const EdgeInsets.fromLTRB(S.xl, 0, S.xl, S.xl),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          const Rule(),
          const SizedBox(height: S.xl),
          Row(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Expanded(
                flex: 3,
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    _Field('Identifier', package.familyName, mono: true),
                    _Field('Full name', package.fullName, mono: true),
                    _Field('Publisher', package.publisher),
                    _Field('Version', package.version, mono: true),
                    if (package.installPath != null) _Field('Install path', package.installPath!, mono: true),
                  ],
                ),
              ),
              const SizedBox(width: S.x3),
              Expanded(
                flex: 2,
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    _Field('Scope', package.scopeLabel),
                    if (package.scope.installedFor.isNotEmpty)
                      _Field('Installed for', package.scope.installedFor.join(', ')),
                    _Field('Source', package.catalogued ? 'In catalogue' : 'Discovered on system'),
                    _Field('Deprovisioned', package.scope.deprovisioned ? 'Yes' : 'No'),
                  ],
                ),
              ),
            ],
          ),
          if (package.removalNote != null) ...[
            const SizedBox(height: S.lg),
            Container(
              width: double.infinity,
              padding: const EdgeInsets.all(S.lg),
              decoration: BoxDecoration(
                color: C.surfaceSunken,
                borderRadius: R.control,
                border: Border(left: BorderSide(color: C.caution.withValues(alpha: 0.5), width: 2)),
              ),
              child: Text(package.removalNote!, style: T.body.copyWith(color: C.textHigh)),
            ),
          ],
          const SizedBox(height: S.xl),
          Row(
            children: [
              if (package.isProtected)
                Row(
                  children: [
                    const AppIcon(Glyph.shield, size: 15, color: C.textLow),
                    const SizedBox(width: S.md),
                    Text('Required by Windows — this app will not remove it', style: T.label),
                  ],
                )
              else
                AppButton(
                  'Remove completely',
                  glyph: Glyph.trash,
                  tone: ButtonTone.danger,
                  onPressed: onRemove,
                ),
              const Spacer(),
              _CopyIdentifier(text: package.fullName),
            ],
          ),
        ],
      ),
    );
  }
}

class _Field extends StatelessWidget {
  const _Field(this.label, this.value, {this.mono = false});
  final String label;
  final String value;
  final bool mono;

  @override
  Widget build(BuildContext context) => Padding(
        padding: const EdgeInsets.only(bottom: S.md),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Text(label.toUpperCase(), style: T.micro),
            const SizedBox(height: 2),
            SelectableText(value, style: mono ? T.monoSmall.copyWith(color: C.textHigh) : T.body.copyWith(color: C.textHigh)),
          ],
        ),
      );
}

class _CopyIdentifier extends StatefulWidget {
  const _CopyIdentifier({required this.text});
  final String text;

  @override
  State<_CopyIdentifier> createState() => _CopyIdentifierState();
}

class _CopyIdentifierState extends State<_CopyIdentifier> {
  bool _copied = false;

  @override
  Widget build(BuildContext context) => AppButton(
        _copied ? 'Copied' : 'Copy identifier',
        compact: true,
        tone: ButtonTone.ghost,
        glyph: _copied ? Glyph.check : null,
        onPressed: () async {
          await Clipboard.setData(ClipboardData(text: widget.text));
          if (!mounted) return;
          setState(() => _copied = true);
          Future.delayed(const Duration(milliseconds: 1400), () {
            if (mounted) setState(() => _copied = false);
          });
        },
      );
}
