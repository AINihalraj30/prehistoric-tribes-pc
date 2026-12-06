using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Text;

public struct HoverTooltipInfo {
    public string Key;
    public string Title;
    public string Subtitle;
    public string Body;
    public bool IsEmpty { get { return string.IsNullOrEmpty(Title); } }
}

/// <summary>
/// Authentic Prehistoric Tribes hover tooltip resolver & native 4K parchment/stone UI renderer.
/// Reads official localized names/descriptions directly from the game's /0/s and /0/t string tables.
/// </summary>
public class GameTooltipSystem {
    private readonly List<string> _shortStrings = new List<string>();
    private readonly List<string> _longStrings = new List<string>();

    // Cached GDI+ fonts for crisp 4K tooltip rendering
    private readonly Font _titleFont = new Font("Segoe UI", 10.5f, FontStyle.Bold);
    private readonly Font _subFont = new Font("Segoe UI", 8.5f, FontStyle.Bold);
    private readonly Font _bodyFont = new Font("Segoe UI", 8.75f, FontStyle.Regular);

    // Building descriptions indexed by building type ID (0..11) from /0/s & /0/t
    private static readonly string[] DefaultBuildingNames = {
        "ARMOURY", "GYM", "HUT", "CHIEF'S HUT", "KITCHEN", "RANGE",
        "STORE", "DISCO", "SANCTUARY", "PIA CENTER", "NURSERY", "TOWER"
    };
    private static readonly string[] DefaultBuildingDescs = {
        "An armourer produces weapons here.",
        "Warriors improve melee skills here.",
        "Villagers rest and reproduce here. One hut houses four tribesmen.",
        "The chief lives here and the elders meet here to solve the tribe's problems.",
        "People eat here. Assign a cook to prepare meals for hungry villagers.",
        "Warriors improve throwing skills here.",
        "All available resources and crafted weapons are stored here.",
        "People come here to raise their spirits: rest, dance, and party. Needs a DJ.",
        "The shaman communes with the gods here to heal villagers and conjure spells.",
        "Trains scouts who can see further through fog and hide from enemies.",
        "Keeps small children safe so they don't roam around the map.",
        "Guards see further and attack enemies with throwing weapons from above."
    };

    private bool _stringsLoaded = false;

    public GameTooltipSystem() {
        EnsureStringsLoaded();
    }

    private void EnsureStringsLoaded() {
        if (_stringsLoaded) return;
        LoadNullSeparatedStrings("0/s", _shortStrings);
        LoadNullSeparatedStrings("0/t", _longStrings);
        if (_shortStrings.Count > 0) _stringsLoaded = true;
    }

    private static void LoadNullSeparatedStrings(string resourceName, List<string> dst) {
        try {
            byte[] data = JRuntime.LoadResourceBytes(resourceName);
            if (data == null || data.Length == 0) return;
            dst.Clear();
            var sb = new StringBuilder();
            for (int i = 0; i < data.Length; i++) {
                byte b = data[i];
                if (b == (byte)'|' || b == 0) {
                    dst.Add(sb.ToString().Trim());
                    sb.Clear();
                } else if (b >= 32 && b < 127) {
                    sb.Append((char)b);
                }
            }
            if (sb.Length > 0) dst.Add(sb.ToString().Trim());
        } catch { }
    }

    public string GetShortString(int idx, string fallback) {
        EnsureStringsLoaded();
        if (idx >= 0 && idx < _shortStrings.Count && !string.IsNullOrEmpty(_shortStrings[idx])) {
            return _shortStrings[idx].ToUpperInvariant();
        }
        return fallback;
    }

    public string GetBuildingName(int bType) {
        if (bType >= 0 && bType < 12) return GetShortString(bType, DefaultBuildingNames[bType]);
        return "TRIBE BUILDING";
    }

    public string GetBuildingDesc(int bType) {
        EnsureStringsLoaded();
        if (bType >= 0 && bType < _longStrings.Count && bType < 12 && !string.IsNullOrEmpty(_longStrings[bType])) {
            string s = _longStrings[bType];
            return char.ToUpperInvariant(s[0]) + s.Substring(1);
        }
        if (bType >= 0 && bType < DefaultBuildingDescs.Length) return DefaultBuildingDescs[bType];
        return "Tribe structure.";
    }

    public string GetUnitName(f fInst, int unitId) {
        if (fInst == null || fInst.f_e__Arr_B == null || unitId < 1 || unitId > 100) return "VILLAGER";
        if (unitId > 50) return "HOSTILE / WILD #" + (unitId - 50);
        // Check if this unit is the Tribe Chief (index 104 in /0/s)
        if (fInst.f_a__Arr_Arr_S != null && fInst.f_a__Arr_Arr_S.Length > 0) {
            short[] s0 = fInst.f_a__Arr_Arr_S[0] as short[];
            if (s0 != null && s0.Length > 17 && s0[17] == unitId) {
                return GetShortString(104, "CHIEF");
            }
        }
        int nameOff = (int)fInst.f_e__Arr_B[6868 + unitId]; // signed sbyte offset from 108
        return GetShortString(108 + nameOff, "VILLAGER #" + unitId);
    }

