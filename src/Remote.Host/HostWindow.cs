using System.Net;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Remote.Host;

internal sealed class HostWindow : Window
{
    private readonly ComboBox network = new() { MinWidth = 175 };
    private readonly TextBox port = new() { MaxLength = 5, Width = 76 }, limit = new() { MaxLength = 2, Width = 68 };
    private readonly CheckBox fixedMode = new() { Content = "使用固定连接密码" }, auto = new() { Content = "自动接受已验证的连接" };
    private readonly TextBox password = new() { PasswordChar = '●', MaxLength = SavedPassword.MaxChars };
    private readonly Button start = new() { Content = "开启协助" }, save = new() { Content = "保存设置" };
    private readonly SelectableTextBlock endpoint = new(), code = new(), fingerprint = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock status = Label("选择监听地址，然后开启协助。"), count = Label("");
    private readonly StackPanel settingsPanel = new() { Spacing = 8 }, details = new() { Spacing = 7, IsVisible = false },
        approvals = new() { Spacing = 8 };
    private readonly StackPanel passwordField, codeField;
    private readonly ObservableCollection<SharedDrive> drives = [];
    private readonly ComboBox drivePicker = new() { MinWidth = 205, PlaceholderText = "客户端尚未共享驱动器" };
    private readonly Button explorer = new() { Content = "在资源管理器中打开", IsEnabled = false };
    private readonly Button files = new() { Content = "文件传输…", IsEnabled = false };
    private readonly TextBlock driveStatus = Label("");
    private ExplorerDrives? explorerDrives;
    private readonly Dictionary<SharedDrive, SharedFilesWindow> fileWindows = [];
    private CancellationTokenSource? current;
    private HostSettings settings = new();
    private bool closed;

    private static bool Supported => OperatingSystem.IsLinux() || OperatingSystem.IsWindows();
    private static string OpenDriveLabel => OperatingSystem.IsLinux() ? "在文件管理器中打开" : "在资源管理器中打开";

