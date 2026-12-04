using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace AgentsiiLiveAlerts
{
    static class Program
    {
        public const string Version = "1.2.1";

        [STAThread]
        public static int Main(string[] args)
        {
            TlsHelper.EnableTlsForHttp();
            TlsHelper.Log = AppLog.Write;
            try
            {
                var app = new Application();
                app.ShutdownMode = ShutdownMode.OnMainWindowClose;
                var gui = new Gui();
                app.Run(gui.Window);
                return 0;
            }
            catch (Exception e)
            {
                MessageBox.Show("agentsii Live Alerts could not start:\n" + e.Message, "agentsii Live Alerts", MessageBoxButton.OK, MessageBoxImage.Error);
                return 1;
            }
        }
    }

    static class Settings
    {
        static string FilePath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "agentsii", "LiveAlerts", "settings.json"); }
        }
        public static string LoadUsername()
        {
            try
            {
                if (!File.Exists(FilePath)) return "agentsii";
                var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(FilePath));
                object v;
                if (d != null && d.TryGetValue("username", out v) && v != null && v.ToString().Trim().Length > 0) return v.ToString();
            }
            catch { }
            return "agentsii";
        }
        static Dictionary<string, object> ReadAll()
        {
            try
            {
                if (File.Exists(FilePath))
                    return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(FilePath)) ?? new Dictionary<string, object>();
            }
            catch { }
            return new Dictionary<string, object>();
        }
        static void WriteAll(Dictionary<string, object> d)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                File.WriteAllText(FilePath, new JavaScriptSerializer().Serialize(d), new UTF8Encoding(false));
            }
            catch { }
        }
        static string Str(Dictionary<string, object> d, string k, string def)
        {
            object v;
            return d.TryGetValue(k, out v) && v != null ? Convert.ToString(v) : def;
        }
        public static void LoadNote(out string title, out string text, out bool visible)
        {
            var d = ReadAll();
            title = Str(d, "noteTitle", "");
            text = Str(d, "noteText", "وش أسوي الحين");
            visible = Str(d, "noteVisible", "False").ToLowerInvariant() == "true";
        }
        public static void SaveNote(string title, string text, bool visible)
        {
            var d = ReadAll();
            d["noteTitle"] = title; d["noteText"] = text; d["noteVisible"] = visible;
            WriteAll(d);
        }
        public static void SaveUsername(string u)
        {
            try
            {
                var d = ReadAll();
                d["username"] = u;
                WriteAll(d);
            }
            catch { }
        }
    }

    class LinkRow
    {
        public string Name, Path;
        public TextBox Box;
    }

    public class Gui
    {
        public Window Window;
        int port = 0;
        bool running = false;     // user pressed Start
        bool engineReady = false;
        readonly LocalServer server = new LocalServer();
        readonly DispatcherTimer timer = new DispatcherTimer();
        readonly List<LinkRow> links = new List<LinkRow>();
        readonly JavaScriptSerializer json = new JavaScriptSerializer();

        TextBox userBox; Button startBtn; TextBlock statusTitle, statusMsg, statusDetails; System.Windows.Shapes.Ellipse statusDot;
        TextBox noteTitle, noteText; TextBlock noteState;
        StackPanel linksPanel, localLinksPanel;
        readonly List<LinkRow> localLinks = new List<LinkRow>();

        public Gui()
        {
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("ui.xaml"))
                Window = (Window)XamlReader.Load(s);

            userBox = (TextBox)Window.FindName("UserBox");
            startBtn = (Button)Window.FindName("StartBtn");
            statusTitle = (TextBlock)Window.FindName("StatusTitle");
            statusMsg = (TextBlock)Window.FindName("StatusMsg");
            statusDot = (System.Windows.Shapes.Ellipse)Window.FindName("StatusDot");
            statusDetails = (TextBlock)Window.FindName("StatusDetails");
            noteTitle = (TextBox)Window.FindName("NoteTitle");
            noteText = (TextBox)Window.FindName("NoteText");
            noteState = (TextBlock)Window.FindName("NoteState");
            server.Log = AppLog.Write;
            linksPanel = (StackPanel)Window.FindName("LinksPanel");

            SetImage("LogoImg", "logo.png");
            SetImage("WordmarkImg", "wordmark.png");

            userBox.Text = Settings.LoadUsername();

            localLinksPanel = (StackPanel)Window.FindName("LocalLinksPanel");
            string[][] linkDefs = {
                new[] { "On-stream text", "/note" },
                new[] { "Alerts (follow / gift / like)", "/alert?tikfinity=1" },
                new[] { "Goal: followers", "/goal?type=followers&goal=100&tikfinity=1" },
                new[] { "Goal: likes", "/goal?type=likes&goal=5000&tikfinity=1" },
                new[] { "Live chat", "/chat?tikfinity=1" },
                new[] { "Bottom banner", "/banner" },
                new[] { "Starting soon", "/screen?type=starting&countdown=5:00" },
            };
            foreach (var d in linkDefs) { AddLink(d[0], d[1]); AddLocalLink(d[0], d[1]); }
            var localToggle = (Button)Window.FindName("LocalToggle");
            localToggle.Click += (s, e) =>
            {
                bool show = localLinksPanel.Visibility != Visibility.Visible;
                localLinksPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                localToggle.Content = show ? "Hide" : "Show";
            };

            // On-stream text
            string savedTitle, savedText; bool savedVisible;
            Settings.LoadNote(out savedTitle, out savedText, out savedVisible);
            noteTitle.Text = savedTitle;
            noteText.Text = savedText;
            var preset1 = (Button)Window.FindName("NotePreset1");
            var preset2 = (Button)Window.FindName("NotePreset2");
            preset1.Content = Preset1; preset2.Content = Preset2;
            preset1.FontFamily = ArabicFont; preset2.FontFamily = ArabicFont;
            noteTitle.FontFamily = ArabicFont; noteText.FontFamily = ArabicFont;
            preset1.Click += (s, e) => { noteText.Text = Preset1; ShowNote(true); };
            preset2.Click += (s, e) => { noteText.Text = Preset2; ShowNote(true); };
            ((Button)Window.FindName("NoteShow")).Click += (s, e) => ShowNote(true);
            ((Button)Window.FindName("NoteHide")).Click += (s, e) => ShowNote(false);
            noteText.KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) ShowNote(true); };
            noteTitle.KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) ShowNote(true); };
            var noteDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            noteDebounce.Tick += (s, e) => { noteDebounce.Stop(); if (noteVisible) PushNote(); };
            noteText.TextChanged += (s, e) => { noteDebounce.Stop(); noteDebounce.Start(); };
            noteTitle.TextChanged += (s, e) => { noteDebounce.Stop(); noteDebounce.Start(); };
            noteVisible = savedVisible;
            UpdateNoteState();

            ((Button)Window.FindName("LogCopy")).Click += (s, e) =>
            {
                try { Clipboard.SetText(ReadLog()); } catch { }
                var b = (Button)s; b.Content = "Copied";
                var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
                t.Tick += (a, c) => { b.Content = "Copy log"; t.Stop(); };
                t.Start();
            };
            ((Button)Window.FindName("LogShow")).Click += (s, e) => ShowLogWindow();

            startBtn.Click += (s, e) => Toggle();
            userBox.KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) Toggle(); };
            ((Button)Window.FindName("TestFollow")).Click += (s, e) => Test("follow");
            ((Button)Window.FindName("TestGift")).Click += (s, e) => Test("gift");
            ((Button)Window.FindName("TestLike")).Click += (s, e) => Test("like");
            ((Button)Window.FindName("TestChat")).Click += (s, e) => Test("chat");

            Window.Closing += (s, e) => StopEngine();
            Window.Loaded += (s, e) => { StartEngine(); FitToScreen(); };
            Window.ContentRendered += (s, e) => FitToScreen();

            timer.Interval = TimeSpan.FromSeconds(1);
            timer.Tick += (s, e) => PollStatus();
            timer.Start();
        }

        // On small / scaled screens (e.g. 1366x768 at 125%) shrink the content so the whole window fits the work area.
        bool fitted = false;
        void FitToScreen()
        {
            try
            {
                var wa = SystemParameters.WorkArea;
                double maxH = wa.Height - 8;
                var root = Window.Content as FrameworkElement;
                if (root == null) return;
                double scale = 1;
                if (Window.ActualHeight > maxH && Window.ActualHeight > 0) scale = maxH / Window.ActualHeight;
                if (Window.ActualWidth > wa.Width - 8) scale = Math.Min(scale, (wa.Width - 8) / Window.ActualWidth);
                if (scale < 0.999)
                {
                    // small / scaled screens: cap the window to the work area and let the content scroll
                    fitted = true;
                    Window.SizeToContent = SizeToContent.Manual;
                    Window.MaxHeight = maxH;
                    Window.Height = maxH;
                    if (scale < 0.9) { root.LayoutTransform = new ScaleTransform(scale, scale); }
                    if (!(root is ScrollViewer) && root is Panel)
                    {
                        // wrap content in a scroll viewer once
                        var parent = LogicalTreeHelper.GetParent(root) as Window;
                        if (parent != null)
                        {
                            parent.Content = null;
                            var sv = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
                            parent.Content = sv;
                        }
                    }
                }
                Window.UpdateLayout();
                if (Window.Top + Window.ActualHeight > wa.Bottom) Window.Top = Math.Max(wa.Top, wa.Bottom - Window.ActualHeight);
                if (Window.Left + Window.ActualWidth > wa.Right) Window.Left = Math.Max(wa.Left, wa.Right - Window.ActualWidth);
            }
            catch { }
        }

        void SetImage(string name, string res)
        {
            var img = Window.FindName(name) as Image;
            if (img == null) return;
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(res))
            {
                if (s == null) return;
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = s;
                bmp.EndInit();
                img.Source = bmp;
            }
        }

        void AddLink(string name, string path) { AddLinkTo(linksPanel, links, name, path); }
        void AddLocalLink(string name, string path) { AddLinkTo(localLinksPanel, localLinks, name, path); }

        void AddLinkTo(StackPanel panel, List<LinkRow> list, string name, string path)
        {
            var row = new LinkRow { Name = name, Path = path };
            var g = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(172) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var label = new TextBlock { Text = name, Foreground = new SolidColorBrush(Color.FromRgb(0xC7, 0xC7, 0xCF)), FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(label, 0);
            var box = new TextBox
            {
                IsReadOnly = true, Text = "http://127.0.0.1:21213" + path, FontFamily = new FontFamily("Consolas"), FontSize = 12.5,
                Foreground = new SolidColorBrush(Color.FromRgb(0xE5, 0xE5, 0xEA)), Background = new SolidColorBrush(Color.FromRgb(0x0C, 0x0C, 0x14)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)), Padding = new Thickness(8, 6, 4, 6),
                VerticalContentAlignment = VerticalAlignment.Center, FlowDirection = FlowDirection.LeftToRight
            };
            row.Box = box;
            Grid.SetColumn(box, 1);
            var small = (Style)Window.FindResource("SmallBtn");
            var copy = new Button { Content = "Copy", Style = small };
            copy.Click += (s, e) => { try { Clipboard.SetText(box.Text); copy.Content = "Copied"; var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) }; t.Tick += (a, b) => { copy.Content = "Copy"; t.Stop(); }; t.Start(); } catch { } };
            Grid.SetColumn(copy, 3);
            // "Select" highlights the URL (no external process is launched by this app).
            var open = new Button { Content = "Select", Style = small };
            open.Click += (s, e) => { try { box.Focus(); box.SelectAll(); } catch { } };
            Grid.SetColumn(open, 5);
            g.Children.Add(label); g.Children.Add(box); g.Children.Add(copy); g.Children.Add(open);
            panel.Children.Add(g);
            list.Add(row);
        }

        void SetStatus(string title, string msg, string color)
        {
            statusTitle.Text = title;
            statusMsg.Text = msg;
            statusDot.Fill = (Brush)new BrushConverter().ConvertFromString(color);
        }

        void StartEngine()
        {
            SetStatus("Starting...", "Preparing the local alert server.", "#F5A524");
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    server.Start();
                    int p = server.Port;
                    Window.Dispatcher.BeginInvoke(new Action(() => OnEngineReady(p)));
                }
                catch (Exception e)
                {
                    Window.Dispatcher.BeginInvoke(new Action(() => SetStatus("Could not start", e.Message, "#FF453A")));
                }
            });
        }

        void OnEngineReady(int p)
        {
            port = p;
            engineReady = true;
            server.SetNote(noteTitle.Text.Trim(), noteText.Text.Trim(), noteVisible);
            foreach (var l in links) l.Box.Text = LinkUrl(l.Path);
            foreach (var l in localLinks) l.Box.Text = LocalLinkUrl(l.Path);
            SetStatus("Ready", "Enter your TikTok username and press Start.", "#6E6E78");
        }

        void StopEngine()
        {
            try { server.Stop(); } catch { }
        }

        string Api(string path, string body)
        {
            // In-process call to the local server (no HTTP round-trip, no child process).
            if (path == "/api/status") return server.StatusJson();
            if (path == "/api/start")
            {
                var b = json.Deserialize<Dictionary<string, object>>(body ?? "{}");
                object u; string user = b != null && b.TryGetValue("username", out u) && u != null ? Convert.ToString(u) : "";
                server.StartLive(user);
                return "{\"ok\":true}";
            }
            if (path == "/api/stop") { server.StopLive(false); return "{\"ok\":true}"; }
            if (path == "/api/test")
            {
                var b = json.Deserialize<Dictionary<string, object>>(body ?? "{}");
                object t; server.InjectTest(b != null && b.TryGetValue("type", out t) && t != null ? Convert.ToString(t) : "follow", "");
                return "{\"ok\":true}";
            }
            return "{}";
        }

        public const string PublicBase = "https://agentsii-live.saad-cloud-2026.workers.dev";

        // Primary links: the public https pages (TikTok LIVE Studio rejects http://127.0.0.1 URLs).
        // They connect back to this app's local websocket.
        string LinkUrl(string path)
        {
            string u = PublicBase + path;
            if (port != 21213 && port != 0) u += (path.Contains("?") ? "&" : "?") + "port=" + port;
            return u;
        }

        string LocalLinkUrl(string path)
        {
            string u = "http://127.0.0.1:" + port + path;
            if (port != 21213) u += (path.Contains("?") ? "&" : "?") + "port=" + port;
            return u;
        }


        void Toggle()
        {
            if (!engineReady) return;
            if (!running)
            {
                string u = userBox.Text.Trim();
                if (u.Length == 0) { SetStatus("Enter a username", "Type your TikTok username, for example agentsii.", "#F5A524"); return; }
                Settings.SaveUsername(u.TrimStart('@'));
                running = true;
                startBtn.Content = "Stop";
                startBtn.Style = (Style)Window.FindResource("StopBtn");
                userBox.IsEnabled = false;
                string body = json.Serialize(new Dictionary<string, object> { { "username", u } });
                ThreadPool.QueueUserWorkItem(_ => { try { Api("/api/start", body); } catch { } });
                SetStatus("Connecting...", "Connecting to @" + u.TrimStart('@') + "...", "#F5A524");
            }
            else
            {
                running = false;
                startBtn.Content = "Start";
                startBtn.Style = (Style)Window.FindResource("PrimaryBtn");
                userBox.IsEnabled = true;
                ThreadPool.QueueUserWorkItem(_ => { try { Api("/api/stop", "{}"); } catch { } });
                SetStatus("Stopped", "Press Start to connect again.", "#6E6E78");
            }
        }

        void Test(string type)
        {
            if (!engineReady) return;
            string body = json.Serialize(new Dictionary<string, object> { { "type", type } });
            ThreadPool.QueueUserWorkItem(_ => { try { Api("/api/test", body); } catch { } });
        }

        bool polling = false;
        void PollStatus()
        {
            if (!engineReady || polling) return;
            polling = true;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string res = null;
                try { res = Api("/api/status", null); } catch { }
                Window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    polling = false;
                    if (res == null) return;
                    try
                    {
                        var d = json.Deserialize<Dictionary<string, object>>(res);
                        var counts = d.ContainsKey("counts") ? d["counts"] as Dictionary<string, object> : null;
                        if (counts != null)
                        {
                            SetCount("CntFollow", counts, "follow"); SetCount("CntGift", counts, "gift"); SetCount("CntLike", counts, "like");
                            SetCount("CntShare", counts, "share"); SetCount("CntChat", counts, "chat");
                        }
                        string st = d.ContainsKey("state") ? Convert.ToString(d["state"]) : "";
                        string msg = d.ContainsKey("message") ? Convert.ToString(d["message"]) : "";
                        switch (st)
                        {
                            case "connected":
                                SetStatus("Connected", msg, "#30D158");
                                if (!running)
                                {
                                    running = true;
                                    startBtn.Content = "Stop";
                                    startBtn.Style = (Style)Window.FindResource("StopBtn");
                                    userBox.IsEnabled = false;
                                }
                                break;
                            case "waiting": SetStatus("Waiting for LIVE", msg, "#F5A524"); break;
                            case "connecting": SetStatus("Connecting...", msg, "#F5A524"); break;
                            case "reconnecting": SetStatus("Reconnecting...", msg, "#FF9F0A"); break;
                            case "private": SetStatus("Private LIVE", "Your LIVE is private. Alerts need a public LIVE. (checking again every 30s)", "#FF9F0A"); break;
                            case "idle":
                                if (msg == "Ready") SetStatus("Ready", "Enter your TikTok username and press Start.", "#6E6E78");
                                else if (msg == "Stopped") SetStatus("Stopped", "Press Start to connect again.", "#6E6E78");
                                else SetStatus("Not connected", msg, "#FF453A");
                                if (msg.IndexOf("not found", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    running = false;
                                    startBtn.Content = "Start";
                                    startBtn.Style = (Style)Window.FindResource("PrimaryBtn");
                                    userBox.IsEnabled = true;
                                }
                                break;
                        }
                        // details line: room id + last error
                        string rid = d.ContainsKey("roomId") && d["roomId"] != null ? Convert.ToString(d["roomId"]) : "";
                        string lerr = d.ContainsKey("lastError") && d["lastError"] != null ? Convert.ToString(d["lastError"]) : "";
                        string det = "";
                        if (rid.Length > 0 && st != "idle") det = "Room ID: " + rid;
                        if (lerr.Length > 0 && st != "connected" && st != "idle") det += (det.Length > 0 ? "   ·   " : "") + "Last error: " + lerr;
                        if (statusDetails != null)
                        {
                            statusDetails.Text = det;
                            statusDetails.Visibility = det.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                        }
                    }
                    catch { }
                }));
            });
        }

        const string Preset1 = "وش أسوي الحين";
        const string Preset2 = "وش تبون الحين؟ اكتبوا بالتعليقات";
        static readonly FontFamily ArabicFont = new FontFamily("IBM Plex Sans Arabic, Segoe UI, Tahoma");
        bool noteVisible = false;

        void ShowNote(bool visible)
        {
            noteVisible = visible;
            PushNote();
        }

        void PushNote()
        {
            string title = noteTitle.Text.Trim(), text = noteText.Text.Trim();
            bool vis = noteVisible;
            Settings.SaveNote(title, text, vis);
            server.SetNote(title, text, vis);
            UpdateNoteState();
        }

        void UpdateNoteState()
        {
            if (noteState == null) return;
            noteState.Text = noteVisible ? "Showing on stream" : "Hidden";
            noteState.Foreground = (Brush)new BrushConverter().ConvertFromString(noteVisible ? "#30D158" : "#6E6E78");
        }

        static string ReadLog()
        {
            try
            {
                if (!File.Exists(AppLog.FilePath)) return AppLog.RecentText();
                using (var fs = new FileStream(AppLog.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var r = new StreamReader(fs, Encoding.UTF8))
                {
                    string all = r.ReadToEnd();
                    // last ~300 lines
                    var lines = all.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
                    int from = Math.Max(0, lines.Length - 300);
                    return string.Join(Environment.NewLine, lines, from, lines.Length - from);
                }
            }
            catch { return AppLog.RecentText(); }
        }

        // In-app log viewer (no external process such as Notepad is launched).
        void ShowLogWindow()
        {
            var w = new Window
            {
                Title = "agentsii Live Alerts - Log", Width = 820, Height = 520, Owner = Window,
                Background = (Brush)new BrushConverter().ConvertFromString("#07070C"), WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            var dock = new DockPanel { Margin = new Thickness(14) };
            var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            var path = new TextBlock { Text = "Log file: " + AppLog.FilePath, Foreground = (Brush)new BrushConverter().ConvertFromString("#8E8E98"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            var refresh = new Button { Content = "Refresh", Style = (Style)Window.FindResource("SmallBtn") };
            var copy = new Button { Content = "Copy log", Style = (Style)Window.FindResource("SmallBtn"), Margin = new Thickness(6, 0, 0, 0) };
            var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            btns.Children.Add(refresh); btns.Children.Add(copy);
            DockPanel.SetDock(btns, Dock.Right);
            bar.Children.Add(btns); bar.Children.Add(path);
            DockPanel.SetDock(bar, Dock.Top);
            var box = new TextBox
            {
                IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = new FontFamily("Consolas"), FontSize = 12.5, FlowDirection = FlowDirection.LeftToRight,
                Foreground = (Brush)new BrushConverter().ConvertFromString("#E5E5EA"),
                Background = (Brush)new BrushConverter().ConvertFromString("#0C0C14"),
                BorderBrush = (Brush)new BrushConverter().ConvertFromString("#26FFFFFF"), Padding = new Thickness(8)
            };
            Action load = () => { box.Text = ReadLog(); box.ScrollToEnd(); };
            refresh.Click += (s, e) => load();
            copy.Click += (s, e) => { try { Clipboard.SetText(box.Text); } catch { } };
            dock.Children.Add(bar); dock.Children.Add(box);
            w.Content = dock;
            load();
            w.Show();
        }

        void SetCount(string name, Dictionary<string, object> counts, string key)
        {
            var tb = Window.FindName(name) as TextBlock;
            object v;
            if (tb != null && counts.TryGetValue(key, out v)) tb.Text = Convert.ToString(v);
        }
    }

}
