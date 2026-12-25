// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Creator.App.ViewModels;

namespace LibreHaptics.Creator.App.Rendering
{
    /// <summary>
    /// Hardware-accelerated, interactive DAW timeline (Audacity / NLE style).
    /// Includes:
    /// - Time ruler with sub-second ticks, ms/s labels, and loop region
    /// - Vertical time grid lines spanning all tracks
    /// - Per-track lanes with haptic clips and ADSR envelope previews
    /// - Audio reference track with waveform rendering
    /// - Master playhead needle with ruler cursor running in real time (60 FPS)
    /// - Smooth clip dragging with snap-to-grid and playhead scrubbing
    /// </summary>
    public sealed class HapticTimelineControl : Control
    {
        public const float RulerHeight = 28.0f;
        public const float TrackRowHeight = 48.0f;
        public const float AudioRowHeight = 46.0f;

        private TimelineViewModel? _vm;

        // Mouse interaction state
        private bool _isScrubbingRuler;
        private bool _isPanning;
        private double _panStartPointerX;
        private float _panStartScrollOffset;
        private LhfxLayer? _draggedLayer;
        private LhfxLayer? _resizedLayer;
        private double _dragStartPointerX;
        private float _dragStartTimeOffset;
        private float _resizeStartDecayMs;
        private float _resizeStartReleaseMs;
        private List<SimpleMotorFrame>? _resizeStartFrames;

        private static readonly Cursor ResizeCursor = new(StandardCursorType.SizeWestEast);
        private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

        // Zoom scale and horizontal pan
        private float _zoomFactor = 1.0f;
        private float _horizontalScrollOffset;

        public event EventHandler? ScrollStateChanged;

