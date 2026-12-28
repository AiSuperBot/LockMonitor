// LockMonitor agent. Install-Auto.ps1 puts it into "%ProgramFiles%\LockMonitor\LockMonitor-Agent.exe" and has Windows
// start it at sign-in with the user's normal rights. It waits and holds nothing. While the PC is unlocked it only notes
// which windows are on the highest-numbered screen. At Win+L the elevated helper (Switch-LastScreen.exe, started by
// Windows' own lock event) takes that screen off the Windows desktop; this program then owns the screen and redraws the
// noted windows on it, live, until the PC is unlocked. Then the helper puts the screen back.
//
// The lock itself is not touched: no Windows file is patched, Win+L is not intercepted, nothing imitates the lock
// screen. The kept screen shows pictures only: it has no pointer, no focus and takes no input. Windows are read, never
// typed or clicked into; the only things done to them are to give them back the size they had during a lock (see
// Pix.Arrange), to keep them out of sight while the user signs in until their screen is back (see Pix.Arrange and
// Pix.Away), to put them back then, a few pixels smaller until the desktop has settled (see Pix.Home and Pix.PutBack),
// to make maximized windows on the other screens that much smaller for a moment then (see Pix.Nudge), and to have
// windows draw themselves again after each of these (see Pix.Redraw).
//
//   LockMonitor-Agent.exe                     the agent (no window). Log: %LOCALAPPDATA%\LockMonitor\log.txt
//   LockMonitor-Agent.exe -selftest | more    checks this PC's graphics and window capture; nothing stays changed
//   LockMonitor-Agent.exe -frames <folder>    test: the agent, but the pictures go to PNG files instead of the screen
//
// Needs Windows 10 2004+ or 11 in the Enterprise, Pro for Workstations or IoT Enterprise edition (only these hand a
// screen to a program) and a WDDM 2.x display driver. "Measured" in a comment means: seen in the test VM or on real PCs.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Windows.Devices.Display;
using Windows.Devices.Display.Core;
using Windows.Graphics;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Forms = System.Windows.Forms;

[assembly: AssemblyTitle("LockMonitor agent: keeps one screen's windows showing while Windows is locked")]

// Windows is still busy with the screen (it only just left the desktop): worth asking again at once.
public class NotReady : Exception { public NotReady(string message) : base(message) { } }

// windows.devices.display.core.interop.h: derives from IUnknown (not IInspectable), so CreateSharedHandle is slot 3.
[ComImport, Guid("64338358-366A-471B-BD56-DD8EF48E439B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDisplayDeviceInterop {
    [PreserveSig] int CreateSharedHandle([MarshalAs(UnmanagedType.IUnknown)] object o, IntPtr sa, uint access, IntPtr name, out IntPtr handle);
    [PreserveSig] int OpenSharedHandle(IntPtr h, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object o);
}

// The lock flag as the agent needs it: many times a second while it shows pictures, so that it lets go of the screen the
// moment the PC is unlocked. Windows' own answer (Common.SessionFlag) is a call into the session manager, the dearest
// call this program makes (measured: 130 us), so it is asked at most every 2 s, and every 10 s while the PC is unlocked;
// in between, Windows' own announcement of each lock and unlock (WM_WTSSESSION_CHANGE, to a message-only window on a
// thread of its own) keeps the flag current at once. Message-only: such a window gets no broadcasts (measured: .NET's
// SystemEvents, whose window gets them all, made the waiting agent 55% dearer). Without announcements (no window)
// Windows is asked every time.
// Windows also says when the PC goes to sleep and when it wakes up: to a callback, not to a message-only window
// (measured: the window got nothing). Each lock, unlock, sleep and wake-up ends a Wait at once.
public static class Session {
    delegate IntPtr WndProc(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct WNDCLASS { public uint style; public WndProc proc; public int clsExtra, wndExtra; public IntPtr inst, icon, cursor, brush; public string menu, name; }
    [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr h; public uint msg; public IntPtr w, l; public uint time; public int x, y; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern ushort RegisterClass(ref WNDCLASS c);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowEx(int ex, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr p);
    [DllImport("user32.dll")] static extern IntPtr DefWindowProc(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern int GetMessage(out MSG m, IntPtr h, uint min, uint max);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessage(ref MSG m);
    [DllImport("wtsapi32.dll")] static extern bool WTSRegisterSessionNotification(IntPtr h, int flags);
    [DllImport("user32.dll")] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr h);
    delegate uint PowerProc(IntPtr context, uint type, IntPtr setting);
    [StructLayout(LayoutKind.Sequential)] struct SUBSCRIBE { public PowerProc proc; public IntPtr context; }   // DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
    [DllImport("powrprof.dll")] static extern uint PowerRegisterSuspendResumeNotification(uint flags, IntPtr recipient, out IntPtr handle);

    static volatile int flag = -1;   // as Common.SessionFlag: 0 locked, 1 unlocked, -1 not known
    static volatile int news;        // counts announcements: an answer asked for before the latest one is older than it
    static volatile bool told;       // announcements arrive
    static long asked;               // Stopwatch time of the last answer
    static long lockedAt;            // Stopwatch time of the latest lock announcement
    static int naps;                 // counts the moments the PC went to sleep or woke up
    static volatile bool asleep;     // between "goes to sleep" and "woke up"
    static readonly WndProc proc = Announced;   // kept alive: Windows calls these as long as the program runs
    static readonly PowerProc power = Power;
    static readonly AutoResetEvent changed = new AutoResetEvent(false);
    // set while this program owns no screen; the PC waits for it before it sleeps
    public static readonly ManualResetEvent Free = new ManualResetEvent(true);
    // run the moment the PC is unlocked, before anything else (see Pix.Away)
    public static volatile Action Unlocking;

    static Session() {
        Thread t = new Thread(() => {
            WNDCLASS c = new WNDCLASS(); c.proc = proc; c.name = "LockMonitor.Session";
            if (RegisterClass(ref c) == 0) return;
            IntPtr h = CreateWindowEx(0, c.name, null, 0, 0, 0, 0, 0, new IntPtr(-3), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);   // -3 = HWND_MESSAGE
            if (h == IntPtr.Zero || !WTSRegisterSessionNotification(h, 0)) return;   // 0 = this session only
            told = true;
            MSG m; while (GetMessage(out m, IntPtr.Zero, 0, 0) > 0) DispatchMessage(ref m);
        });
        t.IsBackground = true; t.Start();
        SUBSCRIBE s = new SUBSCRIBE(); s.proc = power;
        IntPtr p = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(SUBSCRIBE)));   // never freed: Windows may read it as long as the program runs
        Marshal.StructureToPtr(s, p, false);
        IntPtr reg; PowerRegisterSuspendResumeNotification(2, p, out reg);   // 2 = DEVICE_NOTIFY_CALLBACK
    }
    static IntPtr Announced(IntPtr h, uint msg, IntPtr w, IntPtr l) {
        if (msg == 0x2B1) {   // WM_WTSSESSION_CHANGE: 7 = locked, 8 = unlocked; anything else (sign-out, remote connect...): ask Windows
            int what = w.ToInt32();
            Action a = Unlocking;
            // a picture taken meanwhile treats the windows as during the sign-in: it would call them back otherwise
            if (what == 8) Interlocked.Exchange(ref signing, Stopwatch.GetTimestamp());
            if (what == 8 && a != null) try { a(); } catch (Exception) { }   // must not end this thread
            if (what == 7) Interlocked.Exchange(ref lockedAt, Stopwatch.GetTimestamp());
            if (what == 8) asleep = false;   // awake, whatever the power notices said (not at a lock: one comes with a sleep)
            flag = what == 7 ? 0 : what == 8 ? 1 : -1; news++; Interlocked.Exchange(ref asked, Stopwatch.GetTimestamp());
            changed.Set();
        }
        return DefWindowProc(h, msg, w, l);
    }
    // Display objects from before a sleep cannot be trusted after it (the graphics adapter was switched off), so the
    // screen is given up before the PC sleeps, and owned afresh once it woke up.
    static uint Power(IntPtr context, uint type, IntPtr setting) {
        if (type == 4 || type == 0x12) {   // PBT_APMSUSPEND: about to sleep; PBT_APMRESUMEAUTOMATIC: woke up
            asleep = type == 4; Interlocked.Increment(ref naps);
            changed.Set();
            if (asleep) Free.WaitOne(1500);   // Windows allows about 2 s for this answer
        }
        return 0;
    }
    static int Flag() {
        long now = Stopwatch.GetTimestamp();
        if (!told || flag == -1 || now - Interlocked.Read(ref asked) > (flag == 1 ? 10 : 2) * Stopwatch.Frequency) {
            int before = news, f = Common.SessionFlag();
            if (before == news) { flag = f; Interlocked.Exchange(ref asked, now); }
        }
        return flag;
    }
    public static bool Locked() { return Flag() == 0; }
    public static bool Unlocked() { return Flag() == 1; }
    // A screen saver is up that locks the PC when it ends ("On resume, display logon screen": the user's setting, or the
    // organization's policy, which wins), longer than its grace period, within which Windows lets the user back without
    // the password (ScreenSaverGracePeriod: 5 s unless set otherwise; 1 s more here). Windows locks the PC only at its
    // end (measured, Windows 10: no lock while it ran; the key that ended it locked the PC). Asked every 0.7 s.
    [DllImport("user32.dll")] static extern bool SystemParametersInfo(uint action, uint param, out int value, uint flags);
    static readonly long grace = ((long)GraceSeconds() + 1) * Stopwatch.Frequency;
    static long saverFrom;   // Stopwatch time it was first seen up; 0: not up
    // shortcut: whether Settings' screen saver preview counts as running is not checked (a preview longer than the grace
    // period would lock the PC); if it does, also require the input desktop to be the screen saver's own ("Screen-saver").
    public static bool Saver() {
        int on, secure;
        bool up = SystemParametersInfo(0x72, 0, out on, 0) && on != 0;   // SPI_GETSCREENSAVERRUNNING
        if (up) {
            object p = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Policies\Microsoft\Windows\Control Panel\Desktop", "ScreenSaverIsSecure", null);
            up = p != null ? p.ToString() == "1" : SystemParametersInfo(0x76, 0, out secure, 0) && secure != 0;   // SPI_GETSCREENSAVESECURE
        }
        long now = Stopwatch.GetTimestamp();
        if (!up) saverFrom = 0; else if (saverFrom == 0) saverFrom = now;
        return up && now - saverFrom >= grace;
    }
    static int GraceSeconds() {
        try {
            object g = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "ScreenSaverGracePeriod", null);
            int s; return g != null && int.TryParse(g.ToString(), out s) && s >= 0 ? s : 5;
        } catch (Exception) { return 5; }
    }
    // The sign-in screen is up, so the PC is about to be unlocked. Windows shows it on a desktop of its own, which this
    // program may not open (measured: refused from the moment the password box appears until the unlock; the lock
    // screen's picture before that is on the user's own desktop). And for 2 s after: at the unlock the sign-in screen
    // goes a moment before Windows says the PC is unlocked (measured). Not in the first 3 s of a lock: the lock itself
    // passes through that desktop (measured: for 0.7 s).
    static long signing;   // Stopwatch time the sign-in screen was last seen, or the unlock announced
    public static bool SigningIn() {
        long now = Stopwatch.GetTimestamp();
        if (now - Interlocked.Read(ref lockedAt) >= 3 * Stopwatch.Frequency) {
            IntPtr d = OpenInputDesktop(0, false, 0x0001);   // DESKTOP_READOBJECTS
            if (d == IntPtr.Zero) Interlocked.Exchange(ref signing, now); else CloseDesktop(d);
        }
        return NearUnlock;
    }
    // the same as last said, without asking Windows: true from the unlock announcement on, also amid a picture; not for
    // the unlock before this lock (locked again at once)
    public static bool NearUnlock {
        get { long s = Interlocked.Read(ref signing); return Stopwatch.GetTimestamp() - s < 2 * Stopwatch.Frequency && s > Interlocked.Read(ref lockedAt); }
    }
    public static int Naps { get { return Thread.VolatileRead(ref naps); } }
    // between "about to sleep" and "woke up" (or the next unlock, should the wake-up go unsaid)
    public static bool Asleep { get { return asleep; } }
    // Sleeps up to ms; returns early at a lock, unlock, sleep or wake-up.
    public static void Wait(int ms) { changed.WaitOne(ms); }
}

public static class Pwr {   // ES_CONTINUOUS 0x80000000 | ES_SYSTEM_REQUIRED 1 | ES_DISPLAY_REQUIRED 2; holds for the calling thread
    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint f);
    // Windows has one display-power switch for all screens and blanks them a minute after locking: while a picture is
    // shown, the PC is kept awake and the displays on (measured: the request holds through the lock). false = refused.
    public static bool Keep(bool on) { return SetThreadExecutionState(on ? 0x80000003u : 0x80000000u) != 0; }
    // That request only keeps them on: when the PC locked by itself after its displays had gone dark, they stayed dark
    // (measured). Asked once, without ES_CONTINUOUS, it switches them on again (measured; a display power request and
    // SC_MONITORPOWER did not).
    public static void Wake() { SetThreadExecutionState(2); }
}

// One picture, kept as a plain Windows bitmap (DIB section): window pictures are copied into it by Windows' own bitmap
// routines and the GPU reads it from there, with no conversions in between. Gdi is a System.Drawing view of the same
// memory, for text; made when first asked for, as it loads GDI+, which the windows' pictures do not need.
// With a margin (Room: the screen's picture), the bitmap is that much larger on every side and the picture is its middle
// (Bits, Stride, and Dc, whose origin is moved there), so that a window can be drawn straight into its place with its
// invisible borders (see View and Pix.Blit).
public class Frame : IDisposable {
    [StructLayout(LayoutKind.Sequential)] struct BITMAPINFOHEADER { public int size, width, height; public short planes, bitCount; public int compression, sizeImage, xppm, yppm, clrUsed, clrImportant; }
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool PatBlt(IntPtr dc, int x, int y, int w, int h, uint rop);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();
    [DllImport("gdi32.dll")] static extern bool SetViewportOrgEx(IntPtr dc, int x, int y, IntPtr old);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateFileMapping(IntPtr file, IntPtr sa, uint protect, uint sizeHigh, uint sizeLow, string name);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    public const int Room = 32;   // more than any window's invisible border: 7 to 8 px at 100% scaling, about 15 at 200%
    public readonly int W, H, Stride, Margin;
    public readonly IntPtr Bits, Dc;
    // The rows that each of the screen's two surfaces still lacks (see Show.Run): every row at first, then what Changed
    // finds; Gfx.Upload ticks them off.
    public readonly bool[][] Stale;
    int from, to;   // the rows Changed looks at: all of them, unless Only said that no others were drawn into
    IntPtr section, dib, old, view, viewDc, viewOld; long viewAt = -1; int viewRows; Bitmap gdi; ulong[] sums; bool gone;

    public Frame(int w, int h, int margin = 0) {
        W = w; H = h; Margin = margin; Stride = (w + 2 * margin) * 4; Stale = new[] { new bool[h], new bool[h] }; to = h;
        int rows = h + 2 * margin;
        if (margin > 0) {   // in memory of its own that View can map a second time; one row more for a view that starts within the last one
            long size = (long)Stride * (rows + 1);
            section = CreateFileMapping(new IntPtr(-1), IntPtr.Zero, 4, (uint)(size >> 32), (uint)size, null);   // 4 = PAGE_READWRITE, page-file backed
            if (section == IntPtr.Zero) throw new OutOfMemoryException("no memory for a " + w + "x" + h + " picture");
        }
        BITMAPINFOHEADER bi = Header(w + 2 * margin, rows); IntPtr all;
        dib = CreateDIBSection(IntPtr.Zero, ref bi, 0, out all, section, 0);
        if (dib == IntPtr.Zero) { if (section != IntPtr.Zero) CloseHandle(section); throw new OutOfMemoryException("no memory for a " + w + "x" + h + " picture"); }
        Bits = all + margin * Stride + margin * 4;
        Dc = CreateCompatibleDC(IntPtr.Zero); old = SelectObject(Dc, dib);
        if (margin > 0) SetViewportOrgEx(Dc, margin, margin, IntPtr.Zero);
    }
    static BITMAPINFOHEADER Header(int w, int h) {   // 32 bits a pixel; negative height: first row on top
        BITMAPINFOHEADER bi = new BITMAPINFOHEADER(); bi.size = 40; bi.width = w; bi.height = -h; bi.planes = 1; bi.bitCount = 32; return bi;
    }
    public Bitmap Gdi { get { return gdi ?? (gdi = new Bitmap(W, H, Stride, PixelFormat.Format32bppRgb, Bits)); } }
    public void Clear() { Black(0, 0, W, H); }
    public void Black(int x, int y, int w, int h) { if (w > 0 && h > 0) PatBlt(Dc, x, y, w, h, 0x42); }   // 0x42 = BLACKNESS

    // A DC for drawing a window's picture straight into the picture: PrintWindow always draws at the top-left corner of the
    // bitmap, whatever the DC's origin (measured), so this is a second bitmap over the same memory, whose corner is at x, y
    // of the picture, and rows tall. As wide as a row of the whole bitmap: what is drawn must end within the margin, or it
    // would run on into the next row. Zero where the margin does not reach.
    public IntPtr View(int x, int y, int rows) {
        if (x < -Margin || y < -Margin) return IntPtr.Zero;
        if (section == IntPtr.Zero) return IntPtr.Zero;
        long at = (long)(Margin + y) * Stride + (Margin + x) * 4;
        if (at != viewAt || rows != viewRows) {   // kept for the next picture: the same window is usually in the same place
            DropView();
            BITMAPINFOHEADER bi = Header(Stride / 4, rows); IntPtr bits;
            view = CreateDIBSection(IntPtr.Zero, ref bi, 0, out bits, section, (uint)at);
            if (view == IntPtr.Zero) return IntPtr.Zero;
            viewDc = CreateCompatibleDC(IntPtr.Zero); viewOld = SelectObject(viewDc, view); viewAt = at; viewRows = rows;
        }
        return viewDc;
    }
    void DropView() {
        if (view == IntPtr.Zero) return;
        SelectObject(viewDc, viewOld); DeleteDC(viewDc); DeleteObject(view); view = viewDc = IntPtr.Zero; viewAt = -1;
    }

