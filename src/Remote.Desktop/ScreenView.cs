using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Remote.Core;

namespace Remote.Desktop;

internal sealed class ScreenView : Control
{
    private WriteableBitmap? image;
    private WriteableBitmap? pointerBitmap;
    private Cursor? pointerCursor;
    private readonly Dictionary<PhysicalKey, RemoteInput> pressed = [];
    private readonly HashSet<int> buttons = [];
    private (int X, int Y) last;
    private readonly HashSet<PhysicalKey> clipboardKeys = [];
    private readonly HashSet<PhysicalKey> suspendedModifiers = [];
    internal Func<RemoteSession, Task>? PasteLocal;
    internal RemoteSession? Session;
    internal bool NativePixels { get; private set; }
    internal void ShowNativePixels(bool native)
    {
        NativePixels = native;
        double dpi = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        MinWidth = native && image != null ? image.PixelSize.Width / dpi : 0;
        MinHeight = native && image != null ? image.PixelSize.Height / dpi : 0;
        InvalidateVisual();
    }
    internal ScreenView()
    {
        Focusable = true;
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
        LostFocus += (_, _) => ReleaseInputs();
        PointerCaptureLost += (_, _) => ReleaseButtons();
    }
    private Rect Destination()
    {
        if (image == null || Bounds.Width <= 0 || Bounds.Height <= 0) return default;
        var sz = image.PixelSize;
        double dpi = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        double scale = Math.Min(1 / dpi, Math.Min(Bounds.Width / sz.Width, Bounds.Height / sz.Height));
        double w = Math.Round(sz.Width * scale * dpi) / dpi, h = Math.Round(sz.Height * scale * dpi) / dpi;
        return new(Math.Round((Bounds.Width - w) * dpi / 2) / dpi, Math.Round((Bounds.Height - h) * dpi / 2) / dpi, w, h);
    }
    internal unsafe void Paint(FramePatch patch)
    {
        var size = new PixelSize(patch.DesktopWidth, patch.DesktopHeight);
        if (image?.PixelSize != size)
        {
            image?.Dispose();
            image = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Opaque);
            ShowNativePixels(NativePixels);
        }
        using (var fb = image.Lock())
            for (int y = 0; y < patch.Area.Height; y++)
            {
                var at = (byte*)fb.Address + (patch.Area.Y + y) * fb.RowBytes + patch.Area.X * 4;
                patch.Pixels.GetRowSpan(y).CopyTo(new Span<byte>(at, patch.Area.Width * 4));
            }
        InvalidateVisual();
    }
    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
        if (image != null) context.DrawImage(image, Destination());
    }
    internal unsafe void SetPointer(PointerImage pointer)
    {
        Cursor = null;
        pointerCursor?.Dispose(); pointerCursor = null;
        pointerBitmap?.Dispose(); pointerBitmap = null;
        if (pointer.Style == PointerStyle.Hidden) pointerCursor = new Cursor(StandardCursorType.None);
        if (pointer.Style == PointerStyle.Image)
        {
            pointerBitmap = new WriteableBitmap(new PixelSize(pointer.Width, pointer.Height), new Vector(96, 96),
                PixelFormat.Rgba8888, AlphaFormat.Unpremul);
            using (var fb = pointerBitmap.Lock())
                for (int y = 0; y < pointer.Height; y++)
                {
                    var line = pointer.Rgba.AsSpan(y * pointer.Width * 4, pointer.Width * 4);
                    line.CopyTo(new Span<byte>((byte*)fb.Address + y * fb.RowBytes, line.Length));
                }
            try { pointerCursor = new Cursor(pointerBitmap, new PixelPoint(pointer.HotX, pointer.HotY)); }
            catch (NotSupportedException) { pointerBitmap.Dispose(); pointerBitmap = null; }
        }
        Cursor = pointerCursor;
    }
    private bool Locate(PointerEventArgs e)
    {
        var dst = Destination();
        if (dst.Width <= 0 || image == null) return false;
        var pos = e.GetPosition(this); var size = image.PixelSize;
        last = (Math.Clamp((int)((pos.X - dst.X) * size.Width / dst.Width), 0, size.Width - 1),
            Math.Clamp((int)((pos.Y - dst.Y) * size.Height / dst.Height), 0, size.Height - 1));
        return dst.Contains(pos) || buttons.Count != 0;
    }
    private void Send(RemoteInput input)
    { try { Session?.Send(input); } catch (IOException) { Session?.Stop(); } }
    protected override void OnPointerMoved(PointerEventArgs e)
    { if (Locate(e)) Send(new(InputKind.Move, last.X, last.Y)); }
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!Locate(e)) return;
        Focus(); int b = Button(e.GetCurrentPoint(this).Properties.PointerUpdateKind);
        if (b < 0) return;
        RestoreModifiers();
        buttons.Add(b); e.Pointer.Capture(this);
        Send(new(InputKind.Button, last.X, last.Y, b, true)); e.Handled = true;
    }
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        Locate(e); int b = Button(e.GetCurrentPoint(this).Properties.PointerUpdateKind);
        if (buttons.Remove(b)) Send(new(InputKind.Button, last.X, last.Y, b));
        if (buttons.Count == 0) e.Pointer.Capture(null); e.Handled = true;
    }
    private static int Button(PointerUpdateKind k) => k switch
    {
        PointerUpdateKind.LeftButtonPressed or PointerUpdateKind.LeftButtonReleased => 0,
        PointerUpdateKind.MiddleButtonPressed or PointerUpdateKind.MiddleButtonReleased => 1,
        PointerUpdateKind.RightButtonPressed or PointerUpdateKind.RightButtonReleased => 2,
        _ => -1
    };
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (Locate(e) && e.Delta.Y != 0)
        { RestoreModifiers(); Send(new(InputKind.Wheel, last.X, last.Y, (int)Math.Clamp(e.Delta.Y * 120, -255, 255))); }
        e.Handled = true;
    }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        var shortcut = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.PhysicalKey is PhysicalKey.C or PhysicalKey.X or PhysicalKey.V && e.KeyModifiers == shortcut &&
            Session is { } session && PasteLocal != null)
        {
            e.Handled = true;
            if (!clipboardKeys.Add(e.PhysicalKey)) return;
            // The protocol sends the target OS's complete shortcut. Release the physical modifier
            // first and restore it on the next ordinary chord if the user is still holding it.
            foreach (var (physical, modifier) in pressed)
                if (physical is PhysicalKey.ControlLeft or PhysicalKey.ControlRight or PhysicalKey.MetaLeft or PhysicalKey.MetaRight &&
                    suspendedModifiers.Add(physical)) Send(modifier with { Down = false });
            if (e.PhysicalKey == PhysicalKey.V) _ = PasteLocal(session);
            else Send(new(e.PhysicalKey == PhysicalKey.C ? InputKind.Copy : InputKind.Cut));
            return;
        }
        RestoreModifiers();
        string code = e.PhysicalKey.ToString();
        if (code.Length == 1) code = "Key" + code;
        var key = Keyboard.Key(code, e.KeySymbol, true);
        if (key.Code != 0 || key.Keysym != 0) { pressed[e.PhysicalKey] = key; Send(key); e.Handled = true; }
    }
    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (clipboardKeys.Remove(e.PhysicalKey)) { e.Handled = true; return; }
        if (pressed.Remove(e.PhysicalKey, out var key))
        {
            if (!suspendedModifiers.Remove(e.PhysicalKey)) Send(key with { Down = false });
            e.Handled = true;
        }
    }
    private void RestoreModifiers()
    {
        foreach (var physical in suspendedModifiers) Send(pressed[physical]);
        suspendedModifiers.Clear();
    }
    private void ReleaseButtons()
    { foreach (int b in buttons) Send(new(InputKind.Button, last.X, last.Y, b)); buttons.Clear(); }
    private void ReleaseInputs()
    {
        foreach (var (physical, key) in pressed)
            if (!suspendedModifiers.Contains(physical)) Send(key with { Down = false });
        clipboardKeys.Clear(); suspendedModifiers.Clear(); pressed.Clear(); ReleaseButtons();
    }
    internal void Reset()
    {
        ReleaseInputs(); Session = null; image?.Dispose(); image = null;
        ShowNativePixels(false);
        Cursor = null; pointerCursor?.Dispose(); pointerCursor = null; pointerBitmap?.Dispose(); pointerBitmap = null;
        InvalidateVisual();
    }
}
