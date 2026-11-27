#!/usr/bin/env bash
# Cross-publishes the Windows build from any OS into artifacts/win-x64:
#   ContactSync.exe      tray app (what the end user runs)
#   contactsync-cli.exe  admin/developer CLI
# Each is published to its own folder first: publishing both into one folder makes the
# second publish clean up the first one's exe.
set -euo pipefail
cd "$(dirname "$0")/.."
out=artifacts/win-x64
staging=artifacts/staging
rm -rf "$out" "$staging"
mkdir -p "$out"
common=(-c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableWindowsTargeting=true -p:DebugType=embedded)
dotnet publish src/ContactSync.Tray "${common[@]}" -o "$staging/tray"
dotnet publish src/ContactSync.Cli "${common[@]}" -o "$staging/cli"
cp "$staging/tray/ContactSync.exe" "$staging/cli/contactsync-cli.exe" "$out/"
rm -rf "$staging"
ls -lh "$out"
