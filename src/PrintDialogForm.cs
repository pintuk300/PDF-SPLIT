using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Printing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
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

        private const int DM_OUT_BUFFER = 2;
        private const int DM_IN_BUFFER = 8;
        private const int DM_IN_PROMPT = 4;

        private readonly List<GridCardModel> _items;
        private readonly int _currentItemIndex;
        private readonly Func<GridCardModel, int, Bitmap> _renderSliceBitmap;
        private readonly string _docTitle;
        private readonly SavedPrintSettings _settings;
        private byte[] _devModeBytes = null;

        private readonly ComboBox _cmbPrinter;
        private readonly Button _btnProps;
        private readonly NumericUpDown _numCopies;
        private readonly CheckBox _chkGrayscale;
        private readonly CheckBox _chkReverse;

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

        private List<int> _resolvedIndices = new List<int>();
        private int _previewPos = 0;
        private readonly Dictionary<string, Bitmap> _previewCache = new Dictionary<string, Bitmap>();

        public PrintDialogForm(List<GridCardModel> outputItems, int currentItemIndex, string docTitle, Func<GridCardModel, int, Bitmap> renderSliceBitmap)
        {
            _items = outputItems ?? new List<GridCardModel>();
            _currentItemIndex = Math.Max(0, Math.Min(Math.Max(0, _items.Count - 1), currentItemIndex));
            _docTitle = string.IsNullOrEmpty(docTitle) ? "PDF Document" : docTitle;
            _renderSliceBitmap = renderSliceBitmap;
            _settings = SavedPrintSettings.Load();

            Text = "Print — " + _docTitle;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(760, 520);
            BackColor = Color.FromArgb(240, 240, 240);
            Font = new Font("Segoe UI", 9f, FontStyle.Regular);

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
                Text = "Print in grayscale (B&&W)",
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

            // Separator line
            var sep = new Panel { Location = new Point(14, 78), Size = new Size(732, 1), BackColor = Color.FromArgb(208, 208, 208) };

            // --- LEFT: PAGES TO PRINT ---
            var grpPages = new GroupBox
            {
                Text = "Pages to Print",
                Location = new Point(16, 88),
                Size = new Size(376, 114)
            };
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
                Font = new Font("Segoe UI", 8f),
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

            var lblOrient = new Label { Text = "Orientation:", Location = new Point(14, 148), AutoSize = true, Font = new Font("Segoe UI", 9f, FontStyle.Bold) };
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
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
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
                lblPrinter, _cmbPrinter, _btnProps, _chkGrayscale,
                lblCopies, _numCopies, lblPaper, _cmbPaper, _chkReverse,
                sep, grpPages, grpSizing,
                _lblScale, _lblPaperDims, _previewBox,
                _btnPrev, _trackPage, _btnNext, _lblPageCount,
                _btnPrint, btnCancel
            });

            PopulatePrinters();

            // Event wiring for live instant preview
            _cmbPrinter.SelectedIndexChanged += (s, e) => { _devModeBytes = null; UpdatePreview(); };
            _cmbPaper.SelectedIndexChanged += (s, e) => UpdatePreview();
            _chkGrayscale.CheckedChanged += (s, e) => UpdatePreview();
            _chkReverse.CheckedChanged += (s, e) => { RebuildResolvedPages(); UpdatePreview(); };
            _rbAll.CheckedChanged += (s, e) => { _txtRange.Enabled = _rbRange.Checked; RebuildResolvedPages(); UpdatePreview(); };
            _rbCurrent.CheckedChanged += (s, e) => { _txtRange.Enabled = _rbRange.Checked; RebuildResolvedPages(); UpdatePreview(); };
            _rbRange.CheckedChanged += (s, e) => { _txtRange.Enabled = _rbRange.Checked; RebuildResolvedPages(); UpdatePreview(); };
            _txtRange.TextChanged += (s, e) => { if (_rbRange.Checked) { RebuildResolvedPages(); UpdatePreview(); } };
            _rbFit.CheckedChanged += (s, e) => { _numCustomScale.Enabled = _rbCustom.Checked; UpdatePreview(); };
            _rbActual.CheckedChanged += (s, e) => { _numCustomScale.Enabled = _rbCustom.Checked; UpdatePreview(); };
            _rbShrink.CheckedChanged += (s, e) => { _numCustomScale.Enabled = _rbCustom.Checked; UpdatePreview(); };
            _rbCustom.CheckedChanged += (s, e) => { _numCustomScale.Enabled = _rbCustom.Checked; UpdatePreview(); };
            _numCustomScale.ValueChanged += (s, e) => UpdatePreview();
            _rbAutoOrient.CheckedChanged += (s, e) => UpdatePreview();
            _rbPortrait.CheckedChanged += (s, e) => UpdatePreview();
            _rbLandscape.CheckedChanged += (s, e) => UpdatePreview();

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
                foreach (var kv in _previewCache) kv.Value.Dispose();
                _previewCache.Clear();
            };

            RebuildResolvedPages();
            UpdatePreview();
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
            foreach (string name in PrinterSettings.InstalledPrinters)
            {
                int idx = _cmbPrinter.Items.Add(name);
                if (!string.IsNullOrEmpty(_settings.PrinterName) && string.Equals(name, _settings.PrinterName, StringComparison.OrdinalIgnoreCase))
                    selectIdx = idx;
                if (!string.IsNullOrEmpty(defaultPrinter) && string.Equals(name, defaultPrinter, StringComparison.OrdinalIgnoreCase))
                    defaultIdx = idx;
            }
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
                    if (_devModeBytes != null && _devModeBytes.Length == size)
                        Marshal.Copy(_devModeBytes, 0, pDevMode, size);
                    else
                        DocumentProperties(Handle, hPrinter, printerName, pDevMode, IntPtr.Zero, DM_OUT_BUFFER);

                    int rc = DocumentProperties(Handle, hPrinter, printerName, pDevMode, pDevMode, DM_IN_BUFFER | DM_IN_PROMPT | DM_OUT_BUFFER);
                    if (rc == 1) // IDOK
                    {
                        _devModeBytes = new byte[size];
                        Marshal.Copy(pDevMode, _devModeBytes, 0, size);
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
                var parts = raw.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                var seen = new HashSet<int>();
                foreach (string part in parts)
                {
                    int dash = part.IndexOf('-');
                    if (dash > 0)
                    {
                        int a, b;
                        if (int.TryParse(part.Substring(0, dash), out a) && int.TryParse(part.Substring(dash + 1), out b))
                        {
                            if (a > b) { int t = a; a = b; b = t; }
                            for (int p = a; p <= b; p++)
                                if (p >= 1 && p <= _items.Count && seen.Add(p - 1)) _resolvedIndices.Add(p - 1);
                        }
                    }
                    else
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
            double wPts = Math.Max(1.0, item.PageWidthPts - item.Crop.Left - item.Crop.Right);
            double hPts = Math.Max(1.0, (item.YBotPts - item.YTopPts) - item.Crop.Top - item.Crop.Bottom);
            bool swapped = (item.ExtraRotate == 90 || item.ExtraRotate == 270);
            double dispWPts = swapped ? hPts : wPts;
            double dispHPts = swapped ? wPts : hPts;

            if (_rbPortrait.Checked) isLandscape = false;
            else if (_rbLandscape.Checked) isLandscape = true;
            else isLandscape = dispWPts > dispHPts;

            paperOutIn = isLandscape ? new SizeF(basePaperIn.Height, basePaperIn.Width) : basePaperIn;
            double pageWIn = dispWPts / 72.0;
            double pageHIn = dispHPts / 72.0;

            // Printable safe area (~0.18 in margin on inkjet printers like HP Smart Tank)
            double availW = Math.Max(0.5, paperOutIn.Width - 0.36);
            double availH = Math.Max(0.5, paperOutIn.Height - 0.36);
            double fitScale = Math.Min(availW / pageWIn, availH / pageHIn);

            double finalScale;
            if (_rbActual.Checked) finalScale = 1.0;
            else if (_rbShrink.Checked) finalScale = Math.Min(1.0, fitScale);
            else if (_rbCustom.Checked) finalScale = (double)_numCustomScale.Value / 100.0;
            else finalScale = fitScale; // Fit default

            drawWIn = (float)(pageWIn * finalScale);
            drawHIn = (float)(pageHIn * finalScale);
            scalePct = Math.Max(1, (int)Math.Round(finalScale * 100.0));
        }

        private void UpdatePreview()
        {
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

            _lblScale.Text = "Scale: " + scalePct + "%";
            _lblPaperDims.Text = string.Format(CultureInfo.InvariantCulture, "{0:0.00} × {1:0.00} Inches ({2})",
                paperOutIn.Width, paperOutIn.Height, isLandscape ? "Landscape" : "Portrait");
            _lblPageCount.Text = string.Format("Page {0} of {1}  (Slice #{2})", _previewPos + 1, cnt, itemIdx + 1);

            Bitmap bmp;
            if (!_previewCache.TryGetValue(item.ThumbCacheKey, out bmp))
            {
                try
                {
                    bmp = _renderSliceBitmap(item, 420);
                    if (bmp != null) _previewCache[item.ThumbCacheKey] = bmp;
                }
                catch { bmp = null; }
            }

            _previewBox.SetPreview(bmp, paperOutIn, drawWIn, drawHIn, _chkGrayscale.Checked, item.ExtraRotate);
        }

        private void SaveCurrentSettings()
        {
            _settings.PrinterName = (_cmbPrinter.SelectedItem as string) ?? "";
            _settings.Copies = (int)_numCopies.Value;
            _settings.Grayscale = _chkGrayscale.Checked;
            _settings.ReversePages = _chkReverse.Checked;
            _settings.PaperSizeName = GetSelectedPaperKey();
            _settings.CustomScalePct = (int)_numCustomScale.Value;
            if (_rbActual.Checked) _settings.SizingMode = 1;
            else if (_rbShrink.Checked) _settings.SizingMode = 2;
            else if (_rbCustom.Checked) _settings.SizingMode = 3;
            else _settings.SizingMode = 0;

            if (_rbPortrait.Checked) _settings.OrientationMode = 1;
            else if (_rbLandscape.Checked) _settings.OrientationMode = 2;
            else _settings.OrientationMode = 0;
            _settings.Save();
        }

        private void BtnPrint_Click(object sender, EventArgs e)
        {
            if (_isPrinting || _resolvedIndices.Count == 0) return;
            string printerName = _cmbPrinter.SelectedItem as string;
            if (string.IsNullOrEmpty(printerName)) return;

            SaveCurrentSettings();
            string paperKey = GetSelectedPaperKey();
            SizeF baseIn = GetPaperSizeInches(paperKey);
            bool grayscale = _chkGrayscale.Checked;
            int copies = (int)_numCopies.Value;
            var toPrint = new List<int>(_resolvedIndices);
            byte[] devModeCopy = _devModeBytes != null ? (byte[])_devModeBytes.Clone() : null;
            string docTitle = _docTitle;
            int totalJobs = toPrint.Count;

            _isPrinting = true;
            _cancelRequested = false;
            _btnPrint.Enabled = false;
            _btnPrint.Text = "Spooling...";
            _btnProps.Enabled = false;
            _cmbPrinter.Enabled = false;
            _cmbPaper.Enabled = false;
            _btnCancel.Text = "Stop";
            _btnCancel.DialogResult = DialogResult.None;
            _lblPageCount.Text = string.Format("Preparing 1 of {0}...", totalJobs);

            ThreadPool.QueueUserWorkItem(_ =>
            {
                Exception printErr = null;
                bool wasCancelled = false;
                try
                {
                    using (var pd = new PrintDocument())
                    {
                        pd.DocumentName = docTitle;
                        pd.PrinterSettings.PrinterName = printerName;
                        pd.PrinterSettings.Copies = (short)Math.Min(short.MaxValue, copies);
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

                        PaperKind targetKind = GetPaperKind(paperKey);
                        foreach (PaperSize ps in pd.PrinterSettings.PaperSizes)
                        {
                            if (ps.Kind == targetKind) { pd.DefaultPageSettings.PaperSize = ps; break; }
                        }

                        int jobIdx = 0;
                        pd.QueryPageSettings += (qs, qe) =>
                        {
                            if (_cancelRequested) { qe.Cancel = true; return; }
                            if (jobIdx < totalJobs)
                            {
                                var it = _items[toPrint[jobIdx]];
                                SizeF pOut; bool isLand; float dw, dh; int pct;
                                ComputePageLayout(it, baseIn, out pOut, out isLand, out dw, out dh, out pct);
                                qe.PageSettings.Landscape = isLand;
                                qe.PageSettings.Color = !grayscale;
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
                                            _lblPageCount.Text = string.Format("Sending page {0} of {1} to {2}...", displayNum, totalJobs, printerName);
                                        }
                                    }));
                                }
                                catch { }
                            }

                            var it = _items[toPrint[jobIdx]];
                            SizeF pOut; bool isLand; float dwIn, dhIn; int pct;
                            ComputePageLayout(it, baseIn, out pOut, out isLand, out dwIn, out dhIn, out pct);

                            // Crisp native resolution matched to physical print size:
                            // 260 DPI for B&W (razor-sharp dark text!), 200 DPI for Color (fast HP Smart Tank spooling & original fidelity!)
                            float targetDpi = grayscale ? 260f : 200f;
                            int targetPxW = Math.Min(2480, Math.Max(700, (int)Math.Round(dwIn * targetDpi)));
                            using (Bitmap bmp = _renderSliceBitmap(it, targetPxW))
                            {
                                if (bmp != null)
                                {
                                    var g = pe.Graphics;
                                    // Fast opaque raster blitting -> 4-8x faster printer spooling than HighQualityBicubic on 32bpp alpha!
                                    g.CompositingMode = CompositingMode.SourceCopy;
                                    g.CompositingQuality = CompositingQuality.HighSpeed;
                                    g.InterpolationMode = InterpolationMode.Bilinear;
                                    g.PixelOffsetMode = PixelOffsetMode.Half;
                                    g.SmoothingMode = SmoothingMode.None;

                                    float w100 = dwIn * 100f;
                                    float h100 = dhIn * 100f;
                                    float px = pe.PageBounds.Left + (pe.PageBounds.Width - w100) * 0.5f;
                                    float py = pe.PageBounds.Top + (pe.PageBounds.Height - h100) * 0.5f;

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

                                    if (grayscale)
                                    {
                                        using (var ia = new ImageAttributes())
                                        {
                                            ia.SetColorMatrix(CrispGrayscaleMatrix());
                                            g.DrawImage(bmp, drawR, 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel, ia);
                                        }
                                    }
                                    else
                                    {
                                        g.DrawImage(bmp, drawR, 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel);
                                    }
                                    g.Restore(gs);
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
                    _isPrinting = false;
                    if (!IsDisposed && IsHandleCreated)
                    {
                        try
                        {
                            BeginInvoke((Action)(() =>
                            {
                                if (IsDisposed) return;
                                _btnCancel.DialogResult = DialogResult.Cancel;
                                _btnCancel.Text = "Cancel";
                                _btnCancel.Enabled = true;
                                _btnPrint.Text = "Print";
                                _btnPrint.Enabled = true;
                                _btnProps.Enabled = _cmbPrinter.Items.Count > 0;
                                _cmbPrinter.Enabled = true;
                                _cmbPaper.Enabled = true;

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

        internal static ColorMatrix CrispGrayscaleMatrix()
        {
            // Deepens faint scanned text slightly while keeping pure white paper 100% white (no muddy gray!)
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

    internal sealed class PrintPreviewBox : Control
    {
        private Bitmap _bmp;
        private SizeF _paperIn;
        private float _drawWIn;
        private float _drawHIn;
        private bool _grayscale;
        private int _rotate;

        public PrintPreviewBox()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }

        public void SetPreview(Bitmap bmp, SizeF paperIn, float drawWIn, float drawHIn, bool grayscale, int rotate = 0)
        {
            _bmp = bmp;
            _paperIn = paperIn;
            _drawWIn = drawWIn;
            _drawHIn = drawHIn;
            _grayscale = grayscale;
            _rotate = rotate;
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

                if (_grayscale)
                {
                    using (var ia = new ImageAttributes())
                    {
                        ia.SetColorMatrix(PrintDialogForm.GrayscaleMatrix());
                        g.DrawImage(_bmp, drawR, 0, 0, _bmp.Width, _bmp.Height, GraphicsUnit.Pixel, ia);
                    }
                }
                else
                {
                    g.DrawImage(_bmp, drawR);
                }
                g.Restore(gs);
            }

            using (var border = new Pen(Color.FromArgb(60, 60, 60), 1.4f))
                g.DrawRectangle(border, px, py, pw, ph);
        }
    }
}
