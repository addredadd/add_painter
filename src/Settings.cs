using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Windows.Input;

namespace AddPainter
{
    /// <summary>One assignable shortcut: global ones work everywhere, the others only in draw mode.</summary>
    public sealed class HotkeyDef
    {
        public readonly string Id, Title, Default;
        public readonly bool Global;

        public HotkeyDef(string id, string title, string def, bool global)
        {
            Id = id;
            Title = title;
            Default = def;
            Global = global;
        }
    }

    /// <summary>Simple key=value settings stored in %APPDATA%\add_painter\settings.ini.</summary>
    public sealed class Settings
    {
        public static readonly HotkeyDef[] Hotkeys =
        {
            new HotkeyDef("draw", "Рисовать: открыть и закрыть", "Ctrl+Alt+D", true),
            new HotkeyDef("record", "Запись экрана: начать и остановить", "Ctrl+Alt+R", true),
            new HotkeyDef("hide", "Скрыть и показать закреплённый рисунок", "Ctrl+Alt+H", true),
            new HotkeyDef("pen", "Ручка", "P", false),
            new HotkeyDef("marker", "Маркер", "M", false),
            new HotkeyDef("neon", "Неон", "N", false),
            new HotkeyDef("arrow", "Стрелка", "A", false),
            new HotkeyDef("blur", "Размытие", "B", false),
            new HotkeyDef("line", "Линия", "L", false),
            new HotkeyDef("rect", "Прямоугольник", "R", false),
            new HotkeyDef("ellipse", "Эллипс", "O", false),
            new HotkeyDef("text", "Текст", "T", false),
            new HotkeyDef("eraser", "Ластик", "E", false),
            new HotkeyDef("undo", "Отменить", "Ctrl+Z", false),
            new HotkeyDef("redo", "Повторить", "Ctrl+Y", false),
            new HotkeyDef("clear", "Стереть всё", "Delete", false),
            new HotkeyDef("copy", "Копировать снимок", "Ctrl+C", false),
            new HotkeyDef("save", "Сохранить снимок", "Ctrl+S", false),
            new HotkeyDef("pin", "Закрепить рисунок", "F", false),
            new HotkeyDef("history", "История рисунков", "H", false),
            new HotkeyDef("lazy", "Плавная линия", "G", false),
            new HotkeyDef("select", "Область — выделить мышью", "S", false),
            new HotkeyDef("region", "Область — весь экран", "Ctrl+A", false),
            new HotkeyDef("close", "Закрыть рисование", "Escape", false)
        };

        readonly Dictionary<string, string> keys = new Dictionary<string, string>();

        public string SaveFolder = DefaultSaveFolder;
        public bool RecordMic = false;
        public bool RecordSystemAudio = true;

        /// <summary>Lazy mouse: the brush trails the cursor on a string, which smooths out hand jitter.</summary>
        public bool LazyMouse = false;
        /// <summary>Smoothing 1…100: the string length (about 1 px per step).</summary>
        public int LazyStrength = 35;

        public static HotkeyDef Def(string id)
        {
            foreach (HotkeyDef d in Hotkeys) if (d.Id == id) return d;
            return null;
        }

        /// <summary>The shortcut text for an action, e.g. "Ctrl+Alt+D" or "P".</summary>
        public string Hotkey(string id)
        {
            string v;
            if (keys.TryGetValue(id, out v)) return v;
            HotkeyDef d = Def(id);
            return d != null ? d.Default : "";
        }

        public void SetKey(string id, string text)
        {
            HotkeyDef d = Def(id);
            if (d != null && d.Default == text) keys.Remove(id);
            else keys[id] = text;
        }

        public void ResetKeys()
        {
            keys.Clear();
        }

        public bool KeyParts(string id, out uint mods, out uint vk)
        {
            return TryParseHotkey(Hotkey(id), out mods, out vk);
        }

