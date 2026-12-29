using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Windows.Data.Pdf;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Streams;
using Point = System.Drawing.Point;
using Size = System.Drawing.Size;

namespace PdfSplitApp
{
    static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main(string[] args)
        {
            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string initialFile = null;
            if (args != null && args.Length > 0 && !string.IsNullOrWhiteSpace(args[0]))
            {
                if (File.Exists(args[0])) initialFile = Path.GetFullPath(args[0]);
            }

            Application.Run(new MainForm(initialFile));
        }
    }

    internal static class WinRtSync
    {
        public static T Await<T>(IAsyncOperation<T> op)
        {
            using (var ev = new ManualResetEventSlim(false))
            {
                Exception err = null;
                T result = default(T);
                op.Completed = (info, status) =>
                {
                    try
                    {
                        if (status == AsyncStatus.Completed) result = info.GetResults();
                        else err = info.ErrorCode ?? new Exception("WinRT async failed: " + status);
                    }
                    catch (Exception ex) { err = ex; }
                    finally { ev.Set(); }
                };
                ev.Wait();
                if (err != null) throw err;
                return result;
            }
        }

        public static void Await(IAsyncAction op)
        {
            using (var ev = new ManualResetEventSlim(false))
            {
                Exception err = null;
                op.Completed = (info, status) =>
                {
                    try
                    {
                        if (status != AsyncStatus.Completed)
                            err = info.ErrorCode ?? new Exception("WinRT async failed: " + status);
                    }
                    catch (Exception ex) { err = ex; }
                    finally { ev.Set(); }
                };
                ev.Wait();
                if (err != null) throw err;
            }
        }
    }

    internal sealed class TileDef
    {
        public int TileIndex;
        public uint DocPageIndex;
        public double YTopPts;
        public double YBotPts;
        public int TopPx;
        public int HeightPx;
    }

    internal sealed class PageRenderSource : IDisposable
    {
        public PdfDocument Doc;
        public InMemoryRandomAccessStream BackingStream;
        public bool IsVirtualTiled;
        public bool OwnsBackingStream = true;
        public List<TileDef> Tiles = new List<TileDef>();
        public int PixelWidth;
        public int TotalPixelHeight;

        public void Dispose()
        {
            if (IsVirtualTiled)
            {
                Doc = null;
                if (OwnsBackingStream && BackingStream != null)
                {
                    try { BackingStream.Dispose(); } catch { }
                    BackingStream = null;
                }
            }
        }
    }

    internal sealed class CachedTiledDoc : IDisposable
    {
        public PdfDocument Doc;
        public InMemoryRandomAccessStream BackingStream;
        public List<double[]> Ranges;

        public void Dispose()
        {
            Doc = null;
            if (BackingStream != null)
            {
                try { BackingStream.Dispose(); } catch { }
                BackingStream = null;
            }
        }
    }

    internal sealed class PageLayoutSlot
    {
        public int PageIndex;
        public int SourceDocId;
        public int LocalPageIndex;
        public bool IsImage;
        public bool IsTall;
        public double PdfW;
        public double PdfH;
        public int WidthPx;
        public int HeightPx;
        public long TopPx;
        public long BottomPx { get { return TopPx + HeightPx; } }
        public PageRenderSource Source;
        public bool TiledBuildFailed;
    }

    internal sealed class WorkerSlotSnap
    {
        public int PageIndex;
        public int SourceDocId;
        public int LocalPageIndex;
        public bool IsImage;
        public bool IsTall;
        public double PdfW;
        public double PdfH;
        public int WidthPx;
        public int HeightPx;
        public long TopPx;
        public long BottomPx { get { return TopPx + HeightPx; } }
        public PageRenderSource Source;
        public bool TiledBuildFailed;
    }

    internal sealed class PageEditState
    {
        public List<double> Cuts = new List<double>();
        public List<int> SliceRotations = new List<int>();
        public List<bool> SliceDeleted = new List<bool>();
        public List<CropInsets> SliceCrops = new List<CropInsets>();
        public PageAnnotations Annotations = new PageAnnotations();

        public PageEditState()
        {
            SliceRotations.Add(0);
            SliceDeleted.Add(false);
            SliceCrops.Add(new CropInsets());
        }

        public void EnsureSync()
        {
            int needed = Cuts.Count + 1;
            while (SliceRotations.Count < needed) SliceRotations.Add(0);
            while (SliceRotations.Count > needed) SliceRotations.RemoveAt(SliceRotations.Count - 1);
            while (SliceDeleted.Count < needed) SliceDeleted.Add(false);
            while (SliceDeleted.Count > needed) SliceDeleted.RemoveAt(SliceDeleted.Count - 1);
            while (SliceCrops.Count < needed) SliceCrops.Add(new CropInsets());
            while (SliceCrops.Count > needed) SliceCrops.RemoveAt(SliceCrops.Count - 1);
            if (Annotations == null) Annotations = new PageAnnotations();
        }

        public PageEditState Clone()
        {
            var c = new PageEditState();
            c.Cuts = new List<double>(Cuts);
            c.SliceRotations = new List<int>(SliceRotations);
            c.SliceDeleted = new List<bool>(SliceDeleted);
            c.SliceCrops = new List<CropInsets>(SliceCrops);
            c.Annotations = Annotations != null ? Annotations.Clone() : new PageAnnotations();
            c.EnsureSync();
            return c;
        }

        public void InsertCut(double yPts)
        {
            EnsureSync();
            int idx = 0;
            while (idx < Cuts.Count && Cuts[idx] < yPts) idx++;
            Cuts.Insert(idx, yPts);
            int inheritRot = SliceRotations[idx];
            CropInsets parentCrop = SliceCrops[idx];
            SliceRotations.Insert(idx + 1, inheritRot);
            SliceDeleted.Insert(idx + 1, false);
            // Preserve Left/Right crop across horizontal split; keep Top on upper, Bottom on lower
            SliceCrops[idx] = new CropInsets(parentCrop.Left, parentCrop.Top, parentCrop.Right, 0);
            SliceCrops.Insert(idx + 1, new CropInsets(parentCrop.Left, 0, parentCrop.Right, parentCrop.Bottom));
        }

        public void RemoveCut(int cutIdx)
        {
            EnsureSync();
            if (cutIdx < 0 || cutIdx >= Cuts.Count) return;
            Cuts.RemoveAt(cutIdx);
            bool keepDel = SliceDeleted[cutIdx] && SliceDeleted[cutIdx + 1];
            CropInsets mergedCrop = new CropInsets(
                SliceCrops[cutIdx].Left,
                SliceCrops[cutIdx].Top,
                SliceCrops[cutIdx].Right,
                SliceCrops[cutIdx + 1].Bottom);
            SliceRotations.RemoveAt(cutIdx + 1);
            SliceDeleted.RemoveAt(cutIdx + 1);
            SliceCrops.RemoveAt(cutIdx + 1);
            SliceDeleted[cutIdx] = keepDel;
            SliceCrops[cutIdx] = mergedCrop;
        }

        public int MoveCutCommit(int cutIdx, double newYPts)
        {
            EnsureSync();
            if (cutIdx < 0 || cutIdx >= Cuts.Count) return cutIdx;
            Cuts[cutIdx] = newYPts;
            while (cutIdx > 0 && Cuts[cutIdx] < Cuts[cutIdx - 1])
            {
                double tmp = Cuts[cutIdx]; Cuts[cutIdx] = Cuts[cutIdx - 1]; Cuts[cutIdx - 1] = tmp;
                cutIdx--;
            }
            while (cutIdx < Cuts.Count - 1 && Cuts[cutIdx] > Cuts[cutIdx + 1])
            {
                double tmp = Cuts[cutIdx]; Cuts[cutIdx] = Cuts[cutIdx + 1]; Cuts[cutIdx + 1] = tmp;
                cutIdx++;
            }
            return cutIdx;
        }
    }

    internal sealed class SourceDocument : IDisposable
    {
        public int DocId;
        public string FilePath;
        public string DisplayName;
        public string ShortBadge; // e.g. "JPG", "PNG", "PDF"
        public bool IsImage;
        public bool WasEncrypted;
        public byte[] RawBytes;
        public byte[] PreviewBytes; // non-null only when JPX preview transcode exists AND doc has a tall (>1800pt) page
        public PdfDocument WinrtDoc;
        public InMemoryRandomAccessStream BackingStream;
        public PdfDocument ThumbWinrtDoc; // optional <=360px fast Grid View thumbnail doc (original RawBytes & WinrtDoc untouched!)
        public InMemoryRandomAccessStream ThumbBackingStream;
        public bool IsJpeg;
        public int PixelWidth;
        public int PixelHeight;
        public int JpegComponents;
        public int ExifRotate;
        public bool ExifFlipped;
        public double DefaultWidthPts;
        public double DefaultHeightPts;
        public Bitmap ThumbBmp; // tiny pre-scaled PArgb thumb for instant 0ms grid painting of images

        public void Dispose()
        {
            WinrtDoc = null;
            if (BackingStream != null)
            {
                try { BackingStream.Dispose(); } catch { }
                BackingStream = null;
            }
            ThumbWinrtDoc = null;
            if (ThumbBackingStream != null)
            {
                try { ThumbBackingStream.Dispose(); } catch { }
                ThumbBackingStream = null;
            }
            if (ThumbBmp != null)
            {
                try { ThumbBmp.Dispose(); } catch { }
                ThumbBmp = null;
            }
            RawBytes = null;
            PreviewBytes = null;
        }
    }

    internal sealed class LoadedPage
    {
        public int GlobalIndex;
        public int SourceDocId;
        public int LocalPageIndex;
        public bool IsImage;
        public int BaseRotate;
        public bool IsSingleSliceDuplicate;
        public PdfPageInfo Info;
    }

    internal sealed class GridHistoryItem
    {
        public bool IsOrderChange;
        public List<PageSliceKey> OrderSnapshot;
        public int PageIndex;
        public PageEditState PageSnapshot;
    }

    internal enum ToolIconKind { Save, SaveAs, Print }
    internal enum SaveAnimState { Idle, Saving, SavedFlash, ErrorFlash }

    internal sealed class ToolbarIconButton : Control
    {
        private readonly ToolIconKind _kind;
        private bool _hover = false;
        private bool _pressed = false;
        private bool _isDirty = false;
        private SaveAnimState _animState = SaveAnimState.Idle;
        private readonly Stopwatch _animSw = new Stopwatch();
        private readonly System.Windows.Forms.Timer _animTimer;
        private Color _accent = Color.FromArgb(37, 99, 235);
        private Color _hoverBg = Color.FromArgb(239, 246, 255);
        private Color _pressBg = Color.FromArgb(219, 234, 254);

        public SaveAnimState AnimState { get { return _animState; } }

        public ToolbarIconButton(ToolIconKind kind, int width, int height)
        {
            _kind = kind;
            Width = width;
            Height = height;
            Cursor = Cursors.Hand;
            TabStop = false;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.FromArgb(248, 250, 252);
            if (kind == ToolIconKind.SaveAs)
            {
                _accent = Color.FromArgb(22, 163, 74);
                _hoverBg = Color.FromArgb(220, 252, 231);
                _pressBg = Color.FromArgb(187, 247, 208);
            }
            else if (kind == ToolIconKind.Print)
            {
                _accent = Color.FromArgb(37, 99, 235);
                _hoverBg = Color.FromArgb(219, 234, 254);
                _pressBg = Color.FromArgb(191, 219, 254);
            }
            else
            {
                _accent = Color.FromArgb(30, 64, 175);
                _hoverBg = Color.FromArgb(226, 232, 240);
                _pressBg = Color.FromArgb(203, 213, 225);
            }

            _animTimer = new System.Windows.Forms.Timer { Interval = 16 };
            _animTimer.Tick += (s, e) =>
            {
                if (_animState == SaveAnimState.Idle) { _animTimer.Stop(); return; }
                long ms = _animSw.ElapsedMilliseconds;
                if (_animState == SaveAnimState.SavedFlash && ms >= 1700)
                {
                    _animState = SaveAnimState.Idle;
                    _animTimer.Stop();
                }
                else if (_animState == SaveAnimState.ErrorFlash && ms >= 1200)
                {
                    _animState = SaveAnimState.Idle;
                    _animTimer.Stop();
                }
                Invalidate();
            };
        }

        public void SetDirty(bool dirty)
        {
            if (_isDirty == dirty) return;
            _isDirty = dirty;
            Invalidate();
        }

        public void SetSaving()
        {
            _animState = SaveAnimState.Saving;
            _animSw.Restart();
            if (!_animTimer.Enabled) _animTimer.Start();
            Invalidate();
        }

        public void FlashSaved(bool stillDirty = false)
        {
            _isDirty = stillDirty;
            _animState = SaveAnimState.SavedFlash;
            _animSw.Restart();
            if (!_animTimer.Enabled) _animTimer.Start();
            Invalidate();
        }

        public void FlashError()
        {
            _animState = SaveAnimState.ErrorFlash;
            _animSw.Restart();
            if (!_animTimer.Enabled) _animTimer.Start();
            Invalidate();
        }

        public void ResetVisualState()
        {
            _isDirty = false;
            _animState = SaveAnimState.Idle;
            _animTimer.Stop();
            Invalidate();
        }

        private static Color LerpColor(Color a, Color b, float t)
        {
            if (t <= 0f) return a;
            if (t >= 1f) return b;
            return Color.FromArgb(
                (int)Math.Round(a.A + (b.A - a.A) * t),
                (int)Math.Round(a.R + (b.R - a.R) * t),
                (int)Math.Round(a.G + (b.G - a.G) * t),
                (int)Math.Round(a.B + (b.B - a.B) * t));
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; _pressed = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left && Enabled) { _pressed = true; Invalidate(); } }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _pressed = false; Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Color.White);

            var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            bool activeVisual = (_animState != SaveAnimState.Idle);
            Color baseBg = (!Enabled && !activeVisual) ? Color.FromArgb(248, 250, 252)
                : _pressed ? _pressBg
                : _hover ? _hoverBg
                : (_isDirty && _kind == ToolIconKind.Save) ? Color.FromArgb(239, 246, 255)
                : Color.FromArgb(248, 250, 252);
            Color baseBorder = (!Enabled && !activeVisual) ? Color.FromArgb(226, 232, 240)
                : _hover ? _accent
                : (_isDirty && _kind == ToolIconKind.Save) ? Color.FromArgb(147, 197, 253)
                : Color.FromArgb(203, 213, 225);
            Color baseFg = (!Enabled && !activeVisual) ? Color.FromArgb(148, 163, 184) : _accent;

            Color bg = baseBg;
            Color border = baseBorder;
            Color fg = baseFg;
            float savedCheckAlpha = 0f;
            float borderWidth = 1.1f;

            if (_animState == SaveAnimState.Saving)
            {
                float pulse = 0.5f + 0.5f * (float)Math.Sin(_animSw.ElapsedMilliseconds * 0.011);
                bg = LerpColor(Color.FromArgb(239, 246, 255), Color.FromArgb(191, 219, 254), pulse);
                border = LerpColor(Color.FromArgb(96, 165, 250), Color.FromArgb(37, 99, 235), pulse);
                fg = Color.FromArgb(29, 78, 216);
                borderWidth = 1.45f;
            }
            else if (_animState == SaveAnimState.SavedFlash)
            {
                long ms = _animSw.ElapsedMilliseconds;
                float strength;
                if (ms < 750)
                {
                    strength = 1.0f;
                }
                else
                {
                    float t = Math.Min(1f, (ms - 750f) / 950f);
                    // Smooth cubic ease-out fade back to normal
                    float inv = 1f - t;
                    strength = inv * inv * inv;
                }
                bg = LerpColor(baseBg, Color.FromArgb(220, 252, 231), strength);
                border = LerpColor(baseBorder, Color.FromArgb(22, 163, 74), strength);
                fg = LerpColor(baseFg, Color.FromArgb(21, 128, 61), strength);
                savedCheckAlpha = strength;
                borderWidth = 1.1f + 0.45f * strength;
            }
            else if (_animState == SaveAnimState.ErrorFlash)
            {
                long ms = _animSw.ElapsedMilliseconds;
                float t = Math.Min(1f, ms / 1200f);
                float inv = 1f - t;
                float strength = inv * inv;
                bg = LerpColor(baseBg, Color.FromArgb(254, 226, 226), strength);
                border = LerpColor(baseBorder, Color.FromArgb(220, 38, 38), strength);
                fg = LerpColor(baseFg, Color.FromArgb(185, 28, 28), strength);
                borderWidth = 1.1f + 0.4f * strength;
            }

            using (var path = RoundRectPath(r, 5f))
            using (var bb = new SolidBrush(bg))
            using (var bp = new Pen(border, borderWidth))
            {
                g.FillPath(bb, path);
                g.DrawPath(bp, path);
            }

            float cx = Width * 0.5f;
            float cy = Height * 0.5f;

            if (_kind == ToolIconKind.Save || _kind == ToolIconKind.SaveAs)
            {
                DrawFloppy(g, cx - (_kind == ToolIconKind.SaveAs ? 1.5f : 0f), cy, fg, _kind == ToolIconKind.SaveAs, Enabled || activeVisual);

                if (_kind == ToolIconKind.Save)
                {
                    if (_animState == SaveAnimState.Saving)
                    {
                        // Subtle spinning blue ring arc at top-right corner
                        float angle = (_animSw.ElapsedMilliseconds * 0.42f) % 360f;
                        var sr = new RectangleF(Width - 11.5f, 2.5f, 8.5f, 8.5f);
                        using (var wp = new Pen(Color.White, 2.6f))
                        using (var sp = new Pen(Color.FromArgb(37, 99, 235), 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        {
                            g.DrawEllipse(wp, sr);
                            g.DrawArc(sp, sr, angle, 240f);
                        }
                    }
                    else if (savedCheckAlpha > 0.04f)
                    {
                        // Smooth Adobe-style emerald checkmark badge fading out gently
                        int a = (int)Math.Round(255 * savedCheckAlpha);
                        var br = new RectangleF(cx + 1.0f, cy + 0.5f, 11.0f, 11.0f);
                        using (var wb = new SolidBrush(Color.FromArgb(a, 255, 255, 255)))
                        using (var gb = new SolidBrush(Color.FromArgb(a, 22, 163, 74)))
                        using (var cp = new Pen(Color.FromArgb(a, 255, 255, 255), 1.65f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                        {
                            g.FillEllipse(wb, br.X - 1f, br.Y - 1f, br.Width + 2f, br.Height + 2f);
                            g.FillEllipse(gb, br);
                            g.DrawLines(cp, new PointF[]
                            {
                                new PointF(br.X + 2.7f, br.Y + 5.7f),
                                new PointF(br.X + 4.8f, br.Y + 7.9f),
                                new PointF(br.X + 8.4f, br.Y + 3.5f)
                            });
                        }
                    }
                    else if (_isDirty && Enabled)
                    {
                        // Subtle unsaved dot (top-right corner)
                        using (var wb = new SolidBrush(Color.White))
                        using (var db = new SolidBrush(Color.FromArgb(37, 99, 235)))
                        {
                            g.FillEllipse(wb, Width - 9.5f, 2.0f, 7.5f, 7.5f);
                            g.FillEllipse(db, Width - 8.25f, 3.25f, 5.0f, 5.0f);
                        }
                    }
                }
            }
            else if (_kind == ToolIconKind.Print)
            {
                DrawPrinter(g, cx, cy, fg);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _animTimer.Stop();
                _animTimer.Dispose();
            }
            base.Dispose(disposing);
        }

        private static void DrawFloppy(Graphics g, float cx, float cy, Color color, bool withBadge, bool enabled)
        {
            using (var pen = new Pen(color, 1.6f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            using (var fill = new SolidBrush(Color.FromArgb(enabled ? 36 : 18, color)))
            {
                var body = new PointF[]
                {
                    new PointF(cx - 7.5f, cy - 7.5f),
                    new PointF(cx + 4.5f, cy - 7.5f),
                    new PointF(cx + 7.5f, cy - 4.5f),
                    new PointF(cx + 7.5f, cy + 7.5f),
                    new PointF(cx - 7.5f, cy + 7.5f)
                };
                g.FillPolygon(fill, body);
                g.DrawPolygon(pen, body);
                // Top metal shutter
                g.DrawRectangle(pen, cx - 4.2f, cy - 7.5f, 7.2f, 4.6f);
                // Bottom label box
                g.DrawRectangle(pen, cx - 4.6f, cy + 0.8f, 9.2f, 6.7f);
            }
            if (withBadge)
            {
                // Distinct crisp green "+" circle badge on bottom-right corner = Save As!
                Color badgeCol = enabled ? Color.FromArgb(22, 163, 74) : Color.FromArgb(148, 163, 184);
                var br = new RectangleF(cx + 1.5f, cy + 1.0f, 10.2f, 10.2f);
                using (var wb = new SolidBrush(Color.White))
                using (var bb = new SolidBrush(badgeCol))
                using (var wp = new Pen(Color.White, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    g.FillEllipse(wb, br.X - 1f, br.Y - 1f, br.Width + 2f, br.Height + 2f);
                    g.FillEllipse(bb, br);
                    float bx = br.X + br.Width * 0.5f;
                    float by = br.Y + br.Height * 0.5f;
                    g.DrawLine(wp, bx - 2.6f, by, bx + 2.6f, by);
                    g.DrawLine(wp, bx, by - 2.6f, bx, by + 2.6f);
                }
            }
        }

        private static void DrawPrinter(Graphics g, float cx, float cy, Color color)
        {
            using (var pen = new Pen(color, 1.55f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            using (var fill = new SolidBrush(Color.FromArgb(30, color)))
            using (var dot = new SolidBrush(color))
            {
                // Top paper
                g.DrawRectangle(pen, cx - 4.5f, cy - 8.0f, 9.0f, 4.6f);
                // Printer body
                var body = new RectangleF(cx - 7.8f, cy - 3.4f, 15.6f, 7.6f);
                using (var bp = RoundRectPath(body, 1.8f))
                {
                    g.FillPath(fill, bp);
                    g.DrawPath(pen, bp);
                }
                // Status dot
                g.FillEllipse(dot, cx + 4.1f, cy - 1.2f, 2.0f, 2.0f);
                // Bottom output sheet
                using (var wb = new SolidBrush(Color.White))
                    g.FillRectangle(wb, cx - 4.5f, cy + 1.5f, 9.0f, 6.5f);
                g.DrawRectangle(pen, cx - 4.5f, cy + 1.5f, 9.0f, 6.5f);
                using (var lp = new Pen(color, 1.0f))
                {
                    g.DrawLine(lp, cx - 2.6f, cy + 3.8f, cx + 2.6f, cy + 3.8f);
                    g.DrawLine(lp, cx - 2.6f, cy + 5.8f, cx + 1.6f, cy + 5.8f);
                }
            }
        }

        private static GraphicsPath RoundRectPath(RectangleF r, float radius)
        {
            float d = radius * 2f;
            var path = new GraphicsPath();
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    internal sealed class SplitHintToggleButton : Control
    {
        private readonly bool _isLandscape;
        private readonly string _fullLabel;
        private readonly string _compactLabel;
        private bool _compact = false;
        private bool _active = false;
        private bool _hover = false;
        private bool _pressed = false;
        private readonly Font _textFont = new Font("Segoe UI", 8.5f, FontStyle.Regular);
        private readonly Font _textBoldFont = new Font("Segoe UI", 8.5f, FontStyle.Bold);

        public bool Active
        {
            get { return _active; }
            set
            {
                if (_active == value) return;
                _active = value;
                Invalidate();
            }
        }

        public bool Compact
        {
            get { return _compact; }
            set
            {
                if (_compact == value) return;
                _compact = value;
                UpdateAutoSize();
                Invalidate();
            }
        }

        public bool IsLandscape { get { return _isLandscape; } }

        public SplitHintToggleButton(string fullLabel, string compactLabel, bool isLandscape)
        {
            _fullLabel = fullLabel;
            _compactLabel = compactLabel;
            _isLandscape = isLandscape;
            Cursor = Cursors.Hand;
            TabStop = false;
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.SupportsTransparentBackColor,
                true);
            BackColor = Color.Transparent;
            UpdateAutoSize();
        }

        private string CurrentLabel { get { return _compact ? _compactLabel : _fullLabel; } }

        public void UpdateAutoSize()
        {
            string lbl = CurrentLabel;
            int textW = _compact ? 30 : 72;
            try
            {
                using (var bmp = new Bitmap(2, 2))
                using (var g = Graphics.FromImage(bmp))
                {
                    textW = (int)Math.Ceiling(g.MeasureString(lbl, _textBoldFont).Width);
                }
            }
            catch { }
            int iconW = _isLandscape ? 13 : 10;
            int padX = _compact ? 7 : 9;
            int gap = _compact ? 4 : 5;
            Width = padX + iconW + gap + textW + padX;
            Height = 26;
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; _pressed = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left && Enabled) { _pressed = true; Invalidate(); } }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _pressed = false; Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            Color accent = _isLandscape ? Color.FromArgb(13, 148, 136) : Color.FromArgb(37, 99, 235);
            Color accentText = _isLandscape ? Color.FromArgb(15, 118, 110) : Color.FromArgb(29, 78, 216);
            Color activeBg = _isLandscape ? Color.FromArgb(204, 251, 241) : Color.FromArgb(219, 234, 254);
            Color activeHoverBg = _isLandscape ? Color.FromArgb(153, 246, 228) : Color.FromArgb(191, 219, 254);

            Color bg;
            Color border;
            Color fg;
            if (!Enabled)
            {
                bg = Color.FromArgb(241, 245, 249);
                border = Color.FromArgb(226, 232, 240);
                fg = Color.FromArgb(148, 163, 184);
            }
            else if (_active)
            {
                bg = (_pressed || _hover) ? activeHoverBg : activeBg;
                border = accent;
                fg = accentText;
            }
            else
            {
                bg = _pressed ? Color.FromArgb(226, 232, 240) : (_hover ? Color.FromArgb(241, 245, 249) : Color.FromArgb(248, 250, 252));
                border = _hover ? accent : Color.FromArgb(203, 213, 225);
                fg = Color.FromArgb(51, 65, 85);
            }

            // Segmented half-pill: left half rounds left corners only; right half rounds right corners only
            var rect = new RectangleF(0.5f, 0.5f, Width - 1.0f, Height - 1.0f);
            bool roundLeft = !_isLandscape;
            bool roundRight = _isLandscape;
            using (var path = CreateSegmentPath(rect, 5f, roundLeft, roundRight))
            using (var br = new SolidBrush(bg))
            using (var pen = new Pen(border, _active ? 1.5f : 1.0f))
            {
                g.FillPath(br, path);
                g.DrawPath(pen, path);
            }

            string lbl = CurrentLabel;
            float iconW = _isLandscape ? 13f : 9.5f;
            float iconH = _isLandscape ? 9.5f : 13f;
            float gap = _compact ? 4f : 5f;
            var useFont = _active ? _textBoldFont : _textFont;
            var tsz = g.MeasureString(lbl, useFont);
            float contentW = iconW + gap + tsz.Width;
            float ix = (Width - contentW) * 0.5f;
            float iy = (Height - iconH) * 0.5f;

            Color iconBorder = !Enabled ? Color.FromArgb(148, 163, 184) : (_active ? accent : Color.FromArgb(100, 116, 139));
            using (var sheetBg = new SolidBrush(Color.White))
            using (var sheetPen = new Pen(iconBorder, 1.15f))
            using (var dashPen = new Pen(iconBorder, 1.0f) { DashStyle = DashStyle.Dash })
            {
                g.FillRectangle(sheetBg, ix, iy, iconW, iconH);
                g.DrawRectangle(sheetPen, ix, iy, iconW, iconH);
                float midY = iy + iconH * 0.5f;
                g.DrawLine(dashPen, ix + 1.2f, midY, ix + iconW - 1.2f, midY);
            }

            using (var tbr = new SolidBrush(fg))
                g.DrawString(lbl, useFont, tbr, ix + iconW + gap, (Height - tsz.Height) * 0.5f);
        }

        private static GraphicsPath CreateSegmentPath(RectangleF r, float radius, bool roundLeft, bool roundRight)
        {
            float d = radius * 2f;
            var path = new GraphicsPath();
            if (roundLeft)
                path.AddArc(r.X, r.Y, d, d, 180, 90);
            else
                path.AddLine(r.X, r.Y, r.X, r.Y);

            if (roundRight)
            {
                path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
                path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            }
            else
            {
                path.AddLine(r.Right, r.Y, r.Right, r.Bottom);
            }

            if (roundLeft)
                path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            else
                path.AddLine(r.X, r.Bottom, r.X, r.Bottom);

            path.CloseFigure();
            return path;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _textFont.Dispose();
                _textBoldFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class HeaderCircleArrowButton : Control
    {
        private readonly bool _isUp;
        private bool _hover = false;
        private bool _pressed = false;

        public HeaderCircleArrowButton(bool isUp)
        {
            _isUp = isUp;
            Width = 26;
            Height = 26;
            Cursor = Cursors.Hand;
            TabStop = false;
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.SupportsTransparentBackColor,
                true);
            BackColor = Color.Transparent;
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; _pressed = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left && Enabled) { _pressed = true; Invalidate(); } }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _pressed = false; Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); if (!Enabled) { _hover = false; _pressed = false; } Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(AnnotToolButton.ResolveOpaqueBackColor(this));

            var r = new RectangleF(1.75f, 1.75f, Width - 3.5f, Height - 3.5f);
            Color stroke = !Enabled
                ? Color.FromArgb(166, 166, 166)
                : (_pressed ? Color.FromArgb(12, 66, 132) : (_hover ? Color.FromArgb(15, 82, 160) : Color.FromArgb(20, 100, 190)));
            Color fill = !Enabled
                ? Color.Transparent
                : (_pressed ? Color.FromArgb(219, 234, 254) : (_hover ? Color.FromArgb(239, 246, 255) : Color.Transparent));

            if (fill != Color.Transparent)
            {
                using (var fb = new SolidBrush(fill))
                    g.FillEllipse(fb, r);
            }
            using (var pen = new Pen(stroke, 1.75f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                g.DrawEllipse(pen, r);
                float cx = Width * 0.5f;
                float cy = Height * 0.5f;
                float dir = _isUp ? -1f : 1f;
                g.DrawLine(pen, cx, cy - 4.7f * dir, cx, cy + 4.5f * dir);
                g.DrawLines(pen, new PointF[]
                {
                    new PointF(cx - 3.8f, cy + 0.8f * dir),
                    new PointF(cx, cy + 4.7f * dir),
                    new PointF(cx + 3.8f, cy + 0.8f * dir)
                });
            }
        }
    }

    internal sealed class HeaderPageNavControl : Panel
    {
        private readonly HeaderCircleArrowButton _btnPrev;
        private readonly HeaderCircleArrowButton _btnNext;
        private readonly TextBox _txtPage;
        private readonly Label _lblTotal;
        private readonly Font _fontMain = new Font("Segoe UI", 9.5f, FontStyle.Regular);
        private int _current1 = 0;
        private int _total = 0;
        private bool _focusedInput = false;
        private bool _suppressTextRevert = false;
        private bool _selectAllOnMouseUp = false;

        public event Action OnPrevRequested;
        public event Action OnNextRequested;
        public event Action<int> OnPageJumpRequested;
        public event Action OnCancelFocusRequested;

        public bool IsInputFocused { get { return _txtPage != null && _txtPage.Focused; } }

        public HeaderPageNavControl()
        {
            Height = 32;
            Width = 148;
            BackColor = Color.Transparent;
            Margin = Padding.Empty;
            Padding = Padding.Empty;

            _btnPrev = new HeaderCircleArrowButton(true) { Location = new Point(2, 3) };
            _btnPrev.Click += (s, e) =>
            {
                if (_txtPage.Focused) { RevertText(); if (OnCancelFocusRequested != null) OnCancelFocusRequested(); }
                if (OnPrevRequested != null) OnPrevRequested();
            };

            _btnNext = new HeaderCircleArrowButton(false) { Location = new Point(34, 3) };
            _btnNext.Click += (s, e) =>
            {
                if (_txtPage.Focused) { RevertText(); if (OnCancelFocusRequested != null) OnCancelFocusRequested(); }
                if (OnNextRequested != null) OnNextRequested();
            };

            _txtPage = new TextBox
            {
                BorderStyle = BorderStyle.None,
                TextAlign = HorizontalAlignment.Center,
                Font = _fontMain,
                ForeColor = Color.FromArgb(30, 41, 59),
                BackColor = Color.White,
                Location = new Point(68, 7),
                Width = 34,
                Height = 18,
                Text = "0",
                TabStop = true
            };
            _txtPage.GotFocus += (s, e) =>
            {
                _focusedInput = true;
                _txtPage.SelectAll();
                _selectAllOnMouseUp = true;
                Invalidate();
            };
            _txtPage.MouseUp += (s, e) =>
            {
                if (_selectAllOnMouseUp)
                {
                    _selectAllOnMouseUp = false;
                    _txtPage.SelectAll();
                }
            };
            _txtPage.LostFocus += (s, e) =>
            {
                _focusedInput = false;
                if (!_suppressTextRevert) RevertText();
                Invalidate();
            };
            _txtPage.KeyPress += (s, e) =>
            {
                if (!char.IsControl(e.KeyChar) && !char.IsDigit(e.KeyChar))
                    e.Handled = true;
            };
            _txtPage.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    e.SuppressKeyPress = true;
                    CommitPageJump();
                }
                else if (e.KeyCode == Keys.Escape)
                {
                    e.SuppressKeyPress = true;
                    RevertText();
                    if (OnCancelFocusRequested != null) OnCancelFocusRequested();
                }
            };

            _lblTotal = new Label
            {
                AutoSize = true,
                Font = _fontMain,
                ForeColor = Color.FromArgb(71, 85, 105),
                Text = "/ 0",
                Location = new Point(108, 7),
                BackColor = Color.Transparent
            };

            Controls.Add(_btnPrev);
            Controls.Add(_btnNext);
            Controls.Add(_txtPage);
            Controls.Add(_lblTotal);
            LayoutParts();
        }

        public void SetToolTips(ToolTip tt)
        {
            if (tt == null) return;
            tt.SetToolTip(_btnPrev, "Previous Page (PageUp / Left Arrow)");
            tt.SetToolTip(_btnNext, "Next Page (PageDown / Right Arrow)");
            tt.SetToolTip(_txtPage, "Type page number and press Enter to jump directly");
        }

        public void SetState(int currentPage1Based, int totalPages, bool canInteract)
        {
            _current1 = currentPage1Based;
            _total = Math.Max(0, totalPages);
            bool hasDoc = _total > 0 && currentPage1Based >= 1;
            _btnPrev.Enabled = canInteract && hasDoc && _current1 > 1;
            _btnNext.Enabled = canInteract && hasDoc && _current1 < _total;
            _txtPage.Enabled = canInteract && hasDoc;
            _txtPage.ForeColor = (canInteract && hasDoc) ? Color.FromArgb(30, 41, 59) : Color.FromArgb(148, 163, 184);
            _lblTotal.ForeColor = (canInteract && hasDoc) ? Color.FromArgb(71, 85, 105) : Color.FromArgb(148, 163, 184);

            if (!_txtPage.Focused)
            {
                string target = hasDoc ? _current1.ToString(CultureInfo.InvariantCulture) : "—";
                if (_txtPage.Text != target) _txtPage.Text = target;
            }
            string totalText = hasDoc ? ("/ " + _total.ToString(CultureInfo.InvariantCulture)) : "/ 0";
            if (_lblTotal.Text != totalText)
            {
                _lblTotal.Text = totalText;
                LayoutParts();
            }
            Invalidate();
        }

        private void LayoutParts()
        {
            int digits = Math.Max(2, _total.ToString(CultureInfo.InvariantCulture).Length);
            int inputW = digits <= 2 ? 32 : (digits == 3 ? 40 : 48);
            _txtPage.Width = inputW;
            _lblTotal.Location = new Point(_txtPage.Right + 6, 7);
            int needed = _lblTotal.Right + 6;
            if (Width != needed) Width = needed;
        }

        private void RevertText()
        {
            string target = (_total > 0 && _current1 >= 1) ? _current1.ToString(CultureInfo.InvariantCulture) : "—";
            if (_txtPage.Text != target) _txtPage.Text = target;
        }

        private void CommitPageJump()
        {
            if (_total <= 0) { RevertText(); return; }
            int target;
            if (!int.TryParse(_txtPage.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out target))
            {
                RevertText();
                if (OnCancelFocusRequested != null) OnCancelFocusRequested();
                return;
            }
            target = Math.Max(1, Math.Min(_total, target));
            _suppressTextRevert = true;
            try
            {
                _current1 = target;
                _txtPage.Text = target.ToString(CultureInfo.InvariantCulture);
                if (OnPageJumpRequested != null) OnPageJumpRequested(target);
                if (OnCancelFocusRequested != null) OnCancelFocusRequested();
            }
            finally
            {
                _suppressTextRevert = false;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            Color lineCol = !_txtPage.Enabled
                ? Color.FromArgb(203, 213, 225)
                : (_focusedInput ? Color.FromArgb(37, 99, 235) : Color.FromArgb(148, 163, 184));
            float lw = _focusedInput ? 1.6f : 1.0f;
            float y = _txtPage.Bottom + 1.5f;
            using (var pen = new Pen(lineCol, lw))
                g.DrawLine(pen, _txtPage.Left - 2, y, _txtPage.Right + 2, y);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _fontMain.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class MainForm : Form
    {
        private const double TALL_PAGE_THRESHOLD_PTS = 1800.0;
        private const double WINRT_SAFE_HEIGHT_PTS = 12000.0; // WinRT caps page.Size.Height at 19200 DIP (14400 pts)!
        private const double TILE_HEIGHT_PTS = 1200.0;

        private readonly string _initialFile;
        private string _inputPdfPath; // primary opened path (for default output naming)
        private string _outputDir;
        private readonly Dictionary<int, SourceDocument> _sourceDocs = new Dictionary<int, SourceDocument>();
        private int _nextDocId = 1;
        private readonly List<LoadedPage> _loadedPages = new List<LoadedPage>();
        private int _currentPage = -1;
        private PageRenderSource _currentSource;
        private readonly List<PageLayoutSlot> _slots = new List<PageLayoutSlot>();
        private long _totalContentHeight = 0;
        private int _contentWidth = 0;
        private double _vScrollScale = 1.0;
        private int _scrollDir = 1;
        private readonly System.Windows.Forms.Timer _smoothScrollTimer;
        private bool _smoothActiveY = false;
        private double _smoothCurY = 0;
        private double _smoothTargetY = 0;
        private bool _smoothActiveX = false;
        private double _smoothCurX = 0;
        private double _smoothTargetX = 0;
        private int _tileRepaintQueued = 0;
        private List<WorkerSlotSnap> _workerSlotsSnap = new List<WorkerSlotSnap>();
        private readonly Dictionary<string, string> _lastGoodKeyByTile = new Dictionary<string, string>();
        private readonly HashSet<string> _tiledBuildFailed = new HashSet<string>();

        private readonly Dictionary<int, PageEditState> _pageStates = new Dictionary<int, PageEditState>();
        private readonly Dictionary<int, Stack<PageEditState>> _undoStacks = new Dictionary<int, Stack<PageEditState>>();
        private readonly Dictionary<int, Stack<PageEditState>> _redoStacks = new Dictionary<int, Stack<PageEditState>>();

        // Tile/page bitmap cache: key = "docId:localPage:tileIndex@pixelWidth"
        private readonly object _cacheLock = new object();
        private readonly object _winrtLock = new object();
        private readonly object _tiledCacheLock = new object();
        private readonly object _tiledBuildLock = new object();
        private readonly Dictionary<string, CachedTiledDoc> _tiledDocCache = new Dictionary<string, CachedTiledDoc>();
        private readonly Dictionary<string, Bitmap> _bmpCache = new Dictionary<string, Bitmap>();
        private readonly LinkedList<string> _lruOrder = new LinkedList<string>();
        private long _cacheBytes = 0;
        private const long MAX_CACHE_BYTES = 192L * 1024L * 1024L;
        private readonly HashSet<string> _inFlight = new HashSet<string>();
        private readonly HashSet<string> _tileFailed = new HashSet<string>();
        private bool _tileWorkerRunning = false;
        private int _tileWorkerToken = 0;
        private long _canvasViewTop = 0;
        private long _canvasViewBot = 800;
        private long _canvasPrefTop = 0;
        private long _canvasPrefBot = 2400;
        private int _loadGeneration = 0;

        // UI zoom state
        private bool _fitWidth = true;
        private double _zoomScale = 1.0; // pixels per PDF point
        private bool _processing = false;
        private bool _isDirty = false;
        private long _editVersion = 0;
        private string _primaryDisplayName = "";

        // Controls
        private readonly ToolTip _toolTip;
        private readonly Button _btnOpen;
        private readonly ToolbarIconButton _btnSave;
        private readonly ToolbarIconButton _btnSaveAs;
        private readonly ToolbarIconButton _btnPrintTop;
        private readonly TextBox _txtOutputName;
        private readonly Button _btnZoomOut;
        private readonly Button _btnZoomFit;
        private readonly Button _btnZoomIn;
        private readonly Button _btnAddFilesTop;
        private readonly Button _btnGridToggle;
        private readonly Button _btnCropToggle;
        private readonly CheckBox _chkCropAll;
        private readonly Button _btnCropReset;
        private readonly Button _btnClearPage;
        private readonly Panel _compressBar;
        private readonly FlowLayoutPanel _compressFlow;
        private readonly Label _lblCompOrig;
        private readonly Button _btnCompLossless;
        private readonly Button _btnCompLight;
        private readonly Button _btnCompBalanced;
        private readonly Button _btnCompMedium;
        private readonly Button _btnCompSmallest;
        private readonly Button _btnCompCustom;
        private PdfSizeAnalysis _sizeAnalysis;
        private int _sizeAnalyzeGen = 0;
        private bool _cropMode = false;
        private bool _gridMode = false;
        private CropInsets _globalCropTemplate = new CropInsets();

        // A4 Split Hints segmented toggle placed on right side of _annotBar (mutually exclusive visual horizontal guides)
        private readonly Panel _topBarRef;
        private readonly FlowLayoutPanel _topLeftRef;
        private readonly Panel _outTopPanelRef;
        private readonly Label _lblOutTopRef;
        private readonly FlowLayoutPanel _topRightRef;
        private readonly HeaderPageNavControl _topPageNav;
        private readonly Panel _annotBarRef;
        private readonly FlowLayoutPanel _annotToolsFlowRef;
        private readonly Panel _annotSepRef;
        private readonly FlowLayoutPanel _annotRightWrapRef;
        private readonly Panel _annotHintsPanel;
        private readonly Panel _annotHintsSep;
        private readonly SplitHintToggleButton _btnHintA4Portrait;
        private readonly SplitHintToggleButton _btnHintA4Landscape;
        private bool _showA4PortraitHints = false;
        private bool _showA4LandscapeHints = false;
        private string _lastHintTipP = null;
        private string _lastHintTipL = null;
        private TrackBar _rotTrackBar;
        private TextBox _rotDegBox;
        private Button _btnRotReset;
        private bool _syncingRotUi = false;
        private bool _cancelingRotDeg = false;
        private bool _updatingScrollbars = false;
        private int _lastAnnotOptsWidth = -1;
        private int _docIdSeq = 0;

        // Cached shared UI fonts (eliminates recurring GDI handle leaks inside RebuildAnnotOptionsPanel & menus)
        private readonly Font _fOptReg80 = new Font("Segoe UI", 8.0f, FontStyle.Regular);
        private readonly Font _fOptBold80 = new Font("Segoe UI", 8.0f, FontStyle.Bold);
        private readonly Font _fOptReg825 = new Font("Segoe UI", 8.25f, FontStyle.Regular);
        private readonly Font _fOptBold825 = new Font("Segoe UI", 8.25f, FontStyle.Bold);
        private readonly Font _fOptReg85 = new Font("Segoe UI", 8.5f, FontStyle.Regular);
        private readonly Font _fOptBold85 = new Font("Segoe UI", 8.5f, FontStyle.Bold);
        private readonly Font _fOptBold90 = new Font("Segoe UI", 9.0f, FontStyle.Bold);
        private readonly Font _fOptTag68 = new Font("Segoe UI", 6.8f, FontStyle.Bold);

        // Adobe-style Annotation Toolbar & state
        private readonly Panel _annotBar;
        private readonly FlowLayoutPanel _annotOptions;
        private readonly Button _btnImageSig;
        private readonly PdfLockButton _btnPdfLock;
        private readonly ContextMenuStrip _optDropMenu;
        private readonly System.Windows.Forms.Timer _optHoverTimer;
        private Button _optHoverTarget;
        private Action<Button> _optHoverOpenAction;
        private readonly List<AnnotToolButton> _toolButtons = new List<AnnotToolButton>();
        private AnnotationTool _activeTool = AnnotationTool.None;
        private Color _penColor = Color.FromArgb(15, 23, 42);
        private float _penWidthPts = 2.0f;
        private Color _hiColor = Color.FromArgb(255, 242, 0); // Vivid neon marker yellow default
        private float _hiOpacity = 1.0f; // True Adobe Multiply mode: 100% keeps text 100% crisp black!
        private float _hiWidthPts = 16.0f;
        private bool _sliderDragStarted = false;
        private float _eraserRadiusPts = 14.0f;
        private EraserMode _eraserMode = EraserMode.Brush;
        private EraserShape _eraserShape = EraserShape.Round;
        private bool _eraserAutoBg = true;
        private Color _eraserColor = Color.White;
        private bool _eyedropperActive = false;
        private AreaSelectShape _areaShape = AreaSelectShape.Rect;
        private bool _areaAutoCut = false;
        private ImageBlendMode _imgBlendMode = ImageBlendMode.AutoKnockout;
        private int _imgBlendTolerance = 24;
        private int _imgFeatherPx = 1;
        private ImageAnnotation _clipImage = null;
        private int _pasteCascade = 0;
        private string _textFontFamily = "Arial";
        private float _textFontSizePts = 14.0f;
        private bool _textBold = false;
        private bool _textItalic = false;
        private bool _textUnderline = false;
        private Color _textColor = Color.FromArgb(15, 23, 42);
        private Color _tickColor = Color.FromArgb(22, 163, 74);
        private Color _crossColor = Color.FromArgb(220, 38, 38);
        private float _stampSizePts = 24.0f;
        private bool _syncingOptionsUi = false;

        // Grid view (Organize Pages / Reorder / Merge) state
        private readonly PageGridCanvas _gridCanvas;
        private readonly VScrollBar _gridVScroll;
        private List<PageSliceKey> _customOrder = new List<PageSliceKey>();
        private readonly Stack<GridHistoryItem> _gridUndo = new Stack<GridHistoryItem>();
        private readonly Stack<GridHistoryItem> _gridRedo = new Stack<GridHistoryItem>();
        private readonly object _thumbLock = new object();
        private readonly Dictionary<string, Bitmap> _thumbCache = new Dictionary<string, Bitmap>();
        private readonly LinkedList<string> _thumbLru = new LinkedList<string>();
        private const int MAX_THUMB_CACHE = 320;
        private readonly HashSet<string> _thumbInFlight = new HashSet<string>();
        private readonly HashSet<string> _thumbFailed = new HashSet<string>();
        private List<GridCardModel> _gridCardsSnap = new List<GridCardModel>();
        private bool _thumbWorkerRunning = false;
        private int _thumbWorkerToken = 0;
        private int _gridFirstVis = 0;
        private int _gridLastVis = 7;
        private int _gridCols = 4;
        private volatile bool _pauseBgPrefetch = false;
        private int _thumbGen = 0;
        private readonly System.Windows.Forms.Timer _thumbRepaintTimer;
        private bool _thumbRepaintPending = false;
        private readonly Panel _viewHost;

        private readonly PdfSplitCanvas _canvas;
        private readonly VScrollBar _vScroll;
        private readonly HScrollBar _hScroll;
        private readonly Panel _scrollCorner;

        private readonly Label _lblDocStats;

        private readonly Button _btnUndo;
        private readonly Button _btnRedo;
        private readonly Label _lblStatus;
        private readonly Label _lblHint;

        private bool _suppressScrollEvent = false;
        private bool HasAnyPages { get { return _loadedPages.Count > 0 && _currentPage >= 0; } }

        public MainForm(string initialFile)
        {
            _initialFile = initialFile;
            _toolTip = new ToolTip { InitialDelay = 250, ReshowDelay = 120, AutoPopDelay = 5000 };
            _optDropMenu = new ContextMenuStrip { ShowImageMargin = false, Font = _fOptBold90 };
            _optHoverTimer = new System.Windows.Forms.Timer { Interval = 160 };
            _optHoverTimer.Tick += (s, e) =>
            {
                _optHoverTimer.Stop();
                if (_canvas != null && _canvas.IsInlineTextEditing) return;
                if (_optHoverTarget != null && !_optHoverTarget.IsDisposed && _optHoverTarget.Visible && _optHoverOpenAction != null)
                {
                    if (_optHoverTarget.ClientRectangle.Contains(_optHoverTarget.PointToClient(Cursor.Position)))
                    {
                        var act = _optHoverOpenAction;
                        var btn = _optHoverTarget;
                        act(btn);
                    }
                }
            };

            Text = "PDF Split Tool — Fast Lossless";
            Width = 1080;
            Height = 760;
            MinimumSize = new Size(800, 520);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(241, 245, 249);
            Font = new Font("Segoe UI", 9f, FontStyle.Regular);
            KeyPreview = true;
            AllowDrop = true;
            Icon = CreateAppIcon();

            _thumbRepaintTimer = new System.Windows.Forms.Timer { Interval = 20 };
            _thumbRepaintTimer.Tick += (s, e) =>
            {
                if (_thumbRepaintPending)
                {
                    _thumbRepaintPending = false;
                    if (_gridMode && !IsDisposed) _gridCanvas.Invalidate();
                }
                else
                {
                    _thumbRepaintTimer.Stop();
                }
            };

            _smoothScrollTimer = new System.Windows.Forms.Timer { Interval = 15 };
            _smoothScrollTimer.Tick += SmoothScrollTimer_Tick;

            // --- TOP TOOLBAR ---
            var topBar = new Panel
            {
                Dock = DockStyle.Top,
                Height = 46,
                BackColor = Color.White,
                Padding = new Padding(10, 6, 10, 6)
            };
            topBar.Paint += (s, e) =>
            {
                using (var pen = new Pen(Color.FromArgb(226, 232, 240)))
                    e.Graphics.DrawLine(pen, 0, topBar.Height - 1, topBar.Width, topBar.Height - 1);
            };

            var topLeft = new FlowLayoutPanel
            {
                Dock = DockStyle.Left,
                AutoSize = true,
                WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight,
                Padding = Padding.Empty,
                Margin = Padding.Empty
            };

            _btnOpen = MakeFlatButton("Open PDF", Color.FromArgb(37, 99, 235), Color.White, 86, 32);
            _btnOpen.Margin = new Padding(0, 1, 6, 0);
            _btnOpen.Click += (s, e) => PromptOpenPdf();
            _toolTip.SetToolTip(_btnOpen, "Open PDF / Images (Ctrl+O)");

            _btnSave = new ToolbarIconButton(ToolIconKind.Save, 34, 32);
            _btnSave.Margin = new Padding(0, 1, 4, 0);
            _btnSave.Click += (s, e) => SaveDirectAction();
            _toolTip.SetToolTip(_btnSave, "Save — Overwrite Original PDF (Ctrl+S)");

            _btnSaveAs = new ToolbarIconButton(ToolIconKind.SaveAs, 34, 32);
            _btnSaveAs.Margin = new Padding(0, 1, 4, 0);
            _btnSaveAs.Click += (s, e) => SaveAsAction();
            _toolTip.SetToolTip(_btnSaveAs, "Save As... — New Name / _A4.pdf (Ctrl+Shift+S)");

            _btnPrintTop = new ToolbarIconButton(ToolIconKind.Print, 34, 32);
            _btnPrintTop.Margin = new Padding(0, 1, 10, 0);
            _btnPrintTop.Click += (s, e) => OpenPrintDialog();
            _toolTip.SetToolTip(_btnPrintTop, "Print (Ctrl+P)");

            topLeft.Controls.Add(_btnOpen);
            topLeft.Controls.Add(_btnSave);
            topLeft.Controls.Add(_btnSaveAs);
            topLeft.Controls.Add(_btnPrintTop);

            // Output filename moved neatly into TOP toolbar — compact size (not stretched!)
            var outTopPanel = new Panel
            {
                Dock = DockStyle.Left,
                Width = 230,
                Padding = new Padding(2, 2, 6, 2)
            };
            var lblOutTop = new Label
            {
                Dock = DockStyle.Left,
                Width = 54,
                Text = "Output:",
                TextAlign = ContentAlignment.MiddleRight,
                ForeColor = Color.FromArgb(71, 85, 105),
                Font = new Font("Segoe UI", 8.75f, FontStyle.Bold),
                Padding = new Padding(0, 0, 4, 0)
            };
            _lblOutTopRef = lblOutTop;
            var outBoxWrap = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(0, 4, 2, 0)
            };
            _txtOutputName = new TextBox
            {
                Dock = DockStyle.Fill,
                Font = new Font("Segoe UI", 9.0f, FontStyle.Regular),
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = Color.FromArgb(248, 250, 252),
                ForeColor = Color.FromArgb(15, 23, 42)
            };
            _txtOutputName.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    e.SuppressKeyPress = true;
                    if (_gridMode) _gridCanvas.Focus(); else _canvas.Focus();
                }
            };
            outBoxWrap.Controls.Add(_txtOutputName);
            outTopPanel.Controls.Add(outBoxWrap);
            outTopPanel.Controls.Add(lblOutTop);
            var topSpacerFill = new Panel { Dock = DockStyle.Fill };

            // --- ALWAYS-VISIBLE SLIM ILOVEPDF-STYLE COMPRESS BAR (ALL 4 OPTIONS + ORIGINAL MB + TARGET SIZE!) ---
            _compressBar = new Panel
            {
                Dock = DockStyle.Top,
                Height = 32,
                BackColor = Color.FromArgb(248, 250, 252),
                Padding = new Padding(10, 3, 10, 3),
                Visible = false
            };
            _compressBar.Paint += (s, e) =>
            {
                using (var pen = new Pen(Color.FromArgb(226, 232, 240)))
                    e.Graphics.DrawLine(pen, 0, _compressBar.Height - 1, _compressBar.Width, _compressBar.Height - 1);
            };
            _compressFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight,
                Padding = Padding.Empty,
                Margin = Padding.Empty
            };
            _lblCompOrig = new Label
            {
                Text = "Original: —",
                AutoSize = true,
                Font = new Font("Segoe UI", 8.25f, FontStyle.Bold),
                ForeColor = Color.FromArgb(51, 65, 85),
                Margin = new Padding(0, 5, 8, 0)
            };
            _btnCompLossless = MakeCompPill("Lossless: —", Color.FromArgb(236, 253, 245), Color.FromArgb(4, 120, 87), Color.FromArgb(16, 185, 129));
            _btnCompLossless.Click += (s, e) => PromptSaveCompressed(PdfCompressPreset.Lossless, "_lossless", 0);

            _btnCompLight = MakeCompPill("Low: —", Color.FromArgb(239, 246, 255), Color.FromArgb(29, 78, 216), Color.FromArgb(147, 197, 253));
            _btnCompLight.Click += (s, e) => PromptSaveCompressed(PdfCompressPreset.Light, "_low", 18);

            _btnCompBalanced = MakeCompPill("Balanced: —", Color.FromArgb(255, 251, 235), Color.FromArgb(146, 64, 14), Color.FromArgb(245, 158, 11));
            _btnCompBalanced.Click += (s, e) => PromptSaveCompressed(PdfCompressPreset.Balanced, "_balanced", 40);

            _btnCompMedium = MakeCompPill("Medium: —", Color.FromArgb(255, 247, 237), Color.FromArgb(194, 65, 12), Color.FromArgb(251, 146, 60));
            _btnCompMedium.Click += (s, e) => PromptSaveCompressed(PdfCompressPreset.Medium, "_medium", 60);

            _btnCompSmallest = MakeCompPill("High: —", Color.FromArgb(254, 242, 242), Color.FromArgb(185, 28, 28), Color.FromArgb(248, 113, 113));
            _btnCompSmallest.Click += (s, e) => PromptSaveCompressed(PdfCompressPreset.Smallest, "_high", 80);

            _btnCompCustom = MakeCompPill("Target KB/MB", Color.White, Color.FromArgb(51, 65, 85), Color.FromArgb(148, 163, 184));
            _btnCompCustom.Click += (s, e) => PromptSaveToTargetSize();
            _toolTip.SetToolTip(_btnCompCustom, "Set exact target size (e.g. 500 KB or 2 MB) for portal uploads — auto-tunes DCT/JPX/Flate + bloated vector pages!");

            _compressFlow.Controls.Add(_lblCompOrig);
            _compressFlow.Controls.Add(_btnCompLossless);
            _compressFlow.Controls.Add(_btnCompLight);
            _compressFlow.Controls.Add(_btnCompBalanced);
            _compressFlow.Controls.Add(_btnCompMedium);
            _compressFlow.Controls.Add(_btnCompSmallest);
            _compressFlow.Controls.Add(_btnCompCustom);
            _compressBar.Controls.Add(_compressFlow);

            var topRight = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                AutoSize = true,
                WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight,
                Padding = new Padding(4, 1, 0, 0),
                Margin = Padding.Empty
            };

            _btnZoomOut = MakeFlatButton("−", Color.FromArgb(241, 245, 249), Color.FromArgb(30, 41, 59), 30, 32);
            _btnZoomOut.Margin = new Padding(0, 0, 3, 0);
            _btnZoomOut.Click += (s, e) => ChangeZoom(1.0 / 1.2);
            _toolTip.SetToolTip(_btnZoomOut, "Zoom Out (Ctrl+-)");

            _btnZoomFit = MakeFlatButton("Fit", Color.FromArgb(241, 245, 249), Color.FromArgb(30, 41, 59), 52, 32);
            _btnZoomFit.Margin = new Padding(0, 0, 3, 0);
            _btnZoomFit.Click += (s, e) => ToggleFitWidth();
            _toolTip.SetToolTip(_btnZoomFit, "Fit Width (Ctrl+0)");

            _btnZoomIn = MakeFlatButton("+", Color.FromArgb(241, 245, 249), Color.FromArgb(30, 41, 59), 30, 32);
            _btnZoomIn.Margin = new Padding(0, 0, 7, 0);
            _btnZoomIn.Click += (s, e) => ChangeZoom(1.2);
            _toolTip.SetToolTip(_btnZoomIn, "Zoom In (Ctrl++)");

            _btnAddFilesTop = MakeFlatButton("+ Add", Color.FromArgb(236, 253, 245), Color.FromArgb(4, 120, 87), 62, 32);
            _btnAddFilesTop.Margin = new Padding(0, 0, 6, 0);
            _btnAddFilesTop.Visible = false;
            _btnAddFilesTop.Click += (s, e) => PromptAddExternalFiles(_customOrder.Count);
            _toolTip.SetToolTip(_btnAddFilesTop, "Add PDF / JPG / PNG pages to current grid");

            _btnGridToggle = MakeFlatButton("Grid", Color.FromArgb(241, 245, 249), Color.FromArgb(30, 41, 59), 60, 32);
            _btnGridToggle.Margin = new Padding(0, 0, 5, 0);
            _btnGridToggle.Click += (s, e) => ToggleGridMode();
            _toolTip.SetToolTip(_btnGridToggle, "Toggle Grid View / Organize Pages (G)");

            _btnCropToggle = MakeFlatButton("Crop", Color.FromArgb(239, 246, 255), Color.FromArgb(29, 78, 216), 56, 32);
            _btnCropToggle.Margin = new Padding(0, 0, 4, 0);
            _btnCropToggle.Click += (s, e) => ToggleCropMode();
            _toolTip.SetToolTip(_btnCropToggle, "Crop Borders (C)");

            _chkCropAll = new CheckBox
            {
                Text = "All",
                AutoSize = true,
                Checked = true,
                Visible = false,
                ForeColor = Color.FromArgb(29, 78, 216),
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                Cursor = Cursors.Hand,
                Margin = new Padding(2, 6, 4, 0),
                TabStop = false
            };
            _chkCropAll.CheckedChanged += (s, e) =>
            {
                _canvas.CropAll = _chkCropAll.Checked;
                _canvas.Invalidate();
            };

            _btnCropReset = MakeFlatButton("Reset", Color.FromArgb(241, 245, 249), Color.FromArgb(71, 85, 105), 52, 32);
            _btnCropReset.Visible = false;
            _btnCropReset.Margin = new Padding(0, 0, 6, 0);
            _btnCropReset.Click += (s, e) => ResetCropAction();

            _btnClearPage = MakeFlatButton("Clear Page", Color.FromArgb(254, 242, 242), Color.FromArgb(185, 28, 28), 80, 32);
            _btnClearPage.Margin = Padding.Empty;
            _btnClearPage.Click += (s, e) => ClearCurrentPageCuts();
            _toolTip.SetToolTip(_btnClearPage, "Reset cuts, rotation & crop on current page");

            topRight.Controls.Add(_btnZoomOut);
            topRight.Controls.Add(_btnZoomFit);
            topRight.Controls.Add(_btnZoomIn);
            topRight.Controls.Add(_btnAddFilesTop);
            topRight.Controls.Add(_btnGridToggle);
            topRight.Controls.Add(_btnCropToggle);
            topRight.Controls.Add(_chkCropAll);
            topRight.Controls.Add(_btnCropReset);
            topRight.Controls.Add(_btnClearPage);

            // Adobe-style Header Page Navigation (↑ ↓  [ 1 ] / 36) in topBar
            _topBarRef = topBar;
            _topLeftRef = topLeft;
            _outTopPanelRef = outTopPanel;
            _topRightRef = topRight;

            _topPageNav = new HeaderPageNavControl { Dock = DockStyle.Left, Padding = new Padding(8, 0, 0, 0) };
            _topPageNav.SetToolTips(_toolTip);
            _topPageNav.OnPrevRequested += GoPrevPage;
            _topPageNav.OnNextRequested += GoNextPage;
            _topPageNav.OnPageJumpRequested += page1 => GoToPage(page1 - 1);
            _topPageNav.OnCancelFocusRequested += () => { if (_gridMode) _gridCanvas.Focus(); else _canvas.Focus(); };

            topBar.Controls.Add(topSpacerFill);
            topBar.Controls.Add(topRight);
            topBar.Controls.Add(_topPageNav);
            topBar.Controls.Add(outTopPanel);
            topBar.Controls.Add(topLeft);
            topBar.Resize += (s, e) => UpdateTopBarResponsiveLayout();

            // --- ADOBE-STYLE SLIM ANNOTATION TOOLBAR (Pen, Highlighter, Eraser, Text, Tick, Cross) ---
            _annotBar = new Panel
            {
                Dock = DockStyle.Top,
                Height = 38,
                BackColor = Color.White,
                Padding = new Padding(10, 4, 10, 4)
            };
            _annotBar.Paint += (s, e) =>
            {
                using (var pen = new Pen(Color.FromArgb(226, 232, 240)))
                    e.Graphics.DrawLine(pen, 0, _annotBar.Height - 1, _annotBar.Width, _annotBar.Height - 1);
            };

            var annotToolsFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Left,
                AutoSize = true,
                WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight,
                Padding = Padding.Empty,
                Margin = Padding.Empty
            };

            AddToolBtn(annotToolsFlow, AnnotationTool.SelectCut, "Select Tool — Select, move & resize Text, Signature, Image, Highlighter & Marks  (Click again or Esc to deselect)");
            AddToolBtn(annotToolsFlow, AnnotationTool.SplitLine, "PDF Split Line — Click page to draw horizontal red cut line  (Click again or Esc to deselect)");
            AddToolBtn(annotToolsFlow, AnnotationTool.Pen, "Pen — Draw on PDF  (Shift = straight line)");
            AddToolBtn(annotToolsFlow, AnnotationTool.Highlighter, "Highlighter — Yellow / Pink + Adjustable Opacity");
            AddToolBtn(annotToolsFlow, AnnotationTool.Eraser, "Eraser / Whiteout (E) — Erase page text, elements or annotations with Auto-BG color match");
            AddToolBtn(annotToolsFlow, AnnotationTool.Text, "Add Text — Drag anywhere on page");
            AddToolBtn(annotToolsFlow, AnnotationTool.Tick, "Add Tick (✓) Mark — Drag & Resize");
            AddToolBtn(annotToolsFlow, AnnotationTool.Cross, "Add Cross / Cancel (✗) Mark — Drag & Resize");
            AddToolBtn(annotToolsFlow, AnnotationTool.SelectArea, "Copy / Cut Area (M) — Rect, Round or Lasso auto-copy + Ctrl+V paste + Image Drag & Drop");

            var annotSep = new Panel
            {
                Dock = DockStyle.Left,
                Width = 13,
                Padding = new Padding(6, 3, 6, 3)
            };
            annotSep.Paint += (s, e) =>
            {
                using (var p = new Pen(Color.FromArgb(226, 232, 240)))
                    e.Graphics.DrawLine(p, 6, 3, 6, annotSep.Height - 3);
            };

            _annotOptions = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight,
                Padding = new Padding(2, 0, 0, 0),
                Margin = Padding.Empty,
                AutoScroll = false
            };

            var annotRightWrap = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight,
                Padding = new Padding(6, 2, 0, 2),
                Margin = Padding.Empty
            };
            _btnPdfLock = new PdfLockButton(28, 26) { Margin = new Padding(0, 0, 6, 0) };
            _annotBarRef = _annotBar;
            _annotToolsFlowRef = annotToolsFlow;
            _annotSepRef = annotSep;
            _annotRightWrapRef = annotRightWrap;

            _annotHintsPanel = new Panel
            {
                Height = 26,
                BackColor = Color.Transparent,
                Margin = new Padding(0, 2, 6, 0),
                Padding = Padding.Empty,
                Visible = false
            };
            _btnHintA4Portrait = new SplitHintToggleButton("A4 Portrait", "A4-P", false);
            _btnHintA4Portrait.Click += (s, e) => ToggleA4PortraitHints();
            _toolTip.SetToolTip(_btnHintA4Portrait, "A4 Portrait Split Hint (210 × 297 mm) — Click to turn ON/OFF");

            _btnHintA4Landscape = new SplitHintToggleButton("A4 Landscape", "A4-L", true);
            _btnHintA4Landscape.Click += (s, e) => ToggleA4LandscapeHints();
            _toolTip.SetToolTip(_btnHintA4Landscape, "A4 Landscape Split Hint (297 × 210 mm) — Click to turn ON/OFF");

            _annotHintsPanel.Controls.Add(_btnHintA4Portrait);
            _annotHintsPanel.Controls.Add(_btnHintA4Landscape);
            LayoutHintsPair(false);

            _annotHintsSep = new Panel
            {
                Width = 1,
                Height = 18,
                BackColor = Color.FromArgb(226, 232, 240),
                Margin = new Padding(2, 6, 8, 0),
                Visible = false
            };
            _annotBar.Resize += (s, e) => UpdateSplitHintsLayout();
            Action<Control> openLockMenu = target =>
            {
                if (_processing) return;
                ClearOptDropMenu();
                var miProtect = new ToolStripMenuItem("🔒  Protect PDF (Set Password)...") { Enabled = HasAnyPages };
                miProtect.Font = _fOptBold90;
                miProtect.Click += (s, e) => PromptProtectPdf();
                _optDropMenu.Items.Add(miProtect);

                var miUnlock = new ToolStripMenuItem("🔓  Unlock PDF (Remove Password)...");
                miUnlock.Click += (s, e) => PromptUnlockPdf(null);
                _optDropMenu.Items.Add(miUnlock);

                _optDropMenu.Show(target, new Point(target.Width, target.Height + 2), ToolStripDropDownDirection.BelowLeft);
            };
            _btnPdfLock.Click += (s, e) => { _optHoverTimer.Stop(); openLockMenu(_btnPdfLock); };
            _toolTip.SetToolTip(_btnPdfLock, "PDF Password — Lock (Protect) or Unlock (Remove Password)");
            annotRightWrap.Controls.Add(_btnPdfLock);

            _btnImageSig = MakeOptDropPill("+ Image / Signature ▾",
                Color.FromArgb(239, 246, 255), Color.FromArgb(29, 78, 216), Color.FromArgb(147, 197, 253));
            _btnImageSig.Margin = Padding.Empty;
            _btnImageSig.Height = 26;
            _btnImageSig.MinimumSize = new Size(148, 26);
            Action<Button> openImageSigMenu = target =>
            {
                if (_processing || !HasAnyPages) return;
                ClearOptDropMenu();
                var miAddSig = new ToolStripMenuItem("✍  Insert Signature (Color & Thickness)...");
                miAddSig.Font = _fOptBold90;
                miAddSig.Click += (s, e) => PromptInsertImageOntoPage(true);
                _optDropMenu.Items.Add(miAddSig);

                var miAdd = new ToolStripMenuItem("📁  Insert Image / Photo / Stamp...");
                miAdd.Click += (s, e) => PromptInsertImageOntoPage(false);
                _optDropMenu.Items.Add(miAdd);

                var miPaste = new ToolStripMenuItem("📋  Paste from Clipboard (Ctrl+V)");
                miPaste.Click += (s, e) => PasteImageAction();
                _optDropMenu.Items.Add(miPaste);

                if (_canvas.SelectedImageIndex >= 0)
                {
                    _optDropMenu.Items.Add(new ToolStripSeparator());
                    var miCp = new ToolStripMenuItem("Copy Selected (Ctrl+C)"); miCp.Click += (s, e) => CopySelectedImageAction(); _optDropMenu.Items.Add(miCp);
                    var miCt = new ToolStripMenuItem("Cut Selected (Ctrl+X)"); miCt.Click += (s, e) => CutSelectedImageAction(); _optDropMenu.Items.Add(miCt);
                    var miDp = new ToolStripMenuItem("Duplicate (Ctrl+D)"); miDp.Click += (s, e) => DuplicateSelectedImageAction(); _optDropMenu.Items.Add(miDp);
                    if (_loadedPages.Count > 1)
                    {
                        var miMv = new ToolStripMenuItem("→  Move to Page..."); miMv.Click += (s, e) => PromptTransferSelectedImageToPage(true); _optDropMenu.Items.Add(miMv);
                        var miCpP = new ToolStripMenuItem("→  Copy to Page..."); miCpP.Click += (s, e) => PromptTransferSelectedImageToPage(false); _optDropMenu.Items.Add(miCpP);
                    }
                    var miDl = new ToolStripMenuItem("Delete (Del)") { ForeColor = Color.FromArgb(185, 28, 28) };
                    miDl.Click += (s, e) => _canvas.DeleteSelectedAnnotation();
                    _optDropMenu.Items.Add(miDl);
                }
                _optDropMenu.Show(target, new Point(target.Width, target.Height + 2), ToolStripDropDownDirection.BelowLeft);
            };
            WireHoverMenu(_btnImageSig, openImageSigMenu);
            _toolTip.SetToolTip(_btnImageSig, "Insert Image, Signature, Stamp or Logo from any drive — auto-blends background seamlessly! (Or just Drag & Drop)");
            annotRightWrap.Controls.Add(_btnImageSig);

            _annotBar.Controls.Add(_annotOptions);
            _annotBar.Controls.Add(annotRightWrap);
            _annotBar.Controls.Add(annotSep);
            _annotBar.Controls.Add(annotToolsFlow);

            // --- BOTTOM HINT STRIP ---
            _lblHint = new Label
            {
                Dock = DockStyle.Bottom,
                Height = 22,
                BackColor = Color.FromArgb(248, 250, 252),
                ForeColor = Color.FromArgb(100, 116, 139),
                TextAlign = ContentAlignment.MiddleCenter,
                UseMnemonic = false,
                Font = new Font("Segoe UI", 8.25f, FontStyle.Regular),
                Text = "Left Click: Add Red Line   •   Drag Line: Adjust   •   Right Click Line: Delete   •   G: Grid View   •   C: Crop   •   Ctrl+Wheel: Zoom"
            };
            _lblHint.Paint += (s, e) =>
            {
                using (var pen = new Pen(Color.FromArgb(226, 232, 240)))
                    e.Graphics.DrawLine(pen, 0, 0, _lblHint.Width, 0);
            };

            // --- CLEAN BOTTOM ACTION BAR (Folder / Print / DONE removed as requested!) ---
            var actionBar = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 50,
                BackColor = Color.White,
                Padding = new Padding(12, 7, 12, 7)
            };
            actionBar.Paint += (s, e) =>
            {
                using (var pen = new Pen(Color.FromArgb(226, 232, 240)))
                    e.Graphics.DrawLine(pen, 0, 0, actionBar.Width, 0);
            };

            var leftActions = new FlowLayoutPanel
            {
                Dock = DockStyle.Left,
                AutoSize = true,
                WrapContents = false,
                Padding = Padding.Empty,
                Margin = Padding.Empty
            };

            _btnUndo = MakeFlatButton("UNDO (Ctrl+Z)", Color.FromArgb(241, 245, 249), Color.FromArgb(30, 41, 59), 116, 34);
            _btnUndo.Margin = new Padding(0, 0, 6, 0);
            _btnUndo.Click += (s, e) => UndoAction();

            _btnRedo = MakeFlatButton("REDO (Ctrl+Y)", Color.FromArgb(241, 245, 249), Color.FromArgb(30, 41, 59), 116, 34);
            _btnRedo.Margin = Padding.Empty;
            _btnRedo.Click += (s, e) => RedoAction();

            leftActions.Controls.Add(_btnUndo);
            leftActions.Controls.Add(_btnRedo);

            _lblDocStats = new Label
            {
                Dock = DockStyle.Left,
                AutoSize = true,
                Text = "No PDF loaded",
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = Color.FromArgb(51, 65, 85),
                Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
                UseMnemonic = false,
                Padding = new Padding(14, 9, 8, 0)
            };

            _lblStatus = new Label
            {
                Dock = DockStyle.Fill,
                Text = "Ready — Open PDF or drop PDF / JPG / PNG files",
                TextAlign = ContentAlignment.MiddleRight,
                ForeColor = Color.FromArgb(100, 116, 139),
                Font = new Font("Segoe UI", 9f, FontStyle.Regular),
                AutoEllipsis = true,
                UseMnemonic = false,
                Padding = new Padding(12, 0, 2, 0)
            };

            actionBar.Controls.Add(_lblStatus);
            actionBar.Controls.Add(_lblDocStats);
            actionBar.Controls.Add(leftActions);

            // --- CENTER CANVAS + SCROLLBARS ---
            _viewHost = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(226, 232, 240) };
            var viewHost = _viewHost;

            _gridVScroll = new VScrollBar { Dock = DockStyle.Right, Width = 17, Visible = false, TabStop = false };
            _gridCanvas = new PageGridCanvas { Dock = DockStyle.Fill, Visible = false };
            _gridCanvas.ThumbDrawer = DrawGridThumbLocked;
            _gridCanvas.OnRotateCard += Grid_RotateCard;
            _gridCanvas.OnDeleteCard += Grid_DeleteCard;
            _gridCanvas.OnRestoreCard += Grid_RestoreCard;
            _gridCanvas.OnDuplicateCard += Grid_DuplicateCard;
            _gridCanvas.OnReorderCard += Grid_ReorderCard;
            _gridCanvas.OnOpenCardInSplitView += Grid_OpenCard;
            _gridCanvas.OnExternalFilesDropped += Grid_ExternalFilesDropped;
            _gridCanvas.OnAddFilesRequested += PromptAddExternalFiles;
            _gridCanvas.OnWheelScroll += Grid_WheelScroll;
            _gridCanvas.OnContentMetricsChanged += UpdateGridScrollbar;
            _gridCanvas.OnVisibleRangeChanged += (fv, lv, cols) =>
            {
                lock (_thumbLock)
                {
                    _gridFirstVis = fv;
                    _gridLastVis = lv;
                    _gridCols = Math.Max(1, cols);
                    EnsureThumbWorkerLocked(Volatile.Read(ref _thumbGen));
                }
            };
            _gridVScroll.Scroll += (s, e) =>
            {
                if (_suppressScrollEvent) return;
                int maxSY = Math.Max(0, _gridCanvas.ContentHeight - Math.Max(1, _gridCanvas.ClientSize.Height));
                _gridCanvas.ScrollY = Math.Max(0, Math.Min(maxSY, e.NewValue));
                _gridCanvas.Invalidate();
            };

            _vScroll = new VScrollBar { Dock = DockStyle.Right, Width = 17, Visible = false, TabStop = false };
            _hScroll = new HScrollBar { Dock = DockStyle.Bottom, Height = 17, Visible = false, TabStop = false };
            _scrollCorner = new Panel { Width = 17, Height = 17, BackColor = SystemColors.Control, Visible = false };

            _canvas = new PdfSplitCanvas { Dock = DockStyle.Fill, BackColor = Color.FromArgb(226, 232, 240) };
            _canvas.OnAddLine += Canvas_AddLine;
            _canvas.OnDeleteLine += Canvas_DeleteLine;
            _canvas.OnMoveLineCommit += Canvas_MoveLineCommit;
            _canvas.OnRotateSlice += Canvas_RotateSlice;
            _canvas.OnDeleteSlice += Canvas_DeleteSlice;
            _canvas.OnRestoreSlice += Canvas_RestoreSlice;
            _canvas.OnCropCommit += Canvas_CropCommit;
            _canvas.OnAnnotationCommit += Canvas_AnnotationCommit;
            _canvas.OnSelectedAnnotationChanged += Canvas_SelectedAnnotationChanged;
            _canvas.OnColorPicked += Canvas_OnColorPicked;
            _canvas.OnWhiteoutSelected += Canvas_OnWhiteoutSelected;
            _canvas.OnAreaCopied += Canvas_OnAreaCopied;
            _canvas.OnImageSelected += Canvas_OnImageSelected;
            _canvas.OnImageRotationChanged += deg => SyncSelectedImageRotationUi(deg);
            _canvas.OnActiveEditPageChanged += Canvas_OnActiveEditPageChanged;
            _canvas.OnExternalImagesDropped += Canvas_OnExternalImagesDropped;
            _canvas.OnExternalPdfDropped += files => HandleExternalFilesDrop(files, Point.Empty, true);
            _canvas.OnImageAction += Canvas_OnImageAction;
            _canvas.StateProvider = GetOrCreateState;
            _canvas.HighResRegionCapturerForPage = CaptureHighResPdfRegion;
            _canvas.CropAll = _chkCropAll.Checked;
            _canvas.OnOpenRequested += PromptOpenPdf;
            _canvas.OnWheelScroll += Canvas_WheelScroll;
            _canvas.OnWheelHScroll += Canvas_WheelHScroll;
            _canvas.OnWheelZoom += Canvas_WheelZoom;
            _canvas.TileDrawer = DrawCachedTileLocked;
            _canvas.Resize += (s, e) =>
            {
                if (_loadedPages.Count > 0 && _slots.Count > 0)
                {
                    if (_fitWidth) RelayoutDocument(true);
                    else UpdateScrollbars();
                }
            };

            _vScroll.Scroll += (s, e) =>
            {
                if (_suppressScrollEvent) return;
                StopSmoothScroll();
                long newDocY = VScrollValueToDocY(e.NewValue);
                long clamped = Math.Max(0L, Math.Min(MaxScrollYLong, newDocY));
                if (clamped != _canvas.ScrollYLong)
                    _scrollDir = clamped > _canvas.ScrollYLong ? 1 : -1;
                _canvas.ScrollYLong = clamped;
                SyncCurrentPageFromScroll();
                EnsureVisibleTilesAndPrefetch();
                _canvas.Invalidate();
            };
            _hScroll.Scroll += (s, e) =>
            {
                if (_suppressScrollEvent) return;
                _smoothActiveX = false;
                int clamped = Math.Max(0, Math.Min(MaxScrollX, e.NewValue));
                _canvas.ScrollX = clamped;
                _canvas.Invalidate();
            };

            viewHost.Controls.Add(_canvas);
            viewHost.Controls.Add(_vScroll);
            viewHost.Controls.Add(_hScroll);
            viewHost.Controls.Add(_scrollCorner);
            viewHost.Controls.Add(_gridCanvas);
            viewHost.Controls.Add(_gridVScroll);

            Controls.Add(viewHost);
            Controls.Add(actionBar);
            Controls.Add(_lblHint);
            Controls.Add(_compressBar);
            Controls.Add(_annotBar);
            Controls.Add(topBar);

            // Drag & Drop support on main window (Split View / empty window)
            DragEnter += (s, e) =>
            {
                if (_gridMode) return; // Grid handles its own precision drop!
                if (e.Data.GetDataPresent(DataFormats.FileDrop))
                {
                    var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                    if (files != null)
                    {
                        foreach (string f in files)
                        {
                            if (PageGridCanvas.IsSupportedExternalFile(f)) { e.Effect = DragDropEffects.Copy; return; }
                        }
                    }
                }
                e.Effect = DragDropEffects.None;
            };
            DragDrop += (s, e) =>
            {
                if (_processing || _gridMode) return;
                var all = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (all == null || all.Length == 0) return;
                HandleExternalFilesDrop(all, new Point(e.X, e.Y), false);
            };

            KeyDown += MainForm_KeyDown;
            Shown += MainForm_Shown;
            FormClosing += (s, e) =>
            {
                _smoothScrollTimer.Stop();
                _smoothScrollTimer.Dispose();
                _thumbRepaintTimer.Stop();
                _thumbRepaintTimer.Dispose();
                _optHoverTimer.Stop();
                _optHoverTimer.Dispose();
                ClearOptDropMenu();
                _optDropMenu.Dispose();
                _fOptReg80.Dispose();
                _fOptBold80.Dispose();
                _fOptReg825.Dispose();
                _fOptBold825.Dispose();
                _fOptReg85.Dispose();
                _fOptBold85.Dispose();
                _fOptBold90.Dispose();
                _fOptTag68.Dispose();
                if (_clipImage != null) { _clipImage.InvalidateCache(); if (_clipImage.RawBitmap != null) try { _clipImage.RawBitmap.Dispose(); } catch { } _clipImage = null; }
                if (_annotHintsPanel != null && _annotHintsPanel.Parent == null) _annotHintsPanel.Dispose();
                if (_annotHintsSep != null && _annotHintsSep.Parent == null) _annotHintsSep.Dispose();
                _toolTip.Dispose();
                DisposeDocAndCache();
            };

            SelectAnnotationTool(AnnotationTool.None);
            UpdateUiState();
        }

        private void AddToolBtn(FlowLayoutPanel host, AnnotationTool tool, string tip)
        {
            var b = new AnnotToolButton(tool, 32, 28) { Margin = new Padding(0, 1, 3, 0) };
            b.Click += (s, e) =>
            {
                if (_processing) return;
                if (_cropMode && tool != AnnotationTool.SelectCut && tool != AnnotationTool.SplitLine) ToggleCropMode();
                // Toggle: clicking the currently selected tool deselects it (returns to neutral None mode)!
                if (_activeTool == tool) SelectAnnotationTool(AnnotationTool.None);
                else SelectAnnotationTool(tool);
            };
            _toolTip.SetToolTip(b, tip);
            _toolButtons.Add(b);
            host.Controls.Add(b);
        }

        private void SelectAnnotationTool(AnnotationTool tool)
        {
            _activeTool = tool;
            if (tool != AnnotationTool.Eraser) _eyedropperActive = false;
            foreach (var b in _toolButtons) b.Selected = (b.Tool == tool);
            _canvas.CommitActiveTextEdit();
            _canvas.SetAnnotationTool(tool, _penColor, _penWidthPts, _hiColor, _hiOpacity, _hiWidthPts,
                _eraserRadiusPts, _textFontFamily, _textFontSizePts, _textBold, _textItalic, _textUnderline,
                _textColor, _tickColor, _crossColor, _stampSizePts);
            _canvas.SetEraserOptions(_eraserMode, _eraserShape, _eraserAutoBg, _eraserColor, _eyedropperActive);
            _canvas.SetAreaOptions(_areaShape, _areaAutoCut, _imgBlendMode, _imgBlendTolerance, _imgFeatherPx);
            RebuildAnnotOptionsPanel();
            UpdateToolHint();
        }

        private void PushToolSettingsToCanvas()
        {
            _canvas.SetAnnotationTool(_activeTool, _penColor, _penWidthPts, _hiColor, _hiOpacity, _hiWidthPts,
                _eraserRadiusPts, _textFontFamily, _textFontSizePts, _textBold, _textItalic, _textUnderline,
                _textColor, _tickColor, _crossColor, _stampSizePts);
            _canvas.SetEraserOptions(_eraserMode, _eraserShape, _eraserAutoBg, _eraserColor, _eyedropperActive);
            _canvas.SetAreaOptions(_areaShape, _areaAutoCut, _imgBlendMode, _imgBlendTolerance, _imgFeatherPx);
        }

        private void UpdateToolHint()
        {
            if (_gridMode || _cropMode) return;
            switch (_activeTool)
            {
                case AnnotationTool.Pen:
                    _lblHint.Text = "Pen Tool: Drag to draw on PDF   •   Hold Shift: Straight line   •   Ctrl+Z: Undo   •   Esc: Back to Select";
                    break;
                case AnnotationTool.Highlighter:
                    _lblHint.Text = "Highlighter: Drag over text (Yellow / Pink + adjustable opacity)   •   Hold Shift: Straight line   •   Esc: Back";
                    break;
                case AnnotationTool.Eraser:
                    if (_eyedropperActive)
                        _lblHint.Text = "Eyedropper: Hover page to preview magnified pixel color   •   Click to pick color   •   Esc: Cancel";
                    else if (_eraserMode == EraserMode.Brush)
                        _lblHint.Text = "Page Eraser Brush: Erase ANY page text/element seamlessly   •   Alt+Click: Pick Color   •   Shift: Straight Line   •   [ / ]: Size";
                    else if (_eraserMode == EraserMode.Box)
                        _lblHint.Text = "Whiteout Box: Drag rectangle over text/area to hide seamlessly   •   Alt+Click: Pick Color   •   Drag corners to resize";
                    else
                        _lblHint.Text = "Annot Eraser: Drag over Pen/Highlighter/Eraser or click Text/Tick/Cross/Box to remove   •   Ctrl+Z: Undo";
                    break;
                case AnnotationTool.Text:
                    _lblHint.Text = "Text Tool: Click anywhere to type   •   Drag box to move smoothly   •   Ctrl+Enter / Click outside: Apply   •   Del: Delete";
                    break;
                case AnnotationTool.Tick:
                    _lblHint.Text = "Tick (✓) Tool: Click anywhere to stamp   •   Drag to move   •   Corner handle to resize   •   Del: Delete   •   Esc: Back";
                    break;
                case AnnotationTool.Cross:
                    _lblHint.Text = "Cross / Cancel (✗) Tool: Click anywhere to stamp   •   Drag to move   •   Corner handle to resize   •   Del: Delete   •   Esc: Back";
                    break;
                case AnnotationTool.SelectArea:
                    _lblHint.Text = "Select Area (M): Drag Rect/Round/Lasso to AUTO-COPY   •   Ctrl+V: Paste on ANY page   •   Drag any image file from PC   •   Arrows: Nudge";
                    break;
                case AnnotationTool.SelectCut:
                    _lblHint.Text = "Select Tool: Click any Text, Signature, Image, Highlighter or Mark to select, move or resize   •   Click icon or Esc to deselect";
                    break;
                case AnnotationTool.SplitLine:
                    _lblHint.Text = "Split Line Tool: Click page to add horizontal Red Cut Line   •   Drag line to adjust   •   Right-click line to delete   •   Esc to deselect";
                    break;
                default:
                    _lblHint.Text = "Neutral Mode (No tool selected)   •   Arrow: Select Items   •   Split Line: Cut Page   •   M: Copy Area   •   E: Eraser   •   Ctrl+S: Save";
                    break;
            }
        }

        private void RebuildAnnotOptionsPanel()
        {
            _syncingOptionsUi = true;
            _optHoverTimer.Stop();
            _optHoverTarget = null;
            _optHoverOpenAction = null;
            _rotTrackBar = null;
            _rotDegBox = null;
            _btnRotReset = null;
            _annotOptions.SuspendLayout();
            // Detach reusable A4 Split Hint controls BEFORE disposing transient option items
            if (_annotHintsPanel != null && _annotHintsPanel.Parent == _annotOptions)
                _annotOptions.Controls.Remove(_annotHintsPanel);
            if (_annotHintsSep != null && _annotHintsSep.Parent == _annotOptions)
                _annotOptions.Controls.Remove(_annotHintsSep);
            if (_annotHintsPanel != null) _annotHintsPanel.Visible = false;
            if (_annotHintsSep != null) _annotHintsSep.Visible = false;
            while (_annotOptions.Controls.Count > 0)
            {
                var ctrl = _annotOptions.Controls[0];
                _annotOptions.Controls.RemoveAt(0);
                ctrl.Dispose();
            }

            int editPage = (_canvas != null && _canvas.EditPageIndex >= 0 && _canvas.EditPageIndex < _loadedPages.Count)
                ? _canvas.EditPageIndex
                : _currentPage;
            AnnotationTool showMode = _activeTool;
            if (showMode == AnnotationTool.SelectCut || showMode == AnnotationTool.None)
            {
                if (_canvas.SelectedTextIndex >= 0) showMode = AnnotationTool.Text;
                else if (_canvas.SelectedImageIndex >= 0) showMode = AnnotationTool.SelectArea;
                else if (_canvas.SelectedWhiteoutIndex >= 0) showMode = AnnotationTool.Eraser;
                else if (_canvas.SelectedSymbolIndex >= 0)
                {
                    var curAnn = (editPage >= 0 && editPage < _loadedPages.Count) ? GetOrCreateState(editPage).Annotations : null;
                    if (curAnn != null && _canvas.SelectedSymbolIndex < curAnn.Symbols.Count)
                        showMode = curAnn.Symbols[_canvas.SelectedSymbolIndex].Kind == StampSymbolKind.Tick ? AnnotationTool.Tick : AnnotationTool.Cross;
                }
                else if (_canvas.SelectedStrokeIndex >= 0)
                {
                    var curAnn = (editPage >= 0 && editPage < _loadedPages.Count) ? GetOrCreateState(editPage).Annotations : null;
                    if (curAnn != null && _canvas.SelectedStrokeIndex < curAnn.Strokes.Count)
                    {
                        var selSt = curAnn.Strokes[_canvas.SelectedStrokeIndex];
                        showMode = selSt.IsEraser ? AnnotationTool.Eraser : (selSt.IsHighlighter ? AnnotationTool.Highlighter : AnnotationTool.Pen);
                    }
                }
            }

            if (showMode == AnnotationTool.Pen)
            {
                AddOptLabel("Color:");
                AddColorSwatches(new[] { Color.FromArgb(15, 23, 42), Color.FromArgb(29, 78, 216), Color.FromArgb(220, 38, 38), Color.FromArgb(22, 163, 74) },
                    _penColor, c =>
                    {
                        _penColor = c;
                        PushToolSettingsToCanvas();
                        _canvas.ApplyStyleToSelectedStroke(c, 1.0f, _penWidthPts, true);
                        RebuildAnnotOptionsPanel();
                    });
                AddOptLabel("Size:");
                var cmb = new ComboBox { Width = 54, DropDownStyle = ComboBoxStyle.DropDownList, Font = _fOptReg85, Margin = new Padding(2, 4, 8, 0), TabStop = false };
                cmb.Items.AddRange(new object[] { "1 pt", "2 pt", "3 pt", "4 pt", "6 pt", "8 pt" });
                cmb.Text = ((int)Math.Round(_penWidthPts)) + " pt";
                if (cmb.SelectedIndex < 0) cmb.SelectedIndex = 1;
                cmb.SelectedIndexChanged += (s, e) =>
                {
                    if (_syncingOptionsUi) return;
                    _penWidthPts = ParseLeadingFloat(cmb.Text, 2f);
                    PushToolSettingsToCanvas();
                    _canvas.ApplyStyleToSelectedStroke(_penColor, 1.0f, _penWidthPts, true);
                };
                _annotOptions.Controls.Add(cmb);
            }
            else if (showMode == AnnotationTool.Highlighter)
            {
                AddOptLabel("Color:");
                AddColorSwatches(new[] { Color.FromArgb(255, 242, 0), Color.FromArgb(255, 64, 180), Color.FromArgb(0, 255, 102) },
                    _hiColor, c =>
                    {
                        _hiColor = c;
                        PushToolSettingsToCanvas();
                        _canvas.ApplyStyleToSelectedStroke(c, _hiOpacity, _hiWidthPts, true);
                        RebuildAnnotOptionsPanel();
                    });
                AddOptLabel("Opacity:");
                var lblPct = new Label { Text = ((int)Math.Round(_hiOpacity * 100f)) + "%", AutoSize = false, Width = 38, TextAlign = ContentAlignment.MiddleLeft, Font = _fOptBold85, ForeColor = Color.FromArgb(30, 41, 59), Margin = new Padding(2, 6, 4, 0) };
                var tb = new TrackBar { Width = 92, Height = 24, AutoSize = false, Minimum = 10, Maximum = 100, Value = Math.Max(10, Math.Min(100, (int)Math.Round(_hiOpacity * 100f))), TickStyle = TickStyle.None, Margin = new Padding(0, 3, 0, 0), TabStop = false };
                tb.MouseDown += (s, e) =>
                {
                    _sliderDragStarted = true;
                    _canvas.BeginStrokeStyleEdit();
                };
                tb.Scroll += (s, e) =>
                {
                    _hiOpacity = tb.Value / 100f;
                    lblPct.Text = tb.Value + "%";
                    PushToolSettingsToCanvas();
                    // Live REAL-TIME opacity preview on selected highlighter stroke!
                    _canvas.ApplyStyleToSelectedStroke(_hiColor, _hiOpacity, _hiWidthPts, false);
                };
                tb.MouseUp += (s, e) =>
                {
                    if (_sliderDragStarted)
                    {
                        _sliderDragStarted = false;
                        _canvas.CommitStrokeStyleEdit();
                    }
                };
                tb.KeyUp += (s, e) =>
                {
                    _hiOpacity = tb.Value / 100f;
                    lblPct.Text = tb.Value + "%";
                    PushToolSettingsToCanvas();
                    _canvas.ApplyStyleToSelectedStroke(_hiColor, _hiOpacity, _hiWidthPts, true);
                };
                _annotOptions.Controls.Add(tb);
                _annotOptions.Controls.Add(lblPct);
                AddOptLabel("Size:");
                var cmb = new ComboBox { Width = 58, DropDownStyle = ComboBoxStyle.DropDownList, Font = _fOptReg85, Margin = new Padding(2, 4, 6, 0), TabStop = false };
                cmb.Items.AddRange(new object[] { "8 pt", "12 pt", "14 pt", "16 pt", "20 pt", "24 pt", "30 pt", "36 pt" });
                cmb.Text = ((int)Math.Round(_hiWidthPts)) + " pt";
                if (cmb.SelectedIndex < 0) cmb.SelectedIndex = 3;
                cmb.SelectedIndexChanged += (s, e) =>
                {
                    if (_syncingOptionsUi) return;
                    _hiWidthPts = ParseLeadingFloat(cmb.Text, 16f);
                    PushToolSettingsToCanvas();
                    _canvas.ApplyStyleToSelectedStroke(_hiColor, _hiOpacity, _hiWidthPts, true);
                };
                _annotOptions.Controls.Add(cmb);
            }
            else if (showMode == AnnotationTool.Eraser)
            {
                bool hasSelWhiteout = (_canvas.SelectedWhiteoutIndex >= 0);
                bool hasSelEraserStroke = false;
                if (_canvas.SelectedStrokeIndex >= 0 && editPage >= 0 && editPage < _loadedPages.Count)
                {
                    var sAnn = GetOrCreateState(editPage).Annotations;
                    if (sAnn != null && _canvas.SelectedStrokeIndex < sAnn.Strokes.Count && sAnn.Strokes[_canvas.SelectedStrokeIndex].IsEraser)
                        hasSelEraserStroke = true;
                }

                var pageAnn = (editPage >= 0 && editPage < _loadedPages.Count) ? GetOrCreateState(editPage).Annotations : null;
                bool flatOn = (pageAnn != null && pageAnn.FlattenRedacted);

                // Minimalist Single Mode Dropdown (Hover or Click!): Brush ● / Brush ■ / Whiteout Box / Annot / Redact
                string erModeLabel = _eraserMode == EraserMode.Brush
                    ? (_eraserShape == EraserShape.Square ? "Brush ■ ▾" : "Brush ● ▾")
                    : (_eraserMode == EraserMode.Box ? "Whiteout Box ▾" : "Annot Eraser ▾");
                if (flatOn) erModeLabel = "🔒 " + erModeLabel;

                var btnErMode = MakeOptDropPill(erModeLabel,
                    flatOn ? Color.FromArgb(254, 242, 242) : Color.FromArgb(219, 234, 254),
                    flatOn ? Color.FromArgb(185, 28, 28) : Color.FromArgb(29, 78, 216),
                    flatOn ? Color.FromArgb(220, 38, 38) : Color.FromArgb(37, 99, 235));
                Action<Button> openErMenu = target =>
                {
                    ClearOptDropMenu();
                    AddCheckMenuItem("●  Brush (Round) — Erase page text/elements", _eraserMode == EraserMode.Brush && _eraserShape == EraserShape.Round, () =>
                    { _eraserMode = EraserMode.Brush; _eraserShape = EraserShape.Round; _eyedropperActive = false; PushToolSettingsToCanvas(); RebuildAnnotOptionsPanel(); UpdateToolHint(); });
                    AddCheckMenuItem("■  Brush (Square) — Clean straight edges", _eraserMode == EraserMode.Brush && _eraserShape == EraserShape.Square, () =>
                    { _eraserMode = EraserMode.Brush; _eraserShape = EraserShape.Square; _eyedropperActive = false; PushToolSettingsToCanvas(); RebuildAnnotOptionsPanel(); UpdateToolHint(); });
                    AddCheckMenuItem("▭  Whiteout Box — Drag rectangle to cover area", _eraserMode == EraserMode.Box, () =>
                    { _eraserMode = EraserMode.Box; _eyedropperActive = false; PushToolSettingsToCanvas(); RebuildAnnotOptionsPanel(); UpdateToolHint(); });
                    AddCheckMenuItem("✕  Annot Eraser — Remove Pen / Highlight / Text", _eraserMode == EraserMode.Annot, () =>
                    { _eraserMode = EraserMode.Annot; _eyedropperActive = false; PushToolSettingsToCanvas(); RebuildAnnotOptionsPanel(); UpdateToolHint(); });
                    _optDropMenu.Items.Add(new ToolStripSeparator());
                    AddCheckMenuItem("🔒  Permanent Redact (Flatten page at 240 DPI on Save)", flatOn, () =>
                    {
                        if (_processing || editPage < 0 || editPage >= _loadedPages.Count) return;
                        var st = GetOrCreateState(editPage);
                        if (!st.Annotations.FlattenRedacted)
                        {
                            var dr = MessageBox.Show(this,
                                "Permanent Redact Mode ON karein?\n\nSave karte waqt is page ko 240 DPI crisp image me flatten kar diya jayega taaki mitaye hue PDF text ko koi copy, select ya search na kar sake.\n\n• Baaki sabhi pages 100% lossless vector rahenge.\n• Jab tak save na karein tab tak Ctrl+Z Undo chalta rahega.",
                                "Permanent Redact (Adobe Style)", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                            if (dr != DialogResult.Yes) return;
                            PushUndoSnapshot(editPage, st);
                            st.Annotations.FlattenRedacted = true;
                            SetStatus("Permanent Redact ON — this page will flatten at 240 DPI on Save", Color.FromArgb(185, 28, 28));
                        }
                        else
                        {
                            PushUndoSnapshot(editPage, st);
                            st.Annotations.FlattenRedacted = false;
                            SetStatus("Permanent Redact OFF — lossless vector erase mode", Color.FromArgb(51, 65, 85));
                        }
                        RebuildAnnotOptionsPanel();
                        UpdateUiState();
                    });
                    _optDropMenu.Show(target, new Point(0, target.Height + 2));
                };
                WireHoverMenu(btnErMode, openErMenu);
                _toolTip.SetToolTip(btnErMode, "Eraser Mode (Hover or Click) — Brush, Whiteout Box, Annot Eraser & Permanent Redact");
                _annotOptions.Controls.Add(btnErMode);

                bool showColorControls = (_eraserMode != EraserMode.Annot) || hasSelWhiteout || hasSelEraserStroke;
                if (showColorControls)
                {
                    if (_eraserAutoBg && !hasSelWhiteout && !hasSelEraserStroke && _canvas != null)
                        _eraserColor = _canvas.SamplePageBackgroundColor();

                    var btnAuto = MakeOptPill("Auto BG", _eraserAutoBg, 0,
                        Color.FromArgb(220, 252, 231), Color.FromArgb(21, 128, 61), Color.FromArgb(22, 163, 74));
                    btnAuto.Margin = new Padding(4, 3, 4, 0);
                    btnAuto.Click += (s, e) =>
                    {
                        _eraserAutoBg = !_eraserAutoBg;
                        _eyedropperActive = false;
                        if (_eraserAutoBg)
                        {
                            Color autoC = _canvas.SamplePageBackgroundColor();
                            _eraserColor = autoC;
                            _canvas.ApplyColorToSelectedEraser(autoC, true);
                        }
                        PushToolSettingsToCanvas();
                        RebuildAnnotOptionsPanel();
                        UpdateToolHint();
                    };
                    _toolTip.SetToolTip(btnAuto, "Auto-Match Page Background — Automatically detects & matches exact paper/cell color!");
                    _annotOptions.Controls.Add(btnAuto);

                    var btnPalette = new ColorPaletteButton(28, 24)
                    {
                        ActiveColor = _eraserColor,
                        AutoMode = _eraserAutoBg,
                        Margin = new Padding(0, 3, 3, 0)
                    };
                    btnPalette.Click += (s, e) =>
                    {
                        using (var cd = new ColorDialog { Color = _eraserColor, FullOpen = true })
                        {
                            if (cd.ShowDialog(this) == DialogResult.OK)
                            {
                                _eraserAutoBg = false;
                                _eraserColor = cd.Color;
                                _eyedropperActive = false;
                                _canvas.ApplyColorToSelectedEraser(cd.Color, true);
                                PushToolSettingsToCanvas();
                                RebuildAnnotOptionsPanel();
                                UpdateToolHint();
                            }
                        }
                    };
                    _toolTip.SetToolTip(btnPalette, string.Format("Choose Color — Active: #{0:X2}{1:X2}{2:X2}{3}",
                        _eraserColor.R, _eraserColor.G, _eraserColor.B, _eraserAutoBg ? " [Auto BG]" : ""));
                    _annotOptions.Controls.Add(btnPalette);

                    var btnPick = new EyedropperButton(28, 24)
                    {
                        Active = _eyedropperActive,
                        TipColor = _eraserColor,
                        Margin = new Padding(0, 3, 4, 0)
                    };
                    btnPick.Click += (s, e) =>
                    {
                        _eyedropperActive = !_eyedropperActive;
                        if (_activeTool != AnnotationTool.Eraser) SelectAnnotationTool(AnnotationTool.Eraser);
                        PushToolSettingsToCanvas();
                        RebuildAnnotOptionsPanel();
                        UpdateToolHint();
                    };
                    _toolTip.SetToolTip(btnPick, "Eyedropper — Pick exact color from PDF page (Alt + Click)");
                    _annotOptions.Controls.Add(btnPick);
                }

                // Compact Brush Size dropdown
                if (_eraserMode == EraserMode.Brush || _eraserMode == EraserMode.Annot || hasSelEraserStroke)
                {
                    var cmb = new ComboBox { Width = 54, DropDownStyle = ComboBoxStyle.DropDown, Font = _fOptReg825, Margin = new Padding(2, 4, 4, 0), TabStop = false };
                    cmb.Items.AddRange(new object[] { "6", "10", "14", "18", "26", "36", "50", "72" });
                    cmb.Text = ((int)Math.Round(_eraserRadiusPts)).ToString(CultureInfo.InvariantCulture);
                    bool suppressErLost = false;
                    Action commitSz = () =>
                    {
                        if (_syncingOptionsUi) return;
                        float val = ParseLeadingFloat(cmb.Text.Trim(), _eraserRadiusPts);
                        if (val >= 2f && val <= 200f && Math.Abs(val - _eraserRadiusPts) >= 0.05f)
                        {
                            _eraserRadiusPts = val;
                            PushToolSettingsToCanvas();
                            if (hasSelEraserStroke) _canvas.ApplyStyleToSelectedStroke(_eraserColor, 1.0f, val, true);
                        }
                    };
                    cmb.SelectedIndexChanged += (s, e) => commitSz();
                    cmb.KeyDown += (s, e) =>
                    {
                        if (e.KeyCode == Keys.Enter)
                        {
                            e.SuppressKeyPress = true;
                            suppressErLost = true;
                            try { commitSz(); _canvas.Focus(); }
                            finally { suppressErLost = false; }
                        }
                    };
                    cmb.LostFocus += (s, e) => { if (!suppressErLost) commitSz(); };
                    _toolTip.SetToolTip(cmb, "Eraser Size in pt (Shortcuts: [ smaller, ] bigger)");
                    _annotOptions.Controls.Add(cmb);
                }

                // Compact Clear button
                if (_eraserMode == EraserMode.Annot)
                {
                    var btnClr = MakeOptPill("Clear Ink", false, 0, Color.FromArgb(254, 242, 242), Color.FromArgb(185, 28, 28), Color.FromArgb(220, 38, 38));
                    btnClr.ForeColor = Color.FromArgb(185, 28, 28);
                    btnClr.BackColor = Color.FromArgb(254, 242, 242);
                    btnClr.Enabled = (pageAnn != null && pageAnn.HasInk);
                    btnClr.Click += (s, e) =>
                    {
                        if (_processing || editPage < 0 || editPage >= _loadedPages.Count) return;
                        var st = GetOrCreateState(editPage);
                        if (!st.Annotations.HasInk) return;
                        PushUndoSnapshot(editPage, st);
                        st.Annotations.ClearInk();
                        _canvas.RefreshEditState(st);
                        RebuildAnnotOptionsPanel();
                        UpdateUiState();
                    };
                    _annotOptions.Controls.Add(btnClr);
                }
                else
                {
                    var btnClrEr = MakeOptPill("Clear", false, 0, Color.FromArgb(254, 242, 242), Color.FromArgb(185, 28, 28), Color.FromArgb(220, 38, 38));
                    btnClrEr.ForeColor = Color.FromArgb(185, 28, 28);
                    btnClrEr.BackColor = Color.FromArgb(254, 242, 242);
                    btnClrEr.Enabled = (pageAnn != null && pageAnn.HasErasers);
                    btnClrEr.Click += (s, e) =>
                    {
                        if (_processing || editPage < 0 || editPage >= _loadedPages.Count) return;
                        var st = GetOrCreateState(editPage);
                        if (!st.Annotations.HasErasers) return;
                        PushUndoSnapshot(editPage, st);
                        st.Annotations.ClearErasers();
                        _canvas.RefreshEditState(st);
                        RebuildAnnotOptionsPanel();
                        UpdateUiState();
                    };
                    _annotOptions.Controls.Add(btnClrEr);
                }
            }
            else if (showMode == AnnotationTool.Text)
            {
                EmbeddedFontRegistry.EnsureLoaded();
                var baseFonts = new string[] { "Arial", "Calibri", "Times New Roman", "Segoe UI", "Courier New", "Mangal" };
                var hwFonts = EmbeddedFontRegistry.HandwritingFontNames;
                var allFontItems = new string[baseFonts.Length + hwFonts.Length];
                Array.Copy(baseFonts, 0, allFontItems, 0, baseFonts.Length);
                Array.Copy(hwFonts, 0, allFontItems, baseFonts.Length, hwFonts.Length);
                int hwStartIdx = baseFonts.Length;

                var cmbFont = new ComboBox
                {
                    Width = 148,
                    DropDownWidth = 248,
                    DropDownStyle = ComboBoxStyle.DropDownList,
                    DrawMode = DrawMode.OwnerDrawFixed,
                    ItemHeight = 25,
                    Font = _fOptReg85,
                    Margin = new Padding(0, 4, 4, 0),
                    TabStop = false,
                    MaxDropDownItems = 14
                };
                for (int i = 0; i < allFontItems.Length; i++) cmbFont.Items.Add(allFontItems[i]);
                cmbFont.DrawItem += (s, ev) =>
                {
                    if (ev.Index < 0 || ev.Index >= cmbFont.Items.Count) return;
                    string fName = cmbFont.Items[ev.Index].ToString();
                    bool isDropItem = (ev.State & DrawItemState.ComboBoxEdit) == 0;
                    bool isSelected = (ev.State & DrawItemState.Selected) == DrawItemState.Selected;
                    bool isHw = (ev.Index >= hwStartIdx);

                    ev.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    ev.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    Color bg = isSelected ? Color.FromArgb(219, 234, 254) : Color.White;
                    using (var bgBr = new SolidBrush(bg)) ev.Graphics.FillRectangle(bgBr, ev.Bounds);

                    if (isDropItem && ev.Index == hwStartIdx)
                    {
                        using (var sepPen = new Pen(Color.FromArgb(203, 213, 225), 1f))
                            ev.Graphics.DrawLine(sepPen, ev.Bounds.Left + 6, ev.Bounds.Top, ev.Bounds.Right - 6, ev.Bounds.Top);
                    }

                    var tmpTa = new TextAnnotation
                    {
                        FontFamily = fName,
                        FontSizePts = isDropItem ? (isHw ? 15.5f : 12.5f) : (isHw ? 13.0f : 11.5f)
                    };
                    Color fg = isSelected ? Color.FromArgb(29, 78, 216) : Color.FromArgb(15, 23, 42);
                    using (var pf = tmpTa.CreateFont(1.0f))
                    using (var fgBr = new SolidBrush(fg))
                    using (var sf = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                    {
                        int rightPad = (isDropItem && isHw) ? 74 : 4;
                        var textR = new Rectangle(ev.Bounds.Left + 6, ev.Bounds.Top, Math.Max(10, ev.Bounds.Width - 6 - rightPad), ev.Bounds.Height);
                        ev.Graphics.DrawString(fName, pf, fgBr, textR, sf);
                    }

                    if (isDropItem && isHw)
                    {
                        using (var tagBr = new SolidBrush(isSelected ? Color.FromArgb(37, 99, 235) : Color.FromArgb(100, 116, 139)))
                        using (var tagSf = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
                        {
                            var tagR = new Rectangle(ev.Bounds.Right - 76, ev.Bounds.Top, 70, ev.Bounds.Height);
                            ev.Graphics.DrawString("Handwriting", _fOptTag68, tagBr, tagR, tagSf);
                        }
                    }
                };

                int fi = cmbFont.FindStringExact(_textFontFamily);
                cmbFont.SelectedIndex = fi >= 0 ? fi : 0;
                cmbFont.SelectedIndexChanged += (s, e) =>
                {
                    if (_syncingOptionsUi) return;
                    _textFontFamily = cmbFont.Text;
                    ApplyTextStyleChange();
                };
                _toolTip.SetToolTip(cmbFont, "Font Family — Includes 6 real Handwriting fonts");
                _annotOptions.Controls.Add(cmbFont);

                // Editable dropdown: choose preset OR type ANY custom font size!
                var cmbSz = new ComboBox { Width = 54, DropDownStyle = ComboBoxStyle.DropDown, Font = _fOptReg85, Margin = new Padding(0, 4, 5, 0), TabStop = false };
                cmbSz.Items.AddRange(new object[] { "8", "9", "10", "11", "12", "14", "16", "18", "20", "24", "28", "36", "48", "72" });
                cmbSz.Text = ((int)Math.Round(_textFontSizePts)).ToString(CultureInfo.InvariantCulture);
                bool suppressFsLost = false;
                Action commitFontSize = () =>
                {
                    if (_syncingOptionsUi) return;
                    float val;
                    if (float.TryParse(cmbSz.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out val) && val >= 5f && val <= 200f && Math.Abs(val - _textFontSizePts) >= 0.05f)
                    {
                        _textFontSizePts = val;
                        ApplyTextStyleChange();
                    }
                };
                cmbSz.SelectedIndexChanged += (s, e) => commitFontSize();
                cmbSz.KeyDown += (s, e) =>
                {
                    if (e.KeyCode == Keys.Enter)
                    {
                        e.SuppressKeyPress = true;
                        suppressFsLost = true;
                        try { commitFontSize(); _canvas.Focus(); }
                        finally { suppressFsLost = false; }
                    }
                };
                cmbSz.LostFocus += (s, e) => { if (!suppressFsLost) commitFontSize(); };
                _toolTip.SetToolTip(cmbSz, "Font size (pick or type custom size 5–200)");
                _annotOptions.Controls.Add(cmbSz);

                var btnB = MakeStyleToggle("B", FontStyle.Bold, _textBold);
                btnB.Click += (s, e) => { _textBold = !_textBold; StyleToggleRefresh(btnB, _textBold); ApplyTextStyleChange(); };
                _toolTip.SetToolTip(btnB, "Bold");
                _annotOptions.Controls.Add(btnB);

                var btnI = MakeStyleToggle("I", FontStyle.Italic, _textItalic);
                btnI.Click += (s, e) => { _textItalic = !_textItalic; StyleToggleRefresh(btnI, _textItalic); ApplyTextStyleChange(); };
                _toolTip.SetToolTip(btnI, "Italic");
                _annotOptions.Controls.Add(btnI);

                var btnU = MakeStyleToggle("U", FontStyle.Underline, _textUnderline);
                btnU.Click += (s, e) => { _textUnderline = !_textUnderline; StyleToggleRefresh(btnU, _textUnderline); ApplyTextStyleChange(); };
                _toolTip.SetToolTip(btnU, "Underline");
                _annotOptions.Controls.Add(btnU);

                AddColorSwatches(new[] { Color.FromArgb(15, 23, 42), Color.FromArgb(29, 78, 216), Color.FromArgb(220, 38, 38), Color.FromArgb(22, 163, 74) },
                    _textColor, c => { _textColor = c; ApplyTextStyleChange(); RebuildAnnotOptionsPanel(); });
            }
            else if (showMode == AnnotationTool.SelectArea)
            {
                // 1) ONE Clean Shape & Cut Dropdown (Hover OR Click to open!)
                if (_activeTool == AnnotationTool.SelectArea)
                {
                    string shapeText = _areaShape == AreaSelectShape.Round ? "Round"
                        : (_areaShape == AreaSelectShape.Lasso ? "Lasso" : "Rectangle");
                    string pillText = _areaAutoCut ? (shapeText + " · Cut ▾") : (shapeText + " ▾");
                    var btnShapeDrop = MakeOptDropPill(pillText,
                        _areaAutoCut ? Color.FromArgb(254, 242, 242) : Color.FromArgb(219, 234, 254),
                        _areaAutoCut ? Color.FromArgb(185, 28, 28) : Color.FromArgb(29, 78, 216),
                        _areaAutoCut ? Color.FromArgb(220, 38, 38) : Color.FromArgb(37, 99, 235));
                    Action<Button> openShapeMenu = target =>
                    {
                        ClearOptDropMenu();
                        AddCheckMenuItem("▭  Rectangle  —  Auto-copy area", _areaShape == AreaSelectShape.Rect, () =>
                        { _areaShape = AreaSelectShape.Rect; PushToolSettingsToCanvas(); RebuildAnnotOptionsPanel(); });
                        AddCheckMenuItem("◯  Round / Oval  —  Circular seal / stamp", _areaShape == AreaSelectShape.Round, () =>
                        { _areaShape = AreaSelectShape.Round; PushToolSettingsToCanvas(); RebuildAnnotOptionsPanel(); });
                        AddCheckMenuItem("✎  Custom Lasso  —  Freehand shape", _areaShape == AreaSelectShape.Lasso, () =>
                        { _areaShape = AreaSelectShape.Lasso; PushToolSettingsToCanvas(); RebuildAnnotOptionsPanel(); });
                        _optDropMenu.Items.Add(new ToolStripSeparator());
                        AddCheckMenuItem("✂  Auto-Cut original spot (with Auto-BG erase)", _areaAutoCut, () =>
                        { _areaAutoCut = !_areaAutoCut; PushToolSettingsToCanvas(); RebuildAnnotOptionsPanel(); });
                        _optDropMenu.Show(target, new Point(0, target.Height + 2));
                    };
                    WireHoverMenu(btnShapeDrop, openShapeMenu);
                    _toolTip.SetToolTip(btnShapeDrop, "Selection Shape (Hover or Click) — Rectangle, Round, Custom Lasso & Auto-Cut");
                    _annotOptions.Controls.Add(btnShapeDrop);
                }

                // 2) ONE Clean Seamless Blend Dropdown (Auto / Match / Normal + Strength presets!)
                string blendText = _imgBlendMode == ImageBlendMode.AutoKnockout
                    ? ("Blend: Auto " + _imgBlendTolerance + "% ▾")
                    : (_imgBlendMode == ImageBlendMode.BgMatch
                        ? ("Blend: Match " + _imgBlendTolerance + "% ▾")
                        : "Blend: Normal ▾");
                var btnBlendDrop = MakeOptDropPill(blendText,
                    _imgBlendMode == ImageBlendMode.Normal ? Color.FromArgb(248, 250, 252) : Color.FromArgb(236, 253, 245),
                    _imgBlendMode == ImageBlendMode.Normal ? Color.FromArgb(51, 65, 85) : Color.FromArgb(4, 120, 87),
                    _imgBlendMode == ImageBlendMode.Normal ? Color.FromArgb(203, 213, 225) : Color.FromArgb(16, 185, 129));
                Action<Button> openBlendMenu = target =>
                {
                    ClearOptDropMenu();
                    AddCheckMenuItem("Auto Blend  —  Transparent paper (Stamps / Text)", _imgBlendMode == ImageBlendMode.AutoKnockout, () =>
                    { _imgBlendMode = ImageBlendMode.AutoKnockout; ApplyImageBlendToSelected(true); RebuildAnnotOptionsPanel(); });
                    AddCheckMenuItem("BG Match  —  Re-tint background to page color", _imgBlendMode == ImageBlendMode.BgMatch, () =>
                    { _imgBlendMode = ImageBlendMode.BgMatch; ApplyImageBlendToSelected(true); RebuildAnnotOptionsPanel(); });
                    AddCheckMenuItem("Normal  —  Original untouched pixels (Photos)", _imgBlendMode == ImageBlendMode.Normal, () =>
                    { _imgBlendMode = ImageBlendMode.Normal; ApplyImageBlendToSelected(true); RebuildAnnotOptionsPanel(); });
                    if (_imgBlendMode != ImageBlendMode.Normal)
                    {
                        _optDropMenu.Items.Add(new ToolStripSeparator());
                        var hdr = new ToolStripMenuItem("Blend Strength:") { Enabled = false };
                        hdr.Font = _fOptBold80;
                        _optDropMenu.Items.Add(hdr);
                        int[] presets = new int[] { 12, 24, 36, 48 };
                        string[] pNames = new string[] { "Light (12%)", "Normal (24%)", "Strong (36%)", "Max (48%)" };
                        for (int i = 0; i < presets.Length; i++)
                        {
                            int val = presets[i];
                            AddCheckMenuItem("    " + pNames[i], Math.Abs(_imgBlendTolerance - val) <= 4, () =>
                            { _imgBlendTolerance = val; ApplyImageBlendToSelected(true); RebuildAnnotOptionsPanel(); });
                        }
                    }
                    _optDropMenu.Show(target, new Point(0, target.Height + 2));
                };
                WireHoverMenu(btnBlendDrop, openBlendMenu);
                _toolTip.SetToolTip(btnBlendDrop, "Background Blending (Hover or Click) — Makes pasted images/signatures blend invisibly!");
                _annotOptions.Controls.Add(btnBlendDrop);

                // 3) Selected Image vs Signature toggle + Smooth Precision Rotation + Signature-ONLY Ink controls!
                ImageAnnotation selIm = null;
                if (_canvas.SelectedImageIndex >= 0 && editPage >= 0 && editPage < _loadedPages.Count)
                {
                    var curAnn = GetOrCreateState(editPage).Annotations;
                    if (curAnn != null && _canvas.SelectedImageIndex < curAnn.Images.Count)
                        selIm = curAnn.Images[_canvas.SelectedImageIndex];
                }
                if (selIm != null)
                {
                    // Smooth full-control Rotation bar (-180° .. +180°, 0.1° precision via box or on-canvas handle!)
                    AddOptLabel("Rot:");
                    var btnRotMinus = MakeOptPill("−", false, 24);
                    btnRotMinus.MinimumSize = new Size(24, 24);
                    btnRotMinus.Padding = Padding.Empty;
                    btnRotMinus.Margin = new Padding(0, 3, 2, 0);
                    btnRotMinus.Click += (s, e) =>
                    {
                        float step = (ModifierKeys & Keys.Shift) == Keys.Shift ? 0.5f : 1.0f;
                        ApplyRotationDegToSelectedImage(selIm.RotationDeg - step, true);
                    };
                    _toolTip.SetToolTip(btnRotMinus, "Rotate -1° (Hold Shift: -0.5° fine step)");
                    _annotOptions.Controls.Add(btnRotMinus);

                    int initSlider = Math.Max(-180, Math.Min(180, (int)Math.Round(selIm.RotationDeg)));
                    var tbRot = new TrackBar
                    {
                        Width = 72,
                        Height = 24,
                        AutoSize = false,
                        Minimum = -180,
                        Maximum = 180,
                        SmallChange = 1,
                        LargeChange = 15,
                        Value = initSlider,
                        TickStyle = TickStyle.None,
                        Margin = new Padding(0, 3, 2, 0),
                        TabStop = false
                    };
                    _rotTrackBar = tbRot;
                    tbRot.MouseDown += (s, e) =>
                    {
                        _sliderDragStarted = true;
                        _canvas.BeginImageEdit();
                    };
                    tbRot.Scroll += (s, e) =>
                    {
                        if (_syncingRotUi) return;
                        if (_sliderDragStarted)
                        {
                            _canvas.ApplyRotationToSelectedImage(tbRot.Value, false);
                            SyncSelectedImageRotationUi(tbRot.Value);
                        }
                        else
                        {
                            // Mouse-wheel scroll on TrackBar without MouseDown: push undo & mark dirty!
                            ApplyRotationDegToSelectedImage(tbRot.Value, true);
                        }
                    };
                    tbRot.MouseUp += (s, e) =>
                    {
                        if (_sliderDragStarted)
                        {
                            _sliderDragStarted = false;
                            _canvas.CommitImageEdit();
                        }
                    };
                    tbRot.KeyUp += (s, e) =>
                    {
                        if (_syncingRotUi) return;
                        ApplyRotationDegToSelectedImage(tbRot.Value, true);
                    };
                    _toolTip.SetToolTip(tbRot, "Smooth Free Rotation (-180° to +180°) — Or drag blue handle above image (Ctrl: ultra-fine, Shift: 15° snap)");
                    _annotOptions.Controls.Add(tbRot);

                    var txtDeg = new TextBox
                    {
                        Width = 48,
                        Height = 22,
                        TextAlign = HorizontalAlignment.Center,
                        BorderStyle = BorderStyle.FixedSingle,
                        Font = _fOptBold825,
                        ForeColor = Color.FromArgb(30, 41, 59),
                        BackColor = Color.FromArgb(248, 250, 252),
                        Text = FormatAngleText(selIm.RotationDeg),
                        Margin = new Padding(0, 4, 2, 0),
                        TabStop = false
                    };
                    _rotDegBox = txtDeg;
                    bool suppressDegLost = false;
                    Action commitDegText = () =>
                    {
                        if (_syncingOptionsUi || _syncingRotUi || _cancelingRotDeg) return;
                        string raw = txtDeg.Text.Trim().Replace("°", "").Trim();
                        float parsed;
                        if (float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed))
                        {
                            ApplyRotationDegToSelectedImage(parsed, true);
                        }
                        else
                        {
                            SyncSelectedImageRotationUi(selIm.RotationDeg);
                        }
                    };
                    txtDeg.GotFocus += (s, e) => txtDeg.SelectAll();
                    txtDeg.KeyDown += (s, e) =>
                    {
                        if (e.KeyCode == Keys.Enter)
                        {
                            e.SuppressKeyPress = true;
                            suppressDegLost = true;
                            try { commitDegText(); _canvas.Focus(); }
                            finally { suppressDegLost = false; }
                        }
                        else if (e.KeyCode == Keys.Escape)
                        {
                            e.SuppressKeyPress = true;
                            _cancelingRotDeg = true;
                            try
                            {
                                txtDeg.Text = FormatAngleText(selIm.RotationDeg);
                                _canvas.Focus();
                            }
                            finally
                            {
                                _cancelingRotDeg = false;
                            }
                        }
                    };
                    txtDeg.LostFocus += (s, e) => { if (!suppressDegLost) commitDegText(); };
                    _toolTip.SetToolTip(txtDeg, "Type exact angle in degrees (-180 to +180, e.g. 2.5 or -14.2) and press Enter");
                    _annotOptions.Controls.Add(txtDeg);

                    var btnRotPlus = MakeOptPill("+", false, 24);
                    btnRotPlus.MinimumSize = new Size(24, 24);
                    btnRotPlus.Padding = Padding.Empty;
                    btnRotPlus.Margin = new Padding(0, 3, 2, 0);
                    btnRotPlus.Click += (s, e) =>
                    {
                        float step = (ModifierKeys & Keys.Shift) == Keys.Shift ? 0.5f : 1.0f;
                        ApplyRotationDegToSelectedImage(selIm.RotationDeg + step, true);
                    };
                    _toolTip.SetToolTip(btnRotPlus, "Rotate +1° (Hold Shift: +0.5° fine step)");
                    _annotOptions.Controls.Add(btnRotPlus);

                    bool isRotated = Math.Abs(selIm.RotationDeg) >= 0.05f;
                    var btnRotReset = MakeOptPill("0°", isRotated, 28,
                        Color.FromArgb(239, 246, 255), Color.FromArgb(29, 78, 216), Color.FromArgb(147, 197, 253));
                    btnRotReset.MinimumSize = new Size(28, 24);
                    btnRotReset.Padding = new Padding(4, 0, 4, 0);
                    btnRotReset.Margin = new Padding(0, 3, 4, 0);
                    btnRotReset.Enabled = isRotated;
                    btnRotReset.Click += (s, e) => ApplyRotationDegToSelectedImage(0f, true);
                    _toolTip.SetToolTip(btnRotReset, "Reset rotation to 0°");
                    _rotDegBox.ForeColor = isRotated ? Color.FromArgb(29, 78, 216) : Color.FromArgb(51, 65, 85);
                    _btnRotReset = btnRotReset;
                    _annotOptions.Controls.Add(btnRotReset);

                    bool isSig = selIm.IsSignature;
                    var btnModeToggle = MakeOptDropPill(isSig ? "✍ Sig ▾" : "🖼 Img ▾",
                        isSig ? Color.FromArgb(238, 242, 255) : Color.FromArgb(248, 250, 252),
                        isSig ? Color.FromArgb(67, 56, 202) : Color.FromArgb(51, 65, 85),
                        isSig ? Color.FromArgb(129, 140, 248) : Color.FromArgb(203, 213, 225));
                    btnModeToggle.Margin = new Padding(2, 3, 2, 0);
                    Action<Button> openTypeMenu = target =>
                    {
                        ClearOptDropMenu();
                        AddCheckMenuItem("✍  Signature Mode  —  Unlock Ink Color, Dark & Thickness (BG untouched)", isSig, () =>
                        {
                            _canvas.ApplySignatureStyleToSelectedImage(true, selIm.RecolorInk, selIm.InkColor, selIm.InkDarkness, selIm.InkThickness, true);
                            RebuildAnnotOptionsPanel();
                        });
                        AddCheckMenuItem("🖼  Image / Photo Mode  —  Keep original photo colors", !isSig, () =>
                        {
                            _canvas.ApplySignatureStyleToSelectedImage(false, false, selIm.InkColor, 0, 0, true);
                            RebuildAnnotOptionsPanel();
                        });
                        _optDropMenu.Show(target, new Point(0, target.Height + 2));
                    };
                    WireHoverMenu(btnModeToggle, openTypeMenu);
                    _toolTip.SetToolTip(btnModeToggle, "Switch between Signature Mode (dynamic ink color + thickness) and normal Image Mode");
                    _annotOptions.Controls.Add(btnModeToggle);

                    if (isSig)
                    {
                        // Signature-ONLY Dynamic Ink Color Swatches (BG NEVER changes!)
                        AddOptLabel("Ink:");
                        var btnOrig = MakeOptPill("Orig", !selIm.RecolorInk, 0,
                            Color.FromArgb(226, 232, 240), Color.FromArgb(15, 23, 42), Color.FromArgb(71, 85, 105));
                        btnOrig.Margin = new Padding(0, 3, 2, 0);
                        btnOrig.Click += (s, e) =>
                        {
                            _canvas.ApplySignatureStyleToSelectedImage(true, false, selIm.InkColor, selIm.InkDarkness, selIm.InkThickness, true);
                            RebuildAnnotOptionsPanel();
                        };
                        _toolTip.SetToolTip(btnOrig, "Keep original signature ink color");
                        _annotOptions.Controls.Add(btnOrig);

                        Color[] inkSwatches = new[]
                        {
                            Color.FromArgb(15, 23, 42),    // Deep Black
                            Color.FromArgb(30, 58, 138),   // Royal Blue
                            Color.FromArgb(0, 71, 171),    // Ballpoint Blue
                            Color.FromArgb(220, 38, 38)    // Red Ink
                        };
                        Color activeInk = selIm.RecolorInk ? selIm.InkColor : Color.Transparent;
                        AddColorSwatches(inkSwatches, activeInk, c =>
                        {
                            _canvas.ApplySignatureStyleToSelectedImage(true, true, c, selIm.InkDarkness, selIm.InkThickness, true);
                            RebuildAnnotOptionsPanel();
                        });

                        var btnInkPicker = new ColorPaletteButton(26, 24)
                        {
                            ActiveColor = selIm.RecolorInk ? selIm.InkColor : Color.FromArgb(30, 58, 138),
                            AutoMode = false,
                            Margin = new Padding(1, 3, 4, 0)
                        };
                        btnInkPicker.Click += (s, e) =>
                        {
                            using (var cd = new ColorDialog { Color = selIm.RecolorInk ? selIm.InkColor : Color.FromArgb(30, 58, 138), FullOpen = true })
                            {
                                if (cd.ShowDialog(this) == DialogResult.OK)
                                {
                                    _canvas.ApplySignatureStyleToSelectedImage(true, true, cd.Color, selIm.InkDarkness, selIm.InkThickness, true);
                                    RebuildAnnotOptionsPanel();
                                }
                            }
                        };
                        _toolTip.SetToolTip(btnInkPicker, "Pick ANY dynamic signature ink color (Background NEVER changes!)");
                        _annotOptions.Controls.Add(btnInkPicker);

                        // Signature Darkness / Lightness (Dark / Halka)
                        string toneLbl = selIm.InkDarkness == 0 ? "Tone: Normal ▾"
                            : (selIm.InkDarkness > 0 ? ("Dark +" + selIm.InkDarkness + " ▾") : ("Light " + selIm.InkDarkness + " ▾"));
                        var btnTone = MakeOptDropPill(toneLbl,
                            selIm.InkDarkness == 0 ? Color.FromArgb(248, 250, 252) : Color.FromArgb(239, 246, 255),
                            selIm.InkDarkness == 0 ? Color.FromArgb(51, 65, 85) : Color.FromArgb(29, 78, 216),
                            selIm.InkDarkness == 0 ? Color.FromArgb(203, 213, 225) : Color.FromArgb(147, 197, 253));
                        btnTone.Margin = new Padding(2, 3, 2, 0);
                        Action<Button> openToneMenu = target =>
                        {
                            ClearOptDropMenu();
                            int[] dVals = new int[] { -40, -20, 0, 25, 55, 85, 100 };
                            string[] dNames = new string[] { "Very Light (Halka -40)", "Light (Halka -20)", "Normal (Original)", "Dark (+25)", "Darker (+55)", "Extra Dark (+85)", "Deep Ink (+100)" };
                            for (int i = 0; i < dVals.Length; i++)
                            {
                                int dv = dVals[i];
                                AddCheckMenuItem(dNames[i], selIm.InkDarkness == dv, () =>
                                {
                                    _canvas.ApplySignatureStyleToSelectedImage(true, selIm.RecolorInk, selIm.InkColor, dv, selIm.InkThickness, true);
                                    RebuildAnnotOptionsPanel();
                                });
                            }
                            _optDropMenu.Show(target, new Point(0, target.Height + 2));
                        };
                        WireHoverMenu(btnTone, openToneMenu);
                        _toolTip.SetToolTip(btnTone, "Signature Darkness / Lightness (Dark / Halka)");
                        _annotOptions.Controls.Add(btnTone);

                        // Signature Thickness (Mota / Patla)
                        string thickLbl = selIm.InkThickness == 0 ? "Thick: 0 ▾"
                            : (selIm.InkThickness > 0 ? ("Bold +" + selIm.InkThickness + " ▾") : ("Thin " + selIm.InkThickness + " ▾"));
                        var btnThick = MakeOptDropPill(thickLbl,
                            selIm.InkThickness == 0 ? Color.FromArgb(248, 250, 252) : Color.FromArgb(239, 246, 255),
                            selIm.InkThickness == 0 ? Color.FromArgb(51, 65, 85) : Color.FromArgb(29, 78, 216),
                            selIm.InkThickness == 0 ? Color.FromArgb(203, 213, 225) : Color.FromArgb(147, 197, 253));
                        btnThick.Margin = new Padding(2, 3, 2, 0);
                        Action<Button> openThickMenu = target =>
                        {
                            ClearOptDropMenu();
                            int[] tVals = new int[] { -2, -1, 0, 1, 2, 3, 4 };
                            string[] tNames = new string[] { "Very Thin (Patla -2)", "Thin (Patla -1)", "Normal (0)", "Bold (Mota +1)", "Bolder (Mota +2)", "Thick (Mota +3)", "Heavy (Mota +4)" };
                            for (int i = 0; i < tVals.Length; i++)
                            {
                                int tv = tVals[i];
                                AddCheckMenuItem(tNames[i], selIm.InkThickness == tv, () =>
                                {
                                    _canvas.ApplySignatureStyleToSelectedImage(true, selIm.RecolorInk, selIm.InkColor, selIm.InkDarkness, tv, true);
                                    RebuildAnnotOptionsPanel();
                                });
                            }
                            _optDropMenu.Show(target, new Point(0, target.Height + 2));
                        };
                        WireHoverMenu(btnThick, openThickMenu);
                        _toolTip.SetToolTip(btnThick, "Signature Stroke Thickness (Mota / Patla) — Background stays transparent!");
                        _annotOptions.Controls.Add(btnThick);
                    }
                }
            }
            else if (showMode == AnnotationTool.Tick || showMode == AnnotationTool.Cross)
            {
                bool isTick = (showMode == AnnotationTool.Tick);
                AddOptLabel("Color:");
                Color[] sw = isTick
                    ? new[] { Color.FromArgb(22, 163, 74), Color.FromArgb(15, 23, 42), Color.FromArgb(29, 78, 216) }
                    : new[] { Color.FromArgb(220, 38, 38), Color.FromArgb(15, 23, 42) };
                Color cur = isTick ? _tickColor : _crossColor;
                AddColorSwatches(sw, cur, c =>
                {
                    if (isTick) _tickColor = c; else _crossColor = c;
                    ApplySymbolStyleChange(isTick ? StampSymbolKind.Tick : StampSymbolKind.Cross, c, _stampSizePts);
                    RebuildAnnotOptionsPanel();
                });

                AddOptLabel("Size:");
                var cmb = new ComboBox { Width = 58, DropDownStyle = ComboBoxStyle.DropDown, Font = _fOptReg85, Margin = new Padding(2, 4, 6, 0), TabStop = false };
                cmb.Items.AddRange(new object[] { "8", "10", "12", "14", "18", "24", "32", "44", "56" });
                cmb.Text = ((int)Math.Round(_stampSizePts)).ToString(CultureInfo.InvariantCulture);
                bool suppressStLost = false;
                Action applySz = () =>
                {
                    if (_syncingOptionsUi) return;
                    float val;
                    if (float.TryParse(cmb.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out val) && val >= 8f && val <= 140f && Math.Abs(val - _stampSizePts) >= 0.05f)
                    {
                        _stampSizePts = val;
                        ApplySymbolStyleChange(isTick ? StampSymbolKind.Tick : StampSymbolKind.Cross, isTick ? _tickColor : _crossColor, val);
                    }
                };
                cmb.SelectedIndexChanged += (s, e) => applySz();
                cmb.KeyDown += (s, e) =>
                {
                    if (e.KeyCode == Keys.Enter)
                    {
                        e.SuppressKeyPress = true;
                        suppressStLost = true;
                        try { applySz(); _canvas.Focus(); }
                        finally { suppressStLost = false; }
                    }
                };
                cmb.LostFocus += (s, e) => { if (!suppressStLost) applySz(); };
                _annotOptions.Controls.Add(cmb);
            }
            else if (showMode == AnnotationTool.SplitLine)
            {
                int splitPg = (editPage >= 0 && editPage < _loadedPages.Count) ? editPage : _currentPage;
                var stCur = (splitPg >= 0 && splitPg < _loadedPages.Count) ? GetOrCreateState(splitPg) : null;
                int cutCount = (stCur != null && stCur.Cuts != null) ? stCur.Cuts.Count : 0;

                AddOptLabel("Split Lines: " + cutCount);

                var btnCenter = MakeOptPill("+ Center (50%)", false, 0,
                    Color.FromArgb(239, 246, 255), Color.FromArgb(29, 78, 216), Color.FromArgb(147, 197, 253));
                btnCenter.Margin = new Padding(6, 3, 4, 0);
                btnCenter.Click += (s, e) =>
                {
                    if (_processing) return;
                    int pg = (_canvas.EditPageIndex >= 0 && _canvas.EditPageIndex < _loadedPages.Count) ? _canvas.EditPageIndex : _currentPage;
                    if (pg < 0 || pg >= _loadedPages.Count) return;
                    double vh = _loadedPages[pg].Info.VisualHeightPts;
                    Canvas_AddLine(pg, vh * 0.5);
                    RebuildAnnotOptionsPanel();
                };
                _toolTip.SetToolTip(btnCenter, "Add a horizontal split line at the exact 50% vertical center of this page");
                _annotOptions.Controls.Add(btnCenter);

                var btnClrCuts = MakeOptPill("Clear Cuts", false, 0,
                    Color.FromArgb(254, 242, 242), Color.FromArgb(185, 28, 28), Color.FromArgb(220, 38, 38));
                btnClrCuts.Margin = new Padding(0, 3, 6, 0);
                btnClrCuts.ForeColor = Color.FromArgb(185, 28, 28);
                btnClrCuts.BackColor = Color.FromArgb(254, 242, 242);
                btnClrCuts.Enabled = (cutCount > 0);
                btnClrCuts.Click += (s, e) =>
                {
                    if (_processing) return;
                    int pg = (_canvas.EditPageIndex >= 0 && _canvas.EditPageIndex < _loadedPages.Count) ? _canvas.EditPageIndex : _currentPage;
                    if (pg < 0 || pg >= _loadedPages.Count) return;
                    var st = GetOrCreateState(pg);
                    if (st.Cuts.Count == 0) return;
                    PushUndoSnapshot(pg, st);
                    while (st.Cuts.Count > 0) st.RemoveCut(st.Cuts.Count - 1);
                    _canvas.RefreshEditState(st);
                    RebuildAnnotOptionsPanel();
                    UpdateUiState();
                };
                _toolTip.SetToolTip(btnClrCuts, "Remove all horizontal split lines on the current page (Undo safe)");
                _annotOptions.Controls.Add(btnClrCuts);

                if (_annotHintsSep != null && _annotHintsPanel != null)
                {
                    _annotHintsSep.Visible = true;
                    _annotHintsPanel.Visible = true;
                    LayoutHintsPair(_annotOptions.ClientSize.Width < 500);
                    _annotOptions.Controls.Add(_annotHintsSep);
                    _annotOptions.Controls.Add(_annotHintsPanel);
                }

                if (_annotOptions.ClientSize.Width >= 740)
                {
                    var lblTip = new Label
                    {
                        Text = "Click page to draw cut line  •  Drag to adjust  •  Right-click to delete",
                        AutoSize = true,
                        ForeColor = Color.FromArgb(185, 28, 28),
                        Font = _fOptReg80,
                        Margin = new Padding(4, 7, 0, 0)
                    };
                    _annotOptions.Controls.Add(lblTip);
                }
            }
            else if (showMode == AnnotationTool.None)
            {
                var lbl = new Label
                {
                    Text = "No tool selected  •  Click any icon above to start  •  Drag existing items to move",
                    AutoSize = true,
                    ForeColor = Color.FromArgb(100, 116, 139),
                    Font = _fOptReg825,
                    Margin = new Padding(4, 7, 0, 0)
                };
                _annotOptions.Controls.Add(lbl);
            }
            else
            {
                var lbl = new Label
                {
                    Text = "Select Mode: Click any Text, Signature, Image, Highlighter or Mark to select, move or resize",
                    AutoSize = true,
                    ForeColor = Color.FromArgb(29, 78, 216),
                    Font = _fOptReg825,
                    Margin = new Padding(4, 7, 0, 0)
                };
                _annotOptions.Controls.Add(lbl);
            }

            _annotOptions.ResumeLayout(true);
            _lastAnnotOptsWidth = _annotOptions.ClientSize.Width;
            _syncingOptionsUi = false;
            UpdateSplitHintsLayout();
        }

        private static string FormatAngleText(float deg)
        {
            float n = ImageAnnotation.NormalizeAngleDeg(deg);
            if (Math.Abs(n) < 0.05f) n = 0f;
            return n.ToString("0.#", CultureInfo.InvariantCulture) + "°";
        }

        private void SyncSelectedImageRotationUi(float deg)
        {
            if (_syncingRotUi) return;
            _syncingRotUi = true;
            try
            {
                float n = ImageAnnotation.NormalizeAngleDeg(deg);
                if (Math.Abs(n) < 0.05f) n = 0f;
                bool isRot = Math.Abs(n) >= 0.05f;
                if (_rotTrackBar != null && !_rotTrackBar.IsDisposed)
                {
                    int iv = Math.Max(-180, Math.Min(180, (int)Math.Round(n)));
                    if (_rotTrackBar.Value != iv) _rotTrackBar.Value = iv;
                }
                if (_rotDegBox != null && !_rotDegBox.IsDisposed && !_rotDegBox.Focused)
                {
                    string txt = FormatAngleText(n);
                    if (_rotDegBox.Text != txt) _rotDegBox.Text = txt;
                    _rotDegBox.ForeColor = isRot ? Color.FromArgb(29, 78, 216) : Color.FromArgb(51, 65, 85);
                }
                if (_btnRotReset != null && !_btnRotReset.IsDisposed)
                {
                    _btnRotReset.Enabled = isRot;
                    _btnRotReset.BackColor = isRot ? Color.FromArgb(239, 246, 255) : Color.FromArgb(248, 250, 252);
                    _btnRotReset.ForeColor = isRot ? Color.FromArgb(29, 78, 216) : Color.FromArgb(51, 65, 85);
                }
            }
            finally
            {
                _syncingRotUi = false;
            }
        }

        private void ApplyRotationDegToSelectedImage(float deg, bool pushUndo)
        {
            float n = ImageAnnotation.NormalizeAngleDeg(deg);
            if (Math.Abs(n) < 0.05f) n = 0f;
            _canvas.ApplyRotationToSelectedImage(n, pushUndo);
            SyncSelectedImageRotationUi(n);
        }

        private void Canvas_OnActiveEditPageChanged(int pageIdx)
        {
            if (pageIdx < 0 || pageIdx >= _loadedPages.Count) return;
            if (_currentPage != pageIdx)
            {
                _currentPage = pageIdx;
                UpdateUiState();
            }
            else
            {
                UpdateSplitHintsInfo();
            }
        }

        private void AddOptLabel(string text)
        {
            _annotOptions.Controls.Add(new Label
            {
                Text = text,
                AutoSize = true,
                ForeColor = Color.FromArgb(71, 85, 105),
                Font = _fOptBold825,
                Margin = new Padding(2, 7, 2, 0)
            });
        }

        private void AddColorSwatches(Color[] colors, Color current, Action<Color> onPick)
        {
            foreach (Color col in colors)
            {
                Color local = col;
                var sw = new ColorSwatchButton(local, 22)
                {
                    Selected = (local.ToArgb() == current.ToArgb()),
                    Margin = new Padding(0, 4, 2, 0)
                };
                sw.Click += (s, e) => onPick(local);
                _annotOptions.Controls.Add(sw);
            }
        }

        private Button MakeOptPill(string text, bool active, int width)
        {
            return MakeOptPill(text, active, width, Color.FromArgb(219, 234, 254), Color.FromArgb(29, 78, 216), Color.FromArgb(37, 99, 235));
        }

        private Button MakeOptPill(string text, bool active, int width, Color activeBg, Color activeFg, Color activeBorder)
        {
            // AutoSize guarantees ZERO clipped letters ("Roun", "Lass", "Cu") on any Windows DPI scaling (100%–200%)!
            var b = new Button
            {
                Text = text,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(Math.Max(36, width), 24),
                Height = 24,
                Padding = new Padding(7, 0, 7, 0),
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand,
                Font = active ? _fOptBold825 : _fOptReg825,
                Margin = new Padding(0, 3, 4, 0),
                TabStop = false,
                UseVisualStyleBackColor = false,
                BackColor = active ? activeBg : Color.FromArgb(248, 250, 252),
                ForeColor = active ? activeFg : Color.FromArgb(51, 65, 85)
            };
            b.FlatAppearance.BorderColor = active ? activeBorder : Color.FromArgb(203, 213, 225);
            b.FlatAppearance.BorderSize = 1;
            return b;
        }

        private Button MakeOptDropPill(string text, Color bg, Color fg, Color border)
        {
            var b = new Button
            {
                Text = text,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(56, 24),
                Height = 24,
                Padding = new Padding(8, 0, 8, 0),
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand,
                Font = _fOptBold825,
                Margin = new Padding(0, 3, 5, 0),
                TabStop = false,
                UseVisualStyleBackColor = false,
                BackColor = bg,
                ForeColor = fg
            };
            b.FlatAppearance.BorderColor = border;
            b.FlatAppearance.BorderSize = 1;
            return b;
        }

        private void ClearOptDropMenu()
        {
            while (_optDropMenu.Items.Count > 0)
            {
                var item = _optDropMenu.Items[0];
                _optDropMenu.Items.RemoveAt(0);
                item.Dispose();
            }
        }

        private void AddCheckMenuItem(string text, bool isChecked, Action onClick)
        {
            var mi = new ToolStripMenuItem(text) { Checked = isChecked };
            if (isChecked) mi.Font = _fOptBold90;
            mi.Click += (s, e) => onClick();
            _optDropMenu.Items.Add(mi);
        }

        private void WireHoverMenu(Button btn, Action<Button> openMenu)
        {
            btn.Click += (s, e) => { _optHoverTimer.Stop(); openMenu(btn); };
            btn.MouseEnter += (s, e) =>
            {
                _optHoverTarget = btn;
                _optHoverOpenAction = openMenu;
                _optHoverTimer.Stop();
                _optHoverTimer.Start();
            };
            btn.MouseLeave += (s, e) =>
            {
                if (_optHoverTarget == btn) _optHoverTimer.Stop();
            };
        }

        private void ApplyImageBlendToSelected(bool pushUndo)
        {
            PushToolSettingsToCanvas();
            _canvas.ApplyBlendToSelectedImage(_imgBlendMode, _imgBlendTolerance, _imgFeatherPx, pushUndo);
        }

        private void Canvas_OnAreaCopied(ImageAnnotation clip, bool wasCut)
        {
            if (clip == null) return;
            if (_clipImage != null) { _clipImage.InvalidateCache(); if (_clipImage.RawBitmap != null) try { _clipImage.RawBitmap.Dispose(); } catch { } }
            _clipImage = clip.Clone();
            _pasteCascade = 0;
            try
            {
                Bitmap toWinClip = clip.GetRenderedBitmap() ?? clip.RawBitmap;
                if (toWinClip != null) Clipboard.SetImage(toWinClip);
            }
            catch { }
            SetStatus(wasCut
                ? "Cut & Auto-Copied! Press Ctrl+V on ANY page to paste smoothly"
                : "Area Auto-Copied! Press Ctrl+V on ANY page to paste (or Word/WhatsApp)",
                Color.FromArgb(21, 128, 61));
        }

        private void Canvas_OnImageSelected(ImageAnnotation im)
        {
            if (im != null)
            {
                _imgBlendMode = im.BlendMode;
                _imgBlendTolerance = im.BlendTolerance;
                _imgFeatherPx = im.FeatherPx;
                PushToolSettingsToCanvas();
            }
            RebuildAnnotOptionsPanel();
        }

        private void Canvas_OnImageAction(string action)
        {
            if (action == "copy") CopySelectedImageAction();
            else if (action == "cut") CutSelectedImageAction();
            else if (action == "dup") DuplicateSelectedImageAction();
            else if (action == "rot_ccw90")
            {
                var sel = _canvas.GetSelectedImageClone();
                if (sel != null)
                {
                    try { ApplyRotationDegToSelectedImage(sel.RotationDeg - 90f, true); }
                    finally { sel.InvalidateCache(); if (sel.RawBitmap != null) try { sel.RawBitmap.Dispose(); } catch { } }
                }
            }
            else if (action == "rot_cw90")
            {
                var sel = _canvas.GetSelectedImageClone();
                if (sel != null)
                {
                    try { ApplyRotationDegToSelectedImage(sel.RotationDeg + 90f, true); }
                    finally { sel.InvalidateCache(); if (sel.RawBitmap != null) try { sel.RawBitmap.Dispose(); } catch { } }
                }
            }
            else if (action == "rot_reset") ApplyRotationDegToSelectedImage(0f, true);
            else if (action == "move_page") PromptTransferSelectedImageToPage(true);
            else if (action == "copy_page") PromptTransferSelectedImageToPage(false);
        }

        private void CopySelectedImageAction()
        {
            var sel = _canvas.GetSelectedImageClone();
            if (sel == null) return;
            try { Canvas_OnAreaCopied(sel, false); }
            finally { sel.InvalidateCache(); if (sel.RawBitmap != null) try { sel.RawBitmap.Dispose(); } catch { } }
        }

        private void CutSelectedImageAction()
        {
            var sel = _canvas.GetSelectedImageClone();
            if (sel == null) return;
            try { Canvas_OnAreaCopied(sel, true); }
            finally { sel.InvalidateCache(); if (sel.RawBitmap != null) try { sel.RawBitmap.Dispose(); } catch { } }
            _canvas.DeleteSelectedAnnotation();
        }

        private void DuplicateSelectedImageAction()
        {
            var sel = _canvas.GetSelectedImageClone();
            if (sel == null) return;
            int pg = (_canvas.EditPageIndex >= 0 && _canvas.EditPageIndex < _loadedPages.Count) ? _canvas.EditPageIndex : _currentPage;
            double pageW = (pg >= 0 && pg < _loadedPages.Count) ? _loadedPages[pg].Info.VisualWidthPts : 600.0;
            double pageH = (pg >= 0 && pg < _loadedPages.Count) ? _loadedPages[pg].Info.VisualHeightPts : 800.0;
            sel.XPts = Math.Max(2f, Math.Min(Math.Max(2f, (float)pageW - sel.WidthPts - 2f), sel.XPts + 14f));
            sel.YPts = Math.Max(2f, Math.Min(Math.Max(2f, (float)pageH - sel.HeightPts - 2f), sel.YPts + 14f));
            _canvas.InsertImageAnnotation(sel);
            RebuildAnnotOptionsPanel();
        }

        private void PasteImageAction()
        {
            if (_processing || !HasAnyPages || _gridMode) return;
            if (_cropMode) ToggleCropMode();

            ImageAnnotation toPaste = null;
            if (_clipImage != null && _clipImage.RawBitmap != null)
            {
                toPaste = _clipImage.Clone();
            }
            else
            {
                try
                {
                    if (Clipboard.ContainsImage())
                    {
                        using (var clipRaw = Clipboard.GetImage())
                        {
                            if (clipRaw != null)
                            {
                                var bmp = new Bitmap(clipRaw);
                                bool isUniform;
                                Color srcBg = AnnotationRenderer.SamplePerimeterBgColor(bmp, out isUniform);
                                bool isLikelySig = AnnotationRenderer.DetectLikelySignature(bmp, srcBg, isUniform);
                                double vw = _loadedPages[_currentPage].Info.VisualWidthPts;
                                double vh = _loadedPages[_currentPage].Info.VisualHeightPts;
                                float wPts = Math.Min((float)vw * 0.55f, Math.Max(24f, bmp.Width * 0.75f));
                                float hPts = wPts * (bmp.Height / (float)Math.Max(1, bmp.Width));
                                if (hPts > (float)vh * 0.55f)
                                {
                                    float s = ((float)vh * 0.55f) / hPts;
                                    wPts *= s; hPts *= s;
                                }
                                toPaste = new ImageAnnotation
                                {
                                    RawBitmap = bmp,
                                    WidthPts = wPts,
                                    HeightPts = hPts,
                                    BlendMode = isUniform ? ImageBlendMode.AutoKnockout : ImageBlendMode.Normal,
                                    BlendTolerance = _imgBlendTolerance,
                                    FeatherPx = _imgFeatherPx,
                                    SourceBgColor = srcBg,
                                    IsSignature = isLikelySig
                                };
                            }
                        }
                    }
                }
                catch { }
            }

            if (toPaste == null)
            {
                SetStatus("Clipboard empty — pehle Select Area (M) se copy karein ya image drag karein", Color.FromArgb(146, 64, 14));
                return;
            }

            // Place cleanly at center of currently visible viewport (on the active viewport-center page!)
            int targetPage = _currentPage;
            if (targetPage < 0 || targetPage >= _loadedPages.Count) return;
            _canvas.SwitchEditPage(targetPage);
            PointF centerPts = _canvas.GetViewportCenterPdfPts();
            float off = (_pasteCascade % 6) * 10f;
            _pasteCascade++;
            double pageW = _loadedPages[targetPage].Info.VisualWidthPts;
            double pageH = _loadedPages[targetPage].Info.VisualHeightPts;
            toPaste.XPts = Math.Max(4f, Math.Min(Math.Max(4f, (float)pageW - toPaste.WidthPts - 4f), centerPts.X - toPaste.WidthPts * 0.5f + off));
            toPaste.YPts = Math.Max(4f, Math.Min(Math.Max(4f, (float)pageH - toPaste.HeightPts - 4f), centerPts.Y - toPaste.HeightPts * 0.5f + off));
            toPaste.TargetBgColor = _canvas.SampleAutoBgBehindPdfRect(toPaste.GetBoundsPts());

            _canvas.InsertImageAnnotation(toPaste);
            _imgBlendMode = toPaste.BlendMode;
            _imgBlendTolerance = toPaste.BlendTolerance;
            if (_activeTool != AnnotationTool.SelectArea && _activeTool != AnnotationTool.SelectCut && _activeTool != AnnotationTool.None)
                SelectAnnotationTool(AnnotationTool.SelectCut);
            else
                RebuildAnnotOptionsPanel();
            SetStatus("Pasted! Drag to move • Blue handle above to rotate smoothly (Ctrl: fine, Shift: 15°) • Arrows: nudge", Color.FromArgb(29, 78, 216));
        }

        private void PromptInsertImageOntoPage()
        {
            PromptInsertImageOntoPage(false);
        }

        private void SafeBeginInvoke(Action action)
        {
            if (action == null || IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke(action);
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        private void HandleExternalFilesDrop(string[] all, Point screenPt, bool forcePdfDialog)
        {
            if (_processing || _gridMode || all == null || all.Length == 0) return;
            var valid = new List<string>();
            bool hasPdf = false;
            bool hasImage = false;
            foreach (string f in all)
            {
                if (string.IsNullOrEmpty(f) || !File.Exists(f) || !PageGridCanvas.IsSupportedExternalFile(f)) continue;
                valid.Add(f);
                if (f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) hasPdf = true;
                else hasImage = true;
            }
            if (valid.Count == 0) return;

            if (!HasAnyPages)
            {
                OpenFilesAsNewDocument(valid.ToArray());
            }
            else if (!forcePdfDialog && hasImage && !hasPdf)
            {
                Point cPt = _canvas.PointToClient(screenPt);
                if (_canvas.ClientRectangle.Contains(cPt) && _currentPage >= 0)
                {
                    Canvas_OnExternalImagesDropped(valid.ToArray(), cPt);
                }
                else
                {
                    SyncCustomOrder();
                    AddExternalFilesAsync(valid.ToArray(), _customOrder.Count, true);
                }
            }
            else
            {
                var choice = MessageBox.Show(this,
                    "Is current PDF me " + valid.Count + " file(s) ADD karein?\n\n• Yes = Current document me add karein (Grid View)\n• No = Nayi file ke roop me open karein\n• Cancel = Kuch mat karein",
                    "Add or Open",
                    MessageBoxButtons.YesNoCancel,
                    MessageBoxIcon.Question);
                if (choice == DialogResult.Yes)
                {
                    SyncCustomOrder();
                    AddExternalFilesAsync(valid.ToArray(), _customOrder.Count, true);
                }
                else if (choice == DialogResult.No)
                {
                    OpenFilesAsNewDocument(valid.ToArray());
                }
            }
        }

        private void PromptInsertImageOntoPage(bool forceSignature)
        {
            if (_processing || !HasAnyPages || _gridMode) return;
            using (var ofd = new OpenFileDialog
            {
                Title = forceSignature ? "Select Signature Image to Place on Page" : "Select Image to Place on Page",
                Filter = "Image Files|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff|All Files|*.*",
                Multiselect = true
            })
            {
                if (ofd.ShowDialog(this) == DialogResult.OK && ofd.FileNames.Length > 0)
                {
                    _canvas.SwitchEditPage(_currentPage);
                    PointF c = _canvas.GetViewportCenterPdfPts();
                    InsertImageFilesAtPdfPt(ofd.FileNames, c, forceSignature);
                }
            }
        }

        private void Canvas_OnExternalImagesDropped(string[] files, Point screenPt)
        {
            if (_processing || !HasAnyPages || files == null || files.Length == 0) return;
            if (_cropMode) ToggleCropMode();
            int dropPage = _canvas.GetPageIndexAtScreenPt(screenPt);
            if (dropPage >= 0 && dropPage < _loadedPages.Count)
            {
                _canvas.SwitchEditPage(dropPage);
                _currentPage = dropPage;
            }
            PointF pdfPt = _canvas.ScreenPointToPdfPtsClamped(screenPt);
            InsertImageFilesAtPdfPt(files, pdfPt, false);
        }

        private void InsertImageFilesAtPdfPt(string[] files, PointF pdfCenter)
        {
            InsertImageFilesAtPdfPt(files, pdfCenter, false);
        }

        private void InsertImageFilesAtPdfPt(string[] files, PointF pdfCenter, bool forceSignature)
        {
            int editPg = (_canvas != null && _canvas.EditPageIndex >= 0 && _canvas.EditPageIndex < _loadedPages.Count)
                ? _canvas.EditPageIndex : _currentPage;
            if (editPg < 0 || editPg >= _loadedPages.Count) return;
            double pageW = _loadedPages[editPg].Info.VisualWidthPts;
            double pageH = _loadedPages[editPg].Info.VisualHeightPts;
            int placed = 0;
            foreach (string path in files)
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    Bitmap loaded;
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var tmp = Image.FromStream(fs))
                    {
                        loaded = new Bitmap(tmp.Width, tmp.Height, PixelFormat.Format32bppArgb);
                        using (var g = Graphics.FromImage(loaded)) g.DrawImage(tmp, 0, 0, tmp.Width, tmp.Height);
                    }
                    // Downscale ultra-huge >1800px photos gently so memory stays tiny and dragging is 144 FPS instant!
                    if (loaded.Width > 1800 || loaded.Height > 1800)
                    {
                        float s = Math.Min(1800f / loaded.Width, 1800f / loaded.Height);
                        var scaled = new Bitmap(Math.Max(1, (int)(loaded.Width * s)), Math.Max(1, (int)(loaded.Height * s)), PixelFormat.Format32bppArgb);
                        using (var g = Graphics.FromImage(scaled))
                        {
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.DrawImage(loaded, 0, 0, scaled.Width, scaled.Height);
                        }
                        loaded.Dispose();
                        loaded = scaled;
                    }
                    bool isUniform;
                    Color srcBg = AnnotationRenderer.SamplePerimeterBgColor(loaded, out isUniform);
                    bool isSig = forceSignature || AnnotationRenderer.DetectLikelySignature(loaded, srcBg, isUniform);
                    float wPts = Math.Min((float)pageW * 0.50f, Math.Max(36f, loaded.Width * 0.50f));
                    float hPts = wPts * (loaded.Height / (float)Math.Max(1, loaded.Width));
                    if (hPts > (float)pageH * 0.50f)
                    {
                        float sc = ((float)pageH * 0.50f) / hPts;
                        wPts *= sc; hPts *= sc;
                    }
                    float off = placed * 14f;
                    var im = new ImageAnnotation
                    {
                        RawBitmap = loaded,
                        XPts = Math.Max(2f, Math.Min(Math.Max(2f, (float)pageW - wPts - 2f), pdfCenter.X - wPts * 0.5f + off)),
                        YPts = Math.Max(2f, Math.Min(Math.Max(2f, (float)pageH - hPts - 2f), pdfCenter.Y - hPts * 0.5f + off)),
                        WidthPts = wPts,
                        HeightPts = hPts,
                        BlendMode = (isUniform || isSig) ? ImageBlendMode.AutoKnockout : ImageBlendMode.Normal,
                        BlendTolerance = _imgBlendTolerance,
                        FeatherPx = _imgFeatherPx,
                        SourceBgColor = srcBg,
                        IsSignature = isSig
                    };
                    im.TargetBgColor = _canvas.SampleAutoBgBehindPdfRect(im.GetBoundsPts());
                    _canvas.InsertImageAnnotation(im);
                    placed++;
                }
                catch { }
            }
            if (placed > 0)
            {
                RebuildAnnotOptionsPanel();
                SetStatus(string.Format(forceSignature
                    ? "Inserted {0} signature{1}! Change Ink Color / Dark / Thickness above • Drag corners to resize"
                    : "Inserted {0} image{1}! Drag smoothly • Corner resize • Switch Signature/Image above", placed, placed == 1 ? "" : "s"),
                    Color.FromArgb(21, 128, 61));
            }
        }

        private void PromptTransferSelectedImageToPage(bool moveNotCopy)
        {
            if (_loadedPages.Count <= 1 || _canvas.SelectedImageIndex < 0) return;
            var sel = _canvas.GetSelectedImageClone();
            if (sel == null) return;

            using (var dlg = new Form
            {
                Text = moveNotCopy ? "Move Image to Page" : "Copy Image to Page",
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterParent,
                ClientSize = new Size(270, 118),
                MaximizeBox = false,
                MinimizeBox = false,
                Font = new Font("Segoe UI", 9f)
            })
            {
                var lbl = new Label { Text = "Target Page (1 – " + _loadedPages.Count + "):", Location = new Point(16, 20), AutoSize = true };
                var num = new NumericUpDown
                {
                    Location = new Point(168, 17),
                    Width = 76,
                    Minimum = 1,
                    Maximum = _loadedPages.Count,
                    Value = Math.Min(_loadedPages.Count, _currentPage + 2 > _loadedPages.Count ? 1 : _currentPage + 2)
                };
                var btnOk = new Button { Text = moveNotCopy ? "Move" : "Copy", DialogResult = DialogResult.OK, Location = new Point(92, 68), Size = new Size(76, 30), BackColor = Color.FromArgb(37, 99, 235), ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
                var btnCancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(176, 68), Size = new Size(74, 30) };
                dlg.AcceptButton = btnOk;
                dlg.CancelButton = btnCancel;
                dlg.Controls.AddRange(new Control[] { lbl, num, btnOk, btnCancel });
                if (dlg.ShowDialog(this) != DialogResult.OK)
                {
                    sel.InvalidateCache(); if (sel.RawBitmap != null) try { sel.RawBitmap.Dispose(); } catch { }
                    return;
                }

                int editPage = (_canvas.EditPageIndex >= 0 && _canvas.EditPageIndex < _loadedPages.Count) ? _canvas.EditPageIndex : _currentPage;
                int targetPage = (int)num.Value - 1;
                if (targetPage == editPage && moveNotCopy)
                {
                    sel.InvalidateCache(); if (sel.RawBitmap != null) try { sel.RawBitmap.Dispose(); } catch { }
                    return;
                }
                if (moveNotCopy) _canvas.DeleteSelectedAnnotation();

                var dstSt = GetOrCreateState(targetPage);
                PushUndoSnapshot(targetPage, dstSt);
                double tw = _loadedPages[targetPage].Info.VisualWidthPts;
                double th = _loadedPages[targetPage].Info.VisualHeightPts;
                sel.XPts = Math.Max(4f, Math.Min(Math.Max(4f, (float)tw - sel.WidthPts - 4f), sel.XPts));
                sel.YPts = Math.Max(4f, Math.Min(Math.Max(4f, (float)th - sel.HeightPts - 4f), sel.YPts));
                sel.InvalidateCache();
                dstSt.Annotations.Images.Add(sel);
                _currentPage = targetPage;
                ScrollToPage(targetPage, 0.0, false);
                _canvas.SwitchEditPage(targetPage);
                _canvas.SelectImageIndex(dstSt.Annotations.Images.Count - 1);
                RebuildAnnotOptionsPanel();
                SetStatus(string.Format("{0} to Page {1}! Drag to adjust", moveNotCopy ? "Moved" : "Copied", targetPage + 1), Color.FromArgb(21, 128, 61));
            }
        }

        private Bitmap CaptureHighResPdfRegion(int pageIdx, RectangleF pdfRect)
        {
            if (pageIdx < 0 || pageIdx >= _loadedPages.Count) return null;
            var lp = _loadedPages[pageIdx];
            double vw = Math.Max(1.0, lp.Info.VisualWidthPts);
            double vh = Math.Max(1.0, lp.Info.VisualHeightPts);
            float rx = Math.Max(0f, pdfRect.X);
            float ry = Math.Max(0f, pdfRect.Y);
            float rw = Math.Min((float)vw - rx, pdfRect.Width);
            float rh = Math.Min((float)vh - ry, pdfRect.Height);
            if (rw < 2f || rh < 2f) return null;

            // Render crisp ~216 DPI region capped safely to <= 1600px max dimension
            int targetFullW = Math.Min(1800, Math.Max(800, (int)Math.Round(vw * 2.5)));
            var card = new GridCardModel
            {
                Key = new PageSliceKey(pageIdx, 0),
                YTopPts = ry,
                YBotPts = ry + rh,
                PageWidthPts = vw,
                Crop = new CropInsets(rx, 0, Math.Max(0.0, vw - (rx + rw)), 0)
            };
            try
            {
                return RenderSliceBitmapAtWidth(card, targetFullW, 2000);
            }
            catch { return null; }
        }

        private void Canvas_OnColorPicked(Color picked)
        {
            _eraserAutoBg = false;
            _eraserColor = picked;
            _eyedropperActive = false;
            _canvas.ApplyColorToSelectedEraser(picked, true);
            PushToolSettingsToCanvas();
            RebuildAnnotOptionsPanel();
            UpdateToolHint();
            SetStatus(string.Format("Color picked: #{0:X2}{1:X2}{2:X2}", picked.R, picked.G, picked.B), Color.FromArgb(21, 128, 61));
        }

        private void Canvas_OnWhiteoutSelected(WhiteoutRect wo)
        {
            // Do NOT turn off _eraserAutoBg here — creating a new Auto-BG box auto-selects it,
            // and turning Auto-BG off would break the next box's automatic background matching!
            if (wo != null && !_eraserAutoBg)
            {
                _eraserColor = wo.Color;
                PushToolSettingsToCanvas();
            }
            RebuildAnnotOptionsPanel();
        }

        private static Button MakeStyleToggle(string label, FontStyle style, bool active)
        {
            var b = new Button
            {
                Text = label,
                Width = 26,
                Height = 24,
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand,
                Font = new Font("Georgia", 9.0f, style),
                Margin = new Padding(0, 3, 2, 0),
                TabStop = false,
                UseVisualStyleBackColor = false
            };
            StyleToggleRefresh(b, active);
            return b;
        }

        private static void StyleToggleRefresh(Button b, bool active)
        {
            b.BackColor = active ? Color.FromArgb(219, 234, 254) : Color.FromArgb(248, 250, 252);
            b.ForeColor = active ? Color.FromArgb(29, 78, 216) : Color.FromArgb(51, 65, 85);
            b.FlatAppearance.BorderColor = active ? Color.FromArgb(37, 99, 235) : Color.FromArgb(203, 213, 225);
            b.FlatAppearance.BorderSize = 1;
        }

        private static float ParseLeadingFloat(string text, float fallback)
        {
            if (string.IsNullOrEmpty(text)) return fallback;
            int idx = text.IndexOf(' ');
            string num = idx > 0 ? text.Substring(0, idx) : text;
            float v;
            return float.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : fallback;
        }

        private void ApplyTextStyleChange()
        {
            PushToolSettingsToCanvas();
            if (_currentPage < 0) return;
            _canvas.ApplyStyleToActiveText(_textFontFamily, _textFontSizePts, _textBold, _textItalic, _textUnderline, _textColor);
        }

        private void ApplySymbolStyleChange(StampSymbolKind kind, Color color, float sizePts)
        {
            PushToolSettingsToCanvas();
            if (_currentPage < 0) return;
            _canvas.ApplyStyleToSelectedSymbol(kind, color, sizePts);
        }

        private void Canvas_AnnotationCommit(PageEditState beforeSnapshot)
        {
            int pg = (_canvas != null && _canvas.EditPageIndex >= 0 && _canvas.EditPageIndex < _loadedPages.Count)
                ? _canvas.EditPageIndex
                : _currentPage;
            if (_processing || pg < 0 || beforeSnapshot == null) return;
            bool hadEr = beforeSnapshot.Annotations != null && beforeSnapshot.Annotations.HasErasers;
            bool hadInk = beforeSnapshot.Annotations != null && beforeSnapshot.Annotations.HasInk;
            PushUndoSnapshot(pg, beforeSnapshot);
            var curAnn = GetOrCreateState(pg).Annotations;
            bool hasEr = curAnn != null && curAnn.HasErasers;
            bool hasInk = curAnn != null && curAnn.HasInk;
            if (_activeTool == AnnotationTool.Eraser && (hadEr != hasEr || hadInk != hasInk))
                RebuildAnnotOptionsPanel();
            UpdateUiState();
        }

        private void Canvas_SelectedAnnotationChanged(TextAnnotation selText, SymbolAnnotation selSym)
        {
            if (selText != null)
            {
                _textFontFamily = selText.FontFamily;
                _textFontSizePts = selText.FontSizePts;
                _textBold = selText.Bold;
                _textItalic = selText.Italic;
                _textUnderline = selText.Underline;
                _textColor = selText.Color;
                PushToolSettingsToCanvas();
            }
            else if (selSym != null)
            {
                if (selSym.Kind == StampSymbolKind.Tick) _tickColor = selSym.Color;
                else _crossColor = selSym.Color;
                _stampSizePts = selSym.SizePts;
                PushToolSettingsToCanvas();
            }
            else if (_canvas.SelectedStrokeIndex >= 0 && _currentPage >= 0 && _currentPage < _loadedPages.Count)
            {
                var stAnn = GetOrCreateState(_currentPage).Annotations;
                if (stAnn != null && _canvas.SelectedStrokeIndex < stAnn.Strokes.Count)
                {
                    var st = stAnn.Strokes[_canvas.SelectedStrokeIndex];
                    if (st.IsEraser)
                    {
                        _eraserColor = st.Color;
                        _eraserRadiusPts = st.WidthPts;
                        _eraserShape = st.IsSquareCap ? EraserShape.Square : EraserShape.Round;
                    }
                    else if (st.IsHighlighter)
                    {
                        _hiColor = st.Color;
                        _hiOpacity = st.Opacity;
                        _hiWidthPts = st.WidthPts;
                    }
                    else
                    {
                        _penColor = st.Color;
                        _penWidthPts = st.WidthPts;
                    }
                    PushToolSettingsToCanvas();
                    RebuildAnnotOptionsPanel();
                    return;
                }
            }
            if (_activeTool == AnnotationTool.SelectCut || _activeTool == AnnotationTool.None || _activeTool == AnnotationTool.Eraser)
                RebuildAnnotOptionsPanel();
        }

        private static Icon CreateAppIcon()
        {
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var bg = new SolidBrush(Color.White))
                using (var border = new Pen(Color.FromArgb(51, 65, 85), 2f))
                {
                    g.FillRectangle(bg, 5, 2, 22, 28);
                    g.DrawRectangle(border, 5, 2, 22, 28);
                }
                using (var txtLine = new Pen(Color.FromArgb(148, 163, 184), 2f))
                {
                    g.DrawLine(txtLine, 9, 8, 23, 8);
                    g.DrawLine(txtLine, 9, 22, 23, 22);
                    g.DrawLine(txtLine, 9, 26, 18, 26);
                }
                using (var cut = new Pen(Color.FromArgb(220, 38, 38), 3f))
                {
                    g.DrawLine(cut, 1, 15, 31, 15);
                }
                IntPtr hIcon = bmp.GetHicon();
                return Icon.FromHandle(hIcon);
            }
        }

        private static Button MakeFlatButton(string text, Color back, Color fore, int w, int h)
        {
            var b = new Button
            {
                Text = text,
                BackColor = back,
                ForeColor = fore,
                Width = w,
                Height = h,
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                UseVisualStyleBackColor = false,
                TabStop = false
            };
            b.FlatAppearance.BorderSize = 0;
            return b;
        }

        private void MainForm_Shown(object sender, EventArgs e)
        {
            if (!string.IsNullOrEmpty(_initialFile))
                LoadPdfFile(_initialFile);
            else
                SafeBeginInvoke(() => PromptOpenPdf());
        }

        private void MainForm_KeyDown(object sender, KeyEventArgs e)
        {
            if (_processing) return;
            if (_canvas.IsInlineTextEditing) return;
            if ((_txtOutputName.Focused || (_topPageNav != null && _topPageNav.IsInputFocused) || (_rotDegBox != null && _rotDegBox.Focused)) && !e.Control) return;

            if (e.Control && e.KeyCode == Keys.O) { e.SuppressKeyPress = true; PromptOpenPdf(); }
            else if (e.Control && e.KeyCode == Keys.P) { e.SuppressKeyPress = true; OpenPrintDialog(); }
            else if (e.Control && e.Shift && e.KeyCode == Keys.S) { e.SuppressKeyPress = true; SaveAsAction(); }
            else if (e.Control && e.KeyCode == Keys.S) { e.SuppressKeyPress = true; SaveDirectAction(); }
            else if (e.Control && e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; SaveDirectAction(); }
            else if (e.Control && e.Shift && e.KeyCode == Keys.Z && !IsAnyTextInputFocused()) { e.SuppressKeyPress = true; RedoAction(); }
            else if (e.Control && e.KeyCode == Keys.Z && !IsAnyTextInputFocused()) { e.SuppressKeyPress = true; UndoAction(); }
            else if (e.Control && e.KeyCode == Keys.Y && !IsAnyTextInputFocused()) { e.SuppressKeyPress = true; RedoAction(); }
            else if (e.Control && (e.KeyCode == Keys.Oemplus || e.KeyCode == Keys.Add)) { e.SuppressKeyPress = true; ChangeZoom(1.2); }
            else if (e.Control && (e.KeyCode == Keys.OemMinus || e.KeyCode == Keys.Subtract)) { e.SuppressKeyPress = true; ChangeZoom(1.0 / 1.2); }
            else if (e.Control && (e.KeyCode == Keys.D0 || e.KeyCode == Keys.NumPad0)) { e.SuppressKeyPress = true; ToggleFitWidth(); }
            else if (e.Control && e.KeyCode == Keys.C && !IsAnyTextInputFocused() && !_gridMode && _canvas.SelectedImageIndex >= 0)
            {
                e.SuppressKeyPress = true;
                CopySelectedImageAction();
            }
            else if (e.Control && e.KeyCode == Keys.X && !IsAnyTextInputFocused() && !_gridMode && _canvas.SelectedImageIndex >= 0)
            {
                e.SuppressKeyPress = true;
                CutSelectedImageAction();
            }
            else if (e.Control && e.KeyCode == Keys.V && !IsAnyTextInputFocused() && !_gridMode)
            {
                e.SuppressKeyPress = true;
                PasteImageAction();
            }
            else if (e.Control && e.KeyCode == Keys.D && !IsAnyTextInputFocused() && !_gridMode && _canvas.SelectedImageIndex >= 0)
            {
                e.SuppressKeyPress = true;
                DuplicateSelectedImageAction();
            }
            else if (!IsAnyTextInputFocused() && !_gridMode && (e.KeyCode == Keys.Delete || e.KeyCode == Keys.Back) && _canvas.HasSelectedAnnotation)
            {
                e.SuppressKeyPress = true;
                _canvas.DeleteSelectedAnnotation();
            }
            else if (!IsAnyTextInputFocused() && !_gridMode && _canvas.HasSelectedCut && (e.KeyCode == Keys.Up || e.KeyCode == Keys.Down))
            {
                e.SuppressKeyPress = true;
                float step = e.Shift ? 5f : 0.75f;
                _canvas.NudgeSelectedCut(e.KeyCode == Keys.Up ? -step : step);
            }
            else if (!IsAnyTextInputFocused() && !_gridMode && _canvas.HasSelectedNudgeable &&
                     (e.KeyCode == Keys.Left || e.KeyCode == Keys.Right || e.KeyCode == Keys.Up || e.KeyCode == Keys.Down))
            {
                e.SuppressKeyPress = true;
                float step = e.Shift ? 5f : 0.75f;
                float dx = e.KeyCode == Keys.Left ? -step : (e.KeyCode == Keys.Right ? step : 0f);
                float dy = e.KeyCode == Keys.Up ? -step : (e.KeyCode == Keys.Down ? step : 0f);
                _canvas.NudgeSelectedAnnotation(dx, dy);
            }
            else if (!IsAnyTextInputFocused() && !_gridMode && (e.KeyCode == Keys.Right || e.KeyCode == Keys.PageDown)) { e.SuppressKeyPress = true; GoNextPage(); }
            else if (!IsAnyTextInputFocused() && !_gridMode && (e.KeyCode == Keys.Left || e.KeyCode == Keys.PageUp)) { e.SuppressKeyPress = true; GoPrevPage(); }
            else if (!IsAnyTextInputFocused() && !_gridMode && e.KeyCode == Keys.Home) { e.SuppressKeyPress = true; ScrollToTop(); }
            else if (!IsAnyTextInputFocused() && !_gridMode && e.KeyCode == Keys.End) { e.SuppressKeyPress = true; ScrollToBottom(); }
            else if (!IsAnyTextInputFocused() && !e.Control && e.KeyCode == Keys.G) { e.SuppressKeyPress = true; ToggleGridMode(); }
            else if (!IsAnyTextInputFocused() && !e.Control && !_gridMode && e.KeyCode == Keys.C) { e.SuppressKeyPress = true; ToggleCropMode(); }
            else if (!IsAnyTextInputFocused() && !e.Control && !_gridMode && e.KeyCode == Keys.E) { e.SuppressKeyPress = true; if (_cropMode) ToggleCropMode(); SelectAnnotationTool(AnnotationTool.Eraser); }
            else if (!IsAnyTextInputFocused() && !e.Control && !_gridMode && e.KeyCode == Keys.M) { e.SuppressKeyPress = true; if (_cropMode) ToggleCropMode(); SelectAnnotationTool(AnnotationTool.SelectArea); }
            else if (!IsAnyTextInputFocused() && !e.Control && !_gridMode && _activeTool == AnnotationTool.Eraser && e.KeyCode == Keys.OemOpenBrackets)
            {
                e.SuppressKeyPress = true;
                float step = _eraserRadiusPts > 30f ? 6f : (_eraserRadiusPts > 14f ? 4f : 2f);
                _eraserRadiusPts = Math.Max(4f, _eraserRadiusPts - step);
                PushToolSettingsToCanvas();
                RebuildAnnotOptionsPanel();
            }
            else if (!IsAnyTextInputFocused() && !e.Control && !_gridMode && _activeTool == AnnotationTool.Eraser && e.KeyCode == Keys.OemCloseBrackets)
            {
                e.SuppressKeyPress = true;
                float step = _eraserRadiusPts >= 30f ? 6f : (_eraserRadiusPts >= 14f ? 4f : 2f);
                _eraserRadiusPts = Math.Min(120f, _eraserRadiusPts + step);
                PushToolSettingsToCanvas();
                RebuildAnnotOptionsPanel();
            }
            else if (!_gridMode && _cropMode && e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; ToggleCropMode(); }
            else if (!_gridMode && _eyedropperActive && e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; _eyedropperActive = false; PushToolSettingsToCanvas(); RebuildAnnotOptionsPanel(); UpdateToolHint(); }
            else if (!_gridMode && _canvas.HasPersistedAreaSelection && e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; _canvas.ClearPersistedAreaSelection(); SetStatus("Selection cleared", Color.FromArgb(100, 116, 139)); }
            else if (!_gridMode && _activeTool != AnnotationTool.None && e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; SelectAnnotationTool(AnnotationTool.None); }
            else if (!_gridMode && _activeTool == AnnotationTool.None && _canvas.HasSelectedAnnotation && e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; _canvas.ClearSelection(); RebuildAnnotOptionsPanel(); }
            else if (_gridMode && e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; ToggleGridMode(); }
        }

        private bool IsAnyTextInputFocused()
        {
            if (_txtOutputName != null && _txtOutputName.Focused) return true;
            if (_topPageNav != null && _topPageNav.IsInputFocused) return true;
            if (_rotDegBox != null && _rotDegBox.Focused) return true;
            if (_canvas != null && _canvas.IsInlineTextEditing) return true;
            var ac = ActiveControl;
            if (ac is TextBoxBase) return true;
            var cb = ac as ComboBox;
            if (cb != null && cb.DropDownStyle == ComboBoxStyle.DropDown) return true;
            return false;
        }

        private long MaxScrollYLong { get { return Math.Max(0L, _totalContentHeight - Math.Max(1, _canvas.ClientSize.Height)); } }
        private int MaxScrollY { get { return (int)Math.Min(int.MaxValue, MaxScrollYLong); } }
        private int MaxScrollX { get { return Math.Max(0, _contentWidth - Math.Max(1, _canvas.ClientSize.Width)); } }

        private long VScrollValueToDocY(int vVal)
        {
            if (_vScrollScale <= 1.0001) return Math.Max(0L, vVal);
            return (long)Math.Round(vVal * _vScrollScale);
        }

        private int DocYToVScrollValue(long docY)
        {
            long clamped = Math.Max(0L, Math.Min(MaxScrollYLong, docY));
            int raw = _vScrollScale <= 1.0001 ? (int)clamped : (int)Math.Round(clamped / _vScrollScale);
            int maxThumb = Math.Max(0, _vScroll.Maximum - _vScroll.LargeChange + 1);
            return Math.Max(0, Math.Min(maxThumb, raw));
        }

        private void StopSmoothScroll()
        {
            _smoothActiveY = false;
            _smoothActiveX = false;
            if (_smoothScrollTimer != null && _smoothScrollTimer.Enabled)
                _smoothScrollTimer.Stop();
        }

        private void SmoothScrollTimer_Tick(object sender, EventArgs e)
        {
            if (IsDisposed || _gridMode || _slots.Count == 0)
            {
                StopSmoothScroll();
                return;
            }

            bool movedY = false;
            bool movedX = false;
            if (_smoothActiveY)
            {
                double maxY = MaxScrollYLong;
                if (_smoothTargetY < 0) _smoothTargetY = 0;
                if (_smoothTargetY > maxY) _smoothTargetY = maxY;
                double diff = _smoothTargetY - _smoothCurY;
                if (Math.Abs(diff) < 0.75)
                {
                    _smoothCurY = _smoothTargetY;
                    _smoothActiveY = false;
                }
                else
                {
                    _smoothCurY += diff * 0.30;
                }
                long newY = Math.Max(0L, Math.Min(MaxScrollYLong, (long)Math.Round(_smoothCurY)));
                if (newY != _canvas.ScrollYLong)
                {
                    _canvas.ScrollYLong = newY;
                    if (_vScroll.Visible)
                    {
                        _suppressScrollEvent = true;
                        _vScroll.Value = DocYToVScrollValue(newY);
                        _suppressScrollEvent = false;
                    }
                    movedY = true;
                }
            }

            if (_smoothActiveX)
            {
                double maxX = MaxScrollX;
                if (_smoothTargetX < 0) _smoothTargetX = 0;
                if (_smoothTargetX > maxX) _smoothTargetX = maxX;
                double diff = _smoothTargetX - _smoothCurX;
                if (Math.Abs(diff) < 0.75)
                {
                    _smoothCurX = _smoothTargetX;
                    _smoothActiveX = false;
                }
                else
                {
                    _smoothCurX += diff * 0.30;
                }
                int newX = Math.Max(0, Math.Min(MaxScrollX, (int)Math.Round(_smoothCurX)));
                if (newX != _canvas.ScrollX)
                {
                    _canvas.ScrollX = newX;
                    if (_hScroll.Visible)
                    {
                        _suppressScrollEvent = true;
                        _hScroll.Value = Math.Max(0, Math.Min(newX, Math.Max(0, _hScroll.Maximum - _hScroll.LargeChange + 1)));
                        _suppressScrollEvent = false;
                    }
                    movedX = true;
                }
            }

            if (movedY)
            {
                SyncCurrentPageFromScroll();
                EnsureVisibleTilesAndPrefetch();
            }
            if (movedY || movedX)
            {
                _canvas.Invalidate();
            }
            if (!_smoothActiveY && !_smoothActiveX)
            {
                _smoothScrollTimer.Stop();
            }
        }

        private void ScrollToTop()
        {
            if (_slots.Count == 0) return;
            StopSmoothScroll();
            _scrollDir = -1;
            _canvas.ScrollYLong = 0;
            if (_vScroll.Visible) { _suppressScrollEvent = true; _vScroll.Value = 0; _suppressScrollEvent = false; }
            SyncCurrentPageFromScroll();
            EnsureVisibleTilesAndPrefetch();
            _canvas.Invalidate();
        }

        private void ScrollToBottom()
        {
            if (_slots.Count == 0) return;
            StopSmoothScroll();
            UpdateScrollbars();
            long maxVal = MaxScrollYLong;
            _scrollDir = 1;
            _canvas.ScrollYLong = maxVal;
            if (_vScroll.Visible) { _suppressScrollEvent = true; _vScroll.Value = DocYToVScrollValue(maxVal); _suppressScrollEvent = false; }
            SyncCurrentPageFromScroll();
            EnsureVisibleTilesAndPrefetch();
            _canvas.Invalidate();
        }

        private void PromptOpenPdf()
        {
            if (_processing) return;
            using (var ofd = new OpenFileDialog())
            {
                ofd.Title = "PDF ya Image Select Karein";
                ofd.Filter = "PDF & Images (*.pdf;*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff)|*.pdf;*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff|PDF Files (*.pdf)|*.pdf|Images (*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff)|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff|All Files (*.*)|*.*";
                ofd.Multiselect = true;
                ofd.CheckFileExists = true;
                if (!string.IsNullOrEmpty(_outputDir) && Directory.Exists(_outputDir))
                    ofd.InitialDirectory = _outputDir;

                if (ofd.ShowDialog(this) == DialogResult.OK && ofd.FileNames.Length > 0)
                {
                    if (ofd.FileNames.Length == 1 && ofd.FileNames[0].EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                        LoadPdfFile(ofd.FileNames[0]);
                    else
                        OpenFilesAsNewDocument(ofd.FileNames);
                }
            }
        }

        private void PromptAddExternalFiles(int insertBeforeCardIndex)
        {
            if (_processing) return;
            using (var ofd = new OpenFileDialog())
            {
                ofd.Title = "Add PDF / JPG / PNG Pages";
                ofd.Filter = "PDF & Images (*.pdf;*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff)|*.pdf;*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff|PDF Files (*.pdf)|*.pdf|Images (*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff)|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff";
                ofd.Multiselect = true;
                ofd.CheckFileExists = true;
                if (!string.IsNullOrEmpty(_outputDir) && Directory.Exists(_outputDir))
                    ofd.InitialDirectory = _outputDir;

                if (ofd.ShowDialog(this) == DialogResult.OK && ofd.FileNames.Length > 0)
                    AddExternalFilesAsync(ofd.FileNames, insertBeforeCardIndex, false);
            }
        }

        private void SetStatus(string text, Color color)
        {
            if (_lblStatus == null || IsDisposed) return;
            _lblStatus.Text = text;
            _lblStatus.ForeColor = color;
        }

        private static InMemoryRandomAccessStream BytesToRas(byte[] bytes)
        {
            var ras = new InMemoryRandomAccessStream();
            using (var dw = new DataWriter(ras))
            {
                dw.WriteBytes(bytes);
                WinRtSync.Await(dw.StoreAsync());
                WinRtSync.Await(dw.FlushAsync());
                dw.DetachStream();
            }
            ras.Seek(0);
            return ras;
        }

        private SourceDocument LoadPdfSourceDoc(string path, int docId, out List<PdfPageInfo> parsedPages)
        {
            return LoadPdfSourceDoc(path, docId, out parsedPages, null);
        }

        private SourceDocument LoadPdfSourceDoc(string path, int docId, out List<PdfPageInfo> parsedPages, Action<int, int> onOptimizeProgress)
        {
            byte[] bytes = File.ReadAllBytes(path);
            var reader = new PdfDocumentReader(bytes);
            bool wasEncrypted = false;
            if (reader.IsEncrypted)
            {
                wasEncrypted = true;
                bytes = PromptDecryptPdfInMemory(bytes, Path.GetFileName(path));
                reader = new PdfDocumentReader(bytes);
            }
            parsedPages = reader.GetPages();
            if (parsedPages.Count == 0)
                throw new InvalidOperationException("PDF me koi page nahi mila: " + Path.GetFileName(path));

            // Keep RawBytes 100% original/lossless for saving/splitting/compression.
            // Build an in-memory fast-preview copy ONLY if the PDF contains /JPXDecode (JPEG 2000) images,
            // because WinRT Windows.Data.Pdf decodes JPX ~25-100x slower under a process-global mutex.
            int transcodedJpx = 0;
            byte[] previewBytes = null;
            byte[] thumbPreviewBytes = null;
            try
            {
                previewBytes = PdfLosslessSplitter.BuildFastPreviewPdf(reader, out transcodedJpx, out thumbPreviewBytes, onOptimizeProgress);
            }
            catch
            {
                previewBytes = null;
                thumbPreviewBytes = null;
                transcodedJpx = 0;
            }

            bool hasTallPage = false;
            for (int i = 0; i < parsedPages.Count; i++)
            {
                if (parsedPages[i].VisualHeightPts > TALL_PAGE_THRESHOLD_PTS) { hasTallPage = true; break; }
            }

            // Load WinRT PdfDocument from in-memory stream so ZERO file lock on disk!
            var ras = BytesToRas(previewBytes ?? bytes);
            PdfDocument wdoc = null;
            try
            {
                wdoc = WinRtSync.Await(PdfDocument.LoadFromStreamAsync(ras));
            }
            catch
            {
                ras.Dispose();
                if (previewBytes != null)
                {
                    // Defensive fallback to original unmodified PDF bytes if preview load ever fails
                    previewBytes = null;
                    thumbPreviewBytes = null;
                    ras = BytesToRas(bytes);
                    try { wdoc = WinRtSync.Await(PdfDocument.LoadFromStreamAsync(ras)); }
                    catch { ras.Dispose(); throw; }
                }
                else throw;
            }

            InMemoryRandomAccessStream thumbRas = null;
            PdfDocument thumbWdoc = null;
            if (thumbPreviewBytes != null)
            {
                try
                {
                    thumbRas = BytesToRas(thumbPreviewBytes);
                    thumbWdoc = WinRtSync.Await(PdfDocument.LoadFromStreamAsync(thumbRas));
                }
                catch
                {
                    if (thumbRas != null) { try { thumbRas.Dispose(); } catch { } thumbRas = null; }
                    thumbWdoc = null;
                }
            }

            return new SourceDocument
            {
                DocId = docId,
                FilePath = path,
                DisplayName = Path.GetFileName(path),
                ShortBadge = "PDF",
                IsImage = false,
                WasEncrypted = wasEncrypted,
                RawBytes = bytes,
                PreviewBytes = (hasTallPage && previewBytes != null) ? previewBytes : null,
                WinrtDoc = wdoc,
                BackingStream = ras,
                ThumbWinrtDoc = thumbWdoc,
                ThumbBackingStream = thumbRas
            };
        }

        private byte[] PromptDecryptPdfInMemory(byte[] encryptedBytes, string fileName)
        {
            string errHint = null;
            while (true)
            {
                string subtitle = errHint != null
                    ? (errHint + "\nFile: " + fileName)
                    : ("Ye PDF password-protected hai.\nFile: " + fileName + "  —  Open karne ke liye password dalein:");
                string pwd = null;
                bool ok = false;
                if (InvokeRequired)
                {
                    Invoke((Action)(() =>
                    {
                        ok = ShowOpenPasswordDialog("Password Protected PDF", subtitle, errHint != null, out pwd);
                    }));
                }
                else
                {
                    ok = ShowOpenPasswordDialog("Password Protected PDF", subtitle, errHint != null, out pwd);
                }

                if (!ok)
                    throw new OperationCanceledException("Password dialog cancelled.");

                try
                {
                    return PdfSecurity.DecryptPdfBytesToBytes(encryptedBytes, pwd);
                }
                catch (UnauthorizedAccessException)
                {
                    errHint = "Galat password! Kripya sahi password dobara enter karein.";
                }
            }
        }

        private bool ShowOpenPasswordDialog(string title, string subtitle, bool isError, out string password)
        {
            password = null;
            using (var dlg = new Form
            {
                Text = title,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterParent,
                ClientSize = new Size(380, 186),
                MaximizeBox = false,
                MinimizeBox = false,
                BackColor = Color.White,
                Font = new Font("Segoe UI", 9.0f)
            })
            {
                var lblSub = new Label
                {
                    Text = subtitle,
                    Location = new Point(18, 14),
                    Size = new Size(344, 40),
                    ForeColor = isError ? Color.FromArgb(185, 28, 28) : Color.FromArgb(71, 85, 105),
                    Font = new Font("Segoe UI", 8.5f, isError ? FontStyle.Bold : FontStyle.Regular)
                };
                var lbl1 = new Label { Text = "Password:", Location = new Point(18, 62), AutoSize = true, Font = new Font("Segoe UI", 8.75f, FontStyle.Bold) };
                var txt1 = new TextBox { Location = new Point(18, 82), Width = 344, UseSystemPasswordChar = true, Font = new Font("Segoe UI", 9.5f) };
                var chkShow = new CheckBox { Text = "Show password", Location = new Point(18, 114), AutoSize = true, ForeColor = Color.FromArgb(71, 85, 105) };
                chkShow.CheckedChanged += (s, e) => { txt1.UseSystemPasswordChar = !chkShow.Checked; };

                var btnOk = new Button
                {
                    Text = "Open PDF",
                    Location = new Point(176, 142),
                    Size = new Size(104, 30),
                    BackColor = Color.FromArgb(37, 99, 235),
                    ForeColor = Color.White,
                    FlatStyle = FlatStyle.Flat,
                    Font = new Font("Segoe UI", 8.75f, FontStyle.Bold),
                    Cursor = Cursors.Hand
                };
                btnOk.FlatAppearance.BorderSize = 0;
                btnOk.Click += (s, e) =>
                {
                    if (string.IsNullOrEmpty(txt1.Text))
                    {
                        MessageBox.Show(dlg, "Kripya password enter karein.", "Password Required", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        txt1.Focus();
                        return;
                    }
                    dlg.DialogResult = DialogResult.OK;
                    dlg.Close();
                };
                var btnCancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(288, 142), Size = new Size(74, 30) };
                dlg.AcceptButton = btnOk;
                dlg.CancelButton = btnCancel;
                dlg.Controls.AddRange(new Control[] { lblSub, lbl1, txt1, chkShow, btnOk, btnCancel });
                dlg.Shown += (s, e) => txt1.Focus();

                if (dlg.ShowDialog(this) != DialogResult.OK) return false;
                password = txt1.Text;
                return true;
            }
        }

        private static void ReadExifOrientation(Image img, out int rotateDeg, out bool flipped)
        {
            rotateDeg = 0;
            flipped = false;
            try
            {
                const int ORIENT_TAG = 0x0112;
                foreach (var prop in img.PropertyItems)
                {
                    if (prop.Id == ORIENT_TAG && prop.Value != null && prop.Value.Length >= 2)
                    {
                        ushort o = BitConverter.ToUInt16(prop.Value, 0);
                        switch (o)
                        {
                            case 2: rotateDeg = 0; flipped = true; break;
                            case 3: rotateDeg = 180; break;
                            case 4: rotateDeg = 180; flipped = true; break;
                            case 5: rotateDeg = 270; flipped = true; break;
                            case 6: rotateDeg = 90; break;
                            case 7: rotateDeg = 90; flipped = true; break;
                            case 8: rotateDeg = 270; break;
                        }
                        break;
                    }
                }
            }
            catch { }
        }

        private SourceDocument LoadImageSourceDoc(string path, int docId)
        {
            byte[] bytes = File.ReadAllBytes(path);
            int jw = 0, jh = 0, jc = 0;
            bool jprog = false;
            bool isJpeg = PdfLosslessSplitter.TryInspectJpeg(bytes, out jw, out jh, out jc, out jprog);

            int pxW, pxH;
            int exifRot = 0;
            bool exifFlip = false;
            Bitmap thumb;

            using (var ms = new MemoryStream(bytes))
            using (var img = Image.FromStream(ms, false, true))
            {
                pxW = img.Width;
                pxH = img.Height;
                ReadExifOrientation(img, out exifRot, out exifFlip);

                // Build crisp tiny 220px thumbnail once for 0ms instant Grid painting!
                int dispPxW = (exifRot == 90 || exifRot == 270) ? pxH : pxW;
                int dispPxH = (exifRot == 90 || exifRot == 270) ? pxW : pxH;
                double tScale = Math.Min(220.0 / Math.Max(1, dispPxW), 280.0 / Math.Max(1, dispPxH));
                int tw = Math.Max(16, (int)Math.Round(pxW * tScale));
                int th = Math.Max(16, (int)Math.Round(pxH * tScale));
                thumb = new Bitmap(tw, th, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(thumb))
                {
                    g.Clear(Color.White);
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.DrawImage(img, 0, 0, tw, th);
                }
                ApplyExifRotateFlip(thumb, exifRot, exifFlip);
            }

            // Fit nicely onto A4-scale PDF points preserving exact aspect ratio!
            int effW = (exifRot == 90 || exifRot == 270) ? pxH : pxW;
            int effH = (exifRot == 90 || exifRot == 270) ? pxW : pxH;
            double wPts, hPts;
            if (effW > effH)
            {
                wPts = 841.89; // A4 landscape width
                hPts = wPts * (effH / (double)Math.Max(1, effW));
            }
            else
            {
                wPts = 595.28; // A4 portrait width
                hPts = wPts * (effH / (double)Math.Max(1, effW));
            }
            // Match raw unrotated PDF box before applying /Rotate
            double rawWPts = (exifRot == 90 || exifRot == 270) ? hPts : wPts;
            double rawHPts = (exifRot == 90 || exifRot == 270) ? wPts : hPts;

            string ext = (Path.GetExtension(path) ?? "").TrimStart('.').ToUpperInvariant();
            if (ext == "JPEG") ext = "JPG";
            if (ext.Length > 4) ext = "IMG";

            return new SourceDocument
            {
                DocId = docId,
                FilePath = path,
                DisplayName = Path.GetFileName(path),
                ShortBadge = string.IsNullOrEmpty(ext) ? "IMG" : ext,
                IsImage = true,
                RawBytes = bytes,
                IsJpeg = isJpeg,
                PixelWidth = pxW,
                PixelHeight = pxH,
                JpegComponents = jc,
                ExifRotate = exifRot,
                ExifFlipped = exifFlip,
                DefaultWidthPts = rawWPts,
                DefaultHeightPts = rawHPts,
                ThumbBmp = thumb
            };
        }

        private static void ApplyExifRotateFlip(Bitmap bmp, int rotateDeg, bool flipped)
        {
            if (!flipped && rotateDeg == 0) return;
            RotateFlipType rf = RotateFlipType.RotateNoneFlipNone;
            if (flipped)
            {
                switch (rotateDeg)
                {
                    case 90: rf = RotateFlipType.Rotate90FlipX; break;
                    case 180: rf = RotateFlipType.Rotate180FlipX; break;
                    case 270: rf = RotateFlipType.Rotate270FlipX; break;
                    default: rf = RotateFlipType.RotateNoneFlipX; break;
                }
            }
            else
            {
                switch (rotateDeg)
                {
                    case 90: rf = RotateFlipType.Rotate90FlipNone; break;
                    case 180: rf = RotateFlipType.Rotate180FlipNone; break;
                    case 270: rf = RotateFlipType.Rotate270FlipNone; break;
                }
            }
            if (rf != RotateFlipType.RotateNoneFlipNone) bmp.RotateFlip(rf);
        }

        private void LoadPdfFile(string path)
        {
            OpenFilesAsNewDocument(new[] { path });
        }

        private static bool FileMightContainJpx(string path)
        {
            try
            {
                if (!File.Exists(path) || !path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) return false;
                byte[] needle = System.Text.Encoding.ASCII.GetBytes("JPXDecode");
                byte[] buf = new byte[65536];
                int overlap = needle.Length - 1;
                byte[] tail = new byte[overlap];
                int tailLen = 0;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536))
                {
                    int read;
                    while ((read = fs.Read(buf, 0, buf.Length)) > 0)
                    {
                        for (int i = 0; i <= read - needle.Length; i++)
                        {
                            if (buf[i] != needle[0]) continue;
                            bool ok = true;
                            for (int j = 1; j < needle.Length; j++)
                                if (buf[i + j] != needle[j]) { ok = false; break; }
                            if (ok) return true;
                        }
                        if (tailLen > 0)
                        {
                            for (int start = 0; start < tailLen; start++)
                            {
                                bool ok = true;
                                for (int j = 0; j < needle.Length; j++)
                                {
                                    int pos = start + j;
                                    byte b = pos < tailLen ? tail[pos] : (pos - tailLen < read ? buf[pos - tailLen] : (byte)0);
                                    if (b != needle[j]) { ok = false; break; }
                                }
                                if (ok) return true;
                            }
                        }
                        tailLen = Math.Min(overlap, read);
                        System.Buffer.BlockCopy(buf, read - tailLen, tail, 0, tailLen);
                    }
                }
            }
            catch { }
            return false;
        }

        private void OpenFilesAsNewDocument(string[] paths)
        {
            if (_processing || paths == null || paths.Length == 0) return;

            bool anyJpx = false;
            for (int i = 0; i < paths.Length; i++)
            {
                if (FileMightContainJpx(paths[i])) { anyJpx = true; break; }
            }

            if (anyJpx)
            {
                _processing = true;
                Cursor = Cursors.WaitCursor;
                SetStatus("Optimizing PDF images for fast viewing...", Color.FromArgb(29, 78, 216));
                UpdateUiState();
                string[] pathCopy = (string[])paths.Clone();
                int lastTick = 0;
                Action<int, int> onProg = (done, total) =>
                {
                    int now = Environment.TickCount;
                    if (done < total && now - lastTick < 100) return;
                    lastTick = now;
                    if (IsDisposed) return;
                    SafeBeginInvoke(() =>
                    {
                        if (!IsDisposed && _processing)
                            SetStatus(string.Format(CultureInfo.InvariantCulture,
                                "Optimizing PDF images for fast viewing ({0}/{1})...", done, total),
                                Color.FromArgb(29, 78, 216));
                    });
                };

                ThreadPool.QueueUserWorkItem(_ =>
                {
                    List<SourceDocument> newDocs;
                    List<LoadedPage> newPages;
                    List<string> errors;
                    int nextId;
                    string firstValidPath;
                    Exception fatal = null;
                    try
                    {
                        LoadNewDocumentBatch(pathCopy, onProg, out newDocs, out newPages, out errors, out nextId, out firstValidPath);
                    }
                    catch (Exception ex)
                    {
                        newDocs = null; newPages = null; errors = null; nextId = Volatile.Read(ref _docIdSeq) + 1; firstValidPath = null;
                        fatal = ex;
                    }
                    if (IsDisposed || !IsHandleCreated)
                    {
                        if (newDocs != null) foreach (var d in newDocs) d.Dispose();
                        return;
                    }
                    SafeBeginInvoke(() =>
                    {
                        _processing = false;
                        Cursor = Cursors.Default;
                        if (IsDisposed)
                        {
                            if (newDocs != null) foreach (var d in newDocs) d.Dispose();
                            return;
                        }
                        if (fatal != null)
                        {
                            MessageBox.Show(this, "File open nahi ho saki:\n\n" + fatal.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                            SetStatus("Open failed", Color.FromArgb(185, 28, 28));
                            UpdateUiState();
                            return;
                        }
                        ApplyOpenedDocument(pathCopy.Length, newDocs, newPages, errors, nextId, firstValidPath);
                    });
                });
                return;
            }

            Cursor = Cursors.WaitCursor;
            SetStatus("Loading " + paths.Length + " file(s)...", Color.FromArgb(29, 78, 216));
            try
            {
                List<SourceDocument> newDocs;
                List<LoadedPage> newPages;
                List<string> errors;
                int nextId;
                string firstValidPath;
                LoadNewDocumentBatch(paths, null, out newDocs, out newPages, out errors, out nextId, out firstValidPath);
                ApplyOpenedDocument(paths.Length, newDocs, newPages, errors, nextId, firstValidPath);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "File open nahi ho saki:\n\n" + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                SetStatus("Open failed", Color.FromArgb(185, 28, 28));
            }
            finally
            {
                Cursor = Cursors.Default;
                UpdateUiState();
            }
        }

        private void LoadNewDocumentBatch(string[] paths, Action<int, int> onOptimizeProgress,
            out List<SourceDocument> newDocs, out List<LoadedPage> newPages, out List<string> errors,
            out int nextId, out string firstValidPath)
        {
            newDocs = new List<SourceDocument>();
            newPages = new List<LoadedPage>();
            errors = new List<string>();
            nextId = Volatile.Read(ref _docIdSeq) + 1;
            firstValidPath = null;

            foreach (string path in paths)
            {
                if (!File.Exists(path)) continue;
                try
                {
                    if (path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                    {
                        List<PdfPageInfo> pList;
                        int docId = Interlocked.Increment(ref _docIdSeq);
                        nextId = docId + 1;
                        var sd = LoadPdfSourceDoc(path, docId, out pList, onOptimizeProgress);
                        newDocs.Add(sd);
                        for (int i = 0; i < pList.Count; i++)
                        {
                            newPages.Add(new LoadedPage
                            {
                                GlobalIndex = newPages.Count,
                                SourceDocId = sd.DocId,
                                LocalPageIndex = i,
                                IsImage = false,
                                BaseRotate = pList[i].Rotate,
                                Info = pList[i]
                            });
                        }
                    }
                    else
                    {
                        int docId = Interlocked.Increment(ref _docIdSeq);
                        nextId = docId + 1;
                        var sd = LoadImageSourceDoc(path, docId);
                        newDocs.Add(sd);
                        var info = MakeImagePdfPageInfo(sd, newPages.Count);
                        newPages.Add(new LoadedPage
                        {
                            GlobalIndex = newPages.Count,
                            SourceDocId = sd.DocId,
                            LocalPageIndex = 0,
                            IsImage = true,
                            BaseRotate = sd.ExifRotate,
                            Info = info
                        });
                    }
                    if (firstValidPath == null) firstValidPath = path;
                }
                catch (OperationCanceledException)
                {
                    continue;
                }
                catch (Exception ex)
                {
                    errors.Add(Path.GetFileName(path) + ": " + ex.Message);
                }
            }
        }

        private void ApplyOpenedDocument(int requestedCount, List<SourceDocument> newDocs, List<LoadedPage> newPages,
            List<string> errors, int tempId, string firstValidPath)
        {
            try
            {
                if (newPages.Count == 0)
                {
                    foreach (var d in newDocs) d.Dispose();
                    if (errors.Count > 0)
                    {
                        MessageBox.Show(this, "Koi valid PDF ya image load nahi ho saki:\n\n" + string.Join("\n", errors.ToArray()),
                            "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        SetStatus("Failed to load file(s)", Color.FromArgb(185, 28, 28));
                    }
                    else
                    {
                        SetStatus("Cancelled", Color.FromArgb(100, 116, 139));
                    }
                    return;
                }

                DisposeDocAndCache();

                _nextDocId = tempId;
                bool anyEnc = false;
                foreach (var sd in newDocs)
                {
                    _sourceDocs[sd.DocId] = sd;
                    if (sd.WasEncrypted) anyEnc = true;
                }
                if (_btnPdfLock != null)
                {
                    _btnPdfLock.IsLocked = anyEnc;
                    _toolTip.SetToolTip(_btnPdfLock, anyEnc
                        ? "Opened from Password-Protected PDF — Click to Save/Change Password or Unlock"
                        : "PDF Password — Lock (Protect) or Unlock (Remove Password)");
                }
                _loadedPages.AddRange(newPages);
                _inputPdfPath = firstValidPath;
                _outputDir = Path.GetDirectoryName(firstValidPath);
                _currentPage = 0;
                DisposeAllStateImages();
                lock (_pageStates) { _pageStates.Clear(); }
                _undoStacks.Clear();
                _redoStacks.Clear();
                _customOrder.Clear();
                _gridUndo.Clear();
                _gridRedo.Clear();
                ClearThumbCache();
                _globalCropTemplate = new CropInsets();
                _fitWidth = true;

                string defaultOut = GetSafeOutputPath(_outputDir, Path.GetFileNameWithoutExtension(firstValidPath));
                _txtOutputName.Text = Path.GetFileName(defaultOut);
                _toolTip.SetToolTip(_txtOutputName, "Save As folder: " + _outputDir);
                _primaryDisplayName = Path.GetFileName(firstValidPath);
                _isDirty = false;
                _editVersion = 0;
                _btnSave.ResetVisualState();
                UpdateWindowTitle();

                bool openGrid = requestedCount > 1;
                if (_gridMode && !openGrid) SetGridMode(false);
                else if (!_gridMode && openGrid) SetGridMode(true);
                else if (_gridMode) RebuildGridCards(true);
                else RebuildDocumentLayout(true);

                if (_gridMode) _gridCanvas.Focus(); else _canvas.Focus();

                SetStatus("Loaded " + newPages.Count + " page" + (newPages.Count == 1 ? "" : "s") +
                    (newDocs.Count > 1 ? " from " + newDocs.Count + " files" : ""),
                    Color.FromArgb(21, 128, 61));

                ScheduleSizeAnalysis();

                if (errors.Count > 0)
                {
                    MessageBox.Show(this, "Kuch files skip ki gayi:\n\n" + string.Join("\n", errors.ToArray()),
                        "Skipped Files", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "File open nahi ho saki:\n\n" + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                SetStatus("Open failed", Color.FromArgb(185, 28, 28));
            }
            finally
            {
                Cursor = Cursors.Default;
                UpdateUiState();
            }
        }

        private static PdfPageInfo MakeImagePdfPageInfo(SourceDocument sd, int globalIndex)
        {
            return new PdfPageInfo
            {
                Index = globalIndex,
                MediaX0 = 0, MediaY0 = 0, MediaX1 = sd.DefaultWidthPts, MediaY1 = sd.DefaultHeightPts,
                CropX0 = 0, CropY0 = 0, CropX1 = sd.DefaultWidthPts, CropY1 = sd.DefaultHeightPts,
                Rotate = sd.ExifRotate
            };
        }

        private void Grid_ExternalFilesDropped(string[] files, int insertBeforeIdx)
        {
            AddExternalFilesAsync(files, insertBeforeIdx, false);
        }

        private void DisposeAllStateImages()
        {
            var seenImgs = new HashSet<ImageAnnotation>();
            var seenBmps = new HashSet<Bitmap>();
            Action<PageEditState> collect = st =>
            {
                if (st == null || st.Annotations == null || st.Annotations.Images == null) return;
                for (int i = 0; i < st.Annotations.Images.Count; i++)
                {
                    var im = st.Annotations.Images[i];
                    if (im == null || !seenImgs.Add(im)) continue;
                    im.InvalidateCache();
                    if (im.RawBitmap != null && seenBmps.Add(im.RawBitmap))
                    {
                        try { im.RawBitmap.Dispose(); } catch { }
                        im.RawBitmap = null;
                    }
                }
            };
            lock (_pageStates)
            {
                foreach (var kv in _pageStates) collect(kv.Value);
            }
            foreach (var kv in _undoStacks) foreach (var st in kv.Value) collect(st);
            foreach (var kv in _redoStacks) foreach (var st in kv.Value) collect(st);
        }

        private void AddExternalFilesAsync(string[] paths, int insertBeforeIdx, bool switchToGrid)
        {
            if (_processing || paths == null || paths.Length == 0) return;

            if (!HasAnyPages)
            {
                OpenFilesAsNewDocument(paths);
                return;
            }

            _processing = true;
            Cursor = Cursors.WaitCursor;
            SetStatus("Adding " + paths.Length + " file(s)...", Color.FromArgb(29, 78, 216));
            UpdateUiState();

            string[] fileCopy = (string[])paths.Clone();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                var addedDocs = new List<SourceDocument>();
                var addedPages = new List<LoadedPage>();
                var errors = new List<string>();

                for (int f = 0; f < fileCopy.Length; f++)
                {
                    string fp = fileCopy[f];
                    if (!IsDisposed)
                    {
                        string fname = Path.GetFileName(fp);
                        int step = f + 1;
                        SafeBeginInvoke(() =>
                        {
                            if (!IsDisposed)
                                SetStatus(string.Format("Adding {0}/{1}: {2}...", step, fileCopy.Length, fname), Color.FromArgb(29, 78, 216));
                        });
                    }

                    try
                    {
                        if (fp.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                        {
                            List<PdfPageInfo> pList;
                            int docId = Interlocked.Increment(ref _docIdSeq);
                            var sd = LoadPdfSourceDoc(fp, docId, out pList);
                            addedDocs.Add(sd);
                            for (int i = 0; i < pList.Count; i++)
                            {
                                addedPages.Add(new LoadedPage
                                {
                                    SourceDocId = sd.DocId,
                                    LocalPageIndex = i,
                                    IsImage = false,
                                    BaseRotate = pList[i].Rotate,
                                    Info = pList[i]
                                });
                            }
                        }
                        else if (PageGridCanvas.IsSupportedExternalFile(fp))
                        {
                            int docId = Interlocked.Increment(ref _docIdSeq);
                            var sd = LoadImageSourceDoc(fp, docId);
                            addedDocs.Add(sd);
                            addedPages.Add(new LoadedPage
                            {
                                SourceDocId = sd.DocId,
                                LocalPageIndex = 0,
                                IsImage = true,
                                BaseRotate = sd.ExifRotate,
                                Info = MakeImagePdfPageInfo(sd, 0)
                            });
                        }
                        else
                        {
                            errors.Add(Path.GetFileName(fp) + ": unsupported format");
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // User cancelled the password dialog — silently skip!
                    }
                    catch (Exception ex)
                    {
                        errors.Add(Path.GetFileName(fp) + ": " + ex.Message);
                    }
                }

                if (IsDisposed || !IsHandleCreated)
                {
                    foreach (var d in addedDocs) d.Dispose();
                    return;
                }
                SafeBeginInvoke(() =>
                {
                    _processing = false;
                    Cursor = Cursors.Default;
                    if (IsDisposed)
                    {
                        foreach (var d in addedDocs) d.Dispose();
                        return;
                    }

                    if (addedPages.Count > 0)
                    {
                        SyncCustomOrder();
                        _gridUndo.Push(new GridHistoryItem
                        {
                            IsOrderChange = true,
                            OrderSnapshot = new List<PageSliceKey>(_customOrder)
                        });
                        _gridRedo.Clear();

                        _nextDocId = Math.Max(_nextDocId, Volatile.Read(ref _docIdSeq) + 1);
                            foreach (var sd in addedDocs)
                            {
                                _sourceDocs[sd.DocId] = sd;
                                if (sd.IsImage && sd.ThumbBmp != null)
                                {
                                    // Pre-seed thumbnail cache? Key computed dynamically; DrawGridThumb handles sd.ThumbBmp directly in 0ms!
                                }
                            }

                            var newKeys = new List<PageSliceKey>(addedPages.Count);
                            foreach (var lp in addedPages)
                            {
                                int gIdx = _loadedPages.Count;
                                lp.GlobalIndex = gIdx;
                                lp.Info.Index = gIdx;
                                _loadedPages.Add(lp);
                                var st = new PageEditState();
                                if (_chkCropAll.Checked && !_globalCropTemplate.IsZero)
                                    st.SliceCrops[0] = _globalCropTemplate;
                                _pageStates[gIdx] = st;
                                newKeys.Add(new PageSliceKey(gIdx, 0));
                            }

                            int insPos = Math.Max(0, Math.Min(_customOrder.Count, insertBeforeIdx));
                            _customOrder.InsertRange(insPos, newKeys);
                            MarkDirty();
                            ScheduleSizeAnalysis();

                            if (switchToGrid && !_gridMode) SetGridMode(true);
                            else if (_gridMode) RebuildGridCards(false);
                            else _canvas.Invalidate();

                            SetStatus(string.Format("Added {0} page{1} at position #{2}",
                                addedPages.Count, addedPages.Count == 1 ? "" : "s", insPos + 1),
                                Color.FromArgb(21, 128, 61));
                        }
                        else
                        {
                            foreach (var d in addedDocs) d.Dispose();
                            SetStatus("No valid pages added", Color.FromArgb(185, 28, 28));
                        }

                        UpdateUiState();

                        if (errors.Count > 0)
                        {
                            MessageBox.Show(this, "Kuch files add nahi ho saki:\n\n" + string.Join("\n", errors.ToArray()),
                                "Skipped Files", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        }
                    });
            });
        }

        private static string GetSafeOutputPath(string dir, string baseNameWithoutExt)
        {
            string cleanBase = string.IsNullOrWhiteSpace(baseNameWithoutExt) ? "output" : baseNameWithoutExt.Trim();
            string candidate = Path.Combine(dir, cleanBase + "_A4.pdf");
            if (!File.Exists(candidate)) return candidate;
            int i = 1;
            while (true)
            {
                candidate = Path.Combine(dir, cleanBase + "_A4_" + i + ".pdf");
                if (!File.Exists(candidate)) return candidate;
                i++;
            }
        }

        private string GetTargetOutputPath(bool allowSameAsInput)
        {
            string baseDir = !string.IsNullOrEmpty(_outputDir) ? _outputDir
                : (!string.IsNullOrEmpty(_inputPdfPath) ? Path.GetDirectoryName(_inputPdfPath) : Environment.GetFolderPath(Environment.SpecialFolder.Desktop));
            string rawName = (_txtOutputName.Text ?? "").Trim();
            if (string.IsNullOrEmpty(rawName))
            {
                string stem = !string.IsNullOrEmpty(_inputPdfPath) ? Path.GetFileNameWithoutExtension(_inputPdfPath) : "output";
                rawName = stem + "_A4.pdf";
            }
            foreach (char c in Path.GetInvalidFileNameChars())
                rawName = rawName.Replace(c, '_');
            if (!rawName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                rawName += ".pdf";
            string target = Path.Combine(baseDir, rawName);

            if (!allowSameAsInput && !string.IsNullOrEmpty(_inputPdfPath) &&
                string.Equals(Path.GetFullPath(target), Path.GetFullPath(_inputPdfPath), StringComparison.OrdinalIgnoreCase))
            {
                string stem = Path.GetFileNameWithoutExtension(rawName);
                target = Path.Combine(baseDir, stem + "_A4.pdf");
            }
            return target;
        }

        private void UpdateWindowTitle()
        {
            if (string.IsNullOrEmpty(_primaryDisplayName))
                Text = "PDF Split Tool — Fast Lossless";
            else
                Text = (_isDirty ? "● " : "") + "PDF Split Tool — " + _primaryDisplayName;
        }

        private void MarkDirty()
        {
            _editVersion++;
            if (!_isDirty)
            {
                _isDirty = true;
                _btnSave.SetDirty(true);
                UpdateWindowTitle();
            }
        }

        private void SaveDirectAction()
        {
            if (_processing || !HasAnyPages) return;
            // Overwrite the original opened PDF directly (never overwrite an image file with PDF bytes!)
            if (string.IsNullOrEmpty(_inputPdfPath) || !_inputPdfPath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                SaveAsAction();
                return;
            }
            string outPath = Path.GetFullPath(_inputPdfPath);
            StartProcessing(outPath, true, true);
        }

        private void SaveAsAction()
        {
            if (_processing || !HasAnyPages) return;
            using (var sfd = new SaveFileDialog())
            {
                sfd.Title = "Save PDF As...";
                sfd.Filter = "PDF Files (*.pdf)|*.pdf";
                sfd.OverwritePrompt = true;
                string initDir = !string.IsNullOrEmpty(_outputDir) && Directory.Exists(_outputDir)
                    ? _outputDir
                    : (!string.IsNullOrEmpty(_inputPdfPath) ? Path.GetDirectoryName(_inputPdfPath) : Environment.GetFolderPath(Environment.SpecialFolder.Desktop));
                sfd.InitialDirectory = initDir;
                string cur = (_txtOutputName.Text ?? "").Trim();
                if (string.IsNullOrEmpty(cur))
                {
                    string stem = !string.IsNullOrEmpty(_inputPdfPath) ? Path.GetFileNameWithoutExtension(_inputPdfPath) : "output";
                    cur = stem + "_A4.pdf";
                }
                if (!cur.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) cur += ".pdf";
                sfd.FileName = Path.GetFileName(cur);

                if (sfd.ShowDialog(this) == DialogResult.OK)
                {
                    _outputDir = Path.GetDirectoryName(sfd.FileName);
                    _txtOutputName.Text = Path.GetFileName(sfd.FileName);
                    _toolTip.SetToolTip(_txtOutputName, "Save As folder: " + _outputDir);
                    StartProcessing(sfd.FileName, true, false);
                }
            }
        }

        private int ComputeTargetPixelWidth(int pageIndex)
        {
            if (pageIndex < 0 || pageIndex >= _loadedPages.Count) return 800;
            double pw = _loadedPages[pageIndex].Info.VisualWidthPts;
            if (pw <= 1) pw = 595;

            int targetW;
            if (_fitWidth)
            {
                int avail = Math.Max(320, _canvas.ClientSize.Width - 52);
                targetW = Math.Min(1800, Math.Max(320, avail));
                _zoomScale = targetW / pw;
            }
            else
            {
                targetW = (int)Math.Round(pw * _zoomScale);
                targetW = Math.Min(2600, Math.Max(220, targetW));
            }
            targetW = ((targetW + 4) / 8) * 8;
            return targetW;
        }

        private CachedTiledDoc GetOrBuildTiledDoc(int pageIndex)
        {
            int gen = Volatile.Read(ref _loadGeneration);
            if (pageIndex < 0 || pageIndex >= _loadedPages.Count) return null;
            int docId;
            int localPage;
            byte[] rawBytes;
            string tkey;
            lock (_winrtLock)
            {
                if (gen != Volatile.Read(ref _loadGeneration) || pageIndex < 0 || pageIndex >= _loadedPages.Count) return null;
                var lp = _loadedPages[pageIndex];
                if (lp.IsImage) return null;
                SourceDocument sd;
                if (!_sourceDocs.TryGetValue(lp.SourceDocId, out sd) || sd.RawBytes == null) return null;
                docId = lp.SourceDocId;
                localPage = lp.LocalPageIndex;
                rawBytes = sd.PreviewBytes ?? sd.RawBytes;
                tkey = docId + ":" + localPage;
                lock (_tiledCacheLock)
                {
                    CachedTiledDoc hit;
                    if (_tiledDocCache.TryGetValue(tkey, out hit)) return hit;
                }
            }

            lock (_tiledBuildLock)
            {
                if (gen != Volatile.Read(ref _loadGeneration)) return null;
                lock (_tiledCacheLock)
                {
                    CachedTiledDoc hit2;
                    if (_tiledDocCache.TryGetValue(tkey, out hit2)) return hit2;
                }

                List<double[]> ranges;
                byte[] tiledBytes = PdfLosslessSplitter.BuildSinglePageTiledPreview(rawBytes, localPage, TILE_HEIGHT_PTS, out ranges);
                var ras = BytesToRas(tiledBytes);
                PdfDocument vdoc = null;
                try
                {
                    vdoc = WinRtSync.Await(PdfDocument.LoadFromStreamAsync(ras));
                }
                catch
                {
                    try { ras.Dispose(); } catch { }
                    return null;
                }

                var entry = new CachedTiledDoc { Doc = vdoc, BackingStream = ras, Ranges = ranges };
                lock (_winrtLock)
                {
                    if (gen != Volatile.Read(ref _loadGeneration) || !_sourceDocs.ContainsKey(docId))
                    {
                        entry.Dispose();
                        return null;
                    }
                    lock (_tiledCacheLock)
                    {
                        CachedTiledDoc existing;
                        if (_tiledDocCache.TryGetValue(tkey, out existing))
                        {
                            entry.Dispose();
                            return existing;
                        }
                        _tiledDocCache[tkey] = entry;
                        return entry;
                    }
                }
            }
        }

        private Bitmap RenderTiledSliceBitmap(CachedTiledDoc tiled, double vw, double sx0, double sy0, double sx1, double sy1,
            int destWidthPx, int maxOutHeightPx, bool opaqueRgb24, ref byte[] reusableBuf)
        {
            if (tiled == null || tiled.Doc == null || tiled.Ranges == null || tiled.Ranges.Count == 0) return null;
            double clipW = Math.Max(1.0, sx1 - sx0);
            double clipH = Math.Max(1.0, sy1 - sy0);
            double scale = destWidthPx / clipW;
            int outW = Math.Max(1, destWidthPx);
            int outH = Math.Max(1, (int)Math.Round(clipH * scale));
            if (maxOutHeightPx > 0 && outH > maxOutHeightPx)
            {
                double clamp = (double)maxOutHeightPx / outH;
                outW = Math.Max(1, (int)Math.Round(outW * clamp));
                outH = maxOutHeightPx;
            }
            double drawScale = outH / clipH;

            // Collect intersecting virtual tiles
            var hits = new List<int>(2);
            for (int i = 0; i < tiled.Ranges.Count; i++)
            {
                double ty0 = tiled.Ranges[i][0];
                double ty1 = tiled.Ranges[i][1];
                if (ty1 <= sy0 || ty0 >= sy1) continue;
                hits.Add(i);
            }
            if (hits.Count == 0) return null;

            // Fast single-tile direct SourceRect path (zero extra stitching Bitmap!)
            if (hits.Count == 1)
            {
                int ti = hits[0];
                double ty0 = tiled.Ranges[ti][0];
                double ty1 = tiled.Ranges[ti][1];
                double iy0 = Math.Max(sy0, ty0);
                double iy1 = Math.Min(sy1, ty1);
                double tileH = Math.Max(1.0, ty1 - ty0);
                int byteLen;
                if (!RenderSliceRawBmpFromDoc(tiled.Doc, (uint)ti, vw, tileH, sx0, iy0 - ty0, sx1, iy1 - ty0,
                    outW, outH, ref reusableBuf, out byteLen))
                    return null;
                return DecodeRawBmpToBitmap(reusableBuf, byteLen, opaqueRgb24);
            }

            // Multi-tile boundary stitch using exact per-tile SourceRect strips
            var fmt = opaqueRgb24 ? PixelFormat.Format24bppRgb : PixelFormat.Format32bppPArgb;
            var outBmp = new Bitmap(outW, outH, fmt);
            using (var g = Graphics.FromImage(outBmp))
            {
                g.Clear(Color.White);
                g.CompositingMode = CompositingMode.SourceCopy;
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                for (int k = 0; k < hits.Count; k++)
                {
                    int ti = hits[k];
                    double ty0 = tiled.Ranges[ti][0];
                    double ty1 = tiled.Ranges[ti][1];
                    double iy0 = Math.Max(sy0, ty0);
                    double iy1 = Math.Min(sy1, ty1);
                    if (iy1 <= iy0) continue;

                    int yStart = Math.Max(0, Math.Min(outH - 1, (int)Math.Round((iy0 - sy0) * drawScale)));
                    int yEnd = Math.Max(yStart, Math.Min(outH, (int)Math.Round((iy1 - sy0) * drawScale)));
                    int stripH = yEnd - yStart;
                    if (stripH <= 0) continue;

                    double tileH = Math.Max(1.0, ty1 - ty0);
                    int byteLen;
                    if (!RenderSliceRawBmpFromDoc(tiled.Doc, (uint)ti, vw, tileH, sx0, iy0 - ty0, sx1, iy1 - ty0,
                        outW, stripH, ref reusableBuf, out byteLen))
                        continue;
                    using (Bitmap strip = DecodeRawBmpToBitmap(reusableBuf, byteLen, opaqueRgb24))
                    {
                        if (strip != null)
                            g.DrawImage(strip, new Rectangle(0, yStart, outW, stripH), new Rectangle(0, 0, strip.Width, strip.Height), GraphicsUnit.Pixel);
                    }
                }
            }
            return outBmp;
        }

        private PageRenderSource BuildPageSource(int pageIndex, int pxW)
        {
            var lp = _loadedPages[pageIndex];
            var pInfo = lp.Info;
            var src = new PageRenderSource { PixelWidth = pxW };
            SourceDocument sd;
            if (!_sourceDocs.TryGetValue(lp.SourceDocId, out sd)) return src;
            double scale = pxW / Math.Max(1.0, pInfo.VisualWidthPts);

            if (lp.IsImage)
            {
                int hPx = Math.Max(1, (int)Math.Round(pInfo.VisualHeightPts * scale));
                src.IsVirtualTiled = false;
                src.Doc = null;
                src.Tiles.Add(new TileDef
                {
                    TileIndex = 0,
                    DocPageIndex = 0,
                    YTopPts = 0,
                    YBotPts = pInfo.VisualHeightPts,
                    TopPx = 0,
                    HeightPx = hPx
                });
                src.TotalPixelHeight = hPx;
                return src;
            }

            if (pInfo.VisualHeightPts > TALL_PAGE_THRESHOLD_PTS)
            {
                CachedTiledDoc tiled = GetOrBuildTiledDoc(pageIndex);
                if (tiled != null)
                {
                    src.IsVirtualTiled = true;
                    src.OwnsBackingStream = false;
                    src.BackingStream = tiled.BackingStream;
                    src.Doc = tiled.Doc;

                    int curTop = 0;
                    for (int i = 0; i < tiled.Ranges.Count; i++)
                    {
                        double y0 = tiled.Ranges[i][0];
                        double y1 = tiled.Ranges[i][1];
                        int hPx = Math.Max(1, (int)Math.Round((y1 - y0) * scale));
                        src.Tiles.Add(new TileDef
                        {
                            TileIndex = i,
                            DocPageIndex = (uint)i,
                            YTopPts = y0,
                            YBotPts = y1,
                            TopPx = curTop,
                            HeightPx = hPx
                        });
                        curTop += hPx;
                    }
                    src.TotalPixelHeight = Math.Max(1, curTop);
                }
            }
            else
            {
                int hPx = Math.Max(1, (int)Math.Round(pInfo.VisualHeightPts * scale));
                src.IsVirtualTiled = false;
                src.Doc = sd.WinrtDoc;
                src.Tiles.Add(new TileDef
                {
                    TileIndex = 0,
                    DocPageIndex = (uint)lp.LocalPageIndex,
                    YTopPts = 0,
                    YBotPts = pInfo.VisualHeightPts,
                    TopPx = 0,
                    HeightPx = hPx
                });
                src.TotalPixelHeight = hPx;
            }
            return src;
        }

        private const int PAGE_GAP_PX = 14;
        private const int DOC_PAD_TOP = 16;
        private const int DOC_PAD_BOT = 20;
        private const int DOC_PAD_SIDE = 24;

        private void ResetTileWorkerForNewGeneration()
        {
            Interlocked.Increment(ref _loadGeneration);
            lock (_cacheLock)
            {
                _tileFailed.Clear();
                _tiledBuildFailed.Clear();
                _tileWorkerRunning = false;
                _tileWorkerToken++;
                Monitor.PulseAll(_cacheLock);
            }
        }

        private PageRenderSource BuildFastPageSource(int pageIndex, int pxW)
        {
            var lp = _loadedPages[pageIndex];
            var pInfo = lp.Info;
            var src = new PageRenderSource { PixelWidth = pxW };
            SourceDocument sd;
            if (!_sourceDocs.TryGetValue(lp.SourceDocId, out sd)) return src;
            double scale = pxW / Math.Max(1.0, pInfo.VisualWidthPts);
            int hPx = Math.Max(1, (int)Math.Round(pInfo.VisualHeightPts * scale));

            if (lp.IsImage)
            {
                src.IsVirtualTiled = false;
                src.Doc = null;
                src.Tiles.Add(new TileDef
                {
                    TileIndex = 0,
                    DocPageIndex = 0,
                    YTopPts = 0,
                    YBotPts = pInfo.VisualHeightPts,
                    TopPx = 0,
                    HeightPx = hPx
                });
                src.TotalPixelHeight = hPx;
                return src;
            }

            if (pInfo.VisualHeightPts > TALL_PAGE_THRESHOLD_PTS)
            {
                // Non-blocking: return cached tiled doc immediately if warm, otherwise worker builds it off UI thread!
                string tkey = lp.SourceDocId + ":" + lp.LocalPageIndex;
                CachedTiledDoc tiled = null;
                lock (_tiledCacheLock) { _tiledDocCache.TryGetValue(tkey, out tiled); }
                if (tiled != null)
                {
                    src.IsVirtualTiled = true;
                    src.OwnsBackingStream = false;
                    src.BackingStream = tiled.BackingStream;
                    src.Doc = tiled.Doc;
                    int curTop = 0;
                    for (int i = 0; i < tiled.Ranges.Count; i++)
                    {
                        double y0 = tiled.Ranges[i][0];
                        double y1 = tiled.Ranges[i][1];
                        int thPx = Math.Max(1, (int)Math.Round((y1 - y0) * scale));
                        src.Tiles.Add(new TileDef
                        {
                            TileIndex = i,
                            DocPageIndex = (uint)i,
                            YTopPts = y0,
                            YBotPts = y1,
                            TopPx = curTop,
                            HeightPx = thPx
                        });
                        curTop += thPx;
                    }
                    src.TotalPixelHeight = Math.Max(1, curTop);
                    return src;
                }
                return null;
            }

            src.IsVirtualTiled = false;
            src.Doc = sd.WinrtDoc;
            src.Tiles.Add(new TileDef
            {
                TileIndex = 0,
                DocPageIndex = (uint)lp.LocalPageIndex,
                YTopPts = 0,
                YBotPts = pInfo.VisualHeightPts,
                TopPx = 0,
                HeightPx = hPx
            });
            src.TotalPixelHeight = hPx;
            return src;
        }

        private void RebuildDocumentLayout(bool resetScroll)
        {
            StopSmoothScroll();
            if (_loadedPages.Count == 0)
            {
                _slots.Clear();
                _totalContentHeight = 0;
                _contentWidth = 0;
                lock (_cacheLock) { _workerSlotsSnap = new List<WorkerSlotSnap>(); }
                _canvas.SetDocumentLayout(_slots, 0, 0, 0);
                UpdateScrollbars();
                UpdateUiState();
                return;
            }

            if (_currentPage < 0) _currentPage = 0;
            if (_currentPage >= _loadedPages.Count) _currentPage = _loadedPages.Count - 1;

            ResetTileWorkerForNewGeneration();
            foreach (var oldSlot in _slots)
            {
                if (oldSlot.Source != null) oldSlot.Source.Dispose();
            }
            _slots.Clear();

            int availW = Math.Max(320, _canvas.ClientSize.Width - 52);
            if (_fitWidth)
            {
                double refPw = Math.Max(1.0, _loadedPages[_currentPage].Info.VisualWidthPts);
                int refW = Math.Min(1800, Math.Max(320, availW));
                refW = ((refW + 4) / 8) * 8;
                _zoomScale = refW / refPw;
            }
            UpdateZoomLabel();

            long y = DOC_PAD_TOP;
            int maxW = 0;
            for (int i = 0; i < _loadedPages.Count; i++)
            {
                var lp = _loadedPages[i];
                double pw = Math.Max(1.0, lp.Info.VisualWidthPts);
                double ph = Math.Max(1.0, lp.Info.VisualHeightPts);
                int pxW;
                if (_fitWidth)
                {
                    pxW = Math.Min(1800, Math.Max(320, availW));
                    pxW = ((pxW + 4) / 8) * 8;
                }
                else
                {
                    pxW = (int)Math.Round(pw * _zoomScale);
                    pxW = Math.Min(2600, Math.Max(220, pxW));
                    pxW = ((pxW + 4) / 8) * 8;
                }

                double scale = pxW / pw;
                bool isTall = !lp.IsImage && ph > TALL_PAGE_THRESHOLD_PTS;
                PageRenderSource src = BuildFastPageSource(i, pxW);
                int hPx = src != null ? src.TotalPixelHeight : Math.Max(1, (int)Math.Round(ph * scale));

                var slot = new PageLayoutSlot
                {
                    PageIndex = i,
                    SourceDocId = lp.SourceDocId,
                    LocalPageIndex = lp.LocalPageIndex,
                    IsImage = lp.IsImage,
                    IsTall = isTall,
                    PdfW = pw,
                    PdfH = ph,
                    WidthPx = pxW,
                    HeightPx = hPx,
                    TopPx = y,
                    Source = src
                };
                _slots.Add(slot);
                if (pxW > maxW) maxW = pxW;
                y += hPx;
                if (i < _loadedPages.Count - 1) y += PAGE_GAP_PX;
            }
            y += DOC_PAD_BOT;

            _totalContentHeight = y;
            _contentWidth = maxW + DOC_PAD_SIDE * 2;
            PushWorkerSlotsSnapshot();

            _canvas.SetDocumentLayout(_slots, _contentWidth, _totalContentHeight, _currentPage);
            if (resetScroll)
            {
                _canvas.ScrollX = 0;
                _canvas.ScrollYLong = (_currentPage > 0 && _currentPage < _slots.Count)
                    ? Math.Max(0L, _slots[_currentPage].TopPx - DOC_PAD_TOP)
                    : 0L;
            }
            UpdateScrollbars();
            RenderVisibleTilesSync();
            SyncCurrentPageFromScroll();
            UpdateUiState();
            EnsureVisibleTilesAndPrefetch();
            _canvas.Invalidate();
        }

        private void RelayoutDocument(bool preserveAnchor)
        {
            if (_loadedPages.Count == 0 || _slots.Count != _loadedPages.Count)
            {
                RebuildDocumentLayout(false);
                return;
            }
            StopSmoothScroll();

            int anchorPage = _currentPage;
            double anchorRatio = 0.0;
            int oldViewCenterOffset = 0;
            if (preserveAnchor && _slots.Count > 0)
            {
                long anchorDocY = _canvas.ScrollYLong + Math.Max(0, _canvas.ClientSize.Height / 3);
                anchorPage = FindSlotIndexAtDocY(anchorDocY);
                var oldS = _slots[anchorPage];
                anchorRatio = oldS.HeightPx > 0 ? Math.Max(0.0, Math.Min(1.0, (anchorDocY - oldS.TopPx) / (double)oldS.HeightPx)) : 0.0;
                oldViewCenterOffset = Math.Max(0, _canvas.ClientSize.Height / 3);
            }

            int availW = Math.Max(320, _canvas.ClientSize.Width - 52);
            if (_fitWidth)
            {
                double refPw = Math.Max(1.0, _loadedPages[Math.Max(0, anchorPage)].Info.VisualWidthPts);
                int refW = Math.Min(1800, Math.Max(320, availW));
                refW = ((refW + 4) / 8) * 8;
                _zoomScale = refW / refPw;
            }
            UpdateZoomLabel();

            bool anyWidthChanged = false;
            var newWidths = new int[_slots.Count];
            for (int i = 0; i < _slots.Count; i++)
            {
                var slot = _slots[i];
                int newW;
                if (_fitWidth)
                {
                    newW = Math.Min(1800, Math.Max(320, availW));
                    newW = ((newW + 4) / 8) * 8;
                }
                else
                {
                    newW = (int)Math.Round(slot.PdfW * _zoomScale);
                    newW = Math.Min(2600, Math.Max(220, newW));
                    newW = ((newW + 4) / 8) * 8;
                }
                newWidths[i] = newW;
                if (newW != slot.WidthPx) anyWidthChanged = true;
            }

            // Reset worker generation BEFORE mutating TileDef/slot geometries so background worker never races live lists!
            if (anyWidthChanged) ResetTileWorkerForNewGeneration();

            long y = DOC_PAD_TOP;
            int maxW = 0;
            for (int i = 0; i < _slots.Count; i++)
            {
                var slot = _slots[i];
                int newW = newWidths[i];
                double scale = newW / Math.Max(1.0, slot.PdfW);
                slot.WidthPx = newW;
                slot.TopPx = y;

                if (slot.Source != null)
                {
                    slot.Source.PixelWidth = newW;
                    int curTop = 0;
                    for (int ti = 0; ti < slot.Source.Tiles.Count; ti++)
                    {
                        var t = slot.Source.Tiles[ti];
                        t.TopPx = curTop;
                        t.HeightPx = Math.Max(1, (int)Math.Round((t.YBotPts - t.YTopPts) * scale));
                        curTop += t.HeightPx;
                    }
                    slot.Source.TotalPixelHeight = Math.Max(1, curTop);
                    slot.HeightPx = slot.Source.TotalPixelHeight;
                }
                else
                {
                    slot.HeightPx = Math.Max(1, (int)Math.Round(slot.PdfH * scale));
                }

                if (newW > maxW) maxW = newW;
                y += slot.HeightPx;
                if (i < _slots.Count - 1) y += PAGE_GAP_PX;
            }
            y += DOC_PAD_BOT;

            _totalContentHeight = y;
            _contentWidth = maxW + DOC_PAD_SIDE * 2;
            PushWorkerSlotsSnapshot();

            _canvas.UpdateDocumentLayoutMetrics(_contentWidth, _totalContentHeight);
            if (preserveAnchor && anchorPage >= 0 && anchorPage < _slots.Count)
            {
                var ns = _slots[anchorPage];
                long newDocY = ns.TopPx + (long)Math.Round(anchorRatio * ns.HeightPx) - oldViewCenterOffset;
                _canvas.ScrollYLong = Math.Max(0L, Math.Min(MaxScrollYLong, newDocY));
            }
            UpdateScrollbars();
            SyncCurrentPageFromScroll();
            EnsureVisibleTilesAndPrefetch();
            _canvas.Invalidate();
        }

        private void PushWorkerSlotsSnapshot()
        {
            var snap = new List<WorkerSlotSnap>(_slots.Count);
            for (int i = 0; i < _slots.Count; i++)
            {
                var s = _slots[i];
                PageRenderSource srcSnap = null;
                if (s.Source != null)
                {
                    var clonedTiles = new List<TileDef>(s.Source.Tiles.Count);
                    for (int ti = 0; ti < s.Source.Tiles.Count; ti++)
                    {
                        var t = s.Source.Tiles[ti];
                        clonedTiles.Add(new TileDef
                        {
                            TileIndex = t.TileIndex,
                            DocPageIndex = t.DocPageIndex,
                            YTopPts = t.YTopPts,
                            YBotPts = t.YBotPts,
                            TopPx = t.TopPx,
                            HeightPx = t.HeightPx
                        });
                    }
                    srcSnap = new PageRenderSource
                    {
                        Doc = s.Source.Doc,
                        IsVirtualTiled = s.Source.IsVirtualTiled,
                        OwnsBackingStream = false,
                        Tiles = clonedTiles,
                        PixelWidth = s.Source.PixelWidth,
                        TotalPixelHeight = s.Source.TotalPixelHeight
                    };
                }
                snap.Add(new WorkerSlotSnap
                {
                    PageIndex = s.PageIndex,
                    SourceDocId = s.SourceDocId,
                    LocalPageIndex = s.LocalPageIndex,
                    IsImage = s.IsImage,
                    IsTall = s.IsTall,
                    PdfW = s.PdfW,
                    PdfH = s.PdfH,
                    WidthPx = s.WidthPx,
                    HeightPx = s.HeightPx,
                    TopPx = s.TopPx,
                    Source = srcSnap,
                    TiledBuildFailed = s.TiledBuildFailed
                });
            }
            lock (_cacheLock)
            {
                _workerSlotsSnap = snap;
                Monitor.PulseAll(_cacheLock);
            }
        }

        private int FindSlotIndexAtDocY(long docY)
        {
            int n = _slots.Count;
            if (n == 0) return -1;
            int lo = 0, hi = n - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                var s = _slots[mid];
                if (docY < s.TopPx) hi = mid - 1;
                else if (docY > s.BottomPx + PAGE_GAP_PX) lo = mid + 1;
                else return mid;
            }
            return Math.Max(0, Math.Min(n - 1, lo));
        }

        private void SyncCurrentPageFromScroll()
        {
            if (_slots.Count == 0) return;
            long viewTop = _canvas.ScrollYLong;
            long vh = Math.Max(1, _canvas.ClientSize.Height);
            long viewBot = viewTop + vh;
            int first = Math.Max(0, FindSlotIndexAtDocY(viewTop) - 1);
            int bestPage = Math.Max(0, Math.Min(_slots.Count - 1, _currentPage));
            long bestOverlap = -1;
            long center = viewTop + (vh >> 1);
            long bestCenterDist = long.MaxValue;

            for (int i = first; i < _slots.Count; i++)
            {
                var s = _slots[i];
                if (s.TopPx > viewBot) break;
                long ovTop = Math.Max(viewTop, s.TopPx);
                long ovBot = Math.Min(viewBot, s.BottomPx);
                long ov = Math.Max(0L, ovBot - ovTop);
                long cDist = Math.Abs(((s.TopPx + s.BottomPx) >> 1) - center);
                if (ov > bestOverlap || (ov == bestOverlap && cDist < bestCenterDist))
                {
                    bestOverlap = ov;
                    bestCenterDist = cDist;
                    bestPage = s.PageIndex;
                }
            }

            if (bestPage != _currentPage)
            {
                _currentPage = bestPage;
                UpdateUiState();
            }
        }

        private void ScrollToPage(int pageIndex, double initialScrollRatio, bool preserveEditSelection)
        {
            if (_loadedPages.Count == 0) return;
            if (_slots.Count != _loadedPages.Count)
            {
                _currentPage = Math.Max(0, Math.Min(_loadedPages.Count - 1, pageIndex));
                RebuildDocumentLayout(true);
                if (initialScrollRatio > 0.0)
                    ScrollToPage(_currentPage, initialScrollRatio, preserveEditSelection);
                return;
            }

            int target = Math.Max(0, Math.Min(_slots.Count - 1, pageIndex));
            StopSmoothScroll();
            _scrollDir = target >= _currentPage ? 1 : -1;
            _currentPage = target;
            var slot = _slots[target];
            long targetY = Math.Max(0L, slot.TopPx - DOC_PAD_TOP + (long)Math.Round(initialScrollRatio * slot.HeightPx));
            long maxY = MaxScrollYLong;
            if (targetY > maxY) targetY = maxY;
            _canvas.ScrollYLong = targetY;
            if (!preserveEditSelection)
                _canvas.SwitchEditPage(target);
            if (_vScroll.Visible)
            {
                _suppressScrollEvent = true;
                _vScroll.Value = DocYToVScrollValue(targetY);
                _suppressScrollEvent = false;
            }
            UpdateUiState();
            EnsureVisibleTilesAndPrefetch();
            _canvas.Invalidate();
        }

        private void ShowCurrentPage(bool resetScroll)
        {
            ShowCurrentPage(resetScroll, 0.0);
        }

        private void ShowCurrentPage(bool resetScroll, double initialScrollRatio)
        {
            if (_currentPage < 0 || _currentPage >= _loadedPages.Count)
            {
                RebuildDocumentLayout(true);
                return;
            }
            if (_slots.Count != _loadedPages.Count)
                RebuildDocumentLayout(true);
            else if (resetScroll)
                ScrollToPage(_currentPage, initialScrollRatio, false);
            else
            {
                EnsureVisibleTilesAndPrefetch();
                _canvas.Invalidate();
                UpdateUiState();
            }
        }

        private void UpdateZoomLabel()
        {
            _btnZoomFit.Text = _fitWidth ? "Fit" : ((int)Math.Round(_zoomScale / (96.0 / 72.0) * 100.0)).ToString(CultureInfo.InvariantCulture) + "%";
        }

        private string TileBaseKey(int pageIndex, int tileIndex)
        {
            if (pageIndex < 0 || pageIndex >= _loadedPages.Count) return pageIndex + ":" + tileIndex;
            var lp = _loadedPages[pageIndex];
            return lp.SourceDocId + ":" + lp.LocalPageIndex + ":" + tileIndex;
        }

        private string TileCacheKey(int pageIndex, int tileIndex, int pxW)
        {
            return TileBaseKey(pageIndex, tileIndex) + "@" + pxW;
        }

        private bool DrawCachedTileLocked(int pageIndex, TileDef tile, int pxW, Action<Bitmap> drawAction)
        {
            if (pageIndex < 0 || pageIndex >= _loadedPages.Count) return false;
            string baseKey = TileBaseKey(pageIndex, tile.TileIndex);
            string key = baseKey + "@" + pxW;
            lock (_cacheLock)
            {
                Bitmap bmp;
                if (_bmpCache.TryGetValue(key, out bmp))
                {
                    TouchLru(key);
                    drawAction(bmp);
                    return true;
                }
                // Tier-1 O(1) cross-zoom fallback (zero blank flash during zoom!)
                string altKey;
                if (_lastGoodKeyByTile.TryGetValue(baseKey, out altKey) && _bmpCache.TryGetValue(altKey, out bmp))
                {
                    TouchLru(altKey);
                    drawAction(bmp);
                    return true;
                }
            }

            // Tier-2 thumbnail cache fallback for instant scroll preview before high-res lands
            if (tile.TileIndex == 0 && pageIndex >= 0 && pageIndex < _loadedPages.Count)
            {
                var lp = _loadedPages[pageIndex];
                if (!lp.IsImage && lp.Info.VisualHeightPts <= TALL_PAGE_THRESHOLD_PTS)
                {
                    string thumbKey = MakeThumbKey(lp, 0, 0.0, lp.Info.VisualHeightPts, new CropInsets());
                    lock (_thumbLock)
                    {
                        Bitmap tb;
                        if (_thumbCache.TryGetValue(thumbKey, out tb) && tb != null)
                        {
                            drawAction(tb);
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        private void RenderVisibleTilesSync()
        {
            if (_slots.Count == 0) return;
            long viewTop = Math.Max(0L, _canvas.ScrollYLong - 24);
            long viewBot = viewTop + Math.Max(200, _canvas.ClientSize.Height + 48);
            int first = Math.Max(0, FindSlotIndexAtDocY(viewTop));
            for (int i = first; i < _slots.Count; i++)
            {
                var slot = _slots[i];
                if (slot.TopPx > viewBot) break;
                if (slot.Source == null) continue;
                int pxW = slot.WidthPx;
                int pno = slot.PageIndex;
                for (int ti = 0; ti < slot.Source.Tiles.Count; ti++)
                {
                    var t = slot.Source.Tiles[ti];
                    long tTop = slot.TopPx + t.TopPx;
                    long tBot = tTop + t.HeightPx;
                    if (tBot < viewTop || tTop > viewBot) continue;
                    string baseKey = TileBaseKey(pno, t.TileIndex);
                    string key = baseKey + "@" + pxW;
                    lock (_cacheLock)
                    {
                        if (_bmpCache.ContainsKey(key)) continue;
                    }
                    try
                    {
                        Bitmap bmp = RenderTileFast(slot.Source, pno, t, pxW, true);
                        if (bmp != null) StoreInCache(key, baseKey, bmp);
                    }
                    catch { }
                    // Cap synchronous first-paint work to 1 page so initial open feels instant!
                    return;
                }
            }
        }

        private void EnsureVisibleTilesAndPrefetch()
        {
            if (_slots.Count == 0 || _gridMode || _pauseBgPrefetch || IsDisposed) return;
            int gen = Volatile.Read(ref _loadGeneration);
            long vh = Math.Max(360, _canvas.ClientSize.Height);
            long viewTop = Math.Max(0L, _canvas.ScrollYLong - 24);
            long viewBot = viewTop + vh + 48;
            long aheadDist = vh * 3L;
            long behindDist = vh;
            long prefTop = Math.Max(0L, _scrollDir >= 0 ? (viewTop - behindDist) : (viewTop - aheadDist));
            long prefBot = Math.Min(_totalContentHeight, _scrollDir >= 0 ? (viewBot + aheadDist) : (viewBot + behindDist));

            lock (_cacheLock)
            {
                _canvasViewTop = viewTop;
                _canvasViewBot = viewBot;
                _canvasPrefTop = prefTop;
                _canvasPrefBot = prefBot;
                EnsureTileWorkerLocked(gen);
            }
        }

        private static string SlotTileKey(WorkerSlotSnap s, int tileIndex, int pxW)
        {
            return s.SourceDocId + ":" + s.LocalPageIndex + ":" + tileIndex + "@" + pxW;
        }

        private static string SlotBaseKey(WorkerSlotSnap s, int tileIndex)
        {
            return s.SourceDocId + ":" + s.LocalPageIndex + ":" + tileIndex;
        }

        private int FindSnapStartIndex(List<WorkerSlotSnap> snap, long docY)
        {
            int n = snap.Count;
            if (n == 0) return 0;
            int lo = 0, hi = n - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (snap[mid].TopPx < docY) lo = mid + 1;
                else hi = mid - 1;
            }
            return Math.Max(0, lo - 1);
        }

        private bool PickNextWorkerJobLocked(
            out WorkerSlotSnap outSlot,
            out TileDef outTile,
            out string outKey,
            out string outBaseKey,
            out bool outBuildTallDoc)
        {
            outSlot = null;
            outTile = null;
            outKey = null;
            outBaseKey = null;
            outBuildTallDoc = false;

            var snap = _workerSlotsSnap;
            if (snap == null || snap.Count == 0) return false;

            long viewTop = _canvasViewTop;
            long viewBot = _canvasViewBot;
            long prefTop = _canvasPrefTop;
            long prefBot = _canvasPrefBot;
            long center = (viewTop + viewBot) >> 1;

            WorkerSlotSnap bestVisSlot = null; TileDef bestVisTile = null; long bestVisDist = long.MaxValue; string bestVisKey = null; string bestVisBase = null;
            WorkerSlotSnap bestVisTall = null; long bestVisTallDist = long.MaxValue;
            WorkerSlotSnap bestPrefSlot = null; TileDef bestPrefTile = null; long bestPrefDist = long.MaxValue; string bestPrefKey = null; string bestPrefBase = null;
            WorkerSlotSnap bestPrefTall = null; long bestPrefTallDist = long.MaxValue;

            int start = FindSnapStartIndex(snap, prefTop);
            for (int i = start; i < snap.Count; i++)
            {
                var s = snap[i];
                if (s.TopPx > prefBot) break;
                if (s.BottomPx < prefTop) continue;

                bool slotVisible = (s.BottomPx >= viewTop && s.TopPx <= viewBot);
                if (s.Source == null)
                {
                    if (s.IsTall && !s.TiledBuildFailed)
                    {
                        string tKey = "TALL:" + s.SourceDocId + ":" + s.LocalPageIndex;
                        if (!_inFlight.Contains(tKey) && !_tiledBuildFailed.Contains(tKey))
                        {
                            long d = Math.Abs(((s.TopPx + s.BottomPx) >> 1) - center);
                            if (slotVisible)
                            {
                                if (d < bestVisTallDist) { bestVisTallDist = d; bestVisTall = s; }
                            }
                            else
                            {
                                if (d < bestPrefTallDist) { bestPrefTallDist = d; bestPrefTall = s; }
                            }
                        }
                    }
                    continue;
                }

                for (int ti = 0; ti < s.Source.Tiles.Count; ti++)
                {
                    var t = s.Source.Tiles[ti];
                    long tTop = s.TopPx + t.TopPx;
                    long tBot = tTop + t.HeightPx;
                    if (tBot < prefTop || tTop > prefBot) continue;

                    string baseKey = SlotBaseKey(s, t.TileIndex);
                    string key = baseKey + "@" + s.WidthPx;
                    if (_bmpCache.ContainsKey(key) || _inFlight.Contains(key) || _tileFailed.Contains(key)) continue;

                    long mid = (tTop + tBot) >> 1;
                    long dist = Math.Abs(mid - center);
                    // Bias slightly in scroll direction so pages ahead stay warm before user reaches them
                    bool isAhead = (_scrollDir >= 0) ? (mid >= center) : (mid <= center);
                    if (!slotVisible && !isAhead) dist += 12000;

                    if (tBot >= viewTop && tTop <= viewBot)
                    {
                        if (dist < bestVisDist)
                        {
                            bestVisDist = dist;
                            bestVisSlot = s;
                            bestVisTile = t;
                            bestVisKey = key;
                            bestVisBase = baseKey;
                        }
                    }
                    else
                    {
                        if (dist < bestPrefDist)
                        {
                            bestPrefDist = dist;
                            bestPrefSlot = s;
                            bestPrefTile = t;
                            bestPrefKey = key;
                            bestPrefBase = baseKey;
                        }
                    }
                }
            }

            if (bestVisSlot != null)
            {
                outSlot = bestVisSlot; outTile = bestVisTile; outKey = bestVisKey; outBaseKey = bestVisBase;
                return true;
            }
            if (bestVisTall != null)
            {
                outSlot = bestVisTall; outKey = "TALL:" + bestVisTall.SourceDocId + ":" + bestVisTall.LocalPageIndex; outBuildTallDoc = true;
                return true;
            }
            if (bestPrefSlot != null)
            {
                outSlot = bestPrefSlot; outTile = bestPrefTile; outKey = bestPrefKey; outBaseKey = bestPrefBase;
                return true;
            }
            if (bestPrefTall != null)
            {
                outSlot = bestPrefTall; outKey = "TALL:" + bestPrefTall.SourceDocId + ":" + bestPrefTall.LocalPageIndex; outBuildTallDoc = true;
                return true;
            }
            return false;
        }

        private void ScheduleCanvasRepaint()
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (Interlocked.CompareExchange(ref _tileRepaintQueued, 1, 0) != 0) return;
            try
            {
                BeginInvoke((Action)(() =>
                {
                    Interlocked.Exchange(ref _tileRepaintQueued, 0);
                    if (!IsDisposed && !_gridMode) _canvas.Invalidate();
                }));
            }
            catch
            {
                Interlocked.Exchange(ref _tileRepaintQueued, 0);
            }
        }

        private void EnsureTileWorkerLocked(int gen)
        {
            if (_gridMode || _pauseBgPrefetch || IsDisposed) return;
            if (_tileWorkerRunning)
            {
                Monitor.PulseAll(_cacheLock);
                return;
            }

            _tileWorkerRunning = true;
            int myToken = ++_tileWorkerToken;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    while (!IsDisposed && !_gridMode && !_pauseBgPrefetch && gen == Volatile.Read(ref _loadGeneration))
                    {
                        WorkerSlotSnap slot = null;
                        TileDef tile = null;
                        string key = null;
                        string baseKey = null;
                        bool buildTall = false;

                        lock (_cacheLock)
                        {
                            if (_tileWorkerToken != myToken || gen != Volatile.Read(ref _loadGeneration)) return;
                            if (!PickNextWorkerJobLocked(out slot, out tile, out key, out baseKey, out buildTall))
                            {
                                // Stay warm briefly so rapid scrolling wakes in <0.05ms with zero thread spawn lag!
                                Monitor.Wait(_cacheLock, 900);
                                if (_tileWorkerToken != myToken || gen != Volatile.Read(ref _loadGeneration) || _gridMode || _pauseBgPrefetch)
                                {
                                    _tileWorkerRunning = false;
                                    return;
                                }
                                if (!PickNextWorkerJobLocked(out slot, out tile, out key, out baseKey, out buildTall))
                                {
                                    _tileWorkerRunning = false;
                                    return;
                                }
                            }
                            _inFlight.Add(key);
                        }

                        try
                        {
                            if (buildTall)
                            {
                                CachedTiledDoc built = GetOrBuildTiledDoc(slot.PageIndex);
                                if (built == null)
                                {
                                    lock (_cacheLock)
                                    {
                                        if (gen == Volatile.Read(ref _loadGeneration) && _tileWorkerToken == myToken)
                                            _tiledBuildFailed.Add(key);
                                    }
                                }
                                if (gen == Volatile.Read(ref _loadGeneration) && !IsDisposed)
                                {
                                    SafeBeginInvoke(() =>
                                    {
                                        if (IsDisposed || gen != Volatile.Read(ref _loadGeneration)) return;
                                        if (slot.PageIndex >= 0 && slot.PageIndex < _slots.Count)
                                        {
                                            var live = _slots[slot.PageIndex];
                                            if (built != null)
                                            {
                                                var newSrc = BuildFastPageSource(slot.PageIndex, live.WidthPx);
                                                if (live.Source != null) live.Source.Dispose();
                                                live.Source = newSrc;
                                                if (newSrc != null && newSrc.TotalPixelHeight != live.HeightPx)
                                                {
                                                    long oldBot = live.BottomPx;
                                                    long delta = newSrc.TotalPixelHeight - live.HeightPx;
                                                    live.HeightPx = newSrc.TotalPixelHeight;
                                                    for (int k = slot.PageIndex + 1; k < _slots.Count; k++)
                                                        _slots[k].TopPx += delta;
                                                    _totalContentHeight += delta;
                                                    _canvas.UpdateDocumentLayoutMetrics(_contentWidth, _totalContentHeight);
                                                    if (slot.PageIndex < _currentPage || oldBot <= _canvas.ScrollYLong)
                                                    {
                                                        _canvas.ScrollYLong = Math.Max(0L, Math.Min(MaxScrollYLong, _canvas.ScrollYLong + delta));
                                                        if (_smoothActiveY)
                                                        {
                                                            _smoothCurY = Math.Max(0, Math.Min(MaxScrollYLong, _smoothCurY + delta));
                                                            _smoothTargetY = Math.Max(0, Math.Min(MaxScrollYLong, _smoothTargetY + delta));
                                                        }
                                                    }
                                                    UpdateScrollbars();
                                                    SyncCurrentPageFromScroll();
                                                }
                                            }
                                            else
                                            {
                                                live.TiledBuildFailed = true;
                                            }
                                            PushWorkerSlotsSnapshot();
                                            EnsureVisibleTilesAndPrefetch();
                                            _canvas.Invalidate();
                                        }
                                    });
                                }
                            }
                            else
                            {
                                Bitmap bmp = RenderTileFast(slot.Source, slot.PageIndex, tile, slot.WidthPx, false);
                                if (bmp != null)
                                {
                                    if (gen == Volatile.Read(ref _loadGeneration))
                                    {
                                        StoreInCache(key, baseKey, bmp);
                                        ScheduleCanvasRepaint();
                                    }
                                    else
                                    {
                                        bmp.Dispose();
                                    }
                                }
                                else
                                {
                                    lock (_cacheLock)
                                    {
                                        if (gen == Volatile.Read(ref _loadGeneration) && _tileWorkerToken == myToken)
                                            _tileFailed.Add(key);
                                    }
                                }
                            }
                        }
                        catch
                        {
                            lock (_cacheLock)
                            {
                                if (gen == Volatile.Read(ref _loadGeneration) && _tileWorkerToken == myToken)
                                {
                                    if (buildTall) _tiledBuildFailed.Add(key);
                                    else _tileFailed.Add(key);
                                }
                            }
                        }
                        finally
                        {
                            lock (_cacheLock) _inFlight.Remove(key);
                        }
                    }
                }
                finally
                {
                    lock (_cacheLock)
                    {
                        if (_tileWorkerToken == myToken) _tileWorkerRunning = false;
                    }
                }
            });
        }

        private Bitmap RenderTileFast(PageRenderSource src, int globalPageIndex, TileDef tile, int destWidth)
        {
            return RenderTileFast(src, globalPageIndex, tile, destWidth, false);
        }

        private Bitmap RenderTileFast(PageRenderSource src, int globalPageIndex, TileDef tile, int destWidth, bool tryLockOnly)
        {
            if (src == null) return null;
            if (globalPageIndex >= 0 && globalPageIndex < _loadedPages.Count)
            {
                var lp = _loadedPages[globalPageIndex];
                if (lp.IsImage)
                {
                    SourceDocument sd;
                    if (_sourceDocs.TryGetValue(lp.SourceDocId, out sd))
                    {
                        int h = tile.HeightPx > 0 ? tile.HeightPx : Math.Max(1, (int)Math.Round(lp.Info.VisualHeightPts * (destWidth / Math.Max(1.0, lp.Info.VisualWidthPts))));
                        return RenderImageBitmapAtWidth(sd, destWidth, h);
                    }
                    return null;
                }
            }
            return RenderTileFromDoc(src.Doc, tile, destWidth, tryLockOnly);
        }

        private Bitmap RenderImageBitmapAtWidth(SourceDocument sd, int targetW, int targetH)
        {
            if (sd == null) return null;
            byte[] bytes = sd.RawBytes;
            if (bytes == null) return null;
            using (var ms = new MemoryStream(bytes))
            using (var raw = Image.FromStream(ms, false, false))
            {
                bool swapped = (sd.ExifRotate == 90 || sd.ExifRotate == 270);
                int drawW = swapped ? targetH : targetW;
                int drawH = swapped ? targetW : targetH;
                var fast = new Bitmap(Math.Max(1, drawW), Math.Max(1, drawH), PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(fast))
                {
                    g.Clear(Color.White);
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.DrawImage(raw, 0, 0, fast.Width, fast.Height);
                }
                ApplyExifRotateFlip(fast, sd.ExifRotate, sd.ExifFlipped);
                return fast;
            }
        }

        private Bitmap RenderTileFromDoc(PdfDocument doc, TileDef tile, int destWidth)
        {
            return RenderTileFromDoc(doc, tile, destWidth, false);
        }

        private Bitmap RenderTileFromDoc(PdfDocument doc, TileDef tile, int destWidth, bool tryLockOnly)
        {
            byte[] bmpBytes = null;
            int ilen = 0;
            bool acquired = false;
            try
            {
                if (tryLockOnly)
                {
                    if (!Monitor.TryEnter(_winrtLock)) return null;
                    acquired = true;
                }
                else
                {
                    Monitor.Enter(_winrtLock);
                    acquired = true;
                }

                if (doc == null || tile.DocPageIndex >= doc.PageCount) return null;
                using (var page = doc.GetPage(tile.DocPageIndex))
                {
                    var sz = page.Size;
                    if (sz.Width <= 0 || sz.Height <= 0) return null;
                    uint dw = (uint)Math.Max(1, destWidth);
                    uint dh = (uint)Math.Max(1, tile.HeightPx > 0 ? tile.HeightPx : (int)Math.Round(destWidth * (sz.Height / sz.Width)));

                    using (var ras = new InMemoryRandomAccessStream())
                    {
                        var opts = new PdfPageRenderOptions
                        {
                            DestinationWidth = dw,
                            DestinationHeight = dh,
                            BitmapEncoderId = Windows.Graphics.Imaging.BitmapEncoder.BmpEncoderId,
                            BackgroundColor = Windows.UI.ColorHelper.FromArgb(255, 255, 255, 255)
                        };
                        WinRtSync.Await(page.RenderToStreamAsync(ras, opts));
                        ulong len = ras.Size;
                        if (len == 0 || len > 512UL * 1024 * 1024) return null;
                        ilen = (int)len;
                        ras.Seek(0);
                        using (var dr = new DataReader(ras))
                        {
                            WinRtSync.Await(dr.LoadAsync((uint)ilen));
                            bmpBytes = new byte[ilen];
                            dr.ReadBytes(bmpBytes);
                        }
                    }
                }
            }
            finally
            {
                if (acquired) Monitor.Exit(_winrtLock);
            }

            return DecodeRawBmpToBitmap(bmpBytes, ilen, false);
        }

        private void StoreInCache(string key, string baseKey, Bitmap bmp)
        {
            long bmpBytes = (long)bmp.Width * bmp.Height * 4L;
            lock (_cacheLock)
            {
                Bitmap old;
                if (_bmpCache.TryGetValue(key, out old))
                {
                    _cacheBytes -= (long)old.Width * old.Height * 4L;
                    _bmpCache[key] = bmp;
                    _cacheBytes += bmpBytes;
                    TouchLru(key);
                    if (old != bmp) old.Dispose();
                }
                else
                {
                    _bmpCache[key] = bmp;
                    _cacheBytes += bmpBytes;
                    _lruOrder.AddFirst(key);
                }
                if (!string.IsNullOrEmpty(baseKey))
                    _lastGoodKeyByTile[baseKey] = key;

                // Evict oldest tiles cleanly once over budget (never evicting while painting via lock)
                while (_cacheBytes > MAX_CACHE_BYTES && _lruOrder.Count > 4)
                {
                    var last = _lruOrder.Last;
                    if (last == null) break;
                    string evictKey = last.Value;
                    _lruOrder.RemoveLast();
                    Bitmap evictBmp;
                    if (_bmpCache.TryGetValue(evictKey, out evictBmp))
                    {
                        _cacheBytes -= (long)evictBmp.Width * evictBmp.Height * 4L;
                        _bmpCache.Remove(evictKey);
                        evictBmp.Dispose();
                    }
                    int atIdx = evictKey.LastIndexOf('@');
                    if (atIdx > 0)
                    {
                        string bk = evictKey.Substring(0, atIdx);
                        string mapped;
                        if (_lastGoodKeyByTile.TryGetValue(bk, out mapped) && mapped == evictKey)
                            _lastGoodKeyByTile.Remove(bk);
                    }
                }
            }
        }

        private void TouchLru(string key)
        {
            _lruOrder.Remove(key);
            _lruOrder.AddFirst(key);
        }

        private void DisposeDocAndCache()
        {
            StopSmoothScroll();
            ResetTileWorkerForNewGeneration();
            ClearThumbCache();
            lock (_winrtLock)
            lock (_tiledCacheLock)
            lock (_cacheLock)
            {
                if (_currentSource != null) { _currentSource.Dispose(); _currentSource = null; }
                foreach (var sl in _slots)
                {
                    if (sl.Source != null) sl.Source.Dispose();
                }
                _slots.Clear();
                _workerSlotsSnap = new List<WorkerSlotSnap>();
                _totalContentHeight = 0;
                _contentWidth = 0;
                _canvas.SetDocumentLayout(_slots, 0, 0, 0);
                foreach (var kv in _bmpCache) kv.Value.Dispose();
                _bmpCache.Clear();
                _lruOrder.Clear();
                _lastGoodKeyByTile.Clear();
                _inFlight.Clear();
                _tileFailed.Clear();
                _tiledBuildFailed.Clear();
                _cacheBytes = 0;
                foreach (var kv in _tiledDocCache) kv.Value.Dispose();
                _tiledDocCache.Clear();
                foreach (var kv in _sourceDocs) kv.Value.Dispose();
                _sourceDocs.Clear();
                _loadedPages.Clear();
            }
        }

        private PageEditState GetOrCreateState(int pageIndex)
        {
            lock (_pageStates)
            {
                PageEditState st;
                if (!_pageStates.TryGetValue(pageIndex, out st))
                {
                    st = new PageEditState();
                    _pageStates[pageIndex] = st;
                }
                st.EnsureSync();
                return st;
            }
        }

        private Stack<PageEditState> GetUndoStack(int pageIndex)
        {
            Stack<PageEditState> s;
            if (!_undoStacks.TryGetValue(pageIndex, out s)) { s = new Stack<PageEditState>(); _undoStacks[pageIndex] = s; }
            return s;
        }

        private Stack<PageEditState> GetRedoStack(int pageIndex)
        {
            Stack<PageEditState> s;
            if (!_redoStacks.TryGetValue(pageIndex, out s)) { s = new Stack<PageEditState>(); _redoStacks[pageIndex] = s; }
            return s;
        }

        private void PushUndoSnapshot(int pageIndex, PageEditState before)
        {
            GetUndoStack(pageIndex).Push(before.Clone());
            GetRedoStack(pageIndex).Clear();
            MarkDirty();
        }

        private void Canvas_AddLine(double yPts)
        {
            int pg = (_canvas != null && _canvas.EditPageIndex >= 0 && _canvas.EditPageIndex < _loadedPages.Count)
                ? _canvas.EditPageIndex : _currentPage;
            Canvas_AddLine(pg, yPts);
        }

        private void Canvas_AddLine(int pageIndex, double yPts)
        {
            if (_processing || pageIndex < 0 || pageIndex >= _loadedPages.Count) return;
            var st = GetOrCreateState(pageIndex);
            double vh = _loadedPages[pageIndex].Info.VisualHeightPts;
            if (yPts < 1.0 || yPts > vh - 1.0) return;
            foreach (double existing in st.Cuts)
                if (Math.Abs(existing - yPts) < 1.0) return;

            PushUndoSnapshot(pageIndex, st);
            st.InsertCut(yPts);
            if (_chkCropAll.Checked && !_globalCropTemplate.IsZero)
            {
                for (int s = 0; s < st.SliceCrops.Count; s++)
                    st.SliceCrops[s] = _globalCropTemplate;
            }
            int newIdx = -1;
            double bestD = double.MaxValue;
            for (int i = 0; i < st.Cuts.Count; i++)
            {
                double d = Math.Abs(st.Cuts[i] - yPts);
                if (d < bestD) { bestD = d; newIdx = i; }
            }
            _canvas.SwitchEditPage(pageIndex);
            _canvas.RefreshEditState(st);
            _canvas.SelectCutIndex(newIdx);
            if (_activeTool == AnnotationTool.SplitLine) RebuildAnnotOptionsPanel();
            UpdateUiState();
        }

        private void Canvas_DeleteLine(int index)
        {
            int pg = (_canvas != null && _canvas.EditPageIndex >= 0 && _canvas.EditPageIndex < _loadedPages.Count)
                ? _canvas.EditPageIndex : _currentPage;
            if (_processing || pg < 0 || pg >= _loadedPages.Count) return;
            var st = GetOrCreateState(pg);
            if (index < 0 || index >= st.Cuts.Count) return;

            PushUndoSnapshot(pg, st);
            st.RemoveCut(index);
            _canvas.RefreshEditState(st);
            if (_activeTool == AnnotationTool.SplitLine) RebuildAnnotOptionsPanel();
            UpdateUiState();
        }

        private void Canvas_MoveLineCommit(int index, double oldYPts, double newYPts)
        {
            int pg = (_canvas != null && _canvas.EditPageIndex >= 0 && _canvas.EditPageIndex < _loadedPages.Count)
                ? _canvas.EditPageIndex : _currentPage;
            if (_processing || pg < 0 || pg >= _loadedPages.Count) return;
            var st = GetOrCreateState(pg);
            if (index < 0 || index >= st.Cuts.Count) return;
            if (Math.Abs(newYPts - oldYPts) < 0.2)
            {
                st.Cuts[index] = oldYPts;
                _canvas.RefreshEditState(st);
                return;
            }
            double vh = _loadedPages[pg].Info.VisualHeightPts;
            newYPts = Math.Max(1.0, Math.Min(vh - 1.0, newYPts));
            for (int j = 0; j < st.Cuts.Count; j++)
            {
                if (j == index) continue;
                if (Math.Abs(newYPts - st.Cuts[j]) < 1.0)
                {
                    st.Cuts[index] = oldYPts;
                    _canvas.RefreshEditState(st);
                    SetStatus("Split lines must be at least 1 pt apart", Color.FromArgb(185, 28, 28));
                    return;
                }
            }

            var before = st.Clone();
            before.Cuts[index] = oldYPts;
            PushUndoSnapshot(pg, before);
            int movedIdx = st.MoveCutCommit(index, newYPts);
            _canvas.RefreshEditState(st);
            _canvas.SelectCutIndex(movedIdx);
            UpdateUiState();
        }

        private void Canvas_RotateSlice(int pageIndex, int sliceIndex, int deltaDeg)
        {
            if (_processing || pageIndex < 0 || pageIndex >= _loadedPages.Count) return;
            var st = GetOrCreateState(pageIndex);
            if (sliceIndex < 0 || sliceIndex >= st.SliceRotations.Count) return;

            PushUndoSnapshot(pageIndex, st);
            int cur = st.SliceRotations[sliceIndex];
            st.SliceRotations[sliceIndex] = ((cur + deltaDeg) % 360 + 360) % 360;
            _canvas.Invalidate();
            UpdateUiState();
        }

        private void Canvas_DeleteSlice(int pageIndex, int sliceIndex)
        {
            if (_processing || pageIndex < 0 || pageIndex >= _loadedPages.Count) return;
            var st = GetOrCreateState(pageIndex);
            if (sliceIndex < 0 || sliceIndex >= st.SliceDeleted.Count) return;
            if (st.SliceDeleted[sliceIndex]) return;

            double vh = _loadedPages[pageIndex].Info.VisualHeightPts;
            double y0 = sliceIndex == 0 ? 0.0 : st.Cuts[sliceIndex - 1];
            double y1 = sliceIndex == st.Cuts.Count ? vh : st.Cuts[sliceIndex];
            double mm = (y1 - y0) * (25.4 / 72.0);
            string label = st.Cuts.Count == 0
                ? string.Format(CultureInfo.InvariantCulture, "Page {0} ({1:0} mm)", pageIndex + 1, mm)
                : string.Format(CultureInfo.InvariantCulture, "Section #{0} ({1:0} mm)", sliceIndex + 1, mm);

            var res = MessageBox.Show(this,
                "Kya aap " + label + " ko output PDF se DELETE karna chahte hain?\n\n(Aap baad me Restore ya Ctrl+Z Undo se wapas la sakte hain.)",
                "Confirm Delete",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);

            if (res != DialogResult.Yes) return;

            PushUndoSnapshot(pageIndex, st);
            st.SliceDeleted[sliceIndex] = true;
            _canvas.Invalidate();
            UpdateUiState();
        }

        private void Canvas_RestoreSlice(int pageIndex, int sliceIndex)
        {
            if (_processing || pageIndex < 0 || pageIndex >= _loadedPages.Count) return;
            var st = GetOrCreateState(pageIndex);
            if (sliceIndex < 0 || sliceIndex >= st.SliceDeleted.Count) return;
            if (!st.SliceDeleted[sliceIndex]) return;

            PushUndoSnapshot(pageIndex, st);
            st.SliceDeleted[sliceIndex] = false;
            _canvas.Invalidate();
            UpdateUiState();
        }

        private void ClearThumbCache()
        {
            Interlocked.Increment(ref _thumbGen);
            lock (_thumbLock)
            {
                foreach (var kv in _thumbCache) kv.Value.Dispose();
                _thumbCache.Clear();
                _thumbLru.Clear();
                _thumbInFlight.Clear();
                _thumbFailed.Clear();
                _thumbWorkerRunning = false;
                _thumbWorkerToken++;
            }
        }

        private void ScheduleThumbRepaint()
        {
            SafeBeginInvoke(() =>
            {
                if (IsDisposed || !_gridMode) return;
                _thumbRepaintPending = true;
                if (!_thumbRepaintTimer.Enabled) _thumbRepaintTimer.Start();
            });
        }

        private void ToggleGridMode()
        {
            if (_processing || !HasAnyPages) return;
            SetGridMode(!_gridMode);
        }

        private void SetGridMode(bool enabled)
        {
            _gridMode = enabled;
            if (_gridMode && _cropMode) ToggleCropMode();

            _canvas.Visible = !_gridMode;
            _vScroll.Visible = !_gridMode && _canvas.ContentHeight > Math.Max(1, _canvas.ClientSize.Height);
            _hScroll.Visible = !_gridMode && _canvas.ContentWidth > Math.Max(1, _canvas.ClientSize.Width);
            _scrollCorner.Visible = !_gridMode && _vScroll.Visible && _hScroll.Visible;

            _gridCanvas.Visible = _gridMode;
            _gridVScroll.Visible = _gridMode && _gridCanvas.ContentHeight > Math.Max(1, _gridCanvas.ClientSize.Height);
            _annotBar.Visible = !_gridMode;
            _topPageNav.Visible = !_gridMode;
            UpdateTopBarResponsiveLayout();
            UpdateSplitHintsLayout();
            if (_gridMode) { StopSmoothScroll(); _canvas.CommitActiveTextEdit(); }

            _btnZoomOut.Visible = !_gridMode;
            _btnZoomFit.Visible = !_gridMode;
            _btnZoomIn.Visible = !_gridMode;
            _btnAddFilesTop.Visible = _gridMode;
            _btnCropToggle.Visible = !_gridMode;
            _chkCropAll.Visible = !_gridMode && _cropMode;
            _btnCropReset.Visible = !_gridMode && _cropMode;
            _btnClearPage.Visible = !_gridMode;

            if (_gridMode)
            {
                _btnGridToggle.Text = "Split View";
                _btnGridToggle.Width = 80;
                _btnGridToggle.BackColor = Color.FromArgb(37, 99, 235);
                _btnGridToggle.ForeColor = Color.White;
                _lblHint.Text = "Grid View: Drag PDF / JPG / PNG anywhere to INSERT   •   Drag card to REORDER   •   Right-Click: Options   •   Double-Click: Edit   •   G / Esc: Back";
                RebuildGridCards(true);
                _gridCanvas.Focus();
            }
            else
            {
                _btnGridToggle.Text = "Grid";
                _btnGridToggle.Width = 60;
                _btnGridToggle.BackColor = Color.FromArgb(241, 245, 249);
                _btnGridToggle.ForeColor = Color.FromArgb(30, 41, 59);
                _lblHint.Text = "Left Click: Add Red Line   •   Drag Line: Adjust   •   Right Click Line: Delete   •   G: Grid View   •   C: Crop   •   Ctrl+Wheel: Zoom";
                if (_slots.Count != _loadedPages.Count)
                    RebuildDocumentLayout(false);
                UpdateScrollbars();
                EnsureVisibleTilesAndPrefetch();
                _canvas.Invalidate();
                _canvas.Focus();
                UpdateToolHint();
            }
            UpdateUiState();
        }

        private List<PageSliceKey> BuildNaturalOrder()
        {
            var list = new List<PageSliceKey>();
            for (int p = 0; p < _loadedPages.Count; p++)
            {
                var st = GetOrCreateState(p);
                for (int s = 0; s < st.Cuts.Count + 1; s++)
                    list.Add(new PageSliceKey(p, s));
            }
            return list;
        }

        private void SyncCustomOrder()
        {
            if (_customOrder.Count == 0)
            {
                _customOrder = BuildNaturalOrder();
                return;
            }
            // Keep exact user order (and intentionally excluded pages from Undo of Insert stay excluded!)
            var kept = new List<PageSliceKey>(_customOrder.Count);
            var seen = new HashSet<long>();
            foreach (var k in _customOrder)
            {
                if (k.PageIndex < 0 || k.PageIndex >= _loadedPages.Count) continue;
                var st = GetOrCreateState(k.PageIndex);
                if (k.SliceIndex < 0 || k.SliceIndex >= st.Cuts.Count + 1) continue;
                long id = ((long)k.PageIndex << 32) | (uint)k.SliceIndex;
                if (seen.Add(id)) kept.Add(k);
            }
            // Collect per-page slice positions so newly created slices NEVER insert right after slice 0 (which reversed 0,22,21,...,1!)
            var slicesByPage = new Dictionary<int, List<int>>();
            var firstIdxByPage = new Dictionary<int, int>();
            var lastIdxByPage = new Dictionary<int, int>();
            for (int i = 0; i < kept.Count; i++)
            {
                var k = kept[i];
                List<int> list;
                if (!slicesByPage.TryGetValue(k.PageIndex, out list))
                {
                    list = new List<int>();
                    slicesByPage[k.PageIndex] = list;
                    firstIdxByPage[k.PageIndex] = i;
                }
                list.Add(k.SliceIndex);
                lastIdxByPage[k.PageIndex] = i;
            }

            // Build finalOrder preserving Grid View order while ALWAYS keeping newly added split slices in ascending 0,1,2,...,N order!
            var emittedPages = new HashSet<int>();
            var finalOrder = new List<PageSliceKey>(kept.Count + 8);
            for (int i = 0; i < kept.Count; i++)
            {
                var k = kept[i];
                var st = GetOrCreateState(k.PageIndex);
                bool canExpand = (st.Cuts.Count > 0 && !_loadedPages[k.PageIndex].IsSingleSliceDuplicate);
                if (!canExpand)
                {
                    finalOrder.Add(k);
                    continue;
                }

                List<int> existing = slicesByPage[k.PageIndex];
                bool isAscending = true;
                for (int j = 1; j < existing.Count; j++)
                {
                    if (existing[j] <= existing[j - 1]) { isAscending = false; break; }
                }
                bool isContiguous = (lastIdxByPage[k.PageIndex] - firstIdxByPage[k.PageIndex] + 1 == existing.Count);

                if (isAscending && isContiguous && existing.Count > 0 && k.SliceIndex == existing[0] && emittedPages.Add(k.PageIndex))
                {
                    // Emit ALL slices of this page in exact top-to-bottom 0..Cuts.Count order!
                    // Keep existing slices' exact presence + insert any newly split slices at their natural ascending spot.
                    var existingSet = new HashSet<int>(existing);
                    for (int s = 0; s <= st.Cuts.Count; s++)
                    {
                        if (existingSet.Contains(s) || seen.Add(((long)k.PageIndex << 32) | (uint)s))
                            finalOrder.Add(new PageSliceKey(k.PageIndex, s));
                    }
                    // Skip remaining occurrences of this page ONLY if contiguous? Safe: track via emittedPages!
                }
                else if (emittedPages.Contains(k.PageIndex))
                {
                    // Already emitted in ascending order above
                    continue;
                }
                else
                {
                    finalOrder.Add(k);
                    // If user manually reordered slices in Grid View, append brand-new slices AFTER the last existing slice of this page
                    if (i == lastIdxByPage[k.PageIndex])
                    {
                        for (int s = 1; s <= st.Cuts.Count; s++)
                        {
                            long sid = ((long)k.PageIndex << 32) | (uint)s;
                            if (seen.Add(sid)) finalOrder.Add(new PageSliceKey(k.PageIndex, s));
                        }
                    }
                }
            }
            _customOrder = finalOrder;
        }

        private string MakeThumbKey(LoadedPage lp, int sliceIndex, double y0, double y1, CropInsets cr)
        {
            return string.Format(CultureInfo.InvariantCulture,
                "D{0}:P{1}:S{2}:{3:0}:{4:0}:{5:0}:{6:0}:{7:0}:{8:0}",
                lp.SourceDocId, lp.LocalPageIndex, sliceIndex, y0, y1, cr.Left, cr.Top, cr.Right, cr.Bottom);
        }

        private void RebuildGridCards(bool resetScroll)
        {
            SyncCustomOrder();
            var cards = new List<GridCardModel>(_customOrder.Count);
            foreach (var key in _customOrder)
            {
                if (key.PageIndex < 0 || key.PageIndex >= _loadedPages.Count) continue;
                var lp = _loadedPages[key.PageIndex];
                var p = lp.Info;
                var st = GetOrCreateState(key.PageIndex);
                if (key.SliceIndex < 0 || key.SliceIndex >= st.SliceRotations.Count) continue;

                var sortedCuts = new List<double>(st.Cuts);
                sortedCuts.Sort();
                double y0 = key.SliceIndex == 0 ? 0.0 : sortedCuts[key.SliceIndex - 1];
                double y1 = key.SliceIndex >= sortedCuts.Count ? p.VisualHeightPts : sortedCuts[key.SliceIndex];
                var cr = st.SliceCrops[key.SliceIndex];
                string tkey = MakeThumbKey(lp, key.SliceIndex, y0, y1, cr);

                SourceDocument sd;
                string badge = null;
                if (_sourceDocs.TryGetValue(lp.SourceDocId, out sd)) badge = sd.ShortBadge;

                cards.Add(new GridCardModel
                {
                    Key = key,
                    YTopPts = y0,
                    YBotPts = y1,
                    PageWidthPts = p.VisualWidthPts,
                    ExtraRotate = st.SliceRotations[key.SliceIndex],
                    Deleted = st.SliceDeleted[key.SliceIndex],
                    Crop = cr,
                    ThumbCacheKey = tkey,
                    IsImage = lp.IsImage,
                    HasDirectThumb = lp.IsImage && cr.IsZero && st.Cuts.Count == 0 && sd != null && sd.ThumbBmp != null,
                    SourceLabel = badge
                });
            }
            if (resetScroll) _gridCanvas.ScrollY = 0;
            lock (_thumbLock)
            {
                _gridCardsSnap = new List<GridCardModel>(cards);
                if (resetScroll) { _gridFirstVis = 0; _gridLastVis = Math.Min(Math.Max(0, cards.Count - 1), 11); }
            }
            _gridCanvas.SetCards(cards);
            UpdateGridScrollbar();
            lock (_thumbLock)
            {
                EnsureThumbWorkerLocked(Volatile.Read(ref _thumbGen));
            }
        }

        private void UpdateGridScrollbar()
        {
            if (!_gridMode) { _gridVScroll.Visible = false; return; }
            int ch = _gridCanvas.ContentHeight;
            int vh = Math.Max(1, _gridCanvas.ClientSize.Height);
            bool need = ch > vh;
            _gridVScroll.Visible = need;
            if (need)
            {
                _suppressScrollEvent = true;
                _gridVScroll.Minimum = 0;
                _gridVScroll.LargeChange = vh;
                _gridVScroll.SmallChange = 60;
                _gridVScroll.Maximum = Math.Max(0, ch - 1);
                int maxSY = Math.Max(0, ch - vh);
                if (_gridCanvas.ScrollY > maxSY) _gridCanvas.ScrollY = maxSY;
                _gridVScroll.Value = Math.Max(0, Math.Min(maxSY, _gridCanvas.ScrollY));
                _suppressScrollEvent = false;
            }
        }

        private void Grid_WheelScroll(int delta)
        {
            if (!_gridVScroll.Visible) return;
            int maxSY = Math.Max(0, _gridCanvas.ContentHeight - Math.Max(1, _gridCanvas.ClientSize.Height));
            int step = Math.Max(56, (int)Math.Round(Math.Abs(delta) * 0.9));
            int ny = Math.Max(0, Math.Min(maxSY, _gridCanvas.ScrollY + (delta > 0 ? -step : step)));
            if (ny == _gridCanvas.ScrollY) return;
            _gridCanvas.ScrollY = ny;
            _suppressScrollEvent = true;
            _gridVScroll.Value = Math.Max(0, Math.Min(ny, Math.Max(0, _gridVScroll.Maximum - _gridVScroll.LargeChange + 1)));
            _suppressScrollEvent = false;
            _gridCanvas.RefreshDropTargetAfterScroll();
            _gridCanvas.Invalidate();
        }

        private void Grid_RotateCard(int cardIndex, int deltaDeg)
        {
            if (cardIndex < 0 || cardIndex >= _gridCanvas.Cards.Count) return;
            var card = _gridCanvas.Cards[cardIndex];
            var st = GetOrCreateState(card.Key.PageIndex);
            _gridUndo.Push(new GridHistoryItem { IsOrderChange = false, PageIndex = card.Key.PageIndex, PageSnapshot = st.Clone() });
            _gridRedo.Clear();
            st.SliceRotations[card.Key.SliceIndex] = ((st.SliceRotations[card.Key.SliceIndex] + deltaDeg) % 360 + 360) % 360;
            MarkDirty();
            RebuildGridCards(false);
            UpdateUiState();
        }

        private void Grid_DeleteCard(int cardIndex)
        {
            if (cardIndex < 0 || cardIndex >= _gridCanvas.Cards.Count) return;
            var card = _gridCanvas.Cards[cardIndex];
            var st = GetOrCreateState(card.Key.PageIndex);
            double mm = (card.YBotPts - card.YTopPts) * (25.4 / 72.0);
            var res = MessageBox.Show(this,
                string.Format(CultureInfo.InvariantCulture,
                    "Kya aap Page #{0} ({1:0} mm) ko output PDF se DELETE karna chahte hain?\n\n(Aap baad me Restore ya Ctrl+Z se wapas la sakte hain.)",
                    cardIndex + 1, mm),
                "Confirm Delete", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (res != DialogResult.Yes) return;
            _gridUndo.Push(new GridHistoryItem { IsOrderChange = false, PageIndex = card.Key.PageIndex, PageSnapshot = st.Clone() });
            _gridRedo.Clear();
            st.SliceDeleted[card.Key.SliceIndex] = true;
            MarkDirty();
            RebuildGridCards(false);
            UpdateUiState();
        }

        private void Grid_RestoreCard(int cardIndex)
        {
            if (cardIndex < 0 || cardIndex >= _gridCanvas.Cards.Count) return;
            var card = _gridCanvas.Cards[cardIndex];
            var st = GetOrCreateState(card.Key.PageIndex);
            _gridUndo.Push(new GridHistoryItem { IsOrderChange = false, PageIndex = card.Key.PageIndex, PageSnapshot = st.Clone() });
            _gridRedo.Clear();
            st.SliceDeleted[card.Key.SliceIndex] = false;
            MarkDirty();
            RebuildGridCards(false);
            UpdateUiState();
        }

        private void Grid_DuplicateCard(int cardIndex)
        {
            if (cardIndex < 0 || cardIndex >= _gridCanvas.Cards.Count) return;
            SyncCustomOrder();
            var card = _gridCanvas.Cards[cardIndex];
            var origLp = _loadedPages[card.Key.PageIndex];
            var origSt = GetOrCreateState(card.Key.PageIndex);

            _gridUndo.Push(new GridHistoryItem { IsOrderChange = true, OrderSnapshot = new List<PageSliceKey>(_customOrder) });
            _gridRedo.Clear();

            int newIdx = _loadedPages.Count;
            var cloneLp = new LoadedPage
            {
                GlobalIndex = newIdx,
                SourceDocId = origLp.SourceDocId,
                LocalPageIndex = origLp.LocalPageIndex,
                IsImage = origLp.IsImage,
                BaseRotate = origLp.BaseRotate,
                IsSingleSliceDuplicate = origSt.Cuts.Count > 0,
                Info = new PdfPageInfo
                {
                    Index = newIdx,
                    ObjNum = origLp.Info.ObjNum,
                    Dict = origLp.Info.Dict,
                    MediaX0 = origLp.Info.MediaX0, MediaY0 = origLp.Info.MediaY0, MediaX1 = origLp.Info.MediaX1, MediaY1 = origLp.Info.MediaY1,
                    CropX0 = origLp.Info.CropX0, CropY0 = origLp.Info.CropY0, CropX1 = origLp.Info.CropX1, CropY1 = origLp.Info.CropY1,
                    Rotate = origLp.Info.Rotate,
                    InheritedResources = origLp.Info.InheritedResources
                }
            };
            _loadedPages.Add(cloneLp);
            var cloneSt = origSt.Clone();
            _pageStates[newIdx] = cloneSt;

            // Insert duplicated slice immediately after source card
            int insPos = Math.Min(_customOrder.Count, cardIndex + 1);
            _customOrder.Insert(insPos, new PageSliceKey(newIdx, card.Key.SliceIndex));
            // Keep only duplicated slice visible if source page had multiple cuts
            for (int s = 0; s < cloneSt.SliceDeleted.Count; s++)
            {
                if (s != card.Key.SliceIndex) cloneSt.SliceDeleted[s] = true;
            }

            RebuildGridCards(false);
            MarkDirty();
            SetStatus("Duplicated page #" + (cardIndex + 1), Color.FromArgb(21, 128, 61));
            UpdateUiState();
        }

        private void Grid_ReorderCard(int fromIdx, int insertBeforeIdx)
        {
            SyncCustomOrder();
            if (fromIdx < 0 || fromIdx >= _customOrder.Count) return;
            _gridUndo.Push(new GridHistoryItem { IsOrderChange = true, OrderSnapshot = new List<PageSliceKey>(_customOrder) });
            _gridRedo.Clear();

            var item = _customOrder[fromIdx];
            _customOrder.RemoveAt(fromIdx);
            int target = insertBeforeIdx > fromIdx ? insertBeforeIdx - 1 : insertBeforeIdx;
            target = Math.Max(0, Math.Min(_customOrder.Count, target));
            _customOrder.Insert(target, item);
            MarkDirty();
            RebuildGridCards(false);
            UpdateUiState();
        }

        private void Grid_OpenCard(int cardIndex)
        {
            if (cardIndex < 0 || cardIndex >= _gridCanvas.Cards.Count) return;
            var card = _gridCanvas.Cards[cardIndex];
            int targetPg = card.Key.PageIndex;
            var pInfo = _loadedPages[targetPg].Info;
            double ratio = (pInfo.VisualHeightPts > 1 && card.YTopPts > 0) ? (card.YTopPts / pInfo.VisualHeightPts) : 0.0;
            SetGridMode(false);
            ScrollToPage(targetPg, ratio, false);
        }

        private void StoreThumbLruLocked(string key, Bitmap thumb)
        {
            Bitmap old;
            if (_thumbCache.TryGetValue(key, out old))
            {
                if (old != thumb) old.Dispose();
                _thumbCache[key] = thumb;
                _thumbLru.Remove(key);
                _thumbLru.AddFirst(key);
            }
            else
            {
                _thumbCache[key] = thumb;
                _thumbLru.AddFirst(key);
            }
            while (_thumbLru.Count > MAX_THUMB_CACHE)
            {
                var last = _thumbLru.Last;
                if (last == null) break;
                string evKey = last.Value;
                _thumbLru.RemoveLast();
                Bitmap evBmp;
                if (_thumbCache.TryGetValue(evKey, out evBmp))
                {
                    _thumbCache.Remove(evKey);
                    evBmp.Dispose();
                }
            }
        }

        private bool DrawGridThumbLocked(GridCardModel card, Action<Bitmap> drawAction)
        {
            // Fast 0ms path for uncropped image cards directly from SourceDocument.ThumbBmp!
            if (card.IsImage && card.Crop.IsZero && card.Key.PageIndex >= 0 && card.Key.PageIndex < _loadedPages.Count)
            {
                var lp = _loadedPages[card.Key.PageIndex];
                SourceDocument sd;
                if (_sourceDocs.TryGetValue(lp.SourceDocId, out sd) && sd.ThumbBmp != null)
                {
                    var st = GetOrCreateState(card.Key.PageIndex);
                    if (st.Cuts.Count == 0)
                    {
                        drawAction(sd.ThumbBmp);
                        return true;
                    }
                }
            }

            lock (_thumbLock)
            {
                Bitmap bmp;
                if (_thumbCache.TryGetValue(card.ThumbCacheKey, out bmp))
                {
                    _thumbLru.Remove(card.ThumbCacheKey);
                    _thumbLru.AddFirst(card.ThumbCacheKey);
                    drawAction(bmp);
                    return true;
                }
                EnsureThumbWorkerLocked(Volatile.Read(ref _thumbGen));
            }
            return false;
        }

        private GridCardModel PickNextGridThumbLocked()
        {
            var snap = _gridCardsSnap;
            int n = snap.Count;
            if (n == 0) return null;

            int fv = Math.Max(0, Math.Min(n - 1, _gridFirstVis));
            int lv = Math.Max(fv, Math.Min(n - 1, _gridLastVis));
            int cols = Math.Max(1, _gridCols);

            // Priority 1: currently visible cards (instant stop-and-show on fast scroll!)
            for (int i = fv; i <= lv; i++)
            {
                var c = snap[i];
                if (c.HasDirectThumb) continue;
                if (!_thumbCache.ContainsKey(c.ThumbCacheKey) && !_thumbInFlight.Contains(c.ThumbCacheKey) && !_thumbFailed.Contains(c.ThumbCacheKey))
                    return c;
            }

            // Priority 2: idle ahead pre-warm (next 6 rows = ~24 pages ready in 0ms when scrolling down!)
            int aheadEnd = Math.Min(n - 1, lv + cols * 6);
            for (int i = lv + 1; i <= aheadEnd; i++)
            {
                var c = snap[i];
                if (c.HasDirectThumb) continue;
                if (!_thumbCache.ContainsKey(c.ThumbCacheKey) && !_thumbInFlight.Contains(c.ThumbCacheKey) && !_thumbFailed.Contains(c.ThumbCacheKey))
                    return c;
            }

            // Priority 3: idle behind pre-warm (previous 2 rows = ~8 pages ready when scrolling up!)
            int backStart = Math.Max(0, fv - cols * 2);
            for (int i = fv - 1; i >= backStart; i--)
            {
                var c = snap[i];
                if (c.HasDirectThumb) continue;
                if (!_thumbCache.ContainsKey(c.ThumbCacheKey) && !_thumbInFlight.Contains(c.ThumbCacheKey) && !_thumbFailed.Contains(c.ThumbCacheKey))
                    return c;
            }

            return null;
        }

        private void EnsureThumbWorkerLocked(int gen)
        {
            if (_thumbWorkerRunning || !_gridMode || _pauseBgPrefetch || IsDisposed) return;
            if (PickNextGridThumbLocked() == null) return;

            _thumbWorkerRunning = true;
            int myToken = ++_thumbWorkerToken;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    while (!IsDisposed && _gridMode && !_pauseBgPrefetch && gen == Volatile.Read(ref _thumbGen))
                    {
                        GridCardModel card;
                        lock (_thumbLock)
                        {
                            if (_thumbWorkerToken != myToken || gen != Volatile.Read(ref _thumbGen)) return;
                            card = PickNextGridThumbLocked();
                            if (card == null)
                            {
                                _thumbWorkerRunning = false;
                                return;
                            }
                            _thumbInFlight.Add(card.ThumbCacheKey);
                        }

                        Bitmap thumb = null;
                        try
                        {
                            thumb = RenderSliceThumbnail(card);
                            if (thumb != null)
                            {
                                bool stored = false;
                                lock (_thumbLock)
                                {
                                    if (gen == Volatile.Read(ref _thumbGen) && _thumbWorkerToken == myToken)
                                    {
                                        StoreThumbLruLocked(card.ThumbCacheKey, thumb);
                                        stored = true;
                                    }
                                }
                                if (stored) ScheduleThumbRepaint();
                                else thumb.Dispose();
                            }
                            else
                            {
                                lock (_thumbLock)
                                {
                                    if (gen == Volatile.Read(ref _thumbGen) && _thumbWorkerToken == myToken)
                                        _thumbFailed.Add(card.ThumbCacheKey);
                                }
                            }
                        }
                        catch
                        {
                            if (thumb != null) { try { thumb.Dispose(); } catch { } }
                            lock (_thumbLock)
                            {
                                if (gen == Volatile.Read(ref _thumbGen) && _thumbWorkerToken == myToken)
                                    _thumbFailed.Add(card.ThumbCacheKey);
                            }
                        }
                        finally
                        {
                            lock (_thumbLock) _thumbInFlight.Remove(card.ThumbCacheKey);
                        }
                    }
                }
                finally
                {
                    lock (_thumbLock)
                    {
                        if (_thumbWorkerToken == myToken) _thumbWorkerRunning = false;
                    }
                }
            });
        }

        private Bitmap RenderSliceThumbnail(GridCardModel card)
        {
            return RenderSliceBitmapAtWidth(card, 220, 600);
        }

        private Bitmap RenderSliceBitmapAtWidth(GridCardModel card, int targetW, int maxOutHeight)
        {
            int pno = card.Key.PageIndex;
            if (pno < 0 || pno >= _loadedPages.Count) return null;
            var lp = _loadedPages[pno];
            var pInfo = lp.Info;
            SourceDocument sd;
            if (!_sourceDocs.TryGetValue(lp.SourceDocId, out sd)) return null;
            double vw = Math.Max(1.0, pInfo.VisualWidthPts);
            double vh = Math.Max(1.0, pInfo.VisualHeightPts);

            if (lp.IsImage)
            {
                double iScale = targetW / vw;
                int iH = Math.Max(1, (int)Math.Round(vh * iScale));
                if (iH > maxOutHeight)
                {
                    double clamp = (double)maxOutHeight / iH;
                    targetW = Math.Max(1, (int)Math.Round(targetW * clamp));
                    iH = maxOutHeight;
                }
                Bitmap fullImg = RenderImageBitmapAtWidth(sd, targetW, iH);
                if (fullImg == null) return null;
                return DrawAnnotationsAndCrop(fullImg, pno, vw, vh, card);
            }

            if (pInfo.VisualHeightPts > TALL_PAGE_THRESHOLD_PTS)
            {
                CachedTiledDoc tiled = GetOrBuildTiledDoc(pno);
                if (tiled == null) return null;

                double sliceH = Math.Max(1.0, card.YBotPts - card.YTopPts);
                bool isThumbMode = (maxOutHeight <= 700);
                double sy0 = Math.Max(0.0, card.YTopPts + card.Crop.Top);
                double sy1 = Math.Min(vh, card.YBotPts - card.Crop.Bottom);
                if (isThumbMode && sliceH / vw > 2.2)
                    sy1 = Math.Min(sy1, sy0 + Math.Min(sliceH, vw * 1.414));
                double sx0 = Math.Max(0.0, card.Crop.Left);
                double sx1 = Math.Min(vw, vw - card.Crop.Right);
                if (sx1 <= sx0 + 1.0) { sx0 = 0.0; sx1 = vw; }
                if (sy1 <= sy0 + 1.0) { sy0 = Math.Max(0.0, card.YTopPts); sy1 = Math.Min(vh, card.YBotPts); }

                byte[] tmpBuf = null;
                Bitmap outBmp = RenderTiledSliceBitmap(tiled, vw, sx0, sy0, sx1, sy1, targetW, maxOutHeight, false, ref tmpBuf);
                if (outBmp == null) return null;

                PageAnnotations annClone = null;
                lock (_pageStates)
                {
                    PageEditState stAnn;
                    if (_pageStates.TryGetValue(pno, out stAnn) && stAnn != null && stAnn.Annotations != null && stAnn.Annotations.HasAny)
                        annClone = stAnn.Annotations.Clone();
                }
                if (annClone != null)
                {
                    try
                    {
                        double sx = outBmp.Width / Math.Max(1.0, sx1 - sx0);
                        double sy = outBmp.Height / Math.Max(1.0, sy1 - sy0);
                        using (var g = Graphics.FromImage(outBmp))
                            AnnotationRenderer.DrawOnGraphics(g, annClone, sx0, sy0, 0, 0, sx, sy, -1);
                    }
                    finally { annClone.ClearAll(); }
                }
                return outBmp;
            }

            double nScale = targetW / vw;
            int nH = Math.Max(1, (int)Math.Round(vh * nScale));
            if (nH > maxOutHeight)
            {
                double clamp = (double)maxOutHeight / nH;
                targetW = Math.Max(1, (int)Math.Round(targetW * clamp));
                nH = maxOutHeight;
            }
            var dummy = new TileDef { TileIndex = 0, DocPageIndex = (uint)lp.LocalPageIndex, HeightPx = nH };
            PdfDocument renderDoc = (maxOutHeight <= 700 && sd.ThumbWinrtDoc != null) ? sd.ThumbWinrtDoc : sd.WinrtDoc;
            Bitmap full = RenderTileFromDoc(renderDoc, dummy, targetW);
            if (full == null) return null;
            return DrawAnnotationsAndCrop(full, pno, vw, vh, card);
        }

        private Bitmap DrawAnnotationsAndCrop(Bitmap full, int pno, double vw, double vh, GridCardModel card)
        {
            PageAnnotations ann = null;
            if (pno >= 0 && pno < _loadedPages.Count)
            {
                lock (_pageStates)
                {
                    PageEditState pageSt;
                    if (_pageStates.TryGetValue(pno, out pageSt) && pageSt != null && pageSt.Annotations != null && pageSt.Annotations.HasAny)
                        ann = pageSt.Annotations.Clone();
                }
            }
            if (ann != null)
            {
                try
                {
                    double sx = full.Width / vw;
                    double sy = full.Height / vh;
                    float avg = (float)((sx + sy) * 0.5);
                    if (ann.HasErasers)
                    {
                        using (var g = Graphics.FromImage(full))
                            AnnotationRenderer.DrawErasersOnGraphics(g, ann, 0, 0, 0, 0, sx, sy);
                    }
                    if (ann.Images != null && ann.Images.Count > 0)
                    {
                        using (var g = Graphics.FromImage(full))
                            AnnotationRenderer.DrawImagesOnGraphics(g, ann, 0, 0, 0, 0, sx, sy, false);
                    }
                    for (int i = 0; i < ann.Strokes.Count; i++)
                    {
                        var st = ann.Strokes[i];
                        if (st.IsHighlighter && !st.IsEraser)
                            AnnotationRenderer.ApplyMultiplyHighlighterToBitmap(full, st, 0, 0, 0, 0, sx, sy, avg);
                    }
                    using (var g = Graphics.FromImage(full))
                        AnnotationRenderer.DrawOnGraphics(g, ann, 0, 0, 0, 0, sx, sy, -1, true, true);
                }
                finally { ann.ClearAll(); }
            }
            return CropFullBitmap(full, vw, vh, card);
        }

        private static Bitmap CropFullBitmap(Bitmap full, double vw, double vh, GridCardModel card)
        {
            double sy0 = Math.Max(0, card.YTopPts + card.Crop.Top);
            double sy1 = Math.Min(vh, card.YBotPts - card.Crop.Bottom);
            double sx0 = Math.Max(0, card.Crop.Left);
            double sx1 = Math.Min(vw, vw - card.Crop.Right);
            if (sx1 <= sx0 + 1 || sy1 <= sy0 + 1) return full;

            int px0 = Math.Max(0, (int)Math.Floor(sx0 / vw * full.Width));
            int px1 = Math.Min(full.Width, (int)Math.Ceiling(sx1 / vw * full.Width));
            int py0 = Math.Max(0, (int)Math.Floor(sy0 / vh * full.Height));
            int py1 = Math.Min(full.Height, (int)Math.Ceiling(sy1 / vh * full.Height));
            int cw = Math.Max(1, px1 - px0);
            int ch = Math.Max(1, py1 - py0);

            if (px0 == 0 && py0 == 0 && cw == full.Width && ch == full.Height) return full;
            var cropped = new Bitmap(cw, ch, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(cropped))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.DrawImage(full, new Rectangle(0, 0, cw, ch), new Rectangle(px0, py0, cw, ch), GraphicsUnit.Pixel);
            }
            full.Dispose();
            return cropped;
        }

        /// <summary>
        /// Renders ONLY the requested PDF slice region directly via WinRT PdfPageRenderOptions.SourceRect
        /// as an uncompressed lossless BMP byte array (6x faster than PNG encoding, zero decode overhead!).
        /// </summary>
        private bool RenderSliceRawBmpFromDoc(PdfDocument doc, uint docPageIndex, double pageWPts, double pageHPts,
            double sx0Pts, double sy0Pts, double sx1Pts, double sy1Pts, int destWidthPx, int maxOutHeightPx,
            ref byte[] reusableBuf, out int byteLen)
        {
            byteLen = 0;
            double clipWPts = Math.Max(1.0, sx1Pts - sx0Pts);
            double clipHPts = Math.Max(1.0, sy1Pts - sy0Pts);
            double scale = destWidthPx / clipWPts;
            int outW = Math.Max(1, destWidthPx);
            int outH = Math.Max(1, (int)Math.Round(clipHPts * scale));
            if (maxOutHeightPx > 0 && outH > maxOutHeightPx)
            {
                double clamp = (double)maxOutHeightPx / outH;
                outW = Math.Max(1, (int)Math.Round(outW * clamp));
                outH = maxOutHeightPx;
            }

            lock (_winrtLock)
            {
                if (doc == null || docPageIndex >= doc.PageCount) return false;
                using (var page = doc.GetPage(docPageIndex))
                {
                    var sz = page.Size; // DIPs (96 DPI = pts * 4/3)
                    if (sz.Width <= 0 || sz.Height <= 0) return false;
                    double rxScale = sz.Width / Math.Max(1.0, pageWPts);
                    double ryScale = sz.Height / Math.Max(1.0, pageHPts);
                    double srcX = Math.Max(0.0, Math.Min(sz.Width - 1.0, sx0Pts * rxScale));
                    double srcY = Math.Max(0.0, Math.Min(sz.Height - 1.0, sy0Pts * ryScale));
                    double srcW = Math.Max(1.0, Math.Min(sz.Width - srcX, clipWPts * rxScale));
                    double srcH = Math.Max(1.0, Math.Min(sz.Height - srcY, clipHPts * ryScale));

                    using (var ras = new InMemoryRandomAccessStream())
                    {
                        var opts = new PdfPageRenderOptions
                        {
                            SourceRect = new Windows.Foundation.Rect(srcX, srcY, srcW, srcH),
                            DestinationWidth = (uint)outW,
                            DestinationHeight = (uint)outH,
                            BitmapEncoderId = Windows.Graphics.Imaging.BitmapEncoder.BmpEncoderId,
                            IsIgnoringHighContrast = true,
                            BackgroundColor = Windows.UI.ColorHelper.FromArgb(255, 255, 255, 255)
                        };
                        WinRtSync.Await(page.RenderToStreamAsync(ras, opts));
                        ulong len = ras.Size;
                        if (len == 0 || len > 512UL * 1024 * 1024) return false;
                        int ilen = (int)len;
                        ras.Seek(0);
                        using (var dr = new DataReader(ras))
                        {
                            WinRtSync.Await(dr.LoadAsync((uint)ilen));
                            if (reusableBuf == null || reusableBuf.Length != ilen)
                                reusableBuf = new byte[ilen];
                            dr.ReadBytes(reusableBuf);
                            byteLen = ilen;
                            return true;
                        }
                    }
                }
            }
        }

        private static Bitmap DecodeRawBmpToBitmap(byte[] bmp, int byteLen, bool opaqueRgb24)
        {
            int dataOff, w, h, bppBytes, srcStride;
            bool topDown;
            if (PrintDialogForm.TryParseUncompressedBmp(bmp, byteLen, out dataOff, out w, out h, out topDown, out bppBytes, out srcStride))
            {
                var fmt = opaqueRgb24 ? PixelFormat.Format24bppRgb : PixelFormat.Format32bppPArgb;
                var fast = new Bitmap(w, h, fmt);
                var bd = fast.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, fmt);
                try
                {
                    int dstStride = bd.Stride;
                    if (dstStride > 0)
                    {
                        byte[] outAll = new byte[dstStride * h];
                        if (opaqueRgb24)
                        {
                            int rowBytes = w * 3;
                            System.Threading.Tasks.Parallel.For(0, h, y =>
                            {
                                int srcY = topDown ? y : (h - 1 - y);
                                int sp = dataOff + srcY * srcStride;
                                int dp = y * dstStride;
                                if (bppBytes == 3)
                                {
                                    System.Buffer.BlockCopy(bmp, sp, outAll, dp, rowBytes);
                                }
                                else
                                {
                                    for (int x = 0; x < w; x++)
                                    {
                                        outAll[dp] = bmp[sp];
                                        outAll[dp + 1] = bmp[sp + 1];
                                        outAll[dp + 2] = bmp[sp + 2];
                                        sp += bppBytes;
                                        dp += 3;
                                    }
                                }
                            });
                        }
                        else
                        {
                            System.Threading.Tasks.Parallel.For(0, h, y =>
                            {
                                int srcY = topDown ? y : (h - 1 - y);
                                int sp = dataOff + srcY * srcStride;
                                int dp = y * dstStride;
                                for (int x = 0; x < w; x++)
                                {
                                    outAll[dp] = bmp[sp];
                                    outAll[dp + 1] = bmp[sp + 1];
                                    outAll[dp + 2] = bmp[sp + 2];
                                    outAll[dp + 3] = 255;
                                    sp += bppBytes;
                                    dp += 4;
                                }
                            });
                        }
                        Marshal.Copy(outAll, 0, bd.Scan0, outAll.Length);
                    }
                    else
                    {
                        int rowBytes = opaqueRgb24 ? (w * 3) : (w * 4);
                        byte[] rowBuf = new byte[rowBytes];
                        for (int y = 0; y < h; y++)
                        {
                            int srcY = topDown ? y : (h - 1 - y);
                            int sp = dataOff + srcY * srcStride;
                            if (opaqueRgb24 && bppBytes == 3)
                            {
                                System.Buffer.BlockCopy(bmp, sp, rowBuf, 0, rowBytes);
                            }
                            else if (opaqueRgb24)
                            {
                                for (int x = 0, dp = 0; x < w; x++, dp += 3, sp += bppBytes)
                                {
                                    rowBuf[dp] = bmp[sp]; rowBuf[dp + 1] = bmp[sp + 1]; rowBuf[dp + 2] = bmp[sp + 2];
                                }
                            }
                            else
                            {
                                for (int x = 0, dp = 0; x < w; x++, dp += 4, sp += bppBytes)
                                {
                                    rowBuf[dp] = bmp[sp]; rowBuf[dp + 1] = bmp[sp + 1]; rowBuf[dp + 2] = bmp[sp + 2]; rowBuf[dp + 3] = 255;
                                }
                            }
                            Marshal.Copy(rowBuf, 0, new IntPtr(bd.Scan0.ToInt64() + (long)y * dstStride), rowBytes);
                        }
                    }
                }
                finally { fast.UnlockBits(bd); }
                return fast;
            }

            using (var ms = new MemoryStream(bmp, 0, byteLen))
            using (var raw = new Bitmap(ms))
            {
                var fmt = opaqueRgb24 ? PixelFormat.Format24bppRgb : PixelFormat.Format32bppPArgb;
                var fast = new Bitmap(raw.Width, raw.Height, fmt);
                using (var g = Graphics.FromImage(fast))
                {
                    g.Clear(Color.White);
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.DrawImageUnscaled(raw, 0, 0);
                }
                return fast;
            }
        }

        /// <summary>
        /// Renders ONLY the requested PDF slice region directly via WinRT PdfPageRenderOptions.SourceRect
        /// at true target DPI (razor-sharp even on 20+ slice mega-tall pages — zero downscale blur, 20x faster!).
        /// </summary>
        private Bitmap RenderSliceFromDoc(PdfDocument doc, uint docPageIndex, double pageWPts, double pageHPts,
            double sx0Pts, double sy0Pts, double sx1Pts, double sy1Pts, int destWidthPx, int maxOutHeightPx, bool opaqueRgb24)
        {
            byte[] bmpBytes = null;
            int byteLen;
            if (!RenderSliceRawBmpFromDoc(doc, docPageIndex, pageWPts, pageHPts, sx0Pts, sy0Pts, sx1Pts, sy1Pts,
                destWidthPx, maxOutHeightPx, ref bmpBytes, out byteLen))
                return null;
            return DecodeRawBmpToBitmap(bmpBytes, byteLen, opaqueRgb24);
        }

        private PrintPageBuffer PrepareSliceForPrint(GridCardModel card, int targetW, int darknessMode, bool grayscale, bool allowRawDib, PrintScratchSlot slot)
        {
            int pno = card.Key.PageIndex;
            if (pno < 0 || pno >= _loadedPages.Count) return null;
            var lp = _loadedPages[pno];
            SourceDocument sd;
            if (!_sourceDocs.TryGetValue(lp.SourceDocId, out sd)) return null;
            double vw = Math.Max(1.0, lp.Info.VisualWidthPts);
            double vh = Math.Max(1.0, lp.Info.VisualHeightPts);

            double sy0 = Math.Max(0.0, card.YTopPts + card.Crop.Top);
            double sy1 = Math.Min(vh, card.YBotPts - card.Crop.Bottom);
            double sx0 = Math.Max(0.0, card.Crop.Left);
            double sx1 = Math.Min(vw, vw - card.Crop.Right);
            if (sx1 <= sx0 + 1.0) { sx0 = 0.0; sx1 = vw; }
            if (sy1 <= sy0 + 1.0) { sy0 = Math.Max(0.0, card.YTopPts); sy1 = Math.Min(vh, card.YBotPts); }
            double clipW = Math.Max(1.0, sx1 - sx0);
            double clipH = Math.Max(1.0, sy1 - sy0);

            PageEditState pageSt;
            lock (_pageStates)
            {
                _pageStates.TryGetValue(pno, out pageSt);
            }
            var ann = pageSt != null ? pageSt.Annotations : null;
            bool hasAnn = (ann != null && ann.HasAny);

            // FASTEST PATH (Adobe-style): unannotated PDF page <= 12000pt (below WinRT's 19200 DIP hard cap!)
            // -> WinRT lossless BMP -> parallel LUT -> raw bottom-up DIB -> StretchDIBits!
            // Zero PNG encode, zero PNG decode, zero intermediate Bitmap, zero LOH thrashing on 60+ page jobs!
            bool useTiledFallback = (!lp.IsImage && vh > WINRT_SAFE_HEIGHT_PTS);
            bool haveRawBmp = false;
            int rawByteLen = 0;
            if (!lp.IsImage && sd.WinrtDoc != null && !useTiledFallback)
            {
                haveRawBmp = RenderSliceRawBmpFromDoc(sd.WinrtDoc, (uint)lp.LocalPageIndex, vw, vh, sx0, sy0, sx1, sy1,
                    targetW, 3800, ref slot.RawBmp, out rawByteLen);
                if (!haveRawBmp) return null;

                if (!hasAnn)
                {
                    PrintPageBuffer dib = PrintDialogForm.EnhanceRawBmpToDib(slot.RawBmp, rawByteLen, darknessMode, grayscale, slot);
                    if (dib != null) return dib;
                }
            }

            // Mega-tall (> 12000pt) / Annotated / Image / fallback path (still uses lossless BMP + parallel LUT + StretchDIBits!)
            Bitmap rendered;
            if (lp.IsImage || sd.WinrtDoc == null)
            {
                Bitmap bImg = RenderSliceBitmapAtWidth(card, targetW, 3800);
                if (bImg == null) return null;
                rendered = FlattenToOpaqueRgb24(bImg);
            }
            else
            {
                Bitmap sliceBmp;
                if (useTiledFallback)
                {
                    CachedTiledDoc tiled = GetOrBuildTiledDoc(pno);
                    if (tiled == null) return null;
                    sliceBmp = RenderTiledSliceBitmap(tiled, vw, sx0, sy0, sx1, sy1, targetW, 3800, false, ref slot.RawBmp);
                }
                else
                {
                    sliceBmp = DecodeRawBmpToBitmap(slot.RawBmp, rawByteLen, false);
                }
                if (sliceBmp == null) return null;
                if (hasAnn)
                {
                    double sx = sliceBmp.Width / clipW;
                    double sy = sliceBmp.Height / clipH;
                    float avg = (float)((sx + sy) * 0.5);
                    if (ann.HasErasers)
                    {
                        using (var g = Graphics.FromImage(sliceBmp))
                            AnnotationRenderer.DrawErasersOnGraphics(g, ann, sx0, sy0, 0, 0, sx, sy);
                    }
                    if (ann.Images != null && ann.Images.Count > 0)
                    {
                        using (var g = Graphics.FromImage(sliceBmp))
                            AnnotationRenderer.DrawImagesOnGraphics(g, ann, sx0, sy0, 0, 0, sx, sy, false);
                    }
                    for (int i = 0; i < ann.Strokes.Count; i++)
                    {
                        var st = ann.Strokes[i];
                        if (st.IsHighlighter && !st.IsEraser)
                            AnnotationRenderer.ApplyMultiplyHighlighterToBitmap(sliceBmp, st, sx0, sy0, 0, 0, sx, sy, avg);
                    }
                    using (var g = Graphics.FromImage(sliceBmp))
                        AnnotationRenderer.DrawOnGraphics(g, ann, sx0, sy0, 0, 0, sx, sy, -1, true, true);
                }
                rendered = FlattenToOpaqueRgb24(sliceBmp);
            }

            Bitmap enhanced = PrintDialogForm.EnhanceForPrint(rendered, darknessMode, grayscale);
            if (allowRawDib)
            {
                PrintPageBuffer dibBuf = PrintDialogForm.BitmapToDibBuffer(enhanced, grayscale, slot, 8f, 11f);
                if (dibBuf != null)
                {
                    enhanced.Dispose();
                    return dibBuf;
                }
            }
            return new PrintPageBuffer { FallbackBitmap = enhanced };
        }

        private Bitmap RenderSliceBitmapForPrint(GridCardModel card, int targetW)
        {
            int pno = card.Key.PageIndex;
            if (pno < 0 || pno >= _loadedPages.Count) return null;
            var lp = _loadedPages[pno];
            SourceDocument sd;
            if (!_sourceDocs.TryGetValue(lp.SourceDocId, out sd)) return null;
            double vw = Math.Max(1.0, lp.Info.VisualWidthPts);
            double vh = Math.Max(1.0, lp.Info.VisualHeightPts);

            double sy0 = Math.Max(0.0, card.YTopPts + card.Crop.Top);
            double sy1 = Math.Min(vh, card.YBotPts - card.Crop.Bottom);
            double sx0 = Math.Max(0.0, card.Crop.Left);
            double sx1 = Math.Min(vw, vw - card.Crop.Right);
            if (sx1 <= sx0 + 1.0) { sx0 = 0.0; sx1 = vw; }
            if (sy1 <= sy0 + 1.0) { sy0 = Math.Max(0.0, card.YTopPts); sy1 = Math.Min(vh, card.YBotPts); }
            double clipW = Math.Max(1.0, sx1 - sx0);
            double clipH = Math.Max(1.0, sy1 - sy0);

            if (lp.IsImage || sd.WinrtDoc == null)
            {
                // Fallback for image sources
                Bitmap bImg = RenderSliceBitmapAtWidth(card, targetW, 3800);
                if (bImg == null) return null;
                return FlattenToOpaqueRgb24(bImg);
            }

            // Mega-tall (> 12000pt) pages MUST use cached virtual tiles because WinRT caps page.Size.Height at 19200 DIP (14400 pts)!
            Bitmap sliceBmp;
            if (vh > WINRT_SAFE_HEIGHT_PTS)
            {
                CachedTiledDoc tiled = GetOrBuildTiledDoc(pno);
                if (tiled == null) return null;
                byte[] tmpBuf = null;
                sliceBmp = RenderTiledSliceBitmap(tiled, vw, sx0, sy0, sx1, sy1, targetW, 3800, false, ref tmpBuf);
            }
            else
            {
                sliceBmp = RenderSliceFromDoc(sd.WinrtDoc, (uint)lp.LocalPageIndex, vw, vh, sx0, sy0, sx1, sy1, targetW, 3800, false);
            }
            if (sliceBmp == null) return null;

            // Composite annotations at exact cropped slice coordinates (thread-safe lookup)
            PageEditState printSt;
            lock (_pageStates) { _pageStates.TryGetValue(pno, out printSt); }
            var ann = printSt != null ? printSt.Annotations : null;
            if (ann != null && ann.HasAny)
            {
                double sx = sliceBmp.Width / clipW;
                double sy = sliceBmp.Height / clipH;
                float avg = (float)((sx + sy) * 0.5);
                if (ann.HasErasers)
                {
                    using (var g = Graphics.FromImage(sliceBmp))
                        AnnotationRenderer.DrawErasersOnGraphics(g, ann, sx0, sy0, 0, 0, sx, sy);
                }
                if (ann.Images != null && ann.Images.Count > 0)
                {
                    using (var g = Graphics.FromImage(sliceBmp))
                        AnnotationRenderer.DrawImagesOnGraphics(g, ann, sx0, sy0, 0, 0, sx, sy, false);
                }
                for (int i = 0; i < ann.Strokes.Count; i++)
                {
                    var st = ann.Strokes[i];
                    if (st.IsHighlighter && !st.IsEraser)
                        AnnotationRenderer.ApplyMultiplyHighlighterToBitmap(sliceBmp, st, sx0, sy0, 0, 0, sx, sy, avg);
                }
                using (var g = Graphics.FromImage(sliceBmp))
                    AnnotationRenderer.DrawOnGraphics(g, ann, sx0, sy0, 0, 0, sx, sy, -1, true, true);
            }

            // Flatten to opaque Format24bppRgb -> 4-8x faster GDI+ printer spooling & zero alpha fade on HP Smart Tank!
            return FlattenToOpaqueRgb24(sliceBmp);
        }

        private static Bitmap FlattenToOpaqueRgb24(Bitmap src)
        {
            if (src.PixelFormat == PixelFormat.Format24bppRgb) return src;
            var dst = new Bitmap(src.Width, src.Height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(dst))
            {
                g.Clear(Color.White);
                g.CompositingMode = CompositingMode.SourceCopy;
                g.CompositingQuality = CompositingQuality.HighSpeed;
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.DrawImageUnscaled(src, 0, 0);
            }
            src.Dispose();
            return dst;
        }

        private void OpenPrintDialog()
        {
            if (_processing || !HasAnyPages) return;

            SyncCustomOrder();
            var items = new List<GridCardModel>();
            int activeIdx = 0;
            bool activeFound = false;

            foreach (var key in _customOrder)
            {
                if (key.PageIndex < 0 || key.PageIndex >= _loadedPages.Count) continue;
                var lp = _loadedPages[key.PageIndex];
                var p = lp.Info;
                var st = GetOrCreateState(key.PageIndex);
                if (key.SliceIndex < 0 || key.SliceIndex >= st.SliceRotations.Count) continue;
                if (st.SliceDeleted[key.SliceIndex]) continue;

                var sortedCuts = new List<double>(st.Cuts);
                sortedCuts.Sort();
                double y0 = key.SliceIndex == 0 ? 0.0 : sortedCuts[key.SliceIndex - 1];
                double y1 = key.SliceIndex >= sortedCuts.Count ? p.VisualHeightPts : sortedCuts[key.SliceIndex];
                var cr = st.SliceCrops[key.SliceIndex];
                string tkey = MakeThumbKey(lp, key.SliceIndex, y0, y1, cr);

                if (!activeFound && key.PageIndex == _currentPage)
                {
                    activeIdx = items.Count;
                    activeFound = true;
                }

                items.Add(new GridCardModel
                {
                    Key = key,
                    YTopPts = y0,
                    YBotPts = y1,
                    PageWidthPts = p.VisualWidthPts,
                    ExtraRotate = st.SliceRotations[key.SliceIndex],
                    Deleted = false,
                    Crop = cr,
                    ThumbCacheKey = tkey,
                    IsImage = lp.IsImage
                });
            }

            if (items.Count == 0)
            {
                MessageBox.Show(this, "Print karne ke liye koi active page/section nahi hai (sab deleted hain).", "Nothing to Print", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string docTitle = string.IsNullOrEmpty(_inputPdfPath) ? "Document" : Path.GetFileName(_inputPdfPath);
            _pauseBgPrefetch = true;
            try
            {
                using (var dlg = new PrintDialogForm(items, activeIdx, docTitle,
                    (card, widthPx) => RenderSliceBitmapForPrint(card, widthPx),
                    (card, widthPx, darkness, gray, allowRawDib, slot) => PrepareSliceForPrint(card, widthPx, darkness, gray, allowRawDib, slot)))
                {
                    dlg.ShowDialog(this);
                }
            }
            finally
            {
                _pauseBgPrefetch = false;
                if (_gridMode)
                {
                    lock (_thumbLock) { EnsureThumbWorkerLocked(Volatile.Read(ref _thumbGen)); }
                }
                else
                {
                    EnsureVisibleTilesAndPrefetch();
                }
            }
        }

        private static Bitmap ApplyCropToThumb(Bitmap src, double vw, double sliceH, CropInsets cr)
        {
            if (cr.IsZero) return src;
            int px0 = Math.Max(0, (int)Math.Floor(cr.Left / vw * src.Width));
            int px1 = Math.Min(src.Width, (int)Math.Ceiling((vw - cr.Right) / vw * src.Width));
            int py0 = Math.Max(0, (int)Math.Floor(cr.Top / sliceH * src.Height));
            int py1 = Math.Min(src.Height, (int)Math.Ceiling((sliceH - cr.Bottom) / sliceH * src.Height));
            int cw = Math.Max(1, px1 - px0);
            int ch = Math.Max(1, py1 - py0);
            var outB = new Bitmap(cw, ch, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(outB))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.DrawImage(src, new Rectangle(0, 0, cw, ch), new Rectangle(px0, py0, cw, ch), GraphicsUnit.Pixel);
            }
            src.Dispose();
            return outB;
        }

        private void ToggleCropMode()
        {
            if (_processing || _currentPage < 0) return;
            _cropMode = !_cropMode;
            _chkCropAll.Visible = _cropMode;
            _btnCropReset.Visible = _cropMode;
            if (_cropMode)
            {
                _btnCropToggle.BackColor = Color.FromArgb(22, 163, 74);
                _btnCropToggle.ForeColor = Color.White;
                _btnCropToggle.Text = "Done Crop";
                _btnCropToggle.Width = 82;
                _lblHint.Text = "Crop Mode Active: Drag RED Left / Right / Top / Bottom / Corner Handles   •   Tick 'All' = Same Crop on ALL Pages   •   Click 'Done Crop' or Esc to Exit";
            }
            else
            {
                _btnCropToggle.BackColor = Color.FromArgb(239, 246, 255);
                _btnCropToggle.ForeColor = Color.FromArgb(29, 78, 216);
                _btnCropToggle.Text = "Crop";
                _btnCropToggle.Width = 60;
                UpdateToolHint();
            }
            _canvas.SetCropMode(_cropMode, _chkCropAll.Checked);
            UpdateTopBarResponsiveLayout();
        }

        private void UpdateTopBarResponsiveLayout()
        {
            if (_topBarRef == null || _outTopPanelRef == null || _topLeftRef == null || _topRightRef == null) return;
            int navW = (_topPageNav != null && _topPageNav.Visible) ? _topPageNav.Width : 0;
            int availForOut = _topBarRef.ClientSize.Width - _topBarRef.Padding.Horizontal
                - _topLeftRef.Width - _topRightRef.Width - navW - 8;
            bool showOut = availForOut >= 90;
            if (_outTopPanelRef.Visible != showOut)
                _outTopPanelRef.Visible = showOut;
            if (showOut)
            {
                bool showLbl = availForOut >= 175;
                if (_lblOutTopRef != null && _lblOutTopRef.Visible != showLbl)
                    _lblOutTopRef.Visible = showLbl;
                int targetOutW = Math.Max(90, Math.Min(230, availForOut));
                if (_outTopPanelRef.Width != targetOutW)
                    _outTopPanelRef.Width = targetOutW;
            }
        }

        private void LayoutHintsPair(bool compact)
        {
            _btnHintA4Portrait.Compact = compact;
            _btnHintA4Landscape.Compact = compact;
            _btnHintA4Portrait.Location = new Point(0, 0);
            _btnHintA4Landscape.Location = new Point(_btnHintA4Portrait.Width - 1, 0);
            _annotHintsPanel.Width = _btnHintA4Portrait.Width + _btnHintA4Landscape.Width - 1;
            _annotHintsPanel.Height = 26;
            if (_btnHintA4Portrait.Active) _btnHintA4Portrait.BringToFront();
            else if (_btnHintA4Landscape.Active) _btnHintA4Landscape.BringToFront();
        }

        private void UpdateSplitHintsLayout()
        {
            if (_annotHintsPanel == null || _annotBarRef == null) return;
            bool show = !_gridMode && _activeTool == AnnotationTool.SplitLine;
            if (!show)
            {
                _annotHintsPanel.Visible = false;
                if (_annotHintsSep != null) _annotHintsSep.Visible = false;
                return;
            }
            if (_annotHintsPanel.Parent != _annotOptions || (_annotHintsSep != null && _annotHintsSep.Parent != _annotOptions))
            {
                if (!_syncingOptionsUi) RebuildAnnotOptionsPanel();
                return;
            }
            _annotHintsPanel.Visible = true;
            if (_annotHintsSep != null) _annotHintsSep.Visible = true;
            LayoutHintsPair(_annotOptions.ClientSize.Width < 500);
            if (Math.Abs(_annotOptions.ClientSize.Width - _lastAnnotOptsWidth) >= 24 && !_syncingOptionsUi)
            {
                RebuildAnnotOptionsPanel();
            }
        }

        private void ToggleA4PortraitHints()
        {
            if (_processing) return;
            _showA4PortraitHints = !_showA4PortraitHints;
            if (_showA4PortraitHints) _showA4LandscapeHints = false;
            SyncSplitHintButtons();
        }

        private void ToggleA4LandscapeHints()
        {
            if (_processing) return;
            _showA4LandscapeHints = !_showA4LandscapeHints;
            if (_showA4LandscapeHints) _showA4PortraitHints = false;
            SyncSplitHintButtons();
        }

        private void SyncSplitHintButtons()
        {
            _btnHintA4Portrait.Active = _showA4PortraitHints;
            _btnHintA4Landscape.Active = _showA4LandscapeHints;
            if (_btnHintA4Portrait.Active) _btnHintA4Portrait.BringToFront();
            else if (_btnHintA4Landscape.Active) _btnHintA4Landscape.BringToFront();
            _canvas.SetSplitHints(_showA4PortraitHints, _showA4LandscapeHints);
            UpdateSplitHintsInfo();
        }

        private void SetHintTipIfChanged(Control ctrl, string tip, ref string cache)
        {
            if (cache == tip) return;
            cache = tip;
            _toolTip.SetToolTip(ctrl, tip);
        }

        private void UpdateSplitHintsInfo()
        {
            if (_btnHintA4Portrait == null || _btnHintA4Landscape == null) return;
            if (!HasAnyPages)
            {
                SetHintTipIfChanged(_btnHintA4Portrait, "A4 Portrait Split Hint (210 × 297 mm) — Load a PDF to enable", ref _lastHintTipP);
                SetHintTipIfChanged(_btnHintA4Landscape, "A4 Landscape Split Hint (297 × 210 mm) — Load a PDF to enable", ref _lastHintTipL);
                return;
            }

            var pInfo = _loadedPages[_currentPage].Info;
            var curSt = GetOrCreateState(_currentPage);
            int pCount = 0, lCount = 0;
            double pStepMm = 0, lStepMm = 0;
            bool pIsExactA4 = false, lIsExactA4 = false;
            PdfSplitCanvas.SummarizeA4Hints(pInfo.VisualWidthPts, pInfo.VisualHeightPts, curSt, out pCount, out pStepMm, out pIsExactA4, out lCount, out lStepMm, out lIsExactA4);

            string pLines = pCount == 0 ? "fits 1×" : (pCount + (pCount == 1 ? " line" : " lines"));
            string lLines = lCount == 0 ? "fits 1×" : (lCount + (lCount == 1 ? " line" : " lines"));
            string pState = _showA4PortraitHints ? "ON" : "OFF";
            string lState = _showA4LandscapeHints ? "ON" : "OFF";
            string pRatio = pIsExactA4 ? "" : " • A4 210:297 ratio";
            string lRatio = lIsExactA4 ? "" : " • A4 297:210 ratio";

            SetHintTipIfChanged(_btnHintA4Portrait,
                string.Format(CultureInfo.InvariantCulture, "A4 Portrait Split Hint: {0}  •  {1:0.0} mm ({2}){3} — Click to toggle", pState, pStepMm, pLines, pRatio),
                ref _lastHintTipP);
            SetHintTipIfChanged(_btnHintA4Landscape,
                string.Format(CultureInfo.InvariantCulture, "A4 Landscape Split Hint: {0}  •  {1:0.0} mm ({2}){3} — Click to toggle", lState, lStepMm, lLines, lRatio),
                ref _lastHintTipL);
        }

        private void ResetCropAction()
        {
            int pg = (_canvas != null && _canvas.EditPageIndex >= 0 && _canvas.EditPageIndex < _loadedPages.Count)
                ? _canvas.EditPageIndex : _currentPage;
            if (_processing || pg < 0) return;
            var cur = GetOrCreateState(pg);
            PushUndoSnapshot(pg, cur);
            if (_chkCropAll.Checked)
            {
                _globalCropTemplate = new CropInsets();
                for (int p = 0; p < _loadedPages.Count; p++)
                {
                    var st = GetOrCreateState(p);
                    for (int s = 0; s < st.SliceCrops.Count; s++)
                        st.SliceCrops[s] = new CropInsets();
                }
            }
            else
            {
                for (int s = 0; s < cur.SliceCrops.Count; s++)
                    cur.SliceCrops[s] = new CropInsets();
            }
            _canvas.RefreshEditState(cur);
            UpdateUiState();
        }

        private void Canvas_CropCommit(PageEditState beforeSnapshot, int sliceIndex, CropInsets newCrop, bool applyAll)
        {
            int pg = (_canvas != null && _canvas.EditPageIndex >= 0 && _canvas.EditPageIndex < _loadedPages.Count)
                ? _canvas.EditPageIndex : _currentPage;
            if (_processing || pg < 0) return;
            PushUndoSnapshot(pg, beforeSnapshot);
            var st = GetOrCreateState(pg);
            if (applyAll)
            {
                _globalCropTemplate = newCrop;
                for (int p = 0; p < _loadedPages.Count; p++)
                {
                    var pst = GetOrCreateState(p);
                    for (int s = 0; s < pst.SliceCrops.Count; s++)
                        pst.SliceCrops[s] = newCrop;
                }
            }
            else if (sliceIndex >= 0 && sliceIndex < st.SliceCrops.Count)
            {
                st.SliceCrops[sliceIndex] = newCrop;
            }
            _canvas.RefreshEditState(st);
            UpdateUiState();
        }

        private void ClearCurrentPageCuts()
        {
            int pg = (_canvas != null && _canvas.EditPageIndex >= 0 && _canvas.EditPageIndex < _loadedPages.Count)
                ? _canvas.EditPageIndex : _currentPage;
            if (_processing || pg < 0) return;
            _canvas.CommitActiveTextEdit();
            var st = GetOrCreateState(pg);
            st.EnsureSync();
            bool hasChanges = st.Cuts.Count > 0 || st.SliceRotations[0] != 0 || st.SliceDeleted[0] || !st.SliceCrops[0].IsZero || (st.Annotations != null && st.Annotations.HasAny);
            if (!hasChanges) return;

            PushUndoSnapshot(pg, st);
            st.Cuts.Clear();
            st.SliceRotations.Clear(); st.SliceRotations.Add(0);
            st.SliceDeleted.Clear(); st.SliceDeleted.Add(false);
            st.SliceCrops.Clear(); st.SliceCrops.Add(new CropInsets());
            st.Annotations.ClearAll();
            _canvas.ClearSelection();
            _canvas.RefreshEditState(st);
            RebuildAnnotOptionsPanel();
            UpdateUiState();
        }

        private void UndoAction()
        {
            if (_processing || !HasAnyPages) return;
            if (_gridMode && _gridUndo.Count > 0)
            {
                var h = _gridUndo.Pop();
                if (h.IsOrderChange)
                {
                    _gridRedo.Push(new GridHistoryItem { IsOrderChange = true, OrderSnapshot = new List<PageSliceKey>(_customOrder) });
                    _customOrder = h.OrderSnapshot;
                }
                else
                {
                    var curSt = GetOrCreateState(h.PageIndex);
                    _gridRedo.Push(new GridHistoryItem { IsOrderChange = false, PageIndex = h.PageIndex, PageSnapshot = curSt.Clone() });
                    _pageStates[h.PageIndex] = h.PageSnapshot;
                    if (h.PageIndex == _canvas.EditPageIndex) _canvas.RefreshEditState(h.PageSnapshot);
                }
                MarkDirty();
                RebuildGridCards(false);
                UpdateUiState();
                return;
            }
            int pg = (_canvas.EditPageIndex >= 0 && _canvas.EditPageIndex < _loadedPages.Count) ? _canvas.EditPageIndex : _currentPage;
            var u = GetUndoStack(pg);
            if (u.Count == 0 && pg != _currentPage)
            {
                pg = _currentPage;
                u = GetUndoStack(pg);
            }
            if (u.Count == 0) return;
            var cur = GetOrCreateState(pg);
            GetRedoStack(pg).Push(cur.Clone());
            var prev = u.Pop();
            _pageStates[pg] = prev;
            if (pg == _canvas.EditPageIndex) _canvas.RefreshEditState(prev);
            else _canvas.Invalidate();
            MarkDirty();
            if (_gridMode) RebuildGridCards(false);
            RebuildAnnotOptionsPanel();
            UpdateUiState();
        }

        private void RedoAction()
        {
            if (_processing || !HasAnyPages) return;
            if (_gridMode && _gridRedo.Count > 0)
            {
                var h = _gridRedo.Pop();
                if (h.IsOrderChange)
                {
                    _gridUndo.Push(new GridHistoryItem { IsOrderChange = true, OrderSnapshot = new List<PageSliceKey>(_customOrder) });
                    _customOrder = h.OrderSnapshot;
                }
                else
                {
                    var curSt = GetOrCreateState(h.PageIndex);
                    _gridUndo.Push(new GridHistoryItem { IsOrderChange = false, PageIndex = h.PageIndex, PageSnapshot = curSt.Clone() });
                    _pageStates[h.PageIndex] = h.PageSnapshot;
                    if (h.PageIndex == _canvas.EditPageIndex) _canvas.RefreshEditState(h.PageSnapshot);
                }
                MarkDirty();
                RebuildGridCards(false);
                UpdateUiState();
                return;
            }
            int pg = (_canvas.EditPageIndex >= 0 && _canvas.EditPageIndex < _loadedPages.Count) ? _canvas.EditPageIndex : _currentPage;
            var r = GetRedoStack(pg);
            if (r.Count == 0 && pg != _currentPage)
            {
                pg = _currentPage;
                r = GetRedoStack(pg);
            }
            if (r.Count == 0) return;
            var cur = GetOrCreateState(pg);
            GetUndoStack(pg).Push(cur.Clone());
            var next = r.Pop();
            _pageStates[pg] = next;
            if (pg == _canvas.EditPageIndex) _canvas.RefreshEditState(next);
            else _canvas.Invalidate();
            MarkDirty();
            if (_gridMode) RebuildGridCards(false);
            RebuildAnnotOptionsPanel();
            UpdateUiState();
        }

        private void GoPrevPage()
        {
            if (_processing || _currentPage <= 0) return;
            ScrollToPage(_currentPage - 1, 0.0, false);
        }

        private void GoNextPage()
        {
            if (_processing || _currentPage < 0 || _currentPage >= _loadedPages.Count - 1) return;
            ScrollToPage(_currentPage + 1, 0.0, false);
        }

        private void GoToPage(int pageIndex)
        {
            if (_processing || _loadedPages.Count == 0) return;
            int clamped = Math.Max(0, Math.Min(_loadedPages.Count - 1, pageIndex));
            ScrollToPage(clamped, 0.0, false);
        }

        private void ChangeZoom(double factor)
        {
            if (_loadedPages.Count == 0) return;
            _fitWidth = false;
            double oldScale = _zoomScale;
            _zoomScale = Math.Max(0.28, Math.Min(4.0, _zoomScale * factor));
            if (Math.Abs(_zoomScale - oldScale) < 0.005) return;
            RelayoutDocument(true);
        }

        private void ToggleFitWidth()
        {
            if (_loadedPages.Count == 0) return;
            _fitWidth = true;
            _canvas.ScrollX = 0;
            RelayoutDocument(true);
        }

        private void Canvas_WheelScroll(int delta)
        {
            if (_slots.Count == 0 || MaxScrollYLong <= 0) return;
            double maxY = MaxScrollYLong;
            if (!_smoothActiveY)
            {
                _smoothCurY = _canvas.ScrollYLong;
                _smoothTargetY = _canvas.ScrollYLong;
            }
            double notchPx = Math.Max(42.0, Math.Abs(delta) * 0.95);
            _smoothTargetY += (delta > 0 ? -notchPx : notchPx);
            if (_smoothTargetY < 0) _smoothTargetY = 0;
            if (_smoothTargetY > maxY) _smoothTargetY = maxY;
            _scrollDir = delta < 0 ? 1 : -1;
            _smoothActiveY = true;
            if (!_smoothScrollTimer.Enabled) _smoothScrollTimer.Start();
        }

        private void Canvas_WheelHScroll(int delta)
        {
            if (!_hScroll.Visible) return;
            double maxX = MaxScrollX;
            if (!_smoothActiveX)
            {
                _smoothCurX = _canvas.ScrollX;
                _smoothTargetX = _canvas.ScrollX;
            }
            double notchPx = Math.Max(42.0, Math.Abs(delta) * 0.95);
            _smoothTargetX += (delta > 0 ? -notchPx : notchPx);
            if (_smoothTargetX < 0) _smoothTargetX = 0;
            if (_smoothTargetX > maxX) _smoothTargetX = maxX;
            _smoothActiveX = true;
            if (!_smoothScrollTimer.Enabled) _smoothScrollTimer.Start();
        }

        private void Canvas_WheelZoom(int delta)
        {
            if (_loadedPages.Count == 0) return;
            ChangeZoom(delta > 0 ? 1.15 : 1.0 / 1.15);
        }

        private void UpdateScrollbars()
        {
            if (_updatingScrollbars) return;
            _updatingScrollbars = true;
            _suppressScrollEvent = true;
            try
            {
                int cw = _contentWidth;
                long ch = _totalContentHeight;
                int vw = Math.Max(1, _canvas.ClientSize.Width);
                int vh = Math.Max(1, _canvas.ClientSize.Height);
                bool needV = ch > vh;
                bool needH = cw > vw;

                for (int pass = 0; pass < 2; pass++)
                {
                    _vScroll.Visible = needV;
                    _hScroll.Visible = needH;
                    _scrollCorner.Visible = needV && needH;
                    vw = Math.Max(1, _canvas.ClientSize.Width);
                    vh = Math.Max(1, _canvas.ClientSize.Height);
                    bool nV = ch > vh;
                    bool nH = cw > vw;
                    if (nV == needV && nH == needH) break;
                    needV = nV;
                    needH = nH;
                }
                if (_scrollCorner.Visible)
                    _scrollCorner.Location = new Point(_vScroll.Left, _hScroll.Top);

                if (needV)
                {
                    long maxScrollYLong = Math.Max(0L, ch - vh);
                    if (_canvas.ScrollYLong > maxScrollYLong) _canvas.ScrollYLong = maxScrollYLong;
                    if (_canvas.ScrollYLong < 0) _canvas.ScrollYLong = 0;

                    if (ch <= 1000000000L)
                    {
                        _vScrollScale = 1.0;
                        _vScroll.Minimum = 0;
                        _vScroll.LargeChange = Math.Max(1, vh);
                        _vScroll.SmallChange = 48;
                        _vScroll.Maximum = Math.Max(0, (int)ch - 1);
                    }
                    else
                    {
                        _vScrollScale = ch / 1000000000.0;
                        _vScroll.Minimum = 0;
                        _vScroll.LargeChange = Math.Max(1, (int)Math.Round(vh / _vScrollScale));
                        _vScroll.SmallChange = 1;
                        _vScroll.Maximum = 1000000000 - 1;
                    }
                    _vScroll.Value = DocYToVScrollValue(_canvas.ScrollYLong);
                }
                else
                {
                    _vScrollScale = 1.0;
                    _canvas.ScrollYLong = 0;
                }

                if (needH)
                {
                    _hScroll.Minimum = 0;
                    _hScroll.LargeChange = Math.Max(1, vw);
                    _hScroll.SmallChange = 48;
                    _hScroll.Maximum = Math.Max(0, cw - 1);
                    int maxScrollX = Math.Max(0, cw - vw);
                    if (_canvas.ScrollX > maxScrollX) _canvas.ScrollX = maxScrollX;
                    if (_canvas.ScrollX < 0) _canvas.ScrollX = 0;
                    _hScroll.Value = Math.Max(0, Math.Min(maxScrollX, _canvas.ScrollX));
                }
                else
                {
                    _canvas.ScrollX = 0;
                }
            }
            finally
            {
                _suppressScrollEvent = false;
                _updatingScrollbars = false;
            }
        }

        private void UpdateUiState()
        {
            bool hasDoc = HasAnyPages;
            _topPageNav.SetState(hasDoc ? (_currentPage + 1) : 0, _loadedPages.Count, hasDoc && !_processing && !_gridMode);
            _btnZoomOut.Enabled = hasDoc && !_processing;
            _btnZoomIn.Enabled = hasDoc && !_processing;
            _btnZoomFit.Enabled = hasDoc && !_processing;
            _btnAddFilesTop.Enabled = !_processing;
            _btnGridToggle.Enabled = hasDoc && !_processing;
            _btnCropToggle.Enabled = hasDoc && !_processing;
            _chkCropAll.Enabled = hasDoc && !_processing;
            _btnCropReset.Enabled = hasDoc && !_processing;
            _btnSave.Enabled = hasDoc && !_processing;
            _btnSaveAs.Enabled = hasDoc && !_processing;
            _btnPrintTop.Enabled = hasDoc && !_processing;
            _txtOutputName.Enabled = hasDoc && !_processing;
            _btnOpen.Enabled = !_processing;
            foreach (var tb in _toolButtons) tb.Enabled = hasDoc && !_processing;
            _annotOptions.Enabled = hasDoc && !_processing;
            if (_btnImageSig != null) _btnImageSig.Enabled = hasDoc && !_processing;
            if (_btnPdfLock != null) _btnPdfLock.Enabled = !_processing;
            if (_btnHintA4Portrait != null) _btnHintA4Portrait.Enabled = hasDoc && !_processing;
            if (_btnHintA4Landscape != null) _btnHintA4Landscape.Enabled = hasDoc && !_processing;

            if (!hasDoc)
            {
                _btnUndo.Enabled = false;
                _btnRedo.Enabled = false;
                _btnClearPage.Enabled = false;
                _lblDocStats.Text = "No PDF loaded";
                UpdateSplitHintsInfo();
                UpdateTopBarResponsiveLayout();
                return;
            }

            SyncCustomOrder();
            int totalOut = 0;
            int totalDeleted = 0;
            var activeDocs = new HashSet<int>();
            foreach (var key in _customOrder)
            {
                if (key.PageIndex < 0 || key.PageIndex >= _loadedPages.Count) continue;
                activeDocs.Add(_loadedPages[key.PageIndex].SourceDocId);
                var st = GetOrCreateState(key.PageIndex);
                if (key.SliceIndex >= 0 && key.SliceIndex < st.SliceDeleted.Count)
                {
                    if (st.SliceDeleted[key.SliceIndex]) totalDeleted++;
                    else totalOut++;
                }
            }

            int editPg = (_canvas != null && _canvas.EditPageIndex >= 0 && _canvas.EditPageIndex < _loadedPages.Count)
                ? _canvas.EditPageIndex : _currentPage;
            var curSt = GetOrCreateState(_currentPage);
            curSt.EnsureSync();
            var editSt = (editPg == _currentPage) ? curSt : GetOrCreateState(editPg);
            editSt.EnsureSync();
            int pageCuts = curSt.Cuts.Count;
            string delSuffix = totalDeleted > 0 ? ("  •  " + totalDeleted + " deleted") : "";
            string srcSuffix = activeDocs.Count > 1 ? ("  •  " + activeDocs.Count + " files") : "";

            if (_gridMode)
            {
                _lblDocStats.Text = string.Format(
                    "Grid: {0} card{1}  •  Output: {2} page{3}{4}{5}",
                    _customOrder.Count, _customOrder.Count == 1 ? "" : "s",
                    totalOut, totalOut == 1 ? "" : "s",
                    delSuffix, srcSuffix);
            }
            else
            {
                _lblDocStats.Text = string.Format(
                    "{0} cut{1}  •  Output: {2} page{3}{4}{5}",
                    pageCuts, pageCuts == 1 ? "" : "s",
                    totalOut, totalOut == 1 ? "" : "s",
                    delSuffix, srcSuffix);
            }

            _btnUndo.Enabled = !_processing && ((_gridMode && _gridUndo.Count > 0) || (!_gridMode && (GetUndoStack(editPg).Count > 0 || GetUndoStack(_currentPage).Count > 0)));
            _btnRedo.Enabled = !_processing && ((_gridMode && _gridRedo.Count > 0) || (!_gridMode && (GetRedoStack(editPg).Count > 0 || GetRedoStack(_currentPage).Count > 0)));
            _btnClearPage.Enabled = !_processing && (editSt.Cuts.Count > 0 || editSt.SliceRotations[0] != 0 || editSt.SliceDeleted[0] || !editSt.SliceCrops[0].IsZero || (editSt.Annotations != null && editSt.Annotations.HasAny));
            UpdateSplitHintsInfo();
            UpdateTopBarResponsiveLayout();
        }

        private static Button MakeCompPill(string text, Color bg, Color fg, Color border)
        {
            var b = new Button
            {
                Text = text,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Height = 23,
                MinimumSize = new Size(64, 23),
                Padding = new Padding(6, 0, 6, 0),
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand,
                Font = new Font("Segoe UI", 8.0f, FontStyle.Bold),
                BackColor = bg,
                ForeColor = fg,
                UseVisualStyleBackColor = false,
                TabStop = false,
                Margin = new Padding(0, 1, 5, 0)
            };
            b.FlatAppearance.BorderColor = border;
            b.FlatAppearance.BorderSize = 1;
            return b;
        }

        private static string FormatBytesSmart(long bytes)
        {
            if (bytes >= 1024L * 1024L)
                return (bytes / (1024.0 * 1024.0)).ToString("0.00", CultureInfo.InvariantCulture) + " MB";
            return Math.Max(1, bytes / 1024L).ToString(CultureInfo.InvariantCulture) + " KB";
        }

        private void ScheduleSizeAnalysis()
        {
            if (!HasAnyPages) { _compressBar.Visible = false; _sizeAnalysis = null; return; }
            int gen = Interlocked.Increment(ref _sizeAnalyzeGen);
            _sizeAnalysis = null;
            _compressBar.Visible = true;
            _lblCompOrig.Text = "Analyzing PDF size...";
            _btnCompLossless.Enabled = false;
            _btnCompLight.Enabled = false;
            _btnCompBalanced.Enabled = false;
            _btnCompMedium.Enabled = false;
            _btnCompSmallest.Enabled = false;
            _btnCompCustom.Enabled = false;

            // Snapshot immutable inputs for thread-safe background scan
            var srcSnap = new Dictionary<int, MultiSourceDocInput>();
            var pgSnap = new List<MultiSourcePageSpec>(_loadedPages.Count);
            foreach (var lp in _loadedPages)
            {
                SourceDocument sd;
                if (!_sourceDocs.TryGetValue(lp.SourceDocId, out sd)) continue;
                if (!srcSnap.ContainsKey(sd.DocId))
                {
                    srcSnap[sd.DocId] = new MultiSourceDocInput
                    {
                        DocId = sd.DocId,
                        IsImage = sd.IsImage,
                        Bytes = sd.RawBytes,
                        IsJpeg = sd.IsJpeg,
                        PixelWidth = sd.PixelWidth,
                        PixelHeight = sd.PixelHeight,
                        JpegComponents = sd.JpegComponents,
                        ExifRotate = sd.ExifRotate,
                        ExifFlipped = sd.ExifFlipped
                    };
                }
                pgSnap.Add(new MultiSourcePageSpec
                {
                    GlobalPageIndex = lp.GlobalIndex,
                    SourceDocId = lp.SourceDocId,
                    LocalPageIndex = lp.LocalPageIndex,
                    IsImage = lp.IsImage
                });
            }

            ThreadPool.QueueUserWorkItem(_ =>
            {
                PdfSizeAnalysis analysis = null;
                try { analysis = PdfLosslessSplitter.AnalyzeMultiSourceSize(srcSnap, pgSnap); }
                catch { analysis = null; }
                if (IsDisposed || !IsHandleCreated || gen != Volatile.Read(ref _sizeAnalyzeGen) || analysis == null) return;
                SafeBeginInvoke(() =>
                {
                    if (IsDisposed || gen != Volatile.Read(ref _sizeAnalyzeGen)) return;
                    _sizeAnalysis = analysis;
                    UpdateSizePillDisplay();
                });
            });
        }

        private void UpdateSizePillDisplay()
        {
            if (_sizeAnalysis == null || !HasAnyPages)
            {
                _compressBar.Visible = false;
                return;
            }
            var a = _sizeAnalysis;
            string origStr = FormatBytesSmart(a.OriginalBytes);
            string origShort = a.OriginalBytes >= 1024L * 1024L
                ? (a.OriginalBytes / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture) + " MB"
                : Math.Max(1, a.OriginalBytes / 1024L).ToString(CultureInfo.InvariantCulture) + " KB";

            _lblCompOrig.Text = string.Format("Original: {0}   |", origStr);
            _toolTip.SetToolTip(_lblCompOrig, string.Format("Original: {0}  •  {1} image{2} (JPEG:{3}, JP2:{4}, Flate:{5})  •  {6} dense vector pg  •  {7} dup / {8} raw",
                origStr, a.ImageCount, a.ImageCount == 1 ? "" : "s", a.JpegCount, a.JpxCount, a.FlateImageCount,
                a.BloatedVectorPages, a.DuplicateStreams, a.UncompressedStreams));

            int pLoss = a.OriginalBytes > 0 ? Math.Max(0, (int)Math.Round((a.OriginalBytes - a.LosslessMinBytes) * 100.0 / a.OriginalBytes)) : 0;

            _btnCompLossless.Text = pLoss > 0
                ? string.Format("✓ Lossless: {0} (−{1}%)", FormatBytesSmart(a.LosslessMinBytes), pLoss)
                : string.Format("✓ Lossless: {0}", FormatBytesSmart(a.LosslessMinBytes));
            _toolTip.SetToolTip(_btnCompLossless, string.Format("Save Lossless Minimum ({0} → {1}) — 0% quality loss, 0 pixels removed!", origShort, FormatBytesSmart(a.LosslessMinBytes)));
            _btnCompLossless.Enabled = true;

            bool canShrink = a.CanCompressLossy;
            _btnCompLight.Text = "Low: 10–25%";
            _toolTip.SetToolTip(_btnCompLight, string.Format("Original: {0} → target ~{1} (10%–25% smaller)\nRe-encodes JPEG, JP2/JPX, PNG & Flate images cleanly (keeps crisp vectors when possible).", origStr, FormatBytesSmart(a.LightBytes)));
            _btnCompLight.Enabled = canShrink;

            _btnCompBalanced.Text = "Balanced: 30–50%";
            _toolTip.SetToolTip(_btnCompBalanced, string.Format("Original: {0} → target ~{1} (30%–50% smaller)\nPrint-ready adaptive compression (even on already-compressed PDFs!).", origStr, FormatBytesSmart(a.BalancedBytes)));
            _btnCompBalanced.Enabled = canShrink;

            _btnCompMedium.Text = "Medium: 50–70%";
            _toolTip.SetToolTip(_btnCompMedium, string.Format("Original: {0} → target ~{1} (50%–70% smaller)\nStrong compression on images & heavy vector pages — crisp & readable!", origStr, FormatBytesSmart(a.MediumBytes)));
            _btnCompMedium.Enabled = canShrink;

            _btnCompSmallest.Text = "High: 75–85%";
            _toolTip.SetToolTip(_btnCompSmallest, string.Format("Original: {0} → target ~{1} (75%–85% smaller)\nMaximum shrink (iLovePDF Extreme style) for tiny portal/WhatsApp uploads!", origStr, FormatBytesSmart(a.SmallestBytes)));
            _btnCompSmallest.Enabled = canShrink;

            _btnCompCustom.Enabled = HasAnyPages;
            _compressBar.Visible = true;
        }

        private void ResumeBgPrefetch()
        {
            _pauseBgPrefetch = false;
            if (IsDisposed) return;
            if (_gridMode)
            {
                lock (_thumbLock) { EnsureThumbWorkerLocked(Volatile.Read(ref _thumbGen)); }
            }
            else
            {
                EnsureVisibleTilesAndPrefetch();
            }
        }

        private Func<int, int, int, long, byte[]> BuildWinrtPageRasterizer(Dictionary<int, PdfDocument> docSnapshot)
        {
            return (docId, localPageIdx, widthPx, jpgQ) =>
            {
                PdfDocument wdoc;
                if (docSnapshot == null || !docSnapshot.TryGetValue(docId, out wdoc) || wdoc == null)
                    return null;
                byte[] bmpBytes = null;
                int ilen = 0;
                lock (_winrtLock)
                {
                    if ((uint)localPageIdx >= wdoc.PageCount) return null;
                    using (var page = wdoc.GetPage((uint)localPageIdx))
                    {
                        var sz = page.Size;
                        if (sz.Width <= 0 || sz.Height <= 0) return null;
                        if (sz.Height / sz.Width > 3.5) return null; // Skip extreme-aspect mega-tall pages
                        uint dw = (uint)Math.Max(200, Math.Min(2200, widthPx));
                        uint dh = (uint)Math.Max(200, (int)Math.Round(dw * (sz.Height / sz.Width)));
                        if (dh > 4000)
                        {
                            double clamp = 4000.0 / dh;
                            dw = (uint)Math.Max(100, (int)Math.Round(dw * clamp));
                            dh = 4000;
                        }
                        using (var ras = new InMemoryRandomAccessStream())
                        {
                            var opts = new PdfPageRenderOptions
                            {
                                DestinationWidth = dw,
                                DestinationHeight = dh,
                                BitmapEncoderId = Windows.Graphics.Imaging.BitmapEncoder.BmpEncoderId,
                                BackgroundColor = Windows.UI.ColorHelper.FromArgb(255, 255, 255, 255)
                            };
                            WinRtSync.Await(page.RenderToStreamAsync(ras, opts));
                            ulong len = ras.Size;
                            if (len == 0 || len > 256UL * 1024 * 1024) return null;
                            ilen = (int)len;
                            ras.Seek(0);
                            using (var dr = new DataReader(ras))
                            {
                                WinRtSync.Await(dr.LoadAsync((uint)ilen));
                                bmpBytes = new byte[ilen];
                                dr.ReadBytes(bmpBytes);
                            }
                        }
                    }
                }
                using (Bitmap bmp = DecodeRawBmpToBitmap(bmpBytes, ilen, true))
                {
                    if (bmp == null) return null;
                    return EncodeBitmapAsJpeg(bmp, jpgQ);
                }
            };
        }

        private Dictionary<int, PdfDocument> SnapshotWinrtDocs()
        {
            var snap = new Dictionary<int, PdfDocument>();
            foreach (var kv in _sourceDocs)
            {
                if (!kv.Value.IsImage && kv.Value.WinrtDoc != null)
                    snap[kv.Key] = kv.Value.WinrtDoc;
            }
            return snap;
        }

        private void PromptSaveToTargetSize()
        {
            if (_processing || !HasAnyPages) return;
            using (var dlg = new Form
            {
                Text = "Compress to Exact Target Size",
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterParent,
                ClientSize = new Size(330, 146),
                MaximizeBox = false,
                MinimizeBox = false,
                Font = new Font("Segoe UI", 9f)
            })
            {
                var lbl = new Label { Text = "Maximum Target File Size:", Location = new Point(16, 20), AutoSize = true, Font = new Font("Segoe UI", 9f, FontStyle.Bold) };
                var num = new NumericUpDown
                {
                    Location = new Point(16, 48),
                    Width = 110,
                    DecimalPlaces = 1,
                    Minimum = 0.1m,
                    Maximum = 5000m,
                    Value = _sizeAnalysis != null && _sizeAnalysis.OriginalBytes > 3 * 1024 * 1024 ? 2.0m : 500m
                };
                var cmbUnit = new ComboBox { Location = new Point(134, 48), Width = 66, DropDownStyle = ComboBoxStyle.DropDownList };
                cmbUnit.Items.AddRange(new object[] { "MB", "KB" });
                cmbUnit.SelectedIndex = (_sizeAnalysis != null && _sizeAnalysis.OriginalBytes > 3 * 1024 * 1024) ? 0 : 1;

                var lblHint = new Label
                {
                    Text = "Auto-tunes highest possible quality to fit strictly under target!",
                    ForeColor = Color.FromArgb(100, 116, 139),
                    Font = new Font("Segoe UI", 8.0f),
                    Location = new Point(16, 78),
                    AutoSize = true
                };
                var btnOk = new Button { Text = "Compress && Save", DialogResult = DialogResult.OK, Location = new Point(116, 104), Size = new Size(122, 30), BackColor = Color.FromArgb(37, 99, 235), ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI", 8.75f, FontStyle.Bold) };
                var btnCancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(246, 104), Size = new Size(70, 30) };
                dlg.AcceptButton = btnOk;
                dlg.CancelButton = btnCancel;
                dlg.Controls.AddRange(new Control[] { lbl, num, cmbUnit, lblHint, btnOk, btnCancel });
                if (dlg.ShowDialog(this) != DialogResult.OK) return;

                long targetBytes = (long)((double)num.Value * (cmbUnit.SelectedIndex == 0 ? 1024.0 * 1024.0 : 1024.0));
                if (targetBytes < 10 * 1024) targetBytes = 10 * 1024;

                string baseName = Path.GetFileNameWithoutExtension(_inputPdfPath ?? "document");
                string dir = !string.IsNullOrEmpty(_outputDir) && Directory.Exists(_outputDir) ? _outputDir : Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                string tag = num.Value.ToString("0.#", CultureInfo.InvariantCulture) + (cmbUnit.SelectedIndex == 0 ? "MB" : "KB");
                using (var sfd = new SaveFileDialog
                {
                    Title = "Save Compressed PDF (Target <= " + tag + ")",
                    Filter = "PDF Files (*.pdf)|*.pdf",
                    InitialDirectory = dir,
                    FileName = baseName + "_" + tag + ".pdf"
                })
                {
                    if (sfd.ShowDialog(this) != DialogResult.OK) return;
                    StartTargetSizeProcessing(sfd.FileName, targetBytes);
                }
            }
        }

        private bool BuildExportSnapshot(out Dictionary<int, MultiSourceDocInput> srcInputs,
            out List<MultiSourcePageSpec> pageSpecs, out List<PageSliceKey> orderCopy, out string errorMsg,
            int syntheticBaseId, bool silentMode)
        {
            srcInputs = new Dictionary<int, MultiSourceDocInput>();
            pageSpecs = new List<MultiSourcePageSpec>();
            orderCopy = null;
            errorMsg = null;

            SyncCustomOrder();
            var usedPageIndices = new HashSet<int>();
            int keptTotal = 0;
            foreach (var k in _customOrder)
            {
                if (k.PageIndex < 0 || k.PageIndex >= _loadedPages.Count) continue;
                var st = GetOrCreateState(k.PageIndex);
                if (k.SliceIndex >= 0 && k.SliceIndex < st.SliceDeleted.Count && !st.SliceDeleted[k.SliceIndex])
                {
                    usedPageIndices.Add(k.PageIndex);
                    keptTotal++;
                }
            }
            if (keptTotal == 0)
            {
                if (silentMode) _btnSave.FlashError();
                errorMsg = "Saare pages/sections delete ho chuke hain!\nOutput ke liye kam se kam 1 section Restore karein ya Undo (Ctrl+Z) dabayein.";
                return false;
            }

            int synDocId = syntheticBaseId;
            foreach (int pIdx in usedPageIndices)
            {
                var lp = _loadedPages[pIdx];
                var st = GetOrCreateState(pIdx);
                SourceDocument sd;
                if (!_sourceDocs.TryGetValue(lp.SourceDocId, out sd)) continue;

                // Permanent Redact Mode: NEVER silently fall back to unredacted vector text if flattening fails!
                if (!lp.IsImage && st.Annotations != null && st.Annotations.HasErasers && st.Annotations.FlattenRedacted)
                {
                    double vw = Math.Max(1.0, lp.Info.VisualWidthPts);
                    double vh = Math.Max(1.0, lp.Info.VisualHeightPts);
                    int targetW = Math.Min(2600, Math.Max(1000, (int)Math.Round(vw * 240.0 / 72.0)));
                    var fullCard = new GridCardModel
                    {
                        Key = new PageSliceKey(pIdx, 0),
                        YTopPts = 0, YBotPts = vh, PageWidthPts = vw, Crop = new CropInsets()
                    };
                    Bitmap flatBmp = null;
                    byte[] jpgBytes = null;
                    try
                    {
                        flatBmp = RenderSliceBitmapAtWidth(fullCard, targetW, 4200);
                        if (flatBmp != null) jpgBytes = EncodeBitmapAsJpeg(flatBmp, 92L);
                        if (flatBmp == null || jpgBytes == null || jpgBytes.Length == 0)
                        {
                            errorMsg = "Page " + (pIdx + 1) + " par Permanent Redact flatten fail ho gaya. Security ke liye export rok diya gaya hai (unredacted text save nahi kiya gaya).";
                            return false;
                        }
                        int sid = synDocId--;
                        srcInputs[sid] = new MultiSourceDocInput
                        {
                            DocId = sid, IsImage = true, Bytes = jpgBytes, IsJpeg = true,
                            PixelWidth = flatBmp.Width, PixelHeight = flatBmp.Height, JpegComponents = 3,
                            ExifRotate = 0, ExifFlipped = false
                        };
                        pageSpecs.Add(new MultiSourcePageSpec
                        {
                            GlobalPageIndex = pIdx, SourceDocId = sid, LocalPageIndex = 0,
                            IsImage = true, ImageWidthPts = vw, ImageHeightPts = vh, BaseRotate = 0,
                            SplitSpec = new PageSplitSpec
                            {
                                Cuts = new List<double>(st.Cuts), SliceRotations = new List<int>(st.SliceRotations),
                                SliceDeleted = new List<bool>(st.SliceDeleted), SliceCrops = new List<CropInsets>(st.SliceCrops)
                            },
                            Annotations = null
                        });
                        continue;
                    }
                    finally
                    {
                        if (flatBmp != null) flatBmp.Dispose();
                    }
                }

                if (!srcInputs.ContainsKey(sd.DocId))
                {
                    srcInputs[sd.DocId] = new MultiSourceDocInput
                    {
                        DocId = sd.DocId, IsImage = sd.IsImage, Bytes = sd.RawBytes, IsJpeg = sd.IsJpeg,
                        PixelWidth = sd.PixelWidth, PixelHeight = sd.PixelHeight, JpegComponents = sd.JpegComponents,
                        ExifRotate = sd.ExifRotate, ExifFlipped = sd.ExifFlipped
                    };
                }
                pageSpecs.Add(new MultiSourcePageSpec
                {
                    GlobalPageIndex = pIdx, SourceDocId = lp.SourceDocId, LocalPageIndex = lp.LocalPageIndex,
                    IsImage = lp.IsImage, ImageWidthPts = lp.IsImage ? sd.DefaultWidthPts : 0, ImageHeightPts = lp.IsImage ? sd.DefaultHeightPts : 0,
                    BaseRotate = lp.BaseRotate,
                    SplitSpec = new PageSplitSpec
                    {
                        Cuts = new List<double>(st.Cuts), SliceRotations = new List<int>(st.SliceRotations),
                        SliceDeleted = new List<bool>(st.SliceDeleted), SliceCrops = new List<CropInsets>(st.SliceCrops)
                    },
                    Annotations = (st.Annotations != null && st.Annotations.HasAny) ? st.Annotations.Clone() : null
                });
            }

            orderCopy = new List<PageSliceKey>(_customOrder);
            return true;
        }

        private void StartTargetSizeProcessing(string outPath, long targetBytes)
        {
            if (_processing || !HasAnyPages) return;
            Dictionary<int, MultiSourceDocInput> srcInputs;
            List<MultiSourcePageSpec> pageSpecs;
            List<PageSliceKey> orderCopy;
            string snapErr;
            if (!BuildExportSnapshot(out srcInputs, out pageSpecs, out orderCopy, out snapErr, -2000, false))
            {
                MessageBox.Show(this, snapErr, "Export Stopped", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            long orig = _sizeAnalysis != null ? _sizeAnalysis.OriginalBytes : 0;
            var docSnap = SnapshotWinrtDocs();
            var rasterizer = BuildWinrtPageRasterizer(docSnap);
            _processing = true;
            _pauseBgPrefetch = true;
            Cursor = Cursors.WaitCursor;
            SetStatus("Compressing to target " + FormatBytesSmart(targetBytes) + "...", Color.FromArgb(29, 78, 216));
            UpdateUiState();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    int q, md;
                    PdfLosslessSplitter.BuildMultiSourcePdfToTargetSize(srcInputs, pageSpecs, orderCopy, outPath, targetBytes, rasterizer, (cur, tot) =>
                    {
                        SafeBeginInvoke(() =>
                        {
                            if (!IsDisposed) SetStatus(string.Format("Target compressing {0}/{1}...", cur, tot), Color.FromArgb(29, 78, 216));
                        });
                    }, out q, out md);
                    sw.Stop();
                    long outSz = 0;
                    try { outSz = new FileInfo(outPath).Length; } catch { }
                    SafeBeginInvoke(() =>
                    {
                        _processing = false;
                        ResumeBgPrefetch();
                        Cursor = Cursors.Default;
                        _btnSaveAs.FlashSaved(false);
                        UpdateUiState();
                        int sp = orig > 0 ? Math.Max(0, (int)Math.Round((orig - outSz) * 100.0 / orig)) : 0;
                        string qLbl = q >= 100 ? "Lossless (0% loss)" : ("Q" + q + (md > 0 ? (" · " + md + "px") : " · same px"));
                        SetStatus(string.Format("Saved {0}: {1} (−{2}% saved · {3}) • {4} ms",
                            Path.GetFileName(outPath), FormatBytesSmart(outSz), sp, qLbl, sw.ElapsedMilliseconds),
                            outSz <= targetBytes ? Color.FromArgb(21, 128, 61) : Color.FromArgb(146, 64, 14));
                    });
                }
                catch (Exception ex)
                {
                    SafeBeginInvoke(() =>
                    {
                        _processing = false;
                        ResumeBgPrefetch();
                        Cursor = Cursors.Default;
                        UpdateUiState();
                        SetStatus("Compression failed!", Color.FromArgb(185, 28, 28));
                        MessageBox.Show(this, "Compress error:\n\n" + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    });
                }
            });
        }

        private void PromptSaveCompressed(PdfCompressPreset preset, string suffix, int estLossPct)
        {
            if (_processing || !HasAnyPages) return;
            string baseName = Path.GetFileNameWithoutExtension(_inputPdfPath ?? "document");
            if (string.IsNullOrWhiteSpace(baseName)) baseName = "document";
            string dir = !string.IsNullOrEmpty(_outputDir) && Directory.Exists(_outputDir) ? _outputDir : Environment.GetFolderPath(Environment.SpecialFolder.Desktop);

            using (var sfd = new SaveFileDialog
            {
                Title = preset == PdfCompressPreset.Lossless
                    ? "Save Lossless Minimum PDF (0% Quality Loss)"
                    : (preset == PdfCompressPreset.Light ? "Save Low Compressed PDF (Target 10–25% Smaller)"
                    : (preset == PdfCompressPreset.Balanced ? "Save Balanced Compressed PDF (Target 30–50% Smaller)"
                    : (preset == PdfCompressPreset.Medium ? "Save Medium Compressed PDF (Target 50–70% Smaller)"
                    : "Save High Compressed PDF (Target 75–85% Smaller)"))),
                Filter = "PDF Files (*.pdf)|*.pdf",
                InitialDirectory = dir,
                FileName = baseName + suffix + ".pdf"
            })
            {
                if (sfd.ShowDialog(this) != DialogResult.OK) return;
                StartProcessing(sfd.FileName, true, false, preset, estLossPct);
            }
        }

        private void PromptProtectPdf()
        {
            if (_processing || !HasAnyPages) return;
            string pwd;
            if (!ShowPasswordDialog("Protect PDF — Set Password",
                "Naya password set karein (128-bit PDF encryption):\nAdobe Acrobat, Chrome, Edge & mobile sabme chalega.",
                true, out pwd))
                return;

            string baseName = Path.GetFileNameWithoutExtension(_inputPdfPath ?? "document");
            if (string.IsNullOrWhiteSpace(baseName)) baseName = "document";
            string dir = !string.IsNullOrEmpty(_outputDir) && Directory.Exists(_outputDir) ? _outputDir : Environment.GetFolderPath(Environment.SpecialFolder.Desktop);

            string outPath;
            using (var sfd = new SaveFileDialog
            {
                Title = "Save Password-Protected PDF",
                Filter = "PDF Files (*.pdf)|*.pdf",
                InitialDirectory = dir,
                FileName = baseName + "_locked.pdf"
            })
            {
                if (sfd.ShowDialog(this) != DialogResult.OK) return;
                outPath = sfd.FileName;
            }

            Dictionary<int, MultiSourceDocInput> srcInputs;
            List<MultiSourcePageSpec> pageSpecs;
            List<PageSliceKey> orderCopy;
            string snapErr;
            if (!BuildExportSnapshot(out srcInputs, out pageSpecs, out orderCopy, out snapErr, -3000, false))
            {
                MessageBox.Show(this, snapErr, "Export Stopped", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            _processing = true;
            Cursor = Cursors.WaitCursor;
            SetStatus("Protecting PDF with password...", Color.FromArgb(180, 83, 9));
            UpdateUiState();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                string tmpPlain = Path.Combine(Path.GetTempPath(), "mzh_lock_" + Guid.NewGuid().ToString("N") + ".pdf");
                var sw = Stopwatch.StartNew();
                try
                {
                    PdfLosslessSplitter.BuildMultiSourcePdf(srcInputs, pageSpecs, orderCopy, tmpPlain, null, PdfCompressPreset.Lossless);
                    byte[] plainBytes = File.ReadAllBytes(tmpPlain);
                    PdfSecurity.EncryptPdfBytesToFile(plainBytes, pwd, outPath);
                    sw.Stop();
                    long sz = 0;
                    try { sz = new FileInfo(outPath).Length; } catch { }
                    SafeBeginInvoke(() =>
                    {
                        _processing = false;
                        Cursor = Cursors.Default;
                        UpdateUiState();
                        SetStatus(string.Format("🔒 Protected PDF saved: {0} ({1}) • {2} ms",
                            Path.GetFileName(outPath), FormatBytesSmart(sz), sw.ElapsedMilliseconds), Color.FromArgb(180, 83, 9));
                        MessageBox.Show(this,
                            "Password successfully set ho gaya!\n\nFile: " + outPath + "\nSize: " + FormatBytesSmart(sz) + "\nEncryption: 128-bit PDF Standard",
                            "PDF Protected", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    });
                }
                catch (Exception ex)
                {
                    SafeBeginInvoke(() =>
                    {
                        _processing = false;
                        Cursor = Cursors.Default;
                        UpdateUiState();
                        SetStatus("Protect failed!", Color.FromArgb(185, 28, 28));
                        MessageBox.Show(this, "Password set nahi ho saka:\n\n" + ex.Message, "Protect Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    });
                }
                finally
                {
                    try { if (File.Exists(tmpPlain)) File.Delete(tmpPlain); } catch { }
                }
            });
        }

        private void PromptUnlockPdf(string preselectedPath)
        {
            if (_processing) return;
            string inPath = preselectedPath;
            if (string.IsNullOrEmpty(inPath))
            {
                using (var ofd = new OpenFileDialog
                {
                    Title = "Select Password-Protected PDF to Unlock",
                    Filter = "PDF Files (*.pdf)|*.pdf"
                })
                {
                    if (ofd.ShowDialog(this) != DialogResult.OK) return;
                    inPath = ofd.FileName;
                }
            }

            bool isEnc;
            string encErr;
            if (!PdfSecurity.TryCheckFileEncrypted(inPath, out isEnc, out encErr))
            {
                MessageBox.Show(this, "PDF padhi nahi ja saki:\n\n" + encErr,
                    "Read Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            if (!isEnc)
            {
                MessageBox.Show(this, "Ye PDF pehle se unlocked hai (isme koi password nahi laga hai).",
                    "Already Unlocked", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string pwd;
            if (!ShowPasswordDialog("Unlock PDF — Remove Password",
                "File: " + Path.GetFileName(inPath) + "\nCurrent password enter karein taaki password permanently remove ho sake:",
                false, out pwd))
                return;

            string dir = Path.GetDirectoryName(inPath) ?? Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            string baseName = Path.GetFileNameWithoutExtension(inPath);
            string outPath;
            using (var sfd = new SaveFileDialog
            {
                Title = "Save Unlocked PDF (No Password)",
                Filter = "PDF Files (*.pdf)|*.pdf",
                InitialDirectory = dir,
                FileName = baseName + "_unlocked.pdf"
            })
            {
                if (sfd.ShowDialog(this) != DialogResult.OK) return;
                outPath = sfd.FileName;
            }

            _processing = true;
            Cursor = Cursors.WaitCursor;
            SetStatus("Unlocking PDF...", Color.FromArgb(29, 78, 216));
            UpdateUiState();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    PdfSecurity.DecryptPdfFileToFile(inPath, pwd, outPath);
                    sw.Stop();
                    long sz = 0;
                    try { sz = new FileInfo(outPath).Length; } catch { }
                    SafeBeginInvoke(() =>
                    {
                        _processing = false;
                        Cursor = Cursors.Default;
                        UpdateUiState();
                        SetStatus(string.Format("🔓 Unlocked PDF saved: {0} ({1}) • {2} ms",
                            Path.GetFileName(outPath), FormatBytesSmart(sz), sw.ElapsedMilliseconds), Color.FromArgb(21, 128, 61));
                        var dr = MessageBox.Show(this,
                            "Password successfully remove ho gaya!\n\nFile: " + outPath + "\n\nKya is unlocked PDF ko abhi editor me open karein?",
                            "PDF Unlocked", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                        if (dr == DialogResult.Yes) LoadPdfFile(outPath);
                    });
                }
                catch (Exception ex)
                {
                    SafeBeginInvoke(() =>
                    {
                        _processing = false;
                        Cursor = Cursors.Default;
                        UpdateUiState();
                        SetStatus("Unlock failed!", Color.FromArgb(185, 28, 28));
                        MessageBox.Show(this, ex.Message, "Unlock Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    });
                }
            });
        }

        private bool ShowPasswordDialog(string title, string subtitle, bool requireConfirm, out string password)
        {
            password = null;
            using (var dlg = new Form
            {
                Text = title,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterParent,
                ClientSize = new Size(370, requireConfirm ? 228 : 180),
                MaximizeBox = false,
                MinimizeBox = false,
                BackColor = Color.White,
                Font = new Font("Segoe UI", 9.0f)
            })
            {
                var lblSub = new Label { Text = subtitle, Location = new Point(18, 14), Size = new Size(334, 38), ForeColor = Color.FromArgb(71, 85, 105), Font = new Font("Segoe UI", 8.5f) };
                var lbl1 = new Label { Text = "Password:", Location = new Point(18, 60), AutoSize = true, Font = new Font("Segoe UI", 8.75f, FontStyle.Bold) };
                var txt1 = new TextBox { Location = new Point(18, 80), Width = 334, UseSystemPasswordChar = true, Font = new Font("Segoe UI", 9.5f) };

                TextBox txt2 = null;
                if (requireConfirm)
                {
                    var lbl2 = new Label { Text = "Confirm Password:", Location = new Point(18, 112), AutoSize = true, Font = new Font("Segoe UI", 8.75f, FontStyle.Bold) };
                    txt2 = new TextBox { Location = new Point(18, 132), Width = 334, UseSystemPasswordChar = true, Font = new Font("Segoe UI", 9.5f) };
                    dlg.Controls.Add(lbl2);
                    dlg.Controls.Add(txt2);
                }

                int chkY = requireConfirm ? 162 : 114;
                var chkShow = new CheckBox { Text = "Show password", Location = new Point(18, chkY), AutoSize = true, ForeColor = Color.FromArgb(71, 85, 105) };
                chkShow.CheckedChanged += (s, e) =>
                {
                    txt1.UseSystemPasswordChar = !chkShow.Checked;
                    if (txt2 != null) txt2.UseSystemPasswordChar = !chkShow.Checked;
                };

                int btnY = requireConfirm ? 186 : 138;
                var btnOk = new Button
                {
                    Text = requireConfirm ? "Lock && Save" : "Unlock && Save",
                    Location = new Point(158, btnY),
                    Size = new Size(112, 30),
                    BackColor = requireConfirm ? Color.FromArgb(217, 119, 6) : Color.FromArgb(22, 163, 74),
                    ForeColor = Color.White,
                    FlatStyle = FlatStyle.Flat,
                    Font = new Font("Segoe UI", 8.75f, FontStyle.Bold),
                    Cursor = Cursors.Hand
                };
                btnOk.FlatAppearance.BorderSize = 0;
                btnOk.Click += (s, e) =>
                {
                    if (string.IsNullOrEmpty(txt1.Text))
                    {
                        MessageBox.Show(dlg, "Kripya password enter karein.", "Password Required", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        txt1.Focus();
                        return;
                    }
                    if (requireConfirm && txt1.Text != txt2.Text)
                    {
                        MessageBox.Show(dlg, "Dono passwords match nahi kar rahe! Dobara check karein.", "Mismatch", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        txt2.Focus();
                        txt2.SelectAll();
                        return;
                    }
                    dlg.DialogResult = DialogResult.OK;
                    dlg.Close();
                };
                var btnCancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(278, btnY), Size = new Size(74, 30) };

                dlg.AcceptButton = btnOk;
                dlg.CancelButton = btnCancel;
                dlg.Controls.AddRange(new Control[] { lblSub, lbl1, txt1, chkShow, btnOk, btnCancel });
                dlg.Shown += (s, e) => txt1.Focus();

                if (dlg.ShowDialog(this) != DialogResult.OK) return false;
                password = txt1.Text;
                return true;
            }
        }

        private void StartProcessing(string outPath, bool overwriteConfirmed, bool silentMode)
        {
            StartProcessing(outPath, overwriteConfirmed, silentMode, PdfCompressPreset.None, 0);
        }

        private void StartProcessing(string outPath, bool overwriteConfirmed, bool silentMode, PdfCompressPreset compressPreset, int estLossPct)
        {
            if (_processing || !HasAnyPages) return;

            Dictionary<int, MultiSourceDocInput> srcInputs;
            List<MultiSourcePageSpec> pageSpecs;
            List<PageSliceKey> orderCopy;
            string snapErr;
            if (!BuildExportSnapshot(out srcInputs, out pageSpecs, out orderCopy, out snapErr, -1000, silentMode))
            {
                MessageBox.Show(this, snapErr, "Export Stopped", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            long savedVersion = _editVersion;
            bool isAdaptiveLossy = (compressPreset == PdfCompressPreset.Light || compressPreset == PdfCompressPreset.Balanced ||
                                    compressPreset == PdfCompressPreset.Medium || compressPreset == PdfCompressPreset.Smallest);
            var docSnap = isAdaptiveLossy ? SnapshotWinrtDocs() : null;
            var rasterizer = isAdaptiveLossy ? BuildWinrtPageRasterizer(docSnap) : null;
            _processing = true;
            if (isAdaptiveLossy) _pauseBgPrefetch = true;
            if (silentMode) _btnSave.SetSaving();
            else Cursor = Cursors.WaitCursor;
            SetStatus(silentMode ? "Saving..." : (isAdaptiveLossy ? "Compressing PDF..." : "Saving PDF..."), Color.FromArgb(29, 78, 216));
            UpdateUiState();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    int outPages;
                    int achQ = 100, achMd = 0, achVec = 0;
                    Action<int, int> prog = (cur, tot) =>
                    {
                        if (!silentMode)
                        {
                            SafeBeginInvoke(() =>
                            {
                                if (!IsDisposed)
                                    SetStatus(string.Format(compressPreset != PdfCompressPreset.None ? "Optimizing {0}/{1}..." : "Saving {0}/{1}...", cur, tot), Color.FromArgb(29, 78, 216));
                            });
                        }
                    };
                    if (isAdaptiveLossy)
                    {
                        outPages = PdfLosslessSplitter.BuildMultiSourcePdfAdaptivePreset(
                            srcInputs, pageSpecs, orderCopy, outPath, compressPreset, rasterizer, prog,
                            out achQ, out achMd, out achVec);
                    }
                    else
                    {
                        outPages = PdfLosslessSplitter.BuildMultiSourcePdf(srcInputs, pageSpecs, orderCopy, outPath, prog, compressPreset);
                    }
                    sw.Stop();
                    SafeBeginInvoke(() => OnSplitSuccess(outPath, outPages, sw.ElapsedMilliseconds, silentMode, savedVersion, compressPreset, achQ, achMd, achVec));
                }
                catch (Exception ex)
                {
                    SafeBeginInvoke(() =>
                    {
                        _processing = false;
                        ResumeBgPrefetch();
                        if (silentMode) _btnSave.FlashError();
                        else Cursor = Cursors.Default;
                        SetStatus("Save failed!", Color.FromArgb(185, 28, 28));
                        UpdateUiState();
                        string msg = ex.Message;
                        if (ex is IOException || ex is UnauthorizedAccessException)
                            msg += "\n\nAgar ye PDF kisi aur app (Adobe Reader / Browser) me khula hai, to pehle use band karein ya Save As se save karein.";
                        MessageBox.Show(this, "PDF save nahi ho saka:\n\n" + msg, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    });
                }
            });
        }

        private static byte[] EncodeBitmapAsJpeg(Bitmap bmp, long quality)
        {
            ImageCodecInfo jpgEncoder = null;
            foreach (var codec in ImageCodecInfo.GetImageEncoders())
            {
                if (codec.FormatID == ImageFormat.Jpeg.Guid) { jpgEncoder = codec; break; }
            }
            using (var ms = new MemoryStream())
            {
                if (jpgEncoder != null)
                {
                    using (var ep = new EncoderParameters(1))
                    {
                        ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, Math.Max(50L, Math.Min(100L, quality)));
                        bmp.Save(ms, jpgEncoder, ep);
                    }
                }
                else
                {
                    bmp.Save(ms, ImageFormat.Jpeg);
                }
                return ms.ToArray();
            }
        }

        private void OnSplitSuccess(string outPath, int outPages, long elapsedMs, bool silentMode, long savedVersion, PdfCompressPreset compressPreset, int achQ, int achMd, int achVec)
        {
            _processing = false;
            ResumeBgPrefetch();
            if (!silentMode) Cursor = Cursors.Default;

            long fileSize = 0;
            try { fileSize = new FileInfo(outPath).Length; } catch { }
            string sizeStr = FormatBytesSmart(fileSize);

            if (silentMode)
            {
                bool stillDirty = (_editVersion != savedVersion);
                _isDirty = stillDirty;
                UpdateWindowTitle();
                _btnSave.FlashSaved(stillDirty);
                SetStatus((stillDirty ? "Saved (new unsaved edits): " : "Saved ") + Path.GetFileName(outPath) + " • " + sizeStr + " • " + elapsedMs + " ms", Color.FromArgb(21, 128, 61));
                UpdateUiState();
                return;
            }

            if (compressPreset != PdfCompressPreset.None)
            {
                long orig = (_sizeAnalysis != null && _sizeAnalysis.OriginalBytes > 0) ? _sizeAnalysis.OriginalBytes : fileSize;
                int savedPct = orig > 0 ? Math.Max(0, (int)Math.Round((orig - fileSize) * 100.0 / orig)) : 0;
                string detail = compressPreset == PdfCompressPreset.Lossless
                    ? "0% quality loss"
                    : (achQ >= 100 ? "Lossless" : ("Q" + achQ + (achMd > 0 ? (" · " + achMd + "px") : " · orig px") + (achVec > 0 ? " · vec→img" : "")));
                _btnSaveAs.FlashSaved(false);
                UpdateUiState();
                SetStatus(string.Format("Saved {0}: {1} (was {2}, −{3}% saved · {4}) • {5} ms",
                    Path.GetFileName(outPath), sizeStr, FormatBytesSmart(orig), savedPct, detail, elapsedMs),
                    Color.FromArgb(21, 128, 61));
                return;
            }

            // Save As also completes silently with smooth icon glow (zero popup dialog!)
            _btnSaveAs.FlashSaved(false);
            UpdateUiState();
            SetStatus("Saved As: " + Path.GetFileName(outPath) + " • " + sizeStr + " • " + elapsedMs + " ms", Color.FromArgb(21, 128, 61));
        }
    }

    internal sealed class DoneDialog : Form
    {
        public enum DoneAction { KeepOpen, OpenPdf, PrintNow, OpenFolder, CloseApp }
        private DoneAction _action = DoneAction.KeepOpen;

        public DoneDialog(string outPath, int outPages, string sizeStr, long elapsedMs)
        {
            Text = "PDF Split Complete!";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(510, 210);
            BackColor = Color.White;
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);

            var lblTitle = new Label
            {
                Text = "✔  100% Original Quality Split Complete!",
                ForeColor = Color.FromArgb(22, 163, 74),
                Font = new Font("Segoe UI", 12f, FontStyle.Bold),
                Location = new Point(20, 18),
                AutoSize = true
            };
            var lblMeta = new Label
            {
                Text = string.Format("Output Pages: {0}   •   Size: {1}   •   Time: {2} ms", outPages, sizeStr, elapsedMs),
                ForeColor = Color.FromArgb(71, 85, 105),
                Font = new Font("Segoe UI", 9f, FontStyle.Regular),
                Location = new Point(22, 49),
                AutoSize = true
            };
            var txtPath = new TextBox
            {
                Text = outPath,
                ReadOnly = true,
                Location = new Point(22, 78),
                Size = new Size(466, 26),
                BackColor = Color.FromArgb(248, 250, 252),
                BorderStyle = BorderStyle.FixedSingle
            };

            var btnOpenPdf = new Button
            {
                Text = "Open PDF",
                Location = new Point(22, 128),
                Size = new Size(92, 36),
                BackColor = Color.FromArgb(37, 99, 235),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9.25f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            btnOpenPdf.FlatAppearance.BorderSize = 0;
            btnOpenPdf.Click += (s, e) => { _action = DoneAction.OpenPdf; Close(); };

            var btnPrintNow = new Button
            {
                Text = "Print A4",
                Location = new Point(122, 128),
                Size = new Size(88, 36),
                BackColor = Color.FromArgb(22, 163, 74),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9.25f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            btnPrintNow.FlatAppearance.BorderSize = 0;
            btnPrintNow.Click += (s, e) => { _action = DoneAction.PrintNow; Close(); };

            var btnFolder = new Button
            {
                Text = "Folder",
                Location = new Point(218, 128),
                Size = new Size(80, 36),
                BackColor = Color.FromArgb(241, 245, 249),
                ForeColor = Color.FromArgb(30, 41, 59),
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9.25f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            btnFolder.FlatAppearance.BorderSize = 0;
            btnFolder.Click += (s, e) => { _action = DoneAction.OpenFolder; Close(); };

            var btnKeep = new Button
            {
                Text = "Keep Editing",
                Location = new Point(306, 128),
                Size = new Size(98, 36),
                BackColor = Color.FromArgb(241, 245, 249),
                ForeColor = Color.FromArgb(30, 41, 59),
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9f, FontStyle.Regular),
                Cursor = Cursors.Hand
            };
            btnKeep.FlatAppearance.BorderSize = 0;
            btnKeep.Click += (s, e) => { _action = DoneAction.KeepOpen; Close(); };

            var btnClose = new Button
            {
                Text = "Close",
                Location = new Point(412, 128),
                Size = new Size(76, 36),
                BackColor = Color.FromArgb(254, 242, 242),
                ForeColor = Color.FromArgb(185, 28, 28),
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9.25f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            btnClose.FlatAppearance.BorderSize = 0;
            btnClose.Click += (s, e) => { _action = DoneAction.CloseApp; Close(); };

            AcceptButton = btnOpenPdf;
            CancelButton = btnKeep;

            Controls.Add(lblTitle);
            Controls.Add(lblMeta);
            Controls.Add(txtPath);
            Controls.Add(btnOpenPdf);
            Controls.Add(btnPrintNow);
            Controls.Add(btnFolder);
            Controls.Add(btnKeep);
            Controls.Add(btnClose);
        }

        public DoneAction ShowAndGetAction(IWin32Window owner)
        {
            ShowDialog(owner);
            return _action;
        }
    }

    internal sealed class PdfSplitCanvas : Control
    {
        private const int PAD = 18;
        private const int HIT_PX = 9;
        private const double PT_TO_MM = 25.4 / 72.0;
        private const double A4_SHORT_MM = 210.0;
        private const double A4_LONG_MM = 297.0;
        private const double A4_PORTRAIT_RATIO = A4_LONG_MM / A4_SHORT_MM;
        private const double A4_LANDSCAPE_RATIO = A4_SHORT_MM / A4_LONG_MM;
        private const int MAX_A4_HINTS_PER_SLICE = 500;

        private bool _showA4PortraitHints = false;
        private bool _showA4LandscapeHints = false;

        private List<PageLayoutSlot> _slots = new List<PageLayoutSlot>();
        private long _totalContentH = 0;
        private int _contentW = 0;
        private PageRenderSource _source;
        private int _pageIndex = -1;
        private double _pdfW = 0;
        private double _pdfH = 0;
        private int _imgW = 0;
        private int _imgH = 0;
        private PageEditState _state = new PageEditState();

        public Func<int, TileDef, int, Action<Bitmap>, bool> TileDrawer;
        public Func<int, PageEditState> StateProvider;
        public Func<int, RectangleF, Bitmap> HighResRegionCapturerForPage;

        public int ScrollX = 0;
        public long ScrollYLong = 0;
        public int ScrollY { get { return (int)Math.Min(int.MaxValue, Math.Max(0L, ScrollYLong)); } set { ScrollYLong = Math.Max(0L, value); } }
        public int EditPageIndex { get { return _pageIndex; } }

        private enum SliceBtnKind { None, RotateCCW, RotateCW, Delete, Restore }
        private struct SliceBtnRect
        {
            public int PageIndex;
            public int SliceIndex;
            public SliceBtnKind Kind;
            public RectangleF Rect;
        }
        private readonly List<SliceBtnRect> _activeButtons = new List<SliceBtnRect>();
        private int _hoverBtnPage = -1;
        private int _hoverBtnSlice = -1;
        private SliceBtnKind _hoverBtnKind = SliceBtnKind.None;

        private enum CropHandle { None, Left, Right, Top, Bottom, TopLeft, TopRight, BottomLeft, BottomRight }
        public bool CropAll = true;
        private bool _cropMode = false;
        private int _cropDragSlice = -1;
        private CropHandle _cropDragHandle = CropHandle.None;
        private PageEditState _cropBeforeSnap;
        private CropInsets _cropDragStart;
        private Point _cropDragStartPt;
        private int _cropHoverSlice = -1;
        private CropHandle _cropHoverHandle = CropHandle.None;

        private int _hoverPageIndex = -1;
        private int _hoverIndex = -1;
        private int _dragIndex = -1;
        private double _dragOrigY = 0;
        private int _hoverMouseX = -1;
        private int _hoverMouseY = -1;
        private bool _hoverOnPage = false;

        public event Action<double> OnAddLine;
        public event Action<int> OnDeleteLine;
        public event Action<int, double, double> OnMoveLineCommit;
        public event Action<int, int, int> OnRotateSlice;
        public event Action<int, int> OnDeleteSlice;
        public event Action<int, int> OnRestoreSlice;
        public event Action<PageEditState, int, CropInsets, bool> OnCropCommit;
        public event Action<PageEditState> OnAnnotationCommit;
        public event Action<TextAnnotation, SymbolAnnotation> OnSelectedAnnotationChanged;
        public event Action<Color> OnColorPicked;
        public event Action<WhiteoutRect> OnWhiteoutSelected;
        public event Action<ImageAnnotation, bool> OnAreaCopied;
        public event Action<ImageAnnotation> OnImageSelected;
        public event Action<float> OnImageRotationChanged;
        public event Action<int> OnActiveEditPageChanged;
        public event Action<string[], Point> OnExternalImagesDropped;
        public event Action<string[]> OnExternalPdfDropped;
        public event Action<string> OnImageAction;
        public event Action OnOpenRequested;
        public event Action<int> OnWheelScroll;
        public event Action<int> OnWheelHScroll;
        public event Action<int> OnWheelZoom;

        // Annotation tool state
        private AnnotationTool _tool = AnnotationTool.None;
        private Color _penColor = Color.FromArgb(15, 23, 42);
        private float _penWidthPts = 2.0f;
        private Color _hiColor = Color.FromArgb(255, 242, 0);
        private float _hiOpacity = 0.42f;
        private float _hiWidthPts = 16.0f;
        private float _eraserRadiusPts = 14.0f;
        private EraserMode _eraserMode = EraserMode.Brush;
        private EraserShape _eraserShape = EraserShape.Round;
        private bool _eraserAutoBg = true;
        private Color _eraserColor = Color.White;
        private bool _eyedropperActive = false;
        private Color _liveAutoBgColor = Color.White;
        private Point _lastAutoBgPt = new Point(-9999, -9999);
        private string _textFontFamily = "Arial";
        private float _textFontSizePts = 14.0f;
        private bool _textBold = false;
        private bool _textItalic = false;
        private bool _textUnderline = false;
        private Color _textColor = Color.FromArgb(15, 23, 42);
        private Color _tickColor = Color.FromArgb(22, 163, 74);
        private Color _crossColor = Color.FromArgb(220, 38, 38);
        private float _stampSizePts = 24.0f;

        private InkStroke _activeStroke;
        private PointF _strokeStartPts;
        private PageEditState _annotBeforeSnap;
        private bool _isErasing = false;
        private bool _eraserChangedAny = false;

        private int _selTextIdx = -1;
        private int _selSymIdx = -1;
        private int _selStrokeIdx = -1;
        private int _selWhiteoutIdx = -1;
        private int _selImageIdx = -1;
        private int _selCutIdx = -1;
        private RectangleF _selCutDelRect = RectangleF.Empty;
        private bool _draggingText = false;
        private bool _draggingSym = false;
        private bool _draggingStroke = false;
        private bool _draggingWhiteout = false;
        private bool _draggingImage = false;
        private bool _rotatingImage = false;
        private float _rotOrigDeg = 0f;
        private float _rotAccumDeg = 0f;
        private float _rotLastPointerDeg = 0f;
        private PointF _rotCenterScreen;
        private PointF _rotHandleCenterPt = PointF.Empty;
        private bool _hoverRotHandle = false;
        private int _resizingWoCorner = -1; // 0=TL,1=TR,2=BR,3=BL
        private int _resizingImgCorner = -1;
        private bool _resizingSym = false;
        private bool _drawingWhiteout = false;
        private PointF _woStartPts;
        private WhiteoutRect _activeWhiteout;
        private RectangleF _dragOrigWoRect;
        private RectangleF _dragOrigImgRect;
        private float _dragOrigImgRot = 0f;
        private PointF _dragOrigImgCenter;
        private PointF _dragStartPts;
        private float _dragOrigX, _dragOrigY2, _dragOrigSize;
        private List<PointF> _dragOrigStrokePts;
        private PageEditState _strokeStyleBeforeSnap;
        private RectangleF _selDeleteRect = RectangleF.Empty;
        private RectangleF _selResizeRect = RectangleF.Empty;
        private readonly RectangleF[] _selWoCorners = new RectangleF[4];
        private readonly RectangleF[] _selImgCorners = new RectangleF[4];
        private readonly PointF[] _selImgCornerPts = new PointF[4];

        // SelectArea (Copy/Cut Rect, Round, Lasso) + Image Drag&Drop state
        private AreaSelectShape _areaShape = AreaSelectShape.Rect;
        private bool _areaAutoCut = false;
        private ImageBlendMode _imgBlendMode = ImageBlendMode.AutoKnockout;
        private int _imgBlendTolerance = 24;
        private int _imgFeatherPx = 1;
        private bool _selectingArea = false;
        private PointF _areaStartPts;
        private PointF _areaCurPts;
        private readonly List<PointF> _lassoPts = new List<PointF>();
        private bool _hasPersistedSel = false;
        private RectangleF _persistedSelRect = RectangleF.Empty;
        private bool _persistedSelIsEllipse = false;
        private PointF[] _persistedSelNormPoly = null;
        private readonly System.Windows.Forms.Timer _antsTimer;
        private float _antsOffset = 0f;
        private PageEditState _imgEditBeforeSnap;
        private bool _extImgHover = false;
        private Point _extImgDropPt;
        private readonly ContextMenuStrip _imgCtxMenu;

        private TextBox _inlineTextBox;
        private Font _ownedInlineFont;
        private int _inlineFontHeight = 20;
        private int _editingTextIdx = -1;
        private bool _committingInlineText = false;
        private string _editingOrigText = "";
        private readonly Bitmap _measureBmp = new Bitmap(4, 4);
        private Graphics _measureG;

        public int SelectedTextIndex { get { return _selTextIdx; } }
        public int SelectedSymbolIndex { get { return _selSymIdx; } }
        public int SelectedStrokeIndex { get { return _selStrokeIdx; } }
        public int SelectedWhiteoutIndex { get { return _selWhiteoutIdx; } }
        public int SelectedImageIndex { get { return _selImageIdx; } }
        public int SelectedCutIndex { get { return _selCutIdx; } }
        public bool HasSelectedCut { get { return _selCutIdx >= 0 && _state != null && _state.Cuts != null && _selCutIdx < _state.Cuts.Count; } }
        public bool IsInlineTextEditing { get { return _editingTextIdx >= 0 && _inlineTextBox != null && _inlineTextBox.Visible; } }
        public bool HasSelectedAnnotation { get { return _selTextIdx >= 0 || _selSymIdx >= 0 || _selStrokeIdx >= 0 || _selWhiteoutIdx >= 0 || _selImageIdx >= 0 || HasSelectedCut; } }
        public bool HasSelectedNudgeable { get { return _selImageIdx >= 0 || _selWhiteoutIdx >= 0 || _selTextIdx >= 0 || _selSymIdx >= 0; } }
        public bool HasPersistedAreaSelection { get { return _hasPersistedSel; } }

        private readonly Pen _selDashPen = new Pen(Color.FromArgb(37, 99, 235), 1.3f) { DashStyle = DashStyle.Dash, DashPattern = new float[] { 4f, 3f } };
        private readonly SolidBrush _selDelBrush = new SolidBrush(Color.FromArgb(220, 38, 38));
        private readonly SolidBrush _selHandleBrush = new SolidBrush(Color.White);
        private readonly Pen _selHandlePen = new Pen(Color.FromArgb(37, 99, 235), 1.5f);
        private readonly Pen _eraserRingPen = new Pen(Color.FromArgb(180, 100, 116, 139), 1.4f) { DashStyle = DashStyle.Dash };
        private readonly SolidBrush _eraserFillBrush = new SolidBrush(Color.FromArgb(32, 244, 143, 177));

        private readonly Pen _redPen = new Pen(Color.FromArgb(220, 38, 38), 2.2f);
        private readonly Pen _redActivePen = new Pen(Color.FromArgb(185, 28, 28), 3.4f);
        private readonly Pen _guidePen;
        private readonly SolidBrush _shadowBrush = new SolidBrush(Color.FromArgb(38, 15, 23, 42));
        private readonly SolidBrush _paperBrush = new SolidBrush(Color.White);
        private readonly SolidBrush _matteBrush = new SolidBrush(Color.FromArgb(241, 245, 249));
        private readonly SolidBrush _handleBrush = new SolidBrush(Color.FromArgb(220, 38, 38));
        private readonly SolidBrush _badgeBg = new SolidBrush(Color.FromArgb(225, 15, 23, 42));
        private readonly SolidBrush _pillBg = new SolidBrush(Color.FromArgb(242, 255, 255, 255));
        private readonly Pen _pillBorder = new Pen(Color.FromArgb(203, 213, 225), 1f);
        private readonly SolidBrush _pillHoverBlue = new SolidBrush(Color.FromArgb(219, 234, 254));
        private readonly SolidBrush _pillHoverRed = new SolidBrush(Color.FromArgb(254, 226, 226));
        private readonly SolidBrush _pillHoverGreen = new SolidBrush(Color.FromArgb(220, 252, 231));
        private readonly SolidBrush _rotBadgeBg = new SolidBrush(Color.FromArgb(239, 246, 255));
        private readonly SolidBrush _rotBadgeFg = new SolidBrush(Color.FromArgb(29, 78, 216));
        private readonly SolidBrush _delOverlay = new SolidBrush(Color.FromArgb(190, 254, 242, 242));
        private readonly HatchBrush _delHatch = new HatchBrush(HatchStyle.ForwardDiagonal, Color.FromArgb(65, 220, 38, 38), Color.Transparent);
        private readonly SolidBrush _delBannerBg = new SolidBrush(Color.FromArgb(230, 185, 28, 28));
        private readonly Pen _iconDarkPen = new Pen(Color.FromArgb(51, 65, 85), 1.6f);
        private readonly Pen _iconBluePen = new Pen(Color.FromArgb(29, 78, 216), 1.7f);
        private readonly Pen _iconRedPen = new Pen(Color.FromArgb(185, 28, 28), 1.55f);
        private readonly Pen _iconGreenPen = new Pen(Color.FromArgb(21, 128, 61), 1.7f);
        private readonly Pen _cropPen = new Pen(Color.FromArgb(220, 38, 38), 2.4f) { DashStyle = DashStyle.Dash, DashPattern = new float[] { 7f, 4f } };
        private readonly Pen _cropSubtlePen = new Pen(Color.FromArgb(160, 220, 38, 38), 1.4f) { DashStyle = DashStyle.Dash, DashPattern = new float[] { 5f, 4f } };
        private readonly SolidBrush _cropMaskBrush = new SolidBrush(Color.FromArgb(72, 15, 23, 42));
        private readonly SolidBrush _cropHandleFill = new SolidBrush(Color.FromArgb(220, 38, 38));
        private readonly Pen _cropHandleOutline = new Pen(Color.White, 1.8f);
        private readonly SolidBrush _tagBg = new SolidBrush(Color.FromArgb(200, 255, 255, 255));
        private readonly SolidBrush _tagText = new SolidBrush(Color.FromArgb(71, 85, 105));
        private readonly SolidBrush _tagA4Bg = new SolidBrush(Color.FromArgb(220, 220, 252, 231));
        private readonly SolidBrush _tagA4Text = new SolidBrush(Color.FromArgb(21, 128, 61));
        private readonly Pen _hintBackingPen = new Pen(Color.FromArgb(175, 255, 255, 255), 2.8f);
        private readonly Pen _hintPortraitPen = new Pen(Color.FromArgb(215, 37, 99, 235), 1.45f) { DashStyle = DashStyle.Dash, DashPattern = new float[] { 6f, 6f } };
        private readonly Pen _hintLandscapePen = new Pen(Color.FromArgb(215, 13, 148, 136), 1.45f) { DashStyle = DashStyle.Dash, DashPattern = new float[] { 6f, 6f }, DashOffset = 6f };
        private readonly SolidBrush _hintPortraitBg = new SolidBrush(Color.FromArgb(238, 219, 234, 254));
        private readonly SolidBrush _hintPortraitText = new SolidBrush(Color.FromArgb(29, 78, 216));
        private readonly Pen _hintPortraitBorder = new Pen(Color.FromArgb(190, 37, 99, 235), 1.0f);
        private readonly SolidBrush _hintLandscapeBg = new SolidBrush(Color.FromArgb(238, 204, 251, 241));
        private readonly SolidBrush _hintLandscapeText = new SolidBrush(Color.FromArgb(15, 118, 110));
        private readonly Pen _hintLandscapeBorder = new Pen(Color.FromArgb(190, 13, 148, 136), 1.0f);
        private readonly Font _badgeFont = new Font("Segoe UI", 8.25f, FontStyle.Bold);
        private readonly Font _tagFont = new Font("Segoe UI", 7.75f, FontStyle.Bold);
        private readonly Font _emptyTitleFont = new Font("Segoe UI", 14f, FontStyle.Bold);
        private readonly Font _emptySubFont = new Font("Segoe UI", 9.5f, FontStyle.Regular);
        private readonly SolidBrush _rotHoverBg = new SolidBrush(Color.FromArgb(37, 99, 235));
        private readonly Pen _rotIconWhitePen = new Pen(Color.White, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        private readonly Pen _rotIconBluePen = new Pen(Color.FromArgb(29, 78, 216), 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        private readonly SolidBrush _skelTextBrush = new SolidBrush(Color.FromArgb(148, 163, 184));
        private readonly Pen _skelBorderPen = new Pen(Color.FromArgb(226, 232, 240), 1.0f);

        public int ContentWidth { get { return _slots.Count == 0 ? 0 : _contentW; } }
        public int ContentHeight { get { return _slots.Count == 0 ? 0 : (int)Math.Min(int.MaxValue, _totalContentH); } }
        public long TotalContentHeight { get { return _totalContentH; } }

        public PdfSplitCanvas()
        {
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw,
                true);
            DoubleBuffered = true;
            AllowDrop = true;

            _imgCtxMenu = new ContextMenuStrip();
            var miCopy = new ToolStripMenuItem("Copy (Ctrl+C)"); miCopy.Click += (s, e) => { if (OnImageAction != null) OnImageAction("copy"); };
            var miCut = new ToolStripMenuItem("Cut (Ctrl+X)"); miCut.Click += (s, e) => { if (OnImageAction != null) OnImageAction("cut"); };
            var miDup = new ToolStripMenuItem("Duplicate (Ctrl+D)"); miDup.Click += (s, e) => { if (OnImageAction != null) OnImageAction("dup"); };
            var miRotL = new ToolStripMenuItem("Rotate −90° (CCW)"); miRotL.Click += (s, e) => { if (OnImageAction != null) OnImageAction("rot_ccw90"); };
            var miRotR = new ToolStripMenuItem("Rotate +90° (CW)"); miRotR.Click += (s, e) => { if (OnImageAction != null) OnImageAction("rot_cw90"); };
            var miRot0 = new ToolStripMenuItem("Reset Rotation (0°)"); miRot0.Click += (s, e) => { if (OnImageAction != null) OnImageAction("rot_reset"); };
            var miMovePg = new ToolStripMenuItem("Move to Page..."); miMovePg.Click += (s, e) => { if (OnImageAction != null) OnImageAction("move_page"); };
            var miCopyPg = new ToolStripMenuItem("Copy to Page..."); miCopyPg.Click += (s, e) => { if (OnImageAction != null) OnImageAction("copy_page"); };
            var miDel = new ToolStripMenuItem("Delete (Del)") { ForeColor = Color.FromArgb(185, 28, 28) };
            miDel.Click += (s, e) => DeleteSelectedAnnotation();
            _imgCtxMenu.Items.AddRange(new ToolStripItem[] { miCopy, miCut, miDup, new ToolStripSeparator(), miRotL, miRotR, miRot0, new ToolStripSeparator(), miMovePg, miCopyPg, new ToolStripSeparator(), miDel });

            _antsTimer = new System.Windows.Forms.Timer { Interval = 95 };
            _antsTimer.Tick += (s, e) =>
            {
                if (!_hasPersistedSel || !Visible) { _antsTimer.Stop(); return; }
                _antsOffset = (_antsOffset + 1.5f) % 10f;
                Invalidate();
            };

            _guidePen = new Pen(Color.FromArgb(120, 220, 38, 38), 1.4f);
            _guidePen.DashStyle = DashStyle.Dash;
            _guidePen.DashPattern = new float[] { 6f, 4f };
            _iconDarkPen.StartCap = LineCap.Round; _iconDarkPen.EndCap = LineCap.Round;
            _iconBluePen.StartCap = LineCap.Round; _iconBluePen.EndCap = LineCap.Round;
            _iconRedPen.StartCap = LineCap.Round; _iconRedPen.EndCap = LineCap.Round;
            _iconGreenPen.StartCap = LineCap.Round; _iconGreenPen.EndCap = LineCap.Round;

            _measureG = Graphics.FromImage(_measureBmp);
            _measureG.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

            _inlineTextBox = new TextBox
            {
                Multiline = true,
                AcceptsReturn = true,
                WordWrap = false,
                ScrollBars = ScrollBars.None,
                Visible = false,
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = Color.White,
                ForeColor = Color.FromArgb(15, 23, 42)
            };
            _inlineTextBox.TextChanged += (s, e) => AutoSizeInlineTextBox();
            _inlineTextBox.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Escape || (e.Control && e.KeyCode == Keys.Enter))
                {
                    e.SuppressKeyPress = true;
                    CommitActiveTextEdit();
                    Focus();
                }
            };
            _inlineTextBox.KeyUp += (s, e) => AutoSizeInlineTextBox();
            _inlineTextBox.LostFocus += (s, e) => CommitActiveTextEdit();
            Controls.Add(_inlineTextBox);
        }

        public void SetAnnotationTool(
            AnnotationTool tool,
            Color penColor, float penWidthPts,
            Color hiColor, float hiOpacity, float hiWidthPts,
            float eraserRadiusPts,
            string textFontFamily, float textFontSizePts, bool textBold, bool textItalic, bool textUnderline, Color textColor,
            Color tickColor, Color crossColor, float stampSizePts)
        {
            _tool = tool;
            _penColor = penColor;
            _penWidthPts = penWidthPts;
            _hiColor = hiColor;
            _hiOpacity = hiOpacity;
            _hiWidthPts = hiWidthPts;
            _eraserRadiusPts = eraserRadiusPts;
            _textFontFamily = textFontFamily;
            _textFontSizePts = textFontSizePts;
            _textBold = textBold;
            _textItalic = textItalic;
            _textUnderline = textUnderline;
            _textColor = textColor;
            _tickColor = tickColor;
            _crossColor = crossColor;
            _stampSizePts = stampSizePts;
            bool isNeutralOrSelect = (tool == AnnotationTool.SelectCut || tool == AnnotationTool.None);
            if (!isNeutralOrSelect && tool != AnnotationTool.Text)
            {
                if (_selTextIdx >= 0) { _selTextIdx = -1; }
            }
            if (!isNeutralOrSelect && tool != AnnotationTool.Tick && tool != AnnotationTool.Cross)
            {
                if (_selSymIdx >= 0) { _selSymIdx = -1; }
            }
            if (!isNeutralOrSelect && tool != AnnotationTool.Highlighter && tool != AnnotationTool.Pen && tool != AnnotationTool.Eraser)
            {
                if (_selStrokeIdx >= 0) { _selStrokeIdx = -1; }
            }
            if (!isNeutralOrSelect && tool != AnnotationTool.Eraser)
            {
                if (_selWhiteoutIdx >= 0) { _selWhiteoutIdx = -1; }
            }
            if (!isNeutralOrSelect && tool != AnnotationTool.SelectArea)
            {
                if (_selImageIdx >= 0) { _selImageIdx = -1; }
            }
            if (!isNeutralOrSelect && tool != AnnotationTool.SplitLine)
            {
                if (_selCutIdx >= 0) { _selCutIdx = -1; }
            }
            if (tool != AnnotationTool.SelectArea) { _selectingArea = false; _lassoPts.Clear(); ClearPersistedAreaSelection(); }
            Invalidate();
        }

        public void ClearPersistedAreaSelection()
        {
            if (!_hasPersistedSel) return;
            _hasPersistedSel = false;
            _persistedSelRect = RectangleF.Empty;
            _persistedSelNormPoly = null;
            if (_antsTimer != null) _antsTimer.Stop();
            Invalidate();
        }

        public void ClearSelection()
        {
            SetSingleSelection(-1, -1, -1, -1, -1);
            Invalidate();
        }

        private void SetSingleSelection(int textIdx, int symIdx, int strokeIdx, int whiteoutIdx, int imageIdx)
        {
            _selTextIdx = textIdx;
            _selSymIdx = symIdx;
            _selStrokeIdx = strokeIdx;
            _selWhiteoutIdx = whiteoutIdx;
            _selImageIdx = imageIdx;
            _selCutIdx = -1;
        }

        public void SelectCutIndex(int cutIdx)
        {
            if (_state != null && _state.Cuts != null && cutIdx >= 0 && cutIdx < _state.Cuts.Count)
            {
                SetSingleSelection(-1, -1, -1, -1, -1);
                _selCutIdx = cutIdx;
                Invalidate();
            }
            else
            {
                _selCutIdx = -1;
                Invalidate();
            }
        }

        public void NudgeSelectedCut(float dyPts)
        {
            if (!HasSelectedCut || _pdfH <= 4.0) return;
            int idx = _selCutIdx;
            double oldY = _state.Cuts[idx];
            double newY = Math.Max(1.0, Math.Min(_pdfH - 1.0, oldY + dyPts));
            if (Math.Abs(newY - oldY) < 0.05) return;
            if (OnMoveLineCommit != null) OnMoveLineCommit(idx, oldY, newY);
        }

        public void SetAreaOptions(AreaSelectShape shape, bool autoCut, ImageBlendMode blendMode, int blendTolerance, int featherPx)
        {
            _areaShape = shape;
            _areaAutoCut = autoCut;
            _imgBlendMode = blendMode;
            _imgBlendTolerance = blendTolerance;
            _imgFeatherPx = featherPx;
            Invalidate();
        }

        public void BeginImageEdit()
        {
            if (_selImageIdx >= 0 && _state.Annotations != null && _selImageIdx < _state.Annotations.Images.Count)
                _imgEditBeforeSnap = _state.Clone();
        }

        public void CommitImageEdit()
        {
            if (_imgEditBeforeSnap != null)
            {
                var before = _imgEditBeforeSnap;
                _imgEditBeforeSnap = null;
                if (OnAnnotationCommit != null) OnAnnotationCommit(before);
            }
        }

        public void ApplyBlendToSelectedImage(ImageBlendMode mode, int tolerance, int featherPx, bool pushUndoNow)
        {
            if (_selImageIdx < 0 || _state.Annotations == null || _selImageIdx >= _state.Annotations.Images.Count) return;
            PageEditState before = pushUndoNow ? _state.Clone() : null;
            var im = _state.Annotations.Images[_selImageIdx];
            im.BlendMode = mode;
            im.BlendTolerance = tolerance;
            im.FeatherPx = featherPx;
            if (mode == ImageBlendMode.BgMatch)
                im.TargetBgColor = SampleAutoBgBehindPdfRect(im.GetBoundsPts());
            im.InvalidateCache();
            if (pushUndoNow && before != null && OnAnnotationCommit != null) OnAnnotationCommit(before);
            Invalidate();
        }

        public void ApplySignatureStyleToSelectedImage(bool isSignature, bool recolorInk, Color inkColor, int inkDarkness, int inkThickness, bool pushUndoNow)
        {
            if (_selImageIdx < 0 || _state.Annotations == null || _selImageIdx >= _state.Annotations.Images.Count) return;
            PageEditState before = pushUndoNow ? _state.Clone() : null;
            var im = _state.Annotations.Images[_selImageIdx];
            im.IsSignature = isSignature;
            im.RecolorInk = isSignature && recolorInk;
            im.InkColor = inkColor;
            im.InkDarkness = Math.Max(-50, Math.Min(100, inkDarkness));
            im.InkThickness = Math.Max(-2, Math.Min(4, inkThickness));
            if (isSignature && im.RecolorInk && im.BlendMode == ImageBlendMode.Normal)
                im.BlendMode = ImageBlendMode.AutoKnockout;
            im.InvalidateCache();
            if (pushUndoNow && before != null && OnAnnotationCommit != null) OnAnnotationCommit(before);
            Invalidate();
        }

        public void ApplyRotationToSelectedImage(float deg, bool pushUndoNow)
        {
            if (_selImageIdx < 0 || _state.Annotations == null || _selImageIdx >= _state.Annotations.Images.Count) return;
            PageEditState before = pushUndoNow ? _state.Clone() : null;
            var im = _state.Annotations.Images[_selImageIdx];
            float n = ImageAnnotation.NormalizeAngleDeg(deg);
            if (Math.Abs(n) < 0.05f) n = 0f;
            if (Math.Abs(im.RotationDeg - n) < 0.01f) return;
            im.RotationDeg = n;
            if (pushUndoNow && before != null && OnAnnotationCommit != null) OnAnnotationCommit(before);
            Invalidate();
        }

        public ImageAnnotation GetSelectedImageClone()
        {
            if (_selImageIdx < 0 || _state.Annotations == null || _selImageIdx >= _state.Annotations.Images.Count) return null;
            return _state.Annotations.Images[_selImageIdx].Clone();
        }

        public void SelectImageIndex(int idx)
        {
            if (_state.Annotations != null && idx >= 0 && idx < _state.Annotations.Images.Count)
            {
                _selImageIdx = idx;
                _selTextIdx = -1;
                _selSymIdx = -1;
                _selStrokeIdx = -1;
                _selWhiteoutIdx = -1;
                Invalidate();
            }
        }

        public void InsertImageAnnotation(ImageAnnotation im)
        {
            if (im == null || _state.Annotations == null) return;
            var before = _state.Clone();
            _state.Annotations.Images.Add(im);
            _selImageIdx = _state.Annotations.Images.Count - 1;
            _selTextIdx = -1;
            _selSymIdx = -1;
            _selStrokeIdx = -1;
            _selWhiteoutIdx = -1;
            if (OnAnnotationCommit != null) OnAnnotationCommit(before);
            if (OnImageSelected != null) OnImageSelected(im);
            Invalidate();
        }

        public void NudgeSelectedAnnotation(float dxPts, float dyPts)
        {
            if (_state.Annotations == null) return;
            if (_selImageIdx >= 0 && _selImageIdx < _state.Annotations.Images.Count)
            {
                var before = _state.Clone();
                var im = _state.Annotations.Images[_selImageIdx];
                im.XPts = Math.Max(0f, Math.Min(Math.Max(0f, (float)_pdfW - im.WidthPts), im.XPts + dxPts));
                im.YPts = Math.Max(0f, Math.Min(Math.Max(0f, (float)_pdfH - im.HeightPts), im.YPts + dyPts));
                if (im.BlendMode == ImageBlendMode.BgMatch) im.TargetBgColor = SampleAutoBgBehindPdfRect(im.GetBoundsPts());
                if (OnAnnotationCommit != null) OnAnnotationCommit(before);
                Invalidate();
            }
            else if (_state.Annotations != null && _selWhiteoutIdx >= 0 && _selWhiteoutIdx < _state.Annotations.Whiteouts.Count)
            {
                var before = _state.Clone();
                var wo = _state.Annotations.Whiteouts[_selWhiteoutIdx];
                wo.XPts = Math.Max(0f, Math.Min(Math.Max(0f, (float)_pdfW - wo.WidthPts), wo.XPts + dxPts));
                wo.YPts = Math.Max(0f, Math.Min(Math.Max(0f, (float)_pdfH - wo.HeightPts), wo.YPts + dyPts));
                if (OnAnnotationCommit != null) OnAnnotationCommit(before);
                Invalidate();
            }
            else if (_selTextIdx >= 0 && _selTextIdx < _state.Annotations.Texts.Count)
            {
                var before = _state.Clone();
                var ta = _state.Annotations.Texts[_selTextIdx];
                ta.XPts = Math.Max(0f, Math.Min((float)_pdfW - 8f, ta.XPts + dxPts));
                ta.YPts = Math.Max(0f, Math.Min((float)_pdfH - 8f, ta.YPts + dyPts));
                if (OnAnnotationCommit != null) OnAnnotationCommit(before);
                Invalidate();
            }
            else if (_state.Annotations != null && _selSymIdx >= 0 && _selSymIdx < _state.Annotations.Symbols.Count)
            {
                var before = _state.Clone();
                var sy = _state.Annotations.Symbols[_selSymIdx];
                sy.XPts = Math.Max(4f, Math.Min((float)_pdfW - 4f, sy.XPts + dxPts));
                sy.YPts = Math.Max(4f, Math.Min((float)_pdfH - 4f, sy.YPts + dyPts));
                if (OnAnnotationCommit != null) OnAnnotationCommit(before);
                Invalidate();
            }
        }

        public PointF GetViewportCenterPdfPts()
        {
            var pr = GetPageRect();
            if (pr.IsEmpty) return new PointF((float)(_pdfW * 0.5), (float)(_pdfH * 0.5));
            Point viewCenter = new Point(ClientSize.Width / 2, ClientSize.Height / 2);
            return ScreenPointToPdfPtsClamped(viewCenter);
        }

        public PointF ScreenPointToPdfPtsClamped(Point pt)
        {
            var pr = GetPageRect();
            if (pr.IsEmpty) return new PointF(50f, 50f);
            PointF p = ScreenToPdfPt(pt, pr);
            p.X = Math.Max(2f, Math.Min(Math.Max(2f, (float)_pdfW - 2f), p.X));
            p.Y = Math.Max(2f, Math.Min(Math.Max(2f, (float)_pdfH - 2f), p.Y));
            return p;
        }

        public Color SampleAutoBgBehindPdfRect(RectangleF pdfRect)
        {
            var pr = GetPageRect();
            if (pr.IsEmpty) return Color.White;
            var srF = PdfRectToScreenRect(pdfRect, pr);
            var sr = Rectangle.FromLTRB(
                (int)Math.Floor(srF.Left) - 10, (int)Math.Floor(srF.Top) - 10,
                (int)Math.Ceiling(srF.Right) + 10, (int)Math.Ceiling(srF.Bottom) + 10);
            return SampleAutoBgAtScreenRect(sr, pr, true);
        }

        protected override void OnDragEnter(DragEventArgs e)
        {
            base.OnDragEnter(e);
            if (_source != null && e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files != null && files.Length > 0)
                {
                    bool allImg = true;
                    foreach (string f in files)
                    {
                        if (!PageGridCanvas.IsSupportedExternalFile(f) || f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                        { allImg = false; break; }
                    }
                    if (allImg)
                    {
                        e.Effect = DragDropEffects.Copy;
                        _extImgHover = true;
                        _extImgDropPt = PointToClient(new Point(e.X, e.Y));
                        Invalidate();
                        return;
                    }
                }
            }
            // Allow PDF drags to bubble to parent form
            if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effect = DragDropEffects.Copy;
                return;
            }
            e.Effect = DragDropEffects.None;
        }

        protected override void OnDragOver(DragEventArgs e)
        {
            base.OnDragOver(e);
            if (_extImgHover)
            {
                _extImgDropPt = PointToClient(new Point(e.X, e.Y));
                e.Effect = DragDropEffects.Copy;
                Invalidate();
            }
        }

        protected override void OnDragLeave(EventArgs e)
        {
            base.OnDragLeave(e);
            if (_extImgHover) { _extImgHover = false; Invalidate(); }
        }

        protected override void OnDragDrop(DragEventArgs e)
        {
            base.OnDragDrop(e);
            bool wasImg = _extImgHover;
            _extImgHover = false;
            Invalidate();

            if (e.Data == null || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0) return;

            if (wasImg && _source != null && OnExternalImagesDropped != null)
            {
                var imgs = new List<string>();
                foreach (string f in files)
                {
                    if (File.Exists(f) && PageGridCanvas.IsSupportedExternalFile(f) && !f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                        imgs.Add(f);
                }
                if (imgs.Count > 0)
                {
                    OnExternalImagesDropped(imgs.ToArray(), PointToClient(new Point(e.X, e.Y)));
                    return;
                }
            }
            // Forward PDF drags directly to parent MainForm Add-or-Open handler (no reflection!)
            if (imgsFallbackNeeded(files) && OnExternalPdfDropped != null)
            {
                OnExternalPdfDropped(files);
            }
        }

        private static bool imgsFallbackNeeded(string[] files)
        {
            foreach (string f in files)
                if (f != null && f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) && File.Exists(f)) return true;
            return false;
        }

        public void SetEraserOptions(EraserMode mode, EraserShape shape, bool autoBg, Color color, bool eyedropperActive)
        {
            _eraserMode = mode;
            _eraserShape = shape;
            _eraserAutoBg = autoBg;
            _eraserColor = color;
            _eyedropperActive = eyedropperActive;
            _lastAutoBgPt = new Point(-9999, -9999);
            if (autoBg) _liveAutoBgColor = SamplePageBackgroundColor();
            if (mode != EraserMode.Box && _tool == AnnotationTool.Eraser)
            {
                _drawingWhiteout = false;
                _activeWhiteout = null;
            }
            Invalidate();
        }

        public void ApplyColorToSelectedEraser(Color color, bool pushUndoNow)
        {
            if (_state.Annotations == null) return;
            if (_selWhiteoutIdx >= 0 && _selWhiteoutIdx < _state.Annotations.Whiteouts.Count)
            {
                PageEditState before = pushUndoNow ? _state.Clone() : null;
                _state.Annotations.Whiteouts[_selWhiteoutIdx].Color = color;
                if (pushUndoNow && before != null && OnAnnotationCommit != null) OnAnnotationCommit(before);
                Invalidate();
            }
            else if (_selStrokeIdx >= 0 && _selStrokeIdx < _state.Annotations.Strokes.Count && _state.Annotations.Strokes[_selStrokeIdx].IsEraser)
            {
                PageEditState before = pushUndoNow ? _state.Clone() : null;
                _state.Annotations.Strokes[_selStrokeIdx].Color = color;
                if (pushUndoNow && before != null && OnAnnotationCommit != null) OnAnnotationCommit(before);
                Invalidate();
            }
        }

        public Color SamplePageBackgroundColor()
        {
            if (_source == null || TileDrawer == null || _source.Tiles == null || _source.Tiles.Count == 0)
                return Color.White;
            try
            {
                // Pick the first visible tile (or tile 0) and compute dominant background color
                TileDef chosen = _source.Tiles[0];
                int midY = Math.Max(0, ScrollY + ClientSize.Height / 2);
                foreach (var t in _source.Tiles)
                {
                    if (midY >= t.TopPx && midY <= t.TopPx + t.HeightPx) { chosen = t; break; }
                }
                Color sampled = Color.White;
                TileDrawer(_pageIndex, chosen, _imgW, bmp =>
                {
                    if (bmp != null && bmp.Width > 4 && bmp.Height > 4)
                        sampled = AnnotationRenderer.SampleDominantBgColor(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height), Rectangle.Empty);
                });
                return sampled;
            }
            catch { return Color.White; }
        }

        private bool SamplePixelColorFromTiles(Point screenPt, Rectangle pr, out Color outColor)
        {
            outColor = Color.White;
            if (_source == null || TileDrawer == null || pr.IsEmpty) return false;
            int relX = screenPt.X - pr.Left;
            int relY = screenPt.Y - pr.Top;
            if (relX < 0 || relX >= _imgW || relY < 0 || relY >= _imgH) return false;

            bool got = false;
            Color found = Color.White;
            foreach (var t in _source.Tiles)
            {
                if (relY < t.TopPx || relY >= t.TopPx + t.HeightPx) continue;
                int localY = relY - t.TopPx;
                TileDef curT = t;
                TileDrawer(_pageIndex, curT, _imgW, bmp =>
                {
                    if (bmp == null || bmp.Width <= 0 || bmp.Height <= 0) return;
                    int bx = (bmp.Width == _imgW) ? relX : (int)Math.Floor(relX * (bmp.Width / (double)Math.Max(1, _imgW)));
                    int by = (bmp.Height == curT.HeightPx) ? localY : (int)Math.Floor(localY * (bmp.Height / (double)Math.Max(1, curT.HeightPx)));
                    bx = Math.Max(0, Math.Min(bmp.Width - 1, bx));
                    by = Math.Max(0, Math.Min(bmp.Height - 1, by));
                    try { found = Color.FromArgb(255, bmp.GetPixel(bx, by)); got = true; } catch { }
                });
                break;
            }
            if (got) outColor = found;
            return got;
        }

        private Color SampleAutoBgAtScreenRect(Rectangle screenRect, Rectangle pr, bool excludeInner)
        {
            if (_source == null || TileDrawer == null || pr.IsEmpty) return _eraserColor;
            Rectangle clamped = Rectangle.Intersect(pr, screenRect);
            if (clamped.Width <= 2 || clamped.Height <= 2) return _eraserColor;
            // Limit sample box size for instant 0ms response
            int w = Math.Min(360, clamped.Width);
            int h = Math.Min(360, clamped.Height);
            try
            {
                using (var patch = new Bitmap(w, h, PixelFormat.Format32bppPArgb))
                {
                    using (var pg = Graphics.FromImage(patch))
                    {
                        pg.Clear(Color.White);
                        pg.CompositingMode = CompositingMode.SourceCopy;
                        pg.InterpolationMode = InterpolationMode.NearestNeighbor;
                        foreach (var t in _source.Tiles)
                        {
                            int tTop = pr.Top + t.TopPx;
                            int tBot = tTop + t.HeightPx;
                            int dTop = Math.Max(clamped.Top, tTop);
                            int dBot = Math.Min(clamped.Bottom, tBot);
                            if (dBot <= dTop) continue;
                            TileDef curT = t;
                            TileDrawer(_pageIndex, curT, _imgW, bmp =>
                            {
                                if (bmp == null) return;
                                float scaleX = w / (float)Math.Max(1, clamped.Width);
                                float scaleY = h / (float)Math.Max(1, clamped.Height);
                                float srcScaleX = bmp.Width / (float)Math.Max(1, _imgW);
                                float srcScaleY = bmp.Height / (float)Math.Max(1, curT.HeightPx);
                                float sx0 = (clamped.Left - pr.Left) * srcScaleX;
                                float sy0 = (dTop - tTop) * srcScaleY;
                                float sw0 = clamped.Width * srcScaleX;
                                float sh0 = (dBot - dTop) * srcScaleY;
                                float dy0 = (dTop - clamped.Top) * scaleY;
                                float dh0 = (dBot - dTop) * scaleY;
                                try
                                {
                                    pg.DrawImage(bmp,
                                        new RectangleF(0, dy0, w, Math.Max(1f, dh0)),
                                        new RectangleF(sx0, sy0, Math.Max(1f, sw0), Math.Max(1f, sh0)),
                                        GraphicsUnit.Pixel);
                                }
                                catch { }
                            });
                        }
                    }
                    Rectangle excl = excludeInner && w > 24 && h > 24
                        ? new Rectangle(10, 10, w - 20, h - 20)
                        : Rectangle.Empty;
                    return AnnotationRenderer.SampleDominantBgColor(patch, new Rectangle(0, 0, w, h), excl);
                }
            }
            catch { return _eraserColor; }
        }

        private Color SampleAutoBgAroundPoint(Point screenPt, Rectangle pr, float diameterPts)
        {
            float scale = (float)(pr.Width / Math.Max(1.0, _pdfW));
            int padPx = Math.Max(18, Math.Min(72, (int)Math.Ceiling(diameterPts * scale * 0.9f) + 12));
            var r = new Rectangle(screenPt.X - padPx, screenPt.Y - padPx, padPx * 2, padPx * 2);
            return SampleAutoBgAtScreenRect(r, pr, false);
        }

        private bool IsEyedropperPreviewActive()
        {
            if (_tool != AnnotationTool.Eraser) return false;
            if (_eyedropperActive) return true;
            if (_eraserMode != EraserMode.Annot && (ModifierKeys & Keys.Alt) == Keys.Alt) return true;
            return false;
        }

        public void BeginStrokeStyleEdit()
        {
            if (_selStrokeIdx >= 0 && _state.Annotations != null && _selStrokeIdx < _state.Annotations.Strokes.Count)
                _strokeStyleBeforeSnap = _state.Clone();
        }

        public void ApplyStyleToSelectedStroke(Color color, float opacity, float widthPts, bool pushUndoNow)
        {
            if (_selStrokeIdx < 0 || _state.Annotations == null || _selStrokeIdx >= _state.Annotations.Strokes.Count) return;
            var st = _state.Annotations.Strokes[_selStrokeIdx];
            PageEditState before = pushUndoNow ? _state.Clone() : null;
            st.Color = color;
            st.Opacity = st.IsHighlighter ? Math.Max(0.08f, Math.Min(1.0f, opacity)) : 1.0f;
            st.WidthPts = Math.Max(0.5f, widthPts);
            if (pushUndoNow && before != null && OnAnnotationCommit != null)
                OnAnnotationCommit(before);
            Invalidate();
        }

        public void CommitStrokeStyleEdit()
        {
            if (_strokeStyleBeforeSnap != null)
            {
                var before = _strokeStyleBeforeSnap;
                _strokeStyleBeforeSnap = null;
                if (OnAnnotationCommit != null) OnAnnotationCommit(before);
            }
        }

        public void ApplyStyleToActiveText(string family, float sizePts, bool bold, bool italic, bool underline, Color color)
        {
            int idx = _editingTextIdx >= 0 ? _editingTextIdx : _selTextIdx;
            if (idx < 0 || _state.Annotations == null || idx >= _state.Annotations.Texts.Count) return;
            var ta = _state.Annotations.Texts[idx];
            if (_editingTextIdx < 0)
            {
                var before = _state.Clone();
                ta.FontFamily = family;
                ta.FontSizePts = sizePts;
                ta.Bold = bold;
                ta.Italic = italic;
                ta.Underline = underline;
                ta.Color = color;
                if (OnAnnotationCommit != null) OnAnnotationCommit(before);
            }
            else
            {
                ta.FontFamily = family;
                ta.FontSizePts = sizePts;
                ta.Bold = bold;
                ta.Italic = italic;
                ta.Underline = underline;
                ta.Color = color;
                UpdateInlineTextBoxAppearance(ta);
            }
            Invalidate();
        }

        public void ApplyStyleToSelectedSymbol(StampSymbolKind kind, Color color, float sizePts)
        {
            if (_selSymIdx < 0 || _state.Annotations == null || _selSymIdx >= _state.Annotations.Symbols.Count) return;
            var sym = _state.Annotations.Symbols[_selSymIdx];
            if (sym.Kind != kind) return;
            var before = _state.Clone();
            sym.Color = color;
            sym.SizePts = sizePts;
            if (OnAnnotationCommit != null) OnAnnotationCommit(before);
            Invalidate();
        }

        public void DeleteSelectedAnnotation()
        {
            CommitActiveTextEdit();
            if (_state.Annotations != null && _selTextIdx >= 0 && _selTextIdx < _state.Annotations.Texts.Count)
            {
                var before = _state.Clone();
                _state.Annotations.Texts.RemoveAt(_selTextIdx);
                _selTextIdx = -1;
                if (OnAnnotationCommit != null) OnAnnotationCommit(before);
                if (OnSelectedAnnotationChanged != null) OnSelectedAnnotationChanged(null, null);
                Invalidate();
            }
            else if (_state.Annotations != null && _selSymIdx >= 0 && _selSymIdx < _state.Annotations.Symbols.Count)
            {
                var before = _state.Clone();
                _state.Annotations.Symbols.RemoveAt(_selSymIdx);
                _selSymIdx = -1;
                if (OnAnnotationCommit != null) OnAnnotationCommit(before);
                if (OnSelectedAnnotationChanged != null) OnSelectedAnnotationChanged(null, null);
                Invalidate();
            }
            else if (_state.Annotations != null && _selStrokeIdx >= 0 && _selStrokeIdx < _state.Annotations.Strokes.Count)
            {
                var before = _state.Clone();
                _state.Annotations.Strokes.RemoveAt(_selStrokeIdx);
                _selStrokeIdx = -1;
                if (OnAnnotationCommit != null) OnAnnotationCommit(before);
                if (OnSelectedAnnotationChanged != null) OnSelectedAnnotationChanged(null, null);
                Invalidate();
            }
            else if (_state.Annotations != null && _selWhiteoutIdx >= 0 && _selWhiteoutIdx < _state.Annotations.Whiteouts.Count)
            {
                var before = _state.Clone();
                _state.Annotations.Whiteouts.RemoveAt(_selWhiteoutIdx);
                _selWhiteoutIdx = -1;
                if (OnAnnotationCommit != null) OnAnnotationCommit(before);
                if (OnWhiteoutSelected != null) OnWhiteoutSelected(null);
                Invalidate();
            }
            else if (_state.Annotations != null && _selImageIdx >= 0 && _selImageIdx < _state.Annotations.Images.Count)
            {
                var before = _state.Clone();
                _state.Annotations.Images[_selImageIdx].InvalidateCache();
                _state.Annotations.Images.RemoveAt(_selImageIdx);
                _selImageIdx = -1;
                if (OnAnnotationCommit != null) OnAnnotationCommit(before);
                if (OnImageSelected != null) OnImageSelected(null);
                Invalidate();
            }
            else if (HasSelectedCut && OnDeleteLine != null)
            {
                int idx = _selCutIdx;
                _selCutIdx = -1;
                _selCutDelRect = RectangleF.Empty;
                _hoverIndex = -1;
                OnDeleteLine(idx);
                Invalidate();
            }
        }

        private PointF ScreenToPdfPt(Point pt, Rectangle pr)
        {
            float sx = (float)(_pdfW / Math.Max(1.0, pr.Width));
            float sy = (float)(_pdfH / Math.Max(1.0, pr.Height));
            return new PointF((pt.X - pr.Left) * sx, (pt.Y - pr.Top) * sy);
        }

        private RectangleF PdfRectToScreenRect(RectangleF pdfR, Rectangle pr)
        {
            float sx = (float)(pr.Width / Math.Max(1.0, _pdfW));
            float sy = (float)(pr.Height / Math.Max(1.0, _pdfH));
            return new RectangleF(pr.Left + pdfR.X * sx, pr.Top + pdfR.Y * sy, pdfR.Width * sx, pdfR.Height * sy);
        }

        private void BeginInlineTextEdit(int textIdx)
        {
            if (_state.Annotations == null || textIdx < 0 || textIdx >= _state.Annotations.Texts.Count) return;
            var ta = _state.Annotations.Texts[textIdx];
            _editingTextIdx = textIdx;
            _editingOrigText = ta.Text ?? "";
            SetSingleSelection(textIdx, -1, -1, -1, -1);
            UpdateInlineTextBoxAppearance(ta);
            _inlineTextBox.Text = ta.Text ?? "";
            _inlineTextBox.Visible = true;
            AutoSizeInlineTextBox();
            _inlineTextBox.BringToFront();
            _inlineTextBox.Focus();
            _inlineTextBox.SelectionStart = _inlineTextBox.Text.Length;
            _inlineTextBox.ScrollToCaret();
            if (OnSelectedAnnotationChanged != null) OnSelectedAnnotationChanged(ta, null);
            Invalidate();
        }

        private void UpdateInlineTextBoxAppearance(TextAnnotation ta)
        {
            var pr = GetPageRect();
            if (pr.IsEmpty) return;
            float scale = (float)(pr.Width / Math.Max(1.0, _pdfW));
            Font newFont = ta.CreateFont(scale);
            Font prevOwned = _ownedInlineFont;
            _inlineTextBox.Font = newFont;
            _ownedInlineFont = newFont;
            try { _inlineFontHeight = Math.Max(12, newFont.Height); } catch { _inlineFontHeight = 20; }
            _inlineTextBox.ForeColor = ta.Color;
            int lx = (int)Math.Round(pr.Left + ta.XPts * scale) - 2;
            int ly = (int)Math.Round(pr.Top + ta.YPts * scale) - 2;
            _inlineTextBox.Location = new Point(lx, ly);
            AutoSizeInlineTextBox();
            if (prevOwned != null && prevOwned != newFont)
            {
                try { prevOwned.Dispose(); } catch { }
            }
        }

        private void AutoSizeInlineTextBox()
        {
            if (_inlineTextBox == null) return;
            Font f = _inlineTextBox.Font;
            if (f == null) return;

            string raw = _inlineTextBox.Text ?? "";
            // Normalize newlines & ALWAYS count trailing blank lines created by Enter!
            string[] lines = raw.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
            int lineCount = Math.Max(1, lines.Length);

            int lineH;
            try
            {
                Size refSz = TextRenderer.MeasureText("Ay|", f, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                lineH = Math.Max(_inlineFontHeight, Math.Max(f.Height, refSz.Height));
            }
            catch
            {
                lineH = Math.Max(14, _inlineFontHeight);
            }

            int maxLineW = 0;
            try
            {
                const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
                for (int i = 0; i < lines.Length; i++)
                {
                    string ln = lines[i];
                    if (ln.Length == 0) continue;
                    Size ls = TextRenderer.MeasureText(ln, f, new Size(int.MaxValue, int.MaxValue), flags);
                    if (ls.Width > maxLineW) maxLineW = ls.Width;
                }
            }
            catch
            {
                maxLineW = Math.Max(80, raw.Length * 8);
            }

            int minW = Math.Max(48, lineH * 2);
            // Extra right padding for caret + FixedSingle border; extra bottom padding so Enter lines never clip!
            int newW = Math.Max(minW, maxLineW + 24);
            int newH = Math.Max(lineH + 10, lineCount * lineH + 10);

            // Clamp safely so the box stays neatly inside the visible canvas
            if (ClientSize.Width > 80)
                newW = Math.Min(newW, Math.Max(minW, ClientSize.Width - Math.Max(0, _inlineTextBox.Left) - 8));
            if (ClientSize.Height > 80)
                newH = Math.Min(newH, Math.Max(lineH + 10, ClientSize.Height - Math.Max(0, _inlineTextBox.Top) - 8));

            if (_inlineTextBox.Width != newW || _inlineTextBox.Height != newH)
            {
                _inlineTextBox.Size = new Size(newW, newH);
                if (_inlineTextBox.Visible)
                {
                    try { _inlineTextBox.ScrollToCaret(); } catch { }
                }
            }
        }

        public void CommitActiveTextEdit()
        {
            if (_committingInlineText || _editingTextIdx < 0) return;
            _committingInlineText = true;
            try
            {
                int idx = _editingTextIdx;
                _editingTextIdx = -1;
                string newText = (_inlineTextBox.Text ?? "").TrimEnd('\r', '\n');
                _inlineTextBox.Visible = false;

                if (_state.Annotations != null && idx >= 0 && idx < _state.Annotations.Texts.Count)
                {
                    if (string.IsNullOrWhiteSpace(newText))
                    {
                        _state.Annotations.Texts.RemoveAt(idx);
                        _selTextIdx = -1;
                        if (OnSelectedAnnotationChanged != null) OnSelectedAnnotationChanged(null, null);
                    }
                    else
                    {
                        bool changed = !string.Equals(_editingOrigText, newText, StringComparison.Ordinal);
                        _state.Annotations.Texts[idx].Text = newText;
                        if (changed && _annotBeforeSnap != null && OnAnnotationCommit != null)
                            OnAnnotationCommit(_annotBeforeSnap);
                    }
                }
                _annotBeforeSnap = null;
                Invalidate();
            }
            finally
            {
                _committingInlineText = false;
            }
        }

        private int HitTestTextAnnotation(Point pt, Rectangle pr)
        {
            if (_state.Annotations == null || _state.Annotations.Texts.Count == 0 || _measureG == null) return -1;
            for (int i = _state.Annotations.Texts.Count - 1; i >= 0; i--)
            {
                if (i == _editingTextIdx) continue;
                var sr = PdfRectToScreenRect(_state.Annotations.Texts[i].MeasureBoundsPts(_measureG), pr);
                sr.Inflate(5, 4);
                if (sr.Contains(pt.X, pt.Y)) return i;
            }
            return -1;
        }

        private int HitTestStrokeAnnotation(Point pt, Rectangle pr, bool onlyHighlighter, bool onlyPen)
        {
            if (_state.Annotations == null || _state.Annotations.Strokes.Count == 0) return -1;
            PointF pdfPt = ScreenToPdfPt(pt, pr);
            for (int i = _state.Annotations.Strokes.Count - 1; i >= 0; i--)
            {
                var st = _state.Annotations.Strokes[i];
                if (onlyHighlighter && !st.IsHighlighter) continue;
                if (onlyPen && st.IsHighlighter) continue;
                if (st.HitTest(pdfPt.X, pdfPt.Y, st.IsHighlighter ? 3f : 5f)) return i;
            }
            return -1;
        }

        private int HitTestSymbolAnnotation(Point pt, Rectangle pr)
        {
            if (_state.Annotations == null || _state.Annotations.Symbols.Count == 0) return -1;
            for (int i = _state.Annotations.Symbols.Count - 1; i >= 0; i--)
            {
                var sr = PdfRectToScreenRect(_state.Annotations.Symbols[i].GetBoundsPts(), pr);
                sr.Inflate(6, 6);
                if (sr.Contains(pt.X, pt.Y)) return i;
            }
            return -1;
        }

        private int HitTestImageAnnotation(Point pt, Rectangle pr)
        {
            if (_state.Annotations == null || _state.Annotations.Images == null || _state.Annotations.Images.Count == 0 || pr.IsEmpty) return -1;
            PointF pdfPt = ScreenToPdfPt(pt, pr);
            float avgScale = (float)(pr.Width / Math.Max(1.0, _pdfW));
            float padPts = avgScale > 0.05f ? (2.5f / avgScale) : 2f;
            for (int i = _state.Annotations.Images.Count - 1; i >= 0; i--)
            {
                if (_state.Annotations.Images[i].HitTestExpanded(pdfPt.X, pdfPt.Y, padPts))
                    return i;
            }
            return -1;
        }

        private int HitTestImageCorner(Point pt)
        {
            if (_selImageIdx < 0) return -1;
            for (int i = 0; i < 4; i++)
            {
                float dx = pt.X - _selImgCornerPts[i].X;
                float dy = pt.Y - _selImgCornerPts[i].Y;
                if (dx * dx + dy * dy <= 100f) return i;
            }
            return -1;
        }

        private bool HitTestImageRotateHandle(Point pt)
        {
            if (_selImageIdx < 0 || _rotHandleCenterPt.IsEmpty) return false;
            float dx = pt.X - _rotHandleCenterPt.X;
            float dy = pt.Y - _rotHandleCenterPt.Y;
            return (dx * dx + dy * dy) <= 169f; // 13px generous ergonomic grab radius
        }

        private int HitTestWhiteoutAnnotation(Point pt, Rectangle pr)
        {
            if (_state.Annotations == null || _state.Annotations.Whiteouts.Count == 0) return -1;
            for (int i = _state.Annotations.Whiteouts.Count - 1; i >= 0; i--)
            {
                var sr = PdfRectToScreenRect(_state.Annotations.Whiteouts[i].GetBoundsPts(), pr);
                sr.Inflate(3, 3);
                if (sr.Contains(pt.X, pt.Y)) return i;
            }
            return -1;
        }

        private int HitTestWhiteoutCorner(Point pt)
        {
            if (_selWhiteoutIdx < 0) return -1;
            for (int i = 0; i < 4; i++)
            {
                if (!_selWoCorners[i].IsEmpty && _selWoCorners[i].Contains(pt.X, pt.Y))
                    return i;
            }
            return -1;
        }

        private bool EraseAtPoint(PointF pdfPt)
        {
            if (_state.Annotations == null) return false;
            float hitRad = Math.Max(6f, _eraserRadiusPts * 0.7f);
            bool hitAny = false;
            bool clearedImg = false;
            bool clearedWo = false;
            bool clearedOther = false;
            for (int i = _state.Annotations.Strokes.Count - 1; i >= 0; i--)
            {
                if (_state.Annotations.Strokes[i].HitTest(pdfPt.X, pdfPt.Y, hitRad))
                {
                    _state.Annotations.Strokes.RemoveAt(i);
                    if (_selStrokeIdx == i) { _selStrokeIdx = -1; clearedOther = true; }
                    else if (_selStrokeIdx > i) _selStrokeIdx--;
                    hitAny = true;
                }
            }
            for (int i = _state.Annotations.Symbols.Count - 1; i >= 0; i--)
            {
                var br = _state.Annotations.Symbols[i].GetBoundsPts();
                br.Inflate(hitRad * 0.5f, hitRad * 0.5f);
                if (br.Contains(pdfPt))
                {
                    _state.Annotations.Symbols.RemoveAt(i);
                    if (_selSymIdx == i) { _selSymIdx = -1; clearedOther = true; }
                    else if (_selSymIdx > i) _selSymIdx--;
                    hitAny = true;
                }
            }
            if (!hitAny && _state.Annotations.Images != null)
            {
                for (int i = _state.Annotations.Images.Count - 1; i >= 0; i--)
                {
                    if (_state.Annotations.Images[i].HitTestExpanded(pdfPt.X, pdfPt.Y, hitRad * 0.2f))
                    {
                        _state.Annotations.Images[i].Dispose();
                        _state.Annotations.Images.RemoveAt(i);
                        if (_selImageIdx == i) { _selImageIdx = -1; clearedImg = true; }
                        else if (_selImageIdx > i) _selImageIdx--;
                        hitAny = true;
                        break;
                    }
                }
            }
            if (!hitAny)
            {
                for (int i = _state.Annotations.Whiteouts.Count - 1; i >= 0; i--)
                {
                    var wr = _state.Annotations.Whiteouts[i].GetBoundsPts();
                    wr.Inflate(hitRad * 0.3f, hitRad * 0.3f);
                    if (wr.Contains(pdfPt))
                    {
                        _state.Annotations.Whiteouts.RemoveAt(i);
                        if (_selWhiteoutIdx == i) { _selWhiteoutIdx = -1; clearedWo = true; }
                        else if (_selWhiteoutIdx > i) _selWhiteoutIdx--;
                        hitAny = true;
                        break;
                    }
                }
            }
            if (!hitAny && _measureG != null)
            {
                for (int i = _state.Annotations.Texts.Count - 1; i >= 0; i--)
                {
                    var tr = _state.Annotations.Texts[i].MeasureBoundsPts(_measureG);
                    tr.Inflate(hitRad * 0.3f, hitRad * 0.3f);
                    if (tr.Contains(pdfPt))
                    {
                        _state.Annotations.Texts.RemoveAt(i);
                        if (_selTextIdx == i) { _selTextIdx = -1; clearedOther = true; }
                        else if (_selTextIdx > i) _selTextIdx--;
                        hitAny = true;
                        break;
                    }
                }
            }
            if (clearedImg && OnImageSelected != null) OnImageSelected(null);
            if (clearedWo && OnWhiteoutSelected != null) OnWhiteoutSelected(null);
            if (clearedOther && OnSelectedAnnotationChanged != null) OnSelectedAnnotationChanged(null, null);
            return hitAny;
        }

        public void SetDocumentLayout(List<PageLayoutSlot> slots, int contentW, long totalContentH, int activeEditPage)
        {
            CommitActiveTextEdit();
            _slots = slots ?? new List<PageLayoutSlot>();
            _contentW = contentW;
            _totalContentH = totalContentH;
            _hoverBtnPage = -1;
            _hoverBtnSlice = -1;
            _hoverBtnKind = SliceBtnKind.None;
            _hoverPageIndex = -1;
            _hoverIndex = -1;
            _dragIndex = -1;
            _rotHandleCenterPt = PointF.Empty;
            _hoverRotHandle = false;
            _rotatingImage = false;
            _draggingImage = false;
            _resizingImgCorner = -1;
            if (_slots.Count == 0)
            {
                _pageIndex = -1;
                _source = null;
                _pdfW = 0; _pdfH = 0; _imgW = 0; _imgH = 0;
                _state = new PageEditState();
                ClearSelection();
                ClearPersistedAreaSelection();
                Cursor = Cursors.Default;
                Invalidate();
                return;
            }
            int idx = Math.Max(0, Math.Min(_slots.Count - 1, activeEditPage));
            SyncEditSlotFields(idx, true);
            Invalidate();
        }

        public void UpdateDocumentLayoutMetrics(int contentW, long totalContentH)
        {
            _contentW = contentW;
            _totalContentH = totalContentH;
            if (_pageIndex >= 0 && _pageIndex < _slots.Count)
            {
                var sl = _slots[_pageIndex];
                _source = sl.Source;
                _imgW = sl.WidthPx;
                _imgH = sl.HeightPx;
            }
            Invalidate();
        }

        private void SyncEditSlotFields(int pageIdx, bool clearSel)
        {
            if (pageIdx < 0 || pageIdx >= _slots.Count) return;
            var sl = _slots[pageIdx];
            _pageIndex = pageIdx;
            _source = sl.Source;
            _pdfW = sl.PdfW;
            _pdfH = sl.PdfH;
            _imgW = sl.WidthPx;
            _imgH = sl.HeightPx;
            _state = StateProvider != null ? (StateProvider(pageIdx) ?? new PageEditState()) : new PageEditState();
            _state.EnsureSync();
            if (clearSel)
            {
                _selTextIdx = -1;
                _selSymIdx = -1;
                _selStrokeIdx = -1;
                _selWhiteoutIdx = -1;
                _selImageIdx = -1;
                _selCutIdx = -1;
                _selCutDelRect = RectangleF.Empty;
                _rotHandleCenterPt = PointF.Empty;
                for (int ci = 0; ci < 4; ci++) { _selWoCorners[ci] = RectangleF.Empty; _selImgCorners[ci] = RectangleF.Empty; _selImgCornerPts[ci] = PointF.Empty; }
                _hoverRotHandle = false;
                _selectingArea = false;
                _lassoPts.Clear();
                ClearPersistedAreaSelection();
                _activeStroke = null;
                _activeWhiteout = null;
                _drawingWhiteout = false;
                _lastAutoBgPt = new Point(-9999, -9999);
            }
        }

        public void SwitchEditPage(int pageIdx)
        {
            if (pageIdx < 0 || pageIdx >= _slots.Count) return;
            if (_pageIndex == pageIdx)
            {
                var sl = _slots[pageIdx];
                _source = sl.Source;
                _imgW = sl.WidthPx;
                _imgH = sl.HeightPx;
                if (StateProvider != null)
                {
                    _state = StateProvider(pageIdx) ?? new PageEditState();
                    _state.EnsureSync();
                }
                return;
            }
            CommitActiveTextEdit();
            SyncEditSlotFields(pageIdx, true);
            if (OnSelectedAnnotationChanged != null) OnSelectedAnnotationChanged(null, null);
            Invalidate();
        }

        public void RefreshEditState(PageEditState state)
        {
            UpdateState(state);
        }

        public PageLayoutSlot GetSlot(int pageIdx)
        {
            if (pageIdx < 0 || pageIdx >= _slots.Count) return null;
            return _slots[pageIdx];
        }

        private void FindVisibleSlotRange(out int first, out int last)
        {
            first = -1; last = -1;
            int n = _slots.Count;
            if (n == 0) return;
            long viewTop = ScrollYLong - 12;
            long viewBot = ScrollYLong + Math.Max(1, ClientSize.Height) + 12;
            int lo = 0, hi = n - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (_slots[mid].BottomPx < viewTop) lo = mid + 1;
                else hi = mid - 1;
            }
            first = lo;
            if (first >= n) { first = -1; last = -1; return; }
            last = first;
            while (last + 1 < n && _slots[last + 1].TopPx <= viewBot) last++;
            if (_slots[first].TopPx > viewBot) { first = -1; last = -1; }
        }

        public int GetPageIndexAtScreenPt(Point pt)
        {
            int first, last;
            FindVisibleSlotRange(out first, out last);
            if (first < 0) return _pageIndex;
            int best = -1;
            int bestDist = int.MaxValue;
            for (int i = first; i <= last; i++)
            {
                var sl = _slots[i];
                var pr = GetPageRectForSlot(sl);
                if (pt.Y >= pr.Top - 7 && pt.Y <= pr.Bottom + 7)
                    return sl.PageIndex;
                int dist = pt.Y < pr.Top ? (pr.Top - pt.Y) : (pt.Y - pr.Bottom);
                if (dist < bestDist) { bestDist = dist; best = sl.PageIndex; }
            }
            return best >= 0 ? best : _pageIndex;
        }

        private Rectangle GetPageRectForSlot(PageLayoutSlot sl)
        {
            if (sl == null) return Rectangle.Empty;
            int vw = Math.Max(1, ClientSize.Width);
            int maxSX = Math.Max(0, _contentW - vw);
            if (ScrollX < 0) ScrollX = 0; else if (ScrollX > maxSX) ScrollX = maxSX;
            int x = sl.WidthPx + 48 < vw
                ? (vw - sl.WidthPx) / 2
                : Math.Max(0, (_contentW - sl.WidthPx) / 2) - ScrollX;
            int y;
            if (_totalContentH < ClientSize.Height)
            {
                long topOff = (ClientSize.Height - _totalContentH) / 2;
                y = (int)(topOff + sl.TopPx);
            }
            else
            {
                y = (int)(sl.TopPx - ScrollYLong);
            }
            return new Rectangle(x, y, sl.WidthPx, sl.HeightPx);
        }

        private PageEditState GetStateForPage(int pageIdx)
        {
            if (pageIdx == _pageIndex && _state != null) { _state.EnsureSync(); return _state; }
            var st = StateProvider != null ? (StateProvider(pageIdx) ?? new PageEditState()) : new PageEditState();
            st.EnsureSync();
            return st;
        }

        public void SetPageState(PageRenderSource src, int pageIndex, double pdfW, double pdfH, int imgW, int imgH, PageEditState state)
        {
            var single = new List<PageLayoutSlot>();
            if (src != null)
            {
                single.Add(new PageLayoutSlot
                {
                    PageIndex = pageIndex,
                    PdfW = pdfW,
                    PdfH = pdfH,
                    WidthPx = imgW,
                    HeightPx = imgH,
                    TopPx = 16,
                    Source = src
                });
            }
            SetDocumentLayout(single, imgW + PAD * 2, imgH + 36, 0);
            if (state != null) { _state = state; _state.EnsureSync(); }
        }

        public void UpdateGeometry(int imgW, int imgH)
        {
            _imgW = imgW;
            _imgH = imgH;
            Invalidate();
        }

        public void UpdateState(PageEditState state)
        {
            _state = state ?? new PageEditState();
            _state.EnsureSync();
            if (_hoverIndex >= _state.Cuts.Count) _hoverIndex = -1;
            if (_dragIndex >= _state.Cuts.Count) _dragIndex = -1;
            if (_selCutIdx >= _state.Cuts.Count) _selCutIdx = -1;
            if (_state.Annotations == null)
            {
                SetSingleSelection(-1, -1, -1, -1, -1);
                _editingTextIdx = -1;
                if (_inlineTextBox != null) _inlineTextBox.Visible = false;
            }
            else
            {
                if (_selTextIdx >= _state.Annotations.Texts.Count) _selTextIdx = -1;
                if (_editingTextIdx >= _state.Annotations.Texts.Count) { _editingTextIdx = -1; if (_inlineTextBox != null) _inlineTextBox.Visible = false; }
                if (_selSymIdx >= _state.Annotations.Symbols.Count) _selSymIdx = -1;
                if (_selStrokeIdx >= _state.Annotations.Strokes.Count) _selStrokeIdx = -1;
                if (_selWhiteoutIdx >= _state.Annotations.Whiteouts.Count) _selWhiteoutIdx = -1;
                if (_selImageIdx >= _state.Annotations.Images.Count) _selImageIdx = -1;
            }
            Invalidate();
        }

        public void SetCropMode(bool enabled, bool applyAll)
        {
            _cropMode = enabled;
            CropAll = applyAll;
            _cropDragSlice = -1;
            _cropDragHandle = CropHandle.None;
            _cropHoverSlice = -1;
            _cropHoverHandle = CropHandle.None;
            _hoverOnPage = false;
            Cursor = Cursors.Default;
            Invalidate();
        }

        public void SetSplitHints(bool showPortrait, bool showLandscape)
        {
            _showA4PortraitHints = showPortrait;
            _showA4LandscapeHints = showLandscape;
            Invalidate();
        }

        private static List<double> BuildSortedBoundsFor(PageEditState state, double pdfH)
        {
            var bounds = new List<double>();
            bounds.Add(0.0);
            if (state != null && state.Cuts != null && state.Cuts.Count > 0)
            {
                var copy = new List<double>(state.Cuts);
                copy.Sort();
                bounds.AddRange(copy);
            }
            bounds.Add(pdfH);
            return bounds;
        }

        private static double GetEffectiveSliceWidthPts(double pdfW, CropInsets cr)
        {
            double effW = pdfW - cr.Left - cr.Right;
            return effW >= 10.0 ? effW : pdfW;
        }

        public static void SummarizeA4Hints(
            double pdfW, double pdfH, PageEditState state,
            out int portraitCount, out double portraitStepMm, out bool portraitExactA4,
            out int landscapeCount, out double landscapeStepMm, out bool landscapeExactA4)
        {
            portraitCount = 0;
            landscapeCount = 0;
            CropInsets baseCrop = new CropInsets();
            if (state != null && state.SliceCrops != null && state.SliceCrops.Count > 0)
            {
                int refIdx = 0;
                if (state.SliceDeleted != null)
                {
                    for (int i = 0; i < state.SliceCrops.Count; i++)
                    {
                        if (i >= state.SliceDeleted.Count || !state.SliceDeleted[i]) { refIdx = i; break; }
                    }
                }
                baseCrop = state.SliceCrops[refIdx];
            }
            double baseEffW = GetEffectiveSliceWidthPts(pdfW, baseCrop);
            portraitStepMm = baseEffW * A4_PORTRAIT_RATIO * PT_TO_MM;
            landscapeStepMm = baseEffW * A4_LANDSCAPE_RATIO * PT_TO_MM;
            double baseEffWMm = baseEffW * PT_TO_MM;
            portraitExactA4 = Math.Abs(baseEffWMm - A4_SHORT_MM) <= 1.0;
            landscapeExactA4 = Math.Abs(baseEffWMm - A4_LONG_MM) <= 1.0;

            if (pdfW <= 0 || pdfH <= 0) return;
            var bounds = BuildSortedBoundsFor(state, pdfH);
            for (int s = 0; s < bounds.Count - 1; s++)
            {
                if (state != null && state.SliceDeleted != null && s < state.SliceDeleted.Count && state.SliceDeleted[s]) continue;
                CropInsets cr = (state != null && state.SliceCrops != null && s < state.SliceCrops.Count) ? state.SliceCrops[s] : new CropInsets();
                double effW = GetEffectiveSliceWidthPts(pdfW, cr);
                double startY = bounds[s] + cr.Top;
                double endY = bounds[s + 1] - cr.Bottom;
                double sliceH = endY - startY;
                if (sliceH <= 1.0) continue;

                double stepP = effW * A4_PORTRAIT_RATIO;
                if (stepP >= 10.0)
                {
                    int nP = (int)Math.Floor((sliceH - 1.0) / stepP);
                    if (nP > 0) portraitCount += Math.Min(MAX_A4_HINTS_PER_SLICE, nP);
                }
                double stepL = effW * A4_LANDSCAPE_RATIO;
                if (stepL >= 10.0)
                {
                    int nL = (int)Math.Floor((sliceH - 1.0) / stepL);
                    if (nL > 0) landscapeCount += Math.Min(MAX_A4_HINTS_PER_SLICE, nL);
                }
            }
        }

        private void DrawA4SplitHints(Graphics g, PageLayoutSlot sl, PageEditState st, Rectangle pr, List<double> bounds, int visLeft, int visTop, int visRight, int visBottom)
        {
            if ((!_showA4PortraitHints && !_showA4LandscapeHints) || sl.PdfW <= 0 || sl.PdfH <= 0) return;
            if (visRight <= visLeft || visBottom <= visTop) return;

            double sx = pr.Width / Math.Max(1.0, sl.PdfW);
            double sy = pr.Height / Math.Max(1.0, sl.PdfH);
            int sliceCount = bounds.Count - 1;
            int totalPortrait = 0;
            int totalLandscape = 0;

            for (int s = 0; s < sliceCount; s++)
            {
                if (s < st.SliceDeleted.Count && st.SliceDeleted[s]) continue;
                CropInsets cr = (s < st.SliceCrops.Count) ? st.SliceCrops[s] : new CropInsets();
                double effW = GetEffectiveSliceWidthPts(sl.PdfW, cr);
                double startY = bounds[s] + cr.Top;
                double endY = bounds[s + 1] - cr.Bottom;
                double sliceH = endY - startY;
                if (sliceH <= 1.0) continue;

                float x0 = (float)(pr.Left + cr.Left * sx);
                float x1 = (float)(pr.Right - cr.Right * sx);
                if (x1 <= x0 + 8f) { x0 = pr.Left; x1 = pr.Right; }
                float drawL = Math.Max(visLeft, x0);
                float drawR = Math.Min(visRight, x1);
                if (drawR <= drawL) continue;

                float sBot = (float)(pr.Top + bounds[s + 1] * sy);
                bool hasBottomPill = (s < sliceCount - 1);
                bool isRelativeOrigin = (s > 0 || cr.Top > 0.5);
                string relPrefix = isRelativeOrigin ? "+" : "";

                if (_showA4PortraitHints)
                {
                    double stepP = effW * A4_PORTRAIT_RATIO;
                    if (stepP >= 10.0)
                    {
                        double stepMm = stepP * PT_TO_MM;
                        for (int k = 1; k <= MAX_A4_HINTS_PER_SLICE; k++)
                        {
                            double hy = startY + k * stepP;
                            if (hy >= endY - 1.0) break;
                            totalPortrait++;

                            float ly = (float)(pr.Top + hy * sy);
                            if (ly < -28f || ly > ClientSize.Height + 28f) continue;

                            g.DrawLine(_hintBackingPen, drawL, ly, drawR, ly);
                            g.DrawLine(_hintPortraitPen, drawL, ly, drawR, ly);

                            string label = string.Format(CultureInfo.InvariantCulture, "A4-P ×{0}  •  {1}{2:0.0} mm", k, relPrefix, k * stepMm);
                            var sz = g.MeasureString(label, _tagFont);
                            float pillW = sz.Width + 10f;
                            float pillH = sz.Height + 3f;
                            float py = ly - pillH - 2f;
                            if (py < Math.Max(4f, visTop + 2f)) py = ly + 2f;
                            DrawHintPill(g, drawL + 8f, py, pillW, pillH, label, _hintPortraitBg, _hintPortraitText, _hintPortraitBorder);
                        }
                    }
                }

                if (_showA4LandscapeHints)
                {
                    double stepL = effW * A4_LANDSCAPE_RATIO;
                    if (stepL >= 10.0)
                    {
                        double stepMm = stepL * PT_TO_MM;
                        for (int k = 1; k <= MAX_A4_HINTS_PER_SLICE; k++)
                        {
                            double hy = startY + k * stepL;
                            if (hy >= endY - 1.0) break;
                            totalLandscape++;

                            float ly = (float)(pr.Top + hy * sy);
                            if (ly < -28f || ly > ClientSize.Height + 28f) continue;

                            if (!_showA4PortraitHints || !IsNearPortraitHint(hy, startY, endY, effW * A4_PORTRAIT_RATIO))
                                g.DrawLine(_hintBackingPen, drawL, ly, drawR, ly);
                            g.DrawLine(_hintLandscapePen, drawL, ly, drawR, ly);

                            string label = string.Format(CultureInfo.InvariantCulture, "A4-L ×{0}  •  {1}{2:0.0} mm", k, relPrefix, k * stepMm);
                            var sz = g.MeasureString(label, _tagFont);
                            float pillW = sz.Width + 10f;
                            float pillH = sz.Height + 3f;
                            float py = ly - pillH - 2f;
                            if (py < Math.Max(4f, visTop + 2f)) py = ly + 2f;

                            float px = drawR - pillW - 10f;
                            if (hasBottomPill && ly > sBot - 52f && ly < sBot - 2f)
                            {
                                float shiftedX = drawR - 205f - pillW;
                                if (shiftedX >= drawL + 8f) px = shiftedX;
                                else py = Math.Max(visTop + 2f, sBot - 48f - pillH);
                            }
                            if (px < drawL + 8f) px = drawL + 8f;
                            DrawHintPill(g, px, py, pillW, pillH, label, _hintLandscapeBg, _hintLandscapeText, _hintLandscapeBorder);
                        }
                    }
                }
            }

            // Instant visual confirmation when an enabled hint mode has 0 interior cuts (page already fits within 1× A4!)
            float infoY = Math.Max(6f, visTop + 6f);
            if (_showA4PortraitHints && totalPortrait == 0 && (!_showA4LandscapeHints || totalLandscape == 0))
            {
                string msg = _showA4LandscapeHints
                    ? "Fits 1× A4 Portrait & 1× A4 Landscape"
                    : "Fits 1× A4 Portrait  (No split needed)";
                var sz = g.MeasureString(msg, _tagFont);
                float pw = sz.Width + 12f;
                float px = visLeft + (visRight - visLeft - pw) * 0.5f;
                if (px > visLeft + 75f && px + pw < visRight - 190f)
                    DrawHintPill(g, px, infoY, pw, sz.Height + 4f, msg, _hintPortraitBg, _hintPortraitText, _hintPortraitBorder);
            }
            else if (_showA4LandscapeHints && totalLandscape == 0)
            {
                string msg = "Fits 1× A4 Landscape  (No split needed)";
                var sz = g.MeasureString(msg, _tagFont);
                float pw = sz.Width + 12f;
                float px = visLeft + (visRight - visLeft - pw) * 0.5f;
                if (px > visLeft + 75f && px + pw < visRight - 190f)
                    DrawHintPill(g, px, infoY, pw, sz.Height + 4f, msg, _hintLandscapeBg, _hintLandscapeText, _hintLandscapeBorder);
            }
        }

        private static bool IsNearPortraitHint(double hy, double startY, double endY, double stepP)
        {
            if (stepP < 10.0) return false;
            double rel = hy - startY;
            if (rel <= 0) return false;
            double k = Math.Round(rel / stepP);
            if (k < 1) return false;
            double py = startY + k * stepP;
            if (py >= endY - 1.0) return false;
            return Math.Abs(hy - py) < 2.0;
        }

        private void DrawHintPill(Graphics g, float x, float y, float w, float h, string text, Brush bg, Brush fg, Pen border)
        {
            var r = new RectangleF(x, y, w, h);
            using (var path = RoundRect(r, 4f))
            {
                g.FillPath(bg, path);
                g.DrawPath(border, path);
            }
            g.DrawString(text, _tagFont, fg, x + 5f, y + 1.5f);
        }

        private RectangleF GetSliceCropScreenRect(int s, PageEditState st, double pdfW, double pdfH, Rectangle pr, List<double> bounds)
        {
            double sy0 = bounds[s];
            double sy1 = bounds[s + 1];
            CropInsets cr = (s < st.SliceCrops.Count) ? st.SliceCrops[s] : new CropInsets();
            float sx = pr.Width / (float)Math.Max(1.0, pdfW);
            float sy = pr.Height / (float)Math.Max(1.0, pdfH);
            float x0 = pr.Left + (float)cr.Left * sx;
            float x1 = pr.Right - (float)cr.Right * sx;
            float y0 = pr.Top + (float)(sy0 + cr.Top) * sy;
            float y1 = pr.Top + (float)(sy1 - cr.Bottom) * sy;
            if (x1 < x0 + 8) x1 = x0 + 8;
            if (y1 < y0 + 8) y1 = y0 + 8;
            return new RectangleF(x0, y0, x1 - x0, y1 - y0);
        }

        private void HitTestCropHandle(Point pt, Rectangle pr, PageEditState st, double pdfW, double pdfH, List<double> bounds, out int hitSlice, out CropHandle hitHandle)
        {
            hitSlice = -1;
            hitHandle = CropHandle.None;
            if (!_cropMode) return;
            const float TOL = 10f;
            if (pdfW <= 0) pdfW = _pdfW > 0 ? _pdfW : 1.0;
            if (pdfH <= 0) pdfH = bounds.Count >= 2 ? bounds[bounds.Count - 1] : (_pdfH > 0 ? _pdfH : 1.0);

            for (int s = 0; s < bounds.Count - 1; s++)
            {
                if (s < st.SliceDeleted.Count && st.SliceDeleted[s]) continue;
                float sTop = (float)(pr.Top + bounds[s] * (pr.Height / Math.Max(1.0, pdfH)));
                float sBot = (float)(pr.Top + bounds[s + 1] * (pr.Height / Math.Max(1.0, pdfH)));
                if (sBot < -20 || sTop > ClientSize.Height + 20) continue;

                RectangleF cr = GetSliceCropScreenRect(s, st, pdfW, pdfH, pr, bounds);
                bool nearL = Math.Abs(pt.X - cr.Left) <= TOL;
                bool nearR = Math.Abs(pt.X - cr.Right) <= TOL;
                bool nearT = Math.Abs(pt.Y - cr.Top) <= TOL;
                bool nearB = Math.Abs(pt.Y - cr.Bottom) <= TOL;
                bool inX = pt.X >= cr.Left - TOL && pt.X <= cr.Right + TOL;
                bool inY = pt.Y >= cr.Top - TOL && pt.Y <= cr.Bottom + TOL;

                if (nearL && nearT) { hitSlice = s; hitHandle = CropHandle.TopLeft; return; }
                if (nearR && nearT) { hitSlice = s; hitHandle = CropHandle.TopRight; return; }
                if (nearL && nearB) { hitSlice = s; hitHandle = CropHandle.BottomLeft; return; }
                if (nearR && nearB) { hitSlice = s; hitHandle = CropHandle.BottomRight; return; }
                if (nearL && inY) { hitSlice = s; hitHandle = CropHandle.Left; return; }
                if (nearR && inY) { hitSlice = s; hitHandle = CropHandle.Right; return; }
                if (nearT && inX) { hitSlice = s; hitHandle = CropHandle.Top; return; }
                if (nearB && inX) { hitSlice = s; hitHandle = CropHandle.Bottom; return; }
            }
        }

        private static Cursor CursorForCropHandle(CropHandle h)
        {
            switch (h)
            {
                case CropHandle.Left:
                case CropHandle.Right: return Cursors.SizeWE;
                case CropHandle.Top:
                case CropHandle.Bottom: return Cursors.SizeNS;
                case CropHandle.TopLeft:
                case CropHandle.BottomRight: return Cursors.SizeNWSE;
                case CropHandle.TopRight:
                case CropHandle.BottomLeft: return Cursors.SizeNESW;
                default: return Cursors.Default;
            }
        }

        private Rectangle GetPageRect()
        {
            if (_pageIndex < 0 || _pageIndex >= _slots.Count) return Rectangle.Empty;
            return GetPageRectForSlot(_slots[_pageIndex]);
        }

        private double ScreenYToPdfY(int screenY, Rectangle pageRect)
        {
            if (pageRect.Height <= 0 || _pdfH <= 0) return 0;
            return (screenY - pageRect.Top) * (_pdfH / pageRect.Height);
        }

        private float PdfYToScreenY(double pdfY, Rectangle pageRect)
        {
            if (_pdfH <= 0) return pageRect.Top;
            return (float)(pageRect.Top + pdfY * (pageRect.Height / _pdfH));
        }

        private int HitTestLine(Point pt, Rectangle pageRect)
        {
            if (_state.Cuts == null || _state.Cuts.Count == 0 || pageRect.IsEmpty) return -1;
            if (pt.X < pageRect.Left - 14 || pt.X > pageRect.Right + 14) return -1;

            int bestIdx = -1;
            float bestDist = HIT_PX + 0.5f;
            for (int i = 0; i < _state.Cuts.Count; i++)
            {
                float ly = PdfYToScreenY(_state.Cuts[i], pageRect);
                float d = Math.Abs(pt.Y - ly);
                if (d < bestDist) { bestDist = d; bestIdx = i; }
            }
            return bestIdx;
        }

        private SliceBtnRect HitTestSliceButton(Point pt)
        {
            for (int i = _activeButtons.Count - 1; i >= 0; i--)
            {
                if (_activeButtons[i].Rect.Contains(pt.X, pt.Y))
                    return _activeButtons[i];
            }
            return new SliceBtnRect { SliceIndex = -1, Kind = SliceBtnKind.None };
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_slots.Count == 0) return;
            var pr = GetPageRect();

            // Active Image free-angle smooth rotation (1:1 silky tracking; Ctrl = 0.25x ultra-fine; Shift = 15° snap!)
            if (_rotatingImage && _selImageIdx >= 0 && _state.Annotations != null && _selImageIdx < _state.Annotations.Images.Count)
            {
                var im = _state.Annotations.Images[_selImageIdx];
                double curPointerDeg = Math.Atan2(e.Y - _rotCenterScreen.Y, e.X - _rotCenterScreen.X) * (180.0 / Math.PI);
                float delta = ImageAnnotation.NormalizeAngleDeg((float)curPointerDeg - _rotLastPointerDeg);
                _rotLastPointerDeg = (float)curPointerDeg;
                if ((ModifierKeys & Keys.Control) == Keys.Control) delta *= 0.25f;
                _rotAccumDeg = ImageAnnotation.NormalizeAngleDeg(_rotAccumDeg + delta);
                float target = ((ModifierKeys & Keys.Shift) == Keys.Shift)
                    ? (float)(Math.Round(_rotAccumDeg / 15.0) * 15.0)
                    : (float)Math.Round(_rotAccumDeg, 1);
                im.RotationDeg = ImageAnnotation.NormalizeAngleDeg(target);
                if (Math.Abs(im.RotationDeg) < 0.05f) im.RotationDeg = 0f;
                _hoverMouseX = e.X;
                _hoverMouseY = e.Y;
                Cursor = Cursors.Hand;
                if (OnImageRotationChanged != null) OnImageRotationChanged(im.RotationDeg);
                Invalidate();
                return;
            }

            // Active outer-border crop dragging (144 FPS smooth!)
            if (_cropDragHandle != CropHandle.None && _cropDragSlice >= 0 && _cropDragSlice < _state.SliceCrops.Count && !pr.IsEmpty)
            {
                var bounds = BuildSortedBounds();
                double sliceH = bounds[_cropDragSlice + 1] - bounds[_cropDragSlice];
                double dxPts = (e.X - _cropDragStartPt.X) * (_pdfW / Math.Max(1.0, pr.Width));
                double dyPts = (e.Y - _cropDragStartPt.Y) * (_pdfH / Math.Max(1.0, pr.Height));

                CropInsets c = _cropDragStart;
                if (_cropDragHandle == CropHandle.Left || _cropDragHandle == CropHandle.TopLeft || _cropDragHandle == CropHandle.BottomLeft)
                    c.Left = Math.Max(0, Math.Min(_pdfW - c.Right - 20.0, _cropDragStart.Left + dxPts));
                if (_cropDragHandle == CropHandle.Right || _cropDragHandle == CropHandle.TopRight || _cropDragHandle == CropHandle.BottomRight)
                    c.Right = Math.Max(0, Math.Min(_pdfW - c.Left - 20.0, _cropDragStart.Right - dxPts));
                if (_cropDragHandle == CropHandle.Top || _cropDragHandle == CropHandle.TopLeft || _cropDragHandle == CropHandle.TopRight)
                    c.Top = Math.Max(0, Math.Min(sliceH - c.Bottom - 20.0, _cropDragStart.Top + dyPts));
                if (_cropDragHandle == CropHandle.Bottom || _cropDragHandle == CropHandle.BottomLeft || _cropDragHandle == CropHandle.BottomRight)
                    c.Bottom = Math.Max(0, Math.Min(sliceH - c.Top - 20.0, _cropDragStart.Bottom - dyPts));

                if (CropAll)
                {
                    for (int s = 0; s < _state.SliceCrops.Count; s++)
                        _state.SliceCrops[s] = c;
                }
                else
                {
                    _state.SliceCrops[_cropDragSlice] = c;
                }
                _hoverMouseX = e.X;
                _hoverMouseY = e.Y;
                Cursor = CursorForCropHandle(_cropDragHandle);
                Invalidate();
                return;
            }

            if (_dragIndex >= 0 && _dragIndex < _state.Cuts.Count)
            {
                double newY = Math.Max(1.0, Math.Min(_pdfH - 1.0, ScreenYToPdfY(e.Y, pr)));
                _state.Cuts[_dragIndex] = newY;
                _hoverMouseX = e.X;
                _hoverMouseY = e.Y;
                Cursor = Cursors.SizeNS;
                Invalidate();
                return;
            }

            // Active Pen / Highlighter stroke drawing
            if (_activeStroke != null)
            {
                PointF pPt = ScreenToPdfPt(e.Location, pr);
                pPt.X = Math.Max(0, Math.Min((float)_pdfW, pPt.X));
                pPt.Y = Math.Max(0, Math.Min((float)_pdfH, pPt.Y));
                bool shift = (ModifierKeys & Keys.Shift) == Keys.Shift;
                if (shift)
                {
                    // Straight line snap (great for clean straight underlines & highlights!)
                    float dx = Math.Abs(pPt.X - _strokeStartPts.X);
                    float dy = Math.Abs(pPt.Y - _strokeStartPts.Y);
                    if (dx >= dy) pPt.Y = _strokeStartPts.Y;
                    else pPt.X = _strokeStartPts.X;
                    _activeStroke.Points.Clear();
                    _activeStroke.Points.Add(_strokeStartPts);
                    _activeStroke.Points.Add(pPt);
                    Invalidate();
                    return;
                }
                var last = _activeStroke.Points[_activeStroke.Points.Count - 1];
                float ddx = pPt.X - last.X;
                float ddy = pPt.Y - last.Y;
                if (ddx * ddx + ddy * ddy >= 2.25f)
                {
                    _activeStroke.Points.Add(pPt);
                    Invalidate();
                }
                return;
            }

            // Active SelectArea marquee drag (Rect / Round / Custom Freehand Lasso)
            if (_selectingArea)
            {
                PointF cur = ScreenToPdfPt(e.Location, pr);
                cur.X = Math.Max(0f, Math.Min((float)_pdfW, cur.X));
                cur.Y = Math.Max(0f, Math.Min((float)_pdfH, cur.Y));
                _areaCurPts = cur;
                if (_areaShape == AreaSelectShape.Lasso && _lassoPts.Count > 0)
                {
                    var last = _lassoPts[_lassoPts.Count - 1];
                    float dx = cur.X - last.X, dy = cur.Y - last.Y;
                    if (dx * dx + dy * dy >= 4f) _lassoPts.Add(cur);
                }
                _hoverMouseX = e.X;
                _hoverMouseY = e.Y;
                Cursor = Cursors.Cross;
                Invalidate();
                return;
            }

            // Active Image 4-corner resize (aspect-ratio locked by default; Shift = free stretch; opposite corner pinned even when rotated!)
            if (_resizingImgCorner >= 0 && _selImageIdx >= 0 && _state.Annotations != null && _selImageIdx < _state.Annotations.Images.Count && !pr.IsEmpty)
            {
                PointF cur = ScreenToPdfPt(e.Location, pr);
                cur.X = Math.Max(0f, Math.Min((float)_pdfW, cur.X));
                cur.Y = Math.Max(0f, Math.Min((float)_pdfH, cur.Y));
                var im = _state.Annotations.Images[_selImageIdx];
                float origW = Math.Max(1f, _dragOrigImgRect.Width);
                float origH = Math.Max(1f, _dragOrigImgRect.Height);
                float aspect = origW / origH;
                bool freeStretch = (ModifierKeys & Keys.Shift) == Keys.Shift;

                if (Math.Abs(_dragOrigImgRot) < 0.01f)
                {
                    float l = _dragOrigImgRect.Left, t = _dragOrigImgRect.Top, r = _dragOrigImgRect.Right, b = _dragOrigImgRect.Bottom;
                    if (_resizingImgCorner == 0) { l = Math.Min(r - 8f, cur.X); t = Math.Min(b - 8f, cur.Y); }
                    else if (_resizingImgCorner == 1) { r = Math.Max(l + 8f, cur.X); t = Math.Min(b - 8f, cur.Y); }
                    else if (_resizingImgCorner == 2) { r = Math.Max(l + 8f, cur.X); b = Math.Max(t + 8f, cur.Y); }
                    else if (_resizingImgCorner == 3) { l = Math.Min(r - 8f, cur.X); b = Math.Max(t + 8f, cur.Y); }

                    float nw = Math.Max(8f, r - l);
                    float nh = Math.Max(8f, b - t);
                    if (!freeStretch)
                    {
                        if (nw / nh > aspect) nh = Math.Max(8f, nw / aspect);
                        else nw = Math.Max(8f, nh * aspect);
                        float maxW = (_resizingImgCorner == 0 || _resizingImgCorner == 3) ? r : Math.Max(8f, (float)_pdfW - l);
                        float maxH = (_resizingImgCorner == 0 || _resizingImgCorner == 1) ? b : Math.Max(8f, (float)_pdfH - t);
                        if (nw > maxW) { nw = maxW; nh = Math.Max(8f, nw / aspect); }
                        if (nh > maxH) { nh = maxH; nw = Math.Max(8f, nh * aspect); }
                        if (_resizingImgCorner == 0) { l = r - nw; t = b - nh; }
                        else if (_resizingImgCorner == 1) { r = l + nw; t = b - nh; }
                        else if (_resizingImgCorner == 2) { r = l + nw; b = t + nh; }
                        else if (_resizingImgCorner == 3) { l = r - nw; b = t + nh; }
                    }
                    im.XPts = l; im.YPts = t; im.WidthPts = nw; im.HeightPts = nh;
                }
                else
                {
                    // Rotate mouse point into original image local axes so opposite corner stays 100% pinned!
                    float lcx, lcy;
                    ImageAnnotation.RotatePoint(cur.X, cur.Y, _dragOrigImgCenter.X, _dragOrigImgCenter.Y, -_dragOrigImgRot, out lcx, out lcy);
                    float lx = lcx - _dragOrigImgCenter.X;
                    float ly = lcy - _dragOrigImgCenter.Y;
                    float hw = origW * 0.5f, hh = origH * 0.5f;
                    // Opposite anchor corner in local coordinates
                    float oppX = (_resizingImgCorner == 0 || _resizingImgCorner == 3) ? hw : -hw;
                    float oppY = (_resizingImgCorner == 0 || _resizingImgCorner == 1) ? hh : -hh;
                    float signX = (_resizingImgCorner == 0 || _resizingImgCorner == 3) ? -1f : 1f;
                    float signY = (_resizingImgCorner == 0 || _resizingImgCorner == 1) ? -1f : 1f;
                    float nw = Math.Max(8f, (lx - oppX) * signX);
                    float nh = Math.Max(8f, (ly - oppY) * signY);
                    if (!freeStretch)
                    {
                        if (nw / nh > aspect) nh = Math.Max(8f, nw / aspect);
                        else nw = Math.Max(8f, nh * aspect);
                    }
                    float maxDim = Math.Max(200f, (float)Math.Max(_pdfW, _pdfH) * 1.5f);
                    if (nw > maxDim) { nw = maxDim; if (!freeStretch) nh = Math.Max(8f, nw / aspect); }
                    if (nh > maxDim) { nh = maxDim; if (!freeStretch) nw = Math.Max(8f, nh * aspect); }
                    float movedX = oppX + signX * nw;
                    float movedY = oppY + signY * nh;
                    float midLocalX = (oppX + movedX) * 0.5f;
                    float midLocalY = (oppY + movedY) * 0.5f;
                    float newCenterX, newCenterY;
                    ImageAnnotation.RotatePoint(_dragOrigImgCenter.X + midLocalX, _dragOrigImgCenter.Y + midLocalY,
                        _dragOrigImgCenter.X, _dragOrigImgCenter.Y, _dragOrigImgRot, out newCenterX, out newCenterY);
                    im.WidthPts = nw;
                    im.HeightPts = nh;
                    im.XPts = newCenterX - nw * 0.5f;
                    im.YPts = newCenterY - nh * 0.5f;
                }
                Cursor = (_resizingImgCorner == 0 || _resizingImgCorner == 2) ? Cursors.SizeNWSE : Cursors.SizeNESW;
                Invalidate();
                return;
            }

            // Ultra-smooth 144 FPS pixel-exact Image drag (zero snap, zero lag!)
            if (_draggingImage && _selImageIdx >= 0 && _state.Annotations != null && _selImageIdx < _state.Annotations.Images.Count && !pr.IsEmpty)
            {
                PointF cur = ScreenToPdfPt(e.Location, pr);
                float dx = cur.X - _dragStartPts.X;
                float dy = cur.Y - _dragStartPts.Y;
                if ((ModifierKeys & Keys.Shift) == Keys.Shift)
                {
                    if (Math.Abs(dx) >= Math.Abs(dy)) dy = 0; else dx = 0;
                }
                var im = _state.Annotations.Images[_selImageIdx];
                if (Math.Abs(im.RotationDeg) < 0.01f)
                {
                    im.XPts = Math.Max(0f, Math.Min(Math.Max(0f, (float)_pdfW - im.WidthPts), _dragOrigX + dx));
                    im.YPts = Math.Max(0f, Math.Min(Math.Max(0f, (float)_pdfH - im.HeightPts), _dragOrigY2 + dy));
                }
                else
                {
                    float minCx = 12f, maxCx = Math.Max(12f, (float)_pdfW - 12f);
                    float minCy = 12f, maxCy = Math.Max(12f, (float)_pdfH - 12f);
                    float newCx = Math.Max(minCx, Math.Min(maxCx, (_dragOrigX + im.WidthPts * 0.5f) + dx));
                    float newCy = Math.Max(minCy, Math.Min(maxCy, (_dragOrigY2 + im.HeightPts * 0.5f) + dy));
                    im.XPts = newCx - im.WidthPts * 0.5f;
                    im.YPts = newCy - im.HeightPts * 0.5f;
                }
                Cursor = Cursors.SizeAll;
                Invalidate();
                return;
            }

            // Active Whiteout Box drag-to-create (live perimeter auto-BG sampling!)
            if (_drawingWhiteout && _activeWhiteout != null)
            {
                PointF cur = ScreenToPdfPt(e.Location, pr);
                cur.X = Math.Max(0f, Math.Min((float)_pdfW, cur.X));
                cur.Y = Math.Max(0f, Math.Min((float)_pdfH, cur.Y));
                float rx = Math.Min(_woStartPts.X, cur.X);
                float ry = Math.Min(_woStartPts.Y, cur.Y);
                float rw = Math.Abs(cur.X - _woStartPts.X);
                float rh = Math.Abs(cur.Y - _woStartPts.Y);
                _activeWhiteout.XPts = rx;
                _activeWhiteout.YPts = ry;
                _activeWhiteout.WidthPts = rw;
                _activeWhiteout.HeightPts = rh;
                if (_eraserAutoBg && rw > 4f && rh > 4f)
                {
                    var srF = PdfRectToScreenRect(new RectangleF(rx, ry, rw, rh), pr);
                    var sampleR = Rectangle.FromLTRB(
                        (int)Math.Floor(srF.Left) - 8, (int)Math.Floor(srF.Top) - 8,
                        (int)Math.Ceiling(srF.Right) + 8, (int)Math.Ceiling(srF.Bottom) + 8);
                    _activeWhiteout.Color = SampleAutoBgAtScreenRect(sampleR, pr, true);
                }
                _hoverMouseX = e.X;
                _hoverMouseY = e.Y;
                Cursor = Cursors.Cross;
                Invalidate();
                return;
            }

            // Active Whiteout Box corner resize
            if (_resizingWoCorner >= 0 && _selWhiteoutIdx >= 0 && _state.Annotations != null && _selWhiteoutIdx < _state.Annotations.Whiteouts.Count)
            {
                PointF cur = ScreenToPdfPt(e.Location, pr);
                cur.X = Math.Max(0f, Math.Min((float)_pdfW, cur.X));
                cur.Y = Math.Max(0f, Math.Min((float)_pdfH, cur.Y));
                var wo = _state.Annotations.Whiteouts[_selWhiteoutIdx];
                float l = _dragOrigWoRect.Left, t = _dragOrigWoRect.Top, r = _dragOrigWoRect.Right, b = _dragOrigWoRect.Bottom;
                if (_resizingWoCorner == 0) { l = Math.Min(r - 4f, cur.X); t = Math.Min(b - 4f, cur.Y); }
                else if (_resizingWoCorner == 1) { r = Math.Max(l + 4f, cur.X); t = Math.Min(b - 4f, cur.Y); }
                else if (_resizingWoCorner == 2) { r = Math.Max(l + 4f, cur.X); b = Math.Max(t + 4f, cur.Y); }
                else if (_resizingWoCorner == 3) { l = Math.Min(r - 4f, cur.X); b = Math.Max(t + 4f, cur.Y); }
                wo.XPts = l; wo.YPts = t; wo.WidthPts = r - l; wo.HeightPts = b - t;
                Cursor = (_resizingWoCorner == 0 || _resizingWoCorner == 2) ? Cursors.SizeNWSE : Cursors.SizeNESW;
                Invalidate();
                return;
            }

            // Active Whiteout Box move
            if (_draggingWhiteout && _selWhiteoutIdx >= 0 && _state.Annotations != null && _selWhiteoutIdx < _state.Annotations.Whiteouts.Count)
            {
                PointF cur = ScreenToPdfPt(e.Location, pr);
                float dx = cur.X - _dragStartPts.X;
                float dy = cur.Y - _dragStartPts.Y;
                if ((ModifierKeys & Keys.Shift) == Keys.Shift)
                {
                    if (Math.Abs(dx) >= Math.Abs(dy)) dy = 0; else dx = 0;
                }
                var wo = _state.Annotations.Whiteouts[_selWhiteoutIdx];
                wo.XPts = Math.Max(0f, Math.Min(Math.Max(0f, (float)_pdfW - wo.WidthPts), _dragOrigX + dx));
                wo.YPts = Math.Max(0f, Math.Min(Math.Max(0f, (float)_pdfH - wo.HeightPts), _dragOrigY2 + dy));
                Cursor = Cursors.SizeAll;
                Invalidate();
                return;
            }

            // Active Eraser drag
            if (_isErasing)
            {
                PointF pPt = ScreenToPdfPt(e.Location, pr);
                if (EraseAtPoint(pPt)) _eraserChangedAny = true;
                _hoverMouseX = e.X;
                _hoverMouseY = e.Y;
                Invalidate();
                return;
            }

            // Active Text / Symbol smooth dragging (Shift = snap H/V!)
            if (_draggingText && _selTextIdx >= 0 && _state.Annotations != null && _selTextIdx < _state.Annotations.Texts.Count)
            {
                PointF cur = ScreenToPdfPt(e.Location, pr);
                float dx = cur.X - _dragStartPts.X;
                float dy = cur.Y - _dragStartPts.Y;
                if ((ModifierKeys & Keys.Shift) == Keys.Shift)
                {
                    if (Math.Abs(dx) >= Math.Abs(dy)) dy = 0; else dx = 0;
                }
                var ta = _state.Annotations.Texts[_selTextIdx];
                ta.XPts = Math.Max(2f, Math.Min((float)_pdfW - 12f, _dragOrigX + dx));
                ta.YPts = Math.Max(2f, Math.Min((float)_pdfH - 12f, _dragOrigY2 + dy));
                Cursor = Cursors.SizeAll;
                Invalidate();
                return;
            }
            if (_draggingSym && _selSymIdx >= 0 && _state.Annotations != null && _selSymIdx < _state.Annotations.Symbols.Count)
            {
                PointF cur = ScreenToPdfPt(e.Location, pr);
                float dx = cur.X - _dragStartPts.X;
                float dy = cur.Y - _dragStartPts.Y;
                if ((ModifierKeys & Keys.Shift) == Keys.Shift)
                {
                    if (Math.Abs(dx) >= Math.Abs(dy)) dy = 0; else dx = 0;
                }
                var sym = _state.Annotations.Symbols[_selSymIdx];
                sym.XPts = Math.Max(4f, Math.Min((float)_pdfW - 4f, _dragOrigX + dx));
                sym.YPts = Math.Max(4f, Math.Min((float)_pdfH - 4f, _dragOrigY2 + dy));
                Cursor = Cursors.SizeAll;
                Invalidate();
                return;
            }
            if (_draggingStroke && _selStrokeIdx >= 0 && _state.Annotations != null && _selStrokeIdx < _state.Annotations.Strokes.Count && _dragOrigStrokePts != null)
            {
                PointF cur = ScreenToPdfPt(e.Location, pr);
                float dx = cur.X - _dragStartPts.X;
                float dy = cur.Y - _dragStartPts.Y;
                if ((ModifierKeys & Keys.Shift) == Keys.Shift)
                {
                    if (Math.Abs(dx) >= Math.Abs(dy)) dy = 0; else dx = 0;
                }
                var st = _state.Annotations.Strokes[_selStrokeIdx];
                for (int i = 0; i < st.Points.Count && i < _dragOrigStrokePts.Count; i++)
                {
                    st.Points[i] = new PointF(
                        Math.Max(0f, Math.Min((float)_pdfW, _dragOrigStrokePts[i].X + dx)),
                        Math.Max(0f, Math.Min((float)_pdfH, _dragOrigStrokePts[i].Y + dy)));
                }
                Cursor = Cursors.SizeAll;
                Invalidate();
                return;
            }
            if (_resizingSym && _selSymIdx >= 0 && _state.Annotations != null && _selSymIdx < _state.Annotations.Symbols.Count)
            {
                PointF cur = ScreenToPdfPt(e.Location, pr);
                float d = Math.Max(cur.X - _dragStartPts.X, cur.Y - _dragStartPts.Y);
                var sym = _state.Annotations.Symbols[_selSymIdx];
                sym.SizePts = Math.Max(8f, Math.Min(120f, _dragOrigSize + d * 1.4f));
                Cursor = Cursors.SizeNWSE;
                Invalidate();
                return;
            }

            var btn = HitTestSliceButton(e.Location);
            if (btn.Kind != SliceBtnKind.None)
            {
                bool bChanged = btn.PageIndex != _hoverBtnPage || btn.SliceIndex != _hoverBtnSlice || btn.Kind != _hoverBtnKind || _hoverIndex != -1 || _hoverRotHandle;
                _hoverBtnPage = btn.PageIndex;
                _hoverBtnSlice = btn.SliceIndex;
                _hoverBtnKind = btn.Kind;
                _hoverRotHandle = false;
                _hoverIndex = -1;
                _cropHoverHandle = CropHandle.None;
                _hoverOnPage = false;
                _hoverMouseX = e.X;
                _hoverMouseY = e.Y;
                Cursor = Cursors.Hand;
                if (bChanged) Invalidate();
                return;
            }

            bool prevHoverRot = _hoverRotHandle;
            _hoverRotHandle = HitTestImageRotateHandle(e.Location);
            if (_hoverRotHandle)
            {
                _hoverBtnPage = -1;
                _hoverBtnSlice = -1;
                _hoverBtnKind = SliceBtnKind.None;
                _hoverMouseX = e.X;
                _hoverMouseY = e.Y;
                Cursor = Cursors.Hand;
                if (!prevHoverRot) Invalidate();
                return;
            }

            int hoverPg = GetPageIndexAtScreenPt(e.Location);
            bool switchedHoverPg = (hoverPg != _hoverPageIndex);
            _hoverPageIndex = hoverPg;
            var hoverSlot = GetSlot(hoverPg);
            Rectangle hoverPr = hoverSlot != null ? GetPageRectForSlot(hoverSlot) : pr;

            if (_cropMode && hoverSlot != null)
            {
                var hSt = GetStateForPage(hoverPg);
                var bounds = BuildSortedBoundsFor(hSt, hoverSlot.PdfH);
                int cs; CropHandle ch;
                HitTestCropHandle(e.Location, hoverPr, hSt, hoverSlot.PdfW, hoverSlot.PdfH, bounds, out cs, out ch);
                bool cChanged = (cs != _cropHoverSlice || ch != _cropHoverHandle || _hoverBtnKind != SliceBtnKind.None || prevHoverRot || switchedHoverPg);
                _cropHoverSlice = cs;
                _cropHoverHandle = ch;
                _hoverBtnPage = -1;
                _hoverBtnSlice = -1;
                _hoverBtnKind = SliceBtnKind.None;
                _hoverIndex = -1;
                _hoverOnPage = false;
                _hoverMouseX = e.X;
                _hoverMouseY = e.Y;
                Cursor = CursorForCropHandle(ch);
                if (cChanged) Invalidate();
                return;
            }

            int prevBtnSlice = _hoverBtnSlice;
            SliceBtnKind prevBtnKind = _hoverBtnKind;
            _hoverBtnPage = -1;
            _hoverBtnSlice = -1;
            _hoverBtnKind = SliceBtnKind.None;

            int hit = (!pr.IsEmpty && hoverPg == _pageIndex) ? HitTestLine(e.Location, pr) : -1;
            bool onPage = hoverSlot != null && e.X >= hoverPr.Left && e.X <= hoverPr.Right && e.Y >= hoverPr.Top + 2 && e.Y <= hoverPr.Bottom - 2;
            bool changed = prevHoverRot || switchedHoverPg || (prevBtnSlice != -1 || prevBtnKind != SliceBtnKind.None) ||
                           (hit != _hoverIndex) || (onPage != _hoverOnPage) ||
                           (onPage && Math.Abs(e.Y - _hoverMouseY) >= 1);

            _hoverIndex = hit;
            _hoverOnPage = onPage;
            _hoverMouseX = e.X;
            _hoverMouseY = e.Y;

            if (_tool == AnnotationTool.SplitLine)
            {
                if (!_selCutDelRect.IsEmpty && _selCutDelRect.Contains(e.Location)) Cursor = Cursors.Hand;
                else if (hit >= 0) Cursor = Cursors.SizeNS;
                else if (onPage) Cursor = Cursors.Cross;
                else Cursor = Cursors.Default;
                if (changed) Invalidate();
                return;
            }

            if (_tool != AnnotationTool.SelectCut && _tool != AnnotationTool.None)
            {
                if (IsEyedropperPreviewActive() && onPage)
                {
                    Cursor = Cursors.Cross;
                }
                else if (!_selDeleteRect.IsEmpty && _selDeleteRect.Contains(e.Location)) Cursor = Cursors.Hand;
                else if (HitTestImageCorner(e.Location) >= 0)
                {
                    int ci = HitTestImageCorner(e.Location);
                    Cursor = (ci == 0 || ci == 2) ? Cursors.SizeNWSE : Cursors.SizeNESW;
                }
                else if (HitTestWhiteoutCorner(e.Location) >= 0)
                {
                    int ci = HitTestWhiteoutCorner(e.Location);
                    Cursor = (ci == 0 || ci == 2) ? Cursors.SizeNWSE : Cursors.SizeNESW;
                }
                else if (_tool == AnnotationTool.SelectArea)
                {
                    Cursor = HitTestImageAnnotation(e.Location, pr) >= 0 ? Cursors.SizeAll : Cursors.Cross;
                }
                else if (!_selResizeRect.IsEmpty && _selResizeRect.Contains(e.Location)) Cursor = Cursors.SizeNWSE;
                else if (_tool == AnnotationTool.Text) Cursor = HitTestTextAnnotation(e.Location, pr) >= 0 ? Cursors.SizeAll : Cursors.IBeam;
                else if (_tool == AnnotationTool.Eraser)
                {
                    if (_eraserMode == EraserMode.Brush && _eraserAutoBg && onPage)
                    {
                        if (Math.Abs(e.X - _lastAutoBgPt.X) >= 4 || Math.Abs(e.Y - _lastAutoBgPt.Y) >= 4)
                        {
                            _lastAutoBgPt = e.Location;
                            _liveAutoBgColor = SampleAutoBgAroundPoint(e.Location, pr, _eraserRadiusPts);
                        }
                    }
                    if (_eraserMode == EraserMode.Box) Cursor = Cursors.Cross;
                    else Cursor = Cursors.Default;
                }
                else if ((_tool == AnnotationTool.Tick || _tool == AnnotationTool.Cross) && HitTestSymbolAnnotation(e.Location, pr) >= 0) Cursor = Cursors.SizeAll;
                else if (_tool == AnnotationTool.Highlighter && _selStrokeIdx >= 0 && HitTestStrokeAnnotation(e.Location, pr, true, false) == _selStrokeIdx) Cursor = Cursors.SizeAll;
                else Cursor = onPage ? Cursors.Cross : Cursors.Default;
                Invalidate();
                return;
            }

            if ((!_selDeleteRect.IsEmpty && _selDeleteRect.Contains(e.Location)) ||
                (!_selCutDelRect.IsEmpty && _selCutDelRect.Contains(e.Location))) Cursor = Cursors.Hand;
            else if (HitTestImageCorner(e.Location) >= 0)
            {
                int ci = HitTestImageCorner(e.Location);
                Cursor = (ci == 0 || ci == 2) ? Cursors.SizeNWSE : Cursors.SizeNESW;
            }
            else if (HitTestWhiteoutCorner(e.Location) >= 0)
            {
                int ci = HitTestWhiteoutCorner(e.Location);
                Cursor = (ci == 0 || ci == 2) ? Cursors.SizeNWSE : Cursors.SizeNESW;
            }
            else if (!_selResizeRect.IsEmpty && _selResizeRect.Contains(e.Location)) Cursor = Cursors.SizeNWSE;
            else if (HitTestTextAnnotation(e.Location, pr) >= 0 || HitTestSymbolAnnotation(e.Location, pr) >= 0 || HitTestImageAnnotation(e.Location, pr) >= 0 || HitTestStrokeAnnotation(e.Location, pr, false, false) >= 0 || HitTestWhiteoutAnnotation(e.Location, pr) >= 0) Cursor = Cursors.SizeAll;
            else if (hit >= 0 && (_tool == AnnotationTool.None || _tool == AnnotationTool.SelectCut)) Cursor = Cursors.SizeNS;
            else Cursor = Cursors.Default;

            if (changed) Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_dragIndex < 0 && !_rotatingImage)
            {
                _hoverIndex = -1;
                _hoverPageIndex = -1;
                _hoverBtnPage = -1;
                _hoverBtnSlice = -1;
                _hoverBtnKind = SliceBtnKind.None;
                _hoverRotHandle = false;
                _hoverOnPage = false;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();

            if (_slots.Count == 0)
            {
                if (e.Button == MouseButtons.Left && OnOpenRequested != null) OnOpenRequested();
                return;
            }

            // Priority 1: Floating slice action pill buttons (Rotate CCW / Rotate CW / Delete / Restore) across ANY visible page!
            if (e.Button == MouseButtons.Left)
            {
                var btn = HitTestSliceButton(e.Location);
                if (btn.Kind != SliceBtnKind.None)
                {
                    if (btn.Kind == SliceBtnKind.RotateCCW && OnRotateSlice != null)
                        OnRotateSlice(btn.PageIndex, btn.SliceIndex, -90);
                    else if (btn.Kind == SliceBtnKind.RotateCW && OnRotateSlice != null)
                        OnRotateSlice(btn.PageIndex, btn.SliceIndex, 90);
                    else if (btn.Kind == SliceBtnKind.Delete && OnDeleteSlice != null)
                        OnDeleteSlice(btn.PageIndex, btn.SliceIndex);
                    else if (btn.Kind == SliceBtnKind.Restore && OnRestoreSlice != null)
                        OnRestoreSlice(btn.PageIndex, btn.SliceIndex);
                    return;
                }
            }

            // Priority 1.5: Selected image handles (Delete 'x', Rotate lollipop handle, or 4 rotated corners) even if slightly outside page edge!
            if (e.Button == MouseButtons.Left && _selImageIdx >= 0 && _state.Annotations != null && _selImageIdx < _state.Annotations.Images.Count)
            {
                if (!_selDeleteRect.IsEmpty && _selDeleteRect.Contains(e.Location))
                {
                    DeleteSelectedAnnotation();
                    return;
                }
                if (HitTestImageRotateHandle(e.Location))
                {
                    var curPr = GetPageRect();
                    if (!curPr.IsEmpty)
                    {
                        var im = _state.Annotations.Images[_selImageIdx];
                        var cPts = im.GetCenterPts();
                        var cRect = PdfRectToScreenRect(new RectangleF(cPts.X, cPts.Y, 0, 0), curPr);
                        _rotCenterScreen = new PointF(cRect.X, cRect.Y);
                        _rotLastPointerDeg = (float)(Math.Atan2(e.Y - _rotCenterScreen.Y, e.X - _rotCenterScreen.X) * (180.0 / Math.PI));
                        _rotOrigDeg = im.RotationDeg;
                        _rotAccumDeg = im.RotationDeg;
                        _annotBeforeSnap = _state.Clone();
                        _rotatingImage = true;
                        Capture = true;
                        Cursor = Cursors.Hand;
                        Invalidate();
                        return;
                    }
                }
                int imgCornerFirst = HitTestImageCorner(e.Location);
                if (imgCornerFirst >= 0)
                {
                    var im = _state.Annotations.Images[_selImageIdx];
                    _annotBeforeSnap = _state.Clone();
                    _resizingImgCorner = imgCornerFirst;
                    _dragOrigImgRect = im.GetBoundsPts();
                    _dragOrigImgRot = im.RotationDeg;
                    _dragOrigImgCenter = im.GetCenterPts();
                    Capture = true;
                    Cursor = (imgCornerFirst == 0 || imgCornerFirst == 2) ? Cursors.SizeNWSE : Cursors.SizeNESW;
                    return;
                }
            }

            // Switch active edit page seamlessly when clicking a different visible page in continuous scroll!
            int clickedPage = GetPageIndexAtScreenPt(e.Location);
            if (clickedPage >= 0 && clickedPage != _pageIndex)
            {
                SwitchEditPage(clickedPage);
                if (OnActiveEditPageChanged != null) OnActiveEditPageChanged(clickedPage);
            }

            var pr = GetPageRect();
            if (pr.IsEmpty) return;

            // Priority 2: Crop mode outer-border drag handles
            if (_cropMode && e.Button == MouseButtons.Left)
            {
                var bounds = BuildSortedBounds();
                int cs; CropHandle ch;
                HitTestCropHandle(e.Location, pr, _state, _pdfW, _pdfH, bounds, out cs, out ch);
                if (ch != CropHandle.None && cs >= 0)
                {
                    _cropDragSlice = cs;
                    _cropDragHandle = ch;
                    _cropBeforeSnap = _state.Clone();
                    _cropDragStart = _state.SliceCrops[cs];
                    _cropDragStartPt = e.Location;
                    Capture = true;
                    Cursor = CursorForCropHandle(ch);
                    Invalidate();
                }
                return;
            }
            if (_cropMode) return;

            // Priority 2.5: SplitLine mode ONLY draws / selects / adjusts / deletes horizontal red split lines!
            if (_tool == AnnotationTool.SplitLine)
            {
                if (e.Button == MouseButtons.Left && !_selCutDelRect.IsEmpty && _selCutDelRect.Contains(e.Location) && HasSelectedCut)
                {
                    DeleteSelectedAnnotation();
                    return;
                }
                int slHit = HitTestLine(e.Location, pr);
                if (e.Button == MouseButtons.Right)
                {
                    if (slHit >= 0 && OnDeleteLine != null)
                    {
                        _selCutIdx = -1;
                        _selCutDelRect = RectangleF.Empty;
                        OnDeleteLine(slHit);
                        _hoverIndex = -1;
                        Cursor = Cursors.Cross;
                    }
                    return;
                }
                if (e.Button == MouseButtons.Left)
                {
                    if (slHit >= 0)
                    {
                        SelectCutIndex(slHit);
                        _dragIndex = slHit;
                        _dragOrigY = _state.Cuts[slHit];
                        Capture = true;
                        Cursor = Cursors.SizeNS;
                        Invalidate();
                        return;
                    }
                    bool inPageSl = (e.X >= pr.Left && e.X <= pr.Right && e.Y >= pr.Top + 2 && e.Y <= pr.Bottom - 2);
                    if (inPageSl && OnAddLine != null)
                        OnAddLine(ScreenYToPdfY(e.Y, pr));
                }
                return;
            }

            // Priority 3: Selected annotation / split-line delete 'x' button or corner resize handle
            if (e.Button == MouseButtons.Left &&
                ((!_selDeleteRect.IsEmpty && _selDeleteRect.Contains(e.Location)) ||
                 (!_selCutDelRect.IsEmpty && _selCutDelRect.Contains(e.Location))))
            {
                DeleteSelectedAnnotation();
                return;
            }
            if (e.Button == MouseButtons.Left && _selImageIdx >= 0 && _state.Annotations != null && _selImageIdx < _state.Annotations.Images.Count)
            {
                int imgCorner = HitTestImageCorner(e.Location);
                if (imgCorner >= 0)
                {
                    _annotBeforeSnap = _state.Clone();
                    _resizingImgCorner = imgCorner;
                    _dragOrigImgRect = _state.Annotations.Images[_selImageIdx].GetBoundsPts();
                    Capture = true;
                    Cursor = (imgCorner == 0 || imgCorner == 2) ? Cursors.SizeNWSE : Cursors.SizeNESW;
                    return;
                }
            }
            if (e.Button == MouseButtons.Left && _selWhiteoutIdx >= 0 && _state.Annotations != null && _selWhiteoutIdx < _state.Annotations.Whiteouts.Count)
            {
                int wCorner = HitTestWhiteoutCorner(e.Location);
                if (wCorner >= 0)
                {
                    _annotBeforeSnap = _state.Clone();
                    _resizingWoCorner = wCorner;
                    _dragOrigWoRect = _state.Annotations.Whiteouts[_selWhiteoutIdx].GetBoundsPts();
                    Capture = true;
                    Cursor = (wCorner == 0 || wCorner == 2) ? Cursors.SizeNWSE : Cursors.SizeNESW;
                    return;
                }
            }
            if (e.Button == MouseButtons.Left && !_selResizeRect.IsEmpty && _selResizeRect.Contains(e.Location) && _selSymIdx >= 0)
            {
                _annotBeforeSnap = _state.Clone();
                _resizingSym = true;
                _dragStartPts = ScreenToPdfPt(e.Location, pr);
                _dragOrigSize = _state.Annotations.Symbols[_selSymIdx].SizePts;
                Capture = true;
                Cursor = Cursors.SizeNWSE;
                return;
            }

            bool insidePage = (e.X >= pr.Left && e.X <= pr.Right && e.Y >= pr.Top + 2 && e.Y <= pr.Bottom - 2);

            // Priority 4: Active Annotation Tools
            if (e.Button == MouseButtons.Left && _tool != AnnotationTool.SelectCut && _tool != AnnotationTool.None && insidePage)
            {
                CommitActiveTextEdit();
                PointF pPt = ScreenToPdfPt(e.Location, pr);

                if (_tool == AnnotationTool.Pen || _tool == AnnotationTool.Highlighter)
                {
                    bool isHi = (_tool == AnnotationTool.Highlighter);
                    // Clicking an ALREADY-selected highlighter stroke lets you drag/move it directly!
                    if (isHi && _selStrokeIdx >= 0 && HitTestStrokeAnnotation(e.Location, pr, true, false) == _selStrokeIdx)
                    {
                        _annotBeforeSnap = _state.Clone();
                        _draggingStroke = true;
                        _dragStartPts = pPt;
                        _dragOrigStrokePts = new List<PointF>(_state.Annotations.Strokes[_selStrokeIdx].Points);
                        Capture = true;
                        Cursor = Cursors.SizeAll;
                        return;
                    }
                    _selStrokeIdx = -1;
                    _annotBeforeSnap = _state.Clone();
                    _strokeStartPts = pPt;
                    _activeStroke = new InkStroke
                    {
                        IsHighlighter = isHi,
                        Color = isHi ? _hiColor : _penColor,
                        Opacity = isHi ? _hiOpacity : 1.0f,
                        WidthPts = isHi ? _hiWidthPts : _penWidthPts
                    };
                    _activeStroke.Points.Add(pPt);
                    _state.Annotations.Strokes.Add(_activeStroke);
                    Capture = true;
                    Invalidate();
                    return;
                }
                if (_tool == AnnotationTool.SelectArea)
                {
                    // Allow clicking & dragging an existing pasted image directly!
                    int hitIm = HitTestImageAnnotation(e.Location, pr);
                    if (hitIm >= 0)
                    {
                        _selImageIdx = hitIm;
                        _selTextIdx = -1;
                        _selSymIdx = -1;
                        _selStrokeIdx = -1;
                        _selWhiteoutIdx = -1;
                        _annotBeforeSnap = _state.Clone();
                        _draggingImage = true;
                        _dragStartPts = pPt;
                        _dragOrigImgRect = _state.Annotations.Images[hitIm].GetBoundsPts();
                        _dragOrigX = _state.Annotations.Images[hitIm].XPts;
                        _dragOrigY2 = _state.Annotations.Images[hitIm].YPts;
                        Capture = true;
                        if (OnImageSelected != null) OnImageSelected(_state.Annotations.Images[hitIm]);
                        Invalidate();
                        return;
                    }
                    _selImageIdx = -1;
                    ClearPersistedAreaSelection();
                    _selectingArea = true;
                    _areaStartPts = pPt;
                    _areaCurPts = pPt;
                    _lassoPts.Clear();
                    if (_areaShape == AreaSelectShape.Lasso) _lassoPts.Add(pPt);
                    Capture = true;
                    Invalidate();
                    return;
                }
                if (_tool == AnnotationTool.Eraser)
                {
                    // Instant Eyedropper pick (via Pick button OR Alt+Click!)
                    if (IsEyedropperPreviewActive())
                    {
                        Color picked;
                        if (SamplePixelColorFromTiles(e.Location, pr, out picked))
                        {
                            if (OnColorPicked != null) OnColorPicked(picked);
                        }
                        return;
                    }

                    if (_eraserMode == EraserMode.Brush)
                    {
                        _selStrokeIdx = -1;
                        _selWhiteoutIdx = -1;
                        _annotBeforeSnap = _state.Clone();
                        _strokeStartPts = pPt;
                        Color strokeCol = _eraserAutoBg ? SampleAutoBgAroundPoint(e.Location, pr, _eraserRadiusPts) : _eraserColor;
                        _liveAutoBgColor = strokeCol;
                        _activeStroke = new InkStroke
                        {
                            IsEraser = true,
                            IsSquareCap = (_eraserShape == EraserShape.Square),
                            Color = strokeCol,
                            Opacity = 1.0f,
                            WidthPts = Math.Max(2f, _eraserRadiusPts)
                        };
                        _activeStroke.Points.Add(pPt);
                        _state.Annotations.Strokes.Add(_activeStroke);
                        Capture = true;
                        Invalidate();
                        return;
                    }
                    if (_eraserMode == EraserMode.Box)
                    {
                        // Clicking existing Whiteout Box selects & lets you drag/reposition it cleanly!
                        int hitW = HitTestWhiteoutAnnotation(e.Location, pr);
                        if (hitW >= 0)
                        {
                            SetSingleSelection(-1, -1, -1, hitW, -1);
                            _annotBeforeSnap = _state.Clone();
                            _draggingWhiteout = true;
                            _dragStartPts = pPt;
                            _dragOrigWoRect = _state.Annotations.Whiteouts[hitW].GetBoundsPts();
                            _dragOrigX = _state.Annotations.Whiteouts[hitW].XPts;
                            _dragOrigY2 = _state.Annotations.Whiteouts[hitW].YPts;
                            Capture = true;
                            if (OnWhiteoutSelected != null) OnWhiteoutSelected(_state.Annotations.Whiteouts[hitW]);
                            Invalidate();
                            return;
                        }
                        _selWhiteoutIdx = -1;
                        _selStrokeIdx = -1;
                        _annotBeforeSnap = _state.Clone();
                        _drawingWhiteout = true;
                        _woStartPts = pPt;
                        Color boxCol = _eraserAutoBg ? SampleAutoBgAroundPoint(e.Location, pr, 24f) : _eraserColor;
                        _activeWhiteout = new WhiteoutRect
                        {
                            XPts = pPt.X,
                            YPts = pPt.Y,
                            WidthPts = 0f,
                            HeightPts = 0f,
                            Color = boxCol
                        };
                        _state.Annotations.Whiteouts.Add(_activeWhiteout);
                        Capture = true;
                        Invalidate();
                        return;
                    }

                    // EraserMode.Annot: erase added Pen/Highlighter/Eraser/Text/Tick/Cross/Box
                    _annotBeforeSnap = _state.Clone();
                    _isErasing = true;
                    _eraserChangedAny = EraseAtPoint(pPt);
                    Capture = true;
                    Invalidate();
                    return;
                }
                if (_tool == AnnotationTool.Text)
                {
                    int hitT = HitTestTextAnnotation(e.Location, pr);
                    if (hitT >= 0)
                    {
                        SetSingleSelection(hitT, -1, -1, -1, -1);
                        _annotBeforeSnap = _state.Clone();
                        _draggingText = true;
                        _dragStartPts = pPt;
                        _dragOrigX = _state.Annotations.Texts[hitT].XPts;
                        _dragOrigY2 = _state.Annotations.Texts[hitT].YPts;
                        Capture = true;
                        if (OnSelectedAnnotationChanged != null) OnSelectedAnnotationChanged(_state.Annotations.Texts[hitT], null);
                        Invalidate();
                        return;
                    }
                    _annotBeforeSnap = _state.Clone();
                    var ta = new TextAnnotation
                    {
                        XPts = pPt.X,
                        YPts = pPt.Y,
                        Text = "",
                        FontFamily = _textFontFamily,
                        FontSizePts = _textFontSizePts,
                        Bold = _textBold,
                        Italic = _textItalic,
                        Underline = _textUnderline,
                        Color = _textColor
                    };
                    _state.Annotations.Texts.Add(ta);
                    BeginInlineTextEdit(_state.Annotations.Texts.Count - 1);
                    return;
                }
                if (_tool == AnnotationTool.Tick || _tool == AnnotationTool.Cross)
                {
                    int hitS = HitTestSymbolAnnotation(e.Location, pr);
                    if (hitS >= 0)
                    {
                        SetSingleSelection(-1, hitS, -1, -1, -1);
                        _annotBeforeSnap = _state.Clone();
                        _draggingSym = true;
                        _dragStartPts = pPt;
                        _dragOrigX = _state.Annotations.Symbols[hitS].XPts;
                        _dragOrigY2 = _state.Annotations.Symbols[hitS].YPts;
                        Capture = true;
                        if (OnSelectedAnnotationChanged != null) OnSelectedAnnotationChanged(null, _state.Annotations.Symbols[hitS]);
                        Invalidate();
                        return;
                    }
                    var before = _state.Clone();
                    var sym = new SymbolAnnotation
                    {
                        Kind = _tool == AnnotationTool.Tick ? StampSymbolKind.Tick : StampSymbolKind.Cross,
                        XPts = pPt.X,
                        YPts = pPt.Y,
                        SizePts = _stampSizePts,
                        Color = _tool == AnnotationTool.Tick ? _tickColor : _crossColor
                    };
                    _state.Annotations.Symbols.Add(sym);
                    SetSingleSelection(-1, _state.Annotations.Symbols.Count - 1, -1, -1, -1);
                    if (OnAnnotationCommit != null) OnAnnotationCommit(before);
                    if (OnSelectedAnnotationChanged != null) OnSelectedAnnotationChanged(null, sym);
                    Invalidate();
                    return;
                }
            }

            // Priority 5: In SelectCut or None mode, allow selecting & dragging existing annotations!
            if (e.Button == MouseButtons.Left && (_tool == AnnotationTool.SelectCut || _tool == AnnotationTool.None))
            {
                CommitActiveTextEdit();
                int hitT = HitTestTextAnnotation(e.Location, pr);
                if (hitT >= 0)
                {
                    _selTextIdx = hitT;
                    _selSymIdx = -1;
                    _selStrokeIdx = -1;
                    _selWhiteoutIdx = -1;
                    _selImageIdx = -1;
                    _annotBeforeSnap = _state.Clone();
                    _draggingText = true;
                    _dragStartPts = ScreenToPdfPt(e.Location, pr);
                    _dragOrigX = _state.Annotations.Texts[hitT].XPts;
                    _dragOrigY2 = _state.Annotations.Texts[hitT].YPts;
                    Capture = true;
                    if (OnSelectedAnnotationChanged != null) OnSelectedAnnotationChanged(_state.Annotations.Texts[hitT], null);
                    Invalidate();
                    return;
                }
                int hitS = HitTestSymbolAnnotation(e.Location, pr);
                if (hitS >= 0)
                {
                    _selSymIdx = hitS;
                    _selTextIdx = -1;
                    _selStrokeIdx = -1;
                    _selWhiteoutIdx = -1;
                    _selImageIdx = -1;
                    _annotBeforeSnap = _state.Clone();
                    _draggingSym = true;
                    _dragStartPts = ScreenToPdfPt(e.Location, pr);
                    _dragOrigX = _state.Annotations.Symbols[hitS].XPts;
                    _dragOrigY2 = _state.Annotations.Symbols[hitS].YPts;
                    Capture = true;
                    if (OnSelectedAnnotationChanged != null) OnSelectedAnnotationChanged(null, _state.Annotations.Symbols[hitS]);
                    Invalidate();
                    return;
                }
                int hitSt = HitTestStrokeAnnotation(e.Location, pr, false, false);
                if (hitSt >= 0 && !_state.Annotations.Strokes[hitSt].IsEraser)
                {
                    _selStrokeIdx = hitSt;
                    _selTextIdx = -1;
                    _selSymIdx = -1;
                    _selWhiteoutIdx = -1;
                    _selImageIdx = -1;
                    _annotBeforeSnap = _state.Clone();
                    _draggingStroke = true;
                    _dragStartPts = ScreenToPdfPt(e.Location, pr);
                    _dragOrigStrokePts = new List<PointF>(_state.Annotations.Strokes[hitSt].Points);
                    Capture = true;
                    if (OnSelectedAnnotationChanged != null) OnSelectedAnnotationChanged(null, null);
                    Invalidate();
                    return;
                }
                int hitIm = HitTestImageAnnotation(e.Location, pr);
                if (hitIm >= 0)
                {
                    _selImageIdx = hitIm;
                    _selTextIdx = -1;
                    _selSymIdx = -1;
                    _selStrokeIdx = -1;
                    _selWhiteoutIdx = -1;
                    _annotBeforeSnap = _state.Clone();
                    _draggingImage = true;
                    _dragStartPts = ScreenToPdfPt(e.Location, pr);
                    _dragOrigImgRect = _state.Annotations.Images[hitIm].GetBoundsPts();
                    _dragOrigX = _state.Annotations.Images[hitIm].XPts;
                    _dragOrigY2 = _state.Annotations.Images[hitIm].YPts;
                    Capture = true;
                    if (OnImageSelected != null) OnImageSelected(_state.Annotations.Images[hitIm]);
                    Invalidate();
                    return;
                }
                int hitWo = HitTestWhiteoutAnnotation(e.Location, pr);
                if (hitWo >= 0)
                {
                    _selWhiteoutIdx = hitWo;
                    _selTextIdx = -1;
                    _selSymIdx = -1;
                    _selStrokeIdx = -1;
                    _selImageIdx = -1;
                    _annotBeforeSnap = _state.Clone();
                    _draggingWhiteout = true;
                    _dragStartPts = ScreenToPdfPt(e.Location, pr);
                    _dragOrigWoRect = _state.Annotations.Whiteouts[hitWo].GetBoundsPts();
                    _dragOrigX = _state.Annotations.Whiteouts[hitWo].XPts;
                    _dragOrigY2 = _state.Annotations.Whiteouts[hitWo].YPts;
                    Capture = true;
                    if (OnWhiteoutSelected != null) OnWhiteoutSelected(_state.Annotations.Whiteouts[hitWo]);
                    Invalidate();
                    return;
                }
                if (hitSt >= 0)
                {
                    _selStrokeIdx = hitSt;
                    _selTextIdx = -1;
                    _selSymIdx = -1;
                    _selWhiteoutIdx = -1;
                    _selImageIdx = -1;
                    _annotBeforeSnap = _state.Clone();
                    _draggingStroke = true;
                    _dragStartPts = ScreenToPdfPt(e.Location, pr);
                    _dragOrigStrokePts = new List<PointF>(_state.Annotations.Strokes[hitSt].Points);
                    Capture = true;
                    if (OnSelectedAnnotationChanged != null) OnSelectedAnnotationChanged(null, null);
                    Invalidate();
                    return;
                }
                if (_selTextIdx >= 0 || _selSymIdx >= 0 || _selStrokeIdx >= 0 || _selWhiteoutIdx >= 0 || _selImageIdx >= 0)
                {
                    _selTextIdx = -1;
                    _selSymIdx = -1;
                    _selStrokeIdx = -1;
                    _selWhiteoutIdx = -1;
                    _selImageIdx = -1;
                    if (OnSelectedAnnotationChanged != null) OnSelectedAnnotationChanged(null, null);
                }
            }

            int hit = HitTestLine(e.Location, pr);

            if (e.Button == MouseButtons.Right)
            {
                int rHitT = HitTestTextAnnotation(e.Location, pr);
                if (rHitT >= 0) { SetSingleSelection(rHitT, -1, -1, -1, -1); DeleteSelectedAnnotation(); return; }
                int rHitS = HitTestSymbolAnnotation(e.Location, pr);
                if (rHitS >= 0) { SetSingleSelection(-1, rHitS, -1, -1, -1); DeleteSelectedAnnotation(); return; }
                int rHitSt = HitTestStrokeAnnotation(e.Location, pr, false, false);
                if (rHitSt >= 0) { SetSingleSelection(-1, -1, rHitSt, -1, -1); DeleteSelectedAnnotation(); return; }
                int rHitIm = HitTestImageAnnotation(e.Location, pr);
                if (rHitIm >= 0)
                {
                    SetSingleSelection(-1, -1, -1, -1, rHitIm);
                    if (OnImageSelected != null) OnImageSelected(_state.Annotations.Images[rHitIm]);
                    Invalidate();
                    _imgCtxMenu.Show(this, e.Location);
                    return;
                }
                int rHitWo = HitTestWhiteoutAnnotation(e.Location, pr);
                if (rHitWo >= 0) { SetSingleSelection(-1, -1, -1, rHitWo, -1); DeleteSelectedAnnotation(); return; }
                if (hit >= 0 && OnDeleteLine != null)
                {
                    if (_selCutIdx == hit)
                    {
                        _selCutIdx = -1;
                        _selCutDelRect = RectangleF.Empty;
                    }
                    else if (_selCutIdx > hit)
                    {
                        _selCutIdx--;
                    }
                    OnDeleteLine(hit);
                    _hoverIndex = -1;
                    Cursor = Cursors.Default;
                }
                return;
            }

            if (e.Button == MouseButtons.Left && (_tool == AnnotationTool.None || _tool == AnnotationTool.SelectCut))
            {
                if (hit >= 0)
                {
                    SelectCutIndex(hit);
                    _dragIndex = hit;
                    _dragOrigY = _state.Cuts[hit];
                    Capture = true;
                    Cursor = Cursors.SizeNS;
                    if (OnSelectedAnnotationChanged != null) OnSelectedAnnotationChanged(null, null);
                    Invalidate();
                    return;
                }
                if (_selCutIdx >= 0)
                {
                    _selCutIdx = -1;
                    _selCutDelRect = RectangleF.Empty;
                    Invalidate();
                }
            }
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (_source == null || e.Button != MouseButtons.Left || _cropMode || _tool == AnnotationTool.SplitLine) return;
            var pr = GetPageRect();
            int hitT = HitTestTextAnnotation(e.Location, pr);
            if (hitT >= 0)
            {
                _annotBeforeSnap = _state.Clone();
                BeginInlineTextEdit(hitT);
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_cropDragHandle != CropHandle.None)
            {
                int cs = _cropDragSlice;
                var before = _cropBeforeSnap;
                CropInsets newC = (cs >= 0 && cs < _state.SliceCrops.Count) ? _state.SliceCrops[cs] : new CropInsets();
                _cropDragHandle = CropHandle.None;
                _cropDragSlice = -1;
                _cropBeforeSnap = null;
                Capture = false;
                if (before != null && OnCropCommit != null)
                    OnCropCommit(before, cs, newC, CropAll);
                Invalidate();
                return;
            }
            if (_selectingArea)
            {
                _selectingArea = false;
                Capture = false;
                RectangleF pdfRect;
                PointF[] normPoly = null;
                bool isEllipse = (_areaShape == AreaSelectShape.Round);

                if (_areaShape == AreaSelectShape.Lasso && _lassoPts.Count >= 3)
                {
                    float minX = _lassoPts[0].X, maxX = _lassoPts[0].X, minY = _lassoPts[0].Y, maxY = _lassoPts[0].Y;
                    for (int i = 1; i < _lassoPts.Count; i++)
                    {
                        if (_lassoPts[i].X < minX) minX = _lassoPts[i].X;
                        if (_lassoPts[i].X > maxX) maxX = _lassoPts[i].X;
                        if (_lassoPts[i].Y < minY) minY = _lassoPts[i].Y;
                        if (_lassoPts[i].Y > maxY) maxY = _lassoPts[i].Y;
                    }
                    float rw = Math.Max(1f, maxX - minX);
                    float rh = Math.Max(1f, maxY - minY);
                    pdfRect = new RectangleF(minX, minY, rw, rh);
                    normPoly = new PointF[_lassoPts.Count];
                    for (int i = 0; i < _lassoPts.Count; i++)
                        normPoly[i] = new PointF((_lassoPts[i].X - minX) / rw, (_lassoPts[i].Y - minY) / rh);
                }
                else
                {
                    float rx = Math.Min(_areaStartPts.X, _areaCurPts.X);
                    float ry = Math.Min(_areaStartPts.Y, _areaCurPts.Y);
                    float rw = Math.Abs(_areaCurPts.X - _areaStartPts.X);
                    float rh = Math.Abs(_areaCurPts.Y - _areaStartPts.Y);
                    pdfRect = new RectangleF(rx, ry, rw, rh);
                }
                _lassoPts.Clear();

                if (pdfRect.Width >= 4f && pdfRect.Height >= 4f && HighResRegionCapturerForPage != null)
                {
                    // Keep visible Photoshop-style marching-ants marquee locked on screen until Esc / new tool / new drag!
                    _hasPersistedSel = true;
                    _persistedSelRect = pdfRect;
                    _persistedSelIsEllipse = isEllipse;
                    _persistedSelNormPoly = normPoly;
                    _antsOffset = 0f;
                    if (_antsTimer != null && !_antsTimer.Enabled) _antsTimer.Start();

                    Bitmap snip = HighResRegionCapturerForPage(_pageIndex, pdfRect);
                    if (snip != null)
                    {
                        bool isUniform;
                        Color srcBg = AnnotationRenderer.SamplePerimeterBgColor(snip, out isUniform);
                        bool isSig = AnnotationRenderer.DetectLikelySignature(snip, srcBg, isUniform);
                        var clip = new ImageAnnotation
                        {
                            XPts = pdfRect.X,
                            YPts = pdfRect.Y,
                            WidthPts = pdfRect.Width,
                            HeightPts = pdfRect.Height,
                            RawBitmap = snip,
                            IsEllipse = isEllipse,
                            NormClipPolygon = normPoly,
                            BlendMode = _imgBlendMode,
                            BlendTolerance = _imgBlendTolerance,
                            FeatherPx = _imgFeatherPx,
                            SourceBgColor = srcBg,
                            TargetBgColor = srcBg,
                            IsSignature = isSig
                        };
                        if (_areaAutoCut && _state.Annotations != null)
                        {
                            var before = _state.Clone();
                            _state.Annotations.Whiteouts.Add(new WhiteoutRect
                            {
                                XPts = pdfRect.X,
                                YPts = pdfRect.Y,
                                WidthPts = pdfRect.Width,
                                HeightPts = pdfRect.Height,
                                Color = srcBg
                            });
                            if (OnAnnotationCommit != null) OnAnnotationCommit(before);
                        }
                        if (OnAreaCopied != null) OnAreaCopied(clip, _areaAutoCut);
                    }
                }
                else
                {
                    ClearPersistedAreaSelection();
                }
                Invalidate();
                return;
            }
            if (_rotatingImage)
            {
                var before = _annotBeforeSnap;
                bool rotChanged = false;
                if (_selImageIdx >= 0 && _state.Annotations != null && _selImageIdx < _state.Annotations.Images.Count)
                {
                    var im = _state.Annotations.Images[_selImageIdx];
                    rotChanged = Math.Abs(im.RotationDeg - _rotOrigDeg) >= 0.05f;
                    if (OnImageRotationChanged != null) OnImageRotationChanged(im.RotationDeg);
                }
                _rotatingImage = false;
                _annotBeforeSnap = null;
                Capture = false;
                if (rotChanged && before != null && OnAnnotationCommit != null) OnAnnotationCommit(before);
                Invalidate();
                return;
            }
            if (_draggingImage || _resizingImgCorner >= 0)
            {
                var before = _annotBeforeSnap;
                bool imChanged = false;
                if (_selImageIdx >= 0 && _state.Annotations != null && _selImageIdx < _state.Annotations.Images.Count)
                {
                    var im = _state.Annotations.Images[_selImageIdx];
                    var curR = im.GetBoundsPts();
                    imChanged = Math.Abs(curR.X - _dragOrigImgRect.X) > 0.25f ||
                                Math.Abs(curR.Y - _dragOrigImgRect.Y) > 0.25f ||
                                Math.Abs(curR.Width - _dragOrigImgRect.Width) > 0.25f ||
                                Math.Abs(curR.Height - _dragOrigImgRect.Height) > 0.25f;
                    // Seamless Auto-Adapt: when dropped/resized in BgMatch mode, immediately sample new page BG underneath!
                    if (imChanged && im.BlendMode == ImageBlendMode.BgMatch)
                    {
                        im.TargetBgColor = SampleAutoBgBehindPdfRect(curR);
                        im.InvalidateCache();
                    }
                }
                _draggingImage = false;
                _resizingImgCorner = -1;
                _annotBeforeSnap = null;
                Capture = false;
                if (imChanged && before != null && OnAnnotationCommit != null) OnAnnotationCommit(before);
                Invalidate();
                return;
            }
            if (_drawingWhiteout && _activeWhiteout != null)
            {
                var before = _annotBeforeSnap;
                var wo = _activeWhiteout;
                _drawingWhiteout = false;
                _activeWhiteout = null;
                _annotBeforeSnap = null;
                Capture = false;
                if (wo.WidthPts < 3f || wo.HeightPts < 3f)
                {
                    _state.Annotations.Whiteouts.Remove(wo);
                    _selWhiteoutIdx = -1;
                }
                else
                {
                    if (_eraserAutoBg)
                    {
                        var pr2 = GetPageRect();
                        var srF = PdfRectToScreenRect(wo.GetBoundsPts(), pr2);
                        var sampleR = Rectangle.FromLTRB(
                            (int)Math.Floor(srF.Left) - 10, (int)Math.Floor(srF.Top) - 10,
                            (int)Math.Ceiling(srF.Right) + 10, (int)Math.Ceiling(srF.Bottom) + 10);
                        wo.Color = SampleAutoBgAtScreenRect(sampleR, pr2, true);
                    }
                    SetSingleSelection(-1, -1, -1, _state.Annotations.Whiteouts.IndexOf(wo), -1);
                    if (before != null && OnAnnotationCommit != null) OnAnnotationCommit(before);
                    if (OnWhiteoutSelected != null) OnWhiteoutSelected(wo);
                }
                Invalidate();
                return;
            }
            if (_draggingWhiteout || _resizingWoCorner >= 0)
            {
                var before = _annotBeforeSnap;
                bool woChanged = false;
                if (_selWhiteoutIdx >= 0 && _state.Annotations != null && _selWhiteoutIdx < _state.Annotations.Whiteouts.Count)
                {
                    var curR = _state.Annotations.Whiteouts[_selWhiteoutIdx].GetBoundsPts();
                    woChanged = Math.Abs(curR.X - _dragOrigWoRect.X) > 0.3f ||
                                Math.Abs(curR.Y - _dragOrigWoRect.Y) > 0.3f ||
                                Math.Abs(curR.Width - _dragOrigWoRect.Width) > 0.3f ||
                                Math.Abs(curR.Height - _dragOrigWoRect.Height) > 0.3f;
                }
                _draggingWhiteout = false;
                _resizingWoCorner = -1;
                _annotBeforeSnap = null;
                Capture = false;
                if (woChanged && before != null && OnAnnotationCommit != null) OnAnnotationCommit(before);
                Invalidate();
                return;
            }
            if (_activeStroke != null)
            {
                var before = _annotBeforeSnap;
                int finishedIdx = _state.Annotations.Strokes.IndexOf(_activeStroke);
                bool wasHi = _activeStroke.IsHighlighter;
                _activeStroke = null;
                _annotBeforeSnap = null;
                Capture = false;
                if (before != null && OnAnnotationCommit != null)
                    OnAnnotationCommit(before);
                // Auto-select just-drawn Highlighter so user can immediately fine-tune Opacity/Color in real time!
                if (wasHi && finishedIdx >= 0)
                {
                    SetSingleSelection(-1, -1, finishedIdx, -1, -1);
                }
                Invalidate();
                return;
            }
            if (_isErasing)
            {
                var before = _annotBeforeSnap;
                bool changed = _eraserChangedAny;
                _isErasing = false;
                _eraserChangedAny = false;
                _annotBeforeSnap = null;
                Capture = false;
                if (changed && before != null && OnAnnotationCommit != null)
                    OnAnnotationCommit(before);
                Invalidate();
                return;
            }
            if (_draggingText || _draggingSym || _draggingStroke || _resizingSym)
            {
                var before = _annotBeforeSnap;
                bool moved = false;
                if (_draggingText && _selTextIdx >= 0 && _state.Annotations != null && _selTextIdx < _state.Annotations.Texts.Count)
                {
                    var ta = _state.Annotations.Texts[_selTextIdx];
                    moved = Math.Abs(ta.XPts - _dragOrigX) > 0.3f || Math.Abs(ta.YPts - _dragOrigY2) > 0.3f;
                }
                else if (_draggingSym && _selSymIdx >= 0 && _state.Annotations != null && _selSymIdx < _state.Annotations.Symbols.Count)
                {
                    var sym = _state.Annotations.Symbols[_selSymIdx];
                    moved = Math.Abs(sym.XPts - _dragOrigX) > 0.3f || Math.Abs(sym.YPts - _dragOrigY2) > 0.3f;
                }
                else if (_draggingStroke && _selStrokeIdx >= 0 && _state.Annotations != null && _selStrokeIdx < _state.Annotations.Strokes.Count && _dragOrigStrokePts != null && _dragOrigStrokePts.Count > 0)
                {
                    var st = _state.Annotations.Strokes[_selStrokeIdx];
                    if (st.Points.Count > 0)
                        moved = Math.Abs(st.Points[0].X - _dragOrigStrokePts[0].X) > 0.3f || Math.Abs(st.Points[0].Y - _dragOrigStrokePts[0].Y) > 0.3f;
                }
                else if (_resizingSym && _selSymIdx >= 0 && _state.Annotations != null && _selSymIdx < _state.Annotations.Symbols.Count)
                {
                    moved = Math.Abs(_state.Annotations.Symbols[_selSymIdx].SizePts - _dragOrigSize) > 0.3f;
                }
                _draggingText = false;
                _draggingSym = false;
                _draggingStroke = false;
                _dragOrigStrokePts = null;
                _resizingSym = false;
                _annotBeforeSnap = null;
                Capture = false;
                if (moved && before != null && OnAnnotationCommit != null)
                    OnAnnotationCommit(before);
                Invalidate();
                return;
            }
            if (_dragIndex >= 0)
            {
                int idx = _dragIndex;
                double origY = _dragOrigY;
                double newY = (idx < _state.Cuts.Count) ? _state.Cuts[idx] : origY;
                _dragIndex = -1;
                Capture = false;
                if (OnMoveLineCommit != null) OnMoveLineCommit(idx, origY, newY);
                Invalidate();
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if ((ModifierKeys & Keys.Control) == Keys.Control)
            {
                if (OnWheelZoom != null) OnWheelZoom(e.Delta);
            }
            else if ((ModifierKeys & Keys.Shift) == Keys.Shift)
            {
                if (OnWheelHScroll != null) OnWheelHScroll(e.Delta);
            }
            else
            {
                if (OnWheelScroll != null) OnWheelScroll(e.Delta);
            }
        }

        private List<double> BuildSortedBounds()
        {
            return BuildSortedBoundsFor(_state, _pdfH);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            _activeButtons.Clear();
            _selDeleteRect = RectangleF.Empty;
            _selResizeRect = RectangleF.Empty;
            _selCutDelRect = RectangleF.Empty;
            _rotHandleCenterPt = PointF.Empty;
            for (int ci = 0; ci < 4; ci++) { _selWoCorners[ci] = RectangleF.Empty; _selImgCorners[ci] = RectangleF.Empty; _selImgCornerPts[ci] = PointF.Empty; }

            if (_slots.Count == 0)
            {
                DrawEmptyState(g);
                return;
            }

            int firstVis, lastVis;
            FindVisibleSlotRange(out firstVis, out lastVis);
            if (firstVis < 0) return;

            for (int si = firstVis; si <= lastVis; si++)
            {
                var sl = _slots[si];
                var pr = GetPageRectForSlot(sl);
                if (pr.IsEmpty) continue;
                var st = GetStateForPage(sl.PageIndex);
                bool isEditPage = (sl.PageIndex == _pageIndex);
                PaintPageSlot(g, sl, st, pr, isEditPage);
            }

            // Hover tooltip for slice pill buttons
            if (_hoverBtnKind != SliceBtnKind.None && _hoverBtnSlice >= 0)
            {
                string tip = "";
                if (_hoverBtnKind == SliceBtnKind.RotateCCW) tip = "Rotate 90° Anti-Clockwise (Left)";
                else if (_hoverBtnKind == SliceBtnKind.RotateCW) tip = "Rotate 90° Clockwise (Right)";
                else if (_hoverBtnKind == SliceBtnKind.Delete) tip = "Delete Section #" + (_hoverBtnSlice + 1) + " (Warning)";
                else if (_hoverBtnKind == SliceBtnKind.Restore) tip = "Restore Section #" + (_hoverBtnSlice + 1);

                var sz = g.MeasureString(tip, _tagFont);
                float tx = Math.Max(6, Math.Min(ClientSize.Width - sz.Width - 18, _hoverMouseX - sz.Width * 0.5f));
                float ty = Math.Max(6, _hoverMouseY - 30);
                DrawPill(g, tx, ty, tip, _badgeBg, Brushes.White, _tagFont);
            }
        }

        private void PaintPageSlot(Graphics g, PageLayoutSlot sl, PageEditState st, Rectangle pr, bool isEditPage)
        {
            int visLeft = Math.Max(0, pr.Left);
            int visTop = Math.Max(0, pr.Top);
            int visRight = Math.Min(ClientSize.Width, pr.Right);
            int visBottom = Math.Min(ClientSize.Height, pr.Bottom);

            // Clipped drop shadow & crisp white paper background
            if (visRight > visLeft && visBottom > visTop)
            {
                g.FillRectangle(_shadowBrush, visLeft + 3, visTop + 4, visRight - visLeft, visBottom - visTop);
                g.FillRectangle(_paperBrush, visLeft, visTop, visRight - visLeft, visBottom - visTop);
            }

            var bounds = BuildSortedBoundsFor(st, sl.PdfH);
            int sliceCount = bounds.Count - 1;
            bool isDragging = isEditPage && _dragIndex >= 0;

            if (visRight > visLeft && visBottom > visTop)
            {
                if (TileDrawer == null || sl.Source == null)
                {
                    // Instant zero-blank progressive skeleton while tall page or tiles initialize off UI thread
                    string skel = sl.TiledBuildFailed
                        ? ("Page " + (sl.PageIndex + 1) + " preview unavailable")
                        : ("Loading page " + (sl.PageIndex + 1) + "…");
                    var sSz = g.MeasureString(skel, _badgeFont);
                    float sx0 = (visLeft + visRight - sSz.Width) * 0.5f;
                    float sy0 = (visTop + visBottom - sSz.Height) * 0.5f;
                    if (visBottom - visTop > 40)
                        g.DrawString(skel, _badgeFont, _skelTextBrush, sx0, sy0);
                }
                else
                {
                    for (int s = 0; s < sliceCount; s++)
                    {
                        double syTopPts = bounds[s];
                        double syBotPts = bounds[s + 1];
                        float sScreenTop = (float)(pr.Top + syTopPts * (pr.Height / Math.Max(1.0, sl.PdfH)));
                        float sScreenBot = (float)(pr.Top + syBotPts * (pr.Height / Math.Max(1.0, sl.PdfH)));
                        int sClipTop = (int)Math.Max(visTop, Math.Floor(sScreenTop));
                        int sClipBot = (int)Math.Min(visBottom, Math.Ceiling(sScreenBot));
                        if (sClipBot <= sClipTop) continue;

                        int rot = (!isDragging && s < st.SliceRotations.Count) ? st.SliceRotations[s] : 0;
                        bool isDel = (!isDragging && s < st.SliceDeleted.Count) && st.SliceDeleted[s];

                        if (rot == 0)
                        {
                            bool drewAny = DrawTilesInRange(g, sl, pr, visLeft, visRight, sClipTop, sClipBot, false);
                            if (!drewAny && sClipBot - sClipTop > 40)
                            {
                                string skel = "Page " + (sl.PageIndex + 1);
                                var sSz = g.MeasureString(skel, _badgeFont);
                                g.DrawString(skel, _badgeFont, _skelTextBrush,
                                    (visLeft + visRight - sSz.Width) * 0.5f, (sClipTop + sClipBot - sSz.Height) * 0.5f);
                            }
                        }
                        else
                        {
                            float sliceH = Math.Max(1f, sScreenBot - sScreenTop);
                            float sliceW = Math.Max(1f, pr.Width);
                            var gs = g.Save();
                            g.SetClip(new Rectangle(visLeft, sClipTop, visRight - visLeft, sClipBot - sClipTop));
                            g.FillRectangle(_matteBrush, visLeft, sClipTop, visRight - visLeft, sClipBot - sClipTop);

                            float cx = pr.Left + sliceW * 0.5f;
                            float cy = sScreenTop + sliceH * 0.5f;
                            float fit = (rot == 90 || rot == 270)
                                ? Math.Min(sliceW / sliceH, sliceH / sliceW) * 0.96f
                                : 1.0f;

                            g.TranslateTransform(cx, cy);
                            g.RotateTransform(rot);
                            if (fit != 1.0f) g.ScaleTransform(fit, fit);
                            g.TranslateTransform(-cx, -cy);
                            g.InterpolationMode = InterpolationMode.Bilinear;

                            DrawTilesInRange(g, sl, pr, pr.Left, pr.Right, (int)Math.Floor(sScreenTop), (int)Math.Ceiling(sScreenBot), true);
                            g.Restore(gs);
                        }

                        if (isDel)
                        {
                            var delRect = new Rectangle(visLeft, sClipTop, visRight - visLeft, sClipBot - sClipTop);
                            g.FillRectangle(_delOverlay, delRect);
                            g.FillRectangle(_delHatch, delRect);
                            if (sClipBot - sClipTop >= 40)
                            {
                                float midY = (sClipTop + sClipBot) * 0.5f;
                                string msg = "DELETED — Excluded from Output";
                                var sz = g.MeasureString(msg, _badgeFont);
                                DrawPill(g, (visLeft + visRight - sz.Width - 12) * 0.5f, midY - sz.Height * 0.5f - 2,
                                    msg, _delBannerBg, Brushes.White, _badgeFont);
                            }
                        }
                    }
                }
            }

            g.CompositingMode = CompositingMode.SourceOver;

            // Crisp page border
            using (var border = new Pen(Color.FromArgb(148, 163, 184), 1f))
            {
                if (pr.Top >= -1 && pr.Top <= ClientSize.Height)
                    g.DrawLine(border, visLeft - 1, pr.Top - 1, visRight, pr.Top - 1);
                if (pr.Bottom >= 0 && pr.Bottom <= ClientSize.Height + 1)
                    g.DrawLine(border, visLeft - 1, pr.Bottom, visRight, pr.Bottom);
                if (pr.Left >= -1 && pr.Left <= ClientSize.Width)
                    g.DrawLine(border, pr.Left - 1, visTop - 1, pr.Left - 1, visBottom);
                if (pr.Right >= 0 && pr.Right <= ClientSize.Width + 1)
                    g.DrawLine(border, pr.Right, visTop - 1, pr.Right, visBottom);
            }

            g.SmoothingMode = SmoothingMode.AntiAlias;

            // Annotations on every visible page
            if (st.Annotations != null && st.Annotations.HasAny && visRight > visLeft && visBottom > visTop)
            {
                double sx = pr.Width / Math.Max(1.0, sl.PdfW);
                double sy = pr.Height / Math.Max(1.0, sl.PdfH);
                float avgScale = (float)((sx + sy) * 0.5);
                var ags = g.Save();
                g.SetClip(new Rectangle(visLeft, visTop, visRight - visLeft, visBottom - visTop));

                if (st.Annotations.HasErasers)
                    AnnotationRenderer.DrawErasersOnGraphics(g, st.Annotations, 0, 0, pr.Left, pr.Top, sx, sy);

                if (st.Annotations.Images != null && st.Annotations.Images.Count > 0)
                    AnnotationRenderer.DrawImagesOnGraphics(g, st.Annotations, 0, 0, pr.Left, pr.Top, sx, sy,
                        isEditPage && (_draggingImage || _resizingImgCorner >= 0 || _rotatingImage));

                bool hasHi = false;
                for (int i = 0; i < st.Annotations.Strokes.Count; i++)
                {
                    if (st.Annotations.Strokes[i].IsHighlighter && !st.Annotations.Strokes[i].IsEraser) { hasHi = true; break; }
                }
                if (hasHi)
                    DrawMultiplyHighlightersOnCanvas(g, sl, st, pr, bounds, visLeft, visTop, visRight, visBottom, sx, sy, avgScale, isDragging);

                AnnotationRenderer.DrawOnGraphics(g, st.Annotations, 0, 0, pr.Left, pr.Top, sx, sy, isEditPage ? _editingTextIdx : -1, hasHi, true);
                g.Restore(ags);

                // Selection box + handles + rotate lollipop ONLY on active edit page
                if (isEditPage)
                {
                    for (int ci = 0; ci < 4; ci++) { _selWoCorners[ci] = RectangleF.Empty; _selImgCorners[ci] = RectangleF.Empty; _selImgCornerPts[ci] = PointF.Empty; }
                    if (_editingTextIdx < 0 && _selTextIdx >= 0 && _selTextIdx < st.Annotations.Texts.Count)
                    {
                        var ta = st.Annotations.Texts[_selTextIdx];
                        var sr = PdfRectToScreenRect(ta.MeasureBoundsPts(g), pr);
                        sr.Inflate(4, 3);
                        g.DrawRectangle(_selDashPen, sr.X, sr.Y, sr.Width, sr.Height);
                        DrawSelDeleteBtn(g, sr.Right, sr.Top);
                    }
                    else if (_selSymIdx >= 0 && _selSymIdx < st.Annotations.Symbols.Count)
                    {
                        var sym = st.Annotations.Symbols[_selSymIdx];
                        var sr = PdfRectToScreenRect(sym.GetBoundsPts(), pr);
                        sr.Inflate(4, 4);
                        g.DrawRectangle(_selDashPen, sr.X, sr.Y, sr.Width, sr.Height);
                        DrawSelDeleteBtn(g, sr.Right, sr.Top);
                        var hr = new RectangleF(sr.Right - 4.5f, sr.Bottom - 4.5f, 9f, 9f);
                        g.FillRectangle(_selHandleBrush, hr);
                        g.DrawRectangle(_selHandlePen, hr.X, hr.Y, hr.Width, hr.Height);
                        _selResizeRect = new RectangleF(hr.X - 4, hr.Y - 4, hr.Width + 8, hr.Height + 8);
                    }
                    else if (_selImageIdx >= 0 && _selImageIdx < st.Annotations.Images.Count)
                    {
                        DrawSelectedImageOverlay(g, st.Annotations.Images[_selImageIdx], pr);
                    }
                    else if (_selWhiteoutIdx >= 0 && _selWhiteoutIdx < st.Annotations.Whiteouts.Count)
                    {
                        var wo = st.Annotations.Whiteouts[_selWhiteoutIdx];
                        var sr = PdfRectToScreenRect(wo.GetBoundsPts(), pr);
                        g.DrawRectangle(_selDashPen, sr.X, sr.Y, sr.Width, sr.Height);
                        DrawCornerDot(g, sr.Left, sr.Top);
                        DrawCornerDot(g, sr.Right, sr.Top);
                        DrawCornerDot(g, sr.Right, sr.Bottom);
                        DrawCornerDot(g, sr.Left, sr.Bottom);
                        _selWoCorners[0] = new RectangleF(sr.Left - 7, sr.Top - 7, 14, 14);
                        _selWoCorners[1] = new RectangleF(sr.Right - 7, sr.Top - 7, 14, 14);
                        _selWoCorners[2] = new RectangleF(sr.Right - 7, sr.Bottom - 7, 14, 14);
                        _selWoCorners[3] = new RectangleF(sr.Left - 7, sr.Bottom - 7, 14, 14);
                        DrawSelDeleteBtn(g, sr.Right + 9f, sr.Top - 9f);
                    }
                    else if (_selStrokeIdx >= 0 && _selStrokeIdx < st.Annotations.Strokes.Count)
                    {
                        var strk = st.Annotations.Strokes[_selStrokeIdx];
                        var sbPts = strk.GetBoundsPts();
                        if (!sbPts.IsEmpty)
                        {
                            var sr = PdfRectToScreenRect(sbPts, pr);
                            sr.Inflate(2, 2);
                            g.DrawRectangle(_selDashPen, sr.X, sr.Y, sr.Width, sr.Height);
                            DrawCornerDot(g, sr.Left, sr.Top);
                            DrawCornerDot(g, sr.Left, sr.Bottom);
                            DrawCornerDot(g, sr.Right, sr.Bottom);
                            DrawSelDeleteBtn(g, sr.Right, sr.Top);
                        }
                    }
                }
            }

            if (isEditPage)
            {
                // Persistent Copied Area Marquee
                if (!_selectingArea && _hasPersistedSel && _persistedSelRect.Width > 1f && _persistedSelRect.Height > 1f)
                {
                    var sr = PdfRectToScreenRect(_persistedSelRect, pr);
                    using (var mFill = new SolidBrush(Color.FromArgb(18, 37, 99, 235)))
                    using (var wPen = new Pen(Color.FromArgb(230, 255, 255, 255), 1.8f))
                    using (var bPen = new Pen(Color.FromArgb(235, 37, 99, 235), 1.6f) { DashStyle = DashStyle.Custom, DashPattern = new float[] { 4f, 4f }, DashOffset = _antsOffset })
                    {
                        if (_persistedSelNormPoly != null && _persistedSelNormPoly.Length >= 3)
                        {
                            var pts = new PointF[_persistedSelNormPoly.Length];
                            for (int i = 0; i < pts.Length; i++)
                                pts[i] = new PointF(sr.X + _persistedSelNormPoly[i].X * sr.Width, sr.Y + _persistedSelNormPoly[i].Y * sr.Height);
                            g.FillPolygon(mFill, pts);
                            g.DrawPolygon(wPen, pts);
                            g.DrawPolygon(bPen, pts);
                        }
                        else if (_persistedSelIsEllipse)
                        {
                            g.FillEllipse(mFill, sr);
                            g.DrawEllipse(wPen, sr);
                            g.DrawEllipse(bPen, sr);
                        }
                        else
                        {
                            g.FillRectangle(mFill, sr);
                            g.DrawRectangle(wPen, sr.X, sr.Y, sr.Width, sr.Height);
                            g.DrawRectangle(bPen, sr.X, sr.Y, sr.Width, sr.Height);
                        }
                    }
                    string badge = _areaAutoCut
                        ? "✓ Cut & Copied  •  Ctrl+V: Paste  •  Esc: Clear"
                        : "✓ Copied  •  Ctrl+V: Paste  •  Esc: Clear";
                    DrawPill(g, Math.Max(4, sr.Left), Math.Max(4, sr.Top - 22), badge, _badgeBg, Brushes.White, _tagFont);
                }

                // Live SelectArea marquee preview
                if (_selectingArea)
                {
                    using (var mFill = new SolidBrush(Color.FromArgb(30, 37, 99, 235)))
                    using (var mPen = new Pen(Color.FromArgb(220, 37, 99, 235), 1.6f) { DashStyle = DashStyle.Dash, DashPattern = new float[] { 4f, 3f } })
                    {
                        if (_areaShape == AreaSelectShape.Lasso && _lassoPts.Count >= 2)
                        {
                            var pts = new PointF[_lassoPts.Count];
                            for (int i = 0; i < _lassoPts.Count; i++)
                            {
                                var p = PdfRectToScreenRect(new RectangleF(_lassoPts[i].X, _lassoPts[i].Y, 0, 0), pr);
                                pts[i] = new PointF(p.X, p.Y);
                            }
                            if (pts.Length >= 3) g.FillPolygon(mFill, pts);
                            g.DrawPolygon(mPen, pts);
                        }
                        else
                        {
                            float rx = Math.Min(_areaStartPts.X, _areaCurPts.X);
                            float ry = Math.Min(_areaStartPts.Y, _areaCurPts.Y);
                            float rw = Math.Abs(_areaCurPts.X - _areaStartPts.X);
                            float rh = Math.Abs(_areaCurPts.Y - _areaStartPts.Y);
                            var sr = PdfRectToScreenRect(new RectangleF(rx, ry, rw, rh), pr);
                            if (sr.Width > 1 && sr.Height > 1)
                            {
                                if (_areaShape == AreaSelectShape.Round)
                                {
                                    g.FillEllipse(mFill, sr);
                                    g.DrawEllipse(mPen, sr);
                                }
                                else
                                {
                                    g.FillRectangle(mFill, sr);
                                    g.DrawRectangle(mPen, sr.X, sr.Y, sr.Width, sr.Height);
                                }
                                string dim = string.Format(CultureInfo.InvariantCulture, "{0:0.0} × {1:0.0} mm  •  Release to Copy",
                                    rw * PT_TO_MM, rh * PT_TO_MM);
                                DrawPill(g, sr.Left, Math.Max(4, sr.Top - 21), dim, _badgeBg, Brushes.White, _tagFont);
                            }
                        }
                    }
                }

                // External Image drag-and-drop overlay
                if (_extImgHover)
                {
                    using (var db = new SolidBrush(Color.FromArgb(14, 37, 99, 235)))
                    using (var dp = new Pen(Color.FromArgb(200, 37, 99, 235), 2.5f) { DashStyle = DashStyle.Dash })
                    {
                        g.FillRectangle(db, ClientRectangle);
                        g.DrawRectangle(dp, 3, 3, Math.Max(1, ClientSize.Width - 7), Math.Max(1, ClientSize.Height - 7));
                    }
                    DrawPill(g, Math.Max(8, _extImgDropPt.X - 60), Math.Max(8, _extImgDropPt.Y - 28),
                        "Drop image here (Auto-Blend)", _badgeBg, Brushes.White, _badgeFont);
                }

                // Live dimension pill while dragging Whiteout Box
                if (_drawingWhiteout && _activeWhiteout != null && _activeWhiteout.WidthPts > 3f && _activeWhiteout.HeightPts > 3f)
                {
                    var sr = PdfRectToScreenRect(_activeWhiteout.GetBoundsPts(), pr);
                    g.DrawRectangle(_selDashPen, sr.X, sr.Y, sr.Width, sr.Height);
                    string dim = string.Format(CultureInfo.InvariantCulture, "{0:0.0} × {1:0.0} mm",
                        _activeWhiteout.WidthPts * PT_TO_MM, _activeWhiteout.HeightPts * PT_TO_MM);
                    DrawPill(g, sr.Left, Math.Max(4, sr.Top - 20), dim, _badgeBg, Brushes.White, _tagFont);
                }
            }

            // Live cursor preview for Eraser & Tick/Cross on hovered page
            if (isEditPage && _hoverOnPage && _hoverPageIndex == sl.PageIndex && !_cropMode && _activeStroke == null &&
                !_drawingWhiteout && !_selectingArea && !_draggingImage && !_rotatingImage && _resizingImgCorner < 0 &&
                !_draggingText && !_draggingSym && !_resizingSym && !_draggingWhiteout)
            {
                float avgScale = (float)(pr.Width / Math.Max(1.0, sl.PdfW));
                if (_tool == AnnotationTool.Eraser)
                {
                    if (IsEyedropperPreviewActive())
                        DrawEyedropperLoupe(g, pr, new Point(_hoverMouseX, _hoverMouseY));
                    else if (_eraserMode == EraserMode.Brush)
                    {
                        float dia = Math.Max(5f, _eraserRadiusPts * avgScale);
                        float half = dia * 0.5f;
                        Color previewCol = _eraserAutoBg ? _liveAutoBgColor : _eraserColor;
                        using (var pFill = new SolidBrush(Color.FromArgb(220, previewCol.R, previewCol.G, previewCol.B)))
                        using (var pBorder = new Pen(Color.FromArgb(210, 37, 99, 235), 1.3f) { DashStyle = DashStyle.Dash })
                        {
                            if (_eraserShape == EraserShape.Square)
                            {
                                g.FillRectangle(pFill, _hoverMouseX - half, _hoverMouseY - half, dia, dia);
                                g.DrawRectangle(pBorder, _hoverMouseX - half, _hoverMouseY - half, dia, dia);
                            }
                            else
                            {
                                g.FillEllipse(pFill, _hoverMouseX - half, _hoverMouseY - half, dia, dia);
                                g.DrawEllipse(pBorder, _hoverMouseX - half, _hoverMouseY - half, dia, dia);
                            }
                        }
                    }
                    else if (_eraserMode == EraserMode.Annot)
                    {
                        float rad = Math.Max(6f, _eraserRadiusPts * 0.7f * avgScale);
                        g.FillEllipse(_eraserFillBrush, _hoverMouseX - rad, _hoverMouseY - rad, rad * 2, rad * 2);
                        g.DrawEllipse(_eraserRingPen, _hoverMouseX - rad, _hoverMouseY - rad, rad * 2, rad * 2);
                    }
                }
                else if (_tool == AnnotationTool.Tick || _tool == AnnotationTool.Cross)
                {
                    float szPx = Math.Max(10f, _stampSizePts * avgScale);
                    Color gc = Color.FromArgb(135, _tool == AnnotationTool.Tick ? _tickColor : _crossColor);
                    AnnotationRenderer.DrawSymbol(g, _tool == AnnotationTool.Tick ? StampSymbolKind.Tick : StampSymbolKind.Cross,
                        _hoverMouseX, _hoverMouseY, szPx, gc);
                }
            }

            // Slice height tags, A4 split hints, aim guide, red cut lines, crop overlays, slice action pills
            DrawSliceHeightTags(g, sl, st, pr, bounds);
            DrawA4SplitHints(g, sl, st, pr, bounds, visLeft, visTop, visRight, visBottom);

            if (_tool == AnnotationTool.SplitLine && _hoverPageIndex == sl.PageIndex &&
                _hoverOnPage && _hoverIndex < 0 && _dragIndex < 0 && _hoverBtnKind == SliceBtnKind.None &&
                _hoverMouseY > pr.Top && _hoverMouseY < pr.Bottom)
            {
                g.DrawLine(_guidePen, visLeft, _hoverMouseY, visRight, _hoverMouseY);
                double yMm = (sl.PdfH > 0 ? (_hoverMouseY - pr.Top) * (sl.PdfH / pr.Height) : 0) * PT_TO_MM;
                DrawPill(g, visLeft + 8, _hoverMouseY - 12,
                    yMm.ToString("0.0", CultureInfo.InvariantCulture) + " mm  •  Click to split",
                    _badgeBg, Brushes.White, _tagFont);
            }

            for (int i = 0; i < st.Cuts.Count; i++)
            {
                float ly = (float)(pr.Top + st.Cuts[i] * (pr.Height / Math.Max(1.0, sl.PdfH)));
                if (ly < -30 || ly > ClientSize.Height + 30) continue;

                bool selected = isEditPage && (i == _selCutIdx);
                bool active = selected || (isEditPage && i == _dragIndex) || (isEditPage && i == _hoverIndex && _dragIndex < 0);
                var pen = active ? _redActivePen : _redPen;

                if (selected)
                {
                    using (var halo = new Pen(Color.FromArgb(90, 37, 99, 235), 5.5f))
                        g.DrawLine(halo, visLeft, ly, visRight, ly);
                }
                g.DrawLine(pen, visLeft, ly, visRight, ly);

                float hr = selected ? 6.0f : (active ? 5.5f : 3.5f);
                if (selected)
                {
                    g.FillEllipse(_selHandleBrush, visLeft - hr, ly - hr, hr * 2, hr * 2);
                    g.DrawEllipse(_selHandlePen, visLeft - hr, ly - hr, hr * 2, hr * 2);
                    g.FillEllipse(_selHandleBrush, visRight - hr, ly - hr, hr * 2, hr * 2);
                    g.DrawEllipse(_selHandlePen, visRight - hr, ly - hr, hr * 2, hr * 2);

                    float dx = Math.Min(ClientSize.Width - 16f, visRight - 22f);
                    float dy = ly;
                    var dr = new RectangleF(dx - 9f, dy - 9f, 18f, 18f);
                    g.FillEllipse(_selDelBrush, dr);
                    using (var xp = new Pen(Color.White, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    {
                        g.DrawLine(xp, dx - 3.6f, dy - 3.6f, dx + 3.6f, dy + 3.6f);
                        g.DrawLine(xp, dx + 3.6f, dy - 3.6f, dx - 3.6f, dy + 3.6f);
                    }
                    _selCutDelRect = new RectangleF(dx - 11f, dy - 11f, 22f, 22f);
                }
                else
                {
                    g.FillEllipse(_handleBrush, visLeft - hr, ly - hr, hr * 2, hr * 2);
                    g.FillEllipse(_handleBrush, visRight - hr, ly - hr, hr * 2, hr * 2);
                }

                if (active)
                {
                    double yMm = st.Cuts[i] * PT_TO_MM;
                    double pct = (sl.PdfH > 0) ? (st.Cuts[i] / sl.PdfH * 100.0) : 0;
                    string msg = (isEditPage && i == _dragIndex)
                        ? string.Format(CultureInfo.InvariantCulture, "↕  {0:0.0} mm  ({1:0}%)", yMm, pct)
                        : (selected
                            ? string.Format(CultureInfo.InvariantCulture, "↕  {0:0.0} mm  •  Del: Delete  •  ↑/↓: Nudge  •  Drag: Adjust", yMm)
                            : string.Format(CultureInfo.InvariantCulture, "↕  {0:0.0} mm  •  Click: Select  •  Drag: Adjust  •  Right-Click: Delete", yMm));
                    float pillY = ly - 26;
                    if (pillY < Math.Max(4, pr.Top + 4)) pillY = ly + 7;
                    DrawPill(g, visLeft + 14, pillY, msg, _badgeBg, Brushes.White, _badgeFont);
                }
            }

            if (!isDragging)
            {
                DrawCropOverlays(g, sl, st, pr, bounds, visLeft, visTop, visRight, visBottom, isEditPage);
                DrawSliceActionPills(g, sl, st, pr, bounds, visTop, visRight, visBottom);
            }
        }

        private void DrawSelectedImageOverlay(Graphics g, ImageAnnotation im, Rectangle pr)
        {
            var cornersPdf = im.GetRotatedCornersPts();
            float sx = (float)(pr.Width / Math.Max(1.0, _pdfW));
            float sy = (float)(pr.Height / Math.Max(1.0, _pdfH));
            var cScr = new PointF[4];
            for (int i = 0; i < 4; i++)
            {
                cScr[i] = new PointF(pr.Left + cornersPdf[i].X * sx, pr.Top + cornersPdf[i].Y * sy);
                _selImgCornerPts[i] = cScr[i];
                _selImgCorners[i] = new RectangleF(cScr[i].X - 10f, cScr[i].Y - 10f, 20f, 20f);
            }

            g.DrawPolygon(_selDashPen, cScr);
            for (int i = 0; i < 4; i++)
                DrawCornerDot(g, cScr[i].X, cScr[i].Y);

            // Top-center rotate lollipop handle (extends 26px along rotated outward -Y normal!)
            double rad = im.RotationDeg * (Math.PI / 180.0);
            float nx = (float)Math.Sin(rad);
            float ny = (float)-Math.Cos(rad);
            float topMidX = (cScr[0].X + cScr[1].X) * 0.5f;
            float topMidY = (cScr[0].Y + cScr[1].Y) * 0.5f;
            float hx = topMidX + nx * 26f;
            float hy = topMidY + ny * 26f;
            _rotHandleCenterPt = new PointF(hx, hy);

            g.DrawLine(_selHandlePen, topMidX, topMidY, hx, hy);
            float hr = (_rotatingImage || _hoverRotHandle) ? 9.5f : 8.5f;
            var hRect = new RectangleF(hx - hr, hy - hr, hr * 2f, hr * 2f);
            g.FillEllipse((_rotatingImage || _hoverRotHandle) ? _rotHoverBg : _selHandleBrush, hRect);
            g.DrawEllipse(_selHandlePen, hRect);
            var rPen = (_rotatingImage || _hoverRotHandle) ? _rotIconWhitePen : _rotIconBluePen;
            var arcR = new RectangleF(hx - 4.2f, hy - 4.2f, 8.4f, 8.4f);
            g.DrawArc(rPen, arcR, -55f, 260f);
            // Tiny arrowhead tip at arc end
            g.DrawLine(rPen, hx + 2.4f, hy - 4.2f, hx + 4.4f, hy - 1.9f);
            g.DrawLine(rPen, hx + 2.4f, hy - 4.2f, hx + 0.1f, hy - 2.3f);

            // Red Delete 'x' chip offset cleanly outside rotated TR corner (never hits rotate handle!)
            float rx = (float)Math.Cos(rad);
            float ry = (float)Math.Sin(rad);
            float delX = cScr[1].X + (rx + nx) * 12f;
            float delY = cScr[1].Y + (ry + ny) * 12f;
            DrawSelDeleteBtn(g, delX, delY);

            if (_rotatingImage)
            {
                string angTxt = string.Format(CultureInfo.InvariantCulture, "{0:0.#}°  •  Ctrl: Fine  •  Shift: 15°",
                    Math.Abs(im.RotationDeg) < 0.05f ? 0f : im.RotationDeg);
                var sz = g.MeasureString(angTxt, _tagFont);
                float px = Math.Max(4f, Math.Min(ClientSize.Width - sz.Width - 16f, hx - sz.Width * 0.5f));
                float py = Math.Max(4f, hy - 28f);
                DrawPill(g, px, py, angTxt, _badgeBg, Brushes.White, _tagFont);
            }
            else if (_resizingImgCorner >= 0)
            {
                var aabb = im.GetRotatedAabbPts();
                string dimTxt = string.Format(CultureInfo.InvariantCulture, "{0:0.0} × {1:0.0} mm",
                    im.WidthPts * PT_TO_MM, im.HeightPts * PT_TO_MM);
                var br = PdfRectToScreenRect(aabb, pr);
                DrawPill(g, Math.Max(4f, br.Left), Math.Max(4f, Math.Min(ClientSize.Height - 24f, br.Bottom + 6f)), dimTxt, _badgeBg, Brushes.White, _tagFont);
            }
        }

        private bool DrawTilesInRange(Graphics g, PageLayoutSlot sl, Rectangle pr, int clipLeft, int clipRight, int clipTop, int clipBot, bool isTransformed)
        {
            if (sl.Source == null || TileDrawer == null) return false;
            if (!isTransformed)
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
            }
            else
            {
                g.CompositingMode = CompositingMode.SourceOver;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            }

            bool drewAny = false;
            foreach (var t in sl.Source.Tiles)
            {
                int tileScreenTop = pr.Top + t.TopPx;
                int tileScreenBot = tileScreenTop + t.HeightPx;
                int drawTop = Math.Max(clipTop, tileScreenTop);
                int drawBot = Math.Min(clipBot, tileScreenBot);
                if (drawBot <= drawTop) continue;

                TileDef curTile = t;
                int cTop = tileScreenTop;
                int dTop = drawTop;
                int dBot = drawBot;
                bool ok = TileDrawer(sl.PageIndex, curTile, sl.WidthPx, bmp =>
                {
                    try
                    {
                        if (bmp.Height == curTile.HeightPx && bmp.Width == sl.WidthPx)
                        {
                            int srcX = Math.Max(0, clipLeft - pr.Left);
                            int srcW = Math.Min(bmp.Width - srcX, clipRight - clipLeft);
                            int srcY = dTop - cTop;
                            int srcH = dBot - dTop;
                            if (srcW > 0 && srcH > 0 && srcY >= 0 && srcY + srcH <= bmp.Height)
                            {
                                var dst = new Rectangle(clipLeft, dTop, srcW, srcH);
                                var srcR = new Rectangle(srcX, srcY, srcW, srcH);
                                g.DrawImage(bmp, dst, srcR, GraphicsUnit.Pixel);
                            }
                        }
                        else
                        {
                            var gsClip = g.Save();
                            g.SetClip(new Rectangle(clipLeft, clipTop, Math.Max(0, clipRight - clipLeft), Math.Max(0, clipBot - clipTop)));
                            var oldInterp = g.InterpolationMode;
                            g.InterpolationMode = InterpolationMode.Bilinear;
                            var dst = new Rectangle(pr.Left, cTop, sl.WidthPx, curTile.HeightPx);
                            g.DrawImage(bmp, dst, 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel);
                            g.InterpolationMode = oldInterp;
                            g.Restore(gsClip);
                        }
                    }
                    catch { }
                });
                if (ok) drewAny = true;
            }

            g.CompositingMode = CompositingMode.SourceOver;
            return drewAny;
        }

        private void DrawCropOverlays(Graphics g, PageLayoutSlot sl, PageEditState st, Rectangle pr, List<double> bounds, int visLeft, int visTop, int visRight, int visBottom, bool isEditPage)
        {
            double sy = pr.Height / Math.Max(1.0, sl.PdfH);
            for (int s = 0; s < bounds.Count - 1; s++)
            {
                if (s < st.SliceDeleted.Count && st.SliceDeleted[s]) continue;
                CropInsets cr = (s < st.SliceCrops.Count) ? st.SliceCrops[s] : new CropInsets();
                if (!_cropMode && cr.IsZero) continue;

                float sTop = (float)(pr.Top + bounds[s] * sy);
                float sBot = (float)(pr.Top + bounds[s + 1] * sy);
                int clipT = (int)Math.Max(visTop, Math.Floor(sTop));
                int clipB = (int)Math.Min(visBottom, Math.Ceiling(sBot));
                if (clipB <= clipT) continue;

                RectangleF rect = GetSliceCropScreenRect(s, st, sl.PdfW, sl.PdfH, pr, bounds);
                var gs = g.Save();
                g.SetClip(new Rectangle(visLeft, clipT, Math.Max(0, visRight - visLeft), clipB - clipT));

                // Dimmed mask outside crop box
                if (rect.Top > sTop)
                    g.FillRectangle(_cropMaskBrush, pr.Left, sTop, pr.Width, rect.Top - sTop);
                if (rect.Bottom < sBot)
                    g.FillRectangle(_cropMaskBrush, pr.Left, rect.Bottom, pr.Width, sBot - rect.Bottom);
                if (rect.Left > pr.Left)
                    g.FillRectangle(_cropMaskBrush, pr.Left, Math.Max(sTop, rect.Top), rect.Left - pr.Left, Math.Min(sBot, rect.Bottom) - Math.Max(sTop, rect.Top));
                if (rect.Right < pr.Right)
                    g.FillRectangle(_cropMaskBrush, rect.Right, Math.Max(sTop, rect.Top), pr.Right - rect.Right, Math.Min(sBot, rect.Bottom) - Math.Max(sTop, rect.Top));

                // Crisp border outline
                g.DrawRectangle(_cropMode ? _cropPen : _cropSubtlePen, rect.X, rect.Y, rect.Width, rect.Height);
                g.Restore(gs);

                if (_cropMode)
                {
                    // 4 edge pill handles (Left & Right clamped into visible viewport so ALWAYS reachable on tall pages!)
                    float mx = (rect.Left + rect.Right) * 0.5f;
                    float visSliceTop = Math.Max(visTop, rect.Top);
                    float visSliceBot = Math.Min(visBottom, rect.Bottom);
                    if (visSliceBot > visSliceTop + 20f)
                    {
                        float my = (visSliceTop + visSliceBot) * 0.5f;
                        DrawCropBar(g, rect.Left - 4.0f, my - 20f, 8f, 40f);
                        DrawCropBar(g, rect.Right - 4.0f, my - 20f, 8f, 40f);
                    }
                    if (rect.Top >= visTop - 12 && rect.Top <= visBottom + 12)
                        DrawCropBar(g, mx - 22f, rect.Top - 4.0f, 44f, 8f);
                    if (rect.Bottom >= visTop - 12 && rect.Bottom <= visBottom + 12)
                        DrawCropBar(g, mx - 22f, rect.Bottom - 4.0f, 44f, 8f);

                    // 4 corner grab dots
                    DrawCropDot(g, rect.Left, rect.Top, visTop, visBottom);
                    DrawCropDot(g, rect.Right, rect.Top, visTop, visBottom);
                    DrawCropDot(g, rect.Left, rect.Bottom, visTop, visBottom);
                    DrawCropDot(g, rect.Right, rect.Bottom, visTop, visBottom);

                    // Live size pill while dragging
                    if (isEditPage && _cropDragHandle != CropHandle.None && (_cropDragSlice == s || CropAll))
                    {
                        double wMm = (sl.PdfW - cr.Left - cr.Right) * PT_TO_MM;
                        double hMm = ((bounds[s + 1] - bounds[s]) - cr.Top - cr.Bottom) * PT_TO_MM;
                        string szText = string.Format(CultureInfo.InvariantCulture,
                            "{0:0} × {1:0} mm{2}", wMm, hMm, CropAll ? "  (All)" : "");
                        float py = Math.Max(visTop + 8, rect.Top + 10);
                        DrawPill(g, rect.Left + 10, py, szText, _badgeBg, Brushes.White, _badgeFont);
                    }
                }
            }
        }

        private void DrawCropBar(Graphics g, float x, float y, float w, float h)
        {
            var r = new RectangleF(x, y, w, h);
            using (var p = RoundRect(r, 3.5f))
            {
                g.FillPath(_cropHandleFill, p);
                g.DrawPath(_cropHandleOutline, p);
            }
        }

        private void DrawCropDot(Graphics g, float cx, float cy, int visTop, int visBottom)
        {
            if (cy < visTop - 10 || cy > visBottom + 10) return;
            var r = new RectangleF(cx - 5f, cy - 5f, 10f, 10f);
            g.FillEllipse(_cropHandleFill, r);
            g.DrawEllipse(_cropHandleOutline, r);
        }

        private void DrawSliceActionPills(Graphics g, PageLayoutSlot sl, PageEditState st, Rectangle pr, List<double> bounds, int visTop, int visRight, int visBottom)
        {
            int sliceCount = bounds.Count - 1;
            const float PILL_H = 38f;
            const float BTN_SZ = 32f;
            float rightMargin = _cropMode ? 22f : 12f;
            double sy = pr.Height / Math.Max(1.0, sl.PdfH);

            for (int s = 0; s < sliceCount; s++)
            {
                float sTop = (float)(pr.Top + bounds[s] * sy);
                float sBot = (float)(pr.Top + bounds[s + 1] * sy);
                if (sBot < -50 || sTop > ClientSize.Height + 50) continue;
                if (sBot - sTop < 28) continue;

                bool isLast = (s == sliceCount - 1);
                bool isDel = st.SliceDeleted[s];
                int rot = st.SliceRotations[s];

                // Placement:
                // - Slices with a bottom red cut line -> RIGHT ABOVE THAT RED LINE
                // - Last slice (no red cut line below) / uncut page -> Top-right inside the slice (kept visible when scrolling!)
                float pillY;
                if (!isLast)
                {
                    pillY = sBot - PILL_H - 7f;
                }
                else
                {
                    pillY = sTop + 10f;
                    if (pillY < visTop + 10f && sBot > visTop + PILL_H + 20f)
                        pillY = visTop + 10f;
                }

                if (pillY + PILL_H < 0 || pillY > ClientSize.Height) continue;

                string numText = "#" + (s + 1);
                var numSz = g.MeasureString(numText, _badgeFont);

                if (isDel)
                {
                    string resText = "Restore";
                    var resSz = g.MeasureString(resText, _badgeFont);
                    float pillW = 12 + numSz.Width + 8 + resSz.Width + 32;
                    float pillX = visRight - pillW - rightMargin;
                    var pillRect = new RectangleF(pillX, pillY, pillW, PILL_H);

                    DrawRoundedPillBox(g, pillRect);
                    g.DrawString(numText, _badgeFont, _tagText, pillX + 10, pillY + (PILL_H - numSz.Height) * 0.5f);

                    var rBtn = new RectangleF(pillX + 14 + numSz.Width, pillY + 3, resSz.Width + 24, BTN_SZ);
                    bool hoverR = (_hoverBtnPage == sl.PageIndex && _hoverBtnSlice == s && _hoverBtnKind == SliceBtnKind.Restore);
                    if (hoverR)
                    {
                        using (var hp = RoundRect(rBtn, 14f)) g.FillPath(_pillHoverGreen, hp);
                    }
                    DrawRestoreIcon(g, rBtn.X + 12, rBtn.Y + BTN_SZ * 0.5f, _iconGreenPen);
                    g.DrawString(resText, _badgeFont, _tagA4Text, rBtn.X + 22, pillY + (PILL_H - resSz.Height) * 0.5f);
                    _activeButtons.Add(new SliceBtnRect { PageIndex = sl.PageIndex, SliceIndex = s, Kind = SliceBtnKind.Restore, Rect = rBtn });
                }
                else
                {
                    string rotText = rot != 0 ? (rot + "°") : null;
                    float rotW = rotText != null ? (g.MeasureString(rotText, _tagFont).Width + 12f) : 0f;
                    float pillW = 11 + numSz.Width + (rotW > 0 ? rotW + 6 : 6) + (BTN_SZ + 4) * 3 + 6;
                    float pillX = visRight - pillW - rightMargin;
                    var pillRect = new RectangleF(pillX, pillY, pillW, PILL_H);

                    DrawRoundedPillBox(g, pillRect);

                    float cx = pillX + 10;
                    g.DrawString(numText, _badgeFont, _tagText, cx, pillY + (PILL_H - numSz.Height) * 0.5f);
                    cx += numSz.Width + 5;

                    if (rotText != null)
                    {
                        var rsz = g.MeasureString(rotText, _tagFont);
                        var rBadge = new RectangleF(cx, pillY + (PILL_H - 20) * 0.5f, rsz.Width + 8, 20);
                        using (var bp = RoundRect(rBadge, 5f)) g.FillPath(_rotBadgeBg, bp);
                        g.DrawString(rotText, _tagFont, _rotBadgeFg, cx + 4, pillY + (PILL_H - rsz.Height) * 0.5f);
                        cx += rBadge.Width + 5;
                    }
                    else
                    {
                        cx += 1;
                    }

                    // Anti-Clockwise (CCW) Rotate Button (Standard comfortable 32x32 hit target!)
                    var btnCcw = new RectangleF(cx, pillY + 3, BTN_SZ, BTN_SZ);
                    bool hCcw = (_hoverBtnPage == sl.PageIndex && _hoverBtnSlice == s && _hoverBtnKind == SliceBtnKind.RotateCCW);
                    if (hCcw) g.FillEllipse(_pillHoverBlue, btnCcw);
                    DrawRotateIcon(g, btnCcw.X + BTN_SZ * 0.5f, btnCcw.Y + BTN_SZ * 0.5f, false, hCcw ? _iconBluePen : _iconDarkPen);
                    _activeButtons.Add(new SliceBtnRect { PageIndex = sl.PageIndex, SliceIndex = s, Kind = SliceBtnKind.RotateCCW, Rect = btnCcw });
                    cx += BTN_SZ + 4;

                    // Clockwise (CW) Rotate Button
                    var btnCw = new RectangleF(cx, pillY + 3, BTN_SZ, BTN_SZ);
                    bool hCw = (_hoverBtnPage == sl.PageIndex && _hoverBtnSlice == s && _hoverBtnKind == SliceBtnKind.RotateCW);
                    if (hCw) g.FillEllipse(_pillHoverBlue, btnCw);
                    DrawRotateIcon(g, btnCw.X + BTN_SZ * 0.5f, btnCw.Y + BTN_SZ * 0.5f, true, hCw ? _iconBluePen : _iconDarkPen);
                    _activeButtons.Add(new SliceBtnRect { PageIndex = sl.PageIndex, SliceIndex = s, Kind = SliceBtnKind.RotateCW, Rect = btnCw });
                    cx += BTN_SZ + 4;

                    // Delete (Trash) Button
                    var btnDel = new RectangleF(cx, pillY + 3, BTN_SZ, BTN_SZ);
                    bool hDel = (_hoverBtnPage == sl.PageIndex && _hoverBtnSlice == s && _hoverBtnKind == SliceBtnKind.Delete);
                    if (hDel) g.FillEllipse(_pillHoverRed, btnDel);
                    DrawTrashIcon(g, btnDel.X + BTN_SZ * 0.5f, btnDel.Y + BTN_SZ * 0.5f, _iconRedPen);
                    _activeButtons.Add(new SliceBtnRect { PageIndex = sl.PageIndex, SliceIndex = s, Kind = SliceBtnKind.Delete, Rect = btnDel });
                }
            }
        }

        private void DrawRoundedPillBox(Graphics g, RectangleF rect)
        {
            var sh = new RectangleF(rect.X, rect.Y + 2f, rect.Width, rect.Height);
            using (var sp = RoundRect(sh, 19f))
            using (var sb = new SolidBrush(Color.FromArgb(36, 15, 23, 42)))
                g.FillPath(sb, sp);
            using (var p = RoundRect(rect, 19f))
            {
                g.FillPath(_pillBg, p);
                g.DrawPath(_pillBorder, p);
            }
        }

        private static void DrawRotateIcon(Graphics g, float cx, float cy, bool clockwise, Pen pen)
        {
            float r = 7.4f;
            var box = new RectangleF(cx - r, cy - r, r * 2, r * 2);
            using (var thick = new Pen(pen.Color, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            using (var fill = new SolidBrush(pen.Color))
            {
                if (clockwise)
                {
                    g.DrawArc(thick, box, 125f, 255f);
                    double ang = 25.0 * Math.PI / 180.0;
                    float ax = cx + (float)(r * Math.Cos(ang));
                    float ay = cy + (float)(r * Math.Sin(ang));
                    var tri = new PointF[]
                    {
                        new PointF(ax - 0.8f, ay + 4.0f),
                        new PointF(ax + 4.0f, ay - 3.2f),
                        new PointF(ax - 4.2f, ay - 2.2f)
                    };
                    g.FillPolygon(fill, tri);
                }
                else
                {
                    g.DrawArc(thick, box, 55f, -255f);
                    double ang = 155.0 * Math.PI / 180.0;
                    float ax = cx + (float)(r * Math.Cos(ang));
                    float ay = cy + (float)(r * Math.Sin(ang));
                    var tri = new PointF[]
                    {
                        new PointF(ax + 0.8f, ay + 4.0f),
                        new PointF(ax - 4.0f, ay - 3.2f),
                        new PointF(ax + 4.2f, ay - 2.2f)
                    };
                    g.FillPolygon(fill, tri);
                }
            }
        }

        private static void DrawTrashIcon(Graphics g, float cx, float cy, Pen pen)
        {
            using (var bodyPen = new Pen(pen.Color, 1.75f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            using (var ribPen = new Pen(pen.Color, 1.35f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                // Lid & top handle (matches reference icon style — clear standard size!)
                g.DrawLine(bodyPen, cx - 7.2f, cy - 4.5f, cx + 7.2f, cy - 4.5f);
                g.DrawRectangle(ribPen, cx - 2.8f, cy - 7.8f, 5.6f, 3.0f);
                // Tapered bin body
                var body = new PointF[]
                {
                    new PointF(cx - 5.6f, cy - 4.2f),
                    new PointF(cx + 5.6f, cy - 4.2f),
                    new PointF(cx + 4.2f, cy + 7.8f),
                    new PointF(cx - 4.2f, cy + 7.8f)
                };
                g.DrawPolygon(bodyPen, body);
                // 3 crisp vertical ribs
                g.DrawLine(ribPen, cx - 2.1f, cy - 1.2f, cx - 1.6f, cy + 5.0f);
                g.DrawLine(ribPen, cx, cy - 1.2f, cx, cy + 5.0f);
                g.DrawLine(ribPen, cx + 2.1f, cy - 1.2f, cx + 1.6f, cy + 5.0f);
            }
        }

        private static void DrawRestoreIcon(Graphics g, float cx, float cy, Pen pen)
        {
            var box = new RectangleF(cx - 4.5f, cy - 3.5f, 9f, 7.5f);
            g.DrawArc(pen, box, -160f, 250f);
            g.DrawLine(pen, cx - 4.3f, cy - 1.0f, cx - 1.5f, cy - 2.6f);
            g.DrawLine(pen, cx - 4.3f, cy - 1.0f, cx - 3.0f, cy - 4.2f);
        }

        private void DrawSliceHeightTags(Graphics g, PageLayoutSlot sl, PageEditState st, Rectangle pr, List<double> bounds)
        {
            if (st.Cuts.Count == 0 || sl.PdfH <= 0) return;
            int visLeft = Math.Max(0, pr.Left);
            double sy = pr.Height / Math.Max(1.0, sl.PdfH);
            for (int i = 0; i < bounds.Count - 1; i++)
            {
                double hPts = bounds[i + 1] - bounds[i];
                if (hPts < 4) continue;
                float yTop = (float)(pr.Top + bounds[i] * sy);
                float yBot = (float)(pr.Top + bounds[i + 1] * sy);
                if (yBot < 0 || yTop > ClientSize.Height) continue;
                if (yBot - yTop < 26) continue;

                float tagY = Math.Max(6, yTop + 6);
                double hMm = hPts * PT_TO_MM;
                bool nearA4 = Math.Abs(hMm - 297.0) <= 6.0 || Math.Abs(hMm - 148.5) <= 4.0;
                string label = "#" + (i + 1) + "  " + hMm.ToString("0", CultureInfo.InvariantCulture) + " mm";
                DrawPill(g, visLeft + 8, tagY,
                    label, nearA4 ? _tagA4Bg : _tagBg, nearA4 ? _tagA4Text : _tagText, _tagFont);
            }
        }

        private void DrawEyedropperLoupe(Graphics g, Rectangle pr, Point pt)
        {
            Color centerCol;
            if (!SamplePixelColorFromTiles(pt, pr, out centerCol)) centerCol = Color.White;

            const int GRID = 7;
            const int CELL = 10;
            const int HALF = GRID / 2;
            int boxSz = GRID * CELL;
            int lx = pt.X + 20;
            int ly = pt.Y - boxSz - 28;
            if (lx + boxSz + 16 > ClientSize.Width) lx = pt.X - boxSz - 24;
            if (ly < 8) ly = pt.Y + 22;

            var card = new RectangleF(lx - 4, ly - 4, boxSz + 8, boxSz + 30);
            using (var sh = RoundRect(new RectangleF(card.X + 2, card.Y + 3, card.Width, card.Height), 7f))
            using (var sb = new SolidBrush(Color.FromArgb(65, 15, 23, 42)))
                g.FillPath(sb, sh);
            using (var cp = RoundRect(card, 7f))
            using (var cb = new SolidBrush(Color.FromArgb(245, 15, 23, 42)))
            using (var cpen = new Pen(Color.FromArgb(200, 255, 255, 255), 1.4f))
            {
                g.FillPath(cb, cp);
                g.DrawPath(cpen, cp);
            }

            // 7x7 zoomed pixel grid around cursor
            using (var gp = new SolidBrush(Color.White))
            using (var gridPen = new Pen(Color.FromArgb(45, 0, 0, 0), 0.7f))
            {
                for (int dy = -HALF; dy <= HALF; dy++)
                {
                    for (int dx = -HALF; dx <= HALF; dx++)
                    {
                        Color pc;
                        if (!SamplePixelColorFromTiles(new Point(pt.X + dx, pt.Y + dy), pr, out pc))
                            pc = Color.FromArgb(241, 245, 249);
                        gp.Color = pc;
                        int cx = lx + (dx + HALF) * CELL;
                        int cy = ly + (dy + HALF) * CELL;
                        g.FillRectangle(gp, cx, cy, CELL, CELL);
                        g.DrawRectangle(gridPen, cx, cy, CELL, CELL);
                    }
                }
            }
            // Bold center pixel highlight box
            using (var wp = new Pen(Color.White, 2.2f))
            using (var bp = new Pen(Color.FromArgb(37, 99, 235), 1.2f))
            {
                var cr = new Rectangle(lx + HALF * CELL, ly + HALF * CELL, CELL, CELL);
                g.DrawRectangle(wp, cr);
                g.DrawRectangle(bp, cr);
            }

            // Hex label + swatch at bottom
            string hex = string.Format("#{0:X2}{1:X2}{2:X2}", centerCol.R, centerCol.G, centerCol.B);
            using (var swB = new SolidBrush(centerCol))
            using (var swP = new Pen(Color.White, 1f))
            {
                g.FillRectangle(swB, lx + 2, ly + boxSz + 6, 14, 14);
                g.DrawRectangle(swP, lx + 2, ly + boxSz + 6, 14, 14);
            }
            g.DrawString(hex, _badgeFont, Brushes.White, lx + 20, ly + boxSz + 5);
        }

        private void DrawCornerDot(Graphics g, float cx, float cy)
        {
            var r = new RectangleF(cx - 4.5f, cy - 4.5f, 9f, 9f);
            g.FillEllipse(_selHandleBrush, r);
            g.DrawEllipse(_selHandlePen, r);
        }

        private void DrawMultiplyHighlightersOnCanvas(
            Graphics g,
            PageLayoutSlot sl,
            PageEditState stPage,
            Rectangle pr,
            List<double> bounds,
            int visLeft,
            int visTop,
            int visRight,
            int visBottom,
            double sx,
            double sy,
            float avgScale,
            bool isDraggingCut)
        {
            // Collect visible highlighter strokes and their tight screen rects
            var hiList = new List<InkStroke>();
            var rectList = new List<Rectangle>();
            var visRect = new Rectangle(visLeft, visTop, visRight - visLeft, visBottom - visTop);

            for (int i = 0; i < stPage.Annotations.Strokes.Count; i++)
            {
                var st = stPage.Annotations.Strokes[i];
                if (!st.IsHighlighter || st.IsEraser || st.Points == null || st.Points.Count == 0) continue;
                var bPts = st.GetBoundsPts();
                var srF = new RectangleF(pr.Left + bPts.X * (float)sx, pr.Top + bPts.Y * (float)sy, bPts.Width * (float)sx, bPts.Height * (float)sy);
                var sr = Rectangle.Intersect(visRect, Rectangle.FromLTRB(
                    (int)Math.Floor(srF.Left) - 2,
                    (int)Math.Floor(srF.Top) - 2,
                    (int)Math.Ceiling(srF.Right) + 2,
                    (int)Math.Ceiling(srF.Bottom) + 2));
                if (sr.Width <= 0 || sr.Height <= 0) continue;
                hiList.Add(st);
                rectList.Add(sr);
            }
            if (hiList.Count == 0) return;

            // Merge overlapping highlighter rects so stacked highlights multiply cleanly together!
            var groups = new List<Rectangle>(rectList);
            bool merged = true;
            while (merged)
            {
                merged = false;
                for (int i = 0; i < groups.Count && !merged; i++)
                {
                    for (int j = i + 1; j < groups.Count; j++)
                    {
                        if (groups[i].IntersectsWith(groups[j]))
                        {
                            groups[i] = Rectangle.Union(groups[i], groups[j]);
                            groups.RemoveAt(j);
                            merged = true;
                            break;
                        }
                    }
                }
            }

            // If no TileDrawer or page is missing source, fallback cleanly to translucent draw
            if (TileDrawer == null || sl.Source == null)
            {
                foreach (var st in hiList)
                    AnnotationRenderer.DrawInkStroke(g, st, 0, 0, pr.Left, pr.Top, sx, sy, avgScale);
                return;
            }

            foreach (var grpRect in groups)
            {
                if (grpRect.Width <= 0 || grpRect.Height <= 0) continue;
                // Check if this group overlaps a rotated slice (use safe fallback if rotated)
                bool touchesRotated = false;
                if (!isDraggingCut)
                {
                    for (int s = 0; s < bounds.Count - 1; s++)
                    {
                        int rot = (s < stPage.SliceRotations.Count) ? stPage.SliceRotations[s] : 0;
                        if (rot == 0) continue;
                        float sT = (float)(pr.Top + bounds[s] * sy);
                        float sB = (float)(pr.Top + bounds[s + 1] * sy);
                        if (grpRect.Bottom > sT && grpRect.Top < sB) { touchesRotated = true; break; }
                    }
                }

                if (touchesRotated)
                {
                    for (int k = 0; k < hiList.Count; k++)
                    {
                        if (grpRect.IntersectsWith(rectList[k]))
                            AnnotationRenderer.DrawInkStroke(g, hiList[k], 0, 0, pr.Left, pr.Top, sx, sy, avgScale);
                    }
                    continue;
                }

                // Sample exact PDF pixels ONLY inside this tiny bbox (~0.1ms!) and apply TRUE Adobe Multiply!
                using (var patch = new Bitmap(grpRect.Width, grpRect.Height, PixelFormat.Format32bppPArgb))
                {
                    using (var pg = Graphics.FromImage(patch))
                    {
                        pg.Clear(Color.White);
                        pg.CompositingMode = CompositingMode.SourceCopy;
                        pg.InterpolationMode = InterpolationMode.NearestNeighbor;
                        pg.PixelOffsetMode = PixelOffsetMode.Half;

                        foreach (var t in sl.Source.Tiles)
                        {
                            int tileScreenTop = pr.Top + t.TopPx;
                            int tileScreenBot = tileScreenTop + t.HeightPx;
                            int drawTop = Math.Max(grpRect.Top, tileScreenTop);
                            int drawBot = Math.Min(grpRect.Bottom, tileScreenBot);
                            if (drawBot <= drawTop) continue;

                            TileDef curTile = t;
                            int cTop = tileScreenTop;
                            int dTop = drawTop;
                            int dBot = drawBot;
                            Rectangle gr = grpRect;
                            TileDrawer(sl.PageIndex, curTile, sl.WidthPx, bmp =>
                            {
                                try
                                {
                                    if (bmp.Height == curTile.HeightPx && bmp.Width == sl.WidthPx)
                                    {
                                        int srcX = Math.Max(0, gr.Left - pr.Left);
                                        int srcW = Math.Min(bmp.Width - srcX, gr.Width);
                                        int srcY = dTop - cTop;
                                        int srcH = dBot - dTop;
                                        if (srcW > 0 && srcH > 0 && srcY >= 0 && srcY + srcH <= bmp.Height)
                                        {
                                            pg.DrawImage(bmp,
                                                new Rectangle(0, dTop - gr.Top, srcW, srcH),
                                                new Rectangle(srcX, srcY, srcW, srcH),
                                                GraphicsUnit.Pixel);
                                        }
                                    }
                                    else
                                    {
                                        pg.DrawImage(bmp,
                                            new Rectangle(pr.Left - gr.Left, cTop - gr.Top, sl.WidthPx, curTile.HeightPx),
                                            0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel);
                                    }
                                }
                                catch { }
                            });
                        }
                        // Draw Whiteout boxes / Eraser brush strokes onto the patch before Multiply highlighter
                        // so highlighting on top of erased areas behaves identically to real paper!
                        if (stPage.Annotations.HasErasers)
                        {
                            pg.CompositingMode = CompositingMode.SourceOver;
                            AnnotationRenderer.DrawErasersOnGraphics(pg, stPage.Annotations, 0, 0, pr.Left - grpRect.Left, pr.Top - grpRect.Top, sx, sy);
                        }
                    }

                    // Apply TRUE Adobe Multiply for every highlighter stroke intersecting this patch!
                    for (int k = 0; k < hiList.Count; k++)
                    {
                        if (!grpRect.IntersectsWith(rectList[k])) continue;
                        AnnotationRenderer.ApplyMultiplyHighlighterToBitmap(
                            patch, hiList[k], 0, 0, pr.Left - grpRect.Left, pr.Top - grpRect.Top, sx, sy, avgScale);
                    }

                    var oldComp = g.CompositingMode;
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.DrawImageUnscaled(patch, grpRect.Left, grpRect.Top);
                    g.CompositingMode = oldComp;
                }
            }
        }

        private void DrawSelDeleteBtn(Graphics g, float x, float y)
        {
            var r = new RectangleF(x - 7f, y - 7f, 14f, 14f);
            g.FillEllipse(_selDelBrush, r);
            using (var wp = new Pen(Color.White, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.DrawLine(wp, x - 3.0f, y - 3.0f, x + 3.0f, y + 3.0f);
                g.DrawLine(wp, x + 3.0f, y - 3.0f, x - 3.0f, y + 3.0f);
            }
            _selDeleteRect = new RectangleF(r.X - 3f, r.Y - 3f, r.Width + 6f, r.Height + 6f);
        }

        private void DrawPill(Graphics g, float x, float y, string text, Brush bg, Brush fg, Font font)
        {
            var sz = g.MeasureString(text, font);
            var r = new RectangleF(x, y, sz.Width + 10, sz.Height + 3);
            using (var path = RoundRect(r, 4f))
                g.FillPath(bg, path);
            g.DrawString(text, font, fg, x + 5, y + 1.5f);
        }

        private static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            float d = radius * 2f;
            var path = new GraphicsPath();
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        private void DrawEmptyState(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int w = Math.Min(460, ClientSize.Width - 40);
            int h = 190;
            int x = (ClientSize.Width - w) / 2;
            int y = (ClientSize.Height - h) / 2;
            var r = new RectangleF(x, y, w, h);

            using (var path = RoundRect(r, 12f))
            using (var bg = new SolidBrush(Color.White))
            using (var pen = new Pen(Color.FromArgb(148, 163, 184), 2f) { DashStyle = DashStyle.Dash })
            {
                g.FillPath(bg, path);
                g.DrawPath(pen, path);
            }

            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            using (var titleBrush = new SolidBrush(Color.FromArgb(30, 41, 59)))
            using (var subBrush = new SolidBrush(Color.FromArgb(100, 116, 139)))
            {
                g.DrawString("PDF / Image Select ya Drag & Drop Karein", _emptyTitleFont, titleBrush,
                    new RectangleF(x, y + 48, w, 34), sf);
                g.DrawString("Click anywhere here to browse PDF, JPG, or PNG files\n100% Original Lossless Quality  •  Instant Startup",
                    _emptySubFont, subBrush, new RectangleF(x, y + 88, w, 52), sf);
            }
            Cursor = Cursors.Hand;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _redPen.Dispose();
                _redActivePen.Dispose();
                _guidePen.Dispose();
                _shadowBrush.Dispose();
                _paperBrush.Dispose();
                _matteBrush.Dispose();
                _handleBrush.Dispose();
                _badgeBg.Dispose();
                _pillBg.Dispose();
                _pillBorder.Dispose();
                _pillHoverBlue.Dispose();
                _pillHoverRed.Dispose();
                _pillHoverGreen.Dispose();
                _rotBadgeBg.Dispose();
                _rotBadgeFg.Dispose();
                _delOverlay.Dispose();
                _delHatch.Dispose();
                _delBannerBg.Dispose();
                _iconDarkPen.Dispose();
                _iconBluePen.Dispose();
                _iconRedPen.Dispose();
                _iconGreenPen.Dispose();
                _tagBg.Dispose();
                _cropPen.Dispose();
                _cropSubtlePen.Dispose();
                _cropMaskBrush.Dispose();
                _cropHandleFill.Dispose();
                _cropHandleOutline.Dispose();
                _tagText.Dispose();
                _tagA4Bg.Dispose();
                _tagA4Text.Dispose();
                _hintBackingPen.Dispose();
                _hintPortraitPen.Dispose();
                _hintLandscapePen.Dispose();
                _hintPortraitBg.Dispose();
                _hintPortraitText.Dispose();
                _hintPortraitBorder.Dispose();
                _hintLandscapeBg.Dispose();
                _hintLandscapeText.Dispose();
                _hintLandscapeBorder.Dispose();
                _badgeFont.Dispose();
                _tagFont.Dispose();
                _emptyTitleFont.Dispose();
                _emptySubFont.Dispose();
                _rotHoverBg.Dispose();
                _rotIconWhitePen.Dispose();
                _rotIconBluePen.Dispose();
                _skelTextBrush.Dispose();
                _skelBorderPen.Dispose();
                _selDashPen.Dispose();
                _selDelBrush.Dispose();
                _selHandleBrush.Dispose();
                _selHandlePen.Dispose();
                _eraserRingPen.Dispose();
                _eraserFillBrush.Dispose();
                if (_inlineTextBox != null) _inlineTextBox.Dispose();
                if (_imgCtxMenu != null) _imgCtxMenu.Dispose();
                if (_antsTimer != null) { _antsTimer.Stop(); _antsTimer.Dispose(); }
                if (_ownedInlineFont != null) { try { _ownedInlineFont.Dispose(); } catch { } _ownedInlineFont = null; }
                if (_measureG != null) { _measureG.Dispose(); _measureG = null; }
                _measureBmp.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
