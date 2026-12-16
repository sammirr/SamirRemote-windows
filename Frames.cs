// Screen frames: only changed regions are sent as JPEG patches (same format as frames.py):
//   F = seq(u32) full_w(u16) full_h(u16) count(u16), then per patch: x(u16) y(u16) len(u32) jpeg
// plus the adaptive send window (FlowWindow) and automatic quality (AutoQuality).
using System.Buffers.Binary;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace SamirBeam
{
    sealed class FrameCfg
    {
        public int W;        // max width (0 = original)
        public int Q;        // JPEG quality
        public int Sub;      // 0 = 4:4:4 (sharp text), 2 = 4:2:0
        public int Fps;

        public FrameCfg(int w, int q, int sub, int fps) { W = w; Q = q; Sub = sub; Fps = fps; }
    }

    static class Quality
    {
        public static readonly Dictionary<string, FrameCfg> Presets = new Dictionary<string, FrameCfg>
        {
            ["low"] = new FrameCfg(1280, 45, 2, 12),
            ["medium"] = new FrameCfg(1600, 65, 2, 15),
            ["high"] = new FrameCfg(0, 80, 0, 20),
            ["max"] = new FrameCfg(0, 92, 0, 20),
        };

        // Auto levels (weakest → strongest)
        public static readonly FrameCfg[] AutoLevels =
        {
            new FrameCfg(1024, 40, 2, 12),
            new FrameCfg(1280, 50, 2, 15),
            new FrameCfg(1600, 60, 2, 20),
            new FrameCfg(0, 70, 2, 25),
            new FrameCfg(0, 82, 0, 30),
        };

        public const int AutoStart = 3;
    }

    /// <summary>Raises/lowers the quality from the frame round-trip time.</summary>
    sealed class AutoQuality
    {
        const double Slow = 0.40, VerySlow = 0.70, Fast = 0.15;
        const int UpAfter = 20;
        double? ema;
        int good;

        public int Level { get; private set; } = Quality.AutoStart;
        public FrameCfg Cfg => Quality.AutoLevels[Level];

        public void OnRtt(double rtt)
        {
            if (rtt > VerySlow && Level > 0)
            {
                Level--; ema = null; good = 0;
                return;
            }
            ema = ema == null ? rtt : 0.7 * ema.Value + 0.3 * rtt;
            if (ema > Slow && Level > 0)
            {
                Level--; ema = null; good = 0;
                return;
            }
            if (ema < Fast)
            {
                good++;
                if (good >= UpAfter && Level < Quality.AutoLevels.Length - 1)
                {
                    Level++; ema = null; good = 0;
                }
            }
            else good = 0;
        }
    }

    /// <summary>How much may be in flight without acks (from the measured connection speed).</summary>
    sealed class FlowWindow
    {
        const int MaxInflight = 4;
        const double MinBudget = 64 * 1024;
        const double QueueTime = 0.15;
        const double InflightTimeout = 3.0;

        readonly List<(uint Seq, double T, int Size)> inflight = new List<(uint, double, int)>();
        readonly Queue<(double T, int Size)> acked = new Queue<(double, int)>();
        public double? Rtt { get; private set; }

        double Bandwidth()
        {
            double now = Clock.Now();
            while (acked.Count > 0 && now - acked.Peek().T > 2.0) acked.Dequeue();
            if (acked.Count < 3) return 0;
            double span = Math.Max(0.5, now - acked.Peek().T);
            double sum = 0;
            foreach (var a in acked) sum += a.Size;
            return sum / span;
        }

        double Budget() => Math.Max(MinBudget, Bandwidth() * QueueTime);

        int Expire()
        {
            double now = Clock.Now();
            int dropped = 0;
            while (inflight.Count > 0 && now - inflight[0].T > InflightTimeout)
            {
                inflight.RemoveAt(0);
                dropped++;
            }
            return dropped;
        }

        public bool CanSend()
        {
            if (inflight.Count == 0) return true;
            if (Expire() > 0 && inflight.Count == 0) return true;
            if (inflight.Count >= MaxInflight) return false;
            double sum = 0;
            foreach (var f in inflight) sum += f.Size;
            return sum < Budget();
        }

        public void OnSent(uint seq, int size) => inflight.Add((seq, Clock.Now(), size));

        public double? OnAck(uint seq)
        {
            double? rtt = null;
            double now = Clock.Now();
            for (int i = 0; i < inflight.Count;)
            {
                var f = inflight[i];
                if (f.Seq <= seq)
                {
                    inflight.RemoveAt(i);
                    acked.Enqueue((now, f.Size));
                    if (f.Seq == seq) rtt = now - f.T;
                }
                else i++;
            }
            if (rtt != null) Rtt = Rtt == null ? rtt : 0.8 * Rtt.Value + 0.2 * rtt.Value;
            return rtt;
        }
    }

    /// <summary>Per-second rate over a 2 s window (frames / bytes), thread-safe.</summary>
    sealed class RateMeter
    {
        readonly Queue<(double T, long N)> items = new Queue<(double, long)>();
        readonly object lk = new object();
        const double Window = 2.0;

        public void Add(long n = 1)
        {
            lock (lk) items.Enqueue((Clock.Now(), n));
        }

        public double Rate()
        {
            double now = Clock.Now();
            lock (lk)
            {
                while (items.Count > 0 && now - items.Peek().T > Window) items.Dequeue();
                long sum = 0;
                foreach (var it in items) sum += it.N;
                return sum / Window;
            }
        }
    }

    /// <summary>Compares the screen strip by strip and JPEG-encodes only the changed rectangles.</summary>
    sealed class FrameEncoder
    {
        const int Band = 32;
        const int Align = 16;
        const double FullRatio = 0.6;
        const int MaxRects = 16;

        static readonly ImageCodecInfo JpegCodec =
            ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

        byte[] prev;
        (int W, int H, int TW, int TH)? key;

        public void Reset()
        {
            prev = null;
            key = null;
        }

        public static (int W, int H) TargetSize(int w, int h, int maxW, (int W, int H)? view)
        {
            double k = 1.0;
            if (maxW > 0 && w > maxW) k = Math.Min(k, maxW / (double)w);
            if (view != null) k = Math.Min(k, Math.Min(view.Value.W / (double)w, view.Value.H / (double)h));
            return (Math.Max(1, (int)(w * k)), Math.Max(1, (int)(h * k)));
        }

        /// <summary>Changed rectangles (x0, y0, x1, y1) in capture pixels.</summary>
        List<int[]> DirtyRects(int w, int h, byte[] raw)
        {
            var rects = new List<int[]>();
            int stride = w * 4;
            for (int y = 0; y < h; y += Band)
            {
                int y1 = Math.Min(h, y + Band);
                var a = new ReadOnlySpan<byte>(raw, y * stride, (y1 - y) * stride);
                var b = new ReadOnlySpan<byte>(prev, y * stride, (y1 - y) * stride);
                if (a.SequenceEqual(b)) continue;
                int minX = int.MaxValue, maxX = -1, minY = -1, maxY = -1;
                for (int row = y; row < y1; row++)
                {
                    var ra = MemoryMarshal.Cast<byte, uint>(new ReadOnlySpan<byte>(raw, row * stride, stride));
                    var rb = MemoryMarshal.Cast<byte, uint>(new ReadOnlySpan<byte>(prev, row * stride, stride));
                    int first = ra.CommonPrefixLength(rb);
                    if (first >= w) continue;
                    int last = w - 1;
                    while (last > first && ra[last] == rb[last]) last--;
                    if (first < minX) minX = first;
                    if (last > maxX) maxX = last;
                    if (minY < 0) minY = row;
                    maxY = row;
                }
                if (maxX >= 0) rects.Add(new[] { minX, minY, maxX + 1, maxY + 1 });
            }
            return MergeRects(rects);
        }

        static List<int[]> MergeRects(List<int[]> rects)
        {
            var outp = new List<int[]>();
            foreach (var r in rects)
            {
                if (outp.Count > 0)
                {
                    var c = outp[outp.Count - 1];
                    if (r[1] <= c[3] + 1)
                    {
                        var u = new[] { Math.Min(c[0], r[0]), c[1], Math.Max(c[2], r[2]), Math.Max(c[3], r[3]) };
                        long ua = (long)(u[2] - u[0]) * (u[3] - u[1]);
                        long sa = (long)(c[2] - c[0]) * (c[3] - c[1]) + (long)(r[2] - r[0]) * (r[3] - r[1]);
                        if (ua <= sa * 1.5 + 4096)
                        {
                            outp[outp.Count - 1] = u;
                            continue;
                        }
                    }
                }
                outp.Add((int[])r.Clone());
            }
            if (outp.Count > MaxRects)
            {
                outp = new List<int[]>
                {
                    new[] { outp.Min(r => r[0]), outp.Min(r => r[1]), outp.Max(r => r[2]), outp.Max(r => r[3]) },
                };
            }
            return outp;
        }

        /// <summary>raw = BGRX pixels of the current screen. Returns the packed patches or null if nothing changed.
        /// After the call, raw holds a buffer the next capture can reuse (the encoder keeps the frame as "previous").</summary>
        public (int FW, int FH, List<(int X, int Y, byte[] Jpeg)> Patches)? Encode(int w, int h, ref byte[] raw,
                                                                               FrameCfg cfg, (int W, int H)? view)
        {
            bool failed = true;
            try
            {
                var (tw, th) = TargetSize(w, h, cfg.W, view);
                var k = (w, h, tw, th);
                bool full = prev == null || prev.Length != raw.Length || !key.HasValue || !key.Value.Equals(k);
                List<int[]> rects = null;
                if (!full)
                {
                    if (raw.AsSpan().SequenceEqual(prev)) { failed = false; return null; }
                    rects = DirtyRects(w, h, raw);
                    if (rects.Count == 0) { failed = false; return null; }
                    long area = 0;
                    foreach (var r in rects) area += (long)(r[2] - r[0]) * (r[3] - r[1]);
                    full = area > FullRatio * w * h;
                }
                var patches = Jpegs(w, h, raw, tw, th, full, rects, cfg);
                key = k;
                failed = false;
                return (tw, th, patches);
            }
            finally
            {
                // the current frame becomes "previous"; the old previous buffer is reused for the next capture.
                // After an error nothing is "previous" — the next frame goes out in full.
                var t = prev;
                prev = raw;
                raw = t;
                if (failed) { prev = null; key = null; }
            }
        }

        List<(int, int, byte[])> Jpegs(int w, int h, byte[] raw, int tw, int th, bool full, List<int[]> rects, FrameCfg cfg)
        {
            var patches = new List<(int, int, byte[])>();
            var pin = GCHandle.Alloc(raw, GCHandleType.Pinned);
            try
            {
                using var src = new Bitmap(w, h, w * 4, PixelFormat.Format32bppRgb, pin.AddrOfPinnedObject());
                Bitmap img = src;
                Bitmap scaled = null;
                try
                {
                    if (tw != w || th != h)
                    {
                        scaled = new Bitmap(tw, th, PixelFormat.Format24bppRgb);
                        using (var g = Graphics.FromImage(scaled))
                        using (var attr = new ImageAttributes())
                        {
                            double ratio = tw / (double)w;
                            g.InterpolationMode = ratio < 0.5 ? InterpolationMode.HighQualityBilinear : InterpolationMode.Bilinear;
                            g.PixelOffsetMode = PixelOffsetMode.Half;
                            g.CompositingMode = CompositingMode.SourceCopy;
                            attr.SetWrapMode(WrapMode.TileFlipXY);        // no dark seams at the edges
                            g.DrawImage(src, new Rectangle(0, 0, tw, th), 0, 0, w, h, GraphicsUnit.Pixel, attr);
                        }
                        img = scaled;
                    }

                    var boxes = new List<Rectangle>();
                    if (full)
                    {
                        boxes.Add(new Rectangle(0, 0, tw, th));
                    }
                    else
                    {
                        double kx = tw / (double)w, ky = th / (double)h;
                        foreach (var r in rects)
                        {
                            int x0 = Math.Max(0, (int)(r[0] * kx) - 1) / Align * Align;
                            int y0 = Math.Max(0, (int)(r[1] * ky) - 1) / Align * Align;
                            int x1 = Math.Min(tw, CeilAlign((int)(r[2] * kx) + 2));
                            int y1 = Math.Min(th, CeilAlign((int)(r[3] * ky) + 2));
                            if (x1 > x0 && y1 > y0) boxes.Add(new Rectangle(x0, y0, x1 - x0, y1 - y0));
                        }
                    }

                    using var ep = new EncoderParameters(1);
                    ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)cfg.Q);
                    foreach (var box in boxes)
                    {
                        using var ms = new MemoryStream();
                        if (box.X == 0 && box.Y == 0 && box.Width == tw && box.Height == th)
                        {
                            img.Save(ms, JpegCodec, ep);
                        }
                        else
                        {
                            using var part = img.Clone(box, PixelFormat.Format24bppRgb);
                            part.Save(ms, JpegCodec, ep);
                        }
                        patches.Add((box.X, box.Y, ms.ToArray()));
                    }
                }
                finally
                {
                    scaled?.Dispose();
                }
            }
            finally
            {
                pin.Free();
            }
            return patches;
        }

        static int CeilAlign(int v) => (v + Align - 1) / Align * Align;

        public static byte[] Pack(uint seq, int fw, int fh, List<(int X, int Y, byte[] Jpeg)> patches)
        {
            int size = 10;
            foreach (var p in patches) size += 8 + p.Jpeg.Length;
            var buf = new byte[size];
            var s = buf.AsSpan();
            BinaryPrimitives.WriteUInt32BigEndian(s, seq);
            BinaryPrimitives.WriteUInt16BigEndian(s.Slice(4), (ushort)fw);
            BinaryPrimitives.WriteUInt16BigEndian(s.Slice(6), (ushort)fh);
            BinaryPrimitives.WriteUInt16BigEndian(s.Slice(8), (ushort)patches.Count);
            int off = 10;
            foreach (var p in patches)
            {
                BinaryPrimitives.WriteUInt16BigEndian(s.Slice(off), (ushort)p.X);
                BinaryPrimitives.WriteUInt16BigEndian(s.Slice(off + 2), (ushort)p.Y);
                BinaryPrimitives.WriteUInt32BigEndian(s.Slice(off + 4), (uint)p.Jpeg.Length);
                Buffer.BlockCopy(p.Jpeg, 0, buf, off + 8, p.Jpeg.Length);
                off += 8 + p.Jpeg.Length;
            }
            return buf;
        }
    }
}
