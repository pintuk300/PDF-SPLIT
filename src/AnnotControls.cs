using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace PdfSplitApp
{
    internal sealed class AnnotToolButton : Control
    {
        public AnnotationTool Tool { get; private set; }
        private bool _selected = false;
        private bool _hover = false;
        private bool _pressed = false;

        public bool Selected
        {
            get { return _selected; }
            set { if (_selected != value) { _selected = value; Invalidate(); } }
        }

        public AnnotToolButton(AnnotationTool tool, int w, int h)
        {
            Tool = tool;
            Width = w;
            Height = h;
            Cursor = Cursors.Hand;
            TabStop = false;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.White;
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; _pressed = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left && Enabled) { _pressed = true; Invalidate(); } }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _pressed = false; Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            if (!Enabled) { _hover = false; _pressed = false; }
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        internal static Color ResolveOpaqueBackColor(Control ctrl)
        {
            Control cur = ctrl != null ? ctrl.Parent : null;
            while (cur != null)
            {
                if (cur.BackColor.A == 255) return cur.BackColor;
                cur = cur.Parent;
            }
            return Color.White;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width <= 1 || Height <= 1) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(ResolveOpaqueBackColor(this));

            var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            Color bg = !Enabled ? Color.White
                : _selected ? Color.FromArgb(219, 234, 254)
                : _pressed ? Color.FromArgb(226, 232, 240)
                : _hover ? Color.FromArgb(241, 245, 249)
                : Color.White;
            Color border = !Enabled ? Color.Transparent
                : _selected ? Color.FromArgb(37, 99, 235)
                : _hover ? Color.FromArgb(203, 213, 225)
                : Color.Transparent;

            if (bg != Color.White || border != Color.Transparent)
            {
                using (var p = RoundRect(r, 5f))
                using (var bb = new SolidBrush(bg))
                using (var bp = new Pen(border, _selected ? 1.35f : 1.0f))
                {
                    g.FillPath(bb, p);
                    if (border != Color.Transparent) g.DrawPath(bp, p);
                }
            }

            Color fg = !Enabled ? Color.FromArgb(148, 163, 184)
                : _selected ? Color.FromArgb(29, 78, 216)
                : Color.FromArgb(51, 65, 85);

            float cx = Width * 0.5f;
            float cy = Height * 0.5f;

            switch (Tool)
            {
                case AnnotationTool.SelectCut:
                    DrawPointerIcon(g, cx, cy, fg);
                    break;
                case AnnotationTool.SplitLine:
                    DrawSplitLineIcon(g, cx, cy, fg, Enabled);
                    break;
                case AnnotationTool.Pen:
                    DrawPenIcon(g, cx, cy, fg);
                    break;
                case AnnotationTool.Highlighter:
                    DrawHighlighterIcon(g, cx, cy, fg, Enabled);
                    break;
                case AnnotationTool.Eraser:
                    DrawEraserIcon(g, cx, cy, fg, Enabled);
                    break;
                case AnnotationTool.Text:
                    DrawTextIcon(g, cx, cy, fg);
                    break;
                case AnnotationTool.Tick:
                    DrawTickIcon(g, cx, cy, Enabled ? Color.FromArgb(22, 163, 74) : fg);
                    break;
                case AnnotationTool.Cross:
                    DrawCrossIcon(g, cx, cy, Enabled ? Color.FromArgb(220, 38, 38) : fg);
                    break;
                case AnnotationTool.SelectArea:
                    DrawSelectAreaIcon(g, cx, cy, fg, Enabled);
                    break;
            }
        }

        private static void DrawSelectAreaIcon(Graphics g, float cx, float cy, Color c, bool enabled)
        {
            var r = new RectangleF(cx - 6.8f, cy - 6.0f, 13.6f, 12.0f);
            using (var dash = new Pen(c, 1.4f) { DashStyle = DashStyle.Dash, DashPattern = new float[] { 2.2f, 2.0f } })
            using (var tint = new SolidBrush(Color.FromArgb(enabled ? 35 : 15, 37, 99, 235)))
            {
                g.FillRectangle(tint, r);
                g.DrawRectangle(dash, r.X, r.Y, r.Width, r.Height);
            }
            // Crisp corner ticks + tiny blue corner copy square
            using (var cornerPen = new Pen(enabled ? Color.FromArgb(37, 99, 235) : c, 1.6f) { StartCap = LineCap.Square, EndCap = LineCap.Square })
            {
                g.DrawLine(cornerPen, r.Left, r.Top, r.Left + 3.2f, r.Top);
                g.DrawLine(cornerPen, r.Left, r.Top, r.Left, r.Top + 3.2f);
                g.DrawLine(cornerPen, r.Right - 3.2f, r.Bottom, r.Right, r.Bottom);
                g.DrawLine(cornerPen, r.Right, r.Bottom - 3.2f, r.Right, r.Bottom);
            }
        }

        private static void DrawSplitLineIcon(Graphics g, float cx, float cy, Color c, bool enabled)
        {
            // Subtle page frame hints above and below the horizontal split line
            using (var pagePen = new Pen(enabled ? Color.FromArgb(148, 163, 184) : c, 1.1f))
            {
                g.DrawLine(pagePen, cx - 6.0f, cy - 6.5f, cx + 6.0f, cy - 6.5f);
                g.DrawLine(pagePen, cx - 6.0f, cy - 6.5f, cx - 6.0f, cy - 2.6f);
                g.DrawLine(pagePen, cx + 6.0f, cy - 6.5f, cx + 6.0f, cy - 2.6f);

                g.DrawLine(pagePen, cx - 6.0f, cy + 6.5f, cx + 6.0f, cy + 6.5f);
                g.DrawLine(pagePen, cx - 6.0f, cy + 6.5f, cx - 6.0f, cy + 2.6f);
                g.DrawLine(pagePen, cx + 6.0f, cy + 6.5f, cx + 6.0f, cy + 2.6f);
            }

            // Crisp horizontal red dashed PDF Split Line with end dots
            Color cutCol = enabled ? Color.FromArgb(220, 38, 38) : c;
            using (var cutPen = new Pen(cutCol, 1.9f) { DashStyle = DashStyle.Dash, DashPattern = new float[] { 2.0f, 1.4f }, StartCap = LineCap.Flat, EndCap = LineCap.Flat })
            using (var dotBrush = new SolidBrush(cutCol))
            {
                g.DrawLine(cutPen, cx - 7.0f, cy, cx + 7.0f, cy);
                g.FillEllipse(dotBrush, cx - 9.2f, cy - 2.0f, 4.0f, 4.0f);
                g.FillEllipse(dotBrush, cx + 5.2f, cy - 2.0f, 4.0f, 4.0f);
            }
        }

        private static void DrawPointerIcon(Graphics g, float cx, float cy, Color c)
        {
            var pts = new PointF[]
            {
                new PointF(cx - 4.8f, cy - 7.5f),
                new PointF(cx - 4.8f, cy + 5.8f),
                new PointF(cx - 1.3f, cy + 2.8f),
                new PointF(cx + 1.2f, cy + 7.2f),
                new PointF(cx + 3.0f, cy + 6.3f),
                new PointF(cx + 0.6f, cy + 1.9f),
                new PointF(cx + 5.0f, cy + 1.9f)
            };
            using (var fb = new SolidBrush(Color.FromArgb(35, c)))
            using (var pen = new Pen(c, 1.45f) { LineJoin = LineJoin.Round })
            {
                g.FillPolygon(fb, pts);
                g.DrawPolygon(pen, pts);
            }
        }

        private static void DrawPenIcon(Graphics g, float cx, float cy, Color c)
        {
            using (var pen = new Pen(c, 1.55f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            using (var fb = new SolidBrush(Color.FromArgb(40, c)))
            {
                var body = new PointF[]
                {
                    new PointF(cx - 6.5f, cy + 6.5f),
                    new PointF(cx - 5.2f, cy + 1.8f),
                    new PointF(cx + 3.8f, cy - 7.0f),
                    new PointF(cx + 7.0f, cy - 3.8f),
                    new PointF(cx - 1.8f, cy + 5.2f)
                };
                g.FillPolygon(fb, body);
                g.DrawPolygon(pen, body);
                g.DrawLine(pen, cx + 1.5f, cy - 4.7f, cx + 4.7f, cy - 1.5f);
            }
        }

        private static void DrawHighlighterIcon(Graphics g, float cx, float cy, Color c, bool enabled)
        {
            // Bright neon yellow marker stripe underneath for instant recognition!
            Color hiColor = enabled ? Color.FromArgb(235, 255, 242, 0) : Color.FromArgb(120, 203, 213, 225);
            using (var hb = new Pen(hiColor, 4.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawLine(hb, cx - 7.5f, cy + 6.8f, cx + 6.8f, cy + 6.8f);

            using (var pen = new Pen(c, 1.5f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            using (var fb = new SolidBrush(Color.FromArgb(35, c)))
            {
                var body = new PointF[]
                {
                    new PointF(cx - 4.5f, cy + 3.8f),
                    new PointF(cx - 4.2f, cy + 0.5f),
                    new PointF(cx + 2.8f, cy - 6.6f),
                    new PointF(cx + 6.2f, cy - 3.2f),
                    new PointF(cx - 0.8f, cy + 3.8f)
                };
                g.FillPolygon(fb, body);
                g.DrawPolygon(pen, body);
            }
        }

        private static void DrawEraserIcon(Graphics g, float cx, float cy, Color c, bool enabled)
        {
            Color pink = enabled ? Color.FromArgb(165, 244, 143, 177) : Color.FromArgb(100, 203, 213, 225);
            using (var pen = new Pen(c, 1.45f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            using (var pb = new SolidBrush(pink))
            {
                var lower = new PointF[]
                {
                    new PointF(cx - 7.2f, cy + 2.0f),
                    new PointF(cx - 2.0f, cy - 3.2f),
                    new PointF(cx + 2.4f, cy + 1.2f),
                    new PointF(cx - 2.4f, cy + 6.0f),
                    new PointF(cx - 4.6f, cy + 6.0f)
                };
                g.FillPolygon(pb, lower);
                var whole = new PointF[]
                {
                    new PointF(cx - 7.2f, cy + 2.0f),
                    new PointF(cx + 1.8f, cy - 7.0f),
                    new PointF(cx + 6.6f, cy - 2.2f),
                    new PointF(cx - 1.6f, cy + 6.0f),
                    new PointF(cx - 4.6f, cy + 6.0f)
                };
                g.DrawPolygon(pen, whole);
                g.DrawLine(pen, cx - 2.2f, cy - 2.8f, cx + 2.4f, cy + 1.8f);
                g.DrawLine(pen, cx - 2.0f, cy + 6.0f, cx + 6.8f, cy + 6.0f);
            }
        }

        private static void DrawTextIcon(Graphics g, float cx, float cy, Color c)
        {
            using (var f = new Font("Georgia", 13.5f, FontStyle.Bold))
            using (var b = new SolidBrush(c))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.DrawString("T", f, b, new RectangleF(cx - 10, cy - 10, 20, 20), sf);
            }
        }

        private static void DrawTickIcon(Graphics g, float cx, float cy, Color c)
        {
            using (var pen = new Pen(c, 2.35f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                g.DrawLines(pen, new PointF[]
                {
                    new PointF(cx - 6.0f, cy + 0.5f),
                    new PointF(cx - 1.5f, cy + 5.2f),
                    new PointF(cx + 6.5f, cy - 4.8f)
                });
            }
        }

        private static void DrawCrossIcon(Graphics g, float cx, float cy, Color c)
        {
            using (var pen = new Pen(c, 2.25f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.DrawLine(pen, cx - 5.2f, cy - 5.2f, cx + 5.2f, cy + 5.2f);
                g.DrawLine(pen, cx + 5.2f, cy - 5.2f, cx - 5.2f, cy + 5.2f);
            }
        }

        internal static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            float maxD = Math.Max(0.1f, Math.Min(r.Width, r.Height));
            float d = Math.Min(Math.Max(0.1f, radius * 2f), maxD);
            var path = new GraphicsPath();
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    internal sealed class ColorSwatchButton : Control
    {
        public Color SwatchColor { get; private set; }
        private bool _selected = false;
        private bool _hover = false;

        public bool Selected
        {
            get { return _selected; }
            set { if (_selected != value) { _selected = value; Invalidate(); } }
        }

        public ColorSwatchButton(Color c, int size)
        {
            SwatchColor = c;
            Width = size;
            Height = size;
            Cursor = Cursors.Hand;
            TabStop = false;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            BackColor = Color.White;
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            if (!Enabled) _hover = false;
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width <= 1 || Height <= 1) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(AnnotToolButton.ResolveOpaqueBackColor(this));

            var outer = new RectangleF(1.0f, 1.0f, Width - 2.5f, Height - 2.5f);
            var inner = new RectangleF(3.5f, 3.5f, Width - 7.5f, Height - 7.5f);
            if (inner.Width <= 0.5f || inner.Height <= 0.5f) return;

            if (Enabled && _selected)
            {
                using (var ring = new Pen(Color.FromArgb(37, 99, 235), 1.8f))
                    g.DrawEllipse(ring, outer);
            }
            else if (Enabled && _hover)
            {
                using (var ring = new Pen(Color.FromArgb(148, 163, 184), 1.2f))
                    g.DrawEllipse(ring, outer);
            }

            Color drawCol = Enabled ? SwatchColor : Color.FromArgb(110, SwatchColor.R, SwatchColor.G, SwatchColor.B);
            using (var br = new SolidBrush(drawCol))
            using (var border = new Pen(Color.FromArgb(Enabled ? 110 : 60, 0, 0, 0), 1.0f))
            {
                g.FillEllipse(br, inner);
                g.DrawEllipse(border, inner);
            }
        }
    }

    internal sealed class EyedropperButton : Control
    {
        private bool _active = false;
        private bool _hover = false;
        private bool _pressed = false;
        private Color _tipColor = Color.FromArgb(245, 158, 11);

        public bool Active
        {
            get { return _active; }
            set { if (_active != value) { _active = value; Invalidate(); } }
        }

        public Color TipColor
        {
            get { return _tipColor; }
            set { if (_tipColor != value) { _tipColor = value; Invalidate(); } }
        }

        public EyedropperButton(int w, int h)
        {
            Width = w;
            Height = h;
            Cursor = Cursors.Hand;
            TabStop = false;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            BackColor = Color.White;
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; _pressed = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left && Enabled) { _pressed = true; Invalidate(); } }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _pressed = false; Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            if (!Enabled) { _hover = false; _pressed = false; }
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width <= 1 || Height <= 1) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(AnnotToolButton.ResolveOpaqueBackColor(this));

            var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            Color bg = !Enabled ? Color.FromArgb(248, 250, 252)
                : _active ? Color.FromArgb(254, 243, 199)
                : _pressed ? Color.FromArgb(226, 232, 240)
                : _hover ? Color.FromArgb(241, 245, 249)
                : Color.FromArgb(248, 250, 252);
            Color border = !Enabled ? Color.FromArgb(226, 232, 240)
                : _active ? Color.FromArgb(217, 119, 6)
                : _hover ? Color.FromArgb(148, 163, 184)
                : Color.FromArgb(203, 213, 225);
            Color fg = !Enabled ? Color.FromArgb(148, 163, 184)
                : _active ? Color.FromArgb(146, 64, 14)
                : Color.FromArgb(51, 65, 85);

            using (var path = AnnotToolButton.RoundRect(r, 4f))
            using (var bb = new SolidBrush(bg))
            using (var bp = new Pen(border, _active ? 1.35f : 1.0f))
            {
                g.FillPath(bb, path);
                g.DrawPath(bp, path);
            }

            float cx = Width * 0.5f;
            float cy = Height * 0.5f - 0.5f;

            // Crisp angled vector Eyedropper pipette
            using (var pen = new Pen(fg, 1.35f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            using (var bulbBrush = new SolidBrush(fg))
            using (var glassBrush = new SolidBrush(Color.White))
            using (var tipFill = new SolidBrush(Color.FromArgb(255, _tipColor.R, _tipColor.G, _tipColor.B)))
            {
                // Glass barrel (angled down-left)
                var barrel = new PointF[]
                {
                    new PointF(cx - 5.2f, cy + 5.2f),
                    new PointF(cx - 3.6f, cy + 1.4f),
                    new PointF(cx + 1.8f, cy - 4.0f),
                    new PointF(cx + 4.4f, cy - 1.4f),
                    new PointF(cx - 1.0f, cy + 4.0f)
                };
                g.FillPolygon(glassBrush, barrel);
                // Small color sample inside lower barrel
                var liquid = new PointF[]
                {
                    new PointF(cx - 4.2f, cy + 4.2f),
                    new PointF(cx - 3.0f, cy + 1.6f),
                    new PointF(cx - 1.2f, cy + 3.4f)
                };
                g.FillPolygon(tipFill, liquid);
                g.DrawPolygon(pen, barrel);

                // Rubber bulb at top-right
                var bulb = new PointF[]
                {
                    new PointF(cx + 1.6f, cy - 4.2f),
                    new PointF(cx + 4.2f, cy - 6.8f),
                    new PointF(cx + 6.4f, cy - 6.2f),
                    new PointF(cx + 6.8f, cy - 4.0f),
                    new PointF(cx + 4.6f, cy - 1.2f)
                };
                g.FillPolygon(bulbBrush, bulb);
                g.DrawLine(pen, cx + 0.6f, cy - 5.2f, cx + 5.6f, cy - 0.2f); // collar

                // Tiny droplet under pipette tip
                var drop = new RectangleF(cx - 7.8f, cy + 5.2f, 3.6f, 3.6f);
                using (var dropBorder = new Pen(Color.FromArgb(140, 0, 0, 0), 0.7f))
                {
                    g.FillEllipse(tipFill, drop);
                    g.DrawEllipse(dropBorder, drop);
                }
            }
        }

        internal static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            float maxD = Math.Max(0.1f, Math.Min(r.Width, r.Height));
            float d = Math.Min(Math.Max(0.1f, radius * 2f), maxD);
            var path = new GraphicsPath();
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    internal sealed class ColorPaletteButton : Control
    {
        private Color _activeColor = Color.White;
        private bool _autoMode = true;
        private bool _hover = false;
        private bool _pressed = false;

        public Color ActiveColor
        {
            get { return _activeColor; }
            set { if (_activeColor != value) { _activeColor = value; Invalidate(); } }
        }

        public bool AutoMode
        {
            get { return _autoMode; }
            set { if (_autoMode != value) { _autoMode = value; Invalidate(); } }
        }

        public ColorPaletteButton(int w, int h)
        {
            Width = w;
            Height = h;
            Cursor = Cursors.Hand;
            TabStop = false;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            BackColor = Color.White;
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; _pressed = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left && Enabled) { _pressed = true; Invalidate(); } }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _pressed = false; Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            if (!Enabled) { _hover = false; _pressed = false; }
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width <= 1 || Height <= 1) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(AnnotToolButton.ResolveOpaqueBackColor(this));

            var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            Color bg = !Enabled ? Color.FromArgb(248, 250, 252)
                : _pressed ? Color.FromArgb(226, 232, 240)
                : _hover ? Color.FromArgb(241, 245, 249)
                : Color.FromArgb(248, 250, 252);
            Color border = !Enabled ? Color.FromArgb(226, 232, 240)
                : !_autoMode ? Color.FromArgb(37, 99, 235)
                : _hover ? Color.FromArgb(148, 163, 184)
                : Color.FromArgb(203, 213, 225);

            using (var path = AnnotToolButton.RoundRect(r, 4f))
            using (var bb = new SolidBrush(bg))
            using (var bp = new Pen(border, !_autoMode ? 1.3f : 1.0f))
            {
                g.FillPath(bb, path);
                g.DrawPath(bp, path);
            }

            // Clean mini color wheel (6 smooth vibrant segments) + white center hole
            float cx = Width * 0.5f;
            float cy = 9.8f;
            float rad = 6.3f;
            var wr = new RectangleF(cx - rad, cy - rad, rad * 2f, rad * 2f);
            Color[] wheelCols = new Color[]
            {
                Color.FromArgb(239, 68, 68),
                Color.FromArgb(245, 158, 11),
                Color.FromArgb(250, 204, 21),
                Color.FromArgb(34, 197, 94),
                Color.FromArgb(59, 130, 246),
                Color.FromArgb(168, 85, 247)
            };
            for (int i = 0; i < 6; i++)
            {
                using (var sb = new SolidBrush(wheelCols[i]))
                    g.FillPie(sb, wr.X, wr.Y, wr.Width, wr.Height, i * 60f - 90f, 62f);
            }
            using (var wb = new SolidBrush(bg))
                g.FillEllipse(wb, cx - 2.3f, cy - 2.3f, 4.6f, 4.6f);
            using (var wp = new Pen(Color.FromArgb(95, 15, 23, 42), 0.7f))
                g.DrawEllipse(wp, wr);

            // Solid active color bar at bottom (exact current eraser color!)
            var bar = new RectangleF(4.5f, Height - 7.5f, Width - 9.0f, 4.5f);
            if (bar.Width > 0.5f && bar.Height > 0.5f && bar.Top >= 0f)
            {
                using (var barBrush = new SolidBrush(Color.FromArgb(255, _activeColor.R, _activeColor.G, _activeColor.B)))
                using (var barBorder = new Pen(Color.FromArgb(135, 15, 23, 42), 0.85f))
                {
                    g.FillRectangle(barBrush, bar);
                    g.DrawRectangle(barBorder, bar.X, bar.Y, bar.Width, bar.Height);
                }
            }
        }

        internal static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            float maxD = Math.Max(0.1f, Math.Min(r.Width, r.Height));
            float d = Math.Min(Math.Max(0.1f, radius * 2f), maxD);
            var path = new GraphicsPath();
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    internal sealed class PdfLockButton : Control
    {
        private bool _hover = false;
        private bool _pressed = false;
        private bool _isLocked = false;

        public bool IsLocked
        {
            get { return _isLocked; }
            set { if (_isLocked != value) { _isLocked = value; Invalidate(); } }
        }

        public PdfLockButton(int w, int h)
        {
            Width = w;
            Height = h;
            Cursor = Cursors.Hand;
            TabStop = false;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            BackColor = Color.White;
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; _pressed = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left && Enabled) { _pressed = true; Invalidate(); } }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _pressed = false; Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            if (!Enabled) { _hover = false; _pressed = false; }
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width <= 1 || Height <= 1) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(AnnotToolButton.ResolveOpaqueBackColor(this));

            var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            Color bg = !Enabled ? Color.FromArgb(248, 250, 252)
                : _isLocked ? (_hover ? Color.FromArgb(253, 230, 138) : Color.FromArgb(254, 243, 199))
                : _pressed ? Color.FromArgb(226, 232, 240)
                : _hover ? Color.FromArgb(239, 246, 255)
                : Color.FromArgb(248, 250, 252);
            Color border = !Enabled ? Color.FromArgb(226, 232, 240)
                : _isLocked ? Color.FromArgb(217, 119, 6)
                : _hover ? Color.FromArgb(59, 130, 246)
                : Color.FromArgb(203, 213, 225);
            Color fg = !Enabled ? Color.FromArgb(148, 163, 184)
                : _isLocked ? Color.FromArgb(180, 83, 9)
                : _hover ? Color.FromArgb(29, 78, 216)
                : Color.FromArgb(51, 65, 85);

            using (var path = RoundRect(r, 4f))
            using (var bb = new SolidBrush(bg))
            using (var bp = new Pen(border, 1.0f))
            {
                g.FillPath(bb, path);
                g.DrawPath(bp, path);
            }

            float cx = Width * 0.5f;
            float cy = Height * 0.5f + 1.5f;

            // Lock body
            var body = new RectangleF(cx - 5.4f, cy - 1.5f, 10.8f, 8.2f);
            using (var bp = RoundRect(body, 1.6f))
            using (var fb = new SolidBrush(Color.FromArgb(_isLocked ? 55 : 28, fg)))
            using (var pen = new Pen(fg, 1.45f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.FillPath(fb, bp);
                g.DrawPath(pen, bp);
                // Keyhole dot
                using (var dot = new SolidBrush(fg))
                    g.FillEllipse(dot, cx - 1.25f, cy + 1.3f, 2.5f, 2.5f);

                // Shackle arch (closed if locked, open tilted if unlocked!)
                if (_isLocked)
                {
                    g.DrawArc(pen, cx - 3.3f, cy - 7.0f, 6.6f, 6.8f, 180, 180);
                    g.DrawLine(pen, cx - 3.3f, cy - 3.6f, cx - 3.3f, cy - 1.5f);
                    g.DrawLine(pen, cx + 3.3f, cy - 3.6f, cx + 3.3f, cy - 1.5f);
                }
                else
                {
                    g.DrawArc(pen, cx - 3.3f, cy - 7.6f, 6.6f, 6.6f, 180, 165);
                    g.DrawLine(pen, cx - 3.3f, cy - 4.3f, cx - 3.3f, cy - 1.5f);
                }
            }
        }

        internal static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            float maxD = Math.Max(0.1f, Math.Min(r.Width, r.Height));
            float d = Math.Min(Math.Max(0.1f, radius * 2f), maxD);
            var path = new GraphicsPath();
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
