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
        public const string ShowEventName = "Local\\add_painter_show";

        [STAThread]
        public static int Main(string[] args)
        {
            if (args.Length >= 2 && args[0] == "--selftest")
            {
                var testApp = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                testApp.Startup += delegate
                {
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
                    try
                    {
                        System.IO.Directory.CreateDirectory(Settings.ConfigDir);
                        System.IO.File.AppendAllText(System.IO.Path.Combine(Settings.ConfigDir, "error.log"),
                            DateTime.Now + "  " + e.Exception + Environment.NewLine + Environment.NewLine);
                    }
                    catch { }
                };
                var controller = new AppController(app);
                app.Startup += delegate { controller.Start(args); };
                app.Run();
                controller.Dispose();
                GC.KeepAlive(mutex);
            }
            return 0;
        }
    }

    sealed class AppController : IDisposable
    {
        const int HotkeyId = 0xAD01;
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunValue = "add_painter";

        readonly Application app;
        Settings settings;
        OverlayWindow overlay;
        HwndSource messageWindow;
        Forms.NotifyIcon tray;
        EventWaitHandle showEvent;
        volatile bool disposed;

        public AppController(Application app)
        {
            this.app = app;
        }

        public void Start(string[] args)
        {
            settings = Settings.Load();
            overlay = new OverlayWindow(settings);

            var p = new HwndSourceParameters("add_painter_messages") { ParentWindow = new IntPtr(-3), WindowStyle = 0 };
            messageWindow = new HwndSource(p);
            messageWindow.AddHook(WndProc);
            bool hotkeyOk = NativeMethods.RegisterHotKey(messageWindow.Handle, HotkeyId,
                settings.HotkeyModifiers | NativeMethods.MOD_NOREPEAT, settings.HotkeyVk);

            CreateTray();
            if (!hotkeyOk)
            {
                tray.ShowBalloonTip(6000, "add_painter",
                    "Не удалось занять хоткей " + settings.HotkeyText + " — он уже используется другой программой. " +
                    "Поменяйте его в настройках (меню в трее).", Forms.ToolTipIcon.Warning);
            }
            else if (Array.IndexOf(args, "--autostart") < 0)
            {
                tray.ShowBalloonTip(3000, "add_painter", settings.HotkeyText + " — рисовать поверх экрана", Forms.ToolTipIcon.Info);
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

        void CreateTray()
        {
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Рисовать  (" + settings.HotkeyText + ")", null, delegate { overlay.EnterDrawMode(); });
            menu.Items.Add("Открыть папку снимков", null, delegate
            {
                System.IO.Directory.CreateDirectory(settings.SaveFolder);
                Process.Start("explorer.exe", "\"" + settings.SaveFolder + "\"");
            });
            menu.Items.Add(new Forms.ToolStripSeparator());
            var autostart = new Forms.ToolStripMenuItem("Запускать вместе с Windows") { Checked = IsAutostartEnabled() };
            autostart.Click += delegate
            {
                SetAutostart(!autostart.Checked);
                autostart.Checked = IsAutostartEnabled();
            };
            menu.Items.Add(autostart);
            menu.Items.Add("Настройки (хоткей, папка)…", null, delegate
            {
                settings.Save();
                Process.Start("notepad.exe", "\"" + Settings.ConfigFile + "\"");
            });
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Выход", null, delegate
            {
                overlay.AllowClose = true;
                app.Shutdown();
            });

            tray = new Forms.NotifyIcon
            {
                Icon = MakeIcon(),
                Text = "add_painter — " + settings.HotkeyText,
                ContextMenuStrip = menu,
                Visible = true
            };
            tray.MouseClick += delegate(object s, Forms.MouseEventArgs e)
            {
                if (e.Button == Forms.MouseButtons.Left) overlay.EnterDrawMode();
            };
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

        static bool IsAutostartEnabled()
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey))
                return key != null && key.GetValue(RunValue) != null;
        }

        static void SetAutostart(bool enable)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (enable) key.SetValue(RunValue, "\"" + ExePath + "\" --autostart");
                else key.DeleteValue(RunValue, false);
            }
        }

        public void Dispose()
        {
            disposed = true;
            if (showEvent != null) showEvent.Set();
            if (messageWindow != null)
            {
                NativeMethods.UnregisterHotKey(messageWindow.Handle, HotkeyId);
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
