using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Windows.Forms;

namespace PdfSplitApp
{
    internal sealed class GridCardModel
    {
        public PageSliceKey Key;
        public double YTopPts;
        public double YBotPts;
        public double PageWidthPts;
        public int ExtraRotate;
        public bool Deleted;
        public CropInsets Crop;
        public string ThumbCacheKey;
        public bool IsImage;
        public bool HasDirectThumb;
        public string SourceLabel;
    }

    internal sealed class PageGridCanvas : Control
    {
        private const int CARD_W = 178;
        private const int CARD_H = 224;
        private const int THUMB_PAD = 16;
        private const int GAP_X = 36;
        private const int GAP_Y = 26;
        private const int OUTER_PAD = 28;
        private const int BAR_W = 42;
        private const int BTN_SZ = 34;

        public List<GridCardModel> Cards = new List<GridCardModel>();
        public Func<GridCardModel, Action<Bitmap>, bool> ThumbDrawer;
        public int ScrollY = 0;

        public event Action<int, int> OnRotateCard;            // (cardIndex, deltaDeg)
        public event Action<int> OnDeleteCard;                 // (cardIndex)
        public event Action<int> OnRestoreCard;                // (cardIndex)
        public event Action<int> OnDuplicateCard;              // (cardIndex)
        public event Action<int, int> OnReorderCard;           // (fromIndex, insertBeforeIndex)
        public event Action<int> OnOpenCardInSplitView;        // (cardIndex)
        public event Action<string[], int> OnExternalFilesDropped; // (files, insertBeforeIndex)
        public event Action<int> OnAddFilesRequested;          // (insertBeforeIndex)
        public event Action<int> OnWheelScroll;
        public event Action OnContentMetricsChanged;
        public event Action<int, int, int> OnVisibleRangeChanged; // (firstVis, lastVis, cols)
        private int _lastFirstVis = -1, _lastLastVis = -1, _lastCols = -1;

        private enum BarBtn { None, RotateCW, RotateCCW, Delete, Restore }
        private struct BarBtnRect { public int CardIndex; public BarBtn Kind; public RectangleF Rect; }
        private readonly List<BarBtnRect> _barButtons = new List<BarBtnRect>();

        private int _hoverCard = -1;
        private bool _hoverAddTile = false;
        private BarBtn _hoverBtn = BarBtn.None;
        private int _mouseX = -1, _mouseY = -1;

        // Smooth internal Drag-and-Drop Reorder state
        private int _pressCard = -1;
        private Point _pressPt;
        private bool _isDragging = false;
        private int _dropIndex = -1;

        // Smooth external Explorer Drag-and-Drop Insert state (PDF / JPG / PNG)
        private bool _isExternalDragging = false;
        private int _externalDropCount = 0;
        private int _lastExternalDropIdx = -1;

        private System.Windows.Forms.Timer _autoScrollTimer;
        private readonly ContextMenuStrip _ctxMenu;
        private Font _ctxBoldFont;
        private int _ctxCardIndex = -1;

        private readonly SolidBrush _hoverCardBg = new SolidBrush(Color.FromArgb(239, 246, 255));
        private readonly Pen _hoverCardPen = new Pen(Color.FromArgb(37, 99, 235), 1.6f);
        private readonly SolidBrush _paperBrush = new SolidBrush(Color.White);
        private readonly SolidBrush _shadowBrush = new SolidBrush(Color.FromArgb(28, 15, 23, 42));
        private readonly Pen _thumbBorder = new Pen(Color.FromArgb(203, 213, 225), 1f);
        private readonly SolidBrush _numFg = new SolidBrush(Color.FromArgb(51, 65, 85));
        private readonly SolidBrush _delNumFg = new SolidBrush(Color.FromArgb(185, 28, 28));
        private readonly SolidBrush _barBg = new SolidBrush(Color.FromArgb(250, 248, 250, 252));
        private readonly Pen _barBorder = new Pen(Color.FromArgb(203, 213, 225), 1.1f);
        private readonly SolidBrush _btnHoverBlue = new SolidBrush(Color.FromArgb(219, 234, 254));
        private readonly SolidBrush _btnHoverRed = new SolidBrush(Color.FromArgb(254, 226, 226));
        private readonly SolidBrush _btnHoverGreen = new SolidBrush(Color.FromArgb(220, 252, 231));
        private readonly SolidBrush _delOverlay = new SolidBrush(Color.FromArgb(185, 254, 242, 242));
        private readonly HatchBrush _delHatch = new HatchBrush(HatchStyle.ForwardDiagonal, Color.FromArgb(60, 220, 38, 38), Color.Transparent);
        private readonly SolidBrush _delTagBg = new SolidBrush(Color.FromArgb(225, 185, 28, 28));
        private readonly SolidBrush _rotTagBg = new SolidBrush(Color.FromArgb(225, 29, 78, 216));
        private readonly SolidBrush _imgTagBg = new SolidBrush(Color.FromArgb(220, 15, 118, 110));
        private readonly SolidBrush _tipBg = new SolidBrush(Color.FromArgb(230, 15, 23, 42));
        private readonly SolidBrush _dropBarBrush = new SolidBrush(Color.FromArgb(37, 99, 235));
        private readonly SolidBrush _dropPillBg = new SolidBrush(Color.FromArgb(238, 29, 78, 216));
        private readonly Pen _extDragBorder = new Pen(Color.FromArgb(180, 37, 99, 235), 3f);
        private readonly SolidBrush _extDragTint = new SolidBrush(Color.FromArgb(10, 37, 99, 235));
        private readonly SolidBrush _placeholderBrush = new SolidBrush(Color.FromArgb(241, 245, 249));
        private readonly SolidBrush _addTileBg = new SolidBrush(Color.FromArgb(248, 250, 252));
        private readonly SolidBrush _addTileHoverBg = new SolidBrush(Color.FromArgb(239, 246, 255));
        private readonly Pen _addTileBorder = new Pen(Color.FromArgb(148, 163, 184), 1.6f);
        private readonly Pen _addTileHoverBorder = new Pen(Color.FromArgb(37, 99, 235), 1.8f);
        private readonly SolidBrush _addTileFg = new SolidBrush(Color.FromArgb(71, 85, 105));
        private readonly SolidBrush _addTileSubFg = new SolidBrush(Color.FromArgb(100, 116, 139));
        private readonly SolidBrush _addPlusFg = new SolidBrush(Color.FromArgb(37, 99, 235));
        private readonly Pen _iconDark = new Pen(Color.FromArgb(71, 85, 105), 2.1f);
        private readonly Pen _iconBlue = new Pen(Color.FromArgb(29, 78, 216), 2.2f);
        private readonly Pen _iconRed = new Pen(Color.FromArgb(185, 28, 28), 1.75f);
        private readonly Pen _iconGreen = new Pen(Color.FromArgb(21, 128, 61), 2.0f);
        private readonly Font _numFont = new Font("Segoe UI", 9.5f, FontStyle.Bold);
        private readonly Font _badgeFont = new Font("Segoe UI", 7.5f, FontStyle.Bold);
        private readonly Font _tipFont = new Font("Segoe UI", 8f, FontStyle.Bold);
        private readonly Font _addTitleFont = new Font("Segoe UI", 9.5f, FontStyle.Bold);
        private readonly Font _addSubFont = new Font("Segoe UI", 7.75f, FontStyle.Regular);
        private readonly Font _addPlusFont = new Font("Segoe UI", 26f, FontStyle.Regular);
        private readonly StringFormat _centerSf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

