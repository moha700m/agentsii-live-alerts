using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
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
        public const string Version = "1.0.0";

        [STAThread]
        public static int Main(string[] args)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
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

    static class Payload
    {
        public static string Root
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agentsii", "LiveAlerts", "v" + Program.Version);
            }
        }

        // Extracts the embedded engine (Node runtime + connector + overlays) once per version.
        public static string Ensure()
        {
            string root = Root;
            string marker = Path.Combine(root, ".ready");
            if (File.Exists(marker) && File.Exists(Path.Combine(root, "node.exe")) && File.Exists(Path.Combine(root, "engine", "server.mjs")))
                return root;

            string tmp = root + ".tmp" + Process.GetCurrentProcess().Id;
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            Directory.CreateDirectory(tmp);
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"))
            using (var zip = new ZipArchive(s, ZipArchiveMode.Read))
            {
                foreach (var entry in zip.Entries)
                {
                    string dest = Path.GetFullPath(Path.Combine(tmp, entry.FullName));
                    if (!dest.StartsWith(Path.GetFullPath(tmp), StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.IsNullOrEmpty(entry.Name)) { Directory.CreateDirectory(dest); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                    using (Stream src = entry.Open())
                    using (FileStream dst = new FileStream(dest, FileMode.Create, FileAccess.Write))
                        src.CopyTo(dst);
                }
            }
            File.WriteAllText(Path.Combine(tmp, ".ready"), Program.Version);
            if (Directory.Exists(root)) { try { Directory.Delete(root, true); } catch { } }
            if (!Directory.Exists(root)) Directory.Move(tmp, root);
            else { try { Directory.Delete(tmp, true); } catch { } }
            return root;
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
        public static void SaveUsername(string u)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                File.WriteAllText(FilePath, new JavaScriptSerializer().Serialize(new Dictionary<string, object> { { "username", u } }), new UTF8Encoding(false));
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
        Process engine;
        int port = 0;
        bool running = false;     // user pressed Start
        bool engineReady = false;
        readonly DispatcherTimer timer = new DispatcherTimer();
        readonly List<LinkRow> links = new List<LinkRow>();
        readonly JavaScriptSerializer json = new JavaScriptSerializer();
        string engineDir;

        TextBox userBox; Button startBtn; TextBlock statusTitle, statusMsg; System.Windows.Shapes.Ellipse statusDot;
        StackPanel linksPanel;

        public Gui()
        {
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("ui.xaml"))
                Window = (Window)XamlReader.Load(s);

            userBox = (TextBox)Window.FindName("UserBox");
            startBtn = (Button)Window.FindName("StartBtn");
            statusTitle = (TextBlock)Window.FindName("StatusTitle");
            statusMsg = (TextBlock)Window.FindName("StatusMsg");
            statusDot = (System.Windows.Shapes.Ellipse)Window.FindName("StatusDot");
            linksPanel = (StackPanel)Window.FindName("LinksPanel");

            SetImage("LogoImg", "logo.png");
            SetImage("WordmarkImg", "wordmark.png");

            userBox.Text = Settings.LoadUsername();

            AddLink("Alerts (follow / gift / like)", "/alert?tikfinity=1");
            AddLink("Goal: followers", "/goal?type=followers&goal=100&tikfinity=1");
            AddLink("Goal: likes", "/goal?type=likes&goal=5000&tikfinity=1");
            AddLink("Live chat", "/chat?tikfinity=1");
            AddLink("Bottom banner", "/banner");
            AddLink("Starting soon", "/screen?type=starting&countdown=5:00");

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
                if (scale < 0.999 && !fitted)
                {
                    fitted = true;
                    root.LayoutTransform = new ScaleTransform(scale, scale);
                    Window.Width = Window.Width * scale;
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

        void AddLink(string name, string path)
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
            var open = new Button { Content = "Open", Style = small };
            open.Click += (s, e) => { try { Process.Start(new ProcessStartInfo(box.Text) { UseShellExecute = true }); } catch { } };
            Grid.SetColumn(open, 5);
            g.Children.Add(label); g.Children.Add(box); g.Children.Add(copy); g.Children.Add(open);
            linksPanel.Children.Add(g);
            links.Add(row);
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
                    engineDir = Payload.Ensure();
                    var psi = new ProcessStartInfo
                    {
                        FileName = Path.Combine(engineDir, "node.exe"),
                        Arguments = "\"" + Path.Combine(engineDir, "engine", "server.mjs") + "\"",
                        WorkingDirectory = engineDir,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    };
                    engine = new Process { StartInfo = psi, EnableRaisingEvents = true };
                    engine.OutputDataReceived += (s, e) =>
                    {
                        if (e.Data == null) return;
                        int i = e.Data.IndexOf("AGENTSII_READY port=", StringComparison.Ordinal);
                        if (i >= 0)
                        {
                            int p;
                            if (int.TryParse(e.Data.Substring(i + "AGENTSII_READY port=".Length).Trim(), out p))
                            {
                                Window.Dispatcher.BeginInvoke(new Action(() => OnEngineReady(p)));
                            }
                        }
                    };
                    engine.ErrorDataReceived += (s, e) => { };
                    engine.Exited += (s, e) =>
                    {
                        Window.Dispatcher.BeginInvoke(new Action(() =>
                        {
                            engineReady = false;
                            SetStatus("Server stopped", "The local alert server stopped. Close and reopen the app.", "#FF453A");
                        }));
                    };
                    engine.Start();
                    // Tie engine lifetime to this app (kill engine if the app is closed or crashes)
                    Job.Attach(engine);
                    engine.BeginOutputReadLine();
                    engine.BeginErrorReadLine();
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
            foreach (var l in links) l.Box.Text = "http://127.0.0.1:" + port + l.Path;
            SetStatus("Ready", "Enter your TikTok username and press Start.", "#6E6E78");
        }

        void StopEngine()
        {
            try { if (engine != null && !engine.HasExited) { engine.Kill(); } } catch { }
        }

        string Api(string path, string body)
        {
            var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + path);
            req.Timeout = 4000;
            req.Proxy = null;
            if (body != null)
            {
                req.Method = "POST";
                req.ContentType = "application/json";
                byte[] b = Encoding.UTF8.GetBytes(body);
                req.ContentLength = b.Length;
                using (var s = req.GetRequestStream()) s.Write(b, 0, b.Length);
            }
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var r = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                return r.ReadToEnd();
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
                    }
                    catch { }
                }));
            });
        }

        void SetCount(string name, Dictionary<string, object> counts, string key)
        {
            var tb = Window.FindName(name) as TextBlock;
            object v;
            if (tb != null && counts.TryGetValue(key, out v)) tb.Text = Convert.ToString(v);
        }
    }

    // Windows Job Object: child engine is terminated when this app exits.
    static class Job
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string name);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, IntPtr lpInfo, uint cbInfo);
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit; public long PerJobUserTimeLimit; public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize; public UIntPtr MaximumWorkingSetSize; public uint ActiveProcessLimit;
            public UIntPtr Affinity; public uint PriorityClass; public uint SchedulingClass;
        }
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct IO_COUNTERS { public ulong a, b, c, d, e, f; }
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation; public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit; public UIntPtr JobMemoryLimit; public UIntPtr PeakProcessMemoryUsed; public UIntPtr PeakJobMemoryUsed;
        }

        static IntPtr handle = IntPtr.Zero;
        public static void Attach(Process p)
        {
            try
            {
                if (handle == IntPtr.Zero)
                {
                    handle = CreateJobObject(IntPtr.Zero, null);
                    var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                    info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                    int len = System.Runtime.InteropServices.Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
                    IntPtr ptr = System.Runtime.InteropServices.Marshal.AllocHGlobal(len);
                    System.Runtime.InteropServices.Marshal.StructureToPtr(info, ptr, false);
                    SetInformationJobObject(handle, 9, ptr, (uint)len);
                    System.Runtime.InteropServices.Marshal.FreeHGlobal(ptr);
                }
                AssignProcessToJobObject(handle, p.Handle);
            }
            catch { }
        }
    }
}
