using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

public enum WidescreenOverlayKind {
    None = 0,
    Story = 1,
    Dialogue = 2,
    NewGameSlotPicker = 3
}

/// <summary>
/// Renders full 16:9 PC Remaster presentations for:
///   1. Story Chronicle screens (f_Q__B == 18): framed HD illustration + wide parchment scroll text
///   2. In-Game Character Dialogues (f_Q__B == 20, or f_Q__B == 17 with active speaker):
///      neat HD face portrait + wide parchment speech bubble over the unobstructed 16:9 valley map
///   3. New Game 10-Slot Picker (replaces the J2ME single-slot "Data will be wiped!" warning)
/// </summary>
public sealed class WidescreenOverlayUi : IDisposable {
    private struct SlotCardHit {
        public int Slot;
        public bool Exists;
        public Rectangle CardRect;
        public Rectangle ActionRect;
    }

    // Reverse lookup table from J2ME glyph byte -> character (built once per language)
    private static char[] _glyphToChar;
    private static int _glyphMapLang = -999;

    // Live UI state
    private WidescreenOverlayKind _activeKind = WidescreenOverlayKind.None;
    private int _lastContentKey = int.MinValue;
    private int _textScrollPx = 0;
    private int _textMaxScrollPx = 0;
    private Rectangle _textViewRect = Rectangle.Empty;
    private Rectangle _panelRect = Rectangle.Empty;
    private Rectangle _continueBtnRect = Rectangle.Empty;
    private Rectangle _backBtnRect = Rectangle.Empty;
    private Rectangle _confirmYesRect = Rectangle.Empty;
    private Rectangle _confirmNoRect = Rectangle.Empty;
    private readonly List<SlotCardHit> _slotHits = new List<SlotCardHit>();
    private List<SaveSlotInfo> _cachedSlots;
    private int _confirmOverwriteSlot = -1;
    private string _hoveredKey = null;

    // Manual override for Freeplay/Campaign New Game when no native wipe dialog fires
    private bool _manualSlotPickerOpen = false;
    private bool _manualPickerIsFreeplay = false;

    // Thread-safe GDI+ bitmap cache for Story illustrations (owned clone baked on game thread)
    private readonly object _storyBmpLock = new object();
    private JImage _lastStoryJImg = null;
    private Bitmap _storyFallbackBmp = null;
    private Bitmap _cachedStoryBgBmp = null;
    private int _cachedStoryBgKey = int.MinValue;
    private Size _cachedStoryBgSize = Size.Empty;

    // Pixel-art Story UI sprites loaded from ui_assets/
    private Bitmap _storyBackdropArt;
    private Bitmap _storyWoodFrame;
    private Bitmap _storyStoneFrame;
    private Bitmap _storyBoneScroll;
    private Bitmap _storyTitlePlaque;
    private Bitmap _storyChapterBone;
    private RectangleF _storyFrameAperture = new RectangleF(0.145f, 0.205f, 0.710f, 0.560f);

