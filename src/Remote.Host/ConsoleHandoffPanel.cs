using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Remote.Host;

internal sealed class ConsoleHandoffPanel : Expander, IDisposable
{
    private readonly Window window;
    private readonly CancellationToken lifetime;
    private readonly Action<bool> savePreference;
    private readonly CheckBox onClose = new() { Content = "关闭外层 mstsc 时自动切换到物理屏幕" };
    private readonly Button now = new() { Content = "立即切换并断开 mstsc" };
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap };
    private nint registeredWindow;
    private ConsoleHandoffRequest? armed;
    private bool disposed, reverting, moving;

    internal ConsoleHandoffPanel(Window window, CancellationToken lifetime, bool enabled, Action<bool> savePreference)
    {
        this.window = window;
        this.lifetime = lifetime;
        this.savePreference = savePreference;
        Header = "关闭外层 mstsc 后继续共享";
        onClose.IsChecked = enabled;
        Content = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "切换会将当前桌面显示在被控电脑的物理屏幕上，现场人员可以看到并操作。若 Windows 在断开时自动锁屏，请选择立即切换。" },
                onClose, now, message
            }
        };
        now.Click += async (_, _) => await Move(null);
        onClose.IsCheckedChanged += (_, _) => ChangePreference();
        Arm();
    }

    private void ChangePreference()
    {
        if (reverting || disposed) return;
        bool enabled = onClose.IsChecked == true;
        try { savePreference(enabled); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            reverting = true;
            try { onClose.IsChecked = !enabled; }
            finally { reverting = false; }
            message.Text = "无法保存自动切换设置。" + e.Message;
            return;
        }
        armed?.Cancel();
        armed = null;
        if (enabled) Arm(); else message.Text = "自动切换已关闭。";
    }

    private void Arm(bool showUnavailable = true)
    {
        if (disposed || moving || lifetime.IsCancellationRequested || onClose.IsChecked != true) return;
        try
        {
            if (registeredWindow == 0)
            {
                nint handle = window.TryGetPlatformHandle()?.Handle ?? 0;
                if (handle == 0 || !WTSRegisterSessionNotification(handle, 0))
                    throw new InvalidOperationException("Windows 无法订阅当前会话的断开通知。可选择立即切换。");
                registeredWindow = handle;
                Win32Properties.AddWndProcHookCallback(window, SessionChange);
            }
            var prepared = new ConsoleHandoffRequest(WindowsConsoleHandoff.Prepare());
            armed?.Cancel();
            armed = prepared;
            message.Text = "自动切换已启用，可以关闭外层 mstsc。";
        }
        catch (InvalidOperationException e)
        {
            armed?.Cancel();
            armed = null;
            if (showUnavailable) message.Text = e.Message;
        }
    }

    private nint SessionChange(nint hwnd, uint msg, nint wParam, nint lParam, ref bool handled)
    {
        const uint WmWtsSessionChange = 0x02b1;
        if (msg != WmWtsSessionChange || (uint)lParam != WindowsConsoleHandoff.CurrentSession || disposed)
            return 0;
        var request = armed;
        if (request?.OnSessionChange(wParam) == true)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (armed == request && !request.Canceled) _ = Move(request);
            });
        }
        else if (wParam is 1 or 3 or 8 or 15) // Console/remote connect, unlock, or desktop ready.
            Dispatcher.UIThread.Post(() => Arm());
        else if (request?.Canceled == true)
            Dispatcher.UIThread.Post(() =>
            {
                if (armed != request || disposed || moving) return;
                armed = null;
                message.Text = "本次切换已取消。自动切换设置已保留，重新登录并解锁后会再次准备。";
            });
        return 0;
    }

    private async Task Move(ConsoleHandoffRequest? request)
    {
        if (disposed || lifetime.IsCancellationRequested || moving) return;
        moving = true;
        IsEnabled = false;
        message.Text = "正在将当前会话切换到物理屏幕…";
        try
        {
            await Task.Run(() =>
            {
                uint target = request?.Console ?? WindowsConsoleHandoff.Prepare();
                WindowsConsoleHandoff.Transfer(target, request, lifetime);
            }, lifetime);
            message.Text = "已切换。可用相同的协助地址和密码连接物理桌面。";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (InvalidOperationException e) { message.Text = e.Message; }
        finally
        {
            armed?.Cancel();
            armed = null;
            moving = false;
            IsEnabled = !disposed;
            Arm(showUnavailable: false);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        armed?.Cancel();
        armed = null;
        IsEnabled = false;
        if (registeredWindow == 0) return;
        Win32Properties.RemoveWndProcHookCallback(window, SessionChange);
        WTSUnRegisterSessionNotification(registeredWindow);
        registeredWindow = 0;
    }

    [DllImport("wtsapi32.dll")] private static extern bool WTSRegisterSessionNotification(nint hwnd, uint flags);
    [DllImport("wtsapi32.dll")] private static extern bool WTSUnRegisterSessionNotification(nint hwnd);
}
