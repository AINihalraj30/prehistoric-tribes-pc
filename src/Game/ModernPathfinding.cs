using System;
using System.Collections.Generic;
using System.Drawing;

/// <summary>
/// Modern bounded A* pathfinding, line-of-sight smoothing, multi-chunk long-range routing,
/// stuck-detection recovery, and thread-safe active path readout for Prehistoric Tribes (PC port).
///
/// Integrates cleanly with the J2ME engine's native path buffer (b.f_a__Arr_Arr_Arr_B[0/1][u],
/// fe[707+u] step cursor, fe[808+u] path length) without breaking doorway entry (sub==83),
/// training, weapon errands, shaman healing, combat engagement, resource gathering,
/// or Chapter 4 (f_q__B == 3).
///
/// Compatible with .NET Framework 4.0 (C# 5 syntax only).
/// </summary>
public static class ModernPathfinding {
    private const int MaxUnits = 51;           // Player unit IDs are 1..50
    private const int MaxMapDim = 256;
    private const int MaxGridSize = MaxMapDim * MaxMapDim;
    private const int NativePathCap = 75;      // Native buffer is 80; keep 5-slot safety margin
    private const int MaxFullPath = 512;       // Full multi-chunk A* path buffer per unit
    private const int MaxSearchesPerTick = 4;  // Non-blocking per-tick budget
    private const int DefaultMaxNodes = 2600;  // Bounded A* expansion limit per search
    private const int StuckThresholdTicks = 12;
    private const int ReplanCooldownTicks = 10;
    private const int PendingRescueWindowTicks = 20;

    // 8-directional neighbor offsets (cardinal first, then diagonal)
    private static readonly int[] DirX = { 0, 1, 0, -1, 1, 1, -1, -1 };
    private static readonly int[] DirY = { -1, 0, 1, 0, -1, 1, 1, -1 };
    private static readonly int[] DirCost = { 10, 10, 10, 10, 14, 14, 14, 14 };

    // Reusable O(1)-clear A* workspace buffers (zero per-tick heap allocations)
    private static readonly int[] _gScore = new int[MaxGridSize];
    private static readonly int[] _parent = new int[MaxGridSize];
    private static readonly int[] _closedStamp = new int[MaxGridSize];
    private static readonly int[] _openStamp = new int[MaxGridSize];
    private static readonly int[] _heapNode = new int[MaxGridSize + 4];
    private static readonly int[] _heapF = new int[MaxGridSize + 4];
    private static int _searchStamp = 1;

    // Reusable scratch buffers for path reconstruction, LOS smoothing, and 8-connected rasterization
    private static readonly int[] _rawX = new int[MaxFullPath + 16];
    private static readonly int[] _rawY = new int[MaxFullPath + 16];
    private static readonly int[] _smoothX = new int[MaxFullPath + 16];
    private static readonly int[] _smoothY = new int[MaxFullPath + 16];
    private static readonly int[] _rasterX = new int[MaxFullPath + 16];
    private static readonly int[] _rasterY = new int[MaxFullPath + 16];

    // Per-unit tracking state (1..50)
    private static readonly int[] _lastPathedDestX = new int[MaxUnits];
    private static readonly int[] _lastPathedDestY = new int[MaxUnits];
    private static readonly int[] _pendingDestX = new int[MaxUnits];
    private static readonly int[] _pendingDestY = new int[MaxUnits];
    private static readonly int[] _pendingTick = new int[MaxUnits];
    private static readonly int[] _lastTileX = new int[MaxUnits];
    private static readonly int[] _lastTileY = new int[MaxUnits];
    private static readonly int[] _stallTicks = new int[MaxUnits];
    private static readonly int[] _cooldownUntilTick = new int[MaxUnits];

    // Multi-chunk full path cache per unit (supports paths longer than native 80-step limit)
    private static readonly byte[][] _cachedPathX = new byte[MaxUnits][];
    private static readonly byte[][] _cachedPathY = new byte[MaxUnits][];
    private static readonly int[] _cachedPathLen = new int[MaxUnits];
    private static readonly int[] _cachedPathCursor = new int[MaxUnits];
    private static readonly int[] _cachedGoalX = new int[MaxUnits];
    private static readonly int[] _cachedGoalY = new int[MaxUnits];

    // Thread-safe active path snapshot per unit for UI ground trail rendering (TryGetActivePath)
    private static readonly object _visLock = new object();
    private static readonly byte[][] _visPathX = new byte[MaxUnits][];
    private static readonly byte[][] _visPathY = new byte[MaxUnits][];
    private static readonly int[] _visPathLen = new int[MaxUnits];
    private static readonly int[] _visPathCursor = new int[MaxUnits];

    private static int _tickCounter = 0;
    private static int _roundRobinStart = 1;

    static ModernPathfinding() {
        for (int u = 0; u < MaxUnits; u++) {
            _lastPathedDestX[u] = -1;
            _lastPathedDestY[u] = -1;
            _pendingDestX[u] = -1;
            _pendingDestY[u] = -1;
            _lastTileX[u] = -1;
            _lastTileY[u] = -1;
            _cachedGoalX[u] = -1;
            _cachedGoalY[u] = -1;
        }
    }

    /// <summary>
    /// Resets all cached paths and per-unit tracking state.
    /// Call when leaving gameplay (fInst.f_v__B != 1) or loading a save slot.
    /// </summary>
    public static void Reset() {
        _tickCounter = 0;
        _roundRobinStart = 1;
        for (int u = 0; u < MaxUnits; u++) {
            _lastPathedDestX[u] = -1;
            _lastPathedDestY[u] = -1;
            _pendingDestX[u] = -1;
            _pendingDestY[u] = -1;
            _pendingTick[u] = 0;
            _lastTileX[u] = -1;
            _lastTileY[u] = -1;
            _stallTicks[u] = 0;
            _cooldownUntilTick[u] = 0;
            _cachedPathLen[u] = 0;
            _cachedPathCursor[u] = 0;
            _cachedGoalX[u] = -1;
            _cachedGoalY[u] = -1;
        }
        lock (_visLock) {
            for (int u = 0; u < MaxUnits; u++) {
                _visPathLen[u] = 0;
                _visPathCursor[u] = 0;
            }
        }
    }

