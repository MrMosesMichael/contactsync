#!/usr/bin/env bash
# Builds the Windows installer and update packages with Velopack, from any OS.
#
#   build/pack-windows.sh <version> [update-feed]
#
#   version      e.g. 0.2.0 (SemVer; each release must be higher than the last)
#   update-feed  where the installed app looks for updates. Default: the UpdateFeedUrl in Directory.Build.props.
#                For VM testing use the shared folder, e.g. 'Z:\releases'.
#
# Output (artifacts/releases):
#   ContactSyncApp-win-Setup.exe     the installer to give to the user
#   ContactSyncApp-win-Portable.zip  runs without installing
#   *.nupkg + releases.win.json   the update feed (upload all of it, or point update-feed at this folder)
# Earlier releases already in artifacts/releases are kept, so delta updates can be generated.
# The pack ID is ContactSyncApp, not ContactSync: Velopack installs to %LOCALAPPDATA%\<packId> and deletes that
# folder on uninstall, and %LOCALAPPDATA%\ContactSync holds the user's settings, sign-ins and backups.
set -euo pipefail
cd "$(dirname "$0")/.."

version=${1:?usage: build/pack-windows.sh <version> [update-feed]}
feed=${2:-}
publish=artifacts/publish-win
releases=artifacts/releases

feed_args=()
[[ -n "$feed" ]] && feed_args=("-p:UpdateFeedUrl=$feed")

rm -rf "$publish"
# A normal folder publish (not single-file): Velopack diffs the files between versions for small updates.
dotnet publish src/ContactSync.Tray -c Release -r win-x64 --self-contained \
  -p:EnableWindowsTargeting=true -p:Version="$version" "${feed_args[@]}" -o "$publish"

dotnet tool restore >/dev/null
# vpk runs on .NET 10; allow a newer runtime on dev machines that only have that.
DOTNET_ROLL_FORWARD=Major dotnet vpk "[win]" pack \
  --packId ContactSyncApp \
  --packTitle ContactSync \
  --packAuthors ContactSync \
  --packVersion "$version" \
  --runtime win-x64 \
  --packDir "$publish" \
  --mainExe ContactSync.exe \
  --icon build/ContactSync.ico \
  --outputDir "$releases"

ls -lh "$releases"
