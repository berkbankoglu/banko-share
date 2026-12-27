using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using BankoShare.Core;

namespace BankoShare.App;

/// <summary>
/// Draws the pointer itself when Windows does not. On a computer with no mouse Windows hides the pointer even while
/// another computer moves it, and turning on Mouse Keys (see <see cref="CursorKeeper"/>) does not bring it back
/// on every Windows version. This is a small topmost window that lets every click through, never takes focus and
/// sits where the pointer is, showing the current pointer shape (or an arrow when the shape cannot be drawn).
/// It shows only while Windows reports the pointer hidden, and only on a computer with no mouse or while another
/// computer controls this one, so an application that hides the pointer on purpose is otherwise left alone.
/// It cannot rise above the Start menu or Alt+Tab, which Windows keeps above every application window.
/// </summary>
internal sealed class PointerOverlay : IDisposable
{
    private const uint WmUpdate = 0x8002, WmTimer = 0x0113, WmQuit = 0x0012; // WM_APP + 2
    private const int CursorShowing = 0x1;
    private const string ClassName = "BankoShare.PointerOverlay";
    private readonly Func<(bool Controlled, bool Away)> state;
    private readonly Thread thread;
    private readonly ManualResetEventSlim ready = new();
    private Native.WndProc? proc;
    private nint window, drawn;
    private uint threadId;
    private int hotX, hotY, pending;
    private bool visible, physicalMouse = true, announced;
    private long physicalCheckedAt;

    /// <param name="state">Polled on the overlay thread: a peer controls this computer; this computer's own pointer is on a peer.</param>
    public PointerOverlay(Func<(bool Controlled, bool Away)> state)
    {
        this.state = state;
        thread = new Thread(Run) { IsBackground = true, Name = "Banko Share pointer overlay" };
        thread.Start();
        ready.Wait();
    }

    /// <summary>Any thread, never blocks: the pointer was moved here, so follow it now instead of at the next tick.</summary>
    public void Poke()
    {
        if (threadId != 0 && Interlocked.Exchange(ref pending, 1) == 0) Native.PostThreadMessage(threadId, WmUpdate, 0, 0);
    }

    private void Run()
    {
        try
        {
            threadId = Native.GetCurrentThreadId();
            var module = Native.GetModuleHandle(null);
            proc = (hwnd, message, w, l) => message == 0x0084 ? -1 : Native.DefWindowProc(hwnd, message, w, l); // WM_NCHITTEST: HTTRANSPARENT
            var cls = new Native.WndClassEx { Size = (uint)Marshal.SizeOf<Native.WndClassEx>(), Proc = proc, Instance = module, ClassName = ClassName };
            Native.RegisterClassEx(ref cls);
            // Layered + transparent: clicks and hit tests go to the window below. Tool window: not on the taskbar or in Alt+Tab.
            const uint exStyle = 0x80000 | 0x20 | 0x8 | 0x80 | 0x08000000; // LAYERED | TRANSPARENT | TOPMOST | TOOLWINDOW | NOACTIVATE
            window = Native.CreateWindowEx(exStyle, ClassName, "", 0x80000000, -32000, -32000, 1, 1, 0, 0, module, 0); // WS_POPUP
            if (window == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "İmleç penceresi oluşturulamadı.");
            OverlayNative.SetTimer(window, 1, 50, 0);
        }
        catch (Exception e) { Diag.Write("İmleç çizilemeyecek: " + e.Message); window = 0; }
        ready.Set();
        if (window == 0) return;
        while (Native.GetMessage(out var msg, 0, 0, 0) > 0)
        {
            if (msg.Message is WmUpdate or WmTimer)
            {
                Volatile.Write(ref pending, 0);
                try { Update(); } catch (Exception e) when (e is ExternalException or ArgumentException or Win32Exception) { Hide(); }
                continue;
            }
            Native.TranslateMessage(ref msg); Native.DispatchMessage(ref msg);
        }
        Native.DestroyWindow(window);
    }

