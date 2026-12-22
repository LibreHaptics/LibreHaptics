// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Numerics;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using Avalonia.Rendering;
using Silk.NET.OpenGL;
using LibreHaptics.Common.ABI;
using LibreHaptics.Loom.HVBAP;
using LibreHaptics.Loom.Splines;
using LibreHaptics.Creator.App.Rendering.Overlays;
using LibreHaptics.Creator.Core.Geometry;
using LibreHaptics.Creator.Core.Routing;

namespace LibreHaptics.Creator.App.Rendering
{
    /// <summary>
    /// Hardware-accelerated 3D viewport for normalized TCS torso space.
    /// Integrates Silk.NET (OpenGL 3.3 Core Profile) with Avalonia's OpenGlControlBase.
    /// Supports Blinn-Phong mannequin shading, dynamic H-VBAP heatmaps,
    /// surface snapping, and gizmo manipulators.
    /// </summary>
    public sealed class HapticTcsViewportControl : OpenGlControlBase, ICustomHitTest
    {
        private GL? _gl;

        // Mannequin mesh buffers
        private uint _mannequinVao;
        private uint _mannequinVbo;
        private uint _mannequinEbo;
        private int _mannequinIndexCount;
        private uint _mannequinProgram;

        // Overlay and gizmo buffers (lines and points)
        private uint _overlayVao;
        private uint _overlayVbo;
        private uint _overlayProgram;

        private Matrix4x4 _viewMatrix;
        private Matrix4x4 _projectionMatrix;

        // Anatomical mesh and raycasting: GLB (human_body.glb) or procedural fallback (shared cache).
        private TcsMesh _mannequinMesh = GlbMeshLoader.GetSharedMannequinMesh();

        /// <summary>Whether the viewport uses the GLB model (false = procedural fallback).</summary>
        public bool IsUsingGlbModel { get; private set; } = GlbMeshLoader.FindModelPath() != null;

        // Orbit camera state
        public float CameraYaw { get; set; } = 0.2f;
        public float CameraPitch { get; set; } = 0.12f;
        public float CameraDistance { get; set; } = 2.8f;
        public Vector3 CameraTarget { get; set; } = new(0f, 0.0f, 0f);

        // Current haptic impact
        public Vector3 CurrentHitPosition { get; set; } = new(-0.3f, 0.4f, 0.65f);
        public Vector3 CurrentHitNormal { get; set; } = Vector3.UnitZ;
        public float CurrentSpreadRadius { get; set; } = 0.15f;
        public float CurrentEnergy { get; set; } = 1.0f;

        // Active hardware overlay (canonical TCS positions drive H-VBAP; cached projections drive rendering)
        public string ActiveOverlayId { get; set; } = "bhaptics_x40";
        private List<ActuatorDefinition> _activeActuators = HardwareOverlayDefinitions.CreateBhapticsX40();
        private Vector3[] _actuatorVisualPositions = Array.Empty<Vector3>();
        private float[] _actuatorGains = new float[40];

        // Optional secondary overlay for live multi-device routing preview (SmartOffload / SmartCrossover)
        public string? SecondaryOverlayId { get; private set; }
        private List<ActuatorDefinition> _secondaryActuators = new();
        private Vector3[] _secondaryVisualPositions = Array.Empty<Vector3>();
        private float[] _secondaryGains = Array.Empty<float>();

        public MultiDeviceRoutingPolicy RoutingPolicy { get; set; } = MultiDeviceRoutingPolicy.Default;
        public LH_Flags PreviewPacketFlags { get; set; } = LH_Flags.None;
        public float PreviewSharpness { get; set; } = 0.8f;

        private float _torsoHalfW = 0.30f;
        private float _vestBottomY = -0.20f;
        private float _vestTopY = 0.74f;
        private bool _torsoBoundsMeasured;

        /// <summary>
        /// Visual actuator positions projected onto the mannequin mesh surface (used for drawing only).
        /// Canonical <see cref="ActuatorDefinition.PositionTcs"/> coordinates are always preserved for H-VBAP.
        /// </summary>
        public IReadOnlyList<Vector3> ActuatorVisualPositions => _actuatorVisualPositions;
        public IReadOnlyList<Vector3> SecondaryActuatorVisualPositions => _secondaryVisualPositions;
        public IReadOnlyList<float> PrimaryActuatorGains => _actuatorGains;
        public IReadOnlyList<float> SecondaryActuatorGains => _secondaryGains;

        // Orthographic projection (Numpad 5 toggle)
        public bool IsOrthographic { get; set; } = false;
        public event EventHandler? ProjectionChanged;

        // Ballistic vector: entry -> exit on opposite side of body
        public Vector3 BallisticExit { get; private set; } = new(-0.3f, 0.4f, -0.65f);
        public Vector3 BallisticDirection { get; private set; } = new(0f, 0f, -1f);
        public float PenetrationDepth { get; private set; } = 0f;
        public float NormalizedPenetrationDepth => HasBallisticSolution ? Math.Clamp(PenetrationDepth / 0.45f, 0.05f, 1.0f) : 0f;
        public bool HasBallisticSolution { get; private set; } = false;

        // Interaction modes
        public bool ShowBallisticTrajectory { get; set; } = true;
        public bool ShowSpreadRadiusGizmo { get; set; } = true;
        public bool ShowActuatorCrosshairs { get; set; } = true;
        public bool ShowSplineTrajectory { get; set; } = true;

        public List<Vector3> TrajectoryPoints { get; } = new();

        public event EventHandler<string>? ShaderErrorRaised;

        public void SetTrajectory(IEnumerable<Vector3> points)
        {
            TrajectoryPoints.Clear();
            TrajectoryPoints.AddRange(points);
            RequestNextFrameRendering();
        }

        public void EvaluateTrajectoryAtProgress(float progress)
        {
            if (TrajectoryPoints.Count >= 2)
            {
                CurrentHitPosition = CatmullRomSpline.EvaluatePath(TrajectoryPoints, progress);
                RequestNextFrameRendering();
            }
        }

        // Event raised when the mannequin is clicked
        public event EventHandler<Vector3>? HitPositionChanged;

        // Mouse navigation and raycasting state
        private Point _lastPointerPosition;
        private bool _isOrbiting;
        private bool _isDraggingHit;
        private bool _isPanning;

