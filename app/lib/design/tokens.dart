import 'package:flutter/widgets.dart';

/// ---------------------------------------------------------------------------
/// DESIGN SYSTEM
///
/// Direction: a surveying instrument, not a cleaner.
///
/// The reference products were studied and deliberately not copied. CleanMyMac's
/// metaphor is hygiene, which leads to sparkles and reassurance; this app does
/// irreversible things to someone's machine, and the feeling it should produce is
/// "measured and accounted for", not "sparkling". So the vernacular is drawn from
/// survey and cartography: cool slate ground, hairline rules, muted strata
/// colours, brass as the single instrument accent, and every measured quantity
/// set in tabular mono so columns of numbers align to the digit.
///
/// The one bold move is the treemap: a plan drawing with a live readout strip,
/// where drilling in expands the selected tile to fill the frame rather than
/// cutting. Everything else is kept quiet so that lands.
/// ---------------------------------------------------------------------------

abstract final class C {
  // Ground and surfaces. Not black -- a cool slate that reads as paper stock
  // under low light, which keeps the muted strata colours legible.
  static const ground = Color(0xFF0E1315);
  static const surface = Color(0xFF151B1E);
  static const surfaceHigh = Color(0xFF1C2428);
  static const surfaceSunken = Color(0xFF0A0E10);

  static const line = Color(0xFF263036);
  static const lineSoft = Color(0xFF1B2327);
  static const lineStrong = Color(0xFF37454C);

  static const textHigh = Color(0xFFE8EDEE);
  static const textMid = Color(0xFF9DAAAF);
  static const textLow = Color(0xFF66757B);
  static const textFaint = Color(0xFF445157);

  /// Brass. The instrument accent. Used for the current selection, the active
  /// measurement, and nothing else -- if it appears twice on a screen, one of
  /// them is wrong.
  static const accent = Color(0xFFE0B341);
  static const accentSoft = Color(0x22E0B341);
  static const accentLine = Color(0x55E0B341);

  static const positive = Color(0xFF6FBF9B);
  static const caution = Color(0xFFE08A4A);
  static const danger = Color(0xFFE2604F);
  static const dangerSoft = Color(0x1FE2604F);

  /// Treemap strata. Deliberately desaturated: a saturated palette at a thousand
  /// tiles is noise, and the anti-reference tools are unreadable for exactly that
  /// reason. Hue carries the category; the brass outline carries the selection.
  static const strata = <String, Color>{
    'folder': Color(0xFF3E5C66),
    'image': Color(0xFF7E9AA6),
    'video': Color(0xFF8C7FA6),
    'audio': Color(0xFF6E9C8B),
    'document': Color(0xFFB0A377),
    'archive': Color(0xFFA6826B),
    'binary': Color(0xFF5C6E85),
    'code': Color(0xFF7BA3A8),
    'vm': Color(0xFF9A6E7E),
    'temp': Color(0xFF6B6B6B),
    'aggregate': Color(0xFF2C383D),
    'other': Color(0xFF4A585E),
  };

  static Color strataFor(String category) => strata[category] ?? strata['other']!;

  /// Package category tints, used only for the monogram tile when a real icon
  /// cannot be read from %ProgramFiles%\WindowsApps.
  static const packageTint = <String, Color>{
    'game': Color(0xFF8C7FA6),
    'media': Color(0xFF6E9C8B),
    'news': Color(0xFFB0A377),
    'utility': Color(0xFF7BA3A8),
    'communication': Color(0xFF7E9AA6),
    'developer': Color(0xFF5C6E85),
    'system': Color(0xFF9A6E7E),
    'other': Color(0xFF4A585E),
  };
}

/// Spacing derived from a 4pt base with a deliberate jump at 24 to separate
/// intra-component from inter-component rhythm.
abstract final class S {
  static const xxs = 2.0;
  static const xs = 4.0;
  static const sm = 6.0;
  static const md = 8.0;
  static const lg = 12.0;
  static const xl = 16.0;
  static const xxl = 20.0;
  static const x3 = 24.0;
  static const x4 = 32.0;
  static const x5 = 40.0;
  static const x6 = 56.0;
  static const x7 = 72.0;
}

abstract final class R {
  static const chip = BorderRadius.all(Radius.circular(4));
  static const control = BorderRadius.all(Radius.circular(8));
  static const card = BorderRadius.all(Radius.circular(12));
  static const sheet = BorderRadius.all(Radius.circular(16));
}

/// Type. Two roles, strictly separated:
///   Inter    -- everything a person reads as language
///   PlexMono -- everything a person reads as a measurement
///
/// The split is not decorative. Sizes, byte counts, elapsed times, PIDs, pass
/// counters and percentages are quantities produced by an instrument, and setting
/// them in tabular mono means a column of them aligns to the digit without a
/// single alignment hack.
abstract final class T {
  static const _ui = 'Inter';
  static const _mono = 'PlexMono';
  static const _figures = <FontFeature>[FontFeature.tabularFigures()];

