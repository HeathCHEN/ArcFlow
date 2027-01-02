using System;

namespace ArcFlow.Cli
{
    internal struct ConveyorPoint
    {
        internal double X, Y, TangentX, TangentY;
    }

    // Row is monotonically increasing along the cargo journey. Level is the
    // physical lane: each nested frame recirculates over its own pair of lanes.
    // A new child, sibling, or parent continuation branches at the lower switch.
    internal struct ConveyorSlot
    {
        internal long Frame;
        internal int Row, Level, Column;
        internal bool Nested, Lower;

        internal ConveyorSlot Next(long frame, int depth, bool exit = false)
        {
            var next = this;
            // When the last operation fills the lower run, take the outlet
            // immediately. The return marker belongs on the continuation,
            // otherwise a single pop would force an empty extra revolution.
            if (exit && (frame != Frame || (Lower && Column == ConveyorPath.Columns - 1)))
            {
                int skip = Nested && !Lower ? 2 : 1;
                return new ConveyorSlot { Frame = frame, Row = Row + skip, Level = Level + skip };
            }
            if (frame != Frame && (Nested || depth > 0))
            {
                int rows = Nested && !Lower ? 2 : 1;
                return new ConveyorSlot { Frame = frame, Nested = depth > 0, Row = Row + rows, Level = Level + rows };
            }
            next.Frame = frame;
            if (++next.Column == ConveyorPath.Columns)
            {
                next.Column = 0;
                next.Row++;
                next.Level += Lower ? -1 : 1;
                next.Lower = Nested && !Lower;
            }
            return next;
        }
    }

    internal sealed class ConveyorPath
    {
        internal const int Rows = 2;
        internal const int Columns = 4;
        internal const int Capacity = Rows * Columns;
        internal const double SceneHeight = 198;
        internal const double TopY = 52;
        internal const double RowGap = 98;
        internal const double Radius = RowGap / 2;
        internal const double BendLength = Math.PI * Radius;
        internal readonly double Width, Left, Right, LaneLength;
        internal double Stride { get { return LaneLength + BendLength; } }
        internal double Pitch { get { return LaneLength / Columns; } }

        internal ConveyorPath(double width, bool compact = false)
        {
            Width = Math.Max(300, width);
            Left = compact ? 48 : 66;
            Right = Width - Left;
            LaneLength = Right - Left;
        }

        internal double Distance(ConveyorSlot slot)
        {
            return slot.Row * Stride + (slot.Column + 0.5) * Pitch;
        }

        internal ConveyorPoint PointAt(double distance, int level, bool returning)
        {
            var row = (int)Math.Floor(distance / Stride);
            double offset = distance - row * Stride;
            var side = row % 2 == 0 ? 1.0 : -1.0;
            var y = TopY + level * RowGap;
            var end = side > 0 ? Right : Left;
            if (offset <= LaneLength)
                return new ConveyorPoint { X = end - side * (LaneLength - offset), Y = y, TangentX = side };
            double angle = (offset - LaneLength) / Radius;
            double vertical = returning ? -1 : 1;
            return new ConveyorPoint
            {
                X = end + side * Radius * Math.Sin(angle), Y = y + vertical * Radius * (1 - Math.Cos(angle)),
                TangentX = side * Math.Cos(angle), TangentY = vertical * Math.Sin(angle)
            };
        }

        // A stalled dispatcher must never cause a large catch-up jump.
        internal static double Follow(double distance, double target, double dt)
        {
            var gap = target - distance;
            if (Math.Abs(gap) < 0.2) return target;
            var speed = Math.Min(1100, 300 + Math.Abs(gap) * 2);
            return distance + Math.Sign(gap) * Math.Min(Math.Abs(gap), Math.Min(36, speed * dt));
        }
    }
}