    // The rows that differ from the picture at the previous call, as [top, bottom); false when none do (the first call
    // reports all rows); only these rows need to go to the GPU. Each row is known by a fingerprint of its pixels, 8 bytes
    // instead of a copy of the row (a copy of the whole picture: 8 MB at 1920x1080, 32 MB at 3840x2160). Measured,
    // 1920x1080, Intel UHD 630 PC: 0.75 ms a picture whatever changed (comparing with a copy: 0.70 ms when nothing
    // changed, 0.77 for a band of rows, 0.44 when all rows did); the windows' pictures take 10 to 50 ms.
    public unsafe bool Changed(out int top, out int bottom) {
        GdiFlush();   // Windows may still be holding drawing back; the memory is read directly below
        bool all = sums == null;
        if (all) { sums = new ulong[H]; Only(0, H); }
        top = H; bottom = 0;
        byte* row = (byte*)Bits + (long)from * Stride; int n = W * 4;   // the picture's part of each row, not the margin
        for (int y = from; y < to; y++, row += Stride) {
            ulong s = Sum(row, n);
            if (all || s != sums[y]) { sums[y] = s; Stale[0][y] = Stale[1][y] = true; if (top == H) top = y; bottom = y + 1; }
        }
        Only(0, H);
        return top < bottom;
    }
    // Since the last Changed only the rows [top, bottom) were drawn into: the next one need not look at the others.
    public void Only(int top, int bottom) { from = Math.Max(0, top); to = Math.Min(H, bottom); }
    // One fingerprint for a part of the picture, of every fourth row: in a quarter of the time, and hardly anything that
    // changes in a window is less than four rows high.
    public unsafe ulong Look(int x, int y, int w, int h) {
        GdiFlush();
        int l = Math.Max(x, 0), r = Math.Min(x + w, W), b = Math.Min(y + h, H); ulong all = 1;
        if (l < r) for (y = Math.Max(y, 0); y < b; y += 4) all = (all << 32 | all >> 32) * 0x9E3779B97F4A7C15 ^ Sum((byte*)Bits + (long)y * Stride + l * 4, (r - l) * 4);
        return all;
    }
    // A fingerprint of n bytes (n a multiple of 4): eight chains of x = turned(x ^ the next 8 bytes) * an odd number, side
    // by side so that the processor works on them at once (four were twice as slow, measured). Every step can be undone,
    // so a change of any single 8-byte piece always changes the fingerprint. The half turn carries changes of high bits
    // into the low ones, which a multiplication alone never does (without it, two changes of a top bit in one chain
    // cancelled out, found in review), so that several changes cancel out with a chance of about 1 in 2^64.
    static unsafe ulong Sum(byte* p, int n) {
        const ulong K = 0x9E3779B97F4A7C15;
        // the pointer moves along, not an index: .NET works out an address for every index anew (measured with two versions
        // of its compiler: a fifth to a quarter of the time)
        ulong* q = (ulong*)p, end = q + (n >> 3);
        ulong a = 1, b = 2, c = 3, d = 4, e = 5, f = 6, g = 7, h = 8;
        for (; end - q >= 8; q += 8) {
            a ^= q[0]; b ^= q[1]; c ^= q[2]; d ^= q[3]; e ^= q[4]; f ^= q[5]; g ^= q[6]; h ^= q[7];
            a = (a << 32 | a >> 32) * K; b = (b << 32 | b >> 32) * K; c = (c << 32 | c >> 32) * K; d = (d << 32 | d >> 32) * K;
            e = (e << 32 | e >> 32) * K; f = (f << 32 | f >> 32) * K; g = (g << 32 | g >> 32) * K; h = (h << 32 | h >> 32) * K;
        }
        for (; q < end; q++) { a ^= *q; a = (a << 32 | a >> 32) * K; }
        if ((n & 4) != 0) { b ^= *(uint*)(p + n - 4); b = (b << 32 | b >> 32) * K; }
        a ^= e; b ^= f; c ^= g; d ^= h;   // a change in one chain still changes the result: the others stay as they were
        return a ^ (b << 16 | b >> 48) ^ (c << 32 | c >> 32) ^ (d << 48 | d >> 16);
    }

    public void Dispose() {
        if (gone) return; gone = true;
        if (gdi != null) gdi.Dispose();
        DropView();
        SelectObject(Dc, old); DeleteDC(Dc); DeleteObject(dib);
        if (section != IntPtr.Zero) CloseHandle(section);
    }
}

