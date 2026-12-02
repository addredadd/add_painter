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

        public bool IsEmpty
        {
            get { return Added.Count == 0 && Removed.Count == 0; }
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

        static readonly Brush PanelBrush = Frozen(Color.FromArgb(0xF0, 0x1F, 0x1F, 0x23));
        static readonly Brush HoverBrush = Frozen(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
        static readonly Brush SelectedBrush = Frozen(Color.FromArgb(0xFF, 0x2F, 0x7C, 0xF6));
        static readonly Brush SeparatorBrush = Frozen(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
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
        UndoStep eraseStep;
        TextBox textEditor;

        // Toolbar dragging
        bool draggingToolbar;
        Point dragOffset;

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

            BuildToolbar();
            BuildColorPicker();
            BuildToast();

            ink.MouseLeftButtonDown += InkDown;
            ink.MouseMove += InkMove;
            ink.MouseLeftButtonUp += InkUp;
            ink.LostMouseCapture += delegate { if (drawing) EndGesture(); };
            ink.MouseWheel += delegate(object s, MouseWheelEventArgs e)
            {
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
            Left = SystemParameters.VirtualScreenLeft;
            Top = SystemParameters.VirtualScreenTop;
            Width = SystemParameters.VirtualScreenWidth;
            Height = SystemParameters.VirtualScreenHeight;
            if (wasHidden) Show();
            SetPinned(false);
            if (wasHidden) PlaceToolbar();
            NativeMethods.MakeTopmost(hwnd);
            Activate();
            NativeMethods.SetForegroundWindow(hwnd);
            Focus();
            Keyboard.Focus(this);
        }

        /// <summary>Close draw mode and erase everything (like discarding an edit).</summary>
        public void CloseOverlay()
        {
            CancelGesture();
            if (textEditor != null)
            {
                ink.Children.Remove(textEditor);
                textEditor = null;
            }
            ink.Children.Clear();
            undo.Clear();
            redo.Clear();
            picker.Visibility = Visibility.Collapsed;
            toast.Visibility = Visibility.Collapsed;
            if (pinned) SetPinned(false);
            Hide();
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
            ShowToast("Рисунок закреплён — окна под ним снова кликабельны. " + settings.HotkeyText + " — продолжить рисовать");
        }

        void SetPinned(bool value)
        {
            pinned = value;
            toolbar.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
            picker.Visibility = Visibility.Collapsed;
            cursorRing.Visibility = Visibility.Collapsed;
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
            AddToolButton(row1, Tool.Pen, Glyph(""), "Ручка (P)");
            AddToolButton(row1, Tool.Marker, Glyph(""), "Маркер (M)");
            AddToolButton(row1, Tool.Neon, NeonIcon(), "Неон (N)");
            AddToolButton(row1, Tool.Arrow, PathIcon("M4,16 C6,14 8,11 10,9 C12,7 14,5.5 16,4 M10.5,4 L16,4 L16,9.5"), "Стрелка (A). Shift — прямая");
            AddToolButton(row1, Tool.Blur, BlurIcon(), "Размытие (B) — скрыть текст, лица, пароли");
            AddToolButton(row1, Tool.Line, PathIcon("M4,16 L16,4"), "Линия (L). Shift — шаг 45°");
            AddToolButton(row1, Tool.Rect, PathIcon("M3.5,5.5 L16.5,5.5 L16.5,14.5 L3.5,14.5 Z"), "Прямоугольник (R). Shift — квадрат");
            AddToolButton(row1, Tool.Ellipse, PathIcon("M2.5,10 A7.5,6 0 1 0 17.5,10 A7.5,6 0 1 0 2.5,10 Z"), "Эллипс (O). Shift — круг");
            AddToolButton(row1, Tool.Text, Glyph(""), "Текст (T). Enter — готово, Shift+Enter — новая строка");
            AddToolButton(row1, Tool.Eraser, Glyph(""), "Ластик (E)");
            row1.Children.Add(Separator());
            row1.Children.Add(MakeButton(Glyph(""), "Отменить (Ctrl+Z)", Undo));
            row1.Children.Add(MakeButton(Glyph(""), "Повторить (Ctrl+Y)", Redo));
            row1.Children.Add(MakeButton(Glyph(""), "Стереть всё (Delete)", ClearAll));
            row1.Children.Add(Separator());
            row1.Children.Add(MakeButton(Glyph(""), "Закрепить рисунок — окна под ним снова кликабельны (F)", Pin));
            row1.Children.Add(MakeButton(Glyph(""), "Копировать снимок экрана (Ctrl+C). Shift — все мониторы",
                delegate { Capture(false, ShiftDown()); }));
            row1.Children.Add(MakeButton(Glyph(""), "Сохранить снимок экрана в PNG (Ctrl+S). Shift — все мониторы",
                delegate { Capture(true, ShiftDown()); }));
            row1.Children.Add(MakeButton(Glyph(""), "Закрыть и стереть (Esc)", CloseOverlay));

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
                IsMoveToPointEnabled = true, ToolTip = "Толщина ([ и ], колесо мыши)", Focusable = false
            };
            sizeSlider.ValueChanged += delegate
            {
                if (!updatingSlider) SetSize(sizeSlider.Value);
            };
            row2.Children.Add(sizeSlider);
            var previewBox = new Grid { Width = 32, Height = 32, Margin = new Thickness(6, 0, 0, 0) };
            sizePreview = new Ellipse { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            previewBox.Children.Add(sizePreview);
            row2.Children.Add(previewBox);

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

        void AddToolButton(Panel row, Tool t, UIElement icon, string tip)
        {
            var b = MakeButton(icon, tip, delegate { SelectTool(t); });
            toolButtons[t] = b;
            row.Children.Add(b);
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
            bool show = !pinned && !capturing && tool != Tool.Text && ink.IsMouseOver && !draggingToolbar
                        && (textEditor == null || !textEditor.IsMouseOver);
            if (!show)
            {
                cursorRing.Visibility = Visibility.Collapsed;
                return;
            }
            double d = Math.Max(6, BrushDiameter());
            cursorRing.Width = d;
            cursorRing.Height = d;
            Canvas.SetLeft(cursorRing, p.X - d / 2);
            Canvas.SetTop(cursorRing, p.Y - d / 2);
            cursorRing.Visibility = Visibility.Visible;
        }

        // ------------------------------------------------------------------ mouse → gestures

        void InkDown(object sender, MouseButtonEventArgs e)
        {
            if (pinned) return;
            e.Handled = true;
            picker.Visibility = Visibility.Collapsed;
            Point p = e.GetPosition(ink);
            if (textEditor != null)
            {
                CommitText();
                return;
            }
            if (tool == Tool.Text)
            {
                StartText(p);
                return;
            }
            BeginGesture(p);
            ink.CaptureMouse();
        }

        void InkMove(object sender, MouseEventArgs e)
        {
            if (drawing) MoveGesture(e.GetPosition(ink));
        }

        void InkUp(object sender, MouseButtonEventArgs e)
        {
            if (!drawing) return;
            MoveGesture(e.GetPosition(ink));
            EndGesture();
            ink.ReleaseMouseCapture();
        }

        void BeginGesture(Point p)
        {
            drawing = true;
            startPt = lastPt = p;
            switch (tool)
            {
                case Tool.Eraser:
                    eraseStep = new UndoStep();
                    EraseCircle(p, BrushDiameter() / 2);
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
            var step = new UndoStep();
            switch (tool)
            {
                case Tool.Eraser:
                    step = eraseStep;
                    eraseStep = null;
                    break;
                case Tool.Line:
                case Tool.Rect:
                case Tool.Ellipse:
                    if (shapePath.Data == null) ink.Children.Remove(shapePath);
                    else step.Added.Add(shapePath);
                    shapePath = null;
                    break;
                default:
                    seg.Points.Add(lastPt);
                    seg.Points.Add(lastPt);
                    if (tool == Tool.Arrow) UpdateArrowHead(lastPt);
                    step.Added.Add(current);
                    seg = null;
                    arrowHead = null;
                    break;
            }
            current = null;
            if (step != null && !step.IsEmpty) PushUndo(step);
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
            Brush brush = NewBrush(color);

            switch (tool)
            {
                case Tool.Marker:
                {
                    var m = StrokePath(geo, brush, size * 2.5);
                    m.Opacity = 0.45; // whole-element opacity: overlapping parts of one stroke don't darken
                    current = m;
                    break;
                }
                case Tool.Neon:
                {
                    var group = new Canvas();
                    var glow = StrokePath(geo, brush, size * 1.6);
                    glow.Effect = new BlurEffect { Radius = Math.Max(8, size * 2.2), KernelType = KernelType.Gaussian };
                    var glow2 = StrokePath(geo, brush, size);
                    glow2.Effect = new BlurEffect { Radius = Math.Max(3, size * 0.7) };
                    var core = StrokePath(geo, NewBrush(Lerp(color, Colors.White, 0.7)), Math.Max(1.5, size * 0.45));
                    group.Children.Add(glow);
                    group.Children.Add(glow2);
                    group.Children.Add(core);
                    current = group;
                    break;
                }
                case Tool.Blur:
                {
                    var b = StrokePath(geo, BlurBrush(), BlurThickness());
                    // Soft edge + smooths the upscaled low-res snapshot.
                    b.Effect = new BlurEffect { Radius = Math.Max(6, BlurThickness() * 0.15), KernelType = KernelType.Gaussian };
                    current = b;
                    break;
                }
                case Tool.Arrow:
                {
                    var group = new Canvas();
                    group.Children.Add(StrokePath(geo, brush, size));
                    arrowHead = StrokePath(null, brush, size);
                    group.Children.Add(arrowHead);
                    current = group;
                    break;
                }
                default:
                    current = StrokePath(geo, brush, size);
                    break;
            }
            ink.Children.Add(current);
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
            seg.Points.Add(lastPt);
            seg.Points.Add(new Point((lastPt.X + p.X) / 2, (lastPt.Y + p.Y) / 2));
            raw.Add(p);
            lastPt = p;
            if (tool == Tool.Arrow) UpdateArrowHead(p);
        }

        void UpdateArrowHead(Point tip)
        {
            if (arrowHead == null) return;
            double need = Math.Max(size * 3, 18);
            Point from = raw[0];
            for (int i = raw.Count - 1; i >= 0; i--)
            {
                if ((tip - raw[i]).Length >= need)
                {
                    from = raw[i];
                    break;
                }
            }
            Vector d = tip - from;
            if (d.Length < 2)
            {
                arrowHead.Data = null;
                return;
            }
            d.Normalize();
            double len = Math.Max(size * 3.2, 16);
            Vector back = -d;
            Point a = tip + Rotate(back, 28) * len;
            Point b = tip + Rotate(back, -28) * len;
            var fig = new PathFigure { StartPoint = a, IsClosed = false, IsFilled = false };
            fig.Segments.Add(new LineSegment(tip, true));
            fig.Segments.Add(new LineSegment(b, true));
            var geo = new PathGeometry();
            geo.Figures.Add(fig);
            arrowHead.Data = geo;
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
                shapePath.Data = new LineGeometry(startPt, startPt + d);
                return;
            }
            if (shift)
            {
                double m = Math.Max(Math.Abs(d.X), Math.Abs(d.Y));
                d = new Vector(Math.Sign(d.X) * m, Math.Sign(d.Y) * m);
            }
            var r = new Rect(startPt, startPt + d);
            if (tool == Tool.Rect) shapePath.Data = new RectangleGeometry(r, 3, 3);
            else shapePath.Data = new EllipseGeometry(r);
        }

        // ------------------------------------------------------------------ eraser

        void EraseAlong(Point p)
        {
            double r = BrushDiameter() / 2;
            Vector d = p - lastPt;
            int steps = Math.Max(1, (int)Math.Ceiling(d.Length / Math.Max(2, r * 0.5)));
            for (int i = 1; i <= steps; i++) EraseCircle(lastPt + d * (i / (double)steps), r);
            lastPt = p;
        }

        void EraseCircle(Point c, double r)
        {
            var hits = new List<UIElement>();
            VisualTreeHelper.HitTest(ink, null, delegate(HitTestResult res)
            {
                UIElement top = TopLevel(res.VisualHit);
                if (top != null && !hits.Contains(top)) hits.Add(top);
                return HitTestResultBehavior.Continue;
            }, new GeometryHitTestParameters(new EllipseGeometry(c, r, r)));
            foreach (UIElement el in hits)
            {
                if (el == textEditor) continue;
                int idx = ink.Children.IndexOf(el);
                if (idx < 0) continue;
                ink.Children.RemoveAt(idx);
                eraseStep.Removed.Add(new KeyValuePair<int, UIElement>(idx, el));
            }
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

        void StartText(Point p)
        {
            double fs = TextFontSize();
            textEditor = new TextBox
            {
                Foreground = new SolidColorBrush(color),
                CaretBrush = new SolidColorBrush(color),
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
            Canvas.SetLeft(textEditor, p.X - 6);
            Canvas.SetTop(textEditor, p.Y - fs * 0.75);
            textEditor.PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Escape || (e.Key == Key.Enter && !ShiftDown()))
                {
                    e.Handled = true;
                    CommitText();
                }
            };
            ink.Children.Add(textEditor);
            var box = textEditor;
            Dispatcher.BeginInvoke(new Action(delegate
            {
                box.Focus();
                Keyboard.Focus(box);
            }), DispatcherPriority.Input);
        }

        void CommitText()
        {
            if (textEditor == null) return;
            TextBox box = textEditor;
            textEditor = null;
            double x = GetLeft(box), y = GetTop(box);
            ink.Children.Remove(box);
            Keyboard.Focus(this);
            if (string.IsNullOrWhiteSpace(box.Text)) return;
            var block = new TextBlock
            {
                Text = box.Text,
                Foreground = box.Foreground,
                FontSize = box.FontSize,
                FontWeight = box.FontWeight,
                FontFamily = box.FontFamily
            };
            // TextBox content offset: border 1 + padding 2 + internal margin 2
            Canvas.SetLeft(block, x + 5);
            Canvas.SetTop(block, y + 3);
            ink.Children.Add(block);
            var step = new UndoStep();
            step.Added.Add(block);
            PushUndo(step);
        }

        // ------------------------------------------------------------------ undo / redo

        void PushUndo(UndoStep step)
        {
            undo.Add(step);
            redo.Clear();
        }

        void Undo()
        {
            CommitText();
            if (undo.Count == 0) return;
            UndoStep s = undo[undo.Count - 1];
            undo.RemoveAt(undo.Count - 1);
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
            if (redo.Count == 0) return;
            UndoStep s = redo[redo.Count - 1];
            redo.RemoveAt(redo.Count - 1);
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
            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            bool handled = true;
            if (ctrl)
            {
                switch (k)
                {
                    case Key.Z: if (ShiftDown()) Redo(); else Undo(); break;
                    case Key.Y: Redo(); break;
                    case Key.S: Capture(true, ShiftDown()); break;
                    case Key.C: Capture(false, ShiftDown()); break;
                    default: handled = false; break;
                }
            }
            else
            {
                switch (k)
                {
                    case Key.Escape: CloseOverlay(); break;
                    case Key.P: SelectTool(Tool.Pen); break;
                    case Key.M: SelectTool(Tool.Marker); break;
                    case Key.N: SelectTool(Tool.Neon); break;
                    case Key.A: SelectTool(Tool.Arrow); break;
                    case Key.B: SelectTool(Tool.Blur); break;
                    case Key.L: SelectTool(Tool.Line); break;
                    case Key.R: SelectTool(Tool.Rect); break;
                    case Key.O: SelectTool(Tool.Ellipse); break;
                    case Key.T: SelectTool(Tool.Text); break;
                    case Key.E: SelectTool(Tool.Eraser); break;
                    case Key.F: Pin(); break;
                    case Key.Delete: ClearAll(); break;
                    case Key.OemOpenBrackets: SetSize(size - Math.Max(1, Math.Round(size * 0.1))); break;
                    case Key.OemCloseBrackets: SetSize(size + Math.Max(1, Math.Round(size * 0.1))); break;
                    default:
                        if (k >= Key.D0 && k <= Key.D9)
                        {
                            int n = k - Key.D0;
                            SetColor(Palette[n == 0 ? 9 : n - 1], false);
                        }
                        else handled = false;
                        break;
                }
            }
            if (handled) e.Handled = true;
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
            Drawing.Rectangle area = allScreens
                ? Forms.SystemInformation.VirtualScreen
                : Forms.Screen.FromPoint(Forms.Cursor.Position).Bounds;
            picker.Visibility = Visibility.Collapsed;
            toolbar.Visibility = Visibility.Hidden;
            cursorRing.Visibility = Visibility.Collapsed;
            toast.Visibility = Visibility.Collapsed;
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
                capturing = false;
                lastCaptureMessage = msg;
                if (!pinned) toolbar.Visibility = Visibility.Visible;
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

        // ------------------------------------------------------------------ blur brush

        double BlurThickness()
        {
            return size * 3 + 8;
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
            StartText(new Point(x0, y0 + tools.Length * 60 + 20));
            textEditor.Text = "add_painter self-test";
            CommitText();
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
            SelectTool(Tool.Pen);
            selfTestFile = file;
            Capture(true, false);
            var wait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            wait.Tick += delegate
            {
                wait.Stop();
                System.IO.File.WriteAllText(file + ".txt",
                    "elements=" + before + " afterEraseUndo=" + after + " capture=" + lastCaptureMessage);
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
                CloseOverlay();
                done();
            };
            wait.Start();
        }

        sealed class NullHost : ISettingsHost
        {
            public string ChangeHotkey(string text) { return null; }
            public void SuspendHotkey() { }
            public void ResumeHotkey() { }
            public bool Autostart { get { return true; } set { } }
            public void StartDrawing() { }
            public void OpenScreenshots() { }
            public void Exit() { }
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

        static bool ignoreShift; // self-test: a Shift held elsewhere must not change the shapes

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
