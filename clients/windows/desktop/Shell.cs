using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace Freefall.Desktop
{
    sealed partial class Desktop
    {
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool UnregisterHotKey(IntPtr window, int id);
        [DllImport("user32.dll")]
        static extern short GetAsyncKeyState(int key);

        const int ShowKey = 1816;
        const int TalkKey = 1817;
        const int F8 = 0x77;
        readonly DispatcherTimer release = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        bool talkRegistered;
        readonly System.Drawing.Icon icon = System.Drawing.Icon.ExtractAssociatedIcon(Process.GetCurrentProcess().MainModule.FileName);
        Forms.NotifyIcon tray;
        HwndSource source;
        bool registered;
        Window bubble;
        Button bubbleMic;
        Button bubbleStop;
        bool closing;

        static BitmapSource IconImage(System.Drawing.Icon appIcon)
        {
            return Imaging.CreateBitmapSourceFromHIcon(appIcon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        }

        void Shell()
        {
            var bitmap = IconImage(icon);
            window.Icon = bitmap;
            Get<Image>("Logo").Source = bitmap;
            window.Closed += delegate {
                closing = true;
                release.Stop();
                Stop();
                voice.Dispose();
                key.Clear();
                if (bubble != null) bubble.Close();
                if (source != null && !source.IsDisposed)
                {
                    if (registered) UnregisterHotKey(source.Handle, ShowKey);
                    if (talkRegistered) UnregisterHotKey(source.Handle, TalkKey);
                    source.RemoveHook(Hotkey);
                }
                if (tray != null) { tray.Visible = false; tray.Dispose(); }
                icon.Dispose();
            };
            if (testing) return;
            window.SourceInitialized += delegate {
                source = (HwndSource)PresentationSource.FromVisual(window);
                source.AddHook(Hotkey);
                registered = RegisterHotKey(source.Handle, ShowKey, 0x4003, 0x20); // No repeat, Ctrl+Alt+Space
                RefreshShortcuts();
            };
            Get<CheckBox>("GlobalTalk").Click += delegate { ToggleGlobalTalk(); };
            // RegisterHotKey reports key-down only. Check the state of this
            // one key just during a hold, including when Freefall is hidden.
            release.Tick += delegate {
                if (voice.Active && GetAsyncKeyState(F8) < 0) return;
                release.Stop();
                voice.Release();
            };
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Show Freefall", null, delegate { ShowMain(); });
            menu.Items.Add("Floating companion", null, delegate { Float(); });
            menu.Items.Add("Stop current task", null, delegate { Stop(); });
            menu.Items.Add("Exit", null, delegate { window.Close(); });
            tray = new Forms.NotifyIcon { Icon = icon, Text = "Freefall Desktop", ContextMenuStrip = menu, Visible = true };
            tray.MouseClick += (s, e) => { if (e.Button == Forms.MouseButtons.Left) ShowMain(); };
            Get<Button>("ToTray").Click += delegate { HideAll(); };
            Get<Button>("Float").Click += delegate { Float(); };
        }

        void RefreshShortcuts()
        {
            Get<TextBlock>("Shortcuts").Text = (registered ? "Ctrl + Alt + Space  •  Show" : "Show shortcut in use")
                + (talkRegistered ? "     F8  •  Talk anywhere" : "     F8  •  Talk here") + "     Esc twice  •  Stop";
        }

        void ToggleGlobalTalk()
        {
            var box = Get<CheckBox>("GlobalTalk");
            var hint = Get<TextBlock>("TalkHint");
            if (box.IsChecked == true)
            {
                talkRegistered = RegisterHotKey(source.Handle, TalkKey, 0x4000, F8);
                box.IsChecked = talkRegistered;
                hint.Text = talkRegistered ? "Hold F8 anywhere while Freefall is running. Release to review your words."
                                           : "F8 is in use by another app. You can still hold the microphone button.";
            }
            else
            {
                if (talkRegistered) UnregisterHotKey(source.Handle, TalkKey);
                talkRegistered = false;
                hint.Text = "Hold F8 while Freefall is focused. Release to review your words.";
            }
            RefreshShortcuts();
        }

        IntPtr Hotkey(IntPtr hwnd, int message, IntPtr id, IntPtr param, ref bool handled)
        {
            if (message == 0x0312 && id.ToInt32() == ShowKey)
            {
                handled = true;
                ShowMain();
            }
            else if (message == 0x0312 && id.ToInt32() == TalkKey && talkRegistered)
            {
                handled = true;
                if (!Busy && !voice.Active && GetAsyncKeyState(F8) < 0)
                {
                    if (!window.IsVisible && (bubble == null || !bubble.IsVisible)) ShowMain();
                    Listen();
                    if (voice.Active) release.Start();
                }
            }
            return IntPtr.Zero;
        }

        void HideAll()
        {
            if (bubble != null) bubble.Hide();
            window.Hide();
        }

        public void ShowMain()
        {
            if (closing) return;
            if (bubble != null) bubble.Hide();
            window.Show();
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
            request.Focus();
        }

        void Float()
        {
            if (bubble == null) MakeBubble();
            window.Hide();
            bubble.Show();
            bubble.Activate();
        }

        void MakeBubble()
        {
            var area = SystemParameters.WorkArea;
            bubble = new Window {
                WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Topmost = true,
                Width = 192, Height = 66, ShowInTaskbar = false, AllowsTransparency = true,
                Background = Brushes.Transparent, Left = area.Right - 218, Top = area.Bottom - 92,
                Title = "Freefall companion", Icon = window.Icon
            };
            var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var border = new Border {
                CornerRadius = new CornerRadius(30), Background = Paint("#191C30"), BorderThickness = new Thickness(1),
                BorderBrush = Paint("#535872"), Child = panel, Padding = new Thickness(8, 4, 8, 4), ToolTip = "Drag to move"
            };
            bubble.Content = border;
            border.MouseLeftButtonDown += (s, e) => { if (!e.Handled && e.LeftButton == MouseButtonState.Pressed) bubble.DragMove(); };
            var open = new Button {
                Style = (Style)window.FindResource("Top"), Background = Brushes.Transparent,
                Content = new Image { Source = window.Icon, Height = 39, Width = 39 },
                Padding = new Thickness(0), Height = 45, Width = 50, ToolTip = "Show Freefall"
            };
            open.Click += delegate { ShowMain(); };
            panel.Children.Add(open);
            bubbleMic = new Button { Style = (Style)window.FindResource("Top"), Width = 117, Content = "Hold to talk" };
            WireMic(bubbleMic);
            panel.Children.Add(bubbleMic);
            bubbleStop = new Button {
                Width = 117, Style = (Style)window.FindResource("Top"), Background = Paint("#B52837"), Content = "Stop"
            };
            bubbleStop.Click += delegate { Stop(); ShowMain(); };
            panel.Children.Add(bubbleStop);
            bubble.Closing += (s, e) => { if (!closing) { e.Cancel = true; ShowMain(); } };
            WireKeys(bubble);
            UpdateControls();
        }
    }
}
