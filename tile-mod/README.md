# unclecraft-tile (Fabric client mod)

UncleCraft's own client mod. The app embeds `unclecraft-tile.jar` (McShared.csproj and mac/UncleCraft.Mac.csproj) and
`TileMod` in Game.cs copies it into `games/pN/mods` on every launch. It does two things:

1. **Pause menu (always):** a Family Server panel of buttons to the right of the vanilla pause menu (Esc). See below.
2. **Split-screen tiles:** only with `-Dunclecraft.tile=x,y,w,h` on the JVM command line (split-screen launches).

Fabric Loader only, no Fabric API. Every failure is caught and logged (`unclecraft_tile` / `unclecraft_pause`
loggers); the game then runs as if the mod weren't there.

## Pause menu panel (`src/unclecraft/tile/pause/`)

- `PauseScreenMixin` injects at the end of `PauseScreen.init()` (runs again on every resize) and calls
  `PausePanel.addTo`. Shown only on a server (not single player) and not when the menu is hidden (F3+Esc).
- Built-in buttons: **Family Server** (`FamilyServerButton`) opens the hub's quick menu (gagliardi `LobbyShortcut`,
  the triple-crouch menu) by sending the five crouch changes it listens for; **Back to the city** (`BackToHubButton`)
  runs `/lobby`; **Switch player** (`SwitchPlayerButton`, F2) writes the file named by `-Dunclecraft.switchFile` and
  quits, and the app then opens its name picker for that screen. Helpers in `FamilyServer`: `connected`, `closeMenu`, `runCommand`, `openHubMenu`.
- **Adding a button (the hook):** implement `PausePanelEntry` (`order`, `label`, optional `tooltip`, `press`) in your
  own class with a public no-arg constructor, and add the class name to `fabric.mod.json` under
  `entrypoints.unclecraft_pause_panel`. Order slots: 10 Family Server, 20 Back to the city, 30 F2 name picker,
  40 F4 who's online. `label` returning null hides it for that menu. To show your own screen from `press`:
  `mc.gui.setScreen(yours)`, and back with `mc.gui.setScreen(pause)`. Minecraft 26.x: `Minecraft.setScreen` is gone,
  use `mc.gui.setScreen`.
- The panel sits right of the vanilla buttons (width up to 120), left of them if there's no room, at its top row.

## Split-screen tiles (`WindowMixin`)

- One mixin into `com.mojang.blaze3d.platform.Window` (Minecraft 26.x uses SDL3 windows, not GLFW): before
  `applyWindowed()` it puts the tile in the windowed position/size fields, after it `SDL_SetWindowBordered(false)`,
  then position and size again. `applyWindowed()` runs at startup and when leaving fullscreen; fullscreen is left alone.
- Coordinates are SDL window coordinates, top-left origin: physical pixels on Windows, points on macOS.

## Rebuilding

The jar is committed because CI builds the app but not Java. After changing `src/`, `fabric.mod.json` or the mixin
config, run (needs JDK 25 and UncleCraft's game files in `%LOCALAPPDATA%\mc-shared`; no Gradle, no remapping since
26.x is not obfuscated):

```powershell
.\tile-mod\build.ps1
```

Then commit `tile-mod/unclecraft-tile.jar`. If the game version changes, update the jar paths in build.ps1 and check
that `Window.applyWindowed()`, the `handle` / `windowed*` fields, `PauseScreen.init()` and `showsPauseMenu()` still
exist (`javap -p`). build.ps1 puts every jar in `%LOCALAPPDATA%\mc-shared\libraries` on the classpath.
