using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace ShiftConvert
{
    internal static class RadialGeometry
    {
        public static Geometry CreateDonutGeometry(double cx, double cy, double rOuter, double rInner)
        {
            EllipseGeometry outer = new EllipseGeometry(new Point(cx, cy), rOuter, rOuter);
            EllipseGeometry inner = new EllipseGeometry(new Point(cx, cy), rInner, rInner);
            CombinedGeometry donut = new CombinedGeometry(GeometryCombineMode.Exclude, outer, inner);
            donut.Freeze();
            return donut;
        }

        /// <summary>
        /// Generates a mathematically exact rounded annular sector (petal) with parallel radial gaps
        /// and C1-continuous circular fillets on all 4 corners.
        /// </summary>
        public static Geometry CreateRoundedPetal(
            double cx,
            double cy,
            double rIn,
            double rOut,
            double centerAngleRad,
            double halfSectorRad,
            double halfGapPx,
            double cornerRadius)
        {
            double aStart = centerAngleRad - halfSectorRad;
            double aEnd = centerAngleRad + halfSectorRad;

            double dC = halfGapPx + cornerRadius;
            double rOutC = rOut - cornerRadius;
            double rInC = rIn + cornerRadius;

            double dAOut = Math.Asin(Math.Min(0.95, dC / rOutC));
            double dAIn = Math.Asin(Math.Min(0.95, dC / rInC));

            double angOuterStart = aStart + dAOut;
            double angOuterEnd = aEnd - dAOut;
            double angInnerEnd = aEnd - dAIn;
            double angInnerStart = aStart + dAIn;

            double distWallOut = Math.Sqrt(Math.Max(1.0, rOutC * rOutC - dC * dC));
            double distWallIn = Math.Sqrt(Math.Max(1.0, rInC * rInC - dC * dC));

            // Side 1 wall (along ray aStart, shifted +halfGapPx inward along normal (-sin, cos))
            Point pInSide1 = WallPoint(cx, cy, aStart, distWallIn, +halfGapPx);
            Point pOutSide1 = WallPoint(cx, cy, aStart, distWallOut, +halfGapPx);

            // Outer arc tangent points
            Point pOutArcStart = PolarPoint(cx, cy, rOut, angOuterStart);
            Point pOutArcEnd = PolarPoint(cx, cy, rOut, angOuterEnd);

            // Side 2 wall (along ray aEnd, shifted -halfGapPx inward along normal (-sin, cos))
            Point pOutSide2 = WallPoint(cx, cy, aEnd, distWallOut, -halfGapPx);
            Point pInSide2 = WallPoint(cx, cy, aEnd, distWallIn, -halfGapPx);

            // Inner arc tangent points
            Point pInArcEnd = PolarPoint(cx, cy, rIn, angInnerEnd);
            Point pInArcStart = PolarPoint(cx, cy, rIn, angInnerStart);

            string path = string.Format(
                CultureInfo.InvariantCulture,
                "M {0:F2},{1:F2} " +
                "L {2:F2},{3:F2} " +
                "A {4:F2},{4:F2} 0 0 1 {5:F2},{6:F2} " +
                "A {7:F2},{7:F2} 0 0 1 {8:F2},{9:F2} " +
                "A {4:F2},{4:F2} 0 0 1 {10:F2},{11:F2} " +
                "L {12:F2},{13:F2} " +
                "A {4:F2},{4:F2} 0 0 1 {14:F2},{15:F2} " +
                "A {16:F2},{16:F2} 0 0 0 {17:F2},{18:F2} " +
                "A {4:F2},{4:F2} 0 0 1 {0:F2},{1:F2} Z",
                pInSide1.X, pInSide1.Y,
                pOutSide1.X, pOutSide1.Y,
                cornerRadius,
                pOutArcStart.X, pOutArcStart.Y,
                rOut,
                pOutArcEnd.X, pOutArcEnd.Y,
                pOutSide2.X, pOutSide2.Y,
                pInSide2.X, pInSide2.Y,
                pInArcEnd.X, pInArcEnd.Y,
                rIn,
                pInArcStart.X, pInArcStart.Y);

            Geometry g = Geometry.Parse(path);
            g.Freeze();
            return g;
        }

        public static Point PolarPoint(double cx, double cy, double r, double angleRad)
        {
            return new Point(cx + r * Math.Cos(angleRad), cy + r * Math.Sin(angleRad));
        }

        private static Point WallPoint(double cx, double cy, double rayAngle, double alongDist, double perpOffset)
        {
            double cos = Math.Cos(rayAngle);
            double sin = Math.Sin(rayAngle);
            double nx = -sin;
            double ny = cos;
            return new Point(
                cx + alongDist * cos + perpOffset * nx,
                cy + alongDist * sin + perpOffset * ny);
        }

        public static int HitTestSector(double dx, double dy, double rMin, double rMax, int count)
        {
            double dist = Math.Sqrt(dx * dx + dy * dy);
            if (dist < rMin || dist > rMax) return -1;

            double angle = Math.Atan2(dy, dx); // [-pi, pi], 0 is right, -pi/2 is top
            double sectorSpan = (2.0 * Math.PI) / count;
            // Shift so sector 0 is centered at -pi/2
            double shifted = angle + Math.PI / 2.0 + sectorSpan / 2.0;
            while (shifted < 0) shifted += 2.0 * Math.PI;
            while (shifted >= 2.0 * Math.PI) shifted -= 2.0 * Math.PI;

            int idx = (int)Math.Floor(shifted / sectorSpan);
            if (idx < 0 || idx >= count) idx = 0;
            return idx;
        }
    }
}