  // Windows-native fallbacks. If Inter / IBM Plex Mono are not bundled (they are
  // not, in a clean checkout), the family names above do not resolve and Flutter
  // uses these instead -- Segoe UI Variable for language, Cascadia/Consolas for
  // measurement -- so the app still looks deliberate rather than defaulting to
  // Roboto. Drop the two families into app/fonts/ and uncomment the block in
  // pubspec.yaml to switch to the intended type. Both fallbacks are monospaced
  // where it matters, so tabular alignment holds either way.
  static const _uiFallback = <String>['Segoe UI Variable', 'Segoe UI'];
  static const _monoFallback = <String>['Cascadia Mono', 'Consolas', 'monospace'];

  static const display = TextStyle(
      fontFamily: _ui, fontFamilyFallback: _uiFallback,
      fontSize: 27, height: 1.24, fontWeight: FontWeight.w600, letterSpacing: -0.4, color: C.textHigh);

  static const title = TextStyle(
      fontFamily: _ui, fontFamilyFallback: _uiFallback,
      fontSize: 19, height: 1.32, fontWeight: FontWeight.w600, letterSpacing: -0.25, color: C.textHigh);

  static const heading = TextStyle(
      fontFamily: _ui, fontFamilyFallback: _uiFallback,
      fontSize: 15, height: 1.36, fontWeight: FontWeight.w600, letterSpacing: -0.1, color: C.textHigh);

  static const body = TextStyle(
      fontFamily: _ui, fontFamilyFallback: _uiFallback,
      fontSize: 13.5, height: 1.5, fontWeight: FontWeight.w400, color: C.textMid);

  static const bodyHigh = TextStyle(
      fontFamily: _ui, fontFamilyFallback: _uiFallback,
      fontSize: 13.5, height: 1.5, fontWeight: FontWeight.w400, color: C.textHigh);

  static const label = TextStyle(
      fontFamily: _ui, fontFamilyFallback: _uiFallback,
      fontSize: 12, height: 1.34, fontWeight: FontWeight.w500, letterSpacing: 0.1, color: C.textMid);

  /// Eyebrow. Used for section provenance, never for emphasis.
  static const micro = TextStyle(
      fontFamily: _ui, fontFamilyFallback: _uiFallback,
      fontSize: 10.5, height: 1.3, fontWeight: FontWeight.w500, letterSpacing: 0.7, color: C.textLow);

  static const mono = TextStyle(
      fontFamily: _mono, fontFamilyFallback: _monoFallback,
      fontSize: 12.5, height: 1.4, fontWeight: FontWeight.w400, color: C.textHigh, fontFeatures: _figures);

  static const monoSmall = TextStyle(
      fontFamily: _mono, fontFamilyFallback: _monoFallback,
      fontSize: 11, height: 1.4, fontWeight: FontWeight.w400, color: C.textMid, fontFeatures: _figures);

  static const monoLarge = TextStyle(
      fontFamily: _mono, fontFamilyFallback: _monoFallback,
      fontSize: 22, height: 1.2, fontWeight: FontWeight.w500, color: C.textHigh,
      fontFeatures: _figures, letterSpacing: -0.5);
}

/// Motion. Durations are named for what they do, so a call site cannot pick a
/// number that means nothing.
abstract final class M {
  /// Hover, press, chip state. Below ~150ms reads as instant but still smooths.
  static const micro = Duration(milliseconds: 140);

  /// Panels, sheets, page transitions.
  static const surface = Duration(milliseconds: 260);

  /// The treemap drill. Long enough to follow a tile expanding into the frame,
  /// short enough not to feel like waiting.
  static const drill = Duration(milliseconds: 420);

  /// Tile size changes during progressive scan rendering.
  static const settle = Duration(milliseconds: 320);

  static const enter = Cubic(0.2, 0, 0, 1);
  static const exit = Cubic(0.4, 0, 1, 1);
  static const emphasised = Cubic(0.2, 0, 0, 1);

  /// Honours the OS "show animations" setting. Every animated widget in the app
  /// routes its duration through this.
  static Duration of(BuildContext context, Duration d) =>
      MediaQuery.maybeDisableAnimationsOf(context) == true ? Duration.zero : d;
}

/// Byte formatting. One implementation, used everywhere, so 1.4 GB never appears
/// as 1.40 GB two panels over.
String formatBytes(num bytes, {bool precise = false}) {
  if (bytes <= 0) return '0 B';
  const units = ['B', 'KB', 'MB', 'GB', 'TB', 'PB'];
  var value = bytes.toDouble();
  var unit = 0;
  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024;
    unit++;
  }
  if (unit == 0) return '${value.round()} B';
  final digits = precise ? 2 : (value >= 100 ? 0 : (value >= 10 ? 1 : 2));
  return '${value.toStringAsFixed(digits)} ${units[unit]}';
}

String formatCount(num n) {
  final s = n.round().toString();
  final buffer = StringBuffer();
  for (var i = 0; i < s.length; i++) {
    if (i > 0 && (s.length - i) % 3 == 0) buffer.write(',');
    buffer.write(s[i]);
  }
  return buffer.toString();
}

/// Elapsed time in the app's voice: never "00:01:34", which is a stopwatch face
/// and reads as a countdown the user cannot influence.
String formatElapsed(int ms) {
  final s = ms ~/ 1000;
  if (s < 60) return '${s}s';
  final m = s ~/ 60;
  if (m < 60) return '${m}m ${s % 60}s';
  return '${m ~/ 60}h ${m % 60}m';
}
