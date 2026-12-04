using System.Runtime.InteropServices;

namespace Remote.Host;

internal sealed class PromptKeyboard(uint layout)
{
    private readonly nint nativeLayout = InstalledLayout(layout);
    private readonly byte[] state = new byte[256];
    private readonly char[] characters = new char[8];
    internal Span<char> Characters => characters;
    internal bool Shift => state[0x10] != 0;
    internal bool Control => state[0x11] != 0;
    internal bool Alt => state[0x12] != 0;

    internal void Sync(int toggles)
    {
        state[0x14] = (byte)((toggles >> 2) & 1);
        state[0x90] = (byte)((toggles >> 1) & 1);
    }

    internal bool Modifier(HostInput e, bool up)
    {
        int key = e.A switch
        {
            0x2a => 0xa0, 0x36 => 0xa1, 0x1d => (e.Flags & 0x100) == 0 ? 0xa2 : 0xa3,
            0x38 => (e.Flags & 0x100) == 0 ? 0xa4 : 0xa5, 0x3a => 0x14, 0x45 => 0x90, _ => 0
        };
        if (key == 0) return false;
        if (key is 0x14 or 0x90) { if (!up) state[key] ^= 1; return true; }
        state[key] = up ? (byte)0 : (byte)0x80;
        int left = key & ~1;
        state[0x10 + (left - 0xa0) / 2] = (byte)(state[left] | state[left + 1]);
        return true;
    }

    internal int Translate(HostInput e)
    {
        if (e.A is < 1 or > 127) return 0;
        bool extended = (e.Flags & 0x100) != 0;
        if (nativeLayout != 0 && OperatingSystem.IsWindows())
        {
            uint scan = (uint)e.A, vk = MapVirtualKeyExW(scan | (extended ? 0xe000u : 0u), 3, nativeLayout);
            return vk == 0 ? 0 : Math.Max(0, ToUnicodeEx(vk, scan, state, characters, characters.Length, 0, nativeLayout));
        }
        if (extended && e.A != 0x35 || Control || Alt) return 0;
        bool upper = Shift != (state[0x14] != 0);
        char c = e.A switch
        {
            >= 0x02 and <= 0x0d => (Shift ? "!@#$%^&*()_+" : "1234567890-=")[e.A - 2],
            >= 0x10 and <= 0x19 => "qwertyuiop"[e.A - 0x10],
            >= 0x1e and <= 0x26 => "asdfghjkl"[e.A - 0x1e],
            >= 0x2c and <= 0x32 => "zxcvbnm"[e.A - 0x2c],
            0x1a => Shift ? '{' : '[', 0x1b => Shift ? '}' : ']', 0x27 => Shift ? ':' : ';',
            0x28 => Shift ? '"' : '\'', 0x29 => Shift ? '~' : (char)96, 0x2b => Shift ? '|' : '\\',
            0x33 => Shift ? '<' : ',', 0x34 => Shift ? '>' : '.', 0x35 => Shift && !extended ? '?' : '/',
            0x39 => ' ', 0x37 => '*', 0x4a => '-', 0x4e => '+',
            0x47 => '7', 0x48 => '8', 0x49 => '9', 0x4b => '4', 0x4c => '5', 0x4d => '6',
            0x4f => '1', 0x50 => '2', 0x51 => '3', 0x52 => '0', 0x53 => '.', _ => '\0'
        };
        if (c == 0) return 0;
        characters[0] = upper ? char.ToUpperInvariant(c) : c;
        return 1;
    }

    private static nint InstalledLayout(uint layout)
    {
        if (!OperatingSystem.IsWindows() || layout is 0 or 0x409) return 0;
        int count = GetKeyboardLayoutList(0, null);
        if (count is < 1 or > 256) return 0;
        var layouts = new nint[count];
        count = GetKeyboardLayoutList(count, layouts);
        foreach (var handle in layouts.AsSpan(0, count))
            if ((uint)handle == layout || (layout < 65536 && ((uint)handle & 0xffff) == layout)) return handle;
        return 0;
    }

    [DllImport("user32.dll")] private static extern int GetKeyboardLayoutList(int capacity, [Out] nint[]? layouts);
    [DllImport("user32.dll")] private static extern uint MapVirtualKeyExW(uint code, uint mode, nint layout);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int ToUnicodeEx(uint key, uint scan,
        byte[] state, [Out] char[] chars, int capacity, uint flags, nint layout);
}
