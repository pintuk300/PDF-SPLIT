using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PdfSplitApp
{
    public enum PdfCompressPreset
    {
        None,
        Lossless,
        Light,     // Low: 10-25%
        Balanced,  // Balanced: 30-50%
        Medium,    // Medium: 50-70%
        Smallest   // High: 75-85%
    }

    public sealed class PdfSizeAnalysis
    {
        public long OriginalBytes;
        public long LosslessMinBytes;
        public long LightBytes;
        public long BalancedBytes;
        public long MediumBytes;
        public long SmallestBytes;
        public int ImageCount;
        public int JpegCount;
        public int JpxCount;
        public int FlateImageCount;
        public int BloatedVectorPages;
        public int DuplicateStreams;
        public int UncompressedStreams;
        public int EstimatedLightLossPct = 18;
        public int EstimatedBalancedLossPct = 40;
        public int EstimatedMediumLossPct = 60;
        public int EstimatedSmallestLossPct = 80;
        public bool CanCompressLossy;
        public long SavedLosslessBytes { get { return Math.Max(0, OriginalBytes - LosslessMinBytes); } }
        public bool AlreadyLosslessOptimal { get { return SavedLosslessBytes < 16 * 1024; } }
    }

    public sealed class PdfCompressCustomOptions
    {
        public long JpegQuality = 72L;
        public int MaxImageDim = 2200;
        public bool AutoGrayscale = false;
        public int VectorRasterMode = 0; // 0 = keep vectors, 1 = rasterize >=32KB content streams, 2 = rasterize >=4KB
        public int VectorWidthPx = 1120;
        public long VectorJpegQuality = 64L;
        public Func<int, int, int, long, byte[]> PageRasterizer = null; // (docId, localPageIdx, widthPx, jpgQ) -> JPEG bytes
        internal Dictionary<string, byte[]> DecodedImageCache = null; // (docKey:objId) -> cached Q92 JPEG intermediate
        internal Dictionary<string, byte[]> RasterPageCache = null;   // (docId:localPage) -> cached 1360px Q92 JPEG
    }

    public sealed class PdfPageInfo
    {
        public int Index;
        public int ObjNum;
        public PdfDict Dict;
        public double MediaX0, MediaY0, MediaX1, MediaY1;
        public double CropX0, CropY0, CropX1, CropY1;
        public int Rotate; // 0, 90, 180, 270
        public PdfDict InheritedResources;
        public double VisualWidthPts
        {
            get
            {
                double cw = CropX1 - CropX0;
                double ch = CropY1 - CropY0;
                return (Rotate == 90 || Rotate == 270) ? ch : cw;
            }
        }
        public double VisualHeightPts
        {
            get
            {
                double cw = CropX1 - CropX0;
                double ch = CropY1 - CropY0;
                return (Rotate == 90 || Rotate == 270) ? cw : ch;
            }
        }
    }

    public abstract class PdfVal { }
    public sealed class PdfNull : PdfVal { public static readonly PdfNull Instance = new PdfNull(); }
    public sealed class PdfBool : PdfVal { public bool Value; public PdfBool(bool v) { Value = v; } }
    public sealed class PdfNum : PdfVal
    {
        public double Value;
        public string Raw;
        public bool IsInt;
        public PdfNum(double v, string raw, bool isInt) { Value = v; Raw = raw; IsInt = isInt; }
        public PdfNum(int v) { Value = v; Raw = v.ToString(CultureInfo.InvariantCulture); IsInt = true; }
        public PdfNum(double v)
        {
            Value = v;
            IsInt = false;
            Raw = v.ToString("0.####", CultureInfo.InvariantCulture);
            if (Raw == "-0") Raw = "0";
        }
        public int AsInt { get { return (int)Math.Round(Value); } }
    }
    public sealed class PdfName : PdfVal
    {
        public string Name;
        public PdfName(string n) { Name = n; }
    }
    public sealed class PdfString : PdfVal
    {
        public byte[] Bytes;
        public bool IsHex;
        public PdfString(byte[] b, bool hex) { Bytes = b; IsHex = hex; }
    }
    public sealed class PdfRef : PdfVal
    {
        public int ObjNum;
        public int GenNum;
        public PdfRef(int o, int g) { ObjNum = o; GenNum = g; }
    }
    public sealed class PdfArray : PdfVal
    {
        public List<PdfVal> Items = new List<PdfVal>();
        public int Count { get { return Items.Count; } }
        public PdfVal this[int i] { get { return Items[i]; } }
    }
    public sealed class PdfDict : PdfVal
    {
        public Dictionary<string, PdfVal> Map = new Dictionary<string, PdfVal>(StringComparer.Ordinal);
        public List<string> Order = new List<string>();
        public bool ContainsKey(string k) { return Map.ContainsKey(k); }
        public PdfVal Get(string k)
        {
            PdfVal v;
            return Map.TryGetValue(k, out v) ? v : null;
        }
        public void Set(string k, PdfVal v)
        {
            if (!Map.ContainsKey(k)) Order.Add(k);
            Map[k] = v;
        }
        public void Remove(string k)
        {
            if (Map.Remove(k)) Order.Remove(k);
        }
        public PdfDict CloneShallow()
        {
            var d = new PdfDict();
            foreach (var k in Order) d.Set(k, Map[k]);
            return d;
        }
    }
    public sealed class PdfStream : PdfVal
    {
        public PdfDict Dict;
        public byte[] RawData;
        public PdfStream(PdfDict dict, byte[] raw) { Dict = dict; RawData = raw; }
    }

    internal struct XRefEntry
    {
        // Type: 0 = free, 1 = uncompressed (Offset = byte pos), 2 = compressed in ObjStm (ObjStmNum = Offset, IndexInStm = Gen)
        public byte Type;
        public long Offset;
        public int Gen;
    }

    public sealed class PdfDocumentReader
    {
        private readonly byte[] _data;
        private readonly Dictionary<int, XRefEntry> _xref = new Dictionary<int, XRefEntry>();
        private readonly Dictionary<int, PdfVal> _objCache = new Dictionary<int, PdfVal>();
        private readonly Dictionary<int, Dictionary<int, PdfVal>> _objStmCache = new Dictionary<int, Dictionary<int, PdfVal>>();
        private readonly HashSet<int> _loadingObjs = new HashSet<int>();
        private readonly HashSet<int> _loadingObjStms = new HashSet<int>();
        private Func<int, int, byte[], byte[]> _streamDecryptor;
        public PdfDict Trailer { get; private set; }
        public string HeaderVersion { get; private set; }
        public bool IsEncrypted { get; private set; }
        public IEnumerable<int> GetXRefObjectNumbers() { return _xref.Keys; }
        internal void SetStreamDecryptor(Func<int, int, byte[], byte[]> fn)
        {
            _streamDecryptor = fn;
            _objCache.Clear();
            _objStmCache.Clear();
        }
        internal bool TryGetXRefEntry(int objNum, out byte type, out long offset, out int gen)
        {
            XRefEntry e;
            if (_xref.TryGetValue(objNum, out e)) { type = e.Type; offset = e.Offset; gen = e.Gen; return true; }
            type = 0; offset = 0; gen = 0; return false;
        }

        public PdfDocumentReader(byte[] data)
        {
            _data = data;
            HeaderVersion = ParseHeaderVersion();
            LoadXRef();
            if (Trailer == null)
                throw new InvalidDataException("Invalid PDF: trailer not found.");
            if (Trailer.ContainsKey("Encrypt") && !(Resolve(Trailer.Get("Encrypt")) is PdfNull))
                IsEncrypted = true;
        }

        private string ParseHeaderVersion()
        {
            int limit = Math.Min(_data.Length, 1024);
            string head = Encoding.ASCII.GetString(_data, 0, limit);
            int idx = head.IndexOf("%PDF-", StringComparison.Ordinal);
            if (idx >= 0 && idx + 8 <= head.Length)
            {
                string ver = head.Substring(idx + 5, 3);
                if (ver.Length == 3 && char.IsDigit(ver[0]) && ver[1] == '.' && char.IsDigit(ver[2]))
                    return ver;
            }
            return "1.4";
        }

        private void LoadXRef()
        {
            long startXref = FindStartXRef();
            var visited = new HashSet<long>();
            bool loadedAny = false;

            if (startXref >= 0 && startXref < _data.Length)
            {
                long pos = startXref;
                while (pos >= 0 && pos < _data.Length && visited.Add(pos))
                {
                    PdfDict tr = ParseXRefAt(pos);
                    if (tr == null) break;
                    if (Trailer == null) Trailer = tr;
                    else
                    {
                        foreach (var k in tr.Order)
                            if (!Trailer.ContainsKey(k)) Trailer.Set(k, tr.Get(k));
                    }
                    loadedAny = true;

                    // Hybrid xref stream (/XRefStm)
                    var xrefStmVal = tr.Get("XRefStm") as PdfNum;
                    if (xrefStmVal != null)
                    {
                        long stmPos = (long)xrefStmVal.Value;
                        if (stmPos >= 0 && stmPos < _data.Length && visited.Add(stmPos))
                            ParseXRefAt(stmPos);
                    }

                    var prevVal = tr.Get("Prev") as PdfNum;
                    if (prevVal != null)
                        pos = (long)prevVal.Value;
                    else
                        break;
                }
            }

            if (!loadedAny || Trailer == null || !Trailer.ContainsKey("Root"))
            {
                ScanFallback();
            }
        }

        private long FindStartXRef()
        {
            int searchLen = Math.Min(_data.Length, 4096);
            int start = _data.Length - searchLen;
            string tail = Encoding.ASCII.GetString(_data, start, searchLen);
            int idx = tail.LastIndexOf("startxref", StringComparison.Ordinal);
            if (idx < 0) return -1;
            int p = idx + 9;
            while (p < tail.Length && (tail[p] == ' ' || tail[p] == '\t' || tail[p] == '\r' || tail[p] == '\n')) p++;
            int numStart = p;
            while (p < tail.Length && char.IsDigit(tail[p])) p++;
            if (p == numStart) return -1;
            long val;
            return long.TryParse(tail.Substring(numStart, p - numStart), out val) ? val : -1;
        }

        private PdfDict ParseXRefAt(long pos)
        {
            var lex = new Lexer(_data, (int)pos);
            lex.SkipWS();
            if (lex.Pos >= _data.Length) return null;

            if (lex.MatchKeyword("xref"))
            {
                while (true)
                {
                    lex.SkipWS();
                    if (lex.MatchKeyword("trailer"))
                    {
                        return lex.ParseObject(null) as PdfDict;
                    }
                    int firstObj, count;
                    if (!lex.TryReadInt(out firstObj) || !lex.TryReadInt(out count))
                        return null;
                    for (int i = 0; i < count; i++)
                    {
                        long off;
                        int gen;
                        if (!lex.TryReadLong(out off) || !lex.TryReadInt(out gen))
                            return null;
                        lex.SkipWS();
                        if (lex.Pos >= _data.Length) return null;
                        byte flag = _data[lex.Pos++];
                        int objNum = firstObj + i;
                        if (!_xref.ContainsKey(objNum))
                        {
                            _xref[objNum] = new XRefEntry
                            {
                                Type = (flag == (byte)'n') ? (byte)1 : (byte)0,
                                Offset = off,
                                Gen = gen
                            };
                        }
                    }
                }
            }
            else
            {
                // Cross-reference stream (PDF 1.5+)
                int objNum, genNum;
                if (!lex.TryReadInt(out objNum) || !lex.TryReadInt(out genNum)) return null;
                lex.SkipWS();
                if (!lex.MatchKeyword("obj")) return null;
                var stm = lex.ParseObject(this) as PdfStream;
                if (stm == null || stm.Dict == null) return null;
                var typeName = stm.Dict.Get("Type") as PdfName;
                if (typeName == null || typeName.Name != "XRef") return null;

                byte[] decoded;
                try { decoded = DecodeStream(stm); }
                catch { return null; }
                var wArr = Resolve(stm.Dict.Get("W")) as PdfArray;
                if (wArr == null || wArr.Count != 3) return null;
                var wn0 = Resolve(wArr[0]) as PdfNum;
                var wn1 = Resolve(wArr[1]) as PdfNum;
                var wn2 = Resolve(wArr[2]) as PdfNum;
                if (wn0 == null || wn1 == null || wn2 == null) return null;
                int w0 = wn0.AsInt;
                int w1 = wn1.AsInt;
                int w2 = wn2.AsInt;
                if (w0 < 0 || w1 < 0 || w2 < 0 || w0 > 8 || w1 > 8 || w2 > 8) return null;
                long rowSizeL = (long)w0 + w1 + w2;
                if (rowSizeL <= 0 || rowSizeL > int.MaxValue) return null;
                int rowSize = (int)rowSizeL;

                var sizeNum = Resolve(stm.Dict.Get("Size")) as PdfNum;
                int maxSize = sizeNum != null ? sizeNum.AsInt : 0;
                var ranges = new List<int[]>();
                var indexArr = Resolve(stm.Dict.Get("Index")) as PdfArray;
                if (indexArr != null && indexArr.Count >= 2)
                {
                    for (int i = 0; i + 1 < indexArr.Count; i += 2)
                    {
                        var r0 = Resolve(indexArr[i]) as PdfNum;
                        var r1 = Resolve(indexArr[i + 1]) as PdfNum;
                        if (r0 == null || r1 == null || r1.AsInt < 0) continue;
                        ranges.Add(new[] { r0.AsInt, r1.AsInt });
                    }
                }
                else if (maxSize > 0)
                {
                    ranges.Add(new[] { 0, maxSize });
                }

                long ptr = 0;
                foreach (var r in ranges)
                {
                    int startObj = r[0];
                    int cnt = r[1];
                    for (int i = 0; i < cnt; i++)
                    {
                        if (ptr + rowSize > decoded.Length) break;
                        long f0 = (w0 == 0) ? 1 : ReadBigEndian(decoded, (int)ptr, w0);
                        long f1 = (w1 == 0) ? 0 : ReadBigEndian(decoded, (int)ptr + w0, w1);
                        long f2 = (w2 == 0) ? 0 : ReadBigEndian(decoded, (int)ptr + w0 + w1, w2);
                        ptr += rowSize;
                        if (f0 < 0 || f0 > 2) continue;

                        int curObj = startObj + i;
                        if (!_xref.ContainsKey(curObj))
                        {
                            _xref[curObj] = new XRefEntry
                            {
                                Type = (byte)f0,
                                Offset = f1,
                                Gen = (int)f2
                            };
                        }
                    }
                }
                return stm.Dict;
            }
        }

        private void ScanFallback()
        {
            _xref.Clear();
            int len = _data.Length;
            int i = 0;
            PdfDict foundTrailer = null;
            while (i < len - 6)
            {
                if (_data[i] >= '0' && _data[i] <= '9')
                {
                    if (i == 0 || _data[i - 1] == '\n' || _data[i - 1] == '\r' || _data[i - 1] == ' ')
                    {
                        int start = i;
                        var lex = new Lexer(_data, i);
                        int objNum, genNum;
                        if (lex.TryReadInt(out objNum) && lex.TryReadInt(out genNum))
                        {
                            lex.SkipWS();
                            if (lex.MatchKeyword("obj"))
                            {
                                _xref[objNum] = new XRefEntry { Type = 1, Offset = start, Gen = genNum };
                                i = lex.Pos;
                                continue;
                            }
                        }
                    }
                }
                else if (_data[i] == (byte)'t' && i + 7 <= len &&
                         (i == 0 || _data[i - 1] == '\n' || _data[i - 1] == '\r' || _data[i - 1] == ' ' || _data[i - 1] == '\t') &&
                         (i + 7 == len || _data[i + 7] == '\n' || _data[i + 7] == '\r' || _data[i + 7] == ' ' || _data[i + 7] == '\t' || _data[i + 7] == '<') &&
                         _data[i + 1] == (byte)'r' && _data[i + 2] == (byte)'a' &&
                         _data[i + 3] == (byte)'i' && _data[i + 4] == (byte)'l' &&
                         _data[i + 5] == (byte)'e' && _data[i + 6] == (byte)'r')
                {
                    var lex = new Lexer(_data, i + 7);
                    var d = lex.ParseObject(null) as PdfDict;
                    if (d != null && d.ContainsKey("Root")) foundTrailer = d;
                }
                i++;
            }

            if (foundTrailer != null) Trailer = foundTrailer;
            if (Trailer == null || !Trailer.ContainsKey("Root"))
            {
                // Find Catalog object directly
                foreach (var kv in new List<KeyValuePair<int, XRefEntry>>(_xref))
                {
                    try
                    {
                        var val = GetObject(kv.Key) as PdfDict;
                        if (val != null)
                        {
                            var t = val.Get("Type") as PdfName;
                            if (t != null && t.Name == "Catalog")
                            {
                                var tr = new PdfDict();
                                tr.Set("Root", new PdfRef(kv.Key, kv.Value.Gen));
                                Trailer = tr;
                                break;
                            }
                            if (t != null && t.Name == "XRef" && val.ContainsKey("Root"))
                            {
                                Trailer = val;
                                break;
                            }
                        }
                    }
                    catch { }
                }
            }
        }

        private static long ReadBigEndian(byte[] buf, int off, int count)
        {
            long v = 0;
            for (int i = 0; i < count; i++) v = (v << 8) | buf[off + i];
            return v;
        }

        public PdfVal Resolve(PdfVal val)
        {
            int guard = 0;
            while (val is PdfRef && guard++ < 16)
            {
                val = GetObject(((PdfRef)val).ObjNum);
            }
            return val;
        }

        public PdfVal GetObject(int objNum)
        {
            PdfVal cached;
            if (_objCache.TryGetValue(objNum, out cached)) return cached;

            XRefEntry entry;
            if (!_xref.TryGetValue(objNum, out entry) || entry.Type == 0)
                return PdfNull.Instance;

            PdfVal result = PdfNull.Instance;
            if (!_loadingObjs.Add(objNum)) return PdfNull.Instance;
            try
            {
            if (entry.Type == 1)
            {
                if (entry.Offset >= 0 && entry.Offset < _data.Length)
                {
                    var lex = new Lexer(_data, (int)entry.Offset);
                    int o, g;
                    if (lex.TryReadInt(out o) && lex.TryReadInt(out g))
                    {
                        lex.SkipWS();
                        if (lex.MatchKeyword("obj"))
                        {
                            result = lex.ParseObject(this) ?? PdfNull.Instance;
                        }
                    }
                }
            }
            else if (entry.Type == 2)
            {
                int stmObjNum = (int)entry.Offset;
                Dictionary<int, PdfVal> stmObjs;
                if (!_objStmCache.TryGetValue(stmObjNum, out stmObjs))
                {
                    stmObjs = LoadObjectStream(stmObjNum);
                    _objStmCache[stmObjNum] = stmObjs;
                }
                PdfVal inner;
                if (stmObjs.TryGetValue(objNum, out inner))
                    result = inner;
            }

            _objCache[objNum] = result;
            return result;
            }
            finally { _loadingObjs.Remove(objNum); }
        }

        private Dictionary<int, PdfVal> LoadObjectStream(int stmObjNum)
        {
            var dict = new Dictionary<int, PdfVal>();
            if (!_loadingObjStms.Add(stmObjNum)) return dict;
            try
            {
                var stm = GetObject(stmObjNum) as PdfStream;
                if (stm == null) return dict;
                PdfStream toDecode = stm;
                if (_streamDecryptor != null && IsEncrypted)
                {
                    XRefEntry se;
                    int sGen = _xref.TryGetValue(stmObjNum, out se) ? se.Gen : 0;
                    byte[] decRaw = _streamDecryptor(stmObjNum, sGen, stm.RawData);
                    toDecode = new PdfStream(stm.Dict, decRaw);
                }
                byte[] dec;
                try { dec = DecodeStream(toDecode); }
                catch { return dict; }
                var nNum = Resolve(stm.Dict.Get("N")) as PdfNum;
                var firstNum = Resolve(stm.Dict.Get("First")) as PdfNum;
                if (nNum == null || firstNum == null) return dict;
                int n = nNum.AsInt;
                int first = firstNum.AsInt;
                if (n <= 0 || first < 0 || first > dec.Length || n > dec.Length) return dict;

                var hdrLex = new Lexer(dec, 0);
                var pairs = new int[n, 2];
                for (int i = 0; i < n; i++)
                {
                    int o, rel;
                    if (!hdrLex.TryReadInt(out o) || !hdrLex.TryReadInt(out rel)) break;
                    if (rel < 0) continue;
                    pairs[i, 0] = o;
                    pairs[i, 1] = rel;
                }
                for (int i = 0; i < n; i++)
                {
                    int o = pairs[i, 0];
                    long offL = (long)first + pairs[i, 1];
                    if (o <= 0 || offL < first || offL >= dec.Length) continue;
                    var objLex = new Lexer(dec, (int)offL);
                    dict[o] = objLex.ParseObject(this) ?? PdfNull.Instance;
                }
                return dict;
            }
            finally { _loadingObjStms.Remove(stmObjNum); }
        }

        public byte[] DecodeStream(PdfStream stm)
        {
            byte[] buf = stm.RawData;
            PdfVal filterVal = Resolve(stm.Dict.Get("Filter"));
            PdfVal parmsVal = Resolve(stm.Dict.Get("DecodeParms"));
            if (filterVal == null || filterVal is PdfNull) return buf;

            var filters = new List<string>();
            var parmsList = new List<PdfDict>();

            if (filterVal is PdfName)
            {
                filters.Add(((PdfName)filterVal).Name);
                parmsList.Add(parmsVal as PdfDict);
            }
            else if (filterVal is PdfArray)
            {
                var fa = (PdfArray)filterVal;
                var pa = parmsVal as PdfArray;
                for (int i = 0; i < fa.Count; i++)
                {
                    var fn = Resolve(fa[i]) as PdfName;
                    filters.Add(fn != null ? fn.Name : "");
                    PdfDict pd = null;
                    if (pa != null && i < pa.Count) pd = Resolve(pa[i]) as PdfDict;
                    else if (pa == null && fa.Count == 1 && parmsVal is PdfDict) pd = (PdfDict)parmsVal;
                    parmsList.Add(pd);
                }
            }

            for (int i = 0; i < filters.Count; i++)
            {
                string f = filters[i];
                PdfDict pd = i < parmsList.Count ? parmsList[i] : null;
                if (f == "FlateDecode" || f == "Fl")
                {
                    buf = InflateZlib(buf);
                    if (pd != null) buf = ApplyPredictor(buf, pd);
                }
                else if (f == "ASCIIHexDecode" || f == "AHx")
                {
                    buf = DecodeAsciiHex(buf);
                }
                else if (f == "ASCII85Decode" || f == "A85")
                {
                    buf = DecodeAscii85(buf);
                }
                else if (f == "RunLengthDecode" || f == "RL")
                {
                    buf = DecodeRunLength(buf);
                }
                else
                {
                    throw new NotSupportedException("Unsupported stream filter: " + f);
                }
            }
            return buf;
        }

        public static bool CanDecodeFilter(PdfStream stm, PdfDocumentReader reader)
        {
            PdfVal filterVal = reader.Resolve(stm.Dict.Get("Filter"));
            if (filterVal == null || filterVal is PdfNull) return true;
            if (filterVal is PdfName) return IsSupportedFilter(((PdfName)filterVal).Name);
            if (filterVal is PdfArray)
            {
                foreach (var it in ((PdfArray)filterVal).Items)
                {
                    var fn = reader.Resolve(it) as PdfName;
                    if (fn == null || !IsSupportedFilter(fn.Name)) return false;
                }
                return true;
            }
            return false;
        }

        private static bool IsSupportedFilter(string f)
        {
            return f == "FlateDecode" || f == "Fl" ||
                   f == "ASCIIHexDecode" || f == "AHx" ||
                   f == "ASCII85Decode" || f == "A85" ||
                   f == "RunLengthDecode" || f == "RL";
        }

        private static byte[] InflateZlib(byte[] input)
        {
            int off = 0;
            if (input.Length >= 2)
            {
                byte cmf = input[0];
                byte flg = input[1];
                if ((cmf & 0x0F) == 8 && ((cmf << 8) + flg) % 31 == 0)
                {
                    off = 2;
                    if ((flg & 0x20) != 0)
                    {
                        if (input.Length < 6) throw new InvalidDataException("Truncated zlib FDICT header.");
                        off += 4;
                    }
                }
            }
            if (off >= input.Length) return new byte[0];
            try
            {
                using (var src = new MemoryStream(input, off, input.Length - off))
                using (var ds = new DeflateStream(src, CompressionMode.Decompress))
                using (var dst = new MemoryStream())
                {
                    ds.CopyTo(dst);
                    return dst.ToArray();
                }
            }
            catch
            {
                if (off == 0) throw;
                using (var src = new MemoryStream(input, 0, input.Length))
                using (var ds = new DeflateStream(src, CompressionMode.Decompress))
                using (var dst = new MemoryStream())
                {
                    ds.CopyTo(dst);
                    return dst.ToArray();
                }
            }
        }

        private byte[] ApplyPredictor(byte[] data, PdfDict parms)
        {
            var predNum = Resolve(parms.Get("Predictor")) as PdfNum;
            int pred = predNum != null ? predNum.AsInt : 1;
            if (pred <= 1) return data;

            var colNum = Resolve(parms.Get("Columns")) as PdfNum;
            var colorsNum = Resolve(parms.Get("Colors")) as PdfNum;
            var bpcNum = Resolve(parms.Get("BitsPerComponent")) as PdfNum;
            int cols = colNum != null ? colNum.AsInt : 1;
            int colors = colorsNum != null ? colorsNum.AsInt : 1;
            int bpc = bpcNum != null ? bpcNum.AsInt : 8;
            if (cols <= 0 || colors <= 0 || bpc <= 0) return data;
            long bppL = ((long)colors * bpc + 7L) / 8L;
            long rowBytesL = ((long)cols * colors * bpc + 7L) / 8L;
            if (bppL <= 0 || rowBytesL <= 0 || rowBytesL >= int.MaxValue) return data;
            int bpp = (int)bppL;
            int rowBytes = (int)rowBytesL;

            if (pred == 2)
            {
                if (bpc != 8)
                    throw new NotSupportedException("Unsupported TIFF Predictor 2 BitsPerComponent: " + bpc);
                byte[] outBuf = (byte[])data.Clone();
                for (int r = 0; r < outBuf.Length; r += rowBytes)
                {
                    int end = Math.Min(outBuf.Length, r + rowBytes);
                    for (int i = r + bpp; i < end; i++)
                        outBuf[i] = (byte)(outBuf[i] + outBuf[i - bpp]);
                }
                return outBuf;
            }
            if (pred >= 10 && pred <= 15)
            {
                int stride = rowBytes + 1;
                if (stride <= 1) return data;
                int rows = data.Length / stride;
                byte[] outBuf = new byte[rows * rowBytes];
                for (int r = 0; r < rows; r++)
                {
                    int inBase = r * stride;
                    int outBase = r * rowBytes;
                    int prevBase = outBase - rowBytes;
                    byte filter = data[inBase];
                    for (int i = 0; i < rowBytes; i++)
                    {
                        byte raw = data[inBase + 1 + i];
                        int left = (i >= bpp) ? outBuf[outBase + i - bpp] : 0;
                        int up = (r > 0) ? outBuf[prevBase + i] : 0;
                        int upLeft = (r > 0 && i >= bpp) ? outBuf[prevBase + i - bpp] : 0;
                        int val;
                        switch (filter)
                        {
                            case 0: val = raw; break;
                            case 1: val = raw + left; break;
                            case 2: val = raw + up; break;
                            case 3: val = raw + ((left + up) >> 1); break;
                            case 4: val = raw + Paeth(left, up, upLeft); break;
                            default: val = raw; break;
                        }
                        outBuf[outBase + i] = (byte)val;
                    }
                }
                return outBuf;
            }
            return data;
        }

        private static int Paeth(int a, int b, int c)
        {
            int p = a + b - c;
            int pa = Math.Abs(p - a);
            int pb = Math.Abs(p - b);
            int pc = Math.Abs(p - c);
            if (pa <= pb && pa <= pc) return a;
            if (pb <= pc) return b;
            return c;
        }

        private static byte[] DecodeAsciiHex(byte[] input)
        {
            using (var ms = new MemoryStream())
            {
                int hi = -1;
                foreach (byte b in input)
                {
                    if (b == '>') break;
                    int d = -1;
                    if (b >= '0' && b <= '9') d = b - '0';
                    else if (b >= 'a' && b <= 'f') d = b - 'a' + 10;
                    else if (b >= 'A' && b <= 'F') d = b - 'A' + 10;
                    if (d < 0) continue;
                    if (hi < 0) hi = d;
                    else { ms.WriteByte((byte)((hi << 4) | d)); hi = -1; }
                }
                if (hi >= 0) ms.WriteByte((byte)(hi << 4));
                return ms.ToArray();
            }
        }

        private static byte[] DecodeAscii85(byte[] input)
        {
            using (var ms = new MemoryStream())
            {
                uint tuple = 0;
                int count = 0;
                for (int i = 0; i < input.Length; i++)
                {
                    byte b = input[i];
                    if (b == ' ' || b == '\t' || b == '\r' || b == '\n' || b == '\f' || b == 0) continue;
                    if (b == '~') break;
                    if (b == 'z' && count == 0)
                    {
                        ms.WriteByte(0); ms.WriteByte(0); ms.WriteByte(0); ms.WriteByte(0);
                        continue;
                    }
                    if (b < '!' || b > 'u') continue;
                    tuple = tuple * 85u + (uint)(b - '!');
                    count++;
                    if (count == 5)
                    {
                        ms.WriteByte((byte)(tuple >> 24));
                        ms.WriteByte((byte)(tuple >> 16));
                        ms.WriteByte((byte)(tuple >> 8));
                        ms.WriteByte((byte)tuple);
                        tuple = 0; count = 0;
                    }
                }
                if (count > 1)
                {
                    for (int k = count; k < 5; k++) tuple = tuple * 85u + 84u;
                    for (int k = 0; k < count - 1; k++)
                        ms.WriteByte((byte)(tuple >> (24 - 8 * k)));
                }
                return ms.ToArray();
            }
        }

        private static byte[] DecodeRunLength(byte[] input)
        {
            using (var ms = new MemoryStream())
            {
                int i = 0;
                while (i < input.Length)
                {
                    int len = input[i++];
                    if (len == 128) break;
                    if (len < 128)
                    {
                        int cnt = len + 1;
                        if (i + cnt > input.Length) cnt = input.Length - i;
                        ms.Write(input, i, cnt);
                        i += cnt;
                    }
                    else
                    {
                        if (i >= input.Length) break;
                        byte val = input[i++];
                        int cnt = 257 - len;
                        for (int k = 0; k < cnt; k++) ms.WriteByte(val);
                    }
                }
                return ms.ToArray();
            }
        }

        public List<PdfPageInfo> GetPages()
        {
            var pages = new List<PdfPageInfo>();
            var rootRef = Trailer.Get("Root") as PdfRef;
            var catalog = Resolve(rootRef) as PdfDict;
            if (catalog == null) throw new InvalidDataException("Invalid PDF: Catalog not found.");
            var pagesNode = catalog.Get("Pages");
            WalkPages(pagesNode, null, null, 0, null, pages);
            return pages;
        }

        private void WalkPages(PdfVal nodeRef, double[] inhMedia, double[] inhCrop, int inhRotate, PdfDict inhRes, List<PdfPageInfo> outPages)
        {
            WalkPages(nodeRef, inhMedia, inhCrop, inhRotate, inhRes, outPages, new HashSet<int>());
        }

        private void WalkPages(PdfVal nodeRef, double[] inhMedia, double[] inhCrop, int inhRotate, PdfDict inhRes, List<PdfPageInfo> outPages, HashSet<int> visited)
        {
            int objNum = (nodeRef is PdfRef) ? ((PdfRef)nodeRef).ObjNum : -1;
            if (objNum > 0 && !visited.Add(objNum)) return;
            var dict = Resolve(nodeRef) as PdfDict;
            if (dict == null) return;

            double[] curMedia = ReadRect(dict.Get("MediaBox")) ?? inhMedia;
            double[] curCrop = ReadRect(dict.Get("CropBox")) ?? inhCrop;
            var rotNum = Resolve(dict.Get("Rotate")) as PdfNum;
            int curRotate = rotNum != null ? NormalizeRotate(rotNum.AsInt) : inhRotate;

            PdfDict curRes = inhRes;
            var localRes = Resolve(dict.Get("Resources")) as PdfDict;
            if (localRes != null)
            {
                if (inhRes == null) curRes = localRes;
                else curRes = MergeResources(inhRes, localRes);
            }

            var typeName = Resolve(dict.Get("Type")) as PdfName;
            string typeStr = typeName != null ? typeName.Name : "";
            if (typeStr == "Pages" || (typeStr == "" && dict.ContainsKey("Kids")))
            {
                var kids = Resolve(dict.Get("Kids")) as PdfArray;
                if (kids != null)
                {
                    foreach (var kid in kids.Items)
                        WalkPages(kid, curMedia, curCrop, curRotate, curRes, outPages, visited);
                }
            }
            else
            {
                if (curMedia == null) curMedia = new[] { 0.0, 0.0, 595.0, 842.0 };
                double mx0 = Math.Min(curMedia[0], curMedia[2]);
                double my0 = Math.Min(curMedia[1], curMedia[3]);
                double mx1 = Math.Max(curMedia[0], curMedia[2]);
                double my1 = Math.Max(curMedia[1], curMedia[3]);

                double cx0 = mx0, cy0 = my0, cx1 = mx1, cy1 = my1;
                if (curCrop != null)
                {
                    double rx0 = Math.Min(curCrop[0], curCrop[2]);
                    double ry0 = Math.Min(curCrop[1], curCrop[3]);
                    double rx1 = Math.Max(curCrop[0], curCrop[2]);
                    double ry1 = Math.Max(curCrop[1], curCrop[3]);
                    cx0 = Math.Max(mx0, rx0);
                    cy0 = Math.Max(my0, ry0);
                    cx1 = Math.Min(mx1, rx1);
                    cy1 = Math.Min(my1, ry1);
                    if (cx1 <= cx0 || cy1 <= cy0) { cx0 = mx0; cy0 = my0; cx1 = mx1; cy1 = my1; }
                }

                outPages.Add(new PdfPageInfo
                {
                    Index = outPages.Count,
                    ObjNum = objNum,
                    Dict = dict,
                    MediaX0 = mx0, MediaY0 = my0, MediaX1 = mx1, MediaY1 = my1,
                    CropX0 = cx0, CropY0 = cy0, CropX1 = cx1, CropY1 = cy1,
                    Rotate = curRotate,
                    InheritedResources = curRes
                });
            }
        }

        private PdfDict MergeResources(PdfDict parent, PdfDict child)
        {
            var merged = parent.CloneShallow();
            foreach (var k in child.Order)
            {
                var pSub = Resolve(parent.Get(k)) as PdfDict;
                var cSub = Resolve(child.Get(k)) as PdfDict;
                if (pSub != null && cSub != null)
                {
                    var sub = pSub.CloneShallow();
                    foreach (var sk in cSub.Order) sub.Set(sk, cSub.Get(sk));
                    merged.Set(k, sub);
                }
                else
                {
                    merged.Set(k, child.Get(k));
                }
            }
            return merged;
        }

        private double[] ReadRect(PdfVal val)
        {
            var arr = Resolve(val) as PdfArray;
            if (arr == null || arr.Count != 4) return null;
            var r = new double[4];
            for (int i = 0; i < 4; i++)
            {
                var n = Resolve(arr[i]) as PdfNum;
                if (n == null) return null;
                r[i] = n.Value;
            }
            return r;
        }

        private static int NormalizeRotate(int deg)
        {
            int r = ((deg % 360) + 360) % 360;
            if (r == 90 || r == 180 || r == 270) return r;
            return 0;
        }

        private sealed class Lexer
        {
            private readonly byte[] _buf;
            public int Pos;
            public Lexer(byte[] buf, int pos) { _buf = buf; Pos = pos; }

            public void SkipWS()
            {
                while (Pos < _buf.Length)
                {
                    byte b = _buf[Pos];
                    if (b == ' ' || b == '\t' || b == '\r' || b == '\n' || b == '\f' || b == 0)
                    {
                        Pos++;
                    }
                    else if (b == '%')
                    {
                        while (Pos < _buf.Length && _buf[Pos] != '\n' && _buf[Pos] != '\r') Pos++;
                    }
                    else break;
                }
            }

            public bool MatchKeyword(string kw)
            {
                int saved = Pos;
                if (Pos + kw.Length > _buf.Length) return false;
                for (int i = 0; i < kw.Length; i++)
                {
                    if (_buf[Pos + i] != (byte)kw[i]) return false;
                }
                int after = Pos + kw.Length;
                if (after < _buf.Length && !IsDelimOrWS(_buf[after])) return false;
                Pos = after;
                return true;
            }

            public bool TryReadInt(out int val)
            {
                val = 0;
                long lv;
                if (!TryReadLong(out lv)) return false;
                val = (int)lv;
                return true;
            }

            public bool TryReadLong(out long val)
            {
                val = 0;
                SkipWS();
                int saved = Pos;
                bool neg = false;
                if (Pos < _buf.Length && (_buf[Pos] == '+' || _buf[Pos] == '-'))
                {
                    neg = _buf[Pos] == '-';
                    Pos++;
                }
                int dStart = Pos;
                while (Pos < _buf.Length && _buf[Pos] >= '0' && _buf[Pos] <= '9') Pos++;
                if (Pos == dStart) { Pos = saved; return false; }
                long acc = 0;
                for (int i = dStart; i < Pos; i++) acc = acc * 10 + (_buf[i] - '0');
                val = neg ? -acc : acc;
                return true;
            }

            private static bool IsDelimOrWS(byte b)
            {
                return b == ' ' || b == '\t' || b == '\r' || b == '\n' || b == '\f' || b == 0 ||
                       b == '(' || b == ')' || b == '<' || b == '>' || b == '[' || b == ']' ||
                       b == '{' || b == '}' || b == '/' || b == '%';
            }

            public PdfVal ParseObject(PdfDocumentReader reader)
            {
                SkipWS();
                if (Pos >= _buf.Length) return null;
                byte b = _buf[Pos];

                if (b == '<')
                {
                    if (Pos + 1 < _buf.Length && _buf[Pos + 1] == '<')
                    {
                        var dict = ParseDict(reader);
                        int saved = Pos;
                        SkipWS();
                        if (Pos + 6 <= _buf.Length &&
                            _buf[Pos] == 's' && _buf[Pos + 1] == 't' && _buf[Pos + 2] == 'r' &&
                            _buf[Pos + 3] == 'e' && _buf[Pos + 4] == 'a' && _buf[Pos + 5] == 'm')
                        {
                            int after = Pos + 6;
                            if (after < _buf.Length && _buf[after] == '\r')
                            {
                                after++;
                                if (after < _buf.Length && _buf[after] == '\n') after++;
                                Pos = after;
                                byte[] raw = ReadStreamData(dict, reader);
                                return new PdfStream(dict, raw);
                            }
                            else if (after < _buf.Length && _buf[after] == '\n')
                            {
                                Pos = after + 1;
                                byte[] raw = ReadStreamData(dict, reader);
                                return new PdfStream(dict, raw);
                            }
                        }
                        Pos = saved;
                        return dict;
                    }
                    return ParseHexString();
                }
                if (b == '(') return ParseLiteralString();
                if (b == '/') return ParseName();
                if (b == '[') return ParseArray(reader);

                if (b == 't' && MatchKeyword("true")) return new PdfBool(true);
                if (b == 'f' && MatchKeyword("false")) return new PdfBool(false);
                if (b == 'n' && MatchKeyword("null")) return PdfNull.Instance;

                if ((b >= '0' && b <= '9') || b == '-' || b == '+' || b == '.')
                {
                    int start = Pos;
                    PdfNum n1 = ParseNumber();
                    if (n1 == null) return null;
                    if (n1.IsInt && n1.Value >= 0)
                    {
                        int afterN1 = Pos;
                        SkipWS();
                        if (Pos < _buf.Length && _buf[Pos] >= '0' && _buf[Pos] <= '9')
                        {
                            PdfNum n2 = ParseNumber();
                            if (n2 != null && n2.IsInt && n2.Value >= 0)
                            {
                                SkipWS();
                                if (MatchKeyword("R"))
                                    return new PdfRef(n1.AsInt, n2.AsInt);
                            }
                        }
                        Pos = afterN1;
                    }
                    return n1;
                }

                // Unexpected token: skip at least one byte (handles stray delimiters like ), >, }, {)
                if (Pos < _buf.Length && IsDelimOrWS(_buf[Pos]))
                    Pos++;
                else
                    while (Pos < _buf.Length && !IsDelimOrWS(_buf[Pos])) Pos++;
                return null;
            }

            private byte[] ReadStreamData(PdfDict dict, PdfDocumentReader reader)
            {
                int start = Pos;
                int length = -1;
                if (dict != null && dict.ContainsKey("Length"))
                {
                    PdfVal lv = dict.Get("Length");
                    if (lv is PdfNum) length = ((PdfNum)lv).AsInt;
                    else if (lv is PdfRef && reader != null)
                    {
                        var r = reader.Resolve(lv) as PdfNum;
                        if (r != null) length = r.AsInt;
                    }
                }

                if (length >= 0 && (long)start + length <= _buf.Length)
                {
                    int check = start + length;
                    while (check < _buf.Length && (_buf[check] == ' ' || _buf[check] == '\t' || _buf[check] == '\r' || _buf[check] == '\n')) check++;
                    if (check + 9 <= _buf.Length && MatchesAt(check, "endstream"))
                    {
                        byte[] data = new byte[length];
                        Buffer.BlockCopy(_buf, start, data, 0, length);
                        Pos = check + 9;
                        return data;
                    }
                }

                // Fallback: scan for endstream
                int endIdx = FindBytes(start, "endstream");
                if (endIdx < 0) endIdx = _buf.Length;
                int dataEnd = endIdx;
                if (dataEnd > start && _buf[dataEnd - 1] == '\n')
                {
                    dataEnd--;
                    if (dataEnd > start && _buf[dataEnd - 1] == '\r') dataEnd--;
                }
                else if (dataEnd > start && _buf[dataEnd - 1] == '\r')
                {
                    dataEnd--;
                }
                byte[] res = new byte[Math.Max(0, dataEnd - start)];
                if (res.Length > 0) Buffer.BlockCopy(_buf, start, res, 0, res.Length);
                Pos = Math.Min(_buf.Length, endIdx + 9);
                return res;
            }

            private bool MatchesAt(int p, string s)
            {
                if (p + s.Length > _buf.Length) return false;
                for (int i = 0; i < s.Length; i++)
                    if (_buf[p + i] != (byte)s[i]) return false;
                return true;
            }

            private int FindBytes(int start, string needle)
            {
                int nLen = needle.Length;
                int limit = _buf.Length - nLen;
                byte first = (byte)needle[0];
                for (int i = start; i <= limit; i++)
                {
                    if (_buf[i] == first)
                    {
                        bool ok = true;
                        for (int j = 1; j < nLen; j++)
                        {
                            if (_buf[i + j] != (byte)needle[j]) { ok = false; break; }
                        }
                        if (ok) return i;
                    }
                }
                return -1;
            }

            private int _nestDepth = 0;

            private PdfDict ParseDict(PdfDocumentReader reader)
            {
                Pos += 2; // <<
                var dict = new PdfDict();
                if (_nestDepth >= 128) return dict;
                _nestDepth++;
                try
                {
                while (Pos < _buf.Length)
                {
                    SkipWS();
                    if (Pos + 1 < _buf.Length && _buf[Pos] == '>' && _buf[Pos + 1] == '>')
                    {
                        Pos += 2;
                        break;
                    }
                    if (_buf[Pos] != '/') { Pos++; continue; }
                    var name = ParseName();
                    var val = ParseObject(reader);
                    if (val != null) dict.Set(name.Name, val);
                }
                return dict;
                }
                finally { _nestDepth--; }
            }

            private PdfArray ParseArray(PdfDocumentReader reader)
            {
                Pos++; // [
                var arr = new PdfArray();
                if (_nestDepth >= 128) return arr;
                _nestDepth++;
                try
                {
                while (Pos < _buf.Length)
                {
                    SkipWS();
                    if (Pos < _buf.Length && _buf[Pos] == ']') { Pos++; break; }
                    var item = ParseObject(reader);
                    if (item != null) arr.Items.Add(item);
                }
                return arr;
                }
                finally { _nestDepth--; }
            }

            private PdfName ParseName()
            {
                Pos++; // /
                var ms = new MemoryStream();
                while (Pos < _buf.Length && !IsDelimOrWS(_buf[Pos]))
                {
                    byte b = _buf[Pos++];
                    if (b == '#' && Pos + 1 < _buf.Length)
                    {
                        int h1 = HexVal(_buf[Pos]);
                        int h2 = HexVal(_buf[Pos + 1]);
                        if (h1 >= 0 && h2 >= 0)
                        {
                            ms.WriteByte((byte)((h1 << 4) | h2));
                            Pos += 2;
                            continue;
                        }
                    }
                    ms.WriteByte(b);
                }
                return new PdfName(Encoding.GetEncoding(28591).GetString(ms.ToArray()));
            }

            private PdfString ParseHexString()
            {
                Pos++; // <
                var ms = new MemoryStream();
                int hi = -1;
                while (Pos < _buf.Length)
                {
                    byte b = _buf[Pos++];
                    if (b == '>') break;
                    int d = HexVal(b);
                    if (d < 0) continue;
                    if (hi < 0) hi = d;
                    else { ms.WriteByte((byte)((hi << 4) | d)); hi = -1; }
                }
                if (hi >= 0) ms.WriteByte((byte)(hi << 4));
                return new PdfString(ms.ToArray(), true);
            }

            private PdfString ParseLiteralString()
            {
                Pos++; // (
                var ms = new MemoryStream();
                int depth = 1;
                while (Pos < _buf.Length && depth > 0)
                {
                    byte b = _buf[Pos++];
                    if (b == '\\')
                    {
                        if (Pos >= _buf.Length) break;
                        byte e = _buf[Pos++];
                        switch (e)
                        {
                            case (byte)'n': ms.WriteByte((byte)'\n'); break;
                            case (byte)'r': ms.WriteByte((byte)'\r'); break;
                            case (byte)'t': ms.WriteByte((byte)'\t'); break;
                            case (byte)'b': ms.WriteByte((byte)'\b'); break;
                            case (byte)'f': ms.WriteByte((byte)'\f'); break;
                            case (byte)'(': ms.WriteByte((byte)'('); break;
                            case (byte)')': ms.WriteByte((byte)')'); break;
                            case (byte)'\\': ms.WriteByte((byte)'\\'); break;
                            case (byte)'\r':
                                if (Pos < _buf.Length && _buf[Pos] == '\n') Pos++;
                                break;
                            case (byte)'\n':
                                break;
                            default:
                                if (e >= '0' && e <= '7')
                                {
                                    int oct = e - '0';
                                    for (int k = 0; k < 2 && Pos < _buf.Length && _buf[Pos] >= '0' && _buf[Pos] <= '7'; k++)
                                        oct = oct * 8 + (_buf[Pos++] - '0');
                                    ms.WriteByte((byte)(oct & 0xFF));
                                }
                                else ms.WriteByte(e);
                                break;
                        }
                    }
                    else if (b == '(')
                    {
                        depth++;
                        ms.WriteByte(b);
                    }
                    else if (b == ')')
                    {
                        depth--;
                        if (depth > 0) ms.WriteByte(b);
                    }
                    else
                    {
                        ms.WriteByte(b);
                    }
                }
                return new PdfString(ms.ToArray(), false);
            }

            private PdfNum ParseNumber()
            {
                int start = Pos;
                bool isInt = true;
                if (Pos < _buf.Length && (_buf[Pos] == '-' || _buf[Pos] == '+')) Pos++;
                while (Pos < _buf.Length)
                {
                    byte b = _buf[Pos];
                    if (b >= '0' && b <= '9') Pos++;
                    else if (b == '.' && isInt) { isInt = false; Pos++; }
                    else break;
                }
                if (Pos == start) return null;
                string raw = Encoding.ASCII.GetString(_buf, start, Pos - start);
                double val;
                if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out val))
                    return null;
                return new PdfNum(val, raw, isInt);
            }

            private static int HexVal(byte b)
            {
                if (b >= '0' && b <= '9') return b - '0';
                if (b >= 'a' && b <= 'f') return b - 'a' + 10;
                if (b >= 'A' && b <= 'F') return b - 'A' + 10;
                return -1;
            }
        }
    }

    public struct CropInsets
    {
        public double Left;
        public double Top;
        public double Right;
        public double Bottom;
        public bool IsZero { get { return Left <= 0.1 && Top <= 0.1 && Right <= 0.1 && Bottom <= 0.1; } }
        public CropInsets(double l, double t, double r, double b) { Left = l; Top = t; Right = r; Bottom = b; }
    }

    public struct PageSliceKey
    {
        public int PageIndex;
        public int SliceIndex;
        public PageSliceKey(int p, int s) { PageIndex = p; SliceIndex = s; }
    }

    public sealed class PageSplitSpec
    {
        public List<double> Cuts = new List<double>();
        public List<int> SliceRotations = new List<int>(); // extra CW rotation (0, 90, 180, 270) per slice
        public List<bool> SliceDeleted = new List<bool>();   // true = exclude slice from output PDF
        public List<CropInsets> SliceCrops = new List<CropInsets>(); // visual insets in PDF pts per slice
    }

    public sealed class MultiSourceDocInput
    {
        public int DocId;
        public bool IsImage;
        public byte[] Bytes;
        public bool IsJpeg;
        public int PixelWidth;
        public int PixelHeight;
        public int JpegComponents;
        public int ExifRotate;
        public bool ExifFlipped;
    }

    public sealed class MultiSourcePageSpec
    {
        public int GlobalPageIndex;
        public int SourceDocId;
        public int LocalPageIndex;
        public bool IsImage;
        public double ImageWidthPts;
        public double ImageHeightPts;
        public int BaseRotate;
        public PageSplitSpec SplitSpec;
        public PageAnnotations Annotations;
    }

    public static class PdfLosslessSplitter
    {
        private static readonly Encoding Latin1 = Encoding.GetEncoding(28591);
        private static readonly byte[] JpxAsciiBytes = Encoding.ASCII.GetBytes("JPXDecode");

        /// <summary>
        /// Ultra-fast raw byte check to skip async preview optimization for PDFs without JPEG 2000 images.
        /// </summary>
        public static bool MightContainJpx(byte[] pdfBytes)
        {
            if (pdfBytes == null || pdfBytes.Length < 16) return false;
            int lim = pdfBytes.Length - JpxAsciiBytes.Length;
            byte first = JpxAsciiBytes[0];
            for (int i = 0; i <= lim; i++)
            {
                if (pdfBytes[i] != first) continue;
                bool match = true;
                for (int j = 1; j < JpxAsciiBytes.Length; j++)
                {
                    if (pdfBytes[i + j] != JpxAsciiBytes[j]) { match = false; break; }
                }
                if (match) return true;
            }
            return false;
        }

        private static bool IsPureJpxFilter(PdfDocumentReader reader, PdfDict dict)
        {
            if (dict == null) return false;
            PdfVal flt = reader.Resolve(dict.Get("Filter"));
            if (flt is PdfName) return ((PdfName)flt).Name == "JPXDecode";
            if (flt is PdfArray)
            {
                var fa = (PdfArray)flt;
                if (fa.Count == 1)
                {
                    var fn = reader.Resolve(fa[0]) as PdfName;
                    return fn != null && fn.Name == "JPXDecode";
                }
            }
            return false;
        }

        private static ImageCodecInfo _cachedJpegCodec;
        private static ImageCodecInfo GetJpegCodec()
        {
            if (_cachedJpegCodec != null) return _cachedJpegCodec;
            foreach (var c in ImageCodecInfo.GetImageEncoders())
            {
                if (c.FormatID == ImageFormat.Jpeg.Guid)
                {
                    _cachedJpegCodec = c;
                    return c;
                }
            }
            return null;
        }

        private static byte[] EncodeRgb24AsJpeg(byte[] rgb, int w, int h, long quality)
        {
            int ow, oh;
            return EncodeRgb24AsJpeg(rgb, w, h, quality, 0, out ow, out oh);
        }

        private static byte[] EncodeRgb24AsJpeg(byte[] rgb, int w, int h, long quality, int maxDim, out int outW, out int outH)
        {
            outW = w;
            outH = h;
            var codec = GetJpegCodec();
            if (codec == null) return null;
            using (var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb))
            {
                var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
                try
                {
                    int rowBytes = w * 3;
                    int stride = bd.Stride;
                    byte[] row = new byte[rowBytes];
                    for (int y = 0; y < h; y++)
                    {
                        int sp = y * rowBytes;
                        for (int x = 0; x < rowBytes; x += 3)
                        {
                            row[x]     = rgb[sp + x + 2]; // B
                            row[x + 1] = rgb[sp + x + 1]; // G
                            row[x + 2] = rgb[sp + x];     // R
                        }
                        Marshal.Copy(row, 0, new IntPtr(bd.Scan0.ToInt64() + (long)y * stride), rowBytes);
                    }
                }
                finally { bmp.UnlockBits(bd); }

                if (maxDim > 0 && (w > maxDim || h > maxDim))
                {
                    double s = Math.Min((double)maxDim / w, (double)maxDim / h);
                    int nw = Math.Max(1, (int)Math.Round(w * s));
                    int nh = Math.Max(1, (int)Math.Round(h * s));
                    outW = nw;
                    outH = nh;
                    using (var small = new Bitmap(nw, nh, PixelFormat.Format24bppRgb))
                    {
                        using (var g = Graphics.FromImage(small))
                        {
                            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                            g.PixelOffsetMode = PixelOffsetMode.Half;
                            g.DrawImage(bmp, 0, 0, nw, nh);
                        }
                        using (var ep = new EncoderParameters(1))
                        using (var ms = new MemoryStream())
                        {
                            ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                            small.Save(ms, codec, ep);
                            return ms.ToArray();
                        }
                    }
                }

                using (var ep = new EncoderParameters(1))
                using (var ms = new MemoryStream())
                {
                    ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                    bmp.Save(ms, codec, ep);
                    return ms.ToArray();
                }
            }
        }

        private sealed class JpxTranscodeJob
        {
            public int ObjId;
            public byte[] RawData;
            public PdfDict OrigDict;
            public bool HasCsVal;
            public bool IsPlainDeviceRgb;
            public bool IsPlainDeviceGray;
            public bool CompatibleCs3;
            public bool HasSMask;
            public bool HasMask;
            public bool HasDecode;
            public bool IsImageMask;
            public PdfStream FullOverride;
            public PdfStream ThumbOverride;
        }

        /// <summary>
        /// Builds an in-memory fast-preview copy of a PDF by transcoding /JPXDecode (JPEG 2000) images
        /// using FastJpxDecoder into WinRT-native /DCTDecode (large opaque DeviceRGB scans) or
        /// lossless /FlateDecode (Indexed, grayscale, SMask, Decode, or small logos).
        /// Original PDF bytes remain 100% untouched for lossless saving/splitting.
        /// Returns null when no /JPXDecode images are transcoded.
        /// </summary>
        public static byte[] BuildFastPreviewPdf(PdfDocumentReader reader, out int transcodedCount, Action<int, int> onProgress)
        {
            byte[] thumbBytes;
            return BuildFastPreviewPdf(reader, out transcodedCount, out thumbBytes, onProgress);
        }

        public static byte[] BuildFastPreviewPdf(PdfDocumentReader reader, out int transcodedCount, out byte[] thumbPreviewBytes, Action<int, int> onProgress)
        {
            transcodedCount = 0;
            thumbPreviewBytes = null;
            if (reader == null || reader.IsEncrypted || reader.Trailer == null) return null;
            var rootRef = reader.Trailer.Get("Root") as PdfRef;
            if (rootRef == null) return null;

            var reachable = CollectReachableObjectIds(reader, rootRef);
            var jpxIds = new List<int>();
            foreach (int id in reachable)
            {
                var stm = reader.GetObject(id) as PdfStream;
                if (stm == null) continue;
                var sub = reader.Resolve(stm.Dict.Get("Subtype")) as PdfName;
                if (sub == null || sub.Name != "Image") continue;
                if (!IsPureJpxFilter(reader, stm.Dict)) continue;
                jpxIds.Add(id);
            }
            if (jpxIds.Count == 0) return null;
            jpxIds.Sort();

            // Pre-extract all PDF reader metadata sequentially (PdfDocumentReader is not thread-safe).
            int total = jpxIds.Count;
            var jobs = new JpxTranscodeJob[total];
            for (int i = 0; i < total; i++)
            {
                int id = jpxIds[i];
                var stm = reader.GetObject(id) as PdfStream;
                if (stm == null) continue;

                var csVal = reader.Resolve(stm.Dict.Get("ColorSpace"));
                var csName = csVal as PdfName;
                bool isPlainDeviceRgb = (csName != null && csName.Name == "DeviceRGB");
                bool isPlainDeviceGray = (csName != null && csName.Name == "DeviceGray");
                bool compatibleCs3 = isPlainDeviceRgb;
                if (!compatibleCs3 && csVal is PdfArray)
                {
                    var csa = (PdfArray)csVal;
                    var csKind = csa.Count >= 2 ? (reader.Resolve(csa[0]) as PdfName) : null;
                    if (csKind != null && csKind.Name == "ICCBased")
                    {
                        var iccStm = reader.Resolve(csa[1]) as PdfStream;
                        var nVal = iccStm != null ? (reader.Resolve(iccStm.Dict.Get("N")) as PdfNum) : null;
                        compatibleCs3 = (nVal != null && nVal.AsInt == 3);
                    }
                }
                var imgMaskVal = reader.Resolve(stm.Dict.Get("ImageMask")) as PdfBool;
                jobs[i] = new JpxTranscodeJob
                {
                    ObjId = id,
                    RawData = stm.RawData,
                    OrigDict = stm.Dict,
                    HasCsVal = (csVal != null),
                    IsPlainDeviceRgb = isPlainDeviceRgb,
                    IsPlainDeviceGray = isPlainDeviceGray,
                    CompatibleCs3 = compatibleCs3,
                    HasSMask = stm.Dict.ContainsKey("SMask"),
                    HasMask = stm.Dict.ContainsKey("Mask"),
                    HasDecode = stm.Dict.ContainsKey("Decode"),
                    IsImageMask = (imgMaskVal != null && imgMaskVal.Value)
                };
            }

            // Decode JPX & encode preview streams in parallel across CPU cores!
            int done = 0;
            var popts = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount) };
            Parallel.For(0, total, popts, i =>
            {
                var job = jobs[i];
                if (job != null && job.RawData != null)
                {
                    FastJpxDecoder.DecodedImage img;
                    if (FastJpxDecoder.TryDecode(job.RawData, out img))
                    {
                        bool useJpeg = (img.Components == 3 && job.IsPlainDeviceRgb && !job.HasSMask && !job.HasMask && !job.HasDecode && !job.IsImageMask &&
                                        (long)img.Width * img.Height > 256L * 256L);

                        byte[] newData = null;
                        string newFilter = null;
                        if (useJpeg)
                        {
                            newData = EncodeRgb24AsJpeg(img.Pixels, img.Width, img.Height, 92L);
                            if (newData != null) newFilter = "DCTDecode";
                        }
                        if (newData == null)
                        {
                            bool okFlate = !job.IsImageMask &&
                                           ((img.Components == 1 && (!job.HasCsVal || job.IsPlainDeviceGray)) ||
                                            (img.Components == 3 && job.HasCsVal && job.CompatibleCs3));
                            if (okFlate)
                            {
                                newData = PdfObjectWriter.CompressZlibStatic(img.Pixels);
                                newFilter = "FlateDecode";
                            }
                        }

                        if (newData != null)
                        {
                            var newDict = new PdfDict();
                            foreach (var k in job.OrigDict.Order)
                            {
                                if (k == "Filter" || k == "DecodeParms" || k == "Length") continue;
                                newDict.Set(k, job.OrigDict.Get(k));
                            }
                            if (!job.HasCsVal && img.Components == 1)
                                newDict.Set("ColorSpace", new PdfName("DeviceGray"));
                            newDict.Set("Width", new PdfNum(img.Width));
                            newDict.Set("Height", new PdfNum(img.Height));
                            newDict.Set("BitsPerComponent", new PdfNum(8));
                            newDict.Set("Filter", new PdfName(newFilter));
                            newDict.Set("Length", new PdfNum(newData.Length));
                            job.FullOverride = new PdfStream(newDict, newData);

                            // Also build a tiny <=360px JPEG copy strictly for Grid View thumbnails so multi-image pages render in ~15ms!
                            if (useJpeg && (img.Width > 400 || img.Height > 400))
                            {
                                int tw, th;
                                byte[] thData = EncodeRgb24AsJpeg(img.Pixels, img.Width, img.Height, 74L, 360, out tw, out th);
                                if (thData != null)
                                {
                                    var thDict = new PdfDict();
                                    foreach (var k in job.OrigDict.Order)
                                    {
                                        if (k == "Filter" || k == "DecodeParms" || k == "Length") continue;
                                        thDict.Set(k, job.OrigDict.Get(k));
                                    }
                                    thDict.Set("Width", new PdfNum(tw));
                                    thDict.Set("Height", new PdfNum(th));
                                    thDict.Set("BitsPerComponent", new PdfNum(8));
                                    thDict.Set("Filter", new PdfName("DCTDecode"));
                                    thDict.Set("Length", new PdfNum(thData.Length));
                                    job.ThumbOverride = new PdfStream(thDict, thData);
                                }
                            }
                        }
                    }
                }
                int cur = Interlocked.Increment(ref done);
                if (onProgress != null) onProgress(cur, total);
            });

            var overrides = new Dictionary<int, PdfStream>();
            var thumbOverrides = new Dictionary<int, PdfStream>();
            for (int i = 0; i < total; i++)
            {
                var job = jobs[i];
                if (job == null || job.FullOverride == null) continue;
                overrides[job.ObjId] = job.FullOverride;
                thumbOverrides[job.ObjId] = job.ThumbOverride ?? job.FullOverride;
            }
            if (overrides.Count == 0) return null;

            string ver = string.IsNullOrEmpty(reader.HeaderVersion) ? "1.4" : reader.HeaderVersion;
            byte[] fullPreview = null;
            using (var writer = new PdfObjectWriter(reader))
            {
                writer.StreamOverrides = overrides;
                var newRootRef = writer.CloneValue(rootRef) as PdfRef;
                if (newRootRef == null) return null;

                transcodedCount = overrides.Count;
                using (var ms = new MemoryStream())
                {
                    writer.WriteToStream(ms, newRootRef.ObjNum, ver);
                    fullPreview = ms.ToArray();
                }
            }

            bool anyThumbDownscaled = false;
            for (int i = 0; i < total; i++)
            {
                if (jobs[i] != null && jobs[i].ThumbOverride != null) { anyThumbDownscaled = true; break; }
            }
            if (anyThumbDownscaled)
            {
                using (var tWriter = new PdfObjectWriter(reader))
                {
                    tWriter.StreamOverrides = thumbOverrides;
                    var tRootRef = tWriter.CloneValue(rootRef) as PdfRef;
                    if (tRootRef != null)
                    {
                        using (var tms = new MemoryStream())
                        {
                            tWriter.WriteToStream(tms, tRootRef.ObjNum, ver);
                            thumbPreviewBytes = tms.ToArray();
                        }
                    }
                }
            }
            return fullPreview;
        }

        private static HashSet<int> CollectReachableObjectIds(PdfDocumentReader reader, PdfRef rootRef)
        {
            var visited = new HashSet<int>();
            var stack = new Stack<PdfVal>();
            stack.Push(rootRef);
            while (stack.Count > 0)
            {
                PdfVal cur = stack.Pop();
                if (cur is PdfRef)
                {
                    int id = ((PdfRef)cur).ObjNum;
                    if (id <= 0 || !visited.Add(id)) continue;
                    PdfVal resolved = null;
                    try { resolved = reader.GetObject(id); } catch { }
                    if (resolved != null) stack.Push(resolved);
                }
                else if (cur is PdfDict)
                {
                    var d = (PdfDict)cur;
                    foreach (var k in d.Order)
                    {
                        var cv = d.Get(k);
                        if (cv != null) stack.Push(cv);
                    }
                }
                else if (cur is PdfArray)
                {
                    var a = (PdfArray)cur;
                    for (int i = 0; i < a.Count; i++)
                    {
                        if (a[i] != null) stack.Push(a[i]);
                    }
                }
                else if (cur is PdfStream)
                {
                    var s = (PdfStream)cur;
                    if (s.Dict != null) stack.Push(s.Dict);
                }
            }
            return visited;
        }

        public static byte[] BuildSinglePageTiledPreview(string inputPath, int pageIndex, double tileHeightPts, out List<double[]> tileRanges)
        {
            byte[] inputBytes = File.ReadAllBytes(inputPath);
            return BuildSinglePageTiledPreview(inputBytes, pageIndex, tileHeightPts, out tileRanges);
        }

        public static byte[] BuildSinglePageTiledPreview(byte[] inputBytes, int pageIndex, double tileHeightPts, out List<double[]> tileRanges)
        {
            var reader = new PdfDocumentReader(inputBytes);
            var pages = reader.GetPages();
            if (pageIndex < 0 || pageIndex >= pages.Count)
                throw new ArgumentOutOfRangeException("pageIndex");

            var p = pages[pageIndex];
            double vw = p.VisualWidthPts;
            double vh = p.VisualHeightPts;
            if (double.IsNaN(tileHeightPts) || double.IsInfinity(tileHeightPts) || tileHeightPts < 200) tileHeightPts = 1200;
            if (tileHeightPts > 12000) tileHeightPts = 12000;

            tileRanges = new List<double[]>();
            double cur = 0;
            while (cur < vh - 0.5)
            {
                double next = Math.Min(vh, cur + tileHeightPts);
                if (vh - next < 20.0) next = vh;
                tileRanges.Add(new[] { cur, next });
                cur = next;
            }
            if (tileRanges.Count == 0)
                tileRanges.Add(new[] { 0.0, Math.Max(1.0, vh) });

            using (var writer = new PdfObjectWriter(reader))
            {
            int pagesRootId = writer.ReserveId();
            var outPageIds = new List<int>();

            bool canUseFormXObj;
            int formObjId = writer.TryCreatePageFormXObject(p, out canUseFormXObj);

            for (int i = 0; i < tileRanges.Count; i++)
            {
                double yTop = tileRanges[i][0];
                double yBot = tileRanges[i][1];
                double outW = vw;
                double outH = yBot - yTop;
                string matrixStr = ComputeSliceMatrix(p, 0.0, yBot);

                if (canUseFormXObj)
                {
                    var slicePage = new PdfDict();
                    slicePage.Set("Type", new PdfName("Page"));
                    slicePage.Set("Parent", new PdfRef(pagesRootId, 0));
                    var mbox = MakeRect(0, 0, outW, outH);
                    slicePage.Set("MediaBox", mbox);
                    slicePage.Set("CropBox", mbox);

                    var xobjMap = new PdfDict();
                    xobjMap.Set("P0", new PdfRef(formObjId, 0));
                    var resDict = new PdfDict();
                    resDict.Set("XObject", xobjMap);
                    slicePage.Set("Resources", resDict);

                    if (p.Dict.ContainsKey("Group"))
                        slicePage.Set("Group", writer.CloneValue(p.Dict.Get("Group")));

                    string cmd = string.Format(CultureInfo.InvariantCulture,
                        "q\n0 0 {0:0.####} {1:0.####} re W n\n{2} cm\n/P0 Do\nQ\n",
                        outW, outH, matrixStr);
                    byte[] cmdBytes = Encoding.ASCII.GetBytes(cmd);
                    var csDict = new PdfDict();
                    csDict.Set("Length", new PdfNum(cmdBytes.Length));
                    int csId = writer.AddObject(new PdfStream(csDict, cmdBytes));
                    slicePage.Set("Contents", new PdfRef(csId, 0));

                    outPageIds.Add(writer.AddObject(slicePage));
                }
                else
                {
                    outPageIds.Add(writer.AddFallbackClippedPage(p, pagesRootId, outW, outH, matrixStr));
                }
            }

            var pagesRoot = new PdfDict();
            pagesRoot.Set("Type", new PdfName("Pages"));
            var kids = new PdfArray();
            foreach (int pid in outPageIds) kids.Items.Add(new PdfRef(pid, 0));
            pagesRoot.Set("Kids", kids);
            pagesRoot.Set("Count", new PdfNum(outPageIds.Count));
            writer.SetObject(pagesRootId, pagesRoot);

            var catalog = new PdfDict();
            catalog.Set("Type", new PdfName("Catalog"));
            catalog.Set("Pages", new PdfRef(pagesRootId, 0));
            int catalogId = writer.AddObject(catalog);

            string outVersion = reader.HeaderVersion;
            if (string.CompareOrdinal(outVersion, "1.4") < 0) outVersion = "1.4";

            using (var ms = new MemoryStream())
            {
                writer.WriteToStream(ms, catalogId, outVersion);
                return ms.ToArray();
            }
            }
        }

        private static string ComputeSliceMatrix(PdfPageInfo p, double vx0, double vyBot)
        {
            if (p.Rotate == 0)
            {
                double ux0 = p.CropX0 + vx0;
                double uy0 = p.CropY1 - vyBot;
                return string.Format(CultureInfo.InvariantCulture,
                    "1 0 0 1 {0:0.####} {1:0.####}", -ux0, -uy0);
            }
            if (p.Rotate == 180)
            {
                double ux1 = p.CropX1 - vx0;
                double uy1 = p.CropY0 + vyBot;
                return string.Format(CultureInfo.InvariantCulture,
                    "-1 0 0 -1 {0:0.####} {1:0.####}", ux1, uy1);
            }
            if (p.Rotate == 90)
            {
                double uy0 = p.CropY0 + vx0;
                double ux1 = p.CropX0 + vyBot;
                return string.Format(CultureInfo.InvariantCulture,
                    "0 -1 1 0 {0:0.####} {1:0.####}", -uy0, ux1);
            }
            double uy1r = p.CropY1 - vx0;
            double ux0r = p.CropX1 - vyBot;
            return string.Format(CultureInfo.InvariantCulture,
                "0 1 -1 0 {0:0.####} {1:0.####}", uy1r, -ux0r);
        }

        public static int Split(string inputPath, string outputPath, Dictionary<int, List<double>> pageBreaksPts, Action<int, int> onProgress)
        {
            var specs = new Dictionary<int, PageSplitSpec>();
            if (pageBreaksPts != null)
            {
                foreach (var kv in pageBreaksPts)
                    specs[kv.Key] = new PageSplitSpec { Cuts = kv.Value ?? new List<double>() };
            }
            return Split(inputPath, outputPath, specs, onProgress);
        }

        public static int Split(string inputPath, string outputPath, Dictionary<int, PageSplitSpec> pageSpecs, Action<int, int> onProgress)
        {
            return Split(inputPath, outputPath, pageSpecs, null, onProgress);
        }

        public static int Split(string inputPath, string outputPath, Dictionary<int, PageSplitSpec> pageSpecs, List<PageSliceKey> customOrder, Action<int, int> onProgress)
        {
            byte[] inputBytes = File.ReadAllBytes(inputPath);
            var reader = new PdfDocumentReader(inputBytes);
            if (reader.IsEncrypted)
                throw new InvalidOperationException("Ye PDF password/encrypted hai. Pehle unencrypted PDF use karein.");

            var pages = reader.GetPages();
            if (pages.Count == 0)
                throw new InvalidOperationException("PDF me koi page nahi mila.");

            using (var writer = new PdfObjectWriter(reader))
            {
            int pagesRootId = writer.ReserveId();
            var outPageIds = new List<int>();
            // Map (pageIndex, sliceIndex) -> emitted object id so customOrder can reorder 100% losslessly!
            var emittedByKey = new Dictionary<long, int>();

            for (int pno = 0; pno < pages.Count; pno++)
            {
                var p = pages[pno];
                PageSplitSpec spec = null;
                if (pageSpecs != null) pageSpecs.TryGetValue(pno, out spec);

                double vh = p.VisualHeightPts;
                double vw = p.VisualWidthPts;
                var cleanCuts = new List<double>();
                var sliceRots = new List<int>();
                var sliceDels = new List<bool>();

                if (spec != null && spec.Cuts != null && spec.Cuts.Count > 0)
                {
                    var indexed = new List<double>(spec.Cuts);
                    bool alreadySorted = true;
                    for (int i = 1; i < indexed.Count; i++)
                    {
                        if (indexed[i] < indexed[i - 1]) { alreadySorted = false; break; }
                    }
                    if (!alreadySorted) indexed.Sort();

                    for (int i = 0; i < indexed.Count; i++)
                    {
                        double y = indexed[i];
                        if (y > 0.5 && y < vh - 0.5)
                        {
                            if (cleanCuts.Count == 0 || y - cleanCuts[cleanCuts.Count - 1] >= 0.5)
                                cleanCuts.Add(y);
                        }
                    }
                }

                int sliceCount = cleanCuts.Count + 1;
                var sliceCrops = new List<CropInsets>();
                for (int s = 0; s < sliceCount; s++)
                {
                    int r = (spec != null && spec.SliceRotations != null && s < spec.SliceRotations.Count)
                        ? NormalizeExtraRot(spec.SliceRotations[s]) : 0;
                    bool del = (spec != null && spec.SliceDeleted != null && s < spec.SliceDeleted.Count)
                        ? spec.SliceDeleted[s] : false;
                    CropInsets cr = (spec != null && spec.SliceCrops != null && s < spec.SliceCrops.Count)
                        ? spec.SliceCrops[s] : new CropInsets();
                    sliceRots.Add(r);
                    sliceDels.Add(del);
                    sliceCrops.Add(cr);
                }

                if (cleanCuts.Count == 0 && sliceCrops[0].IsZero)
                {
                    if (!sliceDels[0])
                    {
                        int pid = writer.AddUncutPage(p, pagesRootId, sliceRots[0]);
                        outPageIds.Add(pid);
                        emittedByKey[((long)pno << 32) | 0u] = pid;
                    }
                }
                else
                {
                    bool anyKept = false;
                    for (int s = 0; s < sliceCount; s++) { if (!sliceDels[s]) { anyKept = true; break; } }

                    if (anyKept)
                    {
                        var boundaries = new List<double>();
                        boundaries.Add(0.0);
                        boundaries.AddRange(cleanCuts);
                        boundaries.Add(vh);

                        bool canUseFormXObj;
                        int formObjId = writer.TryCreatePageFormXObject(p, out canUseFormXObj);

                        for (int i = 0; i < boundaries.Count - 1; i++)
                        {
                            if (sliceDels[i]) continue;

                            double yTop = boundaries[i];
                            double yBot = boundaries[i + 1];
                            if (yBot - yTop < 0.5) continue;

                            CropInsets cr = sliceCrops[i];
                            double maxL = Math.Max(0, vw - 10.0);
                            double inL = Math.Max(0, Math.Min(maxL, cr.Left));
                            double inR = Math.Max(0, Math.Min(Math.Max(0, vw - inL - 10.0), cr.Right));
                            double sH = yBot - yTop;
                            double inT = Math.Max(0, Math.Min(Math.Max(0, sH - 10.0), cr.Top));
                            double inB = Math.Max(0, Math.Min(Math.Max(0, sH - inT - 10.0), cr.Bottom));

                            double vx0 = inL;
                            double vyTop = yTop + inT;
                            double vyBot = yBot - inB;
                            double outW = vw - inL - inR;
                            double outH = vyBot - vyTop;
                            if (outW < 1.0 || outH < 1.0) continue;

                            int extraRot = sliceRots[i];
                            string matrixStr = ComputeSliceMatrix(p, vx0, vyBot);

                            int emittedId;
                            if (canUseFormXObj)
                            {
                                var slicePage = new PdfDict();
                                slicePage.Set("Type", new PdfName("Page"));
                                slicePage.Set("Parent", new PdfRef(pagesRootId, 0));
                                var mbox = MakeRect(0, 0, outW, outH);
                                slicePage.Set("MediaBox", mbox);
                                slicePage.Set("CropBox", mbox);
                                if (extraRot != 0) slicePage.Set("Rotate", new PdfNum(extraRot));

                                var xobjMap = new PdfDict();
                                xobjMap.Set("P0", new PdfRef(formObjId, 0));
                                var resDict = new PdfDict();
                                resDict.Set("XObject", xobjMap);
                                slicePage.Set("Resources", resDict);

                                if (p.Dict.ContainsKey("Group"))
                                    slicePage.Set("Group", writer.CloneValue(p.Dict.Get("Group")));

                                string cmd = string.Format(CultureInfo.InvariantCulture,
                                    "q\n0 0 {0:0.####} {1:0.####} re W n\n{2} cm\n/P0 Do\nQ\n",
                                    outW, outH, matrixStr);
                                byte[] cmdBytes = Encoding.ASCII.GetBytes(cmd);
                                var csDict = new PdfDict();
                                csDict.Set("Length", new PdfNum(cmdBytes.Length));
                                int csId = writer.AddObject(new PdfStream(csDict, cmdBytes));
                                slicePage.Set("Contents", new PdfRef(csId, 0));

                                emittedId = writer.AddObject(slicePage);
                            }
                            else
                            {
                                emittedId = writer.AddFallbackClippedPage(p, pagesRootId, outW, outH, matrixStr, extraRot);
                            }
                            outPageIds.Add(emittedId);
                            emittedByKey[((long)pno << 32) | (uint)i] = emittedId;
                        }
                    }
                }

                if (onProgress != null) onProgress(pno + 1, pages.Count);
            }

            // Apply custom Grid View drag-and-drop page order if provided!
            if (customOrder != null && customOrder.Count > 0)
            {
                var reordered = new List<int>(outPageIds.Count);
                var used = new HashSet<int>();
                foreach (var key in customOrder)
                {
                    long k = ((long)key.PageIndex << 32) | (uint)key.SliceIndex;
                    int oid;
                    if (emittedByKey.TryGetValue(k, out oid) && used.Add(oid))
                        reordered.Add(oid);
                }
                // Append any newly added slice not yet in customOrder
                foreach (int oid in outPageIds)
                {
                    if (used.Add(oid)) reordered.Add(oid);
                }
                outPageIds = reordered;
            }

            if (outPageIds.Count == 0)
                throw new InvalidOperationException("Saare pages/sections delete ho chuke hain! Output ke liye kam se kam 1 section rakhna zaroori hai.");

            // Build Pages root
            var pagesRoot = new PdfDict();
            pagesRoot.Set("Type", new PdfName("Pages"));
            var kids = new PdfArray();
            foreach (int pid in outPageIds) kids.Items.Add(new PdfRef(pid, 0));
            pagesRoot.Set("Kids", kids);
            pagesRoot.Set("Count", new PdfNum(outPageIds.Count));
            writer.SetObject(pagesRootId, pagesRoot);

            // Build Catalog
            var catalog = new PdfDict();
            catalog.Set("Type", new PdfName("Catalog"));
            catalog.Set("Pages", new PdfRef(pagesRootId, 0));
            int catalogId = writer.AddObject(catalog);

            string outVersion = reader.HeaderVersion;
            if (string.CompareOrdinal(outVersion, "1.4") < 0) outVersion = "1.4";

            // Write atomically via temp file
            string dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            string tmpPath = outputPath + ".tmp";
            try
            {
                writer.WriteToFile(tmpPath, catalogId, outVersion);
                if (File.Exists(outputPath))
                {
                    try
                    {
                        File.Replace(tmpPath, outputPath, null, true);
                    }
                    catch
                    {
                        File.Delete(outputPath);
                        File.Move(tmpPath, outputPath);
                    }
                }
                else
                {
                    File.Move(tmpPath, outputPath);
                }
            }
            catch
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                throw;
            }

            return outPageIds.Count;
            }
        }

        public static bool TryInspectJpeg(byte[] data, out int width, out int height, out int components, out bool isProgressive)
        {
            width = 0;
            height = 0;
            components = 0;
            isProgressive = false;
            if (data == null || data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) return false;

            int pos = 2;
            while (pos + 3 < data.Length)
            {
                if (data[pos] != 0xFF)
                {
                    pos++;
                    continue;
                }
                while (pos < data.Length && data[pos] == 0xFF) pos++;
                if (pos >= data.Length) break;
                byte marker = data[pos++];
                if (marker == 0xD9 || marker == 0xDA) break; // EOI or SOS
                if (marker == 0x00 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) continue;
                if (pos + 1 >= data.Length) break;
                int segLen = (data[pos] << 8) | data[pos + 1];
                if (segLen < 2 || pos + segLen > data.Length) break;

                // SOF0 (Baseline), SOF1 (Extended), SOF2 (Progressive)
                if (marker == 0xC0 || marker == 0xC1 || marker == 0xC2)
                {
                    if (segLen >= 8)
                    {
                        isProgressive = (marker == 0xC2);
                        height = (data[pos + 3] << 8) | data[pos + 4];
                        width = (data[pos + 5] << 8) | data[pos + 6];
                        components = data[pos + 7];
                        return width > 0 && height > 0 && (components == 1 || components == 3 || components == 4);
                    }
                }
                pos += segLen;
            }
            return false;
        }

        private static int ReadRawRgb24Flate(byte[] imgBytes, int exifRotate, bool exifFlipped, out int outW, out int outH, out byte[] zlibData)
        {
            using (var ms = new MemoryStream(imgBytes))
            using (var srcImg = Image.FromStream(ms, false, true))
            {
                RotateFlipType rf = RotateFlipType.RotateNoneFlipNone;
                if (exifFlipped || exifRotate != 0)
                {
                    // If we bake EXIF here, caller sets BaseRotate=0
                    if (exifFlipped)
                    {
                        switch (exifRotate)
                        {
                            case 90: rf = RotateFlipType.Rotate90FlipX; break;
                            case 180: rf = RotateFlipType.Rotate180FlipX; break;
                            case 270: rf = RotateFlipType.Rotate270FlipX; break;
                            default: rf = RotateFlipType.RotateNoneFlipX; break;
                        }
                    }
                    else
                    {
                        switch (exifRotate)
                        {
                            case 90: rf = RotateFlipType.Rotate90FlipNone; break;
                            case 180: rf = RotateFlipType.Rotate180FlipNone; break;
                            case 270: rf = RotateFlipType.Rotate270FlipNone; break;
                        }
                    }
                }

                // Cap absurdly huge decoded PNGs to keep memory & speed awesome while staying razor sharp (~300 DPI A4)
                int srcW = srcImg.Width;
                int srcH = srcImg.Height;
                double scale = 1.0;
                const int MAX_DIM = 3600;
                if (srcW > MAX_DIM || srcH > MAX_DIM)
                    scale = Math.Min((double)MAX_DIM / srcW, (double)MAX_DIM / srcH);
                int targetW = Math.Max(1, (int)Math.Round(srcW * scale));
                int targetH = Math.Max(1, (int)Math.Round(srcH * scale));

                using (var bmp = new Bitmap(targetW, targetH, PixelFormat.Format24bppRgb))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.Clear(Color.White);
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.DrawImage(srcImg, 0, 0, targetW, targetH);
                    }
                    if (rf != RotateFlipType.RotateNoneFlipNone)
                        bmp.RotateFlip(rf);

                    outW = bmp.Width;
                    outH = bmp.Height;

                    var bd = bmp.LockBits(new Rectangle(0, 0, outW, outH), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                    byte[] rgb = new byte[outW * outH * 3];
                    try
                    {
                        byte[] rowBuf = new byte[Math.Abs(bd.Stride)];
                        int dst = 0;
                        for (int y = 0; y < outH; y++)
                        {
                            IntPtr rowPtr = new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride);
                            Marshal.Copy(rowPtr, rowBuf, 0, rowBuf.Length);
                            int src = 0;
                            for (int x = 0; x < outW; x++)
                            {
                                // GDI+ 24bppRgb is actually BGR order in memory
                                rgb[dst++] = rowBuf[src + 2];
                                rgb[dst++] = rowBuf[src + 1];
                                rgb[dst++] = rowBuf[src];
                                src += 3;
                            }
                        }
                    }
                    finally
                    {
                        bmp.UnlockBits(bd);
                    }

                    zlibData = PdfObjectWriter.CompressZlibStatic(rgb);
                    return 3;
                }
            }
        }

        public static PdfSizeAnalysis AnalyzeMultiSourceSize(
            Dictionary<int, MultiSourceDocInput> sources,
            List<MultiSourcePageSpec> pages)
        {
            var res = new PdfSizeAnalysis();
            if (sources == null || pages == null || pages.Count == 0) return res;

            long totalOrig = 0;
            var countedDocs = new HashSet<int>();
            var hashSeen = new HashSet<string>(StringComparer.Ordinal);
            long dupSaved = 0;
            long flateSaved = 0;
            long metaSaved = 0;
            long totalJpegBytes = 0;
            var sampleJpegs = new List<byte[]>();

            using (var sha = SHA256.Create())
            {
                foreach (var src in sources.Values)
                {
                    if (src == null || src.Bytes == null || !countedDocs.Add(src.DocId)) continue;
                    totalOrig += src.Bytes.Length;

                    if (src.IsImage)
                    {
                        res.ImageCount++;
                        if (src.IsJpeg)
                        {
                            res.JpegCount++;
                            totalJpegBytes += src.Bytes.Length;
                            if (src.Bytes.Length > 20 * 1024) sampleJpegs.Add(src.Bytes);
                        }
                        continue;
                    }

                    try
                    {
                        var reader = new PdfDocumentReader(src.Bytes);
                        if (reader.IsEncrypted) continue;
                        var rPages = reader.GetPages();
                        var visited = new HashSet<int>();
                        long reachableBytes = 0;

                        Action<PdfVal> walk = null;
                        walk = val =>
                        {
                            if (val == null) return;
                            if (val is PdfRef)
                            {
                                int oid = ((PdfRef)val).ObjNum;
                                if (!visited.Add(oid)) return;
                                walk(reader.GetObject(oid));
                            }
                            else if (val is PdfDict)
                            {
                                var d = (PdfDict)val;
                                var typeName = d.Get("Type") as PdfName;
                                if (typeName != null && (typeName.Name == "Metadata" || typeName.Name == "Thumb"))
                                    return;
                                foreach (var k in d.Order)
                                {
                                    if (k == "Metadata" || k == "Thumb") continue;
                                    walk(d.Get(k));
                                }
                            }
                            else if (val is PdfArray)
                            {
                                foreach (var it in ((PdfArray)val).Items) walk(it);
                            }
                            else if (val is PdfStream)
                            {
                                var stm = (PdfStream)val;
                                var typeName = stm.Dict.Get("Type") as PdfName;
                                if (typeName != null && typeName.Name == "Metadata")
                                {
                                    metaSaved += stm.RawData.Length;
                                    return;
                                }
                                reachableBytes += stm.RawData.Length + 64;
                                // CRITICAL: Always recurse into Form XObject / Stream dictionaries so nested /Resources -> /XObject -> /Images are counted!
                                var sub = stm.Dict.Get("Subtype") as PdfName;
                                if (sub != null && sub.Name == "Form")
                                {
                                    if (stm.Dict.ContainsKey("Resources")) walk(stm.Dict.Get("Resources"));
                                }
                                else if (stm.Dict.ContainsKey("SMask"))
                                {
                                    walk(stm.Dict.Get("SMask"));
                                }
                                if (stm.RawData.Length >= 512)
                                {
                                    byte[] h = sha.ComputeHash(stm.RawData);
                                    string hk = Convert.ToBase64String(h);
                                    if (!hashSeen.Add(hk))
                                    {
                                        dupSaved += stm.RawData.Length;
                                        res.DuplicateStreams++;
                                        return;
                                    }
                                }
                                var flt = reader.Resolve(stm.Dict.Get("Filter")) as PdfName;
                                if (sub != null && sub.Name == "Image")
                                {
                                    res.ImageCount++;
                                    string fltName = flt != null ? flt.Name : "";
                                    if (fltName == "" && reader.Resolve(stm.Dict.Get("Filter")) is PdfArray)
                                    {
                                        var fa = (PdfArray)reader.Resolve(stm.Dict.Get("Filter"));
                                        if (fa.Count == 1 && reader.Resolve(fa[0]) is PdfName)
                                            fltName = ((PdfName)reader.Resolve(fa[0])).Name;
                                    }
                                    if (fltName == "DCTDecode")
                                    {
                                        res.JpegCount++;
                                        totalJpegBytes += stm.RawData.Length;
                                        if (stm.RawData.Length > 20 * 1024 && !IsCmykOrMaskedImage(stm.Dict, reader))
                                            sampleJpegs.Add(stm.RawData);
                                    }
                                    else if (fltName == "JPXDecode")
                                    {
                                        res.JpxCount++;
                                    }
                                    else if (fltName == "FlateDecode" && stm.RawData.Length > 16 * 1024)
                                    {
                                        res.FlateImageCount++;
                                    }
                                }
                                // Check uncompressed stream savings (lossless Flate)
                                if (flt == null && stm.RawData.Length > 256 && stm.RawData.Length < 8 * 1024 * 1024)
                                {
                                    res.UncompressedStreams++;
                                    byte[] z = PdfObjectWriter.CompressZlibStatic(stm.RawData);
                                    if (z.Length + 24 < stm.RawData.Length)
                                        flateSaved += (stm.RawData.Length - (z.Length + 24));
                                }
                            }
                        };

                        foreach (var pg in rPages)
                        {
                            if (pg.InheritedResources != null) walk(pg.InheritedResources);
                            if (pg.Dict.ContainsKey("Contents")) walk(pg.Dict.Get("Contents"));
                            if (pg.Dict.ContainsKey("Group")) walk(pg.Dict.Get("Group"));
                            if (GetPageContentStreamBytes(reader, pg) >= 32 * 1024)
                                res.BloatedVectorPages++;
                        }

                        // Include orphan / incremental-save garbage delta
                        long estClean = reachableBytes + Math.Max(4096, rPages.Count * 512L) + 1024;
                        if (estClean < src.Bytes.Length)
                            metaSaved += Math.Max(0, (src.Bytes.Length - estClean) - dupSaved - flateSaved);
                    }
                    catch { }
                }
            }

            long losslessSave = Math.Max(0, dupSaved + flateSaved + metaSaved);
            // Safety net: if the page walk didn't discover any images on a large PDF, never report a bogus tiny kb size!
            if (res.ImageCount == 0 && totalOrig > 256 * 1024 && losslessSave > totalOrig * 0.85)
                losslessSave = 0;
            res.OriginalBytes = Math.Max(1, totalOrig);
            res.LosslessMinBytes = Math.Max(1024, totalOrig - losslessSave);
            res.CanCompressLossy = (res.OriginalBytes > 16 * 1024 && pages.Count > 0);

            // Adaptive target-band estimates matching the 4 lossy presets (handles DCT + JPX + Flate + bloated vectors + re-compressed PDFs!):
            // Low: ~18% (10-25%), Balanced: ~40% (30-50%), Medium: ~60% (50-70%), High: ~80% (75-85%).
            long refBase = res.LosslessMinBytes;
            if (res.CanCompressLossy)
            {
                res.LightBytes = Math.Max(1024, (long)Math.Round(refBase * 0.82));
                res.BalancedBytes = Math.Max(1024, (long)Math.Round(refBase * 0.60));
                res.MediumBytes = Math.Max(1024, (long)Math.Round(refBase * 0.40));
                res.SmallestBytes = Math.Max(1024, (long)Math.Round(refBase * 0.20));
            }
            else
            {
                res.LightBytes = res.LosslessMinBytes;
                res.BalancedBytes = res.LosslessMinBytes;
                res.MediumBytes = res.LosslessMinBytes;
                res.SmallestBytes = res.LosslessMinBytes;
            }

            return res;
        }

        private static long GetPageContentStreamBytes(PdfDocumentReader reader, PdfPageInfo pg)
        {
            if (reader == null || pg == null || !pg.Dict.ContainsKey("Contents")) return 0;
            PdfVal cv = reader.Resolve(pg.Dict.Get("Contents"));
            if (cv is PdfStream) return ((PdfStream)cv).RawData.Length;
            if (cv is PdfArray)
            {
                long sum = 0;
                var arr = (PdfArray)cv;
                for (int i = 0; i < arr.Count; i++)
                {
                    var s = reader.Resolve(arr[i]) as PdfStream;
                    if (s != null) sum += s.RawData.Length;
                }
                return sum;
            }
            return 0;
        }

        private static string GetSingleFilterName(PdfDocumentReader reader, PdfDict d)
        {
            if (d == null) return "";
            PdfVal flt = reader != null ? reader.Resolve(d.Get("Filter")) : d.Get("Filter");
            if (flt is PdfName) return ((PdfName)flt).Name;
            if (flt is PdfArray)
            {
                var fa = (PdfArray)flt;
                if (fa.Count == 1)
                {
                    var fn = (reader != null ? reader.Resolve(fa[0]) : fa[0]) as PdfName;
                    return fn != null ? fn.Name : "";
                }
            }
            return "";
        }

        private static bool IsSafeOpaqueCompressibleImage(PdfDict d, PdfDocumentReader reader, string fltName)
        {
            if (d == null) return false;
            if (d.ContainsKey("SMask") || d.ContainsKey("Mask") || d.ContainsKey("Decode")) return false;
            if (IsCmykOrMaskedImage(d, reader)) return false;
            var cs = reader != null ? reader.Resolve(d.Get("ColorSpace")) : d.Get("ColorSpace");
            if (cs is PdfArray) return false; // Never lossy-compress /Indexed or /ICCBased palette arrays!
            if (fltName == "DCTDecode") return true;
            if (fltName == "JPXDecode" || fltName == "FlateDecode")
            {
                var csName = cs as PdfName;
                if (csName == null) return false;
                if (csName.Name != "DeviceRGB" && csName.Name != "DeviceGray") return false;
                var bpc = (reader != null ? reader.Resolve(d.Get("BitsPerComponent")) : d.Get("BitsPerComponent")) as PdfNum;
                if (bpc != null && (int)Math.Round(bpc.Value) != 8) return false;
                return true;
            }
            return false;
        }

        private static byte[] DecodeImageStreamToInterimJpeg(PdfStream src, PdfDocumentReader reader, string fltName)
        {
            if (fltName == "JPXDecode")
            {
                FastJpxDecoder.DecodedImage img;
                if (!FastJpxDecoder.TryDecode(src.RawData, out img)) return null;
                if (img.Components == 3)
                    return EncodeRgb24AsJpeg(img.Pixels, img.Width, img.Height, 92L);
                if (img.Components == 1)
                    return EncodeGray8AsJpeg(img.Pixels, img.Width, img.Height, 92L);
                return null;
            }
            if (fltName == "FlateDecode")
            {
                var wVal = (reader != null ? reader.Resolve(src.Dict.Get("Width")) : src.Dict.Get("Width")) as PdfNum;
                var hVal = (reader != null ? reader.Resolve(src.Dict.Get("Height")) : src.Dict.Get("Height")) as PdfNum;
                var csName = (reader != null ? reader.Resolve(src.Dict.Get("ColorSpace")) : src.Dict.Get("ColorSpace")) as PdfName;
                if (wVal == null || hVal == null || csName == null) return null;
                int w = (int)Math.Round(wVal.Value);
                int h = (int)Math.Round(hVal.Value);
                if (w <= 0 || h <= 0 || (long)w * h > 32L * 1024L * 1024L) return null;
                byte[] raw;
                try { raw = reader.DecodeStream(src); } catch { return null; }
                if (csName.Name == "DeviceRGB" && raw.Length >= w * h * 3)
                    return EncodeRgb24AsJpeg(raw, w, h, 92L);
                if (csName.Name == "DeviceGray" && raw.Length >= w * h)
                    return EncodeGray8AsJpeg(raw, w, h, 92L);
            }
            return null;
        }

        private static byte[] EncodeGray8AsJpeg(byte[] gray, int w, int h, long quality)
        {
            var codec = GetJpegCodec();
            if (codec == null) return null;
            using (var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb))
            {
                var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
                try
                {
                    int rowBytes = w * 3;
                    int stride = bd.Stride;
                    byte[] row = new byte[rowBytes];
                    for (int y = 0; y < h; y++)
                    {
                        int sp = y * w;
                        for (int x = 0; x < w; x++)
                        {
                            byte v = gray[sp + x];
                            int dp = x * 3;
                            row[dp] = v; row[dp + 1] = v; row[dp + 2] = v;
                        }
                        Marshal.Copy(row, 0, new IntPtr(bd.Scan0.ToInt64() + (long)y * stride), rowBytes);
                    }
                }
                finally { bmp.UnlockBits(bd); }
                using (var ep = new EncoderParameters(1))
                using (var ms = new MemoryStream())
                {
                    ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                    bmp.Save(ms, codec, ep);
                    return ms.ToArray();
                }
            }
        }

        private static bool IsCmykOrMaskedImage(PdfDict d, PdfDocumentReader reader)
        {
            var im = reader.Resolve(d.Get("ImageMask")) as PdfBool;
            if (im != null && im.Value) return true;
            var cs = reader.Resolve(d.Get("ColorSpace"));
            if (cs is PdfName && ((PdfName)cs).Name == "DeviceCMYK") return true;
            if (d.ContainsKey("Decode")) return true;
            return false;
        }

        private static long EstimateReencodeJpegSize(byte[] raw, PdfCompressPreset preset)
        {
            byte[] enc = ReencodeJpegForPreset(raw, preset);
            return enc != null && enc.Length < raw.Length ? enc.Length : raw.Length;
        }

        internal static byte[] ReencodeJpegForPreset(byte[] raw, PdfCompressPreset preset)
        {
            if (preset != PdfCompressPreset.Light && preset != PdfCompressPreset.Balanced && preset != PdfCompressPreset.Medium && preset != PdfCompressPreset.Smallest)
                return null;
            int outW, outH;
            return ReencodeJpegForPreset(raw, preset, out outW, out outH);
        }

        internal static byte[] ReencodeJpegForPreset(byte[] raw, PdfCompressPreset preset, out int outW, out int outH)
        {
            long quality = preset == PdfCompressPreset.Light ? 82L
                : (preset == PdfCompressPreset.Balanced ? 68L
                : (preset == PdfCompressPreset.Medium ? 54L : 40L));
            int maxDim = preset == PdfCompressPreset.Light ? 0
                : (preset == PdfCompressPreset.Balanced ? 1400
                : (preset == PdfCompressPreset.Medium ? 1100 : 880));
            return ReencodeJpegCustom(raw, quality, maxDim, out outW, out outH);
        }

        internal static byte[] ReencodeJpegCustom(byte[] raw, long quality, int maxDim, out int outW, out int outH)
        {
            return ReencodeJpegCustomWithLimit(raw, quality, maxDim, raw != null ? Math.Max(1, raw.Length - 64) : 1, out outW, out outH);
        }

        internal static byte[] ReencodeJpegCustomWithLimit(byte[] raw, long quality, int maxDim, int maxAllowedBytes, out int outW, out int outH)
        {
            outW = 0; outH = 0;
            quality = Math.Max(14L, Math.Min(95L, quality));
            try
            {
                using (var ms = new MemoryStream(raw))
                using (var srcImg = Image.FromStream(ms, false, false))
                {
                    int nw = srcImg.Width;
                    int nh = srcImg.Height;
                    if (maxDim > 0 && (nw > maxDim || nh > maxDim))
                    {
                        double s = Math.Min(maxDim / (double)nw, maxDim / (double)nh);
                        nw = Math.Max(1, (int)Math.Round(nw * s));
                        nh = Math.Max(1, (int)Math.Round(nh * s));
                    }
                    outW = nw;
                    outH = nh;
                    using (var dst = new Bitmap(nw, nh, PixelFormat.Format24bppRgb))
                    {
                        using (var g = Graphics.FromImage(dst))
                        {
                            g.Clear(Color.White);
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            g.DrawImage(srcImg, 0, 0, nw, nh);
                        }
                        var jpgEnc = GetJpegCodec();
                        using (var outMs = new MemoryStream())
                        {
                            if (jpgEnc != null)
                            {
                                using (var ep = new EncoderParameters(1))
                                {
                                    ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                                    dst.Save(outMs, jpgEnc, ep);
                                }
                            }
                            else
                            {
                                dst.Save(outMs, ImageFormat.Jpeg);
                            }
                            byte[] result = outMs.ToArray();
                            return (maxAllowedBytes <= 0 || result.Length < maxAllowedBytes) ? result : null;
                        }
                    }
                }
            }
            catch { return null; }
        }

        private sealed class LadderRung
        {
            public long ImgQ;
            public int ImgMaxDim;
            public int VecMode; // 0=keep vectors, 1=rasterize >=32KB, 2=rasterize >=4KB
            public int VecW;
            public long VecQ;
        }

        private static readonly LadderRung[] AdaptiveLadder = new LadderRung[]
        {
            new LadderRung { ImgQ = 90, ImgMaxDim = 0,    VecMode = 0, VecW = 0,    VecQ = 0 },
            new LadderRung { ImgQ = 84, ImgMaxDim = 0,    VecMode = 0, VecW = 0,    VecQ = 0 },
            new LadderRung { ImgQ = 78, ImgMaxDim = 1500, VecMode = 0, VecW = 0,    VecQ = 0 },
            new LadderRung { ImgQ = 72, ImgMaxDim = 1360, VecMode = 0, VecW = 0,    VecQ = 0 },
            new LadderRung { ImgQ = 64, ImgMaxDim = 1220, VecMode = 0, VecW = 0,    VecQ = 0 },
            new LadderRung { ImgQ = 60, ImgMaxDim = 1160, VecMode = 1, VecW = 1220, VecQ = 68 },
            new LadderRung { ImgQ = 56, ImgMaxDim = 1100, VecMode = 1, VecW = 1120, VecQ = 62 },
            new LadderRung { ImgQ = 52, ImgMaxDim = 1040, VecMode = 1, VecW = 1020, VecQ = 56 },
            new LadderRung { ImgQ = 48, ImgMaxDim = 980,  VecMode = 1, VecW = 940,  VecQ = 50 },
            new LadderRung { ImgQ = 42, ImgMaxDim = 920,  VecMode = 1, VecW = 860,  VecQ = 44 },
            new LadderRung { ImgQ = 36, ImgMaxDim = 840,  VecMode = 1, VecW = 790,  VecQ = 38 },
            new LadderRung { ImgQ = 31, ImgMaxDim = 770,  VecMode = 1, VecW = 720,  VecQ = 32 },
            new LadderRung { ImgQ = 26, ImgMaxDim = 700,  VecMode = 1, VecW = 650,  VecQ = 26 },
            new LadderRung { ImgQ = 21, ImgMaxDim = 640,  VecMode = 1, VecW = 590,  VecQ = 21 },
            new LadderRung { ImgQ = 19, ImgMaxDim = 600,  VecMode = 2, VecW = 560,  VecQ = 19 },
            new LadderRung { ImgQ = 17, ImgMaxDim = 550,  VecMode = 2, VecW = 520,  VecQ = 17 },
            new LadderRung { ImgQ = 15, ImgMaxDim = 500,  VecMode = 2, VecW = 480,  VecQ = 15 }
        };

        private static long SumSourceDocBytes(Dictionary<int, MultiSourceDocInput> sources)
        {
            long sum = 0;
            var seen = new HashSet<int>();
            foreach (var sd in sources.Values)
            {
                if (sd != null && sd.Bytes != null && seen.Add(sd.DocId))
                    sum += sd.Bytes.Length;
            }
            return Math.Max(1, sum);
        }

        private static bool PresetHasBand(PdfCompressPreset preset, out int minPct, out int maxPct, out int startIdx)
        {
            switch (preset)
            {
                case PdfCompressPreset.Light:    minPct = 10; maxPct = 25; startIdx = 1;  return true;
                case PdfCompressPreset.Balanced: minPct = 30; maxPct = 50; startIdx = 6;  return true;
                case PdfCompressPreset.Medium:   minPct = 50; maxPct = 70; startIdx = 8;  return true;
                case PdfCompressPreset.Smallest: minPct = 75; maxPct = 85; startIdx = 11; return true;
                default:                         minPct = 0;  maxPct = 0;  startIdx = 0;  return false;
            }
        }

        public static int BuildMultiSourcePdfAdaptivePreset(
            Dictionary<int, MultiSourceDocInput> sources,
            List<MultiSourcePageSpec> pages,
            List<PageSliceKey> customOrder,
            string outputPath,
            PdfCompressPreset preset,
            Func<int, int, int, long, byte[]> pageRasterizer,
            Action<int, int> onProgress,
            out int achievedQuality,
            out int achievedMaxDim,
            out int achievedVecMode)
        {
            achievedQuality = 100;
            achievedMaxDim = 0;
            achievedVecMode = 0;

            int minPct, maxPct, startIdx;
            if (!PresetHasBand(preset, out minPct, out maxPct, out startIdx))
                return BuildMultiSourcePdfInternal(sources, pages, customOrder, outputPath, onProgress, preset, null);

            long origBytes = SumSourceDocBytes(sources);
            long maxAllowed = (long)Math.Round(origBytes * (1.0 - minPct / 100.0)); // Must shrink at least minPct!
            long minDesired = (long)Math.Round(origBytes * (1.0 - maxPct / 100.0)); // Prefer not crushing below maxPct!
            double midTarget = origBytes * (1.0 - (minPct + maxPct) * 0.5 / 100.0);

            var imgCache = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var rasCache = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            string tmpPath = outputPath + ".cmptmp";
            string bestPath = outputPath + ".cmpbest";
            double bestScore = double.MaxValue;
            long bestSize = long.MaxValue;
            int bestPages = 0;

            try
            {
                int idx = startIdx;
                var tried = new HashSet<int>();
                for (int step = 0; step < 8 && idx >= 0 && idx < AdaptiveLadder.Length; step++)
                {
                    if (!tried.Add(idx)) break;
                    var rung = AdaptiveLadder[idx];
                    var opts = new PdfCompressCustomOptions
                    {
                        JpegQuality = rung.ImgQ,
                        MaxImageDim = rung.ImgMaxDim,
                        VectorRasterMode = rung.VecMode,
                        VectorWidthPx = rung.VecW,
                        VectorJpegQuality = rung.VecQ,
                        PageRasterizer = pageRasterizer,
                        DecodedImageCache = imgCache,
                        RasterPageCache = rasCache
                    };
                    int pgCnt = BuildMultiSourcePdfInternal(sources, pages, customOrder, tmpPath, onProgress, preset, opts);
                    long sz = new FileInfo(tmpPath).Length;

                    bool inBand = (sz <= maxAllowed && sz >= minDesired);
                    double score = inBand
                        ? Math.Abs(sz - midTarget)
                        : (sz > maxAllowed ? (1e12 + (sz - maxAllowed)) : (5e11 + (minDesired - sz)));

                    if (sz < origBytes && (score < bestScore || bestSize >= origBytes))
                    {
                        bestScore = score;
                        bestSize = sz;
                        bestPages = pgCnt;
                        achievedQuality = (int)rung.ImgQ;
                        achievedMaxDim = rung.ImgMaxDim;
                        achievedVecMode = rung.VecMode;
                        if (File.Exists(bestPath)) File.Delete(bestPath);
                        File.Move(tmpPath, bestPath);
                    }

                    if (inBand) break;
                    if (sz > maxAllowed)
                    {
                        // Need stronger compression (step by 1 on Low to avoid overshooting 10-25% band)
                        int jump = (preset != PdfCompressPreset.Light && sz > maxAllowed * 1.45) ? 2 : 1;
                        idx = Math.Min(AdaptiveLadder.Length - 1, idx + jump);
                        if (tried.Contains(idx)) idx++;
                    }
                    else
                    {
                        // Crushed smaller than maxPct — step UP to preserve higher quality!
                        idx = idx - 1;
                    }
                }

                // If even best wasn't smaller than Lossless, keep Lossless safely
                if (!File.Exists(bestPath))
                {
                    bestPages = BuildMultiSourcePdfInternal(sources, pages, customOrder, outputPath, onProgress, PdfCompressPreset.Lossless, null);
                    achievedQuality = 100; achievedMaxDim = 0; achievedVecMode = 0;
                    return bestPages;
                }

                ReplaceFileAtomically(bestPath, outputPath);
                return bestPages;
            }
            finally
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                try { if (File.Exists(bestPath)) File.Delete(bestPath); } catch { }
            }
        }

        public static int BuildMultiSourcePdfToTargetSize(
            Dictionary<int, MultiSourceDocInput> sources,
            List<MultiSourcePageSpec> pages,
            List<PageSliceKey> customOrder,
            string outputPath,
            long targetBytes,
            Action<int, int> onProgress,
            out int achievedQuality,
            out int achievedMaxDim)
        {
            return BuildMultiSourcePdfToTargetSize(sources, pages, customOrder, outputPath, targetBytes, null, onProgress, out achievedQuality, out achievedMaxDim);
        }

        public static int BuildMultiSourcePdfToTargetSize(
            Dictionary<int, MultiSourceDocInput> sources,
            List<MultiSourcePageSpec> pages,
            List<PageSliceKey> customOrder,
            string outputPath,
            long targetBytes,
            Func<int, int, int, long, byte[]> pageRasterizer,
            Action<int, int> onProgress,
            out int achievedQuality,
            out int achievedMaxDim)
        {
            achievedQuality = 100;
            achievedMaxDim = 0;

            // Step 1: Try pure Lossless first (0% loss!)
            int outPages = BuildMultiSourcePdf(sources, pages, customOrder, outputPath, onProgress, PdfCompressPreset.Lossless);
            if (new FileInfo(outputPath).Length <= targetBytes) return outPages;

            // Step 2: Binary-search the adaptive DCT+JPX+Flate+Vector ladder for the HIGHEST quality <= targetBytes!
            var imgCache = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var rasCache = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            string tmpPath = outputPath + ".tgtmp";
            string bestFitPath = outputPath + ".tgfit";
            int bestFitIdx = -1;
            int bestFitPages = outPages;
            string smallestPath = outputPath + ".tgmin";
            long smallestSize = long.MaxValue;
            int smallestIdx = AdaptiveLadder.Length - 1;
            int smallestPages = outPages;

            try
            {
                int lo = 0;
                int hi = AdaptiveLadder.Length - 1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) >> 1;
                    var rung = AdaptiveLadder[mid];
                    var opt = new PdfCompressCustomOptions
                    {
                        JpegQuality = rung.ImgQ,
                        MaxImageDim = rung.ImgMaxDim,
                        VectorRasterMode = rung.VecMode,
                        VectorWidthPx = rung.VecW,
                        VectorJpegQuality = rung.VecQ,
                        PageRasterizer = pageRasterizer,
                        DecodedImageCache = imgCache,
                        RasterPageCache = rasCache
                    };
                    int pgCnt = BuildMultiSourcePdfInternal(sources, pages, customOrder, tmpPath, onProgress, PdfCompressPreset.Balanced, opt);
                    long sz = new FileInfo(tmpPath).Length;

                    if (sz < smallestSize)
                    {
                        smallestSize = sz;
                        smallestIdx = mid;
                        smallestPages = pgCnt;
                        if (File.Exists(smallestPath)) File.Delete(smallestPath);
                        File.Copy(tmpPath, smallestPath, true);
                    }

                    if (sz <= targetBytes)
                    {
                        bestFitIdx = mid;
                        bestFitPages = pgCnt;
                        if (File.Exists(bestFitPath)) File.Delete(bestFitPath);
                        File.Move(tmpPath, bestFitPath);
                        hi = mid - 1; // Try higher quality!
                    }
                    else
                    {
                        lo = mid + 1; // Need stronger compression!
                    }
                }

                if (bestFitIdx >= 0 && File.Exists(bestFitPath))
                {
                    ReplaceFileAtomically(bestFitPath, outputPath);
                    achievedQuality = (int)AdaptiveLadder[bestFitIdx].ImgQ;
                    achievedMaxDim = AdaptiveLadder[bestFitIdx].ImgMaxDim;
                    return bestFitPages;
                }
                if (File.Exists(smallestPath))
                {
                    ReplaceFileAtomically(smallestPath, outputPath);
                    achievedQuality = (int)AdaptiveLadder[smallestIdx].ImgQ;
                    achievedMaxDim = AdaptiveLadder[smallestIdx].ImgMaxDim;
                    return smallestPages;
                }
                return outPages;
            }
            finally
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                try { if (File.Exists(bestFitPath)) File.Delete(bestFitPath); } catch { }
                try { if (File.Exists(smallestPath)) File.Delete(smallestPath); } catch { }
            }
        }

        public static int BuildMultiSourcePdf(
            Dictionary<int, MultiSourceDocInput> sources,
            List<MultiSourcePageSpec> pages,
            List<PageSliceKey> customOrder,
            string outputPath,
            Action<int, int> onProgress)
        {
            return BuildMultiSourcePdfInternal(sources, pages, customOrder, outputPath, onProgress, PdfCompressPreset.None, null);
        }

        public static int BuildMultiSourcePdf(
            Dictionary<int, MultiSourceDocInput> sources,
            List<MultiSourcePageSpec> pages,
            List<PageSliceKey> customOrder,
            string outputPath,
            Action<int, int> onProgress,
            PdfCompressPreset compressPreset)
        {
            return BuildMultiSourcePdfInternal(sources, pages, customOrder, outputPath, onProgress, compressPreset, null);
        }

        private static int BuildMultiSourcePdfInternal(
            Dictionary<int, MultiSourceDocInput> sources,
            List<MultiSourcePageSpec> pages,
            List<PageSliceKey> customOrder,
            string outputPath,
            Action<int, int> onProgress,
            PdfCompressPreset compressPreset,
            PdfCompressCustomOptions customOpts)
        {
            if (pages == null || pages.Count == 0)
                throw new InvalidOperationException("PDF me koi page nahi mila.");

            var pdfReaders = new Dictionary<int, PdfDocumentReader>();
            var pdfPageLists = new Dictionary<int, List<PdfPageInfo>>();
            var imageXObjCache = new Dictionary<int, int>(); // docId -> emitted Image XObject id
            var imageFormCache = new Dictionary<int, int>(); // docId -> emitted Form XObject id (only if cropped/cut)
            var imageEffSize = new Dictionary<int, double[]>(); // docId -> [rawW, rawH, baseRot]

            string outVersion = "1.4";
            using (var writer = new PdfObjectWriter(null))
            {
            writer.CompressPreset = compressPreset;
            writer.CustomCompressOpts = customOpts;
            int pagesRootId = writer.ReserveId();
            var outPageIds = new List<int>();
            var emittedByKey = new Dictionary<long, int>();

            int totalPages = pages.Count;
            for (int gIdx = 0; gIdx < totalPages; gIdx++)
            {
                var pspec = pages[gIdx];
                MultiSourceDocInput srcDoc;
                if (!sources.TryGetValue(pspec.SourceDocId, out srcDoc))
                    continue;

                PageSplitSpec spec = pspec.SplitSpec;

                if (pspec.IsImage)
                {
                    double rawW = Math.Max(1.0, pspec.ImageWidthPts);
                    double rawH = Math.Max(1.0, pspec.ImageHeightPts);
                    int baseRot = NormalizeExtraRot(pspec.BaseRotate);
                    bool baseSwapped = (baseRot == 90 || baseRot == 270);
                    double vw = baseSwapped ? rawH : rawW;
                    double vh = baseSwapped ? rawW : rawH;

                    int imgObjId;
                    if (!imageXObjCache.TryGetValue(srcDoc.DocId, out imgObjId))
                    {
                        bool embeddedJpeg = false;
                        // Embed JPEGs 100% losslessly when RGB/Grayscale and non-flipped!
                        if (srcDoc.IsJpeg && !srcDoc.ExifFlipped && (srcDoc.JpegComponents == 1 || srcDoc.JpegComponents == 3))
                        {
                            int jw, jh, jc;
                            bool jprog;
                            if (TryInspectJpeg(srcDoc.Bytes, out jw, out jh, out jc, out jprog) && (jc == 1 || jc == 3))
                            {
                                byte[] jBytes = srcDoc.Bytes;
                                int outJc = jc;
                                if (compressPreset == PdfCompressPreset.Light || compressPreset == PdfCompressPreset.Balanced || compressPreset == PdfCompressPreset.Medium || compressPreset == PdfCompressPreset.Smallest)
                                {
                                    int nw, nh;
                                    byte[] optJ = customOpts != null
                                        ? ReencodeJpegCustom(jBytes, customOpts.JpegQuality, customOpts.MaxImageDim, out nw, out nh)
                                        : ReencodeJpegForPreset(jBytes, compressPreset, out nw, out nh);
                                    if (optJ != null && optJ.Length < jBytes.Length)
                                    {
                                        jBytes = optJ; jw = nw; jh = nh; outJc = 3;
                                    }
                                }
                                var imgDict = new PdfDict();
                                imgDict.Set("Type", new PdfName("XObject"));
                                imgDict.Set("Subtype", new PdfName("Image"));
                                imgDict.Set("Width", new PdfNum(jw));
                                imgDict.Set("Height", new PdfNum(jh));
                                imgDict.Set("BitsPerComponent", new PdfNum(8));
                                imgDict.Set("ColorSpace", new PdfName(outJc == 1 ? "DeviceGray" : "DeviceRGB"));
                                imgDict.Set("Filter", new PdfName("DCTDecode"));
                                imgDict.Set("Length", new PdfNum(jBytes.Length));
                                imgObjId = writer.AddObject(new PdfStream(imgDict, jBytes));
                                embeddedJpeg = true;
                            }
                        }

                        if (!embeddedJpeg)
                        {
                            bool isLossyImg = (compressPreset == PdfCompressPreset.Light || compressPreset == PdfCompressPreset.Balanced ||
                                               compressPreset == PdfCompressPreset.Medium || compressPreset == PdfCompressPreset.Smallest);
                            int ow, oh;
                            byte[] zBytes;
                            ReadRawRgb24Flate(srcDoc.Bytes, srcDoc.ExifRotate, srcDoc.ExifFlipped, out ow, out oh, out zBytes);
                            byte[] jpegBytes = null;
                            int jw = ow, jh = oh;
                            if (isLossyImg && customOpts != null)
                            {
                                string imgCk = "IMG:" + srcDoc.DocId;
                                byte[] baseJpg = null;
                                if (customOpts.DecodedImageCache != null)
                                    customOpts.DecodedImageCache.TryGetValue(imgCk, out baseJpg);
                                if (baseJpg == null)
                                {
                                    using (var ms = new MemoryStream(srcDoc.Bytes))
                                    using (var rawImg = Image.FromStream(ms, false, false))
                                    {
                                        double jScale = 1.0;
                                        const int J_MAX_DIM = 3600;
                                        if (rawImg.Width > J_MAX_DIM || rawImg.Height > J_MAX_DIM)
                                            jScale = Math.Min((double)J_MAX_DIM / rawImg.Width, (double)J_MAX_DIM / rawImg.Height);
                                        int targetW = Math.Max(1, (int)Math.Round(rawImg.Width * jScale));
                                        int targetH = Math.Max(1, (int)Math.Round(rawImg.Height * jScale));
                                        using (var b24 = new Bitmap(targetW, targetH, PixelFormat.Format24bppRgb))
                                        {
                                            using (var g = Graphics.FromImage(b24))
                                            {
                                                g.Clear(Color.White);
                                                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                                                g.DrawImage(rawImg, 0, 0, targetW, targetH);
                                            }
                                            if (srcDoc.ExifRotate != 0 || srcDoc.ExifFlipped)
                                            {
                                                RotateFlipType rf = RotateFlipType.RotateNoneFlipNone;
                                                if (srcDoc.ExifFlipped)
                                                {
                                                    if (srcDoc.ExifRotate == 90) rf = RotateFlipType.Rotate90FlipX;
                                                    else if (srcDoc.ExifRotate == 180) rf = RotateFlipType.Rotate180FlipX;
                                                    else if (srcDoc.ExifRotate == 270) rf = RotateFlipType.Rotate270FlipX;
                                                    else rf = RotateFlipType.RotateNoneFlipX;
                                                }
                                                else
                                                {
                                                    if (srcDoc.ExifRotate == 90) rf = RotateFlipType.Rotate90FlipNone;
                                                    else if (srcDoc.ExifRotate == 180) rf = RotateFlipType.Rotate180FlipNone;
                                                    else if (srcDoc.ExifRotate == 270) rf = RotateFlipType.Rotate270FlipNone;
                                                }
                                                if (rf != RotateFlipType.RotateNoneFlipNone) b24.RotateFlip(rf);
                                            }
                                            var codec = GetJpegCodec();
                                            if (codec != null)
                                            {
                                                using (var ep = new EncoderParameters(1))
                                                using (var oms = new MemoryStream())
                                                {
                                                    ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 92L);
                                                    b24.Save(oms, codec, ep);
                                                    baseJpg = oms.ToArray();
                                                }
                                            }
                                        }
                                    }
                                    if (baseJpg != null && customOpts.DecodedImageCache != null)
                                        customOpts.DecodedImageCache[imgCk] = baseJpg;
                                }
                                if (baseJpg != null)
                                {
                                    jpegBytes = ReencodeJpegCustomWithLimit(baseJpg, customOpts.JpegQuality, customOpts.MaxImageDim, Math.Max(1, zBytes.Length - 64), out jw, out jh);
                                }
                            }

                            var imgDict = new PdfDict();
                            imgDict.Set("Type", new PdfName("XObject"));
                            imgDict.Set("Subtype", new PdfName("Image"));
                            imgDict.Set("BitsPerComponent", new PdfNum(8));
                            imgDict.Set("ColorSpace", new PdfName("DeviceRGB"));
                            if (jpegBytes != null && jpegBytes.Length < zBytes.Length)
                            {
                                imgDict.Set("Width", new PdfNum(jw));
                                imgDict.Set("Height", new PdfNum(jh));
                                imgDict.Set("Filter", new PdfName("DCTDecode"));
                                imgDict.Set("Length", new PdfNum(jpegBytes.Length));
                                imgObjId = writer.AddObject(new PdfStream(imgDict, jpegBytes));
                            }
                            else
                            {
                                imgDict.Set("Width", new PdfNum(ow));
                                imgDict.Set("Height", new PdfNum(oh));
                                imgDict.Set("Filter", new PdfName("FlateDecode"));
                                imgDict.Set("Length", new PdfNum(zBytes.Length));
                                imgObjId = writer.AddObject(new PdfStream(imgDict, zBytes));
                            }
                            // EXIF was baked into pixels during decode
                            baseRot = 0;
                            rawW = vw;
                            rawH = vh;
                        }

                        imageXObjCache[srcDoc.DocId] = imgObjId;
                        imageEffSize[srcDoc.DocId] = new[] { rawW, rawH, (double)baseRot };
                    }
                    else
                    {
                        double[] eff = imageEffSize[srcDoc.DocId];
                        rawW = eff[0];
                        rawH = eff[1];
                        baseRot = (int)eff[2];
                    }

                    // Normalize visual cuts, rotations, deletions, crops
                    var cleanCuts = BuildCleanCuts(spec, vh);
                    int sliceCount = cleanCuts.Count + 1;
                    var sliceRots = new List<int>(sliceCount);
                    var sliceDels = new List<bool>(sliceCount);
                    var sliceCrops = new List<CropInsets>(sliceCount);
                    FillSliceSpecs(spec, sliceCount, sliceRots, sliceDels, sliceCrops);

                    bool hasAnn = pspec.Annotations != null && pspec.Annotations.HasAny;
                    if (cleanCuts.Count == 0 && sliceCrops[0].IsZero && !hasAnn)
                    {
                        if (!sliceDels[0])
                        {
                            var pg = new PdfDict();
                            pg.Set("Type", new PdfName("Page"));
                            pg.Set("Parent", new PdfRef(pagesRootId, 0));
                            var mbox = MakeRect(0, 0, rawW, rawH);
                            pg.Set("MediaBox", mbox);
                            pg.Set("CropBox", mbox);
                            int totRot = NormalizeExtraRot(baseRot + sliceRots[0]);
                            if (totRot != 0) pg.Set("Rotate", new PdfNum(totRot));

                            var xobj = new PdfDict();
                            xobj.Set("Im0", new PdfRef(imgObjId, 0));
                            var res = new PdfDict();
                            res.Set("XObject", xobj);
                            pg.Set("Resources", res);

                            string cmd = string.Format(CultureInfo.InvariantCulture,
                                "q\n{0:0.####} 0 0 {1:0.####} 0 0 cm\n/Im0 Do\nQ\n", rawW, rawH);
                            byte[] cmdB = Encoding.ASCII.GetBytes(cmd);
                            var csD = new PdfDict();
                            csD.Set("Length", new PdfNum(cmdB.Length));
                            pg.Set("Contents", new PdfRef(writer.AddObject(new PdfStream(csD, cmdB)), 0));

                            int emittedId = writer.AddObject(pg);
                            outPageIds.Add(emittedId);
                            emittedByKey[((long)pspec.GlobalPageIndex << 32) | 0u] = emittedId;
                        }
                    }
                    else
                    {
                        // Wrap image inside a Form XObject so arbitrary cut/crop/rotate works 100% identically to PDF pages!
                        int formId;
                        if (!imageFormCache.TryGetValue(srcDoc.DocId, out formId))
                        {
                            var fDict = new PdfDict();
                            fDict.Set("Type", new PdfName("XObject"));
                            fDict.Set("Subtype", new PdfName("Form"));
                            fDict.Set("FormType", new PdfNum(1));
                            fDict.Set("BBox", MakeRect(0, 0, rawW, rawH));
                            var fXobj = new PdfDict();
                            fXobj.Set("Im0", new PdfRef(imgObjId, 0));
                            var fRes = new PdfDict();
                            fRes.Set("XObject", fXobj);
                            fDict.Set("Resources", fRes);
                            string fCmd = string.Format(CultureInfo.InvariantCulture,
                                "q\n{0:0.####} 0 0 {1:0.####} 0 0 cm\n/Im0 Do\nQ\n", rawW, rawH);
                            byte[] fCmdB = Encoding.ASCII.GetBytes(fCmd);
                            fDict.Set("Length", new PdfNum(fCmdB.Length));
                            formId = writer.AddObject(new PdfStream(fDict, fCmdB));
                            imageFormCache[srcDoc.DocId] = formId;
                        }

                        var synthPage = new PdfPageInfo
                        {
                            MediaX0 = 0, MediaY0 = 0, MediaX1 = rawW, MediaY1 = rawH,
                            CropX0 = 0, CropY0 = 0, CropX1 = rawW, CropY1 = rawH,
                            Rotate = baseRot
                        };

                        var bounds = new List<double>();
                        bounds.Add(0.0);
                        bounds.AddRange(cleanCuts);
                        bounds.Add(vh);

                        for (int i = 0; i < bounds.Count - 1; i++)
                        {
                            if (sliceDels[i]) continue;
                            double yTop = bounds[i];
                            double yBot = bounds[i + 1];
                            if (yBot - yTop < 0.5) continue;

                            CropInsets cr = sliceCrops[i];
                            double inL = Math.Max(0, Math.Min(Math.Max(0, vw - 10.0), cr.Left));
                            double inR = Math.Max(0, Math.Min(Math.Max(0, vw - inL - 10.0), cr.Right));
                            double sH = yBot - yTop;
                            double inT = Math.Max(0, Math.Min(Math.Max(0, sH - 10.0), cr.Top));
                            double inB = Math.Max(0, Math.Min(Math.Max(0, sH - inT - 10.0), cr.Bottom));

                            double outW = vw - inL - inR;
                            double outH = sH - inT - inB;
                            if (outW < 1.0 || outH < 1.0) continue;

                            string matrixStr = ComputeSliceMatrix(synthPage, inL, yBot - inB);
                            var sp = new PdfDict();
                            sp.Set("Type", new PdfName("Page"));
                            sp.Set("Parent", new PdfRef(pagesRootId, 0));
                            var mbox = MakeRect(0, 0, outW, outH);
                            sp.Set("MediaBox", mbox);
                            sp.Set("CropBox", mbox);
                            if (sliceRots[i] != 0) sp.Set("Rotate", new PdfNum(sliceRots[i]));

                            var xm = new PdfDict();
                            xm.Set("P0", new PdfRef(formId, 0));
                            var rd = new PdfDict();
                            rd.Set("XObject", xm);
                            sp.Set("Resources", rd);

                            string cmd = string.Format(CultureInfo.InvariantCulture,
                                "q\n0 0 {0:0.####} {1:0.####} re W n\n{2} cm\n/P0 Do\nQ\n",
                                outW, outH, matrixStr);
                            byte[] cmdB = Encoding.ASCII.GetBytes(cmd);
                            var csD = new PdfDict();
                            csD.Set("Length", new PdfNum(cmdB.Length));
                            PdfVal baseContents = new PdfRef(writer.AddObject(new PdfStream(csD, cmdB)), 0);
                            if (hasAnn)
                            {
                                baseContents = AttachAnnotationOverlay(writer, rd, baseContents, pspec.Annotations, inL, yTop + inT, yBot - inB, outW);
                                EnsureRgbTransparencyGroup(sp);
                            }
                            sp.Set("Contents", baseContents);

                            int emittedId = writer.AddObject(sp);
                            outPageIds.Add(emittedId);
                            emittedByKey[((long)pspec.GlobalPageIndex << 32) | (uint)i] = emittedId;
                        }
                    }
                }
                else
                {
                    PdfDocumentReader reader;
                    List<PdfPageInfo> rPages;
                    if (!pdfReaders.TryGetValue(srcDoc.DocId, out reader))
                    {
                        reader = new PdfDocumentReader(srcDoc.Bytes);
                        if (reader.IsEncrypted)
                            throw new InvalidOperationException("Ye PDF password/encrypted hai.");
                        rPages = reader.GetPages();
                        pdfReaders[srcDoc.DocId] = reader;
                        pdfPageLists[srcDoc.DocId] = rPages;
                        if (string.CompareOrdinal(reader.HeaderVersion, outVersion) > 0)
                            outVersion = reader.HeaderVersion;
                    }
                    else
                    {
                        rPages = pdfPageLists[srcDoc.DocId];
                    }

                    if (pspec.LocalPageIndex < 0 || pspec.LocalPageIndex >= rPages.Count) continue;
                    writer.SetReader(reader);
                    writer.CurrentDocId = srcDoc.DocId;
                    var p = rPages[pspec.LocalPageIndex];

                    // Smart bloated-vector page rasterization (skip mega-tall receipt pages >1800pt / >3.5:1 ratio to keep vector sharpness & avoid WinRT cap!)
                    if (customOpts != null && customOpts.VectorRasterMode > 0 && customOpts.PageRasterizer != null &&
                        p.VisualHeightPts <= 1800.0 && (p.VisualHeightPts / Math.Max(1.0, p.VisualWidthPts)) <= 3.5)
                    {
                        long contentBytes = GetPageContentStreamBytes(reader, p);
                        long threshold = customOpts.VectorRasterMode >= 2 ? (4 * 1024) : (32 * 1024);
                        if (contentBytes >= threshold)
                        {
                            string rKey = srcDoc.DocId + ":" + pspec.LocalPageIndex;
                            byte[] baseJpg = null;
                            if (customOpts.RasterPageCache != null)
                                customOpts.RasterPageCache.TryGetValue(rKey, out baseJpg);
                            if (baseJpg == null)
                            {
                                int cacheW = Math.Max(1360, customOpts.VectorWidthPx);
                                baseJpg = customOpts.PageRasterizer(srcDoc.DocId, pspec.LocalPageIndex, cacheW, 92L);
                                if (baseJpg != null && customOpts.RasterPageCache != null)
                                    customOpts.RasterPageCache[rKey] = baseJpg;
                            }
                            if (baseJpg != null)
                            {
                                int rw, rh;
                                byte[] finalJpg = ReencodeJpegCustomWithLimit(baseJpg, customOpts.VectorJpegQuality, customOpts.VectorWidthPx,
                                    (int)Math.Min(int.MaxValue, contentBytes), out rw, out rh);
                                if (finalJpg != null && finalJpg.Length + 256 < contentBytes)
                                {
                                    // Emit rasterized page using the exact same image-page pipeline so cuts/crops/rotations/annotations stay 100% intact!
                                    var imgDict = new PdfDict();
                                    imgDict.Set("Type", new PdfName("XObject"));
                                    imgDict.Set("Subtype", new PdfName("Image"));
                                    imgDict.Set("Width", new PdfNum(rw));
                                    imgDict.Set("Height", new PdfNum(rh));
                                    imgDict.Set("BitsPerComponent", new PdfNum(8));
                                    imgDict.Set("ColorSpace", new PdfName("DeviceRGB"));
                                    imgDict.Set("Filter", new PdfName("DCTDecode"));
                                    imgDict.Set("Length", new PdfNum(finalJpg.Length));
                                    int rImgId = writer.AddObject(new PdfStream(imgDict, finalJpg));

                                    double rvw = Math.Max(1.0, p.VisualWidthPts);
                                    double rvh = Math.Max(1.0, p.VisualHeightPts);
                                    var rCleanCuts = BuildCleanCuts(spec, rvh);
                                    int rSliceCount = rCleanCuts.Count + 1;
                                    var rRots = new List<int>(rSliceCount);
                                    var rDels = new List<bool>(rSliceCount);
                                    var rCrops = new List<CropInsets>(rSliceCount);
                                    FillSliceSpecs(spec, rSliceCount, rRots, rDels, rCrops);
                                    bool rHasAnn = pspec.Annotations != null && pspec.Annotations.HasAny;

                                    if (rCleanCuts.Count == 0 && rCrops[0].IsZero && !rHasAnn)
                                    {
                                        if (!rDels[0])
                                        {
                                            var pg = new PdfDict();
                                            pg.Set("Type", new PdfName("Page"));
                                            pg.Set("Parent", new PdfRef(pagesRootId, 0));
                                            var mb = MakeRect(0, 0, rvw, rvh);
                                            pg.Set("MediaBox", mb);
                                            pg.Set("CropBox", mb);
                                            int tr = NormalizeExtraRot(rRots[0]);
                                            if (tr != 0) pg.Set("Rotate", new PdfNum(tr));
                                            var xo = new PdfDict(); xo.Set("Im0", new PdfRef(rImgId, 0));
                                            var rd = new PdfDict(); rd.Set("XObject", xo);
                                            pg.Set("Resources", rd);
                                            string cm = string.Format(CultureInfo.InvariantCulture, "q\n{0:0.####} 0 0 {1:0.####} 0 0 cm\n/Im0 Do\nQ\n", rvw, rvh);
                                            byte[] cb = Encoding.ASCII.GetBytes(cm);
                                            var cd = new PdfDict(); cd.Set("Length", new PdfNum(cb.Length));
                                            pg.Set("Contents", new PdfRef(writer.AddObject(new PdfStream(cd, cb)), 0));
                                            int eid = writer.AddObject(pg);
                                            outPageIds.Add(eid);
                                            emittedByKey[((long)pspec.GlobalPageIndex << 32) | 0u] = eid;
                                        }
                                    }
                                    else
                                    {
                                        var fDict = new PdfDict();
                                        fDict.Set("Type", new PdfName("XObject"));
                                        fDict.Set("Subtype", new PdfName("Form"));
                                        fDict.Set("FormType", new PdfNum(1));
                                        fDict.Set("BBox", MakeRect(0, 0, rvw, rvh));
                                        var fxo = new PdfDict(); fxo.Set("Im0", new PdfRef(rImgId, 0));
                                        var frd = new PdfDict(); frd.Set("XObject", fxo);
                                        fDict.Set("Resources", frd);
                                        string fcm = string.Format(CultureInfo.InvariantCulture, "q\n{0:0.####} 0 0 {1:0.####} 0 0 cm\n/Im0 Do\nQ\n", rvw, rvh);
                                        byte[] fcb = Encoding.ASCII.GetBytes(fcm);
                                        fDict.Set("Length", new PdfNum(fcb.Length));
                                        int fId = writer.AddObject(new PdfStream(fDict, fcb));
                                        var synP = new PdfPageInfo { MediaX0 = 0, MediaY0 = 0, MediaX1 = rvw, MediaY1 = rvh, CropX0 = 0, CropY0 = 0, CropX1 = rvw, CropY1 = rvh, Rotate = 0 };
                                        var bnds = new List<double>(); bnds.Add(0.0); bnds.AddRange(rCleanCuts); bnds.Add(rvh);
                                        for (int si = 0; si < bnds.Count - 1; si++)
                                        {
                                            if (rDels[si]) continue;
                                            double y0 = bnds[si], y1 = bnds[si + 1];
                                            if (y1 - y0 < 0.5) continue;
                                            CropInsets cr = rCrops[si];
                                            double inL = Math.Max(0, Math.Min(Math.Max(0, rvw - 10.0), cr.Left));
                                            double inR = Math.Max(0, Math.Min(Math.Max(0, rvw - inL - 10.0), cr.Right));
                                            double sH = y1 - y0;
                                            double inT = Math.Max(0, Math.Min(Math.Max(0, sH - 10.0), cr.Top));
                                            double inB = Math.Max(0, Math.Min(Math.Max(0, sH - inT - 10.0), cr.Bottom));
                                            double outW = rvw - inL - inR, outH = sH - inT - inB;
                                            if (outW < 1.0 || outH < 1.0) continue;
                                            string ms = ComputeSliceMatrix(synP, inL, y1 - inB);
                                            var sp = new PdfDict();
                                            sp.Set("Type", new PdfName("Page"));
                                            sp.Set("Parent", new PdfRef(pagesRootId, 0));
                                            var smb = MakeRect(0, 0, outW, outH);
                                            sp.Set("MediaBox", smb); sp.Set("CropBox", smb);
                                            if (rRots[si] != 0) sp.Set("Rotate", new PdfNum(rRots[si]));
                                            var sxo = new PdfDict(); sxo.Set("P0", new PdfRef(fId, 0));
                                            var srd = new PdfDict(); srd.Set("XObject", sxo);
                                            sp.Set("Resources", srd);
                                            string scmd = string.Format(CultureInfo.InvariantCulture, "q\n0 0 {0:0.####} {1:0.####} re W n\n{2} cm\n/P0 Do\nQ\n", outW, outH, ms);
                                            byte[] scb = Encoding.ASCII.GetBytes(scmd);
                                            var scd = new PdfDict(); scd.Set("Length", new PdfNum(scb.Length));
                                            PdfVal bc = new PdfRef(writer.AddObject(new PdfStream(scd, scb)), 0);
                                            if (rHasAnn)
                                            {
                                                bc = AttachAnnotationOverlay(writer, srd, bc, pspec.Annotations, inL, y0 + inT, y1 - inB, outW);
                                                EnsureRgbTransparencyGroup(sp);
                                            }
                                            sp.Set("Contents", bc);
                                            int eid = writer.AddObject(sp);
                                            outPageIds.Add(eid);
                                            emittedByKey[((long)pspec.GlobalPageIndex << 32) | (uint)si] = eid;
                                        }
                                    }
                                    if (onProgress != null) onProgress(gIdx + 1, totalPages);
                                    continue;
                                }
                            }
                        }
                    }

                    double vh = p.VisualHeightPts;
                    double vw = p.VisualWidthPts;

                    var cleanCuts = BuildCleanCuts(spec, vh);
                    int sliceCount = cleanCuts.Count + 1;
                    var sliceRots = new List<int>(sliceCount);
                    var sliceDels = new List<bool>(sliceCount);
                    var sliceCrops = new List<CropInsets>(sliceCount);
                    FillSliceSpecs(spec, sliceCount, sliceRots, sliceDels, sliceCrops);

                    bool hasAnnPdf = pspec.Annotations != null && pspec.Annotations.HasAny;
                    if (cleanCuts.Count == 0 && sliceCrops[0].IsZero && !hasAnnPdf)
                    {
                        if (!sliceDels[0])
                        {
                            int pid = writer.AddUncutPage(p, pagesRootId, sliceRots[0]);
                            outPageIds.Add(pid);
                            emittedByKey[((long)pspec.GlobalPageIndex << 32) | 0u] = pid;
                        }
                    }
                    else
                    {
                        bool anyKept = false;
                        for (int s = 0; s < sliceCount; s++) { if (!sliceDels[s]) { anyKept = true; break; } }
                        if (anyKept)
                        {
                            var boundaries = new List<double>();
                            boundaries.Add(0.0);
                            boundaries.AddRange(cleanCuts);
                            boundaries.Add(vh);

                            bool canUseFormXObj;
                            int formObjId = writer.TryCreatePageFormXObject(p, out canUseFormXObj);

                            for (int i = 0; i < boundaries.Count - 1; i++)
                            {
                                if (sliceDels[i]) continue;
                                double yTop = boundaries[i];
                                double yBot = boundaries[i + 1];
                                if (yBot - yTop < 0.5) continue;

                                CropInsets cr = sliceCrops[i];
                                double maxL = Math.Max(0, vw - 10.0);
                                double inL = Math.Max(0, Math.Min(maxL, cr.Left));
                                double inR = Math.Max(0, Math.Min(Math.Max(0, vw - inL - 10.0), cr.Right));
                                double sH = yBot - yTop;
                                double inT = Math.Max(0, Math.Min(Math.Max(0, sH - 10.0), cr.Top));
                                double inB = Math.Max(0, Math.Min(Math.Max(0, sH - inT - 10.0), cr.Bottom));

                                double vx0 = inL;
                                double vyBot = yBot - inB;
                                double outW = vw - inL - inR;
                                double outH = sH - inT - inB;
                                if (outW < 1.0 || outH < 1.0) continue;

                                int extraRot = sliceRots[i];
                                string matrixStr = ComputeSliceMatrix(p, vx0, vyBot);

                                int emittedId;
                                if (canUseFormXObj)
                                {
                                    var slicePage = new PdfDict();
                                    slicePage.Set("Type", new PdfName("Page"));
                                    slicePage.Set("Parent", new PdfRef(pagesRootId, 0));
                                    var mbox = MakeRect(0, 0, outW, outH);
                                    slicePage.Set("MediaBox", mbox);
                                    slicePage.Set("CropBox", mbox);
                                    if (extraRot != 0) slicePage.Set("Rotate", new PdfNum(extraRot));

                                    var xobjMap = new PdfDict();
                                    xobjMap.Set("P0", new PdfRef(formObjId, 0));
                                    var resDict = new PdfDict();
                                    resDict.Set("XObject", xobjMap);
                                    slicePage.Set("Resources", resDict);

                                    if (p.Dict.ContainsKey("Group"))
                                        slicePage.Set("Group", writer.CloneValue(p.Dict.Get("Group")));

                                    string cmd = string.Format(CultureInfo.InvariantCulture,
                                        "q\n0 0 {0:0.####} {1:0.####} re W n\n{2} cm\n/P0 Do\nQ\n",
                                        outW, outH, matrixStr);
                                    byte[] cmdBytes = Encoding.ASCII.GetBytes(cmd);
                                    var csDict = new PdfDict();
                                    csDict.Set("Length", new PdfNum(cmdBytes.Length));
                                    PdfVal baseContents = new PdfRef(writer.AddObject(new PdfStream(csDict, cmdBytes)), 0);
                                    if (hasAnnPdf)
                                    {
                                        baseContents = AttachAnnotationOverlay(writer, resDict, baseContents, pspec.Annotations, vx0, yTop + inT, vyBot, outW);
                                        EnsureRgbTransparencyGroup(slicePage);
                                    }
                                    slicePage.Set("Contents", baseContents);

                                    emittedId = writer.AddObject(slicePage);
                                }
                                else
                                {
                                    emittedId = writer.AddFallbackClippedPage(p, pagesRootId, outW, outH, matrixStr, extraRot,
                                        hasAnnPdf ? pspec.Annotations : null, vx0, yTop + inT, vyBot, outW);
                                }
                                outPageIds.Add(emittedId);
                                emittedByKey[((long)pspec.GlobalPageIndex << 32) | (uint)i] = emittedId;
                            }
                        }
                    }
                }

                if (onProgress != null) onProgress(gIdx + 1, totalPages);
            }

            if (customOrder != null && customOrder.Count > 0)
            {
                var reordered = new List<int>(outPageIds.Count);
                var used = new HashSet<int>();
                foreach (var key in customOrder)
                {
                    long k = ((long)key.PageIndex << 32) | (uint)key.SliceIndex;
                    int oid;
                    if (emittedByKey.TryGetValue(k, out oid) && used.Add(oid))
                        reordered.Add(oid);
                }
                foreach (int oid in outPageIds)
                {
                    if (used.Add(oid)) reordered.Add(oid);
                }
                outPageIds = reordered;
            }

            if (outPageIds.Count == 0)
                throw new InvalidOperationException("Saare pages/sections delete ho chuke hain! Output ke liye kam se kam 1 section rakhna zaroori hai.");

            var pagesRoot = new PdfDict();
            pagesRoot.Set("Type", new PdfName("Pages"));
            var kids = new PdfArray();
            foreach (int pid in outPageIds) kids.Items.Add(new PdfRef(pid, 0));
            pagesRoot.Set("Kids", kids);
            pagesRoot.Set("Count", new PdfNum(outPageIds.Count));
            writer.SetObject(pagesRootId, pagesRoot);

            var catalog = new PdfDict();
            catalog.Set("Type", new PdfName("Catalog"));
            catalog.Set("Pages", new PdfRef(pagesRootId, 0));
            int catalogId = writer.AddObject(catalog);

            string dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            string tmpPath = outputPath + ".tmp";
            try
            {
                writer.WriteToFile(tmpPath, catalogId, outVersion);
                if (File.Exists(outputPath))
                {
                    try
                    {
                        File.Replace(tmpPath, outputPath, null, true);
                    }
                    catch
                    {
                        File.Delete(outputPath);
                        File.Move(tmpPath, outputPath);
                    }
                }
                else
                {
                    File.Move(tmpPath, outputPath);
                }
            }
            catch
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                throw;
            }

            return outPageIds.Count;
            }
        }

        private static void EnsureRgbTransparencyGroup(PdfDict pageDict)
        {
            if (pageDict == null) return;
            var existing = pageDict.Get("Group") as PdfDict;
            if (existing != null)
            {
                var cs = existing.Get("CS") as PdfName;
                var s = existing.Get("S") as PdfName;
                if (s != null && s.Name == "Transparency" && cs != null && cs.Name == "DeviceRGB")
                    return;
            }
            var g = new PdfDict();
            g.Set("Type", new PdfName("Group"));
            g.Set("S", new PdfName("Transparency"));
            g.Set("CS", new PdfName("DeviceRGB"));
            pageDict.Set("Group", g);
        }

        internal static void ReplaceFileAtomically(string srcTempPath, string destPath)
        {
            if (File.Exists(destPath))
            {
                try
                {
                    File.Replace(srcTempPath, destPath, null, true);
                    return;
                }
                catch
                {
                    File.Copy(srcTempPath, destPath, true);
                    try { File.Delete(srcTempPath); } catch { }
                    return;
                }
            }
            File.Move(srcTempPath, destPath);
        }

        private static PdfVal AttachAnnotationOverlay(
            PdfObjectWriter writer,
            PdfDict resDict,
            PdfVal existingContents,
            PageAnnotations ann,
            double sliceVx0,
            double sliceVyTop,
            double sliceVyBot,
            double sliceOutW)
        {
            var ov = AnnotationRenderer.BuildPdfOverlay(ann, sliceVx0, sliceVyTop, sliceVyBot, sliceOutW);
            if (ov == null || ov.ContentStreamBytes == null || ov.ContentStreamBytes.Length == 0)
                return existingContents;

            if (ov.ExtGStates.Count > 0)
            {
                var gsDict = (resDict.Get("ExtGState") as PdfDict) ?? new PdfDict();
                foreach (var gs in ov.ExtGStates)
                {
                    var d = new PdfDict();
                    d.Set("Type", new PdfName("ExtGState"));
                    d.Set("ca", new PdfNum(gs.Opacity));
                    d.Set("CA", new PdfNum(gs.Opacity));
                    if (gs.Multiply) d.Set("BM", new PdfName("Multiply"));
                    gsDict.Set(gs.ResourceName, new PdfRef(writer.AddObject(d), 0));
                }
                resDict.Set("ExtGState", gsDict);
            }

            if (ov.Fonts.Count > 0)
            {
                var fDict = (resDict.Get("Font") as PdfDict) ?? new PdfDict();
                foreach (var f in ov.Fonts)
                {
                    var d = new PdfDict();
                    d.Set("Type", new PdfName("Font"));
                    d.Set("Subtype", new PdfName("Type1"));
                    d.Set("BaseFont", new PdfName(f.BaseFontName));
                    d.Set("Encoding", new PdfName("WinAnsiEncoding"));
                    fDict.Set(f.ResourceName, new PdfRef(writer.AddObject(d), 0));
                }
                resDict.Set("Font", fDict);
            }

            if (ov.Images.Count > 0)
            {
                var xDict = (resDict.Get("XObject") as PdfDict) ?? new PdfDict();
                foreach (var im in ov.Images)
                {
                    var aDict = new PdfDict();
                    aDict.Set("Type", new PdfName("XObject"));
                    aDict.Set("Subtype", new PdfName("Image"));
                    aDict.Set("Width", new PdfNum(im.PixelWidth));
                    aDict.Set("Height", new PdfNum(im.PixelHeight));
                    aDict.Set("ColorSpace", new PdfName("DeviceGray"));
                    aDict.Set("BitsPerComponent", new PdfNum(8));
                    aDict.Set("Filter", new PdfName("FlateDecode"));
                    aDict.Set("Length", new PdfNum(im.AlphaZlib.Length));
                    int alphaId = writer.AddObject(new PdfStream(aDict, im.AlphaZlib));

                    var iDict = new PdfDict();
                    iDict.Set("Type", new PdfName("XObject"));
                    iDict.Set("Subtype", new PdfName("Image"));
                    iDict.Set("Width", new PdfNum(im.PixelWidth));
                    iDict.Set("Height", new PdfNum(im.PixelHeight));
                    iDict.Set("ColorSpace", new PdfName("DeviceRGB"));
                    iDict.Set("BitsPerComponent", new PdfNum(8));
                    iDict.Set("Filter", new PdfName("FlateDecode"));
                    iDict.Set("SMask", new PdfRef(alphaId, 0));
                    iDict.Set("Length", new PdfNum(im.RgbZlib.Length));
                    int imgId = writer.AddObject(new PdfStream(iDict, im.RgbZlib));

                    xDict.Set(im.ResourceName, new PdfRef(imgId, 0));
                }
                resDict.Set("XObject", xDict);
            }

            var ovDict = new PdfDict();
            ovDict.Set("Length", new PdfNum(ov.ContentStreamBytes.Length));
            int ovId = writer.AddObject(new PdfStream(ovDict, ov.ContentStreamBytes));

            var arr = new PdfArray();
            if (existingContents != null) arr.Items.Add(existingContents);
            arr.Items.Add(new PdfRef(ovId, 0));
            return arr;
        }

        private static List<double> BuildCleanCuts(PageSplitSpec spec, double vh)
        {
            var cleanCuts = new List<double>();
            if (spec != null && spec.Cuts != null && spec.Cuts.Count > 0)
            {
                var indexed = new List<double>(spec.Cuts);
                bool alreadySorted = true;
                for (int i = 1; i < indexed.Count; i++)
                {
                    if (indexed[i] < indexed[i - 1]) { alreadySorted = false; break; }
                }
                if (!alreadySorted) indexed.Sort();
                for (int i = 0; i < indexed.Count; i++)
                {
                    double y = indexed[i];
                    if (y > 0.5 && y < vh - 0.5)
                    {
                        if (cleanCuts.Count == 0 || y - cleanCuts[cleanCuts.Count - 1] >= 0.5)
                            cleanCuts.Add(y);
                    }
                }
            }
            return cleanCuts;
        }

        private static void FillSliceSpecs(PageSplitSpec spec, int sliceCount, List<int> sliceRots, List<bool> sliceDels, List<CropInsets> sliceCrops)
        {
            for (int s = 0; s < sliceCount; s++)
            {
                int r = (spec != null && spec.SliceRotations != null && s < spec.SliceRotations.Count)
                    ? NormalizeExtraRot(spec.SliceRotations[s]) : 0;
                bool del = (spec != null && spec.SliceDeleted != null && s < spec.SliceDeleted.Count)
                    ? spec.SliceDeleted[s] : false;
                CropInsets cr = (spec != null && spec.SliceCrops != null && s < spec.SliceCrops.Count)
                    ? spec.SliceCrops[s] : new CropInsets();
                sliceRots.Add(r);
                sliceDels.Add(del);
                sliceCrops.Add(cr);
            }
        }

        private static int NormalizeExtraRot(int deg)
        {
            int r = ((deg % 360) + 360) % 360;
            if (r == 90 || r == 180 || r == 270) return r;
            return 0;
        }

        private static PdfArray MakeRect(double x0, double y0, double x1, double y1)
        {
            var a = new PdfArray();
            a.Items.Add(new PdfNum(x0));
            a.Items.Add(new PdfNum(y0));
            a.Items.Add(new PdfNum(x1));
            a.Items.Add(new PdfNum(y1));
            return a;
        }

        private sealed class PdfObjectWriter : IDisposable
        {
            private PdfDocumentReader _reader;
            private readonly List<PdfVal> _objects = new List<PdfVal>(); // index = objNum - 1
            private readonly Dictionary<PdfDocumentReader, Dictionary<int, int>> _objMapsByReader = new Dictionary<PdfDocumentReader, Dictionary<int, int>>();
            private Dictionary<int, int> _objMap;
            private readonly Dictionary<string, int> _streamHashMap = new Dictionary<string, int>(StringComparer.Ordinal);
            private readonly SHA256 _sha = SHA256.Create();
            public PdfCompressPreset CompressPreset = PdfCompressPreset.None;
            public PdfCompressCustomOptions CustomCompressOpts = null;
            public Dictionary<int, PdfStream> StreamOverrides = null;
            public int CurrentDocId = 0;

            public void Dispose()
            {
                _sha.Dispose();
            }

            public PdfObjectWriter(PdfDocumentReader reader)
            {
                if (reader != null) SetReader(reader);
            }

            public void SetReader(PdfDocumentReader reader)
            {
                _reader = reader;
                if (reader == null) { _objMap = null; return; }
                Dictionary<int, int> map;
                if (!_objMapsByReader.TryGetValue(reader, out map))
                {
                    map = new Dictionary<int, int>();
                    _objMapsByReader[reader] = map;
                }
                _objMap = map;
            }

            public static byte[] CompressZlibStatic(byte[] input)
            {
                return CompressZlib(input);
            }

            public int ReserveId()
            {
                _objects.Add(null);
                return _objects.Count;
            }

            public void SetObject(int id, PdfVal val)
            {
                _objects[id - 1] = val;
            }

            public int AddObject(PdfVal val)
            {
                int id = ReserveId();
                SetObject(id, val);
                return id;
            }

            public PdfVal CloneValue(PdfVal v)
            {
                return CloneValue(v, -1, false);
            }

            private PdfVal CloneValue(PdfVal v, int sourceObjId, bool isMaskStream)
            {
                if (v == null) return PdfNull.Instance;
                if (v is PdfRef)
                {
                    int oldId = ((PdfRef)v).ObjNum;
                    int newId;
                    if (_objMap.TryGetValue(oldId, out newId))
                        return new PdfRef(newId, 0);

                    newId = ReserveId();
                    _objMap[oldId] = newId;
                    PdfVal target = _reader.GetObject(oldId);
                    if (StreamOverrides != null && target is PdfStream)
                    {
                        PdfStream ov;
                        if (StreamOverrides.TryGetValue(oldId, out ov))
                        {
                            var ovDict = (PdfDict)CloneValue(ov.Dict, -1, isMaskStream);
                            ovDict.Set("Length", new PdfNum(ov.RawData.Length));
                            SetObject(newId, new PdfStream(ovDict, ov.RawData));
                            return new PdfRef(newId, 0);
                        }
                    }
                    if (!isMaskStream && CompressPreset != PdfCompressPreset.None && target is PdfStream)
                    {
                        var origStm = (PdfStream)target;
                        // Only deduplicate streams whose dict + data both match identically (never merge Form XObjects with different /Resources or images with different /ColorSpace/Decode/Width/Height/BPC!)
                        if (origStm.RawData.Length >= 512 && !origStm.Dict.ContainsKey("Resources") && !origStm.Dict.ContainsKey("SMask") && !origStm.Dict.ContainsKey("Mask") && !origStm.Dict.ContainsKey("ColorSpace") && !origStm.Dict.ContainsKey("DecodeParms"))
                        {
                            string hk = CurrentDocId + ":" + origStm.Dict.Order.Count + ":" + Convert.ToBase64String(_sha.ComputeHash(origStm.RawData));
                            var dHash = new StringBuilder();
                            foreach (var dk in origStm.Dict.Order)
                            {
                                if (dk == "Length") continue;
                                dHash.Append(dk).Append('=');
                                AppendDictValueSignature(dHash, origStm.Dict.Get(dk));
                                dHash.Append(';');
                            }
                            hk = hk + "|" + dHash.ToString();
                            int existingId;
                            if (_streamHashMap.TryGetValue(hk, out existingId))
                            {
                                _objMap[oldId] = existingId;
                                SetObject(newId, PdfNull.Instance);
                                return new PdfRef(existingId, 0);
                            }
                            _streamHashMap[hk] = newId;
                        }
                    }
                    SetObject(newId, CloneValue(target, oldId, isMaskStream));
                    return new PdfRef(newId, 0);
                }
                if (v is PdfDict)
                {
                    var src = (PdfDict)v;
                    var dst = new PdfDict();
                    foreach (var k in src.Order)
                    {
                        if (CompressPreset != PdfCompressPreset.None && (k == "Metadata" || k == "Thumb"))
                            continue;
                        bool childMask = isMaskStream || k == "SMask" || k == "Mask" || k == "G";
                        dst.Set(k, CloneValue(src.Get(k), -1, childMask));
                    }
                    return dst;
                }
                if (v is PdfArray)
                {
                    var src = (PdfArray)v;
                    var dst = new PdfArray();
                    foreach (var it in src.Items)
                        dst.Items.Add(CloneValue(it, -1, isMaskStream));
                    return dst;
                }
                if (v is PdfStream)
                {
                    var src = (PdfStream)v;
                    var dstDict = (PdfDict)CloneValue(src.Dict, -1, isMaskStream);
                    byte[] data = src.RawData;

                    if (CompressPreset != PdfCompressPreset.None)
                    {
                        string fltName = GetSingleFilterName(_reader, src.Dict);
                        var sub = _reader != null ? (_reader.Resolve(src.Dict.Get("Subtype")) as PdfName) : (src.Dict.Get("Subtype") as PdfName);
                        bool isImage = (sub != null && sub.Name == "Image");
                        bool isLossyPreset = (CompressPreset == PdfCompressPreset.Light || CompressPreset == PdfCompressPreset.Balanced ||
                                              CompressPreset == PdfCompressPreset.Medium || CompressPreset == PdfCompressPreset.Smallest);

                        // 1) Lossless Flate compression for uncompressed streams
                        if (string.IsNullOrEmpty(fltName) && data.Length > 256 && data.Length < 12 * 1024 * 1024)
                        {
                            byte[] z = CompressZlib(data);
                            if (z.Length + 24 < data.Length)
                            {
                                data = z;
                                dstDict.Set("Filter", new PdfName("FlateDecode"));
                            }
                        }
                        // 2) Lossy image optimization — NEVER touch /SMask, /Mask, or ExtGState /G soft-mask streams!
                        else if (!isMaskStream && isImage && isLossyPreset && data.Length > 8 * 1024 &&
                                 (fltName == "DCTDecode" || fltName == "JPXDecode" || (fltName == "FlateDecode" && data.Length > 16 * 1024)) &&
                                 IsSafeOpaqueCompressibleImage(src.Dict, _reader, fltName))
                        {
                            byte[] srcJpeg = null;
                            if (fltName == "DCTDecode")
                            {
                                srcJpeg = data;
                            }
                            else
                            {
                                string ck = CurrentDocId + ":" + sourceObjId;
                                bool canCache = (sourceObjId > 0 && CustomCompressOpts != null && CustomCompressOpts.DecodedImageCache != null);
                                if (canCache)
                                    CustomCompressOpts.DecodedImageCache.TryGetValue(ck, out srcJpeg);
                                if (srcJpeg == null)
                                {
                                    srcJpeg = DecodeImageStreamToInterimJpeg(src, _reader, fltName);
                                    if (srcJpeg != null && canCache)
                                        CustomCompressOpts.DecodedImageCache[ck] = srcJpeg;
                                }
                            }

                            if (srcJpeg != null)
                            {
                                int nw, nh;
                                int limitBytes = data.Length - 64;
                                byte[] reJpg = CustomCompressOpts != null
                                    ? ReencodeJpegCustomWithLimit(srcJpeg, CustomCompressOpts.JpegQuality, CustomCompressOpts.MaxImageDim, limitBytes, out nw, out nh)
                                    : ReencodeJpegForPreset(srcJpeg, CompressPreset, out nw, out nh);
                                if (reJpg != null && reJpg.Length < data.Length)
                                {
                                    data = reJpg;
                                    dstDict.Set("Width", new PdfNum(nw));
                                    dstDict.Set("Height", new PdfNum(nh));
                                    dstDict.Set("ColorSpace", new PdfName("DeviceRGB"));
                                    dstDict.Set("BitsPerComponent", new PdfNum(8));
                                    dstDict.Set("Filter", new PdfName("DCTDecode"));
                                    dstDict.Map.Remove("DecodeParms");
                                    dstDict.Order.Remove("DecodeParms");
                                }
                            }
                        }
                    }

                    dstDict.Set("Length", new PdfNum(data.Length));
                    return new PdfStream(dstDict, data);
                }
                return v;
            }

            public int AddUncutPage(PdfPageInfo p, int pagesRootId, int extraRot)
            {
                var d = new PdfDict();
                d.Set("Type", new PdfName("Page"));
                d.Set("Parent", new PdfRef(pagesRootId, 0));
                d.Set("MediaBox", MakeRect(p.MediaX0, p.MediaY0, p.MediaX1, p.MediaY1));
                d.Set("CropBox", MakeRect(p.CropX0, p.CropY0, p.CropX1, p.CropY1));
                int totalRot = NormalizeExtraRot(p.Rotate + extraRot);
                if (totalRot != 0) d.Set("Rotate", new PdfNum(totalRot));
                if (p.InheritedResources != null) d.Set("Resources", CloneValue(p.InheritedResources));
                if (p.Dict.ContainsKey("Contents")) d.Set("Contents", CloneValue(p.Dict.Get("Contents")));
                if (p.Dict.ContainsKey("Group")) d.Set("Group", CloneValue(p.Dict.Get("Group")));
                if (p.Dict.ContainsKey("UserUnit")) d.Set("UserUnit", CloneValue(p.Dict.Get("UserUnit")));
                return AddObject(d);
            }

            public int TryCreatePageFormXObject(PdfPageInfo p, out bool ok)
            {
                ok = false;
                var contentsRef = p.Dict.Get("Contents");
                var contentsResolved = _reader.Resolve(contentsRef);

                byte[] rawBytes;
                PdfVal filterVal = null;
                PdfVal parmsVal = null;

                if (contentsResolved == null || contentsResolved is PdfNull)
                {
                    rawBytes = new byte[0];
                }
                else if (contentsResolved is PdfStream)
                {
                    // Single stream: COPY RAW BYTES & FILTER UNTOUCHED (100% bit-for-bit lossless!)
                    var stm = (PdfStream)contentsResolved;
                    rawBytes = stm.RawData;
                    if (stm.Dict.ContainsKey("Filter")) filterVal = CloneValue(stm.Dict.Get("Filter"));
                    if (stm.Dict.ContainsKey("DecodeParms")) parmsVal = CloneValue(stm.Dict.Get("DecodeParms"));
                }
                else if (contentsResolved is PdfArray)
                {
                    var arr = (PdfArray)contentsResolved;
                    var streams = new List<PdfStream>();
                    foreach (var it in arr.Items)
                    {
                        var s = _reader.Resolve(it) as PdfStream;
                        if (s == null) continue;
                        if (!PdfDocumentReader.CanDecodeFilter(s, _reader))
                            return -1; // fallback to zero-decode array wrap
                        streams.Add(s);
                    }
                    if (streams.Count == 1)
                    {
                        rawBytes = streams[0].RawData;
                        if (streams[0].Dict.ContainsKey("Filter")) filterVal = CloneValue(streams[0].Dict.Get("Filter"));
                        if (streams[0].Dict.ContainsKey("DecodeParms")) parmsVal = CloneValue(streams[0].Dict.Get("DecodeParms"));
                    }
                    else
                    {
                        using (var joined = new MemoryStream())
                        {
                            foreach (var s in streams)
                            {
                                byte[] dec;
                                try { dec = _reader.DecodeStream(s); }
                                catch { return -1; }
                                joined.Write(dec, 0, dec.Length);
                                joined.WriteByte((byte)'\n');
                            }
                            rawBytes = CompressZlib(joined.ToArray());
                            filterVal = new PdfName("FlateDecode");
                        }
                    }
                }
                else
                {
                    return -1;
                }

                var fDict = new PdfDict();
                fDict.Set("Type", new PdfName("XObject"));
                fDict.Set("Subtype", new PdfName("Form"));
                fDict.Set("FormType", new PdfNum(1));
                fDict.Set("BBox", MakeRect(p.CropX0, p.CropY0, p.CropX1, p.CropY1));
                if (p.InheritedResources != null) fDict.Set("Resources", CloneValue(p.InheritedResources));
                if (p.Dict.ContainsKey("Group")) fDict.Set("Group", CloneValue(p.Dict.Get("Group")));
                if (filterVal != null) fDict.Set("Filter", filterVal);
                if (parmsVal != null) fDict.Set("DecodeParms", parmsVal);
                fDict.Set("Length", new PdfNum(rawBytes.Length));

                ok = true;
                return AddObject(new PdfStream(fDict, rawBytes));
            }

            private static void AppendDictValueSignature(StringBuilder sb, PdfVal val)
            {
                if (val == null || val is PdfNull) { sb.Append("null"); return; }
                if (val is PdfName) { sb.Append("N:").Append(((PdfName)val).Name); return; }
                if (val is PdfNum) { sb.Append("I:").Append(((PdfNum)val).Raw); return; }
                if (val is PdfBool) { sb.Append(((PdfBool)val).Value ? "B:1" : "B:0"); return; }
                if (val is PdfString) { sb.Append("S:").Append(Convert.ToBase64String(((PdfString)val).Bytes ?? new byte[0])); return; }
                if (val is PdfRef) { var r = (PdfRef)val; sb.Append("R:").Append(r.ObjNum).Append(',').Append(r.GenNum); return; }
                if (val is PdfArray)
                {
                    var a = (PdfArray)val;
                    sb.Append('[');
                    for (int i = 0; i < a.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        AppendDictValueSignature(sb, a[i]);
                    }
                    sb.Append(']');
                    return;
                }
                sb.Append(val.GetType().Name);
            }

            public int AddFallbackClippedPage(PdfPageInfo p, int pagesRootId, double outW, double outH, string matrixStr, int extraRot = 0,
                PageAnnotations ann = null, double sliceVx0 = 0, double sliceVyTop = 0, double sliceVyBot = 0, double sliceOutW = 0)
            {
                var d = new PdfDict();
                d.Set("Type", new PdfName("Page"));
                d.Set("Parent", new PdfRef(pagesRootId, 0));
                var mbox = MakeRect(0, 0, outW, outH);
                d.Set("MediaBox", mbox);
                d.Set("CropBox", mbox);
                int normRot = NormalizeExtraRot(extraRot);
                if (normRot != 0) d.Set("Rotate", new PdfNum(normRot));
                PdfDict resDict = p.InheritedResources != null ? (PdfDict)CloneValue(p.InheritedResources) : new PdfDict();
                d.Set("Resources", resDict);
                if (p.Dict.ContainsKey("Group")) d.Set("Group", CloneValue(p.Dict.Get("Group")));

                var contentArr = new PdfArray();
                byte[] preBytes = Encoding.ASCII.GetBytes(string.Format(CultureInfo.InvariantCulture,
                    "q\n0 0 {0:0.####} {1:0.####} re W n\n{2} cm\nq\n",
                    outW, outH, matrixStr));
                var preDict = new PdfDict();
                preDict.Set("Length", new PdfNum(preBytes.Length));
                contentArr.Items.Add(new PdfRef(AddObject(new PdfStream(preDict, preBytes)), 0));

                var orig = _reader.Resolve(p.Dict.Get("Contents"));
                if (orig is PdfArray)
                {
                    foreach (var it in ((PdfArray)orig).Items)
                        contentArr.Items.Add(CloneValue(it));
                }
                else if (p.Dict.ContainsKey("Contents"))
                {
                    contentArr.Items.Add(CloneValue(p.Dict.Get("Contents")));
                }

                byte[] postBytes = Encoding.ASCII.GetBytes("\nQ\nQ\n");
                var postDict = new PdfDict();
                postDict.Set("Length", new PdfNum(postBytes.Length));
                contentArr.Items.Add(new PdfRef(AddObject(new PdfStream(postDict, postBytes)), 0));

                if (ann != null && ann.HasAny)
                {
                    // Render annotation overlay inside its own isolated Form XObject so resource names never collide with page resources!
                    var ovRes = new PdfDict();
                    PdfVal ovRefVal = AttachAnnotationOverlay(this, ovRes, null, ann, sliceVx0, sliceVyTop, sliceVyBot, sliceOutW);
                    var ovArr = ovRefVal as PdfArray;
                    if (ovArr != null && ovArr.Count > 0)
                    {
                        var ovStmRef = ovArr[ovArr.Count - 1] as PdfRef;
                        if (ovStmRef != null)
                        {
                            var ovStm = _objects[ovStmRef.ObjNum - 1] as PdfStream;
                            if (ovStm != null)
                            {
                                ovStm.Dict.Set("Type", new PdfName("XObject"));
                                ovStm.Dict.Set("Subtype", new PdfName("Form"));
                                ovStm.Dict.Set("FormType", new PdfNum(1));
                                ovStm.Dict.Set("BBox", MakeRect(0, 0, outW, outH));
                                ovStm.Dict.Set("Resources", ovRes);

                                var xoDict = (_reader.Resolve(resDict.Get("XObject")) as PdfDict);
                                if (xoDict == null) xoDict = new PdfDict();
                                else
                                {
                                    var copyXo = new PdfDict();
                                    foreach (var k in xoDict.Order) copyXo.Set(k, xoDict.Get(k));
                                    xoDict = copyXo;
                                }
                                string ovName = "MZH_OV0";
                                int suffix = 0;
                                while (xoDict.ContainsKey(ovName)) { suffix++; ovName = "MZH_OV" + suffix; }
                                xoDict.Set(ovName, ovStmRef);
                                resDict.Set("XObject", xoDict);

                                byte[] doBytes = Encoding.ASCII.GetBytes("q\n/" + ovName + " Do\nQ\n");
                                var doDict = new PdfDict();
                                doDict.Set("Length", new PdfNum(doBytes.Length));
                                contentArr.Items.Add(new PdfRef(AddObject(new PdfStream(doDict, doBytes)), 0));
                                EnsureRgbTransparencyGroup(d);
                            }
                        }
                    }
                }

                d.Set("Contents", contentArr);
                return AddObject(d);
            }

            private static byte[] CompressZlib(byte[] input)
            {
                using (var ms = new MemoryStream())
                {
                    // Zlib header (CMF=0x78, FLG=0x9C default compression)
                    ms.WriteByte(0x78);
                    ms.WriteByte(0x9C);
                    using (var ds = new DeflateStream(ms, CompressionMode.Compress, true))
                    {
                        ds.Write(input, 0, input.Length);
                    }
                    uint adler = Adler32(input);
                    ms.WriteByte((byte)(adler >> 24));
                    ms.WriteByte((byte)(adler >> 16));
                    ms.WriteByte((byte)(adler >> 8));
                    ms.WriteByte((byte)adler);
                    return ms.ToArray();
                }
            }

            private static uint Adler32(byte[] data)
            {
                const uint MOD = 65521;
                uint s1 = 1, s2 = 0;
                for (int i = 0; i < data.Length; i++)
                {
                    s1 = (s1 + data[i]) % MOD;
                    s2 = (s2 + s1) % MOD;
                }
                return (s2 << 16) | s1;
            }

            public void WriteToFile(string path, int catalogId, string version)
            {
                using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                {
                    WriteToStream(fs, catalogId, version);
                }
            }

            public void WriteToStream(Stream fs, int catalogId, string version)
            {
                    WriteAscii(fs, "%PDF-" + version + "\n%\xE2\xE3\xCF\xD3\n");
                    var offsets = new long[_objects.Count];

                    for (int i = 0; i < _objects.Count; i++)
                    {
                        offsets[i] = fs.Position;
                        WriteAscii(fs, (i + 1).ToString(CultureInfo.InvariantCulture) + " 0 obj\n");
                        WriteVal(fs, _objects[i] ?? PdfNull.Instance);
                        WriteAscii(fs, "\nendobj\n");
                    }

                    long xrefPos = fs.Position;
                    WriteAscii(fs, "xref\n0 " + (_objects.Count + 1).ToString(CultureInfo.InvariantCulture) + "\n");
                    WriteAscii(fs, "0000000000 65535 f \n");
                    for (int i = 0; i < offsets.Length; i++)
                    {
                        WriteAscii(fs, offsets[i].ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");
                    }

                    WriteAscii(fs, "trailer\n<< /Size " + (_objects.Count + 1).ToString(CultureInfo.InvariantCulture) +
                                   " /Root " + catalogId.ToString(CultureInfo.InvariantCulture) + " 0 R >>\n" +
                                   "startxref\n" + xrefPos.ToString(CultureInfo.InvariantCulture) + "\n%%EOF\n");
            }

            private static void WriteVal(Stream s, PdfVal v)
            {
                if (v is PdfNull) WriteAscii(s, "null");
                else if (v is PdfBool) WriteAscii(s, ((PdfBool)v).Value ? "true" : "false");
                else if (v is PdfNum) WriteAscii(s, ((PdfNum)v).Raw);
                else if (v is PdfRef)
                {
                    var r = (PdfRef)v;
                    WriteAscii(s, r.ObjNum.ToString(CultureInfo.InvariantCulture) + " " +
                                  r.GenNum.ToString(CultureInfo.InvariantCulture) + " R");
                }
                else if (v is PdfName) WriteName(s, ((PdfName)v).Name);
                else if (v is PdfString) WriteString(s, (PdfString)v);
                else if (v is PdfArray)
                {
                    var a = (PdfArray)v;
                    s.WriteByte((byte)'[');
                    for (int i = 0; i < a.Count; i++)
                    {
                        if (i > 0) s.WriteByte((byte)' ');
                        WriteVal(s, a[i]);
                    }
                    s.WriteByte((byte)']');
                }
                else if (v is PdfDict)
                {
                    WriteDict(s, (PdfDict)v);
                }
                else if (v is PdfStream)
                {
                    var stm = (PdfStream)v;
                    stm.Dict.Set("Length", new PdfNum(stm.RawData.Length));
                    WriteDict(s, stm.Dict);
                    WriteAscii(s, "\nstream\n");
                    if (stm.RawData.Length > 0) s.Write(stm.RawData, 0, stm.RawData.Length);
                    WriteAscii(s, "\nendstream");
                }
            }

            private static void WriteDict(Stream s, PdfDict d)
            {
                WriteAscii(s, "<<");
                foreach (var k in d.Order)
                {
                    s.WriteByte((byte)' ');
                    WriteName(s, k);
                    s.WriteByte((byte)' ');
                    WriteVal(s, d.Map[k]);
                }
                WriteAscii(s, " >>");
            }

            private static void WriteName(Stream s, string name)
            {
                s.WriteByte((byte)'/');
                byte[] bytes = Latin1.GetBytes(name);
                foreach (byte b in bytes)
                {
                    if (b < 33 || b > 126 || b == '#' || b == '/' || b == '(' || b == ')' ||
                        b == '<' || b == '>' || b == '[' || b == ']' || b == '{' || b == '}' || b == '%')
                    {
                        WriteAscii(s, "#" + b.ToString("X2"));
                    }
                    else
                    {
                        s.WriteByte(b);
                    }
                }
            }

            private static void WriteString(Stream s, PdfString ps)
            {
                if (ps.IsHex)
                {
                    s.WriteByte((byte)'<');
                    for (int i = 0; i < ps.Bytes.Length; i++)
                        WriteAscii(s, ps.Bytes[i].ToString("X2"));
                    s.WriteByte((byte)'>');
                }
                else
                {
                    s.WriteByte((byte)'(');
                    foreach (byte b in ps.Bytes)
                    {
                        if (b == '(' || b == ')' || b == '\\') { s.WriteByte((byte)'\\'); s.WriteByte(b); }
                        else if (b == '\r') { WriteAscii(s, "\\r"); }
                        else if (b == '\n') { WriteAscii(s, "\\n"); }
                        else s.WriteByte(b);
                    }
                    s.WriteByte((byte)')');
                }
            }

            private static void WriteAscii(Stream s, string text)
            {
                byte[] bytes = Latin1.GetBytes(text);
                s.Write(bytes, 0, bytes.Length);
            }
        }
    }
}
