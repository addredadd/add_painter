using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using Forms = System.Windows.Forms;

namespace AddPainter
{
    /// <summary>What the settings window needs from the running app.</summary>
    public interface ISettingsHost
    {
        /// <summary>Registers a new global hotkey. Returns null on success or an error message.</summary>
        string ChangeHotkey(string text);
        void SuspendHotkey();
        void ResumeHotkey();
        bool Autostart { get; set; }
        void StartDrawing();
        void OpenScreenshots();
        void Exit();
    }

    /// <summary>Small dark settings window opened from the tray icon.</summary>
    public sealed class SettingsWindow : Window
    {
        static readonly Brush Bg = Frozen(0xFF, 0x17, 0x17, 0x1A);
        static readonly Brush Card = Frozen(0xFF, 0x22, 0x22, 0x27);
        static readonly Brush CardHover = Frozen(0xFF, 0x2A, 0x2A, 0x30);
        static readonly Brush Edge = Frozen(0xFF, 0x2E, 0x2E, 0x35);
        static readonly Brush Accent = Frozen(0xFF, 0x2F, 0x7C, 0xF6);
        static readonly Brush AccentHover = Frozen(0xFF, 0x4A, 0x8E, 0xFF);
        static readonly Brush Text = Frozen(0xFF, 0xF2, 0xF2, 0xF5);
        static readonly Brush Muted = Frozen(0xFF, 0x8C, 0x8C, 0x96);
        static readonly Brush Keycap = Frozen(0xFF, 0x33, 0x33, 0x3B);
        static readonly Brush Good = Frozen(0xFF, 0x34, 0xC7, 0x59);
        static readonly Brush Bad = Frozen(0xFF, 0xFF, 0x45, 0x3A);
        const string IconFont = "Segoe Fluent Icons, Segoe MDL2 Assets";

        readonly Settings settings;
        readonly ISettingsHost host;
        readonly Border panel;

        Border hotkeyBox;
        WrapPanel hotkeyKeys;
        TextBlock hotkeyHint;
        TextBlock hotkeyStatus;
        TextBlock folderText;
        Border autostartToggle;
        bool capturingHotkey;

        public SettingsWindow(Settings settings, ISettingsHost host)
        {
            this.settings = settings;
            this.host = host;

            Title = "add_painter — настройки";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ShowInTaskbar = true;
            FontFamily = AppFonts.Ui;
            FontSize = 13;
            Foreground = Text;
            UseLayoutRounding = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

            panel = BuildPanel();
            Content = panel;

            PreviewKeyDown += OnPreviewKeyDown;
            Deactivated += delegate { if (capturingHotkey) StopCapture(); };
            Closing += delegate(object s, System.ComponentModel.CancelEventArgs e)
            {
                // Keep the instance around; the tray icon reopens it.
                if (capturingHotkey) StopCapture();
                e.Cancel = true;
                Hide();
            };
        }

        /// <summary>The visual content, also used by the self-test to render a picture of the window.</summary>
        public FrameworkElement Panel
        {
            get { return panel; }
        }

        public void ShowAndFocus()
        {
            Refresh();
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }

        public void Refresh()
        {
            ShowHotkey(settings.HotkeyText, false);
            folderText.Text = settings.SaveFolder;
            folderText.ToolTip = settings.SaveFolder;
            SetToggle(autostartToggle, host.Autostart);
        }

        // ------------------------------------------------------------------ layout

