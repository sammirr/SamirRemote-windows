// Screen capture with GDI BitBlt (the same method as the Python version's "mss").
// Monitor list: [0] = all screens together, [1..] = each monitor (same order as mss),
// in physical pixels (the program is per-monitor DPI aware).
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace SamirBeam
{
    readonly struct MonitorInfo : IEquatable<MonitorInfo>
    {
        public readonly int Left, Top, Width, Height;

        public MonitorInfo(int left, int top, int width, int height)
        {
            Left = left; Top = top; Width = width; Height = height;
        }

        public bool Equals(MonitorInfo o) => Left == o.Left && Top == o.Top && Width == o.Width && Height == o.Height;
        public override bool Equals(object obj) => obj is MonitorInfo m && Equals(m);
        public override int GetHashCode() => HashCode.Combine(Left, Top, Width, Height);
    }

    static class Monitors
    {
        public static List<MonitorInfo> List()
        {
            var list = new List<MonitorInfo>
            {
                new MonitorInfo(Native.GetSystemMetrics(Native.SM_XVIRTUALSCREEN), Native.GetSystemMetrics(Native.SM_YVIRTUALSCREEN),
                                Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN), Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN)),
            };
            Native.MonitorEnumProc cb = (IntPtr hMon, IntPtr hdc, IntPtr rc, IntPtr data) =>
            {
                var mi = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
                if (Native.GetMonitorInfo(hMon, ref mi))
                {
                    var r = mi.rcMonitor;
                    list.Add(new MonitorInfo(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top));
                }
                return true;
            };
            Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, cb, IntPtr.Zero);
            GC.KeepAlive(cb);
            return list;
        }

        public static bool Same(List<MonitorInfo> a, List<MonitorInfo> b)
        {
            if (a == null || b == null || a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++) if (!a[i].Equals(b[i])) return false;
            return true;
        }
    }

    /// <summary>One capture "session" (opened per stream thread; reopened after an error — lock screen, UAC, monitor change).</summary>
    sealed class ScreenCapture : IDisposable
    {
        IntPtr screenDc, memDc, dib, oldObj, bits;
        int dw, dh;

        public ScreenCapture()
        {
            screenDc = Native.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) throw new Win32Exception("GetDC failed");
            memDc = Native.CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero)
            {
                Native.ReleaseDC(IntPtr.Zero, screenDc);
                screenDc = IntPtr.Zero;
                throw new Win32Exception("CreateCompatibleDC failed");
            }
        }

        void EnsureDib(int w, int h)
        {
            if (dib != IntPtr.Zero && w == dw && h == dh) return;
            FreeDib();
            var bi = new Native.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<Native.BITMAPINFOHEADER>(),
                biWidth = w,
                biHeight = -h,            // top-down rows
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,        // BI_RGB
            };
            dib = Native.CreateDIBSection(memDc, ref bi, 0, out bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) throw new Win32Exception("CreateDIBSection failed");
            oldObj = Native.SelectObject(memDc, dib);
            dw = w;
            dh = h;
        }

        void FreeDib()
        {
            if (dib != IntPtr.Zero)
            {
                if (oldObj != IntPtr.Zero) Native.SelectObject(memDc, oldObj);
                Native.DeleteObject(dib);
            }
            dib = IntPtr.Zero;
            oldObj = IntPtr.Zero;
            bits = IntPtr.Zero;
            dw = dh = 0;
        }

        /// <summary>Copies the monitor's pixels (BGRX, top-down, stride = width*4) into buf (reallocated if the size differs).</summary>
        public void Grab(MonitorInfo m, ref byte[] buf)
        {
            if (m.Width <= 0 || m.Height <= 0) throw new InvalidOperationException("empty monitor");
            EnsureDib(m.Width, m.Height);
            if (!Native.BitBlt(memDc, 0, 0, m.Width, m.Height, screenDc, m.Left, m.Top, Native.SRCCOPY | Native.CAPTUREBLT))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "BitBlt failed (lock screen / UAC / secure desktop?)");
            Native.GdiFlush();
            int len = m.Width * m.Height * 4;
            if (buf == null || buf.Length != len) buf = new byte[len];
            Marshal.Copy(bits, buf, 0, len);
        }

        public void Dispose()
        {
            FreeDib();
            if (memDc != IntPtr.Zero) { Native.DeleteDC(memDc); memDc = IntPtr.Zero; }
            if (screenDc != IntPtr.Zero) { Native.ReleaseDC(IntPtr.Zero, screenDc); screenDc = IntPtr.Zero; }
        }
    }
}
