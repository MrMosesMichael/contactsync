# ContactSync

A small Windows tray app that copies the contacts in a Microsoft 365 (Outlook) mailbox to a personal Google
account, so they show up on a phone that syncs with Google. Home page and privacy policy:
https://mrmosesmichael.github.io/contactsync-site/

- **One way, Outlook → Gmail.** Outlook stays the master copy. Contacts that exist only in Gmail are never
  changed or deleted, unless you choose to merge one into its Outlook twin in the duplicate review.
- **Runs on your PC.** Contacts go straight from Microsoft to Google; nothing passes through any other server.
- **Looks after itself.** Syncs every 30 minutes, holds back unusually large deletions for review, backs up
  Gmail contacts before changing them, asks you to reconnect when a sign-in expires, and updates itself
  (switchable in Settings).

## Install

Download `ContactSyncApp-win-Setup.exe` from the [latest release](../../releases/latest) and run it. No admin
rights are needed. It needs a Microsoft Entra app registration in the Microsoft 365 tenant and a Google OAuth
"Desktop app" client, entered once on the Advanced tab.

## Build

Requires the .NET 11 SDK (the app targets .NET 10).

```sh
dotnet test                                  # Core logic runs on macOS/Linux too
build/publish-windows.sh                     # single-file exes in artifacts/win-x64
build/pack-windows.sh 0.2.0 [update-feed]    # installer + update packages in artifacts/releases
```

Releases: push a tag `vX.Y.Z`; `.github/workflows/release.yml` tests, packages and publishes it, and installed
copies with automatic updates on pick it up within a few hours.
