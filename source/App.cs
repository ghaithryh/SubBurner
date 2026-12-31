// The window of SubBurner. The converting itself is in Engine.cs, the layout in Window.xaml.
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;

[assembly: AssemblyTitle("SubBurner")]
[assembly: AssemblyProduct("SubBurner")]
[assembly: AssemblyVersion("1.0.0.0")]

namespace TvConverter
{
    public class Command : ICommand
    {
        readonly Action run;
        public Command(Action a) { run = a; }
        public bool CanExecute(object p) { return true; }
        public void Execute(object p) { run(); }
        public event EventHandler CanExecuteChanged { add { } remove { } }
    }

    public enum State { Reading, InCloud, Downloading, Ready, NeedsChoice, Waiting, Converting, Done, Failed, Stopped }

    // A small coloured label such as "1080p" or "x265".
    public class Badge
    {
        public string Text { get; private set; }
        public Brush Back { get; private set; }
        public Brush Fore { get; private set; }
        public Badge(string text, string back, string fore) { Text = text; Back = Job.Frozen(back); Fore = Job.Frozen(fore); }
    }

    // One video in the list.
    public class Job : INotifyPropertyChanged
    {
        static readonly Brush Calm = Frozen("#A5B0C7"), Good = Frozen("#62D9AC"), Bad = Frozen("#FF9A94"), Warn = Frozen("#FFC98A");
        public static Brush Frozen(string c) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(c)); b.Freeze(); return b; }

        public static readonly Track NoSubtitles = new Track { Kind = TrackKind.None, Label = "No subtitles" };

        public string Path { get; private set; }
        public string Name { get { return System.IO.Path.GetFileNameWithoutExtension(Path); } }
        public string RemoveName { get { return "Remove " + Name; } }
        public VideoInfo Info;
        public string Result;
        public CancellationTokenSource Cancel = new CancellationTokenSource();
        public ObservableCollection<Track> Subtitles { get; private set; }
        public List<Track> Audios { get; private set; }
        public Command Remove { get; set; }
        public Command UseForAll { get; set; }
        public Command DownloadNow { get; set; }
        public Command AddSubtitle { get; set; }
        public Command Play { get; set; }

        State state; string status = ""; double progress; bool hasOthers; Track subtitle, audio;

        public Job(string path)
        {
            Path = path; Subtitles = new ObservableCollection<Track>(); Audios = new List<Track>();
            var size = File.Exists(path) ? new FileInfo(path).Length / 1048576.0 : 0;
            Size = size >= 1000 ? (size / 1024).ToString("0.0") + " GB" : Math.Max(1, Math.Round(size)) + " MB";
            MakeBadges(File.Exists(path) && Engine.IsCloudOnly(path));
        }

        public event PropertyChangedEventHandler PropertyChanged;
        void Changed() { var h = PropertyChanged; if (h != null) h(this, new PropertyChangedEventArgs("")); }

        public State State { get { return state; } }
        public void Set(State s, string text) { state = s; status = text; progress = 0; Changed(); }
        public void SetProgress(double p, string text) { progress = p; status = text; Changed(); }

        public Track Subtitle { get { return subtitle; } set { if (value == null) return; subtitle = value; if (state == State.NeedsChoice || state == State.Failed || state == State.Stopped) Set(State.Ready, ""); else if (state == State.Ready) status = ""; Changed(); } }
        public Track Audio { get { return audio; } set { if (value == null) return; audio = value; Changed(); } }
        public bool HasOthers { get { return hasOthers; } set { if (hasOthers != value) { hasOthers = value; Changed(); } } }

        ImageSource thumb;
        public ImageSource Thumb { get { return thumb; } set { thumb = value; Changed(); } }
        public string PlaceholderIcon { get { return Info == null && (state == State.InCloud || state == State.Downloading) ? "\uE753" : "\uE714"; } }
        public string ClipFolder;   // where test clips of this video live, once one was made
        public static string Describe(double later) { return later == 0 ? "Original" : Math.Abs(later).ToString("0.0") + (later > 0 ? " s later" : " s earlier"); }
        public string Timing { get { return subtitle == null || subtitle.Later == 0 ? "" : "Subtitles " + Describe(subtitle.Later); } }
        public void SetTiming(double later) { subtitle.Later = Math.Round(Math.Max(-600, Math.Min(600, later)), 1); Changed(); }
        public bool CanTime { get { return Info != null && subtitle != null && subtitle.Kind != TrackKind.None && CanChoose && !IsDone; } }
        public string Size { get; private set; }
        public bool HasLength { get { return Info != null && Info.Duration > 0; } }
        public string Length { get { return HasLength ? TimeSpan.FromSeconds(Math.Round(Info.Duration)).ToString(Info.Duration >= 3600 ? "h':'mm':'ss" : "m':'ss") : ""; } }
        List<Badge> badges = new List<Badge>();
        public List<Badge> Badges { get { return badges; } }

        void MakeBadges(bool cloud)
        {
            badges = new List<Badge>();
            if (cloud) badges.Add(new Badge("iCloud", "#20394F", "#8CCBFF"));
            badges.Add(new Badge(System.IO.Path.GetExtension(Path).TrimStart('.').ToUpperInvariant(), "#2B3447", "#C3CCDF"));
            if (Info == null) return;
            var w = Math.Max(Info.Width, Info.Height);
            badges.Add(new Badge(w >= 3000 ? "4K" : w >= 1900 ? "1080p" : w >= 1200 ? "720p" : "SD", "#1D4038", "#7BE0BA"));
            var c = Info.Codec == "hevc" ? "x265" : Info.Codec == "h264" ? "x264" : Info.Codec.ToUpperInvariant();
            if (c != "") badges.Add(new Badge(c, "#3D2C55", "#D3B5FF"));
            if (Info.Hdr) badges.Add(new Badge("HDR", "#4A3320", "#FFC98A"));
        }
        public string Status { get { return status; } }
        public Brush StatusBrush { get { return state == State.Done ? Good : state == State.Failed ? Bad : state == State.NeedsChoice || state == State.Ready ? Warn : Calm; } }
        public double Progress { get { return progress; } }
        public bool HasStatus { get { return !string.IsNullOrEmpty(status); } }
        public bool ShowChoices { get { return Info != null && state != State.Done; } }
        public bool CanChoose { get { return state != State.Waiting && state != State.Converting; } }
        public bool ShowAudio { get { return Audios.Select(a => a.Language).Distinct().Count() > 1; } }
        public bool ShowDownload { get { return state == State.InCloud; } }
        public bool ShowProgress { get { return state == State.Converting || state == State.Downloading; } }
        public bool CanRemove { get { return state != State.Converting; } }
        public bool IsDone { get { return state == State.Done; } }
        public bool CanConvert { get { return state == State.InCloud || state == State.Ready || state == State.NeedsChoice || state == State.Stopped || state == State.Failed; } }

        // Fills the menus after the video was read, using the languages picked last time.
        public void Loaded(VideoInfo info, Prefs prefs)
        {
            Info = info; MakeBadges(false);
            var keep = Subtitles.Where(t => t.Kind == TrackKind.File).ToList();   // files the user added before reading finished
            Subtitles.Clear();
            foreach (var t in keep.Concat(info.Subtitles.Where(t => !keep.Any(k => k.FilePath == t.FilePath && t.FilePath != null))).Concat(new[] { NoSubtitles })) Subtitles.Add(t);
            Audios = info.Audio;
            audio = Match(Audios, prefs.AudioKey, prefs.AudioLanguage) ?? info.MainAudio;
            var match = keep.FirstOrDefault() ?? Match(Subtitles, prefs.SubtitleKey, prefs.SubtitleLanguage);
            subtitle = match ?? Subtitles[0];
            if (Subtitles.Count == 1) Set(State.Ready, "No subtitles found for this video. Add a subtitle file, or it will be converted without subtitles.");
            else if (match == null && prefs.SubtitleLanguage != "" && Subtitles.Count > 2)
                Set(State.NeedsChoice, "No " + prefs.SubtitleLanguage + " subtitles in this one. Check the choice above.");
            else Set(State.Ready, "");
        }

        public static Track Match(IEnumerable<Track> tracks, string key, string language)
        {
            if (string.IsNullOrEmpty(language)) return null;
            return tracks.FirstOrDefault(t => t.Key == key) ?? tracks.FirstOrDefault(t => t.Language == language);
        }

        public void AddFile(string file)
        {
            var t = Subtitles.FirstOrDefault(x => string.Equals(x.FilePath, file, StringComparison.OrdinalIgnoreCase));
            if (t == null) { t = Engine.SubtitleFromFile(file); Subtitles.Insert(0, t); }
            Subtitle = t;
        }
    }

    // Choices remembered between uses, in settings.txt next to the app.
    public class Prefs
    {
        public string SubtitleKey = "", SubtitleLanguage = "", AudioKey = "", AudioLanguage = "", Folder;
        public int FontSize = 18;
        readonly string file;
        public Prefs(string path)
        {
            file = path; Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "TV Ready");
            if (!File.Exists(file)) return;
            foreach (var line in File.ReadAllLines(file))
            {
                int i = line.IndexOf('='); if (i < 0) continue; var v = line.Substring(i + 1); int n;
                switch (line.Substring(0, i))
                {
                    case "SubtitleKey": SubtitleKey = v; break;
                    case "SubtitleLanguage": SubtitleLanguage = v; break;
                    case "AudioKey": AudioKey = v; break;
                    case "AudioLanguage": AudioLanguage = v; break;
                    case "Folder": if (v != "") Folder = v; break;
                    case "FontSize": if (int.TryParse(v, out n) && n >= 10 && n <= 40) FontSize = n; break;
                }
            }
        }
        public void Save()
        {
            try { File.WriteAllLines(file, new[] { "SubtitleKey=" + SubtitleKey, "SubtitleLanguage=" + SubtitleLanguage, "AudioKey=" + AudioKey, "AudioLanguage=" + AudioLanguage, "Folder=" + Folder, "FontSize=" + FontSize }); }
            catch (IOException) { } catch (UnauthorizedAccessException) { }   // only the remembered choices are lost
        }
    }

    // White text with a black edge, sized the way the converter draws it on the real picture.
    public class SubtitleSample : FrameworkElement
    {
        public string Text = "";
        public double Size = 18, Aspect = 16.0 / 9;
        protected override void OnRender(DrawingContext d)
        {
            if (Text == "" || ActualWidth < 10) return;
            double h = Math.Min(ActualHeight, ActualWidth / Aspect), w = h * Aspect, line = h / 288;
            var rtl = Text[0] >= 0x590 && Text[0] <= 0x8FF;
#pragma warning disable 618
            var t = new FormattedText(Text, System.Globalization.CultureInfo.CurrentUICulture, rtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight, new Typeface("Arial"), Size * 0.895 * line, Brushes.White);
#pragma warning restore 618
            t.TextAlignment = TextAlignment.Center; t.MaxTextWidth = w * 0.94;
            // Centre by the drawn shape itself, which works the same for right-to-left text.
            var g = t.BuildGeometry(new Point(0, (ActualHeight + h) / 2 - 16 * line - t.Height)).Clone();
            if (g.Bounds.IsEmpty) return;
            g.Transform = new TranslateTransform(ActualWidth / 2 - (g.Bounds.Left + g.Bounds.Right) / 2, 0);
            d.DrawGeometry(null, new Pen(Brushes.Black, 2.4 * line + 0.8) { LineJoin = PenLineJoin.Round }, g);
            d.DrawGeometry(Brushes.White, null, g);
        }
    }

    public class MainWindow
    {
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
        readonly SubtitleSample sample = new SubtitleSample(), bigSample = new SubtitleSample();
        public readonly Window Win;
        public readonly ObservableCollection<Job> Jobs = new ObservableCollection<Job>();
        readonly Prefs prefs;
        readonly SemaphoreSlim reading = new SemaphoreSlim(2);
        readonly int[] sizes = { 15, 18, 22, 26 };
        Job current; bool running, stopping, closing;

        T Find<T>(string name) where T : class { return Win.FindName(name) as T; }

        public MainWindow(Prefs p)
        {
            prefs = p;
            var asm = Assembly.GetExecutingAssembly();
            using (var s = asm.GetManifestResourceStream("Window.xaml")) Win = (Window)XamlReader.Load(s);
            using (var s = asm.GetManifestResourceStream("app.ico")) Win.Icon = BitmapFrame.Create(s, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            Win.MaxHeight = SystemParameters.WorkArea.Height; Win.Height = Math.Min(Win.Height, Win.MaxHeight);
            Win.StateChanged += (s, e) => { if (Win.WindowState == WindowState.Maximized) Win.MaxHeight = double.PositiveInfinity; };

            // Dark title bar in the colour of the window.
            Win.SourceInitialized += (s, e) =>
            {
                var h = new System.Windows.Interop.WindowInteropHelper(Win).Handle; int dark = 1, colour = 0x1D1410;   // 0xBBGGRR
                DwmSetWindowAttribute(h, 20, ref dark, 4); DwmSetWindowAttribute(h, 35, ref colour, 4);
            };
            Find<Grid>("Screen").Children.Add(sample); Find<Grid>("BigScreen").Children.Insert(1, bigSample);
            var list = Find<ListBox>("List"); list.ItemsSource = Jobs;
            list.SelectionChanged += (s, e) => { if (e.OriginalSource == list) ShowPreview(); };
            // Using anything inside a card also selects it, so the TV always shows the video being worked on.
            Action<RoutedEventArgs> select = e => { var f = e.OriginalSource as FrameworkElement; var j = f == null ? null : f.DataContext as Job; if (j != null && Jobs.Contains(j)) list.SelectedItem = j; };
            list.AddHandler(UIElement.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((s, e) => select(e)));
            list.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler((s, e) => select(e)));
            Jobs.CollectionChanged += (s, e) => Refresh();
            for (int i = 0; i < sizes.Length; i++)
            {
                // The same choice is in the side panel and in the big preview.
                var n = sizes[i]; RadioButton b = Find<RadioButton>("Size" + i), bigB = Find<RadioButton>("BigSize" + i); b.IsChecked = bigB.IsChecked = n == prefs.FontSize;
                b.Checked += (s, e) => { bigB.IsChecked = true; prefs.FontSize = n; prefs.Save(); ShowPreview(); };
                bigB.Checked += (s, e) => { b.IsChecked = true; };
            }

            Find<Button>("Choose").Click += (s, e) => ChooseVideos();
            Find<Button>("AddMore").Click += (s, e) => ChooseVideos();
            Find<Button>("ClearDone").Click += (s, e) => { foreach (var j in Jobs.Where(x => x.IsDone).ToList()) Jobs.Remove(j); };
            Find<Button>("ChangeFolder").Click += (s, e) => ChangeFolder();
            Find<Button>("OpenFolder").Click += (s, e) => { Directory.CreateDirectory(prefs.Folder); Process.Start("explorer.exe", "\"" + prefs.Folder + "\""); };
            Find<Button>("Go").Click += (s, e) => { if (running) Stop(); else Start(); };
            Find<Button>("NoticeButton").Click += (s, e) => { if (!Engine.FindTools()) ShowMissingTools(); else Say(null); Refresh(); };

            Win.DragOver += (s, e) => { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
            Win.DragEnter += (s, e) => LightUp(true);
            Win.DragLeave += (s, e) => LightUp(false);
            Win.Drop += (s, e) =>
            {
                LightUp(false);
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                var over = e.OriginalSource as FrameworkElement;
                if (files != null) Add(files, over == null ? null : over.DataContext as Job);
            };
            Win.Closing += OnClosing;
            Win.Closed += (s, e) => { CloseBig(); StopTest(); foreach (var j in Jobs) if (j.ClipFolder != null) Engine.TryDelete(j.ClipFolder); };

            // The side panel and the big preview have the same timing and test buttons.
            foreach (var where in new[] { "", "Big" })
            {
                foreach (var step in new Dictionary<string, double> { { "Earlier1", -1 }, { "Earlier01", -0.1 }, { "Later01", 0.1 }, { "Later1", 1 } })
                {
                    var by = step.Value;
                    Find<System.Windows.Controls.Primitives.RepeatButton>(where + step.Key).Click += (s, e) => { var j = Selected; if (j != null && j.CanTime) j.SetTiming(j.Subtitle.Later + by); };
                }
                Find<Button>(where + "TimingReset").Click += (s, e) => { var j = Selected; if (j != null && j.CanTime) j.SetTiming(0); };
                for (int i = 0; i < 3; i++) { var n = i; Find<Button>(where + "Test" + i).Click += (s, e) => { StopTest(); testPlace = n; var _ = Test(); }; }
            }
            Find<Button>("TimingAll").Click += (s, e) => { var j = Selected; if (j != null && j.CanTime) foreach (var o in Jobs.Where(x => x != j && x.CanTime)) o.SetTiming(j.Subtitle.Later); };
            Find<Button>("TestStop").Click += (s, e) => { StopTest(); ShowPreview(); };
            foreach (var p1 in new[] { Player, BigPlayer })
            {
                var player = p1;
                player.MediaEnded += (s, e) => { player.Position = TimeSpan.Zero; player.Play(); };
                player.MediaFailed += (s, e) => { StopTest(); ShowPreview(); TestSay("Windows couldn't play the test clip."); };
            }
            Find<Border>("Tv").MouseLeftButtonUp += (s, e) => OpenBig();
            Find<Button>("Bigger").Click += (s, e) => OpenBig();
            Find<Button>("BigClose").Click += (s, e) => CloseBig();
            Find<Grid>("BigScreen").MouseLeftButtonUp += (s, e) => PauseBig();
            var big = Find<Grid>("Big");
            big.MouseLeftButtonUp += (s, e) => { if (e.OriginalSource == big) CloseBig(); };
            big.KeyDown += (s, e) => { if (e.Key == Key.Space && e.OriginalSource == big) { PauseBig(); e.Handled = true; } };
            Win.PreviewKeyDown += (s, e) => { if (e.Key == Key.Escape && BigOpen) { CloseBig(); e.Handled = true; } };
            redo.Tick += (s, e) => { redo.Stop(); if (testing != null) { var _ = Test(); } };
            // Scrolling the list must not change a menu the pointer happens to be over.
            EventManager.RegisterClassHandler(typeof(ComboBox), UIElement.PreviewMouseWheelEvent, new MouseWheelEventHandler((s, e) =>
            {
                if (((ComboBox)s).IsDropDownOpen) return;
                e.Handled = true;
                ((UIElement)VisualTreeHelper.GetParent((ComboBox)s)).RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = UIElement.MouseWheelEvent });
            }));

            if (!Engine.FindTools()) ShowMissingTools();
            Refresh();
        }

        void LightUp(bool on)
        {
            var r = Find<System.Windows.Shapes.Rectangle>("DropLine");
            r.Fill = Job.Frozen(on ? "#2B2230" : "#151B27"); r.Stroke = Job.Frozen(on ? "#FF8468" : "#46526E");
        }

        static bool HasOwnStyle(Track t)
        {
            var ext = t.FilePath == null ? "" : System.IO.Path.GetExtension(t.FilePath).ToLowerInvariant();
            return t.Kind == TrackKind.Image || t.Codec == "ass" || t.Codec == "ssa" || ext == ".ass" || ext == ".ssa";
        }

        // ---------- test clips ----------

        static readonly double[] Places = { 0.08, 0.5, 0.9 };
        static readonly string[] PlaceNames = { "near the start", "in the middle", "near the end" };
        readonly System.Windows.Threading.DispatcherTimer redo = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        Job testing; int testPlace; string testedWith, clip; CancellationTokenSource testCancel;

        Job Selected { get { return Find<ListBox>("List").SelectedItem as Job; } }
        public MediaElement Player { get { return Find<MediaElement>("Player"); } }
        public MediaElement BigPlayer { get { return Find<MediaElement>("BigPlayer"); } }
        bool BigOpen { get { return Find<Grid>("Big").Visibility == Visibility.Visible; } }
        bool bigPaused; double clipStart, clipLater;

        void TestSay(string text, string bigText = null) { Find<TextBlock>("TestText").Text = text; Find<TextBlock>("BigText").Text = bigText ?? text; }

        // Plays the clip in the big preview when it is open, otherwise on the little TV. Never both, or the sound would double.
        void PlayClip(TimeSpan from, bool paused = false)
        {
            Player.Visibility = Visibility.Visible; sample.Visibility = Visibility.Hidden;
            if (!BigOpen) { StartAt(Player, from, false); return; }
            if (Player.Source == null || Player.Source.LocalPath != clip) Player.Source = new Uri(clip);
            Player.Pause();
            BigPlayer.Visibility = Visibility.Visible; bigSample.Visibility = Visibility.Hidden; ShowPaused(paused);
            StartAt(BigPlayer, from, paused);
        }

        // A player ignores where to start until its file is open. So start without sound, jump there, and only then let it be heard (or hold it).
        async void StartAt(MediaElement player, TimeSpan at, bool paused)
        {
            var mine = clip; var big = player == BigPlayer;
            if (player.Source == null || player.Source.LocalPath != mine) player.Source = new Uri(mine);
            player.IsMuted = at > TimeSpan.Zero || paused; player.Play();
            for (int i = 0; i < 200 && player.IsMuted; i++)
            {
                await Task.Delay(20);
                if (clip != mine || BigOpen != big) return;   // something newer is playing now
                if (!player.NaturalDuration.HasTimeSpan) continue;
                if (player.Position < at) { player.Position = at; continue; }
                if (paused && bigPaused) { player.Pause(); player.Position = at; }
                break;
            }
            player.IsMuted = false;
        }
        void ShowPaused(bool paused) { bigPaused = paused; Find<Border>("BigPaused").Visibility = paused ? Visibility.Visible : Visibility.Collapsed; }

        void PauseBig()
        {
            if (!BigOpen || BigPlayer.Source == null) return;
            if (bigPaused) BigPlayer.Play(); else BigPlayer.Pause();
            ShowPaused(!bigPaused);
        }

        void OpenBig()
        {
            var j = Selected; if (BigOpen || j == null || !j.CanTime || running) return;
            var big = Find<Grid>("Big"); big.Visibility = Visibility.Visible; big.Focus();
            if (clip != null) PlayClip(Player.Position);
            else if (testing == null) { var _ = Test(); }
        }

        void CloseBig()
        {
            if (!BigOpen) return;
            var at = BigPlayer.Position; EmptyBig();
            Find<Grid>("Big").Visibility = Visibility.Collapsed; Find<Button>("Bigger").Focus();
            if (clip != null) PlayClip(at);
        }

        void EmptyBig() { BigPlayer.Stop(); BigPlayer.Close(); BigPlayer.Source = null; BigPlayer.Visibility = Visibility.Collapsed; bigSample.Visibility = Visibility.Visible; ShowPaused(false); }

        // Everything that changes how a clip looks. When this changes during a test, the clip is made again.
        string TestSettings(Job j) { return j.Subtitle.Label + "|" + j.Subtitle.Later + "|" + prefs.FontSize + "|" + (j.Audio == null ? "" : j.Audio.Label); }

        async Task Test()
        {
            var j = Selected; if (j == null || !j.CanTime || running) return;
            if (testCancel != null) testCancel.Cancel();
            var mine = testCancel = new CancellationTokenSource();
            testing = j; testedWith = TestSettings(j);
            TestSay(clip == null ? "Making a test clip..." : "Updating the clip...");
            Find<Button>("TestStop").Visibility = Visibility.Visible;
            if (j.ClipFolder == null) j.ClipFolder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tv-converter-" + Guid.NewGuid().ToString("N"));
            var problem = "";
            try
            {
                var place = testPlace; var sub = j.Subtitle; var later = sub.Later; var audio = j.Audio; var size = prefs.FontSize; double at = 0;
                var made = await Task.Run(() => Engine.MakeClip(j.Path, j.Info, sub, audio, size, later, Places[place], j.ClipFolder, out at, mine.Token));
                if (mine != testCancel || mine.IsCancellationRequested) return;
                // A new size or timing of the same clip carries on from the same line, a little earlier when the timing moved.
                var from = TimeSpan.Zero; var hold = BigOpen && bigPaused;
                if (clip != null && clipStart == at)
                {
                    from = (BigOpen ? BigPlayer : Player).Position;
                    if (later != clipLater && !hold) from = TimeSpan.FromSeconds(Math.Max(0, from.TotalSeconds - 2));
                }
                clip = made; clipStart = at; clipLater = later; PlayClip(from, hold);
                var t = TimeSpan.FromSeconds(at);
                var playing = "Playing " + PlaceNames[place] + ", from " + t.ToString(at >= 3600 ? "h':'mm':'ss" : "m':'ss") + ". ";
                TestSay(playing + "Click the TV to see it bigger.", playing + "Click the picture to pause.");
                return;
            }
            catch (OperationCanceledException) { return; }
            catch (FriendlyException e) { problem = e.Message; }
            catch (IOException) { problem = "The test clip couldn't be made. The video may be in use or moved."; }
            catch (UnauthorizedAccessException) { problem = "Windows won't let SubBurner open this file."; }
            if (mine == testCancel) { StopTest(); TestSay(problem); }
        }

        void StopTest()
        {
            redo.Stop();
            if (testCancel != null) { testCancel.Cancel(); testCancel = null; }
            if (testing == null) return;
            testing = null; clip = null;
            Player.Stop(); Player.Close(); Player.Source = null; Player.Visibility = Visibility.Collapsed; sample.Visibility = Visibility.Visible;
            EmptyBig(); TestSay(""); Find<Button>("TestStop").Visibility = Visibility.Collapsed;
        }

        void ShowTiming(Job j)
        {
            if (testing != null)
            {
                if (testing != j || running || !j.CanTime) { StopTest(); CloseBig(); }
                else if (testedWith != TestSettings(j)) { testedWith = TestSettings(j); redo.Stop(); redo.Start(); }
            }
            var can = j != null && j.CanTime; var later = can ? j.Subtitle.Later : 0;
            var bar = Find<Border>("TimingBar"); bar.IsEnabled = can; bar.Opacity = can ? 1 : 0.45;
            Find<FrameworkElement>("TestBar").IsEnabled = can && !running;
            if (!can || running) CloseBig();
            Find<Button>("Bigger").Visibility = can && !running ? Visibility.Visible : Visibility.Collapsed;
            var tv = Find<Border>("Tv"); tv.Cursor = can && !running ? Cursors.Hand : null; tv.ToolTip = can && !running ? "Open a bigger preview" : null;
            foreach (var where in new[] { "", "Big" })
            {
                Find<TextBlock>(where + "TimingText").Text = Job.Describe(later);
                Find<TextBlock>(where + "TimingText").Foreground = Job.Frozen(later == 0 ? "#F1F4FA" : "#FF8468");
            }
            Find<Button>("TimingReset").Visibility = later != 0 ? Visibility.Visible : Visibility.Collapsed;
            Find<Button>("BigTimingReset").Visibility = later != 0 ? Visibility.Visible : Visibility.Hidden;
            Find<Button>("TimingAll").Visibility = later != 0 && Jobs.Any(x => x != j && x.CanTime) ? Visibility.Visible : Visibility.Collapsed;
            var text = Find<TextBlock>("TestText");
            if (testing == null && (text.Text == "" || text.Text.StartsWith("Not in sync?")) ) text.Text = can && !running ? "Not in sync? Play a test clip, then adjust." : "";
        }

        // Puts the selected video on the little TV, with a sample line at the chosen size.
        void ShowPreview()
        {
            ShowTiming(Selected);
            var j = Find<ListBox>("List").SelectedItem as Job; var pic = Find<Image>("Picture");
            var src = j != null && j.Thumb != null ? j.Thumb : (ImageSource)Win.FindResource("Scene");
            if (pic.Source != src)
            {
                pic.Source = src; Find<Image>("Glow").Source = src; Find<Image>("BigPicture").Source = src;
                if (SystemParameters.ClientAreaAnimation) pic.BeginAnimation(UIElement.OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0.25, 1, TimeSpan.FromMilliseconds(260)));
            }
            var sub = j == null ? null : j.Subtitle;
            bool own = sub != null && HasOwnStyle(sub), none = sub != null && sub.Kind == TrackKind.None;
            sample.Size = prefs.FontSize; sample.Aspect = src.Width / src.Height;
            sample.Text = own || none ? "" : sub != null && sub.Language == "Arabic" ? "\u0647\u0643\u0630\u0627 \u0633\u062A\u0638\u0647\u0631 \u0627\u0644\u062A\u0631\u062C\u0645\u0629" : "This is how your subtitles will look";
            sample.InvalidateVisual();
            bigSample.Size = sample.Size; bigSample.Aspect = sample.Aspect; bigSample.Text = sample.Text; bigSample.InvalidateVisual();
            Find<FrameworkElement>("BigSizes").Visibility = own ? Visibility.Collapsed : Visibility.Visible;
            Find<FrameworkElement>("BigOwnSize").Visibility = own ? Visibility.Visible : Visibility.Collapsed;
            var note = Find<TextBlock>("SizeNote");
            note.Text = own ? "This video's subtitles come with their own size and style." : none ? "This video will have no subtitles." : "";
            note.Visibility = note.Text == "" ? Visibility.Collapsed : Visibility.Visible;
            Find<TextBlock>("PreviewName").Text = Find<TextBlock>("BigName").Text = j == null ? "Preview" : j.Name;
        }

        void Say(string text, string button = "Dismiss")
        {
            Find<Border>("Notice").Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
            Find<TextBlock>("NoticeText").Text = text ?? ""; Find<Button>("NoticeButton").Content = button;
        }

        void ShowMissingTools()
        {
            Say("SubBurner needs the free FFmpeg tool. Open Terminal, run  winget install Gyan.FFmpeg  and then press Check again.", "Check again");
        }

        void Refresh()
        {
            var any = Jobs.Count > 0;
            Find<Grid>("Empty").Visibility = any ? Visibility.Collapsed : Visibility.Visible;
            Find<DockPanel>("Header").Visibility = any ? Visibility.Visible : Visibility.Collapsed;
            var list = Find<ListBox>("List"); if (any && list.SelectedItem == null) list.SelectedIndex = 0;
            foreach (var j in Jobs) j.HasOthers = Jobs.Count(x => x.Info != null && !x.IsDone) > 1;
            int ready = Jobs.Count(j => j.CanConvert), done = Jobs.Count(j => j.IsDone);
            var waiting = Jobs.Count(j => j.State == State.Waiting || j.State == State.Converting || (running && j.State == State.Downloading));
            Find<TextBlock>("Heading").Text = running ? (waiting == 1 ? "Converting the last video" : "Converting, " + waiting + " videos to go")
                : done == Jobs.Count ? (done == 1 ? "Your video is ready" : "All " + done + " videos are ready") : Jobs.Count == 1 ? "1 video" : Jobs.Count + " videos";
            Find<Button>("ClearDone").Visibility = done > 0 ? Visibility.Visible : Visibility.Collapsed;
            var go = Find<Button>("Go");
            go.Content = running ? (stopping ? "Stopping..." : "Stop") : ready > 1 ? "Convert " + ready + " videos" : "Convert";
            go.IsEnabled = running ? !stopping : ready > 0 && Engine.FindTools();
            go.Style = (Style)Win.FindResource(running ? "StopStyle" : "Primary"); go.Tag = running ? "\uE71A" : "\uE768";
            Find<Button>("ChangeFolder").IsEnabled = !running;
            for (int i = 0; i < sizes.Length; i++) Find<RadioButton>("Size" + i).IsEnabled = !running;
            ShowPreview();
            var f = Find<TextBlock>("FolderText");
            f.ToolTip = prefs.Folder; f.Text = System.IO.Path.GetFileName(prefs.Folder.TrimEnd('\\')); if (f.Text == "") f.Text = prefs.Folder;
            Win.TaskbarItemInfo.ProgressState = running ? TaskbarItemProgressState.Normal : TaskbarItemProgressState.None;
        }

        // ---------- adding videos ----------

        void ChooseVideos()
        {
            var d = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "Choose videos", Filter = "Videos and subtitles|" + string.Join(";", Engine.VideoExt.Concat(Engine.SubExt).Select(x => "*" + x)) };
            if (d.ShowDialog(Win) == true) Add(d.FileNames, null);
        }

        public void Add(IEnumerable<string> paths, Job over)
        {
            Say(null);
            var videos = new List<string>(); var subs = new List<string>(); int others = 0;
            foreach (var p in paths)
            {
                try
                {
                    if (Directory.Exists(p)) videos.AddRange(Directory.GetFiles(p, "*", SearchOption.AllDirectories).Where(Engine.IsVideo).OrderBy(x => x, StringComparer.CurrentCultureIgnoreCase));
                    else if (Engine.IsVideo(p)) videos.Add(p);
                    else if (Engine.IsSubtitle(p)) subs.Add(p);
                    else others++;
                }
                catch (IOException) { others++; } catch (UnauthorizedAccessException) { others++; }
            }
            foreach (var v in videos.Where(v => !Jobs.Any(j => !j.IsDone && j.Path.Equals(v, StringComparison.OrdinalIgnoreCase)))) AddVideo(v);
            foreach (var s in subs)
            {
                var open = Jobs.Where(j => j.CanChoose && !j.IsDone).ToList();
                var job = over != null && open.Contains(over) ? over : open.FirstOrDefault(j => Engine.SubtitleBelongsTo(s, j.Path)) ?? (open.Count == 1 ? open[0] : null);
                if (job != null) job.AddFile(s);
                else Say(open.Count == 0 ? "Add the video first, then its subtitle file." : "Drop \"" + System.IO.Path.GetFileName(s) + "\" onto the video it belongs to.");
            }
            if (videos.Count == 0 && subs.Count == 0) Say(others > 0 ? "That isn't a video. SubBurner opens files such as .mkv and .mp4." : "There are no videos in that folder.");
            Refresh();
        }

        void AddVideo(string path)
        {
            var j = new Job(path);
            j.Remove = new Command(() => { j.Cancel.Cancel(); Jobs.Remove(j); if (j.ClipFolder != null) { var f = j.ClipFolder; Task.Run(() => Engine.TryDelete(f)); } });
            j.UseForAll = new Command(() => UseForAll(j));
            j.DownloadNow = new Command(async () => { await Read(j, true); });
            j.Play = new Command(() => { if (File.Exists(j.Result)) Process.Start(j.Result); else Say("That copy is no longer in the folder."); });
            j.AddSubtitle = new Command(() =>
            {
                var d = new Microsoft.Win32.OpenFileDialog { Title = "Choose a subtitle file", InitialDirectory = System.IO.Path.GetDirectoryName(path), Filter = "Subtitles|" + string.Join(";", Engine.SubExt.Select(x => "*" + x)) };
                if (d.ShowDialog(Win) == true) { j.AddFile(d.FileName); Refresh(); }
            });
            j.PropertyChanged += (s, e) => { if (j == Find<ListBox>("List").SelectedItem && !j.ShowProgress) ShowPreview(); };
            Jobs.Add(j);
            if (Engine.IsCloudOnly(path)) j.Set(State.InCloud, "It will be downloaded when you press Convert.");
            else { var _ = Read(j, false); }
        }

        void UseForAll(Job from)
        {
            int missing = 0;
            foreach (var j in Jobs.Where(x => x != from && x.Info != null && x.CanChoose && !x.IsDone))
            {
                var t = from.Subtitle.Kind == TrackKind.None ? Job.NoSubtitles : Job.Match(j.Subtitles, from.Subtitle.Key, from.Subtitle.Language);
                if (t != null) j.Subtitle = t; else missing++;
                if (from.Audio != null) j.Audio = Job.Match(j.Audios, from.Audio.Key, from.Audio.Language);
            }
            Remember(from);
            Say(missing == 0 ? null : missing == 1 ? "1 video has no matching subtitles, so it was left as it was." : missing + " videos have no matching subtitles, so they were left as they were.");
            Refresh();
        }

        void Remember(Job j)
        {
            if (j.Subtitle != null && j.Subtitle.Language != "") { prefs.SubtitleKey = j.Subtitle.Key; prefs.SubtitleLanguage = j.Subtitle.Language; }
            if (j.ShowAudio && j.Audio != null && j.Audio.Language != "") { prefs.AudioKey = j.Audio.Key; prefs.AudioLanguage = j.Audio.Language; }
            prefs.Save();
        }

        static string Left(TimeSpan? t)
        {
            if (t == null) return "";
            var m = (int)Math.Round(t.Value.TotalMinutes);
            return t.Value.TotalSeconds < 50 ? ", less than a minute left" : m <= 1 ? ", about a minute left" : ", about " + m + " minutes left";
        }

        // Shows progress at most a few times a second, always on the window's thread.
        ProgressHandler Reporter(Job j, string verb, CancellationToken cancel)
        {
            var last = Stopwatch.StartNew(); bool first = true;
            return (f, left) =>
            {
                if (!first && last.ElapsedMilliseconds < 250) return;
                first = false; last.Restart();
                Win.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (cancel.IsCancellationRequested || !j.ShowProgress) return;
                    j.SetProgress(f, verb + " " + (int)(f * 100) + "%" + Left(left));
                    if (j == current) Win.TaskbarItemInfo.ProgressValue = f;
                }));
            };
        }

        // Finds out what is inside a video. Downloads it from iCloud first when asked to.
        async Task<bool> Read(Job j, bool download)
        {
            var cancel = j.Cancel.Token;
            j.Set(download ? State.Downloading : State.Reading, download ? "Downloading from iCloud" : "Looking for subtitles"); Refresh();
            try
            {
                await reading.WaitAsync(cancel);
                try
                {
                    var report = Reporter(j, "Downloading from iCloud", cancel);
                    var info = await Task.Run(() => { if (download) Engine.Download(j.Path, report, cancel); return Engine.Probe(j.Path, cancel); });
                    j.Loaded(info, prefs); var _ = LoadPicture(j);
                    return true;
                }
                finally { reading.Release(); }
            }
            catch (OperationCanceledException) { j.Cancel = new CancellationTokenSource(); j.Set(download ? State.InCloud : State.Stopped, "Stopped."); }
            catch (FriendlyException e) { j.Set(State.Failed, e.Message); }
            catch (IOException) { j.Set(State.Failed, download ? "The download from iCloud didn't work. Check your internet connection and that iCloud is signed in." : "This file can't be opened. Another app may be using it."); }
            catch (UnauthorizedAccessException) { j.Set(State.Failed, "Windows won't let SubBurner open this file."); }
            finally { Refresh(); }
            return false;
        }

        async Task LoadPicture(Job j)
        {
            try
            {
                var token = j.Cancel.Token; await reading.WaitAsync(token);
                byte[] png; try { png = await Task.Run(() => Engine.Thumbnail(j.Path, j.Info, token)); } finally { reading.Release(); }
                if (png != null) j.Thumb = BitmapFrame.Create(new MemoryStream(png), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            }
            // The picture is only decoration: without it the card keeps its placeholder.
            catch (OperationCanceledException) { } catch (IOException) { } catch (UnauthorizedAccessException) { } catch (NotSupportedException) { } catch (FormatException) { }
        }

        // ---------- converting ----------

        public async void Start()
        {
            var todo = Jobs.Where(j => j.CanConvert).ToList(); if (todo.Count == 0) return;
            var picked = todo.FirstOrDefault(j => j.Info != null); if (picked != null) Remember(picked);
            running = true; stopping = false; Say(null); Engine.KeepAwake(true);
            foreach (var j in todo) j.Set(State.Waiting, "Waiting");
            Refresh();
            int ok = 0, bad = 0;
            foreach (var j in todo)
            {
                if (stopping) break;
                if (!Jobs.Contains(j)) continue;
                current = j;
                if (j.Info == null)
                {
                    if (!await Read(j, Engine.IsCloudOnly(j.Path))) { if (!stopping && Jobs.Contains(j)) bad++; continue; }
                    // First time we see inside this one: only go on when the choice is clear.
                    if (j.State == State.NeedsChoice || j.Subtitles.Count == 1 || (prefs.SubtitleLanguage == "" && j.Subtitles.Count > 2))
                    { j.Set(State.NeedsChoice, "Choose the subtitles above, then press Convert again."); bad++; Refresh(); continue; }
                }
                if (await ConvertOne(j)) ok++; else if (!stopping) bad++;
            }
            foreach (var j in todo.Where(x => x.State == State.Waiting)) j.Set(j.Info != null ? State.Ready : Engine.IsCloudOnly(j.Path) ? State.InCloud : State.Stopped, "");
            running = false; stopping = false; current = null; Engine.KeepAwake(false);
            Refresh();
            if (closing) { Win.Close(); return; }
            if (bad > 0) Say(bad == 1 ? "1 video still needs your attention." : bad + " videos still need your attention.");
            if (ok > 0 && !Win.IsActive) System.Media.SystemSounds.Asterisk.Play();
        }

        async Task<bool> ConvertOne(Job j)
        {
            var cancel = j.Cancel.Token;
            j.Set(State.Converting, "Getting ready"); Find<ListBox>("List").SelectedItem = j; Find<ListBox>("List").ScrollIntoView(j); Refresh();
            try
            {
                var report = Reporter(j, "Converting", cancel); var folder = prefs.Folder; var size = prefs.FontSize; var sub = j.Subtitle; var audio = j.Audio;
                j.Result = await Task.Run(() => Engine.ConvertVideo(j.Path, j.Info, sub, audio, size, sub.Later, folder, report, cancel));
                j.Set(State.Done, "Ready to cast. Saved as " + System.IO.Path.GetFileName(j.Result));
                return true;
            }
            catch (OperationCanceledException) { j.Cancel = new CancellationTokenSource(); j.Set(State.Stopped, "Stopped. Nothing was saved."); }
            catch (FriendlyException e) { j.Set(State.Failed, e.Message); }
            catch (IOException e) { j.Set(State.Failed, "The copy couldn't be saved. " + e.Message); }
            catch (UnauthorizedAccessException) { j.Set(State.Failed, "Windows won't let SubBurner save in that folder. Choose another one below."); }
            finally { Refresh(); }
            return false;
        }

        public void Stop() { stopping = true; if (current != null) current.Cancel.Cancel(); Refresh(); }

        void ChangeFolder()
        {
            using (var d = new System.Windows.Forms.FolderBrowserDialog { Description = "Where should the TV copies go?", SelectedPath = prefs.Folder })
                if (d.ShowDialog() == System.Windows.Forms.DialogResult.OK) { prefs.Folder = d.SelectedPath; prefs.Save(); Refresh(); }
        }

        void OnClosing(object sender, CancelEventArgs e)
        {
            if (!running) { foreach (var j in Jobs) j.Cancel.Cancel(); return; }
            e.Cancel = true;
            if (closing) return;
            if (MessageBox.Show(Win, "A video is still being converted. Stop and close?", "SubBurner", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            if (!running) { Win.Dispatcher.BeginInvoke(new Action(Win.Close)); return; }
            closing = true; Stop();   // closes itself once the half-made copy is cleaned up
        }
    }

    public static class Program
    {
        [STAThread]
        public static void Main(string[] args)
        {
            var app = new Application();
            app.DispatcherUnhandledException += (s, e) =>
            {
                MessageBox.Show("Something went wrong: " + e.Exception.Message, "SubBurner", MessageBoxButton.OK, MessageBoxImage.Error);
                e.Handled = true;
            };
            Task.Run(() => { try { Engine.CleanOldWork(); } catch (IOException) { } catch (UnauthorizedAccessException) { } });
#if TEST
            Test.Run(app, args);
#else
            var w = new MainWindow(new Prefs(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.txt")));
            if (args.Length > 0) w.Win.Loaded += (s, e) => w.Add(args, null);
            app.Run(w.Win);
#endif
        }
    }
}
