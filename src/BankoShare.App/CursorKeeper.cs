using System.Runtime.InteropServices;
using BankoShare.Core;

namespace BankoShare.App;

/// <summary>
/// Windows does not draw the pointer on a computer with no mouse, even while another computer moves it there.
/// Turning on the Mouse Keys accessibility feature counts as a mouse, so Windows shows the pointer again; Deskflow
/// and Synergy do the same. With MKF_REPLACENUMBERS the number pad keeps typing numbers while Num Lock is on.
/// The feature is left on afterwards: switching it off again can leave the pointer invisible even with a mouse
/// (Deskflow's finding). Only reads and changes this one accessibility setting; no device or driver is involved.
/// </summary>
internal static class CursorKeeper
{
    private const uint GetMouseKeys = 0x0036, SetMouseKeys = 0x0037, SendChange = 0x2;
    private const uint Available = 0x2, On = 0x1, ReplaceNumbers = 0x80;
    private const int MousePresent = 19, CursorShowing = 0x1, CursorSuppressed = 0x2;
    private static readonly object Gate = new();
    private static bool reported, failed;

    /// <summary>
    /// Cheap enough for every second. <paramref name="controlled"/>: another computer moves the pointer here, so a
    /// pointer Windows suppresses (it decided input comes from touch or pen, or from no mouse) must be shown too.
    /// </summary>
    public static void Ensure(bool controlled)
    {
        try
        {
            var noMouse = GetSystemMetrics(MousePresent) == 0;
            var suppressed = false;
            if (!noMouse && controlled)
            {
                var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
                // An application hiding the pointer (a game, a video) shows as 0 and is left alone.
                suppressed = GetCursorInfo(ref info) && (info.Flags & CursorSuppressed) != 0 && (info.Flags & CursorShowing) == 0;
            }
            if (!noMouse && !suppressed) return;
            lock (Gate)
            {
                var keys = new MouseKeys { Size = (uint)Marshal.SizeOf<MouseKeys>() };
                if (!SystemParametersInfo(GetMouseKeys, keys.Size, ref keys, 0)) { Fail("okunamadı", Marshal.GetLastWin32Error()); return; }
                const uint wanted = Available | On | ReplaceNumbers;
                // The low byte holds the settings; higher bits only report state (mouse mode, selected button).
                // Comparing those would set the feature, and broadcast the change to every window, each second.
                if ((keys.Flags & 0xFF) == wanted) return;
                keys.Flags = wanted;
                if (!SystemParametersInfo(SetMouseKeys, keys.Size, ref keys, SendChange)) { Fail("açılamadı", Marshal.GetLastWin32Error()); return; }
                Diag.Write(noMouse
                    ? "Bu bilgisayarda fare takılı değil: imlecin görünmesi için Windows'un Fare Tuşları özelliği açıldı (Num Lock açıkken sayısal tuşlar rakam yazar)"
                    : "Windows imleci gizliyordu: imlecin görünmesi için Fare Tuşları özelliği açıldı (Num Lock açıkken sayısal tuşlar rakam yazar)");
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { Fail(e.Message, 0); }
    }

    /// <summary>One line at start-up, so a log shows how this computer stood.</summary>
    public static void Report()
    {
        if (reported) return;
        reported = true;
        var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        var keys = new MouseKeys { Size = (uint)Marshal.SizeOf<MouseKeys>() };
        var cursor = GetCursorInfo(ref info) ? $"0x{info.Flags:X}" : "?";
        var mouseKeys = SystemParametersInfo(GetMouseKeys, keys.Size, ref keys, 0) ? $"0x{keys.Flags:X}" : "?";
        var devices = MouseDevices.Names();
        var physical = MouseDevices.PhysicalCount();
        Diag.Write($"Fare: {(GetSystemMetrics(MousePresent) != 0 ? "var" : "takılı değil")}, fare aygıtı {physical} (toplam {devices.Count}), imleç durumu {cursor}, Fare Tuşları {mouseKeys}");
    }

    private static void Fail(string what, int error)
    {
        if (failed) return;
        failed = true;
        Diag.Write($"Fare Tuşları {what} (hata {error}); fare takılı değilken imleç görünmeyebilir");
    }

    [StructLayout(LayoutKind.Sequential)] private struct MouseKeys { public uint Size, Flags, MaxSpeed, TimeToMaxSpeed, CtrlSpeed, Reserved1, Reserved2; }
    [StructLayout(LayoutKind.Sequential)] private struct CursorInfo { public int Size, Flags; public nint Cursor; public int X, Y; }
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SystemParametersInfo(uint action, uint param, ref MouseKeys value, uint flags);
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CursorInfo info);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
}