public static class Pix {
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("psapi.dll")] static extern bool EmptyWorkingSet(IntPtr process);

    // ---- windows: finding them and getting their live picture ----
    [StructLayout(LayoutKind.Sequential)] internal struct RECT {
        public int l, t, r, b; public bool Is(RECT o) { return l == o.l && t == o.t && r == o.r && b == o.b; }
        public bool Meets(RECT o) { return l < o.r && o.l < r && t < o.b && o.t < b; }
    }
    delegate bool EnumProc(IntPtr h, IntPtr p);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr p);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] internal static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hgt, uint flags);
    [DllImport("user32.dll")] static extern bool RedrawWindow(IntPtr h, IntPtr rc, IntPtr rgn, uint flags);
    [StructLayout(LayoutKind.Sequential)] internal struct PLACEMENT { public int length, flags, showCmd, minX, minY, maxX, maxY; public RECT normal; }   // WINDOWPLACEMENT
    [DllImport("user32.dll")] static extern bool GetWindowPlacement(IntPtr h, ref PLACEMENT p);
    [DllImport("user32.dll")] static extern bool SetWindowPlacement(IntPtr h, ref PLACEMENT p);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
    [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr hmon, int type, out uint dpiX, out uint dpiY);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT r, int size);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int v, int size);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr prev);
    [DllImport("gdi32.dll")] static extern bool StretchBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, uint rop);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();

    // sizes and pictures in real pixels on every screen, whatever its scaling (-4 = per-monitor aware v2; older Windows lacks it)
    public static void DpiAware() {
        try { if (!SetProcessDpiAwarenessContext(new IntPtr(-4))) SetThreadDpiAwarenessContext(new IntPtr(-4)); } catch (EntryPointNotFoundException) { }
    }

    // The part of a window that is really visible, in screen pixels. Windows adds an invisible resize border around
    // windows; the compositor knows the true outline (9 = DWMWA_EXTENDED_FRAME_BOUNDS). Asking it is by far the dearest
    // call here (measured: 62 us, the window's own rectangle 0.1 us), so whole and seen come in as the last answer for
    // this window and the compositor is asked again only when the window's rectangle is no longer the same.
    static bool Outline(IntPtr hwnd, ref RECT whole, ref RECT seen) {
        RECT now;
        if (!GetWindowRect(hwnd, out now) || now.r <= now.l || now.b <= now.t) return false;
        if (now.Is(whole) && seen.r > seen.l) return true;
        whole = now; RECT f;
        if (DwmGetWindowAttribute(hwnd, 9, out f, 16) == 0 && f.r > f.l && f.b > f.t) {
            seen.l = Math.Max(f.l, now.l); seen.t = Math.Max(f.t, now.t); seen.r = Math.Min(f.r, now.r); seen.b = Math.Min(f.b, now.b);
            if (seen.r > seen.l && seen.b > seen.t) return true;
        }
        seen = now; return true;
    }
    public static Rectangle Visible(IntPtr hwnd) { RECT w = new RECT(), s = new RECT(); return Outline(hwnd, ref w, ref s) ? Rectangle.FromLTRB(s.l, s.t, s.r, s.b) : Rectangle.Empty; }

    // What was on the screen: its windows, top-most first, in the screen's own pixels (noted while unlocked).
    // Left, Top: where the screen was on the desktop; Right: where the desktop ended, all screens together. Scale: the
    // screen's display scaling in percent; OtherScale: that of another desktop screen when it differs, else 0. Check: not a
    // lock but the setup's test.
    public class Snap {
        public string Device; public int Left, Top, W, H, Right, Scale, OtherScale; public List<Win> Wins = new List<Win>(); public bool Check;
        internal RECT Room;   // all of the screen but its taskbar, when noted
        internal Win Find(IntPtr h) { foreach (Win w in Wins) if (w.H == h) return w; return null; }   // a handful of windows: a list is quicker than a table
        internal int Px(int n) { return n * Math.Max(100, Math.Max(Scale, OtherScale)) / 100; }   // that many pixels at 100%, on the screen scaled most
        internal Snap ForCheck() { Snap c = (Snap)MemberwiseClone(); c.Check = true; return c; }
    }
    // One window: noted place and size (and Windows' own record of it, for PutBack); and, set anew for every picture, how
    // it is right now and where it goes.
    public class Win {
        public IntPtr H; public int X, Y, W, Hgt, Asked; public string Title;
        internal PLACEMENT place; internal RECT full;   // full: its whole outline, when noted
        internal RECT whole, seen; internal int bx, by, bw, bh; internal bool live, minimized; internal long askedAt;
        // for the pictures (see CaptureWindows): it is in the picture; was drawn into it this time; its fingerprint when it was
        // last looked at, and how many times in a row that was still the same
        internal bool shown, fresh; internal ulong look; internal int same;
        internal bool stale;   // was moved, resized or on no screen: to draw all of itself again once that is over (see Redraw)
        // for PutBack: nothing left to ask; was in its place; the user has moved or sized it, and what it was when they took it,
        // or in the latest round in which it waited to be maximized (been); asked for and not there yet: 1 its place and size,
        // 3 maximized; for Restack: its place among all windows from the top, and the window right above it, now and when it was
        // asked to another place
        internal bool done, home, hands, asked; internal RECT grip, been; internal int due, z; internal IntPtr over, was;
        // drawn pixel for pixel: its visible part is exactly the size of its place in the picture
        internal bool Exact { get { return seen.r - seen.l == bw && seen.b - seen.t == bh; } }
        // its visible part has the noted size (as of the last Outline)
        internal bool Sized { get { return seen.r - seen.l == W && seen.b - seen.t == Hgt; } }
        // how far its corner is from where it was noted, as of then too; and with screens of different scaling: about there
        internal int Off(Snap s) { return Math.Max(Math.Abs(seen.l - s.Left - X), Math.Abs(seen.t - s.Top - Y)); }
        internal bool Near(Snap s, out int off) { off = Off(s); return s.OtherScale != 0 && off <= s.Px(2 * Less); }
        internal bool Meets(int l, int t, int r, int b) { return bx < r && l < bx + bw && by < b && t < by + bh; }   // its place in the picture and this part of it overlap
        // where it is drawn: all of that place, or as much of its middle as it fills with its proportions kept
        internal void Drawn(out int x, out int y, out int w, out int h) {
            int sw = seen.r - seen.l, sh = seen.b - seen.t; double k = Math.Min((double)bw / sw, (double)bh / sh);
            w = Math.Max(1, (int)Math.Round(sw * k)); h = Math.Max(1, (int)Math.Round(sh * k)); x = bx + (bw - w) / 2; y = by + (bh - h) / 2;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFOEX { public int cbSize; public RECT mon, work; public uint flags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string device; }
    delegate bool MonProc(IntPtr hm, IntPtr dc, IntPtr rc, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonProc cb, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr hm, ref MONITORINFOEX mi);

    static readonly int InfoSize = Marshal.SizeOf(typeof(MONITORINFOEX));
    static bool Info(IntPtr hm, out MONITORINFOEX mi) { mi = new MONITORINFOEX(); mi.cbSize = InfoSize; return GetMonitorInfo(hm, ref mi); }
    // The screens of the desktop: handle and description of each.
    static List<KeyValuePair<IntPtr, MONITORINFOEX>> Monitors() {
        List<KeyValuePair<IntPtr, MONITORINFOEX>> all = new List<KeyValuePair<IntPtr, MONITORINFOEX>>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (hm, dc, rc, d) => {
            MONITORINFOEX mi; if (Info(hm, out mi)) all.Add(new KeyValuePair<IntPtr, MONITORINFOEX>(hm, mi));
            return true;
        }, IntPtr.Zero);
        return all;
    }

    internal static bool Listed(string device) { return Monitors().Exists(m => m.Value.device == device); }
    static bool On(IntPtr h, string device) { MONITORINFOEX mi; IntPtr on = MonitorFromWindow(h, 0); return on != IntPtr.Zero && Info(on, out mi) && mi.device == device; }   // a window, mostly on that screen

    // The screens as last looked at. Looks again, and says whether anything about them has changed since: one more or less,
    // another place, size or room beside the taskbar, or a new handle, which Windows gives them all with every change.
    static List<KeyValuePair<IntPtr, MONITORINFOEX>> desk = new List<KeyValuePair<IntPtr, MONITORINFOEX>>();
    static bool Changed() {
        List<KeyValuePair<IntPtr, MONITORINFOEX>> was = desk; desk = Monitors();
        if (desk.Count != was.Count) return true;
        for (int i = 0; i < was.Count; i++)
            if (desk[i].Key != was[i].Key || !desk[i].Value.mon.Is(was[i].Value.mon) || !desk[i].Value.work.Is(was[i].Value.work)) return true;
        return false;
    }

    // The highest-numbered screen of the desktop (\\.\DISPLAYn) and the app windows on it; before: the previous note, whose
    // window outlines are taken over where the windows have not moved (see Outline). null when the desktop has a single
    // screen: there is nothing to keep then.
    public static Snap Snapshot(Snap before) {
        if (Changed() && Stopwatch.GetTimestamp() < watched) RedrawSoon();   // a screen that came back late (a TV finding its signal, say)
        List<KeyValuePair<IntPtr, MONITORINFOEX>> all = desk;
        if (all.Count < 2) return null;
        IntPtr best = IntPtr.Zero; int bestN = -1; MONITORINFOEX bm = new MONITORINFOEX();
        Dictionary<IntPtr, int> scale = new Dictionary<IntPtr, int>();
        foreach (KeyValuePair<IntPtr, MONITORINFOEX> m in all) {
            uint dx, dy; scale[m.Key] = GetDpiForMonitor(m.Key, 0, out dx, out dy) == 0 ? (int)Math.Round(dx * 100.0 / 96) : 0;   // 0 = effective DPI; 96 is 100%
            int n = Common.Number(m.Value.device); if (n > bestN) { bestN = n; best = m.Key; bm = m.Value; }
        }
        if (best == IntPtr.Zero) return null;
        Snap s = new Snap(); s.Device = bm.device; s.Left = bm.mon.l; s.Top = bm.mon.t; s.W = bm.mon.r - bm.mon.l; s.H = bm.mon.b - bm.mon.t; s.Right = GetSystemMetrics(76) + GetSystemMetrics(78); s.Scale = scale[best]; s.Room = bm.work;
        foreach (int other in scale.Values) if (other != s.Scale && other != 0 && s.Scale != 0) s.OtherScale = other;
        StringBuilder text = new StringBuilder(256);
        EnumWindows((h, p) => {   // cheapest tests first: most of the hundreds of top-level windows fall out on the first line
            if (!IsWindowVisible(h) || IsIconic(h) || MonitorFromWindow(h, 0) != best || !Content(h, text)) return true;
            text.Length = 0; GetWindowText(h, text, 256); if (text.Length == 0) return true;
            Win w = new Win(), was = before == null ? null : before.Find(h); w.H = h;
            if (was != null) { w.whole = was.whole; w.seen = was.seen; }
            if (!Outline(h, ref w.whole, ref w.seen)) return true;
            w.X = w.seen.l - bm.mon.l; w.Y = w.seen.t - bm.mon.t; w.W = w.seen.r - w.seen.l; w.Hgt = w.seen.b - w.seen.t; w.Title = text.ToString();
            w.full = w.whole; Place(w); s.Wins.Add(w); return true;
        }, IntPtr.Zero);
        return s;
    }

    // A visible window is an app's own, with something to see in it. text: a buffer to work with.
    static bool Content(IntPtr h, StringBuilder text) {
        if ((GetWindowLong(h, -20) & 0x20) != 0) return false;   // WS_EX_TRANSPARENT: click-through overlays (GPU vendor overlays, screen dimmers) are not content
        int cloaked; if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return false;   // hidden by Windows (other virtual desktop, suspended app)
        text.Length = 0; GetClassName(h, text, 256); string cls = text.ToString();
        return cls != "Progman" && cls != "WorkerW" && cls != "Shell_TrayWnd" && cls != "Shell_SecondaryTrayWnd";   // wallpaper and taskbars
    }

    // When the screen leaves the desktop, Windows moves its windows onto another screen, and shrinks or un-maximizes them
    // there (measured: a maximized browser arrived in its smaller, restored size; enlarged to fit, it looked like a lower
    // resolution). So a window that has another size than noted is asked to take its noted size again, in the corner of
    // the screen it is on now (measured: a browser will not reach past the screen's edge from where Windows put it);
    // nobody sees the desktop while the PC is locked. Nobody but the user who unlocks it: Windows shows the screens behind
    // its "Welcome" before the unlock (measured: the kept screen's windows flashed there). So while the sign-in screen is
    // up (hide), they are asked out of sight instead, beside every screen, and put into their place once their screen is
    // back (see PutBack). Not out of sight all through the lock: there most windows stop drawing (measured on Windows 10:
    // a classic window, and a Chrome that draws without the GPU). It asks without waiting (0x4000), so a window that does
    // not answer cannot hold the pictures up; at least half a second apart so that a slow app has the time to answer, and
    // for its size at most 3 times: one that will not take it is fitted instead. Calling one back from out of sight (the
    // sign-in screen went without an unlock) is no such ask: it is never given up.
    static readonly long Half = Stopwatch.Frequency / 2;
    static void Arrange(Win w, Snap s, bool hide) {
        // on no screen: out of sight, or left so when the PC was locked again before its screen was back (it would not draw)
        bool lost = MonitorFromWindow(w.H, 0) == IntPtr.Zero;
        long now = Stopwatch.GetTimestamp();
        if (lost) w.stale = true; else if (now - w.askedAt > 2 * Half) Anew(w);   // a second after its last ask it is as it will stay
        if (hide ? lost : (!lost && w.Sized) || Session.NearUnlock) return;   // not called back amid the unlock: Away just sent it off
        if ((!hide && !lost && w.Asked >= 3) || now - w.askedAt < Half) return;
        w.askedAt = now; w.stale = true;
        MONITORINFOEX mi;
        if (hide) Move(w.H, Beside(s), s.Top + w.Y, w.W, w.Hgt, w.whole, w.seen);
        else if (Info(MonitorFromWindow(w.H, 2), out mi)) {   // 2 = the nearest screen
            if (!lost) w.Asked++;
            bool own = mi.device == s.Device;   // locked again right after an unlock, its screen is still there: into its place, where Windows 11 will put it back
            Move(w.H, mi.mon.l + (own ? w.X : 0), mi.mon.t + (own ? w.Y : 0), w.W, w.Hgt, w.whole, w.seen);
        }
    }
    // At a lock, and when the PC woke up during one: sizes are asked for afresh, and every window draws itself again, one
    // of the right size half a second from now, when Windows has moved it (also onto a screen of another scaling).
    public static void Afresh(Snap s) { foreach (Win w in s.Wins) { w.Asked = 0; w.stale = true; w.askedAt = Stopwatch.GetTimestamp() - Half; } }
    // Right of every screen, the kept one included: still out of sight when it is back (measured: 100 px off on it, before);
    // also of the screens as they were noted: with the main screen kept, the others move left while it is away (found in review).
    static int Beside(Snap s) { return Math.Max(GetSystemMetrics(76) + GetSystemMetrics(78), Math.Max(s.Right, s.Left + s.W)) + 100; }   // SM_XVIRTUALSCREEN + SM_CXVIRTUALSCREEN
    // The same while the screen is freed but not handed over yet (Windows takes half a second for that, measured): the
    // windows have their size back by the first picture.
    public static void Fit(Snap s, bool hide) {
        foreach (Win w in s.Wins) if (IsWindowVisible(w.H) && !IsIconic(w.H) && Outline(w.H, ref w.whole, ref w.seen)) Arrange(w, s, hide);
    }
    // Asks a window, without waiting, for its visible part (seen, inside whole: Windows adds an invisible border) to be at
    // x, y and w x hgt. A maximized window refuses another place and size (measured: Windows kept one maximized on the
    // other screen, 1280x800 there against 1280x752 noted): it is un-maximized first, without being activated
    // (4 = SW_SHOWNOACTIVATE), and the request queues behind that (measured: both done in one go). 4 = same stacking,
    // 0x10 = no focus. false when Windows refuses that: one of a program that runs as administrator (Task Manager, say).
    static bool Move(IntPtr h, int x, int y, int w, int hgt, RECT whole, RECT seen) {
        if (IsZoomed(h)) ShowWindowAsync(h, 4);
        return Ask(h, x, y, w, hgt, whole, seen);
    }
    static bool Ask(IntPtr h, int x, int y, int w, int hgt, RECT whole, RECT seen) {
        return SetWindowPos(h, IntPtr.Zero, x - (seen.l - whole.l), y - (seen.t - whole.t),
            w + (whole.r - whole.l) - (seen.r - seen.l), hgt + (whole.b - whole.t) - (seen.b - seen.t), 0x4000 | 0x4 | 0x10);
    }
    // At the latest the moment Windows says the PC is unlocked (measured: 16 ms before the user's desktop is back), every
    // noted window is asked out of sight while its screen is not back: the sign-in screen was too short for that, say. Not
    // straight into its place where the screen was: its invisible border reaches into the screen beside that place, and
    // Chrome was then fitted into that screen at the unlock (measured). On whatever thread hears of the unlock, so with
    // outlines of its own: the pictures may be looking at the same windows. One to be maximized again waits there a little
    // smaller, for the same reason as in Home: Windows 11 may be the one that maximizes it.
    public static void Away(Snap s) {
        int x = Beside(s);
        foreach (Win w in s.Wins) if (IsWindowVisible(w.H) && !IsIconic(w.H)) Put(w, x, s.Top + w.Y, w.place.showCmd == 3 ? 2 * Less : 0);
    }
    // Every noted window into its noted place, the moment its screen is back, but a little smaller than noted (Less) until
    // the desktop has settled (see PutBack). It then gets its full size, or is maximized: a real change of size on its own
    // screen, for which an app lays out and draws everything in it. In its full size already it would only be moved, or
    // maximized with nothing changing inside, and an app that lost a part of its picture meanwhile would leave it lost (see
    // Redraw). One that is maximized is left so (measured: Windows 11 had maximized it there again); PutBack sees to one
    // maximized elsewhere. again: the desktop changed once more, and Windows may have moved windows with it; now not the
    // one in front, which the user may be moving, nor one that they have moved (see Held).
    internal const int Less = 8;
    public static void Home(Snap s, bool again = false) {
        IntPtr front = again ? GetForegroundWindow() : IntPtr.Zero;
        foreach (Win w in s.Wins)
            if (IsWindowVisible(w.H) && !IsIconic(w.H) && !IsZoomed(w.H) && ((w.H != front && !w.hands) || MonitorFromWindow(w.H, 0) == IntPtr.Zero)) Put(w, s.Left + w.X, s.Top + w.Y, Less);
    }
    // A window's visible part to left, top in its noted size, or that much less if the user could resize it too (0x40000 =
    // WS_THICKFRAME: not a slide show, a dialog). Asked even when it is there already: an earlier request that its app has
    // yet to come to may still take it out of sight (simulated: locked again at once, a dialog stayed there).
    static bool Put(Win w, int left, int top, int less) {
        RECT whole = new RECT(), seen = new RECT(); if ((GetWindowLong(w.H, -16) & 0x40000) == 0) less = 0;
        return Outline(w.H, ref whole, ref seen) && Move(w.H, left, top, w.W - less, w.Hgt - less, whole, seen);
    }
    // Its full size, once the desktop has settled: for one that is just that little smaller, or a bit more (a terminal takes
    // whole lines and columns only), wherever it is now. Any other size is the user's. Not so between screens of different
    // scaling: an app that follows it takes the size Windows suggests on the way, and its invisible border grows with it; so
    // there one near its noted corner gets its noted place and size, whatever size it has. One that is maximized may be that
    // little smaller too, and beside its place: Windows 11 maximized it before its app came to Home's request.
    // One that the user has moved meanwhile gets it where it is now, in each direction that they have not sized it in (exactly
    // Less smaller is not their doing): dragged within the first two seconds, a window lost Less at every unlock (found in
    // review). Not one that was maximized: as large as the screen it would not fit where they put it. last: only one that is
    // smaller by just what this program takes off, both ways (see Fill): any other size may be the user's. true when asked.
    internal static bool Grow(Win w, Snap s, bool last = false) {
        if (!Outline(w.H, ref w.whole, ref w.seen)) return false;
        int off, dw = w.W - (w.seen.r - w.seen.l), dh = w.Hgt - (w.seen.b - w.seen.t);
        if (w.hands && dw != Less && w.whole.r - w.whole.l != w.grip.r - w.grip.l) dw = 0;
        if (w.hands && dh != Less && w.whole.b - w.whole.t != w.grip.b - w.grip.t) dh = 0;
        bool max = IsZoomed(w.H), near = w.Near(s, out off) && !w.hands && !last, little = last ? dw == dh && (dw == Less || dw == Less / 2) : Math.Min(dw, dh) >= 0 && Math.Max(dw, dh) <= s.Px(8 * Less);
        if (w.hands ? !little || dw + dh == 0 || max || w.place.showCmd == 3
            : w.Sized ? !near || off == 0 : max ? !little || w.place.showCmd != 3 : !little && !near) return false;
        if (!(max || near ? Ask(w.H, s.Left + w.X, s.Top + w.Y, w.W, w.Hgt, w.whole, w.seen) : Size(w.H, w.whole, -dw, -dh))) return false;
        w.due = 1; return true;
    }
    // The window that the user is moving or sizing with the mouse right now (a thread in its move or size loop: 2 =
    // GUI_INMOVESIZE; 0 = the thread in front). A noted one stays where they leave it from then on: dragged elsewhere right
    // after an unlock, a window jumped back at the next change of the desktop, and one made smaller took its old size again
    // (found in review). Not one that they let go of just as it was when they took it (grip): its title bar was only pressed,
    // and a maximized window stayed un-maximized for that (found in review).
    [StructLayout(LayoutKind.Sequential)] struct GUITHREADINFO { public int cbSize; public uint flags; public IntPtr active, focus, capture, menuOwner, moveSize, caret; public RECT caretAt; }
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO g);
    static IntPtr Held(Snap s) {
        GUITHREADINFO g = new GUITHREADINFO(); g.cbSize = Marshal.SizeOf(typeof(GUITHREADINFO));
        IntPtr held = GetGUIThreadInfo(0, ref g) && (g.flags & 2) != 0 ? g.moveSize : IntPtr.Zero; RECT now;
        foreach (Win w in s.Wins) {
            if (w.hands == (w.H == held) || !GetWindowRect(w.H, out now)) continue;
            if (!w.hands) { w.hands = true; w.grip = now; } else if (now.Is(w.grip)) w.hands = false;
        }
        return held;
    }
    static bool Size(IntPtr h, RECT full, int lessWide, int lessTall) { return SetWindowPos(h, IntPtr.Zero, 0, 0, full.r - full.l - lessWide, full.b - full.t - lessTall, 0x4000 | 0x10 | 0x4 | 0x2); }
    // The same change of size for a window that has its full size already when the desktop has settled: a little smaller for
    // a moment, then as it was (Full), and drawn anew. In both directions: a bar along the top of a window changes with its
    // width only, one at its side with its height. For the noted windows that Windows 11 put back itself, and the maximized
    // windows on the other screens: these changed size with the desktop, a few times in a row (measured), just when what is
    // drawn may get lost (see Redraw). The other windows there kept their size: they only draw themselves again, as does a
    // maximized one that takes no other size (measured of one during a lock).
    struct Nudged { public IntPtr h; public bool max; public RECT r, room; }   // what it was, and what room its screen had
    static RECT Room(IntPtr h) { MONITORINFOEX mi; Info(MonitorFromWindow(h, 2), out mi); return mi.work; }   // all of its screen but the taskbar
    static void Nudge(IntPtr h, List<Nudged> full) {
        Nudged f = new Nudged(); f.h = h; f.max = IsZoomed(h); f.room = Room(h);
        if ((GetWindowLong(h, -16) & 0x40000) == 0 || !GetWindowRect(h, out f.r)) return;
        if (f.max) {
            int wide = f.room.l + f.room.r - f.r.l - f.r.r, tall = f.room.t + f.room.b - f.r.t - f.r.b;   // 0 when it is just in the middle of that room
            // far from it: Windows is still to fit it in there, once its app gets to it (beside a taskbar that came back late,
            // say); that is its change of size then, and the size it has now would undo it
            if (Math.Max(Math.Abs(wide), Math.Abs(tall)) > 2 * Less) return;
            if (wide == Less / 2 && tall == wide) { f.r.r += wide; f.r.b += tall; }   // still that little smaller from the last time (its app was slow, the PC locked again): it would stay so for good
        }
        full.Add(f); Size(h, f.r, Less / 2, Less / 2);
    }
    static List<Nudged> NudgeOthers(Snap but) {
        List<Nudged> full = new List<Nudged>(); StringBuilder text = new StringBuilder(256);
        EnumWindows((h, p) => { if (IsZoomed(h) && IsWindowVisible(h) && !IsIconic(h) && but.Find(h) == null && MonitorFromWindow(h, 0) != IntPtr.Zero && Content(h, text)) Nudge(h, full); return true; }, IntPtr.Zero);
        return full;
    }
    // Asked also of one that has not come to the first request yet: it does both then, in this order. A maximized one fills
    // its screen again, beside a taskbar that came there meanwhile. Any other gets its old place and size if it is still
    // within that: it may have taken whole lines and columns only (a terminal), or moved to stay at the screen's edge. One
    // elsewhere on a screen, or in the user's hands meanwhile, gets its size where it is, if it has not been sized since; the
    // one that they are moving right now once they let go of it (see Grow), as the move may go on with the size it began with.
    // again: in a later round, only a maximized one whose screen has other room by now (one that the user has sent to another
    // screen has not). Out of sight just when the taskbar came there, as its app was late, it is not fitted beside it by
    // Windows, and lay under it for good (simulated).
    static void Full(List<Nudged> full, Snap s, IntPtr held, bool again = false) {
        for (int i = 0; i < full.Count; i++) {
            // out of sight just now, as its app has only come to that request: the room it had, not that of the screen next to
            // there (simulated: it ended up on that one)
            Nudged f = full[i]; RECT now, r = f.r, room = MonitorFromWindow(f.h, 0) == IntPtr.Zero ? f.room : Room(f.h); Win w = s.Find(f.h);
            if (again && (!f.max || room.Is(f.room) || !room.Meets(f.room))) continue;
            // un-maximized or taken to another screen by the user meanwhile: nothing to wait for any more (see PutBack's rounds)
            if (w != null && s.OtherScale == 0 && ((f.max && !IsZoomed(f.h)) || (MonitorFromWindow(f.h, 0) != IntPtr.Zero && !On(f.h, s.Device)))) w.due = 0;
            if (IsZoomed(f.h) != f.max || !GetWindowRect(f.h, out now)) continue;
            if (w != null && f.h == held && !f.max) { w.done = false; continue; }
            if (f.max) { r.l += room.l - f.room.l; r.t += room.t - f.room.t; r.r += room.r - f.room.r; r.b += room.b - f.room.b; f.r = r; f.room = room; full[i] = f; }
            else if (((w != null && w.hands) || now.l < r.l || now.t < r.t || now.r > r.r || now.b > r.b) && MonitorFromWindow(f.h, 0) != IntPtr.Zero) {
                if (r.r - r.l - now.r + now.l == Less / 2 && r.b - r.t - now.b + now.t == Less / 2) { Size(f.h, r, 0, 0); Redraw(f.h); }
                if (w != null && s.OtherScale == 0) w.due = 0;
                continue;
            }
            // of one that is not noted, and still where it was, the size only (2 = place kept): locked again right after this, a slow
            // app came to it when the screens had moved, and took its window beside them (simulated, with three screens)
            SetWindowPos(f.h, IntPtr.Zero, r.l, r.t, r.r - r.l, r.b - r.t, 0x4000 | 0x10 | 0x4 | (w == null && now.l == r.l && now.t == r.t ? 0x2u : 0)); Redraw(f.h);
        }
    }

    // Has a window draw all of itself again: its frame and every window inside it, on a fresh background (1 =
    // RDW_INVALIDATE, 4 = RDW_ERASE, 0x80 = RDW_ALLCHILDREN, 0x400 = RDW_FRAME); without waiting for it.
    // Why: while the PC is locked, and for a moment after, what an app hands to the graphics card may never show, and
    // what it draws while its window is on no screen is lost. At just these moments the desktop changes, windows are
    // moved and resized, and apps lay out their interface again. Many draw only what they know to have changed, once (an
    // Office window is composed of a dozen such parts): what got lost stayed missing until something changed there. After
    // an unlock PowerPoint and other apps showed with parts of their interface missing (reported by a user).
    static void Redraw(IntPtr h) { RedrawWindow(h, IntPtr.Zero, IntPtr.Zero, 0x1 | 0x4 | 0x80 | 0x400); }
    // The same for a noted window that has had one of these moments, once it is on a screen: out there the request would be
    // used up, and what is drawn for it lost.
    internal static void Anew(Win w) { if (w.stale && MonitorFromWindow(w.H, 0) != IntPtr.Zero) { w.stale = false; Redraw(w.H); } }
    // After an unlock, every window that shows on any screen draws itself again whenever the screens have changed: every
    // app hears of that, and the maximized windows on the other screens change size with it a few times in a row
    // (measured). Half a second after the last change, and once more 3 s later: some apps drop the first request after they
    // could not be seen, and the graphics card may still refuse an app's picture for seconds after an unlock (Chrome's and
    // WPF's own source code allow for that). Changes count from the unlock until a minute after it. but: noted windows
    // that PutBack is seeing to; they get the second one only. Not the desktop and the taskbars, nor windows on another
    // virtual desktop (see Content): Chrome's have been reported to stay blank if asked while hidden.
    static int redraws; static long redrawAt, watched;   // how many times more, and when the next time is; until when changes count
    static void RedrawSoon() { redraws = 2; redrawAt = Stopwatch.GetTimestamp() + Half; }
    static void RedrawDue(Snap but) {
        if (redraws == 0 || Stopwatch.GetTimestamp() < redrawAt) return;
        bool all = --redraws == 0 || but == null; redrawAt = Stopwatch.GetTimestamp() + 6 * Half;
        StringBuilder text = new StringBuilder(256);
        EnumWindows((h, p) => { if (IsWindowVisible(h) && !IsIconic(h) && MonitorFromWindow(h, 0) != IntPtr.Zero && Content(h, text) && (all || but.Find(h) == null)) Redraw(h); return true; }, IntPtr.Zero);
    }

    // Waits until the kept screen is on the desktop again (at most 10 s: unplugged or switched off, it does not return, and
    // the helper's own retries take as long; one switched on meanwhile is asked for, see AskToGiveBack, and gets 5 s at
    // least) and the desktop has settled: at least 1.5 s, and then until nothing about the screens has changed for half a
    // second, nor the user moved one of the noted windows, at most 6 s. Its return is several changes in a row, each with new
    // screen handles (measured). The noted windows go home at once, and again with every change. left: the screen was off the
    // desktop, which a very short lock shows only here. false when the PC is locked again.
    static bool Settled(Snap s, ref bool left, out bool back) {
        back = false; bool first = true, homed = false; double ask = 2, most = 10;
        Stopwatch since = Stopwatch.StartNew(), same = Stopwatch.StartNew();   // since the screen is back, or not; since the last change
        for (;;) {
            if (Session.Locked()) return false;
            if (s.Find(Held(s)) != null) same.Restart();
            bool changed = Changed(), here = desk.Exists(m => m.Value.device == s.Device);
            left = left || !here || Common.Taken() != null;
            if (here != back) { back = here; homed = false; since.Restart(); ask = 2; most = 10; }
            if (changed || first) { same.Restart(); if (left) RedrawSoon(); if (left && back) { Home(s, homed); homed = true; } }
            first = false; watched = Stopwatch.GetTimestamp() + 120 * Half;
            if (left) { RedrawDue(s); if (back) foreach (Win w in s.Wins) Anew(w); }
            double t = since.Elapsed.TotalSeconds;
            if (!back && t >= ask) {
                string held = Common.Taken(); ask = t + 0.5;
                if (held != null && Session.Unlocked() && AskToGiveBack(held)) { ask = 99; most = Math.Max(10, t + 5); }   // once
            }
            if (back ? t >= 1.5 && (t >= 6 || same.Elapsed.TotalSeconds >= 0.5) : t >= most) return true;
            Session.Wait(back ? 50 : 10);
        }
    }

    // After the screen was held (a lock, or the setup's test), once the helper has put it back: every noted window goes
    // into its noted place at once (see Home). When the desktop has settled, it gets its full size there, or is maximized
    // again if it was; one that is not on that screen is put back as Windows itself recorded it when it was noted. Windows
    // 11 maximizes them again itself, on Windows 10 this does (measured: Windows 10 leaves windows where they are when a
    // screen returns, 19045). Not earlier: Windows 11 puts windows back meanwhile, and Windows gives the focus back to the
    // window that had it (measured: maximized at once, the window took the focus; 1.5 s after the screen's return not).
    // Each draws itself again when it arrives, and when it has done what it was asked (see Redraw).
    // When the screen does not return, a window still out of sight would be on no screen: put back the same way, Windows
    // moves it onto one (SetWindowPlacement does that for a place that is off every screen). A window Windows minimized
    // when its screen left (Windows 11 until the sign-out the setup asks for: found in review) comes back too; one
    // minimized after the unlock stays so, and one the user moves or sizes meanwhile stays where they leave it (see Held).
    // left: the screen was off the desktop. If it never was, only windows on no screen are seen to, which the lock before
    // left there: a window moved just before the lock jumped back to where it was noted (found in review). When the PC is
    // locked again before all is done, the next unlock does the rest (owed). Nothing at all when the screen was off the
    // desktop before that lock already and is not connected now, switched off for days maybe (away): nothing has changed then,
    // and every unlock would still have resized the maximized windows 10 s later (found in review).
    static bool owed, away;
    public static void PutBack(Snap s, bool left = true) {
        if (s.Device == null) return;
        string note = away && !owed ? Common.Taken() : null;
        if (note != null && Common.OffDesktop(note) == null) { kept = 7; watched = Stopwatch.GetTimestamp() + 120 * Half; return; }
        left |= owed;
        foreach (Win w in s.Wins) { w.minimized = IsIconic(w.H); w.done = w.home = w.hands = w.asked = false; w.due = 0; w.stale = left; }   // before the user can minimize anything
        bool back, go = Settled(s, ref left, out back); owed = left;
        if (!go) return;   // locked again meanwhile: that lock comes first
        if (!back) kept = 7;   // waited for long enough: WaitForLock asks for the screen from its first look on
        foreach (Win w in s.Wins) w.stale = left;
        List<Nudged> full = left ? NudgeOthers(s) : null, sized = null;   // the windows a little smaller for one round; and after it
        // last: the latest round in which a window was put back, got there or was maximized; calm: how many rounds in a row all
        // was as it should be, and how many that takes: a request to stack one that its app comes to late may undo the order
        int put = 0, waiting = 0, last = 0, calm = 0, enough = 1;
        for (int round = 0; ; round++) {   // every 250 ms, up to 10 s: while an app has yet to answer, or a window waits for its app to leave the front (see MayMaximize)
            waiting = 0; int before = put; bool ready = full == null; IntPtr held = Held(s);
            foreach (Win w in s.Wins) {
                if (w.done || !IsWindowVisible(w.H)) continue;   // done, or hidden by its app meanwhile: left so
                if (w.H == held) { ready = false; continue; }   // the user is moving it: once they let go of it
                bool iconic = IsIconic(w.H), max = w.place.showCmd == 3;
                if (iconic && !w.minimized) {   // minimized after the unlock (Win+D, say): so it stays, but un-minimized it returns to its noted place, not out of sight
                    PLACEMENT p = w.place; p.flags = 4 | (max ? 2 : 0); p.showCmd = 7;   // 2 = WPF_RESTORETOMAXIMIZED, 7 = SW_SHOWMINNOACTIVE
                    if (left && p.length != 0 && SetWindowPlacement(w.H, ref p)) put++;
                    w.done = true; continue;
                }
                IntPtr on = MonitorFromWindow(w.H, 0); if (on == IntPtr.Zero) w.hands = false;   // 0 = none when it is on no screen
                bool here = !iconic && back && On(w.H, s.Device);
                bool ask = !left ? !iconic && on == IntPtr.Zero : iconic || (back ? !here || (max && !IsZoomed(w.H)) : on == IntPtr.Zero);
                if (!ask || w.hands || (w.home && !here && !iconic && on != IntPtr.Zero)) {   // as it was already, or the user's, or waited in its place until the user moved it away
                    if (left && (here || w.hands) && !Grow(w, s) && here && round == 0) { Nudge(w.H, full); if (!w.hands && (w.Sized || IsZoomed(w.H))) w.due = 1; w.hands = false; }
                    w.done = true; continue;
                }
                if (here && !w.home) last = round;
                w.home = here;
                // not there yet, but on its way (see Home): its place again, in full size now, and without coming to the top.
                // Refused, it stays where it is: waited for all the same, it kept the next note 10 s late (found in review)
                if (!here && back && !max && !iconic && !IsZoomed(w.H)) { w.done = true; if (Put(w, s.Left + w.X, s.Top + w.Y, 0)) { w.due = 1; w.stale = true; put++; last = round; } }
                // Windows 11 had maximized it there again before its app came to the request out of sight, and so it is still: just
                // back. Un-maximized for that, it could not be maximized again while its app is in front (simulated)
                else if (on == IntPtr.Zero && back && max && IsZoomed(w.H) && Grow(w, s)) { w.done = w.stale = true; put++; last = round; }
                // in its place: its corner is. On that screen it may also be where it waited during the lock, as the screens are
                // arranged now, when its app has not come to Home's request yet: maximized from there it ended beside it (simulated)
                else if (Restore(w, here && Outline(w.H, ref w.whole, ref w.seen) && w.Off(s) <= s.Px(2 * Less), back)) { w.done = w.stale = true; put++; last = round; }
                else if (max && !MayMaximize(w.H)) {
                    waiting++; if (here && round == 0) Grow(w, s);   // its full size at least: it may stay so
                    // its app is only getting to what it was asked before, which may bring it to the top (simulated)
                    RECT now; if (here && GetWindowRect(w.H, out now) && !now.Is(w.been)) { w.been = now; last = round; }
                }
            }
            foreach (Win w in s.Wins) {   // not done before all are there: the next note is of these windows
                bool due = w.due != 0; if (full != null || Arrived(w, back ? s : null)) { if (due && w.due == 0) last = round; continue; }
                ready = false; if (w.due == 1 && back && s.OtherScale != 0) Grow(w, s);   // it came from a screen of another scaling (see there)
            }
            bool late = round - last >= 8;   // 2 s after that the stacking is the user's
            if (left && back && !late && !Restack(Order(s), put > before)) { ready = false; enough = 3; }
            calm = ready ? calm + 1 : 0;
            if ((waiting == 0 && calm >= enough) || round == 40) { owed = false; break; }   // an app that has not answered by then is left as it is
            long next = Stopwatch.GetTimestamp() + Half / 2;
            while (go && Stopwatch.GetTimestamp() < next) {
                // often: what a window was when the user took it is what counts; and what the user does with one that has got
                // there is not to be waited for: un-maximized, snapped or sent to another screen by keyboard just then, it kept
                // this going for 10 s, and at a lock meanwhile it showed where it had been noted before (found in review). Not
                // with screens of different scaling: there one may only seem to be there, before its app has come to all it was
                // asked, and need Grow once more after that (simulated)
                go = SleepWhile(() => !Session.Locked(), 50); Held(s);
                if (s.OtherScale == 0) foreach (Win w in s.Wins) if (w.due != 0 && (full == null || !full.Exists(f => f.h == w.H)) && Arrived(w, back ? s : null)) last = round;
            }
            if (full != null) { Full(full, s, Held(s)); sized = full; full = null; }   // also when locked again
            if (!go) break;
            if (sized != null) Full(sized, s, IntPtr.Zero, true);
            RedrawDue(s);
        }
        if (go && left && back) foreach (Win w in s.Wins) Fill(w, s);
        // they stay on the other screens, unless Windows 11 moves them back when this one returns: every lock from then on
        // arranged them there anew, until it was back (found in review)
        if (!back && !owed) s.Wins.Clear();
        if (put > 0) Agent.Log(back ? "put " + put + " window(s) back on " + s.Device : s.Device + " did not return: " + put + " of its window(s) moved onto another screen");
        if (waiting > 0) Agent.Log(waiting + " window(s) on " + s.Device + " left un-maximized, in their place: maximizing them would have taken the keyboard focus from their own app, which was in front");
    }
    // The last request to each one, when all is calm. Its full size, if it is Less smaller after all: the screen left once
    // more just after its return, and Windows 11 put it back as it was then, which was late (simulated). To one that is
    // maximized again: the outline it had when noted, and once more its un-maximized place. Both are as they should be already,
    // unless Windows 11 had maximized it before its app came to what this program had asked, Restore's request among it:
    // maximized as it was, it took the smaller place that belongs to that and left a strip of the screen free, or it was as
    // large as the screen once it was un-maximized (simulated). Only on its screen with the same room as then, and only one
    // that is that little smaller at most, or with screens of different scaling that little beside it too: not one that the
    // user has made full screen meanwhile. An outline that was not just in the middle of that room is none to go back to: it
    // was noted while a request was under way (locked again at once).
    static void Fill(Win w, Snap s) {
        MONITORINFOEX mi; RECT now, f = w.full;
        if (w.hands || !IsWindowVisible(w.H) || IsIconic(w.H) || !Info(MonitorFromWindow(w.H, 0), out mi) || mi.device != s.Device) return;
        if (w.place.showCmd != 3) { Grow(w, s, true); return; }
        if (!IsZoomed(w.H)) return;
        if (mi.work.Is(s.Room) && f.l + f.r == s.Room.l + s.Room.r && f.t + f.b == s.Room.t + s.Room.b && GetWindowRect(w.H, out now) && !now.Is(mi.mon)
            && Math.Min(Math.Min(now.l - f.l, now.t - f.t), Math.Min(f.r - now.r, f.b - now.b)) >= (s.OtherScale == 0 ? 0 : -s.Px(2 * Less))
            && Math.Max(Math.Max(now.l - f.l, now.t - f.t), Math.Max(f.r - now.r, f.b - now.b)) <= s.Px(8 * Less))
            SetWindowPos(w.H, IntPtr.Zero, f.l, f.t, f.r - f.l, f.b - f.t, 0x4000 | 0x4 | 0x10);
        Record(w);
    }
    // Has a window done what PutBack asked of it? Then it draws itself again. Seen from outside, not asked: an app that does
    // not answer holds nothing up. s: with the screen it is to be on (it may have its size, or be maximized, on another one
    // still); null when that did not return.
    static bool Arrived(Win w, Snap s) {
        if (w.due != 0 && !w.hands && IsWindowVisible(w.H) && !IsIconic(w.H)) {   // else closed, hidden, minimized, or moved by the user meanwhile
            int off; bool max = IsZoomed(w.H), was = w.place.showCmd == 3; if (s != null && !On(w.H, s.Device)) return false;
            // one that the user has maximized meanwhile is there, whatever its size; un-maximized later it is as large as noted
            if (w.due == 3 ? !max : (was || !max) && Outline(w.H, ref w.whole, ref w.seen) && (!w.Sized || (s != null && w.Near(s, out off) && off > 0))) return false;
            if (max) Record(w);   // by this program, or by Windows 11, or by the user
        }
        w.due = 0; if (w.done) Anew(w); return true;
    }
    // Maximizing a window brings it to the top (measured: a small window on a maximized browser was behind it then; Windows
    // 11 maximizes them too), whenever its app gets to it, so the noted windows are stacked as they were again, and looked
    // at until that holds. The noted windows that show, in that order: always-on-top ones (WS_EX_TOPMOST, 8) before the
    // others, as Windows keeps them, and of each the one in front first: the user may have clicked it meanwhile. Before it
    // the dialogs that belong to it, and right after it the rest of its app's group (4 = GW_OWNER): Windows keeps a dialog
    // above the window it belongs to, so that another order could never be had (found in review: asked for all the same,
    // the window with the focus ended up behind another app's).
    [DllImport("user32.dll")] internal static extern IntPtr GetWindow(IntPtr h, uint cmd);
    static bool OnTop(IntPtr h) { return (GetWindowLong(h, -20) & 8) != 0; }
    static bool Of(IntPtr h, IntPtr main) { while (h != IntPtr.Zero && h != main) h = GetWindow(h, 4); return h != IntPtr.Zero; }   // it is that window, or belongs to it
    static List<Win> Order(Snap s) {
        IntPtr front = GetForegroundWindow(), root = front; for (IntPtr h = front; h != IntPtr.Zero; h = GetWindow(h, 4)) root = h;
        List<Win> show = s.Wins.FindAll(w => IsWindowVisible(w.H) && !IsIconic(w.H)), order = new List<Win>();
        foreach (bool top in new[] { true, false })
            for (int i = 0; i < 3; i++) order.AddRange(show.FindAll(w => OnTop(w.H) == top && (Of(w.H, front) ? 0 : Of(w.H, root) ? 1 : 2) == i));
        return order;
    }
    // Each one that is not below the one before it is asked right below that, all of them with all; without moving, sizing
    // or activating any (0x4000 = without waiting, 0x200 = not its owner with it, 0x10 = no focus, 2 + 1 = place and size
    // kept). Never an ordinary window right below an always-on-top one: above the others, the taskbar among them, it would
    // become one itself (Windows' rule); it is below them all anyway. One that has moved since it was asked, but to a wrong
    // place, was put below one that is not in its own place yet (its app may be busy for seconds after an unlock): it goes
    // below the last one that is, so that the other comes between them whenever it does. A dialog cannot go below the window
    // it belongs to: that one goes first. true when all are in place.
    internal static bool Restack(List<Win> order, bool all) {
        int n = 0, found = 0, at = 0; bool right = true; IntPtr last = IntPtr.Zero;
        EnumWindows((h, p) => {   // top-most first, whatever they are
            Win w = order.Find(o => o.H == h); n++;
            if (w != null) { w.z = n; w.over = last; found++; }
            last = h; return found < order.Count;
        }, IntPtr.Zero);
        Win up = null, prev = null;   // the last one in place, and the one before this one
        foreach (Win w in order) {
            if (prev == null || (w.z > at && !all)) { up = prev = w; at = w.z; w.asked = false; continue; }
            Lower(w, w.asked && w.over != w.was && !all ? up : prev, order);
            w.asked = true; w.was = w.over; prev = w; right = false;
        }
        return right;
    }
    static void Lower(Win w, Win under, List<Win> order) {
        IntPtr main = GetWindow(w.H, 4); Win m = main == IntPtr.Zero ? null : order.Find(o => o.H == main);
        if (m != null && m != under && m.z < under.z) Lower(m, under, order);
        if (!OnTop(under.H) || OnTop(w.H)) SetWindowPos(w.H, under.H, 0, 0, 0, 0, 0x4000 | 0x200 | 0x10 | 0x2 | 0x1);
    }
    internal static void Place(Win w) { w.place.length = Marshal.SizeOf(typeof(PLACEMENT)); if (!GetWindowPlacement(w.H, ref w.place)) w.place.length = 0; }

    // Windows this program asked out of sight and could not put back because it ended meanwhile: visible, not minimized,
    // on no screen, their visible part exactly where Beside puts them (100 px right of all screens, once the kept one is
    // back), and only there: a window an app keeps off the screens itself is left alone. Asked onto a screen when the
    // program starts (SetWindowPlacement moves a window whose place is off every screen onto one). Returns how many.
    public static int Rescue() {
        int at = GetSystemMetrics(76) + GetSystemMetrics(78) + 100, n = 0;
        EnumWindows((h, p) => {
            RECT whole = new RECT(), seen = new RECT(); PLACEMENT pl = new PLACEMENT(); pl.length = Marshal.SizeOf(typeof(PLACEMENT));
            if (IsWindowVisible(h) && !IsIconic(h) && MonitorFromWindow(h, 0) == IntPtr.Zero && Outline(h, ref whole, ref seen) && seen.l == at && GetWindowPlacement(h, ref pl)) {
                pl.flags = 4; pl.showCmd = 4;   // without waiting, not activated
                if (SetWindowPlacement(h, ref pl)) n++;
            }
            return true;
        }, IntPtr.Zero);
        if (n > 0) RedrawSoon();   // what they drew out there is lost
        return n;
    }

    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("advapi32.dll")] static extern int RegQueryInfoKey(SafeRegistryHandle key, IntPtr c, IntPtr cl, IntPtr r, IntPtr sk, IntPtr skl, IntPtr cll, IntPtr v, IntPtr vnl, IntPtr vl, IntPtr sd, out long lastWrite);
    // Chrome and Edge take their setting "keep drawing while the PC is locked" (policy WindowOcclusionEnabled = 0, made
    // by the setup) only when they start. Measured on Windows 10: set while Chrome ran, Chrome froze at the next lock, its
    // page dark (3 pictures in a minute; a user saw it as a black graph); restarted, it drew on. Said once per lock for
    // such a browser on the kept screen, after the lock, as a hint: one that started while an earlier setup's setting was in place
    // draws fine although the setting was written again since (measured), and from outside the two look the same.
    public static void BrowserHint(Snap s) {
        string[][] browsers = { new[] { "chrome", @"SOFTWARE\Policies\Google\Chrome", "Chrome", "chrome://restart" }, new[] { "msedge", @"SOFTWARE\Policies\Microsoft\Edge", "Edge", "edge://restart" } };
        DateTime[] set = new DateTime[browsers.Length]; bool any = false;
        for (int i = 0; i < browsers.Length; i++) any |= (set[i] = PolicySince(browsers[i][1])) != DateTime.MinValue;
        if (!any) return;
        List<uint> seen = new List<uint>();
        foreach (Win w in s.Wins) {
            uint pid; GetWindowThreadProcessId(w.H, out pid);
            if (pid == 0 || seen.Contains(pid)) continue;   // each process once: .NET lists all processes to name one
            seen.Add(pid);
            try {
                using (Process p = Process.GetProcessById((int)pid)) {
                    string name = p.ProcessName;
                    for (int i = 0; i < browsers.Length; i++)
                        if (set[i] != DateTime.MinValue && string.Equals(name, browsers[i][0], StringComparison.OrdinalIgnoreCase) && p.StartTime < set[i]) {
                            Agent.Log(browsers[i][2] + " has been running since " + p.StartTime.ToString("G") + ", longer than its setting to keep drawing while the PC is locked (made " + set[i].ToString("G") + "): if its page was dark or frozen during the lock, restart it once (" + browsers[i][3] + " in its address bar)");
                            set[i] = DateTime.MinValue;   // said once
                        }
                }
            } catch (Exception) { }   // closed meanwhile, or a process this program may not ask about
        }
    }
    // When the browser's policy WindowOcclusionEnabled = 0 was last written (its key's time); MinValue if it is not set.
    static DateTime PolicySince(string key) {
        using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        using (RegistryKey k = hklm.OpenSubKey(key)) {
            long t;
            if (k == null || !Equals(k.GetValue("WindowOcclusionEnabled"), 0)
                || RegQueryInfoKey(k.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out t) != 0) return DateTime.MinValue;
            return DateTime.FromFileTime(t);
        }
    }
    // Into its noted place without the focus (4 = SW_SHOWNOACTIVATE), then maximized there if it was (3). In two steps:
    // a window that Windows left maximized on another screen takes no new place in one (measured on Windows 10). A window
    // that is in its place already (here) is maximized where it is instead: it does not show its smaller size on the way
    // (measured: it did, for a quarter of a second). Not maximized while MayMaximize says no: false then, the window waiting
    // in its place (here) or put there un-maximized. The flag 4 = WPF_ASYNCWINDOWPLACEMENT: asked without waiting, so a
    // window that does not answer cannot hold this program up. For one that is maximized elsewhere that only sets where it
    // goes when it is un-maximized; so it is asked to go there as well (back: its screen is there). Else an app that comes
    // to all this late, and to the request out of sight in between, had it maximized on another screen (simulated).
    internal static bool Restore(Win w, bool here, bool back = false) {
        if (w.place.length == 0) return false;
        bool max = w.place.showCmd == 3, may = !max || MayMaximize(w.H);
        PLACEMENT p = w.place, now = new PLACEMENT(); p.flags = 4; now.length = p.length;
        if (here && max) {
            if (!may || !GetWindowPlacement(w.H, ref now)) return false;
            now.flags = 4; now.showCmd = 3; if (!SetWindowPlacement(w.H, ref now)) return false;   // not waited for when Windows refuses (see Move)
            w.due = 3; return true;
        }
        p.showCmd = 4;
        if (w.due == 0) {   // once: an app that is busy would do it that many times
            if (!SetWindowPlacement(w.H, ref p)) return false;
            RECT n = p.normal; w.due = 1; if (back && IsZoomed(w.H)) SetWindowPos(w.H, IntPtr.Zero, n.l, n.t, n.r - n.l, n.b - n.t, 0x4000 | 0x10 | 0x4);
        }
        if (!max || !may) return !max;
        p.showCmd = 3; w.due = 3;
        return SetWindowPlacement(w.H, ref p);
    }
    // One that is maximized again gets its noted un-maximized place, which it keeps for later (5 = SW_SHOW, which does nothing
    // to a window that shows already; 8 = SW_SHOWNA would bring it to the top, over a small window that belongs in front of
    // it: found in review, in Wine's tests of what Windows does). Only then: while the maximizing is still to be done,
    // Windows would ask for that smaller size too, which its app would then take maximized.
    internal static void Record(Win w) { PLACEMENT p = w.place; p.flags = 4; p.showCmd = 5; SetWindowPlacement(w.H, ref p); }
    // Maximizing activates a window (SW_SHOWMAXIMIZED). Windows lets that through, and the keyboard focus with it, when the
    // window in front belongs to the same thread (an app with windows on both screens, in front at the unlock: found in
    // review), or when no window is in front; else the focus stays where it is (measured: maximized 1.5 s after the
    // unlock, the window did not take it). One that has the focus already may be maximized.
    static bool MayMaximize(IntPtr h) {
        IntPtr fg = GetForegroundWindow(); uint pid;
        return fg == h || (fg != IntPtr.Zero && GetWindowThreadProcessId(fg, out pid) != GetWindowThreadProcessId(h, out pid));
    }

    static Frame scratch;
    // Draw a window's visible part into its place in dst: pixel for pixel when the sizes match, else fitted into its place,
    // keeping its proportions. false when the window has no picture.
    // 2 = PW_RENDERFULLCONTENT: the picture comes from the window compositor, so GPU-drawn apps (Chrome) work and the
    // window may be covered by others. Measured: it keeps delivering fresh pictures while locked. Measured too: it
    // always draws the whole window at the top-left corner of the bitmap, ignoring the DC's origin and clipping. Hence
    // the detour through a bitmap of its own (scratch), from which the visible part is copied into place. Not for the
    // first window drawn (first: the bottom-most) when it needs no fitting and its invisible borders fit into the
    // picture's margin: it is drawn straight into its place (Frame.View) and its borders are blackened where they fell
    // into the picture, on black, as nothing is below it. That saves a copy of it per picture, and a scratch as large as
    // the screen when it is a maximized window (8 MB at 1920x1080).
    // clear: the picture still has to be black wherever no window is (no window covers all of it). The first window does
    // that: all around its visible part when it went straight in, which blackens its borders too and saves a pass over the
    // whole picture (a maximized window leaves only the taskbar's band), else the whole picture before it is drawn. Without
    // clear, the rest of the picture stays as it is: only its borders are blackened again.
    static bool Blit(Win win, Frame dst, bool first, ref bool clear) {
        int x = win.bx, y = win.by, w = win.bw, h = win.bh;
        RECT whole = win.whole, seen = win.seen;
        int ww = whole.r - whole.l, wh = whole.b - whole.t, fx = seen.l - whole.l, fy = seen.t - whole.t, fw = seen.r - seen.l, fh = seen.b - seen.t;
        bool exact = fw == w && fh == h;
        if (first && exact && x - fx + ww <= dst.W + dst.Margin && y - fy + wh <= dst.H + dst.Margin) {
            IntPtr dc = dst.View(x - fx, y - fy, wh);
            if (dc != IntPtr.Zero && PrintWindow(win.H, dc, 2)) {
                int l = clear ? 0 : x - fx, t = clear ? 0 : y - fy, r = clear ? dst.W : l + ww, b = clear ? dst.H : t + wh;
                dst.Black(l, t, r - l, y - t); dst.Black(l, y + h, r - l, b - y - h); dst.Black(l, y, x - l, h); dst.Black(x + w, y, r - x - w, h);   // above, below, left and right of the visible part
                clear = false; return true;
            }
        }
        if (clear) { dst.Clear(); clear = false; }
        if (scratch == null || scratch.W < ww || scratch.H < wh) {   // kept between pictures, grown when a bigger window comes along
            int nw = Math.Max(ww, scratch == null ? 0 : scratch.W), nh = Math.Max(wh, scratch == null ? 0 : scratch.H);
            Frame old = scratch; scratch = null; if (old != null) old.Dispose();   // never left pointing at a freed bitmap, should the new one fail
            scratch = new Frame(nw, nh);
        }
        if (!PrintWindow(win.H, scratch.Dc, 2)) return false;
        if (exact) return BitBlt(dst.Dc, x, y, w, h, scratch.Dc, fx, fy, 0x00CC0020);   // SRCCOPY
        win.Drawn(out x, out y, out w, out h);
        SetStretchBltMode(dst.Dc, 4); SetBrushOrgEx(dst.Dc, 0, 0, IntPtr.Zero);   // 4 = HALFTONE: averages pixels when shrinking
        return StretchBlt(dst.Dc, x, y, w, h, scratch.Dc, fx, fy, fw, fh, 0x00CC0020);
    }

    // Redraw the noted screen: every window's live picture at the place it had, stacked as it was. Returns how many are in
    // the picture. Windows moved these windows to another screen when this one left the desktop; they are drawn where they
    // were. Each window is looked at once per picture. A window completely behind others is not captured at all (on the
    // screen it was hidden too), and a window drawn over the whole picture leaves nothing below it to draw or to clear.
    // hide: the sign-in screen is up (see Arrange).
    // all: every window is drawn. Without it (Show.Run asks for all about once a second) only those are drawn that still
    // change, and what lies over one of them; the others are in the picture already. So a still window costs little beside one
    // that changes all the time. One still changes until it looked the same at 12 pictures in a row, about 3 s: looked at once
    // a second only, a lamp that blinks once a second looked as if it never did, and stood still for up to two minutes
    // (simulated, found in review). When a window comes, goes or changes its size, all are drawn.
    // go is asked before each window; -1 once it says no: the picture is not finished then.
    public static int CaptureWindows(Snap s, Frame dst, bool hide = false, bool all = true, Func<bool> go = null) {
        double k = Math.Min((double)dst.W / s.W, (double)dst.H / s.H);   // one factor for both directions: nothing gets stretched
        double ox = (dst.W - s.W * k) / 2, oy = (dst.H - s.H * k) / 2;
        int full = -1;   // the top-most window drawn over the whole picture, if there is one
        for (int i = 0; i < s.Wins.Count; i++) {   // top-most first: how every window is right now
            Win w = s.Wins[i]; bool was = w.live; int sw = w.seen.r - w.seen.l, sh = w.seen.b - w.seen.t;
            w.bx = (int)Math.Round(ox + w.X * k); w.by = (int)Math.Round(oy + w.Y * k); w.bw = (int)Math.Round(w.W * k); w.bh = (int)Math.Round(w.Hgt * k);
            // not drawn: a window closed, minimized or hidden by its app meanwhile (a hidden one could cover those below it)
            w.live = w.bw > 0 && w.bh > 0 && IsWindowVisible(w.H) && !IsIconic(w.H) && Outline(w.H, ref w.whole, ref w.seen);
            w.fresh = false;
            if (w.live != was || (w.live && (w.seen.r - w.seen.l != sw || w.seen.b - w.seen.t != sh))) all = true;
            if (!w.live) continue;
            Arrange(w, s, hide);
            if (full < 0 && w.Exact && w.bx <= 0 && w.by <= 0 && w.bx + w.bw >= dst.W && w.by + w.bh >= dst.H) full = i;
        }
        if (all) foreach (Win w in s.Wins) w.shown = false;
        int drawn = 0, top = dst.H, bottom = 0; bool first = true, clear = all && full < 0;   // see Blit
        for (int i = full >= 0 ? full : s.Wins.Count - 1; i >= 0; i--) {   // bottom-most first
            Win w = s.Wins[i];
            if (!w.live || Under(s, 0, i, w.bx, w.by, w.bx + w.bw, w.by + w.bh)) continue;
            bool changes = all || w.same < 12, draw = all || (w.shown && changes);
            for (int j = i + 1; !draw && w.shown && j < s.Wins.Count; j++) draw = s.Wins[j].fresh && s.Wins[j].Meets(w.bx, w.by, w.bx + w.bw, w.by + w.bh);
            if (draw) {
                if (go != null && !go()) return -1;
                w.shown = Blit(w, dst, first && (all || !Spills(s, w)), ref clear);
                if (!w.shown && !all) return CaptureWindows(s, dst, hide, true, go);   // no picture of it this time: all of them, without it
                w.fresh = true; top = Math.Min(top, w.by); bottom = Math.Max(bottom, w.by + w.bh);
                if (changes && s.Wins.Count > 1) {   // looked at before anything is drawn over it, and only where it is drawn: beside it is what lies over it, from the picture before
                    int x, y, wide, tall; w.Drawn(out x, out y, out wide, out tall);
                    ulong look = dst.Look(x, y, wide, tall);
                    if (look != w.look) { w.look = look; w.same = 0; } else w.same++;
                }
            }
            first = false;
            if (w.shown) drawn++;
        }
        if (clear) dst.Clear();   // no window was there to draw
        GdiFlush();
        if (!all) dst.Only(top, bottom);
        return drawn;
    }
    // Nothing of this part of window i shows below the windows j to i - 1: what one of them leaves of it, up to four parts,
    // is below the next ones. Only windows drawn pixel for pixel count: one that is fitted leaves some of its place free.
    static bool Under(Snap s, int j, int i, int l, int t, int r, int b) {
        if (l >= r || t >= b) return true;
        for (; j < i; j++) {
            Win o = s.Wins[j]; if (!o.live || !o.Exact || !o.Meets(l, t, r, b)) continue;
            int x0 = Math.Max(l, o.bx), y0 = Math.Max(t, o.by), x1 = Math.Min(r, o.bx + o.bw), y1 = Math.Min(b, o.by + o.bh);
            return Under(s, j + 1, i, l, t, r, y0) && Under(s, j + 1, i, l, y1, r, b) && Under(s, j + 1, i, l, y0, x0, y1) && Under(s, j + 1, i, x1, y0, r, y1);
        }
        return false;
    }
    // Drawn straight into its place, the window would blacken a neighbour with its invisible borders, one that does not lie
    // over it and so would not be drawn after it.
    static bool Spills(Snap s, Win w) {
        int l = w.bx - (w.seen.l - w.whole.l), t = w.by - (w.seen.t - w.whole.t), r = l + w.whole.r - w.whole.l, b = t + w.whole.b - w.whole.t;
        foreach (Win o in s.Wins) if (o != w && o.shown && o.Meets(l, t, r, b) && !o.Meets(w.bx, w.by, w.bx + w.bw, w.by + w.bh)) return true;
        return false;
    }

    public static void Notice(Frame b, string text) {
        using (Graphics g = Graphics.FromImage(b.Gdi))
        using (Font f = new Font("Segoe UI", b.H / 28f, GraphicsUnit.Pixel))
        using (Brush w = new SolidBrush(Color.FromArgb(200, 200, 200))) {
            g.Clear(Color.FromArgb(16, 24, 40));
            g.DrawString(text + "\n" + DateTime.Now.ToString("HH:mm:ss"), f, w, 40, 40);
        }
        b.Only(0, b.H);
    }

    static Snap noted, latest;
    // Sleeps while the PC is unlocked, noting every 0.7 s what is on the last screen, and returns the note at once when
    // the PC gets locked: the note from one round earlier, because the newest one may already contain the lock screen.
    // Nothing is noted while the helper holds a screen off the desktop (the "last" screen would be the wrong one).
    // With mayCheck it also returns, as a note with Check set, when the setup asks for its test (see Agent.Check).
    // A screen saver that locks the PC when it ends covers the kept screen too, and Windows hands no screen to this
    // program while it is up (measured: refused for as long as it ran, at once when the PC was locked). Past its grace
    // period (see Session.Saver) only the password leads back to the desktop: the PC is locked then, as it would be at
    // the screen saver's end, and the kept screen shows its windows. Once per screen saver; not with a single screen.
    [DllImport("user32.dll")] static extern bool LockWorkStation();
    static int kept;   // how many looks in a row the helper has held the screen although the PC is unlocked
    public static Snap WaitForLock(bool mayCheck) {
        GC.Collect(); EmptyWorkingSet(GetCurrentProcess());   // this wait lasts hours: hand back the memory the last lock used
        int rounds = 0; bool saverLocked = away = false;
        while (!Session.Locked()) {
            RedrawDue(null);
            string held = Common.Taken(); away = held != null;
            if (held == null) { kept = 0; noted = latest; latest = Snapshot(latest); }
            else if (mayCheck && Common.Note("Check") != null) {   // with the windows noted before the test took the screen, for PutBack
                away = false; return (noted ?? latest ?? new Snap()).ForCheck();
            }
            else if (++kept >= 8 && Session.Unlocked() && AskToGiveBack(held)) kept = -7;   // asked: allow 10 s before asking again
            if (!Session.Saver()) saverLocked = false;
            else if (!saverLocked && held == null && latest != null) {
                saverLocked = true;
                Agent.Log("a screen saver that locks the PC when it ends has been up for its grace period: " + (LockWorkStation() ? "locked the PC now, so that " + latest.Device + " shows its windows" : "Windows refused to lock the PC now"));
            }
            // Each note leaves a few kilobytes behind, and .NET by itself collects them only after megabytes (half the
            // processor's cache): collected here, about once a minute, the program does not grow while it waits (simulated:
            // 20 MB in an hour, now under 1).
            if (++rounds % 100 == 0) GC.Collect(0);
            Session.Wait(700);
        }
        return noted ?? latest ?? new Snap();
    }

    // The PC is unlocked and the helper still holds the screen: it was unplugged or switched off at the moment of
    // unlocking, so it could not be put back, and Windows remembers "off the desktop" for it (measured: it would stay
    // unused until the next unlock). Once it is connected again, ask Windows to run the give-back task. true when asked.
    static bool AskToGiveBack(string held) {
        try { return Common.OffDesktopYet(held) == true && Agent.RunTask("LockMonitor-Give"); }
        catch (Exception) { return false; }   // a note this program cannot read: the next unlock puts the screen back
    }
    // The newest note may have been made while the lock was already starting: go on from the one known to be good.
    // And do not sit on a screen-sized bitmap until the next lock.
    public static void LockEnded() { latest = noted; if (scratch != null) { scratch.Dispose(); scratch = null; } }
    internal static bool Scratched { get { return scratch != null; } }   // for the self-test

    // Sleeps ms, but returns false as soon as go says stop: at an unlock the screen must go back without delay (an
    // unlock, a sleep or a wake-up end the wait at once; go is looked at every 250 ms besides).
    public static bool SleepWhile(Func<bool> go, int ms) {
        long end = Stopwatch.GetTimestamp() + ms * Stopwatch.Frequency / 1000;
        for (;;) {
            if (!go()) return false;
            long left = (end - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency;
            if (left <= 0) return true;
            Session.Wait((int)Math.Min(250, left));
        }
    }
}