    /// <summary>
    /// Lightweight, thread-safe read-only helper that fills outPoints with unit u's remaining
    /// smoothed A* tile waypoints (starting from its current tile). Reuses caller's List&lt;Point&gt;
    /// for zero per-frame allocations in UI ground trail rendering.
    /// </summary>
    public static bool TryGetActivePath(int u, List<Point> outPoints) {
        if (outPoints == null) return false;
        outPoints.Clear();
        if (u < 1 || u >= MaxUnits) return false;

        lock (_visLock) {
            int len = _visPathLen[u];
            int cursor = _visPathCursor[u];
            byte[] vx = _visPathX[u];
            byte[] vy = _visPathY[u];
            if (len <= 1 || vx == null || vy == null || cursor < 0 || cursor >= len - 1) {
                return false;
            }
            for (int i = cursor; i < len; i++) {
                outPoints.Add(new Point((int)vx[i], (int)vy[i]));
            }
            return outPoints.Count >= 2;
        }
    }

    /// <summary>
    /// Registers an intended order destination for unit u so if J2ME's crude wall-follower
    /// aborts on the next tick around a lake/cliff/building (or on Rally Flag / Shift-queued
    /// fog-of-war marches), ModernPathfinding immediately rescues it with A*.
    /// </summary>
    public static void NotifyOrder(int u, int destX, int destY) {
        if (u < 1 || u >= MaxUnits) return;
        _pendingDestX[u] = destX;
        _pendingDestY[u] = destY;
        _pendingTick[u] = _tickCounter;
        _lastPathedDestX[u] = -1;
        _lastPathedDestY[u] = -1;
        _cachedPathLen[u] = 0;
        _cachedPathCursor[u] = 0;
        _stallTicks[u] = 0;
        ClearVisualPath(u);
    }

    /// <summary>
    /// Per-tick non-blocking pathfinding manager.
    /// Call from Program.cs OnGameTickBoundary() when fInst.f_v__B == 1 and not Chapter 4.
    /// </summary>
    public static void Update(f fInst) {
        if (fInst == null || fInst.f_v__B != 1 || fInst.f_o__Z != 0) return;
        if (fInst.f_q__B == 3) return; // Chapter 4 non-RTS mission: never interfere

        b bInst = fInst.f_a__Lb_;
        sbyte[] fe = fInst.f_e__Arr_B;
        if (bInst == null || fe == null || fe.Length <= 8749 + 30) return;
        if (bInst.f_a__Arr_Arr_Arr_B == null || bInst.f_a__Arr_Arr_Arr_B.Length < 2) return;
        if (fInst.f_b__Arr_Arr_B == null || fInst.f_c__Arr_Arr_B == null) return;

        int mapW = (int)fInst.f_c__S;
        int mapH = (int)fInst.f_d__S;
        if (mapW <= 4 || mapH <= 4 || mapW > MaxMapDim || mapH > MaxMapDim) return;

        _tickCounter++;

        object[] terrObj = fInst.f_b__Arr_Arr_B;
        object[] objObj = fInst.f_c__Arr_Arr_B;
        int searchesUsed = 0;

        // Pass 1: Track newly issued orders (fe[6161+u] == 2) before J2ME parses them
        for (int u = 1; u <= 50; u++) {
            int hp = fe[1919 + u] & 0xFF;
            if (hp <= 0) {
                ClearUnitState(u);
                continue;
            }
            if (fe[6161 + u] == 2) {
                int pdx = fe[3131 + u] & 0xFF;
                int pdy = fe[3232 + u] & 0xFF;
                if (pdx < mapW && pdy < mapH) {
                    _pendingDestX[u] = pdx;
                    _pendingDestY[u] = pdy;
                    _pendingTick[u] = _tickCounter;
                    _lastPathedDestX[u] = -1;
                    _lastPathedDestY[u] = -1;
                    _cachedPathLen[u] = 0;
                    _cachedPathCursor[u] = 0;
                    _stallTicks[u] = 0;
                }
            }
        }

        // Pass 2: Round-robin over units 1..50 so all units share the per-tick A* budget fairly
        int startU = _roundRobinStart;
        for (int offset = 0; offset < 50; offset++) {
            int u = ((startU - 1 + offset) % 50) + 1;

            int hp = fe[1919 + u] & 0xFF;
            if (hp <= 0) continue;

            // Never touch units with an unparsed order, paused, or non-outdoor state
            if (fe[6161 + u] == 2) continue;
            if (fe[5050 + u] != 0) continue;
            if (fe[1313 + u] == -1) continue;

            // Never mutate path while unit is mid-step between tiles
            if (fe[202 + u] != 0 || fe[303 + u] != 0) {
                _stallTicks[u] = 0;
                continue;
            }

            int ux = fe[0 + u] & 0xFF;
            int uy = fe[101 + u] & 0xFF;
            if (ux >= mapW || uy >= mapH) continue;

            // Only manage units physically standing outdoors on the map grid
            sbyte[] uRow = uy < objObj.Length ? (objObj[uy] as sbyte[]) : null;
            if (uRow == null || ux >= uRow.Length || uRow[ux] != (sbyte)u) {
                _stallTicks[u] = 0;
                _cachedPathLen[u] = 0;
                ClearVisualPath(u);
                continue;
            }

            // Advance visual path cursor as the unit steps along its route
            AdvanceVisualPathCursor(u, ux, uy);

            int dx = fe[3131 + u] & 0xFF;
            int dy = fe[3232 + u] & 0xFF;
            int stepIdx = fe[707 + u] & 0xFF;
            int pathLen = fe[808 + u] & 0xFF;
            int failCount = fe[4848 + u] & 0xFF;
            int sub = fe[2828 + u] & 0xFF;

            // Rescue from J2ME instant-abort: if a brand-new order (including Rally Flag / Shift-queue
            // fog-of-war orders) was wiped back to (ux, uy) because J2ME wall-follower failed, restore it for A*
            bool rescuedPending = false;
            if (_pendingDestX[u] >= 0 && (_tickCounter - _pendingTick[u]) <= PendingRescueWindowTicks) {
                int pdx = _pendingDestX[u];
                int pdy = _pendingDestY[u];
                if (dx == ux && dy == uy && pathLen == 0 && (pdx != ux || pdy != uy)) {
                    int pCheb = Math.Max(Math.Abs(pdx - ux), Math.Abs(pdy - uy));
                    if (pCheb >= 2) {
                        dx = pdx;
                        dy = pdy;
                        rescuedPending = true;
                    }
                } else if (pathLen > 0 && (dx != ux || dy != uy)) {
                    // Engine kept the destination and started pathing; clear pending
                    _pendingDestX[u] = -1;
                    _pendingDestY[u] = -1;
                }
            } else if (_pendingDestX[u] >= 0 && (_tickCounter - _pendingTick[u]) > PendingRescueWindowTicks) {
                _pendingDestX[u] = -1;
                _pendingDestY[u] = -1;
            }

            if (dx >= mapW || dy >= mapH) continue;

            int cheb = Math.Max(Math.Abs(dx - ux), Math.Abs(dy - uy));

            // Close-range / doorway safety: never interfere within 1 tile of destination
            // (preserves building doorway entry sub==83, gathering, melee combat, weapon pickup, healing)
            if (cheb <= 1) {
                _stallTicks[u] = 0;
                _cachedPathLen[u] = 0;
                _lastTileX[u] = ux;
                _lastTileY[u] = uy;
                ClearVisualPath(u);
                continue;
            }

            // Extra doorway & Sanctuary healing safety:
            // - Never interfere when unit is adjacent to its target building (fe[4444+u] or fe[4747+u])
            // - Never interfere with Shaman (sub==55/57) or heal patients queuing/entering within 4 tiles of their Sanctuary (bt==8)
            if (IsInBuildingDoorwayOrSanctuaryZone(fInst, fe, objObj, mapW, mapH, u, ux, uy, dx, dy, sub)) {
                _stallTicks[u] = 0;
                _cachedPathLen[u] = 0;
                _pendingDestX[u] = -1;
                _pendingDestY[u] = -1;
                _lastTileX[u] = ux;
                _lastTileY[u] = uy;
                ClearVisualPath(u);
                continue;
            }

            // Update stall tracker
            bool hasActiveNativePath = (pathLen > 0 && stepIdx < pathLen);
            if (!hasActiveNativePath && !rescuedPending && failCount == 0) {
                ClearVisualPath(u);
            }
            if (_lastTileX[u] == ux && _lastTileY[u] == uy) {
                if (hasActiveNativePath || failCount > 0) {
                    _stallTicks[u]++;
                }
            } else {
                _lastTileX[u] = ux;
                _lastTileY[u] = uy;
                _stallTicks[u] = 0;
            }

            // Fast O(1) multi-chunk continuation: if we have a cached long A* path to (dx, dy)
            // and the unit is near the end of its current native chunk, feed the next chunk without A*!
            if (_cachedPathLen[u] > 0 && _cachedGoalX[u] == dx && _cachedGoalY[u] == dy &&
                (!hasActiveNativePath || stepIdx >= pathLen - 2)) {
                if (TryFeedNextCachedChunk(bInst, fe, terrObj, objObj, mapW, mapH, u, ux, uy)) {
                    _stallTicks[u] = 0;
                    continue;
                }
            }

            // Decide whether this unit needs an A* path right now
            bool destChanged = (dx != _lastPathedDestX[u] || dy != _lastPathedDestY[u]);
            bool isStuck = (_stallTicks[u] >= StuckThresholdTicks) || (failCount > 0);
            bool nextStepBlocked = hasActiveNativePath && IsNextNativeStepHardBlocked(bInst, fe, terrObj, objObj, mapW, mapH, u, stepIdx);

            bool shouldPath = false;
            bool avoidDynamic = false;

            if (rescuedPending) {
                shouldPath = true;
                avoidDynamic = false;
            } else if (hasActiveNativePath && destChanged && cheb >= 2) {
                // Engine just started walking on a crude J2ME path -> upgrade to optimal smoothed A*!
                shouldPath = true;
                avoidDynamic = false;
            } else if (isStuck && (hasActiveNativePath || failCount > 0)) {
                // Unit is stuck or J2ME pathfinder failed -> replan around dynamic blocking units too!
                shouldPath = true;
                avoidDynamic = true;
            } else if (nextStepBlocked) {
                // Next waypoint became blocked (e.g. newly built structure) -> replan immediately!
                shouldPath = true;
                avoidDynamic = true;
            }

            if (!shouldPath) continue;
            if (!rescuedPending && _tickCounter < _cooldownUntilTick[u]) continue;

            if (searchesUsed >= MaxSearchesPerTick) {
                _roundRobinStart = u;
                break;
            }

            searchesUsed++;
            bool ok = ComputeAndInjectPath(fInst, bInst, fe, terrObj, objObj, mapW, mapH, u, ux, uy, dx, dy, avoidDynamic, DefaultMaxNodes);
            if (ok) {
                if (rescuedPending) {
                    fe[3131 + u] = (sbyte)dx;
                    fe[3232 + u] = (sbyte)dy;
                    _pendingDestX[u] = -1;
                    _pendingDestY[u] = -1;
                }
                _lastPathedDestX[u] = dx;
                _lastPathedDestY[u] = dy;
                _stallTicks[u] = 0;
                _cooldownUntilTick[u] = _tickCounter + 4;
            } else {
                // Unreachable or budget exceeded: clear pending so we don't retry every tick
                if (rescuedPending) {
                    _pendingDestX[u] = -1;
                    _pendingDestY[u] = -1;
                }
                _lastPathedDestX[u] = dx;
                _lastPathedDestY[u] = dy;
                _stallTicks[u] = 0;
                _cooldownUntilTick[u] = _tickCounter + ReplanCooldownTicks;
            }
        }

        if (searchesUsed < MaxSearchesPerTick) {
            _roundRobinStart = (_roundRobinStart % 50) + 1;
        }
    }