        public float ZoomFactor
        {
            get => _zoomFactor;
            set
            {
                float clamped = Math.Clamp(value, 0.5f, 6.0f);
                if (MathF.Abs(_zoomFactor - clamped) > 0.0001f)
                {
                    _zoomFactor = clamped;
                    ClampHorizontalScroll();
                    ScrollStateChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        public float HorizontalScrollOffset
        {
            get => _horizontalScrollOffset;
            set
            {
                float maxScroll = MaxHorizontalScrollOffset;
                float clamped = Math.Clamp(value, 0.0f, maxScroll);
                if (MathF.Abs(_horizontalScrollOffset - clamped) > 0.01f)
                {
                    _horizontalScrollOffset = clamped;
                    ScrollStateChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        public float MaxHorizontalScrollOffset =>
            MathF.Max(0.0f, (float)Math.Max(Bounds.Width, 0.0) * (Math.Max(_zoomFactor, 1.0f) - 1.0f));

        private void ClampHorizontalScroll()
        {
            float maxScroll = MaxHorizontalScrollOffset;
            if (_horizontalScrollOffset > maxScroll) _horizontalScrollOffset = maxScroll;
            if (_horizontalScrollOffset < 0.0f) _horizontalScrollOffset = 0.0f;
        }

        protected override void OnSizeChanged(SizeChangedEventArgs e)
        {
            base.OnSizeChanged(e);
            ClampHorizontalScroll();
            ScrollStateChanged?.Invoke(this, EventArgs.Empty);
        }

        // Cached brushes and pens (for 60 FPS rendering)
        private static readonly IBrush BgBrush = new SolidColorBrush(Color.Parse("#13151A"));
        private static readonly IBrush RulerBgBrush = new SolidColorBrush(Color.Parse("#1A1D24"));
        private static readonly IBrush TrackEvenBg = new SolidColorBrush(Color.Parse("#14161C"));
        private static readonly IBrush TrackOddBg = new SolidColorBrush(Color.Parse("#171A21"));
        private static readonly IBrush AudioTrackBg = new SolidColorBrush(Color.Parse("#121824"));

        private static readonly IPen RulerBorderPen = new Pen(new SolidColorBrush(Color.Parse("#2B303C")), 1.0);
        private static readonly IPen MajorGridPen = new Pen(new SolidColorBrush(Color.Parse("#222632")), 1.0);
        private static readonly IPen MinorGridPen = new Pen(new SolidColorBrush(Color.Parse("#181B24")), 1.0);
        private static readonly IPen TrackDividerPen = new Pen(new SolidColorBrush(Color.Parse("#20242E")), 1.0);
        private static readonly IPen AudioZeroLinePen = new Pen(new SolidColorBrush(Color.Parse("#1C293E")), 1.0);
        private static readonly IPen AudioWavePen = new Pen(new SolidColorBrush(Color.Parse("#42A5F5")), 1.0);

        private static readonly IBrush LoopRegionRulerBrush = new SolidColorBrush(Color.FromArgb(45, 0, 229, 255));
        private static readonly IBrush LoopRegionTracksBrush = new SolidColorBrush(Color.FromArgb(12, 0, 229, 255));
        private static readonly IPen LoopBracketPen = new Pen(new SolidColorBrush(Color.Parse("#00E5FF")), 2.0);

        private static readonly IPen PlayheadPen = new Pen(new SolidColorBrush(Color.Parse("#00E5FF")), 2.0);
        private static readonly IBrush PlayheadHeadBrush = new SolidColorBrush(Color.Parse("#00E5FF"));
        private static readonly IPen PlayheadHeadOutline = new Pen(Brushes.White, 1.0);

        public HapticTimelineControl()
        {
            ClipToBounds = true;
        }

        protected override void OnDataContextChanged(EventArgs e)
        {
            base.OnDataContextChanged(e);
            if (_vm != null)
            {
                _vm.PropertyChanged -= OnVmPropertyChanged;
                _vm.FrameSelectionChanged -= OnVmFrameSelectionChanged;
                _vm.LayerVisualChanged -= OnVmLayerVisualChanged;
                _vm.Layers.CollectionChanged -= OnLayersChanged;
                _vm.Tracks.CollectionChanged -= OnLayersChanged;
            }

            if (DataContext is TimelineViewModel vm)
            {
                _vm = vm;
                _vm.PropertyChanged += OnVmPropertyChanged;
                _vm.FrameSelectionChanged += OnVmFrameSelectionChanged;
                _vm.LayerVisualChanged += OnVmLayerVisualChanged;
                _vm.Layers.CollectionChanged += OnLayersChanged;
                _vm.Tracks.CollectionChanged += OnLayersChanged;
            }
            InvalidateVisual();
        }

        private void OnVmFrameSelectionChanged(object? sender, (LhfxLayer? Layer, int FrameIndex) args)
        {
            Dispatcher.UIThread.Post(InvalidateVisual, DispatcherPriority.Render);
        }

        private void OnVmLayerVisualChanged(object? sender, EventArgs e)
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                InvalidateVisual();
            }
            else
            {
                Dispatcher.UIThread.Post(InvalidateVisual, DispatcherPriority.Render);
            }
        }

        private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            // Recompute layout or redraw when time, layers, or loop region changes
            if (e.PropertyName == nameof(TimelineViewModel.CurrentTimeMs) ||
                e.PropertyName == nameof(TimelineViewModel.TotalDurationMs) ||
                e.PropertyName == nameof(TimelineViewModel.SelectedLayer) ||
                e.PropertyName == nameof(TimelineViewModel.SelectedFrameIndex) ||
                e.PropertyName == nameof(TimelineViewModel.IsLooping) ||
                e.PropertyName == nameof(TimelineViewModel.LoopStartMs) ||
                e.PropertyName == nameof(TimelineViewModel.LoopEndMs) ||
                e.PropertyName == nameof(TimelineViewModel.HasAudioTrack))
            {
                Dispatcher.UIThread.Post(InvalidateVisual, DispatcherPriority.Render);
            }
        }

        private void OnLayersChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                InvalidateMeasure();
                InvalidateVisual();
            }
            else
            {
                Dispatcher.UIThread.Post(() =>
                {
                    InvalidateMeasure();
                    InvalidateVisual();
                }, DispatcherPriority.Render);
            }
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            float totalH = CalculateTotalContentHeight();
            double w = double.IsInfinity(availableSize.Width) || double.IsNaN(availableSize.Width)
                ? 800.0
                : Math.Max(availableSize.Width, 200.0);
            double h = double.IsInfinity(availableSize.Height) || double.IsNaN(availableSize.Height)
                ? totalH
                : Math.Max(totalH, availableSize.Height);
            return new Size(w, h);
        }

        public float CalculateTotalContentHeight()
        {
            float h = RulerHeight;
            if (_vm?.HasAudioTrack == true) h += AudioRowHeight;
            int tracks = _vm?.Tracks.Count ?? 0;
            h += tracks * TrackRowHeight;
            return Math.Max(h + 30.0f, 180.0f);
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);

            double width = Bounds.Width;
            double height = Bounds.Height;
            if (width < 20 || height < 20 || _vm == null) return;

            float totalDuration = Math.Max(_vm.TotalDurationMs, 100.0f);
            float effectiveWidth = (float)width * ZoomFactor;

            // 1. Track area background
            context.FillRectangle(BgBrush, new Rect(0, 0, width, height));

            // 2. Vertical time grid
            CalculateTimeGrid(totalDuration, out float minorStepMs, out float majorStepMs);
            DrawTimeGrid(context, effectiveWidth, height, totalDuration, minorStepMs, majorStepMs);

            // 3. Loop region
            if (_vm.IsLooping || (_vm.LoopEndMs > _vm.LoopStartMs && _vm.LoopEndMs < totalDuration))
            {
                DrawLoopRegion(context, effectiveWidth, height, totalDuration);
            }

            // 4. Track lanes and clips
            float currentY = RulerHeight;

            // Audio reference track
            if (_vm.HasAudioTrack)
            {
                DrawAudioTrack(context, currentY, effectiveWidth);
                currentY += AudioRowHeight;
            }

            // Haptic layer tracks (each track may contain 1..N sequential clips)
            for (int i = 0; i < _vm.Tracks.Count; i++)
            {
                var track = _vm.Tracks[i];
                DrawHapticTrackRow(context, track, i, currentY, effectiveWidth, totalDuration);
                currentY += TrackRowHeight;
            }

            // 5. Time ruler bar (drawn on top of tracks)
            DrawTimeRuler(context, effectiveWidth, totalDuration, minorStepMs, majorStepMs);

            // 6. Master playhead needle
            DrawPlayhead(context, effectiveWidth, height, totalDuration);
        }

