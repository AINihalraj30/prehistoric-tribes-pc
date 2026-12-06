using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

public enum HudMenuMode {
    Closed = 0,
    TribeActions = 1,
    BuildCatalog = 2,
    VillagerRoster = 3,
    BuildingContext = 4,
    IdleVillagers = 5,
    SaveSlots = 6,
    ArmyRoster = 7,
    ChooseChief = 8
}

public class PrehistoricHudMenu : IDisposable {
    private struct MenuRowHit {
        public string Key;
        public Rectangle Rect;
        public Rectangle MinusRect;
        public Rectangle PlusRect;
        public Rectangle DeleteRect;
        public int ActionCode;
        public int StripIndex;
        public int ExtraId;
        public HoverTooltipInfo Tooltip;
    }

    private struct BuildingEntry {
        public int BuildingType;
        public int PlacementId;
        public string Name;
        public string Description;
        public int CostWood;
        public int CostStone;
        public int CostBones;
        public bool CanAfford;
    }

    private struct VillagerEntry {
        public int UnitId;
        public string Name;
        public int Age;
        public int Hp;
        public int MaxHp;
        public bool IsChief;
        public bool IsChild;
        public bool IsArmy;
        public bool IsEliteArmy;
        public bool IsTraining;
        public int BestCombatSkill;
        public string RoleSubtitle;
        public int WeaponCode;
        public string WeaponLabel;
    }

    private struct ContextItem {
        public int StripIndex;
        public int Code;
        public string Title;
        public string Subtitle;
        public int Count;
        public bool AdjustableQty;
        public bool Selected;
        public HoverTooltipInfo Tooltip;
    }

    private readonly GameTooltipSystem _tooltips;
    private int _lastSyncedBuildingSlot = -1;

    // Colorized custom button PNGs loaded from ui_assets/
    private Bitmap _tribeActionsBtnBmp;
    private Bitmap _quickSaveBtnBmp;
    private Bitmap _menuF10BtnBmp;
    private Bitmap _gameMenuBtnBmp;
    private Bitmap _idleCavemanBmp;
    private Bitmap _zoomPlusBtnBmp;
    private Bitmap _zoomMinusBtnBmp;
    private Bitmap _zoomThumbBmp;

    // 10-Slot Save/Load callbacks & cached metadata (zero disk I/O per frame!)
    public Action<int, bool> OnSaveSlotRequested;
    public Action<int> OnLoadSlotRequested;
    public Action<int> OnDeleteSlotRequested;
    public Action<f, int> OnCenterCameraOnUnit;
    public Action<float> OnZoomDeltaRequested;
    public Action<float> OnZoomAbsoluteRequested;
    public Action OnZoomResetRequested;
    public Action<int> OnStartRallyPlacementRequested;
    private const int RallySetActionCode = 201;
    private const int RallyClearActionCode = 202;
    private List<SaveSlotInfo> _cachedSlots;
    private long _quickSaveFlashUntilMs = 0;

    // Game-thread HD sprite thumbnail caches (authentic game art, zero text-banner scraping!)
    private readonly object _cacheLock = new object();
    private readonly Dictionary<int, Bitmap> _actionIconCache = new Dictionary<int, Bitmap>();
    private readonly Dictionary<int, Bitmap> _buildingThumbCache = new Dictionary<int, Bitmap>();
    private readonly Dictionary<int, Bitmap> _resourceIconCache = new Dictionary<int, Bitmap>();
    private readonly Dictionary<int, Bitmap> _weaponIconCache = new Dictionary<int, Bitmap>();
    private readonly Dictionary<int, Bitmap> _cursorBadgeCache = new Dictionary<int, Bitmap>();
    private readonly Dictionary<int, Bitmap> _unitPortraitCache = new Dictionary<int, Bitmap>();
    private readonly Dictionary<int, int> _unitPortraitSig = new Dictionary<int, int>();
    private readonly HashSet<int> _pendingUnitPortraits = new HashSet<int>();
    private int _unitPortraitEpoch = 1;
    private readonly Dictionary<int, Bitmap> _facePortraitCache = new Dictionary<int, Bitmap>();
    private readonly HashSet<int> _pendingFacePortraits = new HashSet<int>();
    private JImage _scratchSurface;
    private bool _coreSpritesCached = false;

    // Live UI state (UI thread)
    private HudMenuMode _mode = HudMenuMode.Closed;
    private int _scrollOffset = 0;
    private int _maxScroll = 0;
    private string _hoveredKey = null;
    private HoverTooltipInfo _hoveredTooltip;
    private int _dismissedBuildingSlot = -1;
    private long _dismissPendingUntilMs = 0;
    // Thread-safe snapshots of Call-to-Arms (f_N__Z) and Form-Up (f_L__Z), updated on the game thread
    // AFTER RenderWidescreenMapPass's finally block restores them (fixes BACK TO WORK / CALL TO ARMS flicker).
    private volatile bool _liveCallToArms = false;
    private volatile bool _liveFormUp = false;
    private volatile bool _hasGameThreadTribeState = false;

    // Layout rects (computed during Paint for exact hit-testing)
    private Rectangle _tribeBtnRect = Rectangle.Empty;
    private Rectangle _idleBtnRect = Rectangle.Empty;
    private Rectangle _quickSaveBtnRect = Rectangle.Empty;
    private Rectangle _saveSlotsBtnRect = Rectangle.Empty;
    private Rectangle _gameMenuBtnRect = Rectangle.Empty;
    private Rectangle _zoomBarRect = Rectangle.Empty;
    private Rectangle _zoomPlusRect = Rectangle.Empty;
    private Rectangle _zoomMinusRect = Rectangle.Empty;
    private Rectangle _zoomTrackRect = Rectangle.Empty;
    private Rectangle _zoomThumbRect = Rectangle.Empty;
    private float _zoomValue = 1.0f;
    private float _zoomMin = 0.65f;
    private float _zoomMax = 1.30f;
    private bool _isDraggingZoomBar = false;
    private bool _zoomScrollFocused = false;
    private Rectangle _minimapScreenRect = Rectangle.Empty;
    private int _lastIdleCount = 0;
    private Rectangle _panelRect = Rectangle.Empty;
    private Rectangle _backBtnRect = Rectangle.Empty;
    private Rectangle _closeBtnRect = Rectangle.Empty;
    private Rectangle _scrollAreaRect = Rectangle.Empty;
    private Rectangle _confirmYesRect = Rectangle.Empty;
    private Rectangle _confirmNoRect = Rectangle.Empty;
    private readonly List<MenuRowHit> _rowHits = new List<MenuRowHit>();

