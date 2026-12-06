using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

public interface JRunnable {
    void m_run____V();
}

public class JClass {
    public static readonly JClass Instance = new JClass();
}

public static class JRuntime {
    public static bool DebugExceptions = false;
    public static volatile float GameSpeedMultiplier = 1.0f;
    public static volatile bool GamePaused = false;
    public static volatile float BaseSpeedScale = 1.15f; // Natural animation pacing (~9.5-10 TPS at 1x, 60 FPS mouse/camera)
    public static Action OnTickBoundary;
    public static Func<bool> OnSleepSlice;
    public static string BaseDir = AppDomain.CurrentDomain.BaseDirectory;
    private static ZipArchive _embeddedJar;
    private static readonly object _jarLock = new object();

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);
    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);

    static JRuntime() {
        try { timeBeginPeriod(1); } catch { }
        AppDomain.CurrentDomain.ProcessExit += (s, e) => { try { timeEndPeriod(1); } catch { } };
        try {
            var asm = Assembly.GetExecutingAssembly();
            Stream resStream = asm.GetManifestResourceStream("PrehistoricTribes.jar")
                            ?? asm.GetManifestResourceStream("PrehistoricTribes-240.jar");
            if (resStream != null) {
                _embeddedJar = new ZipArchive(resStream, ZipArchiveMode.Read);
            } else {
                string jarPath = Path.Combine(BaseDir, "PrehistoricTribes-240.jar");
                if (File.Exists(jarPath)) {
                    _embeddedJar = ZipFile.OpenRead(jarPath);
                }
            }
        } catch { }
        HdAssetPack.Initialize();
    }

    public static object[] MultiArray2D<T>(int d0, int d1) {
        object[] arr = new object[d0];
        for (int i = 0; i < d0; i++) {
            arr[i] = new T[d1];
        }
        return arr;
    }

    public static object[] MultiArray3D<T>(int d0, int d1, int d2) {
        object[] arr = new object[d0];
        for (int i = 0; i < d0; i++) {
            object[] sub = new object[d1];
            arr[i] = sub;
            for (int j = 0; j < d1; j++) {
                sub[j] = new T[d2];
            }
        }
        return arr;
    }

    public static long CurrentTimeMillis() {
        return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    public static void Sleep(long ms) {
        if (ms > 0) {
            // Keep the UI/input slice alive while paused, but do not advance the original game loop.
            // A queued command may wake one final tick so the game can consume that input.
            while (GamePaused) {
                var pauseSlice = OnSleepSlice;
                if (pauseSlice != null && pauseSlice()) break;
                Thread.Sleep(8);
            }
            float mult = GameSpeedMultiplier * BaseSpeedScale;
            int totalMs = (int)(ms / (mult > 0.1f ? mult : 1.0f));
            if (totalMs < 1) totalMs = 1;

            var sliceCb = OnSleepSlice;
            if (sliceCb == null || totalMs <= 10) {
                Thread.Sleep(totalMs);
            } else {
                long endTick = CurrentTimeMillis() + totalMs;
                while (true) {
                    if (sliceCb()) break;
                    long rem = endTick - CurrentTimeMillis();
                    if (rem <= 0) break;
                    Thread.Sleep((int)Math.Min(8, rem));
                }
            }
        }
        var tickCb = OnTickBoundary;
        if (tickCb != null) tickCb();
    }

    public static void Yield() {
        Thread.Yield();
    }

    public static byte[] LoadResourceBytes(string name) {
        if (string.IsNullOrEmpty(name)) return null;
        string clean = name.Replace('\\', '/').TrimStart('/');

        // 1. Check extracted_jar folder
        string diskPath1 = Path.Combine(BaseDir, "extracted_jar", clean.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(diskPath1)) return File.ReadAllBytes(diskPath1);

        // 2. Check embedded or adjacent JAR
        lock (_jarLock) {
            if (_embeddedJar != null) {
                var entry = _embeddedJar.GetEntry(clean);
                if (entry != null) {
                    using (var s = entry.Open())
                    using (var ms = new MemoryStream()) {
                        s.CopyTo(ms);
                        return ms.ToArray();
                    }
                }
            }
        }
        return null;
    }

    public static JInputStream GetResourceAsStream(string name) {
        byte[] data = LoadResourceBytes(name);
        if (data == null) return null;
        return new JInputStream(data);
    }
}

public class JStringBuffer {
    private StringBuilder _sb = new StringBuilder();
    public JStringBuffer() { }
    public void Init() { _sb.Clear(); }
    public JStringBuffer Append(int v) { _sb.Append(v); return this; }
    public JStringBuffer Append(object s) { _sb.Append(s != null ? s.ToString() : "null"); return this; }
    public string ToJString() { return _sb.ToString(); }
}

public class JRandom {
    private long _seed;
    private const long Multiplier = 0x5DEECE66DL;
    private const long Addend = 0xBL;
    private const long Mask = (1L << 48) - 1;

