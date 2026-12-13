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

    public static bool ShellOpenNoActivate(string target)
    {
        var info = new ShellExecuteInfo
        {
            CbSize = Marshal.SizeOf<ShellExecuteInfo>(),
            Mask = 0x00000100, // SEE_MASK_NOASYNC
            File = target,
            Show = 4,          // SW_SHOWNOACTIVATE
        };
        return ShellExecuteEx(ref info);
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
