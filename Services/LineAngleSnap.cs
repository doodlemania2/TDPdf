namespace TDPdf.Services
{
    /// <summary>
    /// Shift while drawing a line: turns the line to the nearest multiple of 45 degrees, keeping its end
    /// on the page. Pure, in canvas units.
    /// </summary>
    public static class LineAngleSnap
    {
        public const double StepDegrees = 45;

        /// <summary>
        /// Where the line from <paramref name="start"/> should end for a pointer at
        /// <paramref name="pointer"/>: the nearest fixed angle, as long as the pointer has gone in that
        /// direction. An end that would leave the page is pulled back along the line, so the angle
        /// survives; moving it straight to the edge would bend the line.
        /// </summary>
        public static (double X, double Y) End(
            (double X, double Y) start, (double X, double Y) pointer, double pageWidth, double pageHeight)
        {
            double dx = pointer.X - start.X, dy = pointer.Y - start.Y;
            if (dx == 0 && dy == 0) return pointer;

            double angle = Math.Round(Math.Atan2(dy, dx) * 180 / Math.PI / StepDegrees) * StepDegrees * Math.PI / 180;
            // Cos and Sin of a right angle are not exactly 0; without this a level line drifts by a hair.
            double ux = Math.Round(Math.Cos(angle), 12), uy = Math.Round(Math.Sin(angle), 12);
            double length = dx * ux + dy * uy;

            length = Math.Min(length, Room(start.X, ux, pageWidth));
            length = Math.Min(length, Room(start.Y, uy, pageHeight));
            length = Math.Max(0, length);
            return (start.X + ux * length, start.Y + uy * length);
        }

        /// <summary>How far one axis lets the line run before it leaves the page.</summary>
        private static double Room(double from, double direction, double size)
        {
            if (direction == 0 || !(size > 0)) return double.PositiveInfinity;
            return (direction > 0 ? size - from : -from) / direction;
        }
    }
}
