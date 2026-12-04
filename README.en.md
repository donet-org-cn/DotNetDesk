# DotNetDesk

[简体中文](README.md) · English

DotNetDesk is a cross-platform RDP and VNC client for .NET 10. Connect directly from its desktop app, or host the ASP.NET Core gateway and use a browser. Both share the C# protocol stack. Bouncy Castle handles TLS to RDP and VeNCrypt servers. SimdSkia and .NET SIMD accelerate pixel processing and rendering.

## Quick start

Install the [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) for your operating system and architecture. Clone the source and restore its dependencies.

~~~sh
git clone https://github.com/donet-org-cn/DotNetDesk.git
cd DotNetDesk
dotnet restore RemoteDesktop.slnx
~~~

Start the desktop app.

~~~sh
dotnet run --project src/Remote.Desktop -c Release
~~~

Or start the local browser gateway and open [http://127.0.0.1:5080](http://127.0.0.1:5080).

~~~sh
dotnet run --project src/Remote.Web -c Release -- --urls http://127.0.0.1:5080
~~~

Select RDP or VNC and enter the server and credentials. RDP defaults to port 3389 and VNC defaults to 5900. Enter the port separately or use `host:port` or `[IPv6]:port`. For browser sessions, the gateway host must be able to reach the target port.

## Desktop and browser features

| Feature | RDP | VNC |
| --- | --- | --- |
| Display, keyboard, and mouse | Incremental bitmaps, fast path, pointer shapes, and session resize | Incremental updates, CopyRect, RichCursor, and desktop resize |
| Two-way text clipboard | Unicode text | Latin-1 with baseline RFB and UTF-8 with extended clipboard |
| Files | Two-way file clipboard, desktop drive sharing, drag-and-drop uploads, and web downloads | Direct upload with the TightVNC 2 extension, plus two-way transfer through the peer browser page |
| Playback | RDPSND with PCM, IEEE float, G.711, IMA ADPCM, or Microsoft ADPCM | QEMU Audio or audio explicitly shared from a browser on the remote desktop |

- **Copy and paste.** Focus the remote screen and use `Ctrl+C`, `Ctrl+X`, and `Ctrl+V`, or the corresponding Command shortcuts on macOS. The toolbar has copy and paste buttons for touch devices. The text clipboard panel is available when the browser asks for clipboard permission.
- **RDP files.** Open the destination in File Explorer on the remote machine and drop local files onto the web screen. The file picker is in **文件与声音** (Files and audio). Copy a remote file and download it from that panel. If the server allows drive redirection, the current uploads are also available at `\\tsclient\Share`. The desktop app can share a chosen directory, with read-only access by default.
- **VNC files.** When the server advertises TightVNC 2 file transfer, enter an absolute remote directory and drop the files. Existing files are preserved. For baseline VNC, open the session's peer transfer link in a browser on the remote machine to send or receive files. The remote machine needs access to the gateway. The browser gateway allows 512 MiB per file and 128 files or 1 GiB cumulatively per session. Save temporary files before disconnecting.
- **Audio.** Enable audio before connecting, then use **文件与声音** (Files and audio) to resume playback or unmute. With baseline VNC, open the transfer page on the remote machine, select **开始共享声音** (Share audio), and choose a tab or screen that provides an audio track. Available sources vary by browser and OS. [W3C Screen Capture](https://www.w3.org/TR/screen-capture/)

## Protocol and platform compatibility

- **RDP.** Direct TCP, TLS 1.2/1.3, CredSSP 2–6 NLA, standard bitmap updates, and virtual channels. CredSSP defaults to version 5 or 6 with public-key binding. Older versions require one-time approval after checking the server fingerprint. RD Gateway, broker redirection, UDP, RemoteFX, AVC, and legacy RDP Standard Security are outside the current scope. [Microsoft RDP](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpbcgr/) · [Microsoft CredSSP](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-cssp/)
- **VNC.** RFB 3.3, 3.7, and 3.8 with Raw, CopyRect, RRE, CoRRE, Hextile, Zlib, ZRLE, Tight, and Tight JPEG. Authentication includes classic VNC, Tight, Apple Remote Desktop type 30, full-session RSA-AES (5 and 129), and VeNCrypt 0.2. Compatibility depends on the server's authentication, encodings, and extensions. RealVNC cloud relay and RA2ne/RA2r are outside the current scope. [RFC 6143](https://www.rfc-editor.org/rfc/rfc6143.html) · [RFB extensions](https://github.com/rfbproto/rfbproto/blob/master/rfbproto.rst)
- **Platforms.** The Avalonia desktop app targets Windows, Linux, and macOS. Desktop audio uses the bundled, platform-specific SDL3 library. Linux graphics require X11 or XWayland. Integrated sign-in depends on the host authentication environment. Browser clipboard, files, and audio depend on browser permissions and server policy.

## Deploy the gateway on a LAN

Use HTTPS for LAN clients with a certificate trusted by browsers that covers the address they open. Allow only the intended client networks and target host/port pairs. The gateway authenticates to the target on the browser's behalf, so run it on a host you trust with session credentials.

This PowerShell example uses placeholders for the certificate, client network, and targets. On Linux and macOS, use `export` with the same variable names. Local deployments may also use the equivalent `appsettings.json` keys.

~~~powershell
$env:ASPNETCORE_URLS = 'http://*:5080;https://*:5443'
$env:Kestrel__Certificates__Default__Path = '/path/to/gateway.pfx'
$env:Kestrel__Certificates__Default__Password = '<certificate password>'
$env:Gateway__AllowedClientNetworks__0 = '192.0.2.0/24'
$env:Gateway__AllowedTargets__0 = 'desktop.example.com:3389'
$env:Gateway__AllowedTargets__1 = 'vm.example.com:5900'
dotnet run --project src/Remote.Web -c Release
~~~

Approved networks can sign in with the target's credentials. To use a shared gateway token, set `Gateway__AccessToken`. In token mode, restrict the client networks at the firewall. Both modes enforce `Gateway__AllowedTargets` and require HTTPS for LAN clients.

## Support

- Issues and pull requests in English and Chinese are welcome. Include the operating system, browser, server product and version, connection stage or error code, and steps to reproduce. Remove passwords, private keys, session links, and real internal addresses before posting. [GitHub Issues](https://github.com/donet-org-cn/DotNetDesk/issues)
- For local Windows accounts, enter `COMPUTER\username`. For domain accounts, use `DOMAIN\username` or `username@domain`. On failed logins, Windows Security Event 4625 records the substatus. When prompted for a self-signed certificate, verify the SHA-256 fingerprint before trusting it. [Windows Event 4625](https://learn.microsoft.com/en-us/windows/security/threat-protection/auditing/event-4625)
- If the gateway rejects a target, check the exact host and port against its allowlist. For mobile file and clipboard issues, check the gateway's HTTPS certificate and the browser's site permissions.
- Users in mainland China can use the [Chinese setup and support guide](README.md#国内使用与中文支持). When dependency downloads are slow, use a NuGet cache or mirror maintained by your organization. [NuGet package restore](https://learn.microsoft.com/en-us/nuget/consume-packages/package-restore)

## Build, test, and package locally

~~~sh
dotnet build RemoteDesktop.slnx -c Release
dotnet test tests/Remote.Tests/Remote.Tests.csproj -c Release
dotnet publish src/Remote.Desktop -c Release -o artifacts/desktop
dotnet publish src/Remote.Web -c Release -o artifacts/web
~~~

Keep the published dependencies and web assets together. With the corresponding runtime installed, launch the desktop app using `dotnet Remote.Desktop.dll` or the gateway using `dotnet Remote.Web.dll`.

| Directory | Contents |
| --- | --- |
| [src/Remote.Core](src/Remote.Core) | Connection, authentication, protocol channels, SIMD pixel processing, and audio decoding |
| [src/Remote.Desktop](src/Remote.Desktop) | Avalonia windows, SimdSkia rendering, system clipboard, and SDL3 playback |
| [src/Remote.Web](src/Remote.Web) | ASP.NET Core gateway, WebSocket, browser UI, and session file transfer |
| [tests](tests) | Loopback protocol, file integrity, audio sample, gateway, and browser tests |

The browser interoperability test needs Node.js and Playwright with Chromium and WebKit. Build in Release mode, then run `node tests/Interop/mobile_web.cjs`. Physical audio and graphical desktop coverage depend on the platform used to test.

## NuGet library

Install the stable package in a .NET 10 project to use `Remote.Core.RemoteSession` and embed RDP or VNC into your own application. [DotNetDesk.Core](https://www.nuget.org/packages/DotNetDesk.Core/1.0.0) · [API example](src/Remote.Core/README.md)

~~~sh
dotnet add package DotNetDesk.Core --version 1.0.0
~~~

## License

The project source is under the [BSD Zero Clause License (0BSD)](LICENSE). It allows use, modification, and commercial redistribution without a notice retention requirement. Dependencies retain their own licenses and redistribution requirements. [OSI license](https://opensource.org/license/0bsd) · [SimdSkia](https://github.com/donet-org-cn/SimdSkia) · [Bouncy Castle C#](https://www.bouncycastle.org/download/bouncy-castle-c/) · [Avalonia](https://github.com/AvaloniaUI/Avalonia) · [SDL](https://github.com/libsdl-org/SDL)
