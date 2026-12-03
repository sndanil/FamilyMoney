using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace FamilyMoney.Behaviours;

public sealed class SmoothScrollBehavior
{
    private const double PixelsPerWheelDelta = 50;
    private static readonly TimeSpan AnimationDuration = TimeSpan.FromMilliseconds(180);
    private static readonly ConditionalWeakTable<ScrollViewer, ScrollAnimation> Animations = new();

    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<SmoothScrollBehavior, Window, bool>("IsEnabled");

    static SmoothScrollBehavior()
    {
        IsEnabledProperty.Changed.AddClassHandler<Window>(OnIsEnabledChanged);
    }

    public static bool GetIsEnabled(Window window) => window.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(Window window, bool value) => window.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(Window window, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.GetNewValue<bool>())
        {
            window.AddHandler(
                InputElement.PointerWheelChangedEvent,
                OnPointerWheelChanged,
                RoutingStrategies.Tunnel);
        }
        else
        {
            window.RemoveHandler(InputElement.PointerWheelChangedEvent, OnPointerWheelChanged);
        }
    }

    private static void OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (e.Handled || sender is not Window)
        {
            return;
        }

        for (var visual = e.Source as Visual; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is ScrollViewer viewer && TryScroll(viewer, e))
            {
                e.Handled = true;
                return;
            }
        }
    }

    private static bool TryScroll(ScrollViewer viewer, PointerWheelEventArgs e)
    {
        var delta = e.Delta;
        if (e.KeyModifiers == KeyModifiers.Shift && Math.Abs(delta.X) < 0.001)
        {
            delta = new Vector(delta.Y, delta.X);
        }
        else if (viewer.FlowDirection == Avalonia.Media.FlowDirection.RightToLeft)
        {
            delta = new Vector(-delta.X, delta.Y);
        }

        var animation = Animations.GetValue(viewer, static scrollViewer => new ScrollAnimation(scrollViewer));
        var target = animation.Target;
        var maximum = viewer.ScrollBarMaximum;
        var verticalFactor = GetWheelFactor(viewer.SmallChange.Height);
        var horizontalFactor = GetWheelFactor(viewer.SmallChange.Width);

        var targetX = maximum.X <= 0
            ? target.X
            : Clamp(target.X - delta.X * horizontalFactor, 0, maximum.X);
        var targetY = maximum.Y <= 0
            ? target.Y
            : Clamp(target.Y - delta.Y * verticalFactor, 0, maximum.Y);

        if (Math.Abs(targetX - target.X) < 0.001
            && Math.Abs(targetY - target.Y) < 0.001)
        {
            return false;
        }

        animation.ScrollTo(new Vector(targetX, targetY));
        return true;
    }

    private static double GetWheelFactor(double logicalScrollSize)
    {
        // ScrollViewer reports 16 for physical scrolling; logical item-based lists
        // report their own scroll size, which the native wheel handler uses directly.
        return Math.Abs(logicalScrollSize - 16) < 0.001
            ? PixelsPerWheelDelta
            : logicalScrollSize;
    }

    private static double Clamp(double value, double minimum, double maximum) =>
        Math.Min(Math.Max(value, minimum), maximum);

    private sealed class ScrollAnimation
    {
        private readonly ScrollViewer _viewer;
        private readonly DispatcherTimer _timer;
        private readonly Stopwatch _clock = new();
        private Vector _start;
        private Vector _target;

        public ScrollAnimation(ScrollViewer viewer)
        {
            _viewer = viewer;
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _timer.Tick += OnTick;
        }

        public Vector Target => _timer.IsEnabled ? _target : _viewer.Offset;

        public void ScrollTo(Vector target)
        {
            if (_timer.IsEnabled)
            {
                _target = target;
                return;
            }

            _start = _viewer.Offset;
            _target = target;
            _clock.Restart();
            _timer.Start();
        }

        private void OnTick(object? sender, EventArgs e)
        {
            var progress = _clock.Elapsed.TotalMilliseconds / AnimationDuration.TotalMilliseconds;
            if (progress >= 1)
            {
                _viewer.SetCurrentValue(ScrollViewer.OffsetProperty, _target);
                _timer.Stop();
                _clock.Stop();
                return;
            }

            var easedProgress = 1 - Math.Pow(1 - progress, 3);
            var offset = _start + (_target - _start) * easedProgress;
            _viewer.SetCurrentValue(ScrollViewer.OffsetProperty, offset);
        }
    }
}