    private void Update()
    {
        var now = Environment.TickCount64;
        if (now - physicalCheckedAt > 3000)
        {
            physicalCheckedAt = now;
            physicalMouse = MouseDevices.PhysicalCount() > 0;
        }
        var (controlled, away) = state();
        var info = new OverlayNative.CursorInfo { Size = Marshal.SizeOf<OverlayNative.CursorInfo>() };
        // Away: this computer's pointer is parked and hidden on purpose while it works on a peer.
        if (away || physicalMouse && !controlled) { Hide(); return; }
        if (!OverlayNative.GetCursorInfo(ref info))
        {
            if (!controlled || !Native.GetCursorPos(out var point)) { Hide(); return; }
            info.X = point.X; info.Y = point.Y; info.Cursor = 0;
        }
        else if ((info.Flags & CursorShowing) != 0 && info.Cursor != 0) { Hide(); return; }

        // A disappearing popup can invalidate its cursor between GetCursorInfo and
        // GetIconInfo. Keep a usable pointer even if that cursor cannot be copied.
        var cursor = info.Cursor != 0 ? info.Cursor : OverlayNative.LoadCursor(0, 32512); // IDC_ARROW
        if (cursor != drawn || !visible)
        {
            try { Draw(cursor); }
            catch (Exception e) when (e is ExternalException or ArgumentException or Win32Exception)
            {
                var (arrow, x, y) = Arrow();
                using (arrow) Show(arrow);
                hotX = x; hotY = y; drawn = cursor;
            }
        }
        // Topmost again on every move: another topmost window may have come up meanwhile.
        Native.SetWindowPos(window, -1, info.X - hotX, info.Y - hotY, 0, 0, 0x0001 | 0x0010 | 0x0040); // NOSIZE | NOACTIVATE | SHOWWINDOW
        if (visible) return;
        visible = true;
        if (announced) return;
        announced = true;
        Diag.Write($"Windows imleci göstermiyor ({(physicalMouse ? "bu bilgisayar kontrol ediliyor" : "fare takılı değil")}); imleci Banko Share çiziyor");
    }

    private void Hide()
    {
        if (!visible) return;
        visible = false;
        Native.ShowWindowAsync(window, 0);
    }

    /// <summary>The pointer's own picture when it has one with transparency (Windows' standard pointers do), an arrow otherwise.</summary>
    private void Draw(nint cursor)
    {
        Bitmap? picture = null;
        if (OverlayNative.GetIconInfo(cursor, out var icon))
        {
            try
            {
                // A black-and-white pointer (the classic text cursor) inverts the screen; it cannot be shown as a picture.
                if (icon.Color != 0)
                {
                    using var source = Icon.FromHandle(cursor);
                    var bitmap = source.ToBitmap();
                    if (HasPixels(bitmap)) { picture = bitmap; hotX = icon.HotX; hotY = icon.HotY; }
                    else bitmap.Dispose();
                }
            }
            finally
            {
                if (icon.Mask != 0) OverlayNative.DeleteObject(icon.Mask);
                if (icon.Color != 0) OverlayNative.DeleteObject(icon.Color);
            }
        }
        if (picture == null) (picture, hotX, hotY) = Arrow();
        using (picture) Show(picture);
        drawn = cursor;
    }

    private static bool HasPixels(Bitmap bitmap)
    {
        for (var y = 0; y < bitmap.Height; y++)
            for (var x = 0; x < bitmap.Width; x++)
                if (bitmap.GetPixel(x, y).A > 0) return true;
        return false;
    }

    /// <summary>A white arrow with a dark rim, the size of the standard pointer at the primary monitor's scale.</summary>
    private static (Bitmap, int, int) Arrow()
    {
        var size = Math.Max(32, OverlayNative.GetSystemMetrics(13)); // SM_CXCURSOR
        var s = size / 32f;
        var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        PointF[] arrow = [new(1, 1), new(1, 23), new(6.5f, 18), new(10.5f, 26.5f), new(14, 25), new(10, 16.5f), new(17.5f, 16.5f)];
        using var path = new GraphicsPath();
        path.AddPolygon([.. arrow.Select(p => new PointF(p.X * s, p.Y * s))]);
        using (var fill = new SolidBrush(Color.White)) g.FillPath(fill, path);
        using (var rim = new Pen(Color.Black, Math.Max(1f, 1.2f * s)) { LineJoin = LineJoin.Round }) g.DrawPath(rim, path);
        return (bitmap, (int)Math.Round(s), (int)Math.Round(s));
    }

