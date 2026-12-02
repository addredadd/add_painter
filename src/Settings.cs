using System;
using System.IO;
using System.Text;
using System.Windows.Input;

namespace AddPainter
{
    /// <summary>Simple key=value settings stored in %APPDATA%\add_painter\settings.ini.</summary>
    public sealed class Settings
    {
        const string DefaultHotkey = "Ctrl+Alt+D";

        public string HotkeyText = DefaultHotkey;
        public uint HotkeyModifiers = NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT;
        public uint HotkeyVk = 0x44; // D
        public string SaveFolder = DefaultSaveFolder;

        public static string ConfigDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "add_painter"); }
        }

        public static string ConfigFile
        {
            get { return Path.Combine(ConfigDir, "settings.ini"); }
        }

        static string DefaultSaveFolder
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "add_painter"); }
        }

        public static Settings Load()
        {
            var s = new Settings();
            try
            {
                if (!File.Exists(ConfigFile)) s.Save();
                foreach (string rawLine in File.ReadAllLines(ConfigFile, Encoding.UTF8))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string value = line.Substring(eq + 1).Trim();
                    if (key == "hotkey")
                    {
                        uint mods, vk;
                        if (TryParseHotkey(value, out mods, out vk))
                        {
                            s.HotkeyText = value;
                            s.HotkeyModifiers = mods;
                            s.HotkeyVk = vk;
                        }
                    }
                    else if (key == "save_folder" && value.Length > 0)
                    {
                        s.SaveFolder = Environment.ExpandEnvironmentVariables(value);
                    }
                }
            }
            catch
            {
                // Broken or unreadable config: keep defaults.
            }
            return s;
        }

        public void Save()
        {
            Directory.CreateDirectory(ConfigDir);
            var sb = new StringBuilder();
            sb.AppendLine("# add_painter settings. Restart add_painter after editing.");
            sb.AppendLine("# hotkey: modifiers Ctrl, Alt, Shift, Win + key, e.g. Ctrl+Alt+D, Ctrl+Shift+F9, Win+Alt+P");
            sb.AppendLine("hotkey=" + HotkeyText);
            sb.AppendLine("# folder for saved screenshots");
            sb.AppendLine("save_folder=" + SaveFolder);
            File.WriteAllText(ConfigFile, sb.ToString(), Encoding.UTF8);
        }

        /// <summary>"Ctrl+Alt+D" style text from modifier flags and a WPF key; parseable by TryParseHotkey.</summary>
        public static string FormatHotkey(uint mods, Key key)
        {
            var sb = new StringBuilder();
            if ((mods & NativeMethods.MOD_CONTROL) != 0) sb.Append("Ctrl+");
            if ((mods & NativeMethods.MOD_ALT) != 0) sb.Append("Alt+");
            if ((mods & NativeMethods.MOD_SHIFT) != 0) sb.Append("Shift+");
            if ((mods & NativeMethods.MOD_WIN) != 0) sb.Append("Win+");
            string name = key.ToString();
            if (key >= Key.D0 && key <= Key.D9) name = ((int)(key - Key.D0)).ToString();
            sb.Append(name);
            return sb.ToString();
        }

        public static bool TryParseHotkey(string text, out uint mods, out uint vk)
        {
            mods = 0;
            vk = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            foreach (string rawPart in text.Split('+'))
            {
                string part = rawPart.Trim();
                switch (part.ToLowerInvariant())
                {
                    case "ctrl":
                    case "control":
                        mods |= NativeMethods.MOD_CONTROL;
                        break;
                    case "alt":
                        mods |= NativeMethods.MOD_ALT;
                        break;
                    case "shift":
                        mods |= NativeMethods.MOD_SHIFT;
                        break;
                    case "win":
                        mods |= NativeMethods.MOD_WIN;
                        break;
                    default:
                        if (vk != 0) return false;
                        try
                        {
                            string name = part;
                            if (name.Length == 1 && char.IsDigit(name[0])) name = "D" + name;
                            var key = (Key)new KeyConverter().ConvertFromInvariantString(name);
                            vk = (uint)KeyInterop.VirtualKeyFromKey(key);
                        }
                        catch
                        {
                            return false;
                        }
                        break;
                }
            }
            return vk != 0;
        }
    }
}
