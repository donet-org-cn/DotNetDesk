using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Remote.Host;

internal sealed class ConsoleHandoffPanel : Expander, IDisposable
{
    private readonly Window window;
    private readonly CancellationToken lifetime;
    private readonly CheckBox onClose = new() { Content = "下次关闭外层 mstsc 时切换" };
    private readonly Button now = new() { Content = "立即切换并断开 mstsc" };
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap };
    private nint registeredWindow;
    private ConsoleHandoffRequest? armed;
    private bool disposed;

    internal ConsoleHandoffPanel(Window window, CancellationToken lifetime)
    {
        this.window = window;
        this.lifetime = lifetime;
        Header = "关闭外层 mstsc 后继续共享";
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
        onClose.IsCheckedChanged += (_, _) =>
        {
            armed = null;
            if (onClose.IsChecked != true) { message.Text = ""; return; }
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
                armed = new(WindowsConsoleHandoff.Prepare());
                message.Text = "已准备本次切换，可以关闭外层 mstsc。锁屏或结束协助会取消这次授权。";
            }
            catch (InvalidOperationException e) { onClose.IsChecked = false; message.Text = e.Message; }
        };
    }

    private nint SessionChange(nint hwnd, uint msg, nint wParam, nint lParam, ref bool handled)
    {
        const uint WmWtsSessionChange = 0x02b1;
        if (msg != WmWtsSessionChange || (uint)lParam != WindowsConsoleHandoff.CurrentSession || armed is not { } request)
            return 0;
        if (request.OnSessionChange(wParam) || request.Canceled)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (armed != request || disposed) return;
                if (request.Canceled)
                {
                    onClose.IsChecked = false;
                    message.Text = "Windows 的登录或锁定状态已改变，本次切换已取消。";
                }
                else _ = Move(request);
            });
        }
        return 0;
    }

    private async Task Move(ConsoleHandoffRequest? request)
    {
        if (disposed || lifetime.IsCancellationRequested || !IsEnabled) return;
        onClose.IsChecked = false;
        IsEnabled = false;
        message.Text = "正在将当前会话切换到物理屏幕…";
        try
        {
            await Task.Run(() =>
            {
                uint target = request?.Console ?? WindowsConsoleHandoff.Prepare();
                lifetime.ThrowIfCancellationRequested();
                WindowsConsoleHandoff.Transfer(target, afterDisconnect: request != null);
            }, lifetime);
            message.Text = "已切换。可用相同的协助地址和密码连接物理桌面。";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (InvalidOperationException e) { message.Text = e.Message; }
        finally { IsEnabled = !disposed; }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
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
