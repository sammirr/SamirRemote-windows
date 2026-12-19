// Clicking UAC "Yes/No" remotely.
//
// Why it didn't work: the UAC window (consent.exe) runs at SYSTEM integrity. Windows (UIPI) drops mouse/keyboard
// input sent by any program with a LOWER level — even an admin SamirBeam is one step below. Remote-desktop tools
// solve this the same way as here:
//
//   SamirBeam.exe --service        Windows service "SamirBeamSvc" (LocalSystem, installed with Administrator mode).
//                                  Keeps one helper running in the user's session with the SYSTEM token.
//   SamirBeam.exe --input-helper   that helper: a local pipe that only an ELEVATED SamirBeam.exe can open.
//                                  It replays the mouse/keyboard input at SYSTEM level on the active desktop,
//                                  so the UAC buttons (and admin windows) accept the clicks.
//
// The normal SamirBeam sends its input through the pipe when the helper is there, otherwise directly (as before).
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;

namespace SamirBeam
{
    /// <summary>Client side (in the normal SamirBeam): forwards raw input to the SYSTEM helper if it's there.</summary>
    static class InputHelperLink
    {
        public static bool IsHelperProcess;              // true inside the helper itself (never forward)
        static readonly object Lk = new object();
        static NamedPipeClientStream pipe;
        static double nextTry;

        public static string PipeName(int session) => "SamirBeamInput-" + session;

        /// <summary>Is the helper reachable now (Settings status)? Tries to connect and waits ≤ 0.6 s.</summary>
        public static bool Probe()
        {
            if (IsHelperProcess) return false;
            lock (Lk)
            {
                nextTry = 0;
                if (Ensure()) return true;
            }
            for (int i = 0; i < 12 && connecting; i++) Thread.Sleep(50);       // ≤ 0.6 s, Settings only
            lock (Lk) return pipe != null && pipe.IsConnected;
        }

        static volatile bool connecting;

        /// <summary>Current state WITHOUT waiting — starts a background (re)connect if needed and returns right away.
        /// For the Settings window, so opening it never blocks the UI thread.</summary>
        public static bool ConnectedNow
        {
            get
            {
                if (IsHelperProcess) return false;
                lock (Lk)
                {
                    nextTry = 0;          // let Ensure start a connect attempt now
                    Ensure();             // non-blocking: spins a thread, returns at once
                    return pipe != null && pipe.IsConnected;
                }
            }
        }

        /// <summary>Is the helper connected? Never waits: a (re)connect runs on its own thread, at most every 5 s —
        /// this is called on the input path, and waiting there made the remote mouse stutter.</summary>
        static bool Ensure()
        {
            if (pipe != null && pipe.IsConnected) return true;
            if (pipe != null)
            {
                try { pipe.Dispose(); } catch { }
                pipe = null;
            }
            if (connecting || Clock.Now() < nextTry || !Elevation.IsAdmin) return false;   // elevated only (the pipe enforces it too)
            nextTry = Clock.Now() + 5;
            connecting = true;
            new Thread(() =>
            {
                try
                {
                    var p = new NamedPipeClientStream(".", PipeName(Process.GetCurrentProcess().SessionId), PipeDirection.Out);
                    p.Connect(500);
                    lock (Lk)
                    {
                        pipe?.Dispose();
                        pipe = p;
                    }
                    Log.Error("input helper connected (UAC can be clicked remotely)");
                }
                catch { }
                finally { connecting = false; }
            }) { IsBackground = true, Name = "helper-connect" }.Start();
            return false;
        }

        static bool Write(byte[] msg)
        {
            if (IsHelperProcess) return false;
            lock (Lk)
            {
                if (!Ensure()) return false;
                try
                {
                    pipe.Write(msg, 0, msg.Length);
                    pipe.Flush();
                    return true;
                }
                catch
                {
                    try { pipe.Dispose(); } catch { }
                    pipe = null;
                    return false;
                }
            }
        }

