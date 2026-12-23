using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace TileWall.Views;

/// <summary>Hand-drawn vector glyphs that do not depend on a Segoe PUA code point.</summary>
internal static class AppIcons
{
    // Source: assets/ui-icons/WindowsUpdate.svg; keep both paths in sync.
    internal static PathIcon WindowsUpdate()
    {
        var geometry = new PathGeometry { FillRule = FillRule.EvenOdd };
        var shield = new PathFigure { StartPoint = new Point(8, 1.2), IsClosed = true };
        shield.Segments.Add(new BezierSegment
        {
            Point1 = new Point(8, 1.2), Point2 = new Point(10.6, 2.2), Point3 = new Point(12.7, 2.9),
        });
        shield.Segments.Add(new BezierSegment
        {
            Point1 = new Point(13.35, 3.1), Point2 = new Point(13.7, 3.55), Point3 = new Point(13.7, 4.2),
        });
        shield.Segments.Add(new LineSegment { Point = new Point(13.7, 7.25) });
        shield.Segments.Add(new BezierSegment
        {
            Point1 = new Point(13.7, 10.65), Point2 = new Point(11.35, 13.05), Point3 = new Point(8, 14.65),
        });
        shield.Segments.Add(new BezierSegment
        {
            Point1 = new Point(4.65, 13.05), Point2 = new Point(2.3, 10.65), Point3 = new Point(2.3, 7.25),
        });
        shield.Segments.Add(new LineSegment { Point = new Point(2.3, 4.2) });
        shield.Segments.Add(new BezierSegment
        {
            Point1 = new Point(2.3, 3.55), Point2 = new Point(2.65, 3.1), Point3 = new Point(3.3, 2.9),
        });
        shield.Segments.Add(new BezierSegment
        {
            Point1 = new Point(5.4, 2.2), Point2 = new Point(8, 1.2), Point3 = new Point(8, 1.2),
        });
        geometry.Figures.Add(shield);

        var arrow = new PathFigure { StartPoint = new Point(7, 4.4), IsClosed = true };
        arrow.Segments.Add(new LineSegment { Point = new Point(9, 4.4) });
        arrow.Segments.Add(new LineSegment { Point = new Point(9, 7.9) });
        arrow.Segments.Add(new LineSegment { Point = new Point(10.5, 7.9) });
        arrow.Segments.Add(new LineSegment { Point = new Point(8, 10.5) });
        arrow.Segments.Add(new LineSegment { Point = new Point(5.5, 7.9) });
        arrow.Segments.Add(new LineSegment { Point = new Point(7, 7.9) });
        geometry.Figures.Add(arrow);

        return new PathIcon
        {
            Data = geometry,
            Width = 16,
            Height = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }
}