    public JRandom() { Init(JRuntime.CurrentTimeMillis()); }
    public void Init(long seed) {
        _seed = (seed ^ Multiplier) & Mask;
    }
    protected int Next(int bits) {
        _seed = (_seed * Multiplier + Addend) & Mask;
        return (int)((ulong)_seed >> (48 - bits));
    }
    public int NextInt() {
        return Next(32);
    }
}

public class JThread {
    private JRunnable _target;
    private Thread _thread;
    public JThread() { }
    public void Init(object target) {
        _target = target as JRunnable;
    }
    public void Start() {
        if (_target == null) return;
        _thread = new Thread(() => {
            try {
                _target.m_run____V();
            } catch (Exception ex) {
                Console.WriteLine("Thread exception: " + ex);
            }
        });
        _thread.IsBackground = true;
        _thread.Start();
    }
}

public class JInputStream {
    private byte[] _buf;
    private int _pos;
    private int _end;

    public JInputStream() { }
    public JInputStream(byte[] data) {
        _buf = data;
        _pos = 0;
        _end = data.Length;
    }
    public void Init(JInputStream other) {
        if (other != null) {
            _buf = other._buf;
            _pos = other._pos;
            _end = other._end;
        }
    }
    public void Init(sbyte[] data) {
        Init(data, 0, data.Length);
    }
    public void Init(sbyte[] data, int off, int len) {
        _buf = new byte[len];
        for (int i = 0; i < len; i++) _buf[i] = (byte)data[off + i];
        _pos = 0;
        _end = len;
    }
    public byte[] GetRemainingBytes() {
        if (_buf == null || _pos >= _end) return new byte[0];
        int rem = _end - _pos;
        byte[] res = new byte[rem];
        Array.Copy(_buf, _pos, res, 0, rem);
        return res;
    }
    public int Read() {
        if (_buf == null || _pos >= _end) return -1;
        return _buf[_pos++];
    }
    public int Read(sbyte[] dst) {
        return Read(dst, 0, dst.Length);
    }
    public int Read(sbyte[] dst, int off, int len) {
        if (_buf == null || _pos >= _end) return -1;
        int avail = _end - _pos;
        if (len > avail) len = avail;
        for (int i = 0; i < len; i++) {
            dst[off + i] = (sbyte)_buf[_pos++];
        }
        return len;
    }
    public int ReadByte() {
        if (_buf == null || _pos >= _end) throw new EndOfStreamException();
        return (int)(sbyte)_buf[_pos++];
    }
    public int ReadBoolean() {
        return ReadByte() != 0 ? 1 : 0;
    }
    public int ReadShort() {
        int b1 = Read();
        int b2 = Read();
        if ((b1 | b2) < 0) throw new EndOfStreamException();
        return (int)(short)((b1 << 8) | b2);
    }
    public int ReadInt() {
        int b1 = Read();
        int b2 = Read();
        int b3 = Read();
        int b4 = Read();
        if ((b1 | b2 | b3 | b4) < 0) throw new EndOfStreamException();
        return (b1 << 24) | (b2 << 16) | (b3 << 8) | b4;
    }
    public void Close() { }
}

public class JOutputStream {
    private List<byte> _list;
    public JOutputStream() { _list = new List<byte>(); }
    public void Init() { _list = new List<byte>(); }
    public void Init(JOutputStream other) { _list = other._list; }
    public void WriteByte(int v) { _list.Add((byte)v); }
    public void WriteBoolean(int v) { _list.Add((byte)(v != 0 ? 1 : 0)); }
    public void WriteShort(int v) {
        _list.Add((byte)((v >> 8) & 0xFF));
        _list.Add((byte)(v & 0xFF));
    }
    public void WriteInt(int v) {
        _list.Add((byte)((v >> 24) & 0xFF));
        _list.Add((byte)((v >> 16) & 0xFF));
        _list.Add((byte)((v >> 8) & 0xFF));
        _list.Add((byte)(v & 0xFF));
    }
    public void Write(sbyte[] arr) {
        for (int i = 0; i < arr.Length; i++) _list.Add((byte)arr[i]);
    }
    public int Size() { return _list.Count; }
    public sbyte[] ToByteArray() {
        sbyte[] res = new sbyte[_list.Count];
        for (int i = 0; i < _list.Count; i++) res[i] = (sbyte)_list[i];
        return res;
    }
    public void Close() { }
}

public class JDisplayable { }

public class JCanvas : JDisplayable {
    public const int UP = 1;
    public const int LEFT = 2;
    public const int RIGHT = 5;
    public const int DOWN = 6;
    public const int FIRE = 8;

    public static Action<JCanvas> OnRepaintRequested;

    public virtual void m_paint___Ljavax_microedition_lcdui_Graphics__V(JGraphics g) { }
    public virtual void m_keyPressed___I_V(int keyCode) { }
    public virtual void m_keyReleased___I_V(int keyCode) { }
    public virtual void m_hideNotify____V() { }
    public virtual void m_showNotify____V() { }

    public void SetFullScreenMode(int mode) { }

    public void Repaint() {
        var cb = OnRepaintRequested;
        if (cb != null) cb(this);
    }