        private static void CalculateTimeGrid(float totalDurationMs, out float minorStepMs, out float majorStepMs)
        {
            if (totalDurationMs <= 1200.0f)
            {
                minorStepMs = 50.0f;
                majorStepMs = 250.0f;
            }
            else if (totalDurationMs <= 2500.0f)
            {
                minorStepMs = 100.0f;
                majorStepMs = 500.0f;
            }
            else if (totalDurationMs <= 6000.0f)
            {
                minorStepMs = 250.0f;
                majorStepMs = 1000.0f;
            }
            else
            {
                minorStepMs = 500.0f;
                majorStepMs = 2000.0f;
            }
        }

        private void DrawTimeGrid(DrawingContext context, float effectiveWidth, double height, float totalDurationMs, float minorStepMs, float majorStepMs)
        {
            for (float t = minorStepMs; t <= totalDurationMs; t += minorStepMs)
            {
                float x = (t / totalDurationMs) * effectiveWidth - HorizontalScrollOffset;
                if (x < -10 || x > Bounds.Width + 10) continue;

                bool isMajor = MathF.Abs(t % majorStepMs) < 0.1f || MathF.Abs((t % majorStepMs) - majorStepMs) < 0.1f;
                context.DrawLine(isMajor ? MajorGridPen : MinorGridPen, new Point(x, RulerHeight), new Point(x, height));
            }
        }

        private void DrawLoopRegion(DrawingContext context, float effectiveWidth, double height, float totalDurationMs)
        {
            if (_vm == null) return;
            float x1 = (_vm.LoopStartMs / totalDurationMs) * effectiveWidth - HorizontalScrollOffset;
            float x2 = (_vm.LoopEndMs / totalDurationMs) * effectiveWidth - HorizontalScrollOffset;
            if (x2 <= x1) return;

            // Semi-transparent band across tracks
            context.FillRectangle(LoopRegionTracksBrush, new Rect(x1, RulerHeight, x2 - x1, height - RulerHeight));

            // Highlight bar on the ruler
            context.FillRectangle(LoopRegionRulerBrush, new Rect(x1, 0, x2 - x1, RulerHeight));
            context.DrawLine(LoopBracketPen, new Point(x1, 0), new Point(x1, RulerHeight));
            context.DrawLine(LoopBracketPen, new Point(x2, 0), new Point(x2, RulerHeight));

            // Bracket markers [ and ]
            context.DrawLine(LoopBracketPen, new Point(x1, 2), new Point(x1 + 6, 2));
            context.DrawLine(LoopBracketPen, new Point(x1, RulerHeight - 2), new Point(x1 + 6, RulerHeight - 2));
            context.DrawLine(LoopBracketPen, new Point(x2, 2), new Point(x2 - 6, 2));
            context.DrawLine(LoopBracketPen, new Point(x2, RulerHeight - 2), new Point(x2 - 6, RulerHeight - 2));
        }

        private void DrawAudioTrack(DrawingContext context, float y, float effectiveWidth)
        {
            if (_vm == null) return;
            // Audio track background
            context.FillRectangle(AudioTrackBg, new Rect(0, y, Bounds.Width, AudioRowHeight));
            context.DrawLine(TrackDividerPen, new Point(0, y + AudioRowHeight), new Point(Bounds.Width, y + AudioRowHeight));

            // Zero-crossing centerline
            float midY = y + (AudioRowHeight / 2.0f);
            context.DrawLine(AudioZeroLinePen, new Point(0, midY), new Point(Bounds.Width, midY));

            // Render waveform from audio mipmaps
            if (_vm.AudioMipmaps != null && _vm.AudioDurationMs > 0)
            {
                var (peaks, _) = _vm.AudioMipmaps.GetOptimalLod((float)Bounds.Width);
                if (peaks.Length > 0)
                {
                    int samplesToDraw = Math.Min(peaks.Length, (int)Bounds.Width);
                    float halfH = (AudioRowHeight - 10.0f) * 0.5f;

                    for (int px = 0; px < samplesToDraw; px++)
                    {
                        int pIdx = (int)((px / (float)samplesToDraw) * peaks.Length);
                        float min = peaks[pIdx].Min;
                        float max = peaks[pIdx].Max;

                        float yTop = midY - (max * halfH);
                        float yBot = midY - (min * halfH);
                        if (MathF.Abs(yBot - yTop) < 1.0f) yBot = yTop + 1.0f;

                        context.DrawLine(AudioWavePen, new Point(px, yTop), new Point(px, yBot));
                    }
                }
            }
        }

        private void DrawHapticTrackRow(DrawingContext context, TimelineTrackRow track, int index, float y, float effectiveWidth, float totalDurationMs)
        {
            if (_vm == null) return;

            // 1. Track lane background
            var bg = (index % 2 == 0) ? TrackEvenBg : TrackOddBg;
            context.FillRectangle(bg, new Rect(0, y, Bounds.Width, TrackRowHeight));
            context.DrawLine(TrackDividerPen, new Point(0, y + TrackRowHeight), new Point(Bounds.Width, y + TrackRowHeight));

            // 2. Clips on this track (selected clip drawn on top)
            LhfxLayer? selectedClip = null;
            foreach (var clip in track.Clips)
            {
                if (ReferenceEquals(clip, _vm.SelectedLayer))
                {
                    selectedClip = clip;
                    continue;
                }
                DrawHapticClip(context, clip, y, effectiveWidth, totalDurationMs, isSelected: false);
            }
            if (selectedClip != null)
            {
                DrawHapticClip(context, selectedClip, y, effectiveWidth, totalDurationMs, isSelected: true);
            }
        }

