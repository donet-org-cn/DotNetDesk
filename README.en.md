# DotNetDesk

[简体中文](README.md)

Use DotNetDesk to connect to RDP and VNC desktops from a desktop app or a browser. To share the screen someone is already using, run Remote.Host on their computer and connect with DotNetDesk or Microsoft's `mstsc.exe`. You can also connect directly to an existing Windows Remote Desktop or VNC server.

| What do you want to do? | Component |
| --- | --- |
| Connect from Windows, Linux or macOS | [Remote.Desktop](src/Remote.Desktop) uses Avalonia and SimdSkia for display and SDL3 for audio playback |
| Connect from a desktop or mobile browser | [Remote.Web](src/Remote.Web) runs an ASP.NET Core gateway that connects a browser WebSocket to the target RDP or VNC server |
| Share a signed-in Windows or Linux X11 desktop | [Remote.Host](src/Remote.Host) serves the current screen over RDP. Multiple controllers can view and operate the same desktop |
| Embed an RDP or VNC client in a .NET application | [Remote.Core](src/Remote.Core) provides C# protocol implementations, Bouncy Castle TLS, pixel processing with SimdSkia and .NET SIMD, input and virtual channels |

## Download a release

Use Remote.Desktop on the controller, Remote.Host on the computer sharing its screen, and Remote.Web on the machine serving the browser gateway. The self-contained Windows x64 builds and Linux host builds include the runtime. The portable desktop build requires the .NET 10 Runtime. The web gateway requires the ASP.NET Core 10 Runtime. Extract the complete archive and follow the launch commands on the release page. [GitHub Releases](https://github.com/donet-org-cn/DotNetDesk/releases/latest)

## Connect to a desktop

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), clone the repository and restore the dependencies.

~~~sh
git clone https://github.com/donet-org-cn/DotNetDesk.git
cd DotNetDesk
dotnet restore RemoteDesktop.slnx
~~~

**Desktop app.** Run the command below on your computer. Select RDP or VNC and enter the target host. Windows Remote Desktop defaults to port `3389`. VNC commonly uses `5900`. For Windows accounts, use `COMPUTER\user` or `DOMAIN\user` as appropriate.

~~~sh
dotnet run --project src/Remote.Desktop -c Release
~~~

**Browser.** Start the gateway on a machine that can reach the target, then open `http://127.0.0.1:5080` in a browser on that machine. The gateway resolves and connects to the host you enter. To use a phone or a browser on another computer, follow the LAN deployment instructions below.

~~~sh
dotnet run --project src/Remote.Web -c Release -- --urls http://127.0.0.1:5080
~~~

## Share the screen in front of you

1. From a signed-in, unlocked graphical session on the computer you want to share, run `dotnet run --project src/Remote.Host -c Release`. Select an address the controller can reach and click **开启协助** (Start sharing). The initial address `127.0.0.1` is for local testing. The default port is `3390`.
2. On the controller, select RDP, enter the displayed address and use `share` as the account. On first connection, verify the SHA-256 certificate fingerprint against the one displayed on the host. With Microsoft's client, replace the example hostname in `mstsc /v:desk.example.com:3390`.
3. Enter the one-time code from the host window and approve the connection on the host. In Microsoft's client you can type or paste the code into the on-screen prompt and press Enter. Each code admits one connection. The invitation accepts new connections for ten minutes. Established sessions continue when it expires.
4. For recurring access, select **使用固定连接密码** (Use a fixed password). For unattended access, also enable **自动接受已验证的连接** (Automatically accept authenticated connections) before starting the listener. The default limit is four controllers and can be set from 1 to 16. The host stores a salted PBKDF2-SHA256 verifier. Run `Remote.Host --start` to start listening with the saved settings next time.

### Keep sharing after closing an outer Windows RDP connection