    public int GetGameAction(int keyCode) {
        switch (keyCode) {
            case -1:
            case 50: // '2'
                return UP;
            case -2:
            case 56: // '8'
                return DOWN;
            case -3:
            case 52: // '4'
                return LEFT;
            case -4:
            case 54: // '6'
                return RIGHT;
            case -5:
            case 53: // '5'
                return FIRE;
            default:
                return 0;
        }
    }
}

public class JDisplay {
    public static readonly JDisplay Instance = new JDisplay();
    public static volatile JDisplayable CurrentDisplayable;
    public static Action<JDisplayable> OnDisplayableChanged;

    public static JDisplay GetDisplay(JMidlet m) {
        return Instance;
    }

    public void SetCurrent(JDisplayable d) {
        CurrentDisplayable = d;
        var cb = OnDisplayableChanged;
        if (cb != null) cb(d);
    }
}

public class JMidlet {
    public static bool CheatSupportEnabled = true;
    public static Action OnAppDestroyed;

    public virtual void m_startApp____V() { }
    public virtual void m_pauseApp____V() { }
    public virtual void m_destroyApp___Z_V(int unconditional) { }

    public string GetAppProperty(string key) {
        if (key == "MIDlet-Version") return "0.1.28";
        if (key == "GameLinkEnabled") return "false";
        if (key == "Cheat-Support") return CheatSupportEnabled ? "on" : "off";
        return null;
    }

    public void NotifyDestroyed() {
        var cb = OnAppDestroyed;
        if (cb != null) cb();
    }
}

public class JImage {
    public int Width;
    public int Height;
    public int[] Pixels; // 0xAARRGGBB
    private JGraphics _graphics;

    // Optional native HD/4K backing surface (only allocated when user places upscaled PNGs in assets_hd/)
    public FastBlitSurface DibSurface;
    public Bitmap HdBitmap;
    public Graphics HdGraphics;
    public float HdScaleX = 1.0f;
    public float HdScaleY = 1.0f;
    public bool IsCustomHd = false;
    public int HdCanvasScale = 1;

    // ---- True 16:9 widescreen backdrop support (e.g. replaced title screen l2.png) ----
    // When set, JGraphics does NOT paint this picture into the classic 240x320 layer. It paints a chroma-key
    // rectangle instead and remembers the picture in WideBackdrop; the widescreen compositor then draws the
    // picture full-bleed behind every non-key (UI) pixel of the classic layer.
    public bool IsWidescreenBackdrop = false;
    public bool SuppressDraws = false;
    public static JImage WideBackdrop = null;
    public static volatile bool BackdropFullBleed = true; // false in classic 240x320 mode -> center-crop instead
    public const int BackdropKey = unchecked((int)0xFFFF00FE);

    public JImage(int w, int h, bool opaqueWhite) {
        Width = w;
        Height = h;
        if (HdAssetPack.HasHdAssets) {
            int s = HdAssetPack.RenderScale;
            HdCanvasScale = s;
            HdScaleX = s;
            HdScaleY = s;
            IsCustomHd = true;
            int pw = w * s;
            int ph = h * s;
            var dib = new FastBlitSurface();
            dib.EnsureSize(pw, ph);
            if (dib.Bits != IntPtr.Zero) {
                DibSurface = dib;
                HdBitmap = new Bitmap(pw, ph, pw * 4, PixelFormat.Format32bppPArgb, dib.Bits);
            } else {
                dib.Dispose();
                HdBitmap = new Bitmap(pw, ph, PixelFormat.Format32bppPArgb);
            }
            HdGraphics = Graphics.FromImage(HdBitmap);
            HdGraphics.PixelOffsetMode = PixelOffsetMode.Half;
            if (opaqueWhite) {
                HdGraphics.Clear(Color.White);
            }
            // Keep minimal dummy Pixels array only if anything touches it
            Pixels = new int[1];
        } else {
            Pixels = new int[w * h];
            if (opaqueWhite) {
                int white = unchecked((int)0xFFFFFFFF);
                for (int i = 0; i < Pixels.Length; i++) Pixels[i] = white;
            }
        }
    }

    private JImage(int w, int h, Bitmap hdBmp, bool isCustomHd) {
        Width = w;
        Height = h;
        HdBitmap = hdBmp;
        HdScaleX = (float)hdBmp.Width / Math.Max(1, w);
        HdScaleY = (float)hdBmp.Height / Math.Max(1, h);
        IsCustomHd = isCustomHd;
        Pixels = new int[1];
    }

    public static JImage CreateImage(int w, int h) {
        return new JImage(w, h, true);
    }

