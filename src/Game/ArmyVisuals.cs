using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;

/// <summary>
/// Shared helper for Military Training state detection, continuous training automation,
/// Army classification, live villager job badges, trapped-unit pocket rescue,
/// native Army uniform spritesheet swapping (pi0_05_army.png / pi0_05_army_elite.png),
/// and training progress bar rendering.
/// Compatible with .NET Framework 4.0 (C# 5).
/// </summary>
public static class ArmyVisuals {
    public static int ActiveArmyClothesTier = 0;

    private static JImage _armyClothesSheet;
    private static bool _armyClothesAttempted;
    private static JImage _eliteClothesSheet;
    private static bool _eliteClothesAttempted;

    // Auto-training queue per villager slot (1..50): keeps training round after round until graduating to Army Warrior (bestSkill >= 5)
    private static readonly int[] _autoTrainBuildingSlot = new int[51];
    private static readonly int[] _autoTrainCooldown = new int[51];
    private static readonly int[] _autoTrainLastSkill = new int[51];
    private static readonly int[] _autoTrainStallCount = new int[51];

    public enum GatherResourceKind {
        None = 0,
        Wood = 1,
        Stone = 2,
        Food = 3,
        Hunt = 4,
        BuildRepair = 5
    }

    public struct VillagerWorkSnapshot {
        public int AutoTrainBld;
        public int AssignedBld;
        public GatherResourceKind GatherKind;
        public int WorkTileX;
        public int WorkTileY;
        public bool WasMarchingOrArmy;
        public bool WasIdle;
    }

    private struct HealErrand {
        public bool Active;
        public int SanctuarySlot;
        public VillagerWorkSnapshot Snapshot;
        public int TicksActive;
        public int StallTicks;
        public int RetryCooldown;
        public bool EnteredSanctuary;
    }

    private struct WeaponErrand {
        public bool Active;
        public int StoreSlot;
        public int WeaponCode;
        public int PrevWeapon;
        public VillagerWorkSnapshot Snapshot;
        public int TicksActive;
        public int StallTicks;
        public int BatchId;
        public bool AbortedOutOfStock;
        public bool NeedsDispatchAfterExit;
        public bool IsCallToArms;
    }

    private struct GatherTracker {
        public GatherResourceKind Kind;
        public int TargetX;
        public int TargetY;
        public sbyte TargetObj;
        public int SearchCooldown;
    }

    private static readonly HealErrand[] _healErrands = new HealErrand[51];
    private static readonly WeaponErrand[] _weaponErrands = new WeaponErrand[51];
    private static int _nextWeaponBatchId = 0;
    private static long _lastHealToastMs = 0;

    // Call-to-Arms auto-arming state per villager slot (1..50)
    private static bool _ctaWasActive = false;
    private static readonly bool[] _ctaHasSavedWork = new bool[51];
    private static readonly VillagerWorkSnapshot[] _ctaSavedWork = new VillagerWorkSnapshot[51];
    private static readonly bool[] _ctaStoneGatherActive = new bool[51];
    private static readonly int[] _ctaStoneGatherTicks = new int[51];
    private static int _ctaScanCooldown = 0;
    private static long _lastCtaArmToastMs = 0;

    // Depleted-resource gatherer tracker per villager slot (1..50)
    private static readonly GatherTracker[] _gatherTrackers = new GatherTracker[51];
    private static long _lastDepletedToastMs = 0;

    // Training building rally flags per building slot (1..30) + pending rally dispatch after building exit
    private static readonly bool[] _trainingRallySet = new bool[31];
    private static readonly int[] _trainingRallyX = new int[31];
    private static readonly int[] _trainingRallyY = new int[31];
    private static readonly bool[] _pendingRallyAfterExit = new bool[51];
    private static readonly int[] _pendingRallyX = new int[51];
    private static readonly int[] _pendingRallyY = new int[51];
    private static readonly int[] _pendingRallyTicks = new int[51];

    // Shift-click queued waypoints / chained orders per villager slot (1..50)
    private struct QueuedOrder {
        public int X;
        public int Y;
        public sbyte ObjVal;
    }
    private static readonly List<QueuedOrder>[] _queuedOrders = new List<QueuedOrder>[51];
    private static readonly int[] _queuedOrderCooldown = new int[51];

    // Trapped-unit rescue tracker per villager slot (1..50)
    private static int _rescueTickCounter = 0;
    private static readonly int[] _trappedStrike = new int[51];

    public static void BeginUnitSpriteDraw(f fInst) {
        if (fInst != null && fInst.f_v__B == 1 && fInst.f_Y__B == 29) {
            int u = fInst.f_aq__I;
            if (IsEliteArmySoldier(fInst, u)) {
                ActiveArmyClothesTier = 2;
                return;
            }
            if (IsTrainedArmySoldier(fInst, u)) {
                ActiveArmyClothesTier = 1;
                return;
            }
        }
        ActiveArmyClothesTier = 0;
    }

    public static void EndUnitSpriteDraw() {
        ActiveArmyClothesTier = 0;
    }

    public static JImage GetArmyClothesImage(int tier) {
        if (tier >= 2) {
            if (!_eliteClothesAttempted) {
                _eliteClothesAttempted = true;
                _eliteClothesSheet = JImage.CreateFromHdFile(76, 111, "pi0_05_army_elite.png");
            }
            if (_eliteClothesSheet != null) return _eliteClothesSheet;
        }
        if (!_armyClothesAttempted) {
            _armyClothesAttempted = true;
            _armyClothesSheet = JImage.CreateFromHdFile(76, 111, "pi0_05_army.png");
        }
        return _armyClothesSheet;
    }

