using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Clicky.Overlay;

/// <summary>What Clicky is doing, shown on the companion cursor right next to the mouse.</summary>
public enum CompanionCursorState
{
    /// <summary>Resting beside the mouse.</summary>
    Idle,

    /// <summary>Push-to-talk is held: the cursor grows and ripples with the voice level.</summary>
    Listening,

    /// <summary>Waiting on the model: the triangle turns into Claude's spark spinner.</summary>
    Thinking,

    /// <summary>Clicky is talking: the cursor pulses like speech.</summary>
    Speaking,
}

/// <summary>
/// Clicky's companion cursor: a Claude-orange glowing triangle with a speech
/// bubble that follows the OS cursor and can fly to a target point.
/// Started from <c>BlueCursorView</c> in the Mac reference (OverlayWindow.swift).
///
/// Motion, all from one frame loop that stops when everything has settled:
/// <list type="bullet">
/// <item>Follow: a rubber-band spring (<see cref="CursorFollowMotion"/>) trails the
/// mouse, catches up and swings slightly past; it leans into horizontal motion and
/// stretches along its direction of travel.</item>
/// <item>Appear: pops in from small when it (re)appears; fades when the mouse leaves
/// its monitor.</item>
/// <item>States (<see cref="CompanionCursorState"/>): listening grows and ripples with
/// the mic level, thinking morphs the triangle into the spark spinner, speaking pulses.</item>
/// <item>Steps: a numbered badge rides on the cursor during guides; it pops on each
/// new step and turns into a check when the guide finishes.</item>
/// <item>Pointing: flies along a Bézier arc (tip leading), lands with a squash and a
/// tap ripple at the tip, shows the bubble, then springs back to the mouse.</item>
/// <item>Idle: after a few still seconds an occasional small wiggle, hop or breath,
/// for one minute at most, so it is quiet at rest.</item>
/// </list>
/// With Windows animations turned off, the follower sticks to the mouse and the
/// decorative motion (lean, stretch, ripples, fidgets, pulses) is skipped.
/// </summary>
public sealed class CompanionCursorControl : IDisposable
{
    // ── Constants matching Mac reference ──────────────────────────────

    /// <summary>Triangle size in DIPs (matches Mac 16×16 pt).</summary>
    internal const double TriangleSize = 16.0;
    internal const double FollowScale = 0.85;

    /// <summary>Listening is attentive: full size, plus up to this much with the voice.</summary>
    internal const double ListeningScale = 1.0;
    internal const double ListeningLevelSwell = 0.2;

    /// <summary>Claude orange #D97757: the cursor, its glow and the spinner.</summary>
    internal static readonly Color AccentColor = Color.FromRgb(0xD9, 0x77, 0x57);

    /// <summary>
    /// Darker Claude orange #C15F3C for the bubble and step badge: white 11 px text
    /// on #D97757 is too low-contrast to read comfortably.
    /// </summary>
    internal static readonly Color BubbleColor = Color.FromRgb(0xC1, 0x5F, 0x3C);

    /// <summary>The spinner frames Claude Code uses while thinking (played forward, then back).</summary>
    internal static readonly string[] SparkFrames = { "·", "✢", "✳", "✶", "✻", "✽" };

    /// <summary>Time per spinner frame.</summary>
    internal const double SparkFrameSeconds = 0.12;

    /// <summary>Peak extra scale mid-flight (was 0.3: calmer, less bouncy).</summary>
    internal const double FlightSwell = 0.15;

    /// <summary>Seconds the mouse must be still before the first idle fidget.</summary>
    internal const double IdleFidgetDelaySeconds = 4.0;

    /// <summary>After this long without movement the fidgets stop: quiet at rest.</summary>
    internal const double IdleFidgetStopSeconds = 60.0;

    /// <summary>Static glow blur radius.</summary>
    private const double BaseGlowRadius = 8.0;

    /// <summary>Offset from cursor position when following (right, down).</summary>
    private const double FollowOffsetX = 35.0;
    private const double FollowOffsetY = 25.0;

    /// <summary>Rest rotation angle in degrees (cursor-like orientation).</summary>
    private const double RestAngle = -35.0;
    private const double PointingOffsetX = 8.0;
    private const double PointingOffsetY = 12.0;
    private const double EdgePadding = 20.0;

    /// <summary>Duration the cursor lingers at the target before leaving.</summary>
    private const double LingerSeconds = 3.0;

    /// <summary>Duration of the fade-out animation.</summary>
    private const double FadeOutSeconds = 0.5;

    /// <summary>The bubble's fade when the cursor springs back to the mouse.</summary>
    private const double BubbleFadeSeconds = 0.18;

    /// <summary>Degrees the triangle spins away while it turns into the spark.</summary>
    private const double MorphSpinDegrees = 140;

    private const double SparkBoxSize = 24;
    private const double BadgeSize = 16;
    private const double RippleSeconds = 0.9;
    private const double LandingRippleSeconds = 0.55;

    /// <summary>Random pointer phrases, matching Mac reference.</summary>
    private static readonly string[] PointerPhrases =
    {
        "right here!", "this one!", "over here!",
        "click this!", "here it is!", "found it!"
    };

    private static readonly Random s_random = new();
    private static readonly Point s_center = new(TriangleSize / 2.0, TriangleSize / 2.0);

    private enum Mode { Hidden, Following, Flying, Pointing }

    // ── Visual elements ──────────────────────────────────────────────

    private readonly Canvas _canvas;
    private readonly Polygon _triangle;
    private readonly MatrixTransform _triangleTransform = new();
    private readonly DropShadowEffect _triangleGlow;
    private readonly Point _tipLocal;
    private readonly Border _bubbleBorder;
    private readonly TextBlock _bubbleText;
    private readonly DropShadowEffect _bubbleGlow;
    private readonly TranslateTransform _bubbleTranslate;
    private readonly ScaleTransform _bubbleScale;
    private readonly TextBlock _spark;
    private readonly MatrixTransform _sparkTransform = new();
    private readonly Border _badge;
    private readonly TextBlock _badgeText;
    private readonly MatrixTransform _badgeTransform = new();
    private readonly Ripple[] _ripples;

