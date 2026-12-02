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
- **Controllers** (`pads/PadClaim`, ticked by `PadTickMixin` at the end of `Minecraft.tick()`): with
  `-Dunclecraft.pads.player=N -Dunclecraft.pads.file=<games\pad-claims.txt>` (split-screen only; Game.cs empties the
  file when player 1 starts) each window reads A on every free pad through XInput (`pads/XInputA`, JNA, which
  Minecraft ships; never by opening the pad in SDL: two games holding the same pad in SDL crash one of them with an
  access violation, Controllable's own autoSelect included) and gives the next A press on a free pad to the
  lowest-numbered window still waiting (WASD users last), then makes it that window's Controllable controller
  (`AdaptiveControllerManager.setActiveController`). The shared file (Java Properties, file-locked) holds `alive.N`,
  `pad.N` and `kb.N`. A pad is matched across windows by its SDL path (`xinput#N` for Xbox pads on Windows, seen in
  a real game), else GUID + player index. Only XInput pads can be claimed by A; others: Select Controller. Controllable's autoSelect is off in every split-screen folder (Game.cs `ControllerSetup`). Logger
  `unclecraft_pads` in each game's log lists the pads it sees and which one each player took.
- Compiles against Controllable from `mod-cache` (Controllable 0.26.x API); if Controllable is missing or changed,
  PadClaim turns itself off and logs why, and the Select Controller menu still works.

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
