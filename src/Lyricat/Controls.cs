using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LyricsStatus.Services;

namespace LyricsStatus;

// Falling seasonal shapes, drawn by one element at 30 fps.
public sealed class ParticleLayer : FrameworkElement
{
    sealed class Dot { public double X, Y, Speed, Sway, Phase, Size, Angle; }

    readonly List<Dot> _dots = [];
    TimeSpan _last;
    bool _running;
    Particle _kind;

    public ParticleLayer() => IsHitTestVisible = false;

    public void Start(Particle kind, int count = 26)
    {
        Stop();
        _kind = kind;
        for (var i = 0; i < count; i++) _dots.Add(Spawn(Random.Shared.NextDouble()));
        _running = true;
        CompositionTarget.Rendering += Frame;
    }

    public void Stop()
    {
        if (_running) CompositionTarget.Rendering -= Frame;
        _running = false;
        _dots.Clear();
        InvalidateVisual();
    }

    static Dot Spawn(double height) => new()
    {
        X = Random.Shared.NextDouble(), Y = height - 0.1,
        Speed = 0.03 + Random.Shared.NextDouble() * 0.05, Sway = 6 + Random.Shared.NextDouble() * 14,
        Phase = Random.Shared.NextDouble() * 6.28, Size = 1.6 + Random.Shared.NextDouble() * 2.4,
    };

    void Frame(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        var dt = (now - _last).TotalSeconds;
        if (dt < 0.033 || !IsVisible) return;
        _last = now;
        dt = Math.Min(dt, 0.1);
        for (var i = 0; i < _dots.Count; i++)
        {
            var d = _dots[i];
            d.Y += d.Speed * dt;
            d.Phase += dt * 1.3;
            d.Angle += dt * 40;
            if (d.Y > 1.05) _dots[i] = Spawn(0);
        }
        InvalidateVisual();
    }

    static Brush Paint(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(140, r, g, b));
        brush.Freeze();
        return brush;
    }

    static readonly Brush SnowPaint = Paint(196, 210, 255), SakuraPaint = Paint(255, 168, 200), StarPaint = Paint(255, 214, 110),
        LeafPaint = Paint(224, 140, 64), BatPaint = Paint(130, 90, 190), HeartPaint = Paint(255, 110, 150), FlowerPaint = Paint(255, 140, 190);

    static readonly Geometry Star = Frozen("M0,-4 L1,-1 4,0 1,1 0,4 -1,1 -4,0 -1,-1Z");
    static readonly Geometry Leaf = Frozen("M0,-4 C3,-2 3,2 0,4 C-3,2 -3,-2 0,-4Z");
    static readonly Geometry Bat = Frozen("M0,-1 L1,-2 2,-1 5,-3 4,1 2,0 0,2 -2,0 -4,1 -5,-3 -2,-1 -1,-2Z");
    static readonly Geometry Heart = Frozen("M0,4 C-6,0 -4,-5 0,-2 C4,-5 6,0 0,4Z");

    static Geometry Frozen(string data)
    {
        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        return geometry;
    }

    protected override void OnRender(DrawingContext dc)
    {
        foreach (var d in _dots)
        {
            dc.PushTransform(new TranslateTransform(d.X * ActualWidth + Math.Sin(d.Phase) * d.Sway, d.Y * ActualHeight));
            if (_kind == Particle.Snow) dc.DrawEllipse(SnowPaint, null, default, d.Size * 0.8, d.Size * 0.8);
            else
            {
                var turn = _kind is Particle.Bats or Particle.Hearts ? Math.Sin(d.Phase) * 12 : d.Angle;
                dc.PushTransform(new RotateTransform(turn));
                dc.PushTransform(new ScaleTransform(d.Size / 3, d.Size / 3));
                var (brush, shape) = _kind switch
                {
                    Particle.Sakura => (SakuraPaint, Leaf), Particle.Stars => (StarPaint, Star), Particle.Leaves => (LeafPaint, Leaf),
                    Particle.Bats => (BatPaint, Bat), Particle.Hearts => (HeartPaint, Heart), _ => (FlowerPaint, Star),
                };
                dc.DrawGeometry(brush, null, shape);
                dc.Pop(); dc.Pop();
            }
            dc.Pop();
        }
    }
}

