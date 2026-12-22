// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Linq;
using System.Numerics;
using Avalonia;
using LibreHaptics.Creator.App.Rendering;
using LibreHaptics.Creator.App.Rendering.Overlays;
using LibreHaptics.Creator.App.ViewModels;
using LibreHaptics.Creator.Core.Geometry;
using Xunit;

namespace LibreHaptics.Tests
{
    public sealed class ViewportInteractionTests
    {
        [Fact]
        public void ViewportViewModel_SetHitFrom3D_UpdatesCoordinatesAndZone()
        {
            var vm = new ViewportViewModel();

            // Chest (Torso)
            vm.SetHitFrom3D(new Vector3(0.0f, 0.4f, 0.5f));
            Assert.Equal(0.0f, vm.HitX);
            Assert.Equal(0.4f, vm.HitY);
            Assert.Equal(0.5f, vm.HitZ);
            Assert.Equal("Torso", vm.ActiveZoneName);

            // Head
            vm.SetHitFrom3D(new Vector3(0.0f, 1.3f, 0.1f));
            Assert.Equal(1.3f, vm.HitY);
            Assert.Equal("Head", vm.ActiveZoneName);

            // Right hand
            vm.SetHitFrom3D(new Vector3(1.85f, 0.0f, 0.0f));
            Assert.Equal(1.85f, vm.HitX);
            Assert.Equal("HandRight", vm.ActiveZoneName);

            // Left hand
            vm.SetHitFrom3D(new Vector3(-1.85f, 0.0f, 0.0f));
            Assert.Equal(-1.85f, vm.HitX);
            Assert.Equal("HandLeft", vm.ActiveZoneName);

            // Feet
            vm.SetHitFrom3D(new Vector3(0.0f, -1.5f, 0.0f));
            Assert.Equal(-1.5f, vm.HitY);
            Assert.Equal("Feet", vm.ActiveZoneName);
        }

        [Fact]
        public void ViewportViewModel_TrajectoryMode_AddsKeyframesWithoutFlooding()
        {
            var vm = new ViewportViewModel { IsTrajectoryMode = true };
            Assert.Empty(vm.TrajectoryPoints);

            // First click adds the start point
            vm.SetHitFrom3D(new Vector3(0.0f, 0.4f, 0.5f));
            Assert.Single(vm.TrajectoryPoints);

            // Tiny drag (< 0.15) should not add a point
            vm.SetHitFrom3D(new Vector3(0.01f, 0.41f, 0.5f));
            Assert.Single(vm.TrajectoryPoints);

            // Larger drag (>= 0.15) adds another waypoint
            vm.SetHitFrom3D(new Vector3(0.25f, 0.4f, 0.5f));
            Assert.Equal(2, vm.TrajectoryPoints.Count);
        }

        [Fact]
        public void ViewportControl_CameraPresets_ApplyCorrectAngles()
        {
            var control = new HapticTcsViewportControl();

            control.SetCameraPreset("front");
            Assert.Equal(0.0f, control.CameraYaw);
            Assert.Equal(0.0f, control.CameraPitch);

            control.SetCameraPreset("back");
            Assert.Equal(MathF.PI, control.CameraYaw, 3);
            Assert.Equal(0.0f, control.CameraPitch);

            control.SetCameraPreset("right");
            Assert.Equal(MathF.PI / 2.0f, control.CameraYaw, 3);
            Assert.Equal(0.0f, control.CameraPitch);

            control.SetCameraPreset("top");
            Assert.Equal(0.0f, control.CameraYaw);
            Assert.InRange(control.CameraPitch, 1.5f, 1.6f);

            control.SetCameraPreset("reset");
            Assert.Equal(0.2f, control.CameraYaw);
            Assert.Equal(0.12f, control.CameraPitch);
            Assert.Equal(2.8f, control.CameraDistance);
        }

        [Fact]
        public void ViewportControl_TryRaycastSurface_HitsMannequinAndFiresEvent()
        {
            var control = new HapticTcsViewportControl();
            control.SetCameraPreset("front"); // Camera looks straight at the front of the torso

            Vector3? reportedHit = null;
            control.HitPositionChanged += (s, pos) => reportedHit = pos;

            // Scan a grid of points around center: the procedural torso is solid,
            // while the GLB model has concavities (navel) - take the first front hit.
            // At 800x600 the center (400,300) targets the mannequin torso.
            // For the GLB model the center is a gap (navel), so also scan the chest sides.
            bool hit = false;
            foreach (var probe in new[]
            {
                new Point(400, 300), new Point(430, 300), new Point(370, 300),
                new Point(460, 300), new Point(340, 300), new Point(430, 280),
                new Point(370, 280), new Point(460, 350), new Point(340, 350),
                new Point(400, 250), new Point(400, 350), new Point(450, 320),
                new Point(350, 320),
            })
            {
                reportedHit = null;
                if (control.TryRaycastSurface(probe) && reportedHit is { Z: > 0.05f })
                {
                    hit = true;
                    break;
                }
            }

            Assert.True(hit);
            Assert.NotNull(reportedHit);
            Assert.True(reportedHit.Value.Z > 0.05f, "Front torso hit must have Z > 0.05.");
            Assert.InRange(reportedHit.Value.X, -0.6f, 0.6f);
            Assert.Equal(reportedHit.Value, control.CurrentHitPosition);
        }