// D3D11 on the adapter that owns the screen. COM is called through raw vtable slots (no SDK needed to build this);
// the self-test exercises every slot used.
public class Gfx : IDisposable {
    [StructLayout(LayoutKind.Sequential)] struct TexDesc { public uint W, H, Mips, ArraySize, Format, SampCount, SampQuality, Usage, Bind, Cpu, Misc; }
    [StructLayout(LayoutKind.Sequential)] struct Mapped { public IntPtr Data; public uint RowPitch, DepthPitch; }
    [StructLayout(LayoutKind.Sequential)] struct QDesc { public uint Query, Misc; }
    [StructLayout(LayoutKind.Sequential)] struct Box { public uint Left, Top, Front, Right, Bottom, Back; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct AdapterDesc { [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Name; public uint Vendor, Device, SubSys, Rev; public IntPtr Vram, SysRam, SharedRam; public long Luid; }

    delegate int FnQI(IntPtr self, ref Guid iid, out IntPtr obj);
    delegate uint FnRel(IntPtr self);
    delegate int FnByLuid(IntPtr self, long luid, ref Guid iid, out IntPtr adapter);
    delegate int FnDesc(IntPtr self, out AdapterDesc d);
    delegate int FnOpen1(IntPtr self, IntPtr h, ref Guid iid, out IntPtr res);
    delegate int FnTex(IntPtr self, ref TexDesc d, IntPtr init, out IntPtr tex);
    delegate int FnQuery(IntPtr self, ref QDesc d, out IntPtr q);
    delegate int FnShare(IntPtr self, IntPtr attrs, uint access, IntPtr name, out IntPtr h);
    delegate void FnUpdate(IntPtr self, IntPtr res, uint sub, ref Box box, IntPtr data, uint rowPitch, uint depthPitch);
    delegate void FnCopy(IntPtr self, IntPtr dst, IntPtr src);
    delegate int FnMap(IntPtr self, IntPtr res, uint sub, uint type, uint flags, out Mapped m);
    delegate void FnUnmap(IntPtr self, IntPtr res, uint sub);
    delegate void FnEnd(IntPtr self, IntPtr asyncObj);
    delegate int FnData(IntPtr self, IntPtr asyncObj, out int data, uint size, uint flags);
    delegate void FnTexDesc(IntPtr self, out TexDesc d);

    [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);
    [DllImport("d3d11.dll")] static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags, IntPtr levels, uint nLevels, uint sdk, out IntPtr dev, out int level, out IntPtr ctx);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    static T Slot<T>(IntPtr obj, int slot) where T : class {
        IntPtr fn = Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * IntPtr.Size);
        return (T)(object)Marshal.GetDelegateForFunctionPointer(fn, typeof(T));
    }
    static void Check(int hr, string what) { if (hr < 0) throw new COMException(what + " failed, HRESULT 0x" + hr.ToString("X8"), hr); }
    static void Release(IntPtr p) { if (p != IntPtr.Zero) Slot<FnRel>(p, 2)(p); }
    public static void Free(IntPtr comObject) { Release(comObject); }   // for the textures OpenSurface hands out

