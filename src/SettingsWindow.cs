using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using Forms = System.Windows.Forms;

namespace AddPainter
{
    /// <summary>What the settings window needs from the running app.</summary>
    public interface ISettingsHost
    {
        /// <summary>Assigns a shortcut (see Settings.Hotkeys). Returns null on success or an error message.</summary>
        string ChangeHotkey(string id, string text);
        /// <summary>Puts every shortcut back to its default. Returns null or a message about the ones that could not be registered.</summary>
        string ResetHotkeys();
        void SuspendHotkey();
        void ResumeHotkey();
        bool Autostart { get; set; }
        void StartDrawing();
        void OpenScreenshots();
        void Exit();
        bool IsRecording { get; }
        void ToggleRecording();
        void SetMic(bool on);
        void SetDesktopAudio(bool on);
        /// <summary>Lazy mouse on/off and its strength 1…100 (saved, and applied to the drawing toolbar).</summary>
        void SetLazyMouse(bool on, int strength);
    }

    /// <summary>Small dark settings window opened from the tray icon. Has a main page and a page with all the shortcuts.</summary>
    public sealed class SettingsWindow : Window
    {
        static readonly Brush UiText = Frozen(0xFF, 0xF8, 0xE8, 0xCE);
        internal static readonly Brush Bg = Frozen(0xFF, 0x1F, 0x1F, 0x1F);
        internal static readonly Brush Card = Frozen(0xFF, 0x26, 0x29, 0x2F);
        internal static readonly Brush CardHover = Frozen(0xFF, 0x2C, 0x34, 0x42);
        internal static readonly Brush Edge = Frozen(0xFF, 0x34, 0x3C, 0x4A);
        internal static readonly Brush Accent = Frozen(0xFF, 0x2F, 0x48, 0x74);
        internal static readonly Brush AccentHover = Frozen(0xFF, 0x3A, 0x57, 0x88);
        internal static readonly Brush Text = Frozen(0xFF, 0xF8, 0xE8, 0xCE);
        internal static readonly Brush Muted = Frozen(0xFF, 0xA1, 0x97, 0x88);
        internal static readonly Brush Keycap = Frozen(0xFF, 0x2C, 0x34, 0x42);
        internal static readonly Brush Good = Frozen(0xFF, 0x34, 0xC7, 0x59);
        internal static readonly Brush Bad = Frozen(0xFF, 0xFF, 0x45, 0x3A);
        const string IconFont = "Segoe Fluent Icons, Segoe MDL2 Assets";
        const string KeysHint = "Щёлкните по сочетанию и нажмите новое. Esc — отмена.";

        readonly Settings settings;
        readonly ISettingsHost host;
        readonly Border panel;
        FrameworkElement mainPage, keysPage;

        readonly List<KeyRow> keyRows = new List<KeyRow>();
        KeyRow capturing;
        TextBlock keysSummary, keysStatus;
        TextBlock folderText;
        Border autostartToggle, micToggle, soundToggle, lazyToggle;
        Slider lazySlider;
        TextBlock lazyValue;
        bool updatingLazy;
        TextBlock recordButtonText;
        Border recordButton;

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
            Deactivated += delegate { if (capturing != null) StopCapture(); };
            Closing += delegate(object s, System.ComponentModel.CancelEventArgs e)
            {
                // Keep the instance around; the tray icon reopens it.
                if (capturing != null) StopCapture();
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
            ShowPage(false);
            Refresh();
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }

        /// <summary>Switches between the main page and the shortcuts page.</summary>
        public void ShowPage(bool keys)
        {
            if (capturing != null) StopCapture();
            mainPage.Visibility = keys ? Visibility.Collapsed : Visibility.Visible;
            keysPage.Visibility = keys ? Visibility.Visible : Visibility.Collapsed;
            if (keys) SetKeysStatus(KeysHint, Muted);
            Refresh();
        }

