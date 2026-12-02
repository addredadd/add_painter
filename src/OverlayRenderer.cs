using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace AddPainter
{
    /// <summary>One thing to draw in the recording: what it is, plus the snapshot a blur stroke paints with.</summary>
    public sealed class LayerItem
    {
        public InkItem Item;
        public Brush BlurStroke; // frozen, so it can cross threads
        public Geometry Mask;    // frozen eraser mask (the element's Clip), or null
    }

    /// <summary>
    /// Renders the drawing layer for the recording on its own thread. WPF renders bitmaps in software, and the glow
    /// and blur effects make that cost 10–20 ms a frame; on the UI thread that made the brush and cursor stutter.
    /// The UI thread only hands over the list of items; the elements are rebuilt here from them (and kept while
    /// they stay in the list), rendered over the recorded monitor and passed to the recorder.
    /// </summary>
    public sealed class OverlayRenderer : IDisposable
    {
        readonly ScreenRecorder recorder;
        readonly Thread thread;
        readonly ManualResetEvent ready = new ManualResetEvent(false);
        Dispatcher dispatcher;
        volatile bool busy;

        Canvas root;
        Dictionary<InkItem, UIElement> built = new Dictionary<InkItem, UIElement>();
        RenderTargetBitmap rtb;
        byte[] spare;

        public long Count, TotalMs, MaxMs;
        public string Error;

        public OverlayRenderer(ScreenRecorder recorder)
        {
            this.recorder = recorder;
            thread = new Thread(Run) { IsBackground = true, Name = "add_painter overlay renderer" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            ready.WaitOne(5000);
        }

        void Run()
        {
            dispatcher = Dispatcher.CurrentDispatcher;
            root = new Canvas();
            ready.Set();
            Dispatcher.Run();
        }

        /// <summary>A frame is being rendered; the UI thread waits for it instead of piling up work.</summary>
        public bool Busy
        {
            get { return busy; }
        }

        /// <summary>
        /// Renders the items (in drawing order) over <paramref name="local"/> (the recorded monitor in layer DIPs,
        /// <paramref name="w"/>×<paramref name="h"/> pixels) and hands the result to the recorder. Null or empty clears it.
        /// </summary>
        public void Submit(List<LayerItem> items, Rect local, int w, int h, double scale)
        {
            if (dispatcher == null) return;
            busy = true;
            dispatcher.BeginInvoke(new Action(delegate
            {
                try
                {
                    byte[] px = Render(items, local, w, h, scale, spare);
                    spare = recorder.SwapOverlay(px);
                }
                catch (Exception ex)
                {
                    Error = ex.Message;
                }
                finally
                {
                    busy = false;
                }
            }));
        }

        /// <summary>Same as a submitted frame, but returned instead of recorded (self-test).</summary>
        public byte[] RenderNow(List<LayerItem> items, Rect local, int w, int h, double scale)
        {
            byte[] result = null;
            dispatcher.Invoke(new Action(delegate { result = Render(items, local, w, h, scale, null); }));
            return result;
        }

        byte[] Render(List<LayerItem> items, Rect local, int w, int h, double scale, byte[] reuse)
        {
            if (items == null || items.Count == 0)
            {
                built.Clear();
                root.Children.Clear();
                return null;
            }
            var sw = Stopwatch.StartNew();

            // Keep the elements of items that are still there, build the new ones.
            var next = new Dictionary<InkItem, UIElement>();
            var order = new List<UIElement>(items.Count);
            foreach (LayerItem li in items)
            {
                UIElement el;
                if (!built.TryGetValue(li.Item, out el) && !next.TryGetValue(li.Item, out el))
                    el = OverlayWindow.BuildItem(li.Item, li.BlurStroke, false); // the mask comes ready-made below
                if (el == null) continue;
                if (el.Clip != li.Mask) el.Clip = li.Mask;
                next[li.Item] = el;
                order.Add(el);
            }
            built = next;
            bool same = order.Count == root.Children.Count;
            for (int i = 0; same && i < order.Count; i++) same = root.Children[i] == order[i];
            if (!same)
            {
                root.Children.Clear();
                foreach (UIElement el in order) root.Children.Add(el);
            }

            // Shift the layer so the recorded monitor lands at 0,0 of a monitor-sized bitmap.
            var shift = root.RenderTransform as TranslateTransform;
            if (shift == null || shift.X != -local.X || shift.Y != -local.Y) root.RenderTransform = new TranslateTransform(-local.X, -local.Y);
            root.Measure(new Size(local.Right, local.Bottom));
            root.Arrange(new Rect(0, 0, local.Right, local.Bottom));
            root.UpdateLayout();

            if (rtb == null || rtb.PixelWidth != w || rtb.PixelHeight != h)
                rtb = new RenderTargetBitmap(w, h, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            else
                rtb.Clear();
            rtb.Render(root);
            byte[] px = reuse != null && reuse.Length == w * h * 4 ? reuse : new byte[w * h * 4];
            rtb.CopyPixels(px, w * 4, 0);

            long ms = sw.ElapsedMilliseconds;
            Count++;
            TotalMs += ms;
            MaxMs = Math.Max(MaxMs, ms);
            return px;
        }

        public void Dispose()
        {
            if (dispatcher == null) return;
            try
            {
                dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
                thread.Join(2000);
            }
            catch
            {
            }
            dispatcher = null;
        }
    }
}