    public string AdapterName;
    IntPtr dev, dev1, ctx, query;
    FnOpen1 open1; FnTex createTex; FnUpdate update; FnCopy copy; FnMap map; FnUnmap unmap; FnEnd end; FnData getData;

    public Gfx(uint luidLow, int luidHigh) {
        Guid iidFactory4 = new Guid("1bc6ea02-ef36-464f-bf0c-21ca39e5168a"), iidAdapter = new Guid("2411e7e1-12ac-4ccf-bd14-9798e8534dc0"), iidDev1 = new Guid("a04bfb29-08ef-43d6-a49c-a9bdbdcbe686");
        IntPtr factory = IntPtr.Zero, adapter = IntPtr.Zero; int level;
        try {
            Check(CreateDXGIFactory1(ref iidFactory4, out factory), "CreateDXGIFactory1");
            Check(Slot<FnByLuid>(factory, 26)(factory, ((long)luidHigh << 32) | luidLow, ref iidAdapter, out adapter), "EnumAdapterByLuid");
            AdapterDesc ad; Check(Slot<FnDesc>(adapter, 8)(adapter, out ad), "GetDesc"); AdapterName = ad.Name;
            Check(D3D11CreateDevice(adapter, 0, IntPtr.Zero, 0x20, IntPtr.Zero, 0, 7, out dev, out level, out ctx), "D3D11CreateDevice");
        } finally { Release(adapter); Release(factory); }
        try {   // a half-made device is let go of here: nobody else can, the constructor did not finish
            Check(Slot<FnQI>(dev, 0)(dev, ref iidDev1, out dev1), "ID3D11Device1");
            open1 = Slot<FnOpen1>(dev1, 48); createTex = Slot<FnTex>(dev, 5);
            update = Slot<FnUpdate>(ctx, 48); copy = Slot<FnCopy>(ctx, 47); map = Slot<FnMap>(ctx, 14); unmap = Slot<FnUnmap>(ctx, 15);
            end = Slot<FnEnd>(ctx, 28); getData = Slot<FnData>(ctx, 29);
            QDesc q = new QDesc(); q.Query = 0;   // D3D11_QUERY_EVENT (0): lets the CPU wait until the GPU finished the upload
            Check(Slot<FnQuery>(dev, 24)(dev, ref q, out query), "CreateQuery");
        } catch { Dispose(); throw; }
    }

