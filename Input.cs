// Mouse and keyboard with SendInput. Key names are the ones the viewers send (pynput Key names),
// characters follow pynput's rule: a character that needs no modifier → its virtual key, otherwise → Unicode.
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace SamirBeam
{
    sealed class InputInjector
    {
        // name → (virtual key, extended)
        static readonly Dictionary<string, (ushort Vk, bool Ext)> Special = BuildSpecial();

        static Dictionary<string, (ushort, bool)> BuildSpecial()
        {
            var d = new Dictionary<string, (ushort, bool)>
            {
                ["alt"] = (0x12, false), ["alt_l"] = (0xA4, false), ["alt_r"] = (0xA5, true), ["alt_gr"] = (0xA5, true),
                ["backspace"] = (0x08, false), ["caps_lock"] = (0x14, false),
                ["cmd"] = (0x5B, true), ["cmd_l"] = (0x5B, true), ["cmd_r"] = (0x5C, true),
                ["ctrl"] = (0x11, false), ["ctrl_l"] = (0xA2, false), ["ctrl_r"] = (0xA3, true),
                ["delete"] = (0x2E, true), ["down"] = (0x28, true), ["end"] = (0x23, true),
                ["enter"] = (0x0D, false), ["esc"] = (0x1B, false), ["home"] = (0x24, true),
                ["left"] = (0x25, true), ["page_down"] = (0x22, true), ["page_up"] = (0x21, true),
                ["right"] = (0x27, true), ["shift"] = (0xA0, false), ["shift_l"] = (0xA0, false),
                ["shift_r"] = (0xA1, false), ["space"] = (0x20, false), ["tab"] = (0x09, false),
                ["up"] = (0x26, true), ["insert"] = (0x2D, true), ["menu"] = (0x5D, true),
                ["num_lock"] = (0x90, true), ["pause"] = (0x13, false), ["print_screen"] = (0x2C, true),
                ["scroll_lock"] = (0x91, false),
                ["media_play_pause"] = (0xB3, true), ["media_volume_mute"] = (0xAD, true),
                ["media_volume_down"] = (0xAE, true), ["media_volume_up"] = (0xAF, true),
                ["media_previous"] = (0xB1, true), ["media_next"] = (0xB0, true),
            };
            for (int i = 1; i <= 24; i++) d["f" + i] = ((ushort)(0x70 + i - 1), false);
            return d;
        }

        readonly HashSet<string> downButtons = new HashSet<string>();
        readonly Dictionary<string, (ushort Vk, ushort Scan, uint Flags)> downKeys = new Dictionary<string, (ushort, ushort, uint)>();
        static readonly int InputSize = Marshal.SizeOf<Native.INPUT>();

        static void Send(Native.INPUT inp)
        {
            if (InputHelperLink.Input(inp)) return;        // via the SYSTEM helper (UAC "Yes/No" accepts it)
            Native.SendInput(1, new[] { inp }, InputSize);
        }

        static Native.INPUT Mouse(uint flags, uint data = 0) => new Native.INPUT
        {
            type = Native.INPUT_MOUSE,
            U = new Native.InputUnion { mi = new Native.MOUSEINPUT { dwFlags = flags, mouseData = data } },
        };

        static Native.INPUT Key(ushort vk, ushort scan, uint flags) => new Native.INPUT
        {
            type = Native.INPUT_KEYBOARD,
            U = new Native.InputUnion { ki = new Native.KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } },
        };

        public void Move(int x, int y)
        {
            if (!InputHelperLink.Move(x, y)) Native.SetCursorPos(x, y);
        }

        public void Button(string name, bool down)
        {
            uint flag;
            switch (name)
            {
                case "left": flag = down ? Native.MOUSEEVENTF_LEFTDOWN : Native.MOUSEEVENTF_LEFTUP; break;
                case "right": flag = down ? Native.MOUSEEVENTF_RIGHTDOWN : Native.MOUSEEVENTF_RIGHTUP; break;
                case "middle": flag = down ? Native.MOUSEEVENTF_MIDDLEDOWN : Native.MOUSEEVENTF_MIDDLEUP; break;
                default: return;
            }
            Send(Mouse(flag));
            if (down) downButtons.Add(name); else downButtons.Remove(name);
        }

        /// <summary>dy notches (+ up, − down), like pynput mouse.scroll(0, dy).</summary>
        public void Scroll(int dy)
        {
            if (dy == 0) return;
            dy = Math.Clamp(dy, -50, 50);
            Send(Mouse(Native.MOUSEEVENTF_WHEEL, unchecked((uint)(dy * 120))));
        }

        public void KeyEvent(bool down, string special, string ch)
        {
            ushort vk, scan;
            uint flags;
            string id;
            if (!string.IsNullOrEmpty(special))
            {
                if (!Special.TryGetValue(special, out var sp)) return;
                vk = sp.Vk;
                scan = (ushort)Native.MapVirtualKeyW(vk, 0);
                flags = sp.Ext ? Native.KEYEVENTF_EXTENDEDKEY : 0;
                id = "s:" + special;
            }
            else if (ch != null && ch.Length == 1)
            {
                short r = Native.VkKeyScanW(ch[0]);
                int mods = (r >> 8) & 0xFF;
                if (r != -1 && mods == 0)
                {
                    vk = (ushort)(r & 0xFF);
                    scan = (ushort)Native.MapVirtualKeyW(vk, 0);
                    flags = 0;
                }
                else
                {
                    vk = 0;
                    scan = ch[0];
                    flags = Native.KEYEVENTF_UNICODE;
                }
                id = "c:" + ch;
            }
            else return;

            if (down)
            {
                Send(Key(vk, scan, flags));
                downKeys[id] = (vk, scan, flags);
            }
            else
            {
                Send(Key(vk, scan, flags | Native.KEYEVENTF_KEYUP));
                downKeys.Remove(id);
            }
        }

        /// <summary>So Ctrl/Shift and mouse buttons don't stay "stuck" when the connection drops.</summary>
        public void ReleaseAll()
        {
            foreach (var k in downKeys.Values.ToList())
            {
                try { Send(Key(k.Vk, k.Scan, k.Flags | Native.KEYEVENTF_KEYUP)); } catch { }
            }
            downKeys.Clear();
            foreach (var b in downButtons.ToList())
            {
                try { Button(b, false); } catch { }
            }
            downButtons.Clear();
        }
    }

    static class Elevation
    {
        static bool? isAdmin;
        static double fgTime = -10;
        static bool fgResult;
        static readonly object Lk = new object();

        public static bool IsAdmin
        {
            get
            {
                if (isAdmin == null)
                {
                    try
                    {
                        using var id = WindowsIdentity.GetCurrent();
                        isAdmin = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
                    }
                    catch { isAdmin = false; }
                }
                return isAdmin.Value;
            }
        }

        /// <summary>An admin (elevated) window is in front and we are not admin → Windows blocks our clicks/keys (UIPI).</summary>
        public static bool ForegroundBlocked()
        {
            if (IsAdmin) return false;
            lock (Lk)
            {
                double now = Clock.Now();
                if (now - fgTime < 0.8) return fgResult;
                fgTime = now;
                fgResult = ForegroundIsElevated();
                return fgResult;
            }
        }

        static bool ForegroundIsElevated()
        {
            try
            {
                var hwnd = Native.GetForegroundWindow();
                if (hwnd == IntPtr.Zero) return false;
                Native.GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == 0 || pid == (uint)Environment.ProcessId) return false;
                var hp = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (hp == IntPtr.Zero) return false;
                try
                {
                    if (!Native.OpenProcessToken(hp, Native.TOKEN_QUERY, out IntPtr tok))
                        return true;            // a normal process can't read an admin process's token → admin
                    try
                    {
                        if (Native.GetTokenInformation(tok, Native.TokenElevation, out uint elev, 4, out _))
                            return elev != 0;
                    }
                    finally { Native.CloseHandle(tok); }
                }
                finally { Native.CloseHandle(hp); }
            }
            catch { }
            return false;
        }
    }
}
