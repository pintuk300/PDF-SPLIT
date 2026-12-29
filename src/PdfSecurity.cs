using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace PdfSplitApp
{
    /// <summary>
    /// Pure C# ISO 32000-1 Standard Security Handler (PDF 1.4/1.5 RC4 128-bit V=2/R=3 + Decrypt V=1/R=2).
    /// Zero external dependencies, 100% offline, lossless, universally supported by Adobe Acrobat, Chrome, Edge, Android & iOS.
    /// </summary>
    internal static class PdfSecurity
    {
        private static readonly Encoding Latin1 = Encoding.GetEncoding("ISO-8859-1");

        // Official ISO 32000-1 Section 7.6.3.3 padding string (32 bytes)
        private static readonly byte[] PdfPad = new byte[]
        {
            0x28, 0xBF, 0x4E, 0x5E, 0x4E, 0x75, 0x8A, 0x41,
            0x64, 0x00, 0x4E, 0x56, 0xFF, 0xFA, 0x01, 0x08,
            0x2E, 0x2E, 0x00, 0xB6, 0xD0, 0x68, 0x3E, 0x80,
            0x2F, 0x0C, 0xA9, 0xFE, 0x64, 0x53, 0x69, 0x7A
        };

        public static bool IsFileEncrypted(string path)
        {
            bool encrypted;
            string error;
            return TryCheckFileEncrypted(path, out encrypted, out error) && encrypted;
        }

        public static bool TryCheckFileEncrypted(string path, out bool encrypted, out string error)
        {
            encrypted = false;
            error = null;
            try
            {
                var r = new PdfDocumentReader(File.ReadAllBytes(path));
                encrypted = r.IsEncrypted;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Encrypts an unencrypted PDF byte array using 128-bit RC4 (V=2, R=3) with a user open password.
        /// Keeps all images, vectors, and pages 100% lossless!
        /// </summary>
        public static void EncryptPdfBytesToFile(byte[] plainPdfBytes, string userPassword, string outputPath)
        {
            if (plainPdfBytes == null || plainPdfBytes.Length == 0)
                throw new InvalidDataException("PDF data empty hai.");
            if (string.IsNullOrEmpty(userPassword))
                throw new ArgumentException("Password khali nahi ho sakta.");
            for (int ci = 0; ci < userPassword.Length; ci++)
            {
                if (userPassword[ci] > 255)
                    throw new ArgumentException("RC4 PDF password me sirf standard ASCII / Latin-1 characters (0-255) allowed hain. Unicode/Hindi characters supported nahi hain.");
            }

            var reader = new PdfDocumentReader(plainPdfBytes);
            if (reader.IsEncrypted)
                throw new InvalidOperationException("Ye PDF pehle se password-protected hai. Pehle Unlock karein.");

            var rootRef = reader.Trailer.Get("Root") as PdfRef;
            if (rootRef == null)
                throw new InvalidDataException("Invalid PDF: /Root nahi mila.");

            // Generate random 16-byte document /ID and independent 32-byte owner password bytes
            byte[] fileId = new byte[16];
            byte[] ownerPwdBytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(fileId);
                rng.GetBytes(ownerPwdBytes);
            }

            // Standard permissions: -4 allows printing, copying & annotations once opened with password
            int permissions = -4;
            byte[] userPwdBytes = PadPassword(userPassword);

            byte[] oEntry = ComputeOwnerEntry(ownerPwdBytes, userPwdBytes, 3, 16);
            byte[] encKey = ComputeFileEncryptionKey(userPwdBytes, oEntry, permissions, fileId, 3, 16);
            byte[] uEntry = ComputeUserEntry(encKey, fileId, 3);

            // Collect and clone all live non-system objects cleanly (skip free entries, /XRef, and /ObjStm)
            var objNums = new List<int>(reader.GetXRefObjectNumbers());
            objNums.Sort();
            var idMap = new Dictionary<int, int>();
            var objects = new List<PdfVal>();
            foreach (int oldId in objNums)
            {
                byte et; long eo; int eg;
                if (!reader.TryGetXRefEntry(oldId, out et, out eo, out eg) || et == 0) continue;
                PdfVal val = reader.GetObject(oldId);
                if (val == null || val is PdfNull) continue;
                if (val is PdfStream)
                {
                    var tName = reader.Resolve(((PdfStream)val).Dict.Get("Type")) as PdfName;
                    if (tName != null && (tName.Name == "XRef" || tName.Name == "ObjStm")) continue;
                }
                objects.Add(null);
                idMap[oldId] = objects.Count;
            }
            for (int i = 0; i < objNums.Count; i++)
            {
                int oldId = objNums[i];
                int newId;
                if (!idMap.TryGetValue(oldId, out newId)) continue;
                PdfVal val = reader.GetObject(oldId);
                byte et; long eo; int eg;
                bool inObjStm = reader.TryGetXRefEntry(oldId, out et, out eo, out eg) && et == 2;
                objects[newId - 1] = RemapAndTransform(val, idMap, encKey, newId, 0, 16, !inObjStm, true);
            }

            // Build /Encrypt dictionary (V=2, R=3, Length=128)
            var encDict = new PdfDict();
            encDict.Set("Filter", new PdfName("Standard"));
            encDict.Set("V", new PdfNum(2));
            encDict.Set("R", new PdfNum(3));
            encDict.Set("Length", new PdfNum(128));
            encDict.Set("P", new PdfNum(permissions));
            encDict.Set("O", new PdfString(oEntry, true));
            encDict.Set("U", new PdfString(uEntry, true));
            objects.Add(encDict);
            int encObjId = objects.Count;

            int newRootId;
            if (!idMap.TryGetValue(rootRef.ObjNum, out newRootId))
                throw new InvalidDataException("Invalid PDF: remapped /Root nahi mila.");

            int newInfoId = 0;
            var infoRef = reader.Trailer.Get("Info") as PdfRef;
            if (infoRef != null) idMap.TryGetValue(infoRef.ObjNum, out newInfoId);

            string outVer = reader.HeaderVersion;
            if (string.IsNullOrEmpty(outVer) || string.CompareOrdinal(outVer, "1.4") < 0)
                outVer = "1.4";
            WriteCleanPdf(outputPath, outVer, objects, newRootId, newInfoId, encObjId, fileId);
        }

        /// <summary>
        /// Unlocks/removes password from an encrypted PDF (supports V=1/R=2 40-bit and V=2/R=3 128-bit RC4).
        /// Verifies BOTH User and Owner passwords!
        /// </summary>
        public static void DecryptPdfFileToFile(string inputPath, string password, string outputPath)
        {
            byte[] plain = DecryptPdfBytesToBytes(File.ReadAllBytes(inputPath), password);
            string dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            string tmpPath = outputPath + ".tmp";
            try
            {
                File.WriteAllBytes(tmpPath, plain);
                PdfLosslessSplitter.ReplaceFileAtomically(tmpPath, outputPath);
            }
            catch
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                throw;
            }
        }

        public static byte[] DecryptPdfBytesToBytes(byte[] data, string password)
        {
            var reader = new PdfDocumentReader(data);
            if (!reader.IsEncrypted)
                throw new InvalidOperationException("Ye PDF pehle se unlocked hai (isme koi password nahi laga hai).");

            var encDict = reader.Resolve(reader.Trailer.Get("Encrypt")) as PdfDict;
            if (encDict == null)
                throw new InvalidDataException("PDF /Encrypt dictionary unreadable hai.");

            var flt = reader.Resolve(encDict.Get("Filter")) as PdfName;
            if (flt == null || flt.Name != "Standard")
                throw new NotSupportedException("Unsupported PDF encryption filter.");

            int v = GetInt(encDict, reader, "V", 1);
            int r = GetInt(encDict, reader, "R", 2);
            if (r != 2 && r != 3)
            {
                string kind = r == 4 ? "AES-128 / Crypt Filters (R=4)" : ("AES-256 (R=" + r + ")");
                throw new NotSupportedException("Ye PDF " + kind + " encrypted hai. Abhi RC4 40/128-bit (V=1/2, R=2/3) supported hai.");
            }

            int bitLen = (v == 1) ? 40 : GetInt(encDict, reader, "Length", 40);
            int keyLen = Math.Max(5, Math.Min(16, bitLen / 8));
            int p = GetInt32Raw(encDict, reader, "P", 0);

            var oStr = reader.Resolve(encDict.Get("O")) as PdfString;
            var uStr = reader.Resolve(encDict.Get("U")) as PdfString;
            if (oStr == null || uStr == null)
                throw new InvalidDataException("PDF /O ya /U encryption keys missing hain.");

            byte[] fileId = new byte[0];
            var idArr = reader.Resolve(reader.Trailer.Get("ID")) as PdfArray;
            if (idArr != null && idArr.Count > 0)
            {
                var id0 = reader.Resolve(idArr[0]) as PdfString;
                if (id0 != null && id0.Bytes != null) fileId = id0.Bytes;
            }

            byte[] encKey = TryAuthenticate(password ?? "", oStr.Bytes, uStr.Bytes, p, fileId, r, keyLen);
            if (encKey == null)
                throw new UnauthorizedAccessException("Galat password! Kripya sahi password enter karein.");

            // Allow PdfDocumentReader to decrypt /ObjStm streams BEFORE reading compressed objects (ISO 32000-1 §7.6.1)!
            reader.SetStreamDecryptor((sObjId, sGen, raw) =>
            {
                byte[] sk = DeriveObjectKey(encKey, sObjId, sGen);
                return Rc4(sk, raw);
            });

            var encRef = reader.Trailer.Get("Encrypt") as PdfRef;
            int skipEncId = encRef != null ? encRef.ObjNum : -1;

            var rootRef = reader.Trailer.Get("Root") as PdfRef;
            if (rootRef == null)
                throw new InvalidDataException("Invalid PDF: /Root nahi mila.");

            var objNums = new List<int>(reader.GetXRefObjectNumbers());
            objNums.Sort();
            var idMap = new Dictionary<int, int>();
            var objects = new List<PdfVal>();
            foreach (int oldId in objNums)
            {
                if (oldId == skipEncId) continue;
                byte et; long eo; int eg;
                if (!reader.TryGetXRefEntry(oldId, out et, out eo, out eg) || et == 0) continue;
                PdfVal val = reader.GetObject(oldId);
                if (val == null || val is PdfNull) continue;
                if (val is PdfStream)
                {
                    var tName = reader.Resolve(((PdfStream)val).Dict.Get("Type")) as PdfName;
                    if (tName != null && (tName.Name == "XRef" || tName.Name == "ObjStm")) continue;
                }
                objects.Add(null);
                idMap[oldId] = objects.Count;
            }
            for (int i = 0; i < objNums.Count; i++)
            {
                int oldId = objNums[i];
                if (oldId == skipEncId) continue;
                int newId;
                if (!idMap.TryGetValue(oldId, out newId)) continue;
                byte et; long eo; int eg;
                reader.TryGetXRefEntry(oldId, out et, out eo, out eg);
                PdfVal val = reader.GetObject(oldId);
                // Type-2 objects came from already-decrypted /ObjStm; NEVER double-decrypt their strings!
                bool decryptStrings = (et != 2);
                objects[newId - 1] = RemapAndTransform(val, idMap, encKey, oldId, eg, keyLen, decryptStrings, false);
            }

            int newRootId;
            if (!idMap.TryGetValue(rootRef.ObjNum, out newRootId))
                throw new InvalidDataException("Invalid PDF: /Root missing after unlock.");

            int newInfoId = 0;
            var infoRef = reader.Trailer.Get("Info") as PdfRef;
            if (infoRef != null) idMap.TryGetValue(infoRef.ObjNum, out newInfoId);

            using (var ms = new MemoryStream())
            {
                WriteCleanPdfToStream(ms, reader.HeaderVersion, objects, newRootId, newInfoId, 0, fileId);
                return ms.ToArray();
            }
        }

        private static int GetInt(PdfDict d, PdfDocumentReader r, string key, int fallback)
        {
            var n = r.Resolve(d.Get(key)) as PdfNum;
            return n != null ? n.AsInt : fallback;
        }

        private static int GetInt32Raw(PdfDict d, PdfDocumentReader r, string key, int fallback)
        {
            var n = r.Resolve(d.Get(key)) as PdfNum;
            if (n == null) return fallback;
            return unchecked((int)(long)Math.Round(n.Value));
        }

        private static byte[] TryAuthenticate(string password, byte[] oBytes, byte[] uBytes, int p, byte[] fileId, int r, int keyLen)
        {
            byte[] pwdPad = PadPassword(password);

            // 1) Try as User password
            byte[] key = ComputeFileEncryptionKey(pwdPad, oBytes, p, fileId, r, keyLen);
            if (VerifyUserPassword(key, uBytes, fileId, r)) return key;

            // 2) Try as Owner password -> recover padded user password -> derive key
            byte[] recUserPad = RecoverUserPasswordFromOwner(pwdPad, oBytes, r, keyLen);
            key = ComputeFileEncryptionKey(recUserPad, oBytes, p, fileId, r, keyLen);
            if (VerifyUserPassword(key, uBytes, fileId, r)) return key;

            return null;
        }

        private static bool VerifyUserPassword(byte[] key, byte[] uEntry, byte[] fileId, int r)
        {
            byte[] computed = ComputeUserEntry(key, fileId, r);
            int cmpLen = (r >= 3) ? 16 : 32;
            if (uEntry.Length < cmpLen || computed.Length < cmpLen) return false;
            for (int i = 0; i < cmpLen; i++)
                if (uEntry[i] != computed[i]) return false;
            return true;
        }

        private static byte[] PadPassword(string pwd)
        {
            byte[] raw = string.IsNullOrEmpty(pwd) ? new byte[0] : Latin1.GetBytes(pwd);
            byte[] outB = new byte[32];
            int take = Math.Min(32, raw.Length);
            if (take > 0) Array.Copy(raw, 0, outB, 0, take);
            if (take < 32) Array.Copy(PdfPad, 0, outB, take, 32 - take);
            return outB;
        }

        private static byte[] ComputeOwnerEntry(byte[] ownerPad, byte[] userPad, int r, int keyLen)
        {
            using (var md5 = MD5.Create())
            {
                byte[] h = md5.ComputeHash(ownerPad);
                if (r >= 3)
                {
                    for (int i = 0; i < 50; i++)
                        h = md5.ComputeHash(h);
                }
                byte[] key = Slice(h, keyLen);
                byte[] res = Rc4(key, userPad);
                if (r >= 3)
                {
                    for (int i = 1; i <= 19; i++)
                    {
                        byte[] tk = new byte[key.Length];
                        for (int j = 0; j < key.Length; j++) tk[j] = (byte)(key[j] ^ i);
                        res = Rc4(tk, res);
                    }
                }
                return res;
            }
        }

        private static byte[] RecoverUserPasswordFromOwner(byte[] ownerPad, byte[] oEntry, int r, int keyLen)
        {
            using (var md5 = MD5.Create())
            {
                byte[] h = md5.ComputeHash(ownerPad);
                if (r >= 3)
                {
                    for (int i = 0; i < 50; i++)
                        h = md5.ComputeHash(h);
                }
                byte[] key = Slice(h, keyLen);
                byte[] res = (byte[])oEntry.Clone();
                if (r >= 3)
                {
                    for (int i = 19; i >= 1; i--)
                    {
                        byte[] tk = new byte[key.Length];
                        for (int j = 0; j < key.Length; j++) tk[j] = (byte)(key[j] ^ i);
                        res = Rc4(tk, res);
                    }
                }
                return Rc4(key, res);
            }
        }

        private static byte[] ComputeFileEncryptionKey(byte[] userPad, byte[] oEntry, int p, byte[] fileId, int r, int keyLen)
        {
            using (var md5 = MD5.Create())
            using (var ms = new MemoryStream())
            {
                ms.Write(userPad, 0, Math.Min(32, userPad.Length));
                ms.Write(oEntry, 0, Math.Min(32, oEntry.Length));
                ms.WriteByte((byte)(p & 0xFF));
                ms.WriteByte((byte)((p >> 8) & 0xFF));
                ms.WriteByte((byte)((p >> 16) & 0xFF));
                ms.WriteByte((byte)((p >> 24) & 0xFF));
                if (fileId != null && fileId.Length > 0)
                    ms.Write(fileId, 0, fileId.Length);

                byte[] h = md5.ComputeHash(ms.ToArray());
                if (r >= 3)
                {
                    for (int i = 0; i < 50; i++)
                        h = md5.ComputeHash(Slice(h, keyLen));
                }
                return Slice(h, keyLen);
            }
        }

        private static byte[] ComputeUserEntry(byte[] encKey, byte[] fileId, int r)
        {
            if (r == 2) return Rc4(encKey, PdfPad);
            using (var md5 = MD5.Create())
            using (var ms = new MemoryStream())
            {
                ms.Write(PdfPad, 0, 32);
                if (fileId != null && fileId.Length > 0)
                    ms.Write(fileId, 0, fileId.Length);
                byte[] h = md5.ComputeHash(ms.ToArray());
                byte[] res = Rc4(encKey, h);
                for (int i = 1; i <= 19; i++)
                {
                    byte[] tk = new byte[encKey.Length];
                    for (int j = 0; j < encKey.Length; j++) tk[j] = (byte)(encKey[j] ^ i);
                    res = Rc4(tk, res);
                }
                byte[] outU = new byte[32];
                Array.Copy(res, 0, outU, 0, 16);
                return outU;
            }
        }

        private static byte[] DeriveObjectKey(byte[] fileKey, int objNum, int genNum)
        {
            byte[] buf = new byte[fileKey.Length + 5];
            Array.Copy(fileKey, 0, buf, 0, fileKey.Length);
            int o = fileKey.Length;
            buf[o] = (byte)(objNum & 0xFF);
            buf[o + 1] = (byte)((objNum >> 8) & 0xFF);
            buf[o + 2] = (byte)((objNum >> 16) & 0xFF);
            buf[o + 3] = (byte)(genNum & 0xFF);
            buf[o + 4] = (byte)((genNum >> 8) & 0xFF);
            using (var md5 = MD5.Create())
            {
                byte[] h = md5.ComputeHash(buf);
                return Slice(h, Math.Min(16, fileKey.Length + 5));
            }
        }

        private static byte[] Rc4(byte[] key, byte[] data)
        {
            if (data == null || data.Length == 0) return new byte[0];
            byte[] s = new byte[256];
            for (int i = 0; i < 256; i++) s[i] = (byte)i;
            int j = 0;
            for (int i = 0; i < 256; i++)
            {
                j = (j + s[i] + key[i % key.Length]) & 0xFF;
                byte t = s[i]; s[i] = s[j]; s[j] = t;
            }
            byte[] outB = new byte[data.Length];
            int ii = 0; j = 0;
            for (int k = 0; k < data.Length; k++)
            {
                ii = (ii + 1) & 0xFF;
                j = (j + s[ii]) & 0xFF;
                byte t = s[ii]; s[ii] = s[j]; s[j] = t;
                outB[k] = (byte)(data[k] ^ s[(s[ii] + s[j]) & 0xFF]);
            }
            return outB;
        }

        private static byte[] Slice(byte[] src, int len)
        {
            byte[] dst = new byte[len];
            Array.Copy(src, 0, dst, 0, Math.Min(len, src.Length));
            return dst;
        }

        private static PdfVal RemapAndTransform(PdfVal v, Dictionary<int, int> idMap, byte[] fileKey, int objNumForCrypt, int genForCrypt, int keyLen, bool transformStrings, bool isEncrypt)
        {
            if (v == null) return PdfNull.Instance;
            if (v is PdfRef)
            {
                int oldRef = ((PdfRef)v).ObjNum;
                int mapped;
                return idMap.TryGetValue(oldRef, out mapped) ? (PdfVal)new PdfRef(mapped, 0) : PdfNull.Instance;
            }
            if (v is PdfString)
            {
                var ps = (PdfString)v;
                if (!transformStrings || ps.Bytes == null || ps.Bytes.Length == 0)
                    return new PdfString(ps.Bytes != null ? (byte[])ps.Bytes.Clone() : new byte[0], ps.IsHex);
                byte[] objKey = DeriveObjectKey(fileKey, objNumForCrypt, genForCrypt);
                // RC4 is symmetric (encrypt == decrypt)
                return new PdfString(Rc4(objKey, ps.Bytes), ps.IsHex);
            }
            if (v is PdfArray)
            {
                var src = (PdfArray)v;
                var dst = new PdfArray();
                for (int i = 0; i < src.Items.Count; i++)
                    dst.Items.Add(RemapAndTransform(src.Items[i], idMap, fileKey, objNumForCrypt, genForCrypt, keyLen, transformStrings, isEncrypt));
                return dst;
            }
            if (v is PdfDict)
            {
                var src = (PdfDict)v;
                var dst = new PdfDict();
                foreach (var k in src.Order)
                {
                    // Never transform /ID entries inside dicts
                    bool tf = transformStrings && k != "ID";
                    dst.Set(k, RemapAndTransform(src.Get(k), idMap, fileKey, objNumForCrypt, genForCrypt, keyLen, tf, isEncrypt));
                }
                return dst;
            }
            if (v is PdfStream)
            {
                var src = (PdfStream)v;
                var dstDict = (PdfDict)RemapAndTransform(src.Dict, idMap, fileKey, objNumForCrypt, genForCrypt, keyLen, transformStrings, isEncrypt);
                byte[] objKey = DeriveObjectKey(fileKey, objNumForCrypt, genForCrypt);
                byte[] data = Rc4(objKey, src.RawData);
                dstDict.Set("Length", new PdfNum(data.Length));
                return new PdfStream(dstDict, data);
            }
            return v;
        }

        private static void WriteCleanPdf(string path, string version, List<PdfVal> objects, int rootId, int infoId, int encObjId, byte[] fileId)
        {
            string tmp = path + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                {
                    WriteCleanPdfToStream(fs, version, objects, rootId, infoId, encObjId, fileId);
                }
                PdfLosslessSplitter.ReplaceFileAtomically(tmp, path);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        private static void WriteCleanPdfToStream(Stream fs, string version, List<PdfVal> objects, int rootId, int infoId, int encObjId, byte[] fileId)
        {
            {
                WriteAscii(fs, "%PDF-" + (string.IsNullOrEmpty(version) ? "1.4" : version) + "\n%\xE2\xE3\xCF\xD3\n");
                long[] offsets = new long[objects.Count];
                for (int i = 0; i < objects.Count; i++)
                {
                    offsets[i] = fs.Position;
                    WriteAscii(fs, (i + 1).ToString(CultureInfo.InvariantCulture) + " 0 obj\n");
                    WriteVal(fs, objects[i] ?? PdfNull.Instance);
                    WriteAscii(fs, "\nendobj\n");
                }
                long xrefPos = fs.Position;
                WriteAscii(fs, "xref\n0 " + (objects.Count + 1).ToString(CultureInfo.InvariantCulture) + "\n");
                WriteAscii(fs, "0000000000 65535 f \n");
                for (int i = 0; i < offsets.Length; i++)
                    WriteAscii(fs, offsets[i].ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");

                var tr = new StringBuilder();
                tr.Append("trailer\n<< /Size ").Append(objects.Count + 1).Append(" /Root ").Append(rootId).Append(" 0 R");
                if (infoId > 0) tr.Append(" /Info ").Append(infoId).Append(" 0 R");
                if (encObjId > 0) tr.Append(" /Encrypt ").Append(encObjId).Append(" 0 R");
                if (fileId != null && fileId.Length > 0)
                {
                    string hex = BitConverter.ToString(fileId).Replace("-", "");
                    tr.Append(" /ID [<").Append(hex).Append("> <").Append(hex).Append(">]");
                }
                tr.Append(" >>\nstartxref\n").Append(xrefPos).Append("\n%%EOF\n");
                WriteAscii(fs, tr.ToString());
            }
        }

        private static void WriteVal(Stream s, PdfVal v)
        {
            if (v is PdfNull) WriteAscii(s, "null");
            else if (v is PdfBool) WriteAscii(s, ((PdfBool)v).Value ? "true" : "false");
            else if (v is PdfNum) WriteAscii(s, ((PdfNum)v).Raw);
            else if (v is PdfRef)
            {
                var r = (PdfRef)v;
                WriteAscii(s, r.ObjNum.ToString(CultureInfo.InvariantCulture) + " " + r.GenNum.ToString(CultureInfo.InvariantCulture) + " R");
            }
            else if (v is PdfName) WriteName(s, ((PdfName)v).Name);
            else if (v is PdfString)
            {
                var ps = (PdfString)v;
                if (ps.IsHex)
                {
                    WriteAscii(s, "<" + BitConverter.ToString(ps.Bytes).Replace("-", "") + ">");
                }
                else
                {
                    s.WriteByte((byte)'(');
                    foreach (byte b in ps.Bytes)
                    {
                        if (b == '(' || b == ')' || b == '\\') { s.WriteByte((byte)'\\'); s.WriteByte(b); }
                        else if (b == '\r') WriteAscii(s, "\\r");
                        else if (b == '\n') WriteAscii(s, "\\n");
                        else s.WriteByte(b);
                    }
                    s.WriteByte((byte)')');
                }
            }
            else if (v is PdfArray)
            {
                var a = (PdfArray)v;
                s.WriteByte((byte)'[');
                for (int i = 0; i < a.Count; i++) { if (i > 0) s.WriteByte((byte)' '); WriteVal(s, a[i]); }
                s.WriteByte((byte)']');
            }
            else if (v is PdfDict)
            {
                var d = (PdfDict)v;
                WriteAscii(s, "<<");
                foreach (var k in d.Order) { s.WriteByte((byte)' '); WriteName(s, k); s.WriteByte((byte)' '); WriteVal(s, d.Map[k]); }
                WriteAscii(s, " >>");
            }
            else if (v is PdfStream)
            {
                var stm = (PdfStream)v;
                stm.Dict.Set("Length", new PdfNum(stm.RawData.Length));
                WriteVal(s, stm.Dict);
                WriteAscii(s, "\nstream\n");
                if (stm.RawData.Length > 0) s.Write(stm.RawData, 0, stm.RawData.Length);
                WriteAscii(s, "\nendstream");
            }
        }

        private static void WriteName(Stream s, string name)
        {
            s.WriteByte((byte)'/');
            byte[] bytes = Latin1.GetBytes(name);
            foreach (byte b in bytes)
            {
                if (b < 33 || b > 126 || b == '#' || b == '/' || b == '(' || b == ')' ||
                    b == '<' || b == '>' || b == '[' || b == ']' || b == '{' || b == '}' || b == '%')
                    WriteAscii(s, "#" + b.ToString("X2"));
                else
                    s.WriteByte(b);
            }
        }

        private static void WriteAscii(Stream s, string text)
        {
            byte[] bytes = Latin1.GetBytes(text);
            s.Write(bytes, 0, bytes.Length);
        }
    }
}
