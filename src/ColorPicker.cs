using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace AddPainter
{
    /// <summary>HSV color picker: saturation/value square, hue bar and a hex field.</summary>
    public sealed class ColorPicker : Border
    {
        const double Size = 170;

        public event Action<Color> ColorChanged;

        double hue, sat = 1, val = 1;
        readonly Rectangle svBase;
        readonly Ellipse svMark;
        readonly Border hueMark;
        readonly Border preview;
        readonly TextBox hex;
        bool updatingHex;

        public ColorPicker()
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF5, 0x26, 0x26, 0x24));
            CornerRadius = new CornerRadius(12);
            Padding = new Thickness(10);
            Effect = new DropShadowEffect { ShadowDepth = 0, BlurRadius = 16, Opacity = 0.5 };

            // Saturation / value square
            var sv = new Grid { Width = Size, Height = Size, Cursor = Cursors.Cross, Background = Brushes.Transparent };
            sv.Clip = new RectangleGeometry(new Rect(0, 0, Size, Size), 6, 6);
            svBase = new Rectangle { Fill = Brushes.Red };
            sv.Children.Add(svBase);
            sv.Children.Add(new Rectangle { Fill = new LinearGradientBrush(Colors.White, Color.FromArgb(0, 255, 255, 255), 0) });
            sv.Children.Add(new Rectangle { Fill = new LinearGradientBrush(Color.FromArgb(0, 0, 0, 0), Colors.Black, 90) });
            var svCanvas = new Canvas { IsHitTestVisible = false };
            svMark = new Ellipse
            {
                Width = 14, Height = 14, Stroke = Brushes.White, StrokeThickness = 2,
                Effect = new DropShadowEffect { ShadowDepth = 0, BlurRadius = 3, Opacity = 0.9 }
            };
            svCanvas.Children.Add(svMark);
            sv.Children.Add(svCanvas);
            HookDrag(sv, delegate(Point p)
            {
                sat = Clamp01(p.X / Size);
                val = 1 - Clamp01(p.Y / Size);
                UpdateVisuals();
                Fire();
            });

            // Hue bar
            var hueBar = new Grid { Width = 18, Height = Size, Margin = new Thickness(10, 0, 0, 0), Cursor = Cursors.Hand, Background = Brushes.Transparent };
            var hueBrush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            for (int i = 0; i <= 6; i++) hueBrush.GradientStops.Add(new GradientStop(HsvToRgb(i * 60 % 360, 1, 1), i / 6.0));
            hueBar.Children.Add(new Rectangle { Fill = hueBrush, RadiusX = 5, RadiusY = 5 });
            var hueCanvas = new Canvas { IsHitTestVisible = false };
            hueMark = new Border
            {
                Width = 24, Height = 6, CornerRadius = new CornerRadius(3), BorderBrush = Brushes.White, BorderThickness = new Thickness(2),
                Effect = new DropShadowEffect { ShadowDepth = 0, BlurRadius = 3, Opacity = 0.9 }
            };
            Canvas.SetLeft(hueMark, -3);
            hueCanvas.Children.Add(hueMark);
            hueBar.Children.Add(hueCanvas);
            HookDrag(hueBar, delegate(Point p)
            {
                hue = Clamp01(p.Y / Size) * 359.999;
                UpdateVisuals();
                Fire();
            });

            var top = new StackPanel { Orientation = Orientation.Horizontal };
            top.Children.Add(sv);
            top.Children.Add(hueBar);

            preview = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(14), BorderBrush = Brushes.White, BorderThickness = new Thickness(2) };
            hex = new TextBox
            {
                Width = 90, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(Color.FromArgb(0x40, 0, 0, 0)), Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF)), CaretBrush = Brushes.White,
                FontFamily = AppFonts.Ui, FontWeight = FontWeights.Medium, FontSize = 13, Padding = new Thickness(4, 2, 4, 2)
            };
            hex.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Enter) { ApplyHex(); e.Handled = true; }
            };
            hex.LostKeyboardFocus += delegate { ApplyHex(); };

            var bottom = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
            bottom.Children.Add(preview);
            bottom.Children.Add(hex);

            var stack = new StackPanel();
            stack.Children.Add(top);
            stack.Children.Add(bottom);
            Child = stack;
            UpdateVisuals();
        }

        public Color Color
        {
            get { return HsvToRgb(hue, sat, val); }
        }

        /// <summary>Sets the color without raising ColorChanged.</summary>
        public void SetColor(Color c)
        {
            RgbToHsv(c, out hue, out sat, out val);
            UpdateVisuals();
        }

        void ApplyHex()
        {
            if (updatingHex) return;
            try
            {
                string t = hex.Text.Trim();
                if (!t.StartsWith("#")) t = "#" + t;
                var c = (Color)ColorConverter.ConvertFromString(t);
                c.A = 255;
                SetColor(c);
                Fire();
            }
            catch
            {
                UpdateVisuals();
            }
        }

        void Fire()
        {
            var handler = ColorChanged;
            if (handler != null) handler(Color);
        }

        void UpdateVisuals()
        {
            svBase.Fill = new SolidColorBrush(HsvToRgb(hue, 1, 1));
            Canvas.SetLeft(svMark, sat * Size - 7);
            Canvas.SetTop(svMark, (1 - val) * Size - 7);
            Canvas.SetTop(hueMark, hue / 360.0 * Size - 3);
            Color c = Color;
            preview.Background = new SolidColorBrush(c);
            updatingHex = true;
            hex.Text = string.Format("#{0:X2}{1:X2}{2:X2}", c.R, c.G, c.B);
            updatingHex = false;
        }

        static void HookDrag(FrameworkElement el, Action<Point> onPoint)
        {
            el.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                el.CaptureMouse();
                onPoint(e.GetPosition(el));
                e.Handled = true;
            };
            el.MouseMove += delegate(object s, MouseEventArgs e)
            {
                if (el.IsMouseCaptured) onPoint(e.GetPosition(el));
            };
            el.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                if (el.IsMouseCaptured) el.ReleaseMouseCapture();
                e.Handled = true;
            };
        }

        static double Clamp01(double v)
        {
            return v < 0 ? 0 : (v > 1 ? 1 : v);
        }

        public static Color HsvToRgb(double h, double s, double v)
        {
            h = ((h % 360) + 360) % 360;
            double c = v * s;
            double x = c * (1 - Math.Abs((h / 60) % 2 - 1));
            double m = v - c;
            double r, g, b;
            if (h < 60) { r = c; g = x; b = 0; }
            else if (h < 120) { r = x; g = c; b = 0; }
            else if (h < 180) { r = 0; g = c; b = x; }
            else if (h < 240) { r = 0; g = x; b = c; }
            else if (h < 300) { r = x; g = 0; b = c; }
            else { r = c; g = 0; b = x; }
            return Color.FromRgb((byte)Math.Round((r + m) * 255), (byte)Math.Round((g + m) * 255), (byte)Math.Round((b + m) * 255));
        }

        public static void RgbToHsv(Color c, out double h, out double s, out double v)
        {
            double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
            double d = max - min;
            if (d == 0) h = 0;
            else if (max == r) h = 60 * (((g - b) / d) % 6);
            else if (max == g) h = 60 * ((b - r) / d + 2);
            else h = 60 * ((r - g) / d + 4);
            if (h < 0) h += 360;
            s = max == 0 ? 0 : d / max;
            v = max;
        }
    }
}