    internal HostWindow(bool startOnOpen = false)
    {
        Title = "DotNetDesk 被控端"; Width = 510; Height = 650; MinWidth = 410; MinHeight = 410;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        try { settings = HostSettings.Load(HostSettings.LocalPath()); }
        catch (Exception e) when (SettingsError(e)) { status.Text = "无法读取已保存的设置。请检查并重新保存。"; }
        string[] addresses = Addresses();
        network.ItemsSource = addresses;
        network.SelectedItem = addresses.Contains(settings.Address) ? settings.Address : addresses[0];
        port.Text = settings.Port.ToString(); limit.Text = settings.MaxConnections.ToString();
        auto.IsChecked = settings.AutoAccept; fixedMode.IsChecked = settings.UseFixedPassword;
        passwordField = Group("账户 share 的固定密码", password);
        codeField = Group("账户 share 的一次性口令", code);
        UpdatePasswordField();
        fixedMode.IsCheckedChanged += (_, _) => UpdatePasswordField();
        start.IsEnabled = Supported;
        explorer.Content = OpenDriveLabel;
        if (!start.IsEnabled) status.Text = "屏幕协助支持 Windows 和 Linux X11 桌面。";
        if (startOnOpen && Supported) Opened += async (_, _) => await Listen();
        start.Click += async (_, _) =>
        {
            if (current is { } open)
            {
                start.IsEnabled = false; status.Text = "正在断开连接…"; open.Cancel(); return;
            }
            await Listen();
        };
        save.Click += async (_, _) =>
        {
            settingsPanel.IsEnabled = start.IsEnabled = save.IsEnabled = false;
            try { await SaveSettings(); status.Text = "设置已保存。"; }
            catch (Exception e) when (SettingsError(e)) { status.Text = "保存失败。" + e.Message; }
            finally { settingsPanel.IsEnabled = save.IsEnabled = true; start.IsEnabled = Supported; }
        };
        Closing += (_, e) =>
        {
            closed = true;
            if (current == null) return;
            e.Cancel = true; current.Cancel();
        };

        var controls = Row(Group("监听地址", network), Group("RDP 端口", port), Group("连接上限", limit));
        settingsPanel.Children.Add(controls); settingsPanel.Children.Add(fixedMode);
        settingsPanel.Children.Add(passwordField); settingsPanel.Children.Add(auto);
        details.Children.Add(count); details.Children.Add(Group("连接地址", endpoint)); details.Children.Add(codeField);
        details.Children.Add(Group("服务器 SHA-256 指纹", fingerprint));
        drivePicker.ItemsSource = drives;
        drivePicker.SelectionChanged += (_, _) => UpdateDrive();
        details.Children.Add(Group("客户端共享的驱动器", drivePicker));
        details.Children.Add(Row(explorer, files)); details.Children.Add(driveStatus);
        explorer.Click += async (_, _) =>
        {
            if (drivePicker.SelectedItem is not SharedDrive drive || explorerDrives is not { } mounts) return;
            explorer.IsEnabled = false;
            var result = await mounts.Retry(drive);
            if (closed || explorerDrives != mounts || drivePicker.SelectedItem != drive) return;
            UpdateDrive();
            if (result.Location == null || mounts.State(drive)?.Location != result.Location) return;
            try
            {
                if (OperatingSystem.IsLinux()) await LinuxNetworkDrive.Open(result.Location);
                else { using var process = Process.Start(new ProcessStartInfo(result.Location) { UseShellExecute = true }); }
            }
            catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException)
            { driveStatus.Text = $"无法打开共享盘。{e.Message}"; }
        };
        files.Click += (_, _) =>
        {
            if (drivePicker.SelectedItem is not SharedDrive drive) return;
            if (fileWindows.TryGetValue(drive, out var existing)) { existing.Activate(); return; }
            var window = new SharedFilesWindow(drive); fileWindows.Add(drive, window);
            window.Closed += (_, _) => fileWindows.Remove(drive); window.Show(this);
        };
        code.FontFamily = fingerprint.FontFamily = new FontFamily("Cascadia Mono, Consolas");
        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(22), Spacing = 12,
                Children = { new TextBlock { Text = "桌面协助", FontSize = 24, FontWeight = FontWeight.SemiBold },
                    Label(OperatingSystem.IsLinux() ? "共享当前用户的 X11 主屏。" : "共享当前登录用户的 Windows 主屏。"), settingsPanel, Row(start, save), approvals, status, details }
            }
        };
    }

    private void UpdateDrive()
    {
        var drive = drivePicker.SelectedItem as SharedDrive;
        var result = drive == null ? null : explorerDrives?.State(drive);
        files.IsEnabled = drive != null; explorer.IsEnabled = drive != null && result != null;
        explorer.Content = result?.Error == null ? OpenDriveLabel : "重试映射";
        if (OperatingSystem.IsLinux())
        {
            driveStatus.Text = drive == null ? "" : result?.Location != null ? "共享盘已挂载，可在文件管理器中浏览。" :
                result?.Error ?? "正在挂载共享盘…";
            return;
        }
        driveStatus.Text = drive == null ? "" : result?.Location is { } path ?
            (path.StartsWith(@"\\", StringComparison.Ordinal) ? "盘符已用完，可直接打开共享文件夹。" : $"此电脑中的共享盘　{path}") :
            result?.Error ?? "正在映射到此电脑…";
    }

    private void UpdatePasswordField()
    {
        passwordField.IsVisible = fixedMode.IsChecked == true;
        password.PlaceholderText = settings.Password == null ? "输入固定密码" : "密码已保存，留空沿用或输入新密码";
    }
    private static bool SettingsError(Exception e) => e is IOException or InvalidDataException or UnauthorizedAccessException
        or JsonException or CryptographicException or ArgumentException or System.Security.SecurityException;
    private static TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
    private static StackPanel Group(string name, Control control) => new() { Spacing = 3, Children = { Label(name), control } };
    private static StackPanel Row(params Control[] controls)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        foreach (var control in controls) panel.Children.Add(control);
        return panel;
    }
    private static string[] Addresses() => [IPAddress.Loopback.ToString(), .. NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(n => n.Address)
        .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
        .Select(a => a.ToString()).Distinct().Order()];

    private async Task SaveSettings()
    {
        if (network.SelectedItem is not string address || !int.TryParse(port.Text, out int number) || number is < 1 or > 65535)
            throw new ArgumentException("请选择本机地址并填写 1–65535 之间的端口。");
        if (!int.TryParse(limit.Text, out int max) || max is < 1 or > HostSettings.ConnectionLimit)
            throw new ArgumentException($"同时连接上限需为 1–{HostSettings.ConnectionLimit}。");
        bool useFixed = fixedMode.IsChecked == true;
        string? entered = useFixed ? password.Text : null;
        if (useFixed && string.IsNullOrEmpty(entered) && settings.Password == null)
            throw new ArgumentException("请先输入固定密码。");
        var updated = settings with { Address = address, Port = number, UseFixedPassword = useFixed,
            MaxConnections = max, AutoAccept = auto.IsChecked == true };
        settings = await Task.Run(() =>
        {
            if (!string.IsNullOrEmpty(entered)) updated = updated with { Password = SavedPassword.Create(entered) };
            updated.Save(HostSettings.LocalPath());
            return updated;
        });
        password.Text = ""; UpdatePasswordField();
    }

    private async Task Listen()
    {
        if (current != null) return;
        if (OperatingSystem.IsWindows() && !Environment.UserInteractive) { status.Text = "请在 Windows 的已登录交互会话中启动协助。"; return; }
        using var life = new CancellationTokenSource();
        current = life; settingsPanel.IsEnabled = save.IsEnabled = false; start.Content = "结束协助";
        status.Text = "正在开启协助…";
        void Post(Action action) => Dispatcher.UIThread.Post(() => { if (!closed && current == life && !life.IsCancellationRequested) action(); });
        var mounts = new ExplorerDrives(() => Post(UpdateDrive)); explorerDrives = mounts;
        ConsoleHandoffPanel? handoff = null;
        try
        {
            if (OperatingSystem.IsLinux()) LinuxDesktop.Verify();
            await SaveSettings();
            var ip = IPAddress.Parse(settings.Address);
            var identity = await Task.Run(() => HostIdentity.ForListener(ip, settings.UseFixedPassword), life.Token);
            life.Token.ThrowIfCancellationRequested();
            nint owner = TryGetPlatformHandle()?.Handle ?? 0;
            var input = new SharedHostInput();
            var clipboard = Clipboard;
            var server = new AssistanceServer(new(ip, settings.Port), identity, settings,
                request => OperatingSystem.IsLinux() ? new LinuxDesktop(request, clipboard, input) : new WindowsDesktop(request, owner, input),
                (drive, added) =>
                {
                    if (added) _ = mounts.Add(drive); else _ = mounts.Remove(drive);
                    Post(() =>
                    {
                        if (added) drives.Add(drive);
                        else { drives.Remove(drive); if (fileWindows.TryGetValue(drive, out var window)) window.Close(); }
                        if (drivePicker.SelectedItem == null && drives.Count != 0) drivePicker.SelectedIndex = 0;
                        UpdateDrive();
                    });
                });
            endpoint.Text = new IPEndPoint(ip, settings.Port).ToString(); fingerprint.Text = server.Fingerprint;
            codeField.IsVisible = !settings.UseFixedPassword; details.IsVisible = true;
            if (OperatingSystem.IsWindows())
            {
                handoff = new(this, life.Token, settings.AutoConsoleHandoff, enabled =>
                {
                    var updated = settings with { AutoConsoleHandoff = enabled };
                    updated.Save(HostSettings.LocalPath());
                    settings = updated;
                });
                details.Children.Insert(1, handoff);
            }
            status.Text = settings.UseFixedPassword ? "正在监听，使用固定密码。" : "正在监听，本次邀请有效期为 10 分钟。";
            await server.Run(Confirm, activity => Post(() =>
            {
                count.Text = $"已连接 {activity.Connected} / {settings.MaxConnections}　待接入 {activity.Pending}";
                code.Text = activity.Code ?? "";
                if (!activity.Accepting && !settings.UseFixedPassword) status.Text = "邀请已到期，已连接的客户端可以继续使用。";
            }), message => Post(() => status.Text = message), life.Token);
            status.Text = life.IsCancellationRequested ? "协助已结束。" : "本次邀请已结束。";
        }
        catch (OperationCanceledException) { status.Text = "协助已结束。"; }
        catch (Exception e) when (SettingsError(e) || e is SocketException or DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
        { status.Text = "无法开启协助。" + e.Message; if (OperatingSystem.IsLinux()) Console.Error.WriteLine(status.Text); }
        finally
        {
            if (handoff != null) { handoff.Dispose(); details.Children.Remove(handoff); }
            await mounts.DisposeAsync(); explorerDrives = null;
            current = null; Topmost = details.IsVisible = false; code.Text = fingerprint.Text = "";
            foreach (var window in fileWindows.Values.ToArray()) window.Close();
            drives.Clear();
            start.IsEnabled = settingsPanel.IsEnabled = save.IsEnabled = true; start.Content = "开启协助";
            if (closed) Close();
        }
    }

    private async Task<bool> Confirm(IPEndPoint source, CancellationToken token)
    {
        var choice = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var panel = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            var allow = new Button { Content = "允许这次协助" }; var deny = new Button { Content = "拒绝" };
            allow.Click += (_, _) => choice.TrySetResult(true); deny.Click += (_, _) => choice.TrySetResult(false);
            var card = Group($"来自 {source} 的连接已验证。允许共享主屏、键鼠、剪贴板和声音？", Row(allow, deny));
            approvals.Children.Add(card); Topmost = true;
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate(); deny.Focus(); return card;
        });
        try { return await choice.Task.WaitAsync(token).ConfigureAwait(false); }
        finally { await Dispatcher.UIThread.InvokeAsync(() => { approvals.Children.Remove(panel); Topmost = approvals.Children.Count != 0; }); }
    }
}
