import 'dart:math' as math;
import 'package:flutter/widgets.dart';
import 'tokens.dart';

/// Iconography, drawn rather than imported.
///
/// The brief asks for icons "consistent in weight and style". Pulling in an icon
/// font gets you consistency inside that font and a mismatch the moment you need
/// something it does not have. Every glyph here is drawn on the same 24-unit grid
/// with the same 1.6 stroke, round caps and round joins, so a new one cannot
/// drift.
enum Glyph {
  disk,
  packages,
  shred,
  chevronRight,
  chevronDown,
  arrowUp,
  close,
  check,
  alert,
  info,
  shield,
  clock,
  lock,
  refresh,
  stop,
  drive,
  folder,
  bolt,
  trash,
  user,
  layers,
}

class AppIcon extends StatelessWidget {
  const AppIcon(this.glyph, {super.key, this.size = 18, this.color, this.strokeWidth = 1.6});

  final Glyph glyph;
  final double size;
  final Color? color;
  final double strokeWidth;

  @override
  Widget build(BuildContext context) => SizedBox(
        width: size,
        height: size,
        child: CustomPaint(
          painter: _GlyphPainter(glyph, color ?? C.textMid, strokeWidth),
        ),
      );
}

class _GlyphPainter extends CustomPainter {
  _GlyphPainter(this.glyph, this.color, this.strokeWidth);

  final Glyph glyph;
  final Color color;
  final double strokeWidth;

