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

    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc cb, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder sb, int max);

    public static string ClassOf(IntPtr h)
    {
        var sb = new StringBuilder(256);
        GetClassName(h, sb, sb.Capacity);
        return sb.ToString();
    }

    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h, uint flags);
    public static IntPtr GetAncestorRoot(IntPtr h) => h == IntPtr.Zero ? IntPtr.Zero : GetAncestor(h, 2);

    public static List<IntPtr> ChildWindows(IntPtr parent, string className)
    {
        var list = new List<IntPtr>();
        EnumChildWindows(parent, (h, _) =>
        {
            if (ClassOf(h).Equals(className, StringComparison.Ordinal)) list.Add(h);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    // Editor jaisi child window: Edit, RichEdit (Notepad: RichEditD2DPT), Scintilla.
    public static List<IntPtr> EditorChildren(IntPtr parent)
    {
        var list = new List<IntPtr>();
        EnumChildWindows(parent, (h, _) =>
        {
            var c = ClassOf(h);
            if (IsWindowVisible(h) && (c == "Edit" || c.StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase)
                || c.StartsWith("RICHEDIT", StringComparison.Ordinal) || c == "Scintilla"))
                list.Add(h);
            return true;
        }, IntPtr.Zero);
        return list;
    }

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


// Malik ka asli input kab aaya (hook se; agent ka inject kiya input nahi
// ginta). Foreground guard isi par chalta hai: malik haal me type/click kar
// raha ho to agent focus/asli mouse-keyboard na chhue.
public static class OwnerActivity
{
    private static long _lastTicks; // DateTime.UtcNow.Ticks, 0 = kabhi nahi dikha

    public static void Note() =>
        System.Threading.Interlocked.Exchange(ref _lastTicks, DateTime.UtcNow.Ticks);

    // Kitni der se malik shaant hai (ms); -1 = is session me dikha hi nahi.
    public static long IdleMs()
    {
        var t = System.Threading.Interlocked.Read(ref _lastTicks);
        return t == 0 ? -1 : (long)(DateTime.UtcNow - new DateTime(t, DateTimeKind.Utc)).TotalMilliseconds;
    }
}

// Background click/type: asli cursor hilaye bina, window ko seedha sandesh
// (PostMessage). Saade Win32 app maante hain. Chromium/Electron (Chrome,
// Edge, VS Code, Discord...) posted mouse/char ko andekha karte hain — unke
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
    private const uint WmChar = 0x0102, WmKeyDown = 0x0100, WmKeyUp = 0x0101;
    private const int VkReturn = 0x0D, VkTab = 0x09;

    public static string ClassName(IntPtr hWnd)
    {
        var sb = new System.Text.StringBuilder(128);
        GetClassName(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }

    public static bool IsChromium(IntPtr hWnd) =>
        ClassName(hWnd).StartsWith("Chrome_", StringComparison.Ordinal);

    // Screen coordinate par sabse gehri child window.
    public static IntPtr DeepestChild(IntPtr root, int screenX, int screenY)
    {
        var target = root;
        for (var depth = 0; depth < 12; depth++)
        {
            var local = new System.Drawing.Point(screenX, screenY);
            ScreenToClient(target, ref local);
            var child = ChildWindowFromPointEx(target, local, 0x0001 | 0x0004); // skip invisible+transparent
            if (child == IntPtr.Zero || child == target) break;
            target = child;
        }
        return target;
    }

    public static (bool Ok, string Why) Click(IntPtr root, int screenX, int screenY, bool right)
    {
        var r = ClickEx(root, screenX, screenY, right);
        return (r.Ok, r.Why);
    }

    // Virtual click: child handle par WM_LBUTTONDOWN/UP. Asli cursor nahi
    // hilta, focus nahi chhinta. Ok=true ka matlab sirf "sandesh gaya" hai —
    // asar hua ya nahi, bulane wala screen padh kar jaanche (verified).
    // v0.6.6: allowChromium = the click engine posts to the Chromium child
    // (Chrome_RenderWidgetHostHWND) with its own client coords and then
    // checks the screen itself; Chromium often ignores it, which the check
    // reports honestly.
    public static (bool Ok, string Why, string ChildClass) ClickEx(
        IntPtr root, int screenX, int screenY, bool right, bool allowChromium = false)
    {
        if (IsChromium(root) && !allowChromium)
            return (false, "Chromium/Electron window posted click nahi maanti", ClassName(root));
        var target = DeepestChild(root, screenX, screenY);
        if (IsChromium(target) && !allowChromium)
            return (false, "andar Chromium hissa hai — posted click nahi maanega", ClassName(target));
        var pt = new System.Drawing.Point(screenX, screenY);
        ScreenToClient(target, ref pt);
        var lp = (IntPtr)((pt.Y << 16) | (pt.X & 0xFFFF));
        var sent = PostMessage(target, WmMouseMove, IntPtr.Zero, lp);
        sent &= PostMessage(target, right ? WmRButtonDown : WmLButtonDown, (IntPtr)(right ? 2 : 1), lp);
        Thread.Sleep(Random.Shared.Next(60, 130)); // insaan jitni der dabana
        sent &= PostMessage(target, right ? WmRButtonUp : WmLButtonUp, IntPtr.Zero, lp);
        return sent
            ? (true, "", ClassName(target))
            : (false, "PostMessage Windows ne nahi liya (window band/elevated?)", ClassName(target));
    }

    // Virtual type: editor child (ya diya gaya child) par WM_CHAR har akshar.
    // Focus/cursor nahi chhinta. Posted ginti wapas; asar ki jaanch bulane
    // wala padh kar kare — yahan jhoothi safalta nahi.
    public static (bool Ok, string Why, string ChildClass, int Posted) TypeText(
        IntPtr root, string text, IntPtr childHint = default)
    {
        if (IsChromium(root))
            return (false, "Chromium/Electron window posted WM_CHAR nahi maanti", ClassName(root), 0);
        var target = childHint != IntPtr.Zero ? childHint
            : Native.EditorChildren(root).FirstOrDefault();
        if (target == IntPtr.Zero) target = root;
        if (IsChromium(target))
            return (false, "andar Chromium hissa hai — posted WM_CHAR nahi maanega", ClassName(target), 0);
        var posted = 0;
        foreach (var ch in text)
        {
            bool sent;
            if (ch == '\n' || ch == '\r')
            {
                sent = PostMessage(target, WmKeyDown, (IntPtr)VkReturn, (IntPtr)0x001C0001);
                sent &= PostMessage(target, WmChar, (IntPtr)'\r', (IntPtr)0x001C0001);
                sent &= PostMessage(target, WmKeyUp, (IntPtr)VkReturn, (IntPtr)(long)0xC01C0001);
            }
            else if (ch == '\t')
            {
                sent = PostMessage(target, WmKeyDown, (IntPtr)VkTab, (IntPtr)0x000F0001);
                sent &= PostMessage(target, WmChar, (IntPtr)'\t', (IntPtr)0x000F0001);
                sent &= PostMessage(target, WmKeyUp, (IntPtr)VkTab, (IntPtr)(long)0xC00F0001);
            }
            else
            {
                sent = PostMessage(target, WmChar, (IntPtr)ch, (IntPtr)1);
            }
            if (!sent) break;
            posted++;
            if (posted % 32 == 0) Thread.Sleep(5); // app ki kataar na bharo
        }
        return posted == text.Length
            ? (true, "", ClassName(target), posted)
            : (false, $"PostMessage beech me ruka ({posted}/{text.Length} akshar gaye)", ClassName(target), posted);
    }
}

// Background me app/file kholna — focus ek pal bhi na chhine.
// v0.6: file path Explorer (ShellExecute) ke raaste nahi kholte: Explorer naye
// app ko "saamne aane ki chhoot" deta tha (asli PC par Notepad saamne kooda).
// Ab association padh kar seedha CreateProcess(SW_SHOWNOACTIVATE). Phir bhi
// koi app saamne aaye to 40 ms ke andar malik ki window wapas, nayi window
// peeche (minimize nahi — taaki background me padhi ja sake). Nateeja imaandaar.
public static class QuietLaunch
{
    public sealed record Result(bool StayedBack, bool Stolen, long StolenMs, bool Restored, IntPtr NewWindow, string Method);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb; public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string? app, System.Text.StringBuilder cmd, IntPtr pa, IntPtr ta,
        bool inherit, uint flags, IntPtr env, string? dir, ref StartupInfo si, out ProcessInformation pi);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern uint AssocQueryString(uint flags, uint str, string assoc, string? extra, System.Text.StringBuilder? outp, ref uint len);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint f);

    // Exe + arguments: exe seedha; file ho to uske association ka command.
    public static (string? Exe, string Args) Resolve(string target)
    {
        var t = target.Trim().Trim('"');
        var ext = Path.GetExtension(t).ToLowerInvariant();
        if (ext is ".exe" or ".com") return (t, "");
        if (!File.Exists(t))
        {
            // Naam (notepad, calc): PATH me exe ho to wahi.
            var exe = t.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? t : t + ".exe";
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                try { var full = Path.Combine(dir.Trim(), exe); if (File.Exists(full)) return (full, ""); } catch { }
            }
            return (null, "");
        }
        uint len = 1024;
        var sb = new System.Text.StringBuilder((int)len);
        // ASSOCF_NOTRUNCATE=0x20, ASSOCSTR_COMMAND=1
        if (AssocQueryString(0x20, 1, ext, "open", sb, ref len) != 0) return (null, "");
        var cmd = sb.ToString();
        string exePath, rest;
        if (cmd.StartsWith("\""))
        {
            var end = cmd.IndexOf('"', 1);
            exePath = cmd[1..end]; rest = cmd[(end + 1)..];
        }
        else
        {
            var sp = cmd.IndexOf(' ');
            exePath = sp < 0 ? cmd : cmd[..sp]; rest = sp < 0 ? "" : cmd[sp..];
        }
        exePath = Environment.ExpandEnvironmentVariables(exePath);
        if (!File.Exists(exePath)) return (null, ""); // packaged/DelegateExecute: seedha nahi
        rest = rest.Contains("%1") ? rest.Replace("%1", t) : rest + $" \"{t}\"";
        rest = System.Text.RegularExpressions.Regex.Replace(rest, "%[\\*2-9lLiI]", "").Trim();
        return (exePath, rest);
    }

    private static bool StartNoActivate(string exe, string args)
    {
        var si = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>(), dwFlags = 0x1, wShowWindow = 4 }; // STARTF_USESHOWWINDOW, SW_SHOWNOACTIVATE
        var cmd = new System.Text.StringBuilder($"\"{exe}\" {args}");
        if (!CreateProcess(null, cmd, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, null, ref si, out var pi))
            return false;
        CloseHandle(pi.hThread); CloseHandle(pi.hProcess);
        return true;
    }

    public static Result Launch(string target)
    {
        var before = Native.GetForegroundWindow();
        var known = Native.VisibleWindows().Select(w => w.Handle).ToHashSet();
        var (exe, exeArgs) = Resolve(target);
        string method;
        if (exe != null && StartNoActivate(exe, exeArgs)) method = "createprocess-noactivate";
        else if (Native.ShellOpenNoActivate(target, showCmd: 4)) method = "shell-noactivate";
        else throw new CommandError("open_failed", $"\"{target}\" nahi khula");

        IntPtr fresh = IntPtr.Zero;
        var stolen = false;
        long stolenMs = 0;
        var restored = false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long stolenAt = -1;
        while (sw.ElapsedMilliseconds < 5000)
        {
            var fg = Native.GetForegroundWindow();
            if (before != IntPtr.Zero && fg != before && fg != IntPtr.Zero)
            {
                // Kisi ne focus liya. Naya window ho (ya malik ne khud badla?) —
                // sirf nayi window par hi haath; malik ki apni chaal nahi rokte.
                if (!known.Contains(fg))
                {
                    if (stolenAt < 0) stolenAt = sw.ElapsedMilliseconds;
                    stolen = true;
                    fresh = fg;
                    SetWindowPos(fg, new IntPtr(1), 0, 0, 0, 0, 0x0013); // HWND_BOTTOM, NOSIZE|NOMOVE|NOACTIVATE
                    restored = FocusGuard.Restore(before);
                    if (restored) stolenMs += sw.ElapsedMilliseconds - stolenAt;
                    stolenAt = -1;
                }
                else break; // malik ne khud dusri window li — usme dakhal nahi
            }
            if (fresh == IntPtr.Zero)
                fresh = Native.VisibleWindows().Select(w => w.Handle).FirstOrDefault(h => !known.Contains(h));
            // Nayi window aa gayi aur 1.5 s tak shaant: bas.
            if (fresh != IntPtr.Zero && sw.ElapsedMilliseconds > 1500 && !stolen) break;
            if (stolen && restored && sw.ElapsedMilliseconds > 2500) break;
            Thread.Sleep(40);
        }
        var stayed = Native.GetForegroundWindow() == before;
        return new Result(stayed, stolen, stolenMs, stolen && stayed, fresh, method);
    }
}

// Tile: window ko jagah par, bina activate kiye.
public static class WindowPlacer
{
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint f);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr h);

    public static void Place(IntPtr h, System.Drawing.Rectangle r)
    {
        if (Native.IsIconic(h) || IsZoomed(h)) ShowWindow(h, 4); // SW_SHOWNOACTIVATE (restore)
        SetWindowPos(h, IntPtr.Zero, r.X, r.Y, r.Width, r.Height, 0x0014); // NOZORDER|NOACTIVATE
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

    // Window saamne lao aur JAANCHO ki sach me aayi (900 ms tak). Jhootha
    // "saamne aa gayi" kabhi nahi.
    public static bool Bring(IntPtr target, int timeoutMs = 900)
    {
        if (target == IntPtr.Zero) return false;
        if (Native.IsIconic(target)) ShowWindow(target, 9); // SW_RESTORE
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            if (Native.GetForegroundWindow() == target) return true;
            Restore(target);
            if (Native.GetForegroundWindow() == target)
            {
                Thread.Sleep(120); // kuch app (aur malik) turant wapas le lete hain
                if (Native.GetForegroundWindow() == target) return true;
            }
            if (sw.ElapsedMilliseconds > timeoutMs) return false;
            Thread.Sleep(80);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int cmd);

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