        private void DrawHapticClip(DrawingContext context, LhfxLayer layer, float y, float effectiveWidth, float totalDurationMs, bool isSelected)
        {
            // Clip geometry
            float duration = Math.Max(layer.Envelope.AttackMs + layer.Envelope.DecayMs + layer.Envelope.ReleaseMs, 35.0f);
            float clipX = (layer.TimeOffsetMs / totalDurationMs) * effectiveWidth - HorizontalScrollOffset;
            float clipW = Math.Max((duration / totalDurationMs) * effectiveWidth, 44.0f);
            float clipY = y + 4.0f;
            float clipH = TrackRowHeight - 8.0f;

            var clipRect = new Rect(clipX, clipY, clipW, clipH);

            // Modality-specific color palette
            GetModalityColors(layer.Modality, isSelected, out var bodyBrush, out var headerBrush, out var borderPen, out var accentColor);

            using (context.PushClip(clipRect))
            {
                // Rounded clip body
                context.FillRectangle(bodyBrush, clipRect, 4.0f);

                // Clip header bar
                var headerRect = new Rect(clipX, clipY, clipW, 15.0f);
                context.FillRectangle(headerBrush, headerRect, 4.0f);

                // Clip title with duration (auto-fitted to clip width)
                bool hasMotorFrames = SimpleMotorFrameCodec.TryGetExplicitFrames(layer, out var motorFrames);
                string label = hasMotorFrames && motorFrames.Count > 1
                    ? $"{layer.Id} • {motorFrames.Count} steps ({duration:F0} ms)"
                    : $"{layer.Id} ({duration:F0} ms)";
                var text = CreateText(label, 10.0, Brushes.White, FontWeight.SemiBold);
                if (text.Width + 10.0 > clipW && hasMotorFrames && motorFrames.Count > 1)
                {
                    label = $"{motorFrames.Count} steps ({duration:F0} ms)";
                    text = CreateText(label, 10.0, Brushes.White, FontWeight.SemiBold);
                }
                if (text.Width + 10.0 > clipW)
                {
                    label = $"{duration:F0} ms";
                    text = CreateText(label, 9.5, Brushes.White, FontWeight.SemiBold);
                }
                context.DrawText(text, new Point(clipX + 6.0, clipY + 1.0));

                // Inner visualization: merged-effect steps OR ADSR curve
                if (hasMotorFrames)
                {
                    int activeFrame = isSelected && _vm != null ? _vm.SelectedFrameIndex : -1;
                    DrawMotorFramesProfile(context, layer, motorFrames, duration, clipX, clipY + 15.0f, clipW, clipH - 17.0f, accentColor, activeFrame);
                }
                else
                {
                    DrawEnvelopeCurve(context, layer.Envelope, clipX, clipY + 15.0f, clipW, clipH - 17.0f, accentColor);
                }

                // Resize handle (right clip edge)
                var gripBrush = new SolidColorBrush(Color.FromArgb(160, accentColor.R, accentColor.G, accentColor.B));
                context.FillRectangle(gripBrush, new Rect(clipX + clipW - 4.0, clipY + 17.0, 2.5, clipH - 21.0), 1.0f);
            }

            // Draw clip outline after PushClip so the full 2px border is not clipped
            context.DrawRectangle(borderPen, clipRect, 4.0f);
        }