    /// <summary>
    /// Computes an optimal smoothed A* path for unit u to (destX, destY) and injects it directly
    /// into the engine's native path buffer. Returns true if a valid path was found and injected.
    /// Safe to call from ArmyVisuals or verification tests.
    /// </summary>
    public static bool RequestPath(f fInst, int u, int destX, int destY) {
        if (fInst == null || fInst.f_e__Arr_B == null || u < 1 || u >= MaxUnits) return false;
        b bInst = fInst.f_a__Lb_;
        if (bInst == null || bInst.f_a__Arr_Arr_Arr_B == null || bInst.f_a__Arr_Arr_Arr_B.Length < 2) return false;
        if (fInst.f_b__Arr_Arr_B == null || fInst.f_c__Arr_Arr_B == null) return false;

        int mapW = (int)fInst.f_c__S;
        int mapH = (int)fInst.f_d__S;
        if (mapW <= 4 || mapH <= 4 || mapW > MaxMapDim || mapH > MaxMapDim) return false;
        if (destX < 0 || destY < 0 || destX >= mapW || destY >= mapH) return false;

        sbyte[] fe = fInst.f_e__Arr_B;
        int ux = fe[0 + u] & 0xFF;
        int uy = fe[101 + u] & 0xFF;
        if (ux >= mapW || uy >= mapH) return false;
        if (ux == destX && uy == destY) return true;

        bool ok = ComputeAndInjectPath(
            fInst, bInst, fe, fInst.f_b__Arr_Arr_B, fInst.f_c__Arr_Arr_B,
            mapW, mapH, u, ux, uy, destX, destY, false, DefaultMaxNodes);
        if (ok) {
            fe[3131 + u] = (sbyte)destX;
            fe[3232 + u] = (sbyte)destY;
            _lastPathedDestX[u] = destX;
            _lastPathedDestY[u] = destY;
            _stallTicks[u] = 0;
        }
        return ok;
    }

