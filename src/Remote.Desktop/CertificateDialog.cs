using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Remote.Core;

namespace Remote.Desktop;

internal enum CertificateDecision { Cancel, Once, Remember }

internal sealed class CertificateDialog : Window
{
    internal CertificateDialog(ConnectionOptions endpoint, CertificateWarning certificate) : this(endpoint,
        certificate.PreviousFingerprint == null ? "是否信任此服务器？" : certificate.IsPublicKey ? "VNC 公钥已更改" : "服务器证书已更改", certificate.Reason,
        certificate.Fingerprint, certificate.Name, certificate.PreviousFingerprint, false, certificate.IsPublicKey) { }
    internal CertificateDialog(ConnectionOptions endpoint, LegacyCredSspException legacy) : this(endpoint,
        $"允许 CredSSP {legacy.Version} 登录？", legacy.Message, legacy.Fingerprint, null, null, true, false) { }
    private CertificateDialog(ConnectionOptions endpoint, string title, string reason, string fingerprint,
        string? name, string? previous, bool legacy, bool rawKey)
    {
        Title = title;
        Width = 520; MaxHeight = 580; SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brush.Parse("#1B272C");
        var content = new StackPanel { Margin = new Thickness(24), Spacing = 12 };
        content.Children.Add(new TextBlock { Text = Title, FontSize = 23, FontWeight = FontWeight.SemiBold });
        string host = endpoint.Host.Contains(':') ? "[" + endpoint.Host.Trim('[', ']') + "]" : endpoint.Host;
        content.Children.Add(Value($"{endpoint.Protocol.ToString().ToUpperInvariant()}  ·  {host}:{endpoint.Port}"));
        content.Children.Add(Value(reason));
        if (name != null) AddDetail(content, rawKey ? "服务器公钥" : "证书名称", name);
        AddDetail(content, rawKey ? "VNC 公钥 SHA-256" : "服务器证书 SHA-256", fingerprint);
        if (previous != null) AddDetail(content, "上次记住的 SHA-256", previous);
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = Choice("取消", CertificateDecision.Cancel);
        buttons.Children.Add(cancel);
        buttons.Children.Add(Choice(legacy ? "本次允许旧版登录" : "仅本次信任", CertificateDecision.Once));
        if (!legacy) buttons.Children.Add(Choice("记住并连接", CertificateDecision.Remember));
        content.Children.Add(buttons);
        Content = new ScrollViewer { Content = content, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Opened += (_, _) => cancel.Focus();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(CertificateDecision.Cancel); } };
    }

    private Button Choice(string label, CertificateDecision decision)
    {
        var button = new Button { Content = label, Margin = new Thickness(4, 2) };
        button.Click += (_, _) => Close(decision);
        return button;
    }
    private static SelectableTextBlock Value(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
    private static void AddDetail(StackPanel parent, string label, string text)
    {
        var field = new StackPanel { Spacing = 2 };
        field.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = Brush.Parse("#B9C9CE") });
        field.Children.Add(Value(text)); parent.Children.Add(field);
    }
}
