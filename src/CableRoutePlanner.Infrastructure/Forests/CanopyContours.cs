using CableRoutePlanner.Application;
using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.Polygonize;

namespace CableRoutePlanner.Infrastructure.Forests;

internal static class CanopyContours
{
    // Trace only changes of class. Runs end at diagonal contacts so that the
    // polygonizer can distinguish touching components and interior clearings.
    internal static Geometry Build(CanopyBlock block, byte threshold)
    {
        const int side = CanopyBlock.Side;
        GeometryFactory factory = GeometryFactory.Default;
        Polygonizer polygonizer = new(true);
        Trace(vertical: false);
        Trace(vertical: true);
        return polygonizer.GetGeometry();

        void Trace(bool vertical)
        {
            for (int line = 0; line <= side; line++)
            {
                int previous = 0, start = 0;
                for (int k = 0; k <= side; k++)
                {
                    int direction = k == side ? 0 : vertical
                        ? Inside(line, k) - Inside(line - 1, k)
                        : Inside(k, line) - Inside(k, line - 1);
                    if (direction == previous)
                    {
                        continue;
                    }
                    if (previous != 0)
                    {
                        Coordinate first = vertical ? At(line, start) : At(start, line);
                        Coordinate last = vertical ? At(line, k) : At(k, line);
                        polygonizer.Add(factory.CreateLineString([first, last]));
                    }
                    previous = direction;
                    start = k;
                }
            }
        }

        int Inside(int x, int y) => x >= 0 && y >= 0 && x < side && y < side && block.Classes[y * side + x] >= threshold ? 1 : 0;
        Coordinate At(int x, int y) => new((block.Column * side + x) / (double)CanopyBlock.ColumnsPerDegree,
            (block.Row * side + y) / (double)CanopyBlock.RowsPerDegree);
    }
}