        public HapticTcsViewportControl()
        {
            ClipToBounds = true;
            Focusable = true;
            IsHitTestVisible = true;
            RebuildActuatorVisualPositions();
            UpdateMatrices();
        }

        public void SetOverlay(string overlayId)
        {
            ActiveOverlayId = overlayId;
            _activeActuators = HardwareOverlayDefinitions.CreateById(overlayId);
            _actuatorGains = new float[_activeActuators.Count];
            RebuildActuatorVisualPositions();
            if (!string.IsNullOrWhiteSpace(SecondaryOverlayId) &&
                string.Equals(SecondaryOverlayId, ActiveOverlayId, StringComparison.OrdinalIgnoreCase))
            {
                SecondaryOverlayId = null;
                _secondaryActuators = new List<ActuatorDefinition>();
                _secondaryVisualPositions = Array.Empty<Vector3>();
                _secondaryGains = Array.Empty<float>();
            }
            RequestNextFrameRendering();
        }

        public void SetSecondaryOverlay(string? overlayId)
        {
            if (string.IsNullOrWhiteSpace(overlayId) ||
                string.Equals(overlayId.Trim(), "none", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(overlayId.Trim(), ActiveOverlayId, StringComparison.OrdinalIgnoreCase))
            {
                SecondaryOverlayId = null;
                _secondaryActuators = new List<ActuatorDefinition>();
                _secondaryVisualPositions = Array.Empty<Vector3>();
                _secondaryGains = Array.Empty<float>();
                RequestNextFrameRendering();
                return;
            }

            SecondaryOverlayId = overlayId.Trim();
            _secondaryActuators = HardwareOverlayDefinitions.CreateById(SecondaryOverlayId);
            _secondaryGains = new float[_secondaryActuators.Count];
            var projected = new Vector3[_secondaryActuators.Count];
            for (int i = 0; i < _secondaryActuators.Count; i++)
            {
                projected[i] = ProjectActuatorVisualPosition(_secondaryActuators[i]);
            }
            _secondaryVisualPositions = projected;
            RequestNextFrameRendering();
        }

        public void RecalculateActuatorGains()
        {
            if (_activeActuators.Count == 0)
                return;

            if (_actuatorGains.Length != _activeActuators.Count)
                _actuatorGains = new float[_activeActuators.Count];

            if (_secondaryActuators.Count == 0)
            {
                HVBAPCalculator.CalculateGains(
                    CurrentHitPosition,
                    CurrentSpreadRadius,
                    _activeActuators,
                    _actuatorGains,
                    alpha: 1.0f);
                return;
            }

            if (_secondaryGains.Length != _secondaryActuators.Count)
                _secondaryGains = new float[_secondaryActuators.Count];

            var zone = new LibreHaptics.Common.Coordinates.TcsVector3(
                CurrentHitPosition.X, CurrentHitPosition.Y, CurrentHitPosition.Z).DetermineZoneHint();
            var packet = LH_EventPacket.CreateKinetic(
                CurrentHitPosition,
                Math.Clamp(CurrentEnergy, 0.01f, 2.0f),
                Math.Clamp(PreviewSharpness, 0.0f, 1.0f),
                baseFreqHz: 150.0f,
                decayMs: 60.0f,
                spreadRadius: Math.Clamp(CurrentSpreadRadius, 0.01f, 2.50f),
                bus: LH_BusID.CriticalImpact,
                zone: zone,
                flags: PreviewPacketFlags);

            var primaryCoverage = MultiDevicePreviewRouter.ComputeTopologyCoverage(_activeActuators);
            var secondaryCoverage = MultiDevicePreviewRouter.ComputeTopologyCoverage(_secondaryActuators);
            var context = MultiDevicePreviewRouter.BuildContext(
                new[] { primaryCoverage, secondaryCoverage },
                RoutingPolicy);

            bool explicitEms = (PreviewPacketFlags & LH_Flags.PreferEms) != 0 && (PreviewPacketFlags & LH_Flags.SuppressEms) == 0;
            MultiDevicePreviewRouter.CalculateRoutedGains(
                in packet, explicitEms, _activeActuators, in primaryCoverage, in context, RoutingPolicy, _actuatorGains);
            MultiDevicePreviewRouter.CalculateRoutedGains(
                in packet, explicitEms, _secondaryActuators, in secondaryCoverage, in context, RoutingPolicy, _secondaryGains);
        }

        /// <summary>
        /// Projects an actuator's canonical TCS coordinate onto the mannequin surface strictly for visual rendering.
        /// Torso actuators map linearly into the measured anatomical vest bounds ([vestBottomY..vestTopY], ±halfW)
        /// so lower rows wrap onto the waist instead of aiming into the gap between legs on full-body GLB meshes.
        /// Falls back to <see cref="ActuatorDefinition.PositionTcs"/> when the ray misses.
        /// </summary>
        public Vector3 ProjectActuatorVisualPosition(ActuatorDefinition act)
        {
            const float SurfaceOffset = 0.015f;
            Vector3 p = act.PositionTcs;

            if (act.Zone == LH_ZoneHint.Torso)
            {
                EnsureTorsoBoundsMeasured();
                float ty = Math.Clamp((p.Y + 0.80f) / 1.60f, 0f, 1f);
                float visualY = _vestBottomY + ty * (_vestTopY - _vestBottomY);
                float visualX = Math.Clamp(p.X / 0.75f, -1.1f, 1.1f) * (_torsoHalfW * 0.82f);
                float zSign = act.IsFront ? 1f : -1f;

                var straightRay = new Ray3D(new Vector3(visualX, visualY, zSign * 2.5f), new Vector3(0f, 0f, -zSign));
                var hit = _mannequinMesh.Raycast(in straightRay);
                if (hit.HasHit && hit.Point.Z * zSign > 0f)
                    return hit.Point + hit.Normal * SurfaceOffset;

                var narrowRay = new Ray3D(new Vector3(visualX * 0.70f, visualY, zSign * 2.5f), new Vector3(0f, 0f, -zSign));
                hit = _mannequinMesh.Raycast(in narrowRay);
                if (hit.HasHit && hit.Point.Z * zSign > 0f)
                    return hit.Point + hit.Normal * SurfaceOffset;

                var inwardOrigin = new Vector3(visualX * 1.25f, visualY, zSign * 1.25f);
                var inwardDelta = new Vector3(0f, visualY, 0f) - inwardOrigin;
                if (inwardDelta.LengthSquared() >= 1e-6f)
                {
                    var inwardRay = new Ray3D(inwardOrigin, Vector3.Normalize(inwardDelta));
                    hit = _mannequinMesh.Raycast(in inwardRay);
                    if (hit.HasHit)
                        return hit.Point + hit.Normal * SurfaceOffset;
                }

                return p;
            }

            Vector3 origin;
            Vector3 dir;
            if (act.Zone == LH_ZoneHint.Head)
            {
                Vector3 target = new Vector3(0f, 1.30f, 0f);
                origin = new Vector3(p.X * 1.25f, p.Y, p.Z * 1.25f);
                Vector3 delta = target - origin;
                if (delta.LengthSquared() < 1e-6f)
                    return p;
                dir = Vector3.Normalize(delta);
            }
            else
            {
                float zSign = act.IsFront ? 1f : -1f;
                origin = new Vector3(p.X, p.Y, p.Z + zSign * 0.6f);
                dir = new Vector3(0f, 0f, -zSign);
            }

            var ray = new Ray3D(origin, dir);
            var perpHit = _mannequinMesh.Raycast(in ray);
            return perpHit.HasHit ? perpHit.Point + perpHit.Normal * SurfaceOffset : p;
        }

        private void EnsureTorsoBoundsMeasured()
        {
            if (_torsoBoundsMeasured) return;
            MeasureMannequinTorsoBounds(out _torsoHalfW, out _vestBottomY, out _vestTopY);
            _torsoBoundsMeasured = true;
        }

        private void MeasureMannequinTorsoBounds(out float halfW, out float vestBottomY, out float vestTopY)
        {
            halfW = 0f;
            for (float x = 0.04f; x <= 0.90f; x += 0.04f)
            {
                var probe = _mannequinMesh.RaycastFrontSurface(x, 0.35f);
                if (probe.HasHit && probe.Point.Z > 0f)
                {
                    halfW = x;
                }
                else
                {
                    break;
                }
            }
            if (halfW < 0.08f)
            {
                halfW = 0.30f;
            }

            float lowestSolidY = -0.25f;
            bool foundBottom = false;
            for (float y = 0.20f; y >= -1.00f; y -= 0.05f)
            {
                var hit = _mannequinMesh.RaycastFrontSurface(0f, y);
                if (hit.HasHit && hit.Point.Z > 0f)
                {
                    lowestSolidY = y;
                    foundBottom = true;
                }
                else
                {
                    break;
                }
            }
            vestBottomY = Math.Clamp((foundBottom ? lowestSolidY : -0.25f) + 0.06f, -0.80f, 0.05f);

            float highestChestY = 0.75f;
            bool foundTop = false;
            for (float y = 0.20f; y <= 0.95f; y += 0.05f)
            {
                var midHit = _mannequinMesh.RaycastFrontSurface(0f, y);
                var sideHit = _mannequinMesh.RaycastFrontSurface(halfW * 0.55f, y);
                if (midHit.HasHit && midHit.Point.Z > 0f && sideHit.HasHit && sideHit.Point.Z > 0f)
                {
                    highestChestY = y;
                    foundTop = true;
                }
                else
                {
                    break;
                }
            }
            vestTopY = Math.Clamp((foundTop ? highestChestY : 0.75f) - 0.02f, 0.45f, 0.85f);

            if (vestTopY - vestBottomY < 0.35f)
            {
                vestBottomY = -0.20f;
                vestTopY = 0.74f;
            }
        }

        private void RebuildActuatorVisualPositions()
        {
            var projected = new Vector3[_activeActuators.Count];
            for (int i = 0; i < _activeActuators.Count; i++)
            {
                projected[i] = ProjectActuatorVisualPosition(_activeActuators[i]);
            }
            _actuatorVisualPositions = projected;
        }

        public void UpdateHitPoint(Vector3 pos, float spreadRadius, float energy)
        {
            if (Vector3.DistanceSquared(CurrentHitPosition, pos) > 1e-6f)
            {
                CurrentHitPosition = pos;
                UpdateApproximateHitNormal();
            }
            CurrentSpreadRadius = spreadRadius;
            CurrentEnergy = energy;
            UpdateBallisticSolution();
            RequestNextFrameRendering();
        }

        /// <summary>
        /// Estimates the outward surface normal for a programmatically set point
        /// (e.g., from a trajectory or TCS sliders) so the SpreadRadius ring lies flat against the skin.
        /// </summary>
        public void UpdateApproximateHitNormal()
        {
            var p = CurrentHitPosition;
            float zSign = p.Z >= 0.0f ? 1.0f : -1.0f;
            var approx = new Vector3(p.X * 0.65f, 0.0f, zSign * 0.85f);
            CurrentHitNormal = approx.LengthSquared() > 1e-6f
                ? Vector3.Normalize(approx)
                : Vector3.UnitZ;
        }

        /// <summary>
        /// Computes the real penetration vector: casts a ray inward from the entry point
        /// (opposite the surface normal) and uses the second intersection with the mannequin mesh as the exit point.
        /// </summary>
        public void UpdateBallisticSolution()
        {
            var entry = CurrentHitPosition;
            var inward = -CurrentHitNormal;
            if (inward.LengthSquared() < 1e-9f)
            {
                inward = new Vector3(0f, 0f, -1f);
            }
            inward = Vector3.Normalize(inward);

            // Start just beneath the surface to avoid re-hitting the entry triangle.
            var ray = new Ray3D(entry + inward * 0.01f, inward);
            var exitHit = _mannequinMesh.Raycast(in ray);

            if (exitHit.HasHit)
            {
                BallisticExit = exitHit.Point;
                var delta = BallisticExit - entry;
                float len = delta.Length();
                PenetrationDepth = len;
                BallisticDirection = len > 1e-6f ? delta / len : inward;
                HasBallisticSolution = true;
            }
            else
            {
                HasBallisticSolution = false;
                PenetrationDepth = 0f;
                BallisticDirection = inward;
                // Fallback: mirrored reflection, flagged as unresolved.
                BallisticExit = new Vector3(entry.X, entry.Y, -entry.Z);
            }
        }

        public void SetCameraPreset(string preset)
        {
            switch (preset.ToLowerInvariant())
            {
                case "front":
                    CameraYaw = 0.0f;
                    CameraPitch = 0.0f;
                    break;
                case "back":
                    CameraYaw = MathF.PI;
                    CameraPitch = 0.0f;
                    break;
                case "right":
                    CameraYaw = MathF.PI / 2.0f;
                    CameraPitch = 0.0f;
                    break;
                case "top":
                    CameraYaw = 0.0f;
                    CameraPitch = MathF.PI / 2.0f - 0.02f;
                    break;
                case "toggle_projection":
                    IsOrthographic = !IsOrthographic;
                    ProjectionChanged?.Invoke(this, EventArgs.Empty);
                    break;
                case "reset":
                default:
                    CameraYaw = 0.2f;
                    CameraPitch = 0.12f;
                    CameraDistance = 2.8f;
                    CameraTarget = Vector3.Zero;
                    break;
            }
            UpdateMatrices();
            RequestNextFrameRendering();
        }

        /// <summary>
        /// Pans the camera in the view plane. Dx/Dy are in screen pixels.
        /// </summary>
        public void PanCamera(float deltaXPixels, float deltaYPixels)
        {
            float w = (float)(Bounds.Width > 0 ? Bounds.Width : 800.0f);
            float h = (float)(Bounds.Height > 0 ? Bounds.Height : 600.0f);

            // Camera basis vectors from the view matrix (columns = right/up in world space).
            var right = new Vector3(_viewMatrix.M11, _viewMatrix.M21, _viewMatrix.M31);
            var up = new Vector3(_viewMatrix.M12, _viewMatrix.M22, _viewMatrix.M32);
            if (right.LengthSquared() > 1e-9f) right = Vector3.Normalize(right);
            if (up.LengthSquared() > 1e-9f) up = Vector3.Normalize(up);

            float worldPerPixel = CameraDistance * 0.0016f;
            CameraTarget -= right * deltaXPixels * worldPerPixel;
            CameraTarget += up * deltaYPixels * worldPerPixel;

            UpdateMatrices();
            RequestNextFrameRendering();
        }

        #region Mouse Input, Orbit Camera, and Raycasting

        /// <summary>
        /// Custom Avalonia hit-test for the OpenGL control.
        /// </summary>
        public bool HitTest(Point point) => new Rect(default, Bounds.Size).Contains(point);

        /// <summary>
        /// Renders a transparent rectangle in the Skia/Avalonia pipeline over the entire control,
        /// ensuring the Avalonia compositor routes pointer/mouse events to this region.
        /// </summary>
        public override void Render(DrawingContext context)
        {
            base.Render(context);
            context.FillRectangle(Brushes.Transparent, new Rect(default, Bounds.Size));
        }

        public void HandlePointerPressed(Point pos, PointerPointProperties props, KeyModifiers keyModifiers)
        {
            _lastPointerPosition = pos;

            bool isAltDown = keyModifiers.HasFlag(KeyModifiers.Alt);
            bool isShiftDown = keyModifiers.HasFlag(KeyModifiers.Shift);
            bool isMiddle = props.IsMiddleButtonPressed;
            bool isRight = props.IsRightButtonPressed;
            bool isLeft = props.IsLeftButtonPressed;

            // 0. Pan: Shift + MMB OR Alt + Shift + LMB - checked before orbit and raycast.
            if ((isMiddle && isShiftDown) || (isLeft && isAltDown && isShiftDown))
            {
                _isPanning = true;
                _isOrbiting = false;
                _isDraggingHit = false;
                return;
            }

            // 1. Orbit camera: Middle Mouse Button (MMB), Right Mouse Button (RMB), or Alt + LMB
            if (isMiddle || isRight || (isLeft && isAltDown))
            {
                _isOrbiting = true;
                _isDraggingHit = false;
                _isPanning = false;
            }
            // 2. Set impact point (Raycasting): plain LMB (without Alt)
            else if (isLeft && !isAltDown)
            {
                if (TryRaycastSurface(pos))
                {
                    _isDraggingHit = true;
                    _isOrbiting = false;
                    _isPanning = false;
                }
                else
                {
                    // Clicking empty background beside the mannequin orbits the camera
                    _isOrbiting = true;
                    _isDraggingHit = false;
                    _isPanning = false;
                }
            }
        }

        public void HandlePointerMoved(Point pos, PointerPointProperties props, KeyModifiers keyModifiers)
        {
            var delta = pos - _lastPointerPosition;
            _lastPointerPosition = pos;

            bool isAltDown = keyModifiers.HasFlag(KeyModifiers.Alt);
            bool isMiddle = props.IsMiddleButtonPressed;
            bool isRight = props.IsRightButtonPressed;
            bool isLeft = props.IsLeftButtonPressed;

            // Pan camera while dragging
            if (_isPanning || (isMiddle && keyModifiers.HasFlag(KeyModifiers.Shift)))
            {
                _isPanning = true;
                _isOrbiting = false;
                _isDraggingHit = false;

                PanCamera((float)delta.X, (float)delta.Y);
                return;
            }

            // Orbit camera while dragging (any orbit button or active orbiting state)
            if (_isOrbiting || isMiddle || isRight || (isLeft && isAltDown))
            {
                _isOrbiting = true;
                _isDraggingHit = false;
                _isPanning = false;

                CameraYaw += (float)delta.X * 0.005f;
                CameraPitch = Math.Clamp(CameraPitch + (float)delta.Y * 0.005f, -1.55f, 1.55f);

                UpdateMatrices();
                RequestNextFrameRendering();
            }
            // Continuously drag impact point along the mannequin mesh while LMB is held
            else if (_isDraggingHit || isLeft)
            {
                _isDraggingHit = true;
                _isOrbiting = false;
                _isPanning = false;

                TryRaycastSurface(pos);
                RequestNextFrameRendering();
            }
        }

        public void HandlePointerReleased()
        {
            _isOrbiting = false;
            _isDraggingHit = false;
            _isPanning = false;
        }

        public void HandlePointerWheel(float deltaY)
        {
            CameraDistance = Math.Clamp(CameraDistance - deltaY * 0.25f, 0.8f, 8.0f);
            UpdateMatrices();
            RequestNextFrameRendering();
        }

        protected override void OnPointerEntered(PointerEventArgs e)
        {
            base.OnPointerEntered(e);
            _lastPointerPosition = e.GetPosition(this);
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            e.Pointer.Capture(this);
            var pt = e.GetCurrentPoint(this);
            HandlePointerPressed(pt.Position, pt.Properties, e.KeyModifiers);
            e.Handled = true;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            var pt = e.GetCurrentPoint(this);
            HandlePointerMoved(pt.Position, pt.Properties, e.KeyModifiers);
            e.Handled = true;
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            e.Pointer.Capture(null);
            HandlePointerReleased();
            e.Handled = true;
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            base.OnPointerCaptureLost(e);
            HandlePointerReleased();
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            HandlePointerWheel((float)e.Delta.Y);
            e.Handled = true;
        }

        public bool TryRaycastSurface(Point screenPoint)
        {
            UpdateMatrices();

            float w = (float)(Bounds.Width > 0 ? Bounds.Width : 800.0);
            float h = (float)(Bounds.Height > 0 ? Bounds.Height : 600.0);

            var ray = MeshRaycaster.CreateRayFromScreen(
                (float)screenPoint.X,
                (float)screenPoint.Y,
                w,
                h,
                in _viewMatrix,
                in _projectionMatrix);

            var hit = _mannequinMesh.Raycast(in ray);
            if (hit.HasHit)
            {
                CurrentHitPosition = hit.Point;
                CurrentHitNormal = hit.Normal.LengthSquared() > 1e-9f
                    ? Vector3.Normalize(hit.Normal)
                    : Vector3.UnitZ;
                UpdateBallisticSolution();
                HitPositionChanged?.Invoke(this, hit.Point);
                RequestNextFrameRendering();
                return true;
            }

            return false;
        }

        #endregion

        #region Silk.NET OpenGL Pipeline

        protected override void OnOpenGlInit(GlInterface gl)
        {
            _gl = GL.GetApi(gl.GetProcAddress);

            _gl.Enable(EnableCap.DepthTest);
            _gl.DepthFunc(DepthFunction.Lequal);
            _gl.Enable(EnableCap.Blend);
            _gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);

            InitializeMannequinShaders();
            InitializeOverlayShaders();
            UploadMannequinMesh();
            InitializeOverlayBuffers();
        }

