namespace BankoShare.Core;

public static class DropEdge
{
    public static RectI? Segment(RectI a, RectI b)
    {
        if (!a.Touches(b)) return null;
        int x = Math.Max(a.Left,b.Left), y = Math.Max(a.Top,b.Top);
        int w = Math.Min(18,a.Width), h = Math.Min(18,a.Height);
        return a.Right == b.Left || b.Right == a.Left
            ? new RectI(a.Right == b.Left ? a.Right-w : a.Left,y,w,Math.Min(a.Bottom,b.Bottom)-y)
            : new RectI(x,a.Bottom == b.Top ? a.Bottom-h : a.Top,Math.Min(a.Right,b.Right)-x,h);
    }
}
