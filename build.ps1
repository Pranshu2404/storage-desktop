<#
  build.ps1 — build the engine and the app from a clean checkout, and place the
  engine binary where the app expects it.

  Run from the repo root in a Developer PowerShell (so MSVC + CMake are on PATH):
      .\build.ps1
#>

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot

Write-Host "==> Building engine (NativeAOT, win-x64)…" -ForegroundColor Cyan
Push-Location "$root\engine"
dotnet publish -c Release -r win-x64
Pop-Location

$enginePublish = "$root\engine\bin\Release\net8.0-windows\win-x64\publish"
if (-not (Test-Path "$enginePublish\m2m-engine.exe")) {
    throw "Engine publish did not produce m2m-engine.exe at $enginePublish"
}

Write-Host "==> Preparing Flutter Windows runner…" -ForegroundColor Cyan
Push-Location "$root\app"

if (-not (Test-Path "$root\app\windows\flutter")) {
    # Scaffold the standard runner. Our hand-authored runner.exe.manifest is kept
    # by flutter create (it does not overwrite existing files); it is re-checked
    # below regardless.
    flutter create --platforms=windows .
}

# Guard the compliance-critical manifest properties.
$manifest = "$root\app\windows\runner\runner.exe.manifest"
$content = Get-Content $manifest -Raw
if ($content -notmatch 'asInvoker') {
    throw "runner.exe.manifest must request asInvoker — refusing to build a UI that elevates at launch."
}
if ($content -notmatch 'PerMonitorV2') {
    Write-Warning "runner.exe.manifest is missing PerMonitorV2 DPI awareness; scaling may be blurry."
}

flutter pub get

Write-Host "==> Placing engine beside the app…" -ForegroundColor Cyan
$dest = "$root\app\build\windows\x64\runner\Release\engine"
New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item "$enginePublish\*" $dest -Recurse -Force

Write-Host "==> Building app (release)…" -ForegroundColor Cyan
flutter build windows --release

# flutter build regenerates the Release folder; ensure the engine is present after.
New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item "$enginePublish\*" $dest -Recurse -Force
Pop-Location

Write-Host "`nDone. Run:" -ForegroundColor Green
Write-Host "  $root\app\build\windows\x64\runner\Release\  (the .exe there)"