public sealed class SpectrumBars : FrameworkElement
{
    readonly float[] _shown = new float[Services.BeatListener.Bands];

    public Brush Fill { get; set; } = Brushes.White;

    public void Push(float[] levels)
    {
        for (var i = 0; i < _shown.Length; i++) _shown[i] = Math.Max(levels[i], _shown[i] * 0.82f);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var step = ActualWidth / _shown.Length;
        var width = Math.Max(2, step * 0.42);
        for (var i = 0; i < _shown.Length; i++)
        {
            var height = 2 + _shown[i] * (ActualHeight - 2);
            dc.DrawRoundedRectangle(Fill, null, new Rect(i * step + (step - width) / 2, ActualHeight - height, width, height), width / 2, width / 2);
        }
    }
}

// The sung line, filled with color. Each row is drawn twice and the colored copy is clipped:
// a gradient brush would restart on every run of glyphs (dashes, brackets, other fonts).
public sealed class KaraokeView : FrameworkElement
{
    sealed record Row(FormattedText Back, FormattedText Front);
    sealed record Block(List<Row> Main, List<Row> Backing, FormattedText? Next);

    // 0 to 1 while the new line pushes the old one out.
    static readonly DependencyProperty SlideProperty = DependencyProperty.Register(
        nameof(Slide), typeof(double), typeof(KaraokeView), new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));
    double Slide => (double)GetValue(SlideProperty);

    readonly Brush _sung, _echo, _waiting;
    readonly FontFamily _font;
    Block? _current, _previous;
    string _text = "", _nextText = "";
    double _fill, _width;

    public bool Animate { get; set; } = true;

    public KaraokeView(Color sung, Color echo, Color waiting, FontFamily font)
    {
        _sung = new SolidColorBrush(sung);
        _echo = new SolidColorBrush(echo);
        _waiting = new SolidColorBrush(Color.FromArgb(150, waiting.R, waiting.G, waiting.B));
        _font = font;
        IsHitTestVisible = false;
        ClipToBounds = true;
    }

    public void Show(string now, string next, double fill)
    {
        var changed = now != _text || next != _nextText;
        if (!changed && Math.Abs(fill - _fill) < 0.001) return;
        (_text, _nextText, _fill) = (now, next, fill);
        if (changed)
        {
            _previous = _current;
            _current = null;
            if (Animate)
                BeginAnimation(SlideProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(360))
                { EasingFunction = new System.Windows.Media.Animation.CubicEase() });
            else _previous = null;
        }
        InvalidateVisual();
    }

    FormattedText Make(string text, double size, FontWeight weight, Brush brush) =>
        new(text, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(_font, FontStyles.Normal, weight, FontStretches.Normal), size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    // Breaks between words. Text without spaces (Japanese, Chinese) is shrunk to fit instead.
    List<Row> Wrap(string text, double size, Brush color)
    {
        var rows = new List<Row>();
        var width = Math.Max(50, ActualWidth - 24);
        var row = "";
        void Flush()
        {
            if (row.Length == 0) return;
            var measured = Make(row, size, FontWeights.Bold, color).Width;
            var fit = measured > width ? size * width / measured : size;
            rows.Add(new(Make(row, fit, FontWeights.Bold, _waiting), Make(row, fit, FontWeights.Bold, color)));
        }
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var longer = row.Length == 0 ? word : $"{row} {word}";
            if (row.Length > 0 && Make(longer, size, FontWeights.Bold, color).Width > width)
            {
                Flush();
                row = word;
            }
            else row = longer;
        }
        Flush();
        return rows;
    }

    Block Build()
    {
        var (main, backing) = Services.Karaoke.Split(_text);
        var size = main.Length > 60 ? 22.0 : 27.0;
        FormattedText? next = null;
        if (_nextText.Length > 0)
        {
            next = Make(_nextText, 14, FontWeights.Normal, _waiting);
            next.MaxTextWidth = Math.Max(50, ActualWidth - 24);
            next.MaxLineCount = 1;
            next.Trimming = TextTrimming.CharacterEllipsis;
            next.TextAlignment = TextAlignment.Center;
        }
        return new(Wrap(main, size, _sung), Wrap(backing, size * 0.66, _echo), next);
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_width != ActualWidth) { _width = ActualWidth; _current = _previous = null; }
        _current ??= Build();
        var slide = Slide;
        if (slide < 1 && _previous is not null) DrawBlock(dc, _previous, 1, -34 * slide, 1 - slide);
        DrawBlock(dc, _current, _fill, 34 * (1 - slide), slide);
    }

    void DrawBlock(DrawingContext dc, Block block, double fill, double shift, double opacity)
    {
        var height = block.Main.Concat(block.Backing).Sum(r => r.Back.Height) + (block.Next is null ? 0 : block.Next.Height + 12);
        var y = Math.Max(0, (ActualHeight - height) / 2) + shift;
        dc.PushOpacity(opacity);
        y = Draw(dc, block.Main, fill, y);
        // The second voice joins a bit later and finishes together with the first.
        y = Draw(dc, block.Backing, Math.Clamp((fill - 0.3) / 0.7, 0, 1), y);
        if (block.Next is { } next) dc.DrawText(next, new Point(12, y + 12));
        dc.Pop();
    }

    double Draw(DrawingContext dc, List<Row> rows, double fill, double y)
    {
        var left = fill * rows.Sum(r => r.Back.Width);
        foreach (var (back, front) in rows)
        {
            var at = new Point((ActualWidth - back.Width) / 2, y);
            dc.DrawText(back, at);
            if (left > 0)
            {
                dc.PushClip(new RectangleGeometry(new Rect(at.X, y, Math.Min(left, back.Width), back.Height)));
                dc.DrawText(front, at);
                dc.Pop();
            }
            left -= back.Width;
            y += back.Height;
        }
        return y;
    }
}