    /// <summary>
    /// Fast bounded A* reachability query between (startX, startY) and (goalX, goalY).
    /// Useful for AI resource/store search (e.g., depleted resource gatherers checking if a
    /// candidate resource tile is actually reachable around water/cliffs).
    /// </summary>
    public static bool IsReachable(f fInst, int startX, int startY, int goalX, int goalY, int maxNodes) {
        if (fInst == null || fInst.f_b__Arr_Arr_B == null || fInst.f_c__Arr_Arr_B == null) return false;
        int mapW = (int)fInst.f_c__S;
        int mapH = (int)fInst.f_d__S;
        if (mapW <= 4 || mapH <= 4 || mapW > MaxMapDim || mapH > MaxMapDim) return false;
        if (startX < 0 || startY < 0 || startX >= mapW || startY >= mapH) return false;
        if (goalX < 0 || goalY < 0 || goalX >= mapW || goalY >= mapH) return false;
        if (Math.Max(Math.Abs(goalX - startX), Math.Abs(goalY - startY)) <= 1) return true;

        int budget = maxNodes > 0 ? maxNodes : 1200;
        int outLen;
        return RunBoundedAStar(
            fInst.f_e__Arr_B, fInst.f_b__Arr_Arr_B, fInst.f_c__Arr_Arr_B,
            mapW, mapH, 0, startX, startY, goalX, goalY, false, budget, false, out outLen);
    }

    // -------------------------------------------------------------------------
    // Core A* + Line-of-Sight Smoothing + Native Buffer Injection
    // -------------------------------------------------------------------------

    private static bool ComputeAndInjectPath(
        f fInst, b bInst, sbyte[] fe, object[] terrObj, object[] objObj,
        int mapW, int mapH, int u, int startX, int startY, int goalX, int goalY,
        bool avoidDynamic, int maxNodes) {

        int rawLen;
        if (!RunBoundedAStar(fe, terrObj, objObj, mapW, mapH, u, startX, startY, goalX, goalY, avoidDynamic, maxNodes, true, out rawLen)) {
            return false;
        }
        if (rawLen <= 1) return false;

        // Smooth waypoints using line-of-sight string-pulling (removes staircase zigzags)
        int smoothLen = SmoothPathLineOfSight(fe, terrObj, objObj, mapW, mapH, u, avoidDynamic, rawLen);

        // Rasterize smoothed segments back into strict 1-tile 8-connected steps for J2ME m_c____Z()
        int rasterLen = RasterizeSmoothedPath(fe, terrObj, objObj, mapW, mapH, u, avoidDynamic, smoothLen);
        if (rasterLen <= 1) {
            // Fallback to raw A* steps if rasterization hit any unexpected edge case
            rasterLen = rawLen;
            for (int i = 0; i < rawLen; i++) {
                _rasterX[i] = _rawX[i];
                _rasterY[i] = _rawY[i];
            }
        }

        // Verify strict 8-neighbor continuity from (startX, startY) through every step
        if (_rasterX[0] != startX || _rasterY[0] != startY) return false;
        int stepCount = rasterLen - 1;
        if (stepCount <= 0) return false;

        for (int i = 1; i < rasterLen; i++) {
            int stepDx = _rasterX[i] - _rasterX[i - 1];
            int stepDy = _rasterY[i] - _rasterY[i - 1];
            if (stepDx < -1 || stepDx > 1 || stepDy < -1 || stepDy > 1 || (stepDx == 0 && stepDy == 0)) {
                return false;
            }
        }

        // Snapshot full smoothed path for UI ground trail rendering (TryGetActivePath)
        StoreVisualPath(u, _rasterX, _rasterY, rasterLen);

        // Cache full path if longer than a single native chunk
        if (stepCount > NativePathCap) {
            if (_cachedPathX[u] == null || _cachedPathX[u].Length < stepCount) {
                _cachedPathX[u] = new byte[MaxFullPath];
                _cachedPathY[u] = new byte[MaxFullPath];
            }
            int capped = stepCount > MaxFullPath ? MaxFullPath : stepCount;
            for (int i = 0; i < capped; i++) {
                _cachedPathX[u][i] = (byte)_rasterX[i + 1];
                _cachedPathY[u][i] = (byte)_rasterY[i + 1];
            }
            _cachedPathLen[u] = capped;
            _cachedPathCursor[u] = NativePathCap;
            _cachedGoalX[u] = goalX;
            _cachedGoalY[u] = goalY;
        } else {
            _cachedPathLen[u] = 0;
            _cachedPathCursor[u] = 0;
            _cachedGoalX[u] = -1;
            _cachedGoalY[u] = -1;
        }

        // Write first chunk (1..NativePathCap steps) into b.f_a__Arr_Arr_Arr_B[0/1][u]
        int writeLen = stepCount > NativePathCap ? NativePathCap : stepCount;
        return WriteChunkToNativeBuffer(bInst, fe, u, _rasterX, _rasterY, 1, writeLen);
    }

