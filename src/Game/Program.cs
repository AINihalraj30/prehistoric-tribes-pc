using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

public class RemasterForm : Form {
    [StructLayout(LayoutKind.Sequential)]
    private struct XInputGamepad {
        public ushort Buttons;
        public byte LeftTrigger;
        public byte RightTrigger;
        public short ThumbLX;
        public short ThumbLY;
        public short ThumbRX;
        public short ThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputState {
        public uint PacketNumber;
        public XInputGamepad Gamepad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeIconInfo {
        [MarshalAs(UnmanagedType.Bool)] public bool IsIcon;
        public uint XHotspot;
        public uint YHotspot;
        public IntPtr MaskBitmap;
        public IntPtr ColorBitmap;
    }

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState", CallingConvention = CallingConvention.StdCall)]
    private static extern uint XInputGetState14(uint userIndex, out XInputState state);
    [DllImport("xinput1_3.dll", EntryPoint = "XInputGetState", CallingConvention = CallingConvention.StdCall)]
    private static extern uint XInputGetState13(uint userIndex, out XInputState state);
    [DllImport("xinput9_1_0.dll", EntryPoint = "XInputGetState", CallingConvention = CallingConvention.StdCall)]
    private static extern uint XInputGetState910(uint userIndex, out XInputState state);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetIconInfo(IntPtr icon, out NativeIconInfo info);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconIndirect(ref NativeIconInfo info);
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll")]
    private static extern bool DestroyCursor(IntPtr cursor);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    private const ushort PadDpadUp = 0x0001, PadDpadDown = 0x0002, PadDpadLeft = 0x0004, PadDpadRight = 0x0008;
    private const ushort PadStart = 0x0010, PadBack = 0x0020, PadLeftThumb = 0x0040, PadRightThumb = 0x0080;
    private const ushort PadLeftShoulder = 0x0100, PadRightShoulder = 0x0200, PadA = 0x1000, PadB = 0x2000;
    private const ushort PadX = 0x4000, PadY = 0x8000;
    // Native resolutions — True 16:9 Widescreen (568 x 320 = 1.775:1, zero black bars!)
    // Render a wide off-screen tile cache so camera movement does not force a redraw every tile.
    private const int ClassicW = 240;
    private const int ClassicH = 320;
    private const int WideCols = 46;
    private const int WideRows = 36;
    private const int WideW = 568;   // 568 / 320 = 1.775 (~16:9)
    private const int WideH = 320;
    private const float ZoomDefault = 1.00f;
    private const float ZoomMinFloor = 0.65f;
    private const float ZoomMax = 1.30f;

    // DPI scale computed in constructor (overlay UI never steals 16:9 game viewport height!)
    private readonly float _dpiScale = 1.0f;
    private readonly int TopToolbarH = 38;
    private readonly int BottomStatusH = 28;

    // Display scaling modes (Win32 StretchBlt: 60 FPS in both Crisp and Smooth!)
    private const int ScaleCrisp = 0;  // Razor-sharp COLORONCOLOR (or native HD Pack)
    private const int ScaleSmooth = 1; // Blazing 60 FPS HALFTONE smooth scaling

    private tribes _midlet;
    private JImage _classicScreen;
    private JGraphics _classicGraphics;
    private JImage _wideMapBuffer;
    private JImage _compositeBuffer; // 568 x 320 (or 568*S x 320*S when HD asset pack is loaded)
    private int[] _frontPixels = new int[WideW * WideH];
    private int[] _paintRawCopy = new int[WideW * WideH];
    private Bitmap _frontHdBitmap;
    private Graphics _frontHdGraphics;
    private readonly FastBlitSurface _fastBlit = new FastBlitSurface();
    private int _frontW = WideW;
    private int _frontH = WideH;
    private int _frontPixelW = WideW;
    private int _frontPixelH = WideH;
    private int _uploadedSeq = -1;
    private int _uploadedW = -1;
    private readonly object _frameLock = new object();
    private readonly object _renderLock = new object();

    // View & Remaster state
    private volatile bool _widescreenMode = true;
    private volatile int _scaleMode = ScaleCrisp;
    private volatile bool _revealMapCheat = false;
    private volatile bool _showHelpOverlay = false;
    private volatile bool _showToolbarDrawer = false; // Sleek collapsible prehistoric PC menu bar [F10]
    private volatile bool _edgeScrollEnabled = true;  // Classic PC RTS mouse edge-scrolling!
    private int _edgeScrollDirX = 0;
    private int _edgeScrollDirY = 0;
    private int _hoveredEdgeArrowX = 0;
    private int _hoveredEdgeArrowY = 0;
    private int _pressedEdgeArrowX = 0;
    private int _pressedEdgeArrowY = 0;
    private Rectangle _edgeArrowLeftRect = Rectangle.Empty;
    private Rectangle _edgeArrowRightRect = Rectangle.Empty;
    private Rectangle _edgeArrowTopRect = Rectangle.Empty;
    private Rectangle _edgeArrowBottomRect = Rectangle.Empty;
    private int _pendingUnitPanelPostOrderMode = 0; // 0=none, 1=hide after order, 2=reshow on unit re-click
    private int _pendingUnitPanelUnitId = 0;
    private bool _isFullscreen = false;
    private FormWindowState _prevWinState;
    private FormBorderStyle _prevBorderStyle;
    private Rectangle _prevBounds;

    // Smooth 60 FPS Modern PC RTS Sub-Tile Camera (in virtual world pixels!)
    private volatile int _wideCamX = 0;      // desired tile origin X for next background map render
    private volatile int _wideCamY = 0;      // desired tile origin Y for next background map render
    private volatile int _camPxIntX = 0;     // atomic rounded virtual camera pixel X
    private volatile int _camPxIntY = 0;     // atomic rounded virtual camera pixel Y
    private volatile int _renderedCamX = -1; // buffered tile origin currently rendered in _wideMapBuffer
    private volatile int _renderedCamY = -1;
    private volatile int _renderedCols = 0;  // tile columns currently rendered in _wideMapBuffer
    private volatile int _renderedRows = 0;  // tile rows currently rendered in _wideMapBuffer
    private int _hudMaskCachedBodyH = -1;
    private long _lastInterTickFullRenderMs = 0;
    private sbyte[] _savedD1Scratch = new sbyte[0];
    private sbyte[] _savedE1Scratch = new sbyte[0];
    private float _camPxX = 0f;
    private float _camPxY = 0f;
    private float _camVelX = 0f;
    private float _camVelY = 0f;
    private float _camZoom = ZoomDefault;
    private float _targetCamZoom = ZoomDefault;
    private float _zoomAnchorVx = WideW * 0.5f;
    private float _zoomAnchorVy = WideH * 0.5f;
    private long _lastCamUpdateMs = 0;
    private long _allowAutoSnapUntilMs = 0;
    private readonly HashSet<Keys> _heldCamKeys = new HashSet<Keys>();
    private bool _controllerConnected;
    private int _xinputVersion;
    private ushort _previousControllerButtons;
    private byte _previousLeftTrigger, _previousRightTrigger;
    private Point _controllerPointerClient;
    private bool _controllerPointerInitialized;
    private long _lastControllerPollMs;
    private long _nextDpadRepeatMs;
    private ushort _repeatingDpadButton;
    private float _controllerPanX, _controllerPanY;
    private int _lastWorldCurX = -1;
    private int _lastWorldCurY = -1;
    private int _lastMapState = -1;
    private int _lastRenderedMissionQ = -1;
    private int _lastRenderedMapW = -1;
    private int _lastRenderedMapH = -1;
    private int _lastRenderedGameTickC = -1;
    private volatile int _hoverTileX = 0;
    private volatile int _hoverTileY = 0;
    private sbyte _pendingOrderAnimType = 0;

    // Mouse RTS drag / pan state (UI thread)
    private volatile bool _isRightPanning = false;
    private Point _panStartMouse;
    private float _panStartCamPxX, _panStartCamPxY;

    private volatile bool _isLeftDragging = false;
    private volatile bool _isBoxSelecting = false;
    private Point _dragStartClient;
    private int _dragStartTileX, _dragStartTileY;
    private DateTime _lastLeftClickTime = DateTime.MinValue;
    private int _lastClickTileX = -1, _lastClickTileY = -1;
    private int _lastClickUnitId = 0;
    private int _mouseWheelRemainder;
    private readonly int[][] _unitControlGroups = new int[10][];
    private readonly HashSet<Keys> _controlGroupKeyUps = new HashSet<Keys>();

    private volatile bool _menuUsesSunnySkyBg = true;
    private volatile bool _isInGamePauseDialog = false;
    private readonly int[] _lastClassicMapSnapshot = new int[ClassicW * ClassicH];
    private bool _hasClassicMapSnapshot = false;
    private readonly int[] _hudMapReference = new int[ClassicW * ClassicH];
    private bool _hasHudMapReference = false;
    private readonly bool[] _hudBandWarmMask = new bool[ClassicW * 140];
    private readonly bool[] _hudBandUiMask = new bool[ClassicW * 140];
    private readonly bool[] _dialogUiMask = new bool[ClassicW * ClassicH];
    private readonly bool[] _dialogOutside = new bool[ClassicW * ClassicH];
    private readonly int[] _dialogFloodQueue = new int[ClassicW * ClassicH];
    private readonly int[] _hdDownSampleClassic = new int[ClassicW * ClassicH];
    private int[] _hdDownSampleRef = new int[264 * 360];
    private int[] _hdGameThreadTemp = new int[0];
    private int[] _hdSrcBlitTemp = new int[0];
    private int[] _hdDstBlitTemp = new int[0];
    private int[] _hdPaintCopy = new int[0];
    private int _hdUploadedSeq = -1;
    private int _hdUploadedW = -1;
    private Cursor _gameHandCursor;
    private Bitmap _handCursorBase96;
    private bool _handCursorHas4kArt = false;
    private readonly Dictionary<int, Cursor> _contextualCursorCache = new Dictionary<int, Cursor>();
    private Cursor _currentAppliedCursor = Cursors.Default;

    // Minimap rectangle in virtual 568x320 coords (true 16:9) + screen bounds for docking Menu [F10]
    private Rectangle _minimapRect = new Rectangle(WideW - 94, 6, 88, 70);
    private Rectangle _minimapScreenRect = Rectangle.Empty;
    private volatile bool _isDraggingMinimap = false;

    // ---- In-UI Prehistoric Hover Tooltip System & Modern PC HUD Menu ----
    private readonly GameTooltipSystem _tooltips = new GameTooltipSystem();
    private readonly PrehistoricHudMenu _hudMenu;
    private readonly WidescreenOverlayUi _wideOverlay;
    private Point _lastMouseClient = new Point(-1000, -1000);
    private int _lastEngineAlertCode = 0;
    private Font _jobBadgeFont;
    private int _jobBadgeFontScale = -1;
    private bool _mouseInsideWindow = false;
    private string _activeTooltipKey = null;
    private HoverTooltipInfo _activeTooltip;
    private long _hoverStartMs = 0;
    private const int TooltipDelayMs = 350;
    private const int TooltipFadeMs = 150;

    // ---- Thread-safe Game-Thread Input Pipeline ----
    private const int EvPress = 0, EvRelease = 1, EvTap = 2, EvAction = 3;
    private struct InputEvent {
        public int Kind;
        public int Key;
        public Action<f> Action;
    }
    private readonly ConcurrentQueue<InputEvent> _incoming = new ConcurrentQueue<InputEvent>();
    private readonly HashSet<int> _heldJ2meKeys = new HashSet<int>(); // UI thread only
    private volatile Thread _gameThread;
    private volatile bool _viewDirty = false;
    private volatile bool _cameraFramePending = false;
    private volatile bool _uiChromeDirty = true;
    private int _frameSeq = 0;
    private int _paintedSeq = -1;
    private long _lastInterTickPaintMs = 0;

    // Mouse hover tile target (written on UI thread, consumed on game thread only when mouse moves)
    private volatile bool _hoverDirty = false;
    private volatile int _hoverTargetX = -1;
    private volatile int _hoverTargetY = -1;

    // Animated On-Screen Focus Beacon when selecting a villager from IDLE / Roster
    private volatile int _focusBeaconUnitId = 0;
    private long _focusBeaconStartMs = 0;
    private long _focusBeaconUntilMs = 0;
    private string _focusBeaconLabel = "";
    private const int FocusBeaconDurationMs = 3800;

    // QoL Wave 2 state: Idle cycle, Minimap Raid Pings, Ground Order Feedback, Rally Flag, Shift Waypoints
    private int _idleCycleLastUnitId = 0;
    private struct RaidPing {
        public int TileX;
        public int TileY;
        public long StartMs;
        public long ExpiryMs;
    }
    private readonly List<RaidPing> _raidPings = new List<RaidPing>();
    private readonly object _raidPingLock = new object();
    private readonly int[] _prevPlayerUnitHp = new int[51];
    private readonly int[] _prevPlayerBldHp = new int[31];
    private bool _raidHpInitialized = false;
    private volatile int _lastRaidAlertTileX = -1;
    private volatile int _lastRaidAlertTileY = -1;
    private long _lastRaidAlertUntilMs = 0;
    private long _lastRaidToastMs = 0;

    private readonly List<Point> _queuedWpScratch = new List<Point>(16);
    private volatile int _rallyPlacementBldSlot = 0;
    private volatile bool _hasLiveTribeFlags = false;
    private volatile bool _liveFormUpFlag = false;
    private volatile bool _liveCallToArmsFlag = false;
    private volatile int _liveFormUpX = -1;
    private volatile int _liveFormUpY = -1;

    private void UpdateLiveTribeFlags(f fInst, bool formUp, bool callToArms) {
        if (fInst != null && fInst.f_v__B == 1) {
            _liveFormUpFlag = formUp;
            _liveCallToArmsFlag = callToArms;
            if (formUp && fInst.f_q__Arr_B != null && fInst.f_q__Arr_B.Length >= 2) {
                _liveFormUpX = fInst.f_q__Arr_B[0] & 0xFF;
                _liveFormUpY = fInst.f_q__Arr_B[1] & 0xFF;
            } else if (!formUp) {
                _liveFormUpX = -1;
                _liveFormUpY = -1;
            }
            _hasLiveTribeFlags = true;
        } else {
            _hasLiveTribeFlags = false;
            _liveFormUpFlag = false;
            _liveCallToArmsFlag = false;
            _liveFormUpX = -1;
            _liveFormUpY = -1;
        }
    }

    // Top toolbar buttons
    private struct UiButton {
        public string Id;
        public string Label;
        public Rectangle Rect;
        public Color BgColor;
    }
    private List<UiButton> _toolbarButtons = new List<UiButton>();
    private string _hoveredBtnId = null;
    private volatile string _toastMessage = "Prehistoric Tribes PC Remaster!  [U] Crisp/Smooth  [V] Wide  [F5-F9] Cheats  [H] Controls";
    private long _toastExpiryTicks = DateTime.UtcNow.AddSeconds(8).Ticks;

    // Cached GDI objects (no per-frame allocations)
    private readonly Font _toolbarFont = new Font("Segoe UI", 8f, FontStyle.Bold);
    private readonly Font _statusFont = new Font("Segoe UI", 9f, FontStyle.Regular);
    private readonly Font _statusBoldFont = new Font("Segoe UI", 9f, FontStyle.Bold);
    private readonly Font _cardTitleFont = new Font("Segoe UI", 9.5f, FontStyle.Bold);
    private readonly Font _cardBodyFont = new Font("Segoe UI", 8.5f, FontStyle.Regular);
    private readonly Font _helpFont = new Font("Segoe UI", 9.25f, FontStyle.Regular);
    private readonly StringFormat _centerFormat = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
    private readonly SolidBrush _statusBgBrush = new SolidBrush(Color.FromArgb(28, 24, 18));
    private readonly SolidBrush _toastBgBrush = new SolidBrush(Color.FromArgb(220, 45, 36, 22));
    private readonly SolidBrush _cardBgBrush = new SolidBrush(Color.FromArgb(170, 22, 18, 13));
    private readonly SolidBrush _helpBgBrush = new SolidBrush(Color.FromArgb(242, 28, 23, 17));
    private readonly Pen _toolbarBorderPen = new Pen(Color.FromArgb(110, 90, 60), 1);
    private readonly Pen _statusBorderPen = new Pen(Color.FromArgb(95, 78, 52), 1);
    private readonly Pen _cardBorderPen = new Pen(Color.FromArgb(140, 115, 72), 1);
    private readonly Pen _btnBorderPen = new Pen(Color.FromArgb(130, 110, 78), 1);
    private readonly Pen _helpBorderPen = new Pen(Color.Gold, 2);

    // Native HD/4K minimap bitmap cache (88x70)
    private Bitmap _minimapBmp = new Bitmap(88, 70, PixelFormat.Format32bppArgb);
    private int[] _minimapPixels = new int[88 * 70];

    public RemasterForm() {
        try {
            using (var dg = Graphics.FromHwnd(IntPtr.Zero)) {
                _dpiScale = Math.Max(1.0f, dg.DpiX / 96.0f);
            }
        } catch { _dpiScale = 1.0f; }
        TopToolbarH = (int)Math.Round(34 * _dpiScale);
        BottomStatusH = (int)Math.Round(26 * _dpiScale);

        HdAssetPack.Initialize();
        _hudMenu = new PrehistoricHudMenu(_tooltips);
        _hudMenu.OnSaveSlotRequested = (slot, isQuickSave) => TriggerSaveSlot(slot, isQuickSave);
        _hudMenu.OnLoadSlotRequested = slot => TriggerLoadSlot(slot);
        _hudMenu.OnDeleteSlotRequested = slot => TriggerDeleteSlot(slot);
        _hudMenu.OnCenterCameraOnUnit = (fi, uId) => CenterCameraOnUnit(fi, uId);
        _hudMenu.OnZoomDeltaRequested = delta => {
            f zg = _midlet != null ? _midlet.f_a__Lf_ : null;
            if (zg != null) AdjustCameraZoom(zg, delta, WideW * 0.5f, WideH * 0.5f, true);
        };
        _hudMenu.OnZoomAbsoluteRequested = targetZ => {
            f zg = _midlet != null ? _midlet.f_a__Lf_ : null;
            if (zg != null) SetCameraZoomAbsolute(zg, targetZ, WideW * 0.5f, WideH * 0.5f, false);
        };
        _hudMenu.OnZoomResetRequested = () => {
            f zg = _midlet != null ? _midlet.f_a__Lf_ : null;
            if (zg != null) ResetCameraZoom(zg);
        };
        _hudMenu.OnStartRallyPlacementRequested = bldSlot => {
            _rallyPlacementBldSlot = bldSlot;
            _uiChromeDirty = true;
            ShowToast("Left-Click on map to set Training Rally Point  •  Right-Click or Esc to cancel", 3.5);
        };
        _wideOverlay = new WidescreenOverlayUi();
        _wideOverlay.OnNewGameSlotChosen = (slot, isFreeplay) => StartNewGameInSlot(slot, isFreeplay);
        _wideOverlay.OnNewGamePickerCancelled = () => CancelNativeNewGamePrompt();
        Text = HdAssetPack.HasHdAssets
            ? string.Format("Prehistoric Tribes - PC Edition (HD Pack {0}x: {1}/{2} PNGs)", HdAssetPack.RenderScale, HdAssetPack.LoadedHdFileCount, HdAssetPack.TotalAssets)
            : "Prehistoric Tribes - PC Edition";
        if (HdAssetPack.HasHdAssets) {
            _toastMessage = string.Format("HD Pack {0}x ({1}/{2})  •  [F10] Tools",
                HdAssetPack.RenderScale, HdAssetPack.LoadedHdFileCount, HdAssetPack.TotalAssets);
        } else {
            _toastMessage = "16:9 PC Edition  •  [F10] Tools  •  [F11] Full";
        }

        // Exact 16:9 initial window size — zero black bars from the moment the game launches!
        Rectangle workArea = Screen.PrimaryScreen != null ? Screen.PrimaryScreen.WorkingArea : new Rectangle(0, 0, 1920, 1080);
        int maxW = Math.Max(960, workArea.Width - 80);
        int maxH = Math.Max(540, workArea.Height - 80);
        int initW = Math.Min(maxW, (int)(workArea.Width * 0.80));
        int initH = (int)Math.Round(initW * (double)WideH / WideW);
        if (initH > maxH) {
            initH = maxH;
            initW = (int)Math.Round(initH * (double)WideW / WideH);
        }
        ClientSize = new Size(initW, initH);
        MinimumSize = new Size(800, 450);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(16, 13, 10);
        DoubleBuffered = true;
        KeyPreview = true;

        try {
            string icoPath = Path.Combine(JRuntime.BaseDir, "icon.ico");
            if (File.Exists(icoPath)) Icon = new Icon(icoPath);
        } catch { }

        try { _gameHandCursor = CreateGameHandCursor(); }
        catch { _gameHandCursor = Cursors.Hand; }
        Cursor = _gameHandCursor;
        _currentAppliedCursor = _gameHandCursor;

        _classicScreen = new JImage(ClassicW, ClassicH, true);
        _classicGraphics = _classicScreen.GetGraphics();
        _wideMapBuffer = new JImage(1036, 592, true);
        _compositeBuffer = new JImage(WideW, WideH, true);
        if (HdAssetPack.HasHdAssets) {
            int s = HdAssetPack.RenderScale;
            _frontHdBitmap = new Bitmap(WideW * s, WideH * s, PixelFormat.Format32bppPArgb);
            _frontHdGraphics = Graphics.FromImage(_frontHdBitmap);
            _frontHdGraphics.CompositingMode = CompositingMode.SourceCopy;
        }

        JCanvas.OnRepaintRequested = OnGameRepaint;
        JRuntime.OnTickBoundary = OnGameTickBoundary;
        JRuntime.OnSleepSlice = OnGameSleepSlice;
        JMidlet.OnAppDestroyed = () => {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke((Action)(() => Close())); } catch { }
        };

        var uiTimer = new System.Windows.Forms.Timer { Interval = 16 };
        uiTimer.Tick += (s, e) => {
            PollController();
            f fNow = _midlet != null ? _midlet.f_a__Lf_ : null;
            UpdateMouseCursorVisibility(_lastMouseClient, fNow);
            bool camMoved = UpdateSmoothCamera();
            if (RefreshPendingCameraFrame()) camMoved = true;
            bool tooltipNeedsPaint = UpdateTooltipState();
            long tickNowMs = JRuntime.CurrentTimeMillis();
            if (_focusBeaconUnitId > 0) {
                if (tickNowMs < _focusBeaconUntilMs) {
                    _uiChromeDirty = true;
                } else {
                    _focusBeaconUnitId = 0;
                    _uiChromeDirty = true;
                }
            }
            lock (_raidPingLock) {
                if (_raidPings.Count > 0) {
                    for (int ri = _raidPings.Count - 1; ri >= 0; ri--) {
                        if (tickNowMs >= _raidPings[ri].ExpiryMs) _raidPings.RemoveAt(ri);
                    }
                    _uiChromeDirty = true;
                }
            }
            if (Thread.VolatileRead(ref _frameSeq) != _paintedSeq || _uiChromeDirty || tooltipNeedsPaint || camMoved) {
                _uiChromeDirty = false;
                Invalidate();
            }
        };
        uiTimer.Start();

        Shown += (s, e) => StartGameEngine();
        Deactivate += (s, e) => { ReleaseAllHeldKeys(); _heldCamKeys.Clear(); _controllerPanX = 0; _controllerPanY = 0; _camVelX = 0; _camVelY = 0; _edgeScrollDirX = 0; _edgeScrollDirY = 0; _hoveredEdgeArrowX = 0; _hoveredEdgeArrowY = 0; _pressedEdgeArrowX = 0; _pressedEdgeArrowY = 0; UpdateMouseCursorVisibility(new Point(-1000, -1000), null); };
        MouseLeave += (s, e) => { _mouseInsideWindow = false; _edgeScrollDirX = 0; _edgeScrollDirY = 0; _hoveredEdgeArrowX = 0; _hoveredEdgeArrowY = 0; _pressedEdgeArrowX = 0; _pressedEdgeArrowY = 0; ClearTooltip(); UpdateMouseCursorVisibility(new Point(-1000, -1000), null); };
        Resize += (s, e) => { _uiChromeDirty = true; Invalidate(); };
        FormClosing += (s, e) => {
            JRuntime.OnTickBoundary = null;
            JRuntime.OnSleepSlice = null;
            JCanvas.OnRepaintRequested = null;
            WinMmMidiSynthesizer.StopAll();
            _fastBlit.Dispose();
            if (_wideOverlay != null) _wideOverlay.Dispose();
            if (_hudMenu != null) _hudMenu.Dispose();
            foreach (var kv in _contextualCursorCache) {
                if (kv.Value != null && kv.Value != _gameHandCursor && kv.Value != Cursors.Hand) {
                    try { kv.Value.Dispose(); } catch { }
                }
            }
            _contextualCursorCache.Clear();
            if (_handCursorBase96 != null) { _handCursorBase96.Dispose(); _handCursorBase96 = null; }
            if (_gameHandCursor != null && _gameHandCursor != Cursors.Hand) _gameHandCursor.Dispose();
        };
    }

    private Bitmap BuildHandCursorBaseBitmap(out bool has4kArt) {
        const int size = 96;
        has4kArt = false;
        Bitmap handArt = null;
        Bitmap bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        try {
            string handPath = Path.Combine(JRuntime.BaseDir, "ui_assets", "hand_cursor_4k.png");
            if (!File.Exists(handPath)) handPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ui_assets", "hand_cursor_4k.png");
            if (File.Exists(handPath)) handArt = new Bitmap(handPath);
            using (var g = Graphics.FromImage(bitmap)) {
                g.Clear(Color.Transparent);
                if (handArt != null && handArt.Width >= 1024 && handArt.Height >= 1024) {
                    has4kArt = true;
                    // Original filled hand, prepared as a transparent 4K master.
                    // High-quality downsampling smooths the enlarged cursor edges.
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.DrawImage(handArt, new Rectangle(0, 0, size, size),
                        new Rectangle(0, 0, handArt.Width, handArt.Height), GraphicsUnit.Pixel);
                } else {
                    // Keep a standard hand pointer if the optional HD sheet is absent.
                    g.CompositingMode = CompositingMode.SourceOver;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var fill = new SolidBrush(Color.FromArgb(255, 245, 207, 82)))
                    using (var outline = new Pen(Color.FromArgb(255, 48, 31, 12), 3.5f)) {
                        PointF[] hand = {
                            new PointF(12, 31), new PointF(19, 28), new PointF(20, 9),
                            new PointF(21, 5), new PointF(24, 3), new PointF(28, 3),
                            new PointF(31, 6), new PointF(31, 26), new PointF(36, 22),
                            new PointF(40, 23), new PointF(42, 27), new PointF(46, 25),
                            new PointF(50, 27), new PointF(51, 31), new PointF(54, 30),
                            new PointF(58, 33), new PointF(58, 38), new PointF(55, 49),
                            new PointF(50, 55), new PointF(44, 60), new PointF(33, 61),
                            new PointF(24, 58), new PointF(18, 53), new PointF(14, 46)
                        };
                        using (var path = new GraphicsPath()) {
                            path.AddPolygon(hand);
                            g.FillPath(fill, path);
                            g.DrawPath(outline, path);
                        }
                    }
                }
            }
            return bitmap;
        } finally {
            if (handArt != null) handArt.Dispose();
        }
    }

    private static Cursor CreateCursorFromBitmap(Bitmap bitmap, uint hotX, uint hotY) {
        IntPtr hIcon = IntPtr.Zero;
        IntPtr hCursor = IntPtr.Zero;
        NativeIconInfo info = new NativeIconInfo();
        try {
            hIcon = bitmap.GetHicon();
            if (hIcon == IntPtr.Zero || !GetIconInfo(hIcon, out info))
                throw new InvalidOperationException("Unable to read custom hand cursor bitmap.");
            info.IsIcon = false;
            info.XHotspot = hotX;
            info.YHotspot = hotY;
            hCursor = CreateIconIndirect(ref info);
            if (hCursor == IntPtr.Zero) throw new InvalidOperationException("Unable to create custom hand cursor.");
            Cursor result = new Cursor(hCursor);
            hCursor = IntPtr.Zero;
            return result;
        } finally {
            if (info.MaskBitmap != IntPtr.Zero) DeleteObject(info.MaskBitmap);
            if (info.ColorBitmap != IntPtr.Zero) DeleteObject(info.ColorBitmap);
            if (hIcon != IntPtr.Zero) DestroyIcon(hIcon);
            if (hCursor != IntPtr.Zero) DestroyCursor(hCursor);
        }
    }

    private Cursor CreateGameHandCursor() {
        _handCursorBase96 = BuildHandCursorBaseBitmap(out _handCursorHas4kArt);
        uint hx = _handCursorHas4kArt ? 19u : 25u;
        uint hy = _handCursorHas4kArt ? 8u : 5u;
        Cursor baseCur = CreateCursorFromBitmap(_handCursorBase96, hx, hy);
        _contextualCursorCache[0] = baseCur;
        return baseCur;
    }

    // Builds a 96x96 OS cursor combining the 4K hand, optional J2ME active/hostile halo outline
    // (Anim 33 yellow = unit selected, Anim 34 red = hostile/hunt), and optional authentic HD
    // contextual action badge (Wood/Stone/Food/Bones/Build/Sprint) in the bottom-right corner.
    private Bitmap BuildContextualCursorBitmap(int handMode, Bitmap badgeBmp) {
        const int size = 96;
        Bitmap dst = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        if (_handCursorBase96 == null) return dst;

        if (handMode == 1 || handMode == 2) {
            int[] srcPx = new int[size * size];
            BitmapData sbd = _handCursorBase96.LockBits(new Rectangle(0, 0, size, size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try { Marshal.Copy(sbd.Scan0, srcPx, 0, srcPx.Length); }
            finally { _handCursorBase96.UnlockBits(sbd); }

            int[] haloPx = new int[size * size];
            int hr = (handMode == 2) ? 255 : 255;
            int hg = (handMode == 2) ? 38 : 244;
            int hb = (handMode == 2) ? 26 : 138;
            const int radius = 3;
            const int r2Max = 10;
            for (int y = 0; y < size; y++) {
                int row = y * size;
                for (int x = 0; x < size; x++) {
                    int maxA = 0;
                    for (int dy = -radius; dy <= radius; dy++) {
                        int sy = y + dy;
                        if (sy < 0 || sy >= size) continue;
                        int sRow = sy * size;
                        int dy2 = dy * dy;
                        for (int dx = -radius; dx <= radius; dx++) {
                            if (dx * dx + dy2 > r2Max) continue;
                            int sx = x + dx;
                            if (sx < 0 || sx >= size) continue;
                            int a = (srcPx[sRow + sx] >> 24) & 0xFF;
                            if (a > maxA) {
                                maxA = a;
                                if (maxA == 255) break;
                            }
                        }
                        if (maxA == 255) break;
                    }
                    if (maxA > 16) {
                        haloPx[row + x] = (maxA << 24) | (hr << 16) | (hg << 8) | hb;
                    }
                }
            }
            BitmapData dbd = dst.LockBits(new Rectangle(0, 0, size, size), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try { Marshal.Copy(haloPx, 0, dbd.Scan0, haloPx.Length); }
            finally { dst.UnlockBits(dbd); }
        }

        using (var g = Graphics.FromImage(dst)) {
            g.CompositingMode = CompositingMode.SourceOver;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(_handCursorBase96, 0, 0, size, size);

            if (badgeBmp != null && badgeBmp.Width > 0 && badgeBmp.Height > 0) {
                const int boxSize = 40;
                float scale = Math.Min((float)boxSize / badgeBmp.Width, (float)boxSize / badgeBmp.Height);
                int dw = Math.Max(14, (int)Math.Round(badgeBmp.Width * scale));
                int dh = Math.Max(14, (int)Math.Round(badgeBmp.Height * scale));
                int bx = size - dw - 2;
                int by = size - dh - 2;

                // Subtle dark backing pill/shadow so the resource or action icon reads cleanly on every terrain
                using (var shadowAttr = new ImageAttributes()) {
                    ColorMatrix cm = new ColorMatrix(new float[][] {
                        new float[] { 0f, 0f, 0f, 0f, 0f },
                        new float[] { 0f, 0f, 0f, 0f, 0f },
                        new float[] { 0f, 0f, 0f, 0f, 0f },
                        new float[] { 0f, 0f, 0f, 0.72f, 0f },
                        new float[] { 0f, 0f, 0f, 0f, 1f }
                    });
                    shadowAttr.SetColorMatrix(cm);
                    g.DrawImage(badgeBmp, new Rectangle(bx + 2, by + 2, dw, dh), 0, 0, badgeBmp.Width, badgeBmp.Height, GraphicsUnit.Pixel, shadowAttr);
                    g.DrawImage(badgeBmp, new Rectangle(bx - 1, by + 1, dw, dh), 0, 0, badgeBmp.Width, badgeBmp.Height, GraphicsUnit.Pixel, shadowAttr);
                }
                g.DrawImage(badgeBmp, new Rectangle(bx, by, dw, dh), 0, 0, badgeBmp.Width, badgeBmp.Height, GraphicsUnit.Pixel);
            }
        }
        return dst;
    }

    // Matches original J2ME f.m_c___II_V selected-unit counter drawn below the hand cursor
    public static int ComputeSelectedUnitCount(f fInst) {
        if (fInst == null || fInst.f_v__B != 1 || fInst.f_w__B != 1 || fInst.f_e__Arr_B == null) return 0;
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 1969) return 0;
        if (fInst.f_k__B >= 1 && fInst.f_k__B <= 50) {
            return (fe[1919 + fInst.f_k__B] & 0xFF) > 0 ? 1 : 0;
        }
        int grp = fInst.f_F__B;
        if (grp >= 0 && fInst.f_a__Arr_Arr_B != null && grp < fInst.f_a__Arr_Arr_B.Length) {
            sbyte[] arr = fInst.f_a__Arr_Arr_B[grp] as sbyte[];
            if (arr != null) {
                int count = 0;
                for (int i = 0; i < arr.Length; i++) {
                    int uid = arr[i] & 0xFF;
                    if (uid >= 1 && uid <= 50 && (fe[1919 + uid] & 0xFF) > 0) count++;
                }
                return count;
            }
        }
        return 0;
    }

    private void DrawSelectedCountBelowCursor(Graphics g, f fInst) {
        if (fInst == null || fInst.f_v__B != 1 || !_mouseInsideWindow || _isRightPanning || _showHelpOverlay || _hoveredBtnId != null || fInst.f_w__B == 3) {
            return;
        }
        if (_hudMenu != null && ((_widescreenMode && fInst.f_v__B == 1) || _hudMenu.Mode == HudMenuMode.SaveSlots) && _hudMenu.ContainsPoint(_lastMouseClient)) {
            return;
        }
        int vx, vy;
        if (ClientToVirtual(_lastMouseClient, out vx, out vy)) {
            int hudX = _widescreenMode ? (WideW - ClassicW) / 2 : 0;
            int topH, botH;
            ComputeActiveHudBands(fInst, out topH, out botH);
            bool bottomUnit = HasBottomUnitPanel(fInst);
            bool overTopHud = (!bottomUnit && topH > 0 && vx >= hudX && vx < hudX + ClassicW && vy < topH);
            bool overUnitPanel = (bottomUnit && GetUnitPanelVirtualRect(fInst, 50).Contains(vx, vy));
            bool overBotHud = (!_widescreenMode && botH > 0 && vx >= hudX && vx < hudX + ClassicW && vy >= ClassicH - botH);
            bool overMinimap = _widescreenMode && _minimapRect.Contains(vx, vy);
            bool actionStripOpen = (!_widescreenMode && (fInst.f_w__B == 2 || fInst.f_w__B == 4));
            if (overMinimap || overTopHud || overUnitPanel || overBotHud || actionStripOpen) return;
        }

        int selCount = ComputeSelectedUnitCount(fInst);
        if (selCount <= 0) return;

        int curW = Math.Max(32, Cursor.Size.Width);
        int curH = Math.Max(32, Cursor.Size.Height);
        string txt = selCount.ToString();
        float emSize = Math.Max(13f, 15f * _dpiScale);

        var prevSmooth = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        try {
            using (var gp = new GraphicsPath()) {
                gp.AddString(txt, FontFamily.GenericSansSerif, (int)FontStyle.Bold, emSize, PointF.Empty, StringFormat.GenericDefault);
                RectangleF bounds = gp.GetBounds();
                float cx = _lastMouseClient.X + curW * 0.28f;
                float cy = _lastMouseClient.Y + curH * 0.86f;
                cx = Math.Max(4f, Math.Min(ClientSize.Width - bounds.Width - 6f, cx));
                cy = Math.Max(4f, Math.Min(ClientSize.Height - bounds.Height - 6f, cy));
                using (var mx = new Matrix()) {
                    mx.Translate(cx - bounds.X, cy - bounds.Y);
                    gp.Transform(mx);
                }
                using (var outline = new Pen(Color.FromArgb(245, 34, 18, 6), Math.Max(2.8f, 3.2f * _dpiScale)))
                using (var fill = new SolidBrush(Color.FromArgb(255, 255, 226, 74))) {
                    outline.LineJoin = LineJoin.Round;
                    g.DrawPath(outline, gp);
                    g.FillPath(fill, gp);
                }
            }
        } finally {
            g.SmoothingMode = prevSmooth;
        }
    }

    // Exact match to original J2ME f.m_c___II_V (TranspiledGame.cs lines 92418-92448 and 92768-92862):
    // determines hand outline state (0=normal, 1=unit selected yellow, 2=hostile/hunt red)
    // and contextual action badge (44=Wood, 45=Stone, 43=Food/Hunt, 46=Bones, 41=Friendly Building, 47=Sprint).
    private void ComputeHoverCursorState(f fInst, out int handMode, out int badgeAnim) {
        handMode = 0;
        badgeAnim = 0;
        if (fInst == null || fInst.f_v__B != 1 || fInst.f_w__B != 1) return;
        if (fInst.f_c__Arr_Arr_B == null) { handMode = 1; return; }

        int tx = _hoverTileX;
        int ty = _hoverTileY;
        int mapW = GetWorldTileWidth(fInst);
        int mapH = GetWorldTileHeight(fInst);
        if (tx < 0 || tx >= mapW || ty < 0 || ty >= mapH) { handMode = 1; return; }

        sbyte[] row = fInst.f_c__Arr_Arr_B[ty] as sbyte[];
        if (row == null || tx >= row.Length) { handMode = 1; return; }

        sbyte fog = (fInst.f_s__Z != 0) ? (sbyte)0 : fInst.m_a___II_B(tx, ty);
        sbyte obj = row[tx];
        sbyte[] fe = fInst.f_e__Arr_B;

        // 1. Hand outline color (Anim 33 yellow vs Anim 34 red hostile/hunt)
        bool isHostile = false;
        if (fog == 0) {
            if (f.m_b___I_B(obj) == 1 || f.m_b___I_Z(obj) != 0) {
                isHostile = true;
            } else if (f.m_a___I_B(obj) == 1 && fe != null) {
                int idx = 7979 + obj;
                if (idx >= 0 && idx < fe.Length && (fe[idx] & 2) == 0) {
                    isHostile = true;
                }
            }
        }
        handMode = isHostile ? 2 : 1;

        // 2. Contextual action badge icon (Anim 41, 43, 44, 45, 46, 47)
        if (fInst.f_q__Z != 0 && (fInst.f_aa__B != 0 || _pendingOrderAnimType != 0)) {
            badgeAnim = 47; // Sprint / Run feet
            return;
        }
        if (fog == 2) return; // Unexplored black fog hides resource/object hints

        if (obj == -124) {
            badgeAnim = 44; // Wood (trees)
        } else if (obj == -125) {
            badgeAnim = 45; // Stone (rocks)
        } else if (f.m_b___I_B(obj) == 0 && fe != null) {
            int bIdx = 8749 + (-obj);
            if (bIdx >= 0 && bIdx < fe.Length && fe[bIdx] != 10) {
                badgeAnim = 41; // Friendly building (enter / build / repair)
            }
        } else if (f.m_c___I_Z(obj) != 0 && fe != null) {
            int depIdx = 9833 + (obj + 61) * -1;
            if (depIdx >= 0 && depIdx < fe.Length && fe[depIdx] == 7) {
                badgeAnim = 46; // Bones deposit
            } else {
                badgeAnim = 43; // Food / Berries deposit
            }
        } else if (f.m_b___I_Z(obj) != 0 && fog == 0) {
            badgeAnim = 43; // Wild animal (Hunt -> Meat)
        }
    }

    private Cursor ResolveContextualMapCursor(f fInst) {
        Cursor fallback = _gameHandCursor ?? Cursors.Hand;
        if (_handCursorBase96 == null || fInst == null || fInst.f_v__B != 1 || fInst.f_w__B == 3) {
            return fallback;
        }

        int handMode, badgeAnim;
        ComputeHoverCursorState(fInst, out handMode, out badgeAnim);

        Bitmap badgeBmp = (badgeAnim != 0 && _hudMenu != null) ? _hudMenu.GetCursorBadgeBitmap(badgeAnim) : null;
        int effectiveBadge = (badgeBmp != null) ? badgeAnim : 0;
        int cacheKey = handMode * 100 + effectiveBadge;

        Cursor cached;
        if (_contextualCursorCache.TryGetValue(cacheKey, out cached) && cached != null) {
            return cached;
        }

        try {
            uint hx = _handCursorHas4kArt ? 19u : 25u;
            uint hy = _handCursorHas4kArt ? 8u : 5u;
            using (Bitmap bmp = BuildContextualCursorBitmap(handMode, badgeBmp)) {
                Cursor created = CreateCursorFromBitmap(bmp, hx, hy);
                _contextualCursorCache[cacheKey] = created;
                return created;
            }
        } catch {
            return fallback;
        }
    }

    private uint ReadXInputState(out XInputState state) {
        state = new XInputState();
        if (_xinputVersion == 4) return 1167;
        if (_xinputVersion == 1) { try { return XInputGetState14(0, out state); } catch { _xinputVersion = 0; } }
        if (_xinputVersion == 2) { try { return XInputGetState13(0, out state); } catch { _xinputVersion = 0; } }
        if (_xinputVersion == 3) { try { return XInputGetState910(0, out state); } catch { _xinputVersion = 0; } }
        try { uint result = XInputGetState14(0, out state); _xinputVersion = 1; return result; } catch { }
        try { uint result = XInputGetState13(0, out state); _xinputVersion = 2; return result; } catch { }
        try { uint result = XInputGetState910(0, out state); _xinputVersion = 3; return result; } catch { }
        _xinputVersion = 4;
        return 1167; // ERROR_DEVICE_NOT_CONNECTED / no XInput runtime available
    }

    private static float NormalizeThumb(short value, int deadZone) {
        int magnitude = Math.Abs((int)value);
        if (magnitude <= deadZone) return 0f;
        float scaled = (float)(magnitude - deadZone) / (32767 - deadZone);
        scaled = Math.Min(1f, scaled);
        return value < 0 ? -scaled : scaled;
    }

    private void PollController() {
        XInputState state;
        if (ReadXInputState(out state) != 0) {
            if (_controllerConnected) ShowToast("Controller disconnected");
            _controllerConnected = false;
            _controllerPanX = _controllerPanY = 0f;
            _previousControllerButtons = 0;
            _controllerPointerInitialized = false;
            _repeatingDpadButton = 0;
            _previousLeftTrigger = _previousRightTrigger = 0;
            _uiChromeDirty = true;
            return;
        }

        if (!_controllerConnected) {
            _controllerConnected = true;
            _controllerPointerClient = _mouseInsideWindow ? _lastMouseClient : new Point(ClientSize.Width / 2, ClientSize.Height / 2);
            _controllerPointerInitialized = true;
            if (!_mouseInsideWindow) {
                _mouseInsideWindow = true;
                _lastMouseClient = _controllerPointerClient;
                Cursor.Position = PointToScreen(_controllerPointerClient);
            }
            ShowToast("XInput controller connected  •  Left stick: camera  •  Right stick: pointer  •  H: controls");
            _uiChromeDirty = true;
        }

        ushort buttons = state.Gamepad.Buttons;
        if (!Focused) {
            _previousControllerButtons = buttons;
            _previousLeftTrigger = state.Gamepad.LeftTrigger;
            _previousRightTrigger = state.Gamepad.RightTrigger;
            _controllerPanX = _controllerPanY = 0f;
            return;
        }

        long now = JRuntime.CurrentTimeMillis();
        float dt = _lastControllerPollMs == 0 ? 0.016f : Math.Min(0.05f, Math.Max(0.004f, (now - _lastControllerPollMs) / 1000f));
        _lastControllerPollMs = now;
        _controllerPanX = NormalizeThumb(state.Gamepad.ThumbLX, 7849);
        _controllerPanY = -NormalizeThumb(state.Gamepad.ThumbLY, 7849);

        float pointerX = NormalizeThumb(state.Gamepad.ThumbRX, 8689);
        float pointerY = -NormalizeThumb(state.Gamepad.ThumbRY, 8689);
        if (pointerX != 0f || pointerY != 0f) {
            if (!_controllerPointerInitialized) {
                _controllerPointerClient = _lastMouseClient;
                _controllerPointerInitialized = true;
            }
            int x = Math.Max(0, Math.Min(Math.Max(0, ClientSize.Width - 1), _controllerPointerClient.X + (int)Math.Round(pointerX * 760f * dt)));
            int y = Math.Max(0, Math.Min(Math.Max(0, ClientSize.Height - 1), _controllerPointerClient.Y + (int)Math.Round(pointerY * 760f * dt)));
            if (x != _controllerPointerClient.X || y != _controllerPointerClient.Y) {
                _controllerPointerClient = new Point(x, y);
                Cursor.Position = PointToScreen(_controllerPointerClient);
            }
        }

        ushort pressed = (ushort)(buttons & ~_previousControllerButtons);
        if ((pressed & PadA) != 0) ControllerPrimaryAction();
        if ((pressed & PadB) != 0) ControllerSecondaryAction();
        if ((pressed & PadX) != 0) EnqueueKeyTap(-6);
        if ((pressed & PadY) != 0) EnqueueKeyTap(51);
        if ((pressed & PadStart) != 0) {
            f game = _midlet != null ? _midlet.f_a__Lf_ : null;
            if (game != null && game.f_v__B == 1) ToggleGamePause();
            else EnqueueKeyTap(53);
        }
        if ((pressed & PadBack) != 0) { _showHelpOverlay = !_showHelpOverlay; _uiChromeDirty = true; }
        if ((pressed & PadLeftThumb) != 0) ExecuteToolbarAction("HOME");
        if ((pressed & PadLeftShoulder) != 0) ExecuteToolbarAction("PREV");
        if ((pressed & PadRightShoulder) != 0) ExecuteToolbarAction("NEXT");
        if (state.Gamepad.LeftTrigger >= 30 && _previousLeftTrigger < 30) StepGameSpeed(-1);
        if (state.Gamepad.RightTrigger >= 30 && _previousRightTrigger < 30) StepGameSpeed(1);

        PollControllerDpad(buttons, now);
        _previousControllerButtons = buttons;
        _previousLeftTrigger = state.Gamepad.LeftTrigger;
        _previousRightTrigger = state.Gamepad.RightTrigger;
    }

    private void PollControllerDpad(ushort buttons, long now) {
        ushort current = 0;
        if ((buttons & PadDpadUp) != 0) current = PadDpadUp;
        else if ((buttons & PadDpadDown) != 0) current = PadDpadDown;
        else if ((buttons & PadDpadLeft) != 0) current = PadDpadLeft;
        else if ((buttons & PadDpadRight) != 0) current = PadDpadRight;
        if (current == 0) { _repeatingDpadButton = 0; return; }
        if (current != _repeatingDpadButton || now >= _nextDpadRepeatMs) {
            int key = current == PadDpadUp ? 50 : current == PadDpadDown ? 56 : current == PadDpadLeft ? 52 : 54;
            EnqueueKeyTap(key);
            _repeatingDpadButton = current;
            _nextDpadRepeatMs = now + 175;
        }
    }

    private void ControllerPrimaryAction() {
        f game = _midlet != null ? _midlet.f_a__Lf_ : null;
        if (game != null && game.f_v__B == 1) {
            Point p = _controllerPointerInitialized ? _controllerPointerClient : _lastMouseClient;
            OnMouseDown(new MouseEventArgs(MouseButtons.Left, 1, p.X, p.Y, 0));
            OnMouseUp(new MouseEventArgs(MouseButtons.Left, 1, p.X, p.Y, 0));
        } else EnqueueKeyTap(53);
    }

    private void ControllerSecondaryAction() {
        f game = _midlet != null ? _midlet.f_a__Lf_ : null;
        if (game != null && game.f_v__B == 1) {
            Point p = _controllerPointerInitialized ? _controllerPointerClient : _lastMouseClient;
            OnMouseDown(new MouseEventArgs(MouseButtons.Right, 1, p.X, p.Y, 0));
            OnMouseUp(new MouseEventArgs(MouseButtons.Right, 1, p.X, p.Y, 0));
        } else EnqueueKeyTap(-7);
    }

    private void StepGameSpeed(int direction) {
        float current = JRuntime.GameSpeedMultiplier;
        if (direction > 0) JRuntime.GameSpeedMultiplier = current < 1.5f ? 2f : 4f;
        else JRuntime.GameSpeedMultiplier = current > 3f ? 2f : 1f;
        if (Math.Abs(current - JRuntime.GameSpeedMultiplier) < 0.01f) return;
        _uiChromeDirty = true;
        ShowToast("Game Speed: " + JRuntime.GameSpeedMultiplier.ToString("0.#") + "x");
    }

    private float GetMinZoomForMap(f fInst) {
        if (fInst == null) return ZoomMinFloor;
        int mapW = GetWorldTileWidth(fInst);
        int mapH = GetWorldTileHeight(fInst);
        float minW = (float)WideW / Math.Max(1f, mapW * 22f);
        float minH = (float)WideH / Math.Max(1f, mapH * 16f);
        float bufMinW = (float)WideW / Math.Max(1f, _wideMapBuffer.Width - 22f);
        float bufMinH = (float)WideH / Math.Max(1f, _wideMapBuffer.Height - 16f);
        float bound = Math.Max(ZoomMinFloor, Math.Max(Math.Max(minW, minH), Math.Max(bufMinW, bufMinH)));
        return Math.Min(1.0f, bound);
    }

    private float GetEffectiveZoom(f fInst) {
        if (!_widescreenMode || fInst == null || fInst.f_v__B != 1) return 1.0f;
        float minZ = GetMinZoomForMap(fInst);
        if (_camZoom < minZ) _camZoom = minZ;
        if (_camZoom > ZoomMax) _camZoom = ZoomMax;
        return _camZoom;
    }

    private void GetViewWorldSize(f fInst, out int viewW, out int viewH) {
        int mapW = GetWorldTileWidth(fInst);
        int mapH = GetWorldTileHeight(fInst);
        float z = GetEffectiveZoom(fInst);
        int maxBufW = Math.Max(WideW, _wideMapBuffer.Width - 22);
        int maxBufH = Math.Max(WideH, _wideMapBuffer.Height - 16);
        viewW = Math.Max(1, Math.Min(mapW * 22, Math.Min(maxBufW, (int)Math.Round(WideW / z))));
        viewH = Math.Max(1, Math.Min(mapH * 16, Math.Min(maxBufH, (int)Math.Round(WideH / z))));
    }

    private static void GetDynamicRenderTiles(f fInst, int viewW, int viewH, out int cols, out int rows) {
        int mapW = GetWorldTileWidth(fInst);
        int mapH = GetWorldTileHeight(fInst);
        int minCols = Math.Max(28, (viewW + 21) / 22 + 4);
        int minRows = Math.Max(22, (viewH + 15) / 16 + 3);
        cols = Math.Min(mapW, Math.Min(WideCols, minCols));
        rows = Math.Min(mapH, Math.Min(WideRows, minRows));
    }

    private void ApplyZoomStepAnchored(f fInst, float newZoom, float anchorVx, float anchorVy) {
        if (fInst == null || !_widescreenMode || fInst.f_v__B != 1) return;
        float prevZ = GetEffectiveZoom(fInst);
        float worldAnchorX = _camPxX + anchorVx / prevZ;
        float worldAnchorY = _camPxY + anchorVy / prevZ;
        float minZ = GetMinZoomForMap(fInst);
        _camZoom = Math.Max(minZ, Math.Min(ZoomMax, newZoom));
        float curZ = GetEffectiveZoom(fInst);
        SetCameraPixels(fInst, worldAnchorX - anchorVx / curZ, worldAnchorY - anchorVy / curZ);
        TriggerCameraPresentation(fInst);
    }

    private void AdjustCameraZoom(f fInst, float delta, float anchorVx, float anchorVy, bool showToast) {
        if (fInst == null || !_widescreenMode || fInst.f_v__B != 1) return;
        float minZ = GetMinZoomForMap(fInst);
        float clampedTarget = Math.Max(minZ, Math.Min(ZoomMax, _targetCamZoom + delta));
        if (Math.Abs(clampedTarget - 1.0f) < 0.04f) clampedTarget = 1.0f;
        _targetCamZoom = clampedTarget;
        _zoomAnchorVx = Math.Max(0f, Math.Min(WideW, anchorVx));
        _zoomAnchorVy = Math.Max(0f, Math.Min(WideH, anchorVy));
        if (showToast) {
            int pct = (int)Math.Round(_targetCamZoom * 100f);
            ShowToast(string.Format("Zoom: {0}%  •  Scroll while Zoom selected  •  [Z] Reset", pct), 1.6);
        }
        _uiChromeDirty = true;
    }

    private void SetCameraZoomAbsolute(f fInst, float targetZoom, float anchorVx, float anchorVy, bool showToast) {
        if (fInst == null || !_widescreenMode || fInst.f_v__B != 1) return;
        float minZ = GetMinZoomForMap(fInst);
        float clamped = Math.Max(minZ, Math.Min(ZoomMax, targetZoom));
        if (Math.Abs(clamped - 1.0f) < 0.025f) clamped = 1.0f;
        _targetCamZoom = clamped;
        _zoomAnchorVx = Math.Max(0f, Math.Min(WideW, anchorVx));
        _zoomAnchorVy = Math.Max(0f, Math.Min(WideH, anchorVy));
        if (showToast) {
            int pct = (int)Math.Round(_targetCamZoom * 100f);
            ShowToast(string.Format("Zoom: {0}%  •  Scroll while Zoom selected  •  [Z] Reset", pct), 1.6);
        }
        _uiChromeDirty = true;
    }

    private void ResetCameraZoom(f fInst) {
        if (!_widescreenMode || fInst == null || fInst.f_v__B != 1) return;
        _targetCamZoom = ZoomDefault;
        _zoomAnchorVx = WideW * 0.5f;
        _zoomAnchorVy = WideH * 0.5f;
        ShowToast("Zoom: 100% (Default)", 1.6);
        _uiChromeDirty = true;
    }

    private void ResetZoomImmediate() {
        _camZoom = ZoomDefault;
        _targetCamZoom = ZoomDefault;
        _zoomAnchorVx = WideW * 0.5f;
        _zoomAnchorVy = WideH * 0.5f;
    }

    private void SetCameraPixels(f fInst, float px, float py) {
        if (fInst == null) return;
        int mapW = GetWorldTileWidth(fInst);
        int mapH = GetWorldTileHeight(fInst);
        int effPixelsW, effPixelsH;
        GetViewWorldSize(fInst, out effPixelsW, out effPixelsH);
        float maxPxX = Math.Max(0, mapW * 22 - effPixelsW);
        float maxPxY = Math.Max(0, mapH * 16 - effPixelsH);
        _camPxX = Math.Max(0f, Math.Min(maxPxX, px));
        _camPxY = Math.Max(0f, Math.Min(maxPxY, py));
        int ipx = (int)Math.Round(_camPxX);
        int ipy = (int)Math.Round(_camPxY);
        _camPxIntX = ipx;
        _camPxIntY = ipy;

        int cols, rows;
        GetDynamicRenderTiles(fInst, effPixelsW, effPixelsH, out cols, out rows);
        int maxTileX = Math.Max(0, mapW - cols);
        int maxTileY = Math.Max(0, mapH - rows);
        int maxOffsetX = Math.Max(0, Math.Min(cols * 22 - effPixelsW, _wideMapBuffer.Width - 11 - effPixelsW));
        int maxOffsetY = Math.Max(0, Math.Min(rows * 16 - effPixelsH, _wideMapBuffer.Height - 8 - effPixelsH));

        int tileX = _wideCamX;
        int tileY = _wideCamY;
        int offsetX = ipx - tileX * 22;
        int offsetY = ipy - tileY * 16;

        // Pre-trigger background re-renders with generous lookahead runway so smooth 60 FPS
        // sub-tile slicing keeps running seamlessly while the next tile window renders.
        int lowX = Math.Min(55, maxOffsetX / 4);
        int highX = maxOffsetX - lowX;
        int lowY = Math.Min(32, maxOffsetY / 4);
        int highY = maxOffsetY - lowY;

        if (_renderedCamX < 0 || _renderedCols < cols || tileX < 0 || tileX > maxTileX || offsetX < 0 || offsetX > maxOffsetX) {
            int desiredX = maxOffsetX / 2;
            tileX = Math.Max(0, Math.Min(maxTileX, (int)Math.Floor((ipx - desiredX) / 22.0)));
        } else if (offsetX > highX && tileX < maxTileX) {
            int desiredX = (maxOffsetX > 44) ? Math.Min(highX - 1, lowX + 22) : (maxOffsetX / 2);
            tileX = Math.Max(0, Math.Min(maxTileX, (int)Math.Floor((ipx - desiredX) / 22.0)));
        } else if (offsetX < lowX && tileX > 0) {
            int desiredX = (maxOffsetX > 44) ? Math.Max(lowX + 1, highX - 22) : (maxOffsetX / 2);
            tileX = Math.Max(0, Math.Min(maxTileX, (int)Math.Floor((ipx - desiredX) / 22.0)));
        }

        if (_renderedCamY < 0 || _renderedRows < rows || tileY < 0 || tileY > maxTileY || offsetY < 0 || offsetY > maxOffsetY) {
            int desiredY = maxOffsetY / 2;
            tileY = Math.Max(0, Math.Min(maxTileY, (int)Math.Floor((ipy - desiredY) / 16.0)));
        } else if (offsetY > highY && tileY < maxTileY) {
            int desiredY = (maxOffsetY > 32) ? Math.Min(highY - 1, lowY + 16) : (maxOffsetY / 2);
            tileY = Math.Max(0, Math.Min(maxTileY, (int)Math.Floor((ipy - desiredY) / 16.0)));
        } else if (offsetY < lowY && tileY > 0) {
            int desiredY = (maxOffsetY > 32) ? Math.Max(lowY + 1, highY - 16) : (maxOffsetY / 2);
            tileY = Math.Max(0, Math.Min(maxTileY, (int)Math.Floor((ipy - desiredY) / 16.0)));
        }

        _wideCamX = tileX;
        _wideCamY = tileY;
    }

    // f_c__S / f_d__S hold the active playable valley bounds (e.g. 40x32 in Mission 1 Part 1,
    // expanding to f_e__S x f_f__S via f.m_c____V() when the next valley unlocks).
    // f.m_u____V() clips units, tree canopies, and Fog of War strictly at f_c__S / f_d__S,
    // so clamping the camera, minimap, and clicks to f_c__S / f_d__S keeps units visible and
    // prevents panning past the fog boundary into locked un-fogged regions.
    private static int GetWorldTileWidth(f fInst) {
        if (fInst == null) return 1;
        int w = (int)fInst.f_c__S;
        if (w <= 0) w = (int)fInst.f_e__S;
        return Math.Max(1, w);
    }

    private static int GetWorldTileHeight(f fInst) {
        if (fInst == null) return 1;
        int h = (int)fInst.f_d__S;
        if (h <= 0) h = (int)fInst.f_f__S;
        return Math.Max(1, h);
    }

    private bool TryComputeRenderedSlice(f fInst, out int sx, out int sy, out int effPixelsW, out int effPixelsH) {
        sx = 11; sy = 8; effPixelsW = 0; effPixelsH = 0;
        if (fInst == null) return false;
        int rCamX = _renderedCamX;
        int rCamY = _renderedCamY;
        int rCols = _renderedCols;
        int rRows = _renderedRows;
        if (rCamX < 0 || rCamY < 0 || rCols <= 0 || rRows <= 0) return false;

        int mapW = GetWorldTileWidth(fInst);
        int mapH = GetWorldTileHeight(fInst);
        if (rCamX + rCols > mapW || rCamY + rRows > mapH) return false;

        GetViewWorldSize(fInst, out effPixelsW, out effPixelsH);
        int maxSubX = Math.Min(rCols * 22 - effPixelsW, _wideMapBuffer.Width - 11 - effPixelsW);
        int maxSubY = Math.Min(rRows * 16 - effPixelsH, _wideMapBuffer.Height - 8 - effPixelsH);
        if (maxSubX < 0 || maxSubY < 0) return false;

        int subX = _camPxIntX - rCamX * 22;
        int subY = _camPxIntY - rCamY * 16;
        if (subX < 0 || subX > maxSubX || subY < 0 || subY > maxSubY) return false;

        sx = 11 + subX;
        sy = 8 + subY;
        return true;
    }

    private void GetClampedRenderedSlice(f fInst, out int sx, out int sy, out int effPixelsW, out int effPixelsH) {
        int mapW = GetWorldTileWidth(fInst);
        int mapH = GetWorldTileHeight(fInst);
        GetViewWorldSize(fInst, out effPixelsW, out effPixelsH);
        int rCamX = Math.Max(0, _renderedCamX);
        int rCamY = Math.Max(0, _renderedCamY);
        int defCols, defRows;
        GetDynamicRenderTiles(fInst, effPixelsW, effPixelsH, out defCols, out defRows);
        int rCols = _renderedCols > 0 ? _renderedCols : defCols;
        int rRows = _renderedRows > 0 ? _renderedRows : defRows;
        int maxSubX = Math.Max(0, Math.Min(rCols * 22 - effPixelsW, _wideMapBuffer.Width - 11 - effPixelsW));
        int maxSubY = Math.Max(0, Math.Min(rRows * 16 - effPixelsH, _wideMapBuffer.Height - 8 - effPixelsH));
        int subX = Math.Max(0, Math.Min(maxSubX, _camPxIntX - rCamX * 22));
        int subY = Math.Max(0, Math.Min(maxSubY, _camPxIntY - rCamY * 16));
        sx = 11 + subX;
        sy = 8 + subY;
    }

    private void TriggerCameraPresentation(f fInst) {
        if (_wideCamX != _renderedCamX || _wideCamY != _renderedCamY) {
            _viewDirty = true;
        }
        int sx, sy, ew, eh;
        if (TryComputeRenderedSlice(fInst, out sx, out sy, out ew, out eh)) {
            _cameraFramePending = !FastResliceSubTile(fInst);
        } else {
            _viewDirty = true;
            _cameraFramePending = false;
        }
    }

    private void VirtualToWorldTile(f fInst, int vx, int vy, out int tx, out int ty) {
        int mapW = GetWorldTileWidth(fInst);
        int mapH = GetWorldTileHeight(fInst);
        if (_widescreenMode) {
            float z = GetEffectiveZoom(fInst);
            tx = Math.Max(0, Math.Min(mapW - 1, (int)Math.Floor((_camPxX + vx / z) / 22.0)));
            ty = Math.Max(0, Math.Min(mapH - 1, (int)Math.Floor((_camPxY + vy / z) / 16.0)));
        } else {
            tx = Math.Max(0, Math.Min(mapW - 1, fInst.f_I__B + vx / 22));
            ty = Math.Max(0, Math.Min(mapH - 1, fInst.f_K__B + vy / 16));
        }
    }

    // Modern PC RTS smooth 60 FPS pixel camera: combines WASD/Arrows glide + proportional Mouse Edge-Scrolling!
    private bool UpdateSmoothCamera() {
        long now = JRuntime.CurrentTimeMillis();
        float dt = (_lastCamUpdateMs == 0) ? 0.016f : Math.Min(0.05f, Math.Max(0.004f, (now - _lastCamUpdateMs) / 1000.0f));
        _lastCamUpdateMs = now;

        f fInst = _midlet != null ? _midlet.f_a__Lf_ : null;
        bool inBattlefield = (_widescreenMode && fInst != null && fInst.f_v__B == 1 && _lastMapState == 1 && !_showHelpOverlay);
        if (!inBattlefield || _isRightPanning || _isDraggingMinimap) {
            _camVelX = 0f; _camVelY = 0f;
            bool hadEdge = (_edgeScrollDirX != 0 || _edgeScrollDirY != 0);
            _edgeScrollDirX = 0; _edgeScrollDirY = 0;
            return hadEdge;
        }

        // Smooth camera zoom interpolation anchored at cursor / center
        bool zoomChanged = false;
        float minMapZ = GetMinZoomForMap(fInst);
        float clampedTargetZ = Math.Max(minMapZ, Math.Min(ZoomMax, _targetCamZoom));
        float zDiff = clampedTargetZ - _camZoom;
        if (Math.Abs(zDiff) > 0.0008f) {
            float nextZ = Math.Abs(zDiff) < 0.004f
                ? clampedTargetZ
                : (_camZoom + zDiff * Math.Min(1f, dt * 14f));
            ApplyZoomStepAnchored(fInst, nextZ, _zoomAnchorVx, _zoomAnchorVy);
            zoomChanged = true;
        }

        float zCur = GetEffectiveZoom(fInst);
        float panScale = 1.0f / Math.Max(0.5f, zCur);
        float targetVx = 0f, targetVy = 0f;
        int eDirX = 0, eDirY = 0;

        // 1. Smooth WASD / Arrow Keys camera pan (whenever action/build strip isn't open)
        bool stripOpen = (fInst.f_w__B == 2 || fInst.f_w__B == 4);
        if (!stripOpen && _heldCamKeys.Count > 0) {
            float kSpeed = (((Control.ModifierKeys & Keys.Shift) != 0) ? 480f : 310f) * panScale; // virtual px/sec
            float kx = 0f, ky = 0f;
            if (_heldCamKeys.Contains(Keys.A) || _heldCamKeys.Contains(Keys.Left)) kx -= 1f;
            if (_heldCamKeys.Contains(Keys.D) || _heldCamKeys.Contains(Keys.Right)) kx += 1f;
            if (_heldCamKeys.Contains(Keys.W) || _heldCamKeys.Contains(Keys.Up)) ky -= 1f;
            if (_heldCamKeys.Contains(Keys.S) || _heldCamKeys.Contains(Keys.Down)) ky += 1f;
            if (kx != 0f && ky != 0f) { kx *= 0.7071f; ky *= 0.7071f; }
            targetVx += kx * kSpeed;
            targetVy += ky * kSpeed;
        }
        if (!stripOpen && _controllerConnected) {
            targetVx += _controllerPanX * 430f * panScale;
            targetVy += _controllerPanY * 430f * panScale;
        }

        // 2. Click-and-hold 4-Edge Scroll Arrows OR Smooth proportional Mouse Edge-Scrolling
        if (_pressedEdgeArrowX != 0 || _pressedEdgeArrowY != 0) {
            eDirX = _pressedEdgeArrowX;
            eDirY = _pressedEdgeArrowY;
            targetVx += _pressedEdgeArrowX * 380f * panScale;
            targetVy += _pressedEdgeArrowY * 380f * panScale;
        } else if (_edgeScrollEnabled && _mouseInsideWindow && Focused && !_isLeftDragging && _hoveredBtnId == null && (_hudMenu == null || !_hudMenu.ContainsPoint(_lastMouseClient))) {
            int margin = Math.Max(24, (int)Math.Round(32 * _dpiScale));
            int mx = _lastMouseClient.X;
            int my = _lastMouseClient.Y;
            float ex = 0f, ey = 0f;
            if (_hoveredEdgeArrowX != 0 || _hoveredEdgeArrowY != 0) {
                ex = _hoveredEdgeArrowX * 0.85f;
                ey = _hoveredEdgeArrowY * 0.85f;
                eDirX = _hoveredEdgeArrowX;
                eDirY = _hoveredEdgeArrowY;
            } else {
                if (mx <= margin) { ex = -1f * (0.40f + 0.60f * (1f - (float)Math.Max(0, mx) / margin)); eDirX = -1; }
                else if (mx >= ClientSize.Width - margin) { ex = 1f * (0.40f + 0.60f * (1f - (float)Math.Max(0, ClientSize.Width - mx) / margin)); eDirX = 1; }
                if (my <= margin) { ey = -1f * (0.40f + 0.60f * (1f - (float)Math.Max(0, my) / margin)); eDirY = -1; }
                else if (my >= ClientSize.Height - margin) { ey = 1f * (0.40f + 0.60f * (1f - (float)Math.Max(0, ClientSize.Height - my) / margin)); eDirY = 1; }
            }

            // Don't edge-scroll while hovering inside the top-right minimap
            int vx, vy;
            if ((eDirX != 0 || eDirY != 0) && ClientToVirtual(_lastMouseClient, out vx, out vy) && _minimapRect.Contains(vx, vy)) {
                ex = 0f; ey = 0f; eDirX = 0; eDirY = 0;
            }
            if (ex != 0f && ey != 0f) { ex *= 0.75f; ey *= 0.75f; }
            targetVx += ex * 360f * panScale;
            targetVy += ey * 360f * panScale;
        }

        bool edgeChanged = (eDirX != _edgeScrollDirX || eDirY != _edgeScrollDirY);
        _edgeScrollDirX = eDirX;
        _edgeScrollDirY = eDirY;

        // Smooth acceleration & crisp damping (modern PC RTS feel!)
        float blend = (targetVx != 0f || targetVy != 0f) ? Math.Min(1f, dt * 16f) : Math.Min(1f, dt * 22f);
        _camVelX += (targetVx - _camVelX) * blend;
        _camVelY += (targetVy - _camVelY) * blend;
        if (Math.Abs(_camVelX) < 4f && targetVx == 0f) _camVelX = 0f;
        if (Math.Abs(_camVelY) < 4f && targetVy == 0f) _camVelY = 0f;

        if (_camVelX == 0f && _camVelY == 0f) return edgeChanged || zoomChanged;

        float prevX = _camPxX, prevY = _camPxY;
        SetCameraPixels(fInst, _camPxX + _camVelX * dt, _camPxY + _camVelY * dt);

        if (Math.Abs(_camPxX - prevX) < 0.25f && Math.Abs(_camPxY - prevY) < 0.25f) return edgeChanged || zoomChanged;

        // Re-slice _wideMapBuffer at 60 FPS (<2ms even in HD) while seamlessly pre-rendering the next tile window!
        TriggerCameraPresentation(fInst);
        return true;
    }

    private static void BlitScaledSlice(int[] mapPx, int mapStride, int srcX, int srcY, int srcW, int srcH, int[] dst, int dstW, int dstH) {
        if (srcW == dstW && srcH == dstH) {
            for (int y = 0; y < dstH; y++) {
                Array.Copy(mapPx, (y + srcY) * mapStride + srcX, dst, y * dstW, dstW);
            }
            return;
        }
        int stepX = (srcW << 16) / Math.Max(1, dstW);
        int stepY = (srcH << 16) / Math.Max(1, dstH);
        int accY = 0;
        for (int y = 0; y < dstH; y++) {
            int sy = srcY + (accY >> 16);
            int sRow = sy * mapStride + srcX;
            int dRow = y * dstW;
            int accX = 0;
            for (int x = 0; x < dstW; x++) {
                dst[dRow + x] = mapPx[sRow + (accX >> 16)];
                accX += stepX;
            }
            accY += stepY;
        }
    }

    private bool FastResliceSubTile(f fInst) {
        if (fInst == null || fInst.f_v__B != 1) return false;

        // Thread-safe non-blocking GDI+ lock: never collides with the game thread's Bitmap/Graphics access!
        if (!Monitor.TryEnter(_renderLock)) return false;
        try {
            int sx, sy, effPixelsW, effPixelsH;
            if (fInst.f_v__B != 1 || !TryComputeRenderedSlice(fInst, out sx, out sy, out effPixelsW, out effPixelsH)) {
                _viewDirty = true;
                return false;
            }
            if (HdAssetPack.HasHdAssets && _compositeBuffer.HdGraphics != null && _wideMapBuffer.HdBitmap != null) {
                int s = HdAssetPack.RenderScale;
                Graphics cg = _compositeBuffer.HdGraphics;
                if (_compositeBuffer.DibSurface != null && _wideMapBuffer.DibSurface != null) {
                    if (_wideMapBuffer.HdGraphics != null) _wideMapBuffer.HdGraphics.Flush(FlushIntention.Sync);
                    _compositeBuffer.DibSurface.StretchFrom(_wideMapBuffer.DibSurface,
                        new Rectangle(0, 0, WideW * s, WideH * s),
                        new Rectangle(sx * s, sy * s, effPixelsW * s, effPixelsH * s), false);
                } else {
                    cg.ResetClip();
                    cg.CompositingMode = CompositingMode.SourceCopy;
                    cg.InterpolationMode = InterpolationMode.NearestNeighbor;
                    cg.PixelOffsetMode = PixelOffsetMode.Half;
                    cg.DrawImage(_wideMapBuffer.HdBitmap,
                        new Rectangle(0, 0, WideW * s, WideH * s),
                        new Rectangle(sx * s, sy * s, effPixelsW * s, effPixelsH * s),
                        GraphicsUnit.Pixel);
                }
                cg.ResetClip();
                cg.CompositingMode = CompositingMode.SourceCopy;
                cg.InterpolationMode = InterpolationMode.NearestNeighbor;
                cg.PixelOffsetMode = PixelOffsetMode.Half;
                OverlayGameplayHudHd(cg, fInst, s, false);
                cg.Flush(FlushIntention.Sync);
                PublishFrontBuffer(WideW, WideH, _compositeBuffer);
                return true;
            }

            int[] mapPx = _wideMapBuffer.Pixels;
            int mapStride = _wideMapBuffer.Width;
            int[] dst = _compositeBuffer.Pixels;
            BlitScaledSlice(mapPx, mapStride, sx, sy, effPixelsW, effPixelsH, dst, WideW, WideH);
            OverlayGameplayHudPixels(dst, fInst);
            PublishFrontBuffer(WideW, WideH, _compositeBuffer);
            return true;
        } finally {
            Monitor.Exit(_renderLock);
        }
    }

    private bool RefreshPendingCameraFrame() {
        if (!_cameraFramePending) return false;
        f fInst = _midlet != null ? _midlet.f_a__Lf_ : null;
        if (fInst == null || fInst.f_v__B != 1 || !_widescreenMode) {
            _cameraFramePending = false;
            return false;
        }
        int sx, sy, ew, eh;
        if (!TryComputeRenderedSlice(fInst, out sx, out sy, out ew, out eh)) return false;
        bool updated = FastResliceSubTile(fInst);
        _cameraFramePending = !updated;
        return updated;
    }

    private void ClearTooltip() {
        if (_activeTooltipKey != null) {
            _activeTooltipKey = null;
            _activeTooltip = default(HoverTooltipInfo);
            _uiChromeDirty = true;
        }
    }

    private bool UpdateTooltipState() {
        if (!_mouseInsideWindow || _isRightPanning || _isLeftDragging || _isDraggingMinimap || _showHelpOverlay) {
            if (_activeTooltipKey != null) { ClearTooltip(); return true; }
            return false;
        }

        HoverTooltipInfo next = default(HoverTooltipInfo);
        if (_hoveredBtnId != null) {
            next = _tooltips.ResolveToolbarTooltip(_hoveredBtnId);
        } else if (_widescreenMode && _hudMenu != null && _hudMenu.ContainsPoint(_lastMouseClient)) {
            next = _hudMenu.HoveredTooltip;
        } else {
            f fInst = _midlet != null ? _midlet.f_a__Lf_ : null;
            int vx, vy;
            if (fInst != null && fInst.f_v__B == 1 && ClientToVirtual(_lastMouseClient, out vx, out vy)) {
                Rectangle unitRect = HasBottomUnitPanel(fInst) ? GetUnitPanelVirtualRect(fInst, 50) : Rectangle.Empty;
                next = _tooltips.ResolveGameplayTooltip(fInst, _widescreenMode, vx, vy, (int)Math.Round(_camPxX), (int)Math.Round(_camPxY), _minimapRect, unitRect);
            }
        }

        // Keep map inspection in the compact bottom status ribbon. Floating map
        // parchment cards can look like detached panels below the resource HUD.
        if (!string.IsNullOrEmpty(next.Key) && next.Key.StartsWith("map:", StringComparison.Ordinal)) {
            next = default(HoverTooltipInfo);
        }

        string nextKey = next.IsEmpty ? null : next.Key;
        long now = JRuntime.CurrentTimeMillis();

        if (nextKey != _activeTooltipKey) {
            bool wasVisible = _activeTooltipKey != null && (now - _hoverStartMs >= TooltipDelayMs);
            _activeTooltipKey = nextKey;
            _activeTooltip = next;
            _hoverStartMs = now;
            return wasVisible;
        }

        if (_activeTooltipKey == null) return false;
        _activeTooltip = next; // Refresh live HP/resource counts while hovering

        long elapsed = now - _hoverStartMs;
        // Request repaints smoothly during the fade-in window
        if (elapsed >= TooltipDelayMs && elapsed <= TooltipDelayMs + TooltipFadeMs + 40) {
            return true;
        }
        return false;
    }

    private void ShowToast(string msg, double seconds = 3.5) {
        _toastMessage = msg;
        _toastExpiryTicks = DateTime.UtcNow.AddSeconds(seconds).Ticks;
        _uiChromeDirty = true;
    }

    private void StartGameEngine() {
        Thread bootThread = new Thread(() => {
            try {
                _midlet = new tribes();
                _midlet.m__init____V();
                _midlet.m_startApp____V();
            } catch (Exception ex) {
                Console.WriteLine("Engine start error: " + ex);
            }
        });
        bootThread.IsBackground = true;
        bootThread.Start();
    }

    public void TriggerToolbarAction(string id) {
        ExecuteToolbarAction(id);
    }

    public void SendVirtualKeyTap(int j2meKey, int holdTicks = 1) {
        EnqueueKeyTap(j2meKey);
    }

    private void EnqueueKeyTap(int j2meKey) {
        _incoming.Enqueue(new InputEvent { Kind = EvTap, Key = j2meKey });
    }

    private void EnqueueKeyPress(int j2meKey) {
        _incoming.Enqueue(new InputEvent { Kind = EvPress, Key = j2meKey });
    }

    private void EnqueueKeyRelease(int j2meKey) {
        _incoming.Enqueue(new InputEvent { Kind = EvRelease, Key = j2meKey });
    }

    private void EnqueueGameAction(Action<f> action) {
        _incoming.Enqueue(new InputEvent { Kind = EvAction, Action = action });
    }

    private void ReleaseAllHeldKeys() {
        foreach (int k in _heldJ2meKeys) {
            EnqueueKeyRelease(k);
        }
        _heldJ2meKeys.Clear();
        _isRightPanning = false;
        _isLeftDragging = false;
        _isDraggingMinimap = false;
        ClearTooltip();
    }

    private bool CanAcceptKeyEvent(f fInst) {
        return fInst != null && fInst.f_n__Z == 0 && fInst.f_aP__I == 0 && (fInst.f_v__B == 1 || fInst.f_aR__I <= 0);
    }

    // Runs on the game thread strictly at the end of JRuntime.Sleep() right before f.m_h____V() starts the next tick.
    private void OnGameTickBoundary() {
        f fInst = _midlet != null ? _midlet.f_a__Lf_ : null;
        if (fInst == null || Thread.CurrentThread != _gameThread || fInst.f_Y__Z != 0) return;

        // Task 1: After m_h____V() has processed an order click for a selected villager, hide the
        // bottom-docked Character Detail Panel (and restore the top resource bar) until the player
        // explicitly selects or re-clicks a villager.
        if (_pendingUnitPanelPostOrderMode != 0) {
            int mode = _pendingUnitPanelPostOrderMode;
            int uid = _pendingUnitPanelUnitId;
            _pendingUnitPanelPostOrderMode = 0;
            _pendingUnitPanelUnitId = 0;
            if (fInst.f_v__B == 1 && !IsNonRtsMission(fInst) && fInst.f_w__B == 1 &&
                fInst.f_a__Arr_Z != null && fInst.f_a__Arr_Z.Length > 4 && fInst.f_k__B == uid) {
                if (mode == 1 && fInst.f_a__Arr_Z[4] != 0) {
                    fInst.m_a___ZZZZ_V(1, 1, 0, 0);
                    _viewDirty = true;
                    _uiChromeDirty = true;
                } else if (mode == 2 && fInst.f_a__Arr_Z[4] == 0) {
                    fInst.m_a___ZZZZ_V(0, 1, 0, 1);
                    _viewDirty = true;
                    _uiChromeDirty = true;
                }
            }
        }

        DrainGameInputs(fInst);

        if (fInst.f_w__B != 3) {
            f.PendingPlacementBuildingType = -1;
        }
        UpdateLiveTribeFlags(fInst, fInst.f_L__Z != 0, fInst.f_N__Z != 0);
        if (fInst.f_v__B == 1) {
            bool nonRts = IsNonRtsMission(fInst);
            if (!nonRts) {
                string trainToast = ArmyVisuals.UpdateAutoTraining(fInst, u => _tooltips.GetUnitName(fInst, u));
                if (!string.IsNullOrEmpty(trainToast)) {
                    ShowToast(trainToast, 4.0);
                }
                string weaponToast = ArmyVisuals.UpdateWeaponErrands(fInst, wc => _tooltips.GetShortString(12 + wc, "WEAPON"));
                if (!string.IsNullOrEmpty(weaponToast)) {
                    ShowToast(weaponToast, 4.0);
                }
                string healToast = ArmyVisuals.UpdateShamanAutoHealing(fInst, u => _tooltips.GetUnitName(fInst, u));
                if (!string.IsNullOrEmpty(healToast)) {
                    ShowToast(healToast, 4.0);
                }
                string ctaToast = ArmyVisuals.UpdateCallToArmsAutoArming(fInst, wc => _tooltips.GetShortString(12 + wc, "WEAPON"));
                if (!string.IsNullOrEmpty(ctaToast)) {
                    ShowToast(ctaToast, 4.0);
                }
                string resToast = ArmyVisuals.UpdateDepletedResourceGatherers(fInst, u => _tooltips.GetUnitName(fInst, u));
                if (!string.IsNullOrEmpty(resToast)) {
                    ShowToast(resToast, 4.0);
                }
                ArmyVisuals.UpdateQueuedOrders(fInst);
                ModernPathfinding.Update(fInst);
            }
            UpdateRaidAlertTracking(fInst);
            string rescueToast = ArmyVisuals.CheckAndRescueTrappedUnits(fInst, u => _tooltips.GetUnitName(fInst, u));
            if (!string.IsNullOrEmpty(rescueToast)) {
                ShowToast(rescueToast, 4.5);
            }
            if (_widescreenMode && fInst.f_u__Arr_B != null && fInst.f_u__Arr_B.Length > 0) {
                int alertCode = fInst.f_u__Arr_B[0] & 0xFF;
                if (alertCode != _lastEngineAlertCode) {
                    _lastEngineAlertCode = alertCode;
                    if (alertCode == 10) {
                        ShowToast("MAX BUILDINGS REACHED (30/30)! Demolish an existing building first.", 4.5);
                    }
                }
            }
        } else {
            _lastEngineAlertCode = 0;
            _pendingUnitPanelPostOrderMode = 0;
            _pendingUnitPanelUnitId = 0;
            _rallyPlacementBldSlot = 0;
            ResetRaidAlertTracking();
            ArmyVisuals.ClearAllAutoTraining();
            ArmyVisuals.ClearAllHealErrands();
            ArmyVisuals.ClearAllWeaponErrands();
            ArmyVisuals.ClearAllCallToArmsArming();
            ArmyVisuals.ClearAllResourceTrackers();
            ArmyVisuals.ClearAllTrainingRallyPoints();
            ArmyVisuals.ClearAllQueuedOrders();
            ModernPathfinding.Reset();
        }
    }

    private void DrainGameInputs(f fInst) {
        if (fInst == null) return;

        // 1. Apply pending mouse hover tile move (only if mouse actually moved)
        ApplyPendingHover(fInst);

        // 2. Drain queued actions/keys; stop after dispatching one EvTap or EvPress per tick so
        //    multi-tap sequences never overwrite each other in the same tick.
        bool dispatchedPressOrTap = false;
        int guard = 0;
        while (guard++ < 32) {
            InputEvent ev;
            if (!_incoming.TryPeek(out ev)) break;

            if (ev.Kind == EvAction) {
                if (_incoming.TryDequeue(out ev) && ev.Action != null) {
                    try { ev.Action(fInst); } catch { }
                }
                continue;
            }

            if (ev.Kind == EvRelease) {
                if (_incoming.TryDequeue(out ev)) {
                    if (ev.Key == 53 && fInst.f_w__B == 3 && fInst.f_u__Z == 0) {
                        fInst.f_E__B = 0;
                    }
                    fInst.m_keyReleased___I_V(ev.Key);
                }
                continue;
            }

            if (dispatchedPressOrTap || !CanAcceptKeyEvent(fInst) || fInst.f_o__Z != 0) {
                break;
            }

            if (_incoming.TryDequeue(out ev)) {
                if (ev.Kind == EvPress) {
                    fInst.m_keyPressed___I_V(ev.Key);
                    dispatchedPressOrTap = true;
                } else if (ev.Kind == EvTap) {
                    fInst.m_keyPressed___I_V(ev.Key);
                    fInst.m_keyReleased___I_V(ev.Key);
                    dispatchedPressOrTap = true;
                }
            }
        }
    }

    // Runs on the game thread every ~8ms while sleeping between ticks:
    // keeps mouse hover, camera pan, minimap drag, and building preview at smooth 60 FPS with instant click/key wake.
    private bool OnGameSleepSlice() {
        if (Thread.CurrentThread != _gameThread) return false;
        f fInst = _midlet != null ? _midlet.f_a__Lf_ : null;
        if (fInst == null) return false;

        if (!_incoming.IsEmpty && CanAcceptKeyEvent(fInst) && fInst.f_o__Z == 0) {
            return true;
        }

        if (_hoverDirty || _viewDirty) {
            long now = JRuntime.CurrentTimeMillis();
            if (now - _lastInterTickPaintMs >= 16) {
                bool hadHover = _hoverDirty;
                ApplyPendingHover(fInst);
                // Fast path: during zoom or sub-tile pan inside buffered tiles, reslice cleanly with ZERO full map redraw!
                int rsx, rsy, rew, reh;
                if (_widescreenMode && fInst.f_v__B == 1 && !hadHover &&
                    TryComputeRenderedSlice(fInst, out rsx, out rsy, out rew, out reh) && FastResliceSubTile(fInst)) {
                    _lastInterTickPaintMs = now;
                    _viewDirty = false;
                    _cameraFramePending = false;
                    return false;
                }
                if (hadHover || now - _lastInterTickFullRenderMs >= 32) {
                    _lastInterTickPaintMs = now;
                    _lastInterTickFullRenderMs = now;
                    _viewDirty = false;
                    lock (_renderLock) {
                        if (_widescreenMode) {
                            CompositeWidescreenFrame(fInst, false);
                            PublishFrontBuffer(WideW, WideH, _compositeBuffer);
                            _cameraFramePending = false;
                        } else {
                            PublishFrontBuffer(ClassicW, ClassicH, _classicScreen);
                        }
                    }
                }
            }
        }

        return false;
    }

    private void ApplyPendingHover(f fInst) {
        if (!_hoverDirty) return;
        _hoverDirty = false;
        if (fInst == null || fInst.f_v__B != 1) return;
        if (_isBoxSelecting) return; // Smooth native marquee handles drag-select cleanly!
        int tx = _hoverTargetX;
        int ty = _hoverTargetY;
        if (tx < 0 || ty < 0 || fInst.f_w__B != 3) return;

        SetGameCursorToWorldTile(fInst, tx, ty, false);
        _viewDirty = true;
    }

    private void PublishFrontBuffer(int logicalW, int logicalH, JImage srcImg) {
        if (HdAssetPack.HasHdAssets && srcImg.HdGraphics != null) {
            srcImg.HdGraphics.Flush(FlushIntention.Sync);
        }
        lock (_frameLock) {
            _frontW = logicalW;
            _frontH = logicalH;
            if (HdAssetPack.HasHdAssets && srcImg.DibSurface != null) {
                _fastBlit.CopyFrom(srcImg.DibSurface);
                _frontPixelW = srcImg.DibSurface.Width;
                _frontPixelH = srcImg.DibSurface.Height;
                _hdUploadedW = _frontPixelW;
            } else if (HdAssetPack.HasHdAssets && srcImg.HdBitmap != null) {
                int pw = srcImg.HdBitmap.Width;
                int ph = srcImg.HdBitmap.Height;
                int needed = pw * ph;
                if (_frontPixels.Length < needed) _frontPixels = new int[needed];
                BitmapData bd = srcImg.HdBitmap.LockBits(new Rectangle(0, 0, pw, ph), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try {
                    Marshal.Copy(bd.Scan0, _frontPixels, 0, needed);
                } finally {
                    srcImg.HdBitmap.UnlockBits(bd);
                }
                _frontPixelW = pw;
                _frontPixelH = ph;
                _hdUploadedSeq = -1;
            } else {
                int needed = logicalW * logicalH;
                if (_frontPixels.Length < needed) _frontPixels = new int[needed];
                Array.Copy(srcImg.Pixels, 0, _frontPixels, 0, needed);
                _frontPixelW = logicalW;
                _frontPixelH = logicalH;
            }
        }
        Interlocked.Increment(ref _frameSeq);
    }

    private void OnGameRepaint(JCanvas canvas) {
        f fInst = _midlet != null ? _midlet.f_a__Lf_ : null;
        if (canvas is f) {
            _gameThread = Thread.CurrentThread;
        }

        lock (_renderLock) {
            // Widescreen: l2-style 16:9 backdrops are keyed out of the classic layer and drawn full-bleed by the compositor.
            // Classic 240x320: they are center-cropped into the portrait slot instead.
            JImage.BackdropFullBleed = _widescreenMode;

            // Preserve the original order animation flag BEFORE the classic 240x320 pass,
            // because f.m_c___II_V resets f_aa__B = 0 on the final frame (f_e__I == 5).
            _pendingOrderAnimType = (fInst != null && fInst.f_v__B == 1) ? fInst.f_aa__B : (sbyte)0;

            // 1. Run authentic 240x320 paint pass into _classicScreen (skipping redundant offscreen classic map redraws during active 16:9 gameplay!)
            JImage img1 = null, img3 = null;
            bool skipClassicMap = (_widescreenMode && fInst != null && fInst.f_v__B == 1 && fInst.f_w__B != 4 &&
                fInst.f_a__Arr_Z != null && fInst.f_a__Arr_Z[0] == 0 && f.f_a__Arr_Ljavax_microedition_lcdui_Image_ != null);
            if (skipClassicMap) {
                var imgs = f.f_a__Arr_Ljavax_microedition_lcdui_Image_;
                if (imgs.Length > 1) { img1 = imgs[1] as JImage; if (img1 != null) img1.SuppressDraws = true; }
                if (imgs.Length > 3) { img3 = imgs[3] as JImage; if (img3 != null) img3.SuppressDraws = true; }
            }
            try {
                canvas.m_paint___Ljavax_microedition_lcdui_Graphics__V(_classicGraphics);
            } finally {
                if (img1 != null) img1.SuppressDraws = false;
                if (img3 != null) img3.SuppressDraws = false;
            }
            _lastInterTickPaintMs = JRuntime.CurrentTimeMillis();
            _viewDirty = false;

            // 2. Build final frame (568x320 Widescreen Remaster or 240x320 Classic)
            if (!_widescreenMode) {
                PublishFrontBuffer(ClassicW, ClassicH, _classicScreen);
                return;
            }

            CompositeWidescreenFrame(fInst, true);
            PublishFrontBuffer(WideW, WideH, _compositeBuffer);
            _cameraFramePending = false;
        }
    }

    private void CompositeWidescreenFrame(f fInst, bool refreshClassicSnapshot) {
        if (HdAssetPack.HasHdAssets && _compositeBuffer.HdGraphics != null) {
            CompositeWidescreenFrameHd(fInst, refreshClassicSnapshot);
            return;
        }
        int[] dst = _compositeBuffer.Pixels;
        int hudX = (WideW - ClassicW) / 2; // 164

        if (fInst == null || fInst.f_v__B != 1) {
            int[] src = _classicScreen.Pixels;

            // Detect sunny sky Main Menu / Language / Options screen (blue sky at top corners)
            int cL = src[12 * ClassicW + 4];
            int cR = src[12 * ClassicW + (ClassicW - 5)];
            bool skyL = ((cL & 0xFF) > 175 && ((cL >> 16) & 0xFF) < 165);
            bool skyR = ((cR & 0xFF) > 175 && ((cR >> 16) & 0xFF) < 165);
            _menuUsesSunnySkyBg = (skyL || skyR);

            // Case A: Live In-Map Cutscene (f_Q__B == 17 with live map, or f_Q__B == 20 Mumbo/Bilma dialogue)
            // Keep the FULL-BRIGHTNESS LIVE 16:9 game world running smoothly with ZERO black letterbox bars!
            bool liveCutscene = IsLiveInMapCutscene(fInst);
            if (liveCutscene) {
                _isInGamePauseDialog = true;
                RenderWidescreenMapPass(fInst);
                int[] mapPx = _wideMapBuffer.Pixels;
                int mapStride = _wideMapBuffer.Width;
                int sx, sy, effW, effH;
                GetClampedRenderedSlice(fInst, out sx, out sy, out effW, out effH);
                if (effW < WideW || effH < WideH) {
                    for (int i = 0; i < dst.Length; i++) dst[i] = unchecked((int)0xFF14120F);
                }
                if (sx + effW <= mapStride && sy + effH <= _wideMapBuffer.Height) {
                    for (int y = 0; y < effH; y++) {
                        Array.Copy(mapPx, (y + sy) * mapStride + sx, dst, y * WideW, effW);
                    }
                }
                // Widescreen 16:9 Character Dialogue: leave the live valley map completely clean (zero classic 240p boxes!)
                // and cache the speaker's HD portrait on the game thread for WidescreenOverlayUi.
                if (WidescreenOverlayUi.IsDialogueScreen(fInst, _widescreenMode)) {
                    if (_hudMenu != null) {
                        int fIdx = WidescreenOverlayUi.GetDialogueSpeakerFaceIndex(fInst);
                        if (fIdx >= 0) _hudMenu.GetOrRequestFacePortrait(fIdx);
                        int spId = WidescreenOverlayUi.GetDialogueSpeakerUnitId(fInst);
                        if (spId > 0) _hudMenu.GetOrRequestUnitPortrait(spId);
                        _hudMenu.EnsureSpritesCachedOnGameThread(fInst);
                    }
                    return;
                }
                if (fInst.f_Q__B == 17) {
                    BuildCutsceneNoBlackBarMask(src, _dialogUiMask);
                    BlitMaskedUiPixels(dst, src, _dialogUiMask, hudX, false, 0, 0);
                } else {
                    CompositeInGameDialogPixels(dst, src, fInst, hudX, true);
                }
                return;
            }

            // Case A1b: ALL non-map cutscenes & auto-animations (f_Q__B == 17: cave blinks, dialogue beats, sunlight fades)
            // Keep strictly 16:9 by flooding the entire frame with the sampled mid-edge scene color (black/white/fade)
            // and stripping classic 240p top/bottom bars whenever a dialogue box is active!
            if (fInst != null && fInst.f_Q__B == 17) {
                _isInGamePauseDialog = false;
                _menuUsesSunnySkyBg = false;
                int edgeBg = src[140 * ClassicW + 4] | unchecked((int)0xFF000000);
                for (int i = 0; i < dst.Length; i++) dst[i] = edgeBg;
                bool hasDialogStrip = WidescreenOverlayUi.IsDialogueScreen(fInst, _widescreenMode) || fInst.f_al__B != 0;
                int yStart = hasDialogStrip ? 92 : 0;
                int yEnd = hasDialogStrip ? 284 : ClassicH;
                for (int y = yStart; y < yEnd; y++) {
                    Array.Copy(src, y * ClassicW, dst, y * WideW + hudX, ClassicW);
                }
                if (WidescreenOverlayUi.IsDialogueScreen(fInst, _widescreenMode) && _hudMenu != null) {
                    int fIdx = WidescreenOverlayUi.GetDialogueSpeakerFaceIndex(fInst);
                    if (fIdx >= 0) _hudMenu.GetOrRequestFacePortrait(fIdx);
                    int spId = WidescreenOverlayUi.GetDialogueSpeakerUnitId(fInst);
                    if (spId > 0) _hudMenu.GetOrRequestUnitPortrait(spId);
                    _hudMenu.EnsureSpritesCachedOnGameThread(fInst);
                }
                _lastMapState = 0;
                return;
            }

            // Case A2: 16:9 Story Chronicle Screen (f_Q__B == 18) — clean dark atmospheric canvas owned by WidescreenOverlayUi
            if (WidescreenOverlayUi.IsStoryScreen(fInst, _widescreenMode)) {
                _isInGamePauseDialog = false;
                _menuUsesSunnySkyBg = false;
                if (_wideOverlay != null) _wideOverlay.CacheStoryIllustrationOnGameThread(fInst);
                int bg = unchecked((int)0xFF140D07);
                for (int i = 0; i < dst.Length; i++) dst[i] = bg;
                _lastMapState = 0;
                return;
            }

            // Case A3: 16:9 New Game 10-Slot Picker — full-bleed sunny valley backdrop, zero 240p wipe warning
            if (_wideOverlay != null && _wideOverlay.IsNewGameSlotPickerActive(fInst, _widescreenMode)) {
                _isInGamePauseDialog = false;
                _menuUsesSunnySkyBg = true;
                DrawExtendedPixelArtMenu(_compositeBuffer, fInst, src);
                _lastMapState = 0;
                return;
            }

            // Case B: In-Game Pause / Save / Tutorial / Objectives Dialog while a mission map is active!
            // Keep our LIVE 16:9 widescreen battlefield behind the centered parchment dialog — zero shrinking to 240p!
            bool inGameDialog = (fInst != null && !_menuUsesSunnySkyBg && _renderedCamX >= 0 && fInst.f_c__Arr_Arr_B != null &&
                IsInGameOverlayMenuState(fInst));
            if (inGameDialog) {
                _isInGamePauseDialog = true;
                int[] mapPx = _wideMapBuffer.Pixels;
                int mapStride = _wideMapBuffer.Width;
                int sx, sy, effW, effH;
                GetClampedRenderedSlice(fInst, out sx, out sy, out effW, out effH);
                for (int i = 0; i < dst.Length; i++) dst[i] = unchecked((int)0xFF14120F);
                if (sx + effW <= mapStride && sy + effH <= _wideMapBuffer.Height) {
                    for (int y = 0; y < effH; y++) {
                        int sRow = (y + sy) * mapStride + sx;
                        int dRow = y * WideW;
                        for (int x = 0; x < effW; x++) {
                            int c = mapPx[sRow + x];
                            // Softly dim the outer 16:9 battlefield wings behind the pause/save dialog
                            int r = (((c >> 16) & 0xFF) * 68) / 100;
                            int g = (((c >> 8) & 0xFF) * 68) / 100;
                            int b = ((c & 0xFF) * 68) / 100;
                            dst[dRow + x] = unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
                        }
                    }
                }
                CompositeInGameDialogPixels(dst, src, fInst, hudX, false);
                return;
            }

            _isInGamePauseDialog = false;

            if (_menuUsesSunnySkyBg) {
                // Seamlessly extend the EXACT SAME original pixel-art sky, clouds, mountains, pond & lush dense jungle across 568x320!
                DrawExtendedPixelArtMenu(_compositeBuffer, fInst, src);
                int skyCol = src[4 * ClassicW + 2];
                // Composite center menu seamlessly: in the sky band (y < 212), let full-width drifting clouds pass
                // unbroken behind the Stone Logo and Parchment Scroll (pi0_18 logo maxB=208, pi0_16 clouds minB=224 -> zero overlap!).
                for (int y = 0; y < ClassicH; y++) {
                    int sRow = y * ClassicW;
                    int dRow = y * WideW + hudX;
                    if (y < 212) {
                        for (int x = 0; x < ClassicW; x++) {
                            int c = src[sRow + x];
                            if (c == skyCol) continue;
                            int g = (c >> 8) & 0xFF, b = c & 0xFF;
                            // Inside scroll interior (y >= 74 && x in 24..216), always keep every pixel.
                            // Everywhere above/around the Stone Logo & Scroll corners, skip original sky & cloud pixels (B>=216, G>=170)
                            // so our unbroken 16:9 clouds glide cleanly behind the logo with zero ghosts or seams!
                            bool inScrollInterior = (y >= 74 && x >= 24 && x <= 216);
                            if (!inScrollInterior && b >= 216 && g >= 170) continue;
                            dst[dRow + x] = c;
                        }
                    } else {
                        Array.Copy(src, sRow, dst, dRow, ClassicW);
                    }
                }
                DrawSunnyMenuSeamBridge(_compositeBuffer, fInst);
            } else {
                // Logos, transitions, loading ("Please wait") screens: seamlessly flood uniform/dark scene color across 16:9 (zero 4:3 pillarbox borders!)
                int topC = src[4 * ClassicW + 4];
                int midC = src[140 * ClassicW + 4];
                int tr = (topC >> 16) & 0xFF, tg = (topC >> 8) & 0xFF, tb = topC & 0xFF;
                int mr = (midC >> 16) & 0xFF, mg = (midC >> 8) & 0xFF, mb = midC & 0xFF;
                bool darkEdge = (tr <= 45 && tg <= 45 && tb <= 45);
                bool uniformFade = (Math.Abs(tr - mr) <= 12 && Math.Abs(tg - mg) <= 12 && Math.Abs(tb - mb) <= 12);
                if (darkEdge || uniformFade) {
                    int fill = midC | unchecked((int)0xFF000000);
                    for (int i = 0; i < dst.Length; i++) dst[i] = fill;
                } else {
                    DrawCleanDarkBackdrop(dst);
                }
                for (int y = 0; y < ClassicH; y++) {
                    Array.Copy(src, y * ClassicW, dst, y * WideW + hudX, ClassicW);
                }
            }
            _lastMapState = 0;
            return;
        }

        _isInGamePauseDialog = false;
        _menuUsesSunnySkyBg = false;
        // Active RTS Gameplay (f.v_B == 1)
        if (refreshClassicSnapshot || !_hasClassicMapSnapshot) {
            CaptureClassicMapSnapshot(fInst);
            CaptureHudMapReference(fInst);
        }
        RenderWidescreenMapPass(fInst);

        // Copy true 16:9 568x320 map (scaled cleanly when zoomed) using smooth sub-tile pixel offsets!
        int[] mapPx2 = _wideMapBuffer.Pixels;
        int mapStride2 = _wideMapBuffer.Width;
        int copyX, copyY, effPixelsW, effPixelsH;
        GetClampedRenderedSlice(fInst, out copyX, out copyY, out effPixelsW, out effPixelsH);
        BlitScaledSlice(mapPx2, mapStride2, copyX, copyY, effPixelsW, effPixelsH, dst, WideW, WideH);

        OverlayGameplayHudPixels(dst, fInst);
    }

    private void CaptureClassicMapSnapshot(f fInst) {
        if (fInst == null || f.f_a__Arr_Ljavax_microedition_lcdui_Image_ == null) return;
        int bufIdx = (fInst.f_ad__I != 0 || fInst.f_ae__I != 0) ? 3 : (fInst.f_c__Arr_B != null ? (int)fInst.f_c__Arr_B[1] : 1);
        if (bufIdx < 0 || bufIdx >= f.f_a__Arr_Ljavax_microedition_lcdui_Image_.Length) return;
        JImage mapImg = f.f_a__Arr_Ljavax_microedition_lcdui_Image_[bufIdx] as JImage;
        if (mapImg == null || mapImg.Pixels == null) return;

        int dstOffX = fInst.f_a__S - 11 + fInst.f_ad__I;
        int dstOffY = fInst.f_b__S - 8 + fInst.f_bb__I - fInst.f_ax__B + fInst.f_ae__I;
        int mw = mapImg.Width;
        int mh = mapImg.Height;
        int[] mPx = mapImg.Pixels;
        Array.Clear(_lastClassicMapSnapshot, 0, _lastClassicMapSnapshot.Length);
        for (int y = 0; y < ClassicH; y++) {
            int sy = y - dstOffY;
            if (sy < 0 || sy >= mh) continue;
            int sRow = sy * mw;
            int dRow = y * ClassicW;
            for (int x = 0; x < ClassicW; x++) {
                int sx = x - dstOffX;
                if (sx >= 0 && sx < mw) _lastClassicMapSnapshot[dRow + x] = mPx[sRow + sx];
            }
        }
        _hasClassicMapSnapshot = true;
    }

    private void CaptureHudMapReference(f fInst) {
        _hasHudMapReference = false;
        if (fInst == null || f.f_a__Arr_Ljavax_microedition_lcdui_Image_ == null) return;
        int bufIdx = (fInst.f_ad__I != 0 || fInst.f_ae__I != 0) ? 3 : (fInst.f_c__Arr_B != null ? (int)fInst.f_c__Arr_B[1] : 1);
        if (bufIdx < 0 || bufIdx >= f.f_a__Arr_Ljavax_microedition_lcdui_Image_.Length) return;
        JImage mapImg = f.f_a__Arr_Ljavax_microedition_lcdui_Image_[bufIdx] as JImage;
        if (mapImg == null || mapImg.Width <= 0 || mapImg.Height <= 0) return;

        int need = mapImg.Width * mapImg.Height;
        int[] mapPixels = mapImg.Pixels;
        if ((mapPixels == null || mapPixels.Length < need) && mapImg.HdBitmap != null) {
            if (_hdDownSampleRef.Length < need) _hdDownSampleRef = new int[need];
            DownsampleHdBitmap(mapImg.HdBitmap, mapImg.Width, mapImg.Height, _hdDownSampleRef);
            mapPixels = _hdDownSampleRef;
        }
        if (mapPixels == null || mapPixels.Length < need) return;

        int dstOffX = fInst.f_a__S - 11 + fInst.f_ad__I;
        int dstOffY = fInst.f_b__S - 8 + fInst.f_bb__I - fInst.f_ax__B + fInst.f_ae__I;
        Array.Clear(_hudMapReference, 0, _hudMapReference.Length);
        for (int y = 0; y < ClassicH; y++) {
            int sy = y - dstOffY;
            if (sy < 0 || sy >= mapImg.Height) continue;
            int sRow = sy * mapImg.Width;
            int dRow = y * ClassicW;
            for (int x = 0; x < ClassicW; x++) {
                int sx = x - dstOffX;
                if (sx >= 0 && sx < mapImg.Width) _hudMapReference[dRow + x] = mapPixels[sRow + sx];
            }
        }
        _hasHudMapReference = true;
    }

    private static bool IsHudParchmentPixel(int c) {
        int r = (c >> 16) & 0xFF, g = (c >> 8) & 0xFF, b = c & 0xFF;
        return r >= 135 && r <= 235 && g >= 105 && g <= 210 && b >= 38 && b <= 145 && r >= b + 32;
    }

    private void BuildHudOverlayPixelMask(int[] source, int height) {
        height = Math.Max(0, Math.Min(140, height));
        int count = height * ClassicW;
        Array.Clear(_hudBandWarmMask, 0, count);
        Array.Clear(_hudBandUiMask, 0, count);
        if (height <= 0) return;

        // Top resource / cost bars (<= 26px) are solid full-width parchment ribbons framed at y = 0..height-1.
        // Unit inspection panels (> 26px) are handled directly as solid blits in OverlayGameplayHudHd; taller overlays
        // or partial panels run column-bottom trim so map pixels beside narrow boxes never bleed onto HD frames.
        if (!_hasHudMapReference || height <= 26) {
            for (int i = 0; i < count; i++) _hudBandUiMask[i] = true;
            return;
        }

        // For taller top overlays, find the lowest UI pixel per column and fill solidly from y=0..bottomY
        // so interior portraits/icons/text never get holes while keeping exposed bottom map trimmed.
        int[] colBottom = new int[ClassicW];
        for (int x = 0; x < ClassicW; x++) {
            int bottom = -1;
            for (int y = height - 1; y >= 0; y--) {
                int idx = y * ClassicW + x;
                if (source[idx] != _hudMapReference[idx] || IsHudParchmentPixel(source[idx])) {
                    bottom = y;
                    break;
                }
            }
            colBottom[x] = bottom;
        }
        for (int x = 0; x < ClassicW; x++) {
            int b = colBottom[x];
            if (x > 0 && colBottom[x - 1] > b) b = Math.Max(b, colBottom[x - 1] - 1);
            if (x < ClassicW - 1 && colBottom[x + 1] > b) b = Math.Max(b, colBottom[x + 1] - 1);
            for (int y = 0; y <= b && y < height; y++) {
                _hudBandUiMask[y * ClassicW + x] = true;
            }
        }
    }

    internal static bool IsNonRtsMission(f fInst) {
        return fInst != null && fInst.f_q__B == 3;
    }

    internal bool HasBottomUnitPanel(f fInst) {
        return _widescreenMode && fInst != null && !IsNonRtsMission(fInst) &&
               fInst.f_a__Arr_Z != null && fInst.f_a__Arr_Z.Length > 4 && fInst.f_a__Arr_Z[4] != 0;
    }

    internal Rectangle GetUnitPanelVirtualRect(f fInst, int bodyH) {
        int panelH = bodyH > 0 ? bodyH : 50;
        if (!_widescreenMode) return new Rectangle(0, 0, ClassicW, panelH);
        int rightEdge = WideW - 38;
        int bottomEdge = WideH - 5;
        if (ClientSize.Width > 0 && ClientSize.Height > 0) {
            int margin = Math.Max(10, (int)Math.Round(10 * _dpiScale));
            int menuD = Math.Max(44, (int)Math.Round(50 * _dpiScale));
            int gapPx = Math.Max(8, (int)Math.Round(10 * _dpiScale));
            int rightPx = ClientSize.Width - menuD - margin - gapPx;
            int bottomPx = ClientSize.Height - margin;
            rightEdge = (int)Math.Floor(rightPx * (double)WideW / ClientSize.Width);
            bottomEdge = (int)Math.Round(bottomPx * (double)WideH / ClientSize.Height);
        }
        int ux = Math.Max(4, Math.Min(WideW - ClassicW - 4, rightEdge - ClassicW));
        int uy = Math.Max(4, Math.Min(WideH - panelH - 2, bottomEdge - panelH));
        return new Rectangle(ux, uy, ClassicW, panelH);
    }

    private void ComputeActiveHudBands(f fInst, out int topH, out int botH, out bool hasTopFringe, out bool hasBotFringe) {
        topH = 0;
        botH = Math.Max(0, fInst.f_ba__I);
        hasTopFringe = false;
        hasBotFringe = false;
        sbyte[] activePanels = fInst.f_a__Arr_Z;
        if (activePanels == null) return;
        bool isNonRts = IsNonRtsMission(fInst);

        if (!isNonRts) {
            if (activePanels[4] != 0) topH = Math.Max(topH, 52);
            else if (activePanels[8] != 0) topH = Math.Max(topH, 26);
            else if (activePanels[0] != 0) topH = Math.Max(topH, 22);

            if (fInst.f_bb__I > 0) topH = Math.Max(topH, fInst.f_bb__I);
        }

        if (fInst.f_a__Arr_S != null && fInst.f_a__Arr_S.Length > 195 &&
            fInst.f_a__Arr_B != null && fInst.f_d__Arr_I != null && fInst.f_b__Arr_I != null) {
            int tableBase = fInst.f_a__Arr_S[195];
            int count = Math.Min(20, activePanels.Length);
            for (int p = 0; p < count; p++) {
                if (activePanels[p] == 0) continue;
                if (isNonRts && (p == 0 || p == 4 || p == 8)) continue;
                int slotIdx = tableBase + p;
                if (slotIdx < 0 || slotIdx >= fInst.f_a__Arr_B.Length) continue;
                int slot = fInst.f_a__Arr_B[slotIdx] & 0xFF;
                if (slot >= fInst.f_d__Arr_I.Length || slot >= fInst.f_b__Arr_I.Length) continue;
                int py = fInst.f_b__S + fInst.f_d__Arr_I[slot];
                int ph = fInst.f_b__Arr_I[slot];
                int borderKind = (tableBase + 20 + p < fInst.f_a__Arr_B.Length) ? fInst.f_a__Arr_B[tableBase + 20 + p] : 0;
                if (borderKind == 1) hasTopFringe = true;
                else if (borderKind == 2) hasBotFringe = true;
                // Strictly clamp to the exact opaque panel height (ZERO classic-map overhang below the wavy fringe!)
                if (py <= 40 && ph > 0 && ph <= 110) {
                    int endY = py + ph;
                    if (endY > topH) topH = endY;
                } else if (py >= 180 && py < ClassicH) {
                    int hFromBot = ClassicH - py;
                    if (hFromBot > botH) botH = hFromBot;
                }
            }
        }
        if (topH > 140) topH = 140;
        if (botH > 140) botH = 140;
    }

    private void ComputeActiveHudBands(f fInst, out int topH, out int botH) {
        bool tf, bf;
        ComputeActiveHudBands(fInst, out topH, out botH, out tf, out bf);
    }

    private readonly int[] _hudTopTrimY = new int[ClassicW];
    private readonly int[] _hudBotTrimY = new int[ClassicW];
    private int _hudTrimTopH = -1, _hudTrimBotH = -1;

    /// <summary>
    /// Computes the exact pixel-accurate curved contour of the top and bottom parchment HUD ribbons
    /// so ZERO classic-camera pixels ever peek underneath the wavy arches of the Resources Bar or above the Bottom Bar!
    /// </summary>
    private void ComputeHudCurvedContours(int[] classicPx, int topH, int botH) {
        int maxTopY = Math.Min(ClassicH - 1, topH + 3);
        int minTopY = Math.Max(0, topH - 9);
        for (int x = 0; x < ClassicW; x++) {
            int trimY = topH > 0 ? topH - 1 : -1;
            if (topH > 0) {
                // Scan upward from maxTopY to find the wavy dark-brown/black bottom border of the parchment ribbon
                bool found = false;
                for (int y = maxTopY; y >= minTopY; y--) {
                    int c = classicPx[y * ClassicW + x];
                    int r = (c >> 16) & 0xFF, g = (c >> 8) & 0xFF, b = c & 0xFF;
                    if (r < 68 && g < 58 && b < 42) {
                        // Confirm warm parchment/gold HUD pixel sits directly above this border pixel
                        bool warmAbove = false;
                        for (int k = 1; k <= 4 && y - k >= 0; k++) {
                            int ca = classicPx[(y - k) * ClassicW + x];
                            int ra = (ca >> 16) & 0xFF, ga = (ca >> 8) & 0xFF, ba = ca & 0xFF;
                            if (ra >= 135 && ga >= 110 && ba <= 130 && ra >= ba + 35) { warmAbove = true; break; }
                        }
                        if (warmAbove) { trimY = y; found = true; break; }
                    }
                }
                if (!found) trimY = Math.Max(0, topH - 1);
            }
            _hudTopTrimY[x] = trimY;
        }

        int botStart = Math.Max(0, ClassicH - botH);
        int minBotY = Math.Max(0, botStart - 3);
        int maxBotY = Math.Min(ClassicH - 1, botStart + 9);
        for (int x = 0; x < ClassicW; x++) {
            int trimY = botH > 0 ? botStart : ClassicH;
            if (botH > 0) {
                bool found = false;
                for (int y = minBotY; y <= maxBotY; y++) {
                    int c = classicPx[y * ClassicW + x];
                    int r = (c >> 16) & 0xFF, g = (c >> 8) & 0xFF, b = c & 0xFF;
                    if (r < 68 && g < 58 && b < 42) {
                        bool warmBelow = false;
                        for (int k = 1; k <= 4 && y + k < ClassicH; k++) {
                            int cb = classicPx[(y + k) * ClassicW + x];
                            int rb = (cb >> 16) & 0xFF, gb = (cb >> 8) & 0xFF, bb = cb & 0xFF;
                            if (rb >= 135 && gb >= 110 && bb <= 130 && rb >= bb + 35) { warmBelow = true; break; }
                        }
                        if (warmBelow) { trimY = y; found = true; break; }
                    }
                }
                if (!found) trimY = botStart;
            }
            _hudBotTrimY[x] = trimY;
        }
        _hudTrimTopH = topH;
        _hudTrimBotH = botH;
    }

    private bool IsLiveInMapCutscene(f fInst) {
        if (fInst == null || fInst.f_c__Arr_Arr_B == null || _menuUsesSunnySkyBg) return false;
        if (fInst.f_Q__B == 20) return true; // Character dialogue over live map (Mumbo, Bilma, Chief)
        if (fInst.f_Q__B == 17) {
            // m_P____V cutscene table (f_a__Arr_S[155]): 1 = story comic illustration; >= 2 = live in-map cutscene!
            if (fInst.f_a__Arr_S != null && fInst.f_a__Arr_S.Length > 155 && fInst.f_a__Arr_B != null) {
                int baseIdx = fInst.f_a__Arr_S[155];
                int cur = (fInst.f_aS__I >= 0 && baseIdx + fInst.f_aS__I < fInst.f_a__Arr_B.Length)
                    ? fInst.f_a__Arr_B[baseIdx + fInst.f_aS__I] : 0;
                int prev = (fInst.f_ao__B >= 0 && baseIdx + fInst.f_ao__B < fInst.f_a__Arr_B.Length)
                    ? fInst.f_a__Arr_B[baseIdx + fInst.f_ao__B] : 0;
                return cur >= 2 || prev >= 2;
            }
        }
        return false;
    }

    /// <summary>
    /// Strips ALL black cinematic letterbox bars AND classic map strips from an in-map cutscene (f_Q__B == 17):
    /// keeps ONLY the actual UI elements (Panel 12 character portrait + speech bubble in y=0..95, and
    /// Panel 17 softkeys like ✓ / ✗ in y=286..319) with crisp 1px dark outlines over our live full-brightness 16:9 map!
    /// </summary>
    private void BuildCutsceneNoBlackBarMask(int[] src, bool[] mask) {
        Array.Clear(mask, 0, mask.Length);
        bool[] outside = _dialogOutside;
        Array.Clear(outside, 0, outside.Length);
        int[] q = _dialogFloodQueue;

        // Cutscene Panel 12 (Portrait + Speech Bubble) sits strictly inside y=0..95;
        // Cutscene Panel 17 (✓ / ✗ softkeys) sits strictly inside y=286..319!
        // Everything between y=96..285 is classic 240p map/letterbox which our live 16:9 widescreen map replaces cleanly.
        Action<int, int, bool> ProcessBand = (y0, y1, filterMapSnapshot) => {
            int qHead = 0, qTail = 0;
            // 1. Mark non-black UI pixels (also excluding untouched classic map pixels if leftover from gameplay!)
            for (int y = y0; y <= y1; y++) {
                int row = y * ClassicW;
                for (int x = 0; x < ClassicW; x++) {
                    int idx = row + x;
                    int c = src[idx];
                    int r = (c >> 16) & 0xFF, g = (c >> 8) & 0xFF, b = c & 0xFF;
                    bool isBlackBar = (r <= 14 && g <= 14 && b <= 14);
                    if (isBlackBar) continue;
                    if (filterMapSnapshot && _hasClassicMapSnapshot && c == _lastClassicMapSnapshot[idx]) continue;
                    mask[idx] = true;
                }
            }
            // 2. Flood-fill background pixels (black bars / map) from the band's outer borders so interior blacks
            //    (hair, eyes, letter shadows) stay 100% solid while outer black bars become 100% transparent!
            for (int x = 0; x < ClassicW; x++) {
                int ti = y0 * ClassicW + x;
                if (!mask[ti] && !outside[ti]) { outside[ti] = true; q[qTail++] = ti; }
                int bi = y1 * ClassicW + x;
                if (!mask[bi] && !outside[bi]) { outside[bi] = true; q[qTail++] = bi; }
            }
            for (int y = y0; y <= y1; y++) {
                int li = y * ClassicW;
                if (!mask[li] && !outside[li]) { outside[li] = true; q[qTail++] = li; }
                int ri = li + (ClassicW - 1);
                if (!mask[ri] && !outside[ri]) { outside[ri] = true; q[qTail++] = ri; }
            }
            while (qHead < qTail) {
                int cur = q[qHead++];
                int cx = cur % ClassicW;
                int cy = cur / ClassicW;
                if (cx > 0) {
                    int n = cur - 1;
                    if (!mask[n] && !outside[n]) { outside[n] = true; q[qTail++] = n; }
                }
                if (cx < ClassicW - 1) {
                    int n = cur + 1;
                    if (!mask[n] && !outside[n]) { outside[n] = true; q[qTail++] = n; }
                }
                if (cy > y0) {
                    int n = cur - ClassicW;
                    if (!mask[n] && !outside[n]) { outside[n] = true; q[qTail++] = n; }
                }
                if (cy < y1) {
                    int n = cur + ClassicW;
                    if (!mask[n] && !outside[n]) { outside[n] = true; q[qTail++] = n; }
                }
            }
            // 3. Keep enclosed black pixels (hair, eyes, outlines inside UI) + 1px dark outline right around non-black UI!
            for (int y = y0; y <= y1; y++) {
                int row = y * ClassicW;
                for (int x = 0; x < ClassicW; x++) {
                    int idx = row + x;
                    if (!outside[idx]) {
                        mask[idx] = true;
                    } else {
                        int c = src[idx];
                        int r = (c >> 16) & 0xFF, g = (c >> 8) & 0xFF, b = c & 0xFF;
                        if (r < 56 && g < 56 && b < 56) {
                            bool adjUi = (x > 0 && mask[idx - 1] && !outside[idx - 1]) ||
                                         (x < ClassicW - 1 && mask[idx + 1] && !outside[idx + 1]) ||
                                         (y > y0 && mask[idx - ClassicW] && !outside[idx - ClassicW]) ||
                                         (y < y1 && mask[idx + ClassicW] && !outside[idx + ClassicW]);
                            if (adjUi) mask[idx] = true;
                        }
                    }
                }
            }
        };

        ProcessBand(0, 95, true);
        ProcessBand(286, ClassicH - 1, true);
    }

    private void BlitMaskedUiPixels(int[] dst, int[] src, bool[] mask, int hudX, bool drawCaps, int topH, int botH) {
        for (int y = 0; y < ClassicH; y++) {
            int sRow = y * ClassicW;
            int dRow = y * WideW + hudX;
            for (int x = 0; x < ClassicW; x++) {
                if (mask[sRow + x]) dst[dRow + x] = src[sRow + x];
            }
        }
        if (drawCaps) {
            if (topH > 0) DrawHudCapBorders(dst, hudX, 0, ClassicW, topH);
            if (botH > 0) DrawHudCapBorders(dst, hudX, Math.Max(0, ClassicH - botH), ClassicW, Math.Min(ClassicH, botH));
        }
    }

    /// <summary>
    /// Pixel-perfect in-game dialogue / tutorial / pause / save compositor!
    /// Uses the engine's OWN untouched background map buffer (Image[1] for Q=25 tutorials, or Image[f_c__Arr_B[1]]
    /// at the exact m_O____V offset for Q=20 Mumbo/character dialogues, Pause, Save, Objectives) so EVERY single UI
    /// pixel (portraits, speech bubbles, parchment scrolls, borders, HUD bars, softkeys) is extracted cleanly with
    /// zero cutoffs, zero gaps, and zero leaked 240x320 map strips!
    /// </summary>
    private void CompositeInGameDialogPixels(int[] dst, int[] src, f fInst, int hudX, bool stripBlackBars) {
        int topH, botH;
        BuildInGameDialogMask(src, fInst, _dialogUiMask, out topH, out botH, stripBlackBars);
        // Check whether bottom band is an opaque parchment HUD bar (for cap borders) vs floating softkeys
        bool hasSolidBotBar = false;
        if (botH > 0) {
            int checkY = Math.Min(ClassicH - 4, Math.Max(0, ClassicH - botH / 2));
            int nonBlack = 0;
            int row = checkY * ClassicW;
            for (int x = 40; x < ClassicW - 40; x += 4) {
                int c = src[row + x];
                if ((((c >> 16) & 0xFF) > 30) || (((c >> 8) & 0xFF) > 30)) nonBlack++;
            }
            hasSolidBotBar = (nonBlack > 18);
        }
        BlitMaskedUiPixels(dst, src, _dialogUiMask, hudX, true, topH, hasSolidBotBar ? botH : 0);
    }

    private void BuildInGameDialogMask(int[] src, f fInst, bool[] mask, out int topH, out int botH, bool stripBlackBars) {
        Array.Clear(mask, 0, mask.Length);

        // 1. Exact Top & Bottom HUD bands from fInst's live panel table
        ComputeActiveHudBands(fInst, out topH, out botH);
        bool isNonRts = IsNonRtsMission(fInst);
        bool bottomUnitPanel = HasBottomUnitPanel(fInst);
        if (bottomUnitPanel) topH = 0;
        else if (!isNonRts && topH < 22 && fInst.f_a__Arr_Z != null && fInst.f_a__Arr_Z[0] != 0) topH = 22;
        if (botH < 22) botH = 22;

        // If stripBlackBars is active (live cutscene/dialogue), check if bottom bar is pure black letterbox!
        bool bottomIsBlackBar = false;
        if (stripBlackBars) {
            int blackPx = 0, totalPx = 0;
            for (int y = Math.Max(0, ClassicH - botH); y < ClassicH; y += 2) {
                int row = y * ClassicW;
                for (int x = 36; x < ClassicW - 36; x += 2) {
                    int c = src[row + x];
                    totalPx++;
                    if (((c >> 16) & 0xFF) <= 14 && ((c >> 8) & 0xFF) <= 14 && (c & 0xFF) <= 14) blackPx++;
                }
            }
            bottomIsBlackBar = (totalPx > 0 && blackPx > (totalPx * 75) / 100);
        }

        for (int y = 0; y < Math.Min(ClassicH, topH); y++) {
            int row = y * ClassicW;
            for (int x = 0; x < ClassicW; x++) {
                if (!stripBlackBars) mask[row + x] = true;
                else {
                    int c = src[row + x];
                    if (((c >> 16) & 0xFF) > 14 || ((c >> 8) & 0xFF) > 14 || (c & 0xFF) > 14) mask[row + x] = true;
                }
            }
        }
        for (int y = Math.Max(0, ClassicH - botH); y < ClassicH; y++) {
            int row = y * ClassicW;
            for (int x = 0; x < ClassicW; x++) {
                if (!bottomIsBlackBar) mask[row + x] = true;
                else {
                    int c = src[row + x];
                    if (((c >> 16) & 0xFF) > 14 || ((c >> 8) & 0xFF) > 14 || (c & 0xFF) > 14) mask[row + x] = true;
                }
            }
        }
        if (bottomIsBlackBar) {
            // Preserve crisp 1px dark outline around floating ✓ / ✗ softkeys on stripped bottom bar
            int y0 = Math.Max(1, ClassicH - botH);
            for (int y = y0; y < ClassicH - 1; y++) {
                int row = y * ClassicW;
                for (int x = 1; x < ClassicW - 1; x++) {
                    int idx = row + x;
                    if (mask[idx]) continue;
                    int c = src[idx];
                    if (((c >> 16) & 0xFF) <= 14 && ((c >> 8) & 0xFF) <= 14 && (c & 0xFF) <= 14) {
                        if (mask[idx - 1] || mask[idx + 1] || mask[idx - ClassicW] || mask[idx + ClassicW]) {
                            // Only outline pixels immediately adjacent to bright softkey pixels
                            int n0 = src[idx - 1], n1 = src[idx + 1], n2 = src[idx - ClassicW], n3 = src[idx + ClassicW];
                            if (((n0 & 0x00FFFFFF) > 0x101010) || ((n1 & 0x00FFFFFF) > 0x101010) ||
                                ((n2 & 0x00FFFFFF) > 0x101010) || ((n3 & 0x00FFFFFF) > 0x101010)) {
                                mask[idx] = true;
                            }
                        }
                    }
                }
            }
        }

        // 2. Exact pixel-diff against the engine's untouched background buffer!
        bool hasExactRef = false;
        int midDiffCount = 0;
        int hiddenTopBarH = 0;
        if ((isNonRts || bottomUnitPanel) && topH == 0 && fInst.f_a__Arr_Z != null) {
            if (fInst.f_a__Arr_Z.Length > 4 && fInst.f_a__Arr_Z[4] != 0) hiddenTopBarH = Math.Max(52, fInst.f_bb__I);
            else if (fInst.f_a__Arr_Z[0] != 0) hiddenTopBarH = Math.Max(22, fInst.f_bb__I);
        }
        int yStart = Math.Max(topH, hiddenTopBarH);
        int yEnd = Math.Min(ClassicH, ClassicH - botH);
        if (f.f_a__Arr_Ljavax_microedition_lcdui_Image_ != null) {
            int refIdx = (fInst.f_Q__B == 25) ? 1 : ((fInst.f_c__Arr_B != null && fInst.f_c__Arr_B.Length > 1) ? (int)fInst.f_c__Arr_B[1] : 1);
            if (refIdx >= 0 && refIdx < f.f_a__Arr_Ljavax_microedition_lcdui_Image_.Length) {
                JImage refImg = f.f_a__Arr_Ljavax_microedition_lcdui_Image_[refIdx] as JImage;
                int[] rPx = null;
                int rw = 0, rh = 0;
                if (refImg != null) {
                    if (refImg.HdBitmap != null) {
                        int needRef = refImg.Width * refImg.Height;
                        if (_hdDownSampleRef.Length < needRef) _hdDownSampleRef = new int[needRef];
                        DownsampleHdBitmap(refImg.HdBitmap, refImg.Width, refImg.Height, _hdDownSampleRef);
                        rPx = _hdDownSampleRef;
                        rw = refImg.Width;
                        rh = refImg.Height;
                    } else if (refImg.Pixels != null && refImg.Width > 0 && refImg.Height > 0) {
                        rPx = refImg.Pixels;
                        rw = refImg.Width;
                        rh = refImg.Height;
                    }
                }
                if (rPx != null && rw > 0 && rh > 0) {
                    int offX = 11 - fInst.f_a__S;
                    int offY = (fInst.f_Q__B == 25)
                        ? (8 - fInst.f_b__S)
                        : (8 - fInst.f_b__S - (fInst.f_bb__I - fInst.f_ax__B));

                    int midChecked = 0, midChanged = 0;
                    for (int y = yStart; y < yEnd; y++) {
                        int ry = y + offY;
                        if (ry < 0 || ry >= rh) continue;
                        int rRow = ry * rw;
                        int sRow = y * ClassicW;
                        for (int x = 0; x < ClassicW; x++) {
                            int rx = x + offX;
                            if (rx >= 0 && rx < rw) {
                                midChecked++;
                                if (src[sRow + x] != rPx[rRow + rx]) midChanged++;
                            }
                        }
                    }

                    if (midChecked > 1000 && midChanged < (midChecked * 85) / 100) {
                        hasExactRef = true;
                        midDiffCount = midChanged;
                        for (int y = yStart; y < yEnd; y++) {
                            int ry = y + offY;
                            if (ry < 0 || ry >= rh) continue;
                            int rRow = ry * rw;
                            int sRow = y * ClassicW;
                            for (int x = 0; x < ClassicW; x++) {
                                int rx = x + offX;
                                if (rx >= 0 && rx < rw && src[sRow + x] != rPx[rRow + rx]) {
                                    mask[sRow + x] = true;
                                }
                            }
                        }
                    }
                }
            }
        }

        if (!hasExactRef && _hasClassicMapSnapshot) {
            int midTotal = Math.Max(1, (yEnd - yStart) * ClassicW);
            int snapDiff = 0;
            for (int y = yStart; y < yEnd; y++) {
                int row = y * ClassicW;
                for (int x = 0; x < ClassicW; x++) {
                    if (src[row + x] != _lastClassicMapSnapshot[row + x]) snapDiff++;
                }
            }
            if (snapDiff < (midTotal * 85) / 100) {
                hasExactRef = true;
                midDiffCount = snapDiff;
                for (int y = yStart; y < yEnd; y++) {
                    int row = y * ClassicW;
                    for (int x = 0; x < ClassicW; x++) {
                        if (src[row + x] != _lastClassicMapSnapshot[row + x]) mask[row + x] = true;
                    }
                }
            }
        }

        // 3. Fallback parchment-scroll detector ONLY when no exact reference buffer matched
        if (!hasExactRef) {
            int pMinX = ClassicW, pMaxX = -1, pMinY = ClassicH, pMaxY = -1;
            for (int y = Math.Max(16, yStart); y < Math.Min(ClassicH - 16, ClassicH - botH + 4); y++) {
                int row = y * ClassicW;
                int tanCount = 0, rowMinX = ClassicW, rowMaxX = -1;
                for (int x = 6; x < ClassicW - 6; x++) {
                    int c = src[row + x];
                    int r = (c >> 16) & 0xFF, g = (c >> 8) & 0xFF, b = c & 0xFF;
                    if (r >= 178 && r <= 220 && g >= 158 && g <= 202 && b >= 74 && b <= 118) {
                        tanCount++;
                        if (x < rowMinX) rowMinX = x;
                        if (x > rowMaxX) rowMaxX = x;
                    }
                }
                if (tanCount >= 64) {
                    if (rowMinX < pMinX) pMinX = rowMinX;
                    if (rowMaxX > pMaxX) pMaxX = rowMaxX;
                    if (y < pMinY) pMinY = y;
                    if (y > pMaxY) pMaxY = y;
                }
            }
            if (pMaxX > pMinX && pMaxY > pMinY) {
                int x0 = Math.Max(0, pMinX - 6);
                int x1 = Math.Min(ClassicW - 1, pMaxX + 6);
                int y0 = Math.Max(0, pMinY - 12);
                int y1 = Math.Min(ClassicH - 1, pMaxY + 6);
                for (int y = y0; y <= y1; y++) {
                    int row = y * ClassicW;
                    for (int x = x0; x <= x1; x++) mask[row + x] = true;
                }
            }
        } else if (midDiffCount > 0) {
            // 4. Preserve dark 1-2px borders over black Fog of War, then flood-fill from outside to seal ALL interior holes!
            for (int pass = 0; pass < 2; pass++) {
                for (int y = 1; y < ClassicH - 1; y++) {
                    int row = y * ClassicW;
                    for (int x = 1; x < ClassicW - 1; x++) {
                        int idx = row + x;
                        if (mask[idx]) continue;
                        int c = src[idx];
                        int r = (c >> 16) & 0xFF, g = (c >> 8) & 0xFF, b = c & 0xFF;
                        if (r < 56 && g < 56 && b < 56) {
                            if (mask[idx - 1] || mask[idx + 1] || mask[idx - ClassicW] || mask[idx + ClassicW]) {
                                mask[idx] = true;
                            }
                        }
                    }
                }
            }

            bool[] outside = _dialogOutside;
            Array.Clear(outside, 0, outside.Length);
            int[] q = _dialogFloodQueue;
            int qHead = 0, qTail = 0;
            for (int y = yStart; y < yEnd; y++) {
                int li = y * ClassicW;
                if (!mask[li] && !outside[li]) { outside[li] = true; q[qTail++] = li; }
                int ri = li + (ClassicW - 1);
                if (!mask[ri] && !outside[ri]) { outside[ri] = true; q[qTail++] = ri; }
            }
            while (qHead < qTail) {
                int cur = q[qHead++];
                int cx = cur % ClassicW;
                int cy = cur / ClassicW;
                if (cx > 0) {
                    int n = cur - 1;
                    if (!mask[n] && !outside[n]) { outside[n] = true; q[qTail++] = n; }
                }
                if (cx < ClassicW - 1) {
                    int n = cur + 1;
                    if (!mask[n] && !outside[n]) { outside[n] = true; q[qTail++] = n; }
                }
                if (cy > 0) {
                    int n = cur - ClassicW;
                    if (!mask[n] && !outside[n]) { outside[n] = true; q[qTail++] = n; }
                }
                if (cy < ClassicH - 1) {
                    int n = cur + ClassicW;
                    if (!mask[n] && !outside[n]) { outside[n] = true; q[qTail++] = n; }
                }
            }
            for (int i = 0; i < mask.Length; i++) {
                if (!outside[i]) mask[i] = true;
            }
        }
    }

    private void DownsampleHdBitmap(Bitmap hdBmp, int logW, int logH, int[] dstOut) {
        if (hdBmp == null || dstOut == null) return;
        int s = Math.Max(1, hdBmp.Width / Math.Max(1, logW));
        int bw = hdBmp.Width, bh = hdBmp.Height;
        int needed = bw * bh;
        if (_hdGameThreadTemp.Length < needed) _hdGameThreadTemp = new int[needed];
        BitmapData bd = hdBmp.LockBits(new Rectangle(0, 0, bw, bh), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try {
            Marshal.Copy(bd.Scan0, _hdGameThreadTemp, 0, needed);
        } finally {
            hdBmp.UnlockBits(bd);
        }
        int half = s / 2;
        for (int y = 0; y < logH; y++) {
            int sy = Math.Min(bh - 1, y * s + half);
            int sRow = sy * bw;
            int dRow = y * logW;
            if (dRow + logW > dstOut.Length) break;
            for (int x = 0; x < logW; x++) {
                int sx = Math.Min(bw - 1, x * s + half);
                dstOut[dRow + x] = _hdGameThreadTemp[sRow + sx];
            }
        }
    }

    private void OverlayGameplayHudPixels(int[] dst, f fInst) {
        int hudX = (WideW - ClassicW) / 2; // 164
        int[] cPx = _classicScreen.Pixels;
        if (fInst.f_a__Arr_Z != null) {
            int topH, botH;
            ComputeActiveHudBands(fInst, out topH, out botH);
            int cleanEdge = 2;
            if (topH > cleanEdge) {
                int bodyH = topH - cleanEdge;
                BuildHudOverlayPixelMask(cPx, bodyH);
                bool bottomUnit = HasBottomUnitPanel(fInst);
                Rectangle unitRect = bottomUnit ? GetUnitPanelVirtualRect(fInst, bodyH) : new Rectangle(hudX, 0, ClassicW, bodyH);
                int dstX = unitRect.X;
                int dstY = unitRect.Y;
                for (int y = 0; y < bodyH; y++) {
                    if (dstY + y < 0 || dstY + y >= WideH) continue;
                    int sRow = y * ClassicW;
                    int dRow = (dstY + y) * WideW + dstX;
                    for (int x = 0; x < ClassicW; x++) {
                        if (bottomUnit || !_hasHudMapReference || _hudBandUiMask[sRow + x]) dst[dRow + x] = cPx[sRow + x];
                    }
                }
                DrawHudCapBorders(dst, dstX, dstY, ClassicW, bodyH);
                int gold = unchecked((int)0xFF8C734B);
                int dark = unchecked((int)0xFF241C12);
                if (bottomUnit && dstY >= 2) {
                    for (int x = Math.Max(0, dstX - 2); x < Math.Min(WideW, dstX + ClassicW + 2); x++) {
                        dst[(dstY - 1) * WideW + x] = gold;
                        dst[(dstY - 2) * WideW + x] = dark;
                    }
                }
                int bY = Math.Min(WideH - 2, dstY + bodyH);
                for (int x = Math.Max(0, dstX - 2); x < Math.Min(WideW, dstX + ClassicW + 2); x++) {
                    dst[bY * WideW + x] = gold;
                    dst[(bY + 1) * WideW + x] = dark;
                }
            }
            // Widescreen mode replaces the classic J2ME bottom bar with PrehistoricHudMenu.
        }
    }

    private static int HudWingColor(int row, int startY, int endY) {
        float t = (float)(row - startY) / Math.Max(1, endY - startY - 1);
        int r = (int)(171 + 30 * t), g = (int)(146 + 32 * t), b = (int)(57 + 23 * t);
        return unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
    }

    private static void FillHudSideWingsPixels(int[] dst, int startY, int endY, int hudX) {
        startY = Math.Max(0, startY);
        endY = Math.Min(WideH, endY);
        if (startY >= endY) return;
        for (int y = startY; y < endY; y++) {
            int color = HudWingColor(y, startY, endY);
            int row = y * WideW;
            for (int x = 0; x < hudX; x++) dst[row + x] = color;
            for (int x = hudX + ClassicW; x < WideW; x++) dst[row + x] = color;
        }
    }

    private static void DrawContinuousHudBorderPixels(int[] dst, int bandY, int bandH, bool top) {
        int[] colors = top
            ? new int[] { unchecked((int)0xFFE0C96F), unchecked((int)0xFF765B2A), unchecked((int)0xFF49341B), unchecked((int)0xFF261B10) }
            : new int[] { unchecked((int)0xFFE0C96F), unchecked((int)0xFF765B2A), unchecked((int)0xFF49341B), unchecked((int)0xFF261B10) };
        int start = top ? bandY - colors.Length : bandY;
        for (int i = 0; i < colors.Length; i++) {
            int y = start + i;
            if (y < 0 || y >= WideH) continue;
            int row = y * WideW;
            for (int x = 0; x < WideW; x++) dst[row + x] = colors[i];
        }
        if (top && bandH > 1) {
            int row = WideW;
            for (int x = 0; x < WideW; x++) dst[row + x] = unchecked((int)0xFF9A7B39);
        } else if (!top && bandH > 1) {
            int row = (WideH - 1) * WideW;
            for (int x = 0; x < WideW; x++) dst[row + x] = unchecked((int)0xFF261B10);
            row = (WideH - 2) * WideW;
            for (int x = 0; x < WideW; x++) dst[row + x] = unchecked((int)0xFFD3B85B);
        }
    }

    /// <summary>
    /// Extends the Main Menu / Language Screen across the full 568x320 16:9 canvas using ONLY
    /// the game's own original pixel-art sprite sheets (pi0_16 clouds, pi0_17 mountains,
    /// pi0_08 grass, pi0_07 modular trunks/palms/canopies/bushes, pi0_11 rocks) — zero seam, 100% authentic art!
    /// </summary>
    private void DrawExtendedPixelArtMenu(JImage target, f fInst, int[] classicPixels) {
        JGraphics g = target.GetGraphics();
        g.SetClip(0, 0, WideW, WideH);

        // 1. Exact sky blue sampled directly from the top sky pixel of the live original menu!
        int skyCol = unchecked((int)0xFF8FC7FF);
        if (classicPixels != null && classicPixels.Length > 6 * ClassicW + 2) {
            int sCol = classicPixels[4 * ClassicW + 2];
            if ((sCol & 0xFF) > 175 && ((sCol >> 16) & 0xFF) < 165) skyCol = sCol;
        } else if (_classicScreen != null && _classicScreen.HdBitmap != null) {
            try {
                int sc = Math.Max(1, HdAssetPack.RenderScale);
                Color c = _classicScreen.HdBitmap.GetPixel(2 * sc, 4 * sc);
                if (c.B > 175 && c.R < 165) skyCol = c.ToArgb();
            } catch { }
        }
        int[] dst = target.Pixels;
        if (target.HdGraphics == null) {
            for (int i = 0; i < dst.Length; i++) dst[i] = skyCol;
        } else {
            g.SetColor(skyCol & 0x00FFFFFF);
            g.FillRect(0, 0, WideW, WideH);
        }

        // Retrieve the game's own loaded pi0 sprite sheets
        JImage[] pi0 = null;
        if (fInst != null && fInst.f_a__Arr_Arr_Ljavax_microedition_lcdui_Image_ != null &&
            fInst.f_a__Arr_Arr_Ljavax_microedition_lcdui_Image_.Length > 0) {
            object[] raw0 = fInst.f_a__Arr_Arr_Ljavax_microedition_lcdui_Image_[0] as object[];
            if (raw0 != null && raw0.Length >= 18) {
                pi0 = new JImage[raw0.Length];
                for (int i = 0; i < raw0.Length; i++) pi0[i] = raw0[i] as JImage;
            }
        }
        if (pi0 == null) return;

        int tick = fInst != null ? fInst.f_p__I : 0;

        // 2. Original fluffy pixel-art clouds (pi0_16: exact clean cloud rects — smooth slow one-way drift across full 16:9 sky!)
        JImage clouds = pi0[16];
        if (clouds != null) {
            int span = WideW + 96;
            int cx1 = ((tick / 3) + 28) % span - 52;
            int cx2 = ((tick / 4) + 178) % span - 52;
            int cx3 = ((tick / 3) + 345) % span - 52;
            int cx4 = ((tick / 5) + 492) % span - 52;
            int cx5 = ((tick / 4) + 562) % span - 52;
            g.DrawRegion(clouds, 0, 0, 48, 32, 0, cx1, 22, 20);   // Big bright white cloud
            g.DrawRegion(clouds, 0, 32, 44, 38, 0, cx2, 68, 20);  // Wide pale-blue cloud (clean w=44!)
            g.DrawRegion(clouds, 45, 32, 31, 24, 0, cx3, 36, 20); // Medium puffy cloud
            g.DrawRegion(clouds, 57, 56, 20, 16, 0, cx4, 98, 20); // Small distant cloud
            g.DrawRegion(clouds, 45, 32, 31, 24, 0, cx5, 134, 20);// Lower gentle wing cloud
        }

        // 3. Original distant teal-green mountains (pi0_17: 176x30) aligned smoothly across x=164 and x=404
        JImage mtns = pi0[17];
        if (mtns != null) {
            int mtnY = 226;
            g.DrawImage(mtns, -16, mtnY, 20);
            g.DrawImage(mtns, 130, mtnY, 20);
            g.DrawImage(mtns, 340, mtnY, 20);
            g.DrawImage(mtns, 490, mtnY, 20);
            g.SetColor(0x1D5B22);
            g.FillRect(0, mtnY + mtns.Height - 3, WideW, 18);
        }

        // 4. Original lush green grass tiles (pi0_08: left 22x16 strip) across bottom floor
        JImage terrain = pi0[8];
        if (terrain != null) {
            for (int gy = 256; gy < WideH; gy += 16) {
                for (int gx = 0; gx < WideW; gx += 22) {
                    int tyOff = (((gx / 22) + (gy / 16)) % 3) * 16;
                    g.DrawRegion(terrain, 0, tyOff, 22, 16, 0, gx, gy, 20);
                }
            }
        }

        // 5. Dense multi-layered original pixel-art prehistoric jungle matching the exact richness of the center scene!
        JImage f = pi0[7];
        if (f != null) {
            Action<int, int, int> DrawPalm = (px, py, variant) => {
                g.DrawRegion(f, 0, 0, 8, 38, 0, px + 7, py + 12, 20);
                if (variant == 0) g.DrawRegion(f, 8, 20, 21, 18, 0, px, py, 20);
                else if (variant == 1) g.DrawRegion(f, 30, 0, 22, 19, 0, px, py, 20);
                else g.DrawRegion(f, 8, 38, 22, 23, 0, px, py - 2, 20);
            };
            Action<int, int, int> DrawLeafTree = (px, py, variant) => {
                g.DrawRegion(f, 0, 41, 8, 28, 0, px + 7, py + 14, 20);
                if (variant == 0) g.DrawRegion(f, 30, 36, 22, 22, 0, px, py, 20);
                else g.DrawRegion(f, 8, 62, 22, 16, 0, px, py + 2, 20); // Clean h=16 (no red mushroom dots!)
            };

            // Layer A: Dense dark canopy forest wall filling horizon gap seamlessly across both wings
            for (int tx = -6; tx <= 142; tx += 15) {
                g.DrawRegion(f, (tx % 2 == 0) ? 8 : 30, (tx % 2 == 0) ? 62 : 36, 22, (tx % 2 == 0) ? 16 : 22, 0, tx, 240 + ((tx * 3) & 7), 20);
                g.DrawRegion(f, 8, 62, 22, 16, 0, tx + 4, 254 + ((tx * 5) & 7), 20);
            }
            for (int tx = 404; tx <= 562; tx += 15) {
                g.DrawRegion(f, (tx % 2 == 0) ? 8 : 30, (tx % 2 == 0) ? 62 : 36, 22, (tx % 2 == 0) ? 16 : 22, 0, tx, 240 + ((tx * 3) & 7), 20);
                g.DrawRegion(f, 8, 62, 22, 16, 0, tx + 4, 254 + ((tx * 5) & 7), 20);
            }

            // Layer B: Tall staggered jungle trees & palms (keep clear of x=164 / x=404 center seams!)
            DrawLeafTree(-4, 220, 0);
            DrawPalm(16, 228, 1);
            DrawLeafTree(36, 224, 1);
            DrawPalm(58, 218, 0);
            DrawLeafTree(78, 232, 0);
            DrawPalm(98, 226, 2);
            DrawLeafTree(120, 222, 1);
            DrawPalm(138, 234, 1);
            DrawLeafTree(142, 218, 0);

            DrawLeafTree(405, 220, 1);
            DrawPalm(416, 232, 0);
            DrawLeafTree(436, 224, 0);
            DrawPalm(458, 220, 2);
            DrawLeafTree(478, 230, 1);
            DrawPalm(500, 218, 1);
            DrawLeafTree(522, 226, 0);
            DrawPalm(542, 222, 0);

            // Layer C: Lush overlapping midground foliage clusters (100% clean bush rects — zero stray pixels!)
            for (int bx = 2; bx <= 148; bx += 22) {
                g.DrawRegion(f, 30, 58, 21, 16, 0, bx, 268 + ((bx * 3) % 10), 20);
                g.DrawRegion(f, 28, 75, 20, 16, 0, bx + 10, 280 + ((bx * 7) % 10), 20);
            }
            for (int bx = 418; bx <= 548; bx += 22) {
                g.DrawRegion(f, 30, 58, 21, 16, 0, bx, 268 + ((bx * 3) % 10), 20);
                // Keep bottom-left of right wing (x=404..456, y>=296) clear so the extended pond flows organically!
                if (bx >= 452) {
                    g.DrawRegion(f, 28, 75, 20, 16, 0, bx + 10, 280 + ((bx * 7) % 10), 20);
                }
            }

            // 6. Seamlessly extend the center village's bottom-right pond across x=404 into a natural curved cove (x=404..458, y=307..320)!
            if (terrain != null && target.HdGraphics == null) {
                int[] wPx = terrain.Pixels;
                int tw = terrain.Width;
                int th = terrain.Height;
                int bankOuter = unchecked((int)0xFF946622);
                int bankInner = unchecked((int)0xFF144A84);
                for (int py = 307; py < WideH; py++) {
                    // Organic curved eastern shoreline aligned cleanly with the center pond's water edge at x=404
                    double dy = (py - 319.0) / 12.2;
                    int maxW = (int)Math.Round(52.0 * Math.Sqrt(Math.Max(0.0, 1.0 - dy * dy)));
                    if (maxW < 2) continue;
                    int endX = Math.Min(WideW - 1, 404 + maxW);
                    int dRow = py * WideW;
                    for (int px = 403; px <= endX; px++) {
                        int distEdge = endX - px;
                        int distTop = py - 307;
                        if (distEdge == 0 || (distTop == 0 && px > 406)) {
                            dst[dRow + px] = bankOuter;
                        } else if (distEdge <= 1 || (distTop <= 1 && px > 405)) {
                            dst[dRow + px] = bankInner;
                        } else {
                            // Authentic pi0_08 blue water texture strip (x=44..65) with subtle slow shimmer
                            int wx = 44 + ((px + (tick / 8)) % 22);
                            int wy = (py % th);
                            dst[dRow + px] = wPx[wy * tw + wx];
                        }
                    }
                }
            } else if (terrain != null && target.HdGraphics != null) {
                int sc = target.HdCanvasScale;
                Graphics hg = target.HdGraphics;
                using (var clipPath = new GraphicsPath())
                using (var strokeArc = new GraphicsPath())
                using (var outerArc = new GraphicsPath()) {
                    clipPath.AddArc((404 - 52) * sc, 307 * sc, 104 * sc, 26 * sc, -90, 180);
                    clipPath.AddLine(404 * sc, 333 * sc, 400 * sc, 333 * sc);
                    clipPath.AddLine(400 * sc, 333 * sc, 400 * sc, 307 * sc);
                    clipPath.CloseFigure();

                    // Open arcs only — never close the chord at x=404 so no vertical seam cuts the pond!
                    strokeArc.AddArc((404 - 52) * sc, 307 * sc, 104 * sc, 26 * sc, -90, 180);
                    outerArc.AddArc((404 - 52) * sc, 306 * sc, 105 * sc, 27 * sc, -90, 180);

                    Region prevClip = hg.Clip;
                    hg.SetClip(clipPath, CombineMode.Intersect);
                    int shimmer = (tick / 8) % 22;
                    for (int wx = 400 - shimmer; wx < 464; wx += 22) {
                        g.DrawRegion(terrain, 44, 0, 22, 16, 0, wx, 307, 20);
                    }
                    hg.Clip = prevClip;

                    var prevSmooth = hg.SmoothingMode;
                    hg.SmoothingMode = SmoothingMode.None;
                    using (var penIn = new Pen(Color.FromArgb(20, 74, 132), Math.Max(1, sc)))
                    using (var penOut = new Pen(Color.FromArgb(148, 102, 34), Math.Max(1, sc))) {
                        hg.DrawPath(penIn, strokeArc);
                        hg.DrawPath(penOut, outerArc);
                    }
                    hg.SmoothingMode = prevSmooth;
                }
            }
            // Pond details from pi0_07: gentle water ripple, lily pads & reeds/cattails at the eastern shore!
            int ripOff = ((tick / 6) % 2);
            g.DrawRegion(f, 17, 120, 10, 7, 0, 418 + ripOff, 312, 20);
            g.DrawRegion(f, 26, 115, 10, 5, 0, 434, 312, 20); // Pink lily pad
            g.DrawRegion(f, 36, 115, 9, 5, 0, 410, 311, 20);  // Yellow lily pad
            g.DrawRegion(f, 46, 115, 6, 17, 0, 452, 299, 20); // Shoreline reeds & cattail!

            // Layer D: Clean foreground bushes (softening transitions without stacking dark shrubs on x=404), mushrooms & wildflowers
            g.DrawRegion(f, 28, 75, 20, 16, 0, 8, 294, 20);
            g.DrawRegion(f, 30, 58, 21, 16, 0, 146, 274, 20);
            g.DrawRegion(f, 28, 75, 20, 16, 0, 144, 290, 20);
            g.DrawRegion(f, 30, 58, 21, 16, 0, 422, 274, 20);
            g.DrawRegion(f, 30, 58, 21, 16, 0, 536, 294, 20);
            g.DrawRegion(f, 5, 79, 13, 4, 0, 44, 304, 20);  // Clean red mushrooms (h=4!)
            g.DrawRegion(f, 5, 79, 13, 4, 0, 118, 306, 20);
            g.DrawRegion(f, 5, 79, 13, 4, 0, 514, 302, 20);
            // Clean wildflowers (y=115, h=5 — positioned clearly in view, never under the bottom-left hint pill!)
            g.DrawRegion(f, 0, 115, 26, 5, 0, 132, 310, 20);
            g.DrawRegion(f, 0, 115, 26, 5, 0, 474, 310, 20);
        }

        // 7. Original mossy rocks (pi0_11: 94x28) nestled cleanly on the left & right grass (clear of the pond!)
        JImage rocks = pi0[11];
        if (rocks != null) {
            g.DrawRegion(rocks, 0, 0, 46, 28, 0, 88, 288, 20);
            g.DrawRegion(rocks, 46, 0, 46, 28, 0, 468, 288, 20);
        }
    }

    /// <summary>
    /// Draws un-sliced overlapping pixel-art jungle trees & bushes straddling x=164 and x=404
    /// AFTER the 240x320 center menu is blitted, erasing the hard vertical cut lines cleanly while
    /// keeping y &lt;= 300 so the green check mark, red X softkey, scroll, and campfire figures stay unobstructed.
    /// </summary>
    private void DrawSunnyMenuSeamBridge(JImage target, f fInst) {
        if (target == null || fInst == null || fInst.f_a__Arr_Arr_Ljavax_microedition_lcdui_Image_ == null ||
            fInst.f_a__Arr_Arr_Ljavax_microedition_lcdui_Image_.Length <= 0) return;
        object[] raw0 = fInst.f_a__Arr_Arr_Ljavax_microedition_lcdui_Image_[0] as object[];
        if (raw0 == null || raw0.Length <= 7) return;
        JImage f = raw0[7] as JImage;
        if (f == null) return;

        JGraphics g = target.GetGraphics();
        g.SetClip(0, 0, WideW, WideH);

        // Left seam bridge (x = 164), bottom strictly <= 300 (clear of green check softkey)
        g.DrawRegion(f, 0, 41, 8, 28, 0, 160, 234, 20);
        g.DrawRegion(f, 30, 36, 22, 22, 0, 153, 220, 20);
        g.DrawRegion(f, 8, 62, 22, 16, 0, 153, 252, 20);
        g.DrawRegion(f, 30, 36, 22, 22, 0, 151, 258, 20);
        g.DrawRegion(f, 30, 58, 21, 16, 0, 154, 272, 20);
        g.DrawRegion(f, 28, 75, 20, 16, 0, 152, 283, 20);

        // Right seam bridge (x = 404), bottom strictly <= 300 (clear of red X softkey & pond shoreline)
        g.DrawRegion(f, 0, 41, 8, 28, 0, 400, 232, 20);
        g.DrawRegion(f, 8, 62, 22, 16, 0, 393, 220, 20);
        g.DrawRegion(f, 8, 62, 22, 16, 0, 394, 248, 20);
        g.DrawRegion(f, 30, 36, 22, 22, 0, 395, 256, 20);
        g.DrawRegion(f, 30, 58, 21, 16, 0, 394, 272, 20);
        g.DrawRegion(f, 28, 75, 20, 16, 0, 397, 283, 20);
    }

    private void DrawCleanDarkBackdrop(int[] dst) {
        for (int y = 0; y < WideH; y++) {
            int r = 20 + (y * 10) / WideH;
            int gr = 16 + (y * 8) / WideH;
            int b = 12 + (y * 6) / WideH;
            int col = unchecked((int)0xFF000000) | (r << 16) | (gr << 8) | b;
            int row = y * WideW;
            for (int x = 0; x < WideW; x++) dst[row + x] = col;
        }
    }

    private void BlitMaskedHdUi(Bitmap dstBmp, Bitmap srcBmp, bool[] mask, int hudX, int s) {
        int dw = dstBmp.Width, dh = dstBmp.Height;
        int sw = srcBmp.Width, sh = srcBmp.Height;
        if (_hdSrcBlitTemp.Length < sw * sh) _hdSrcBlitTemp = new int[sw * sh];
        if (_hdDstBlitTemp.Length < dw * dh) _hdDstBlitTemp = new int[dw * dh];
        int[] sPx = _hdSrcBlitTemp;
        int[] dPx = _hdDstBlitTemp;
        BitmapData sbd = srcBmp.LockBits(new Rectangle(0, 0, sw, sh), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        BitmapData dbd = dstBmp.LockBits(new Rectangle(0, 0, dw, dh), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try {
            Marshal.Copy(sbd.Scan0, sPx, 0, sw * sh);
            Marshal.Copy(dbd.Scan0, dPx, 0, dw * dh);
            int dstOffX = hudX * s;
            for (int y = 0; y < ClassicH; y++) {
                int mRow = y * ClassicW;
                for (int x = 0; x < ClassicW; x++) {
                    if (!mask[mRow + x]) continue;
                    int sy0 = y * s;
                    int sx0 = x * s;
                    int dx0 = dstOffX + sx0;
                    for (int ky = 0; ky < s; ky++) {
                        int sRow = (sy0 + ky) * sw + sx0;
                        int dRow = (sy0 + ky) * dw + dx0;
                        for (int kx = 0; kx < s; kx++) dPx[dRow + kx] = sPx[sRow + kx];
                    }
                }
            }
            Marshal.Copy(dPx, 0, dbd.Scan0, dw * dh);
        } finally {
            srcBmp.UnlockBits(sbd);
            dstBmp.UnlockBits(dbd);
        }
    }

    private void BlitSunnyMenuCenterHd(Bitmap dstBmp, Bitmap srcBmp, int hudX, int s) {
        int dw = dstBmp.Width, dh = dstBmp.Height;
        int sw = srcBmp.Width, sh = srcBmp.Height;
        if (_hdSrcBlitTemp.Length < sw * sh) _hdSrcBlitTemp = new int[sw * sh];
        if (_hdDstBlitTemp.Length < dw * dh) _hdDstBlitTemp = new int[dw * dh];
        int[] sPx = _hdSrcBlitTemp;
        int[] dPx = _hdDstBlitTemp;
        BitmapData sbd = srcBmp.LockBits(new Rectangle(0, 0, sw, sh), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        BitmapData dbd = dstBmp.LockBits(new Rectangle(0, 0, dw, dh), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try {
            Marshal.Copy(sbd.Scan0, sPx, 0, sw * sh);
            Marshal.Copy(dbd.Scan0, dPx, 0, dw * dh);
            int skyCol = sPx[(4 * s) * sw + (2 * s)];
            int skyR = (skyCol >> 16) & 0xFF, skyG = (skyCol >> 8) & 0xFF, skyB = skyCol & 0xFF;
            int dstOffX = hudX * s;
            int skyBandH = 212 * s;
            int scY = 74 * s, scX0 = 24 * s, scX1 = 216 * s;
            for (int py = 0; py < sh; py++) {
                int sRow = py * sw;
                int dRow = py * dw + dstOffX;
                if (py < skyBandH) {
                    for (int px = 0; px < sw; px++) {
                        int c = sPx[sRow + px];
                        if (c == skyCol) continue;
                        int r = (c >> 16) & 0xFF, g = (c >> 8) & 0xFF, b = c & 0xFF;
                        if (Math.Abs(r - skyR) <= 4 && Math.Abs(g - skyG) <= 4 && Math.Abs(b - skyB) <= 4) continue;
                        bool inScrollInterior = (py >= scY && px >= scX0 && px <= scX1);
                        if (!inScrollInterior && b >= 216 && g >= 170) continue;
                        dPx[dRow + px] = c;
                    }
                } else {
                    Array.Copy(sPx, sRow, dPx, dRow, sw);
                }
            }
            Marshal.Copy(dPx, 0, dbd.Scan0, dw * dh);
        } finally {
            srcBmp.UnlockBits(sbd);
            dstBmp.UnlockBits(dbd);
        }
    }

    private void OverlayGameplayHudHd(Graphics cg, f fInst, int s, bool refreshContours) {
        int hudX = (WideW - ClassicW) / 2;
        if (fInst.f_a__Arr_Z != null) {
            int topH, botH;
            ComputeActiveHudBands(fInst, out topH, out botH);
            const int cleanEdge = 2;
            Bitmap hud = _classicScreen.HdBitmap;
            bool isNonRts = IsNonRtsMission(fInst);
            bool hasUnitPanel = !isNonRts && (fInst.f_a__Arr_Z.Length > 4 && fInst.f_a__Arr_Z[4] != 0);

            int wideTopH = 20;
            int narrowLeftW = 0;
            if (!hasUnitPanel && fInst.f_a__Arr_S != null && fInst.f_a__Arr_S.Length > 195 &&
                fInst.f_a__Arr_B != null && fInst.f_a__Arr_I != null && fInst.f_b__Arr_I != null &&
                fInst.f_c__Arr_I != null && fInst.f_d__Arr_I != null) {
                int tableBase = fInst.f_a__Arr_S[195];
                int pCount = Math.Min(20, fInst.f_a__Arr_Z.Length);
                for (int p = 0; p < pCount; p++) {
                    if (fInst.f_a__Arr_Z[p] == 0) continue;
                    if (isNonRts && (p == 0 || p == 4 || p == 8)) continue;
                    int slotIdx = tableBase + p;
                    if (slotIdx < 0 || slotIdx >= fInst.f_a__Arr_B.Length) continue;
                    int slot = fInst.f_a__Arr_B[slotIdx] & 0xFF;
                    if (slot >= fInst.f_a__Arr_I.Length || slot >= fInst.f_b__Arr_I.Length ||
                        slot >= fInst.f_c__Arr_I.Length || slot >= fInst.f_d__Arr_I.Length) continue;
                    int px = fInst.f_a__S + fInst.f_c__Arr_I[slot];
                    int py = fInst.f_b__S + fInst.f_d__Arr_I[slot];
                    int pw = fInst.f_a__Arr_I[slot];
                    int ph = fInst.f_b__Arr_I[slot];
                    if (py > 40 || ph <= 0 || ph > 110) continue;
                    int endX = px + pw;
                    int endY = py + ph;
                    if (endX >= ClassicW - 16 && endY <= 30) {
                        int trimmedY = endY - cleanEdge;
                        if (trimmedY > wideTopH) wideTopH = trimmedY;
                    }
                    if (px <= 16 && pw > 24 && pw < ClassicW - 40 && endY > 26) {
                        if (endX > narrowLeftW) narrowLeftW = endX;
                    }
                }
            }

            if (topH > cleanEdge) {
                int bodyH = topH - cleanEdge;
                // Fallback detection of left cost plaque width if panel table omits it while Armoury/Build cost bar is drawn
                if (!hasUnitPanel && bodyH > 26 && narrowLeftW <= 0 &&
                    ((fInst.f_a__Arr_Z.Length > 8 && fInst.f_a__Arr_Z[8] != 0) || fInst.f_w__B == 2 || fInst.f_w__B == 4)) {
                    int probeY = Math.Min(bodyH - 4, Math.Max(wideTopH + 4, 28));
                    int detectedW = 0;
                    for (int x = 0; x <= 105 && x < ClassicW; x++) {
                        int c = _lastClassicMapSnapshot[probeY * ClassicW + x];
                        if (IsHudParchmentPixel(c)) {
                            detectedW = x + 3; // Include carved outer dark border right next to parchment
                        } else if (detectedW > 32 && x > detectedW + 4) {
                            break;
                        }
                    }
                    if (detectedW >= 48) narrowLeftW = Math.Min(108, detectedW);
                }

                if (refreshContours || _hudMaskCachedBodyH != bodyH) {
                    BuildHudOverlayPixelMask(_lastClassicMapSnapshot, bodyH);
                    _hudMaskCachedBodyH = bodyH;
                }
                if (!hasUnitPanel && narrowLeftW > 0 && bodyH > 26) {
                    // L-shaped Top Bar + Left Cost Plaque (Armoury / Build): never blit the stale classic
                    // grass patch on the right side underneath the top resource bar!
                    int resH = Math.Max(18, Math.Min(bodyH - 4, wideTopH));
                    int costW = Math.Max(48, Math.Min(ClassicW - 40, narrowLeftW));

                    // 1. Full-width top resource bar
                    cg.DrawImage(hud,
                        new Rectangle(hudX * s, 0, ClassicW * s, resH * s),
                        new Rectangle(0, 0, ClassicW * s, resH * s), GraphicsUnit.Pixel);
                    // 2. Left-aligned cost box directly beneath it
                    cg.DrawImage(hud,
                        new Rectangle(hudX * s, resH * s, costW * s, (bodyH - resH) * s),
                        new Rectangle(0, resH * s, costW * s, (bodyH - resH) * s), GraphicsUnit.Pixel);

                    using (var goldBr = new SolidBrush(Color.FromArgb(255, 166, 134, 68)))
                    using (var darkBr = new SolidBrush(Color.FromArgb(255, 36, 26, 14))) {
                        int bx = hudX * s, bw = ClassicW * s, bh = bodyH * s;
                        int rh = resH * s, cw = costW * s;
                        // Left edge (0..bodyH) & top-right edge (0..resH)
                        cg.FillRectangle(goldBr, bx - s, 0, s, bh + s);
                        cg.FillRectangle(darkBr, bx - 2 * s, 0, s, bh + 2 * s);
                        cg.FillRectangle(goldBr, bx + bw, 0, s, rh + s);
                        cg.FillRectangle(darkBr, bx + bw + s, 0, s, rh + 2 * s);
                        // Bottom edge under right shelf (costW..ClassicW)
                        cg.FillRectangle(goldBr, bx + cw, rh, bw - cw + s, s);
                        cg.FillRectangle(darkBr, bx + cw + s, rh + s, bw - cw + s, s);
                        // Right edge of cost box (resH..bodyH)
                        cg.FillRectangle(goldBr, bx + cw, rh, s, bh - rh + s);
                        cg.FillRectangle(darkBr, bx + cw + s, rh + s, s, bh - rh + s);
                        // Bottom edge of cost box (0..costW)
                        cg.FillRectangle(goldBr, bx - s, bh, cw + s, s);
                        cg.FillRectangle(darkBr, bx - 2 * s, bh + s, cw + 3 * s, s);
                    }
                } else {
                    if (hasUnitPanel) {
                        Rectangle unitRect = GetUnitPanelVirtualRect(fInst, bodyH);
                        int bx = unitRect.X * s, by = unitRect.Y * s, bw = ClassicW * s, bh = bodyH * s;
                        cg.DrawImage(hud,
                            new Rectangle(bx, by, bw, bh),
                            new Rectangle(0, 0, bw, bh), GraphicsUnit.Pixel);
                        using (var goldBr = new SolidBrush(Color.FromArgb(255, 166, 134, 68)))
                        using (var darkBr = new SolidBrush(Color.FromArgb(255, 36, 26, 14))) {
                            // 4-sided outer dark stone border & inner gold bevel around bottom-docked character panel
                            cg.FillRectangle(darkBr, bx - 2 * s, by - 2 * s, bw + 4 * s, s);
                            cg.FillRectangle(darkBr, bx - 2 * s, by + bh + s, bw + 4 * s, s);
                            cg.FillRectangle(darkBr, bx - 2 * s, by - s, s, bh + 2 * s);
                            cg.FillRectangle(darkBr, bx + bw + s, by - s, s, bh + 2 * s);
                            cg.FillRectangle(goldBr, bx - s, by - s, bw + 2 * s, s);
                            cg.FillRectangle(goldBr, bx - s, by + bh, bw + 2 * s, s);
                            cg.FillRectangle(goldBr, bx - s, by, s, bh);
                            cg.FillRectangle(goldBr, bx + bw, by, s, bh);
                        }
                        if (fInst.f_v__B == 1) {
                            DrawSelectedVillagerJobBadgeHd(cg, fInst, unitRect, s);
                        }
                    } else {
                        if (bodyH <= 26) {
                            // Solid top HUD bar: single crisp HD blit — zero portrait holes, faster too!
                            cg.DrawImage(hud,
                                new Rectangle(hudX * s, 0, ClassicW * s, bodyH * s),
                                new Rectangle(0, 0, ClassicW * s, bodyH * s), GraphicsUnit.Pixel);
                        } else {
                            for (int y = 0; y < bodyH; y++) {
                                int x = 0;
                                while (x < ClassicW) {
                                    while (x < ClassicW && _hasHudMapReference && !_hudBandUiMask[y * ClassicW + x]) x++;
                                    int start = x;
                                    while (x < ClassicW && (!_hasHudMapReference || _hudBandUiMask[y * ClassicW + x])) x++;
                                    if (x > start) {
                                        cg.DrawImage(hud,
                                            new Rectangle((hudX + start) * s, y * s, (x - start) * s, s),
                                            new Rectangle(start * s, y * s, (x - start) * s, s), GraphicsUnit.Pixel);
                                    }
                                }
                            }
                        }
                        // Crisp carved stone frame strictly around the floating centered Top HUD bar (no side wings!)
                        using (var goldBr = new SolidBrush(Color.FromArgb(255, 166, 134, 68)))
                        using (var darkBr = new SolidBrush(Color.FromArgb(255, 36, 26, 14))) {
                            int bx = hudX * s, bw = ClassicW * s, bh = bodyH * s;
                            cg.FillRectangle(goldBr, bx - s, 0, s, bh + s);
                            cg.FillRectangle(darkBr, bx - 2 * s, 0, s, bh + 2 * s);
                            cg.FillRectangle(goldBr, bx + bw, 0, s, bh + s);
                            cg.FillRectangle(darkBr, bx + bw + s, 0, s, bh + 2 * s);
                            cg.FillRectangle(goldBr, bx - s, bh, bw + 2 * s, s);
                            cg.FillRectangle(darkBr, bx - 2 * s, bh + s, bw + 4 * s, s);
                        }
                    }
                }
            }
            // Widescreen mode replaces the classic J2ME bottom bar with PrehistoricHudMenu.
        }
    }

    private void DrawSelectedVillagerJobBadgeHd(Graphics cg, f fInst, Rectangle unitRect, int s) {
        int uId = fInst.f_l__B;
        if (uId <= 0) uId = fInst.f_k__B;
        if (uId < 1 || uId > 50 || fInst.f_e__Arr_B == null) return;
        if ((fInst.f_e__Arr_B[1919 + uId] & 0xFF) <= 0) return;

        Color accent;
        string badge = ArmyVisuals.GetVillagerJobBadge(fInst, uId, out accent);
        if (string.IsNullOrEmpty(badge)) return;

        if (_jobBadgeFont == null || _jobBadgeFontScale != s) {
            if (_jobBadgeFont != null) { try { _jobBadgeFont.Dispose(); } catch { } }
            _jobBadgeFont = new Font("Impact", Math.Max(8f, 7.6f * s), FontStyle.Regular, GraphicsUnit.Pixel);
            _jobBadgeFontScale = s;
        }

        var prevSmooth = cg.SmoothingMode;
        var prevHint = cg.TextRenderingHint;
        cg.SmoothingMode = SmoothingMode.AntiAlias;
        cg.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        try {
            SizeF textSz = cg.MeasureString(badge, _jobBadgeFont);
            int padX = 6 * s;
            int minW = 54 * s;
            int maxW = 122 * s;
            int badgeW = Math.Max(minW, Math.Min(maxW, (int)Math.Ceiling(textSz.Width) + padX * 2));
            int badgeH = 12 * s;
            int bx = unitRect.X * s + s;
            int by = unitRect.Y * s - badgeH - 2 * s;
            Rectangle badgeRect = new Rectangle(bx, by, badgeW, badgeH);

            using (var shBr = new SolidBrush(Color.FromArgb(140, 12, 8, 4)))
            using (var bgBr = new LinearGradientBrush(badgeRect, Color.FromArgb(248, 212, 184, 96), Color.FromArgb(248, 152, 118, 48), 90f))
            using (var hiPen = new Pen(Color.FromArgb(255, 240, 220, 144), Math.Max(1f, 0.8f * s)))
            using (var goldPen = new Pen(Color.FromArgb(255, 166, 134, 68), Math.Max(1f, 1.0f * s)))
            using (var darkPen = new Pen(Color.FromArgb(255, 36, 26, 14), Math.Max(1f, 1.2f * s))) {
                cg.FillRectangle(shBr, bx + s, by + s, badgeW, badgeH);
                cg.FillRectangle(bgBr, badgeRect);
                cg.DrawRectangle(hiPen, bx + s, by + s, badgeW - 2 * s, badgeH - 2 * s);
                cg.DrawRectangle(goldPen, bx, by, badgeW, badgeH);
                cg.DrawRectangle(darkPen, bx - s, by - s, badgeW + 2 * s, badgeH + 2 * s);
            }

            using (var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            using (var shBr = new SolidBrush(Color.FromArgb(255, 38, 17, 2)))
            using (var fgBr = new LinearGradientBrush(badgeRect, Color.FromArgb(255, 255, 248, 170), accent, 90f)) {
                int o = Math.Max(1, (int)Math.Round(0.85 * s));
                for (int dx = -o; dx <= o; dx += o) {
                    for (int dy = -o; dy <= o; dy += o) {
                        if (dx == 0 && dy == 0) continue;
                        cg.DrawString(badge, _jobBadgeFont, shBr, new RectangleF(bx + dx, by + dy, badgeW, badgeH), fmt);
                    }
                }
                cg.DrawString(badge, _jobBadgeFont, fgBr, new RectangleF(bx, by, badgeW, badgeH), fmt);
            }
        } finally {
            cg.SmoothingMode = prevSmooth;
            cg.TextRenderingHint = prevHint;
        }
    }

    private static void FillHudSideWingsHd(Graphics cg, int hudX, int startY, int endY, int s) {
        if (endY <= startY) return;
        Rectangle left = new Rectangle(0, startY * s, hudX * s, (endY - startY) * s);
        Rectangle right = new Rectangle((hudX + ClassicW) * s, startY * s,
            (WideW - hudX - ClassicW) * s, (endY - startY) * s);
        using (var leftBrush = new LinearGradientBrush(left, Color.FromArgb(255, 167, 143, 54), Color.FromArgb(255, 201, 181, 86), 90f))
        using (var rightBrush = new LinearGradientBrush(right, Color.FromArgb(255, 167, 143, 54), Color.FromArgb(255, 201, 181, 86), 90f)) {
            cg.FillRectangle(leftBrush, left);
            cg.FillRectangle(rightBrush, right);
        }
    }

    private static void DrawContinuousHudBorderHd(Graphics cg, int bandY, int bandH, bool top, int s) {
        int[] colors = { unchecked((int)0xFFE0C96F), unchecked((int)0xFF765B2A), unchecked((int)0xFF49341B), unchecked((int)0xFF261B10) };
        int start = top ? bandY - colors.Length : bandY;
        for (int i = 0; i < colors.Length; i++) {
            int y = start + i;
            if (y < 0 || y >= WideH) continue;
            using (var brush = new SolidBrush(Color.FromArgb(colors[i])))
                cg.FillRectangle(brush, 0, y * s, WideW * s, s);
        }
        using (var outer = new SolidBrush(Color.FromArgb(255, 38, 27, 16)))
        using (var inner = new SolidBrush(Color.FromArgb(255, 211, 184, 91))) {
            if (top) {
                cg.FillRectangle(outer, 0, 0, WideW * s, s);
                if (bandH > 1) cg.FillRectangle(inner, 0, s, WideW * s, s);
            } else {
                cg.FillRectangle(outer, 0, (WideH - 1) * s, WideW * s, s);
                if (bandH > 1) cg.FillRectangle(inner, 0, (WideH - 2) * s, WideW * s, s);
            }
        }
    }

    // ---- True 16:9 backdrop (replaced l2.png title / splash screen) ----
    private Bitmap _wideBackdropCache;
    private JImage _wideBackdropCacheSrc;
    private int _wideBackdropCacheScale;

    private static bool IsBackdropKeyPixel(Color c) {
        int k = JImage.BackdropKey;
        return Math.Abs(c.R - ((k >> 16) & 0xFF)) <= 3 &&
               Math.Abs(c.G - ((k >> 8) & 0xFF)) <= 3 &&
               Math.Abs(c.B - (k & 0xFF)) <= 3;
    }

    /// <summary>
    /// If the classic layer currently contains the chroma-key block of a widescreen backdrop, draws that 16:9 picture
    /// full-bleed (cover-fit, cached at exact composite resolution) and overlays every non-key classic pixel
    /// (progress bar, text, softkeys...) on top at the classic column. Returns false when no backdrop is active.
    /// </summary>
    private bool TryCompositeWideBackdropHd(Graphics cg, int s, int hudX) {
        JImage back = JImage.WideBackdrop;
        if (back == null || back.HdBitmap == null || _classicScreen == null || _classicScreen.HdBitmap == null) return false;
        Bitmap cls = _classicScreen.HdBitmap;

        int hits = 0;
        int[][] probes = { new[] { 3, 3 }, new[] { ClassicW - 4, 3 }, new[] { 3, ClassicH - 20 }, new[] { ClassicW - 4, ClassicH - 20 } };
        try {
            for (int i = 0; i < probes.Length; i++) {
                if (IsBackdropKeyPixel(cls.GetPixel(probes[i][0] * s, probes[i][1] * s))) hits++;
            }
        } catch { return false; }
        if (hits < 3) return false;

        int dw = WideW * s, dh = WideH * s;
        if (_wideBackdropCache == null || _wideBackdropCacheSrc != back || _wideBackdropCacheScale != s ||
            _wideBackdropCache.Width != dw || _wideBackdropCache.Height != dh) {
            if (_wideBackdropCache != null) { _wideBackdropCache.Dispose(); _wideBackdropCache = null; }
            Bitmap cache = new Bitmap(dw, dh, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(cache)) {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.SmoothingMode = SmoothingMode.HighQuality;
                int iw = back.HdBitmap.Width, ih = back.HdBitmap.Height;
                // "Cover" fit: fill the whole 16:9 canvas, center-crop whatever overflows (a few px for near-16:9 art).
                double scale = Math.Max((double)dw / iw, (double)dh / ih);
                double srcW = dw / scale, srcH = dh / scale;
                RectangleF srcRect = new RectangleF((float)((iw - srcW) / 2.0), (float)((ih - srcH) / 2.0), (float)srcW, (float)srcH);
                using (var ia = new System.Drawing.Imaging.ImageAttributes()) {
                    ia.SetWrapMode(System.Drawing.Drawing2D.WrapMode.TileFlipXY);
                    g.DrawImage(back.HdBitmap, new Rectangle(0, 0, dw, dh), srcRect.X, srcRect.Y, srcRect.Width, srcRect.Height, GraphicsUnit.Pixel, ia);
                }
            }
            _wideBackdropCache = cache;
            _wideBackdropCacheSrc = back;
            _wideBackdropCacheScale = s;
        }

        cg.CompositingMode = CompositingMode.SourceCopy;
        cg.DrawImage(_wideBackdropCache, new Rectangle(0, 0, dw, dh), new Rectangle(0, 0, dw, dh), GraphicsUnit.Pixel);

        // Overlay all non-key classic pixels (loading bar, text...) centered in the widescreen canvas.
        int sw = cls.Width, sh = cls.Height;
        if (_hdSrcBlitTemp.Length < sw * sh) _hdSrcBlitTemp = new int[sw * sh];
        int[] sPx = _hdSrcBlitTemp;
        int[] rowBuf = new int[sw];
        int dstOffX = hudX * s;
        BitmapData sbd = cls.LockBits(new Rectangle(0, 0, sw, sh), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        BitmapData dbd = _compositeBuffer.HdBitmap.LockBits(new Rectangle(0, 0, dw, dh), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try {
            Marshal.Copy(sbd.Scan0, sPx, 0, sw * sh);
            int k = JImage.BackdropKey;
            int kr = (k >> 16) & 0xFF, kg = (k >> 8) & 0xFF, kb = k & 0xFF;
            for (int py = 0; py < sh && py < dh; py++) {
                int sRow = py * sw;
                bool rowTouched = false;
                IntPtr dRowPtr = IntPtr.Add(dbd.Scan0, py * dbd.Stride + dstOffX * 4);
                for (int px = 0; px < sw; px++) {
                    int c = sPx[sRow + px];
                    int r = (c >> 16) & 0xFF, gC = (c >> 8) & 0xFF, b = c & 0xFF;
                    if (Math.Abs(r - kr) <= 3 && Math.Abs(gC - kg) <= 3 && Math.Abs(b - kb) <= 3) continue;
                    if (!rowTouched) {
                        Marshal.Copy(dRowPtr, rowBuf, 0, sw);
                        rowTouched = true;
                    }
                    rowBuf[px] = c;
                }
                if (rowTouched) Marshal.Copy(rowBuf, 0, dRowPtr, sw);
            }
        } finally {
            cls.UnlockBits(sbd);
            _compositeBuffer.HdBitmap.UnlockBits(dbd);
        }
        return true;
    }

    private void CompositeWidescreenFrameHd(f fInst, bool refreshClassicSnapshot) {
        int s = HdAssetPack.RenderScale;
        Graphics cg = _compositeBuffer.HdGraphics;
        cg.ResetClip();
        cg.CompositingMode = CompositingMode.SourceCopy;
        cg.InterpolationMode = InterpolationMode.NearestNeighbor;
        cg.PixelOffsetMode = PixelOffsetMode.Half;
        int hudX = (WideW - ClassicW) / 2; // 164

        if (fInst == null || fInst.f_v__B != 1) {
            // True 16:9 title/splash picture (e.g. replaced l2.png): draw it full-bleed behind the classic UI layer.
            if (TryCompositeWideBackdropHd(cg, s, hudX)) {
                _menuUsesSunnySkyBg = true;   // keeps the "[Enter] Start / [F11] / [H]" hint chip on the splash
                _isInGamePauseDialog = false;
                _lastMapState = 0;
                return;
            }
            try {
                Color cL = _classicScreen.HdBitmap.GetPixel(4 * s, 12 * s);
                Color cR = _classicScreen.HdBitmap.GetPixel((ClassicW - 5) * s, 12 * s);
                _menuUsesSunnySkyBg = (cL.B > 175 && cL.R < 165) || (cR.B > 175 && cR.R < 165);
            } catch { _menuUsesSunnySkyBg = false; }

            bool liveCutsceneHd = IsLiveInMapCutscene(fInst);
            if (liveCutsceneHd) {
                _isInGamePauseDialog = true;
                RenderWidescreenMapPass(fInst);
                int sx, sy, effW, effH;
                GetClampedRenderedSlice(fInst, out sx, out sy, out effW, out effH);
                if (effW < WideW || effH < WideH) cg.Clear(Color.FromArgb(20, 18, 15));
                cg.DrawImage(_wideMapBuffer.HdBitmap,
                    new Rectangle(0, 0, effW * s, effH * s),
                    new Rectangle(sx * s, sy * s, effW * s, effH * s),
                    GraphicsUnit.Pixel);
                if (WidescreenOverlayUi.IsDialogueScreen(fInst, _widescreenMode)) {
                    if (_hudMenu != null) {
                        int fIdx = WidescreenOverlayUi.GetDialogueSpeakerFaceIndex(fInst);
                        if (fIdx >= 0) _hudMenu.GetOrRequestFacePortrait(fIdx);
                        int spId = WidescreenOverlayUi.GetDialogueSpeakerUnitId(fInst);
                        if (spId > 0) _hudMenu.GetOrRequestUnitPortrait(spId);
                        _hudMenu.EnsureSpritesCachedOnGameThread(fInst);
                    }
                    return;
                }
                DownsampleHdBitmap(_classicScreen.HdBitmap, ClassicW, ClassicH, _hdDownSampleClassic);
                if (fInst.f_Q__B == 17) {
                    BuildCutsceneNoBlackBarMask(_hdDownSampleClassic, _dialogUiMask);
                } else {
                    int tH, bH;
                    BuildInGameDialogMask(_hdDownSampleClassic, fInst, _dialogUiMask, out tH, out bH, true);
                }
                BlitMaskedHdUi(_compositeBuffer.HdBitmap, _classicScreen.HdBitmap, _dialogUiMask, hudX, s);
                return;
            }

            // ALL non-map cutscenes & auto-animations (f_Q__B == 17: cave blinks, dialogue beats, sunlight fades)
            // Keep strictly 16:9 across the whole canvas with zero 4:3 pillarbox seams!
            if (fInst != null && fInst.f_Q__B == 17) {
                _isInGamePauseDialog = false;
                _menuUsesSunnySkyBg = false;
                Color edgeCol = Color.Black;
                try { edgeCol = Color.FromArgb(255, _classicScreen.HdBitmap.GetPixel(4 * s, 140 * s)); } catch { }
                cg.Clear(edgeCol);
                bool hasDialogStrip = WidescreenOverlayUi.IsDialogueScreen(fInst, _widescreenMode) || fInst.f_al__B != 0;
                int yStart = hasDialogStrip ? 92 : 0;
                int yH = hasDialogStrip ? 192 : ClassicH;
                cg.DrawImage(_classicScreen.HdBitmap,
                    new Rectangle(hudX * s, yStart * s, ClassicW * s, yH * s),
                    new Rectangle(0, yStart * s, ClassicW * s, yH * s),
                    GraphicsUnit.Pixel);
                if (WidescreenOverlayUi.IsDialogueScreen(fInst, _widescreenMode) && _hudMenu != null) {
                    int fIdx = WidescreenOverlayUi.GetDialogueSpeakerFaceIndex(fInst);
                    if (fIdx >= 0) _hudMenu.GetOrRequestFacePortrait(fIdx);
                    int spId = WidescreenOverlayUi.GetDialogueSpeakerUnitId(fInst);
                    if (spId > 0) _hudMenu.GetOrRequestUnitPortrait(spId);
                    _hudMenu.EnsureSpritesCachedOnGameThread(fInst);
                }
                _lastMapState = 0;
                return;
            }

            // 16:9 Story Chronicle Screen (f_Q__B == 18): clean dark atmospheric canvas owned by WidescreenOverlayUi
            if (WidescreenOverlayUi.IsStoryScreen(fInst, _widescreenMode)) {
                _isInGamePauseDialog = false;
                _menuUsesSunnySkyBg = false;
                if (_wideOverlay != null) _wideOverlay.CacheStoryIllustrationOnGameThread(fInst);
                cg.Clear(Color.FromArgb(20, 13, 7));
                _lastMapState = 0;
                return;
            }

            // 16:9 New Game 10-Slot Picker: clean sunny valley backdrop with zero 240p wipe warning
            if (_wideOverlay != null && _wideOverlay.IsNewGameSlotPickerActive(fInst, _widescreenMode)) {
                _isInGamePauseDialog = false;
                _menuUsesSunnySkyBg = true;
                DrawExtendedPixelArtMenu(_compositeBuffer, fInst, null);
                _lastMapState = 0;
                return;
            }

            bool inGameDialogHd = (fInst != null && !_menuUsesSunnySkyBg && _renderedCamX >= 0 && fInst.f_c__Arr_Arr_B != null &&
                IsInGameOverlayMenuState(fInst));
            if (inGameDialogHd) {
                _isInGamePauseDialog = true;
                int sx, sy, effW, effH;
                GetClampedRenderedSlice(fInst, out sx, out sy, out effW, out effH);
                if (effW < WideW || effH < WideH) cg.Clear(Color.FromArgb(20, 18, 15));
                cg.DrawImage(_wideMapBuffer.HdBitmap,
                    new Rectangle(0, 0, effW * s, effH * s),
                    new Rectangle(sx * s, sy * s, effW * s, effH * s),
                    GraphicsUnit.Pixel);
                cg.CompositingMode = CompositingMode.SourceOver;
                using (var dim = new SolidBrush(Color.FromArgb(82, 16, 12, 8))) {
                    cg.FillRectangle(dim, 0, 0, WideW * s, WideH * s);
                }
                cg.CompositingMode = CompositingMode.SourceCopy;
                DownsampleHdBitmap(_classicScreen.HdBitmap, ClassicW, ClassicH, _hdDownSampleClassic);
                int tH, bH;
                BuildInGameDialogMask(_hdDownSampleClassic, fInst, _dialogUiMask, out tH, out bH, false);
                BlitMaskedHdUi(_compositeBuffer.HdBitmap, _classicScreen.HdBitmap, _dialogUiMask, hudX, s);
                return;
            }

            _isInGamePauseDialog = false;

            if (_menuUsesSunnySkyBg) {
                DrawExtendedPixelArtMenu(_compositeBuffer, fInst, null);
                BlitSunnyMenuCenterHd(_compositeBuffer.HdBitmap, _classicScreen.HdBitmap, hudX, s);
                DrawSunnyMenuSeamBridge(_compositeBuffer, fInst);
            } else {
                Color topC = Color.FromArgb(20, 16, 12);
                Color midC = Color.FromArgb(20, 16, 12);
                try {
                    topC = _classicScreen.HdBitmap.GetPixel(4 * s, 4 * s);
                    midC = _classicScreen.HdBitmap.GetPixel(4 * s, 140 * s);
                } catch { }
                bool darkEdge = (topC.R <= 45 && topC.G <= 45 && topC.B <= 45);
                bool uniformFade = (Math.Abs(topC.R - midC.R) <= 12 && Math.Abs(topC.G - midC.G) <= 12 && Math.Abs(topC.B - midC.B) <= 12);
                if (darkEdge || uniformFade) {
                    cg.Clear(Color.FromArgb(255, midC.R, midC.G, midC.B));
                } else {
                    using (var br = new LinearGradientBrush(new Rectangle(0, 0, WideW * s, WideH * s),
                        Color.FromArgb(20, 16, 12), Color.FromArgb(30, 24, 18), 90f)) {
                        cg.FillRectangle(br, 0, 0, WideW * s, WideH * s);
                    }
                }
                cg.DrawImage(_classicScreen.HdBitmap, hudX * s, 0, ClassicW * s, ClassicH * s);
            }
            _lastMapState = 0;
            return;
        }

        _isInGamePauseDialog = false;
        _menuUsesSunnySkyBg = false;
        int topH, botH;
        ComputeActiveHudBands(fInst, out topH, out botH);
        bool needContourMask = (topH > 58);
        if (needContourMask && (refreshClassicSnapshot || !_hasClassicMapSnapshot)) {
            DownsampleHdBitmap(_classicScreen.HdBitmap, ClassicW, ClassicH, _lastClassicMapSnapshot);
            _hasClassicMapSnapshot = true;
            CaptureHudMapReference(fInst);
        }
        RenderWidescreenMapPass(fInst);

        int sliceX, sliceY, effPixelsW, effPixelsH;
        GetClampedRenderedSlice(fInst, out sliceX, out sliceY, out effPixelsW, out effPixelsH);
        if (_compositeBuffer.DibSurface != null && _wideMapBuffer.DibSurface != null) {
            if (_wideMapBuffer.HdGraphics != null) _wideMapBuffer.HdGraphics.Flush(FlushIntention.Sync);
            _compositeBuffer.DibSurface.StretchFrom(_wideMapBuffer.DibSurface,
                new Rectangle(0, 0, WideW * s, WideH * s),
                new Rectangle(sliceX * s, sliceY * s, effPixelsW * s, effPixelsH * s), false);
            cg.ResetClip();
            cg.CompositingMode = CompositingMode.SourceCopy;
            cg.InterpolationMode = InterpolationMode.NearestNeighbor;
            cg.PixelOffsetMode = PixelOffsetMode.Half;
        } else {
            cg.InterpolationMode = InterpolationMode.NearestNeighbor;
            cg.DrawImage(_wideMapBuffer.HdBitmap,
                new Rectangle(0, 0, WideW * s, WideH * s),
                new Rectangle(sliceX * s, sliceY * s, effPixelsW * s, effPixelsH * s),
                GraphicsUnit.Pixel);
        }

        OverlayGameplayHudHd(cg, fInst, s, refreshClassicSnapshot && needContourMask);
        cg.Flush(FlushIntention.Sync);
    }

    private void RenderWidescreenMapPass(f fInst) {
        if (f.f_a__Arr_Ljavax_microedition_lcdui_Image_.Length < 5) {
            object[] newImgs = new object[5];
            object[] newGrps = new object[5];
            Array.Copy(f.f_a__Arr_Ljavax_microedition_lcdui_Image_, newImgs, f.f_a__Arr_Ljavax_microedition_lcdui_Image_.Length);
            Array.Copy(f.f_a__Arr_Ljavax_microedition_lcdui_Graphics_, newGrps, f.f_a__Arr_Ljavax_microedition_lcdui_Graphics_.Length);
            f.f_a__Arr_Ljavax_microedition_lcdui_Image_ = newImgs;
            f.f_a__Arr_Ljavax_microedition_lcdui_Graphics_ = newGrps;
        }
        if (f.f_a__Arr_Ljavax_microedition_lcdui_Image_[4] != _wideMapBuffer) {
            f.f_a__Arr_Ljavax_microedition_lcdui_Image_[4] = _wideMapBuffer;
            f.f_a__Arr_Ljavax_microedition_lcdui_Graphics_[4] = _wideMapBuffer.GetGraphics();
        }
        if (fInst.f_g__Arr_Arr_B == null || fInst.f_g__Arr_Arr_B.Length < 64) {
            fInst.f_g__Arr_Arr_B = JRuntime.MultiArray2D<sbyte>(64, 64);
            fInst.f_a__Arr_Arr_Z = JRuntime.MultiArray2D<sbyte>(64, 64);
        }

        int mapW = GetWorldTileWidth(fInst);
        int mapH = GetWorldTileHeight(fInst);
        int viewW, viewH;
        GetViewWorldSize(fInst, out viewW, out viewH);
        int cols, rows;
        GetDynamicRenderTiles(fInst, viewW, viewH, out cols, out rows);

        sbyte origI = fInst.f_I__B, origK = fInst.f_K__B;
        sbyte origO = fInst.f_O__B, origP = fInst.f_P__B;
        sbyte origY = fInst.f_y__B, origA = fInst.f_A__B;
        sbyte origN = fInst.f_N__B;
        sbyte origC1 = fInst.f_c__Arr_B[1];
        int origAd = fInst.f_ad__I, origAe = fInst.f_ae__I;
        int origNZ = fInst.f_N__Z, origLZ = fInst.f_L__Z;
        UpdateLiveTribeFlags(fInst, origLZ != 0, origNZ != 0);
        int origSZ = fInst.f_s__Z, origJZ = fInst.f_J__Z;
        int origT = fInst.f_t__I, origU = fInst.f_u__I;
        int origRZ = fInst.f_r__Z, origRI = fInst.f_r__I;
        int origSI = fInst.f_S__I, origTI = fInst.f_T__I;

        int worldCurX = Math.Max(0, Math.Min(mapW - 1, origI + origY));
        int worldCurY = Math.Max(0, Math.Min(mapH - 1, origK + origA));

        // Modern PC RTS camera rule: mouse cursor NEVER fights or jerks the camera!
        // Only auto-center on mission start, live cutscenes (following the cutscene camera!), or explicit Base [1]/Prev [7]/Next [9] jumps.
        bool isCutsceneCam = (fInst.f_v__B != 1);
        bool missionOrMapChanged = (_lastRenderedMissionQ >= 0 && fInst.f_q__B != _lastRenderedMissionQ)
            || (_lastRenderedMapW > 0 && (mapW != _lastRenderedMapW || mapH != _lastRenderedMapH))
            || (_lastRenderedGameTickC > 10 && fInst.f_c__I < _lastRenderedGameTickC && fInst.f_c__I <= 10);
        if (missionOrMapChanged) {
            ArmyVisuals.ResetMissionRuntimeState();
            ModernPathfinding.Reset();
            ResetRaidAlertTracking();
            Array.Clear(_unitControlGroups, 0, _unitControlGroups.Length);
            _rallyPlacementBldSlot = 0;
            _renderedCamX = -1;
            _renderedCamY = -1;
            if (_hudMenu != null) _hudMenu.InvalidateUnitPortraits();
        }
        bool autoSnap = (_lastMapState != 1) || missionOrMapChanged || (JRuntime.CurrentTimeMillis() < _allowAutoSnapUntilMs && (worldCurX != _lastWorldCurX || worldCurY != _lastWorldCurY));
        if (_lastMapState != 1 && !isCutsceneCam) {
            InputEvent dummy;
            while (_incoming.TryDequeue(out dummy)) { }
            _lastMapState = 1;
        }
        if (isCutsceneCam) {
            float cutCenterX = (origI + 5.5f) * 22f - WideW / 2f;
            float cutCenterY = (origK + 9.5f) * 16f - WideH / 2f;
            SetCameraPixels(fInst, cutCenterX, cutCenterY);
        } else if (autoSnap) {
            int snapX = worldCurX;
            int snapY = worldCurY;
            bool cursorInFog = false;
            if (fInst.f_c__I <= 15 && fInst.f_b__Arr_Arr_B != null && snapY >= 0 && snapY < fInst.f_b__Arr_Arr_B.Length) {
                sbyte[] fogRow = fInst.f_b__Arr_Arr_B[snapY] as sbyte[];
                if (fogRow != null && snapX >= 0 && snapX < fogRow.Length && fogRow[snapX] == 0) {
                    cursorInFog = true;
                }
            }
            if ((snapX == 0 && snapY == 0) || cursorInFog) {
                int altX = -1, altY = -1;
                if (fInst.f_e__Arr_B != null && fInst.f_e__Arr_B.Length > 8780) {
                    sbyte[] fe = fInst.f_e__Arr_B;
                    if (fInst.f_a__Arr_Arr_S != null && fInst.f_a__Arr_Arr_S.Length > 0) {
                        short[] s0 = fInst.f_a__Arr_Arr_S[0] as short[];
                        if (s0 != null && s0.Length > 17) {
                            int chief = s0[17];
                            if (chief >= 1 && chief <= 50 && (fe[1919 + chief] & 0xFF) > 0) {
                                altX = fe[0 + chief] & 0xFF;
                                altY = fe[101 + chief] & 0xFF;
                            }
                        }
                    }
                    if (altX < 0 || altX >= mapW || altY < 0 || altY >= mapH) {
                        for (int b = 1; b <= 30; b++) {
                            if (fe[8505 + b] > 0 && (fe[8749 + b] & 0xFF) == 3) {
                                int bx = fe[8383 + b] & 0xFF;
                                int by = fe[8444 + b] & 0xFF;
                                if (bx < mapW && by < mapH) {
                                    altX = bx;
                                    altY = by;
                                    break;
                                }
                            }
                        }
                    }
                }
                if (altX >= 0 && altX < mapW && altY >= 0 && altY < mapH) {
                    snapX = altX;
                    snapY = altY;
                }
            }
            SetCameraPixels(fInst, snapX * 22f - viewW / 2f + 11f, snapY * 16f - viewH / 2f + 8f);
        } else {
            // Re-clamp camera if active playable bounds changed (e.g. map switch or mission start)
            float maxPxX = Math.Max(0, mapW * 22 - viewW);
            float maxPxY = Math.Max(0, mapH * 16 - viewH);
            if (_camPxX < 0f || _camPxX > maxPxX || _camPxY < 0f || _camPxY > maxPxY) {
                SetCameraPixels(fInst, _camPxX, _camPxY);
            }
        }
        _lastRenderedMissionQ = fInst.f_q__B;
        _lastRenderedMapW = mapW;
        _lastRenderedMapH = mapH;
        _lastRenderedGameTickC = fInst.f_c__I;
        _lastWorldCurX = worldCurX;
        _lastWorldCurY = worldCurY;

        int camX = Math.Max(0, Math.Min(Math.Max(0, mapW - cols), _wideCamX));
        int camY = Math.Max(0, Math.Min(Math.Max(0, mapH - rows), _wideCamY));
        _wideCamX = camX;
        _wideCamY = camY;

        sbyte[] d1 = (sbyte[])fInst.f_d__Arr_Arr_B[1];
        sbyte[] e1 = (sbyte[])fInst.f_e__Arr_Arr_B[1];
        if (_savedD1Scratch.Length != d1.Length) _savedD1Scratch = new sbyte[d1.Length];
        if (_savedE1Scratch.Length != e1.Length) _savedE1Scratch = new sbyte[e1.Length];
        sbyte[] savedD1 = _savedD1Scratch;
        sbyte[] savedE1 = _savedE1Scratch;
        Array.Copy(d1, savedD1, d1.Length);
        Array.Copy(e1, savedE1, e1.Length);

        int wideRZ = origRZ;
        int wideRI = origRI;
        int wideWorldBldX = 0;
        int wideWorldBldY = 0;

        try {
            fInst.f_N__B = 4;
            fInst.f_c__Arr_B[1] = 4;
            fInst.f_I__B = (sbyte)camX;
            fInst.f_K__B = (sbyte)camY;
            fInst.f_O__B = (sbyte)cols;
            fInst.f_P__B = (sbyte)rows;
            fInst.f_y__B = (sbyte)Math.Max(0, Math.Min(cols - 1, worldCurX - camX));
            fInst.f_A__B = (sbyte)Math.Max(0, Math.Min(rows - 1, worldCurY - camY));
            fInst.f_ad__I = 0;
            fInst.f_ae__I = 0;
            fInst.f_aj__I = 0;
            fInst.f_ak__I = 0;
            fInst.f_al__I = cols - 1;
            fInst.f_am__I = rows - 1;
            fInst.f_D__Z = 0;
            fInst.f_N__Z = 0;
            fInst.f_L__Z = 0;

            if (_revealMapCheat) {
                fInst.f_s__Z = 1;
                fInst.f_J__Z = 0;
            }

            fInst.m_o____V();
            fInst.m_w____V();
            fInst.m_u____V();
            if (fInst.f_v__B == 1) {
                if (fInst.f_w__B == 3) {
                    f.SuppressClassicHandSprite = true;
                    try {
                        fInst.m_c___II_V(fInst.f_y__B * 22, fInst.f_A__B * 16);
                    } finally {
                        f.SuppressClassicHandSprite = false;
                    }
                } else {
                    // Draw the authentic original J2ME sprite-sheet order confirmation animation
                    // (anim 35 = move/gather yellow arrows, anim 36 = attack red arrows) without
                    // drawing the old tile-snapped J2ME hand cursor over the custom PC hand cursor.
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

            _renderedCamX = camX;
            _renderedCamY = camY;
            _renderedCols = cols;
            _renderedRows = rows;

            wideRZ = fInst.f_r__Z;
            wideRI = fInst.f_r__I;
            wideWorldBldX = camX + fInst.f_t__I;
            wideWorldBldY = camY + fInst.f_u__I;
        } finally {
            Array.Copy(savedD1, d1, d1.Length);
            Array.Copy(savedE1, e1, e1.Length);
            fInst.f_I__B = origI; fInst.f_K__B = origK;
            fInst.f_O__B = origO; fInst.f_P__B = origP;
            fInst.f_y__B = origY; fInst.f_A__B = origA;
            fInst.f_N__B = origN;
            fInst.f_c__Arr_B[1] = origC1;
            fInst.f_ad__I = origAd; fInst.f_ae__I = origAe;
            fInst.f_N__Z = origNZ; fInst.f_L__Z = origLZ;
            fInst.f_s__Z = origSZ; fInst.f_J__Z = origJZ;
            fInst.f_S__I = origSI; fInst.f_T__I = origTI;

            if (fInst.f_w__B == 3 && fInst.f_s__I > 3) {
                fInst.f_t__I = wideWorldBldX - origI;
                fInst.f_u__I = wideWorldBldY - origK;
                fInst.f_r__Z = wideRZ;
            } else if (fInst.f_w__B == 3) {
                fInst.f_t__I = origT;
                fInst.f_u__I = origU;
                fInst.f_r__Z = wideRZ;
                fInst.f_r__I = wideRI;
            } else {
                fInst.f_t__I = origT;
                fInst.f_u__I = origU;
                fInst.f_r__Z = origRZ;
                fInst.f_r__I = origRI;
            }
        }

        if (fInst.f_v__B == 1 && _hudMenu != null) {
            // In widescreen mode, hidden classic modal info prompts (f_w__B == 4 with f_Y__I != 3,
            // e.g. clicking Chief's Hut when Chief is not inside) can trap f_w__B == 4 / f_x__B == 4
            // behind the hidden classic bottom bar. Dismiss them cleanly with a clear PC toast!
            if (fInst.f_K__Z == 0 && fInst.f_w__B == 4 && fInst.f_Y__I != 3) {
                int promptType = fInst.f_Y__I;
                PrehistoricHudMenu.DismissBuildingSelection(fInst);
                if (promptType == 4) {
                    ShowToast("Send your Chief inside the Chief's Hut first!", 2.5);
                }
            }
            // Also dismiss empty classic build/action strips left open after placing a building.
            if (fInst.f_K__Z == 0 && fInst.f_w__B == 2 && fInst.f_a__Arr_Z != null && fInst.f_a__Arr_Z.Length > 6 &&
                fInst.f_a__Arr_Z[2] == 0 && fInst.f_a__Arr_Z[5] == 0 && fInst.f_a__Arr_Z[6] == 0) {
                PrehistoricHudMenu.DismissBuildingSelection(fInst);
            }
            _hudMenu.EnsureSpritesCachedOnGameThread(fInst);
        }
    }

    private void SyncBuildingPlacementState(f fInst) {
        if (fInst == null || fInst.f_w__B != 3) return;
        int sVal = fInst.f_s__I;
        if (sVal == 100) {
            fInst.f_r__Z = 1;
            return;
        }
        if (sVal > 3) {
            int idxBase = fInst.f_a__Arr_S[138];
            int bldW = fInst.f_a__Arr_B[idxBase + 104 + sVal];
            int bldH = fInst.f_a__Arr_B[idxBase + 130 + sVal];
            int tOff = fInst.f_y__B - (bldW / 2);
            int uOff = fInst.f_A__B - (bldH / 2);
            fInst.f_t__I = tOff;
            fInst.f_u__I = uOff;
            fInst.f_r__Z = fInst.m_a___IIIZ_Z(sVal, fInst.f_I__B + tOff, fInst.f_K__B + uOff, 1);
        }
    }

    private Bitmap _minimapHiResBmp;
    private int[] _minimapHiResPixels;
    private long _lastMinimapTerrainBuildMs = 0;
    private int _lastMinimapMapW = 0;
    private int _lastMinimapMapH = 0;
    private bool _lastMinimapReveal = false;
    private int[] _minimapTileR;
    private int[] _minimapTileG;
    private int[] _minimapTileB;
    private bool[] _minimapTileFog;
    private const int MinimapHiW = 264;
    private const int MinimapHiH = 210;

    private static void SampleMinimapTerrainColor(object[] terrRows, object[] objRows, f fInst, bool revealAll, int mapW, int mapH, int tx, int ty, out int r, out int gr, out int b, out bool isFog) {
        tx = Math.Max(0, Math.Min(mapW - 1, tx));
        ty = Math.Max(0, Math.Min(mapH - 1, ty));
        sbyte fog = revealAll ? (sbyte)0 : fInst.m_a___II_B(tx, ty);
        if (fog == 2) {
            r = 16; gr = 14; b = 11; isFog = true;
            return;
        }
        isFog = false;
        sbyte[] tRow = (sbyte[])terrRows[ty];
        sbyte[] oRow = (sbyte[])objRows[ty];
        int tVal = tRow[tx] & 0xFF;
        sbyte oVal = oRow[tx];

        // Organic earthy valley palette with subtle natural variation
        int hash = ((tx * 73856093) ^ (ty * 19349663)) & 15;
        int delta = (hash - 7);
        if (tVal >= 175) {
            // Deep blue river/lake water
            r = 40 + (delta / 3); gr = 104 + (delta / 2); b = 168 + (delta / 2);
        } else if (tVal > 80) {
            // Rocky highland cliffs with directional north-west hillshade
            bool lighter = (ty > 0 && (((sbyte[])terrRows[ty - 1])[tx] & 0xFF) <= 80);
            bool darker = (ty + 1 < mapH && (((sbyte[])terrRows[ty + 1])[tx] & 0xFF) <= 80);
            int shade = lighter ? 18 : (darker ? -16 : 0);
            r = 128 + shade + (delta / 2); gr = 116 + shade + (delta / 2); b = 96 + shade + (delta / 2);
        } else if ((tVal & 1) == 0) {
            // Lush meadow grass
            r = 74 + (delta / 2); gr = 138 + delta; b = 44 + (delta / 3);
        } else {
            // Warm valley dirt/sand paths
            r = 166 + (delta / 2); gr = 130 + (delta / 2); b = 62 + (delta / 3);
        }

        // Dense trees / natural resource groves blend cleanly into terrain
        if (oVal < -60) {
            r = (r * 35 + 28 * 65) / 100;
            gr = (gr * 35 + 86 * 65) / 100;
            b = (b * 35 + 22 * 65) / 100;
        }
        r = Math.Max(0, Math.Min(255, r));
        gr = Math.Max(0, Math.Min(255, gr));
        b = Math.Max(0, Math.Min(255, b));
    }

    // Smooth, high-resolution Tactical Minimap rendered cleanly at native DPI with crisp entity markers
    private void DrawTacticalMinimapOverlay(Graphics g, Rectangle vp, f fInst) {
        if (!_widescreenMode || fInst == null || fInst.f_v__B != 1) return;
        object[] terrRows = fInst.f_b__Arr_Arr_B;
        object[] objRows = fInst.f_c__Arr_Arr_B;
        if (terrRows == null || objRows == null) return;

        int mapW = GetWorldTileWidth(fInst);
        int mapH = GetWorldTileHeight(fInst);
        if (mapW <= 0 || mapH <= 0) return;

        if (_minimapHiResBmp == null) {
            _minimapHiResBmp = new Bitmap(MinimapHiW, MinimapHiH, PixelFormat.Format32bppArgb);
            _minimapHiResPixels = new int[MinimapHiW * MinimapHiH];
        }

        bool revealAll = (_revealMapCheat || fInst.f_s__Z != 0);
        int neededCells = mapW * mapH;
        if (_minimapTileR == null || _minimapTileR.Length < neededCells) {
            _minimapTileR = new int[neededCells];
            _minimapTileG = new int[neededCells];
            _minimapTileB = new int[neededCells];
            _minimapTileFog = new bool[neededCells];
        }
        int[] tileR = _minimapTileR;
        int[] tileG = _minimapTileG;
        int[] tileB = _minimapTileB;
        bool[] tileFog = _minimapTileFog;

        long nowMs = JRuntime.CurrentTimeMillis();
        bool rebuildTerrain = (nowMs - _lastMinimapTerrainBuildMs >= 250) ||
                              _lastMinimapMapW != mapW || _lastMinimapMapH != mapH || _lastMinimapReveal != revealAll;
        if (rebuildTerrain) {
            _lastMinimapTerrainBuildMs = nowMs;
            _lastMinimapMapW = mapW;
            _lastMinimapMapH = mapH;
            _lastMinimapReveal = revealAll;

            for (int ty = 0; ty < mapH && ty < terrRows.Length; ty++) {
                int rowOff = ty * mapW;
                for (int tx = 0; tx < mapW; tx++) {
                    int r, gr, b; bool isF;
                    SampleMinimapTerrainColor(terrRows, objRows, fInst, revealAll, mapW, mapH, tx, ty, out r, out gr, out b, out isF);
                    tileR[rowOff + tx] = r;
                    tileG[rowOff + tx] = gr;
                    tileB[rowOff + tx] = b;
                    tileFog[rowOff + tx] = isF;
                }
            }

            // Bilinearly interpolate terrain & softly feather unexplored black fog into high-res buffer
            float scaleX = (float)mapW / MinimapHiW;
            float scaleY = (float)mapH / MinimapHiH;
            for (int py = 0; py < MinimapHiH; py++) {
                float fy = (py + 0.5f) * scaleY - 0.5f;
                int y0 = (int)Math.Floor(fy);
                float wy = fy - y0;
                int cy0 = Math.Max(0, Math.Min(mapH - 1, y0));
                int cy1 = Math.Max(0, Math.Min(mapH - 1, y0 + 1));
                int r0 = cy0 * mapW, r1 = cy1 * mapW;
                int dstRow = py * MinimapHiW;

                for (int px = 0; px < MinimapHiW; px++) {
                    float fx = (px + 0.5f) * scaleX - 0.5f;
                    int x0 = (int)Math.Floor(fx);
                    float wx = fx - x0;
                    int cx0 = Math.Max(0, Math.Min(mapW - 1, x0));
                    int cx1 = Math.Max(0, Math.Min(mapW - 1, x0 + 1));

                    int i00 = r0 + cx0, i10 = r0 + cx1, i01 = r1 + cx0, i11 = r1 + cx1;
                    float w00 = (1f - wx) * (1f - wy);
                    float w10 = wx * (1f - wy);
                    float w01 = (1f - wx) * wy;
                    float w11 = wx * wy;

                    float r = tileR[i00] * w00 + tileR[i10] * w10 + tileR[i01] * w01 + tileR[i11] * w11;
                    float gr = tileG[i00] * w00 + tileG[i10] * w10 + tileG[i01] * w01 + tileG[i11] * w11;
                    float b = tileB[i00] * w00 + tileB[i10] * w10 + tileB[i01] * w01 + tileB[i11] * w11;

                    int ir = Math.Max(0, Math.Min(255, (int)r));
                    int ig = Math.Max(0, Math.Min(255, (int)gr));
                    int ib = Math.Max(0, Math.Min(255, (int)b));
                    _minimapHiResPixels[dstRow + px] = unchecked((int)0xFF000000) | (ir << 16) | (ig << 8) | ib;
                }
            }

            BitmapData bd = _minimapHiResBmp.LockBits(new Rectangle(0, 0, MinimapHiW, MinimapHiH), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try {
                Marshal.Copy(_minimapHiResPixels, 0, bd.Scan0, MinimapHiW * MinimapHiH);
            } finally {
                _minimapHiResBmp.UnlockBits(bd);
            }
        }

        // Map virtual _minimapRect into native screen viewport coordinates
        Rectangle dstRect = new Rectangle(
            vp.X + (_minimapRect.X * vp.Width) / WideW,
            vp.Y + (_minimapRect.Y * vp.Height) / WideH,
            (_minimapRect.Width * vp.Width) / WideW,
            (_minimapRect.Height * vp.Height) / WideH);

        // Carved prehistoric stone & antique gold frame around minimap
        int pad = Math.Max(4, (int)Math.Round(4 * _dpiScale));
        Rectangle outer = new Rectangle(dstRect.X - pad, dstRect.Y - pad, dstRect.Width + pad * 2, dstRect.Height + pad * 2);
        _minimapScreenRect = outer;

        var prevSmooth = g.SmoothingMode;
        var prevInterp = g.InterpolationMode;
        var prevOffset = g.PixelOffsetMode;

        using (var shBr = new SolidBrush(Color.FromArgb(145, 0, 0, 0))) {
            g.FillRectangle(shBr, outer.X + 3, outer.Y + 3, outer.Width, outer.Height);
        }
        using (var frameBr = new LinearGradientBrush(outer, Color.FromArgb(84, 66, 38), Color.FromArgb(46, 35, 20), 90f))
        using (var hiPen = new Pen(Color.FromArgb(220, 212, 178, 102), Math.Max(1.5f, 1.8f * _dpiScale)))
        using (var innerPen = new Pen(Color.FromArgb(220, 28, 20, 10), 1.2f))
        using (var outPen = new Pen(Color.FromArgb(255, 22, 16, 8), Math.Max(1.8f, 2f * _dpiScale))) {
            g.FillRectangle(frameBr, outer);
            g.DrawRectangle(hiPen, outer.X + 1.5f, outer.Y + 1.5f, outer.Width - 3f, outer.Height - 3f);
            g.DrawRectangle(outPen, outer);
            g.DrawRectangle(innerPen, dstRect.X - 1, dstRect.Y - 1, dstRect.Width + 2, dstRect.Height + 2);
        }

        g.InterpolationMode = InterpolationMode.Bilinear;
        g.PixelOffsetMode = PixelOffsetMode.Default;
        g.DrawImage(_minimapHiResBmp, dstRect);

        // Draw crisp anti-aliased native-resolution markers for buildings, villagers, and enemies
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Region prevClip = g.Clip;
        g.SetClip(dstRect, CombineMode.Intersect);

        float cellW = (float)dstRect.Width / mapW;
        float cellH = (float)dstRect.Height / mapH;

        using (var bldPlayerBr = new SolidBrush(Color.FromArgb(245, 255, 208, 72)))
        using (var bldEnemyBr = new SolidBrush(Color.FromArgb(245, 232, 82, 46)))
        using (var unitPlayerBr = new SolidBrush(Color.FromArgb(255, 86, 255, 118)))
        using (var unitSelPen = new Pen(Color.White, 1.4f))
        using (var unitEnemyBr = new SolidBrush(Color.FromArgb(255, 255, 58, 52)))
        using (var rimPen = new Pen(Color.FromArgb(220, 22, 16, 8), 1.1f)) {
            // Pass 1: Buildings (warm gold blocks for player, crimson-orange for enemy)
            for (int ty = 0; ty < mapH && ty < objRows.Length; ty++) {
                sbyte[] oRow = (sbyte[])objRows[ty];
                int rowOff = ty * mapW;
                for (int tx = 0; tx < mapW && tx < oRow.Length; tx++) {
                    if (tileFog[rowOff + tx]) continue;
                    sbyte oVal = oRow[tx];
                    if (oVal <= -1 && oVal >= -60) {
                        float x = dstRect.X + tx * cellW;
                        float y = dstRect.Y + ty * cellH;
                        float bw = Math.Max(3.2f, cellW + 0.8f);
                        float bh = Math.Max(3.2f, cellH + 0.8f);
                        g.FillRectangle(oVal >= -30 ? bldPlayerBr : bldEnemyBr, x, y, bw, bh);
                    }
                }
            }
            // Pass 2: Living Units (crisp circular pips with dark outline so they stand out cleanly)
            float pipD = Math.Max(4.2f, Math.Min(6.5f, Math.Max(cellW, cellH) * 1.15f));
            for (int ty = 0; ty < mapH && ty < objRows.Length; ty++) {
                sbyte[] oRow = (sbyte[])objRows[ty];
                int rowOff = ty * mapW;
                for (int tx = 0; tx < mapW && tx < oRow.Length; tx++) {
                    if (tileFog[rowOff + tx]) continue;
                    sbyte oVal = oRow[tx];
                    if (oVal >= 1 && oVal <= 100) {
                        float cxU = dstRect.X + (tx + 0.5f) * cellW - pipD * 0.5f;
                        float cyU = dstRect.Y + (ty + 0.5f) * cellH - pipD * 0.5f;
                        Brush b = (oVal <= 50) ? unitPlayerBr : unitEnemyBr;
                        g.FillEllipse(b, cxU, cyU, pipD, pipD);
                        g.DrawEllipse(rimPen, cxU, cyU, pipD, pipD);
                        if (oVal == fInst.f_k__B) {
                            g.DrawEllipse(unitSelPen, cxU - 1.5f, cyU - 1.5f, pipD + 3f, pipD + 3f);
                        }
                    }
                }
            }
            // Pass 3: Pulsing Red Raid / Attack Alert Ripples on Minimap
            lock (_raidPingLock) {
                for (int ri = 0; ri < _raidPings.Count; ri++) {
                    RaidPing rp = _raidPings[ri];
                    if (nowMs >= rp.ExpiryMs) continue;
                    float rcx = dstRect.X + (rp.TileX + 0.5f) * cellW;
                    float rcy = dstRect.Y + (rp.TileY + 0.5f) * cellH;
                    long el = Math.Max(0L, nowMs - rp.StartMs);
                    for (int ring = 0; ring < 2; ring++) {
                        float ph = ((el % 900L) / 900f + ring * 0.5f) % 1.0f;
                        float rad = (3.5f + 13.5f * ph) * _dpiScale;
                        int alpha = (int)Math.Round(240f * (1f - ph));
                        if (alpha > 12) {
                            using (var pingPen = new Pen(Color.FromArgb(alpha, 255, 52, 42), Math.Max(1.6f, 2.0f * _dpiScale))) {
                                g.DrawEllipse(pingPen, rcx - rad, rcy - rad, rad * 2f, rad * 2f);
                            }
                        }
                    }
                    float dotR = Math.Max(2.2f, 2.6f * _dpiScale);
                    using (var dotBr = new SolidBrush(Color.FromArgb(245, 255, 224, 96))) {
                        g.FillEllipse(dotBr, rcx - dotR, rcy - dotR, dotR * 2f, dotR * 2f);
                    }
                }
            }
        }

        // Crisp native-resolution camera viewport box with subtle drop shadow (zoom-aware!)
        int viewW, viewH;
        GetViewWorldSize(fInst, out viewW, out viewH);
        int cx = dstRect.X + (int)Math.Round((_camPxX / 22.0) * dstRect.Width / mapW);
        int cy = dstRect.Y + (int)Math.Round((_camPxY / 16.0) * dstRect.Height / mapH);
        int cw = Math.Max(10, (int)Math.Round((Math.Min(viewW / 22.0, mapW) * dstRect.Width) / mapW));
        int ch = Math.Max(10, (int)Math.Round((Math.Min(viewH / 16.0, mapH) * dstRect.Height) / mapH));
        int drawW = Math.Max(6, Math.Min(dstRect.Right - cx - 1, cw));
        int drawH = Math.Max(6, Math.Min(dstRect.Bottom - cy - 1, ch));
        g.SmoothingMode = SmoothingMode.None;
        using (var shPen = new Pen(Color.FromArgb(165, 0, 0, 0), 2.5f))
        using (var camPen = new Pen(Color.FromArgb(245, 255, 250, 224), 1.6f)) {
            g.DrawRectangle(shPen, cx + 1, cy + 1, drawW, drawH);
            g.DrawRectangle(camPen, cx, cy, drawW, drawH);
        }

        g.Clip = prevClip;
        g.SmoothingMode = prevSmooth;
        g.InterpolationMode = prevInterp;
        g.PixelOffsetMode = prevOffset;
    }

    private void DrawMenuBackdrop(int[] dst, f fInst) {
        for (int y = 0; y < WideH; y++) {
            int r = 34 + (y * 18) / WideH;
            int g = 29 + (y * 14) / WideH;
            int b = 22 + (y * 10) / WideH;
            int col = unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
            int row = y * WideW;
            for (int x = 0; x < WideW; x++) {
                int grain = ((x * 7 + y * 3) & 15) == 0 ? 6 : 0;
                dst[row + x] = col + (grain << 16) + (grain << 8) + grain;
            }
        }
    }

    private static void DrawStoneBorder(int[] dst, int x, int y, int w, int h) {
        int gold = unchecked((int)0xFFB89658);
        int dark = unchecked((int)0xFF282015);
        for (int py = y; py < y + h && py < WideH; py++) {
            if (x - 1 >= 0) dst[py * WideW + (x - 1)] = gold;
            if (x - 2 >= 0) dst[py * WideW + (x - 2)] = dark;
            if (x + w < WideW) dst[py * WideW + (x + w)] = gold;
            if (x + w + 1 < WideW) dst[py * WideW + (x + w + 1)] = dark;
        }
    }

    private static void DrawHudCapBorders(int[] dst, int x, int y, int w, int h) {
        int gold = unchecked((int)0xFF8C734B);
        int dark = unchecked((int)0xFF241C12);
        for (int py = Math.Max(0, y); py < Math.Min(WideH, y + h); py++) {
            if (x - 1 >= 0) dst[py * WideW + (x - 1)] = gold;
            if (x - 2 >= 0) dst[py * WideW + (x - 2)] = dark;
            if (x + w < WideW) dst[py * WideW + (x + w)] = gold;
            if (x + w + 1 < WideW) dst[py * WideW + (x + w + 1)] = dark;
        }
    }

    // Full-bleed true 16:9 viewport using 100% of ClientSize — ZERO black bars on 16:9 monitors!
    private Rectangle GetViewportRect(int logicalW, int logicalH) {
        int availW = Math.Max(1, ClientSize.Width);
        int availH = Math.Max(1, ClientSize.Height);
        float winRatio = (float)availW / availH;
        float logRatio = (float)logicalW / logicalH;
        if (_widescreenMode && Math.Abs(winRatio - logRatio) <= 0.055f) {
            return new Rectangle(0, 0, availW, availH);
        }
        float scale = Math.Min((float)availW / logicalW, (float)availH / logicalH);
        int drawW = (int)Math.Round(logicalW * scale);
        int drawH = (int)Math.Round(logicalH * scale);
        int drawX = (availW - drawW) / 2;
        int drawY = (availH - drawH) / 2;
        return new Rectangle(drawX, drawY, drawW, drawH);
    }

    private bool ClientToVirtual(Point pt, out int vx, out int vy) {
        int fw = _frontW;
        int fh = _frontH;
        Rectangle vp = GetViewportRect(fw, fh);
        if (vp.Width <= 0 || vp.Height <= 0) { vx = 0; vy = 0; return false; }
        vx = (pt.X - vp.X) * fw / vp.Width;
        vy = (pt.Y - vp.Y) * fh / vp.Height;
        return pt.X >= vp.X && pt.X < vp.Right && pt.Y >= vp.Y && pt.Y < vp.Bottom;
    }

    protected override void OnPaint(PaintEventArgs e) {
        Graphics g = e.Graphics;
        Rectangle approxVp = GetViewportRect(_frontW, _frontH);
        if (approxVp.X > 0 || approxVp.Y > 0 || approxVp.Right < ClientSize.Width || approxVp.Bottom < ClientSize.Height) {
            g.Clear(Color.FromArgb(16, 13, 10));
        }

        f fInst = _midlet != null ? _midlet.f_a__Lf_ : null;
        bool inGameplay = (fInst != null && fInst.f_v__B == 1 && _lastMapState == 1);

        int logW, logH;
        Rectangle vp;
        var prevComp = g.CompositingMode;
        g.CompositingMode = CompositingMode.SourceCopy;
        g.CompositingQuality = CompositingQuality.HighSpeed;

        if (HdAssetPack.HasHdAssets) {
            int seq, pw = 0, ph = 0;
            bool needUpload = false;
            lock (_frameLock) {
                logW = _frontW;
                logH = _frontH;
                seq = Thread.VolatileRead(ref _frameSeq);
                _paintedSeq = seq;
                pw = _frontPixelW;
                ph = _frontPixelH;
                // Zero-copy fast path: _fastBlit already holds exact DIB from PublishFrontBuffer when CopyFrom ran!
                if (_fastBlit.Width == pw && _fastBlit.Height == ph && pw > 0 && ph > 0 && _hdUploadedW == pw) {
                    _hdUploadedSeq = seq;
                    vp = GetViewportRect(logW, logH);
                    _fastBlit.BlitTo(g, vp, new Rectangle(0, 0, pw, ph), _scaleMode == ScaleSmooth);
                } else {
                    int needed = pw * ph;
                    if (needed > 0 && _frontPixels.Length >= needed && (seq != _hdUploadedSeq || pw != _hdUploadedW)) {
                        if (_hdPaintCopy.Length < needed) _hdPaintCopy = new int[needed];
                        Array.Copy(_frontPixels, 0, _hdPaintCopy, 0, needed);
                        needUpload = true;
                    }
                    vp = GetViewportRect(logW, logH);
                    if (needUpload && pw > 0 && ph > 0) {
                        _hdUploadedSeq = seq;
                        _hdUploadedW = pw;
                        _fastBlit.UploadPixels(_hdPaintCopy, pw, ph);
                    }
                    if (pw > 0 && ph > 0) {
                        _fastBlit.BlitTo(g, vp, new Rectangle(0, 0, pw, ph), _scaleMode == ScaleSmooth);
                    }
                }
            }
        } else {
            int seq;
            lock (_frameLock) {
                logW = _frontW;
                logH = _frontH;
                seq = Thread.VolatileRead(ref _frameSeq);
                _paintedSeq = seq;
                if (seq != _uploadedSeq || logW != _uploadedW) {
                    if (_paintRawCopy.Length < logW * logH) _paintRawCopy = new int[logW * logH];
                    Array.Copy(_frontPixels, 0, _paintRawCopy, 0, logW * logH);
                }
            }

            if (seq != _uploadedSeq || logW != _uploadedW) {
                _uploadedSeq = seq;
                _uploadedW = logW;
                _fastBlit.UploadPixels(_paintRawCopy, logW, logH);
            }

            vp = GetViewportRect(logW, logH);
            // Blazing 60 FPS Win32 StretchBlt (COLORONCOLOR = ~3ms Crisp, HALFTONE = ~10ms Smooth — 8x faster than GDI+ Bilinear!)
            _fastBlit.BlitTo(g, vp, new Rectangle(0, 0, logW, logH), _scaleMode == ScaleSmooth);
        }

        g.CompositingMode = prevComp;
        g.InterpolationMode = InterpolationMode.Bilinear;
        g.PixelOffsetMode = PixelOffsetMode.Default;

        if (inGameplay) {
            if (_wideOverlay != null) _wideOverlay.CloseManualSlotPicker();
            if (_hudMenu != null) _hudMenu.SyncWithEngine(fInst, _widescreenMode);
            DrawQueuedWaypointsOverlay(g, vp, fInst);
            DrawRallyFlagOverlay(g, vp, fInst);
            DrawFocusUnitBeacon(g, vp, fInst);
            DrawTacticalMinimapOverlay(g, vp, fInst);
            DrawEdgeScrollIndicators(g, vp, fInst);
            if (_isBoxSelecting) {
                DrawDragSelectMarquee(g);
            }
            if (_widescreenMode && _hudMenu != null) {
                _hudMenu.SetZoomState(_camZoom, GetMinZoomForMap(fInst), ZoomMax);
                _hudMenu.SetMinimapRect(_minimapScreenRect);
                _hudMenu.Draw(g, ClientSize, fInst, _dpiScale);
            }
        } else {
            _minimapScreenRect = Rectangle.Empty;
            if (_hudMenu != null) _hudMenu.SetMinimapRect(Rectangle.Empty);
            if (_hudMenu != null) _hudMenu.SyncWithEngine(fInst, false);
            WidescreenOverlayKind wideKind = _wideOverlay != null ? _wideOverlay.ResolveOverlayKind(fInst, _widescreenMode) : WidescreenOverlayKind.None;
            if (_widescreenMode && _menuUsesSunnySkyBg && !_isInGamePauseDialog && wideKind == WidescreenOverlayKind.None) {
                DrawTitleAmbientChrome(g, vp);
            }
            if (_wideOverlay != null) {
                _wideOverlay.Draw(g, ClientSize, fInst, _hudMenu, _widescreenMode, _dpiScale);
            }
            if (_hudMenu != null && _hudMenu.Mode == HudMenuMode.SaveSlots) {
                _hudMenu.Draw(g, ClientSize, fInst, _dpiScale);
            }
        }

        DrawFloatingPrehistoricToolbar(g, inGameplay);
        DrawFloatingStatusRibbon(g, fInst, inGameplay);
        if (inGameplay) {
            DrawSelectedCountBelowCursor(g, fInst);
        }

        if (_showHelpOverlay) {
            DrawHelpOverlay(g, vp);
        } else if (_activeTooltipKey != null && !_activeTooltip.IsEmpty) {
            long elapsed = JRuntime.CurrentTimeMillis() - _hoverStartMs;
            if (elapsed >= TooltipDelayMs) {
                float alpha = Math.Min(1.0f, (float)(elapsed - TooltipDelayMs) / TooltipFadeMs);
                Rectangle clamp = new Rectangle(0, 0, ClientSize.Width, ClientSize.Height);
                _tooltips.DrawPrehistoricTooltip(g, _activeTooltip, _lastMouseClient, clamp, alpha, _dpiScale);
            }
        }
    }

    private void DrawDragSelectMarquee(Graphics g) {
        int x0 = Math.Min(_dragStartClient.X, _lastMouseClient.X);
        int y0 = Math.Min(_dragStartClient.Y, _lastMouseClient.Y);
        int w = Math.Abs(_lastMouseClient.X - _dragStartClient.X);
        int h = Math.Abs(_lastMouseClient.Y - _dragStartClient.Y);
        if (w < 4 || h < 4) return;
        Rectangle r = new Rectangle(x0, y0, w, h);
        int bw = Math.Max(2, (int)Math.Round(2 * _dpiScale));
        f fInst = _midlet != null ? _midlet.f_a__Lf_ : null;
        bool isWeaponAssignBox = fInst != null && fInst.f_v__B == 1 && fInst.f_w__B == 3 && fInst.f_s__I < 0;
        Color fillColor = isWeaponAssignBox ? Color.FromArgb(52, 255, 198, 56) : Color.FromArgb(46, 56, 255, 96);
        Color outerColor = isWeaponAssignBox ? Color.FromArgb(200, 62, 34, 8) : Color.FromArgb(190, 14, 48, 20);
        Color innerColor = isWeaponAssignBox ? Color.FromArgb(245, 255, 214, 72) : Color.FromArgb(245, 92, 255, 118);
        using (var fill = new SolidBrush(fillColor))
        using (var outerPen = new Pen(outerColor, bw + 2))
        using (var innerPen = new Pen(innerColor, bw)) {
            g.FillRectangle(fill, r);
            g.DrawRectangle(outerPen, r);
            g.DrawRectangle(innerPen, r);
        }
    }

    private void WorldTileToScreen(f fInst, Rectangle vp, float tileX, float tileY, out float sx, out float sy) {
        float worldX = tileX * 22f + 11f;
        float worldY = tileY * 16f + 8f;
        if (_widescreenMode) {
            int viewW, viewH;
            GetViewWorldSize(fInst, out viewW, out viewH);
            sx = vp.X + ((worldX - _camPxX) / Math.Max(1f, (float)viewW)) * vp.Width;
            sy = vp.Y + ((worldY - _camPxY) / Math.Max(1f, (float)viewH)) * vp.Height;
        } else {
            sx = vp.X + ((worldX - fInst.f_I__B * 22f) / ClassicW) * vp.Width;
            sy = vp.Y + ((worldY - fInst.f_K__B * 16f) / ClassicH) * vp.Height;
        }
    }

    private void CenterCameraOnTile(f fInst, int tx, int ty) {
        if (fInst == null || fInst.f_v__B != 1) return;
        if (_widescreenMode) {
            int viewW, viewH;
            GetViewWorldSize(fInst, out viewW, out viewH);
            float targetPxX = tx * 22f + 11f - viewW * 0.5f;
            float targetPxY = ty * 16f + 8f - viewH * 0.5f;
            _camVelX = 0f;
            _camVelY = 0f;
            SetCameraPixels(fInst, targetPxX, targetPxY);
            TriggerCameraPresentation(fInst);
        }
    }

    private void CycleIdleVillager(f fi) {
        if (fi == null || fi.f_v__B != 1 || IsNonRtsMission(fi)) return;
        List<int> idles = PrehistoricHudMenu.GetIdleVillagerIds(fi);
        if (idles == null || idles.Count == 0) {
            ShowToast("All villagers are busy — no idle villagers!", 2.2);
            return;
        }
        int chosenIdx = 0;
        for (int i = 0; i < idles.Count; i++) {
            if (idles[i] > _idleCycleLastUnitId) {
                chosenIdx = i;
                break;
            }
        }
        int nextU = idles[chosenIdx];
        _idleCycleLastUnitId = nextU;
        if (fi.f_w__B == 2 || fi.f_w__B == 4) {
            PrehistoricHudMenu.DismissBuildingSelection(fi);
        }
        fi.m_d___B_V((sbyte)nextU);
        CenterCameraOnUnit(fi, nextU);
        ShowToast(string.Format("Idle Villager ({0}/{1}): {2}", chosenIdx + 1, idles.Count, _tooltips.GetUnitName(fi, nextU)), 2.4);
        _viewDirty = true;
        _uiChromeDirty = true;
    }

    private void ResetRaidAlertTracking() {
        _raidHpInitialized = false;
        Array.Clear(_prevPlayerUnitHp, 0, _prevPlayerUnitHp.Length);
        Array.Clear(_prevPlayerBldHp, 0, _prevPlayerBldHp.Length);
        lock (_raidPingLock) {
            _raidPings.Clear();
        }
        _lastRaidAlertTileX = -1;
        _lastRaidAlertTileY = -1;
        _lastRaidAlertUntilMs = 0;
    }

    private void AddRaidPing(int tx, int ty, long nowMs, bool isBuilding) {
        _lastRaidAlertTileX = tx;
        _lastRaidAlertTileY = ty;
        _lastRaidAlertUntilMs = nowMs + 12000L;
        lock (_raidPingLock) {
            bool merged = false;
            for (int i = 0; i < _raidPings.Count; i++) {
                RaidPing existing = _raidPings[i];
                if (Math.Abs(existing.TileX - tx) <= 5 && Math.Abs(existing.TileY - ty) <= 5) {
                    existing.TileX = tx;
                    existing.TileY = ty;
                    existing.ExpiryMs = nowMs + 7000L;
                    _raidPings[i] = existing;
                    merged = true;
                    break;
                }
            }
            if (!merged) {
                if (_raidPings.Count >= 6) _raidPings.RemoveAt(0);
                _raidPings.Add(new RaidPing {
                    TileX = tx,
                    TileY = ty,
                    StartMs = nowMs,
                    ExpiryMs = nowMs + 7000L
                });
            }
        }
        if (nowMs - _lastRaidToastMs >= 4000L) {
            _lastRaidToastMs = nowMs;
            ShowToast(isBuilding
                ? "RAID ALERT! Building under attack — Press [Space] to jump!"
                : "RAID ALERT! Villager under attack — Press [Space] to jump!", 3.5);
        }
        _uiChromeDirty = true;
    }

    private bool IsTileOffScreen(f fInst, int tx, int ty) {
        if (!_widescreenMode || fInst == null) return false;
        int viewW, viewH;
        GetViewWorldSize(fInst, out viewW, out viewH);
        int wx = tx * 22 + 11;
        int wy = ty * 16 + 8;
        int cx = _camPxIntX;
        int cy = _camPxIntY;
        return wx < cx - 22 || wx > cx + viewW + 22 || wy < cy - 16 || wy > cy + viewH + 16;
    }

    private static bool HasHostileEnemyAttacking(f fInst, int targetX, int targetY, int playerUnitSlot, int playerBldSlot) {
        if (fInst == null || fInst.f_e__Arr_B == null || fInst.f_e__Arr_B.Length <= 7979 + 100) return false;
        sbyte[] fe = fInst.f_e__Arr_B;

        if (playerUnitSlot >= 1 && playerUnitSlot <= 50) {
            int t1 = fe[4444 + playerUnitSlot];
            int t2 = fe[4747 + playerUnitSlot];
            if (t1 >= 51 && t1 <= 100 && (fe[1919 + t1] & 0xFF) > 0 && (fe[7979 + t1] & 2) == 0) return true;
            if (t2 >= 51 && t2 <= 100 && (fe[1919 + t2] & 0xFF) > 0 && (fe[7979 + t2] & 2) == 0) return true;
            if (t2 <= -31 && t2 >= -60 && fe.Length > 8505 + (-t2) && fe[8505 + (-t2)] > 0) return true;
        }

        for (int e = 51; e <= 100; e++) {
            if ((fe[1919 + e] & 0xFF) <= 0) continue;
            if ((fe[7979 + e] & 2) != 0) continue; // Friendly / neutral NPC
            if (playerUnitSlot > 0 && ((fe[4444 + e] & 0xFF) == playerUnitSlot || (fe[4747 + e] & 0xFF) == playerUnitSlot)) {
                return true;
            }
            if (playerBldSlot > 0 && (fe[4444 + e] == (sbyte)(-playerBldSlot) || fe[4747 + e] == (sbyte)(-playerBldSlot))) {
                return true;
            }
            int ex = fe[0 + e] & 0xFF;
            int ey = fe[101 + e] & 0xFF;
            if (ex == 0 && ey == 0) continue;
            if (Math.Max(Math.Abs(ex - targetX), Math.Abs(ey - targetY)) <= 7) {
                return true;
            }
        }
        return false;
    }

    private void UpdateRaidAlertTracking(f fInst) {
        if (fInst == null || fInst.f_v__B != 1 || fInst.f_e__Arr_B == null) return;
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 8749 + 30) return;
        long nowMs = JRuntime.CurrentTimeMillis();

        if (!_raidHpInitialized) {
            for (int u = 1; u <= 50; u++) _prevPlayerUnitHp[u] = fe[1919 + u] & 0xFF;
            for (int b = 1; b <= 30; b++) _prevPlayerBldHp[b] = fe[8505 + b] & 0xFF;
            _raidHpInitialized = true;
            return;
        }

        int mapW = GetWorldTileWidth(fInst);
        int mapH = GetWorldTileHeight(fInst);
        for (int u = 1; u <= 50; u++) {
            int hp = fe[1919 + u] & 0xFF;
            int prev = _prevPlayerUnitHp[u];
            _prevPlayerUnitHp[u] = hp;
            if (prev > 0 && hp < prev) {
                int ux = fe[0 + u] & 0xFF;
                int uy = fe[101 + u] & 0xFF;
                if (ux < mapW && uy < mapH && IsTileOffScreen(fInst, ux, uy) &&
                    HasHostileEnemyAttacking(fInst, ux, uy, u, 0)) {
                    AddRaidPing(ux, uy, nowMs, false);
                }
            }
        }
        for (int b = 1; b <= 30; b++) {
            int hp = fe[8505 + b] & 0xFF;
            int prev = _prevPlayerBldHp[b];
            _prevPlayerBldHp[b] = hp;
            if (prev > 0 && hp < prev && fInst.f_c__Arr_Arr_B != null) {
                int bx = -1, by = -1;
                object[] rows = fInst.f_c__Arr_Arr_B;
                for (int y = 0; y < mapH && y < rows.Length && bx < 0; y++) {
                    sbyte[] row = rows[y] as sbyte[];
                    if (row == null) continue;
                    for (int x = 0; x < mapW && x < row.Length; x++) {
                        if (row[x] == -b) { bx = x; by = y; break; }
                    }
                }
                if (bx >= 0 && IsTileOffScreen(fInst, bx, by) &&
                    HasHostileEnemyAttacking(fInst, bx, by, 0, b)) {
                    AddRaidPing(bx, by, nowMs, true);
                }
            }
        }
    }

    private static void DrawRedRallyPennant(Graphics g, float fx, float fy, float sc) {
        // Red ground fill + red ground ring + dark crimson pole + bright red pennant with scarlet outline
        float poleH = 26f * sc;
        float flagW = 16f * sc;
        float flagH = 11f * sc;
        using (var ringFill = new SolidBrush(Color.FromArgb(52, 232, 46, 40)))
        using (var ringPen = new Pen(Color.FromArgb(242, 240, 54, 44), Math.Max(1.6f, 2.0f * sc)))
        using (var polePen = new Pen(Color.FromArgb(255, 96, 22, 18), Math.Max(2.2f, 2.8f * sc)))
        using (var flagBr = new SolidBrush(Color.FromArgb(248, 224, 34, 30)))
        using (var flagTrim = new Pen(Color.FromArgb(255, 255, 116, 106), Math.Max(1.4f, 1.6f * sc))) {
            g.FillEllipse(ringFill, fx - 9f * sc, fy - 5f * sc, 18f * sc, 10f * sc);
            g.DrawEllipse(ringPen, fx - 9f * sc, fy - 5f * sc, 18f * sc, 10f * sc);
            g.DrawLine(polePen, fx, fy, fx, fy - poleH);
            PointF[] pennant = {
                new PointF(fx, fy - poleH),
                new PointF(fx + flagW, fy - poleH + flagH * 0.48f),
                new PointF(fx, fy - poleH + flagH)
            };
            g.FillPolygon(flagBr, pennant);
            g.DrawPolygon(flagTrim, pennant);
        }
    }

    private void DrawRallyFlagOverlay(Graphics g, Rectangle vp, f fInst) {
        if (fInst == null || fInst.f_v__B != 1 || IsNonRtsMission(fInst) || fInst.f_e__Arr_B == null) return;

        bool drawBldRally = false;
        int bldSlot = _rallyPlacementBldSlot > 0 ? _rallyPlacementBldSlot : (fInst.f_w__B == 2 ? fInst.f_q__I : 0);
        int rtx = 0, rty = 0;
        if (bldSlot >= 1 && bldSlot <= 30 && 8749 + bldSlot < fInst.f_e__Arr_B.Length) {
            int bt = fInst.f_e__Arr_B[8749 + bldSlot] & 0xFF;
            if ((bt == 1 || bt == 5 || bt == 9) && ArmyVisuals.TryGetTrainingRallyPoint(bldSlot, out rtx, out rty)) {
                drawBldRally = true;
            }
        }

        bool formUpActive = _hasLiveTribeFlags ? _liveFormUpFlag : (fInst.f_L__Z != 0);
        bool ctaActive = _hasLiveTribeFlags ? _liveCallToArmsFlag : (fInst.f_N__Z != 0);
        int formX = (_hasLiveTribeFlags && _liveFormUpX >= 0)
            ? _liveFormUpX
            : ((fInst.f_q__Arr_B != null && fInst.f_q__Arr_B.Length >= 2) ? (fInst.f_q__Arr_B[0] & 0xFF) : -1);
        int formY = (_hasLiveTribeFlags && _liveFormUpY >= 0)
            ? _liveFormUpY
            : ((fInst.f_q__Arr_B != null && fInst.f_q__Arr_B.Length >= 2) ? (fInst.f_q__Arr_B[1] & 0xFF) : -1);
        bool drawFormUpRally = (formUpActive && !ctaActive && formX >= 0 && formY >= 0);
        if (!drawBldRally && !drawFormUpRally) return;

        float zoomMul = _widescreenMode ? Math.Max(0.82f, Math.Min(1.30f, _camZoom)) : 1.0f;
        float sc = _dpiScale * zoomMul;

        var prevSmooth = g.SmoothingMode;
        var prevClip = g.Clip;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.SetClip(vp, CombineMode.Intersect);
        try {
            if (drawBldRally) {
                float fx, fy;
                WorldTileToScreen(fInst, vp, rtx, rty, out fx, out fy);

                // Locate building tile center for dashed red rally line
                float bx = fx, by = fy;
                bool hasBld = false;
                if (fInst.f_c__Arr_Arr_B != null) {
                    int mapW = GetWorldTileWidth(fInst);
                    int mapH = GetWorldTileHeight(fInst);
                    int sumX = 0, sumY = 0, cnt = 0;
                    for (int y = 0; y < mapH && y < fInst.f_c__Arr_Arr_B.Length; y++) {
                        sbyte[] row = fInst.f_c__Arr_Arr_B[y] as sbyte[];
                        if (row == null) continue;
                        for (int x = 0; x < mapW && x < row.Length; x++) {
                            if (row[x] == -bldSlot) { sumX += x; sumY += y; cnt++; }
                        }
                    }
                    if (cnt > 0) {
                        WorldTileToScreen(fInst, vp, (float)sumX / cnt, (float)sumY / cnt, out bx, out by);
                        hasBld = true;
                    }
                }

                if (hasBld) {
                    using (var linePen = new Pen(Color.FromArgb(220, 232, 46, 40), Math.Max(1.8f, 2.2f * sc))) {
                        linePen.DashStyle = DashStyle.Dash;
                        g.DrawLine(linePen, bx, by, fx, fy);
                    }
                }
                DrawRedRallyPennant(g, fx, fy, sc);
            }

            if (drawFormUpRally) {
                float rfx, rfy;
                WorldTileToScreen(fInst, vp, formX, formY, out rfx, out rfy);
                DrawRedRallyPennant(g, rfx, rfy, sc);
            }
        } finally {
            g.Clip = prevClip;
            g.SmoothingMode = prevSmooth;
        }
    }

    private void DrawQueuedWaypointsOverlay(Graphics g, Rectangle vp, f fInst) {
        if (fInst == null || fInst.f_v__B != 1 || IsNonRtsMission(fInst) || fInst.f_e__Arr_B == null) return;
        List<int> sel = ArmyVisuals.GetSelectedVillagerIds(fInst);
        if (sel == null || sel.Count == 0) return;

        float zoomMul = _widescreenMode ? Math.Max(0.82f, Math.Min(1.30f, _camZoom)) : 1.0f;
        float sc = _dpiScale * zoomMul;
        var prevSmooth = g.SmoothingMode;
        var prevClip = g.Clip;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.SetClip(vp, CombineMode.Intersect);
        try {
            var drawnTiles = new HashSet<int>();
            using (var ringPen = new Pen(Color.FromArgb(200, 255, 224, 96), Math.Max(1.4f, 1.6f * sc)))
            using (var nodeBr = new SolidBrush(Color.FromArgb(235, 255, 224, 96)))
            using (var nodePen = new Pen(Color.FromArgb(235, 24, 34, 42), Math.Max(1.4f, 1.6f * sc))) {
                for (int si = 0; si < sel.Count; si++) {
                    int u = sel[si];
                    if (!ArmyVisuals.TryGetQueuedWaypoints(u, _queuedWpScratch) || _queuedWpScratch.Count == 0) continue;
                    for (int wi = 0; wi < _queuedWpScratch.Count; wi++) {
                        int tx = _queuedWpScratch[wi].X;
                        int ty = _queuedWpScratch[wi].Y;
                        int tileKey = (ty << 10) | (tx & 0x3FF);
                        if (!drawnTiles.Add(tileKey)) continue;
                        float wx, wy;
                        WorldTileToScreen(fInst, vp, tx, ty, out wx, out wy);
                        g.DrawEllipse(ringPen, wx - 7.5f * sc, wy - 4.5f * sc, 15f * sc, 9f * sc);
                        float dr = 4.8f * sc;
                        PointF[] dm = {
                            new PointF(wx, wy - dr),
                            new PointF(wx + dr, wy),
                            new PointF(wx, wy + dr),
                            new PointF(wx - dr, wy)
                        };
                        g.FillPolygon(nodeBr, dm);
                        g.DrawPolygon(nodePen, dm);
                    }
                }
            }
        } finally {
            g.Clip = prevClip;
            g.SmoothingMode = prevSmooth;
        }
    }

    private void DrawFocusUnitBeacon(Graphics g, Rectangle vp, f fInst) {
        int u = _focusBeaconUnitId;
        if (u <= 0 || fInst == null || fInst.f_v__B != 1 || fInst.f_e__Arr_B == null) return;
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe.Length <= 6767 + u || (fe[1919 + u] & 0xFF) <= 0) {
            _focusBeaconUnitId = 0;
            return;
        }
        long now = JRuntime.CurrentTimeMillis();
        if (now >= _focusBeaconUntilMs) {
            _focusBeaconUnitId = 0;
            return;
        }

        int mapW = GetWorldTileWidth(fInst);
        int mapH = GetWorldTileHeight(fInst);
        int tx = fe[0 + u] & 0xFF;
        int ty = fe[101 + u] & 0xFF;
        if (tx >= mapW || ty >= mapH) {
            object[] rows = fInst.f_c__Arr_Arr_B;
            bool found = false;
            if (rows != null) {
                for (int y = 0; y < mapH && y < rows.Length && !found; y++) {
                    sbyte[] row = rows[y] as sbyte[];
                    if (row == null) continue;
                    for (int x = 0; x < mapW && x < row.Length; x++) {
                        if ((row[x] & 0xFF) == u) {
                            tx = x; ty = y; found = true; break;
                        }
                    }
                }
            }
            if (!found) return;
        }

        float worldX = tx * 22f + fe[202 + u] + 11f;
        float worldY = ty * 16f + fe[303 + u] + 6f;

        float sx, sy;
        if (_widescreenMode) {
            int viewW, viewH;
            GetViewWorldSize(fInst, out viewW, out viewH);
            sx = vp.X + ((worldX - _camPxX) / Math.Max(1f, (float)viewW)) * vp.Width;
            sy = vp.Y + ((worldY - _camPxY) / Math.Max(1f, (float)viewH)) * vp.Height;
        } else {
            sx = vp.X + ((worldX - fInst.f_I__B * 22f) / ClassicW) * vp.Width;
            sy = vp.Y + ((worldY - fInst.f_K__B * 16f) / ClassicH) * vp.Height;
        }

        if (sx < vp.Left - 80 || sx > vp.Right + 80 || sy < vp.Top - 80 || sy > vp.Bottom + 80) return;

        long elapsed = Math.Max(0, now - _focusBeaconStartMs);
        long rem = Math.Max(0, _focusBeaconUntilMs - now);
        float masterAlpha = rem < 700 ? Math.Max(0f, Math.Min(1f, rem / 700f)) : 1.0f;
        float zoomMul = _widescreenMode ? Math.Max(0.82f, Math.Min(1.30f, _camZoom)) : 1.0f;
        float sc = _dpiScale * zoomMul;

        var prevSmooth = g.SmoothingMode;
        var prevClip = g.Clip;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.SetClip(vp, CombineMode.Intersect);
        try {
            // 1. Expanding dual radar rings at feet
            float feetY = sy + 6f * sc;
            for (int rIdx = 0; rIdx < 2; rIdx++) {
                float ph = ((elapsed % 1100L) / 1100f + rIdx * 0.5f) % 1.0f;
                float rx = (13f + 27f * ph) * sc;
                float ry = (7f + 15f * ph) * sc;
                int a = (int)Math.Round(235f * (1f - ph) * masterAlpha);
                if (a > 6) {
                    using (var shPen = new Pen(Color.FromArgb(Math.Min(190, a), 18, 10, 4), 4.2f * _dpiScale))
                    using (var gPen = new Pen(Color.FromArgb(a, 255, 224, 72), 2.2f * _dpiScale)) {
                        g.DrawEllipse(shPen, sx - rx, feetY - ry, rx * 2f, ry * 2f);
                        g.DrawEllipse(gPen, sx - rx, feetY - ry, rx * 2f, ry * 2f);
                    }
                }
            }

            // 2. Inner high-contrast anchor ring + tactical pulsing corner brackets around sprite
            float pulse = (float)(0.5 + 0.5 * Math.Sin(elapsed * 0.012));
            float irx = (12f + 2f * pulse) * sc;
            float iry = (6.5f + 1.2f * pulse) * sc;
            int coreA = (int)Math.Round(250f * masterAlpha);
            using (var darkPen = new Pen(Color.FromArgb(coreA, 28, 16, 6), 4.0f * _dpiScale))
            using (var corePen = new Pen(Color.FromArgb(coreA, 255, 242, 130), 2.0f * _dpiScale)) {
                g.DrawEllipse(darkPen, sx - irx, feetY - iry, irx * 2f, iry * 2f);
                g.DrawEllipse(corePen, sx - irx, feetY - iry, irx * 2f, iry * 2f);
            }

            float halfBox = (18f + 3f * pulse) * sc;
            float arm = 7.5f * sc;
            float boxCy = sy - 7f * sc;
            using (var bkOut = new Pen(Color.FromArgb(coreA, 26, 15, 5), 4.5f * _dpiScale))
            using (var bkIn = new Pen(Color.FromArgb(coreA, 255, 212, 48), 2.2f * _dpiScale)) {
                PointF[][] corners = new PointF[][] {
                    new PointF[] { new PointF(sx - halfBox, boxCy - halfBox + arm), new PointF(sx - halfBox, boxCy - halfBox), new PointF(sx - halfBox + arm, boxCy - halfBox) },
                    new PointF[] { new PointF(sx + halfBox - arm, boxCy - halfBox), new PointF(sx + halfBox, boxCy - halfBox), new PointF(sx + halfBox, boxCy - halfBox + arm) },
                    new PointF[] { new PointF(sx - halfBox, boxCy + halfBox - arm), new PointF(sx - halfBox, boxCy + halfBox), new PointF(sx - halfBox + arm, boxCy + halfBox) },
                    new PointF[] { new PointF(sx + halfBox - arm, boxCy + halfBox), new PointF(sx + halfBox, boxCy + halfBox), new PointF(sx + halfBox, boxCy + halfBox - arm) }
                };
                for (int c = 0; c < corners.Length; c++) {
                    g.DrawLines(bkOut, corners[c]);
                    g.DrawLines(bkIn, corners[c]);
                }
            }

            // 3. Bold bobbing downward golden pointer arrow directly above unit head
            float bob = (float)(Math.Sin(elapsed * 0.011) * 5.0 * _dpiScale);
            float tipY = sy - 27f * sc + bob;
            float arrW = 11f * _dpiScale;
            float arrH = 12f * _dpiScale;
            float stemW = 4.5f * _dpiScale;
            float stemH = 8f * _dpiScale;
            PointF[] arrowPoly = new PointF[] {
                new PointF(sx, tipY),
                new PointF(sx + arrW, tipY - arrH),
                new PointF(sx + stemW, tipY - arrH),
                new PointF(sx + stemW, tipY - arrH - stemH),
                new PointF(sx - stemW, tipY - arrH - stemH),
                new PointF(sx - stemW, tipY - arrH),
                new PointF(sx - arrW, tipY - arrH)
            };
            using (var arrBg = new SolidBrush(Color.FromArgb(coreA, 255, 206, 42)))
            using (var arrHi = new SolidBrush(Color.FromArgb(coreA, 255, 252, 206)))
            using (var arrOut = new Pen(Color.FromArgb(coreA, 32, 18, 6), 2.6f * _dpiScale)) {
                g.FillPolygon(arrBg, arrowPoly);
                g.FillPolygon(arrHi, new PointF[] {
                    new PointF(sx, tipY - 3f * _dpiScale),
                    new PointF(sx + arrW * 0.45f, tipY - arrH + 1f),
                    new PointF(sx - arrW * 0.45f, tipY - arrH + 1f)
                });
                g.DrawPolygon(arrOut, arrowPoly);
            }

            // 4. Floating Prehistoric Name Pill above arrow
            if (!string.IsNullOrEmpty(_focusBeaconLabel)) {
                SizeF lSz = g.MeasureString(_focusBeaconLabel, _toolbarFont);
                float pw = lSz.Width + 14f * _dpiScale;
                float ph = lSz.Height + 6f * _dpiScale;
                float px = Math.Max(vp.Left + 6f, Math.Min(vp.Right - pw - 6f, sx - pw * 0.5f));
                float py = Math.Max(vp.Top + 4f, tipY - arrH - stemH - ph - 4f * _dpiScale);
                RectangleF pill = new RectangleF(px, py, pw, ph);
                using (var pBg = new SolidBrush(Color.FromArgb((int)Math.Round(230f * masterAlpha), 30, 19, 8)))
                using (var pBdr = new Pen(Color.FromArgb(coreA, 245, 196, 62), 1.8f * _dpiScale))
                using (var pTxt = new SolidBrush(Color.FromArgb(coreA, 255, 244, 178)))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }) {
                    g.FillRectangle(pBg, pill);
                    g.DrawRectangle(pBdr, pill.X, pill.Y, pill.Width, pill.Height);
                    g.DrawString(_focusBeaconLabel, _toolbarFont, pTxt, pill, sf);
                }
            }
        } finally {
            g.Clip = prevClip;
            g.SmoothingMode = prevSmooth;
        }
    }

    private void DrawTitleAmbientChrome(Graphics g, Rectangle vp) {
        if (DateTime.UtcNow.Ticks < _toastExpiryTicks && !string.IsNullOrEmpty(_toastMessage)) return;
        string hint = "[Enter] Start  •  [F11] Fullscreen  •  [H] Controls";
        SizeF sz = g.MeasureString(hint, _toolbarFont);
        int padX = (int)(8 * _dpiScale);
        int padY = (int)(4 * _dpiScale);
        // Dock cleanly in bottom-left wing so it NEVER overlaps the game's ✓ or ✗ softkeys!
        Rectangle pill = new Rectangle(
            vp.Left + (int)(8 * _dpiScale),
            vp.Bottom - (int)sz.Height - padY * 2 - (int)(8 * _dpiScale),
            (int)sz.Width + padX * 2,
            (int)sz.Height + padY * 2);
        using (var bg = new SolidBrush(Color.FromArgb(165, 24, 18, 12)))
        using (var bdr = new Pen(Color.FromArgb(150, 178, 144, 78), 1)) {
            g.FillRectangle(bg, pill);
            g.DrawRectangle(bdr, pill);
            g.DrawString(hint, _toolbarFont, Brushes.Wheat, pill.X + padX, pill.Y + padY);
        }
    }

    private void GetCameraScrollAvailability(f fInst, out bool canLeft, out bool canRight, out bool canUp, out bool canDown) {
        canLeft = false; canRight = false; canUp = false; canDown = false;
        if (fInst == null || fInst.f_v__B != 1 || !_widescreenMode) return;
        int mapW = GetWorldTileWidth(fInst);
        int mapH = GetWorldTileHeight(fInst);
        int effW, effH;
        GetViewWorldSize(fInst, out effW, out effH);
        float maxPxX = Math.Max(0, mapW * 22 - effW);
        float maxPxY = Math.Max(0, mapH * 16 - effH);
        canLeft = (_camPxX > 1.0f);
        canRight = (_camPxX < maxPxX - 1.0f);
        canUp = (_camPxY > 1.0f);
        canDown = (_camPxY < maxPxY - 1.0f);
    }

    private bool HitTestEdgeArrow(Point pt, out int dx, out int dy) {
        dx = 0; dy = 0;
        if (!_edgeArrowLeftRect.IsEmpty && _edgeArrowLeftRect.Contains(pt)) { dx = -1; return true; }
        if (!_edgeArrowRightRect.IsEmpty && _edgeArrowRightRect.Contains(pt)) { dx = 1; return true; }
        if (!_edgeArrowTopRect.IsEmpty && _edgeArrowTopRect.Contains(pt)) { dy = -1; return true; }
        if (!_edgeArrowBottomRect.IsEmpty && _edgeArrowBottomRect.Contains(pt)) { dy = 1; return true; }
        return false;
    }

    private void DrawSingleEdgeArrow(Graphics g, Point[] pts, bool isPressed, bool isActive) {
        int alphaFill = isPressed ? 248 : (isActive ? 225 : 108);
        int alphaBorder = isPressed ? 245 : (isActive ? 230 : 140);
        Color fillCol = isPressed
            ? Color.FromArgb(alphaFill, 255, 228, 114)
            : (isActive ? Color.FromArgb(alphaFill, 245, 206, 88) : Color.FromArgb(alphaFill, 230, 188, 78));
        using (var fill = new SolidBrush(fillCol))
        using (var pen = new Pen(Color.FromArgb(alphaBorder, 42, 26, 10), Math.Max(1.6f, 2.0f * _dpiScale))) {
            g.FillPolygon(fill, pts);
            g.DrawPolygon(pen, pts);
        }
    }

    private void DrawEdgeScrollIndicators(Graphics g, Rectangle vp, f fInst) {
        _edgeArrowLeftRect = Rectangle.Empty;
        _edgeArrowRightRect = Rectangle.Empty;
        _edgeArrowTopRect = Rectangle.Empty;
        _edgeArrowBottomRect = Rectangle.Empty;
        if (!_widescreenMode || fInst == null || fInst.f_v__B != 1 || _showHelpOverlay) return;

        bool canLeft, canRight, canUp, canDown;
        GetCameraScrollAvailability(fInst, out canLeft, out canRight, out canUp, out canDown);
        if (!canLeft && !canRight && !canUp && !canDown) return;

        int s = Math.Max(11, (int)Math.Round(13 * _dpiScale));
        int edge = Math.Max(10, (int)Math.Round(12 * _dpiScale));
        int hitPad = Math.Max(6, (int)Math.Round(8 * _dpiScale));
        bool hudOpen = (_hudMenu != null && _hudMenu.IsMenuOpen);
        bool bottomUnit = HasBottomUnitPanel(fInst);

        var prevSmooth = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        // Left Edge Arrow
        if (canLeft) {
            int cy = vp.Top + vp.Height / 2;
            Point center = new Point(vp.Left + edge + s / 2, cy);
            if (!hudOpen || !_hudMenu.ContainsPoint(center)) {
                Point[] pts = { new Point(vp.Left + edge, cy), new Point(vp.Left + edge + s, cy - s), new Point(vp.Left + edge + s, cy + s) };
                _edgeArrowLeftRect = new Rectangle(vp.Left + edge - hitPad, cy - s - hitPad, s + hitPad * 2, s * 2 + hitPad * 2);
                bool pressed = (_pressedEdgeArrowX < 0);
                bool active = pressed || (_edgeScrollDirX < 0) || (_hoveredEdgeArrowX < 0);
                DrawSingleEdgeArrow(g, pts, pressed, active);
            }
        }

        // Right Edge Arrow (cleanly between Menu [F10] and Zoom bar)
        if (canRight) {
            int cy = vp.Top + vp.Height / 2;
            if (!_minimapScreenRect.IsEmpty) {
                int minCy = _minimapScreenRect.Bottom + Math.Max(42, (int)Math.Round(48 * _dpiScale));
                int maxCy = vp.Bottom - Math.Max(140, (int)Math.Round(165 * _dpiScale));
                if (minCy <= maxCy) cy = Math.Max(minCy, Math.Min(maxCy, cy));
            }
            Point center = new Point(vp.Right - edge - s / 2, cy);
            if (!hudOpen || !_hudMenu.ContainsPoint(center)) {
                Point[] pts = { new Point(vp.Right - edge, cy), new Point(vp.Right - edge - s, cy - s), new Point(vp.Right - edge - s, cy + s) };
                _edgeArrowRightRect = new Rectangle(vp.Right - edge - s - hitPad, cy - s - hitPad, s + hitPad * 2, s * 2 + hitPad * 2);
                bool pressed = (_pressedEdgeArrowX > 0);
                bool active = pressed || (_edgeScrollDirX > 0) || (_hoveredEdgeArrowX > 0);
                DrawSingleEdgeArrow(g, pts, pressed, active);
            }
        }

        // Top Edge Arrow (cleanly below the top resource bar in RTS missions, or at top edge in Chapter 4 / bottom-panel view)
        if (canUp) {
            int cx = vp.Left + vp.Width / 2;
            int topTipY = (!IsNonRtsMission(fInst) && !bottomUnit)
                ? vp.Top + (int)Math.Round(24.0 * vp.Height / WideH) + Math.Max(4, (int)Math.Round(5 * _dpiScale))
                : vp.Top + edge;
            Point center = new Point(cx, topTipY + s / 2);
            if (!hudOpen || !_hudMenu.ContainsPoint(center)) {
                Point[] pts = { new Point(cx, topTipY), new Point(cx - s, topTipY + s), new Point(cx + s, topTipY + s) };
                _edgeArrowTopRect = new Rectangle(cx - s - hitPad, topTipY - hitPad, s * 2 + hitPad * 2, s + hitPad * 2);
                bool pressed = (_pressedEdgeArrowY < 0);
                bool active = pressed || (_edgeScrollDirY < 0) || (_hoveredEdgeArrowY < 0);
                DrawSingleEdgeArrow(g, pts, pressed, active);
            }
        }

        // Bottom Edge Arrow (cleanly above the bottom status pill, or left of the bottom-docked unit panel)
        if (canDown) {
            int cx = bottomUnit
                ? vp.Left + (int)Math.Round(vp.Width * 0.38)
                : vp.Left + vp.Width / 2;
            int botTipY = bottomUnit
                ? vp.Bottom - edge
                : vp.Bottom - Math.Max(40, (int)Math.Round(42 * _dpiScale));
            Point center = new Point(cx, botTipY - s / 2);
            if (!hudOpen || !_hudMenu.ContainsPoint(center)) {
                Point[] pts = { new Point(cx, botTipY), new Point(cx - s, botTipY - s), new Point(cx + s, botTipY - s) };
                _edgeArrowBottomRect = new Rectangle(cx - s - hitPad, botTipY - s - hitPad, s * 2 + hitPad * 2, s + hitPad * 2);
                bool pressed = (_pressedEdgeArrowY > 0);
                bool active = pressed || (_edgeScrollDirY > 0) || (_hoveredEdgeArrowY > 0);
                DrawSingleEdgeArrow(g, pts, pressed, active);
            }
        }

        g.SmoothingMode = prevSmooth;
    }

    private void DrawFloatingPrehistoricToolbar(Graphics g, bool inGameplay) {
        _toolbarButtons.Clear();
        int pad = Math.Max(6, (int)Math.Round(7 * _dpiScale));
        int h = Math.Max(24, (int)Math.Round(26 * _dpiScale));
        int gap = Math.Max(4, (int)Math.Round(5 * _dpiScale));
        int btnPadX = Math.Max(10, (int)Math.Round(12 * _dpiScale));

        Bitmap f10Art = _hudMenu != null ? _hudMenu.MenuF10ButtonBitmap : null;
        bool dockUnderMinimap = (inGameplay && _widescreenMode && !_minimapScreenRect.IsEmpty);

        int toggleH = Math.Max(26, (int)Math.Round(28 * _dpiScale));
        int toggleW = f10Art != null
            ? (int)Math.Round(toggleH * ((double)f10Art.Width / Math.Max(1, f10Art.Height)))
            : (int)Math.Ceiling(g.MeasureString("☰ Menu [F10]", _toolbarFont).Width) + btnPadX;

        Rectangle toggleRect;
        if (dockUnderMinimap) {
            // Dock cleanly directly beneath the Top-Right Tactical Minimap!
            int tx = Math.Max(pad, _minimapScreenRect.Right - toggleW);
            int ty = _minimapScreenRect.Bottom + Math.Max(6, (int)Math.Round(6 * _dpiScale));
            toggleRect = new Rectangle(tx, ty, toggleW, toggleH);
        } else {
            toggleRect = new Rectangle(pad, pad, toggleW, toggleH);
        }

        _toolbarButtons.Add(new UiButton {
            Id = "MENU_TOGGLE",
            Label = _showToolbarDrawer ? "✕ Hide [F10]" : "☰ Menu [F10]",
            Rect = toggleRect,
            BgColor = Color.FromArgb(205, 58, 44, 26)
        });

        if (_showToolbarDrawer) {
            string spdLabel = JRuntime.GamePaused ? "Paused" : JRuntime.GameSpeedMultiplier.ToString("0.#") + "x";
            string upLabel = HdAssetPack.HasHdAssets ? ("HD " + HdAssetPack.RenderScale + "x") : (_scaleMode == ScaleCrisp ? "Crisp" : "Smooth");

            var drawerDefs = new List<UiButton>();
            Action<string, string, Color> QueueBtn = (id, label, bg) => {
                drawerDefs.Add(new UiButton { Id = id, Label = label, BgColor = bg });
            };

            if (inGameplay) {
                QueueBtn("QSAVE", "Q.Save [Ctrl+S]", Color.FromArgb(225, 146, 104, 30));
                QueueBtn("SLOTS", "Slots [F12]", Color.FromArgb(225, 118, 92, 42));
                QueueBtn("ZOOM", string.Format("Zoom: {0}%", (int)Math.Round(_targetCamZoom * 100f)), Color.FromArgb(225, 68, 106, 98));
                QueueBtn("HOME", "Base [1]", Color.FromArgb(225, 118, 92, 42));
                QueueBtn("MAP", "Map [3]", Color.FromArgb(225, 118, 92, 42));
                QueueBtn("EDGE", _edgeScrollEnabled ? "Edge: ON" : "Edge: OFF", _edgeScrollEnabled ? Color.FromArgb(225, 62, 108, 52) : Color.FromArgb(225, 128, 58, 42));
                QueueBtn("PAUSE", JRuntime.GamePaused ? "Resume [P]" : "Pause [P]", JRuntime.GamePaused ? Color.FromArgb(225, 62, 108, 52) : Color.FromArgb(225, 126, 94, 38));
            } else {
                QueueBtn("SLOTS", "Load Slots [F12]", Color.FromArgb(225, 146, 104, 30));
            }
            QueueBtn("FULL", _isFullscreen ? "Window [F11]" : "Full [F11]", Color.FromArgb(225, 86, 96, 114));
            QueueBtn("VIEW", _widescreenMode ? "16:9 [V]" : "240p [V]", Color.FromArgb(225, 88, 92, 108));
            QueueBtn("UPSCALE", upLabel + " [U]", Color.FromArgb(225, 72, 102, 112));
            QueueBtn("SPD", spdLabel + " [F1-3]", Color.FromArgb(225, 104, 82, 114));
            QueueBtn("MUTE", JPlayer.GlobalMute ? "Muted [F4]" : "Audio [F4]", JPlayer.GlobalMute ? Color.FromArgb(225, 132, 54, 46) : Color.FromArgb(225, 64, 104, 62));
            if (inGameplay) {
                QueueBtn("RES", "+500 [F5]", Color.FromArgb(225, 142, 102, 30));
                QueueBtn("FOG", _revealMapCheat ? "Fog: OFF" : "Fog: ON", _revealMapCheat ? Color.FromArgb(225, 146, 112, 34) : Color.FromArgb(225, 102, 84, 46));
                QueueBtn("HEAL", "Heal [F7]", Color.FromArgb(225, 58, 112, 62));
                QueueBtn("WIN", "Win [F9]", Color.FromArgb(225, 128, 58, 86));
            }
            QueueBtn("HELP", "Help [H]", Color.FromArgb(225, 98, 78, 44));

            if (dockUnderMinimap) {
                // Neat 2-column prehistoric parchment dropdown right below MENU [F10] (never touches minimap or top resource bar!)
                int cols = 2;
                int colW = Math.Max(92, (int)Math.Round(98 * _dpiScale));
                int trayPad = Math.Max(6, (int)Math.Round(7 * _dpiScale));
                int rows = (drawerDefs.Count + cols - 1) / cols;
                int trayW = cols * colW + (cols - 1) * gap + trayPad * 2;
                int trayH = rows * h + Math.Max(0, rows - 1) * gap + trayPad * 2;
                int trayX = Math.Max(pad, toggleRect.Right - trayW);
                int trayY = toggleRect.Bottom + gap;
                Rectangle tray = new Rectangle(trayX, trayY, trayW, trayH);

                // Authentic parchment dropdown frame
                using (var shBr = new SolidBrush(Color.FromArgb(135, 12, 8, 4)))
                using (var bgBr = new LinearGradientBrush(tray, Color.FromArgb(244, 220, 196, 114), Color.FromArgb(244, 182, 154, 74), 90f))
                using (var hiPen = new Pen(Color.FromArgb(255, 244, 228, 156), 1.5f))
                using (var outPen = new Pen(Color.FromArgb(255, 42, 24, 6), 2f)) {
                    g.FillRectangle(shBr, tray.X + 3, tray.Y + 3, tray.Width, tray.Height);
                    g.FillRectangle(bgBr, tray);
                    g.DrawRectangle(hiPen, tray.X + 2, tray.Y + 2, tray.Width - 4, tray.Height - 4);
                    g.DrawRectangle(outPen, tray);
                }

                for (int i = 0; i < drawerDefs.Count; i++) {
                    int r = i / cols;
                    int c = i % cols;
                    var def = drawerDefs[i];
                    def.Rect = new Rectangle(tray.X + trayPad + c * (colW + gap), tray.Y + trayPad + r * (h + gap), colW, h);
                    _toolbarButtons.Add(def);
                }
            } else {
                // Horizontal bar on Title/Main Menu screens
                int x = toggleRect.Right + gap;
                int y = toggleRect.Y + (toggleRect.Height - h) / 2;
                int trayStartX = x;
                for (int i = 0; i < drawerDefs.Count; i++) {
                    var def = drawerDefs[i];
                    int w = (int)Math.Ceiling(g.MeasureString(def.Label, _toolbarFont).Width) + btnPadX;
                    def.Rect = new Rectangle(x, y, w, h);
                    _toolbarButtons.Add(def);
                    x += w + gap;
                }
                if (_toolbarButtons.Count > 1) {
                    Rectangle last = _toolbarButtons[_toolbarButtons.Count - 1].Rect;
                    Rectangle tray = new Rectangle(trayStartX - 4, y - 3, (last.Right - trayStartX) + 8, h + 6);
                    using (var bgBr = new LinearGradientBrush(tray, Color.FromArgb(238, 218, 194, 112), Color.FromArgb(238, 180, 152, 72), 90f))
                    using (var outPen = new Pen(Color.FromArgb(255, 42, 24, 6), 1.5f)) {
                        g.FillRectangle(bgBr, tray);
                        g.DrawRectangle(outPen, tray);
                    }
                }
            }
        }

        // Draw buttons
        for (int i = 0; i < _toolbarButtons.Count; i++) {
            var btn = _toolbarButtons[i];
            bool hov = (btn.Id == _hoveredBtnId);
            if (btn.Id == "MENU_TOGGLE" && f10Art != null) {
                var prevInterp = g.InterpolationMode;
                var prevPixel = g.PixelOffsetMode;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                using (var shBr = new SolidBrush(Color.FromArgb(130, 12, 8, 4))) {
                    g.FillRectangle(shBr, btn.Rect.X + 2, btn.Rect.Y + 2, btn.Rect.Width, btn.Rect.Height);
                }
                g.DrawImage(f10Art, btn.Rect, new Rectangle(0, 0, f10Art.Width, f10Art.Height), GraphicsUnit.Pixel);
                if (hov || _showToolbarDrawer) {
                    using (var glowBr = new SolidBrush(Color.FromArgb(_showToolbarDrawer ? 48 : 36, 255, 236, 110)))
                    using (var rimPen = new Pen(Color.FromArgb(220, 255, 232, 88), 1.5f)) {
                        g.FillRectangle(glowBr, btn.Rect.X + 2, btn.Rect.Y + 2, btn.Rect.Width - 4, btn.Rect.Height - 4);
                        g.DrawRectangle(rimPen, btn.Rect.X + 1, btn.Rect.Y + 1, btn.Rect.Width - 2, btn.Rect.Height - 2);
                    }
                }
                g.InterpolationMode = prevInterp;
                g.PixelOffsetMode = prevPixel;
                continue;
            }

            Color baseC = btn.BgColor;
            Color fillC = hov ? Color.FromArgb(245, Math.Min(255, baseC.R + 36), Math.Min(255, baseC.G + 32), Math.Min(255, baseC.B + 24)) : baseC;
            using (var br = new SolidBrush(fillC))
            using (var hiPen = new Pen(hov ? Color.Gold : Color.FromArgb(210, 224, 194, 108), hov ? 1.8f : 1f))
            using (var outPen = new Pen(Color.FromArgb(235, 38, 22, 6), 1.2f)) {
                g.FillRectangle(br, btn.Rect);
                g.DrawRectangle(outPen, btn.Rect);
                g.DrawRectangle(hiPen, btn.Rect.X + 1, btn.Rect.Y + 1, btn.Rect.Width - 2, btn.Rect.Height - 2);
            }
            g.DrawString(btn.Label, _toolbarFont, Brushes.AntiqueWhite, btn.Rect, _centerFormat);
        }
    }

    private void DrawFloatingStatusRibbon(Graphics g, f fInst, bool inGameplay) {
        int margin = Math.Max(8, (int)Math.Round(10 * _dpiScale));
        int padX = (int)Math.Round(11 * _dpiScale);
        int padY = (int)Math.Round(5 * _dpiScale);
        bool bottomUnitPanel = inGameplay && HasBottomUnitPanel(fInst);
        int topRibbonY = margin;
        int bottomStatusTop = ClientSize.Height - margin;

        if (inGameplay && fInst != null) {
            string infoText = "";
            Color textColor = Color.FromArgb(255, 255, 238, 178);
            bool overBottomPanel = false;
            if (bottomUnitPanel) {
                int hvx, hvy;
                if (ClientToVirtual(_lastMouseClient, out hvx, out hvy) && GetUnitPanelVirtualRect(fInst, 50).Contains(hvx, hvy)) {
                    overBottomPanel = true;
                }
            }
            if (_rallyPlacementBldSlot > 0) {
                infoText = "SET RALLY POINT  •  Left-Click Destination on Map  •  Right-Click / Esc to Cancel";
                textColor = Color.FromArgb(255, 255, 140, 128);
            } else if (fInst.f_w__B == 3 && fInst.f_s__I > 3) {
                bool valid = fInst.f_r__Z != 0;
                infoText = valid
                    ? "PLACE BUILDING: VALID SPOT  •  Left-Click to Build  •  Right-Click to Cancel"
                    : "PLACE BUILDING: BLOCKED  •  Move to Clear Explored Ground";
                textColor = valid ? Color.FromArgb(255, 168, 255, 152) : Color.FromArgb(255, 255, 166, 152);
            } else if (_mouseInsideWindow && !overBottomPanel && (!_widescreenMode || (_hudMenu != null && !_hudMenu.ContainsPoint(_lastMouseClient)))) {
                string tileInfo = InspectTile(fInst, _hoverTileX, _hoverTileY);
                if (!string.IsNullOrEmpty(tileInfo)) infoText = tileInfo;
            }

            if (!string.IsNullOrEmpty(infoText)) {
                SizeF sz = g.MeasureString(infoText, _statusFont);
                int pillW = (int)Math.Ceiling(sz.Width) + padX * 2;
                int pillH = (int)Math.Ceiling(sz.Height) + padY * 2;
                int px = _widescreenMode ? Math.Max(margin, (ClientSize.Width - pillW) / 2) : margin;
                int py = bottomUnitPanel ? topRibbonY : (ClientSize.Height - pillH - margin);
                Rectangle pill = new Rectangle(px, py, pillW, pillH);
                if (bottomUnitPanel) {
                    topRibbonY = pill.Bottom + Math.Max(5, (int)Math.Round(6 * _dpiScale));
                } else {
                    bottomStatusTop = pill.Top - Math.Max(5, (int)Math.Round(6 * _dpiScale));
                }
                using (var bg = new SolidBrush(Color.FromArgb(195, 34, 24, 12)))
                using (var bdr = new Pen(Color.FromArgb(205, 196, 162, 82), 1.4f))
                using (var tb = new SolidBrush(textColor)) {
                    g.FillRectangle(bg, pill);
                    g.DrawRectangle(bdr, pill);
                    g.DrawString(infoText, _statusFont, tb, pill.X + padX, pill.Y + padY);
                }
            }
        }

        if (DateTime.UtcNow.Ticks < _toastExpiryTicks && !string.IsNullOrEmpty(_toastMessage)) {
            string msg = _toastMessage;
            SizeF sz = g.MeasureString(msg, _statusBoldFont);
            int pillW = (int)Math.Ceiling(sz.Width) + padX * 2;
            int pillH = (int)Math.Ceiling(sz.Height) + padY * 2;
            int tx, ty;
            if (bottomUnitPanel && _widescreenMode) {
                tx = Math.Max(margin, (ClientSize.Width - pillW) / 2);
                ty = topRibbonY;
            } else if (inGameplay && _widescreenMode) {
                tx = Math.Max(margin, (ClientSize.Width - pillW) / 2);
                ty = bottomStatusTop - pillH;
            } else if (inGameplay) {
                tx = Math.Max(margin, ClientSize.Width - pillW - margin);
                ty = ClientSize.Height - pillH - margin;
            } else {
                tx = Math.Max(margin, ClientSize.Width - pillW - margin);
                ty = margin;
            }
            Rectangle toastRect = new Rectangle(tx, ty, pillW, pillH);
            using (var bg = new SolidBrush(Color.FromArgb(222, 48, 34, 16)))
            using (var bdr = new Pen(Color.FromArgb(235, 232, 190, 84), 1.5f)) {
                g.FillRectangle(bg, toastRect);
                g.DrawRectangle(bdr, toastRect);
            }
            g.DrawString(msg, _statusBoldFont, Brushes.Gold, toastRect.X + padX, toastRect.Y + padY);
        }
    }

    private string InspectTile(f fInst, int tx, int ty) {
        if (fInst.f_c__Arr_Arr_B == null || ty < 0 || ty >= GetWorldTileHeight(fInst) || tx < 0 || tx >= GetWorldTileWidth(fInst)) return "";
        sbyte fog = (fInst.f_s__Z != 0) ? (sbyte)0 : fInst.m_a___II_B(tx, ty);
        if (fog == 2) return "Unexplored Fog";
        sbyte obj = ((sbyte[])fInst.f_c__Arr_Arr_B[ty])[tx];
        if (obj == 0 && fInst.f_W__B > 0) obj = fInst.f_W__B;
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe == null) return "";
        if (obj >= 51 && obj <= 100 && fog != 0) return "Explored Terrain";
        if (obj >= 1 && obj <= 50) {
            int hp = fe[1919 + obj] & 0xFF;
            int maxHp = Math.Max(1, fe[6767 + obj] & 0xFF);
            return string.Format("{0} (HP: {1}/{2})", _tooltips.GetUnitName(fInst, obj), hp, maxHp);
        }
        if (obj >= 51 && obj <= 100) {
            int hp = fe[1919 + obj] & 0xFF;
            int maxHp = Math.Max(1, fe[6767 + obj] & 0xFF);
            return string.Format("Hostile/Wild #{0} (HP: {1}/{2})", obj - 50, hp, maxHp);
        }
        if (obj <= -1 && obj >= -30) {
            int bIdx = -obj;
            int bType = fe[8749 + bIdx] & 0xFF;
            int hp = fe[8505 + bIdx] & 0xFF;
            int maxHp = Math.Max(1, fe[8566 + bIdx] & 0xFF);
            return string.Format("{0} (HP: {1}/{2})", _tooltips.GetBuildingName(bType), hp, maxHp);
        }
        if (obj <= -31 && obj >= -60) {
            int bIdx = -obj;
            int bType = fe[8749 + bIdx] & 0xFF;
            int hp = fe[8505 + bIdx] & 0xFF;
            int maxHp = Math.Max(1, fe[8566 + bIdx] & 0xFF);
            return string.Format("Enemy {0} (HP: {1}/{2})", _tooltips.GetBuildingName(bType), hp, maxHp);
        }
        if (obj < -60) {
            return "Natural Resource Deposit";
        }
        return string.Format("Tile ({0},{1})", tx, ty);
    }

    private void DrawHelpOverlay(Graphics g, Rectangle vp) {
        string help =
            "PREHISTORIC TRIBES — TRUE 16:9 PC RTS CONTROLS\n\n" +
            "MOUSE RTS CONTROLS:\n" +
            " • Move Mouse to Screen Edges: Classic RTS Edge-Scrolling across the valley map\n" +
            " • Hover Any Icon / Unit / Building: In-UI prehistoric parchment tooltip\n" +
            " • Left-Click Map: Select Unit/Building, Issue Order, or Place Building\n" +
            " • Double Left-Click Map: Select ALL visible player units on screen\n" +
            " • Left-Click Drag Map: Band-box multi-unit selection rectangle\n" +
            " • Right-Click / Middle-Click Drag: Smoothly pan camera anywhere on the map\n" +
            " • Mouse Wheel (or +/-): Zoom Out / In   • Z: Reset Zoom 100%\n" +
            " • Shift + Wheel: Pan left/right   • Ctrl + Wheel: Cycle units\n" +
            " • Quick Right-Click: Cancel build/action or open Back/Pause menu\n" +
            " • Click / Drag Top-Right Minimap: Instant camera jump (Fog-of-War aware)\n\n" +
            "XINPUT CONTROLLER (Xbox / Steam Input):\n" +
            " • Left Stick: Smooth camera pan   • Right Stick: Move pointer\n" +
            " • A: Click / Confirm   • B: Back / Cancel   • X: Actions   • Y: World Map\n" +
            " • D-Pad: Move cursor / navigate   • LB/RB: Previous / Next unit\n" +
            " • LT/RT: Slower / Faster   • L3: Center on base   • Start: Pause\n\n" +
            "KEYBOARD, CUSTOM 4K ART & CHEATS:\n" +
            " • Custom 4K Art: Upscale PNGs from assets_to_upscale/ and drop into assets_hd/\n" +
            " • Shift + WASD / Arrows: Fast RTS camera pan   • WASD / Arrows: Move cursor\n" +
            " • Q / Tab: Action/Build Strip   • E / Esc: Back / Menu   • 1: Base   • 3/M: Map\n" +
            " • Ctrl + 0-9: Assign Villager Control Group   • Alt + 0-9: Recall Group\n" +
            " • F10: Show/Hide PC Menu Bar   • F11 / Alt+Enter: True 16:9 Fullscreen   • Ctrl+S: Quick Save   • F12: 10 Save Slots\n" +
            " • P: Pause / Resume   • F1 / F2 / F3: 1x / 2x / 4x Speed   • F4: Mute MIDI   • U: Crisp / Smooth\n" +
            " • F5: +500 Resources & +3 Tech   • F6: Reveal Fog   • F7: Heal All   • F9: Win";
        int pad = (int)Math.Round(18 * _dpiScale);
        int bw = Math.Min(vp.Width - 20, (int)Math.Round(660 * _dpiScale));
        SizeF measured = g.MeasureString(help, _helpFont, Math.Max(100, bw - pad * 2));
        int bh = Math.Min(vp.Height - 20, Math.Max((int)Math.Round(420 * _dpiScale), (int)Math.Ceiling(measured.Height) + pad * 2 + 4));
        Rectangle box = new Rectangle(vp.X + (vp.Width - bw) / 2, vp.Y + (vp.Height - bh) / 2, bw, bh);
        g.FillRectangle(_helpBgBrush, box);
        g.DrawRectangle(_helpBorderPen, box);
        g.DrawString(help, _helpFont, Brushes.WhiteSmoke, new RectangleF(box.X + pad, box.Y + pad, box.Width - pad * 2, box.Height - pad * 2));
    }

    private void ExecuteToolbarAction(string id) {
        switch (id) {
            case "MENU_TOGGLE":
                _showToolbarDrawer = !_showToolbarDrawer;
                _uiChromeDirty = true;
                break;
            case "EDGE":
                _edgeScrollEnabled = !_edgeScrollEnabled;
                _edgeScrollDirX = 0; _edgeScrollDirY = 0;
                _uiChromeDirty = true;
                ShowToast(_edgeScrollEnabled ? "RTS Mouse Edge-Scrolling: ON" : "RTS Mouse Edge-Scrolling: OFF");
                break;
            case "PAUSE":
                ToggleGamePause();
                break;
            case "FULL":
                ToggleFullscreen();
                break;
            case "LSK":
                EnqueueKeyTap(-6);
                ShowToast("Left Softkey: Actions / Confirm");
                break;
            case "RSK":
                EnqueueKeyTap(-7);
                ShowToast("Right Softkey: Back / Cancel / Menu");
                break;
            case "HOME":
                _allowAutoSnapUntilMs = JRuntime.CurrentTimeMillis() + 500;
                EnqueueKeyTap(49); // '1'
                ShowToast("Centered on Selected Unit / Base");
                break;
            case "MAP":
                EnqueueKeyTap(51); // '3'
                ShowToast("Tactical World Map");
                break;
            case "PREV":
                _allowAutoSnapUntilMs = JRuntime.CurrentTimeMillis() + 500;
                EnqueueKeyTap(55); // '7'
                ShowToast("Cycle Previous Unit / Building");
                break;
            case "NEXT":
                _allowAutoSnapUntilMs = JRuntime.CurrentTimeMillis() + 500;
                EnqueueKeyTap(57); // '9'
                ShowToast("Cycle Next Unit / Building");
                break;
            case "VIEW":
                _widescreenMode = !_widescreenMode;
                ResetZoomImmediate();
                _viewDirty = true;
                _uiChromeDirty = true;
                ShowToast(_widescreenMode ? "Switched to Expanded Widescreen Remaster (568x320)" : "Switched to Classic J2ME View (240x320)");
                break;
            case "ZOOM":
                {
                    f zGame = _midlet != null ? _midlet.f_a__Lf_ : null;
                    if (_widescreenMode && zGame != null && zGame.f_v__B == 1) {
                        float minZ = GetMinZoomForMap(zGame);
                        float nextZ;
                        if (_targetCamZoom > 1.05f) nextZ = 1.00f;
                        else if (_targetCamZoom > 0.85f) nextZ = Math.Max(minZ, 0.80f);
                        else if (_targetCamZoom > minZ + 0.03f) nextZ = minZ;
                        else nextZ = 1.25f;
                        _targetCamZoom = nextZ;
                        _zoomAnchorVx = WideW * 0.5f;
                        _zoomAnchorVy = WideH * 0.5f;
                        _uiChromeDirty = true;
                        ShowToast(string.Format("Camera Zoom: {0}%  •  Scroll or [Z] to Reset", (int)Math.Round(nextZ * 100f)), 1.8);
                    }
                }
                break;
            case "UPSCALE":
                _scaleMode = (_scaleMode + 1) % 2;
                _viewDirty = true;
                _uiChromeDirty = true;
                string modeName = HdAssetPack.HasHdAssets
                    ? (_scaleMode == ScaleCrisp ? "Custom HD Pack (Fast Crisp Bilinear)" : "Custom HD Pack (High-Quality Smooth)")
                    : (_scaleMode == ScaleCrisp ? "Crisp Nearest-Neighbor Pixel Art (Zero Lag)" : "Smooth Bilinear Filtering");
                ShowToast("Scaling: " + modeName);
                break;
            case "SPD":
                if (JRuntime.GameSpeedMultiplier < 1.25f) JRuntime.GameSpeedMultiplier = 1.5f;
                else if (JRuntime.GameSpeedMultiplier < 1.8f) JRuntime.GameSpeedMultiplier = 2.0f;
                else if (JRuntime.GameSpeedMultiplier < 3.0f) JRuntime.GameSpeedMultiplier = 4.0f;
                else JRuntime.GameSpeedMultiplier = 1.0f;
                _uiChromeDirty = true;
                ShowToast("Game Speed: " + JRuntime.GameSpeedMultiplier.ToString("0.#") + "x");
                break;
            case "MUTE":
                JPlayer.GlobalMute = !JPlayer.GlobalMute;
                if (JPlayer.GlobalMute) WinMmMidiSynthesizer.StopAll();
                _uiChromeDirty = true;
                ShowToast(JPlayer.GlobalMute ? "MIDI Audio Muted" : "MIDI Audio Enabled");
                break;
            case "RES":
                EnqueueGameAction(ApplyResourceCheat);
                break;
            case "FOG":
                _revealMapCheat = !_revealMapCheat;
                EnqueueGameAction(fi => {
                    fi.f_ag__Z = _revealMapCheat ? 1 : 0;
                    _viewDirty = true;
                });
                _uiChromeDirty = true;
                ShowToast(_revealMapCheat ? "Cheat Activated: Full Map Revealed (Fog of War OFF)" : "Fog of War Restored (ON)");
                break;
            case "HEAL":
                EnqueueGameAction(ApplyHealCheat);
                break;
            case "WIN":
                EnqueueGameAction(fi => {
                    if (fi.f_v__B == 1) {
                        fi.f_af__Z = 1;
                        ShowToast("Cheat Activated: Instant Mission Victory!");
                    }
                });
                break;
            case "QSAVE":
                TriggerSaveSlot(SaveSlotManager.ActiveSlot, true);
                break;
            case "SLOTS":
                _showToolbarDrawer = false;
                if (_hudMenu != null) _hudMenu.ToggleSaveSlots();
                _uiChromeDirty = true;
                break;
            case "HELP":
                _showHelpOverlay = !_showHelpOverlay;
                _uiChromeDirty = true;
                break;
        }
    }

    private void TriggerSaveSlot(int slot, bool isQuickSave) {
        f fInst = _midlet != null ? _midlet.f_a__Lf_ : null;
        if (fInst == null || fInst.f_v__B != 1) {
            ShowToast("Enter gameplay to save your tribe!", 2.2);
            return;
        }
        float camX = _camPxX;
        float camY = _camPxY;
        string tag = isQuickSave ? "Quick Save" : "Manual Save";
        EnqueueGameAction(fi => {
            string msg;
            bool ok = SaveSlotManager.SaveToSlot(fi, slot, camX, camY, tag, isQuickSave, out msg);
            if (ok && _hudMenu != null) {
                if (isQuickSave) _hudMenu.NotifyQuickSaveSuccess();
                else _hudMenu.InvalidateSaveSlots();
            }
            if (ok && _wideOverlay != null) _wideOverlay.InvalidateSlots();
            _uiChromeDirty = true;
            ShowToast(msg, 2.8);
        });
    }

    private void TriggerLoadSlot(int slot) {
        if (_hudMenu != null) _hudMenu.CloseMenu();
        _showToolbarDrawer = false;
        EnqueueGameAction(fi => {
            float rx, ry;
            bool hasCam;
            string msg;
            bool ok = SaveSlotManager.LoadFromSlot(fi, slot, out rx, out ry, out hasCam, out msg);
            if (ok) {
                _rallyPlacementBldSlot = 0;
                ResetRaidAlertTracking();
                Array.Clear(_unitControlGroups, 0, _unitControlGroups.Length);
                ArmyVisuals.ResetMissionRuntimeState();
                ModernPathfinding.Reset();
                ResetZoomImmediate();
                if (_hudMenu != null) _hudMenu.InvalidateUnitPortraits();
                _lastMapState = 0;
                _renderedCamX = -1;
                _renderedCamY = -1;
                _lastRenderedMissionQ = -1;
                _lastRenderedMapW = -1;
                _lastRenderedMapH = -1;
                _lastRenderedGameTickC = -1;
                if (hasCam) {
                    SetCameraPixels(fi, rx, ry);
                    _lastMapState = 1;
                    _lastRenderedMissionQ = fi.f_q__B;
                    _lastRenderedMapW = GetWorldTileWidth(fi);
                    _lastRenderedMapH = GetWorldTileHeight(fi);
                    _lastRenderedGameTickC = fi.f_c__I;
                }
                _viewDirty = true;
            }
            _uiChromeDirty = true;
            ShowToast(msg, 2.8);
        });
    }

    private void TriggerDeleteSlot(int slot) {
        if (SaveSlotManager.DeleteSlot(slot)) {
            if (_hudMenu != null) _hudMenu.InvalidateSaveSlots();
            if (_wideOverlay != null) _wideOverlay.InvalidateSlots();
            _uiChromeDirty = true;
            ShowToast("Deleted Save Slot #" + slot, 2.0);
        }
    }

    private static bool IsInGameOverlayMenuState(f fInst) {
        if (fInst == null) return false;
        int q = (int)fInst.f_Q__B;
        if (q <= 9 || q == 13 || q == 21 || q == 22 || q == 29 || q == 31) return false;
        return fInst.f_T__B == 1 || (fInst.f_a__Arr_Z != null && fInst.f_a__Arr_Z[0] != 0);
    }

    private static bool IsSelectableMenuRow(int q, int row) {
        if (q == 13 && row == 0) return false;
        if (q == 12 && (row % 2) == 0) return false;
        return true;
    }

    private static bool IsNewGameMenuItem(f fInst, int q, int row) {
        if (fInst == null || fInst.f_a__Arr_B == null || fInst.f_a__Arr_S == null) return false;
        if (fInst.f_a__Arr_S.Length <= 152) return false;
        if (q != 2 && q != 3) return false;
        int offIdx = fInst.f_a__Arr_S[152] + q;
        if (offIdx < 0 || offIdx >= fInst.f_a__Arr_B.Length) return false;
        int idx = fInst.f_a__Arr_S[151] + (int)fInst.f_a__Arr_B[offIdx] + row;
        if (idx < 0 || idx >= fInst.f_a__Arr_B.Length) return false;
        return fInst.f_a__Arr_B[idx] == 10;
    }

    private void StartNewGameInSlot(int slot, bool isFreeplay) {
        ResetZoomImmediate();
        SaveSlotManager.PrepareNewGameSlot(slot);
        if (_hudMenu != null) {
            _hudMenu.InvalidateSaveSlots();
            _hudMenu.InvalidateUnitPortraits();
        }
        if (_wideOverlay != null) _wideOverlay.InvalidateSlots();
        EnqueueGameAction(fi => {
            if (fi == null || fi.f_v__B == 1) return;
            _lastRenderedMissionQ = -1;
            _lastRenderedMapW = -1;
            _lastRenderedMapH = -1;
            _lastRenderedGameTickC = -1;
            _lastMapState = 0;
            _renderedCamX = -1;
            _renderedCamY = -1;
            if (fi.f_Q__B == 16 && fi.f_v__I == 62) {
                // Exact native confirmation of Campaign New Game -> advances to Difficulty select (Q=13)
                fi.f_s__B = -1;
                fi.f_t__B = -2;
                fi.f_Q__B = 13;
                fi.f_R__B = 2;
                fi.f_Z__I = 1;
                fi.f_H__Z = 1;
                fi.m_e___I_Z(0);
            } else if (isFreeplay || fi.f_q__B >= 7) {
                if (isFreeplay && fi.f_q__B < 7) fi.f_q__B = 7;
                fi.f_R__B = fi.f_Q__B;
                fi.f_Q__B = 13;
                fi.f_aa__I = 1;
                fi.f_Z__I = 1;
                fi.f_H__Z = 1;
            } else {
                fi.f_s__B = -1;
                fi.f_t__B = -2;
                fi.f_R__B = 2;
                fi.f_Q__B = 13;
                fi.f_Z__I = 1;
                fi.f_H__Z = 1;
                fi.m_e___I_Z(0);
            }
            _viewDirty = true;
        });
        _uiChromeDirty = true;
        ShowToast(string.Format("New Game bound to Slot #{0}  •  Select Difficulty", slot), 2.8);
    }

    private void CancelNativeNewGamePrompt() {
        EnqueueGameAction(fi => {
            if (fi != null && fi.f_v__B != 1 && fi.f_Q__B == 16 && fi.f_v__I == 62) {
                fi.f_Q__B = fi.f_R__B;
                fi.f_Z__I = 0;
                fi.f_H__Z = 1;
                _viewDirty = true;
            }
        });
        _uiChromeDirty = true;
    }

    private void ToggleGamePause() {
        JRuntime.GamePaused = !JRuntime.GamePaused;
        _uiChromeDirty = true;
        ShowToast(JRuntime.GamePaused ? "Game Paused  •  Press P to Resume" : "Game Resumed");
    }

    private static int ControlGroupIndex(Keys key) {
        int code = (int)key;
        if (code >= (int)Keys.D0 && code <= (int)Keys.D9) return code - (int)Keys.D0;
        if (code >= (int)Keys.NumPad0 && code <= (int)Keys.NumPad9) return code - (int)Keys.NumPad0;
        return -1;
    }

    private void SaveUnitControlGroup(f fInst, int group) {
        if (fInst == null || group < 0 || group >= _unitControlGroups.Length || fInst.f_e__Arr_B == null || fInst.f_e__Arr_B.Length <= 1969) return;
        var ids = new List<int>();
        if (fInst.f_F__B == 4 && fInst.f_a__Arr_Arr_B != null && fInst.f_a__Arr_Arr_B.Length > 4) {
            sbyte[] selected = fInst.f_a__Arr_Arr_B[4] as sbyte[];
            int count = selected == null ? 0 : Math.Min(Math.Max(0, fInst.f_M__I), selected.Length);
            for (int i = 0; i < count; i++) {
                int id = selected[i] & 0xFF;
                if (id >= 1 && id <= 50 && fInst.f_e__Arr_B[1919 + id] > 0 && !ids.Contains(id)) ids.Add(id);
            }
        } else if (fInst.f_a__Arr_Z != null && fInst.f_a__Arr_Z.Length > 4 && fInst.f_a__Arr_Z[4] != 0) {
            int id = fInst.f_k__B & 0xFF;
            if (id >= 1 && id <= 50 && fInst.f_e__Arr_B[1919 + id] > 0) ids.Add(id);
        }

        if (ids.Count == 0) {
            ShowToast("Select one or more villagers before assigning a control group");
            return;
        }
        _unitControlGroups[group] = ids.ToArray();
        ShowToast(string.Format("Control Group {0} assigned ({1} villager{2})", group, ids.Count, ids.Count == 1 ? "" : "s"));
    }

    private void RecallUnitControlGroup(f fInst, int group) {
        if (fInst == null || group < 0 || group >= _unitControlGroups.Length) return;
        int[] saved = _unitControlGroups[group];
        if (saved == null || saved.Length == 0 || fInst.f_e__Arr_B == null || fInst.f_e__Arr_B.Length <= 1969) {
            ShowToast("Control Group " + group + " is empty  •  Ctrl + " + group + " assigns it");
            return;
        }
        var alive = new List<int>();
        foreach (int id in saved) {
            if (id >= 1 && id <= 50 && fInst.f_e__Arr_B[1919 + id] > 0) alive.Add(id);
        }
        if (alive.Count == 0) {
            _unitControlGroups[group] = null;
            ShowToast("Control Group " + group + " has no living villagers");
            return;
        }

        if (alive.Count == 1) {
            fInst.m_d___B_V((sbyte)alive[0]);
        } else if (fInst.f_a__Arr_Arr_B != null && fInst.f_a__Arr_Arr_B.Length > 4 && fInst.f_e__Arr_B.Length > 909 + 50) {
            sbyte[] selected = fInst.f_a__Arr_Arr_B[4] as sbyte[];
            if (selected == null || selected.Length < alive.Count) return;
            fInst.m_aI____V();
            Array.Clear(selected, 0, selected.Length);
            for (int i = 0; i < alive.Count; i++) {
                int id = alive[i];
                selected[i] = (sbyte)id;
                fInst.f_e__Arr_B[909 + id] = 4;
            }
            fInst.f_L__I = alive.Count;
            fInst.f_M__I = alive.Count;
            fInst.f_F__B = 4;
            fInst.f_k__B = 0;
            fInst.f_l__B = 0;
            fInst.f_w__B = 1;
            fInst.f_B__I = fInst.f_C__I = fInst.f_D__I = fInst.f_E__I = 0;
            fInst.m_ai____V();
        }
        _viewDirty = true;
        ShowToast(string.Format("Control Group {0} selected ({1} villager{2})", group, alive.Count, alive.Count == 1 ? "" : "s"));
    }

    private void ApplyResourceCheat(f fInst) {
        if (fInst == null || fInst.f_a__Arr_Arr_S == null || fInst.f_a__Arr_Arr_S.Length == 0) return;
        short[] s0 = (short[])fInst.f_a__Arr_Arr_S[0];
        if (s0 == null || s0.Length < 11) return;
        for (int i = 0; i < 5; i++) s0[i] = (short)Math.Min(30000, s0[i] + 500);
        s0[5] = (short)(s0[5] + 3);
        s0[8] = (short)(s0[8] + 3);
        s0[10] = (short)(s0[10] + 3);
        fInst.m_i____V();
        _viewDirty = true;
        ShowToast("Cheat Activated: +500 Food, Wood, Stones, Bones & +3 Tech Levels!");
    }

    private void CenterCameraOnUnit(f fInst, int unitId) {
        if (fInst == null || fInst.f_v__B != 1 || unitId <= 0) return;
        int mapW = GetWorldTileWidth(fInst);
        int mapH = GetWorldTileHeight(fInst);
        int ux = -1, uy = -1;
        int subX = 0, subY = 0;
        sbyte[] fe = fInst.f_e__Arr_B;
        if (fe != null && fe.Length > 303 + unitId && unitId >= 1 && unitId <= 100) {
            int tx = fe[0 + unitId] & 0xFF;
            int ty = fe[101 + unitId] & 0xFF;
            if (tx < mapW && ty < mapH) {
                ux = tx;
                uy = ty;
                subX = fe[202 + unitId];
                subY = fe[303 + unitId];
            }
        }
        object[] objRows = fInst.f_c__Arr_Arr_B;
        if ((ux < 0 || uy < 0) && objRows != null) {
            for (int y = 0; y < mapH && y < objRows.Length && ux < 0; y++) {
                sbyte[] row = objRows[y] as sbyte[];
                if (row == null) continue;
                for (int x = 0; x < mapW && x < row.Length; x++) {
                    if ((row[x] & 0xFF) == unitId) {
                        ux = x;
                        uy = y;
                        break;
                    }
                }
            }
        }
        if (ux < 0 || uy < 0) {
            ux = Math.Max(0, Math.Min(mapW - 1, fInst.f_I__B + fInst.f_y__B));
            uy = Math.Max(0, Math.Min(mapH - 1, fInst.f_K__B + fInst.f_A__B));
        }

        SetGameCursorToWorldTile(fInst, ux, uy, false);
        if (_widescreenMode) {
            int viewW, viewH;
            GetViewWorldSize(fInst, out viewW, out viewH);
            SetCameraPixels(fInst, ux * 22f + subX - viewW * 0.5f + 11f, uy * 16f + subY - viewH * 0.5f + 8f);
            TriggerCameraPresentation(fInst);
        }
        string uName = _tooltips.GetUnitName(fInst, unitId);
        bool isTrain = ArmyVisuals.IsUnitInTraining(fInst, unitId);
        bool isArmy = ArmyVisuals.IsTrainedArmySoldier(fInst, unitId);
        bool isIdle = IsIdleCheckForBeacon(fInst, unitId);
        string tag;
        if (isTrain) tag = "TRAINING";
        else if (isArmy && isIdle) tag = "ARMY • IDLE";
        else if (isArmy) tag = "ARMY";
        else if (isIdle) tag = "IDLE";
        else tag = "";
        _focusBeaconLabel = string.IsNullOrEmpty(tag) ? uName : (uName + "  •  " + tag);
        _focusBeaconStartMs = JRuntime.CurrentTimeMillis();
        _focusBeaconUntilMs = _focusBeaconStartMs + FocusBeaconDurationMs;
        _focusBeaconUnitId = unitId;
        _uiChromeDirty = true;
        _viewDirty = true;
    }

    private static bool IsIdleCheckForBeacon(f fInst, int u) {
        return PrehistoricHudMenu.IsVillagerIdle(fInst, u);
    }

    private void ApplyHealCheat(f fInst) {
        if (fInst == null || fInst.f_e__Arr_B == null) return;
        sbyte[] fe = fInst.f_e__Arr_B;
        int healedUnits = 0, healedBlds = 0;
        for (int u = 1; u <= 50; u++) {
            if (fe[1919 + u] > 0 && fe[6767 + u] > 0) {
                fe[1919 + u] = fe[6767 + u];
                healedUnits++;
            }
        }
        for (int b = 1; b <= 30; b++) {
            if (fe[8505 + b] > 0 && fe[8566 + b] > 0) {
                fe[8505 + b] = fe[8566 + b];
                healedBlds++;
            }
        }
        ShowToast(string.Format("Cheat Activated: Healed {0} Tribe Units & {1} Buildings to 100% HP!", healedUnits, healedBlds));
    }

    private void ToggleFullscreen() {
        if (!_isFullscreen) {
            _prevWinState = WindowState;
            _prevBorderStyle = FormBorderStyle;
            _prevBounds = Bounds;
            WindowState = FormWindowState.Normal;
            FormBorderStyle = FormBorderStyle.None;
            Bounds = Screen.FromControl(this).Bounds;
            _isFullscreen = true;
            ShowToast("4K Fullscreen Mode (Press F11 or Alt+Enter to exit)");
        } else {
            FormBorderStyle = _prevBorderStyle;
            WindowState = _prevWinState;
            Bounds = _prevBounds;
            _isFullscreen = false;
            ShowToast("Windowed Mode");
        }
        _uiChromeDirty = true;
    }

    // Must be called on game thread
    private void SetGameCursorToWorldTile(f fInst, int targetX, int targetY, bool forceClassicRedraw) {
        if (fInst == null) return;
        int mapW = GetWorldTileWidth(fInst);
        int mapH = GetWorldTileHeight(fInst);
        targetX = Math.Max(0, Math.Min(mapW - 1, targetX));
        targetY = Math.Max(0, Math.Min(mapH - 1, targetY));

        int curX = fInst.f_I__B + fInst.f_y__B;
        int curY = fInst.f_K__B + fInst.f_A__B;
        if (curX == targetX && curY == targetY && !forceClassicRedraw) {
            SyncBuildingPlacementState(fInst);
            return;
        }

        int o = Math.Max(1, (int)fInst.f_O__B);
        int p = Math.Max(1, (int)fInst.f_P__B);
        int newI = Math.Max(0, Math.Min(Math.Max(0, mapW - o), targetX - o / 2));
        int newK = Math.Max(0, Math.Min(Math.Max(0, mapH - p), targetY - p / 2));
        bool camChanged = (fInst.f_I__B != newI || fInst.f_K__B != newK);
        fInst.f_I__B = (sbyte)newI;
        fInst.f_K__B = (sbyte)newK;
        fInst.f_y__B = (sbyte)(targetX - newI);
        fInst.f_A__B = (sbyte)(targetY - newK);
        if (camChanged || forceClassicRedraw) {
            fInst.f_A__Z = 1;
        }
        _lastWorldCurX = targetX;
        _lastWorldCurY = targetY;

        SyncBuildingPlacementState(fInst);
    }

    private void PanCameraToMinimapPoint(f fInst, int vx, int vy) {
        if (fInst == null) return;
        int mapW = GetWorldTileWidth(fInst);
        int mapH = GetWorldTileHeight(fInst);
        int viewW, viewH;
        GetViewWorldSize(fInst, out viewW, out viewH);
        Rectangle r = _minimapRect;
        float worldPxX = ((vx - r.X) * mapW * 22f) / Math.Max(1, r.Width);
        float worldPxY = ((vy - r.Y) * mapH * 16f) / Math.Max(1, r.Height);
        SetCameraPixels(fInst, worldPxX - viewW / 2f, worldPxY - viewH / 2f);
        TriggerCameraPresentation(fInst);
    }

    private int _lastHoveredMenuQ = -1;
    private int _lastHoveredMenuRow = -1;

    private bool TryHitTestMenuRow(f fInst, int lx, int vy, out int rowIdx) {
        rowIdx = -1;
        if (fInst == null || fInst.f_v__B == 1) return false;
        int q = (int)fInst.f_Q__B;
        if (q == 17) return false; // Cutscene
        if (fInst._menuHitQ != q || fInst._menuHitCount <= 0 || fInst._menuHitRowH <= 0) return false;

        // Exclude scrolling text pages (e.g. Help/About/Story text where Up/Down scrolls f_y__I)
        if (fInst.f_a__Arr_S != null && fInst.f_a__Arr_S.Length > 153 && fInst.f_a__Arr_B != null) {
            int scrollFlagIdx = fInst.f_a__Arr_S[153] + 174 + q;
            if (scrollFlagIdx >= 0 && scrollFlagIdx < fInst.f_a__Arr_B.Length && fInst.f_a__Arr_B[scrollFlagIdx] == 1) {
                return false;
            }
        }

        int cx = fInst._menuHitCenterX;
        int topY = fInst._menuHitTopY;
        int rowH = fInst._menuHitRowH;
        int count = fInst._menuHitCount;
        if (lx < cx - 88 || lx > cx + 88) return false;
        if (vy < topY - 2 || vy >= topY + count * rowH + 2) return false;

        int idx = Math.Max(0, Math.Min(count - 1, (vy - topY) / rowH));
        // Menu 12 (Options/Settings): even rows are section headings, odd rows are selectable settings
        if (q == 12) {
            if ((idx & 1) == 0) {
                if (idx + 1 < count) idx++;
                else return false;
            }
        } else if (q == 13 && idx == 0) {
            // Menu 13 skips row 0 in m_aB____V / m_aC____V
            return false;
        }
        rowIdx = idx;
        return true;
    }

    private void UpdateMouseCursorVisibility(Point clientPt, f fInst) {
        Cursor mapHand = _gameHandCursor ?? Cursors.Hand;
        Cursor desired = mapHand;
        if (!Focused) {
            desired = Cursors.Default;
        } else if (_isRightPanning) {
            desired = Cursors.SizeAll;
        } else if (_showHelpOverlay || _hoveredBtnId != null) {
            desired = mapHand;
        } else if (_hudMenu != null && ((_widescreenMode && fInst != null && fInst.f_v__B == 1) || _hudMenu.Mode == HudMenuMode.SaveSlots) && _hudMenu.ContainsPoint(clientPt)) {
            desired = mapHand;
        } else if (fInst != null && fInst.f_v__B == 1) {
            int vx, vy;
            if (ClientToVirtual(clientPt, out vx, out vy)) {
                int hudX = _widescreenMode ? (WideW - ClassicW) / 2 : 0;
                int topH, botH;
                ComputeActiveHudBands(fInst, out topH, out botH);
                bool bottomUnit = HasBottomUnitPanel(fInst);
                bool overTopHud = (!bottomUnit && topH > 0 && vx >= hudX && vx < hudX + ClassicW && vy < topH);
                bool overUnitPanel = (bottomUnit && GetUnitPanelVirtualRect(fInst, 50).Contains(vx, vy));
                bool overBotHud = (!_widescreenMode && botH > 0 && vx >= hudX && vx < hudX + ClassicW && vy >= ClassicH - botH);
                bool overMinimap = _widescreenMode && _minimapRect.Contains(vx, vy);
                bool actionStripOpen = (!_widescreenMode && (fInst.f_w__B == 2 || fInst.f_w__B == 4));
                if (overMinimap || overTopHud || overUnitPanel || overBotHud || actionStripOpen) desired = mapHand;
                else desired = ResolveContextualMapCursor(fInst);
            }
        }
        if (_currentAppliedCursor != desired) {
            _currentAppliedCursor = desired;
            Cursor = desired;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e) {
        base.OnMouseMove(e);
        _mouseInsideWindow = true;
        _lastMouseClient = e.Location;
        if (_controllerConnected) {
            _controllerPointerClient = e.Location;
            _controllerPointerInitialized = true;
        }

        // Floating prehistoric toolbar hover (exact rect hit-test — never steals top screen edge!)
        string hov = null;
        foreach (var btn in _toolbarButtons) {
            if (btn.Rect.Contains(e.Location)) { hov = btn.Id; break; }
        }
        if (hov != _hoveredBtnId) {
            _hoveredBtnId = hov;
            _uiChromeDirty = true;
        }
        f fInst = _midlet != null ? _midlet.f_a__Lf_ : null;
        bool hudActive = (_hudMenu != null && ((_widescreenMode && fInst != null && fInst.f_v__B == 1) || _hudMenu.Mode == HudMenuMode.SaveSlots));
        if (hudActive) {
            if (_hudMenu.IsDraggingZoomBar) {
                _hudMenu.HandleZoomBarDrag(e.Location);
                _hudMenu.UpdateHover(e.Location);
                _uiChromeDirty = true;
                UpdateMouseCursorVisibility(e.Location, fInst);
                return;
            }
            if (_hudMenu.UpdateHover(e.Location)) _uiChromeDirty = true;
        }
        UpdateMouseCursorVisibility(e.Location, fInst);
        if (hov != null) {
            if (_hoveredEdgeArrowX != 0 || _hoveredEdgeArrowY != 0) {
                _hoveredEdgeArrowX = 0; _hoveredEdgeArrowY = 0; _uiChromeDirty = true;
            }
            return;
        }
        if (fInst == null) return;
        if (hudActive && _hudMenu.ContainsPoint(e.Location)) {
            if (_hoveredEdgeArrowX != 0 || _hoveredEdgeArrowY != 0) {
                _hoveredEdgeArrowX = 0; _hoveredEdgeArrowY = 0; _uiChromeDirty = true;
            }
            return;
        }

        if (_widescreenMode && fInst.f_v__B == 1 && !_showHelpOverlay && !_isRightPanning && !_isDraggingMinimap) {
            int ahx, ahy;
            HitTestEdgeArrow(e.Location, out ahx, out ahy);
            if (ahx != _hoveredEdgeArrowX || ahy != _hoveredEdgeArrowY) {
                _hoveredEdgeArrowX = ahx;
                _hoveredEdgeArrowY = ahy;
                _uiChromeDirty = true;
            }
        } else if (_hoveredEdgeArrowX != 0 || _hoveredEdgeArrowY != 0) {
            _hoveredEdgeArrowX = 0;
            _hoveredEdgeArrowY = 0;
            _uiChromeDirty = true;
        }

        int vx, vy;
        if (!ClientToVirtual(e.Location, out vx, out vy)) return;

        // Direct hover-to-highlight on Main Menu, Pause Menu, Options, and all list menus
        if (fInst.f_v__B != 1) {
            if (_wideOverlay != null && _wideOverlay.IsActive) {
                if (_wideOverlay.UpdateHover(e.Location)) _uiChromeDirty = true;
                return;
            }
            int hudX = _widescreenMode ? (WideW - ClassicW) / 2 : 0;
            int lx = vx - hudX;
            int hovRow;
            if (TryHitTestMenuRow(fInst, lx, vy, out hovRow) && IsSelectableMenuRow((int)fInst.f_Q__B, hovRow)) {
                int curQ = (int)fInst.f_Q__B;
                if (curQ != _lastHoveredMenuQ || hovRow != _lastHoveredMenuRow || fInst.f_Z__I != hovRow) {
                    _lastHoveredMenuQ = curQ;
                    _lastHoveredMenuRow = hovRow;
                    int targetQ = curQ, targetRow = hovRow;
                    EnqueueGameAction(fi => {
                        if (fi != null && fi.f_v__B != 1 && (int)fi.f_Q__B == targetQ && targetRow >= 0 && targetRow < fi.f_ab__I) {
                            fi.f_Z__I = targetRow;
                        }
                    });
                }
            } else {
                _lastHoveredMenuRow = -1;
            }
            return;
        }

        if (_isDraggingMinimap && fInst.f_v__B == 1) {
            PanCameraToMinimapPoint(fInst, vx, vy);
            return;
        }

        if (_isLeftDragging && fInst.f_v__B == 1 && (fInst.f_w__B != 3 || fInst.f_s__I < 0)) {
            if (Math.Abs(e.X - _dragStartClient.X) + Math.Abs(e.Y - _dragStartClient.Y) >= (int)(8 * _dpiScale)) {
                _isBoxSelecting = true;
                _uiChromeDirty = true;
                return;
            }
        }

        if (_isRightPanning && fInst.f_v__B == 1) {
            Rectangle vp = GetViewportRect(_frontW, _frontH);
            float z = GetEffectiveZoom(fInst);
            float scaleX = ((float)vp.Width / Math.Max(1, _frontW)) * z;
            float scaleY = ((float)vp.Height / Math.Max(1, _frontH)) * z;
            float targetPxX = _panStartCamPxX + (_panStartMouse.X - e.X) / Math.Max(0.1f, scaleX);
            float targetPxY = _panStartCamPxY + (_panStartMouse.Y - e.Y) / Math.Max(0.1f, scaleY);
            float oldX = _camPxX, oldY = _camPxY;
            SetCameraPixels(fInst, targetPxX, targetPxY);
            if (Math.Abs(_camPxX - oldX) >= 0.5f || Math.Abs(_camPxY - oldY) >= 0.5f) {
                TriggerCameraPresentation(fInst);
            }
            return;
        }

        if (fInst.f_v__B == 1) {
            if (ComputeSelectedUnitCount(fInst) > 0) {
                _uiChromeDirty = true;
            }
            int tx, ty;
            VirtualToWorldTile(fInst, vx, vy, out tx, out ty);

            if (tx != _hoverTileX || ty != _hoverTileY) {
                _hoverTileX = tx;
                _hoverTileY = ty;
                _uiChromeDirty = true;
                UpdateMouseCursorVisibility(e.Location, fInst);

                int hudX = _widescreenMode ? (WideW - ClassicW) / 2 : 0;
                bool overBottomHud = (!_widescreenMode && vx >= hudX && vx < hudX + ClassicW && vy >= ClassicH - fInst.f_ba__I);
                bool overTopHud = false;
                if (HasBottomUnitPanel(fInst)) {
                    overTopHud = GetUnitPanelVirtualRect(fInst, 50).Contains(vx, vy);
                } else if (fInst.f_a__Arr_Z != null && vx >= hudX && vx < hudX + ClassicW) {
                    int topH = IsNonRtsMission(fInst) ? 0
                        : (fInst.f_a__Arr_Z[4] != 0 ? 52 : (fInst.f_a__Arr_Z[8] != 0 ? 26 : (fInst.f_a__Arr_Z[0] != 0 ? 22 : 0)));
                    overTopHud = vy < topH;
                }
                bool overMinimap = _widescreenMode && _minimapRect.Contains(vx, vy);
                if (!overBottomHud && !overTopHud && !overMinimap && fInst.f_w__B == 3) {
                    // Keep the building placement preview anchored to the pointer.
                    _hoverTargetX = tx;
                    _hoverTargetY = ty;
                    _hoverDirty = true;
                    _viewDirty = true;
                }
            }
        }
    }

    protected override void OnMouseDown(MouseEventArgs e) {
        base.OnMouseDown(e);
        ClearTooltip();
        if (_showHelpOverlay) {
            _showHelpOverlay = false;
            _uiChromeDirty = true;
            return;
        }

        // 1. Floating prehistoric toolbar click (exact button rect)
        if (e.Button == MouseButtons.Left) {
            foreach (var btn in _toolbarButtons) {
                if (btn.Rect.Contains(e.Location)) {
                    ExecuteToolbarAction(btn.Id);
                    return;
                }
            }
        }

        f fInst = _midlet != null ? _midlet.f_a__Lf_ : null;
        if (fInst == null) return;

        int vx, vy;
        if (!ClientToVirtual(e.Location, out vx, out vy)) return;

        // 2. Right / Middle mouse button: quick-save right-click opens 10 slots, close/back open HUD menu, smooth 1:1 pixel camera pan in gameplay, or quick-click Cancel/Back
        if (e.Button == MouseButtons.Right || e.Button == MouseButtons.Middle) {
            if (e.Button == MouseButtons.Right && _widescreenMode && _hudMenu != null && fInst.f_v__B == 1 &&
                _hudMenu.HandleRightClickOnQuickSave(e.Location)) {
                _uiChromeDirty = true;
                return;
            }
            if (e.Button == MouseButtons.Right && _hudMenu != null &&
                _hudMenu.IsMenuOpen && _hudMenu.ContainsPoint(e.Location)) {
                if (_hudMenu.HandleRightClickOrEscape(fInst, EnqueueGameAction, EnqueueKeyTap)) {
                    _uiChromeDirty = true;
                    return;
                }
            }
            if (fInst.f_v__B == 1) {
                if (e.Button == MouseButtons.Right && _rallyPlacementBldSlot > 0) {
                    _rallyPlacementBldSlot = 0;
                    _uiChromeDirty = true;
                    ShowToast("Rally Point placement cancelled", 1.8);
                    return;
                }
                if (_hudMenu != null && _hudMenu.IsZoomScrollFocused) {
                    _hudMenu.ClearZoomScrollFocus();
                    _uiChromeDirty = true;
                }
                _isRightPanning = true;
                _panStartMouse = e.Location;
                _panStartCamPxX = _camPxX;
                _panStartCamPxY = _camPxY;
            } else if (_wideOverlay != null && _wideOverlay.IsActive) {
                if (_wideOverlay.HandleRightClickOrEscape()) {
                    _uiChromeDirty = true;
                }
            } else {
                EnqueueKeyTap(-7);
            }
            return;
        }

        if (e.Button != MouseButtons.Left) return;

        int hudX = _widescreenMode ? (WideW - ClassicW) / 2 : 0;

        // 3. Menu / Cutscene Mode (f.v_B != 1)
        if (fInst.f_v__B != 1) {
            if (_hudMenu != null && _hudMenu.Mode == HudMenuMode.SaveSlots) {
                if (_hudMenu.HandleLeftClick(e.Location, fInst, EnqueueGameAction, EnqueueKeyTap, msg => ShowToast(msg), () => { _allowAutoSnapUntilMs = JRuntime.CurrentTimeMillis() + 500; })) {
                    _uiChromeDirty = true;
                    return;
                }
            }
            if (_wideOverlay != null && _wideOverlay.IsActive) {
                if (_wideOverlay.HandleLeftClick(e.Location, fInst, EnqueueKeyTap)) {
                    _uiChromeDirty = true;
                    return;
                }
            }
            int lx = vx - hudX;
            if (vy >= 285) {
                if (lx >= 0 && lx < 75) { EnqueueKeyTap(-6); return; }
                if (lx >= ClassicW - 75 && lx <= ClassicW) { EnqueueKeyTap(-7); return; }
            }
            int clickedRow;
            if (TryHitTestMenuRow(fInst, lx, vy, out clickedRow)) {
                int targetQ = (int)fInst.f_Q__B;
                int targetRow = clickedRow;
                if (!IsSelectableMenuRow(targetQ, targetRow)) {
                    return;
                }
                _lastHoveredMenuQ = targetQ;
                _lastHoveredMenuRow = targetRow;
                if (_widescreenMode && _wideOverlay != null && IsNewGameMenuItem(fInst, targetQ, targetRow) &&
                    (fInst.f_q__B >= 7 || fInst.f_s__B <= -1)) {
                    _wideOverlay.OpenManualSlotPicker(fInst.f_q__B >= 7);
                    _uiChromeDirty = true;
                    return;
                }
                EnqueueGameAction(fi => {
                    if (fi != null && fi.f_v__B != 1 && (int)fi.f_Q__B == targetQ && targetRow >= 0 && targetRow < fi.f_ab__I) {
                        fi.f_Z__I = targetRow;
                    }
                });
                EnqueueKeyTap(53);
                return;
            }
            // If an active list menu is open and the user clicked outside its items, don't accidentally fire!
            if (fInst._menuHitQ == (int)fInst.f_Q__B && fInst._menuHitCount > 0 && fInst.f_Q__B != 17) {
                return;
            }
            EnqueueKeyTap(53);
            return;
        }

        // 4. Active RTS Gameplay Mode (f.v_B == 1)
        // 4a-pre. Modern Widescreen Bottom-Left Tribe Actions / Build / Villagers / Bottom-Right Menu Medallion
        if (_widescreenMode && _hudMenu != null) {
            if (_hudMenu.HandleLeftClick(e.Location, fInst, EnqueueGameAction, EnqueueKeyTap, msg => ShowToast(msg), () => { _allowAutoSnapUntilMs = JRuntime.CurrentTimeMillis() + 500; })) {
                _uiChromeDirty = true;
                return;
            }
            if (_hudMenu.IsZoomScrollFocused) {
                _hudMenu.ClearZoomScrollFocus();
                _uiChromeDirty = true;
            }
        }

        // 4a. Top-Right Interactive Minimap click
        if (_widescreenMode && _minimapRect.Contains(vx, vy)) {
            _isDraggingMinimap = true;
            PanCameraToMinimapPoint(fInst, vx, vy);
            return;
        }

        // 4a-edge. 4-Edge Camera Scroll Arrows click/hold-to-pan
        if (_widescreenMode && !_showHelpOverlay) {
            int arrowDx, arrowDy;
            if (HitTestEdgeArrow(e.Location, out arrowDx, out arrowDy)) {
                _pressedEdgeArrowX = arrowDx;
                _pressedEdgeArrowY = arrowDy;
                float panScale = 1.0f / Math.Max(0.5f, GetEffectiveZoom(fInst));
                SetCameraPixels(fInst, _camPxX + arrowDx * 56f * panScale, _camPxY + arrowDy * 56f * panScale);
                TriggerCameraPresentation(fInst);
                _uiChromeDirty = true;
                return;
            }
        }

        // 4a-post. Absorb left-clicks on the bottom-docked Character Detail Panel
        if (HasBottomUnitPanel(fInst) && GetUnitPanelVirtualRect(fInst, 50).Contains(vx, vy)) {
            return;
        }

        // 4b. Classic 240p Bottom HUD Bar / Build & Action Strip click (superseded by PrehistoricHudMenu in Widescreen)
        int botH = fInst.f_ba__I;
        if (!_widescreenMode && vx >= hudX && vx < hudX + ClassicW && vy >= ClassicH - botH) {
            int lx = vx - hudX;
            if (vy >= 292 && lx < 34) {
                EnqueueKeyTap(-6);
                return;
            }
            if (vy >= 292 && lx >= ClassicW - 34) {
                EnqueueKeyTap(-7);
                return;
            }
            if (fInst.f_w__B == 2 || fInst.f_w__B == 4) {
                int clickLx = lx;
                EnqueueGameAction(fi => {
                    int visCount = Math.Max(1, fi.f_aW__I);
                    int totalCount = Math.Max(1, (int)fi.f_ar__B);
                    int slotW = f.f_aV__I > 8 ? f.f_aV__I : 34;
                    int startX = fi.f_aY__I > 0 ? fi.f_aY__I : 34;
                    if (clickLx < startX) {
                        fi.m_keyPressed___I_V(-6);
                        fi.m_keyReleased___I_V(-6);
                        return;
                    }
                    if (clickLx >= ClassicW - 34) {
                        fi.m_keyPressed___I_V(-7);
                        fi.m_keyReleased___I_V(-7);
                        return;
                    }
                    int slot = (clickLx - startX) / slotW;
                    slot = Math.Max(0, Math.Min(visCount - 1, slot));
                    int targetIdx = fi.f_aX__I + slot;
                    if (targetIdx >= totalCount) targetIdx = totalCount - 1;
                    if (targetIdx < 0) targetIdx = 0;

                    if (fi.f_as__B == targetIdx) {
                        fi.m_keyPressed___I_V(53);
                        fi.m_keyReleased___I_V(53);
                    } else {
                        fi.f_as__B = (sbyte)targetIdx;
                        fi.f_V__Z = 0;
                        fi.m_ai____V();
                        _viewDirty = true;
                    }
                });
                return;
            }
            if (vy >= 292) {
                if (lx >= 90 && lx < 120) { EnqueueKeyTap(55); return; }
                if (lx >= 120 && lx < 152) { EnqueueKeyTap(57); return; }
                if (lx >= 162 && lx < 204) { EnqueueKeyTap(51); return; }
            }
            EnqueueKeyTap(53);
            return;
        }

        // 4c. Map Tile Left-Click / Building Placement / Drag Selection
        int tileX, tileY;
        VirtualToWorldTile(fInst, vx, vy, out tileX, out tileY);

        if (_rallyPlacementBldSlot > 0) {
            int rSlot = _rallyPlacementBldSlot;
            int rtx = tileX, rty = tileY;
            _rallyPlacementBldSlot = 0;
            EnqueueGameAction(fi => {
                if (fi == null || fi.f_v__B != 1) return;
                ArmyVisuals.SetTrainingRallyPoint(rSlot, rtx, rty);
                _viewDirty = true;
                _uiChromeDirty = true;
                ShowToast(string.Format("Training Rally Point set at ({0}, {1})!", rtx, rty), 2.8);
            });
            _uiChromeDirty = true;
            return;
        }

        if (fInst.f_w__B == 3 && fInst.f_s__I >= 0) {
            int clickX = tileX, clickY = tileY;
            EnqueueGameAction(fi => {
                SetGameCursorToWorldTile(fi, clickX, clickY, true);
                if (fi.f_w__B == 3 && fi.f_s__I > 3 && fi.f_r__Z == 0) {
                    ShowToast("Blocked! Move building to clear, explored flat ground (Right-Click to cancel)", 2.5);
                }
            });
            EnqueueKeyTap(53);
            if (_widescreenMode) {
                EnqueueGameAction(fi => {
                    // Once placement or building-ability targeting finishes (f_w__B left 3),
                    // dismiss any lingering building strip cleanly so it never pops back up stuck!
                    if (fi.f_v__B == 1 && (fi.f_w__B == 2 || (fi.f_w__B == 4 && fi.f_Y__I != 3))) {
                        PrehistoricHudMenu.DismissBuildingSelection(fi);
                    }
                });
            }
            return;
        }

        _hoverTargetX = tileX;
        _hoverTargetY = tileY;
        _hoverDirty = true;
        _isLeftDragging = true;
        _isBoxSelecting = false;
        _dragStartClient = e.Location;
        _dragStartTileX = tileX;
        _dragStartTileY = tileY;
    }

    protected override void OnMouseUp(MouseEventArgs e) {
        base.OnMouseUp(e);
        f fInst = _midlet != null ? _midlet.f_a__Lf_ : null;

        if (_hudMenu != null && _hudMenu.EndZoomBarDrag()) {
            _uiChromeDirty = true;
            return;
        }

        if (_isDraggingMinimap) {
            _isDraggingMinimap = false;
            return;
        }

        if (_pressedEdgeArrowX != 0 || _pressedEdgeArrowY != 0) {
            _pressedEdgeArrowX = 0;
            _pressedEdgeArrowY = 0;
            _uiChromeDirty = true;
            return;
        }

        if (_isRightPanning) {
            _isRightPanning = false;
            int dist = Math.Abs(e.X - _panStartMouse.X) + Math.Abs(e.Y - _panStartMouse.Y);
            if (dist < 6 && fInst != null) {
                if (_widescreenMode && _hudMenu != null && _hudMenu.IsMenuOpen) {
                    if (_hudMenu.HandleRightClickOrEscape(fInst, EnqueueGameAction, EnqueueKeyTap)) {
                        _uiChromeDirty = true;
                        return;
                    }
                }
                if (_widescreenMode && fInst.f_v__B == 1 && (fInst.f_w__B == 2 || fInst.f_w__B == 3 || fInst.f_w__B == 4)) {
                    if (_hudMenu != null) _hudMenu.MarkBuildingDismissPending(fInst);
                    EnqueueGameAction(fi => {
                        if (fi.f_w__B == 3) fi.m_l___I_V(-1);
                        PrehistoricHudMenu.DismissBuildingSelection(fi);
                    });
                    _uiChromeDirty = true;
                    return;
                }
                EnqueueKeyTap(-7);
            }
            return;
        }

        if (_isLeftDragging && e.Button == MouseButtons.Left) {
            bool wasBox = _isBoxSelecting;
            _isLeftDragging = false;
            _isBoxSelecting = false;
            _uiChromeDirty = true;
            if (fInst == null || fInst.f_v__B != 1) return;

            int vx1, vy1;
            ClientToVirtual(e.Location, out vx1, out vy1);
            int mapW = GetWorldTileWidth(fInst);
            int mapH = GetWorldTileHeight(fInst);
            int tileX, tileY;
            VirtualToWorldTile(fInst, vx1, vy1, out tileX, out tileY);

            if (fInst.f_w__B == 3 && fInst.f_s__I < 0) {
                if (wasBox) {
                    int vx0, vy0;
                    ClientToVirtual(_dragStartClient, out vx0, out vy0);
                    int minVx = Math.Min(vx0, vx1), maxVx = Math.Max(vx0, vx1);
                    int minVy = Math.Min(vy0, vy1), maxVy = Math.Max(vy0, vy1);
                    int minTx, maxTx, minTy, maxTy;
                    VirtualToWorldTile(fInst, minVx, minVy, out minTx, out minTy);
                    VirtualToWorldTile(fInst, maxVx, maxVy + 8, out maxTx, out maxTy);

                    EnqueueGameAction(fi => {
                        if (fi == null || fi.f_v__B != 1 || fi.f_w__B != 3 || fi.f_s__I >= 0 || fi.f_e__Arr_B == null) return;
                        int wCode = (-fi.f_s__I) - 1;
                        int storeSlot = fi.f_q__I;
                        sbyte[] fe = fi.f_e__Arr_B;
                        var units = new List<int>();
                        for (int u = 1; u <= 50; u++) {
                            if ((fe[1919 + u] & 0xFF) <= 0 || (fe[1414 + u] & 0xFF) < 12) continue;
                            if (!ArmyVisuals.IsUnitOutsideOnMap(fi, u)) continue;
                            int ux = fe[0 + u] & 0xFF;
                            int uy = fe[101 + u] & 0xFF;
                            if (ux >= minTx - 1 && ux <= maxTx + 1 && uy >= minTy - 1 && uy <= maxTy + 1) {
                                units.Add(u);
                            }
                        }
                        if (units.Count > 0) {
                            string msg = ArmyVisuals.AssignWeaponToVillagers(fi, storeSlot, wCode, units, wc => _tooltips.GetShortString(12 + wc, "WEAPON"));
                            fi.m_l___I_V(-1);
                            PrehistoricHudMenu.DismissBuildingSelection(fi);
                            ShowToast(msg, 3.8);
                        } else {
                            ShowToast("No villagers inside selection box — drag over villagers or Right-Click to cancel", 2.5);
                        }
                        _viewDirty = true;
                    });
                } else {
                    int targetX = tileX, targetY = tileY;
                    EnqueueGameAction(fi => {
                        if (fi == null || fi.f_v__B != 1 || fi.f_w__B != 3 || fi.f_s__I >= 0 || fi.f_e__Arr_B == null) return;
                        int wCode = (-fi.f_s__I) - 1;
                        int storeSlot = fi.f_q__I;
                        sbyte[] fe = fi.f_e__Arr_B;
                        int pickedU = -1;
                        int bestD = int.MaxValue;
                        if (fi.f_c__Arr_Arr_B != null && targetY >= 0 && targetY < fi.f_c__Arr_Arr_B.Length) {
                            sbyte[] row = fi.f_c__Arr_Arr_B[targetY] as sbyte[];
                            if (row != null && targetX >= 0 && targetX < row.Length) {
                                int objU = row[targetX] & 0xFF;
                                if (objU >= 1 && objU <= 50 && (fe[1919 + objU] & 0xFF) > 0 && (fe[1414 + objU] & 0xFF) >= 12) {
                                    pickedU = objU;
                                }
                            }
                        }
                        if (pickedU <= 0) {
                            for (int u = 1; u <= 50; u++) {
                                if ((fe[1919 + u] & 0xFF) <= 0 || (fe[1414 + u] & 0xFF) < 12) continue;
                                int ux = fe[0 + u] & 0xFF;
                                int uy = fe[101 + u] & 0xFF;
                                int d = Math.Max(Math.Abs(ux - targetX), Math.Abs(uy - targetY));
                                if (d <= 1 && (pickedU <= 0 || d < bestD || (d == bestD && ArmyVisuals.IsUnitOutsideOnMap(fi, u)))) {
                                    pickedU = u;
                                    bestD = d;
                                }
                            }
                        }
                        if (pickedU > 0) {
                            var units = new List<int>();
                            units.Add(pickedU);
                            string msg = ArmyVisuals.AssignWeaponToVillagers(fi, storeSlot, wCode, units, wc => _tooltips.GetShortString(12 + wc, "WEAPON"));
                            fi.m_l___I_V(-1);
                            PrehistoricHudMenu.DismissBuildingSelection(fi);
                            ShowToast(msg, 3.8);
                        } else {
                            SetGameCursorToWorldTile(fi, targetX, targetY, true);
                            ShowToast("Click a villager or drag-box multiple villagers (Right-Click to cancel)", 2.5);
                        }
                        _viewDirty = true;
                    });
                }
                return;
            }

            if (wasBox && fInst.f_w__B != 3) {
                int vx0, vy0;
                ClientToVirtual(_dragStartClient, out vx0, out vy0);
                int minVx = Math.Min(vx0, vx1), maxVx = Math.Max(vx0, vx1);
                int minVy = Math.Min(vy0, vy1), maxVy = Math.Max(vy0, vy1);

                // Compute generous tile bounds using exact sub-tile pixel camera coordinates!
                int minTx, maxTx, minTy, maxTy;
                VirtualToWorldTile(fInst, minVx, minVy, out minTx, out minTy);
                VirtualToWorldTile(fInst, maxVx, maxVy + 8, out maxTx, out maxTy);

                EnqueueGameAction(fi => {
                    // Clear previous unit/building/group selection cleanly, then invoke official box-select method m_aF____V()
                    fi.m_a___ZZZZ_V(1, 1, 0, 0);
                    fi.f_B__I = minTx - 1;
                    fi.f_C__I = minTy - 1;
                    fi.f_D__I = (maxTx - minTx) + 1;
                    fi.f_E__I = (maxTy - minTy) + 1;
                    fi.m_aF____V();
                    _viewDirty = true;

                    if (fi.f_F__B == 4 && fi.f_M__I > 1) {
                        fi.f_k__B = 0;
                        fi.f_l__B = 0;
                        ShowToast(IsNonRtsMission(fi)
                            ? string.Format("Selected {0} Units  •  Left-Click anywhere to move or attack", fi.f_M__I)
                            : string.Format("Selected {0} Villagers  •  Left-Click anywhere to gather, build, or attack!", fi.f_M__I), 3.0);
                    } else if (fi.f_a__Arr_Z != null && fi.f_a__Arr_Z[4] != 0) {
                        ShowToast(IsNonRtsMission(fi)
                            ? "Selected 1 Unit  •  Left-Click anywhere to move or attack"
                            : "Selected 1 Villager  •  Left-Click anywhere to give an order", 2.0);
                    }
                });
                return;
            }

            DateTime now = DateTime.UtcNow;
            int clickX = tileX, clickY = tileY;

            int dblUnit = 0;
            if (fInst.f_w__B != 3 && !IsNonRtsMission(fInst) && fInst.f_e__Arr_B != null && fInst.f_c__Arr_Arr_B != null) {
                if (clickY >= 0 && clickY < fInst.f_c__Arr_Arr_B.Length) {
                    sbyte[] rowD = fInst.f_c__Arr_Arr_B[clickY] as sbyte[];
                    if (rowD != null && clickX >= 0 && clickX < rowD.Length && rowD[clickX] >= 1 && rowD[clickX] <= 50) {
                        int cand = rowD[clickX] & 0xFF;
                        if ((fInst.f_e__Arr_B[1919 + cand] & 0xFF) > 0 && (fInst.f_e__Arr_B[1414 + cand] & 0xFF) >= 12) dblUnit = cand;
                    }
                }
                if (dblUnit == 0) {
                    for (int u = 1; u <= 50; u++) {
                        if ((fInst.f_e__Arr_B[1919 + u] & 0xFF) <= 0 || (fInst.f_e__Arr_B[1414 + u] & 0xFF) < 12) continue;
                        int ux = fInst.f_e__Arr_B[0 + u] & 0xFF;
                        int uy = fInst.f_e__Arr_B[101 + u] & 0xFF;
                        if (ux == clickX && uy == clickY) { dblUnit = u; break; }
                    }
                }
                if (dblUnit == 0 && _lastClickUnitId >= 1 && _lastClickUnitId <= 50 &&
                    (fInst.f_e__Arr_B[1919 + _lastClickUnitId] & 0xFF) > 0 &&
                    (fInst.f_e__Arr_B[1414 + _lastClickUnitId] & 0xFF) >= 12) {
                    int lux = fInst.f_e__Arr_B[0 + _lastClickUnitId] & 0xFF;
                    int luy = fInst.f_e__Arr_B[101 + _lastClickUnitId] & 0xFF;
                    if (Math.Abs(lux - clickX) <= 1 && Math.Abs(luy - clickY) <= 1) {
                        dblUnit = _lastClickUnitId;
                    }
                }
            }

            int dblMs = Math.Max(450, SystemInformation.DoubleClickTime);
            bool isDouble = (now - _lastLeftClickTime).TotalMilliseconds <= dblMs &&
                ((dblUnit > 0 && dblUnit == _lastClickUnitId) ||
                 (Math.Abs(tileX - _lastClickTileX) <= 1 && Math.Abs(tileY - _lastClickTileY) <= 1));
            _lastLeftClickTime = now;
            _lastClickTileX = tileX;
            _lastClickTileY = tileY;
            _lastClickUnitId = dblUnit;

            // QoL Feature 1: Double-Click Unit/Worker to Select All Same-Role
            if (isDouble && dblUnit > 0 && fInst.f_w__B != 3 && !IsNonRtsMission(fInst) && fInst.f_e__Arr_B != null && fInst.f_c__Arr_Arr_B != null) {
                int minVisTx, minVisTy, maxVisTx, maxVisTy;
                VirtualToWorldTile(fInst, 0, 0, out minVisTx, out minVisTy);
                VirtualToWorldTile(fInst, WideW - 1, WideH - 1, out maxVisTx, out maxVisTy);
                int targetU = dblUnit;
                EnqueueGameAction(fi => {
                    if (fi == null || fi.f_v__B != 1 || fi.f_e__Arr_B == null) return;
                    string roleLabel;
                    List<int> sameRole = ArmyVisuals.GetSameRoleVisibleUnitIds(fi, targetU, minVisTx, maxVisTx, minVisTy, maxVisTy, out roleLabel);
                    if (sameRole != null && sameRole.Count > 1 && fi.f_a__Arr_Arr_B != null && fi.f_a__Arr_Arr_B.Length > 4) {
                        sbyte[] selected = fi.f_a__Arr_Arr_B[4] as sbyte[];
                        if (selected != null) {
                            fi.m_aI____V();
                            fi.m_a___ZZZZ_V(1, 1, 0, 0);
                            Array.Clear(selected, 0, selected.Length);
                            int count = Math.Min(sameRole.Count, selected.Length);
                            for (int i = 0; i < count; i++) {
                                int uid = sameRole[i];
                                selected[i] = (sbyte)uid;
                                fi.f_e__Arr_B[909 + uid] = 4;
                            }
                            fi.f_L__I = count;
                            fi.f_M__I = count;
                            fi.f_F__B = 4;
                            fi.f_k__B = 0;
                            fi.f_l__B = 0;
                            fi.f_w__B = 1;
                            fi.f_B__I = fi.f_C__I = fi.f_D__I = fi.f_E__I = 0;
                            fi.m_ai____V();
                            ShowToast(string.Format("Selected {0} {1}!", count, string.IsNullOrEmpty(roleLabel) ? "Villagers" : roleLabel), 3.0);
                        }
                    } else if (sameRole != null && sameRole.Count == 1) {
                        fi.m_d___B_V((sbyte)sameRole[0]);
                        ShowToast(string.Format("Selected 1 {0}", string.IsNullOrEmpty(roleLabel) ? "Villager" : roleLabel), 2.2);
                    }
                    _viewDirty = true;
                    _uiChromeDirty = true;
                });
                return;
            }

            // QoL Feature 7: Shift-Click Queued Waypoints / Chained Orders
            bool shiftHeld = (Control.ModifierKeys & Keys.Shift) != 0;
            if (shiftHeld && !IsNonRtsMission(fInst) && fInst.f_w__B == 1 && (fInst.f_k__B >= 1 || (fInst.f_F__B == 4 && fInst.f_M__I > 0))) {
                EnqueueGameAction(fi => {
                    if (fi == null || fi.f_v__B != 1 || IsNonRtsMission(fi) || fi.f_w__B != 1) return;
                    List<int> sel = ArmyVisuals.GetSelectedVillagerIds(fi);
                    if (sel != null && sel.Count > 0) {
                        ArmyVisuals.EnqueueShiftOrder(fi, sel, clickX, clickY);
                        ShowToast(string.Format("Queued waypoint ({0}, {1}) for {2} unit{3}", clickX, clickY, sel.Count, sel.Count == 1 ? "" : "s"), 2.2);
                        _viewDirty = true;
                        _uiChromeDirty = true;
                    }
                });
                return;
            }

            int multiGroupStoreSlot = 0;
            if (fInst.f_w__B != 3 && fInst.f_F__B == 4 && fInst.f_M__I > 1 &&
                fInst.f_e__Arr_B != null && fInst.f_c__Arr_Arr_B != null &&
                clickY >= 0 && clickY < fInst.f_c__Arr_Arr_B.Length) {
                sbyte[] rowUi = fInst.f_c__Arr_Arr_B[clickY] as sbyte[];
                if (rowUi != null && clickX >= 0 && clickX < rowUi.Length && rowUi[clickX] < 0) {
                    int bldUi = -rowUi[clickX];
                    if (bldUi >= 1 && bldUi <= 30 && 8749 + bldUi < fInst.f_e__Arr_B.Length &&
                        (fInst.f_e__Arr_B[8749 + bldUi] & 0xFF) == 6) {
                        multiGroupStoreSlot = bldUi;
                    }
                }
            }
            if (multiGroupStoreSlot > 0) {
                int storeSlot = multiGroupStoreSlot;
                EnqueueGameAction(fi => {
                    if (fi == null || fi.f_v__B != 1 || fi.f_e__Arr_B == null) return;
                    if (fi.f_F__B == 4 && fi.f_M__I > 1 && 8749 + storeSlot < fi.f_e__Arr_B.Length &&
                        (fi.f_e__Arr_B[8749 + storeSlot] & 0xFF) == 6) {
                        fi.m_a___ZZZZ_V(1, 0, 1, 0);
                        fi.f_q__I = storeSlot;
                        fi.f_w__B = 2;
                        fi.f_k__B = 0;
                        fi.f_l__B = 0;
                        fi.m_Z____V();
                        _viewDirty = true;
                        _uiChromeDirty = true;
                        ShowToast(string.Format("Store open for {0} selected villagers — click a weapon to equip all!", fi.f_M__I), 3.5);
                        return;
                    }
                    SetGameCursorToWorldTile(fi, clickX, clickY, false);
                    fi.m_keyPressed___I_V(53);
                    fi.m_keyReleased___I_V(53);
                });
                return;
            }
            EnqueueGameAction(fi => {
                // Cancel continuous auto-training & errands if the player manually orders a selected villager/group elsewhere
                if (fi != null && fi.f_e__Arr_B != null && fi.f_c__Arr_Arr_B != null && fi.f_w__B != 3) {
                    bool clickedTrainingBld = false;
                    bool clickedStoreBld = false;
                    bool clickedSanctBld = false;
                    int clickedFriendlyVillager = 0;
                    if (clickY >= 0 && clickY < fi.f_c__Arr_Arr_B.Length) {
                        sbyte[] row = fi.f_c__Arr_Arr_B[clickY] as sbyte[];
                        if (row != null && clickX >= 0 && clickX < row.Length) {
                            if (row[clickX] < 0) {
                                int bld = -row[clickX];
                                if (bld >= 1 && bld <= 30 && 8749 + bld < fi.f_e__Arr_B.Length) {
                                    int bt = fi.f_e__Arr_B[8749 + bld] & 0xFF;
                                    if (bt == 1 || bt == 5 || bt == 9) clickedTrainingBld = true;
                                    else if (bt == 6) clickedStoreBld = true;
                                    else if (bt == 8) clickedSanctBld = true;
                                }
                            } else if (row[clickX] >= 1 && row[clickX] <= 50) {
                                int objU = row[clickX] & 0xFF;
                                if ((fi.f_e__Arr_B[1919 + objU] & 0xFF) > 0) clickedFriendlyVillager = objU;
                            }
                        }
                    }
                    if (clickedFriendlyVillager == 0) {
                        for (int u = 1; u <= 50; u++) {
                            if ((fi.f_e__Arr_B[1919 + u] & 0xFF) <= 0) continue;
                            if ((fi.f_e__Arr_B[0 + u] & 0xFF) == clickX && (fi.f_e__Arr_B[101 + u] & 0xFF) == clickY) {
                                clickedFriendlyVillager = u;
                                break;
                            }
                        }
                    }
                    if (!IsNonRtsMission(fi) && fi.f_w__B == 1 && fi.f_a__Arr_Z != null && fi.f_a__Arr_Z.Length > 4) {
                        if (clickedFriendlyVillager > 0) {
                            _pendingUnitPanelPostOrderMode = 2;
                            _pendingUnitPanelUnitId = clickedFriendlyVillager;
                        } else if (fi.f_a__Arr_Z[4] != 0 && fi.f_k__B >= 1 && fi.f_k__B <= 50) {
                            _pendingUnitPanelPostOrderMode = 1;
                            _pendingUnitPanelUnitId = fi.f_k__B;
                        }
                    }
                    if (fi.f_F__B == 4 && fi.f_a__Arr_Arr_B != null && fi.f_F__B < fi.f_a__Arr_Arr_B.Length) {
                        sbyte[] grp = fi.f_a__Arr_Arr_B[fi.f_F__B] as sbyte[];
                        if (grp != null) {
                            for (int gi = 0; gi < grp.Length; gi++) {
                                int uid = grp[gi] & 0xFF;
                                if (!clickedTrainingBld && !clickedStoreBld) ArmyVisuals.ClearAutoTraining(uid);
                                if (!clickedStoreBld) ArmyVisuals.ClearWeaponErrand(uid);
                                if (!clickedSanctBld) ArmyVisuals.ClearHealErrand(uid);
                                ArmyVisuals.ClearQueuedOrders(uid);
                            }
                        }
                    }
                    if (fi.f_k__B >= 1 && fi.f_k__B <= 50) {
                        int uid = fi.f_k__B;
                        if (!clickedTrainingBld && !clickedStoreBld) ArmyVisuals.ClearAutoTraining(uid);
                        if (!clickedStoreBld) ArmyVisuals.ClearWeaponErrand(uid);
                        if (!clickedSanctBld) ArmyVisuals.ClearHealErrand(uid);
                        ArmyVisuals.ClearQueuedOrders(uid);
                    }
                }
                SetGameCursorToWorldTile(fi, clickX, clickY, false);
                if (isDouble) {
                    fi.f_n__I = 2;
                }
            });
            EnqueueKeyTap(53);
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e) {
        base.OnMouseWheel(e);
        f fInst = _midlet != null ? _midlet.f_a__Lf_ : null;
        if (fInst == null) return;

        Point wheelPt = (e.Location != Point.Empty && ClientRectangle.Contains(e.Location))
            ? e.Location
            : PointToClient(Cursor.Position);
        if (wheelPt.X < 0 || wheelPt.Y < 0 || wheelPt.X >= ClientSize.Width || wheelPt.Y >= ClientSize.Height) {
            wheelPt = e.Location;
        }
        _lastMouseClient = wheelPt;

        if (_hudMenu != null && ((_widescreenMode && fInst.f_v__B == 1) || _hudMenu.Mode == HudMenuMode.SaveSlots) && _hudMenu.HandleMouseWheel(wheelPt, e.Delta)) {
            _uiChromeDirty = true;
            return;
        }
        if (fInst.f_v__B != 1 && _wideOverlay != null && _wideOverlay.IsActive && _wideOverlay.HandleMouseWheel(wheelPt, e.Delta)) {
            _uiChromeDirty = true;
            return;
        }

        if (!_widescreenMode && fInst.f_v__B == 1 && (fInst.f_w__B == 2 || fInst.f_w__B == 4)) {
            EnqueueKeyTap(e.Delta > 0 ? 52 : 54);
        } else if (fInst.f_v__B != 1) {
            EnqueueKeyTap(e.Delta > 0 ? 50 : 56);
        } else {
            _mouseWheelRemainder += e.Delta;
            int notches = _mouseWheelRemainder / 120;
            _mouseWheelRemainder %= 120;
            if (notches == 0) return;
            if ((Control.ModifierKeys & Keys.Control) != 0) {
                int unitKey = notches > 0 ? 55 : 57;
                for (int i = 0; i < Math.Abs(notches); i++) EnqueueKeyTap(unitKey);
            } else if (_widescreenMode && (Control.ModifierKeys & Keys.Shift) == 0 &&
                       _hudMenu != null && _hudMenu.IsZoomWheelActive(wheelPt)) {
                int vx, vy;
                bool overZoomBar = !_hudMenu.ZoomBarRect.IsEmpty && _hudMenu.ZoomBarRect.Contains(wheelPt);
                if (overZoomBar || !ClientToVirtual(_lastMouseClient, out vx, out vy)) {
                    vx = WideW / 2;
                    vy = WideH / 2;
                }
                AdjustCameraZoom(fInst, notches * 0.10f, vx, vy, true);
            } else {
                ScrollMapWithWheel(fInst, notches, (Control.ModifierKeys & Keys.Shift) != 0);
            }
        }
    }

    private void ScrollMapWithWheel(f fInst, int notches, bool horizontal) {
        if (fInst == null || notches == 0) return;
        if (_widescreenMode) {
            float scrollPx = (notches * 72f) / Math.Max(0.5f, GetEffectiveZoom(fInst));
            if (horizontal) SetCameraPixels(fInst, _camPxX - scrollPx, _camPxY);
            else SetCameraPixels(fInst, _camPxX, _camPxY - scrollPx);
            TriggerCameraPresentation(fInst);
        } else {
            int mapW = GetWorldTileWidth(fInst);
            int mapH = GetWorldTileHeight(fInst);
            if (horizontal) {
                int maxX = Math.Max(0, mapW - Math.Max(1, (int)fInst.f_O__B));
                fInst.f_I__B = (sbyte)Math.Max(0, Math.Min(maxX, fInst.f_I__B - notches * 3));
            } else {
                int maxY = Math.Max(0, mapH - Math.Max(1, (int)fInst.f_P__B));
                fInst.f_K__B = (sbyte)Math.Max(0, Math.Min(maxY, fInst.f_K__B - notches * 3));
            }
            fInst.f_A__Z = 1;
            _viewDirty = true;
        }
    }

    private int MapKeyToJ2ME(Keys key) {
        switch (key) {
            case Keys.Up:
            case Keys.W:
            case Keys.NumPad8:
                return 50;
            case Keys.Down:
            case Keys.S:
            case Keys.NumPad2:
                return 56;
            case Keys.Left:
            case Keys.A:
            case Keys.NumPad4:
                return 52;
            case Keys.Right:
            case Keys.D:
            case Keys.NumPad6:
                return 54;
            case Keys.Enter:
            case Keys.Space:
            case Keys.NumPad5:
            case Keys.D5:
                return 53;
            case Keys.Q:
            case Keys.Tab:
            case Keys.Multiply:
                return -6;
            case Keys.E:
            case Keys.Escape:
            case Keys.Back:
            case Keys.Divide:
                return -7;
            case Keys.D0:
            case Keys.NumPad0:
            case Keys.X:
                return 48;
            case Keys.D1:
            case Keys.NumPad1:
            case Keys.Home:
                return 49;
            case Keys.D2:
                return 50;
            case Keys.D3:
            case Keys.NumPad3:
            case Keys.M:
                return 51;
            case Keys.D4:
                return 52;
            case Keys.D6:
                return 54;
            case Keys.D7:
            case Keys.NumPad7:
            case Keys.OemOpenBrackets:
                return 55;
            case Keys.D8:
                return 56;
            case Keys.D9:
            case Keys.NumPad9:
            case Keys.OemCloseBrackets:
                return 57;
            default:
                return 0;
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData) {
        Keys code = keyData & Keys.KeyCode;
        if (code == Keys.Tab || code == Keys.Up || code == Keys.Down || code == Keys.Left || code == Keys.Right) {
            OnKeyDown(new KeyEventArgs(keyData));
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnKeyDown(KeyEventArgs e) {
        base.OnKeyDown(e);

        if (e.KeyCode == Keys.F10) {
            ExecuteToolbarAction("MENU_TOGGLE");
            e.Handled = true;
            return;
        }
        if (e.KeyCode == Keys.P) {
            f pauseGame = _midlet != null ? _midlet.f_a__Lf_ : null;
            if (pauseGame != null && pauseGame.f_v__B == 1) {
                ToggleGamePause();
                e.Handled = true;
                return;
            }
        }
        int groupIndex = ControlGroupIndex(e.KeyCode);
        if (groupIndex >= 0 && (e.Control || e.Alt)) {
            f groupGame = _midlet != null ? _midlet.f_a__Lf_ : null;
            if (groupGame != null && groupGame.f_v__B == 1) {
                _controlGroupKeyUps.Add(e.KeyCode);
                if (e.Control) EnqueueGameAction(fi => SaveUnitControlGroup(fi, groupIndex));
                else EnqueueGameAction(fi => RecallUnitControlGroup(fi, groupIndex));
                e.Handled = true;
                return;
            }
        }
        if (e.Control && e.KeyCode == Keys.S) {
            TriggerSaveSlot(SaveSlotManager.ActiveSlot, true);
            e.Handled = true;
            return;
        }
        // Widescreen 16:9 Story / Dialogue / New Game Slot Picker keyboard controls
        if (_widescreenMode && _wideOverlay != null && !_showHelpOverlay) {
            f ovGame = _midlet != null ? _midlet.f_a__Lf_ : null;
            if (ovGame != null && ovGame.f_v__B != 1) {
                if (_wideOverlay.IsActive) {
                    if (e.KeyCode == Keys.Escape || e.KeyCode == Keys.Back) {
                        if (_wideOverlay.HandleRightClickOrEscape()) {
                            _uiChromeDirty = true;
                            e.Handled = true;
                            return;
                        }
                    }
                    if (_wideOverlay.ActiveKind == WidescreenOverlayKind.NewGameSlotPicker) {
                        if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space || e.KeyCode == Keys.Up || e.KeyCode == Keys.Down) {
                            e.Handled = true;
                            return;
                        }
                    } else if (_wideOverlay.ActiveKind == WidescreenOverlayKind.Story || _wideOverlay.ActiveKind == WidescreenOverlayKind.Dialogue) {
                        if (e.KeyCode == Keys.Up || e.KeyCode == Keys.W) {
                            _wideOverlay.HandleMouseWheel(_lastMouseClient, 120);
                            _uiChromeDirty = true;
                            e.Handled = true;
                            return;
                        }
                        if (e.KeyCode == Keys.Down || e.KeyCode == Keys.S) {
                            _wideOverlay.HandleMouseWheel(_lastMouseClient, -120);
                            _uiChromeDirty = true;
                            e.Handled = true;
                            return;
                        }
                        if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space) {
                            EnqueueKeyTap(53);
                            e.Handled = true;
                            return;
                        }
                    }
                } else if ((e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space) &&
                           IsNewGameMenuItem(ovGame, (int)ovGame.f_Q__B, ovGame.f_Z__I) &&
                           (ovGame.f_q__B >= 7 || ovGame.f_s__B <= -1)) {
                    _wideOverlay.OpenManualSlotPicker(ovGame.f_q__B >= 7);
                    _uiChromeDirty = true;
                    e.Handled = true;
                    return;
                }
            }
        }
        if (e.KeyCode == Keys.F12) {
            ExecuteToolbarAction("SLOTS");
            e.Handled = true;
            return;
        }
        if (e.KeyCode == Keys.F11 || (e.Alt && e.KeyCode == Keys.Enter)) {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }
        // Widescreen Modern PC HUD Menu hotkeys (Q / Tab = Tribe Actions, B = Build Catalog, Esc / E = Back / Close)
        if (_widescreenMode && _hudMenu != null) {
            f menuGame = _midlet != null ? _midlet.f_a__Lf_ : null;
            if (menuGame != null && menuGame.f_v__B == 1 && !_showHelpOverlay) {
                if (e.KeyCode == Keys.Escape && _rallyPlacementBldSlot > 0) {
                    _rallyPlacementBldSlot = 0;
                    _uiChromeDirty = true;
                    ShowToast("Rally Point placement cancelled", 1.8);
                    e.Handled = true;
                    return;
                }
                if (!e.Control && !e.Alt && !IsNonRtsMission(menuGame) &&
                    (e.KeyCode == Keys.OemPeriod || e.KeyCode == Keys.Decimal || e.KeyCode == Keys.I)) {
                    EnqueueGameAction(fi => CycleIdleVillager(fi));
                    e.Handled = true;
                    return;
                }
                if (!e.Control && !e.Alt && e.KeyCode == Keys.Space && !_hudMenu.IsMenuOpen) {
                    if (_lastRaidAlertTileX >= 0 && JRuntime.CurrentTimeMillis() < _lastRaidAlertUntilMs) {
                        int ax = _lastRaidAlertTileX, ay = _lastRaidAlertTileY;
                        CenterCameraOnTile(menuGame, ax, ay);
                        ShowToast("Jumped to Raid Alert!", 1.8);
                        _uiChromeDirty = true;
                        e.Handled = true;
                        return;
                    }
                }
                if (!IsNonRtsMission(menuGame) && (e.KeyCode == Keys.Q || e.KeyCode == Keys.Tab)) {
                    if (_hudMenu.Mode == HudMenuMode.BuildingContext) {
                        _hudMenu.MarkBuildingDismissPending(menuGame);
                        EnqueueGameAction(fi => PrehistoricHudMenu.DismissBuildingSelection(fi));
                        _hudMenu.OpenTribeActions();
                    } else {
                        _hudMenu.ToggleTribeActions();
                    }
                    _uiChromeDirty = true;
                    e.Handled = true;
                    return;
                }
                if (!IsNonRtsMission(menuGame) && e.KeyCode == Keys.B && PrehistoricHudMenu.GetUnlockedBuildingCount(menuGame) > 0) {
                    if (_hudMenu.Mode == HudMenuMode.BuildCatalog) {
                        _hudMenu.CloseMenu();
                    } else {
                        if (_hudMenu.Mode == HudMenuMode.BuildingContext) {
                            _hudMenu.MarkBuildingDismissPending(menuGame);
                            EnqueueGameAction(fi => PrehistoricHudMenu.DismissBuildingSelection(fi));
                        }
                        _hudMenu.OpenBuildCatalog();
                    }
                    _uiChromeDirty = true;
                    e.Handled = true;
                    return;
                }
                if (e.KeyCode == Keys.Escape && _hudMenu.IsZoomScrollFocused) {
                    _hudMenu.ClearZoomScrollFocus();
                    _uiChromeDirty = true;
                    e.Handled = true;
                    return;
                }
                if ((e.KeyCode == Keys.Escape || e.KeyCode == Keys.E) && (_hudMenu.IsMenuOpen || menuGame.f_w__B == 2 || menuGame.f_w__B == 3 || menuGame.f_w__B == 4)) {
                    if (_hudMenu.IsMenuOpen && _hudMenu.HandleRightClickOrEscape(menuGame, EnqueueGameAction, EnqueueKeyTap)) {
                        _uiChromeDirty = true;
                        e.Handled = true;
                        return;
                    }
                    if (menuGame.f_w__B == 2 || menuGame.f_w__B == 3 || menuGame.f_w__B == 4) {
                        _hudMenu.MarkBuildingDismissPending(menuGame);
                        EnqueueGameAction(fi => {
                            if (fi.f_w__B == 3) fi.m_l___I_V(-1);
                            PrehistoricHudMenu.DismissBuildingSelection(fi);
                        });
                        _uiChromeDirty = true;
                        e.Handled = true;
                        return;
                    }
                }
            }
        }
        // Modern PC RTS: WASD / Arrow Keys smoothly glide the 60 FPS pixel camera across the map during live gameplay!
        // (In menus or when an action/build strip is open, WASD/Arrows still navigate menus & icons normally.)
        bool isCamKey = (e.KeyCode == Keys.W || e.KeyCode == Keys.A || e.KeyCode == Keys.S || e.KeyCode == Keys.D ||
                         e.KeyCode == Keys.Up || e.KeyCode == Keys.Down || e.KeyCode == Keys.Left || e.KeyCode == Keys.Right);
        if (isCamKey && _widescreenMode) {
            f fInst = _midlet != null ? _midlet.f_a__Lf_ : null;
            if (fInst != null && fInst.f_v__B == 1 && _lastMapState == 1 && fInst.f_w__B != 2 && fInst.f_w__B != 4) {
                _heldCamKeys.Add(e.KeyCode);
                e.Handled = true;
                return;
            }
        }
        if (_widescreenMode && !_showHelpOverlay && (e.KeyCode == Keys.Oemplus || e.KeyCode == Keys.Add || e.KeyCode == Keys.OemMinus || e.KeyCode == Keys.Subtract || e.KeyCode == Keys.Z)) {
            f zoomGame = _midlet != null ? _midlet.f_a__Lf_ : null;
            if (zoomGame != null && zoomGame.f_v__B == 1 && _lastMapState == 1) {
                if (e.KeyCode == Keys.Z) {
                    ResetCameraZoom(zoomGame);
                } else {
                    float dz = (e.KeyCode == Keys.Oemplus || e.KeyCode == Keys.Add) ? 0.12f : -0.12f;
                    AdjustCameraZoom(zoomGame, dz, WideW * 0.5f, WideH * 0.5f, true);
                }
                e.Handled = true;
                return;
            }
        }
        if (e.KeyCode == Keys.D1 || e.KeyCode == Keys.NumPad1 || e.KeyCode == Keys.Home ||
            e.KeyCode == Keys.D7 || e.KeyCode == Keys.NumPad7 || e.KeyCode == Keys.D9 || e.KeyCode == Keys.NumPad9) {
            _allowAutoSnapUntilMs = JRuntime.CurrentTimeMillis() + 500;
        }
        if (e.KeyCode == Keys.H) {
            _showHelpOverlay = !_showHelpOverlay;
            _uiChromeDirty = true;
            e.Handled = true;
            return;
        }
        if (_showHelpOverlay && e.KeyCode == Keys.Escape) {
            _showHelpOverlay = false;
            _uiChromeDirty = true;
            e.Handled = true;
            return;
        }
        if (e.KeyCode == Keys.V) {
            ExecuteToolbarAction("VIEW");
            e.Handled = true;
            return;
        }
        if (e.KeyCode == Keys.U) {
            ExecuteToolbarAction("UPSCALE");
            e.Handled = true;
            return;
        }
        if (e.KeyCode == Keys.F1) {
            JRuntime.GameSpeedMultiplier = 1.0f;
            _uiChromeDirty = true;
            ShowToast("Game Speed: 1x (Natural Animation Pacing)");
            e.Handled = true;
            return;
        }
        if (e.KeyCode == Keys.F2) {
            JRuntime.GameSpeedMultiplier = 2.0f;
            _uiChromeDirty = true;
            ShowToast("Game Speed: 2x (Fast)");
            e.Handled = true;
            return;
        }
        if (e.KeyCode == Keys.F3) {
            JRuntime.GameSpeedMultiplier = 4.0f;
            _uiChromeDirty = true;
            ShowToast("Game Speed: 4x (Turbo)");
            e.Handled = true;
            return;
        }
        if (e.KeyCode == Keys.F4) {
            ExecuteToolbarAction("MUTE");
            e.Handled = true;
            return;
        }
        if (e.KeyCode == Keys.F5) {
            ExecuteToolbarAction("RES");
            e.Handled = true;
            return;
        }
        if (e.KeyCode == Keys.F6) {
            ExecuteToolbarAction("FOG");
            e.Handled = true;
            return;
        }
        if (e.KeyCode == Keys.F7) {
            ExecuteToolbarAction("HEAL");
            e.Handled = true;
            return;
        }
        if (e.KeyCode == Keys.F8) {
            EnqueueGameAction(fi => {
                fi.f_u__B = 1;
                if (fi.f_q__B == 0) fi.f_q__B++;
                ShowToast("Cheat Activated: Fast Build / Campaign Boost!");
            });
            e.Handled = true;
            return;
        }
        if (e.KeyCode == Keys.Escape && _hudMenu != null && _hudMenu.Mode == HudMenuMode.SaveSlots) {
            _hudMenu.CloseMenu();
            _uiChromeDirty = true;
            e.Handled = true;
            return;
        }
        if (e.KeyCode == Keys.F9) {
            ExecuteToolbarAction("WIN");
            e.Handled = true;
            return;
        }

        int jKey = MapKeyToJ2ME(e.KeyCode);
        if (jKey != 0) {
            if (_heldJ2meKeys.Add(jKey)) {
                EnqueueKeyPress(jKey);
            }
            e.Handled = true;
        }
    }

    protected override void OnKeyUp(KeyEventArgs e) {
        base.OnKeyUp(e);
        if (_controlGroupKeyUps.Remove(e.KeyCode)) {
            e.Handled = true;
            return;
        }
        if (_heldCamKeys.Remove(e.KeyCode)) {
            e.Handled = true;
            return;
        }
        int jKey = MapKeyToJ2ME(e.KeyCode);
        if (jKey != 0) {
            _heldJ2meKeys.Remove(jKey);
            EnqueueKeyRelease(jKey);
            e.Handled = true;
        }
    }
}

public static class Program {
    [DllImport("user32.dll")]
    private static extern bool SetProcessDPIAware();

    [STAThread]
    public static void Main(string[] args) {
        try { SetProcessDPIAware(); } catch { }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new RemasterForm());
    }
}
