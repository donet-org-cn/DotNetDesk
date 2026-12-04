using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SimdSkia.Imaging;

namespace Remote.Host;

// This sign-in surface cannot access the physical screen, input devices or host clipboard.
internal sealed class InvitationPrompt(bool fixedPassword, CheckPassword verify, uint keyboardLayout = 0x409) : IDisposable
{
    internal const int Width = 320, Height = 168;
    private static readonly Lazy<byte[]> Artwork = new(LoadArtwork);
    private readonly char[] entered = new char[fixedPassword ? SavedPassword.MaxChars : 20];
    private readonly byte[] pixels = Artwork.Value.AsSpan((fixedPassword ? Height : 0) * Width * 4, Height * Width * 4).ToArray();
    private readonly PromptKeyboard keyboard = new(keyboardLayout);
    private int length, feedback;
    private bool selected, waiting, submitAfterPaste;
    internal byte[]? PastedDigest { get; private set; }
    internal InvitationState State { get; private set; } = InvitationState.Missing;

    private static byte[] LoadArtwork()
    {
        using var source = typeof(InvitationPrompt).Assembly.GetManifestResourceStream("Remote.Host.Invitation.png")!;
        using var png = new MemoryStream();
        source.CopyTo(png);
        using var image = PngCodec.Decode(png.ToArray());
        var bytes = image.CopyBytes();
        for (int i = 0; i < bytes.Length; i += 4) (bytes[i], bytes[i + 2]) = (bytes[i + 2], bytes[i]);
        return bytes;
    }

    internal ReadOnlySpan<byte> Draw()
    {
        var bgra = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan());
        for (int i = 0; i < 20; i++)
            for (int y = 94; y < 100; y++)
                bgra.Slice(y * Width + 27 + 13 * i, 6).Fill(i < length ? (selected ? 0xff65d7d1u : 0xffe8f1f0u) : 0xff000000u);
        int sourceY = feedback == 0 ? (fixedPassword ? Height : 0) + 116 : 2 * Height + (feedback - 1) * 24;
        Artwork.Value.AsSpan(sourceY * Width * 4, 24 * Width * 4).CopyTo(pixels.AsSpan(116 * Width * 4));
        return pixels;
    }

    internal void Input(ReadOnlySpan<HostInput> events, Func<bool>? requestPaste = null)
    {
        foreach (var e in events)
        {
            if (State != InvitationState.Missing) break;
            if (e.Type == 0) { keyboard.Sync(e.A); continue; }
            if (e.Type is not (HostInput.ScanCode or HostInput.Unicode)) continue;
            bool up = (e.Flags & 0x8000) != 0;
            if (e.Type == HostInput.ScanCode && keyboard.Modifier(e, up)) continue;
            if (up) continue;
            bool scan = e.Type == HostInput.ScanCode;
            if (scan && ((keyboard.Control && !keyboard.Alt && e.A == 0x2f) ||
                         (keyboard.Shift && (e.Flags & 0x100) != 0 && e.A == 0x52)))
            {
                if (!waiting) waiting = requestPaste?.Invoke() == true;
                feedback = waiting ? 1 : 2;
                continue;
            }
            if (scan && keyboard.Control && !keyboard.Alt && e.A == 0x1e)
            { selected = true; continue; }
            if (scan && ((keyboard.Control && !keyboard.Alt) || (keyboard.Alt && !keyboard.Control))) continue;
            if (scan && e.A == 1 || !scan && e.A == 27) { State = InvitationState.Invalid; break; }
            if (scan && e.A == 28 || !scan && e.A == 13)
            {
                if (waiting) submitAfterPaste = true; else if (feedback is not (2 or 3)) Submit();
                continue;
            }
            if (scan && e.A == 14 || !scan && e.A == 8)
            {
                waiting = submitAfterPaste = false; feedback = 0;
                if (selected) ClearSelection(); else if (length > 0) entered[--length] = '\0';
                continue;
            }
            Span<char> chars = keyboard.Characters;
            int count;
            if (scan) count = keyboard.Translate(e);
            else { chars[0] = (char)e.A; count = 1; }
            if (count > 0 && CanInsert(chars[..count]))
            {
                waiting = submitAfterPaste = false; feedback = 0;
                Insert(chars[..count]);
            }
        }
    }

    internal void Paste(ReadOnlySpan<byte> utf16)
    {
        if (!waiting || State != InvitationState.Missing) return;
        waiting = false;
        if ((utf16.Length & 1) == 0 && utf16.Length <= (SavedPassword.MaxChars + 4) * 2)
        {
            var chars = MemoryMarshal.Cast<byte, char>(utf16);
            if (!fixedPassword) chars = chars.Trim();
            if (CanInsert(chars))
            {
                Insert(chars); feedback = 0;
                PastedDigest = SHA256.HashData(utf16);
                if (submitAfterPaste) Submit();
                submitAfterPaste = false;
                return;
            }
        }
        feedback = 3; submitAfterPaste = false;
    }

    private bool CanInsert(ReadOnlySpan<char> chars)
    {
        if (chars.IsEmpty || chars.Length > entered.Length - (selected ? 0 : length)) return false;
        foreach (char ch in chars)
            if (char.IsControl(ch) || (!fixedPassword && !char.IsAsciiHexDigit(ch))) return false;
        return true;
    }

    private void Insert(ReadOnlySpan<char> chars)
    {
        if (selected) ClearSelection();
        chars.CopyTo(entered.AsSpan(length)); length += chars.Length;
    }
    private void ClearSelection() { entered.AsSpan(0, length).Clear(); length = 0; selected = false; }
    private void Submit() => State = verify(MemoryMarshal.AsBytes(entered.AsSpan(0, length)))
        ? InvitationState.Accepted : InvitationState.Invalid;
    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(entered.AsSpan()));
        keyboard.Characters.Clear();
    }
}