    private static bool TryFeedNextCachedChunk(
        b bInst, sbyte[] fe, object[] terrObj, object[] objObj,
        int mapW, int mapH, int u, int ux, int uy) {

        int total = _cachedPathLen[u];
        byte[] cx = _cachedPathX[u];
        byte[] cy = _cachedPathY[u];
        if (total <= 0 || cx == null || cy == null) return false;

        // Locate unit's current tile (ux, uy) near the expected cursor
        int matchIdx = -1;
        int searchStart = _cachedPathCursor[u] - 12;
        if (searchStart < 0) searchStart = 0;
        int searchEnd = _cachedPathCursor[u] + 6;
        if (searchEnd >= total) searchEnd = total - 1;

        for (int i = searchEnd; i >= searchStart; i--) {
            if (cx[i] == ux && cy[i] == uy) {
                matchIdx = i;
                break;
            }
        }
        if (matchIdx < 0 || matchIdx >= total - 1) {
            _cachedPathLen[u] = 0;
            return false;
        }

        int nextStart = matchIdx + 1;
        int remaining = total - nextStart;
        int writeLen = remaining > NativePathCap ? NativePathCap : remaining;

        // Verify first step is still 8-neighbor adjacent and not hard-blocked
        int firstX = cx[nextStart];
        int firstY = cy[nextStart];
        int fdx = firstX - ux;
        int fdy = firstY - uy;
        if (fdx < -1 || fdx > 1 || fdy < -1 || fdy > 1 || (fdx == 0 && fdy == 0)) {
            _cachedPathLen[u] = 0;
            return false;
        }
        int stepCost;
        if (!CanStepTile(fe, terrObj, objObj, mapW, mapH, u, ux, uy, firstX, firstY, false, out stepCost)) {
            _cachedPathLen[u] = 0;
            return false;
        }

        object[] plane0 = bInst.f_a__Arr_Arr_Arr_B[0] as object[];
        object[] plane1 = bInst.f_a__Arr_Arr_Arr_B[1] as object[];
        if (plane0 == null || plane1 == null || u >= plane0.Length || u >= plane1.Length) return false;
        sbyte[] pathX = plane0[u] as sbyte[];
        sbyte[] pathY = plane1[u] as sbyte[];
        if (pathX == null || pathY == null || pathX.Length < writeLen || pathY.Length < writeLen) return false;

        for (int i = 0; i < writeLen; i++) {
            pathX[i] = (sbyte)cx[nextStart + i];
            pathY[i] = (sbyte)cy[nextStart + i];
        }
        fe[707 + u] = 0;
        fe[808 + u] = (sbyte)writeLen;
        fe[4848 + u] = 0;

        _cachedPathCursor[u] = nextStart + writeLen;
        if (_cachedPathCursor[u] >= total) {
            _cachedPathLen[u] = 0;
        }
        return true;
    }

    private static bool WriteChunkToNativeBuffer(
        b bInst, sbyte[] fe, int u, int[] srcX, int[] srcY, int startOffset, int writeLen) {
        if (writeLen <= 0 || writeLen > NativePathCap) return false;
        object[] plane0 = bInst.f_a__Arr_Arr_Arr_B[0] as object[];
        object[] plane1 = bInst.f_a__Arr_Arr_Arr_B[1] as object[];
        if (plane0 == null || plane1 == null || u >= plane0.Length || u >= plane1.Length) return false;
        sbyte[] pathX = plane0[u] as sbyte[];
        sbyte[] pathY = plane1[u] as sbyte[];
        if (pathX == null || pathY == null || pathX.Length < writeLen || pathY.Length < writeLen) return false;

        for (int i = 0; i < writeLen; i++) {
            pathX[i] = (sbyte)srcX[startOffset + i];
            pathY[i] = (sbyte)srcY[startOffset + i];
        }
        fe[707 + u] = 0;
        fe[808 + u] = (sbyte)writeLen;
        fe[4848 + u] = 0;
        return true;
    }

    private static void StoreVisualPath(int u, int[] srcX, int[] srcY, int len) {
        if (u < 1 || u >= MaxUnits || len <= 1) return;
        int capped = len > MaxFullPath ? MaxFullPath : len;
        lock (_visLock) {
            if (_visPathX[u] == null || _visPathX[u].Length < capped) {
                _visPathX[u] = new byte[MaxFullPath];
                _visPathY[u] = new byte[MaxFullPath];
            }
            for (int i = 0; i < capped; i++) {
                _visPathX[u][i] = (byte)srcX[i];
                _visPathY[u][i] = (byte)srcY[i];
            }
            _visPathLen[u] = capped;
            _visPathCursor[u] = 0;
        }
    }

    private static void AdvanceVisualPathCursor(int u, int ux, int uy) {
        lock (_visLock) {
            int len = _visPathLen[u];
            if (len <= 1) return;
            byte[] vx = _visPathX[u];
            byte[] vy = _visPathY[u];
            if (vx == null || vy == null) {
                _visPathLen[u] = 0;
                return;
            }
            int cur = _visPathCursor[u];
            if (cur >= 0 && cur < len && vx[cur] == ux && vy[cur] == uy) return;

            int end = cur + 10;
            if (end >= len) end = len - 1;
            for (int i = cur + 1; i <= end; i++) {
                if (vx[i] == ux && vy[i] == uy) {
                    _visPathCursor[u] = i;
                    if (i >= len - 1) _visPathLen[u] = 0;
                    return;
                }
            }
        }
    }

    private static void ClearVisualPath(int u) {
        if (u < 1 || u >= MaxUnits) return;
        lock (_visLock) {
            _visPathLen[u] = 0;
            _visPathCursor[u] = 0;
        }
    }