    public static JImage CreateFromHdFile(int logicalW, int logicalH, string assetFileName) {
        Bitmap customHd = HdAssetPack.TryLoadHdBitmap(assetFileName);
        if (customHd == null) return null;
        if (HdAssetPack.HasHdAssets) {
            return new JImage(logicalW, logicalH, customHd, true);
        }
        JImage img = new JImage(logicalW, logicalH, false);
        using (Bitmap resized = new Bitmap(logicalW, logicalH, PixelFormat.Format32bppArgb)) {
            using (Graphics g = Graphics.FromImage(resized)) {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(customHd, 0, 0, logicalW, logicalH);
            }
            BitmapData bd = resized.LockBits(new Rectangle(0, 0, logicalW, logicalH), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try {
                Marshal.Copy(bd.Scan0, img.Pixels, 0, logicalW * logicalH);
            } finally {
                resized.UnlockBits(bd);
            }
        }
        customHd.Dispose();
        return img;
    }

    public static JImage CreateImage(string resourceName) {
        byte[] bytes = JRuntime.LoadResourceBytes(resourceName);
        if (bytes == null) throw new FileNotFoundException("Resource not found: " + resourceName);
        return DecodePng(bytes, resourceName);
    }

    public static JImage CreateImage(sbyte[] data, int offset, int length) {
        byte[] raw = new byte[length];
        for (int i = 0; i < length; i++) raw[i] = (byte)data[offset + i];
        return DecodePng(raw, null);
    }

    private static JImage DecodePng(byte[] raw, string resourceHint) {
        using (var ms = new MemoryStream(raw))
        using (var bmp = new Bitmap(ms)) {
            int w = bmp.Width;
            int h = bmp.Height;

            if (HdAssetPack.HasHdAssets) {
                string assetName = HdAssetPack.ResolveAssetName(raw, resourceHint);
                Bitmap customHd = HdAssetPack.TryLoadHdBitmap(assetName);
                if (customHd != null) {
                    bool isWideBackdrop = HdAssetPack.IsWideBackdropCandidate(assetName, w, h, customHd.Width, customHd.Height);
                    bool isStoryIllus = (assetName != null && assetName.StartsWith("pi8_", StringComparison.OrdinalIgnoreCase));
                    if (!isWideBackdrop && !isStoryIllus) {
                        int targetW = w * HdAssetPack.RenderScale;
                        int targetH = h * HdAssetPack.RenderScale;
                        if (customHd.Width > targetW + 4 || customHd.Height > targetH + 4) {
                            Bitmap scaledHd = new Bitmap(targetW, targetH, PixelFormat.Format32bppPArgb);
                            using (var sg = Graphics.FromImage(scaledHd)) {
                                sg.CompositingMode = CompositingMode.SourceCopy;
                                sg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                                sg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                                sg.DrawImage(customHd, 0, 0, targetW, targetH);
                            }
                            customHd.Dispose();
                            customHd = scaledHd;
                        }
                    }
                    JImage custom = new JImage(w, h, customHd, true);
                    if (isWideBackdrop) {
                        custom.IsWidescreenBackdrop = true;
                    }
                    return custom;
                }
                return new JImage(w, h, HdAssetPack.ConvertToPArgb(bmp), false);
            }

            JImage img = new JImage(w, h, false);
            BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try {
                Marshal.Copy(bd.Scan0, img.Pixels, 0, w * h);
            } finally {
                bmp.UnlockBits(bd);
            }
            return img;
        }
    }

    public JGraphics GetGraphics() {
        if (_graphics == null) _graphics = new JGraphics(this);
        return _graphics;
    }
}

public class JGraphics {
    public const int HCENTER = 1;
    public const int VCENTER = 2;
    public const int LEFT = 4;
    public const int RIGHT = 8;
    public const int TOP = 16;
    public const int BOTTOM = 32;
    public const int BASELINE = 64;

    public JImage Target;
    public int Color = unchecked((int)0xFF000000);
    public int ClipX, ClipY, ClipW, ClipH;

    private SolidBrush _hdBrush;
    private Pen _hdPen;
    private int _hdBrushColor = 0;

    public JGraphics(JImage target) {
        Target = target;
        ClipX = 0;
        ClipY = 0;
        ClipW = target.Width;
        ClipH = target.Height;
    }

    private void SyncHdColor() {
        if (_hdBrush == null || _hdBrushColor != Color) {
            if (_hdBrush != null) _hdBrush.Dispose();
            if (_hdPen != null) _hdPen.Dispose();
            var c = System.Drawing.Color.FromArgb(Color);
            _hdBrush = new SolidBrush(c);
            _hdPen = new Pen(c, Math.Max(1, Target.HdCanvasScale));
            _hdBrushColor = Color;
        }
    }

    public void SetColor(int rgb) {
        Color = unchecked((int)0xFF000000) | (rgb & 0x00FFFFFF);
    }

    public void SetColor(int r, int g, int b) {
        Color = unchecked((int)0xFF000000) | ((r & 0xFF) << 16) | ((g & 0xFF) << 8) | (b & 0xFF);
    }

    public void SetClip(int x, int y, int w, int h) {
        ClipX = x;
        ClipY = y;
        ClipW = w;
        ClipH = h;
        if (Target.HdGraphics != null) {
            int s = Target.HdCanvasScale;
            Target.HdGraphics.SetClip(new Rectangle(x * s, y * s, Math.Max(0, w * s), Math.Max(0, h * s)));
        }
    }

