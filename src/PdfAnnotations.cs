using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace PdfSplitApp
{
    public enum AnnotationTool
    {
        None,
        SelectCut,
        SplitLine,
        Pen,
        Highlighter,
        Eraser,
        Text,
        Tick,
        Cross,
        SelectArea
    }

    public static class EmbeddedFontRegistry
    {
        public static readonly string[] HandwritingFontNames = new string[]
        {
            "Homemade Apple",
            "Dawning of a New Day",
            "Zeyada",
            "Covered By Your Grace",
            "Caveat",
            "Beth Ellen"
        };

        private static readonly string[] ResourceNames = new string[]
        {
            "PdfSplitApp.Fonts.HomemadeApple-Regular.ttf",
            "PdfSplitApp.Fonts.DawningofaNewDay-Regular.ttf",
            "PdfSplitApp.Fonts.Zeyada-Regular.ttf",
            "PdfSplitApp.Fonts.CoveredByYourGrace-Regular.ttf",
            "PdfSplitApp.Fonts.Caveat-Regular.ttf",
            "PdfSplitApp.Fonts.BethEllen-Regular.ttf"
        };

        [DllImport("gdi32.dll")]
        private static extern IntPtr AddFontMemResourceEx(IntPtr pbFont, uint cbFont, IntPtr pdv, [In] ref uint pcFonts);

        private static readonly object _initLock = new object();
        private static bool _initialized;
        private static PrivateFontCollection _pfc;
        private static readonly Dictionary<string, FontFamily> _families = new Dictionary<string, FontFamily>(StringComparer.OrdinalIgnoreCase);
        private static readonly List<IntPtr> _memBlocks = new List<IntPtr>();

        public static void EnsureLoaded()
        {
            if (_initialized) return;
            lock (_initLock)
            {
                if (_initialized) return;
                _pfc = new PrivateFontCollection();
                Assembly asm = Assembly.GetExecutingAssembly();
                for (int i = 0; i < ResourceNames.Length; i++)
                {
                    try
                    {
                        using (Stream s = asm.GetManifestResourceStream(ResourceNames[i]))
                        {
                            if (s == null) continue;
                            byte[] data = new byte[s.Length];
                            int read = 0;
                            while (read < data.Length)
                            {
                                int n = s.Read(data, read, data.Length - read);
                                if (n <= 0) break;
                                read += n;
                            }
                            if (read <= 0) continue;
                            IntPtr ptr = Marshal.AllocCoTaskMem(read);
                            Marshal.Copy(data, 0, ptr, read);
                            _memBlocks.Add(ptr);
                            _pfc.AddMemoryFont(ptr, read);
                            uint cFonts = 0;
                            AddFontMemResourceEx(ptr, (uint)read, IntPtr.Zero, ref cFonts);
                        }
                    }
                    catch { }
                }
                if (_pfc != null)
                {
                    foreach (FontFamily ff in _pfc.Families)
                    {
                        if (ff != null && !string.IsNullOrEmpty(ff.Name) && !_families.ContainsKey(ff.Name))
                            _families[ff.Name] = ff;
                    }
                }
                _initialized = true;
            }
        }

        public static bool IsHandwritingFont(string familyName)
        {
            if (string.IsNullOrWhiteSpace(familyName)) return false;
            for (int i = 0; i < HandwritingFontNames.Length; i++)
            {
                if (string.Equals(HandwritingFontNames[i], familyName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            EnsureLoaded();
            return _families.ContainsKey(familyName);
        }

        public static FontFamily ResolveFontFamily(string familyName)
        {
            if (string.IsNullOrWhiteSpace(familyName)) return null;
            EnsureLoaded();
            FontFamily ff;
            if (_families.TryGetValue(familyName, out ff)) return ff;
            // Handle partial/alias match for variable font names (e.g. "Caveat")
            foreach (var kv in _families)
            {
                if (kv.Key.StartsWith(familyName, StringComparison.OrdinalIgnoreCase) ||
                    familyName.StartsWith(kv.Key, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;
            }
            return null;
        }
    }

    public enum AreaSelectShape
    {
        Rect,
        Round,
        Lasso
    }

    public enum ImageBlendMode
    {
        AutoKnockout,
        BgMatch,
        Normal
    }

    public enum EraserMode
    {
        Brush,
        Box,
        Annot
    }

    public enum EraserShape
    {
        Round,
        Square
    }

    public enum StampSymbolKind
    {
        Tick,
        Cross
    }

    public sealed class InkStroke
    {
        public bool IsHighlighter;
        public bool IsEraser;
        public bool IsSquareCap;
        public Color Color = Color.Black;
        public float Opacity = 1.0f; // 0.10 .. 1.0
        public float WidthPts = 2.0f;
        public List<PointF> Points = new List<PointF>();

        public InkStroke Clone()
        {
            return new InkStroke
            {
                IsHighlighter = IsHighlighter,
                IsEraser = IsEraser,
                IsSquareCap = IsSquareCap,
                Color = Color,
                Opacity = Opacity,
                WidthPts = WidthPts,
                Points = new List<PointF>(Points)
            };
        }

        public RectangleF GetBoundsPts()
        {
            if (Points == null || Points.Count == 0) return RectangleF.Empty;
            float minX = Points[0].X, maxX = Points[0].X;
            float minY = Points[0].Y, maxY = Points[0].Y;
            for (int i = 1; i < Points.Count; i++)
            {
                if (Points[i].X < minX) minX = Points[i].X;
                if (Points[i].X > maxX) maxX = Points[i].X;
                if (Points[i].Y < minY) minY = Points[i].Y;
                if (Points[i].Y > maxY) maxY = Points[i].Y;
            }
            float pad = Math.Max(2f, WidthPts * 0.5f + 1.5f);
            return new RectangleF(minX - pad, minY - pad, (maxX - minX) + pad * 2f, (maxY - minY) + pad * 2f);
        }

        public void MoveBy(float dx, float dy)
        {
            if (Points == null) return;
            for (int i = 0; i < Points.Count; i++)
                Points[i] = new PointF(Points[i].X + dx, Points[i].Y + dy);
        }

        public bool HitTest(float xPts, float yPts, float radiusPts)
        {
            if (Points == null || Points.Count == 0) return false;
            float tol = radiusPts + WidthPts * 0.5f;
            float tolSq = tol * tol;
            if (Points.Count == 1)
            {
                float dx = xPts - Points[0].X;
                float dy = yPts - Points[0].Y;
                return (dx * dx + dy * dy) <= tolSq;
            }
            for (int i = 0; i < Points.Count - 1; i++)
            {
                if (DistToSegmentSq(xPts, yPts, Points[i].X, Points[i].Y, Points[i + 1].X, Points[i + 1].Y) <= tolSq)
                    return true;
            }
            return false;
        }

        private static float DistToSegmentSq(float px, float py, float ax, float ay, float bx, float by)
        {
            float abx = bx - ax;
            float aby = by - ay;
            float lenSq = abx * abx + aby * aby;
            if (lenSq <= 0.0001f)
            {
                float dx = px - ax;
                float dy = py - ay;
                return dx * dx + dy * dy;
            }
            float t = ((px - ax) * abx + (py - ay) * aby) / lenSq;
            if (t < 0f) t = 0f;
            else if (t > 1f) t = 1f;
            float cx = ax + t * abx;
            float cy = ay + t * aby;
            float ddx = px - cx;
            float ddy = py - cy;
            return ddx * ddx + ddy * ddy;
        }
    }

    public sealed class TextAnnotation
    {
        public float XPts;
        public float YPts;
        public string Text = "";
        public string FontFamily = "Arial";
        public float FontSizePts = 14f;
        public bool Bold;
        public bool Italic;
        public bool Underline;
        public Color Color = Color.FromArgb(15, 23, 42);

        public TextAnnotation Clone()
        {
            return new TextAnnotation
            {
                XPts = XPts,
                YPts = YPts,
                Text = Text,
                FontFamily = FontFamily,
                FontSizePts = FontSizePts,
                Bold = Bold,
                Italic = Italic,
                Underline = Underline,
                Color = Color
            };
        }

        public FontStyle GetFontStyle()
        {
            FontStyle fs = FontStyle.Regular;
            if (Bold) fs |= FontStyle.Bold;
            if (Italic) fs |= FontStyle.Italic;
            if (Underline) fs |= FontStyle.Underline;
            return fs;
        }

        public Font CreateFont(float scalePtsToPx)
        {
            float safeScale = (float.IsNaN(scalePtsToPx) || float.IsInfinity(scalePtsToPx) || scalePtsToPx <= 0f) ? 1.0f : scalePtsToPx;
            float baseSize = (float.IsNaN(FontSizePts) || float.IsInfinity(FontSizePts)) ? 12f : FontSizePts;
            float maxEm = Math.Max(400f, 400f * safeScale);
            float emPx = Math.Max(4f, Math.Min(maxEm, baseSize * safeScale));
            string fam = string.IsNullOrWhiteSpace(FontFamily) ? "Arial" : FontFamily;
            FontStyle style = GetFontStyle();
            FontStyle safeStyle = style;
            try
            {
                FontFamily embeddedFf = EmbeddedFontRegistry.ResolveFontFamily(fam);
                if (embeddedFf != null)
                {
                    if (!embeddedFf.IsStyleAvailable(style))
                    {
                        safeStyle = FontStyle.Regular;
                        if (Bold && embeddedFf.IsStyleAvailable(FontStyle.Bold)) safeStyle |= FontStyle.Bold;
                        if (Italic && embeddedFf.IsStyleAvailable(FontStyle.Italic)) safeStyle |= FontStyle.Italic;
                        if (Underline && embeddedFf.IsStyleAvailable(FontStyle.Underline)) safeStyle |= FontStyle.Underline;
                    }
                    return new Font(embeddedFf, emPx, safeStyle, GraphicsUnit.Pixel);
                }

                // Inspect style availability with temporary FontFamily,
                // then construct Font by NAME string so the returned Font NEVER references a disposed FontFamily!
                using (var ff = new FontFamily(fam))
                {
                    if (!ff.IsStyleAvailable(style))
                    {
                        safeStyle = FontStyle.Regular;
                        if (Bold && ff.IsStyleAvailable(FontStyle.Bold)) safeStyle |= FontStyle.Bold;
                        if (Italic && ff.IsStyleAvailable(FontStyle.Italic)) safeStyle |= FontStyle.Italic;
                        if (Underline && ff.IsStyleAvailable(FontStyle.Underline)) safeStyle |= FontStyle.Underline;
                    }
                    fam = ff.Name;
                }
                return new Font(fam, emPx, safeStyle, GraphicsUnit.Pixel);
            }
            catch
            {
                try { return new Font("Arial", emPx, safeStyle, GraphicsUnit.Pixel); }
                catch { return new Font("Arial", emPx, FontStyle.Regular, GraphicsUnit.Pixel); }
            }
        }

        public RectangleF MeasureBoundsPts(Graphics g)
        {
            SizeF sz = AnnotationRenderer.MeasureTextSizePts(g, this);
            float w = Math.Max(FontSizePts * 0.9f, sz.Width + 6f);
            float h = Math.Max(FontSizePts * 1.25f, sz.Height + 3f);
            return new RectangleF(XPts, YPts, w, h);
        }
    }

    public sealed class SymbolAnnotation
    {
        public StampSymbolKind Kind = StampSymbolKind.Tick;
        public float XPts; // center X in visual PDF pts
        public float YPts; // center Y in visual PDF pts
        public float SizePts = 22f;
        public Color Color = Color.FromArgb(22, 163, 74);

        public SymbolAnnotation Clone()
        {
            return new SymbolAnnotation
            {
                Kind = Kind,
                XPts = XPts,
                YPts = YPts,
                SizePts = SizePts,
                Color = Color
            };
        }

        public RectangleF GetBoundsPts()
        {
            float half = Math.Max(6f, SizePts * 0.5f);
            return new RectangleF(XPts - half, YPts - half, half * 2f, half * 2f);
        }
    }

    public sealed class WhiteoutRect
    {
        public float XPts;
        public float YPts;
        public float WidthPts;
        public float HeightPts;
        public Color Color = Color.White;
        public bool HasBorder;
        public Color BorderColor = Color.FromArgb(203, 213, 225);

        public WhiteoutRect Clone()
        {
            return new WhiteoutRect
            {
                XPts = XPts,
                YPts = YPts,
                WidthPts = WidthPts,
                HeightPts = HeightPts,
                Color = Color,
                HasBorder = HasBorder,
                BorderColor = BorderColor
            };
        }

        public RectangleF GetBoundsPts()
        {
            float x = WidthPts >= 0 ? XPts : XPts + WidthPts;
            float y = HeightPts >= 0 ? YPts : YPts + HeightPts;
            return new RectangleF(x, y, Math.Abs(WidthPts), Math.Abs(HeightPts));
        }

        public bool HitTest(float xPts, float yPts)
        {
            return GetBoundsPts().Contains(xPts, yPts);
        }
    }

    public sealed class ImageAnnotation : IDisposable
    {
        public float XPts;
        public float YPts;
        public float WidthPts;
        public float HeightPts;
        public Bitmap RawBitmap;
        public bool IsEllipse;
        public PointF[] NormClipPolygon; // optional 0..1 normalized lasso polygon
        public ImageBlendMode BlendMode = ImageBlendMode.AutoKnockout;
        public int BlendTolerance = 24;  // 0..60
        public int FeatherPx = 1;        // 0..10
        public Color SourceBgColor = Color.White;
        public Color TargetBgColor = Color.White;
        public float Opacity = 1.0f;     // 0.1..1.0
        public float RotationDeg = 0f;   // smooth free rotation (-180..+180 deg, CW in UI space)

        // Signature-only dynamic ink styling (never modifies background color!)
        public bool IsSignature;
        public bool RecolorInk;
        public Color InkColor = Color.FromArgb(15, 23, 42);
        public int InkDarkness;          // -50 (Halka/Light) .. +100 (Dark/Deep)
        public int InkThickness;         // -2 (Thin/Patla) .. +4 (Thick/Mota)

        private Bitmap _cachedBmp;
        private Bitmap _cachedRawRef;
        private string _cacheKey;

        public ImageAnnotation Clone()
        {
            Bitmap rawCopy = null;
            if (RawBitmap != null)
            {
                try { rawCopy = new Bitmap(RawBitmap); } catch { rawCopy = null; }
            }
            PointF[] polyCopy = null;
            if (NormClipPolygon != null && NormClipPolygon.Length > 0)
            {
                polyCopy = new PointF[NormClipPolygon.Length];
                Array.Copy(NormClipPolygon, polyCopy, NormClipPolygon.Length);
            }
            return new ImageAnnotation
            {
                XPts = XPts,
                YPts = YPts,
                WidthPts = WidthPts,
                HeightPts = HeightPts,
                RawBitmap = rawCopy,
                IsEllipse = IsEllipse,
                NormClipPolygon = polyCopy,
                BlendMode = BlendMode,
                BlendTolerance = BlendTolerance,
                FeatherPx = FeatherPx,
                SourceBgColor = SourceBgColor,
                TargetBgColor = TargetBgColor,
                Opacity = Opacity,
                RotationDeg = RotationDeg,
                IsSignature = IsSignature,
                RecolorInk = RecolorInk,
                InkColor = InkColor,
                InkDarkness = InkDarkness,
                InkThickness = InkThickness
            };
        }

        public void InvalidateCache()
        {
            if (_cachedBmp != null)
            {
                try { _cachedBmp.Dispose(); } catch { }
                _cachedBmp = null;
            }
            _cachedRawRef = null;
            _cacheKey = null;
        }

        public void Dispose()
        {
            InvalidateCache();
            if (RawBitmap != null)
            {
                try { RawBitmap.Dispose(); } catch { }
                RawBitmap = null;
            }
        }

        public static float NormalizeAngleDeg(float deg)
        {
            if (float.IsNaN(deg) || float.IsInfinity(deg)) return 0f;
            float a = deg % 360f;
            if (a > 180f) a -= 360f;
            if (a <= -180f) a += 360f;
            return a;
        }

        public static void RotatePoint(float px, float py, float cx, float cy, float deg, out float ox, out float oy)
        {
            double rad = deg * (Math.PI / 180.0);
            float cos = (float)Math.Cos(rad);
            float sin = (float)Math.Sin(rad);
            float dx = px - cx;
            float dy = py - cy;
            ox = cx + dx * cos - dy * sin;
            oy = cy + dx * sin + dy * cos;
        }

        public RectangleF GetBoundsPts()
        {
            float x = WidthPts >= 0 ? XPts : XPts + WidthPts;
            float y = HeightPts >= 0 ? YPts : YPts + HeightPts;
            return new RectangleF(x, y, Math.Max(1f, Math.Abs(WidthPts)), Math.Max(1f, Math.Abs(HeightPts)));
        }

        public PointF GetCenterPts()
        {
            var b = GetBoundsPts();
            return new PointF(b.X + b.Width * 0.5f, b.Y + b.Height * 0.5f);
        }

        public PointF[] GetRotatedCornersPts()
        {
            var b = GetBoundsPts();
            var c = new PointF(b.X + b.Width * 0.5f, b.Y + b.Height * 0.5f);
            var pts = new PointF[4];
            float deg = NormalizeAngleDeg(RotationDeg);
            if (Math.Abs(deg) < 0.01f)
            {
                pts[0] = new PointF(b.Left, b.Top);
                pts[1] = new PointF(b.Right, b.Top);
                pts[2] = new PointF(b.Right, b.Bottom);
                pts[3] = new PointF(b.Left, b.Bottom);
                return pts;
            }
            float ox, oy;
            RotatePoint(b.Left, b.Top, c.X, c.Y, deg, out ox, out oy); pts[0] = new PointF(ox, oy);
            RotatePoint(b.Right, b.Top, c.X, c.Y, deg, out ox, out oy); pts[1] = new PointF(ox, oy);
            RotatePoint(b.Right, b.Bottom, c.X, c.Y, deg, out ox, out oy); pts[2] = new PointF(ox, oy);
            RotatePoint(b.Left, b.Bottom, c.X, c.Y, deg, out ox, out oy); pts[3] = new PointF(ox, oy);
            return pts;
        }

        public RectangleF GetRotatedAabbPts()
        {
            float deg = NormalizeAngleDeg(RotationDeg);
            if (Math.Abs(deg) < 0.01f) return GetBoundsPts();
            var pts = GetRotatedCornersPts();
            float minX = pts[0].X, maxX = pts[0].X, minY = pts[0].Y, maxY = pts[0].Y;
            for (int i = 1; i < 4; i++)
            {
                if (pts[i].X < minX) minX = pts[i].X;
                if (pts[i].X > maxX) maxX = pts[i].X;
                if (pts[i].Y < minY) minY = pts[i].Y;
                if (pts[i].Y > maxY) maxY = pts[i].Y;
            }
            return new RectangleF(minX, minY, Math.Max(1f, maxX - minX), Math.Max(1f, maxY - minY));
        }

        public bool HitTest(float xPts, float yPts)
        {
            return HitTestExpanded(xPts, yPts, 0f);
        }

        public bool HitTestExpanded(float xPts, float yPts, float padPts)
        {
            var b = GetBoundsPts();
            if (padPts != 0f) b.Inflate(padPts, padPts);
            float deg = NormalizeAngleDeg(RotationDeg);
            if (Math.Abs(deg) < 0.01f) return b.Contains(xPts, yPts);
            var c = new PointF(b.X + b.Width * 0.5f, b.Y + b.Height * 0.5f);
            float lx, ly;
            RotatePoint(xPts, yPts, c.X, c.Y, -deg, out lx, out ly);
            return b.Contains(lx, ly);
        }

        public Bitmap GetRenderedBitmap()
        {
            if (RawBitmap == null) return null;
            int polyHash = 0;
            if (NormClipPolygon != null && NormClipPolygon.Length > 0)
            {
                unchecked
                {
                    polyHash = NormClipPolygon.Length * 397;
                    for (int i = 0; i < NormClipPolygon.Length; i++)
                    {
                        polyHash = (polyHash * 31) ^ (int)Math.Round(NormClipPolygon[i].X * 10000f);
                        polyHash = (polyHash * 31) ^ (int)Math.Round(NormClipPolygon[i].Y * 10000f);
                    }
                }
            }
            string key = string.Format(CultureInfo.InvariantCulture,
                "{0}|{1}|{2}|{3:X6}|{4:X6}|{5:0.00}|{6}|{7:X8}|{8}|{9}|{10:X6}|{11}|{12}",
                (int)BlendMode, BlendTolerance, FeatherPx,
                SourceBgColor.ToArgb() & 0xFFFFFF,
                TargetBgColor.ToArgb() & 0xFFFFFF,
                Opacity,
                IsEllipse ? 1 : 0,
                polyHash,
                IsSignature ? 1 : 0,
                RecolorInk ? 1 : 0,
                InkColor.ToArgb() & 0xFFFFFF,
                InkDarkness,
                InkThickness);

            if (_cachedBmp != null && ReferenceEquals(_cachedRawRef, RawBitmap) && string.Equals(_cacheKey, key, StringComparison.Ordinal))
                return _cachedBmp;

            InvalidateCache();
            _cachedBmp = BuildProcessedBitmap();
            _cachedRawRef = RawBitmap;
            _cacheKey = key;
            return _cachedBmp;
        }

        private Bitmap BuildProcessedBitmap()
        {
            int w = Math.Max(1, RawBitmap.Width);
            int h = Math.Max(1, RawBitmap.Height);
            var dst = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            try
            {
            using (var g = Graphics.FromImage(dst))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                if (IsEllipse)
                {
                    using (var gp = new GraphicsPath())
                    {
                        gp.AddEllipse(0.5f, 0.5f, Math.Max(1f, w - 1f), Math.Max(1f, h - 1f));
                        g.SetClip(gp);
                        g.DrawImage(RawBitmap, new Rectangle(0, 0, w, h));
                        g.ResetClip();
                    }
                }
                else if (NormClipPolygon != null && NormClipPolygon.Length >= 3)
                {
                    var pts = new PointF[NormClipPolygon.Length];
                    for (int i = 0; i < pts.Length; i++)
                        pts[i] = new PointF(NormClipPolygon[i].X * w, NormClipPolygon[i].Y * h);
                    using (var gp = new GraphicsPath())
                    {
                        gp.AddPolygon(pts);
                        g.SetClip(gp);
                        g.DrawImage(RawBitmap, new Rectangle(0, 0, w, h));
                        g.ResetClip();
                    }
                }
                else
                {
                    g.DrawImage(RawBitmap, new Rectangle(0, 0, w, h));
                }
            }

            bool hasSigEffect = IsSignature && (RecolorInk || InkDarkness != 0 || InkThickness != 0);
            if (!hasSigEffect && BlendMode == ImageBlendMode.Normal && Opacity >= 0.995f)
                return dst;

            // Fast single-pass LockBits seamless background knock-out / color match + opacity!
            float sr = SourceBgColor.R;
            float sg = SourceBgColor.G;
            float sb = SourceBgColor.B;
            float tr = TargetBgColor.R;
            float tg = TargetBgColor.G;
            float tb = TargetBgColor.B;
            float tol = Math.Max(0f, Math.Min(80f, BlendTolerance));
            // For signatures with ink effects, ensure background paper is knocked out cleanly even if BlendMode was Normal or tol == 0!
            bool sigAutoKnock = hasSigEffect && BlendMode == ImageBlendMode.Normal;
            if ((sigAutoKnock || (hasSigEffect && RecolorInk)) && tol < 18f) tol = 24f;
            // Scale tolerance perceptually (0..60 maps nicely to RGB distance 0..160)
            float tolHigh = tol * 2.55f;
            float tolLow = tolHigh * 0.45f;
            float span = Math.Max(1f, tolHigh - tolLow);
            float opMul = Math.Max(0.05f, Math.Min(1.0f, Opacity));

            var rect = new Rectangle(0, 0, w, h);
            BitmapData bd = dst.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            try
            {
                int rowBytes = w * 4;
                byte[] row = new byte[rowBytes];
                for (int y = 0; y < h; y++)
                {
                    IntPtr ptr = new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride);
                    Marshal.Copy(ptr, row, 0, rowBytes);
                    for (int x = 0; x < rowBytes; x += 4)
                    {
                        byte a = row[x + 3];
                        if (a == 0) continue;

                        float pb = row[x];
                        float pg = row[x + 1];
                        float pr = row[x + 2];

                        if ((BlendMode == ImageBlendMode.AutoKnockout || sigAutoKnock) && tol > 0.5f)
                        {
                            float dr = pr - sr;
                            float dg = pg - sg;
                            float db = pb - sb;
                            float dist = (float)Math.Sqrt(0.30f * dr * dr + 0.59f * dg * dg + 0.11f * db * db);
                            if (dist <= tolLow)
                            {
                                row[x + 3] = 0;
                                continue;
                            }
                            if (dist < tolHigh)
                            {
                                float t = (dist - tolLow) / span;
                                // Smoothstep curve for silky halo-free edges!
                                float smooth = t * t * (3f - 2f * t);
                                a = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(a * smooth)));
                            }
                        }
                        else if (BlendMode == ImageBlendMode.BgMatch && tol > 0.5f)
                        {
                            float dr = pr - sr;
                            float dg = pg - sg;
                            float db = pb - sb;
                            float dist = (float)Math.Sqrt(0.30f * dr * dr + 0.59f * dg * dg + 0.11f * db * db);
                            if (dist < tolHigh)
                            {
                                if (hasSigEffect && dist <= tolLow)
                                {
                                    // For recolored signatures, keep matched background completely separate from ink
                                    row[x + 3] = 0;
                                    continue;
                                }
                                float mix = (dist <= tolLow) ? 1f : (1f - ((dist - tolLow) / span));
                                mix = mix * mix * (3f - 2f * mix);
                                row[x] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(pb + (tb - pb) * mix)));
                                row[x + 1] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(pg + (tg - pg) * mix)));
                                row[x + 2] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(pr + (tr - pr) * mix)));
                            }
                        }

                        if (!hasSigEffect && opMul < 0.995f)
                            a = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(a * opMul)));
                        row[x + 3] = a;
                    }
                    Marshal.Copy(row, 0, ptr, rowBytes);
                }
            }
            finally { dst.UnlockBits(bd); }

            // Signature-ONLY post pass: Thickness (Mota/Patla) + Darkness (Dark/Halka) + Dynamic Ink Recolor (BG untouched!)
            if (hasSigEffect)
            {
                ApplySignatureInkEffects(dst, RecolorInk, InkColor, InkDarkness, InkThickness, opMul);
            }
            // Soft feathered border for Rect/Round/Lasso when FeatherPx > 0 and BgMatch/Normal
            else if (FeatherPx > 0 && BlendMode != ImageBlendMode.AutoKnockout)
            {
                ApplyEdgeFeather(dst, FeatherPx);
            }
            return dst;
            }
            catch
            {
                try { dst.Dispose(); } catch { }
                throw;
            }
        }

        private static void ApplySignatureInkEffects(Bitmap bmp, bool recolorInk, Color inkColor, int inkDarkness, int inkThickness, float opMul)
        {
            int w = bmp.Width;
            int h = bmp.Height;
            int count = w * h;
            if (count <= 0) return;

            byte[] alphaBuf = new byte[count];
            byte[] rgbBuf = recolorInk ? null : new byte[count * 3];

            var rect = new Rectangle(0, 0, w, h);
            BitmapData bd = bmp.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            try
            {
                int rowBytes = w * 4;
                byte[] row = new byte[rowBytes];
                int idx = 0;
                int rIdx = 0;
                for (int y = 0; y < h; y++)
                {
                    IntPtr ptr = new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride);
                    Marshal.Copy(ptr, row, 0, rowBytes);
                    for (int x = 0; x < rowBytes; x += 4)
                    {
                        byte a = row[x + 3];
                        alphaBuf[idx++] = a;
                        if (rgbBuf != null)
                        {
                            rgbBuf[rIdx++] = row[x];
                            rgbBuf[rIdx++] = row[x + 1];
                            rgbBuf[rIdx++] = row[x + 2];
                        }
                    }
                }

                // 1. Morphological Thickness / Thinness ONLY on ink alpha channel (background stays alpha = 0!)
                if (inkThickness != 0)
                {
                    float resScale = Math.Max(1.0f, Math.Max(w, h) / 480f);
                    int radius = Math.Max(1, Math.Min(6, (int)Math.Round(Math.Abs(inkThickness) * 0.85f * resScale)));
                    bool dilate = (inkThickness > 0);
                    byte[] temp = new byte[count];
                    byte[] morph = new byte[count];

                    // Horizontal pass
                    for (int y = 0; y < h; y++)
                    {
                        int baseOff = y * w;
                        for (int x = 0; x < w; x++)
                        {
                            int x0 = Math.Max(0, x - radius);
                            int x1 = Math.Min(w - 1, x + radius);
                            byte best = alphaBuf[baseOff + x];
                            if (dilate)
                            {
                                for (int k = x0; k <= x1; k++)
                                {
                                    byte v = alphaBuf[baseOff + k];
                                    if (v > best) best = v;
                                }
                            }
                            else
                            {
                                for (int k = x0; k <= x1; k++)
                                {
                                    byte v = alphaBuf[baseOff + k];
                                    if (v < best) best = v;
                                }
                            }
                            temp[baseOff + x] = best;
                        }
                    }
                    // Vertical pass
                    for (int y = 0; y < h; y++)
                    {
                        int y0 = Math.Max(0, y - radius);
                        int y1 = Math.Min(h - 1, y + radius);
                        int baseOff = y * w;
                        for (int x = 0; x < w; x++)
                        {
                            byte best = temp[baseOff + x];
                            if (dilate)
                            {
                                for (int k = y0; k <= y1; k++)
                                {
                                    byte v = temp[k * w + x];
                                    if (v > best) best = v;
                                }
                            }
                            else
                            {
                                for (int k = y0; k <= y1; k++)
                                {
                                    byte v = temp[k * w + x];
                                    if (v < best) best = v;
                                }
                            }
                            morph[baseOff + x] = best;
                        }
                    }

                    // Fill RGB for newly dilated edge pixels from nearest original ink neighbor if not recoloring
                    if (!recolorInk && dilate)
                    {
                        byte[] newRgb = new byte[count * 3];
                        Array.Copy(rgbBuf, newRgb, rgbBuf.Length);
                        for (int y = 0; y < h; y++)
                        {
                            int baseOff = y * w;
                            for (int x = 0; x < w; x++)
                            {
                                int p = baseOff + x;
                                if (alphaBuf[p] < 16 && morph[p] >= 16)
                                {
                                    int bestA = 0;
                                    int bestP = p;
                                    int x0 = Math.Max(0, x - radius), x1 = Math.Min(w - 1, x + radius);
                                    int y0 = Math.Max(0, y - radius), y1 = Math.Min(h - 1, y + radius);
                                    for (int ky = y0; ky <= y1; ky++)
                                    {
                                        int kOff = ky * w;
                                        for (int kx = x0; kx <= x1; kx++)
                                        {
                                            int kp = kOff + kx;
                                            if (alphaBuf[kp] > bestA)
                                            {
                                                bestA = alphaBuf[kp];
                                                bestP = kp;
                                            }
                                        }
                                    }
                                    newRgb[p * 3] = rgbBuf[bestP * 3];
                                    newRgb[p * 3 + 1] = rgbBuf[bestP * 3 + 1];
                                    newRgb[p * 3 + 2] = rgbBuf[bestP * 3 + 2];
                                }
                            }
                        }
                        rgbBuf = newRgb;
                    }
                    alphaBuf = morph;
                }

                // 2. Write back with Darkness (Dark / Halka) curve + Dynamic Ink Color (BG alpha=0 NEVER touched!)
                double darkGamma = 1.0;
                double darkAlphaScale = 1.0;
                if (inkDarkness > 0)
                {
                    // Positive = richer, deeper, darker strokes!
                    double t = Math.Min(100, inkDarkness) / 100.0;
                    darkGamma = 1.0 - t * 0.68; // 1.0 -> 0.32 (boosts faint strokes heavily toward 255)
                    darkAlphaScale = 1.0 + t * 0.85;
                }
                else if (inkDarkness < 0)
                {
                    // Negative = softer, lighter ("Halka") strokes!
                    double t = Math.Max(-50, inkDarkness) / 50.0; // -1..0
                    darkAlphaScale = 1.0 + t * 0.65; // 1.0 -> 0.35
                }

                byte tR = inkColor.R;
                byte tG = inkColor.G;
                byte tB = inkColor.B;
                double shadeMul = (inkDarkness > 0) ? (1.0 - (Math.Min(100, inkDarkness) / 100.0) * 0.35) : 1.0;

                idx = 0;
                rIdx = 0;
                for (int y = 0; y < h; y++)
                {
                    IntPtr ptr = new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride);
                    for (int x = 0; x < rowBytes; x += 4)
                    {
                        byte origA = alphaBuf[idx++];
                        if (origA == 0)
                        {
                            row[x] = 0;
                            row[x + 1] = 0;
                            row[x + 2] = 0;
                            row[x + 3] = 0;
                            rIdx += 3;
                            continue;
                        }

                        double aNorm = origA / 255.0;
                        if (inkDarkness > 0)
                            aNorm = Math.Pow(aNorm, darkGamma);
                        aNorm = Math.Max(0.0, Math.Min(1.0, aNorm * darkAlphaScale * opMul));
                        byte finalA = (byte)Math.Round(aNorm * 255.0);

                        if (recolorInk)
                        {
                            // Exact dynamic ink color — BG stayed alpha 0 so page BG is 100% untouched!
                            row[x] = tB;
                            row[x + 1] = tG;
                            row[x + 2] = tR;
                        }
                        else
                        {
                            row[x] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(rgbBuf[rIdx] * shadeMul)));
                            row[x + 1] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(rgbBuf[rIdx + 1] * shadeMul)));
                            row[x + 2] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(rgbBuf[rIdx + 2] * shadeMul)));
                        }
                        row[x + 3] = finalA;
                        rIdx += 3;
                    }
                    Marshal.Copy(row, 0, ptr, rowBytes);
                }
            }
            finally { bmp.UnlockBits(bd); }
        }

        private static void ApplyEdgeFeather(Bitmap bmp, int featherPx)
        {
            int w = bmp.Width;
            int h = bmp.Height;
            int f = Math.Max(1, Math.Min(12, featherPx));
            if (w <= f * 2 || h <= f * 2) return;
            var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            try
            {
                int rowBytes = w * 4;
                byte[] row = new byte[rowBytes];
                for (int y = 0; y < h; y++)
                {
                    int dy = Math.Min(y, h - 1 - y);
                    IntPtr ptr = new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride);
                    Marshal.Copy(ptr, row, 0, rowBytes);
                    bool dirty = false;
                    for (int x = 0; x < w; x++)
                    {
                        int dx = Math.Min(x, w - 1 - x);
                        int d = Math.Min(dx, dy);
                        if (d < f)
                        {
                            float t = (d + 0.5f) / f;
                            float smooth = t * t * (3f - 2f * t);
                            int idx = x * 4 + 3;
                            row[idx] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(row[idx] * smooth)));
                            dirty = true;
                        }
                    }
                    if (dirty) Marshal.Copy(row, 0, ptr, rowBytes);
                }
            }
            finally { bmp.UnlockBits(bd); }
        }
    }

    public sealed class PageAnnotations
    {
        public List<InkStroke> Strokes = new List<InkStroke>();
        public List<TextAnnotation> Texts = new List<TextAnnotation>();
        public List<SymbolAnnotation> Symbols = new List<SymbolAnnotation>();
        public List<WhiteoutRect> Whiteouts = new List<WhiteoutRect>();
        public List<ImageAnnotation> Images = new List<ImageAnnotation>();
        public bool FlattenRedacted;

        public bool HasAny
        {
            get { return Strokes.Count > 0 || Texts.Count > 0 || Symbols.Count > 0 || Whiteouts.Count > 0 || Images.Count > 0; }
        }

        public bool HasInk
        {
            get
            {
                for (int i = 0; i < Strokes.Count; i++)
                    if (!Strokes[i].IsEraser) return true;
                return false;
            }
        }

        public bool HasErasers
        {
            get
            {
                if (Whiteouts.Count > 0) return true;
                for (int i = 0; i < Strokes.Count; i++)
                    if (Strokes[i].IsEraser) return true;
                return false;
            }
        }

        public void ClearInk()
        {
            for (int i = Strokes.Count - 1; i >= 0; i--)
                if (!Strokes[i].IsEraser) Strokes.RemoveAt(i);
        }

        public void ClearErasers()
        {
            Whiteouts.Clear();
            for (int i = Strokes.Count - 1; i >= 0; i--)
                if (Strokes[i].IsEraser) Strokes.RemoveAt(i);
            FlattenRedacted = false;
        }

        public void ClearAll()
        {
            Strokes.Clear();
            Texts.Clear();
            Symbols.Clear();
            Whiteouts.Clear();
            for (int i = 0; i < Images.Count; i++) Images[i].Dispose();
            Images.Clear();
            FlattenRedacted = false;
        }

        public PageAnnotations Clone()
        {
            var c = new PageAnnotations();
            c.FlattenRedacted = FlattenRedacted;
            foreach (var s in Strokes) c.Strokes.Add(s.Clone());
            foreach (var t in Texts) c.Texts.Add(t.Clone());
            foreach (var sym in Symbols) c.Symbols.Add(sym.Clone());
            foreach (var wo in Whiteouts) c.Whiteouts.Add(wo.Clone());
            foreach (var im in Images) c.Images.Add(im.Clone());
            return c;
        }
    }

    public sealed class PdfOverlayImageItem
    {
        public string ResourceName;
        public int PixelWidth;
        public int PixelHeight;
        public byte[] RgbZlib;
        public byte[] AlphaZlib;
    }

    public sealed class PdfOverlayExtGState
    {
        public string ResourceName;
        public float Opacity;
        public bool Multiply;
    }

    public sealed class PdfOverlayFont
    {
        public string ResourceName;
        public string BaseFontName;
    }

    public sealed class PdfAnnotationOverlay
    {
        public byte[] ContentStreamBytes;
        public List<PdfOverlayExtGState> ExtGStates = new List<PdfOverlayExtGState>();
        public List<PdfOverlayFont> Fonts = new List<PdfOverlayFont>();
        public List<PdfOverlayImageItem> Images = new List<PdfOverlayImageItem>();
    }

    public static class AnnotationRenderer
    {
        public static SizeF MeasureTextSizePts(Graphics g, TextAnnotation ta)
        {
            string display = string.IsNullOrEmpty(ta.Text) ? "Text" : ta.Text;
            lock (_fontCacheLock)
            {
                Font font = GetCachedFont(ta.FontFamily, ta.FontSizePts, ta.GetFontStyle());
                return g.MeasureString(display, font, new PointF(0, 0), StringFormat.GenericTypographic);
            }
        }

        internal static Font GetCachedFont(string family, float emPx, FontStyle style)
        {
            float safeEm = (float.IsNaN(emPx) || float.IsInfinity(emPx)) ? 12f : emPx;
            float qEm = (float)Math.Round(Math.Max(4f, Math.Min(400f, safeEm)) * 2f) * 0.5f;
            string fam = string.IsNullOrWhiteSpace(family) ? "Arial" : family;
            string key = fam + "|" + qEm.ToString("0.0", CultureInfo.InvariantCulture) + "|" + (int)style;
            lock (_fontCacheLock)
            {
                Font cached;
                if (_fontCache.TryGetValue(key, out cached))
                    return cached;
                if (_fontCache.Count > 120)
                {
                    foreach (var kv in _fontCache) { try { kv.Value.Dispose(); } catch { } }
                    _fontCache.Clear();
                }
                var ta = new TextAnnotation
                {
                    FontFamily = fam,
                    FontSizePts = qEm,
                    Bold = (style & FontStyle.Bold) != 0,
                    Italic = (style & FontStyle.Italic) != 0,
                    Underline = (style & FontStyle.Underline) != 0
                };
                Font created = ta.CreateFont(1.0f);
                _fontCache[key] = created;
                return created;
            }
        }

        private static readonly object _fontCacheLock = new object();
        private static readonly Dictionary<string, Font> _fontCache = new Dictionary<string, Font>(StringComparer.Ordinal);

        /// <summary>
        /// TRUE Adobe Acrobat Pro Multiply blend:
        /// Keeps PDF text 100% JET-BLACK and razor-sharp even at 100% Highlighter opacity!
        /// White paper becomes pure neon highlighter color; black text stays black.
        /// </summary>
        public static void ApplyMultiplyHighlighterToBitmap(
            Bitmap dstBmp,
            InkStroke st,
            double originXPts,
            double originYPts,
            double screenOriginX,
            double screenOriginY,
            double scaleX,
            double scaleY,
            float avgScale)
        {
            if (dstBmp == null || st == null || st.Points == null || st.Points.Count == 0) return;

            // Render opaque mask of ONLY the stroke onto a tight-sized 24bpp/32bpp bitmap
            int w = dstBmp.Width;
            int h = dstBmp.Height;
            if (w <= 0 || h <= 0) return;

            using (var maskBmp = new Bitmap(w, h, PixelFormat.Format32bppArgb))
            {
                using (var mg = Graphics.FromImage(maskBmp))
                {
                    mg.Clear(Color.Transparent);
                    mg.SmoothingMode = SmoothingMode.AntiAlias;
                    float strokePx = Math.Max(1f, st.WidthPts * avgScale);
                    if (st.Points.Count == 1)
                    {
                        float x = (float)(screenOriginX + (st.Points[0].X - originXPts) * scaleX);
                        float y = (float)(screenOriginY + (st.Points[0].Y - originYPts) * scaleY);
                        mg.FillEllipse(Brushes.White, x - strokePx * 0.5f, y - strokePx * 0.5f, strokePx, strokePx);
                    }
                    else
                    {
                        using (var pen = new Pen(Color.White, strokePx))
                        {
                            pen.LineJoin = LineJoin.Round;
                            pen.StartCap = LineCap.Square;
                            pen.EndCap = LineCap.Square;
                            if (st.Points.Count == 2)
                            {
                                float x0 = (float)(screenOriginX + (st.Points[0].X - originXPts) * scaleX);
                                float y0 = (float)(screenOriginY + (st.Points[0].Y - originYPts) * scaleY);
                                float x1 = (float)(screenOriginX + (st.Points[1].X - originXPts) * scaleX);
                                float y1 = (float)(screenOriginY + (st.Points[1].Y - originYPts) * scaleY);
                                mg.DrawLine(pen, x0, y0, x1, y1);
                            }
                            else
                            {
                                var pts = new PointF[st.Points.Count];
                                for (int i = 0; i < st.Points.Count; i++)
                                {
                                    pts[i] = new PointF(
                                        (float)(screenOriginX + (st.Points[i].X - originXPts) * scaleX),
                                        (float)(screenOriginY + (st.Points[i].Y - originYPts) * scaleY));
                                }
                                using (var gp = new GraphicsPath())
                                {
                                    gp.AddCurve(pts, 0.38f);
                                    mg.DrawPath(pen, gp);
                                }
                            }
                        }
                    }
                }

                float op = Math.Max(0.05f, Math.Min(1.0f, st.Opacity));
                float sr = st.Color.R;
                float sg = st.Color.G;
                float sb = st.Color.B;

                var rect = new Rectangle(0, 0, w, h);
                BitmapData bdDst = null;
                BitmapData bdMask = null;
                try
                {
                    bdDst = dstBmp.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
                    bdMask = maskBmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                    int rowBytes = w * 4;
                    byte[] dstRow = new byte[rowBytes];
                    byte[] maskRow = new byte[rowBytes];
                    for (int y = 0; y < h; y++)
                    {
                        IntPtr pDst = new IntPtr(bdDst.Scan0.ToInt64() + (long)y * bdDst.Stride);
                        IntPtr pMask = new IntPtr(bdMask.Scan0.ToInt64() + (long)y * bdMask.Stride);
                        Marshal.Copy(pDst, dstRow, 0, rowBytes);
                        Marshal.Copy(pMask, maskRow, 0, rowBytes);
                        bool dirty = false;
                        for (int x = 0; x < rowBytes; x += 4)
                        {
                            byte ma = maskRow[x + 3];
                            if (ma == 0) continue;
                            float a = (ma / 255f) * op;
                            float mB = 1f - a * (1f - sb / 255f);
                            float mG = 1f - a * (1f - sg / 255f);
                            float mR = 1f - a * (1f - sr / 255f);
                            dstRow[x] = (byte)(dstRow[x] * mB + 0.5f);
                            dstRow[x + 1] = (byte)(dstRow[x + 1] * mG + 0.5f);
                            dstRow[x + 2] = (byte)(dstRow[x + 2] * mR + 0.5f);
                            dirty = true;
                        }
                        if (dirty) Marshal.Copy(dstRow, 0, pDst, rowBytes);
                    }
                }
                finally
                {
                    if (bdDst != null) { try { dstBmp.UnlockBits(bdDst); } catch { } }
                    if (bdMask != null) { try { maskBmp.UnlockBits(bdMask); } catch { } }
                }
            }
        }

        /// <summary>
        /// Samples dominant background color (quantized mode + exact bucket average) from a bitmap region.
        /// Works for pure white paper, cream/tinted scans, yellow invoice cells, AND dark colored banners!
        /// </summary>
        public static Color SampleDominantBgColor(Bitmap bmp, Rectangle rect, Rectangle excludeInner)
        {
            if (bmp == null || bmp.Width <= 0 || bmp.Height <= 0) return Color.White;
            Rectangle bounds = Rectangle.Intersect(new Rectangle(0, 0, bmp.Width, bmp.Height), rect);
            if (bounds.Width <= 0 || bounds.Height <= 0) return Color.White;

            bool hasExclude = excludeInner.Width > 2 && excludeInner.Height > 2;
            var counts = new Dictionary<int, int>();
            var sumR = new Dictionary<int, long>();
            var sumG = new Dictionary<int, long>();
            var sumB = new Dictionary<int, long>();

            long totalPixels = hasExclude
                ? Math.Max(1L, (long)bounds.Width * bounds.Height - (long)Math.Max(0, Math.Min(bounds.Right, excludeInner.Right) - Math.Max(bounds.Left, excludeInner.Left)) * Math.Max(0, Math.Min(bounds.Bottom, excludeInner.Bottom) - Math.Max(bounds.Top, excludeInner.Top)))
                : Math.Max(1L, (long)bounds.Width * bounds.Height);
            int step = Math.Max(1, (int)Math.Sqrt(totalPixels / 640.0));

            BitmapData bd = null;
            try
            {
                bd = bmp.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                int stride = bd.Stride;
                int rowLen = bounds.Width * 4;
                byte[] row = new byte[rowLen];
                int sampled = 0;

                if (hasExclude)
                {
                    int exL = Math.Max(0, excludeInner.Left - bounds.Left);
                    int exR = Math.Min(bounds.Width, excludeInner.Right - bounds.Left);
                    int exT = Math.Max(0, excludeInner.Top - bounds.Top);
                    int exB = Math.Min(bounds.Height, excludeInner.Bottom - bounds.Top);
                    int bandStep = Math.Max(1, step);
                    for (int y = 0; y < bounds.Height; y++)
                    {
                        bool inTopOrBot = (y < exT || y >= exB);
                        if (!inTopOrBot && (y % bandStep) != 0 && y != bounds.Height - 1) continue;
                        if (inTopOrBot && (y % Math.Max(1, bandStep / 2)) != 0 && y != 0 && y != bounds.Height - 1) continue;
                        IntPtr ptr = new IntPtr(bd.Scan0.ToInt64() + (long)y * stride);
                        Marshal.Copy(ptr, row, 0, rowLen);
                        int xStep = inTopOrBot ? Math.Max(1, bandStep) : 1;
                        for (int x = 0; x < bounds.Width; x += xStep)
                        {
                            if (!inTopOrBot && x >= exL && x < exR) { x = exR - 1; continue; }
                            if (!inTopOrBot && (x % Math.Max(1, bandStep / 2)) != 0 && x != 0 && x != exL - 1 && x != exR && x != bounds.Width - 1) continue;
                            int p = x * 4;
                            byte b = row[p];
                            byte g = row[p + 1];
                            byte r = row[p + 2];
                            byte a = row[p + 3];
                            if (a < 200) continue;
                            int key = ((r >> 3) << 10) | ((g >> 3) << 5) | (b >> 3);
                            int c;
                            if (counts.TryGetValue(key, out c)) { counts[key] = c + 1; sumR[key] += r; sumG[key] += g; sumB[key] += b; }
                            else { counts[key] = 1; sumR[key] = r; sumG[key] = g; sumB[key] = b; }
                            sampled++;
                        }
                    }
                }
                else
                {
                    for (int y = 0; y < bounds.Height; y += step)
                    {
                        IntPtr ptr = new IntPtr(bd.Scan0.ToInt64() + (long)y * stride);
                        Marshal.Copy(ptr, row, 0, rowLen);
                        for (int x = 0; x < bounds.Width; x += step)
                        {
                            int p = x * 4;
                            byte b = row[p];
                            byte g = row[p + 1];
                            byte r = row[p + 2];
                            byte a = row[p + 3];
                            if (a < 200) continue;

                            int key = ((r >> 3) << 10) | ((g >> 3) << 5) | (b >> 3);
                            int c;
                            if (counts.TryGetValue(key, out c)) { counts[key] = c + 1; sumR[key] += r; sumG[key] += g; sumB[key] += b; }
                            else { counts[key] = 1; sumR[key] = r; sumG[key] = g; sumB[key] = b; }
                            sampled++;
                        }
                    }
                }

                if (sampled == 0 || counts.Count == 0) return Color.White;

                int bestKey = -1;
                int bestCount = -1;
                double bestLum = -1;
                foreach (var kv in counts)
                {
                    int k = kv.Key;
                    int cnt = kv.Value;
                    double avgR = sumR[k] / (double)cnt;
                    double avgG = sumG[k] / (double)cnt;
                    double avgB = sumB[k] / (double)cnt;
                    double lum = 0.299 * avgR + 0.587 * avgG + 0.114 * avgB;
                    // Break near-ties (within 10%) in favor of lighter paper background over dark text strokes
                    bool better = (cnt > bestCount * 1.10) || (cnt >= bestCount * 0.90 && lum > bestLum);
                    if (bestKey < 0 || better)
                    {
                        bestKey = k;
                        bestCount = cnt;
                        bestLum = lum;
                    }
                }

                if (bestKey < 0 || bestCount <= 0) return Color.White;
                int rr = Math.Max(0, Math.Min(255, (int)Math.Round(sumR[bestKey] / (double)bestCount)));
                int gg = Math.Max(0, Math.Min(255, (int)Math.Round(sumG[bestKey] / (double)bestCount)));
                int bb = Math.Max(0, Math.Min(255, (int)Math.Round(sumB[bestKey] / (double)bestCount)));
                return Color.FromArgb(255, rr, gg, bb);
            }
            catch
            {
                return Color.White;
            }
            finally
            {
                if (bd != null) { try { bmp.UnlockBits(bd); } catch { } }
            }
        }

        /// <summary>
        /// Samples perimeter background color and reports whether the image has a uniform solid background
        /// (great for auto-detecting signatures/stamps/text snips vs colorful photos!).
        /// </summary>
        public static Color SamplePerimeterBgColor(Bitmap bmp, out bool isUniformBg)
        {
            isUniformBg = true;
            if (bmp == null || bmp.Width < 2 || bmp.Height < 2) return Color.White;
            Rectangle full = new Rectangle(0, 0, bmp.Width, bmp.Height);
            int pad = Math.Max(2, Math.Min(12, Math.Min(bmp.Width, bmp.Height) / 8));
            Rectangle inner = (bmp.Width > pad * 2 + 4 && bmp.Height > pad * 2 + 4)
                ? new Rectangle(pad, pad, bmp.Width - pad * 2, bmp.Height - pad * 2)
                : Rectangle.Empty;
            Color dom = SampleDominantBgColor(bmp, full, inner);

            // Check what fraction of perimeter pixels are close to dominant color
            int total = 0, match = 0;
            int stepX = Math.Max(1, bmp.Width / 40);
            int stepY = Math.Max(1, bmp.Height / 40);
            try
            {
                for (int x = 0; x < bmp.Width; x += stepX)
                {
                    Color cTop = bmp.GetPixel(x, 0);
                    if (cTop.A >= 30) { total++; if (ColorClose(cTop, dom, 38)) match++; }
                    Color cBot = bmp.GetPixel(x, bmp.Height - 1);
                    if (cBot.A >= 30) { total++; if (ColorClose(cBot, dom, 38)) match++; }
                }
                for (int y = 0; y < bmp.Height; y += stepY)
                {
                    Color cL = bmp.GetPixel(0, y);
                    if (cL.A >= 30) { total++; if (ColorClose(cL, dom, 38)) match++; }
                    Color cR = bmp.GetPixel(bmp.Width - 1, y);
                    if (cR.A >= 30) { total++; if (ColorClose(cR, dom, 38)) match++; }
                }
                isUniformBg = (total == 0) || ((match / (double)total) >= 0.62);
            }
            catch { isUniformBg = true; }
            return dom;
        }

        /// <summary>
        /// Fast heuristic to distinguish scanned/transparent signatures (monochrome/ink strokes on uniform paper)
        /// from colorful photographs or screenshots.
        /// </summary>
        public static bool DetectLikelySignature(Bitmap bmp, Color srcBg, bool isUniformBg)
        {
            if (bmp == null || bmp.Width < 12 || bmp.Height < 12) return false;
            float bgLum = 0.299f * srcBg.R + 0.587f * srcBg.G + 0.114f * srcBg.B;
            bool transparentBg = false;
            int stepX = Math.Max(1, bmp.Width / 48);
            int stepY = Math.Max(1, bmp.Height / 48);
            int total = 0, transCount = 0, fgCount = 0, inkLikeCount = 0;

            try
            {
                for (int y = 0; y < bmp.Height; y += stepY)
                {
                    for (int x = 0; x < bmp.Width; x += stepX)
                    {
                        Color c = bmp.GetPixel(x, y);
                        total++;
                        if (c.A < 30) { transCount++; continue; }
                        float dr = c.R - srcBg.R;
                        float dg = c.G - srcBg.G;
                        float db = c.B - srcBg.B;
                        float dist = (float)Math.Sqrt(0.30f * dr * dr + 0.59f * dg * dg + 0.11f * db * db);
                        if (!isUniformBg || dist > 38f)
                        {
                            fgCount++;
                            int maxC = Math.Max(c.R, Math.Max(c.G, c.B));
                            int minC = Math.Min(c.R, Math.Min(c.G, c.B));
                            int sat = maxC - minC;
                            float lum = 0.299f * c.R + 0.587f * c.G + 0.114f * c.B;
                            // Ink signature strokes are dark/grayscale OR typical blue/red/green ballpoint ink
                            if (lum < 155f || (sat > 35 && lum < 210f))
                                inkLikeCount++;
                        }
                    }
                }
            }
            catch { return false; }

            if (total == 0) return false;
            transparentBg = (transCount / (double)total) >= 0.35;
            if (!transparentBg && (!isUniformBg || bgLum < 165f)) return false;
            double fgRatio = fgCount / (double)total;
            double inkRatio = fgCount > 0 ? (inkLikeCount / (double)fgCount) : 0.0;
            return fgRatio >= 0.005 && fgRatio <= 0.45 && inkRatio >= 0.65;
        }

        private static bool ColorClose(Color a, Color b, int tol)
        {
            return Math.Abs(a.R - b.R) <= tol && Math.Abs(a.G - b.G) <= tol && Math.Abs(a.B - b.B) <= tol;
        }

        public static void DrawImagesOnGraphics(
            Graphics g,
            PageAnnotations ann,
            double originXPts,
            double originYPts,
            double screenOriginX,
            double screenOriginY,
            double scaleX,
            double scaleY,
            bool fastDragMode)
        {
            if (ann == null || ann.Images == null || ann.Images.Count == 0) return;
            var oldInterp = g.InterpolationMode;
            var oldComp = g.CompositingMode;
            g.CompositingMode = CompositingMode.SourceOver;
            g.InterpolationMode = fastDragMode ? InterpolationMode.Bilinear : InterpolationMode.HighQualityBicubic;

            for (int i = 0; i < ann.Images.Count; i++)
            {
                var im = ann.Images[i];
                Bitmap bmp = im.GetRenderedBitmap();
                if (bmp == null) continue;
                var b = im.GetBoundsPts();
                float x = (float)(screenOriginX + (b.X - originXPts) * scaleX);
                float y = (float)(screenOriginY + (b.Y - originYPts) * scaleY);
                float w = (float)(b.Width * scaleX);
                float h = (float)(b.Height * scaleY);
                if (w < 1f || h < 1f) continue;
                float rotDeg = ImageAnnotation.NormalizeAngleDeg(im.RotationDeg);
                if (Math.Abs(rotDeg) < 0.01f)
                {
                    g.DrawImage(bmp, new RectangleF(x, y, w, h));
                }
                else
                {
                    float cx = x + w * 0.5f;
                    float cy = y + h * 0.5f;
                    var gs = g.Save();
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TranslateTransform(cx, cy);
                    g.RotateTransform(rotDeg);
                    g.DrawImage(bmp, new RectangleF(-w * 0.5f, -h * 0.5f, w, h));
                    g.Restore(gs);
                }
            }
            g.InterpolationMode = oldInterp;
            g.CompositingMode = oldComp;
        }

        public static void DrawErasersOnGraphics(
            Graphics g,
            PageAnnotations ann,
            double originXPts,
            double originYPts,
            double screenOriginX,
            double screenOriginY,
            double scaleX,
            double scaleY)
        {
            if (ann == null || !ann.HasErasers) return;

            var oldSmooth = g.SmoothingMode;
            var oldComp = g.CompositingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.CompositingMode = CompositingMode.SourceOver;

            float avgScale = (float)((scaleX + scaleY) * 0.5);

            // 1. Whiteout rectangles (crisp opaque vector cover-up boxes)
            for (int i = 0; i < ann.Whiteouts.Count; i++)
            {
                var wo = ann.Whiteouts[i];
                var b = wo.GetBoundsPts();
                if (b.Width < 0.2f || b.Height < 0.2f) continue;
                float x = (float)(screenOriginX + (b.X - originXPts) * scaleX);
                float y = (float)(screenOriginY + (b.Y - originYPts) * scaleY);
                float w = (float)(b.Width * scaleX);
                float h = (float)(b.Height * scaleY);
                using (var br = new SolidBrush(Color.FromArgb(255, wo.Color.R, wo.Color.G, wo.Color.B)))
                    g.FillRectangle(br, x, y, w, h);
                if (wo.HasBorder)
                {
                    using (var pen = new Pen(Color.FromArgb(255, wo.BorderColor.R, wo.BorderColor.G, wo.BorderColor.B), Math.Max(0.8f, 0.75f * avgScale)))
                        g.DrawRectangle(pen, x, y, w, h);
                }
            }

            // 2. Opaque Eraser brush strokes
            for (int i = 0; i < ann.Strokes.Count; i++)
            {
                var st = ann.Strokes[i];
                if (!st.IsEraser) continue;
                DrawInkStroke(g, st, originXPts, originYPts, screenOriginX, screenOriginY, scaleX, scaleY, avgScale);
            }

            g.SmoothingMode = oldSmooth;
            g.CompositingMode = oldComp;
        }

        public static void DrawOnGraphics(
            Graphics g,
            PageAnnotations ann,
            double originXPts,
            double originYPts,
            double screenOriginX,
            double screenOriginY,
            double scaleX,
            double scaleY,
            int editingTextIndex)
        {
            DrawOnGraphics(g, ann, originXPts, originYPts, screenOriginX, screenOriginY, scaleX, scaleY, editingTextIndex, false, false);
        }

        public static void DrawOnGraphics(
            Graphics g,
            PageAnnotations ann,
            double originXPts,
            double originYPts,
            double screenOriginX,
            double screenOriginY,
            double scaleX,
            double scaleY,
            int editingTextIndex,
            bool skipHighlighters)
        {
            DrawOnGraphics(g, ann, originXPts, originYPts, screenOriginX, screenOriginY, scaleX, scaleY, editingTextIndex, skipHighlighters, false);
        }

        public static void DrawOnGraphics(
            Graphics g,
            PageAnnotations ann,
            double originXPts,
            double originYPts,
            double screenOriginX,
            double screenOriginY,
            double scaleX,
            double scaleY,
            int editingTextIndex,
            bool skipHighlighters,
            bool skipErasers)
        {
            if (ann == null || !ann.HasAny) return;

            var oldSmooth = g.SmoothingMode;
            var oldComp = g.CompositingMode;
            var oldText = g.TextRenderingHint;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.CompositingMode = CompositingMode.SourceOver;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

            float avgScale = (float)((scaleX + scaleY) * 0.5);

            // 0. Whiteout boxes & opaque page-eraser brush strokes FIRST (behind images, highlighters, pen, text & stamps!)
            if (!skipErasers)
            {
                DrawErasersOnGraphics(g, ann, originXPts, originYPts, screenOriginX, screenOriginY, scaleX, scaleY);
                DrawImagesOnGraphics(g, ann, originXPts, originYPts, screenOriginX, screenOriginY, scaleX, scaleY, false);
            }

            // 1. Highlighter strokes (behind pen & text, skipped when caller composites via TRUE Multiply!)
            if (!skipHighlighters)
            {
                for (int i = 0; i < ann.Strokes.Count; i++)
                {
                    var st = ann.Strokes[i];
                    if (!st.IsHighlighter || st.IsEraser) continue;
                    DrawInkStroke(g, st, originXPts, originYPts, screenOriginX, screenOriginY, scaleX, scaleY, avgScale);
                }
            }

            // 2. Pen strokes
            for (int i = 0; i < ann.Strokes.Count; i++)
            {
                var st = ann.Strokes[i];
                if (st.IsHighlighter || st.IsEraser) continue;
                DrawInkStroke(g, st, originXPts, originYPts, screenOriginX, screenOriginY, scaleX, scaleY, avgScale);
            }

            // 3. Text annotations (cached fonts = zero GDI+ churn during 144Hz drag & scroll!)
            for (int i = 0; i < ann.Texts.Count; i++)
            {
                if (i == editingTextIndex) continue;
                var ta = ann.Texts[i];
                if (string.IsNullOrEmpty(ta.Text)) continue;
                float tx = (float)(screenOriginX + (ta.XPts - originXPts) * scaleX);
                float ty = (float)(screenOriginY + (ta.YPts - originYPts) * scaleY);
                lock (_fontCacheLock)
                {
                    Font font = GetCachedFont(ta.FontFamily, ta.FontSizePts * avgScale, ta.GetFontStyle());
                    using (var br = new SolidBrush(ta.Color))
                    {
                        g.DrawString(ta.Text, font, br, tx, ty, StringFormat.GenericTypographic);
                    }
                }
            }

            // 4. Tick & Cross symbols
            for (int i = 0; i < ann.Symbols.Count; i++)
            {
                var sym = ann.Symbols[i];
                float sx = (float)(screenOriginX + (sym.XPts - originXPts) * scaleX);
                float sy = (float)(screenOriginY + (sym.YPts - originYPts) * scaleY);
                float sizePx = Math.Max(6f, sym.SizePts * avgScale);
                DrawSymbol(g, sym.Kind, sx, sy, sizePx, sym.Color);
            }

            g.SmoothingMode = oldSmooth;
            g.CompositingMode = oldComp;
            g.TextRenderingHint = oldText;
        }

        public static void DrawInkStroke(
            Graphics g,
            InkStroke st,
            double originXPts,
            double originYPts,
            double screenOriginX,
            double screenOriginY,
            double scaleX,
            double scaleY,
            float avgScale)
        {
            if (st.Points == null || st.Points.Count == 0) return;
            // Opaque page-eraser brush always renders at 100% solid alpha to hide underlying text/elements seamlessly!
            float effOpacity = st.IsEraser
                ? 1.0f
                : st.IsHighlighter
                    ? Math.Min(0.92f, (float)Math.Pow(Math.Max(0.08f, Math.Min(1.0f, st.Opacity)), 0.78))
                    : Math.Max(0.08f, Math.Min(1.0f, st.Opacity));
            int alpha = st.IsEraser ? 255 : Math.Max(20, Math.Min(255, (int)Math.Round(effOpacity * 255f)));
            Color c = Color.FromArgb(alpha, st.Color.R, st.Color.G, st.Color.B);
            float w = Math.Max(1f, st.WidthPts * avgScale);
            bool squareCap = (st.IsEraser && st.IsSquareCap);

            if (st.Points.Count == 1)
            {
                float x = (float)(screenOriginX + (st.Points[0].X - originXPts) * scaleX);
                float y = (float)(screenOriginY + (st.Points[0].Y - originYPts) * scaleY);
                using (var br = new SolidBrush(c))
                {
                    if (squareCap) g.FillRectangle(br, x - w * 0.5f, y - w * 0.5f, w, w);
                    else g.FillEllipse(br, x - w * 0.5f, y - w * 0.5f, w, w);
                }
                return;
            }

            using (var pen = new Pen(c, w))
            {
                pen.LineJoin = squareCap ? LineJoin.Bevel : LineJoin.Round;
                pen.StartCap = (st.IsHighlighter || squareCap) ? LineCap.Square : LineCap.Round;
                pen.EndCap = (st.IsHighlighter || squareCap) ? LineCap.Square : LineCap.Round;

                if (st.Points.Count == 2)
                {
                    float x0 = (float)(screenOriginX + (st.Points[0].X - originXPts) * scaleX);
                    float y0 = (float)(screenOriginY + (st.Points[0].Y - originYPts) * scaleY);
                    float x1 = (float)(screenOriginX + (st.Points[1].X - originXPts) * scaleX);
                    float y1 = (float)(screenOriginY + (st.Points[1].Y - originYPts) * scaleY);
                    g.DrawLine(pen, x0, y0, x1, y1);
                    return;
                }

                // Smooth path using quadratic-like curve segments (fast & natural Adobe ink!)
                var pts = new PointF[st.Points.Count];
                for (int i = 0; i < st.Points.Count; i++)
                {
                    pts[i] = new PointF(
                        (float)(screenOriginX + (st.Points[i].X - originXPts) * scaleX),
                        (float)(screenOriginY + (st.Points[i].Y - originYPts) * scaleY));
                }
                using (var gp = new GraphicsPath())
                {
                    gp.AddCurve(pts, 0.38f);
                    g.DrawPath(pen, gp);
                }
            }
        }

        public static void DrawSymbol(Graphics g, StampSymbolKind kind, float cx, float cy, float sizePx, Color color)
        {
            float half = sizePx * 0.5f;
            float stroke = Math.Max(1.8f, sizePx * 0.16f);
            using (var pen = new Pen(color, stroke))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                if (kind == StampSymbolKind.Tick)
                {
                    var pts = new PointF[]
                    {
                        new PointF(cx - half * 0.72f, cy + half * 0.04f),
                        new PointF(cx - half * 0.18f, cy + half * 0.62f),
                        new PointF(cx + half * 0.76f, cy - half * 0.56f)
                    };
                    g.DrawLines(pen, pts);
                }
                else
                {
                    float d = half * 0.64f;
                    g.DrawLine(pen, cx - d, cy - d, cx + d, cy + d);
                    g.DrawLine(pen, cx + d, cy - d, cx - d, cy + d);
                }
            }
        }

        public static PdfAnnotationOverlay BuildPdfOverlay(
            PageAnnotations ann,
            double sliceVx0,
            double sliceVyTop,
            double sliceVyBot,
            double sliceOutW)
        {
            if (ann == null || !ann.HasAny) return null;

            var ov = new PdfAnnotationOverlay();
            var gsMap = new Dictionary<string, string>(StringComparer.Ordinal);
            var fontMap = new Dictionary<string, string>(StringComparer.Ordinal);
            var sb = new StringBuilder(1024);

            sb.Append("q\n");
            double sliceH = sliceVyBot - sliceVyTop;

            // Helper lambda style via local methods (C# 5: inline helper)
            // 0. Whiteout Rectangles & Opaque Page-Eraser Brush Strokes (rendered BEFORE Highlighters/Pen/Text!)
            foreach (var wo in ann.Whiteouts)
            {
                var bPts = wo.GetBoundsPts();
                if (bPts.Width < 0.2f || bPts.Height < 0.2f) continue;
                if (bPts.Right < sliceVx0 - 2 || bPts.Left > sliceVx0 + sliceOutW + 2 ||
                    bPts.Bottom < sliceVyTop - 2 || bPts.Top > sliceVyBot + 2)
                    continue;

                double xOut = bPts.X - sliceVx0;
                double yOut = sliceVyBot - (bPts.Y + bPts.Height);
                float r = wo.Color.R / 255f;
                float gr = wo.Color.G / 255f;
                float b = wo.Color.B / 255f;
                sb.Append("q\n");
                sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.###} {1:0.###} {2:0.###} rg\n", r, gr, b);
                sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.###} {1:0.###} {2:0.###} {3:0.###} re f\n", xOut, yOut, bPts.Width, bPts.Height);
                if (wo.HasBorder)
                {
                    float br = wo.BorderColor.R / 255f;
                    float bg = wo.BorderColor.G / 255f;
                    float bb = wo.BorderColor.B / 255f;
                    sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.###} {1:0.###} {2:0.###} RG 0.75 w\n", br, bg, bb);
                    sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.###} {1:0.###} {2:0.###} {3:0.###} re S\n", xOut, yOut, bPts.Width, bPts.Height);
                }
                sb.Append("Q\n");
            }

            foreach (var st in ann.Strokes)
            {
                if (!st.IsEraser || st.Points == null || st.Points.Count == 0) continue;
                float r = st.Color.R / 255f;
                float gr = st.Color.G / 255f;
                float b = st.Color.B / 255f;
                double width = Math.Max(0.5, st.WidthPts);
                int cap = st.IsSquareCap ? 2 : 1;
                int join = st.IsSquareCap ? 2 : 1;

                sb.Append("q\n");
                sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.###} {1:0.###} {2:0.###} RG {0:0.###} {1:0.###} {2:0.###} rg\n", r, gr, b);
                sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.###} w {1} J {2} j\n", width, cap, join);
                if (st.Points.Count == 1)
                {
                    double x = st.Points[0].X - sliceVx0;
                    double y = sliceVyBot - st.Points[0].Y;
                    if (st.IsSquareCap)
                        sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.###} {1:0.###} {2:0.###} {2:0.###} re f\n", x - width * 0.5, y - width * 0.5, width);
                    else
                        sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.###} {1:0.###} m {2:0.###} {1:0.###} l S\n", x - 0.05, y, x + 0.05);
                }
                else
                {
                    for (int i = 0; i < st.Points.Count; i++)
                    {
                        double x = st.Points[i].X - sliceVx0;
                        double y = sliceVyBot - st.Points[i].Y;
                        if (i == 0)
                            sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.###} {1:0.###} m\n", x, y);
                        else
                            sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.###} {1:0.###} l\n", x, y);
                    }
                    sb.Append("S\n");
                }
                sb.Append("Q\n");
            }

            // 0.5. Pasted / Dropped / Copied Area Images (lossless FlateDecode RGB + /SMask Alpha = seamless Auto-Blend!)
            foreach (var im in ann.Images)
            {
                var bPts = im.GetBoundsPts();
                if (bPts.Width < 0.5f || bPts.Height < 0.5f) continue;
                var aabb = im.GetRotatedAabbPts();
                if (aabb.Right < sliceVx0 - 2 || aabb.Left > sliceVx0 + sliceOutW + 2 ||
                    aabb.Bottom < sliceVyTop - 2 || aabb.Top > sliceVyBot + 2)
                    continue;
                Bitmap rBmp = im.GetRenderedBitmap();
                if (rBmp == null) continue;
                byte[] rgbZ, alphaZ;
                SplitBitmapRgbAlphaZlib(rBmp, out rgbZ, out alphaZ);
                string imName = "IMA" + (ov.Images.Count + 1);
                ov.Images.Add(new PdfOverlayImageItem
                {
                    ResourceName = imName,
                    PixelWidth = rBmp.Width,
                    PixelHeight = rBmp.Height,
                    RgbZlib = rgbZ,
                    AlphaZlib = alphaZ
                });
                float rotDeg = ImageAnnotation.NormalizeAngleDeg(im.RotationDeg);
                if (Math.Abs(rotDeg) < 0.01f)
                {
                    double xOut = bPts.X - sliceVx0;
                    double yOut = sliceVyBot - (bPts.Y + bPts.Height);
                    sb.AppendFormat(CultureInfo.InvariantCulture,
                        "q\n{0:0.###} 0 0 {1:0.###} {2:0.###} {3:0.###} cm\n/{4} Do\nQ\n",
                        bPts.Width, bPts.Height, xOut, yOut, imName);
                }
                else
                {
                    double rad = -rotDeg * (Math.PI / 180.0);
                    double cos = Math.Cos(rad);
                    double sin = Math.Sin(rad);
                    double cxOut = (bPts.X + bPts.Width * 0.5) - sliceVx0;
                    double cyOut = sliceVyBot - (bPts.Y + bPts.Height * 0.5);
                    double mA = bPts.Width * cos;
                    double mB = bPts.Width * sin;
                    double mC = -bPts.Height * sin;
                    double mD = bPts.Height * cos;
                    double mE = cxOut - 0.5 * (mA + mC);
                    double mF = cyOut - 0.5 * (mB + mD);
                    sb.AppendFormat(CultureInfo.InvariantCulture,
                        "q\n{0:0.####} {1:0.####} {2:0.####} {3:0.####} {4:0.###} {5:0.###} cm\n/{6} Do\nQ\n",
                        mA, mB, mC, mD, mE, mF, imName);
                }
            }

            // 1. Highlighters first (with /BM /Multiply so dark PDF text underneath remains razor-sharp!)
            for (int pass = 0; pass < 2; pass++)
            {
                bool wantHi = (pass == 0);
                foreach (var st in ann.Strokes)
                {
                    if (st.IsEraser || st.IsHighlighter != wantHi) continue;
                    if (st.Points == null || st.Points.Count == 0) continue;

                    // Exact opacity matching Adobe Acrobat Pro Multiply mode (0.05..1.0)!
                    float op = Math.Max(0.05f, Math.Min(1.0f, st.Opacity));
                    string gsKey = string.Format(CultureInfo.InvariantCulture, "{0:0.00}_{1}", op, wantHi ? 1 : 0);
                    string gsName;
                    if (!gsMap.TryGetValue(gsKey, out gsName))
                    {
                        gsName = "GSA" + (ov.ExtGStates.Count + 1);
                        gsMap[gsKey] = gsName;
                        ov.ExtGStates.Add(new PdfOverlayExtGState { ResourceName = gsName, Opacity = op, Multiply = wantHi });
                    }

                    float r = st.Color.R / 255f;
                    float gr = st.Color.G / 255f;
                    float b = st.Color.B / 255f;

                    sb.Append("q\n");
                    if (op < 0.995f || wantHi)
                        sb.Append("/").Append(gsName).Append(" gs\n");
                    sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.###} {1:0.###} {2:0.###} RG {3:0.###} {4:0.###} {5:0.###} rg\n", r, gr, b, r, gr, b);
                    sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.###} w {1} J 1 j\n", Math.Max(0.5f, st.WidthPts), wantHi ? 2 : 1);

                    if (st.Points.Count == 1)
                    {
                        double x = st.Points[0].X - sliceVx0;
                        double y = sliceVyBot - st.Points[0].Y;
                        double rad = Math.Max(0.4, st.WidthPts * 0.5);
                        sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.###} {1:0.###} m {2:0.###} {1:0.###} l S\n", x - rad * 0.01, y, x + rad * 0.01);
                    }
                    else
                    {
                        for (int i = 0; i < st.Points.Count; i++)
                        {
                            double x = st.Points[i].X - sliceVx0;
                            double y = sliceVyBot - st.Points[i].Y;
                            if (i == 0)
                                sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.###} {1:0.###} m\n", x, y);
                            else
                                sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.###} {1:0.###} l\n", x, y);
                        }
                        sb.Append("S\n");
                    }
                    sb.Append("Q\n");
                }
            }

            // 2. Text annotations
            using (var measureBmp = new Bitmap(4, 4))
            using (var mg = Graphics.FromImage(measureBmp))
            {
                mg.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                foreach (var ta in ann.Texts)
                {
                    if (string.IsNullOrEmpty(ta.Text)) continue;
                    var bPts = ta.MeasureBoundsPts(mg);
                    // Skip text entirely outside this slice
                    if (bPts.Right < sliceVx0 - 4 || bPts.Left > sliceVx0 + sliceOutW + 4 ||
                        bPts.Bottom < sliceVyTop - 4 || bPts.Top > sliceVyBot + 4)
                        continue;

                    bool isHandwriting = EmbeddedFontRegistry.IsHandwritingFont(ta.FontFamily);
                    if (IsPureAscii(ta.Text) && !isHandwriting)
                    {
                        string baseFont = MapToPdfBase14(ta.FontFamily, ta.Bold, ta.Italic);
                        string fName;
                        if (!fontMap.TryGetValue(baseFont, out fName))
                        {
                            fName = "FTA" + (ov.Fonts.Count + 1);
                            fontMap[baseFont] = fName;
                            ov.Fonts.Add(new PdfOverlayFont { ResourceName = fName, BaseFontName = baseFont });
                        }

                        float r = ta.Color.R / 255f;
                        float gr = ta.Color.G / 255f;
                        float b = ta.Color.B / 255f;
                        string[] lines = ta.Text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
                        double lineH = ta.FontSizePts * 1.18;
                        double x0 = ta.XPts - sliceVx0;
                        double topBaselineY = sliceVyBot - (ta.YPts + ta.FontSizePts * 0.90);

                        sb.Append("q\n");
                        sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.###} {1:0.###} {2:0.###} rg\n", r, gr, b);
                        sb.Append("BT\n");
                        sb.AppendFormat(CultureInfo.InvariantCulture, "/{0} {1:0.###} Tf\n", fName, ta.FontSizePts);
                        for (int li = 0; li < lines.Length; li++)
                        {
                            double ly = topBaselineY - li * lineH;
                            sb.AppendFormat(CultureInfo.InvariantCulture, "1 0 0 1 {0:0.###} {1:0.###} Tm\n", x0, ly);
                            sb.Append("(").Append(EscapePdfLiteral(lines[li])).Append(") Tj\n");
                        }
                        sb.Append("ET\n");

                        if (ta.Underline)
                        {
                            sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.###} {1:0.###} {2:0.###} RG {3:0.###} w\n",
                                r, gr, b, Math.Max(0.6f, ta.FontSizePts * 0.065f));
                            for (int li = 0; li < lines.Length; li++)
                            {
                                if (string.IsNullOrEmpty(lines[li])) continue;
                                double ly = topBaselineY - li * lineH - ta.FontSizePts * 0.12;
                                using (var fnt = ta.CreateFont(1.0f))
                                {
                                    float lw = mg.MeasureString(lines[li], fnt, new PointF(0, 0), StringFormat.GenericTypographic).Width;
                                    sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.###} {1:0.###} m {2:0.###} {1:0.###} l S\n", x0, ly, x0 + lw);
                                }
                            }
                        }
                        sb.Append("Q\n");
                    }
                    else
                    {
                        // Unicode / Hindi / Devanagari OR Handwriting Font -> crisp high-DPI transparent raster with /SMask!
                        float padL = isHandwriting ? Math.Max(4f, ta.FontSizePts * 0.45f) : 2f;
                        float padT = isHandwriting ? Math.Max(4f, ta.FontSizePts * 0.30f) : 2f;
                        float padR = isHandwriting ? Math.Max(6f, ta.FontSizePts * 0.60f) : 4f;
                        float padB = isHandwriting ? Math.Max(6f, ta.FontSizePts * 0.45f) : 4f;
                        float rawWPts = bPts.Width + padL + padR;
                        float rawHPts = bPts.Height + padT + padB;
                        float scale = isHandwriting ? 4.0f : 3.0f; // 288 DPI razor-sharp handwriting!
                        // Safety cap so huge multi-line 72pt text never triggers OutOfMemoryException
                        float maxDimPts = Math.Max(1f, Math.Max(rawWPts, rawHPts));
                        if (maxDimPts * scale > 3200f) scale = Math.Max(0.25f, 3200f / maxDimPts);
                        int pw = Math.Max(8, (int)Math.Ceiling(rawWPts * scale));
                        int ph = Math.Max(8, (int)Math.Ceiling(rawHPts * scale));
                        using (var tbmp = new Bitmap(pw, ph, PixelFormat.Format32bppArgb))
                        {
                            using (var tg = Graphics.FromImage(tbmp))
                            {
                                tg.Clear(Color.Transparent);
                                tg.SmoothingMode = SmoothingMode.AntiAlias;
                                tg.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                                using (var fnt = ta.CreateFont(scale))
                                using (var br = new SolidBrush(ta.Color))
                                {
                                    tg.DrawString(ta.Text, fnt, br, padL * scale, padT * scale, StringFormat.GenericTypographic);
                                }
                            }
                            byte[] rgbZ, alphaZ;
                            SplitBitmapRgbAlphaZlib(tbmp, out rgbZ, out alphaZ);
                            string imName = "IMA" + (ov.Images.Count + 1);
                            ov.Images.Add(new PdfOverlayImageItem
                            {
                                ResourceName = imName,
                                PixelWidth = pw,
                                PixelHeight = ph,
                                RgbZlib = rgbZ,
                                AlphaZlib = alphaZ
                            });
                            double wPts = pw / (double)scale;
                            double hPts = ph / (double)scale;
                            double xOut = (ta.XPts - padL) - sliceVx0;
                            double yOut = sliceVyBot - ((ta.YPts - padT) + hPts);
                            sb.AppendFormat(CultureInfo.InvariantCulture,
                                "q\n{0:0.###} 0 0 {1:0.###} {2:0.###} {3:0.###} cm\n/{4} Do\nQ\n",
                                wPts, hPts, xOut, yOut, imName);
                        }
                    }
                }
            }

            // 3. Tick & Cross symbols (crisp native PDF vectors!)
            foreach (var sym in ann.Symbols)
            {
                double cx = sym.XPts - sliceVx0;
                double cy = sliceVyBot - sym.YPts;
                double half = sym.SizePts * 0.5;
                if (cx + half < -4 || cx - half > sliceOutW + 4 || cy + half < -4 || cy - half > sliceH + 4)
                    continue;

                float r = sym.Color.R / 255f;
                float gr = sym.Color.G / 255f;
                float b = sym.Color.B / 255f;
                double stroke = Math.Max(1.0, sym.SizePts * 0.16);

                sb.Append("q\n");
                sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.###} {1:0.###} {2:0.###} RG {3:0.###} w 1 J 1 j\n", r, gr, b, stroke);
                if (sym.Kind == StampSymbolKind.Tick)
                {
                    sb.AppendFormat(CultureInfo.InvariantCulture,
                        "{0:0.###} {1:0.###} m {2:0.###} {3:0.###} l {4:0.###} {5:0.###} l S\n",
                        cx - half * 0.72, cy - half * 0.04,
                        cx - half * 0.18, cy - half * 0.62,
                        cx + half * 0.76, cy + half * 0.56);
                }
                else
                {
                    double d = half * 0.64;
                    sb.AppendFormat(CultureInfo.InvariantCulture,
                        "{0:0.###} {1:0.###} m {2:0.###} {3:0.###} l {2:0.###} {1:0.###} m {0:0.###} {3:0.###} l S\n",
                        cx - d, cy + d, cx + d, cy - d);
                }
                sb.Append("Q\n");
            }

            sb.Append("Q\n");
            ov.ContentStreamBytes = Encoding.ASCII.GetBytes(sb.ToString());
            return ov;
        }

        private static bool IsPureAscii(string s)
        {
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch == '\r' || ch == '\n' || ch == '\t') continue;
                if (ch < 32 || ch > 126) return false;
            }
            return true;
        }

        private static string MapToPdfBase14(string family, bool bold, bool italic)
        {
            string f = (family ?? "").ToLowerInvariant();
            if (f.Contains("times") || f.Contains("georgia") || f.Contains("cambria"))
            {
                if (bold && italic) return "Times-BoldItalic";
                if (bold) return "Times-Bold";
                if (italic) return "Times-Italic";
                return "Times-Roman";
            }
            if (f.Contains("courier") || f.Contains("consolas") || f.Contains("mono"))
            {
                if (bold && italic) return "Courier-BoldOblique";
                if (bold) return "Courier-Bold";
                if (italic) return "Courier-Oblique";
                return "Courier";
            }
            if (bold && italic) return "Helvetica-BoldOblique";
            if (bold) return "Helvetica-Bold";
            if (italic) return "Helvetica-Oblique";
            return "Helvetica";
        }

        private static string EscapePdfLiteral(string s)
        {
            var sb = new StringBuilder(s.Length + 8);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\\' || c == '(' || c == ')') sb.Append('\\').Append(c);
                else if (c == '\t') sb.Append(' ');
                else sb.Append(c);
            }
            return sb.ToString();
        }

        private static void SplitBitmapRgbAlphaZlib(Bitmap bmp, out byte[] rgbZ, out byte[] alphaZ)
        {
            int w = bmp.Width;
            int h = bmp.Height;
            BitmapData bd = null;
            byte[] rgb = new byte[w * h * 3];
            byte[] alpha = new byte[w * h];
            try
            {
                bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                byte[] row = new byte[Math.Abs(bd.Stride)];
                int ri = 0, ai = 0;
                for (int y = 0; y < h; y++)
                {
                    IntPtr ptr = new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride);
                    Marshal.Copy(ptr, row, 0, row.Length);
                    int p = 0;
                    for (int x = 0; x < w; x++)
                    {
                        byte b = row[p];
                        byte g = row[p + 1];
                        byte r = row[p + 2];
                        byte a = row[p + 3];
                        rgb[ri++] = r;
                        rgb[ri++] = g;
                        rgb[ri++] = b;
                        alpha[ai++] = a;
                        p += 4;
                    }
                }
            }
            finally { if (bd != null) { try { bmp.UnlockBits(bd); } catch { } } }
            rgbZ = ZlibCompress(rgb);
            alphaZ = ZlibCompress(alpha);
        }

        private static byte[] ZlibCompress(byte[] input)
        {
            using (var ms = new MemoryStream())
            {
                ms.WriteByte(0x78);
                ms.WriteByte(0x9C);
                using (var ds = new DeflateStream(ms, CompressionMode.Compress, true))
                    ds.Write(input, 0, input.Length);
                const uint MOD = 65521;
                uint s1 = 1, s2 = 0;
                for (int i = 0; i < input.Length; i++)
                {
                    s1 = (s1 + input[i]) % MOD;
                    s2 = (s2 + s1) % MOD;
                }
                uint adler = (s2 << 16) | s1;
                ms.WriteByte((byte)(adler >> 24));
                ms.WriteByte((byte)(adler >> 16));
                ms.WriteByte((byte)(adler >> 8));
                ms.WriteByte((byte)adler);
                return ms.ToArray();
            }
        }
    }
}