        Border BuildPanel()
        {
            var stack = new StackPanel { Width = 400 };

            // Header: logo, name, close button. Dragging it moves the window.
            var header = new DockPanel { Background = Brushes.Transparent, Margin = new Thickness(0, 0, 0, 6) };
            header.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.ButtonState == MouseButtonState.Pressed) DragMove();
            };
            var close = IconButton("", "Закрыть (Esc)", delegate { Close(); });
            DockPanel.SetDock(close, Dock.Right);
            header.Children.Add(close);
            var title = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            title.Children.Add(Logo());
            var names = new StackPanel { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            names.Children.Add(new TextBlock { Text = "add_painter", FontSize = 17, FontWeight = FontWeights.Bold });
            names.Children.Add(new TextBlock { Text = "рисование поверх экрана · v" + Program.Version, FontSize = 11.5, Foreground = Muted, Margin = new Thickness(0, 1, 0, 0) });
            title.Children.Add(names);
            header.Children.Add(title);
            stack.Children.Add(header);

            // Hotkey
            stack.Children.Add(SectionLabel("Горячая клавиша"));
            hotkeyKeys = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            hotkeyHint = new TextBlock { Foreground = Muted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Text = "Изменить" };
            var hkDock = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(hotkeyHint, Dock.Right);
            hkDock.Children.Add(hotkeyHint);
            hkDock.Children.Add(hotkeyKeys);
            hotkeyBox = new Border
            {
                Background = Card, BorderBrush = Edge, BorderThickness = new Thickness(1.5), CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12, 0, 14, 0), Height = 52, Cursor = Cursors.Hand, Child = hkDock,
                ToolTip = "Нажмите и введите новое сочетание клавиш"
            };
            hotkeyBox.MouseEnter += delegate { if (!capturingHotkey) hotkeyBox.Background = CardHover; };
            hotkeyBox.MouseLeave += delegate { hotkeyBox.Background = Card; };
            hotkeyBox.MouseLeftButtonUp += delegate
            {
                if (capturingHotkey) StopCapture();
                else StartCapture();
            };
            stack.Children.Add(hotkeyBox);
            hotkeyStatus = new TextBlock
            {
                Text = "Открывает и закрывает режим рисования", FontSize = 11.5, Foreground = Muted,
                Margin = new Thickness(4, 7, 0, 0), TextWrapping = TextWrapping.Wrap
            };
            stack.Children.Add(hotkeyStatus);

