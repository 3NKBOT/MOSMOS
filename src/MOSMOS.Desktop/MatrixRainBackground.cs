using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MOSMOS.Desktop;

/// <summary>How the matrix-rain background should be presented for the current settings.</summary>
public enum MatrixRainRenderMode
{
    /// <summary>Not the hacker theme, or the chat background pattern is turned off.</summary>
    Hidden,

    /// <summary>Hacker theme with reduced motion: render one deterministic still frame.</summary>
    Static,

    /// <summary>Hacker theme with motion enabled: animate the falling binary columns.</summary>
    Animated,
}

/// <summary>
/// Procedural black-and-green binary rain background for the Hacker theme. It draws vertical streams of
/// 0/1 glyphs scrolling down the chat surface with glowing bright heads, matching the matrix wallpaper
/// without shipping or decoding an image asset. Rendering is limited to the Hacker theme when the chat
/// background pattern is enabled, and freezing to a still frame when reduced motion is enabled.
/// </summary>
public sealed class MatrixRainBackground : FrameworkElement
{
    public const string HackerThemeId = "hacker";

    private const double ColumnSpacing = 26;
    private const double CellWidth = 20;
    private const double CellHeight = 24;
    private const double RowHeight = 22;
    private const double FrameSeconds = 1.0 / 24.0;
    private const double StaticTimeSeconds = 11.0;

    public static readonly DependencyProperty ThemeIdProperty = DependencyProperty.Register(
        nameof(ThemeId),
        typeof(string),
        typeof(MatrixRainBackground),
        new FrameworkPropertyMetadata(
            "forge",
            FrameworkPropertyMetadataOptions.AffectsRender,
            OnVisualPropertyChanged));

    public static readonly DependencyProperty PatternEnabledProperty = DependencyProperty.Register(
        nameof(PatternEnabled),
        typeof(bool),
        typeof(MatrixRainBackground),
        new FrameworkPropertyMetadata(
            false,
            FrameworkPropertyMetadataOptions.AffectsRender,
            OnVisualPropertyChanged));

    public static readonly DependencyProperty ReducedMotionProperty = DependencyProperty.Register(
        nameof(ReducedMotion),
        typeof(bool),
        typeof(MatrixRainBackground),
        new FrameworkPropertyMetadata(
            false,
            FrameworkPropertyMetadataOptions.AffectsRender,
            OnVisualPropertyChanged));

    private readonly DispatcherTimer _timer;
    private readonly List<RainColumn> _columns = [];
    private ImageSource[,,]? _glyphs;
    private Brush? _backgroundBrush;
    private Brush? _glowBrush;
    private Brush? _scrimBrush;
    private double _elapsedSeconds;
    private bool _loaded;

