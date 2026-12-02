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
        public const string Version = "1.1.0";
        public const string ShowEventName = "Local\\add_painter_show";

        [STAThread]
        public static int Main(string[] args)
        {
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
        const int HotkeyId = 0xAD01;
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunValue = "add_painter";

        readonly Application app;
        Settings settings;
        OverlayWindow overlay;
        SettingsWindow settingsWindow;
        HwndSource messageWindow;
        Forms.NotifyIcon tray;
        Forms.ToolStripMenuItem drawItem;
        EventWaitHandle showEvent;
        bool hotkeyRegistered;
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

            var p = new HwndSourceParameters("add_painter_messages") { ParentWindow = new IntPtr(-3), WindowStyle = 0 };
            messageWindow = new HwndSource(p);
            messageWindow.AddHook(WndProc);
            bool hotkeyOk = RegisterHotkey(settings.HotkeyModifiers, settings.HotkeyVk);

            CreateTray();
            if (!hotkeyOk)
            {
                tray.ShowBalloonTip(6000, "add_painter",
                    "Сочетание " + settings.HotkeyText + " уже занято другой программой. " +
                    "Нажмите на значок в трее и выберите другое.", Forms.ToolTipIcon.Warning);
            }
            else if (Array.IndexOf(args, "--autostart") < 0)
            {
                tray.ShowBalloonTip(3000, "add_painter",
                    settings.HotkeyText + " — рисовать поверх экрана. Значок в трее — настройки.", Forms.ToolTipIcon.Info);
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
            if (msg == NativeMethods.WM_HOTKEY && wParam.ToInt32() == HotkeyId)
            {
                overlay.Toggle();
                handled = true;
            }
            return IntPtr.Zero;
        }

        bool RegisterHotkey(uint mods, uint vk)
        {
            UnregisterHotkey();
            hotkeyRegistered = NativeMethods.RegisterHotKey(messageWindow.Handle, HotkeyId, mods | NativeMethods.MOD_NOREPEAT, vk);
            return hotkeyRegistered;
        }

        void UnregisterHotkey()
        {
            if (!hotkeyRegistered) return;
            NativeMethods.UnregisterHotKey(messageWindow.Handle, HotkeyId);
            hotkeyRegistered = false;
        }

        // ------------------------------------------------------------------ ISettingsHost

        public string ChangeHotkey(string text)
        {
            uint mods, vk;
            if (!Settings.TryParseHotkey(text, out mods, out vk)) return "Не получилось разобрать сочетание " + text;
            if (!RegisterHotkey(mods, vk))
            {
                RegisterHotkey(settings.HotkeyModifiers, settings.HotkeyVk);
                return text + " уже занято Windows или другой программой. Попробуйте другое сочетание.";
            }
            settings.HotkeyText = text;
            settings.HotkeyModifiers = mods;
            settings.HotkeyVk = vk;
            try { settings.Save(); }
            catch (Exception ex) { return "Хоткей работает, но не сохранился в настройках: " + ex.Message; }
            UpdateTrayText();
            return null;
        }

        public void SuspendHotkey()
        {
            UnregisterHotkey();
        }

        public void ResumeHotkey()
        {
            if (!hotkeyRegistered) RegisterHotkey(settings.HotkeyModifiers, settings.HotkeyVk);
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
            menu.Items.Add("Настройки", null, delegate { ShowSettings(); });
            menu.Items.Add("Папка снимков", null, delegate { OpenScreenshots(); });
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
            tray.BalloonTipClicked += delegate { ShowSettings(); };
        }

        void UpdateTrayText()
        {
            string t = "add_painter — " + settings.HotkeyText;
            tray.Text = t.Length > 63 ? t.Substring(0, 63) : t;
            drawItem.Text = "Рисовать   " + settings.HotkeyText;
        }

        static Drawing.Icon MakeIcon()
        {
            using (var bmp = new Drawing.Bitmap(32, 32))
            {
                using (Drawing.Graphics g = Drawing.Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    g.Clear(Drawing.Color.Transparent);
                    using (var b = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 0x2F, 0x7C, 0xF6)))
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
                UnregisterHotkey();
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