    public void FillRect(int x, int y, int w, int h) {
        if (w <= 0 || h <= 0 || Target.SuppressDraws) return;
        if (Target.HdGraphics != null) {
            SyncHdColor();
            int s = Target.HdCanvasScale;
            Target.HdGraphics.CompositingMode = CompositingMode.SourceCopy;
            Target.HdGraphics.FillRectangle(_hdBrush, x * s, y * s, w * s, h * s);
            return;
        }

        int x0 = Math.Max(x, Math.Max(0, ClipX));
        int y0 = Math.Max(y, Math.Max(0, ClipY));
        int x1 = Math.Min(x + w, Math.Min(Target.Width, ClipX + ClipW));
        int y1 = Math.Min(y + h, Math.Min(Target.Height, ClipY + ClipH));
        if (x0 >= x1 || y0 >= y1) return;

        int c = Color;
        int tw = Target.Width;
        int[] dst = Target.Pixels;
        for (int py = y0; py < y1; py++) {
            int row = py * tw;
            for (int px = x0; px < x1; px++) {
                dst[row + px] = c;
            }
        }
    }

    public void DrawRect(int x, int y, int w, int h) {
        if (w < 0 || h < 0 || Target.SuppressDraws) return;
        if (Target.HdGraphics != null) {
            SyncHdColor();
            int s = Target.HdCanvasScale;
            Target.HdGraphics.CompositingMode = CompositingMode.SourceOver;
            Target.HdGraphics.DrawRectangle(_hdPen, x * s, y * s, w * s, h * s);
            return;
        }
        DrawLine(x, y, x + w, y);
        DrawLine(x, y + h, x + w, y + h);
        DrawLine(x, y, x, y + h);
        DrawLine(x + w, y, x + w, y + h);
    }

    public void DrawLine(int x1, int y1, int x2, int y2) {
        if (Target.SuppressDraws) return;
        if (Target.HdGraphics != null) {
            SyncHdColor();
            int s = Target.HdCanvasScale;
            Target.HdGraphics.CompositingMode = CompositingMode.SourceOver;
            Target.HdGraphics.DrawLine(_hdPen, x1 * s, y1 * s, x2 * s, y2 * s);
            return;
        }

        int cx0 = Math.Max(0, ClipX);
        int cy0 = Math.Max(0, ClipY);
        int cx1 = Math.Min(Target.Width, ClipX + ClipW);
        int cy1 = Math.Min(Target.Height, ClipY + ClipH);
        int tw = Target.Width;
        int[] dst = Target.Pixels;
        int c = Color;

        int dx = Math.Abs(x2 - x1), sx = x1 < x2 ? 1 : -1;
        int dy = -Math.Abs(y2 - y1), sy = y1 < y2 ? 1 : -1;
        int err = dx + dy;

        while (true) {
            if (x1 >= cx0 && x1 < cx1 && y1 >= cy0 && y1 < cy1) {
                dst[y1 * tw + x1] = c;
            }
            if (x1 == x2 && y1 == y2) break;
            int e2 = 2 * err;
            if (e2 >= dy) { err += dy; x1 += sx; }
            if (e2 <= dx) { err += dx; y1 += sy; }
        }
    }

    public void DrawImage(JImage src, int x, int y, int anchor) {
        if (src == null) return;
        DrawRegion(src, 0, 0, src.Width, src.Height, 0, x, y, anchor);
    }

