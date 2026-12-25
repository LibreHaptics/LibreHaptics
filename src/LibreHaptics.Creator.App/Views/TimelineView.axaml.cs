// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Creator.App.Rendering;
using LibreHaptics.Creator.App.ViewModels;

namespace LibreHaptics.Creator.App.Views
{
    public partial class TimelineView : UserControl
    {
        private TimelineViewModel? _boundVm;
        private static readonly IBrush SelectedTrackBg = new SolidColorBrush(Color.Parse("#222A38"));
        private static readonly IBrush NormalTrackBg = new SolidColorBrush(Color.Parse("#171A21"));

        public TimelineView()
        {
            InitializeComponent();
            DataContextChanged += OnTimelineDataContextChanged;

            var btnZoomIn = this.FindControl<Button>("BtnZoomIn");
            var btnZoomOut = this.FindControl<Button>("BtnZoomOut");
            var btnZoomFit = this.FindControl<Button>("BtnZoomFit");
            var canvas = this.FindControl<HapticTimelineControl>("TimelineCanvas");
            var hScroll = this.FindControl<ScrollBar>("TimelineHorizontalScroll");
            bool syncingScroll = false;

            void SyncScrollBarFromCanvas()
            {
                if (canvas == null || hScroll == null || syncingScroll) return;
                syncingScroll = true;
                try
                {
                    float maxScroll = canvas.MaxHorizontalScrollOffset;
                    hScroll.IsVisible = canvas.ZoomFactor > 1.01f && maxScroll > 1.0f;
                    hScroll.Maximum = Math.Max(0.0, maxScroll);
                    hScroll.ViewportSize = Math.Max(1.0, canvas.Bounds.Width);
                    hScroll.Value = Math.Clamp(canvas.HorizontalScrollOffset, 0.0, Math.Max(0.0, maxScroll));
                }
                finally
                {
                    syncingScroll = false;
                }
            }

            if (canvas != null)
            {
                canvas.ScrollStateChanged += (_, _) => SyncScrollBarFromCanvas();
            }

            if (hScroll != null && canvas != null)
            {
                hScroll.PropertyChanged += (_, args) =>
                {
                    if (args.Property == Avalonia.Controls.Primitives.RangeBase.ValueProperty && !syncingScroll)
                    {
                        syncingScroll = true;
                        try
                        {
                            canvas.HorizontalScrollOffset = (float)hScroll.Value;
                            canvas.InvalidateVisual();
                        }
                        finally
                        {
                            syncingScroll = false;
                        }
                    }
                };
            }

            if (btnZoomIn != null && canvas != null)
            {
                btnZoomIn.Click += (s, e) =>
                {
                    canvas.ZoomFactor = Math.Min(canvas.ZoomFactor * 1.30f, 6.0f);
                    SyncScrollBarFromCanvas();
                    canvas.InvalidateVisual();
                };
            }

            if (btnZoomOut != null && canvas != null)
            {
                btnZoomOut.Click += (s, e) =>
                {
                    canvas.ZoomFactor = Math.Max(canvas.ZoomFactor / 1.30f, 0.5f);
                    SyncScrollBarFromCanvas();
                    canvas.InvalidateVisual();
                };
            }

            if (btnZoomFit != null && canvas != null)
            {
                btnZoomFit.Click += (s, e) =>
                {
                    canvas.ZoomFactor = 1.0f;
                    canvas.HorizontalScrollOffset = 0.0f;
                    SyncScrollBarFromCanvas();
                    canvas.InvalidateVisual();
                };
            }
        }

        private void OnTimelineDataContextChanged(object? sender, EventArgs e)
        {
            if (_boundVm != null)
            {
                _boundVm.PropertyChanged -= OnVmPropertyChanged;
                _boundVm.Tracks.CollectionChanged -= OnTracksCollectionChanged;
            }

            _boundVm = DataContext as TimelineViewModel;
            if (_boundVm != null)
            {
                _boundVm.PropertyChanged += OnVmPropertyChanged;
                _boundVm.Tracks.CollectionChanged += OnTracksCollectionChanged;
                Dispatcher.UIThread.Post(RefreshSelectedTrackHeaderHighlight, DispatcherPriority.Loaded);
            }
        }

        private void OnTracksCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            Dispatcher.UIThread.Post(RefreshSelectedTrackHeaderHighlight, DispatcherPriority.Render);
        }

        private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(TimelineViewModel.SelectedLayer))
            {
                Dispatcher.UIThread.Post(RefreshSelectedTrackHeaderHighlight, DispatcherPriority.Render);
            }
        }

        private void RefreshSelectedTrackHeaderHighlight()
        {
            var list = this.FindControl<ItemsControl>("TrackHeadersList");
            if (list == null || _boundVm == null) return;

            foreach (var visual in list.GetVisualDescendants())
            {
                if (visual is Border border && border.DataContext is TimelineTrackRow track && border.Height == 48)
                {
                    bool containsSelected = _boundVm.SelectedLayer != null && track.Clips.Contains(_boundVm.SelectedLayer);
                    border.Background = containsSelected ? SelectedTrackBg : NormalTrackBg;
                }
            }
        }

        public void OnTrackHeaderPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (sender is Border border && border.DataContext is TimelineTrackRow track && DataContext is TimelineViewModel vm)
            {
                if (vm.SelectedLayer == null || !track.Clips.Contains(vm.SelectedLayer))
                {
                    vm.SelectedLayer = track.Clips.Count > 0 ? track.Clips[^1] : null;
                }
                RefreshSelectedTrackHeaderHighlight();
                var canvas = this.FindControl<HapticTimelineControl>("TimelineCanvas");
                canvas?.InvalidateVisual();
            }
        }
    }
}
