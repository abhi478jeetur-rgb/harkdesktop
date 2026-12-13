using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace HarkDesktop;

// Windows ki chhoti jaanchaen: saamne wali window, lock screen, UAC,
// admin app. Jhoothi safalta kabhi nahi — seema mile to saaf code do.
public static class Native
{
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr hDesktop);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    public static string WindowTitle(IntPtr hWnd)
    {
        var sb = new StringBuilder(512);
        GetWindowText(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }

    public static (uint Pid, string Process) WindowProcess(IntPtr hWnd)
    {
        GetWindowThreadProcessId(hWnd, out var pid);
        string name = "";
        try { name = Process.GetProcessById((int)pid).ProcessName; } catch { }
        return (pid, name);
    }

    // Lock screen / UAC secure desktop par input desktop khulta nahi.
    public static bool IsLocked()
    {
        var desk = OpenInputDesktop(0, false, 0x0100); // DESKTOP_READOBJECTS
        if (desk == IntPtr.Zero) return true;
        CloseDesktop(desk);
        return false;
    }

    // Admin (elevated) process aam user ko khulta nahi — UIPI ki deewaar.
    public static bool IsElevated(uint pid)
    {
        if (pid == (uint)Environment.ProcessId) return false;
        var handle = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (handle == IntPtr.Zero) return Marshal.GetLastWin32Error() == 5; // ACCESS_DENIED
        CloseHandle(handle);
        return false;
    }

    // Type ke nishaan ke liye caret (likhne wali jagah) ka pata.
    // Na mile to false — nishaan element ke beech me lagega.
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public uint CbSize, Flags;
        public IntPtr HwndActive, HwndFocus, HwndCapture, HwndMenuOwner,
            HwndMoveSize, HwndCaret;
        public Rect RcCaret;
    }

    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hWnd, ref System.Drawing.Point point);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out System.Drawing.Point point);

    public static bool TryGetCaretPoint(out System.Drawing.Point point)
    {
        point = System.Drawing.Point.Empty;
        var foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero) return false;
        var threadId = GetWindowThreadProcessId(foreground, out _);
        var info = new GuiThreadInfo { CbSize = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        if (!GetGUIThreadInfo(threadId, ref info)) return false;
        if (info.HwndCaret == IntPtr.Zero || info.RcCaret.Bottom <= info.RcCaret.Top)
            return false;
        point = new System.Drawing.Point(info.RcCaret.Left, info.RcCaret.Top);
        return ClientToScreen(info.HwndCaret, ref point);
    }

    public static System.Drawing.Point CursorPoint()
    {
        GetCursorPos(out var point);
        return point;
    }

    // Background me app kholo: window dikhe par focus na chhine
    // (SW_SHOWNOACTIVATE). Har app maanta nahi — kuch phir bhi
    // saamne aa jate hain, ye Windows ki seema hai.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellExecuteInfo
    {
        public int CbSize;
        public uint Mask;
        public IntPtr Hwnd;
        public string? Verb;
        public string? File;
        public string? Parameters;
        public string? Directory;
        public int Show;
        public IntPtr InstApp;
        public IntPtr IdList;
        public string? Class;
        public IntPtr ClassKey;
        public uint HotKey;
        public IntPtr Icon;
        public IntPtr Process;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ShellExecuteEx(ref ShellExecuteInfo info);

    public static bool ShellOpenNoActivate(string target, int showCmd = 4)
    {
        var info = new ShellExecuteInfo
        {
            CbSize = Marshal.SizeOf<ShellExecuteInfo>(),
            Mask = 0x00000100, // SEE_MASK_NOASYNC
            File = target,
            Show = showCmd,    // 4 SW_SHOWNOACTIVATE, 7 SW_SHOWMINNOACTIVE
        };
        return ShellExecuteEx(ref info);
    }

    [StructLayout(LayoutKind.Sequential)] private struct WinRect { public int L, T, R, B; }
    [DllImport("user32.dll", EntryPoint = "GetWindowRect")] private static extern bool GetWindowRectRaw(IntPtr h, out WinRect r);
    public static bool GetWindowRectPublic(IntPtr h, out System.Drawing.Rectangle rect)
    {
        var ok = GetWindowRectRaw(h, out var r);
        rect = System.Drawing.Rectangle.FromLTRB(r.L, r.T, r.R, r.B);
        return ok;
    }

    // Background window ki tasveer bina saamne laye (PrintWindow).
    // Kuch app (game/hardware-accelerated) khaali tasveer dete hain.
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);

    public static System.Drawing.Bitmap? PrintWindowBitmap(IntPtr hWnd)
    {
        if (!GetWindowRect(hWnd, out var rect)) return null;
        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0) return null;
        var bitmap = new System.Drawing.Bitmap(width, height);
        using var g = System.Drawing.Graphics.FromImage(bitmap);
        var hdc = g.GetHdc();
        try
        {
            // PW_RENDERFULLCONTENT = 2: DirectComposition wali window bhi aaye.
            if (!PrintWindow(hWnd, hdc, 2)) { bitmap.Dispose(); return null; }
        }
        finally { g.ReleaseHdc(hdc); }
        return bitmap;
    }

    public sealed record WindowInfo(IntPtr Handle, string Title, string Process, uint Pid);

    public static List<WindowInfo> VisibleWindows()
    {
        var list = new List<WindowInfo>();
        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            var title = WindowTitle(hWnd);
            if (title.Length == 0) return true;
            var (pid, process) = WindowProcess(hWnd);
            list.Add(new WindowInfo(hWnd, title, process, pid));
            return true;
        }, IntPtr.Zero);
        return list;
    }
}