        [Fact]
        public void ViewportControl_TryRaycastSurface_MissesOnEmptySpace()
        {
            var control = new HapticTcsViewportControl();
            control.SetCameraPreset("front");

            // Screen corner (10, 10) - empty background far outside the mannequin
            bool hit = control.TryRaycastSurface(new Point(10, 10));

            Assert.False(hit);
        }

        [Fact]
        public void ViewportViewModel_SyncToControl_TransfersAllParameters()
        {
            var vm = new ViewportViewModel
            {
                SelectedOverlayId = "bhaptics_x16",
                HitX = 0.2f,
                HitY = 0.5f,
                HitZ = 0.6f,
                SpreadRadius = 0.25f,
                CurrentEnergy = 0.8f,
                ShowBallisticTrajectory = false,
                ShowSpreadRadiusGizmo = false,
                ShowSplineTrajectory = false,
                ShowActuatorCrosshairs = false
            };

            var control = new HapticTcsViewportControl();
            vm.SyncToControl(control);

            Assert.Equal("bhaptics_x16", control.ActiveOverlayId);
            Assert.Equal(new Vector3(0.2f, 0.5f, 0.6f), control.CurrentHitPosition);
            Assert.Equal(0.25f, control.CurrentSpreadRadius);
            Assert.Equal(0.8f, control.CurrentEnergy);
            Assert.False(control.ShowBallisticTrajectory);
            Assert.False(control.ShowSpreadRadiusGizmo);
            Assert.False(control.ShowSplineTrajectory);
            Assert.False(control.ShowActuatorCrosshairs);
        }
        [Fact]
        public void ViewportControl_ImplementsICustomHitTest_InsideBoundsReturnsTrue()
        {
            var control = new HapticTcsViewportControl
            {
                Width = 800,
                Height = 600
            };
            control.Measure(new Size(800, 600));
            control.Arrange(new Rect(0, 0, 800, 600));

            var customHitTest = control as Avalonia.Rendering.ICustomHitTest;
            Assert.NotNull(customHitTest);
            Assert.True(customHitTest.HitTest(new Point(400, 300)));
            Assert.True(customHitTest.HitTest(new Point(10, 10)));
            Assert.False(customHitTest.HitTest(new Point(900, 700)));
        }

        [Fact]
        public void ViewportControl_HandlePointerWheel_ZoomsCameraDistance()
        {
            var control = new HapticTcsViewportControl();
            float initialDistance = control.CameraDistance;

            // Wheel up (zoom in)
            control.HandlePointerWheel(1.0f);
            Assert.True(control.CameraDistance < initialDistance);

            // Wheel down (zoom out)
            control.HandlePointerWheel(-2.0f);
            Assert.True(control.CameraDistance > initialDistance);
        }

        [Fact]
        public void PlayheadTransport_LoopEndMs_MatchesTotalDurationByDefault()
        {
            var transport = new LibreHaptics.Creator.Core.Transport.PlayheadTransport();
            Assert.Equal(2000.0f, transport.TotalDurationMs);
            Assert.Equal(2000.0f, transport.LoopEndMs);

            // Changing total duration updates LoopEndMs
            transport.TotalDurationMs = 3500.0f;
            Assert.Equal(3500.0f, transport.LoopEndMs);
        }

        [Fact]
        public void ViewportViewModel_CreateDemoCut_FiresDemoCutRequestedAndPoints()
        {
            var vm = new ViewportViewModel();
            bool fired = false;
            vm.DemoCutRequested += (s, e) => fired = true;

            vm.CreateDemoCutTrajectory();

            Assert.True(fired);
            Assert.Equal(4, vm.TrajectoryPoints.Count);
            Assert.True(vm.ShowSplineTrajectory);
        }

        [Fact]
        public void MainWindowViewModel_DemoCut_DoesNotResetAt1000Ms()
        {
            var mainVm = new MainWindowViewModel();
            mainVm.ViewportVM.CreateDemoCutTrajectory();

            // Demo cut: realistic ~180 ms clip on a 1000 ms timeline (DAW context).
            Assert.Equal(1000.0f, mainVm.TimelineVM.TotalDurationMs);
            Assert.Equal(1000.0f, mainVm.TimelineVM.LoopEndMs);
            Assert.Contains(mainVm.TimelineVM.Layers, l => l.Id == "demo_sword_cut");

            var demoLayer = mainVm.TimelineVM.Layers.First(l => l.Id == "demo_sword_cut");
            Assert.Equal(1.0f, demoLayer.Envelope.AttackMs);
            Assert.Equal(0.0f, demoLayer.Envelope.SustainLevel);
            Assert.Equal(0.0f, demoLayer.Envelope.ReleaseMs);
            Assert.Equal("exponential_decay", demoLayer.Envelope.CurveType);
            Assert.InRange(demoLayer.Envelope.DecayMs, 160.0f, 200.0f);

            // Simulate scrubbing at 600 ms (mid-project time)
            mainVm.TimelineVM.CurrentTimeMs = 600.0f;
            Assert.True(mainVm.TimelineVM.CurrentTimeMs > 0.0f);
            Assert.False(mainVm.TimelineVM.IsPlaying && mainVm.TimelineVM.CurrentTimeMs == 0.0f);
        }