    public void DrawRegion(JImage src, int x_src, int y_src, int width, int height, int transform, int x_dest, int y_dest, int anchor) {
        if (src == null || src.SuppressDraws || Target.SuppressDraws || width <= 0 || height <= 0) return;

        if ((anchor & HCENTER) != 0) x_dest -= width / 2;
        else if ((anchor & RIGHT) != 0) x_dest -= width;

        if ((anchor & VCENTER) != 0) y_dest -= height / 2;
        else if ((anchor & (BOTTOM | BASELINE)) != 0) y_dest -= height;

        if (Target.HdGraphics != null && src.HdBitmap != null) {
            int s = Target.HdCanvasScale;
            Graphics hg = Target.HdGraphics;

            if (src.IsWidescreenBackdrop) {
                if (JImage.BackdropFullBleed) {
                    // Widescreen mode: paint a chroma-key block here; the compositor draws the real 16:9 art full-bleed.
                    JImage.WideBackdrop = src;
                    hg.CompositingMode = CompositingMode.SourceCopy;
                    using (var keyBrush = new SolidBrush(System.Drawing.Color.FromArgb(JImage.BackdropKey))) {
                        hg.FillRectangle(keyBrush, x_dest * s, y_dest * s, width * s, height * s);
                    }
                    hg.CompositingMode = CompositingMode.SourceOver;
                    return;
                }
                // Classic 240x320 mode: center-crop ("cover") the 16:9 picture into the portrait slot instead of squashing it.
                hg.CompositingMode = CompositingMode.SourceOver;
                hg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                hg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                float coverW = (float)src.HdBitmap.Height * width / Math.Max(1, height);
                if (coverW > src.HdBitmap.Width) coverW = src.HdBitmap.Width;
                float coverH = coverW * height / Math.Max(1, width);
                RectangleF coverSrc = new RectangleF((src.HdBitmap.Width - coverW) / 2f, (src.HdBitmap.Height - coverH) / 2f, coverW, coverH);
                hg.DrawImage(src.HdBitmap, new RectangleF(x_dest * s, y_dest * s, width * s, height * s), coverSrc, GraphicsUnit.Pixel);
                hg.PixelOffsetMode = PixelOffsetMode.Half;
                return;
            }

            hg.CompositingMode = CompositingMode.SourceOver;
            if (src.IsCustomHd) {
                bool exactMatch = Math.Abs(src.HdScaleX - s) < 0.01f && Math.Abs(src.HdScaleY - s) < 0.01f;
                hg.InterpolationMode = exactMatch ? InterpolationMode.NearestNeighbor : InterpolationMode.Bilinear;
            } else {
                hg.InterpolationMode = InterpolationMode.NearestNeighbor;
            }
            hg.PixelOffsetMode = PixelOffsetMode.Half;
            RectangleF srcRect = new RectangleF(x_src * src.HdScaleX, y_src * src.HdScaleY, width * src.HdScaleX, height * src.HdScaleY);
            RectangleF dstRect = new RectangleF(x_dest * s, y_dest * s, width * s, height * s);
            hg.DrawImage(src.HdBitmap, dstRect, srcRect, GraphicsUnit.Pixel);
            return;
        }

        int cx0 = Math.Max(0, ClipX);
        int cy0 = Math.Max(0, ClipY);
        int cx1 = Math.Min(Target.Width, ClipX + ClipW);
        int cy1 = Math.Min(Target.Height, ClipY + ClipH);

        int dx0 = Math.Max(x_dest, cx0);
        int dy0 = Math.Max(y_dest, cy0);
        int dx1 = Math.Min(x_dest + width, cx1);
        int dy1 = Math.Min(y_dest + height, cy1);
        if (dx0 >= dx1 || dy0 >= dy1) return;

        int sw = src.Width;
        int sh = src.Height;
        int tw = Target.Width;
        int[] sp = src.Pixels;
        int[] dp = Target.Pixels;

        for (int dy = dy0; dy < dy1; dy++) {
            int sy = y_src + (dy - y_dest);
            if (sy < 0 || sy >= sh) continue;
            int sRow = sy * sw;
            int dRow = dy * tw;
            for (int dx = dx0; dx < dx1; dx++) {
                int sx = x_src + (dx - x_dest);
                if (sx < 0 || sx >= sw) continue;
                int col = sp[sRow + sx];
                uint a = (uint)col >> 24;
                if (a == 255) {
                    dp[dRow + dx] = col;
                } else if (a > 0) {
                    int bg = dp[dRow + dx];
                    uint invA = 255 - a;
                    uint r = ((((uint)col >> 16) & 0xFF) * a + (((uint)bg >> 16) & 0xFF) * invA) / 255;
                    uint g = ((((uint)col >> 8) & 0xFF) * a + (((uint)bg >> 8) & 0xFF) * invA) / 255;
                    uint b = (((uint)col & 0xFF) * a + ((uint)bg & 0xFF) * invA) / 255;
                    dp[dRow + dx] = unchecked((int)0xFF000000) | (int)(r << 16) | (int)(g << 8) | (int)b;
                }
            }
        }
    }
}

public class JRecordStore {
    [ThreadStatic]
    public static string StoreNameOverride;

    private string _name;
    private List<sbyte[]> _records = new List<sbyte[]>();

    private static string GetStorePath(string name) {
        string effective = !string.IsNullOrEmpty(StoreNameOverride) ? StoreNameOverride : name;
        string dir = Path.Combine(JRuntime.BaseDir, "saves");
        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
        string safe = "";
        foreach (char c in effective) safe += char.IsLetterOrDigit(c) || c == '_' ? c : '_';
        return Path.Combine(dir, safe + ".rms");
    }

    public static JRecordStore OpenRecordStore(string name, int createIfNecessary) {
        string path = GetStorePath(name);
        JRecordStore rs = new JRecordStore { _name = name };
        if (File.Exists(path)) {
            using (var br = new BinaryReader(File.OpenRead(path))) {
                int cnt = br.ReadInt32();
                for (int i = 0; i < cnt; i++) {
                    int len = br.ReadInt32();
                    byte[] b = br.ReadBytes(len);
                    sbyte[] sb = new sbyte[len];
                    for (int j = 0; j < len; j++) sb[j] = (sbyte)b[j];
                    rs._records.Add(sb);
                }
            }
        } else if (createIfNecessary == 0) {
            throw new FileNotFoundException("RecordStore not found: " + name);
        } else {
            rs.Save();
        }
        return rs;
    }

    public static void DeleteRecordStore(string name) {
        string path = GetStorePath(name);
        if (File.Exists(path)) File.Delete(path);
    }

    private void Save() {
        string path = GetStorePath(_name);
        using (var bw = new BinaryWriter(File.Create(path))) {
            bw.Write(_records.Count);
            foreach (var r in _records) {
                bw.Write(r.Length);
                byte[] b = new byte[r.Length];
                for (int j = 0; j < r.Length; j++) b[j] = (byte)r[j];
                bw.Write(b);
            }
        }
    }

    public int GetNumRecords() { return _records.Count; }

