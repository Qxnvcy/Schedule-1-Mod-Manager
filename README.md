# Schedule I Mod Manager

Two parts:

- **S1ModManager.exe**: a desktop app for installing, configuring and browsing mods.
- **S1MM.InGame.dll**: a MelonLoader mod that adds a **Mods** button to the game's main menu, so you can turn mods on or off without leaving the game.

Downloads are on the [Releases](../../releases) page.

## Desktop app (S1ModManager.exe)
It's a single self-contained file with nothing to install. It needs Windows 10/11 (64-bit) and the Microsoft Edge WebView2 Runtime, which Windows 11 already has.

- **Mods:** lists everything in `Mods/`, `Plugins/` and `UserLibs/`, with name, version and author read from `[MelonInfo]`. Untick a mod to disable it (`.dll` → `.dll.disabled`). Drag archives onto the window to install them. It warns when a mod was built for the wrong game build (IL2CPP vs Mono).
- **Profiles:** separate mod setups, each with its own saves. Switching turns mods on/off and swaps your saves (backed up first to `%AppData%\S1MM\save-backups`). Turn off Steam Cloud saves for Schedule I before using more than one profile.
- **Modpacks:** export a profile as a `.s1pack` file with its mods and their settings; friends drag it onto the window to install everything and get a matching profile. Packs contain other authors' mods: share them with friends, don't re-upload them.
- **Mod icons:** each mod shows its own picture, its Nexus picture (saved when it is downloaded through the manager) or a letter badge.
- **Updates:** checks for newer versions when it opens and lets you pick which mods to update to the latest release. If you get a mod you already have, you choose which version to keep. The mod list and the in-game menu show the version you downloaded.
- **Report a bug:** opens a filled-in GitHub issue in your browser; you review it and press Submit.
- **Configs:** every config in `UserData/`, linked to its mod. MelonPreferences `.cfg` files get a form editor, all files have a raw editor, and saves keep a `.bak`.
- **Browse Nexus:** nexusmods.com inside the app. "Manual Download" and "Mod Manager Download" both download and install automatically. Ads, the pop-up video player and trackers are blocked by default; switch this off in Settings if a page misbehaves.
- **Loading screen:** shows while mods, icons and update checks load.
- **Gets out of the way:** closes itself once Schedule I starts, whether from its Launch button or from Steam. It stays open if a download or install is running or a config has unsaved changes. You can turn this off in Settings.
- **Game log:** MelonLoader's `Latest.log`, with an errors-only filter.
- **Settings:** game folder (auto-detected from Steam), Nexus API key (DPAPI-encrypted), optional nxm:// handler.

The app adds itself to the Start menu the first time it runs, so you can find it by searching for **Schedule I Mod Manager**. Turn that off in Settings.

If MelonLoader isn't installed, the app warns you when it opens and offers to open the official download page.

App data lives in `%AppData%\S1MM`: settings, install records, downloads and `s1mm.log`.

### If the app doesn't open
1. **Task Manager:** end any `S1ModManager.exe` that's still running, then try again.
2. **"Windows protected your PC":** click **More info → Run anyway**. The exe isn't code-signed.
3. **Smart App Control** (Windows Security → App & browser control) blocks unsigned apps when it's on.
4. **Antivirus:** check whether it quarantined the file, and add an exclusion for its folder.
5. Since v1.1.0, startup errors show a message and are written to `%AppData%\S1MM\s1mm.log`. Send that file along with any bug report.

## In-game Mods button (S1MM.InGame.dll)
Requires MelonLoader v0.7.3 and the **IL2CPP** game build (the default Steam branch).

1. Copy `S1MM.InGame.dll` into `Schedule I\Mods\`.
2. Start the game. On the main menu, click the **Mods** card on the right edge, or press **F8**.
3. Use the ON/OFF switches. Changes apply after a restart, which the **Restart game** button handles.

Hotkey and options are in `UserData/MelonPreferences.cfg` under `[S1MM_InGame]`.

## Build
```
dotnet test tests/S1MM.Tests
dotnet publish src/S1MM.App -c Release -r win-x64 -o publish
dotnet build src/S1MM.InGame -c Release        # needs the game + MelonLoader installed; -p:GameDir="..." to override
```
