using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

public struct SaveSlotInfo {
    public int Slot;
    public bool Exists;
    public int Kind; // 1 = Campaign, 2 = Freeplay
    public int Mission;
    public string MissionName;
    public string DisplayTime;
    public string Tag;
    public int Pop;
    public int Cap;
    public int Food;
    public int Wood;
    public int Stone;
    public int Bones;
    public float CamX;
    public float CamY;
    public bool HasCam;
}

/// <summary>
/// Manages 10 independent save slots (saves/slot_01.rms .. slot_10.rms + .meta)
/// plus instant Quick Save (Slot 1, mirrored to the native Continue store).
/// </summary>
public static class SaveSlotManager {
    public const int SlotCount = 10;
    public const int QuickSaveSlot = 1;
    public static int ActiveSlot = QuickSaveSlot;

    public static void PrepareNewGameSlot(int slot) {
        if (slot < 1 || slot > SlotCount) slot = QuickSaveSlot;
        ActiveSlot = slot;
        // Clear only the chosen slot so the new game starts clean in that slot without touching other slots.
        DeleteSlot(slot);
    }

    private static string SavesDir {
        get {
            string dir = Path.Combine(JRuntime.BaseDir, "saves");
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string GetStoreName(int slot) {
        return string.Format("slot_{0:D2}", slot);
    }

    public static string GetRmsPath(int slot) {
        return Path.Combine(SavesDir, GetStoreName(slot) + ".rms");
    }

    public static string GetMetaPath(int slot) {
        return Path.Combine(SavesDir, GetStoreName(slot) + ".meta");
    }

    public static string GetMissionDisplayName(int mission, int kind) {
        if (kind == 2 || mission >= 7) {
            int mapNum = Math.Max(1, mission - 6);
            return "Freeplay Map " + mapNum;
        }
        return "Campaign Mission " + (mission + 1);
    }

    private static void ReadTribeSnapshot(f fInst, out int pop, out int cap, out int food, out int wood, out int stone, out int bones) {
        pop = 0; cap = 0; food = 0; wood = 0; stone = 0; bones = 0;
        if (fInst == null || fInst.f_a__Arr_Arr_S == null || fInst.f_a__Arr_Arr_S.Length == 0) return;
        short[] s0 = fInst.f_a__Arr_Arr_S[0] as short[];
        if (s0 == null) return;

        // Match the top HUD resource mapping (f_a__Arr_S[146] table -> fallback indices 1..4)
        int iFood = 1, iWood = 2, iStone = 3, iBones = 4;
        if (fInst.f_a__Arr_S != null && fInst.f_a__Arr_S.Length > 146 && fInst.f_a__Arr_B != null) {
            int resMapBase = fInst.f_a__Arr_S[146];
            if (resMapBase >= 0 && resMapBase + 4 < fInst.f_a__Arr_B.Length) {
                iFood = fInst.f_a__Arr_B[resMapBase + 1] & 0xFF;
                iWood = fInst.f_a__Arr_B[resMapBase + 2] & 0xFF;
                iStone = fInst.f_a__Arr_B[resMapBase + 3] & 0xFF;
                iBones = fInst.f_a__Arr_B[resMapBase + 4] & 0xFF;
            }
        }
        if (iFood < s0.Length) food = s0[iFood];
        if (iWood < s0.Length) wood = s0[iWood];
        if (iStone < s0.Length) stone = s0[iStone];
        if (iBones < s0.Length) bones = s0[iBones];
        if (s0.Length > 11) pop = s0[11];
        if (s0.Length > 16) cap = s0[16];
        else if (s0.Length > 14) cap = s0[14];

        // Fallback count living units if s0[11] is 0
        if (pop <= 0 && fInst.f_e__Arr_B != null) {
            for (int u = 1; u <= 50; u++) {
                if ((fInst.f_e__Arr_B[1919 + u] & 0xFF) > 0) pop++;
            }
        }
    }

    /// <summary>
    /// Must be called on the game thread while gameplay is active (f_v__B == 1).
    /// </summary>
    public static bool SaveToSlot(f fInst, int slot, float camPxX, float camPxY, string tag, bool mirrorNativeContinue, out string statusMsg) {
        statusMsg = "Save failed";
        if (fInst == null || fInst.f_v__B != 1 || slot < 1 || slot > SlotCount) {
            statusMsg = "Can only save during active gameplay";
            return false;
        }

        int kind = (fInst.f_q__B < 7) ? 1 : 2;
        int mission = (int)fInst.f_q__B;
        int ok = 0;
        string storeName = GetStoreName(slot);

        try {
            JRecordStore.StoreNameOverride = storeName;
            ok = fInst.m_e___I_Z(kind);
        } catch (Exception ex) {
            statusMsg = "Save error: " + ex.Message;
            return false;
        } finally {
            JRecordStore.StoreNameOverride = null;
        }

        if (ok == 0 || !File.Exists(GetRmsPath(slot))) {
            statusMsg = "Failed to write Slot " + slot;
            return false;
        }

        // Mirror Quick Save into the native Continue slot (t1.rms / t2.rms) so Main Menu Continue stays up to date
        if (mirrorNativeContinue) {
            try {
                string nativeName = (fInst.f_b__Ljava_lang_String_ ?? "t") + kind;
                string safe = "";
                foreach (char c in nativeName) safe += char.IsLetterOrDigit(c) ? c : '_';
                string nativePath = Path.Combine(SavesDir, safe + ".rms");
                File.Copy(GetRmsPath(slot), nativePath, true);
                if (kind == 1 && fInst.f_t__B < 0) fInst.f_t__B = 0;
                if (kind == 2) fInst.f_W__Z = 1;
                fInst.m_e___I_Z(0);
            } catch { }
        }

        int pop, cap, food, wood, stone, bones;
        ReadTribeSnapshot(fInst, out pop, out cap, out food, out wood, out stone, out bones);
        DateTime now = DateTime.Now;
        string missionName = GetMissionDisplayName(mission, kind);
        string safeTag = string.IsNullOrEmpty(tag) ? (slot == QuickSaveSlot ? "Quick Save" : "Manual Save") : tag;

        try {
            string[] lines = new string[] {
                "Slot=" + slot,
                "Kind=" + kind,
                "Mission=" + mission,
                "MissionName=" + missionName,
                "DisplayTime=" + now.ToString("MMM dd, HH:mm", CultureInfo.InvariantCulture),
                "Tag=" + safeTag,
                "Pop=" + pop,
                "Cap=" + cap,
                "Food=" + food,
                "Wood=" + wood,
                "Stone=" + stone,
                "Bones=" + bones,
                "CamX=" + camPxX.ToString("0.##", CultureInfo.InvariantCulture),
                "CamY=" + camPxY.ToString("0.##", CultureInfo.InvariantCulture)
            };
            File.WriteAllLines(GetMetaPath(slot), lines);
        } catch { }

        ActiveSlot = slot;
        statusMsg = string.Format("{0} (Slot {1})  •  {2}  •  Pop {3}/{4}", safeTag, slot, missionName, pop, cap);
        return true;
    }

    /// <summary>
    /// Must be called on the game thread. Restores full mission state cleanly from the given slot.
    /// </summary>
    public static bool LoadFromSlot(f fInst, int slot, out float restoreCamX, out float restoreCamY, out bool hasCam, out string statusMsg) {
        restoreCamX = 0f;
        restoreCamY = 0f;
        hasCam = false;
        statusMsg = "Load failed";

        if (fInst == null || slot < 1 || slot > SlotCount) return false;
        string rmsPath = GetRmsPath(slot);
        if (!File.Exists(rmsPath)) {
            statusMsg = "Slot " + slot + " is empty";
            return false;
        }

        SaveSlotInfo info = ReadSlotInfo(slot);
        int kind = (info.Kind == 2) ? 2 : 1;
        string storeName = GetStoreName(slot);
        int ok = 0;

        try {
            JRecordStore.StoreNameOverride = storeName;
            ok = fInst.m_d___I_Z(kind);
        } catch (Exception ex) {
            statusMsg = "Load error: " + ex.Message;
            return false;
        } finally {
            JRecordStore.StoreNameOverride = null;
        }

        if (ok == 0) {
            statusMsg = "Could not load Slot " + slot;
            return false;
        }

        SanitizeLoadedState(fInst);

        // Transition cleanly into active RTS battlefield rendering
        fInst.m_a___ZZZZ_V(1, 1, 0, 0);
        fInst.f_w__B = 0;
        fInst.f_T__B = 0;
        fInst.f_Q__B = 28;
        fInst.f_v__B = 1;
        fInst.f_A__Z = 1;
        fInst.m_n____V();
        fInst.m_u____V();

        if (info.HasCam) {
            restoreCamX = info.CamX;
            restoreCamY = info.CamY;
            hasCam = true;
        }

        ActiveSlot = slot;
        string mName = !string.IsNullOrEmpty(info.MissionName) ? info.MissionName : GetMissionDisplayName(fInst.f_q__B, kind);
        statusMsg = string.Format("Loaded Slot {0}  •  {1}", slot, mName);
        return true;
    }

    /// <summary>
    /// Cleans any stale, dead, out-of-range, or cyclic building occupant linked-list nodes (fe[8993+b] -> fe[4545+u])
    /// so f.m_a___IB_V never indexes f_g__Arr_B with negative/corrupt slot numbers during map rendering.
    /// </summary>
    public static int SanitizeLoadedState(f fInst) {
        if (fInst == null || fInst.f_e__Arr_B == null) return 0;
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 8993 + 60 || fe.Length <= 4646 + 100) return 0;

        int fixedCount = 0;
        for (int b = 1; b <= 60; b++) {
            if (fe[8505 + b] <= 0) {
                if (fe[8993 + b] != 0 || fe[8932 + b] != 0) {
                    fe[8993 + b] = 0;
                    fe[8932 + b] = 0;
                    fixedCount++;
                }
                continue;
            }

            bool[] visited = new bool[101];
            int head = fe[8993 + b] & 0xFF;
            int cur = head;
            int newHead = 0;
            int prevValid = 0;
            int validCount = 0;
            bool removedAny = false;

            while (cur != 0) {
                if (cur < 1 || cur > 100 || visited[cur]) {
                    removedAny = true;
                    fixedCount++;
                    break;
                }
                visited[cur] = true;
                int next = fe[4545 + cur] & 0xFF;
                int hp = fe[1919 + cur] & 0xFF;
                sbyte uBld = fe[4444 + cur];
                sbyte uSlot = fe[4646 + cur];
                bool valid = (hp > 0 && uBld == (sbyte)b && uSlot >= 0 && uSlot < 11);

                if (valid) {
                    if (newHead == 0) {
                        newHead = cur;
                    } else {
                        fe[4545 + prevValid] = (sbyte)cur;
                    }
                    prevValid = cur;
                    validCount++;
                } else {
                    fe[4545 + cur] = 0;
                    removedAny = true;
                    fixedCount++;
                }
                cur = next;
            }

            if (prevValid > 0 && fe[4545 + prevValid] != 0) {
                fe[4545 + prevValid] = 0;
                removedAny = true;
            }
            if ((fe[8993 + b] & 0xFF) != newHead) {
                fe[8993 + b] = (sbyte)newHead;
                if (!removedAny) fixedCount++;
            }

            if (removedAny) {
                bool anyEntering = false;
                for (int u = 1; u <= 100; u++) {
                    if ((fe[1919 + u] & 0xFF) > 0 && fe[4444 + u] == (sbyte)b && fe[1313 + u] < 0) {
                        anyEntering = true;
                        break;
                    }
                }
                if (!anyEntering && (fe[8932 + b] & 0xFF) != validCount) {
                    fe[8932 + b] = (sbyte)validCount;
                }
            }
        }

        if (fe.Length > 6161 + 100) {
            for (int u = 1; u <= 100; u++) {
                if ((fe[1919 + u] & 0xFF) <= 0) continue;
                if (fe[2828 + u] == 80 && fe[4444 + u] < 0) {
                    fe[2828 + u] = 69;
                    if (fe[5050 + u] < 0) fe[5050 + u] = 0;
                    if ((fe[2929 + u] & 0xFF) != 41) {
                        fe[2929 + u] = 8;
                        fe[3030 + u] = 0;
                    }
                    if (fe[6161 + u] >= 2 && fe[4747 + u] == 0) {
                        fe[6161 + u] = 0;
                        fe[3131 + u] = fe[0 + u];
                        fe[3232 + u] = fe[101 + u];
                    }
                    fixedCount++;
                }
                if (fe[5050 + u] < 0) {
                    fe[5050 + u] = 0;
                    fixedCount++;
                }
            }
        }
        return fixedCount;
    }

    public static bool DeleteSlot(int slot) {
        if (slot < 1 || slot > SlotCount) return false;
        bool removed = false;
        try {
            string rms = GetRmsPath(slot);
            if (File.Exists(rms)) { File.Delete(rms); removed = true; }
            string meta = GetMetaPath(slot);
            if (File.Exists(meta)) { File.Delete(meta); removed = true; }
        } catch { }
        return removed;
    }

    public static SaveSlotInfo ReadSlotInfo(int slot) {
        var info = new SaveSlotInfo {
            Slot = slot,
            Exists = false,
            Kind = 1,
            Mission = 0,
            MissionName = "",
            DisplayTime = "",
            Tag = slot == QuickSaveSlot ? "Quick Save" : "Save Slot"
        };
        if (slot < 1 || slot > SlotCount) return info;

        string rmsPath = GetRmsPath(slot);
        if (!File.Exists(rmsPath)) return info;
        info.Exists = true;
        info.DisplayTime = File.GetLastWriteTime(rmsPath).ToString("MMM dd, HH:mm", CultureInfo.InvariantCulture);
        info.MissionName = "Saved Tribe";

        string metaPath = GetMetaPath(slot);
        if (!File.Exists(metaPath)) return info;

        try {
            string[] lines = File.ReadAllLines(metaPath);
            bool gotX = false, gotY = false;
            foreach (string raw in lines) {
                int eq = raw.IndexOf('=');
                if (eq <= 0) continue;
                string k = raw.Substring(0, eq).Trim();
                string v = raw.Substring(eq + 1).Trim();
                int iv; float fv;
                if (k == "Kind" && int.TryParse(v, out iv)) info.Kind = iv;
                else if (k == "Mission" && int.TryParse(v, out iv)) info.Mission = iv;
                else if (k == "MissionName") info.MissionName = v;
                else if (k == "DisplayTime") info.DisplayTime = v;
                else if (k == "Tag") info.Tag = v;
                else if (k == "Pop" && int.TryParse(v, out iv)) info.Pop = iv;
                else if (k == "Cap" && int.TryParse(v, out iv)) info.Cap = iv;
                else if (k == "Food" && int.TryParse(v, out iv)) info.Food = iv;
                else if (k == "Wood" && int.TryParse(v, out iv)) info.Wood = iv;
                else if (k == "Stone" && int.TryParse(v, out iv)) info.Stone = iv;
                else if (k == "Bones" && int.TryParse(v, out iv)) info.Bones = iv;
                else if (k == "CamX" && float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out fv)) { info.CamX = fv; gotX = true; }
                else if (k == "CamY" && float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out fv)) { info.CamY = fv; gotY = true; }
            }
            info.HasCam = gotX && gotY;
        } catch { }

        return info;
    }

    public static List<SaveSlotInfo> ListAllSlots() {
        var list = new List<SaveSlotInfo>(SlotCount);
        for (int s = 1; s <= SlotCount; s++) {
            list.Add(ReadSlotInfo(s));
        }
        return list;
    }
}