        public void Refresh()
        {
            foreach (KeyRow r in keyRows) r.Show(settings.KeyLabel(r.Def.Id), false);
            keysSummary.Text = "Рисовать " + settings.HotkeyText + "  ·  запись " + settings.RecordHotkeyText + "  ·  скрыть " + settings.HideHotkeyText;
            folderText.Text = settings.SaveFolder;
            folderText.ToolTip = settings.SaveFolder;
            SetToggle(autostartToggle, host.Autostart);
            SetToggle(micToggle, settings.RecordMic);
            SetToggle(soundToggle, settings.RecordSystemAudio);
            SetToggle(lazyToggle, settings.LazyMouse);
            updatingLazy = true;
            lazySlider.Value = settings.LazyStrength;
            updatingLazy = false;
            lazyValue.Text = settings.LazyStrength.ToString();
            lazySlider.Opacity = lazyValue.Opacity = settings.LazyMouse ? 1 : 0.5;
            recordButtonText.Text = host.IsRecording ? "Остановить запись" : "Записать экран";
        }

        // ------------------------------------------------------------------ layout

        Border BuildPanel()
        {
            mainPage = BuildMainPage();
            keysPage = BuildKeysPage();
            keysPage.Visibility = Visibility.Collapsed;
            var pages = new Grid();
            pages.Children.Add(mainPage);
            pages.Children.Add(keysPage);
            return new Border
            {
                Background = Bg, BorderBrush = Edge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(18),
                Padding = new Thickness(22, 18, 22, 20), Margin = new Thickness(18), Child = pages,
                Effect = new DropShadowEffect { ShadowDepth = 4, BlurRadius = 24, Opacity = 0.45 }
            };
        }