        [Fact]
        public void HapticTimelineControl_Measure_WithInfiniteConstraint_ReturnsFiniteSize()
        {
            var control = new HapticTimelineControl();
            control.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Assert.True(double.IsFinite(control.DesiredSize.Width));
            Assert.True(double.IsFinite(control.DesiredSize.Height));
            Assert.True(control.DesiredSize.Width > 0);
            Assert.True(control.DesiredSize.Height > 0);
        }

        [Fact]
        public void DemoCutWaypoints_SnapToFrontChestSurface_OnMannequinMesh()
        {
            var mesh = GlbMeshLoader.GetSharedMannequinMesh();
            var waypoints = mesh.BuildDemoChestCutWaypoints();

            Assert.Equal(4, waypoints.Length);
            // Diagonal sweep across the front chest: X increases, Y decreases, each point sits near the front skin (Z > 0)
            for (int i = 0; i < waypoints.Length; i++)
            {
                Assert.True(waypoints[i].Z > 0.05f, $"Point {i} should lie on the front chest (Z > 0).");
                var frontHit = mesh.RaycastFrontSurface(waypoints[i].X, waypoints[i].Y);
                Assert.True(frontHit.HasHit, $"Point {i} ({waypoints[i]}) should lie on the mannequin surface, not in mid-air.");
                Assert.True(Vector3.Distance(waypoints[i], frontHit.Point) < 0.05f,
                    $"Point {i} should hug the mannequin surface (distance < 0.05).");

                if (i > 0)
                {
                    Assert.True(waypoints[i].X > waypoints[i - 1].X);
                    Assert.True(waypoints[i].Y < waypoints[i - 1].Y);
                }
            }
        }

        [Fact]
        public void SimpleMode_MotorGrid_PopulatesOverlayAndAddsUndoableLayerToTimeline()
        {
            var mainVm = new MainWindowViewModel();
            var vp = mainVm.ViewportVM;

            // Switch to Simple Mode (2D grid)
            vp.SwitchToSimpleMode();
            Assert.True(vp.IsSimpleGridMode);
            Assert.False(vp.Is3DMode);

            // Default bHaptics X40: 20 front + 20 back (4 columns)
            Assert.Equal(20, vp.FrontMotorGrid.Count);
            Assert.Equal(20, vp.BackMotorGrid.Count);
            Assert.Equal(4, vp.FrontGridColumns);
            Assert.True(vp.HasBackMotors);

            // Select 2 front motors and add them to the timeline at 250 ms
            vp.FrontMotorGrid[0].IsSelected = true;
            vp.FrontMotorGrid[1].IsSelected = true;
            Assert.Equal(2, vp.SelectedSimpleMotorCount);

            vp.SimpleIntensity = 0.9f;
            vp.SimpleDurationMs = 240.0f;
            mainVm.TimelineVM.CurrentTimeMs = 250.0f;
            int beforeCount = mainVm.TimelineVM.Layers.Count;

            vp.AddSimpleMotorsToTimeline();

            Assert.Equal(beforeCount + 1, mainVm.TimelineVM.Layers.Count);
            var added = mainVm.TimelineVM.SelectedLayer;
            Assert.NotNull(added);
            Assert.Equal("bhaptics_x40_1", added!.Id);
            Assert.Equal("vibro", added.Modality);
            Assert.Equal(250.0f, added.TimeOffsetMs);

            // Undo/Redo support for a layer added from Simple Mode
            Assert.True(mainVm.CanUndo);
            mainVm.Undo();
            Assert.Equal(beforeCount, mainVm.TimelineVM.Layers.Count);

            // Switch overlay to Tactal - separate Head panel (6 head motors, no torso)
            vp.SelectedOverlayId = "bhaptics_tactal";
            Assert.Empty(vp.FrontMotorGrid);
            Assert.Empty(vp.BackMotorGrid);
            Assert.Equal(6, vp.HeadMotorGrid.Count);
            Assert.False(vp.HasFrontMotors);
            Assert.False(vp.HasBackMotors);
            Assert.True(vp.HasHeadMotors);
            Assert.Equal("Head", vp.ActiveZoneName);
        }

