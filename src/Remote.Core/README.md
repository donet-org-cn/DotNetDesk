# DotNetDesk.Core

DotNetDesk.Core is the .NET 10 library shared by the DotNetDesk desktop and web clients. It provides an RDP and VNC session API for receiving incremental frames, sending input, redirecting clipboard content and files, and reading decoded audio. TLS uses Bouncy Castle, and pixel processing uses SimdSkia and .NET SIMD.

DotNetDesk.Core 是桌面客户端与网页网关共用的 .NET 10 协议库。它提供 RDP 和 VNC 会话、增量画面、输入、剪贴板、文件重定向及解码后的声音数据。

## Install · 安装

~~~sh
dotnet add package DotNetDesk.Core --version 1.0.0
~~~

## Open a session · 建立会话

Replace the example target and supply credentials from your application's configuration. Keep the returned run task for the lifetime of the session and dispose the session when finished.

~~~csharp
using Remote.Core;

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
await using var session = RemoteSession.Create(new ConnectionOptions
{
    Protocol = DesktopProtocol.Vnc,
    Host = "desktop.example.com",
    Port = 5900,
});

var connection = session.RunAsync();
try
{
    await session.Ready.WaitAsync(timeout.Token);
    using var patch = session.Screen.TakePatch();
    if (patch is not null)
        Console.WriteLine($"{patch.DesktopWidth} × {patch.DesktopHeight}");
}
finally
{
    session.Stop();
    await connection;
}
~~~

用途包括嵌入自有桌面界面或网关。要运行现成的桌面程序或网页网关，请参阅 GitHub 上的构建和启动说明。[简体中文](https://github.com/donet-org-cn/DotNetDesk#readme) · [English](https://github.com/donet-org-cn/DotNetDesk/blob/main/README.en.md)

The library is licensed under 0BSD. Dependencies retain their upstream licenses. [Source and license](https://github.com/donet-org-cn/DotNetDesk)
