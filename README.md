# DotNetDesk

[English](README.en.md)

DotNetDesk 可以从桌面应用或浏览器连接 RDP 和 VNC。要和对方一起操作同一块屏幕，可以在被控电脑上运行 Remote.Host，再用 DotNetDesk 或 Windows 自带的 `mstsc.exe` 连接。已有 Windows 远程桌面或 VNC 服务的机器可以直接连接。

| 我想做什么 | 使用的组件 |
| --- | --- |
| 在 Windows、Linux 或 macOS 上连接远程桌面 | [Remote.Desktop](src/Remote.Desktop)，使用 Avalonia 和 SimdSkia 渲染，SDL3 播放声音 |
| 用电脑或手机浏览器连接 | [Remote.Web](src/Remote.Web)，由 ASP.NET Core 网关把浏览器的 WebSocket 连接接入目标 RDP 或 VNC 服务 |
| 共享当前已登录的 Windows 或 Linux X11 桌面 | [Remote.Host](src/Remote.Host)，提供 RDP 协助服务，可让多个控制方看见并操作同一个桌面 |
| 在自己的 .NET 应用中接入 RDP 和 VNC | [Remote.Core](src/Remote.Core)，提供 C# 协议实现、Bouncy Castle TLS、基于 SimdSkia 和 .NET SIMD 的像素处理、输入和虚拟通道 |

## 下载正式版

