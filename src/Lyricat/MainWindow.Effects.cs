using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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
    readonly DispatcherTimer _frameTimer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
    readonly DispatcherTimer _lifeTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly ParticleLayer _particles = new();
    readonly ParticleLayer _burst = new();
    readonly SpectrumBars _spectrum = new() { Height = 18, Margin = new(0, 8, 0, -4), Opacity = 0.85 };
    readonly Canvas _aurora = new() { IsHitTestVisible = false, Opacity = 0.22, ClipToBounds = true };
    readonly Image _backdrop = new() { IsHitTestVisible = false, Opacity = 0.14, Stretch = Stretch.UniformToFill };
    readonly List<(CheckBox Box, Func<Settings, bool> Get)> _switches = [];
    KaraokeView _karaoke = null!;
    Border _glow = null!;
    Border? _bubble;
    System.Windows.Shapes.Ellipse? _hole;
    AnimationClock? _spin;
    Particle? _shownParticle;
    int _idleIn = 8;
    long _lastYawn = -600_000, _lastScare = -60_000;

    Settings Cfg => CurrentSettings();

    void StartEffects()
    {
        var deep = ((SolidColorBrush)FindResource("Deep")).Color;
        var muted = ((SolidColorBrush)FindResource("Muted")).Color;

        var root = (Grid)Content;
        void Overlay(UIElement element, int z)
        {
            Grid.SetColumnSpan(element, Math.Max(1, root.ColumnDefinitions.Count));
            Grid.SetRowSpan(element, Math.Max(1, root.RowDefinitions.Count));
            Panel.SetZIndex(element, z);
            root.Children.Add(element);
        }
        Overlay(_backdrop, 1);
        Overlay(_aurora, 1);
        _aurora.RenderTransformOrigin = new Point(0.5, 0.5);
        _aurora.RenderTransform = new ScaleTransform(1.04, 1.04);
        Overlay(_particles, 2);
        Overlay(_burst, 3);
        BuildAurora();
        DisclaimerOverlay.SetValue(Panel.ZIndexProperty, 50);

        _karaoke = new KaraokeView(Colors.White, deep, muted, (FontFamily)FindResource("DisplayFont")) { Visibility = Visibility.Collapsed };
        Grid.SetRow(_karaoke, Grid.GetRow(LyricsCanvas));
        Grid.SetColumn(_karaoke, Grid.GetColumn(LyricsCanvas));
        ((Panel)LyricsCanvas.Parent).Children.Add(_karaoke);

        _glow = new Border
        {
            Margin = HeroCard.Margin, CornerRadius = HeroCard.CornerRadius, BorderThickness = new(2),
            BorderBrush = new SolidColorBrush(deep), Opacity = 0, IsHitTestVisible = false, CacheMode = new BitmapCache(),
            Effect = new DropShadowEffect { Color = deep, BlurRadius = 22, ShadowDepth = 0 },
        };
        Grid.SetRow(_glow, Grid.GetRow(HeroCard));
        ((Panel)HeroCard.Parent).Children.Add(_glow);

        var timeline = (Grid)SeekBar.Parent;
        var column = (Panel)timeline.Parent;
        column.Children.Insert(column.Children.IndexOf(timeline), _spectrum);
        AddVolume(timeline);
        BuildSwitches();

        _frameTimer.Tick += (_, _) => FrameTick();
        _lifeTimer.Tick += (_, _) => LifeTick();
        _lifeTimer.Start();
        var pauseWatch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        pauseWatch.Tick += (_, _) => NoticePause();
        pauseWatch.Start();
        IsVisibleChanged += (_, _) => ApplyEffects();
        StateChanged += (_, _) => ApplyEffects();
        Closing += (_, _) => { if (_quitting) EndShow(); };
        Loaded += (_, _) =>
        {
            ApplyEffects();
            if (!_demo && Seasons.Greeting(DateTime.Now) is { } hello) Later(2, () => Say(hello));
        };
    }

    bool _checkingPause;

    // The engine reads the player twice a second. This makes the bar and Ninu stop sooner.
    async void NoticePause()
    {
        if (_checkingPause || _demo || !Shown || _playback is not { IsPlaying: true } || _runTask is not { IsCompleted: false }) return;
        _checkingPause = true;
        var playing = await _media.IsPlayingAsync();
        _checkingPause = false;
        if (playing || _playback is not { IsPlaying: true } p) return;
        var now = DateTime.UtcNow;
        ShowPlayback(p with { IsPlaying = false, ProgressMs = (int)(p.PositionAt(now) * 1000), FetchedAt = now });
    }

    static void Later(double seconds, Action action)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        timer.Tick += (_, _) => { timer.Stop(); action(); };
        timer.Start();
    }

    bool Shown => IsVisible && WindowState != WindowState.Minimized;

    void ApplyEffects()
    {
        var s = Cfg;
        var moving = Shown && !s.ReduceMotion && !_demo;

        Particle? wanted = moving && s.Particles ? Seasons.ParticleFor(DateTime.Now) : null;
        if (wanted != _shownParticle)
        {
            _shownParticle = wanted;
            if (wanted is { } kind) _particles.Start(kind); else _particles.Stop();
        }

        ApplyAurora(s, moving);

        ShowBackdrop(s);
        _spectrum.Visibility = s.Visualizer ? Visibility.Visible : Visibility.Collapsed;
        _spectrum.Fill = Brushes.White;
        _karaoke.Visibility = s.Karaoke && _songLines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        LyricsCanvas.Visibility = _karaoke.Visibility == Visibility.Visible ? Visibility.Hidden : Visibility.Visible;
        ApplyVinyl(s);

        if (Shown && s.Visualizer) _frameTimer.Start(); else _frameTimer.Stop();
        CompositionTarget.Rendering -= KaraokeTick;
        if (Shown && _karaoke.Visibility == Visibility.Visible) CompositionTarget.Rendering += KaraokeTick;
        _karaoke.Animate = !s.ReduceMotion;
        _beats.WantSpectrum = s.Visualizer;
        UpdateEars();
    }

    void FrameTick()
    {
        if (_spectrum.Visibility == Visibility.Visible) _spectrum.Push(_beats.Spectrum);
    }

    TimeSpan _karaokeFrame;
    double _sungAt = -100;

    void KaraokeTick(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        var dt = Math.Clamp((now - _karaokeFrame).TotalSeconds, 0, 0.1);
        if (dt < 0.012) return;
        _karaokeFrame = now;
        if (_playback is not { } p) return;

        // The global offset is there to beat Discord's delay, so the screen doesn't use it.
        var target = p.PositionAt(DateTime.UtcNow) + SongOffsets.Get(p);
        // Windows reports the position in small jumps: follow it smoothly, but jump after a seek.
        _sungAt = !p.IsPlaying || Math.Abs(target - _sungAt) > 0.5 ? target : _sungAt + dt + (target - _sungAt - dt) * 0.08;

        var (i, fill) = Karaoke.At(_songLines, _sungAt);
        string Text(int k) => k < 0 || k >= _songLines.Count ? "" : Engine.IsInstrumental(_songLines[k].Text) ? "♪" : _songLines[k].Text;
        _karaoke.Show(i < 0 ? "♪" : Text(i), Text(i + 1), fill);
    }

    void OnTrackEffects(TrackEvent t)
    {
        SongMap.Save();
        ApplyEffects();
        var s = Cfg;
        if (s.Reactions && t.Lines.Count == 0) Later(1.5, () => { if (_songLines.Count == 0) Sad(); });
        if (!s.Transitions || s.ReduceMotion) return;
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(450));
        SongTitle.BeginAnimation(OpacityProperty, fade);
        SongArtist.BeginAnimation(OpacityProperty, fade);
        if (s.Particles && Seasons.Greeting(DateTime.Now) is not null) Burst(Seasons.ParticleFor(DateTime.Now), 1.8);
    }

    void OnCoverShown()
    {
        var s = Cfg;
        if (s.Transitions && !s.ReduceMotion)
            Cover.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(500)));
        ShowBackdrop(s);
        if (s.Aurora) PaintAurora();
    }

    void ShowBackdrop(Settings s)
    {
        _backdrop.Source = null;
        if (!s.CoverBackdrop || _coverImage is null) return;
        // Stretching a 16 px picture blurs it for free.
        var scale = 16.0 / _coverImage.PixelWidth;
        _backdrop.Source = new TransformedBitmap(_coverImage, new ScaleTransform(scale, scale));
    }

    void ApplyVinyl(Settings s)
    {
        var radius = new CornerRadius(s.Vinyl ? 52 : 16);
        CoverBox.CornerRadius = Cover.CornerRadius = radius;
        if (_hole is null)
        {
            _hole = new System.Windows.Shapes.Ellipse
            {
                Width = 16, Height = 16, Fill = new SolidColorBrush(Color.FromRgb(20, 16, 36)),
                Stroke = Brushes.White, StrokeThickness = 2, IsHitTestVisible = false,
            };
            ((Grid)CoverBox.Child).Children.Add(_hole);
        }
        _hole.Visibility = s.Vinyl ? Visibility.Visible : Visibility.Collapsed;

        if (!s.Vinyl || s.ReduceMotion)
        {
            _spin = null;
            Cover.RenderTransform = Transform.Identity;
            return;
        }
        if (_spin is null)
        {
            var turn = new RotateTransform();
            Cover.RenderTransformOrigin = new Point(0.5, 0.5);
            Cover.RenderTransform = turn;
            var animation = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(8)) { RepeatBehavior = RepeatBehavior.Forever };
            Timeline.SetDesiredFrameRate(animation, 30);
            _spin = animation.CreateClock();
            turn.ApplyAnimationClock(RotateTransform.AngleProperty, _spin);
        }
        SpinVinyl();
    }

    void SpinVinyl()
    {
        if (_spin?.Controller is not { } controller) return;
        if (_playback is { IsPlaying: true } && Shown) controller.Resume(); else controller.Pause();
    }

    bool _drifting;
    double _pace = 1;

    void BuildAurora()
    {
        foreach (var (x, y) in new[] { (-120.0, -140.0), (420.0, 40.0), (120.0, 340.0) })
        {
            var fill = new RadialGradientBrush(Colors.Transparent, Colors.Transparent);
            var blob = new System.Windows.Shapes.Ellipse { Width = 620, Height = 460, RenderTransform = new TranslateTransform(), Fill = fill };
            Canvas.SetLeft(blob, x);
            Canvas.SetTop(blob, y);
            _aurora.Children.Add(blob);
        }
    }

    void ApplyAurora(Settings s, bool moving)
    {
        _aurora.Visibility = s.Aurora ? Visibility.Visible : Visibility.Collapsed;
        if (!s.Aurora) { Drift(false); return; }
        PaintAurora();
        Drift(moving);
    }

    // The season gives the palette, the cover takes the lead color.
    void PaintAurora()
    {
        var colors = Seasons.AuroraFor(DateTime.Now)
            .Select(rgb => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb)).ToArray();
        if (_coverImage is not null && Accent(_coverImage) is { } accent) colors[0] = Shade(accent, 130);

        for (var i = 0; i < _aurora.Children.Count; i++)
        {
            var stops = ((RadialGradientBrush)((System.Windows.Shapes.Ellipse)_aurora.Children[i]).Fill).GradientStops;
            var time = TimeSpan.FromSeconds(1.5);
            stops[0].BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(colors[i], time));
            stops[1].BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb(0, colors[i].R, colors[i].G, colors[i].B), time));
        }
    }

    // Lively songs drift faster, quiet ones slower.
    void Drift(bool on)
    {
        var pace = 1.6 - Math.Clamp(_energy ?? 0.5, 0, 1) * 1.1;
        if (on == _drifting && Math.Abs(pace - _pace) < 0.15) return;
        (_drifting, _pace) = (on, pace);
        for (var i = 0; i < _aurora.Children.Count; i++)
        {
            var move = (TranslateTransform)((System.Windows.Shapes.Ellipse)_aurora.Children[i]).RenderTransform;
            DoubleAnimation? Slide(double from, double to, double seconds)
            {
                if (!on) return null;
                var a = new DoubleAnimation(from, to, TimeSpan.FromSeconds(seconds * pace)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
                Timeline.SetDesiredFrameRate(a, 20);
                return a;
            }
            // Starting from where the blob is now, so a change of pace doesn't make it jump.
            move.BeginAnimation(TranslateTransform.XProperty, Slide(move.X, i % 2 == 0 ? 180 : -200, 14 + i * 3));
            move.BeginAnimation(TranslateTransform.YProperty, Slide(move.Y, i == 2 ? -140 : 110, 19 - i * 2));
        }
    }

    // Once a second: brighter in the loud parts of the song, dimmer in the calm ones.
    void BreatheAurora()
    {
        if (_aurora.Visibility != Visibility.Visible || !Shown || Cfg.ReduceMotion) return;
        Drift(true);
        var loud = _beatTimer.IsEnabled && _beats.Mood.Ready && _playback is { IsPlaying: true } ? _beats.Mood.Level : 0.5;
        _aurora.BeginAnimation(OpacityProperty, new DoubleAnimation(0.12 + loud * 0.16, TimeSpan.FromSeconds(1)));
    }

    void OnBeat(double lead)
    {
        var s = Cfg;
        if (s.ReduceMotion || !(s.BeatGlow || s.Aurora)) return;
        var style = PickStyle();
        if (style == DanceStyle.Calm) return;
        if (s.Aurora)
        {
            var push = Frames((style == DanceStyle.Hype ? 1.09 : 1.06, 90), (1.04, 420));
            push.BeginTime = TimeSpan.FromSeconds(lead);
            _aurora.RenderTransform.BeginAnimation(ScaleTransform.ScaleXProperty, push);
            _aurora.RenderTransform.BeginAnimation(ScaleTransform.ScaleYProperty, push);
        }
        if (!s.BeatGlow) return;
        var pulse = Frames((style == DanceStyle.Hype ? 0.9 : 0.4, 70), (0, 320));
        pulse.BeginTime = TimeSpan.FromSeconds(lead);
        _glow.BeginAnimation(OpacityProperty, pulse);
    }

    readonly VolumeBar _volume = new() { VerticalAlignment = VerticalAlignment.Center };
    Button _speaker = null!;
    double _beforeMute = 0.5;
    float? _volumeToWrite;
    bool _writingVolume, _readingVolume;
    long _volumeTouched;

    void AddVolume(Grid timeline)
    {
        _speaker = new Button
        {
            Style = (Style)FindResource("IconButton"), Content = "\uE995", Width = 26, Height = 24,
            Foreground = Brushes.White, Focusable = false, ToolTip = "Mute Spotify",
        };
        _speaker.Click += (_, _) =>
        {
            if (_volume.Value > 0) { _beforeMute = _volume.Value; SetVolume(0); }
            else SetVolume(_beforeMute);
        };
        _volume.Changed += SetVolume;

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(6, 0, 0, 0) };
        row.Children.Add(_speaker);
        row.Children.Add(_volume);
        timeline.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(row, timeline.ColumnDefinitions.Count - 1);
        timeline.Children.Add(row);
    }

    void ShowVolume(double value)
    {
        _volume.Value = value;
        _speaker.Content = value <= 0 ? "\uE74F" : value < 0.34 ? "\uE993" : value < 0.67 ? "\uE994" : "\uE995";
    }

    // Writes happen off the UI thread; while one is running only the newest value is kept.
    async void SetVolume(double value)
    {
        ShowVolume(value);
        _volumeTouched = Environment.TickCount64;
        _volumeToWrite = (float)value;
        if (_writingVolume) return;
        _writingVolume = true;
        while (_volumeToWrite is { } next)
        {
            _volumeToWrite = null;
            await Task.Run(() => SpotifyVolume.Set(next));
        }
        _writingVolume = false;
    }

    // Follows changes made in the Windows mixer.
    async void ReadVolume()
    {
        if (_readingVolume || !Shown || PageNow.Visibility != Visibility.Visible || _volume.Dragging
            || Environment.TickCount64 - _volumeTouched < 1500) return;
        _readingVolume = true;
        var level = await Task.Run(() => SpotifyVolume.Get());
        _readingVolume = false;
        if (_volume.Dragging || Environment.TickCount64 - _volumeTouched < 1500) return;
        _volume.IsEnabled = _speaker.IsEnabled = level is not null;
        _volume.Opacity = level is null ? 0.4 : 1;
        if (level is { } v) ShowVolume(v);
    }

    void BuildSwitches()
    {
        var panel = (Panel)CoverColors.Parent;
        panel.Children.Add(new TextBlock { Text = "Extras", FontSize = 14, FontWeight = FontWeights.Bold, Margin = new(0, 22, 0, 0) });
        void Add(string title, string hint, Func<Settings, bool> get, Action<Settings, bool> set)
        {
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold });
            text.Children.Add(new TextBlock { Text = hint, FontSize = 11, Foreground = (Brush)FindResource("Muted"), TextWrapping = TextWrapping.Wrap });
            var box = new CheckBox { Style = (Style)FindResource("Switch"), Content = text, Margin = new(0, 14, 0, 0), IsChecked = get(_settings) };
            box.Click += (_, _) =>
            {
                lock (_settingsLock) set(_settings, box.IsChecked == true);
                SaveSettingsQuietly();
                ApplyEffects();
            };
            _switches.Add((box, get));
            panel.Children.Add(box);
        }
        Add("Karaoke", "The line fills as it is sung, the voice in brackets below it. Timed by whole lines.", s => s.Karaoke, (s, v) => s.Karaoke = v);
        Add("Visualizer", "Bars above the timeline, following this PC's sound.", s => s.Visualizer, (s, v) => s.Visualizer = v);
        Add("Beat glow", "The card glows with the beat in the livelier parts.", s => s.BeatGlow, (s, v) => s.BeatGlow = v);
        Add("Vinyl cover", "A round, spinning record instead of the square cover.", s => s.Vinyl, (s, v) => s.Vinyl = v);
        Add("Cover backdrop", "A soft tint of the album cover over the window.", s => s.CoverBackdrop, (s, v) => s.CoverBackdrop = v);
        Add("Aurora", "Drifting colors from the season and the cover, livelier with the song.", s => s.Aurora, (s, v) => s.Aurora = v);
        Add("Seasonal particles", "Snow, sakura, stars or leaves, with holiday extras.", s => s.Particles, (s, v) => s.Particles = v);
        Add("Ninu's little life", "Ear twitches, curious looks, late-night yawns.", s => s.IdleLife, (s, v) => s.IdleLife = v);
        Add("Reactions", "Ninu reacts to missing lyrics and rate limits.", s => s.Reactions, (s, v) => s.Reactions = v);
        Add("Smooth transitions", "Fades when the song and cover change.", s => s.Transitions, (s, v) => s.Transitions = v);
        Add("New Year countdown", "A short show at midnight on December 31.", s => s.NewYearShow, (s, v) => s.NewYearShow = v);
    }

    void ResetEffects()
    {
        foreach (var (box, get) in _switches) box.IsChecked = get(_settings);
        ApplyEffects();
    }

    // ---- Ninu ----

    FrameworkElement ActiveMascot => DracaniRig.Visibility == Visibility.Visible ? DracaniRig : Mascot;

    void Say(string text)
    {
        if (_demo || !Shown || PageNow.Visibility != Visibility.Visible) return;
        if (_bubble is not null) Guides.Children.Remove(_bubble);
        var bubble = _bubble = new Border
        {
            Background = (Brush)FindResource("Primary"), CornerRadius = new(12), Padding = new(12, 6, 12, 6), Opacity = 0,
            Child = new TextBlock { Text = text, Foreground = Brushes.White, FontSize = 12 },
        };
        bubble.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var mascot = ActiveMascot;
        var at = mascot.TransformToVisual(Guides).Transform(new Point(0, mascot.ActualHeight * 0.45));
        Canvas.SetLeft(bubble, at.X - bubble.DesiredSize.Width - 4);
        Canvas.SetTop(bubble, Math.Max(0, at.Y - bubble.DesiredSize.Height));
        Guides.Children.Add(bubble);
        var fade = Frames((1, 200), (1, 2600), (0, 3000));
        fade.Completed += (_, _) => Guides.Children.Remove(bubble);
        bubble.BeginAnimation(OpacityProperty, fade);
    }

    bool Busy => _sleeping || Environment.TickCount64 < _petUntil;

    void Droop(int ms)
    {
        _petUntil = Environment.TickCount64 + ms;
        EarBTurn.BeginAnimation(RotateTransform.AngleProperty, Frames((-9, 300), (-9, ms - 400), (0, ms)));
        EarATurn.BeginAnimation(RotateTransform.AngleProperty, Frames((9, 300), (9, ms - 400), (0, ms)));
    }

    void Sad()
    {
        if (Busy || Cfg.ReduceMotion) { Say("no lyrics for this one..."); return; }
        Droop(2600);
        HeadBob.BeginAnimation(TranslateTransform.YProperty, Frames((5, 400), (5, 2000), (0, 2600)));
        MascotTilt.BeginAnimation(RotateTransform.AngleProperty, Frames((-7, 400), (-7, 2000), (0, 2600)));
        Say("no lyrics for this one...");
    }

    void ReactToLog(string? message)
    {
        if (message is null || !Cfg.Reactions || Environment.TickCount64 - _lastScare < 30_000) return;
        if (!message.Contains("429") && !message.Contains("too many", StringComparison.OrdinalIgnoreCase)) return;
        _lastScare = Environment.TickCount64;
        Say("eep! too many requests");
        if (Cfg.ReduceMotion) return;
        var shake = Frames((-5, 60), (5, 130), (-4, 200), (4, 270), (-2, 340), (0, 420));
        HeadBob.BeginAnimation(TranslateTransform.XProperty, shake);
        MascotHop.BeginAnimation(TranslateTransform.XProperty, shake);
    }

    void LifeTick()
    {
        CheckNewYear();
        SpinVinyl();
        ReadVolume();
        BreatheAurora();
        var s = Cfg;
        if (_demo || !Shown || PageNow.Visibility != Visibility.Visible || Busy) return;
        var playing = _playback is { IsPlaying: true } && _runTask is { IsCompleted: false };

        if (s.IdleLife && !s.ReduceMotion && playing && DateTime.Now.Hour < 5 && Environment.TickCount64 - _lastYawn > 600_000)
        {
            _lastYawn = Environment.TickCount64;
            Droop(2400);
            HeadBob.BeginAnimation(TranslateTransform.YProperty, Frames((-5, 700), (-5, 1500), (0, 2400)));
            HeadTilt.BeginAnimation(RotateTransform.AngleProperty, Frames((-6, 700), (-6, 1500), (0, 2400)));
            MascotHop.BeginAnimation(TranslateTransform.YProperty, Frames((-6, 700), (-6, 1500), (0, 2400)));
            Say("*yaaawn*~");
        }
        else if (s.IdleLife && !s.ReduceMotion && (!playing || !_beatTimer.IsEnabled) && --_idleIn <= 0)
        {
            _idleIn = Random.Shared.Next(5, 12);
            if (Random.Shared.Next(2) == 0)
                EarATurn.BeginAnimation(RotateTransform.AngleProperty, Frames((-8, 80), (0, 180), (-6, 260), (0, 380)));
            else
            {
                var mascot = ActiveMascot;
                var angle = Math.Clamp((Mouse.GetPosition(mascot).X - mascot.ActualWidth / 2) / 50, -6, 6);
                var look = Frames((angle, 500), (angle, 2000), (0, 2600));
                HeadTilt.BeginAnimation(RotateTransform.AngleProperty, look);
                MascotTilt.BeginAnimation(RotateTransform.AngleProperty, look);
            }
        }
    }

    void Burst(Particle kind, double seconds)
    {
        _burst.Start(kind, 60);
        _burst.Opacity = 1;
        _burst.BeginAnimation(OpacityProperty, Frames((1, (int)(seconds * 700)), (0, (int)(seconds * 1000))));
        Later(seconds, _burst.Stop);
    }

    // ---- Secrets ----

    readonly List<Key> _typed = [];
    static readonly Key[] Meow = [Key.M, Key.E, Key.O, Key.W];
    static readonly Key[] ShowCode = [Key.OemOpenBrackets, Key.OemCloseBrackets, Key.OemMinus, Key.OemPlus, Key.D9, Key.D0, Key.Enter];

    // Only keys pressed while this window is active reach here; nothing is stored or sent.
    bool SecretKeys(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _show is not null) { EndShow(); return true; }
        if (e.IsRepeat || e.Key == Key.Space) return false;
        if (Keyboard.FocusedElement is TextBox or PasswordBox) { _typed.Clear(); return false; }
        _typed.Add(e.Key);
        if (_typed.Count > 8) _typed.RemoveAt(0);

        if (_typed.TakeLast(Meow.Length).SequenceEqual(Meow))
        {
            _typed.Clear();
            Say("meow! :3");
            if (!Cfg.ReduceMotion) Burst(Particle.Hearts, 4);
        }
        else if (_typed.TakeLast(ShowCode.Length).SequenceEqual(ShowCode))
        {
            _typed.Clear();
            StartShow(DateTime.Now.AddSeconds(12));
            return true;
        }
        return false;
    }

    // ---- New Year ----

    Grid? _show;
    float? _volumeBefore;
    int _celebrated;

    void CheckNewYear()
    {
        var now = DateTime.Now;
        if (_demo || now is not { Month: 12, Day: 31 } || !Cfg.NewYearShow) return;
        var midnight = new DateTime(now.Year + 1, 1, 1);
        if ((midnight - now).TotalSeconds > 12.5 || _celebrated == midnight.Year) return;
        _celebrated = midnight.Year;
        if (Shown) StartShow(midnight);
        else Later((midnight - now).TotalSeconds, () => _tray.Tell("Happy New Year!", $"Welcome to {midnight.Year}!"));
    }

    // Ninu from her own layers, in a party hat, for the show.
    static (Grid Ninu, RotateTransform EarA, RotateTransform EarB, TranslateTransform Hop) PartyNinu()
    {
        const double size = 230;
        var ninu = new Grid { Width = size, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new(0, 0, 0, 34), IsHitTestVisible = false };
        RotateTransform earA = new(), earB = new();
        foreach (var layer in new[] { "back", "earB", "mid", "earA", "front", "pawL", "pawR" })
        {
            var image = new Image { Source = new BitmapImage(new Uri($"pack://application:,,,/Assets/dracani/{layer}.png")) };
            if (layer == "earA") (image.RenderTransform, image.RenderTransformOrigin) = (earA, new Point(0.705, 0.719));
            if (layer == "earB") (image.RenderTransform, image.RenderTransformOrigin) = (earB, new Point(0.384, 0.6));
            ninu.Children.Add(image);
        }
        var hat = new System.Windows.Shapes.Polygon
        {
            Points = [new(0, 58), new(27, 0), new(54, 58)], Fill = new LinearGradientBrush(Color.FromRgb(255, 209, 102), Color.FromRgb(239, 71, 111), 60),
            Stroke = Brushes.White, StrokeThickness = 2, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new(size * 0.4, -12, 0, 0), RenderTransform = new RotateTransform(-9, 27, 58),
        };
        ninu.Children.Add(hat);
        var hop = new TranslateTransform();
        ninu.RenderTransform = hop;
        return (ninu, earA, earB, hop);
    }

    void StartShow(DateTime midnight)
    {
        if (_show is not null) return;
        var year = DateTime.Now.Month == 12 ? DateTime.Now.Year + 1 : DateTime.Now.Year;
        var reduce = Cfg.ReduceMotion;
        var font = (FontFamily)FindResource("DisplayFont");
        var number = new TextBlock
        {
            Foreground = Brushes.White, FontSize = 92, FontWeight = FontWeights.Bold, FontFamily = font,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(),
        };
        var caption = new TextBlock
        {
            Foreground = Brushes.White, FontSize = 17, FontFamily = font, TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Text = "Almost there...",
        };
        var (ninu, earA, earB, hop) = PartyNinu();
        var scene = new NewYearScene();
        var show = _show = new Grid
        {
            Background = new LinearGradientBrush(Color.FromArgb(250, 10, 8, 32), Color.FromArgb(245, 46, 22, 78), 90),
            Cursor = Cursors.Hand, ClipToBounds = true,
        };
        foreach (var part in new UIElement[] { scene, number, caption, ninu }) show.Children.Add(part);
        show.SizeChanged += (_, _) =>
        {
            number.Margin = new(0, show.ActualHeight * 0.36 - 62, 0, 0);
            caption.Margin = new(0, show.ActualHeight * 0.08, 0, 0);
        };
        show.MouseLeftButtonUp += (_, _) => EndShow();
        var root = (Grid)Content;
        Grid.SetColumnSpan(show, Math.Max(1, root.ColumnDefinitions.Count));
        Grid.SetRowSpan(show, Math.Max(1, root.RowDefinitions.Count));
        Panel.SetZIndex(show, 40);
        root.Children.Add(show);
        show.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(500)));
        if (!reduce) scene.Start();

        _volumeBefore = SpotifyVolume.Get();
        if (_volumeBefore is { } v) SpotifyVolume.Set(v * 0.2f);

        void Jump(double height)
        {
            if (reduce) return;
            hop.BeginAnimation(TranslateTransform.YProperty, Frames((-height, 160), (0, 340), (-height / 3, 470), (0, 600)));
            earA.BeginAnimation(RotateTransform.AngleProperty, Frames((-12, 130), (4, 300), (0, 450)));
            earB.BeginAnimation(RotateTransform.AngleProperty, Frames((12, 160), (-4, 330), (0, 480)));
        }

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        var last = -1;
        timer.Tick += (_, _) =>
        {
            if (_show != show) { timer.Stop(); scene.Stop(); return; }
            var left = (midnight - DateTime.Now).TotalSeconds;
            scene.Left = left;
            if (left > 0)
            {
                var second = (int)Math.Ceiling(left);
                if (second == last) return;
                last = second;
                number.Text = second.ToString();
                if (second <= 3) number.Foreground = new SolidColorBrush(Color.FromRgb(255, 209, 102));
                var pop = new DoubleAnimation(reduce ? 1 : 1.45, 1, TimeSpan.FromMilliseconds(420)) { EasingFunction = new CubicEase() };
                number.RenderTransform.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
                number.RenderTransform.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
                Jump(second <= 3 ? 18 : 7);
                return;
            }
            if (last != 0)
            {
                last = 0;
                number.Visibility = Visibility.Collapsed;
                caption.FontSize = 26;
                caption.FontWeight = FontWeights.Bold;
                caption.Margin = new(0, show.ActualHeight * 0.1, 0, 0);
                caption.Text = reduce ? $"Happy New Year {year}! :3" : "Happy New Year! :3";
                if (Stats.Total > 0) caption.Inlines.Add(new System.Windows.Documents.Run($"\n{Stats.Total:N0} lines shared together")
                    { FontSize = 14, FontWeight = FontWeights.Normal });
                if (!reduce) scene.Celebrate(year);
                if (_volumeBefore is { } before) SpotifyVolume.Set(before);
                _volumeBefore = null;
                _jumpAt = 0;
            }
            if (left < -22) { EndShow(); return; }
            if (Environment.TickCount64 >= _jumpAt) { _jumpAt = Environment.TickCount64 + 900; Jump(22); }
        };
        timer.Start();
    }

    long _jumpAt;

    void EndShow()
    {
        if (_volumeBefore is { } before) SpotifyVolume.Set(before);
        _volumeBefore = null;
        if (_show is null) return;
        ((Grid)Content).Children.Remove(_show);
        _show = null;
    }
}