        /// <summary>'M' x y — cursor position (SetCursorPos).</summary>
        public static bool Move(int x, int y)
        {
            var b = new byte[9];
            b[0] = (byte)'M';
            BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(1), x);
            BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(5), y);
            return Write(b);
        }

        /// <summary>'I' — one INPUT for SendInput (mouse: flags+data, keyboard: vk+scan+flags).</summary>
        public static bool Input(Native.INPUT inp)
        {
            var b = new byte[1 + 4 + 4 + 4 + 4];
            b[0] = (byte)'I';
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(1), inp.type);
            if (inp.type == Native.INPUT_MOUSE)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(5), inp.U.mi.dwFlags);
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(9), inp.U.mi.mouseData);
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(5), inp.U.ki.wVk);
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(9), inp.U.ki.wScan);
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(13), inp.U.ki.dwFlags);
            }
            return Write(b);
        }
    }

    /// <summary>SamirBeam.exe --input-helper (runs as SYSTEM in the user's session, started by the service).</summary>
    static class InputHelper
    {
        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
        [DllImport("user32.dll", SetLastError = true)] static extern bool SetThreadDesktop(IntPtr desk);
        [DllImport("user32.dll", SetLastError = true)] static extern bool CloseDesktop(IntPtr desk);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint pid);

        static IntPtr curDesk = IntPtr.Zero;

        /// <summary>Input goes to the desktop the user sees now (normal, UAC, lock screen).</summary>
        static void FollowInputDesktop()
        {
            var d = OpenInputDesktop(0, false, 0x10000000 /* GENERIC_ALL */);
            if (d == IntPtr.Zero) return;
            if (SetThreadDesktop(d))
            {
                if (curDesk != IntPtr.Zero) CloseDesktop(curDesk);
                curDesk = d;
            }
            else
                CloseDesktop(d);
        }

        static bool ClientIsUs(NamedPipeServerStream s)
        {
            try
            {
                if (!GetNamedPipeClientProcessId(s.SafePipeHandle.DangerousGetHandle(), out uint pid)) return false;
                using var p = Process.GetProcessById((int)pid);
                var path = p.MainModule?.FileName;
                return path != null && string.Equals(Path.GetFullPath(path), Path.GetFullPath(Environment.ProcessPath ?? ""),
                                                     StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        static PipeSecurity Security()
        {
            // SYSTEM and ELEVATED administrators only: a normal (non-admin) program of the user can't open it,
            // so it can't be used to get around Windows' protection.
            var ps = new PipeSecurity();
            ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
            return ps;
        }

        public static int Run()
        {
            InputHelperLink.IsHelperProcess = true;
            var name = InputHelperLink.PipeName(Process.GetCurrentProcess().SessionId);
            var buf = new byte[17];
            while (true)
            {
                try
                {
                    using var s = NamedPipeServerStreamAcl.Create(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                                                                  PipeOptions.None, 4096, 4096, Security());
                    s.WaitForConnection();
                    if (!ClientIsUs(s))
                    {
                        Log.Error("input helper: refused a client that is not SamirBeam.exe");
                        continue;
                    }
                    while (true)
                    {
                        int op = s.ReadByte();
                        if (op < 0) break;
                        if (op == 'M')
                        {
                            if (!ReadAll(s, buf, 8)) break;
                            FollowInputDesktop();
                            Native.SetCursorPos(BinaryPrimitives.ReadInt32LittleEndian(buf), BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(4)));
                        }
                        else if (op == 'I')
                        {
                            if (!ReadAll(s, buf, 16)) break;
                            uint type = BinaryPrimitives.ReadUInt32LittleEndian(buf);
                            var inp = new Native.INPUT { type = type };
                            if (type == Native.INPUT_MOUSE)
                                inp.U.mi = new Native.MOUSEINPUT
                                {
                                    dwFlags = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(4)),
                                    mouseData = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(8)),
                                };
                            else
                                inp.U.ki = new Native.KEYBDINPUT
                                {
                                    wVk = (ushort)BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(4)),
                                    wScan = (ushort)BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(8)),
                                    dwFlags = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(12)),
                                };
                            FollowInputDesktop();
                            Native.SendInput(1, new[] { inp }, Marshal.SizeOf<Native.INPUT>());
                        }
                        else break;                        // unknown → drop this client
                    }
                }
                catch (Exception ex)
                {
                    Log.Error("input helper: " + ex.Message);
                    Thread.Sleep(1000);
                }
            }
        }

        static bool ReadAll(Stream s, byte[] buf, int n)
        {
            int got = 0;
            while (got < n)
            {
                int r = s.Read(buf, got, n - got);
                if (r <= 0) return false;
                got += r;
            }
            return true;
        }
    }

    /// <summary>SamirBeam.exe --service — the Windows service that keeps the SYSTEM input helper running
    /// in the active session (restarts it after a sign-out, a user switch or a crash).</summary>
    sealed class HelperService : ServiceBase
    {
        public const string Name = "SamirBeamSvc";

        [DllImport("kernel32.dll")] static extern uint WTSGetActiveConsoleSessionId();
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr proc, uint access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool DuplicateTokenEx(IntPtr tok, uint access, IntPtr attrs, int level, int type, out IntPtr newTok);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool SetTokenInformation(IntPtr tok, int cls, ref uint info, int len);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CreateProcessAsUser(IntPtr tok, string app, string cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags,
                                               IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr h, uint ms);
        [DllImport("kernel32.dll")] static extern bool TerminateProcess(IntPtr h, uint code);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct STARTUPINFO
        {
            public int cb;
            public string lpReserved, lpDesktop, lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct PROCESS_INFORMATION
        {
            public IntPtr hProcess, hThread;
            public int dwProcessId, dwThreadId;
        }

        volatile bool running;
        Thread loop;
        IntPtr helper = IntPtr.Zero;
        uint helperSession = 0xFFFFFFFF;

        public HelperService()
        {
            ServiceName = Name;
            CanStop = true;
            CanShutdown = true;
            AutoLog = false;
        }

        public static int Run()
        {
            ServiceBase.Run(new HelperService());
            return 0;
        }

        protected override void OnStart(string[] args)
        {
            running = true;
            loop = new Thread(Loop) { IsBackground = true, Name = "helper-keeper" };
            loop.Start();
        }

        protected override void OnStop()
        {
            running = false;
            KillHelper();
        }

        protected override void OnShutdown() => OnStop();

        void Loop()
        {
            while (running)
            {
                try
                {
                    uint sid = WTSGetActiveConsoleSessionId();
                    bool alive = helper != IntPtr.Zero && WaitForSingleObject(helper, 0) != 0;     // 0 = exited
                    if (sid != 0xFFFFFFFF && sid != 0 && (!alive || sid != helperSession))
                    {
                        KillHelper();
                        StartHelper(sid);
                    }
                }
                catch (Exception ex) { Log.Error("service: " + ex.Message); }
                Thread.Sleep(2000);
            }
        }

        void KillHelper()
        {
            if (helper == IntPtr.Zero) return;
            try { TerminateProcess(helper, 0); } catch { }
            CloseHandle(helper);
            helper = IntPtr.Zero;
        }

        void StartHelper(uint session)
        {
            if (!OpenProcessToken(GetCurrentProcess(), 0xF01FF /* TOKEN_ALL_ACCESS */, out var tok))
                throw new IOException("OpenProcessToken " + Marshal.GetLastWin32Error());
            try
            {
                if (!DuplicateTokenEx(tok, 0x02000000 /* MAXIMUM_ALLOWED */, IntPtr.Zero, 2 /* impersonation */, 1 /* primary */, out var dup))
                    throw new IOException("DuplicateTokenEx " + Marshal.GetLastWin32Error());
                try
                {
                    if (!SetTokenInformation(dup, 12 /* TokenSessionId */, ref session, 4))
                        throw new IOException("SetTokenInformation " + Marshal.GetLastWin32Error());
                    var exe = Environment.ProcessPath;
                    var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), lpDesktop = "winsta0\\default" };
                    if (!CreateProcessAsUser(dup, exe, $"\"{exe}\" --input-helper", IntPtr.Zero, IntPtr.Zero, false,
                                             0x08000000 /* CREATE_NO_WINDOW */, IntPtr.Zero, Path.GetDirectoryName(exe), ref si, out var pi))
                        throw new IOException("CreateProcessAsUser " + Marshal.GetLastWin32Error());
                    CloseHandle(pi.hThread);
                    helper = pi.hProcess;
                    helperSession = session;
                }
                finally { CloseHandle(dup); }
            }
            finally { CloseHandle(tok); }
        }
    }
}