        [Fact]
        public void SimpleMode_SeparateBodyPartFields_HeadArmsLegs_AndTrueGearBicepsEms()
        {
            var vp = new ViewportViewModel();
            vp.SwitchToSimpleMode();

            // TrueGear Vest: 20 front torso + 20 back torso + 2 bicep EMS (separate L/R Arms panel)
            vp.SelectedOverlayId = "truegear_vest";
            Assert.Equal(20, vp.FrontMotorGrid.Count);
            Assert.Equal(20, vp.BackMotorGrid.Count);
            Assert.Equal(2, vp.ArmsMotorGrid.Count);
            Assert.Single(vp.LeftArmMotorGrid);
            Assert.Single(vp.RightArmMotorGrid);
            Assert.All(vp.ArmsMotorGrid, m => Assert.True(m.IsEms));
            Assert.True(vp.HasFrontMotors && vp.HasBackMotors && vp.HasArmsMotors);
            Assert.False(vp.HasHeadMotors);
            Assert.False(vp.HasLegsMotors);

            // OWO Skin: 4 front + 4 back + 2 arm EMS
            vp.SelectedOverlayId = "owo_skin";
            Assert.Equal(4, vp.FrontMotorGrid.Count);
            Assert.Equal(4, vp.BackMotorGrid.Count);
            Assert.Equal(2, vp.ArmsMotorGrid.Count);
            Assert.Single(vp.LeftArmMotorGrid);
            Assert.Single(vp.RightArmMotorGrid);

            // Tactosy Arms: Arms panel only (6 left + 6 right)
            vp.SelectedOverlayId = "bhaptics_tactosy_arms";
            Assert.False(vp.HasFrontMotors);
            Assert.False(vp.HasBackMotors);
            Assert.True(vp.HasArmsMotors);
            Assert.Equal(6, vp.LeftArmMotorGrid.Count);
            Assert.Equal(6, vp.RightArmMotorGrid.Count);

            // Tactosy Feet: Legs/Feet panel only (3 left + 3 right)
            vp.SelectedOverlayId = "bhaptics_tactosy_feet";
            Assert.False(vp.HasFrontMotors);
            Assert.False(vp.HasBackMotors);
            Assert.False(vp.HasArmsMotors);
            Assert.True(vp.HasLegsMotors);
            Assert.Equal(3, vp.LeftLegMotorGrid.Count);
            Assert.Equal(3, vp.RightLegMotorGrid.Count);
        }

