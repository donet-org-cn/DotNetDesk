using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Remote.Core;

namespace Remote.Desktop;

internal sealed partial class SessionWindow : Window
{
    private readonly ComboBox protocol = new() { ItemsSource = new[] { "RDP", "VNC" }, SelectedIndex = 0 };
    private readonly TextBox host = new() { PlaceholderText = "主机名或 IP 地址" }, port = new() { Text = "3389" };
    private readonly TextBox user = new() { PlaceholderText = @"计算机名\用户名 或 域\用户名" }, password = new() { PasswordChar = '●' };
    private readonly TextBox pin = new() { PlaceholderText = "可选，固定证书或 VNC 公钥指纹" };
    private readonly TextBox folder = new() { PlaceholderText = "未共享目录" };
    private readonly CheckBox write = new() { Content = "允许远端修改共享文件" };
    private readonly CheckBox sound = new() { Content = "播放远端声音", IsChecked = true };
    private readonly CheckBox tls = new() { Content = "要求 VeNCrypt 证书加密" };
    private readonly ComboBox resolution = new() { ItemsSource = new[] { "自动（本机屏幕像素）", "1280 × 800", "1600 × 900", "1920 × 1080", "2560 × 1440", "3840 × 2160", "4096 × 2160" }, SelectedIndex = 0 };
    private readonly SelectableTextBlock status = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 650 };
    private readonly TextBlock title = new() { FontSize = 17, FontWeight = FontWeight.SemiBold };
    private readonly Button connect = new() { Content = "连接", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button disconnect = new() { Content = "断开", IsVisible = false };
    private readonly Button zoom = new() { Content = "原始像素", IsVisible = false };
    private readonly Button sendFiles = new() { Content = "发送文件", IsVisible = false };
    private readonly TextBox vncDirectory = new() { PlaceholderText = "VNC 远端目标目录", Width = 185, IsVisible = false };
    private readonly Button saveFiles = new() { Content = "保存远端文件", IsVisible = false };
    private readonly ScreenView screen = new() { IsVisible = false };
    private readonly ScrollViewer viewport;
    private readonly ScrollViewer setup;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly SoundPlayer player = new();
    private RemoteSession? session;
    private CancellationTokenSource? connection;
    private readonly CertificateStore certificates;
    private string? lastText, lastFiles, lastAudio;
    private bool syncing, saving, closed;
    private long audioRetry;
    private long nextClipboard;
    private WindowsFileClipboard? fileClipboard;
    private long clipboardRevision = -1;
    internal SessionWindow(CertificateStore? certificates = null)
    {
        this.certificates = certificates ?? CertificateStore.ForCurrentUser();
        Title = "远程桌面"; Width = 1120; Height = 780; MinWidth = 530; MinHeight = 440;
        Background = Brush.Parse("#10191F");
        var fields = new StackPanel { Width = 400, Margin = new Thickness(22), Spacing = 12 };
        fields.Children.Add(new TextBlock { Text = "连接远程桌面", FontSize = 29, FontWeight = FontWeight.SemiBold });
        fields.Children.Add(Field("协议", protocol));
        var endpoint = new Grid { ColumnDefinitions = new ColumnDefinitions("*,96"), ColumnSpacing = 10 };
        endpoint.Children.Add(Field("服务器", host)); var portField = Field("端口", port); Grid.SetColumn(portField, 1); endpoint.Children.Add(portField);
        fields.Children.Add(endpoint); fields.Children.Add(Field("账户", user)); fields.Children.Add(Field("密码", password));
        var extra = new StackPanel { Spacing = 10, Margin = new Thickness(0, 8) };
        var dimensions = Field("会话分辨率", resolution); extra.Children.Add(dimensions); extra.Children.Add(Field("服务器 SHA-256 指纹", pin));
        extra.Children.Add(tls); extra.Children.Add(sound);
        var disk = new StackPanel { Spacing = 6 }; disk.Children.Add(Field("映射为 \\\\tsclient\\Share", folder));
        var browse = new Button { Content = "选择目录…" };
        browse.Click += async (_, _) =>
        {
            var choices = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "选择要映射的本地目录" });
            if (choices.Count != 0) folder.Text = choices[0].TryGetLocalPath();
        };
        disk.Children.Add(browse); disk.Children.Add(write); extra.Children.Add(disk);
        fields.Children.Add(new Expander { Header = "连接选项", Content = extra, HorizontalContentAlignment = HorizontalAlignment.Stretch });
        fields.Children.Add(connect);
        setup = new ScrollViewer { Content = fields, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        protocol.SelectionChanged += (_, _) =>
        {
            bool rdp = protocol.SelectedIndex == 0; port.Text = rdp ? "3389" : "5900";
            user.PlaceholderText = rdp ? @"计算机名\用户名 或 域\用户名" : "用户名";
            dimensions.IsVisible = disk.IsVisible = rdp; tls.IsVisible = !rdp;
        };
        tls.IsVisible = false;
        var bar = new DockPanel { Margin = new Thickness(18, 10) };
        foreach (var action in new[] { disconnect,zoom,saveFiles,sendFiles }) { DockPanel.SetDock(action,Dock.Right); bar.Children.Add(action); }
        DockPanel.SetDock(vncDirectory,Dock.Right); bar.Children.Add(vncDirectory);
        title.Text = "远程桌面"; bar.Children.Add(title);
        sendFiles.Click += async (_,_) => await PickFiles();
        saveFiles.Click += async (_,_) => await SaveRemoteFiles();
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        viewport = new ScrollViewer { Content = screen, IsVisible = false,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        SetZoom(false);
        zoom.Click += (_, _) => { SetZoom(!screen.NativePixels); screen.Focus(); };
        ScalingChanged += (_, _) => screen.ShowNativePixels(screen.NativePixels);
        layout.Children.Add(bar); Grid.SetRow(setup, 1); layout.Children.Add(setup); Grid.SetRow(viewport, 1); layout.Children.Add(viewport);
        status.Margin = new Thickness(16, 6); Grid.SetRow(status, 2); layout.Children.Add(status); Content = layout;
        connect.Click += async (_, _) => await Connect();
        disconnect.Click += (_, _) => connection?.Cancel();
        timer.Tick += (_, _) => Tick();
        screen.PasteLocal = PasteLocal;
        Closed += (_, _) => { closed = true; timer.Stop(); connection?.Cancel(); player.Dispose(); };
    }
    private void SetZoom(bool native)
    {
        viewport.HorizontalScrollBarVisibility = viewport.VerticalScrollBarVisibility =
            native ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        screen.ShowNativePixels(native);
        zoom.Content = native ? "适应窗口" : "原始像素";
    }
    private async Task PasteLocal(RemoteSession active)
    {
        try
        {
            var board = Clipboard;
            bool remoteSelection = OperatingSystem.IsWindows() && fileClipboard?.OwnsClipboard == true;
            var files = !remoteSelection && board != null && active.CanPasteFiles ? await board.TryGetFilesAsync() : null;
            if (session != active) return;
            if (files is { Length: > 0 })
            {
                var paths = files.OfType<IStorageFile>().Select(f => f.TryGetLocalPath()).OfType<string>().Take(129).ToArray();
                if (paths.Length is 0 or > 128) { status.Text = "请选择 1 至 128 个文件。"; return; }
                lastFiles = string.Join('\0', paths); lastText = null;
                active.Send(new(InputKind.PasteFiles, Files: paths.Select(LocalClipboardFile.FromFile).ToArray()));
                return;
            }
            var text = remoteSelection || board == null ? null : await board.TryGetTextAsync();
            if (session != active) return;
            if (text != null)
            {
                if (text.Length > RemoteSession.MaxClipboardChars) { status.Text = "剪贴板文本过长。"; return; }
                lastText = text; lastFiles = null; active.Send(new(InputKind.Paste, Text: text));
            }
            else
            {
                // Preserve native paste for formats available only on the remote desktop.
                var key = Keyboard.Key("KeyV", "v", true);
                var modifier = Keyboard.Key(active.ClipboardModifier, null, true);
                active.Send(modifier); active.Send(key); active.Send(key with { Down = false }); active.Send(modifier with { Down = false });
            }
        }
        catch (Exception e) { if (session == active) status.Text = "粘贴失败 · " + e.GetBaseException().Message; }
    }
    private static StackPanel Field(string name, Control value)
    {
        var field = new StackPanel { Spacing = 4 }; field.Children.Add(new TextBlock { Text = name, Foreground = Brush.Parse("#B9C9CE") });
        value.HorizontalAlignment = HorizontalAlignment.Stretch; field.Children.Add(value); return field;
    }
    private async Task Connect()
    {
        if (connection != null) return;
        using var lifetime = new CancellationTokenSource();
        connection = lifetime;
        string? saveError = null;
        try
        {
            int? fallbackPort = int.TryParse(port.Text, out int number) ? number : null;
            if (!RemoteEndpoint.TryParse(host.Text, fallbackPort, out var endpoint))
                throw new ArgumentException("请输入主机名、IP 或 地址:端口，端口范围为 1 到 65535。");
            host.Text = endpoint.Host; port.Text = endpoint.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var display = (Screens.ScreenFromWindow(this) ?? Screens.Primary)?.Bounds.Size ?? new PixelSize(1920, 1080);
            (int w, int h) = resolution.SelectedIndex switch
            {
                1 => (1280, 800), 2 => (1600, 900), 3 => (1920, 1080), 4 => (2560, 1440),
                5 => (3840, 2160), 6 => (4096, 2160), _ => DisplayRequest(display)
            };
            var opts = new ConnectionOptions
            {
                Protocol = protocol.SelectedIndex == 0 ? DesktopProtocol.Rdp : DesktopProtocol.Vnc,
                Host = endpoint.Host,
                Port = endpoint.Port,
                User = user.Text ?? "",
                Password = password.Text ?? "",
                Width = w,
                Height = h,
                CertificateSha256 = pin.Text?.Trim(),
                Audio = sound.IsChecked == true,
                SharedDirectory = folder.Text?.Trim(),
                ShareWritable = write.IsChecked == true,
                RequireVncTls = tls.IsChecked == true
            };
            setup.IsEnabled = false; disconnect.IsVisible = true; status.Text = "正在连接…";
            string? saved = string.IsNullOrEmpty(opts.CertificateSha256) && opts.Host.Length > 0
                ? await Task.Run(() => certificates.Read(opts), lifetime.Token) : null;
            var trust = new CertificateTrust(saved);
            bool remember = false;
            while (true)
            {
                try { await RunAttempt(trust, remember); break; }
                catch (Exception ex) when (trust.ApprovedSha256 == null && !lifetime.IsCancellationRequested &&
                    ex.GetBaseException() is CertificateTrustException certificateError)
                {
                    var warning = certificateError.Certificate;
                    status.Text = "等待确认证书…";
                    var decision = await new CertificateDialog(opts, warning).ShowDialog<CertificateDecision?>(this);
                    if (decision is not (CertificateDecision.Once or CertificateDecision.Remember)) throw new OperationCanceledException();
                    trust = trust with { ApprovedSha256 = warning.Fingerprint };
                    remember = decision == CertificateDecision.Remember;
                }
                catch (LegacyCredSspException legacy) when (trust.LegacyCredSspSha256 == null && !lifetime.IsCancellationRequested)
                {
                    status.Text = $"等待确认 CredSSP {legacy.Version} 登录…";
                    var decision = await new CertificateDialog(opts, legacy).ShowDialog<CertificateDecision?>(this);
                    if (decision != CertificateDecision.Once) throw new OperationCanceledException();
                    trust = trust with { LegacyCredSspSha256 = legacy.Fingerprint };
                    remember = false;
                }
            }

            async Task RunAttempt(CertificateTrust trust, bool remember)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                await using var current = RemoteSession.Create(opts, trust);
                session = current;
                status.Text = "正在连接…";
                var run = current.RunAsync(lifetime.Token);
                try
                {
                    if (remember && await current.VerifiedCertificate is { } verified)
                    {
                        try { await Task.Run(() => certificates.Remember(opts, verified)); }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                        { saveError = "本次已信任，无法在本机保存指纹。" + e.Message; }
                    }
                    await current.Ready;
                    lifetime.Token.ThrowIfCancellationRequested();
                    setup.IsVisible = false; screen.Session = current; screen.IsVisible = viewport.IsVisible = zoom.IsVisible = true;
                    title.Text = $"{opts.Host}   ·   {opts.Protocol.ToString().ToUpperInvariant()}"; status.Text = saveError;
                    lastFiles = lastText = lastAudio = null; audioRetry = nextClipboard = 0; timer.Start(); screen.Focus();
                    await run; status.Text = "连接已断开。";
                }
                finally
                {
                    timer.Stop(); session = null; clipboardRevision = -1;
                    if (OperatingSystem.IsWindows()) { fileClipboard?.Dispose(); fileClipboard = null; }
                }
            }
        }
        catch (OperationCanceledException) { status.Text = "连接已取消。"; }
        catch (Exception e) { status.Text = RemoteSession.FailureMessage(e); }
        finally
        {
            timer.Stop(); screen.Reset(); SetZoom(false); screen.IsVisible = viewport.IsVisible = zoom.IsVisible = false; setup.IsVisible = setup.IsEnabled = true;
            title.Text = "远程桌面"; disconnect.IsVisible = sendFiles.IsVisible = saveFiles.IsVisible = vncDirectory.IsVisible = false; vncDirectory.Text = "";
            if (saveError != null) status.Text += " " + saveError;
            connection = null; player.Dispose();
        }
    }
    private void Tick()
    {
        if (closed || session is not { } s) return;
        sendFiles.IsVisible = s.CanPasteFiles || s.CanUploadToDirectory; vncDirectory.IsVisible = s.CanUploadToDirectory;
        saveFiles.IsVisible = s.RemoteFiles?.Items.Count > 0;
        if (s.AudioStatus != lastAudio) { lastAudio = s.AudioStatus; status.Text = lastAudio; }
        if (s.TakeClipboardNotice() is { } clipboardNotice) status.Text = clipboardNotice;
        if (s.TakePointer() is { } pointer) screen.SetPointer(pointer);
        long budget = Environment.TickCount64 + 6;
        do
        {
            using var patch = s.Screen.TakePatch();
            if (patch == null) break;
            screen.Paint(patch);
        } while (Environment.TickCount64 < budget);
        while (s.TryReadAudio(out var block))
        {
            if (Environment.TickCount64 < audioRetry) continue;
            try { player.Play(block!); }
            catch (Exception e) { player.Dispose(); audioRetry = Environment.TickCount64 + 2000; status.Text = "声音设备暂不可用 · " + e.GetBaseException().Message; }
        }
        if (!syncing && Environment.TickCount64 >= nextClipboard) _ = SyncClipboard(s);
    }
    internal static (int Width, int Height) DisplayRequest(PixelSize screen)
    {
        double scale = Math.Min(1, Math.Min(4096d / screen.Width, 2160d / screen.Height));
        return (Math.Clamp((int)Math.Round(screen.Width * scale), 200, 4096),
            Math.Clamp((int)Math.Round(screen.Height * scale), 200, 2160));
    }
    private async Task SyncClipboard(RemoteSession s)
    {
        syncing = true; nextClipboard = Environment.TickCount64 + 350;
        try
        {
            if (Clipboard == null) return;
            var remote = s.TakeClipboard();
            if (remote != null)
            { await Clipboard.SetTextAsync(remote); lastText = remote; lastFiles = null; }
            else if (OperatingSystem.IsWindows() && connection != null && s.RemoteFiles is { Items.Count: > 0 } selection &&
                selection.Revision != clipboardRevision)
            {
                fileClipboard ??= new();
                var offer = new ClipboardFileOffer(selection,
                    (i, at, n, size, ct) => s.ReadRemoteFile(selection.Revision, i, at, n, size, ct),
                    () => s.RemoteFiles?.Revision == selection.Revision, connection.Token);
                if (fileClipboard.Publish(offer)) { clipboardRevision = selection.Revision; lastFiles = lastText = null; }
            }
            else if (OperatingSystem.IsWindows() && fileClipboard?.OwnsClipboard == true) return;
            else if (IsActive)
            {
                var local = s.CanPasteFiles ? await Clipboard.TryGetFilesAsync() : null;
                if (local is { Length: > 0 })
                {
                    var paths = local.OfType<IStorageFile>().Select(f => f.TryGetLocalPath()).OfType<string>().Take(129).ToArray();
                    string signature = string.Join('\0',paths);
                    if (session == s && paths.Length is > 0 and <= 128 && lastFiles != signature)
                    {
                        s.Send(new(InputKind.ClipboardFiles,Files:paths.Select(LocalClipboardFile.FromFile).ToArray()));
                        lastFiles = signature; lastText = null;
                    }
                }
                else if (await Clipboard.TryGetTextAsync() is { } text && (lastFiles != null || text != lastText) &&
                         text.Length <= RemoteSession.MaxClipboardChars && session == s)
                { s.Send(new(InputKind.Clipboard, Text: text)); lastText = text; lastFiles = null; }
            }
        }
        catch (Exception e) { status.Text = "剪贴板暂时不可用 · " + e.GetBaseException().Message; nextClipboard += 1500; }
        finally { syncing = false; }
    }
}