    public sbyte[] GetRecord(int recordId) {
        int idx = recordId - 1;
        if (idx < 0 || idx >= _records.Count) throw new IndexOutOfRangeException();
        sbyte[] src = _records[idx];
        sbyte[] copy = new sbyte[src.Length];
        Array.Copy(src, copy, src.Length);
        return copy;
    }

    public int AddRecord(sbyte[] data, int offset, int numBytes) {
        sbyte[] rec = new sbyte[numBytes];
        Array.Copy(data, offset, rec, 0, numBytes);
        _records.Add(rec);
        Save();
        return _records.Count;
    }

    public void CloseRecordStore() {
        Save();
    }
}

public static class JManager {
    public static JPlayer CreatePlayer(JInputStream stream, string type) {
        return new JPlayer(stream != null ? stream.GetRemainingBytes() : new byte[0], type);
    }
}

public class JVolumeControl {
    private JPlayer _player;
    public JVolumeControl(JPlayer player) { _player = player; }
    public int SetLevel(int level) {
        _player.SetVolume(level);
        return level;
    }
}

public class JPlayer {
    public const int UNREALIZED = 100;
    public const int REALIZED = 200;
    public const int PREFETCHED = 300;
    public const int STARTED = 400;
    public const int CLOSED = 0;

    public static volatile bool GlobalMute = false;
    public static volatile int MasterVolume = 85; // 0..100

    private byte[] _midiData;
    private int _state = UNREALIZED;
    private int _volume = 100;
    private JVolumeControl _volCtrl;

    public JPlayer(byte[] data, string type) {
        _midiData = data;
        _volCtrl = new JVolumeControl(this);
    }

    public void Realize() { if (_state == UNREALIZED) _state = REALIZED; }
    public void Prefetch() { if (_state == REALIZED || _state == UNREALIZED) _state = PREFETCHED; }

    public void Start() {
        _state = STARTED;
        if (!GlobalMute && _midiData != null && _midiData.Length > 0) {
            WinMmMidiSynthesizer.PlayMidi(_midiData, this);
        }
    }

    public void Stop() {
        if (_state == STARTED) {
            _state = PREFETCHED;
            WinMmMidiSynthesizer.StopIfOwner(this);
        }
    }

    public void Close() {
        _state = CLOSED;
        WinMmMidiSynthesizer.StopIfOwner(this);
    }

    public int GetState() {
        return _state;
    }

    public long SetMediaTime(long now) {
        return 0L;
    }

    public void AddPlayerListener(object listener) { }

    public object GetControl(string type) {
        return _volCtrl;
    }

    public void SetVolume(int level) {
        _volume = Math.Max(0, Math.Min(100, level));
        WinMmMidiSynthesizer.UpdateVolume(_volume);
    }

    public void OnPlaybackFinished() {
        if (_state == STARTED) _state = PREFETCHED;
    }
}

public static class WinMmMidiSynthesizer {
    [DllImport("winmm.dll")]
    private static extern int midiOutOpen(out IntPtr lphMidiOut, int uDeviceID, IntPtr dwCallback, IntPtr dwInstance, int dwFlags);
    [DllImport("winmm.dll")]
    private static extern int midiOutShortMsg(IntPtr hMidiOut, int dwMsg);
    [DllImport("winmm.dll")]
    private static extern int midiOutReset(IntPtr hMidiOut);
    [DllImport("winmm.dll")]
    private static extern int midiOutClose(IntPtr hMidiOut);

    private struct MidiEvent {
        public long Tick;
        public int Status;
        public int Data1;
        public int Data2;
        public int TempoUs; // > 0 if tempo meta event
    }

    private static IntPtr _hMidi = IntPtr.Zero;
    private static readonly object _lock = new object();
    private static volatile int _playToken = 0;
    private static volatile JPlayer _currentOwner;
    private static volatile int _currentTrackVolume = 100;

    private static void EnsureDevice() {
        if (_hMidi == IntPtr.Zero) {
            midiOutOpen(out _hMidi, -1, IntPtr.Zero, IntPtr.Zero, 0);
        }
    }

    public static void StopAll() {
        lock (_lock) {
            _playToken++;
            _currentOwner = null;
            if (_hMidi != IntPtr.Zero) {
                midiOutReset(_hMidi);
            }
        }
    }

    public static void StopIfOwner(JPlayer owner) {
        lock (_lock) {
            if (_currentOwner == owner) {
                _playToken++;
                _currentOwner = null;
                if (_hMidi != IntPtr.Zero) {
                    midiOutReset(_hMidi);
                }
            }
        }
    }

    public static void UpdateVolume(int vol) {
        _currentTrackVolume = vol;
    }

    public static void PlayMidi(byte[] data, JPlayer owner) {
        int token;
        lock (_lock) {
            _playToken++;
            token = _playToken;
            _currentOwner = owner;
            EnsureDevice();
            if (_hMidi != IntPtr.Zero) midiOutReset(_hMidi);
        }

        Thread t = new Thread(() => RunSequencer(data, owner, token));
        t.IsBackground = true;
        t.Start();
    }

