using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;

namespace TDPdf.Services
{
    /// <summary>
    /// The direction a run of text is read in, and boxes and points turned so that it reads straight
    /// across.
    /// </summary>
    /// <remarks>
    /// Text on a rotated page, up the side of a chart or across a drawing does not run left to right
    /// in the page's frame, so sorting its letters by their left edge scrambles it. Turned by minus
    /// its own angle it does: x is then the reading direction and y is up from the baseline, and
    /// everything written for upright text applies unchanged. At 0 degrees the frame IS the page's
    /// and every number comes back exactly as it went in.
    /// </remarks>
    internal static class TextAngle
    {
        /// <summary>How far off a quarter turn a line may be and still count as one: OCR layers and hand-fed scans lean a little, each line differently.</summary>
        private const double QuarterSlack = 15;

        /// <summary>The direction, in whole degrees counter-clockwise from left-to-right (0 to 359); quarter turns are snapped.</summary>
        internal static int Of(Letter letter)
        {
            double dx = letter.EndBaseLine.X - letter.StartBaseLine.X, dy = letter.EndBaseLine.Y - letter.StartBaseLine.Y;
            var box = letter.BoundingBox;
            if (dx * dx + dy * dy < 1e-9) { dx = box.BottomRight.X - box.BottomLeft.X; dy = box.BottomRight.Y - box.BottomLeft.Y; }
            if (dx * dx + dy * dy < 1e-9 || !double.IsFinite(dx) || !double.IsFinite(dy)) return 0;

            // Letters flipped left to right advance backwards but still stand upright; they are read
            // the way they stand.
            double ux = box.TopLeft.X - box.BottomLeft.X, uy = box.TopLeft.Y - box.BottomLeft.Y;
            if (dx < 0 && uy > Math.Abs(ux) && Math.Abs(dy) < -dx) dx = -dx;
            return Snap(Math.Atan2(dy, dx) * 180 / Math.PI);
        }

        internal static int Snap(double degrees)
        {
            double quarter = Math.Round(degrees / 90) * 90;
            double d = Math.Abs(degrees - quarter) <= QuarterSlack ? quarter : Math.Round(degrees);
            return (((int)d % 360) + 360) % 360;
        }

        /// <summary>A point in the frame of text read at <paramref name="angle"/>.</summary>
        internal static (double X, double Y) ToFrame(int angle, double x, double y)
        {
            switch (angle)
            {
                case 0: return (x, y);
                case 90: return (y, -x);
                case 180: return (-x, -y);
                case 270: return (-y, x);
            }
            double a = angle * Math.PI / 180, cos = Math.Cos(a), sin = Math.Sin(a);
            return (x * cos + y * sin, y * cos - x * sin);
        }

        /// <summary>The extent, in the frame of text read at <paramref name="angle"/>, of a PdfPig box.</summary>
        internal static (double Left, double Bottom, double Right, double Top) BoxToFrame(int angle, PdfRectangle r) =>
            angle == 0 ? PdfBoxExtent.Of(r) : Extent(angle, new[]
            {
                (r.TopLeft.X, r.TopLeft.Y), (r.TopRight.X, r.TopRight.Y),
                (r.BottomLeft.X, r.BottomLeft.Y), (r.BottomRight.X, r.BottomRight.Y),
            });

        /// <summary>The same for an upright box on the page.</summary>
        internal static (double Left, double Bottom, double Right, double Top) BoxToFrame(
            int angle, double left, double bottom, double right, double top) =>
            angle == 0 ? (left, bottom, right, top)
                       : Extent(angle, new[] { (left, bottom), (right, bottom), (left, top), (right, top) });

        /// <summary>The upright box on the page around a box given in the frame of text read at <paramref name="angle"/>.</summary>
        internal static (double Left, double Bottom, double Right, double Top) BoxToPage(
            int angle, double left, double bottom, double right, double top) =>
            BoxToFrame((360 - angle) % 360, left, bottom, right, top);

        private static (double Left, double Bottom, double Right, double Top) Extent(int angle, (double X, double Y)[] corners)
        {
            double l = double.MaxValue, b = double.MaxValue, r = double.MinValue, t = double.MinValue;
            foreach (var (x, y) in corners)
            {
                var (fx, fy) = ToFrame(angle, x, y);
                l = Math.Min(l, fx); r = Math.Max(r, fx);
                b = Math.Min(b, fy); t = Math.Max(t, fy);
            }
            return (l, b, r, t);
        }
    }
}
