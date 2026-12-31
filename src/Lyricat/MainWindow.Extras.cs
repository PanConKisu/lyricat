using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LyricsStatus.Services;

namespace LyricsStatus;

public partial class MainWindow
{
    enum DanceStyle { Calm, Groove, Hype }

    readonly MediaControls _media = new();
    readonly DispatcherTimer _napTimer = new() { Interval = TimeSpan.FromSeconds(1.5) };
    DanceStyle _style = DanceStyle.Groove;
    long _quietSince;
    bool _sleeping, _seeking;

    void StartExtras()
    {
        _quietSince = Environment.TickCount64;
        _napTimer.Tick += (_, _) => { UpdateNap(); if (_sleeping) FloatZ(); UpdatePlayButton(); };
        _napTimer.Start();
    }

    void ShowPlaying(bool playing) => PlayButton.Content = playing ? "\uE769" : "\uE768";

    // While sharing, the engine says it. Otherwise nobody does, so Windows is asked.
    async void UpdatePlayButton()
    {
        if (_demo || !IsVisible || _runTask is { IsCompleted: false }) return;
        var playing = await _media.IsPlayingAsync();
        if (_runTask is not { IsCompleted: false }) ShowPlaying(playing);
    }

    void OnNewTrack(Playback p)
    {
        _beats.Mood.Reset();
        _style = DanceStyle.Groove;
        ShowOffsetForSong(p);
    }

    static string SongKey(Playback p) => $"{p.Title}\n{p.Artist}";

    void RecordSong()
    {
        if (_playback is { IsPlaying: true } p && _beats.Mood.Ready && BeatListener.Now - _beats.Mood.LastHeard < 0.3)
            SongMap.Record(SongKey(p), p.PositionAt(DateTime.UtcNow), _beats.Mood.Level);
    }

    DanceStyle PickStyle()
    {
        if (!_beats.Mood.Ready) return _style = _energy is >= DanceEnergy ? DanceStyle.Hype : DanceStyle.Groove;

        var level = _beats.Mood.Level;
        // Heard this song before? Then get ready for what comes in the next second.
        if (_playback is { } p && SongMap.Ahead(SongKey(p), p.PositionAt(DateTime.UtcNow), 1.2) is { } coming)
            level = Math.Max(level, coming);
        var hypeAt = _energy is >= DanceEnergy ? 0.74 : 0.85;
        if (_style == DanceStyle.Hype) hypeAt -= 0.1;
        var calmAt = _style == DanceStyle.Calm ? 0.62 : 0.52;

        return _style = level < calmAt ? DanceStyle.Calm
            : _energy is not < 0.4 && level >= hypeAt ? DanceStyle.Hype
            : DanceStyle.Groove;
    }

    void UpdateNap()
    {
        if (_demo) return;
        var now = Environment.TickCount64;
        var playing = _runTask is { IsCompleted: false }
            ? _playback is { IsPlaying: true } p && DateTime.UtcNow - p.FetchedAt < TimeSpan.FromSeconds(5)
            : _beatTimer.IsEnabled && BeatListener.Now - _beats.Mood.LastHeard < 2;
        if (playing) _quietSince = now;

        var sleepy = now - _quietSince > 30_000;
        if (sleepy == _sleeping) return;
        _sleeping = sleepy;

        Pose(EarBTurn, RotateTransform.AngleProperty, sleepy ? -10 : 0);
        Pose(EarATurn, RotateTransform.AngleProperty, sleepy ? 10 : 0);
        Pose(HeadTilt, RotateTransform.AngleProperty, sleepy ? 4 : 0);
        Pose(HeadBob, TranslateTransform.YProperty, sleepy ? 4 : 0);
        Pose(PawLUp, TranslateTransform.YProperty, 0);
        Pose(PawRUp, TranslateTransform.YProperty, 0);
        Pose(MascotTilt, RotateTransform.AngleProperty, sleepy ? -4 : 0);
        Pose(MascotHop, TranslateTransform.YProperty, sleepy ? 3 : 0);
    }

