// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using LibreHaptics.Creator.App.ViewModels;
using LibreHaptics.Creator.Core.Project;

namespace LibreHaptics.Creator.App.Views
{
    public partial class Viewport3DView : UserControl
    {
        private ViewportViewModel? _boundVm;
        private EventHandler? _syncHandler;
        private EventHandler<Vector3>? _hitHandler;
        private EventHandler<string>? _cameraHandler;
        private EventHandler<string>? _shaderErrorHandler;

        public Viewport3DView()
        {
            InitializeComponent();
            DataContextChanged += OnDataContextChanged;

            // Attach mouse event handlers directly on ViewportContainer (Tunnel + Bubble)
            // Ensures reliable mouse input delivery (RMB / MMB / LMB / wheel)
            // regardless of OpenGL driver or window compositor quirks on Linux/Windows/macOS.
            var container = this.FindControl<Border>("ViewportContainer") ?? ViewportContainer;
            if (container != null)
            {
                container.AddHandler(PointerPressedEvent, (s, e) =>
                {
                    var pt = e.GetCurrentPoint(Viewport3DControl);
                    Viewport3DControl.HandlePointerPressed(pt.Position, pt.Properties, e.KeyModifiers);
                    e.Pointer.Capture(container);
                    e.Handled = true;
                }, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);

                container.AddHandler(PointerMovedEvent, (s, e) =>
                {
                    var pt = e.GetCurrentPoint(Viewport3DControl);
                    Viewport3DControl.HandlePointerMoved(pt.Position, pt.Properties, e.KeyModifiers);
                    e.Handled = true;
                }, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);

                container.AddHandler(PointerReleasedEvent, (s, e) =>
                {
                    Viewport3DControl.HandlePointerReleased();
                    e.Pointer.Capture(null);
                    e.Handled = true;
                }, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);

                container.AddHandler(PointerCaptureLostEvent, (s, e) =>
                {
                    Viewport3DControl.HandlePointerReleased();
                }, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);

                container.AddHandler(PointerWheelChangedEvent, (s, e) =>
                {
                    Viewport3DControl.HandlePointerWheel((float)e.Delta.Y);
                    e.Handled = true;
                }, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
            }
        }

        private void OnDataContextChanged(object? sender, EventArgs e)
        {
            Unsubscribe();

            if (DataContext is ViewportViewModel vm)
            {
                _boundVm = vm;

                void SyncParameters()
                {
                    vm.SyncToControl(Viewport3DControl);
                }

                _syncHandler = (s, args) => SyncParameters();
                vm.ViewportParametersChanged += _syncHandler;

                _hitHandler = (s, hitPos) => vm.SetHitFrom3D(hitPos);
                Viewport3DControl.HitPositionChanged += _hitHandler;

                _cameraHandler = (s, preset) =>
                {
                    Viewport3DControl.SetCameraPreset(preset);
                    if (preset == "toggle_projection" && _boundVm != null)
                    {
                        // Control toggled projection; sync the VM (no recursion -
                        // SyncToControl writes the same value back).
                        _boundVm.IsOrthographic = Viewport3DControl.IsOrthographic;
                    }
                };
                vm.CameraPresetRequested += _cameraHandler;

                _shaderErrorHandler = (s, msg) => System.Diagnostics.Debug.WriteLine(msg);
                Viewport3DControl.ShaderErrorRaised += _shaderErrorHandler;

                vm.CaptureLiveCameraState = () => new ViewportCameraSettings
                {
                    YawRad = Viewport3DControl.CameraYaw,
                    PitchRad = Viewport3DControl.CameraPitch,
                    Distance = Viewport3DControl.CameraDistance,
                    TargetX = Viewport3DControl.CameraTarget.X,
                    TargetY = Viewport3DControl.CameraTarget.Y,
                    TargetZ = Viewport3DControl.CameraTarget.Z,
                    IsOrthographic = Viewport3DControl.IsOrthographic
                };
                vm.ApplyLiveCameraState = settings =>
                {
                    Viewport3DControl.CameraYaw = settings.YawRad;
                    Viewport3DControl.CameraPitch = settings.PitchRad;
                    Viewport3DControl.CameraDistance = settings.Distance;
                    Viewport3DControl.CameraTarget = new Vector3(settings.TargetX, settings.TargetY, settings.TargetZ);
                    Viewport3DControl.IsOrthographic = settings.IsOrthographic;
                    Viewport3DControl.RequestNextFrameRendering();
                };

                SyncParameters();
            }
        }

        private void Unsubscribe()
        {
            if (_boundVm != null)
            {
                _boundVm.CaptureLiveCameraState = null;
                _boundVm.ApplyLiveCameraState = null;
            }
            if (_boundVm != null && _syncHandler != null)
                _boundVm.ViewportParametersChanged -= _syncHandler;
            if (_boundVm != null && _cameraHandler != null)
                _boundVm.CameraPresetRequested -= _cameraHandler;
            if (Viewport3DControl != null && _hitHandler != null)
                Viewport3DControl.HitPositionChanged -= _hitHandler;
            if (Viewport3DControl != null && _shaderErrorHandler != null)
                Viewport3DControl.ShaderErrorRaised -= _shaderErrorHandler;

            _boundVm = null;
            _syncHandler = null;
            _hitHandler = null;
            _cameraHandler = null;
            _shaderErrorHandler = null;
        }

        /// <summary>
        /// Mouse wheel over a motor tile in Simple Mode adjusts that motor's individual power (±5%).
        /// </summary>
        public void OnMotorTilePointerWheelChanged(object? sender, PointerWheelEventArgs e)
        {
            if (sender is Control { DataContext: SimpleMotorNode node } && DataContext is ViewportViewModel vm)
            {
                float delta = e.Delta.Y > 0 ? 0.05f : (e.Delta.Y < 0 ? -0.05f : 0.0f);
                if (MathF.Abs(delta) > 0.001f)
                {
                    vm.AdjustMotorIntensity(node, delta);
                    e.Handled = true;
                }
            }
        }

        /// <summary>
        /// Right-clicking a motor tile focuses it for slider editing without changing the selection.
        /// </summary>
        public void OnMotorTilePointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (sender is Control { DataContext: SimpleMotorNode node } && DataContext is ViewportViewModel vm)
            {
                var props = e.GetCurrentPoint(this).Properties;
                if (props.IsRightButtonPressed)
                {
                    vm.FocusSimpleMotor(node);
                    e.Handled = true;
                }
            }
        }
    }
}