    IntPtr OpenHandle(IntPtr h) {
        Guid iidTex = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c"); IntPtr tex;
        Check(open1(dev1, h, ref iidTex, out tex), "OpenSharedResource1");
        return tex;
    }

    // DisplaySurface -> shareable D3D11 texture on this device. The caller releases it with Free.
    public IntPtr OpenSurface(object displayDevice, object surface) {
        IntPtr h;
        Check(((IDisplayDeviceInterop)displayDevice).CreateSharedHandle(surface, IntPtr.Zero, 0x10000000, IntPtr.Zero, out h), "IDisplayDeviceInterop.CreateSharedHandle");
        try { return OpenHandle(h); } finally { CloseHandle(h); }
    }

    // The marked rows of the picture into the texture of the same size, as few pieces as they lie together in (a clock at
    // the top and a graph at the bottom are not a reason to send all between them); what is less than 16 rows apart goes
    // as one. The marks are taken off. Returns once the GPU has the rows, so they can be shown.
    public void Upload(IntPtr tex, Frame f, bool[] rows) {
        bool any = false;
        for (int y = 0; y < f.H; ) {
            if (!rows[y]) { y++; continue; }
            int top = y, bottom = y;
            for (; y < f.H && y < bottom + 16; y++) if (rows[y]) { rows[y] = false; bottom = y + 1; }
            Box b = new Box(); b.Top = (uint)top; b.Right = (uint)f.W; b.Bottom = (uint)bottom; b.Back = 1;
            update(ctx, tex, 0, ref b, f.Bits + top * f.Stride, (uint)f.Stride, 0);
            any = true;
        }
        if (!any) return;
        end(ctx, query);
        long t0 = Stopwatch.GetTimestamp(); int done, hr;
        while ((hr = getData(ctx, query, out done, 4, 0)) != 0) {
            if (hr < 0) throw new COMException("the GPU was lost during an upload, HRESULT 0x" + hr.ToString("X8"), hr);
            long ms = (Stopwatch.GetTimestamp() - t0) * 1000 / Stopwatch.Frequency;
            if (ms > 2000) throw new TimeoutException("the GPU did not finish an upload");
            if (ms < 5) Thread.Yield(); else Thread.Sleep(1);   // it takes a millisecond or two: do not sleep a whole 15 ms timer tick for that
        }
    }

    // A known colour into the texture, then two pixels of other colours as one-row uploads, and all read back: the proof
    // that the texture takes whole pictures and changed rows. w and h: the texture's size.
    public bool RoundTrip(IntPtr tex, int w, int h, out string seen) {
        using (Frame f = new Frame(w, h)) {
            int top, bottom;
            using (Graphics g = Graphics.FromImage(f.Gdi)) g.Clear(Color.FromArgb(10, 20, 30));
            f.Changed(out top, out bottom); Upload(tex, f, f.Stale[0]);
            f.Gdi.SetPixel(5, 7, Color.FromArgb(200, 100, 50)); f.Gdi.SetPixel(5, h - 1, Color.FromArgb(40, 60, 200));   // far apart: two pieces
            f.Changed(out top, out bottom); Upload(tex, f, f.Stale[0]);
        }
        int p0 = ReadPixel(tex, 0, 0) & 0xFFFFFF, p1 = ReadPixel(tex, 5, 7) & 0xFFFFFF, p2 = ReadPixel(tex, 5, h - 1) & 0xFFFFFF;
        seen = "pixels 0x" + p0.ToString("X6") + " / 0x" + p1.ToString("X6") + " / 0x" + p2.ToString("X6");
        return p0 == 0x0A141E && p1 == 0xC86432 && p2 == 0x283CC8;
    }

    // the same with a texture shared by NT handle, as a display surface is
    public bool SelfTest(out string seen) {
        TexDesc d = new TexDesc(); d.W = 64; d.H = 32; d.Mips = 1; d.ArraySize = 1; d.Format = 87; d.SampCount = 1; d.Bind = 0x20; d.Misc = 0x2 | 0x800;
        IntPtr tex, res1, h;
        Check(createTex(dev, ref d, IntPtr.Zero, out tex), "CreateTexture2D");
        Guid iidRes1 = new Guid("30961379-4609-4a41-998e-54fe567ee0c1");
        Check(Slot<FnQI>(tex, 0)(tex, ref iidRes1, out res1), "IDXGIResource1");
        Check(Slot<FnShare>(res1, 13)(res1, IntPtr.Zero, 0x80000001, IntPtr.Zero, out h), "IDXGIResource1.CreateSharedHandle");
        IntPtr opened = OpenHandle(h); CloseHandle(h);
        try { return RoundTrip(opened, 64, 32, out seen); } finally { Release(opened); Release(res1); Release(tex); }
    }

    // What kind of texture this is (ID3D11Texture2D::GetDesc, slot 10).
    public string Describe(IntPtr tex) {
        TexDesc d; Slot<FnTexDesc>(tex, 10)(tex, out d);
        return d.W + "x" + d.H + " format " + d.Format + " usage " + d.Usage + " bind 0x" + d.Bind.ToString("X") + " misc 0x" + d.Misc.ToString("X");
    }

    // One pixel of a texture, read back through a staging copy.
    int ReadPixel(IntPtr tex, int x, int y) {
        TexDesc d; Slot<FnTexDesc>(tex, 10)(tex, out d);
        d.Mips = 1; d.ArraySize = 1; d.SampCount = 1; d.SampQuality = 0; d.Usage = 3; d.Bind = 0; d.Cpu = 0x20000; d.Misc = 0;   // STAGING, CPU read
        IntPtr st; Check(createTex(dev, ref d, IntPtr.Zero, out st), "CreateTexture2D(staging)");
        try {
            copy(ctx, st, tex);
            Mapped m; Check(map(ctx, st, 0, 1, 0, out m), "Map");
            int p = Marshal.ReadInt32(m.Data, (int)(y * m.RowPitch) + x * 4);
            unmap(ctx, st, 0);
            return p;
        } finally { Release(st); }
    }

    public void Dispose() { Release(query); Release(ctx); Release(dev1); Release(dev); query = ctx = dev1 = dev = IntPtr.Zero; }
}

// Owning the freed screen and putting pictures on it (Windows.Devices.Display.Core).
public static class Show {
    public struct Mode { public int W, H; public double Hz; }
    // Largest picture first, then the rate closest to 60 Hz; a rate Windows does not state (0) comes last. -1 if there is none.
    public static int Choose(IList<Mode> modes) {
        int best = -1;
        for (int i = 0; i < modes.Count; i++) {
            if (best < 0) { best = i; continue; }
            Mode a = modes[i], b = modes[best]; long pa = (long)a.W * a.H, pb = (long)b.W * b.H;
            double da = a.Hz > 0 ? Math.Abs(a.Hz - 60) : double.MaxValue, db = b.Hz > 0 ? Math.Abs(b.Hz - 60) : double.MaxValue;
            if (pa > pb || (pa == pb && da < db)) best = i;
        }
        return best;
    }

    static DisplayModeInfo ChooseMode(DisplayPath path, Pix.Snap noted) {
        IReadOnlyList<DisplayModeInfo> all = null, modes = null;
        if (noted != null && noted.W > 0) {   // the size this screen had on the desktop, if the monitor offers it: the redraw is then pixel for pixel
            all = path.FindModes(DisplayModeQueryOptions.None);
            List<DisplayModeInfo> same = new List<DisplayModeInfo>();
            foreach (DisplayModeInfo m in all) if (m.SourceResolution.Width == noted.W && m.SourceResolution.Height == noted.H) same.Add(m);
            if (same.Count > 0) modes = same;
        }
        if (modes == null) modes = path.FindModes(DisplayModeQueryOptions.OnlyPreferredResolution);
        if (modes.Count == 0) modes = all ?? path.FindModes(DisplayModeQueryOptions.None);
        List<Mode> list = new List<Mode>();
        foreach (DisplayModeInfo m in modes) {
            Mode x = new Mode(); x.W = m.SourceResolution.Width; x.H = m.SourceResolution.Height;
            uint den = m.PresentationRate.VerticalSyncRate.Denominator;
            x.Hz = den == 0 ? 0 : (double)m.PresentationRate.VerticalSyncRate.Numerator / den;
            list.Add(x);
        }
        int i = Choose(list);
        return i < 0 ? null : modes[i];
    }

    // "Access denied" and "stale" are what Windows answers for a moment after a screen left the desktop (measured, the
    // second one is literally its "retry" status): worth asking again at once. Anything else is a real refusal.
    static string Code(Exception e) { return e == null ? "" : " (0x" + e.HResult.ToString("X8") + ")"; }   // Windows' own error number, when it gives one
    static Exception Refused(string what, DisplayManagerResultWithState r) {
        string text = what + ": " + r.ErrorCode + Code(r.ExtendedErrorCode);
        if (r.ErrorCode == DisplayManagerResult.TargetAccessDenied || r.ErrorCode == DisplayManagerResult.TargetStale) return new NotReady(text);
        return new InvalidOperationException(text);
    }

    static bool toldScaling;   // said once per start of the program

    // Exactly the screen the helper took, or null; a screen that is on the desktop is never a candidate.
    static DisplayTarget Find(DisplayManager dm, uint lo, int hi, uint id) {
        foreach (DisplayTarget x in dm.GetCurrentTargets()) {
            if (!x.IsConnected || x.UsageKind == DisplayMonitorUsageKind.Standard || x.AdapterRelativeId != id) continue;
            DisplayAdapterId a = x.Adapter.Id;
            if (a.LowPart == lo && a.HighPart == hi) return x;
        }
        return null;
    }

    // Let go of a display object now, not whenever .NET gets round to it.
    static void Let(object o) {
        if (o == null) return;
        IDisposable d = o as IDisposable;
        if (d != null) d.Dispose(); else if (Marshal.IsComObject(o)) Marshal.FinalReleaseComObject(o);
    }

    static string Ms(double seconds) { return (seconds * 1000).ToString("0") + " ms"; }

    // Own the screen named by the helper's note (held) and keep putting pictures on it while go() says so: the noted
    // windows, redrawn live, or the text of notice if there is one. shown counts the pictures; firstLine is logged with
    // the first of them (given the mode and adapter). framesTo (test): the pictures go to PNG files in that folder and
    // the screen is only owned. Throws NotReady when Windows is still busy with the screen, anything else when it really
    // cannot be done. soon: Windows will hand the screen over any moment; else it is asked for it once only.
    public static void Pictures(string held, Pix.Snap noted, string notice, string framesTo, bool soon, Func<bool> go, Func<string, string> firstLine, ref int shown) {
        Session.Free.Reset();
        try { if (go()) Run(held, noted, notice, framesTo, soon, go, firstLine, ref shown); }   // asked after the reset: a sleep announced just before it is seen
        // every display object is let go of the moment the pictures stop: the helper is waiting to put the screen back
        finally { GC.Collect(); GC.WaitForPendingFinalizers(); Session.Free.Set(); }
    }

