using System;
using System.Collections.Generic;
using System.IO;

namespace Stash.Gif
{
    /// <summary>
    /// Streaming GIF writer tuned for screen recordings: each frame stores only the
    /// rectangle that changed, unchanged pixels inside it become transparent, and
    /// frames with no change just extend the previous frame's delay.
    /// </summary>
    internal sealed class GifWriter : IDisposable
    {
        readonly Stream file;
        readonly int width, height;
        int[] prev, cur;
        int[] sub = Array.Empty<int>();
        byte[] indices = Array.Empty<byte>();
        readonly byte[] palette = new byte[768];
        readonly Quantizer quantizer = new Quantizer();
        readonly LzwEncoder lzw = new LzwEncoder();
        bool first = true;
        MemoryStream pending;
        int pendingDelayOffset, pendingDelay;

        public GifWriter(string path, int width, int height)
        {
            this.width = width;
            this.height = height;
            prev = new int[width * height];
            cur = new int[width * height];
            file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
            WriteAscii(file, "GIF89a");
            WriteShort(file, width);
            WriteShort(file, height);
            file.WriteByte(0x70); // no global colour table, 8-bit colour resolution
            file.WriteByte(0);
            file.WriteByte(0);
            // NETSCAPE2.0 extension: loop forever
            file.WriteByte(0x21); file.WriteByte(0xFF); file.WriteByte(11);
            WriteAscii(file, "NETSCAPE2.0");
            file.WriteByte(3); file.WriteByte(1); WriteShort(file, 0); file.WriteByte(0);
        }

        public void AddFrame(byte[] bgra, int delayCs)
        {
            Buffer.BlockCopy(bgra, 0, cur, 0, width * height * 4);
            for (int i = 0; i < cur.Length; i++) cur[i] &= 0xFFFFFF; // screen alpha is meaningless

            int x0 = 0, y0 = 0, x1 = width - 1, y1 = height - 1;
            if (!first && !ChangedBounds(out x0, out y0, out x1, out y1))
            {
                pendingDelay += delayCs;
                return;
            }
            FlushPending();

            int fw = x1 - x0 + 1, fh = y1 - y0 + 1, n = fw * fh;
            if (sub.Length < n) { sub = new int[n]; indices = new byte[n]; }
            bool anyTransparent = false;
            for (int y = 0; y < fh; y++)
            {
                int row = (y0 + y) * width + x0, o = y * fw;
                for (int x = 0; x < fw; x++)
                {
                    int c = cur[row + x];
                    if (!first && c == prev[row + x]) { sub[o + x] = Quantizer.Transparent; anyTransparent = true; }
                    else sub[o + x] = c;
                }
            }

            int colors = quantizer.Quantize(sub, n, anyTransparent ? 255 : 256, palette, indices);
            Array.Clear(palette, colors * 3, 768 - colors * 3);

            var ms = new MemoryStream(n / 2 + 1024);
            ms.WriteByte(0x21); ms.WriteByte(0xF9); ms.WriteByte(4);
            ms.WriteByte((byte)((1 << 2) | (anyTransparent ? 1 : 0))); // disposal: leave in place
            pendingDelayOffset = (int)ms.Position;
            ms.WriteByte(0); ms.WriteByte(0);
            ms.WriteByte((byte)(anyTransparent ? colors : 0));
            ms.WriteByte(0);
            ms.WriteByte(0x2C);
            WriteShort(ms, x0); WriteShort(ms, y0); WriteShort(ms, fw); WriteShort(ms, fh);
            ms.WriteByte(0x87); // local colour table, 256 entries
            ms.Write(palette, 0, 768);
            lzw.Encode(ms, indices, n, 8);

            pending = ms;
            pendingDelay = delayCs;
            (prev, cur) = (cur, prev);
            first = false;
        }

        bool ChangedBounds(out int x0, out int y0, out int x1, out int y1)
        {
            x0 = width; y0 = -1; x1 = -1; y1 = -1;
            for (int y = 0; y < height; y++)
            {
                var a = cur.AsSpan(y * width, width);
                var b = prev.AsSpan(y * width, width);
                if (a.SequenceEqual(b)) continue;
                if (y0 < 0) y0 = y;
                y1 = y;
                int l = 0; while (a[l] == b[l]) l++;
                int r = width - 1; while (a[r] == b[r]) r--;
                if (l < x0) x0 = l;
                if (r > x1) x1 = r;
            }
            return y0 >= 0;
        }

        void FlushPending()
        {
            if (pending == null) return;
            var buf = pending.GetBuffer();
            int d = Math.Clamp(pendingDelay, 2, 65535);
            buf[pendingDelayOffset] = (byte)d;
            buf[pendingDelayOffset + 1] = (byte)(d >> 8);
            file.Write(buf, 0, (int)pending.Length);
            pending = null;
        }

