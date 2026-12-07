# AGENTS.md: Schedule I Mod Manager (S1MM)

Rules for any AI coding assistant working in this repo. Team policy lives in
the org's `AI_USAGE.md`. This file covers only this project.

## Project

- What it is: a Windows desktop mod manager for the game Schedule I (`S1ModManager.exe`),
  plus a MelonLoader mod (`S1MM.InGame.dll`) that adds an in-game Mods menu.
- Stack: C#, .NET 9 WPF (`net9.0-windows`) with WebView2 for the app; .NET 6 MelonLoader
  IL2CPP mod for the in-game part; xUnit for tests.
- Package manager: NuGet via the `dotnet` CLI. Don't add another package source or
  central package management without saying so.

## Commands

- Restore: `dotnet restore S1MM.sln`
- Build: `dotnet build S1MM.sln`
- Run the app: `dotnet run --project src/S1MM.App`
- Test: `dotnet test tests/S1MM.Tests`
- Publish the app: `dotnet publish src/S1MM.App -c Release -r win-x64 -o publish`
- Build the in-game mod: `dotnet build src/S1MM.InGame -c Release`
  (needs Schedule I + MelonLoader installed; override the path with `-p:GameDir="..."`)
- Lint / typecheck: no separate linter. `dotnet build` is the typecheck; don't add new warnings
  (nullable reference types are enabled in every project).

Run the build and tests before saying a task is done. If you change `src/S1MM.InGame` and the
game isn't installed, say that it was not built.

## Layout

- `src/S1MM.App`: WPF desktop app (XAML windows and dialogs, `MainWindow.*.cs` partials per feature)
- `src/S1MM.Core`: app logic with no UI: mod scanning, install, configs, Nexus, game locator, settings,
  mod packs, profiles and save folders
- `src/S1MM.InGame`: MelonLoader mod for the in-game Mods menu. Not in `S1MM.sln`; built on its own
- `tests/S1MM.Tests`: xUnit tests for `S1MM.Core`
- `tools/IconMaker`: small utility that generates the app icon
- `docs`: images for the README
- `Directory.Build.props`: the single release version (`Version`, `PreRelease`) shared by the app,
  the in-game mod and the GitHub release tag

## Conventions

- Keep logic in `S1MM.Core` and UI in `S1MM.App`; add tests in `tests/S1MM.Tests` for Core changes.
- `S1MM.InGame` targets .NET 6 and the IL2CPP game build; don't reference `S1MM.Core` or newer
  .NET APIs from it.
- Bump the version only in `Directory.Build.props`.
- Match the style of the surrounding code. Don't reformat files you aren't changing.

## Don't

- Don't edit `.env*`, the user's game folder, or `bin/`, `obj/`, `publish/` output.
- Don't add dependencies without saying so in your summary.
- Don't push, force-push, merge or deploy. A human does that.
- Don't change files unrelated to the task.

## Known gotchas

- The in-game mod references DLLs from the local game install
  (`C:\Program Files (x86)\Steam\steamapps\common\Schedule I` by default), so it won't build
  on a machine without the game.
- Disabled mods are renamed `.dll` → `.dll.disabled`; keep that convention.
- The Nexus API key is stored DPAPI-encrypted; never log or write it in plain text.
- App data and logs live in `%AppData%\S1MM` (`s1mm.log`).
