import 'dart:math' as math;
import 'package:flutter/widgets.dart';
import 'package:flutter/services.dart';

import '../design/tokens.dart';
import '../ipc/protocol.dart';

/// Squarified treemap, rendered by hand.
///
/// No charting library, per the brief -- and none would have fitted anyway.
/// Charting packages want the whole dataset up front, which is exactly what the
/// paging requirement forbids: this widget is handed one level at a time, and it
/// re-lays out on every progress tick while the scan is still running.
///
/// The layout is Bruls, Huizing and van Wijk's squarified algorithm: lay tiles in
/// rows along the shorter axis, extending a row while doing so improves its worst
/// aspect ratio, and starting a new row when it does not. Naive slice-and-dice
/// produces slivers at depth, which is precisely why the anti-reference tools are
/// unreadable.
class TreemapTile {
  TreemapTile(this.node, this.rect);
  final Node node;
  final Rect rect;
}

List<TreemapTile> layoutTreemap(List<Node> nodes, Rect bounds) {
  final sized = nodes.where((n) => n.allocBytes > 0).toList()
    ..sort((a, b) => b.allocBytes.compareTo(a.allocBytes));
  if (sized.isEmpty || bounds.width <= 0 || bounds.height <= 0) return const [];

  final total = sized.fold<double>(0, (sum, n) => sum + n.allocBytes);
  if (total <= 0) return const [];

  final scale = (bounds.width * bounds.height) / total;
  final areas = sized.map((n) => n.allocBytes * scale).toList();

  final tiles = <TreemapTile>[];
  var free = bounds;
  var index = 0;

  while (index < sized.length) {
    final shorter = math.min(free.width, free.height);
    if (shorter <= 0.5) break;

    // Grow the row while the worst aspect ratio keeps improving.
    final row = <int>[index];
    var rowArea = areas[index];
    var worst = _worstRatio(areas, row, rowArea, shorter);

    var next = index + 1;
    while (next < sized.length) {
      final candidateArea = rowArea + areas[next];
      final candidate = _worstRatio(areas, [...row, next], candidateArea, shorter);
      if (candidate > worst) break;
      row.add(next);
      rowArea = candidateArea;
      worst = candidate;
      next++;
    }

    final thickness = shorter == 0 ? 0.0 : rowArea / shorter;

    var offset = 0.0;
    for (final i in row) {
      final fraction = rowArea <= 0 ? 0.0 : areas[i] / rowArea;
      final extent = shorter * fraction;

      final rect = free.width < free.height
          ? Rect.fromLTWH(free.left + offset, free.top, extent, thickness)
          : Rect.fromLTWH(free.left, free.top + offset, thickness, extent);

      tiles.add(TreemapTile(sized[i], rect));
      offset += extent;
    }

    free = free.width < free.height
        ? Rect.fromLTRB(free.left, free.top + thickness, free.right, free.bottom)
        : Rect.fromLTRB(free.left + thickness, free.top, free.right, free.bottom);

    index = next;
  }

  return tiles;
}

double _worstRatio(List<double> areas, List<int> row, double rowArea, double shorter) {
  if (rowArea <= 0 || shorter <= 0) return double.infinity;
  final thickness = rowArea / shorter;
  var worst = 0.0;
  for (final i in row) {
    final extent = shorter * (areas[i] / rowArea);
    if (extent <= 0 || thickness <= 0) return double.infinity;
    worst = math.max(worst, math.max(thickness / extent, extent / thickness));
  }
  return worst;
}

// ---------------------------------------------------------------------------

class Treemap extends StatefulWidget {
  const Treemap({
    super.key,
    required this.nodes,
    required this.onDrill,
    required this.onHover,
    this.hovered,
    this.live = false,
  });

  final List<Node> nodes;
  final ValueChanged<Node> onDrill;
  final ValueChanged<Node?> onHover;
  final Node? hovered;

  /// True while a scan is still filling in. Tiles animate to their new size
  /// rather than jumping, which is what makes a growing treemap legible.
  final bool live;

  @override
  State<Treemap> createState() => _TreemapState();
}

class _TreemapState extends State<Treemap> with SingleTickerProviderStateMixin {
  late final AnimationController _drill =
      AnimationController(vsync: this, duration: M.drill);

  List<TreemapTile> _tiles = const [];
  Map<int, Rect> _previous = const {};
  Rect? _zoomFrom;
  int _focusIndex = -1;

  @override
  void dispose() {
    _drill.dispose();
    super.dispose();
  }

