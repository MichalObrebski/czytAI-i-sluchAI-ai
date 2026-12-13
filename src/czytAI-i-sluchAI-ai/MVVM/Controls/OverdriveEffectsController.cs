using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace czytAI_i_sluchAI_ai.MVVM.Controls;

/// <summary>
/// Renders full-window cyberpunk explosion, shockwave, particle, screen-shake, and power-down
/// animations onto a transparent overlay Canvas when toggling Overdrive mode.
/// </summary>
public sealed class OverdriveEffectsController
{
    private const double EngageDurationSeconds = 1.25;
    private const double PowerDownDurationSeconds = 0.45;
    private const double ThemeSwapTimeSeconds = 0.14;

    private static readonly Color NeonMagenta = Color.FromRgb(0xFF, 0x2A, 0x85);
    private static readonly Color NeonCyan = Color.FromRgb(0x00, 0xF0, 0xFF);
    private static readonly Color NeonViolet = Color.FromRgb(0xA8, 0x55, 0xF7);
    private static readonly Color NeonYellow = Color.FromRgb(0xFF, 0xE6, 0x00);

    private readonly TranslateTransform _shakeTransform;
    private readonly Canvas _fxCanvas;
    private readonly Stopwatch _stopwatch = new();

    private bool _isRunning;
    private bool _isEngageAnimation;
    private bool _themeSwapped;
    private Action? _onThemeSwap;
    private double _lastTickSeconds;
    private double _canvasWidth;
    private double _canvasHeight;
    private double _maxRadius;
    private Point _origin;

    private Rectangle? _flashOverlay;
    private RadialGradientBrush? _flashBrush;
    private Border? _banner;
    private ScaleTransform? _bannerScale;
    private readonly List<ShockwaveRing> _rings = [];
    private readonly List<ParticleItem> _particles = [];

    public OverdriveEffectsController(TranslateTransform shakeTransform, Canvas fxCanvas)
    {
        _shakeTransform = shakeTransform ?? throw new ArgumentNullException(nameof(shakeTransform));
        _fxCanvas = fxCanvas ?? throw new ArgumentNullException(nameof(fxCanvas));
    }

    public void PlayEngageExplosion(Point origin, Action onPeakThemeSwap)
    {
        Stop();

        _canvasWidth = _fxCanvas.ActualWidth > 10 ? _fxCanvas.ActualWidth : 1280;
        _canvasHeight = _fxCanvas.ActualHeight > 10 ? _fxCanvas.ActualHeight : 800;
        _origin = ClampOrigin(origin, _canvasWidth, _canvasHeight);
        _maxRadius = Math.Sqrt((_canvasWidth * _canvasWidth) + (_canvasHeight * _canvasHeight)) * 1.15;

        _onThemeSwap = onPeakThemeSwap;
        _themeSwapped = false;
        _isEngageAnimation = true;
        _lastTickSeconds = 0;

        BuildEngageVisuals();
        StartLoop();
    }

    public void PlayPowerDownPulse(Point origin, Action onThemeRestore)
    {
        Stop();

        _canvasWidth = _fxCanvas.ActualWidth > 10 ? _fxCanvas.ActualWidth : 1280;
        _canvasHeight = _fxCanvas.ActualHeight > 10 ? _fxCanvas.ActualHeight : 800;
        _origin = ClampOrigin(origin, _canvasWidth, _canvasHeight);
        _maxRadius = Math.Sqrt((_canvasWidth * _canvasWidth) + (_canvasHeight * _canvasHeight)) * 0.65;

        _onThemeSwap = onThemeRestore;
        _themeSwapped = false;
        _isEngageAnimation = false;
        _lastTickSeconds = 0;

        BuildPowerDownVisuals();
        StartLoop();
    }

    public void Stop()
    {
        if (_isRunning)
        {
            CompositionTarget.Rendering -= OnRendering;
            _isRunning = false;
        }

        _stopwatch.Stop();
        _rings.Clear();
        _particles.Clear();
        _flashOverlay = null;
        _flashBrush = null;
        _banner = null;
        _bannerScale = null;
        _onThemeSwap = null;
        _fxCanvas.Children.Clear();
        _shakeTransform.X = 0;
        _shakeTransform.Y = 0;
    }

    private void StartLoop()
    {
        _isRunning = true;
        _stopwatch.Restart();
        CompositionTarget.Rendering += OnRendering;
    }