        [Fact]
        public void SimpleMode_MergesSequentialStepsIntoSingleUnifiedEffect_AndAllowsNewTrack()
        {
            var mainVm = new MainWindowViewModel();
            var vp = mainVm.ViewportVM;
            var tl = mainVm.TimelineVM;
            vp.SwitchToSimpleMode();
            vp.SelectedOverlayId = "bhaptics_x40";

            int initialLayerCount = tl.Layers.Count;
            int initialTrackCount = tl.Tracks.Count;

            // Step 1 (135 ms, 2 motors) -> creates a SINGLE bhaptics_x40_1 effect
            tl.CurrentTimeMs = 0.0f;
            vp.SimpleDurationMs = 135.0f;
            vp.SimpleIntensity = 1.0f;
            vp.FrontMotorGrid[0].IsSelected = true;
            vp.FrontMotorGrid[1].IsSelected = true;
            vp.AddSimpleMotorsToTimeline();

            Assert.Equal(initialLayerCount + 1, tl.Layers.Count);
            Assert.Equal(initialTrackCount + 1, tl.Tracks.Count);
            Assert.True(vp.HasTargetEffect);
            var effectLayer = tl.SelectedLayer!;
            Assert.Equal("bhaptics_x40_1", effectLayer.Id);
            Assert.Equal(0.0f, effectLayer.TimeOffsetMs);
            Assert.Equal(135.0f, tl.CurrentTimeMs);

            // Step 2 (180 ms, 4 motors at 50%) -> MERGES into the same effect (no second clip!)
            vp.ClearSimpleMotorSelection();
            vp.SimpleDurationMs = 180.0f;
            vp.SimpleIntensity = 0.50f;
            vp.FrontMotorGrid[4].IsSelected = true;
            vp.FrontMotorGrid[5].IsSelected = true;
            vp.FrontMotorGrid[6].IsSelected = true;
            vp.FrontMotorGrid[7].IsSelected = true;
            vp.AddSimpleMotorsToTimeline();

            Assert.Equal(initialLayerCount + 1, tl.Layers.Count); // Still the exact same single effect (LhfxLayer)!
            Assert.Equal(initialTrackCount + 1, tl.Tracks.Count);
            Assert.Same(effectLayer, tl.SelectedLayer);

            var trackRow = tl.Tracks.First(t => t.TrackId == "bhaptics_x40_1");
            Assert.Equal(1, trackRow.ClipCount);
            Assert.Equal(2, trackRow.StepCount);
            Assert.Equal(315.0f, trackRow.TotalEffectDurationMs, precision: 1);

            Assert.True(LibreHaptics.Core.LHFX.Models.SimpleMotorFrameCodec.TryGetExplicitFrames(effectLayer, out var frames));
            Assert.Equal(2, frames.Count);
            Assert.Equal(0.0f, frames[0].StartMs);
            Assert.Equal(135.0f, frames[0].DurationMs);
            Assert.Equal(2, frames[0].MotorIntensities.Count);
            Assert.Equal(135.0f, frames[1].StartMs);
            Assert.Equal(180.0f, frames[1].DurationMs);
            Assert.Equal(4, frames[1].MotorIntensities.Count);
            Assert.Equal(315.0f, tl.CurrentTimeMs);

            // Live energy evaluation stays non-zero across both steps
            tl.CurrentTimeMs = 60.0f;
            Assert.True(tl.UpdateActiveLiveEnergy() >= 0.9f);
            tl.CurrentTimeMs = 200.0f;
            float step2Energy = tl.UpdateActiveLiveEnergy();
            Assert.InRange(step2Energy, 0.45f, 1.5f);

            // Selecting step #1 loads its 2 motors and 135 ms duration into the 2D grid
            Assert.Equal(2, vp.ActiveEffectSteps.Count);
            vp.SelectSimpleStep(vp.ActiveEffectSteps[0]);
            Assert.Equal(0, vp.ActiveStepIndex);
            Assert.Equal(2, vp.SelectedSimpleMotorCount);
            Assert.Equal(135.0f, vp.SimpleDurationMs);

            // Extending step #1 to 200 ms shifts step #2 start to 200 ms
            vp.SimpleDurationMs = 200.0f;
            vp.UpdateSelectedSimpleClip();
            Assert.True(LibreHaptics.Core.LHFX.Models.SimpleMotorFrameCodec.TryGetExplicitFrames(effectLayer, out var updatedFrames));
            Assert.Equal(200.0f, updatedFrames[0].DurationMs);
            Assert.Equal(200.0f, updatedFrames[1].StartMs);
            Assert.Equal(380.0f, updatedFrames[1].StartMs + updatedFrames[1].DurationMs);

            // Undo reverts step #1 duration back to 135 ms
            mainVm.Undo();
            Assert.True(LibreHaptics.Core.LHFX.Models.SimpleMotorFrameCodec.TryGetExplicitFrames(effectLayer, out var afterUndoUpdate));
            Assert.Equal(135.0f, afterUndoUpdate[0].DurationMs);
            Assert.Equal(135.0f, afterUndoUpdate[1].StartMs);

            // Undo of step #2 restores the single 135 ms effect
            mainVm.Undo();
            Assert.True(LibreHaptics.Core.LHFX.Models.SimpleMotorFrameCodec.TryGetExplicitFrames(effectLayer, out var afterUndoMerge));
            Assert.Single(afterUndoMerge);

            // Redo restores the merged 2-step effect, and "+ New track" creates a separate bhaptics_x40_2 track
            mainVm.Redo();
            tl.CurrentTimeMs = 100.0f;
            vp.AddSimpleMotorsAsNewTrack();
            Assert.Equal(initialLayerCount + 2, tl.Layers.Count);
            Assert.Equal(initialTrackCount + 2, tl.Tracks.Count);
            Assert.Equal("bhaptics_x40_2", tl.SelectedLayer!.Id);

            // Deleting step #1 from a 2-step effect shifts step #2 to start at 0 ms
            tl.SelectLayerAndFrame(effectLayer, 0);
            vp.SelectSimpleStep(vp.ActiveEffectSteps[0]);
            vp.DeleteActiveSimpleStep();
            Assert.True(LibreHaptics.Core.LHFX.Models.SimpleMotorFrameCodec.TryGetExplicitFrames(effectLayer, out var afterDeleteStep));
            Assert.Single(afterDeleteStep);
            Assert.Equal(0.0f, afterDeleteStep[0].StartMs);
            Assert.Equal(180.0f, afterDeleteStep[0].DurationMs);
        }

