using Mapsui;
using Mapsui.Styles;
using SkiaSharp;

namespace CableRoutePlanner.UI.MapAdapters;

internal static class ConceptualCrossingCardSymbol
{
    private const float WidthPixels = 246;
    private const float HeightPixels = 60;
    // The existing 56 x 28 crossing sign can extend 28 pixels below its
    // anchor when rotated. Leave six screen pixels before the card.
    private const double MastRadiusPixels = 28;
    private const double TopOffsetPixels = MastRadiusPixels + 6;
    private const double CenterOffsetPixels = TopOffsetPixels + HeightPixels / 2;
    internal const double RowHeightPixels = HeightPixels + 6;
    internal const double SideClearancePixels = WidthPixels + TopOffsetPixels + 4;
    private static readonly Lazy<int> RegisteredBitmap = new(Register);

    internal static MRect MastBoundsAt(MPoint anchor) => new(
        anchor.X - MastRadiusPixels, anchor.Y - MastRadiusPixels,
        anchor.X + MastRadiusPixels, anchor.Y + MastRadiusPixels);

    // Prefer the reference position below the masts. A crowded junction or
    // the edge of the screen can leave space on a different side of the sign.
    private static readonly Offset[] Placements =
    [
        new(0, -CenterOffsetPixels), new(0, CenterOffsetPixels),
        new(WidthPixels / 2 + TopOffsetPixels, 0), new(-WidthPixels / 2 - TopOffsetPixels, 0),
        new(WidthPixels / 2, -CenterOffsetPixels), new(-WidthPixels / 2, -CenterOffsetPixels),
        new(WidthPixels / 2, CenterOffsetPixels), new(-WidthPixels / 2, CenterOffsetPixels)
    ];

    // In a phone overview the camera can leave one flank free. Keep cards in
    // geographic order and reserve room for the remaining rows before placing each.
    internal static Dictionary<MPoint, MPoint> ArrangeColumn(MPoint[] anchors, MRect? screen, List<MRect> occupied)
    {
        Dictionary<MPoint, MPoint> centers = [];
        if (screen is null || anchors.Length < 2 || screen.Height < anchors.Length * RowHeightPixels)
        {
            return centers;
        }
        double cardX = screen.MaxX - WidthPixels / 2 - 2;
        if (occupied.Any(rect => rect.MaxX >= cardX - WidthPixels / 2 - 2)
            || anchors.Any(anchor => !screen.Contains(anchor)))
        {
            return centers;
        }
        double rowTop = screen.MinY + RowHeightPixels / 2;
        double rowBottom = screen.MaxY - (anchors.Length - 0.5) * RowHeightPixels;
        foreach (MPoint anchor in anchors.OrderBy(point => point.Y))
        {
            double y = Math.Clamp(anchor.Y, rowTop, Math.Max(rowTop, rowBottom));
            centers[anchor] = new(cardX, y);
            occupied.Add(new(cardX - WidthPixels / 2 - 2, y - HeightPixels / 2 - 2,
                cardX + WidthPixels / 2 + 2, y + HeightPixels / 2 + 2));
            rowTop = y + RowHeightPixels;
            rowBottom += RowHeightPixels;
        }
        return centers;
    }

    internal static MPoint LeftEdge(MPoint center) => new(center.X - WidthPixels / 2, center.Y);

    internal static SymbolStyle? Place(MPoint anchor, MRect? screen, List<MRect> occupied)
    {
        foreach (Offset offset in Placements)
        {
            double x = anchor.X + offset.X;
            // A centred card may miss the screen edge by just a few pixels.
            // Keep the attachment within the card when sliding it into view.
            if (offset.X == 0 && screen is not null && screen.Width >= WidthPixels + 4)
            {
                x = Math.Clamp(x, screen.MinX + WidthPixels / 2 + 2, screen.MaxX - WidthPixels / 2 - 2);
                if (Math.Abs(x - anchor.X) > WidthPixels / 2)
                {
                    continue;
                }
            }
            double y = anchor.Y - offset.Y;
            MRect bounds = new(x - WidthPixels / 2 - 2, y - HeightPixels / 2 - 2,
                x + WidthPixels / 2 + 2, y + HeightPixels / 2 + 2);
            if ((screen is null || screen.Contains(bounds)) && !occupied.Any(bounds.Intersects))
            {
                occupied.Add(bounds);
                return CreateStyle(new Offset(x - anchor.X, offset.Y));
            }
        }
        return null;
    }