    void Pose(IAnimatable target, DependencyProperty property, double to) =>
        target.BeginAnimation(property, new DoubleAnimation(to, TimeSpan.FromMilliseconds(ReduceMotionOn ? 1 : 700)));

    void Wake()
    {
        _quietSince = Environment.TickCount64;
        UpdateNap();
    }

    void FloatZ()
    {
        if (ReduceMotionOn || !IsVisible || WindowState == WindowState.Minimized || PageNow.Visibility != Visibility.Visible) return;

        FrameworkElement mascot = DracaniRig.Visibility == Visibility.Visible ? DracaniRig : Mascot;
        var head = mascot.TransformToVisual(Guides).Transform(new Point(mascot.ActualWidth * 0.66, mascot.ActualHeight * 0.3));
        var z = new TextBlock
        {
            Text = "z", FontSize = 18, FontWeight = FontWeights.SemiBold, Opacity = 0,
            Foreground = (Brush)FindResource("Deep"),
        };
        var move = new TranslateTransform();
        z.RenderTransform = move;
        Canvas.SetLeft(z, head.X);
        Canvas.SetTop(z, head.Y);
        Guides.Children.Add(z);

        move.BeginAnimation(TranslateTransform.XProperty, Frames((14, 700), (8, 1400)));
        move.BeginAnimation(TranslateTransform.YProperty, Frames((-36, 1400)));
        var fade = Frames((1, 250), (1, 900), (0, 1400));
        fade.Completed += (_, _) => Guides.Children.Remove(z);
        z.BeginAnimation(OpacityProperty, fade);
    }

    void ShowOffsetForSong(Playback? p)
    {
        var value = p is null ? 0 : SongOffsets.Get(p);
        SongOffsetText.Text = value == 0 ? "sync" : $"{(value > 0 ? "+" : "")}{value:0.0} s";
    }

    void NudgeSong(double by)
    {
        if (_playback is not { } p) return;
        SongOffsets.Set(p, by == 0 ? 0 : SongOffsets.Get(p) + by);
        ShowOffsetForSong(p);
    }

    void OffsetEarlier_Click(object sender, RoutedEventArgs e) => NudgeSong(-0.1);
    void OffsetLater_Click(object sender, RoutedEventArgs e) => NudgeSong(0.1);
    void OffsetReset_Click(object sender, MouseButtonEventArgs e) => NudgeSong(0);

