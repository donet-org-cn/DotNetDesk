using System.Runtime.InteropServices;
using Remote.Core;

namespace Remote.Host;

// The capture connection owns these XIDs. Disconnecting it also destroys its damage and region objects.
internal sealed unsafe class X11Damage(nint connection, uint damage, uint region, byte eventType)
{
    internal static X11Damage? TryCreate(nint connection, uint root)
    {
        try
        {
            if (!X11FrameSource.QueryExtension(connection, "DAMAGE", out byte type) ||
                !X11FrameSource.QueryExtension(connection, "XFIXES", out _)) return null;
            if (Major(xcb_damage_query_version_reply(connection, xcb_damage_query_version(connection, 1, 1), 0)) != 1 ||
                Major(xcb_xfixes_query_version_reply(connection, xcb_xfixes_query_version(connection, 5, 0), 0)) < 2) return null;
            uint region = xcb_generate_id(connection), damage = xcb_generate_id(connection);
            if (!Success(connection, xcb_xfixes_create_region_checked(connection, region, 0, 0)) ||
                !Success(connection, xcb_damage_create_checked(connection, damage, root, 3))) return null;
            return new(connection, damage, region, type);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    internal Area Take()
    {
        bool changed = false;
        for (nint e; (e = xcb_poll_for_event(connection)) != 0; NativeMemory.Free((void*)e))
            changed |= Marshal.ReadByte(e) == eventType && (uint)Marshal.ReadInt32(e, 8) == damage;
        if (!changed) return default;

        // Atomically move all accumulated damage into our region. Later drawing starts a new notification.
        xcb_damage_subtract(connection, damage, 0, region);
        xcb_xfixes_region_extents(connection, region, region);
        nint bounds = xcb_xfixes_fetch_region_reply(connection, xcb_xfixes_fetch_region(connection, region), 0);
        if (bounds == 0) throw new IOException("无法读取 X11 屏幕更新区域。");
        try
        {
            return new(Marshal.ReadInt16(bounds, 8), Marshal.ReadInt16(bounds, 10),
                (ushort)Marshal.ReadInt16(bounds, 12), (ushort)Marshal.ReadInt16(bounds, 14));
        }
        finally { NativeMemory.Free((void*)bounds); }
    }
    private static int Major(nint reply)
    {
        if (reply == 0) return 0;
        try { return Marshal.ReadInt32(reply, 8); }
        finally { NativeMemory.Free((void*)reply); }
    }
    private static bool Success(nint c, uint cookie)
    {
        nint error = xcb_request_check(c, cookie);
        NativeMemory.Free((void*)error);
        return error == 0;
    }

    private const string Xcb = "libxcb.so.1", Damage = "libxcb-damage.so.0", Fixes = "libxcb-xfixes.so.0";
    [DllImport(Xcb)] private static extern uint xcb_generate_id(nint c);
    [DllImport(Xcb)] private static extern nint xcb_request_check(nint c, uint cookie);
    [DllImport(Xcb)] private static extern nint xcb_poll_for_event(nint c);
    [DllImport(Damage)] private static extern uint xcb_damage_query_version(nint c, uint major, uint minor);
    [DllImport(Damage)] private static extern nint xcb_damage_query_version_reply(nint c, uint cookie, nint error);
    [DllImport(Damage)] private static extern uint xcb_damage_create_checked(nint c, uint xid, uint drawable, byte level);
    [DllImport(Damage)] private static extern uint xcb_damage_subtract(nint c, uint damage, uint repair, uint parts);
    [DllImport(Fixes)] private static extern uint xcb_xfixes_query_version(nint c, uint major, uint minor);
    [DllImport(Fixes)] private static extern nint xcb_xfixes_query_version_reply(nint c, uint cookie, nint error);
    [DllImport(Fixes)] private static extern uint xcb_xfixes_create_region_checked(nint c, uint region, uint count, nint rectangles);
    [DllImport(Fixes)] private static extern uint xcb_xfixes_region_extents(nint c, uint destination, uint source);
    [DllImport(Fixes)] private static extern uint xcb_xfixes_fetch_region(nint c, uint region);
    [DllImport(Fixes)] private static extern nint xcb_xfixes_fetch_region_reply(nint c, uint cookie, nint error);
}