When Remote.Host runs inside a Windows RDP session, its display belongs to that session. Closing the outer client can detach the display while the host process continues running. Start sharing, then expand **关闭外层 mstsc 后继续共享** in the host window to move your desktop back to the physical console. [How Windows attaches terminals to sessions](https://learn.microsoft.com/en-us/windows/win32/termserv/consoles-vs-terminals)

- **立即切换并断开 mstsc** (Switch now and disconnect mstsc) moves the unlocked session to an available physical console and disconnects the outer RDP client. Reconnect to the same assistance address with the same `share` credentials. Anyone at the machine can now see and operate the desktop.
- Enable **关闭外层 mstsc 时自动切换到物理屏幕** (Automatically switch to the physical console on mstsc disconnect) once to save the preference. When you reconnect to the outer RDP session and unlock Windows, the host prepares for the next disconnect. The transfer requires an unlocked session and an empty physical console. If policy locks on disconnect, use **Switch now** while the outer client is open.
- If you already closed the outer client and Windows locked the session, reconnect to the system RDP port with your Windows account or unlock the computer locally before transferring. Windows must grant your account permission to connect the session. On a server without a physical console, you can connect DotNetDesk directly to system RDP. Signing out ends that user's Remote.Host process.

### Resume after locking Windows

Approved assistance connections stay open and show a waiting screen while Windows is locked. Screen capture, remote input, clipboard sharing and system audio pause. To resume, unlock locally or sign in to the same Windows account through the system Remote Desktop service if enabled. Windows handles sign-in authentication. The `share` account uses separate assistance credentials. [Windows workstation locking](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-lockworkstation)

### Linux physical desktops

Start Remote.Host from the desktop user's Xorg/X11 session to share that X screen. XTEST provides keyboard and mouse input. The host uses DAMAGE, XFIXES and MIT-SHM when available to reduce screen reads and copies. Starting the host under Xvfb shares that virtual screen. Native Wayland capture is currently unsupported.

Linux system audio capture requires `parec` and a working PulseAudio or PipeWire-Pulse output monitor. Opening a client drive in the Linux file manager needs `gio`, the GVfs WebDAV backend and the desktop user's D-Bus session. On Windows the host captures system audio through WASAPI loopback. Neither capture path requires FFmpeg.

## Display, clipboard, files and sound

| Feature | RDP | VNC |
| --- | --- | --- |
| Display and input | Bitmap updates, mouse, wheel, scan codes and Unicode input. Remote.Host sends changed regions when the screen changes | Negotiates RFB 3.3, 3.7 or 3.8. Supports Raw, CopyRect, RRE, CoRRE, Hextile, Zlib, ZRLE, Tight and Tight JPEG |
| Text clipboard | Bidirectional Unicode text over `cliprdr` | Uses the clipboard messages and extensions the server supports |
| Files | The desktop app can share a folder read-only by default. In the browser, drop files to paste into an open remote folder, or download files copied on the remote desktop | Native uploads with the TightVNC 2 file-transfer extension. Other servers can exchange files through the session transfer page in a remote browser |
| Sound | Plays remote system audio when the server negotiates `rdpsnd` | Direct playback with the QEMU Audio extension. A remote browser can also share an audio source through the session transfer page |

- Select a shared directory in the desktop app's connection options. When connecting to Windows system RDP, open `\\tsclient\Share` in the remote File Explorer. On Remote.Host, open the client's redirected drive from the host window. Windows drive mappings use WebClient and Linux mounts use GVfs. The host window also provides a **文件传输…** (File transfer) browser.
- Focus the remote screen to use the local copy and paste shortcuts. Automatic browser clipboard sync requires HTTPS or loopback and permission to access the clipboard. The **剪贴板** (Clipboard) and **文件与声音** (Files and sound) toolbar controls are available on phones and when clipboard access is restricted.
- In Microsoft's client, go to **Show Options → Local Resources** to enable the clipboard. Select drives under **More** and choose **Play on this computer** in the remote audio settings. For VNC browser transfers, the remote browser must be able to reach the gateway.
- Choose **原始像素** (Original pixels) in the desktop app to inspect small text. Enable audio before connecting. Playback requires a negotiated audio channel and sound playing on the remote computer.

The RDP client supports direct TCP, TLS 1.2/1.3 and bitmap updates. NLA defaults to CredSSP 5/6 with public-key binding. Legacy CredSSP 2–4 requires per-connection confirmation. VNC authentication includes classic VNC, Tight, VeNCrypt, Apple Remote Desktop type 30 and full-session RSA-AES types 5/129. Microsoft RD Gateway, UDP graphics transport, AVC and RealVNC cloud relay are currently unsupported.

## Deploy the browser gateway on a LAN

~~~sh
dotnet publish src/Remote.Web -c Release -o artifacts/web
~~~

Create `appsettings.json` in the publish directory, `artifacts/web`. This example serves HTTPS on port `5443`. Replace the example subnet, targets and certificate path. The certificate must cover the hostname or IP that browsers use and be trusted by those devices.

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

Place the certificate in the publish directory. If the PFX has a password, supply it through `Kestrel__Certificates__Default__Password`. From that directory, run `dotnet Remote.Web.dll`, then open the gateway's HTTPS address on a phone or computer.

LAN sessions require HTTPS and a target list. Admit browsers by source subnet with `AllowedClientNetworks`, or set `Gateway__AccessToken` to require a shared token for access. Set `AllowedTargets` to `["*"]` to let authorized clients enter any target. Run the gateway on a machine you trust with session credentials.

## Development, NuGet and support

~~~sh
dotnet build RemoteDesktop.slnx -c Release
dotnet test tests/Remote.Tests/Remote.Tests.csproj -c Release
dotnet publish src/Remote.Host -c Release -r linux-arm64 --self-contained true -o artifacts/host-linux-arm64
~~~

For other architectures, replace `linux-arm64` with `linux-x64` or `win-x64`. Deploy the entire publish directory. On a Windows desktop with WebClient, append `-e DOTNETDESK_TEST_EXPLORER=1` to the test command to exercise actual drive mappings. With a Release build, Node.js and the Playwright Chromium and WebKit browsers installed, run `node tests/Interop/mobile_web.cjs` to exercise mobile input, clipboard, file transfer and audio.

Run `dotnet add package DotNetDesk.Core --version 1.0.0` in your .NET 10 application to use the published client library. [NuGet package](https://www.nuget.org/packages/DotNetDesk.Core/1.0.0) · [API example](src/Remote.Core/README.md)

Issues and pull requests are welcome in Chinese or English. If downloads are slow in mainland China, use `dotnet restore RemoteDesktop.slnx --source "<trusted NuGet mirror URL>"` with your organization's package mirror. For connection issues, include the client, server product and versions, connection stage, error code and reproduction steps. Remove passwords, private keys and private network addresses. [Chinese NuGet restore guide](https://learn.microsoft.com/zh-cn/nuget/consume-packages/package-restore) · [GitHub Issues](https://github.com/donet-org-cn/DotNetDesk/issues)

The source is licensed under 0BSD. Dependencies retain their respective licenses. [Full license](LICENSE)
