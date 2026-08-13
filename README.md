<div align="center">
  <img src="plugin/com.manankakkar.free-teams-controls.sdPlugin/assets/plugin@2x.png" width="144" alt="StreamDeckTeams icon">

# StreamDeckTeams

**Free Microsoft Teams meeting controls for Elgato Stream Deck on Windows.**

[![Latest release](https://img.shields.io/github/v/release/kmanan/StreamDeckTeams?display_name=tag&sort=semver)](https://github.com/kmanan/StreamDeckTeams/releases/latest)
[![Build](https://github.com/kmanan/StreamDeckTeams/actions/workflows/build.yml/badge.svg)](https://github.com/kmanan/StreamDeckTeams/actions/workflows/build.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

</div>

Microsoft retired the third-party API used by the original Teams Stream Deck plugin, leaving existing buttons locked and unusable. StreamDeckTeams restores the useful meeting controls without that API, a cloud service, an account, or a subscription.

## Controls

- Mute or unmute
- Turn camera on or off
- Leave the call
- Raise or lower your hand
- Toggle background blur
- Send Like, Love, Applause, Laugh, and Wow reactions
- Show live mute and camera state on the Stream Deck keys

## Install

Requirements: Windows 10 or 11, Microsoft Teams desktop, and Stream Deck 6.6 or newer. The release includes its runtime; a separate .NET installation is not required.

1. Open the [latest release](https://github.com/kmanan/StreamDeckTeams/releases/latest).
2. Download the `StreamDeckTeams-*.streamDeckPlugin` file from **Assets**.
3. Double-click the downloaded file and approve the installation in Stream Deck.
4. In the Stream Deck app, expand **Free Teams Controls** and drag the actions onto your keys.
5. Join a Teams call and press a key. There is no pairing code or Teams API setting.

Updating is the same process: install the newer `.streamDeckPlugin` file over the existing version. Your key layout remains in place.

## How it works

The plugin runs entirely on your PC. It finds the active Teams call through Windows UI Automation, invokes the accessible meeting controls directly, and uses Microsoft's documented Teams keyboard shortcuts as a fallback for core actions. It does not read chat content, capture audio or video, collect telemetry, or send data to a server.

This is intentionally different from the retired official integration: it does **not** use Microsoft's discontinued third-party meeting-control API.

## Troubleshooting

If a key does nothing:

1. Confirm you are in a call in the Microsoft Teams **desktop** app, not Teams in a browser.
2. Leave the call controls unobstructed and try the key again.
3. In Teams, open **Settings → Keyboard shortcuts** and allow shortcuts from other apps. This only affects the fallback path.
4. Run Teams and Stream Deck at the same privilege level. Usually neither app should be run as administrator.
5. Quit and reopen both Teams and Stream Deck after an update.

Logs are written under `%APPDATA%\Elgato\StreamDeck\logs\` with the plugin UUID `com.manankakkar.free-teams-controls`.

Current limitations:

- Windows only.
- The Teams accessibility labels are currently matched in English.
- Reactions and background blur depend on the accessible controls exposed by the installed Teams build.
- Teams UI changes can require a plugin update. Please [open an issue](https://github.com/kmanan/StreamDeckTeams/issues) with your Teams and Stream Deck versions if something breaks.

## Build from source

Requirements: .NET 8 SDK, Node.js 20 or newer, and PowerShell.

```powershell
git clone https://github.com/kmanan/StreamDeckTeams.git
cd StreamDeckTeams
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1
```

The installer is created in `artifacts`. To link the development build into Stream Deck instead, install the [Stream Deck CLI](https://docs.elgato.com/streamdeck/cli/intro/) and run:

```powershell
streamdeck link .\plugin\com.manankakkar.free-teams-controls.sdPlugin
streamdeck restart com.manankakkar.free-teams-controls
```

## Why this project exists

Elgato states that its Microsoft Teams plugin was removed from the Marketplace on December 12, 2025 because Microsoft discontinued and took offline the required API. This project is a free, local workaround built on supported Windows accessibility facilities and [documented Teams shortcuts](https://support.microsoft.com/en-US/accessibility/teams/keyboard-shortcuts-for-microsoft-teams).

See Elgato's [plugin retirement notice](https://help.elgato.com/hc/en-us/articles/26249796361613-How-to-pair-Stream-Deck-plugin-with-Microsoft-Teams) and [Stream Deck plugin packaging documentation](https://docs.elgato.com/streamdeck/sdk/introduction/distribution/).

## License and trademarks

MIT licensed. This community project is not affiliated with, endorsed by, or sponsored by Microsoft or Elgato. Microsoft Teams, Stream Deck, Elgato, and related marks belong to their respective owners.