// Banking / password-manager par haath band. Process naam pakka sanket hai;
// title me sirf mazboot shabd (bank naam) — aam "password" shabd par rok
// nahi, warna har login page ruk jayega; password field ki raksha alag hai.
public static class Guard
{
    private static readonly string[] BlockedProcesses =
    {
        "keepass", "keepassxc", "1password", "bitwarden", "lastpass",
        "dashlane", "nordpass", "protonpass", "enpass", "roboform",
        "msmpeng", "securityhealthhost", "credentialuibroker",
    };

    private static readonly string[] BlockedTitleWords =
    {
        "windows security", "credential manager", "1password", "bitwarden",
        "keepass", "lastpass", "dashlane",
    };

    public static bool IsBlocked(string process, string title)
    {
        var p = process.ToLowerInvariant();
        if (BlockedProcesses.Any(b => p.Contains(b))) return true;
        var t = title.ToLowerInvariant();
        return BlockedTitleWords.Any(w => t.Contains(w));
    }

    public static bool IsUac(string process) =>
        process.Equals("consent", StringComparison.OrdinalIgnoreCase);
}

public sealed class CommandError : Exception
{
    public string Code { get; }
    public CommandError(string code, string message) : base(message) => Code = code;
}

// Background click: asli cursor hilaye bina, window ko seedha sandesh
// (PostMessage). Saade Win32 app maante hain. Chromium/Electron (Chrome,
// Edge, VS Code, Discord...) posted mouse ko andekha karte hain — unke
// liye ye jaan-boojh kar mana karta hai, jhoothi safalta nahi.
public static class BackgroundInput
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr ChildWindowFromPointEx(IntPtr parent, System.Drawing.Point pt, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hWnd, ref System.Drawing.Point pt);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder name, int max);

    private const uint WmMouseMove = 0x0200, WmLButtonDown = 0x0201, WmLButtonUp = 0x0202;
    private const uint WmRButtonDown = 0x0204, WmRButtonUp = 0x0205;

    public static string ClassName(IntPtr hWnd)
    {
        var sb = new System.Text.StringBuilder(128);
        GetClassName(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }

    public static bool IsChromium(IntPtr hWnd) =>
        ClassName(hWnd).StartsWith("Chrome_", StringComparison.Ordinal);

    // Screen coordinate par, sabse gehri child window ko.
    public static (bool Ok, string Why) Click(IntPtr root, int screenX, int screenY, bool right)
    {
        if (IsChromium(root))
            return (false, "Chromium/Electron window posted click nahi maanti");
        var target = root;
        for (var depth = 0; depth < 12; depth++)
        {
            var local = new System.Drawing.Point(screenX, screenY);
            ScreenToClient(target, ref local);
            var child = ChildWindowFromPointEx(target, local, 0x0001 | 0x0004); // skip invisible+transparent
            if (child == IntPtr.Zero || child == target) break;
            target = child;
        }
        if (IsChromium(target))
            return (false, "andar Chromium hissa hai — posted click nahi maanega");
        var pt = new System.Drawing.Point(screenX, screenY);
        ScreenToClient(target, ref pt);
        var lp = (IntPtr)((pt.Y << 16) | (pt.X & 0xFFFF));
        PostMessage(target, WmMouseMove, IntPtr.Zero, lp);
        PostMessage(target, right ? WmRButtonDown : WmLButtonDown, (IntPtr)(right ? 2 : 1), lp);
        Thread.Sleep(Random.Shared.Next(60, 130)); // insaan jitni der dabana
        PostMessage(target, right ? WmRButtonUp : WmLButtonUp, IntPtr.Zero, lp);
        return (true, "");
    }
}