    public MatrixRainBackground()
    {
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        _timer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(FrameSeconds),
        };
        _timer.Tick += OnTick;
    }

    public string ThemeId
    {
        get => (string)GetValue(ThemeIdProperty);
        set => SetValue(ThemeIdProperty, value);
    }

    public bool PatternEnabled
    {
        get => (bool)GetValue(PatternEnabledProperty);
        set => SetValue(PatternEnabledProperty, value);
    }

    public bool ReducedMotion
    {
        get => (bool)GetValue(ReducedMotionProperty);
        set => SetValue(ReducedMotionProperty, value);
    }

    public MatrixRainRenderMode RenderMode => ResolveRenderMode(ThemeId, PatternEnabled, ReducedMotion);

    /// <summary>
    /// Resolves the rendering state from the active theme, wallpaper toggle and reduced-motion setting.
    /// Only the hacker theme with the chat background pattern enabled is ever rendered; reduced motion
    /// keeps the same wallpaper as a still frame.
    /// </summary>
    public static MatrixRainRenderMode ResolveRenderMode(string? themeId, bool patternEnabled, bool reducedMotion)
    {
        if (!patternEnabled || !string.Equals(themeId, HackerThemeId, StringComparison.OrdinalIgnoreCase))
        {
            return MatrixRainRenderMode.Hidden;
        }

        return reducedMotion ? MatrixRainRenderMode.Static : MatrixRainRenderMode.Animated;
    }

    private static void OnVisualPropertyChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs args)
    {
        if (dependencyObject is MatrixRainBackground background)
        {
            background.UpdateAnimationState();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        UpdateAnimationState();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _loaded = false;
        _timer.Stop();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (RenderMode != MatrixRainRenderMode.Animated)
        {
            _timer.Stop();
            return;
        }

        _elapsedSeconds += FrameSeconds;
        InvalidateVisual();
    }

    private void UpdateAnimationState()
    {
        var mode = RenderMode;
        if (mode == MatrixRainRenderMode.Animated && _loaded)
        {
            if (!_timer.IsEnabled)
            {
                _timer.Start();
            }

            InvalidateVisual();
            return;
        }

        if (_timer.IsEnabled)
        {
            _timer.Stop();
        }

        if (mode == MatrixRainRenderMode.Static)
        {
            _elapsedSeconds = StaticTimeSeconds;
        }

        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var mode = RenderMode;
        if (mode == MatrixRainRenderMode.Hidden)
        {
            return;
        }

        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        EnsureResources();
        var background = _backgroundBrush;
        var glow = _glowBrush;
        var scrim = _scrimBrush;
        var glyphs = _glyphs;
        if (background is null || glow is null || scrim is null || glyphs is null)
        {
            return;
        }

        drawingContext.DrawRectangle(background, null, new Rect(0, 0, width, height));
        EnsureColumns(width);

        var time = mode == MatrixRainRenderMode.Static ? StaticTimeSeconds : _elapsedSeconds;
        var visibleRows = (int)Math.Ceiling(height / RowHeight) + 1;

        for (var columnIndex = 0; columnIndex < _columns.Count; columnIndex++)
        {
            var column = _columns[columnIndex];
            if (column.X > width + CellWidth)
            {
                continue;
            }

            DrawAmbientColumn(drawingContext, glyphs, column, columnIndex, visibleRows);

            var trailPixels = column.TrailLength * RowHeight;
            var gapPixels = column.GapRows * RowHeight;
            var period = height + (2 * trailPixels) + gapPixels;
            if (period <= 0)
            {
                continue;
            }

            var absoluteTravel = (column.Phase * period) + (time * column.Speed);
            var travel = absoluteTravel % period;
            if (travel < 0)
            {
                travel += period;
            }

            var headY = travel - trailPixels;
            var cycle = (int)(Math.Floor(absoluteTravel / period) % int.MaxValue);

            if (column.IsHero && headY > -40 && headY < height + 40)
            {
                var center = new Point(column.X + (CellWidth / 2), headY + (CellHeight / 2));
                drawingContext.PushOpacity(Math.Min(1.0, 0.42 * column.Brightness));
                drawingContext.DrawEllipse(glow, null, center, 42, 42);
                drawingContext.Pop();
                drawingContext.PushOpacity(Math.Min(1.0, 0.58 * column.Brightness));
                drawingContext.DrawEllipse(glow, null, center, 18, 18);
                drawingContext.Pop();
            }

            for (var trailIndex = 0; trailIndex < column.TrailLength; trailIndex++)
            {
                var y = headY - (trailIndex * RowHeight);
                if (y < -CellHeight || y > height)
                {
                    continue;
                }

                var isHead = trailIndex == 0;
                double alpha;
                if (isHead)
                {
                    alpha = column.IsHero ? 1.0 : Math.Min(0.78, column.Brightness + 0.15);
                }
                else
                {
                    var fade = 1.0 - ((double)trailIndex / column.TrailLength);
                    alpha = column.Brightness * Math.Pow(fade, 1.7);
                }

                var bucket = (int)Math.Round(Math.Clamp(alpha, 0.0, 1.0) * 15.0);
                if (bucket <= 0)
                {
                    continue;
                }

                var bit = (int)(Hash(columnIndex, trailIndex, cycle) & 1u);
                var style = isHead && column.IsHero ? 1 : 0;
                var sprite = glyphs[bit, bucket, style];
                drawingContext.DrawImage(sprite, new Rect(column.X, y, CellWidth, CellHeight));
            }
        }

        // Keep the rain visible as a texture while darkening the reading column so foreground text stays crisp.
        drawingContext.DrawRectangle(scrim, null, new Rect(0, 0, width, height));
    }

    private void DrawAmbientColumn(
        DrawingContext drawingContext,
        ImageSource[,,] glyphs,
        RainColumn column,
        int columnIndex,
        int visibleRows)
    {
        for (var row = 0; row < visibleRows; row++)
        {
            var hash = Hash(columnIndex, row, 0x51);
            if (hash % 100u >= 50u)
            {
                continue;
            }

            var variance = 0.45 + (((hash >> 8) & 0xFFu) / 255.0);
            var alpha = column.Brightness * 0.28 * variance;
            var bucket = (int)Math.Round(Math.Clamp(alpha, 0.0, 1.0) * 15.0);
            if (bucket <= 0)
            {
                continue;
            }

            var bit = (int)((hash >> 16) & 1u);
            var sprite = glyphs[bit, bucket, 0];
            drawingContext.DrawImage(sprite, new Rect(column.X, row * RowHeight, CellWidth, CellHeight));
        }
    }

    private void EnsureColumns(double width)
    {
        var needed = Math.Max(1, (int)Math.Ceiling(width / ColumnSpacing) + 1);
        if (_columns.Count == needed)
        {
            return;
        }

        _columns.Clear();
        var random = new Random(0x4D415452);
        for (var index = 0; index < needed; index++)
        {
            var jitter = (random.NextDouble() - 0.5) * 8.0;
            var isHero = random.NextDouble() < 0.16;
            var brightness = isHero
                ? 0.82 + (random.NextDouble() * 0.14)
                : 0.26 + (random.NextDouble() * 0.26);
            var speed = 24.0 + (random.NextDouble() * 40.0);
            var trailLength = random.Next(12, 29);
            var gapRows = 1.0 + (random.NextDouble() * 4.0);
            var phase = random.NextDouble();
            _columns.Add(new RainColumn(
                (index * ColumnSpacing) + (ColumnSpacing / 2) + jitter,
                speed,
                phase,
                trailLength,
                gapRows,
                brightness,
                isHero));
        }
    }

    private void EnsureResources()
    {
        _backgroundBrush ??= CreateBackgroundBrush();
        _glowBrush ??= CreateGlowBrush();
        _scrimBrush ??= CreateScrimBrush();
        _glyphs ??= CreateGlyphSprites();
    }

    private static Brush CreateScrimBrush()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
        };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x66, 0, 0, 0), 0.0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x8A, 0, 0, 0), 0.35));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x8A, 0, 0, 0), 0.70));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x66, 0, 0, 0), 1.0));
        brush.Freeze();
        return brush;
    }

    private static Brush CreateBackgroundBrush()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
        };
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0, 0, 0), 0.0));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0, 16, 7), 0.55));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0, 1, 0), 1.0));
        brush.Freeze();
        return brush;
    }

    private static Brush CreateGlowBrush()
    {
        var brush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5,
        };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x70, 0x3A, 0xFF, 0x6E), 0.0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x30, 0x18, 0xE8, 0x4E), 0.42));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0x00, 0x80, 0x24), 1.0));
        brush.Freeze();
        return brush;
    }

    private static ImageSource[,,] CreateGlyphSprites()
    {
        var glyphs = new ImageSource[2, 16, 2];
        var typeface = new Typeface(
            new FontFamily("Consolas, Courier New"),
            FontStyles.Normal,
            FontWeights.Bold,
            FontStretches.Normal);
        const double fontSize = 16.5;
        var pixelWidth = (int)CellWidth;
        var pixelHeight = (int)CellHeight;

        for (var bitIndex = 0; bitIndex < 2; bitIndex++)
        {
            var character = bitIndex == 0 ? "0" : "1";
            for (var bucket = 1; bucket < 16; bucket++)
            {
                var alpha = (byte)(bucket * 17);
                for (var style = 0; style < 2; style++)
                {
                    var color = style == 1
                        ? Color.FromArgb(alpha, 0xC4, 0xFF, 0xD6)
                        : Color.FromArgb(alpha, 0x22, 0xE6, 0x58);
                    var brush = new SolidColorBrush(color);
                    brush.Freeze();
                    var text = new FormattedText(
                        character,
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        typeface,
                        fontSize,
                        brush,
                        1.0);
                    var visual = new DrawingVisual();
                    using (var context = visual.RenderOpen())
                    {
                        var x = (CellWidth - text.Width) / 2;
                        var y = (CellHeight - text.Height) / 2;
                        context.DrawText(text, new Point(x, y));
                    }

                    var bitmap = new RenderTargetBitmap(pixelWidth, pixelHeight, 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(visual);
                    bitmap.Freeze();
                    glyphs[bitIndex, bucket, style] = bitmap;
                }
            }
        }

        return glyphs;
    }

    internal static uint Hash(int column, int row, int seed)
    {
        unchecked
        {
            var hash = ((uint)column * 374761393u)
                + ((uint)row * 668265263u)
                + ((uint)seed * 2147483647u)
                + 0x9E3779B9u;
            hash ^= hash >> 13;
            hash *= 1274126177u;
            hash ^= hash >> 16;
            return hash;
        }
    }

    private readonly record struct RainColumn(
        double X,
        double Speed,
        double Phase,
        int TrailLength,
        double GapRows,
        double Brightness,
        bool IsHero);
}
