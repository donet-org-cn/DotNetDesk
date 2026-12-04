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
    internal RemoteSession? Session;
    internal ScreenView()
    {
        Focusable = true;
        LostFocus += (_, _) => ReleaseInputs();
        PointerCaptureLost += (_, _) => ReleaseButtons();
    }
    private Rect Destination()
    {
        if (image == null || Bounds.Width <= 0 || Bounds.Height <= 0) return default;
        var sz = image.PixelSize;
        double scale = Math.Min(Bounds.Width / sz.Width, Bounds.Height / sz.Height);
        double w = sz.Width * scale, h = sz.Height * scale;
        return new((Bounds.Width - w) / 2, (Bounds.Height - h) / 2, w, h);
    }
    internal unsafe void Paint(FramePatch patch)
    {
        var size = new PixelSize(patch.DesktopWidth, patch.DesktopHeight);
        if (image?.PixelSize != size)
        {
            image?.Dispose();
            image = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Opaque);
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
        if (Locate(e) && e.Delta.Y != 0) Send(new(InputKind.Wheel, last.X, last.Y, (int)Math.Clamp(e.Delta.Y * 120, -255, 255)));
        e.Handled = true;
    }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        string code = e.PhysicalKey.ToString();
        if (code.Length == 1) code = "Key" + code;
        var key = Keyboard.Key(code, e.KeySymbol, true);
        if (key.Code != 0 || key.Keysym != 0) { pressed[e.PhysicalKey] = key; Send(key); e.Handled = true; }
    }
    protected override void OnKeyUp(KeyEventArgs e)
    { if (pressed.Remove(e.PhysicalKey, out var key)) { Send(key with { Down = false }); e.Handled = true; } }
    private void ReleaseButtons()
    { foreach (int b in buttons) Send(new(InputKind.Button, last.X, last.Y, b)); buttons.Clear(); }
    private void ReleaseInputs()
    { foreach (var key in pressed.Values) Send(key with { Down = false }); pressed.Clear(); ReleaseButtons(); }
    internal void Reset()
    {
        ReleaseInputs(); Session = null; image?.Dispose(); image = null;
        Cursor = null; pointerCursor?.Dispose(); pointerCursor = null; pointerBitmap?.Dispose(); pointerBitmap = null;
        InvalidateVisual();
    }
}