// Background me app kholna — aur agar app phir bhi saamne aa jaye to use
// peeche bhej kar malik ki window wapas. Nateeja imaandaar: kya hua wahi.
public static class QuietLaunch
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int cmd);

    public static (bool StayedBack, bool Restored, IntPtr NewWindow) Launch(string target)
    {
        var before = Native.GetForegroundWindow();
        var known = Native.VisibleWindows().Select(w => w.Handle).ToHashSet();
        if (!Native.ShellOpenNoActivate(target, showCmd: 7)) // SW_SHOWMINNOACTIVE
            throw new CommandError("open_failed", $"\"{target}\" nahi khula");
        IntPtr fresh = IntPtr.Zero;
        var restored = false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 4000)
        {
            Thread.Sleep(150);
            fresh = Native.VisibleWindows().Select(w => w.Handle)
                .FirstOrDefault(h => !known.Contains(h));
            var fg = Native.GetForegroundWindow();
            if (fg != before && before != IntPtr.Zero && fg != IntPtr.Zero && !known.Contains(fg))
            {
                // Nayi window ne focus chheena: use minimize karo — Windows
                // pichli (malik ki) window ko wapas active karta hai.
                ShowWindow(fg, 7); // SW_SHOWMINNOACTIVE
                Thread.Sleep(120);
                if (Native.GetForegroundWindow() != before) ShowWindow(fg, 6); // SW_MINIMIZE
                Thread.Sleep(150);
                restored = Native.GetForegroundWindow() == before;
                fresh = fg;
                break;
            }
            if (fresh != IntPtr.Zero && sw.ElapsedMilliseconds > 1500) break;
        }
        var stayed = Native.GetForegroundWindow() == before;
        return (stayed, restored, fresh);
    }
}

// Kuch app pattern (Invoke) par bhi khud ko saamne le aate hain. Tab malik
// ki pichli window wapas: foreground thread se input jod kar (AttachThreadInput)
// SetForegroundWindow — Windows ka maana hua tareeka, koi nakli keypress nahi.
public static class FocusGuard
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr pid);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    public static bool Restore(IntPtr previous)
    {
        if (previous == IntPtr.Zero) return false;
        var now = Native.GetForegroundWindow();
        if (now == previous) return true;
        var me = GetCurrentThreadId();
        var fgThread = GetWindowThreadProcessId(now, IntPtr.Zero);
        var attached = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
        try
        {
            BringWindowToTop(previous);
            Native.SetForegroundWindow(previous);
        }
        finally
        {
            if (attached) AttachThreadInput(me, fgThread, false);
        }
        Thread.Sleep(80);
        return Native.GetForegroundWindow() == previous;
    }
}
