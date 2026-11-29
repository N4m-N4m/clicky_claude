namespace Clicky.Overlay;

/// <summary>
/// A damped spring for UI motion. Unlike a fixed-duration tween it can be
/// retargeted mid-flight (the island changes size while it is still moving,
/// the cursor's state changes while it pops) without a jump in speed, which
/// is what makes the motion feel liquid. Shared by the island and the
/// companion cursor so both move with the same physics.
/// </summary>
public sealed class Spring
{
    private readonly double _stiffness;
    private readonly double _damping;

    private readonly double _epsilon;

    /// <param name="epsilon">How close counts as arrived: ~0.05 for pixels, ~0.002 for 0..1 values.</param>
    public Spring(double value, double stiffness = 420, double dampingRatio = 0.82, double epsilon = 0.05)
    {
        Value = Target = value;
        _stiffness = stiffness;
        _damping = 2 * Math.Sqrt(stiffness) * dampingRatio;
        _epsilon = epsilon;
    }

    public double Value { get; private set; }
    public double Velocity { get; private set; }
    public double Target { get; set; }

    public bool IsSettled => Math.Abs(Target - Value) < _epsilon && Math.Abs(Velocity) < _epsilon;

    /// <summary>Advances by <paramref name="dt"/> seconds (sub-stepped so a dropped frame can't explode it).</summary>
    public void Step(double dt)
    {
        const double maxStep = 1.0 / 240;
        while (dt > 0)
        {
            var h = Math.Min(dt, maxStep);
            var force = _stiffness * (Target - Value) - _damping * Velocity;
            Velocity += force * h;
            Value += Velocity * h;
            dt -= h;
        }
        if (IsSettled) Snap();
    }

    /// <summary>Jumps to the target and stops.</summary>
    public void Snap()
    {
        Value = Target;
        Velocity = 0;
    }

    /// <summary>Puts the spring at <paramref name="value"/> at rest (the target is unchanged), e.g. to pop from 0.</summary>
    public void Reset(double value)
    {
        Value = value;
        Velocity = 0;
    }

    /// <summary>Adds an impulse: the spring swings out and settles back by itself.</summary>
    public void Kick(double velocity) => Velocity += velocity;
}