    async void Previous_Click(object sender, RoutedEventArgs e) => await _media.PreviousAsync();
    async void PlayPause_Click(object sender, RoutedEventArgs e) => await _media.ToggleAsync();
    async void Next_Click(object sender, RoutedEventArgs e) => await _media.NextAsync();

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (SecretKeys(e)) { e.Handled = true; return; }
        if (e.Key is not (Key.Space or Key.Left or Key.Right) || PageNow.Visibility != Visibility.Visible
            || DisclaimerOverlay.Visibility == Visibility.Visible
            || Keyboard.FocusedElement is TextBox or PasswordBox) return;
        e.Handled = true;
        if (e.Key == Key.Space) { if (!e.IsRepeat) _ = _media.ToggleAsync(); }
        else Skip(e.Key == Key.Left ? -5 : 5);
    }

    async void Skip(double seconds)
    {
        if (CanSeek && _playback is { } p)
        {
            var now = DateTime.UtcNow;
            var ms = (int)Math.Clamp((p.PositionAt(now) + seconds) * 1000, 0, p.DurationMs);
            _playback = p with { ProgressMs = ms, FetchedAt = now };
            UpdateProgress();
            await _media.SeekAsync(TimeSpan.FromMilliseconds(ms));
        }
        else await _media.SeekByAsync(TimeSpan.FromSeconds(seconds));
    }

    bool CanSeek => _playback is { DurationMs: > 0 } && _runTask is { IsCompleted: false };

    double SeekFraction(MouseEventArgs e) => Math.Clamp(e.GetPosition(SeekBar).X / SeekBar.ActualWidth, 0, 1);

    void PreviewSeek(MouseEventArgs e)
    {
        if (_playback is not { } p) return;
        var fraction = SeekFraction(e);
        ProgressScale.ScaleX = fraction;
        TimeNow.Text = Format(fraction * p.DurationMs / 1000.0);
    }

    void Seek_Down(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (!CanSeek) return;
        _seeking = SeekBar.CaptureMouse();
        PreviewSeek(e);
    }

    void Seek_Move(object sender, MouseEventArgs e)
    {
        if (_seeking) PreviewSeek(e);
    }

    async void Seek_Up(object sender, MouseButtonEventArgs e)
    {
        if (!_seeking || _playback is not { } p) return;
        var ms = (int)(SeekFraction(e) * p.DurationMs);
        _seeking = false;
        SeekBar.ReleaseMouseCapture();
        _playback = p with { ProgressMs = ms, FetchedAt = DateTime.UtcNow };
        UpdateProgress();
        await _media.SeekAsync(TimeSpan.FromMilliseconds(ms));
    }

    void Seek_Lost(object sender, MouseEventArgs e)
    {
        _seeking = false;
        UpdateProgress();
    }

    BitmapSource? _coverImage;
    Brush? _defaultHeroBorder;

    void ApplyCoverColors()
    {
        _defaultHeroBorder ??= HeroCard.BorderBrush;
        bool on;
        lock (_settingsLock) on = _settings.CoverColors;

        if (!on || _coverImage is null || Accent(_coverImage) is not { } accent)
        {
            HeroCard.Background = (Brush)FindResource("Hero");
            HeroCard.BorderBrush = _defaultHeroBorder;
            HeroCard.Effect = (Effect)FindResource("GlowShadow");
            return;
        }
        HeroCard.Background = new LinearGradientBrush(Shade(accent, 115), Shade(accent, 60), 25);
        HeroCard.BorderBrush = new SolidColorBrush(Shade(accent, 145));
        HeroCard.Effect = new DropShadowEffect { Color = Shade(accent, 115), BlurRadius = 24, ShadowDepth = 0, Opacity = 0.45 };
    }

    static Color Shade(Color c, double brightness)
    {
        var f = brightness / Math.Max(1, 0.299 * c.R + 0.587 * c.G + 0.114 * c.B);
        byte Scale(byte v) => (byte)Math.Min(255, v * f);
        return Color.FromRgb(Scale(c.R), Scale(c.G), Scale(c.B));
    }

    static Color? Accent(BitmapSource image)
    {
        var small = new TransformedBitmap(image, new ScaleTransform(32.0 / image.PixelWidth, 32.0 / image.PixelHeight));
        var bgra = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[bgra.PixelWidth * bgra.PixelHeight * 4];
        bgra.CopyPixels(pixels, bgra.PixelWidth * 4, 0);

        var weight = new double[12];
        var sum = new (double R, double G, double B)[12];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            double b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
            var max = Math.Max(r, Math.Max(g, b));
            var span = max - Math.Min(r, Math.Min(g, b));
            if (max < 40 || span / max < 0.25) continue;
            var hue = max == r ? (g - b) / span : max == g ? 2 + (b - r) / span : 4 + (r - g) / span;
            var bucket = (int)((hue + 6) % 6 * 2) % 12;
            var w = span / 255;
            weight[bucket] += w;
            sum[bucket] = (sum[bucket].R + r * w, sum[bucket].G + g * w, sum[bucket].B + b * w);
        }
        var best = Array.IndexOf(weight, weight.Max());
        if (weight[best] < 8) return null;
        return Color.FromRgb((byte)(sum[best].R / weight[best]), (byte)(sum[best].G / weight[best]), (byte)(sum[best].B / weight[best]));
    }
}