    private void BuildEngageVisuals()
    {
        // 1. Full-window radial flash
        double relX = Math.Clamp(_origin.X / _canvasWidth, 0.0, 1.0);
        double relY = Math.Clamp(_origin.Y / _canvasHeight, 0.0, 1.0);
        _flashBrush = new RadialGradientBrush
        {
            Center = new Point(relX, relY),
            GradientOrigin = new Point(relX, relY),
            RadiusX = 0.05,
            RadiusY = 0.05,
            GradientStops =
            {
                new GradientStop(Colors.White, 0.0),
                new GradientStop(NeonCyan, 0.25),
                new GradientStop(NeonMagenta, 0.62),
                new GradientStop(Color.FromArgb(0, 0xFF, 0x2A, 0x85), 1.0)
            }
        };

        _flashOverlay = new Rectangle
        {
            Width = _canvasWidth,
            Height = _canvasHeight,
            Fill = _flashBrush,
            Opacity = 0.85,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(_flashOverlay, 0);
        Canvas.SetTop(_flashOverlay, 0);
        _fxCanvas.Children.Add(_flashOverlay);

        // 2. Three concentric neon shockwave rings
        AddShockwaveRing(NeonMagenta, delaySeconds: 0.0, durationSeconds: 0.72, startThickness: 7.0);
        AddShockwaveRing(NeonCyan, delaySeconds: 0.065, durationSeconds: 0.76, startThickness: 5.5);
        AddShockwaveRing(NeonViolet, delaySeconds: 0.13, durationSeconds: 0.80, startThickness: 4.5);

        // 3. 56 glowing neon sparks & directional streak shards
        Color[] palette = [NeonMagenta, NeonCyan, NeonViolet, NeonYellow, Colors.White];
        for (int i = 0; i < 56; i++)
        {
            bool isStreak = (i % 3) != 0;
            Color color = palette[i % palette.Length];
            var brush = new SolidColorBrush(color);

            double angle = Random.Shared.NextDouble() * Math.PI * 2.0;
            double speed = 380.0 + Random.Shared.NextDouble() * 1070.0;
            double life = 0.62 + Random.Shared.NextDouble() * 0.45;
            double size = isStreak ? (8.0 + Random.Shared.NextDouble() * 16.0) : (4.0 + Random.Shared.NextDouble() * 7.0);

            FrameworkElement shape;
            if (isStreak)
            {
                double thickness = 2.0 + Random.Shared.NextDouble() * 2.6;
                var rect = new Rectangle
                {
                    Width = size,
                    Height = thickness,
                    RadiusX = thickness / 2.0,
                    RadiusY = thickness / 2.0,
                    Fill = brush,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    IsHitTestVisible = false
                };
                shape = rect;
            }
            else
            {
                shape = new Ellipse
                {
                    Width = size,
                    Height = size,
                    Fill = brush,
                    IsHitTestVisible = false
                };
            }

            if ((i % 4) == 0)
            {
                shape.Effect = new DropShadowEffect
                {
                    Color = color,
                    BlurRadius = 10,
                    ShadowDepth = 0,
                    Opacity = 0.9
                };
            }

            var scale = new ScaleTransform(1.0, 1.0);
            var rotate = new RotateTransform(angle * 180.0 / Math.PI);
            var group = new TransformGroup();
            group.Children.Add(scale);
            if (isStreak)
            {
                group.Children.Add(rotate);
            }

            shape.RenderTransform = group;
            _fxCanvas.Children.Add(shape);

            _particles.Add(new ParticleItem(
                shape,
                scale,
                rotate,
                _origin.X,
                _origin.Y,
                Math.Cos(angle) * speed,
                Math.Sin(angle) * speed,
                Drag: 2.8 + Random.Shared.NextDouble() * 1.4,
                Gravity: 140.0 + Random.Shared.NextDouble() * 120.0,
                Lifetime: life,
                HalfWidth: size / 2.0,
                HalfHeight: isStreak ? 2.0 : size / 2.0));
        }

        // 4. Centered kinetic cyberpunk banner
        _bannerScale = new ScaleTransform(0.45, 0.45);
        var bannerBorderBrush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0),
            GradientStops =
            {
                new GradientStop(NeonMagenta, 0.0),
                new GradientStop(NeonCyan, 1.0)
            }
        };

        var titleText = new TextBlock
        {
            Text = "OVERDRIVE MODE",
            FontSize = 26,
            FontWeight = FontWeights.ExtraBold,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var subtitleText = new TextBlock
        {
            Text = "AI SOUNDTRACK ENGAGED",
            FontSize = 11.5,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(NeonCyan),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 3, 0, 0)
        };