        private static void DrawMotorFramesProfile(
            DrawingContext context,
            LhfxLayer layer,
            IReadOnlyList<SimpleMotorFrame> frames,
            float totalLayerDuration,
            float x,
            float y,
            float w,
            float h,
            Color accentColor,
            int selectedFrameIndex)
        {
            if (w < 8.0f || h < 6.0f || frames.Count == 0) return;

            float span = Math.Max(totalLayerDuration, SimpleMotorFrameCodec.ComputeTotalDurationMs(frames));
            if (span <= 1.0f) return;

            float baseY = y + h - 1.5f;
            float maxBarH = Math.Max(4.0f, h - 4.0f);

            var (transitionMode, transitionMs) = SimpleMotorFrameCodec.GetTransitionSettings(layer);
            bool isSmoothCurve = transitionMode != SimpleMotorFrameCodec.TransitionStep && transitionMs > 1.0f;

            var normalFill = new SolidColorBrush(Color.FromArgb(isSmoothCurve ? (byte)28 : (byte)65, accentColor.R, accentColor.G, accentColor.B));
            var activeFill = new SolidColorBrush(Color.FromArgb(isSmoothCurve ? (byte)62 : (byte)125, accentColor.R, accentColor.G, accentColor.B));
            var topPen = new Pen(new SolidColorBrush(Color.FromArgb(220, accentColor.R, accentColor.G, accentColor.B)), isSmoothCurve ? 1.8 : 1.6);
            var activeTopPen = new Pen(Brushes.White, 1.8);
            var dividerPen = new Pen(new SolidColorBrush(Color.FromArgb(140, 255, 255, 255)), 1.0);
            var labelBrush = new SolidColorBrush(Color.FromArgb(200, 225, 238, 250));

            for (int i = 0; i < frames.Count; i++)
            {
                var f = frames[i];
                float fx1 = x + (Math.Max(0.0f, f.StartMs) / span) * w;
                float fw = (Math.Max(10.0f, f.DurationMs) / span) * w;
                if (fw < 2.0f) continue;

                float peak = Math.Clamp(SimpleMotorFrameCodec.GetFramePeakIntensity(f), 0.05f, 1.0f);
                float barH = Math.Max(3.0f, peak * maxBarH);
                float topY = baseY - barH;
                bool isFrameSelected = i == selectedFrameIndex;

                if (isSmoothCurve)
                {
                    if (isFrameSelected)
                    {
                        context.FillRectangle(activeFill, new Rect(fx1, y + 1.0f, fw, Math.Max(2.0f, baseY - (y + 1.0f))));
                    }
                    else
                    {
                        context.FillRectangle(normalFill, new Rect(fx1, topY, fw, barH));
                    }
                }
                else
                {
                    var segRect = new Rect(fx1, topY, fw, barH);
                    context.FillRectangle(isFrameSelected ? activeFill : normalFill, segRect);
                    context.DrawLine(isFrameSelected ? activeTopPen : topPen, new Point(fx1, topY), new Point(fx1 + fw, topY));
                }

                if (i > 0)
                {
                    context.DrawLine(dividerPen, new Point(fx1, y + 1.0f), new Point(fx1, baseY));
                }

                if (fw >= 26.0f)
                {
                    string stepInfo = $"{f.MotorIntensities.Count}m";
                    var txt = CreateText(stepInfo, 8.5, labelBrush, FontWeight.Medium);
                    if (txt.Width + 6.0 < fw)
                    {
                        context.DrawText(txt, new Point(fx1 + 4.0, Math.Max(y + 1.0, baseY - 12.0)));
                    }
                }
            }

            if (isSmoothCurve)
            {
                int sampleSteps = Math.Clamp((int)Math.Ceiling(w / 3.0f), 24, 96);
                var fillGeometry = new StreamGeometry();
                var strokeGeometry = new StreamGeometry();

                using (var fCtx = fillGeometry.Open())
                using (var sCtx = strokeGeometry.Open())
                {
                    fCtx.BeginFigure(new Point(x, baseY), true);
                    for (int k = 0; k <= sampleSteps; k++)
                    {
                        float norm = k / (float)sampleSteps;
                        float px = x + norm * w;
                        float sampleT = Math.Clamp(norm * span, 0.0f, Math.Max(0.0f, span - 0.05f));
                        float energy = SimpleMotorFrameCodec.TryEvaluateFrameEnergy(layer, sampleT, out float eval)
                            ? Math.Clamp(eval, 0.0f, 1.0f)
                            : 0.0f;
                        float py = baseY - (energy * maxBarH);
                        var pt = new Point(px, py);

                        fCtx.LineTo(pt);
                        if (k == 0) sCtx.BeginFigure(pt, false);
                        else sCtx.LineTo(pt);
                    }
                    fCtx.LineTo(new Point(x + w, baseY));
                    fCtx.EndFigure(true);
                    sCtx.EndFigure(false);
                }

                var curveFill = new SolidColorBrush(Color.FromArgb(72, accentColor.R, accentColor.G, accentColor.B));
                context.DrawGeometry(curveFill, null, fillGeometry);
                context.DrawGeometry(null, topPen, strokeGeometry);
            }
        }

        private static void DrawEnvelopeCurve(DrawingContext context, LhfxEnvelope env, float x, float y, float w, float h, Color accentColor)
        {
            if (w < 10.0f || h < 6.0f) return;

            float totalEnv = Math.Max(env.AttackMs + env.DecayMs + env.ReleaseMs, 1.0f);
            float attW = (env.AttackMs / totalEnv) * w;
            float decW = (env.DecayMs / totalEnv) * w;
            float relW = (env.ReleaseMs / totalEnv) * w;
            float susW = Math.Max(w - (attW + decW + relW), 0.0f);

            float baseY = y + h - 2.0f;
            float peakY = y + 2.0f;
            float susY = baseY - (Math.Clamp(env.SustainLevel, 0.0f, 1.0f) * (baseY - peakY));

            var geom = new StreamGeometry();
            using (var ctx = geom.Open())
            {
                ctx.BeginFigure(new Point(x, baseY), isFilled: true);
                ctx.LineTo(new Point(x + attW, peakY));
                ctx.LineTo(new Point(x + attW + decW, susY));
                ctx.LineTo(new Point(x + attW + decW + susW, susY));
                ctx.LineTo(new Point(x + w, baseY));
                ctx.EndFigure(isClosed: true);
            }

            // Fill area under the curve
            var fillBrush = new SolidColorBrush(Color.FromArgb(45, accentColor.R, accentColor.G, accentColor.B));
            var curvePen = new Pen(new SolidColorBrush(Color.FromArgb(200, accentColor.R, accentColor.G, accentColor.B)), 1.5);
            context.DrawGeometry(fillBrush, curvePen, geom);
        }