        private void InitializeMannequinShaders()
        {
            if (_gl == null) return;

            const string vsSource = """
            #version 330 core
            layout (location = 0) in vec3 aPos;
            layout (location = 1) in vec3 aNormal;

            uniform mat4 uMVP;
            uniform mat4 uModel;

            out vec3 vFragPos;
            out vec3 vNormal;

            void main()
            {
                gl_Position = uMVP * vec4(aPos, 1.0);
                vFragPos = (uModel * vec4(aPos, 1.0)).xyz;
                vNormal = mat3(uModel) * aNormal;
            }
            """;

            const string fsSource = """
            #version 330 core
            in vec3 vFragPos;
            in vec3 vNormal;

            uniform vec3 uHitPos;
            uniform float uSpreadRadius;
            uniform float uEnergy;
            uniform vec3 uCamPos;

            out vec4 FragColor;

            void main()
            {
                vec3 norm = normalize(vNormal);

                // Three-point Blinn-Phong lighting (front key, back fill, top rim)
                vec3 lightDir1 = normalize(vec3(0.4, 0.8, 0.9));
                vec3 lightDir2 = normalize(vec3(-0.4, -0.2, -0.9));
                vec3 lightDir3 = normalize(vec3(0.0, 1.0, 0.2));

                float diff1 = max(dot(norm, lightDir1), 0.0);
                float diff2 = max(dot(norm, lightDir2), 0.0) * 0.4;
                float diff3 = max(dot(norm, lightDir3), 0.0) * 0.5;

                // Blinn-Phong specular highlight (shininess 32)
                vec3 viewDir = normalize(uCamPos - vFragPos);
                vec3 halfVec1 = normalize(lightDir1 + viewDir);
                float spec1 = pow(max(dot(norm, halfVec1), 0.0), 32.0) * 0.55;
                vec3 halfVec3 = normalize(lightDir3 + viewDir);
                float spec3 = pow(max(dot(norm, halfVec3), 0.0), 32.0) * 0.30;

                vec3 ambient = vec3(0.22, 0.24, 0.28);
                vec3 baseBodyColor = vec3(0.23, 0.25, 0.30); // Light graphite mannequin color

                vec3 litColor = (ambient + diff1 * 1.05 + diff2 * 0.55 + diff3 * 0.60) * baseBodyColor
                    + vec3(spec1 * 0.75 + spec3 * 0.45);

                // Dynamic energy glow on the skin around the impact point
                float dist = length(vFragPos - uHitPos);
                if (dist < uSpreadRadius * 1.5 && uEnergy > 0.01)
                {
                    float factor = max(0.0, 1.0 - (dist / (uSpreadRadius * 1.5))) * uEnergy;
                    vec3 glowColor = mix(vec3(0.0, 0.9, 1.0), vec3(1.0, 0.1, 0.25), factor);
                    litColor += glowColor * factor * 0.65;
                }

                FragColor = vec4(litColor, 0.96);
            }
            """;

            _mannequinProgram = CompileProgram(vsSource, fsSource);
        }

