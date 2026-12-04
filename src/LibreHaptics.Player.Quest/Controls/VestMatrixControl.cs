using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace LibreHaptics.Player.Quest.Controls;

/// <summary>
/// Lightweight, zero-allocation 2D hardware matrix visualizing live haptic vest output:
/// 20 Front motors (5x4), 20 Back motors (5x4), and Left/Right Arm EMS channels.
/// Pure black (#000000), sharp 0px corners, Industrial Signal Orange (#FF5500) heatmap.
/// </summary>
public sealed class VestMatrixControl : Control
{
    public static readonly StyledProperty<byte[]?> VestLevelsProperty =
        AvaloniaProperty.Register<VestMatrixControl, byte[]?>(nameof(VestLevels));

    private static readonly IBrush CanvasBrush = new SolidColorBrush(Color.Parse("#000000"));
    private static readonly IBrush CellIdleBrush = new SolidColorBrush(Color.Parse("#141414"));
    private static readonly IPen FramePen = new Pen(new SolidColorBrush(Color.Parse("#262626")), 1);
    private static readonly IPen ActiveFramePen = new Pen(new SolidColorBrush(Color.Parse("#FF5500")), 1);
    private static readonly IBrush LabelBrush = new SolidColorBrush(Color.Parse("#737373"));
    private static readonly Typeface MonoTypeface = new("monospace", FontStyle.Normal, FontWeight.Bold);

    // Pre-allocated 16-step Signal Orange heatmap ramp & static header labels (zero GC allocations during render)
    private static readonly IBrush[] VibroRamp = BuildVibroRamp();
    private static readonly IBrush[] EmsRamp = BuildEmsRamp();
    private static FormattedText? _headerL;
    private static FormattedText? _headerFront;
    private static FormattedText? _headerBack;
    private static FormattedText? _headerR;

    static VestMatrixControl()
    {
        AffectsRender<VestMatrixControl>(VestLevelsProperty);
    }

    public byte[]? VestLevels
    {
        get => GetValue(VestLevelsProperty);
        set => SetValue(VestLevelsProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width < 40 || bounds.Height < 40) return;

        context.FillRectangle(CanvasBrush, bounds);
        context.DrawRectangle(null, FramePen, bounds.Deflate(0.5));

        byte[]? levels = VestLevels;

        const double padX = 8;
        const double padTop = 18;
        const double padBottom = 8;
        const double gapBetweenPanels = 12;
        const double emsWidth = 7;
        const double emsGap = 5;

        double usableH = Math.Max(20, bounds.Height - padTop - padBottom);
        double gridAreaW = Math.Max(40, (bounds.Width - padX * 2 - gapBetweenPanels - (emsWidth + emsGap) * 2) * 0.5);

        double cellSize = Math.Floor(Math.Min((gridAreaW - 9) / 4.0, (usableH - 12) / 5.0));
        cellSize = Math.Clamp(cellSize, 6, 18);
        const double cellGap = 3;

        double gridW = cellSize * 4 + cellGap * 3;
        double gridH = cellSize * 5 + cellGap * 4;
        double totalContentW = emsWidth + emsGap + gridW + gapBetweenPanels + gridW + emsGap + emsWidth;

        double startX = Math.Floor((bounds.Width - totalContentW) * 0.5);
        double gridY = Math.Floor(padTop + (usableH - gridH) * 0.5);

        double leftEmsX = startX;
        double frontX = leftEmsX + emsWidth + emsGap;
        double backX = frontX + gridW + gapBetweenPanels;
        double rightEmsX = backX + gridW + emsGap;

        // Crisp section headers (lazily cached FormattedText — zero per-frame allocations)
        DrawHeader(context, _headerL ??= CreateHeaderText("L"), leftEmsX, 3, emsWidth);
        DrawHeader(context, _headerFront ??= CreateHeaderText("FRONT"), frontX, 3, gridW);
        DrawHeader(context, _headerBack ??= CreateHeaderText("BACK"), backX, 3, gridW);
        DrawHeader(context, _headerR ??= CreateHeaderText("R"), rightEmsX, 3, emsWidth);

        // Left & Right Arm EMS vertical bars
        byte leftEms = levels is { Length: >= 42 } ? levels[40] : (byte)0;
        byte rightEms = levels is { Length: >= 42 } ? levels[41] : (byte)0;
        DrawEmsBar(context, new Rect(leftEmsX, gridY, emsWidth, gridH), leftEms);
        DrawEmsBar(context, new Rect(rightEmsX, gridY, emsWidth, gridH), rightEms);

        // Front 5x4 grid (indices 0..19)
        DrawMotorGrid(context, frontX, gridY, cellSize, cellGap, levels, offset: 0);

        // Back 5x4 grid (indices 20..39)
        DrawMotorGrid(context, backX, gridY, cellSize, cellGap, levels, offset: 20);
    }