        public void Dispose()
        {
            FlushPending();
            file.WriteByte(0x3B);
            file.Dispose();
        }

        static void WriteShort(Stream s, int v) { s.WriteByte((byte)v); s.WriteByte((byte)(v >> 8)); }
        static void WriteAscii(Stream s, string text) { foreach (char c in text) s.WriteByte((byte)c); }
    }

    /// <summary>
    /// Builds a palette per frame. Screen content often has few distinct colours, in which
    /// case they're used exactly; otherwise a median cut over a 15-bit histogram.
    /// </summary>
    internal sealed class Quantizer
    {
        public const int Transparent = int.MinValue;

        readonly int[] keys = new int[2048], vals = new int[2048];
        readonly int[] hist = new int[32768];
        readonly long[] sumR = new long[32768], sumG = new long[32768], sumB = new long[32768];
        readonly int[] lut = new int[32768];

        struct Box { public int Start, End, Axis, Range; public long Pop; }

        /// <summary>Fills palette and indices; transparent pixels get index == returned colour count.</summary>
        public int Quantize(int[] px, int n, int maxColors, byte[] palette, byte[] indices)
        {
            int count = TryExact(px, n, maxColors, palette, indices);
            return count >= 0 ? count : MedianCut(px, n, maxColors, palette, indices);
        }

        int TryExact(int[] px, int n, int maxColors, byte[] palette, byte[] indices)
        {
            Array.Fill(keys, -1);
            int count = 0;
            for (int i = 0; i < n; i++)
            {
                int c = px[i];
                if (c == Transparent) continue;
                int h = (int)(((uint)c * 2654435761u) >> 21);
                while (true)
                {
                    int k = keys[h];
                    if (k == c) { indices[i] = (byte)vals[h]; break; }
                    if (k == -1)
                    {
                        if (count >= maxColors) return -1;
                        keys[h] = c; vals[h] = count;
                        palette[count * 3] = (byte)(c >> 16);
                        palette[count * 3 + 1] = (byte)(c >> 8);
                        palette[count * 3 + 2] = (byte)c;
                        indices[i] = (byte)count;
                        count++;
                        break;
                    }
                    h = (h + 1) & 2047;
                }
            }
            for (int i = 0; i < n; i++) if (px[i] == Transparent) indices[i] = (byte)count;
            return count;
        }

        static int Bin(int c) => ((c >> 19) & 31) << 10 | ((c >> 11) & 31) << 5 | ((c >> 3) & 31);
        static int Channel(int bin, int axis) => axis == 0 ? (bin >> 10) & 31 : axis == 1 ? (bin >> 5) & 31 : bin & 31;

        int MedianCut(int[] px, int n, int maxColors, byte[] palette, byte[] indices)
        {
            Array.Clear(hist); Array.Clear(sumR); Array.Clear(sumG); Array.Clear(sumB);
            for (int i = 0; i < n; i++)
            {
                int c = px[i];
                if (c == Transparent) continue;
                int b = Bin(c);
                hist[b]++;
                sumR[b] += (c >> 16) & 255;
                sumG[b] += (c >> 8) & 255;
                sumB[b] += c & 255;
            }
            var binList = new List<int>();
            for (int b = 0; b < hist.Length; b++) if (hist[b] > 0) binList.Add(b);
            int[] bins = binList.ToArray();
            int[] sortKeys = new int[bins.Length];

            var boxes = new List<Box> { MakeBox(bins, 0, bins.Length) };
            while (boxes.Count < maxColors)
            {
                int best = -1;
                long bestScore = 0;
                for (int i = 0; i < boxes.Count; i++)
                {
                    var bx = boxes[i];
                    if (bx.End - bx.Start < 2) continue;
                    long score = bx.Pop * (bx.Range + 1);
                    if (score > bestScore) { bestScore = score; best = i; }
                }
                if (best < 0) break;

                var box = boxes[best];
                for (int k = box.Start; k < box.End; k++) sortKeys[k] = Channel(bins[k], box.Axis);
                Array.Sort(sortKeys, bins, box.Start, box.End - box.Start);
                long half = box.Pop / 2, acc = 0;
                int split = box.End - 1;
                for (int k = box.Start; k < box.End - 1; k++)
                {
                    acc += hist[bins[k]];
                    if (acc >= half) { split = k + 1; break; }
                }
                boxes[best] = MakeBox(bins, box.Start, split);
                boxes.Add(MakeBox(bins, split, box.End));
            }

            for (int i = 0; i < boxes.Count; i++)
            {
                var bx = boxes[i];
                long r = 0, g = 0, b = 0, p = 0;
                for (int k = bx.Start; k < bx.End; k++)
                {
                    int bin = bins[k];
                    r += sumR[bin]; g += sumG[bin]; b += sumB[bin]; p += hist[bin];
                    lut[bin] = i;
                }
                p = Math.Max(1, p);
                palette[i * 3] = (byte)(r / p);
                palette[i * 3 + 1] = (byte)(g / p);
                palette[i * 3 + 2] = (byte)(b / p);
            }

            int count = boxes.Count;
            for (int i = 0; i < n; i++)
            {
                int c = px[i];
                indices[i] = c == Transparent ? (byte)count : (byte)lut[Bin(c)];
            }
            return count;
        }