        [Fact]
        public void SimpleMode_PerMotorIntensity_PaintedSavedRestoredAndPreservedInExport()
        {
            var mainVm = new MainWindowViewModel();
            var vp = mainVm.ViewportVM;
            var tl = mainVm.TimelineVM;
            vp.SwitchToSimpleMode();
            vp.SelectedOverlayId = "bhaptics_x40";

            // Paint 3 motors with 3 different intensities (like bHaptics)
            vp.SimpleIntensity = 1.0f;
            vp.FrontMotorGrid[0].IsSelected = true; // 100%

            vp.SimpleIntensity = 0.50f;
            vp.FrontMotorGrid[1].IsSelected = true; // 50%

            vp.AdjustMotorIntensity(vp.FrontMotorGrid[2], 0.25f); // 25%

            Assert.Equal(100, vp.FrontMotorGrid[0].IntensityPercent);
            Assert.Equal(50, vp.FrontMotorGrid[1].IntensityPercent);
            Assert.Equal(25, vp.FrontMotorGrid[2].IntensityPercent);

            tl.CurrentTimeMs = 100.0f;
            vp.AddSimpleMotorsToTimeline();

            var clip = tl.SelectedLayer!;
            var parsed = ViewportViewModel.ParseMotorIntensities(clip);
            Assert.Equal(3, parsed.Count);
            Assert.Equal(1.0f, parsed[vp.FrontMotorGrid[0].Index], precision: 2);
            Assert.Equal(0.5f, parsed[vp.FrontMotorGrid[1].Index], precision: 2);
            Assert.Equal(0.25f, parsed[vp.FrontMotorGrid[2].Index], precision: 2);

            // Loading from the clip onto the 2D grid restores exact intensities
            vp.ClearSimpleMotorSelection();
            Assert.Equal(0, vp.SelectedSimpleMotorCount);

            Assert.True(vp.LoadSimpleMotorsFromLayer(clip));
            Assert.Equal(3, vp.SelectedSimpleMotorCount);
            Assert.Equal(100, vp.FrontMotorGrid[0].IntensityPercent);
            Assert.Equal(50, vp.FrontMotorGrid[1].IntensityPercent);
            Assert.Equal(25, vp.FrontMotorGrid[2].IntensityPercent);

            // Production .lhfx export preserves motor_intensities and motor_frames, and strips working track_id
            var proj = LibreHaptics.Creator.Core.Project.LhfxProjectDocument.CreateDefault();
            proj.Asset.Layers = tl.Layers.ToList();
            string exportedJson = proj.ExportToLhfx(indented: false);
            Assert.Contains("motor_intensities", exportedJson);
            Assert.Contains("motor_frames", exportedJson);
            Assert.DoesNotContain("\"track_id\"", exportedJson);
        }

        [Fact]
        public void SimpleMode_TrueGear_MixedVibroAndBicepEms_SplitsAndAlignsSequentialSteps()
        {
            var mainVm = new MainWindowViewModel();
            var vp = mainVm.ViewportVM;
            var tl = mainVm.TimelineVM;
            vp.SwitchToSimpleMode();
            vp.SelectedOverlayId = "truegear_vest";

            int beforeLayers = tl.Layers.Count;
            tl.CurrentTimeMs = 0.0f;
            vp.SimpleDurationMs = 150.0f;
            vp.FrontMotorGrid[0].IsSelected = true; // step 1: torso vibro only (0..150 ms)
            vp.AddSimpleMotorsToTimeline();

            Assert.Equal(beforeLayers + 1, tl.Layers.Count);
            var vibroLayer = tl.Layers.First(l => l.Id == "truegear_vest_vibro_1");
            Assert.Equal(0.0f, vibroLayer.TimeOffsetMs);

            // Step 2: torso vibro + left bicep EMS (200 ms) -> vibro merges into 0..350 ms, and new EMS starts synced at 150 ms
            vp.SimpleDurationMs = 200.0f;
            vp.ArmsMotorGrid[0].IsSelected = true;
            vp.AddSimpleMotorsToTimeline();

            Assert.Equal(beforeLayers + 2, tl.Layers.Count);
            Assert.Contains(tl.Tracks, t => t.TrackId == "truegear_vest_vibro_1" && t.Modality == "vibro" && t.StepCount == 2);
            var emsLayer = tl.Layers.First(l => l.Id == "truegear_vest_ems_1");
            Assert.Equal("ems", emsLayer.Modality);
            Assert.Equal(150.0f, emsLayer.TimeOffsetMs);

            // Single Undo reverts step 2 from both tracks at once
            mainVm.Undo();
            Assert.Equal(beforeLayers + 1, tl.Layers.Count);
            Assert.Equal(1, tl.Tracks.First(t => t.TrackId == "truegear_vest_vibro_1").StepCount);
        }

        [Fact]
        public void InspectorViewModel_DeviceFilterSummaryAndAdsrPreview_UpdateDynamically()
        {
            var inspector = new InspectorViewModel();
            Assert.False(string.IsNullOrWhiteSpace(inspector.DeviceFilterSummary));
            Assert.StartsWith("M ", inspector.AdsrPreviewPath);

            inspector.AttackMs = 15.0f;
            inspector.DecayMs = 185.0f;
            inspector.ReleaseMs = 50.0f;
            Assert.Equal("250 ms", inspector.TotalAdsrDurationLabel);
            Assert.Contains("L ", inspector.AdsrPreviewPath);
        }

