using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

/// <summary>
/// Manages external HD / 4K upscaled PNG asset packs placed in the "assets_hd" folder.
/// Maps each of the 50 original PNGs inside PrehistoricTribes-240.jar by content hash
/// so any PNG dropped into assets_hd with the same filename is rendered natively at full HD/4K
/// with zero runtime pixel-mashing and zero UI lag.
/// </summary>
public static class HdAssetPack {
    private static readonly object _initLock = new object();
    private static bool _initialized = false;
    private static string _initializedBaseDir = null;

    // Maps 64-bit FNV-1a hash of original embedded PNG bytes -> logical asset filename (e.g. "pi0_00.png")
    private static readonly Dictionary<ulong, string> _hashToName = new Dictionary<ulong, string>();
    // Maps resource name (e.g. "l0", "l2") -> filename (e.g. "l0.png", "l2.png")
    private static readonly Dictionary<string, string> _resToName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    // Maps filename (e.g. "pi0_00.png") -> full path inside assets_hd/ (supports subfolders too!)
    private static readonly Dictionary<string, string> _nameToHdPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public static string HdDir { get; private set; }
    public static int TotalAssets { get; private set; }
    public static int LoadedHdFileCount { get; private set; }
    /// <summary>
    /// Internal HD render scale (1 = classic crisp pixel art, 2..4 = native HD/4K composite buffer).
    /// Automatically detected from the upscaled PNGs present in assets_hd/.
    /// </summary>
    public static int RenderScale { get; private set; }

    public static bool HasHdAssets { get { return LoadedHdFileCount > 0 && RenderScale > 1; } }

