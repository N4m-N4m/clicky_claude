using System.Windows;

namespace Clicky.Overlay;

/// <summary>
/// The companion cursor's rubber-band follow: a 2D damped spring pulling the
/// follower toward its spot beside the mouse. It trails while the mouse moves,
/// catches up when it stops and swings a little past before settling.
///
/// The pull saturates at <see cref="MaxPull"/>: far away (springing back to the
/// mouse after pointing across the screen) the band stops pulling harder, so the
/// follower travels at a steady speed instead of whipping across the monitor and
/// overshooting by a hundred pixels. Close in, it is a plain spring.
///
/// Pure math, no WPF objects, so it can be stepped in tests.
/// </summary>
public sealed class CursorFollowMotion
{
    /// <summary>Spring stiffness (1/s²). ω ≈ 12.6 rad/s: lags ~0.09 s × speed, settles in ~0.55 s.</summary>
    public const double Stiffness = 160;

    /// <summary>Under-damped on purpose: one small overshoot is the "rubber band" catching up.</summary>
    public const double DampingRatio = 0.55;

    /// <summary>DIPs of stretch past which the band pulls no harder (top speed ≈ 3k DIP/s).</summary>
    public const double MaxPull = 260;

    /// <summary>Largest lean into horizontal motion, degrees.</summary>
    public const double MaxLeanDegrees = 26;

    /// <summary>Horizontal speed (DIP/s) at which the lean reaches ~76 % of its maximum.</summary>
    public const double LeanVelocity = 1100;

    /// <summary>Largest stretch along the direction of travel (0.26 = 26 % longer, 21 % thinner).</summary>
    public const double MaxStretch = 0.26;

    /// <summary>Speed (DIP/s) at which the stretch reaches ~63 % of its maximum.</summary>
    public const double StretchVelocity = 1400;

    private static readonly double s_damping = 2 * Math.Sqrt(Stiffness) * DampingRatio;

    public Point Position { get; private set; }
    public Vector Velocity { get; private set; }
    public Point Target { get; set; }

    /// <summary>Within 0.1 DIP and slower than 1 DIP/s: nothing left to draw.</summary>
    public bool IsSettled => (Target - Position).Length < 0.1 && Velocity.Length < 1;

    /// <summary>Puts the follower exactly on <paramref name="point"/>, at rest.</summary>
    public void Snap(Point point)
    {
        Position = Target = point;
        Velocity = default;
    }

    /// <summary>Advances by <paramref name="dt"/> seconds, sub-stepped so a long frame can't blow it up.</summary>
    public void Step(double dt)
    {
        const double maxStep = 1.0 / 240;
        while (dt > 0)
        {
            var h = Math.Min(dt, maxStep);
            var pull = Target - Position;
            var length = pull.Length;
            if (length > MaxPull) pull *= MaxPull / length;
            var acceleration = pull * Stiffness - Velocity * s_damping;
            Velocity += acceleration * h;
            Position += Velocity * h;
            dt -= h;
        }
        if (IsSettled) Snap(Target);
    }

    /// <summary>Lean into horizontal motion, degrees (positive = clockwise when moving right).</summary>
    public static double Lean(double velocityX) => MaxLeanDegrees * Math.Tanh(velocityX / LeanVelocity);

    /// <summary>Stretch factor along the direction of travel for a speed in DIP/s (1 = none).</summary>
    public static double Stretch(double speed) => 1 + MaxStretch * (1 - Math.Exp(-Math.Abs(speed) / StretchVelocity));
}