    public HoverTooltipInfo ResolveToolbarTooltip(string btnId) {
        switch (btnId) {
            case "LSK": return new HoverTooltipInfo { Key = "tb:LSK", Title = "ACTIONS / CONFIRM", Subtitle = "Hotkey: Q or Tab", Body = "Opens the tribe Build & Command strip, or confirms the highlighted item." };
            case "RSK": return new HoverTooltipInfo { Key = "tb:RSK", Title = "BACK / CANCEL / MENU", Subtitle = "Hotkey: E or Esc", Body = "Cancels building placement, closes menus, deselects, or opens Pause Menu." };
            case "HOME": return new HoverTooltipInfo { Key = "tb:HOME", Title = "CENTER ON BASE", Subtitle = "Hotkey: 1 or Home", Body = "Jumps the camera directly back to your Chief's Hut or active villager." };
            case "MAP": return new HoverTooltipInfo { Key = "tb:MAP", Title = "WORLD MAP", Subtitle = "Hotkey: 3 or M", Body = "Opens the full-screen strategic overview map of the entire valley." };
            case "PREV": return new HoverTooltipInfo { Key = "tb:PREV", Title = "PREVIOUS VILLAGER", Subtitle = "Hotkey: 7 or Scroll Up", Body = "Cycles selection to the previous villager or building." };
            case "NEXT": return new HoverTooltipInfo { Key = "tb:NEXT", Title = "NEXT VILLAGER", Subtitle = "Hotkey: 9 or Scroll Down", Body = "Cycles selection to the next villager or building." };
            case "MENU_TOGGLE": return new HoverTooltipInfo { Key = "tb:MENU_TOGGLE", Title = "PC REMASTER BAR", Subtitle = "Hotkey: F10", Body = "Expand or collapse the quick PC toolbar. Ctrl + 0-9 assigns villager control groups; Alt + 0-9 recalls them. Press H for XInput controller controls." };
            case "EDGE": return new HoverTooltipInfo { Key = "tb:EDGE", Title = "RTS EDGE-SCROLLING", Subtitle = "Move Mouse to Screen Edges", Body = "When ON, moving your mouse to any edge of the screen smoothly scrolls the map." };
            case "PAUSE": return new HoverTooltipInfo { Key = "tb:PAUSE", Title = "PAUSE / RESUME", Subtitle = "Hotkey: P", Body = "Freezes the simulation while keeping the map, toolbar, and controls responsive." };
            case "FULL": return new HoverTooltipInfo { Key = "tb:FULL", Title = "FULLSCREEN 16:9", Subtitle = "Hotkey: F11 or Alt+Enter", Body = "Toggles borderless 16:9 Fullscreen PC mode with zero black bars." };
            case "VIEW": return new HoverTooltipInfo { Key = "tb:VIEW", Title = "VIEWPORT MODE", Subtitle = "Hotkey: V", Body = "Toggles between True 16:9 Widescreen Remaster (568x320) and Classic J2ME (240x320)." };
            case "UPSCALE": return new HoverTooltipInfo { Key = "tb:UPSCALE", Title = "SCALING / HD PACK", Subtitle = "Hotkey: U", Body = HdAssetPack.HasHdAssets ? ("Custom HD Asset Pack active (" + HdAssetPack.LoadedHdFileCount + "/" + HdAssetPack.TotalAssets + " PNGs). Press U to toggle Crisp vs Smooth scaling.") : "Toggles Crisp Pixel-Perfect scaling vs Smooth filtering. Drop upscaled PNGs into assets_hd/ for native 4K art!" };
            case "SPD": return new HoverTooltipInfo { Key = "tb:SPD", Title = "GAME SPEED", Subtitle = "Hotkeys: F1 / F2 / F3", Body = "Adjusts simulation & animation speed: 1x (Natural), 1.5x, 2x (Fast), or 4x (Turbo)." };
            case "MUTE": return new HoverTooltipInfo { Key = "tb:MUTE", Title = "MIDI SOUNDTRACK", Subtitle = "Hotkey: F4", Body = "Mutes or unmutes the native Windows MIDI tribal soundtrack." };
            case "RES": return new HoverTooltipInfo { Key = "tb:RES", Title = "RESOURCE CHEAT", Subtitle = "Hotkey: F5", Body = "Grants +500 Food, Wood, Stones, Bones & +3 Tech Levels." };
            case "FOG": return new HoverTooltipInfo { Key = "tb:FOG", Title = "FOG OF WAR TOGGLE", Subtitle = "Hotkey: F6", Body = "Reveals the entire unexplored valley map or restores authentic Fog of War." };
            case "HEAL": return new HoverTooltipInfo { Key = "tb:HEAL", Title = "HEAL ALL TRIBE", Subtitle = "Hotkey: F7", Body = "Restores 100% hitpoints to every villager and tribe building." };
            case "WIN": return new HoverTooltipInfo { Key = "tb:WIN", Title = "INSTANT VICTORY", Subtitle = "Hotkey: F9", Body = "Immediately completes the current campaign mission." };
            case "HELP": return new HoverTooltipInfo { Key = "tb:HELP", Title = "CONTROLS GUIDE", Subtitle = "Hotkey: H", Body = "Shows the complete mouse, keyboard, XInput controller, and gameplay shortcut guide." };
            default: return default(HoverTooltipInfo);
        }
    }

    public HoverTooltipInfo ResolveGameplayTooltip(f fInst, bool widescreen, int vx, int vy, int camPxX, int camPxY, Rectangle minimapRect) {
        return ResolveGameplayTooltip(fInst, widescreen, vx, vy, camPxX, camPxY, minimapRect, Rectangle.Empty);
    }

