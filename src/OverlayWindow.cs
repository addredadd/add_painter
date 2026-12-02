using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace AddPainter
{
    public enum Tool { Pen, Marker, Neon, Arrow, Blur, Line, Rect, Ellipse, Text, Eraser }

    sealed class UndoStep
    {
        public readonly List<UIElement> Added = new List<UIElement>();
        public readonly List<KeyValuePair<int, UIElement>> Removed = new List<KeyValuePair<int, UIElement>>();
        // Erasing cuts strokes into pieces: such a step simply remembers the whole layer before and after.
        public List<UIElement> Before, After;

        public bool IsEmpty
        {
            get { return Added.Count == 0 && Removed.Count == 0 && Before == null; }
        }
    }

    /// <summary>
    /// Transparent, topmost, layered window that covers the whole virtual desktop.
    /// Windows beneath keep running and repainting live: nothing is frozen, the overlay only adds strokes on top.
    /// </summary>
    public sealed class OverlayWindow : Window
    {
        static readonly Color[] Palette =
        {
            Color.FromRgb(0xFF, 0xFF, 0xFF), Color.FromRgb(0x1C, 0x1C, 0x1E), Color.FromRgb(0xFF, 0x3B, 0x30),
            Color.FromRgb(0xFF, 0x95, 0x00), Color.FromRgb(0xFF, 0xD6, 0x0A), Color.FromRgb(0x34, 0xC7, 0x59),
            Color.FromRgb(0x30, 0xD5, 0xE8), Color.FromRgb(0x0A, 0x84, 0xFF), Color.FromRgb(0xBF, 0x5A, 0xF2),
            Color.FromRgb(0xFF, 0x2D, 0x8A)
        };

        static readonly Brush PanelBrush = Frozen(Color.FromArgb(0xF5, 0x26, 0x26, 0x24));
        static readonly Brush HoverBrush = Frozen(Color.FromArgb(0x1C, 0xFF, 0xFF, 0xF0));
        static readonly Brush SelectedBrush = Frozen(Color.FromArgb(0xFF, 0xD9, 0x77, 0x57));
        static readonly Brush SeparatorBrush = Frozen(Color.FromArgb(0x20, 0xFF, 0xFF, 0xF0));
        static readonly Brush SwatchIdleBorder = Frozen(Color.FromArgb(0x50, 0xFF, 0xFF, 0xFF));
        const string IconFont = "Segoe Fluent Icons, Segoe MDL2 Assets";

        readonly Settings settings;
        readonly Grid root = new Grid();
        readonly Canvas ink = new Canvas();
        readonly Canvas ui = new Canvas();
        readonly Dictionary<Tool, Border> toolButtons = new Dictionary<Tool, Border>();
        readonly List<Border> swatches = new List<Border>();
        readonly List<UndoStep> undo = new List<UndoStep>();
        readonly List<UndoStep> redo = new List<UndoStep>();

        Border toolbar;
        ColorPicker picker;
        Border customSwatch;
        Ellipse customDot;
        Slider sizeSlider;
        Ellipse sizePreview;
        Ellipse cursorRing;
        Border toast;
        TextBlock toastText;
        DispatcherTimer toastTimer;

        Tool tool = Tool.Pen;
        Color color;
        double size = 6;
        bool updatingSlider;

        IntPtr hwnd;
        bool pinned;
        bool capturing;
        string selfTestFile;
        string lastCaptureMessage;
        public bool AllowClose;

        // Current gesture
        bool drawing;
        Point startPt, lastPt;
        List<Point> raw;
        UIElement current;
        PolyQuadraticBezierSegment seg;
        Path shapePath;
        Path arrowHead;
        TextBox textEditor;
        TextBlock editingBlock; // existing text being edited (hidden while the editor is open)
        double gestureSize;
        Point shapeEnd;
        UndoStep lastDotStep; // a single click with a brush leaves a dot; a double click on text removes it again

        // Lazy mouse: the brush trails the cursor on a string of LazyRadius, which evens out hand jitter.
        Point brushPt;
        Line lazyString;
        Ellipse lazyDot;
        Border lazyButton;
        Slider lazySlider;
        bool updatingLazy;

        // Toolbar dragging
        bool draggingToolbar;
        Point dragOffset;

        // History
        Border historyPanel;
        StackPanel historyList;
        string loadedEntry;
        int loadedVersion = -1;
        int inkVersion;

        // Recording
        ScreenRecorder recorder;
        Border recordButton;
        DispatcherTimer recordTimer;
        int renderedVersion = -1;
        bool overlaySent;
        OverlayRenderer layerRenderer;
        RenderTargetBitmap overlayRtb;
        readonly System.Diagnostics.Stopwatch renderClock = System.Diagnostics.Stopwatch.StartNew();
        long lastRenderAt;
        long renderCount, renderTotal, renderMax; // stats for the record self-test

        /// <summary>The record button in the toolbar was pressed.</summary>
        public event Action RecordRequested;

        public OverlayWindow(Settings settings)
        {
            this.settings = settings;
            color = Palette[2];

            Title = "add_painter";
            FontFamily = AppFonts.Ui;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            ShowActivated = true;
            WindowStartupLocation = WindowStartupLocation.Manual;
            // Alpha 1/255: invisible, but lets the overlay receive mouse input everywhere.
            Background = Frozen(Color.FromArgb(1, 0, 0, 0));

            ink.Background = Brushes.Transparent;
            ink.ClipToBounds = true;
            root.Children.Add(ink);
            root.Children.Add(ui);
            Content = root;

            cursorRing = new Ellipse
            {
                Stroke = Brushes.White, StrokeThickness = 1.2, IsHitTestVisible = false, Visibility = Visibility.Collapsed,
                Effect = new DropShadowEffect { ShadowDepth = 0, BlurRadius = 2, Opacity = 1 }
            };
            ui.Children.Add(cursorRing);
            lazyString = new Line
            {
                Stroke = Brushes.White, StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 3, 3 }, IsHitTestVisible = false,
                Visibility = Visibility.Collapsed, Effect = new DropShadowEffect { ShadowDepth = 0, BlurRadius = 2, Opacity = 1 }
            };
            lazyDot = new Ellipse
            {
                Width = 6, Height = 6, Fill = Brushes.White, IsHitTestVisible = false, Visibility = Visibility.Collapsed,
                Effect = new DropShadowEffect { ShadowDepth = 0, BlurRadius = 2, Opacity = 1 }
            };
            ui.Children.Add(lazyString);
            ui.Children.Add(lazyDot);

            BuildToolbar();
            BuildColorPicker();
            BuildHistoryPanel();
            BuildToast();
            BuildRegion();

            ink.MouseLeftButtonDown += InkDown;
            ink.MouseMove += InkMove;
            ink.MouseLeftButtonUp += InkUp;
            ink.LostMouseCapture += delegate
            {
                if (regionSelecting) FinishRegionSelect();
                if (drawing) EndGesture();
            };
            ink.MouseWheel += delegate(object s, MouseWheelEventArgs e)
            {
                if (pinned || selectingRegion) return;
                if (textEditor == null && tool == Tool.Text)
                {
                    TextBlock hit = TextAt(e.GetPosition(ink));
                    if (hit != null)
                    {
                        ResizeText(hit, e.Delta > 0 ? 1.1 : 1 / 1.1);
                        e.Handled = true;
                        return;
                    }
                }
                SetSize(size + (e.Delta > 0 ? 1 : -1) * Math.Max(1, Math.Round(size * 0.1)));
                UpdateCursorRing(e.GetPosition(ui));
            };
            PreviewMouseMove += delegate(object s, MouseEventArgs e) { UpdateCursorRing(e.GetPosition(ui)); };
            MouseLeave += delegate { cursorRing.Visibility = Visibility.Collapsed; };
            KeyDown += OnKeyDown;

            SourceInitialized += delegate
            {
                hwnd = new WindowInteropHelper(this).Handle;
                NativeMethods.SetExStyle(hwnd, NativeMethods.GetExStyle(hwnd) | NativeMethods.WS_EX_TOOLWINDOW);
            };
            Closing += delegate(object s, System.ComponentModel.CancelEventArgs e)
            {
                if (!AllowClose)
                {
                    e.Cancel = true;
                    CloseOverlay();
                }
            };

            SelectTool(Tool.Pen);
            SetColor(color, false);
            SetSize(size);
            RefreshLazy();
        }

        public bool Pinned
        {
            get { return pinned; }
        }

        // ------------------------------------------------------------------ show / hide

        /// <summary>Hotkey handler: open draw mode, or close it if it is already open.</summary>
        public void Toggle()
        {
            if (!IsVisible || pinned) EnterDrawMode();
            else CloseOverlay();
        }

        public void EnterDrawMode()
        {
            bool wasHidden = !IsVisible;
            drawingHidden = false;
            Left = SystemParameters.VirtualScreenLeft;
            Top = SystemParameters.VirtualScreenTop;
            Width = SystemParameters.VirtualScreenWidth;
            Height = SystemParameters.VirtualScreenHeight;
            if (wasHidden) Show();
            SetPinned(false);
            if (wasHidden)
            {
                PlaceToolbar();
                // The capture frame starts as the whole monitor the mouse is on (or what is being recorded).
                UpdateLayout();
                if (recorder != null) SetRegion(ScreenRectToLocal(recorder.Area));
                else ResetRegion();
            }
            NativeMethods.MakeTopmost(hwnd);
            Activate();
            NativeMethods.SetForegroundWindow(hwnd);
            Focus();
            Keyboard.Focus(this);
        }

        /// <summary>Close draw mode: the drawing goes to the history and the next session starts with a clean sheet.</summary>
        public void CloseOverlay()
        {
            CancelGesture();
            CommitText();
            SaveToHistory();
            ink.Children.Clear();
            undo.Clear();
            redo.Clear();
            loadedEntry = null;
            Touch();
            picker.Visibility = Visibility.Collapsed;
            historyPanel.Visibility = Visibility.Collapsed;
            toast.Visibility = Visibility.Collapsed;
            if (pinned) SetPinned(false);
            drawingHidden = false;
            Hide();
        }

        /// <summary>Called on exit: keeps the current drawing in the history.</summary>
        public void SaveSession()
        {
            if (IsVisible || drawingHidden) CloseOverlay();
        }

        bool drawingHidden;

        /// <summary>The pinned drawing is hidden (kept in memory, comes back with the hide hotkey).</summary>
        public bool DrawingHidden
        {
            get { return drawingHidden; }
        }

        /// <summary>There is a drawing that the hide hotkey can hide or bring back.</summary>
        public bool CanHide
        {
            get { return drawingHidden || (IsVisible && (ink.Children.Count > 0 || textEditor != null)); }
        }

        /// <summary>
        /// Hide hotkey: hides the drawing without erasing it (pinning it first if draw mode is open), or brings
        /// a hidden drawing back, pinned, without opening draw mode. False when there is nothing to hide.
        /// </summary>
        public bool ToggleHidden()
        {
            if (drawingHidden)
            {
                drawingHidden = false;
                bool act = ShowActivated;
                ShowActivated = false; // a pinned drawing must not take the focus from the window being worked in
                Show();
                ShowActivated = act;
                SetPinned(true);
                NativeMethods.MakeTopmost(hwnd);
                ShowToast("Рисунок снова на экране. " + settings.HideHotkeyText + " — скрыть, " + settings.HotkeyText + " — рисовать дальше");
                return true;
            }
            if (!IsVisible) return false;
            CancelGesture();
            CommitText();
            if (ink.Children.Count == 0) return false;
            if (!pinned) SetPinned(true);
            historyPanel.Visibility = Visibility.Collapsed;
            toast.Visibility = Visibility.Collapsed;
            drawingHidden = true;
            Hide();
            return true;
        }

        /// <summary>Shows a short message over the drawing if draw mode is open.</summary>
        public void Notify(string message)
        {
            if (IsVisible) ShowToast(message);
        }

        void Touch()
        {
            inkVersion++;
        }

        /// <summary>Keep the drawing on screen but let all clicks pass through to the windows below.</summary>
        public void Pin()
        {
            CommitText();
            if (ink.Children.Count == 0)
            {
                CloseOverlay();
                return;
            }
            SetPinned(true);
            ShowToast("Рисунок закреплён — окна под ним снова кликабельны. " + settings.HideHotkeyText + " — скрыть и показать, "
                      + settings.HotkeyText + " — рисовать дальше");
        }

        void SetPinned(bool value)
        {
            pinned = value;
            toolbar.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
            if (regionLayer != null) regionLayer.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
            picker.Visibility = Visibility.Collapsed;
            cursorRing.Visibility = Visibility.Collapsed;
            HideLazyString();
            if (hwnd == IntPtr.Zero) return;
            long ex = NativeMethods.GetExStyle(hwnd);
            const long flags = NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_NOACTIVATE;
            ex = value ? (ex | flags) : (ex & ~flags);
            NativeMethods.SetExStyle(hwnd, ex);
        }

        // ------------------------------------------------------------------ toolbar

        void BuildToolbar()
        {
            var row1 = new StackPanel { Orientation = Orientation.Horizontal };
            row1.Children.Add(MakeGrip());
            AddToolButton(row1, Tool.Pen, Glyph(""), "Ручка ({0})", "pen");
            AddToolButton(row1, Tool.Marker, Glyph(""), "Маркер ({0})", "marker");
            AddToolButton(row1, Tool.Neon, NeonIcon(), "Неон ({0})", "neon");
            AddToolButton(row1, Tool.Arrow, PathIcon("M4,16 C6,14 8,11 10,9 C12,7 14,5.5 16,4 M10.5,4 L16,4 L16,9.5"), "Стрелка ({0}). Shift — прямая", "arrow");
            AddToolButton(row1, Tool.Blur, BlurIcon(), "Размытие ({0}) — скрыть текст, лица, пароли", "blur");
            AddToolButton(row1, Tool.Line, PathIcon("M4,16 L16,4"), "Линия ({0}). Shift — шаг 45°", "line");
            AddToolButton(row1, Tool.Rect, PathIcon("M3.5,5.5 L16.5,5.5 L16.5,14.5 L3.5,14.5 Z"), "Прямоугольник ({0}). Shift — квадрат", "rect");
            AddToolButton(row1, Tool.Ellipse, PathIcon("M2.5,10 A7.5,6 0 1 0 17.5,10 A7.5,6 0 1 0 2.5,10 Z"), "Эллипс ({0}). Shift — круг", "ellipse");
            AddToolButton(row1, Tool.Text, Glyph(""), "Текст ({0}). Enter — готово, Shift+Enter — новая строка.\nЩёлкните по готовому тексту, чтобы изменить его", "text");
            AddToolButton(row1, Tool.Eraser, Glyph(""), "Ластик ({0}) — стирает там, где проходит", "eraser");
            row1.Children.Add(Separator());
            row1.Children.Add(KeyTip(MakeButton(Glyph(""), "", Undo), "Отменить ({0})", "undo"));
            row1.Children.Add(KeyTip(MakeButton(Glyph(""), "", Redo), "Повторить ({0})", "redo"));
            row1.Children.Add(KeyTip(MakeButton(Glyph(""), "", ClearAll), "Стереть всё ({0})", "clear"));
            row1.Children.Add(KeyTip(MakeButton(Glyph(""), "", ToggleHistory), "История рисунков ({0}) — вернуть прошлый рисунок", "history"));
            row1.Children.Add(Separator());
            recordButton = MakeButton(RecordIcon(false), "Записать экран в MP4 (" + settings.RecordHotkeyText + ")", delegate
            {
                if (RecordRequested != null) RecordRequested();
            });
            row1.Children.Add(recordButton);
            row1.Children.Add(KeyTip(MakeButton(Glyph(""), "", Pin), "Закрепить рисунок ({0}) — окна под ним снова кликабельны", "pin"));
            row1.Children.Add(KeyTip(MakeButton(Glyph(""), "", delegate { ToggleHidden(); }),
                "Скрыть рисунок ({0}) — он не стирается, то же сочетание вернёт его на экран", "hide"));
            selectButton = MakeButton(PathIcon("M6,2.5 L6,14 L17.5,14 M2.5,6 L14,6 L14,17.5"), "", StartRegionSelect);
            row1.Children.Add(KeyTip(selectButton,
                "Выделить область ({0}) — обведите мышью часть экрана для снимка и записи.\nЩелчок без обводки — весь экран, Esc — отмена", "select"));
            row1.Children.Add(KeyTip(MakeButton(Glyph(""), "", delegate { Capture(false, ShiftDown()); }),
                "Копировать снимок области в рамке ({0}). Shift — все мониторы", "copy"));
            row1.Children.Add(KeyTip(MakeButton(Glyph(""), "", delegate { Capture(true, ShiftDown()); }),
                "Сохранить снимок области в рамке в PNG ({0}). Shift — все мониторы", "save"));
            row1.Children.Add(KeyTip(MakeButton(Glyph(""), "", CloseOverlay), "Закрыть ({0}) — рисунок уйдёт в историю", "close"));

            var row2 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(22, 4, 0, 2) };
            for (int i = 0; i < Palette.Length; i++)
            {
                Color c = Palette[i];
                var sw = MakeSwatch(new SolidColorBrush(c), string.Format("Цвет ({0})", (i + 1) % 10));
                sw.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
                {
                    e.Handled = true;
                    SetColor(c, false);
                };
                swatches.Add(sw);
                row2.Children.Add(sw);
            }
            var rainbow = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
            for (int i = 0; i <= 6; i++) rainbow.GradientStops.Add(new GradientStop(ColorPicker.HsvToRgb(i * 60, 1, 1), i / 6.0));
            customSwatch = MakeSwatch(rainbow, "Свой цвет");
            customDot = new Ellipse { Width = 10, Height = 10, Stroke = Brushes.White, StrokeThickness = 1.5, Visibility = Visibility.Collapsed };
            customSwatch.Child = customDot;
            customSwatch.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                e.Handled = true;
                TogglePicker();
            };
            row2.Children.Add(customSwatch);
            row2.Children.Add(Separator());

            sizeSlider = new Slider
            {
                Minimum = 1, Maximum = 60, Width = 150, VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Толщина ([ и ], колесо мыши). Тяните из любой точки", Focusable = false
            };
            SliderDrag.Attach(sizeSlider);
            sizeSlider.ValueChanged += delegate
            {
                if (!updatingSlider) SetSize(sizeSlider.Value);
            };
            row2.Children.Add(sizeSlider);
            var previewBox = new Grid { Width = 32, Height = 32, Margin = new Thickness(6, 0, 0, 0) };
            sizePreview = new Ellipse { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            previewBox.Children.Add(sizePreview);
            row2.Children.Add(previewBox);
            row2.Children.Add(Separator());
            lazyButton = MakeButton(LazyIcon(), "", delegate { SetLazy(!settings.LazyMouse, settings.LazyStrength); });
            lazyButton.Width = lazyButton.Height = 32;
            lazyButton.VerticalAlignment = VerticalAlignment.Center;
            row2.Children.Add(lazyButton);
            lazySlider = new Slider
            {
                Minimum = 1, Maximum = 100, Width = 90, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 6, 0),
                Focusable = false
            };
            SliderDrag.Attach(lazySlider);
            lazySlider.ValueChanged += delegate
            {
                if (!updatingLazy) SetLazy(true, (int)Math.Round(lazySlider.Value));
            };
            row2.Children.Add(lazySlider);

            var stack = new StackPanel();
            stack.Children.Add(row1);
            stack.Children.Add(row2);

            toolbar = new Border
            {
                Background = PanelBrush,
                CornerRadius = new CornerRadius(16),
                Padding = new Thickness(6),
                Child = stack,
                Cursor = Cursors.Arrow,
                Effect = new DropShadowEffect { ShadowDepth = 0, BlurRadius = 18, Opacity = 0.45 }
            };
            Canvas.SetLeft(toolbar, 0);
            Canvas.SetTop(toolbar, 0);
            toolbar.MouseLeftButtonDown += ToolbarDragStart;
            toolbar.MouseMove += ToolbarDragMove;
            toolbar.MouseLeftButtonUp += ToolbarDragEnd;
            ui.Children.Add(toolbar);
        }

        UIElement MakeGrip()
        {
            var grid = new UniformGrid { Rows = 3, Columns = 2, Width = 12, Height = 20, Margin = new Thickness(4, 0, 6, 0), IsHitTestVisible = false };
            for (int i = 0; i < 6; i++)
                grid.Children.Add(new Ellipse { Width = 3.5, Height = 3.5, Fill = SwatchIdleBorder });
            var host = new Border { Background = Brushes.Transparent, Child = grid, Cursor = Cursors.SizeAll, ToolTip = "Перетащить панель" };
            return host;
        }

        void AddToolButton(Panel row, Tool t, UIElement icon, string tipFormat, string keyId)
        {
            var b = MakeButton(icon, "", delegate { SelectTool(t); });
            toolButtons[t] = b;
            row.Children.Add(KeyTip(b, tipFormat, keyId));
        }

        // Tooltips that name a shortcut ({0}); rewritten when shortcuts change in the settings.
        readonly List<KeyValuePair<FrameworkElement, string[]>> keyTips = new List<KeyValuePair<FrameworkElement, string[]>>();

        FrameworkElement KeyTip(FrameworkElement el, string format, string keyId)
        {
            keyTips.Add(new KeyValuePair<FrameworkElement, string[]>(el, new[] { format, keyId }));
            el.ToolTip = string.Format(format, settings.KeyLabel(keyId));
            return el;
        }

        /// <summary>Shortcuts were changed in the settings: update the tooltips that show them.</summary>
        public void RefreshKeys()
        {
            foreach (var kv in keyTips) kv.Key.ToolTip = string.Format(kv.Value[0], settings.KeyLabel(kv.Value[1]));
            RefreshLazy();
            UpdateRegion();
        }

        Border MakeButton(UIElement icon, string tip, Action onClick)
        {
            var b = new Border
            {
                Width = 38, Height = 38, CornerRadius = new CornerRadius(10), Background = Brushes.Transparent,
                Child = icon, ToolTip = tip, Margin = new Thickness(1), Cursor = Cursors.Hand
            };
            b.MouseEnter += delegate { if (!IsSelected(b)) b.Background = HoverBrush; };
            b.MouseLeave += delegate { if (!IsSelected(b)) b.Background = Brushes.Transparent; };
            b.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e) { e.Handled = true; };
            b.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                e.Handled = true;
                onClick();
            };
            return b;
        }

        static bool IsSelected(Border b)
        {
            return "sel".Equals(b.Tag);
        }

        static void SetSelected(Border b, bool sel)
        {
            b.Tag = sel ? "sel" : null;
            b.Background = sel ? SelectedBrush : Brushes.Transparent;
        }

        Border MakeSwatch(Brush fill, string tip)
        {
            var sw = new Border
            {
                Width = 26, Height = 26, CornerRadius = new CornerRadius(13), Background = fill, BorderBrush = SwatchIdleBorder,
                BorderThickness = new Thickness(1.5), Margin = new Thickness(3, 0, 3, 0), Cursor = Cursors.Hand, ToolTip = tip
            };
            sw.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e) { e.Handled = true; };
            return sw;
        }

        static UIElement Separator()
        {
            return new Border { Width = 1, Margin = new Thickness(6, 7, 6, 7), Background = SeparatorBrush };
        }

        static UIElement Glyph(string ch)
        {
            return new TextBlock
            {
                Text = ch, FontFamily = new FontFamily(IconFont), FontSize = 17, Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
        }

        static Path PathIcon(string data)
        {
            return new Path
            {
                Data = Geometry.Parse(data), Stroke = Brushes.White, StrokeThickness = 1.8, Width = 20, Height = 20,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
        }

        static UIElement NeonIcon()
        {
            var p = PathIcon("M3,13 C6,4 9,4 10,10 C11,16 14,16 17,7");
            p.Stroke = Frozen(Color.FromRgb(0xC8, 0xFF, 0xFF));
            p.Effect = new DropShadowEffect { ShadowDepth = 0, BlurRadius = 8, Color = Color.FromRgb(0x30, 0xD5, 0xE8), Opacity = 1 };
            return p;
        }

        static UIElement LazyIcon()
        {
            // A brush (ring) pulled along by the cursor (dot) on a string.
            var g = new Grid { Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            g.Children.Add(PathIcon("M5,15 L10.9,9.1 M17.5,6.5 A3.5,3.5 0 1 1 10.5,6.5 A3.5,3.5 0 1 1 17.5,6.5"));
            g.Children.Add(new Ellipse { Width = 5, Height = 5, Fill = Brushes.White, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(2.5, 12.5, 0, 0) });
            return g;
        }

        /// <summary>Turns lazy mouse on/off and sets its strength (1…100); saved to the settings file.</summary>
        void SetLazy(bool on, int strength)
        {
            settings.LazyMouse = on;
            settings.LazyStrength = Math.Max(1, Math.Min(100, strength));
            try { if (!ignoreShift) settings.Save(); }
            catch { }
            RefreshLazy();
        }

        /// <summary>Toolbar look after the lazy-mouse settings changed (here or in the settings window).</summary>
        public void RefreshLazy()
        {
            if (lazyButton == null) return;
            SetSelected(lazyButton, settings.LazyMouse);
            updatingLazy = true;
            lazySlider.Value = settings.LazyStrength;
            updatingLazy = false;
            lazySlider.Opacity = settings.LazyMouse ? 1 : 0.45;
            string state = settings.LazyMouse ? "включена, сглаживание " + settings.LazyStrength : "выключена";
            lazyButton.ToolTip = "Плавная линия (" + settings.KeyLabel("lazy") + ") — " + state + ".\nКисть тянется за курсором на нитке и сглаживает дрожание руки";
            lazySlider.ToolTip = "Сила сглаживания: " + settings.LazyStrength + " (длина нитки). Сдвиньте, чтобы включить";
        }

        /// <summary>How far the brush may trail the cursor, in DIPs; 0 when lazy mouse is off or does not apply to the tool.</summary>
        double LazyRadius()
        {
            if (!settings.LazyMouse) return 0;
            switch (tool)
            {
                case Tool.Line:
                case Tool.Rect:
                case Tool.Ellipse:
                case Tool.Text:
                    return 0;
                default:
                    return settings.LazyStrength;
            }
        }

        /// <summary>Moves the brush toward the cursor until it is no further than LazyRadius away.</summary>
        Point LazyFollow(Point cursor)
        {
            double r = LazyRadius();
            Vector d = cursor - brushPt;
            double len = d.Length;
            if (r <= 0) brushPt = cursor;
            else if (len > r) brushPt += d * ((len - r) / len);
            return brushPt;
        }

        static UIElement RecordIcon(bool recording)
        {
            var red = Frozen(Color.FromRgb(0xFF, 0x45, 0x3A));
            var g = new Grid { Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            g.Children.Add(new Ellipse { Width = 18, Height = 18, Stroke = Brushes.White, StrokeThickness = 1.6 });
            if (recording) g.Children.Add(new Rectangle { Width = 8, Height = 8, RadiusX = 1.5, RadiusY = 1.5, Fill = red });
            else g.Children.Add(new Ellipse { Width = 10, Height = 10, Fill = red });
            return g;
        }

        /// <summary>Record button look: red dot when idle, red square (stop) while recording.</summary>
        public void SetRecordingState(bool recording)
        {
            recordButton.Child = RecordIcon(recording);
            recordButton.ToolTip = recording
                ? "Остановить запись и сохранить MP4 (" + settings.RecordHotkeyText + ")"
                : "Записать экран в MP4 (" + settings.RecordHotkeyText + ")";
        }

        void PlaceToolbar()
        {
            UpdateLayout();
            Rect area = ScreenRectToLocal(Forms.Screen.FromPoint(Forms.Cursor.Position).WorkingArea);
            double w = toolbar.ActualWidth, h = toolbar.ActualHeight;
            Canvas.SetLeft(toolbar, Math.Round(area.Left + (area.Width - w) / 2));
            Canvas.SetTop(toolbar, Math.Round(area.Bottom - h - 28));
        }

        void ToolbarDragStart(object sender, MouseButtonEventArgs e)
        {
            if (e.Handled) return;
            draggingToolbar = true;
            dragOffset = e.GetPosition(toolbar);
            picker.Visibility = Visibility.Collapsed;
            toolbar.CaptureMouse();
            e.Handled = true;
        }

        void ToolbarDragMove(object sender, MouseEventArgs e)
        {
            if (!draggingToolbar) return;
            Point p = e.GetPosition(ui);
            Canvas.SetLeft(toolbar, p.X - dragOffset.X);
            Canvas.SetTop(toolbar, p.Y - dragOffset.Y);
        }

        void ToolbarDragEnd(object sender, MouseButtonEventArgs e)
        {
            if (!draggingToolbar) return;
            draggingToolbar = false;
            toolbar.ReleaseMouseCapture();
        }

        // ------------------------------------------------------------------ color / size / tool

        void BuildColorPicker()
        {
            picker = new ColorPicker { Visibility = Visibility.Collapsed };
            picker.ColorChanged += delegate(Color c) { SetColor(c, true); };
            ui.Children.Add(picker);
        }

        void TogglePicker()
        {
            if (picker.Visibility == Visibility.Visible)
            {
                picker.Visibility = Visibility.Collapsed;
                return;
            }
            picker.SetColor(color);
            picker.Visibility = Visibility.Visible;
            UpdateLayout();
            Point at = customSwatch.TranslatePoint(new Point(0, 0), ui);
            double w = picker.ActualWidth, h = picker.ActualHeight;
            double left = Math.Max(0, Math.Min(ActualWidth - w, at.X + customSwatch.ActualWidth / 2 - w / 2));
            double top = GetTop(toolbar) - h - 10;
            if (top < 0) top = GetTop(toolbar) + toolbar.ActualHeight + 10;
            Canvas.SetLeft(picker, left);
            Canvas.SetTop(picker, top);
        }

        void SelectTool(Tool t)
        {
            CommitText();
            CancelRegionSelect();
            tool = t;
            foreach (var kv in toolButtons) SetSelected(kv.Value, kv.Key == t);
            ink.Cursor = t == Tool.Text ? Cursors.IBeam : Cursors.None;
        }

        void SetColor(Color c, bool custom)
        {
            color = c;
            bool matched = false;
            for (int i = 0; i < swatches.Count; i++)
            {
                bool sel = !custom && Palette[i] == c;
                matched |= sel;
                swatches[i].BorderBrush = sel ? Brushes.White : SwatchIdleBorder;
                swatches[i].BorderThickness = new Thickness(sel ? 3 : 1.5);
            }
            if (customSwatch != null)
            {
                customSwatch.BorderBrush = matched ? SwatchIdleBorder : Brushes.White;
                customSwatch.BorderThickness = new Thickness(matched ? 1.5 : 3);
                customDot.Fill = new SolidColorBrush(c);
                customDot.Visibility = matched ? Visibility.Collapsed : Visibility.Visible;
            }
            if (sizePreview != null) sizePreview.Fill = new SolidColorBrush(c);
            if (textEditor != null)
            {
                textEditor.Foreground = new SolidColorBrush(c);
                textEditor.CaretBrush = new SolidColorBrush(c);
            }
            if (!custom && picker != null) picker.SetColor(c);
        }

        void SetSize(double v)
        {
            size = Math.Round(Math.Max(1, Math.Min(60, v)));
            updatingSlider = true;
            sizeSlider.Value = size;
            updatingSlider = false;
            double d = Math.Min(30, Math.Max(3, size));
            sizePreview.Width = d;
            sizePreview.Height = d;
            if (textEditor != null) textEditor.FontSize = TextFontSize(); // resizes the text being typed or edited
        }

        double BrushDiameter()
        {
            switch (tool)
            {
                case Tool.Marker: return size * 2.5;
                case Tool.Blur: return BlurThickness();
                case Tool.Eraser: return size * 2 + 14;
                default: return size;
            }
        }

        void UpdateCursorRing(Point p)
        {
            bool show = !pinned && !capturing && !selectingRegion && tool != Tool.Text && ink.IsMouseOver && !draggingToolbar && regionDrag == 0
                        && (textEditor == null || !textEditor.IsMouseOver);
            if (!show)
            {
                cursorRing.Visibility = Visibility.Collapsed;
                HideLazyString();
                return;
            }
            double d = Math.Max(6, BrushDiameter());
            bool lazy = drawing && LazyRadius() > 0;
            Point at = lazy ? brushPt : p;
            cursorRing.Width = d;
            cursorRing.Height = d;
            Canvas.SetLeft(cursorRing, at.X - d / 2);
            Canvas.SetTop(cursorRing, at.Y - d / 2);
            cursorRing.Visibility = Visibility.Visible;
            if (lazy)
            {
                // The string from the edge of the ring (the brush) to the cursor.
                Vector v = p - at;
                double len = v.Length;
                Point from = len > d / 2 ? at + v * (d / 2 / len) : p;
                lazyString.X1 = from.X;
                lazyString.Y1 = from.Y;
                lazyString.X2 = p.X;
                lazyString.Y2 = p.Y;
                lazyString.Visibility = len > d / 2 ? Visibility.Visible : Visibility.Collapsed;
                Canvas.SetLeft(lazyDot, p.X - 3);
                Canvas.SetTop(lazyDot, p.Y - 3);
                lazyDot.Visibility = Visibility.Visible;
            }
            else HideLazyString();
        }

        void HideLazyString()
        {
            lazyString.Visibility = Visibility.Collapsed;
            lazyDot.Visibility = Visibility.Collapsed;
        }

        // ------------------------------------------------------------------ mouse → gestures

        void InkDown(object sender, MouseButtonEventArgs e)
        {
            if (pinned) return;
            e.Handled = true;
            picker.Visibility = Visibility.Collapsed;
            historyPanel.Visibility = Visibility.Collapsed;
            Point p = e.GetPosition(ink);
            if (selectingRegion)
            {
                regionSelStart = ClampToLayer(p);
                regionSelecting = true;
                SetRegion(new Rect(regionSelStart, regionSelStart));
                ink.CaptureMouse();
                return;
            }
            if (textEditor != null)
            {
                CommitText();
                return;
            }
            if (tool == Tool.Text)
            {
                StartText(p, TextAt(p));
                return;
            }
            if (e.ClickCount == 2 && tool != Tool.Eraser)
            {
                TextBlock hit = TextAt(p);
                if (hit != null)
                {
                    // Double click on text with any brush: edit it (and drop the dot the first click left).
                    if (lastDotStep != null && undo.Count > 0 && undo[undo.Count - 1] == lastDotStep)
                    {
                        undo.RemoveAt(undo.Count - 1);
                        foreach (UIElement el in lastDotStep.Added) ink.Children.Remove(el);
                    }
                    lastDotStep = null;
                    StartText(p, hit);
                    return;
                }
            }
            BeginGesture(p);
            ink.CaptureMouse();
        }

        /// <summary>The finished text under the point, if any.</summary>
        TextBlock TextAt(Point p)
        {
            TextBlock found = null;
            VisualTreeHelper.HitTest(ink, null, delegate(HitTestResult res)
            {
                var tb = TopLevel(res.VisualHit) as TextBlock;
                if (tb != null && tb.Tag is InkItem && tb.Visibility == Visibility.Visible)
                {
                    found = tb;
                    return HitTestResultBehavior.Stop;
                }
                return HitTestResultBehavior.Continue;
            }, new PointHitTestParameters(p));
            return found;
        }

        void InkMove(object sender, MouseEventArgs e)
        {
            if (regionSelecting)
            {
                SetRegion(new Rect(regionSelStart, ClampToLayer(e.GetPosition(ink))));
                return;
            }
            if (!drawing || ignoreShift) return;
            Point c = e.GetPosition(ink);
            Point before = brushPt;
            Point q = LazyFollow(c);
            if (q != before || LazyRadius() <= 0) MoveGesture(q);
            UpdateCursorRing(c);
        }

        void InkUp(object sender, MouseButtonEventArgs e)
        {
            if (regionSelecting)
            {
                SetRegion(new Rect(regionSelStart, ClampToLayer(e.GetPosition(ink))));
                ink.ReleaseMouseCapture(); // LostMouseCapture finishes the selection
                if (regionSelecting) FinishRegionSelect();
                return;
            }
            if (!drawing || ignoreShift) return;
            Point c = e.GetPosition(ink);
            Point before = brushPt;
            Point q = LazyFollow(c); // with lazy mouse the stroke ends where the brush is, not at the cursor
            if (q != before || LazyRadius() <= 0) MoveGesture(q);
            EndGesture();
            ink.ReleaseMouseCapture();
            UpdateCursorRing(c);
        }

        void BeginGesture(Point p)
        {
            drawing = true;
            startPt = lastPt = shapeEnd = brushPt = p;
            gestureSize = size;
            Touch();
            switch (tool)
            {
                case Tool.Eraser:
                    BeginErase(p);
                    break;
                case Tool.Line:
                case Tool.Rect:
                case Tool.Ellipse:
                    shapePath = StrokePath(null, NewBrush(color), size);
                    current = shapePath;
                    ink.Children.Add(current);
                    break;
                default:
                    StartStroke(p);
                    break;
            }
        }

        void MoveGesture(Point p)
        {
            switch (tool)
            {
                case Tool.Eraser:
                    EraseAlong(p);
                    break;
                case Tool.Line:
                case Tool.Rect:
                case Tool.Ellipse:
                    UpdateShape(p);
                    break;
                default:
                    ExtendStroke(p);
                    break;
            }
        }

        void EndGesture()
        {
            if (!drawing) return;
            drawing = false;
            Touch();
            var step = new UndoStep();
            bool dot = false;
            switch (tool)
            {
                case Tool.Eraser:
                    step = EndErase();
                    break;
                case Tool.Line:
                case Tool.Rect:
                case Tool.Ellipse:
                    if (shapePath.Data == null) ink.Children.Remove(shapePath);
                    else
                    {
                        shapePath.Tag = new InkItem { Tool = tool, Color = color, Size = gestureSize, Points = { startPt, shapeEnd } };
                        step.Added.Add(shapePath);
                    }
                    shapePath = null;
                    break;
                default:
                    if (raw.Count > 1)
                    {
                        seg.Points.Add(lastPt);
                        seg.Points.Add(lastPt);
                    }
                    if (tool == Tool.Arrow) UpdateArrowHead(lastPt);
                    ((FrameworkElement)current).Tag = new InkItem { Tool = tool, Color = color, Size = gestureSize, Points = new List<Point>(raw) };
                    step.Added.Add(current);
                    dot = raw.Count == 1;
                    seg = null;
                    arrowHead = null;
                    break;
            }
            current = null;
            if (step != null && !step.IsEmpty)
            {
                PushUndo(step);
                lastDotStep = dot ? step : null;
            }
        }

        void CancelGesture()
        {
            if (!drawing) return;
            EndGesture();
            if (ink.IsMouseCaptured) ink.ReleaseMouseCapture();
        }

        // ------------------------------------------------------------------ freehand strokes

        void StartStroke(Point p)
        {
            raw = new List<Point> { p };
            var fig = new PathFigure { StartPoint = p, IsClosed = false, IsFilled = false };
            seg = new PolyQuadraticBezierSegment { IsStroked = true, IsSmoothJoin = true };
            // Tiny first segment so a single click leaves a dot.
            seg.Points.Add(p);
            seg.Points.Add(new Point(p.X + 0.01, p.Y));
            fig.Segments.Add(seg);
            var geo = new PathGeometry();
            geo.Figures.Add(fig);
            current = MakeStroke(tool, geo, color, size, tool == Tool.Blur ? BlurBrush() : null, out arrowHead);
            ink.Children.Add(current);
        }

        /// <summary>
        /// The visual for a brush stroke; shared by live drawing, restoring a drawing from the history and the
        /// recording renderer (which runs on its own thread, hence static). blurBrush: the snapshot a blur stroke paints with.
        /// </summary>
        internal static UIElement MakeStroke(Tool t, Geometry geo, Color c, double sz, Brush blurBrush, out Path head)
        {
            head = null;
            Brush brush = NewBrush(c);
            switch (t)
            {
                case Tool.Marker:
                {
                    var m = StrokePath(geo, brush, sz * 2.5);
                    m.Opacity = 0.45; // whole-element opacity: overlapping parts of one stroke don't darken
                    return m;
                }
                case Tool.Neon:
                {
                    var group = new Canvas();
                    var glow = StrokePath(geo, brush, sz * 1.6);
                    glow.Effect = new BlurEffect { Radius = Math.Max(8, sz * 2.2), KernelType = KernelType.Gaussian };
                    var glow2 = StrokePath(geo, brush, sz);
                    glow2.Effect = new BlurEffect { Radius = Math.Max(3, sz * 0.7) };
                    var core = StrokePath(geo, NewBrush(Lerp(c, Colors.White, 0.7)), Math.Max(1.5, sz * 0.45));
                    group.Children.Add(glow);
                    group.Children.Add(glow2);
                    group.Children.Add(core);
                    return group;
                }
                case Tool.Blur:
                {
                    double th = BlurThickness(sz);
                    var b = StrokePath(geo, blurBrush ?? brush, th);
                    // Soft edge + smooths the upscaled low-res snapshot.
                    b.Effect = new BlurEffect { Radius = Math.Max(6, th * 0.15), KernelType = KernelType.Gaussian };
                    return b;
                }
                case Tool.Arrow:
                {
                    var group = new Canvas();
                    group.Children.Add(StrokePath(geo, brush, sz));
                    head = StrokePath(null, brush, sz);
                    group.Children.Add(head);
                    return group;
                }
                default:
                    return StrokePath(geo, brush, sz);
            }
        }

        /// <summary>Same smoothing as live drawing: quadratic curves through the midpoints of the recorded points.</summary>
        static Geometry StrokeGeometry(List<Point> pts)
        {
            Point p0 = pts[0];
            var fig = new PathFigure { StartPoint = p0, IsClosed = false, IsFilled = false };
            var s = new PolyQuadraticBezierSegment { IsStroked = true, IsSmoothJoin = true };
            if (pts.Count == 1)
            {
                s.Points.Add(p0); // a single click: a dot
                s.Points.Add(new Point(p0.X + 0.01, p0.Y));
            }
            Point last = p0;
            for (int i = 1; i < pts.Count; i++)
            {
                s.Points.Add(last);
                s.Points.Add(new Point((last.X + pts[i].X) / 2, (last.Y + pts[i].Y) / 2));
                last = pts[i];
            }
            if (pts.Count > 1)
            {
                s.Points.Add(last);
                s.Points.Add(last);
            }
            fig.Segments.Add(s);
            var geo = new PathGeometry();
            geo.Figures.Add(fig);
            return geo;
        }

        /// <summary>Rebuilds a saved item as a canvas element (a blur stroke blurs what is on screen now).</summary>
        UIElement BuildElement(InkItem it)
        {
            return BuildItem(it, it.Tool == Tool.Blur ? BlurBrush() : null);
        }

        /// <summary>Rebuilds an item as a canvas element; usable on any thread that has a dispatcher.</summary>
        internal static UIElement BuildItem(InkItem it, Brush blurBrush, bool withMask = true)
        {
            UIElement el;
            Path head;
            switch (it.Tool)
            {
                case Tool.Text:
                {
                    var block = new TextBlock
                    {
                        Text = it.Text ?? "", Foreground = NewBrush(it.Color), FontSize = it.FontSize,
                        FontWeight = FontWeights.SemiBold, FontFamily = AppFonts.Ui
                    };
                    Canvas.SetLeft(block, it.Points[0].X);
                    Canvas.SetTop(block, it.Points[0].Y);
                    el = block;
                    break;
                }
                case Tool.Line:
                case Tool.Rect:
                case Tool.Ellipse:
                {
                    Point a = it.Points[0], b = it.Points[it.Points.Count - 1];
                    Geometry g = it.Tool == Tool.Line ? (Geometry)new LineGeometry(a, b)
                        : it.Tool == Tool.Rect ? (Geometry)new RectangleGeometry(new Rect(a, b), 3, 3)
                        : new EllipseGeometry(new Rect(a, b));
                    el = StrokePath(g, NewBrush(it.Color), it.Size);
                    break;
                }
                case Tool.Eraser:
                    return null;
                default:
                    el = MakeStroke(it.Tool, StrokeGeometry(it.Points), it.Color, it.Size, blurBrush, out head);
                    if (head != null) head.Data = ArrowHeadGeometry(it.Points, it.Points[it.Points.Count - 1], it.Size);
                    break;
            }
            ((FrameworkElement)el).Tag = it;
            if (withMask) el.Clip = EraseClip(it);
            return el;
        }

        void ExtendStroke(Point p)
        {
            if (tool == Tool.Arrow && ShiftDown())
            {
                // Straight arrow
                seg.Points.Clear();
                seg.Points.Add(startPt);
                seg.Points.Add(p);
                raw = new List<Point> { startPt, p };
                lastPt = p;
                UpdateArrowHead(p);
                return;
            }
            if ((p - lastPt).Length < 1.2) return;
            // The first move replaces the tiny "dot" segment: going back over it makes a cusp that the
            // stroke widener can turn into a long spike.
            if (raw.Count == 1) seg.Points.Clear();
            seg.Points.Add(lastPt);
            seg.Points.Add(new Point((lastPt.X + p.X) / 2, (lastPt.Y + p.Y) / 2));
            raw.Add(p);
            lastPt = p;
            if (tool == Tool.Arrow) UpdateArrowHead(p);
        }

        void UpdateArrowHead(Point tip)
        {
            if (arrowHead == null) return;
            arrowHead.Data = ArrowHeadGeometry(raw, tip, gestureSize);
        }

        static Geometry ArrowHeadGeometry(List<Point> pts, Point tip, double sz)
        {
            double need = Math.Max(sz * 3, 18);
            Point from = pts[0];
            for (int i = pts.Count - 1; i >= 0; i--)
            {
                if ((tip - pts[i]).Length >= need)
                {
                    from = pts[i];
                    break;
                }
            }
            Vector d = tip - from;
            if (d.Length < 2) return null;
            d.Normalize();
            double len = Math.Max(sz * 3.2, 16);
            Vector back = -d;
            Point a = tip + Rotate(back, 28) * len;
            Point b = tip + Rotate(back, -28) * len;
            var fig = new PathFigure { StartPoint = a, IsClosed = false, IsFilled = false };
            fig.Segments.Add(new LineSegment(tip, true));
            fig.Segments.Add(new LineSegment(b, true));
            var geo = new PathGeometry();
            geo.Figures.Add(fig);
            return geo;
        }

        // ------------------------------------------------------------------ shapes

        void UpdateShape(Point p)
        {
            Vector d = p - startPt;
            if (d.Length < 2) return;
            bool shift = ShiftDown();
            if (tool == Tool.Line)
            {
                if (shift)
                {
                    double ang = Math.Round(Math.Atan2(d.Y, d.X) / (Math.PI / 4)) * (Math.PI / 4);
                    d = new Vector(Math.Cos(ang), Math.Sin(ang)) * d.Length;
                }
                shapeEnd = startPt + d;
                shapePath.Data = new LineGeometry(startPt, shapeEnd);
                return;
            }
            if (shift)
            {
                double m = Math.Max(Math.Abs(d.X), Math.Abs(d.Y));
                d = new Vector(Math.Sign(d.X) * m, Math.Sign(d.Y) * m);
            }
            shapeEnd = startPt + d;
            var r = new Rect(startPt, startPt + d);
            if (tool == Tool.Rect) shapePath.Data = new RectangleGeometry(r, 3, 3);
            else shapePath.Data = new EllipseGeometry(r);
        }

        // ------------------------------------------------------------------ eraser
        // The eraser works like a real one: what it passes over is cut out of each item with a mask (the item's Clip),
        // so the cut edge follows the eraser's own round outline instead of ending the stroke with a round cap.
        // The erased area is kept with the item (InkItem.Erased), so history brings back exactly what was left.
        // A touched item is replaced by a copy (the old element stays in the undo snapshot untouched).

        List<UIElement> eraseBefore;
        Dictionary<UIElement, ErasePoly> erasePolys;
        HashSet<UIElement> erasedNow;
        EraseMark gestureMark;

        sealed class ErasePoly
        {
            public List<Point> Points;
            public Rect Bounds;
        }

        void BeginErase(Point p)
        {
            eraseBefore = ChildrenOf(ink);
            erasePolys = new Dictionary<UIElement, ErasePoly>();
            erasedNow = new HashSet<UIElement>();
            gestureMark = new EraseMark { R = BrushDiameter() / 2 };
            UpdateLayout(); // text bounds
            EraseSegment(p, p);
        }

        void EraseAlong(Point p)
        {
            if ((p - lastPt).Length < 0.5) return;
            EraseSegment(lastPt, p);
            lastPt = p;
        }

        /// <returns>The undo step, or null if nothing was erased.</returns>
        UndoStep EndErase()
        {
            // Items with nothing visible left are removed altogether.
            foreach (UIElement ne in erasedNow)
                if (ink.Children.Contains(ne) && FullyErased((FrameworkElement)ne)) ink.Children.Remove(ne);
            List<UIElement> after = ChildrenOf(ink);
            bool same = after.Count == eraseBefore.Count;
            for (int i = 0; same && i < after.Count; i++) same = after[i] == eraseBefore[i];
            UndoStep step = same ? null : new UndoStep { Before = eraseBefore, After = after };
            eraseBefore = null;
            erasePolys = null;
            erasedNow = null;
            gestureMark = null;
            return step;
        }

        void EraseSegment(Point a, Point b)
        {
            double r = gestureMark.R;
            List<Point> mark = gestureMark.Points;
            if (mark.Count == 0 || mark[mark.Count - 1] != b) mark.Add(b);
            Geometry sweep = null;
            for (int i = ink.Children.Count - 1; i >= 0; i--)
            {
                var el = ink.Children[i] as FrameworkElement;
                if (el == null || el == textEditor) continue;
                var it = el.Tag as InkItem;
                if (it == null || it.Points.Count == 0) continue;
                if (!Touches(el, it, a, b, r)) continue;
                if (erasedNow.Contains(el))
                {
                    if (sweep == null) sweep = SweepGeometry(new List<Point> { a, b }, r);
                    el.Clip = CutOut(el.Clip, sweep, ItemOrigin(it));
                    continue;
                }
                // First touch in this gesture: a copy that carries the eraser path (its mask is built from it).
                Brush blur = it.Tool == Tool.Blur && el is Path ? ((Path)el).Stroke : null;
                var ne = BuildItem(it.CloneWith(gestureMark), blur) as FrameworkElement;
                if (ne == null) continue;
                ErasePoly poly;
                if (erasePolys.TryGetValue(el, out poly)) erasePolys[ne] = poly;
                ink.Children.RemoveAt(i);
                ink.Children.Insert(i, ne);
                erasedNow.Add(ne);
            }
        }

        bool Touches(FrameworkElement el, InkItem it, Point a, Point b, double r)
        {
            if (it.Tool == Tool.Text)
            {
                Rect box = TextBounds(el, it);
                box.Inflate(r, r);
                if (!box.IntersectsWith(new Rect(a, b))) return false;
                box.Inflate(-r, -r);
                Vector d = b - a;
                int n = Math.Max(1, (int)Math.Ceiling(d.Length / 2));
                for (int k = 0; k <= n; k++)
                {
                    Point c = a + d * (k / (double)n);
                    double nx = Math.Max(box.Left, Math.Min(c.X, box.Right)), ny = Math.Max(box.Top, Math.Min(c.Y, box.Bottom));
                    if ((c - new Point(nx, ny)).Length <= r) return true;
                }
                return false;
            }
            ErasePoly poly = PolyOf(el, it);
            if (poly.Points.Count == 0) return false;
            double reach = r + VisibleHalfWidth(it);
            Rect near = poly.Bounds;
            near.Inflate(reach, reach);
            if (!near.IntersectsWith(new Rect(a, b))) return false;
            double r2 = reach * reach;
            foreach (Point p in poly.Points)
                if (DistanceSquared(p, a, b) <= r2) return true;
            return false;
        }

        static double DistanceSquared(Point p, Point a, Point b)
        {
            Vector ab = b - a, ap = p - a;
            double len2 = ab.LengthSquared;
            double t = len2 < 1e-9 ? 0 : Math.Max(0, Math.Min(1, (ap * ab) / len2));
            return (p - (a + ab * t)).LengthSquared;
        }

        static Rect TextBounds(FrameworkElement el, InkItem it)
        {
            Size s = new Size(el.ActualWidth, el.ActualHeight);
            if (s.Width <= 0)
            {
                el.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                s = el.DesiredSize;
            }
            return new Rect(it.Points[0], s);
        }

        /// <summary>Text is placed by Canvas.Left/Top, so its mask is in coordinates relative to that point.</summary>
        static Vector ItemOrigin(InkItem it)
        {
            return it.Tool == Tool.Text ? (Vector)it.Points[0] : new Vector();
        }

        const double ClipFar = 100000;

        /// <summary>The area the eraser covered along <paramref name="pts"/> (a round brush of radius r).</summary>
        static Geometry SweepGeometry(IList<Point> pts, double r)
        {
            bool dot = true;
            for (int i = 1; i < pts.Count && dot; i++) dot = (pts[i] - pts[0]).Length < 0.01;
            if (dot) return new EllipseGeometry(pts[0], r, r);
            var line = new StreamGeometry();
            using (StreamGeometryContext ctx = line.Open())
            {
                ctx.BeginFigure(pts[0], false, false);
                var rest = new List<Point>(pts.Count - 1);
                for (int i = 1; i < pts.Count; i++) rest.Add(pts[i]);
                ctx.PolyLineTo(rest, true, true);
            }
            var pen = new Pen(Brushes.Black, 2 * r) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            return line.GetWidenedPathGeometry(pen, 0.1, ToleranceType.Absolute);
        }

        /// <summary>The mask with <paramref name="sweep"/> (layer coordinates) cut out of it; null means nothing erased yet.</summary>
        static Geometry CutOut(Geometry clip, Geometry sweep, Vector origin)
        {
            if (clip == null) clip = new RectangleGeometry(new Rect(-ClipFar, -ClipFar, 2 * ClipFar, 2 * ClipFar));
            Geometry s = sweep;
            if (origin.X != 0 || origin.Y != 0)
            {
                s = sweep.Clone();
                s.Transform = new TranslateTransform(-origin.X, -origin.Y);
            }
            Geometry g = Geometry.Combine(clip, s, GeometryCombineMode.Exclude, null, 0.1, ToleranceType.Absolute);
            g.Freeze();
            return g;
        }

        /// <summary>The mask of an item with erased parts (null if none), in the element's own coordinates.</summary>
        internal static Geometry EraseClip(InkItem it)
        {
            if (it.Erased == null || it.Erased.Count == 0) return null;
            Geometry clip = null;
            Vector o = ItemOrigin(it);
            foreach (EraseMark m in it.Erased)
                if (m.Points.Count > 0) clip = CutOut(clip, SweepGeometry(m.Points, m.R), o);
            return clip;
        }

        /// <summary>Nothing of the item is left visible under its mask.</summary>
        bool FullyErased(FrameworkElement el)
        {
            var it = el.Tag as InkItem;
            Geometry clip = el.Clip;
            if (it == null || clip == null) return false;
            Geometry body;
            if (it.Tool == Tool.Text)
            {
                Rect box = TextBounds(el, it);
                box.Offset(-box.X, -box.Y);
                body = new RectangleGeometry(box);
            }
            else
            {
                ErasePoly poly = PolyOf(el, it);
                if (poly.Points.Count == 0) return false;
                body = SweepGeometry(poly.Points, Math.Max(1, CoreHalfWidth(it) * 0.8));
            }
            Geometry left = Geometry.Combine(body, clip, GeometryCombineMode.Intersect, null, 0.25, ToleranceType.Absolute);
            return left.GetArea(0.25, ToleranceType.Absolute) < 2;
        }

        /// <summary>Half the width of the solid part of a stroke.</summary>
        static double CoreHalfWidth(InkItem it)
        {
            switch (it.Tool)
            {
                case Tool.Marker: return it.Size * 2.5 / 2;
                case Tool.Neon: return it.Size * 1.6 / 2;
                case Tool.Blur: return BlurThickness(it.Size) / 2;
                default: return it.Size / 2;
            }
        }

        /// <summary>Half the width including soft glow and blur edges: how close the eraser must come to touch it.</summary>
        static double VisibleHalfWidth(InkItem it)
        {
            switch (it.Tool)
            {
                case Tool.Neon: return it.Size * 0.8 + Math.Max(8, it.Size * 2.2) * 0.6;
                case Tool.Blur:
                {
                    double th = BlurThickness(it.Size);
                    return th / 2 + Math.Max(6, th * 0.15) * 0.6;
                }
                default: return CoreHalfWidth(it);
            }
        }

        /// <summary>The item's centre line as points at most ~2 px apart (kept for the rest of the gesture).</summary>
        ErasePoly PolyOf(UIElement el, InkItem it)
        {
            ErasePoly poly;
            if (erasePolys != null && erasePolys.TryGetValue(el, out poly)) return poly;
            var pts = new List<Point>();
            Point a = it.Points[0], b = it.Points[it.Points.Count - 1];
            switch (it.Tool)
            {
                case Tool.Line:
                    pts.AddRange(Densify(new List<Point> { a, b }, false, 2));
                    break;
                case Tool.Rect:
                {
                    var r = new Rect(a, b);
                    pts.AddRange(Densify(new List<Point> { r.TopLeft, r.TopRight, r.BottomRight, r.BottomLeft }, true, 2));
                    break;
                }
                case Tool.Ellipse:
                {
                    var r = new Rect(a, b);
                    double rx = r.Width / 2, ry = r.Height / 2;
                    int n = Math.Max(24, (int)(Math.PI * (rx + ry) / 2));
                    var ring = new List<Point>(n);
                    for (int i = 0; i < n; i++)
                    {
                        double t = 2 * Math.PI * i / n;
                        ring.Add(new Point(r.Left + rx + rx * Math.Cos(t), r.Top + ry + ry * Math.Sin(t)));
                    }
                    pts.AddRange(Densify(ring, true, 2));
                    break;
                }
                default:
                {
                    if (it.Points.Count == 1)
                    {
                        pts.Add(a);
                        break;
                    }
                    // Follow the drawn curve itself (as in StrokeGeometry: quadratic curves through the midpoints),
                    // not the raw mouse points.
                    var curve = new List<Point>();
                    Point cur = a;
                    curve.Add(cur);
                    for (int i = 1; i < it.Points.Count; i++)
                    {
                        Point ctrl = it.Points[i - 1], q = it.Points[i];
                        Point end = new Point((ctrl.X + q.X) / 2, (ctrl.Y + q.Y) / 2);
                        int steps = Math.Max(1, (int)Math.Ceiling(((ctrl - cur).Length + (end - ctrl).Length) / 2));
                        for (int j = 1; j <= steps; j++)
                        {
                            double t = j / (double)steps, u = 1 - t;
                            curve.Add(new Point(u * u * cur.X + 2 * u * t * ctrl.X + t * t * end.X, u * u * cur.Y + 2 * u * t * ctrl.Y + t * t * end.Y));
                        }
                        cur = end;
                    }
                    curve.Add(b);
                    pts.AddRange(Densify(curve, false, 2));
                    if (it.Tool == Tool.Arrow)
                    {
                        // The arrowhead counts too.
                        var head = ArrowHeadGeometry(it.Points, b, it.Size) as PathGeometry;
                        if (head != null && head.Figures.Count > 0)
                        {
                            PathFigure f = head.Figures[0];
                            var hp = new List<Point> { f.StartPoint };
                            foreach (PathSegment s in f.Segments)
                                if (s is LineSegment) hp.Add(((LineSegment)s).Point);
                            pts.AddRange(Densify(hp, false, 2));
                        }
                    }
                    break;
                }
            }
            poly = new ErasePoly { Points = pts, Bounds = BoundsOf(pts) };
            if (erasePolys != null) erasePolys[el] = poly;
            return poly;
        }

        static List<Point> Densify(List<Point> pts, bool closed, double step)
        {
            var res = new List<Point>();
            int n = pts.Count;
            if (n == 0) return res;
            res.Add(pts[0]);
            int segs = closed ? n : n - 1;
            for (int i = 0; i < segs; i++)
            {
                Point p = pts[i], q = pts[(i + 1) % n];
                Vector d = q - p;
                int k = Math.Max(1, (int)Math.Ceiling(d.Length / step));
                for (int j = 1; j <= k; j++) res.Add(p + d * (j / (double)k));
            }
            return res;
        }

        static Rect BoundsOf(List<Point> pts)
        {
            Rect b = Rect.Empty;
            foreach (Point p in pts) b.Union(p);
            return b;
        }

        static List<UIElement> ChildrenOf(Canvas c)
        {
            var list = new List<UIElement>(c.Children.Count);
            foreach (UIElement el in c.Children) list.Add(el);
            return list;
        }

        void SetChildren(List<UIElement> list)
        {
            ink.Children.Clear();
            foreach (UIElement el in list) ink.Children.Add(el);
        }

        UIElement TopLevel(DependencyObject v)
        {
            while (v != null)
            {
                DependencyObject parent = VisualTreeHelper.GetParent(v);
                if (parent == ink) return v as UIElement;
                v = parent;
            }
            return null;
        }

        // ------------------------------------------------------------------ text

        double TextFontSize()
        {
            return Math.Max(14, size * 3 + 10);
        }

        /// <param name="existing">Finished text to edit, or null for new text at <paramref name="p"/>.</param>
        void StartText(Point p, TextBlock existing)
        {
            double fs = existing != null ? existing.FontSize : TextFontSize();
            if (existing != null) SetSize((fs - 10) / 3); // the size slider shows this text's size (textEditor is still null here)
            Color c = existing != null && existing.Tag is InkItem ? ((InkItem)existing.Tag).Color : color;
            textEditor = new TextBox
            {
                Foreground = new SolidColorBrush(c),
                CaretBrush = new SolidColorBrush(c),
                Background = new SolidColorBrush(Color.FromArgb(0x50, 0, 0, 0)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(2),
                FontSize = fs,
                FontWeight = FontWeights.SemiBold,
                FontFamily = AppFonts.Ui,
                AcceptsReturn = true,
                MinWidth = 60
            };
            if (existing != null)
            {
                // Put the editor exactly over the text (TextBox content offset: border 1 + padding 2 + internal margin 2).
                Canvas.SetLeft(textEditor, GetLeft(existing) - 5);
                Canvas.SetTop(textEditor, GetTop(existing) - 3);
                textEditor.Text = existing.Text;
                existing.Visibility = Visibility.Hidden;
                editingBlock = existing;
            }
            else
            {
                Canvas.SetLeft(textEditor, p.X - 6);
                Canvas.SetTop(textEditor, p.Y - fs * 0.75);
            }
            textEditor.PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Escape || (e.Key == Key.Enter && !ShiftDown()))
                {
                    e.Handled = true;
                    CommitText();
                }
                else if ((Keyboard.Modifiers & ModifierKeys.Control) != 0
                         && (e.Key == Key.OemCloseBrackets || e.Key == Key.OemPlus || e.Key == Key.Add
                             || e.Key == Key.OemOpenBrackets || e.Key == Key.OemMinus || e.Key == Key.Subtract))
                {
                    // Ctrl+] / Ctrl+= bigger, Ctrl+[ / Ctrl+- smaller (plain [ and ] are typed as text).
                    e.Handled = true;
                    bool up = e.Key == Key.OemCloseBrackets || e.Key == Key.OemPlus || e.Key == Key.Add;
                    SetSize(size + (up ? 1 : -1) * Math.Max(1, Math.Round(size * 0.1)));
                }
            };
            textEditor.TextChanged += delegate { Touch(); };
            ink.Children.Add(textEditor);
            Touch();
            var box = textEditor;
            Dispatcher.BeginInvoke(new Action(delegate
            {
                box.Focus();
                Keyboard.Focus(box);
                if (existing != null) box.CaretIndex = box.Text.Length;
            }), DispatcherPriority.Input);
        }

        void CommitText()
        {
            if (textEditor == null) return;
            TextBox box = textEditor;
            TextBlock old = editingBlock;
            textEditor = null;
            editingBlock = null;
            double x = GetLeft(box), y = GetTop(box);
            ink.Children.Remove(box);
            Keyboard.Focus(this);
            Touch();
            Color c = ((SolidColorBrush)box.Foreground).Color;
            int oldIndex = old != null ? ink.Children.IndexOf(old) : -1;
            if (old != null) old.Visibility = Visibility.Visible;
            var step = new UndoStep();
            if (string.IsNullOrWhiteSpace(box.Text))
            {
                // Editing removed all the text: delete the label.
                if (oldIndex >= 0)
                {
                    ink.Children.RemoveAt(oldIndex);
                    step.Removed.Add(new KeyValuePair<int, UIElement>(oldIndex, old));
                    PushUndo(step);
                }
                return;
            }
            if (oldIndex >= 0 && old.Text == box.Text && ((InkItem)old.Tag).Color == c && Math.Abs(old.FontSize - box.FontSize) < 0.01) return; // nothing changed
            var block = new TextBlock
            {
                Text = box.Text,
                Foreground = NewBrush(c),
                FontSize = box.FontSize,
                FontWeight = box.FontWeight,
                FontFamily = box.FontFamily
            };
            Canvas.SetLeft(block, x + 5);
            Canvas.SetTop(block, y + 3);
            block.Tag = new InkItem { Tool = Tool.Text, Color = c, Text = box.Text, FontSize = box.FontSize, Points = { new Point(x + 5, y + 3) } };
            if (oldIndex >= 0)
            {
                ink.Children.Insert(oldIndex, block);
                ink.Children.Remove(old);
                step.Removed.Add(new KeyValuePair<int, UIElement>(oldIndex, old));
            }
            else ink.Children.Add(block);
            step.Added.Add(block);
            PushUndo(step);
        }

        UndoStep lastResizeStep;

        /// <summary>
        /// Scales finished text (mouse wheel over it with the Text tool). The top-left corner stays put and erased
        /// parts scale with the text. A run of wheel ticks on the same label is one undo step.
        /// </summary>
        TextBlock ResizeText(TextBlock tb, double factor)
        {
            var it = tb.Tag as InkItem;
            int index = ink.Children.IndexOf(tb);
            if (it == null || index < 0) return tb;
            double fs = Math.Max(8, Math.Min(400, it.FontSize * factor));
            if (Math.Abs(fs - it.FontSize) < 0.01) return tb;
            double k = fs / it.FontSize;
            Point o = it.Points[0];
            var resized = new InkItem { Tool = Tool.Text, Color = it.Color, Text = it.Text, FontSize = fs, Size = it.Size, Points = { o } };
            if (it.Erased != null && it.Erased.Count > 0)
            {
                resized.Erased = new List<EraseMark>();
                foreach (EraseMark m in it.Erased)
                {
                    var mm = new EraseMark { R = m.R * k };
                    foreach (Point q in m.Points) mm.Points.Add(o + (q - o) * k);
                    resized.Erased.Add(mm);
                }
            }
            var block = (TextBlock)BuildElement(resized);
            block.Tag = resized;
            ink.Children.RemoveAt(index);
            ink.Children.Insert(index, block);
            Touch();
            if (lastResizeStep != null && undo.Count > 0 && undo[undo.Count - 1] == lastResizeStep
                && lastResizeStep.Added.Count == 1 && lastResizeStep.Added[0] == tb)
            {
                lastResizeStep.Added[0] = block; // the same label again: extend the step
            }
            else
            {
                var step = new UndoStep();
                step.Removed.Add(new KeyValuePair<int, UIElement>(index, tb));
                step.Added.Add(block);
                PushUndo(step);
                lastResizeStep = step;
            }
            SetSize((fs - 10) / 3);
            return block;
        }

        // ------------------------------------------------------------------ undo / redo

        void PushUndo(UndoStep step)
        {
            undo.Add(step);
            redo.Clear();
            lastDotStep = null;
            Touch();
        }

        void Undo()
        {
            CommitText();
            Touch();
            if (undo.Count == 0) return;
            UndoStep s = undo[undo.Count - 1];
            undo.RemoveAt(undo.Count - 1);
            if (s.Before != null)
            {
                SetChildren(s.Before);
                redo.Add(s);
                return;
            }
            foreach (UIElement el in s.Added) ink.Children.Remove(el);
            for (int i = s.Removed.Count - 1; i >= 0; i--)
            {
                var kv = s.Removed[i];
                ink.Children.Insert(Math.Min(kv.Key, ink.Children.Count), kv.Value);
            }
            redo.Add(s);
        }

        void Redo()
        {
            CommitText();
            Touch();
            if (redo.Count == 0) return;
            UndoStep s = redo[redo.Count - 1];
            redo.RemoveAt(redo.Count - 1);
            if (s.After != null)
            {
                SetChildren(s.After);
                undo.Add(s);
                return;
            }
            foreach (var kv in s.Removed) ink.Children.Remove(kv.Value);
            foreach (UIElement el in s.Added) ink.Children.Add(el);
            undo.Add(s);
        }

        void ClearAll()
        {
            CommitText();
            if (ink.Children.Count == 0) return;
            var step = new UndoStep();
            for (int i = ink.Children.Count - 1; i >= 0; i--)
            {
                UIElement el = ink.Children[i];
                ink.Children.RemoveAt(i);
                step.Removed.Add(new KeyValuePair<int, UIElement>(i, el));
            }
            PushUndo(step);
        }

        // ------------------------------------------------------------------ keyboard

        void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (pinned || textEditor != null || Keyboard.FocusedElement is TextBox) return;
            Key k = e.Key == Key.System ? e.SystemKey : e.Key;
            if (selectingRegion && k == Key.Escape)
            {
                CancelRegionSelect();
                e.Handled = true;
                return;
            }
            uint vk = (uint)KeyInterop.VirtualKeyFromKey(k);
            uint mods = 0;
            ModifierKeys m = Keyboard.Modifiers;
            if ((m & ModifierKeys.Control) != 0) mods |= NativeMethods.MOD_CONTROL;
            if ((m & ModifierKeys.Alt) != 0) mods |= NativeMethods.MOD_ALT;
            if ((m & ModifierKeys.Shift) != 0) mods |= NativeMethods.MOD_SHIFT;
            if ((m & ModifierKeys.Windows) != 0) mods |= NativeMethods.MOD_WIN;
            string action = settings.LocalAction(mods, vk);
            bool shifted = false;
            if (action == null && (mods & NativeMethods.MOD_SHIFT) != 0)
            {
                // Shift + the copy/save shortcut: all monitors; Shift + undo: redo.
                action = settings.LocalAction(mods & ~NativeMethods.MOD_SHIFT, vk);
                if (action == "undo") action = "redo";
                else if (action == "copy" || action == "save") shifted = true;
                else action = null;
            }
            if (action != null)
            {
                RunAction(action, shifted);
                e.Handled = true;
                return;
            }
            if ((mods & (NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_WIN)) != 0) return;
            bool handled = true;
            if (k == Key.OemOpenBrackets) SetSize(size - Math.Max(1, Math.Round(size * 0.1)));
            else if (k == Key.OemCloseBrackets) SetSize(size + Math.Max(1, Math.Round(size * 0.1)));
            else if (k >= Key.D0 && k <= Key.D9)
            {
                int n = k - Key.D0;
                SetColor(Palette[n == 0 ? 9 : n - 1], false);
            }
            else handled = false;
            if (handled) e.Handled = true;
        }

        /// <summary>A draw-mode shortcut (ids from Settings.Hotkeys).</summary>
        void RunAction(string action, bool shift)
        {
            switch (action)
            {
                case "pen": SelectTool(Tool.Pen); break;
                case "marker": SelectTool(Tool.Marker); break;
                case "neon": SelectTool(Tool.Neon); break;
                case "arrow": SelectTool(Tool.Arrow); break;
                case "blur": SelectTool(Tool.Blur); break;
                case "line": SelectTool(Tool.Line); break;
                case "rect": SelectTool(Tool.Rect); break;
                case "ellipse": SelectTool(Tool.Ellipse); break;
                case "text": SelectTool(Tool.Text); break;
                case "eraser": SelectTool(Tool.Eraser); break;
                case "undo": Undo(); break;
                case "redo": Redo(); break;
                case "clear": ClearAll(); break;
                case "copy": Capture(false, shift); break;
                case "save": Capture(true, shift); break;
                case "pin": Pin(); break;
                case "history": ToggleHistory(); break;
                case "region": CancelRegionSelect(); ResetRegion(); break;
                case "select": if (selectingRegion) CancelRegionSelect(); else StartRegionSelect(); break;
                case "close": CloseOverlay(); break;
                case "lazy":
                    SetLazy(!settings.LazyMouse, settings.LazyStrength);
                    ShowToast(settings.LazyMouse
                        ? "Плавная линия включена · сглаживание " + settings.LazyStrength + " (" + settings.KeyLabel("lazy") + " — выключить)"
                        : "Плавная линия выключена");
                    break;
            }
        }

        // ------------------------------------------------------------------ capture region

        // The frame that screenshots and recordings take, in layer DIPs. It opens as the whole monitor under the mouse;
        // its edges and corners resize it, the label on top moves it.
        Rect region;
        Canvas regionLayer;
        Path regionDim;
        Rectangle regionFrameDark, regionFrame;
        Border regionLabel, regionReset;
        TextBlock regionText, regionIcon;
        readonly List<FrameworkElement> regionGrips = new List<FrameworkElement>();
        int regionDrag; // edges being dragged (EdgeL | EdgeT | …), EdgeMove = the whole frame
        Point regionDragStart;
        Rect regionDragFrom;
        const int EdgeL = 1, EdgeT = 2, EdgeR = 4, EdgeB = 8, EdgeMove = 15;
        const double RegionMin = 48, RegionSnap = 10;
        static readonly Brush RecordRed = Frozen(Color.FromRgb(0xFF, 0x45, 0x3A));
        static readonly Brush FrameBrush = Frozen(Color.FromArgb(0x8C, 0xFF, 0xFF, 0xF0));

        // Free selection: the "select" key or toolbar button, then drag a rectangle anywhere on the screen.
        bool selectingRegion, regionSelecting;
        Point regionSelStart;
        Rect regionBeforeSelect;
        Border selectButton;

        void StartRegionSelect()
        {
            if (pinned) return;
            if (recorder != null)
            {
                ShowToast("Во время записи область не меняется");
                return;
            }
            CommitText();
            CancelGesture();
            picker.Visibility = Visibility.Collapsed;
            historyPanel.Visibility = Visibility.Collapsed;
            selectingRegion = true;
            regionSelecting = false;
            regionBeforeSelect = region;
            ink.Cursor = Cursors.Cross;
            cursorRing.Visibility = Visibility.Collapsed;
            HideLazyString();
            SetSelected(selectButton, true);
            ShowToast("Обведите мышью нужную часть экрана · щелчок — весь экран · Esc — отмена");
            UpdateRegion();
        }

        void FinishRegionSelect()
        {
            bool tiny = region.Width < 8 && region.Height < 8;
            EndRegionSelect();
            if (tiny) ResetRegion(); // a click without a drag: the whole monitor under the mouse
            else UpdateRegion();
        }

        void CancelRegionSelect()
        {
            if (!selectingRegion) return;
            bool dragging = regionSelecting;
            EndRegionSelect();
            if (dragging && ink.IsMouseCaptured) ink.ReleaseMouseCapture();
            if (regionBeforeSelect.Width >= 1) SetRegion(regionBeforeSelect);
        }

        void EndRegionSelect()
        {
            selectingRegion = false;
            regionSelecting = false;
            SetSelected(selectButton, false);
            ink.Cursor = tool == Tool.Text ? Cursors.IBeam : Cursors.None;
            toast.Visibility = Visibility.Collapsed;
        }

        Point ClampToLayer(Point p)
        {
            return new Point(Math.Max(0, Math.Min(ActualWidth, p.X)), Math.Max(0, Math.Min(ActualHeight, p.Y)));
        }

        void BuildRegion()
        {
            regionLayer = new Canvas();
            regionDim = new Path { Fill = Frozen(Color.FromArgb(0x38, 0, 0, 0)), IsHitTestVisible = false };
            regionFrameDark = new Rectangle { Stroke = Frozen(Color.FromArgb(0x30, 0, 0, 0)), StrokeThickness = 3, IsHitTestVisible = false };
            regionFrame = new Rectangle { StrokeThickness = 1, IsHitTestVisible = false };
            regionLayer.Children.Add(regionDim);
            regionLayer.Children.Add(regionFrameDark);
            regionLayer.Children.Add(regionFrame);
            foreach (int e in new[] { EdgeL, EdgeT, EdgeR, EdgeB })
                AddGrip(new Rectangle { Fill = Brushes.Transparent, Tag = e, Cursor = (e & (EdgeL | EdgeR)) != 0 ? Cursors.SizeWE : Cursors.SizeNS });
            foreach (int h in new[] { EdgeL | EdgeT, EdgeT, EdgeR | EdgeT, EdgeR, EdgeR | EdgeB, EdgeB, EdgeL | EdgeB, EdgeL })
            {
                // No visible knobs: corners and edges only show a resize cursor under the mouse.
                Cursor c = h == EdgeL || h == EdgeR ? Cursors.SizeWE : h == EdgeT || h == EdgeB ? Cursors.SizeNS
                    : h == (EdgeL | EdgeT) || h == (EdgeR | EdgeB) ? Cursors.SizeNWSE : Cursors.SizeNESW;
                AddGrip(new Border { Width = 22, Height = 22, Background = Brushes.Transparent, Tag = h, Cursor = c });
            }

            regionIcon = new TextBlock { Text = "", FontFamily = new FontFamily(IconFont), FontSize = 12, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) };
            regionText = new TextBlock { Foreground = Brushes.White, FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            regionReset = new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(7), Background = Brushes.Transparent, Cursor = Cursors.Hand, Margin = new Thickness(6, 0, 0, 0),
                Child = new TextBlock { Text = "", FontFamily = new FontFamily(IconFont), FontSize = 11, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };
            regionReset.MouseEnter += delegate { regionReset.Background = HoverBrush; };
            regionReset.MouseLeave += delegate { regionReset.Background = Brushes.Transparent; };
            regionReset.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                e.Handled = true;
                ResetRegion();
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(regionIcon);
            row.Children.Add(regionText);
            row.Children.Add(regionReset);
            regionLabel = new Border
            {
                Background = PanelBrush, CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 4, 4, 4), MinHeight = 32,
                Child = row, Tag = EdgeMove, Cursor = Cursors.SizeAll,
                Effect = new DropShadowEffect { ShadowDepth = 0, BlurRadius = 10, Opacity = 0.4 }
            };
            AddGrip(regionLabel);
            ui.Children.Insert(0, regionLayer); // under the toolbar, panels and cursor ring
        }

        void AddGrip(FrameworkElement g)
        {
            g.MouseLeftButtonDown += RegionDown;
            g.MouseMove += RegionMove;
            g.MouseLeftButtonUp += RegionUp;
            g.LostMouseCapture += delegate { regionDrag = 0; };
            regionGrips.Add(g);
            regionLayer.Children.Add(g);
        }

        void RegionDown(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            if (recorder != null) return; // the video keeps the area it started with
            var g = (FrameworkElement)sender;
            CommitText();
            picker.Visibility = Visibility.Collapsed;
            historyPanel.Visibility = Visibility.Collapsed;
            if (e.ClickCount == 2 && (int)g.Tag == EdgeMove)
            {
                ResetRegion();
                return;
            }
            regionDrag = (int)g.Tag;
            regionDragStart = e.GetPosition(ui);
            regionDragFrom = region;
            g.CaptureMouse();
        }

        void RegionMove(object sender, MouseEventArgs e)
        {
            if (regionDrag == 0) return;
            Vector d = e.GetPosition(ui) - regionDragStart;
            Rect r = regionDragFrom;
            double w = ActualWidth, h = ActualHeight;
            double l = r.Left, t = r.Top, rt = r.Right, b = r.Bottom;
            if (regionDrag == EdgeMove)
            {
                double dx = Math.Max(-l, Math.Min(w - rt, d.X)), dy = Math.Max(-t, Math.Min(h - b, d.Y));
                // Snap the moved frame to monitor edges.
                dx += SnapDelta(new[] { l + dx, rt + dx }, true);
                dy += SnapDelta(new[] { t + dy, b + dy }, false);
                l += dx;
                rt += dx;
                t += dy;
                b += dy;
            }
            else
            {
                if ((regionDrag & EdgeL) != 0) l = Snap(Math.Max(0, Math.Min(rt - RegionMin, l + d.X)), true);
                if ((regionDrag & EdgeR) != 0) rt = Snap(Math.Min(w, Math.Max(l + RegionMin, rt + d.X)), true);
                if ((regionDrag & EdgeT) != 0) t = Snap(Math.Max(0, Math.Min(b - RegionMin, t + d.Y)), false);
                if ((regionDrag & EdgeB) != 0) b = Snap(Math.Min(h, Math.Max(t + RegionMin, b + d.Y)), false);
            }
            SetRegion(new Rect(new Point(l, t), new Point(rt, b)));
        }

        void RegionUp(object sender, MouseButtonEventArgs e)
        {
            if (regionDrag == 0) return;
            regionDrag = 0;
            ((UIElement)sender).ReleaseMouseCapture();
            e.Handled = true;
        }

        /// <summary>Monitor edges (in layer DIPs) that a dragged frame edge sticks to.</summary>
        List<double> MonitorEdges(bool vertical)
        {
            var list = new List<double>();
            foreach (Forms.Screen s in Forms.Screen.AllScreens)
            {
                Rect m = ScreenRectToLocal(s.Bounds);
                list.Add(vertical ? m.Left : m.Top);
                list.Add(vertical ? m.Right : m.Bottom);
            }
            return list;
        }

        double Snap(double v, bool vertical)
        {
            foreach (double edge in MonitorEdges(vertical))
                if (Math.Abs(v - edge) < RegionSnap) return edge;
            return v;
        }

        double SnapDelta(double[] values, bool vertical)
        {
            foreach (double edge in MonitorEdges(vertical))
                foreach (double v in values)
                    if (Math.Abs(v - edge) < RegionSnap) return edge - v;
            return 0;
        }

        void SetRegion(Rect r)
        {
            // Whole physical pixels, so the video and the screenshot are exactly what the frame shows.
            double k = DpiScale();
            double l = Math.Round(r.Left * k) / k, t = Math.Round(r.Top * k) / k;
            double rt = Math.Round(r.Right * k) / k, b = Math.Round(r.Bottom * k) / k;
            region = new Rect(l, t, Math.Max(1, rt - l), Math.Max(1, b - t));
            UpdateRegion();
        }

        /// <summary>The frame back to the whole monitor under the mouse.</summary>
        void ResetRegion()
        {
            if (recorder != null) return;
            SetRegion(ScreenRectToLocal(Forms.Screen.FromPoint(Forms.Cursor.Position).Bounds));
        }

        bool RegionIsMonitor(Rect r)
        {
            foreach (Forms.Screen s in Forms.Screen.AllScreens)
            {
                Rect m = ScreenRectToLocal(s.Bounds);
                if (Math.Abs(m.Left - r.Left) < 1 && Math.Abs(m.Top - r.Top) < 1 && Math.Abs(m.Right - r.Right) < 1 && Math.Abs(m.Bottom - r.Bottom) < 1)
                    return true;
            }
            return false;
        }

        void UpdateRegion()
        {
            if (regionLayer == null || region.Width < 1) return;
            Rect r = region;
            bool rec = recorder != null;
            bool whole = RegionIsMonitor(r);
            double k = DpiScale();

            regionDim.Data = whole && !rec ? null
                : new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight)), new RectangleGeometry(r));
            regionFrame.Stroke = rec ? RecordRed : regionSelecting ? SelectedBrush : FrameBrush;
            foreach (Rectangle f in new[] { regionFrameDark, regionFrame })
            {
                // Just inside the area, so the frame is visible at the screen edges and never gets into the picture.
                Canvas.SetLeft(f, r.Left + 0.75);
                Canvas.SetTop(f, r.Top + 0.75);
                f.Width = Math.Max(0, r.Width - 1.5);
                f.Height = Math.Max(0, r.Height - 1.5);
            }

            const double strip = 8, knob = 22;
            foreach (FrameworkElement g in regionGrips)
            {
                int e = (int)g.Tag;
                if (e == EdgeMove) continue;
                g.Visibility = rec || selectingRegion ? Visibility.Collapsed : Visibility.Visible;
                if (g is Rectangle)
                {
                    bool side = e == EdgeL || e == EdgeR;
                    g.Width = side ? strip : Math.Max(0, r.Width - 2 * knob);
                    g.Height = side ? Math.Max(0, r.Height - 2 * knob) : strip;
                    Canvas.SetLeft(g, e == EdgeL ? r.Left : e == EdgeR ? r.Right - strip : r.Left + knob);
                    Canvas.SetTop(g, e == EdgeT ? r.Top : e == EdgeB ? r.Bottom - strip : r.Top + knob);
                }
                else
                {
                    Canvas.SetLeft(g, (e & EdgeL) != 0 ? r.Left : (e & EdgeR) != 0 ? r.Right - knob : r.Left + (r.Width - knob) / 2);
                    Canvas.SetTop(g, (e & EdgeT) != 0 ? r.Top : (e & EdgeB) != 0 ? r.Bottom - knob : r.Top + (r.Height - knob) / 2);
                }
            }

            string size = (int)Math.Round(r.Width * k) + " × " + (int)Math.Round(r.Height * k);
            regionText.Text = rec ? "Запись · " + size : whole ? "Весь экран · " + size : size;
            regionIcon.Text = rec ? "" : "";
            regionIcon.Foreground = rec ? RecordRed : Brushes.White;
            regionReset.Visibility = whole || rec ? Visibility.Collapsed : Visibility.Visible;
            regionReset.ToolTip = "Весь экран (" + settings.KeyLabel("region") + ")";
            regionLabel.Cursor = rec ? Cursors.Arrow : Cursors.SizeAll;
            regionLabel.ToolTip = rec
                ? "Идёт запись этой области. Рамку можно будет двигать после остановки"
                : "Область снимка и записи. " + settings.KeyLabel("select") + " или кнопка на панели — обвести новую мышью.\nПеретащите, чтобы сдвинуть; края и углы меняют размер. Двойной щелчок или " + settings.KeyLabel("region") + " — весь экран";
            regionLabel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Size ls = regionLabel.DesiredSize;
            double top = r.Top + 12;
            if (r.Height < ls.Height + 40 && r.Top - ls.Height - 8 >= 0) top = r.Top - ls.Height - 8; // small frame: label above it
            Canvas.SetLeft(regionLabel, Math.Round(r.Left + (r.Width - ls.Width) / 2));
            Canvas.SetTop(regionLabel, Math.Round(top));
        }

        /// <summary>The area in the frame, in physical screen pixels (what screenshots and recordings take).</summary>
        public Drawing.Rectangle CaptureArea()
        {
            if (region.Width < 1) return Forms.Screen.FromPoint(Forms.Cursor.Position).Bounds;
            double k = DpiScale();
            int x = (int)Math.Round((region.Left + Left) * k), y = (int)Math.Round((region.Top + Top) * k);
            int r = (int)Math.Round((region.Right + Left) * k), b = (int)Math.Round((region.Bottom + Top) * k);
            return new Drawing.Rectangle(x, y, Math.Max(16, r - x), Math.Max(16, b - y));
        }

        // ------------------------------------------------------------------ screenshot

        /// <summary>
        /// Screenshot of the live screen together with the drawing. The toolbar is hidden for a moment;
        /// the overlay itself is a layered window, so BitBlt with CAPTUREBLT picks up the strokes.
        /// </summary>
        void Capture(bool toFile, bool allScreens)
        {
            if (capturing) return;
            capturing = true;
            CommitText();
            Drawing.Rectangle area = allScreens ? Forms.SystemInformation.VirtualScreen : CaptureArea();
            regionLayer.Visibility = Visibility.Hidden;
            picker.Visibility = Visibility.Collapsed;
            historyPanel.Visibility = Visibility.Collapsed;
            toolbar.Visibility = Visibility.Hidden;
            cursorRing.Visibility = Visibility.Collapsed;
            toast.Visibility = Visibility.Collapsed;
            // While recording, the overlay is hidden from capture; let the screenshot see it for a moment
            // (and stop compositing the drawing into the video meanwhile, so it is not doubled).
            if (recorder != null)
            {
                if (layerRenderer != null) layerRenderer.Submit(null, new Rect(), 0, 0, 1);
                overlaySent = false;
                Gdi.SetWindowDisplayAffinity(hwnd, Gdi.WDA_NONE);
            }
            AfterRender(delegate
            {
                string msg;
                try
                {
                    using (Drawing.Bitmap bmp = CaptureScreen(area))
                    {
                        if (selfTestFile != null)
                        {
                            bmp.Save(selfTestFile, Drawing.Imaging.ImageFormat.Png);
                            msg = "self-test saved";
                        }
                        else if (toFile)
                        {
                            string file = SaveBitmap(bmp);
                            msg = "Сохранено: " + file;
                        }
                        else
                        {
                            Forms.Clipboard.SetImage(bmp);
                            msg = "Снимок скопирован в буфер обмена";
                        }
                    }
                }
                catch (Exception ex)
                {
                    msg = "Не удалось сделать снимок: " + ex.Message;
                }
                if (recorder != null)
                {
                    Gdi.SetWindowDisplayAffinity(hwnd, Gdi.WDA_EXCLUDEFROMCAPTURE);
                    renderedVersion = -1;
                }
                capturing = false;
                lastCaptureMessage = msg;
                if (!pinned)
                {
                    toolbar.Visibility = Visibility.Visible;
                    regionLayer.Visibility = Visibility.Visible;
                }
                ShowToast(msg);
            });
        }

        /// <summary>Runs the action once WPF has rendered the current frame and DWM has presented it.</summary>
        void AfterRender(Action action)
        {
            UpdateLayout();
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(160) };
            timer.Tick += delegate
            {
                timer.Stop();
                action();
            };
            timer.Start();
        }

        static Drawing.Bitmap CaptureScreen(Drawing.Rectangle r)
        {
            return CaptureScreen(r, true);
        }

        /// <param name="withOverlay">CAPTUREBLT includes layered windows (this overlay); without it only the windows below are captured.</param>
        static Drawing.Bitmap CaptureScreen(Drawing.Rectangle r, bool withOverlay)
        {
            var bmp = new Drawing.Bitmap(r.Width, r.Height, Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (Drawing.Graphics g = Drawing.Graphics.FromImage(bmp))
            {
                // Graphics.CopyFromScreen rejects SRCCOPY|CAPTUREBLT, and CAPTUREBLT is what includes layered windows
                // (this overlay) in the capture, so call BitBlt directly.
                IntPtr dst = g.GetHdc();
                IntPtr src = NativeMethods.GetDC(IntPtr.Zero);
                try
                {
                    NativeMethods.BitBlt(dst, 0, 0, r.Width, r.Height, src, r.Left, r.Top,
                        NativeMethods.SRCCOPY | (withOverlay ? NativeMethods.CAPTUREBLT : 0));
                }
                finally
                {
                    NativeMethods.ReleaseDC(IntPtr.Zero, src);
                    g.ReleaseHdc(dst);
                }
            }
            return bmp;
        }

        string SaveBitmap(Drawing.Bitmap bmp)
        {
            System.IO.Directory.CreateDirectory(settings.SaveFolder);
            string file = System.IO.Path.Combine(settings.SaveFolder,
                "add_painter_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss") + ".png");
            int n = 2;
            while (System.IO.File.Exists(file))
                file = System.IO.Path.Combine(settings.SaveFolder,
                    "add_painter_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss") + "_" + (n++) + ".png");
            bmp.Save(file, Drawing.Imaging.ImageFormat.Png);
            return file;
        }

        // ------------------------------------------------------------------ recording

        bool excludedFromCapture;

        /// <summary>
        /// While recording, the whole overlay (toolbar, palette, cursor ring) is excluded from capture and
        /// only the drawing layer is handed to the recorder as a bitmap, so the video shows the drawing without the UI.
        /// </summary>
        public void AttachRecorder(ScreenRecorder rec)
        {
            recorder = rec;
            hwnd = new WindowInteropHelper(this).EnsureHandle();
            excludedFromCapture = Gdi.SetWindowDisplayAffinity(hwnd, Gdi.WDA_EXCLUDEFROMCAPTURE);
            rec.CaptureLayered = !excludedFromCapture; // then the overlay is a layered window that has to be filmed
            layerRenderer = excludedFromCapture ? new OverlayRenderer(rec) : null;
            renderedVersion = -1;
            overlaySent = false;
            recordTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(15) };
            recordTimer.Tick += delegate { RecordTick(); };
            recordTimer.Start();
            SetRecordingState(true);
            // The frame shows (and locks to) what is being recorded.
            if (IsVisible) SetRegion(ScreenRectToLocal(rec.Area));
        }

        public void DetachRecorder()
        {
            if (recordTimer != null) recordTimer.Stop();
            recordTimer = null;
            if (layerRenderer != null) layerRenderer.Dispose(); // before clearing: a frame still being rendered would put the layer back
            layerRenderer = null;
            if (recorder != null) recorder.SwapOverlay(null);
            recorder = null;
            if (hwnd != IntPtr.Zero) Gdi.SetWindowDisplayAffinity(hwnd, Gdi.WDA_NONE);
            overlayRtb = null;
            SetRecordingState(false);
            UpdateRegion();
        }

        void RecordTick()
        {
            ScreenRecorder rec = recorder;
            if (rec == null || capturing) return;
            rec.HiddenCursorRing = IsVisible && !pinned && cursorRing.Visibility == Visibility.Visible;
            if (layerRenderer == null || layerRenderer.Busy) return; // no renderer: older Windows films the overlay as it is
            double k = DpiScale();
            Rect local = ScreenRectToLocal(rec.Area);
            if (!IsVisible || ink.Children.Count == 0)
            {
                if (overlaySent)
                {
                    layerRenderer.Submit(null, local, rec.Area.Width, rec.Area.Height, k);
                    overlaySent = false;
                }
                return;
            }
            bool live = drawing || textEditor != null;
            if (!live && overlaySent && inkVersion == renderedVersion) return;
            long now = renderClock.ElapsedMilliseconds;
            if (now - lastRenderAt < 1000 / ScreenRecorder.Fps) return;
            int version = inkVersion;
            // Only the list of items is taken here; the (slow) rendering runs on the renderer's thread.
            layerRenderer.Submit(LayerSnapshot(), local, rec.Area.Width, rec.Area.Height, k);
            lastRenderAt = renderClock.ElapsedMilliseconds;
            long cost = lastRenderAt - now;
            renderCount++;
            renderTotal += cost;
            renderMax = Math.Max(renderMax, cost);
            overlaySent = true;
            renderedVersion = version;
        }

        /// <summary>What is on the drawing layer right now, in drawing order, including the stroke and text being made.</summary>
        List<LayerItem> LayerSnapshot()
        {
            var list = new List<LayerItem>(ink.Children.Count);
            foreach (UIElement el in ink.Children)
            {
                if (el.Visibility != Visibility.Visible) continue; // e.g. text hidden under its editor
                if (el == textEditor)
                {
                    if (string.IsNullOrWhiteSpace(textEditor.Text)) continue;
                    list.Add(new LayerItem
                    {
                        Item = new InkItem
                        {
                            Tool = Tool.Text, Color = ((SolidColorBrush)textEditor.Foreground).Color, Text = textEditor.Text,
                            FontSize = textEditor.FontSize, Points = { new Point(GetLeft(textEditor) + 5, GetTop(textEditor) + 3) }
                        }
                    });
                    continue;
                }
                var fe = el as FrameworkElement;
                InkItem it = fe != null ? fe.Tag as InkItem : null;
                if (it == null && drawing && el == current) it = LiveItem();
                if (it == null) continue;
                var path = el as Path;
                list.Add(new LayerItem { Item = it, BlurStroke = it.Tool == Tool.Blur && path != null ? path.Stroke : null, Mask = el.Clip });
            }
            return list;
        }

        /// <summary>The stroke or shape being drawn, as an item.</summary>
        InkItem LiveItem()
        {
            switch (tool)
            {
                case Tool.Eraser:
                case Tool.Text:
                    return null;
                case Tool.Line:
                case Tool.Rect:
                case Tool.Ellipse:
                    if (shapePath == null || shapePath.Data == null) return null;
                    return new InkItem { Tool = tool, Color = color, Size = gestureSize, Points = { startPt, shapeEnd } };
                default:
                    if (raw == null || raw.Count == 0) return null;
                    return new InkItem { Tool = tool, Color = color, Size = gestureSize, Points = new List<Point>(raw) };
            }
        }
        /// <summary>The drawing layer over one monitor as premultiplied BGRA pixels, rendered here on the UI thread (self-test reference).</summary>
        byte[] RenderOverlay(Drawing.Rectangle area, byte[] reuse)
        {
            // Render the layer itself (a VisualBrush smears effects such as the neon glow at its edges), shifted so
            // that only the recorded monitor lands in a monitor-sized bitmap: half the work on a two-monitor desktop.
            double k = DpiScale();
            int w = area.Width, h = area.Height;
            Rect local = ScreenRectToLocal(area);
            byte[] px = reuse != null && reuse.Length == w * h * 4 ? reuse : new byte[w * h * 4];
            if (overlayRtb == null || overlayRtb.PixelWidth != w || overlayRtb.PixelHeight != h)
                overlayRtb = new RenderTargetBitmap(w, h, 96 * k, 96 * k, PixelFormats.Pbgra32);
            else
                overlayRtb.Clear();
            RenderShifted(ink, overlayRtb, local.X, local.Y);
            overlayRtb.CopyPixels(px, w * 4, 0);
            return px;
        }

        /// <summary>
        /// Renders a visual moved by (-dx, -dy). The shift only exists during this call: WPF draws the screen later,
        /// after it has been undone, so nothing moves on screen. A render transform only takes effect in layout,
        /// hence UpdateLayout (cheap here: nothing but the transform has changed).
        /// </summary>
        static void RenderShifted(UIElement el, RenderTargetBitmap rtb, double dx, double dy)
        {
            if (Math.Abs(dx) < 0.001 && Math.Abs(dy) < 0.001)
            {
                rtb.Render(el);
                return;
            }
            Transform old = el.RenderTransform;
            el.RenderTransform = new TranslateTransform(-dx, -dy);
            try
            {
                el.UpdateLayout();
                rtb.Render(el);
            }
            finally
            {
                el.RenderTransform = old;
                el.UpdateLayout();
            }
        }
        // ------------------------------------------------------------------ history

        static readonly Brush CardBrush = Frozen(Color.FromRgb(0x30, 0x30, 0x2E));
        static readonly Brush MutedText = Frozen(Color.FromRgb(0xA6, 0xA3, 0x9A));

        void BuildHistoryPanel()
        {
            historyList = new StackPanel { Orientation = Orientation.Horizontal };
            var scroll = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = historyList, MaxWidth = 4 * 196
            };
            scroll.PreviewMouseWheel += delegate(object s, MouseWheelEventArgs e)
            {
                scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset - e.Delta);
                e.Handled = true;
            };
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = "История рисунков", Foreground = Brushes.White, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 0, 0, 2) });
            stack.Children.Add(new TextBlock
            {
                Text = "Рисунок попадает сюда, когда вы закрываете режим рисования. Щёлкните, чтобы вернуть его на экран.",
                Foreground = MutedText, FontSize = 11.5, Margin = new Thickness(4, 0, 0, 10), TextWrapping = TextWrapping.Wrap, MaxWidth = 4 * 196 - 8
            });
            stack.Children.Add(scroll);
            historyPanel = new Border
            {
                Background = PanelBrush, CornerRadius = new CornerRadius(16), Padding = new Thickness(12), Child = stack,
                Visibility = Visibility.Collapsed, Cursor = Cursors.Arrow,
                Effect = new DropShadowEffect { ShadowDepth = 0, BlurRadius = 18, Opacity = 0.45 }
            };
            historyPanel.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e) { e.Handled = true; };
            ui.Children.Add(historyPanel);
        }

        void ToggleHistory()
        {
            if (historyPanel.Visibility == Visibility.Visible)
            {
                historyPanel.Visibility = Visibility.Collapsed;
                return;
            }
            CommitText();
            picker.Visibility = Visibility.Collapsed;
            FillHistory();
            historyPanel.Visibility = Visibility.Visible;
            UpdateLayout();
            double w = historyPanel.ActualWidth, h = historyPanel.ActualHeight;
            double left = Math.Max(0, Math.Min(ActualWidth - w, GetLeft(toolbar) + (toolbar.ActualWidth - w) / 2));
            double top = GetTop(toolbar) - h - 10;
            if (top < 0) top = GetTop(toolbar) + toolbar.ActualHeight + 10;
            Canvas.SetLeft(historyPanel, left);
            Canvas.SetTop(historyPanel, top);
        }

        void FillHistory()
        {
            historyList.Children.Clear();
            List<HistoryEntry> entries = InkHistory.List();
            if (entries.Count == 0)
            {
                historyList.Children.Add(new TextBlock
                {
                    Text = "Пока пусто — нарисуйте что-нибудь и закройте режим рисования.", Foreground = MutedText, FontSize = 12.5,
                    Margin = new Thickness(4, 12, 4, 12)
                });
                return;
            }
            foreach (HistoryEntry en in entries) historyList.Children.Add(HistoryCard(en));
        }

        UIElement HistoryCard(HistoryEntry en)
        {
            const double W = 176, H = 99;
            var img = new Image { Width = W, Height = H, Stretch = Stretch.UniformToFill };
            img.Clip = new RectangleGeometry(new Rect(0, 0, W, H), 10, 10);
            if (en.Thumbnail != null)
            {
                try
                {
                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.CacheOption = BitmapCacheOption.OnLoad; // don't keep the file locked
                    bi.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                    bi.UriSource = new Uri(en.Thumbnail);
                    bi.DecodePixelWidth = (int)(W * 2);
                    bi.EndInit();
                    bi.Freeze();
                    img.Source = bi;
                }
                catch
                {
                }
            }
            var picture = new Border { Width = W, Height = H, CornerRadius = new CornerRadius(10), Background = CardBrush, Child = img };

            var del = new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Background = PanelBrush, Margin = new Thickness(0, 5, 5, 0),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Visibility = Visibility.Hidden,
                ToolTip = "Удалить из истории",
                Child = new TextBlock
                {
                    Text = "", FontFamily = new FontFamily(IconFont), FontSize = 10, Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                }
            };
            var grid = new Grid();
            grid.Children.Add(picture);
            grid.Children.Add(del);

            var card = new StackPanel();
            card.Children.Add(grid);
            card.Children.Add(new TextBlock { Text = InkHistory.FriendlyTime(en.Time), Foreground = MutedText, FontSize = 11.5, Margin = new Thickness(3, 6, 0, 0) });
            var outer = new Border
            {
                Child = card, Padding = new Thickness(6), CornerRadius = new CornerRadius(12), Background = Brushes.Transparent,
                Margin = new Thickness(0, 0, 4, 0), Cursor = Cursors.Hand,
                ToolTip = en.File == loadedEntry ? "Этот рисунок сейчас на экране" : "Вернуть этот рисунок"
            };
            if (en.File == loadedEntry) outer.BorderBrush = SelectedBrush;
            outer.BorderThickness = new Thickness(en.File == loadedEntry ? 2 : 0);
            outer.MouseEnter += delegate
            {
                outer.Background = HoverBrush;
                del.Visibility = Visibility.Visible;
            };
            outer.MouseLeave += delegate
            {
                outer.Background = Brushes.Transparent;
                del.Visibility = Visibility.Hidden;
            };
            outer.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                e.Handled = true;
                RestoreHistory(en);
            };
            del.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                e.Handled = true;
                InkHistory.Delete(en.File);
                if (en.File == loadedEntry) loadedEntry = null;
                FillHistory();
            };
            return outer;
        }

        /// <summary>Everything on the canvas that can be saved and rebuilt.</summary>
        List<InkItem> CurrentItems()
        {
            var items = new List<InkItem>();
            foreach (UIElement el in ink.Children)
            {
                var fe = el as FrameworkElement;
                if (fe != null && fe.Tag is InkItem) items.Add((InkItem)fe.Tag);
            }
            return items;
        }

        void SaveToHistory()
        {
            List<InkItem> items = CurrentItems();
            if (items.Count == 0) return;
            if (loadedEntry != null && inkVersion == loadedVersion) return; // restored and not changed: already in the history
            try
            {
                if (loadedEntry != null) InkHistory.Delete(loadedEntry); // changed: the new version replaces the old one
                InkHistory.Save(items, RenderThumbnail());
            }
            catch (Exception ex)
            {
                Program.LogError(ex);
            }
            loadedEntry = null;
        }

        void RestoreHistory(HistoryEntry en)
        {
            List<InkItem> items;
            try
            {
                items = InkHistory.Load(en.File);
            }
            catch (Exception ex)
            {
                ShowToast("Не удалось открыть рисунок: " + ex.Message);
                return;
            }
            CommitText();
            historyPanel.Visibility = Visibility.Collapsed;
            if (en.File == loadedEntry && inkVersion == loadedVersion) return; // already on screen
            SaveToHistory(); // the current drawing is not lost: it goes to the history first

            var step = new UndoStep();
            for (int i = ink.Children.Count - 1; i >= 0; i--)
            {
                UIElement el = ink.Children[i];
                ink.Children.RemoveAt(i);
                step.Removed.Add(new KeyValuePair<int, UIElement>(i, el));
            }
            foreach (InkItem it in items)
            {
                UIElement el = BuildElement(it);
                if (el == null) continue;
                ink.Children.Add(el);
                step.Added.Add(el);
            }
            PushUndo(step);
            loadedEntry = System.IO.File.Exists(en.File) ? en.File : null;
            loadedVersion = inkVersion;
            ShowToast("Рисунок возвращён. Ctrl+Z — отменить");
        }

        /// <summary>Small picture of the drawing (cropped to what was drawn) for the history panel.</summary>
        BitmapSource RenderThumbnail()
        {
            try
            {
                UpdateLayout();
                Rect b = Rect.Empty;
                foreach (UIElement el in ink.Children)
                {
                    if (el.Visibility != Visibility.Visible) continue;
                    Rect r = VisualTreeHelper.GetDescendantBounds(el);
                    r.Union(VisualTreeHelper.GetContentBounds(el));
                    if (r.IsEmpty) continue;
                    b.Union(el.TransformToAncestor(ink).TransformBounds(r));
                }
                if (b.IsEmpty || b.Width < 1 || b.Height < 1) return null;
                b.Inflate(24, 24);
                b.Intersect(new Rect(0, 0, Math.Max(1, ActualWidth), Math.Max(1, ActualHeight)));
                if (b.IsEmpty) return null;
                const int W = 352, H = 198;
                var dv = new DrawingVisual();
                using (DrawingContext dc = dv.RenderOpen())
                {
                    dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(0x2B, 0x32, 0x4A), Color.FromRgb(0x3E, 0x2C, 0x48), 30), null, new Rect(0, 0, W, H));
                    var vb = new VisualBrush(ink) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = b, Stretch = Stretch.Uniform };
                    dc.DrawRectangle(vb, null, new Rect(0, 0, W, H));
                }
                var rtb = new RenderTargetBitmap(W, H, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(dv);
                rtb.Freeze();
                return rtb;
            }
            catch
            {
                return null;
            }
        }

        // ------------------------------------------------------------------ blur brush

        double BlurThickness()
        {
            return BlurThickness(size);
        }

        static double BlurThickness(double sz)
        {
            return sz * 3 + 8;
        }

        /// <summary>
        /// The blur brush paints with a blurred snapshot of what is under the overlay right now
        /// (the overlay itself is left out of the snapshot). The snapshot is taken when the stroke starts,
        /// so it hides what was there at that moment.
        /// </summary>
        Brush BlurBrush()
        {
            Drawing.Rectangle vs = Forms.SystemInformation.VirtualScreen;
            const int factor = 14;
            int w = Math.Max(1, vs.Width / factor), h = Math.Max(1, vs.Height / factor);
            System.Windows.Media.Imaging.BitmapSource src;
            using (Drawing.Bitmap full = CaptureScreen(vs, false))
            using (var small = new Drawing.Bitmap(w, h, Drawing.Imaging.PixelFormat.Format32bppRgb))
            {
                using (Drawing.Graphics g = Drawing.Graphics.FromImage(small))
                {
                    g.InterpolationMode = Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                    g.PixelOffsetMode = Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                    g.DrawImage(full, new Drawing.Rectangle(0, 0, w, h));
                }
                var data = small.LockBits(new Drawing.Rectangle(0, 0, w, h), Drawing.Imaging.ImageLockMode.ReadOnly,
                    Drawing.Imaging.PixelFormat.Format32bppRgb);
                try
                {
                    src = System.Windows.Media.Imaging.BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null,
                        data.Scan0, data.Stride * h, data.Stride);
                }
                finally
                {
                    small.UnlockBits(data);
                }
            }
            src.Freeze();
            var brush = new ImageBrush(src)
            {
                ViewportUnits = BrushMappingMode.Absolute,
                Viewport = new Rect(0, 0, ActualWidth, ActualHeight),
                Stretch = Stretch.Fill
            };
            RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.Linear);
            brush.Freeze();
            return brush;
        }

        static UIElement BlurIcon()
        {
            var g = new Grid { Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var fill = new RadialGradientBrush();
            fill.GradientStops.Add(new GradientStop(Colors.White, 0));
            fill.GradientStops.Add(new GradientStop(Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF), 0.45));
            fill.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1));
            g.Children.Add(new Ellipse { Width = 19, Height = 19, Fill = fill });
            g.Children.Add(new Ellipse { Width = 17, Height = 17, Stroke = Brushes.White, StrokeThickness = 1.3, StrokeDashArray = new DoubleCollection { 1.2, 1.6 } });
            return g;
        }

        // ------------------------------------------------------------------ toast

        void BuildToast()
        {
            toastText = new TextBlock { Foreground = Brushes.White, FontSize = 13, TextWrapping = TextWrapping.Wrap, MaxWidth = 640 };
            toast = new Border
            {
                Background = PanelBrush, CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 8, 14, 8),
                Child = toastText, IsHitTestVisible = false, Visibility = Visibility.Collapsed,
                Effect = new DropShadowEffect { ShadowDepth = 0, BlurRadius = 14, Opacity = 0.45 }
            };
            ui.Children.Add(toast);
            toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            toastTimer.Tick += delegate
            {
                toastTimer.Stop();
                var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(350));
                fade.Completed += delegate
                {
                    if (toast.Opacity < 0.01) toast.Visibility = Visibility.Collapsed;
                };
                toast.BeginAnimation(OpacityProperty, fade);
            };
        }

        void ShowToast(string message)
        {
            toastText.Text = message;
            toast.BeginAnimation(OpacityProperty, null);
            toast.Opacity = 1;
            toast.Visibility = Visibility.Visible;
            UpdateLayout();
            double w = toast.ActualWidth, h = toast.ActualHeight;
            double left, top;
            if (toolbar.Visibility == Visibility.Visible)
            {
                left = GetLeft(toolbar) + (toolbar.ActualWidth - w) / 2;
                top = GetTop(toolbar) - h - 12;
            }
            else
            {
                Rect area = ScreenRectToLocal(Forms.Screen.FromPoint(Forms.Cursor.Position).WorkingArea);
                left = area.Left + (area.Width - w) / 2;
                top = area.Top + 24;
            }
            Canvas.SetLeft(toast, Math.Max(0, left));
            Canvas.SetTop(toast, Math.Max(0, top));
            toastTimer.Stop();
            toastTimer.Start();
        }

        // ------------------------------------------------------------------ self test

        /// <summary>Draws one stroke with every tool, saves a screenshot to <paramref name="file"/> and calls done.</summary>
        public void RunSelfTest(string file, Action done)
        {
            ignoreShift = true;
            InkHistory.Dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "add_painter_selftest_history");
            try { System.IO.Directory.Delete(InkHistory.Dir, true); }
            catch { }
            EnterDrawMode();
            Rect area = ScreenRectToLocal(Forms.Screen.PrimaryScreen.Bounds);
            double x0 = area.Left + area.Width / 2 - 320, y0 = area.Top + area.Height / 2 - 220;
            Tool[] tools = { Tool.Pen, Tool.Marker, Tool.Neon, Tool.Arrow, Tool.Line, Tool.Rect, Tool.Ellipse, Tool.Blur };
            for (int i = 0; i < tools.Length; i++)
            {
                SelectTool(tools[i]);
                SetColor(Palette[(i + 2) % Palette.Length], false);
                SetSize(8);
                var a = new Point(x0, y0 + i * 60);
                BeginGesture(a);
                for (int k = 1; k <= 40; k++)
                    MoveGesture(a + new Vector(k * 12, Math.Sin(k / 4.0) * 18 + (tools[i] >= Tool.Rect ? 40 : 0)));
                EndGesture();
            }
            SelectTool(Tool.Text);
            SetColor(Palette[0], false);
            StartText(new Point(x0, y0 + tools.Length * 60 + 20), null);
            textEditor.Text = "add_painter self-test";
            CommitText();

            // Edit the finished text, undo, redo.
            UpdateLayout();
            TextBlock label = TextAt(new Point(x0 + 20, y0 + tools.Length * 60 + 20));
            string editLog = "edit: found=" + (label != null);
            if (label != null)
            {
                StartText(new Point(), label);
                textEditor.Text = "Рисуйте поверх экрана";
                CommitText();
                UpdateLayout();
                TextBlock edited = TextAt(new Point(x0 + 20, y0 + tools.Length * 60 + 20));
                editLog += " after=" + (edited == null ? "null" : edited.Text);
                Undo();
                UpdateLayout();
                TextBlock back = TextAt(new Point(x0 + 20, y0 + tools.Length * 60 + 20));
                editLog += " undo=" + (back == null ? "null" : back.Text);
                Redo();

                // Resize the finished text: three wheel ticks are one undo step; resize while editing.
                UpdateLayout();
                Point at = new Point(x0 + 20, y0 + tools.Length * 60 + 20);
                TextBlock t0 = TextAt(at);
                if (t0 != null)
                {
                    double fs0 = t0.FontSize;
                    int undoBefore = undo.Count;
                    TextBlock t1 = ResizeText(t0, 1.1);
                    t1 = ResizeText(t1, 1.1);
                    t1 = ResizeText(t1, 1.1);
                    editLog += string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        " | resize: {0:0.#}->{1:0.#} (x1.33 expect) steps={2} (expect 1)", fs0, t1.FontSize, undo.Count - undoBefore);
                    Undo();
                    UpdateLayout();
                    TextBlock t2 = TextAt(at);
                    editLog += string.Format(System.Globalization.CultureInfo.InvariantCulture, " undo={0:0.#}", t2 == null ? -1 : t2.FontSize);
                    if (t2 != null)
                    {
                        StartText(new Point(), t2);
                        SetSize(size + 6);
                        double typed = textEditor.FontSize;
                        CommitText();
                        UpdateLayout();
                        TextBlock t3 = TextAt(at);
                        editLog += string.Format(System.Globalization.CultureInfo.InvariantCulture,
                            " editor={0:0.#} committed={1:0.#}", typed, t3 == null ? -1 : t3.FontSize);
                        Undo();
                    }
                }
            }

            // Free region selection: drag a rectangle; a plain click is the whole monitor.
            Rect regionWas = region;
            StartRegionSelect();
            bool selMode = selectingRegion;
            regionSelStart = new Point(x0 + 10, y0 + 10);
            regionSelecting = true;
            SetRegion(new Rect(regionSelStart, new Point(x0 + 410, y0 + 310)));
            FinishRegionSelect();
            string selectLog = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "select: mode={0} rect={1:0}x{2:0} (expect 400x300) after={3}", selMode, region.Width, region.Height, selectingRegion);
            StartRegionSelect();
            CancelRegionSelect();
            selectLog += " cancelKeeps=" + (Math.Abs(region.Width - 400) < 1);
            SetRegion(regionWas);
            editLog += "\r\n" + selectLog;

            // Lazy mouse: the brush trails the cursor by the string length, and follows it exactly when off.
            bool lazyWas = settings.LazyMouse;
            int strengthWas = settings.LazyStrength;
            settings.LazyMouse = true;
            settings.LazyStrength = 30;
            SelectTool(Tool.Pen);
            brushPt = new Point(0, 0);
            Point l1 = LazyFollow(new Point(100, 0));
            Point l2 = LazyFollow(new Point(80, 10));
            settings.LazyMouse = false;
            Point l3 = LazyFollow(new Point(5, 5));
            settings.LazyMouse = lazyWas;
            settings.LazyStrength = strengthWas;
            string lazyLog = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "lazy: pulled={0:0.#},{1:0.#} (expect 70,0) inside={2:0.#},{3:0.#} (expect 70,0) off={4},{5} (expect 5,5)", l1.X, l1.Y, l2.X, l2.Y, l3.X, l3.Y);

            // History round trip: save, load, rebuild.
            string historyLog;
            try
            {
                List<InkItem> items = CurrentItems();
                string saved = InkHistory.Save(items, RenderThumbnail());
                List<InkItem> loaded = InkHistory.Load(saved);
                int rebuilt = 0;
                foreach (InkItem it in loaded) if (BuildElement(it) != null) rebuilt++;
                historyLog = "history: saved=" + items.Count + " loaded=" + loaded.Count + " rebuilt=" + rebuilt
                             + " thumb=" + System.IO.File.Exists(System.IO.Path.ChangeExtension(saved, ".png"));
                System.IO.File.Copy(System.IO.Path.ChangeExtension(saved, ".png"), file + "_thumb.png", true);
                InkHistory.Delete(saved);
            }
            catch (Exception ex)
            {
                historyLog = "history: FAILED " + ex.Message;
            }
            // eraser + undo/redo round trip
            SelectTool(Tool.Eraser);
            UpdateLayout(); // shapes hit-test against geometry computed during layout
            int before = ink.Children.Count;
            BeginGesture(new Point(x0 + 240, y0 + 4 * 60));
            EndGesture();
            Undo();
            Redo();
            Undo();
            int after = ink.Children.Count;

            // Partial eraser: a stroke cut in the middle, a rectangle cut at a corner, a label nicked, a dot wiped out,
            // a long pass along a long stroke (speed), and the masks surviving the history format.
            string eraseLog;
            {
                List<UIElement> keep = ChildrenOf(ink);
                int undoWas = undo.Count;
                double ex = x0 + 620;
                var straight = new InkItem { Tool = Tool.Pen, Color = Palette[3], Size = 6 };
                for (int i = 0; i <= 30; i++) straight.Points.Add(new Point(ex + i * 10, y0));
                var box = new InkItem { Tool = Tool.Rect, Color = Palette[5], Size = 6, Points = { new Point(ex, y0 + 100), new Point(ex + 200, y0 + 200) } };
                var word = new InkItem { Tool = Tool.Text, Color = Palette[0], FontSize = 30, Text = "стереть", Points = { new Point(ex, y0 + 260) } };
                var dotItem = new InkItem { Tool = Tool.Pen, Color = Palette[1], Size = 6, Points = { new Point(ex + 260, y0 + 150) } };
                var neon = new InkItem { Tool = Tool.Neon, Color = Palette[4], Size = 8 };
                for (int i = 0; i <= 60; i++) neon.Points.Add(new Point(ex + i * 5, y0 + 40 + 10 * Math.Sin(i / 5.0)));
                foreach (InkItem it in new[] { straight, box, word, dotItem, neon }) ink.Children.Add(BuildItem(it, null));
                UpdateLayout();
                int start = ink.Children.Count;
                SelectTool(Tool.Eraser);
                SetSize(8); // eraser radius 15
                BeginGesture(new Point(ex + 150, y0));      // middle of the stroke
                MoveGesture(new Point(ex + 150, y0 + 4));
                EndGesture();
                int afterStroke = ink.Children.Count;
                var cutEl = (FrameworkElement)ink.Children[start - 5];
                Geometry m = cutEl.Clip;
                // Just outside the eraser circle the stroke is still there, right up to its edge; inside it is gone.
                string edge = m == null ? "no mask" :
                    "out16=" + m.FillContains(new Point(ex + 166, y0)) + " (expect True) edge=" + m.FillContains(new Point(ex + 165.6, y0 + 2.6))
                    + " (expect True) in13=" + m.FillContains(new Point(ex + 163, y0)) + " (expect False)";
                BeginGesture(new Point(ex, y0 + 100));      // corner of the rectangle
                EndGesture();
                int afterRect = ink.Children.Count;
                BeginGesture(new Point(ex + 20, y0 + 275)); // part of the label
                EndGesture();
                int afterText = ink.Children.Count;
                bool textMasked = ((FrameworkElement)ink.Children[start - 3]).Clip != null;
                BeginGesture(new Point(ex + 260, y0 + 150)); // the dot goes completely
                EndGesture();
                int afterDot = ink.Children.Count;
                BeginGesture(new Point(ex + 60, y0 + 30));   // across the neon line
                MoveGesture(new Point(ex + 60, y0 + 55));
                EndGesture();

                // Picture of the result.
                {
                    UpdateLayout();
                    var eraseArea = new Rect(ex - 30, y0 - 30, 360, 330);
                    var dv = new DrawingVisual();
                    using (DrawingContext dc = dv.RenderOpen())
                    {
                        dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x2B, 0x32, 0x4A)), null, new Rect(0, 0, eraseArea.Width, eraseArea.Height));
                        dc.DrawRectangle(new VisualBrush(ink) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = eraseArea, Stretch = Stretch.Fill },
                            null, new Rect(0, 0, eraseArea.Width, eraseArea.Height));
                    }
                    var ertb = new RenderTargetBitmap((int)(eraseArea.Width * 2), (int)(eraseArea.Height * 2), 192, 192, PixelFormats.Pbgra32);
                    ertb.Render(dv);
                    SavePng(ertb, file + "_erase.png");
                }

                // History format keeps the masks.
                var saved = new List<InkItem>();
                for (int i = start - 5; i < ink.Children.Count; i++) saved.Add((InkItem)((FrameworkElement)ink.Children[i]).Tag);
                List<InkItem> back = InkHistory.Parse(InkHistory.Serialize(saved));
                int masked = 0;
                foreach (InkItem it in back) if (EraseClip(it) != null) masked++;

                // Speed: a long pass along a long wavy stroke.
                var longStroke = new InkItem { Tool = Tool.Marker, Color = Palette[2], Size = 8 };
                for (int i = 0; i <= 400; i++) longStroke.Points.Add(new Point(x0 + i * 3, y0 + 500 + 30 * Math.Sin(i / 15.0)));
                ink.Children.Add(BuildItem(longStroke, null));
                UpdateLayout();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                long worst = 0;
                BeginGesture(new Point(x0, y0 + 500));
                for (int i = 1; i <= 300; i++)
                {
                    long t0 = sw.ElapsedMilliseconds;
                    MoveGesture(new Point(x0 + i * 4, y0 + 500 + 30 * Math.Sin(i * 4 / 45.0) + 6));
                    worst = Math.Max(worst, sw.ElapsedMilliseconds - t0);
                }
                long tEnd = sw.ElapsedMilliseconds;
                EndGesture();
                long endMs = sw.ElapsedMilliseconds - tEnd;

                Undo(); // long pass
                Undo(); // neon cut
                Undo();
                Undo();
                Undo();
                Undo();
                int undone = ink.Children.Count;
                Redo();
                int redone = ink.Children.Count;
                eraseLog = "erase: items=" + start + " stroke=" + afterStroke + " rect=" + afterRect + " text=" + afterText
                           + " (all expect " + start + ") dot=" + afterDot + " (expect " + (start - 1) + ") textMasked=" + textMasked
                           + " " + edge + " historyMasks=" + masked + " (expect 4)"
                           + " longPass: worstMove=" + worst + "ms end=" + endMs + "ms total=" + tEnd + "ms"
                           + " undo6=" + undone + " (expect " + start + ") redo=" + redone;
                SetChildren(keep);
                while (undo.Count > undoWas) undo.RemoveAt(undo.Count - 1);
                redo.Clear();
            }

            // Hide / show the pinned drawing.
            string hideLog;
            {
                bool hid = ToggleHidden();
                bool hiddenOk = hid && DrawingHidden && !IsVisible && ink.Children.Count > 0;
                bool shown = ToggleHidden();
                bool shownOk = shown && !DrawingHidden && IsVisible && pinned;
                EnterDrawMode();
                hideLog = "hide: hidden=" + hiddenOk + " shownPinned=" + shownOk + " back=" + (IsVisible && !pinned) + " items=" + ink.Children.Count;
            }

            // Shortcuts: defaults, a change, and the reset.
            string keysLog;
            {
                var ks = new Settings();
                string p = ks.LocalAction(0, (uint)KeyInterop.VirtualKeyFromKey(Key.P));
                string undoA = ks.LocalAction(NativeMethods.MOD_CONTROL, (uint)KeyInterop.VirtualKeyFromKey(Key.Z));
                ks.SetKey("pen", "K");
                string k = ks.LocalAction(0, (uint)KeyInterop.VirtualKeyFromKey(Key.K));
                string pAfter = ks.LocalAction(0, (uint)KeyInterop.VirtualKeyFromKey(Key.P));
                ks.ResetKeys();
                keysLog = "keys: P=" + p + " Ctrl+Z=" + undoA + " K(after change)=" + k + " P(after change)=" + (pAfter ?? "none")
                          + " reset=" + ks.LocalAction(0, (uint)KeyInterop.VirtualKeyFromKey(Key.P)) + " close=" + ks.KeyLabel("close");
            }

            // The screenshot takes the area in the frame.
            SetRegion(new Rect(x0 - 80, y0 - 60, 900, 640));
            Drawing.Rectangle expectArea = CaptureArea();
            string regionLog = "region: frame=" + expectArea.Width + "x" + expectArea.Height + " whole=" + RegionIsMonitor(region);

            SelectTool(Tool.Pen);
            selfTestFile = file;
            Capture(true, false);
            var wait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            wait.Tick += delegate
            {
                wait.Stop();
                System.IO.File.WriteAllText(file + ".txt",
                    "elements=" + before + " afterEraseUndo=" + after + " capture=" + lastCaptureMessage
                    + "\r\n" + editLog + "\r\n" + historyLog + "\r\n" + lazyLog + "\r\n" + eraseLog + "\r\n" + hideLog + "\r\n" + keysLog
                    + "\r\n" + regionLog + " screenshot=" + PngSize(file));
                // Region frame picture (for the README), then out of the way for the other pictures.
                {
                    UpdateLayout();
                    double rk = DpiScale();
                    Rect rr = region;
                    rr.Inflate(12, 12);
                    var rrtb = new RenderTargetBitmap((int)(ActualWidth * rk), (int)(ActualHeight * rk), 96 * rk, 96 * rk, PixelFormats.Pbgra32);
                    var rbg = new DrawingVisual();
                    using (DrawingContext dc = rbg.RenderOpen())
                        dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(0x2B, 0x32, 0x4A), Color.FromRgb(0x4A, 0x2E, 0x52), 30), null, new Rect(0, 0, ActualWidth, ActualHeight));
                    rrtb.Render(rbg);
                    rrtb.Render(ink);
                    toolbar.Visibility = Visibility.Hidden;
                    toast.Visibility = Visibility.Collapsed;
                    UpdateLayout();
                    rrtb.Render(ui);
                    toolbar.Visibility = Visibility.Visible;
                    rr.Intersect(new Rect(0, 0, ActualWidth, ActualHeight));
                    SavePng(new CroppedBitmap(rrtb, new Int32Rect((int)(rr.X * rk), (int)(rr.Y * rk), (int)(rr.Width * rk), (int)(rr.Height * rk))), file + "_region.png");
                    regionLayer.Visibility = Visibility.Hidden;
                }
                // History panel picture
                CloseOverlay(); // saves the drawing into the (temporary) history
                EnterDrawMode();
                ToggleHistory();
                UpdateLayout();
                {
                    double hk = DpiScale();
                    var hr = new RenderTargetBitmap((int)(ActualWidth * hk), (int)(ActualHeight * hk), 96 * hk, 96 * hk, PixelFormats.Pbgra32);
                    hr.Render(ui);
                    double hl = GetLeft(historyPanel), ht = GetTop(historyPanel);
                    SavePng(new CroppedBitmap(hr, new Int32Rect((int)(hl * hk), (int)(ht * hk),
                        (int)(historyPanel.ActualWidth * hk), (int)(historyPanel.ActualHeight * hk))), file + "_history.png");
                    List<HistoryEntry> hist = InkHistory.List();
                    if (hist.Count > 0) RestoreHistory(hist[0]);
                    System.IO.File.AppendAllText(file + ".txt", "\r\nrestored=" + CurrentItems().Count);
                }
                // Toolbar + open color picker rendered to an image for visual checks.
                TogglePicker();
                UpdateLayout();
                double k = DpiScale();
                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                    (int)(ActualWidth * k), (int)(ActualHeight * k), 96 * k, 96 * k, PixelFormats.Pbgra32);
                rtb.Render(ui);
                double l = GetLeft(toolbar), t = Math.Max(0, GetTop(picker) - 4);
                var crop = new System.Windows.Media.Imaging.CroppedBitmap(rtb, new Int32Rect(
                    (int)(l * k), (int)(t * k), (int)((toolbar.ActualWidth + 8) * k),
                    (int)((GetTop(toolbar) + toolbar.ActualHeight + 8 - t) * k)));
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(crop));
                using (var fs = System.IO.File.Create(file + "_toolbar.png")) enc.Save(fs);
                picker.Visibility = Visibility.Collapsed;

                // What the blur brush sees: the screen without the overlay.
                using (Drawing.Bitmap under = CaptureScreen(Forms.Screen.PrimaryScreen.Bounds, false))
                    under.Save(file + "_under.png", Drawing.Imaging.ImageFormat.Png);

                // Demo picture for the README: strokes + toolbar over a plain gradient (no real screen content).
                foreach (UIElement el in ink.Children) if (el is Path && ((Path)el).Stroke is ImageBrush) el.Visibility = Visibility.Hidden;
                toast.Visibility = Visibility.Collapsed;
                cursorRing.Visibility = Visibility.Collapsed;
                double tl = GetLeft(toolbar), tt = GetTop(toolbar);
                Canvas.SetLeft(toolbar, x0 - 40);
                Canvas.SetTop(toolbar, y0 + tools.Length * 60 + 90);
                UpdateLayout();
                var demoArea = new Rect(x0 - 70, y0 - 50, Math.Max(560, toolbar.ActualWidth + 60), tools.Length * 60 + 90 + toolbar.ActualHeight + 80);
                var bg = new DrawingVisual();
                using (DrawingContext dc = bg.RenderOpen())
                {
                    var grad = new LinearGradientBrush(Color.FromRgb(0x2B, 0x32, 0x4A), Color.FromRgb(0x4A, 0x2E, 0x52), 30);
                    dc.DrawRectangle(grad, null, new Rect(0, 0, ActualWidth, ActualHeight));
                }
                var demo = new System.Windows.Media.Imaging.RenderTargetBitmap(
                    (int)(ActualWidth * k), (int)(ActualHeight * k), 96 * k, 96 * k, PixelFormats.Pbgra32);
                demo.Render(bg);
                demo.Render(ink);
                demo.Render(ui);
                SavePng(new System.Windows.Media.Imaging.CroppedBitmap(demo, new Int32Rect(
                    (int)(demoArea.X * k), (int)(demoArea.Y * k), (int)(demoArea.Width * k), (int)(demoArea.Height * k))), file + "_demo.png");
                Canvas.SetLeft(toolbar, tl);
                Canvas.SetTop(toolbar, tt);

                // Settings window
                var sw = new SettingsWindow(new Settings { SaveFolder = @"C:\Users\you\Pictures\add_painter" }, new NullHost());
                sw.Refresh();
                FrameworkElement p = sw.Panel;
                p.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                p.Arrange(new Rect(p.DesiredSize));
                p.UpdateLayout();
                var srtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                    (int)(p.ActualWidth + 36) * 2, (int)(p.ActualHeight + 36) * 2, 192, 192, PixelFormats.Pbgra32);
                srtb.Render(p);
                SavePng(srtb, file + "_settings.png");
                sw.ShowPage(true);
                p.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                p.Arrange(new Rect(p.DesiredSize));
                p.UpdateLayout();
                var krtb = new RenderTargetBitmap((int)(p.ActualWidth + 36) * 2, (int)(p.ActualHeight + 36) * 2, 192, 192, PixelFormats.Pbgra32);
                krtb.Render(p);
                SavePng(krtb, file + "_hotkeys.png");
                CloseOverlay();
                done();
            };
            wait.Start();
        }

        /// <summary>
        /// Records ~4 s of the primary screen while a stroke is drawn, then opens the MP4 with Windows' own player
        /// and saves a frame, so the whole chain (capture, overlay compositing, H.264/AAC, file) is checked.
        /// </summary>
        public void RunRecordTest(string mp4, Action done)
        {
            ignoreShift = true;
            InkHistory.Dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "add_painter_selftest_history");
            string log = mp4 + ".txt";
            EnterDrawMode();
            // Record a 1280×720 frame in the middle of the primary monitor.
            Rect prim = ScreenRectToLocal(Forms.Screen.PrimaryScreen.Bounds);
            double fk = DpiScale();
            SetRegion(new Rect(prim.Left + (prim.Width - 1280 / fk) / 2, prim.Top + (prim.Height - 720 / fk) / 2, 1280 / fk, 720 / fk));
            var testSettings = new Settings { SaveFolder = System.IO.Path.GetDirectoryName(mp4), RecordMic = false, RecordSystemAudio = true };
            string notified = null;
            var ctl = new RecordingController(testSettings, this, delegate(string m, string f) { notified = m; });
            var started = System.Diagnostics.Stopwatch.StartNew();
            ctl.Start();
            ScreenRecorder rec = ctl.Recorder;
            if (rec == null)
            {
                System.IO.File.WriteAllText(log, "start FAILED: " + notified);
                CloseOverlay();
                done();
                return;
            }
            mp4 = rec.FilePath;
            long startMs = started.ElapsedMilliseconds;
            Drawing.Rectangle area = rec.Area;
            Rect a = ScreenRectToLocal(area);
            Point c = new Point(a.Left + a.Width / 2, a.Top + a.Height / 2);
            var extra = new[]
            {
                new InkItem { Tool = Tool.Marker, Color = Palette[4], Size = 8, Points = { c + new Vector(-250, 120), c + new Vector(-100, 150), c + new Vector(50, 130) } },
                new InkItem { Tool = Tool.Text, Color = Palette[0], FontSize = 34, Text = "запись", Points = { c + new Vector(-40, -170) } },
                new InkItem { Tool = Tool.Arrow, Color = Palette[2], Size = 6, Points = { c + new Vector(200, 160), c + new Vector(260, 60), c + new Vector(280, -40) } }
            };
            foreach (InkItem it in extra) ink.Children.Add(BuildItem(it, null));
            SelectTool(Tool.Neon);
            SetColor(Palette[6], false);
            SetSize(10);
            int k = 0;
            BeginGesture(c + new Vector(-300, 0));
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            t.Tick += delegate
            {
                k++;
                if (k <= 60) MoveGesture(c + new Vector(-300 + k * 10, Math.Sin(k / 6.0) * 80));
                if (k == 40)
                {
                    byte[] px = RenderOverlay(rec.Area, null);
                    SavePng(BitmapSource.Create(rec.Area.Width, rec.Area.Height, 96, 96, PixelFormats.Pbgra32, null, px, rec.Area.Width * 4), mp4 + "_overlay.png");
                    compareFile = mp4;
                    compareReport = CompareRenders(rec.Area, px, "");
                    var sub = new Drawing.Rectangle(rec.Area.X + 610, rec.Area.Y + 390, 600, 300); // cuts through the stroke: non-zero shifts
                    compareReport += " | sub: " + CompareRenders(sub, RenderOverlay(sub, null), "_sub");
                }
                if (k == 60)
                {
                    EndGesture();
                    System.Media.SystemSounds.Asterisk.Play();
                }
                if (k == 90) rec.DesktopAudio = false; // switching a source off and on mid-recording
                if (k == 110) rec.DesktopAudio = true;
                if (k < 200) return;
                t.Stop();
                string micErr = rec.MicError;
                string err = null;
                try
                {
                    // Picture of the recording bar (for the README).
                    FrameworkElement barPanel = ctl.BarPanel;
                    if (barPanel != null)
                    {
                        var brtb = new RenderTargetBitmap((int)(barPanel.ActualWidth + 28) * 2, (int)(barPanel.ActualHeight + 28) * 2, 192, 192, PixelFormats.Pbgra32);
                        brtb.Render(barPanel);
                        SavePng(brtb, log + "_bar.png");
                    }
                }
                catch (Exception ex) { err = "bar: " + ex.Message + " "; }
                if (layerRenderer != null)
                    rendererStats = " rendered=" + layerRenderer.Count + " renderAvgMs=" + (layerRenderer.Count > 0 ? layerRenderer.TotalMs / layerRenderer.Count : 0)
                        + " renderMaxMs=" + layerRenderer.MaxMs + " renderError=" + layerRenderer.Error;
                ctl.StopAndWait();
                err += notified;
                long bytes = System.IO.File.Exists(mp4) ? new System.IO.FileInfo(mp4).Length : -1;
                System.IO.File.WriteAllText(log, "startMs=" + startMs + " frames=" + rec.FramesWritten + " expected~" + (int)(rec.Elapsed.TotalSeconds * ScreenRecorder.Fps)
                    + " " + compareReport + " size=" + rec.Area.Width + "x" + rec.Area.Height + " submits=" + renderCount + " uiAvgMs=" + (renderCount > 0 ? renderTotal / renderCount : 0) + " uiMaxMs=" + renderMax + rendererStats + " bytes=" + bytes + " micErr=" + micErr + " stopError=" + err + "\r\n");
                CloseOverlay();
                ProbeVideo(mp4, log, done);
            };
            t.Start();
        }

        string compareReport, compareFile, rendererStats;

        /// <summary>
        /// Checks the fast paths against the plain one (render the whole layer, cut the monitor out): the shifted
        /// monitor-sized render on the UI thread, and the renderer thread that rebuilds the items itself.
        /// </summary>
        string CompareRenders(Drawing.Rectangle area, byte[] fast, string tag)
        {
            double k = DpiScale();
            int w = area.Width, h = area.Height;
            int fullW = (int)Math.Round(ink.ActualWidth * k), fullH = (int)Math.Round(ink.ActualHeight * k);
            var big = new RenderTargetBitmap(fullW, fullH, 96 * k, 96 * k, PixelFormats.Pbgra32);
            big.Render(ink);
            Rect local = ScreenRectToLocal(area);
            int x = (int)Math.Round(local.X * k), y = (int)Math.Round(local.Y * k);
            var plain = new byte[w * h * 4];
            if (x < 0 || y < 0) return "skipped (area outside the layer)";
            big.CopyPixels(new Int32Rect(x, y, Math.Min(w, fullW - x), Math.Min(h, fullH - y)), plain, w * 4, 0);
            int shiftDiff = CountDiff(fast, plain);

            List<LayerItem> items = LayerSnapshot();
            byte[] threaded = layerRenderer != null ? layerRenderer.RenderNow(items, local, w, h, k) : null;
            if (threaded == null) return "items=" + items.Count + " shiftDiff=" + shiftDiff + " renderer=none";
            int threadDiff = CountDiff(threaded, plain);
            SavePng(BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, threaded, w * 4), compareFile + tag + "_renderer.png");
            if (threadDiff > 0) SavePng(BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, plain, w * 4), compareFile + tag + "_plain.png");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < 5; i++) RenderOverlay(area, fast);
            long uiMs = sw.ElapsedMilliseconds / 5;
            return "items=" + items.Count + " shiftDiff=" + shiftDiff + " threadDiff=" + threadDiff + " uiThreadRenderMs=" + uiMs;
        }
        /// <summary>Pixels that differ by more than a rounding step.</summary>
        static int CountDiff(byte[] a, byte[] b)
        {
            int n = 0;
            for (int i = 0; i < a.Length; i += 4)
                for (int c = 0; c < 4; c++)
                    if (Math.Abs(a[i + c] - b[i + c]) > 3)
                    {
                        n++;
                        break;
                    }
            return n;
        }

        static void ProbeVideo(string mp4, string log, Action done)
        {
            var player = new MediaPlayer { ScrubbingEnabled = true, Volume = 0 };
            bool finished = false;
            Action finish = delegate
            {
                if (finished) return;
                finished = true;
                player.Close();
                done();
            };
            player.MediaFailed += delegate(object s, ExceptionEventArgs e)
            {
                System.IO.File.AppendAllText(log, "probe FAILED: " + e.ErrorException.Message);
                finish();
            };
            player.MediaOpened += delegate
            {
                player.Pause();
                player.Position = TimeSpan.FromSeconds(2);
                var wait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
                wait.Tick += delegate
                {
                    wait.Stop();
                    int w = player.NaturalVideoWidth / 2, h = player.NaturalVideoHeight / 2;
                    System.IO.File.AppendAllText(log, "probe: duration=" + (player.NaturalDuration.HasTimeSpan ? player.NaturalDuration.TimeSpan.ToString() : "?")
                        + " video=" + player.NaturalVideoWidth + "x" + player.NaturalVideoHeight + " hasAudio=" + player.HasAudio);
                    if (w > 0 && h > 0)
                    {
                        var dv = new DrawingVisual();
                        using (DrawingContext dc = dv.RenderOpen()) dc.DrawVideo(player, new Rect(0, 0, w, h));
                        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                        rtb.Render(dv);
                        SavePng(rtb, mp4 + "_frame.png");
                    }
                    finish();
                };
                wait.Start();
            };
            player.Open(new Uri(mp4));
            var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            timeout.Tick += delegate
            {
                timeout.Stop();
                if (!finished) System.IO.File.AppendAllText(log, "probe TIMEOUT");
                finish();
            };
            timeout.Start();
        }

        sealed class NullHost : ISettingsHost
        {
            public string ChangeHotkey(string id, string text) { return null; }
            public string ResetHotkeys() { return null; }
            public void SuspendHotkey() { }
            public void ResumeHotkey() { }
            public bool Autostart { get { return true; } set { } }
            public void StartDrawing() { }
            public bool IsRecording { get { return false; } }
            public void ToggleRecording() { }
            public void SetMic(bool on) { }
            public void SetLazyMouse(bool on, int strength) { }
            public void SetDesktopAudio(bool on) { }
            public void OpenScreenshots() { }
            public void Exit() { }
        }

        static string PngSize(string path)
        {
            try
            {
                using (Drawing.Image img = Drawing.Image.FromFile(path)) return img.Width + "x" + img.Height;
            }
            catch (Exception ex)
            {
                return "unreadable (" + ex.Message + ")";
            }
        }

        static void SavePng(System.Windows.Media.Imaging.BitmapSource bmp, string path)
        {
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using (var fs = System.IO.File.Create(path)) enc.Save(fs);
        }

        // ------------------------------------------------------------------ helpers

        Rect ScreenRectToLocal(Drawing.Rectangle r)
        {
            double k = DpiScale();
            return new Rect(r.X / k - Left, r.Y / k - Top, r.Width / k, r.Height / k);
        }

        double DpiScale()
        {
            PresentationSource src = PresentationSource.FromVisual(this);
            if (src != null && src.CompositionTarget != null) return src.CompositionTarget.TransformToDevice.M11;
            using (Drawing.Graphics g = Drawing.Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96.0;
        }

        static Path StrokePath(Geometry geo, Brush brush, double thickness)
        {
            return new Path
            {
                Data = geo, Stroke = brush, StrokeThickness = thickness,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round
            };
        }

        static Brush NewBrush(Color c)
        {
            return Frozen(c);
        }

        static Brush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        static Color Lerp(Color a, Color b, double t)
        {
            return Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
        }

        static Vector Rotate(Vector v, double degrees)
        {
            double r = degrees * Math.PI / 180, c = Math.Cos(r), s = Math.Sin(r);
            return new Vector(v.X * c - v.Y * s, v.X * s + v.Y * c);
        }

        // Self-test: a Shift held elsewhere must not change the shapes, and the real mouse must not join the test strokes.
        static bool ignoreShift;

        static bool ShiftDown()
        {
            return !ignoreShift && (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        }

        static double GetLeft(UIElement el)
        {
            double v = Canvas.GetLeft(el);
            return double.IsNaN(v) ? 0 : v;
        }

        static double GetTop(UIElement el)
        {
            double v = Canvas.GetTop(el);
            return double.IsNaN(v) ? 0 : v;
        }
    }
}