  @override
  void paint(Canvas canvas, Size size) {
    final k = size.width / 24.0;
    final paint = Paint()
      ..color = color
      ..style = PaintingStyle.stroke
      ..strokeWidth = strokeWidth
      ..strokeCap = StrokeCap.round
      ..strokeJoin = StrokeJoin.round
      ..isAntiAlias = true;

    canvas.save();
    canvas.scale(k);

    // Stroke widths are specified in device units, so undo the grid scale on the
    // paint rather than letting a 32px icon get a fat outline.
    paint.strokeWidth = strokeWidth / k;

    switch (glyph) {
      case Glyph.disk:
        // Concentric plan rings: the survey metaphor's most literal expression.
        canvas.drawCircle(const Offset(12, 12), 8.5, paint);
        canvas.drawCircle(const Offset(12, 12), 4.5, paint);
        canvas.drawCircle(const Offset(12, 12), 1, Paint()..color = color);
      case Glyph.packages:
        _poly(canvas, paint, const [Offset(12, 3), Offset(20, 7.5), Offset(12, 12), Offset(4, 7.5)], close: true);
        _line(canvas, paint, const Offset(4, 7.5), const Offset(4, 16.5));
        _line(canvas, paint, const Offset(20, 7.5), const Offset(20, 16.5));
        _line(canvas, paint, const Offset(4, 16.5), const Offset(12, 21));
        _line(canvas, paint, const Offset(20, 16.5), const Offset(12, 21));
        _line(canvas, paint, const Offset(12, 12), const Offset(12, 21));
      case Glyph.shred:
        _line(canvas, paint, const Offset(3.5, 9.5), const Offset(20.5, 9.5));
        _poly(canvas, paint, const [Offset(6, 9.5), Offset(6, 4), Offset(18, 4), Offset(18, 9.5)]);
        for (var i = 0; i < 4; i++) {
          final x = 6.5 + i * 3.6;
          _line(canvas, paint, Offset(x, 12.5), Offset(x - 1, 20.5));
        }
      case Glyph.chevronRight:
        _poly(canvas, paint, const [Offset(9.5, 5), Offset(16, 12), Offset(9.5, 19)]);
      case Glyph.chevronDown:
        _poly(canvas, paint, const [Offset(5, 9.5), Offset(12, 16), Offset(19, 9.5)]);
      case Glyph.arrowUp:
        _line(canvas, paint, const Offset(12, 19), const Offset(12, 5));
        _poly(canvas, paint, const [Offset(6, 11), Offset(12, 5), Offset(18, 11)]);
      case Glyph.close:
        _line(canvas, paint, const Offset(6, 6), const Offset(18, 18));
        _line(canvas, paint, const Offset(18, 6), const Offset(6, 18));
      case Glyph.check:
        _poly(canvas, paint, const [Offset(5, 12.5), Offset(10, 17.5), Offset(19, 6.5)]);
      case Glyph.alert:
        _poly(canvas, paint, const [Offset(12, 3.5), Offset(21.5, 20), Offset(2.5, 20)], close: true);
        _line(canvas, paint, const Offset(12, 10), const Offset(12, 14.5));
        canvas.drawCircle(const Offset(12, 17.4), 0.9, Paint()..color = color);
      case Glyph.info:
        canvas.drawCircle(const Offset(12, 12), 8.5, paint);
        _line(canvas, paint, const Offset(12, 11), const Offset(12, 16.5));
        canvas.drawCircle(const Offset(12, 7.8), 0.9, Paint()..color = color);
      case Glyph.shield:
        _poly(canvas, paint, const [
          Offset(12, 3), Offset(19.5, 6.2), Offset(19.5, 12),
          Offset(12, 21), Offset(4.5, 12), Offset(4.5, 6.2),
        ], close: true);
        _poly(canvas, paint, const [Offset(8.8, 12), Offset(11.2, 14.5), Offset(15.4, 9.5)]);
      case Glyph.clock:
        canvas.drawCircle(const Offset(12, 12), 8.5, paint);
        _poly(canvas, paint, const [Offset(12, 7), Offset(12, 12.4), Offset(15.8, 14.6)]);
      case Glyph.lock:
        canvas.drawRRect(
            RRect.fromRectAndRadius(const Rect.fromLTWH(4.5, 10.5, 15, 9.5), const Radius.circular(2)), paint);
        _arc(canvas, paint, const Rect.fromLTWH(8, 3.5, 8, 9), math.pi, math.pi);
      case Glyph.refresh:
        _arc(canvas, paint, const Rect.fromLTWH(4, 4, 16, 16), -math.pi * 0.75, math.pi * 1.45);
        _poly(canvas, paint, const [Offset(15.5, 3.2), Offset(19.6, 5.6), Offset(15.2, 8.4)]);
      case Glyph.stop:
        canvas.drawRRect(
            RRect.fromRectAndRadius(const Rect.fromLTWH(6, 6, 12, 12), const Radius.circular(2.5)), paint);
      case Glyph.drive:
        canvas.drawRRect(
            RRect.fromRectAndRadius(const Rect.fromLTWH(3, 6.5, 18, 11), const Radius.circular(2.5)), paint);
        _line(canvas, paint, const Offset(3, 13), const Offset(21, 13));
        canvas.drawCircle(const Offset(17.4, 15.2), 1, Paint()..color = color);
      case Glyph.folder:
        _poly(canvas, paint, const [
          Offset(3.5, 19), Offset(3.5, 5.5), Offset(9.5, 5.5),
          Offset(11.5, 8.2), Offset(20.5, 8.2), Offset(20.5, 19),
        ], close: true);
      case Glyph.bolt:
        _poly(canvas, paint, const [
          Offset(13.5, 2.5), Offset(6, 13.2), Offset(11.4, 13.2),
          Offset(10.5, 21.5), Offset(18, 10.8), Offset(12.6, 10.8),
        ], close: true);
      case Glyph.trash:
        _line(canvas, paint, const Offset(4, 6.5), const Offset(20, 6.5));
        _poly(canvas, paint, const [Offset(9, 6.5), Offset(9, 3.8), Offset(15, 3.8), Offset(15, 6.5)]);
        _poly(canvas, paint, const [Offset(6, 6.5), Offset(7.2, 20.5), Offset(16.8, 20.5), Offset(18, 6.5)]);
      case Glyph.user:
        canvas.drawCircle(const Offset(12, 8.5), 4, paint);
        _arc(canvas, paint, const Rect.fromLTWH(4, 12.5, 16, 16), math.pi, math.pi);
      case Glyph.layers:
        _poly(canvas, paint, const [Offset(12, 3.5), Offset(20.5, 8), Offset(12, 12.5), Offset(3.5, 8)], close: true);
        _poly(canvas, paint, const [Offset(3.5, 12.5), Offset(12, 17), Offset(20.5, 12.5)]);
        _poly(canvas, paint, const [Offset(3.5, 16.5), Offset(12, 21), Offset(20.5, 16.5)]);
    }

    canvas.restore();
  }

  static void _line(Canvas c, Paint p, Offset a, Offset b) => c.drawLine(a, b, p);

  static void _poly(Canvas c, Paint p, List<Offset> points, {bool close = false}) {
    final path = Path()..moveTo(points.first.dx, points.first.dy);
    for (final pt in points.skip(1)) {
      path.lineTo(pt.dx, pt.dy);
    }
    if (close) path.close();
    c.drawPath(path, p);
  }

  static void _arc(Canvas c, Paint p, Rect rect, double start, double sweep) =>
      c.drawArc(rect, start, sweep, false, p);

  @override
  bool shouldRepaint(_GlyphPainter old) =>
      old.glyph != glyph || old.color != color || old.strokeWidth != strokeWidth;
}