        private void DrawTimeRuler(DrawingContext context, float effectiveWidth, float totalDurationMs, float minorStepMs, float majorStepMs)
        {
            // Ruler background bar
            context.FillRectangle(RulerBgBrush, new Rect(0, 0, Bounds.Width, RulerHeight));
            context.DrawLine(RulerBorderPen, new Point(0, RulerHeight), new Point(Bounds.Width, RulerHeight));

            var textBrush = new SolidColorBrush(Color.Parse("#9DA5B4"));
            var tickPen = new Pen(new SolidColorBrush(Color.Parse("#616877")), 1.0);
            var minorTickPen = new Pen(new SolidColorBrush(Color.Parse("#383E4C")), 1.0);

            // Ticks and labels
            for (float t = 0.0f; t <= totalDurationMs; t += minorStepMs)
            {
                float x = (t / totalDurationMs) * effectiveWidth - HorizontalScrollOffset;
                if (x < -20 || x > Bounds.Width + 20) continue;

                bool isMajor = MathF.Abs(t % majorStepMs) < 0.1f || MathF.Abs((t % majorStepMs) - majorStepMs) < 0.1f;
                if (isMajor)
                {
                    context.DrawLine(tickPen, new Point(x, 14), new Point(x, RulerHeight));

                    string timeStr = (t >= 1000.0f)
                        ? $"{t / 1000.0f:F1}s"
                        : $"{t:F0} ms";

                    var txt = CreateText(timeStr, 9.5, textBrush, FontWeight.Medium);
                    // Right-align the last label near the right edge so it is not clipped
                    double textX = (x + txt.Width + 6.0 > Bounds.Width)
                        ? Math.Max(2.0, Bounds.Width - txt.Width - 4.0)
                        : x + 3.0;
                    context.DrawText(txt, new Point(textX, 2.0));
                }
                else
                {
                    context.DrawLine(minorTickPen, new Point(x, 20), new Point(x, RulerHeight));
                }
            }
        }

        private void DrawPlayhead(DrawingContext context, float effectiveWidth, double height, float totalDurationMs)
        {
            if (_vm == null) return;
            float x = (_vm.CurrentTimeMs / totalDurationMs) * effectiveWidth - HorizontalScrollOffset;

            // 1. Vertical playhead line spanning the full height
            context.DrawLine(PlayheadPen, new Point(x, 0), new Point(x, height));

            // 2. Playhead cursor on the ruler (standard DAW marker)
            var cursorGeom = new StreamGeometry();
            using (var ctx = cursorGeom.Open())
            {
                ctx.BeginFigure(new Point(x - 6.0, 0), isFilled: true);
                ctx.LineTo(new Point(x + 6.0, 0));
                ctx.LineTo(new Point(x + 6.0, 11.0));
                ctx.LineTo(new Point(x, 17.0));
                ctx.LineTo(new Point(x - 6.0, 11.0));
                ctx.EndFigure(isClosed: true);
            }
            context.DrawGeometry(PlayheadHeadBrush, PlayheadHeadOutline, cursorGeom);

            // White dot in the center of the cursor
            context.DrawEllipse(Brushes.White, null, new Point(x, 6.0), 1.5, 1.5);
        }

        private static void GetModalityColors(string modality, bool isSelected, out IBrush body, out IBrush header, out IPen border, out Color accent)
        {
            switch (modality?.ToLowerInvariant())
            {
                case "ems":
                    accent = Color.Parse("#D470FF");
                    body = new SolidColorBrush(Color.Parse("#281138"));
                    header = new SolidColorBrush(Color.Parse("#491D65"));
                    border = isSelected
                        ? new Pen(new SolidColorBrush(Color.Parse("#F2ACFF")), 2.0)
                        : new Pen(new SolidColorBrush(Color.Parse("#8738B8")), 1.0);
                    break;

                case "thermal":
                    accent = Color.Parse("#FF7A50");
                    body = new SolidColorBrush(Color.Parse("#351307"));
                    header = new SolidColorBrush(Color.Parse("#61240E"));
                    border = isSelected
                        ? new Pen(new SolidColorBrush(Color.Parse("#FFA688")), 2.0)
                        : new Pen(new SolidColorBrush(Color.Parse("#B8421A")), 1.0);
                    break;

                case "pressure":
                    accent = Color.Parse("#48DF88");
                    body = new SolidColorBrush(Color.Parse("#0C2A17"));
                    header = new SolidColorBrush(Color.Parse("#164D2B"));
                    border = isSelected
                        ? new Pen(new SolidColorBrush(Color.Parse("#82FFAF")), 2.0)
                        : new Pen(new SolidColorBrush(Color.Parse("#238A4B")), 1.0);
                    break;

                case "vibro":
                default:
                    accent = Color.Parse("#00E5FF");
                    body = new SolidColorBrush(Color.Parse("#092D47"));
                    header = new SolidColorBrush(Color.Parse("#0A4C78"));
                    border = isSelected
                        ? new Pen(new SolidColorBrush(Color.Parse("#00FFFF")), 2.0)
                        : new Pen(new SolidColorBrush(Color.Parse("#007ACC")), 1.0);
                    break;
            }
        }

        private static FormattedText CreateText(string text, double fontSize, IBrush brush, FontWeight weight = FontWeight.Normal)
        {
            return new FormattedText(
                text,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface(FontFamily.Default, FontStyle.Normal, weight),
                fontSize,
                brush);
        }