        private void InitializeOverlayShaders()
        {
            if (_gl == null) return;

            const string vsSource = """
            #version 330 core
            layout (location = 0) in vec3 aPos;
            layout (location = 1) in vec4 aColor;

            uniform mat4 uMVP;
            out vec4 vColor;

            void main()
            {
                gl_Position = uMVP * vec4(aPos, 1.0);
                vColor = aColor;
            }
            """;

            const string fsSource = """
            #version 330 core
            in vec4 vColor;
            out vec4 FragColor;

            void main()
            {
                FragColor = vColor;
            }
            """;

            _overlayProgram = CompileProgram(vsSource, fsSource);
        }

        private uint CompileProgram(string vsSource, string fsSource)
        {
            if (_gl == null) return 0;

            uint vs = _gl.CreateShader(ShaderType.VertexShader);
            _gl.ShaderSource(vs, vsSource);
            _gl.CompileShader(vs);
            // Silk.NET 2.23: GetShaderiv is unavailable - check status via InfoLog.
            // Empty/None indicates success; any non-empty log is reported as an error.
            string vsLog = _gl.GetShaderInfoLog(vs) ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(vsLog))
            {
                ShaderErrorRaised?.Invoke(this, $"Vertex: {vsLog}");
                System.Diagnostics.Debug.WriteLine($"[Viewport] Vertex shader error: {vsLog}");
            }