        [Fact]
        public void SimpleMode_InlineStepDurationAndNextStepDuration_ResizeShiftAndUndoRedo()
        {
            var mainVm = new MainWindowViewModel();
            var vp = mainVm.ViewportVM;
            var tl = mainVm.TimelineVM;
            vp.SwitchToSimpleMode();
            vp.SelectedOverlayId = "bhaptics_x40";

            tl.CurrentTimeMs = 0.0f;
            // Set the first step duration via EditableNextStepDurationMs
            vp.EditableNextStepDurationMs = 120m;
            Assert.Equal(120.0f, vp.SimpleDurationMs, 1);
            vp.FrontMotorGrid[0].IsSelected = true;
            vp.AddSimpleMotorsToTimeline();

            // Next step gets its own duration via EditableNextStepDurationMs
            vp.EditableNextStepDurationMs = 340m;
            Assert.Equal(340.0f, vp.SimpleDurationMs, 1);
            vp.ClearSimpleMotorSelection();
            vp.FrontMotorGrid[1].IsSelected = true;
            vp.AddSimpleMotorsToTimeline();

            var clip = tl.SelectedLayer!;
            var frames = LibreHaptics.Core.LHFX.Models.SimpleMotorFrameCodec.ParseFramesOrFallback(clip);
            Assert.Equal(2, frames.Count);
            Assert.Equal(120.0f, frames[0].DurationMs, 1);
            Assert.Equal(120.0f, frames[1].StartMs, 1);
            Assert.Equal(340.0f, frames[1].DurationMs, 1);
            Assert.Equal(460.0f, clip.Envelope.AttackMs + clip.Envelope.DecayMs + clip.Envelope.ReleaseMs, 1);

            // Editing step #1 duration directly on the step chip shifts the next step
            vp.ActiveEffectSteps[0].EditableDurationMs = 220m;

            frames = LibreHaptics.Core.LHFX.Models.SimpleMotorFrameCodec.ParseFramesOrFallback(clip);
            Assert.Equal(220.0f, frames[0].DurationMs, 1);
            Assert.Equal(220.0f, frames[1].StartMs, 1);
            Assert.Equal(340.0f, frames[1].DurationMs, 1);
            Assert.Equal(560.0f, clip.Envelope.AttackMs + clip.Envelope.DecayMs + clip.Envelope.ReleaseMs, 1);

            // Undo restores step #1 previous duration and total effect duration
            mainVm.Undo();
            frames = LibreHaptics.Core.LHFX.Models.SimpleMotorFrameCodec.ParseFramesOrFallback(clip);
            Assert.Equal(120.0f, frames[0].DurationMs, 1);
            Assert.Equal(120.0f, frames[1].StartMs, 1);
            Assert.Equal(460.0f, clip.Envelope.AttackMs + clip.Envelope.DecayMs + clip.Envelope.ReleaseMs, 1);

            // Redo sets it back to 220 ms
            mainVm.Redo();
            frames = LibreHaptics.Core.LHFX.Models.SimpleMotorFrameCodec.ParseFramesOrFallback(clip);
            Assert.Equal(220.0f, frames[0].DurationMs, 1);
            Assert.Equal(220.0f, frames[1].StartMs, 1);
            Assert.Equal(560.0f, clip.Envelope.AttackMs + clip.Envelope.DecayMs + clip.Envelope.ReleaseMs, 1);
        }

