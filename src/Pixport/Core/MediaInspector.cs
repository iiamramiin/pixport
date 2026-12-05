using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Pixport.Core
{
    /// <summary>
    /// Reads the "date taken" from JPEG / HEIC (EXIF) and MOV / MP4 (movie header) files,
    /// and does a cheap completeness check. Never throws: unknown or broken files give null / true.
    /// </summary>
    public static class MediaInspector
    {
        private const int MaxMetaBytes = 4 * 1024 * 1024;

        public static DateTime? TryReadDateTaken(string path)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024))
                {
                    var head = new byte[12];
                    if (ReadFully(fs, head, 0, head.Length) < 12) return null;

                    if (head[0] == 0xFF && head[1] == 0xD8)
                        return ReadJpegDate(fs);

                    var type = Encoding.ASCII.GetString(head, 4, 4);
                    if (type == "ftyp")
                    {
                        var brand = Encoding.ASCII.GetString(head, 8, 4);
                        if (IsHeifBrand(brand)) return ReadHeifDate(fs);
                        return ReadMovieDate(fs);
                    }
                    if (type == "moov" || type == "wide" || type == "mdat" || type == "free" || type == "skip")
                        return ReadMovieDate(fs);
                }
            }
            catch (Exception)
            {
                // Unreadable metadata is not an error: we fall back to other dates.
            }
            return null;
        }

        /// <summary>
        /// Cheap check that a file isn't cut short: JPEG must end with an end-of-image marker,
        /// HEIC / MOV / MP4 boxes must add up exactly to the file length. Other types pass.
        /// </summary>
        public static bool LooksComplete(string path)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024))
                {
                    long len = fs.Length;
                    if (len < 12) return false;
                    var head = new byte[12];
                    ReadFully(fs, head, 0, 12);

                    if (head[0] == 0xFF && head[1] == 0xD8)
                    {
                        // Find the last non-zero bytes; must be FF D9.
                        int tailLen = (int)Math.Min(len, 4096);
                        var tail = new byte[tailLen];
                        fs.Position = len - tailLen;
                        ReadFully(fs, tail, 0, tailLen);
                        int i = tailLen - 1;
                        while (i > 0 && tail[i] == 0) i--;
                        return i >= 1 && tail[i - 1] == 0xFF && tail[i] == 0xD9;
                    }

                    var type = Encoding.ASCII.GetString(head, 4, 4);
                    if (type == "ftyp" || type == "moov" || type == "wide" || type == "mdat" || type == "free" || type == "skip")
                    {
                        long pos = 0;
                        while (pos < len)
                        {
                            if (len - pos < 8) return false;
                            fs.Position = pos;
                            if (!ReadBoxHeader(fs, len, out long boxSize, out _, out _)) return false;
                            if (boxSize == 0) return true; // "extends to end of file"
                            pos += boxSize;
                        }
                        return pos == len;
                    }
                    return true;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        // ---------------------------------------------------------------- JPEG

        private static DateTime? ReadJpegDate(Stream s)
        {
            s.Position = 2;
            var two = new byte[2];
            while (true)
            {
                int b = s.ReadByte();
                if (b < 0) return null;
                if (b != 0xFF) return null;
                int marker = s.ReadByte();
                while (marker == 0xFF) marker = s.ReadByte(); // fill bytes
                if (marker < 0 || marker == 0xD9 || marker == 0xDA) return null; // EOI / start of scan
                if (marker >= 0xD0 && marker <= 0xD7) continue; // RST markers have no length
                if (ReadFully(s, two, 0, 2) < 2) return null;
                int segLen = (two[0] << 8) | two[1];
                if (segLen < 2) return null;
                int payloadLen = segLen - 2;
                if (marker == 0xE1 && payloadLen > 14)
                {
                    var payload = new byte[payloadLen];
                    if (ReadFully(s, payload, 0, payloadLen) < payloadLen) return null;
                    if (payload[0] == (byte)'E' && payload[1] == (byte)'x' && payload[2] == (byte)'i' && payload[3] == (byte)'f' &&
                        payload[4] == 0 && payload[5] == 0)
                    {
                        var d = ParseTiffExifDate(payload, 6);
                        if (d.HasValue) return d;
                    }
                }
                else
                {
                    s.Seek(payloadLen, SeekOrigin.Current);
                }
            }
        }

        // ---------------------------------------------------------------- EXIF / TIFF

        /// <summary>Parses a TIFF header at <paramref name="start"/> and returns DateTimeOriginal (or a fallback).</summary>
        internal static DateTime? ParseTiffExifDate(byte[] buf, int start)
        {
            if (buf.Length - start < 8) return null;
            bool le;
            if (buf[start] == (byte)'I' && buf[start + 1] == (byte)'I') le = true;
            else if (buf[start] == (byte)'M' && buf[start + 1] == (byte)'M') le = false;
            else return null;
            if (U16(buf, start + 2, le) != 42) return null;

            long ifd0 = U32(buf, start + 4, le);
            string dateTime = null, original = null, digitized = null;
            long exifIfd = -1;

            ReadIfd(buf, start, ifd0, le, (tag, typ, count, valueOffsetPos) =>
            {
                if (tag == 0x8769) exifIfd = U32(buf, valueOffsetPos, le);
                else if (tag == 0x0132) dateTime = ReadAscii(buf, start, typ, count, valueOffsetPos, le);
            });
            if (exifIfd > 0)
            {
                ReadIfd(buf, start, exifIfd, le, (tag, typ, count, valueOffsetPos) =>
                {
                    if (tag == 0x9003) original = ReadAscii(buf, start, typ, count, valueOffsetPos, le);
                    else if (tag == 0x9004) digitized = ReadAscii(buf, start, typ, count, valueOffsetPos, le);
                });
            }
            return ParseExifDate(original) ?? ParseExifDate(digitized) ?? ParseExifDate(dateTime);
        }

        private static void ReadIfd(byte[] buf, int tiffStart, long ifdOffset, bool le, Action<int, int, long, int> onEntry)
        {
            long pos = tiffStart + ifdOffset;
            if (ifdOffset <= 0 || pos + 2 > buf.Length) return;
            int count = U16(buf, (int)pos, le);
            pos += 2;
            for (int i = 0; i < count && pos + 12 <= buf.Length; i++, pos += 12)
            {
                int tag = U16(buf, (int)pos, le);
                int typ = U16(buf, (int)pos + 2, le);
                long n = U32(buf, (int)pos + 4, le);
                onEntry(tag, typ, n, (int)pos + 8);
            }
        }

        private static string ReadAscii(byte[] buf, int tiffStart, int type, long count, int valuePos, bool le)
        {
            if (type != 2 || count <= 0 || count > 64) return null;
            long dataPos = count <= 4 ? valuePos : tiffStart + U32(buf, valuePos, le);
            if (dataPos < 0 || dataPos + count > buf.Length) return null;
            return Encoding.ASCII.GetString(buf, (int)dataPos, (int)count).TrimEnd('\0', ' ');
        }

        internal static DateTime? ParseExifDate(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim();
            if (s.Length > 19) s = s.Substring(0, 19);
            string[] formats = { "yyyy:MM:dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss", "yyyy:MM:dd HH:mm", "yyyy-MM-ddTHH:mm:ss" };
            if (DateTime.TryParseExact(s, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && Naming.IsPlausible(d))
                return d;
            return null;
        }

        // ---------------------------------------------------------------- HEIF / HEIC

        private static bool IsHeifBrand(string brand)
        {
            switch (brand)
            {
                case "heic": case "heix": case "heim": case "heis": case "hevc": case "hevx":
                case "mif1": case "msf1": case "avif": case "avis":
                    return true;
                default:
                    return false;
            }
        }

        private static DateTime? ReadHeifDate(Stream s)
        {
            long len = s.Length;
            long pos = 0;
            while (pos + 8 <= len)
            {
                s.Position = pos;
                if (!ReadBoxHeader(s, len, out long size, out string type, out int headerLen)) return null;
                if (size == 0) size = len - pos;
                if (type == "meta")
                {
                    if (size > MaxMetaBytes) return null;
                    var meta = new byte[size - headerLen];
                    if (ReadFully(s, meta, 0, meta.Length) < meta.Length) return null;
                    return ParseHeifMeta(meta, s);
                }
                pos += size;
            }
            return null;
        }

        private static DateTime? ParseHeifMeta(byte[] meta, Stream file)
        {
            // 'meta' is a full box: 4 bytes version/flags, then child boxes.
            uint exifItemId = 0;
            bool haveExifId = false;
            byte[] iloc = null;
            byte[] idat = null;
            int p = 4;
            while (p + 8 <= meta.Length)
            {
                long size = BE32(meta, p);
                string type = Encoding.ASCII.GetString(meta, p + 4, 4);
                int hdr = 8;
                if (size == 1) { if (p + 16 > meta.Length) break; size = (long)BE64(meta, p + 8); hdr = 16; }
                else if (size == 0) size = meta.Length - p;
                if (size < hdr || p + size > meta.Length) break;
                int body = p + hdr;
                int bodyLen = (int)size - hdr;

                if (type == "iinf")
                {
                    haveExifId = FindExifItem(meta, body, bodyLen, out exifItemId);
                }
                else if (type == "iloc")
                {
                    iloc = new byte[bodyLen];
                    Buffer.BlockCopy(meta, body, iloc, 0, bodyLen);
                }
                else if (type == "idat")
                {
                    idat = new byte[bodyLen];
                    Buffer.BlockCopy(meta, body, idat, 0, bodyLen);
                }
                p += (int)size;
            }
            if (!haveExifId || iloc == null) return null;

            if (!FindItemLocation(iloc, exifItemId, out int method, out long offset, out long length)) return null;
            if (length <= 8 || length > MaxMetaBytes) return null;

            byte[] exif = new byte[length];
            if (method == 0)
            {
                if (offset < 0 || offset + length > file.Length) return null;
                file.Position = offset;
                if (ReadFully(file, exif, 0, (int)length) < length) return null;
            }
            else if (method == 1 && idat != null)
            {
                if (offset < 0 || offset + length > idat.Length) return null;
                Buffer.BlockCopy(idat, (int)offset, exif, 0, (int)length);
            }
            else
            {
                return null;
            }

            // Exif item: 4-byte offset to the TIFF header, optionally followed by "Exif\0\0".
            long tiff = 4 + BE32(exif, 0);
            if (tiff + 6 <= exif.Length && exif[tiff] == (byte)'E' && exif[tiff + 1] == (byte)'x' &&
                exif[tiff + 2] == (byte)'i' && exif[tiff + 3] == (byte)'f')
            {
                tiff += 6;
            }
            if (tiff < 0 || tiff >= exif.Length) return null;
            return ParseTiffExifDate(exif, (int)tiff);
        }

        private static bool FindExifItem(byte[] b, int start, int len, out uint itemId)
        {
            itemId = 0;
            int end = start + len;
            if (len < 6) return false;
            int version = b[start];
            int p = start + 4;
            uint count;
            if (version == 0) { count = (uint)BE16(b, p); p += 2; }
            else { count = (uint)BE32(b, p); p += 4; }

            for (uint i = 0; i < count && p + 8 <= end; i++)
            {
                long size = BE32(b, p);
                string type = Encoding.ASCII.GetString(b, p + 4, 4);
                if (size < 8 || p + size > end) return false;
                if (type == "infe")
                {
                    int q = p + 8;
                    int v = b[q];
                    q += 4;
                    if (v >= 2)
                    {
                        uint id;
                        if (v == 2) { id = (uint)BE16(b, q); q += 2; }
                        else { id = (uint)BE32(b, q); q += 4; }
                        q += 2; // protection index
                        if (q + 4 <= p + size)
                        {
                            string itemType = Encoding.ASCII.GetString(b, q, 4);
                            if (itemType == "Exif") { itemId = id; return true; }
                        }
                    }
                }
                p += (int)size;
            }
            return false;
        }

        private static bool FindItemLocation(byte[] b, uint wantedId, out int method, out long offset, out long length)
        {
            method = 0; offset = 0; length = 0;
            if (b.Length < 8) return false;
            int version = b[0];
            int p = 4;
            int offsetSize = b[p] >> 4, lengthSize = b[p] & 0xF;
            int baseOffsetSize = b[p + 1] >> 4, indexSize = (version == 1 || version == 2) ? (b[p + 1] & 0xF) : 0;
            p += 2;
            uint count;
            if (version < 2) { count = (uint)BE16(b, p); p += 2; }
            else { count = (uint)BE32(b, p); p += 4; }

            for (uint i = 0; i < count; i++)
            {
                if (p + 2 > b.Length) return false;
                uint id;
                if (version < 2) { id = (uint)BE16(b, p); p += 2; }
                else { if (p + 4 > b.Length) return false; id = (uint)BE32(b, p); p += 4; }

                int m = 0;
                if (version == 1 || version == 2) { if (p + 2 > b.Length) return false; m = BE16(b, p) & 0xF; p += 2; }
                p += 2; // data_reference_index
                long baseOffset = ReadSized(b, ref p, baseOffsetSize);
                if (p + 2 > b.Length) return false;
                int extents = BE16(b, p); p += 2;
                if (extents > 1024) return false; // corrupt
                long firstOffset = 0, firstLength = 0;
                for (int e = 0; e < extents; e++)
                {
                    if (indexSize > 0) ReadSized(b, ref p, indexSize);
                    long eo = ReadSized(b, ref p, offsetSize);
                    long el = ReadSized(b, ref p, lengthSize);
                    if (p > b.Length) return false;
                    if (e == 0) { firstOffset = eo; firstLength = el; }
                }
                if (id == wantedId)
                {
                    if (extents < 1) return false;
                    method = m;
                    offset = baseOffset + firstOffset;
                    length = firstLength;
                    return true;
                }
            }
            return false;
        }

        private static long ReadSized(byte[] b, ref int p, int size)
        {
            long v;
            switch (size)
            {
                case 0: return 0;
                case 4: v = p + 4 <= b.Length ? BE32(b, p) : 0; break;
                case 8: v = p + 8 <= b.Length ? (long)BE64(b, p) : 0; break;
                default: v = 0; break; // unsupported size: give up on this field
            }
            p += size;
            return v;
        }

        // ---------------------------------------------------------------- QuickTime / MP4

        private static DateTime? ReadMovieDate(Stream s)
        {
            long len = s.Length;
            long pos = 0;
            while (pos + 8 <= len)
            {
                s.Position = pos;
                if (!ReadBoxHeader(s, len, out long size, out string type, out int hdr)) return null;
                if (size == 0) size = len - pos;
                if (type == "moov")
                {
                    long end = pos + size;
                    long p = pos + hdr;
                    while (p + 8 <= end)
                    {
                        s.Position = p;
                        if (!ReadBoxHeader(s, end, out long cs, out string ct, out int chdr)) return null;
                        if (cs == 0) cs = end - p;
                        if (ct == "mvhd")
                        {
                            var h = new byte[12];
                            if (ReadFully(s, h, 0, 12) < 12) return null;
                            int version = h[0];
                            ulong secs = version == 1 ? BE64(h, 4) : (ulong)BE32(h, 4);
                            if (secs == 0) return null;
                            var utc = new DateTime(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(secs);
                            var local = utc.ToLocalTime();
                            return Naming.IsPlausible(local) ? local : (DateTime?)null;
                        }
                        p += cs;
                    }
                    return null;
                }
                pos += size;
            }
            return null;
        }

        // ---------------------------------------------------------------- helpers

        private static bool ReadBoxHeader(Stream s, long limit, out long size, out string type, out int headerLen)
        {
            size = 0; type = null; headerLen = 8;
            long start = s.Position;
            var h = new byte[16];
            if (ReadFully(s, h, 0, 8) < 8) return false;
            size = BE32(h, 0);
            type = Encoding.ASCII.GetString(h, 4, 4);
            if (size == 1)
            {
                if (ReadFully(s, h, 8, 8) < 8) return false;
                size = (long)BE64(h, 8);
                headerLen = 16;
            }
            if (size == 0) return true;
            if (size < headerLen || start + size > limit) return false;
            return true;
        }

        private static int ReadFully(Stream s, byte[] buf, int offset, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = s.Read(buf, offset + total, count - total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        private static int U16(byte[] b, int p, bool le) =>
            p + 2 > b.Length ? 0 : le ? b[p] | (b[p + 1] << 8) : (b[p] << 8) | b[p + 1];

        private static long U32(byte[] b, int p, bool le) =>
            p + 4 > b.Length ? 0 : le
                ? (long)(uint)(b[p] | (b[p + 1] << 8) | (b[p + 2] << 16) | (b[p + 3] << 24))
                : (long)(uint)((b[p] << 24) | (b[p + 1] << 16) | (b[p + 2] << 8) | b[p + 3]);

        private static int BE16(byte[] b, int p) => (b[p] << 8) | b[p + 1];

        private static long BE32(byte[] b, long p) =>
            (long)(uint)((b[p] << 24) | (b[p + 1] << 16) | (b[p + 2] << 8) | b[p + 3]);

        private static ulong BE64(byte[] b, int p) => ((ulong)BE32(b, p) << 32) | (ulong)BE32(b, p + 4);
    }
}