        public int ContentHeight { get; private set; }

        public static bool IsSupportedExternalFile(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                string ext = Path.GetExtension(path);
                if (string.IsNullOrEmpty(ext)) return false;
                ext = ext.ToLowerInvariant();
                return ext == ".pdf" || ext == ".jpg" || ext == ".jpeg" ||
                       ext == ".png" || ext == ".bmp" || ext == ".gif" ||
                       ext == ".tif" || ext == ".tiff";
            }
            catch { return false; }
        }

        public PageGridCanvas()
        {
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw,
                true);
            DoubleBuffered = true;
            AllowDrop = true;
            BackColor = Color.White;
            _iconDark.StartCap = LineCap.Round; _iconDark.EndCap = LineCap.Round;
            _iconBlue.StartCap = LineCap.Round; _iconBlue.EndCap = LineCap.Round;
            _iconRed.StartCap = LineCap.Round; _iconRed.EndCap = LineCap.Round;
            _iconGreen.StartCap = LineCap.Round; _iconGreen.EndCap = LineCap.Round;
            _addTileBorder.DashStyle = DashStyle.Dash;
            _addTileBorder.DashPattern = new float[] { 5f, 4f };
            _addTileHoverBorder.DashStyle = DashStyle.Dash;
            _addTileHoverBorder.DashPattern = new float[] { 5f, 4f };

            _ctxMenu = new ContextMenuStrip();
            BuildContextMenu();