        [Fact]
        public void SimpleMode_SmoothTransitions_CrossfadeMotorsPreserveExportAndSupportUndo()
        {
            var mainVm = new MainWindowViewModel();
            var vp = mainVm.ViewportVM;
            var tl = mainVm.TimelineVM;
            vp.SwitchToSimpleMode();
            vp.SelectedOverlayId = "bhaptics_x40";

            tl.CurrentTimeMs = 0.0f;
            vp.EditableNextStepDurationMs = 200m;
            vp.SimpleIntensity = 1.0f;
            vp.FrontMotorGrid[0].IsSelected = true;
            vp.AddSimpleMotorsToTimeline();

            vp.ClearSimpleMotorSelection();
            vp.SimpleIntensity = 0.8f;
            vp.FrontMotorGrid[1].IsSelected = true;
            vp.AddSimpleMotorsToTimeline();

            var clip = tl.SelectedLayer!;
            int m0 = vp.FrontMotorGrid[0].Index;
            int m1 = vp.FrontMotorGrid[1].Index;

            // Default is step mode - no simultaneous motor crossfade at the 200 ms boundary
            Assert.Equal(LibreHaptics.Core.LHFX.Models.SimpleMotorFrameCodec.TransitionStep, vp.SimpleTransitionMode);
            for (float t = 20.0f; t < 380.0f; t += 10.0f)
            {
                Assert.True(LibreHaptics.Core.LHFX.Models.SimpleMotorFrameCodec.EvaluateMotorsAtLocalTime(clip, t, out var stepMotors));
                Assert.Single(stepMotors);
            }

            // Switch to linear crossfade with a 120 ms transition
            vp.SimpleTransitionMode = LibreHaptics.Core.LHFX.Models.SimpleMotorFrameCodec.TransitionLinear;
            vp.EditableTransitionMs = 120m;

            var (modeAfterLinear, transMsAfterLinear) = LibreHaptics.Core.LHFX.Models.SimpleMotorFrameCodec.GetTransitionSettings(clip);
            Assert.Equal(LibreHaptics.Core.LHFX.Models.SimpleMotorFrameCodec.TransitionLinear, modeAfterLinear);
            Assert.Equal(120.0f, transMsAfterLinear, 1);

            // Verify both motors crossfade smoothly around the 200 ms boundary
            bool observedCrossfade = false;
            for (float t = 150.0f; t <= 250.0f; t += 10.0f)
            {
                Assert.True(LibreHaptics.Core.LHFX.Models.SimpleMotorFrameCodec.EvaluateMotorsAtLocalTime(clip, t, out var blendMotors));
                if (blendMotors.TryGetValue(m0, out float v0) && blendMotors.TryGetValue(m1, out float v1) && v0 > 0.05f && v1 > 0.05f)
                {
                    observedCrossfade = true;
                }
            }
            Assert.True(observedCrossfade);

            // Switch to smoothstep S-curve transition
            vp.SimpleTransitionMode = LibreHaptics.Core.LHFX.Models.SimpleMotorFrameCodec.TransitionSmoothStep;
            var (modeAfterSmooth, _) = LibreHaptics.Core.LHFX.Models.SimpleMotorFrameCodec.GetTransitionSettings(clip);
            Assert.Equal(LibreHaptics.Core.LHFX.Models.SimpleMotorFrameCodec.TransitionSmoothStep, modeAfterSmooth);
            Assert.True(LibreHaptics.Core.LHFX.Models.SimpleMotorFrameCodec.TryEvaluateFrameEnergy(clip, 200.0f, out float midEnergy));
            Assert.InRange(midEnergy, 0.35f, 0.95f);

            // Undo reverts transition mode back to linear
            mainVm.Undo();
            var (modeAfterUndo, _) = LibreHaptics.Core.LHFX.Models.SimpleMotorFrameCodec.GetTransitionSettings(clip);
            Assert.Equal(LibreHaptics.Core.LHFX.Models.SimpleMotorFrameCodec.TransitionLinear, modeAfterUndo);

            // Production .lhfx export preserves transition_mode and transition_ms
            var proj = LibreHaptics.Creator.Core.Project.LhfxProjectDocument.CreateDefault();
            proj.Asset.Layers = tl.Layers.ToList();
            string exportedJson = proj.ExportToLhfx(indented: false);
            Assert.Contains("transition_mode", exportedJson);
            Assert.Contains("transition_ms", exportedJson);
        }

        [Fact]
        public void ViewportControl_ActuatorVisualPositions_ProjectOntoSurfaceWithoutAlteringCanonicalCoords()
        {
            var control = new HapticTcsViewportControl();
            var canonicalX40 = HardwareOverlayDefinitions.CreateBhapticsX40();
            Assert.Equal(canonicalX40.Count, control.ActuatorVisualPositions.Count);

            var torsoOverlays = new[] { "bhaptics_x40", "bhaptics_x16", "truegear_vest", "owo_skin" };
            foreach (var overlayId in torsoOverlays)
            {
                control.SetOverlay(overlayId);
                var canonical = HardwareOverlayDefinitions.CreateById(overlayId);
                Assert.Equal(canonical.Count, control.ActuatorVisualPositions.Count);

                var missed = new List<string>();
                for (int i = 0; i < canonical.Count; i++)
                {
                    if (canonical[i].Zone != LibreHaptics.Common.ABI.LH_ZoneHint.Torso) continue;
                    var proj = control.ActuatorVisualPositions[i];
                    Assert.True(float.IsFinite(proj.X) && float.IsFinite(proj.Y) && float.IsFinite(proj.Z));
                    bool validSide = canonical[i].IsFront ? proj.Z > 0f : proj.Z < 0f;
                    if (Math.Abs(proj.Z) >= 0.75f || !validSide)
                    {
                        missed.Add($"{overlayId} #{i} {canonical[i].Name} canon={canonical[i].PositionTcs} proj={proj}");
                    }
                }
                Assert.True(missed.Count == 0, $"Torso actuators missed surface projection on {overlayId} ({missed.Count}):\n" + string.Join("\n", missed));
            }

            // Canonical coordinates used by H-VBAP must stay untouched.
            var canonicalX40Check = HardwareOverlayDefinitions.CreateBhapticsX40();
            Assert.Equal(0.75f, Math.Abs(canonicalX40Check[0].PositionTcs.X), 3);
            Assert.Equal(1.00f, canonicalX40Check[0].PositionTcs.Z, 3);

            foreach (var overlayId in HardwareOverlayDefinitions.AllOverlayIds)
            {
                control.SetOverlay(overlayId);
                var canonical = HardwareOverlayDefinitions.CreateById(overlayId);
                Assert.Equal(canonical.Count, control.ActuatorVisualPositions.Count);
                Assert.All(control.ActuatorVisualPositions, p =>
                    Assert.True(float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z)));
            }
        }
    }
}