    public static int GetTrainingBuildingType(f fInst, int u) {
        if (fInst == null || fInst.f_e__Arr_B == null || u < 1 || u > 50) return -1;
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 8749 + 30 || fe.Length <= 6161 + u) return -1;
        int bld = fe[4444 + u] & 0xFF;
        if (bld >= 1 && bld <= 30 && fe[8505 + bld] > 0) {
            int bType = fe[8749 + bld] & 0xFF;
            if (bType == 1 || bType == 5 || bType == 9) return bType;
        }
        int ordTarget = fe[4747 + u]; // signed sbyte: negative (-1..-30) = heading to/entering building
        if (ordTarget <= -1 && ordTarget >= -30) {
            int cand = -ordTarget;
            if (fe[8505 + cand] > 0) {
                int bType = fe[8749 + cand] & 0xFF;
                if (bType == 1 || bType == 5 || bType == 9) {
                    int sub = fe[2828 + u] & 0xFF;
                    int moveFlag = fe[6161 + u] & 0xFF;
                    bool destPointsToCand = false;
                    if (fInst.f_c__Arr_Arr_B != null && fe.Length > 3232 + u) {
                        int dX = fe[3131 + u] & 0xFF;
                        int dY = fe[3232 + u] & 0xFF;
                        if (dY < fInst.f_c__Arr_Arr_B.Length) {
                            sbyte[] dRow = fInst.f_c__Arr_Arr_B[dY] as sbyte[];
                            if (dRow != null && dX < dRow.Length && dRow[dX] == -cand) {
                                destPointsToCand = true;
                            }
                        }
                    }
                    if (moveFlag != 0 || sub == 83 || sub == 85 || !IsUnitOutsideOnMap(fInst, u) || destPointsToCand) {
                        return bType;
                    }
                }
            }
        }
        return -1;
    }

    public static bool IsPendingTrainingRally(int u) {
        return u >= 1 && u <= 50 && _pendingRallyAfterExit[u];
    }

    public static void ClearAutoTraining(int u) {
        if (u < 1 || u > 50) return;
        _autoTrainBuildingSlot[u] = 0;
        _autoTrainCooldown[u] = 0;
        _autoTrainLastSkill[u] = 0;
        _autoTrainStallCount[u] = 0;
    }

    public static void ClearAllAutoTraining() {
        Array.Clear(_autoTrainBuildingSlot, 0, _autoTrainBuildingSlot.Length);
        Array.Clear(_autoTrainCooldown, 0, _autoTrainCooldown.Length);
        Array.Clear(_autoTrainLastSkill, 0, _autoTrainLastSkill.Length);
        Array.Clear(_autoTrainStallCount, 0, _autoTrainStallCount.Length);
    }

    public static bool IsAutoTrainingAssigned(f fInst, int u) {
        if (fInst == null || fInst.f_e__Arr_B == null || u < 1 || u > 50) return false;
        int bld = _autoTrainBuildingSlot[u];
        if (bld < 1 || bld > 30) return false;
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 8749 + bld) return false;
        if ((fe[1919 + u] & 0xFF) <= 0 || (fe[1414 + u] & 0xFF) < 12) return false;
        if (fe[8505 + bld] <= 0) return false;
        int bType = fe[8749 + bld] & 0xFF;
        if (bType != 1 && bType != 5 && bType != 9) return false;
        return !HasCombatGraduationSkill(fInst, u);
    }

    private static bool IsActiveTrainingEngineState(f fInst, int u) {
        if (fInst == null || fInst.f_e__Arr_B == null || u < 1 || u > 50) return false;
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 7979 + u) return false;
        if ((fe[1919 + u] & 0xFF) <= 0) return false;
        if ((fe[1414 + u] & 0xFF) < 12) return false;

        int task = fe[6464 + u] & 0xFF;
        int substate = fe[2828 + u] & 0xFF;
        int icon = fe[2222 + u] & 0xFF;
        if ((task >= 61 && task <= 64) || task == 72) return true;
        if ((substate >= 61 && substate <= 64) || substate == 72) return true;
        if (icon == 14 || icon == 15) return true;

        if (GetTrainingBuildingType(fInst, u) > 0) return true;
        return false;
    }

    public static bool IsUnitInTraining(f fInst, int u) {
        if (IsActiveTrainingEngineState(fInst, u)) return true;
        return IsAutoTrainingAssigned(fInst, u);
    }

    /// <summary>
    /// Automatically re-dispatches villagers assigned to Gym (1), Range (5), or Pia Center (9)
    /// between rounds until they reach Red Army Warrior graduation (best combat skill >= 5).
    /// </summary>
    public static string UpdateAutoTraining(f fInst, Func<int, string> getUnitName) {
        if (fInst == null || fInst.f_v__B != 1 || fInst.f_e__Arr_B == null) {
            if (fInst == null || fInst.f_v__B != 1) ClearAllAutoTraining();
            return null;
        }
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 8749 + 30) return null;

        // Clear rally flags for any destroyed training buildings
        for (int bSlot = 1; bSlot <= 30; bSlot++) {
            if (_trainingRallySet[bSlot] && fe[8505 + bSlot] <= 0) {
                _trainingRallySet[bSlot] = false;
            }
        }

        string graduatedToast = null;
        for (int u = 1; u <= 50; u++) {
            int hpCheck = fe[1919 + u] & 0xFF;
            if (hpCheck <= 0) {
                _pendingRallyAfterExit[u] = false;
                _pendingRallyTicks[u] = 0;
            } else if (_pendingRallyAfterExit[u]) {
                _pendingRallyTicks[u]++;
                int pSub = fe[2828 + u] & 0xFF;
                if (IsUnitOutsideOnMap(fInst, u) && pSub != 87) {
                    int rxOut = _pendingRallyX[u];
                    int ryOut = _pendingRallyY[u];
                    _pendingRallyAfterExit[u] = false;
                    _pendingRallyTicks[u] = 0;
                    if ((fe[505 + u] & 0xFF) < 15) fe[505 + u] = 25;
                    DispatchUnitToTile(fInst, u, rxOut, ryOut, 0);
                } else if (_pendingRallyTicks[u] > 120) {
                    _pendingRallyAfterExit[u] = false;
                    _pendingRallyTicks[u] = 0;
                }
            }

            if (_healErrands[u].Active || _weaponErrands[u].Active) {
                continue;
            }
            int hp = fe[1919 + u] & 0xFF;
            int age = fe[1414 + u] & 0xFF;
            if (hp <= 0 || age < 12) {
                ClearAutoTraining(u);
                continue;
            }

            int task = fe[6464 + u] & 0xFF;
            int substate = fe[2828 + u] & 0xFF;
            int icon = fe[2222 + u] & 0xFF;
            int activeTarget = fe[4444 + u] & 0xFF;
            int orderedTarget = fe[4747 + u];

            int trainBld = 0;
            if (activeTarget >= 1 && activeTarget <= 30 && fe[8505 + activeTarget] > 0) {
                int bt = fe[8749 + activeTarget] & 0xFF;
                if (bt == 1 || bt == 5 || bt == 9) trainBld = activeTarget;
            } else if (orderedTarget < 0 && -orderedTarget <= 30) {
                int cand = -orderedTarget;
                if (fe[8505 + cand] > 0) {
                    int bt = fe[8749 + cand] & 0xFF;
                    if (bt == 1 || bt == 5 || bt == 9) trainBld = cand;
                }
            }

            int m, r, sp;
            int bestSkill = GetCombatSkills(fInst, u, out m, out r, out sp);

            if (trainBld > 0 && !HasCombatGraduationSkill(fInst, u)) {
                _autoTrainBuildingSlot[u] = trainBld;
                if (bestSkill > _autoTrainLastSkill[u]) {
                    _autoTrainLastSkill[u] = bestSkill;
                    _autoTrainStallCount[u] = 0;
                }
                _autoTrainCooldown[u] = 10;
                continue;
            }

            int queuedBld = _autoTrainBuildingSlot[u];
            if (queuedBld <= 0) continue;

            if (HasCombatGraduationSkill(fInst, u)) {
                int rX, rY;
                bool hasRally = TryGetTrainingRallyPoint(queuedBld, out rX, out rY);
                ClearAutoTraining(u);
                if (hasRally) {
                    if (IsUnitOutsideOnMap(fInst, u) && (fe[2828 + u] & 0xFF) != 87) {
                        if ((fe[505 + u] & 0xFF) < 15) fe[505 + u] = 25;
                        DispatchUnitToTile(fInst, u, rX, rY, 0);
                    } else {
                        _pendingRallyAfterExit[u] = true;
                        _pendingRallyX[u] = rX;
                        _pendingRallyY[u] = rY;
                        _pendingRallyTicks[u] = 0;
                    }
                } else if (IsUnitOutsideOnMap(fInst, u) && fe[4747 + u] == (sbyte)(-queuedBld)) {
                    fe[4747 + u] = 0;
                }
                if (graduatedToast == null && getUnitName != null) {
                    graduatedToast = hasRally
                        ? (getUnitName(u) + " graduated and marching to rally point!")
                        : (getUnitName(u) + " graduated to Army Warrior!");
                }
                continue;
            }

            if (bestSkill > _autoTrainLastSkill[u]) {
                _autoTrainLastSkill[u] = bestSkill;
                _autoTrainStallCount[u] = 0;
            }

            bool isTrainingState = (task >= 61 && task <= 64) || task == 72 ||
                                   (substate >= 61 && substate <= 64) || substate == 72 ||
                                   icon == 14 || icon == 15 || GetTrainingBuildingType(fInst, u) > 0;
            if (isTrainingState) {
                _autoTrainCooldown[u] = 10;
                continue;
            }

            // If unit has clearly moved onto an unrelated non-idle job (gathering/building/combat), cancel auto-train
            if (task != 69 && task != 0 && icon != 0) {
                ClearAutoTraining(u);
                continue;
            }

            // Standing idle between training rounds -> wait brief cooldown, then dispatch next round to queuedBld
            if (task == 69 && icon == 0 && substate == 0) {
                if (_autoTrainCooldown[u] > 0) {
                    _autoTrainCooldown[u]--;
                    continue;
                }
                if (queuedBld < 1 || queuedBld > 30 || fe[8505 + queuedBld] <= 0) {
                    ClearAutoTraining(u);
                    continue;
                }
                int bType = fe[8749 + queuedBld] & 0xFF;
                if (bType != 1 && bType != 5 && bType != 9) {
                    ClearAutoTraining(u);
                    continue;
                }
                if (_autoTrainStallCount[u] >= 4) {
                    ClearAutoTraining(u);
                    continue;
                }

                int bx = fe[8383 + queuedBld] & 0xFF;
                int by = fe[8444 + queuedBld] & 0xFF;
                sbyte savedI = fInst.f_I__B;
                sbyte savedK = fInst.f_K__B;
                sbyte savedY = fInst.f_y__B;
                sbyte savedA = fInst.f_A__B;
                int savedN = fInst.f_n__I;
                try {
                    fInst.f_I__B = (sbyte)bx;
                    fInst.f_K__B = (sbyte)by;
                    fInst.f_y__B = 0;
                    fInst.f_A__B = 0;
                    fInst.f_n__I = 0;
                    fInst.m_a___BB_V((sbyte)u, (sbyte)(-queuedBld));
                } finally {
                    fInst.f_I__B = savedI;
                    fInst.f_K__B = savedK;
                    fInst.f_y__B = savedY;
                    fInst.f_A__B = savedA;
                    fInst.f_n__I = savedN;
                }
                _autoTrainCooldown[u] = 20;
                _autoTrainStallCount[u]++;
            }
        }
        return graduatedToast;
    }

    /// <summary>
    /// Returns a concise uppercase badge label describing what the selected villager is currently doing.
    /// Updates live as orders/jobs change.
    /// </summary>
    public static string GetVillagerJobBadge(f fInst, int u, out Color accentColor) {
        accentColor = Color.FromArgb(255, 255, 224, 96);
        if (fInst == null || fInst.f_e__Arr_B == null || u < 1 || u > 50) return "VILLAGER";
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 9237 + 30) return "VILLAGER";

        int age = fe[1414 + u] & 0xFF;
        if (age < 12) {
            accentColor = Color.FromArgb(255, 255, 210, 140);
            return "CHILD";
        }
        if (IsUnitInCombat(fInst, u)) {
            accentColor = Color.FromArgb(255, 255, 118, 92);
            return "FIGHTING";
        }
        if (IsUnitHealing(fInst, u)) {
            accentColor = Color.FromArgb(255, 130, 248, 198);
            return "HEALING";
        }
        if (IsUnitArming(u)) {
            accentColor = Color.FromArgb(255, 255, 210, 96);
            return "ARMING";
        }
        if (IsUnitInTraining(fInst, u)) {
            accentColor = Color.FromArgb(255, 255, 214, 72);
            int tBt = GetTrainingBuildingType(fInst, u);
            if (tBt < 0 && _autoTrainBuildingSlot[u] >= 1 && _autoTrainBuildingSlot[u] <= 30) {
                tBt = fe[8749 + _autoTrainBuildingSlot[u]] & 0xFF;
            }
            if (tBt < 0 && (fe[6464 + u] & 0xFF) == 72) tBt = 5;
            if (tBt == 5) return "RANGE TRAINEE";
            if (tBt == 9) return "SCOUT TRAINEE";
            return "GYM TRAINEE";
        }

        int bld = fe[4444 + u] & 0xFF;
        if ((bld < 1 || bld > 30) && fe[4747 + u] < 0) {
            int ord = -fe[4747 + u];
            if (ord >= 1 && ord <= 30) bld = ord;
        }
        if (bld >= 1 && bld <= 30 && fe[8505 + bld] > 0) {
            int bType = fe[8749 + bld] & 0xFF;
            if (bType >= 12 && bType <= 19) {
                accentColor = Color.FromArgb(255, 255, 206, 98);
                return "BUILDER";
            }
            switch (bType) {
                case 0: accentColor = Color.FromArgb(255, 255, 198, 86); return "ARMOURER";
                case 4: accentColor = Color.FromArgb(255, 255, 196, 108); return "COOK";
                case 7: accentColor = Color.FromArgb(255, 232, 178, 255); return "DJ";
                case 8: {
                    int shamanId = fe[8810 + bld] & 0xFF;
                    int uTask = fe[6464 + u] & 0xFF;
                    int uSub = fe[2828 + u] & 0xFF;
                    if (shamanId == u || uTask == 57 || uSub == 57 || uSub == 55) {
                        accentColor = Color.FromArgb(255, 174, 240, 255);
                        return "SHAMAN";
                    }
                    accentColor = Color.FromArgb(255, 130, 248, 198);
                    return "HEALING";
                }
                case 10: accentColor = Color.FromArgb(255, 255, 212, 168); return "CARETAKER";
                case 11: accentColor = Color.FromArgb(255, 255, 162, 108); return "TOWER GUARD";
                case 2: accentColor = Color.FromArgb(255, 198, 224, 255); return "RESTING";
                case 6: break; // Returning cargo to Store — resolve specific gatherer badge from icon/task below!
            }
        }

        int task = fe[6464 + u] & 0xFF;
        int icon = fe[2222 + u] & 0xFF;
        int cargo = fe[2424 + u] & 0xFF;

        // Task icon & cargo mapping from engine state table
        if (icon == 3 || task == 31 || task == 32) {
            accentColor = Color.FromArgb(255, 210, 224, 242);
            return "STONE MINER";
        }
        if (icon == 2 || icon == 11 || task == 11 || task == 29 || task == 30) {
            accentColor = Color.FromArgb(255, 168, 236, 132);
            return "LUMBERJACK";
        }
        if (icon == 1 || icon == 4 || icon == 5 || icon == 7 || task == 10 || task == 12 || task == 14 || task == 16) {
            if (task == 12 || task == 16 || icon == 7) {
                accentColor = Color.FromArgb(255, 210, 224, 242);
                return "STONE MINER";
            }
            if (icon == 4) {
                accentColor = Color.FromArgb(255, 255, 146, 102);
                return "HUNTER";
            }
            accentColor = Color.FromArgb(255, 255, 212, 118);
            return "FORAGER";
        }
        if (icon == 8 || icon == 9 || task == 18 || task == 19) {
            accentColor = Color.FromArgb(255, 255, 206, 98);
            return icon == 9 ? "REPAIRER" : "BUILDER";
        }
        if (icon == 10) {
            accentColor = Color.FromArgb(255, 255, 192, 92);
            return "CRAFTER";
        }
        if (icon == 12) {
            accentColor = Color.FromArgb(238, 238, 216, 130);
            return "CARRIER";
        }
        if (icon == 6) {
            accentColor = Color.FromArgb(255, 198, 224, 255);
            return "RESTING";
        }
        if (icon == 16) {
            accentColor = Color.FromArgb(255, 255, 146, 102);
            return "HUNTER";
        }

        if (!PrehistoricHudMenu.IsVillagerIdle(fInst, u) && _gatherTrackers[u].Kind != GatherResourceKind.None) {
            switch (_gatherTrackers[u].Kind) {
                case GatherResourceKind.Wood:
                    accentColor = Color.FromArgb(255, 168, 236, 132);
                    return "LUMBERJACK";
                case GatherResourceKind.Stone:
                    accentColor = Color.FromArgb(255, 210, 224, 242);
                    return "STONE MINER";
                case GatherResourceKind.Food:
                    accentColor = Color.FromArgb(255, 255, 212, 118);
                    return "FORAGER";
                case GatherResourceKind.Hunt:
                    accentColor = Color.FromArgb(255, 255, 146, 102);
                    return "HUNTER";
                case GatherResourceKind.BuildRepair:
                    accentColor = Color.FromArgb(255, 255, 206, 98);
                    return "BUILDER";
            }
        }

        if (IsTrainedArmySoldier(fInst, u)) {
            accentColor = Color.FromArgb(255, 255, 142, 96);
            int m, r, sp;
            int best = GetCombatSkills(fInst, u, out m, out r, out sp);
            bool elite = best >= 7;
            if (r > m && r >= sp) return elite ? "ELITE ARCHER" : "ARCHER";
            if (sp > m && sp > r) return elite ? "ELITE SCOUT" : "SCOUT";
            return elite ? "ELITE WARRIOR" : "WARRIOR";
        }

        if (task != 69 && task != 0) {
            accentColor = Color.FromArgb(255, 240, 232, 168);
            return "MARCHING";
        }
        accentColor = Color.FromArgb(255, 216, 204, 152);
        return "IDLE";
    }

    private static bool IsWalkableForRescue(sbyte[][] terrGrid, int mapW, int mapH, int x, int y) {
        if (x < 0 || y < 0 || x >= mapW || y >= mapH) return false;
        if (terrGrid != null && y < terrGrid.Length && terrGrid[y] != null && x < terrGrid[y].Length) {
            int tVal = terrGrid[y][x] & 0xFF;
            if (tVal > 80) return false; // Rocky cliff (>80) or water (>=175)
        }
        return true;
    }

    /// <summary>
    /// Periodically verifies that the Chief and every living tribe villager can reach Chief's Hut's main
    /// landmass. If someone gets wedged in an isolated tiny pocket (&lt; 45 tiles) or onto an unwalkable
    /// cliff tile, rescues them cleanly back beside Chief's Hut.
    /// </summary>
    public static string CheckAndRescueTrappedUnits(f fInst, Func<int, string> getUnitName) {
        if (fInst == null || fInst.f_v__B != 1 || fInst.f_o__Z != 0 || fInst.f_e__Arr_B == null ||
            fInst.f_b__Arr_Arr_B == null || fInst.f_c__Arr_Arr_B == null) {
            return null;
        }
        if (++_rescueTickCounter < 20) return null;
        _rescueTickCounter = 0;

        int mapW = (int)fInst.f_c__S;
        int mapH = (int)fInst.f_d__S;
        if (mapW <= 4 || mapH <= 4 || mapW > 256 || mapH > 256) return null;

        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 8749 + 30 || fe.Length <= 6464 + 50) return null;

        sbyte[][] terrGrid = new sbyte[fInst.f_b__Arr_Arr_B.Length][];
        for (int r = 0; r < terrGrid.Length; r++) terrGrid[r] = fInst.f_b__Arr_Arr_B[r] as sbyte[];
        sbyte[][] objGrid = new sbyte[fInst.f_c__Arr_Arr_B.Length][];
        for (int r = 0; r < objGrid.Length; r++) objGrid[r] = fInst.f_c__Arr_Arr_B[r] as sbyte[];

        // Find Chief's Hut (bType == 3), fallback to first living tribe building (1..30)
        int anchorBx = -1, anchorBy = -1;
        for (int bld = 1; bld <= 30; bld++) {
            if (fe[8505 + bld] <= 0) continue;
            int bt = fe[8749 + bld] & 0xFF;
            if (bt == 3) {
                anchorBx = fe[8383 + bld] & 0xFF;
                anchorBy = fe[8444 + bld] & 0xFF;
                break;
            }
            if (anchorBx < 0) {
                anchorBx = fe[8383 + bld] & 0xFF;
                anchorBy = fe[8444 + bld] & 0xFF;
            }
        }
        if (anchorBx < 0 || anchorBy < 0) return null;

        int total = mapW * mapH;
        bool[] reachable = new bool[total];
        int[] qx = new int[total];
        int[] qy = new int[total];
        int head = 0, tail = 0;

        for (int dy = -5; dy <= 5; dy++) {
            for (int dx = -5; dx <= 5; dx++) {
                int sx = anchorBx + dx;
                int sy = anchorBy + dy;
                if (IsWalkableForRescue(terrGrid, mapW, mapH, sx, sy)) {
                    int idx = sy * mapW + sx;
                    if (!reachable[idx]) {
                        reachable[idx] = true;
                        qx[tail] = sx;
                        qy[tail] = sy;
                        tail++;
                    }
                }
            }
        }

        while (head < tail) {
            int cx = qx[head];
            int cy = qy[head];
            head++;
            for (int dy = -1; dy <= 1; dy++) {
                for (int dx = -1; dx <= 1; dx++) {
                    if (dx == 0 && dy == 0) continue;
                    int nx = cx + dx;
                    int ny = cy + dy;
                    if (nx < 0 || ny < 0 || nx >= mapW || ny >= mapH) continue;
                    int idx = ny * mapW + nx;
                    if (reachable[idx]) continue;
                    if (IsWalkableForRescue(terrGrid, mapW, mapH, nx, ny)) {
                        reachable[idx] = true;
                        qx[tail] = nx;
                        qy[tail] = ny;
                        tail++;
                    }
                }
            }
        }

        if (tail < 40) return null; // Map loading or scripted cutscene arena

        int[] lqx = new int[64];
        int[] lqy = new int[64];
        for (int u = 1; u <= 50; u++) {
            int hp = fe[1919 + u] & 0xFF;
            if (hp <= 0) {
                _trappedStrike[u] = 0;
                continue;
            }
            int ux = fe[0 + u] & 0xFF;
            int uy = fe[101 + u] & 0xFF;
            if (ux >= mapW || uy >= mapH) continue;
            if (!IsUnitOutsideOnMap(fInst, u)) {
                _trappedStrike[u] = 0;
                continue;
            }

            // Never interrupt a worker/trainee/resident actively inside or assigned to a living building
            int actBld = fe[4444 + u] & 0xFF;
            if (actBld >= 1 && actBld <= 30 && fe[8505 + actBld] > 0) {
                _trappedStrike[u] = 0;
                continue;
            }

            bool touchesMain = false;
            for (int dy = -1; dy <= 1 && !touchesMain; dy++) {
                for (int dx = -1; dx <= 1; dx++) {
                    int tx = ux + dx;
                    int ty = uy + dy;
                    if (tx >= 0 && ty >= 0 && tx < mapW && ty < mapH && reachable[ty * mapW + tx]) {
                        touchesMain = true;
                        break;
                    }
                }
            }
            if (touchesMain) {
                _trappedStrike[u] = 0;
                continue;
            }

            // Local bounded BFS capped at 45 tiles to avoid false positives on valid side islands
            var localSeen = new HashSet<int>();
            int lHead = 0, lTail = 0;
            bool selfWalkable = IsWalkableForRescue(terrGrid, mapW, mapH, ux, uy);
            if (selfWalkable) {
                localSeen.Add(uy * mapW + ux);
                lqx[lTail] = ux;
                lqy[lTail] = uy;
                lTail++;
            } else {
                for (int dy = -1; dy <= 1; dy++) {
                    for (int dx = -1; dx <= 1; dx++) {
                        int tx = ux + dx, ty = uy + dy;
                        if (IsWalkableForRescue(terrGrid, mapW, mapH, tx, ty) && lTail < 45) {
                            int id = ty * mapW + tx;
                            if (localSeen.Add(id)) {
                                lqx[lTail] = tx;
                                lqy[lTail] = ty;
                                lTail++;
                            }
                        }
                    }
                }
            }

            while (lHead < lTail && lTail < 45) {
                int cx = lqx[lHead];
                int cy = lqy[lHead];
                lHead++;
                for (int dy = -1; dy <= 1 && lTail < 45; dy++) {
                    for (int dx = -1; dx <= 1 && lTail < 45; dx++) {
                        if (dx == 0 && dy == 0) continue;
                        int nx = cx + dx, ny = cy + dy;
                        if (!IsWalkableForRescue(terrGrid, mapW, mapH, nx, ny)) continue;
                        int id = ny * mapW + nx;
                        if (localSeen.Add(id)) {
                            lqx[lTail] = nx;
                            lqy[lTail] = ny;
                            lTail++;
                        }
                    }
                }
            }

            if (lTail >= 45) {
                _trappedStrike[u] = 0;
                continue;
            }

            _trappedStrike[u]++;
            if (!selfWalkable || _trappedStrike[u] >= 2) {
                int bestX = -1, bestY = -1;
                for (int i = 0; i < tail; i++) {
                    int rx = qx[i], ry = qy[i];
                    if (objGrid != null && ry < objGrid.Length && objGrid[ry] != null && rx < objGrid[ry].Length && objGrid[ry][rx] == 0) {
                        bestX = rx;
                        bestY = ry;
                        break;
                    }
                }
                if (bestX >= 0) {
                    if (objGrid != null && uy < objGrid.Length && objGrid[uy] != null && ux < objGrid[uy].Length && objGrid[uy][ux] == (sbyte)u) {
                        objGrid[uy][ux] = 0;
                    }
                    objGrid[bestY][bestX] = (sbyte)u;
                    fe[0 + u] = (sbyte)bestX;
                    fe[101 + u] = (sbyte)bestY;
                    fe[202 + u] = 0;
                    fe[303 + u] = 0;
                    fe[3131 + u] = (sbyte)bestX;
                    fe[3232 + u] = (sbyte)bestY;
                    fe[808 + u] = 0;
                    fe[2222 + u] = 0;
                    fe[2828 + u] = 69;
                    fe[4444 + u] = -1;
                    fe[4747 + u] = 0;
                    fe[6161 + u] = 0;
                    fe[6464 + u] = 69;
                    ClearAutoTraining(u);
                    _trappedStrike[u] = 0;
                    string uname = getUnitName != null ? getUnitName(u) : ("Villager #" + u);
                    return "Rescued " + uname + " from an inaccessible area back to Chief's Hut!";
                }
            }
        }
        return null;
    }

    public static void ClearHealErrand(int u) {
        if (u < 1 || u > 50) return;
        _healErrands[u] = default(HealErrand);
    }

    public static void ClearAllHealErrands() {
        Array.Clear(_healErrands, 0, _healErrands.Length);
    }

    public static void ClearWeaponErrand(int u) {
        if (u < 1 || u > 50) return;
        _weaponErrands[u] = default(WeaponErrand);
    }

    public static void ClearAllWeaponErrands() {
        Array.Clear(_weaponErrands, 0, _weaponErrands.Length);
        _nextWeaponBatchId = 0;
    }

    public static void ResetMissionRuntimeState() {
        Array.Clear(_trappedStrike, 0, _trappedStrike.Length);
        _rescueTickCounter = 0;
        ClearAllAutoTraining();
        ClearAllHealErrands();
        ClearAllWeaponErrands();
        ClearAllCallToArmsArming();
        ClearAllResourceTrackers();
        ClearAllTrainingRallyPoints();
        ClearAllQueuedOrders();
    }

    public static bool IsUnitOnHealErrand(int u) {
        if (u < 1 || u > 50) return false;
        return _healErrands[u].Active;
    }

    public static bool IsUnitHealing(f fInst, int u) {
        if (u < 1 || u > 50) return false;
        if (_healErrands[u].Active) return true;
        if (fInst != null && fInst.f_e__Arr_B != null && fInst.f_e__Arr_B.Length > 8810 + 30) {
            sbyte[] fe = fInst.f_e__Arr_B;
            int bld = fe[4444 + u] & 0xFF;
            if (bld >= 1 && bld <= 30 && fe[8505 + bld] > 0 && (fe[8749 + bld] & 0xFF) == 8) {
                int shamanId = fe[8810 + bld] & 0xFF;
                int uTask = fe[6464 + u] & 0xFF;
                int uSub = fe[2828 + u] & 0xFF;
                if (shamanId != u && uTask != 57 && uSub != 57 && uSub != 55) {
                    return true;
                }
            }
        }
        return false;
    }

    public static bool IsUnitArming(int u) {
        if (u < 1 || u > 50) return false;
        return _weaponErrands[u].Active;
    }

    public static bool IsUnitOutsideOnMap(f fInst, int u) {
        if (fInst == null || fInst.f_e__Arr_B == null || fInst.f_c__Arr_Arr_B == null || u < 1 || u > 50) return false;
        sbyte[] fe = fInst.f_e__Arr_B;
        int ux = fe[0 + u] & 0xFF;
        int uy = fe[101 + u] & 0xFF;
        if (uy >= fInst.f_c__Arr_Arr_B.Length) return false;
        sbyte[] row = fInst.f_c__Arr_Arr_B[uy] as sbyte[];
        return row != null && ux < row.Length && (row[ux] & 0xFF) == u;
    }

    private static bool IsResourceObjDepleted(f fInst, int objVal) {
        if (fInst == null || fInst.f_e__Arr_B == null) return true;
        if (objVal > -61 || objVal < -110) return true;
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 9872 - objVal) return true;
        int amt1 = fe[9872 - objVal] & 0xFF;
        int amt2 = fe[9822 - objVal] & 0xFF;
        return amt1 <= 0 && amt2 <= 0;
    }

    private static bool TryGetResourceKindIgnoreAmount(f fInst, int objVal, out GatherResourceKind kind) {
        kind = GatherResourceKind.None;
        if (fInst == null || fInst.f_e__Arr_B == null || fInst.f_a__Lb_ == null) return false;
        if (objVal > -61 || objVal < -110) return false;
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 9872 - objVal) return false;

        b bInst = fInst.f_a__Lb_;
        if (bInst.f_b__Arr_B == null || bInst.f_a__Arr_S == null || bInst.f_a__Arr_S.Length <= 160) return false;
        int baseIdx = bInst.f_a__Arr_S[16] + bInst.f_b__Arr_B[bInst.f_a__Arr_S[17] + 3] + (int)fe[9772 - objVal];
        if (baseIdx < 0 || baseIdx >= bInst.f_b__Arr_B.Length) return false;
        int resTask = bInst.f_b__Arr_B[baseIdx] & 0xFF;
        if (resTask <= 0) return false;

        int iconIdx = bInst.f_a__Arr_S[160] + resTask;
        int resIcon = (iconIdx >= 0 && iconIdx < bInst.f_b__Arr_B.Length) ? (bInst.f_b__Arr_B[iconIdx] & 0xFF) : 0;
        if (resIcon == 3 || resIcon == 7 || resTask == 12 || resTask == 16) {
            kind = GatherResourceKind.Stone;
            return true;
        }
        if (resIcon == 2 || resIcon == 11 || resTask == 11 || resTask == 15) {
            kind = GatherResourceKind.Wood;
            return true;
        }
        if (resIcon == 1 || resIcon == 5 || resTask == 10 || resTask == 14) {
            kind = GatherResourceKind.Food;
            return true;
        }
        return false;
    }

    private static bool TryGetResourceTaskForObject(f fInst, int objVal, out int resTask) {
        resTask = 0;
        if (fInst == null || fInst.f_e__Arr_B == null || fInst.f_a__Lb_ == null) return false;
        if (objVal > -61 || objVal < -110) return false;
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 9872 - objVal) return false;
        int amt1 = fe[9872 - objVal] & 0xFF;
        int amt2 = fe[9822 - objVal] & 0xFF;
        if (amt1 <= 0 && amt2 <= 0) return false;

        b bInst = fInst.f_a__Lb_;
        if (bInst.f_b__Arr_B == null || bInst.f_a__Arr_S == null || bInst.f_a__Arr_S.Length <= 160) return false;
        int baseIdx = bInst.f_a__Arr_S[16] + bInst.f_b__Arr_B[bInst.f_a__Arr_S[17] + 3] + (int)fe[9772 - objVal];
        if (baseIdx < 0 || baseIdx >= bInst.f_b__Arr_B.Length) return false;
        resTask = bInst.f_b__Arr_B[baseIdx] & 0xFF;
        return resTask > 0;
    }

    private static bool TileMatchesGatherKind(f fInst, int tx, int ty, GatherResourceKind kind, out sbyte objTarget) {
        objTarget = 0;
        if (fInst == null || fInst.f_c__Arr_Arr_B == null || fInst.f_e__Arr_B == null) return false;
        int mapW = (int)fInst.f_c__S;
        int mapH = (int)fInst.f_d__S;
        if (tx < 0 || ty < 0 || tx >= mapW || ty >= mapH || ty >= fInst.f_c__Arr_Arr_B.Length) return false;
        sbyte[] row = fInst.f_c__Arr_Arr_B[ty] as sbyte[];
        if (row == null || tx >= row.Length) return false;

        sbyte obj = row[tx];
        sbyte[] fe = fInst.f_e__Arr_B;

        if (kind == GatherResourceKind.Hunt) {
            if (obj >= 51 && obj <= 100 && fe.Length > 1919 + obj && (fe[1919 + obj] & 0xFF) > 0) {
                objTarget = obj;
                return true;
            }
            return false;
        }

        if (kind == GatherResourceKind.BuildRepair) {
            if (obj <= -1 && obj >= -30) {
                int bld = -obj;
                if (fe.Length > 8627 + bld && fe[8505 + bld] > 0) {
                    int hp = fe[8505 + bld] & 0xFF;
                    int maxHp = fe[8566 + bld] & 0xFF;
                    if (fe[8627 + bld] != 0 || hp < maxHp) {
                        objTarget = obj;
                        return true;
                    }
                }
            }
            return false;
        }

        int resTask;
        if (!TryGetResourceTaskForObject(fInst, (int)obj, out resTask)) return false;
        b bInst = fInst.f_a__Lb_;
        int iconIdx = bInst.f_a__Arr_S[160] + resTask;
        int resIcon = (iconIdx >= 0 && iconIdx < bInst.f_b__Arr_B.Length) ? (bInst.f_b__Arr_B[iconIdx] & 0xFF) : 0;

        if (kind == GatherResourceKind.Stone) {
            if (resIcon == 3 || resIcon == 7 || resTask == 12 || resTask == 16) {
                objTarget = obj;
                return true;
            }
            return false;
        }
        if (kind == GatherResourceKind.Wood) {
            if (resIcon == 2 || resIcon == 11 || resTask == 11 || resTask == 15) {
                objTarget = obj;
                return true;
            }
            return false;
        }
        if (kind == GatherResourceKind.Food) {
            if (resIcon == 1 || resIcon == 5 || resTask == 10 || resTask == 14) {
                objTarget = obj;
                return true;
            }
            return false;
        }
        return false;
    }

    public static VillagerWorkSnapshot CaptureVillagerWork(f fInst, int u) {
        var snap = new VillagerWorkSnapshot();
        if (fInst == null || fInst.f_e__Arr_B == null || u < 1 || u > 50) {
            snap.WasIdle = true;
            return snap;
        }
        sbyte[] fe = fInst.f_e__Arr_B;
        int mapW = Math.Max(1, (int)fInst.f_c__S);
        int mapH = Math.Max(1, (int)fInst.f_d__S);
        int ux = Math.Max(0, Math.Min(mapW - 1, fe[0 + u] & 0xFF));
        int uy = Math.Max(0, Math.Min(mapH - 1, fe[101 + u] & 0xFF));
        snap.WorkTileX = ux;
        snap.WorkTileY = uy;

        int task = fe[6464 + u] & 0xFF;
        int sub = fe[2828 + u] & 0xFF;
        int icon = fe[2222 + u] & 0xFF;
        int activeBld = fe[4444 + u] & 0xFF;
        int orderedTarget = fe[4747 + u];
        bool outsideOnMap = IsUnitOutsideOnMap(fInst, u);

        // 1. Military training check (Gym 1, Range 5, Pia Center 9)
        if (_autoTrainBuildingSlot[u] >= 1 && _autoTrainBuildingSlot[u] <= 30 && fe[8505 + _autoTrainBuildingSlot[u]] > 0) {
            snap.AutoTrainBld = _autoTrainBuildingSlot[u];
            return snap;
        }
        int trainCand = (orderedTarget < 0 && -orderedTarget <= 30) ? -orderedTarget : ((!outsideOnMap && activeBld >= 1 && activeBld <= 30) ? activeBld : 0);
        if (trainCand == 0 && activeBld >= 1 && activeBld <= 30 && ((task >= 61 && task <= 64) || task == 72 || task == 73 || icon == 14 || icon == 15)) {
            trainCand = activeBld;
        }
        if (trainCand >= 1 && trainCand <= 30 && fe[8505 + trainCand] > 0) {
            int bt = fe[8749 + trainCand] & 0xFF;
            if (bt == 1 || bt == 5 || bt == 9) {
                snap.AutoTrainBld = trainCand;
                return snap;
            }
        }

        // 2. Assigned building worker (Armoury, Cookhouse, Disco, Caretaker, Watchtower, Hut, etc., excluding Store 6 & Sanctuary 8)
        bool isBuildingJobTask = (task == 57 || task == 58 || (task >= 61 && task <= 64) || task == 72 || task == 73 || task == 100);
        int bldCand = (orderedTarget < 0 && -orderedTarget >= 1 && -orderedTarget <= 30)
            ? -orderedTarget
            : ((!outsideOnMap || isBuildingJobTask) && activeBld >= 1 && activeBld <= 30 ? activeBld : 0);
        if (bldCand >= 1 && bldCand <= 30 && fe[8505 + bldCand] > 0) {
            int bt = fe[8749 + bldCand] & 0xFF;
            if (bt != 6 && (bt != 8 || (fe.Length > 8810 + bldCand && (fe[8810 + bldCand] & 0xFF) == u))) {
                snap.AssignedBld = bldCand;
                snap.WorkTileX = fe[8383 + bldCand] & 0xFF;
                snap.WorkTileY = fe[8444 + bldCand] & 0xFF;
                return snap;
            }
        }

        // 3. Gathering / Hunting / Building-Repair work check
        GatherResourceKind gKind = GatherResourceKind.None;
        if (icon == 3 || icon == 7 || task == 31 || task == 32 || task == 12 || task == 16) {
            gKind = GatherResourceKind.Stone;
        } else if (icon == 2 || icon == 11 || task == 29 || task == 30 || task == 11 || task == 15) {
            gKind = GatherResourceKind.Wood;
        } else if (icon == 4 || task == 16) {
            gKind = GatherResourceKind.Hunt;
        } else if (icon == 1 || icon == 5 || task == 10 || task == 14) {
            gKind = GatherResourceKind.Food;
        } else if (icon == 8 || icon == 9 || task == 18 || task == 19) {
            gKind = GatherResourceKind.BuildRepair;
        }
        if (gKind == GatherResourceKind.None && orderedTarget <= -61 && orderedTarget >= -110) {
            int resTask;
            if (TryGetResourceTaskForObject(fInst, orderedTarget, out resTask)) {
                b bInst = fInst.f_a__Lb_;
                int iconIdx = (bInst != null && bInst.f_a__Arr_S != null && bInst.f_a__Arr_S.Length > 160) ? (bInst.f_a__Arr_S[160] + resTask) : -1;
                int resIcon = (bInst != null && bInst.f_b__Arr_B != null && iconIdx >= 0 && iconIdx < bInst.f_b__Arr_B.Length) ? (bInst.f_b__Arr_B[iconIdx] & 0xFF) : 0;
                if (resIcon == 3 || resIcon == 7 || resTask == 12 || resTask == 16) gKind = GatherResourceKind.Stone;
                else if (resIcon == 2 || resIcon == 11 || resTask == 11 || resTask == 15) gKind = GatherResourceKind.Wood;
                else if (resIcon == 1 || resIcon == 5 || resTask == 10 || resTask == 14) gKind = GatherResourceKind.Food;
            }
        }

        if (gKind == GatherResourceKind.None && _gatherTrackers[u].Kind != GatherResourceKind.None) {
            gKind = _gatherTrackers[u].Kind;
        }

        if (gKind != GatherResourceKind.None) {
            snap.GatherKind = gKind;
            int destX = fe[3131 + u] & 0xFF;
            int destY = fe[3232 + u] & 0xFF;
            sbyte dummy;
            if (destX < mapW && destY < mapH && TileMatchesGatherKind(fInst, destX, destY, gKind, out dummy)) {
                snap.WorkTileX = destX;
                snap.WorkTileY = destY;
                return snap;
            }
            if (_gatherTrackers[u].Kind == gKind &&
                _gatherTrackers[u].TargetX >= 0 && _gatherTrackers[u].TargetX < mapW &&
                _gatherTrackers[u].TargetY >= 0 && _gatherTrackers[u].TargetY < mapH &&
                TileMatchesGatherKind(fInst, _gatherTrackers[u].TargetX, _gatherTrackers[u].TargetY, gKind, out dummy)) {
                snap.WorkTileX = _gatherTrackers[u].TargetX;
                snap.WorkTileY = _gatherTrackers[u].TargetY;
                return snap;
            }
            if (TileMatchesGatherKind(fInst, ux, uy, gKind, out dummy)) {
                snap.WorkTileX = ux;
                snap.WorkTileY = uy;
                return snap;
            }
            // Refine around unit's current position if currently hauling cargo back to Store
            int bestX = ux, bestY = uy;
            int bestDist = int.MaxValue;
            for (int r = 1; r <= 12 && bestDist > 36; r++) {
                for (int dy = -r; dy <= r; dy++) {
                    for (int dx = -r; dx <= r; dx++) {
                        if (Math.Abs(dx) != r && Math.Abs(dy) != r) continue;
                        int tx = ux + dx, ty = uy + dy;
                        if (TileMatchesGatherKind(fInst, tx, ty, gKind, out dummy)) {
                            int d = dx * dx + dy * dy;
                            if (d < bestDist) {
                                bestDist = d;
                                bestX = tx;
                                bestY = ty;
                            }
                        }
                    }
                }
            }
            snap.WorkTileX = bestX;
            snap.WorkTileY = bestY;
            return snap;
        }

        // 4. Marching or Guard/Patrol post
        int dX = fe[3131 + u] & 0xFF;
        int dY = fe[3232 + u] & 0xFF;
        bool hasValidDest = (dX < mapW && dY < mapH && (task != 69 || sub != 0));
        if (hasValidDest) {
            bool isStoreOrSanct = false;
            if (fInst.f_c__Arr_Arr_B != null && dY < fInst.f_c__Arr_Arr_B.Length) {
                sbyte[] dRow = fInst.f_c__Arr_Arr_B[dY] as sbyte[];
                if (dRow != null && dX < dRow.Length && dRow[dX] < 0 && dRow[dX] >= -30) {
                    int bSlot = -dRow[dX];
                    int bt = fe[8749 + bSlot] & 0xFF;
                    if (bt == 6 || bt == 8) isStoreOrSanct = true;
                }
            }
            if (!isStoreOrSanct) {
                snap.WorkTileX = dX;
                snap.WorkTileY = dY;
                snap.WasMarchingOrArmy = true;
                return snap;
            }
        }
        if (HasCombatGraduationSkill(fInst, u)) {
            snap.WasMarchingOrArmy = true;
            return snap;
        }

        snap.WasIdle = true;
        return snap;
    }

    public static void DispatchUnitToTile(f fInst, int u, int tx, int ty, sbyte objVal) {
        if (fInst == null || fInst.f_e__Arr_B == null || u < 1 || u > 50) return;
        sbyte[] fe = fInst.f_e__Arr_B;
        int mapW = Math.Max(1, (int)fInst.f_c__S);
        int mapH = Math.Max(1, (int)fInst.f_d__S);
        tx = Math.Max(0, Math.Min(mapW - 1, tx));
        ty = Math.Max(0, Math.Min(mapH - 1, ty));

        sbyte savedI = fInst.f_I__B;
        sbyte savedK = fInst.f_K__B;
        sbyte savedY = fInst.f_y__B;
        sbyte savedA = fInst.f_A__B;
        int savedN = fInst.f_n__I;
        try {
            // Reset destination before dispatching so m_a___BB_V never exits via its same-tile toggle check
            fe[3131 + u] = -1;
            fe[3232 + u] = -1;
            fInst.f_I__B = (sbyte)tx;
            fInst.f_K__B = (sbyte)ty;
            fInst.f_y__B = 0;
            fInst.f_A__B = 0;
            fInst.f_n__I = 0;
            fInst.m_a___BB_V((sbyte)u, objVal);
            ModernPathfinding.NotifyOrder(u, tx, ty);
        } finally {
            fInst.f_I__B = savedI;
            fInst.f_K__B = savedK;
            fInst.f_y__B = savedY;
            fInst.f_A__B = savedA;
            fInst.f_n__I = savedN;
        }
    }

    public static void RestoreVillagerWork(f fInst, int u, VillagerWorkSnapshot snap) {
        if (fInst == null || fInst.f_e__Arr_B == null || u < 1 || u > 50) return;
        sbyte[] fe = fInst.f_e__Arr_B;
        if ((fe[1919 + u] & 0xFF) <= 0) return;

        fe[6161 + u] = 0;
        if ((fe[2828 + u] & 0xFF) >= 44 && (fe[2828 + u] & 0xFF) <= 50) {
            fe[2828 + u] = 0;
        }
        if ((fe[3939 + u] & 0xFF) >= 44 && (fe[3939 + u] & 0xFF) <= 50) {
            fe[3939 + u] = 69;
        }
        fe[1313 + u] = 0;
        fe[404 + u] = 0;
        if ((fe[505 + u] & 0xFF) < 40) {
            fe[505 + u] = 60; // Ensure villager has enough stamina to resume their original job immediately
        }

        if (snap.AutoTrainBld >= 1 && snap.AutoTrainBld <= 30 && fe[8505 + snap.AutoTrainBld] > 0) {
            int bld = snap.AutoTrainBld;
            int bt = fe[8749 + bld] & 0xFF;
            if ((bt == 1 || bt == 5 || bt == 9) && !HasCombatGraduationSkill(fInst, u)) {
                _autoTrainBuildingSlot[u] = bld;
                _autoTrainCooldown[u] = 10;
                _autoTrainStallCount[u] = 0;
                DispatchUnitToTile(fInst, u, fe[8383 + bld] & 0xFF, fe[8444 + bld] & 0xFF, (sbyte)(-bld));
                return;
            }
        }

        if (snap.AssignedBld >= 1 && snap.AssignedBld <= 30 && fe[8505 + snap.AssignedBld] > 0) {
            int bld = snap.AssignedBld;
            DispatchUnitToTile(fInst, u, fe[8383 + bld] & 0xFF, fe[8444 + bld] & 0xFF, (sbyte)(-bld));
            return;
        }

        if (snap.GatherKind != GatherResourceKind.None) {
            sbyte objTarget;
            if (TileMatchesGatherKind(fInst, snap.WorkTileX, snap.WorkTileY, snap.GatherKind, out objTarget)) {
                DispatchUnitToTile(fInst, u, snap.WorkTileX, snap.WorkTileY, objTarget);
                return;
            }
            for (int r = 1; r <= 16; r++) {
                for (int dy = -r; dy <= r; dy++) {
                    for (int dx = -r; dx <= r; dx++) {
                        if (Math.Abs(dx) != r && Math.Abs(dy) != r) continue;
                        int tx = snap.WorkTileX + dx;
                        int ty = snap.WorkTileY + dy;
                        if (TileMatchesGatherKind(fInst, tx, ty, snap.GatherKind, out objTarget)) {
                            DispatchUnitToTile(fInst, u, tx, ty, objTarget);
                            return;
                        }
                    }
                }
            }
            if (snap.GatherKind != GatherResourceKind.Hunt) {
                int mapW = Math.Max(1, (int)fInst.f_c__S);
                int mapH = Math.Max(1, (int)fInst.f_d__S);
                int bestFx = -1, bestFy = -1, bestFDist = int.MaxValue;
                sbyte bestFObj = 0;
                for (int ty = 0; ty < mapH; ty++) {
                    for (int tx = 0; tx < mapW; tx++) {
                        sbyte candObj;
                        if (!TileMatchesGatherKind(fInst, tx, ty, snap.GatherKind, out candObj)) continue;
                        int d = Math.Abs(tx - snap.WorkTileX) + Math.Abs(ty - snap.WorkTileY);
                        if (d < bestFDist) {
                            bestFDist = d;
                            bestFx = tx;
                            bestFy = ty;
                            bestFObj = candObj;
                        }
                    }
                }
                if (bestFx >= 0) {
                    DispatchUnitToTile(fInst, u, bestFx, bestFy, bestFObj);
                    return;
                }
            }
            if (snap.GatherKind == GatherResourceKind.Hunt) {
                for (int a = 0; a < 22; a++) {
                    if ((fe[9513 + a] & 0xFF) <= 0) continue;
                    int ax = fe[9359 + a] & 0xFF;
                    int ay = fe[9381 + a] & 0xFF;
                    if (TileMatchesGatherKind(fInst, ax, ay, GatherResourceKind.Hunt, out objTarget)) {
                        DispatchUnitToTile(fInst, u, ax, ay, objTarget);
                        return;
                    }
                }
            }
            DispatchUnitToTile(fInst, u, snap.WorkTileX, snap.WorkTileY, 0);
            return;
        }

        if (snap.WasMarchingOrArmy) {
            DispatchUnitToTile(fInst, u, snap.WorkTileX, snap.WorkTileY, 0);
            return;
        }

        fe[6464 + u] = 69;
        fe[2828 + u] = 0;
    }

    private static void GetClampedBuildingTargetTile(f fInst, int bld, int ux, int uy, out int targetX, out int targetY) {
        sbyte[] fe = fInst.f_e__Arr_B;
        int bx = fe[8383 + bld] & 0xFF;
        int by = fe[8444 + bld] & 0xFF;
        int bType = fe[8749 + bld] & 0xFF;
        int bw = 3;
        int bh = 3;
        b bInst = fInst.f_a__Lb_;
        if (bInst != null && bInst.f_b__Arr_B != null && bInst.f_a__Arr_S != null && bInst.f_a__Arr_S.Length > 138) {
            int idxW = bInst.f_a__Arr_S[138] + 104 + bType;
            int idxH = bInst.f_a__Arr_S[138] + 130 + bType;
            if (idxW >= 0 && idxW < bInst.f_b__Arr_B.Length) bw = Math.Max(1, bInst.f_b__Arr_B[idxW] & 0xFF);
            if (idxH >= 0 && idxH < bInst.f_b__Arr_B.Length) bh = Math.Max(1, bInst.f_b__Arr_B[idxH] & 0xFF);
        }
        targetX = Math.Max(bx, Math.Min(bx + bw - 1, ux));
        targetY = Math.Max(by, Math.Min(by + bh - 1, uy));
    }

    public static string UpdateShamanAutoHealing(f fInst, Func<int, string> getUnitName) {
        if (fInst == null || fInst.f_v__B != 1 || fInst.f_o__Z != 0 || fInst.f_e__Arr_B == null) {
            if (fInst == null || fInst.f_v__B != 1) ClearAllHealErrands();
            return null;
        }
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 9237 + 30 || fe.Length <= 7979 + 50) return null;

        // Read-only scan of completed Sanctuaries with a naturally ready Shaman inside.
        // Native J2ME preconditions (TranspiledGame L22699-L22719):
        // assigned Shaman is inside Sanctuary waiting in sub==57 with fe[1313+sh]>=1, fe[4646+sh]>=0,
        // Sanctuary occupancy fe[8932+bld]==1 (only Shaman inside), and fe[9237+bld]==0 (not busy).
        int[] sanctSlots = new int[10];
        int[] sanctShaman = new int[10];
        bool[] sanctShamanPresent = new bool[10];
        bool[] sanctReady = new bool[10];
        int[] sanctLoad = new int[10];
        int sanctCount = 0;

        for (int bld = 1; bld <= 30; bld++) {
            if (fe[8505 + bld] <= 0 || fe[8627 + bld] != 0) continue;
            if ((fe[8749 + bld] & 0xFF) != 8) continue;
            int shaman = fe[8810 + bld] & 0xFF;
            if (shaman < 1 || shaman > 50 || (fe[1919 + shaman] & 0xFF) <= 0) continue;
            if (sanctCount >= sanctSlots.Length) break;

            bool shamanInside = !IsUnitOutsideOnMap(fInst, shaman) && (fe[4444 + shaman] & 0xFF) == bld;
            int shSub = fe[2828 + shaman] & 0xFF;
            int occ = fe[8932 + bld] & 0xFF;
            bool shamanPresent = shamanInside
                && (shSub == 57 || shSub == 55)
                && fe[1313 + shaman] >= 1
                && fe[4646 + shaman] >= 0;
            bool ready = shamanPresent
                && shSub == 57
                && occ == 1
                && fe[9237 + bld] == 0;

            sanctSlots[sanctCount] = bld;
            sanctShaman[sanctCount] = shaman;
            sanctShamanPresent[sanctCount] = shamanPresent;
            sanctReady[sanctCount] = ready;
            sanctCount++;
        }

        // Passive monitor for any active auto-heal errand; never mutate Shaman or Sanctuary state.
        for (int u = 1; u <= 50; u++) {
            if (_healErrands[u].RetryCooldown > 0) _healErrands[u].RetryCooldown--;
            if (!_healErrands[u].Active) continue;

            int hp = fe[1919 + u] & 0xFF;
            int maxHp = Math.Max(1, fe[6767 + u] & 0xFF);
            bool diseased = (fe[7979 + u] & 4) != 0;
            bool isHealthy = (hp >= maxHp && !diseased);
            int sBld = _healErrands[u].SanctuarySlot;

            int sIdx = -1;
            for (int s = 0; s < sanctCount; s++) {
                if (sanctSlots[s] == sBld) { sIdx = s; break; }
            }

            if (hp <= 0 || IsUnitInCombat(fInst, u) || _weaponErrands[u].Active || sIdx < 0) {
                ClearHealErrand(u);
                continue;
            }

            _healErrands[u].TicksActive++;
            int curBld = fe[4444 + u] & 0xFF;
            bool outsideOnMap = IsUnitOutsideOnMap(fInst, u);
            bool insideThisSanct = (!outsideOnMap && curBld == sBld);
            int task = fe[6464 + u] & 0xFF;
            int sub = fe[2828 + u] & 0xFF;
            int ord = fe[4747 + u];

            if (insideThisSanct) {
                _healErrands[u].EnteredSanctuary = true;
                _healErrands[u].StallTicks = 0;
                if (_healErrands[u].TicksActive > 750) {
                    ClearHealErrand(u);
                    _healErrands[u].RetryCooldown = 80;
                }
                continue;
            }

            if (_healErrands[u].EnteredSanctuary) {
                // Wait for J2ME's native exit (sub==87) to finish placing the villager outside.
                if (sub == 87 || !outsideOnMap) {
                    if (_healErrands[u].TicksActive > 800) ClearHealErrand(u);
                    continue;
                }
                var snapDone = _healErrands[u].Snapshot;
                ClearHealErrand(u);
                if (isHealthy) {
                    if (task == 69 && sub == 0 && (fe[2020 + u] & 0xFF) > 25 && (fe[2121 + u] & 0xFF) > 25) {
                        RestoreVillagerWork(fInst, u, snapDone);
                    }
                } else {
                    _healErrands[u].RetryCooldown = 80;
                }
                continue;
            }

            if (isHealthy) {
                var snapHealthy = _healErrands[u].Snapshot;
                ClearHealErrand(u);
                if (task == 69 && sub == 0) {
                    RestoreVillagerWork(fInst, u, snapHealthy);
                }
                continue;
            }

            // Respect player override or J2ME hunger/rest needs without fighting them.
            bool needsActive = (sub == 65 || sub == 66 || (sub >= 94 && sub <= 97) || task == 65 || task == 66);
            if (needsActive) {
                ClearHealErrand(u);
                _healErrands[u].RetryCooldown = 80;
                continue;
            }
            if (ord != -sBld && sub != 51 && sub != 83 && sub != 87 && !(task == 69 && sub == 0 && fe[6161 + u] == 0)) {
                ClearHealErrand(u);
                continue;
            }

            bool enteringDoorway = (curBld == sBld && (fe[1313 + u] < 0 || fe[4040 + u] == -100 || sub == 51 || sub == 83));
            if (!sanctShamanPresent[sIdx] && !enteringDoorway && sub != 83) {
                var snapBusy = _healErrands[u].Snapshot;
                ClearHealErrand(u);
                _healErrands[u].RetryCooldown = 50;
                if ((task == 69 && sub == 0) || ord == -sBld) {
                    RestoreVillagerWork(fInst, u, snapBusy);
                }
                continue;
            }

            if (fe[6161 + u] != 2 && !enteringDoorway && sub != 83 && sub != 51) {
                _healErrands[u].StallTicks++;
                if (_healErrands[u].StallTicks == 15) {
                    int txRetry, tyRetry;
                    GetClampedBuildingTargetTile(fInst, sBld, fe[0 + u] & 0xFF, fe[101 + u] & 0xFF, out txRetry, out tyRetry);
                    DispatchUnitToTile(fInst, u, txRetry, tyRetry, (sbyte)(-sBld));
                } else if (_healErrands[u].StallTicks >= 55 || _healErrands[u].TicksActive > 500) {
                    var snapStall = _healErrands[u].Snapshot;
                    ClearHealErrand(u);
                    _healErrands[u].RetryCooldown = 80;
                    RestoreVillagerWork(fInst, u, snapStall);
                }
            } else {
                _healErrands[u].StallTicks = 0;
            }
        }

        if (sanctCount <= 0) return null;

        // Compute current load (strictly 1 patient per Sanctuary).
        for (int s = 0; s < sanctCount; s++) {
            int bld = sanctSlots[s];
            int shaman = sanctShaman[s];
            int load = 0;
            for (int u = 1; u <= 50; u++) {
                if (u == shaman || (fe[1919 + u] & 0xFF) <= 0) continue;
                bool insideBld = !IsUnitOutsideOnMap(fInst, u) && (fe[4444 + u] & 0xFF) == bld;
                if (insideBld || (_healErrands[u].Active && _healErrands[u].SanctuarySlot == bld)) {
                    load++;
                }
            }
            if ((fe[8932 + bld] & 0xFF) > 1 && load == 0) {
                load = 1;
            }
            sanctLoad[s] = load;
        }

        // Dispatch strictly 1 well-fed, rested injured outdoor villager per naturally-ready, empty Sanctuary.
        int queuedNow = 0;
        for (int pass = 0; pass < sanctCount; pass++) {
            int bestU = -1;
            int bestPct = 101;
            int bestSIdx = -1;
            int bestDist = int.MaxValue;

            for (int u = 1; u <= 50; u++) {
                int hp = fe[1919 + u] & 0xFF;
                int age = fe[1414 + u] & 0xFF;
                if (hp <= 0 || age < 12) continue;
                int maxHp = Math.Max(1, fe[6767 + u] & 0xFF);
                bool diseased = (fe[7979 + u] & 4) != 0;
                if (hp >= maxHp && !diseased) continue;

                if (_healErrands[u].Active || _weaponErrands[u].Active || _healErrands[u].RetryCooldown > 0) continue;
                if (_ctaStoneGatherActive[u] || _autoTrainBuildingSlot[u] > 0 || _pendingRallyAfterExit[u]) continue;
                if (!IsUnitOutsideOnMap(fInst, u)) continue;
                if (IsUnitInCombat(fInst, u)) continue;

                // Never hijack hungry, tired, sleeping, eating, building, or busy villagers.
                if ((fe[505 + u] & 0xFF) < 30 || (fe[2020 + u] & 0xFF) < 30 || (fe[2121 + u] & 0xFF) < 30) continue;
                int uSub = fe[2828 + u] & 0xFF;
                int uTask = fe[6464 + u] & 0xFF;
                int uIcon = fe[3939 + u] & 0xFF;
                int uOrd = fe[4747 + u];
                if (uSub == 51 || uSub == 55 || uSub == 57 || uSub == 65 || uSub == 66 || uSub == 78 || uSub == 79 || uSub == 83 || uSub == 87 || (uSub >= 94 && uSub <= 97)) continue;
                if (uTask == 57 || uTask == 58 || (uTask >= 61 && uTask <= 66) || uTask == 72 || uTask == 73 || uTask == 100 || uTask == 18 || uTask == 19) continue;
                if (uIcon == 8 || uIcon == 9) continue;
                if (uOrd <= -1 && uOrd >= -30) continue;

                bool isShaman = false;
                for (int s = 0; s < sanctCount; s++) {
                    if (sanctShaman[s] == u) { isShaman = true; break; }
                }
                if (isShaman) continue;

                int ux = fe[0 + u] & 0xFF;
                int uy = fe[101 + u] & 0xFF;
                int candS = -1;
                int candD = int.MaxValue;
                for (int s = 0; s < sanctCount; s++) {
                    if (!sanctReady[s] || sanctLoad[s] >= 1) continue;
                    int bx = fe[8383 + sanctSlots[s]] & 0xFF;
                    int by = fe[8444 + sanctSlots[s]] & 0xFF;
                    int d = Math.Abs(ux - bx) + Math.Abs(uy - by);
                    if (d < candD) {
                        candD = d;
                        candS = s;
                    }
                }
                if (candS < 0) continue;

                int pct = diseased && hp >= maxHp ? 80 : (hp * 100) / maxHp;
                if (pct < bestPct || (pct == bestPct && candD < bestDist)) {
                    bestU = u;
                    bestPct = pct;
                    bestSIdx = candS;
                    bestDist = candD;
                }
            }

            if (bestU <= 0 || bestSIdx < 0) break;

            int sBld = sanctSlots[bestSIdx];
            var snap = CaptureVillagerWork(fInst, bestU);
            _healErrands[bestU] = new HealErrand {
                Active = true,
                SanctuarySlot = sBld,
                Snapshot = snap,
                TicksActive = 0,
                StallTicks = 0,
                RetryCooldown = 0,
                EnteredSanctuary = false
            };
            sanctLoad[bestSIdx]++;
            queuedNow++;

            int tx, ty;
            GetClampedBuildingTargetTile(fInst, sBld, fe[0 + bestU] & 0xFF, fe[101 + bestU] & 0xFF, out tx, out ty);
            DispatchUnitToTile(fInst, bestU, tx, ty, (sbyte)(-sBld));
        }

        if (queuedNow > 0) {
            long now = JRuntime.CurrentTimeMillis();
            if (now - _lastHealToastMs >= 15000) {
                _lastHealToastMs = now;
                return queuedNow == 1
                    ? "Injured villager heading to Shaman's Sanctuary for healing"
                    : string.Format("{0} injured villagers heading to Shaman's Sanctuaries", queuedNow);
            }
        }
        return null;
    }

    public static int GetLiveWeaponStock(f fInst, int wCode) {
        if (fInst == null || wCode < 0 || wCode > 5 || fInst.f_a__Arr_Arr_S == null || fInst.f_a__Arr_Arr_S.Length <= 0) return 0;
        short[] res = fInst.f_a__Arr_Arr_S[0] as short[];
        if (res == null) return 0;

        b bInst = fInst.f_a__Lb_;
        if (bInst != null && bInst.f_b__Arr_B != null && bInst.f_a__Arr_S != null && bInst.f_a__Arr_S.Length > 105) {
            int idxRef = bInst.f_a__Arr_S[88] + wCode;
            int costRef = bInst.f_a__Arr_S[105] + wCode;
            if (idxRef >= 0 && idxRef < bInst.f_b__Arr_B.Length && costRef >= 0 && costRef < bInst.f_b__Arr_B.Length) {
                int resIdx = bInst.f_b__Arr_B[idxRef] & 0xFF;
                int delta = (int)bInst.f_b__Arr_B[costRef];
                if (resIdx < res.Length) {
                    int need = delta < 0 ? -delta : 1;
                    return Math.Max(0, (int)res[resIdx] / need);
                }
            }
        }
        if (wCode == 1 && res.Length > 3) return Math.Max(0, (int)res[3] / 5);
        return (5 + wCode < res.Length) ? Math.Max(0, (int)res[5 + wCode]) : 0;
    }

    public static List<int> GetSelectedVillagerIds(f fInst) {
        var ids = new List<int>();
        if (fInst == null || fInst.f_e__Arr_B == null) return ids;
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 1969) return ids;
        var seen = new HashSet<int>();
        if (fInst.f_F__B >= 0 && fInst.f_a__Arr_Arr_B != null && fInst.f_F__B < fInst.f_a__Arr_Arr_B.Length) {
            sbyte[] grp = fInst.f_a__Arr_Arr_B[fInst.f_F__B] as sbyte[];
            if (grp != null) {
                for (int i = 0; i < grp.Length; i++) {
                    int uid = grp[i] & 0xFF;
                    if (uid >= 1 && uid <= 50 && (fe[1919 + uid] & 0xFF) > 0 && seen.Add(uid)) {
                        ids.Add(uid);
                    }
                }
            }
        }
        if (ids.Count == 0 && fInst.f_k__B >= 1 && fInst.f_k__B <= 50) {
            int uid = fInst.f_k__B;
            if ((fe[1919 + uid] & 0xFF) > 0 && seen.Add(uid)) {
                ids.Add(uid);
            }
        }
        return ids;
    }

    private static bool StartWeaponErrandForUnit(f fInst, int storeSlot, int wCode, int u, int batchId, bool isCallToArms) {
        if (fInst == null || fInst.f_e__Arr_B == null || u < 1 || u > 50) return false;
        sbyte[] fe = fInst.f_e__Arr_B;
        if (storeSlot < 1 || storeSlot > 30 || fe.Length <= 8749 + storeSlot || fe[8505 + storeSlot] <= 0 || (fe[8749 + storeSlot] & 0xFF) != 6) {
            return false;
        }
        int curWeapon = fe[6565 + u] & 0xFF;
        if (curWeapon == wCode) return false;

        int storeX = fe[8383 + storeSlot] & 0xFF;
        int storeY = fe[8444 + storeSlot] & 0xFF;

        VillagerWorkSnapshot snap;
        if (_weaponErrands[u].Active) {
            snap = _weaponErrands[u].Snapshot;
        } else if (_healErrands[u].Active) {
            snap = _healErrands[u].Snapshot;
            ClearHealErrand(u);
        } else if (isCallToArms && _ctaHasSavedWork[u]) {
            snap = _ctaSavedWork[u];
        } else {
            snap = CaptureVillagerWork(fInst, u);
            if (snap.AutoTrainBld > 0) {
                ClearAutoTraining(u);
            }
        }

        if (isCallToArms && !_ctaHasSavedWork[u]) {
            _ctaHasSavedWork[u] = true;
            _ctaSavedWork[u] = snap;
        }
        _ctaStoneGatherActive[u] = false;
        _ctaStoneGatherTicks[u] = 0;

        if ((fe[505 + u] & 0xFF) < 15) {
            fe[505 + u] = 25;
        }

        bool outsideOnMap = IsUnitOutsideOnMap(fInst, u);
        bool needsExit = false;
        if (!outsideOnMap && (fe[4444 + u] & 0xFF) != storeSlot) {
            // Exit current building cleanly first, then dispatch to Store once outside
            fe[2828 + u] = 87;
            fe[6161 + u] = 3;
            needsExit = true;
        } else {
            fe[3131 + u] = (sbyte)storeX;
            fe[3232 + u] = (sbyte)storeY;
            fe[2828 + u] = (sbyte)(44 + wCode);
            fe[6161 + u] = 3;
            ModernPathfinding.NotifyOrder(u, storeX, storeY);
        }

        _weaponErrands[u] = new WeaponErrand {
            Active = true,
            StoreSlot = storeSlot,
            WeaponCode = wCode,
            PrevWeapon = curWeapon,
            Snapshot = snap,
            TicksActive = 0,
            StallTicks = 0,
            BatchId = batchId,
            AbortedOutOfStock = false,
            NeedsDispatchAfterExit = needsExit,
            IsCallToArms = isCallToArms
        };
        return true;
    }

    public static string AssignWeaponToVillagers(f fInst, int storeSlot, int wCode, List<int> unitIds, Func<int, string> getWeaponName) {
        string wName = getWeaponName != null ? getWeaponName(wCode) : ("WEAPON #" + wCode);
        if (fInst == null || fInst.f_e__Arr_B == null || unitIds == null) return "Unable to assign " + wName;
        if (wCode < 0 || wCode > 5) return "Unsupported gear type";
        sbyte[] fe = fInst.f_e__Arr_B;
        if (storeSlot < 1 || storeSlot > 30 || fe.Length <= 8749 + storeSlot || fe[8505 + storeSlot] <= 0 || (fe[8749 + storeSlot] & 0xFF) != 6) {
            return "Select a valid Store first!";
        }

        int stock = GetLiveWeaponStock(fInst, wCode);
        if (stock <= 0) {
            return "No " + wName + " left in Store!";
        }

        int batchId = ++_nextWeaponBatchId;
        int sentCount = 0;
        int alreadyEquipped = 0;
        var seen = new HashSet<int>();

        for (int i = 0; i < unitIds.Count; i++) {
            int u = unitIds[i];
            if (u < 1 || u > 50 || !seen.Add(u)) continue;
            if ((fe[1919 + u] & 0xFF) <= 0 || (fe[1414 + u] & 0xFF) < 12) continue;

            int curWeapon = fe[6565 + u] & 0xFF;
            if (curWeapon == wCode) {
                alreadyEquipped++;
                continue;
            }

            if (StartWeaponErrandForUnit(fInst, storeSlot, wCode, u, batchId, false)) {
                sentCount++;
            }
        }

        if (sentCount == 0) {
            return alreadyEquipped > 0
                ? string.Format("Selected villager{0} already equipped with {1}", alreadyEquipped == 1 ? "" : "s", wName)
                : "No eligible villagers selected";
        }
        if (sentCount > stock) {
            return string.Format("Ordered {0} villagers to collect {1} ({2} in stock — first come, first served)", sentCount, wName, stock);
        }
        return string.Format("Ordered {0} villager{1} to collect {2} (returning to work after)", sentCount, sentCount == 1 ? "" : "s", wName);
    }

    private static void DispatchToCallToArmsRally(f fInst, int u) {
        if (fInst == null || fInst.f_e__Arr_B == null || u < 1 || u > 50) return;
        sbyte[] fe = fInst.f_e__Arr_B;
        int mapW = Math.Max(1, (int)fInst.f_c__S);
        int mapH = Math.Max(1, (int)fInst.f_d__S);
        int rx = fe[0 + u] & 0xFF;
        int ry = fe[101 + u] & 0xFF;
        if (fInst.f_q__Arr_B != null && fInst.f_q__Arr_B.Length >= 2) {
            int qx = fInst.f_q__Arr_B[0] & 0xFF;
            int qy = fInst.f_q__Arr_B[1] & 0xFF;
            if (qx < mapW && qy < mapH) {
                rx = qx;
                ry = qy;
            }
        }
        fe[3939 + u] = 69;
        fe[2828 + u] = 0;
        fe[6161 + u] = 0;
        fe[6464 + u] = 69;
        DispatchUnitToTile(fInst, u, rx, ry, 0);
    }

    private static int PickBestCallToArmsWeapon(f fInst, int[] reservedByWeapon) {
        // Priority: highest-tier crafted weapons (5 -> 4 -> 3 -> 2 -> 0), then Stones (1) as fallback
        int[] craftedOrder = new int[] { 5, 4, 3, 2, 0 };
        for (int i = 0; i < craftedOrder.Length; i++) {
            int w = craftedOrder[i];
            int stock = GetLiveWeaponStock(fInst, w);
            int resv = (reservedByWeapon != null && w < reservedByWeapon.Length) ? reservedByWeapon[w] : 0;
            if (stock - resv > 0) return w;
        }
        // Fallback to Stones (wCode == 1) in Store
        int stoneStock = GetLiveWeaponStock(fInst, 1);
        int stoneResv = (reservedByWeapon != null && reservedByWeapon.Length > 1) ? reservedByWeapon[1] : 0;
        if (stoneStock - stoneResv > 0) return 1;
        // Second-chance FCFS: if any weapon or stones still have live stock > 0, allow queuing
        for (int i = 0; i < craftedOrder.Length; i++) {
            int w = craftedOrder[i];
            if (GetLiveWeaponStock(fInst, w) > 0) return w;
        }
        if (stoneStock > 0) return 1;
        return -1;
    }

    public static string UpdateWeaponErrands(f fInst, Func<int, string> getWeaponName) {
        if (fInst == null || fInst.f_v__B != 1 || fInst.f_e__Arr_B == null) {
            if (fInst == null || fInst.f_v__B != 1) ClearAllWeaponErrands();
            return null;
        }
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 8749 + 30 || fe.Length <= 6565 + 50) return null;

        int[] abortedByWeapon = new int[6];
        for (int u = 1; u <= 50; u++) {
            if (!_weaponErrands[u].Active) continue;

            int hp = fe[1919 + u] & 0xFF;
            int storeSlot = _weaponErrands[u].StoreSlot;
            bool isCta = _weaponErrands[u].IsCallToArms;
            if (hp <= 0 || IsUnitInCombat(fInst, u)) {
                ClearWeaponErrand(u);
                continue;
            }
            if (storeSlot < 1 || storeSlot > 30 || fe[8505 + storeSlot] <= 0) {
                var snapDead = _weaponErrands[u].Snapshot;
                ClearWeaponErrand(u);
                fe[2828 + u] = 0;
                fe[6161 + u] = 0;
                if (isCta && fInst.f_N__Z != 0) {
                    DispatchToCallToArmsRally(fInst, u);
                } else {
                    RestoreVillagerWork(fInst, u, snapDead);
                }
                continue;
            }

            _weaponErrands[u].TicksActive++;
            int wCode = _weaponErrands[u].WeaponCode;
            int curWeapon = fe[6565 + u] & 0xFF;
            int sub = fe[2828 + u] & 0xFF;
            int task = fe[6464 + u] & 0xFF;
            bool outsideOnMap = IsUnitOutsideOnMap(fInst, u);
            bool inExitOrPickup = (sub == 44 + wCode || sub == 85 || sub == 87 || sub == 83 || !outsideOnMap);

            // 0. If Call to Arms was cancelled (BACK TO WORK), abort Call-to-Arms arming errand cleanly
            if (isCta && fInst.f_N__Z == 0) {
                if (outsideOnMap && sub != 87) {
                    var snapCancel = _weaponErrands[u].Snapshot;
                    ClearWeaponErrand(u);
                    fe[3939 + u] = 69;
                    fe[1313 + u] = 0;
                    fe[404 + u] = 0;
                    fe[2828 + u] = 0;
                    fe[6161 + u] = 0;
                    fe[6464 + u] = 69;
                    RestoreVillagerWork(fInst, u, snapCancel);
                } else if (!outsideOnMap && sub != 87) {
                    _weaponErrands[u].AbortedOutOfStock = true;
                    fe[3939 + u] = 69;
                    fe[2828 + u] = 87;
                    fe[6161 + u] = 3;
                }
                continue;
            }

            // 0b. If unit needed to exit another building before walking to Store
            if (_weaponErrands[u].NeedsDispatchAfterExit) {
                if (outsideOnMap && sub != 87) {
                    int sx = fe[8383 + storeSlot] & 0xFF;
                    int sy = fe[8444 + storeSlot] & 0xFF;
                    fe[3131 + u] = (sbyte)sx;
                    fe[3232 + u] = (sbyte)sy;
                    fe[2828 + u] = (sbyte)(44 + wCode);
                    fe[6161 + u] = 3;
                    _weaponErrands[u].NeedsDispatchAfterExit = false;
                    _weaponErrands[u].StallTicks = 0;
                    ModernPathfinding.NotifyOrder(u, sx, sy);
                } else if (!outsideOnMap && sub != 87) {
                    fe[2828 + u] = 87;
                    fe[6161 + u] = 3;
                }
                continue;
            }

            // 1. If already aborted for out-of-stock while inside Store, finish exiting cleanly then resume work!
            if (_weaponErrands[u].AbortedOutOfStock) {
                if (outsideOnMap && sub != 87) {
                    var snapAbort = _weaponErrands[u].Snapshot;
                    ClearWeaponErrand(u);
                    fe[3939 + u] = 69;
                    fe[1313 + u] = 0;
                    fe[404 + u] = 0;
                    fe[2828 + u] = 0;
                    fe[6161 + u] = 0;
                    fe[6464 + u] = 69;
                    if (isCta && fInst.f_N__Z != 0) {
                        DispatchToCallToArmsRally(fInst, u);
                    } else {
                        RestoreVillagerWork(fInst, u, snapAbort);
                    }
                } else if (!outsideOnMap && sub != 87) {
                    fe[3939 + u] = 69;
                    fe[2828 + u] = 87;
                    fe[6161 + u] = 3;
                }
                continue;
            }

            // 2. Successfully equipped weapon and stepped outside Store -> resume original work (or rally if Call to Arms)
            if (curWeapon == wCode && outsideOnMap && !inExitOrPickup) {
                var snapDone = _weaponErrands[u].Snapshot;
                ClearWeaponErrand(u);
                fe[3939 + u] = 69;
                if (isCta && fInst.f_N__Z != 0) {
                    DispatchToCallToArmsRally(fInst, u);
                } else {
                    RestoreVillagerWork(fInst, u, snapDone);
                }
                continue;
            }

            // 3. First-come, first-served: Store stock reached 0 before villager got a weapon
            int stock = GetLiveWeaponStock(fInst, wCode);
            if (stock <= 0 && curWeapon != wCode && sub != 85) {
                if (isCta && fInst.f_N__Z != 0) {
                    // During Call to Arms, fall back immediately to next available weapon or Stones (1)
                    int nextW = PickBestCallToArmsWeapon(fInst, null);
                    if (nextW >= 0 && nextW != wCode) {
                        int sx2 = fe[8383 + storeSlot] & 0xFF;
                        int sy2 = fe[8444 + storeSlot] & 0xFF;
                        _weaponErrands[u].WeaponCode = nextW;
                        _weaponErrands[u].StallTicks = 0;
                        fe[3131 + u] = (sbyte)sx2;
                        fe[3232 + u] = (sbyte)sy2;
                        fe[2828 + u] = (sbyte)(44 + nextW);
                        fe[6161 + u] = 3;
                        if (outsideOnMap) ModernPathfinding.NotifyOrder(u, sx2, sy2);
                        continue;
                    }
                }
                if (outsideOnMap) {
                    var snapOos = _weaponErrands[u].Snapshot;
                    ClearWeaponErrand(u);
                    fe[3939 + u] = 69;
                    fe[1313 + u] = 0;
                    fe[404 + u] = 0;
                    fe[2828 + u] = 0;
                    fe[6161 + u] = 0;
                    fe[6464 + u] = 69;
                    if (isCta && fInst.f_N__Z != 0) {
                        DispatchToCallToArmsRally(fInst, u);
                    } else {
                        RestoreVillagerWork(fInst, u, snapOos);
                    }
                } else {
                    _weaponErrands[u].AbortedOutOfStock = true;
                    fe[3939 + u] = 69;
                    fe[2828 + u] = 87;
                    fe[6161 + u] = 3;
                }
                if (!isCta && wCode >= 0 && wCode < 6) abortedByWeapon[wCode]++;
                continue;
            }

            // 4. Doorway congestion / stall recovery when multiple villagers queue at the same Store
            if (task == 69 && sub == 0 && outsideOnMap && _weaponErrands[u].TicksActive >= 8) {
                if (curWeapon != wCode && stock > 0) {
                    _weaponErrands[u].StallTicks++;
                    if (_weaponErrands[u].StallTicks == 6 || _weaponErrands[u].StallTicks == 18 || _weaponErrands[u].StallTicks == 32) {
                        int sxR = fe[8383 + storeSlot] & 0xFF;
                        int syR = fe[8444 + storeSlot] & 0xFF;
                        if ((fe[505 + u] & 0xFF) < 15) fe[505 + u] = 25;
                        fe[3131 + u] = (sbyte)sxR;
                        fe[3232 + u] = (sbyte)syR;
                        fe[2828 + u] = (sbyte)(44 + wCode);
                        fe[6161 + u] = 3;
                        ModernPathfinding.NotifyOrder(u, sxR, syR);
                        continue;
                    }
                    if (_weaponErrands[u].StallTicks < 48) {
                        continue;
                    }
                }
                var snapIdle = _weaponErrands[u].Snapshot;
                ClearWeaponErrand(u);
                if (!isCta && curWeapon != wCode && stock <= 0 && wCode >= 0 && wCode < 6) {
                    abortedByWeapon[wCode]++;
                }
                fe[3939 + u] = 69;
                if (isCta && fInst.f_N__Z != 0) {
                    DispatchToCallToArmsRally(fInst, u);
                } else {
                    RestoreVillagerWork(fInst, u, snapIdle);
                }
                continue;
            } else {
                _weaponErrands[u].StallTicks = 0;
            }

            // 5. Safety timeout
            if (_weaponErrands[u].TicksActive > 600) {
                var snapTo = _weaponErrands[u].Snapshot;
                ClearWeaponErrand(u);
                fe[3939 + u] = 69;
                if (outsideOnMap) {
                    fe[1313 + u] = 0;
                    fe[404 + u] = 0;
                    fe[2828 + u] = 0;
                    fe[6161 + u] = 0;
                    if (isCta && fInst.f_N__Z != 0) {
                        DispatchToCallToArmsRally(fInst, u);
                    } else {
                        RestoreVillagerWork(fInst, u, snapTo);
                    }
                } else {
                    fe[2828 + u] = 87;
                    fe[6161 + u] = 3;
                }
            }
        }

        for (int w = 0; w < 6; w++) {
            if (abortedByWeapon[w] > 0) {
                string wName = getWeaponName != null ? getWeaponName(w) : ("WEAPON #" + w);
                return string.Format("Out of {0} — {1} villager{2} returning to work",
                    wName, abortedByWeapon[w], abortedByWeapon[w] == 1 ? "" : "s");
            }
        }
        return null;
    }

    // -------------------------------------------------------------------------
    // Call-to-Arms Auto-Arming (Store weapons -> fallback to Stones)
    // -------------------------------------------------------------------------

    public static void ClearAllCallToArmsArming() {
        _ctaWasActive = false;
        _ctaScanCooldown = 0;
        Array.Clear(_ctaHasSavedWork, 0, _ctaHasSavedWork.Length);
        Array.Clear(_ctaSavedWork, 0, _ctaSavedWork.Length);
        Array.Clear(_ctaStoneGatherActive, 0, _ctaStoneGatherActive.Length);
        Array.Clear(_ctaStoneGatherTicks, 0, _ctaStoneGatherTicks.Length);
    }

    public static bool IsUnitCallToArmsArming(int u) {
        if (u < 1 || u > 50) return false;
        return (_weaponErrands[u].Active && _weaponErrands[u].IsCallToArms) || _ctaStoneGatherActive[u];
    }

    public static void CaptureAllCallToArmsWorkSnapshots(f fInst) {
        _ctaWasActive = true;
        if (fInst == null || fInst.f_e__Arr_B == null) return;
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 6565 + 50) return;

        for (int u = 1; u <= 50; u++) {
            if ((fe[1919 + u] & 0xFF) <= 0) continue;
            int age = (fe.Length > 1414 + 50) ? (fe[1414 + u] & 0xFF) : 12;
            if (age < 12) continue;
            if (IsUnitInTraining(fInst, u)) continue;
            if (_ctaHasSavedWork[u]) continue; // Keep original pre-CTA work snapshot on repeat Call-to-Arms clicks

            VillagerWorkSnapshot snap;
            if (_healErrands[u].Active) {
                snap = _healErrands[u].Snapshot;
            } else if (_weaponErrands[u].Active) {
                snap = _weaponErrands[u].Snapshot;
            } else {
                snap = CaptureVillagerWork(fInst, u);
            }
            _ctaSavedWork[u] = snap;
            _ctaHasSavedWork[u] = true;
        }
    }

    public static void CancelCallToArmsArming(f fInst) {
        _ctaWasActive = false;
        _ctaScanCooldown = 0;
        if (fInst == null || fInst.f_e__Arr_B == null) {
            ClearAllCallToArmsArming();
            return;
        }
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 6565 + 50) {
            ClearAllCallToArmsArming();
            return;
        }

        for (int u = 1; u <= 50; u++) {
            bool hadCtaErrand = (_weaponErrands[u].Active && _weaponErrands[u].IsCallToArms);
            bool hasSaved = _ctaHasSavedWork[u];
            VillagerWorkSnapshot savedSnap = _ctaSavedWork[u];
            _ctaStoneGatherActive[u] = false;
            _ctaStoneGatherTicks[u] = 0;
            _ctaHasSavedWork[u] = false;
            _ctaSavedWork[u] = default(VillagerWorkSnapshot);

            if (hadCtaErrand) {
                var snap = hasSaved ? savedSnap : _weaponErrands[u].Snapshot;
                _weaponErrands[u].Snapshot = snap;
                if (IsUnitOutsideOnMap(fInst, u)) {
                    ClearWeaponErrand(u);
                    fe[3939 + u] = 69;
                    fe[1313 + u] = 0;
                    fe[404 + u] = 0;
                    fe[2828 + u] = 0;
                    fe[6161 + u] = 0;
                    fe[6464 + u] = 69;
                    RestoreVillagerWork(fInst, u, snap);
                } else {
                    _weaponErrands[u].AbortedOutOfStock = true;
                    fe[3939 + u] = 69;
                    fe[2828 + u] = 87;
                    fe[6161 + u] = 3;
                }
            } else if (hasSaved && (fe[1919 + u] & 0xFF) > 0 && !IsUnitInTraining(fInst, u) && !IsUnitHealing(fInst, u) && !IsUnitArming(u)) {
                if (savedSnap.AssignedBld > 0 || savedSnap.GatherKind != GatherResourceKind.None || savedSnap.AutoTrainBld > 0) {
                    if (IsUnitOutsideOnMap(fInst, u)) {
                        RestoreVillagerWork(fInst, u, savedSnap);
                    }
                }
            }
        }
    }

    private static int FindNearestStoreSlot(f fInst, int ux, int uy) {
        if (fInst == null || fInst.f_e__Arr_B == null) return -1;
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 8749 + 30) return -1;
        int bestStore = -1;
        int bestDist = int.MaxValue;
        for (int bld = 1; bld <= 30; bld++) {
            if (fe[8505 + bld] <= 0 || fe[8627 + bld] != 0) continue;
            if ((fe[8749 + bld] & 0xFF) != 6) continue;
            int bx = fe[8383 + bld] & 0xFF;
            int by = fe[8444 + bld] & 0xFF;
            int d = Math.Abs(ux - bx) + Math.Abs(uy - by);
            if (d < bestDist) {
                bestDist = d;
                bestStore = bld;
            }
        }
        return bestStore;
    }

    public static string UpdateCallToArmsAutoArming(f fInst, Func<int, string> getWeaponName) {
        if (fInst == null || fInst.f_v__B != 1 || fInst.f_o__Z != 0 || fInst.f_q__B == 3 || fInst.f_e__Arr_B == null) {
            if (fInst == null || fInst.f_v__B != 1) ClearAllCallToArmsArming();
            return null;
        }
        if (fInst.f_N__Z == 0) {
            if (_ctaWasActive) {
                CancelCallToArmsArming(fInst);
            }
            return null;
        }

        _ctaWasActive = true;
        if (_ctaScanCooldown > 0) {
            _ctaScanCooldown--;
            return null;
        }
        _ctaScanCooldown = 4;

        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 8749 + 30 || fe.Length <= 6565 + 50) return null;

        // Count weapons already reserved by in-flight weapon errands (FCFS)
        int[] reserved = new int[6];
        for (int u = 1; u <= 50; u++) {
            if (_weaponErrands[u].Active && _weaponErrands[u].WeaponCode >= 0 && _weaponErrands[u].WeaponCode < 6) {
                reserved[_weaponErrands[u].WeaponCode]++;
            }
        }

        int batchId = ++_nextWeaponBatchId;
        int sentStoreWeapons = 0;
        int sentStoreStones = 0;
        int sentMineStones = 0;

        for (int u = 1; u <= 50; u++) {
            int hp = fe[1919 + u] & 0xFF;
            int age = fe[1414 + u] & 0xFF;
            if (hp <= 0 || age < 12) {
                _ctaStoneGatherActive[u] = false;
                continue;
            }

            int curWeapon = fe[6565 + u] & 0xFF;
            if (curWeapon <= 5) {
                // Already carrying a weapon or stones (0..5)
                if (_ctaStoneGatherActive[u]) {
                    _ctaStoneGatherActive[u] = false;
                    DispatchToCallToArmsRally(fInst, u);
                }
                continue;
            }

            if (_weaponErrands[u].Active) continue;
            if (IsUnitInCombat(fInst, u)) continue;
            if (IsUnitInTraining(fInst, u)) continue;
            int sub = fe[2828 + u] & 0xFF;
            int task = fe[6464 + u] & 0xFF;
            if (sub == 57 || task == 57 || sub == 55) continue; // Don't interrupt active Shaman healing

            int ux = fe[0 + u] & 0xFF;
            int uy = fe[101 + u] & 0xFF;
            int storeSlot = FindNearestStoreSlot(fInst, ux, uy);
            int chosenW = (storeSlot > 0) ? PickBestCallToArmsWeapon(fInst, reserved) : -1;

            if (storeSlot > 0 && chosenW >= 0) {
                if (StartWeaponErrandForUnit(fInst, storeSlot, chosenW, u, batchId, true)) {
                    reserved[chosenW]++;
                    if (chosenW == 1) sentStoreStones++;
                    else sentStoreWeapons++;
                }
                continue;
            }

            // No Store weapons AND no Store stones left -> send empty-handed villager to gather stones on the map
            if (_ctaStoneGatherActive[u]) {
                _ctaStoneGatherTicks[u]++;
                if (_ctaStoneGatherTicks[u] < 120) continue;
                _ctaStoneGatherActive[u] = false;
                _ctaStoneGatherTicks[u] = 0;
            }
            int stX, stY;
            sbyte stObj;
            if (FindNearestReachableExploredResource(fInst, ux, uy, GatherResourceKind.Stone, out stX, out stY, out stObj)) {
                if (!_ctaHasSavedWork[u]) {
                    _ctaHasSavedWork[u] = true;
                    _ctaSavedWork[u] = CaptureVillagerWork(fInst, u);
                }
                _ctaStoneGatherActive[u] = true;
                _ctaStoneGatherTicks[u] = 0;
                if ((fe[505 + u] & 0xFF) < 15) fe[505 + u] = 25;
                DispatchUnitToTile(fInst, u, stX, stY, stObj);
                sentMineStones++;
            }
        }

        int totalSent = sentStoreWeapons + sentStoreStones + sentMineStones;
        if (totalSent > 0) {
            long now = JRuntime.CurrentTimeMillis();
            if (now - _lastCtaArmToastMs >= 5000) {
                _lastCtaArmToastMs = now;
                if (sentStoreWeapons > 0 && (sentStoreStones + sentMineStones) > 0) {
                    return string.Format("Call to Arms: {0} grabbing Store weapons, {1} collecting stones!",
                        sentStoreWeapons, sentStoreStones + sentMineStones);
                }
                if (sentStoreWeapons > 0) {
                    return string.Format("Call to Arms: {0} empty-handed villager{1} grabbing weapons from Store!",
                        sentStoreWeapons, sentStoreWeapons == 1 ? "" : "s");
                }
                return string.Format("Call to Arms: Store out of weapons — {0} villager{1} collecting stones!",
                    sentStoreStones + sentMineStones, (sentStoreStones + sentMineStones) == 1 ? "" : "s");
            }
        }
        return null;
    }

    // -------------------------------------------------------------------------
    // Depleted Resource Auto-Search + Clean Idle Fallback
    // -------------------------------------------------------------------------

    public static void ClearAllResourceTrackers() {
        Array.Clear(_gatherTrackers, 0, _gatherTrackers.Length);
    }

    private struct ResCandidate {
        public int X;
        public int Y;
        public int WalkX;
        public int WalkY;
        public sbyte Obj;
        public int Dist;
    }

    private static bool TryGetWalkableNeighborForResource(f fInst, int tx, int ty, out int wx, out int wy) {
        wx = -1;
        wy = -1;
        if (fInst == null || fInst.f_b__Arr_Arr_B == null) return false;
        int mapW = (int)fInst.f_c__S;
        int mapH = (int)fInst.f_d__S;
        for (int dy = -1; dy <= 1; dy++) {
            for (int dx = -1; dx <= 1; dx++) {
                if (dx == 0 && dy == 0) continue;
                int nx = tx + dx;
                int ny = ty + dy;
                if (nx < 0 || ny < 0 || nx >= mapW || ny >= mapH || ny >= fInst.f_b__Arr_Arr_B.Length) continue;
                sbyte[] tRow = fInst.f_b__Arr_Arr_B[ny] as sbyte[];
                if (tRow == null || nx >= tRow.Length) continue;
                if ((tRow[nx] & 0xFF) <= 80) {
                    wx = nx;
                    wy = ny;
                    return true;
                }
            }
        }
        return false;
    }

    private static bool FindNearestReachableExploredResource(
        f fInst, int ux, int uy, GatherResourceKind kind,
        out int bestX, out int bestY, out sbyte bestObj) {

        bestX = -1;
        bestY = -1;
        bestObj = 0;
        if (fInst == null || fInst.f_c__Arr_Arr_B == null || fInst.f_b__Arr_Arr_B == null || fInst.f_e__Arr_B == null) return false;
        if (kind != GatherResourceKind.Food && kind != GatherResourceKind.Wood && kind != GatherResourceKind.Stone) return false;

        int mapW = (int)fInst.f_c__S;
        int mapH = (int)fInst.f_d__S;
        if (mapW <= 4 || mapH <= 4 || mapW > 256 || mapH > 256) return false;

        bool revealAll = (fInst.f_s__Z != 0);
        var candidates = new List<ResCandidate>();

        for (int ty = 0; ty < mapH && ty < fInst.f_c__Arr_Arr_B.Length; ty++) {
            sbyte[] row = fInst.f_c__Arr_Arr_B[ty] as sbyte[];
            if (row == null) continue;
            int maxX = Math.Min(mapW, row.Length);
            for (int tx = 0; tx < maxX; tx++) {
                sbyte obj = row[tx];
                if (obj > -61 || obj < -110) continue;
                if (!revealAll && fInst.m_a___II_B(tx, ty) == 2) continue; // Unexplored black fog

                sbyte matchedObj;
                if (!TileMatchesGatherKind(fInst, tx, ty, kind, out matchedObj)) continue;

                int wx, wy;
                if (!TryGetWalkableNeighborForResource(fInst, tx, ty, out wx, out wy)) continue;

                int dist = Math.Abs(tx - ux) + Math.Abs(ty - uy);
                candidates.Add(new ResCandidate {
                    X = tx,
                    Y = ty,
                    WalkX = wx,
                    WalkY = wy,
                    Obj = matchedObj,
                    Dist = dist
                });
            }
        }

        if (candidates.Count == 0) return false;

        candidates.Sort(delegate(ResCandidate a, ResCandidate b) {
            return a.Dist.CompareTo(b.Dist);
        });

        int checks = Math.Min(candidates.Count, 12);
        for (int i = 0; i < checks; i++) {
            ResCandidate c = candidates[i];
            if (ModernPathfinding.IsReachable(fInst, ux, uy, c.WalkX, c.WalkY, 900)) {
                bestX = c.X;
                bestY = c.Y;
                bestObj = c.Obj;
                return true;
            }
        }
        return false;
    }

    private static GatherResourceKind DetectCurrentGatherKind(f fInst, int u) {
        sbyte[] fe = fInst.f_e__Arr_B;
        int icon = fe[2222 + u] & 0xFF;
        int task = fe[6464 + u] & 0xFF;
        int ord = fe[4747 + u];

        if (icon == 3 || icon == 7 || task == 31 || task == 32 || task == 12 || task == 16) return GatherResourceKind.Stone;
        if (icon == 2 || icon == 11 || task == 29 || task == 30 || task == 11 || task == 15) return GatherResourceKind.Wood;
        if (icon == 1 || icon == 5 || task == 10 || task == 14) return GatherResourceKind.Food;
        if (ord <= -61 && ord >= -110) {
            GatherResourceKind k;
            if (TryGetResourceKindIgnoreAmount(fInst, ord, out k)) return k;
        }
        return GatherResourceKind.None;
    }

    private static void TransitionVillagerCleanlyToIdle(f fInst, int u) {
        if (fInst == null || fInst.f_e__Arr_B == null || u < 1 || u > 50) return;
        sbyte[] fe = fInst.f_e__Arr_B;
        fe[6464 + u] = 69;
        fe[2828 + u] = 0;
        fe[2222 + u] = 0;
        fe[4747 + u] = 0;
        fe[4444 + u] = -1;
        fe[3131 + u] = -1;
        fe[3232 + u] = -1;
        fe[3939 + u] = 69;
        fe[1313 + u] = 0;
        fe[404 + u] = 0;
        fe[6161 + u] = 0;
    }

    public static string UpdateDepletedResourceGatherers(f fInst, Func<int, string> getUnitName) {
        if (fInst == null || fInst.f_v__B != 1 || fInst.f_o__Z != 0 || fInst.f_q__B == 3 || fInst.f_e__Arr_B == null || fInst.f_c__Arr_Arr_B == null) {
            if (fInst == null || fInst.f_v__B != 1) ClearAllResourceTrackers();
            return null;
        }
        if (fInst.f_N__Z != 0) return null; // Don't redirect defenders during Call to Arms

        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 9982 || fe.Length <= 6565 + 50) return null;
        int mapW = (int)fInst.f_c__S;
        int mapH = (int)fInst.f_d__S;

        string toastOut = null;
        for (int u = 1; u <= 50; u++) {
            if (_gatherTrackers[u].SearchCooldown > 0) _gatherTrackers[u].SearchCooldown--;

            int hp = fe[1919 + u] & 0xFF;
            int age = fe[1414 + u] & 0xFF;
            if (hp <= 0 || age < 12) {
                _gatherTrackers[u] = default(GatherTracker);
                continue;
            }
            if (_healErrands[u].Active || _weaponErrands[u].Active || _ctaStoneGatherActive[u] ||
                IsUnitInCombat(fInst, u) || IsUnitInTraining(fInst, u)) {
                _gatherTrackers[u] = default(GatherTracker);
                continue;
            }
            if (!IsUnitOutsideOnMap(fInst, u)) continue;

            int ux = fe[0 + u] & 0xFF;
            int uy = fe[101 + u] & 0xFF;
            int cargo = fe[2424 + u] & 0xFF;
            int ord = fe[4747 + u];
            int destX = fe[3131 + u] & 0xFF;
            int destY = fe[3232 + u] & 0xFF;

            // If manually assigned to a non-Store building, clear resource tracker
            if (ord <= -1 && ord >= -30) {
                int bSlot = -ord;
                int bt = (fe.Length > 8749 + bSlot) ? (fe[8749 + bSlot] & 0xFF) : 0;
                if (bt != 6) {
                    _gatherTrackers[u] = default(GatherTracker);
                    continue;
                }
            }

            GatherResourceKind curKind = DetectCurrentGatherKind(fInst, u);
            if (curKind != GatherResourceKind.None) {
                _gatherTrackers[u].Kind = curKind;
                if (ord <= -61 && ord >= -110) {
                    _gatherTrackers[u].TargetObj = (sbyte)ord;
                }
                if (destX < mapW && destY < mapH && destY < fInst.f_c__Arr_Arr_B.Length) {
                    sbyte[] dRow = fInst.f_c__Arr_Arr_B[destY] as sbyte[];
                    if (dRow != null && destX < dRow.Length && dRow[destX] <= -61 && dRow[destX] >= -110) {
                        _gatherTrackers[u].TargetX = destX;
                        _gatherTrackers[u].TargetY = destY;
                        _gatherTrackers[u].TargetObj = dRow[destX];
                    }
                }
                // Also capture adjacent resource node if standing right beside it
                if (_gatherTrackers[u].TargetObj == 0) {
                    for (int dy = -1; dy <= 1 && _gatherTrackers[u].TargetObj == 0; dy++) {
                        for (int dx = -1; dx <= 1; dx++) {
                            int nx = ux + dx, ny = uy + dy;
                            if (nx < 0 || ny < 0 || nx >= mapW || ny >= mapH || ny >= fInst.f_c__Arr_Arr_B.Length) continue;
                            sbyte[] nRow = fInst.f_c__Arr_Arr_B[ny] as sbyte[];
                            if (nRow == null || nx >= nRow.Length) continue;
                            sbyte oVal = nRow[nx];
                            GatherResourceKind adjKind;
                            if (oVal <= -61 && oVal >= -110 && TryGetResourceKindIgnoreAmount(fInst, oVal, out adjKind) && adjKind == curKind) {
                                _gatherTrackers[u].TargetX = nx;
                                _gatherTrackers[u].TargetY = ny;
                                _gatherTrackers[u].TargetObj = oVal;
                                break;
                            }
                        }
                    }
                }
            }

            GatherResourceKind trackedKind = _gatherTrackers[u].Kind;
            if (trackedKind != GatherResourceKind.Food && trackedKind != GatherResourceKind.Wood && trackedKind != GatherResourceKind.Stone) {
                continue;
            }
            if (cargo > 0) continue; // Let villager finish hauling cargo to Store first
            if (_gatherTrackers[u].SearchCooldown > 0) continue;

            // Check if the villager's target resource node is completely depleted (0 remaining)
            bool nodeDepleted = false;
            sbyte tObj = _gatherTrackers[u].TargetObj;
            if (tObj <= -61 && tObj >= -110) {
                nodeDepleted = IsResourceObjDepleted(fInst, tObj);
            } else if (_gatherTrackers[u].TargetX >= 0 && _gatherTrackers[u].TargetY >= 0 &&
                       _gatherTrackers[u].TargetX < mapW && _gatherTrackers[u].TargetY < mapH) {
                sbyte dummyObj;
                if (!TileMatchesGatherKind(fInst, _gatherTrackers[u].TargetX, _gatherTrackers[u].TargetY, trackedKind, out dummyObj)) {
                    nodeDepleted = true;
                }
            }

            if (!nodeDepleted) continue;

            // Search for another reachable explored tile of the exact same resource type!
            int nextX, nextY;
            sbyte nextObj;
            if (FindNearestReachableExploredResource(fInst, ux, uy, trackedKind, out nextX, out nextY, out nextObj)) {
                if ((fe[505 + u] & 0xFF) < 15) fe[505 + u] = 25;
                DispatchUnitToTile(fInst, u, nextX, nextY, nextObj);
                _gatherTrackers[u].TargetX = nextX;
                _gatherTrackers[u].TargetY = nextY;
                _gatherTrackers[u].TargetObj = nextObj;
                _gatherTrackers[u].SearchCooldown = 25;

                if (toastOut == null) {
                    long now = JRuntime.CurrentTimeMillis();
                    if (now - _lastDepletedToastMs >= 6000) {
                        _lastDepletedToastMs = now;
                        string uname = getUnitName != null ? getUnitName(u) : ("Villager #" + u);
                        string rLabel = trackedKind == GatherResourceKind.Food ? "food source"
                            : (trackedKind == GatherResourceKind.Wood ? "trees" : "stone deposit");
                        toastOut = uname + " moved to next " + rLabel + " (previous depleted)";
                    }
                }
            } else {
                // No reachable explored tile of this resource type exists -> transition cleanly to IDLE!
                TransitionVillagerCleanlyToIdle(fInst, u);
                _gatherTrackers[u] = default(GatherTracker);

                if (toastOut == null) {
                    long now = JRuntime.CurrentTimeMillis();
                    if (now - _lastDepletedToastMs >= 4000) {
                        _lastDepletedToastMs = now;
                        string uname = getUnitName != null ? getUnitName(u) : ("Villager #" + u);
                        string rLabel = trackedKind == GatherResourceKind.Food ? "food"
                            : (trackedKind == GatherResourceKind.Wood ? "wood" : "stone");
                        toastOut = uname + " is now idle — no reachable " + rLabel + " left!";
                    }
                }
            }
        }
        return toastOut;
    }

    public static int GetCombatSkills(f fInst, int u, out int melee, out int ranged, out int spy) {
        melee = 0;
        ranged = 0;
        spy = 0;
        if (fInst == null || fInst.f_e__Arr_B == null || u < 1 || u > 100) return 0;
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 7575 + u) return 0;
        melee = fe[1717 + u];
        ranged = fe[1616 + u];
        spy = fe[7575 + u];
        int best = melee;
        if (ranged > best) best = ranged;
        if (spy > best) best = spy;
        return best;
    }

    public static bool HasCombatGraduationSkill(f fInst, int u) {
        if (fInst == null || fInst.f_e__Arr_B == null || u < 1 || u > 50) return false;
        sbyte[] fe = fInst.f_e__Arr_B;
        if ((fe[1919 + u] & 0xFF) <= 0) return false;
        if ((fe[1414 + u] & 0xFF) < 12) return false;
        int melee, ranged, spy;
        int best = GetCombatSkills(fInst, u, out melee, out ranged, out spy);
        return best >= 5;
    }

    public static bool IsTrainedArmySoldier(f fInst, int u) {
        if (!HasCombatGraduationSkill(fInst, u)) return false;
        return !IsUnitInTraining(fInst, u);
    }

    public static bool IsEliteArmySoldier(f fInst, int u) {
        if (!IsTrainedArmySoldier(fInst, u)) return false;
        int melee, ranged, spy;
        return GetCombatSkills(fInst, u, out melee, out ranged, out spy) >= 7;
    }

    public static int CountArmySoldiers(f fInst) {
        if (fInst == null || fInst.f_e__Arr_B == null) return 0;
        int count = 0;
        for (int u = 1; u <= 50; u++) {
            if (IsTrainedArmySoldier(fInst, u)) count++;
        }
        return count;
    }

    public static string GetArmySpecialtyLabel(f fInst, int u) {
        int melee, ranged, spy;
        int best = GetCombatSkills(fInst, u, out melee, out ranged, out spy);
        bool elite = best >= 7;
        if (ranged > melee && ranged >= spy) {
            return (elite ? "Elite Archer Lv" : "Archer Lv") + best;
        }
        if (spy > melee && spy > ranged) {
            return (elite ? "Elite Scout Lv" : "Scout Lv") + best;
        }
        return (elite ? "Elite Warrior Lv" : "Warrior Lv") + best;
    }

    public static string GetTrainingProgressLabel(f fInst, int u) {
        int bt = GetTrainingBuildingType(fInst, u);
        if (bt < 0 && fInst != null && fInst.f_e__Arr_B != null && u >= 1 && u <= 50) {
            int task = fInst.f_e__Arr_B[6464 + u] & 0xFF;
            if (task == 72) bt = 5;
            else if (task >= 61 && task <= 64) bt = 1;
        }
        int bld = (fInst != null && fInst.f_e__Arr_B != null && fInst.f_e__Arr_B.Length > 4444 + u)
            ? (fInst.f_e__Arr_B[4444 + u] & 0xFF) : 0;
        int bLvl = (bld >= 1 && bld <= 30 && fInst.f_e__Arr_B.Length > 9115 + bld)
            ? Math.Max(1, fInst.f_e__Arr_B[9115 + bld] & 0xFF) : 1;
        int cap = bLvl >= 2 ? 7 : 5;
        int melee, ranged, spy;
        GetCombatSkills(fInst, u, out melee, out ranged, out spy);
        if (bt == 5) return string.Format("Training Range ({0}/{1})", ranged, cap);
        if (bt == 9) return string.Format("Training Scouts ({0}/{1})", spy, bLvl >= 2 ? 10 : 5);
        return string.Format("Training Gym ({0}/{1})", melee, cap);
    }

    public static bool IsUnitInCombat(f fInst, int u) {
        if (fInst == null || fInst.f_e__Arr_B == null || u < 1 || u > 100) return false;
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 6767 + u) return false;
        int hp = fe[1919 + u] & 0xFF;
        if (hp <= 0) return false;
        int maxHp = fe[6767 + u] & 0xFF;

        int task = fe[6464 + u] & 0xFF;
        int sub = fe[2828 + u] & 0xFF;
        int icon = fe[2222 + u] & 0xFF;
        int combatTimer = fe[3636 + u];

        if (u <= 50) {
            // Only flag true player combat: attack icon 13,
            // or targeting a living enemy unit (51..100) / enemy building (-60..-31).
            // Note: 79/80 are sitting/standing-up rest substates (not combat),
            // fe[4444+u] == -1 (255) is normal for outdoor gatherers, fe[4545+u] is building resident link,
            // 83 is entering a building, and 109/110 are walking/pathfinding substates.
            if (icon == 13) return true;
            int tgt1 = fe[4444 + u]; // signed sbyte
            if (tgt1 >= 51 && tgt1 <= 100 && fe.Length > 1919 + tgt1 && (fe[1919 + tgt1] & 0xFF) > 0) {
                return true;
            }
            int ord = fe[4747 + u]; // signed sbyte
            if (ord >= 51 && ord <= 100 && fe.Length > 1919 + ord && (fe[1919 + ord] & 0xFF) > 0) {
                return true;
            }
            if (ord <= -31 && ord >= -60) {
                int eb = -ord;
                if (fe.Length > 8505 + eb && fe[8505 + eb] > 0) return true;
            }
            return false;
        }

        if (icon == 13 || combatTimer > 0) return true;
        if (IsCombatStateCode(task) || IsCombatStateCode(sub)) return true;

        if (u >= 51) {
            if (maxHp > 0 && hp < maxHp) return true;
            if (u == fInst.f_W__B) return true;
            if (IsCursorOverUnit(fInst, u)) return true;
            for (int p = 1; p <= 50; p++) {
                if ((fe[1919 + p] & 0xFF) <= 0) continue;
                int pSub = fe[2828 + p] & 0xFF;
                int pTask = fe[6464 + p] & 0xFF;
                if (!IsCombatStateCode(pSub) && !IsCombatStateCode(pTask) && fe[3636 + p] <= 0 && (fe[2222 + p] & 0xFF) != 13) continue;
                if ((fe[4444 + p] & 0xFF) == u || (fe[4545 + p] & 0xFF) == u) return true;
            }
        }
        return false;
    }

    private static bool IsCombatStateCode(int code) {
        return code == 11 || code == 14 || code == 17 || code == 27 ||
               code == 60 || code == 83 || code == 109 || code == 110;
    }

    private static bool IsCursorOverUnit(f fInst, int unitId) {
        if (fInst == null || fInst.f_c__Arr_Arr_B == null) return false;
        int cy = fInst.f_K__B + fInst.f_A__B;
        int cx = fInst.f_I__B + fInst.f_y__B;
        if (cy < 0 || cy >= fInst.f_c__Arr_Arr_B.Length) return false;
        sbyte[] row = fInst.f_c__Arr_Arr_B[cy] as sbyte[];
        if (row == null || cx < 0 || cx >= row.Length) return false;
        return (row[cx] & 0xFF) == unitId;
    }

    public static void DrawEnemyOrAnimalHealthBar(f fInst) {
        if (fInst == null || fInst.f_s__Z != 0 || fInst.f_v__B != 1 || fInst.f_e__Arr_B == null) return;

        sbyte[] fe = fInst.f_e__Arr_B;
        int hp = 0;
        int maxHp = 0;

        if (fInst.f_Y__B == 29) {
            int u = fInst.f_aq__I;
            if (u < 51 || u > 100 || fe.Length <= 6767 + u) return;
            if (!IsUnitInCombat(fInst, u)) return;
            hp = fe[1919 + u] & 0xFF;
            maxHp = Math.Max(hp, fe[6767 + u] & 0xFF);
        } else if (fInst.f_Y__B == 108) {
            int a = fInst.f_aq__I;
            if (a < 0 || a >= 22 || fe.Length <= 9645 + a) return;
            hp = fe[9513 + a] & 0xFF;
            if (hp <= 0) return;
            int animalType = fe[9535 + a] & 0xFF;
            maxHp = hp;
            if (fInst.f_a__Arr_B != null && fInst.f_a__Arr_S != null && fInst.f_a__Arr_S.Length > 180) {
                int idx = fInst.f_a__Arr_S[180] + animalType;
                if (idx >= 0 && idx < fInst.f_a__Arr_B.Length) {
                    maxHp = Math.Max(hp, fInst.f_a__Arr_B[idx] & 0xFF);
                }
            }
            int state = fe[9557 + a] & 0xFF;
            bool injured = (hp < maxHp);
            bool attacking = (state >= 10);
            int curX = fInst.f_I__B + fInst.f_y__B;
            int curY = fInst.f_K__B + fInst.f_A__B;
            int ax = fe[9359 + a] & 0xFF;
            int ay = fe[9381 + a] & 0xFF;
            bool hovered = (curX == ax && curY == ay);
            bool targeted = false;
            if (!injured && !attacking && !hovered) {
                for (int p = 1; p <= 50; p++) {
                    if ((fe[1919 + p] & 0xFF) <= 0) continue;
                    int pTask = fe[6464 + p] & 0xFF;
                    int pSub = fe[2828 + p] & 0xFF;
                    if ((pTask == 11 || pSub == 11 || pTask == 17 || pSub == 17 || pTask == 60 || pSub == 60) &&
                        (fe[4444 + p] & 0xFF) == a) {
                        targeted = true;
                        break;
                    }
                    if ((fe[2222 + p] & 0xFF) == 13 || fe[3636 + p] > 0) {
                        int px = fe[0 + p] & 0xFF;
                        int py = fe[101 + p] & 0xFF;
                        if (Math.Abs(px - ax) <= 2 && Math.Abs(py - ay) <= 2) {
                            targeted = true;
                            break;
                        }
                    }
                }
            }
            if (!injured && !attacking && !hovered && !targeted) return;
        } else {
            return;
        }

        if (hp <= 0 || maxHp <= 0) return;
        if (f.f_a__Arr_Ljavax_microedition_lcdui_Graphics_ == null ||
            fInst.f_N__B < 0 || fInst.f_N__B >= f.f_a__Arr_Ljavax_microedition_lcdui_Graphics_.Length) return;
        JGraphics jg = f.f_a__Arr_Ljavax_microedition_lcdui_Graphics_[fInst.f_N__B] as JGraphics;
        if (jg == null || jg.Target == null || jg.Target.SuppressDraws) return;

        if (fInst.f_j__Arr_Arr_B == null || fInst.f_j__Arr_Arr_B.Length <= 13) return;
        sbyte[] j12 = fInst.f_j__Arr_Arr_B[12] as sbyte[];
        sbyte[] j13 = fInst.f_j__Arr_Arr_B[13] as sbyte[];

        float headX = fInst.f_ar__I + 11.0f;
        float headY = fInst.f_as__I + 8.0f;
        if (j12 != null && j13 != null && fInst.f_ao__I >= 0 && fInst.f_ao__I < j12.Length && fInst.f_ao__I < j13.Length) {
            headX += j12[fInst.f_ao__I];
            headY += j13[fInst.f_ao__I];
        } else {
            headX -= 2.0f;
            headY -= 6.0f;
        }
        float pct = Math.Max(0f, Math.Min(1f, (float)hp / Math.Max(1, maxHp)));

        Graphics hg = jg.Target.HdGraphics;
        int s = Math.Max(1, jg.Target.HdCanvasScale);
        if (hg != null) {
            var prevComp = hg.CompositingMode;
            var prevSmooth = hg.SmoothingMode;
            hg.CompositingMode = CompositingMode.SourceOver;
            hg.SmoothingMode = SmoothingMode.None;
            try {
                float w = 13.0f;
                float px = headX - 2.5f;
                float py = headY - 5.0f;
                FillHd(hg, s, Color.FromArgb(245, 24, 10, 10), px, py, w, 3.0f);
                FillHd(hg, s, Color.FromArgb(245, 68, 20, 20), px + 0.75f, py + 0.75f, w - 1.5f, 1.5f);
                float fillW = Math.Max(0.75f, (w - 1.5f) * pct);
                FillHd(hg, s, Color.FromArgb(255, 224, 42, 34), px + 0.75f, py + 0.75f, fillW, 1.5f);
                FillHd(hg, s, Color.FromArgb(255, 255, 118, 96), px + 0.75f, py + 0.75f, Math.Max(0.5f, fillW - 0.5f), 0.75f);
            } finally {
                hg.CompositingMode = prevComp;
                hg.SmoothingMode = prevSmooth;
            }
        } else {
            int px = (int)Math.Round(headX) - 2;
            int py = (int)Math.Round(headY) - 5;
            jg.SetColor(0x180A0A);
            jg.FillRect(px, py, 13, 3);
            int fw = Math.Max(1, (int)Math.Round(11f * pct));
            jg.SetColor(0xE02A22);
            jg.FillRect(px + 1, py + 1, fw, 1);
        }
    }

    public static void DrawUnitArmyGearAndTraining(f fInst) {
        if (fInst == null || fInst.f_s__Z != 0 || fInst.f_v__B != 1 || fInst.f_Y__B != 29 || fInst.f_at__I <= -1) return;
        if (fInst.f_ao__I < 0 || fInst.f_ap__I < 0) return;

        int u = fInst.f_aq__I;
        if (u < 1 || u > 50 || fInst.f_e__Arr_B == null) return;
        sbyte[] fe = fInst.f_e__Arr_B;
        if ((fe[1919 + u] & 0xFF) <= 0 || (fe[1414 + u] & 0xFF) < 12) return;

        // Only draw training progress bar on trainees; trained Army uniforms render natively via pi0_05_army*.png
        if (!IsUnitInTraining(fInst, u)) return;

        if (f.f_a__Arr_Ljavax_microedition_lcdui_Graphics_ == null ||
            fInst.f_N__B < 0 || fInst.f_N__B >= f.f_a__Arr_Ljavax_microedition_lcdui_Graphics_.Length) return;
        JGraphics jg = f.f_a__Arr_Ljavax_microedition_lcdui_Graphics_[fInst.f_N__B] as JGraphics;
        if (jg == null || jg.Target == null || jg.Target.SuppressDraws) return;

        if (fInst.f_j__Arr_Arr_B == null || fInst.f_j__Arr_Arr_B.Length <= 13) return;
        sbyte[] j12 = fInst.f_j__Arr_Arr_B[12] as sbyte[];
        sbyte[] j13 = fInst.f_j__Arr_Arr_B[13] as sbyte[];
        if (j12 == null || j13 == null) return;
        if (fInst.f_ao__I >= j12.Length || fInst.f_ap__I >= j12.Length) return;

        // Match f.m_b___III_V / FillRect half-tile sprite origin offset (+11, +8)
        float headX = fInst.f_ar__I + j12[fInst.f_ao__I] + 11.0f;
        float headY = fInst.f_as__I + j13[fInst.f_ao__I] + 8.0f;

        Graphics hg = jg.Target.HdGraphics;
        int s = Math.Max(1, jg.Target.HdCanvasScale);

        if (hg != null) {
            var prevComp = hg.CompositingMode;
            var prevSmooth = hg.SmoothingMode;
            hg.CompositingMode = CompositingMode.SourceOver;
            hg.SmoothingMode = SmoothingMode.None;
            try {
                DrawTrainingBarHd(hg, s, fInst, u, fe, headX, headY);
            } finally {
                hg.CompositingMode = prevComp;
                hg.SmoothingMode = prevSmooth;
            }
        } else {
            int roundProg = Math.Max(0, Math.Min(80, fe[404 + u] & 0xFF));
            int px = (int)Math.Round(headX) - 3;
            int py = (int)Math.Round(headY) - 9;
            jg.SetColor(0x28180A);
            jg.FillRect(px, py, 14, 3);
            int fw = Math.Max(1, (roundProg * 12) / 80);
            jg.SetColor(0xF6B828);
            jg.FillRect(px + 1, py + 1, fw, 1);
        }
    }

    private static void FillHd(Graphics hg, int s, Color c, float vx, float vy, float vw, float vh) {
        using (var br = new SolidBrush(c)) {
            hg.FillRectangle(br, vx * s, vy * s, vw * s, vh * s);
        }
    }

    private static void DrawTrainingBarHd(Graphics hg, int s, f fInst, int u, sbyte[] fe, float headX, float headY) {
        int roundProg = Math.Max(0, Math.Min(80, fe[404 + u] & 0xFF));
        float px = headX - 3.0f;
        float py = headY - 8.5f;
        float w = 14.0f;

        FillHd(hg, s, Color.FromArgb(245, 32, 20, 10), px, py, w, 3.0f);
        FillHd(hg, s, Color.FromArgb(245, 70, 50, 26), px + 0.75f, py + 0.75f, w - 1.5f, 1.5f);
        float fillW = Math.Max(0.75f, ((w - 1.5f) * roundProg) / 80.0f);
        FillHd(hg, s, Color.FromArgb(255, 248, 192, 48), px + 0.75f, py + 0.75f, fillW, 1.5f);
        FillHd(hg, s, Color.FromArgb(245, 255, 242, 168), px + 0.75f, py + 0.75f, Math.Max(0.5f, fillW - 0.5f), 0.75f);
    }

    // -------------------------------------------------------------------------
    // QoL Feature 1: Same-Role Visible Selection Helper (Double-Click)
    // -------------------------------------------------------------------------

    private static string ClassifyRoleKeyAndPlural(f fInst, int u, out string pluralLabel) {
        pluralLabel = "Villagers";
        if (fInst == null || fInst.f_e__Arr_B == null || u < 1 || u > 50) return "VILLAGER";

        Color dummyColor;
        string badge = GetVillagerJobBadge(fInst, u, out dummyColor);
        if (badge == "LUMBERJACK") { pluralLabel = "Lumberjacks"; return badge; }
        if (badge == "STONE MINER") { pluralLabel = "Stone Miners"; return badge; }
        if (badge == "FORAGER") { pluralLabel = "Foragers"; return badge; }
        if (badge == "HUNTER") { pluralLabel = "Hunters"; return badge; }
        if (badge == "BUILDER" || badge == "REPAIRER") { pluralLabel = "Builders"; return "BUILDER"; }
        if (badge == "SHAMAN") { pluralLabel = "Shamans"; return badge; }
        if (badge == "CARRIER") { pluralLabel = "Carriers"; return badge; }
        if (badge == "COOK") { pluralLabel = "Cooks"; return badge; }
        if (badge == "ARMOURER") { pluralLabel = "Armourers"; return badge; }
        if (badge == "CRAFTER") { pluralLabel = "Crafters"; return badge; }
        if (badge == "TOWER GUARD") { pluralLabel = "Tower Guards"; return badge; }
        if (badge == "CARETAKER") { pluralLabel = "Caretakers"; return badge; }
        if (badge == "DJ") { pluralLabel = "DJs"; return badge; }
        if (badge == "GYM TRAINEE") { pluralLabel = "Gym Trainees"; return badge; }
        if (badge == "RANGE TRAINEE") { pluralLabel = "Range Trainees"; return badge; }
        if (badge == "SCOUT TRAINEE") { pluralLabel = "Scout Trainees"; return badge; }
        if (badge == "HEALING") { pluralLabel = "Healing Villagers"; return badge; }
        if (badge == "ARMING") { pluralLabel = "Arming Villagers"; return badge; }
        if (badge == "RESTING") { pluralLabel = "Resting Villagers"; return badge; }

        if (IsTrainedArmySoldier(fInst, u)) {
            int m, r, sp;
            GetCombatSkills(fInst, u, out m, out r, out sp);
            if (r > m && r >= sp) {
                pluralLabel = "Archers";
                return "ARMY_ARCHER";
            }
            if (sp > m && sp > r) {
                pluralLabel = "Scouts";
                return "ARMY_SCOUT";
            }
            pluralLabel = "Warriors";
            return "ARMY_WARRIOR";
        }

        if (badge == "IDLE") { pluralLabel = "Idle Villagers"; return badge; }
        if (badge == "FIGHTING") { pluralLabel = "Fighters"; return badge; }
        if (badge == "MARCHING") { pluralLabel = "Marching Villagers"; return badge; }
        pluralLabel = "Villagers";
        return badge;
    }

    private static bool IsWorkerRoleKey(string key) {
        return key == "LUMBERJACK" || key == "STONE MINER" || key == "FORAGER" ||
               key == "HUNTER" || key == "BUILDER" || key == "CARRIER" ||
               key == "IDLE" || key == "SHAMAN" || key == "COOK" ||
               key == "ARMOURER" || key == "CRAFTER" || key == "CARETAKER" ||
               key == "DJ" || key == "TOWER GUARD" || key == "RESTING";
    }

    public static List<int> GetSameRoleVisibleUnitIds(f fInst, int clickedUnit, int minTx, int maxTx, int minTy, int maxTy, out string roleLabel) {
        roleLabel = "Villagers";
        var result = new List<int>();
        if (fInst == null || fInst.f_e__Arr_B == null || clickedUnit < 1 || clickedUnit > 50) return result;
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 1969) return result;
        if ((fe[1919 + clickedUnit] & 0xFF) <= 0 || (fe[1414 + clickedUnit] & 0xFF) < 12) return result;

        string targetKey = ClassifyRoleKeyAndPlural(fInst, clickedUnit, out roleLabel);
        bool isWorkerRole = IsWorkerRoleKey(targetKey);
        result.Add(clickedUnit);

        for (int u = 1; u <= 50; u++) {
            if (u == clickedUnit) continue;
            if ((fe[1919 + u] & 0xFF) <= 0 || (fe[1414 + u] & 0xFF) < 12) continue;
            if (!IsUnitOutsideOnMap(fInst, u)) continue;
            if (!isWorkerRole) {
                int ux = fe[0 + u] & 0xFF;
                int uy = fe[101 + u] & 0xFF;
                if (ux < minTx || ux > maxTx || uy < minTy || uy > maxTy) continue;
            }

            string otherPlural;
            string otherKey = ClassifyRoleKeyAndPlural(fInst, u, out otherPlural);
            if (otherKey == targetKey) {
                result.Add(u);
            }
        }

        if (!isWorkerRole && result.Count == 1) {
            for (int u = 1; u <= 50; u++) {
                if (u == clickedUnit) continue;
                if ((fe[1919 + u] & 0xFF) <= 0 || (fe[1414 + u] & 0xFF) < 12) continue;
                if (!IsUnitOutsideOnMap(fInst, u)) continue;
                string otherPlural;
                string otherKey = ClassifyRoleKeyAndPlural(fInst, u, out otherPlural);
                if (otherKey == targetKey) {
                    result.Add(u);
                }
            }
        }
        return result;
    }

    // -------------------------------------------------------------------------
    // QoL Feature 6: Training Building Rally Flags
    // -------------------------------------------------------------------------

    public static void SetTrainingRallyPoint(int bldSlot, int tx, int ty) {
        if (bldSlot < 1 || bldSlot > 30) return;
        _trainingRallySet[bldSlot] = true;
        _trainingRallyX[bldSlot] = tx;
        _trainingRallyY[bldSlot] = ty;
    }

    public static void ClearTrainingRallyPoint(int bldSlot) {
        if (bldSlot < 1 || bldSlot > 30) return;
        _trainingRallySet[bldSlot] = false;
        _trainingRallyX[bldSlot] = 0;
        _trainingRallyY[bldSlot] = 0;
    }

    public static bool TryGetTrainingRallyPoint(int bldSlot, out int tx, out int ty) {
        tx = 0;
        ty = 0;
        if (bldSlot < 1 || bldSlot > 30 || !_trainingRallySet[bldSlot]) return false;
        tx = _trainingRallyX[bldSlot];
        ty = _trainingRallyY[bldSlot];
        return true;
    }

    public static void ClearAllTrainingRallyPoints() {
        Array.Clear(_trainingRallySet, 0, _trainingRallySet.Length);
        Array.Clear(_trainingRallyX, 0, _trainingRallyX.Length);
        Array.Clear(_trainingRallyY, 0, _trainingRallyY.Length);
        Array.Clear(_pendingRallyAfterExit, 0, _pendingRallyAfterExit.Length);
        Array.Clear(_pendingRallyX, 0, _pendingRallyX.Length);
        Array.Clear(_pendingRallyY, 0, _pendingRallyY.Length);
        Array.Clear(_pendingRallyTicks, 0, _pendingRallyTicks.Length);
    }

    // -------------------------------------------------------------------------
    // QoL Feature 7: Shift-Click Queued Waypoints / Chained Orders
    // -------------------------------------------------------------------------

    public static void ClearQueuedOrders(int u) {
        if (u < 1 || u > 50) return;
        if (_queuedOrders[u] != null) _queuedOrders[u].Clear();
        _queuedOrderCooldown[u] = 0;
    }

    public static void ClearAllQueuedOrders() {
        for (int u = 1; u <= 50; u++) {
            if (_queuedOrders[u] != null) _queuedOrders[u].Clear();
            _queuedOrderCooldown[u] = 0;
        }
    }

    public static bool TryGetQueuedWaypoints(int u, List<Point> outPts) {
        if (outPts != null) outPts.Clear();
        if (u < 1 || u > 50 || _queuedOrders[u] == null || _queuedOrders[u].Count == 0) return false;
        if (outPts != null) {
            List<QueuedOrder> q = _queuedOrders[u];
            for (int i = 0; i < q.Count; i++) {
                outPts.Add(new Point(q[i].X, q[i].Y));
            }
        }
        return true;
    }

    private static sbyte ResolveShiftOrderObjVal(f fInst, int tx, int ty) {
        if (fInst == null || fInst.f_c__Arr_Arr_B == null) return 0;
        int mapW = (int)fInst.f_c__S;
        int mapH = (int)fInst.f_d__S;
        if (tx < 0 || ty < 0 || tx >= mapW || ty >= mapH || ty >= fInst.f_c__Arr_Arr_B.Length) return 0;
        if (fInst.f_s__Z == 0 && fInst.m_a___II_B(tx, ty) == 2) {
            return 0; // Unexplored black fog -> pure scout/move waypoint
        }
        sbyte[] row = fInst.f_c__Arr_Arr_B[ty] as sbyte[];
        if (row == null || tx >= row.Length) return 0;
        sbyte obj = row[tx];
        // Ignore friendly player units (1..50); allow enemies (51..100), buildings (-60..-1), resources (-110..-61)
        if (obj >= 1 && obj <= 50) return 0;
        return obj;
    }

    public static void EnqueueShiftOrder(f fInst, List<int> unitIds, int tx, int ty) {
        if (fInst == null || fInst.f_e__Arr_B == null || unitIds == null || unitIds.Count == 0) return;
        sbyte[] fe = fInst.f_e__Arr_B;
        int mapW = Math.Max(1, (int)fInst.f_c__S);
        int mapH = Math.Max(1, (int)fInst.f_d__S);
        tx = Math.Max(0, Math.Min(mapW - 1, tx));
        ty = Math.Max(0, Math.Min(mapH - 1, ty));

        sbyte objVal = ResolveShiftOrderObjVal(fInst, tx, ty);
        var seen = new HashSet<int>();

        for (int i = 0; i < unitIds.Count; i++) {
            int u = unitIds[i];
            if (u < 1 || u > 50 || !seen.Add(u)) continue;
            if ((fe[1919 + u] & 0xFF) <= 0 || (fe[1414 + u] & 0xFF) < 12) continue;

            if (_queuedOrders[u] == null) {
                _queuedOrders[u] = new List<QueuedOrder>();
            }
            List<QueuedOrder> q = _queuedOrders[u];

            bool isCompletelyIdle = _queuedOrderCooldown[u] == 0 &&
                                    (fe[6161 + u] & 0xFF) == 0 &&
                                    (fe[4343 + u] & 0xFF) == 0 &&
                                    fe[202 + u] == 0 &&
                                    fe[303 + u] == 0 &&
                                    (fe[6464 + u] & 0xFF) == 69 &&
                                    (fe[2828 + u] & 0xFF) == 0 &&
                                    (fe[2222 + u] & 0xFF) == 0 &&
                                    IsUnitOutsideOnMap(fInst, u) &&
                                    !_healErrands[u].Active &&
                                    !_weaponErrands[u].Active;

            if (isCompletelyIdle && q.Count == 0) {
                if ((fe[505 + u] & 0xFF) < 15) fe[505 + u] = 25;
                DispatchUnitToTile(fInst, u, tx, ty, objVal);
                _queuedOrderCooldown[u] = 4;
                continue;
            }

            if (q.Count < 16) {
                q.Add(new QueuedOrder { X = tx, Y = ty, ObjVal = objVal });
            }
        }
    }

    public static void UpdateQueuedOrders(f fInst) {
        if (fInst == null || fInst.f_v__B != 1 || fInst.f_o__Z != 0 || fInst.f_q__B == 3 || fInst.f_e__Arr_B == null) {
            if (fInst == null || fInst.f_v__B != 1) ClearAllQueuedOrders();
            return;
        }
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 6565 + 50) return;
        int mapW = (int)fInst.f_c__S;
        int mapH = (int)fInst.f_d__S;

        for (int u = 1; u <= 50; u++) {
            if (_queuedOrderCooldown[u] > 0) _queuedOrderCooldown[u]--;
            List<QueuedOrder> q = _queuedOrders[u];
            if (q == null || q.Count == 0) continue;

            int hp = fe[1919 + u] & 0xFF;
            if (hp <= 0) {
                q.Clear();
                continue;
            }
            if (_queuedOrderCooldown[u] > 0) continue;
            if (_healErrands[u].Active || _weaponErrands[u].Active || IsUnitInCombat(fInst, u)) continue;
            if (!IsUnitOutsideOnMap(fInst, u)) continue;

            // Never interrupt mid-tile animation step
            if (fe[202 + u] != 0 || fe[303 + u] != 0) continue;

            int task = fe[6464 + u] & 0xFF;
            int sub = fe[2828 + u] & 0xFF;
            int icon = fe[2222 + u] & 0xFF;
            int ord = fe[4747 + u];
            int ux = fe[0 + u] & 0xFF;
            int uy = fe[101 + u] & 0xFF;
            int dx = fe[3131 + u] & 0xFF;
            int dy = fe[3232 + u] & 0xFF;

            bool finishedIdle = (task == 69 && sub == 0 && icon == 0);
            bool reachedMoveWaypoint = (icon == 0 && ord == 0 && dx < mapW && dy < mapH &&
                                        Math.Max(Math.Abs(ux - dx), Math.Abs(uy - dy)) <= 1);
            if (!finishedIdle && !reachedMoveWaypoint) continue;

            QueuedOrder next = q[0];
            q.RemoveAt(0);

            // Re-validate dynamic target on tile (enemy/resource/building may have changed while walking)
            sbyte objToUse = ResolveShiftOrderObjVal(fInst, next.X, next.Y);
            if (next.ObjVal == 0) {
                objToUse = 0; // Preserve explicit Move/Scout waypoint even if an object appeared later
            }

            if ((fe[505 + u] & 0xFF) < 15) fe[505 + u] = 25;
            DispatchUnitToTile(fInst, u, next.X, next.Y, objToUse);
            _queuedOrderCooldown[u] = 4;
        }
    }
}