            uint fs = _gl.CreateShader(ShaderType.FragmentShader);
            _gl.ShaderSource(fs, fsSource);
            _gl.CompileShader(fs);
            string fsLog = _gl.GetShaderInfoLog(fs) ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(fsLog))
            {
                ShaderErrorRaised?.Invoke(this, $"Fragment: {fsLog}");
                System.Diagnostics.Debug.WriteLine($"[Viewport] Fragment shader error: {fsLog}");
            }

            uint program = _gl.CreateProgram();
            _gl.AttachShader(program, vs);
            _gl.AttachShader(program, fs);
            _gl.LinkProgram(program);
            string linkLog = _gl.GetProgramInfoLog(program) ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(linkLog))
            {
                ShaderErrorRaised?.Invoke(this, $"Link: {linkLog}");
                System.Diagnostics.Debug.WriteLine($"[Viewport] Program link error: {linkLog}");
            }

            _gl.DeleteShader(vs);
            _gl.DeleteShader(fs);

            return program;
        }

        private void UploadMannequinMesh()
        {
            if (_gl == null) return;

            float[] verticesWithNormals = new float[_mannequinMesh.Vertices.Length * 6];
            for (int i = 0; i < _mannequinMesh.Vertices.Length; i++)
            {
                var v = _mannequinMesh.Vertices[i];
                var n = _mannequinMesh.Normals[i];

                int p = i * 6;
                verticesWithNormals[p + 0] = v.X;
                verticesWithNormals[p + 1] = v.Y;
                verticesWithNormals[p + 2] = v.Z;
                verticesWithNormals[p + 3] = n.X;
                verticesWithNormals[p + 4] = n.Y;
                verticesWithNormals[p + 5] = n.Z;
            }

            _mannequinIndexCount = _mannequinMesh.Indices.Length;

            _mannequinVao = _gl.GenVertexArray();
            _mannequinVbo = _gl.GenBuffer();
            _mannequinEbo = _gl.GenBuffer();

            _gl.BindVertexArray(_mannequinVao);

            unsafe
            {
                fixed (float* vPtr = verticesWithNormals)
                {
                    _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _mannequinVbo);
                    _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(verticesWithNormals.Length * sizeof(float)), vPtr, BufferUsageARB.StaticDraw);
                }

                fixed (int* iPtr = _mannequinMesh.Indices)
                {
                    _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, _mannequinEbo);
                    _gl.BufferData(BufferTargetARB.ElementArrayBuffer, (nuint)(_mannequinMesh.Indices.Length * sizeof(int)), iPtr, BufferUsageARB.StaticDraw);
                }

                _gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 6 * sizeof(float), (void*)0);
                _gl.EnableVertexAttribArray(0);

                _gl.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, 6 * sizeof(float), (void*)(3 * sizeof(float)));
                _gl.EnableVertexAttribArray(1);
            }

            _gl.BindVertexArray(0);
        }

        private void InitializeOverlayBuffers()
        {
            if (_gl == null) return;
            _overlayVao = _gl.GenVertexArray();
            _overlayVbo = _gl.GenBuffer();
        }

        protected override void OnOpenGlRender(GlInterface gl, int fb)
        {
            if (_gl == null) return;

            _gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)fb);
            _gl.Viewport(0, 0, (uint)Math.Max(Bounds.Width, 1), (uint)Math.Max(Bounds.Height, 1));

            _gl.ClearColor(0.08f, 0.09f, 0.11f, 1.0f);
            _gl.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);

            UpdateMatrices();

            RecalculateActuatorGains();

            RenderMannequinSolid();
            RenderOverlaysAndGizmos();
        }

        private void UpdateMatrices()
        {
            float w = (float)(Bounds.Width > 0 ? Bounds.Width : 800.0);
            float h = (float)(Bounds.Height > 0 ? Bounds.Height : 600.0);
            float aspect = w / h;

            if (IsOrthographic)
            {
                float orthoHeight = CameraDistance * 1.2f;
                float orthoWidth = orthoHeight * aspect;
                _projectionMatrix = Matrix4x4.CreateOrthographic(orthoWidth, orthoHeight, 0.1f, 100.0f);
            }
            else
            {
                _projectionMatrix = Matrix4x4.CreatePerspectiveFieldOfView(
                    (float)(Math.PI / 4.0), aspect, 0.1f, 100.0f);
            }

            var cameraPos = new Vector3(
                (float)(CameraDistance * Math.Sin(CameraYaw) * Math.Cos(CameraPitch)),
                (float)(CameraDistance * Math.Sin(CameraPitch)),
                (float)(CameraDistance * Math.Cos(CameraYaw) * Math.Cos(CameraPitch))
            ) + CameraTarget;

            _viewMatrix = Matrix4x4.CreateLookAt(cameraPos, CameraTarget, Vector3.UnitY);
        }

        /// <summary>Current camera position in world space (used for shader specular).</summary>
        public Vector3 GetCameraPosition()
        {
            return new Vector3(
                (float)(CameraDistance * Math.Sin(CameraYaw) * Math.Cos(CameraPitch)),
                (float)(CameraDistance * Math.Sin(CameraPitch)),
                (float)(CameraDistance * Math.Cos(CameraYaw) * Math.Cos(CameraPitch))
            ) + CameraTarget;
        }

        private void RenderMannequinSolid()
        {
            if (_gl == null || _mannequinProgram == 0 || _mannequinVao == 0) return;

            var model = Matrix4x4.Identity;
            var mvp = model * _viewMatrix * _projectionMatrix;

            _gl.UseProgram(_mannequinProgram);

            SetMatrix4x4(_gl.GetUniformLocation(_mannequinProgram, "uMVP"), mvp);
            SetMatrix4x4(_gl.GetUniformLocation(_mannequinProgram, "uModel"), model);

            int hitLoc = _gl.GetUniformLocation(_mannequinProgram, "uHitPos");
            if (hitLoc >= 0) _gl.Uniform3(hitLoc, CurrentHitPosition.X, CurrentHitPosition.Y, CurrentHitPosition.Z);

            int spreadLoc = _gl.GetUniformLocation(_mannequinProgram, "uSpreadRadius");
            if (spreadLoc >= 0) _gl.Uniform1(spreadLoc, CurrentSpreadRadius);

            int energyLoc = _gl.GetUniformLocation(_mannequinProgram, "uEnergy");
            if (energyLoc >= 0) _gl.Uniform1(energyLoc, CurrentEnergy);

            int camLoc = _gl.GetUniformLocation(_mannequinProgram, "uCamPos");
            if (camLoc >= 0)
            {
                var cp = GetCameraPosition();
                _gl.Uniform3(camLoc, cp.X, cp.Y, cp.Z);
            }

            _gl.BindVertexArray(_mannequinVao);
            unsafe
            {
                _gl.DrawElements(PrimitiveType.Triangles, (uint)_mannequinIndexCount, DrawElementsType.UnsignedInt, (void*)0);
            }
            _gl.BindVertexArray(0);
        }

        private void RenderOverlaysAndGizmos()
        {
            if (_gl == null || _overlayProgram == 0 || _overlayVao == 0) return;

            var mvp = _viewMatrix * _projectionMatrix;
            _gl.UseProgram(_overlayProgram);
            SetMatrix4x4(_gl.GetUniformLocation(_overlayProgram, "uMVP"), mvp);

            var lines = new List<float>();

            BuildTorsoReferenceFrame(lines);

            if (ShowActuatorCrosshairs)
            {
                BuildActuatorOverlayGeometry(lines);
            }

            if (ShowSpreadRadiusGizmo)
            {
                BuildSpreadRadiusRing(lines, CurrentHitPosition, CurrentSpreadRadius);
            }

            if (ShowBallisticTrajectory)
            {
                BuildBallisticTrajectoryLine(lines);
            }

            if (ShowSplineTrajectory && TrajectoryPoints.Count >= 2)
            {
                BuildSplineTrajectory(lines, TrajectoryPoints);
            }

            BuildHitIndicator(lines);

            if (lines.Count > 0)
            {
                float[] vertArray = lines.ToArray();
                _gl.BindVertexArray(_overlayVao);
                _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _overlayVbo);

                unsafe
                {
                    fixed (float* ptr = vertArray)
                    {
                        _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(vertArray.Length * sizeof(float)), ptr, BufferUsageARB.DynamicDraw);
                    }

                    _gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 7 * sizeof(float), (void*)0);
                    _gl.EnableVertexAttribArray(0);

                    _gl.VertexAttribPointer(1, 4, VertexAttribPointerType.Float, false, 7 * sizeof(float), (void*)(3 * sizeof(float)));
                    _gl.EnableVertexAttribArray(1);
                }

                _gl.DrawArrays(PrimitiveType.Lines, 0, (uint)(vertArray.Length / 7));
                _gl.BindVertexArray(0);
            }
        }

        private static void AddLine(List<float> v, Vector3 p1, Vector3 p2, Vector4 c)
        {
            v.Add(p1.X); v.Add(p1.Y); v.Add(p1.Z);
            v.Add(c.X); v.Add(c.Y); v.Add(c.Z); v.Add(c.W);

            v.Add(p2.X); v.Add(p2.Y); v.Add(p2.Z);
            v.Add(c.X); v.Add(c.Y); v.Add(c.Z); v.Add(c.W);
        }

        private static void BuildTorsoReferenceFrame(List<float> v)
        {
            var cSpine = new Vector4(0.0f, 0.85f, 1.0f, 0.70f);
            AddLine(v, new Vector3(0f, 1.6f, 0f), new Vector3(0f, -1.8f, 0f), cSpine);
        }

        private void BuildActuatorOverlayGeometry(List<float> v)
        {
            AppendActuatorSetGeometry(v, _activeActuators, _actuatorGains, _actuatorVisualPositions, isSecondary: false);
            if (_secondaryActuators.Count > 0)
            {
                AppendActuatorSetGeometry(v, _secondaryActuators, _secondaryGains, _secondaryVisualPositions, isSecondary: true);
            }
        }

        private void AppendActuatorSetGeometry(
            List<float> v,
            IReadOnlyList<ActuatorDefinition> actuators,
            float[] gains,
            Vector3[] visualPositions,
            bool isSecondary)
        {
            const float InactiveAlpha = 0.12f;

            for (int i = 0; i < actuators.Count; i++)
            {
                var act = actuators[i];
                float gain = i < gains.Length ? gains[i] : 0.0f;
                float liveGain = Math.Clamp(gain * CurrentEnergy, 0.0f, 1.5f);
                var color = HVBAPCalculator.GetHeatmapColor(liveGain);

                if (liveGain < 0.05f)
                {
                    color.W = Math.Min(color.W, InactiveAlpha);
                    if (isSecondary)
                    {
                        color = new Vector4(0.15f, 0.85f, 0.85f, InactiveAlpha);
                    }
                }
                else if (liveGain > 0.35f)
                {
                    color.W = Math.Clamp(color.W + 0.15f, 0.0f, 1.0f);
                }

                float crossSize = 0.022f + Math.Clamp(liveGain, 0.0f, 1.0f) * 0.055f;
                var pos = i < visualPositions.Length ? visualPositions[i] : act.PositionTcs;

                if (act.IsEms)
                {
                    float s = crossSize * 1.1f;
                    var emsColor = new Vector4(
                        Math.Clamp(color.X * 0.7f + 0.35f, 0f, 1f),
                        Math.Clamp(color.Y * 0.5f, 0f, 1f),
                        1.0f, color.W);
                    AddLine(v, pos - new Vector3(s, s * 0.6f, 0), pos + new Vector3(s, -s * 0.6f, 0), emsColor);
                    AddLine(v, pos - new Vector3(-s, s * 0.6f, 0), pos + new Vector3(-s, -s * 0.6f, 0), emsColor);
                    AddLine(v, pos - new Vector3(0, 0, s * 0.5f), pos + new Vector3(0, 0, s * 0.5f), emsColor);
                }
                else if (isSecondary)
                {
                    // Secondary routed device uses rotated diamond crosshairs so both overlays stay visually distinct.
                    float s = crossSize * 0.9f;
                    AddLine(v, pos + new Vector3(0, s, 0), pos + new Vector3(s, 0, 0), color);
                    AddLine(v, pos + new Vector3(s, 0, 0), pos + new Vector3(0, -s, 0), color);
                    AddLine(v, pos + new Vector3(0, -s, 0), pos + new Vector3(-s, 0, 0), color);
                    AddLine(v, pos + new Vector3(-s, 0, 0), pos + new Vector3(0, s, 0), color);
                }
                else
                {
                    AddLine(v, pos - new Vector3(crossSize, 0, 0), pos + new Vector3(crossSize, 0, 0), color);
                    AddLine(v, pos - new Vector3(0, crossSize, 0), pos + new Vector3(0, crossSize, 0), color);
                    AddLine(v, pos - new Vector3(0, 0, crossSize * 0.5f), pos + new Vector3(0, 0, crossSize * 0.5f), color);
                }
            }
        }

        /// <summary>
        /// Builds an orthonormal tangent-plane basis from the surface normal (Gram-Schmidt).
        /// </summary>
        public static void BuildTangentBasis(Vector3 normal, out Vector3 tangent, out Vector3 bitangent)
        {
            if (normal.LengthSquared() < 1e-9f)
            {
                normal = Vector3.UnitZ;
            }
            normal = Vector3.Normalize(normal);

            Vector3 helper = Math.Abs(normal.Z) < 0.9f ? Vector3.UnitZ : Vector3.UnitY;
            tangent = Vector3.Normalize(Vector3.Cross(helper, normal));
            bitangent = Vector3.Normalize(Vector3.Cross(normal, tangent));
        }

        private void BuildSpreadRadiusRing(List<float> v, Vector3 center, float radius)
        {
            BuildSpreadRadiusRing(v, center, CurrentHitNormal, radius);
        }

        private static void BuildSpreadRadiusRing(List<float> v, Vector3 center, Vector3 normal, float radius)
        {
            const int segs = 24;
            var ringColor = new Vector4(0.0f, 0.90f, 1.0f, 0.75f);

            BuildTangentBasis(normal, out var tangent, out var bitangent);
            // Offset along the normal so the ring does not clip beneath the surface.
            var offsetCenter = center + Vector3.Normalize(normal.LengthSquared() > 1e-9f ? normal : Vector3.UnitZ) * 0.02f;

            for (int i = 0; i < segs; i++)
            {
                float a1 = (float)(i * 2.0 * Math.PI / segs);
                float a2 = (float)((i + 1) * 2.0 * Math.PI / segs);

                var p1 = offsetCenter + (tangent * MathF.Cos(a1) + bitangent * MathF.Sin(a1)) * radius;
                var p2 = offsetCenter + (tangent * MathF.Cos(a2) + bitangent * MathF.Sin(a2)) * radius;

                AddLine(v, p1, p2, ringColor);
            }
        }

        private void BuildBallisticTrajectoryLine(List<float> v)
        {
            if (!HasBallisticSolution)
            {
                UpdateBallisticSolution();
            }

            var entry = CurrentHitPosition;
            var exit = HasBallisticSolution
                ? BallisticExit
                : new Vector3(entry.X, entry.Y, -entry.Z);

            var trajColor = new Vector4(1.0f, 0.85f, 0.0f, 0.80f);
            AddLine(v, entry, exit, trajColor);

            float s = 0.04f;
            var exitColor = new Vector4(1.0f, 0.2f, 0.1f, 0.9f);
            AddLine(v, exit - new Vector3(s, 0, 0), exit + new Vector3(s, 0, 0), exitColor);
            AddLine(v, exit - new Vector3(0, s, 0), exit + new Vector3(0, s, 0), exitColor);
        }

        private static void BuildSplineTrajectory(List<float> lines, IReadOnlyList<Vector3> points)
        {
            const int segments = 64;
            var startColor = new Vector4(0.0f, 0.9f, 1.0f, 0.9f);
            var endColor = new Vector4(1.0f, 0.1f, 0.6f, 0.9f);

            Vector3 prev = CatmullRomSpline.EvaluatePath(points, 0.0f);

            for (int i = 1; i <= segments; i++)
            {
                float t = (float)i / segments;
                var curr = CatmullRomSpline.EvaluatePath(points, t);
                var col = Vector4.Lerp(startColor, endColor, t);
                AddLine(lines, prev, curr, col);
                prev = curr;
            }

            float s = 0.035f;
            for (int i = 0; i < points.Count; i++)
            {
                var p = points[i];
                var nodeColor = new Vector4(1.0f, 0.85f, 0.0f, 1.0f);
                AddLine(lines, p - new Vector3(s, 0, 0), p + new Vector3(s, 0, 0), nodeColor);
                AddLine(lines, p - new Vector3(0, s, 0), p + new Vector3(0, s, 0), nodeColor);
                AddLine(lines, p - new Vector3(0, 0, s), p + new Vector3(0, 0, s), nodeColor);
            }
        }

        private void BuildHitIndicator(List<float> v)
        {
            var hitColor = new Vector4(1.0f, 0.1f, 0.25f, 1.0f);
            float s = 0.06f;
            var p = CurrentHitPosition;

            AddLine(v, p - new Vector3(s, 0, 0), p + new Vector3(s, 0, 0), hitColor);
            AddLine(v, p - new Vector3(0, s, 0), p + new Vector3(0, s, 0), hitColor);
            AddLine(v, p - new Vector3(0, 0, s), p + new Vector3(0, 0, s), hitColor);
        }

        private unsafe void SetMatrix4x4(int location, Matrix4x4 m)
        {
            if (_gl == null || location < 0) return;
            float* ptr = (float*)&m;
            _gl.UniformMatrix4(location, 1, false, ptr);
        }

        protected override void OnOpenGlDeinit(GlInterface gl)
        {
            if (_gl == null) return;

            _gl.DeleteVertexArray(_mannequinVao);
            _gl.DeleteBuffer(_mannequinVbo);
            _gl.DeleteBuffer(_mannequinEbo);
            if (_mannequinProgram != 0) _gl.DeleteProgram(_mannequinProgram);

            _gl.DeleteVertexArray(_overlayVao);
            _gl.DeleteBuffer(_overlayVbo);
            if (_overlayProgram != 0) _gl.DeleteProgram(_overlayProgram);
        }

        #endregion
    }
}
