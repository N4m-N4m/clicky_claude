using System.Windows;
using Clicky.Overlay;
using Xunit;

namespace Clicky.Tests;

/// <summary>
/// Tests for <see cref="CompanionCursorControl"/> — the animated blue cursor
/// that flies to a target point on the overlay.
/// Pure math tests (Bézier evaluation, smoothstep, flight duration, arc height)
/// run without a WPF dispatcher. Visual/animation tests that need WPF run
/// on an STA thread with a try/catch guard for headless CI.
/// </summary>
public class CompanionCursorControlTests
{
    // ── Smoothstep easing ────────────────────────────────────────────

    [Fact]
    public void Smoothstep_AtZero_ReturnsZero()
    {
        Assert.Equal(0.0, CompanionCursorControl.Smoothstep(0.0), 6);
    }

    [Fact]
    public void Smoothstep_AtOne_ReturnsOne()
    {
        Assert.Equal(1.0, CompanionCursorControl.Smoothstep(1.0), 6);
    }

    [Fact]
    public void Smoothstep_AtHalf_ReturnsHalf()
    {
        // 0.5² × (3 − 2×0.5) = 0.25 × 2.0 = 0.5
        Assert.Equal(0.5, CompanionCursorControl.Smoothstep(0.5), 6);
    }

    [Fact]
    public void Smoothstep_ClampsNegative()
    {
        Assert.Equal(0.0, CompanionCursorControl.Smoothstep(-0.5), 6);
    }

    [Fact]
    public void Smoothstep_ClampsAboveOne()
    {
        Assert.Equal(1.0, CompanionCursorControl.Smoothstep(1.5), 6);
    }

    // ── Flight duration ──────────────────────────────────────────────

    [Fact]
    public void FlightDuration_ShortDistance_ClampedToMinimum()
    {
        // distance = 100 → 100/800 = 0.125 → clamped to 0.6
        Assert.Equal(0.6, CompanionCursorControl.ComputeFlightDuration(100));
    }

    [Fact]
    public void FlightDuration_LongDistance_ClampedToMaximum()
    {
        // distance = 2000 → 2000/800 = 2.5 → clamped to 1.4
        Assert.Equal(1.4, CompanionCursorControl.ComputeFlightDuration(2000));
    }

    [Fact]
    public void FlightDuration_MediumDistance_ProportionalToDistance()
    {
        // distance = 800 → 800/800 = 1.0 (within [0.6, 1.4])
        Assert.Equal(1.0, CompanionCursorControl.ComputeFlightDuration(800));
    }

    // ── Arc height ───────────────────────────────────────────────────

    [Fact]
    public void ArcHeight_ShortDistance_ProportionalToDistance()
    {
        // distance = 200 → 200*0.2 = 40 (under 80 cap)
        Assert.Equal(40.0, CompanionCursorControl.ComputeArcHeight(200));
    }

    [Fact]
    public void ArcHeight_LongDistance_ClampedAt80()
    {
        // distance = 1000 → 1000*0.2 = 200 → clamped to 80
        Assert.Equal(80.0, CompanionCursorControl.ComputeArcHeight(1000));
    }

    // ── Bézier evaluation ────────────────────────────────────────────

    [Fact]
    public void PointingDestination_AppliesMacStyleOffset()
    {
        var destination = CompanionCursorControl.ComputePointingDestination(
            new Point(100, 200),
            overlayWidth: 500,
            overlayHeight: 400);

        Assert.Equal(108.0, destination.X, 6);
        Assert.Equal(212.0, destination.Y, 6);
    }

    [Fact]
    public void PointingDestination_ClampsToOverlayPadding()
    {
        var destination = CompanionCursorControl.ComputePointingDestination(
            new Point(495, 395),
            overlayWidth: 500,
            overlayHeight: 400);

        Assert.Equal(480.0, destination.X, 6);
        Assert.Equal(380.0, destination.Y, 6);
    }

    [Fact]
    public void PointingDestination_PinpointMode_RemovesArtOffset()
    {
        var destination = CompanionCursorControl.ComputePointingDestination(
            new Point(100, 200),
            overlayWidth: 500,
            overlayHeight: 400,
            pinpointMode: true);

        Assert.Equal(100.0, destination.X, 6);
        Assert.Equal(200.0, destination.Y, 6);
    }

    [Fact]
    public void Bezier_AtZero_ReturnsP0()
    {
        // Requires STA thread for WPF object construction
        RunOnSta(() =>
        {
            var control = new CompanionCursorControl();
            control.SetBezierPoints(
                new Point(0, 0),
                new Point(50, -30),
                new Point(100, 0));

            var pos = control.EvaluateBezier(0.0);
            Assert.Equal(0.0, pos.X, 6);
            Assert.Equal(0.0, pos.Y, 6);
        });
    }

