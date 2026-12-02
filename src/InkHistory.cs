using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AddPainter
{
    /// <summary>What was drawn: enough to rebuild the stroke, shape or text later.</summary>
    public sealed class InkItem
    {
        public Tool Tool;
        public Color Color;
        public double Size;
        public List<Point> Points = new List<Point>();
        public string Text;
        public double FontSize;
        /// <summary>Eraser paths that went over this item (null if none); they are cut out of it when drawn.</summary>
        public List<EraseMark> Erased;

        /// <summary>A copy with one more eraser path (the points themselves are shared).</summary>
        public InkItem CloneWith(EraseMark mark)
        {
            var c = (InkItem)MemberwiseClone();
            c.Erased = Erased != null ? new List<EraseMark>(Erased) : new List<EraseMark>();
            c.Erased.Add(mark);
            return c;
        }
    }

    /// <summary>One pass of the eraser: a round brush of radius R along the points.</summary>
    public sealed class EraseMark
    {
        public double R;
        public List<Point> Points = new List<Point>();
    }

    public sealed class HistoryEntry
    {
        public string File;
        public string Thumbnail;
        public DateTime Time;
    }

    /// <summary>
    /// Every drawing is saved when draw mode closes, so the next session starts with a clean sheet
    /// and older drawings can be brought back from the history panel.
    /// Files: %APPDATA%\add_painter\history\*.ink (text) + *.png (thumbnail).
    /// </summary>
    public static class InkHistory
    {
        const int Keep = 60;
        const string Header = "add_painter ink 1";
        static string dir;

        public static string Dir
        {
            get { return dir ?? Path.Combine(Settings.ConfigDir, "history"); }
            set { dir = value; } // self-test uses a temporary folder
        }

        public static List<HistoryEntry> List()
        {
            var list = new List<HistoryEntry>();
            try
            {
                if (!Directory.Exists(Dir)) return list;
                foreach (string f in Directory.GetFiles(Dir, "*.ink"))
                {
                    string png = Path.ChangeExtension(f, ".png");
                    list.Add(new HistoryEntry { File = f, Thumbnail = File.Exists(png) ? png : null, Time = File.GetLastWriteTime(f) });
                }
            }
            catch
            {
            }
            list.Sort(delegate(HistoryEntry a, HistoryEntry b) { return b.Time.CompareTo(a.Time); });
            return list;
        }

        public static string Save(IList<InkItem> items, BitmapSource thumbnail)
        {
            Directory.CreateDirectory(Dir);
            string name = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff", CultureInfo.InvariantCulture);
            string file = Path.Combine(Dir, name + ".ink");
            File.WriteAllText(file, Serialize(items), Encoding.UTF8);
            if (thumbnail != null)
            {
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(thumbnail));
                using (FileStream fs = File.Create(Path.ChangeExtension(file, ".png"))) enc.Save(fs);
            }
            Trim();
            return file;
        }

        public static void Delete(string file)
        {
            try
            {
                File.Delete(file);
                File.Delete(Path.ChangeExtension(file, ".png"));
            }
            catch
            {
            }
        }

        static void Trim()
        {
            List<HistoryEntry> all = List();
            for (int i = Keep; i < all.Count; i++) Delete(all[i].File);
        }

        public static List<InkItem> Load(string file)
        {
            return Parse(File.ReadAllText(file, Encoding.UTF8));
        }

        // ------------------------------------------------------------------ text format
        // One line per item:  Tool|#AARRGGBB|size|x,y x,y ...|fontSize|base64(text)|erased
        // erased (optional): eraser passes separated by ';', each  radius:x,y x,y ...

        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static string Serialize(IList<InkItem> items)
        {
            var sb = new StringBuilder();
            sb.AppendLine(Header);
            foreach (InkItem it in items)
            {
                sb.Append(it.Tool).Append('|');
                sb.Append(it.Color.ToString(Inv)).Append('|');
                sb.Append(it.Size.ToString("0.##", Inv)).Append('|');
                for (int i = 0; i < it.Points.Count; i++)
                {
                    if (i > 0) sb.Append(' ');
                    sb.Append(it.Points[i].X.ToString("0.##", Inv)).Append(',').Append(it.Points[i].Y.ToString("0.##", Inv));
                }
                sb.Append('|').Append(it.FontSize.ToString("0.##", Inv)).Append('|');
                if (it.Text != null) sb.Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(it.Text)));
                if (it.Erased != null && it.Erased.Count > 0)
                {
                    sb.Append('|');
                    for (int m = 0; m < it.Erased.Count; m++)
                    {
                        EraseMark em = it.Erased[m];
                        if (m > 0) sb.Append(';');
                        sb.Append(em.R.ToString("0.##", Inv)).Append(':');
                        for (int i = 0; i < em.Points.Count; i++)
                        {
                            if (i > 0) sb.Append(' ');
                            sb.Append(em.Points[i].X.ToString("0.##", Inv)).Append(',').Append(em.Points[i].Y.ToString("0.##", Inv));
                        }
                    }
                }
                sb.AppendLine();
            }
            return sb.ToString();
        }

        public static List<InkItem> Parse(string text)
        {
            var items = new List<InkItem>();
            string[] lines = text.Replace("\r", "").Split('\n');
            if (lines.Length == 0 || lines[0].Trim() != Header) throw new InvalidDataException("Неизвестный формат рисунка");
            for (int li = 1; li < lines.Length; li++)
            {
                string line = lines[li];
                if (line.Length == 0) continue;
                try
                {
                    string[] f = line.Split('|');
                    if (f.Length < 6) continue;
                    var it = new InkItem
                    {
                        Tool = (Tool)Enum.Parse(typeof(Tool), f[0]),
                        Color = (Color)ColorConverter.ConvertFromString(f[1]),
                        Size = double.Parse(f[2], Inv),
                        FontSize = double.Parse(f[4], Inv),
                        Text = f[5].Length > 0 ? Encoding.UTF8.GetString(Convert.FromBase64String(f[5])) : null
                    };
                    foreach (string p in f[3].Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string[] xy = p.Split(',');
                        it.Points.Add(new Point(double.Parse(xy[0], Inv), double.Parse(xy[1], Inv)));
                    }
                    if (f.Length >= 7 && f[6].Length > 0)
                    {
                        it.Erased = new List<EraseMark>();
                        foreach (string ms in f[6].Split(';'))
                        {
                            int colon = ms.IndexOf(':');
                            if (colon <= 0) continue;
                            var em = new EraseMark { R = double.Parse(ms.Substring(0, colon), Inv) };
                            foreach (string p in ms.Substring(colon + 1).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
                            {
                                string[] xy = p.Split(',');
                                em.Points.Add(new Point(double.Parse(xy[0], Inv), double.Parse(xy[1], Inv)));
                            }
                            if (em.Points.Count > 0) it.Erased.Add(em);
                        }
                    }
                    if (it.Points.Count > 0) items.Add(it);
                }
                catch
                {
                    // Skip a damaged line, keep the rest of the drawing.
                }
            }
            return items;
        }

        /// <summary>"сегодня, 14:32" / "вчера, 09:10" / "3 дек, 18:05".</summary>
        public static string FriendlyTime(DateTime t)
        {
            DateTime today = DateTime.Today;
            string hm = t.ToString("HH:mm", Inv);
            if (t.Date == today) return "сегодня, " + hm;
            if (t.Date == today.AddDays(-1)) return "вчера, " + hm;
            string[] months = { "янв", "фев", "мар", "апр", "мая", "июн", "июл", "авг", "сен", "окт", "ноя", "дек" };
            string d = t.Day + " " + months[t.Month - 1];
            if (t.Year != today.Year) d += " " + t.Year;
            return d + ", " + hm;
        }
    }
}
