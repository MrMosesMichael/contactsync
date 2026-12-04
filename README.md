# ContactSync

A small Windows tray app that syncs the contacts in a Microsoft 365 (Outlook) mailbox with a personal Google
account, so they show up on a phone that syncs with Google. Home page and privacy policy:
https://mrmosesmichael.github.io/contactsync-site/

- **You choose the direction** (Settings → How to sync):
  - **Outlook → Gmail** (the default). Outlook is the master copy and is never changed. Contacts that exist only
    in Gmail are left alone.
  - **Gmail → Outlook.** Gmail is the master copy. Outlook contacts that didn't come from Gmail are left alone.
  - **Both ways.** Edits on either side are copied to the other; when the same detail changed on both sides,
    Outlook's version, Gmail's version or the most recent edit wins (your choice). Deletions go both ways too.
- **You choose which contacts.** All of them, or only some Outlook folders/categories and only Gmail contacts with
  a chosen label. A contact that leaves the scope just stops syncing; nothing is deleted.
- **Duplicates are reviewed, not guessed.** Contacts that look like the same person on both sides are shown side by
  side: keep Outlook's details, Gmail's, or combine both.
- **Runs on your PC.** Contacts go straight from Microsoft to Google; nothing passes through any other server.
- **Looks after itself.** Syncs every 30 minutes, holds back unusually large deletions for review, backs up
  contacts before changing them (Outlook deletions also go to Deleted Items), asks you to reconnect when a
  sign-in expires, and updates itself (switchable in Settings). Changing how to sync shows a preview to approve
  before anything changes.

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
copies with automatic updates on pick it up within a few hours. A tag `vX.Y.Z-beta.N` publishes a pre-release on
a separate `beta` channel that installed stable copies never update to; install it from its release page.

CLI (admin/testing): `contactsync-cli configure --direction TwoWay --conflicts NewestWins --gmail-label "Sync"
--outlook-folders "Clients,Family" --outlook-categories VIP`, then `contactsync-cli sync` to preview and
`sync --apply --approve-first-sync` to approve.