    // ── Motion ───────────────────────────────────────────────────────

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly CursorFollowMotion _follow = new();
    private readonly Spring _scale = new(FollowScale, stiffness: 260, dampingRatio: 0.5, epsilon: 0.002);
    private readonly Spring _tilt = new(0, stiffness: 160, dampingRatio: 0.32, epsilon: 0.05);
    private readonly Spring _hop = new(0, stiffness: 240, dampingRatio: 0.38, epsilon: 0.05);
    private readonly Spring _morph = new(0, stiffness: 170, dampingRatio: 0.72, epsilon: 0.002);
    private readonly Spring _badgeScale = new(0, stiffness: 320, dampingRatio: 0.55, epsilon: 0.002);
    private readonly Spring _presence = new(0, stiffness: 260, dampingRatio: 1.0, epsilon: 0.002);
    private readonly Spring _level = new(0, stiffness: 300, dampingRatio: 1.0, epsilon: 0.002);

    private Mode _mode = Mode.Hidden;
    private CompanionCursorState _state = CompanionCursorState.Idle;
    private bool _animating;
    private double _lastFrameSeconds;
    private Point _followTarget;
    private double _lastMoveSeconds;
    private double _nextFidgetSeconds;
    private double _nextRippleSeconds;
    private double _lastGlow = BaseGlowRadius;

    private DispatcherTimer? _sparkTimer;
    private int _sparkStep;

    private DispatcherTimer? _lingerTimer;
    private DispatcherTimer? _followTimer;
    private DispatcherTimer? _pointingCompletionTimer;
    private DispatcherTimer? _badgeHideTimer;
    private double _flightStartSeconds;
    private double _flightDurationSeconds;
    private System.Drawing.Rectangle _followOverlayBounds;
    private double _followDpiScaleX = 1.0;
    private double _followDpiScaleY = 1.0;

    // Bézier control points (in overlay-local coordinates)
    private Point _bezierP0; // start
    private Point _bezierP1; // control (arc apex)
    private Point _bezierP2; // end (target)

    private bool _isVisible;
    private bool _isPointing;
    private bool _returnHome;
    private bool _followingRequested;
    private bool _followingSuspended;
    private bool _disposed;
    private double _currentLingerSeconds = LingerSeconds;
    private double _currentFadeOutSeconds = FadeOutSeconds;

    public CompanionCursorControl()
    {
        // Build the triangle shape (equilateral, pointing up)
        var height = TriangleSize * Math.Sqrt(3.0) / 2.0;
        var midX = TriangleSize / 2.0;
        var midY = TriangleSize / 2.0;
        _tipLocal = new Point(midX, midY - height / 1.5);

        _triangle = new Polygon
        {
            Points = new PointCollection
            {
                _tipLocal,                                                 // top
                new Point(midX - TriangleSize / 2.0, midY + height / 3.0), // bottom-left
                new Point(midX + TriangleSize / 2.0, midY + height / 3.0), // bottom-right
            },
            Fill = new SolidColorBrush(AccentColor),
            StrokeThickness = 0,
            StrokeLineJoin = PenLineJoin.Round,
            RenderTransform = _triangleTransform,
        };

        _triangleGlow = new DropShadowEffect
        {
            Color = AccentColor,
            BlurRadius = BaseGlowRadius,
            ShadowDepth = 0,
            Opacity = 1.0
        };
        _triangle.Effect = _triangleGlow;

        // Speech bubble
        _bubbleText = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            Text = ""
        };

        _bubbleGlow = new DropShadowEffect
        {
            Color = BubbleColor,
            BlurRadius = 6,
            ShadowDepth = 0,
            Opacity = 0.5
        };

