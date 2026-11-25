using System.Windows;
using System.Windows.Media;

namespace Nf10.Desktop.Utilities;

internal static class ShimmerGeometry
{
    public static Geometry CreateClip(Size size, CornerRadius radius)
    {
        if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height)
            || size.Width <= 0 || size.Height <= 0)
            return Geometry.Empty;

        var limit = Math.Min(size.Width, size.Height) / 2;
        double Corner(double value) => double.IsFinite(value) ? Math.Clamp(value, 0, limit) : 0;
        var tl = Corner(radius.TopLeft);
        var tr = Corner(radius.TopRight);
        var br = Corner(radius.BottomRight);
        var bl = Corner(radius.BottomLeft);
        if (tl == tr && tl == br && tl == bl)
        {
            var rectangle = new RectangleGeometry(new Rect(size), tl, tl);
            rectangle.Freeze();
            return rectangle;
        }

        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            void Arc(Point end, double corner)
            {
                if (corner > 0)
                    context.ArcTo(end, new Size(corner, corner), 0, false, SweepDirection.Clockwise, true, false);
                else
                    context.LineTo(end, true, false);
            }

            context.BeginFigure(new Point(tl, 0), true, true);
            context.LineTo(new Point(size.Width - tr, 0), true, false);
            Arc(new Point(size.Width, tr), tr);
            context.LineTo(new Point(size.Width, size.Height - br), true, false);
            Arc(new Point(size.Width - br, size.Height), br);
            context.LineTo(new Point(bl, size.Height), true, false);
            Arc(new Point(0, size.Height - bl), bl);
            context.LineTo(new Point(0, tl), true, false);
            Arc(new Point(tl, 0), tl);
        }
        geometry.Freeze();
        return geometry;
    }
}