        #region Mouse Event Handling

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (_vm == null) return;

            var pt = e.GetPosition(this);
            var props = e.GetCurrentPoint(this).Properties;
            e.Pointer.Capture(this);

            if (props.IsMiddleButtonPressed)
            {
                _isPanning = true;
                _panStartPointerX = pt.X;
                _panStartScrollOffset = HorizontalScrollOffset;
                e.Handled = true;
                return;
            }

            float totalDuration = Math.Max(_vm.TotalDurationMs, 100.0f);
            float effectiveWidth = (float)Bounds.Width * ZoomFactor;

            // Click on the time ruler -> scrub playhead
            if (pt.Y <= RulerHeight)
            {
                _isScrubbingRuler = true;
                UpdateTimeFromPointer(pt.X, effectiveWidth, totalDuration);
                e.Handled = true;
                return;
            }

            // Click inside the track area -> hit-test clips (or the right-edge resize handle)
            var (clickedLayer, isRightEdge) = FindLayerAtPoint(pt, effectiveWidth, totalDuration);
            if (clickedLayer != null)
            {
                if (SimpleMotorFrameCodec.TryGetExplicitFrames(clickedLayer, out var frames))
                {
                    float clickedAbsMs = (float)((pt.X + HorizontalScrollOffset) / Math.Max(effectiveWidth, 10.0f)) * totalDuration;
                    float localMs = Math.Max(0.0f, clickedAbsMs - clickedLayer.TimeOffsetMs);
                    SimpleMotorFrameCodec.FindFrameAtLocalTime(frames, localMs, out int frameIdx);
                    if (frameIdx < 0) frameIdx = frames.Count - 1;
                    _vm.SelectLayerAndFrame(clickedLayer, frameIdx);
                }
                else
                {
                    _vm.SelectedLayer = clickedLayer;
                }
                _dragStartPointerX = pt.X;

                if (isRightEdge)
                {
                    _resizedLayer = clickedLayer;
                    _draggedLayer = null;
                    _resizeStartDecayMs = clickedLayer.Envelope.DecayMs;
                    _resizeStartReleaseMs = clickedLayer.Envelope.ReleaseMs;
                    _resizeStartFrames = SimpleMotorFrameCodec.TryGetExplicitFrames(clickedLayer, out var startFrames)
                        ? TimelineViewModel.CloneSimpleMotorFrames(startFrames)
                        : null;
                }
                else
                {
                    _draggedLayer = clickedLayer;
                    _resizedLayer = null;
                    _resizeStartFrames = null;
                    _dragStartTimeOffset = clickedLayer.TimeOffsetMs;
                }

                InvalidateVisual();
                e.Handled = true;
                return;
            }

            // Click on empty lane space -> jump playhead immediately (DAW standard)
            _isScrubbingRuler = true;
            UpdateTimeFromPointer(pt.X, effectiveWidth, totalDuration);
            e.Handled = true;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (_vm == null) return;

            var pt = e.GetPosition(this);
            float totalDuration = Math.Max(_vm.TotalDurationMs, 100.0f);
            float effectiveWidth = (float)Bounds.Width * ZoomFactor;

            if (_isPanning)
            {
                double deltaX = pt.X - _panStartPointerX;
                HorizontalScrollOffset = _panStartScrollOffset - (float)deltaX;
                InvalidateVisual();
                e.Handled = true;
                return;
            }

            if (_isScrubbingRuler)
            {
                UpdateTimeFromPointer(pt.X, effectiveWidth, totalDuration);
                e.Handled = true;
                return;
            }

            if (_resizedLayer != null)
            {
                double deltaX = pt.X - _dragStartPointerX;
                float deltaMs = (float)(deltaX / effectiveWidth) * totalDuration;
                float snap = _vm.GetSnapIntervalMs();

                if (_resizeStartReleaseMs > 0.5f)
                {
                    float rawRel = Math.Max(10.0f, _resizeStartReleaseMs + deltaMs);
                    _resizedLayer.Envelope.ReleaseMs = Math.Clamp(MathF.Round(rawRel / snap) * snap, 10.0f, 5000.0f);
                }
                else
                {
                    float rawDec = Math.Max(10.0f, _resizeStartDecayMs + deltaMs);
                    float newDecay = Math.Clamp(MathF.Round(rawDec / snap) * snap, 10.0f, 5000.0f);
                    _resizedLayer.Envelope.DecayMs = newDecay;

                    if (SimpleMotorFrameCodec.TryGetExplicitFrames(_resizedLayer, out var frames) && frames.Count > 0)
                    {
                        float targetTotal = _resizedLayer.Envelope.AttackMs + newDecay + _resizedLayer.Envelope.ReleaseMs;
                        var last = frames[^1];
                        last.DurationMs = Math.Max(20.0f, targetTotal - last.StartMs);
                        SimpleMotorFrameCodec.ApplyFramesToLayer(_resizedLayer, frames);
                    }
                }

                _vm.NotifyLayerDurationResized(_resizedLayer);
                InvalidateVisual();
                e.Handled = true;
                return;
            }

