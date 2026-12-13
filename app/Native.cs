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