        /// <summary>Title bar that moves the window; logo + name on the main page, a back button on the shortcuts page.</summary>
        DockPanel Header(UIElement left)
        {
            var header = new DockPanel { Background = Brushes.Transparent, Margin = new Thickness(0, 0, 0, 6) };
            header.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.ButtonState == MouseButtonState.Pressed) DragMove();
            };
            var close = IconButton("", "Закрыть (Esc)", delegate { Close(); });
            DockPanel.SetDock(close, Dock.Right);
            header.Children.Add(close);
            header.Children.Add(left);
            return header;
        }

        FrameworkElement BuildMainPage()
        {
            var stack = new StackPanel { Width = 400 };

            var title = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            title.Children.Add(Logo());
            var names = new StackPanel { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            names.Children.Add(new TextBlock { Text = "add_painter", FontSize = 17, FontWeight = FontWeights.Bold });
            names.Children.Add(new TextBlock { Text = "рисование и запись экрана · v" + Program.Version, FontSize = 11.5, Foreground = Muted, Margin = new Thickness(0, 1, 0, 0) });
            title.Children.Add(names);
            stack.Children.Add(Header(title));

            // Shortcuts: a summary that opens the shortcuts page.
            stack.Children.Add(SectionLabel("Горячие клавиши"));
            var keysRow = new DockPanel { Background = Brushes.Transparent, Cursor = Cursors.Hand };
            var chevron = new TextBlock { Text = "", FontFamily = new FontFamily(IconFont), FontSize = 12, Foreground = Muted, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(chevron, Dock.Right);
            keysRow.Children.Add(chevron);
            var kbd = new TextBlock { Text = "", FontFamily = new FontFamily(IconFont), FontSize = 16, Foreground = Muted, Width = 30, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(kbd, Dock.Left);
            keysRow.Children.Add(kbd);
            var keysText = new StackPanel();
            keysText.Children.Add(new TextBlock { Text = "Все горячие клавиши", FontWeight = FontWeights.SemiBold });
            keysSummary = new TextBlock { FontSize = 11.5, Foreground = Muted, Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap };
            keysText.Children.Add(keysSummary);
            keysRow.Children.Add(keysText);
            var keysCard = CardBox(keysRow, new Thickness(14, 11, 14, 11));
            keysCard.Cursor = Cursors.Hand;
            keysCard.ToolTip = "Поменять любое сочетание или сбросить все по умолчанию";
            keysCard.MouseEnter += delegate { keysCard.Background = CardHover; };
            keysCard.MouseLeave += delegate { keysCard.Background = Card; };
            keysCard.MouseLeftButtonUp += delegate { ShowPage(true); };
            stack.Children.Add(keysCard);

            // Lazy mouse
            stack.Children.Add(SectionLabel("Рисование"));
            var lazy = new StackPanel();
            lazyToggle = Toggle();
            lazy.Children.Add(ToggleRow(lazyToggle, "", "Плавная линия (lazy mouse)", delegate
            {
                host.SetLazyMouse(!settings.LazyMouse, settings.LazyStrength);
                Refresh();
            }));
            var strengthRow = new DockPanel { Margin = new Thickness(26, 10, 0, 0) };
            var strengthLabel = new TextBlock { Text = "Сглаживание", Foreground = Muted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Width = 92 };
            DockPanel.SetDock(strengthLabel, Dock.Left);
            lazyValue = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold, Width = 30, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(lazyValue, Dock.Right);
            lazySlider = new Slider { Minimum = 1, Maximum = 100, VerticalAlignment = VerticalAlignment.Center, Focusable = false };
            SliderDrag.Attach(lazySlider);
            lazySlider.ValueChanged += delegate
            {
                if (updatingLazy) return;
                // Moving the slider turns lazy mouse on.
                host.SetLazyMouse(true, (int)Math.Round(lazySlider.Value));
                Refresh();
            };
            strengthRow.Children.Add(strengthLabel);
            strengthRow.Children.Add(lazyValue);
            strengthRow.Children.Add(lazySlider);
            lazy.Children.Add(strengthRow);
            stack.Children.Add(CardBox(lazy, new Thickness(14, 12, 12, 12)));
            stack.Children.Add(Hint("Кисть тянется за курсором на нитке и сглаживает дрожание руки: чем больше сглаживание, тем длиннее нитка и ровнее линия."));

            // Recording
            stack.Children.Add(SectionLabel("Запись экрана · MP4, 30 кадров/с"));
            var audio = new StackPanel();
            soundToggle = Toggle();
            micToggle = Toggle();
            var soundRow = ToggleRow(soundToggle, "", "Звук компьютера", delegate
            {
                host.SetDesktopAudio(!settings.RecordSystemAudio);
                SetToggle(soundToggle, settings.RecordSystemAudio);
            });
            var micRow = ToggleRow(micToggle, "", "Микрофон", delegate
            {
                host.SetMic(!settings.RecordMic);
                SetToggle(micToggle, settings.RecordMic);
            });
            micRow.Margin = new Thickness(0, 12, 0, 0);
            audio.Children.Add(soundRow);
            audio.Children.Add(new Border { Height = 1, Background = Edge, Margin = new Thickness(-14, 12, -12, 0) });
            audio.Children.Add(micRow);
            stack.Children.Add(CardBox(audio, new Thickness(14, 12, 12, 12)));
            stack.Children.Add(Hint("Пишется область, отмеченная рамкой в режиме рисования (сначала это весь экран). Звук можно включать и выключать прямо во время записи."));

            // Folder
            stack.Children.Add(SectionLabel("Папка для снимков и видео"));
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
            stack.Children.Add(CardBox(ToggleRow(autostartToggle, null, "Запускать вместе с Windows", delegate
            {
                try { host.Autostart = !host.Autostart; }
                catch { }
                SetToggle(autostartToggle, host.Autostart);
            }), new Thickness(14, 12, 12, 12)));

            // Footer
            var footer = new DockPanel { Margin = new Thickness(0, 18, 0, 0) };
            var draw = PrimaryButton("Рисовать", delegate
            {
                Hide();
                host.StartDrawing();
            });
            DockPanel.SetDock(draw, Dock.Right);
            footer.Children.Add(draw);
            recordButtonText = new TextBlock { Text = "Записать экран", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            var recRow = new StackPanel { Orientation = Orientation.Horizontal };
            recRow.Children.Add(new Ellipse { Width = 9, Height = 9, Fill = Bad, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
            recRow.Children.Add(recordButtonText);
            recordButton = SecondaryButton(recRow, delegate
            {
                bool start = !host.IsRecording;
                if (start) Hide();
                host.ToggleRecording();
                Refresh();
            });
            recordButton.Margin = new Thickness(0, 0, 8, 0);
            DockPanel.SetDock(recordButton, Dock.Right);
            footer.Children.Add(recordButton);
            var exit = new TextBlock
            {
                Text = "Выйти", Foreground = Muted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand, HorizontalAlignment = HorizontalAlignment.Left, ToolTip = "Закрыть программу"
            };
            exit.MouseEnter += delegate { exit.Foreground = Bad; };
            exit.MouseLeave += delegate { exit.Foreground = Muted; };
            exit.MouseLeftButtonUp += delegate { host.Exit(); };
            footer.Children.Add(exit);
            stack.Children.Add(footer);
            return stack;
        }

        FrameworkElement BuildKeysPage()
        {
            var stack = new StackPanel { Width = 540 };

            var title = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            title.Children.Add(IconButton("", "Назад", delegate { ShowPage(false); }));
            title.Children.Add(new TextBlock { Text = "Горячие клавиши", FontSize = 17, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
            stack.Children.Add(Header(title));
            keysStatus = new TextBlock { FontSize = 12, Foreground = Muted, Margin = new Thickness(4, 2, 0, 0), TextWrapping = TextWrapping.Wrap, MinHeight = 32 };
            stack.Children.Add(keysStatus);

            var list = new StackPanel();
            list.Children.Add(SectionLabel("Работают везде"));
            var global = new StackPanel();
            foreach (HotkeyDef d in Settings.Hotkeys)
            {
                if (!d.Global) continue;
                if (global.Children.Count > 0) global.Children.Add(new Border { Height = 1, Background = Edge, Margin = new Thickness(-14, 0, -14, 0) });
                global.Children.Add(NewKeyRow(d).Root);
            }
            list.Children.Add(CardBox(global, new Thickness(14, 0, 14, 0)));

            list.Children.Add(SectionLabel("В режиме рисования"));
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            var locals = new List<HotkeyDef>();
            foreach (HotkeyDef d in Settings.Hotkeys) if (!d.Global) locals.Add(d);
            int rows = (locals.Count + 1) / 2;
            for (int i = 0; i < rows; i++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int i = 0; i < locals.Count; i++)
            {
                // Fill the left column first, then the right one.
                FrameworkElement el = NewKeyRow(locals[i]).Root;
                el.Margin = new Thickness(i < rows ? 0 : 14, 0, i < rows ? 14 : 0, 0);
                Grid.SetRow(el, i % rows);
                Grid.SetColumn(el, i < rows ? 0 : 2);
                grid.Children.Add(el);
            }
            var divider = new Border { Background = Edge };
            Grid.SetColumn(divider, 1);
            Grid.SetRowSpan(divider, Math.Max(1, rows));
            grid.Children.Add(divider);
            list.Children.Add(CardBox(grid, new Thickness(14, 2, 14, 2)));
            list.Children.Add(Hint("Не меняются: 1 … 0 — цвета, [ ] и колесо мыши — толщина, Shift — ровные фигуры, а вместе с копированием и сохранением — снимок всех мониторов. В тексте Enter — готово, Shift+Enter — новая строка."));

            var scroll = new ScrollViewer
            {
                Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                MaxHeight = Math.Max(320, SystemParameters.WorkArea.Height - 250), Padding = new Thickness(0, 0, 4, 0)
            };
            scroll.Resources.Add(typeof(ScrollBar), SlimScrollBar());
            stack.Children.Add(scroll);

            var footer = new DockPanel { Margin = new Thickness(0, 18, 0, 0) };
            var done = PrimaryButton("Готово", delegate { ShowPage(false); });
            DockPanel.SetDock(done, Dock.Right);
            footer.Children.Add(done);
            var resetRow = new StackPanel { Orientation = Orientation.Horizontal };
            resetRow.Children.Add(new TextBlock { Text = "", FontFamily = new FontFamily(IconFont), FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            resetRow.Children.Add(new TextBlock { Text = "Сбросить по умолчанию", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            var reset = SecondaryButton(resetRow, ResetKeys);
            reset.HorizontalAlignment = HorizontalAlignment.Left;
            reset.ToolTip = "Вернуть все сочетания как при установке";
            footer.Children.Add(reset);
            stack.Children.Add(footer);
            return stack;
        }

        KeyRow NewKeyRow(HotkeyDef d)
        {
            var row = new KeyRow(this, d);
            keyRows.Add(row);
            return row;
        }

        void ResetKeys()
        {
            if (capturing != null) StopCapture();
            string error = host.ResetHotkeys();
            Refresh();
            if (error == null) SetKeysStatus("Все сочетания вернулись к стандартным.", Good);
            else SetKeysStatus(error, Bad);
        }

        void SetKeysStatus(string text, Brush brush)
        {
            keysStatus.Text = text;
            keysStatus.Foreground = brush;
        }

        /// <summary>A thin rounded scrollbar that fits the dark window (the stock one is light grey).</summary>
        static Style SlimScrollBar()
        {
            const string xaml =
                "<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='ScrollBar'>" +
                "<Setter Property='Width' Value='6'/><Setter Property='MinWidth' Value='6'/>" +
                "<Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ScrollBar'>" +
                "<Track x:Name='PART_Track' IsDirectionReversed='True'><Track.Thumb><Thumb><Thumb.Template>" +
                "<ControlTemplate TargetType='Thumb'><Border CornerRadius='3' Background='#55FFFFFF'/></ControlTemplate>" +
                "</Thumb.Template></Thumb></Track.Thumb></Track>" +
                "</ControlTemplate></Setter.Value></Setter></Style>";
            return (Style)XamlReader.Parse(xaml);
        }

        static UIElement Logo()
        {
            var g = new Grid { Width = 34, Height = 34 };
            g.Children.Add(new Ellipse { Fill = Accent });
            g.Children.Add(new Path
            {
                Data = Geometry.Parse("M8,22 C12,7 19,28 26,11"), Stroke = UiText, StrokeThickness = 3.4,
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

        static TextBlock Hint(string text)
        {
            return new TextBlock { Text = text, FontSize = 11.5, Foreground = Muted, Margin = new Thickness(4, 7, 0, 0), TextWrapping = TextWrapping.Wrap };
        }

        static Border CardBox(UIElement child, Thickness padding)
        {
            return new Border { Background = Card, BorderBrush = Edge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = padding, Child = child };
        }

        static DockPanel ToggleRow(Border toggle, string glyph, string text, Action onClick)
        {
            var row = new DockPanel { Background = Brushes.Transparent, Cursor = Cursors.Hand };
            DockPanel.SetDock(toggle, Dock.Right);
            row.Children.Add(toggle);
            if (glyph != null)
            {
                var icon = new TextBlock
                {
                    Text = glyph, FontFamily = new FontFamily(IconFont), FontSize = 15, Foreground = Muted, Width = 26,
                    VerticalAlignment = VerticalAlignment.Center
                };
                DockPanel.SetDock(icon, Dock.Left);
                row.Children.Add(icon);
            }
            row.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
            row.MouseLeftButtonUp += delegate { onClick(); };
            return row;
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
                Child = new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, Foreground = UiText }
            };
            b.MouseEnter += delegate { b.Background = AccentHover; };
            b.MouseLeave += delegate { b.Background = Accent; };
            b.MouseLeftButtonUp += delegate { onClick(); };
            return b;
        }

        static Border SecondaryButton(UIElement content, Action onClick)
        {
            var b = new Border
            {
                Background = Card, BorderBrush = Edge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(11),
                Padding = new Thickness(14, 9, 16, 9), Cursor = Cursors.Hand, Child = content
            };
            b.MouseEnter += delegate { b.Background = CardHover; };
            b.MouseLeave += delegate { b.Background = Card; };
            b.MouseLeftButtonUp += delegate { onClick(); };
            return b;
        }

        static Border Toggle()
        {
            var knob = new Ellipse { Width = 16, Height = 16, Fill = UiText, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(3, 0, 3, 0) };
            return new Border { Width = 40, Height = 22, CornerRadius = new CornerRadius(11), Background = Keycap, Child = knob, VerticalAlignment = VerticalAlignment.Center };
        }

        static void SetToggle(Border toggle, bool on)
        {
            toggle.Background = on ? Accent : Keycap;
            ((FrameworkElement)toggle.Child).HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        }

        // ------------------------------------------------------------------ hotkeys

        /// <summary>One line of the shortcuts page: what it does and a click-to-record key box.</summary>
        sealed class KeyRow
        {
            public readonly HotkeyDef Def;
            readonly Border box;
            readonly TextBlock keyText;
            public readonly DockPanel Root;

            public KeyRow(SettingsWindow owner, HotkeyDef def)
            {
                Def = def;
                keyText = new TextBlock { FontWeight = FontWeights.SemiBold, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
                box = new Border
                {
                    Background = Keycap, CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 4, 10, 4), MinWidth = 44,
                    BorderBrush = Edge, BorderThickness = new Thickness(1, 1, 1, 2), Child = keyText, Cursor = Cursors.Hand,
                    VerticalAlignment = VerticalAlignment.Center, ToolTip = "Щёлкните и нажмите новое сочетание"
                };
                keyText.HorizontalAlignment = HorizontalAlignment.Center;
                Root = new DockPanel { Background = Brushes.Transparent, Cursor = Cursors.Hand, MinHeight = def.Global ? 46 : 38 };
                DockPanel.SetDock(box, Dock.Right);
                Root.Children.Add(box);
                Root.Children.Add(new TextBlock { Text = def.Title, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, FontSize = def.Global ? 13 : 12.5, Margin = new Thickness(0, 0, 8, 0) });
                Root.MouseEnter += delegate { if (owner.capturing != this) box.Background = CardHover; };
                Root.MouseLeave += delegate { if (owner.capturing != this) box.Background = Keycap; };
                Root.MouseLeftButtonUp += delegate
                {
                    if (owner.capturing == this) owner.StopCapture();
                    else owner.StartCapture(this);
                };
            }

            public void Show(string text, bool live)
            {
                keyText.Text = text;
                keyText.Foreground = live ? Muted : Text;
            }

            public void BeginCapture()
            {
                box.BorderBrush = Accent;
                box.Background = CardHover;
                Show("нажмите…", true);
            }

            public void EndCapture(string current)
            {
                box.BorderBrush = Edge;
                box.Background = Keycap;
                Show(current, false);
            }
        }

        void StartCapture(KeyRow row)
        {
            if (capturing != null) StopCapture();
            capturing = row;
            host.SuspendHotkey(); // otherwise pressing a current hotkey would trigger it instead of reaching us
            row.BeginCapture();
            SetKeysStatus("«" + row.Def.Title + "»: нажмите новое сочетание. Esc — отмена.", Text);
            Focus();
        }

        void StopCapture()
        {
            KeyRow row = capturing;
            capturing = null;
            if (row != null) row.EndCapture(settings.KeyLabel(row.Def.Id));
            host.ResumeHotkey();
        }

        void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            KeyRow row = capturing;
            if (row == null)
            {
                if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    if (keysPage.Visibility == Visibility.Visible) ShowPage(false);
                    else Close();
                }
                return;
            }
            e.Handled = true;
            Key key = e.Key == Key.System ? e.SystemKey : e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
            if (key == Key.Escape)
            {
                StopCapture();
                SetKeysStatus(KeysHint, Muted);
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
                row.Show(Settings.FormatHotkey(mods, Key.None).Replace("None", "…"), true);
                return;
            }
            bool fKey = key >= Key.F1 && key <= Key.F24;
            if (row.Def.Global && mods == 0 && !fKey)
            {
                SetKeysStatus("Эта клавиша работает везде, поэтому добавьте Ctrl, Alt, Shift или Win — одиночная клавиша мешала бы печатать.", Bad);
                return;
            }
            bool fixedKey = (key >= Key.D0 && key <= Key.D9) || (key >= Key.NumPad0 && key <= Key.NumPad9)
                            || key == Key.OemOpenBrackets || key == Key.OemCloseBrackets;
            if (!row.Def.Global && mods == 0 && fixedKey)
            {
                SetKeysStatus("Цифры и [ ] уже заняты цветами и толщиной. Выберите другую клавишу или добавьте Ctrl / Alt.", Bad);
                return;
            }
            string text = Settings.FormatHotkey(mods, key);
            uint pm, pv;
            if (!Settings.TryParseHotkey(text, out pm, out pv))
            {
                SetKeysStatus("Эту клавишу нельзя назначить, попробуйте другую.", Bad);
                return;
            }
            capturing = null;
            string error = host.ChangeHotkey(row.Def.Id, text);
            row.EndCapture(settings.KeyLabel(row.Def.Id));
            host.ResumeHotkey();
            Refresh();
            if (error == null) SetKeysStatus("Готово: «" + row.Def.Title + "» — " + settings.KeyLabel(row.Def.Id) + ".", Good);
            else SetKeysStatus(error, Bad);
        }

        // ------------------------------------------------------------------ folder

        void ChooseFolder()
        {
            using (var dlg = new Forms.FolderBrowserDialog
            {
                Description = "Куда сохранять снимки экрана и видео",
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