    /// <summary>
    /// Full-screen backdrop assets that may be replaced with a TRUE 16:9 widescreen picture.
    /// When the replacement PNG is wide (aspect >= 1.5) while the original is portrait, the engine keeps drawing
    /// the classic 240x320 layer (progress bar, text, buttons) but the 16:9 picture is rendered full-bleed behind it
    /// across the entire widescreen canvas (no squashing, no pixel-art side filler).
    /// To make another full-screen picture behave the same way, just add its filename here (e.g. "l3.png").
    /// </summary>
    public static readonly HashSet<string> WideBackdropAssets =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "l2.png" };

    public static bool IsWideBackdropCandidate(string assetName, int origW, int origH, int hdW, int hdH) {
        if (string.IsNullOrEmpty(assetName) || !WideBackdropAssets.Contains(assetName)) return false;
        if (origW <= 0 || origH <= 0 || hdW <= 0 || hdH <= 0) return false;
        double origAspect = (double)origW / origH;
        double hdAspect = (double)hdW / hdH;
        return hdAspect >= 1.5 && origAspect < 1.2;
    }

    public static void Initialize() {
        lock (_initLock) {
            if (_initialized && TotalAssets > 0 && string.Equals(_initializedBaseDir, JRuntime.BaseDir, StringComparison.OrdinalIgnoreCase)) return;
            _initialized = true;
            _initializedBaseDir = JRuntime.BaseDir;
            RenderScale = 1;
            LoadedHdFileCount = 0;
            TotalAssets = 0;

            HdDir = Path.Combine(JRuntime.BaseDir, "assets_hd");
            _hashToName.Clear();
            _resToName.Clear();
            _nameToHdPath.Clear();

            // Recursively index all PNGs placed in assets_hd/ (supports flat files or categorized subfolders)
            if (Directory.Exists(HdDir)) {
                try {
                    foreach (string fullPath in Directory.GetFiles(HdDir, "*.png", SearchOption.AllDirectories)) {
                        string fn = Path.GetFileName(fullPath);
                        if (!string.IsNullOrEmpty(fn)) _nameToHdPath[fn] = fullPath;
                    }
                } catch { }
            }

            string[] containers = { "icon.png", "l0", "l1", "l2", "l3", "pi0", "pi8", "pi9" };
            int maxDetectedScale = 1;

            foreach (string container in containers) {
                byte[] data = JRuntime.LoadResourceBytes(container);
                if (data == null || data.Length < 16) continue;

                int idx = 0;
                int pos = 0;
                while (pos <= data.Length - 8) {
                    if (data[pos] == 0x89 && data[pos + 1] == 0x50 && data[pos + 2] == 0x4E && data[pos + 3] == 0x47 &&
                        data[pos + 4] == 0x0D && data[pos + 5] == 0x0A && data[pos + 6] == 0x1A && data[pos + 7] == 0x0A) {
                        int end = pos + 8;
                        while (end <= data.Length - 12) {
                            int chunkLen = (data[end] << 24) | (data[end + 1] << 16) | (data[end + 2] << 8) | data[end + 3];
                            bool isIend = (data[end + 4] == 0x49 && data[end + 5] == 0x45 && data[end + 6] == 0x4E && data[end + 7] == 0x44);
                            end += 12 + chunkLen;
                            if (isIend) break;
                        }
                        if (end > data.Length) end = data.Length;
                        int len = end - pos;

                        string fname;
                        if (container.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) fname = container;
                        else if (container.StartsWith("l", StringComparison.OrdinalIgnoreCase)) fname = container + ".png";
                        else fname = string.Format("{0}_{1:D2}.png", container, idx);

                        ulong h = ComputeFnv1a64(data, pos, len);
                        _hashToName[h] = fname;
                        if (idx == 0) _resToName[container] = fname;

                        TotalAssets++;

                        // Check if user placed an upscaled replacement in assets_hd/ (root or subfolder)
                        string hdPath;
                        if (_nameToHdPath.TryGetValue(fname, out hdPath) && File.Exists(hdPath)) {
                            LoadedHdFileCount++;
                            try {
                                int origW = ReadPngWidth(data, pos, len);
                                int hdW = ReadPngWidthFromFile(hdPath);
                                if (origW > 0 && hdW > origW) {
                                    int s = (int)Math.Round((double)hdW / origW);
                                    if (s > maxDetectedScale) maxDetectedScale = s;
                                }
                            } catch { }
                        }

                        idx++;
                        pos = end;
                    } else {
                        pos++;
                    }
                }
            }

            if (LoadedHdFileCount > 0) {
                // Clamp render canvas to 2x..4x (4x on 528x320 = 2112x1280; 8x PNGs supersample cleanly into 4x!)
                RenderScale = Math.Max(2, Math.Min(4, maxDetectedScale));
            }
        }
    }

    public static string ResolveAssetName(byte[] originalPngBytes, string resourceHint) {
        if (!_initialized) Initialize();
        if (originalPngBytes != null && originalPngBytes.Length > 8) {
            ulong h = ComputeFnv1a64(originalPngBytes, 0, originalPngBytes.Length);
            string name;
            if (_hashToName.TryGetValue(h, out name)) return name;
        }
        if (!string.IsNullOrEmpty(resourceHint)) {
            string clean = resourceHint.Replace('\\', '/').TrimStart('/');
            string name;
            if (_resToName.TryGetValue(clean, out name)) return name;
        }
        return null;
    }

    /// <summary>
    /// Loads the user's upscaled PNG from assets_hd/ as a fast premultiplied Format32bppPArgb Bitmap.
    /// Returns null if no custom HD file exists for this asset.
    /// </summary>
    public static Bitmap TryLoadHdBitmap(string assetFileName) {
        if (!_initialized) Initialize();
        if (string.IsNullOrEmpty(assetFileName)) return null;
        string path;
        if (!_nameToHdPath.TryGetValue(assetFileName, out path) || !File.Exists(path)) return null;

        try {
            byte[] fileBytes = File.ReadAllBytes(path);
            using (var ms = new MemoryStream(fileBytes))
            using (var src = new Bitmap(ms)) {
                return ConvertToPArgb(src);
            }
        } catch {
            return null;
        }
    }

    public static Bitmap ConvertToPArgb(Bitmap src) {
        Bitmap pargb = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(pargb)) {
            g.CompositingMode = CompositingMode.SourceCopy;
            g.DrawImage(src, 0, 0, src.Width, src.Height);
        }
        return pargb;
    }

    private static ulong ComputeFnv1a64(byte[] buf, int offset, int length) {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong hash = offsetBasis;
        int end = offset + length;
        for (int i = offset; i < end; i++) {
            hash ^= buf[i];
            hash *= prime;
        }
        return hash;
    }

    private static int ReadPngWidth(byte[] buf, int offset, int length) {
        if (length < 24) return 0;
        return (buf[offset + 16] << 24) | (buf[offset + 17] << 16) | (buf[offset + 18] << 8) | buf[offset + 19];
    }

    private static int ReadPngWidthFromFile(string path) {
        byte[] hdr = new byte[24];
        using (var fs = File.OpenRead(path)) {
            if (fs.Read(hdr, 0, 24) < 24) return 0;
        }
        return ReadPngWidth(hdr, 0, 24);
    }
}