        var stack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { titleText, subtitleText }
        };

        _banner = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xDC, 0x09, 0x08, 0x12)),
            BorderBrush = bannerBorderBrush,
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(28, 14, 28, 14),
            Child = stack,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _bannerScale,
            Opacity = 0.0,
            IsHitTestVisible = false,
            Effect = new DropShadowEffect
            {
                Color = NeonMagenta,
                BlurRadius = 24,
                ShadowDepth = 0,
                Opacity = 0.9
            }
        };

        _fxCanvas.Children.Add(_banner);
        _banner.Measure(new Size(_canvasWidth, _canvasHeight));
        Size desired = _banner.DesiredSize;
        Canvas.SetLeft(_banner, (_canvasWidth - desired.Width) / 2.0);
        Canvas.SetTop(_banner, (_canvasHeight - desired.Height) / 2.0);
    }

    private void BuildPowerDownVisuals()
    {
        AddShockwaveRing(NeonCyan, delaySeconds: 0.0, durationSeconds: 0.38, startThickness: 4.5, inward: true);
        AddShockwaveRing(NeonMagenta, delaySeconds: 0.05, durationSeconds: 0.40, startThickness: 4.0, inward: true);

        Color[] palette = [NeonCyan, NeonMagenta, NeonViolet];
        for (int i = 0; i < 18; i++)
        {
            Color color = palette[i % palette.Length];
            double angle = (i / 18.0) * Math.PI * 2.0 + Random.Shared.NextDouble() * 0.25;
            double startDist = 90.0 + Random.Shared.NextDouble() * 140.0;
            double startX = _origin.X + Math.Cos(angle) * startDist;
            double startY = _origin.Y + Math.Sin(angle) * startDist;
            double speed = startDist / 0.36;

            var dot = new Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = new SolidColorBrush(color),
                IsHitTestVisible = false,
                RenderTransformOrigin = new Point(0.5, 0.5)
            };
            var scale = new ScaleTransform(1.0, 1.0);
            dot.RenderTransform = scale;
            _fxCanvas.Children.Add(dot);

            _particles.Add(new ParticleItem(
                dot,
                scale,
                null,
                startX,
                startY,
                -Math.Cos(angle) * speed,
                -Math.Sin(angle) * speed,
                Drag: 0.0,
                Gravity: 0.0,
                Lifetime: 0.38,
                HalfWidth: 3.0,
                HalfHeight: 3.0));
        }
    }

    private void AddShockwaveRing(
        Color color,
        double delaySeconds,
        double durationSeconds,
        double startThickness,
        bool inward = false)
    {
        var ellipse = new Ellipse
        {
            Width = 10,
            Height = 10,
            Stroke = new SolidColorBrush(color),
            StrokeThickness = startThickness,
            Opacity = 0.0,
            IsHitTestVisible = false,
            Effect = new DropShadowEffect
            {
                Color = color,
                BlurRadius = 16,
                ShadowDepth = 0,
                Opacity = 0.9
            }
        };

        _fxCanvas.Children.Add(ellipse);
        _rings.Add(new ShockwaveRing(ellipse, delaySeconds, durationSeconds, startThickness, inward));
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        double elapsed = _stopwatch.Elapsed.TotalSeconds;
        double dt = Math.Clamp(elapsed - _lastTickSeconds, 0.0, 0.05);
        _lastTickSeconds = elapsed;

        if (!_themeSwapped && elapsed >= ThemeSwapTimeSeconds)
        {
            _themeSwapped = true;
            _onThemeSwap?.Invoke();
        }

        UpdateRings(elapsed);
        UpdateParticles(elapsed, dt);

        if (_isEngageAnimation)
        {
            UpdateFlash(elapsed);
            UpdateScreenShake(elapsed);
            UpdateBanner(elapsed);

            if (elapsed >= EngageDurationSeconds)
            {
                Stop();
            }
        }
        else if (elapsed >= PowerDownDurationSeconds)
        {
            Stop();
        }
    }

    private void UpdateFlash(double elapsed)
    {
        if (_flashOverlay is null || _flashBrush is null)
        {
            return;
        }

        double progress = Math.Clamp(elapsed / 0.42, 0.0, 1.0);
        double eased = EaseOutCubic(progress);
        double radius = 0.06 + eased * 1.45;
        _flashBrush.RadiusX = radius;
        _flashBrush.RadiusY = radius;
        _flashOverlay.Opacity = Math.Max(0.0, 0.85 * (1.0 - progress) * (1.0 - progress));
    }

    private void UpdateRings(double elapsed)
    {
        foreach (ShockwaveRing ring in _rings)
        {
            double local = elapsed - ring.DelaySeconds;
            if (local < 0 || local > ring.DurationSeconds)
            {
                ring.Ellipse.Opacity = 0.0;
                continue;
            }

            double t = Math.Clamp(local / ring.DurationSeconds, 0.0, 1.0);
            double eased = ring.Inward ? 1.0 - EaseOutCubic(t) : EaseOutCubic(t);
            double radius = Math.Max(4.0, eased * _maxRadius);
            double diameter = radius * 2.0;

            ring.Ellipse.Width = diameter;
            ring.Ellipse.Height = diameter;
            ring.Ellipse.StrokeThickness = Math.Max(1.0, ring.StartThickness * (1.0 - t * 0.78));
            ring.Ellipse.Opacity = ring.Inward
                ? Math.Sin(t * Math.PI) * 0.9
                : Math.Max(0.0, (1.0 - t) * 0.95);

            Canvas.SetLeft(ring.Ellipse, _origin.X - radius);
            Canvas.SetTop(ring.Ellipse, _origin.Y - radius);
        }
    }

    private void UpdateParticles(double elapsed, double dt)
    {
        foreach (ParticleItem p in _particles)
        {
            if (elapsed >= p.Lifetime)
            {
                p.Shape.Opacity = 0.0;
                continue;
            }

            if (p.Drag > 0)
            {
                double damping = Math.Exp(-p.Drag * dt);
                p.Vx *= damping;
                p.Vy = (p.Vy + p.Gravity * dt) * damping;
            }

            p.X += p.Vx * dt;
            p.Y += p.Vy * dt;

            double lifeT = Math.Clamp(elapsed / p.Lifetime, 0.0, 1.0);
            double scale = Math.Max(0.15, 1.0 - lifeT * 0.72);
            p.Scale.ScaleX = scale;
            p.Scale.ScaleY = scale;
            p.Shape.Opacity = Math.Max(0.0, 1.0 - (lifeT * lifeT));

            Canvas.SetLeft(p.Shape, p.X - p.HalfWidth);
            Canvas.SetTop(p.Shape, p.Y - p.HalfHeight);
        }
    }

    private void UpdateScreenShake(double elapsed)
    {
        if (elapsed < 0.04 || elapsed > 0.24)
        {
            _shakeTransform.X = 0;
            _shakeTransform.Y = 0;
            return;
        }

        double progress = (elapsed - 0.04) / 0.20;
        double amplitude = 7.0 * (1.0 - progress);
        _shakeTransform.X = (Random.Shared.NextDouble() * 2.0 - 1.0) * amplitude;
        _shakeTransform.Y = (Random.Shared.NextDouble() * 2.0 - 1.0) * amplitude;
    }

    private void UpdateBanner(double elapsed)
    {
        if (_banner is null || _bannerScale is null)
        {
            return;
        }

        if (elapsed < 0.06 || elapsed > 1.12)
        {
            _banner.Opacity = 0.0;
            return;
        }

        if (elapsed < 0.24)
        {
            double t = (elapsed - 0.06) / 0.18;
            double scale = 0.45 + 0.55 * EaseOutBack(t);
            _bannerScale.ScaleX = scale;
            _bannerScale.ScaleY = scale;
            _banner.Opacity = Math.Clamp(t * 1.4, 0.0, 1.0);
        }
        else if (elapsed <= 0.78)
        {
            _bannerScale.ScaleX = 1.0;
            _bannerScale.ScaleY = 1.0;
            _banner.Opacity = 1.0;
        }
        else
        {
            double t = Math.Clamp((elapsed - 0.78) / 0.32, 0.0, 1.0);
            double scale = 1.0 + 0.12 * EaseOutCubic(t);
            _bannerScale.ScaleX = scale;
            _bannerScale.ScaleY = scale;
            _banner.Opacity = Math.Max(0.0, 1.0 - t);
        }
    }

    private static Point ClampOrigin(Point origin, double width, double height) =>
        new(Math.Clamp(origin.X, 0, width), Math.Clamp(origin.Y, 0, height));

    private static double EaseOutCubic(double t)
    {
        double inv = 1.0 - Math.Clamp(t, 0.0, 1.0);
        return 1.0 - inv * inv * inv;
    }

    private static double EaseOutBack(double t)
    {
        const double c1 = 1.70158;
        const double c3 = c1 + 1.0;
        double x = Math.Clamp(t, 0.0, 1.0) - 1.0;
        return 1.0 + c3 * x * x * x + c1 * x * x;
    }

    private sealed record ShockwaveRing(
        Ellipse Ellipse,
        double DelaySeconds,
        double DurationSeconds,
        double StartThickness,
        bool Inward);

    private sealed class ParticleItem(
        FrameworkElement shape,
        ScaleTransform scale,
        RotateTransform? rotate,
        double x,
        double y,
        double vx,
        double vy,
        double Drag,
        double Gravity,
        double Lifetime,
        double HalfWidth,
        double HalfHeight)
    {
        public FrameworkElement Shape { get; } = shape;
        public ScaleTransform Scale { get; } = scale;
        public RotateTransform? Rotate { get; } = rotate;
        public double X { get; set; } = x;
        public double Y { get; set; } = y;
        public double Vx { get; set; } = vx;
        public double Vy { get; set; } = vy;
        public double Drag { get; } = Drag;
        public double Gravity { get; } = Gravity;
        public double Lifetime { get; } = Lifetime;
        public double HalfWidth { get; } = HalfWidth;
        public double HalfHeight { get; } = HalfHeight;
    }
}
