# prehistoric-tribes-pc

A native Windows PC recompilation and 4K/widescreen remaster of **Prehistoric Tribes** (J2ME, 240×320), built as a **Bring Your Own Game (BYOG)** project.

This repository contains **only original PC-port, runtime, UI, pathfinding, and transpiler code**. No copyrighted game binaries, bytecode, or original assets are included.

---

## How It Works (BYOG Flow)

1. You supply your own legally obtained copy of **`PrehistoricTribes-240.jar`**.
2. **`PrehistoricTribesLauncher.exe`** verifies the JAR's SHA-256 checksum:
   ```text
   5BB2FDA7636C612D2E985DCA21ABEA834893ED1340097A60DEF187F364512165
   ```
3. The built-in transpiler (`src/Transpiler/`) translates the JAR's JVM bytecode into C# on your machine and applies the PC Remaster hooks (`GamePatcher.cs`).
4. Windows' built-in `.NET Framework 4.0` C# compiler (`csc.exe`) compiles `PrehistoricTribesPC.exe` locally.
5. The launcher starts `PrehistoricTribesPC.exe`, which loads original sprites, levels, audio, and text directly from your JAR at runtime.

---

## Quick Start (Windows)

### Prerequisites
- Windows with **.NET Framework 4.0** (included with Windows 10/11)
- Your own copy of `PrehistoricTribes-240.jar` (SHA-256 above)

### Option A: Using a GitHub Release
1. Extract the release zip into a folder.
2. Run `PrehistoricTribesLauncher.exe` and select your `PrehistoricTribes-240.jar` (or place it next to the `.exe`).
3. Wait a few seconds for the first-time transpile & compile. The game launches automatically, and future runs start immediately.

### Option B: Building from Source
```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
.\PrehistoricTribesLauncher.exe
```

You can also run the setup step headlessly from the command line:
```powershell
.\PrehistoricTribesLauncher.exe --cli "path\to\PrehistoricTribes-240.jar"
.\PrehistoricTribesPC.exe
```

---

## Optional 4K / HD Asset Pack (`assets_hd/`)

To use upscaled sprites:
- Place upscaled PNG files in an `assets_hd/` folder next to `PrehistoricTribesPC.exe` (preserving the original sprite filenames, or download `PrehistoricTribes-HD-Pack.zip` from Releases if provided and extract it into `assets_hd/`).
- Press **`U`** in-game to toggle between Crisp Pixel-Perfect and Smooth/HD scaling.

---

## Remaster Features & Controls

- **Widescreen (`V`)**: Toggle between classic `240×320` and `568×320` widescreen mode with custom HUD (`PrehistoricHudMenu.cs`) and Story Chronicle UI (`WidescreenOverlayUi.cs`).
- **Modern A\* Pathfinding (`ModernPathfinding.cs`)**: Bounded 8-directional A\* with line-of-sight smoothing and multi-chunk routing.
- **Military & Automation (`ArmyVisuals.cs`)**: Continuous training queues, uniform tiers, health bars, rally flags, and trapped-unit rescue.
- **10 Save Slots (`SaveSlotManager.cs`)**: Stored under `saves/` alongside original RMS state.
- **Shortcuts**:
  - `H`: In-game controls & help overlay
  - `F1`–`F3`: Game speed presets (`1x`, `1.5x`, `2x`, `4x`)
  - `F4`: Mute MIDI music
  - `F10`: Toggle toolbar | `F11`: Fullscreen
  - `Ctrl` / `Alt` + `0–9`: Assign / recall unit control groups

---

## Project Layout

```text
src/
  Launcher/    BYOG setup & launcher (PrehistoricTribesLauncher.exe)
  Transpiler/  JVM class parser, bytecode decoder, JAR->C# transpiler & hook patcher
  Game/        Original J2ME runtime, WinForms host, HUD, A*, tooltips, save manager
ui_assets/     Original custom PC remaster UI sprites & cursors
docs/          Technical notes
build.ps1      Builds PrehistoricTribesLauncher.exe using Windows .NET Framework 4.0
```

---

## Legal / BYOG Notice

*Prehistoric Tribes* is © THQ Wireless / Metaflow. This project is an independent fan reimplementation/remaster framework and is not affiliated with or endorsed by THQ. You must provide your own legitimate copy of `PrehistoricTribes-240.jar` to build and play.

Licensed under the [MIT License](LICENSE).