        /// <summary>The draw-mode action bound to exactly this combination, or null.</summary>
        public string LocalAction(uint mods, uint vk)
        {
            foreach (HotkeyDef d in Hotkeys)
            {
                if (d.Global) continue;
                uint m, v;
                if (KeyParts(d.Id, out m, out v) && m == mods && v == vk) return d.Id;
            }
            return null;
        }

        /// <summary>The key as shown to people: "Esc" instead of "Escape" and so on.</summary>
        public string KeyLabel(string id)
        {
            return Display(Hotkey(id));
        }

        public static string Display(string text)
        {
            if (string.IsNullOrEmpty(text)) return "—";
            string[] parts = text.Split('+');
            for (int i = 0; i < parts.Length; i++)
            {
                switch (parts[i])
                {
                    case "Escape": parts[i] = "Esc"; break;
                    case "Return": parts[i] = "Enter"; break;
                    case "Back": parts[i] = "Backspace"; break;
                    case "Next": parts[i] = "PageDown"; break;
                    case "Prior": parts[i] = "PageUp"; break;
                    case "Capital": parts[i] = "CapsLock"; break;
                    case "Oem3": parts[i] = "`"; break;
                    case "OemMinus": parts[i] = "-"; break;
                    case "OemPlus": parts[i] = "="; break;
                    case "OemComma": parts[i] = ","; break;
                    case "OemPeriod": parts[i] = "."; break;
                    case "OemQuestion": parts[i] = "/"; break;
                    case "Oem1": parts[i] = ";"; break;
                    case "OemQuotes": parts[i] = "'"; break;
                    case "Oem5": parts[i] = "\\"; break;
                }
            }
            return string.Join("+", parts);
        }

        public string HotkeyText
        {
            get { return KeyLabel("draw"); }
        }

        public string RecordHotkeyText
        {
            get { return KeyLabel("record"); }
        }

        public string HideHotkeyText
        {
            get { return KeyLabel("hide"); }
        }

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
                    string keyId = key == "hotkey" ? "draw" : key == "record_hotkey" ? "record"
                        : key.StartsWith("key_") ? key.Substring(4) : null;
                    if (keyId != null)
                    {
                        uint mods, vk;
                        if (Def(keyId) != null && TryParseHotkey(value, out mods, out vk)) s.SetKey(keyId, value);
                    }
                    else if (key == "record_mic")
                    {
                        s.RecordMic = IsTrue(value);
                    }
                    else if (key == "record_system_audio")
                    {
                        s.RecordSystemAudio = IsTrue(value);
                    }
                    else if (key == "lazy_mouse")
                    {
                        s.LazyMouse = IsTrue(value);
                    }
                    else if (key == "lazy_strength")
                    {
                        int v;
                        if (int.TryParse(value, out v)) s.LazyStrength = Math.Max(1, Math.Min(100, v));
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
            sb.AppendLine("hotkey=" + Hotkey("draw"));
            sb.AppendLine("# start/stop screen recording");
            sb.AppendLine("record_hotkey=" + Hotkey("record"));
            sb.AppendLine("# other shortcuts (key_hide works everywhere, the rest in draw mode); delete a line to restore its default");
            foreach (HotkeyDef d in Hotkeys)
                if (d.Id != "draw" && d.Id != "record") sb.AppendLine("key_" + d.Id + "=" + Hotkey(d.Id));
            sb.AppendLine("record_mic=" + (RecordMic ? "true" : "false"));
            sb.AppendLine("record_system_audio=" + (RecordSystemAudio ? "true" : "false"));
            sb.AppendLine("# lazy mouse: the brush follows the cursor on a string; strength 1-100");
            sb.AppendLine("lazy_mouse=" + (LazyMouse ? "true" : "false"));
            sb.AppendLine("lazy_strength=" + LazyStrength);
            sb.AppendLine("# folder for screenshots and videos");
            sb.AppendLine("save_folder=" + SaveFolder);
            File.WriteAllText(ConfigFile, sb.ToString(), Encoding.UTF8);
        }

        static bool IsTrue(string v)
        {
            v = v.Trim().ToLowerInvariant();
            return v == "true" || v == "1" || v == "yes" || v == "on";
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