    internal static SymbolStyle CreateStyle(Offset? offset = null) => new()
    {
        SymbolType = SymbolType.Image,
        BitmapId = RegisteredBitmap.Value,
        RotateWithMap = false,
        SymbolOffset = offset ?? Placements[0],
        MaxVisible = double.MaxValue
    };

    private static int Register()
    {
        using SKPictureRecorder recorder = new();
        SKCanvas canvas = recorder.BeginRecording(new SKRect(0, 0, WidthPixels, HeightPixels));
        using SKPaint paint = new() { IsAntialias = true, Color = SKColors.White };
        SKRect bounds = new(0.5f, 0.5f, WidthPixels - 0.5f, HeightPixels - 0.5f);
        canvas.DrawRoundRect(bounds, 8, 8, paint);
        paint.Style = SKPaintStyle.Stroke;
        paint.StrokeWidth = 1;
        paint.Color = new SKColor(222, 220, 227);
        canvas.DrawRoundRect(bounds, 8, 8, paint);
        DrawIcon(canvas);

        // Android and Windows need not install the Linux desktop font. Select
        // a system face with Cyrillic glyphs; Skia also accepts a null default face.
        using SKTypeface? detailFont = SKTypeface.FromFamilyName("DejaVu Sans")
            ?? SKFontManager.Default.MatchCharacter('В');
        paint.Style = SKPaintStyle.Fill;
        paint.Color = new SKColor(101, 64, 127);
        paint.Typeface = detailFont;
        paint.TextSize = 14;
        paint.FakeBoldText = true;
        canvas.DrawText("Воздушный переход", 66, 25, paint);
        paint.Color = new SKColor(119, 117, 128);
        paint.TextSize = 12;
        paint.FakeBoldText = false;
        canvas.DrawText("2 мачты по 9 м", 66, 44, paint);
        // The registry retains one vector picture for the application lifetime.
        // All crossings reuse its paths and glyphs at native screen resolution.
        return BitmapRegistry.Instance.Register(recorder.EndRecording());
    }

    private static void DrawIcon(SKCanvas canvas)
    {
        canvas.Save();
        canvas.Translate(10, 7);
        canvas.Scale(0.72f);
        using SKPaint paint = new()
        {
            IsAntialias = true,
            Color = new SKColor(101, 64, 127),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 2.8f,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round
        };
        using SKPath masts = SKPath.ParseSvgPathData(
            "M3 6 H17 M10 6 V49 M3 49 H17 M3 47 L10 19 L17 47 M6 37 H14 "
            + "M47 6 H61 M54 6 V49 M47 49 H61 M47 47 L54 19 L61 47 M50 37 H58 "
            + "M10 10 C20 22 44 22 54 10");
        canvas.DrawPath(masts, paint);
        using SKPath road = SKPath.ParseSvgPathData("M27 32 H37 L48 62 H16 Z");
        paint.Style = SKPaintStyle.Fill;
        paint.Color = new SKColor(136, 136, 144);
        canvas.DrawPath(road, paint);
        paint.Style = SKPaintStyle.Stroke;
        paint.Color = SKColors.White;
        paint.StrokeWidth = 1.8f;
        paint.StrokeCap = SKStrokeCap.Butt;
        using SKPath edges = SKPath.ParseSvgPathData("M28 33 L18 61 M36 33 L46 61");
        canvas.DrawPath(edges, paint);
        using SKPathEffect dashes = SKPathEffect.CreateDash([5, 4], 0);
        paint.PathEffect = dashes;
        paint.StrokeWidth = 2.2f;
        canvas.DrawLine(32, 35, 32, 61, paint);
        canvas.Restore();
    }
}