// A slim bar like the player's own: drag, click or scroll. The knob shows on hover.
public sealed class VolumeBar : FrameworkElement
{
    static readonly Brush Track = new SolidColorBrush(Color.FromArgb(64, 255, 255, 255));
    double _value;

    public event Action<double>? Changed;
    public bool Dragging => IsMouseCaptured;

    public VolumeBar()
    {
        Width = 72;
        Height = 18;
        Cursor = System.Windows.Input.Cursors.Hand;
    }

    public double Value
    {
        get => _value;
        set { _value = Math.Clamp(value, 0, 1); InvalidateVisual(); }
    }

    void Take(double value)
    {
        Value = value;
        Changed?.Invoke(_value);
    }

    double At(System.Windows.Input.MouseEventArgs e) => (e.GetPosition(this).X - 5) / (ActualWidth - 10);

    protected override void OnMouseLeftButtonDown(System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
        CaptureMouse();
        Take(At(e));
    }

    protected override void OnMouseMove(System.Windows.Input.MouseEventArgs e)
    {
        if (IsMouseCaptured) Take(At(e));
    }

    protected override void OnMouseLeftButtonUp(System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
        ReleaseMouseCapture();
        InvalidateVisual();
    }

    protected override void OnMouseWheel(System.Windows.Input.MouseWheelEventArgs e)
    {
        e.Handled = true;
        Take(_value + (e.Delta > 0 ? 0.05 : -0.05));
    }

    protected override void OnMouseEnter(System.Windows.Input.MouseEventArgs e) => InvalidateVisual();
    protected override void OnMouseLeave(System.Windows.Input.MouseEventArgs e) => InvalidateVisual();

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth - 10;
        var y = ActualHeight / 2;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        dc.DrawRoundedRectangle(Track, null, new Rect(5, y - 2, width, 4), 2, 2);
        dc.DrawRoundedRectangle(Brushes.White, null, new Rect(5, y - 2, width * _value, 4), 2, 2);
        if (IsMouseOver || IsMouseCaptured) dc.DrawEllipse(Brushes.White, null, new Point(5 + width * _value, y), 5, 5);
    }
}

public static class CoverArt
{
    // Spotify hands Windows a padded thumbnail: the art sits between two blank side strips,
    // above a band with the logo. Only that exact layout is cropped.
    public static System.Windows.Media.Imaging.BitmapSource Trim(System.Windows.Media.Imaging.BitmapSource image)
    {
        int w = image.PixelWidth, h = image.PixelHeight;
        if (Math.Abs(w - h) > 2) return image;
        var pixels = new byte[w * h * 4];
        new System.Windows.Media.Imaging.FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0).CopyPixels(pixels, w * 4, 0);

