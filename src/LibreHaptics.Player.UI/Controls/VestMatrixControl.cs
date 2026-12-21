// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace LibreHaptics.Player.UI.Controls;

/// <summary>
/// Lightweight, zero-allocation 2D hardware matrix visualizing live haptic vest output:
/// 20 Front motors (5x4), 20 Back motors (5x4), and Left/Right Arm EMS channels.
/// Supports optional click-to-test interaction via <see cref="ChannelClickedCommand"/>.
/// </summary>
public sealed class VestMatrixControl : Control
{
    public static readonly StyledProperty<byte[]?> VestLevelsProperty =
        AvaloniaProperty.Register<VestMatrixControl, byte[]?>(nameof(VestLevels));

    public static readonly StyledProperty<ICommand?> ChannelClickedCommandProperty =
        AvaloniaProperty.Register<VestMatrixControl, ICommand?>(nameof(ChannelClickedCommand));

    private readonly record struct MatrixLayout(
        double LeftEmsX,
        double FrontX,
        double BackX,
        double RightEmsX,
        double GridY,
        double GridW,
        double GridH,
        double CellSize,
        double CellGap,
        double EmsWidth);

    private static readonly IBrush CanvasBrush = new SolidColorBrush(Color.Parse("#000000"));
    private static readonly IBrush CellIdleBrush = new SolidColorBrush(Color.Parse("#141414"));
    private static readonly IPen FramePen = new Pen(new SolidColorBrush(Color.Parse("#262626")), 1);
    private static readonly IPen ActiveFramePen = new Pen(new SolidColorBrush(Color.Parse("#FF5500")), 1);
    private static readonly IPen HoverFramePen = new Pen(new SolidColorBrush(Color.Parse("#FFFFFF")), 1.5);
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly IBrush LabelBrush = new SolidColorBrush(Color.Parse("#737373"));
    private static readonly Typeface MonoTypeface = new("monospace", FontStyle.Normal, FontWeight.Bold);

    private static readonly IBrush[] VibroRamp = BuildVibroRamp();
    private static readonly IBrush[] EmsRamp = BuildEmsRamp();
    private static FormattedText? _headerL;
    private static FormattedText? _headerFront;
    private static FormattedText? _headerBack;
    private static FormattedText? _headerR;

    private int _hoveredChannel = -1;

    static VestMatrixControl()
    {
        AffectsRender<VestMatrixControl>(VestLevelsProperty, ChannelClickedCommandProperty);
    }

    public byte[]? VestLevels
    {
        get => GetValue(VestLevelsProperty);
        set => SetValue(VestLevelsProperty, value);
    }

    public ICommand? ChannelClickedCommand
    {
        get => GetValue(ChannelClickedCommandProperty);
        set => SetValue(ChannelClickedCommandProperty, value);
    }

    public static int HitTestChannel(Size size, Point point)
    {
        if (!TryComputeLayout(size, out var layout))
            return -1;

        var leftEmsRect = new Rect(layout.LeftEmsX, layout.GridY, layout.EmsWidth, layout.GridH);
        if (leftEmsRect.Contains(point))
            return 40;

        var rightEmsRect = new Rect(layout.RightEmsX, layout.GridY, layout.EmsWidth, layout.GridH);
        if (rightEmsRect.Contains(point))
            return 41;

        int frontHit = HitTestGrid(layout.FrontX, layout.GridY, layout.CellSize, layout.CellGap, point, offset: 0);
        if (frontHit >= 0)
            return frontHit;

        return HitTestGrid(layout.BackX, layout.GridY, layout.CellSize, layout.CellGap, point, offset: 20);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);

        int hit = ChannelClickedCommand != null
            ? HitTestChannel(Bounds.Size, e.GetPosition(this))
            : -1;

        Cursor = hit >= 0 ? HandCursor : Cursor.Default;
        if (hit != _hoveredChannel)
        {
            _hoveredChannel = hit;
            InvalidateVisual();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);