    static void Run(string held, Pix.Snap noted, string notice, string framesTo, bool soon, Func<bool> go, Func<string, string> firstLine, ref int shown) {
        uint lo, id; int hi; Common.Address(held, out lo, out hi, out id);   // where the screen is now, also after a restart
        DisplayManager dm = DisplayManager.Create(DisplayManagerOptions.None);
        Gfx gfx = null; Task<Gfx> making = null; Frame frame = null; IntPtr[] tex = new IntPtr[2];
        DisplayDevice dev = null; DisplaySource src = null; DisplayTaskPool pool = null;
        DisplaySurface[] surf = new DisplaySurface[2]; DisplayScanout[] scan = new DisplayScanout[2];
        Stopwatch time = Stopwatch.StartNew(); double handed, set, ready;   // where the time until the first picture goes: for the log
        try {
            // Windows keeps the screen for about half a second after it left the desktop (measured). Asked at every tick of
            // its clock (15.6 ms), for up to 3 s; the caller starts over after that, and sooner when the screen is not even
            // listed. Every fourth time with new display objects, which is as often as before there were any others: nothing
            // says that Windows gives the screen to the ones it has refused. At once when it calls the screen's own stale.
            DisplayTarget t = null; DisplayTarget[] mine = null; DisplayManagerResultWithState r = null;
            for (int tries = 1; ; tries++) {
                NotReady why = null; bool listed = true;
                if (t == null || t.IsStale) t = Find(dm, lo, hi, id);
                if (t == null) { listed = false; why = new NotReady("Windows does not list the freed screen yet"); }
                else {
                    // the graphics device needs nothing but the adapter, and takes its time (loading the driver): made meanwhile
                    if (making == null && framesTo == null && soon) making = Task.Run(() => new Gfx(lo, hi));
                    mine = new[] { t };
                    r = dm.TryAcquireTargetsAndCreateEmptyState(mine);
                    if (r.ErrorCode == DisplayManagerResult.Success) break;
                    Exception e = Refused("Windows does not hand the screen over", r);
                    why = e as NotReady; if (why == null) throw e;
                    if (r.ErrorCode == DisplayManagerResult.TargetStale) t = null;
                }
                if (!soon || time.Elapsed.TotalSeconds > (listed ? 3 : 0.5)) throw why;
                if (!Pix.SleepWhile(go, listed ? 10 : 50)) return;
                if (noted != null) Pix.Fit(noted, Session.SigningIn() && Common.OffDesktop(held) == true);   // the windows go on taking their sizes meanwhile
                if (t == null || tries % 4 == 0) { dm.Dispose(); dm = DisplayManager.Create(DisplayManagerOptions.None); t = null; }
            }
            handed = time.Elapsed.TotalSeconds;
            DisplayPath path = r.State.ConnectTarget(t);
            path.IsInterlaced = false; path.Scaling = DisplayPathScaling.Identity; path.SourcePixelFormat = DirectXPixelFormat.B8G8R8A8UIntNormalized;
            DisplayModeInfo mode = ChooseMode(path, noted);
            if (mode == null) throw new InvalidOperationException("the screen offers no usable mode (BGRA8, unscaled)");
            path.ApplyPropertiesFromMode(mode);
            DisplayStateOperationResult applied = r.State.TryApply(DisplayStateApplyOptions.None);
            if (applied.Status == DisplayStateOperationStatus.SystemStateChanged) throw new NotReady("the display set-up changed while the screen's mode was being set");
            if (applied.Status != DisplayStateOperationStatus.Success) throw new InvalidOperationException("the screen's mode could not be set: " + applied.Status + Code(applied.ExtendedErrorCode));
            r = dm.TryAcquireTargetsAndReadCurrentState(mine);   // re-read: the state that was really applied
            if (r.ErrorCode != DisplayManagerResult.Success) throw Refused("the mode that was set could not be read back", r);
            SizeInt32 res = r.State.GetPathForTarget(t).SourceResolution.Value; int w = res.Width, hgt = res.Height;
            set = time.Elapsed.TotalSeconds;

            if (framesTo != null) Directory.CreateDirectory(framesTo);
            else {
                dev = dm.CreateDisplayDevice(t.Adapter);
                try { src = dev.CreateScanoutSource(t); }
                catch (Exception e) { throw new InvalidOperationException("this display driver cannot give its screen to a program (" + e.Message.Trim() + "). It takes a current WDDM 2.x driver; a virtual machine's display adapter fails exactly here."); }
                pool = dev.CreateTaskPool();
                Direct3DMultisampleDescription ms = new Direct3DMultisampleDescription(); ms.Count = 1;
                DisplayPrimaryDescription desc = new DisplayPrimaryDescription((uint)w, (uint)hgt, DirectXPixelFormat.B8G8R8A8UIntNormalized, DirectXColorSpace.RgbFullG22NoneP709, false, ms);
                if (making != null) try { gfx = making.GetAwaiter().GetResult(); } catch (Exception) { }   // made while the screens changed: once more before it counts as a failure
                if (gfx == null) gfx = new Gfx(lo, hi);
                for (int k = 0; k < 2; k++) {
                    surf[k] = dev.CreatePrimary(t, desc);
                    scan[k] = dev.CreateSimpleScanout(src, surf[k], 0, 1);
                    tex[k] = gfx.OpenSurface(dev, surf[k]);
                }
            }
            if (!Pwr.Keep(true)) Agent.Log("Windows refused the request to keep the displays on: the picture may go dark with them");
            frame = new Frame(w, hgt, Frame.Room);   // on this thread, like every other: Windows drops a DC with the thread that made it
            ready = time.Elapsed.TotalSeconds;
            int i = 0, still = 0, round = 4, top, bottom; bool first = true, said = false, all = true; Random chance = new Random();
            while (go()) {
                // out of sight while signing in, as at Pix.Fit: only when the screen can come back
                int drawn = noted != null && noted.Wins.Count > 0 ? Pix.CaptureWindows(noted, frame, Session.SigningIn() && Common.OffDesktop(held) == true, all, go) : 0;
                if (drawn < 0 || !go()) break;   // unlocked meanwhile: the helper is waiting for the screen
                if (drawn == 0) {   // say why the screen is empty, on the screen itself and once in the log
                    string why = notice != null ? notice
                        : noted.Wins.Count == 0 ? "Nothing was open on this screen when the PC was locked"
                        : "The windows of this screen cannot be shown: they were closed, or Windows minimized them\nwhen the screen left the desktop. If they were minimized (Windows 11): sign out and back in\nonce. The setup changed a Windows setting for that, and it takes effect only at sign-in.";
                    Pix.Notice(frame, why);
                    if (!said && notice == null && noted.Wins.Count > 0) { said = true; Agent.Log("no window picture: " + why.Replace('\n', ' ')); }
                }
                if (frame.Changed(out top, out bottom)) {   // an unchanged picture is neither uploaded nor shown again
                    still = 0;
                    if (framesTo != null) { if (shown % 8 == 0) frame.Gdi.Save(Path.Combine(framesTo, "frame-" + shown.ToString("0000") + ".png"), ImageFormat.Png); }
                    else {
                        // the pictures alternate between two surfaces, so each one gets every row changed since it was last shown
                        gfx.Upload(tex[i], frame, frame.Stale[i]);
                        DisplayTask task = pool.CreateTask(); task.SetScanout(scan[i]);
#pragma warning disable 618   // Windows 11 marks ExecuteTask as superseded; it is the call Windows 10 has too, and the one proven on real hardware
                        pool.ExecuteTask(task);
#pragma warning restore 618
                        Let(task);   // one per picture: not left to the garbage collector through a lock of hours
                        dev.WaitForVBlank(src);
                        i = 1 - i;
                    }
                    shown++;
                    if (first) {
                        first = false; Agent.Log(firstLine(w + "x" + hgt + (gfx == null ? ", to files" : " on " + gfx.AdapterName)
                            + "; handed over after " + Ms(handed) + ", its mode " + Ms(set - handed) + ", graphics " + Ms(ready - set) + ", first picture " + Ms(time.Elapsed.TotalSeconds - ready)));
                        // Measured, and nothing this program can change: while the screen is off the desktop its windows live on
                        // another screen, and each app draws its window for the scaling of the screen it is on.
                        if (noted != null && noted.OtherScale != 0 && !toldScaling) {
                            toldScaling = true;
                            Agent.Log("the picture is larger or smaller than it was on the screen: this screen is scaled " + noted.Scale + "%, another one " + noted.OtherScale
                                + "%, and while this one is off the desktop its windows are drawn for the other. The same scaling on all screens (Settings > System > Display > Scale) gives an identical picture");
                        }
                    }
                } else still++;
                // windows have to be asked for their picture: 4 times a second while it changes, once a second after 2 s
                // without change, and once a second when nothing can be drawn (the notice changes with its clock only). Every
                // window each time then, and for the last picture before; else every second to fourth time, and those that change
                // each time. By chance, not at even steps: something that starts to blink in step with them in a window that was
                // still would be missed for up to a minute (simulated, found in review)
                all = still >= 7 || drawn == 0 || --round <= 0; if (all) round = chance.Next(2, 5);
                if (!Pix.SleepWhile(go, still >= 8 || drawn == 0 ? 1000 : 250)) break;
            }
        } finally {
            Pwr.Keep(false);
            foreach (IntPtr x in tex) Gfx.Free(x);
            if (gfx != null) gfx.Dispose();
            else if (making != null) making.ContinueWith(m => { if (m.Status == TaskStatus.RanToCompletion) m.Result.Dispose(); else GC.KeepAlive(m.Exception); });   // made for nothing
            if (frame != null) frame.Dispose();
            Let(scan[0]); Let(scan[1]); Let(surf[0]); Let(surf[1]); Let(pool); Let(src); Let(dev);
            dm.Dispose();   // gives the screen up
        }
    }
}

public static class Agent {
    static readonly string Version = typeof(Agent).Assembly.GetName().Version.ToString(3);
    static string logFile;

    // A few lines per lock at most (see Common.Log); on the console for -selftest.
    public static void Log(string m) { if (logFile == null) Console.WriteLine(m); else Common.Log(logFile, m); }

    static int Main(string[] args) {
        Pix.DpiAware();
        if (Array.IndexOf(args, "-selftest") >= 0) return SelfTest();
        int f = Array.IndexOf(args, "-frames"); string framesTo = f >= 0 && f + 1 < args.Length ? args[f + 1] : null;
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LockMonitor");
        Directory.CreateDirectory(dir); logFile = Path.Combine(dir, "log.txt");
        bool first;
        using (Mutex one = new Mutex(true, @"Local\LockMonitor.Agent", out first)) {   // one agent per signed-in user
            if (!first) return 3;
            Log("LockMonitor " + Version + " started" + (framesTo == null ? "" : " in test mode: pictures go to " + framesTo));
            int lost = Pix.Rescue();
            if (lost > 0) Log(lost + " window(s) left out of sight at an earlier unlock moved onto a screen");
            for (;;) {
                try { Loop(framesTo); }
                catch (Exception e) { Log("starting over after an error: " + e.GetType().Name + ": " + e.Message); Thread.Sleep(10000); }
            }
        }
    }

    static void Loop(string framesTo) {
        bool checkedOnce = false;
        for (;;) {
            Pix.Snap noted = Pix.WaitForLock(!checkedOnce);
            if (noted.Check) { checkedOnce = true; Check(framesTo); Pix.PutBack(noted); continue; }
            Pix.Afresh(noted);   // a lock right after the last one has the same note (found in review)
            // since: the lock, or the PC's latest wake-up during it; quiet: how long Windows' "not ready" goes unsaid (below);
            // lit: the displays were switched on when the monitor came back, and no picture has lasted for 10 s since
            Stopwatch locked = Stopwatch.StartNew(), since = Stopwatch.StartNew(), quiet = Stopwatch.StartNew();
            int naps = Session.Naps, fails = 0, shown = 0, dozes = 0; bool freed = false, woke = false, asked = false, gone = false, said = false, lit = false; double freedAt = -1, look = 3;
            while (Session.Locked()) {
                if (naps != Session.Naps) {   // the PC is about to sleep, or woke up: from the start again (Show lets go of the screen meanwhile)
                    naps = Session.Naps; since.Restart(); fails = 0; dozes = 0; woke = true; asked = gone = lit = false; freedAt = -1; look = 3;
                    Pix.Afresh(noted);   // the screens may have changed sizes meanwhile
                }
                // Nothing while the PC goes to sleep: at most 30 waits, counted rather than timed, should the wake-up go
                // unsaid (measured in the VMs: the clock also counts the time asleep)
                if (Session.Asleep && dozes++ < 30) { Session.Wait(1000); continue; }
                string held = Common.Taken();
                if (held != null && freedAt < 0) {
                    freedAt = since.Elapsed.TotalSeconds; quiet.Restart(); freed = true;
                    // a lock that came while the displays were dark (an automatic one) would leave them so (see Pwr); not
                    // after a wake-up, which Windows also makes by itself (for updates at night, say), with nobody there
                    if (!woke) Pwr.Wake();
                    // at the unlock the windows go out of sight until their screen is back, unless it is not off the
                    // desktop (no longer connected, say: it will not come back then, and they stay where they are)
                    string note = held;
                    Session.Unlocking = () => { if (Common.OffDesktop(note) == true) Pix.Away(noted); };
                }
                // shown until the unlock, the sign-in screen included (the user's choice; see README on the other screens)
                if (held == null) {
                    // The helper frees the screen within a second of a lock. Not so 3 s after a lock or a wake-up, although
                    // the screen is on the desktop (the lock came with a sleep, say, and the helper ran before the screen
                    // was back): ask Windows to run the helper again, once, and once more whenever the screen comes back
                    // (a monitor that took long to wake up, or was switched on). Looked at once a second.
                    if (noted.Device != null && since.Elapsed.TotalSeconds >= look) {
                        look = Math.Floor(since.Elapsed.TotalSeconds) + 1;
                        bool here = Takeable(noted.Device);
                        if (here && !asked) {
                            asked = true;
                            Log(noted.Device + " is on the desktop but was not freed " + since.Elapsed.TotalSeconds.ToString("0") + " s after " + (woke ? "waking up" : "the lock")
                                + (RunTask("LockMonitor-Take") ? ": asked the helper again" : ", and the helper could not be started"));
                        }
                        if (!here) asked = false;
                    }
                    // the helper needs a tenth of a second (measured): looked for at every tick of Windows' clock at first
                    // (15.6 ms). A monitor that is off stays so for a night, say: after half a minute once a second
                    double t = since.Elapsed.TotalSeconds;
                    Session.Wait(t < 1.5 ? 10 : t < 30 ? 50 : 1000);
                    continue;
                }
                if (gone) {   // unplugged or switched off: nothing to show on until it is there again, which is seen within a second (three after a restart)
                    Pix.Fit(noted, false);   // its windows show on the other screens after an unlock: not out of sight
                    if (Common.OffDesktopYet(held) == null) {
                        bool soon = quiet.Elapsed.TotalSeconds < 20;   // it may only be slow to wake up
                        if (!soon && !said) { said = true; Log("the kept screen is not connected any more (unplugged or switched off)" + (noted.Wins.Count > 0 ? ": its windows show on it again once it is" : "")); }
                        Session.Wait(soon ? 250 : 1000); continue;
                    }
                    gone = false; quiet.Restart();   // not fails: one that comes and goes all night would be taken every few seconds (found in review)
                    // without a picture nothing keeps the displays on: a minute later they are dark, and a monitor switched on
                    // again would stay so (found in review, not measured). Once, and once more when a picture has lasted for
                    // 10 s (see below): some TVs show up for a moment again and again while they are off, and all displays
                    // were lit all night then (simulated, found in review)
                    if (!woke && !lit) { lit = true; Pwr.Wake(); }
                }
                Stopwatch ran = Stopwatch.StartNew();
                int n = naps;
                Func<bool> go = () => Session.Locked() && Session.Naps == n;
                Func<bool> goOn = () => { if (lit && ran.Elapsed.TotalSeconds > 10) { lit = false; Pwr.Wake(); } return go(); };
                // out of sight while signing in only when the screen can come back: once it is unplugged or switched off,
                // its windows belong on the other screen (found in review: they vanished there for 10 s after the unlock)
                Pix.Fit(noted, Session.SigningIn() && Common.OffDesktop(held) == true);
                try {
                    Show.Pictures(held, noted, null, framesTo, quiet.Elapsed.TotalSeconds < 20, goOn, d => "showing " + noted.Wins.Count + " window(s) of " + noted.Device + ", "
                        + since.Elapsed.TotalSeconds.ToString("0.0") + " s after " + (woke ? "waking up" : "the lock") + " (freed after " + freedAt.ToString("0.0") + " s; " + d + ")", ref shown);
                } catch (Exception e) {
                    if (ran.Elapsed.TotalSeconds > 10) { fails = 0; quiet.Restart(); }   // it had been working: a new problem, not the old one again (a loose cable, say)
                    // ask again at once for the first 20 s, without a word: Windows answers so at nearly every lock for a moment
                    // (measured, Windows 10 and 11); the delay shows in the "showing" line. After that, and for real refusals,
                    // after 2 s, 4 s, ... at most a minute, each logged: no busy loop, no flood in the log (in the first 20 s
                    // Run asks for up to 3 s itself). A monitor that is no longer connected is a matter of its own: see gone
                    if (e is NotReady && quiet.Elapsed.TotalSeconds > 2 && Common.OffDesktop(held) == null) { gone = true; continue; }
                    if (e is NotReady && quiet.Elapsed.TotalSeconds < 20) { Session.Wait(ran.Elapsed.TotalSeconds < 3 ? 50 : 250); continue; }
                    fails++; Log(e is NotReady || e is InvalidOperationException ? e.Message : e.GetType().Name + ": " + e.Message);
                    Pix.SleepWhile(go, 1000 * Math.Min(60, 2 * fails));
                }
            }
            Session.Unlocking = null;
            if (noted.Device != null || freed)   // on a single-screen desktop there is nothing to say
                Log("lock over after " + locked.Elapsed.TotalSeconds.ToString("0") + " s, " + (shown > 0 ? shown + " picture(s)"
                    : freed ? "no picture: Windows never handed the screen over" : "no picture: the helper did not free the screen (its reasons are in switch.log next to it)"));
            Pix.LockEnded();
            Pix.PutBack(noted, freed);   // also after a lock that never freed the screen: windows left out of sight by the one before come back
            if (shown > 0) Pix.BrowserHint(noted);   // afterwards: it asks Windows about processes, which takes milliseconds, and the first picture comes first
        }
    }

    // The noted screen is on the desktop, with the monitor the helper keeps on it (or none is chosen yet): the helper
    // would take it now.
    static bool Takeable(string device) {
        if (!Pix.Listed(device)) return false;   // off or unplugged, all night maybe: the cheap question first
        string keep = Common.Note("Keep") as string;
        foreach (Common.Screen s in Common.Screens())
            if (s.Device == device) return keep == null || Common.MonitorPath(s.Lo, s.Hi, s.Id) == keep;
        return false;
    }
    // Have Windows run one of the setup's scheduled tasks now: the user may start them, and they do what this program has
    // no rights to do. true when asked.
    public static bool RunTask(string name) {
        try {
            ProcessStartInfo p = new ProcessStartInfo(Environment.SystemDirectory + @"\schtasks.exe", "/run /tn " + name);
            p.UseShellExecute = false; p.CreateNoWindow = true;
            using (Process.Start(p)) { }
            return true;
        } catch (Exception) { return false; }
    }

    // The setup's test, once per start of this program: while the PC is unlocked, the setup has the helper take the
    // screen and leaves the note "Check" (only administrators can). Show a text on the screen for a few seconds, the
    // same way as at a lock, and say in the log how it went. No window is shown. The setup then puts the screen back.
    static void Check(string framesTo) {
        Stopwatch t = Stopwatch.StartNew(), on = null; int shown = 0; string why = "the screen was not freed";   // on: since the picture is there
        while (shown == 0 && t.Elapsed.TotalSeconds < 12) {
            string held = Common.Taken(); if (held == null) break;
            try {
                Show.Pictures(held, null, "LockMonitor test picture\nWhen the PC is locked, this screen keeps showing its windows.", framesTo, true,
                    () => (on == null || on.Elapsed.TotalSeconds < 4) && Common.Taken() != null,
                    d => { on = Stopwatch.StartNew(); return "check: the test picture is on the screen (" + d + ")"; }, ref shown);
            } catch (Exception e) { why = e.Message; Session.Wait(e is NotReady ? 50 : 1000); }
        }
        if (shown == 0) Log("check: no picture: " + why);
    }

    // ---- -selftest: checks of this PC; nothing stays changed ----
    static int failed;
    static void Line(string what, bool ok, string detail) {
        if (!ok) failed++;
        Console.WriteLine(what.PadRight(52) + ": " + (ok ? "OK" : "FAILED") + (string.IsNullOrEmpty(detail) ? "" : "  (" + detail + ")"));
    }
    static bool Near(Color c, int r, int g, int b) { return Math.Abs(c.R - r) <= 3 && Math.Abs(c.G - g) <= 3 && Math.Abs(c.B - b) <= 3; }
    static string Rgb(Color c) { return c.R + "," + c.G + "," + c.B; }
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    // x is somewhere above y in the stacking of the desktop's windows (2 = GW_HWNDNEXT: the next one down)
    static bool Above(IntPtr x, IntPtr y) { for (IntPtr h = Pix.GetWindow(x, 2); h != IntPtr.Zero; h = Pix.GetWindow(h, 2)) if (h == y) return true; return false; }
    static readonly Color Orange = Color.FromArgb(200, 100, 50), Blue = Color.FromArgb(40, 60, 200), Green = Color.FromArgb(30, 160, 60);
    static Forms.Form TestWindow(int x, int y, int w, int h, Color c, bool framed) {
        Forms.Form f = new Forms.Form();
        f.Text = "LockMonitor self-test"; f.StartPosition = Forms.FormStartPosition.Manual; f.ShowInTaskbar = false; f.BackColor = c;
        if (!framed) f.FormBorderStyle = Forms.FormBorderStyle.None;
        f.SetBounds(x, y, w, h);
        ShowWindow(f.Handle, 4);   // shown without taking the focus
        return f;
    }
    static Pix.Win Noted(Forms.Form f, int x, int y, Rectangle v) { Pix.Win w = new Pix.Win(); w.H = f.Handle; w.X = x; w.Y = y; w.W = v.Width; w.Hgt = v.Height; return w; }
    // Windows needs a moment before a newly shown window has a picture: until then it is captured black, for more than
    // 0.4 s right after other windows were closed (measured). Wait until its centre is no longer black, at most 3 s.
    static void Settle(Forms.Form f) {
        for (int i = 0; i < 30; i++) {
            Forms.Application.DoEvents(); Thread.Sleep(100);
            Rectangle v = Pix.Visible(f.Handle);
            Pix.Snap s = new Pix.Snap(); s.W = v.Width; s.H = v.Height; s.Wins.Add(Noted(f, 0, 0, v));
            using (Frame t = new Frame(v.Width, v.Height))
                if (Pix.CaptureWindows(s, t) == 1 && (t.Gdi.GetPixel(v.Width / 2, v.Height / 2).ToArgb() & 0xFFFFFF) != 0) return;
        }
    }