            if (_draggedLayer != null)
            {
                double deltaX = pt.X - _dragStartPointerX;

                float deltaMs = (float)(deltaX / effectiveWidth) * totalDuration;
                float rawOffset = Math.Max(0.0f, _dragStartTimeOffset + deltaMs);

                // Snap to grid
                float snap = _vm.GetSnapIntervalMs();
                float snappedOffset = MathF.Round(rawOffset / snap) * snap;
                _draggedLayer.TimeOffsetMs = Math.Clamp(snappedOffset, 0.0f, Math.Max(0.0f, totalDuration - 20.0f));

                _vm.UpdateActiveLiveEnergy();
                InvalidateVisual();
                e.Handled = true;
                return;
            }

            // Update cursor when hovering over a clip's right edge
            var (hoverLayer, hoverEdge) = FindLayerAtPoint(pt, effectiveWidth, totalDuration);
            Cursor = hoverLayer != null ? (hoverEdge ? ResizeCursor : HandCursor) : Cursor.Default;
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (_vm != null)
            {
                if (_isScrubbingRuler)
                {
                    _vm.FlushScrub();
                }

                if (_draggedLayer != null)
                {
                    _vm.CommitLayerMoveUndoable(_draggedLayer, _dragStartTimeOffset, _draggedLayer.TimeOffsetMs);
                }

                if (_resizedLayer != null)
                {
                    List<SimpleMotorFrame>? endFrames = SimpleMotorFrameCodec.TryGetExplicitFrames(_resizedLayer, out var curFrames)
                        ? TimelineViewModel.CloneSimpleMotorFrames(curFrames)
                        : null;
                    _vm.CommitLayerResizeUndoable(
                        _resizedLayer,
                        _resizeStartDecayMs,
                        _resizeStartReleaseMs,
                        _resizedLayer.Envelope.DecayMs,
                        _resizedLayer.Envelope.ReleaseMs,
                        _resizeStartFrames,
                        endFrames);
                }
            }

            _isPanning = false;
            _isScrubbingRuler = false;
            _draggedLayer = null;
            _resizedLayer = null;
            _resizeStartFrames = null;
            e.Pointer.Capture(null);
            e.Handled = true;
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                // Ctrl + mouse wheel zoom
                ZoomFactor = Math.Clamp(ZoomFactor + (float)e.Delta.Y * 0.15f, 0.5f, 6.0f);
                InvalidateVisual();
                e.Handled = true;
            }
            else if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) || Math.Abs(e.Delta.X) > 0.01)
            {
                float scrollDelta = Math.Abs(e.Delta.X) > 0.01 ? -(float)e.Delta.X * 60.0f : -(float)e.Delta.Y * 60.0f;
                HorizontalScrollOffset += scrollDelta;
                InvalidateVisual();
                e.Handled = true;
            }
        }

        private void UpdateTimeFromPointer(double pointerX, float effectiveWidth, float totalDurationMs)
        {
            if (_vm == null || effectiveWidth <= 10.0f) return;
            float timeMs = (float)((pointerX + HorizontalScrollOffset) / effectiveWidth) * totalDurationMs;
            _vm.CurrentTimeMs = Math.Clamp(timeMs, 0.0f, totalDurationMs);
            InvalidateVisual();
        }

        private (LhfxLayer? Layer, bool IsRightEdge) FindLayerAtPoint(Point pt, float effectiveWidth, float totalDurationMs)
        {
            if (_vm == null) return (null, false);
            float currentY = RulerHeight;
            if (_vm.HasAudioTrack) currentY += AudioRowHeight;

            for (int i = 0; i < _vm.Tracks.Count; i++)
            {
                float laneTop = currentY + (i * TrackRowHeight);
                float laneBottom = laneTop + TrackRowHeight;

                if (pt.Y >= laneTop && pt.Y <= laneBottom)
                {
                    var track = _vm.Tracks[i];
                    // Check the currently selected clip first (drawn on top), then walk backward
                    if (_vm.SelectedLayer != null && track.Clips.Contains(_vm.SelectedLayer))
                    {
                        var hitSel = HitTestClip(_vm.SelectedLayer, pt, laneTop, effectiveWidth, totalDurationMs);
                        if (hitSel.Hit) return (_vm.SelectedLayer, hitSel.IsRightEdge);
                    }

                    for (int c = track.Clips.Count - 1; c >= 0; c--)
                    {
                        var clip = track.Clips[c];
                        var hit = HitTestClip(clip, pt, laneTop, effectiveWidth, totalDurationMs);
                        if (hit.Hit) return (clip, hit.IsRightEdge);
                    }
                }
            }

            return (null, false);
        }

        private (bool Hit, bool IsRightEdge) HitTestClip(LhfxLayer layer, Point pt, float laneTop, float effectiveWidth, float totalDurationMs)
        {
            float duration = Math.Max(layer.Envelope.AttackMs + layer.Envelope.DecayMs + layer.Envelope.ReleaseMs, 35.0f);
            float clipX = (layer.TimeOffsetMs / totalDurationMs) * effectiveWidth - HorizontalScrollOffset;
            float clipW = Math.Max((duration / totalDurationMs) * effectiveWidth, 44.0f);

            var clipRect = new Rect(clipX, laneTop + 4.0f, clipW, TrackRowHeight - 8.0f);
            if (clipRect.Contains(pt))
            {
                bool isRightEdge = pt.X >= (clipX + clipW - 9.0);
                return (true, isRightEdge);
            }
            return (false, false);
        }

        #endregion
    }
}
