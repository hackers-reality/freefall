using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Freefall.Desktop
{
    sealed partial class Desktop
    {
        readonly Window window;
        readonly bool testing;
        readonly Voice voice;
        readonly TextBox request, activity, model;
        readonly PasswordBox key;
        readonly ComboBox scope, mode, target, provider;
        readonly Button run, stop;
        readonly TextBlock status;
        readonly Stopwatch escape = new Stopwatch();
        Session session;
        bool starting;

        sealed class Provider
        {
            public readonly string Name, Vendor, Model, Hint;
            public readonly bool Hosted;
            public Provider(string name, string vendor, string model, string hint, bool hosted = false)
            {
                Name = name; Vendor = vendor; Model = model; Hint = hint; Hosted = hosted;
            }
            public override string ToString() { return Name; }
        }

        static readonly Provider[] Providers = {
            new Provider("Offline commands", "offline", "", "No API key needed. Try scroll down, type hello or press tab. For open-ended requests, choose a model."),
            new Provider("Ollama", "ollama", "qwen3-vl:8b", "Use a vision model already running in Ollama on this PC (port 11434)."),
            new Provider("LM Studio", "lmstudio", "", "Start LM Studio’s local server on port 1234. Enter your loaded vision model’s ID."),
            new Provider("OpenAI", "openai", "gpt-6-luna", "Use a vision model available on your OpenAI API account.", true),
            new Provider("Anthropic", "anthropic", "claude-haiku-4-5", "Enter a Claude vision model ID available on your Anthropic API account.", true),
            new Provider("Google Gemini", "gemini", "gemini-3.1-flash-lite", "Use a vision model available with your Google Gemini API key.", true),
            new Provider("OpenRouter", "openrouter", "anthropic/claude-haiku-5.5", "OpenRouter routes the task to the selected model provider. Use a vision model ID such as vendor/model.", true)
        };

        Provider Selected { get { return (Provider)provider.SelectedItem; } }
        bool Simulated { get { return scope.SelectedIndex == 0; } }
        bool Acting { get { return !Simulated && mode.SelectedIndex == 1; } }
        bool Busy { get { return session != null || starting; } }
        T Get<T>(string name) where T : FrameworkElement { return (T)window.FindName(name); }
        static Brush Paint(string color) { return (Brush)new BrushConverter().ConvertFromString(color); }
        static Visibility Visible(bool on) { return on ? Visibility.Visible : Visibility.Collapsed; }

        [STAThread]
        public static int Main(string[] args)
        {
            bool test = args.Length == 1 && args[0] == "--smoke-test";
            try
            {
                var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                bool first;
                using (var signal = new EventWaitHandle(false, EventResetMode.AutoReset,
                    test ? null : @"Local\FreefallDesktop.Show.v1", out first))
                {
                    if (!first && !test) { signal.Set(); return 0; }
                    var desktop = new Desktop(test);
                    app.MainWindow = desktop.window;
                    if (test)
                    {
                        desktop.window.ShowActivated = false;
                        desktop.window.ShowInTaskbar = false;
                        desktop.window.WindowStartupLocation = WindowStartupLocation.Manual;
                        desktop.window.Left = -28000;
                        desktop.window.Top = -28000;
                        desktop.window.ContentRendered += desktop.SmokeTest;
                    }
                    var waiter = ThreadPool.RegisterWaitForSingleObject(signal, (s, timedOut) =>
                        app.Dispatcher.BeginInvoke(new Action(desktop.ShowMain)), null, Timeout.Infinite, false);
                    try { return app.Run(desktop.window); }
                    finally { waiter.Unregister(null); }
                }
            }
            catch (Exception error)
            {
                if (test) File.WriteAllText(Path.Combine(Session.Directory, "smoke.txt"), error.ToString());
                else MessageBox.Show("Could not open Freefall Desktop. " + error.Message, "Freefall Desktop", MessageBoxButton.OK, MessageBoxImage.Error);
                return 1;
            }
        }

        Desktop(bool test)
        {
            testing = test;
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Main.xaml"))
                window = (Window)XamlReader.Load(stream);
            window.MaxHeight = SystemParameters.WorkArea.Height;
            window.MaxWidth = SystemParameters.WorkArea.Width;
            request = Get<TextBox>("Request");
            activity = Get<TextBox>("Activity");
            status = Get<TextBlock>("Status");
            provider = Get<ComboBox>("Provider");
            model = Get<TextBox>("Model");
            key = Get<PasswordBox>("ApiKey");
            scope = Get<ComboBox>("Scope");
            mode = Get<ComboBox>("Mode");
            target = Get<ComboBox>("Target");
            run = Get<Button>("Run");
            stop = Get<Button>("Stop");
            voice = new Voice(window.Dispatcher, OnTranscript);
            provider.ItemsSource = Providers;
            provider.SelectionChanged += delegate { ChangeProvider(); };
            provider.SelectedIndex = 0;
            scope.SelectionChanged += delegate { mode.SelectedIndex = 0; ChangeScope(); };
            mode.SelectionChanged += delegate { ChangeScope(); };
            target.DropDownOpened += delegate { RefreshApps(); };
            request.TextChanged += delegate { Get<TextBlock>("Placeholder").Visibility = Visible(request.Text.Length == 0); };
            request.PreviewKeyDown += async (s, e) => {
                if (e.Key == Key.Enter && !e.IsRepeat)
                {
                    e.Handled = true;
                    if (!Acting) await Submit();
                    else run.Focus();
                }
            };
            Get<Button>("Demo").Click += async delegate {
                if (Busy || voice.Active || !Simulated || Selected != Providers[0]) return;
                Draft("Show demo");
                await Submit();
            };
            Get<Button>("Scroll").Click += delegate { Draft("scroll down"); };
            Get<Button>("Type").Click += delegate { Draft("type hello"); };
            Get<Button>("Clear").Click += delegate { activity.Clear(); State("Ready"); };
            Get<Button>("Models").Click += delegate { Settings(Get<Border>("Settings").Visibility != Visibility.Visible); };
            Get<Button>("SettingsDone").Click += delegate { Settings(false); request.Focus(); };
            run.Click += async delegate { await Submit(); };
            stop.Click += delegate { Stop(); };
            WireKeys(window);
            WireMic(Get<Button>("Talk"));
            Shell();
            window.Loaded += delegate { if (!testing) request.Focus(); };
        }

        void Draft(string text)
        {
            request.Text = text;
            request.CaretIndex = text.Length;
            request.Focus();
        }

        void Settings(bool show)
        {
            Get<Border>("Settings").Visibility = Visible(show);
            Get<ScrollViewer>("Body").ScrollToTop();
        }

        void ChangeProvider()
        {
            key.Clear();
            model.Text = Selected.Model;
            Get<TextBlock>("ModelName").Text = Selected.Name;
            Get<TextBlock>("ProviderHint").Text = Selected.Hint;
            Get<StackPanel>("KeyBox").Visibility = Visible(Selected.Hosted);
            Get<StackPanel>("ModelBox").Visibility = Visible(Selected != Providers[0]);
            // The simulator never calls a hosted model or reads a real app.
            scope.SelectedIndex = Selected == Providers[0] ? 0 : 1;
            scope.IsEnabled = Selected == Providers[0];
            mode.SelectedIndex = 0;
            ChangeScope();
        }

        void ChangeScope()
        {
            State("Ready");
            activity.Text = Simulated
                ? "Start with Show demo to see a sample plan. Or choose Scroll down, then Preview to try your own command."
                : Acting ? "To try scrolling, maximize a long document, choose its app here, then select Scroll down and Run in app."
                : "Open the app, select its name above, then choose Preview. You can review what will be shared before Freefall starts.";
            UpdateControls();
        }

        void RefreshApps()
        {
            string name = target.Text;
            var names = new System.Collections.Generic.SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in Process.GetProcesses())
            using (p)
            {
                try
                {
                    if (p.MainWindowHandle == IntPtr.Zero) continue;
                    string exe = p.ProcessName;
                    if (!new[] { "WindowsTerminal", "ApplicationFrameHost", "Freefall Desktop", "freefall-windows" }
                        .Contains(exe, StringComparer.OrdinalIgnoreCase)) names.Add(exe);
                }
                catch (InvalidOperationException) { } // Closed as we enumerated it.
                catch (System.ComponentModel.Win32Exception) { }
            }
            target.ItemsSource = names;
            target.Text = name;
        }

        void UpdateControls()
        {
            bool idle = !Busy && !voice.Active;
            run.Visibility = Visible(!Busy);
            run.IsEnabled = idle;
            run.Content = Acting ? "Run in app  →" : "Preview   →";
            stop.Visibility = Visible(Busy);
            stop.IsEnabled = session != null && !session.Stopped;
            mode.IsEnabled = !Simulated;
            request.IsReadOnly = !idle;
            Get<Button>("Demo").Visibility = Visible(Simulated);
            Get<Button>("Talk").IsEnabled = !Busy;
            Get<Button>("Models").IsEnabled = idle;
            Get<Button>("Clear").IsEnabled = idle;
            Get<WrapPanel>("Examples").IsEnabled = idle;
            Get<StackPanel>("Options").IsEnabled = idle;
            Get<Border>("Settings").IsEnabled = idle;
            Get<StackPanel>("TargetBox").Visibility = Visible(!Simulated);
            Get<TextBlock>("ScopeHint").Text = Simulated ? "Offline preview. No screen capture, clicks or typing in your apps."
                : Acting ? "Takes actions in the selected app. Keep its window visible. Press Esc twice to stop."
                : "Uses the selected app’s screen and text to plan. No clicks or typing.";
            Get<TextBlock>("TalkText").Text = voice.Active ? "Listening…" : "Hold to talk";
            if (bubble != null)
            {
                bubbleMic.Visibility = Visible(!Busy);
                bubbleMic.Content = voice.Active ? "Listening…" : "Hold to talk";
                bubbleStop.Visibility = Visible(Busy);
            }
        }

        void WireKeys(Window host)
        {
            host.PreviewKeyDown += (s, e) => {
                if (e.IsRepeat) return;
                if (e.Key == Key.F8) { e.Handled = true; Listen(); }
                if (e.Key == Key.Escape)
                {
                    if (voice.Active) { voice.Dispose(); UpdateControls(); State("Dictation cancelled"); }
                    else if (Busy && escape.IsRunning && escape.ElapsedMilliseconds < 750) Stop();
                    escape.Restart();
                }
            };
            host.PreviewKeyUp += (s, e) => { if (e.Key == Key.F8) voice.Release(); };
            host.Deactivated += delegate { voice.Release(); };
        }

        void WireMic(Button mic)
        {
            mic.PreviewMouseLeftButtonDown += (s, e) => {
                e.Handled = true;
                if (mic.CaptureMouse()) Listen();
            };
            mic.PreviewMouseLeftButtonUp += (s, e) => { e.Handled = true; mic.ReleaseMouseCapture(); voice.Release(); };
            mic.LostMouseCapture += delegate { voice.Release(); };
            mic.PreviewKeyDown += (s, e) => { if (e.Key == Key.Space && !e.IsRepeat) Listen(); };
            mic.PreviewKeyUp += (s, e) => { if (e.Key == Key.Space) voice.Release(); };
        }

        void Listen()
        {
            if (Busy || voice.Active) return;
            try
            {
                voice.Start();
                State("Listening on this PC  ·  Release to review", "#B44421");
                UpdateControls();
            }
            catch (Exception)
            {
                ShowMain();
                Error("Check your microphone, Windows microphone access and installed speech language. You can still type.");
            }
        }

        void OnTranscript(string transcript)
        {
            if (closing) return;
            ShowMain();
            UpdateControls();
            if (transcript.Length == 0) { Error("No speech recognized. Hold the mic until you finish speaking."); return; }
            Draft(transcript);
            Get<ScrollViewer>("Body").ScrollToTop();
            State("Review your words before running");
        }

        void State(string text, string color = "#168265")
        {
            status.Text = text;
            Get<System.Windows.Shapes.Ellipse>("Light").Fill = Paint(color);
        }

        void Error(string detail)
        {
            State("Needs attention", "#B52837");
            activity.Text = detail;
            Get<ScrollViewer>("Body").ScrollToBottom();
        }

        void Update(string kind, string text)
        {
            if (closing) return;
            if (kind == "status") { State(text + "…", "#AF541B"); return; }
            if (kind == "done") { State(text); return; }
            if (kind == "step") text = (Acting ? "Requested:   " : "Plan:   ") + text;
            if (kind == "notice" || kind == "error") State("Needs attention", "#B52837");
            activity.AppendText((activity.Text.Length == 0 ? "" : "\n") + text);
            activity.ScrollToEnd();
        }

        bool Review(string app, string task)
        {
            string to = Selected == Providers[0] ? "this PC only" : Selected.Name + "  ·  " + model.Text.Trim();
            if (!Selected.Hosted && Selected != Providers[0]) to += " (local server)";
            if (Selected.Vendor == "openrouter") to += " and its routed model provider";
            string action = Acting ? "Freefall can click or type in this app. Press Esc twice to stop."
                                   : "Preview only. No clicks or typing.";
            return MessageBox.Show(window, "App: " + app + " (topmost matching process)\n" +
                "Share its windows, app text and this request with: " + to + ".\n\n" + task + "\n\n" + action +
                "\n\nAllow this request?", Acting ? "Run in one app" : "Preview one app",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
        }

        async Task Submit()
        {
            if (Busy || voice.Active) return;
            string task = request.Text.Trim();
            string app = Simulated ? "" : target.Text.Trim();
            if (task.Length == 0) { request.Focus(); Error("Type a request or hold the microphone button to dictate."); return; }
            if (!File.Exists(Session.Runtime)) { Error("Install the Freefall x64 MSI to run a task."); return; }
            if (!Simulated && app.Length == 0) { Error("Choose an open app or enter its executable name."); return; }
            if (Selected != Providers[0] && (string.IsNullOrWhiteSpace(model.Text) || (Selected.Hosted && key.SecurePassword.Length == 0)))
            {
                Settings(true);
                if (string.IsNullOrWhiteSpace(model.Text)) model.Focus(); else key.Focus();
                Get<TextBlock>("ProviderHint").Text = "Enter the model ID" + (Selected.Hosted ? " and API key" : "") + " to continue.";
                return;
            }
            if (!Simulated && !Review(app, task)) return;
            var message = new {
                simulated = Simulated, mode = Acting ? "background" : "dry-run", approved = !Simulated,
                text = task, target = app, vendor = Selected.Vendor, model = model.Text.Trim(),
                key = Selected.Hosted ? key.Password : ""
            };
            Settings(false);
            starting = true;
            escape.Reset();
            activity.Clear();
            State("Starting…", "#AF541B");
            try
            {
                session = new Session();
                UpdateControls();
                Get<ScrollViewer>("Body").ScrollToBottom();
                // Keep the chosen app visible for the Windows client's hit test.
                if (Acting && !testing) Float();
                bool completed = await session.Start(message, Update);
                if (session.Stopped) State("Stopped");
                else if (!completed && activity.Text.Length == 0) Error("Freefall could not start. Check your installation.");
                else if (!completed) State("Task stopped", "#B52837");
            }
            catch (Exception error)
            {
                if (testing) throw;
                if (session != null && session.Stopped) State("Stopped");
                else Error("Could not run Freefall. Check the installed Windows client. (" + error.GetType().Name + ")");
            }
            finally
            {
                if (session != null) session.Dispose();
                session = null;
                starting = false;
                if (!closing)
                {
                    UpdateControls();
                    if (bubble != null && bubble.IsVisible) ShowMain();
                    Get<ScrollViewer>("Body").ScrollToBottom();
                }
            }
        }

        void Stop()
        {
            if (session == null) return;
            session.Stop();
            stop.IsEnabled = false;
            State("Stopping…");
        }

        void Render(string filename)
        {
            window.UpdateLayout();
            var view = (FrameworkElement)window.Content;
            var bitmap = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(view); // Only this WPF visual, never the desktop.
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(Path.Combine(Session.Directory, filename))) png.Save(stream);
        }

        async void SmokeTest(object sender, EventArgs e)
        {
            window.ContentRendered -= SmokeTest;
            string report = Path.Combine(Session.Directory, "smoke.txt");
            int code = 1;
            try
            {
                Render("home.png");
                MakeBubble();
                provider.SelectedIndex = 3;
                key.Password = "test-only";
                Settings(true);
                mode.SelectedIndex = 1;
                Render("settings.png");
                provider.SelectedIndex = 0;
                if (key.SecurePassword.Length != 0 || !Simulated || Acting || mode.SelectedIndex != 0)
                    throw new Exception("Provider change retained credentials or the live target.");
                Draft("Show demo");
                await Submit();
                if (status.Text != "Preview complete" || !activity.Text.Contains("hello from Freefall"))
                    throw new Exception(status.Text + ": " + activity.Text);
                Render("demo.png");
                Draft("scroll down");
                await Submit();
                if (status.Text != "Preview complete" || !activity.Text.Contains("scroll "))
                    throw new Exception("The instant command did not complete: " + activity.Text);
                Draft("type caf\u00e9");
                await Submit();
                if (status.Text != "Preview complete" || !activity.Text.Contains("caf\u00e9"))
                    throw new Exception("Unicode text did not survive the round trip: " + activity.Text);
                Task cancel = Submit();
                Stop();
                await cancel;
                if (Busy || status.Text != "Stopped") throw new Exception("Stop did not end the request.");
                File.WriteAllText(report, "Passed: WPF, companion, credential reset, demo, offline scroll, Unicode typing and cancellation.");
                code = 0;
            }
            catch (Exception error) { File.WriteAllText(report, error.ToString()); }
            Application.Current.Shutdown(code);
        }
    }
}
