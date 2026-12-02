using System;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace AddPainter
{
    /// <summary>
    /// Makes a slider draggable from any point of its track: pressing anywhere jumps the thumb there and keeps
    /// following the mouse until the button is released (the stock slider only jumps, and then needs a second
    /// press exactly on the thumb to drag).
    /// </summary>
    static class SliderDrag
    {
        public static void Attach(Slider s)
        {
            bool dragging = false;
            s.PreviewMouseLeftButtonDown += delegate(object o, MouseButtonEventArgs e)
            {
                if (!s.IsEnabled || !SetFromMouse(s, e)) return;
                dragging = s.CaptureMouse();
                e.Handled = true;
            };
            s.PreviewMouseMove += delegate(object o, MouseEventArgs e)
            {
                if (!dragging) return;
                if (e.LeftButton != MouseButtonState.Pressed)
                {
                    dragging = false;
                    s.ReleaseMouseCapture();
                    return;
                }
                SetFromMouse(s, e);
                e.Handled = true;
            };
            s.PreviewMouseLeftButtonUp += delegate(object o, MouseButtonEventArgs e)
            {
                if (!dragging) return;
                dragging = false;
                s.ReleaseMouseCapture();
                e.Handled = true;
            };
            s.LostMouseCapture += delegate { dragging = false; };
        }

        static bool SetFromMouse(Slider s, MouseEventArgs e)
        {
            var track = s.Template == null ? null : s.Template.FindName("PART_Track", s) as Track;
            if (track == null || track.ActualWidth <= 0) return false;
            double v = track.ValueFromPoint(e.GetPosition(track));
            if (double.IsNaN(v)) return false;
            s.Value = Math.Max(s.Minimum, Math.Min(s.Maximum, v));
            return true;
        }
    }
}