    /// <summary>
    /// Bounded A* search with binary min-heap, octile heuristic, and cross-product tie-breaking.
    /// Handles both walkable destinations (including unexplored fog-of-war tiles) and occupied
    /// destinations (buildings, trees, resources, enemies) by accepting arrival adjacent to the
    /// target tile or building footprint.
    /// </summary>
    private static bool RunBoundedAStar(
        sbyte[] fe, object[] terrObj, object[] objObj,
        int mapW, int mapH, int u, int startX, int startY, int goalX, int goalY,
        bool avoidDynamic, int maxNodes, bool allowPartialFallback, out int outRawLen) {

        outRawLen = 0;

        // Check whether the goal tile itself is walkable, or if it's a building/resource/enemy
        bool goalWalkable = !IsTileHardBlocked(fe, terrObj, objObj, mapW, mapH, u, goalX, goalY);
        sbyte goalBuildingObj = 0;
        if (!goalWalkable) {
            sbyte gov = GetObjTile(objObj, mapW, mapH, goalX, goalY);
            if (gov <= -1 && gov >= -60) {
                goalBuildingObj = gov; // Multi-tile building footprint
            }
        }

        // Advance O(1) stamp (reset arrays only on rare int wrap-around)
        _searchStamp++;
        if (_searchStamp >= int.MaxValue - 4) {
            Array.Clear(_closedStamp, 0, _closedStamp.Length);
            Array.Clear(_openStamp, 0, _openStamp.Length);
            _searchStamp = 1;
        }
        int stamp = _searchStamp;

        int startIdx = startY * mapW + startX;
        int goalIdx = goalY * mapW + goalX;

        _gScore[startIdx] = 0;
        _parent[startIdx] = -1;
        _openStamp[startIdx] = stamp;

        int heapSize = 0;
        HeapPush(ref heapSize, startIdx, OctileH(startX, startY, goalX, goalY));

        int expanded = 0;
        int foundIdx = -1;
        int bestFallbackIdx = -1;
        int bestFallbackH = int.MaxValue;

        int dStartGoalX = goalX - startX;
        int dStartGoalY = goalY - startY;

        while (heapSize > 0 && expanded < maxNodes) {
            int curIdx = HeapPop(ref heapSize);
            if (_closedStamp[curIdx] == stamp) continue;
            _closedStamp[curIdx] = stamp;
            expanded++;

            int cx = curIdx % mapW;
            int cy = curIdx / mapW;

            // Goal check:
            // 1. Exact tile match (for open ground or unexplored fog-of-war)
            // 2. Adjacent to unwalkable target (tree, resource, enemy, shoreline)
            // 3. Adjacent to target building footprint (any tile touching goalBuildingObj)
            if (curIdx == goalIdx) {
                foundIdx = curIdx;
                break;
            }
            if (!goalWalkable) {
                int chebGoal = Math.Max(Math.Abs(cx - goalX), Math.Abs(cy - goalY));
                if (chebGoal <= 1) {
                    foundIdx = curIdx;
                    break;
                }
                if (goalBuildingObj != 0 && IsAdjacentToObjValue(objObj, mapW, mapH, cx, cy, goalBuildingObj)) {
                    foundIdx = curIdx;
                    break;
                }
            }

            // Track closest explored tile in case exact goal is surrounded (e.g. deep forest/lake click)
            int curH = OctileH(cx, cy, goalX, goalY);
            if (curIdx != startIdx && curH < bestFallbackH) {
                bestFallbackH = curH;
                bestFallbackIdx = curIdx;
            }

            int curG = _gScore[curIdx];

            for (int d = 0; d < 8; d++) {
                int nx = cx + DirX[d];
                int ny = cy + DirY[d];
                if (nx < 0 || ny < 0 || nx >= mapW || ny >= mapH) continue;

                int nIdx = ny * mapW + nx;
                if (_closedStamp[nIdx] == stamp) continue;

                int penalty;
                if (!CanStepTile(fe, terrObj, objObj, mapW, mapH, u, cx, cy, nx, ny, avoidDynamic, out penalty)) {
                    continue;
                }

                // Dynamic unit proximity penalty: strong near start, light further away
                if (penalty > 0) {
                    int distFromStart = Math.Max(Math.Abs(nx - startX), Math.Abs(ny - startY));
                    if (distFromStart <= 3) {
                        if (avoidDynamic && penalty >= 30) continue; // Hard-avoid nearby blocker when stuck
                    } else {
                        penalty = 6; // Far-away moving unit will likely be gone by the time we arrive
                    }
                }

                int tentativeG = curG + DirCost[d] + penalty;
                if (_openStamp[nIdx] != stamp || tentativeG < _gScore[nIdx]) {
                    _gScore[nIdx] = tentativeG;
                    _parent[nIdx] = curIdx;
                    _openStamp[nIdx] = stamp;

                    int h = OctileH(nx, ny, goalX, goalY);
                    // Subtle cross-product tie-breaker favors straighter natural paths
                    int cross = Math.Abs((nx - goalX) * dStartGoalY - (ny - goalY) * dStartGoalX);
                    int tie = cross > 20 ? 2 : (cross > 6 ? 1 : 0);
                    int fScore = (tentativeG + h) * 4 + tie;
                    HeapPush(ref heapSize, nIdx, fScore);
                }
            }
        }

        // Allow partial progress when moving across huge maps or when an unexplored/lake click is surrounded
        if (foundIdx < 0) {
            if (allowPartialFallback && bestFallbackIdx >= 0) {
                int startH = OctileH(startX, startY, goalX, goalY);
                if ((expanded >= maxNodes && bestFallbackH <= startH - 40) ||
                    (!goalWalkable && bestFallbackH <= startH - 20)) {
                    foundIdx = bestFallbackIdx;
                }
            }
            if (foundIdx < 0) return false;
        }

        // Reconstruct path from foundIdx back to startIdx
        int count = 0;
        int trace = foundIdx;
        while (trace >= 0 && count < MaxFullPath) {
            _rawX[count] = trace % mapW;
            _rawY[count] = trace / mapW;
            count++;
            if (trace == startIdx) break;
            trace = _parent[trace];
        }
        if (count <= 1 || trace != startIdx) return false;

        // Reverse in-place so index 0 is (startX, startY) and index count-1 is goal
        int lo = 0, hi = count - 1;
        while (lo < hi) {
            int tx = _rawX[lo]; _rawX[lo] = _rawX[hi]; _rawX[hi] = tx;
            int ty = _rawY[lo]; _rawY[lo] = _rawY[hi]; _rawY[hi] = ty;
            lo++;
            hi--;
        }

        outRawLen = count;
        return true;
    }

    // -------------------------------------------------------------------------
    // Line-of-Sight Waypoint Smoothing & 8-Connected Rasterization
    // -------------------------------------------------------------------------

    private static int SmoothPathLineOfSight(
        sbyte[] fe, object[] terrObj, object[] objObj,
        int mapW, int mapH, int u, bool avoidDynamic, int rawLen) {

        if (rawLen <= 2) {
            for (int i = 0; i < rawLen; i++) {
                _smoothX[i] = _rawX[i];
                _smoothY[i] = _rawY[i];
            }
            return rawLen;
        }

        int sCount = 0;
        int anchor = 0;
        _smoothX[sCount] = _rawX[0];
        _smoothY[sCount] = _rawY[0];
        sCount++;

        while (anchor < rawLen - 1) {
            int bestNext = anchor + 1;
            int maxLook = anchor + 28;
            if (maxLook >= rawLen) maxLook = rawLen - 1;

            // Search furthest visible waypoint from anchor
            for (int probe = maxLook; probe > anchor + 1; probe--) {
                if (HasClearOctileLine(fe, terrObj, objObj, mapW, mapH, u, avoidDynamic,
                    _rawX[anchor], _rawY[anchor], _rawX[probe], _rawY[probe])) {
                    bestNext = probe;
                    break;
                }
            }

            _smoothX[sCount] = _rawX[bestNext];
            _smoothY[sCount] = _rawY[bestNext];
            sCount++;
            anchor = bestNext;
        }

        return sCount;
    }

    private static bool HasClearOctileLine(
        sbyte[] fe, object[] terrObj, object[] objObj,
        int mapW, int mapH, int u, bool avoidDynamic, int x0, int y0, int x1, int y1) {

        int cx = x0;
        int cy = y0;
        int dx = Math.Abs(x1 - x0);
        int dy = Math.Abs(y1 - y0);
        int sx = x0 < x1 ? 1 : (x0 > x1 ? -1 : 0);
        int sy = y0 < y1 ? 1 : (y0 > y1 ? -1 : 0);

        // Bresenham-style 8-connected walk verifying every tile & diagonal corner clearance
        int err = dx - dy;
        int guard = dx + dy + 4;
        while ((cx != x1 || cy != y1) && guard-- > 0) {
            int nx = cx;
            int ny = cy;
            int e2 = err * 2;
            if (e2 > -dy && cx != x1) {
                err -= dy;
                nx += sx;
            }
            if (e2 < dx && cy != y1) {
                err += dx;
                ny += sy;
            }
            if (nx == cx && ny == cy) break;

            int penalty;
            if (!CanStepTile(fe, terrObj, objObj, mapW, mapH, u, cx, cy, nx, ny, avoidDynamic, out penalty)) {
                return false;
            }
            if (avoidDynamic && penalty >= 30) return false;
            cx = nx;
            cy = ny;
        }
        return cx == x1 && cy == y1;
    }