        Box MakeBox(int[] bins, int start, int end)
        {
            int rMin = 31, rMax = 0, gMin = 31, gMax = 0, bMin = 31, bMax = 0;
            long pop = 0;
            for (int k = start; k < end; k++)
            {
                int bin = bins[k];
                int r = (bin >> 10) & 31, g = (bin >> 5) & 31, b = bin & 31;
                if (r < rMin) rMin = r; if (r > rMax) rMax = r;
                if (g < gMin) gMin = g; if (g > gMax) gMax = g;
                if (b < bMin) bMin = b; if (b > bMax) bMax = b;
                pop += hist[bin];
            }
            int rr = rMax - rMin, gr = gMax - gMin, br = bMax - bMin;
            int axis = rr >= gr && rr >= br ? 0 : gr >= br ? 1 : 2;
            return new Box { Start = start, End = end, Pop = pop, Axis = axis, Range = Math.Max(rr, Math.Max(gr, br)) };
        }
    }

    /// <summary>GIF-flavoured LZW (adapted from the classic Unix compress hashing scheme).</summary>
    internal sealed class LzwEncoder
    {
        const int Bits = 12, HSize = 5003, MaxMaxCode = 1 << Bits;
        readonly int[] htab = new int[HSize], codetab = new int[HSize];
        readonly byte[] accum = new byte[256];
        int nBits, maxCode, freeEnt, initBits, clearCode, eofCode, curAccum, curBits, aCount;
        bool clearFlag;
        Stream output;

        public void Encode(Stream os, byte[] pixels, int count, int minCodeSize)
        {
            output = os;
            os.WriteByte((byte)minCodeSize);
            curAccum = 0; curBits = 0; aCount = 0;
            initBits = minCodeSize + 1;
            clearFlag = false;
            nBits = initBits;
            maxCode = MaxCode(nBits);
            clearCode = 1 << minCodeSize;
            eofCode = clearCode + 1;
            freeEnt = clearCode + 2;

            int hshift = 0;
            for (int f = HSize; f < 65536; f *= 2) hshift++;
            hshift = 8 - hshift;

            Array.Fill(htab, -1);
            Output(clearCode);

            int ent = pixels[0];
            for (int p = 1; p < count; p++)
            {
                int c = pixels[p];
                int fcode = (c << Bits) + ent;
                int i = (c << hshift) ^ ent;
                if (htab[i] == fcode) { ent = codetab[i]; continue; }
                if (htab[i] >= 0)
                {
                    int disp = i == 0 ? 1 : HSize - i;
                    bool found = false;
                    do
                    {
                        i -= disp;
                        if (i < 0) i += HSize;
                        if (htab[i] == fcode) { ent = codetab[i]; found = true; break; }
                    } while (htab[i] >= 0);
                    if (found) continue;
                }
                Output(ent);
                ent = c;
                if (freeEnt < MaxMaxCode)
                {
                    codetab[i] = freeEnt++;
                    htab[i] = fcode;
                }
                else
                {
                    Array.Fill(htab, -1);
                    freeEnt = clearCode + 2;
                    clearFlag = true;
                    Output(clearCode);
                }
            }
            Output(ent);
            Output(eofCode);
            os.WriteByte(0);
        }

        static int MaxCode(int n) => (1 << n) - 1;

        void Output(int code)
        {
            curAccum &= (1 << curBits) - 1;
            curAccum = curBits > 0 ? curAccum | (code << curBits) : code;
            curBits += nBits;
            while (curBits >= 8)
            {
                Add((byte)curAccum);
                curAccum >>= 8;
                curBits -= 8;
            }
            if (freeEnt > maxCode || clearFlag)
            {
                if (clearFlag)
                {
                    nBits = initBits;
                    maxCode = MaxCode(nBits);
                    clearFlag = false;
                }
                else
                {
                    nBits++;
                    maxCode = nBits == Bits ? MaxMaxCode : MaxCode(nBits);
                }
            }
            if (code == eofCode)
            {
                while (curBits > 0)
                {
                    Add((byte)curAccum);
                    curAccum >>= 8;
                    curBits -= 8;
                }
                Flush();
            }
        }

        void Add(byte b)
        {
            accum[aCount++] = b;
            if (aCount >= 254) Flush();
        }

        void Flush()
        {
            if (aCount == 0) return;
            output.WriteByte((byte)aCount);
            output.Write(accum, 0, aCount);
            aCount = 0;
        }
    }
}
