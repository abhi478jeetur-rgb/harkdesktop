using System.Runtime.InteropServices;

namespace HarkDesktop;

// Asli mouse/keyboard (SendInput). Pattern wala raasta pehle chalta hai
// (CommandHandler me); ye uska fallback hai.
public static class Input
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx, Dy;
        public uint MouseData, Flags, Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyInput
    {
        public ushort Vk, Scan;
        public uint Flags, Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyInput Key;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInput
    {
        public uint Type;
        public InputUnion Union;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, NativeInput[] inputs, int size);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);

    private const uint InputMouse = 0, InputKeyboard = 1;
    private const uint MouseLeftDown = 0x0002, MouseLeftUp = 0x0004;
    private const uint MouseRightDown = 0x0008, MouseRightUp = 0x0010;
    private const uint MouseWheel = 0x0800;
    private const uint KeyUp = 0x0002, KeyUnicode = 0x0004;

    private static void Send(params NativeInput[] inputs) =>
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeInput>());

    private static NativeInput Mouse(uint flags, uint data = 0) => new()
    {
        Type = InputMouse,
        Union = new InputUnion { Mouse = new MouseInput { Flags = flags, MouseData = data } },
    };

    private static NativeInput Key(ushort vk, bool up = false, ushort scan = 0, bool unicode = false) => new()
    {
        Type = InputKeyboard,
        Union = new InputUnion
        {
            Key = new KeyInput
            {
                Vk = vk,
                Scan = scan,
                Flags = (up ? KeyUp : 0) | (unicode ? KeyUnicode : 0),
            },
        },
    };

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out System.Drawing.Point p);

    // Asli click (sirf ijazat ke baad): click ke baad malik ka cursor wapas wahin.
    public static void Click(int x, int y, bool right = false)
    {
        GetCursorPos(out var before);
        SetCursorPos(x, y);
        Thread.Sleep(30);
        Send(Mouse(right ? MouseRightDown : MouseLeftDown));
        Thread.Sleep(Random.Shared.Next(55, 110));
        Send(Mouse(right ? MouseRightUp : MouseLeftUp));
        Thread.Sleep(40);
        SetCursorPos(before.X, before.Y);
    }

    public static void Wheel(int x, int y, int delta)
    {
        SetCursorPos(x, y);
        Send(Mouse(MouseWheel, unchecked((uint)delta)));
    }

    // Unicode type: Hindi/emoji bhi chalega, keyboard layout jo bhi ho.
    public static void TypeText(string text)
    {
        foreach (var ch in text)
        {
            if (ch == '\n') { PressCombo("enter"); continue; }
            Send(Key(0, scan: ch, unicode: true), Key(0, up: true, scan: ch, unicode: true));
        }
    }

    private static readonly Dictionary<string, ushort> Keys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["enter"] = 0x0D, ["tab"] = 0x09, ["esc"] = 0x1B, ["escape"] = 0x1B,
        ["space"] = 0x20, ["backspace"] = 0x08, ["delete"] = 0x2E, ["del"] = 0x2E,
        ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pagedown"] = 0x22,
        ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27,
        ["ctrl"] = 0x11, ["control"] = 0x11, ["alt"] = 0x12, ["shift"] = 0x10,
        ["win"] = 0x5B, ["insert"] = 0x2D,
        ["f1"] = 0x70, ["f2"] = 0x71, ["f3"] = 0x72, ["f4"] = 0x73,
        ["f5"] = 0x74, ["f6"] = 0x75, ["f7"] = 0x76, ["f8"] = 0x77,
        ["f9"] = 0x78, ["f10"] = 0x79, ["f11"] = 0x7A, ["f12"] = 0x7B,
    };

    // "enter", "ctrl+s", "alt+tab", "ctrl+shift+t"
    public static void PressCombo(string combo)
    {
        var parts = combo.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) throw new CommandError("bad_key", "key khaali hai");
        var vks = new List<ushort>();
        foreach (var part in parts)
        {
            if (Keys.TryGetValue(part, out var vk)) vks.Add(vk);
            else if (part.Length == 1) vks.Add((ushort)char.ToUpperInvariant(part[0]));
            else throw new CommandError("bad_key", $"ye key nahi pehchani: {part}");
        }
        foreach (var vk in vks) Send(Key(vk));
        Thread.Sleep(30);
        for (var i = vks.Count - 1; i >= 0; i--) Send(Key(vks[i], up: true));
    }
}

// Asli mouse/keyboard ek samay ek hi agent chalaye. Pehle do agent ke akshar
// aapas me ghul jaate the ("Parallel tttttttt", "Namaste gent 2 iiiii").
public static class InputGate
{
    public static readonly object Lock = new();
}