    private static void RunSequencer(byte[] data, JPlayer owner, int token) {
        try {
            int division;
            List<MidiEvent> events = ParseSmf(data, out division);
            if (events == null || events.Count == 0) return;

            int tempoUsPerBeat = 500000; // 120 BPM default
            long lastTick = 0;

            for (int i = 0; i < events.Count; i++) {
                if (_playToken != token || JPlayer.GlobalMute) break;
                MidiEvent ev = events[i];
                long deltaTicks = ev.Tick - lastTick;
                if (deltaTicks > 0 && division > 0) {
                    double ms = (deltaTicks * (double)tempoUsPerBeat) / (division * 1000.0);
                    if (ms >= 1.0) {
                        int sleepMs = (int)ms;
                        int waited = 0;
                        while (waited < sleepMs && _playToken == token && !JPlayer.GlobalMute) {
                            int step = Math.Min(15, sleepMs - waited);
                            Thread.Sleep(step);
                            waited += step;
                        }
                    }
                }
                if (_playToken != token || JPlayer.GlobalMute) break;
                lastTick = ev.Tick;

                if (ev.TempoUs > 0) {
                    tempoUsPerBeat = ev.TempoUs;
                } else if (ev.Status != 0 && _hMidi != IntPtr.Zero) {
                    int d2 = ev.Data2;
                    int cmd = ev.Status & 0xF0;
                    if (cmd == 0x90 && d2 > 0) {
                        int effVol = (_currentTrackVolume * JPlayer.MasterVolume) / 100;
                        d2 = Math.Max(1, Math.Min(127, (d2 * effVol) / 100));
                    }
                    int msg = (ev.Status & 0xFF) | ((ev.Data1 & 0x7F) << 8) | ((d2 & 0x7F) << 16);
                    lock (_lock) {
                        if (_playToken == token && _hMidi != IntPtr.Zero) {
                            midiOutShortMsg(_hMidi, msg);
                        }
                    }
                }
            }
        } catch {
        } finally {
            if (_playToken == token && owner != null) {
                owner.OnPlaybackFinished();
            }
        }
    }

    private static List<MidiEvent> ParseSmf(byte[] data, out int division) {
        division = 480;
        if (data.Length < 14) return null;
        if (data[0] != 'M' || data[1] != 'T' || data[2] != 'h' || data[3] != 'd') return null;
        int hdrLen = (data[4] << 24) | (data[5] << 16) | (data[6] << 8) | data[7];
        int nTracks = (data[10] << 8) | data[11];
        division = (data[12] << 8) | data[13];
        int pos = 8 + hdrLen;

        List<MidiEvent> all = new List<MidiEvent>();
        for (int trk = 0; trk < nTracks && pos + 8 <= data.Length; trk++) {
            if (data[pos] != 'M' || data[pos + 1] != 'T' || data[pos + 2] != 'r' || data[pos + 3] != 'k') break;
            int trkLen = (data[pos + 4] << 24) | (data[pos + 5] << 16) | (data[pos + 6] << 8) | data[pos + 7];
            pos += 8;
            int trkEnd = Math.Min(data.Length, pos + trkLen);
            int p = pos;
            long absTick = 0;
            int runningStatus = 0;

            while (p < trkEnd) {
                long delta = ReadVarLen(data, ref p, trkEnd);
                absTick += delta;
                if (p >= trkEnd) break;

                int b = data[p];
                if (b == 0xFF) { // Meta event
                    p++;
                    if (p >= trkEnd) break;
                    int metaType = data[p++];
                    int metaLen = (int)ReadVarLen(data, ref p, trkEnd);
                    if (metaType == 0x51 && metaLen == 3 && p + 3 <= trkEnd) {
                        int tempo = (data[p] << 16) | (data[p + 1] << 8) | data[p + 2];
                        all.Add(new MidiEvent { Tick = absTick, TempoUs = tempo });
                    }
                    p += metaLen;
                } else if (b == 0xF0 || b == 0xF7) { // SysEx
                    p++;
                    int sysLen = (int)ReadVarLen(data, ref p, trkEnd);
                    p += sysLen;
                } else {
                    int status;
                    if ((b & 0x80) != 0) {
                        status = b;
                        runningStatus = b;
                        p++;
                    } else {
                        status = runningStatus;
                    }
                    int cmd = status & 0xF0;
                    if (cmd == 0xC0 || cmd == 0xD0) {
                        int d1 = p < trkEnd ? data[p++] : 0;
                        all.Add(new MidiEvent { Tick = absTick, Status = status, Data1 = d1, Data2 = 0 });
                    } else {
                        int d1 = p < trkEnd ? data[p++] : 0;
                        int d2 = p < trkEnd ? data[p++] : 0;
                        all.Add(new MidiEvent { Tick = absTick, Status = status, Data1 = d1, Data2 = d2 });
                    }
                }
            }
            pos = trkEnd;
        }
        all.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        return all;
    }

    private static long ReadVarLen(byte[] data, ref int p, int end) {
        long val = 0;
        while (p < end) {
            int b = data[p++];
            val = (val << 7) | (uint)(b & 0x7F);
            if ((b & 0x80) == 0) break;
        }
        return val;
    }
}
