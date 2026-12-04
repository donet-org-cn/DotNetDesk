using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Remote.Host;

// An authorization belongs to one RDP attachment. A lock received after disconnect also
// revokes a transfer that is still queued on the window dispatcher.
internal sealed class ConsoleHandoffRequest(uint console)
{
    internal uint Console { get; } = console;
    private volatile bool canceled;
    internal bool Canceled => canceled;
    private bool disconnected;

    internal void Cancel() => canceled = true;

    internal bool OnSessionChange(nint reason)
    {
        if (reason is 1 or 2 or 3 or 5 or 6 or 7 or 11) Cancel();
        if (Canceled || disconnected || reason != 4) return false; // WTS_REMOTE_DISCONNECT
        disconnected = true;
        return true;
    }
}

// Only the process's own session may be moved, and only to the physically attached console.
internal static class WindowsConsoleHandoff
{
    private const int Active = 0, Disconnected = 4;
    private const int UserName = 5, ClientProtocolType = 16, SessionInfoEx = 25;
    private const uint NoConsole = uint.MaxValue;
    internal static readonly uint CurrentSession = GetCurrentSession();

    private static uint GetCurrentSession()
    {
        using var process = Process.GetCurrentProcess();
        return (uint)process.SessionId;
    }

    internal readonly record struct Snapshot(uint Source, uint Console, int State, bool Unlocked,
        bool InputDesktop, bool Remote, bool EmptyConsole);

    internal static string? Unavailable(Snapshot state, uint? preparedConsole = null, bool afterDisconnect = false)
    {
        if (state.Source is 0 or NoConsole || state.Console is 0 or NoConsole)
            return "Windows 未连接物理控制台。请用 Windows 账户重新连接系统远程桌面。";
        if (state.Source == state.Console) return "当前会话已在物理屏幕上，可以直接连接协助端口。";
        if (preparedConsole is { } expected && state.Console != expected)
            return "物理控制台已改变。请在当前桌面重新选择切换。";
        if (!state.EmptyConsole) return "物理控制台已有登录用户，或 Windows 未允许确认其空闲状态。";
        if (!state.Unlocked || !state.InputDesktop)
            return "Windows 桌面已锁定或不可访问。请先使用 Windows 账户登录并解锁。";
        bool expectedState = afterDisconnect ? preparedConsole != null && state.State == Disconnected : state.State == Active && state.Remote;
        if (!expectedState)
            return "当前会话还未准备好。请先用外层 mstsc 登录并解锁。";
        return null;
    }

    internal static uint Prepare()
    {
        var state = Read();
        if (Unavailable(state) is { } error) throw new InvalidOperationException(error);
        return state.Console;
    }

    internal static void Transfer(uint preparedConsole, ConsoleHandoffRequest? request, CancellationToken token)
    {
        var state = Read();
        if (Unavailable(state, preparedConsole, request != null) is { } error) throw new InvalidOperationException(error);
        token.ThrowIfCancellationRequested();
        if (request?.Canceled == true) throw new InvalidOperationException("Windows 会话状态已改变，本次自动切换已取消。");
        // An empty (non-null) password asks Windows to authorize the caller as the session owner.
        if (!WTSConnectSessionW(CurrentSession, preparedConsole, string.Empty, true))
        {
            var errorCode = Marshal.GetLastPInvokeError();
            var detail = new Win32Exception(errorCode).Message;
            throw new InvalidOperationException($"Windows 拒绝了控制台切换（Win32 {errorCode}，{detail}）。请核对账户的会话连接权限，或用 Windows 账户重新连接系统远程桌面。");
        }
    }

    internal static Snapshot Read()
    {
        uint console = WTSGetActiveConsoleSessionId();
        var (state, unlocked) = ReadSessionState();
        bool remote = state == Active && ReadNumber(CurrentSession, ClientProtocolType, sizeof(short)) == 2;
        return new(CurrentSession, console, state, unlocked, WindowsDesktop.Available, remote,
            console is not (0 or NoConsole) && console != CurrentSession && ConsoleIsEmpty(console));
    }

    // OpenInputDesktop can return the would-be desktop even when its RDP terminal is detached.
    internal static bool HasActiveDesktop()
    {
        var (state, unlocked) = ReadSessionState();
        return state == Active && unlocked ||
            state == -1 && CurrentSession != 0 && CurrentSession == WTSGetActiveConsoleSessionId();
    }

    private static (int State, bool Unlocked) ReadSessionState()
    {
        int state = -1;
        bool unlocked = false;
        if (WTSQuerySessionInformationW(0, CurrentSession, SessionInfoEx, out var info, out int length))
        {
            try
            {
                // WTSINFOEXW level 1 starts at offset 8 (the native union is aligned for LARGE_INTEGER).
                if (info != 0 && length >= 20 && Marshal.ReadInt32(info) == 1 &&
                    (uint)Marshal.ReadInt32(info, 8) == CurrentSession)
                {
                    state = Marshal.ReadInt32(info, 12);
                    unlocked = Marshal.ReadInt32(info, 16) == 1;
                }
            }
            finally { WTSFreeMemory(info); }
        }
        return (state, unlocked);
    }

    private static int ReadNumber(uint session, int kind, int size)
    {
        if (!WTSQuerySessionInformationW(0, session, kind, out var info, out int length)) return -1;
        try
        {
            if (info == 0 || length < size) return -1;
            return size == sizeof(short) ? Marshal.ReadInt16(info) : Marshal.ReadInt32(info);
        }
        finally { WTSFreeMemory(info); }
    }

    private static bool ConsoleIsEmpty(uint session)
    {
        if (!WTSQuerySessionInformationW(0, session, UserName, out var info, out int length)) return false;
        try { return info != 0 && length >= sizeof(char) && Marshal.ReadInt16(info) == 0; }
        finally { WTSFreeMemory(info); }
    }

    [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    private static extern bool WTSQuerySessionInformationW(nint server, uint session, int kind, out nint buffer, out int bytes);
    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(nint buffer);
    [DllImport("wtsapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSConnectSessionW(uint session, uint destination, string password, bool wait);
}