    public HoverTooltipInfo ResolveGameplayTooltip(f fInst, bool widescreen, int vx, int vy, int camPxX, int camPxY, Rectangle minimapRect, Rectangle unitPanelRect) {
        if (fInst == null || fInst.f_v__B != 1) return default(HoverTooltipInfo);

        int hudX = widescreen ? (568 - 240) / 2 : 0;

        // 1. Top-Right Tactical Minimap
        if (widescreen && minimapRect.Contains(vx, vy)) {
            return new HoverTooltipInfo {
                Key = "ui:minimap",
                Title = "TACTICAL MINIMAP",
                Subtitle = "Left-Click or Drag",
                Body = "Click anywhere on the minimap to jump the camera.\nGreen = Tribe  |  Gold = Buildings  |  Red = Enemies"
            };
        }

        // 2. HUD Bar (Selected Unit Inspection Panel, or Top Resource / Building Cost Bar)
        // Hidden in Chapter 4 (f_q__B == 3) which is a clean non-RTS 3-unit stage.
        sbyte[] activePanels = fInst.f_a__Arr_Z;
        if (activePanels != null && fInst.f_q__B != 3) {
            // 2a. Selected Unit Inspection Panel (activePanels[4] != 0; docked beside Menu in Widescreen or top-center in Classic)
            if (activePanels[4] != 0) {
                Rectangle uRect = !unitPanelRect.IsEmpty ? unitPanelRect : new Rectangle(hudX, 0, 240, 52);
                if (uRect.Contains(vx, vy)) {
                    return ResolveUnitPanelTooltip(fInst, vx - uRect.X, vy - uRect.Y);
                }
            } else if (vx >= hudX && vx < hudX + 240) {
                // 2b. Top Resource / Building Cost Bar
                int lx = vx - hudX;
                int topH = activePanels[8] != 0 ? 26 : (activePanels[0] != 0 ? 22 : 0);
                if (topH > 0 && vy >= 0 && vy < topH) {
                    return ResolveResourceBarTooltip(fInst, activePanels[8] != 0, lx);
                }
            }
        }

        // 3. Bottom HUD Bar & Action/Build Strip (Classic 240p only; Widescreen uses PrehistoricHudMenu)
        if (!widescreen) {
            int botH = fInst.f_ba__I;
            if (botH > 0 && vx >= hudX && vx < hudX + 240 && vy >= 320 - botH && vy < 320) {
                return ResolveBottomBarTooltip(fInst, vx - hudX, vy);
            }
        }

        // 4. Battlefield Map Tile (Units, Buildings, Resources) — exact sub-tile pixel camera math
        int tx = widescreen ? ((camPxX + vx) / 22) : (fInst.f_I__B + vx / 22);
        int ty = widescreen ? ((camPxY + vy) / 16) : (fInst.f_K__B + vy / 16);
        return ResolveMapTileTooltip(fInst, tx, ty);
    }

    private void ComputeWorkforceSummary(
        f fInst,
        out int foragers, out int hunters, out int woodcutters, out int miners,
        out int builders, out int army, out int trainees, out int idle) {
        foragers = 0; hunters = 0; woodcutters = 0; miners = 0;
        builders = 0; army = 0; trainees = 0; idle = 0;
        if (fInst == null || fInst.f_e__Arr_B == null) return;
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 1970) return;