控制端下载 Remote.Desktop，分享屏幕的电脑下载 Remote.Host，提供浏览器入口的机器下载 Remote.Web。Windows x64 和 Linux 被控端的自包含包已带运行时。桌面跨平台包需要 .NET 10 运行时，Web 网关包需要 ASP.NET Core 10 运行时。解压整个归档，按发布页的启动命令运行。[GitHub Releases](https://github.com/donet-org-cn/DotNetDesk/releases/latest)

## 快速连接

安装 [.NET 10 SDK](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0)，取得源码并还原依赖。

~~~sh
git clone https://github.com/donet-org-cn/DotNetDesk.git
cd DotNetDesk
dotnet restore RemoteDesktop.slnx
~~~

**桌面客户端**　在控制端运行以下命令，选择 RDP 或 VNC，填写目标主机。Windows 系统远程桌面的默认端口是 `3389`，VNC 通常是 `5900`。Windows 本机账户可写为 `计算机名\用户名`，域账户可写为 `域\用户名`。

~~~sh
dotnet run --project src/Remote.Desktop -c Release
~~~

**浏览器客户端**　在能访问目标的机器上启动网关，再从该机器的浏览器打开 `http://127.0.0.1:5080`。连接页中的主机地址由网关访问。用手机或局域网内的另一台电脑访问时，按下文部署 HTTPS。

~~~sh
dotnet run --project src/Remote.Web -c Release -- --urls http://127.0.0.1:5080
~~~

## 共享自己的屏幕

1. 在被控电脑已经登录、解锁的图形桌面中运行 `dotnet run --project src/Remote.Host -c Release`。选择控制方可以访问的本机地址，点击 **开启协助**。默认地址 `127.0.0.1` 仅供本机测试，默认端口是 `3390`。
2. 在控制端选择 RDP，填写被控端显示的地址，账户填 `share`。首次连接时，将证书的 SHA-256 指纹与被控端显示的值核对。微软客户端可直接运行 `mstsc /v:desk.example.com:3390`，将示例域名替换为实际地址。
3. 使用窗口显示的一次性口令，然后在被控端允许连接。微软客户端若显示协助口令输入框，可以键入或粘贴口令后按 Enter。每个口令只可接入一次，临时邀请开放 10 分钟，到期后已接入的会话可以继续使用。
4. 长期协助可设置 **使用固定连接密码**。无人值守时同时选择 **自动接受已验证的连接**，再开启协助。连接上限默认 4 个，可设为 1–16。固定密码以带盐的 PBKDF2-SHA256 校验值保存。下次运行 `Remote.Host --start` 可沿用已保存的设置开始监听。

### 关闭外层 Windows 远程桌面后继续连接

如果从系统远程桌面启动 Remote.Host，Windows 会把显示器绑定到外层 RDP 会话。直接关闭外层窗口可能留下一个仍在运行、却没有可采集画面的进程。想让协助接管同一桌面，先开启协助，再在被控端展开 **关闭外层 mstsc 后继续共享**。[Windows 控制台与远程终端](https://learn.microsoft.com/en-us/windows/win32/termserv/consoles-vs-terminals)

- **立即切换并断开 mstsc** 会把当前已解锁的会话交给空闲的物理控制台，同时断开外层窗口。随后用原协助地址和 `share` 密码连接。此时现场人员也能看到并操作屏幕。
- **关闭外层 mstsc 时自动切换到物理屏幕** 勾选一次即可保存。后续重新连接外层 mstsc 并解锁后，Host 会为下一次断开自动准备切换。切换仍要求当前会话已解锁、物理控制台空闲。如果系统策略在断开时锁屏，请在外层窗口仍打开时使用 **立即切换**。
- 如果已直接关闭且系统已锁屏，用原 Windows 账户连回系统 RDP 端口或在本机解锁，再执行切换。切换需要 Windows 授予会话连接权限。没有物理控制台的服务器可直接用 DotNetDesk 连接系统 RDP 端口。注销 Windows 会结束该用户的 Remote.Host 进程。

### Windows 锁屏后恢复协助

执行锁屏后，已批准的协助连接会保持在线，并显示等待提示。屏幕采集、远程键鼠、剪贴板和系统声音在此期间暂停。在本机解锁，或通过已启用的 Windows 系统远程桌面使用同一 Windows 账户登录后，协助会自动恢复。Windows 登录界面由系统负责验证，协助账户 `share` 使用独立的协助凭据。[Windows 锁屏说明](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-lockworkstation)

### Linux 物理桌面

在桌面用户的 Xorg/X11 会话中启动 Remote.Host，即可共享该 X 屏幕。XTEST 用于键鼠输入，DAMAGE、XFIXES 和 MIT-SHM 可用时用于减少读取和复制。使用 Xvfb 会共享它自己的虚拟画面。Wayland 原生桌面采集尚未实现。

播放 Linux 被控端的系统声音需要 `parec` 以及可用的 PulseAudio 或 PipeWire-Pulse 输出监视源。在文件管理器中打开客户端驱动器需要 `gio`、GVfs 的 WebDAV 后端和当前用户的 D-Bus 会话。Windows 的系统声音由 WASAPI 回环采集。两条音频路径都可以直接工作，无需安装 FFmpeg。

## 画面、剪贴板、文件与声音

| 功能 | RDP | VNC |
| --- | --- | --- |
| 画面与输入 | 位图更新、鼠标、滚轮、扫描码和 Unicode 输入。Remote.Host 比较画面，只发送变化区域 | 协商 RFB 3.3、3.7 或 3.8，支持 Raw、CopyRect、RRE、CoRRE、Hextile、Zlib、ZRLE、Tight 和 Tight JPEG |
| 文本剪贴板 | 通过 `cliprdr` 双向复制 Unicode 文本 | 使用服务端支持的剪贴板消息和扩展 |
| 文件 | 桌面端可共享文件夹，默认只读。浏览器可拖入文件，通过文件剪贴板粘贴到远端打开的文件夹，也可下载从远端复制的文件 | 支持 TightVNC 2 文件上传扩展。其他服务端可在远端浏览器打开会话传输页交换文件 |
| 声音 | 协商 `rdpsnd` 后播放远端系统声音 | 服务端提供 QEMU Audio 扩展时可直接播放。也可从远端浏览器的会话传输页选择带音频的共享源 |

- 在桌面客户端的连接选项中选择共享目录。连接 Windows 系统 RDP 后，在远端资源管理器中打开 `\\tsclient\Share`。连接 Remote.Host 时，可以在被控端打开客户端共享的驱动器。Windows 的盘符映射依赖 WebClient，Linux 使用 GVfs，也可在被控端点击 **文件传输…**。
- 浏览器中先点击远程画面，再使用本机的复制、粘贴快捷键。自动同步需要 HTTPS 或本机回环地址以及浏览器剪贴板权限。手机或浏览器未授予权限时，可使用工具栏的 **剪贴板** 和 **文件与声音**。
- 使用微软客户端时，在 **显示选项 → 本地资源** 勾选剪贴板，在 **详细信息** 中选择要共享的驱动器，并在远程音频设置中选择 **在此计算机上播放**。如使用 VNC 网页传输，远端浏览器需要能访问网关。
- 桌面客户端可切换 **原始像素** 查看细小文字。声音需要在连接前开启，远端也需提供相应通道，并有正在播放的音频。

RDP 客户端采用直接 TCP、TLS 1.2/1.3 和位图更新。NLA 默认使用带公钥绑定的 CredSSP 5/6，兼容旧版 2–4 时需要逐次确认。VNC 认证包括传统 VNC、Tight、VeNCrypt、Apple Remote Desktop 类型 30 和全会话 RSA-AES 类型 5/129。微软 RD Gateway、UDP 图形传输、AVC 和 RealVNC 云中继目前尚未实现。

## 让局域网浏览器访问网关

~~~sh
dotnet publish src/Remote.Web -c Release -o artifacts/web
~~~

在发布目录 `artifacts/web` 中创建 `appsettings.json`。下面的例子在 `5443` 提供 HTTPS。将示例网段、目标主机和证书路径换成部署环境中的值。证书须包含浏览器访问的域名或 IP，并受客户端信任。

~~~json
{
  "Urls": "https://*:5443",
  "Kestrel": { "Certificates": { "Default": { "Path": "gateway.pfx" } } },
  "Gateway": {
    "AllowedClientNetworks": ["192.0.2.0/24"],
    "AllowedTargets": ["desk.example.com:3390", "vm.example.com:5900"]
  }
}
~~~

将证书放在发布目录中。若 PFX 有密码，可通过环境变量 `Kestrel__Certificates__Default__Password` 提供。进入该目录运行 `dotnet Remote.Web.dll`，然后在手机或电脑上打开网关的 HTTPS 地址。

局域网会话需要 HTTPS 和目标清单。入口可按 `AllowedClientNetworks` 放行来源网段，也可设置 `Gateway__AccessToken` 让客户端凭共享令牌访问。要允许有权限的控制方自由输入目标，可将 `AllowedTargets` 设为 `["*"]`。网关接收会话凭据，部署时请选择你信任的机器。

## 开发、NuGet 与中文支持

~~~sh
dotnet build RemoteDesktop.slnx -c Release
dotnet test tests/Remote.Tests/Remote.Tests.csproj -c Release
dotnet publish src/Remote.Host -c Release -r linux-arm64 --self-contained true -o artifacts/host-linux-arm64
~~~

发布其他架构时可将 `linux-arm64` 改为 `linux-x64` 或 `win-x64`。部署时复制整个发布目录。在有 WebClient 的 Windows 桌面上，给 `dotnet test` 命令加上 `-e DOTNETDESK_TEST_EXPLORER=1` 可以测试实际的共享盘映射。完成 Release 构建并安装 Node.js、Playwright Chromium 和 WebKit 后，运行 `node tests/Interop/mobile_web.cjs` 可测试移动端交互、剪贴板、文件和声音。

在自己的 .NET 10 项目中运行 `dotnet add package DotNetDesk.Core --version 1.0.0` 即可集成已发布的客户端协议库。[NuGet 包](https://www.nuget.org/packages/DotNetDesk.Core/1.0.0) · [API 示例](src/Remote.Core/README.md)

国内构建若遇到包下载慢，可用 `dotnet restore RemoteDesktop.slnx --source "<组织的 NuGet 镜像地址>"` 指定受信任的包源。欢迎用中文提交 Issue 或 PR。反馈连接问题时，请注明客户端、远端系统与版本、连接阶段、错误码和复现步骤。请移除密码、私钥及真实内网地址。[中文 NuGet 还原指南](https://learn.microsoft.com/zh-cn/nuget/consume-packages/package-restore) · [GitHub Issues](https://github.com/donet-org-cn/DotNetDesk/issues)

项目源码采用 0BSD，第三方依赖遵循各自的许可证。[许可证全文](LICENSE)
