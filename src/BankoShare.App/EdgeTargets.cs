using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using BankoShare.Core;

namespace BankoShare.App;

internal sealed class EdgeTargets : IDisposable
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(45) };
    private readonly ShareController controller;
    private readonly Action<FrameworkElement,string> attach;
    private Window? strip;
    private (string Id, RectI Area)? current;
    private PointI? start;
    private bool moved;

    public EdgeTargets(ShareController controller, Action<FrameworkElement,string> attach)
    {
        this.controller = controller;
        this.attach = attach;
        timer.Tick += (_,_) => Refresh();
        timer.Start();
    }

    private (string Id, RectI Area)? Find(PointI cursor)
    {
        var s = controller.Snapshot();
        if (s.Paused || s.ControllingName != null || s.ControlledByName != null ||
            !s.Options.SwitchingEnabled || !s.Options.ShareClipboard || !s.Options.ShareFiles) return null;
        var offset = s.Layout.OffsetOf(s.Local.Id);
        foreach (var local in s.Layout.RectsOf(s.Local))
        {
            if (!local.Contains(cursor + offset)) continue;
            foreach (var p in s.Peers)
            {
                if (!p.Connected || p.Paused || p.LogonScreen || p.Device == null) continue;
                foreach (var other in s.Layout.RectsOf(p.Device))
                    if (DropEdge.Segment(local, other) is RectI area && area.DistanceSquared(cursor + offset) <= 120 * 120)
                        return (p.Id, area.Offset(default(PointI) - offset));
            }
        }
        return null;
    }

    private void Refresh()
    {
        if ((Native.GetAsyncKeyState(1) & 0x8000) == 0 || !Native.GetCursorPos(out var pos))
        {
            start = null;
            moved = false;
            Hide();
            return;
        }
        var cursor = new PointI(pos.X,pos.Y);
        start ??= cursor;
        var delta = cursor - start.Value;
        moved |= Math.Abs(delta.X) + Math.Abs(delta.Y) >= 5;
        if (!moved) return;
        var target = Find(cursor);
        if (target == current) return;
        Hide();
        if (target is not { } t) return;
        var r = t.Area;
        strip = new Window { WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            ShowActivated = false, ShowInTaskbar = false, Topmost = true, AllowsTransparency = true,
            Width = 1, Height = 1, Background = new SolidColorBrush(Color.FromArgb(205,37,170,108)) };
        attach(strip,t.Id);
        current = t;
        strip.Show();
        Native.SetWindowPos(new WindowInteropHelper(strip).Handle,-1,r.Left,r.Top,r.Width,r.Height,0x10);
    }

    private void Hide()
    {
        strip?.Close();
        strip = null;
        current = null;
    }

    public void Dispose() { timer.Stop(); Hide(); }
}
