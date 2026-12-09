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
    private static readonly Lazy<int> RegisteredBitmap = new(Register);

    internal static double CollisionRadiusPixels { get; } = Math.Sqrt(
        Math.Pow(WidthPixels / 2 + 2, 2) + Math.Pow(TopOffsetPixels + HeightPixels + 2, 2));

    internal static double MastClearanceRadiusPixels => CollisionRadiusPixels + MastRadiusPixels;

    internal static SymbolStyle CreateStyle() => new()
    {
        SymbolType = SymbolType.Image,
        BitmapId = RegisteredBitmap.Value,
        RotateWithMap = false,
        SymbolOffset = new Offset(0, -CenterOffsetPixels),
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

        using SKTypeface titleFont = SKTypeface.FromFamilyName("DejaVu Sans",
            SKFontStyleWeight.Medium, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
        using SKTypeface detailFont = SKTypeface.FromFamilyName("DejaVu Sans");
        paint.Style = SKPaintStyle.Fill;
        paint.Color = new SKColor(101, 64, 127);
        paint.Typeface = titleFont;
        paint.TextSize = 14;
        paint.FakeBoldText = titleFont.FontStyle.Weight < (int)SKFontStyleWeight.Medium;
        canvas.DrawText("Воздушный переход", 66, 25, paint);
        paint.Color = new SKColor(119, 117, 128);
        paint.Typeface = detailFont;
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