    private static int RasterizeSmoothedPath(
        sbyte[] fe, object[] terrObj, object[] objObj,
        int mapW, int mapH, int u, bool avoidDynamic, int smoothLen) {

        int outCount = 0;
        _rasterX[outCount] = _smoothX[0];
        _rasterY[outCount] = _smoothY[0];
        outCount++;

        for (int seg = 0; seg < smoothLen - 1; seg++) {
            int cx = _smoothX[seg];
            int cy = _smoothY[seg];
            int x1 = _smoothX[seg + 1];
            int y1 = _smoothY[seg + 1];

            int dx = Math.Abs(x1 - cx);
            int dy = Math.Abs(y1 - cy);
            int sx = cx < x1 ? 1 : (cx > x1 ? -1 : 0);
            int sy = cy < y1 ? 1 : (cy > y1 ? -1 : 0);
            int err = dx - dy;
            int guard = dx + dy + 4;

            while ((cx != x1 || cy != y1) && guard-- > 0 && outCount < MaxFullPath) {
                int nx = cx;
                int ny = cy;
                int e2 = err * 2;
                if (e2 > -dy && cx != x1) {
                    err -= dy;
                    nx += sx;
                }
                if (e2 < dx && cy != y1) {
                    err += dx;
                    ny += sy;
                }
                if (nx == cx && ny == cy) return 0;

                int penalty;
                if (!CanStepTile(fe, terrObj, objObj, mapW, mapH, u, cx, cy, nx, ny, avoidDynamic, out penalty)) {
                    return 0;
                }

                _rasterX[outCount] = nx;
                _rasterY[outCount] = ny;
                outCount++;
                cx = nx;
                cy = ny;
            }
        }

        return outCount;
    }

    // -------------------------------------------------------------------------
    // Walkability, Terrain, Buildings & Dynamic Unit Avoidance
    // -------------------------------------------------------------------------

    private static bool CanStepTile(
        sbyte[] fe, object[] terrObj, object[] objObj,
        int mapW, int mapH, int u, int fromX, int fromY, int toX, int toY,
        bool avoidDynamic, out int penalty) {

        penalty = 0;
        if (toX < 0 || toY < 0 || toX >= mapW || toY >= mapH) return false;

        // 1. Check destination tile terrain & static obstacles
        if (IsTileHardBlocked(fe, terrObj, objObj, mapW, mapH, u, toX, toY)) {
            return false;
        }

        // 2. Prevent diagonal corner-cutting around hard obstacles (cliffs/water/buildings/trees)
        int dx = toX - fromX;
        int dy = toY - fromY;
        if (dx != 0 && dy != 0) {
            if (IsTileHardBlocked(fe, terrObj, objObj, mapW, mapH, u, fromX + dx, fromY) ||
                IsTileHardBlocked(fe, terrObj, objObj, mapW, mapH, u, fromX, fromY + dy)) {
                return false;
            }
        }

        // 3. Soft-cost dynamic occupants (other units / reserved stepping tiles)
        sbyte ov = GetObjTile(objObj, mapW, mapH, toX, toY);
        if (ov == 0 || (u > 0 && ov == (sbyte)u)) {
            return true;
        }
        if (ov == -128) {
            // Reserved tile currently being stepped onto by another unit
            penalty = avoidDynamic ? 35 : 14;
            return true;
        }
        if (ov >= 1 && ov <= 122) {
            // Unit or animal
            if (fe != null && ov <= 100 && fe.Length > 2929 + ov) {
                int otherAnim = fe[2929 + ov] & 0xFF;
                bool otherMoving = (otherAnim <= 7);
                penalty = otherMoving ? 14 : 35;
            } else {
                penalty = 35;
            }
            return true;
        }

        // Adult passing enemy trap/fence tile (-122..-111)
        if (ov >= -122 && ov <= -111) {
            penalty = 24;
            return true;
        }

        return true;
    }

    private static bool IsTileHardBlocked(
        sbyte[] fe, object[] terrObj, object[] objObj,
        int mapW, int mapH, int u, int x, int y) {

        if (x < 0 || y < 0 || x >= mapW || y >= mapH) return true;

        // Terrain grid: > 80 is rocky cliff or water (>= 175)
        if (terrObj != null && y < terrObj.Length) {
            sbyte[] tRow = terrObj[y] as sbyte[];
            if (tRow != null && x < tRow.Length) {
                int tVal = tRow[x] & 0xFF;
                if (tVal > 80) return true;
            }
        }

        // Object grid: negative values (except -128 reserved step tile) are buildings, trees, rocks, resources
        sbyte ov = GetObjTile(objObj, mapW, mapH, x, y);
        if (ov < 0 && ov != -128) {
            // Special J2ME exception: -127 walkable when sub == 13
            if (ov == -127 && fe != null && u > 0 && u < MaxUnits && (fe[2828 + u] & 0xFF) == 13) {
                return false;
            }
            // Special J2ME exception: enemy traps/fences (-122..-111) walkable for adults (age >= 12)
            if (ov >= -122 && ov <= -111 && fe != null && u > 0 && u < MaxUnits && fe[1414 + u] >= 12) {
                return false;
            }
            return true;
        }

        return false;
    }

    private static sbyte GetObjTile(object[] objObj, int mapW, int mapH, int x, int y) {
        if (objObj == null || x < 0 || y < 0 || x >= mapW || y >= mapH || y >= objObj.Length) return 0;
        sbyte[] row = objObj[y] as sbyte[];
        if (row == null || x >= row.Length) return 0;
        return row[x];
    }

    private static bool IsAdjacentToObjValue(object[] objObj, int mapW, int mapH, int x, int y, sbyte targetOv) {
        for (int dy = -1; dy <= 1; dy++) {
            for (int dx = -1; dx <= 1; dx++) {
                if (dx == 0 && dy == 0) continue;
                int nx = x + dx;
                int ny = y + dy;
                if (nx < 0 || ny < 0 || nx >= mapW || ny >= mapH) continue;
                if (GetObjTile(objObj, mapW, mapH, nx, ny) == targetOv) return true;
            }
        }
        return false;
    }

