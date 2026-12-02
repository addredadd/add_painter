using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace AddPainter
{
    /// <summary>Starts and stops screen recording and keeps the toolbar, tray and recording bar in sync.</summary>
    public sealed class RecordingController
    {
        readonly Settings settings;
        readonly OverlayWindow overlay;
        readonly Action<string, string> notify; // message, saved file (or null)
        ScreenRecorder rec;
        RecordingBar bar;

        public event Action StateChanged;

        public RecordingController(Settings settings, OverlayWindow overlay, Action<string, string> notify)
        {
            this.settings = settings;
            this.overlay = overlay;
            this.notify = notify;
            overlay.RecordRequested += Toggle;
        }

        public bool IsRecording
        {
            get { return rec != null; }
        }

        public ScreenRecorder Recorder
        {
            get { return rec; }
        }

        /// <summary>The recording bar's visual (self-test picture).</summary>
        public FrameworkElement BarPanel
        {
            get { return bar == null ? null : bar.Content as FrameworkElement; }
        }

        public void Toggle()
        {
            if (rec != null) Stop();
            else Start();
        }

        public void Start()
        {
            if (rec != null) return;
            // The area in the capture frame when draw mode is open, otherwise the monitor under the mouse.
            Drawing.Rectangle area = overlay.IsVisible ? overlay.CaptureArea() : Forms.Screen.FromPoint(Forms.Cursor.Position).Bounds;
            string file;
            try
            {
                System.IO.Directory.CreateDirectory(settings.SaveFolder);
                file = NewFile();
                rec = ScreenRecorder.Start(file, area, settings.RecordMic, settings.RecordSystemAudio);
            }
            catch (Exception ex)
            {
                Program.LogError(ex);
                rec = null;
                notify("Не удалось начать запись: " + ex.Message, null);
                return;
            }
            overlay.AttachRecorder(rec);
            bar = new RecordingBar(this, settings);
            bar.ShowOn(rec.Area);
            Changed();
            overlay.Notify("Идёт запись экрана. Панель записи и инструменты в видео не попадают");
        }

        public void Stop()
        {
            ScreenRecorder r = Detach();
            if (r == null) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = Finish(r);
                Application.Current.Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (error == null) notify("Видео сохранено: " + r.FilePath, r.FilePath);
                    else notify("Запись сохранилась с ошибкой: " + error, r.FilePath);
                }));
            });
        }

        /// <summary>Used on exit: finishes the file before the process ends.</summary>
        public void StopAndWait()
        {
            ScreenRecorder r = Detach();
            if (r != null) Finish(r);
        }

        ScreenRecorder Detach()
        {
            ScreenRecorder r = rec;
            if (r == null) return null;
            rec = null;
            overlay.DetachRecorder();
            if (bar != null)
            {
                bar.CloseBar();
                bar = null;
            }
            Changed();
            return r;
        }

        static string Finish(ScreenRecorder r)
        {
            try
            {
                r.Stop();
                return null;
            }
            catch (Exception ex)
            {
                Program.LogError(ex);
                return ex.Message;
            }
        }

        public void SetMic(bool on)
        {
            settings.RecordMic = on;
            SaveSettings();
            if (rec != null) rec.Mic = on;
            Changed();
        }

        public void SetDesktopAudio(bool on)
        {
            settings.RecordSystemAudio = on;
            SaveSettings();
            if (rec != null) rec.DesktopAudio = on;
            Changed();
        }

        void SaveSettings()
        {
            try { settings.Save(); }
            catch { }
        }

        string NewFile()
        {
            string stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
            string file = System.IO.Path.Combine(settings.SaveFolder, "add_painter_" + stamp + ".mp4");
            int n = 2;
            while (System.IO.File.Exists(file))
                file = System.IO.Path.Combine(settings.SaveFolder, "add_painter_" + stamp + "_" + (n++) + ".mp4");
            return file;
        }

        void Changed()
        {
            if (bar != null) bar.Refresh();
            if (StateChanged != null) StateChanged();
        }
    }

    /// <summary>
    /// Small floating bar shown while recording: timer, microphone and desktop-sound switches, stop button.
    /// It is excluded from capture, so it never shows up in the video.
    /// </summary>
    sealed class RecordingBar : Window
    {
        static readonly Brush PanelBrush = Frozen(Color.FromArgb(0xF5, 0x1F, 0x1F, 0x1F));
        static readonly Brush UiText = Frozen(Color.FromRgb(0xF8, 0xE8, 0xCE));
        static readonly Brush HoverBrush = Frozen(Color.FromRgb(0x2C, 0x34, 0x42));
        static readonly Brush OffBrush = Frozen(Color.FromRgb(0xFF, 0x45, 0x3A));
        static readonly Brush WarnBrush = Frozen(Color.FromRgb(0xFF, 0x9F, 0x0A));
        static readonly Brush MutedBrush = Frozen(Color.FromArgb(0x50, 0xFF, 0xFF, 0xFF));
        const string IconFont = "Segoe Fluent Icons, Segoe MDL2 Assets";

        readonly RecordingController ctl;
        readonly Settings settings;
        readonly TextBlock time;
        readonly Border micBtn, soundBtn;
        readonly DispatcherTimer timer;
        IntPtr hwnd;
        bool closing;

        public RecordingBar(RecordingController ctl, Settings settings)
        {
            this.ctl = ctl;
            this.settings = settings;
            Title = "add_painter — запись";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            FontFamily = AppFonts.Ui;
            UseLayoutRounding = true;

            var dot = new Ellipse { Width = 10, Height = 10, Fill = OffBrush, Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            var pulse = new DoubleAnimation(1, 0.25, TimeSpan.FromMilliseconds(800)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
            dot.BeginAnimation(OpacityProperty, pulse);
            time = new TextBlock
            {
                Text = "00:00", Foreground = UiText, FontSize = 14, FontWeight = FontWeights.SemiBold, MinWidth = 50,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0)
            };
            micBtn = Button("", "", delegate { ctl.SetMic(!settings.RecordMic); });
            soundBtn = Button("", "", delegate { ctl.SetDesktopAudio(!settings.RecordSystemAudio); });
            var stopIcon = new Border { Width = 14, Height = 14, CornerRadius = new CornerRadius(3), Background = OffBrush };
            var stop = Button(null, "Остановить и сохранить (" + settings.RecordHotkeyText + ")", delegate { ctl.Stop(); });
            stop.Child = stopIcon;

            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(dot);
            row.Children.Add(time);
            row.Children.Add(new Border { Width = 1, Margin = new Thickness(4, 8, 4, 8), Background = MutedBrush });
            row.Children.Add(micBtn);
            row.Children.Add(soundBtn);
            row.Children.Add(stop);

            var panel = new Border
            {
                Background = PanelBrush, CornerRadius = new CornerRadius(14), Padding = new Thickness(4), Margin = new Thickness(14),
                Child = row, Cursor = Cursors.SizeAll, ToolTip = "Перетащите, чтобы сдвинуть",
                Effect = new DropShadowEffect { ShadowDepth = 0, BlurRadius = 16, Opacity = 0.5 }
            };
            panel.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.Handled) return;
                try { DragMove(); }
                catch (InvalidOperationException) { }
            };
            Content = panel;

            SourceInitialized += delegate
            {
                hwnd = new WindowInteropHelper(this).Handle;
                NativeMethods.SetExStyle(hwnd, NativeMethods.GetExStyle(hwnd) | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE);
                Gdi.SetWindowDisplayAffinity(hwnd, Gdi.WDA_EXCLUDEFROMCAPTURE);
            };
            Closing += delegate(object s, System.ComponentModel.CancelEventArgs e)
            {
                if (!closing) e.Cancel = true; // Alt+F4 must not hide the only stop button
            };

            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            timer.Tick += delegate { Tick(); };
            Refresh();
        }

        public void ShowOn(Drawing.Rectangle area)
        {
            Left = -10000;
            Top = -10000;
            Show();
            UpdateLayout();
            double k = 1;
            PresentationSource src = PresentationSource.FromVisual(this);
            if (src != null && src.CompositionTarget != null) k = src.CompositionTarget.TransformToDevice.M11;
            // Above the recorded area when there is room on its monitor, otherwise at the top inside it
            // (it is excluded from capture either way).
            Drawing.Rectangle mon = Forms.Screen.FromRectangle(area).Bounds;
            Left = area.X / k + (area.Width / k - ActualWidth) / 2;
            Left = Math.Max(mon.X / k, Math.Min(mon.Right / k - ActualWidth, Left));
            double above = area.Y / k - ActualHeight + 10;
            Top = above >= mon.Y / k ? above : area.Y / k + 4;
            timer.Start();
        }

        public void CloseBar()
        {
            timer.Stop();
            closing = true;
            Close();
        }

        public void Refresh()
        {
            ScreenRecorder r = ctl.Recorder;
            SetState(micBtn, settings.RecordMic, "", "", r == null ? null : r.MicError,
                "Микрофон включён — нажмите, чтобы выключить", "Микрофон выключен — нажмите, чтобы включить");
            SetState(soundBtn, settings.RecordSystemAudio, "", "", r == null ? null : r.DesktopError,
                "Звук компьютера записывается — нажмите, чтобы выключить", "Звук компьютера выключен — нажмите, чтобы включить");
        }

        void Tick()
        {
            ScreenRecorder r = ctl.Recorder;
            if (r == null) return;
            TimeSpan t = r.Elapsed;
            time.Text = t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"mm\:ss");
            Refresh();
            // Stay above the drawing overlay, which re-raises itself whenever draw mode opens.
            if (hwnd != IntPtr.Zero)
                NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }

        static void SetState(Border b, bool on, string onGlyph, string offGlyph, string error, string onTip, string offTip)
        {
            var g = (TextBlock)b.Child;
            g.Text = on ? onGlyph : offGlyph;
            g.Foreground = !on ? OffBrush : error != null ? WarnBrush : UiText;
            b.ToolTip = on && error != null ? error : on ? onTip : offTip;
        }

        static Border Button(string glyph, string tip, Action onClick)
        {
            var b = new Border
            {
                Width = 36, Height = 36, CornerRadius = new CornerRadius(10), Background = Brushes.Transparent, Cursor = Cursors.Hand,
                ToolTip = tip, Margin = new Thickness(1)
            };
            if (glyph != null)
            {
                b.Child = new TextBlock
                {
                    Text = glyph, FontFamily = new FontFamily(IconFont), FontSize = 16, Foreground = UiText,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                };
            }
            b.MouseEnter += delegate { b.Background = HoverBrush; };
            b.MouseLeave += delegate { b.Background = Brushes.Transparent; };
            b.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e) { e.Handled = true; };
            b.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                e.Handled = true;
                onClick();
            };
            return b;
        }

        static Brush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }
    }
}