        bool Blank(int x)
        {
            var blank = 0;
            for (var y = 0; y < h; y++)
            {
                var i = (y * w + x) * 4;
                if (pixels[i + 3] < 20 || pixels[i] + pixels[i + 1] + pixels[i + 2] < 24) blank++;
            }
            return blank >= h * 0.97;
        }
        int left = 0, right = 0;
        while (left < w / 4 && Blank(left)) left++;
        while (right < w / 4 && Blank(w - 1 - right)) right++;
        if (left < w * 0.09 || left > w * 0.13 || Math.Abs(left - right) > 2) return image;

        var side = w - left - right;
        var cropped = new System.Windows.Media.Imaging.CroppedBitmap(image, new Int32Rect(left, 0, side, Math.Min(side, h)));
        cropped.Freeze();
        return cropped;
    }
}

// The New Year sky: twinkling stars, a countdown ring, the year written in sparks, shaped fireworks, confetti.
public sealed class NewYearScene : FrameworkElement
{
    sealed class Spark { public double X, Y, Vx, Vy, Life; public int Color; }
    sealed class Digit { public double X, Y, Tx, Ty; public int Color; }
    sealed class Rocket { public double X, Y, Top; public int Color, Shape; }

    static readonly Brush[] Paints = new[] { "#FFD166", "#EF476F", "#06D6A0", "#8ECAFF", "#C39BFF", "#FFFFFF" }
        .Select(hex => { var b = (Brush)new BrushConverter().ConvertFromString(hex)!; b.Freeze(); return b; }).ToArray();

    readonly List<Spark> _sparks = [];
    readonly List<Digit> _digits = [];
    readonly List<Rocket> _rockets = [];
    readonly (double X, double Y, double Phase)[] _stars = Enumerable.Range(0, 90)
        .Select(_ => (Random.Shared.NextDouble(), Random.Shared.NextDouble(), Random.Shared.NextDouble() * Math.Tau)).ToArray();

    TimeSpan _last;
    double _time, _wait, _party;
    int _launched;
    bool _running;

    public double Left { get; set; } = 12;
    public bool Celebrating { get; private set; }

    public void Start()
    {
        if (_running) return;
        _running = true;
        CompositionTarget.Rendering += Frame;
    }

    public void Stop()
    {
        if (_running) CompositionTarget.Rendering -= Frame;
        _running = false;
        _sparks.Clear(); _digits.Clear(); _rockets.Clear();
    }

