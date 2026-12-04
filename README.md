# DotNetDesk

简体中文 · [English](README.en.md)

DotNetDesk 是基于 .NET 10 的跨平台 RDP 和 VNC 客户端。可以打开桌面程序直连远端，也可以自建 ASP.NET Core 网关，在浏览器中操作远程桌面。两个入口共用 C# 协议栈，RDP 和 VeNCrypt 的远端 TLS 由 Bouncy Castle 实现，画面使用 SimdSkia 和 .NET SIMD 加速。

## 快速开始

安装与系统和 CPU 架构匹配的 .NET 10 SDK，然后获取源码并还原依赖。[.NET 10 SDK 中文下载页](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0)

~~~sh
git clone https://github.com/donet-org-cn/DotNetDesk.git
cd DotNetDesk
dotnet restore RemoteDesktop.slnx
~~~

运行桌面端。

~~~sh
dotnet run --project src/Remote.Desktop -c Release
~~~

或运行本机网页网关，打开 [http://127.0.0.1:5080](http://127.0.0.1:5080)。

~~~sh
dotnet run --project src/Remote.Web -c Release -- --urls http://127.0.0.1:5080
~~~

在连接页选择 RDP 或 VNC，填写目标及账号。RDP 默认端口是 3389，VNC 默认端口是 5900。可以单独填写端口，也可以填写 `主机:端口` 或 `[IPv6]:端口`。网页由网关主机连接目标，网关需要能访问目标端口。

## 桌面和网页功能

| 功能 | RDP | VNC |
| --- | --- | --- |
| 画面、键盘和鼠标 | 位图增量更新、快速路径、指针形状、会话尺寸变更 | 增量更新、CopyRect、RichCursor、桌面尺寸变更 |
| 双向文本剪贴板 | Unicode 文本 | 基础 RFB 使用 Latin-1，扩展剪贴板支持 UTF-8 |
| 文件 | 双向文件剪贴板、桌面端目录映射、网页拖放上传和下载 | 服务端提供 TightVNC 2 文件扩展时可直接上传，也可用远端传输页双向收发 |
| 声音 | RDPSND 协商 PCM、IEEE Float、G.711、IMA ADPCM 或 Microsoft ADPCM | 支持 QEMU Audio。网页也可播放远端浏览器主动共享的声音 |

- **复制与粘贴。** 聚焦网页中的远程画面后，使用 `Ctrl+C`、`Ctrl+X` 和 `Ctrl+V`，macOS 上对应 `⌘C`、`⌘X` 和 `⌘V`。手机可用工具栏的“复制”和“粘贴”。浏览器需要授权时，可以用“文本剪贴板”面板或系统粘贴入口。
- **RDP 文件。** 在远端资源管理器打开目标目录，再将本机文件拖到网页画面，或点“文件与声音 → 选择文件上传”。远端复制的文件会出现在该面板供下载。启用磁盘重定向时，可从远端的 `\\tsclient\Share` 获取本次网页上传。桌面端可在“连接选项”中映射自选目录，默认只读。
- **VNC 文件。** 服务端声明 TightVNC 2 文件能力时，在“文件与声音”填写远端绝对目录，即可拖放写入。同名文件会保留。基础 VNC 可在远端浏览器打开会话生成的传输页，收取上传文件或选择文件发回。传输页需要能访问网关。网页单文件上限 512 MiB，每次连接累计限 128 个文件和 1 GiB。断开前请把临时文件保存到目标位置。
- **声音。** 连接前勾选声音，连接后可在“文件与声音”开启或解除静音。基础 VNC 可在远端桌面浏览器打开传输页，点“开始共享声音”并选择带音轨的标签页或屏幕。所支持的音频来源由浏览器和操作系统决定。[W3C 屏幕采集规范](https://www.w3.org/TR/screen-capture/)

## 兼容范围

- **RDP。** 直接 TCP，TLS 1.2/1.3，CredSSP 2–6 NLA，常规位图更新与虚拟通道。CredSSP 默认要求带公钥绑定的 5/6 版，旧版要在核对服务器指纹后按次授权。当前待支持的连接方式包括 RD Gateway、连接代理跳转和 UDP。RemoteFX、AVC 和旧式 RDP Standard Security 也在兼容范围之外。[Microsoft RDP](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpbcgr/) · [Microsoft CredSSP](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-cssp/)
- **VNC。** RFB 3.3、3.7、3.8，支持 Raw、CopyRect、RRE、CoRRE、Hextile、Zlib、ZRLE、Tight 与 Tight JPEG。支持传统 VNC 认证、Tight、Apple Remote Desktop 类型 30、可加密整个会话的 RSA-AES（5 和 129）、VeNCrypt 0.2。兼容性取决于服务端启用的认证、编码和扩展。RealVNC 云中继及 RA2ne/RA2r 尚未接入。[RFC 6143](https://www.rfc-editor.org/rfc/rfc6143.html) · [RFB 扩展](https://github.com/rfbproto/rfbproto/blob/master/rfbproto.rst)
- **平台。** 桌面端面向 Windows、Linux 和 macOS，使用 Avalonia，声音播放依赖随包提供的平台 SDL3 库。Linux 图形桌面需要 X11 或 XWayland。集成登录取决于客户端系统的身份验证环境。浏览器端无需插件，文件和声音取决于浏览器权限与远端服务策略。

## 局域网部署

让网关通过 HTTPS 对局域网提供服务，并配置允许的客户端网段及具体目标的主机和端口。使用包含访问域名或 IP 的可信证书。网关负责向目标认证，部署在可以托管会话凭据的机器上。

以下是 PowerShell 示例，请替换证书路径、密码、网段及目标。Linux 和 macOS 可用 shell 的 `export` 设置相同环境变量。在本地部署目录也可通过 `appsettings.json` 设置对应项。

~~~powershell
$env:ASPNETCORE_URLS = 'http://*:5080;https://*:5443'
$env:Kestrel__Certificates__Default__Path = '/path/to/gateway.pfx'
$env:Kestrel__Certificates__Default__Password = '<证书密码>'
$env:Gateway__AllowedClientNetworks__0 = '192.0.2.0/24'
$env:Gateway__AllowedTargets__0 = 'desktop.example.com:3389'
$env:Gateway__AllowedTargets__1 = 'vm.example.com:5900'
dotnet run --project src/Remote.Web -c Release
~~~

允许网段内的浏览器可以用远端账号直接登录。需要统一校验令牌时，额外设置 `Gateway__AccessToken`。该模式下入口以令牌作为授权条件，管理员也应在防火墙限定来源。两种模式都按 `Gateway__AllowedTargets` 限制目标，浏览器和网关之间仍使用 HTTPS。

## 国内使用与中文支持

- 源码可通过 Git 克隆，也可从本仓库 **Code → Download ZIP** 下载。国内构建时若依赖下载慢，可使用组织维护的可信 NuGet 缓存或镜像，并用 `dotnet restore RemoteDesktop.slnx --source "<受信任的包源>"` 指定。包源应包含项目所需的版本及传递依赖。[Microsoft Learn 中文包还原说明](https://learn.microsoft.com/zh-cn/nuget/consume-packages/package-restore)
- RDP 本机账号可填 `计算机名\用户名`，域账号可填 `域\用户名` 或 `用户名@域名`。登录失败时可用远端 Windows 安全日志中事件 4625 的子状态区分账号与密码问题。自签名证书场景下，先核对 SHA-256 指纹，再选择“仅本次信任”或“记住并连接”。[Windows 4625 事件说明](https://learn.microsoft.com/zh-cn/windows/security/threat-protection/auditing/event-4625)
- 提示目标未获允许时，将实际使用的完整 `主机:端口` 加入网关的目标清单。手机上无法访问文件或剪贴板时，先确认使用了可信的 HTTPS 地址，再检查浏览器的站点权限。
- 欢迎用中文提交问题或 PR。请附客户端系统、浏览器、服务端产品和版本、连接阶段或错误码，以及复现步骤。发帖前请移除密码、私钥、会话链接及真实内网地址。[GitHub Issues](https://github.com/donet-org-cn/DotNetDesk/issues)

## 构建、测试与本地打包

~~~sh
dotnet build RemoteDesktop.slnx -c Release
dotnet test tests/Remote.Tests/Remote.Tests.csproj -c Release
dotnet publish src/Remote.Desktop -c Release -o artifacts/desktop
dotnet publish src/Remote.Web -c Release -o artifacts/web
~~~

保留发布目录中的依赖和网页资源。安装相应运行时后，桌面端可通过 `dotnet Remote.Desktop.dll` 启动，网关可通过 `dotnet Remote.Web.dll` 启动。

| 目录 | 内容 |
| --- | --- |
| [src/Remote.Core](src/Remote.Core) | 连接、认证、协议通道、SIMD 像素处理与音频解码 |
| [src/Remote.Desktop](src/Remote.Desktop) | Avalonia 窗口、SimdSkia 渲染、系统剪贴板和 SDL3 播放 |
| [src/Remote.Web](src/Remote.Web) | ASP.NET Core 网关、WebSocket、浏览器界面和会话文件传输 |
| [tests](tests) | 回环协议、文件完整性、音频样本、网关和浏览器测试 |

浏览器互操作测试需要 Node.js 与 Playwright 的 Chromium 和 WebKit，先完成 Release 构建，再运行 `node tests/Interop/mobile_web.cjs`。硬件与部署环境的验证可在自己的系统上进一步完成。

## NuGet 协议库

在 .NET 10 项目中安装稳定版后，可通过 `Remote.Core.RemoteSession` 为自己的应用集成 RDP 和 VNC 会话。[DotNetDesk.Core](https://www.nuget.org/packages/DotNetDesk.Core/1.0.0) · [调用示例](src/Remote.Core/README.md)

~~~sh
dotnet add package DotNetDesk.Core --version 1.0.0
~~~

## 开源许可

项目源码采用 [BSD Zero Clause License（0BSD）](LICENSE)，允许使用、修改和商用分发，无需保留版权声明。第三方依赖继续适用各自的许可证，分发依赖时请保留其要求的声明。[OSI 许可说明](https://opensource.org/license/0bsd) · [SimdSkia](https://github.com/donet-org-cn/SimdSkia) · [Bouncy Castle C#](https://www.bouncycastle.org/download/bouncy-castle-c/) · [Avalonia](https://github.com/AvaloniaUI/Avalonia) · [SDL](https://github.com/libsdl-org/SDL)