    [Fact]
    public void Bezier_AtOne_ReturnsP2()
    {
        RunOnSta(() =>
        {
            var control = new CompanionCursorControl();
            control.SetBezierPoints(
                new Point(0, 0),
                new Point(50, -30),
                new Point(100, 0));

            var pos = control.EvaluateBezier(1.0);
            Assert.Equal(100.0, pos.X, 6);
            Assert.Equal(0.0, pos.Y, 6);
        });
    }

    [Fact]
    public void Bezier_AtHalf_IsAboveMidpoint()
    {
        RunOnSta(() =>
        {
            var control = new CompanionCursorControl();
            control.SetBezierPoints(
                new Point(0, 0),
                new Point(50, -40),
                new Point(100, 0));

            var pos = control.EvaluateBezier(0.5);
            // X should be at midpoint (50)
            Assert.Equal(50.0, pos.X, 6);
            // Y should be negative (above baseline), influenced by control point
            Assert.True(pos.Y < 0, "Midpoint Y should be above baseline (negative)");
        });
    }

    [Fact]
    public void BezierTangent_AtZero_PointsTowardControlPoint()
    {
        RunOnSta(() =>
        {
            var control = new CompanionCursorControl();
            control.SetBezierPoints(
                new Point(0, 0),
                new Point(50, -30),
                new Point(100, 0));

            var tangent = control.EvaluateBezierTangent(0.0);
            // Tangent at t=0: 2(P1-P0) = 2(50,-30) = (100,-60)
            Assert.Equal(100.0, tangent.X, 6);
            Assert.Equal(-60.0, tangent.Y, 6);
        });
    }

    [Fact]
    public void BezierTangent_AtOne_PointsFromControlToEnd()
    {
        RunOnSta(() =>
        {
            var control = new CompanionCursorControl();
            control.SetBezierPoints(
                new Point(0, 0),
                new Point(50, -30),
                new Point(100, 0));

            var tangent = control.EvaluateBezierTangent(1.0);
            // Tangent at t=1: 2(P2-P1) = 2(50,30) = (100,60)
            Assert.Equal(100.0, tangent.X, 6);
            Assert.Equal(60.0, tangent.Y, 6);
        });
    }

    // ── Visual properties ────────────────────────────────────────────

    [Fact]
    public void TriangleSize_Is16()
    {
        Assert.Equal(16.0, CompanionCursorControl.TriangleSize);
    }

    [Fact]
    public void FollowScale_IsSmallerThanPointingCursor()
    {
        Assert.Equal(0.85, CompanionCursorControl.FollowScale);
    }

    [Fact]
    public void FollowPosition_ClampsToOverlayPadding()
    {
        var destination = CompanionCursorControl.ClampFollowPosition(
            new Point(495, 395),
            overlayWidth: 500,
            overlayHeight: 400);

        Assert.Equal(480.0, destination.X, 6);
        Assert.Equal(380.0, destination.Y, 6);
    }

    [Fact]
    public void IsVisible_DefaultsFalse()
    {
        RunOnSta(() =>
        {
            var control = new CompanionCursorControl();
            Assert.False(control.IsVisible);
        });
    }

    // ── Helpers ──────────────────────────────────────────────────────

