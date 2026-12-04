using System.Text;

namespace Remote.Core;

public static class Keyboard
{
    private static readonly Dictionary<string, (int Scan, uint Symbol)> keys = MakeKeys();
    private static Dictionary<string, (int, uint)> MakeKeys()
    {
        var map = new Dictionary<string, (int, uint)>(StringComparer.Ordinal);
        void Row(string names, int scan, string symbols)
        {
            var parts = names.Split(' ');
            for (int i = 0; i < parts.Length; i++) map[parts[i]] = (scan + i, symbols[i]);
        }
        Row("Digit1 Digit2 Digit3 Digit4 Digit5 Digit6 Digit7 Digit8 Digit9 Digit0 Minus Equal", 2, "1234567890-=");
        Row("KeyQ KeyW KeyE KeyR KeyT KeyY KeyU KeyI KeyO KeyP BracketLeft BracketRight", 16, "qwertyuiop[]");
        Row("KeyA KeyS KeyD KeyF KeyG KeyH KeyJ KeyK KeyL Semicolon Quote Backquote", 30, "asdfghjkl;'\u0060");
        Row("KeyZ KeyX KeyC KeyV KeyB KeyN KeyM Comma Period Slash", 44, "zxcvbnm,./");
        (string Name, int Scan, uint Symbol)[] special = [
            ("Escape",1,0xff1b),("Backspace",14,0xff08),("Tab",15,0xff09),("Enter",28,0xff0d),
            ("ControlLeft",29,0xffe3),("ShiftLeft",42,0xffe1),("Backslash",43,92),("ShiftRight",54,0xffe2),
            ("AltLeft",56,0xffe9),("Space",57,32),("CapsLock",58,0xffe5),("NumLock",69,0xff7f),
            ("ScrollLock",70,0xff14),("ControlRight",0x11d,0xffe4),("AltRight",0x138,0xffea),
            ("Home",0x147,0xff50),("ArrowUp",0x148,0xff52),("PageUp",0x149,0xff55),("ArrowLeft",0x14b,0xff51),
            ("ArrowRight",0x14d,0xff53),("End",0x14f,0xff57),("ArrowDown",0x150,0xff54),("PageDown",0x151,0xff56),
            ("Insert",0x152,0xff63),("Delete",0x153,0xffff),("MetaLeft",0x15b,0xffeb),("MetaRight",0x15c,0xffec),
            ("ContextMenu",0x15d,0xff67),("NumpadEnter",0x11c,0xff8d),("NumpadDivide",0x135,0xffaf),
            ("NumpadMultiply",55,0xffaa),("NumpadSubtract",74,0xffad),("NumpadAdd",78,0xffab),
            ("NumpadDecimal",83,0xffae),("IntlBackslash",86,60),("PrintScreen",0x137,0xff61)];
        foreach (var k in special) map[k.Name] = (k.Scan, k.Symbol);
        int[] pad = [82, 79, 80, 81, 75, 76, 77, 71, 72, 73];
        for (int i = 0; i < 10; i++) map["Numpad" + i] = (pad[i], (uint)(0xffb0 + i));
        for (int i = 1; i <= 12; i++) map["F" + i] = (i < 11 ? 58 + i : 76 + i, (uint)(0xffbd + i));
        return map;
    }
    public static RemoteInput Key(string code, string? symbol, bool down)
    {
        var (scan, keysym) = keys.GetValueOrDefault(code);
        if (!string.IsNullOrEmpty(symbol) && Rune.TryGetRuneAt(symbol, 0, out var rune) && rune.Utf16SequenceLength == symbol.Length)
            keysym = rune.Value <= 255 ? (uint)rune.Value : 0x01000000u | (uint)rune.Value;
        return new(InputKind.Key, Code: scan, Down: down, Keysym: keysym);
    }
}