    // Fonts & formats
    private readonly Font _storyTitleFont = new Font("Segoe UI", 16f, FontStyle.Bold);
    private readonly Font _storyDisplayFont = new Font("Impact", 19f, FontStyle.Regular);
    private readonly Font _storyTitleLgFont = new Font("Impact", 25f, FontStyle.Regular);
    private readonly Font _storyPageFont = new Font("Segoe UI", 10.75f, FontStyle.Bold);
    private readonly Font _storyBodyFont = new Font("Segoe UI", 12f, FontStyle.Bold);
    private readonly Font _storySerifFont = new Font("Georgia", 14.25f, FontStyle.Regular);
    private readonly Font _storySerifHintFont = new Font("Georgia", 8.5f, FontStyle.Regular);
    private readonly Font _storyContinueFont = new Font("Impact", 17.5f, FontStyle.Regular);
    private readonly Font _speakerNameFont = new Font("Segoe UI", 10.5f, FontStyle.Bold);
    private readonly Font _dialogBodyFont = new Font("Segoe UI", 12.5f, FontStyle.Bold);
    private readonly Font _btnFont = new Font("Segoe UI", 10.5f, FontStyle.Bold);
    private readonly Font _hintFont = new Font("Segoe UI", 8.5f, FontStyle.Regular);
    private readonly Font _slotTitleFont = new Font("Segoe UI", 9.5f, FontStyle.Bold);
    private readonly Font _slotSubFont = new Font("Segoe UI", 8.0f, FontStyle.Regular);
    private readonly Font _slotBadgeFont = new Font("Segoe UI", 8.25f, FontStyle.Bold);
    private readonly StringFormat _centerFmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
    private readonly StringFormat _leftCenterFmt = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter };

    public WidescreenOverlayKind ActiveKind { get { return _activeKind; } }
    public bool IsActive { get { return _activeKind != WidescreenOverlayKind.None; } }
    public bool IsManualSlotPickerOpen { get { return _manualSlotPickerOpen; } }
    public string HoveredKey { get { return _hoveredKey; } }
    public int ConfirmOverwriteSlot { get { return _confirmOverwriteSlot; } }

    public Action<int, bool> OnNewGameSlotChosen; // (slot, isFreeplay)
    public Action OnNewGamePickerCancelled;

    public WidescreenOverlayUi() {
        LoadStoryUiAssets();
    }

    private void LoadStoryUiAssets() {
        string dir = Path.Combine(JRuntime.BaseDir, "ui_assets");
        _storyBackdropArt = TryLoadUiPng(Path.Combine(dir, "story_backdrop_16x9.png"));
        _storyWoodFrame = TryLoadUiPng(Path.Combine(dir, "story_wood_frame.png"));
        _storyStoneFrame = TryLoadUiPng(Path.Combine(dir, "story_stone_frame.png"));
        _storyBoneScroll = TryLoadUiPng(Path.Combine(dir, "story_bone_scroll.png"));
        _storyTitlePlaque = TryLoadUiPng(Path.Combine(dir, "story_title_plaque.png"));
        _storyChapterBone = TryLoadUiPng(Path.Combine(dir, "story_chapter_bone.png"));
        if (_storyStoneFrame != null) {
            _storyFrameAperture = DetectInnerTransparentAperture(_storyStoneFrame);
        }
    }

    private static RectangleF DetectInnerTransparentAperture(Bitmap bmp) {
        RectangleF fallback = new RectangleF(0.145f, 0.205f, 0.710f, 0.560f);
        if (bmp == null || bmp.Width < 32 || bmp.Height < 32) return fallback;
        int w = bmp.Width;
        int h = bmp.Height;
        int cx = w / 2;
        int cy = h / 2;
        if (bmp.GetPixel(cx, cy).A >= 40) return fallback;

        int lx = cx, rx = cx, ty = cy, by = cy;
        while (lx > 0 && bmp.GetPixel(lx - 1, cy).A < 40) lx--;
        while (rx < w - 1 && bmp.GetPixel(rx + 1, cy).A < 40) rx++;
        while (ty > 0 && bmp.GetPixel(cx, ty - 1).A < 40) ty--;
        while (by < h - 1 && bmp.GetPixel(cx, by + 1).A < 40) by++;

        int ow = rx - lx + 1;
        int oh = by - ty + 1;
        if (ow < w * 0.35 || oh < h * 0.25) return fallback;

        // Overlap 1.2% underneath the inner stone bars/vines so live art fits snugly with zero background gap
        float padX = w * 0.012f;
        float padY = h * 0.012f;
        float nx = Math.Max(0.05f, (lx - padX) / w);
        float ny = Math.Max(0.05f, (ty - padY) / h);
        float nr = Math.Min(0.95f, (rx + 1 + padX) / w);
        float nb = Math.Min(0.95f, (by + 1 + padY) / h);
        return new RectangleF(nx, ny, Math.Max(0.25f, nr - nx), Math.Max(0.20f, nb - ny));
    }

    private static Bitmap TryLoadUiPng(string path) {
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
        lock (_storyBmpLock) {
            if (_storyFallbackBmp != null) { _storyFallbackBmp.Dispose(); _storyFallbackBmp = null; }
            _lastStoryJImg = null;
        }
        if (_cachedStoryBgBmp != null) { _cachedStoryBgBmp.Dispose(); _cachedStoryBgBmp = null; }
        if (_storyBackdropArt != null) { _storyBackdropArt.Dispose(); _storyBackdropArt = null; }
        if (_storyWoodFrame != null) { _storyWoodFrame.Dispose(); _storyWoodFrame = null; }
        if (_storyStoneFrame != null) { _storyStoneFrame.Dispose(); _storyStoneFrame = null; }
        if (_storyBoneScroll != null) { _storyBoneScroll.Dispose(); _storyBoneScroll = null; }
        if (_storyTitlePlaque != null) { _storyTitlePlaque.Dispose(); _storyTitlePlaque = null; }
        if (_storyChapterBone != null) { _storyChapterBone.Dispose(); _storyChapterBone = null; }
        _storyTitleFont.Dispose();
        _storyDisplayFont.Dispose();
        _storyTitleLgFont.Dispose();
        _storyPageFont.Dispose();
        _storyBodyFont.Dispose();
        _storySerifFont.Dispose();
        _storySerifHintFont.Dispose();
        _storyContinueFont.Dispose();
        _speakerNameFont.Dispose();
        _dialogBodyFont.Dispose();
        _btnFont.Dispose();
        _hintFont.Dispose();
        _slotTitleFont.Dispose();
        _slotSubFont.Dispose();
        _slotBadgeFont.Dispose();
        _centerFmt.Dispose();
        _leftCenterFmt.Dispose();
    }

    public void OpenManualSlotPicker(bool isFreeplay) {
        _manualSlotPickerOpen = true;
        _manualPickerIsFreeplay = isFreeplay;
        _confirmOverwriteSlot = -1;
        _cachedSlots = SaveSlotManager.ListAllSlots();
    }

    public void CloseManualSlotPicker() {
        _manualSlotPickerOpen = false;
        _confirmOverwriteSlot = -1;
    }

    public void InvalidateSlots() {
        _cachedSlots = null;
    }

    /// <summary>
    /// Determines which 16:9 overlay should replace the narrow classic 240x320 screen.
    /// </summary>
    public WidescreenOverlayKind ResolveOverlayKind(f fInst, bool widescreenMode) {
        if (!widescreenMode || fInst == null || fInst.f_v__B == 1) {
            _manualSlotPickerOpen = false;
            return WidescreenOverlayKind.None;
        }
        if (_manualSlotPickerOpen) {
            return WidescreenOverlayKind.NewGameSlotPicker;
        }
        int q = (int)fInst.f_Q__B;
        if (q == 16 && fInst.f_v__I == 62) {
            return WidescreenOverlayKind.NewGameSlotPicker;
        }
        if (q == 18 && fInst.f_aj__B > 0 && fInst.f_v__I >= 71) {
            return WidescreenOverlayKind.Story;
        }
        if (q == 20 && fInst.f_v__I >= 0) {
            return WidescreenOverlayKind.Dialogue;
        }
        if (q == 17 && fInst.f_aP__I == 0 && fInst.f_al__B != 0 && fInst.f_v__I >= 0) {
            return WidescreenOverlayKind.Dialogue;
        }
        return WidescreenOverlayKind.None;
    }

    public static bool IsStoryScreen(f fInst, bool widescreenMode) {
        return widescreenMode && fInst != null && fInst.f_v__B != 1 && fInst.f_Q__B == 18 && fInst.f_aj__B > 0 && fInst.f_v__I >= 71;
    }

    public static bool IsDialogueScreen(f fInst, bool widescreenMode) {
        if (!widescreenMode || fInst == null || fInst.f_v__B == 1 || fInst.f_v__I < 0) return false;
        if (fInst.f_Q__B == 20) return true;
        if (fInst.f_Q__B == 17 && fInst.f_aP__I == 0 && fInst.f_al__B != 0) return true;
        return false;
    }

    public bool IsNewGameSlotPickerActive(f fInst, bool widescreenMode) {
        if (!widescreenMode || fInst == null || fInst.f_v__B == 1) return false;
        return _manualSlotPickerOpen || (fInst.f_Q__B == 16 && fInst.f_v__I == 62);
    }

    /// <summary>
    /// Ensures the active dialogue character's HD portrait is queued on the game thread.
    /// </summary>
    public static int GetDialogueSpeakerUnitId(f fInst) {
        if (fInst == null) return 0;
        int uId = fInst.f_am__B & 0xFF;
        if (uId >= 51 && fInst.f_q__B <= 2) uId = 51;
        return uId;
    }

    /// <summary>
    /// Returns the speaker's authentic close-up FACE portrait index (f_d__Arr_S[58] / f_e__Arr_B[2727 + uId]).
    /// </summary>
    public static int GetDialogueSpeakerFaceIndex(f fInst) {
        if (fInst == null) return -1;
        int uId = GetDialogueSpeakerUnitId(fInst);
        if (uId >= 1 && fInst.f_e__Arr_B != null && 2727 + uId < fInst.f_e__Arr_B.Length) {
            int fIdx = fInst.f_e__Arr_B[2727 + uId] & 0xFF;
            if (fIdx >= 0 && fIdx <= 120) return fIdx;
        }
        if (fInst.f_d__Arr_S != null && fInst.f_d__Arr_S.Length > 58 && fInst.f_d__Arr_S[58] >= 0) {
            return fInst.f_d__Arr_S[58];
        }
        return -1;
    }

    // ---- Authentic J2ME String Table Decoder ----

    private static void MapGlyph(sbyte[] tbl, int mapBase, int ch, char[] rev) {
        if (mapBase + ch < 0 || mapBase + ch >= tbl.Length) return;
        int g = tbl[mapBase + ch] & 0xFF;
        if (g < 256 && g != 127 && rev[g] == '\0') {
            rev[g] = (char)ch;
        }
    }

    private static void EnsureGlyphReverseMap(f fInst) {
        int curLang = (int)f.f_a__B;
        if (_glyphToChar != null && _glyphMapLang == curLang) return;
        if (fInst == null || fInst.f_a__Arr_B == null || fInst.f_a__Arr_S == null || fInst.f_a__Arr_S.Length <= 280) return;

        int mapBase = fInst.f_a__Arr_S[280];
        if (mapBase < 0 || mapBase + 128 > fInst.f_a__Arr_B.Length) return;

        char[] rev = new char[256];
        // Pass 1: Uppercase A-Z and digits 0-9 FIRST so unmapped symbols (e.g. '"') never hijack glyph 0 ('A')!
        for (int ch = 'A'; ch <= 'Z'; ch++) MapGlyph(fInst.f_a__Arr_B, mapBase, ch, rev);
        for (int ch = '0'; ch <= '9'; ch++) MapGlyph(fInst.f_a__Arr_B, mapBase, ch, rev);
        // Pass 2: Standard prose punctuation
        const string punct = " .!?',-:;()/%+\"";
        for (int i = 0; i < punct.Length; i++) MapGlyph(fInst.f_a__Arr_B, mapBase, punct[i], rev);
        // Pass 3: Lowercase & remaining printable ASCII
        for (int ch = 'a'; ch <= 'z'; ch++) MapGlyph(fInst.f_a__Arr_B, mapBase, ch, rev);
        for (int ch = 33; ch < 127; ch++) MapGlyph(fInst.f_a__Arr_B, mapBase, ch, rev);
        // Pass 4: Extended Latin-1 (for accented characters in other languages)
        for (int ch = 128; ch < 256; ch++) MapGlyph(fInst.f_a__Arr_B, mapBase, ch, rev);
        rev[127] = ' ';
        _glyphToChar = rev;
        _glyphMapLang = curLang;
    }

    public static string DecodeBank0String(f fInst, int strId) {
        if (fInst == null || fInst.f_a__Lc_ == null || strId < 0) return "";
        EnsureGlyphReverseMap(fInst);
        if (_glyphToChar == null) return "";

        c textMgr = fInst.f_a__Lc_;
        if (textMgr.f_a__Arr_Arr_B == null || textMgr.f_a__Arr_Arr_S == null) return "";
        sbyte[] bytes = textMgr.f_a__Arr_Arr_B[0] as sbyte[];
        short[] offs = textMgr.f_a__Arr_Arr_S[0] as short[];
        if (bytes == null || offs == null || strId + 1 >= offs.Length) return "";

        int start = offs[strId] & 0xFFFF;
        int end = offs[strId + 1] & 0xFFFF;
        return DecodeGlyphSlice(bytes, start, end);
    }

    public static string DecodeBank1String(f fInst, int textId) {
        if (fInst == null || fInst.f_a__Lc_ == null || textId < 0) return "";
        EnsureGlyphReverseMap(fInst);
        if (_glyphToChar == null) return "";

        c textMgr = fInst.f_a__Lc_;
        if (textMgr.f_a__Arr_Arr_B == null || textMgr.f_a__Arr_Arr_S == null) return "";
        if (textMgr.f_a__Arr_Arr_B.Length < 2 || textMgr.f_a__Arr_Arr_S.Length < 2) return "";

        int idx = textId;
        if (idx >= 71 && textMgr.f_a__Arr_S != null && textMgr.f_a__Arr_S.Length > 309 && textMgr.f_a__Arr_B != null) {
            int offIdx = textMgr.f_a__Arr_S[309] + textMgr.f_g__I;
            if (offIdx >= 0 && offIdx < textMgr.f_a__Arr_B.Length) {
                idx += (textMgr.f_a__Arr_B[offIdx] & 0xFF);
            }
        }

        sbyte[] bytes = textMgr.f_a__Arr_Arr_B[1] as sbyte[];
        short[] offs = textMgr.f_a__Arr_Arr_S[1] as short[];
        if (bytes == null || offs == null || idx < 0 || idx + 1 >= offs.Length) return "";

        int start = offs[idx] & 0xFFFF;
        int end = offs[idx + 1] & 0xFFFF;
        return DecodeGlyphSlice(bytes, start, end);
    }

    private static string DecodeGlyphSlice(sbyte[] bytes, int start, int end) {
        if (bytes == null || start < 0 || end <= start || end > bytes.Length) return "";
        var sb = new StringBuilder(end - start);
        for (int p = start; p < end; p++) {
            int g = bytes[p] & 0xFF;
            // Control marker: 126 or '*' (42) followed by special icon/break code
            if (g == 126) {
                if (sb.Length > 0 && sb[sb.Length - 1] != '\n') sb.Append('\n');
                continue;
            }
            if (g == 127) {
                sb.Append(' ');
                continue;
            }
            if (g == 42 && p + 1 < end) {
                int next = bytes[p + 1] & 0xFF;
                if (next >= 90 && next < 112) {
                    // Embedded inline control/icon token in J2ME text: skip cleanly
                    p++;
                    continue;
                }
            }
            if (g >= 90 && g < 126) {
                // Inline sprite glyph token (e.g. button icon)
                continue;
            }
            char ch = _glyphToChar[g];
            if (ch != '\0') sb.Append(ch);
        }
        // Collapse accidental double spaces while preserving intentional line breaks
        string raw = sb.ToString().Trim();
        while (raw.Contains("  ")) raw = raw.Replace("  ", " ");
        return raw;
    }

    /// <summary>
    /// Converts ALL-CAPS J2ME script into clean, natural sentence-case prose for easier reading
    /// on wide PC monitors while keeping character names & emphasis readable.
    /// </summary>
    private static string FormatReadableProse(string text) {
        if (string.IsNullOrEmpty(text)) return "";
        // If text already contains lowercase letters, leave as-is
        bool hasLower = false;
        for (int i = 0; i < text.Length; i++) {
            if (char.IsLower(text[i])) { hasLower = true; break; }
        }
        if (hasLower) return text;

        var sb = new StringBuilder(text.Length);
        bool capNext = true;
        for (int i = 0; i < text.Length; i++) {
            char ch = text[i];
            if (char.IsLetter(ch)) {
                // Keep standalone "I" and "I'M" / "I'LL" / "I'VE" / "I'D" capitalized
                bool prevBoundary = (i == 0 || !char.IsLetter(text[i - 1]));
                bool nextStandaloneI = (ch == 'I' && prevBoundary &&
                    (i + 1 >= text.Length || !char.IsLetter(text[i + 1]) || text[i + 1] == '\''));
                if (capNext || nextStandaloneI) {
                    sb.Append(char.ToUpperInvariant(ch));
                    capNext = false;
                } else {
                    sb.Append(char.ToLowerInvariant(ch));
                }
            } else {
                sb.Append(ch);
                if (ch == '.' || ch == '!' || ch == '?' || ch == '\n') {
                    capNext = true;
                }
            }
        }
        return sb.ToString();
    }

    private static string GetSpeakerDisplayName(f fInst) {
        if (fInst == null) return "TRIBESMAN";
        if (fInst.f_d__Arr_S != null && fInst.f_d__Arr_S.Length > 57) {
            int nameId = fInst.f_d__Arr_S[57];
            string decoded = DecodeBank0String(fInst, nameId);
            if (!string.IsNullOrEmpty(decoded)) return decoded.ToUpperInvariant();
        }
        int uId = GetDialogueSpeakerUnitId(fInst);
        if (fInst.f_a__Arr_Arr_S != null && fInst.f_a__Arr_Arr_S.Length > 0) {
            short[] s0 = fInst.f_a__Arr_Arr_S[0] as short[];
            if (s0 != null && s0.Length > 17 && s0[17] == uId) return "CHIEF";
        }
        return "TRIBESMAN";
    }

    private static string GetStoryTitle(f fInst) {
        if (fInst == null) return "CHRONICLE";
        if (fInst.f_d__Arr_S != null && fInst.f_d__Arr_S.Length > 62) {
            int titleId = fInst.f_d__Arr_S[62];
            string decoded = DecodeBank0String(fInst, titleId);
            if (!string.IsNullOrEmpty(decoded)) return decoded.ToUpperInvariant();
        }
        return "PREHISTORIC CHRONICLE";
    }

    public void CacheStoryIllustrationOnGameThread(f fInst) {
        if (fInst == null || fInst.f_a__Arr_Arr_Ljavax_microedition_lcdui_Image_ == null) return;
        if (fInst.f_a__Arr_Arr_Ljavax_microedition_lcdui_Image_.Length <= 2) return;
        object[] grp = fInst.f_a__Arr_Arr_Ljavax_microedition_lcdui_Image_[2] as object[];
        if (grp == null || grp.Length == 0) return;
        JImage jImg = grp[0] as JImage;
        if (jImg == null) return;

        lock (_storyBmpLock) {
            if (_lastStoryJImg == jImg && _storyFallbackBmp != null) return;
        }

        Bitmap cloned = null;
        if (jImg.HdBitmap != null && jImg.HdBitmap.Width > 0 && jImg.HdBitmap.Height > 0) {
            int w = jImg.HdBitmap.Width;
            int h = jImg.HdBitmap.Height;
            cloned = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            using (var cg = Graphics.FromImage(cloned)) {
                cg.CompositingMode = CompositingMode.SourceCopy;
                cg.DrawImage(jImg.HdBitmap, 0, 0, w, h);
            }
        } else if (jImg.Pixels != null && jImg.Width > 0 && jImg.Height > 0 && jImg.Pixels.Length >= jImg.Width * jImg.Height) {
            cloned = new Bitmap(jImg.Width, jImg.Height, PixelFormat.Format32bppArgb);
            BitmapData bd = cloned.LockBits(new Rectangle(0, 0, jImg.Width, jImg.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try {
                Marshal.Copy(jImg.Pixels, 0, bd.Scan0, jImg.Width * jImg.Height);
            } finally {
                cloned.UnlockBits(bd);
            }
        }

        if (cloned != null) {
            lock (_storyBmpLock) {
                if (_storyFallbackBmp != null) { _storyFallbackBmp.Dispose(); }
                _storyFallbackBmp = cloned;
                _lastStoryJImg = jImg;
            }
        }
    }

    private Bitmap GetStoryIllustrationBitmap(f fInst) {
        if (fInst == null || fInst.f_a__Arr_Arr_Ljavax_microedition_lcdui_Image_ == null) return null;
        if (fInst.f_a__Arr_Arr_Ljavax_microedition_lcdui_Image_.Length <= 2) return null;
        object[] grp = fInst.f_a__Arr_Arr_Ljavax_microedition_lcdui_Image_[2] as object[];
        if (grp == null || grp.Length == 0) return null;
        JImage jImg = grp[0] as JImage;
        if (jImg == null) return null;

        lock (_storyBmpLock) {
            if (_lastStoryJImg == jImg && _storyFallbackBmp != null) return _storyFallbackBmp;
            if (jImg.HdBitmap == null && jImg.Pixels != null && jImg.Width > 0 && jImg.Height > 0 && jImg.Pixels.Length >= jImg.Width * jImg.Height) {
                Bitmap bmp = new Bitmap(jImg.Width, jImg.Height, PixelFormat.Format32bppArgb);
                BitmapData bd = bmp.LockBits(new Rectangle(0, 0, jImg.Width, jImg.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try {
                    Marshal.Copy(jImg.Pixels, 0, bd.Scan0, jImg.Width * jImg.Height);
                } finally {
                    bmp.UnlockBits(bd);
                }
                if (_storyFallbackBmp != null) { _storyFallbackBmp.Dispose(); }
                _storyFallbackBmp = bmp;
                _lastStoryJImg = jImg;
                return _storyFallbackBmp;
            }
            return null;
        }
    }

    // ---- Main Draw Entry Point ----

    public void Draw(Graphics g, Size clientSize, f fInst, PrehistoricHudMenu hudMenu, bool widescreenMode, float dpiScale) {
        _activeKind = ResolveOverlayKind(fInst, widescreenMode);
        _panelRect = Rectangle.Empty;
        _continueBtnRect = Rectangle.Empty;
        _backBtnRect = Rectangle.Empty;
        _confirmYesRect = Rectangle.Empty;
        _confirmNoRect = Rectangle.Empty;
        _textViewRect = Rectangle.Empty;
        _slotHits.Clear();

        if (_activeKind == WidescreenOverlayKind.None) {
            _lastContentKey = int.MinValue;
            _textScrollPx = 0;
            _textMaxScrollPx = 0;
            _confirmOverwriteSlot = -1;
            return;
        }

        if (dpiScale < 1.0f) dpiScale = 1.0f;

        var prevSmooth = g.SmoothingMode;
        var prevInterp = g.InterpolationMode;
        var prevPixel = g.PixelOffsetMode;
        var prevText = g.TextRenderingHint;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        if (_activeKind == WidescreenOverlayKind.Story) {
            DrawStoryOverlay(g, clientSize, fInst, hudMenu, dpiScale);
        } else if (_activeKind == WidescreenOverlayKind.Dialogue) {
            DrawDialogueOverlay(g, clientSize, fInst, hudMenu, dpiScale);
        } else if (_activeKind == WidescreenOverlayKind.NewGameSlotPicker) {
            DrawNewGameSlotPicker(g, clientSize, fInst, dpiScale);
        }

        g.SmoothingMode = prevSmooth;
        g.InterpolationMode = prevInterp;
        g.PixelOffsetMode = prevPixel;
        g.TextRenderingHint = prevText;
    }

    // ---- 1. 16:9 Prehistoric Illustrated Pixel-Art Storybook Chronicle ----

    private void DrawStoryOverlay(Graphics g, Size clientSize, f fInst, PrehistoricHudMenu hudMenu, float dpiScale) {
        if (clientSize.Width < 32 || clientSize.Height < 32) return;

        int contentKey = (18 << 20) ^ (fInst.f_v__I << 8) ^ (fInst.f_ak__B & 0xFF) ^ (fInst.f_o__B << 14);
        if (contentKey != _lastContentKey) {
            _lastContentKey = contentKey;
            _textScrollPx = 0;
        }

        string title = GetStoryTitle(fInst);
        int totalPages = Math.Max(1, (int)fInst.f_aj__B);
        int curPage = Math.Max(1, Math.Min(totalPages, (int)fInst.f_ak__B + 1));

        // 1. Compute centered stacked 16:9 storybook geometry (Title plaque + Chapter stone slab + Stone frame + Wide horizontal scroll + CONTINUE button)
        int topEdge = Math.Max(8, (int)Math.Round(clientSize.Height * 0.016));
        int titleW = Math.Max((int)Math.Round(300 * dpiScale), Math.Min((int)Math.Round(510 * dpiScale), (int)Math.Round(clientSize.Width * 0.345)));
        double titleAspect = (_storyTitlePlaque != null)
            ? ((double)_storyTitlePlaque.Width / Math.Max(1, _storyTitlePlaque.Height))
            : 4.465;
        int titleH = (int)Math.Round(titleW / titleAspect);
        int maxTitleH = Math.Max(58, (int)Math.Round(clientSize.Height * 0.135));
        if (titleH > maxTitleH) {
            titleH = maxTitleH;
            titleW = (int)Math.Round(titleH * titleAspect);
        }
        Rectangle titlePlaqueR = new Rectangle((clientSize.Width - titleW) / 2, topEdge, titleW, titleH);

        int cbW = Math.Max((int)Math.Round(138 * dpiScale), Math.Min((int)Math.Round(210 * dpiScale), (int)Math.Round(clientSize.Width * 0.145)));
        double cbAspect = (_storyChapterBone != null)
            ? ((double)_storyChapterBone.Width / Math.Max(1, _storyChapterBone.Height))
            : 3.263;
        int cbH = (int)Math.Round(cbW / cbAspect);
        int cbMarginRight = Math.Max(18, (int)Math.Round(clientSize.Width * 0.025));
        int cbTop = Math.Max(16, (int)Math.Round(clientSize.Height * 0.048));
        Rectangle cbR = new Rectangle(clientSize.Width - cbW - cbMarginRight, cbTop, cbW, cbH);

        int sideMargin = Math.Max(18, (int)Math.Round(clientSize.Width * 0.024));
        int footerH = Math.Max((int)Math.Round(34 * dpiScale), Math.Min((int)Math.Round(56 * dpiScale), (int)Math.Round(clientSize.Height * 0.062)));
        int scrollH = Math.Max((int)Math.Round(144 * dpiScale), Math.Min((int)Math.Round(228 * dpiScale), (int)Math.Round(clientSize.Height * 0.252)));
        int scrollW = Math.Min(clientSize.Width - sideMargin * 2, (int)Math.Round(clientSize.Width * 0.946));
        int scrollX = (clientSize.Width - scrollW) / 2;
        int scrollY = clientSize.Height - footerH - scrollH;
        Rectangle scrollR = new Rectangle(scrollX, scrollY, scrollW, scrollH);

        // Position carved stone frame cleanly between top stone title plaque (slight overlap on top bar) and bottom parchment banner
        Bitmap activeFrame = _storyStoneFrame ?? _storyWoodFrame;
        double frameAspect = (activeFrame != null)
            ? ((double)activeFrame.Width / Math.Max(1, activeFrame.Height))
            : 1.566;
        int frameTop = titlePlaqueR.Bottom - (int)Math.Round(titlePlaqueR.Height * 0.34);
        int frameBot = scrollR.Top + (int)Math.Round(clientSize.Height * 0.016);
        int frameH = Math.Max(170, frameBot - frameTop);
        int frameW = (int)Math.Round(frameH * frameAspect);
        int maxFrameW = (int)Math.Round(clientSize.Width * 0.61);
        if (frameW > maxFrameW) {
            frameW = maxFrameW;
            frameH = (int)Math.Round(frameW / frameAspect);
            frameTop = Math.Max(titlePlaqueR.Bottom - (int)Math.Round(titlePlaqueR.Height * 0.34), frameBot - frameH);
        }
        int frameX = (clientSize.Width - frameW) / 2;
        Rectangle frameR = new Rectangle(frameX, frameTop, frameW, frameH);

        RectangleF ap = (_storyStoneFrame != null) ? _storyFrameAperture : new RectangleF(0.115f, 0.165f, 0.76f, 0.675f);
        Rectangle artWinR = (activeFrame != null)
            ? new Rectangle(
                frameR.X + (int)Math.Round(frameR.Width * ap.X),
                frameR.Y + (int)Math.Round(frameR.Height * ap.Y),
                Math.Max(60, (int)Math.Round(frameR.Width * ap.Width)),
                Math.Max(40, (int)Math.Round(frameR.Height * ap.Height)))
            : frameR;

        // Bottom-right CONTINUE / BEGIN button overlapping the lower-right corner of the parchment banner
        int btnW = Math.Max((int)Math.Round(165 * dpiScale), Math.Min((int)Math.Round(240 * dpiScale), (int)Math.Round(clientSize.Width * 0.168)));
        int btnH = Math.Max((int)Math.Round(40 * dpiScale), Math.Min((int)Math.Round(56 * dpiScale), (int)Math.Round(clientSize.Height * 0.072)));
        int btnX = scrollR.Right - btnW - (int)Math.Round(clientSize.Width * 0.012);
        int btnY = clientSize.Height - btnH - Math.Max(8, (int)Math.Round(clientSize.Height * 0.014));
        _continueBtnRect = new Rectangle(btnX, btnY, btnW, btnH);

        // Generous inner parchment box clearing left/right corner bones and bottom edge/button
        Rectangle textInner = (_storyBoneScroll != null)
            ? new Rectangle(
                scrollR.X + (int)Math.Round(scrollW * 0.082),
                scrollR.Y + (int)Math.Round(scrollH * 0.19),
                Math.Max(180, (int)Math.Round(scrollW * 0.832)),
                Math.Max(64, (int)Math.Round(scrollH * 0.59)))
            : new Rectangle(scrollR.X + 28, scrollR.Y + 20, scrollR.Width - 56, scrollR.Height - 40);

        _panelRect = Rectangle.Union(frameR, scrollR);

        int pipX = scrollR.Left + (int)Math.Round(scrollW * 0.024);
        int hintH = Math.Max(18, (int)Math.Round(22 * dpiScale));
        int hintY = scrollR.Bottom + Math.Max(2, (clientSize.Height - scrollR.Bottom - hintH) / 2);
        int pipCy = hintY + hintH / 2;

        // 2. Bake ALL static high-res pixel-art layers ONCE per chapter+size into _cachedStoryBgBmp (<1ms per repaint!)
        bool hasArt = false;
        lock (_storyBmpLock) {
            Bitmap chkArt = GetStoryIllustrationBitmap(fInst);
            hasArt = (chkArt != null && chkArt.Width > 0 && chkArt.Height > 0);
        }
        int stageKey = contentKey ^ (hasArt ? 0x2A2A0000 : 0) ^ (curPage << 2) ^ (totalPages << 6)
            ^ (_storyBackdropArt != null ? 0x10000 : 0) ^ (_storyStoneFrame != null ? 0x20000 : 0);

        if (_cachedStoryBgBmp == null || _cachedStoryBgKey != stageKey || _cachedStoryBgSize != clientSize) {
            if (_cachedStoryBgBmp != null) { _cachedStoryBgBmp.Dispose(); _cachedStoryBgBmp = null; }
            var bgBmp = new Bitmap(clientSize.Width, clientSize.Height, PixelFormat.Format32bppPArgb);
            using (var bg = Graphics.FromImage(bgBmp)) {
                bg.SmoothingMode = SmoothingMode.AntiAlias;
                bg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                bg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                bg.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

                // Daylight valley scenery backdrop (preserve bright sunny sky at top; light grounding shadow only at bottom)
                if (_storyBackdropArt != null) {
                    float coverScale = Math.Max((float)clientSize.Width / _storyBackdropArt.Width, (float)clientSize.Height / _storyBackdropArt.Height);
                    int bw = (int)Math.Ceiling(_storyBackdropArt.Width * coverScale);
                    int bh = (int)Math.Ceiling(_storyBackdropArt.Height * coverScale);
                    bg.DrawImage(_storyBackdropArt, new Rectangle((clientSize.Width - bw) / 2, (clientSize.Height - bh) / 2, bw, bh));
                    int botGradH = Math.Max(42, clientSize.Height / 7);
                    using (var botGrad = new LinearGradientBrush(
                        new Rectangle(0, clientSize.Height - botGradH, clientSize.Width, botGradH),
                        Color.FromArgb(0, 8, 6, 4), Color.FromArgb(95, 8, 6, 4), 90f)) {
                        bg.FillRectangle(botGrad, 0, clientSize.Height - botGradH, clientSize.Width, botGradH);
                    }
                } else {
                    using (var baseBg = new LinearGradientBrush(new Rectangle(0, 0, clientSize.Width, clientSize.Height),
                        Color.FromArgb(46, 134, 198), Color.FromArgb(24, 54, 24), 90f)) {
                        bg.FillRectangle(baseBg, 0, 0, clientSize.Width, clientSize.Height);
                    }
                }

                // Live chapter illustration tucked behind carved stone frame
                using (var shBr = new SolidBrush(Color.FromArgb(135, 10, 8, 6))) {
                    bg.FillRectangle(shBr, artWinR.X + 5, artWinR.Y + 7, artWinR.Width, artWinR.Height);
                }
                using (var bgArt = new SolidBrush(Color.FromArgb(255, 28, 22, 16))) {
                    bg.FillRectangle(bgArt, artWinR);
                }
                lock (_storyBmpLock) {
                    Bitmap artBmp = GetStoryIllustrationBitmap(fInst);
                    if (artBmp != null && artBmp.Width > 0 && artBmp.Height > 0) {
                        Region prevClip = bg.Clip;
                        bg.SetClip(artWinR, CombineMode.Intersect);
                        float fitScale = Math.Max((float)artWinR.Width / artBmp.Width, (float)artWinR.Height / artBmp.Height);
                        int dw = (int)Math.Ceiling(artBmp.Width * fitScale);
                        int dh = (int)Math.Ceiling(artBmp.Height * fitScale);
                        bg.DrawImage(artBmp,
                            new Rectangle(artWinR.X + (artWinR.Width - dw) / 2, artWinR.Y + (artWinR.Height - dh) / 2, dw, dh),
                            new Rectangle(0, 0, artBmp.Width, artBmp.Height), GraphicsUnit.Pixel);
                        bg.Clip = prevClip;
                    }
                }

                if (activeFrame != null) {
                    bg.DrawImage(activeFrame, frameR);
                } else {
                    using (var outPen = new Pen(Color.FromArgb(255, 58, 50, 42), 6f)) bg.DrawRectangle(outPen, frameR);
                }

                // Top-center carved stone title plaque overlapping the top beam of the frame
                if (_storyTitlePlaque != null) {
                    bg.DrawImage(_storyTitlePlaque, titlePlaqueR);
                } else {
                    using (var hBr = new LinearGradientBrush(titlePlaqueR, Color.FromArgb(245, 162, 150, 136), Color.FromArgb(245, 118, 106, 94), 90f))
                    using (var outPen = new Pen(Color.FromArgb(255, 34, 24, 18), 2.5f)) {
                        bg.FillRectangle(hBr, titlePlaqueR);
                        bg.DrawRectangle(outPen, titlePlaqueR);
                    }
                }
                Rectangle titleInner = new Rectangle(
                    titlePlaqueR.X + (int)Math.Round(titleW * 0.08),
                    titlePlaqueR.Y + (int)Math.Round(titleH * 0.14),
                    (int)Math.Round(titleW * 0.84),
                    (int)Math.Round(titleH * 0.72));
                DrawCarvedStoneTitle(bg, title, _storyTitleLgFont, titleInner, dpiScale);

                // Top-right carved stone CHAPTER slab
                if (totalPages > 1) {
                    string pTxt = string.Format("CHAPTER {0} / {1}", curPage, totalPages);
                    if (_storyChapterBone != null) {
                        bg.DrawImage(_storyChapterBone, cbR);
                    } else {
                        using (var pBr = new SolidBrush(Color.FromArgb(245, 148, 136, 122)))
                        using (var pPen = new Pen(Color.FromArgb(255, 34, 24, 18), 2f)) {
                            bg.FillRectangle(pBr, cbR);
                            bg.DrawRectangle(pPen, cbR);
                        }
                    }
                    Rectangle cbInner = new Rectangle(
                        cbR.X + (int)Math.Round(cbW * 0.08),
                        cbR.Y + (int)Math.Round(cbH * 0.16),
                        (int)Math.Round(cbW * 0.84),
                        (int)Math.Round(cbH * 0.68));
                    using (var hiBr = new SolidBrush(Color.FromArgb(145, 224, 212, 194)))
                    using (var tBr = new SolidBrush(Color.FromArgb(255, 48, 34, 24))) {
                        bg.DrawString(pTxt, _storyPageFont, hiBr, new Rectangle(cbInner.X, cbInner.Y + 1, cbInner.Width, cbInner.Height), _centerFmt);
                        bg.DrawString(pTxt, _storyPageFont, tBr, cbInner, _centerFmt);
                    }
                }

                // Wide horizontal bone-cornered parchment scroll stretched cleanly via 3-slice center parchment
                if (_storyBoneScroll != null) {
                    DrawWideBoneScrollBanner(bg, _storyBoneScroll, scrollR);
                } else {
                    DrawCarvedParchmentFrame(bg, scrollR, dpiScale);
                }

                // Bottom-left diamond chapter pips
                if (totalPages > 1) {
                    int px = pipX + Math.Max(5, (int)Math.Round(6 * dpiScale));
                    int pRad = Math.Max(5, (int)Math.Round(5.5 * dpiScale));
                    int pStep = pRad * 2 + Math.Max(6, (int)(7 * dpiScale));
                    for (int p = 1; p <= totalPages; p++) {
                        DrawGoldDiamond(bg, px, pipCy, pRad, p <= curPage);
                        px += pStep;
                    }
                }
            }
            _cachedStoryBgBmp = bgBmp;
            _cachedStoryBgKey = stageKey;
            _cachedStoryBgSize = clientSize;
        }

        // 3. Instant (<1ms) blit of cached Story stage + live scrollable text & golden CONTINUE button
        g.DrawImageUnscaled(_cachedStoryBgBmp, 0, 0);

        string bodyText = FormatReadableProse(DecodeBank1String(fInst, fInst.f_v__I));
        if (string.IsNullOrEmpty(bodyText)) bodyText = "...";
        DrawScrollableTextArea(g, bodyText, _storySerifFont, Color.FromArgb(255, 34, 22, 10), textInner, dpiScale, true, true);

        string btnLabel = (curPage < totalPages) ? "CONTINUE" : "BEGIN";
        bool btnHov = (_hoveredKey == "story:continue");
        DrawStoryContinueButton(g, _continueBtnRect, btnLabel, btnHov, dpiScale);

        int pipSkip = totalPages > 1
            ? (totalPages * (Math.Max(5, (int)Math.Round(5.5 * dpiScale)) * 2 + Math.Max(6, (int)(7 * dpiScale))) + (int)(12 * dpiScale))
            : 0;
        string hint = _textMaxScrollPx > 0
            ? "Mouse Wheel to scroll  •  Space / Enter / Click to continue"
            : "Space / Enter / Click to continue";
        Rectangle hintR = new Rectangle(pipX + pipSkip, hintY, Math.Max(140, _continueBtnRect.Left - (pipX + pipSkip) - (int)(12 * dpiScale)), hintH);
        using (var shBr = new SolidBrush(Color.FromArgb(225, 10, 6, 3)))
        using (var hBr = new SolidBrush(Color.FromArgb(245, 224, 206, 158))) {
            g.DrawString(hint, _storySerifHintFont, shBr, new Rectangle(hintR.X + 1, hintR.Y + 1, hintR.Width, hintR.Height), _leftCenterFmt);
            g.DrawString(hint, _storySerifHintFont, hBr, hintR, _leftCenterFmt);
        }
    }

    private static void DrawWideBoneScrollBanner(Graphics g, Bitmap bmp, Rectangle dst) {
        if (bmp == null || dst.Width <= 0 || dst.Height <= 0) return;
        float scaleY = (float)dst.Height / Math.Max(1, bmp.Height);
        // Preserve bone brackets at left (0..18%) and bottom-tie + right bones (56%..100%) without stretching
        int srcLeftW = Math.Max(1, (int)Math.Round(bmp.Width * 0.18));
        int srcRightStart = Math.Max(srcLeftW + 4, (int)Math.Round(bmp.Width * 0.56));
        int srcRightW = bmp.Width - srcRightStart;
        int srcMidW = srcRightStart - srcLeftW;

        int dstLeftW = (int)Math.Round(srcLeftW * scaleY);
        int dstRightW = (int)Math.Round(srcRightW * scaleY);
        if (dstLeftW + dstRightW >= dst.Width - 8 || srcMidW <= 4) {
            g.DrawImage(bmp, dst);
            return;
        }

        int dstMidW = dst.Width - dstLeftW - dstRightW;
        g.DrawImage(bmp, new Rectangle(dst.X, dst.Y, dstLeftW, dst.Height),
            new Rectangle(0, 0, srcLeftW, bmp.Height), GraphicsUnit.Pixel);
        g.DrawImage(bmp, new Rectangle(dst.X + dstLeftW - 1, dst.Y, dstMidW + 2, dst.Height),
            new Rectangle(srcLeftW, 0, srcMidW, bmp.Height), GraphicsUnit.Pixel);
        g.DrawImage(bmp, new Rectangle(dst.X + dstLeftW + dstMidW, dst.Y, dstRightW, dst.Height),
            new Rectangle(srcRightStart, 0, srcRightW, bmp.Height), GraphicsUnit.Pixel);
    }

    private void DrawCarvedStoneTitle(Graphics g, string text, Font baseFont, Rectangle rect, float dpiScale) {
        if (string.IsNullOrEmpty(text) || rect.Width <= 20 || rect.Height <= 10) return;
        Font useFont = baseFont;
        bool ownsFont = false;
        try {
            int maxTextW = Math.Max(40, rect.Width - (int)Math.Round(40 * dpiScale));
            SizeF sz = g.MeasureString(text, useFont, 4000, _centerFmt);
            if (sz.Width > maxTextW && sz.Width > 1f) {
                float scaledPt = Math.Max(12f, baseFont.Size * (maxTextW / sz.Width));
                useFont = new Font(baseFont.FontFamily, scaledPt, baseFont.Style);
                ownsFont = true;
                sz = g.MeasureString(text, useFont, 4000, _centerFmt);
            }

            using (var hiBr = new SolidBrush(Color.FromArgb(145, 224, 212, 194)))
            using (var carvedBr = new SolidBrush(Color.FromArgb(255, 78, 58, 42))) {
                g.DrawString(text, useFont, hiBr, new Rectangle(rect.X, rect.Y + 1, rect.Width, rect.Height), _centerFmt);
                g.DrawString(text, useFont, carvedBr, rect, _centerFmt);

                float cx = rect.X + rect.Width * 0.5f;
                float cy = rect.Y + rect.Height * 0.5f;
                float halfW = Math.Min((rect.Width - 24f) * 0.5f, sz.Width * 0.5f + 14f * dpiScale);
                int r = Math.Max(3, (int)Math.Round(3.8 * dpiScale));
                int lx = (int)Math.Round(cx - halfW);
                int rx = (int)Math.Round(cx + halfW);
                int py = (int)Math.Round(cy);
                Point[] lDot = { new Point(lx, py - r), new Point(lx + r, py), new Point(lx, py + r), new Point(lx - r, py) };
                Point[] rDot = { new Point(rx, py - r), new Point(rx + r, py), new Point(rx, py + r), new Point(rx - r, py) };
                g.FillPolygon(carvedBr, lDot);
                g.FillPolygon(carvedBr, rDot);
            }
        } finally {
            if (ownsFont && useFont != null) useFont.Dispose();
        }
    }

    private void DrawStoryContinueButton(Graphics g, Rectangle r, string label, bool hovered, float dpiScale) {
        if (r.IsEmpty) return;
        int sh = Math.Max(3, (int)Math.Round(4 * dpiScale));
        using (var shBr = new SolidBrush(Color.FromArgb(170, 12, 8, 4))) {
            g.FillRectangle(shBr, r.X + sh, r.Y + sh, r.Width, r.Height);
        }

        Color topCol = hovered ? Color.FromArgb(255, 238, 206, 98) : Color.FromArgb(255, 212, 180, 74);
        Color botCol = hovered ? Color.FromArgb(255, 188, 152, 48) : Color.FromArgb(255, 158, 124, 34);
        int bdr = Math.Max(2, (int)Math.Round(2.4 * dpiScale));
        using (var bgBr = new LinearGradientBrush(r, topCol, botCol, 90f))
        using (var hiPen = new Pen(Color.FromArgb(220, 250, 232, 148), bdr))
        using (var loPen = new Pen(Color.FromArgb(230, 108, 82, 18), bdr))
        using (var outPen = new Pen(hovered ? Color.FromArgb(255, 255, 238, 130) : Color.FromArgb(255, 28, 18, 10), Math.Max(2.2f, 2.6f * dpiScale))) {
            g.FillRectangle(bgBr, r);
            g.DrawLine(hiPen, r.Left + bdr, r.Top + bdr, r.Right - bdr, r.Top + bdr);
            g.DrawLine(hiPen, r.Left + bdr, r.Top + bdr, r.Left + bdr, r.Bottom - bdr);
            g.DrawLine(loPen, r.Left + bdr, r.Bottom - bdr, r.Right - bdr, r.Bottom - bdr);
            g.DrawLine(loPen, r.Right - bdr, r.Top + bdr, r.Right - bdr, r.Bottom - bdr);
            g.DrawRectangle(outPen, r);
        }

        int o = Math.Max(2, (int)Math.Round(2.0 * dpiScale));
        using (var outlineBr = new SolidBrush(Color.FromArgb(255, 42, 28, 12)))
        using (var fillBr = new SolidBrush(hovered ? Color.FromArgb(255, 255, 248, 186) : Color.FromArgb(255, 250, 234, 142))) {
            for (int dx = -o; dx <= o; dx += o) {
                for (int dy = -o; dy <= o; dy += o) {
                    if (dx == 0 && dy == 0) continue;
                    g.DrawString(label, _storyContinueFont, outlineBr, new Rectangle(r.X + dx, r.Y + dy, r.Width, r.Height), _centerFmt);
                }
            }
            g.DrawString(label, _storyContinueFont, fillBr, r, _centerFmt);
        }
    }

    private static void DrawGoldDiamond(Graphics g, int cx, int cy, int r, bool filled) {
        Point[] pts = {
            new Point(cx, cy - r),
            new Point(cx + r, cy),
            new Point(cx, cy + r),
            new Point(cx - r, cy)
        };
        if (filled) {
            using (var br = new SolidBrush(Color.FromArgb(255, 246, 206, 72)))
            using (var pen = new Pen(Color.FromArgb(255, 52, 30, 8), 1.3f)) {
                g.FillPolygon(br, pts);
                g.DrawPolygon(pen, pts);
            }
        } else {
            using (var br = new SolidBrush(Color.FromArgb(90, 92, 66, 28)))
            using (var pen = new Pen(Color.FromArgb(220, 108, 76, 30), 1.3f)) {
                g.FillPolygon(br, pts);
                g.DrawPolygon(pen, pts);
            }
        }
    }

    // ---- 2. 16:9 Neat Face + Speech Bubble Character Dialogue ----

    private void DrawDialogueOverlay(Graphics g, Size clientSize, f fInst, PrehistoricHudMenu hudMenu, float dpiScale) {
        int speakerId = GetDialogueSpeakerUnitId(fInst);
        int contentKey = (17 << 20) ^ (fInst.f_v__I << 8) ^ speakerId;
        if (contentKey != _lastContentKey) {
            _lastContentKey = contentKey;
            _textScrollPx = 0;
        }

        string speakerName = GetSpeakerDisplayName(fInst);
        string bodyText = FormatReadableProse(DecodeBank1String(fInst, fInst.f_v__I));
        if (string.IsNullOrEmpty(bodyText)) bodyText = "...";

        // Wide, sleek 16:9 RPG dialogue banner anchored neatly at bottom-center (zero collision with [MENU F10]!)
        int marginX = Math.Max(40, (int)Math.Round(56 * dpiScale));
        int botMargin = Math.Max(22, (int)Math.Round(24 * dpiScale));
        int totalW = Math.Min(clientSize.Width - marginX * 2, (int)Math.Round(860 * dpiScale));
        totalW = Math.Max(480, totalW);

        int portraitSz = Math.Max(78, (int)Math.Round(86 * dpiScale));
        int namePillH = Math.Max(22, (int)Math.Round(24 * dpiScale));
        int tailGap = Math.Max(16, (int)Math.Round(18 * dpiScale));
        int bubblePadX = Math.Max(18, (int)Math.Round(20 * dpiScale));
        int bubblePadY = Math.Max(12, (int)Math.Round(14 * dpiScale));
        int nextBtnW = Math.Max(92, (int)Math.Round(102 * dpiScale));
        int nextBtnH = Math.Max(28, (int)Math.Round(30 * dpiScale));

        int bubbleW = totalW - portraitSz - tailGap;
        int measureTextW = Math.Max(180, bubbleW - bubblePadX * 2 - nextBtnW - (int)(16 * dpiScale));
        SizeF measured = MeasureWrappedText(g, bodyText, _dialogBodyFont, measureTextW);

        int minBubbleH = portraitSz + namePillH + (int)(4 * dpiScale);
        int maxBubbleH = Math.Min((int)(clientSize.Height * 0.34), (int)Math.Round(210 * dpiScale));
        int idealBubbleH = (int)Math.Ceiling(measured.Height) + bubblePadY * 2 + (int)(6 * dpiScale);
        int bubbleH = Math.Max(minBubbleH, Math.Min(maxBubbleH, idealBubbleH));

        int startX = (clientSize.Width - totalW) / 2;
        int startY = clientSize.Height - botMargin - bubbleH;
        _panelRect = new Rectangle(startX, startY, totalW, bubbleH);

        // Left: Neat Portrait Medallion + Speaker Name Plate
        int portraitY = startY + (bubbleH - (portraitSz + namePillH + (int)(4 * dpiScale))) / 2;
        Rectangle portRect = new Rectangle(startX, portraitY, portraitSz, portraitSz);
        Rectangle nameRect = new Rectangle(startX - (int)(4 * dpiScale), portRect.Bottom + (int)(4 * dpiScale), portraitSz + (int)(8 * dpiScale), namePillH);

        // Drop shadow under portrait
        using (var shBr = new SolidBrush(Color.FromArgb(145, 8, 5, 2))) {
            g.FillRectangle(shBr, portRect.X + 4, portRect.Y + 4, portRect.Width, portRect.Height);
        }
        using (var portBg = new LinearGradientBrush(portRect, Color.FromArgb(255, 236, 214, 134), Color.FromArgb(255, 174, 144, 68), 90f))
        using (var innerPen = new Pen(Color.FromArgb(255, 250, 234, 162), Math.Max(1.5f, 1.5f * dpiScale)))
        using (var outPen = new Pen(Color.FromArgb(255, 40, 22, 6), Math.Max(2.2f, 2.2f * dpiScale))) {
            g.FillRectangle(portBg, portRect);
            int faceIdx = GetDialogueSpeakerFaceIndex(fInst);
            Bitmap faceBmp = (hudMenu != null && faceIdx >= 0) ? hudMenu.GetOrRequestFacePortrait(faceIdx) : null;
            if (faceBmp == null && hudMenu != null && speakerId > 0) {
                faceBmp = hudMenu.GetOrRequestUnitPortrait(speakerId);
            }
            if (faceBmp != null) {
                DrawFittedBitmap(g, faceBmp, portRect, (int)(5 * dpiScale));
            }
            g.DrawRectangle(outPen, portRect);
            g.DrawRectangle(innerPen, portRect.X + 2, portRect.Y + 2, portRect.Width - 4, portRect.Height - 4);
        }

        // Speaker nameplate
        using (var nBg = new LinearGradientBrush(nameRect, Color.FromArgb(250, 108, 76, 30), Color.FromArgb(250, 68, 46, 16), 90f))
        using (var nPen = new Pen(Color.FromArgb(255, 40, 22, 6), 1.6f)) {
            g.FillRectangle(nBg, nameRect);
            g.DrawRectangle(nPen, nameRect);
        }
        DrawOutlinedGoldText(g, speakerName, _speakerNameFont, nameRect, _centerFmt, dpiScale);

        // Right: Wide Rounded Parchment Speech Bubble with pointer tail aimed at portrait
        Rectangle bubbleR = new Rectangle(portRect.Right + tailGap, startY, bubbleW, bubbleH);
        int radius = Math.Max(12, (int)Math.Round(14 * dpiScale));
        int tailMidY = portRect.Y + portRect.Height / 2;
        tailMidY = Math.Max(bubbleR.Top + radius + 10, Math.Min(bubbleR.Bottom - radius - 10, tailMidY));

        using (GraphicsPath shadowPath = CreateSpeechBubblePath(new Rectangle(bubbleR.X + 4, bubbleR.Y + 5, bubbleR.Width, bubbleR.Height), radius, tailGap - 3, tailMidY + 5))
        using (var shBr = new SolidBrush(Color.FromArgb(145, 8, 5, 2))) {
            g.FillPath(shBr, shadowPath);
        }

        using (GraphicsPath bubblePath = CreateSpeechBubblePath(bubbleR, radius, tailGap - 3, tailMidY))
        using (var bBg = new LinearGradientBrush(bubbleR, Color.FromArgb(250, 246, 232, 168), Color.FromArgb(250, 214, 188, 106), 90f))
        using (var bPen = new Pen(Color.FromArgb(255, 46, 28, 8), Math.Max(2.2f, 2.4f * dpiScale))) {
            g.FillPath(bBg, bubblePath);
            g.DrawPath(bPen, bubblePath);
        }

        // NEXT / OK button cleanly inside the bottom-right corner of the speech bubble
        _continueBtnRect = new Rectangle(bubbleR.Right - bubblePadX - nextBtnW,
            bubbleR.Bottom - bubblePadY - nextBtnH, nextBtnW, nextBtnH);
        if (hudMenu != null) {
            hudMenu.DrawPrehistoricActionButton(g, _continueBtnRect, "NEXT", _hoveredKey == "dialog:continue", false, dpiScale);
        } else {
            DrawPrehistoricButton(g, _continueBtnRect, "NEXT", _hoveredKey == "dialog:continue", Color.FromArgb(255, 68, 122, 46), dpiScale);
        }

        // Wide dialogue text area (virtually never scrolls on 16:9!)
        Rectangle textInner = new Rectangle(bubbleR.X + bubblePadX, bubbleR.Y + bubblePadY,
            Math.Max(140, _continueBtnRect.Left - bubbleR.X - bubblePadX - (int)(14 * dpiScale)),
            Math.Max(32, bubbleR.Height - bubblePadY * 2));
        DrawScrollableTextArea(g, bodyText, _dialogBodyFont, Color.FromArgb(255, 38, 22, 6), textInner, dpiScale, false);
    }

    // ---- 3. 16:9 New Game 10-Slot Picker ----

    private void DrawNewGameSlotPicker(Graphics g, Size clientSize, f fInst, float dpiScale) {
        if (_cachedSlots == null) _cachedSlots = SaveSlotManager.ListAllSlots();

        using (var scrim = new SolidBrush(Color.FromArgb(135, 12, 10, 6))) {
            g.FillRectangle(scrim, 0, 0, clientSize.Width, clientSize.Height);
        }

        int topSafe = Math.Max(46, (int)Math.Round(48 * dpiScale));
        int botSafe = Math.Max(24, (int)Math.Round(26 * dpiScale));
        int panelW = Math.Min(clientSize.Width - (int)(56 * dpiScale), (int)Math.Round(960 * dpiScale));
        int panelH = Math.Min(clientSize.Height - topSafe - botSafe, (int)Math.Round(520 * dpiScale));
        panelW = Math.Max(640, panelW);
        panelH = Math.Max(390, panelH);

        _panelRect = new Rectangle((clientSize.Width - panelW) / 2,
            topSafe + Math.Max(0, (clientSize.Height - topSafe - botSafe - panelH) / 2),
            panelW, panelH);

        DrawCarvedParchmentFrame(g, _panelRect, dpiScale);

        // Header bar
        int hdrH = Math.Max(46, (int)Math.Round(50 * dpiScale));
        int bdr = Math.Max(2, (int)Math.Round(2 * dpiScale));
        Rectangle hdr = new Rectangle(_panelRect.X + bdr, _panelRect.Y + bdr, _panelRect.Width - bdr * 2, hdrH - bdr);
        using (var hBr = new LinearGradientBrush(hdr, Color.FromArgb(255, 114, 82, 34), Color.FromArgb(255, 72, 48, 18), 90f))
        using (var divPen = new Pen(Color.FromArgb(255, 42, 24, 6), 2f)) {
            g.FillRectangle(hBr, hdr);
            g.DrawLine(divPen, _panelRect.Left, _panelRect.Top + hdrH, _panelRect.Right, _panelRect.Top + hdrH);
        }

        int backW = Math.Max(82, (int)Math.Round(88 * dpiScale));
        int backH = Math.Max(26, (int)Math.Round(28 * dpiScale));
        _backBtnRect = new Rectangle(hdr.Right - backW - (int)(12 * dpiScale), hdr.Y + (hdr.Height - backH) / 2, backW, backH);
        DrawPrehistoricButton(g, _backBtnRect, "✕ BACK", _hoveredKey == "picker:back", Color.FromArgb(255, 128, 66, 36), dpiScale);

        string headerTitle = _manualPickerIsFreeplay ? "NEW FREEPLAY  —  CHOOSE SAVE SLOT" : "NEW GAME  —  CHOOSE SAVE SLOT";
        DrawOutlinedGoldText(g, headerTitle, _storyTitleFont, new Rectangle(hdr.X + 16, hdr.Y, hdr.Width - backW - 36, hdr.Height), _centerFmt, dpiScale);

        int pad = Math.Max(14, (int)Math.Round(16 * dpiScale));
        int subH = Math.Max(24, (int)Math.Round(26 * dpiScale));
        Rectangle subR = new Rectangle(_panelRect.Left + pad, _panelRect.Top + hdrH + (int)(8 * dpiScale), _panelRect.Width - pad * 2, subH);
        using (var subBr = new SolidBrush(Color.FromArgb(255, 58, 36, 12))) {
            g.DrawString("Pick an empty slot to keep your existing saves intact, or select an occupied slot to overwrite it.",
                _slotTitleFont, subBr, subR, _centerFmt);
        }

        // Inline overwrite confirmation bar (if user clicked an occupied slot)
        int confirmBarH = (_confirmOverwriteSlot >= 1) ? Math.Max(46, (int)Math.Round(50 * dpiScale)) : 0;
        int gridTop = subR.Bottom + (int)(8 * dpiScale);
        int gridBottom = _panelRect.Bottom - pad - (confirmBarH > 0 ? confirmBarH + (int)(10 * dpiScale) : 0);
        int gridH = Math.Max(220, gridBottom - gridTop);

        // 2 columns x 5 rows grid showing all 10 slots cleanly at once!
        int colGap = Math.Max(12, (int)Math.Round(14 * dpiScale));
        int rowGap = Math.Max(8, (int)Math.Round(9 * dpiScale));
        int colW = (_panelRect.Width - pad * 2 - colGap) / 2;
        int rowH = Math.Max(42, (gridH - rowGap * 4) / 5);

        int badgeW = Math.Max(34, (int)Math.Round(36 * dpiScale));
        int badgeH = Math.Max(32, (int)Math.Round(34 * dpiScale));
        int actBtnW = Math.Max(86, (int)Math.Round(94 * dpiScale));
        int actBtnH = Math.Max(26, (int)Math.Round(28 * dpiScale));

        for (int i = 0; i < _cachedSlots.Count && i < 10; i++) {
            SaveSlotInfo info = _cachedSlots[i];
            int col = i / 5;
            int row = i % 5;
            int cx = _panelRect.Left + pad + col * (colW + colGap);
            int cy = gridTop + row * (rowH + rowGap);
            Rectangle cardR = new Rectangle(cx, cy, colW, rowH);

            string key = "picker:slot:" + info.Slot;
            bool isSelectedConfirm = (_confirmOverwriteSlot == info.Slot);
            bool hov = (_hoveredKey == key);
            DrawSlotCard(g, cardR, hov, isSelectedConfirm, dpiScale);

            Rectangle badgeR = new Rectangle(cardR.X + (int)(8 * dpiScale), cardR.Y + (rowH - badgeH) / 2, badgeW, badgeH);
            Color bBg = info.Exists ? Color.FromArgb(220, 148, 86, 22) : Color.FromArgb(170, 62, 108, 44);
            using (var br = new SolidBrush(bBg))
            using (var pen = new Pen(Color.FromArgb(220, 44, 26, 8), 1.2f))
            using (var tBr = new SolidBrush(Color.FromArgb(255, 255, 240, 152))) {
                g.FillRectangle(br, badgeR);
                g.DrawRectangle(pen, badgeR);
                g.DrawString("#" + info.Slot, _slotBadgeFont, tBr, badgeR, _centerFmt);
            }

            Rectangle actR = new Rectangle(cardR.Right - actBtnW - (int)(8 * dpiScale), cardR.Y + (rowH - actBtnH) / 2, actBtnW, actBtnH);
            Color actCol = info.Exists ? Color.FromArgb(230, 162, 88, 24) : Color.FromArgb(235, 58, 118, 44);
            string actLbl = info.Exists ? "OVERWRITE" : "START HERE";
            DrawPrehistoricButton(g, actR, actLbl, hov, actCol, dpiScale);

            int tx = badgeR.Right + (int)(8 * dpiScale);
            int tw = Math.Max(60, actR.Left - tx - (int)(8 * dpiScale));

            if (info.Exists) {
                string shortM = info.MissionName.Replace("Campaign Mission ", "Mission ");
                string titleLine = string.Format("{0}  •  {1}", shortM, info.DisplayTime);
                DrawOutlinedGoldText(g, titleLine, _slotTitleFont, new Rectangle(tx, cardR.Y + (int)(4 * dpiScale), tw, (int)(20 * dpiScale)), _leftCenterFmt, dpiScale);
                string statsLine = string.Format("Pop {0}/{1}  •  F:{2}  W:{3}  S:{4}  B:{5}",
                    info.Pop, info.Cap, info.Food, info.Wood, info.Stone, info.Bones);
                using (var sBr = new SolidBrush(Color.FromArgb(255, 54, 34, 12))) {
                    g.DrawString(statsLine, _slotSubFont, sBr, new Rectangle(tx, cardR.Y + (int)(24 * dpiScale), tw, (int)(16 * dpiScale)), _leftCenterFmt);
                }
            } else {
                using (var eBr = new SolidBrush(Color.FromArgb(255, 44, 78, 26))) {
                    g.DrawString("Empty Slot #" + info.Slot, _slotTitleFont, eBr, new Rectangle(tx, cardR.Y + (int)(5 * dpiScale), tw, (int)(20 * dpiScale)), _leftCenterFmt);
                }
                using (var sBr = new SolidBrush(Color.FromArgb(255, 86, 66, 34))) {
                    g.DrawString("Available  •  Other saves stay safe", _slotSubFont, sBr, new Rectangle(tx, cardR.Y + (int)(24 * dpiScale), tw, (int)(16 * dpiScale)), _leftCenterFmt);
                }
            }

            _slotHits.Add(new SlotCardHit {
                Slot = info.Slot,
                Exists = info.Exists,
                CardRect = cardR,
                ActionRect = actR
            });
        }

        // Inline confirmation strip when an occupied slot is selected for overwrite
        if (_confirmOverwriteSlot >= 1 && _confirmOverwriteSlot <= _cachedSlots.Count) {
            SaveSlotInfo target = _cachedSlots[_confirmOverwriteSlot - 1];
            Rectangle cBar = new Rectangle(_panelRect.Left + pad, _panelRect.Bottom - pad - confirmBarH, _panelRect.Width - pad * 2, confirmBarH);
            using (var cBg = new SolidBrush(Color.FromArgb(245, 112, 42, 22)))
            using (var cPen = new Pen(Color.Gold, 2f)) {
                g.FillRectangle(cBg, cBar);
                g.DrawRectangle(cPen, cBar);
            }

            int cancelW = Math.Max(92, (int)Math.Round(98 * dpiScale));
            int yesW = Math.Max(178, (int)Math.Round(192 * dpiScale));
            int cBtnH = Math.Max(30, (int)Math.Round(32 * dpiScale));
            int cBtnY = cBar.Y + (cBar.Height - cBtnH) / 2;

            _confirmNoRect = new Rectangle(cBar.Right - cancelW - (int)(10 * dpiScale), cBtnY, cancelW, cBtnH);
            _confirmYesRect = new Rectangle(_confirmNoRect.Left - yesW - (int)(8 * dpiScale), cBtnY, yesW, cBtnH);

            DrawPrehistoricButton(g, _confirmYesRect, "✓ OVERWRITE & START", _hoveredKey == "picker:confirmYes", Color.FromArgb(255, 168, 52, 32), dpiScale);
            DrawPrehistoricButton(g, _confirmNoRect, "✕ CANCEL", _hoveredKey == "picker:confirmNo", Color.FromArgb(255, 86, 66, 36), dpiScale);

            string warn = string.Format("Overwrite Slot #{0} ({1}  •  Pop {2}/{3})? Your other 9 slots will NOT be touched.",
                target.Slot, target.MissionName, target.Pop, target.Cap);
            using (var wBr = new SolidBrush(Color.FromArgb(255, 255, 238, 174))) {
                g.DrawString(warn, _slotTitleFont, wBr,
                    new Rectangle(cBar.X + (int)(14 * dpiScale), cBar.Y, Math.Max(120, _confirmYesRect.Left - cBar.X - (int)(22 * dpiScale)), cBar.Height),
                    _leftCenterFmt);
            }
        }
    }

    // ---- Interaction Handlers ----

    public bool UpdateHover(Point pt) {
        string next = null;
        if (_activeKind == WidescreenOverlayKind.Story) {
            if (!_continueBtnRect.IsEmpty && _continueBtnRect.Contains(pt)) next = "story:continue";
        } else if (_activeKind == WidescreenOverlayKind.Dialogue) {
            if (!_continueBtnRect.IsEmpty && _continueBtnRect.Contains(pt)) next = "dialog:continue";
        } else if (_activeKind == WidescreenOverlayKind.NewGameSlotPicker) {
            if (!_backBtnRect.IsEmpty && _backBtnRect.Contains(pt)) next = "picker:back";
            else if (!_confirmYesRect.IsEmpty && _confirmYesRect.Contains(pt)) next = "picker:confirmYes";
            else if (!_confirmNoRect.IsEmpty && _confirmNoRect.Contains(pt)) next = "picker:confirmNo";
            else {
                for (int i = 0; i < _slotHits.Count; i++) {
                    if (_slotHits[i].CardRect.Contains(pt)) {
                        next = "picker:slot:" + _slotHits[i].Slot;
                        break;
                    }
                }
            }
        }
        bool changed = (next != _hoveredKey);
        _hoveredKey = next;
        return changed;
    }

    public bool HandleMouseWheel(Point pt, int delta) {
        if (_activeKind != WidescreenOverlayKind.Story && _activeKind != WidescreenOverlayKind.Dialogue) return false;
        if (_textMaxScrollPx <= 0) return true; // Consume wheel cleanly while reading
        int step = 42;
        _textScrollPx = Math.Max(0, Math.Min(_textMaxScrollPx, _textScrollPx - (delta > 0 ? step : -step)));
        return true;
    }

    public bool HandleLeftClick(Point pt, f fInst, Action<int> enqueueKeyTap) {
        if (_activeKind == WidescreenOverlayKind.None) return false;

        if (_activeKind == WidescreenOverlayKind.Story || _activeKind == WidescreenOverlayKind.Dialogue) {
            if (!_continueBtnRect.IsEmpty && _continueBtnRect.Contains(pt)) {
                enqueueKeyTap(53);
                return true;
            }
            // Clicking anywhere on the Story card or Dialogue bubble also advances cleanly (if not scrolling)
            if (!_panelRect.IsEmpty && _panelRect.Contains(pt)) {
                enqueueKeyTap(53);
                return true;
            }
            // Clicking outside a Dialogue bubble also advances so players aren't stuck
            if (_activeKind == WidescreenOverlayKind.Dialogue) {
                enqueueKeyTap(53);
                return true;
            }
            return true;
        }

        if (_activeKind == WidescreenOverlayKind.NewGameSlotPicker) {
            if (!_backBtnRect.IsEmpty && _backBtnRect.Contains(pt)) {
                CancelSlotPicker();
                return true;
            }
            if (!_confirmNoRect.IsEmpty && _confirmNoRect.Contains(pt)) {
                _confirmOverwriteSlot = -1;
                return true;
            }
            if (!_confirmYesRect.IsEmpty && _confirmYesRect.Contains(pt) && _confirmOverwriteSlot >= 1) {
                int chosen = _confirmOverwriteSlot;
                bool isFreeplay = _manualSlotPickerOpen && _manualPickerIsFreeplay;
                _confirmOverwriteSlot = -1;
                _manualSlotPickerOpen = false;
                if (OnNewGameSlotChosen != null) OnNewGameSlotChosen(chosen, isFreeplay);
                return true;
            }
            for (int i = 0; i < _slotHits.Count; i++) {
                if (_slotHits[i].CardRect.Contains(pt)) {
                    if (_slotHits[i].Exists) {
                        _confirmOverwriteSlot = _slotHits[i].Slot;
                    } else {
                        int chosen = _slotHits[i].Slot;
                        bool isFreeplay = _manualSlotPickerOpen && _manualPickerIsFreeplay;
                        _confirmOverwriteSlot = -1;
                        _manualSlotPickerOpen = false;
                        if (OnNewGameSlotChosen != null) OnNewGameSlotChosen(chosen, isFreeplay);
                    }
                    return true;
                }
            }
            return true;
        }

        return false;
    }

    public bool HandleRightClickOrEscape() {
        if (_activeKind == WidescreenOverlayKind.NewGameSlotPicker) {
            if (_confirmOverwriteSlot >= 1) {
                _confirmOverwriteSlot = -1;
                return true;
            }
            CancelSlotPicker();
            return true;
        }
        return false;
    }

    private void CancelSlotPicker() {
        _confirmOverwriteSlot = -1;
        bool wasManual = _manualSlotPickerOpen;
        _manualSlotPickerOpen = false;
        if (!wasManual && OnNewGamePickerCancelled != null) {
            OnNewGamePickerCancelled();
        }
    }

    // ---- Shared Parchment / Typography Helpers ----

    private void DrawScrollableTextArea(Graphics g, string text, Font font, Color color, Rectangle area, float dpiScale, bool verticalCenterIfFits, bool subtleParchmentHighlight = false) {
        _textViewRect = area;
        int scrollbarW = Math.Max(8, (int)Math.Round(9 * dpiScale));

        SizeF fullMeasure = MeasureWrappedText(g, text, font, area.Width);
        bool needsScroll = fullMeasure.Height > area.Height + 2;
        int textW = needsScroll ? (area.Width - scrollbarW - (int)(8 * dpiScale)) : area.Width;
        if (needsScroll) {
            fullMeasure = MeasureWrappedText(g, text, font, textW);
            needsScroll = fullMeasure.Height > area.Height + 2;
        }

        _textMaxScrollPx = needsScroll ? Math.Max(0, (int)Math.Ceiling(fullMeasure.Height) - area.Height + 6) : 0;
        _textScrollPx = Math.Max(0, Math.Min(_textMaxScrollPx, _textScrollPx));

        Region prevClip = g.Clip;
        g.SetClip(area, CombineMode.Intersect);

        float drawY = area.Y - _textScrollPx;
        if (!needsScroll && verticalCenterIfFits) {
            drawY = area.Y + Math.Max(0, (area.Height - fullMeasure.Height) / 2f);
        }

        using (var fmt = new StringFormat(StringFormat.GenericTypographic) {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Near,
            Trimming = StringTrimming.Word
        }) {
            if (subtleParchmentHighlight) {
                using (var hiBr = new SolidBrush(Color.FromArgb(110, 250, 240, 204))) {
                    g.DrawString(text, font, hiBr, new RectangleF(area.X, drawY + 1f, textW, Math.Max(area.Height, fullMeasure.Height + 12)), fmt);
                }
            }
            using (var br = new SolidBrush(color)) {
                g.DrawString(text, font, br, new RectangleF(area.X, drawY, textW, Math.Max(area.Height, fullMeasure.Height + 12)), fmt);
            }
        }

        g.Clip = prevClip;

        if (needsScroll && _textMaxScrollPx > 0) {
            Rectangle track = new Rectangle(area.Right - scrollbarW, area.Top, scrollbarW, area.Height);
            using (var trBr = new SolidBrush(Color.FromArgb(145, 92, 68, 28)))
            using (var trPen = new Pen(Color.FromArgb(200, 48, 30, 10), 1)) {
                g.FillRectangle(trBr, track);
                g.DrawRectangle(trPen, track);
            }
            int contentH = area.Height + _textMaxScrollPx;
            int thumbH = Math.Max((int)(22 * dpiScale), (int)Math.Round(track.Height * ((double)area.Height / contentH)));
            int travel = Math.Max(1, track.Height - thumbH);
            int thumbY = track.Y + (int)Math.Round(travel * ((double)_textScrollPx / _textMaxScrollPx));
            Rectangle thumb = new Rectangle(track.X + 1, thumbY, Math.Max(2, track.Width - 2), thumbH);
            using (var thBr = new SolidBrush(Color.FromArgb(255, 236, 202, 86)))
            using (var thPen = new Pen(Color.FromArgb(255, 58, 38, 12), 1)) {
                g.FillRectangle(thBr, thumb);
                g.DrawRectangle(thPen, thumb);
            }
        }
    }

    private static SizeF MeasureWrappedText(Graphics g, string text, Font font, int width) {
        using (var fmt = new StringFormat(StringFormat.GenericTypographic) {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Near,
            Trimming = StringTrimming.Word
        }) {
            return g.MeasureString(text, font, new SizeF(Math.Max(60, width), 4000f), fmt);
        }
    }

    private static GraphicsPath CreateSpeechBubblePath(Rectangle r, int radius, int tailLen, int tailMidY) {
        int d = radius * 2;
        int tailHalfH = Math.Max(9, radius - 2);
        var path = new GraphicsPath();
        // Top-left corner -> Top edge -> Top-right corner
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        // Right edge -> Bottom-right corner -> Bottom edge -> Bottom-left corner
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        // Left edge going up with crisp speech pointer aimed left at speaker's portrait
        int lowerY = Math.Min(r.Bottom - radius, tailMidY + tailHalfH);
        int upperY = Math.Max(r.Top + radius, tailMidY - tailHalfH);
        path.AddLine(r.X, r.Bottom - radius, r.X, lowerY);
        path.AddLine(r.X, lowerY, r.X - tailLen, tailMidY);
        path.AddLine(r.X - tailLen, tailMidY, r.X, upperY);
        path.CloseFigure();
        return path;
    }

    private static void DrawCarvedParchmentFrame(Graphics g, Rectangle r, float dpiScale) {
        int bdr = Math.Max(2, (int)Math.Round(2.5 * dpiScale));
        int sh = Math.Max(5, (int)Math.Round(6 * dpiScale));
        using (var shBr = new SolidBrush(Color.FromArgb(165, 8, 5, 2))) {
            g.FillRectangle(shBr, r.X + sh, r.Y + sh, r.Width, r.Height);
        }
        using (var bgBr = new LinearGradientBrush(r, Color.FromArgb(250, 228, 206, 124), Color.FromArgb(250, 188, 160, 78), 90f)) {
            g.FillRectangle(bgBr, r);
        }
        using (var hiPen = new Pen(Color.FromArgb(255, 248, 232, 164), bdr))
        using (var loPen = new Pen(Color.FromArgb(255, 124, 94, 38), bdr))
        using (var outPen = new Pen(Color.FromArgb(255, 38, 22, 6), bdr)) {
            g.DrawLine(hiPen, r.Left + bdr, r.Top + bdr, r.Right - bdr, r.Top + bdr);
            g.DrawLine(hiPen, r.Left + bdr, r.Top + bdr, r.Left + bdr, r.Bottom - bdr);
            g.DrawLine(loPen, r.Left + bdr, r.Bottom - bdr, r.Right - bdr, r.Bottom - bdr);
            g.DrawLine(loPen, r.Right - bdr, r.Top + bdr, r.Right - bdr, r.Bottom - bdr);
            g.DrawRectangle(outPen, r);
        }
    }

    private static void DrawSlotCard(Graphics g, Rectangle r, bool hovered, bool selected, float dpiScale) {
        Color topC = selected
            ? Color.FromArgb(255, 246, 214, 124)
            : (hovered ? Color.FromArgb(255, 242, 222, 138) : Color.FromArgb(255, 214, 190, 108));
        Color botC = selected
            ? Color.FromArgb(255, 218, 174, 82)
            : (hovered ? Color.FromArgb(255, 216, 188, 94) : Color.FromArgb(255, 186, 160, 78));
        Color bdrC = (hovered || selected) ? Color.FromArgb(255, 255, 226, 78) : Color.FromArgb(255, 118, 90, 38);
        using (var br = new LinearGradientBrush(r, topC, botC, 90f))
        using (var outPen = new Pen(Color.FromArgb(200, 48, 30, 10), 1.2f))
        using (var inPen = new Pen(bdrC, (hovered || selected) ? 2f : 1.2f)) {
            g.FillRectangle(br, r);
            g.DrawRectangle(outPen, r);
            g.DrawRectangle(inPen, r.X + 1, r.Y + 1, r.Width - 2, r.Height - 2);
        }
    }

    private void DrawPrehistoricButton(Graphics g, Rectangle r, string label, bool hovered, Color baseColor, float dpiScale) {
        Color fill = hovered
            ? Color.FromArgb(255, Math.Min(255, baseColor.R + 32), Math.Min(255, baseColor.G + 30), Math.Min(255, baseColor.B + 22))
            : baseColor;
        using (var br = new SolidBrush(fill))
        using (var hiPen = new Pen(Color.FromArgb(140, 255, 242, 178), 1f))
        using (var outPen = new Pen(hovered ? Color.Gold : Color.FromArgb(255, 38, 22, 6), 1.8f)) {
            g.FillRectangle(br, r);
            g.DrawLine(hiPen, r.Left + 2, r.Top + 2, r.Right - 2, r.Top + 2);
            g.DrawRectangle(outPen, r);
        }
        DrawOutlinedGoldText(g, label, _btnFont, r, _centerFmt, dpiScale);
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
        using (var fgBr = new SolidBrush(Color.FromArgb(255, 255, 232, 82))) {
            g.DrawString(text, font, shBr, new Rectangle(rect.X + o, rect.Y + o, rect.Width, rect.Height), fmt);
            g.DrawString(text, font, shBr, new Rectangle(rect.X - o, rect.Y, rect.Width, rect.Height), fmt);
            g.DrawString(text, font, shBr, new Rectangle(rect.X, rect.Y - o, rect.Width, rect.Height), fmt);
            g.DrawString(text, font, shBr, new Rectangle(rect.X + o, rect.Y, rect.Width, rect.Height), fmt);
            g.DrawString(text, font, fgBr, rect, fmt);
        }
    }
}