    public void Celebrate(int year)
    {
        Celebrating = true;
        var text = new FormattedText(year.ToString(), System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Black, FontStretches.Normal),
            Math.Max(80, ActualWidth * 0.17), Brushes.White, 1);
        var shape = text.BuildGeometry(new Point((ActualWidth - text.Width) / 2, ActualHeight * 0.06));
        var box = shape.Bounds;
        for (var y = box.Top; y < box.Bottom; y += 7)
            for (var x = box.Left; x < box.Right; x += 7)
                if (shape.FillContains(new Point(x, y)))
                    _digits.Add(new Digit { X = ActualWidth / 2, Y = ActualHeight * 0.6, Tx = x, Ty = y, Color = Random.Shared.Next(Paints.Length) });
    }

    // Outlines of what a rocket can burst into, on a unit circle.
    static (double X, double Y) Shape(int kind, double t)
    {
        var a = t * Math.Tau;
        switch (kind)
        {
            case 1:
                return (Math.Pow(Math.Sin(a), 3), -(13 * Math.Cos(a) - 5 * Math.Cos(2 * a) - 2 * Math.Cos(3 * a) - Math.Cos(4 * a)) / 16);
            case 2:
                var r = 0.6 + 0.4 * Math.Cos(5 * a);
                return (r * Math.Sin(a), -r * Math.Cos(a));
            case 3:
                // A paw: one pad and four toes.
                var part = (int)(t * 5);
                var turn = (t * 5 - part) * Math.Tau;
                var (cx, cy, size) = part switch { 0 => (0.0, 0.3, 0.55), 1 => (-0.75, -0.2, 0.22), 2 => (-0.28, -0.65, 0.22), 3 => (0.28, -0.65, 0.22), _ => (0.75, -0.2, 0.22) };
                return (cx + size * Math.Cos(turn), cy + size * Math.Sin(turn));
            default:
                return (Math.Cos(a), Math.Sin(a));
        }
    }

    void Explode(Rocket rocket)
    {
        for (var i = 0; i < 70; i++)
        {
            var (x, y) = Shape(rocket.Shape, i / 70.0);
            _sparks.Add(new Spark { X = rocket.X, Y = rocket.Y, Vx = x * 170, Vy = y * 170, Life = 1.7, Color = rocket.Color });
        }
    }

    void Frame(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        var dt = (now - _last).TotalSeconds;
        if (dt < 0.015) return;
        _last = now;
        dt = Math.Min(dt, 0.05);
        _time += dt;

        if (Celebrating)
        {
            _party += dt;
            if ((_wait -= dt) <= 0 && _sparks.Count < 500)
            {
                _wait = 0.45;
                _rockets.Add(new Rocket
                {
                    X = ActualWidth * (0.1 + Random.Shared.NextDouble() * 0.8), Y = ActualHeight,
                    Top = ActualHeight * (0.12 + Random.Shared.NextDouble() * 0.35),
                    Color = Random.Shared.Next(Paints.Length), Shape = _launched++ % 4,
                });
            }
            foreach (var d in _digits)
            {
                var k = 1 - Math.Exp(-dt * 3);
                d.X += (d.Tx - d.X) * k;
                d.Y += (d.Ty - d.Y) * k;
            }
        }
        for (var i = _rockets.Count - 1; i >= 0; i--)
        {
            _rockets[i].Y -= ActualHeight * 0.9 * dt;
            if (_rockets[i].Y > _rockets[i].Top) continue;
            Explode(_rockets[i]);
            _rockets.RemoveAt(i);
        }
        var drag = Math.Exp(-dt * 1.7);
        foreach (var s in _sparks)
        {
            s.X += s.Vx * dt; s.Y += s.Vy * dt;
            s.Vx *= drag; s.Vy = s.Vy * drag + 40 * dt;
            s.Life -= dt;
        }
        _sparks.RemoveAll(s => s.Life <= 0);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        foreach (var (x, y, phase) in _stars)
        {
            var size = 0.7 + 0.7 * Math.Abs(Math.Sin(_time * 1.5 + phase));
            dc.DrawEllipse(Paints[5], null, new Point(x * ActualWidth, y * ActualHeight), size, size);
        }

        if (!Celebrating)
        {
            // The ring runs out over the last twelve seconds.
            var centre = new Point(ActualWidth / 2, ActualHeight * 0.36);
            var lit = (int)Math.Ceiling(Math.Clamp(Left / 12, 0, 1) * 60);
            for (var i = 0; i < 60; i++)
            {
                var a = i / 60.0 * Math.Tau - Math.PI / 2;
                var size = i < lit ? 4 : 1.5;
                dc.DrawEllipse(Paints[i < lit ? (Left <= 3 ? 0 : 4) : 5], null,
                    new Point(centre.X + Math.Cos(a) * 110, centre.Y + Math.Sin(a) * 110), size, size);
            }
            return;
        }

        foreach (var d in _digits)
        {
            var size = 2.4 + Math.Sin(_time * 6 + d.Tx * 0.05) * 0.8;
            dc.DrawEllipse(Paints[d.Color], null, new Point(d.X, d.Y), size, size);
        }
        foreach (var r in _rockets) dc.DrawEllipse(Paints[r.Color], null, new Point(r.X, r.Y), 2.5, 7);
        foreach (var s in _sparks)
        {
            var size = 0.6 + s.Life * 1.4;
            dc.DrawEllipse(Paints[s.Color], null, new Point(s.X, s.Y), size, size);
        }
        for (var i = 0; i < 70; i++)
        {
            var fall = (i * 0.137 + _party * (0.12 + i % 5 * 0.02)) % 1;
            var x = (i * 0.618 % 1) * ActualWidth + Math.Sin(_time * 2 + i) * 18;
            if (_party < i * 0.02) continue;
            dc.PushTransform(new RotateTransform(_time * 120 + i * 40, x, fall * ActualHeight));
            dc.DrawRectangle(Paints[i % 5], null, new Rect(x - 4, fall * ActualHeight - 2, 8, 4));
            dc.Pop();
        }
    }
}