        for (int u = 1; u <= 50; u++) {
            if ((fe[1919 + u] & 0xFF) <= 0) continue;
            if ((fe[1414 + u] & 0xFF) < 12) continue;
            if (ArmyVisuals.IsUnitInTraining(fInst, u)) {
                trainees++;
                continue;
            }
            bool isArmy = ArmyVisuals.IsTrainedArmySoldier(fInst, u);
            if (isArmy) army++;
            if (PrehistoricHudMenu.IsVillagerIdle(fInst, u)) {
                idle++;
                continue;
            }
            if (isArmy) continue;
            Color unusedAccent;
            string job = ArmyVisuals.GetVillagerJobBadge(fInst, u, out unusedAccent);
            if (job == "FORAGER") foragers++;
            else if (job == "HUNTER") hunters++;
            else if (job == "LUMBERJACK") woodcutters++;
            else if (job == "STONE MINER") miners++;
            else if (job == "BUILDER" || job == "REPAIRER") builders++;
        }
    }

    private string FormatStoreWeaponStock(f fInst) {
        if (fInst == null) return "Store Weapons: None";
        var sb = new StringBuilder();
        int shown = 0;
        for (int w = 0; w <= 5; w++) {
            int qty = ArmyVisuals.GetLiveWeaponStock(fInst, w);
            if (qty <= 0) continue;
            string wName = (w == 1) ? "Stones" : GetShortString(12 + w, "Gear #" + w);
            if (wName.Length > 1 && w != 1) {
                wName = char.ToUpperInvariant(wName[0]) + wName.Substring(1).ToLowerInvariant();
            }
            if (shown > 0) sb.Append(", ");
            sb.Append(wName);
            sb.Append(" ");
            sb.Append(qty);
            shown++;
        }
        return shown > 0 ? ("Store Stock: " + sb.ToString()) : "Store Stock: No weapons";
    }

    private HoverTooltipInfo ResolveResourceBarTooltip(f fInst, bool hasCostBox, int lx) {
        short[] s0 = (fInst.f_a__Arr_Arr_S != null && fInst.f_a__Arr_Arr_S.Length > 0) ? (short[])fInst.f_a__Arr_Arr_S[0] : null;
        int food = s0 != null && s0.Length > 14 ? s0[0] : 0;
        int wood = s0 != null && s0.Length > 14 ? s0[1] : 0;
        int stone = s0 != null && s0.Length > 14 ? s0[2] : 0;
        int bones = s0 != null && s0.Length > 14 ? s0[3] : 0;
        int pop = s0 != null && s0.Length > 14 ? s0[11] : 0;
        int cap = s0 != null && s0.Length > 14 ? s0[14] : 0;

        int foragers, hunters, woodcutters, miners, builders, army, trainees, idle;
        ComputeWorkforceSummary(fInst, out foragers, out hunters, out woodcutters, out miners, out builders, out army, out trainees, out idle);
        string weaponStock = FormatStoreWeaponStock(fInst);

        if (lx < 68) {
            if (hasCostBox) {
                return new HoverTooltipInfo {
                    Key = "hud:cost",
                    Title = "CONSTRUCTION COST",
                    Subtitle = "Required Resources",
                    Body = "Resources needed to build or craft the currently highlighted item."
                };
            }
            string trainPart = trainees > 0 ? string.Format("  |  Training: {0}", trainees) : "";
            return new HoverTooltipInfo {
                Key = "hud:pop",
                Title = "POPULATION & WORKFORCE",
                Subtitle = string.Format("Tribesmen: {0} / Housing: {1}  •  Idle: {2}", pop, cap, idle),
                Body = string.Format(
                    "Foragers: {0}  |  Woodcutters: {1}  |  Miners: {2}\nBuilders: {3}  |  Army: {4}  |  Idle: {5}{6}\n{7}",
                    foragers + hunters, woodcutters, miners, builders, army, idle, trainPart, weaponStock)
            };
        }
        if (lx < 112) {
            string hunterPart = hunters > 0 ? string.Format("  |  Hunters: {0}", hunters) : "";
            return new HoverTooltipInfo {
                Key = "hud:food",
                Title = "FOOD",
                Subtitle = string.Format("Stockpile: {0}  •  Foragers: {1}", food, foragers + hunters),
                Body = string.Format(
                    "Keeps villagers fed and healthy. Gather berries, fish, or hunt.\nForagers: {0}{1}  |  Idle: {2}",
                    foragers, hunterPart, idle)
            };
        }
        if (lx < 156) {
            return new HoverTooltipInfo {
                Key = "hud:wood",
                Title = "WOOD",
                Subtitle = string.Format("Stockpile: {0}  •  Woodcutters: {1}", wood, woodcutters),
                Body = string.Format(
                    "Primary building timber for Huts, Stores & structures.\nWoodcutters: {0}  |  Builders: {1}  |  Idle: {2}",
                    woodcutters, builders, idle)
            };
        }
        if (lx < 198) {
            return new HoverTooltipInfo {
                Key = "hud:stones",
                Title = "STONES",
                Subtitle = string.Format("Stockpile: {0}  •  Miners: {1}", stone, miners),
                Body = string.Format(
                    "Mined from rock quarries for buildings, towers & throwing stones.\nMiners: {0}  |  Idle: {1}\n{2}",
                    miners, idle, weaponStock)
            };
        }
        return new HoverTooltipInfo {
            Key = "hud:bones",
            Title = "BONES",
            Subtitle = string.Format("Stockpile: {0}  •  Hunters: {1}  •  Army: {2}", bones, hunters, army),
            Body = string.Format(
                "Obtained by hunting animals for bone weapons & upgrades.\nHunters: {0}  |  Army: {1}  |  Idle: {2}\n{3}",
                hunters, army, idle, weaponStock)
        };
    }

    private HoverTooltipInfo ResolveUnitPanelTooltip(f fInst, int lx, int ly) {
        int uId = fInst.f_l__B;
        if (uId <= 0) uId = fInst.f_k__B;
        sbyte[] fe = fInst.f_e__Arr_B;
        string name = GetUnitName(fInst, uId);
        int hp = (fe != null && uId > 0) ? (fe[1919 + uId] & 0xFF) : 0;
        int maxHp = (fe != null && uId > 0) ? Math.Max(1, fe[6767 + uId] & 0xFF) : 1;
        int age = (fe != null && uId > 0) ? (fe[1414 + uId] & 0xFF) : 0;

        if (lx < 76) {
            return new HoverTooltipInfo {
                Key = "unit:bio:" + uId,
                Title = name,
                Subtitle = string.Format("Age: {0}  |  Gender, Age & Happiness", age),
                Body = "Happy villagers work faster and reproduce in Huts. Keep them fed, rested, and safe!"
            };
        }
        if (lx < 118) {
            if (ly < 21) {
                return new HoverTooltipInfo {
                    Key = "unit:hp:" + uId,
                    Title = "LIFEBAR & MAX HITPOINTS",
                    Subtitle = string.Format("HP: {0} / {1}", hp, maxHp),
                    Body = "Current health vs. maximum vitality. Injured villagers heal by resting in Huts or via a Shaman."
                };
            }
            if (ly < 36) {
                return new HoverTooltipInfo {
                    Key = "unit:hunger",
                    Title = "HUNGER",
                    Subtitle = "Food & Nourishment",
                    Body = "When low, villagers stop working to seek food. Build a Kitchen with a cook to keep everyone full."
                };
            }
            return new HoverTooltipInfo {
                Key = "unit:tired",
                Title = "TIREDNESS",
                Subtitle = "Energy & Stamina",
                Body = "Depletes while working and fighting. Build Huts so tired villagers can sleep and recover."
            };
        }
        if (lx < 150) {
            if (ly < 26) {
                return new HoverTooltipInfo {
                    Key = "unit:cargo",
                    Title = "CARGO",
                    Subtitle = "Carried Resource",
                    Body = "Shows wood, food, stones, or bones this villager is currently carrying to the Store."
                };
            }
            return new HoverTooltipInfo {
                Key = "unit:task",
                Title = "CURRENT TASK",
                Subtitle = "Active Order",
                Body = "Displays what this villager is currently doing (Idle, Gathering, Building, Resting, or Fighting)."
            };
        }
        if (lx < 185) {
            if (ly < 26) {
                return new HoverTooltipInfo {
                    Key = "unit:weapon",
                    Title = "WEAPON",
                    Subtitle = "Equipped Gear & Attack",
                    Body = "Equipped melee or throwing weapon. Craft weapons at an Armoury and collect them from the Store."
                };
            }
            return new HoverTooltipInfo {
                Key = "unit:state",
                Title = "ACTIVITY / REST STATUS",
                Subtitle = "Current State",
                Body = "Zzz indicates the villager is idle or resting. Click anywhere on the map to assign them a task."
            };
        }
        if (lx < 213) {
            if (ly < 26) {
                return new HoverTooltipInfo {
                    Key = "unit:combat",
                    Title = "BEST COMBAT SKILL",
                    Subtitle = "Melee / Throwing Mastery",
                    Body = "Higher combat skill deals more damage. Train armed villagers in a Gym or Throwing Range."
                };
            }
            return new HoverTooltipInfo {
                Key = "unit:civil",
                Title = "BEST CIVIL SKILL",
                Subtitle = "Building & Crafting",
                Body = "Determines speed at building, repairing, gathering, and crafting weapons."
            };
        }
        if (ly < 26) {
            return new HoverTooltipInfo {
                Key = "unit:speed",
                Title = "SPEED",
                Subtitle = "Movement Rate",
                Body = "How fast this villager walks and runs across the valley."
            };
        }
        return new HoverTooltipInfo {
            Key = "unit:work",
            Title = "WORK PROFICIENCY",
            Subtitle = "Gathering & Repair Skill",
            Body = "Increases how quickly this villager harvests trees, berries, stone, and repairs structures."
        };
    }

    private HoverTooltipInfo ResolveBottomBarTooltip(f fInst, int lx, int vy) {
        if (vy >= 292 && lx < 34) {
            bool isMenu = (fInst.f_w__B == 2 || fInst.f_w__B == 4);
            return new HoverTooltipInfo {
                Key = isMenu ? "bot:confirm" : "bot:actions",
                Title = isMenu ? "CONFIRM SELECTION" : "TRIBE ACTIONS MENU",
                Subtitle = "Hotkey: Q or Enter",
                Body = isMenu ? "Activate the currently highlighted command or building." : "Open the Build, Rally, Call to Arms, and Tribe Roster menu."
            };
        }
        if (vy >= 292 && lx >= 206) {
            return new HoverTooltipInfo {
                Key = "bot:back",
                Title = fInst.f_w__B == 0 ? "PAUSE / GAME MENU" : "BACK / CANCEL",
                Subtitle = "Hotkey: E, Esc, or Right-Click",
                Body = fInst.f_w__B == 0 ? "Open Save, Load, Options, and Pause menu." : "Cancel current mode or close the command bar."
            };
        }

        // Open Action / Build / Building-Command Strip
        if (fInst.f_w__B == 2 || fInst.f_w__B == 4) {
            int visCount = Math.Max(1, fInst.f_aW__I);
            int totalCount = Math.Max(0, (int)fInst.f_ar__B);
            if (totalCount > 0 && fInst.f_r__Arr_B != null) {
                int slotW = f.f_aV__I > 8 ? f.f_aV__I : 34;
                int startX = fInst.f_aY__I > 0 ? fInst.f_aY__I : 34;
                int slot = (lx - startX) / slotW;
                if (slot >= 0 && slot < visCount) {
                    int idx = fInst.f_aX__I + slot;
                    if (idx >= 0 && idx < totalCount && idx < fInst.f_r__Arr_B.Length) {
                        return ResolveStripIconTooltip(fInst, fInst.f_r__Arr_B[idx]);
                    }
                }
            }
            return default(HoverTooltipInfo);
        }

        if (vy >= 292) {
            if (lx >= 90 && lx < 120) {
                return new HoverTooltipInfo { Key = "bot:prev", Title = "PREVIOUS VILLAGER", Subtitle = "Hotkey: 7", Body = "Jump camera and select the previous tribe member." };
            }
            if (lx >= 120 && lx < 152) {
                return new HoverTooltipInfo { Key = "bot:next", Title = "NEXT VILLAGER", Subtitle = "Hotkey: 9", Body = "Jump camera and select the next tribe member." };
            }
            if (lx >= 162 && lx < 204) {
                return new HoverTooltipInfo { Key = "bot:map", Title = "TACTICAL WORLD MAP", Subtitle = "Hotkey: 3 or M", Body = "Open full-valley map showing terrain, tribe, and enemies." };
            }
        }
        return default(HoverTooltipInfo);
    }

    private HoverTooltipInfo ResolveStripIconTooltip(f fInst, sbyte iconCode) {
        // Negative icon code = villager in roster / inside building
        if (iconCode < 0) {
            int uId = -iconCode;
            string name = GetUnitName(fInst, uId);
            int hp = fInst.f_e__Arr_B != null ? (fInst.f_e__Arr_B[1919 + uId] & 0xFF) : 0;
            int maxHp = fInst.f_e__Arr_B != null ? Math.Max(1, fInst.f_e__Arr_B[6767 + uId] & 0xFF) : 1;
            return new HoverTooltipInfo {
                Key = "strip:unit:" + uId,
                Title = name,
                Subtitle = string.Format("HP: {0}/{1}  |  Click to Select", hp, maxHp),
                Body = "Click to jump to and select this tribe member."
            };
        }

        // Building construction list (activePanels[6] != 0)
        if (fInst.f_a__Arr_Z != null && fInst.f_a__Arr_Z[6] != 0) {
            int bType = iconCode;
            return new HoverTooltipInfo {
                Key = "strip:bld:" + bType,
                Title = GetBuildingName(bType),
                Subtitle = "Click to Select  |  Click Again to Place",
                Body = GetBuildingDesc(bType)
            };
        }

        // Main Action / Building Command Icons
        switch (iconCode) {
            case 10: return new HoverTooltipInfo { Key = "cmd:10", Title = "BUILD", Subtitle = "Construct Tribe Structures", Body = "Open the building catalog to construct Huts, Stores, Kitchens, Armouries, and more." };
            case 11: return new HoverTooltipInfo { Key = "cmd:11", Title = "FORM UP!", Subtitle = "Rally Warriors", Body = "Gather all available armed warriors to a chosen rally point on the map." };
            case 12: return new HoverTooltipInfo { Key = "cmd:12", Title = "CALL TO ARMS!", Subtitle = "Emergency Defense", Body = "Summon tribespeople to defend the camp against enemies and predators." };
            case 13: return new HoverTooltipInfo { Key = "cmd:13", Title = "VILLAGERS", Subtitle = "Tribe Roster", Body = "Browse every member of your tribe to inspect stats or jump straight to them." };
            case 14: return new HoverTooltipInfo { Key = "cmd:14", Title = "DISMISS", Subtitle = "End Formation", Body = "Release rallied warriors so they return to normal duties." };
            case 15: return new HoverTooltipInfo { Key = "cmd:15", Title = "BACK TO WORK", Subtitle = "Resume Duties", Body = "Send idle or alarmed villagers back to gathering and building." };
            case 16: return new HoverTooltipInfo { Key = "cmd:16", Title = "UPGRADE", Subtitle = "Improve Building", Body = "Upgrade this structure to unlock higher capacity, durability, and faster benefits." };
            case 17: return new HoverTooltipInfo { Key = "cmd:17", Title = "DEMOLISH", Subtitle = "Remove Structure", Body = "Tear down this building to clear space on the map." };
            case 18: return new HoverTooltipInfo { Key = "cmd:18", Title = "GET OUT!", Subtitle = "Evacuate Building", Body = "Order all villagers currently inside this building to step outside." };
            case 19: return new HoverTooltipInfo { Key = "cmd:19", Title = "HEALING SPELL", Subtitle = "Shaman Magic", Body = "Restore health to injured tribe members." };
            case 20: return new HoverTooltipInfo { Key = "cmd:20", Title = "DEFENCE SPELL", Subtitle = "Shaman Magic", Body = "Temporarily boost tribe defense in battle." };
            case 21: return new HoverTooltipInfo { Key = "cmd:21", Title = "LOVE POTION", Subtitle = "Shaman Magic", Body = "Boosts villager happiness and encourages tribe growth." };
            case 22: return new HoverTooltipInfo { Key = "cmd:22", Title = "DISEASE SPELL", Subtitle = "Shaman Magic", Body = "Weakens enemy tribesmen in the target area." };
            case 25: return new HoverTooltipInfo { Key = "cmd:25", Title = "INFO DISPLAY", Subtitle = "Toggle Overhead Icons", Body = "Cycles overhead status bubbles & lifebars: All, Selected Only, or None." };
            case 26: return new HoverTooltipInfo { Key = "cmd:26", Title = "CANCEL UPGRADE", Subtitle = "Abort Upgrade", Body = "Cancel the active upgrade on this building." };
            case 27: return new HoverTooltipInfo { Key = "cmd:27", Title = "REPAIR", Subtitle = "Fix Damaged Building", Body = "Schedule a builder to repair this structure back to full hitpoints." };
            case 28: return new HoverTooltipInfo { Key = "cmd:28", Title = "CANCEL REPAIR", Subtitle = "Abort Repair", Body = "Cancel the current repair order on this building." };
            case 29: return new HoverTooltipInfo { Key = "cmd:29", Title = "UNLOAD", Subtitle = "Drop Cargo", Body = "Drop carried resources or equipment." };
            default:
                if (iconCode >= 0 && iconCode <= 8) {
                    string wName = GetShortString(12 + iconCode, "WEAPON / TRAP");
                    return new HoverTooltipInfo {
                        Key = "cmd:wpn:" + iconCode,
                        Title = wName,
                        Subtitle = "Craft or Equip Gear",
                        Body = "Use Up/Down to set quantity or click to craft/equip this weapon or trap."
                    };
                }
                return new HoverTooltipInfo {
                    Key = "cmd:other:" + iconCode,
                    Title = "COMMAND",
                    Subtitle = "Click to Select / Confirm",
                    Body = "Click once to highlight, click again or press Enter to activate."
                };
        }
    }

    private HoverTooltipInfo ResolveMapTileTooltip(f fInst, int tx, int ty) {
        if (fInst.f_c__Arr_Arr_B == null || ty < 0 || ty >= fInst.f_d__S || tx < 0 || tx >= fInst.f_c__S)
            return default(HoverTooltipInfo);

        // Fog of war values from f.m_a___II_B: 0 = currently visible, 1 = explored shroud, 2 = unexplored black fog
        sbyte fog = (fInst.f_s__Z != 0) ? (sbyte)0 : fInst.m_a___II_B(tx, ty);
        if (fog == 2) {
            return default(HoverTooltipInfo);
        }

        sbyte obj = ((sbyte[])fInst.f_c__Arr_Arr_B[ty])[tx];
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe == null || obj == 0) return default(HoverTooltipInfo);

        // Tribe Unit (1..50)
        if (obj >= 1 && obj <= 50) {
            string name = GetUnitName(fInst, obj);
            int hp = fe[1919 + obj] & 0xFF;
            int maxHp = Math.Max(1, fe[6767 + obj] & 0xFF);
            int age = fe[1414 + obj] & 0xFF;
            string role;
            string body = "Left-click to select, then click any tile, tree, berry bush, or building to give an order.";
            if (age < 12) {
                role = "Child";
            } else if (ArmyVisuals.IsUnitInTraining(fInst, obj)) {
                role = ArmyVisuals.GetTrainingProgressLabel(fInst, obj);
                body = "Assigned to military training (not counted as idle). Wait for rounds to complete or click to reassign.";
            } else if (ArmyVisuals.IsTrainedArmySoldier(fInst, obj)) {
                role = "Army • " + ArmyVisuals.GetArmySpecialtyLabel(fInst, obj);
                body = "Trained Army soldier (not idle). Wearing tribal war gear — left-click to select & command in battle.";
            } else {
                role = "Tribe Villager";
            }
            return new HoverTooltipInfo {
                Key = "map:u:" + obj,
                Title = name,
                Subtitle = string.Format("{0}  |  Age: {1}  |  HP: {2}/{3}", role, age, hp, maxHp),
                Body = body
            };
        }

        // Enemy / Wild Animal (51..100) — only visible when not under shroud
        if (obj >= 51 && obj <= 100) {
            if (fog != 0) return default(HoverTooltipInfo);
            int hp = fe[1919 + obj] & 0xFF;
            int maxHp = Math.Max(1, fe[6767 + obj] & 0xFF);
            return new HoverTooltipInfo {
                Key = "map:e:" + obj,
                Title = "WILD BEAST / ENEMY",
                Subtitle = string.Format("Hostile  |  HP: {0}/{1}", hp, maxHp),
                Body = "Dangerous creature or rival cannibal! Select armed warriors and click to attack."
            };
        }

        // Tribe Building (-1..-30)
        if (obj <= -1 && obj >= -30) {
            int bIdx = -obj;
            int bType = fe[8749 + bIdx] & 0xFF;
            int hp = fe[8505 + bIdx] & 0xFF;
            int maxHp = Math.Max(1, fe[8566 + bIdx] & 0xFF);
            int lvl = Math.Max(1, fe[9115 + bIdx] & 0xFF);
            string status = hp < maxHp ? "Under Construction / Damaged" : ("Level " + lvl);
            string desc = GetBuildingDesc(bType);
            if (bType == 1 || bType == 5) {
                int cap = lvl >= 2 ? 7 : 5;
                desc += string.Format("\nTraining Cap at Lv {0}: Skill {1} ({2}).", lvl, cap, lvl >= 2 ? "3 chevrons max" : "1 chevron; upgrade to Lv 2 for 3 chevrons");
            }
            return new HoverTooltipInfo {
                Key = "map:b:" + bIdx,
                Title = GetBuildingName(bType),
                Subtitle = string.Format("{0}  |  HP: {1}/{2}", status, hp, maxHp),
                Body = desc
            };
        }

        // Enemy Building (-31..-60)
        if (obj <= -31 && obj >= -60) {
            int bIdx = -obj;
            int bType = fe[8749 + bIdx] & 0xFF;
            int hp = fe[8505 + bIdx] & 0xFF;
            int maxHp = Math.Max(1, fe[8566 + bIdx] & 0xFF);
            return new HoverTooltipInfo {
                Key = "map:eb:" + bIdx,
                Title = "ENEMY " + GetBuildingName(bType),
                Subtitle = string.Format("Hostile Structure  |  HP: {0}/{1}", hp, maxHp),
                Body = "Rival tribe structure. Order warriors to destroy it!"
            };
        }

        // Natural Resource Deposit (< -60)
        if (obj < -60) {
            int resKind = (-obj) - 60;
            string title = "NATURAL RESOURCE";
            string sub = "Harvestable Deposit";
            string body = "Select a villager and click here to gather resources for your tribe.";
            if (resKind <= 20) {
                title = "TREES / BERRIES / STONE";
                body = "Select a villager and left-click to harvest food, wood, or stone from this spot.";
            }
            return new HoverTooltipInfo {
                Key = "map:res:" + tx + ":" + ty,
                Title = title,
                Subtitle = sub,
                Body = body
            };
        }

        return default(HoverTooltipInfo);
    }

    /// <summary>
    /// Renders an authentic Prehistoric Tribes parchment & carved-stone tooltip box near the cursor.
    /// Automatically scales proportions for 100%-200%+ Windows 4K DPI displays.
    /// </summary>
    public void DrawPrehistoricTooltip(Graphics g, HoverTooltipInfo info, Point mouseClientPos, Rectangle clampBounds, float alpha, float dpiScale) {
        if (info.IsEmpty || alpha <= 0.02f) return;
        if (dpiScale < 1.0f) dpiScale = 1.0f;

        int a = Math.Max(0, Math.Min(255, (int)(alpha * 255f)));
        int maxTextW = (int)(290 * dpiScale);
        int padX = (int)(12 * dpiScale);
        int padY = (int)(9 * dpiScale);
        int bdr = Math.Max(2, (int)Math.Round(2 * dpiScale));

        SizeF titleSz = g.MeasureString(info.Title, _titleFont, maxTextW);
        SizeF subSz = string.IsNullOrEmpty(info.Subtitle) ? SizeF.Empty : g.MeasureString(info.Subtitle, _subFont, maxTextW);
        SizeF bodySz = string.IsNullOrEmpty(info.Body) ? SizeF.Empty : g.MeasureString(info.Body, _bodyFont, maxTextW);

        int boxW = (int)Math.Ceiling(Math.Max(titleSz.Width, Math.Max(subSz.Width, bodySz.Width))) + padX * 2 + (int)(6 * dpiScale);
        int boxH = padY * 2 + (int)Math.Ceiling(titleSz.Height)
                 + (subSz.Height > 0 ? (int)Math.Ceiling(subSz.Height) + (int)(3 * dpiScale) : 0)
                 + (bodySz.Height > 0 ? (int)Math.Ceiling(bodySz.Height) + (int)(6 * dpiScale) : 0);

        // Smart positioning near mouse cursor (prefer bottom-right, flip smoothly if near edge)
        int edgePad = (int)(8 * dpiScale);
        int bx = mouseClientPos.X + (int)(18 * dpiScale);
        int by = mouseClientPos.Y + (int)(20 * dpiScale);
        if (bx + boxW > clampBounds.Right - edgePad) bx = mouseClientPos.X - boxW - (int)(14 * dpiScale);
        if (by + boxH > clampBounds.Bottom - edgePad) by = mouseClientPos.Y - boxH - (int)(14 * dpiScale);
        bx = Math.Max(clampBounds.Left + edgePad, Math.Min(clampBounds.Right - boxW - edgePad, bx));
        by = Math.Max(clampBounds.Top + edgePad, Math.Min(clampBounds.Bottom - boxH - edgePad, by));

        Rectangle box = new Rectangle(bx, by, boxW, boxH);
        int shOff = (int)(4 * dpiScale);
        Rectangle shadow = new Rectangle(bx + shOff, by + shOff, boxW, boxH);

        var prevSmooth = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        // Soft drop shadow
        using (var shBr = new SolidBrush(Color.FromArgb((int)(a * 0.55f), 12, 8, 4))) {
            g.FillRectangle(shBr, shadow);
        }

        // Authentic warm prehistoric parchment gradient (matches game's BUILD / HUT / MUMBO panels)
        using (var bgBr = new LinearGradientBrush(box,
            Color.FromArgb(a, 232, 209, 134),
            Color.FromArgb(a, 198, 168, 92), 90f)) {
            g.FillRectangle(bgBr, box);
        }

        // Carved sandstone highlight (top/left) & recessed shadow (bottom/right) bevels
        using (var hiPen = new Pen(Color.FromArgb(a, 248, 234, 174), bdr))
        using (var loPen = new Pen(Color.FromArgb(a, 134, 104, 50), bdr))
        using (var outPen = new Pen(Color.FromArgb(a, 38, 26, 12), bdr)) {
            g.DrawLine(hiPen, box.Left + bdr, box.Top + bdr, box.Right - bdr, box.Top + bdr);
            g.DrawLine(hiPen, box.Left + bdr, box.Top + bdr, box.Left + bdr, box.Bottom - bdr);
            g.DrawLine(loPen, box.Left + bdr, box.Bottom - bdr, box.Right - bdr, box.Bottom - bdr);
            g.DrawLine(loPen, box.Right - bdr, box.Top + bdr, box.Right - bdr, box.Bottom - bdr);
            g.DrawRectangle(outPen, box);
        }

        // Subtle stone corner rivets (native prehistoric UI touch)
        using (var rivetBr = new SolidBrush(Color.FromArgb(a, 92, 68, 32))) {
            int rs = Math.Max(3, (int)Math.Round(3 * dpiScale));
            int ro = (int)(4 * dpiScale);
            g.FillRectangle(rivetBr, box.Left + ro, box.Top + ro, rs, rs);
            g.FillRectangle(rivetBr, box.Right - ro - rs, box.Top + ro, rs, rs);
            g.FillRectangle(rivetBr, box.Left + ro, box.Bottom - ro - rs, rs, rs);
            g.FillRectangle(rivetBr, box.Right - ro - rs, box.Bottom - ro - rs, rs, rs);
        }

        int curY = by + padY;
        int inkOff = Math.Max(1, (int)Math.Round(dpiScale));

        // Bold golden-yellow uppercase title with crisp dark ink outline/shadow (matching game HUD headers)
        using (var titleShadow = new SolidBrush(Color.FromArgb(a, 38, 24, 8)))
        using (var titleBrush = new SolidBrush(Color.FromArgb(a, 255, 224, 72))) {
            RectangleF tr = new RectangleF(bx + padX, curY, boxW - padX * 2, titleSz.Height + 2);
            RectangleF trSh1 = new RectangleF(tr.X + inkOff, tr.Y + inkOff, tr.Width, tr.Height);
            RectangleF trSh2 = new RectangleF(tr.X - inkOff, tr.Y, tr.Width, tr.Height);
            RectangleF trSh3 = new RectangleF(tr.X, tr.Y - inkOff, tr.Width, tr.Height);
            g.DrawString(info.Title, _titleFont, titleShadow, trSh1);
            g.DrawString(info.Title, _titleFont, titleShadow, trSh2);
            g.DrawString(info.Title, _titleFont, titleShadow, trSh3);
            g.DrawString(info.Title, _titleFont, titleBrush, tr);
        }
        curY += (int)Math.Ceiling(titleSz.Height) + (int)(1 * dpiScale);

        if (!string.IsNullOrEmpty(info.Subtitle)) {
            using (var subBr = new SolidBrush(Color.FromArgb(a, 108, 62, 16))) {
                g.DrawString(info.Subtitle, _subFont, subBr, new RectangleF(bx + padX, curY, boxW - padX * 2, subSz.Height + 2));
            }
            curY += (int)Math.Ceiling(subSz.Height) + (int)(3 * dpiScale);
        }

        if (!string.IsNullOrEmpty(info.Body)) {
            // Thin carved divider line
            using (var divPen = new Pen(Color.FromArgb((int)(a * 0.45f), 112, 84, 38), Math.Max(1, (int)Math.Round(dpiScale)))) {
                g.DrawLine(divPen, bx + padX, curY, bx + boxW - padX, curY);
            }
            curY += (int)(4 * dpiScale);
            using (var bodyBr = new SolidBrush(Color.FromArgb(a, 42, 28, 12))) {
                g.DrawString(info.Body, _bodyFont, bodyBr, new RectangleF(bx + padX, curY, boxW - padX * 2, bodySz.Height + 4));
            }
        }

        g.SmoothingMode = prevSmooth;
    }
}
