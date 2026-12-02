using System;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace AddPainter
{
    public static class Program
    {
        public const string Version = "1.4.0";
        public const string ShowEventName = "Local\\add_painter_show";

        [STAThread]
        public static int Main(string[] args)
        {
            if (args.Length >= 2 && args[0] == "--rectest")
            {
                var recApp = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                recApp.Startup += delegate
                {
                    AppFonts.Apply(recApp);
                    var overlay = new OverlayWindow(Settings.Load());
                    overlay.RunRecordTest(args[1], delegate
                    {
                        overlay.AllowClose = true;
                        recApp.Shutdown();
                    });
                };
                recApp.Run();
                return 0;
            }

            if (args.Length >= 2 && args[0] == "--selftest")
            {
                var testApp = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                testApp.Startup += delegate
                {
                    AppFonts.Apply(testApp);
                    var overlay = new OverlayWindow(Settings.Load());
                    overlay.RunSelfTest(args[1], delegate
                    {
                        overlay.AllowClose = true;
                        testApp.Shutdown();
                    });
                };
                testApp.Run();
                return 0;
            }

            bool created;
            using (var mutex = new Mutex(true, "Local\\add_painter_single_instance", out created))
            {
                if (!created)
                {
                    // Already running: launching the exe again opens draw mode in the running instance.
                    try { EventWaitHandle.OpenExisting(ShowEventName).Set(); }
                    catch { }
                    return 0;
                }

                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.DispatcherUnhandledException += delegate(object s, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
                {
                    // Never let a single failed action kill the tray app.
                    e.Handled = true;
                    LogError(e.Exception);
                };
                var controller = new AppController(app);
                app.Startup += delegate { controller.Start(args); };
                app.Run();
                controller.Dispose();
                GC.KeepAlive(mutex);
            }
            return 0;
        }

        public static void LogError(Exception ex)
        {
            try
            {
                System.IO.Directory.CreateDirectory(Settings.ConfigDir);
                System.IO.File.AppendAllText(System.IO.Path.Combine(Settings.ConfigDir, "error.log"),
                    DateTime.Now + "  " + ex + Environment.NewLine + Environment.NewLine);
            }
            catch { }
        }
    }

    sealed class AppController : IDisposable, ISettingsHost
    {
        // Global hotkeys, registered with ids 0xAD01, 0xAD02, ... in this order.
        static readonly string[] GlobalIds = { "draw", "record", "hide" };
        const int FirstHotkeyId = 0xAD01;
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunValue = "add_painter";

        readonly Application app;
        Settings settings;
        OverlayWindow overlay;
        SettingsWindow settingsWindow;
        RecordingController recording;
        Forms.ToolStripMenuItem recordItem;
        string balloonFile;
        HwndSource messageWindow;
        Forms.NotifyIcon tray;
        Forms.ToolStripMenuItem drawItem, hideItem;
        EventWaitHandle showEvent;
        readonly bool[] registered = new bool[GlobalIds.Length];
        volatile bool disposed;

        public AppController(Application app)
        {
            this.app = app;
        }

        public void Start(string[] args)
        {
            AppFonts.Apply(app);
            settings = Settings.Load();
            overlay = new OverlayWindow(settings);
            recording = new RecordingController(settings, overlay, Notify);
            recording.StateChanged += delegate
            {
                overlay.SetRecordingState(recording.IsRecording);
                UpdateTrayText();
            };

            var p = new HwndSourceParameters("add_painter_messages") { ParentWindow = new IntPtr(-3), WindowStyle = 0 };
            messageWindow = new HwndSource(p);
            messageWindow.AddHook(WndProc);
            string busy = null;
            foreach (string id in GlobalIds)
                if (!Register(id, settings.Hotkey(id)) && busy == null) busy = settings.KeyLabel(id);

            CreateTray();
            if (busy != null)
            {
                balloonFile = null;
                tray.ShowBalloonTip(6000, "add_painter",
                    "Сочетание " + busy + " уже занято другой программой. " +
                    "Нажмите на значок в трее и выберите другое.", Forms.ToolTipIcon.Warning);
            }
            else if (Array.IndexOf(args, "--autostart") < 0)
            {
                tray.ShowBalloonTip(3000, "add_painter",
                    settings.HotkeyText + " — рисовать, " + settings.RecordHotkeyText + " — записать экран. Значок в трее — настройки.", Forms.ToolTipIcon.Info);
            }

            showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ShowEventName);
            var listener = new Thread(delegate()
            {
                while (true)
                {
                    showEvent.WaitOne();
                    if (disposed) return;
                    app.Dispatcher.BeginInvoke(new Action(overlay.EnterDrawMode));
                }
            }) { IsBackground = true, Name = "add_painter show listener" };
            listener.Start();
        }

        IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg != NativeMethods.WM_HOTKEY) return IntPtr.Zero;
            switch (wParam.ToInt32() - FirstHotkeyId)
            {
                case 0: overlay.Toggle(); handled = true; break;
                case 1: recording.Toggle(); handled = true; break;
                case 2: ToggleHidden(); handled = true; break;
            }
            return IntPtr.Zero;
        }

        /// <summary>Hides the pinned drawing (it stays in memory) or brings it back.</summary>
        void ToggleHidden()
        {
            if (overlay.ToggleHidden()) return;
            balloonFile = null;
            tray.ShowBalloonTip(3000, "add_painter",
                "Нечего скрывать: нарисуйте что-нибудь (" + settings.HotkeyText + ") и закрепите клавишей " + settings.KeyLabel("pin") + ".",
                Forms.ToolTipIcon.Info);
        }

        bool Register(string id, string text)
        {
            int i = Array.IndexOf(GlobalIds, id);
            if (i < 0) return true;
            Unregister(i);
            uint mods, vk;
            if (!Settings.TryParseHotkey(text, out mods, out vk)) return false;
            registered[i] = NativeMethods.RegisterHotKey(messageWindow.Handle, FirstHotkeyId + i, mods | NativeMethods.MOD_NOREPEAT, vk);
            return registered[i];
        }

        void Unregister(int i)
        {
            if (!registered[i]) return;
            NativeMethods.UnregisterHotKey(messageWindow.Handle, FirstHotkeyId + i);
            registered[i] = false;
        }

        // ------------------------------------------------------------------ ISettingsHost

        public string ChangeHotkey(string id, string text)
        {
            HotkeyDef def = Settings.Def(id);
            uint mods, vk;
            if (def == null || !Settings.TryParseHotkey(text, out mods, out vk)) return "Не получилось разобрать сочетание " + text;
            foreach (HotkeyDef other in Settings.Hotkeys)
            {
                uint m, v;
                if (other.Id != id && settings.KeyParts(other.Id, out m, out v) && m == mods && v == vk)
                    return Settings.Display(text) + " уже назначено: «" + other.Title + "». Сначала поменяйте там.";
            }
            if (def.Global && !Register(id, text))
            {
                Register(id, settings.Hotkey(id));
                return Settings.Display(text) + " уже занято Windows или другой программой. Попробуйте другое сочетание.";
            }
            settings.SetKey(id, text);
            return SaveKeys();
        }

        public string ResetHotkeys()
        {
            settings.ResetKeys();
            string busy = null;
            foreach (string id in GlobalIds)
                if (!Register(id, settings.Hotkey(id))) busy = (busy == null ? "" : busy + ", ") + settings.KeyLabel(id);
            string error = SaveKeys();
            if (busy != null) return "Сочетание " + busy + " занято другой программой — назначьте другое.";
            return error;
        }

        string SaveKeys()
        {
            UpdateTrayText();
            overlay.RefreshKeys(); // tooltips and hints show the keys
            overlay.SetRecordingState(recording.IsRecording);
            try { settings.Save(); }
            catch (Exception ex) { return "Сочетание работает, но не сохранилось в настройках: " + ex.Message; }
            return null;
        }

        public void SuspendHotkey()
        {
            for (int i = 0; i < GlobalIds.Length; i++) Unregister(i);
        }

        public void ResumeHotkey()
        {
            for (int i = 0; i < GlobalIds.Length; i++)
                if (!registered[i]) Register(GlobalIds[i], settings.Hotkey(GlobalIds[i]));
        }

        public bool IsRecording
        {
            get { return recording.IsRecording; }
        }

        public void ToggleRecording()
        {
            recording.Toggle();
        }

        public void SetMic(bool on)
        {
            recording.SetMic(on);
        }

        public void SetDesktopAudio(bool on)
        {
            recording.SetDesktopAudio(on);
        }

        public void SetLazyMouse(bool on, int strength)
        {
            settings.LazyMouse = on;
            settings.LazyStrength = Math.Max(1, Math.Min(100, strength));
            try { settings.Save(); }
            catch { }
            overlay.RefreshLazy();
        }

        /// <summary>Recording finished (or failed): a toast over the drawing and a tray balloon that opens the file's folder.</summary>
        void Notify(string message, string file)
        {
            overlay.Notify(message);
            balloonFile = file;
            tray.ShowBalloonTip(5000, "add_painter", message,
                file != null && message.StartsWith("Видео") ? Forms.ToolTipIcon.Info : Forms.ToolTipIcon.Warning);
            if (settingsWindow != null && settingsWindow.IsVisible) settingsWindow.Refresh();
        }

        public bool Autostart
        {
            get
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey))
                    return key != null && key.GetValue(RunValue) != null;
            }
            set
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (value) key.SetValue(RunValue, "\"" + ExePath + "\" --autostart");
                    else key.DeleteValue(RunValue, false);
                }
            }
        }

        public void StartDrawing()
        {
            overlay.EnterDrawMode();
        }

        public void OpenScreenshots()
        {
            System.IO.Directory.CreateDirectory(settings.SaveFolder);
            Process.Start("explorer.exe", "\"" + settings.SaveFolder + "\"");
        }

        public void Exit()
        {
            recording.StopAndWait();
            overlay.SaveSession();
            overlay.AllowClose = true;
            app.Shutdown();
        }

        void ShowSettings()
        {
            if (settingsWindow == null)
            {
                settingsWindow = new SettingsWindow(settings, this);
                try
                {
                    settingsWindow.Icon = Imaging.CreateBitmapSourceFromHIcon(tray.Icon.Handle, Int32Rect.Empty,
                        System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
                }
                catch { }
            }
            settingsWindow.ShowAndFocus();
        }

        // ------------------------------------------------------------------ tray

        void CreateTray()
        {
            var menu = new Forms.ContextMenuStrip
            {
                Font = AppFonts.Gdi(9.5f, Drawing.FontStyle.Regular),
                ShowImageMargin = false
            };
            drawItem = new Forms.ToolStripMenuItem("", null, delegate { overlay.EnterDrawMode(); })
            {
                Font = AppFonts.Gdi(9.5f, Drawing.FontStyle.Bold)
            };
            menu.Items.Add(drawItem);
            recordItem = new Forms.ToolStripMenuItem("", null, delegate { recording.Toggle(); });
            menu.Items.Add(recordItem);
            hideItem = new Forms.ToolStripMenuItem("", null, delegate { ToggleHidden(); });
            menu.Items.Add(hideItem);
            menu.Opening += delegate { UpdateTrayText(); };
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Настройки", null, delegate { ShowSettings(); });
            menu.Items.Add("Папка снимков и видео", null, delegate { OpenScreenshots(); });
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Выход", null, delegate { Exit(); });

            tray = new Forms.NotifyIcon
            {
                Icon = MakeIcon(),
                ContextMenuStrip = menu,
                Visible = true
            };
            UpdateTrayText();
            tray.MouseClick += delegate(object s, Forms.MouseEventArgs e)
            {
                if (e.Button == Forms.MouseButtons.Left) ShowSettings();
            };
            tray.BalloonTipClicked += delegate
            {
                string f = balloonFile;
                if (f != null && System.IO.File.Exists(f)) Process.Start("explorer.exe", "/select,\"" + f + "\"");
                else ShowSettings();
            };
        }

        void UpdateTrayText()
        {
            string t = "add_painter — " + settings.HotkeyText;
            tray.Text = t.Length > 63 ? t.Substring(0, 63) : t;
            drawItem.Text = "Рисовать   " + settings.HotkeyText;
            recordItem.Text = (recording.IsRecording ? "Остановить запись   " : "Записать экран   ") + settings.RecordHotkeyText;
            hideItem.Text = (overlay.DrawingHidden ? "Показать рисунок   " : "Скрыть рисунок   ") + settings.HideHotkeyText;
            hideItem.Enabled = overlay.CanHide;
        }

        static Drawing.Icon MakeIcon()
        {
            using (var bmp = new Drawing.Bitmap(32, 32))
            {
                using (Drawing.Graphics g = Drawing.Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    g.Clear(Drawing.Color.Transparent);
                    using (var b = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 0xD9, 0x77, 0x57)))
                        g.FillEllipse(b, 1, 1, 30, 30);
                    using (var pen = new Drawing.Pen(Drawing.Color.White, 3.6f))
                    {
                        pen.StartCap = Drawing.Drawing2D.LineCap.Round;
                        pen.EndCap = Drawing.Drawing2D.LineCap.Round;
                        g.DrawBezier(pen, 7, 21, 11, 6, 18, 27, 25, 10);
                    }
                }
                return Drawing.Icon.FromHandle(bmp.GetHicon());
            }
        }

        static string ExePath
        {
            get { return Process.GetCurrentProcess().MainModule.FileName; }
        }

        public void Dispose()
        {
            disposed = true;
            if (showEvent != null) showEvent.Set();
            if (messageWindow != null)
            {
                SuspendHotkey();
                messageWindow.Dispose();
            }
            if (tray != null)
            {
                tray.Visible = false;
                tray.Dispose();
            }
        }
    }
}