    /// <summary>Runs an action on an STA thread (required for WPF objects).</summary>
    private static void RunOnSta(Action action)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                caught = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (caught != null)
        {
            throw new Xunit.Sdk.XunitException(
                $"STA thread threw: {caught.GetType().Name}: {caught.Message}",
                caught);
        }
    }

    [Fact]
    public void SparkSpinner_PingPongsThroughClaudeFrames()
    {
        var order = Enumerable.Range(0, 12).Select(CompanionCursorControl.SparkFrameIndex).ToArray();
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5, 4, 3, 2, 1, 0, 1 }, order);
        Assert.Equal(new[] { "·", "✢", "✳", "✶", "✻", "✽" }, CompanionCursorControl.SparkFrames);
    }

    [Fact]
    public void Colours_AreClaudeOrange_WithAReadableBubble()
    {
        Assert.Equal(System.Windows.Media.Color.FromRgb(0xD9, 0x77, 0x57), CompanionCursorControl.AccentColor);
        Assert.Equal(System.Windows.Media.Color.FromRgb(0xC1, 0x5F, 0x3C), CompanionCursorControl.BubbleColor);
        Assert.True(CompanionCursorControl.FlightSwell <= 0.15);
    }

    // ── Rubber-band follow ───────────────────────────────────────────

    private static CursorFollowMotion StepFor(CursorFollowMotion motion, double seconds)
    {
        for (var t = 0.0; t < seconds; t += 1.0 / 60) motion.Step(1.0 / 60);
        return motion;
    }

    [Fact]
    public void Follow_TrailsAMovingMouse_ThenCatchesUp()
    {
        var motion = new CursorFollowMotion();
        motion.Snap(new Point(0, 0));

        // Mouse moving right at 1000 DIP/s for half a second.
        for (var i = 1; i <= 30; i++)
        {
            motion.Target = new Point(i * 1000.0 / 60, 0);
            motion.Step(1.0 / 60);
        }
        var lag = motion.Target.X - motion.Position.X;
        Assert.InRange(lag, 40, 160); // visibly behind, not detached

        StepFor(motion, 2);
        Assert.True(motion.IsSettled);
        Assert.Equal(motion.Target, motion.Position);
    }

    [Fact]
    public void Follow_SwingsSlightlyPast_WhenTheMouseStops()
    {
        var motion = new CursorFollowMotion();
        motion.Snap(new Point(0, 0));
        motion.Target = new Point(200, 0);

        var furthest = 0.0;
        for (var i = 0; i < 120; i++)
        {
            motion.Step(1.0 / 60);
            furthest = Math.Max(furthest, motion.Position.X);
        }
        Assert.InRange(furthest - 200, 2, 40); // a rubber-band overshoot, not a bounce-fest
    }

    [Fact]
    public void Follow_FarAway_TravelsAtABoundedSpeed()
    {
        var motion = new CursorFollowMotion();
        motion.Snap(new Point(0, 0));
        motion.Target = new Point(2000, 0);

        var top = 0.0;
        for (var i = 0; i < 120; i++)
        {
            motion.Step(1.0 / 60);
            top = Math.Max(top, motion.Velocity.Length);
        }
        Assert.InRange(top, 1500, 4000);
        Assert.InRange(motion.Position.X, 1900, 2100);
    }

    [Fact]
    public void Follow_SurvivesALongFrame()
    {
        var motion = new CursorFollowMotion();
        motion.Snap(new Point(0, 0));
        motion.Target = new Point(300, 300);
        motion.Step(0.5);
        Assert.True(double.IsFinite(motion.Position.X) && Math.Abs(motion.Position.X) < 1000);
    }

    [Fact]
    public void LeanAndStretch_AreBoundedAndNeutralAtRest()
    {
        Assert.Equal(0, CursorFollowMotion.Lean(0), 6);
        Assert.True(CursorFollowMotion.Lean(1e6) <= CursorFollowMotion.MaxLeanDegrees);
        Assert.True(CursorFollowMotion.Lean(-1e6) >= -CursorFollowMotion.MaxLeanDegrees);
        Assert.Equal(1, CursorFollowMotion.Stretch(0), 6);
        Assert.True(CursorFollowMotion.Stretch(1e6) <= 1 + CursorFollowMotion.MaxStretch);
    }

    [Fact]
    public void Spring_Kick_SwingsOutAndSettlesBack()
    {
        var spring = new Spring(0, stiffness: 160, dampingRatio: 0.32);
        spring.Kick(260);
        spring.Step(0.05);
        Assert.True(spring.Value > 1);
        for (var i = 0; i < 300; i++) spring.Step(1.0 / 60);
        Assert.True(spring.IsSettled);
        Assert.Equal(0, spring.Value, 6);
    }

    // ── States and steps ─────────────────────────────────────────────

    [Fact]
    public void SetThinking_MapsOntoTheThinkingState()
    {
        RunOnSta(() =>
        {
            var control = new CompanionCursorControl();
            control.SetState(CompanionCursorState.Listening);
            control.SetThinking(false); // not thinking: listening stays
            Assert.Equal(CompanionCursorState.Listening, control.State);

            control.SetThinking(true);
            Assert.True(control.IsThinking);
            control.SetThinking(false);
            Assert.Equal(CompanionCursorState.Idle, control.State);
        });
    }

    [Fact]
    public void Steps_CanBeShownChangedAndCleared_WhileHidden()
    {
        RunOnSta(() =>
        {
            var control = new CompanionCursorControl();
            control.SetStep(1);
            control.SetStep(12);
            control.FinishSteps(success: true);
            control.SetStep(null);
            control.SetInputLevel(0.8);
            Assert.False(control.IsVisible);
            control.Dispose();
        });
    }
}