    // Cached GDI+ fonts & formats
    private readonly Font _headerFont = new Font("Segoe UI", 10.5f, FontStyle.Bold);
    private readonly Font _backFont = new Font("Segoe UI", 8.5f, FontStyle.Bold);
    private readonly Font _rowTitleFont = new Font("Segoe UI", 9.5f, FontStyle.Bold);
    private readonly Font _rowSubFont = new Font("Segoe UI", 8.0f, FontStyle.Regular);
    private readonly Font _badgeFont = new Font("Segoe UI", 8.0f, FontStyle.Bold);
    private readonly Font _costFont = new Font("Segoe UI", 8.25f, FontStyle.Bold);
    private readonly Font _btnPrehistoricFont = new Font("Impact", 12.0f, FontStyle.Regular);
    private readonly Font _btnCompactFont = new Font("Impact", 9.75f, FontStyle.Regular);
    private readonly StringFormat _centerFmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
    private readonly StringFormat _leftCenterFmt = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };

    public HudMenuMode Mode { get { return _mode; } }
    public bool IsMenuOpen { get { return _mode != HudMenuMode.Closed; } }
    public Bitmap MenuF10ButtonBitmap { get { return _menuF10BtnBmp; } }
    public Rectangle TribeActionsButtonRect { get { return _tribeBtnRect; } }
    public Rectangle GameMenuButtonRect { get { return _gameMenuBtnRect; } }
    public Rectangle ZoomBarRect { get { return _zoomBarRect; } }
    public bool IsDraggingZoomBar { get { return _isDraggingZoomBar; } }
    public bool IsZoomScrollFocused { get { return _zoomScrollFocused; } }
    public bool IsZoomWheelActive(Point pt) {
        return _zoomScrollFocused || _isDraggingZoomBar || (!_zoomBarRect.IsEmpty && _zoomBarRect.Contains(pt));
    }
    public void ClearZoomScrollFocus() {
        _zoomScrollFocused = false;
    }
    public Rectangle ActivePanelRect { get { return _panelRect; } }
    public string HoveredKey { get { return _hoveredKey; } }
    public HoverTooltipInfo HoveredTooltip { get { return _hoveredTooltip; } }

    public void SetMinimapRect(Rectangle rect) {
        _minimapScreenRect = rect;
    }

    public void SetZoomState(float currentZoom, float minZoom, float maxZoom) {
        _zoomMin = Math.Max(0.25f, minZoom);
        _zoomMax = Math.Max(_zoomMin + 0.05f, maxZoom);
        _zoomValue = Math.Max(_zoomMin, Math.Min(_zoomMax, currentZoom));
    }

    public PrehistoricHudMenu(GameTooltipSystem tooltips) {
        _tooltips = tooltips;
        LoadCustomButtonArt();
    }

    private void LoadCustomButtonArt() {
        string dir = Path.Combine(JRuntime.BaseDir, "ui_assets");
        _tribeActionsBtnBmp = TryLoadPng(Path.Combine(dir, "tribe_actions_btn.png"));
        _quickSaveBtnBmp = TryLoadPng(Path.Combine(dir, "quick_save_btn.png"));
        _menuF10BtnBmp = TryLoadPng(Path.Combine(dir, "menu_f10_btn.png"));
        _gameMenuBtnBmp = TryLoadPng(Path.Combine(dir, "game_menu_btn.png"));
        _idleCavemanBmp = ExtractCavemanIcon(_tribeActionsBtnBmp);
        _zoomPlusBtnBmp = TryLoadPng(Path.Combine(dir, "zoom_plus_btn.png"));
        _zoomMinusBtnBmp = TryLoadPng(Path.Combine(dir, "zoom_minus_btn.png"));
        _zoomThumbBmp = TryLoadPng(Path.Combine(dir, "zoom_thumb.png"));
    }

    private static Bitmap ExtractCavemanIcon(Bitmap tribeBtn) {
        if (tribeBtn == null || tribeBtn.Width < 80 || tribeBtn.Height < 105) return null;
        try {
            const int sx = 24, sy = 17, sw = 48, sh = 80;
            var bmp = new Bitmap(sw, sh, PixelFormat.Format32bppPArgb);
            var visited = new bool[sw, sh];
            Color[,] px = new Color[sw, sh];
            for (int y = 0; y < sh; y++) {
                for (int x = 0; x < sw; x++) {
                    px[x, y] = tribeBtn.GetPixel(sx + x, sy + y);
                }
            }
            var q = new Queue<Point>();
            Action<int, int> enqueueIfBg = (x, y) => {
                if (x < 0 || x >= sw || y < 0 || y >= sh || visited[x, y]) return;
                Color c = px[x, y];
                // Exterior khaki background on tribe_actions_btn.png is ~ (200, 175, 75)
                if (c.R >= 182 && c.G >= 158 && c.B >= 56 && c.B <= 105 && (c.R - c.B) >= 100) {
                    visited[x, y] = true;
                    q.Enqueue(new Point(x, y));
                }
            };
            for (int x = 0; x < sw; x++) { enqueueIfBg(x, 0); enqueueIfBg(x, sh - 1); }
            for (int y = 0; y < sh; y++) { enqueueIfBg(0, y); enqueueIfBg(sw - 1, y); }
            while (q.Count > 0) {
                Point p = q.Dequeue();
                enqueueIfBg(p.X - 1, p.Y);
                enqueueIfBg(p.X + 1, p.Y);
                enqueueIfBg(p.X, p.Y - 1);
                enqueueIfBg(p.X, p.Y + 1);
            }
            for (int y = 0; y < sh; y++) {
                for (int x = 0; x < sw; x++) {
                    bmp.SetPixel(x, y, visited[x, y] ? Color.Transparent : Color.FromArgb(255, px[x, y].R, px[x, y].G, px[x, y].B));
                }
            }
            return bmp;
        } catch {
            return null;
        }
    }

    public void InvalidateSaveSlots() {
        _cachedSlots = null;
    }

    public void NotifyQuickSaveSuccess() {
        _quickSaveFlashUntilMs = JRuntime.CurrentTimeMillis() + 550;
        _cachedSlots = null;
    }

    public void OpenSaveSlots() {
        _cachedSlots = SaveSlotManager.ListAllSlots();
        _mode = HudMenuMode.SaveSlots;
        _scrollOffset = 0;
    }

    public void ToggleSaveSlots() {
        if (_mode == HudMenuMode.SaveSlots) CloseMenu();
        else OpenSaveSlots();
    }

    private static Bitmap TryLoadPng(string path) {
        try {
            if (!File.Exists(path)) return null;
            byte[] bytes = File.ReadAllBytes(path);
            using (var ms = new MemoryStream(bytes))
            using (var src = new Bitmap(ms)) {
                return HdAssetPack.ConvertToPArgb(src);
            }
        } catch {
            return null;
        }
    }

    public void Dispose() {
        if (_tribeActionsBtnBmp != null) { _tribeActionsBtnBmp.Dispose(); _tribeActionsBtnBmp = null; }
        if (_quickSaveBtnBmp != null) { _quickSaveBtnBmp.Dispose(); _quickSaveBtnBmp = null; }
        if (_menuF10BtnBmp != null) { _menuF10BtnBmp.Dispose(); _menuF10BtnBmp = null; }
        if (_gameMenuBtnBmp != null) { _gameMenuBtnBmp.Dispose(); _gameMenuBtnBmp = null; }
        if (_idleCavemanBmp != null) { _idleCavemanBmp.Dispose(); _idleCavemanBmp = null; }
        if (_zoomPlusBtnBmp != null) { _zoomPlusBtnBmp.Dispose(); _zoomPlusBtnBmp = null; }
        if (_zoomMinusBtnBmp != null) { _zoomMinusBtnBmp.Dispose(); _zoomMinusBtnBmp = null; }
        if (_zoomThumbBmp != null) { _zoomThumbBmp.Dispose(); _zoomThumbBmp = null; }
        lock (_cacheLock) {
            DisposeDict(_actionIconCache);
            DisposeDict(_buildingThumbCache);
            DisposeDict(_resourceIconCache);
            DisposeDict(_weaponIconCache);
            DisposeDict(_cursorBadgeCache);
            DisposeDict(_unitPortraitCache);
            _unitPortraitSig.Clear();
            DisposeDict(_facePortraitCache);
        }
        _headerFont.Dispose();
        _backFont.Dispose();
        _rowTitleFont.Dispose();
        _rowSubFont.Dispose();
        _badgeFont.Dispose();
        _costFont.Dispose();
        _btnPrehistoricFont.Dispose();
        _btnCompactFont.Dispose();
        _centerFmt.Dispose();
        _leftCenterFmt.Dispose();
    }

    private static void DisposeDict(Dictionary<int, Bitmap> dict) {
        foreach (var kv in dict) {
            if (kv.Value != null) kv.Value.Dispose();
        }
        dict.Clear();
    }

    public void CloseMenu() {
        _mode = HudMenuMode.Closed;
        _scrollOffset = 0;
        _maxScroll = 0;
        _panelRect = Rectangle.Empty;
        _backBtnRect = Rectangle.Empty;
        _closeBtnRect = Rectangle.Empty;
        _rowHits.Clear();
    }

    public void ToggleTribeActions() {
        if (_mode == HudMenuMode.TribeActions || _mode == HudMenuMode.BuildCatalog || _mode == HudMenuMode.VillagerRoster || _mode == HudMenuMode.ArmyRoster) {
            CloseMenu();
        } else {
            _mode = HudMenuMode.TribeActions;
            _scrollOffset = 0;
        }
    }

    public void OpenTribeActions() {
        _mode = HudMenuMode.TribeActions;
        _scrollOffset = 0;
    }

    public void OpenBuildCatalog() {
        _mode = HudMenuMode.BuildCatalog;
        _scrollOffset = 0;
    }

    public void OpenVillagerRoster() {
        _mode = HudMenuMode.VillagerRoster;
        _scrollOffset = 0;
    }

    public void OpenArmyRoster() {
        _mode = HudMenuMode.ArmyRoster;
        _scrollOffset = 0;
    }

    /// <summary>
    /// Game-thread safe dismissal of any open building context or modal sub-state (f_w__B == 2 or 4).
    /// Prevents f_w__B == 4 -> f_x__B == 4 infinite loops and Chief-succession (f_K__Z) soft-locks.
    /// </summary>
    public static void DismissBuildingSelection(f fi) {
        if (fi == null) return;
        if (fi.f_w__B == 4) {
            if (fi.f_d__Arr_S != null && fi.f_d__Arr_S.Length > 4) fi.f_d__Arr_S[4] = 0;
            fi.f_Y__I = -1;
            fi.f_s__I = 0;
            fi.f_x__B = 0;
            fi.f_w__B = 2;
        }
        if (fi.f_w__B == 2) {
            if (fi.f_K__Z == 0) {
                fi.m_ah____V();
            }
            if (fi.f_w__B == 2 || fi.f_w__B == 4 || fi.f_q__I > 0) {
                fi.f_P__Z = 0;
                fi.f_q__I = 0;
                fi.f_F__Z = 0;
                fi.f_V__Z = 0;
                fi.f_x__B = 0;
                fi.f_s__I = 0;
                if (fi.f_k__B != 0) {
                    fi.f_w__B = 1;
                    fi.f_l__B = fi.f_k__B;
                    fi.m_a___ZZZZ_V(0, 1, 0, 1);
                } else if (fi.f_F__B != -1) {
                    fi.f_w__B = 1;
                    fi.m_a___ZZZZ_V(1, 1, 0, 0);
                } else {
                    fi.f_w__B = 0;
                    fi.m_a___ZZZZ_V(1, 1, 0, 0);
                }
                fi.m_i____V();
            }
        }
    }

    public void MarkBuildingDismissPending(f fInst) {
        _dismissedBuildingSlot = (fInst != null) ? fInst.f_q__I : -1;
        _dismissPendingUntilMs = JRuntime.CurrentTimeMillis() + 650;
    }

    /// <summary>
    /// Synchronizes menu mode with live engine context (e.g., auto-opening Building Context when
    /// a placed building is clicked, or closing when leaving gameplay).
    /// </summary>
    public void SyncWithEngine(f fInst, bool inGameplay) {
        if (!inGameplay || fInst == null) {
            if (_mode != HudMenuMode.Closed && _mode != HudMenuMode.SaveSlots) CloseMenu();
            _dismissPendingUntilMs = 0;
            _dismissedBuildingSlot = -1;
            _liveCallToArms = false;
            _liveFormUp = false;
            _hasGameThreadTribeState = false;
            return;
        }

        // Chief Succession Screen (fInst.f_K__Z != 0 after previous Chief dies):
        // Show modal chooser for all living adult tribe members and never let it be overridden!
        if (fInst.f_K__Z != 0) {
            if (HasLivingAdultChiefCandidate(fInst)) {
                if (_mode != HudMenuMode.ChooseChief) {
                    _mode = HudMenuMode.ChooseChief;
                    _scrollOffset = 0;
                    _maxScroll = 0;
                }
                return;
            }
        } else if (_mode == HudMenuMode.ChooseChief) {
            CloseMenu();
        }

        // Chapter 4 (f_q__B == 3) is a clean 3-unit non-RTS adventure stage:
        // suppress RTS Tribe Actions / Roster / Idle / Building Context panels (while still allowing SaveSlots).
        if (RemasterForm.IsNonRtsMission(fInst)) {
            if (_mode == HudMenuMode.TribeActions || _mode == HudMenuMode.BuildCatalog ||
                _mode == HudMenuMode.VillagerRoster || _mode == HudMenuMode.ArmyRoster ||
                _mode == HudMenuMode.IdleVillagers || _mode == HudMenuMode.BuildingContext) {
                CloseMenu();
            }
            _dismissPendingUntilMs = 0;
            _dismissedBuildingSlot = -1;
            _lastSyncedBuildingSlot = -1;
            return;
        }

        // Only treat f_w__B == 2 as an active building action strip; f_w__B == 4 is only shown for
        // the Demolish confirmation dialog (f_Y__I == 3) so stale modal prompts (e.g. Chief Hut Y==4)
        // never re-open or lock an unrelated building panel!
        bool engineBuildingStrip = (fInst.f_w__B == 2) &&
                                   fInst.f_a__Arr_Z != null && fInst.f_a__Arr_Z.Length > 2 &&
                                   fInst.f_a__Arr_Z[2] != 0 && fInst.f_q__I > 0;

        bool engineDemolishPrompt = (fInst.f_w__B == 4 && fInst.f_Y__I == 3 && fInst.f_q__I > 0);

        if (engineBuildingStrip || engineDemolishPrompt) {
            bool suppressReopen = (_dismissPendingUntilMs > 0 &&
                                   JRuntime.CurrentTimeMillis() < _dismissPendingUntilMs &&
                                   fInst.f_q__I == _dismissedBuildingSlot);
            if (!suppressReopen) {
                if (fInst.f_q__I != _lastSyncedBuildingSlot) {
                    _scrollOffset = 0;
                    _lastSyncedBuildingSlot = fInst.f_q__I;
                }
                if (fInst.f_q__I != _dismissedBuildingSlot) {
                    _dismissPendingUntilMs = 0;
                    _dismissedBuildingSlot = -1;
                }
                if (_mode == HudMenuMode.Closed) {
                    _mode = HudMenuMode.BuildingContext;
                    _scrollOffset = 0;
                }
            }
        } else {
            _dismissPendingUntilMs = 0;
            _dismissedBuildingSlot = -1;
            _lastSyncedBuildingSlot = -1;
            if (_mode == HudMenuMode.BuildingContext) {
                CloseMenu();
            }
        }

        // If engine entered placement / targeting mode (f_w__B == 3), ensure menus stay out of the way
        if (fInst.f_w__B == 3 && _mode != HudMenuMode.Closed) {
            CloseMenu();
        }
    }

    /// <summary>
    /// Must be called on the game thread (inside RenderWidescreenMapPass) where f's sprite tables
    /// and HD assets are guaranteed loaded and thread-safe. Captures authentic HD sprites once!
    /// </summary>
    public void EnsureSpritesCachedOnGameThread(f fInst) {
        if (fInst != null && fInst.f_v__B == 1) {
            _liveCallToArms = (fInst.f_N__Z != 0);
            _liveFormUp = (fInst.f_L__Z != 0);
            _hasGameThreadTribeState = true;
        } else {
            _liveCallToArms = false;
            _liveFormUp = false;
            _hasGameThreadTribeState = false;
        }
        if (fInst == null || (fInst.f_v__B != 1 && fInst.f_Q__B != 17 && fInst.f_Q__B != 20)) return;
        if (f.f_a__Arr_Ljavax_microedition_lcdui_Image_ == null || f.f_a__Arr_Ljavax_microedition_lcdui_Graphics_ == null) return;
        if (fInst.f_b__Arr_Arr_S == null || fInst.f_j__Arr_Arr_B == null) return;

        bool needCore;
        List<int> unitsToCapture = null;
        List<int> facesToCapture = null;
        lock (_cacheLock) {
            needCore = !_coreSpritesCached;
            if (_pendingUnitPortraits.Count > 0) {
                unitsToCapture = new List<int>(_pendingUnitPortraits);
                _pendingUnitPortraits.Clear();
            }
            if (_pendingFacePortraits.Count > 0) {
                facesToCapture = new List<int>(_pendingFacePortraits);
                _pendingFacePortraits.Clear();
            }
            if ((fInst.f_K__Z != 0 || fInst.f_v__B == 1) && fInst.f_e__Arr_B != null && fInst.f_e__Arr_B.Length > 6565 + 50) {
                for (int u = 1; u <= 50; u++) {
                    int liveSig = ComputeUnitPortraitSignature(fInst, u);
                    if (liveSig == 0) {
                        Bitmap deadBmp;
                        if (_unitPortraitCache.TryGetValue(u, out deadBmp)) {
                            if (deadBmp != null) deadBmp.Dispose();
                            _unitPortraitCache.Remove(u);
                        }
                        _unitPortraitSig.Remove(u);
                        continue;
                    }
                    int age = fInst.f_e__Arr_B[1414 + u] & 0xFF;
                    int cachedSig = 0;
                    bool hasCached = _unitPortraitCache.ContainsKey(u) && _unitPortraitSig.TryGetValue(u, out cachedSig);
                    bool stale = hasCached && cachedSig != liveSig;
                    if ((stale || (!hasCached && age >= 12)) && (unitsToCapture == null || !unitsToCapture.Contains(u))) {
                        if (unitsToCapture == null) unitsToCapture = new List<int>();
                        unitsToCapture.Add(u);
                    }
                }
            }
        }
        if (!needCore && (unitsToCapture == null || unitsToCapture.Count == 0) && (facesToCapture == null || facesToCapture.Count == 0)) return;

        // Ensure scratch slot index 5 exists on f.f_a__Arr_Ljavax_microedition_lcdui_Image_/Graphics_
        const int ScratchW = 144;
        const int ScratchH = 144;
        if (_scratchSurface == null) {
            _scratchSurface = new JImage(ScratchW, ScratchH, false);
        }
        if (f.f_a__Arr_Ljavax_microedition_lcdui_Image_.Length < 6) {
            object[] newImgs = new object[6];
            object[] newGrps = new object[6];
            Array.Copy(f.f_a__Arr_Ljavax_microedition_lcdui_Image_, newImgs, f.f_a__Arr_Ljavax_microedition_lcdui_Image_.Length);
            Array.Copy(f.f_a__Arr_Ljavax_microedition_lcdui_Graphics_, newGrps, f.f_a__Arr_Ljavax_microedition_lcdui_Graphics_.Length);
            newImgs[5] = _scratchSurface;
            newGrps[5] = _scratchSurface.GetGraphics();
            f.f_a__Arr_Ljavax_microedition_lcdui_Image_ = newImgs;
            f.f_a__Arr_Ljavax_microedition_lcdui_Graphics_ = newGrps;
        } else {
            f.f_a__Arr_Ljavax_microedition_lcdui_Image_[5] = _scratchSurface;
            f.f_a__Arr_Ljavax_microedition_lcdui_Graphics_[5] = _scratchSurface.GetGraphics();
        }

        // Save all f fields touched by m_d___IIII_V / m_a___III_V / m_a___IBBIIB_V / m_a___IIIIB_V
        sbyte origNB = fInst.f_N__B;
        int origNI = fInst.f_N__I;
        int origOI = fInst.f_O__I;
        int origPI = fInst.f_P__I;
        int origUI = fInst.f_U__I;
        int origSI = fInst.f_S__I;
        int origTI = fInst.f_T__I;
        sbyte origXB = fInst.f_X__B;
        sbyte origYB = fInst.f_Y__B;
        int origAq = fInst.f_aq__I;
        int origAr = fInst.f_ar__I;
        int origAs = fInst.f_as__I;
        int origAt = fInst.f_at__I;
        int origAv = fInst.f_av__I;
        int origAn = fInst.f_an__I;

        try {
            fInst.f_N__B = 5;

            if (needCore) {
                // 1. Action icons (10..29)
                int[] actionCodes = { 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29 };
                for (int i = 0; i < actionCodes.Length; i++) {
                    int code = actionCodes[i];
                    Bitmap bmp = CaptureScratch(ScratchW, ScratchH, () => {
                        fInst.m_d___IIII_V(code, 36, 36, 0);
                    });
                    if (bmp != null) {
                        lock (_cacheLock) { _actionIconCache[code] = bmp; }
                    }
                }

                // 2. Weapon / Trap icons (0..8 -> sprite 659 + i)
                for (int w = 0; w <= 8; w++) {
                    int wc = w;
                    Bitmap bmp = CaptureScratch(ScratchW, ScratchH, () => {
                        fInst.m_a___III_V(659 + wc, 36, 36);
                    });
                    if (bmp != null) {
                        lock (_cacheLock) { _weaponIconCache[wc] = bmp; }
                    }
                }

                // 3. Resource cost icons (r = 0..2 -> sprites 627, 628, 629: Wood, Stone, Bones)
                for (int r = 0; r < 3; r++) {
                    int rc = r;
                    Bitmap bmp = CaptureScratch(ScratchW, ScratchH, () => {
                        fInst.m_a___III_V(627 + rc, 36, 36);
                    });
                    if (bmp != null) {
                        lock (_cacheLock) { _resourceIconCache[rc] = bmp; }
                    }
                }

                // 3b. Contextual hover cursor badges (authentic J2ME m_c___II_V anim IDs:
                //     41 = Friendly Building arrow, 43 = Hunt/Food, 44 = Wood, 45 = Stone, 46 = Bones, 47 = Sprint)
                int[] cursorBadges = { 41, 43, 44, 45, 46, 47 };
                for (int cb = 0; cb < cursorBadges.Length; cb++) {
                    int animId = cursorBadges[cb];
                    Bitmap bmp = CaptureScratch(ScratchW, ScratchH, () => {
                        fInst.m_d___IIII_V(animId, 36, 36, 0);
                    });
                    if (bmp != null) {
                        lock (_cacheLock) { _cursorBadgeCache[animId] = bmp; }
                    }
                }

                // 4. All 12 completed full-color HD building artworks (bType 0..11):
                //    Draw BOTH Pass 0 (stone ring / wooden fence / ground base) AND Pass 2 (walls / tent / roof / campfire)!
                short[] bldStart = fInst.f_b__Arr_Arr_S[0] as short[];
                short[] sprIds = (fInst.f_b__Arr_Arr_S.Length > 1) ? fInst.f_b__Arr_Arr_S[1] as short[] : null;
                sbyte[] bldCount = fInst.f_j__Arr_Arr_B[0] as sbyte[];
                sbyte[] dxArr = (fInst.f_j__Arr_Arr_B.Length > 1) ? fInst.f_j__Arr_Arr_B[1] as sbyte[] : null;
                sbyte[] dyArr = (fInst.f_j__Arr_Arr_B.Length > 2) ? fInst.f_j__Arr_Arr_B[2] as sbyte[] : null;
                sbyte[] flagsArr = (fInst.f_j__Arr_Arr_B.Length > 3) ? fInst.f_j__Arr_Arr_B[3] as sbyte[] : null;
                if (bldStart != null && bldCount != null) {
                    for (int b = 0; b < 12; b++) {
                        int bIdx = b;
                        if (bIdx + 1 >= bldStart.Length || bIdx + 1 >= bldCount.Length) continue;
                        Bitmap bmp = CaptureScratch(ScratchW, ScratchH, () => {
                            int startN = bldStart[bIdx + 1];
                            int countN = bldCount[bIdx + 1] & 0xFF;
                            const int ox = 36;
                            const int oy = 42;
                            // Pass 0: ground foundations, stone circles, palisades & floors
                            if (sprIds != null && dxArr != null && dyArr != null && flagsArr != null) {
                                for (int k = 0; k < countN; k++) {
                                    int n = startN + k;
                                    if (n < 0 || n >= sprIds.Length || n >= flagsArr.Length) break;
                                    int flags = flagsArr[n] & 0xFF;
                                    int layerType = flags & 7;
                                    int reqLevel = flags >> 6;
                                    if (layerType == 0 && reqLevel <= 1) {
                                        fInst.m_a___III_V(sprIds[n] & 4095, ox + dxArr[n], oy + dyArr[n]);
                                    }
                                }
                            }
                            // Pass 2: upper roof, hide tent, banners, campfires & props
                            fInst.f_N__I = startN;
                            fInst.f_O__I = countN;
                            fInst.m_a___IBBIIB_V(0, (sbyte)1, (sbyte)bIdx, ox, oy, (sbyte)2);
                        });
                        if (bmp != null) {
                            lock (_cacheLock) { _buildingThumbCache[bIdx] = bmp; }
                        }
                    }
                }

                lock (_cacheLock) { _coreSpritesCached = true; }
            }

            // 5. On-demand villager & dialogue character head portraits (authentic face sprite)
            if (unitsToCapture != null && fInst.f_e__Arr_B != null) {
                for (int i = 0; i < unitsToCapture.Count; i++) {
                    int uId = unitsToCapture[i];
                    if (uId < 1 || uId > 100 || 2727 + uId >= fInst.f_e__Arr_B.Length) continue;
                    Bitmap bmp = CaptureScratch(ScratchW, ScratchH, () => {
                        fInst.f_an__I = -1;
                        fInst.m_a___IIIIB_V(uId, 36, 44, -8, (sbyte)29);
                    });
                    if (bmp != null) {
                        lock (_cacheLock) {
                            int capSig = ComputeUnitPortraitSignature(fInst, uId);
                            Bitmap old;
                            if (_unitPortraitCache.TryGetValue(uId, out old) && old != null) old.Dispose();
                            _unitPortraitCache[uId] = bmp;
                            _unitPortraitSig[uId] = capSig;
                        }
                    }
                }
            }

            // 6. On-demand close-up character FACE portraits for 16:9 dialogues (authentic base sprite = 720, matching UI widgets 1034 & 1151)
            if (facesToCapture != null) {
                const int faceBaseSprite = 720;
                for (int i = 0; i < facesToCapture.Count; i++) {
                    int faceIdx = facesToCapture[i];
                    if (faceIdx < 0 || faceIdx > 45) continue;
                    int sprId = faceBaseSprite + faceIdx;
                    Bitmap bmp = CaptureScratch(ScratchW, ScratchH, () => {
                        fInst.m_a___III_V(sprId, 52, 52);
                    });
                    if (bmp != null) {
                        lock (_cacheLock) {
                            Bitmap old;
                            if (_facePortraitCache.TryGetValue(faceIdx, out old) && old != null) old.Dispose();
                            _facePortraitCache[faceIdx] = bmp;
                        }
                    }
                }
            }
        } catch {
            // Never crash gameplay loop if a sprite table isn't ready yet
        } finally {
            fInst.f_N__B = origNB;
            fInst.f_N__I = origNI;
            fInst.f_O__I = origOI;
            fInst.f_P__I = origPI;
            fInst.f_U__I = origUI;
            fInst.f_S__I = origSI;
            fInst.f_T__I = origTI;
            fInst.f_X__B = origXB;
            fInst.f_Y__B = origYB;
            fInst.f_aq__I = origAq;
            fInst.f_ar__I = origAr;
            fInst.f_as__I = origAs;
            fInst.f_at__I = origAt;
            fInst.f_av__I = origAv;
            fInst.f_an__I = origAn;
        }
    }

    private Bitmap CaptureScratch(int logicalW, int logicalH, Action drawAction) {
        if (_scratchSurface == null) return null;
        JGraphics jg = _scratchSurface.GetGraphics();
        jg.SetClip(0, 0, logicalW, logicalH);

        if (_scratchSurface.HdBitmap != null && _scratchSurface.HdGraphics != null) {
            _scratchSurface.HdGraphics.ResetClip();
            _scratchSurface.HdGraphics.CompositingMode = CompositingMode.SourceCopy;
            _scratchSurface.HdGraphics.Clear(Color.Transparent);
            _scratchSurface.HdGraphics.CompositingMode = CompositingMode.SourceOver;
        } else if (_scratchSurface.Pixels != null) {
            Array.Clear(_scratchSurface.Pixels, 0, _scratchSurface.Pixels.Length);
        }

        try {
            drawAction();
        } catch {
            return null;
        }

        if (_scratchSurface.HdBitmap != null) {
            return CropNonTransparent(_scratchSurface.HdBitmap, 2);
        }

        // Software pixel fallback when HD Pack is absent
        int[] px = _scratchSurface.Pixels;
        if (px == null || px.Length < logicalW * logicalH) return null;
        using (var tmp = new Bitmap(logicalW, logicalH, PixelFormat.Format32bppArgb)) {
            BitmapData bd = tmp.LockBits(new Rectangle(0, 0, logicalW, logicalH), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try { Marshal.Copy(px, 0, bd.Scan0, logicalW * logicalH); }
            finally { tmp.UnlockBits(bd); }
            return CropNonTransparent(tmp, 1);
        }
    }

    private static Bitmap CropNonTransparent(Bitmap src, int pad) {
        int w = src.Width, h = src.Height;
        int minX = w, minY = h, maxX = -1, maxY = -1;
        int[] px = new int[w * h];
        BitmapData bd = src.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try {
            Marshal.Copy(bd.Scan0, px, 0, px.Length);
        } finally {
            src.UnlockBits(bd);
        }
        for (int y = 0; y < h; y++) {
            int row = y * w;
            for (int x = 0; x < w; x++) {
                int a = (px[row + x] >> 24) & 0xFF;
                if (a > 18) {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }
        if (maxX < minX || maxY < minY) return null;
        int cw = (maxX - minX + 1) + pad * 2;
        int ch = (maxY - minY + 1) + pad * 2;
        Bitmap dst = new Bitmap(cw, ch, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(dst)) {
            g.CompositingMode = CompositingMode.SourceCopy;
            g.Clear(Color.Transparent);
            g.DrawImage(src,
                new Rectangle(pad, pad, maxX - minX + 1, maxY - minY + 1),
                new Rectangle(minX, minY, maxX - minX + 1, maxY - minY + 1),
                GraphicsUnit.Pixel);
        }
        return dst;
    }

    public Bitmap GetCursorBadgeBitmap(int animId) {
        lock (_cacheLock) {
            Bitmap b;
            return _cursorBadgeCache.TryGetValue(animId, out b) ? b : null;
        }
    }

    private Bitmap GetActionIcon(int code) {
        lock (_cacheLock) {
            Bitmap b;
            return _actionIconCache.TryGetValue(code, out b) ? b : null;
        }
    }

    private Bitmap GetBuildingThumb(int bType) {
        lock (_cacheLock) {
            Bitmap b;
            return _buildingThumbCache.TryGetValue(bType, out b) ? b : null;
        }
    }

    private Bitmap GetResourceIcon(int rIdx) {
        lock (_cacheLock) {
            Bitmap b;
            return _resourceIconCache.TryGetValue(rIdx, out b) ? b : null;
        }
    }

    private Bitmap GetWeaponIcon(int wCode) {
        lock (_cacheLock) {
            Bitmap b;
            return _weaponIconCache.TryGetValue(wCode, out b) ? b : null;
        }
    }

    public void InvalidateUnitPortraits() {
        lock (_cacheLock) {
            _unitPortraitEpoch++;
            if (_unitPortraitEpoch > 1000000) _unitPortraitEpoch = 1;
            DisposeDict(_unitPortraitCache);
            _unitPortraitSig.Clear();
            _pendingUnitPortraits.Clear();
        }
    }

    private int ComputeUnitPortraitSignature(f fInst, int uId) {
        if (fInst == null || fInst.f_e__Arr_B == null || uId < 1 || uId > 100 || 6565 + uId >= fInst.f_e__Arr_B.Length) {
            return 0;
        }
        sbyte[] fe = fInst.f_e__Arr_B;
        int hp = fe[1919 + uId] & 0xFF;
        if (uId <= 50 && hp <= 0) return 0;

        int age = fe[1414 + uId] & 0xFF;
        int ageTier = (age < 12) ? 0 : (age < 30 ? 1 : (age < 35 ? 2 : (age < 50 ? 3 : 4)));
        int gender = fe[1515 + uId] & 0xFF;
        int face = fe[2727 + uId] & 0xFF;
        int look = fe[5151 + uId] & 0xFF;
        int task = fe[6464 + uId] & 0xFF;
        int weapon = fe[6565 + uId] & 0xFF;

        int chief = 0;
        if (fInst.f_a__Arr_Arr_S != null && fInst.f_a__Arr_Arr_S.Length > 0) {
            short[] s0 = fInst.f_a__Arr_Arr_S[0] as short[];
            if (s0 != null && s0.Length > 17 && s0[17] == uId) chief = 1;
        }

        int armyTier = (uId <= 50)
            ? (ArmyVisuals.IsEliteArmySoldier(fInst, uId) ? 2 : (ArmyVisuals.IsTrainedArmySoldier(fInst, uId) ? 1 : 0))
            : 0;

        unchecked {
            int h = _unitPortraitEpoch;
            h = (h * 397) ^ ageTier;
            h = (h * 397) ^ gender;
            h = (h * 397) ^ face;
            h = (h * 397) ^ look;
            h = (h * 397) ^ (task & 0xFF);
            h = (h * 397) ^ weapon;
            h = (h * 397) ^ chief;
            h = (h * 397) ^ armyTier;
            return h == 0 ? 1 : h;
        }
    }

    public Bitmap GetOrRequestUnitPortrait(int unitId) {
        lock (_cacheLock) {
            Bitmap b;
            if (_unitPortraitCache.TryGetValue(unitId, out b)) return b;
            if (unitId >= 1 && unitId <= 100) _pendingUnitPortraits.Add(unitId);
            return null;
        }
    }

    public Bitmap GetOrRequestUnitPortrait(f fInst, int unitId) {
        if (fInst == null) return GetOrRequestUnitPortrait(unitId);
        int liveSig = ComputeUnitPortraitSignature(fInst, unitId);
        lock (_cacheLock) {
            if (liveSig == 0) return null;
            Bitmap b;
            int cachedSig;
            if (_unitPortraitCache.TryGetValue(unitId, out b) && _unitPortraitSig.TryGetValue(unitId, out cachedSig) && cachedSig == liveSig) {
                return b;
            }
            if (unitId >= 1 && unitId <= 100) _pendingUnitPortraits.Add(unitId);
            return null;
        }
    }

    public Bitmap GetOrRequestFacePortrait(int faceIdx) {
        lock (_cacheLock) {
            Bitmap b;
            if (_facePortraitCache.TryGetValue(faceIdx, out b)) return b;
            if (faceIdx >= 0 && faceIdx <= 120) _pendingFacePortraits.Add(faceIdx);
            return null;
        }
    }

    // ---- Live Engine Queries ----

    private static void ReadTribeResources(f fInst, out int wood, out int stone, out int bones) {
        wood = 0; stone = 0; bones = 0;
        if (fInst == null || fInst.f_a__Arr_Arr_S == null || fInst.f_a__Arr_Arr_S.Length == 0) return;
        short[] s0 = fInst.f_a__Arr_Arr_S[0] as short[];
        if (s0 == null) return;
        if (fInst.f_a__Arr_S != null && fInst.f_a__Arr_S.Length > 146 && fInst.f_a__Arr_B != null) {
            int resMapBase = fInst.f_a__Arr_S[146];
            if (resMapBase >= 0 && resMapBase + 4 < fInst.f_a__Arr_B.Length) {
                int iw = fInst.f_a__Arr_B[resMapBase + 2] & 0xFF;
                int is_ = fInst.f_a__Arr_B[resMapBase + 3] & 0xFF;
                int ib = fInst.f_a__Arr_B[resMapBase + 4] & 0xFF;
                if (iw < s0.Length) wood = s0[iw];
                if (is_ < s0.Length) stone = s0[is_];
                if (ib < s0.Length) bones = s0[ib];
                return;
            }
        }
        if (s0.Length > 4) { wood = s0[2]; stone = s0[3]; bones = s0[4]; }
    }

    public static int CountPlayerBuildings(f fInst) {
        if (fInst == null || fInst.f_e__Arr_B == null || fInst.f_e__Arr_B.Length <= 8536) return 0;
        sbyte[] fe = fInst.f_e__Arr_B;
        int count = 0;
        for (int b = 1; b <= 30; b++) {
            if (fe[8505 + b] > 0) count++;
        }
        return count;
    }

    public static int CountActiveConstructionSites(f fInst) {
        if (fInst == null || fInst.f_e__Arr_B == null || fInst.f_e__Arr_B.Length <= 8780) return 0;
        sbyte[] fe = fInst.f_e__Arr_B;
        int count = 0;
        for (int b = 1; b <= 30; b++) {
            int bt = fe[8749 + b] & 0xFF;
            if (fe[8505 + b] > 0 && (bt >= 12 && bt <= 19)) count++;
        }
        return count;
    }

    public static int GetUnlockedBuildingCount(f fInst) {
        if (fInst == null || fInst.f_a__Arr_S == null || fInst.f_a__Arr_B == null) return 0;
        if (fInst.f_a__Arr_S.Length <= 138) return 0;
        // Mission 3 (raid/stealth) disables building altogether (matches f.m_ad____V)
        if (fInst.f_q__B == 3) return 0;
        // Later missions & Freeplay unlock all 11 structures (matches f.m_Z____V)
        if (fInst.f_q__B > 1) return 11;
        // Mission 1 Part 1 (f_q__B == 0): military structures (Armoury, Gym, Range) only unlock
        // once objective 1 triggers tutorial step 18 (b.f_f__B transitions 1 -> 51 -> 2).
        // Checking b.f_f__B prevents generic hint/weather popups (f_ai__B = 60..69) or stale
        // f_ai__B values after Mission Select / Continue from exposing locked buildings early.
        if (fInst.f_q__B == 0 && fInst.f_a__Lb_ != null) {
            sbyte stage = fInst.f_a__Lb_.f_f__B;
            bool militaryUnlocked = (stage >= 2 && stage != 50);
            return militaryUnlocked ? 6 : 3;
        }
        return fInst.f_ai__B < 18 ? 3 : 6;
    }

    private List<BuildingEntry> GetUnlockedBuildings(f fInst) {
        var list = new List<BuildingEntry>();
        int count = GetUnlockedBuildingCount(fInst);
        if (count <= 0) return list;

        int listBase = fInst.f_a__Arr_S[137];
        int dataBase = fInst.f_a__Arr_S[138];

        int curWood, curStone, curBones;
        ReadTribeResources(fInst, out curWood, out curStone, out curBones);

        for (int i = 0; i < count; i++) {
            int idx = listBase + i;
            if (idx < 0 || idx >= fInst.f_a__Arr_B.Length) continue;
            int bType = fInst.f_a__Arr_B[idx] & 0xFF;
            if (bType >= 12) continue;

            int placeIdx = dataBase + 416 + bType;
            int placementId = (placeIdx >= 0 && placeIdx < fInst.f_a__Arr_B.Length)
                ? (fInst.f_a__Arr_B[placeIdx] & 0xFF) : bType;

            int cWood = ReadByteSafe(fInst.f_a__Arr_B, dataBase + 10 * 26 + bType);
            int cStone = ReadByteSafe(fInst.f_a__Arr_B, dataBase + 11 * 26 + bType);
            int cBones = ReadByteSafe(fInst.f_a__Arr_B, dataBase + 12 * 26 + bType);

            list.Add(new BuildingEntry {
                BuildingType = bType,
                PlacementId = placementId,
                Name = _tooltips.GetBuildingName(bType),
                Description = _tooltips.GetBuildingDesc(bType),
                CostWood = cWood,
                CostStone = cStone,
                CostBones = cBones,
                CanAfford = (curWood >= cWood && curStone >= cStone && curBones >= cBones)
            });
        }
        return list;
    }

    public static bool IsVillagerIdle(f fInst, int u) {
        if (fInst == null || fInst.f_e__Arr_B == null || u < 1 || u > 50) return false;
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 8749 + 30) return false;
        int hp = fe[1919 + u] & 0xFF;
        if (hp <= 0) return false;
        int age = fe[1414 + u] & 0xFF;
        if (age < 12) return false; // Children don't take work orders
        if (ArmyVisuals.IsUnitInTraining(fInst, u)) return false; // Trainees in or heading to Gym/Range/PIA are busy
        if (ArmyVisuals.IsPendingTrainingRally(u)) return false; // Fresh graduates exiting to march to rally point are busy
        if (fInst.f_L__Z != 0 && fe.Length > 7979 + u && (fe[7979 + u] & 64) != 0) return false; // Stationed on Form Up rally duty
        if (ArmyVisuals.IsUnitHealing(fInst, u)) return false; // Injured villagers heading to / inside Sanctuary are busy
        if (ArmyVisuals.IsUnitArming(u)) return false; // Villagers collecting weapons at Store are busy
        if (ArmyVisuals.IsUnitInCombat(fInst, u)) return false; // Fighting units are busy

        int state = fe[6464 + u] & 0xFF;
        int icon = fe[2222 + u] & 0xFF;
        int sub = fe[2828 + u] & 0xFF;
        int moveFlag = fe[6161 + u] & 0xFF;
        if (moveFlag != 0) return false; // Actively pathing / moving (e.g., marching to rally point)

        // Fast path: classic engine idle state (69 or 0) with cleared task icon (0)
        if ((state == 69 || state == 0) && icon == 0) {
            // Still exclude villagers actively walking/entering/exiting a building
            if (sub == 77 || sub == 83 || sub == 85 || sub == 87 || sub == 109 || sub == 110) return false;
            return true;
        }

        // Armed / stone-carrying villagers (or units finishing a native Store weapon pickup / combat)
        // can stand completely idle outside with a stale overhead icon (e.g., 12/13) or stale task (44..50).
        // Verify they are standing outside, not assigned to a building, not resting, and not moving.
        if (icon == 6) return false; // Resting / sleeping
        if (!ArmyVisuals.IsUnitOutsideOnMap(fInst, u)) return false; // Inside a building (Armourer, Cook, Hut, etc.)

        int activeBld = fe[4444 + u] & 0xFF;
        if (activeBld >= 1 && activeBld <= 30 && fe[8505 + activeBld] > 0) return false;
        int ordTarget = fe[4747 + u]; // signed sbyte: negative (-1..-30) = heading to building
        if (ordTarget <= -1 && ordTarget >= -30) {
            int ordBld = -ordTarget;
            if (fe[8505 + ordBld] > 0) return false;
        }

        bool standingIdleSub = (sub == 0 || sub == 1 || sub == 2 || sub == 3 || sub == 69);
        if (!standingIdleSub) return false;

        // Task 69 (idle), 0 (none), or stale 44..50 (completed native Store weapon pickup) while standing still outside
        return state == 69 || state == 0 || (state >= 44 && state <= 50);
    }

    public static List<int> GetIdleVillagerIds(f fInst) {
        var ids = new List<int>();
        if (fInst == null || fInst.f_e__Arr_B == null) return ids;
        for (int u = 1; u <= 50; u++) {
            if (IsVillagerIdle(fInst, u)) ids.Add(u);
        }
        return ids;
    }

    public static int CountIdleVillagers(f fInst) {
        if (fInst == null || fInst.f_e__Arr_B == null) return 0;
        int c = 0;
        for (int u = 1; u <= 50; u++) {
            if (IsVillagerIdle(fInst, u)) c++;
        }
        return c;
    }

    private List<VillagerEntry> GetIdleVillagers(f fInst) {
        var list = new List<VillagerEntry>();
        if (fInst == null || fInst.f_e__Arr_B == null) return list;
        sbyte[] fe = fInst.f_e__Arr_B;

        int chiefId = -1;
        if (fInst.f_a__Arr_Arr_S != null && fInst.f_a__Arr_Arr_S.Length > 0) {
            short[] s0 = fInst.f_a__Arr_Arr_S[0] as short[];
            if (s0 != null && s0.Length > 17) chiefId = s0[17];
        }

        for (int u = 1; u <= 50; u++) {
            if (!IsVillagerIdle(fInst, u)) continue;
            int hp = fe[1919 + u] & 0xFF;
            int maxHp = Math.Max(1, fe[6767 + u] & 0xFF);
            int age = fe[1414 + u] & 0xFF;
            int rawW = (fe.Length > 6565 + u) ? (fe[6565 + u] & 0xFF) : 9;
            int wCode = (rawW >= 0 && rawW <= 8) ? rawW : -1;
            string wLabel = null;
            if (wCode >= 0) {
                wLabel = (wCode == 1)
                    ? "STONES"
                    : _tooltips.GetShortString(12 + wCode, "WEAPON").ToUpperInvariant();
            }
            bool isArmy = ArmyVisuals.IsTrainedArmySoldier(fInst, u);
            int melee, ranged, spy;
            int best = ArmyVisuals.GetCombatSkills(fInst, u, out melee, out ranged, out spy);
            list.Add(new VillagerEntry {
                UnitId = u,
                Name = _tooltips.GetUnitName(fInst, u),
                Age = age,
                Hp = hp,
                MaxHp = maxHp,
                IsChief = (u == chiefId),
                IsChild = false,
                IsArmy = isArmy,
                IsEliteArmy = (isArmy && best >= 7),
                IsTraining = false,
                BestCombatSkill = best,
                RoleSubtitle = isArmy
                    ? (ArmyVisuals.GetArmySpecialtyLabel(fInst, u) + " • Idle")
                    : ((u == chiefId) ? "Chief • Idle" : "Idle • Ready"),
                WeaponCode = wCode,
                WeaponLabel = wLabel
            });
        }
        return list;
    }

    private List<VillagerEntry> GetArmyVillagers(f fInst) {
        var list = new List<VillagerEntry>();
        if (fInst == null || fInst.f_e__Arr_B == null) return list;
        sbyte[] fe = fInst.f_e__Arr_B;

        int chiefId = -1;
        if (fInst.f_a__Arr_Arr_S != null && fInst.f_a__Arr_Arr_S.Length > 0) {
            short[] s0 = fInst.f_a__Arr_Arr_S[0] as short[];
            if (s0 != null && s0.Length > 17) chiefId = s0[17];
        }

        for (int u = 1; u <= 50; u++) {
            if (!ArmyVisuals.IsTrainedArmySoldier(fInst, u)) continue;
            int hp = fe[1919 + u] & 0xFF;
            int maxHp = Math.Max(1, fe[6767 + u] & 0xFF);
            int age = fe[1414 + u] & 0xFF;
            int melee, ranged, spy;
            int best = ArmyVisuals.GetCombatSkills(fInst, u, out melee, out ranged, out spy);
            list.Add(new VillagerEntry {
                UnitId = u,
                Name = _tooltips.GetUnitName(fInst, u),
                Age = age,
                Hp = hp,
                MaxHp = maxHp,
                IsChief = (u == chiefId),
                IsChild = false,
                IsArmy = true,
                IsEliteArmy = (best >= 7),
                IsTraining = false,
                BestCombatSkill = best,
                RoleSubtitle = ArmyVisuals.GetArmySpecialtyLabel(fInst, u)
            });
        }
        list.Sort((a, b) => {
            int cmp = b.BestCombatSkill.CompareTo(a.BestCombatSkill);
            return cmp != 0 ? cmp : a.UnitId.CompareTo(b.UnitId);
        });
        return list;
    }

    private static bool HasLivingAdultChiefCandidate(f fInst) {
        if (fInst == null || fInst.f_e__Arr_B == null) return false;
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 1970) return false;
        for (int u = 1; u <= 50; u++) {
            if ((fe[1919 + u] & 0xFF) > 0 && (fe[1414 + u] & 0xFF) >= 12) return true;
        }
        return false;
    }

    private List<VillagerEntry> GetAdultChiefCandidates(f fInst) {
        var all = GetLivingVillagers(fInst);
        var adults = new List<VillagerEntry>();
        for (int i = 0; i < all.Count; i++) {
            if (!all[i].IsChild) adults.Add(all[i]);
        }
        adults.Sort((a, b) => {
            int cmp = b.BestCombatSkill.CompareTo(a.BestCombatSkill);
            if (cmp != 0) return cmp;
            int hpCmp = b.MaxHp.CompareTo(a.MaxHp);
            return hpCmp != 0 ? hpCmp : a.UnitId.CompareTo(b.UnitId);
        });
        return adults;
    }

    private List<VillagerEntry> GetLivingVillagers(f fInst) {
        var adults = new List<VillagerEntry>();
        var children = new List<VillagerEntry>();
        if (fInst == null || fInst.f_e__Arr_B == null) return adults;
        sbyte[] fe = fInst.f_e__Arr_B;

        int chiefId = -1;
        if (fInst.f_a__Arr_Arr_S != null && fInst.f_a__Arr_Arr_S.Length > 0) {
            short[] s0 = fInst.f_a__Arr_Arr_S[0] as short[];
            if (s0 != null && s0.Length > 17) chiefId = s0[17];
        }

        for (int u = 1; u <= 50; u++) {
            int hp = fe[1919 + u] & 0xFF;
            if (hp <= 0) continue;
            int maxHp = Math.Max(1, fe[6767 + u] & 0xFF);
            int age = fe[1414 + u] & 0xFF;
            bool isChild = age < 12;
            bool isTraining = !isChild && ArmyVisuals.IsUnitInTraining(fInst, u);
            bool isArmy = !isChild && ArmyVisuals.IsTrainedArmySoldier(fInst, u);
            int melee, ranged, spy;
            int best = ArmyVisuals.GetCombatSkills(fInst, u, out melee, out ranged, out spy);
            string roleSub;
            if (isChild) roleSub = "Child";
            else if (isTraining) roleSub = ArmyVisuals.GetTrainingProgressLabel(fInst, u);
            else if (isArmy) roleSub = ArmyVisuals.GetArmySpecialtyLabel(fInst, u);
            else if (u == chiefId) roleSub = "Tribe Chief";
            else roleSub = IsVillagerIdle(fInst, u) ? "Idle Villager" : "Villager";

            var entry = new VillagerEntry {
                UnitId = u,
                Name = _tooltips.GetUnitName(fInst, u),
                Age = age,
                Hp = hp,
                MaxHp = maxHp,
                IsChief = (u == chiefId),
                IsChild = isChild,
                IsArmy = isArmy,
                IsEliteArmy = (isArmy && best >= 7),
                IsTraining = isTraining,
                BestCombatSkill = best,
                RoleSubtitle = roleSub
            };
            if (isChild) children.Add(entry);
            else adults.Add(entry);
        }
        adults.AddRange(children);
        return adults;
    }

    private List<ContextItem> GetSelectedBuildingContextItems(f fInst) {
        var list = new List<ContextItem>();
        if (fInst == null || fInst.f_r__Arr_B == null) return list;
        int total = Math.Max(0, Math.Min((int)fInst.f_ar__B, fInst.f_r__Arr_B.Length));
        int bType = -1;
        bool isStore = false;
        if (fInst.f_e__Arr_B != null && fInst.f_q__I > 0 && 8749 + fInst.f_q__I < fInst.f_e__Arr_B.Length) {
            bType = fInst.f_e__Arr_B[8749 + fInst.f_q__I] & 0xFF;
            isStore = (bType == 6);
        }
        bool isTrainingBld = (bType == 1 || bType == 5 || bType == 9);

        for (int i = 0; i < total; i++) {
            sbyte code = fInst.f_r__Arr_B[i];
            HoverTooltipInfo tip;
            string title, sub;
            int qty = 0;
            bool adj = false;

            if (code < 0) {
                int uId = -code;
                title = _tooltips.GetUnitName(fInst, uId);
                int hp = fInst.f_e__Arr_B != null ? (fInst.f_e__Arr_B[1919 + uId] & 0xFF) : 0;
                int maxHp = fInst.f_e__Arr_B != null ? Math.Max(1, fInst.f_e__Arr_B[6767 + uId] & 0xFF) : 1;
                sub = string.Format("Inside building  •  HP {0}/{1}", hp, maxHp);
                tip = new HoverTooltipInfo {
                    Key = "ctx:u:" + uId,
                    Title = title,
                    Subtitle = sub,
                    Body = "Click to send this tribesperson outside or inspect them."
                };
            } else if (code >= 0 && code <= 8) {
                title = _tooltips.GetShortString(12 + code, "GEAR #" + code);
                qty = isStore && code <= 5
                    ? ArmyVisuals.GetLiveWeaponStock(fInst, code)
                    : ((fInst.f_s__Arr_B != null && i < fInst.f_s__Arr_B.Length) ? (int)fInst.f_s__Arr_B[i] : 0);
                adj = (!isStore && i < fInst.f_av__B);
                sub = isStore
                    ? string.Format("In Store: {0}  •  Click to equip", qty)
                    : (adj ? string.Format("Target Queue: {0}  •  Use - / +", qty) : string.Format("Available: {0}", qty));
                tip = new HoverTooltipInfo {
                    Key = "ctx:w:" + code,
                    Title = title,
                    Subtitle = sub,
                    Body = isStore
                        ? "Click a villager or drag-box multiple villagers (or pre-select a group) to equip this gear. Villagers return to work after."
                        : "Set how many weapons your Armourer should craft."
                };
            } else {
                GetCommandLabels(code, out title, out sub, out tip);
            }

            list.Add(new ContextItem {
                StripIndex = i,
                Code = code,
                Title = title,
                Subtitle = sub,
                Count = qty,
                AdjustableQty = adj,
                Selected = (i == fInst.f_as__B),
                Tooltip = tip
            });
        }

        // Military Training Building Rally Flag controls (Gym=1, Range=5, PIA Center=9)
        if (isTrainingBld && fInst.f_q__I >= 1 && fInst.f_q__I <= 30) {
            int rallyX, rallyY;
            bool hasRally = ArmyVisuals.TryGetTrainingRallyPoint(fInst.f_q__I, out rallyX, out rallyY);
            string rallySub = hasRally
                ? string.Format("Current: ({0}, {1})  •  Click to move", rallyX, rallyY)
                : "Not set  •  Click to place rally flag";
            list.Add(new ContextItem {
                StripIndex = -1,
                Code = RallySetActionCode,
                Title = "SET RALLY POINT",
                Subtitle = rallySub,
                Count = 0,
                AdjustableQty = false,
                Selected = false,
                Tooltip = new HoverTooltipInfo {
                    Key = "ctx:rally:set:" + fInst.f_q__I,
                    Title = "SET RALLY POINT",
                    Subtitle = hasRally ? string.Format("Active Flag: ({0}, {1})", rallyX, rallyY) : "No Rally Point Set",
                    Body = "Click then left-click on the map to place a rally flag. Newly graduated soldiers will automatically march there."
                }
            });
            if (hasRally) {
                list.Add(new ContextItem {
                    StripIndex = -2,
                    Code = RallyClearActionCode,
                    Title = "CLEAR RALLY",
                    Subtitle = string.Format("Remove rally flag at ({0}, {1})", rallyX, rallyY),
                    Count = 0,
                    AdjustableQty = false,
                    Selected = false,
                    Tooltip = new HoverTooltipInfo {
                        Key = "ctx:rally:clear:" + fInst.f_q__I,
                        Title = "CLEAR RALLY POINT",
                        Subtitle = string.Format("Current: ({0}, {1})", rallyX, rallyY),
                        Body = "Remove this building's rally flag so newly graduated soldiers stay beside the training building."
                    }
                });
            }
        }
        return list;
    }

    private static int ReadByteSafe(sbyte[] arr, int idx) {
        if (arr == null || idx < 0 || idx >= arr.Length) return 0;
        return arr[idx] & 0xFF;
    }

    private static void GetCommandLabels(int code, out string title, out string sub, out HoverTooltipInfo tip) {
        switch (code) {
            case 10:
                title = "BUILD"; sub = "Construct tribe structures";
                tip = new HoverTooltipInfo { Key = "act:10", Title = "BUILD", Subtitle = "Unlocked Structures", Body = "Browse buildings available at this stage of the campaign and place them on clear ground." };
                break;
            case 11:
                title = "FORM UP!"; sub = "Rally warriors to a point";
                tip = new HoverTooltipInfo { Key = "act:11", Title = "FORM UP!", Subtitle = "Warrior Rally", Body = "Gather all available armed warriors to a chosen rally point on the valley map." };
                break;
            case 12:
                title = "CALL TO ARMS!"; sub = "Emergency camp defense";
                tip = new HoverTooltipInfo { Key = "act:12", Title = "CALL TO ARMS!", Subtitle = "Emergency Defense", Body = "Sound the alarm and summon tribespeople to defend the camp from predators and enemies." };
                break;
            case 13:
                title = "VILLAGERS"; sub = "Browse tribe roster";
                tip = new HoverTooltipInfo { Key = "act:13", Title = "VILLAGERS", Subtitle = "Tribe Roster", Body = "View all living members of your tribe, check their health, and jump straight to any villager." };
                break;
            case 113:
                title = "ARMY"; sub = "Trained combat soldiers";
                tip = new HoverTooltipInfo { Key = "act:113", Title = "ARMY ROSTER", Subtitle = "Combat-Ready Soldiers", Body = "Inspect all fully trained warriors & archers wearing tribal war gear, and jump straight to them." };
                break;
            case 14:
                title = "DISMISS"; sub = "Release warrior formation";
                tip = new HoverTooltipInfo { Key = "act:14", Title = "DISMISS", Subtitle = "End Formation", Body = "Dismiss rallied warriors so they return to normal gathering and camp duties." };
                break;
            case 15:
                title = "BACK TO WORK"; sub = "Stand down & resume duties";
                tip = new HoverTooltipInfo { Key = "act:15", Title = "BACK TO WORK", Subtitle = "End Alarm", Body = "Call off Call to Arms so villagers resume gathering, crafting, and building." };
                break;
            case 16:
                title = "UPGRADE"; sub = "Improve structure level";
                tip = new HoverTooltipInfo { Key = "act:16", Title = "UPGRADE", Subtitle = "Building Upgrade", Body = "Upgrade this structure for greater capacity, durability, and speed." };
                break;
            case 17:
                title = "DEMOLISH"; sub = "Tear down this building";
                tip = new HoverTooltipInfo { Key = "act:17", Title = "DEMOLISH", Subtitle = "Remove Building", Body = "Demolish this structure to reclaim building space on the map." };
                break;
            case 18:
                title = "GET OUT!"; sub = "Evacuate everyone inside";
                tip = new HoverTooltipInfo { Key = "act:18", Title = "GET OUT!", Subtitle = "Evacuate", Body = "Order all villagers inside this building to step outside immediately." };
                break;
            case 19:
                title = "HEALING SPELL"; sub = "Shaman magic";
                tip = new HoverTooltipInfo { Key = "act:19", Title = "HEALING SPELL", Subtitle = "Shaman Magic", Body = "Cast a healing blessing to restore injured tribe members." };
                break;
            case 20:
                title = "DEFENCE SPELL"; sub = "Shaman magic";
                tip = new HoverTooltipInfo { Key = "act:20", Title = "DEFENCE SPELL", Subtitle = "Shaman Magic", Body = "Temporarily boost your tribe's defense in combat." };
                break;
            case 21:
                title = "LOVE POTION"; sub = "Shaman magic";
                tip = new HoverTooltipInfo { Key = "act:21", Title = "LOVE POTION", Subtitle = "Shaman Magic", Body = "Raises happiness and encourages villagers to grow the tribe." };
                break;
            case 22:
                title = "DISEASE SPELL"; sub = "Shaman magic";
                tip = new HoverTooltipInfo { Key = "act:22", Title = "DISEASE SPELL", Subtitle = "Shaman Magic", Body = "Weakens rival tribesmen in the target area." };
                break;
            case 23:
            case 24:
            case 25:
                string modeStr = code == 23 ? "ALL" : (code == 24 ? "SELECTED" : "OFF");
                title = "INFO DISPLAY"; sub = "Overhead icons: " + modeStr;
                tip = new HoverTooltipInfo { Key = "act:info", Title = "INFO DISPLAY", Subtitle = "Current: " + modeStr, Body = "Cycles overhead status bubbles and lifebars between All, Selected Only, and Off." };
                break;
            case 26:
                title = "REPAIR"; sub = "Fix damaged structure";
                tip = new HoverTooltipInfo { Key = "act:26", Title = "REPAIR", Subtitle = "Repair Building", Body = "Schedule a builder to restore this building back to full hitpoints." };
                break;
            case 27:
                title = "CANCEL REPAIR"; sub = "Abort repair order";
                tip = new HoverTooltipInfo { Key = "act:27", Title = "CANCEL REPAIR", Subtitle = "Abort Repair", Body = "Cancel the active repair order on this building." };
                break;
            case 28:
                title = "CANCEL UPGRADE"; sub = "Abort upgrade order";
                tip = new HoverTooltipInfo { Key = "act:28", Title = "CANCEL UPGRADE", Subtitle = "Abort Upgrade", Body = "Cancel the active upgrade on this building." };
                break;
            case 29:
                title = "UNLOAD"; sub = "Drop carried cargo";
                tip = new HoverTooltipInfo { Key = "act:29", Title = "UNLOAD", Subtitle = "Drop Cargo", Body = "Drop carried resources or equipment." };
                break;
            default:
                title = "ACTION #" + code; sub = "Click to activate";
                tip = new HoverTooltipInfo { Key = "act:" + code, Title = title, Subtitle = sub, Body = "Activate this command." };
                break;
        }
    }

    // ---- Rendering ----

    public void Draw(Graphics g, Size clientSize, f fInst, float dpiScale) {
        bool inGameplay = (fInst != null && fInst.f_v__B == 1);
        if (!inGameplay && _mode != HudMenuMode.SaveSlots) {
            _tribeBtnRect = Rectangle.Empty;
            _idleBtnRect = Rectangle.Empty;
            _quickSaveBtnRect = Rectangle.Empty;
            _saveSlotsBtnRect = Rectangle.Empty;
            _gameMenuBtnRect = Rectangle.Empty;
            _zoomBarRect = Rectangle.Empty;
            _zoomPlusRect = Rectangle.Empty;
            _zoomMinusRect = Rectangle.Empty;
            _zoomTrackRect = Rectangle.Empty;
            _zoomThumbRect = Rectangle.Empty;
            _isDraggingZoomBar = false;
            _zoomScrollFocused = false;
            _panelRect = Rectangle.Empty;
            _rowHits.Clear();
            return;
        }

        if (dpiScale < 1.0f) dpiScale = 1.0f;
        int margin = Math.Max(10, (int)Math.Round(10 * dpiScale));

        var prevSmooth = g.SmoothingMode;
        var prevInterp = g.InterpolationMode;
        var prevPixel = g.PixelOffsetMode;
        var prevText = g.TextRenderingHint;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.Bilinear;
        g.PixelOffsetMode = PixelOffsetMode.Default;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        if (inGameplay) {
            bool isNonRts = RemasterForm.IsNonRtsMission(fInst);

            // 1. Bottom-Left TRIBE ACTIONS Button (hidden in Chapter 4 non-RTS 3-unit mission)
            int tribeH = Math.Max(34, (int)Math.Round(38 * dpiScale));
            int btnGap = Math.Max(7, (int)Math.Round(8 * dpiScale));
            if (!isNonRts) {
                int tribeW = (_tribeActionsBtnBmp != null)
                    ? (int)Math.Round(tribeH * ((double)_tribeActionsBtnBmp.Width / Math.Max(1, _tribeActionsBtnBmp.Height)))
                    : (int)Math.Round(180 * dpiScale);
                _tribeBtnRect = new Rectangle(margin, clientSize.Height - tribeH - margin, tribeW, tribeH);
                DrawCornerButton(g, _tribeBtnRect, _tribeActionsBtnBmp, "TRIBE ACTIONS",
                    _hoveredKey == "btn:tribe",
                    _mode == HudMenuMode.TribeActions || _mode == HudMenuMode.BuildCatalog || _mode == HudMenuMode.VillagerRoster || _mode == HudMenuMode.ArmyRoster,
                    dpiScale, false);
            } else {
                _tribeBtnRect = Rectangle.Empty;
            }

            // 1b. Bottom-Left QUICK SAVE pixel-art badge + attached SLOTS tab (10 Save Slots!)
            int qsW = (_quickSaveBtnBmp != null)
                ? (int)Math.Round(tribeH * ((double)_quickSaveBtnBmp.Width / Math.Max(1, _quickSaveBtnBmp.Height)))
                : (int)Math.Round(138 * dpiScale);
            int qsX = !_tribeBtnRect.IsEmpty ? (_tribeBtnRect.Right + btnGap) : margin;
            _quickSaveBtnRect = new Rectangle(qsX, clientSize.Height - tribeH - margin, qsW, tribeH);
            bool qsFlash = JRuntime.CurrentTimeMillis() < _quickSaveFlashUntilMs;
            DrawCornerButton(g, _quickSaveBtnRect, _quickSaveBtnBmp, "QUICK SAVE",
                _hoveredKey == "btn:quicksave", qsFlash, dpiScale, false);

            int slotsW = Math.Max(60, (int)Math.Round(66 * dpiScale));
            _saveSlotsBtnRect = new Rectangle(_quickSaveBtnRect.Right + Math.Max(4, (int)Math.Round(4 * dpiScale)), _quickSaveBtnRect.Top, slotsW, tribeH);
            DrawSlotsTabButton(g, _saveSlotsBtnRect, _hoveredKey == "btn:slots", _mode == HudMenuMode.SaveSlots, dpiScale);

            // 1c. Top-Right IDLE TRIBE MEMBERS button docked cleanly just left of the tactical minimap (RTS missions only)
            if (!isNonRts) {
                _lastIdleCount = CountIdleVillagers(fInst);
                int idleH = Math.Max(30, (int)Math.Round(34 * dpiScale));
                int desiredIdleW = Math.Max(112, (int)Math.Round(132 * dpiScale));
                int idleGap = Math.Max(8, (int)Math.Round(10 * dpiScale));
                int topHudRight = (int)Math.Ceiling(clientSize.Width * (404.0 / 568.0));
                if (!_minimapScreenRect.IsEmpty) {
                    int availW = _minimapScreenRect.Left - idleGap - (topHudRight + (int)Math.Round(6 * dpiScale));
                    int idleW = (availW >= 80)
                        ? Math.Min(desiredIdleW, availW)
                        : Math.Max(80, Math.Min(desiredIdleW, _minimapScreenRect.Left - idleGap - margin));
                    _idleBtnRect = new Rectangle(Math.Max(margin, _minimapScreenRect.Left - idleGap - idleW), _minimapScreenRect.Top, idleW, idleH);
                } else {
                    _idleBtnRect = new Rectangle(clientSize.Width - desiredIdleW - margin, margin, desiredIdleW, idleH);
                }
                DrawIdleCounterButton(g, _idleBtnRect, _lastIdleCount, _hoveredKey == "btn:idle", _mode == HudMenuMode.IdleVillagers, dpiScale);
            } else {
                _lastIdleCount = 0;
                _idleBtnRect = Rectangle.Empty;
            }

            // 2. Bottom-Right Circular Game Menu Medallion + Vertical Prehistoric Zoom Bar above it
            int menuD = Math.Max(44, (int)Math.Round(50 * dpiScale));
            _gameMenuBtnRect = new Rectangle(clientSize.Width - menuD - margin, clientSize.Height - menuD - margin, menuD, menuD);
            DrawCornerButton(g, _gameMenuBtnRect, _gameMenuBtnBmp, "MENU",
                _hoveredKey == "btn:gamemenu", false, dpiScale, true);
            DrawVerticalZoomBar(g, clientSize, dpiScale, margin);
        } else {
            _tribeBtnRect = Rectangle.Empty;
            _idleBtnRect = Rectangle.Empty;
            _quickSaveBtnRect = Rectangle.Empty;
            _saveSlotsBtnRect = Rectangle.Empty;
            _gameMenuBtnRect = Rectangle.Empty;
            _zoomBarRect = Rectangle.Empty;
            _zoomPlusRect = Rectangle.Empty;
            _zoomMinusRect = Rectangle.Empty;
            _zoomTrackRect = Rectangle.Empty;
            _zoomThumbRect = Rectangle.Empty;
            _isDraggingZoomBar = false;
            _zoomScrollFocused = false;
        }

        // 3. Open Parchment Vertical Menu / Submenu (anchored cleanly above TRIBE ACTIONS or bottom-left on menus)
        _panelRect = Rectangle.Empty;
        _backBtnRect = Rectangle.Empty;
        _closeBtnRect = Rectangle.Empty;
        _scrollAreaRect = Rectangle.Empty;
        _confirmYesRect = Rectangle.Empty;
        _confirmNoRect = Rectangle.Empty;
        _rowHits.Clear();

        if (_mode == HudMenuMode.ChooseChief) {
            using (var scrimBr = new SolidBrush(Color.FromArgb(148, 8, 5, 2))) {
                g.FillRectangle(scrimBr, 0, 0, clientSize.Width, clientSize.Height);
            }
        }

        if (_mode != HudMenuMode.Closed) {
            DrawOpenMenuPanel(g, clientSize, fInst, dpiScale, margin);
        }

        g.SmoothingMode = prevSmooth;
        g.InterpolationMode = prevInterp;
        g.PixelOffsetMode = prevPixel;
        g.TextRenderingHint = prevText;
    }

    private void DrawVerticalZoomBar(Graphics g, Size clientSize, float dpiScale, int margin) {
        int btnSz = Math.Max(26, (int)Math.Round(30 * dpiScale));
        int barPad = Math.Max(5, (int)Math.Round(5 * dpiScale));
        int gap = Math.Max(6, (int)Math.Round(7 * dpiScale));
        int trackH = Math.Max(78, (int)Math.Round(94 * dpiScale));
        int barW = btnSz + barPad * 2;
        int barH = btnSz * 2 + trackH + barPad * 2 + gap * 2;
        int zGap = Math.Max(8, (int)Math.Round(10 * dpiScale));

        int barX = _gameMenuBtnRect.X + (_gameMenuBtnRect.Width - barW) / 2;
        barX = Math.Max(margin, Math.Min(clientSize.Width - margin - barW, barX));
        int barY = Math.Max(margin + (int)Math.Round(120 * dpiScale), _gameMenuBtnRect.Top - zGap - barH);
        _zoomBarRect = new Rectangle(barX, barY, barW, barH);

        int sh = Math.Max(3, (int)Math.Round(3.5 * dpiScale));
        using (var shBr = new SolidBrush(Color.FromArgb(145, 10, 6, 2))) {
            g.FillRectangle(shBr, _zoomBarRect.X + sh, _zoomBarRect.Y + sh, _zoomBarRect.Width, _zoomBarRect.Height);
        }

        // Carved dark prehistoric wood/stone housing matching HUD plaques (warm gold focus rim when selected!)
        using (var bgBr = new LinearGradientBrush(_zoomBarRect, Color.FromArgb(240, 88, 62, 28), Color.FromArgb(240, 52, 34, 14), 90f))
        using (var innerPen = new Pen(_zoomScrollFocused ? Color.FromArgb(245, 255, 224, 78) : Color.FromArgb(205, 206, 174, 86),
            Math.Max(1.2f, (_zoomScrollFocused ? 2.0f : 1.4f) * dpiScale)))
        using (var outPen = new Pen(Color.FromArgb(255, 36, 18, 4), Math.Max(1.8f, 2f * dpiScale))) {
            g.FillRectangle(bgBr, _zoomBarRect);
            g.DrawRectangle(innerPen, _zoomBarRect.X + 2, _zoomBarRect.Y + 2, _zoomBarRect.Width - 4, _zoomBarRect.Height - 4);
            g.DrawRectangle(outPen, _zoomBarRect);
        }

        // Top [+] button & Bottom [-] button
        _zoomPlusRect = new Rectangle(_zoomBarRect.X + barPad, _zoomBarRect.Y + barPad, btnSz, btnSz);
        _zoomMinusRect = new Rectangle(_zoomBarRect.X + barPad, _zoomBarRect.Bottom - barPad - btnSz, btnSz, btnSz);
        DrawZoomGlyphButton(g, _zoomPlusRect, _zoomPlusBtnBmp, "+", _hoveredKey == "zoom:plus", dpiScale);
        DrawZoomGlyphButton(g, _zoomMinusRect, _zoomMinusBtnBmp, "-", _hoveredKey == "zoom:minus", dpiScale);

        // Recessed vertical slider track between [+] and [-]
        int grooveW = Math.Max(8, (int)Math.Round(9 * dpiScale));
        int trackTop = _zoomPlusRect.Bottom + gap;
        int trackBot = _zoomMinusRect.Top - gap;
        int actualTrackH = Math.Max(30, trackBot - trackTop);
        _zoomTrackRect = new Rectangle(_zoomBarRect.X + (_zoomBarRect.Width - grooveW) / 2, trackTop, grooveW, actualTrackH);

        using (var trBr = new SolidBrush(Color.FromArgb(255, 28, 17, 6)))
        using (var trPen = new Pen(Color.FromArgb(215, 168, 134, 62), 1.1f)) {
            g.FillRectangle(trBr, _zoomTrackRect);
            g.DrawRectangle(trPen, _zoomTrackRect);
        }

        // Side tick notches along the track + bright golden 100% default notch
        float span = Math.Max(0.05f, _zoomMax - _zoomMin);
        for (int tIdx = 0; tIdx <= 4; tIdx++) {
            int ny = _zoomTrackRect.Y + (actualTrackH * tIdx) / 4;
            using (var tickPen = new Pen(Color.FromArgb(145, 214, 184, 96), 1f)) {
                g.DrawLine(tickPen, _zoomTrackRect.Left - 3, ny, _zoomTrackRect.Left - 1, ny);
                g.DrawLine(tickPen, _zoomTrackRect.Right + 1, ny, _zoomTrackRect.Right + 3, ny);
            }
        }
        float defNorm = Math.Max(0f, Math.Min(1f, (_zoomMax - 1.00f) / span));
        int defY = _zoomTrackRect.Y + (int)Math.Round(defNorm * actualTrackH);
        using (var defPen = new Pen(Color.FromArgb(230, 255, 218, 72), 1.6f)) {
            g.DrawLine(defPen, _zoomTrackRect.Left - 5, defY, _zoomTrackRect.Left - 1, defY);
            g.DrawLine(defPen, _zoomTrackRect.Right + 1, defY, _zoomTrackRect.Right + 5, defY);
        }

        // Normalized position (top = maxZoom 1.30x, bottom = minZoom ~0.65x)
        float normY = Math.Max(0f, Math.Min(1f, (_zoomMax - _zoomValue) / span));
        int thumbCenterY = _zoomTrackRect.Y + (int)Math.Round(normY * actualTrackH);

        // Warm glowing amber fill from bottom of track up to thumb center
        int fillH = Math.Max(0, _zoomTrackRect.Bottom - thumbCenterY - 1);
        if (fillH > 0) {
            Rectangle fillR = new Rectangle(_zoomTrackRect.X + 2, thumbCenterY, Math.Max(2, _zoomTrackRect.Width - 4), fillH);
            using (var fBr = new LinearGradientBrush(fillR, Color.FromArgb(255, 255, 214, 68), Color.FromArgb(255, 198, 118, 24), 90f)) {
                g.FillRectangle(fBr, fillR);
            }
        }

        // Prehistoric thumb bead
        int thumbW = Math.Max(24, barW - 6);
        int thumbH = Math.Max(12, (int)Math.Round(thumbW * 0.44));
        int thumbY = Math.Max(_zoomTrackRect.Y - thumbH / 3, Math.Min(_zoomTrackRect.Bottom - (thumbH * 2) / 3, thumbCenterY - thumbH / 2));
        _zoomThumbRect = new Rectangle(_zoomBarRect.X + (_zoomBarRect.Width - thumbW) / 2, thumbY, thumbW, thumbH);

        if (_zoomThumbBmp != null) {
            var prevI = g.InterpolationMode;
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.DrawImage(_zoomThumbBmp, _zoomThumbRect, new Rectangle(0, 0, _zoomThumbBmp.Width, _zoomThumbBmp.Height), GraphicsUnit.Pixel);
            g.InterpolationMode = prevI;
        } else {
            using (var thBr = new LinearGradientBrush(_zoomThumbRect, Color.FromArgb(255, 250, 206, 78), Color.FromArgb(255, 186, 112, 22), 90f))
            using (var thPen = new Pen(Color.FromArgb(255, 38, 18, 4), 1.5f)) {
                g.FillRectangle(thBr, _zoomThumbRect);
                g.DrawRectangle(thPen, _zoomThumbRect);
            }
        }

        bool zoomBarHov = (_hoveredKey != null && _hoveredKey.StartsWith("zoom:", StringComparison.Ordinal)) || _isDraggingZoomBar || _zoomScrollFocused;
        if (zoomBarHov) {
            using (var rimPen = new Pen(Color.FromArgb(220, 255, 230, 88), 1.4f)) {
                g.DrawRectangle(rimPen, _zoomThumbRect);
            }
            string pctTxt = string.Format("{0}%", (int)Math.Round(_zoomValue * 100f));
            int pillW = Math.Max(42, (int)Math.Round(46 * dpiScale));
            int pillH = Math.Max(20, (int)Math.Round(22 * dpiScale));
            Rectangle pillR = new Rectangle(_zoomBarRect.Left - pillW - (int)(6 * dpiScale),
                Math.Max(_zoomBarRect.Top, Math.Min(_zoomBarRect.Bottom - pillH, thumbCenterY - pillH / 2)), pillW, pillH);
            using (var pBr = new SolidBrush(Color.FromArgb(230, 32, 22, 10)))
            using (var pPen = new Pen(Color.FromArgb(220, 226, 188, 86), 1.2f))
            using (var tBr = new SolidBrush(Color.FromArgb(255, 255, 236, 128))) {
                g.FillRectangle(pBr, pillR);
                g.DrawRectangle(pPen, pillR);
                g.DrawString(pctTxt, _badgeFont, tBr, pillR, _centerFmt);
            }
        }
    }

    private void DrawZoomGlyphButton(Graphics g, Rectangle rect, Bitmap art, string symbol, bool hovered, float dpiScale) {
        Rectangle drawR = hovered ? new Rectangle(rect.X, rect.Y - 1, rect.Width, rect.Height) : rect;
        if (art != null) {
            var prevI = g.InterpolationMode;
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.DrawImage(art, drawR, new Rectangle(0, 0, art.Width, art.Height), GraphicsUnit.Pixel);
            g.InterpolationMode = prevI;
        } else {
            Rectangle unused;
            DrawPrehistoricButtonFrame(g, rect, out unused, hovered, false, dpiScale);
            DrawPrehistoricGradientLabel(g, symbol, _btnPrehistoricFont, drawR, _centerFmt, dpiScale);
        }
        if (hovered) {
            using (var glowBr = new SolidBrush(Color.FromArgb(42, 255, 238, 120)))
            using (var rimPen = new Pen(Color.FromArgb(225, 255, 232, 92), Math.Max(1.4f, 1.6f * dpiScale))) {
                g.FillRectangle(glowBr, drawR.X + 2, drawR.Y + 2, drawR.Width - 4, drawR.Height - 4);
                g.DrawRectangle(rimPen, drawR.X + 1, drawR.Y + 1, drawR.Width - 2, drawR.Height - 2);
            }
        }
    }

    private void ApplyZoomFromTrackY(int clientY) {
        if (_zoomTrackRect.IsEmpty || _zoomTrackRect.Height <= 0) return;
        float t = (float)(clientY - _zoomTrackRect.Y) / _zoomTrackRect.Height;
        t = Math.Max(0f, Math.Min(1f, t));
        float target = _zoomMax - t * (_zoomMax - _zoomMin);
        _zoomValue = target;
        if (OnZoomAbsoluteRequested != null) OnZoomAbsoluteRequested(target);
    }

    public bool HandleZoomBarDrag(Point pt) {
        if (!_isDraggingZoomBar) return false;
        ApplyZoomFromTrackY(pt.Y);
        return true;
    }

    public bool EndZoomBarDrag() {
        if (!_isDraggingZoomBar) return false;
        _isDraggingZoomBar = false;
        return true;
    }

    private void DrawPrehistoricButtonFrame(Graphics g, Rectangle rect, out Rectangle drawR, bool hovered, bool active, float dpiScale) {
        drawR = (hovered && !active) ? new Rectangle(rect.X, rect.Y - 1, rect.Width, rect.Height) : rect;
        int sh = Math.Max(2, (int)Math.Round(3 * dpiScale));
        using (var shBr = new SolidBrush(Color.FromArgb(135, 12, 8, 4))) {
            g.FillRectangle(shBr, drawR.X + sh, drawR.Y + sh, drawR.Width, drawR.Height);
        }

        if (_quickSaveBtnBmp != null && _quickSaveBtnBmp.Width >= 60 && _quickSaveBtnBmp.Height >= 60) {
            // 9-slice the pixel-art frame border of quick_save_btn.png (411x112):
            // Left/Right border = 13px, Top = 17px, Bottom = 15px, interior pure khaki-gold (182, 160, 59)
            const int bx = 13;
            const int topY = 17;
            const int botY = 15;
            int sw = _quickSaveBtnBmp.Width;
            int shImg = _quickSaveBtnBmp.Height;
            double sc = (double)drawR.Height / shImg;
            int dx = Math.Max(3, (int)Math.Round(bx * sc));
            int dTop = Math.Max(4, (int)Math.Round(topY * sc));
            int dBot = Math.Max(4, (int)Math.Round(botY * sc));
            if (dx * 2 >= drawR.Width) dx = Math.Max(2, drawR.Width / 4);
            if (dTop + dBot >= drawR.Height) { dTop = Math.Max(2, drawR.Height / 4); dBot = dTop; }

            var prevInterp = g.InterpolationMode;
            var prevOffset = g.PixelOffsetMode;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;

            // Fill interior khaki-gold matching quick_save_btn.png & menu_f10_btn.png seamlessly
            using (var fillBr = new SolidBrush(Color.FromArgb(255, 182, 160, 59))) {
                g.FillRectangle(fillBr, drawR.X + dx - 1, drawR.Y + dTop - 1,
                    Math.Max(1, drawR.Width - dx * 2 + 2), Math.Max(1, drawR.Height - dTop - dBot + 2));
            }

            // 4 corners
            g.DrawImage(_quickSaveBtnBmp, new Rectangle(drawR.X, drawR.Y, dx, dTop),
                new Rectangle(0, 0, bx, topY), GraphicsUnit.Pixel);
            g.DrawImage(_quickSaveBtnBmp, new Rectangle(drawR.Right - dx, drawR.Y, dx, dTop),
                new Rectangle(sw - bx, 0, bx, topY), GraphicsUnit.Pixel);
            g.DrawImage(_quickSaveBtnBmp, new Rectangle(drawR.X, drawR.Bottom - dBot, dx, dBot),
                new Rectangle(0, shImg - botY, bx, botY), GraphicsUnit.Pixel);
            g.DrawImage(_quickSaveBtnBmp, new Rectangle(drawR.Right - dx, drawR.Bottom - dBot, dx, dBot),
                new Rectangle(sw - bx, shImg - botY, bx, botY), GraphicsUnit.Pixel);

            // Clean top/bottom & left/right edge stretches (sample only clean blank strips between corner & floppy icon)
            int midW = Math.Max(1, drawR.Width - dx * 2);
            int midH = Math.Max(1, drawR.Height - dTop - dBot);
            g.DrawImage(_quickSaveBtnBmp, new Rectangle(drawR.X + dx, drawR.Y, midW, dTop),
                new Rectangle(bx + 1, 0, 8, topY), GraphicsUnit.Pixel);
            g.DrawImage(_quickSaveBtnBmp, new Rectangle(drawR.X + dx, drawR.Bottom - dBot, midW, dBot),
                new Rectangle(bx + 1, shImg - botY, 8, botY), GraphicsUnit.Pixel);
            g.DrawImage(_quickSaveBtnBmp, new Rectangle(drawR.X, drawR.Y + dTop, dx, midH),
                new Rectangle(0, topY + 2, bx, 8), GraphicsUnit.Pixel);
            g.DrawImage(_quickSaveBtnBmp, new Rectangle(drawR.Right - dx, drawR.Y + dTop, dx, midH),
                new Rectangle(sw - bx, topY + 2, bx, 8), GraphicsUnit.Pixel);

            g.InterpolationMode = prevInterp;
            g.PixelOffsetMode = prevOffset;
        } else {
            using (var bgBr = new LinearGradientBrush(drawR, Color.FromArgb(255, 204, 180, 74), Color.FromArgb(255, 168, 146, 54), 90f))
            using (var innerPen = new Pen(Color.FromArgb(215, 224, 200, 108), Math.Max(1.5f, 1.8f * dpiScale)))
            using (var outPen = new Pen(Color.FromArgb(255, 38, 18, 2), Math.Max(2f, 2.2f * dpiScale))) {
                g.FillRectangle(bgBr, drawR);
                g.DrawRectangle(innerPen, drawR.X + 2, drawR.Y + 2, drawR.Width - 4, drawR.Height - 4);
                g.DrawRectangle(outPen, drawR);
            }
        }

        if (hovered || active) {
            int glowAlpha = active ? 55 : 42;
            using (var glowBr = new SolidBrush(Color.FromArgb(glowAlpha, 255, 238, 120)))
            using (var rimPen = new Pen(Color.FromArgb(active ? 230 : 195, 255, 232, 92), Math.Max(1.5f, 2f * dpiScale))) {
                g.FillRectangle(glowBr, drawR.X + 3, drawR.Y + 3, drawR.Width - 6, drawR.Height - 6);
                g.DrawRectangle(rimPen, drawR.X + 1, drawR.Y + 1, drawR.Width - 2, drawR.Height - 2);
            }
        }
    }

    private static void DrawPrehistoricGradientLabel(Graphics g, string text, Font font, Rectangle rect, StringFormat fmt, float dpiScale) {
        if (string.IsNullOrEmpty(text) || rect.Width <= 2 || rect.Height <= 2) return;
        int o = Math.Max(2, (int)Math.Round(1.8 * dpiScale));
        using (var shBr = new SolidBrush(Color.FromArgb(255, 38, 17, 2)))
        using (var fgBr = new LinearGradientBrush(rect, Color.FromArgb(255, 255, 246, 52), Color.FromArgb(255, 255, 162, 0), 90f)) {
            for (int dx = -o; dx <= o; dx += o) {
                for (int dy = -o; dy <= o; dy += o) {
                    if (dx == 0 && dy == 0) continue;
                    g.DrawString(text, font, shBr, new Rectangle(rect.X + dx, rect.Y + dy, rect.Width, rect.Height), fmt);
                }
            }
            g.DrawString(text, font, fgBr, rect, fmt);
        }
    }

    public void DrawPrehistoricActionButton(Graphics g, Rectangle rect, string label, bool hovered, bool active, float dpiScale) {
        Rectangle drawR;
        DrawPrehistoricButtonFrame(g, rect, out drawR, hovered, active, dpiScale);
        DrawPrehistoricGradientLabel(g, label, _btnPrehistoricFont, new Rectangle(drawR.X, drawR.Y + 1, drawR.Width, drawR.Height - 1), _centerFmt, dpiScale);
    }

    private void DrawSlotsTabButton(Graphics g, Rectangle rect, bool hovered, bool active, float dpiScale) {
        Rectangle drawR;
        DrawPrehistoricButtonFrame(g, rect, out drawR, hovered, active, dpiScale);
        DrawPrehistoricGradientLabel(g, "SLOTS", _btnCompactFont, new Rectangle(drawR.X, drawR.Y + 1, drawR.Width, drawR.Height - 1), _centerFmt, dpiScale);
    }

    private void DrawCornerButton(Graphics g, Rectangle rect, Bitmap art, string fallbackText, bool hovered, bool active, float dpiScale, bool circular) {
        int sh = Math.Max(2, (int)Math.Round(3 * dpiScale));
        if (circular) {
            using (var shBr = new SolidBrush(Color.FromArgb(130, 12, 8, 4))) {
                g.FillEllipse(shBr, rect.X + sh, rect.Y + sh, rect.Width, rect.Height);
            }
        } else {
            using (var shBr = new SolidBrush(Color.FromArgb(135, 12, 8, 4))) {
                g.FillRectangle(shBr, rect.X + sh, rect.Y + sh, rect.Width, rect.Height);
            }
        }

        if (art != null) {
            Rectangle drawR = rect;
            if (hovered && !active) {
                drawR = new Rectangle(rect.X, rect.Y - 1, rect.Width, rect.Height);
            }
            g.DrawImage(art, drawR, new Rectangle(0, 0, art.Width, art.Height), GraphicsUnit.Pixel);

            if (hovered || active) {
                int glowAlpha = active ? 55 : 42;
                using (var glowBr = new SolidBrush(Color.FromArgb(glowAlpha, 255, 238, 120)))
                using (var rimPen = new Pen(Color.FromArgb(active ? 230 : 195, 255, 232, 92), Math.Max(1.5f, 2f * dpiScale))) {
                    if (circular) {
                        g.FillEllipse(glowBr, drawR.X + 3, drawR.Y + 3, drawR.Width - 6, drawR.Height - 6);
                        g.DrawEllipse(rimPen, drawR.X + 1, drawR.Y + 1, drawR.Width - 2, drawR.Height - 2);
                    } else {
                        g.FillRectangle(glowBr, drawR.X + 3, drawR.Y + 3, drawR.Width - 6, drawR.Height - 6);
                        g.DrawRectangle(rimPen, drawR.X + 1, drawR.Y + 1, drawR.Width - 2, drawR.Height - 2);
                    }
                }
            }
        } else {
            DrawParchmentPanelFrame(g, rect, dpiScale);
            DrawOutlinedGoldText(g, fallbackText, _headerFont, rect, _centerFmt, dpiScale);
        }
    }

    private void DrawIdleCounterButton(Graphics g, Rectangle rect, int idleCount, bool hovered, bool active, float dpiScale) {
        Rectangle drawR;
        DrawPrehistoricButtonFrame(g, rect, out drawR, hovered, active, dpiScale);

        int padX = Math.Max(6, (int)Math.Round(7 * dpiScale));
        int padY = Math.Max(5, (int)Math.Round(5 * dpiScale));

        // Left: authentic pixel-art caveman icon matching TRIBE ACTIONS
        int iconSz = Math.Max(18, drawR.Height - padY * 2);
        Rectangle iconBox = new Rectangle(drawR.X + padX, drawR.Y + (drawR.Height - iconSz) / 2, iconSz, iconSz);
        Bitmap iconBmp = _idleCavemanBmp ?? GetActionIcon(13);
        if (iconBmp != null) {
            DrawFittedBitmap(g, iconBmp, iconBox, 0);
        }

        // Right: recessed stone-framed idle villager counter badge
        string countTxt = idleCount.ToString();
        int pillW = Math.Max(26, (int)Math.Round((countTxt.Length >= 2 ? 32 : 27) * dpiScale));
        int pillH = Math.Max(19, drawR.Height - padY * 2 - 2);
        Rectangle pillR = new Rectangle(drawR.Right - pillW - padX, drawR.Y + (drawR.Height - pillH) / 2, pillW, pillH);

        Color pillTop = idleCount > 0 ? Color.FromArgb(255, 224, 96, 28) : Color.FromArgb(235, 108, 94, 42);
        Color pillBot = idleCount > 0 ? Color.FromArgb(255, 170, 54, 16) : Color.FromArgb(235, 76, 66, 28);
        Color pillFg = idleCount > 0 ? Color.FromArgb(255, 255, 248, 198) : Color.FromArgb(230, 224, 212, 166);
        using (var pBr = new LinearGradientBrush(pillR, pillTop, pillBot, 90f))
        using (var pPen = new Pen(Color.FromArgb(255, 38, 17, 2), Math.Max(1.6f, 1.8f * dpiScale)))
        using (var tBr = new SolidBrush(pillFg)) {
            g.FillRectangle(pBr, pillR);
            g.DrawRectangle(pPen, pillR);
            g.DrawString(countTxt, _rowTitleFont, tBr, new Rectangle(pillR.X, pillR.Y + 1, pillR.Width, pillR.Height), _centerFmt);
        }

        // Center: "IDLE" block gradient lettering matching TRIBE ACTIONS / QUICK SAVE / MENU [F10]
        int lblX = iconBox.Right + Math.Max(2, (int)Math.Round(3 * dpiScale));
        int lblW = Math.Max(24, pillR.Left - lblX - Math.Max(2, (int)Math.Round(3 * dpiScale)));
        Font lblFont = (drawR.Width < (int)Math.Round(108 * dpiScale)) ? _btnCompactFont : _btnPrehistoricFont;
        DrawPrehistoricGradientLabel(g, "IDLE", lblFont, new Rectangle(lblX, drawR.Y + 1, lblW, drawR.Height - 1), _centerFmt, dpiScale);
    }

    private void DrawOpenMenuPanel(Graphics g, Size clientSize, f fInst, float dpiScale, int margin) {
        int gap = Math.Max(6, (int)Math.Round(7 * dpiScale));
        int anchorBottom = !_tribeBtnRect.IsEmpty
            ? (_tribeBtnRect.Top - gap)
            : (!_quickSaveBtnRect.IsEmpty ? (_quickSaveBtnRect.Top - gap) : (clientSize.Height - margin));
        int maxPanelH = Math.Max((int)(200 * dpiScale), anchorBottom - (int)Math.Round(66 * dpiScale));
        int headerH = Math.Max(32, (int)Math.Round(34 * dpiScale));
        int pad = Math.Max(7, (int)Math.Round(8 * dpiScale));

        if (_mode == HudMenuMode.TribeActions) {
            DrawTribeActionsPanel(g, fInst, dpiScale, margin, gap, headerH, pad, maxPanelH);
        } else if (_mode == HudMenuMode.BuildCatalog) {
            DrawBuildCatalogPanel(g, fInst, dpiScale, margin, gap, headerH, pad, maxPanelH);
        } else if (_mode == HudMenuMode.VillagerRoster) {
            DrawVillagerRosterPanel(g, fInst, dpiScale, margin, gap, headerH, pad, maxPanelH);
        } else if (_mode == HudMenuMode.ArmyRoster) {
            DrawArmyRosterPanel(g, fInst, dpiScale, margin, gap, headerH, pad, maxPanelH);
        } else if (_mode == HudMenuMode.IdleVillagers) {
            DrawIdleVillagersPanel(g, clientSize, fInst, dpiScale, margin, gap, headerH, pad);
        } else if (_mode == HudMenuMode.SaveSlots) {
            DrawSaveSlotsPanel(g, clientSize, fInst, dpiScale, margin, anchorBottom, headerH, pad, maxPanelH);
        } else if (_mode == HudMenuMode.BuildingContext) {
            DrawBuildingContextPanel(g, fInst, dpiScale, margin, gap, headerH, pad, maxPanelH);
        } else if (_mode == HudMenuMode.ChooseChief) {
            DrawChooseChiefPanel(g, clientSize, fInst, dpiScale, headerH, pad);
        }
    }

    private void DrawSaveSlotsPanel(Graphics g, Size clientSize, f fInst, float dpiScale, int margin, int anchorBottom, int headerH, int pad, int maxPanelH) {
        if (_cachedSlots == null) _cachedSlots = SaveSlotManager.ListAllSlots();
        bool canSave = (fInst != null && fInst.f_v__B == 1);

        int panelW = (int)Math.Round(442 * dpiScale);
        int rowH = Math.Max(52, (int)Math.Round(56 * dpiScale));
        int rowGap = Math.Max(5, (int)Math.Round(6 * dpiScale));
        int scrollbarW = Math.Max(8, (int)Math.Round(9 * dpiScale));
        int totalContentH = _cachedSlots.Count * rowH + Math.Max(0, _cachedSlots.Count - 1) * rowGap;

        int panelH = Math.Min(maxPanelH, headerH + pad * 2 + totalContentH);
        _panelRect = new Rectangle(margin, Math.Max(margin, anchorBottom - panelH), panelW, panelH);

        DrawParchmentPanelFrame(g, _panelRect, dpiScale);
        int usedCount = 0;
        for (int i = 0; i < _cachedSlots.Count; i++) if (_cachedSlots[i].Exists) usedCount++;
        DrawPanelHeader(g, _panelRect, headerH, string.Format("SAVE / LOAD  ({0}/{1})", usedCount, SaveSlotManager.SlotCount), false, true, dpiScale);

        Rectangle viewRect = new Rectangle(_panelRect.Left + pad, _panelRect.Top + headerH + pad,
            _panelRect.Width - pad * 2, _panelRect.Height - headerH - pad * 2);
        _scrollAreaRect = viewRect;

        bool needsScroll = totalContentH > viewRect.Height;
        _maxScroll = Math.Max(0, totalContentH - viewRect.Height);
        _scrollOffset = Math.Max(0, Math.Min(_maxScroll, _scrollOffset));

        int cardW = needsScroll ? (viewRect.Width - scrollbarW - (int)(5 * dpiScale)) : viewRect.Width;

        Region prevClip = g.Clip;
        g.SetClip(viewRect, CombineMode.Intersect);

        int curY = viewRect.Top - _scrollOffset;
        int btnH = Math.Max(22, (int)Math.Round(24 * dpiScale));
        int saveBtnW = Math.Max(42, (int)Math.Round(44 * dpiScale));
        int loadBtnW = Math.Max(42, (int)Math.Round(44 * dpiScale));
        int delBtnW = Math.Max(22, (int)Math.Round(23 * dpiScale));
        int btnGap = Math.Max(3, (int)Math.Round(4 * dpiScale));

        using (var singleLineFmt = new StringFormat {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap,
            Trimming = StringTrimming.EllipsisCharacter
        }) {
            for (int i = 0; i < _cachedSlots.Count; i++) {
                SaveSlotInfo info = _cachedSlots[i];
                Rectangle rr = new Rectangle(viewRect.Left, curY, cardW, rowH);
                if (rr.Bottom >= viewRect.Top && rr.Top <= viewRect.Bottom) {
                    string key = "row:slot:" + info.Slot;
                    bool hov = (_hoveredKey == key || (_hoveredKey != null && _hoveredKey.StartsWith(key + ":")));
                    DrawParchmentRowCard(g, rr, hov, info.Slot == SaveSlotManager.QuickSaveSlot && info.Exists, dpiScale);

                    // Left slot number badge (#1..#10, highlighting the active slot used by Quick Save)
                    int badgeW = Math.Max(34, (int)Math.Round(36 * dpiScale));
                    int badgeH = Math.Max(34, (int)Math.Round(36 * dpiScale));
                    Rectangle badgeR = new Rectangle(rr.X + (int)(6 * dpiScale), rr.Y + (rowH - badgeH) / 2, badgeW, badgeH);
                    bool isActiveSlot = (info.Slot == SaveSlotManager.ActiveSlot);
                    Color badgeBg = isActiveSlot
                        ? Color.FromArgb(225, 168, 92, 22)
                        : (info.Exists ? Color.FromArgb(210, 96, 72, 28) : Color.FromArgb(150, 92, 78, 48));
                    Color badgeFg = info.Exists ? Color.FromArgb(255, 255, 240, 148) : Color.FromArgb(215, 212, 196, 152);
                    string badgeTxt = isActiveSlot ? ("QS\n#" + info.Slot) : ("#" + info.Slot);
                    DrawPillBadge(g, badgeTxt, badgeR.X, badgeR.Y, badgeR.Width, badgeR.Height, badgeBg, badgeFg, dpiScale);

                    // Action buttons on right (Save / Load / Delete)
                    int btnY = rr.Y + (rowH - btnH) / 2;
                    int rightCursor = rr.Right - (int)(6 * dpiScale);
                    Rectangle delRect = Rectangle.Empty;
                    Rectangle loadRect = Rectangle.Empty;
                    Rectangle saveRect = Rectangle.Empty;

                    if (info.Exists) {
                        delRect = new Rectangle(rightCursor - delBtnW, btnY, delBtnW, btnH);
                        DrawActionPillButton(g, delRect, "×", _hoveredKey == key + ":del", Color.FromArgb(220, 138, 42, 34), dpiScale);
                        rightCursor = delRect.Left - btnGap;

                        loadRect = new Rectangle(rightCursor - loadBtnW, btnY, loadBtnW, btnH);
                        DrawActionPillButton(g, loadRect, "LOAD", _hoveredKey == key + ":load", Color.FromArgb(225, 152, 108, 28), dpiScale);
                        rightCursor = loadRect.Left - btnGap;
                    }
                    if (canSave) {
                        saveRect = new Rectangle(rightCursor - saveBtnW, btnY, saveBtnW, btnH);
                        DrawActionPillButton(g, saveRect, "SAVE", _hoveredKey == key + ":save", Color.FromArgb(225, 62, 114, 44), dpiScale);
                        rightCursor = saveRect.Left - btnGap;
                    }

                    // Slot title + resource snapshot summary on left (crisp single-line rows, zero wrap overlap)
                    int tx = badgeR.Right + (int)(8 * dpiScale);
                    int textW = Math.Max(80, rightCursor - tx - (int)(4 * dpiScale));

                    if (info.Exists) {
                        string shortMission = info.MissionName.Replace("Campaign Mission ", "Mission ");
                        string title = string.Format("{0}  •  {1}", shortMission, info.DisplayTime);
                        DrawOutlinedGoldText(g, title, _rowTitleFont, new Rectangle(tx, rr.Y + (int)(6 * dpiScale), textW, (int)(20 * dpiScale)), singleLineFmt, dpiScale);
                        string stats = string.Format("Pop {0}/{1}  •  F:{2}  W:{3}  S:{4}  B:{5}",
                            info.Pop, info.Cap, info.Food, info.Wood, info.Stone, info.Bones);
                        using (var subBr = new SolidBrush(Color.FromArgb(56, 36, 12))) {
                            g.DrawString(stats, _rowSubFont, subBr, new RectangleF(tx, rr.Y + (int)(29 * dpiScale), textW, (int)(18 * dpiScale)), singleLineFmt);
                        }
                    } else {
                        string emptyTitle = (info.Slot == SaveSlotManager.QuickSaveSlot) ? "Slot #1  •  Quick Save" : ("Slot #" + info.Slot + "  •  Empty");
                        using (var empBr = new SolidBrush(Color.FromArgb(92, 68, 32))) {
                            g.DrawString(emptyTitle, _rowTitleFont, empBr, new RectangleF(tx, rr.Y + (int)(7 * dpiScale), textW, (int)(20 * dpiScale)), singleLineFmt);
                        }
                        using (var subBr = new SolidBrush(Color.FromArgb(108, 84, 44))) {
                            g.DrawString(canSave ? "Click SAVE to store your tribe here" : "No save stored in this slot", _rowSubFont, subBr,
                                new RectangleF(tx, rr.Y + (int)(29 * dpiScale), textW, (int)(18 * dpiScale)), singleLineFmt);
                        }
                    }

                    Rectangle hitClamped = Rectangle.Intersect(rr, viewRect);
                    if (!hitClamped.IsEmpty) {
                        _rowHits.Add(new MenuRowHit {
                            Key = key,
                            Rect = hitClamped,
                            MinusRect = saveRect.IsEmpty ? Rectangle.Empty : Rectangle.Intersect(saveRect, viewRect),
                            PlusRect = loadRect.IsEmpty ? Rectangle.Empty : Rectangle.Intersect(loadRect, viewRect),
                            DeleteRect = delRect.IsEmpty ? Rectangle.Empty : Rectangle.Intersect(delRect, viewRect),
                            ActionCode = info.Slot,
                            ExtraId = info.Exists ? 1 : 0,
                            Tooltip = new HoverTooltipInfo {
                                Key = "tip:slot:" + info.Slot,
                                Title = info.Slot == SaveSlotManager.QuickSaveSlot ? "SLOT #1 (QUICK SAVE)" : ("SAVE SLOT #" + info.Slot),
                                Subtitle = info.Exists ? (info.MissionName + "  •  " + info.DisplayTime) : "Empty Save Slot",
                                Body = info.Exists
                                    ? "Click LOAD to jump back to this snapshot, SAVE to overwrite it, or × to clear it."
                                    : "Click SAVE to snapshot your current valley, tribe, buildings, and resources."
                            }
                        });
                    }
                }
                curY += rowH + rowGap;
            }
        }

        g.Clip = prevClip;

        if (needsScroll) {
            DrawParchmentScrollbar(g, new Rectangle(viewRect.Right - scrollbarW, viewRect.Top, scrollbarW, viewRect.Height),
                _scrollOffset, _maxScroll, viewRect.Height, totalContentH, dpiScale);
        }
    }

    private void DrawIdleVillagersPanel(Graphics g, Size clientSize, f fInst, float dpiScale, int margin, int gap, int headerH, int pad) {
        List<VillagerEntry> idle = GetIdleVillagers(fInst);
        int panelW = (int)Math.Round(324 * dpiScale);
        int rowH = Math.Max(44, (int)Math.Round(46 * dpiScale));
        int rowGap = Math.Max(4, (int)Math.Round(5 * dpiScale));
        int scrollbarW = Math.Max(8, (int)Math.Round(9 * dpiScale));
        int totalContentH = Math.Max(rowH, idle.Count * rowH + Math.Max(0, idle.Count - 1) * rowGap);

        int panelTop = !_idleBtnRect.IsEmpty ? (_idleBtnRect.Bottom + gap) : (margin + (int)Math.Round(42 * dpiScale));
        int bottomSafe = Math.Max(margin + (int)Math.Round(56 * dpiScale), (int)Math.Round(66 * dpiScale));
        int availDownH = Math.Max((int)Math.Round(150 * dpiScale), clientSize.Height - panelTop - bottomSafe);
        int panelH = Math.Min(availDownH, headerH + pad * 2 + totalContentH);
        int panelX = !_idleBtnRect.IsEmpty ? (_idleBtnRect.Right - panelW) : (clientSize.Width - margin - panelW);
        panelX = Math.Max(margin, Math.Min(clientSize.Width - margin - panelW, panelX));
        _panelRect = new Rectangle(panelX, panelTop, panelW, panelH);

        DrawParchmentPanelFrame(g, _panelRect, dpiScale);
        DrawPanelHeader(g, _panelRect, headerH, string.Format("IDLE TRIBE  ({0})", idle.Count), false, true, dpiScale);

        Rectangle viewRect = new Rectangle(_panelRect.Left + pad, _panelRect.Top + headerH + pad,
            _panelRect.Width - pad * 2, _panelRect.Height - headerH - pad * 2);
        _scrollAreaRect = viewRect;

        if (idle.Count == 0) {
            _maxScroll = 0;
            _scrollOffset = 0;
            using (var subBr = new SolidBrush(Color.FromArgb(62, 40, 14))) {
                g.DrawString("All adult tribe members are busy!", _rowTitleFont, subBr, viewRect, _centerFmt);
            }
            return;
        }

        bool needsScroll = totalContentH > viewRect.Height;
        _maxScroll = Math.Max(0, totalContentH - viewRect.Height);
        _scrollOffset = Math.Max(0, Math.Min(_maxScroll, _scrollOffset));

        int cardW = needsScroll ? (viewRect.Width - scrollbarW - (int)(5 * dpiScale)) : viewRect.Width;
        int portSz = rowH - (int)Math.Round(8 * dpiScale);

        Region prevClip = g.Clip;
        g.SetClip(viewRect, CombineMode.Intersect);

        int curY = viewRect.Top - _scrollOffset;
        for (int i = 0; i < idle.Count; i++) {
            VillagerEntry v = idle[i];
            Rectangle rr = new Rectangle(viewRect.Left, curY, cardW, rowH);
            if (rr.Bottom >= viewRect.Top && rr.Top <= viewRect.Bottom) {
                string key = "row:idle:" + v.UnitId;
                bool hov = (_hoveredKey == key);
                bool selected = (fInst.f_k__B == v.UnitId);
                DrawParchmentRowCard(g, rr, hov, selected, dpiScale);

                Rectangle pBox = new Rectangle(rr.X + (int)(5 * dpiScale), rr.Y + (rowH - portSz) / 2, portSz, portSz);
                DrawIconWell(g, pBox, dpiScale);
                Bitmap port = GetOrRequestUnitPortrait(fInst, v.UnitId);
                if (port != null) DrawFittedBitmap(g, port, pBox, 2);

                int tx = pBox.Right + (int)(9 * dpiScale);
                int barW = (int)(66 * dpiScale);
                int barH = Math.Max(7, (int)(8 * dpiScale));
                int nameW = Math.Max(60, rr.Right - tx - barW - (int)(12 * dpiScale));
                int titleW = nameW;

                // Show carried weapon or STONES badge when the idle villager is armed
                if (v.WeaponCode >= 0 && !string.IsNullOrEmpty(v.WeaponLabel)) {
                    Bitmap wBmp = GetWeaponIcon(v.WeaponCode);
                    int wIcoSz = wBmp != null ? Math.Max(12, (int)Math.Round(13 * dpiScale)) : 0;
                    int bH = Math.Max(15, (int)Math.Round(16 * dpiScale));
                    int txtMeas = (int)Math.Ceiling(g.MeasureString(v.WeaponLabel, _badgeFont).Width);
                    int maxBadgeW = Math.Max((int)Math.Round(54 * dpiScale), Math.Min((int)Math.Round(96 * dpiScale), nameW - (int)Math.Round(56 * dpiScale)));
                    int bW = Math.Min(maxBadgeW, Math.Max((int)Math.Round(46 * dpiScale), txtMeas + wIcoSz + (int)Math.Round((wBmp != null ? 11 : 8) * dpiScale)));
                    int bx = rr.Right - barW - (int)(12 * dpiScale) - bW;
                    int by = rr.Y + (int)(5 * dpiScale);
                    titleW = Math.Max(46, bx - tx - (int)(4 * dpiScale));

                    bool isStones = (v.WeaponCode == 1);
                    Color bBg = isStones ? Color.FromArgb(225, 76, 86, 98) : Color.FromArgb(225, 146, 52, 24);
                    Color bFg = isStones ? Color.FromArgb(255, 236, 244, 255) : Color.FromArgb(255, 255, 240, 174);
                    Rectangle bRect = new Rectangle(bx, by, bW, bH);
                    using (var wbBr = new SolidBrush(bBg))
                    using (var wbPen = new Pen(Color.FromArgb(220, 44, 26, 8), 1))
                    using (var wbTxtBr = new SolidBrush(bFg)) {
                        g.FillRectangle(wbBr, bRect);
                        g.DrawRectangle(wbPen, bRect);
                        int lblX = bRect.X + (int)Math.Round(3 * dpiScale);
                        if (wBmp != null) {
                            Rectangle icoR = new Rectangle(lblX, bRect.Y + (bRect.Height - wIcoSz) / 2, wIcoSz, wIcoSz);
                            DrawFittedBitmap(g, wBmp, icoR, 0);
                            lblX = icoR.Right + (int)Math.Round(2 * dpiScale);
                        }
                        int lblW = Math.Max(14, bRect.Right - lblX - (int)Math.Round(2 * dpiScale));
                        g.DrawString(v.WeaponLabel, _badgeFont, wbTxtBr, new RectangleF(lblX, bRect.Y, lblW, bRect.Height), _leftCenterFmt);
                    }
                }

                DrawOutlinedGoldText(g, v.Name, _rowTitleFont, new Rectangle(tx, rr.Y + (int)(5 * dpiScale), titleW, (int)(19 * dpiScale)), _leftCenterFmt, dpiScale);
                string role = !string.IsNullOrEmpty(v.RoleSubtitle) ? v.RoleSubtitle : (v.IsChief ? "Chief • Idle" : "Idle • Ready");
                using (var subBr = new SolidBrush(v.IsArmy ? Color.FromArgb(148, 28, 20) : Color.FromArgb(136, 56, 16))) {
                    g.DrawString(string.Format("{0}  •  Age {1}", role, v.Age), _rowSubFont, subBr,
                        new RectangleF(tx, rr.Y + (int)(23 * dpiScale), nameW, (int)(16 * dpiScale)), _leftCenterFmt);
                }

                float hpPct = Math.Max(0f, Math.Min(1f, (float)v.Hp / Math.Max(1, v.MaxHp)));
                Rectangle barR = new Rectangle(rr.Right - barW - (int)(8 * dpiScale), rr.Y + (int)(12 * dpiScale), barW, barH);
                using (var bgBr = new SolidBrush(Color.FromArgb(52, 34, 16)))
                using (var fillBr = new SolidBrush(hpPct > 0.55f ? Color.FromArgb(88, 198, 52) : (hpPct > 0.25f ? Color.FromArgb(230, 176, 36) : Color.FromArgb(215, 58, 38))))
                using (var bPen = new Pen(Color.FromArgb(220, 32, 20, 8), 1)) {
                    g.FillRectangle(bgBr, barR);
                    int fw = Math.Max(1, (int)Math.Round(barR.Width * hpPct));
                    g.FillRectangle(fillBr, barR.X, barR.Y, fw, barR.Height);
                    g.DrawRectangle(bPen, barR);
                }
                using (var hpBr = new SolidBrush(Color.FromArgb(62, 40, 14))) {
                    g.DrawString(string.Format("HP {0}/{1}", v.Hp, v.MaxHp), _badgeFont, hpBr,
                        new RectangleF(barR.X, barR.Bottom + 2, barR.Width, (int)(15 * dpiScale)), _centerFmt);
                }

                string idlePrefix = v.IsArmy ? "Idle Warrior" : "Idle Villager";
                string tipSub = (v.WeaponCode >= 0 && !string.IsNullOrEmpty(v.WeaponLabel))
                    ? string.Format("{0}  •  Carrying: {1}  •  HP {2}/{3}", idlePrefix, v.WeaponLabel, v.Hp, v.MaxHp)
                    : string.Format("{0}  •  HP {1}/{2}", idlePrefix, v.Hp, v.MaxHp);

                Rectangle hitClamped = Rectangle.Intersect(rr, viewRect);
                if (!hitClamped.IsEmpty) {
                    _rowHits.Add(new MenuRowHit {
                        Key = key,
                        Rect = hitClamped,
                        ActionCode = v.UnitId,
                        Tooltip = new HoverTooltipInfo {
                            Key = "tip:idle:" + v.UnitId,
                            Title = v.Name,
                            Subtitle = tipSub,
                            Body = "Click to select this idle tribe member and jump the camera directly to them."
                        }
                    });
                }
            }
            curY += rowH + rowGap;
        }

        g.Clip = prevClip;

        if (needsScroll) {
            DrawParchmentScrollbar(g, new Rectangle(viewRect.Right - scrollbarW, viewRect.Top, scrollbarW, viewRect.Height),
                _scrollOffset, _maxScroll, viewRect.Height, totalContentH, dpiScale);
        }
    }

    private void DrawTribeActionsPanel(Graphics g, f fInst, float dpiScale, int margin, int gap, int headerH, int pad, int maxPanelH) {
        var actions = new List<int>();
        if (fInst.f_q__B != 3) actions.Add(10); // BUILD
        bool callToArmsActive = _hasGameThreadTribeState ? _liveCallToArms : (fInst.f_N__Z != 0);
        bool formUpActive = _hasGameThreadTribeState ? _liveFormUp : (fInst.f_L__Z != 0);
        actions.Add(callToArmsActive ? 15 : 12); // BACK TO WORK / CALL TO ARMS
        if (!callToArmsActive) actions.Add(formUpActive ? 14 : 11); // DISMISS / FORM UP
        actions.Add(13); // VILLAGERS
        actions.Add(113); // ARMY ROSTER
        int infoCode = 23 + Math.Max(0, Math.Min(2, (int)fInst.f_aq__B));
        actions.Add(infoCode); // INFO DISPLAY

        int panelW = Math.Max(_tribeBtnRect.Width + (int)(62 * dpiScale), (int)Math.Round(256 * dpiScale));
        int rowH = Math.Max(42, (int)Math.Round(46 * dpiScale));
        int rowGap = Math.Max(4, (int)Math.Round(5 * dpiScale));
        int contentH = actions.Count * rowH + Math.Max(0, actions.Count - 1) * rowGap;
        int panelH = Math.Min(maxPanelH, headerH + pad * 2 + contentH);

        _panelRect = new Rectangle(margin, _tribeBtnRect.Top - gap - panelH, panelW, panelH);
        DrawParchmentPanelFrame(g, _panelRect, dpiScale);
        DrawPanelHeader(g, _panelRect, headerH, "TRIBE ACTIONS", false, true, dpiScale);

        int livingCount = CountLivingVillagers(fInst);
        int armyCount = ArmyVisuals.CountArmySoldiers(fInst);
        int curY = _panelRect.Top + headerH + pad;
        int rowW = _panelRect.Width - pad * 2;
        int iconWellSz = rowH - (int)Math.Round(8 * dpiScale);

        for (int i = 0; i < actions.Count; i++) {
            int code = actions[i];
            string title, sub;
            HoverTooltipInfo tip;
            GetCommandLabels(code, out title, out sub, out tip);

            Rectangle rr = new Rectangle(_panelRect.Left + pad, curY, rowW, rowH);
            string key = "row:act:" + code;
            bool hov = (_hoveredKey == key);
            DrawParchmentRowCard(g, rr, hov, false, dpiScale);

            // Icon well on left
            Rectangle iconBox = new Rectangle(rr.X + (int)(5 * dpiScale), rr.Y + (rowH - iconWellSz) / 2, iconWellSz, iconWellSz);
            DrawIconWell(g, iconBox, dpiScale);
            DrawFittedBitmap(g, GetActionIcon(code == 113 ? 12 : code), iconBox, 3);

            // Chevron / badge on right
            int rightReserve = (int)(12 * dpiScale);
            bool hasSubmenu = (code == 10 || code == 13 || code == 113);
            if (code == 13) {
                string badge = livingCount.ToString();
                DrawPillBadge(g, badge, rr.Right - (int)(46 * dpiScale), rr.Y + (rowH - (int)(18 * dpiScale)) / 2, (int)(26 * dpiScale), (int)(18 * dpiScale), Color.FromArgb(110, 74, 24), Color.FromArgb(255, 232, 128), dpiScale);
                rightReserve = (int)(52 * dpiScale);
            } else if (code == 113) {
                string badge = armyCount.ToString();
                Color bgCol = armyCount > 0 ? Color.FromArgb(172, 34, 24) : Color.FromArgb(98, 72, 36);
                Color fgCol = armyCount > 0 ? Color.FromArgb(255, 236, 120) : Color.FromArgb(224, 212, 176);
                DrawPillBadge(g, badge, rr.Right - (int)(46 * dpiScale), rr.Y + (rowH - (int)(18 * dpiScale)) / 2, (int)(26 * dpiScale), (int)(18 * dpiScale), bgCol, fgCol, dpiScale);
                rightReserve = (int)(52 * dpiScale);
            } else if (code >= 23 && code <= 25) {
                string modeLabel = code == 23 ? "ALL" : (code == 24 ? "SEL" : "OFF");
                Color bgC = code == 25 ? Color.FromArgb(120, 62, 42) : Color.FromArgb(62, 108, 48);
                DrawPillBadge(g, modeLabel, rr.Right - (int)(46 * dpiScale), rr.Y + (rowH - (int)(18 * dpiScale)) / 2, (int)(38 * dpiScale), (int)(18 * dpiScale), bgC, Color.FromArgb(255, 246, 200), dpiScale);
                rightReserve = (int)(52 * dpiScale);
            } else if (hasSubmenu) {
                rightReserve = (int)(24 * dpiScale);
            }

            if (hasSubmenu) {
                Rectangle chevR = new Rectangle(rr.Right - (int)(20 * dpiScale), rr.Y, (int)(16 * dpiScale), rr.Height);
                DrawOutlinedGoldText(g, "▸", _headerFont, chevR, _centerFmt, dpiScale);
            }

            int textX = iconBox.Right + (int)(9 * dpiScale);
            int textW = Math.Max(40, rr.Right - textX - rightReserve);
            DrawOutlinedGoldText(g, title, _rowTitleFont, new Rectangle(textX, rr.Y + (int)(5 * dpiScale), textW, (int)(19 * dpiScale)), _leftCenterFmt, dpiScale);
            using (var subBr = new SolidBrush(Color.FromArgb(62, 40, 14))) {
                g.DrawString(sub, _rowSubFont, subBr, new RectangleF(textX, rr.Y + (int)(23 * dpiScale), textW, (int)(17 * dpiScale)), _leftCenterFmt);
            }

            _rowHits.Add(new MenuRowHit { Key = key, Rect = rr, ActionCode = code, Tooltip = tip });
            curY += rowH + rowGap;
        }
        _maxScroll = 0;
        _scrollOffset = 0;
    }

    private void DrawBuildCatalogPanel(Graphics g, f fInst, float dpiScale, int margin, int gap, int headerH, int pad, int maxPanelH) {
        List<BuildingEntry> buildings = GetUnlockedBuildings(fInst);
        int panelW = (int)Math.Round(360 * dpiScale);
        int rowGap = Math.Max(5, (int)Math.Round(6 * dpiScale));
        int thumbSz = Math.Max(48, (int)Math.Round(52 * dpiScale));
        int scrollbarW = Math.Max(8, (int)Math.Round(9 * dpiScale));

        // Pre-measure every row height so ZERO description text is ever clipped!
        int innerPad = Math.Max(6, (int)Math.Round(7 * dpiScale));
        int descAvailW = panelW - pad * 2 - scrollbarW - (int)(6 * dpiScale) - thumbSz - innerPad * 3;
        int[] rowHeights = new int[buildings.Count];
        int totalContentH = 0;
        for (int i = 0; i < buildings.Count; i++) {
            SizeF descSz = g.MeasureString(buildings[i].Description, _rowSubFont, Math.Max(80, descAvailW));
            int textBlockH = (int)Math.Ceiling(22 * dpiScale + descSz.Height + 6 * dpiScale);
            int h = Math.Max(thumbSz + innerPad * 2, textBlockH + innerPad * 2);
            rowHeights[i] = h;
            totalContentH += h + (i > 0 ? rowGap : 0);
        }

        int panelH = Math.Min(maxPanelH, headerH + pad * 2 + Math.Max(rowGap + thumbSz, totalContentH));
        _panelRect = new Rectangle(margin, _tribeBtnRect.Top - gap - panelH, panelW, panelH);

        DrawParchmentPanelFrame(g, _panelRect, dpiScale);
        string headerTitle = string.Format("BUILD  ({0})  •  {1}/30", buildings.Count, CountPlayerBuildings(fInst));
        DrawPanelHeader(g, _panelRect, headerH, headerTitle, true, true, dpiScale);

        Rectangle viewRect = new Rectangle(_panelRect.Left + pad, _panelRect.Top + headerH + pad,
            _panelRect.Width - pad * 2, _panelRect.Height - headerH - pad * 2);
        _scrollAreaRect = viewRect;

        bool needsScroll = totalContentH > viewRect.Height;
        _maxScroll = Math.Max(0, totalContentH - viewRect.Height);
        _scrollOffset = Math.Max(0, Math.Min(_maxScroll, _scrollOffset));

        int cardW = needsScroll ? (viewRect.Width - scrollbarW - (int)(5 * dpiScale)) : viewRect.Width;

        Region prevClip = g.Clip;
        g.SetClip(viewRect, CombineMode.Intersect);

        int curY = viewRect.Top - _scrollOffset;
        for (int i = 0; i < buildings.Count; i++) {
            BuildingEntry b = buildings[i];
            int rh = rowHeights[i];
            Rectangle rr = new Rectangle(viewRect.Left, curY, cardW, rh);

            if (rr.Bottom >= viewRect.Top && rr.Top <= viewRect.Bottom) {
                string key = "row:bld:" + b.BuildingType;
                bool hov = (_hoveredKey == key);
                DrawParchmentRowCard(g, rr, hov, false, dpiScale);

                // Authentic HD building thumbnail in a carved meadow-parchment portrait well
                Rectangle thumbBox = new Rectangle(rr.X + innerPad, rr.Y + (rh - thumbSz) / 2, thumbSz, thumbSz);
                DrawBuildingThumbWell(g, thumbBox, dpiScale);
                DrawFittedBitmap(g, GetBuildingThumb(b.BuildingType), thumbBox, 3);

                // Title on top-left of text area
                int tx = thumbBox.Right + (int)(9 * dpiScale);
                int costStripW = MeasureBuildingCostWidth(g, b, dpiScale);
                int titleW = Math.Max(60, rr.Right - tx - costStripW - innerPad);

                DrawOutlinedGoldText(g, b.Name, _rowTitleFont, new Rectangle(tx, rr.Y + innerPad - 1, titleW, (int)(20 * dpiScale)), _leftCenterFmt, dpiScale);

                // Live Wood / Stone / Bone cost pills on top-right of card
                DrawBuildingCosts(g, b, rr.Right - innerPad, rr.Y + innerPad, fInst, dpiScale);

                // Clean wrapped description below title
                int descY = rr.Y + innerPad + (int)(21 * dpiScale);
                RectangleF descRect = new RectangleF(tx, descY, rr.Right - tx - innerPad, rh - (descY - rr.Y) - innerPad + 2);
                using (var descBr = new SolidBrush(Color.FromArgb(46, 30, 11))) {
                    g.DrawString(b.Description, _rowSubFont, descBr, descRect);
                }

                Rectangle hitClamped = Rectangle.Intersect(rr, viewRect);
                if (!hitClamped.IsEmpty) {
                    _rowHits.Add(new MenuRowHit {
                        Key = key,
                        Rect = hitClamped,
                        ActionCode = b.BuildingType,
                        ExtraId = b.PlacementId,
                        Tooltip = new HoverTooltipInfo {
                            Key = "tip:bld:" + b.BuildingType,
                            Title = b.Name,
                            Subtitle = b.CanAfford ? "Resources Ready  •  Click to Place" : "Resources Low  •  Click to Place Blueprint",
                            Body = b.Description
                        }
                    });
                }
            }
            curY += rh + rowGap;
        }

        g.Clip = prevClip;

        if (needsScroll) {
            DrawParchmentScrollbar(g, new Rectangle(viewRect.Right - scrollbarW, viewRect.Top, scrollbarW, viewRect.Height),
                _scrollOffset, _maxScroll, viewRect.Height, totalContentH, dpiScale);
        }
    }

    private void DrawVillagerRosterPanel(Graphics g, f fInst, float dpiScale, int margin, int gap, int headerH, int pad, int maxPanelH) {
        List<VillagerEntry> villagers = GetLivingVillagers(fInst);
        int panelW = (int)Math.Round(310 * dpiScale);
        int rowH = Math.Max(44, (int)Math.Round(46 * dpiScale));
        int rowGap = Math.Max(4, (int)Math.Round(5 * dpiScale));
        int scrollbarW = Math.Max(8, (int)Math.Round(9 * dpiScale));
        int totalContentH = villagers.Count * rowH + Math.Max(0, villagers.Count - 1) * rowGap;

        int panelH = Math.Min(maxPanelH, headerH + pad * 2 + Math.Max(rowH, totalContentH));
        _panelRect = new Rectangle(margin, _tribeBtnRect.Top - gap - panelH, panelW, panelH);

        DrawParchmentPanelFrame(g, _panelRect, dpiScale);
        DrawPanelHeader(g, _panelRect, headerH, string.Format("VILLAGERS  ({0})", villagers.Count), true, true, dpiScale);

        Rectangle viewRect = new Rectangle(_panelRect.Left + pad, _panelRect.Top + headerH + pad,
            _panelRect.Width - pad * 2, _panelRect.Height - headerH - pad * 2);
        _scrollAreaRect = viewRect;

        bool needsScroll = totalContentH > viewRect.Height;
        _maxScroll = Math.Max(0, totalContentH - viewRect.Height);
        _scrollOffset = Math.Max(0, Math.Min(_maxScroll, _scrollOffset));

        int cardW = needsScroll ? (viewRect.Width - scrollbarW - (int)(5 * dpiScale)) : viewRect.Width;
        int portSz = rowH - (int)Math.Round(8 * dpiScale);

        Region prevClip = g.Clip;
        g.SetClip(viewRect, CombineMode.Intersect);

        int curY = viewRect.Top - _scrollOffset;
        for (int i = 0; i < villagers.Count; i++) {
            VillagerEntry v = villagers[i];
            Rectangle rr = new Rectangle(viewRect.Left, curY, cardW, rowH);
            if (rr.Bottom >= viewRect.Top && rr.Top <= viewRect.Bottom) {
                string key = "row:unit:" + v.UnitId;
                bool hov = (_hoveredKey == key);
                bool selected = (fInst.f_k__B == v.UnitId);
                DrawParchmentRowCard(g, rr, hov, selected, dpiScale);

                Rectangle pBox = new Rectangle(rr.X + (int)(5 * dpiScale), rr.Y + (rowH - portSz) / 2, portSz, portSz);
                DrawIconWell(g, pBox, dpiScale);
                Bitmap port = GetOrRequestUnitPortrait(fInst, v.UnitId);
                if (port != null) DrawFittedBitmap(g, port, pBox, 2);

                int tx = pBox.Right + (int)(9 * dpiScale);
                int barW = (int)(66 * dpiScale);
                int barH = Math.Max(7, (int)(8 * dpiScale));
                int nameW = Math.Max(60, rr.Right - tx - barW - (int)(12 * dpiScale));

                int titleW = nameW;
                if (v.IsArmy || v.IsTraining) {
                    int bW = (int)(44 * dpiScale);
                    int bH = Math.Max(14, (int)(15 * dpiScale));
                    int bx = rr.Right - barW - (int)(12 * dpiScale) - bW;
                    titleW = Math.Max(46, bx - tx - (int)(4 * dpiScale));
                    string bText = v.IsArmy ? (v.IsEliteArmy ? "ELITE" : "ARMY") : "TRAIN";
                    Color bBg = v.IsArmy
                        ? (v.IsEliteArmy ? Color.FromArgb(182, 42, 18) : Color.FromArgb(156, 30, 24))
                        : Color.FromArgb(172, 114, 18);
                    Color bFg = Color.FromArgb(255, 244, 176);
                    DrawPillBadge(g, bText, bx, rr.Y + (int)(6 * dpiScale), bW, bH, bBg, bFg, dpiScale);
                }

                DrawOutlinedGoldText(g, v.Name, _rowTitleFont, new Rectangle(tx, rr.Y + (int)(5 * dpiScale), titleW, (int)(19 * dpiScale)), _leftCenterFmt, dpiScale);
                string role = string.IsNullOrEmpty(v.RoleSubtitle)
                    ? (v.IsChief ? "Tribe Chief" : (v.IsChild ? "Child" : "Villager"))
                    : v.RoleSubtitle;
                Color subColor = v.IsArmy ? Color.FromArgb(148, 28, 20) : (v.IsTraining ? Color.FromArgb(144, 82, 12) : Color.FromArgb(62, 40, 14));
                using (var subBr = new SolidBrush(subColor)) {
                    g.DrawString(string.Format("{0}  •  Age {1}", role, v.Age), _rowSubFont, subBr,
                        new RectangleF(tx, rr.Y + (int)(23 * dpiScale), nameW, (int)(16 * dpiScale)), _leftCenterFmt);
                }

                // Mini HP bar on right
                float hpPct = Math.Max(0f, Math.Min(1f, (float)v.Hp / Math.Max(1, v.MaxHp)));
                Rectangle barR = new Rectangle(rr.Right - barW - (int)(8 * dpiScale), rr.Y + (int)(12 * dpiScale), barW, barH);
                using (var bgBr = new SolidBrush(Color.FromArgb(52, 34, 16)))
                using (var fillBr = new SolidBrush(hpPct > 0.55f ? Color.FromArgb(88, 198, 52) : (hpPct > 0.25f ? Color.FromArgb(230, 176, 36) : Color.FromArgb(215, 58, 38))))
                using (var pen = new Pen(Color.FromArgb(36, 22, 8), 1)) {
                    g.FillRectangle(bgBr, barR);
                    int fw = (int)Math.Round(barR.Width * hpPct);
                    if (fw > 0) g.FillRectangle(fillBr, barR.X, barR.Y, fw, barR.Height);
                    g.DrawRectangle(pen, barR);
                }
                using (var hpBr = new SolidBrush(Color.FromArgb(54, 34, 12))) {
                    g.DrawString(string.Format("{0}/{1}", v.Hp, v.MaxHp), _rowSubFont, hpBr,
                        new Rectangle(barR.X, barR.Bottom + 1, barR.Width, (int)(15 * dpiScale)), _centerFmt);
                }

                Rectangle hitClamped = Rectangle.Intersect(rr, viewRect);
                if (!hitClamped.IsEmpty) {
                    _rowHits.Add(new MenuRowHit {
                        Key = key,
                        Rect = hitClamped,
                        ActionCode = v.UnitId,
                        Tooltip = new HoverTooltipInfo {
                            Key = "tip:u:" + v.UnitId,
                            Title = v.Name,
                            Subtitle = string.Format("{0}  |  Age {1}  |  HP {2}/{3}", role, v.Age, v.Hp, v.MaxHp),
                            Body = "Click to center the camera on this tribe member and select them."
                        }
                    });
                }
            }
            curY += rowH + rowGap;
        }

        g.Clip = prevClip;

        if (needsScroll) {
            DrawParchmentScrollbar(g, new Rectangle(viewRect.Right - scrollbarW, viewRect.Top, scrollbarW, viewRect.Height),
                _scrollOffset, _maxScroll, viewRect.Height, totalContentH, dpiScale);
        }
    }

    private void DrawBuildingContextPanel(Graphics g, f fInst, float dpiScale, int margin, int gap, int headerH, int pad, int maxPanelH) {
        int bIdx = fInst.f_q__I;
        int bType = (fInst.f_e__Arr_B != null && bIdx > 0 && 8749 + bIdx < fInst.f_e__Arr_B.Length)
            ? (fInst.f_e__Arr_B[8749 + bIdx] & 0xFF) : 0;
        int bLvl = (fInst.f_e__Arr_B != null && bIdx > 0 && 9115 + bIdx < fInst.f_e__Arr_B.Length)
            ? Math.Max(1, fInst.f_e__Arr_B[9115 + bIdx] & 0xFF) : 1;
        string headerTitle = string.Format("{0}  LVL {1}", _tooltips.GetBuildingName(bType), bLvl);

        // Special Demolish Confirmation dialog (f_w__B == 4 && f_Y__I == 3)
        if (fInst.f_w__B == 4 && fInst.f_Y__I == 3) {
            int pw = (int)Math.Round(290 * dpiScale);
            int ph = headerH + (int)Math.Round(96 * dpiScale);
            _panelRect = new Rectangle(margin, _tribeBtnRect.Top - gap - ph, pw, ph);
            DrawParchmentPanelFrame(g, _panelRect, dpiScale);
            DrawPanelHeader(g, _panelRect, headerH, "DEMOLISH " + _tooltips.GetBuildingName(bType) + "?", false, true, dpiScale);

            using (var br = new SolidBrush(Color.FromArgb(46, 28, 10))) {
                g.DrawString("Tear down this structure permanently?", _rowTitleFont, br,
                    new Rectangle(_panelRect.Left + pad, _panelRect.Top + headerH + pad, _panelRect.Width - pad * 2, (int)(24 * dpiScale)), _centerFmt);
            }

            int btnW = (_panelRect.Width - pad * 3) / 2;
            int btnH = Math.Max(30, (int)Math.Round(32 * dpiScale));
            int btnY = _panelRect.Bottom - btnH - pad;
            _confirmYesRect = new Rectangle(_panelRect.Left + pad, btnY, btnW, btnH);
            _confirmNoRect = new Rectangle(_confirmYesRect.Right + pad, btnY, btnW, btnH);

            DrawActionPillButton(g, _confirmYesRect, "✓ DEMOLISH", _hoveredKey == "ctx:yes", Color.FromArgb(148, 46, 32), dpiScale);
            DrawActionPillButton(g, _confirmNoRect, "✕ CANCEL", _hoveredKey == "ctx:no", Color.FromArgb(78, 62, 34), dpiScale);
            return;
        }

        List<ContextItem> items = GetSelectedBuildingContextItems(fInst);
        int panelW = (int)Math.Round(318 * dpiScale);
        int rowH = Math.Max(42, (int)Math.Round(44 * dpiScale));
        int rowGap = Math.Max(4, (int)Math.Round(5 * dpiScale));
        int scrollbarW = Math.Max(8, (int)Math.Round(9 * dpiScale));
        int totalContentH = items.Count * rowH + Math.Max(0, items.Count - 1) * rowGap;

        int panelH = Math.Min(maxPanelH, headerH + pad * 2 + Math.Max(rowH, totalContentH));
        _panelRect = new Rectangle(margin, _tribeBtnRect.Top - gap - panelH, panelW, panelH);

        DrawParchmentPanelFrame(g, _panelRect, dpiScale);
        DrawPanelHeader(g, _panelRect, headerH, headerTitle, false, true, dpiScale);

        Rectangle viewRect = new Rectangle(_panelRect.Left + pad, _panelRect.Top + headerH + pad,
            _panelRect.Width - pad * 2, _panelRect.Height - headerH - pad * 2);
        _scrollAreaRect = viewRect;

        bool needsScroll = totalContentH > viewRect.Height;
        _maxScroll = Math.Max(0, totalContentH - viewRect.Height);
        _scrollOffset = Math.Max(0, Math.Min(_maxScroll, _scrollOffset));

        int cardW = needsScroll ? (viewRect.Width - scrollbarW - (int)(5 * dpiScale)) : viewRect.Width;
        int iconSz = rowH - (int)Math.Round(8 * dpiScale);

        Region prevClip = g.Clip;
        g.SetClip(viewRect, CombineMode.Intersect);

        int curY = viewRect.Top - _scrollOffset;
        for (int i = 0; i < items.Count; i++) {
            ContextItem it = items[i];
            Rectangle rr = new Rectangle(viewRect.Left, curY, cardW, rowH);
            if (rr.Bottom >= viewRect.Top && rr.Top <= viewRect.Bottom) {
                string key = "row:ctx:" + it.StripIndex;
                bool hov = (_hoveredKey == key || _hoveredKey == (key + ":minus") || _hoveredKey == (key + ":plus"));
                DrawParchmentRowCard(g, rr, hov, it.Selected, dpiScale);

                Rectangle iBox = new Rectangle(rr.X + (int)(5 * dpiScale), rr.Y + (rowH - iconSz) / 2, iconSz, iconSz);
                DrawIconWell(g, iBox, dpiScale);
                Bitmap ico = it.Code < 0
                    ? GetOrRequestUnitPortrait(fInst, -it.Code)
                    : (it.Code <= 8 ? GetWeaponIcon(it.Code)
                        : (it.Code == RallySetActionCode ? GetActionIcon(11)
                            : (it.Code == RallyClearActionCode ? GetActionIcon(14) : GetActionIcon(it.Code))));
                if (ico != null) DrawFittedBitmap(g, ico, iBox, 3);

                Rectangle minusR = Rectangle.Empty;
                Rectangle plusR = Rectangle.Empty;
                int rightReserve = (int)(8 * dpiScale);

                if (it.AdjustableQty) {
                    int btnSz = Math.Max(22, (int)Math.Round(24 * dpiScale));
                    int qtyW = (int)Math.Round(24 * dpiScale);
                    int cy = rr.Y + (rowH - btnSz) / 2;
                    plusR = new Rectangle(rr.Right - btnSz - (int)(6 * dpiScale), cy, btnSz, btnSz);
                    minusR = new Rectangle(plusR.Left - qtyW - btnSz, cy, btnSz, btnSz);
                    DrawActionPillButton(g, minusR, "−", _hoveredKey == (key + ":minus"), Color.FromArgb(102, 72, 34), dpiScale);
                    DrawOutlinedGoldText(g, it.Count.ToString(), _rowTitleFont, new Rectangle(minusR.Right, cy, qtyW, btnSz), _centerFmt, dpiScale);
                    DrawActionPillButton(g, plusR, "+", _hoveredKey == (key + ":plus"), Color.FromArgb(68, 108, 44), dpiScale);
                    rightReserve = (rr.Right - minusR.Left) + (int)(8 * dpiScale);
                }

                int tx = iBox.Right + (int)(9 * dpiScale);
                int tw = Math.Max(50, rr.Right - tx - rightReserve);
                DrawOutlinedGoldText(g, it.Title, _rowTitleFont, new Rectangle(tx, rr.Y + (int)(4 * dpiScale), tw, (int)(19 * dpiScale)), _leftCenterFmt, dpiScale);
                using (var subBr = new SolidBrush(Color.FromArgb(58, 38, 12))) {
                    g.DrawString(it.Subtitle, _rowSubFont, subBr, new RectangleF(tx, rr.Y + (int)(22 * dpiScale), tw, (int)(16 * dpiScale)), _leftCenterFmt);
                }

                Rectangle hitClamped = Rectangle.Intersect(rr, viewRect);
                if (!hitClamped.IsEmpty) {
                    _rowHits.Add(new MenuRowHit {
                        Key = key,
                        Rect = hitClamped,
                        MinusRect = minusR.IsEmpty ? Rectangle.Empty : Rectangle.Intersect(minusR, viewRect),
                        PlusRect = plusR.IsEmpty ? Rectangle.Empty : Rectangle.Intersect(plusR, viewRect),
                        ActionCode = it.Code,
                        StripIndex = it.StripIndex,
                        Tooltip = it.Tooltip
                    });
                }
            }
            curY += rowH + rowGap;
        }

        g.Clip = prevClip;

        if (needsScroll) {
            DrawParchmentScrollbar(g, new Rectangle(viewRect.Right - scrollbarW, viewRect.Top, scrollbarW, viewRect.Height),
                _scrollOffset, _maxScroll, viewRect.Height, totalContentH, dpiScale);
        }
    }

    private void DrawArmyRosterPanel(Graphics g, f fInst, float dpiScale, int margin, int gap, int headerH, int pad, int maxPanelH) {
        List<VillagerEntry> soldiers = GetArmyVillagers(fInst);
        int panelW = (int)Math.Round(320 * dpiScale);
        int rowH = Math.Max(44, (int)Math.Round(46 * dpiScale));
        int rowGap = Math.Max(4, (int)Math.Round(5 * dpiScale));
        int scrollbarW = Math.Max(8, (int)Math.Round(9 * dpiScale));
        int totalContentH = Math.Max(rowH, soldiers.Count * rowH + Math.Max(0, soldiers.Count - 1) * rowGap);

        int panelH = Math.Min(maxPanelH, headerH + pad * 2 + totalContentH);
        _panelRect = new Rectangle(margin, _tribeBtnRect.Top - gap - panelH, panelW, panelH);

        DrawParchmentPanelFrame(g, _panelRect, dpiScale);
        DrawPanelHeader(g, _panelRect, headerH, string.Format("ARMY  ({0})", soldiers.Count), true, true, dpiScale);

        Rectangle viewRect = new Rectangle(_panelRect.Left + pad, _panelRect.Top + headerH + pad,
            _panelRect.Width - pad * 2, _panelRect.Height - headerH - pad * 2);
        _scrollAreaRect = viewRect;

        if (soldiers.Count == 0) {
            _maxScroll = 0;
            _scrollOffset = 0;
            using (var subBr = new SolidBrush(Color.FromArgb(62, 40, 14))) {
                g.DrawString("No fully trained Army soldiers yet.\nTrain armed villagers in a Gym or Range!", _rowSubFont, subBr, viewRect, _centerFmt);
            }
            return;
        }

        bool needsScroll = totalContentH > viewRect.Height;
        _maxScroll = Math.Max(0, totalContentH - viewRect.Height);
        _scrollOffset = Math.Max(0, Math.Min(_maxScroll, _scrollOffset));

        int cardW = needsScroll ? (viewRect.Width - scrollbarW - (int)(5 * dpiScale)) : viewRect.Width;
        int portSz = rowH - (int)Math.Round(8 * dpiScale);

        Region prevClip = g.Clip;
        g.SetClip(viewRect, CombineMode.Intersect);

        int curY = viewRect.Top - _scrollOffset;
        for (int i = 0; i < soldiers.Count; i++) {
            VillagerEntry v = soldiers[i];
            Rectangle rr = new Rectangle(viewRect.Left, curY, cardW, rowH);
            if (rr.Bottom >= viewRect.Top && rr.Top <= viewRect.Bottom) {
                string key = "row:army:" + v.UnitId;
                bool hov = (_hoveredKey == key);
                bool selected = (fInst.f_k__B == v.UnitId);
                DrawParchmentRowCard(g, rr, hov, selected, dpiScale);

                Rectangle pBox = new Rectangle(rr.X + (int)(5 * dpiScale), rr.Y + (rowH - portSz) / 2, portSz, portSz);
                DrawIconWell(g, pBox, dpiScale);
                Bitmap port = GetOrRequestUnitPortrait(fInst, v.UnitId);
                if (port != null) DrawFittedBitmap(g, port, pBox, 2);

                int tx = pBox.Right + (int)(9 * dpiScale);
                int barW = (int)(66 * dpiScale);
                int barH = Math.Max(7, (int)(8 * dpiScale));
                int nameW = Math.Max(60, rr.Right - tx - barW - (int)(12 * dpiScale));
                int bW = (int)(46 * dpiScale);
                int bH = Math.Max(14, (int)(15 * dpiScale));
                int bx = rr.Right - barW - (int)(12 * dpiScale) - bW;
                int titleW = Math.Max(46, bx - tx - (int)(4 * dpiScale));

                DrawOutlinedGoldText(g, v.Name, _rowTitleFont, new Rectangle(tx, rr.Y + (int)(5 * dpiScale), titleW, (int)(19 * dpiScale)), _leftCenterFmt, dpiScale);
                DrawPillBadge(g, v.IsEliteArmy ? "ELITE" : "ARMY", bx, rr.Y + (int)(6 * dpiScale), bW, bH,
                    v.IsEliteArmy ? Color.FromArgb(182, 42, 18) : Color.FromArgb(156, 30, 24), Color.FromArgb(255, 244, 176), dpiScale);

                using (var subBr = new SolidBrush(Color.FromArgb(142, 26, 18))) {
                    g.DrawString(string.Format("{0}  •  Age {1}", v.RoleSubtitle, v.Age), _rowSubFont, subBr,
                        new RectangleF(tx, rr.Y + (int)(23 * dpiScale), nameW, (int)(16 * dpiScale)), _leftCenterFmt);
                }

                float hpPct = Math.Max(0f, Math.Min(1f, (float)v.Hp / Math.Max(1, v.MaxHp)));
                Rectangle barR = new Rectangle(rr.Right - barW - (int)(8 * dpiScale), rr.Y + (int)(12 * dpiScale), barW, barH);
                using (var bgBr = new SolidBrush(Color.FromArgb(52, 34, 16)))
                using (var fillBr = new SolidBrush(hpPct > 0.55f ? Color.FromArgb(88, 198, 52) : (hpPct > 0.25f ? Color.FromArgb(230, 176, 36) : Color.FromArgb(215, 58, 38))))
                using (var pen = new Pen(Color.FromArgb(36, 22, 8), 1)) {
                    g.FillRectangle(bgBr, barR);
                    int fw = (int)Math.Round(barR.Width * hpPct);
                    if (fw > 0) g.FillRectangle(fillBr, barR.X, barR.Y, fw, barR.Height);
                    g.DrawRectangle(pen, barR);
                }
                using (var hpBr = new SolidBrush(Color.FromArgb(54, 34, 12))) {
                    g.DrawString(string.Format("{0}/{1}", v.Hp, v.MaxHp), _rowSubFont, hpBr,
                        new Rectangle(barR.X, barR.Bottom + 1, barR.Width, (int)(15 * dpiScale)), _centerFmt);
                }

                Rectangle hitClamped = Rectangle.Intersect(rr, viewRect);
                if (!hitClamped.IsEmpty) {
                    _rowHits.Add(new MenuRowHit {
                        Key = key,
                        Rect = hitClamped,
                        ActionCode = v.UnitId,
                        Tooltip = new HoverTooltipInfo {
                            Key = "tip:army:" + v.UnitId,
                            Title = v.Name,
                            Subtitle = string.Format("Army • {0}  •  HP {1}/{2}", v.RoleSubtitle, v.Hp, v.MaxHp),
                            Body = "Click to center the camera on this trained soldier and highlight them."
                        }
                    });
                }
            }
            curY += rowH + rowGap;
        }

        g.Clip = prevClip;

        if (needsScroll) {
            DrawParchmentScrollbar(g, new Rectangle(viewRect.Right - scrollbarW, viewRect.Top, scrollbarW, viewRect.Height),
                _scrollOffset, _maxScroll, viewRect.Height, totalContentH, dpiScale);
        }
    }

    private void DrawChooseChiefPanel(Graphics g, Size clientSize, f fInst, float dpiScale, int headerH, int pad) {
        List<VillagerEntry> candidates = GetAdultChiefCandidates(fInst);
        int panelW = Math.Min(clientSize.Width - (int)Math.Round(32 * dpiScale), (int)Math.Round(430 * dpiScale));
        int bannerH = Math.Max(36, (int)Math.Round(40 * dpiScale));
        int rowH = Math.Max(46, (int)Math.Round(50 * dpiScale));
        int rowGap = Math.Max(5, (int)Math.Round(6 * dpiScale));
        int scrollbarW = Math.Max(8, (int)Math.Round(9 * dpiScale));
        int maxH = Math.Max((int)Math.Round(240 * dpiScale), (int)Math.Round(clientSize.Height * 0.74));
        int totalContentH = Math.Max(rowH, candidates.Count * rowH + Math.Max(0, candidates.Count - 1) * rowGap);
        int panelH = Math.Min(maxH, headerH + bannerH + pad * 3 + totalContentH);

        int px = (clientSize.Width - panelW) / 2;
        int py = Math.Max((int)Math.Round(18 * dpiScale), (clientSize.Height - panelH) / 2);
        _panelRect = new Rectangle(px, py, panelW, panelH);

        DrawParchmentPanelFrame(g, _panelRect, dpiScale);
        DrawPanelHeader(g, _panelRect, headerH, "CHOOSE A NEW CHIEF", false, false, dpiScale);

        Rectangle bannerR = new Rectangle(_panelRect.Left + pad, _panelRect.Top + headerH + pad, _panelRect.Width - pad * 2, bannerH);
        using (var bBr = new SolidBrush(Color.FromArgb(190, 92, 46, 16)))
        using (var bPen = new Pen(Color.FromArgb(220, 178, 128, 52), 1.2f))
        using (var tBr = new SolidBrush(Color.FromArgb(255, 252, 232, 164))) {
            g.FillRectangle(bBr, bannerR);
            g.DrawRectangle(bPen, bannerR);
            g.DrawString("Your Chief has fallen! Select an adult tribe member to lead your tribe.",
                _rowSubFont, tBr, bannerR, _centerFmt);
        }

        Rectangle viewRect = new Rectangle(_panelRect.Left + pad, bannerR.Bottom + pad,
            _panelRect.Width - pad * 2, _panelRect.Bottom - pad - (bannerR.Bottom + pad));
        _scrollAreaRect = viewRect;

        bool needsScroll = totalContentH > viewRect.Height;
        _maxScroll = Math.Max(0, totalContentH - viewRect.Height);
        _scrollOffset = Math.Max(0, Math.Min(_maxScroll, _scrollOffset));

        int cardW = needsScroll ? (viewRect.Width - scrollbarW - (int)(5 * dpiScale)) : viewRect.Width;
        int portSz = rowH - (int)Math.Round(8 * dpiScale);

        Region prevClip = g.Clip;
        g.SetClip(viewRect, CombineMode.Intersect);

        int curY = viewRect.Top - _scrollOffset;
        for (int i = 0; i < candidates.Count; i++) {
            VillagerEntry v = candidates[i];
            Rectangle rr = new Rectangle(viewRect.Left, curY, cardW, rowH);
            if (rr.Bottom >= viewRect.Top && rr.Top <= viewRect.Bottom) {
                string key = "row:chief:" + v.UnitId;
                bool hov = (_hoveredKey == key);
                DrawParchmentRowCard(g, rr, hov, false, dpiScale);

                Rectangle pBox = new Rectangle(rr.X + (int)(5 * dpiScale), rr.Y + (rowH - portSz) / 2, portSz, portSz);
                DrawIconWell(g, pBox, dpiScale);
                Bitmap port = GetOrRequestUnitPortrait(fInst, v.UnitId);
                if (port != null) DrawFittedBitmap(g, port, pBox, 2);

                int crownW = Math.Max(58, (int)Math.Round(64 * dpiScale));
                int crownH = Math.Max(22, (int)Math.Round(24 * dpiScale));
                Rectangle crownR = new Rectangle(rr.Right - crownW - (int)(8 * dpiScale), rr.Y + (rowH - crownH) / 2, crownW, crownH);

                int barW = (int)Math.Round(64 * dpiScale);
                int barH = Math.Max(7, (int)(8 * dpiScale));
                Rectangle barR = new Rectangle(crownR.Left - barW - (int)(10 * dpiScale), rr.Y + (int)(12 * dpiScale), barW, barH);

                int tx = pBox.Right + (int)(9 * dpiScale);
                int titleW = Math.Max(60, barR.Left - tx - (int)(10 * dpiScale));

                DrawOutlinedGoldText(g, v.Name, _rowTitleFont, new Rectangle(tx, rr.Y + (int)(6 * dpiScale), titleW, (int)(19 * dpiScale)), _leftCenterFmt, dpiScale);
                using (var subBr = new SolidBrush(Color.FromArgb(88, 52, 16))) {
                    g.DrawString(string.Format("{0}  •  Age {1}", v.RoleSubtitle, v.Age), _rowSubFont, subBr,
                        new RectangleF(tx, rr.Y + (int)(24 * dpiScale), titleW + (int)(8 * dpiScale), (int)(16 * dpiScale)), _leftCenterFmt);
                }

                float hpPct = Math.Max(0f, Math.Min(1f, (float)v.Hp / Math.Max(1, v.MaxHp)));
                using (var bgBr = new SolidBrush(Color.FromArgb(52, 34, 16)))
                using (var fillBr = new SolidBrush(hpPct > 0.55f ? Color.FromArgb(88, 198, 52) : (hpPct > 0.25f ? Color.FromArgb(230, 176, 36) : Color.FromArgb(215, 58, 38))))
                using (var pen = new Pen(Color.FromArgb(36, 22, 8), 1)) {
                    g.FillRectangle(bgBr, barR);
                    int fw = (int)Math.Round(barR.Width * hpPct);
                    if (fw > 0) g.FillRectangle(fillBr, barR.X, barR.Y, fw, barR.Height);
                    g.DrawRectangle(pen, barR);
                }
                using (var hpBr = new SolidBrush(Color.FromArgb(54, 34, 12))) {
                    g.DrawString(string.Format("{0}/{1}", v.Hp, v.MaxHp), _badgeFont, hpBr,
                        new RectangleF(barR.X, barR.Bottom + 2, barR.Width, (int)(15 * dpiScale)), _centerFmt);
                }

                DrawActionPillButton(g, crownR, "CROWN", hov, Color.FromArgb(168, 114, 24), dpiScale);

                Rectangle hitClamped = Rectangle.Intersect(rr, viewRect);
                if (!hitClamped.IsEmpty) {
                    _rowHits.Add(new MenuRowHit {
                        Key = key,
                        Rect = hitClamped,
                        ActionCode = v.UnitId,
                        Tooltip = new HoverTooltipInfo {
                            Key = "tip:chief:" + v.UnitId,
                            Title = "CROWN " + v.Name.ToUpperInvariant(),
                            Subtitle = string.Format("{0}  •  Age {1}  •  HP {2}/{3}", v.RoleSubtitle, v.Age, v.Hp, v.MaxHp),
                            Body = "Click to appoint this tribe member as the new Chief of your tribe."
                        }
                    });
                }
            }
            curY += rowH + rowGap;
        }

        g.Clip = prevClip;

        if (needsScroll) {
            DrawParchmentScrollbar(g, new Rectangle(viewRect.Right - scrollbarW, viewRect.Top, scrollbarW, viewRect.Height),
                _scrollOffset, _maxScroll, viewRect.Height, totalContentH, dpiScale);
        }
    }

    // ---- Prehistoric Parchment Primitive Renderers (matching Main Menu & Pause scrolls) ----

    private static void DrawParchmentPanelFrame(Graphics g, Rectangle r, float dpiScale) {
        int bdr = Math.Max(2, (int)Math.Round(2 * dpiScale));
        int sh = Math.Max(3, (int)Math.Round(4 * dpiScale));
        using (var shBr = new SolidBrush(Color.FromArgb(145, 10, 6, 3))) {
            g.FillRectangle(shBr, r.X + sh, r.Y + sh, r.Width, r.Height);
        }
        using (var bgBr = new LinearGradientBrush(r, Color.FromArgb(248, 224, 202, 118), Color.FromArgb(248, 186, 158, 76), 90f)) {
            g.FillRectangle(bgBr, r);
        }
        // Subtle horizontal parchment grain bands
        using (var hiPen = new Pen(Color.FromArgb(255, 245, 229, 156), bdr))
        using (var loPen = new Pen(Color.FromArgb(255, 128, 98, 42), bdr))
        using (var outPen = new Pen(Color.FromArgb(255, 42, 24, 6), bdr)) {
            g.DrawLine(hiPen, r.Left + bdr, r.Top + bdr, r.Right - bdr, r.Top + bdr);
            g.DrawLine(hiPen, r.Left + bdr, r.Top + bdr, r.Left + bdr, r.Bottom - bdr);
            g.DrawLine(loPen, r.Left + bdr, r.Bottom - bdr, r.Right - bdr, r.Bottom - bdr);
            g.DrawLine(loPen, r.Right - bdr, r.Top + bdr, r.Right - bdr, r.Bottom - bdr);
            g.DrawRectangle(outPen, r);
        }
        // Corner stone rivets
        int rs = Math.Max(3, (int)Math.Round(3 * dpiScale));
        int ro = (int)Math.Round(4 * dpiScale);
        using (var rvBr = new SolidBrush(Color.FromArgb(88, 62, 24))) {
            g.FillRectangle(rvBr, r.Left + ro, r.Bottom - ro - rs, rs, rs);
            g.FillRectangle(rvBr, r.Right - ro - rs, r.Bottom - ro - rs, rs, rs);
        }
    }

    private void DrawPanelHeader(Graphics g, Rectangle panel, int headerH, string title, bool showBack, bool showClose, float dpiScale) {
        int bdr = Math.Max(2, (int)Math.Round(2 * dpiScale));
        Rectangle hdr = new Rectangle(panel.X + bdr, panel.Y + bdr, panel.Width - bdr * 2, headerH - bdr);
        using (var hBr = new LinearGradientBrush(hdr, Color.FromArgb(255, 116, 86, 36), Color.FromArgb(255, 76, 54, 20), 90f))
        using (var divPen = new Pen(Color.FromArgb(255, 42, 24, 6), Math.Max(1.5f, 1.5f * dpiScale)))
        using (var hiPen = new Pen(Color.FromArgb(160, 232, 204, 118), 1)) {
            g.FillRectangle(hBr, hdr);
            g.DrawLine(hiPen, hdr.Left, hdr.Top, hdr.Right, hdr.Top);
            g.DrawLine(divPen, panel.Left, panel.Top + headerH, panel.Right, panel.Top + headerH);
        }

        int leftPad = (int)(8 * dpiScale);
        int titleLeft = hdr.Left + leftPad;
        int titleRight = hdr.Right - leftPad;

        if (showBack) {
            int bw = (int)Math.Round(68 * dpiScale);
            int bh = Math.Max(20, hdr.Height - (int)Math.Round(8 * dpiScale));
            _backBtnRect = new Rectangle(hdr.Left + (int)(6 * dpiScale), hdr.Y + (hdr.Height - bh) / 2, bw, bh);
            bool hov = (_hoveredKey == "hdr:back");
            using (var bBr = new SolidBrush(hov ? Color.FromArgb(255, 168, 128, 52) : Color.FromArgb(255, 132, 98, 38)))
            using (var bPen = new Pen(hov ? Color.FromArgb(255, 255, 230, 90) : Color.FromArgb(255, 44, 26, 8), 1.5f)) {
                g.FillRectangle(bBr, _backBtnRect);
                g.DrawRectangle(bPen, _backBtnRect);
            }
            DrawOutlinedGoldText(g, "‹ BACK", _backFont, _backBtnRect, _centerFmt, dpiScale);
            titleLeft = _backBtnRect.Right + (int)(8 * dpiScale);
        }

        if (showClose) {
            int cw = Math.Max(22, hdr.Height - (int)Math.Round(8 * dpiScale));
            _closeBtnRect = new Rectangle(hdr.Right - cw - (int)(6 * dpiScale), hdr.Y + (hdr.Height - cw) / 2, cw, cw);
            bool hov = (_hoveredKey == "hdr:close");
            using (var cBr = new SolidBrush(hov ? Color.FromArgb(255, 178, 62, 42) : Color.FromArgb(255, 112, 74, 34)))
            using (var cPen = new Pen(hov ? Color.FromArgb(255, 255, 224, 96) : Color.FromArgb(255, 44, 26, 8), 1.5f)) {
                g.FillRectangle(cBr, _closeBtnRect);
                g.DrawRectangle(cPen, _closeBtnRect);
            }
            DrawOutlinedGoldText(g, "✕", _backFont, _closeBtnRect, _centerFmt, dpiScale);
            titleRight = _closeBtnRect.Left - (int)(6 * dpiScale);
        }

        Rectangle titleRect = new Rectangle(titleLeft, hdr.Y, Math.Max(40, titleRight - titleLeft), hdr.Height);
        DrawOutlinedGoldText(g, title, _headerFont, titleRect, showBack ? _leftCenterFmt : _centerFmt, dpiScale);
    }

    private static void DrawParchmentRowCard(Graphics g, Rectangle r, bool hovered, bool selected, float dpiScale) {
        Color topC = hovered
            ? Color.FromArgb(255, 244, 224, 140)
            : (selected ? Color.FromArgb(255, 236, 212, 122) : Color.FromArgb(255, 214, 190, 108));
        Color botC = hovered
            ? Color.FromArgb(255, 218, 190, 96)
            : (selected ? Color.FromArgb(255, 204, 176, 84) : Color.FromArgb(255, 184, 158, 78));
        Color bdrC = (hovered || selected) ? Color.FromArgb(255, 255, 228, 86) : Color.FromArgb(255, 118, 90, 38);

        using (var br = new LinearGradientBrush(r, topC, botC, 90f))
        using (var pen = new Pen(bdrC, (hovered || selected) ? Math.Max(1.8f, 2f * dpiScale) : 1.2f))
        using (var outPen = new Pen(Color.FromArgb(190, 48, 30, 10), 1f)) {
            g.FillRectangle(br, r);
            g.DrawRectangle(outPen, r);
            g.DrawRectangle(pen, r.X + 1, r.Y + 1, r.Width - 2, r.Height - 2);
        }
    }

    private static void DrawIconWell(Graphics g, Rectangle r, float dpiScale) {
        using (var br = new LinearGradientBrush(r, Color.FromArgb(255, 146, 122, 58), Color.FromArgb(255, 174, 150, 76), 90f))
        using (var pen = new Pen(Color.FromArgb(255, 76, 54, 22), Math.Max(1.2f, 1.4f * dpiScale))) {
            g.FillRectangle(br, r);
            g.DrawRectangle(pen, r);
        }
    }

    private static void DrawBuildingThumbWell(Graphics g, Rectangle r, float dpiScale) {
        // Warm mossy-meadow parchment well so buildings pop crisply like on the valley map
        using (var br = new LinearGradientBrush(r, Color.FromArgb(255, 134, 146, 72), Color.FromArgb(255, 158, 138, 68), 90f))
        using (var pen = new Pen(Color.FromArgb(255, 68, 48, 18), Math.Max(1.4f, 1.5f * dpiScale)))
        using (var hiPen = new Pen(Color.FromArgb(120, 245, 232, 166), 1)) {
            g.FillRectangle(br, r);
            g.DrawRectangle(pen, r);
            g.DrawLine(hiPen, r.Left + 1, r.Bottom - 1, r.Right - 1, r.Bottom - 1);
        }
    }

    private void DrawActionPillButton(Graphics g, Rectangle r, string label, bool hovered, Color baseColor, float dpiScale) {
        Color fill = hovered
            ? Color.FromArgb(255, Math.Min(255, baseColor.R + 34), Math.Min(255, baseColor.G + 30), Math.Min(255, baseColor.B + 22))
            : baseColor;
        using (var br = new SolidBrush(fill))
        using (var pen = new Pen(hovered ? Color.Gold : Color.FromArgb(255, 42, 24, 6), 1.5f)) {
            g.FillRectangle(br, r);
            g.DrawRectangle(pen, r);
        }
        DrawOutlinedGoldText(g, label, _backFont, r, _centerFmt, dpiScale);
    }

    private void DrawPillBadge(Graphics g, string text, int x, int y, int w, int h, Color bg, Color fg, float dpiScale) {
        Rectangle r = new Rectangle(x, y, w, h);
        using (var br = new SolidBrush(bg))
        using (var pen = new Pen(Color.FromArgb(220, 44, 26, 8), 1))
        using (var tBr = new SolidBrush(fg)) {
            g.FillRectangle(br, r);
            g.DrawRectangle(pen, r);
            g.DrawString(text, _badgeFont, tBr, r, _centerFmt);
        }
    }

    private int MeasureBuildingCostWidth(Graphics g, BuildingEntry b, float dpiScale) {
        int iconSz = Math.Max(13, (int)Math.Round(14 * dpiScale));
        int gap = (int)Math.Round(5 * dpiScale);
        int total = 0;
        int[] costs = { b.CostWood, b.CostStone, b.CostBones };
        for (int i = 0; i < 3; i++) {
            if (costs[i] <= 0) continue;
            int nw = (int)Math.Ceiling(g.MeasureString(costs[i].ToString(), _costFont).Width);
            total += iconSz + nw + gap + (int)(4 * dpiScale);
        }
        return total;
    }

    private void DrawBuildingCosts(Graphics g, BuildingEntry b, int rightX, int topY, f fInst, float dpiScale) {
        int curWood, curStone, curBones;
        ReadTribeResources(fInst, out curWood, out curStone, out curBones);
        int[] stock = { curWood, curStone, curBones };
        int[] costs = { b.CostWood, b.CostStone, b.CostBones };
        int iconSz = Math.Max(13, (int)Math.Round(14 * dpiScale));
        int pillH = Math.Max(18, (int)Math.Round(19 * dpiScale));
        int gap = Math.Max(4, (int)Math.Round(4 * dpiScale));

        int curRight = rightX;
        for (int r = 2; r >= 0; r--) {
            if (costs[r] <= 0) continue;
            string txt = costs[r].ToString();
            int nw = (int)Math.Ceiling(g.MeasureString(txt, _costFont).Width);
            int pillW = iconSz + nw + (int)(8 * dpiScale);
            Rectangle pr = new Rectangle(curRight - pillW, topY, pillW, pillH);

            bool ok = stock[r] >= costs[r];
            using (var bg = new SolidBrush(ok ? Color.FromArgb(160, 74, 54, 22) : Color.FromArgb(185, 118, 28, 20)))
            using (var pen = new Pen(ok ? Color.FromArgb(190, 52, 34, 12) : Color.FromArgb(220, 178, 46, 36), 1)) {
                g.FillRectangle(bg, pr);
                g.DrawRectangle(pen, pr);
            }

            Rectangle ir = new Rectangle(pr.X + (int)(3 * dpiScale), pr.Y + (pillH - iconSz) / 2, iconSz, iconSz);
            Bitmap rBmp = GetResourceIcon(r);
            if (rBmp != null) DrawFittedBitmap(g, rBmp, ir, 0);

            using (var tBr = new SolidBrush(ok ? Color.FromArgb(255, 255, 236, 126) : Color.FromArgb(255, 255, 172, 160))) {
                g.DrawString(txt, _costFont, tBr, new Rectangle(ir.Right + 1, pr.Y, nw + 3, pillH), _centerFmt);
            }
            curRight = pr.Left - gap;
        }
    }

    private static void DrawParchmentScrollbar(Graphics g, Rectangle track, int offset, int maxScroll, int viewH, int contentH, float dpiScale) {
        using (var trBr = new SolidBrush(Color.FromArgb(145, 92, 68, 28)))
        using (var trPen = new Pen(Color.FromArgb(200, 48, 30, 10), 1)) {
            g.FillRectangle(trBr, track);
            g.DrawRectangle(trPen, track);
        }
        if (maxScroll <= 0 || contentH <= 0) return;
        int thumbH = Math.Max((int)(24 * dpiScale), (int)Math.Round(track.Height * ((double)viewH / contentH)));
        int travel = Math.Max(1, track.Height - thumbH);
        int thumbY = track.Y + (int)Math.Round(travel * ((double)offset / maxScroll));
        Rectangle thumb = new Rectangle(track.X + 1, thumbY, Math.Max(2, track.Width - 2), thumbH);
        using (var thBr = new SolidBrush(Color.FromArgb(255, 236, 202, 86)))
        using (var thPen = new Pen(Color.FromArgb(255, 58, 38, 12), 1)) {
            g.FillRectangle(thBr, thumb);
            g.DrawRectangle(thPen, thumb);
        }
    }

    private static void DrawFittedBitmap(Graphics g, Bitmap bmp, Rectangle bounds, int pad) {
        if (bmp == null || bounds.Width <= pad * 2 || bounds.Height <= pad * 2) return;
        int availW = bounds.Width - pad * 2;
        int availH = bounds.Height - pad * 2;
        float scale = Math.Min((float)availW / Math.Max(1, bmp.Width), (float)availH / Math.Max(1, bmp.Height));
        int dw = Math.Max(1, (int)Math.Round(bmp.Width * scale));
        int dh = Math.Max(1, (int)Math.Round(bmp.Height * scale));
        int dx = bounds.X + (bounds.Width - dw) / 2;
        int dy = bounds.Y + (bounds.Height - dh) / 2;
        g.DrawImage(bmp, new Rectangle(dx, dy, dw, dh), new Rectangle(0, 0, bmp.Width, bmp.Height), GraphicsUnit.Pixel);
    }

    private static void DrawOutlinedGoldText(Graphics g, string text, Font font, Rectangle rect, StringFormat fmt, float dpiScale) {
        if (string.IsNullOrEmpty(text)) return;
        int o = Math.Max(1, (int)Math.Round(dpiScale));
        using (var shBr = new SolidBrush(Color.FromArgb(235, 38, 22, 6)))
        using (var fgBr = new SolidBrush(Color.FromArgb(255, 255, 230, 74))) {
            g.DrawString(text, font, shBr, new Rectangle(rect.X + o, rect.Y + o, rect.Width, rect.Height), fmt);
            g.DrawString(text, font, shBr, new Rectangle(rect.X - o, rect.Y, rect.Width, rect.Height), fmt);
            g.DrawString(text, font, shBr, new Rectangle(rect.X, rect.Y - o, rect.Width, rect.Height), fmt);
            g.DrawString(text, font, shBr, new Rectangle(rect.X + o, rect.Y, rect.Width, rect.Height), fmt);
            g.DrawString(text, font, fgBr, rect, fmt);
        }
    }

    private static int CountLivingVillagers(f fInst) {
        if (fInst == null || fInst.f_e__Arr_B == null) return 0;
        int c = 0;
        for (int u = 1; u <= 50; u++) {
            if ((fInst.f_e__Arr_B[1919 + u] & 0xFF) > 0) c++;
        }
        return c;
    }

    // ---- Hit-Testing & Input Handling ----

    public bool ContainsPoint(Point pt) {
        if (_mode == HudMenuMode.ChooseChief) return true;
        if (!_tribeBtnRect.IsEmpty && _tribeBtnRect.Contains(pt)) return true;
        if (!_idleBtnRect.IsEmpty && _idleBtnRect.Contains(pt)) return true;
        if (!_quickSaveBtnRect.IsEmpty && _quickSaveBtnRect.Contains(pt)) return true;
        if (!_saveSlotsBtnRect.IsEmpty && _saveSlotsBtnRect.Contains(pt)) return true;
        if (!_gameMenuBtnRect.IsEmpty && _gameMenuBtnRect.Contains(pt)) return true;
        if (!_zoomBarRect.IsEmpty && _zoomBarRect.Contains(pt)) return true;
        if (_mode != HudMenuMode.Closed && !_panelRect.IsEmpty && _panelRect.Contains(pt)) return true;
        return false;
    }

    public bool UpdateHover(Point pt) {
        string nextKey = null;
        HoverTooltipInfo nextTip = default(HoverTooltipInfo);

        bool allowBgHud = (_mode != HudMenuMode.ChooseChief);
        if (allowBgHud && !_tribeBtnRect.IsEmpty && _tribeBtnRect.Contains(pt)) {
            nextKey = "btn:tribe";
            nextTip = new HoverTooltipInfo {
                Key = "hud:tribe_btn",
                Title = "TRIBE ACTIONS",
                Subtitle = "Hotkey: Q or Tab",
                Body = "Open Build, Call to Arms, Rally Warriors, Tribe Roster, and Info Display controls."
            };
        } else if (allowBgHud && !_idleBtnRect.IsEmpty && _idleBtnRect.Contains(pt)) {
            nextKey = "btn:idle";
            nextTip = new HoverTooltipInfo {
                Key = "hud:idle_btn",
                Title = "IDLE TRIBE MEMBERS",
                Subtitle = _lastIdleCount == 0 ? "Everyone is working" : string.Format("{0} waiting for orders", _lastIdleCount),
                Body = "Click to drop down the list of all idle adult tribe members and jump straight to them."
            };
        } else if (allowBgHud && !_quickSaveBtnRect.IsEmpty && _quickSaveBtnRect.Contains(pt)) {
            nextKey = "btn:quicksave";
            nextTip = new HoverTooltipInfo {
                Key = "hud:quicksave_btn",
                Title = "QUICK SAVE",
                Subtitle = "Hotkey: Ctrl+S  •  Right-Click for 10 Slots",
                Body = "Instantly saves your valley to Slot #1 (Quick Save) and syncs with Continue without interrupting gameplay."
            };
        } else if (allowBgHud && !_saveSlotsBtnRect.IsEmpty && _saveSlotsBtnRect.Contains(pt)) {
            nextKey = "btn:slots";
            nextTip = new HoverTooltipInfo {
                Key = "hud:slots_btn",
                Title = "SAVE / LOAD SLOTS (10)",
                Subtitle = "Hotkey: F12",
                Body = "Open the 10-slot Save & Load manager to save, load, or clear independent tribe snapshots."
            };
        } else if (allowBgHud && !_gameMenuBtnRect.IsEmpty && _gameMenuBtnRect.Contains(pt)) {
            nextKey = "btn:gamemenu";
            nextTip = new HoverTooltipInfo {
                Key = "hud:gamemenu_btn",
                Title = "GAME MENU",
                Subtitle = "Hotkey: Esc or E",
                Body = "Open Save, Load, Options, Objectives, and Pause menu."
            };
        } else if (allowBgHud && !_zoomBarRect.IsEmpty && _zoomBarRect.Contains(pt)) {
            int pct = (int)Math.Round(_zoomValue * 100f);
            if (!_zoomPlusRect.IsEmpty && _zoomPlusRect.Contains(pt)) {
                nextKey = "zoom:plus";
                nextTip = new HoverTooltipInfo {
                    Key = "hud:zoom_plus",
                    Title = "ZOOM IN (+)",
                    Subtitle = _zoomScrollFocused
                        ? string.Format("Current: {0}%  •  Scroll active (Click map for pan)", pct)
                        : string.Format("Current: {0}%  •  Click to lock Scroll to Zoom", pct),
                    Body = "Click to zoom closer in and bind Mouse Wheel to Zoom. Click back on the map to scroll Up/Down."
                };
            } else if (!_zoomMinusRect.IsEmpty && _zoomMinusRect.Contains(pt)) {
                nextKey = "zoom:minus";
                nextTip = new HoverTooltipInfo {
                    Key = "hud:zoom_minus",
                    Title = "ZOOM OUT (-)",
                    Subtitle = _zoomScrollFocused
                        ? string.Format("Current: {0}%  •  Scroll active (Click map for pan)", pct)
                        : string.Format("Current: {0}%  •  Click to lock Scroll to Zoom", pct),
                    Body = "Click to zoom farther out and bind Mouse Wheel to Zoom. Click back on the map to scroll Up/Down."
                };
            } else {
                nextKey = "zoom:track";
                nextTip = new HoverTooltipInfo {
                    Key = "hud:zoom_track",
                    Title = string.Format("CAMERA ZOOM ({0}%)", pct),
                    Subtitle = "Drag slider or Scroll here  •  Click to lock Wheel  •  [Z] 100%",
                    Body = "Scroll Wheel moves the map Up/Down normally, and controls Zoom while the Zoom bar is selected or hovered."
                };
            }
        } else if (_mode != HudMenuMode.Closed && !_panelRect.IsEmpty && _panelRect.Contains(pt)) {
            if (!_backBtnRect.IsEmpty && _backBtnRect.Contains(pt)) {
                nextKey = "hdr:back";
                nextTip = new HoverTooltipInfo { Key = "hud:back", Title = "BACK TO TRIBE ACTIONS", Subtitle = "Hotkey: Esc", Body = "Return to the Tribe Actions menu." };
            } else if (!_closeBtnRect.IsEmpty && _closeBtnRect.Contains(pt)) {
                nextKey = "hdr:close";
                nextTip = new HoverTooltipInfo { Key = "hud:close", Title = "CLOSE MENU", Subtitle = "Hotkey: Esc", Body = "Close this panel." };
            } else if (!_confirmYesRect.IsEmpty && _confirmYesRect.Contains(pt)) {
                nextKey = "ctx:yes";
            } else if (!_confirmNoRect.IsEmpty && _confirmNoRect.Contains(pt)) {
                nextKey = "ctx:no";
            } else {
                for (int i = 0; i < _rowHits.Count; i++) {
                    var rh = _rowHits[i];
                    if (!rh.DeleteRect.IsEmpty && rh.DeleteRect.Contains(pt)) {
                        nextKey = rh.Key + ":del";
                        nextTip = rh.Tooltip;
                        break;
                    }
                    if (!rh.MinusRect.IsEmpty && rh.MinusRect.Contains(pt)) {
                        nextKey = _mode == HudMenuMode.SaveSlots ? (rh.Key + ":save") : (rh.Key + ":minus");
                        nextTip = rh.Tooltip;
                        break;
                    }
                    if (!rh.PlusRect.IsEmpty && rh.PlusRect.Contains(pt)) {
                        nextKey = _mode == HudMenuMode.SaveSlots ? (rh.Key + ":load") : (rh.Key + ":plus");
                        nextTip = rh.Tooltip;
                        break;
                    }
                    if (rh.Rect.Contains(pt)) {
                        nextKey = rh.Key;
                        nextTip = rh.Tooltip;
                        break;
                    }
                }
            }
        }

        bool changed = (nextKey != _hoveredKey);
        _hoveredKey = nextKey;
        _hoveredTooltip = nextTip;
        return changed;
    }

    public bool HandleMouseWheel(Point pt, int delta) {
        if (_mode == HudMenuMode.Closed || _panelRect.IsEmpty) return false;
        if (_maxScroll <= 0) return _panelRect.Contains(pt);

        bool allowOutside = (_mode == HudMenuMode.BuildingContext || _mode == HudMenuMode.BuildCatalog ||
                             _mode == HudMenuMode.VillagerRoster || _mode == HudMenuMode.ArmyRoster ||
                             _mode == HudMenuMode.IdleVillagers || _mode == HudMenuMode.ChooseChief ||
                             _mode == HudMenuMode.SaveSlots);
        bool overZoomBar = !_zoomBarRect.IsEmpty && _zoomBarRect.Contains(pt);
        if (!_panelRect.Contains(pt) && (!allowOutside || overZoomBar || _zoomScrollFocused)) return false;

        int step = Math.Max(36, Math.Min(64, Math.Max(180, _panelRect.Height) / 5));
        int notches = Math.Max(1, Math.Abs(delta) / 120);
        int move = step * notches;
        _scrollOffset = Math.Max(0, Math.Min(_maxScroll, _scrollOffset - (delta > 0 ? move : -move)));
        return true;
    }

    public bool HandleRightClickOrEscape(f fInst, Action<Action<f>> enqueueAction, Action<int> enqueueKeyTap) {
        _zoomScrollFocused = false;
        if (_mode == HudMenuMode.Closed) return false;
        if (_mode == HudMenuMode.ChooseChief && fInst != null && fInst.f_K__Z != 0) return true;

        if (_mode == HudMenuMode.BuildCatalog || _mode == HudMenuMode.VillagerRoster || _mode == HudMenuMode.ArmyRoster) {
            _mode = HudMenuMode.TribeActions;
            _scrollOffset = 0;
            return true;
        }
        if (_mode == HudMenuMode.BuildingContext) {
            MarkBuildingDismissPending(fInst);
            CloseMenu();
            enqueueAction(fi => {
                DismissBuildingSelection(fi);
            });
            return true;
        }
        CloseMenu();
        return true;
    }

    /// <summary>
    /// Handles left-clicks on corner buttons and open parchment panels.
    /// Returns true if the click was consumed by the HUD menu.
    /// </summary>
    public bool HandleRightClickOnQuickSave(Point pt) {
        if (!_quickSaveBtnRect.IsEmpty && _quickSaveBtnRect.Contains(pt)) {
            ToggleSaveSlots();
            return true;
        }
        return false;
    }

    public bool HandleLeftClick(Point pt, f fInst, Action<Action<f>> enqueueAction, Action<int> enqueueKeyTap, Action<string> showToast, Action triggerAutoSnap) {
        bool inGameplay = (fInst != null && fInst.f_v__B == 1);
        if (!inGameplay && _mode != HudMenuMode.SaveSlots) return false;

        if (_mode == HudMenuMode.ChooseChief) {
            if (_panelRect.IsEmpty || !_panelRect.Contains(pt)) return true;
            for (int i = 0; i < _rowHits.Count; i++) {
                MenuRowHit rh = _rowHits[i];
                if (!rh.Rect.Contains(pt)) continue;
                int uId = rh.ActionCode;
                string uName = _tooltips.GetUnitName(fInst, uId);
                MarkBuildingDismissPending(fInst);
                CloseMenu();
                triggerAutoSnap();
                enqueueAction(fi => {
                    if (fi.f_a__Arr_Arr_S != null && fi.f_a__Arr_Arr_S.Length > 0) {
                        short[] s0 = fi.f_a__Arr_Arr_S[0] as short[];
                        if (s0 != null && s0.Length > 17) {
                            s0[17] = (short)uId;
                            fi.f_K__Z = 0;
                            if (fi.f_a__Lb_ != null) fi.f_a__Lb_.m_b___I_V(uId);
                        }
                    }
                    DismissBuildingSelection(fi);
                    fi.m_d___B_V((sbyte)uId);
                    fi.f_k__B = (sbyte)uId;
                    fi.f_l__B = (sbyte)uId;
                    if (OnCenterCameraOnUnit != null) OnCenterCameraOnUnit(fi, uId);
                });
                showToast(uName + " has been crowned the new Chief!");
                return true;
            }
            return true;
        }

        // 1. Bottom-Left TRIBE ACTIONS Button
        if (inGameplay && !_tribeBtnRect.IsEmpty && _tribeBtnRect.Contains(pt)) {
            if (_mode == HudMenuMode.BuildingContext) {
                MarkBuildingDismissPending(fInst);
                enqueueAction(fi => DismissBuildingSelection(fi));
                OpenTribeActions();
            } else if (_mode == HudMenuMode.IdleVillagers || _mode == HudMenuMode.SaveSlots) {
                OpenTribeActions();
            } else {
                ToggleTribeActions();
            }
            return true;
        }

        // 1b. Bottom-Left IDLE TRIBE Button
        if (inGameplay && !_idleBtnRect.IsEmpty && _idleBtnRect.Contains(pt)) {
            if (_mode == HudMenuMode.IdleVillagers) {
                CloseMenu();
            } else {
                if (_mode == HudMenuMode.BuildingContext) {
                    MarkBuildingDismissPending(fInst);
                    enqueueAction(fi => DismissBuildingSelection(fi));
                }
                _mode = HudMenuMode.IdleVillagers;
                _scrollOffset = 0;
            }
            return true;
        }

        // 1c. Bottom-Left QUICK SAVE Button (instant save to active slot + sync Continue!)
        if (inGameplay && !_quickSaveBtnRect.IsEmpty && _quickSaveBtnRect.Contains(pt)) {
            if (OnSaveSlotRequested != null) OnSaveSlotRequested(SaveSlotManager.ActiveSlot, true);
            return true;
        }

        // 1d. Bottom-Left SLOTS Button (opens 10-slot Save / Load Manager!)
        if (inGameplay && !_saveSlotsBtnRect.IsEmpty && _saveSlotsBtnRect.Contains(pt)) {
            if (_mode == HudMenuMode.BuildingContext) {
                MarkBuildingDismissPending(fInst);
                enqueueAction(fi => DismissBuildingSelection(fi));
            }
            ToggleSaveSlots();
            return true;
        }

        // 2. Bottom-Right Game Menu Medallion
        if (inGameplay && !_gameMenuBtnRect.IsEmpty && _gameMenuBtnRect.Contains(pt)) {
            MarkBuildingDismissPending(fInst);
            CloseMenu();
            enqueueAction(fi => {
                // Ensure we're back in neutral gameplay state so Right Softkey (-7) opens the Game Pause/Save Menu
                if (fi.f_w__B == 3) fi.m_l___I_V(-1);
                DismissBuildingSelection(fi);
                fi.m_a___ZZZZ_V(1, 1, 0, 0);
                fi.f_w__B = 0;
                fi.m_keyPressed___I_V(-7);
                fi.m_keyReleased___I_V(-7);
            });
            return true;
        }

        // 2b. Bottom-Right Vertical Prehistoric Zoom Bar (+ / - / draggable track)
        if (inGameplay && !_zoomBarRect.IsEmpty && _zoomBarRect.Contains(pt)) {
            _zoomScrollFocused = true;
            if (!_zoomPlusRect.IsEmpty && _zoomPlusRect.Contains(pt)) {
                if (OnZoomDeltaRequested != null) OnZoomDeltaRequested(0.10f);
                return true;
            }
            if (!_zoomMinusRect.IsEmpty && _zoomMinusRect.Contains(pt)) {
                if (OnZoomDeltaRequested != null) OnZoomDeltaRequested(-0.10f);
                return true;
            }
            _isDraggingZoomBar = true;
            ApplyZoomFromTrackY(pt.Y);
            return true;
        }
        _zoomScrollFocused = false;

        if (_mode == HudMenuMode.Closed) return false;

        // Click outside the open panel dismisses Tribe Actions / Build / Villagers / SaveSlots cleanly
        if (_panelRect.IsEmpty || !_panelRect.Contains(pt)) {
            if (_mode == HudMenuMode.BuildingContext) {
                MarkBuildingDismissPending(fInst);
                CloseMenu();
                enqueueAction(fi => DismissBuildingSelection(fi));
                return false; // Let player click directly onto another unit/building on the map!
            }
            CloseMenu();
            return true;
        }

        // 3. Header Back & Close Buttons
        if (!_backBtnRect.IsEmpty && _backBtnRect.Contains(pt)) {
            _mode = HudMenuMode.TribeActions;
            _scrollOffset = 0;
            return true;
        }
        if (!_closeBtnRect.IsEmpty && _closeBtnRect.Contains(pt)) {
            if (_mode == HudMenuMode.BuildingContext) {
                MarkBuildingDismissPending(fInst);
                enqueueAction(fi => DismissBuildingSelection(fi));
            }
            CloseMenu();
            return true;
        }

        // 4. Demolish Confirmation Buttons
        if (_mode == HudMenuMode.BuildingContext && fInst.f_w__B == 4 && fInst.f_Y__I == 3) {
            if (!_confirmYesRect.IsEmpty && _confirmYesRect.Contains(pt)) {
                MarkBuildingDismissPending(fInst);
                CloseMenu();
                enqueueAction(fi => {
                    if (fi.f_w__B == 4 && fi.f_Y__I == 3) fi.m_l___I_V(-2);
                    DismissBuildingSelection(fi);
                });
                showToast("Building demolished");
                return true;
            }
            if (!_confirmNoRect.IsEmpty && _confirmNoRect.Contains(pt)) {
                enqueueAction(fi => {
                    if (fi.f_w__B == 4 && fi.f_Y__I == 3) fi.m_l___I_V(-1);
                });
                return true;
            }
            return true;
        }

        // 5. Row Clicks
        for (int i = 0; i < _rowHits.Count; i++) {
            MenuRowHit rh = _rowHits[i];
            if (!rh.Rect.Contains(pt)) continue;

            if (_mode == HudMenuMode.TribeActions) {
                ExecuteTribeAction(rh.ActionCode, enqueueAction, showToast);
                return true;
            }
            if (_mode == HudMenuMode.BuildCatalog) {
                int bType = rh.ActionCode;
                string bName = _tooltips.GetBuildingName(bType);
                int totalBlds = CountPlayerBuildings(fInst);
                if (totalBlds >= 30) {
                    showToast("MAX BUILDINGS REACHED (30/30)! Demolish an existing building first.");
                    return true;
                }
                int activeSites = CountActiveConstructionSites(fInst);
                if (activeSites >= 10) {
                    showToast("MAX CONSTRUCTION SITES (10/10)! Complete an active site first.");
                    return true;
                }
                MarkBuildingDismissPending(fInst);
                CloseMenu();
                enqueueAction(fi => {
                    if (fi == null || fi.f_a__Arr_S == null || fi.f_a__Arr_B == null || fi.f_r__Arr_B == null) return;
                    if (fi.f_a__Arr_S.Length <= 138) return;
                    if (CountPlayerBuildings(fi) >= 30) return;

                    int count = GetUnlockedBuildingCount(fi);
                    int listBase = fi.f_a__Arr_S[137];
                    int dataBase = fi.f_a__Arr_S[138];
                    int maxFill = Math.Min(count, fi.f_r__Arr_B.Length);
                    int matchIdx = -1;
                    for (int k = 0; k < maxFill; k++) {
                        int idx = listBase + k;
                        if (idx < 0 || idx >= fi.f_a__Arr_B.Length) continue;
                        int unlockedType = fi.f_a__Arr_B[idx] & 0xFF;
                        if (unlockedType == bType && matchIdx < 0) matchIdx = k;
                    }
                    if (matchIdx < 0) return; // Refuse to place any structure not currently unlocked

                    int placeIdx = dataBase + 416 + bType;
                    int livePlacementId = (placeIdx >= 0 && placeIdx < fi.f_a__Arr_B.Length)
                        ? (fi.f_a__Arr_B[placeIdx] & 0xFF) : bType;

                    // Dismiss any prior building context BEFORE calling m_l___I_V(0) so f_x__B / f_c__Arr_Z
                    // never snapshot an old building menu and bounce back to it after placing the structure!
                    DismissBuildingSelection(fi);
                    fi.m_a___ZZZZ_V(1, 1, 0, 0);
                    fi.m_aJ____V();
                    fi.m_l___I_V(0);
                    f.PendingPlacementBuildingType = (sbyte)bType;
                    // Populate f_r__Arr_B & f_as__B exactly like f.m_Z____V() so m_a___BIIIIZI_B
                    // writes the chosen building type into f_e__Arr_B[9237 + slot] (required for
                    // first Store resource dropoffs and completing into the selected structure!).
                    for (int k = 0; k < fi.f_r__Arr_B.Length; k++) fi.f_r__Arr_B[k] = 0;
                    for (int k = 0; k < maxFill; k++) {
                        int idx = listBase + k;
                        if (idx >= 0 && idx < fi.f_a__Arr_B.Length) {
                            fi.f_r__Arr_B[k] = fi.f_a__Arr_B[idx];
                        }
                    }
                    fi.f_ar__B = (sbyte)maxFill;
                    fi.f_as__B = (sbyte)matchIdx;
                    fi.f_s__I = livePlacementId;
                });
                showToast("Place " + bName + ": Left-Click on clear ground  •  Right-Click to cancel");
                return true;
            }
            if (_mode == HudMenuMode.VillagerRoster || _mode == HudMenuMode.ArmyRoster || _mode == HudMenuMode.IdleVillagers) {
                int uId = rh.ActionCode;
                string uName = _tooltips.GetUnitName(fInst, uId);
                MarkBuildingDismissPending(fInst);
                CloseMenu();
                triggerAutoSnap();
                enqueueAction(fi => {
                    DismissBuildingSelection(fi);
                    if (fi.f_K__Z != 0 && fi.f_a__Arr_Arr_S != null && fi.f_a__Arr_Arr_S.Length > 0) {
                        short[] s0 = fi.f_a__Arr_Arr_S[0] as short[];
                        if (s0 != null && s0.Length > 17) {
                            s0[17] = (short)uId;
                            fi.f_K__Z = 0;
                            if (fi.f_a__Lb_ != null) fi.f_a__Lb_.m_b___I_V(uId);
                        }
                    }
                    fi.m_d___B_V((sbyte)uId);
                    if (OnCenterCameraOnUnit != null) OnCenterCameraOnUnit(fi, uId);
                });
                showToast("Selected " + uName);
                return true;
            }
            if (_mode == HudMenuMode.SaveSlots) {
                int slot = rh.ActionCode;
                if (!rh.DeleteRect.IsEmpty && rh.DeleteRect.Contains(pt)) {
                    if (OnDeleteSlotRequested != null) OnDeleteSlotRequested(slot);
                    return true;
                }
                if (!rh.MinusRect.IsEmpty && rh.MinusRect.Contains(pt)) {
                    if (OnSaveSlotRequested != null) OnSaveSlotRequested(slot, slot == SaveSlotManager.QuickSaveSlot);
                    return true;
                }
                if (!rh.PlusRect.IsEmpty && rh.PlusRect.Contains(pt)) {
                    if (OnLoadSlotRequested != null) OnLoadSlotRequested(slot);
                    return true;
                }
                return true;
            }
            if (_mode == HudMenuMode.BuildingContext) {
                if (rh.ActionCode == RallySetActionCode) {
                    int bSlot = fInst.f_q__I;
                    CloseMenu();
                    if (OnStartRallyPlacementRequested != null) OnStartRallyPlacementRequested(bSlot);
                    return true;
                }
                if (rh.ActionCode == RallyClearActionCode) {
                    int bSlot = fInst.f_q__I;
                    enqueueAction(fi => {
                        ArmyVisuals.ClearTrainingRallyPoint(bSlot);
                    });
                    showToast("Cleared training rally point");
                    return true;
                }
                int stripIdx = rh.StripIndex;
                if (!rh.MinusRect.IsEmpty && rh.MinusRect.Contains(pt)) {
                    enqueueAction(fi => AdjustArmouryQueue(fi, stripIdx, -1));
                    return true;
                }
                if (!rh.PlusRect.IsEmpty && rh.PlusRect.Contains(pt)) {
                    enqueueAction(fi => AdjustArmouryQueue(fi, stripIdx, +1));
                    return true;
                }
                enqueueAction(fi => {
                    if (fi.f_w__B == 2 && stripIdx >= 0 && stripIdx < fi.f_ar__B) {
                        bool isStore = fi.f_e__Arr_B != null && fi.f_q__I >= 1 && fi.f_q__I <= 30 &&
                                       8749 + fi.f_q__I < fi.f_e__Arr_B.Length && (fi.f_e__Arr_B[8749 + fi.f_q__I] & 0xFF) == 6;
                        int cmdCode = (fi.f_r__Arr_B != null && stripIdx < fi.f_r__Arr_B.Length) ? fi.f_r__Arr_B[stripIdx] : -1;
                        if (isStore && cmdCode >= 0 && cmdCode <= 5) {
                            string wName = _tooltips.GetShortString(12 + cmdCode, "WEAPON");
                            int stock = ArmyVisuals.GetLiveWeaponStock(fi, cmdCode);
                            if (stock <= 0) {
                                showToast("No " + wName + " left in Store!");
                                return;
                            }
                            var preSelected = ArmyVisuals.GetSelectedVillagerIds(fi);
                            if (preSelected.Count > 0) {
                                string assignMsg = ArmyVisuals.AssignWeaponToVillagers(
                                    fi, fi.f_q__I, cmdCode, preSelected,
                                    wc => _tooltips.GetShortString(12 + wc, "WEAPON"));
                                fi.m_a___ZZZZ_V(1, 1, 0, 0);
                                fi.f_w__B = 1;
                                DismissBuildingSelection(fi);
                                showToast(assignMsg);
                                return;
                            }
                            fi.f_as__B = (sbyte)stripIdx;
                            fi.f_V__Z = 0;
                            fi.m_ai____V();
                            fi.m_af____V();
                            if (fi.f_w__B == 3) {
                                showToast("Click a villager or drag-box multiple villagers to equip " + wName + "  •  Right-Click to cancel");
                            }
                            return;
                        }

                        fi.f_as__B = (sbyte)stripIdx;
                        fi.f_V__Z = 0;
                        fi.m_ai____V();
                        fi.m_af____V();
                        if (fi.f_w__B == 3) {
                            showToast("Left-Click a target on the map  •  Right-Click to cancel");
                        }
                    }
                });
                return true;
            }
        }

        return true;
    }

    private void ExecuteTribeAction(int code, Action<Action<f>> enqueueAction, Action<string> showToast) {
        if (code == 10) {
            OpenBuildCatalog();
            return;
        }
        if (code == 13) {
            OpenVillagerRoster();
            return;
        }
        if (code == 113) {
            OpenArmyRoster();
            return;
        }
        if (code >= 23 && code <= 25) {
            enqueueAction(fi => {
                fi.f_aq__B = (sbyte)((fi.f_aq__B + 1) % 3);
                fi.f_P__Z = 1;
            });
            return;
        }
        if (code == 11) { // FORM UP!
            CloseMenu();
            enqueueAction(fi => {
                DismissBuildingSelection(fi);
                fi.m_a___ZZZZ_V(1, 1, 0, 0);
                fi.f_O__Z = 0;
                fi.f_M__Z = 1;
                fi.m_l___I_V(2);
                fi.f_s__I = 100;
                fi.m_aJ____V();
            });
            showToast("Form Up! Left-Click a rally point on the map (Right-Click to cancel)");
            return;
        }
        if (code == 14) { // DISMISS
            _liveFormUp = false;
            CloseMenu();
            enqueueAction(fi => {
                fi.f_L__Z = 0;
                fi.f_M__Z = 0;
                if (fi.f_a__Lb_ != null) fi.f_a__Lb_.m_c____V();
                fi.f_P__Z = 1;
            });
            showToast("Warriors dismissed back to normal duties");
            return;
        }
        if (code == 12) { // CALL TO ARMS!
            CloseMenu();
            enqueueAction(fi => {
                DismissBuildingSelection(fi);
                fi.m_a___ZZZZ_V(1, 1, 0, 0);
                fi.f_M__Z = 0;
                fi.f_O__Z = 1;
                fi.m_l___I_V(2);
                fi.f_s__I = 100;
                fi.m_aJ____V();
            });
            showToast("Call to Arms! Left-Click a defense point on the map (Right-Click to cancel)");
            return;
        }
        if (code == 15) { // BACK TO WORK
            _liveCallToArms = false;
            CloseMenu();
            enqueueAction(fi => {
                fi.f_N__Z = 0;
                fi.f_O__Z = 0;
                if (fi.f_a__Lb_ != null) fi.f_a__Lb_.m_c____V();
                ArmyVisuals.CancelCallToArmsArming(fi);
                fi.f_P__Z = 1;
            });
            showToast("Back to Work! Villagers resuming normal duties");
            return;
        }
    }

    private static void AdjustArmouryQueue(f fi, int stripIdx, int delta) {
        if (fi == null || fi.f_s__Arr_B == null || fi.f_r__Arr_B == null || fi.f_a__Arr_Arr_Arr_B == null) return;
        if (stripIdx < 0 || stripIdx >= fi.f_s__Arr_B.Length || stripIdx >= fi.f_r__Arr_B.Length) return;
        int cur = fi.f_s__Arr_B[stripIdx];
        int max = Math.Max(0, (int)fi.f_at__B);
        int next = Math.Max(0, Math.Min(max, cur + delta));
        fi.f_s__Arr_B[stripIdx] = (sbyte)next;
        fi.f_as__B = (sbyte)stripIdx;
        try {
            object[] lvl0 = fi.f_a__Arr_Arr_Arr_B[0] as object[];
            if (lvl0 != null && fi.f_au__B >= 0 && fi.f_au__B < lvl0.Length) {
                sbyte[] row = lvl0[fi.f_au__B] as sbyte[];
                int wCode = fi.f_r__Arr_B[stripIdx];
                if (row != null && wCode >= 0 && wCode < row.Length) {
                    row[wCode] = (sbyte)next;
                }
            }
        } catch { }
    }
}
