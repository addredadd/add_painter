using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Drawing = System.Drawing;

namespace AddPainter
{
    /// <summary>
    /// Montserrat is embedded in the exe (OFL license, see fonts/OFL.txt). On start the files are unpacked to
    /// %LOCALAPPDATA%\add_painter\fonts so WPF and the WinForms tray menu can use them without installing anything.
    /// </summary>
    static class AppFonts
    {
        static readonly string[] Files = { "Montserrat-Regular.ttf", "Montserrat-Medium.ttf", "Montserrat-SemiBold.ttf", "Montserrat-Bold.ttf" };
        static FontFamily ui;
        static Drawing.Text.PrivateFontCollection gdiFonts;

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        static extern int AddFontResourceEx(string file, uint flags, IntPtr reserved);
        const uint FR_PRIVATE = 0x10;

        public static string Dir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "add_painter", "fonts"); }
        }

        /// <summary>Montserrat for WPF (falls back to Segoe UI if unpacking failed).</summary>
        public static FontFamily Ui
        {
            get
            {
                if (ui == null) Init();
                return ui;
            }
        }

        public static void Init()
        {
            if (ui != null) return;
            bool ok = true;
            try
            {
                Directory.CreateDirectory(Dir);
                Assembly asm = Assembly.GetExecutingAssembly();
                foreach (string f in Files)
                {
                    using (Stream s = asm.GetManifestResourceStream("AddPainter." + f))
                    {
                        if (s == null)
                        {
                            ok = false;
                            continue;
                        }
                        string target = Path.Combine(Dir, f);
                        if (!File.Exists(target) || new FileInfo(target).Length != s.Length)
                        {
                            using (FileStream fs = File.Create(target)) s.CopyTo(fs);
                        }
                    }
                }
            }
            catch
            {
                ok = false;
            }
            ui = ok
                ? new FontFamily(new Uri(Dir + Path.DirectorySeparatorChar), "./#Montserrat, Segoe UI")
                : new FontFamily("Montserrat, Segoe UI");
        }

        /// <summary>Default font for every window, tooltip and popup of the app.</summary>
        public static void Apply(Application app)
        {
            Init();
            var tip = new Style(typeof(ToolTip));
            tip.Setters.Add(new Setter(Control.FontFamilyProperty, ui));
            tip.Setters.Add(new Setter(Control.FontSizeProperty, 12.0));
            app.Resources[typeof(ToolTip)] = tip;
        }

        /// <summary>Montserrat for WinForms (tray menu).</summary>
        public static Drawing.Font Gdi(float size, Drawing.FontStyle style)
        {
            try
            {
                if (gdiFonts == null)
                {
                    Init();
                    gdiFonts = new Drawing.Text.PrivateFontCollection();
                    foreach (string f in Files)
                    {
                        string path = Path.Combine(Dir, f);
                        if (!File.Exists(path)) continue;
                        gdiFonts.AddFontFile(path);
                        AddFontResourceEx(path, FR_PRIVATE, IntPtr.Zero); // GDI text rendering in menus
                    }
                }
                if (gdiFonts.Families.Length > 0) return new Drawing.Font(gdiFonts.Families[0], size, style);
            }
            catch
            {
            }
            return new Drawing.Font("Segoe UI", size, style);
        }
    }
}
