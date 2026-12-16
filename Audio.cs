// Plays the sound coming from the phone (IMA ADPCM, "O" messages) through Windows' own winmm (audio_out.py).
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace SamirBeam
{
    sealed class AudioPlayer
    {
        static readonly int[] Index = { -1, -1, -1, -1, 2, 4, 6, 8, -1, -1, -1, -1, 2, 4, 6, 8 };
        static readonly int[] Step =
        {
            7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31, 34, 37, 41, 45,
            50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143, 157, 173, 190, 209, 230, 253, 279, 307,
            337, 371, 408, 449, 494, 544, 598, 658, 724, 796, 876, 963, 1060, 1166, 1282, 1411, 1552, 1707,
            1878, 2066, 2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358, 5894, 6484, 7132, 7845,
            8630, 9493, 10442, 11487, 12635, 13899, 15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767,
        };
        const int HdrSize = 11;            // !BBIhBH: codec, channels, rate, start, index, sample count
        const double MaxLag = 0.35;

        readonly BlockingCollection<byte[]> q = new BlockingCollection<byte[]>(new ConcurrentQueue<byte[]>(), 50);
        volatile bool alive = true;
        public volatile string Error;

        public AudioPlayer()
        {
            new Thread(Loop) { IsBackground = true, Name = "audio-out" }.Start();
        }

        /// <summary>Packet → (rate, channels, PCM16 little-endian). null if not recognized.</summary>
        public static (int Rate, int Channels, byte[] Pcm)? Decode(byte[] pkt)
        {
            if (pkt == null || pkt.Length < HdrSize) return null;
            int codec = pkt[0], ch = pkt[1];
            int rate = (int)BinaryPrimitives.ReadUInt32BigEndian(pkt.AsSpan(2));
            int pred = BinaryPrimitives.ReadInt16BigEndian(pkt.AsSpan(6));
            int idx = pkt[8];
            int n = BinaryPrimitives.ReadUInt16BigEndian(pkt.AsSpan(9));
            if (codec != 1 || rate < 8000 || rate > 96000) return null;
            var outp = new byte[n * 2];
            int p = pred, i = Math.Min(88, idx);
            int dataLen = pkt.Length - HdrSize;
            for (int k = 0; k < n; k++)
            {
                int bi = k >> 1;
                int b = bi < dataLen ? pkt[HdrSize + bi] : 0;
                int code = (k & 1) == 0 ? b & 15 : b >> 4;
                int step = Step[i];
                int delta = step >> 3;
                if ((code & 4) != 0) delta += step;
                if ((code & 2) != 0) delta += step >> 1;
                if ((code & 1) != 0) delta += step >> 2;
                p = (code & 8) != 0 ? p - delta : p + delta;
                if (p > 32767) p = 32767;
                else if (p < -32768) p = -32768;
                i += Index[code];
                if (i < 0) i = 0;
                else if (i > 88) i = 88;
                BinaryPrimitives.WriteInt16LittleEndian(outp.AsSpan(k * 2), (short)p);
            }
            return (rate, Math.Max(1, ch), outp);
        }

        public void Feed(byte[] pkt)
        {
            if (!alive) return;
            if (!q.TryAdd(pkt))
            {
                q.TryTake(out _);
                q.TryAdd(pkt);
            }
        }

        public void Close()
        {
            alive = false;
            q.TryAdd(null);
        }

        void Loop()
        {
            WaveOut dev = null;
            (int, int) fmt = (0, 0);
            try
            {
                while (alive)
                {
                    var pkt = q.Take();
                    if (pkt == null) break;
                    var r = Decode(pkt);
                    if (r == null) continue;
                    var (rate, ch, pcm) = r.Value;
                    if (fmt != (rate, ch) || dev == null)
                    {
                        dev?.Close();
                        dev = new WaveOut(rate, ch);
                        fmt = (rate, ch);
                    }
                    if (dev.QueuedSeconds() > MaxLag) continue;
                    dev.Write(pcm);
                }
            }
            catch (Exception ex)
            {
                Error = ex.Message;
            }
            finally
            {
                dev?.Close();
            }
        }

        // ---------------------------------------------------------------- winmm
        sealed class WaveOut
        {
            [StructLayout(LayoutKind.Sequential)]
            struct WAVEFORMATEX
            {
                public ushort wFormatTag, nChannels;
                public uint nSamplesPerSec, nAvgBytesPerSec;
                public ushort nBlockAlign, wBitsPerSample, cbSize;
            }

            [StructLayout(LayoutKind.Sequential)]
            struct WAVEHDR
            {
                public IntPtr lpData;
                public uint dwBufferLength, dwBytesRecorded;
                public IntPtr dwUser;
                public uint dwFlags, dwLoops;
                public IntPtr lpNext, reserved;
            }

            [DllImport("winmm.dll")] static extern uint waveOutOpen(out IntPtr h, uint dev, ref WAVEFORMATEX fmt, IntPtr cb, IntPtr inst, uint flags);
            [DllImport("winmm.dll")] static extern uint waveOutPrepareHeader(IntPtr h, IntPtr hdr, uint size);
            [DllImport("winmm.dll")] static extern uint waveOutUnprepareHeader(IntPtr h, IntPtr hdr, uint size);
            [DllImport("winmm.dll")] static extern uint waveOutWrite(IntPtr h, IntPtr hdr, uint size);
            [DllImport("winmm.dll")] static extern uint waveOutReset(IntPtr h);
            [DllImport("winmm.dll")] static extern uint waveOutClose(IntPtr h);

            const uint WHDR_DONE = 1;
            static readonly uint HdrSize = (uint)Marshal.SizeOf<WAVEHDR>();
            readonly IntPtr h;
            readonly int bytesPerSec;
            readonly List<(IntPtr Hdr, IntPtr Data, int Len)> pending = new List<(IntPtr, IntPtr, int)>();

            public WaveOut(int rate, int channels)
            {
                var fmt = new WAVEFORMATEX
                {
                    wFormatTag = 1, nChannels = (ushort)channels, nSamplesPerSec = (uint)rate,
                    nAvgBytesPerSec = (uint)(rate * channels * 2), nBlockAlign = (ushort)(channels * 2), wBitsPerSample = 16, cbSize = 0,
                };
                uint res = waveOutOpen(out h, 0xFFFFFFFF, ref fmt, IntPtr.Zero, IntPtr.Zero, 0);
                if (res != 0) throw new IOException(L.T("Səs cihazı açılmadı (", "Couldn't open the sound device (") + res + ")");
                bytesPerSec = rate * channels * 2;
            }

            void Reap()
            {
                for (int i = pending.Count - 1; i >= 0; i--)
                {
                    var (hdr, data, _) = pending[i];
                    var st = Marshal.PtrToStructure<WAVEHDR>(hdr);
                    if ((st.dwFlags & WHDR_DONE) != 0)
                    {
                        waveOutUnprepareHeader(h, hdr, HdrSize);
                        Marshal.FreeHGlobal(data);
                        Marshal.FreeHGlobal(hdr);
                        pending.RemoveAt(i);
                    }
                }
            }

            public double QueuedSeconds()
            {
                Reap();
                long sum = 0;
                foreach (var p in pending) sum += p.Len;
                return sum / (double)bytesPerSec;
            }

            public void Write(byte[] pcm)
            {
                Reap();
                var data = Marshal.AllocHGlobal(pcm.Length);
                Marshal.Copy(pcm, 0, data, pcm.Length);
                var hdr = Marshal.AllocHGlobal((int)HdrSize);
                var st = new WAVEHDR { lpData = data, dwBufferLength = (uint)pcm.Length };
                Marshal.StructureToPtr(st, hdr, false);
                waveOutPrepareHeader(h, hdr, HdrSize);
                waveOutWrite(h, hdr, HdrSize);
                pending.Add((hdr, data, pcm.Length));
            }

            public void Close()
            {
                try
                {
                    waveOutReset(h);
                    Thread.Sleep(50);
                    Reap();
                    waveOutClose(h);
                }
                catch { }
            }
        }
    }
}