  void _relayout(Size size) {
    final bounds = Offset.zero & size;
    final next = layoutTreemap(widget.nodes, bounds);
    _previous = {for (final t in _tiles) t.node.id: t.rect};
    _tiles = next;
  }

  void _beginDrill(TreemapTile tile) {
    // The drill reads as the selected tile expanding to fill the frame. A cut
    // would leave the user re-orienting from scratch at every level.
    _zoomFrom = tile.rect;
    _drill.forward(from: 0).then((_) {
      if (mounted) setState(() => _zoomFrom = null);
    });
    widget.onDrill(tile.node);
  }

  @override
  Widget build(BuildContext context) {
    final reduceMotion = MediaQuery.maybeDisableAnimationsOf(context) == true;

    return LayoutBuilder(
      builder: (context, constraints) {
        final size = Size(constraints.maxWidth, constraints.maxHeight);
        _relayout(size);

        return Focus(
          onKeyEvent: _onKey,
          child: MouseRegion(
            onExit: (_) => widget.onHover(null),
            onHover: (event) {
              final tile = _hitTest(event.localPosition);
              widget.onHover(tile?.node);
            },
            child: GestureDetector(
              onTapUp: (details) {
                final tile = _hitTest(details.localPosition);
                if (tile != null && tile.node.isDirectory && !tile.node.synthetic) {
                  _beginDrill(tile);
                }
              },
              child: AnimatedBuilder(
                animation: _drill,
                builder: (context, _) => CustomPaint(
                  size: size,
                  isComplex: true,
                  willChange: widget.live,
                  painter: _TreemapPainter(
                    tiles: _tiles,
                    previous: reduceMotion || !widget.live ? const {} : _previous,
                    hoveredId: widget.hovered?.id,
                    focusIndex: _focusIndex,
                    zoomFrom: reduceMotion ? null : _zoomFrom,
                    zoomT: _drill.value,
                    textDirection: Directionality.of(context),
                  ),
                ),
              ),
            ),
          ),
        );
      },
    );
  }

  TreemapTile? _hitTest(Offset position) {
    // Reverse order: later tiles are drawn on top.
    for (var i = _tiles.length - 1; i >= 0; i--) {
      if (_tiles[i].rect.contains(position)) return _tiles[i];
    }
    return null;
  }

  /// Keyboard parity: a treemap that only responds to a mouse is not finished.
  KeyEventResult _onKey(FocusNode node, KeyEvent event) {
    if (event is! KeyDownEvent && event is! KeyRepeatEvent) return KeyEventResult.ignored;
    if (_tiles.isEmpty) return KeyEventResult.ignored;

    switch (event.logicalKey) {
      case LogicalKeyboardKey.arrowRight:
      case LogicalKeyboardKey.arrowDown:
        setState(() => _focusIndex = (_focusIndex + 1).clamp(0, _tiles.length - 1));
        widget.onHover(_tiles[_focusIndex].node);
        return KeyEventResult.handled;

      case LogicalKeyboardKey.arrowLeft:
      case LogicalKeyboardKey.arrowUp:
        setState(() => _focusIndex = (_focusIndex - 1).clamp(0, _tiles.length - 1));
        widget.onHover(_tiles[_focusIndex].node);
        return KeyEventResult.handled;

      case LogicalKeyboardKey.enter:
      case LogicalKeyboardKey.space:
        if (_focusIndex >= 0) {
          final tile = _tiles[_focusIndex];
          if (tile.node.isDirectory && !tile.node.synthetic) _beginDrill(tile);
        }
        return KeyEventResult.handled;
    }
    return KeyEventResult.ignored;
  }
}

class _TreemapPainter extends CustomPainter {
  _TreemapPainter({
    required this.tiles,
    required this.previous,
    required this.hoveredId,
    required this.focusIndex,
    required this.zoomFrom,
    required this.zoomT,
    required this.textDirection,
  });

  final List<TreemapTile> tiles;
  final Map<int, Rect> previous;
  final int? hoveredId;
  final int focusIndex;
  final Rect? zoomFrom;
  final double zoomT;
  final TextDirection textDirection;

  static const _gap = 1.5;
  static const _minLabelWidth = 56.0;
  static const _minLabelHeight = 26.0;