    // An unlock, for a window on a thread of its own, as every app's is: it does what it is asked when it gets to it. What
    // it has inside must be laid out again (a change of size in its place) and drawn again, all of it.
    static void UnlockTest() {
        Forms.Form f = null; int sized = 0, drawn = 0;
        ManualResetEvent up = new ManualResetEvent(false);
        Thread t = new Thread(() => {
            f = TestWindow(140, 120, 360, 260, Color.Black, true);
            Forms.Panel p = new Forms.Panel(); p.SetBounds(20, 20, 40, 40); p.BackColor = Orange; f.Controls.Add(p);
            f.SizeChanged += (o, e) => { if (f.Bounds.IntersectsWith(Forms.SystemInformation.VirtualScreen)) { sized++; drawn = 0; } };
            p.Paint += (o, e) => drawn++;   // a change of size alone does not draw it: it neither moves nor grows
            up.Set(); Forms.Application.Run(); f.Dispose();
        });
        t.SetApartmentState(ApartmentState.STA); t.IsBackground = true; t.Start(); up.WaitOne(); Thread.Sleep(500);
        Rectangle v = Pix.Visible(f.Handle), all = Forms.SystemInformation.VirtualScreen;
        Pix.Snap s = new Pix.Snap(); s.Device = Forms.Screen.FromHandle(f.Handle).DeviceName; s.Left = v.X - 30; s.Top = v.Y - 20; s.W = 640; s.H = 400;
        s.Wins.Add(Noted(f, 30, 20, v)); Pix.Place(s.Wins[0]);
        Pix.Away(s);
        for (int i = 0; i < 40 && Pix.Visible(f.Handle).IntersectsWith(all); i++) Thread.Sleep(50);
        bool away = !Pix.Visible(f.Handle).IntersectsWith(all); sized = drawn = 0;
        Pix.PutBack(s);
        for (int i = 0; i < 40 && (drawn == 0 || Pix.Visible(f.Handle) != v); i++) Thread.Sleep(50);
        Rectangle now = Pix.Visible(f.Handle);
        Line("a window is laid out and drawn anew at an unlock", away && now == v && sized > 0 && drawn > 0 && Pix.GetForegroundWindow() != f.Handle,
            "sized " + sized + " and drawn " + drawn + " time(s), now at " + now.X + "," + now.Y + " " + now.Width + "x" + now.Height + ", noted " + v.X + "," + v.Y + " " + v.Width + "x" + v.Height);
        f.BeginInvoke(new Action(Forms.Application.ExitThread));
    }

    static int SelfTest() {
        Console.WriteLine("LockMonitor " + Version + " self-test. Nothing stays changed: for a moment maximized windows get a little smaller, and all windows draw themselves again, as after an unlock.");
        using (DisplayManager dm = DisplayManager.Create(DisplayManagerOptions.None)) {
            DisplayTarget any = null;
            foreach (DisplayTarget t in dm.GetCurrentTargets()) {
                if (!t.IsConnected) continue;
                if (any == null) any = t;
                DisplayAdapterId a = t.Adapter.Id;
                Console.WriteLine("screen " + (t.UsageKind + ", target " + t.AdapterRelativeId).PadRight(45) + ": " + Common.Describe(a.LowPart, a.HighPart, t.AdapterRelativeId));
            }
            if (any == null) { Console.WriteLine("no screen is connected"); return 1; }
            DisplayAdapterId id = any.Adapter.Id;
            using (Gfx g = new Gfx(id.LowPart, id.HighPart)) {
                Console.WriteLine("graphics adapter".PadRight(52) + ": " + g.AdapterName);
                string seen;
                Line("picture to a shared GPU texture and back", g.SelfTest(out seen), seen);
                // a real display surface, allocated but never shown, must open as a texture, take pictures and give them back
                try {
                    Direct3DMultisampleDescription ms = new Direct3DMultisampleDescription(); ms.Count = 1;
                    DisplayPrimaryDescription desc = new DisplayPrimaryDescription(256, 128, DirectXPixelFormat.B8G8R8A8UIntNormalized, DirectXColorSpace.RgbFullG22NoneP709, false, ms);
                    DisplayDevice dev = dm.CreateDisplayDevice(any.Adapter);
                    IntPtr tex = g.OpenSurface(dev, dev.CreatePrimary(any, desc));
                    try { Line("picture to a display surface and back", g.RoundTrip(tex, 256, 128, out seen), seen + ", surface " + g.Describe(tex)); }
                    finally { Gfx.Free(tex); }
                } catch (Exception e) { Line("picture to a display surface and back", false, e.Message.Trim() + ". This display driver cannot give a screen to a program"); }
            }
        }
        Console.WriteLine("not testable here".PadRight(52) + ": owning a screen and showing on it; the setup tests that live");

        Show.Mode[] m = new Show.Mode[4];
        m[0].W = 1920; m[0].H = 1080; m[0].Hz = 60; m[1].W = 1920; m[1].H = 1200; m[1].Hz = 75; m[2].W = 1920; m[2].H = 1200; m[2].Hz = 0; m[3].W = 1920; m[3].H = 1200; m[3].Hz = 59.94;
        Line("choice of the screen mode", Show.Choose(m) == 3 && Show.Choose(new Show.Mode[0]) == -1, "");
        bool kept = Pwr.Keep(true); Pwr.Keep(false);
        Line("request to keep PC and displays on", kept, "");

        // the picture path, against windows of our own in known colours
        using (Forms.Form a = TestWindow(60, 60, 540, 310, Orange, true), b = TestWindow(120, 100, 120, 260, Blue, true))   // large enough for a title bar, and for the smallest size that Windows allows, at a scaling of 350%
        using (Frame shot = new Frame(640, 400, Frame.Room)) {
            Settle(a); Settle(b);
            Rectangle va = Pix.Visible(a.Handle);
            Pix.Snap note = new Pix.Snap(); note.W = 640; note.H = 400;
            Pix.Win wa = Noted(a, 100, 50, va); note.Wins.Add(wa);
            Pix.LockEnded();   // no scratch bitmap: the one window must be drawn straight into its place
            Pix.Notice(shot, "under the window");   // and what was there before must be black again all around it
            int drawn = Pix.CaptureWindows(note, shot), top, bottom;
            Color inside = shot.Gdi.GetPixel(100 + va.Width / 2, 50 + va.Height - 12), left = shot.Gdi.GetPixel(96, 50 + va.Height - 12), below = shot.Gdi.GetPixel(100 + va.Width / 2, 50 + va.Height + 4),
                corners = Color.FromArgb(shot.Gdi.GetPixel(2, 2).ToArgb() | shot.Gdi.GetPixel(637, 397).ToArgb() | shot.Gdi.GetPixel(637, 2).ToArgb() | shot.Gdi.GetPixel(2, 397).ToArgb());
            Line("window redrawn in its place, pixel for pixel", drawn == 1 && !Pix.Scratched && Near(inside, 200, 100, 50) && Near(left, 0, 0, 0) && Near(below, 0, 0, 0) && Near(corners, 0, 0, 0),
                "inside " + Rgb(inside) + ", left " + Rgb(left) + ", below " + Rgb(below) + ", corners " + Rgb(corners) + (Pix.Scratched ? ", copied through a scratch bitmap" : ", drawn straight in"));
            Line("an unchanged picture is recognised", shot.Changed(out top, out bottom) && Pix.CaptureWindows(note, shot) == 1 && !shot.Changed(out top, out bottom), "");
            shot.Gdi.SetPixel(10, 123, Color.White);
            bool band = shot.Changed(out top, out bottom) && top == 123 && bottom == 124;
            string rows = "rows " + top + " to " + bottom;
            Line("only the changed rows are reported", band && !shot.Changed(out top, out bottom), rows);
            note.Wins.Add(Noted(b, 130, 80, Pix.Visible(b.Handle)));   // below the first window, inside its place
            drawn = Pix.CaptureWindows(note, shot);
            Line("a window hidden behind another is not captured", drawn == 1, "drawn " + drawn);
            note.Wins.RemoveAt(1);
            // one above it, overlapping it: copied over it without its invisible borders, which must not blacken the one below
            Rectangle vb0 = Pix.Visible(b.Handle);
            Pix.Snap pair = new Pix.Snap(); pair.W = 640; pair.H = 400; pair.Wins.Add(Noted(b, 350, 150, vb0)); pair.Wins.Add(Noted(a, 100, 50, va));
            drawn = Pix.CaptureWindows(pair, shot);
            Color onTop = shot.Gdi.GetPixel(350 + vb0.Width / 2, 150 + vb0.Height / 2), beside = shot.Gdi.GetPixel(347, 150 + vb0.Height / 2);
            Line("a window above another is drawn over it", drawn == 2 && Near(onTop, 40, 60, 200) && Near(beside, 200, 100, 50), "inside " + Rgb(onTop) + ", beside " + Rgb(beside));
            // both still (soon: a title bar may be fading in): drawn again only when all are (nothing is drawn over the black
            // here); one that changes is, each time
            bool left1 = false;
            for (int i = 0; i < 20 && !left1; i++) {
                Forms.Application.DoEvents(); Thread.Sleep(50);
                for (int j = 0; j < 4; j++) Pix.CaptureWindows(pair, shot);
                shot.Clear(); drawn = Pix.CaptureWindows(pair, shot, false, false);
                left1 = drawn == 2 && Near(shot.Gdi.GetPixel(350 + vb0.Width / 2, 150 + vb0.Height / 2), 0, 0, 0) && Near(shot.Gdi.GetPixel(347, 150 + vb0.Height / 2), 0, 0, 0);
            }
            b.BackColor = Green; b.Refresh();
            for (int i = 0; i < 40 && !Near(shot.Gdi.GetPixel(350 + vb0.Width / 2, 150 + vb0.Height / 2), 30, 160, 60); i++) { Forms.Application.DoEvents(); Thread.Sleep(50); Pix.CaptureWindows(pair, shot); }
            shot.Clear(); Pix.CaptureWindows(pair, shot, false, false);
            Color fresh = shot.Gdi.GetPixel(350 + vb0.Width / 2, 150 + vb0.Height / 2), still = shot.Gdi.GetPixel(347, 150 + vb0.Height / 2);
            Line("a still window is not drawn each time", left1 && Near(fresh, 30, 160, 60) && Near(still, 0, 0, 0), "the changing one " + Rgb(fresh) + ", the still one " + Rgb(still));
            // at the unlock out of sight, beside every screen; in its noted place again once its screen is back
            Rectangle vb = Pix.Visible(b.Handle), at = vb;
            Pix.Snap trip = new Pix.Snap(); trip.Left = vb.X - 20; trip.Top = vb.Y - 30; trip.W = 640; trip.H = 400; trip.Wins.Add(Noted(b, 20, 30, vb));   // noted where it is
            int right = Forms.SystemInformation.VirtualScreen.Right;
            Pix.Away(trip);
            for (int i = 0; i < 20 && at.X < right; i++) { Forms.Application.DoEvents(); Thread.Sleep(50); at = Pix.Visible(b.Handle); }
            Rectangle away = at;
            int found = Pix.Rescue();   // as if the program had ended there: found at its next start, and onto a screen
            for (int i = 0; i < 20 && at.X >= right; i++) { Forms.Application.DoEvents(); Thread.Sleep(50); at = Pix.Visible(b.Handle); }
            Rectangle rescued = at;
            Pix.Home(trip);   // a little smaller at first
            for (int i = 0; i < 20 && at.Location != vb.Location; i++) { Forms.Application.DoEvents(); Thread.Sleep(50); at = Pix.Visible(b.Handle); }
            Rectangle home = at;
            Pix.Grow(trip.Wins[0], trip);
            for (int i = 0; i < 20 && at != vb; i++) { Forms.Application.DoEvents(); Thread.Sleep(50); at = Pix.Visible(b.Handle); }
            Line("at the unlock out of sight, then in its place again", away.X > right && away.Size == vb.Size && home.Location == vb.Location && home.Height == vb.Height - Pix.Less && at == vb,
                "away at " + away.X + "," + away.Y + ", back at " + at.X + "," + at.Y + ", noted " + vb.X + "," + vb.Y + ", height " + home.Height + ", then " + at.Height);
            Line("one left out of sight is brought back at the start", found >= 1 && rescued.Right <= right && rescued.Size == vb.Size, "found " + found + ", now at " + rescued.X + "," + rescued.Y);
            wa.W = va.Width - 40; wa.Hgt = va.Height - 30;   // as if Windows had resized it on another screen: it is asked for the noted size
            Pix.CaptureWindows(note, shot); Forms.Application.DoEvents();
            Rectangle now = Pix.Visible(a.Handle);
            Line("a window of another size is given back its size", now.Width == wa.W && now.Height == wa.Hgt, "now " + now.Width + "x" + now.Height + ", asked " + wa.W + "x" + wa.Hgt);
            wa.W = 200; wa.Hgt = 300; wa.Asked = 3;   // one that will not take its size: fitted into its place, proportions kept
            drawn = Pix.CaptureWindows(note, shot);
            Color fit = shot.Gdi.GetPixel(200, 215), outside = shot.Gdi.GetPixel(200, 60);
            Line("a window of another size is fitted into its place", drawn == 1 && Near(fit, 200, 100, 50) && Near(outside, 0, 0, 0), "inside " + Rgb(fit) + ", outside " + Rgb(outside));
            Pix.Place(wa); Rectangle was = Pix.Visible(a.Handle);
            a.SetBounds(300, 250, 200, 150); Forms.Application.DoEvents();   // as if Windows had moved it to another screen
            bool asked = Pix.Restore(wa, false); Rectangle back = Pix.Visible(a.Handle);
            for (int i = 0; i < 20 && back != was; i++) { Forms.Application.DoEvents(); Thread.Sleep(50); back = Pix.Visible(a.Handle); }
            Line("a window moved away is put back in its place", asked && back == was, "now " + back.X + "," + back.Y + " " + back.Width + "x" + back.Height + ", was " + was.X + "," + was.Y + " " + was.Width + "x" + was.Height);
            ShowWindow(a.Handle, 3); Forms.Application.DoEvents(); Pix.Place(wa);   // noted maximized
            Rectangle maxed = a.Bounds;
            ShowWindow(a.Handle, 4); Forms.Application.DoEvents(); a.Bounds = maxed;   // un-maximized during a lock, and in its place at the unlock, not maximized
            int detour = 0; EventHandler sized = (o, e) => { if (a.Width < maxed.Width) detour++; }; a.SizeChanged += sized;
            asked = Pix.Restore(wa, true);
            for (int i = 0; i < 20 && a.WindowState != Forms.FormWindowState.Maximized; i++) { Forms.Application.DoEvents(); Thread.Sleep(50); }
            Pix.Record(wa); a.SizeChanged -= sized;
            Pix.Win rec = Noted(a, 0, 0, maxed); Pix.Place(rec);   // Windows' record: un-maximized later, it goes to its own smaller place
            Line("a maximized window is maximized again, directly", asked && a.WindowState == Forms.FormWindowState.Maximized && detour == 0 && rec.place.normal.Is(wa.place.normal),
                a.WindowState + ", smaller on the way " + detour + " time(s), un-maximized place " + rec.place.normal.l + "," + rec.place.normal.t + " to " + rec.place.normal.r + "," + rec.place.normal.b);
            Pix.Snap z = new Pix.Snap(); z.Wins.Add(Noted(b, 0, 0, vb)); z.Wins.Add(wa);   // noted with the small window on top
            bool raised = Above(a.Handle, b.Handle);
            Pix.Restack(z.Wins, false); Forms.Application.DoEvents();
            Line("windows are stacked as they were again", Above(b.Handle, a.Handle), "the maximized one on top before: " + raised);
            b.TopMost = true; Pix.Restack(z.Wins, true); Forms.Application.DoEvents();   // below an always-on-top one: it must not become one
            Line("an ordinary window is not made always-on-top", (Pix.GetWindowLong(a.Handle, -20) & 8) == 0, "");
            b.TopMost = false;
            a.Close(); b.Close();
            Line("a closed window is left out", Pix.CaptureWindows(note, shot) == 0, "");
        }
        using (Forms.Form c = TestWindow(0, 0, 640, 400, Green, false)) {   // borderless, like a full-screen browser
            Settle(c);
            Rectangle vc = Pix.Visible(c.Handle);
            using (Frame shot = new Frame(vc.Width, vc.Height, Frame.Room)) {
                Pix.Snap note = new Pix.Snap(); note.W = vc.Width; note.H = vc.Height; note.Wins.Add(Noted(c, 0, 0, vc));
                Pix.Notice(shot, "under the window");   // something in the picture already: the window must cover all of it
                int drawn = Pix.CaptureWindows(note, shot);
                Color p1 = shot.Gdi.GetPixel(2, 2), p2 = shot.Gdi.GetPixel(vc.Width - 3, vc.Height - 3);
                Line("a window over the whole picture fills it", drawn == 1 && Near(p1, 30, 160, 60) && Near(p2, 30, 160, 60), "corners " + Rgb(p1) + " / " + Rgb(p2));
            }
        }
        UnlockTest();
        Pix.Snap s = Pix.Snapshot(null);
        Console.WriteLine("screen that would be kept".PadRight(52) + ": " + (s == null ? "none: the desktop has a single screen" : s.Device + " " + s.W + "x" + s.H + ", " + s.Wins.Count + " window(s) on it now"));
        Console.WriteLine("held by the helper now / PC locked".PadRight(52) + ": " + (Common.Taken() ?? "nothing") + " / " + Common.Locked());
        Console.WriteLine(failed == 0 ? "All checks passed." : failed + " check(s) FAILED.");
        return failed == 0 ? 0 : 1;
    }
}
