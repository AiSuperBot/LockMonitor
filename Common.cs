// Shared by both programs and compiled into each of them (see Build.ps1): the version, Windows' lock flag, what Windows
// says about handing a monitor to a program, screen numbers, the notes the two programs keep in the registry, and the log.
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

// shown in each file's Properties > Details; the agent also logs it at every start
[assembly: AssemblyProduct("LockMonitor")]
[assembly: AssemblyVersion("0.2.14")]
[assembly: AssemblyFileVersion("0.2.14")]

public static class Common {
    [DllImport("wtsapi32.dll")] static extern bool WTSQuerySessionInformation(IntPtr server, int session, int infoClass, out IntPtr buf, out int bytes);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr p);
    // Windows' own lock flag: WTSSessionInfoEx (25), SessionFlags at offset 16: 0 = locked, 1 = unlocked; -1 here = no
    // answer. Whether the input desktop can be opened is no test: Windows draws the lock-screen picture on the user's own
    // desktop (measured).
    public static int SessionFlag() {
        IntPtr p; int n;
        if (!WTSQuerySessionInformation(IntPtr.Zero, -1, 25, out p, out n)) return -1;
        int f = Marshal.ReadInt32(p, 16); WTSFreeMemory(p); return f;
    }
    // A definite answer; false when Windows cannot say: taking a screen takes a definite "locked".
    public static bool Locked() { return SessionFlag() == 0; }

    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo([In, Out] byte[] request);
    // A DisplayConfig device-info request: header (type, size, adapter LUID, target id); the rest is filled in by the
    // caller (a SET) or by Windows (a GET). Ask sends a GET: Windows' answer, or null.
    public static byte[] Request(int type, int size, uint lo, int hi, uint id) {
        byte[] r = new byte[size];
        BitConverter.GetBytes(type).CopyTo(r, 0); BitConverter.GetBytes(size).CopyTo(r, 4);
        BitConverter.GetBytes(lo).CopyTo(r, 8); BitConverter.GetBytes(hi).CopyTo(r, 12); BitConverter.GetBytes(id).CopyTo(r, 16);
        return r;
    }
    public static byte[] Ask(int type, int size, uint lo, int hi, uint id) { byte[] r = Request(type, size, lo, hi, id); return DisplayConfigGetDeviceInfo(r) == 0 ? r : null; }
    public static string Text(byte[] answer, int at, int bytes) {   // a zero-terminated WCHAR[] in an answer
        string s = Encoding.Unicode.GetString(answer, at, bytes); int z = s.IndexOf('\0'); return z >= 0 ? s.Substring(0, z) : s;
    }

    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint paths, [Out] byte[] pathArray, ref uint modes, [Out] byte[] modeArray, IntPtr topology);
    // Windows' list of display paths: 1 = all possible ones (QDC_ALL_PATHS), 2 = those of the desktop (QDC_ONLY_ACTIVE_PATHS).
    // DISPLAYCONFIG_PATH_INFO is 72 bytes: source adapter LUID at 0, source id at 8, target adapter LUID at 20, target id at 28.
    // Sized first and read then: when the screens change in between, Windows answers 122 (ERROR_INSUFFICIENT_BUFFER) and
    // its documentation says to ask again.
    public static byte[] Paths(uint which, out uint np) {
        for (int tries = 0; tries < 3; tries++) {
            uint nm;
            if (GetDisplayConfigBufferSizes(which, out np, out nm) != 0) break;
            byte[] paths = new byte[72 * np], modes = new byte[64 * nm];
            int rc = QueryDisplayConfig(which, ref np, paths, ref nm, modes, IntPtr.Zero);
            if (rc == 0) return paths;
            if (rc != 122) break;
        }
        np = 0; return new byte[0];
    }

    // The screens of the desktop: the \\.\DISPLAYn name of each path and the target behind it (a cloned screen has
    // several paths, so a name can come more than once).
    public struct Screen { public string Device; public uint Lo, Id; public int Hi; }
    public static List<Screen> Screens() {
        uint np; byte[] paths = Paths(2, out np);
        List<Screen> all = new List<Screen>();
        for (int i = 0; i < np; i++) {
            int o = 72 * i;
            byte[] a = Ask(1, 84, BitConverter.ToUInt32(paths, o), BitConverter.ToInt32(paths, o + 4), BitConverter.ToUInt32(paths, o + 8));   // DISPLAYCONFIG_SOURCE_DEVICE_NAME: WCHAR[32] at 20
            if (a == null) continue;
            Screen s; s.Device = Text(a, 20, 64); s.Lo = BitConverter.ToUInt32(paths, o + 20); s.Hi = BitConverter.ToInt32(paths, o + 24); s.Id = BitConverter.ToUInt32(paths, o + 28);
            all.Add(s);
        }
        return all;
    }

    // The monitor's own device path (DISPLAYCONFIG_TARGET_DEVICE_NAME: type 2, 420 bytes, the path at offset 164); "" if
    // there is no monitor. Measured in the test VM: it is the same after a restart, and Windows also gives it for a
    // screen that is off the desktop.
    public static string MonitorPath(uint lo, int hi, uint id) { byte[] a = Ask(2, 420, lo, hi, id); return a == null ? "" : Text(a, 164, 256); }

    // Where the screen named by a "Taken" note is now; returns the note's parts. Windows numbers the graphics adapters anew
    // at every start, so the adapter in a note that outlived a restart (the PC was restarted while locked) means nothing
    // any more: the screen is then found again by its monitor path, as the same target on whichever adapter answers with
    // that path. Measured in the test VM: without this, such a screen stayed off the desktop for good. Both programs go
    // through this: the agent too, or it would look for the screen under the old numbers.
    // off: whether it is off the desktop there now (see OffDesktop), asked on the way.
    public static string[] Address(string note, out uint lo, out int hi, out uint id) { bool? off; return Address(note, out lo, out hi, out id, out off); }
    public static string[] Address(string note, out uint lo, out int hi, out uint id, out bool? off) {
        string[] h = Parse(note, out lo, out hi, out id);
        off = OffDesktop(lo, hi, id);
        if (off != null || h.Length < 5 || h[4].Length == 0) return h;
        uint np; byte[] paths = Paths(1, out np); List<long> tried = new List<long>();   // a handful; a HashSet would load a library of its own
        for (int i = 0; i < np; i++) {   // every adapter shows up in the list of all paths, even when its screen itself is hidden from it
            long luid = BitConverter.ToInt64(paths, 72 * i);
            if (tried.Contains(luid)) continue;
            tried.Add(luid);
            if (MonitorPath((uint)luid, (int)(luid >> 32), id) == h[4]) { lo = (uint)luid; hi = (int)(luid >> 32); off = OffDesktop(lo, hi, id); break; }
        }
        return h;
    }

    // What Windows says about handing a monitor to a program (GET_MONITOR_SPECIALIZATION = 12, 24 bytes): bit 0 = it is
    // off the desktop now, bit 1 = possible for this monitor, bit 2 = possible on this Windows. null = no answer: the
    // monitor is not connected, the adapter numbers in the request are from before a restart, or this is Windows 10,
    // which does not know the request (error 87 at any size; measured on 19045).
    public static uint? Specialization(uint lo, int hi, uint id) { byte[] a = Ask(12, 24, lo, hi, id); return a == null ? (uint?)null : BitConverter.ToUInt32(a, 20); }
    // The report on a monitor that Windows' own Settings reads (type -7, undocumented, 940 bytes on Windows 10 19045 and
    // Windows 11 26100): the monitor's ID at offset 20, and bit 8 of the value at offset 588 = off the desktop (measured
    // on both, also for a monitor taken off the desktop and then unplugged and plugged in again). null = not connected.
    public static byte[] Report(uint lo, int hi, uint id) { return Ask(-7, 940, lo, hi, id); }
    public static bool? OffDesktop(uint lo, int hi, uint id) {
        uint? f = Specialization(lo, hi, id);
        if (f == null) { byte[] r = Report(lo, hi, id); if (r != null) f = (BitConverter.ToUInt32(r, 588) >> 8) & 1; }   // Windows 10
        return f == null ? (bool?)null : (f & 1) != 0;
    }
    // the same for the screen of a "Taken" note, wherever it is now (see Address)
    public static bool? OffDesktop(string note) { uint lo, id; int hi; bool? off; Address(note, out lo, out hi, out id, out off); return off; }
    // The same, to be asked again and again while a monitor is away, for hours maybe: under the note's own numbers.
    // Wherever it is now every 30th time only: that search goes through the list of all possible paths, which Microsoft's
    // documentation calls very expensive to compute. Every third time when Windows knows no graphics adapter of that number
    // any more (4 = its name): the PC, or the adapter alone, was restarted, and the monitor is found in no other way then
    // (found in review: it was up to half a minute late).
    static int asked;
    public static bool? OffDesktopYet(string note) {
        uint lo, id; int hi; Parse(note, out lo, out hi, out id);
        bool? off = OffDesktop(lo, hi, id);
        return off == null && asked++ % (Ask(4, 276, lo, hi, 0) == null ? 3 : 30) == 0 ? OffDesktop(note) : off;
    }
    public static string Describe(uint lo, int hi, uint id) {
        uint? f = Specialization(lo, hi, id);
        if (f != null) return "off the desktop: " + Yes(f, 1) + "; can be handed to a program: this monitor " + Yes(f, 2) + ", this Windows " + Yes(f, 4);
        byte[] r = Report(lo, hi, id);   // Windows 10
        return r == null ? "unknown" : "off the desktop: " + Yes(BitConverter.ToUInt32(r, 588), 0x100) + " (Windows 10 report)";
    }
    static string Yes(uint? f, uint bit) { return (f & bit) != 0 ? "yes" : "no"; }

    // \\.\DISPLAY3 -> 3; -1 for a name that does not end in a number
    public static int Number(string device) {
        int p = device.Length; while (p > 0 && char.IsDigit(device[p - 1])) p--;
        int n; return int.TryParse(device.Substring(p), out n) ? n : -1;
    }

    // The notes in HKLM\SOFTWARE\LockMonitor, where only administrators can write. "Taken": the screen the helper holds
    // off the desktop right now, as "adapterLow|adapterHigh|target|device|monitor path". "Keep": the one monitor it ever
    // takes. "Check": left by the setup during its live test.
    public static RegistryKey Notes(bool write) {
        using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            return write ? hklm.CreateSubKey(@"SOFTWARE\LockMonitor") : hklm.OpenSubKey(@"SOFTWARE\LockMonitor");
    }
    public static object Note(string name) { using (RegistryKey k = Notes(false)) return k == null ? null : k.GetValue(name); }
    // The note looked at most by far (every 10 ms at the start of a lock, at every look while waiting), so without .NET's
    // objects for keys: one call that opens the key, reads and closes it. Not a key kept open: deleted and made again (the
    // setup), it would show no note for ever, and .NET reports that like a note that is not there.
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern int RegGetValue(IntPtr root, string key, string name, int kind, IntPtr type, [Out] char[] text, ref int bytes);
    [ThreadStatic] static char[] text;
    public static string Taken() {
        if (text == null) text = new char[1024];   // several times the longest note
        int bytes = 2 * text.Length;
        // HKEY_LOCAL_MACHINE; 2 = a text, which then always ends with a zero; 0x10000 = the 64-bit registry, as in Notes
        if (RegGetValue(new IntPtr(unchecked((int)0x80000002)), @"SOFTWARE\LockMonitor", "Taken", 0x10002, IntPtr.Zero, text, ref bytes) != 0) return null;
        return new string(text, 0, Array.IndexOf(text, '\0'));
    }
    // The parts of a "Taken" note, and its screen's adapter and target as numbers.
    public static string[] Parse(string note, out uint lo, out int hi, out uint id) {
        string[] h = note.Split('|'); lo = uint.Parse(h[0]); hi = int.Parse(h[1]); id = uint.Parse(h[2]); return h;
    }

    // One line with the time in front; the file keeps its newer half when it passes 256 KB. A log that cannot be written
    // must never stop the work it reports on.
    public static void Log(string file, string m) {
        try {
            FileInfo f = new FileInfo(file);
            if (f.Exists && f.Length > 262144) { string[] all = File.ReadAllLines(file); File.WriteAllLines(file, new List<string>(all).GetRange(all.Length / 2, all.Length - all.Length / 2)); }
            File.AppendAllText(file, DateTime.Now.ToString("s") + " " + m + Environment.NewLine);
        } catch (Exception) { }
    }
}
