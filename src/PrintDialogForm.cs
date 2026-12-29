using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Printing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace PdfSplitApp
{
    internal sealed class SavedPrintSettings
    {
        public string PrinterName = "";
        public int Copies = 1;
        public bool Grayscale = false;
        public int PageScope = 0;      // 0=All, 1=Current, 2=Range
        public int SizingMode = 0;     // 0=Fit, 1=Actual, 2=Shrink, 3=Custom
        public int CustomScalePct = 100;
        public int OrientationMode = 0; // 0=Auto, 1=Portrait, 2=Landscape
        public bool ReversePages = false;
        public string PaperSizeName = "A4";
        public int DarknessMode = 1;    // 0=Normal, 1=Crisp Dark (Adobe-style default), 2=Extra Dark
        public int QualityDpi = 300;    // 200=Fast, 300=Adobe Crisp (default), 600=High

        private const string REG_KEY = @"Software\PdfSplitApp\PrintSettings";

        public static SavedPrintSettings Load()
        {
            var s = new SavedPrintSettings();
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(REG_KEY, false))
                {
                    if (key == null) return s;
                    s.PrinterName = (key.GetValue("PrinterName", "") ?? "").ToString();
                    s.Copies = Math.Max(1, Math.Min(999, Convert.ToInt32(key.GetValue("Copies", 1))));
                    s.Grayscale = Convert.ToInt32(key.GetValue("Grayscale", 0)) != 0;
                    s.SizingMode = Math.Max(0, Math.Min(3, Convert.ToInt32(key.GetValue("SizingMode", 0))));
                    s.CustomScalePct = Math.Max(10, Math.Min(500, Convert.ToInt32(key.GetValue("CustomScalePct", 100))));
                    s.OrientationMode = Math.Max(0, Math.Min(2, Convert.ToInt32(key.GetValue("OrientationMode", 0))));
                    s.ReversePages = Convert.ToInt32(key.GetValue("ReversePages", 0)) != 0;
                    s.PaperSizeName = (key.GetValue("PaperSizeName", "A4") ?? "A4").ToString();
                    s.DarknessMode = Math.Max(0, Math.Min(2, Convert.ToInt32(key.GetValue("DarknessMode", 1))));
                    int dpi = Convert.ToInt32(key.GetValue("QualityDpi", 300));
                    s.QualityDpi = (dpi == 200 || dpi == 600) ? dpi : 300;
                }
            }
            catch { }
            return s;
        }

        public void Save()
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(REG_KEY))
                {
                    if (key == null) return;
                    key.SetValue("PrinterName", PrinterName ?? "");
                    key.SetValue("Copies", Copies);
                    key.SetValue("Grayscale", Grayscale ? 1 : 0);
                    key.SetValue("SizingMode", SizingMode);
                    key.SetValue("CustomScalePct", CustomScalePct);
                    key.SetValue("OrientationMode", OrientationMode);
                    key.SetValue("ReversePages", ReversePages ? 1 : 0);
                    key.SetValue("PaperSizeName", PaperSizeName ?? "A4");
                    key.SetValue("DarknessMode", DarknessMode);
                    key.SetValue("QualityDpi", QualityDpi);
                }
            }
            catch { }
        }
    }

    internal sealed class PrintDialogForm : Form
    {
        [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool OpenPrinter(string pPrinterName, out IntPtr phPrinter, IntPtr pDefault);
        [DllImport("winspool.drv", EntryPoint = "ClosePrinter", SetLastError = true)]
        private static extern bool ClosePrinter(IntPtr hPrinter);
        [DllImport("winspool.drv", EntryPoint = "DocumentPropertiesW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int DocumentProperties(IntPtr hwnd, IntPtr hPrinter, string pDeviceName, IntPtr pDevModeOutput, IntPtr pDevModeInput, int fMode);

        [DllImport("gdi32.dll")]
        private static extern int GetDeviceCaps(IntPtr hdc, int nIndex);
        [DllImport("gdi32.dll")]
        private static extern int SaveDC(IntPtr hdc);
        [DllImport("gdi32.dll")]
        private static extern bool RestoreDC(IntPtr hdc, int nSavedDC);
        [DllImport("gdi32.dll")]
        private static extern int SetMapMode(IntPtr hdc, int iMode);
        [DllImport("gdi32.dll")]
        private static extern int SetStretchBltMode(IntPtr hdc, int iStretchMode);
        [DllImport("gdi32.dll")]
        private static extern bool SetBrushOrgEx(IntPtr hdc, int x, int y, IntPtr lppt);
        [DllImport("gdi32.dll")]
        private static extern int StretchDIBits(IntPtr hdc, int xDest, int yDest, int destWidth, int destHeight,
            int xSrc, int ySrc, int srcWidth, int srcHeight, byte[] lpBits, byte[] lpbmi, uint iUsage, uint rop);

        private const int DM_OUT_BUFFER = 2;
        private const int DM_IN_BUFFER = 8;
        private const int DM_IN_PROMPT = 4;
        private const int GDI_HORZRES = 8;
        private const int GDI_VERTRES = 10;
        private const int GDI_RASTERCAPS = 38;
        private const int GDI_LOGPIXELSX = 88;
        private const int GDI_LOGPIXELSY = 90;
        private const int GDI_PHYSICALWIDTH = 110;
        private const int GDI_PHYSICALHEIGHT = 111;
        private const int GDI_PHYSICALOFFSETX = 112;
        private const int GDI_PHYSICALOFFSETY = 113;
        private const int GDI_RC_STRETCHDIB = 0x2000;
        private const int GDI_MM_TEXT = 1;
        private const int GDI_HALFTONE = 4;
        private const uint GDI_DIB_RGB_COLORS = 0;
        private const uint GDI_SRCCOPY = 0x00CC0020;

        private readonly List<GridCardModel> _items;
        private readonly int _currentItemIndex;
        private readonly Func<GridCardModel, int, Bitmap> _renderSliceBitmap;
        private readonly Func<GridCardModel, int, int, bool, bool, PrintScratchSlot, PrintPageBuffer> _prepareFastPrintPage;
        private readonly string _docTitle;
        private readonly SavedPrintSettings _settings;
        private byte[] _devModeBytes = null;

        private readonly ComboBox _cmbPrinter;
        private readonly Button _btnProps;
        private readonly NumericUpDown _numCopies;
        private readonly CheckBox _chkGrayscale;
        private readonly CheckBox _chkReverse;

        private readonly GroupBox _grpPages;
        private readonly GroupBox _grpSizing;
        private readonly RadioButton _rbAll;
        private readonly RadioButton _rbCurrent;
        private readonly RadioButton _rbRange;
        private readonly TextBox _txtRange;

        private readonly RadioButton _rbFit;
        private readonly RadioButton _rbActual;
        private readonly RadioButton _rbShrink;
        private readonly RadioButton _rbCustom;
        private readonly NumericUpDown _numCustomScale;

        private readonly RadioButton _rbAutoOrient;
        private readonly RadioButton _rbPortrait;
        private readonly RadioButton _rbLandscape;
        private readonly ComboBox _cmbPaper;
        private readonly ComboBox _cmbDarkness;
        private readonly ComboBox _cmbQuality;

        private readonly Label _lblScale;
        private readonly Label _lblPaperDims;
        private readonly PrintPreviewBox _previewBox;
        private readonly Button _btnPrev;
        private readonly TrackBar _trackPage;
        private readonly Button _btnNext;
        private readonly Label _lblPageCount;
        private readonly Button _btnPrint;
        private readonly Button _btnCancel;
        private volatile bool _isPrinting = false;
        private volatile bool _cancelRequested = false;
        private bool _driverIsMono = false;
        private readonly Label _lblDriverMode;
        private float _marginXIn = 0.14f;
        private float _marginYIn = 0.14f;
        private int _previewRequestGen = 0;
        private readonly HashSet<string> _previewInFlight = new HashSet<string>();
        private readonly HashSet<string> _previewFailed = new HashSet<string>();
        private readonly ToolTip _toolTip = new ToolTip();
        private readonly Font _fontBase;
        private readonly Font _fontHint;
        private readonly Font _fontBold;
        private readonly Font _fontDriverMode;
        private readonly Font _fontPrintBtn;

        private List<int> _resolvedIndices = new List<int>();
        private int _previewPos = 0;
        private readonly Dictionary<string, Bitmap> _previewCache = new Dictionary<string, Bitmap>();

        public PrintDialogForm(List<GridCardModel> outputItems, int currentItemIndex, string docTitle, Func<GridCardModel, int, Bitmap> renderSliceBitmap)
            : this(outputItems, currentItemIndex, docTitle, renderSliceBitmap, null)
        {
        }

        public PrintDialogForm(List<GridCardModel> outputItems, int currentItemIndex, string docTitle,
            Func<GridCardModel, int, Bitmap> renderSliceBitmap,
            Func<GridCardModel, int, int, bool, bool, PrintScratchSlot, PrintPageBuffer> prepareFastPrintPage)
        {
            _items = outputItems ?? new List<GridCardModel>();
            _currentItemIndex = Math.Max(0, Math.Min(Math.Max(0, _items.Count - 1), currentItemIndex));
            _docTitle = string.IsNullOrEmpty(docTitle) ? "PDF Document" : docTitle;
            _renderSliceBitmap = renderSliceBitmap;
            _prepareFastPrintPage = prepareFastPrintPage;
            _settings = SavedPrintSettings.Load();

            Text = "Print — " + _docTitle;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(760, 520);
            BackColor = Color.FromArgb(240, 240, 240);
            _fontBase = new Font("Segoe UI", 9f, FontStyle.Regular);
            _fontHint = new Font("Segoe UI", 8f);
            _fontBold = new Font("Segoe UI", 9f, FontStyle.Bold);
            _fontDriverMode = new Font("Segoe UI", 8.0f, FontStyle.Bold);
            _fontPrintBtn = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            Font = _fontBase;

            // --- TOP PRINTER ROW ---
            var lblPrinter = new Label { Text = "Printer:", Location = new Point(16, 17), AutoSize = true };
            _cmbPrinter = new ComboBox
            {
                Location = new Point(70, 14),
                Size = new Size(276, 24),
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            _btnProps = new Button
            {
                Text = "Properties",
                Location = new Point(354, 13),
                Size = new Size(86, 25),
                UseVisualStyleBackColor = true
            };
            _btnProps.Click += BtnProps_Click;

            _chkGrayscale = new CheckBox
            {
                Text = "Grayscale (B&&W)",
                Location = new Point(458, 16),
                AutoSize = true,
                Checked = _settings.Grayscale
            };

            var lblCopies = new Label { Text = "Copies:", Location = new Point(16, 48), AutoSize = true };
            _numCopies = new NumericUpDown
            {
                Location = new Point(70, 45),
                Size = new Size(62, 23),
                Minimum = 1,
                Maximum = 999,
                Value = _settings.Copies
            };

            var lblPaper = new Label { Text = "Paper:", Location = new Point(156, 48), AutoSize = true };
            _cmbPaper = new ComboBox
            {
                Location = new Point(202, 45),
                Size = new Size(144, 24),
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            _cmbPaper.Items.AddRange(new object[] { "A4 (210 × 297 mm)", "Letter (8.5 × 11 in)", "Legal (8.5 × 14 in)", "A5 (148 × 210 mm)", "A3 (297 × 420 mm)" });
            _cmbPaper.SelectedIndex = PaperIndexFromName(_settings.PaperSizeName);

            _chkReverse = new CheckBox
            {
                Text = "Reverse pages",
                Location = new Point(458, 46),
                AutoSize = true,
                Checked = _settings.ReversePages
            };

            var lblDark = new Label { Text = "Ink:", Location = new Point(592, 17), AutoSize = true };
            _cmbDarkness = new ComboBox
            {
                Location = new Point(622, 14),
                Size = new Size(122, 24),
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            _cmbDarkness.Items.AddRange(new object[] { "Normal", "Crisp Dark", "Extra Dark" });
            _cmbDarkness.SelectedIndex = Math.Max(0, Math.Min(2, _settings.DarknessMode));

            var lblQual = new Label { Text = "DPI:", Location = new Point(592, 48), AutoSize = true };
            _cmbQuality = new ComboBox
            {
                Location = new Point(622, 45),
                Size = new Size(122, 24),
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            _cmbQuality.Items.AddRange(new object[] { "Fast (200 DPI)", "Crisp (300 DPI)", "Ultra (600 DPI)" });
            _cmbQuality.SelectedIndex = _settings.QualityDpi == 200 ? 0 : (_settings.QualityDpi == 600 ? 2 : 1);

            // Separator line
            var sep = new Panel { Location = new Point(14, 78), Size = new Size(732, 1), BackColor = Color.FromArgb(208, 208, 208) };

            // --- LEFT: PAGES TO PRINT ---
            var grpPages = new GroupBox
            {
                Text = "Pages to Print",
                Location = new Point(16, 88),
                Size = new Size(376, 114)
            };
            _grpPages = grpPages;
            _rbAll = new RadioButton { Text = "All  (" + _items.Count + " pages)", Location = new Point(14, 24), AutoSize = true, Checked = true };
            _rbCurrent = new RadioButton { Text = "Current page  (#" + (_currentItemIndex + 1) + ")", Location = new Point(14, 50), AutoSize = true };
            _rbRange = new RadioButton { Text = "Pages:", Location = new Point(14, 76), AutoSize = true };
            _txtRange = new TextBox
            {
                Location = new Point(82, 74),
                Size = new Size(216, 23),
                Text = "1" + (_items.Count > 1 ? "-" + _items.Count : ""),
                Enabled = false
            };
            var lblRangeHint = new Label
            {
                Text = "e.g. 1-3, 5",
                ForeColor = Color.FromArgb(100, 116, 139),
                Font = _fontHint,
                Location = new Point(304, 78),
                AutoSize = true
            };
            grpPages.Controls.AddRange(new Control[] { _rbAll, _rbCurrent, _rbRange, _txtRange, lblRangeHint });

            // --- LEFT: PAGE SIZING & HANDLING ---
            var grpSizing = new GroupBox
            {
                Text = "Page Sizing && Handling",
                Location = new Point(16, 210),
                Size = new Size(376, 252)
            };
            _grpSizing = grpSizing;
            _rbFit = new RadioButton { Text = "Fit", Location = new Point(14, 26), AutoSize = true };
            _rbActual = new RadioButton { Text = "Actual size", Location = new Point(14, 52), AutoSize = true };
            _rbShrink = new RadioButton { Text = "Shrink oversized pages", Location = new Point(14, 78), AutoSize = true };
            _rbCustom = new RadioButton { Text = "Custom Scale:", Location = new Point(14, 105), AutoSize = true };
            _numCustomScale = new NumericUpDown
            {
                Location = new Point(118, 103),
                Size = new Size(64, 23),
                Minimum = 10,
                Maximum = 500,
                Value = _settings.CustomScalePct,
                Enabled = false
            };
            var lblPct = new Label { Text = "%", Location = new Point(186, 106), AutoSize = true };

            if (_settings.SizingMode == 1) _rbActual.Checked = true;
            else if (_settings.SizingMode == 2) _rbShrink.Checked = true;
            else if (_settings.SizingMode == 3) { _rbCustom.Checked = true; _numCustomScale.Enabled = true; }
            else _rbFit.Checked = true;

            var sep2 = new Panel { Location = new Point(12, 138), Size = new Size(352, 1), BackColor = Color.FromArgb(215, 215, 215) };

            var lblOrient = new Label { Text = "Orientation:", Location = new Point(14, 148), AutoSize = true, Font = _fontBold };
            _rbAutoOrient = new RadioButton { Text = "Auto portrait/landscape", Location = new Point(14, 170), AutoSize = true };
            _rbPortrait = new RadioButton { Text = "Portrait", Location = new Point(14, 195), AutoSize = true };
            _rbLandscape = new RadioButton { Text = "Landscape", Location = new Point(14, 220), AutoSize = true };
            if (_settings.OrientationMode == 1) _rbPortrait.Checked = true;
            else if (_settings.OrientationMode == 2) _rbLandscape.Checked = true;
            else _rbAutoOrient.Checked = true;

            grpSizing.Controls.AddRange(new Control[]
            {
                _rbFit, _rbActual, _rbShrink, _rbCustom, _numCustomScale, lblPct,
                sep2, lblOrient, _rbAutoOrient, _rbPortrait, _rbLandscape
            });

            // --- RIGHT: LIVE PAPER PREVIEW ---
            _lblScale = new Label { Text = "Scale: 100%", Location = new Point(408, 92), AutoSize = true };
            _lblDriverMode = new Label
            {
                Text = "",
                Location = new Point(628, 92),
                Size = new Size(116, 18),
                TextAlign = ContentAlignment.MiddleRight,
                Font = _fontDriverMode,
                ForeColor = Color.FromArgb(21, 128, 61)
            };
            _lblPaperDims = new Label { Text = "8.27 × 11.69 Inches", Location = new Point(408, 114), AutoSize = true, ForeColor = Color.FromArgb(51, 65, 85) };

            _previewBox = new PrintPreviewBox
            {
                Location = new Point(408, 136),
                Size = new Size(336, 268),
                BackColor = Color.FromArgb(240, 240, 240)
            };

            _btnPrev = new Button { Text = "<", Location = new Point(408, 412), Size = new Size(28, 25), UseVisualStyleBackColor = true };
            _trackPage = new TrackBar
            {
                Location = new Point(440, 412),
                AutoSize = false,
                Size = new Size(272, 24),
                Minimum = 0,
                Maximum = 0,
                TickStyle = TickStyle.None
            };
            _btnNext = new Button { Text = ">", Location = new Point(716, 412), Size = new Size(28, 25), UseVisualStyleBackColor = true };
            _lblPageCount = new Label
            {
                Text = "Page 1 of 1",
                Location = new Point(408, 442),
                Size = new Size(336, 22),
                TextAlign = ContentAlignment.MiddleCenter
            };

            // --- BOTTOM BUTTONS ---
            _btnPrint = new Button
            {
                Text = "Print",
                Location = new Point(552, 476),
                Size = new Size(94, 30),
                BackColor = Color.FromArgb(37, 99, 235),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = _fontPrintBtn,
                Cursor = Cursors.Hand
            };
            _btnPrint.FlatAppearance.BorderSize = 0;
            _btnPrint.Click += BtnPrint_Click;

            var btnCancel = new Button
            {
                Text = "Cancel",
                Location = new Point(654, 476),
                Size = new Size(90, 30),
                DialogResult = DialogResult.Cancel,
                UseVisualStyleBackColor = true
            };
            _btnCancel = btnCancel;
            btnCancel.Click += (s, e) =>
            {
                if (_isPrinting)
                {
                    _cancelRequested = true;
                    _btnCancel.Enabled = false;
                    _lblPageCount.Text = "Cancelling print job...";
                }
            };

            AcceptButton = _btnPrint;
            CancelButton = btnCancel;

            Controls.AddRange(new Control[]
            {
                lblPrinter, _cmbPrinter, _btnProps, _chkGrayscale, lblDark, _cmbDarkness,
                lblCopies, _numCopies, lblPaper, _cmbPaper, _chkReverse, lblQual, _cmbQuality,
                sep, grpPages, grpSizing,
                _lblScale, _lblDriverMode, _lblPaperDims, _previewBox,
                _btnPrev, _trackPage, _btnNext, _lblPageCount,
                _btnPrint, btnCancel
            });

            PopulatePrinters();

            // Event wiring for live instant preview (guard RadioButton double-fire!)
            _cmbPrinter.SelectedIndexChanged += (s, e) => { _devModeBytes = null; RefreshDriverColorMode(); UpdatePreview(); };
            _cmbPaper.SelectedIndexChanged += (s, e) => { RefreshPrinterMargins(); UpdatePreview(); };
            _chkGrayscale.CheckedChanged += (s, e) => UpdatePreview();
            _cmbDarkness.SelectedIndexChanged += (s, e) => UpdatePreview();
            _chkReverse.CheckedChanged += (s, e) => { RebuildResolvedPages(); UpdatePreview(); };
            _rbAll.CheckedChanged += (s, e) => { if (!_rbAll.Checked) return; _txtRange.Enabled = false; RebuildResolvedPages(); UpdatePreview(); };
            _rbCurrent.CheckedChanged += (s, e) => { if (!_rbCurrent.Checked) return; _txtRange.Enabled = false; RebuildResolvedPages(); UpdatePreview(); };
            _rbRange.CheckedChanged += (s, e) => { if (!_rbRange.Checked) return; _txtRange.Enabled = true; RebuildResolvedPages(); UpdatePreview(); };
            _txtRange.TextChanged += (s, e) => { if (_rbRange.Checked) { RebuildResolvedPages(); UpdatePreview(); } };
            _rbFit.CheckedChanged += (s, e) => { if (!_rbFit.Checked) return; _numCustomScale.Enabled = false; UpdatePreview(); };
            _rbActual.CheckedChanged += (s, e) => { if (!_rbActual.Checked) return; _numCustomScale.Enabled = false; UpdatePreview(); };
            _rbShrink.CheckedChanged += (s, e) => { if (!_rbShrink.Checked) return; _numCustomScale.Enabled = false; UpdatePreview(); };
            _rbCustom.CheckedChanged += (s, e) => { if (!_rbCustom.Checked) return; _numCustomScale.Enabled = true; UpdatePreview(); };
            _numCustomScale.ValueChanged += (s, e) => { if (_rbCustom.Checked) UpdatePreview(); };
            _rbAutoOrient.CheckedChanged += (s, e) => { if (!_rbAutoOrient.Checked) return; UpdatePreview(); };
            _rbPortrait.CheckedChanged += (s, e) => { if (!_rbPortrait.Checked) return; UpdatePreview(); };
            _rbLandscape.CheckedChanged += (s, e) => { if (!_rbLandscape.Checked) return; UpdatePreview(); };

            _btnPrev.Click += (s, e) => { if (_previewPos > 0) { _previewPos--; UpdatePreview(); } };
            _btnNext.Click += (s, e) => { if (_previewPos < _resolvedIndices.Count - 1) { _previewPos++; UpdatePreview(); } };
            _trackPage.Scroll += (s, e) => { _previewPos = _trackPage.Value; UpdatePreview(); };

            FormClosing += (s, e) =>
            {
                if (_isPrinting)
                {
                    _cancelRequested = true;
                    e.Cancel = true;
                    _lblPageCount.Text = "Stopping print job safely...";
                }
            };

            FormClosed += (s, e) =>
            {
                _previewRequestGen++;
                if (_previewBox != null) _previewBox.SetPreview(null, SizeF.Empty, 0f, 0f, false, 0, 0, 0f, 0f);
            };

            RebuildResolvedPages();
            RefreshDriverColorMode();
            UpdatePreview();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _previewRequestGen++;
                if (_previewBox != null) _previewBox.SetPreview(null, SizeF.Empty, 0f, 0f, false, 0, 0, 0f, 0f);
                foreach (var kv in _previewCache) { try { kv.Value.Dispose(); } catch { } }
                _previewCache.Clear();
                _previewFailed.Clear();
                _previewInFlight.Clear();
                _toolTip.Dispose();
                if (_fontBase != null) _fontBase.Dispose();
                if (_fontHint != null) _fontHint.Dispose();
                if (_fontBold != null) _fontBold.Dispose();
                if (_fontDriverMode != null) _fontDriverMode.Dispose();
                if (_fontPrintBtn != null) _fontPrintBtn.Dispose();
            }
            base.Dispose(disposing);
        }

        private static bool DetectPrinterDriverMonochrome(string printerName, byte[] devModeBytes)
        {
            if (string.IsNullOrEmpty(printerName)) return false;
            try
            {
                var ps = new PrinterSettings { PrinterName = printerName };
                if (devModeBytes != null && devModeBytes.Length > 0)
                {
                    IntPtr pDm = Marshal.AllocHGlobal(devModeBytes.Length);
                    try
                    {
                        Marshal.Copy(devModeBytes, 0, pDm, devModeBytes.Length);
                        ps.SetHdevmode(pDm);
                        ps.DefaultPageSettings.SetHdevmode(pDm);
                    }
                    finally { Marshal.FreeHGlobal(pDm); }
                }
                return !ps.DefaultPageSettings.Color;
            }
            catch
            {
                return false;
            }
        }

        private void RefreshDriverColorMode()
        {
            string printerName = _cmbPrinter.SelectedItem as string;
            _driverIsMono = DetectPrinterDriverMonochrome(printerName, _devModeBytes);
            if (_driverIsMono)
            {
                _lblDriverMode.Text = "Driver: B&W";
                _lblDriverMode.ForeColor = Color.FromArgb(21, 128, 61);
                _toolTip.SetToolTip(_lblDriverMode, "Printer driver default is Black & White — prints fast Pigment Black (K) ink even when Preview shows Color.");
            }
            else if (!string.IsNullOrEmpty(printerName))
            {
                _lblDriverMode.Text = "Driver: Color";
                _lblDriverMode.ForeColor = Color.FromArgb(71, 85, 105);
                _toolTip.SetToolTip(_lblDriverMode, "Printer driver default is Color.");
            }
            else
            {
                _lblDriverMode.Text = "";
            }
            RefreshPrinterMargins();
        }

        private void RefreshPrinterMargins()
        {
            _marginXIn = 0.14f;
            _marginYIn = 0.14f;
            string printerName = _cmbPrinter.SelectedItem as string;
            if (string.IsNullOrEmpty(printerName)) return;
            try
            {
                var ps = new PrinterSettings { PrinterName = printerName };
                if (_devModeBytes != null && _devModeBytes.Length > 0)
                {
                    IntPtr pDm = Marshal.AllocHGlobal(_devModeBytes.Length);
                    try
                    {
                        Marshal.Copy(_devModeBytes, 0, pDm, _devModeBytes.Length);
                        ps.SetHdevmode(pDm);
                        ps.DefaultPageSettings.SetHdevmode(pDm);
                    }
                    finally { Marshal.FreeHGlobal(pDm); }
                }
                PaperKind targetKind = GetPaperKind(GetSelectedPaperKey());
                foreach (PaperSize pSz in ps.PaperSizes)
                {
                    if (pSz.Kind == targetKind) { ps.DefaultPageSettings.PaperSize = pSz; break; }
                }
                var dp = ps.DefaultPageSettings;
                dp.Landscape = false; // Normalize to portrait before reading hard margins
                var pa = dp.PrintableArea; // in 1/100 in
                var pb = dp.Bounds;        // in 1/100 in
                if (pa.Width > 50f && pa.Height > 50f && pb.Width > 50 && pb.Height > 50)
                {
                    float mx = Math.Max(0f, (pb.Width - pa.Width) * 0.5f) / 100f;
                    float my = Math.Max(0f, (pb.Height - pa.Height) * 0.5f) / 100f;
                    _marginXIn = Math.Max(0.05f, Math.Min(0.60f, mx));
                    _marginYIn = Math.Max(0.05f, Math.Min(0.60f, my));
                }
            }
            catch { }
        }

        private void PopulatePrinters()
        {
            _cmbPrinter.Items.Clear();
            string defaultPrinter = "";
            try
            {
                var ps = new PrinterSettings();
                defaultPrinter = ps.PrinterName ?? "";
            }
            catch { }

            int selectIdx = -1;
            int defaultIdx = -1;
            try
            {
                foreach (string name in PrinterSettings.InstalledPrinters)
                {
                    int idx = _cmbPrinter.Items.Add(name);
                    if (!string.IsNullOrEmpty(_settings.PrinterName) && string.Equals(name, _settings.PrinterName, StringComparison.OrdinalIgnoreCase))
                        selectIdx = idx;
                    if (!string.IsNullOrEmpty(defaultPrinter) && string.Equals(name, defaultPrinter, StringComparison.OrdinalIgnoreCase))
                        defaultIdx = idx;
                }
            }
            catch { }
            if (selectIdx >= 0) _cmbPrinter.SelectedIndex = selectIdx;
            else if (defaultIdx >= 0) _cmbPrinter.SelectedIndex = defaultIdx;
            else if (_cmbPrinter.Items.Count > 0) _cmbPrinter.SelectedIndex = 0;

            _btnProps.Enabled = _cmbPrinter.Items.Count > 0;
            _btnPrint.Enabled = _cmbPrinter.Items.Count > 0 && _items.Count > 0;
        }

        private void BtnProps_Click(object sender, EventArgs e)
        {
            string printerName = _cmbPrinter.SelectedItem as string;
            if (string.IsNullOrEmpty(printerName)) return;

            IntPtr hPrinter;
            if (!OpenPrinter(printerName, out hPrinter, IntPtr.Zero)) return;
            try
            {
                int size = DocumentProperties(Handle, hPrinter, printerName, IntPtr.Zero, IntPtr.Zero, 0);
                if (size <= 0) return;
                IntPtr pDevMode = Marshal.AllocHGlobal(size);
                try
                {
                    bool hasInDm = false;
                    if (_devModeBytes != null && _devModeBytes.Length == size)
                    {
                        Marshal.Copy(_devModeBytes, 0, pDevMode, size);
                        hasInDm = true;
                    }
                    else
                    {
                        int outRc = DocumentProperties(Handle, hPrinter, printerName, pDevMode, IntPtr.Zero, DM_OUT_BUFFER);
                        hasInDm = (outRc >= 0);
                    }

                    int flags = (hasInDm ? DM_IN_BUFFER : 0) | DM_IN_PROMPT | DM_OUT_BUFFER;
                    int rc = DocumentProperties(Handle, hPrinter, printerName, pDevMode, hasInDm ? pDevMode : IntPtr.Zero, flags);
                    if (rc == 1) // IDOK
                    {
                        _devModeBytes = new byte[size];
                        Marshal.Copy(pDevMode, _devModeBytes, 0, size);
                        RefreshDriverColorMode();
                        UpdatePreview();
                    }
                }
                finally { Marshal.FreeHGlobal(pDevMode); }
            }
            finally { ClosePrinter(hPrinter); }
        }

        private static int PaperIndexFromName(string name)
        {
            if (name == "Letter") return 1;
            if (name == "Legal") return 2;
            if (name == "A5") return 3;
            if (name == "A3") return 4;
            return 0; // A4 default
        }

        private string GetSelectedPaperKey()
        {
            switch (_cmbPaper.SelectedIndex)
            {
                case 1: return "Letter";
                case 2: return "Legal";
                case 3: return "A5";
                case 4: return "A3";
                default: return "A4";
            }
        }

        private SizeF GetPaperSizeInches(string key)
        {
            switch (key)
            {
                case "Letter": return new SizeF(8.5f, 11.0f);
                case "Legal": return new SizeF(8.5f, 14.0f);
                case "A5": return new SizeF(5.83f, 8.27f);
                case "A3": return new SizeF(11.69f, 16.54f);
                default: return new SizeF(8.27f, 11.69f); // A4
            }
        }

        private static PaperKind GetPaperKind(string key)
        {
            switch (key)
            {
                case "Letter": return PaperKind.Letter;
                case "Legal": return PaperKind.Legal;
                case "A5": return PaperKind.A5;
                case "A3": return PaperKind.A3;
                default: return PaperKind.A4;
            }
        }

        private void RebuildResolvedPages()
        {
            _resolvedIndices.Clear();
            if (_items.Count == 0) { _previewPos = 0; return; }

            if (_rbAll.Checked)
            {
                for (int i = 0; i < _items.Count; i++) _resolvedIndices.Add(i);
            }
            else if (_rbCurrent.Checked)
            {
                _resolvedIndices.Add(_currentItemIndex);
            }
            else
            {
                string raw = (_txtRange.Text ?? "").Trim();
                raw = System.Text.RegularExpressions.Regex.Replace(raw, @"\s*-\s*", "-");
                var parts = raw.Split(new[] { ',', ';', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                var seen = new HashSet<int>();
                foreach (string part in parts)
                {
                    int dash = part.IndexOf('-');
                    if (dash > 0)
                    {
                        if (part.IndexOf('-', dash + 1) >= 0) continue;
                        int a, b;
                        if (int.TryParse(part.Substring(0, dash), out a) && int.TryParse(part.Substring(dash + 1), out b) && a > 0 && b > 0)
                        {
                            if (a > b) { int t = a; a = b; b = t; }
                            int lo = Math.Max(1, a);
                            int hi = Math.Min(_items.Count, b);
                            for (int p = lo; p <= hi; p++)
                                if (seen.Add(p - 1)) _resolvedIndices.Add(p - 1);
                        }
                    }
                    else if (dash < 0)
                    {
                        int p;
                        if (int.TryParse(part, out p) && p >= 1 && p <= _items.Count && seen.Add(p - 1))
                            _resolvedIndices.Add(p - 1);
                    }
                }
            }

            if (_chkReverse.Checked) _resolvedIndices.Reverse();
            if (_previewPos >= _resolvedIndices.Count) _previewPos = Math.Max(0, _resolvedIndices.Count - 1);
        }

        private void ComputePageLayout(GridCardModel item, SizeF basePaperIn, out SizeF paperOutIn, out bool isLandscape, out float drawWIn, out float drawHIn, out int scalePct)
        {
            int orientMode = _rbPortrait.Checked ? 1 : (_rbLandscape.Checked ? 2 : 0);
            int sizingMode = _rbActual.Checked ? 1 : (_rbShrink.Checked ? 2 : (_rbCustom.Checked ? 3 : 0));
            double customScalePct = (double)_numCustomScale.Value;
            ComputePageLayoutCore(item, basePaperIn, orientMode, sizingMode, customScalePct, _marginXIn, _marginYIn,
                out paperOutIn, out isLandscape, out drawWIn, out drawHIn, out scalePct);
        }

        private static void ComputePageLayoutCore(GridCardModel item, SizeF basePaperIn, int orientMode, int sizingMode, double customScalePct,
            float marginXIn, float marginYIn, out SizeF paperOutIn, out bool isLandscape, out float drawWIn, out float drawHIn, out int scalePct)
        {
            double wPts = Math.Max(1.0, item.PageWidthPts - item.Crop.Left - item.Crop.Right);
            double hPts = Math.Max(1.0, (item.YBotPts - item.YTopPts) - item.Crop.Top - item.Crop.Bottom);
            bool swapped = (item.ExtraRotate == 90 || item.ExtraRotate == 270);
            double dispWPts = swapped ? hPts : wPts;
            double dispHPts = swapped ? wPts : hPts;

            if (orientMode == 1) isLandscape = false;
            else if (orientMode == 2) isLandscape = true;
            else isLandscape = dispWPts > dispHPts;

            paperOutIn = isLandscape ? new SizeF(basePaperIn.Height, basePaperIn.Width) : basePaperIn;
            double pageWIn = dispWPts / 72.0;
            double pageHIn = dispHPts / 72.0;

            // Use selected printer's ACTUAL printable margins (e.g. HP Smart Tank 530: ~0.12 in per side)
            float mx = isLandscape ? marginYIn : marginXIn;
            float my = isLandscape ? marginXIn : marginYIn;
            double availW = Math.Max(0.5, paperOutIn.Width - mx * 2.0);
            double availH = Math.Max(0.5, paperOutIn.Height - my * 2.0);
            double fitScale = Math.Min(availW / pageWIn, availH / pageHIn);

            double finalScale;
            if (sizingMode == 1)
            {
                // Actual size: exact 1:1 physical inches (100%)
                finalScale = 1.0;
            }
            else if (sizingMode == 2)
            {
                // Shrink oversized pages: global Adobe rule + clean 0.10 in safe inner margin (never enlarges smaller pages!)
                if (pageWIn > availW || pageHIn > availH)
                {
                    double shrinkAvailW = Math.Max(0.5, availW - 0.20);
                    double shrinkAvailH = Math.Max(0.5, availH - 0.20);
                    finalScale = Math.Min(shrinkAvailW / pageWIn, shrinkAvailH / pageHIn);
                }
                else
                {
                    finalScale = 1.0;
                }
            }
            else if (sizingMode == 3)
            {
                finalScale = customScalePct / 100.0;
            }
            else
            {
                // Fit: scale UP or DOWN to fill the exact printable area
                finalScale = fitScale;
            }

            drawWIn = (float)(pageWIn * finalScale);
            drawHIn = (float)(pageHIn * finalScale);
            scalePct = Math.Max(1, (int)Math.Round(finalScale * 100.0));
        }

        private void UpdatePreview()
        {
            if (_isPrinting) return;
            int cnt = _resolvedIndices.Count;
            _btnPrint.Enabled = _cmbPrinter.Items.Count > 0 && cnt > 0;
            _trackPage.Maximum = Math.Max(0, cnt - 1);
            _trackPage.Value = Math.Max(0, Math.Min(_trackPage.Maximum, _previewPos));
            _btnPrev.Enabled = _previewPos > 0;
            _btnNext.Enabled = _previewPos < cnt - 1;

            if (cnt == 0)
            {
                _lblPageCount.Text = "No valid pages selected";
                _lblScale.Text = "Scale: —";
                _previewBox.SetPreview(null, SizeF.Empty, 0, 0, false);
                return;
            }

            int itemIdx = _resolvedIndices[_previewPos];
            var item = _items[itemIdx];
            SizeF baseIn = GetPaperSizeInches(GetSelectedPaperKey());
            SizeF paperOutIn;
            bool isLandscape;
            float drawWIn, drawHIn;
            int scalePct;
            ComputePageLayout(item, baseIn, out paperOutIn, out isLandscape, out drawWIn, out drawHIn, out scalePct);

            string modeTag = _rbActual.Checked ? " (Actual)" : (_rbShrink.Checked ? " (Shrink)" : (_rbCustom.Checked ? " (Custom)" : " (Fit)"));
            _lblScale.Text = "Scale: " + scalePct + "%" + modeTag;
            _lblPaperDims.Text = string.Format(CultureInfo.InvariantCulture, "{0:0.00} × {1:0.00} in  •  Content: {2:0.00} × {3:0.00} in ({4})",
                paperOutIn.Width, paperOutIn.Height, drawWIn, drawHIn, isLandscape ? "Landscape" : "Portrait");
            _lblPageCount.Text = string.Format("Page {0} of {1}  (Slice #{2})", _previewPos + 1, cnt, itemIdx + 1);

            // Adobe Acrobat EXACT preview rule:
            // Unticked Grayscale -> COLOR preview!  Ticked Grayscale -> B&W preview!
            // (Actual print still honors printer driver B&W default so HP Smart Tank stays fast & uses pure K ink!)
            bool previewGray = _chkGrayscale.Checked;
            float mx = isLandscape ? _marginYIn : _marginXIn;
            float my = isLandscape ? _marginXIn : _marginYIn;

            Bitmap bmp;
            if (_previewCache.TryGetValue(item.ThumbCacheKey, out bmp))
            {
                _previewBox.SetPreview(bmp, paperOutIn, drawWIn, drawHIn, previewGray, item.ExtraRotate, _cmbDarkness.SelectedIndex, mx, my);
                return;
            }

            // Show immediate paper layout frame (0 ms lag!) and render thumbnail smoothly in background!
            _previewBox.SetPreview(null, paperOutIn, drawWIn, drawHIn, previewGray, item.ExtraRotate, _cmbDarkness.SelectedIndex, mx, my);
            int gen = ++_previewRequestGen;
            string cacheKey = item.ThumbCacheKey;
            if (_previewFailed.Contains(cacheKey) || !_previewInFlight.Add(cacheKey)) return;

            var captureItem = item;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Bitmap rendered = null;
                try { rendered = _renderSliceBitmap(captureItem, 420); }
                catch { rendered = null; }
                if (IsDisposed || !IsHandleCreated)
                {
                    if (rendered != null) rendered.Dispose();
                    return;
                }
                try
                {
                    BeginInvoke((Action)(() =>
                    {
                        _previewInFlight.Remove(cacheKey);
                        if (IsDisposed) { if (rendered != null) rendered.Dispose(); return; }
                        if (rendered != null)
                        {
                            if (!_previewCache.ContainsKey(cacheKey))
                                _previewCache[cacheKey] = rendered;
                            else
                                rendered.Dispose();
                        }
                        else
                        {
                            _previewFailed.Add(cacheKey);
                            return;
                        }
                        if (gen == _previewRequestGen || (_previewPos < _resolvedIndices.Count && _items[_resolvedIndices[_previewPos]].ThumbCacheKey == cacheKey))
                        {
                            UpdatePreview();
                        }
                    }));
                }
                catch { if (rendered != null) rendered.Dispose(); }
            });
        }

        private int GetSelectedQualityDpi()
        {
            if (_cmbQuality.SelectedIndex == 0) return 200;
            if (_cmbQuality.SelectedIndex == 2) return 600;
            return 300;
        }

        private void SaveCurrentSettings()
        {
            _settings.PrinterName = (_cmbPrinter.SelectedItem as string) ?? "";
            _settings.Copies = (int)_numCopies.Value;
            _settings.Grayscale = _chkGrayscale.Checked;
            _settings.ReversePages = _chkReverse.Checked;
            _settings.PaperSizeName = GetSelectedPaperKey();
            _settings.CustomScalePct = (int)_numCustomScale.Value;
            _settings.DarknessMode = Math.Max(0, Math.Min(2, _cmbDarkness.SelectedIndex));
            _settings.QualityDpi = GetSelectedQualityDpi();
            if (_rbActual.Checked) _settings.SizingMode = 1;
            else if (_rbShrink.Checked) _settings.SizingMode = 2;
            else if (_rbCustom.Checked) _settings.SizingMode = 3;
            else _settings.SizingMode = 0;

            if (_rbPortrait.Checked) _settings.OrientationMode = 1;
            else if (_rbLandscape.Checked) _settings.OrientationMode = 2;
            else _settings.OrientationMode = 0;
            _settings.Save();
        }

        private void SetPrintingUiState(bool printing)
        {
            bool enabled = !printing;
            _btnPrint.Enabled = enabled && _cmbPrinter.Items.Count > 0 && _resolvedIndices.Count > 0;
            _btnProps.Enabled = enabled && _cmbPrinter.Items.Count > 0;
            _cmbPrinter.Enabled = enabled;
            _cmbPaper.Enabled = enabled;
            _cmbDarkness.Enabled = enabled;
            _cmbQuality.Enabled = enabled;
            _numCopies.Enabled = enabled;
            _chkGrayscale.Enabled = enabled;
            _chkReverse.Enabled = enabled;
            _grpPages.Enabled = enabled;
            _grpSizing.Enabled = enabled;
            _trackPage.Enabled = enabled;
            if (printing)
            {
                _btnPrev.Enabled = false;
                _btnNext.Enabled = false;
                _btnPrint.Text = "Spooling...";
                _btnCancel.Text = "Stop";
                _btnCancel.DialogResult = DialogResult.None;
            }
            else
            {
                int cnt = _resolvedIndices.Count;
                _btnPrev.Enabled = _previewPos > 0;
                _btnNext.Enabled = _previewPos < cnt - 1;
                _btnPrint.Text = "Print";
                _btnCancel.DialogResult = DialogResult.Cancel;
                _btnCancel.Text = "Cancel";
                _btnCancel.Enabled = true;
            }
        }

        private void BtnPrint_Click(object sender, EventArgs e)
        {
            if (_isPrinting || _resolvedIndices.Count == 0) return;
            string printerName = _cmbPrinter.SelectedItem as string;
            if (string.IsNullOrEmpty(printerName)) return;

            SaveCurrentSettings();
            string paperKey = GetSelectedPaperKey();
            SizeF baseIn = GetPaperSizeInches(paperKey);
            bool userForcedGray = _chkGrayscale.Checked;
            // NEVER override a printer driver default B&W setting back to Color!
            // If user checked Grayscale OR driver default (or Properties) is already Monochrome -> use crisp 8bpp true-black K ink!
            bool driverIsMono = DetectPrinterDriverMonochrome(printerName, _devModeBytes);
            bool effectiveGray = userForcedGray || driverIsMono;
            int darknessMode = Math.Max(0, Math.Min(2, _cmbDarkness.SelectedIndex));
            int targetDpiSetting = GetSelectedQualityDpi();
            int orientModeSnap = _rbPortrait.Checked ? 1 : (_rbLandscape.Checked ? 2 : 0);
            int sizingModeSnap = _rbActual.Checked ? 1 : (_rbShrink.Checked ? 2 : (_rbCustom.Checked ? 3 : 0));
            double customScaleSnap = (double)_numCustomScale.Value;
            float marginXSnap = _marginXIn;
            float marginYSnap = _marginYIn;
            int copies = (int)_numCopies.Value;
            var toPrint = new List<int>(_resolvedIndices);
            byte[] devModeCopy = _devModeBytes != null ? (byte[])_devModeBytes.Clone() : null;
            string docTitle = _docTitle;
            int totalJobs = toPrint.Count;

            _isPrinting = true;
            _cancelRequested = false;
            SetPrintingUiState(true);
            _lblPageCount.Text = string.Format("Preparing 1 of {0}...", totalJobs);

            ThreadPool.QueueUserWorkItem(_ =>
            {
                Exception printErr = null;
                bool wasCancelled = false;
                // Two reusable scratch slots (ping-pong) so 60+ page jobs keep flat RAM with minimal GC pressure!
                var slots = new PrintScratchSlot[] { new PrintScratchSlot(), new PrintScratchSlot() };
                // Double-buffered background prefetch: render page N+1 WHILE page N is spooling to the printer!
                PrintPageBuffer prefetchedBuf = null;
                int prefetchedIdx = -1;
                System.Threading.ManualResetEvent prefetchDone = null;

                Func<int, PrintPageBuffer> preparePage = (idx) =>
                {
                    var it = _items[toPrint[idx]];
                    SizeF pOut; bool isLand; float dwIn, dhIn; int pct;
                    ComputePageLayoutCore(it, baseIn, orientModeSnap, sizingModeSnap, customScaleSnap, marginXSnap, marginYSnap,
                        out pOut, out isLand, out dwIn, out dhIn, out pct);
                    bool swapped = (it.ExtraRotate == 90 || it.ExtraRotate == 270);
                    float unrotWIn = swapped ? dhIn : dwIn;
                    float unrotHIn = swapped ? dwIn : dhIn;
                    int maxPxW = targetDpiSetting >= 600 ? 5400 : (targetDpiSetting <= 200 ? 2400 : 3600);
                    int targetPxW = Math.Min(maxPxW, Math.Max(800, (int)Math.Round(unrotWIn * targetDpiSetting)));
                    bool allowRawDib = (it.ExtraRotate == 0);
                    var slot = slots[idx & 1];

                    if (_prepareFastPrintPage != null)
                    {
                        PrintPageBuffer fastBuf = _prepareFastPrintPage(it, targetPxW, darknessMode, effectiveGray, allowRawDib, slot);
                        if (fastBuf != null)
                        {
                            fastBuf.UnrotWIn = unrotWIn;
                            fastBuf.UnrotHIn = unrotHIn;
                            if (fastBuf.FallbackBitmap != null)
                            {
                                fastBuf.FallbackBitmap.SetResolution(
                                    Math.Max(72f, fastBuf.FallbackBitmap.Width / Math.Max(0.1f, unrotWIn)),
                                    Math.Max(72f, fastBuf.FallbackBitmap.Height / Math.Max(0.1f, unrotHIn)));
                            }
                            return fastBuf;
                        }
                    }

                    Bitmap raw = _renderSliceBitmap(it, targetPxW);
                    if (raw == null) return null;
                    // Adobe-style print polish: snaps dirty scan paper to pure white (skip ink = FAST!),
                    // deepens text strokes to pure jet-black K ink (DARK & CRISP!), and keeps colors vibrant!
                    Bitmap enhanced = EnhanceForPrint(raw, darknessMode, effectiveGray);
                    if (allowRawDib)
                    {
                        PrintPageBuffer dibBuf = BitmapToDibBuffer(enhanced, effectiveGray, slot, unrotWIn, unrotHIn);
                        if (dibBuf != null)
                        {
                            enhanced.Dispose();
                            return dibBuf;
                        }
                    }
                    enhanced.SetResolution(Math.Max(72f, enhanced.Width / Math.Max(0.1f, unrotWIn)),
                                           Math.Max(72f, enhanced.Height / Math.Max(0.1f, unrotHIn)));
                    return new PrintPageBuffer { FallbackBitmap = enhanced, UnrotWIn = unrotWIn, UnrotHIn = unrotHIn };
                };

                Action<int> kickPrefetch = (nextIdx) =>
                {
                    if (_cancelRequested || nextIdx >= totalJobs) return;
                    var ev = new System.Threading.ManualResetEvent(false);
                    prefetchDone = ev;
                    int captureIdx = nextIdx;
                    bool queued = false;
                    try
                    {
                        queued = ThreadPool.QueueUserWorkItem(__ =>
                        {
                            try
                            {
                                if (!_cancelRequested)
                                {
                                    prefetchedBuf = preparePage(captureIdx);
                                    prefetchedIdx = captureIdx;
                                }
                            }
                            catch { prefetchedBuf = null; prefetchedIdx = -1; }
                            finally
                            {
                                try { ev.Set(); } catch (ObjectDisposedException) { }
                            }
                        });
                    }
                    catch { queued = false; }
                    if (!queued)
                    {
                        ev.Dispose();
                        prefetchDone = null;
                    }
                };

                try
                {
                    using (var pd = new PrintDocument())
                    {
                        pd.DocumentName = docTitle;
                        pd.PrinterSettings.PrinterName = printerName;
                        pd.OriginAtMargins = false;
                        pd.PrintController = new StandardPrintController();

                        if (devModeCopy != null)
                        {
                            IntPtr pDm = Marshal.AllocHGlobal(devModeCopy.Length);
                            try
                            {
                                Marshal.Copy(devModeCopy, 0, pDm, devModeCopy.Length);
                                pd.PrinterSettings.SetHdevmode(pDm);
                                pd.DefaultPageSettings.SetHdevmode(pDm);
                            }
                            finally { Marshal.FreeHGlobal(pDm); }
                        }
                        pd.PrinterSettings.Copies = (short)Math.Min(short.MaxValue, copies);

                        PaperKind targetKind = GetPaperKind(paperKey);
                        foreach (PaperSize ps in pd.PrinterSettings.PaperSizes)
                        {
                            if (ps.Kind == targetKind) { pd.DefaultPageSettings.PaperSize = ps; break; }
                        }

                        // Make Driver-B&W and Checked-Grayscale 100% BIT-FOR-BIT IDENTICAL on StartDoc!
                        // Setting BOTH DefaultPageSettings.Color and PrinterSettings.DefaultPageSettings.Color AFTER PaperSize
                        // guarantees HP Smart Tank 530 receives DMCOLOR_MONOCHROME (1) before StartDoc & every page.
                        if (effectiveGray)
                        {
                            pd.DefaultPageSettings.Color = false;
                            pd.PrinterSettings.DefaultPageSettings.Color = false;
                        }

                        int jobIdx = 0;
                        pd.QueryPageSettings += (qs, qe) =>
                        {
                            if (_cancelRequested) { qe.Cancel = true; return; }
                            if (jobIdx < totalJobs)
                            {
                                var it = _items[toPrint[jobIdx]];
                                SizeF pOut; bool isLand; float dw, dh; int pct;
                                ComputePageLayoutCore(it, baseIn, orientModeSnap, sizingModeSnap, customScaleSnap, marginXSnap, marginYSnap,
                                    out pOut, out isLand, out dw, out dh, out pct);
                                qe.PageSettings.Landscape = isLand;
                                // ONLY force Monochrome when requested; leave Color untouched so driver's own B&W setting is 100% honored!
                                if (effectiveGray)
                                    qe.PageSettings.Color = false;
                            }
                        };

                        pd.PrintPage += (ps, pe) =>
                        {
                            if (_cancelRequested) { pe.Cancel = true; pe.HasMorePages = false; wasCancelled = true; return; }
                            if (jobIdx >= totalJobs) { pe.HasMorePages = false; return; }

                            int displayNum = jobIdx + 1;
                            if (!IsDisposed && IsHandleCreated)
                            {
                                try
                                {
                                    BeginInvoke((Action)(() =>
                                    {
                                        if (!IsDisposed)
                                        {
                                            _btnPrint.Text = displayNum + " / " + totalJobs;
                                            _lblPageCount.Text = string.Format("Printing {0} of {1} ({2} DPI)...", displayNum, totalJobs, targetDpiSetting);
                                        }
                                    }));
                                }
                                catch { }
                            }

                            PrintPageBuffer pageBuf = null;
                            if (prefetchDone != null)
                            {
                                prefetchDone.WaitOne();
                                prefetchDone.Dispose();
                                prefetchDone = null;
                                if (prefetchedIdx == jobIdx) pageBuf = prefetchedBuf;
                                else if (prefetchedBuf != null) prefetchedBuf.Dispose();
                                prefetchedBuf = null;
                                prefetchedIdx = -1;
                            }
                            if (pageBuf == null) pageBuf = preparePage(jobIdx);

                            // Start rendering page N+1 IMMEDIATELY (into the alternate ping-pong slot) while page N spools!
                            if (!_cancelRequested && jobIdx + 1 < totalJobs)
                                kickPrefetch(jobIdx + 1);

                            var it = _items[toPrint[jobIdx]];
                            SizeF pOut; bool isLand; float dwIn, dhIn; int pct;
                            ComputePageLayoutCore(it, baseIn, orientModeSnap, sizingModeSnap, customScaleSnap, marginXSnap, marginYSnap,
                                out pOut, out isLand, out dwIn, out dhIn, out pct);

                            using (pageBuf)
                            {
                                if (pageBuf != null)
                                {
                                    bool drawnFast = false;
                                    if (it.ExtraRotate == 0 && pageBuf.DibBits != null && pageBuf.BmpInfoHeader != null && pageBuf.Width > 0 && pageBuf.Height > 0)
                                    {
                                        drawnFast = TryDrawDibToPrinter(pe, pageBuf, dwIn, dhIn);
                                    }

                                    if (!drawnFast)
                                    {
                                        Bitmap bmp = pageBuf.GetOrCreateFallbackBitmap();
                                        if (bmp != null)
                                        {
                                            var g = pe.Graphics;
                                            g.CompositingMode = CompositingMode.SourceCopy;
                                            g.CompositingQuality = CompositingQuality.HighSpeed;
                                            g.InterpolationMode = InterpolationMode.Bilinear;
                                            g.PixelOffsetMode = PixelOffsetMode.Half;
                                            g.SmoothingMode = SmoothingMode.None;

                                            // Compensate physical HardMarginX/Y so output sits millimeter-centered like Adobe Acrobat!
                                            float hardX = pe.PageSettings.HardMarginX;
                                            float hardY = pe.PageSettings.HardMarginY;
                                            float w100 = dwIn * 100f;
                                            float h100 = dhIn * 100f;
                                            float px = (pe.PageBounds.Width - w100) * 0.5f - hardX;
                                            float py = (pe.PageBounds.Height - h100) * 0.5f - hardY;

                                            var gs = g.Save();
                                            float cx = px + w100 * 0.5f;
                                            float cy = py + h100 * 0.5f;
                                            bool swapped = (it.ExtraRotate == 90 || it.ExtraRotate == 270);
                                            float rw = swapped ? h100 : w100;
                                            float rh = swapped ? w100 : h100;
                                            var drawR = new Rectangle((int)Math.Round(cx - rw * 0.5f), (int)Math.Round(cy - rh * 0.5f),
                                                Math.Max(1, (int)Math.Round(rw)), Math.Max(1, (int)Math.Round(rh)));

                                            if (it.ExtraRotate != 0)
                                            {
                                                g.TranslateTransform(cx, cy);
                                                g.RotateTransform(it.ExtraRotate);
                                                g.TranslateTransform(-cx, -cy);
                                            }

                                            // Image is already enhanced + pure 8bpp grayscale (if B&W) or rich RGB24 (if Color)!
                                            g.DrawImage(bmp, drawR, 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel);
                                            g.Restore(gs);
                                        }
                                    }
                                }
                            }

                            jobIdx++;
                            pe.HasMorePages = !_cancelRequested && (jobIdx < totalJobs);
                            if (_cancelRequested) { pe.Cancel = true; wasCancelled = true; }
                        };

                        pd.Print();
                    }
                }
                catch (Exception ex)
                {
                    printErr = ex;
                }
                finally
                {
                    if (prefetchDone != null)
                    {
                        try { prefetchDone.WaitOne(); } catch { }
                        try { prefetchDone.Dispose(); } catch { }
                        prefetchDone = null;
                    }
                    if (prefetchedBuf != null)
                    {
                        try { prefetchedBuf.Dispose(); } catch { }
                        prefetchedBuf = null;
                    }
                    _isPrinting = false;
                    if (!IsDisposed && IsHandleCreated)
                    {
                        try
                        {
                            BeginInvoke((Action)(() =>
                            {
                                if (IsDisposed) return;
                                SetPrintingUiState(false);

                                if (printErr != null)
                                {
                                    MessageBox.Show(this, "Print nahi ho saka:\n\n" + printErr.Message, "Print Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                                    UpdatePreview();
                                }
                                else if (wasCancelled || _cancelRequested)
                                {
                                    _lblPageCount.Text = "Print cancelled.";
                                }
                                else
                                {
                                    DialogResult = DialogResult.OK;
                                    Close();
                                }
                            }));
                        }
                        catch { }
                    }
                }
            });
        }

        private static bool TryDrawDibToPrinter(PrintPageEventArgs pe, PrintPageBuffer buf, float dwIn, float dhIn)
        {
            IntPtr hdc = IntPtr.Zero;
            int saved = 0;
            try
            {
                hdc = pe.Graphics.GetHdc();
                int rasterCaps = GetDeviceCaps(hdc, GDI_RASTERCAPS);
                if ((rasterCaps & GDI_RC_STRETCHDIB) == 0) return false;

                int dpiX = GetDeviceCaps(hdc, GDI_LOGPIXELSX);
                int dpiY = GetDeviceCaps(hdc, GDI_LOGPIXELSY);
                if (dpiX <= 0 || dpiY <= 0) return false;

                int physW = GetDeviceCaps(hdc, GDI_PHYSICALWIDTH);
                int physH = GetDeviceCaps(hdc, GDI_PHYSICALHEIGHT);
                int offX = GetDeviceCaps(hdc, GDI_PHYSICALOFFSETX);
                int offY = GetDeviceCaps(hdc, GDI_PHYSICALOFFSETY);
                if (physW <= 0 || physH <= 0)
                {
                    physW = GetDeviceCaps(hdc, GDI_HORZRES);
                    physH = GetDeviceCaps(hdc, GDI_VERTRES);
                    offX = 0;
                    offY = 0;
                }

                float wPx = dwIn * dpiX;
                float hPx = dhIn * dpiY;
                int destX = (int)Math.Round((physW - wPx) * 0.5f - offX);
                int destY = (int)Math.Round((physH - hPx) * 0.5f - offY);
                int destW = Math.Max(1, (int)Math.Round(wPx));
                int destH = Math.Max(1, (int)Math.Round(hPx));

                saved = SaveDC(hdc);
                SetMapMode(hdc, GDI_MM_TEXT);
                SetStretchBltMode(hdc, GDI_HALFTONE);
                SetBrushOrgEx(hdc, 0, 0, IntPtr.Zero);

                int rc = StretchDIBits(hdc, destX, destY, destW, destH,
                    0, 0, buf.Width, buf.Height,
                    buf.DibBits, buf.BmpInfoHeader, GDI_DIB_RGB_COLORS, GDI_SRCCOPY);
                return rc > 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (hdc != IntPtr.Zero)
                {
                    if (saved != 0) { try { RestoreDC(hdc, saved); } catch { } }
                    try { pe.Graphics.ReleaseHdc(hdc); } catch { }
                }
            }
        }

        internal static bool TryParseUncompressedBmp(byte[] bmp, int byteLen, out int dataOff, out int width, out int absHeight, out bool topDown, out int bppBytes, out int srcStride)
        {
            dataOff = 0; width = 0; absHeight = 0; topDown = false; bppBytes = 0; srcStride = 0;
            if (bmp == null || byteLen < 54 || byteLen > bmp.Length) return false;
            if (bmp[0] != (byte)'B' || bmp[1] != (byte)'M') return false;
            int dibSize = BitConverter.ToInt32(bmp, 14);
            if (dibSize < 40) return false;
            int comp = BitConverter.ToInt32(bmp, 30);
            if (comp != 0) return false; // BI_RGB only
            int bpp = BitConverter.ToInt16(bmp, 28);
            if (bpp != 24 && bpp != 32) return false;
            int w = BitConverter.ToInt32(bmp, 18);
            int h = BitConverter.ToInt32(bmp, 22);
            if (w <= 0 || h == 0 || h == int.MinValue) return false;
            int ah = Math.Abs(h);
            int dOff = BitConverter.ToInt32(bmp, 10);
            int bB = bpp / 8;
            long strideL = ((long)w * bB + 3L) & ~3L;
            if (dOff < 14 + dibSize || strideL <= 0 || strideL > int.MaxValue) return false;
            if ((long)dOff + strideL * ah > byteLen) return false;
            dataOff = dOff;
            width = w;
            absHeight = ah;
            topDown = h < 0;
            bppBytes = bB;
            srcStride = (int)strideL;
            return true;
        }

        private static void BuildPrintLuts(int darknessMode, out byte[] lut, out byte[] colorLut, out int neutralSatMax)
        {
            darknessMode = Math.Max(0, Math.Min(2, darknessMode));
            lut = new byte[256];
            if (darknessMode == 0)
            {
                for (int i = 0; i < 256; i++) lut[i] = (byte)i;
            }
            else
            {
                double whitePt = darknessMode == 2 ? 216.0 : 234.0;
                double blackPt = darknessMode == 2 ? 78.0 : 48.0;
                double gamma = darknessMode == 2 ? 1.55 : 1.32;
                double span = Math.Max(1.0, whitePt - blackPt);
                for (int i = 0; i < 256; i++)
                {
                    if (i >= whitePt) lut[i] = 255;
                    else if (i <= blackPt) lut[i] = 0;
                    else
                    {
                        double norm = (i - blackPt) / span;
                        double dark = Math.Pow(norm, gamma);
                        lut[i] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(dark * 255.0)));
                    }
                }
            }

            colorLut = null;
            neutralSatMax = darknessMode == 2 ? 32 : 24;
            if (darknessMode > 0)
            {
                colorLut = new byte[256];
                double cGamma = darknessMode == 2 ? 1.18 : 1.08;
                double cWhite = darknessMode == 2 ? 242.0 : 248.0;
                for (int i = 0; i < 256; i++)
                {
                    double v = Math.Min(1.0, i / cWhite);
                    colorLut[i] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(Math.Pow(v, cGamma) * 255.0)));
                }
            }
        }

        private static byte[] BuildBitmapInfoHeader(int w, int h, bool grayscale, int imageBytes)
        {
            byte[] bmi = new byte[grayscale ? (40 + 256 * 4) : 40];
            BitConverter.GetBytes(40).CopyTo(bmi, 0);
            BitConverter.GetBytes(w).CopyTo(bmi, 4);
            BitConverter.GetBytes(h).CopyTo(bmi, 8); // positive = universal bottom-up BI_RGB
            BitConverter.GetBytes((short)1).CopyTo(bmi, 12);
            BitConverter.GetBytes((short)(grayscale ? 8 : 24)).CopyTo(bmi, 14);
            BitConverter.GetBytes(imageBytes).CopyTo(bmi, 20);
            if (grayscale)
            {
                BitConverter.GetBytes(256).CopyTo(bmi, 32);
                for (int i = 0; i < 256; i++)
                {
                    int o = 40 + i * 4;
                    bmi[o] = (byte)i;
                    bmi[o + 1] = (byte)i;
                    bmi[o + 2] = (byte)i;
                }
            }
            return bmi;
        }

        /// <summary>
        /// Zero-Bitmap fast path: converts raw WinRT BMP bytes directly into an enhanced bottom-up DIB
        /// (8bpp grayscale or 24bpp RGB) across all CPU cores with buffer reuse!
        /// </summary>
        internal static PrintPageBuffer EnhanceRawBmpToDib(byte[] bmp, int byteLen, int darknessMode, bool grayscale, PrintScratchSlot slot)
        {
            int dataOff, w, h, bppBytes, srcStride;
            bool topDown;
            if (!TryParseUncompressedBmp(bmp, byteLen, out dataOff, out w, out h, out topDown, out bppBytes, out srcStride))
                return null;

            int dstStride = grayscale ? ((w + 3) & ~3) : ((w * 3 + 3) & ~3);
            long totalL = (long)dstStride * h;
            if (totalL <= 0 || totalL > 512L * 1024 * 1024) return null;
            int totalBytes = (int)totalL;

            byte[] dst;
            if (slot != null)
            {
                if (slot.DibBits == null || slot.DibBits.Length < totalBytes)
                    slot.DibBits = new byte[totalBytes];
                dst = slot.DibBits;
            }
            else
            {
                dst = new byte[totalBytes];
            }

            byte[] lut, colorLut;
            int neutralSatMax;
            BuildPrintLuts(darknessMode, out lut, out colorLut, out neutralSatMax);

            if (grayscale)
            {
                Parallel.For(0, h, y =>
                {
                    int srcY = topDown ? (h - 1 - y) : y;
                    int sp = dataOff + srcY * srcStride;
                    int dp = y * dstStride;
                    for (int x = 0; x < w; x++)
                    {
                        int lum = (bmp[sp + 2] * 77 + bmp[sp + 1] * 150 + bmp[sp] * 29) >> 8;
                        dst[dp + x] = lut[lum];
                        sp += bppBytes;
                    }
                });
            }
            else if (darknessMode == 0)
            {
                if (!topDown && bppBytes == 3 && srcStride == dstStride)
                {
                    Buffer.BlockCopy(bmp, dataOff, dst, 0, totalBytes);
                }
                else
                {
                    int rowBytes = w * 3;
                    Parallel.For(0, h, y =>
                    {
                        int srcY = topDown ? (h - 1 - y) : y;
                        int sp = dataOff + srcY * srcStride;
                        int dp = y * dstStride;
                        if (bppBytes == 3)
                        {
                            Buffer.BlockCopy(bmp, sp, dst, dp, rowBytes);
                        }
                        else
                        {
                            for (int x = 0; x < w; x++)
                            {
                                dst[dp] = bmp[sp];
                                dst[dp + 1] = bmp[sp + 1];
                                dst[dp + 2] = bmp[sp + 2];
                                sp += bppBytes;
                                dp += 3;
                            }
                        }
                    });
                }
            }
            else
            {
                Parallel.For(0, h, y =>
                {
                    int srcY = topDown ? (h - 1 - y) : y;
                    int sp = dataOff + srcY * srcStride;
                    int dp = y * dstStride;
                    for (int x = 0; x < w; x++)
                    {
                        byte b = bmp[sp];
                        byte g = bmp[sp + 1];
                        byte r = bmp[sp + 2];
                        int maxC = r > g ? (r > b ? r : b) : (g > b ? g : b);
                        int minC = r < g ? (r < b ? r : b) : (g < b ? g : b);
                        int sat = maxC - minC;
                        int lum = (r * 77 + g * 150 + b * 29) >> 8;

                        if (sat <= neutralSatMax)
                        {
                            byte v = lut[lum];
                            dst[dp] = v; dst[dp + 1] = v; dst[dp + 2] = v;
                        }
                        else if (lum >= 242 && sat <= 40)
                        {
                            dst[dp] = 255; dst[dp + 1] = 255; dst[dp + 2] = 255;
                        }
                        else
                        {
                            dst[dp] = colorLut[b]; dst[dp + 1] = colorLut[g]; dst[dp + 2] = colorLut[r];
                        }
                        sp += bppBytes;
                        dp += 3;
                    }
                });
            }

            return new PrintPageBuffer
            {
                DibBits = dst,
                BmpInfoHeader = BuildBitmapInfoHeader(w, h, grayscale, totalBytes),
                Width = w,
                Height = h,
                IsGrayscale = grayscale
            };
        }

        internal static PrintPageBuffer BitmapToDibBuffer(Bitmap bmp, bool grayscale, PrintScratchSlot slot, float unrotWIn, float unrotHIn)
        {
            if (bmp == null) return null;
            int w = bmp.Width;
            int h = bmp.Height;
            PixelFormat expected = grayscale ? PixelFormat.Format8bppIndexed : PixelFormat.Format24bppRgb;
            if (bmp.PixelFormat != expected) return null;

            int rowBytes = grayscale ? w : (w * 3);
            int dstStride = (rowBytes + 3) & ~3;
            long totalL = (long)dstStride * h;
            if (totalL <= 0 || totalL > 512L * 1024 * 1024) return null;
            int totalBytes = (int)totalL;

            byte[] dst;
            if (slot != null)
            {
                if (slot.DibBits == null || slot.DibBits.Length < totalBytes)
                    slot.DibBits = new byte[totalBytes];
                dst = slot.DibBits;
            }
            else
            {
                dst = new byte[totalBytes];
            }

            var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, expected);
            try
            {
                int srcStride = bd.Stride;
                int copyTotal = Math.Abs(srcStride) * h;
                if (srcStride > 0)
                {
                    byte[] rawAll = new byte[copyTotal];
                    Marshal.Copy(bd.Scan0, rawAll, 0, copyTotal);
                    Parallel.For(0, h, y =>
                    {
                        Buffer.BlockCopy(rawAll, (h - 1 - y) * srcStride, dst, y * dstStride, rowBytes);
                    });
                }
                else
                {
                    for (int y = 0; y < h; y++)
                    {
                        IntPtr ps = new IntPtr(bd.Scan0.ToInt64() + (long)(h - 1 - y) * srcStride);
                        Marshal.Copy(ps, dst, y * dstStride, rowBytes);
                    }
                }
            }
            finally { bmp.UnlockBits(bd); }

            return new PrintPageBuffer
            {
                DibBits = dst,
                BmpInfoHeader = BuildBitmapInfoHeader(w, h, grayscale, totalBytes),
                Width = w,
                Height = h,
                IsGrayscale = grayscale,
                UnrotWIn = unrotWIn,
                UnrotHIn = unrotHIn
            };
        }

        /// <summary>
        /// Adobe-grade inkjet print enhancement via parallel bulk-buffer LUT:
        /// - Snaps dirty/cream scanned paper cleanly to PURE WHITE (255,255,255) -> printer skips blank ink & runs MUCH faster!
        /// - Deepens faint gray text/stamps/signatures into rich crisp black -> triggers HP Pigment Black (K) ink!
        /// - Preserves colorful stamps, red watermarks & blue ink naturally in Color mode!
        /// - Converts B&W mode into true Format8bppIndexed grayscale (3x smaller spool file & pure K channel!).
        /// </summary>
        internal static Bitmap EnhanceForPrint(Bitmap src, int darknessMode, bool grayscale)
        {
            if (src == null) return null;
            int w = src.Width;
            int h = src.Height;

            // Ensure 24bppRgb working copy
            Bitmap work = src;
            bool createdWork = false;
            if (src.PixelFormat != PixelFormat.Format24bppRgb)
            {
                work = new Bitmap(w, h, PixelFormat.Format24bppRgb);
                createdWork = true;
                try
                {
                    using (var g = Graphics.FromImage(work))
                    {
                        g.Clear(Color.White);
                        g.CompositingMode = CompositingMode.SourceCopy;
                        g.DrawImageUnscaled(src, 0, 0);
                    }
                }
                catch { work.Dispose(); throw; }
                src.Dispose();
            }

            byte[] lut, colorLut;
            int neutralSatMax;
            BuildPrintLuts(darknessMode, out lut, out colorLut, out neutralSatMax);

            if (grayscale)
            {
                var dst8 = new Bitmap(w, h, PixelFormat.Format8bppIndexed);
                try
                {
                    var pal = dst8.Palette;
                    for (int i = 0; i < 256; i++) pal.Entries[i] = Color.FromArgb(255, i, i, i);
                    dst8.Palette = pal;

                    var rect = new Rectangle(0, 0, w, h);
                    BitmapData bdSrc = null;
                    BitmapData bdDst = null;
                    try
                    {
                        bdSrc = work.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                        bdDst = dst8.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format8bppIndexed);
                        int srcStride = bdSrc.Stride;
                        int dstStride = bdDst.Stride;
                        if (srcStride > 0 && dstStride > 0)
                        {
                            byte[] sAll = new byte[srcStride * h];
                            byte[] dAll = new byte[dstStride * h];
                            Marshal.Copy(bdSrc.Scan0, sAll, 0, sAll.Length);
                            Parallel.For(0, h, y =>
                            {
                                int p = y * srcStride;
                                int dp = y * dstStride;
                                for (int x = 0; x < w; x++)
                                {
                                    int lum = (sAll[p + 2] * 77 + sAll[p + 1] * 150 + sAll[p] * 29) >> 8;
                                    dAll[dp + x] = lut[lum];
                                    p += 3;
                                }
                            });
                            Marshal.Copy(dAll, 0, bdDst.Scan0, dAll.Length);
                        }
                        else
                        {
                            byte[] sRow = new byte[w * 3];
                            byte[] dRow = new byte[w];
                            for (int y = 0; y < h; y++)
                            {
                                IntPtr ps = new IntPtr(bdSrc.Scan0.ToInt64() + (long)y * srcStride);
                                IntPtr pd = new IntPtr(bdDst.Scan0.ToInt64() + (long)y * dstStride);
                                Marshal.Copy(ps, sRow, 0, sRow.Length);
                                int p = 0;
                                for (int x = 0; x < w; x++)
                                {
                                    int lum = (sRow[p + 2] * 77 + sRow[p + 1] * 150 + sRow[p] * 29) >> 8;
                                    dRow[x] = lut[lum];
                                    p += 3;
                                }
                                Marshal.Copy(dRow, 0, pd, dRow.Length);
                            }
                        }
                    }
                    finally
                    {
                        if (bdSrc != null) { try { work.UnlockBits(bdSrc); } catch { } }
                        if (bdDst != null) { try { dst8.UnlockBits(bdDst); } catch { } }
                    }
                }
                catch { dst8.Dispose(); if (createdWork) work.Dispose(); throw; }
                work.Dispose();
                return dst8;
            }

            if (darknessMode == 0)
            {
                return work;
            }

            var rectC = new Rectangle(0, 0, w, h);
            BitmapData bd = null;
            try
            {
                bd = work.LockBits(rectC, ImageLockMode.ReadWrite, PixelFormat.Format24bppRgb);
                int stride = bd.Stride;
                int rowLen = w * 3;
                if (stride > 0)
                {
                    byte[] all = new byte[stride * h];
                    Marshal.Copy(bd.Scan0, all, 0, all.Length);
                    Parallel.For(0, h, y =>
                    {
                        int baseOff = y * stride;
                        int endOff = baseOff + rowLen;
                        for (int p = baseOff; p < endOff; p += 3)
                        {
                            byte b = all[p];
                            byte g = all[p + 1];
                            byte r = all[p + 2];
                            int maxC = r > g ? (r > b ? r : b) : (g > b ? g : b);
                            int minC = r < g ? (r < b ? r : b) : (g < b ? g : b);
                            int sat = maxC - minC;
                            int lum = (r * 77 + g * 150 + b * 29) >> 8;

                            if (sat <= neutralSatMax)
                            {
                                byte v = lut[lum];
                                all[p] = v; all[p + 1] = v; all[p + 2] = v;
                            }
                            else if (lum >= 242 && sat <= 40)
                            {
                                all[p] = 255; all[p + 1] = 255; all[p + 2] = 255;
                            }
                            else
                            {
                                all[p] = colorLut[b]; all[p + 1] = colorLut[g]; all[p + 2] = colorLut[r];
                            }
                        }
                    });
                    Marshal.Copy(all, 0, bd.Scan0, all.Length);
                }
                else
                {
                    byte[] row = new byte[rowLen];
                    for (int y = 0; y < h; y++)
                    {
                        IntPtr pr = new IntPtr(bd.Scan0.ToInt64() + (long)y * stride);
                        Marshal.Copy(pr, row, 0, rowLen);
                        for (int p = 0; p < rowLen; p += 3)
                        {
                            byte b = row[p];
                            byte g = row[p + 1];
                            byte r = row[p + 2];
                            int maxC = r > g ? (r > b ? r : b) : (g > b ? g : b);
                            int minC = r < g ? (r < b ? r : b) : (g < b ? g : b);
                            int sat = maxC - minC;
                            int lum = (r * 77 + g * 150 + b * 29) >> 8;

                            if (sat <= neutralSatMax)
                            {
                                byte v = lut[lum];
                                row[p] = v; row[p + 1] = v; row[p + 2] = v;
                            }
                            else if (lum >= 242 && sat <= 40)
                            {
                                row[p] = 255; row[p + 1] = 255; row[p + 2] = 255;
                            }
                            else
                            {
                                row[p] = colorLut[b]; row[p + 1] = colorLut[g]; row[p + 2] = colorLut[r];
                            }
                        }
                        Marshal.Copy(row, 0, pr, rowLen);
                    }
                }
            }
            catch { if (bd != null) { try { work.UnlockBits(bd); } catch { } } if (createdWork) work.Dispose(); throw; }
            if (bd != null) work.UnlockBits(bd);
            return work;
        }

        internal static ColorMatrix CrispGrayscaleMatrix()
        {
            const float c = 1.24f;
            const float t = -0.14f;
            return new ColorMatrix(new float[][]
            {
                new float[] { 0.299f * c, 0.299f * c, 0.299f * c, 0, 0 },
                new float[] { 0.587f * c, 0.587f * c, 0.587f * c, 0, 0 },
                new float[] { 0.114f * c, 0.114f * c, 0.114f * c, 0, 0 },
                new float[] { 0, 0, 0, 1, 0 },
                new float[] { t, t, t, 0, 1 }
            });
        }

        internal static ColorMatrix GrayscaleMatrix()
        {
            return new ColorMatrix(new float[][]
            {
                new float[] { 0.299f, 0.299f, 0.299f, 0, 0 },
                new float[] { 0.587f, 0.587f, 0.587f, 0, 0 },
                new float[] { 0.114f, 0.114f, 0.114f, 0, 0 },
                new float[] { 0, 0, 0, 1, 0 },
                new float[] { 0, 0, 0, 0, 1 }
            });
        }
    }

    internal sealed class PrintScratchSlot
    {
        public byte[] RawBmp;
        public byte[] DibBits;
    }

    internal sealed class PrintPageBuffer : IDisposable
    {
        public byte[] DibBits;
        public byte[] BmpInfoHeader;
        public int Width;
        public int Height;
        public bool IsGrayscale;
        public float UnrotWIn;
        public float UnrotHIn;
        public Bitmap FallbackBitmap;

        public Bitmap GetOrCreateFallbackBitmap()
        {
            if (FallbackBitmap != null) return FallbackBitmap;
            if (DibBits == null || Width <= 0 || Height <= 0) return null;

            PixelFormat fmt = IsGrayscale ? PixelFormat.Format8bppIndexed : PixelFormat.Format24bppRgb;
            var bmp = new Bitmap(Width, Height, fmt);
            try
            {
                if (IsGrayscale)
                {
                    var pal = bmp.Palette;
                    for (int i = 0; i < 256; i++) pal.Entries[i] = Color.FromArgb(255, i, i, i);
                    bmp.Palette = pal;
                }
                int rowBytes = IsGrayscale ? Width : (Width * 3);
                int srcStride = (rowBytes + 3) & ~3;
                BitmapData bd = null;
                try
                {
                    bd = bmp.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.WriteOnly, fmt);
                    int dstStride = bd.Stride;
                    int h = Height;
                    if (dstStride > 0)
                    {
                        byte[] outAll = new byte[dstStride * h];
                        Parallel.For(0, h, y =>
                        {
                            Buffer.BlockCopy(DibBits, (h - 1 - y) * srcStride, outAll, y * dstStride, rowBytes);
                        });
                        Marshal.Copy(outAll, 0, bd.Scan0, outAll.Length);
                    }
                    else
                    {
                        for (int y = 0; y < h; y++)
                        {
                            IntPtr pd = new IntPtr(bd.Scan0.ToInt64() + (long)y * dstStride);
                            Marshal.Copy(DibBits, (h - 1 - y) * srcStride, pd, rowBytes);
                        }
                    }
                }
                finally { if (bd != null) { try { bmp.UnlockBits(bd); } catch { } } }
                bmp.SetResolution(Math.Max(72f, Width / Math.Max(0.1f, UnrotWIn)),
                                  Math.Max(72f, Height / Math.Max(0.1f, UnrotHIn)));
                FallbackBitmap = bmp;
                return bmp;
            }
            catch
            {
                try { bmp.Dispose(); } catch { }
                throw;
            }
        }

        public void Dispose()
        {
            if (FallbackBitmap != null)
            {
                try { FallbackBitmap.Dispose(); } catch { }
                FallbackBitmap = null;
            }
            // Note: DibBits is intentionally NOT cleared here so PrintScratchSlot can reuse it across pages.
            DibBits = null;
            BmpInfoHeader = null;
        }
    }

    internal sealed class PrintPreviewBox : Control
    {
        private Bitmap _bmp;
        private SizeF _paperIn;
        private float _drawWIn;
        private float _drawHIn;
        private bool _grayscale;
        private int _rotate;
        private int _darknessMode;
        private float _marginXIn = 0.14f;
        private float _marginYIn = 0.14f;

        public PrintPreviewBox()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }

        public void SetPreview(Bitmap bmp, SizeF paperIn, float drawWIn, float drawHIn, bool grayscale, int rotate = 0, int darknessMode = 1, float marginXIn = 0.14f, float marginYIn = 0.14f)
        {
            _bmp = bmp;
            _paperIn = paperIn;
            _drawWIn = drawWIn;
            _drawHIn = drawHIn;
            _grayscale = grayscale;
            _rotate = rotate;
            _darknessMode = darknessMode;
            _marginXIn = marginXIn;
            _marginYIn = marginYIn;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            if (_paperIn.Width <= 0 || _paperIn.Height <= 0) return;

            g.SmoothingMode = SmoothingMode.AntiAlias;
            float pad = 10f;
            float maxW = ClientSize.Width - pad * 2;
            float maxH = ClientSize.Height - pad * 2;
            float scale = Math.Min(maxW / _paperIn.Width, maxH / _paperIn.Height);

            float pw = _paperIn.Width * scale;
            float ph = _paperIn.Height * scale;
            float px = (ClientSize.Width - pw) * 0.5f;
            float py = (ClientSize.Height - ph) * 0.5f;
            var paperRect = new RectangleF(px, py, pw, ph);

            using (var sh = new SolidBrush(Color.FromArgb(40, 0, 0, 0)))
                g.FillRectangle(sh, px + 2, py + 3, pw, ph);
            g.FillRectangle(Brushes.White, paperRect);

            if (_bmp != null && _drawWIn > 0 && _drawHIn > 0)
            {
                var gs = g.Save();
                g.SetClip(paperRect);
                float dw = _drawWIn * scale;
                float dh = _drawHIn * scale;
                float cx = px + pw * 0.5f;
                float cy = py + ph * 0.5f;
                bool swapped = (_rotate == 90 || _rotate == 270);
                float rw = swapped ? dh : dw;
                float rh = swapped ? dw : dh;
                var drawR = new Rectangle((int)Math.Round(cx - rw * 0.5f), (int)Math.Round(cy - rh * 0.5f),
                    Math.Max(1, (int)Math.Round(rw)), Math.Max(1, (int)Math.Round(rh)));

                if (_rotate != 0)
                {
                    g.TranslateTransform(cx, cy);
                    g.RotateTransform(_rotate);
                    g.TranslateTransform(-cx, -cy);
                }
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;

                if (_grayscale || _darknessMode > 0)
                {
                    using (var ia = new ImageAttributes())
                    {
                        if (_grayscale)
                            ia.SetColorMatrix(PrintDialogForm.CrispGrayscaleMatrix());
                        else
                            ia.SetGamma(_darknessMode == 2 ? 1.55f : 1.28f);
                        g.DrawImage(_bmp, drawR, 0, 0, _bmp.Width, _bmp.Height, GraphicsUnit.Pixel, ia);
                    }
                }
                else
                {
                    g.DrawImage(_bmp, drawR);
                }
                g.Restore(gs);
            }

            // Faint dashed printable-area guide when content is larger than printable margin (makes Actual vs Fit vs Shrink crystal clear!)
            float mpx = _marginXIn * scale;
            float mpy = _marginYIn * scale;
            if (mpx > 1f || mpy > 1f)
            {
                bool overflows = (_drawWIn > _paperIn.Width - _marginXIn * 2f + 0.02f) ||
                                 (_drawHIn > _paperIn.Height - _marginYIn * 2f + 0.02f);
                if (overflows)
                {
                    using (var mp = new Pen(Color.FromArgb(140, 220, 38, 38), 1.0f) { DashStyle = DashStyle.Dash })
                        g.DrawRectangle(mp, px + mpx, py + mpy, Math.Max(1f, pw - mpx * 2f), Math.Max(1f, ph - mpy * 2f));
                }
            }

            using (var border = new Pen(Color.FromArgb(60, 60, 60), 1.4f))
                g.DrawRectangle(border, px, py, pw, ph);
        }
    }
}