    /// <summary>Per-pixel transparency through UpdateLayeredWindow; GDI+ hands over a premultiplied bitmap.</summary>
    private void Show(Bitmap picture)
    {
        var screen = OverlayNative.GetDC(0);
        var memory = OverlayNative.CreateCompatibleDC(screen);
        var bitmap = picture.GetHbitmap(Color.FromArgb(0));
        var old = OverlayNative.SelectObject(memory, bitmap);
        try
        {
            var size = new OverlayNative.Size { Cx = picture.Width, Cy = picture.Height };
            var source = new Native.Point();
            var blend = new OverlayNative.Blend { Op = 0, Flags = 0, Alpha = 255, Format = 1 }; // AC_SRC_OVER, AC_SRC_ALPHA
            if (!OverlayNative.UpdateLayeredWindow(window, screen, 0, ref size, memory, ref source, 0, ref blend, 2)) // ULW_ALPHA
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            OverlayNative.SelectObject(memory, old);
            OverlayNative.DeleteObject(bitmap);
            OverlayNative.DeleteDC(memory);
            OverlayNative.ReleaseDC(0, screen);
        }
    }

    public void Dispose()
    {
        if (threadId != 0) Native.PostThreadMessage(threadId, WmQuit, 0, 0);
        thread.Join(TimeSpan.FromSeconds(2));
        ready.Dispose();
    }
}

/// <summary>Mice Windows knows of, from the raw input device list. Remote Desktop's virtual mouse is always there and does not count.</summary>
internal static class MouseDevices
{
    public static int PhysicalCount() => Names().Count(n => !n.Contains("RDP_MOU", StringComparison.OrdinalIgnoreCase));

    public static List<string> Names()
    {
        var size = (uint)Marshal.SizeOf<OverlayNative.RawInputDevice>();
        uint count = 0;
        if (OverlayNative.GetRawInputDeviceList(null, ref count, size) == uint.MaxValue || count == 0) return [];
        var list = new OverlayNative.RawInputDevice[count];
        var got = OverlayNative.GetRawInputDeviceList(list, ref count, size);
        if (got == uint.MaxValue) return [];
        List<string> names = [];
        foreach (var device in list.Take((int)got))
        {
            if (device.Type != 0) continue; // RIM_TYPEMOUSE
            uint length = 0;
            OverlayNative.GetRawInputDeviceInfo(device.Handle, 0x20000007, null, ref length); // RIDI_DEVICENAME
            var name = new StringBuilder((int)length + 1);
            names.Add(OverlayNative.GetRawInputDeviceInfo(device.Handle, 0x20000007, name, ref length) == uint.MaxValue ? "?" : name.ToString());
        }
        return names;
    }
}

internal static class OverlayNative
{
    [StructLayout(LayoutKind.Sequential)] internal struct CursorInfo { public int Size, Flags; public nint Cursor; public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] internal struct IconInfo { public bool IsIcon; public int HotX, HotY; public nint Mask, Color; }
    [StructLayout(LayoutKind.Sequential)] internal struct Size { public int Cx, Cy; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] internal struct Blend { public byte Op, Flags, Alpha, Format; }
    [StructLayout(LayoutKind.Sequential)] internal struct RawInputDevice { public nint Handle; public uint Type; }

    [DllImport("user32.dll")] internal static extern bool GetCursorInfo(ref CursorInfo info);
    [DllImport("user32.dll")] internal static extern bool GetIconInfo(nint icon, out IconInfo info);
    [DllImport("user32.dll")] internal static extern nint LoadCursor(nint instance, int name);
    [DllImport("user32.dll")] internal static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] internal static extern nint SetTimer(nint hwnd, nint id, uint ms, nint callback);
    [DllImport("user32.dll")] internal static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] internal static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool UpdateLayeredWindow(nint hwnd, nint dstDc, nint dstPoint, ref Size size, nint srcDc, ref Native.Point srcPoint, int key, ref Blend blend, int flags);
    [DllImport("gdi32.dll")] internal static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] internal static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] internal static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] internal static extern bool DeleteObject(nint obj);
    [DllImport("user32.dll", SetLastError = true)] internal static extern uint GetRawInputDeviceList([Out] RawInputDevice[]? list, ref uint count, uint size);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern uint GetRawInputDeviceInfo(nint device, uint command, StringBuilder? data, ref uint size);
}