            // Screenshots folder
            stack.Children.Add(SectionLabel("Папка для снимков"));
            folderText = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, FontSize = 12.5 };
            var folderRow = new DockPanel();
            var openBtn = IconButton("", "Открыть папку", delegate { host.OpenScreenshots(); });
            var changeBtn = IconButton("", "Выбрать другую папку", ChooseFolder);
            DockPanel.SetDock(openBtn, Dock.Right);
            DockPanel.SetDock(changeBtn, Dock.Right);
            folderRow.Children.Add(openBtn);
            folderRow.Children.Add(changeBtn);
            folderRow.Children.Add(folderText);
            stack.Children.Add(CardBox(folderRow, new Thickness(14, 6, 6, 6)));

            // System
            stack.Children.Add(SectionLabel("Система"));
            autostartToggle = Toggle();
            var autoRow = new DockPanel { Background = Brushes.Transparent, Cursor = Cursors.Hand };
            DockPanel.SetDock(autostartToggle, Dock.Right);
            autoRow.Children.Add(autostartToggle);
            autoRow.Children.Add(new TextBlock { Text = "Запускать вместе с Windows", VerticalAlignment = VerticalAlignment.Center });
            autoRow.MouseLeftButtonUp += delegate
            {
                try { host.Autostart = !host.Autostart; }
                catch { }
                SetToggle(autostartToggle, host.Autostart);
            };
            stack.Children.Add(CardBox(autoRow, new Thickness(14, 12, 12, 12)));

            // Shortcuts cheat sheet
            stack.Children.Add(SectionLabel("В режиме рисования"));
            stack.Children.Add(CardBox(Shortcuts(), new Thickness(14, 10, 14, 10)));

            // Footer
            var footer = new DockPanel { Margin = new Thickness(0, 18, 0, 0) };
            var draw = PrimaryButton("Рисовать", delegate
            {
                Hide();
                host.StartDrawing();
            });
            DockPanel.SetDock(draw, Dock.Right);
            footer.Children.Add(draw);
            var exit = new TextBlock
            {
                Text = "Выйти из программы", Foreground = Muted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand, HorizontalAlignment = HorizontalAlignment.Left
            };
            exit.MouseEnter += delegate { exit.Foreground = Bad; };
            exit.MouseLeave += delegate { exit.Foreground = Muted; };
            exit.MouseLeftButtonUp += delegate { host.Exit(); };
            footer.Children.Add(exit);
            stack.Children.Add(footer);

            return new Border
            {
                Background = Bg, BorderBrush = Edge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(18),
                Padding = new Thickness(22, 18, 22, 20), Margin = new Thickness(18), Child = stack,
                Effect = new DropShadowEffect { ShadowDepth = 4, BlurRadius = 24, Opacity = 0.45 }
            };
        }

        static UIElement Logo()
        {
            var g = new Grid { Width = 34, Height = 34 };
            g.Children.Add(new Ellipse { Fill = Accent });
            g.Children.Add(new Path
            {
                Data = Geometry.Parse("M8,22 C12,7 19,28 26,11"), Stroke = Brushes.White, StrokeThickness = 3.4,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            });
            return g;
        }

        static TextBlock SectionLabel(string text)
        {
            return new TextBlock
            {
                Text = text.ToUpperInvariant(), FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = Muted,
                Margin = new Thickness(4, 18, 0, 8)
            };
        }

        static Border CardBox(UIElement child, Thickness padding)
        {
            return new Border { Background = Card, BorderBrush = Edge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = padding, Child = child };
        }

        static UIElement Shortcuts()
        {
            string[,] rows =
            {
                { "P  M  N  A  B", "ручка, маркер, неон, стрелка, размытие" },
                { "L  R  O", "линия, прямоугольник, эллипс" },
                { "T  E", "текст, ластик" },
                { "1 … 0  ·  [  ]", "цвет, толщина" },
                { "Ctrl+Z  Ctrl+Y", "отменить, повторить" },
                { "Ctrl+C  Ctrl+S", "копировать, сохранить снимок" },
                { "F", "закрепить рисунок" },
                { "Esc", "закрыть и стереть" }
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int i = 0; i < rows.GetLength(0); i++)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var k = new TextBlock { Text = rows[i, 0], FontWeight = FontWeights.SemiBold, FontSize = 12, Margin = new Thickness(0, 3, 8, 3) };
                var v = new TextBlock { Text = rows[i, 1], FontSize = 12, Foreground = Muted, Margin = new Thickness(0, 3, 0, 3), TextWrapping = TextWrapping.Wrap };
                Grid.SetRow(k, i);
                Grid.SetRow(v, i);
                Grid.SetColumn(v, 1);
                grid.Children.Add(k);
                grid.Children.Add(v);
            }
            return grid;
        }

        static Border IconButton(string glyph, string tip, Action onClick)
        {
            var b = new Border
            {
                Width = 34, Height = 34, CornerRadius = new CornerRadius(9), Background = Brushes.Transparent, Cursor = Cursors.Hand,
                ToolTip = tip, Margin = new Thickness(2, 0, 0, 0),
                Child = new TextBlock
                {
                    Text = glyph, FontFamily = new FontFamily(IconFont), FontSize = 14, Foreground = Text,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                }
            };
            b.MouseEnter += delegate { b.Background = CardHover; };
            b.MouseLeave += delegate { b.Background = Brushes.Transparent; };
            b.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e) { e.Handled = true; };
            b.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                e.Handled = true;
                onClick();
            };
            return b;
        }

        static Border PrimaryButton(string text, Action onClick)
        {
            var b = new Border
            {
                Background = Accent, CornerRadius = new CornerRadius(11), Padding = new Thickness(22, 10, 22, 10), Cursor = Cursors.Hand,
                Child = new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White }
            };
            b.MouseEnter += delegate { b.Background = AccentHover; };
            b.MouseLeave += delegate { b.Background = Accent; };
            b.MouseLeftButtonUp += delegate { onClick(); };
            return b;
        }

        static Border Toggle()
        {
            var knob = new Ellipse { Width = 16, Height = 16, Fill = Brushes.White, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(3, 0, 3, 0) };
            return new Border { Width = 40, Height = 22, CornerRadius = new CornerRadius(11), Background = Keycap, Child = knob, VerticalAlignment = VerticalAlignment.Center };
        }

        static void SetToggle(Border toggle, bool on)
        {
            toggle.Background = on ? Accent : Keycap;
            ((FrameworkElement)toggle.Child).HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        }

        // ------------------------------------------------------------------ hotkey

        void ShowHotkey(string text, bool live)
        {
            hotkeyKeys.Children.Clear();
            string[] parts = text.Split('+');
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i].Length == 0) continue;
                if (hotkeyKeys.Children.Count > 0)
                    hotkeyKeys.Children.Add(new TextBlock { Text = "+", Foreground = Muted, Margin = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
                hotkeyKeys.Children.Add(new Border
                {
                    Background = live ? CardHover : Keycap, CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 5, 10, 5),
                    BorderBrush = Edge, BorderThickness = new Thickness(0, 0, 0, 2),
                    Child = new TextBlock { Text = parts[i], FontWeight = FontWeights.SemiBold, FontSize = 13 }
                });
            }
        }

        void StartCapture()
        {
            capturingHotkey = true;
            host.SuspendHotkey(); // otherwise pressing the current hotkey would toggle draw mode instead of reaching us
            hotkeyBox.BorderBrush = Accent;
            hotkeyKeys.Children.Clear();
            hotkeyKeys.Children.Add(new TextBlock { Text = "Нажмите сочетание…", Foreground = Text, VerticalAlignment = VerticalAlignment.Center });
            hotkeyHint.Text = "Esc — отмена";
            SetStatus("Например Ctrl+Alt+D, Ctrl+Shift+F9 или просто F8", Muted);
            Focus();
        }

        void StopCapture()
        {
            capturingHotkey = false;
            hotkeyBox.BorderBrush = Edge;
            hotkeyHint.Text = "Изменить";
            ShowHotkey(settings.HotkeyText, false);
            host.ResumeHotkey();
        }

        void SetStatus(string text, Brush brush)
        {
            hotkeyStatus.Text = text;
            hotkeyStatus.Foreground = brush;
        }

        void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (!capturingHotkey)
            {
                if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    Close();
                }
                return;
            }
            e.Handled = true;
            Key key = e.Key == Key.System ? e.SystemKey : e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
            if (key == Key.Escape)
            {
                StopCapture();
                SetStatus("Открывает и закрывает режим рисования", Muted);
                return;
            }
            uint mods = 0;
            ModifierKeys m = Keyboard.Modifiers;
            if ((m & ModifierKeys.Control) != 0) mods |= NativeMethods.MOD_CONTROL;
            if ((m & ModifierKeys.Alt) != 0) mods |= NativeMethods.MOD_ALT;
            if ((m & ModifierKeys.Shift) != 0) mods |= NativeMethods.MOD_SHIFT;
            if ((m & ModifierKeys.Windows) != 0 || Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin)) mods |= NativeMethods.MOD_WIN;

            bool modifierOnly = key == Key.LeftCtrl || key == Key.RightCtrl || key == Key.LeftAlt || key == Key.RightAlt
                                || key == Key.LeftShift || key == Key.RightShift || key == Key.LWin || key == Key.RWin;
            if (modifierOnly)
            {
                ShowHotkey(Settings.FormatHotkey(mods, Key.None).Replace("None", ""), true);
                return;
            }
            bool fKey = key >= Key.F1 && key <= Key.F24;
            if (mods == 0 && !fKey)
            {
                SetStatus("Добавьте Ctrl, Alt, Shift или Win — одиночная клавиша мешала бы печатать", Bad);
                return;
            }
            string text = Settings.FormatHotkey(mods, key);
            uint pm, pv;
            if (!Settings.TryParseHotkey(text, out pm, out pv))
            {
                SetStatus("Эту клавишу нельзя назначить, попробуйте другую", Bad);
                return;
            }
            capturingHotkey = false;
            hotkeyBox.BorderBrush = Edge;
            hotkeyHint.Text = "Изменить";
            string error = host.ChangeHotkey(text);
            ShowHotkey(settings.HotkeyText, false);
            if (error == null) SetStatus("Готово: " + settings.HotkeyText + " открывает режим рисования", Good);
            else SetStatus(error, Bad);
        }

        // ------------------------------------------------------------------ folder

        void ChooseFolder()
        {
            using (var dlg = new Forms.FolderBrowserDialog
            {
                Description = "Куда сохранять снимки экрана",
                SelectedPath = settings.SaveFolder,
                ShowNewFolderButton = true
            })
            {
                if (dlg.ShowDialog() != Forms.DialogResult.OK) return;
                settings.SaveFolder = dlg.SelectedPath;
                try { settings.Save(); }
                catch { }
                folderText.Text = settings.SaveFolder;
                folderText.ToolTip = settings.SaveFolder;
            }
        }

        static Brush Frozen(byte a, byte r, byte g, byte b)
        {
            var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            br.Freeze();
            return br;
        }
    }
}