  @override
  void paint(Canvas canvas, Size size) {
    canvas.drawRect(Offset.zero & size, Paint()..color = C.surfaceSunken);

    if (zoomFrom != null && zoomT < 1) {
      // The expanding frame: the outgoing level scales up out of the way while
      // the incoming one settles in.
      final t = M.emphasised.transform(zoomT);
      final scaleX = size.width / math.max(1, zoomFrom!.width);
      final scaleY = size.height / math.max(1, zoomFrom!.height);
      canvas.save();
      canvas.translate(
        -zoomFrom!.left * (1 + (scaleX - 1) * t) * t,
        -zoomFrom!.top * (1 + (scaleY - 1) * t) * t,
      );
      canvas.scale(1 + (scaleX - 1) * t * 0.06, 1 + (scaleY - 1) * t * 0.06);
    }

    for (var i = 0; i < tiles.length; i++) {
      final tile = tiles[i];
      final target = tile.rect;

      // Progressive fill: interpolate from where this node was on the previous
      // frame so tiles grow rather than teleport as the scan discovers bytes.
      final from = previous[tile.node.id];
      final rect = from == null ? target : Rect.lerp(from, target, 0.35)!;

      final inset = Rect.fromLTWH(
        rect.left + _gap / 2,
        rect.top + _gap / 2,
        math.max(0, rect.width - _gap),
        math.max(0, rect.height - _gap),
      );
      if (inset.width <= 0.6 || inset.height <= 0.6) continue;

      final base = C.strataFor(tile.node.category);
      final hovered = hoveredId != null && tile.node.id == hoveredId;
      final focused = i == focusIndex;

      final body = Paint()
        ..color = tile.node.synthetic
            ? base.withValues(alpha: 0.5)
            : base.withValues(alpha: hovered ? 0.95 : 0.72);

      final radius = math.min(3.0, math.min(inset.width, inset.height) / 4);
      final rrect = RRect.fromRectAndRadius(inset, Radius.circular(radius));
      canvas.drawRRect(rrect, body);

      // Directories get a hairline top edge -- a plan-drawing convention that
      // separates a container from a leaf without adding a second colour axis.
      if (tile.node.isDirectory && inset.height > 6) {
        canvas.drawLine(
          Offset(inset.left + 1, inset.top + 0.75),
          Offset(inset.right - 1, inset.top + 0.75),
          Paint()
            ..color = const Color(0x33FFFFFF)
            ..strokeWidth = 1,
        );
      }

      if (hovered || focused) {
        canvas.drawRRect(
          rrect.deflate(0.5),
          Paint()
            ..style = PaintingStyle.stroke
            ..strokeWidth = focused ? 2 : 1.5
            ..color = C.accent,
        );
      }

      if (tile.node.denied) _hatch(canvas, inset);

      if (inset.width >= _minLabelWidth && inset.height >= _minLabelHeight) {
        _label(canvas, inset, tile.node);
      }
    }

    if (zoomFrom != null && zoomT < 1) canvas.restore();
  }

  /// Denied directories are drawn, not hidden. A blank space where a folder
  /// should be is worse than a marked one, because the total will not add up and
  /// the user has no way to know why.
  void _hatch(Canvas canvas, Rect rect) {
    canvas.save();
    canvas.clipRect(rect);
    final paint = Paint()
      ..color = const Color(0x22000000)
      ..strokeWidth = 1;
    for (var x = rect.left - rect.height; x < rect.right; x += 6) {
      canvas.drawLine(Offset(x, rect.bottom), Offset(x + rect.height, rect.top), paint);
    }
    canvas.restore();
  }

  void _label(Canvas canvas, Rect rect, Node node) {
    final name = TextPainter(
      text: TextSpan(
        text: node.name,
        style: T.label.copyWith(
          color: const Color(0xFF0C1113),
          fontWeight: FontWeight.w600,
          height: 1.2,
        ),
      ),
      textDirection: textDirection,
      maxLines: 1,
      ellipsis: '…',
    )..layout(maxWidth: rect.width - 12);

    final size = TextPainter(
      text: TextSpan(
        text: formatBytes(node.allocBytes),
        style: T.monoSmall.copyWith(color: const Color(0xCC0C1113), height: 1.2),
      ),
      textDirection: textDirection,
      maxLines: 1,
    )..layout(maxWidth: rect.width - 12);

    name.paint(canvas, Offset(rect.left + 6, rect.top + 5));
    if (rect.height >= 40) {
      size.paint(canvas, Offset(rect.left + 6, rect.top + 5 + name.height + 2));
    }
  }

  @override
  bool shouldRepaint(_TreemapPainter old) => true;
}