        _bubbleBorder = new Border
        {
            Background = new SolidColorBrush(BubbleColor),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 4, 8, 4),
            Child = _bubbleText,
            Effect = _bubbleGlow,
            Visibility = Visibility.Collapsed,
            RenderTransformOrigin = new Point(0, 0.5)
        };

        _bubbleTranslate = new TranslateTransform(0, 0);
        _bubbleScale = new ScaleTransform(1, 1);
        var bubbleTransformGroup = new TransformGroup();
        bubbleTransformGroup.Children.Add(_bubbleScale);
        bubbleTransformGroup.Children.Add(_bubbleTranslate);
        _bubbleBorder.RenderTransform = bubbleTransformGroup;

        // Claude spark spinner: what the triangle turns into while thinking.
        _spark = new TextBlock
        {
            Text = SparkFrames[0],
            FontFamily = new FontFamily("Segoe UI Symbol"),
            FontSize = 20,
            Foreground = new SolidColorBrush(AccentColor),
            Width = SparkBoxSize,
            Height = SparkBoxSize,
            TextAlignment = TextAlignment.Center,
            Visibility = Visibility.Collapsed,
            RenderTransform = _sparkTransform,
            Effect = new DropShadowEffect { Color = AccentColor, BlurRadius = BaseGlowRadius, ShadowDepth = 0, Opacity = 0.9 },
        };

        // Guide step badge: same darker orange as the bubble so its white number reads.
        _badgeText = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, -1, 0, 0),
        };
        _badge = new Border
        {
            Width = BadgeSize,
            Height = BadgeSize,
            CornerRadius = new CornerRadius(BadgeSize / 2),
            Background = new SolidColorBrush(BubbleColor),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Child = _badgeText,
            Visibility = Visibility.Collapsed,
            RenderTransform = _badgeTransform,
        };

        _canvas = new Canvas
        {
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };

        // Ripples sit behind the cursor: listening pulses and the landing tap.
        _ripples = new Ripple[4];
        for (var i = 0; i < _ripples.Length; i++)
        {
            _ripples[i] = new Ripple(new Ellipse
            {
                Stroke = new SolidColorBrush(AccentColor),
                StrokeThickness = 1.5,
                Visibility = Visibility.Collapsed,
            });
            _canvas.Children.Add(_ripples[i].Shape);
        }

        _canvas.Children.Add(_triangle);
        _canvas.Children.Add(_spark);
        _canvas.Children.Add(_badge);
        _canvas.Children.Add(_bubbleBorder);
    }

    /// <summary>The root UIElement to add to the overlay window.</summary>
    public UIElement Visual => _canvas;

    /// <summary>Whether the cursor is currently visible (following, flying or lingering).</summary>
    public bool IsVisible => _isVisible;

    /// <summary>True while the follower shows the thinking spinner.</summary>
    public bool IsThinking => _state == CompanionCursorState.Thinking;

    /// <summary>The state currently shown on the follower.</summary>
    public CompanionCursorState State => _state;

    /// <summary>Raised after a point animation finishes and the control is ready to follow again.</summary>
    public event EventHandler? PointingCompleted;

    private double Now => _clock.Elapsed.TotalSeconds;

    private static bool ReducedMotion => !SystemParameters.ClientAreaAnimation;

    // ── State, level, steps ──────────────────────────────────────────

    /// <summary>
    /// Shows Claude's spark spinner next to the mouse while Clicky thinks, and
    /// the triangle again when it is done. Flights always use the triangle,
    /// because its tip is what points.
    /// </summary>
    public void SetThinking(bool thinking)
    {
        if (thinking) SetState(CompanionCursorState.Thinking);
        else if (_state == CompanionCursorState.Thinking) SetState(CompanionCursorState.Idle);
    }

    /// <summary>Changes what the follower shows; transitions spring from the current look.</summary>
    public void SetState(CompanionCursorState state)
    {
        if (_state == state) return;
        _state = state;

        if (state == CompanionCursorState.Thinking && !_isPointing)
        {
            _sparkStep = 0;
            _spark.Text = SparkFrames[0];
            _sparkTimer ??= CreateSparkTimer();
            _sparkTimer.Start();
        }
        else
        {
            _sparkTimer?.Stop();
        }

        if (state == CompanionCursorState.Listening)
            _nextRippleSeconds = Now;
        else
            _level.Target = 0;

        // A state change is movement too: no fidget right after it.
        _lastMoveSeconds = Now;
        _nextFidgetSeconds = Now + IdleFidgetDelaySeconds;
        WakeIfVisible();
    }

    /// <summary>Microphone loudness 0..1 while listening; drives the swell and ripples.</summary>
    public void SetInputLevel(double level)
    {
        _level.Target = _state == CompanionCursorState.Listening ? Math.Clamp(level, 0, 1) : 0;
        if (_state == CompanionCursorState.Listening) WakeIfVisible();
    }

    /// <summary>Shows the current guide step number on the cursor, or hides the badge with null.</summary>
    public void SetStep(int? number)
    {
        StopBadgeHideTimer();
        if (number is not { } n)
        {
            _badgeScale.Target = 0;
            WakeIfVisible();
            return;
        }

        var text = n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (_badgeScale.Target == 0)
        {
            _badgeText.Text = text;
            _badgeScale.Reset(0);
        }
        else if (_badgeText.Text != text)
        {
            // A new step: squash and bounce back with the new number.
            _badgeText.Text = text;
            _badgeScale.Reset(0.55);
        }
        _badgeScale.Target = 1;
        _badgeText.FontSize = text.Length > 1 ? 9 : 10;
        WakeIfVisible();
    }

    /// <summary>Ends the step badge: a check that pops and then leaves when the guide succeeded.</summary>
    public void FinishSteps(bool success)
    {
        if (!success || _badgeScale.Target == 0)
        {
            SetStep(null);
            return;
        }

        _badgeText.Text = "✓";
        _badgeScale.Reset(0.55);
        _badgeScale.Target = 1;
        WakeIfVisible();

        StopBadgeHideTimer();
        _badgeHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.6) };
        _badgeHideTimer.Tick += (_, _) => SetStep(null);
        _badgeHideTimer.Start();
    }

    private void StopBadgeHideTimer()
    {
        _badgeHideTimer?.Stop();
        _badgeHideTimer = null;
    }

    private DispatcherTimer CreateSparkTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromSeconds(SparkFrameSeconds) };
        timer.Tick += (_, _) =>
        {
            _sparkStep++;
            _spark.Text = SparkFrames[SparkFrameIndex(_sparkStep)];
        };
        return timer;
    }

    /// <summary>Frame for a step: 0,1,…,5,4,…,1,0,1,… (ping-pong like Claude Code).</summary>
    internal static int SparkFrameIndex(int step)
    {
        var period = (SparkFrames.Length - 1) * 2;
        var p = step % period;
        return p < SparkFrames.Length ? p : period - p;
    }

    // ── Following ────────────────────────────────────────────────────

    /// <summary>Starts the idle cursor-following mode for this overlay.</summary>
    public void StartFollowing(
        System.Drawing.Rectangle overlayBounds,
        double dpiScaleX,
        double dpiScaleY)
    {
        _followOverlayBounds = overlayBounds;
        _followDpiScaleX = dpiScaleX;
        _followDpiScaleY = dpiScaleY;
        _followingRequested = true;
        _followingSuspended = false;

        if (!_isPointing)
        {
            // Still on screen after pointing: spring back from here instead of jumping.
            _mode = _isVisible ? Mode.Following : Mode.Hidden;
            EnsureFollowTimer();
            UpdateFollowTarget();
        }
    }

    /// <summary>Temporarily hides the cursor and stops tracking the OS cursor.</summary>
    public void SuspendFollowing()
    {
        _followingSuspended = true;
        StopFollowTimer();
        StopAllAnimations();
        HideNow();
    }

    /// <summary>Resumes cursor-following after a temporary suspension.</summary>
    public void ResumeFollowing()
    {
        if (!_followingRequested)
            return;

        _followingSuspended = false;
        if (!_isPointing)
        {
            EnsureFollowTimer();
            UpdateFollowTarget();
        }
    }

    /// <summary>
    /// Immediately hides the cursor and cancels all animations.
    /// </summary>
    public void Hide()
    {
        _followingRequested = false;
        _followingSuspended = false;
        StopFollowTimer();
        StopAllAnimations();
        HideNow();
    }

    private void HideNow()
    {
        StopAnimating();
        _isPointing = false;
        _mode = Mode.Hidden;
        _bubbleBorder.Visibility = Visibility.Collapsed;
        foreach (var ripple in _ripples) ripple.Stop();
        _canvas.Visibility = Visibility.Collapsed;
        _canvas.Opacity = 1.0;
        _isVisible = false;
        if (IsThinking) _sparkTimer?.Start();
    }

    private void EnsureFollowTimer()
    {
        if (_followTimer is not null)
            return;

        // Polls the mouse; the frame loop only runs while something moves.
        _followTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromSeconds(1.0 / 60.0)
        };
        _followTimer.Tick += OnFollowTick;
        _followTimer.Start();
    }

    private void StopFollowTimer()
    {
        if (_followTimer is null)
            return;

        _followTimer.Stop();
        _followTimer.Tick -= OnFollowTick;
        _followTimer = null;
    }

    private void OnFollowTick(object? sender, EventArgs e)
    {
        UpdateFollowTarget();
        MaybeFidget();
        if (_isVisible && NeedsFrames()) EnsureAnimating();
    }

    /// <summary>Reads the mouse and moves the follow target; appears or fades as the mouse enters or leaves.</summary>
    private void UpdateFollowTarget()
    {
        if (!_followingRequested || _followingSuspended || _isPointing)
            return;

        NativeMethods.GetCursorPos(out var cursorPos);
        if (!_followOverlayBounds.Contains(new System.Drawing.Point(cursorPos.X, cursorPos.Y)))
        {
            // The mouse went to another monitor: fade out here.
            if (_isVisible && _presence.Target != 0)
            {
                _presence.Target = 0;
                EnsureAnimating();
            }
            return;
        }

        var local = new Point(
            (cursorPos.X + FollowOffsetX - _followOverlayBounds.X) / _followDpiScaleX,
            (cursorPos.Y + FollowOffsetY - _followOverlayBounds.Y) / _followDpiScaleY);
        var overlayWidth = _followOverlayBounds.Width / _followDpiScaleX;
        var overlayHeight = _followOverlayBounds.Height / _followDpiScaleY;
        var target = ClampFollowPosition(local, overlayWidth, overlayHeight);

        if (!_isVisible || _presence.Target == 0)
        {
            Appear(target);
            return;
        }

        _mode = Mode.Following;
        if ((target - _followTarget).LengthSquared > 0.01)
        {
            _followTarget = target;
            _lastMoveSeconds = Now;
            _nextFidgetSeconds = Now + IdleFidgetDelaySeconds;
            EnsureAnimating();
        }
    }

    /// <summary>Shows the follower at <paramref name="at"/>, popping in from small.</summary>
    private void Appear(Point at)
    {
        _mode = Mode.Following;
        _follow.Snap(at);
        _followTarget = at;
        _lastMoveSeconds = Now;
        _nextFidgetSeconds = Now + IdleFidgetDelaySeconds;
        _bubbleBorder.Visibility = Visibility.Collapsed;
        _canvas.BeginAnimation(UIElement.OpacityProperty, null);
        _canvas.Visibility = Visibility.Visible;
        _isVisible = true;

        _presence.Target = 1;
        _scale.Target = FollowTargetScale();
        if (ReducedMotion)
        {
            _presence.Snap();
            _scale.Snap();
        }
        else
        {
            _presence.Reset(0);
            _scale.Reset(0.35);
        }

        RenderFrame(Now, 0);
        EnsureAnimating();
    }

    private double FollowTargetScale() => _state switch
    {
        CompanionCursorState.Listening => ListeningScale,
        CompanionCursorState.Speaking => 0.92,
        _ => FollowScale,
    };

    /// <summary>Occasional sign of life while the mouse rests; stops after a minute.</summary>
    private void MaybeFidget()
    {
        if (_mode != Mode.Following || !_isVisible || _state != CompanionCursorState.Idle || ReducedMotion)
            return;

        var now = Now;
        var still = now - _lastMoveSeconds;
        if (still < IdleFidgetDelaySeconds || still > IdleFidgetStopSeconds || now < _nextFidgetSeconds)
            return;

        switch (s_random.Next(3))
        {
            case 0: _tilt.Kick((s_random.Next(2) == 0 ? -1 : 1) * 260); break; // wiggle
            case 1: _hop.Kick(-170); break;                                    // hop
            default: _scale.Kick(1.6); break;                                  // breath
        }
        _nextFidgetSeconds = now + 5 + s_random.NextDouble() * 4;
        EnsureAnimating();
    }

    // ── Pointing ─────────────────────────────────────────────────────

    /// <summary>
    /// Animates the cursor from the current OS cursor position to <paramref name="targetPoint"/>
    /// on the overlay whose bounds contain the target, showing <paramref name="bubbleText"/> on arrival.
    /// Coordinates are in global physical pixel space and will be converted to overlay-local DIPs.
    /// </summary>
    /// <param name="targetPoint">Target point in global physical desktop pixels.</param>
    /// <param name="overlayBounds">The monitor bounds of the overlay (physical pixels).</param>
    /// <param name="dpiScaleX">DPI scale factor for the monitor (1.0 at 100%, 1.5 at 150%).</param>
    /// <param name="dpiScaleY">DPI scale factor for the monitor (1.0 at 100%, 1.5 at 150%).</param>
    /// <param name="bubbleText">Text to show in the speech bubble (if null/empty, a random phrase is picked).</param>
    /// <param name="returnHome">
    /// After lingering, only the bubble fades and the cursor springs back to the mouse
    /// (once the manager resumes following). False fades the whole cursor out, for when
    /// no follower will take over (gamer mode).
    /// </param>
    public void FlyTo(
        Point targetPoint,
        System.Drawing.Rectangle overlayBounds,
        double dpiScaleX,
        double dpiScaleY,
        string? bubbleText,
        bool pinpointMode = false,
        Action<string>? logger = null,
        Point? startPointOverride = null,
        double? lingerSeconds = null,
        double? fadeOutSeconds = null,
        bool returnHome = true)
    {
        // Cancel any in-progress animation
        StopAllAnimations();
        StopFollowTimer();
        _isPointing = true;
        _returnHome = returnHome;
        _sparkTimer?.Stop();
        _currentLingerSeconds = lingerSeconds ?? LingerSeconds;
        _currentFadeOutSeconds = fadeOutSeconds ?? FadeOutSeconds;

        // Determine start point: current OS cursor position (physical pixels)
        var startGlobalPhysical = startPointOverride ?? GetCursorStartPoint();

        // Convert from physical pixels to overlay-local DIPs:
        // 1. Subtract the physical monitor origin to get monitor-local physical coords
        // 2. Divide by DPI scale to get DIPs
        var startLocal = new Point(
            (startGlobalPhysical.X - overlayBounds.X) / dpiScaleX,
            (startGlobalPhysical.Y - overlayBounds.Y) / dpiScaleY);
        var rawEndLocal = new Point(
            (targetPoint.X - overlayBounds.X) / dpiScaleX,
            (targetPoint.Y - overlayBounds.Y) / dpiScaleY);
        var overlayWidth = overlayBounds.Width / dpiScaleX;
        var overlayHeight = overlayBounds.Height / dpiScaleY;
        var endLocal = ComputePointingDestination(rawEndLocal, overlayWidth, overlayHeight, pinpointMode);

        logger?.Invoke(
            $"[POINT] cursor: startPhysical=({startGlobalPhysical.X:F1},{startGlobalPhysical.Y:F1}) " +
            $"targetPhysical=({targetPoint.X:F1},{targetPoint.Y:F1}) rawTargetLocal=({rawEndLocal.X:F2},{rawEndLocal.Y:F2}) " +
            $"finalLocal=({endLocal.X:F2},{endLocal.Y:F2}) overlayDip={overlayWidth:F2}x{overlayHeight:F2} " +
            $"dpiScale=({dpiScaleX:F3},{dpiScaleY:F3}) pinpoint={pinpointMode}");

        // Compute Bézier arc: P0=start, P2=end, P1=control point (offset upward)
        var dx = endLocal.X - startLocal.X;
        var dy = endLocal.Y - startLocal.Y;
        var distance = Math.Sqrt(dx * dx + dy * dy);

        var arcHeight = ComputeArcHeight(distance);
        _bezierP0 = startLocal;
        _bezierP1 = new Point(
            (startLocal.X + endLocal.X) / 2.0,
            (startLocal.Y + endLocal.Y) / 2.0 - arcHeight);
        _bezierP2 = endLocal;
        _flightDurationSeconds = ComputeFlightDuration(distance);

        // Set bubble text
        if (string.IsNullOrEmpty(bubbleText))
        {
            bubbleText = PointerPhrases[s_random.Next(PointerPhrases.Length)];
        }
        _bubbleText.Text = bubbleText;
        _bubbleBorder.Visibility = Visibility.Collapsed;

        // Take off: the spark (if thinking) turns back into the triangle on the way.
        _mode = Mode.Flying;
        _morph.Target = 0;
        _presence.Target = 1;
        _presence.Snap();
        _scale.Target = 1;
        _scale.Snap();
        _follow.Snap(startLocal);
        _canvas.BeginAnimation(UIElement.OpacityProperty, null);
        _canvas.Visibility = Visibility.Visible;
        _canvas.Opacity = 1.0;
        _isVisible = true;

        _flightStartSeconds = Now;
        RenderFrame(_flightStartSeconds, 0);
        EnsureAnimating();
    }

    private static Point GetCursorStartPoint()
    {
        NativeMethods.GetCursorPos(out var cursorPos);
        return new Point(cursorPos.X + FollowOffsetX, cursorPos.Y + FollowOffsetY);
    }

    /// <summary>Arrival: squash, a tap ripple from the tip, then the bubble.</summary>
    private void Land()
    {
        _mode = Mode.Pointing;
        _follow.Snap(_bezierP2);
        _followTarget = _bezierP2;
        _scale.Target = 1;
        if (!ReducedMotion)
        {
            _scale.Reset(0.78);
            var tip = TriangleMatrix(_bezierP2, RestAngle, 1, 1, 0, 0).Transform(_tipLocal);
            StartRipple(Now, tip, follow: false, startRadius: 3, endRadius: 20, peakOpacity: 0.7, LandingRippleSeconds);
        }
        _triangleGlow.BlurRadius = _lastGlow = BaseGlowRadius;

        ShowBubble();
        StartLinger();
    }

    private void ShowBubble()
    {
        // Settle in: fade up from 92 % scale with a soft ease-out (no bounce).
        _bubbleScale.ScaleX = 0.92;
        _bubbleScale.ScaleY = 0.92;
        _bubbleBorder.Opacity = 0;
        _bubbleBorder.Visibility = Visibility.Visible;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var settle = TimeSpan.FromSeconds(0.28);
        var scaleXAnim = new DoubleAnimation(0.92, 1.0, settle) { EasingFunction = ease };
        var scaleYAnim = scaleXAnim.Clone();
        _bubbleScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleXAnim);
        _bubbleScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleYAnim);
        _bubbleBorder.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, settle) { EasingFunction = ease });

        // Soft glow that settles with it
        var glowBlurAnim = new DoubleAnimation(14, 6, settle) { EasingFunction = ease };
        var glowOpacityAnim = new DoubleAnimation(0.8, 0.5, settle) { EasingFunction = ease };
        _bubbleGlow.BeginAnimation(DropShadowEffect.BlurRadiusProperty, glowBlurAnim);
        _bubbleGlow.BeginAnimation(DropShadowEffect.OpacityProperty, glowOpacityAnim);
    }

    private void StartLinger()
    {
        _lingerTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(_currentLingerSeconds)
        };
        _lingerTimer.Tick += OnLingerComplete;
        _lingerTimer.Start();
    }

    private void OnLingerComplete(object? sender, EventArgs e)
    {
        _lingerTimer!.Stop();
        _lingerTimer.Tick -= OnLingerComplete;
        _lingerTimer = null;

        if (_returnHome)
        {
            // Only the bubble leaves; the cursor itself springs back to the mouse.
            var fade = Math.Min(BubbleFadeSeconds, _currentFadeOutSeconds);
            _bubbleBorder.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(0, TimeSpan.FromSeconds(fade)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
            StartPointingCompletionTimer(fade);
            return;
        }

        // Fade out the entire canvas
        var fadeOut = new DoubleAnimation(1.0, 0.0, TimeSpan.FromSeconds(_currentFadeOutSeconds))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (_, _) => CompletePointing();
        StartPointingCompletionTimer(_currentFadeOutSeconds + 0.1);
        _canvas.BeginAnimation(UIElement.OpacityProperty, fadeOut);
    }

    private void CompletePointing()
    {
        StopPointingCompletionTimer();

        if (!_isPointing)
            return;

        _isPointing = false;
        _bubbleBorder.BeginAnimation(UIElement.OpacityProperty, null);
        _bubbleBorder.Visibility = Visibility.Collapsed;
        _bubbleBorder.Opacity = 1;

        if (_returnHome)
        {
            // Stay where we pointed; StartFollowing (from the manager) pulls us home.
            _mode = Mode.Following;
        }
        else
        {
            _canvas.BeginAnimation(UIElement.OpacityProperty, null);
            _canvas.Visibility = Visibility.Collapsed;
            _canvas.Opacity = 1.0;
            _isVisible = false;
            _mode = Mode.Hidden;
        }

        if (IsThinking) _sparkTimer?.Start();
        PointingCompleted?.Invoke(this, EventArgs.Empty);

        if (_followingRequested && !_followingSuspended)
        {
            EnsureFollowTimer();
            UpdateFollowTarget();
        }
        WakeIfVisible();
    }

    private void StartPointingCompletionTimer(double seconds)
    {
        StopPointingCompletionTimer();
        _pointingCompletionTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(seconds)
        };
        _pointingCompletionTimer.Tick += OnPointingCompletionTimer;
        _pointingCompletionTimer.Start();
    }

    private void StopPointingCompletionTimer()
    {
        if (_pointingCompletionTimer is null)
            return;

        _pointingCompletionTimer.Stop();
        _pointingCompletionTimer.Tick -= OnPointingCompletionTimer;
        _pointingCompletionTimer = null;
    }

    private void OnPointingCompletionTimer(object? sender, EventArgs e) => CompletePointing();

    private void StopAllAnimations()
    {
        if (_lingerTimer != null)
        {
            _lingerTimer.Stop();
            _lingerTimer.Tick -= OnLingerComplete;
            _lingerTimer = null;
        }

        StopPointingCompletionTimer();

        // Clear any WPF storyboard animations
        _canvas.BeginAnimation(UIElement.OpacityProperty, null);
        _bubbleScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _bubbleScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _bubbleBorder.BeginAnimation(UIElement.OpacityProperty, null);
        _bubbleBorder.Opacity = 1;
        _bubbleGlow.BeginAnimation(DropShadowEffect.BlurRadiusProperty, null);
        _bubbleGlow.BeginAnimation(DropShadowEffect.OpacityProperty, null);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopFollowTimer();
        StopAllAnimations();
        StopAnimating();
        StopBadgeHideTimer();
        _sparkTimer?.Stop();
    }

    // ── Frame loop ───────────────────────────────────────────────────

    private void WakeIfVisible()
    {
        if (_isVisible) EnsureAnimating();
    }

    private void EnsureAnimating()
    {
        if (_animating || _disposed) return;
        _animating = true;
        _lastFrameSeconds = Now;
        CompositionTarget.Rendering += OnRendering;
    }

    private void StopAnimating()
    {
        if (!_animating) return;
        _animating = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        var now = Now;
        var dt = Math.Clamp(now - _lastFrameSeconds, 0, 0.05);
        _lastFrameSeconds = now;

        if (_mode == Mode.Following) UpdateFollowTarget();
        if (!_isVisible) { StopAnimating(); return; }

        RenderFrame(now, dt);
        if (!NeedsFrames()) StopAnimating();
    }

    /// <summary>Anything still moving? When not, the loop stops and the overlay costs nothing.</summary>
    private bool NeedsFrames()
    {
        if (!_isVisible) return false;
        if (_mode == Mode.Flying) return true;
        if (_mode == Mode.Following && _state != CompanionCursorState.Idle) return true;
        if (_mode == Mode.Following && !_follow.IsSettled) return true;
        foreach (var ripple in _ripples)
            if (ripple.Active) return true;
        return !(_scale.IsSettled && _tilt.IsSettled && _hop.IsSettled && _morph.IsSettled
                 && _badgeScale.IsSettled && _presence.IsSettled && _level.IsSettled);
    }

    private void RenderFrame(double now, double dt)
    {
        var reduced = ReducedMotion;
        Point pos;
        Vector velocity;
        double angle;
        double flightScale = 1;

        // 1. Where, how fast, which way.
        if (_mode == Mode.Flying)
        {
            var progress = Math.Min((now - _flightStartSeconds) / _flightDurationSeconds, 1.0);
            var t = Smoothstep(progress);
            pos = EvaluateBezier(t);
            var tangent = EvaluateBezierTangent(t);
            // d(pos)/d(time) = B'(t) · smoothstep'(p) / duration
            velocity = tangent * (6 * progress * (1 - progress) / _flightDurationSeconds);
            angle = Math.Atan2(tangent.Y, tangent.X) * (180.0 / Math.PI) + 90.0;
            flightScale = 1.0 + Math.Sin(progress * Math.PI) * FlightSwell;
            if (progress >= 1.0)
            {
                Land();
                pos = _bezierP2;
                velocity = default;
                angle = RestAngle;
                flightScale = 1;
            }
        }
        else if (_mode == Mode.Following)
        {
            _follow.Target = _followTarget;
            if (reduced) _follow.Snap(_followTarget);
            else _follow.Step(dt);
            pos = _follow.Position;
            velocity = _follow.Velocity;
            angle = RestAngle + (reduced ? 0 : CursorFollowMotion.Lean(velocity.X));
        }
        else
        {
            pos = _follow.Position;
            velocity = default;
            angle = RestAngle;
        }

        // 2. State targets.
        var following = _mode == Mode.Following;
        if (_mode == Mode.Following) _scale.Target = FollowTargetScale();
        else if (_mode == Mode.Pointing) _scale.Target = 1;
        _morph.Target = following && IsThinking ? 1 : 0;

        if (reduced)
        {
            _scale.Snap(); _tilt.Snap(); _hop.Snap(); _morph.Snap();
            _badgeScale.Snap(); _presence.Snap(); _level.Snap();
        }
        else
        {
            _scale.Step(dt); _tilt.Step(dt); _hop.Step(dt); _morph.Step(dt);
            _badgeScale.Step(dt); _presence.Step(dt); _level.Step(dt);
        }

        // Faded out after leaving the monitor.
        if (_presence.Target == 0 && _presence.Value < 0.01)
        {
            _canvas.Visibility = Visibility.Collapsed;
            _isVisible = false;
            _mode = Mode.Hidden;
            foreach (var ripple in _ripples) ripple.Stop();
            return;
        }
        _canvas.Opacity = Math.Clamp(_presence.Value, 0, 1);

        var level = Math.Clamp(_level.Value, 0, 1);
        var listening = following && _state == CompanionCursorState.Listening;
        var talk = following && _state == CompanionCursorState.Speaking && !reduced
            ? Math.Pow(Math.Max(0, Math.Sin(now * Math.PI * 2 * 2.2)), 2) * 0.09
            : 0;

        var scale = Math.Max(0, _scale.Value) * flightScale * (1 + talk + (listening ? level * ListeningLevelSwell : 0));
        var morph = _morph.Value;
        var hop = _hop.Value;
        var stretch = reduced ? 1 : CursorFollowMotion.Stretch(velocity.Length);
        var travelDegrees = velocity.LengthSquared > 1 ? Math.Atan2(velocity.Y, velocity.X) * (180 / Math.PI) : 0;

        // 3. Triangle: shrinks and spins away as it turns into the spark.
        var triangleScale = scale * Math.Clamp(1 - morph, 0, 1);
        _triangle.Visibility = triangleScale > 0.01 ? Visibility.Visible : Visibility.Collapsed;
        _triangleTransform.Matrix = TriangleMatrix(pos, angle + _tilt.Value + morph * MorphSpinDegrees,
            triangleScale, stretch, travelDegrees, hop);

        // 4. Spark: grows in spinning the other way, then turns slowly and breathes.
        var sparkScale = Math.Max(0, morph) * (reduced ? 1 : 1 + 0.06 * Math.Sin(now * Math.PI * 2 / 1.6));
        _spark.Visibility = sparkScale > 0.01 ? Visibility.Visible : Visibility.Collapsed;
        if (sparkScale > 0.01)
        {
            var sm = Matrix.Identity;
            var half = SparkBoxSize / 2;
            sm.ScaleAt(sparkScale, sparkScale, half, half);
            sm.RotateAt((1 - morph) * -MorphSpinDegrees + (reduced ? 0 : now * 25 % 360), half, half);
            sm.Translate(pos.X + s_center.X - half, pos.Y + s_center.Y - half + hop);
            _sparkTransform.Matrix = sm;
        }

        // 5. Glow follows energy: flight swell, voice level, speech pulse.
        var glow = BaseGlowRadius + (flightScale - 1) * 20 + (listening ? level * 10 : 0) + talk * 40;
        if (Math.Abs(glow - _lastGlow) > 0.1)
        {
            _triangleGlow.BlurRadius = glow;
            _lastGlow = glow;
        }

        // 6. Step badge rides up-right of the cursor.
        var badge = _badgeScale.Value;
        _badge.Visibility = badge > 0.01 ? Visibility.Visible : Visibility.Collapsed;
        if (badge > 0.01)
        {
            var bm = Matrix.Identity;
            var half = BadgeSize / 2;
            bm.ScaleAt(badge, badge, half, half);
            bm.Translate(pos.X + s_center.X + 9 - half, pos.Y + s_center.Y - 15 - half + hop);
            _badgeTransform.Matrix = bm;
        }

        // 7. Bubble sits below-right of the cursor.
        _bubbleTranslate.X = pos.X + 10;
        _bubbleTranslate.Y = pos.Y + 18;

        // 8. Ripples: the voice pulses out of the cursor while listening.
        var center = new Point(pos.X + s_center.X, pos.Y + s_center.Y + hop);
        if (listening && !reduced && now >= _nextRippleSeconds)
        {
            StartRipple(now, center, follow: true, startRadius: 9, endRadius: 18 + 22 * level, peakOpacity: 0.25 + 0.45 * level, RippleSeconds);
            _nextRippleSeconds = now + 0.75 - 0.3 * level;
        }
        foreach (var ripple in _ripples)
            ripple.Render(now, center);
    }

    /// <summary>
    /// The triangle's transform: scale and rotate about its centre, stretch along the
    /// direction of travel (area-preserving), then move into place.
    /// </summary>
    private static Matrix TriangleMatrix(Point pos, double angle, double scale, double stretch, double travelDegrees, double hop)
    {
        var m = Matrix.Identity;
        m.ScaleAt(scale, scale, s_center.X, s_center.Y);
        m.RotateAt(angle, s_center.X, s_center.Y);
        if (stretch > 1.001)
        {
            m.RotateAt(-travelDegrees, s_center.X, s_center.Y);
            m.ScaleAt(stretch, 1 / stretch, s_center.X, s_center.Y);
            m.RotateAt(travelDegrees, s_center.X, s_center.Y);
        }
        m.Translate(pos.X, pos.Y + hop);
        return m;
    }

    private void StartRipple(double now, Point center, bool follow, double startRadius, double endRadius, double peakOpacity, double seconds)
    {
        // Reuse a free ring, or the oldest one.
        var slot = _ripples[0];
        foreach (var ripple in _ripples)
        {
            if (!ripple.Active) { slot = ripple; break; }
            if (ripple.StartSeconds < slot.StartSeconds) slot = ripple;
        }
        slot.Start(now, center, follow, startRadius, endRadius, peakOpacity, seconds);
        EnsureAnimating();
    }

    /// <summary>One expanding ring; follows the cursor (listening) or stays put (landing tap).</summary>
    private sealed class Ripple(Ellipse shape)
    {
        public Ellipse Shape { get; } = shape;
        public bool Active { get; private set; }
        public double StartSeconds { get; private set; }
        private Point _center;
        private bool _follow;
        private double _r0, _r1, _peak, _duration;

        public void Start(double now, Point center, bool follow, double r0, double r1, double peak, double duration)
        {
            Active = true;
            StartSeconds = now;
            _center = center;
            _follow = follow;
            (_r0, _r1, _peak, _duration) = (r0, r1, peak, duration);
            Shape.Visibility = Visibility.Visible;
        }

        public void Stop()
        {
            Active = false;
            Shape.Visibility = Visibility.Collapsed;
        }

        public void Render(double now, Point cursorCenter)
        {
            if (!Active) return;
            var p = (now - StartSeconds) / _duration;
            if (p >= 1) { Stop(); return; }

            var eased = 1 - Math.Pow(1 - p, 3);
            var r = _r0 + (_r1 - _r0) * eased;
            var c = _follow ? cursorCenter : _center;
            Shape.Width = Shape.Height = 2 * r;
            Canvas.SetLeft(Shape, c.X - r);
            Canvas.SetTop(Shape, c.Y - r);
            Shape.Opacity = _peak * Math.Pow(1 - p, 1.5);
        }
    }

    // ── Math helpers (exposed for tests) ─────────────────────────────

    /// <summary>Smoothstep easing: t² × (3 − 2t).</summary>
    internal static double Smoothstep(double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }

    /// <summary>Evaluates the quadratic Bézier curve at parameter t.</summary>
    internal Point EvaluateBezier(double t)
    {
        var omt = 1.0 - t;
        return new Point(
            omt * omt * _bezierP0.X + 2 * omt * t * _bezierP1.X + t * t * _bezierP2.X,
            omt * omt * _bezierP0.Y + 2 * omt * t * _bezierP1.Y + t * t * _bezierP2.Y);
    }

    /// <summary>Evaluates the tangent (first derivative) of the quadratic Bézier at parameter t.</summary>
    internal Vector EvaluateBezierTangent(double t)
    {
        var omt = 1.0 - t;
        return new Vector(
            2 * omt * (_bezierP1.X - _bezierP0.X) + 2 * t * (_bezierP2.X - _bezierP1.X),
            2 * omt * (_bezierP1.Y - _bezierP0.Y) + 2 * t * (_bezierP2.Y - _bezierP1.Y));
    }

    /// <summary>Flight duration scales with distance: min 0.6 s, max 1.4 s.</summary>
    internal static double ComputeFlightDuration(double distance)
    {
        return Math.Min(Math.Max(distance / 800.0, 0.6), 1.4);
    }

    /// <summary>Arc height for a flight of a given distance.</summary>
    internal static double ComputeArcHeight(double distance)
    {
        return Math.Min(distance * 0.2, 80.0);
    }

    /// <summary>Where the cursor lands for a target: offset so the tip touches it, kept off the edges.</summary>
    internal static Point ComputePointingDestination(Point targetLocal, double overlayWidth, double overlayHeight, bool pinpointMode = false)
    {
        var minX = EdgePadding;
        var minY = EdgePadding;
        var maxX = Math.Max(minX, overlayWidth - EdgePadding);
        var maxY = Math.Max(minY, overlayHeight - EdgePadding);
        var offsetX = pinpointMode ? 0.0 : PointingOffsetX;
        var offsetY = pinpointMode ? 0.0 : PointingOffsetY;

        return new Point(
            Math.Clamp(targetLocal.X + offsetX, minX, maxX),
            Math.Clamp(targetLocal.Y + offsetY, minY, maxY));
    }

    internal static Point ClampFollowPosition(Point local, double overlayWidth, double overlayHeight)
    {
        var minX = EdgePadding;
        var minY = EdgePadding;
        var maxX = Math.Max(minX, overlayWidth - EdgePadding);
        var maxY = Math.Max(minY, overlayHeight - EdgePadding);

        return new Point(
            Math.Clamp(local.X, minX, maxX),
            Math.Clamp(local.Y, minY, maxY));
    }

    /// <summary>
    /// Design renders and tests: shows the follower ending at <paramref name="end"/> after the
    /// mouse moved with <paramref name="mouseVelocity"/> (DIP/s) for <paramref name="seconds"/>
    /// of simulated frames, then <paramref name="holdSeconds"/> more with the mouse still.
    /// </summary>
    internal void PreviewFollow(Point end, Vector mouseVelocity, double seconds, double holdSeconds = 0)
    {
        _mode = Mode.Following;
        _isVisible = true;
        _canvas.Visibility = Visibility.Visible;
        _presence.Target = 1;
        _presence.Snap();
        _scale.Target = FollowTargetScale();
        _scale.Snap();
        _morph.Target = IsThinking ? 1 : 0;
        _morph.Snap();
        _badgeScale.Snap();

        var start = end - mouseVelocity * seconds;
        _follow.Snap(start);
        _followTarget = start;
        var now = 1000.0;
        _nextRippleSeconds = now;
        var moving = (int)Math.Round(seconds * 60);
        var total = moving + (int)Math.Round(holdSeconds * 60);
        for (var i = 1; i <= total; i++)
        {
            _followTarget = start + mouseVelocity * (Math.Min(i, moving) / 60.0);
            now += 1.0 / 60;
            RenderFrame(now, 1.0 / 60);
        }
    }

    /// <summary>Sets the Bézier control points directly (for testing without calling FlyTo).</summary>
    internal void SetBezierPoints(Point p0, Point p1, Point p2)
    {
        _bezierP0 = p0;
        _bezierP1 = p1;
        _bezierP2 = p2;
    }
}