        Cursor = Cursor.Default;
        if (_hoveredChannel != -1)
        {
            _hoveredChannel = -1;
            InvalidateVisual();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        var cmd = ChannelClickedCommand;
        if (cmd == null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        int hit = HitTestChannel(Bounds.Size, e.GetPosition(this));
        if (hit >= 0 && cmd.CanExecute(hit))
        {
            cmd.Execute(hit);
            e.Handled = true;
        }
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        if (!TryComputeLayout(bounds.Size, out var layout)) return;

        context.FillRectangle(CanvasBrush, bounds);
        context.DrawRectangle(null, FramePen, bounds.Deflate(0.5));

        byte[]? levels = VestLevels;

        DrawHeader(context, _headerL ??= CreateHeaderText("L"), layout.LeftEmsX, 3, layout.EmsWidth);
        DrawHeader(context, _headerFront ??= CreateHeaderText("FRONT"), layout.FrontX, 3, layout.GridW);
        DrawHeader(context, _headerBack ??= CreateHeaderText("BACK"), layout.BackX, 3, layout.GridW);
        DrawHeader(context, _headerR ??= CreateHeaderText("R"), layout.RightEmsX, 3, layout.EmsWidth);

        byte leftEms = levels is { Length: >= 42 } ? levels[40] : (byte)0;
        byte rightEms = levels is { Length: >= 42 } ? levels[41] : (byte)0;
        DrawEmsBar(context, new Rect(layout.LeftEmsX, layout.GridY, layout.EmsWidth, layout.GridH), leftEms, _hoveredChannel == 40);
        DrawEmsBar(context, new Rect(layout.RightEmsX, layout.GridY, layout.EmsWidth, layout.GridH), rightEms, _hoveredChannel == 41);

        DrawMotorGrid(context, layout.FrontX, layout.GridY, layout.CellSize, layout.CellGap, levels, offset: 0, _hoveredChannel);
        DrawMotorGrid(context, layout.BackX, layout.GridY, layout.CellSize, layout.CellGap, levels, offset: 20, _hoveredChannel);
    }

    private static bool TryComputeLayout(Size size, out MatrixLayout layout)
    {
        if (size.Width < 40 || size.Height < 40)
        {
            layout = default;
            return false;
        }

        const double padX = 8;
        const double padTop = 18;
        const double padBottom = 8;
        const double gapBetweenPanels = 12;
        const double emsWidth = 7;
        const double emsGap = 5;
        const double cellGap = 3;

        double usableH = Math.Max(20, size.Height - padTop - padBottom);
        double gridAreaW = Math.Max(40, (size.Width - padX * 2 - gapBetweenPanels - (emsWidth + emsGap) * 2) * 0.5);

        double cellSize = Math.Floor(Math.Min((gridAreaW - 9) / 4.0, (usableH - 12) / 5.0));
        cellSize = Math.Clamp(cellSize, 6, 18);

        double gridW = cellSize * 4 + cellGap * 3;
        double gridH = cellSize * 5 + cellGap * 4;
        double totalContentW = emsWidth + emsGap + gridW + gapBetweenPanels + gridW + emsGap + emsWidth;

        double startX = Math.Floor((size.Width - totalContentW) * 0.5);
        double gridY = Math.Floor(padTop + (usableH - gridH) * 0.5);

        double leftEmsX = startX;
        double frontX = leftEmsX + emsWidth + emsGap;
        double backX = frontX + gridW + gapBetweenPanels;
        double rightEmsX = backX + gridW + emsGap;

        layout = new MatrixLayout(leftEmsX, frontX, backX, rightEmsX, gridY, gridW, gridH, cellSize, cellGap, emsWidth);
        return true;
    }

    private static int HitTestGrid(double originX, double originY, double cellSize, double gap, Point point, int offset)
    {
        for (int r = 0; r < 5; r++)
        {
            double y = originY + r * (cellSize + gap);
            if (point.Y < y || point.Y > y + cellSize)
                continue;

            for (int c = 0; c < 4; c++)
            {
                double x = originX + c * (cellSize + gap);
                if (point.X >= x && point.X <= x + cellSize)
                    return offset + r * 4 + c;
            }
        }
        return -1;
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
        int offset,
        int hoveredChannel)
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
                if (idx == hoveredChannel)
                {
                    context.DrawRectangle(null, HoverFramePen, rect.Deflate(0.75));
                }
                else if (raw <= 4)
                {
                    context.DrawRectangle(null, FramePen, rect.Deflate(0.5));
                }
            }
        }
    }

    private static void DrawEmsBar(DrawingContext context, Rect rect, byte level, bool isHovered)
    {
        context.FillRectangle(CellIdleBrush, rect);
        if (level > 4)
        {
            double fillH = Math.Max(4, rect.Height * (level / 255.0));
            var fillRect = new Rect(rect.X, rect.Bottom - fillH, rect.Width, fillH);
            IBrush fill = EmsRamp[Math.Clamp(level >> 5, 0, EmsRamp.Length - 1)];
            context.FillRectangle(fill, fillRect);
            context.DrawRectangle(null, isHovered ? HoverFramePen : ActiveFramePen, rect.Deflate(isHovered ? 0.75 : 0.5));
        }
        else
        {
            context.DrawRectangle(null, isHovered ? HoverFramePen : FramePen, rect.Deflate(isHovered ? 0.75 : 0.5));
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
