using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace PdfSplitApp
{
    /// <summary>
    /// Fast, zero-dependency, multi-threaded ISO/IEC 15444-1 (JPEG 2000 Part-1) decoder
    /// used strictly to accelerate in-memory screen/print previews of /JPXDecode PDF images.
    /// Original PDF bytes remain 100% untouched for lossless saving/splitting.
    /// Returns false cleanly on unsupported Part-2/exotic codestreams so callers fall back to WinRT.
    /// </summary>
    internal static class FastJpxDecoder
    {
        public sealed class DecodedImage
        {
            public int Width;
            public int Height;
            public int Components; // 1 (Gray8) or 3 (RGB24 packed)
            public byte[] Pixels;
        }

        // ISO/IEC 15444-1 Table C.2 — MQ probability estimation state machine
        private static readonly uint[] Qe = {
            0x5601, 0x3401, 0x1801, 0x0AC1, 0x0521, 0x0221, 0x5601, 0x5401,
            0x4801, 0x3801, 0x3001, 0x2401, 0x1C01, 0x1601, 0x5601, 0x5401,
            0x5101, 0x4801, 0x3801, 0x3401, 0x3001, 0x2801, 0x2401, 0x2201,
            0x1C01, 0x1801, 0x1601, 0x1401, 0x1201, 0x1101, 0x0AC1, 0x09C1,
            0x08A1, 0x0521, 0x0441, 0x02A1, 0x0221, 0x0141, 0x0111, 0x0085,
            0x0049, 0x0025, 0x0015, 0x0009, 0x0005, 0x0001, 0x5601
        };
        private static readonly byte[] NMPS = {
            1, 2, 3, 4, 5, 38, 7, 8, 9, 10, 11, 12, 13, 29, 15, 16,
            17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32,
            33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 45, 46
        };
        private static readonly byte[] NLPS = {
            1, 6, 9, 12, 29, 33, 6, 14, 14, 14, 17, 18, 20, 21, 14, 14,
            15, 16, 17, 18, 19, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29,
            30, 31, 32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 46
        };
        private static readonly byte[] SWITCH = {
            1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 1, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0
        };

        private static readonly byte[] LutZcLH = new byte[256];
        private static readonly byte[] LutZcHL = new byte[256];
        private static readonly byte[] LutZcHH = new byte[256];
        private static readonly byte[] LutSc = new byte[256];

        static FastJpxDecoder()
        {
            for (int m = 0; m < 256; m++)
            {
                int nw = (m >> 0) & 1;
                int n  = (m >> 1) & 1;
                int ne = (m >> 2) & 1;
                int w  = (m >> 3) & 1;
                int e  = (m >> 4) & 1;
                int sw = (m >> 5) & 1;
                int s  = (m >> 6) & 1;
                int se = (m >> 7) & 1;
                int h = w + e;
                int v = n + s;
                int d = nw + ne + sw + se;

                LutZcLH[m] = CalcZcHV(h, v, d);
                LutZcHL[m] = CalcZcHV(v, h, d);
                int hv = h + v;
                byte zhh;
                if (d == 0) zhh = (hv == 0) ? (byte)0 : (hv == 1 ? (byte)1 : (byte)2);
                else if (d == 1) zhh = (hv == 0) ? (byte)3 : (hv == 1 ? (byte)4 : (byte)5);
                else if (d == 2) zhh = (hv == 0) ? (byte)6 : (byte)7;
                else zhh = 8;
                LutZcHH[m] = zhh;
            }

            for (int k = 0; k < 256; k++)
            {
                int ws = (k >> 0) & 1, es = (k >> 1) & 1, ns = (k >> 2) & 1, ss = (k >> 3) & 1;
                int wn = (k >> 4) & 1, en = (k >> 5) & 1, nn = (k >> 6) & 1, sn = (k >> 7) & 1;
                int hc = ws * (wn != 0 ? -1 : 1) + es * (en != 0 ? -1 : 1);
                int vc = ns * (nn != 0 ? -1 : 1) + ss * (sn != 0 ? -1 : 1);
                if (hc > 1) hc = 1; else if (hc < -1) hc = -1;
                if (vc > 1) vc = 1; else if (vc < -1) vc = -1;

                int ctx, xor;
                if (hc == 0)
                {
                    if (vc == 0) { ctx = 9; xor = 0; }
                    else if (vc > 0) { ctx = 10; xor = 0; }
                    else { ctx = 10; xor = 1; }
                }
                else if (hc > 0)
                {
                    if (vc < 0) { ctx = 11; xor = 0; }
                    else if (vc == 0) { ctx = 12; xor = 0; }
                    else { ctx = 13; xor = 0; }
                }
                else
                {
                    if (vc > 0) { ctx = 11; xor = 1; }
                    else if (vc == 0) { ctx = 12; xor = 1; }
                    else { ctx = 13; xor = 1; }
                }
                LutSc[k] = (byte)((ctx << 1) | xor);
            }
        }

        private static byte CalcZcHV(int h, int v, int d)
        {
            if (h == 2) return 8;
            if (h == 1)
            {
                if (v >= 1) return 7;
                if (d >= 1) return 6;
                return 5;
            }
            if (v == 2) return 4;
            if (v == 1) return 3;
            if (d >= 2) return 2;
            if (d == 1) return 1;
            return 0;
        }

        private static int ReadU16BE(byte[] b, int o) { return (b[o] << 8) | b[o + 1]; }
        private static int ReadU32BE(byte[] b, int o) { return (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3]; }
        private static uint ReadU32BEU(byte[] b, int o) { return ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3]; }
        private static int CeilDiv(int a, int b) { return a >= 0 ? (int)(((long)a + b - 1) / b) : a / b; }
        private static long CeilDivL(long a, long b) { return a >= 0 ? (a + b - 1) / b : a / b; }
        private static int CeilDivPow2(int a, int s)
        {
            if (s <= 0) return a;
            if (a >= 0) return (a + (1 << s) - 1) >> s;
            return -((-a) >> s);
        }
        private static int FloorLog2(int v)
        {
            int r = 0;
            while (v > 1) { v >>= 1; r++; }
            return r;
        }

        private sealed class CompCoding
        {
            public int Scod;
            public int Prog;
            public int NumLayers;
            public int Mct;
            public int NumDecomp;
            public int CbW;
            public int CbH;
            public int CbStyle;
            public int Xform; // 0 = 9-7, 1 = 5-3
            public int[] PPx;
            public int[] PPy;
            public int QuantStyle;
            public int GuardBits;
            public int[] Exp;
            public int[] Mant;

            public CompCoding Clone()
            {
                var c = new CompCoding();
                c.Scod = Scod; c.Prog = Prog; c.NumLayers = NumLayers; c.Mct = Mct;
                c.NumDecomp = NumDecomp; c.CbW = CbW; c.CbH = CbH; c.CbStyle = CbStyle; c.Xform = Xform;
                c.PPx = PPx != null ? (int[])PPx.Clone() : null;
                c.PPy = PPy != null ? (int[])PPy.Clone() : null;
                c.QuantStyle = QuantStyle; c.GuardBits = GuardBits;
                c.Exp = Exp != null ? (int[])Exp.Clone() : null;
                c.Mant = Mant != null ? (int[])Mant.Clone() : null;
                return c;
            }
        }

        private sealed class TilePart
        {
            public int DataStart;
            public int DataEnd;
            public int TpSot;
        }

        private struct SegSlice
        {
            public int Offset;
            public int Length;
        }

        private sealed class TileScratch
        {
            public readonly MqDecoder Mq = new MqDecoder();
            public int[] CbData;
            public byte[] FlagsBuf;
            public byte[] NSigBuf;
            public byte[] ConcatBuf;
            public byte[] TileBuf;
            public int[][] IntComps;
            public float[][] FltComps;
            public int[] LineI;
            public int[] TmpI;
            public float[] LineF;
            public float[] TmpF;
            public float[] VertF;
            public int[] VertI;
            public readonly List<CodeBlock> ContribBlocks = new List<CodeBlock>(64);
            public readonly List<int> ContribLens = new List<int>(64);

            public void EnsureCb(int cbW, int cbH)
            {
                int n = cbW * cbH;
                if (CbData == null || CbData.Length < n) CbData = new int[n];
                int fn = (cbW + 2) * (cbH + 2);
                if (FlagsBuf == null || FlagsBuf.Length < fn)
                {
                    FlagsBuf = new byte[fn];
                    NSigBuf = new byte[fn];
                }
            }

            public void EnsureTile(int csiz, int tw, int th, bool needInt, bool needFlt)
            {
                int n = tw * th;
                int md = Math.Max(tw, th);
                if (needInt)
                {
                    if (IntComps == null || IntComps.Length < csiz) IntComps = new int[csiz][];
                    for (int c = 0; c < csiz; c++)
                        if (IntComps[c] == null || IntComps[c].Length < n) IntComps[c] = new int[n];
                    if (LineI == null || LineI.Length < md) { LineI = new int[md]; TmpI = new int[md]; }
                    if (VertI == null || VertI.Length < n) VertI = new int[n];
                }
                if (needFlt)
                {
                    if (FltComps == null || FltComps.Length < csiz) FltComps = new float[csiz][];
                    for (int c = 0; c < csiz; c++)
                        if (FltComps[c] == null || FltComps[c].Length < n) FltComps[c] = new float[n];
                    if (LineF == null || LineF.Length < md) { LineF = new float[md]; TmpF = new float[md]; }
                    if (VertF == null || VertF.Length < n) VertF = new float[n];
                }
            }
        }

        public static bool TryDecode(byte[] input, out DecodedImage result)
        {
            result = null;
            if (input == null || input.Length < 24) return false;

            try
            {
                int csStart = -1;
                int csEnd = input.Length;
                if (input[0] == 0xFF && input[1] == 0x4F)
                {
                    csStart = 0;
                }
                else
                {
                    if (input.Length < 12 || input[0] != 0x00 || input[1] != 0x00 || input[2] != 0x00 || input[3] != 0x0C ||
                        input[4] != 'j' || input[5] != 'P' || input[6] != ' ' || input[7] != ' ')
                        return false;
                    int pos = 0;
                    while (pos + 8 <= input.Length)
                    {
                        uint ulen = (uint)ReadU32BE(input, pos);
                        int hdr = 8;
                        long blen;
                        if (ulen == 1)
                        {
                            if (pos + 16 > input.Length) return false;
                            long hi = (uint)ReadU32BE(input, pos + 8);
                            long lo = (uint)ReadU32BE(input, pos + 12);
                            blen = (hi << 32) | lo;
                            hdr = 16;
                        }
                        else if (ulen == 0)
                        {
                            blen = input.Length - pos;
                        }
                        else
                        {
                            blen = ulen;
                        }
                        if (blen < hdr || pos + blen > input.Length) return false;
                        byte b0 = input[pos + 4], b1 = input[pos + 5], b2 = input[pos + 6], b3 = input[pos + 7];
                        if (b0 == 'j' && b1 == 'p' && b2 == '2' && b3 == 'h')
                        {
                            // Strictly verify JP2 header boxes: reject palette, sYCC, ICC, or non-identity cdef!
                            int hp = pos + hdr;
                            int hEnd = (int)(pos + blen);
                            bool hasIhdr = false;
                            while (hp + 8 <= hEnd)
                            {
                                uint hulen = ReadU32BEU(input, hp);
                                int hhdr = 8;
                                long hblen;
                                if (hulen == 1)
                                {
                                    if (hp + 16 > hEnd) return false;
                                    hblen = ((long)ReadU32BEU(input, hp + 8) << 32) | ReadU32BEU(input, hp + 12);
                                    hhdr = 16;
                                }
                                else if (hulen == 0) hblen = hEnd - hp;
                                else hblen = hulen;
                                if (hblen < hhdr || hp + hblen > hEnd) return false;
                                int hbData = hp + hhdr;
                                int hbLen = (int)hblen - hhdr;
                                byte s0 = input[hp + 4], s1 = input[hp + 5], s2 = input[hp + 6], s3 = input[hp + 7];
                                if (s0 == 'i' && s1 == 'h' && s2 == 'd' && s3 == 'r')
                                {
                                    if (hbLen < 14) return false;
                                    int nc = ReadU16BE(input, hbData + 8);
                                    int bpc = input[hbData + 10];
                                    int unkC = input[hbData + 12];
                                    // ISO/IEC 15444-1: UnkC=1 is valid and standard in PDF-embedded JP2 streams (color space comes from colr / PDF /ColorSpace).
                                    if ((nc != 1 && nc != 3) || bpc != 7 || (unkC != 0 && unkC != 1)) return false;
                                    hasIhdr = true;
                                }
                                else if (s0 == 'p' && s1 == 'c' && s2 == 'l' && s3 == 'r') return false;
                                else if (s0 == 'c' && s1 == 'm' && s2 == 'a' && s3 == 'p') return false;
                                else if (s0 == 'c' && s1 == 'o' && s2 == 'l' && s3 == 'r')
                                {
                                    if (hbLen < 7) return false;
                                    int meth = input[hbData];
                                    if (meth != 1) return false;
                                    uint enumCs = ReadU32BEU(input, hbData + 3);
                                    if (enumCs != 16u && enumCs != 17u) return false;
                                }
                                else if (s0 == 'c' && s1 == 'd' && s2 == 'e' && s3 == 'f')
                                {
                                    if (hbLen < 2) return false;
                                    int nch = ReadU16BE(input, hbData);
                                    if (hbLen < 2 + nch * 6) return false;
                                    for (int ci = 0; ci < nch; ci++)
                                    {
                                        int cn = ReadU16BE(input, hbData + 2 + ci * 6);
                                        int typ = ReadU16BE(input, hbData + 4 + ci * 6);
                                        int asoc = ReadU16BE(input, hbData + 6 + ci * 6);
                                        if (typ != 0 || cn != ci || asoc != ci + 1) return false;
                                    }
                                }
                                hp += (int)hblen;
                            }
                            if (!hasIhdr) return false;
                        }
                        if (b0 == 'j' && b1 == 'p' && b2 == '2' && b3 == 'c')
                        {
                            csStart = pos + hdr;
                            csEnd = (int)(pos + blen);
                            break;
                        }
                        pos += (int)blen;
                    }
                }

                if (csStart < 0 || csStart + 2 > csEnd || input[csStart] != 0xFF || input[csStart + 1] != 0x4F)
                    return false;

                int p = csStart + 2;
                int xsiz = 0, ysiz = 0, xosiz = 0, yosiz = 0;
                int xtsiz = 0, ytsiz = 0, xtosiz = 0, ytosiz = 0;
                int csiz = 0;
                bool hasSiz = false, hasCod = false, hasQcd = false;
                var defaultCod = new CompCoding();
                CompCoding[] compCod = null;
                var compCocOverride = new Dictionary<int, CompCoding>();
                var compQccOverride = new Dictionary<int, int[]>();

                while (p + 2 <= csEnd)
                {
                    int mk = ReadU16BE(input, p);
                    if (mk == 0xFF90) break;
                    if (mk == 0xFFD9) return false;
                    if (p + 4 > csEnd) return false;
                    int ml = ReadU16BE(input, p + 2);
                    if (ml < 2 || p + 2 + ml > csEnd) return false;
                    int ms = p + 4;

                    if (mk == 0xFF51)
                    {
                        if (ml < 38) return false;
                        uint uXsiz = ReadU32BEU(input, ms + 2);
                        uint uYsiz = ReadU32BEU(input, ms + 6);
                        uint uXosiz = ReadU32BEU(input, ms + 10);
                        uint uYosiz = ReadU32BEU(input, ms + 14);
                        uint uXtsiz = ReadU32BEU(input, ms + 18);
                        uint uYtsiz = ReadU32BEU(input, ms + 22);
                        uint uXtosiz = ReadU32BEU(input, ms + 26);
                        uint uYtosiz = ReadU32BEU(input, ms + 30);
                        if (uXsiz > int.MaxValue || uYsiz > int.MaxValue || uXosiz > int.MaxValue || uYosiz > int.MaxValue ||
                            uXtsiz == 0 || uYtsiz == 0 || uXtsiz > int.MaxValue || uYtsiz > int.MaxValue ||
                            uXtosiz > int.MaxValue || uYtosiz > int.MaxValue)
                            return false;
                        xsiz = (int)uXsiz; ysiz = (int)uYsiz; xosiz = (int)uXosiz; yosiz = (int)uYosiz;
                        xtsiz = (int)uXtsiz; ytsiz = (int)uYtsiz; xtosiz = (int)uXtosiz; ytosiz = (int)uYtosiz;
                        if (xtosiz > xosiz || xosiz >= xsiz || (long)xtosiz + xtsiz <= xosiz) return false;
                        if (ytosiz > yosiz || yosiz >= ysiz || (long)ytosiz + ytsiz <= yosiz) return false;
                        csiz = ReadU16BE(input, ms + 34);
                        if (csiz != 1 && csiz != 3) return false;
                        if (ml < 38 + csiz * 3) return false;
                        for (int c = 0; c < csiz; c++)
                        {
                            int ss = input[ms + 36 + c * 3];
                            int xr = input[ms + 37 + c * 3];
                            int yr = input[ms + 38 + c * 3];
                            int bpc = (ss & 0x7F) + 1;
                            bool isSigned = (ss & 0x80) != 0;
                            if (bpc != 8 || isSigned || xr != 1 || yr != 1) return false;
                        }
                        int imgW = xsiz - xosiz;
                        int imgH = ysiz - yosiz;
                        if (imgW <= 0 || imgH <= 0 || xtsiz <= 0 || ytsiz <= 0) return false;
                        if ((long)imgW * imgH > 64L * 1024L * 1024L) return false;
                        hasSiz = true;
                    }
                    else if (mk == 0xFF52)
                    {
                        if (ml < 12) return false;
                        int scod = input[ms];
                        int prog = input[ms + 1];
                        int layers = ReadU16BE(input, ms + 2);
                        int mct = input[ms + 4];
                        int nDec = input[ms + 5];
                        int cbW = 1 << ((input[ms + 6] & 0x0F) + 2);
                        int cbH = 1 << ((input[ms + 7] & 0x0F) + 2);
                        int cbStyle = input[ms + 8];
                        int xform = input[ms + 9];
                        if (nDec < 0 || nDec > 10 || layers <= 0 || layers > 256) return false;
                        if (cbStyle != 0 || (xform != 0 && xform != 1)) return false;
                        if (prog < 0 || prog > 4) return false;
                        if (cbW > 256 || cbH > 256) return false;
                        var ppx = new int[nDec + 1];
                        var ppy = new int[nDec + 1];
                        if ((scod & 0x01) != 0)
                        {
                            if (ml < 12 + nDec + 1) return false;
                            for (int r = 0; r <= nDec; r++)
                            {
                                int pb = input[ms + 10 + r];
                                ppx[r] = pb & 0x0F;
                                ppy[r] = (pb >> 4) & 0x0F;
                            }
                        }
                        else
                        {
                            for (int r = 0; r <= nDec; r++) { ppx[r] = 15; ppy[r] = 15; }
                        }
                        defaultCod.Scod = scod;
                        defaultCod.Prog = prog;
                        defaultCod.NumLayers = layers;
                        defaultCod.Mct = mct;
                        defaultCod.NumDecomp = nDec;
                        defaultCod.CbW = cbW;
                        defaultCod.CbH = cbH;
                        defaultCod.CbStyle = cbStyle;
                        defaultCod.Xform = xform;
                        defaultCod.PPx = ppx;
                        defaultCod.PPy = ppy;
                        hasCod = true;
                    }
                    else if (mk == 0xFF5C)
                    {
                        if (!ParseQuant(input, ms, ml - 2, out defaultCod.QuantStyle, out defaultCod.GuardBits, out defaultCod.Exp, out defaultCod.Mant))
                            return false;
                        hasQcd = true;
                    }
                    else if (mk == 0xFF53)
                    {
                        int off = (csiz < 257) ? 1 : 2;
                        if (ml < off + 8) return false;
                        int cIdx = (csiz < 257) ? input[ms] : ReadU16BE(input, ms);
                        var oc = defaultCod.Clone();
                        oc.Scod = input[ms + off];
                        oc.NumDecomp = input[ms + off + 1];
                        oc.CbW = 1 << ((input[ms + off + 2] & 0x0F) + 2);
                        oc.CbH = 1 << ((input[ms + off + 3] & 0x0F) + 2);
                        oc.CbStyle = input[ms + off + 4];
                        oc.Xform = input[ms + off + 5];
                        if (oc.CbStyle != 0 || oc.NumDecomp > 10 || (oc.Xform != 0 && oc.Xform != 1)) return false;
                        if (oc.CbW > 256 || oc.CbH > 256) return false;
                        oc.PPx = new int[oc.NumDecomp + 1];
                        oc.PPy = new int[oc.NumDecomp + 1];
                        if ((oc.Scod & 0x01) != 0)
                        {
                            if (ml < off + 8 + oc.NumDecomp + 1) return false;
                            for (int r = 0; r <= oc.NumDecomp; r++)
                            {
                                int pb = input[ms + off + 6 + r];
                                oc.PPx[r] = pb & 0x0F;
                                oc.PPy[r] = (pb >> 4) & 0x0F;
                            }
                        }
                        else
                        {
                            for (int r = 0; r <= oc.NumDecomp; r++) { oc.PPx[r] = 15; oc.PPy[r] = 15; }
                        }
                        compCocOverride[cIdx] = oc;
                    }
                    else if (mk == 0xFF5D)
                    {
                        int off = (csiz < 257) ? 1 : 2;
                        if (ml < off + 3) return false;
                        int cIdx = (csiz < 257) ? input[ms] : ReadU16BE(input, ms);
                        int qs, gb; int[] ex, mn;
                        if (!ParseQuant(input, ms + off, ml - 2 - off, out qs, out gb, out ex, out mn)) return false;
                        var packed = new int[2 + ex.Length + mn.Length];
                        packed[0] = qs; packed[1] = gb;
                        Array.Copy(ex, 0, packed, 2, ex.Length);
                        Array.Copy(mn, 0, packed, 2 + ex.Length, mn.Length);
                        compQccOverride[cIdx] = packed;
                    }
                    else if (mk == 0xFF64)
                    {
                    }
                    else if (mk == 0xFF5F || mk == 0xFF60 || mk == 0xFF61 || mk == 0xFF5E)
                    {
                        return false;
                    }

                    p += 2 + ml;
                }

                if (!hasSiz || !hasCod || !hasQcd) return false;
                if (defaultCod.Mct != 0 && csiz != 3) return false;

                compCod = new CompCoding[csiz];
                for (int c = 0; c < csiz; c++)
                {
                    CompCoding cc;
                    if (compCocOverride.TryGetValue(c, out cc))
                    {
                        cc = cc.Clone();
                        cc.Prog = defaultCod.Prog;
                        cc.NumLayers = defaultCod.NumLayers;
                        cc.Mct = defaultCod.Mct;
                        cc.QuantStyle = defaultCod.QuantStyle;
                        cc.GuardBits = defaultCod.GuardBits;
                        cc.Exp = (int[])defaultCod.Exp.Clone();
                        cc.Mant = (int[])defaultCod.Mant.Clone();
                    }
                    else cc = defaultCod.Clone();

                    int[] qp;
                    if (compQccOverride.TryGetValue(c, out qp))
                    {
                        cc.QuantStyle = qp[0];
                        cc.GuardBits = qp[1];
                        int n = (qp.Length - 2) / 2;
                        cc.Exp = new int[n];
                        cc.Mant = new int[n];
                        Array.Copy(qp, 2, cc.Exp, 0, n);
                        Array.Copy(qp, 2 + n, cc.Mant, 0, n);
                    }
                    if ((cc.QuantStyle == 0 || cc.QuantStyle == 2) && (cc.Exp == null || cc.Exp.Length < 1 + 3 * cc.NumDecomp))
                        return false;
                    compCod[c] = cc;
                }

                if (defaultCod.Mct != 0 && csiz == 3)
                {
                    if (compCod[0].Xform != compCod[1].Xform || compCod[0].Xform != compCod[2].Xform)
                        return false;
                }

                long ntxL = CeilDivL((long)xsiz - xtosiz, xtsiz);
                long ntyL = CeilDivL((long)ysiz - ytosiz, ytsiz);
                long ntL = ntxL * ntyL;
                if (ntxL <= 0 || ntyL <= 0 || ntL <= 0 || ntL > 65536) return false;
                int numTilesX = (int)ntxL;
                int numTilesY = (int)ntyL;
                int numTiles = (int)ntL;

                var tileParts = new List<TilePart>[numTiles];
                for (int i = 0; i < numTiles; i++) tileParts[i] = new List<TilePart>(6);

                while (p + 2 <= csEnd)
                {
                    int mk = ReadU16BE(input, p);
                    if (mk == 0xFFD9) break;
                    if (mk != 0xFF90) return false;
                    if (p + 12 > csEnd) return false;
                    int lsot = ReadU16BE(input, p + 2);
                    if (lsot != 10) return false;
                    int isot = ReadU16BE(input, p + 4);
                    int psot = ReadU32BE(input, p + 6);
                    int tpsot = input[p + 10];
                    if (isot < 0 || isot >= numTiles) return false;

                    int tpEnd = (psot == 0) ? csEnd : p + psot;
                    if (tpEnd <= p + 12 || tpEnd > csEnd) return false;

                    int q = p + 12;
                    bool foundSod = false;
                    while (q + 2 <= tpEnd)
                    {
                        int tmk = ReadU16BE(input, q);
                        if (tmk == 0xFF93) { q += 2; foundSod = true; break; }
                        if (q + 4 > tpEnd) return false;
                        int tml = ReadU16BE(input, q + 2);
                        if (tml < 2 || q + 2 + tml > tpEnd) return false;
                        if (tmk == 0xFF64 || tmk == 0xFF58) { }
                        else return false;
                        q += 2 + tml;
                    }
                    if (!foundSod || q > tpEnd) return false;

                    tileParts[isot].Add(new TilePart { DataStart = q, DataEnd = tpEnd, TpSot = tpsot });
                    p = tpEnd;
                }

                int outW = xsiz - xosiz;
                int outH = ysiz - yosiz;
                byte[] pixels = new byte[outW * outH * csiz];

                Func<int, TileScratch, bool> decodeOne = (tileIdx, sc) =>
                {
                    int tx = tileIdx % numTilesX;
                    int ty = tileIdx / numTilesX;
                    int tx0 = (int)Math.Max((long)xtosiz + (long)tx * xtsiz, xosiz);
                    int ty0 = (int)Math.Max((long)ytosiz + (long)ty * ytsiz, yosiz);
                    int tx1 = (int)Math.Min((long)xtosiz + (long)(tx + 1) * xtsiz, xsiz);
                    int ty1 = (int)Math.Min((long)ytosiz + (long)(ty + 1) * ytsiz, ysiz);
                    int tw = tx1 - tx0;
                    int th = ty1 - ty0;
                    if (tw <= 0 || th <= 0) return true;

                    var parts = tileParts[tileIdx];
                    if (parts.Count == 0) return true;

                    byte[] srcBuf;
                    int srcOff, srcLen;
                    if (parts.Count == 1)
                    {
                        srcBuf = input;
                        srcOff = parts[0].DataStart;
                        srcLen = parts[0].DataEnd - parts[0].DataStart;
                    }
                    else
                    {
                        bool sorted = true;
                        for (int i = 1; i < parts.Count; i++)
                            if (parts[i].TpSot < parts[i - 1].TpSot) { sorted = false; break; }
                        if (!sorted) parts.Sort((a, b) => a.TpSot.CompareTo(b.TpSot));

                        int total = 0;
                        for (int i = 0; i < parts.Count; i++) total += (parts[i].DataEnd - parts[i].DataStart);
                        if (sc.TileBuf == null || sc.TileBuf.Length < total)
                            sc.TileBuf = new byte[Math.Max(total, 16384)];
                        int off = 0;
                        for (int i = 0; i < parts.Count; i++)
                        {
                            int len = parts[i].DataEnd - parts[i].DataStart;
                            Buffer.BlockCopy(input, parts[i].DataStart, sc.TileBuf, off, len);
                            off += len;
                        }
                        srcBuf = sc.TileBuf;
                        srcOff = 0;
                        srcLen = total;
                    }

                    if (!DecodeTileInto(srcBuf, srcOff, srcLen, tx0, ty0, tx1, ty1, xosiz, yosiz, outW, csiz, compCod, pixels, sc))
                        return false;
                    return true;
                };

                int tileFailed = 0;
                if (numTiles >= 4 && Environment.ProcessorCount > 1)
                {
                    Parallel.For<TileScratch>(
                        0, numTiles,
                        () => new TileScratch(),
                        (tileIdx, state, sc) =>
                        {
                            if (Volatile.Read(ref tileFailed) != 0) { state.Stop(); return sc; }
                            if (!decodeOne(tileIdx, sc))
                            {
                                Volatile.Write(ref tileFailed, 1);
                                state.Stop();
                            }
                            return sc;
                        },
                        sc => { });
                }
                else
                {
                    var sc = new TileScratch();
                    for (int t = 0; t < numTiles; t++)
                    {
                        if (!decodeOne(t, sc)) { tileFailed = 1; break; }
                    }
                }
                if (tileFailed != 0) return false;

                result = new DecodedImage
                {
                    Width = outW,
                    Height = outH,
                    Components = csiz,
                    Pixels = pixels
                };
                return true;
            }
            catch
            {
                result = null;
                return false;
            }
        }

        private static bool ParseQuant(byte[] data, int ms, int bodyLen, out int qStyle, out int guardBits, out int[] exp, out int[] mant)
        {
            qStyle = 0; guardBits = 0; exp = null; mant = null;
            if (bodyLen < 1) return false;
            int sq = data[ms];
            qStyle = sq & 0x1F;
            guardBits = (sq >> 5) & 0x07;
            if (qStyle == 0)
            {
                int n = bodyLen - 1;
                if (n <= 0) return false;
                exp = new int[n];
                mant = new int[n];
                for (int i = 0; i < n; i++) exp[i] = (data[ms + 1 + i] >> 3) & 0x1F;
                return true;
            }
            if (qStyle == 1)
            {
                if (bodyLen < 3) return false;
                int v = ReadU16BE(data, ms + 1);
                exp = new int[1] { (v >> 11) & 0x1F };
                mant = new int[1] { v & 0x7FF };
                return true;
            }
            if (qStyle == 2)
            {
                int n = (bodyLen - 1) / 2;
                if (n <= 0) return false;
                exp = new int[n];
                mant = new int[n];
                for (int i = 0; i < n; i++)
                {
                    int v = ReadU16BE(data, ms + 1 + i * 2);
                    exp[i] = (v >> 11) & 0x1F;
                    mant[i] = v & 0x7FF;
                }
                return true;
            }
            return false;
        }

        private sealed class TagTree
        {
            private readonly int[] _w;
            private readonly int[][] _val;
            private readonly int[][] _low;
            private readonly int[] _pathIdx;
            private readonly int _levels;

            public TagTree(int width, int height)
            {
                int cw = width, ch = height, levels = 0;
                while (true)
                {
                    levels++;
                    if (cw <= 1 && ch <= 1) break;
                    cw = (cw + 1) >> 1;
                    ch = (ch + 1) >> 1;
                }
                _levels = levels;
                _w = new int[levels];
                _val = new int[levels][];
                _low = new int[levels][];
                _pathIdx = new int[levels];
                cw = width; ch = height;
                for (int l = 0; l < levels; l++)
                {
                    _w[l] = cw;
                    int cnt = Math.Max(1, cw * ch);
                    var va = new int[cnt];
                    for (int i = 0; i < cnt; i++) va[i] = int.MaxValue;
                    _val[l] = va;
                    _low[l] = new int[cnt];
                    cw = (cw + 1) >> 1;
                    ch = (ch + 1) >> 1;
                }
            }

            public int Decode(ref BitReader br, int x, int y, int threshold)
            {
                int cx = x, cy = y;
                for (int l = 0; l < _levels; l++)
                {
                    _pathIdx[l] = cy * _w[l] + cx;
                    cx >>= 1; cy >>= 1;
                }
                int low = 0;
                for (int l = _levels - 1; l >= 0; l--)
                {
                    int idx = _pathIdx[l];
                    int[] lowArr = _low[l];
                    int[] valArr = _val[l];
                    if (low > lowArr[idx]) lowArr[idx] = low;
                    else low = lowArr[idx];

                    while (low < threshold && low < valArr[idx])
                    {
                        if (br.ReadBit() != 0) valArr[idx] = low;
                        else low++;
                    }
                    lowArr[idx] = low;
                }
                return _val[0][_pathIdx[0]];
            }
        }

        private struct BitReader
        {
            private readonly byte[] _buf;
            private int _pos;
            private readonly int _end;
            private int _cur;
            private int _bitsLeft;
            private bool _prevFF;

            public BitReader(byte[] buf, int start, int end)
            {
                _buf = buf;
                _pos = start;
                _end = end;
                _cur = 0;
                _bitsLeft = 0;
                _prevFF = false;
            }

            public int Position { get { return _pos; } }

            public int ReadBit()
            {
                if (_bitsLeft == 0)
                {
                    if (_pos >= _end) return 0;
                    _cur = _buf[_pos++];
                    _bitsLeft = _prevFF ? 7 : 8;
                    _prevFF = (_cur == 0xFF);
                }
                _bitsLeft--;
                return (_cur >> _bitsLeft) & 1;
            }

            public int ReadBits(int n)
            {
                int v = 0;
                for (int i = 0; i < n; i++) v = (v << 1) | ReadBit();
                return v;
            }

            public void AlignToByte()
            {
                _bitsLeft = 0;
                if (_prevFF)
                {
                    if (_pos < _end) _pos++;
                    _prevFF = false;
                }
            }
        }

        private sealed class CodeBlock
        {
            public int SubX0, SubY0, W, H;
            public bool Included;
            public int ZeroBitPlanes;
            public int Lblock = 3;
            public int TotalPasses;
            public List<SegSlice> Segments;
            public int TotalBytes;
        }

        private sealed class Subband
        {
            public int Type; // 0=LL, 1=HL, 2=LH, 3=HH
            public int NbX, NbY;
            public int NumBps;
            public float StepSize;
            public TagTree InclTree;
            public TagTree ZbpTree;
            public CodeBlock[] Blocks;
        }

        private sealed class Resolution
        {
            public int X0, Y0, W, H;
            public int Pw, Ph;
            public Subband[] Bands;
        }

        private sealed class CompTile
        {
            public CompCoding Cod;
            public Resolution[] Res;
        }

        private static bool DecodeTileInto(byte[] tileBuf, int tileOff, int tileLen,
            int tx0, int ty0, int tx1, int ty1,
            int xosiz, int yosiz, int outW, int csiz, CompCoding[] compCod, byte[] pixels, TileScratch sc)
        {
            int tw = tx1 - tx0;
            int th = ty1 - ty0;

            var comps = new CompTile[csiz];
            int maxRes = 0;
            int numLayers = compCod[0].NumLayers;
            int prog = compCod[0].Prog;
            bool useSop = (compCod[0].Scod & 0x02) != 0;
            bool useEph = (compCod[0].Scod & 0x04) != 0;
            bool needInt = false, needFlt = false;

            for (int c = 0; c < csiz; c++)
            {
                var cc = compCod[c];
                if (cc.Xform == 1) needInt = true; else needFlt = true;
                int nDec = cc.NumDecomp;
                if (nDec + 1 > maxRes) maxRes = nDec + 1;
                var ct = new CompTile { Cod = cc, Res = new Resolution[nDec + 1] };
                sc.EnsureCb(cc.CbW, cc.CbH);

                for (int r = 0; r <= nDec; r++)
                {
                    int lev = nDec - r;
                    int rx0 = CeilDivPow2(tx0, lev);
                    int ry0 = CeilDivPow2(ty0, lev);
                    int rx1 = CeilDivPow2(tx1, lev);
                    int ry1 = CeilDivPow2(ty1, lev);
                    int ppx = cc.PPx[r];
                    int ppy = cc.PPy[r];
                    int pw = 0, ph = 0;
                    if (rx1 > rx0 && ry1 > ry0)
                    {
                        pw = Math.Max(1, CeilDivPow2(rx1, ppx) - (rx0 >> ppx));
                        ph = Math.Max(1, CeilDivPow2(ry1, ppy) - (ry0 >> ppy));
                    }
                    // Multi-precinct packet filtering isn't implemented yet: fall back cleanly to WinRT instead of corrupting output.
                    if (pw > 1 || ph > 1) return false;

                    var res = new Resolution { X0 = rx0, Y0 = ry0, W = Math.Max(0, rx1 - rx0), H = Math.Max(0, ry1 - ry0), Pw = pw, Ph = ph };
                    if (r == 0)
                    {
                        res.Bands = new Subband[1];
                        res.Bands[0] = BuildSubband(cc, 0, r, 0, tx0, ty0, tx1, ty1, ppx, ppy);
                    }
                    else
                    {
                        int baseIdx = 1 + (r - 1) * 3;
                        res.Bands = new Subband[3];
                        res.Bands[0] = BuildSubband(cc, 1, r, baseIdx, tx0, ty0, tx1, ty1, ppx, ppy);
                        res.Bands[1] = BuildSubband(cc, 2, r, baseIdx + 1, tx0, ty0, tx1, ty1, ppx, ppy);
                        res.Bands[2] = BuildSubband(cc, 3, r, baseIdx + 2, tx0, ty0, tx1, ty1, ppx, ppy);
                    }
                    ct.Res[r] = res;
                }
                comps[c] = ct;
            }

            sc.EnsureTile(csiz, tw, th, needInt, needFlt);

            int pos = tileOff;
            int end = tileOff + tileLen;

            if (prog == 0)
            {
                for (int l = 0; l < numLayers; l++)
                    for (int r = 0; r < maxRes; r++)
                        for (int c = 0; c < csiz; c++)
                        {
                            if (r >= comps[c].Res.Length) continue;
                            var res = comps[c].Res[r];
                            int np = res.Pw * res.Ph;
                            for (int pi = 0; pi < np; pi++)
                                pos = ParsePacket(tileBuf, pos, end, res, l, useSop, useEph, sc);
                        }
            }
            else if (prog == 1)
            {
                for (int r = 0; r < maxRes; r++)
                    for (int l = 0; l < numLayers; l++)
                        for (int c = 0; c < csiz; c++)
                        {
                            if (r >= comps[c].Res.Length) continue;
                            var res = comps[c].Res[r];
                            int np = res.Pw * res.Ph;
                            for (int pi = 0; pi < np; pi++)
                                pos = ParsePacket(tileBuf, pos, end, res, l, useSop, useEph, sc);
                        }
            }
            else if (prog == 2)
            {
                for (int r = 0; r < maxRes; r++)
                    for (int pi = 0; pi < GetMaxPrecincts(comps, r); pi++)
                        for (int c = 0; c < csiz; c++)
                        {
                            if (r >= comps[c].Res.Length) continue;
                            var res = comps[c].Res[r];
                            if (pi >= res.Pw * res.Ph) continue;
                            for (int l = 0; l < numLayers; l++)
                                pos = ParsePacket(tileBuf, pos, end, res, l, useSop, useEph, sc);
                        }
            }
            else if (prog == 3)
            {
                for (int pi = 0; pi < GetMaxAllPrecincts(comps); pi++)
                    for (int c = 0; c < csiz; c++)
                        for (int r = 0; r < comps[c].Res.Length; r++)
                        {
                            var res = comps[c].Res[r];
                            if (pi >= res.Pw * res.Ph) continue;
                            for (int l = 0; l < numLayers; l++)
                                pos = ParsePacket(tileBuf, pos, end, res, l, useSop, useEph, sc);
                        }
            }
            else
            {
                for (int c = 0; c < csiz; c++)
                    for (int pi = 0; pi < GetMaxCompPrecincts(comps[c]); pi++)
                        for (int r = 0; r < comps[c].Res.Length; r++)
                        {
                            var res = comps[c].Res[r];
                            if (pi >= res.Pw * res.Ph) continue;
                            for (int l = 0; l < numLayers; l++)
                                pos = ParsePacket(tileBuf, pos, end, res, l, useSop, useEph, sc);
                        }
            }

            bool allRev = !needFlt;
            int tPixels = tw * th;
            for (int c = 0; c < csiz; c++)
            {
                var ct = comps[c];
                if (ct.Cod.Xform == 1)
                {
                    int[] dst = sc.IntComps[c];
                    Array.Clear(dst, 0, tPixels);
                    DecodeComponent53(ct, tileBuf, tw, th, dst, sc);
                }
                else
                {
                    float[] dst = sc.FltComps[c];
                    Array.Clear(dst, 0, tPixels);
                    DecodeComponent97(ct, tileBuf, tw, th, dst, sc);
                }
            }

            int dstX0 = tx0 - xosiz;
            int dstY0 = ty0 - yosiz;

            if (csiz == 3 && compCod[0].Mct != 0)
            {
                if (allRev)
                {
                    int[] c0 = sc.IntComps[0], c1 = sc.IntComps[1], c2 = sc.IntComps[2];
                    for (int y = 0; y < th; y++)
                    {
                        int srcRow = y * tw;
                        int dp = ((dstY0 + y) * outW + dstX0) * 3;
                        for (int x = 0; x < tw; x++)
                        {
                            int idx = srcRow + x;
                            int yv = c0[idx], u = c1[idx], v = c2[idx];
                            int g = yv - ((u + v) >> 2);
                            int r = v + g + 128;
                            int b = u + g + 128;
                            g += 128;
                            pixels[dp]     = r <= 0 ? (byte)0 : (r >= 255 ? (byte)255 : (byte)r);
                            pixels[dp + 1] = g <= 0 ? (byte)0 : (g >= 255 ? (byte)255 : (byte)g);
                            pixels[dp + 2] = b <= 0 ? (byte)0 : (b >= 255 ? (byte)255 : (byte)b);
                            dp += 3;
                        }
                    }
                }
                else
                {
                    float[] c0 = sc.FltComps[0], c1 = sc.FltComps[1], c2 = sc.FltComps[2];
                    for (int y = 0; y < th; y++)
                    {
                        int srcRow = y * tw;
                        int dp = ((dstY0 + y) * outW + dstX0) * 3;
                        for (int x = 0; x < tw; x++)
                        {
                            int idx = srcRow + x;
                            float yv = c0[idx] + 128.5f;
                            float cb = c1[idx];
                            float cr = c2[idx];
                            float r = yv + 1.402f * cr;
                            float g = yv - 0.344136286f * cb - 0.714136286f * cr;
                            float b = yv + 1.772f * cb;
                            pixels[dp]     = r <= 0f ? (byte)0 : (r >= 255f ? (byte)255 : (byte)r);
                            pixels[dp + 1] = g <= 0f ? (byte)0 : (g >= 255f ? (byte)255 : (byte)g);
                            pixels[dp + 2] = b <= 0f ? (byte)0 : (b >= 255f ? (byte)255 : (byte)b);
                            dp += 3;
                        }
                    }
                }
            }
            else if (csiz == 3)
            {
                for (int y = 0; y < th; y++)
                {
                    int srcRow = y * tw;
                    int dp = ((dstY0 + y) * outW + dstX0) * 3;
                    for (int x = 0; x < tw; x++)
                    {
                        int idx = srcRow + x;
                        for (int c = 0; c < 3; c++)
                        {
                            if (compCod[c].Xform == 1)
                            {
                                int iv = sc.IntComps[c][idx] + 128;
                                pixels[dp++] = iv <= 0 ? (byte)0 : (iv >= 255 ? (byte)255 : (byte)iv);
                            }
                            else
                            {
                                float fv = sc.FltComps[c][idx] + 128.5f;
                                pixels[dp++] = fv <= 0f ? (byte)0 : (fv >= 255f ? (byte)255 : (byte)fv);
                            }
                        }
                    }
                }
            }
            else
            {
                if (compCod[0].Xform == 1)
                {
                    int[] ci = sc.IntComps[0];
                    for (int y = 0; y < th; y++)
                    {
                        int srcRow = y * tw;
                        int dp = (dstY0 + y) * outW + dstX0;
                        for (int x = 0; x < tw; x++)
                        {
                            int iv = ci[srcRow + x] + 128;
                            pixels[dp++] = iv <= 0 ? (byte)0 : (iv >= 255 ? (byte)255 : (byte)iv);
                        }
                    }
                }
                else
                {
                    float[] cf = sc.FltComps[0];
                    for (int y = 0; y < th; y++)
                    {
                        int srcRow = y * tw;
                        int dp = (dstY0 + y) * outW + dstX0;
                        for (int x = 0; x < tw; x++)
                        {
                            float fv = cf[srcRow + x] + 128.5f;
                            pixels[dp++] = fv <= 0f ? (byte)0 : (fv >= 255f ? (byte)255 : (byte)fv);
                        }
                    }
                }
            }
            return true;
        }

        private static int GetMaxPrecincts(CompTile[] comps, int r)
        {
            int m = 0;
            for (int c = 0; c < comps.Length; c++)
                if (r < comps[c].Res.Length)
                {
                    int n = comps[c].Res[r].Pw * comps[c].Res[r].Ph;
                    if (n > m) m = n;
                }
            return m;
        }
        private static int GetMaxCompPrecincts(CompTile ct)
        {
            int m = 0;
            for (int r = 0; r < ct.Res.Length; r++)
            {
                int n = ct.Res[r].Pw * ct.Res[r].Ph;
                if (n > m) m = n;
            }
            return m;
        }
        private static int GetMaxAllPrecincts(CompTile[] comps)
        {
            int m = 0;
            for (int c = 0; c < comps.Length; c++)
            {
                int n = GetMaxCompPrecincts(comps[c]);
                if (n > m) m = n;
            }
            return m;
        }

        private static Subband BuildSubband(CompCoding cc, int type, int res, int bandIdx,
            int tx0, int ty0, int tx1, int ty1, int ppx, int ppy)
        {
            int nDec = cc.NumDecomp;
            int nb = (res == 0) ? nDec : (nDec - res + 1);
            int xob = (type == 1 || type == 3) ? 1 : 0;
            int yob = (type == 2 || type == 3) ? 1 : 0;
            int half = (nb > 0) ? (1 << (nb - 1)) : 0;

            int bx0 = (res == 0) ? CeilDivPow2(tx0, nb) : CeilDivPow2(tx0 - xob * half, nb);
            int by0 = (res == 0) ? CeilDivPow2(ty0, nb) : CeilDivPow2(ty0 - yob * half, nb);
            int bx1 = (res == 0) ? CeilDivPow2(tx1, nb) : CeilDivPow2(tx1 - xob * half, nb);
            int by1 = (res == 0) ? CeilDivPow2(ty1, nb) : CeilDivPow2(ty1 - yob * half, nb);
            int bw = Math.Max(0, bx1 - bx0);
            int bh = Math.Max(0, by1 - by0);

            int exp, mant;
            if (cc.QuantStyle == 1)
            {
                exp = cc.Exp[0] - nDec + nb;
                if (exp < 0) exp = 0;
                mant = cc.Mant[0];
            }
            else
            {
                int qi = Math.Min(bandIdx, cc.Exp.Length - 1);
                exp = cc.Exp[qi];
                mant = cc.Mant[qi];
            }

            int numBps = cc.GuardBits + exp - 1;
            if (numBps > 31) throw new InvalidDataException("JPX bitplane overflow");
            int gainLog2 = (type == 0) ? 0 : (type == 3 ? 2 : 1);
            float stepSize = (float)(Math.Pow(2.0, 8 + gainLog2 - exp) * (1.0 + mant / 2048.0));

            int cbw = cc.CbW;
            int cbh = cc.CbH;
            int pShiftX = (res == 0) ? ppx : Math.Max(0, ppx - 1);
            int pShiftY = (res == 0) ? ppy : Math.Max(0, ppy - 1);
            if (cbw > (1 << pShiftX)) cbw = 1 << pShiftX;
            if (cbh > (1 << pShiftY)) cbh = 1 << pShiftY;

            var sb = new Subband { Type = type, NumBps = numBps, StepSize = stepSize };
            if (bw == 0 || bh == 0)
            {
                sb.Blocks = new CodeBlock[0];
                return sb;
            }

            int cbShiftX = FloorLog2(cbw);
            int cbShiftY = FloorLog2(cbh);
            int cbx0 = bx0 >> cbShiftX;
            int cby0 = by0 >> cbShiftY;
            int cbx1 = CeilDivPow2(bx1, cbShiftX);
            int cby1 = CeilDivPow2(by1, cbShiftY);
            int nbx = Math.Max(0, cbx1 - cbx0);
            int nby = Math.Max(0, cby1 - cby0);
            sb.NbX = nbx; sb.NbY = nby;
            sb.InclTree = new TagTree(nbx, nby);
            sb.ZbpTree = new TagTree(nbx, nby);
            sb.Blocks = new CodeBlock[nbx * nby];

            for (int j = 0; j < nby; j++)
            {
                int cy0 = Math.Max(by0, (cby0 + j) << cbShiftY);
                int cy1 = Math.Min(by1, (cby0 + j + 1) << cbShiftY);
                for (int i = 0; i < nbx; i++)
                {
                    int cx0 = Math.Max(bx0, (cbx0 + i) << cbShiftX);
                    int cx1 = Math.Min(bx1, (cbx0 + i + 1) << cbShiftX);
                    sb.Blocks[j * nbx + i] = new CodeBlock
                    {
                        SubX0 = cx0 - bx0, SubY0 = cy0 - by0,
                        W = cx1 - cx0, H = cy1 - cy0,
                        Lblock = 3
                    };
                }
            }
            return sb;
        }

        private static int ParsePacket(byte[] buf, int pos, int end, Resolution res, int layer, bool useSop, bool useEph, TileScratch sc)
        {
            if (pos >= end) return pos;
            if (useSop && pos + 6 <= end && buf[pos] == 0xFF && buf[pos + 1] == 0x91)
                pos += 6;

            var br = new BitReader(buf, pos, end);
            if (br.ReadBit() == 0)
            {
                br.AlignToByte();
                int nextPos = br.Position;
                if (useEph && nextPos + 2 <= end && buf[nextPos] == 0xFF && buf[nextPos + 1] == 0x92)
                    nextPos += 2;
                return nextPos;
            }

            var contribBlocks = sc.ContribBlocks;
            var contribLens = sc.ContribLens;
            contribBlocks.Clear();
            contribLens.Clear();

            for (int b = 0; b < res.Bands.Length; b++)
            {
                var sb = res.Bands[b];
                if (sb.NbX == 0 || sb.NbY == 0) continue;

                for (int j = 0; j < sb.NbY; j++)
                {
                    int rowOff = j * sb.NbX;
                    for (int i = 0; i < sb.NbX; i++)
                    {
                        var cb = sb.Blocks[rowOff + i];
                        if (!cb.Included)
                        {
                            int inclLayer = sb.InclTree.Decode(ref br, i, j, layer + 1);
                            if (inclLayer > layer) continue;
                            cb.Included = true;
                            cb.ZeroBitPlanes = sb.ZbpTree.Decode(ref br, i, j, 999);
                        }
                        else if (br.ReadBit() == 0)
                        {
                            continue;
                        }

                        int numPasses;
                        if (br.ReadBit() == 0) numPasses = 1;
                        else if (br.ReadBit() == 0) numPasses = 2;
                        else
                        {
                            int t2 = br.ReadBits(2);
                            if (t2 < 3) numPasses = 3 + t2;
                            else
                            {
                                int t5 = br.ReadBits(5);
                                numPasses = (t5 < 31) ? (6 + t5) : (37 + br.ReadBits(7));
                            }
                        }

                        while (br.ReadBit() == 1)
                        {
                            cb.Lblock++;
                            if (cb.Lblock > 30) throw new InvalidDataException("JPX lblock overflow");
                        }
                        int lenBits = cb.Lblock + FloorLog2(numPasses);
                        if (lenBits > 30) throw new InvalidDataException("JPX packet length overflow");
                        int byteLen = br.ReadBits(lenBits);
                        cb.TotalPasses += numPasses;
                        if (byteLen > 0)
                        {
                            contribBlocks.Add(cb);
                            contribLens.Add(byteLen);
                        }
                    }
                }
            }

            br.AlignToByte();
            int bodyPos = br.Position;
            if (useEph && bodyPos + 2 <= end && buf[bodyPos] == 0xFF && buf[bodyPos + 1] == 0x92)
                bodyPos += 2;

            for (int k = 0; k < contribBlocks.Count; k++)
            {
                var cb = contribBlocks[k];
                int len = contribLens[k];
                if (len > end - bodyPos) len = Math.Max(0, end - bodyPos);
                if (len > 0)
                {
                    if (cb.Segments == null) cb.Segments = new List<SegSlice>(4);
                    cb.Segments.Add(new SegSlice { Offset = bodyPos, Length = len });
                    cb.TotalBytes += len;
                    bodyPos += len;
                }
            }
            return bodyPos;
        }

        private struct MqState
        {
            public byte Index;
            public byte Mps;
        }

        private sealed class MqDecoder
        {
            private byte[] _buf;
            private int _pos;
            private int _end;
            private uint _a;
            private uint _c;
            private int _ct;
            private readonly MqState[] _states = new MqState[19];

            public void Init(byte[] buf, int start, int len)
            {
                _buf = buf;
                _pos = start;
                _end = start + len;
                for (int i = 0; i < 19; i++) { _states[i].Index = 0; _states[i].Mps = 0; }
                _states[0].Index = 4;
                _states[17].Index = 3;
                _states[18].Index = 46;

                uint b0 = (_pos < _end) ? _buf[_pos] : 0xFFu;
                _c = b0 << 16;
                ByteIn();
                _c <<= 7;
                _ct -= 7;
                _a = 0x8000;
            }

            private void ByteIn()
            {
                uint cur = (_pos < _end) ? _buf[_pos] : 0xFFu;
                if (cur == 0xFFu)
                {
                    uint next = (_pos + 1 < _end) ? _buf[_pos + 1] : 0xFFu;
                    if (next > 0x8Fu)
                    {
                        _c += 0xFF00u;
                        _ct = 8;
                    }
                    else
                    {
                        _pos++;
                        _c += next << 9;
                        _ct = 7;
                    }
                }
                else
                {
                    _pos++;
                    uint next = (_pos < _end) ? _buf[_pos] : 0xFFu;
                    _c += next << 8;
                    _ct = 8;
                }
            }

            public int Decode(int ctx)
            {
                int idx = _states[ctx].Index;
                uint qe = Qe[idx];
                _a -= qe;
                uint cHigh = _c >> 16;
                int d;
                if (cHigh < qe)
                {
                    if (_a < qe)
                    {
                        d = _states[ctx].Mps;
                        _states[ctx].Index = NMPS[idx];
                    }
                    else
                    {
                        d = _states[ctx].Mps ^ 1;
                        if (SWITCH[idx] != 0) _states[ctx].Mps ^= 1;
                        _states[ctx].Index = NLPS[idx];
                    }
                    _a = qe;
                    do
                    {
                        if (_ct == 0) ByteIn();
                        _a <<= 1;
                        _c <<= 1;
                        _ct--;
                    } while ((_a & 0x8000u) == 0u);
                }
                else
                {
                    _c -= (qe << 16);
                    if ((_a & 0x8000u) == 0u)
                    {
                        if (_a < qe)
                        {
                            d = _states[ctx].Mps ^ 1;
                            if (SWITCH[idx] != 0) _states[ctx].Mps ^= 1;
                            _states[ctx].Index = NLPS[idx];
                        }
                        else
                        {
                            d = _states[ctx].Mps;
                            _states[ctx].Index = NMPS[idx];
                        }
                        do
                        {
                            if (_ct == 0) ByteIn();
                            _a <<= 1;
                            _c <<= 1;
                            _ct--;
                        } while ((_a & 0x8000u) == 0u);
                    }
                    else
                    {
                        d = _states[ctx].Mps;
                    }
                }
                return d;
            }
        }

        private const byte F_SIG = 0x01;
        private const byte F_NEG = 0x02;
        private const byte F_VIS = 0x04;
        private const byte F_REF = 0x08;

        private static void DecodeCodeBlock(CodeBlock cb, byte[] tileBuf, int sbType, int numBps, TileScratch sc)
        {
            int w = cb.W;
            int h = cb.H;
            int n = w * h;
            int[] dataOut = sc.CbData;
            Array.Clear(dataOut, 0, n);
            if (cb.TotalPasses <= 0 || cb.TotalBytes <= 0 || cb.Segments == null) return;

            int bpStart = numBps - 1 - cb.ZeroBitPlanes;
            if (bpStart < 0) return;
            if (bpStart >= 31) throw new InvalidDataException("JPX bpStart overflow");

            byte[] stream;
            int streamStart;
            int streamLen = cb.TotalBytes;
            if (cb.Segments.Count == 1)
            {
                stream = tileBuf;
                streamStart = cb.Segments[0].Offset;
            }
            else
            {
                if (sc.ConcatBuf == null || sc.ConcatBuf.Length < streamLen)
                    sc.ConcatBuf = new byte[Math.Max(streamLen, 4096)];
                int off = 0;
                for (int i = 0; i < cb.Segments.Count; i++)
                {
                    SegSlice seg = cb.Segments[i];
                    Buffer.BlockCopy(tileBuf, seg.Offset, sc.ConcatBuf, off, seg.Length);
                    off += seg.Length;
                }
                stream = sc.ConcatBuf;
                streamStart = 0;
            }

            byte[] flagsBuf = sc.FlagsBuf;
            byte[] nSigBuf = sc.NSigBuf;
            int fs = w + 2;
            int fn = fs * (h + 2);
            Array.Clear(flagsBuf, 0, fn);
            Array.Clear(nSigBuf, 0, fn);

            byte[] zcLut = (sbType == 3) ? LutZcHH : ((sbType == 1) ? LutZcHL : LutZcLH);
            var mq = sc.Mq;
            mq.Init(stream, streamStart, streamLen);

            int passType = 2;
            int bp = bpStart;
            for (int p = 0; p < cb.TotalPasses && bp >= 0; p++)
            {
                int one = 1 << bp;
                if (passType == 0)
                {
                    for (int y0 = 0; y0 < h; y0 += 4)
                    {
                        int yEnd = Math.Min(y0 + 4, h);
                        for (int x = 0; x < w; x++)
                        {
                            int fi = (y0 + 1) * fs + (x + 1);
                            for (int y = y0; y < yEnd; y++, fi += fs)
                            {
                                byte f = flagsBuf[fi];
                                byte ns = nSigBuf[fi];
                                if ((f & F_SIG) == 0 && ns != 0)
                                {
                                    if (mq.Decode(zcLut[ns]) != 0)
                                    {
                                        int signIdx = ((flagsBuf[fi - 1] & F_SIG)) |
                                                      ((flagsBuf[fi + 1] & F_SIG) << 1) |
                                                      ((flagsBuf[fi - fs] & F_SIG) << 2) |
                                                      ((flagsBuf[fi + fs] & F_SIG) << 3) |
                                                      ((flagsBuf[fi - 1] & F_NEG) << 3) |
                                                      ((flagsBuf[fi + 1] & F_NEG) << 4) |
                                                      ((flagsBuf[fi - fs] & F_NEG) << 5) |
                                                      ((flagsBuf[fi + fs] & F_NEG) << 6);
                                        byte sv = LutSc[signIdx];
                                        int neg = mq.Decode(sv >> 1) ^ (sv & 1);
                                        dataOut[y * w + x] = neg != 0 ? -one : one;
                                        flagsBuf[fi] = (byte)(f | F_SIG | F_VIS | (neg != 0 ? F_NEG : 0));
                                        MarkNeighborsSig(nSigBuf, fi, fs);
                                    }
                                    else
                                    {
                                        flagsBuf[fi] = (byte)(f | F_VIS);
                                    }
                                }
                            }
                        }
                    }
                }
                else if (passType == 1)
                {
                    for (int y0 = 0; y0 < h; y0 += 4)
                    {
                        int yEnd = Math.Min(y0 + 4, h);
                        for (int x = 0; x < w; x++)
                        {
                            int fi = (y0 + 1) * fs + (x + 1);
                            for (int y = y0; y < yEnd; y++, fi += fs)
                            {
                                byte f = flagsBuf[fi];
                                if ((f & F_SIG) != 0 && (f & F_VIS) == 0)
                                {
                                    int rctx = ((f & F_REF) != 0) ? 16 : (nSigBuf[fi] != 0 ? 15 : 14);
                                    if (mq.Decode(rctx) != 0)
                                    {
                                        int di = y * w + x;
                                        if (dataOut[di] >= 0) dataOut[di] |= one;
                                        else dataOut[di] = -((-dataOut[di]) | one);
                                    }
                                    flagsBuf[fi] = (byte)(f | F_REF);
                                }
                            }
                        }
                    }
                }
                else
                {
                    for (int y0 = 0; y0 < h; y0 += 4)
                    {
                        int rows = Math.Min(4, h - y0);
                        int yEnd = y0 + rows;
                        for (int x = 0; x < w; x++)
                        {
                            int y = y0;
                            int fi = (y0 + 1) * fs + (x + 1);
                            if (rows == 4)
                            {
                                int fi1 = fi + fs, fi2 = fi1 + fs, fi3 = fi2 + fs;
                                if (((flagsBuf[fi] | flagsBuf[fi1] | flagsBuf[fi2] | flagsBuf[fi3]) & (F_SIG | F_VIS)) == 0 &&
                                    (nSigBuf[fi] | nSigBuf[fi1] | nSigBuf[fi2] | nSigBuf[fi3]) == 0)
                                {
                                    if (mq.Decode(17) == 0) continue;
                                    int skip = (mq.Decode(18) << 1) | mq.Decode(18);
                                    y = y0 + skip;
                                    fi += skip * fs;
                                    int signIdx = ((flagsBuf[fi - 1] & F_SIG)) |
                                                  ((flagsBuf[fi + 1] & F_SIG) << 1) |
                                                  ((flagsBuf[fi - fs] & F_SIG) << 2) |
                                                  ((flagsBuf[fi + fs] & F_SIG) << 3) |
                                                  ((flagsBuf[fi - 1] & F_NEG) << 3) |
                                                  ((flagsBuf[fi + 1] & F_NEG) << 4) |
                                                  ((flagsBuf[fi - fs] & F_NEG) << 5) |
                                                  ((flagsBuf[fi + fs] & F_NEG) << 6);
                                    byte sv = LutSc[signIdx];
                                    int neg = mq.Decode(sv >> 1) ^ (sv & 1);
                                    dataOut[y * w + x] = neg != 0 ? -one : one;
                                    flagsBuf[fi] = (byte)(F_SIG | (neg != 0 ? F_NEG : 0));
                                    MarkNeighborsSig(nSigBuf, fi, fs);
                                    y++;
                                    fi += fs;
                                }
                            }

                            for (; y < yEnd; y++, fi += fs)
                            {
                                byte f = flagsBuf[fi];
                                if ((f & (F_SIG | F_VIS)) == 0)
                                {
                                    if (mq.Decode(zcLut[nSigBuf[fi]]) != 0)
                                    {
                                        int signIdx = ((flagsBuf[fi - 1] & F_SIG)) |
                                                      ((flagsBuf[fi + 1] & F_SIG) << 1) |
                                                      ((flagsBuf[fi - fs] & F_SIG) << 2) |
                                                      ((flagsBuf[fi + fs] & F_SIG) << 3) |
                                                      ((flagsBuf[fi - 1] & F_NEG) << 3) |
                                                      ((flagsBuf[fi + 1] & F_NEG) << 4) |
                                                      ((flagsBuf[fi - fs] & F_NEG) << 5) |
                                                      ((flagsBuf[fi + fs] & F_NEG) << 6);
                                        byte sv = LutSc[signIdx];
                                        int neg = mq.Decode(sv >> 1) ^ (sv & 1);
                                        dataOut[y * w + x] = neg != 0 ? -one : one;
                                        flagsBuf[fi] = (byte)(f | F_SIG | (neg != 0 ? F_NEG : 0));
                                        MarkNeighborsSig(nSigBuf, fi, fs);
                                    }
                                }
                                else if ((f & F_VIS) != 0)
                                {
                                    flagsBuf[fi] = (byte)(f & ~F_VIS);
                                }
                            }
                        }
                    }
                }

                passType++;
                if (passType == 3) { passType = 0; bp--; }
            }
        }

        private static void MarkNeighborsSig(byte[] nSigBuf, int fi, int fs)
        {
            nSigBuf[fi - fs - 1] |= 0x80;
            nSigBuf[fi - fs]     |= 0x40;
            nSigBuf[fi - fs + 1] |= 0x20;
            nSigBuf[fi - 1]      |= 0x10;
            nSigBuf[fi + 1]      |= 0x08;
            nSigBuf[fi + fs - 1] |= 0x04;
            nSigBuf[fi + fs]     |= 0x02;
            nSigBuf[fi + fs + 1] |= 0x01;
        }

        private static void DecodeComponent53(CompTile ct, byte[] tileBuf, int tw, int th, int[] data, TileScratch sc)
        {
            PlaceSubband53(ct.Res[0].Bands[0], tileBuf, data, tw, 0, 0, sc);
            for (int r = 1; r < ct.Res.Length; r++)
            {
                var prev = ct.Res[r - 1];
                var cur = ct.Res[r];
                int llW = prev.W, llH = prev.H;
                PlaceSubband53(cur.Bands[0], tileBuf, data, tw, llW, 0, sc);
                PlaceSubband53(cur.Bands[1], tileBuf, data, tw, 0, llH, sc);
                PlaceSubband53(cur.Bands[2], tileBuf, data, tw, llW, llH, sc);
            }

            int[] line = sc.LineI;
            int[] tmp = sc.TmpI;
            for (int r = 1; r < ct.Res.Length; r++)
            {
                var prev = ct.Res[r - 1];
                var cur = ct.Res[r];
                int w = cur.W, h = cur.H;
                int splitX = prev.W, splitY = prev.H;
                int casH = cur.X0 & 1, casV = cur.Y0 & 1;

                for (int y = 0; y < h; y++)
                {
                    int row = y * tw;
                    Idwt1D53(data, row, tmp, w, splitX, casH);
                }
                for (int x = 0; x < w; x++)
                {
                    for (int y = 0; y < h; y++) line[y] = data[y * tw + x];
                    Idwt1D53(line, 0, tmp, h, splitY, casV);
                    for (int y = 0; y < h; y++) data[y * tw + x] = line[y];
                }
            }
        }

        private static void DecodeComponent97(CompTile ct, byte[] tileBuf, int tw, int th, float[] data, TileScratch sc)
        {
            PlaceSubband97(ct.Res[0].Bands[0], tileBuf, data, tw, 0, 0, sc);
            for (int r = 1; r < ct.Res.Length; r++)
            {
                var prev = ct.Res[r - 1];
                var cur = ct.Res[r];
                int llW = prev.W, llH = prev.H;
                PlaceSubband97(cur.Bands[0], tileBuf, data, tw, llW, 0, sc);
                PlaceSubband97(cur.Bands[1], tileBuf, data, tw, 0, llH, sc);
                PlaceSubband97(cur.Bands[2], tileBuf, data, tw, llW, llH, sc);
            }

            float[] tmp = sc.TmpF;
            float[] vert = sc.VertF;
            for (int r = 1; r < ct.Res.Length; r++)
            {
                var prev = ct.Res[r - 1];
                var cur = ct.Res[r];
                int w = cur.W, h = cur.H;
                int splitX = prev.W, splitY = prev.H;
                int casH = cur.X0 & 1, casV = cur.Y0 & 1;

                for (int y = 0; y < h; y++)
                    Idwt1D97(data, y * tw, tmp, w, splitX, casH);

                if (h <= 1)
                {
                    if (h == 1 && casV == 1)
                        for (int x = 0; x < w; x++) data[x] *= 0.5f;
                    continue;
                }

                // Cache-friendly row-wise vertical 9-7 inverse DWT (zero stride misses!)
                const float NEG_ALPHA =  1.586134342059924f;
                const float NEG_BETA  =  0.052980118572961f;
                const float NEG_GAMMA = -0.882911075530934f;
                const float NEG_DELTA = -0.443506852043971f;
                const float K         =  1.230174104914001f;
                const float INV_K     =  0.812893066115961f;
                int sn = splitY, dn = h - sn;
                int lowOff = (casV == 0) ? 0 : 1;
                int hiOff = 1 - lowOff;

                for (int i = 0; i < sn; i++)
                {
                    int sRow = i * tw;
                    int dRow = (i * 2 + lowOff) * w;
                    for (int x = 0; x < w; x++) vert[dRow + x] = data[sRow + x] * K;
                }
                for (int i = 0; i < dn; i++)
                {
                    int sRow = (sn + i) * tw;
                    int dRow = (i * 2 + hiOff) * w;
                    for (int x = 0; x < w; x++) vert[dRow + x] = data[sRow + x] * INV_K;
                }
                LiftVert97(vert, w, h, lowOff, NEG_DELTA);
                LiftVert97(vert, w, h, hiOff, NEG_GAMMA);
                LiftVert97(vert, w, h, lowOff, NEG_BETA);
                LiftVert97(vert, w, h, hiOff, NEG_ALPHA);
                for (int y = 0; y < h; y++)
                    Array.Copy(vert, y * w, data, y * tw, w);
            }
        }

        private static void LiftVert97(float[] vert, int w, int h, int startRow, float coeff)
        {
            for (int r = startRow; r < h; r += 2)
            {
                int prevR = (r > 0) ? (r - 1) : 1;
                int nextR = (r + 1 < h) ? (r + 1) : (h - 2);
                int dstOff = r * w;
                int pOff = prevR * w;
                int nOff = nextR * w;
                for (int x = 0; x < w; x++)
                    vert[dstOff + x] += coeff * (vert[pOff + x] + vert[nOff + x]);
            }
        }

        private static void PlaceSubband53(Subband sb, byte[] tileBuf, int[] data, int stride, int ox, int oy, TileScratch sc)
        {
            if (sb.Blocks == null) return;
            int[] cbData = sc.CbData;
            for (int i = 0; i < sb.Blocks.Length; i++)
            {
                var cb = sb.Blocks[i];
                if (cb.TotalPasses <= 0 || cb.TotalBytes <= 0) continue;
                DecodeCodeBlock(cb, tileBuf, sb.Type, sb.NumBps, sc);
                int w = cb.W, h = cb.H;
                for (int y = 0; y < h; y++)
                {
                    int dst = (oy + cb.SubY0 + y) * stride + (ox + cb.SubX0);
                    int src = y * w;
                    for (int x = 0; x < w; x++) data[dst + x] = cbData[src + x];
                }
            }
        }

        private static void PlaceSubband97(Subband sb, byte[] tileBuf, float[] data, int stride, int ox, int oy, TileScratch sc)
        {
            if (sb.Blocks == null) return;
            float step = sb.StepSize;
            int[] cbData = sc.CbData;
            for (int i = 0; i < sb.Blocks.Length; i++)
            {
                var cb = sb.Blocks[i];
                if (cb.TotalPasses <= 0 || cb.TotalBytes <= 0) continue;
                DecodeCodeBlock(cb, tileBuf, sb.Type, sb.NumBps, sc);
                int w = cb.W, h = cb.H;
                for (int y = 0; y < h; y++)
                {
                    int dst = (oy + cb.SubY0 + y) * stride + (ox + cb.SubX0);
                    int src = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int q = cbData[src + x];
                        if (q != 0) data[dst + x] = q * step;
                    }
                }
            }
        }

        private static int Mirror(int i, int n)
        {
            if (n <= 1) return 0;
            while (i < 0 || i >= n)
            {
                if (i < 0) i = -i;
                else i = 2 * n - 2 - i;
            }
            return i;
        }

        private static void Idwt1D53(int[] a, int aOff, int[] tmp, int n, int split, int cas)
        {
            if (n <= 1)
            {
                if (n == 1 && cas == 1) a[aOff] >>= 1;
                return;
            }
            int sn = split;
            int dn = n - sn;

            if (cas == 0)
            {
                for (int i = 0; i < sn; i++) tmp[i * 2] = a[aOff + i];
                for (int i = 0; i < dn; i++) tmp[i * 2 + 1] = a[aOff + sn + i];
                for (int i = 0; i < sn; i++)
                {
                    int idx = i * 2;
                    int l = (idx > 0) ? tmp[idx - 1] : tmp[1];
                    int r = (idx + 1 < n) ? tmp[idx + 1] : tmp[n - 2];
                    tmp[idx] -= (l + r + 2) >> 2;
                }
                for (int i = 0; i < dn; i++)
                {
                    int idx = i * 2 + 1;
                    int l = tmp[idx - 1];
                    int r = (idx + 1 < n) ? tmp[idx + 1] : tmp[n - 2];
                    tmp[idx] += (l + r) >> 1;
                }
            }
            else
            {
                for (int i = 0; i < sn; i++) tmp[i * 2 + 1] = a[aOff + i];
                for (int i = 0; i < dn; i++) tmp[i * 2] = a[aOff + sn + i];
                for (int i = 0; i < sn; i++)
                {
                    int idx = i * 2 + 1;
                    int l = tmp[idx - 1];
                    int r = (idx + 1 < n) ? tmp[idx + 1] : tmp[Mirror(idx + 1, n)];
                    tmp[idx] -= (l + r + 2) >> 2;
                }
                for (int i = 0; i < dn; i++)
                {
                    int idx = i * 2;
                    int l = (idx > 0) ? tmp[idx - 1] : tmp[1];
                    int r = (idx + 1 < n) ? tmp[idx + 1] : tmp[Mirror(idx + 1, n)];
                    tmp[idx] += (l + r) >> 1;
                }
            }
            Array.Copy(tmp, 0, a, aOff, n);
        }

        private static void Idwt1D97(float[] a, int aOff, float[] tmp, int n, int split, int cas)
        {
            const float NEG_ALPHA =  1.586134342059924f;
            const float NEG_BETA  =  0.052980118572961f;
            const float NEG_GAMMA = -0.882911075530934f;
            const float NEG_DELTA = -0.443506852043971f;
            const float K         =  1.230174104914001f;
            const float INV_K     =  0.812893066115961f;

            if (n <= 1)
            {
                if (n == 1 && cas == 1) a[aOff] *= 0.5f;
                return;
            }
            int sn = split;
            int dn = n - sn;

            if (cas == 0)
            {
                for (int i = 0; i < sn; i++) tmp[i * 2] = a[aOff + i] * K;
                for (int i = 0; i < dn; i++) tmp[i * 2 + 1] = a[aOff + sn + i] * INV_K;
                LiftFast(tmp, n, 0, NEG_DELTA);
                LiftFast(tmp, n, 1, NEG_GAMMA);
                LiftFast(tmp, n, 0, NEG_BETA);
                LiftFast(tmp, n, 1, NEG_ALPHA);
            }
            else
            {
                for (int i = 0; i < sn; i++) tmp[i * 2 + 1] = a[aOff + i] * K;
                for (int i = 0; i < dn; i++) tmp[i * 2] = a[aOff + sn + i] * INV_K;
                LiftFast(tmp, n, 1, NEG_DELTA);
                LiftFast(tmp, n, 0, NEG_GAMMA);
                LiftFast(tmp, n, 1, NEG_BETA);
                LiftFast(tmp, n, 0, NEG_ALPHA);
            }
            Array.Copy(tmp, 0, a, aOff, n);
        }

        private static void LiftFast(float[] tmp, int n, int startIdx, float coeff)
        {
            if (startIdx >= n) return;
            // Left boundary (idx == 0 uses mirror neighbor tmp[1])
            int i = startIdx;
            if (i == 0)
            {
                tmp[0] += coeff * (tmp[1] + tmp[1]);
                i = 2;
            }
            // Branch-free interior loop where (i - 1 >= 0 && i + 1 < n)
            int limit = n - 1;
            for (; i < limit; i += 2)
                tmp[i] += coeff * (tmp[i - 1] + tmp[i + 1]);
            // Right boundary (idx == n - 1 uses mirror neighbor tmp[n - 2])
            if (i == limit)
                tmp[i] += coeff * (tmp[i - 1] + tmp[i - 1]);
        }
    }
}