            _autoScrollTimer = new System.Windows.Forms.Timer { Interval = 18 };
            _autoScrollTimer.Tick += (s, e) =>
            {
                if (!_isDragging && !_isExternalDragging) { _autoScrollTimer.Stop(); return; }
                int maxSY = Math.Max(0, ContentHeight - Math.Max(1, ClientSize.Height));
                if (maxSY <= 0) return;
                int delta = 0;
                if (_mouseY < 48) delta = -Math.Max(6, (48 - _mouseY) / 3);
                else if (_mouseY > ClientSize.Height - 48) delta = Math.Max(6, (_mouseY - (ClientSize.Height - 48)) / 3);
                if (delta != 0)
                {
                    int ny = Math.Max(0, Math.Min(maxSY, ScrollY + delta));
                    if (ny != ScrollY)
                    {
                        ScrollY = ny;
                        UpdateDropTarget(new Point(_mouseX, _mouseY));
                        _lastExternalDropIdx = _dropIndex;
                        if (OnContentMetricsChanged != null) OnContentMetricsChanged();
                        Invalidate();
                    }
                }
            };
        }

        private void BuildContextMenu()
        {
            _ctxMenu.Opening += (s, e) =>
            {
                while (_ctxMenu.Items.Count > 0)
                {
                    var old = _ctxMenu.Items[0];
                    _ctxMenu.Items.RemoveAt(0);
                    old.Dispose();
                }
                if (_ctxBoldFont == null)
                    _ctxBoldFont = new Font(_ctxMenu.Font, FontStyle.Bold);

                if (_ctxCardIndex >= 0 && _ctxCardIndex < Cards.Count)
                {
                    int idx = _ctxCardIndex;
                    var card = Cards[idx];

                    var miOpen = new ToolStripMenuItem("Open in Split / Crop View");
                    miOpen.Font = _ctxBoldFont;
                    miOpen.Click += (a, b) => { if (OnOpenCardInSplitView != null) OnOpenCardInSplitView(idx); };
                    _ctxMenu.Items.Add(miOpen);

                    _ctxMenu.Items.Add(new ToolStripSeparator());

                    var miInsBefore = new ToolStripMenuItem("Insert PDF / Image Before...");
                    miInsBefore.Click += (a, b) => { if (OnAddFilesRequested != null) OnAddFilesRequested(idx); };
                    _ctxMenu.Items.Add(miInsBefore);

                    var miInsAfter = new ToolStripMenuItem("Insert PDF / Image After...");
                    miInsAfter.Click += (a, b) => { if (OnAddFilesRequested != null) OnAddFilesRequested(idx + 1); };
                    _ctxMenu.Items.Add(miInsAfter);

                    var miDup = new ToolStripMenuItem("Duplicate Page");
                    miDup.Click += (a, b) => { if (OnDuplicateCard != null) OnDuplicateCard(idx); };
                    _ctxMenu.Items.Add(miDup);

                    _ctxMenu.Items.Add(new ToolStripSeparator());

                    if (!card.Deleted)
                    {
                        var miCw = new ToolStripMenuItem("Rotate 90° Right (CW)");
                        miCw.Click += (a, b) => { if (OnRotateCard != null) OnRotateCard(idx, 90); };
                        _ctxMenu.Items.Add(miCw);

                        var miCcw = new ToolStripMenuItem("Rotate 90° Left (CCW)");
                        miCcw.Click += (a, b) => { if (OnRotateCard != null) OnRotateCard(idx, -90); };
                        _ctxMenu.Items.Add(miCcw);

                        _ctxMenu.Items.Add(new ToolStripSeparator());

                        var miDel = new ToolStripMenuItem("Delete Page");
                        miDel.ForeColor = Color.FromArgb(185, 28, 28);
                        miDel.Click += (a, b) => { if (OnDeleteCard != null) OnDeleteCard(idx); };
                        _ctxMenu.Items.Add(miDel);
                    }
                    else
                    {
                        var miRes = new ToolStripMenuItem("Restore Page");
                        miRes.ForeColor = Color.FromArgb(21, 128, 61);
                        miRes.Click += (a, b) => { if (OnRestoreCard != null) OnRestoreCard(idx); };
                        _ctxMenu.Items.Add(miRes);
                    }
                }
                else
                {
                    var miAdd = new ToolStripMenuItem("Add PDF / JPG / PNG Pages...");
                    miAdd.Font = _ctxBoldFont;
                    miAdd.Click += (a, b) => { if (OnAddFilesRequested != null) OnAddFilesRequested(Cards.Count); };
                    _ctxMenu.Items.Add(miAdd);
                }
            };
        }

        private void CancelInternalDrag()
        {
            if (_pressCard < 0 && !_isDragging) return;
            _pressCard = -1;
            _isDragging = false;
            _dropIndex = -1;
            _autoScrollTimer.Stop();
            if (Capture) Capture = false;
            Cursor = Cursors.Default;
            Invalidate();
        }

        public void RefreshDropTargetAfterScroll()
        {
            if (_isDragging || _isExternalDragging)
                UpdateDropTarget(new Point(_mouseX, _mouseY));
        }

        public void SetCards(List<GridCardModel> cards)
        {
            Cards = cards ?? new List<GridCardModel>();
            _lastFirstVis = -1;
            _lastLastVis = -1;
            if (_hoverCard >= Cards.Count) _hoverCard = -1;
            _hoverAddTile = false;
            _barButtons.Clear();
            CancelInternalDrag();
            RecalcLayout();
            Invalidate();
        }

        private void GetGridMetrics(out int cols, out int startX, out int stepX, out int stepY)
        {
            int availW = Math.Max(CARD_W + OUTER_PAD * 2, ClientSize.Width - OUTER_PAD * 2);
            stepX = CARD_W + GAP_X;
            stepY = CARD_H + GAP_Y;
            cols = Math.Max(1, (availW + GAP_X) / stepX);
            int totalW = cols * CARD_W + (cols - 1) * GAP_X;
            startX = Math.Max(OUTER_PAD, (ClientSize.Width - totalW) / 2);
        }

        public void RecalcLayout()
        {
            int cols, startX, stepX, stepY;
            GetGridMetrics(out cols, out startX, out stepX, out stepY);
            // Reserve 1 extra slot at the end for the trailing "+ Add Pages" card!
            int totalSlots = Cards.Count + 1;
            int rows = (totalSlots + cols - 1) / cols;
            ContentHeight = OUTER_PAD * 2 + rows * CARD_H + (rows - 1) * GAP_Y;
            int maxSY = Math.Max(0, ContentHeight - Math.Max(1, ClientSize.Height));
            if (ScrollY > maxSY) ScrollY = maxSY;
            if (ScrollY < 0) ScrollY = 0;
            if (OnContentMetricsChanged != null) OnContentMetricsChanged();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            _barButtons.Clear();
            RecalcLayout();
            Invalidate();
        }

        private Rectangle GetCardBounds(int index, int cols, int startX, int stepX, int stepY)
        {
            int r = index / cols;
            int c = index % cols;
            int x = startX + c * stepX;
            int y = OUTER_PAD + r * stepY - ScrollY;
            return new Rectangle(x, y, CARD_W, CARD_H);
        }

        private RectangleF GetBarRect(Rectangle cardRect, bool isDeleted)
        {
            int barH = isDeleted ? 48 : 126;
            float bx = cardRect.Right - 4;
            if (bx + BAR_W > ClientSize.Width - 6)
                bx = cardRect.Right - BAR_W - 4;
            float by = cardRect.Top + (cardRect.Height - 28 - barH) * 0.5f;
            return new RectangleF(bx, by, BAR_W, barH);
        }

        private int HitTestCard(Point pt)
        {
            int cols, startX, stepX, stepY;
            GetGridMetrics(out cols, out startX, out stepX, out stepY);
            for (int i = 0; i < Cards.Count; i++)
            {
                var r = GetCardBounds(i, cols, startX, stepX, stepY);
                if (r.Bottom < 0 || r.Top > ClientSize.Height) continue;
                if (r.Contains(pt)) return i;
            }
            return -1;
        }

        private bool HitTestAddTile(Point pt)
        {
            int cols, startX, stepX, stepY;
            GetGridMetrics(out cols, out startX, out stepX, out stepY);
            var r = GetCardBounds(Cards.Count, cols, startX, stepX, stepY);
            if (r.Bottom < 0 || r.Top > ClientSize.Height) return false;
            return r.Contains(pt);
        }

        private BarBtnRect HitTestBarBtn(Point pt)
        {
            for (int i = _barButtons.Count - 1; i >= 0; i--)
            {
                if (_barButtons[i].Rect.Contains(pt.X, pt.Y))
                    return _barButtons[i];
            }
            return new BarBtnRect { CardIndex = -1, Kind = BarBtn.None };
        }

        private void UpdateDropTarget(Point pt)
        {
            int cols, startX, stepX, stepY;
            GetGridMetrics(out cols, out startX, out stepX, out stepY);
            if (Cards.Count == 0) { _dropIndex = 0; return; }

            int yContent = pt.Y + ScrollY - OUTER_PAD;
            if (yContent < 0) { _dropIndex = 0; return; }

            int row = yContent / stepY;
            int maxCardRow = (Cards.Count - 1) / cols;
            if (row > maxCardRow)
            {
                _dropIndex = Cards.Count;
                return;
            }

            // Determine nearest slot edge (0..cols) within this row
            float relX = pt.X - startX;
            int col = (int)Math.Round(relX / (float)stepX);
            if (col < 0) col = 0;
            if (col > cols) col = cols;

            int idx = row * cols + col;
            if (idx > Cards.Count) idx = Cards.Count;
            _dropIndex = idx;
        }

        // --- EXTERNAL EXPLORER DRAG & DROP (PDF / JPG / PNG / BMP / GIF / TIFF) ---
        private static int CountSupportedFiles(IDataObject data, out string[] validFiles)
        {
            validFiles = null;
            if (data == null) return 0;
            string[] all = null;
            try
            {
                if (!data.GetDataPresent(DataFormats.FileDrop)) return 0;
                all = data.GetData(DataFormats.FileDrop) as string[];
            }
            catch { return 0; }
            if (all == null || all.Length == 0) return 0;
            var list = new List<string>(all.Length);
            for (int i = 0; i < all.Length; i++)
            {
                try
                {
                    if (IsSupportedExternalFile(all[i]) && File.Exists(all[i]))
                        list.Add(all[i]);
                }
                catch { }
            }
            if (list.Count == 0) return 0;
            validFiles = list.ToArray();
            return validFiles.Length;
        }

        protected override void OnDragEnter(DragEventArgs e)
        {
            base.OnDragEnter(e);
            string[] files;
            int count = CountSupportedFiles(e.Data, out files);
            if (count > 0)
            {
                e.Effect = DragDropEffects.Copy;
                _isExternalDragging = true;
                _externalDropCount = count;
                Point pt = PointToClient(new Point(e.X, e.Y));
                _mouseX = pt.X;
                _mouseY = pt.Y;
                UpdateDropTarget(pt);
                _lastExternalDropIdx = _dropIndex;
                _hoverCard = -1;
                _hoverBtn = BarBtn.None;
                _autoScrollTimer.Start();
                Invalidate();
            }
            else
            {
                e.Effect = DragDropEffects.None;
            }
        }

        protected override void OnDragOver(DragEventArgs e)
        {
            base.OnDragOver(e);
            if (!_isExternalDragging)
            {
                string[] files;
                int count = CountSupportedFiles(e.Data, out files);
                if (count > 0)
                {
                    _isExternalDragging = true;
                    _externalDropCount = count;
                    _autoScrollTimer.Start();
                }
                else
                {
                    e.Effect = DragDropEffects.None;
                    return;
                }
            }

            e.Effect = DragDropEffects.Copy;
            Point pt = PointToClient(new Point(e.X, e.Y));
            _mouseX = pt.X;
            _mouseY = pt.Y;
            UpdateDropTarget(pt);
            if (_dropIndex != _lastExternalDropIdx)
            {
                _lastExternalDropIdx = _dropIndex;
                Invalidate();
            }
        }

        protected override void OnDragLeave(EventArgs e)
        {
            base.OnDragLeave(e);
            if (_isExternalDragging)
            {
                _isExternalDragging = false;
                _externalDropCount = 0;
                _dropIndex = -1;
                _lastExternalDropIdx = -1;
                _autoScrollTimer.Stop();
                Invalidate();
            }
        }

        protected override void OnDragDrop(DragEventArgs e)
        {
            base.OnDragDrop(e);
            string[] files;
            int count = CountSupportedFiles(e.Data, out files);
            int insertIdx = _dropIndex >= 0 ? _dropIndex : Cards.Count;
            if (insertIdx > Cards.Count) insertIdx = Cards.Count;

            _isExternalDragging = false;
            _externalDropCount = 0;
            _dropIndex = -1;
            _lastExternalDropIdx = -1;
            _autoScrollTimer.Stop();
            Invalidate();

            if (count > 0 && OnExternalFilesDropped != null)
            {
                Point pt = PointToClient(new Point(e.X, e.Y));
                // Re-compute exact target slot right at drop point
                UpdateDropTarget(pt);
                if (_dropIndex >= 0 && _dropIndex <= Cards.Count) insertIdx = _dropIndex;
                _dropIndex = -1;
                OnExternalFilesDropped(files, insertIdx);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            _mouseX = e.X;
            _mouseY = e.Y;

            if (_pressCard >= 0)
            {
                if (!_isDragging)
                {
                    if (Math.Abs(e.X - _pressPt.X) > 6 || Math.Abs(e.Y - _pressPt.Y) > 6)
                    {
                        _isDragging = true;
                        _hoverBtn = BarBtn.None;
                        _hoverAddTile = false;
                        _autoScrollTimer.Start();
                        Cursor = Cursors.SizeAll;
                    }
                }
                if (_isDragging)
                {
                    UpdateDropTarget(e.Location);
                    Invalidate();
                    return;
                }
            }

            // Priority 1: Hovering action bar buttons beside current hovered card
            var bb = HitTestBarBtn(e.Location);
            if (bb.Kind != BarBtn.None)
            {
                bool ch = bb.CardIndex != _hoverCard || bb.Kind != _hoverBtn || _hoverAddTile;
                _hoverCard = bb.CardIndex;
                _hoverBtn = bb.Kind;
                _hoverAddTile = false;
                Cursor = Cursors.Hand;
                if (ch) Invalidate();
                return;
            }

            // Priority 2: Hovering card OR keeping bar open while cursor moves right onto the floating bar
            int hit = HitTestCard(e.Location);
            if (hit < 0 && _hoverCard >= 0 && _hoverCard < Cards.Count)
            {
                int cols, startX, stepX, stepY;
                GetGridMetrics(out cols, out startX, out stepX, out stepY);
                var cr = GetCardBounds(_hoverCard, cols, startX, stepX, stepY);
                var br = GetBarRect(cr, Cards[_hoverCard].Deleted);
                var bridge = RectangleF.Union(new RectangleF(cr.X, cr.Y, cr.Width, cr.Height), RectangleF.Inflate(br, 6, 6));
                if (bridge.Contains(e.X, e.Y))
                    hit = _hoverCard;
            }

            bool hitAdd = (hit < 0) && HitTestAddTile(e.Location);
            bool changed = (hit != _hoverCard) || (_hoverBtn != BarBtn.None) || (hitAdd != _hoverAddTile);
            _hoverCard = hit;
            _hoverBtn = BarBtn.None;
            _hoverAddTile = hitAdd;
            Cursor = (hit >= 0 || hitAdd) ? Cursors.Hand : Cursors.Default;
            if (changed) Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (!_isDragging)
            {
                _hoverCard = -1;
                _hoverBtn = BarBtn.None;
                _hoverAddTile = false;
                _barButtons.Clear();
                Invalidate();
            }
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture && (_pressCard >= 0 || _isDragging))
            {
                CancelInternalDrag();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();

            if (e.Button == MouseButtons.Right)
            {
                _ctxCardIndex = HitTestCard(e.Location);
                _ctxMenu.Show(this, e.Location);
                return;
            }

            if (e.Button != MouseButtons.Left) return;

            var bb = HitTestBarBtn(e.Location);
            if (bb.Kind != BarBtn.None && bb.CardIndex >= 0 && bb.CardIndex < Cards.Count)
            {
                if (bb.Kind == BarBtn.RotateCW && OnRotateCard != null) OnRotateCard(bb.CardIndex, 90);
                else if (bb.Kind == BarBtn.RotateCCW && OnRotateCard != null) OnRotateCard(bb.CardIndex, -90);
                else if (bb.Kind == BarBtn.Delete && OnDeleteCard != null) OnDeleteCard(bb.CardIndex);
                else if (bb.Kind == BarBtn.Restore && OnRestoreCard != null) OnRestoreCard(bb.CardIndex);
                return;
            }

            int hit = HitTestCard(e.Location);
            if (hit >= 0)
            {
                _pressCard = hit;
                _pressPt = e.Location;
                _isDragging = false;
                Capture = true;
                return;
            }

            if (HitTestAddTile(e.Location))
            {
                if (OnAddFilesRequested != null) OnAddFilesRequested(Cards.Count);
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            if (_pressCard >= 0)
            {
                int from = _pressCard;
                bool wasDrag = _isDragging;
                int drop = _dropIndex;
                _pressCard = -1;
                _isDragging = false;
                _dropIndex = -1;
                _autoScrollTimer.Stop();
                Capture = false;
                Cursor = Cursors.Hand;

                if (wasDrag && drop >= 0 && drop != from && drop != from + 1)
                {
                    if (OnReorderCard != null) OnReorderCard(from, drop);
                }
                Invalidate();
            }
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (e.Button != MouseButtons.Left) return;
            var bb = HitTestBarBtn(e.Location);
            if (bb.Kind != BarBtn.None) return;
            int hit = HitTestCard(e.Location);
            if (hit >= 0 && OnOpenCardInSplitView != null)
                OnOpenCardInSplitView(hit);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (OnWheelScroll != null) OnWheelScroll(e.Delta);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            _barButtons.Clear();

            g.SmoothingMode = SmoothingMode.AntiAlias;
            int cols, startX, stepX, stepY;
            GetGridMetrics(out cols, out startX, out stepX, out stepY);
            if (Cards.Count > 0)
            {
                int firstRow = Math.Max(0, (ScrollY - OUTER_PAD) / stepY);
                int lastRow = Math.Max(firstRow, (ScrollY + Math.Max(1, ClientSize.Height) - OUTER_PAD) / stepY);
                int firstVis = Math.Max(0, Math.Min(Cards.Count - 1, firstRow * cols));
                int lastVis = Math.Max(firstVis, Math.Min(Cards.Count - 1, (lastRow + 1) * cols - 1));
                if (firstVis != _lastFirstVis || lastVis != _lastLastVis || cols != _lastCols)
                {
                    _lastFirstVis = firstVis;
                    _lastLastVis = lastVis;
                    _lastCols = cols;
                    if (OnVisibleRangeChanged != null) OnVisibleRangeChanged(firstVis, lastVis, cols);
                }
            }
            else if (_lastFirstVis != -1)
            {
                _lastFirstVis = -1; _lastLastVis = -1;
            }

            int outputNum = 0;
            for (int i = 0; i < Cards.Count; i++)
            {
                var card = Cards[i];
                if (!card.Deleted) outputNum++;

                var cr = GetCardBounds(i, cols, startX, stepX, stepY);
                if (cr.Bottom < -40 || cr.Top > ClientSize.Height + 40) continue;

                bool isHovered = (!_isDragging && !_isExternalDragging && i == _hoverCard);
                bool isDragged = (_isDragging && i == _pressCard);

                if (isHovered)
                {
                    g.FillRectangle(_hoverCardBg, cr);
                    g.DrawRectangle(_hoverCardPen, cr.X, cr.Y, cr.Width - 1, cr.Height - 1);
                }

                // Draw thumbnail inside padded frame
                DrawThumbnail(g, card, cr, isDragged);

                // Page number centered under thumbnail (using cached brush — zero leak!)
                string numStr = card.Deleted ? "DEL" : outputNum.ToString(CultureInfo.InvariantCulture);
                var nsz = g.MeasureString(numStr, _numFont);
                g.DrawString(numStr, _numFont, card.Deleted ? _delNumFg : _numFg,
                    cr.X + (cr.Width - nsz.Width) * 0.5f, cr.Bottom - 24f);
            }

            // Trailing "+ Add PDF / Image" card (Adobe Acrobat Pro Organize Pages style!)
            var addRect = GetCardBounds(Cards.Count, cols, startX, stepX, stepY);
            if (addRect.Bottom >= -40 && addRect.Top <= ClientSize.Height + 40)
            {
                DrawAddTile(g, addRect, _hoverAddTile || (_isExternalDragging && _dropIndex == Cards.Count));
            }

            // Subtle blue drop frame while dragging external PDF/JPG/PNG files over grid
            if (_isExternalDragging)
            {
                g.FillRectangle(_extDragTint, ClientRectangle);
                g.DrawRectangle(_extDragBorder, 2, 2, Math.Max(1, ClientSize.Width - 5), Math.Max(1, ClientSize.Height - 5));
            }

            // Drop indicator vertical blue bar while reordering OR dragging external files!
            if ((_isDragging || _isExternalDragging) && _dropIndex >= 0)
            {
                int slot = Math.Min(Cards.Count, _dropIndex);
                int r, c;
                if (Cards.Count == 0)
                {
                    r = 0; c = 0;
                }
                else if (slot == Cards.Count)
                {
                    r = (Cards.Count - 1) / cols;
                    c = (Cards.Count - 1) % cols + 1;
                }
                else
                {
                    r = slot / cols;
                    c = slot % cols;
                }
                float lx = startX + c * stepX - GAP_X * 0.5f - 2f;
                if (lx < 4f) lx = 4f;
                if (lx > ClientSize.Width - 10f) lx = ClientSize.Width - 10f;
                float ly = OUTER_PAD + r * stepY - ScrollY + 12f;
                float lh = CARD_H - 36f;
                using (var lp = RoundRect(new RectangleF(lx, ly, 4f, lh), 2f))
                    g.FillPath(_dropBarBrush, lp);
                g.FillEllipse(_dropBarBrush, lx - 4f, ly - 5f, 12f, 12f);
                g.FillEllipse(_dropBarBrush, lx - 4f, ly + lh - 6f, 12f, 12f);

                if (_isExternalDragging)
                {
                    string lbl = string.Format(CultureInfo.InvariantCulture,
                        "+ Drop {0} file{1} here (pos #{2})",
                        _externalDropCount, _externalDropCount == 1 ? "" : "s", slot + 1);
                    var lsz = g.MeasureString(lbl, _tipFont);
                    float px = Math.Max(8, Math.Min(ClientSize.Width - lsz.Width - 22, lx - lsz.Width * 0.5f));
                    float py = Math.Max(8, ly - 30f);
                    using (var pp = RoundRect(new RectangleF(px, py, lsz.Width + 14, lsz.Height + 5), 6f))
                        g.FillPath(_dropPillBg, pp);
                    g.DrawString(lbl, _tipFont, Brushes.White, px + 7, py + 2.5f);
                }
            }

            // Floating ghost card following cursor during internal reorder drag!
            if (_isDragging && _pressCard >= 0 && _pressCard < Cards.Count)
            {
                var gc = Cards[_pressCard];
                var gr = new Rectangle(_mouseX - CARD_W / 2, _mouseY - CARD_H / 2 + 12, CARD_W, CARD_H);
                using (var sp = RoundRect(new RectangleF(gr.X + 4, gr.Y + 6, gr.Width, gr.Height), 8f))
                using (var sb = new SolidBrush(Color.FromArgb(45, 15, 23, 42)))
                    g.FillPath(sb, sp);
                using (var gp = RoundRect(new RectangleF(gr.X, gr.Y, gr.Width, gr.Height), 8f))
                using (var gb = new SolidBrush(Color.FromArgb(230, 239, 246, 255)))
                {
                    g.FillPath(gb, gp);
                    g.DrawPath(_hoverCardPen, gp);
                }
                DrawThumbnail(g, gc, gr, false);
            }

            // Vertical Floating Action Bar right beside hovered card
            if (!_isDragging && !_isExternalDragging && _hoverCard >= 0 && _hoverCard < Cards.Count)
            {
                var hc = Cards[_hoverCard];
                var cr = GetCardBounds(_hoverCard, cols, startX, stepX, stepY);
                if (cr.Bottom >= 0 && cr.Top <= ClientSize.Height)
                    DrawHoverActionBar(g, _hoverCard, hc, cr);
            }

            // Crisp tooltip for hovered action button
            if (!_isDragging && !_isExternalDragging && _hoverBtn != BarBtn.None)
            {
                string tip = "";
                if (_hoverBtn == BarBtn.RotateCW) tip = "Rotate 90° Clockwise (Right)";
                else if (_hoverBtn == BarBtn.RotateCCW) tip = "Rotate 90° Anti-Clockwise (Left)";
                else if (_hoverBtn == BarBtn.Delete) tip = "Delete Page (Yes/No Warning)";
                else if (_hoverBtn == BarBtn.Restore) tip = "Restore Deleted Page";
                var sz = g.MeasureString(tip, _tipFont);
                float tx = Math.Max(8, Math.Min(ClientSize.Width - sz.Width - 18, _mouseX - sz.Width * 0.5f));
                float ty = Math.Max(8, _mouseY - 30);
                using (var tp = RoundRect(new RectangleF(tx, ty, sz.Width + 10, sz.Height + 4), 4f))
                    g.FillPath(_tipBg, tp);
                g.DrawString(tip, _tipFont, Brushes.White, tx + 5, ty + 2);
            }
        }

        private void DrawAddTile(Graphics g, Rectangle cr, bool highlight)
        {
            var inner = new RectangleF(cr.X + 12, cr.Y + 12, cr.Width - 24, cr.Height - 40);
            using (var p = RoundRect(inner, 8f))
            {
                g.FillPath(highlight ? _addTileHoverBg : _addTileBg, p);
                g.DrawPath(highlight ? _addTileHoverBorder : _addTileBorder, p);
            }
            var plusRect = new RectangleF(inner.X, inner.Y + 34, inner.Width, 44);
            g.DrawString("+", _addPlusFont, highlight ? _addPlusFg : _addTileFg, plusRect, _centerSf);

            var titleRect = new RectangleF(inner.X + 6, inner.Y + 86, inner.Width - 12, 24);
            g.DrawString("Add Pages", _addTitleFont, highlight ? _addPlusFg : _addTileFg, titleRect, _centerSf);

            var subRect = new RectangleF(inner.X + 6, inner.Y + 112, inner.Width - 12, 34);
            g.DrawString("Drop PDF, JPG, PNG\nor click to browse", _addSubFont, _addTileSubFg, subRect, _centerSf);
        }

        private void DrawThumbnail(Graphics g, GridCardModel card, Rectangle cr, bool faded)
        {
            double wPts = Math.Max(1.0, card.PageWidthPts - card.Crop.Left - card.Crop.Right);
            double hPts = Math.Max(1.0, (card.YBotPts - card.YTopPts) - card.Crop.Top - card.Crop.Bottom);
            bool isTallThumb = (hPts / wPts > 2.2);
            if (isTallThumb) hPts = wPts * 1.414; // readable A4 preview card instead of thin 20px strip!
            bool swapped = (card.ExtraRotate == 90 || card.ExtraRotate == 270);
            double dispW = swapped ? hPts : wPts;
            double dispH = swapped ? wPts : hPts;

            int maxTW = CARD_W - THUMB_PAD * 2;
            int maxTH = CARD_H - 46;
            double scale = Math.Min(maxTW / dispW, maxTH / dispH);
            int tw = Math.Max(20, (int)Math.Round(dispW * scale));
            int th = Math.Max(20, (int)Math.Round(dispH * scale));
            int tx = cr.X + (cr.Width - tw) / 2;
            int ty = cr.Y + (cr.Height - 28 - th) / 2;
            var tr = new Rectangle(tx, ty, tw, th);

            if (!faded)
            {
                g.FillRectangle(_shadowBrush, tr.X + 2, tr.Y + 3, tr.Width, tr.Height);
                g.FillRectangle(_paperBrush, tr);
            }
            else
            {
                g.FillRectangle(_placeholderBrush, tr);
            }

            if (ThumbDrawer != null)
            {
                var gs = g.Save();
                g.SetClip(tr);
                float cx = tr.X + tr.Width * 0.5f;
                float cy = tr.Y + tr.Height * 0.5f;
                int rw = swapped ? th : tw;
                int rh = swapped ? tw : th;
                var drawRect = new RectangleF(cx - rw * 0.5f, cy - rh * 0.5f, rw, rh);

                if (card.ExtraRotate != 0)
                {
                    g.TranslateTransform(cx, cy);
                    g.RotateTransform(card.ExtraRotate);
                    g.TranslateTransform(-cx, -cy);
                }
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;

                bool drawn = ThumbDrawer(card, bmp =>
                {
                    try
                    {
                        if (faded)
                        {
                            using (var ia = new System.Drawing.Imaging.ImageAttributes())
                            {
                                var cm = new System.Drawing.Imaging.ColorMatrix { Matrix33 = 0.35f };
                                ia.SetColorMatrix(cm);
                                var dest = new Rectangle((int)drawRect.X, (int)drawRect.Y, (int)drawRect.Width, (int)drawRect.Height);
                                g.DrawImage(bmp, dest, 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel, ia);
                            }
                        }
                        else
                        {
                            g.DrawImage(bmp, drawRect);
                        }
                    }
                    catch { }
                });

                if (!drawn && !faded)
                    g.FillRectangle(_placeholderBrush, tr);

                g.Restore(gs);
            }

            g.DrawRectangle(_thumbBorder, tr);

            if (card.Deleted)
            {
                g.FillRectangle(_delOverlay, tr);
                g.FillRectangle(_delHatch, tr);
                string dTxt = "DELETED";
                var dsz = g.MeasureString(dTxt, _badgeFont);
                float dx = tr.X + (tr.Width - dsz.Width - 8) * 0.5f;
                float dy = tr.Y + (tr.Height - dsz.Height - 2) * 0.5f;
                using (var dp = RoundRect(new RectangleF(dx, dy, dsz.Width + 8, dsz.Height + 2), 4f))
                    g.FillPath(_delTagBg, dp);
                g.DrawString(dTxt, _badgeFont, Brushes.White, dx + 4, dy + 1);
            }
            else
            {
                if (card.ExtraRotate != 0)
                {
                    string rTxt = card.ExtraRotate + "°";
                    var rsz = g.MeasureString(rTxt, _badgeFont);
                    using (var rp = RoundRect(new RectangleF(tr.X + 4, tr.Y + 4, rsz.Width + 6, rsz.Height + 1), 3f))
                        g.FillPath(_rotTagBg, rp);
                    g.DrawString(rTxt, _badgeFont, Brushes.White, tr.X + 7, tr.Y + 4.5f);
                }
                if (card.IsImage)
                {
                    string iTxt = string.IsNullOrEmpty(card.SourceLabel) ? "IMG" : card.SourceLabel;
                    var isz = g.MeasureString(iTxt, _badgeFont);
                    float ix = tr.Right - isz.Width - 10;
                    float iy = tr.Top + 4;
                    using (var ip = RoundRect(new RectangleF(ix, iy, isz.Width + 6, isz.Height + 1), 3f))
                        g.FillPath(_imgTagBg, ip);
                    g.DrawString(iTxt, _badgeFont, Brushes.White, ix + 3, iy + 0.5f);
                }
            }
        }

        private void DrawHoverActionBar(Graphics g, int cardIndex, GridCardModel card, Rectangle cr)
        {
            var bar = GetBarRect(cr, card.Deleted);
            var sh = new RectangleF(bar.X + 1.5f, bar.Y + 2f, bar.Width, bar.Height);
            using (var sp = RoundRect(sh, 8f))
            using (var sb = new SolidBrush(Color.FromArgb(30, 15, 23, 42)))
                g.FillPath(sb, sp);
            using (var bp = RoundRect(bar, 8f))
            {
                g.FillPath(_barBg, bp);
                g.DrawPath(_barBorder, bp);
            }

            float bx = bar.X + (bar.Width - BTN_SZ) * 0.5f;
            if (card.Deleted)
            {
                var rBtn = new RectangleF(bx, bar.Y + 7, BTN_SZ, BTN_SZ);
                bool hr = (_hoverBtn == BarBtn.Restore);
                if (hr) g.FillEllipse(_btnHoverGreen, rBtn);
                DrawRestoreIcon(g, rBtn.X + BTN_SZ * 0.5f, rBtn.Y + BTN_SZ * 0.5f, _iconGreen);
                _barButtons.Add(new BarBtnRect { CardIndex = cardIndex, Kind = BarBtn.Restore, Rect = rBtn });
                return;
            }

            // 1. Rotate Clockwise (top)
            var bCw = new RectangleF(bx, bar.Y + 7, BTN_SZ, BTN_SZ);
            bool hCw = (_hoverBtn == BarBtn.RotateCW);
            if (hCw) g.FillEllipse(_btnHoverBlue, bCw);
            DrawRotateIcon(g, bCw.X + BTN_SZ * 0.5f, bCw.Y + BTN_SZ * 0.5f, true, hCw ? _iconBlue : _iconDark);
            _barButtons.Add(new BarBtnRect { CardIndex = cardIndex, Kind = BarBtn.RotateCW, Rect = bCw });

            // 2. Rotate Anti-Clockwise (middle)
            var bCcw = new RectangleF(bx, bar.Y + 46, BTN_SZ, BTN_SZ);
            bool hCcw = (_hoverBtn == BarBtn.RotateCCW);
            if (hCcw) g.FillEllipse(_btnHoverBlue, bCcw);
            DrawRotateIcon(g, bCcw.X + BTN_SZ * 0.5f, bCcw.Y + BTN_SZ * 0.5f, false, hCcw ? _iconBlue : _iconDark);
            _barButtons.Add(new BarBtnRect { CardIndex = cardIndex, Kind = BarBtn.RotateCCW, Rect = bCcw });

            // 3. Delete (bottom)
            var bDel = new RectangleF(bx, bar.Y + 85, BTN_SZ, BTN_SZ);
            bool hDel = (_hoverBtn == BarBtn.Delete);
            if (hDel) g.FillEllipse(_btnHoverRed, bDel);
            DrawTrashIcon(g, bDel.X + BTN_SZ * 0.5f, bDel.Y + BTN_SZ * 0.5f, _iconRed);
            _barButtons.Add(new BarBtnRect { CardIndex = cardIndex, Kind = BarBtn.Delete, Rect = bDel });
        }

        private static void DrawRotateIcon(Graphics g, float cx, float cy, bool clockwise, Pen pen)
        {
            float r = 7.4f;
            var box = new RectangleF(cx - r, cy - r, r * 2, r * 2);
            using (var fill = new SolidBrush(pen.Color))
            {
                if (clockwise)
                {
                    g.DrawArc(pen, box, 125f, 255f);
                    double ang = 25.0 * Math.PI / 180.0;
                    float ax = cx + (float)(r * Math.Cos(ang));
                    float ay = cy + (float)(r * Math.Sin(ang));
                    g.FillPolygon(fill, new PointF[] {
                        new PointF(ax - 0.8f, ay + 4.0f),
                        new PointF(ax + 4.0f, ay - 3.2f),
                        new PointF(ax - 4.2f, ay - 2.2f)
                    });
                }
                else
                {
                    g.DrawArc(pen, box, 55f, -255f);
                    double ang = 155.0 * Math.PI / 180.0;
                    float ax = cx + (float)(r * Math.Cos(ang));
                    float ay = cy + (float)(r * Math.Sin(ang));
                    g.FillPolygon(fill, new PointF[] {
                        new PointF(ax + 0.8f, ay + 4.0f),
                        new PointF(ax - 4.0f, ay - 3.2f),
                        new PointF(ax + 4.2f, ay - 2.2f)
                    });
                }
            }
        }

        private static void DrawTrashIcon(Graphics g, float cx, float cy, Pen pen)
        {
            using (var ribPen = new Pen(pen.Color, 1.35f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.DrawLine(pen, cx - 7.2f, cy - 4.5f, cx + 7.2f, cy - 4.5f);
                g.DrawRectangle(ribPen, cx - 2.8f, cy - 7.8f, 5.6f, 3.0f);
                g.DrawPolygon(pen, new PointF[] {
                    new PointF(cx - 5.6f, cy - 4.2f),
                    new PointF(cx + 5.6f, cy - 4.2f),
                    new PointF(cx + 4.2f, cy + 7.8f),
                    new PointF(cx - 4.2f, cy + 7.8f)
                });
                g.DrawLine(ribPen, cx - 2.1f, cy - 1.2f, cx - 1.6f, cy + 5.0f);
                g.DrawLine(ribPen, cx, cy - 1.2f, cx, cy + 5.0f);
                g.DrawLine(ribPen, cx + 2.1f, cy - 1.2f, cx + 1.6f, cy + 5.0f);
            }
        }

        private static void DrawRestoreIcon(Graphics g, float cx, float cy, Pen pen)
        {
            var box = new RectangleF(cx - 6.0f, cy - 4.5f, 12f, 9.5f);
            g.DrawArc(pen, box, -160f, 250f);
            g.DrawLine(pen, cx - 5.8f, cy - 1.2f, cx - 1.8f, cy - 3.6f);
            g.DrawLine(pen, cx - 5.8f, cy - 1.2f, cx - 4.0f, cy - 5.6f);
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

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _autoScrollTimer.Dispose();
                if (_ctxBoldFont != null) { _ctxBoldFont.Dispose(); _ctxBoldFont = null; }
                while (_ctxMenu.Items.Count > 0)
                {
                    var old = _ctxMenu.Items[0];
                    _ctxMenu.Items.RemoveAt(0);
                    old.Dispose();
                }
                _ctxMenu.Dispose();
                _hoverCardBg.Dispose(); _hoverCardPen.Dispose();
                _paperBrush.Dispose(); _shadowBrush.Dispose(); _thumbBorder.Dispose();
                _numFg.Dispose(); _delNumFg.Dispose(); _barBg.Dispose(); _barBorder.Dispose();
                _btnHoverBlue.Dispose(); _btnHoverRed.Dispose(); _btnHoverGreen.Dispose();
                _delOverlay.Dispose(); _delHatch.Dispose(); _delTagBg.Dispose(); _rotTagBg.Dispose(); _imgTagBg.Dispose();
                _tipBg.Dispose(); _dropBarBrush.Dispose(); _dropPillBg.Dispose();
                _extDragBorder.Dispose(); _extDragTint.Dispose(); _placeholderBrush.Dispose();
                _addTileBg.Dispose(); _addTileHoverBg.Dispose(); _addTileBorder.Dispose(); _addTileHoverBorder.Dispose();
                _addTileFg.Dispose(); _addTileSubFg.Dispose(); _addPlusFg.Dispose();
                _iconDark.Dispose(); _iconBlue.Dispose(); _iconRed.Dispose(); _iconGreen.Dispose();
                _numFont.Dispose(); _badgeFont.Dispose(); _tipFont.Dispose();
                _addTitleFont.Dispose(); _addSubFont.Dispose(); _addPlusFont.Dispose();
                _centerSf.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