    private static FormattedText CreateHeaderText(string text) => new(
        text,
        CultureInfo.InvariantCulture,
        FlowDirection.LeftToRight,
        MonoTypeface,
        9.5,
        LabelBrush);

    private static void DrawHeader(DrawingContext context, FormattedText ft, double x, double y, double width)
    {
        double tx = Math.Floor(x + (width - ft.Width) * 0.5);
        context.DrawText(ft, new Point(tx, y));
    }

    private static void DrawMotorGrid(
        DrawingContext context,
        double originX,
        double originY,
        double cellSize,
        double gap,
        byte[]? levels,
        int offset)
    {
        for (int r = 0; r < 5; r++)
        {
            for (int c = 0; c < 4; c++)
            {
                int idx = offset + r * 4 + c;
                byte raw = levels != null && idx < levels.Length ? levels[idx] : (byte)0;
                double x = originX + c * (cellSize + gap);
                double y = originY + r * (cellSize + gap);
                var rect = new Rect(x, y, cellSize, cellSize);

                IBrush fill = raw <= 4 ? CellIdleBrush : VibroRamp[Math.Clamp(raw >> 4, 0, VibroRamp.Length - 1)];
                context.FillRectangle(fill, rect);
                if (raw <= 4)
                {
                    context.DrawRectangle(null, FramePen, rect.Deflate(0.5));
                }
            }
        }
    }

    private static void DrawEmsBar(DrawingContext context, Rect rect, byte level)
    {
        context.FillRectangle(CellIdleBrush, rect);
        if (level > 4)
        {
            double fillH = Math.Max(4, rect.Height * (level / 255.0));
            var fillRect = new Rect(rect.X, rect.Bottom - fillH, rect.Width, fillH);
            IBrush fill = EmsRamp[Math.Clamp(level >> 5, 0, EmsRamp.Length - 1)];
            context.FillRectangle(fill, fillRect);
            context.DrawRectangle(null, ActiveFramePen, rect.Deflate(0.5));
        }
        else
        {
            context.DrawRectangle(null, FramePen, rect.Deflate(0.5));
        }
    }

    private static IBrush[] BuildVibroRamp()
    {
        var brushes = new IBrush[16];
        for (int i = 0; i < 16; i++)
        {
            float t = (i + 1) / 16f;
            byte r, g, b;
            if (t < 0.72f)
            {
                float k = t / 0.72f;
                r = (byte)(40 + 215 * k);
                g = (byte)(14 + 71 * k);
                b = 0;
            }
            else
            {
                float k = (t - 0.72f) / 0.28f;
                r = 255;
                g = (byte)(85 + 150 * k);
                b = (byte)(180 * k);
            }
            brushes[i] = new SolidColorBrush(Color.FromRgb(r, g, b));
        }
        return brushes;
    }

    private static IBrush[] BuildEmsRamp()
    {
        var brushes = new IBrush[8];
        for (int i = 0; i < 8; i++)
        {
            float t = (i + 1) / 8f;
            byte r = (byte)(130 + 125 * t);
            byte g = (byte)(20 + 65 * t);
            byte b = (byte)(20 + 40 * t);
            brushes[i] = new SolidColorBrush(Color.FromRgb(r, g, b));
        }
        return brushes;
    }
}
