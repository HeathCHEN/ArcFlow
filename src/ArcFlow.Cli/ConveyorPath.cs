using System;
using System.Windows;
using System.Windows.Media;

namespace ArcFlow.Cli
{
    internal struct ConveyorPoint
    {
        internal double X, Y, TangentX, TangentY;
    }

    // The factory conveyor is a three-lane serpentine path with two rounded
    // U-turns. Slots are assigned in travel order so completed stations stay
    // behind the travelling product and upcoming stations wait ahead.
    internal sealed class ConveyorPath
    {
        internal const int Rows = 3;
        internal const int Columns = 4;
        internal const int Capacity = Rows * Columns;
        // Clear vertical budget per lane: station box + badge above belt (38px), belt stroke half (6px),
        // gap + single-line label below belt (20px), plus 12px inter-row clearance => RowGap 76px.
        internal const double SceneHeight = 234;
        private const double TopY = 44;
        private const double RowGap = 76;
        private const double Radius = RowGap / 2;
        private const double BendLength = Math.PI * Radius;
        // SideMargin keeps the full U-turn bend (Radius + belt half-stroke = 44px) plus feeder/output bin inside canvas.
        private const double SideMargin = 58;

        internal readonly double Width;
        internal readonly double Left;
        internal readonly double Right;
        internal readonly double LaneLength;
        internal readonly double TotalLength;

        internal ConveyorPath(double width)
        {
            Width = Math.Max(320, width);
            var margin = Width < 520 ? 50.0 : SideMargin;
            Left = margin;
            Right = Width - margin;
            LaneLength = Right - Left;
            TotalLength = Rows * LaneLength + (Rows - 1) * BendLength;
        }

        internal double SlotDistance(int slot)
        {
            if (slot < 0) slot = 0;
            if (slot >= Capacity) slot = Capacity - 1;
            var row = slot / Columns;
            var column = slot % Columns;
            return row * (LaneLength + BendLength) + LaneLength * ((column + 0.5) / Columns);
        }

        internal ConveyorPoint SlotPoint(int slot)
        {
            if (slot < 0) slot = 0;
            if (slot >= Capacity) slot = Capacity - 1;
            var row = slot / Columns;
            var column = slot % Columns;
            var fraction = (column + 0.5) / Columns;
            var point = new ConveyorPoint { Y = TopY + row * RowGap };
            if (row % 2 == 0)
            {
                point.X = Left + LaneLength * fraction;
                point.TangentX = 1;
            }
            else
            {
                point.X = Right - LaneLength * fraction;
                point.TangentX = -1;
            }
            return point;
        }

        internal double LaneY(int row)
        {
            return TopY + row * RowGap;
        }

        internal double HorizontalStartY { get { return TopY; } }
        internal double HorizontalEndY { get { return TopY + (Rows - 1) * RowGap; } }
        internal double BendRadius { get { return Radius; } }

        internal ConveyorPoint PointAt(double distance)
        {
            if (double.IsNaN(distance) || distance < 0) distance = 0;
            if (distance > TotalLength) distance = TotalLength;
            var remaining = distance;
            for (var row = 0; row < Rows; row++)
            {
                var y = TopY + row * RowGap;
                if (remaining <= LaneLength || row == Rows - 1)
                {
                    var offset = Math.Min(remaining, LaneLength);
                    if (row % 2 == 0)
                        return new ConveyorPoint { X = Left + offset, Y = y, TangentX = 1, TangentY = 0 };
                    return new ConveyorPoint { X = Right - offset, Y = y, TangentX = -1, TangentY = 0 };
                }
                remaining -= LaneLength;
                if (remaining <= BendLength)
                {
                    var angle = -Math.PI / 2 + (remaining / BendLength) * Math.PI;
                    var side = row % 2 == 0 ? 1.0 : -1.0;
                    var centerX = row % 2 == 0 ? Right : Left;
                    var centerY = y + Radius;
                    return new ConveyorPoint
                    {
                        X = centerX + side * Radius * Math.Cos(angle),
                        Y = centerY + Radius * Math.Sin(angle),
                        TangentX = -side * Math.Sin(angle),
                        TangentY = Math.Cos(angle)
                    };
                }
                remaining -= BendLength;
            }
            return SlotPoint(Capacity - 1);
        }

        internal StreamGeometry BuildGeometry()
        {
            return BuildGeometry(0, TotalLength);
        }

        internal StreamGeometry BuildGeometry(double from, double to)
        {
            if (from < 0) from = 0;
            if (to > TotalLength) to = TotalLength;
            if (to < from) to = from;
            var geometry = new StreamGeometry();
            using (var context = geometry.Open())
            {
                var start = PointAt(from);
                context.BeginFigure(new Point(start.X, start.Y), false, false);
                const double step = 5.0;
                for (var distance = from + step; distance < to; distance += step)
                {
                    var point = PointAt(distance);
                    context.LineTo(new Point(point.X, point.Y), true, false);
                }
                if (to > from + 0.01)
                {
                    var end = PointAt(to);
                    context.LineTo(new Point(end.X, end.Y), true, false);
                }
            }
            geometry.Freeze();
            return geometry;
        }
    }
}
