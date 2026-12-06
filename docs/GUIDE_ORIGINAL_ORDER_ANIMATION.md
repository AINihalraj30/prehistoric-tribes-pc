# Guide for AI Models: How to Find & Restore Original J2ME Animations (Order Confirmation Animation Case Study)

This playbook documents the exact, repeatable method used to locate, understand, and restore the authentic J2ME **order confirmation animation** in *Prehistoric Tribes PC Port* (`TranspiledGame.cs` + `Program.cs`).

It is written specifically so **smaller / lower-level AI models** can follow a deterministic checklist instead of guessing, hallucinating sprite IDs, or writing fake GDI+ vector replacements.

---

## Core Rules (Read First)

1. **Never draw fake GDI+ graphics when the original engine already has the animation.** Always search `TranspiledGame.cs` and `_archive\original-source-backup-20261126\Program.cs` first.
2. **Do not fear obfuscated names (`f_aa__B`, `m_c___II_V`, `s0_a`, `l1_i`).** `TranspiledGame.cs` is a literal Java-bytecode-to-C# translation. Every local (`l0_a`, `l1_i`) and stack slot (`s0_a`, `s1_i`) maps 1-to-1 to simple arithmetic and field access.
3. **Respect the compiler target.** This project compiles with `.NET Framework 4.0` (`csc.exe`, **C# 5**). Never use C# 6+ features (`?.`, `$""` interpolated strings, expression-bodied `=>` methods, `nameof`).
4. **Keep the PC 4K cursor clean.** When restoring a sub-feature from a J2ME render method, extract **only** that feature instead of re-enabling the old J2ME tile-snapped hand cursor.

---

## Step 1: Compare Current `Program.cs` Against the Original Backup

Before digging through 128,000 lines of `TranspiledGame.cs`, check what changed in the PC wrapper:

1. Search `Program.cs` for any custom drawing code related to the feature (here: `DrawOrderMarker`, `OrderMarker`, `_orderMarkerTileX`).
2. Compare `RenderWidescreenMapPass` in `Program.cs` against `_archive\original-source-backup-20261126\Program.cs`.

**What we found:**
- In the original backup (`_archive\original-source-backup-20261126\Program.cs`, line ~1976), `RenderWidescreenMapPass` called:
  ```csharp
  if (fInst.f_v__B == 1) {
      fInst.m_c___II_V(fInst.f_y__B * 22, fInst.f_A__B * 16);
  }
  ```
- In the newer `Program.cs`, someone restricted `m_c___II_V` to building placement only:
  ```csharp
  if (fInst.f_v__B == 1 && fInst.f_w__B == 3) {
      fInst.m_c___II_V(fInst.f_y__B * 22, fInst.f_A__B * 16);
  }
  ```
  Why? Because `m_c___II_V` draws **both** the old tile-snapped J2ME hand cursor **and** the order confirmation animation. Hiding the old hand cursor accidentally hid the original order animation, so someone added a fake GDI+ vector `DrawOrderMarker` instead.

> **Lesson for AI models:** Whenever a native J2ME visual is missing in widescreen mode, check `RenderWidescreenMapPass` first to see which `fInst.m_*` render pass was skipped or gated behind an `if`.

---

## Step 2: Translate the Skipped Engine Method (`f.m_c___II_V`)

Search `TranspiledGame.cs` for `void m_c___II_V(` (around line `92300`).

### How to read bytecode-transpiled C# mechanically

Follow these three rules to translate any block in `TranspiledGame.cs`:
- `l0_a = this;` → `l0_a` is the `f` game engine instance.
- `l1_i = (int)a_0; l2_i = (int)a_1;` → method arguments.
- `s0`, `s1`, `s2`, `s3`, `s4` are JVM operand stack slots. Read top-to-bottom and substitute each variable into the next operation.

### Exact translation of `TranspiledGame.cs` lines `92322–92354`

Raw transpiled code:
```csharp
s0_i = (int)(((f)l0_a).f_aa__B);
if (s0_i == 0) goto L_59;
s1_i = 34 + (int)(((f)l0_a).f_aa__B);
s2_i = ((int)(((f)l0_a).f_ab__B) - (int)(((f)l0_a).f_I__B)) * 22;
s3_i = ((int)(((f)l0_a).f_ac__B) - (int)(((f)l0_a).f_K__B)) * 16;
s4_i = (int)(((f)l0_a).f_e__I);
((f)l0_a).m_d___IIII_V(s1_i, s2_i, s3_i, s4_i);
if ((int)(((f)l0_a).f_e__I) != 5) goto L_59;
((f)l0_a).f_aa__B = 0;
L_59: ;
```

Clean C# equivalent:
```csharp
if (this.f_aa__B != 0) {
    this.m_d___IIII_V(
        34 + this.f_aa__B,                  // animation ID: 35 or 36
        (this.f_ab__B - this.f_I__B) * 22,  // screen X in tile pixels (tile width = 22)
        (this.f_ac__B - this.f_K__B) * 16,  // screen Y in tile pixels (tile height = 16)
        this.f_e__I                         // current animation frame index (0..5)
    );
    if (this.f_e__I == 5) {
        this.f_aa__B = 0;                   // stop animation after final frame
    }
}
```

Everything after `L_59:` in `m_c___II_V` is the old J2ME cursor / building footprint renderer. That means **the entire original order animation is just those 10 lines at the very top of `m_c___II_V`!**

---

## Step 3: Verify Every Reference to the State Fields

Never stop at the draw call — search `TranspiledGame.cs` for **every read and write** of the fields you discovered:

```powershell
Select-String -Path "D:\Games\PC port pre historic\TranspiledGame.cs" -Pattern "f_aa__B|f_ab__B|f_ac__B|f_e__I"
```

This reveals the complete lifecycle:

| Field | Type | Meaning | Where Written / Used (`TranspiledGame.cs`) |
|---|---|---|---|
| `f_aa__B` | `sbyte` | Order animation type: `0` = off, `1` = Move/Gather (yellow arrows), `2` = Attack (red arrows) | Set in `m_e___B_V` (lines `104853–104884`); drawn & cleared on frame 5 in `m_c___II_V` (lines `92322–92354`) |
| `f_ab__B` | `sbyte` | Target world tile X (`f_I__B + f_y__B`) | Set in `m_e___B_V` (lines `104837–104844`) |
| `f_ac__B` | `sbyte` | Target world tile Y (`f_K__B + f_A__B`) | Set in `m_e___B_V` (lines `104845–104852`) |
| `f_e__I` | `int` | Global animation tick counter (`0..7`) | Reset to `0` on click/action (line `103729`); incremented every game tick in main loop (lines `74986–75009`) |
| `f_I__B`, `f_K__B` | `sbyte` | Current viewport camera top-left world tile `(camX, camY)` | Temporarily overridden to `(_wideCamX, _wideCamY)` inside `RenderWidescreenMapPass` |

### Verify the Sprite Animation Table (`m_d___IIII_V`, line `85972`)

Reading `m_d___IIII_V(animId, x, y, frame)` shows:
- `start = ((short[])f_b__Arr_Arr_S[5])[animId]`
- `count = ((sbyte[])f_j__Arr_Arr_B[9])[animId]`
- `entry = start + (frame % count)`
- `spriteId = ((short[])f_b__Arr_Arr_S[6])[entry]`
- `dx = ((sbyte[])f_j__Arr_Arr_B[10])[entry]`, `dy = ((sbyte[])f_j__Arr_Arr_B[11])[entry]`

Runtime values confirmed from the JAR:
- **Animation 35** (`34 + 1`, Move / Gather): `6` frames → sprites `820, 821, 822, 823, 824, 824` (yellow converging pixel-art arrows)
- **Animation 36** (`34 + 2`, Attack): `5` frames → sprites `825, 826, 827, 828, 829` (red converging pixel-art arrows)

---

## Step 4: Spot the Hidden Dual-Pass Bug (Critical!)

Look at `OnGameRepaint` in `Program.cs`:
1. **First**, it runs the classic `240x320` pass: `canvas.m_paint___Ljavax_microedition_lcdui_Graphics__V(_classicGraphics);`
2. **Second**, it runs the widescreen `568x320` pass: `CompositeWidescreenFrame(fInst);` → `RenderWidescreenMapPass(fInst);`

**The trap:** On the final frame (`f_e__I == 5`), the classic `240x320` pass runs `m_c___II_V` first and executes:
```csharp
if (fInst.f_e__I == 5) fInst.f_aa__B = 0;
```
By the time `RenderWidescreenMapPass` runs microseconds later, `fInst.f_aa__B` is already `0`, so the final frame would be dropped in widescreen mode!

**The fix:** Save `f_aa__B` into a field `_pendingOrderAnimType` immediately **before** calling `canvas.m_paint(...)`:
```csharp
// In OnGameRepaint (Program.cs), right before canvas.m_paint(...):
_pendingOrderAnimType = (fInst != null && fInst.f_v__B == 1) ? fInst.f_aa__B : (sbyte)0;
```

Then in `RenderWidescreenMapPass`:
```csharp
if (fInst.f_v__B == 1) {
    if (fInst.f_w__B == 3) {
        fInst.m_c___II_V(fInst.f_y__B * 22, fInst.f_A__B * 16);
    } else {
        sbyte orderAnim = fInst.f_aa__B != 0 ? fInst.f_aa__B : _pendingOrderAnimType;
        if (orderAnim != 0 &&
            fInst.f_ab__B >= camX - 1 && fInst.f_ab__B <= camX + cols &&
            fInst.f_ac__B >= camY - 1 && fInst.f_ac__B <= camY + rows) {
            fInst.m_d___IIII_V(
                34 + orderAnim,
                (fInst.f_ab__B - fInst.f_I__B) * 22,
                (fInst.f_ac__B - fInst.f_K__B) * 16,
                fInst.f_e__I);
        }
    }
}
_pendingOrderAnimType = 0;
```

> **Note:** Also remove all leftover custom GDI+ order marker fields and methods (`_orderMarkerTileX`, `_orderMarkerTileY`, `_orderMarkerStartMs`, `DrawOrderMarker`, `UpdateOrderMarkerAnimation`) so nothing draws on top of the authentic sprites.

---

## Step 5: Build with the Exact `.NET 4.0` Command

Always compile using this exact command (notice the embedded resource name **must** be `PrehistoricTribes.jar`, not `PrehistoricTribes-240.jar`):

```powershell
& "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe" `
  /nologo /target:winexe /optimize+ `
  "/win32icon:D:\Games\PC port pre historic\icon.ico" `
  "/resource:D:\Games\PC port pre historic\PrehistoricTribes-240.jar,PrehistoricTribes.jar" `
  /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
  /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll `
  "/out:D:\Games\PC port pre historic\PrehistoricTribesPC.exe" `
  "D:\Games\PC port pre historic\Program.cs" `
  "D:\Games\PC port pre historic\PrehistoricHudMenu.cs" `
  "D:\Games\PC port pre historic\GameTooltipSystem.cs" `
  "D:\Games\PC port pre historic\HdAssetPack.cs" `
  "D:\Games\PC port pre historic\FastBlitSurface.cs" `
  "D:\Games\PC port pre historic\J2MERuntime.cs" `
  "D:\Games\PC port pre historic\TranspiledGame.cs"
```

---

## Step 6: Verify Visually (Not Just That It Compiles)

Never stop at exit code `0`. Verify three things:
1. **Move/Gather animation (`f_aa__B == 1` → `anim 35`)** renders yellow converging pixel-art arrows on the ordered tile.
2. **Attack animation (`f_aa__B == 2` → `anim 36`)** renders red converging pixel-art arrows on a hostile target tile.
3. **Live mouse-click lifecycle**: Clicking a villager and then clicking an open tile sets `f_aa__B = 1`, advances `f_e__I` from `0` through `5`, renders the arrows over the clicked tile in widescreen mode, and automatically resets `f_aa__B = 0` after frame `5` without showing the old J2ME tile-snapped hand cursor.

---

## Quick Checklist for Lower-Level AI Models (Reusable for Any Missing J2ME Effect)

1. **Diff `Program.cs` vs `_archive\original-source-backup-20261126\Program.cs`** to see which `fInst.m_*` call was skipped or gated.
2. **Read the skipped `m_*` method in `TranspiledGame.cs`** and mechanically substitute `s0..s9` stack slots into readable expressions.
3. **Grep every field** used in that block (`Select-String`) to find where it is set, incremented, and cleared.
4. **Check classic-pass vs widescreen-pass ordering** in `OnGameRepaint` so the classic `240x320` pass does not clear one-shot flags before the widescreen pass draws them.
5. **Call the original `m_d___IIII_V` / `m_a___III_V` sprite renderer** inside `RenderWidescreenMapPass` using `(worldTileX - fInst.f_I__B) * 22` and `(worldTileY - fInst.f_K__B) * 16` (this automatically inherits HD 4x assets via `HdAssetPack`).
6. **Delete any fake GDI+ replacement code**, compile with `.NET 4.0 csc.exe`, and visually verify a live screenshot.
