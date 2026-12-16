using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace UltraPad.Helpers
{
    // The classic Windows editor stores pasted pictures as metafiles (\wmetafile8 or \emfblip) that only wrap a bitmap.
    // The editor can't draw metafiles, so the bitmap is taken out of them and stored as PNG instead.
    public static class LegacyPictures
    {
        private const string Placeholder = @"{\b [Unsupported picture]}";

        public static async Task<string> ConvertAsync(string rtf)
        {
            if (string.IsNullOrEmpty(rtf) || (rtf.IndexOf(@"\wmetafile", StringComparison.Ordinal) < 0 &&
                                              rtf.IndexOf(@"\emfblip", StringComparison.Ordinal) < 0))
            {
                return rtf;
            }

            // Old documents can be very large (every picture is an uncompressed bitmap written out as
            // hex text), so this runs off the UI thread, finds the \nonshppict groups once instead of
            // once per picture, and converts several pictures at the same time.
            return await Task.Run(async () =>
            {
                List<Tuple<int, int>> skipped = GroupRanges(rtf, "nonshppict");
                var pieces = new List<object>();
                var jobs = new List<Task<string>>();
                int i = 0;
                while (i < rtf.Length)
                {
                    int pict = FindControlWord(rtf, "pict", i);
                    if (pict < 0) break;

                    int start = GroupStart(rtf, pict);
                    int end = start < 0 ? -1 : GroupEnd(rtf, start);
                    if (start < i || end < 0)
                    {
                        pieces.Add(rtf.Substring(i, pict + 5 - i));
                        i = pict + 5;
                        continue;
                    }

                    pieces.Add(rtf.Substring(i, start - i));
                    bool metafile = IndexOfInRange(rtf, @"\wmetafile", start, end) >= 0 ||
                                    IndexOfInRange(rtf, @"\emfblip", start, end) >= 0;

                    // Word puts a metafile copy in \nonshppict next to the real picture; the editor skips that group anyway
                    if (!metafile || Inside(skipped, start))
                    {
                        pieces.Add(rtf.Substring(start, end - start));
                    }
                    else
                    {
                        string block = rtf.Substring(start, end - start);
                        Task<string> job = ConvertLimitedAsync(block, ConvertBlockAsync, Placeholder);
                        jobs.Add(job);
                        pieces.Add(job);
                    }
                    i = end;
                }
                if (i < rtf.Length) pieces.Add(rtf.Substring(i));

                await Task.WhenAll(jobs);
                return Join(pieces, rtf.Length);
            });
        }

        // WordPad shows "Some content is blocked" for pictures stored as PNG or JPEG and only draws
        // them after "Unblock". It stores every picture itself as a Windows metafile that wraps the
        // bitmap, which it trusts, so a document saved here does the same: \pngblip and \jpegblip
        // pictures are written as \wmetafile8 with the bitmap inside, at the same size, scale and
        // cropping. (Pictures are turned back into PNG when the document is opened again.)
        public static async Task<string> ToWordPadPicturesAsync(string rtf)
        {
            if (string.IsNullOrEmpty(rtf) || (rtf.IndexOf(@"\pngblip", StringComparison.Ordinal) < 0 &&
                                              rtf.IndexOf(@"\jpegblip", StringComparison.Ordinal) < 0))
            {
                return rtf;
            }

            return await Task.Run(async () =>
            {
                var pieces = new List<object>();
                var jobs = new List<Task<string>>();
                int i = 0;
                while (i < rtf.Length)
                {
                    int pict = FindControlWord(rtf, "pict", i);
                    if (pict < 0) break;

                    int start = GroupStart(rtf, pict);
                    int end = start < 0 ? -1 : GroupEnd(rtf, start);
                    if (start < i || end < 0)
                    {
                        pieces.Add(rtf.Substring(i, pict + 5 - i));
                        i = pict + 5;
                        continue;
                    }

                    pieces.Add(rtf.Substring(i, start - i));
                    string block = rtf.Substring(start, end - start);
                    bool blip = block.IndexOf(@"\pngblip", StringComparison.Ordinal) >= 0 ||
                                block.IndexOf(@"\jpegblip", StringComparison.Ordinal) >= 0;
                    if (!blip)
                    {
                        pieces.Add(block);
                    }
                    else
                    {
                        // if a picture can't be converted it is kept as it is
                        Task<string> job = ConvertLimitedAsync(block, MetafileFromBlipAsync, block);
                        jobs.Add(job);
                        pieces.Add(job);
                    }
                    i = end;
                }
                if (i < rtf.Length) pieces.Add(rtf.Substring(i));

                await Task.WhenAll(jobs);
                return Join(pieces, rtf.Length);
            });
        }

        private static readonly System.Threading.SemaphoreSlim Workers =
            new System.Threading.SemaphoreSlim(Math.Max(1, Math.Min(4, Environment.ProcessorCount)));

        private static async Task<string> ConvertLimitedAsync(string block, Func<string, Task<string>> convert, string fallback)
        {
            await Workers.WaitAsync().ConfigureAwait(false);
            try
            {
                return await Task.Run(() => convert(block)).ConfigureAwait(false) ?? fallback;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("LegacyPictures: " + ex.Message);
                return fallback;
            }
            finally
            {
                Workers.Release();
            }
        }

        private static string Join(List<object> pieces, int capacity)
        {
            var output = new StringBuilder(capacity);
            foreach (object piece in pieces)
            {
                if (piece is string text) output.Append(text);
                else if (piece is Task<string> job) output.Append(job.Result);
            }
            return output.ToString();
        }

        private static int IndexOfInRange(string text, string value, int start, int end)
        {
            int count = end - start;
            return count < value.Length ? -1 : text.IndexOf(value, start, count, StringComparison.Ordinal);
        }

        private static List<Tuple<int, int>> GroupRanges(string rtf, string word)
        {
            var ranges = new List<Tuple<int, int>>();
            int from = 0;
            while (true)
            {
                int found = FindControlWord(rtf, word, from);
                if (found < 0) break;
                int start = GroupStart(rtf, found);
                if (start >= 0)
                {
                    int end = GroupEnd(rtf, start);
                    if (end > start)
                    {
                        ranges.Add(Tuple.Create(start, end));
                        from = end;
                        continue;
                    }
                }
                from = found + word.Length + 1;
            }
            return ranges;
        }

        private static bool Inside(List<Tuple<int, int>> ranges, int position)
        {
            foreach (Tuple<int, int> r in ranges)
            {
                if (position >= r.Item1 && position < r.Item2) return true;
                if (r.Item1 > position) break;
            }
            return false;
        }

        private static int FindControlWord(string rtf, string word, int from)
        {
            string token = "\\" + word;
            int index = from;
            while ((index = rtf.IndexOf(token, index, StringComparison.Ordinal)) >= 0)
            {
                int after = index + token.Length;
                bool escaped = index > 0 && rtf[index - 1] == '\\' && (index < 2 || rtf[index - 2] != '\\');
                if (!escaped && (after >= rtf.Length || !char.IsLetter(rtf[after]))) return index;
                index = after;
            }
            return -1;
        }

        // the '{' that opens the group a control word starts, e.g. "{\pict"
        private static int GroupStart(string rtf, int controlWord)
        {
            int j = controlWord - 1;
            while (j >= 0 && char.IsWhiteSpace(rtf[j])) j--;
            return j >= 0 && rtf[j] == '{' ? j : -1;
        }

        private static int GroupEnd(string rtf, int start)
        {
            int depth = 0;
            for (int j = start; j < rtf.Length; j++)
            {
                char c = rtf[j];
                if (c == '\\')
                {
                    j++;
                    continue;
                }
                if (c == '{') depth++;
                else if (c == '}' && --depth == 0) return j + 1;
            }
            return -1;
        }

        private sealed class PictureInfo
        {
            public readonly Dictionary<string, int> Words = new Dictionary<string, int>();
            public byte[] Data;
            public bool Emf;
        }

        private static PictureInfo Parse(string block)
        {
            var info = new PictureInfo();
            var hex = new StringBuilder();
            int j = 1;
            while (j < block.Length - 1)
            {
                char c = block[j];
                if (c == '\\')
                {
                    int k = j + 1;
                    while (k < block.Length && char.IsLetter(block[k])) k++;
                    string name = block.Substring(j + 1, k - j - 1);
                    int numberStart = k;
                    if (k < block.Length && (block[k] == '-' || char.IsDigit(block[k])))
                    {
                        k++;
                        while (k < block.Length && char.IsDigit(block[k])) k++;
                    }
                    if (name.Length == 0)
                    {
                        j = k + 1;
                        continue;
                    }
                    if (name == "bin") return null;
                    if (int.TryParse(block.Substring(numberStart, k - numberStart), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                    {
                        info.Words[name] = value;
                    }
                    if (name == "emfblip") info.Emf = true;
                    if (k < block.Length && block[k] == ' ') k++;
                    j = k;
                }
                else if (c == '{')
                {
                    int end = GroupEnd(block, j);
                    if (end < 0) return null;
                    j = end;
                }
                else
                {
                    if (Uri.IsHexDigit(c)) hex.Append(c);
                    j++;
                }
            }

            if (hex.Length < 2) return null;
            var data = new byte[hex.Length / 2];
            for (int b = 0; b < data.Length; b++)
            {
                data[b] = (byte)((HexValue(hex[2 * b]) << 4) | HexValue(hex[2 * b + 1]));
            }
            info.Data = data;
            return info;
        }

        private static int HexValue(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            return c - 'A' + 10;
        }

        private static async Task<string> ConvertBlockAsync(string block)
        {
            PictureInfo info = Parse(block);
            if (info?.Data == null) return null;

            byte[] dib = info.Emf ? DibFromEmf(info.Data) : DibFromWmf(info.Data);
            if (dib == null) return null;

            byte[] bmp = BmpFromDib(dib);
            if (bmp == null) return null;

            var png = await PngFromBmpAsync(bmp);
            if (png == null) return null;

            int width = png.Item2, height = png.Item3;
            info.Words.TryGetValue("picwgoal", out int goalWidth);
            info.Words.TryGetValue("pichgoal", out int goalHeight);
            if (goalWidth <= 0 || goalHeight <= 0)
            {
                // metafile \picw and \pich are in hundredths of a millimetre
                if (info.Words.TryGetValue("picw", out int w) && info.Words.TryGetValue("pich", out int h) && w > 0 && h > 0 && !info.Emf)
                {
                    goalWidth = (int)Math.Round(w * 1440.0 / 2540.0);
                    goalHeight = (int)Math.Round(h * 1440.0 / 2540.0);
                }
                else
                {
                    goalWidth = width * 15;
                    goalHeight = height * 15;
                }
            }

            var rtf = new StringBuilder(png.Item1.Length * 2 + 200);
            rtf.Append(@"{\pict\pngblip");
            rtf.Append(@"\picw").Append(width).Append(@"\pich").Append(height);
            rtf.Append(@"\picwgoal").Append(goalWidth).Append(@"\pichgoal").Append(goalHeight);
            foreach (string word in new[] { "picscalex", "picscaley", "piccropl", "piccropr", "piccropt", "piccropb" })
            {
                if (info.Words.TryGetValue(word, out int value)) rtf.Append('\\').Append(word).Append(value);
            }
            rtf.Append("\r\n");

            const string digits = "0123456789abcdef";
            byte[] bytes = png.Item1;
            for (int b = 0; b < bytes.Length; b++)
            {
                rtf.Append(digits[bytes[b] >> 4]).Append(digits[bytes[b] & 15]);
                if (b % 64 == 63) rtf.Append("\r\n");
            }
            rtf.Append('}');
            return rtf.ToString();
        }

        private static async Task<string> MetafileFromBlipAsync(string block)
        {
            PictureInfo info = Parse(block);
            if (info?.Data == null) return null;

            byte[] pixels;
            int width, height;
            using (var input = new InMemoryRandomAccessStream())
            {
                await input.WriteAsync(info.Data.AsBuffer());
                input.Seek(0);
                BitmapDecoder decoder = await BitmapDecoder.CreateAsync(input);
                width = (int)decoder.OrientedPixelWidth;
                height = (int)decoder.OrientedPixelHeight;
                if (width <= 0 || height <= 0 || width > 32767 || height > 32767) return null;
                PixelDataProvider data = await decoder.GetPixelDataAsync(
                    BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, new BitmapTransform(),
                    ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
                pixels = data.DetachPixelData();
            }
            if (pixels.Length < (long)width * height * 4) return null;

            byte[] wmf = BuildWmf(pixels, width, height);
            if (wmf == null) return null;

            info.Words.TryGetValue("picwgoal", out int goalWidth);
            info.Words.TryGetValue("pichgoal", out int goalHeight);
            if (goalWidth <= 0 || goalHeight <= 0)
            {
                goalWidth = width * 15;
                goalHeight = height * 15;
            }

            var rtf = new StringBuilder(wmf.Length * 2 + wmf.Length / 32 + 200);
            rtf.Append(@"{\pict\wmetafile8");
            // for metafiles \picw and \pich are in hundredths of a millimetre
            rtf.Append(@"\picw").Append((int)Math.Round(width * 2540.0 / 96.0)).Append(@"\pich").Append((int)Math.Round(height * 2540.0 / 96.0));
            rtf.Append(@"\picwgoal").Append(goalWidth).Append(@"\pichgoal").Append(goalHeight);
            foreach (string word in new[] { "picscalex", "picscaley", "piccropl", "piccropr", "piccropt", "piccropb" })
            {
                if (info.Words.TryGetValue(word, out int value)) rtf.Append('\\').Append(word).Append(value);
            }
            rtf.Append("\r\n");
            AppendHex(rtf, wmf);
            rtf.Append('}');
            return rtf.ToString();
        }

        // A Windows metafile (the data of \wmetafile8) that draws the bitmap: SETMAPMODE(8),
        // SETWINDOWORG, SETWINDOWEXT, one STRETCHDIB record with a 24-bit bottom-up DIB, EOF.
        // That is the layout WordPad writes. Returns null for a picture with transparent pixels,
        // which a 24-bit bitmap can't hold, so those stay PNG instead of being flattened onto white.
        internal static byte[] BuildWmf(byte[] pixels, int width, int height)
        {
            if (width <= 0 || height <= 0 || width > 32767 || height > 32767) return null;
            if (pixels == null || pixels.Length < (long)width * height * 4) return null;
            for (long i = 3, n = (long)width * height * 4; i < n; i += 4)
            {
                if (pixels[i] != 255) return null;
            }

            int stride = (width * 3 + 3) & ~3;
            long dibLength = 40L + (long)stride * height;
            long recordWords = (28 + dibLength) / 2;
            long totalWords = 9 + 4 + 5 + 5 + recordWords + 3;
            if (totalWords * 2 > int.MaxValue / 2 || recordWords > uint.MaxValue) return null;

            var wmf = new byte[totalWords * 2];
            int o = 0;
            // META_HEADER: type 1 (memory), 9 words, version 3.0, size in words, no objects, largest record, no members
            W16(wmf, ref o, 1); W16(wmf, ref o, 9); W16(wmf, ref o, 0x0300);
            W32(wmf, ref o, (uint)totalWords); W16(wmf, ref o, 0);
            W32(wmf, ref o, (uint)recordWords); W16(wmf, ref o, 0);
            // META_SETMAPMODE(MM_ANISOTROPIC)
            W32(wmf, ref o, 4); W16(wmf, ref o, 0x0103); W16(wmf, ref o, 8);
            // META_SETWINDOWORG (y, x) and META_SETWINDOWEXT (height, width)
            W32(wmf, ref o, 5); W16(wmf, ref o, 0x020B); W16(wmf, ref o, 0); W16(wmf, ref o, 0);
            W32(wmf, ref o, 5); W16(wmf, ref o, 0x020C); W16(wmf, ref o, (ushort)height); W16(wmf, ref o, (ushort)width);
            // META_STRETCHDIB: SRCCOPY, DIB_RGB_COLORS, source rectangle, destination rectangle, then the DIB
            W32(wmf, ref o, (uint)recordWords); W16(wmf, ref o, 0x0F43);
            W32(wmf, ref o, 0x00CC0020); W16(wmf, ref o, 0);
            W16(wmf, ref o, (ushort)height); W16(wmf, ref o, (ushort)width); W16(wmf, ref o, 0); W16(wmf, ref o, 0);
            W16(wmf, ref o, (ushort)height); W16(wmf, ref o, (ushort)width); W16(wmf, ref o, 0); W16(wmf, ref o, 0);
            // BITMAPINFOHEADER
            W32(wmf, ref o, 40); W32(wmf, ref o, (uint)width); W32(wmf, ref o, (uint)height);
            W16(wmf, ref o, 1); W16(wmf, ref o, 24); W32(wmf, ref o, 0);
            W32(wmf, ref o, (uint)((long)stride * height)); W32(wmf, ref o, 3780); W32(wmf, ref o, 3780);
            W32(wmf, ref o, 0); W32(wmf, ref o, 0);
            for (int y = height - 1; y >= 0; y--)
            {
                int row = o;
                int src = y * width * 4;
                for (int x = 0; x < width; x++, src += 4)
                {
                    wmf[row++] = pixels[src];
                    wmf[row++] = pixels[src + 1];
                    wmf[row++] = pixels[src + 2];
                }
                o += stride;
            }
            // META_EOF
            W32(wmf, ref o, 3); W16(wmf, ref o, 0);
            return o == wmf.Length ? wmf : null;
        }

        private static void AppendHex(StringBuilder rtf, byte[] bytes)
        {
            const string digits = "0123456789abcdef";
            var line = new char[130];
            int n = 0;
            for (int b = 0; b < bytes.Length; b++)
            {
                line[n++] = digits[bytes[b] >> 4];
                line[n++] = digits[bytes[b] & 15];
                if (n == 128)
                {
                    line[n++] = '\r';
                    line[n++] = '\n';
                    rtf.Append(line, 0, n);
                    n = 0;
                }
            }
            if (n > 0) rtf.Append(line, 0, n);
        }

        private static void W16(byte[] d, ref int o, ushort v)
        {
            d[o++] = (byte)v;
            d[o++] = (byte)(v >> 8);
        }

        private static void W32(byte[] d, ref int o, uint v)
        {
            d[o++] = (byte)v;
            d[o++] = (byte)(v >> 8);
            d[o++] = (byte)(v >> 16);
            d[o++] = (byte)(v >> 24);
        }

        private static ushort U16(byte[] d, int o) => (ushort)(d[o] | (d[o + 1] << 8));

        private static uint U32(byte[] d, int o) => (uint)(d[o] | (d[o + 1] << 8) | (d[o + 2] << 16) | (d[o + 3] << 24));

        private static int DibLength(byte[] data, int offset, int available)
        {
            if (available < 12) return -1;
            uint headerSize = U32(data, offset);
            if (headerSize != 12 && headerSize != 40 && headerSize != 52 && headerSize != 56 && headerSize != 108 && headerSize != 124) return -1;
            return available;
        }

        // the largest bitmap drawn by one of the bitmap records of a Windows metafile
        private static byte[] DibFromWmf(byte[] data)
        {
            int pos = 0;
            if (data.Length >= 22 && U32(data, 0) == 0x9AC6CDD7) pos = 22;
            if (data.Length < pos + 18) return null;
            pos += U16(data, pos + 2) * 2;

            byte[] best = null;
            while (pos + 6 <= data.Length)
            {
                long size = U32(data, pos) * 2L;
                ushort function = U16(data, pos + 4);
                if (size < 6 || pos + size > data.Length) break;
                if (function == 0x0000) break;

                int dibOffset = -1;
                switch (function)
                {
                    case 0x0F43: dibOffset = 28; break; // META_STRETCHDIB
                    case 0x0B41: dibOffset = 26; break; // META_DIBSTRETCHBLT
                    case 0x0940: dibOffset = 22; break; // META_DIBBITBLT
                    case 0x0D33: dibOffset = 24; break; // META_SETDIBTODEV
                }

                if (dibOffset > 0 && size > dibOffset)
                {
                    int length = DibLength(data, pos + dibOffset, (int)size - dibOffset);
                    if (length > 0 && (best == null || length > best.Length))
                    {
                        best = new byte[length];
                        System.Buffer.BlockCopy(data, pos + dibOffset, best, 0, length);
                    }
                }
                pos += (int)size;
            }
            return best;
        }

        // the largest bitmap drawn by one of the bitmap records of an enhanced metafile
        private static byte[] DibFromEmf(byte[] data)
        {
            int pos = 0;
            byte[] best = null;
            while (pos + 8 <= data.Length)
            {
                uint type = U32(data, pos);
                long size = U32(data, pos + 4);
                if (size < 8 || pos + size > data.Length) break;

                int headerField = -1;
                switch (type)
                {
                    case 76: // EMR_BITBLT
                    case 77: // EMR_STRETCHBLT
                        headerField = 84;
                        break;
                    case 80: // EMR_SETDIBITSTODEVICE
                    case 81: // EMR_STRETCHDIBITS
                        headerField = 48;
                        break;
                }

                if (headerField > 0 && size >= headerField + 16)
                {
                    uint offHeader = U32(data, pos + headerField);
                    uint cbHeader = U32(data, pos + headerField + 4);
                    uint offBits = U32(data, pos + headerField + 8);
                    uint cbBits = U32(data, pos + headerField + 12);
                    if (cbHeader >= 12 && cbBits > 0 && offHeader + cbHeader <= size && offBits + cbBits <= size)
                    {
                        long length = (long)cbHeader + cbBits;
                        if (DibLength(data, pos + (int)offHeader, (int)cbHeader) > 0 && (best == null || length > best.Length))
                        {
                            best = new byte[length];
                            System.Buffer.BlockCopy(data, pos + (int)offHeader, best, 0, (int)cbHeader);
                            System.Buffer.BlockCopy(data, pos + (int)offBits, best, (int)cbHeader, (int)cbBits);
                        }
                    }
                }

                if (type == 14) break; // EMR_EOF
                pos += (int)size;
            }
            return best;
        }

        // a DIB from a metafile has no file header; adding one makes it a regular .bmp file
        private static byte[] BmpFromDib(byte[] dib)
        {
            uint headerSize = U32(dib, 0);
            int colors;
            int entrySize = headerSize == 12 ? 3 : 4;
            int extra = 0;
            if (headerSize == 12)
            {
                int bits = U16(dib, 10);
                colors = bits <= 8 ? 1 << bits : 0;
            }
            else
            {
                if (dib.Length < 40) return null;
                int bits = U16(dib, 14);
                uint compression = U32(dib, 16);
                uint used = U32(dib, 32);
                colors = used != 0 ? (int)Math.Min(used, 256u) : bits <= 8 ? 1 << bits : 0;
                if (headerSize == 40 && (compression == 3 || compression == 6)) extra = compression == 3 ? 12 : 16; // BI_BITFIELDS masks
            }

            long offset = 14 + headerSize + extra + (long)colors * entrySize;
            if (offset >= dib.Length + 14) return null;

            var bmp = new byte[dib.Length + 14];
            bmp[0] = (byte)'B';
            bmp[1] = (byte)'M';
            WriteU32(bmp, 2, (uint)bmp.Length);
            WriteU32(bmp, 10, (uint)offset);
            System.Buffer.BlockCopy(dib, 0, bmp, 14, dib.Length);
            return bmp;
        }

        private static void WriteU32(byte[] d, int o, uint v)
        {
            d[o] = (byte)v;
            d[o + 1] = (byte)(v >> 8);
            d[o + 2] = (byte)(v >> 16);
            d[o + 3] = (byte)(v >> 24);
        }

        private static async Task<Tuple<byte[], int, int>> PngFromBmpAsync(byte[] bmp)
        {
            using (var input = new InMemoryRandomAccessStream())
            {
                await input.WriteAsync(bmp.AsBuffer());
                input.Seek(0);

                BitmapDecoder decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.BmpDecoderId, input);
                int width = (int)decoder.PixelWidth, height = (int)decoder.PixelHeight;
                if (width <= 0 || height <= 0) return null;

                PixelDataProvider pixels = await decoder.GetPixelDataAsync(
                    BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, new BitmapTransform(),
                    ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
                byte[] data = pixels.DetachPixelData();

                // metafile bitmaps have no transparency; the unused byte is often 0
                for (int p = 3; p < data.Length; p += 4) data[p] = 255;

                using (var output = new InMemoryRandomAccessStream())
                {
                    BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
                    encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, (uint)width, (uint)height,
                                         decoder.DpiX > 0 ? decoder.DpiX : 96, decoder.DpiY > 0 ? decoder.DpiY : 96, data);
                    await encoder.FlushAsync();

                    var png = new byte[output.Size];
                    output.Seek(0);
                    using (var reader = new DataReader(output.GetInputStreamAt(0)))
                    {
                        await reader.LoadAsync((uint)output.Size);
                        reader.ReadBytes(png);
                    }
                    return Tuple.Create(png, width, height);
                }
            }
        }
    }
}
