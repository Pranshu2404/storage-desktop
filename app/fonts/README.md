# Fonts (optional)

The app is designed around two OFL-licensed families:

- **Inter** — for everything read as language.
- **IBM Plex Mono** — for everything read as a measurement (byte counts, sizes,
  elapsed times, PIDs, percentages).

These are **not bundled** in the repo, so a clean checkout builds and runs without
them, falling back to Segoe UI Variable + Cascadia Mono on Windows (both native,
both keep tabular alignment). The design holds either way.

## To use the intended faces

1. Download the static TTFs and drop them here with these exact names:

   ```
   Inter-Regular.ttf
   Inter-Medium.ttf
   Inter-SemiBold.ttf
   IBMPlexMono-Regular.ttf
   IBMPlexMono-Medium.ttf
   ```

   - Inter: https://github.com/rsms/inter/releases (Open Font License)
   - IBM Plex Mono: https://github.com/IBM/plex/releases (Open Font License)

2. Uncomment the `fonts:` block in `../pubspec.yaml`.
3. `flutter pub get` and rebuild.

The family names in `pubspec.yaml` already match `lib/design/tokens.dart`
(`Inter`, `PlexMono`), so no code change is required.