    private static bool IsInBuildingDoorwayOrSanctuaryZone(
        f fInst, sbyte[] fe, object[] objObj, int mapW, int mapH, int u, int ux, int uy, int dx, int dy, int sub) {

        int task = fe[6464 + u] & 0xFF;

        // 1. Check assigned/current building slot (fe[4444 + u]) ONLY if destination (dx, dy) is near that building
        //    (so a unit leaving building A to walk to a distant building B still gets full A* pathing!)
        int targetBld = fe[4444 + u] & 0xFF;
        if (targetBld >= 1 && targetBld <= 30 && fe[8505 + targetBld] > 0) {
            int bx = fe[8383 + targetBld] & 0xFF;
            int by = fe[8444 + targetBld] & 0xFF;
            bool destNearThisBld = (Math.Abs(dx - bx) <= 4 && Math.Abs(dy - by) <= 4);
            if (destNearThisBld) {
                sbyte bldObjVal = (sbyte)(-targetBld);
                if (IsAdjacentToObjValue(objObj, mapW, mapH, ux, uy, bldObjVal)) {
                    return true;
                }
                int bt = fe[8749 + targetBld] & 0xFF;
                if (bt == 8 && Math.Abs(ux - bx) <= 4 && Math.Abs(uy - by) <= 4) {
                    return true; // Sanctuary (bt==8) queuing / doorway / Shaman zone
                }
                if (sub == 83 && Math.Abs(ux - bx) <= 3 && Math.Abs(uy - by) <= 3) {
                    return true;
                }
            }
        }

        // 2. Check ordered target building (fe[4747 + u] in -30..-1) before unit enters
        sbyte orderedObj = fe[4747 + u];
        if (orderedObj <= -1 && orderedObj >= -30) {
            int ordBld = -orderedObj;
            if (fe[8505 + ordBld] > 0) {
                int bx = fe[8383 + ordBld] & 0xFF;
                int by = fe[8444 + ordBld] & 0xFF;
                bool destNearOrdBld = (Math.Abs(dx - bx) <= 4 && Math.Abs(dy - by) <= 4);
                if (destNearOrdBld) {
                    if (IsAdjacentToObjValue(objObj, mapW, mapH, ux, uy, orderedObj)) {
                        return true;
                    }
                    int bt = fe[8749 + ordBld] & 0xFF;
                    if (bt == 8 && Math.Abs(ux - bx) <= 4 && Math.Abs(uy - by) <= 4) {
                        return true; // Patient queuing/entering Sanctuary
                    }
                }
            }
        }

        // 3. Protect active Shaman (sub/task 55 or 57) or heal patients (sub==51 / IsUnitHealing) near their Sanctuary (bt == 8)
        if (sub == 55 || task == 55 || sub == 57 || task == 57 || sub == 51 || ArmyVisuals.IsUnitHealing(fInst, u)) {
            if (fe.Length > 8810 + 30) {
                for (int bld = 1; bld <= 30; bld++) {
                    if (fe[8505 + bld] <= 0 || (fe[8749 + bld] & 0xFF) != 8) continue;
                    int bx = fe[8383 + bld] & 0xFF;
                    int by = fe[8444 + bld] & 0xFF;
                    if (Math.Abs(ux - bx) <= 4 && Math.Abs(uy - by) <= 4 &&
                        Math.Abs(dx - bx) <= 4 && Math.Abs(dy - by) <= 4) {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool IsNextNativeStepHardBlocked(
        b bInst, sbyte[] fe, object[] terrObj, object[] objObj,
        int mapW, int mapH, int u, int stepIdx) {

        object[] plane0 = bInst.f_a__Arr_Arr_Arr_B[0] as object[];
        object[] plane1 = bInst.f_a__Arr_Arr_Arr_B[1] as object[];
        if (plane0 == null || plane1 == null || u >= plane0.Length || u >= plane1.Length) return false;
        sbyte[] pathX = plane0[u] as sbyte[];
        sbyte[] pathY = plane1[u] as sbyte[];
        if (pathX == null || pathY == null || stepIdx < 0 || stepIdx >= pathX.Length || stepIdx >= pathY.Length) return false;

        int nx = pathX[stepIdx] & 0xFF;
        int ny = pathY[stepIdx] & 0xFF;
        return IsTileHardBlocked(fe, terrObj, objObj, mapW, mapH, u, nx, ny);
    }

    private static void ClearUnitState(int u) {
        _lastPathedDestX[u] = -1;
        _lastPathedDestY[u] = -1;
        _pendingDestX[u] = -1;
        _pendingDestY[u] = -1;
        _pendingTick[u] = 0;
        _lastTileX[u] = -1;
        _lastTileY[u] = -1;
        _stallTicks[u] = 0;
        _cooldownUntilTick[u] = 0;
        _cachedPathLen[u] = 0;
        _cachedPathCursor[u] = 0;
        _cachedGoalX[u] = -1;
        _cachedGoalY[u] = -1;
        ClearVisualPath(u);
    }

    // -------------------------------------------------------------------------
    // Binary Min-Heap & Octile Heuristic
    // -------------------------------------------------------------------------

    private static int OctileH(int x0, int y0, int x1, int y1) {
        int dx = x0 > x1 ? (x0 - x1) : (x1 - x0);
        int dy = y0 > y1 ? (y0 - y1) : (y1 - y0);
        return dx > dy ? (10 * dx + 4 * dy) : (10 * dy + 4 * dx);
    }

    private static void HeapPush(ref int size, int node, int fVal) {
        if (size >= _heapNode.Length - 2) return;
        int i = ++size;
        while (i > 1) {
            int p = i >> 1;
            if (_heapF[p] <= fVal) break;
            _heapNode[i] = _heapNode[p];
            _heapF[i] = _heapF[p];
            i = p;
        }
        _heapNode[i] = node;
        _heapF[i] = fVal;
    }

    private static int HeapPop(ref int size) {
        int root = _heapNode[1];
        int lastNode = _heapNode[size];
        int lastF = _heapF[size];
        size--;
        int i = 1;
        while (true) {
            int left = i << 1;
            if (left > size) break;
            int right = left + 1;
            int smallest = (right <= size && _heapF[right] < _heapF[left]) ? right : left;
            if (_heapF[smallest] >= lastF) break;
            _heapNode[i] = _heapNode[smallest];
            _heapF[i] = _heapF[smallest];
            i = smallest;
        }
        if (size > 0) {
            _heapNode[i] = lastNode;
            _heapF[i] = lastF;
        }
        return root;
    }
}
