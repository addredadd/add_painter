using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Drawing = System.Drawing;

namespace AddPainter
{
    /// <summary>
    /// Records one monitor to MP4 (H.264 video at 30 fps + AAC audio) with Media Foundation.
    /// Audio is a mix of the desktop sound (WASAPI loopback) and the microphone; each can be switched on and off
    /// while recording. The drawing is composited from a bitmap supplied by the overlay, so the overlay window itself
    /// (toolbar, palette) can be excluded from capture.
    /// </summary>
    public sealed class ScreenRecorder
    {
        public const int Fps = 30;
        const long FrameTicks = 10000000L / Fps;
        const int Rate = 48000;
        const int MixLagFrames = Rate / 10; // the mixer runs 100 ms behind the clock so every device has delivered its data

        public readonly string FilePath;
        public readonly Drawing.Rectangle Area;

        readonly Stopwatch clock = new Stopwatch();
        readonly object writerLock = new object();
        readonly object overlayLock = new object();
        readonly object sourceLock = new object();
        readonly ManualResetEvent ready = new ManualResetEvent(false);

        IMFSinkWriter writer;
        int videoStream, audioStream;
        Thread videoThread, audioThread;
        volatile bool stopping;
        Exception startError, runError;
        long audioWritten;
        long framesWritten;

        byte[] overlay;

        /// <summary>
        /// Capture layered windows too (BitBlt CAPTUREBLT). It makes the mouse cursor flicker and stutter,
        /// so it is only used when the overlay could not be hidden from capture and has to be filmed as it is.
        /// </summary>
        public volatile bool CaptureLayered;
        AudioSource mic, desktop;

        /// <summary>Draw a ring where the mouse is when the cursor is hidden (the overlay hides it while drawing).</summary>
        public volatile bool HiddenCursorRing;

        ScreenRecorder(string path, Drawing.Rectangle area)
        {
            FilePath = path;
            // H.264 needs even dimensions.
            Area = new Drawing.Rectangle(area.X, area.Y, area.Width & ~1, area.Height & ~1);
        }

        /// <summary>Starts recording; throws if Media Foundation could not set up the file.</summary>
        public static ScreenRecorder Start(string path, Drawing.Rectangle area, bool micOn, bool desktopOn)
        {
            var r = new ScreenRecorder(path, area);
            r.videoThread = new Thread(r.VideoMain) { IsBackground = true, Name = "add_painter video" };
            r.videoThread.SetApartmentState(ApartmentState.MTA);
            r.videoThread.Start();
            if (!r.ready.WaitOne(15000)) throw new TimeoutException("Media Foundation не ответил");
            if (r.startError != null) throw r.startError;
            r.Mic = micOn;
            r.DesktopAudio = desktopOn;
            r.audioThread = new Thread(r.AudioMain) { IsBackground = true, Name = "add_painter audio mix" };
            r.audioThread.Start();
            return r;
        }

        public TimeSpan Elapsed
        {
            get { return clock.Elapsed; }
        }

        public long FramesWritten
        {
            get { return Interlocked.Read(ref framesWritten); }
        }

        public bool Mic
        {
            get { return mic != null; }
            set { SetSource(ref mic, value, false); }
        }

        public bool DesktopAudio
        {
            get { return desktop != null; }
            set { SetSource(ref desktop, value, true); }
        }

        public string MicError
        {
            get { AudioSource s = mic; return s == null ? null : s.Error; }
        }

        public string DesktopError
        {
            get { AudioSource s = desktop; return s == null ? null : s.Error; }
        }

        void SetSource(ref AudioSource field, bool on, bool loopback)
        {
            AudioSource old = null;
            lock (sourceLock)
            {
                if (on == (field != null)) return;
                if (on)
                {
                    var s = new AudioSource(loopback);
                    // A source switched on mid-recording starts "now", but the mixer runs behind the clock: pad the gap.
                    long now = (long)(clock.Elapsed.TotalSeconds * Rate);
                    s.PadSilence((int)Math.Max(0, Math.Min(Rate, now - Interlocked.Read(ref audioWritten))));
                    s.Start();
                    field = s;
                }
                else
                {
                    old = field;
                    field = null;
                }
            }
            if (old != null) old.Stop();
        }

        /// <summary>
        /// Hands over the drawing layer (premultiplied BGRA, Area size) and returns the previous buffer for reuse.
        /// Pass null when there is nothing to draw.
        /// </summary>
        public byte[] SwapOverlay(byte[] pixels)
        {
            lock (overlayLock)
            {
                byte[] old = overlay;
                overlay = pixels;
                return old;
            }
        }
        /// <summary>Stops, writes the end of the file and releases everything. Blocks until done.</summary>
        public void Stop()
        {
            stopping = true;
            if (audioThread != null) audioThread.Join();
            videoThread.Join();
            AudioSource m = mic, d = desktop;
            mic = null;
            desktop = null;
            if (m != null) m.Stop();
            if (d != null) d.Stop();
            if (runError != null) throw runError;
        }

        // ------------------------------------------------------------------ writer setup

        void CreateWriter(bool hardware)
        {
            IMFAttributes attrs;
            MF.Check(MF.MFCreateAttributes(out attrs, 1), "MFCreateAttributes");
            Guid hw = MF.READWRITE_ENABLE_HARDWARE_TRANSFORMS;
            attrs.SetUINT32(ref hw, hardware ? 1 : 0);
            try
            {
                MF.Check(MF.MFCreateSinkWriterFromURL(FilePath, IntPtr.Zero, attrs, out writer), "MFCreateSinkWriterFromURL");
            }
            finally
            {
                MF.Release(attrs);
            }

            int w = Area.Width, h = Area.Height;
            int bitrate = (int)Math.Max(3000000, Math.Min(24000000, (long)w * h * Fps / 8));

            IMFMediaType t;
            MF.Check(MF.MFCreateMediaType(out t), "MFCreateMediaType");
            MF.Set(t, MF.MT_MAJOR_TYPE, MF.MediaType_Video);
            MF.Set(t, MF.MT_SUBTYPE, MF.VideoFormat_H264);
            MF.Set(t, MF.MT_AVG_BITRATE, bitrate);
            MF.Set(t, MF.MT_INTERLACE_MODE, 2); // progressive
            MF.Set(t, MF.MT_FRAME_SIZE, MF.Pack(w, h));
            MF.Set(t, MF.MT_FRAME_RATE, MF.Pack(Fps, 1));
            MF.Set(t, MF.MT_PIXEL_ASPECT_RATIO, MF.Pack(1, 1));
            MF.Check(writer.AddStream(t, out videoStream), "AddStream video");
            MF.Release(t);

            MF.Check(MF.MFCreateMediaType(out t), "MFCreateMediaType");
            MF.Set(t, MF.MT_MAJOR_TYPE, MF.MediaType_Video);
            MF.Set(t, MF.MT_SUBTYPE, MF.VideoFormat_RGB32);
            MF.Set(t, MF.MT_INTERLACE_MODE, 2);
            MF.Set(t, MF.MT_FRAME_SIZE, MF.Pack(w, h));
            MF.Set(t, MF.MT_FRAME_RATE, MF.Pack(Fps, 1));
            MF.Set(t, MF.MT_PIXEL_ASPECT_RATIO, MF.Pack(1, 1));
            MF.Set(t, MF.MT_DEFAULT_STRIDE, w * 4); // top-down rows
            MF.Check(writer.SetInputMediaType(videoStream, t, null), "SetInputMediaType video");
            MF.Release(t);

            MF.Check(MF.MFCreateMediaType(out t), "MFCreateMediaType");
            MF.Set(t, MF.MT_MAJOR_TYPE, MF.MediaType_Audio);
            MF.Set(t, MF.MT_SUBTYPE, MF.AudioFormat_AAC);
            MF.Set(t, MF.MT_AUDIO_BITS_PER_SAMPLE, 16);
            MF.Set(t, MF.MT_AUDIO_SAMPLES_PER_SECOND, Rate);
            MF.Set(t, MF.MT_AUDIO_NUM_CHANNELS, 2);
            MF.Set(t, MF.MT_AUDIO_AVG_BYTES_PER_SECOND, 24000); // 192 kbit/s
            MF.Check(writer.AddStream(t, out audioStream), "AddStream audio");
            MF.Release(t);

            MF.Check(MF.MFCreateMediaType(out t), "MFCreateMediaType");
            MF.Set(t, MF.MT_MAJOR_TYPE, MF.MediaType_Audio);
            MF.Set(t, MF.MT_SUBTYPE, MF.AudioFormat_PCM);
            MF.Set(t, MF.MT_AUDIO_BITS_PER_SAMPLE, 16);
            MF.Set(t, MF.MT_AUDIO_SAMPLES_PER_SECOND, Rate);
            MF.Set(t, MF.MT_AUDIO_NUM_CHANNELS, 2);
            MF.Set(t, MF.MT_AUDIO_BLOCK_ALIGNMENT, 4);
            MF.Set(t, MF.MT_AUDIO_AVG_BYTES_PER_SECOND, Rate * 4);
            MF.Check(writer.SetInputMediaType(audioStream, t, null), "SetInputMediaType audio");
            MF.Release(t);

            MF.Check(writer.BeginWriting(), "BeginWriting");
        }

        void WriteBuffer(int stream, IMFMediaBuffer buffer, long time, long duration)
        {
            IMFSample sample;
            MF.Check(MF.MFCreateSample(out sample), "MFCreateSample");
            try
            {
                MF.Check(sample.AddBuffer(buffer), "AddBuffer");
                sample.SetSampleTime(time);
                sample.SetSampleDuration(duration);
                lock (writerLock) MF.Check(writer.WriteSample(stream, sample), "WriteSample");
            }
            finally
            {
                MF.Release(sample);
            }
        }

        // ------------------------------------------------------------------ video

        void VideoMain()
        {
            bool mfStarted = false;
            try
            {
                MF.Check(MF.MFStartup(MF.Version, 0), "MFStartup");
                mfStarted = true;
                try
                {
                    CreateWriter(true);
                }
                catch
                {
                    // Some GPU encoders refuse this setup; the software encoder always works.
                    MF.Release(writer);
                    writer = null;
                    try { System.IO.File.Delete(FilePath); }
                    catch { }
                    CreateWriter(false);
                }
            }
            catch (Exception ex)
            {
                startError = ex;
                MF.Release(writer);
                if (mfStarted) MF.MFShutdown();
                ready.Set();
                return;
            }

            MF.timeBeginPeriod(1);
            clock.Start();
            ready.Set();
            try
            {
                CaptureLoop();
            }
            catch (Exception ex)
            {
                runError = ex;
                stopping = true;
            }
            finally
            {
                MF.timeEndPeriod(1);
            }

            if (audioThread != null) audioThread.Join();
            try
            {
                lock (writerLock) MF.Check(writer.DoFinalize(), "Finalize");
            }
            catch (Exception ex)
            {
                if (runError == null) runError = ex;
            }
            MF.Release(writer);
            writer = null;
            MF.MFShutdown();
        }

        unsafe void CaptureLoop()
        {
            int w = Area.Width, h = Area.Height, size = w * h * 4;
            IntPtr screen = NativeMethods.GetDC(IntPtr.Zero);
            IntPtr mem = Gdi.CreateCompatibleDC(screen);
            var bmi = new Gdi.BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf(typeof(Gdi.BITMAPINFOHEADER)), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32
            };
            IntPtr bits;
            IntPtr dib = Gdi.CreateDIBSection(screen, ref bmi, 0, out bits, IntPtr.Zero, 0);
            IntPtr oldBmp = Gdi.SelectObject(mem, dib);
            IntPtr ringPen = Gdi.CreatePen(0, 2, 0xFFFFFF);
            var hotspots = new Dictionary<IntPtr, Gdi.POINT>();
            try
            {
                if (dib == IntPtr.Zero) throw new InvalidOperationException("Не хватило памяти для кадра " + w + "×" + h);
                long next = 0;
                while (!stopping)
                {
                    long due = (long)(clock.Elapsed.TotalSeconds * Fps);
                    if (due < next)
                    {
                        double waitMs = (next / (double)Fps - clock.Elapsed.TotalSeconds) * 1000;
                        Thread.Sleep(Math.Max(1, (int)waitMs));
                        continue;
                    }

                    NativeMethods.BitBlt(mem, 0, 0, w, h, screen, Area.X, Area.Y, NativeMethods.SRCCOPY | (CaptureLayered ? NativeMethods.CAPTUREBLT : 0));
                    DrawCursor(mem, ringPen, hotspots);
                    Gdi.GdiFlush();
                    lock (overlayLock)
                    {
                        if (overlay != null && overlay.Length == size) Blend((uint*)bits, overlay, w * h);
                    }

                    IMFMediaBuffer buffer;
                    MF.Check(MF.MFCreateMemoryBuffer(size, out buffer), "MFCreateMemoryBuffer");
                    try
                    {
                        IntPtr dst;
                        int max, cur;
                        MF.Check(buffer.Lock(out dst, out max, out cur), "Lock");
                        MF.CopyMemory(dst, bits, new IntPtr(size));
                        buffer.Unlock();
                        buffer.SetCurrentLength(size);
                        // Frames missed because the machine was busy repeat the current picture (at most a few),
                        // so the timeline stays at a constant 30 fps.
                        for (long f = Math.Max(next, due - 3); f <= due; f++)
                        {
                            WriteBuffer(videoStream, buffer, f * FrameTicks, FrameTicks);
                            Interlocked.Increment(ref framesWritten);
                        }
                    }
                    finally
                    {
                        MF.Release(buffer);
                    }
                    next = due + 1;
                }
            }
            finally
            {
                Gdi.SelectObject(mem, oldBmp);
                Gdi.DeleteObject(dib);
                Gdi.DeleteObject(ringPen);
                Gdi.DeleteDC(mem);
                NativeMethods.ReleaseDC(IntPtr.Zero, screen);
            }
        }

        void DrawCursor(IntPtr dc, IntPtr ringPen, Dictionary<IntPtr, Gdi.POINT> hotspots)
        {
            var ci = new Gdi.CURSORINFO { cbSize = Marshal.SizeOf(typeof(Gdi.CURSORINFO)) };
            if (!Gdi.GetCursorInfo(ref ci)) return;
            int x = ci.pt.X - Area.X, y = ci.pt.Y - Area.Y;
            if (x < -64 || y < -64 || x > Area.Width + 64 || y > Area.Height + 64) return;
            if ((ci.flags & 1) != 0 && ci.hCursor != IntPtr.Zero)
            {
                Gdi.POINT hs;
                if (!hotspots.TryGetValue(ci.hCursor, out hs))
                {
                    Gdi.ICONINFO ii;
                    if (Gdi.GetIconInfo(ci.hCursor, out ii))
                    {
                        hs.X = ii.xHotspot;
                        hs.Y = ii.yHotspot;
                        if (ii.hbmMask != IntPtr.Zero) Gdi.DeleteObject(ii.hbmMask);
                        if (ii.hbmColor != IntPtr.Zero) Gdi.DeleteObject(ii.hbmColor);
                    }
                    hotspots[ci.hCursor] = hs;
                }
                Gdi.DrawIconEx(dc, x - hs.X, y - hs.Y, ci.hCursor, 0, 0, 0, IntPtr.Zero, 3);
            }
            else if (HiddenCursorRing)
            {
                IntPtr oldPen = Gdi.SelectObject(dc, ringPen);
                IntPtr oldBrush = Gdi.SelectObject(dc, Gdi.GetStockObject(5)); // NULL_BRUSH
                Gdi.Ellipse(dc, x - 7, y - 7, x + 8, y + 8);
                Gdi.SelectObject(dc, oldBrush);
                Gdi.SelectObject(dc, oldPen);
            }
        }

        /// <summary>dst = overlay + dst * (1 - overlayAlpha); overlay is premultiplied BGRA.</summary>
        static unsafe void Blend(uint* dst, byte[] overlay, int count)
        {
            fixed (byte* srcBytes = overlay)
            {
                uint* src = (uint*)srcBytes;
                for (int i = 0; i < count; i++)
                {
                    uint s = src[i];
                    uint a = s >> 24;
                    if (a == 0) continue;
                    if (a == 255)
                    {
                        dst[i] = s;
                        continue;
                    }
                    uint d = dst[i];
                    uint inv = 255 - a;
                    uint b = (s & 0xFF) + (((d & 0xFF) * inv + 127) / 255);
                    uint g = ((s >> 8) & 0xFF) + ((((d >> 8) & 0xFF) * inv + 127) / 255);
                    uint r = ((s >> 16) & 0xFF) + ((((d >> 16) & 0xFF) * inv + 127) / 255);
                    if (b > 255) b = 255;
                    if (g > 255) g = 255;
                    if (r > 255) r = 255;
                    dst[i] = 0xFF000000u | (r << 16) | (g << 8) | b;
                }
            }
        }

        // ------------------------------------------------------------------ audio

        void AudioMain()
        {
            try
            {
                while (!stopping)
                {
                    Thread.Sleep(10);
                    long target = (long)(clock.Elapsed.TotalSeconds * Rate) - MixLagFrames;
                    MixUpTo(target, false);
                }
                // Flush the tail so the sound lasts as long as the picture.
                MixUpTo((long)(clock.Elapsed.TotalSeconds * Rate), true);
            }
            catch (Exception ex)
            {
                if (runError == null) runError = ex;
                stopping = true;
            }
        }

        void MixUpTo(long target, bool final)
        {
            while (true)
            {
                long written = Interlocked.Read(ref audioWritten);
                int n = (int)Math.Min(Rate / 2, target - written);
                if (n <= 0) return;
                var mix = new float[n * 2];
                AudioSource m, d;
                lock (sourceLock)
                {
                    m = mic;
                    d = desktop;
                }
                if (m != null) m.ReadAdd(mix, n, final);
                if (d != null) d.ReadAdd(mix, n, final);

                IMFMediaBuffer buffer;
                MF.Check(MF.MFCreateMemoryBuffer(n * 4, out buffer), "MFCreateMemoryBuffer");
                try
                {
                    IntPtr dst;
                    int max, cur;
                    MF.Check(buffer.Lock(out dst, out max, out cur), "Lock");
                    var pcm = new short[n * 2];
                    for (int i = 0; i < pcm.Length; i++)
                    {
                        float v = mix[i];
                        if (v > 1) v = 1;
                        else if (v < -1) v = -1;
                        pcm[i] = (short)(v * 32767);
                    }
                    Marshal.Copy(pcm, 0, dst, pcm.Length);
                    buffer.Unlock();
                    buffer.SetCurrentLength(n * 4);
                    WriteBuffer(audioStream, buffer, written * 10000000L / Rate, (long)n * 10000000L / Rate);
                }
                finally
                {
                    MF.Release(buffer);
                }
                Interlocked.Add(ref audioWritten, n);
            }
        }

        // ------------------------------------------------------------------ one capture device

        /// <summary>Default speakers (loopback) or default microphone, converted to 48 kHz stereo float.</summary>
        sealed class AudioSource
        {
            readonly bool loopback;
            readonly object qLock = new object();
            float[] queue = new float[Rate * 2 * 4]; // ring buffer, 4 s of stereo
            int qStart, qCount; // in floats
            Thread thread;
            volatile bool stop;
            public volatile string Error;

            // format of the device
            int channels, rate, bits, blockAlign;
            bool isFloat;
            // resampler state
            double pos;
            float prevL, prevR;

            public AudioSource(bool loopback)
            {
                this.loopback = loopback;
            }

            public void Start()
            {
                thread = new Thread(Run) { IsBackground = true, Name = loopback ? "add_painter desktop audio" : "add_painter mic" };
                thread.SetApartmentState(ApartmentState.MTA);
                thread.Start();
            }

            public void Stop()
            {
                stop = true;
                if (thread != null) thread.Join(2000);
            }

            public void PadSilence(int frames)
            {
                lock (qLock)
                {
                    for (int i = 0; i < frames * 2; i++) Push(0);
                }
            }

            /// <summary>Adds up to n frames into mix; a device that is behind (no sound playing) simply contributes silence.</summary>
            public void ReadAdd(float[] mix, int n, bool final)
            {
                lock (qLock)
                {
                    int avail = qCount / 2;
                    // Too much backlog (clock drift, a hiccup): drop the oldest so the sound stays in sync with the picture.
                    if (!final && avail > n + Rate / 4)
                    {
                        int drop = avail - n - Rate / 20;
                        qStart = (qStart + drop * 2) % queue.Length;
                        qCount -= drop * 2;
                        avail -= drop;
                    }
                    int take = Math.Min(avail, n) * 2;
                    for (int i = 0; i < take; i++)
                    {
                        mix[i] += queue[qStart];
                        qStart++;
                        if (qStart == queue.Length) qStart = 0;
                    }
                    qCount -= take;
                }
            }

            void Push(float v)
            {
                if (qCount == queue.Length)
                {
                    qStart = (qStart + 1) % queue.Length;
                    qCount--;
                }
                queue[(qStart + qCount) % queue.Length] = v;
                qCount++;
            }

            void Run()
            {
                while (!stop)
                {
                    try
                    {
                        Capture();
                    }
                    catch (Exception ex)
                    {
                        Error = ex.Message;
                    }
                    // Device unplugged or switched: try again shortly.
                    for (int i = 0; i < 10 && !stop; i++) Thread.Sleep(100);
                }
            }

            void Capture()
            {
                IMMDeviceEnumerator en = null;
                IMMDevice dev = null;
                IAudioClient client = null;
                IAudioCaptureClient cap = null;
                IntPtr fmt = IntPtr.Zero;
                try
                {
                    en = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
                    int hr = en.GetDefaultAudioEndpoint(loopback ? 0 : 1, 0, out dev);
                    if (hr < 0) throw new InvalidOperationException(loopback ? "Нет устройства вывода звука" : "Микрофон не найден");
                    object o;
                    Guid iid = typeof(IAudioClient).GUID;
                    MF.Check(dev.Activate(ref iid, 23, IntPtr.Zero, out o), "Activate");
                    client = (IAudioClient)o;
                    MF.Check(client.GetMixFormat(out fmt), "GetMixFormat");
                    ReadFormat(fmt);
                    hr = client.Initialize(0, loopback ? 0x00020000 : 0, 2000000, 0, fmt, IntPtr.Zero);
                    if (hr == unchecked((int)0x80070005))
                        throw new UnauthorizedAccessException("Windows запретил доступ к микрофону (Параметры → Конфиденциальность → Микрофон)");
                    MF.Check(hr, "IAudioClient.Initialize");
                    Guid ciid = typeof(IAudioCaptureClient).GUID;
                    MF.Check(client.GetService(ref ciid, out o), "GetService");
                    cap = (IAudioCaptureClient)o;
                    MF.Check(client.Start(), "IAudioClient.Start");
                    Error = null;
                    while (!stop)
                    {
                        Thread.Sleep(8);
                        int packet;
                        MF.Check(cap.GetNextPacketSize(out packet), "GetNextPacketSize");
                        while (packet > 0)
                        {
                            IntPtr data;
                            int frames, flags;
                            long devPos, qpc;
                            MF.Check(cap.GetBuffer(out data, out frames, out flags, out devPos, out qpc), "GetBuffer");
                            Convert(data, frames, (flags & 2) != 0);
                            cap.ReleaseBuffer(frames);
                            MF.Check(cap.GetNextPacketSize(out packet), "GetNextPacketSize");
                        }
                    }
                    client.Stop();
                }
                finally
                {
                    if (fmt != IntPtr.Zero) Marshal.FreeCoTaskMem(fmt);
                    MF.Release(cap);
                    MF.Release(client);
                    MF.Release(dev);
                    MF.Release(en);
                }
            }

            void ReadFormat(IntPtr fmt)
            {
                int tag = Marshal.ReadInt16(fmt, 0) & 0xFFFF;
                channels = Marshal.ReadInt16(fmt, 2);
                rate = Marshal.ReadInt32(fmt, 4);
                blockAlign = Marshal.ReadInt16(fmt, 12);
                bits = Marshal.ReadInt16(fmt, 14);
                isFloat = tag == 3;
                if (tag == 0xFFFE)
                {
                    var sub = (Guid)Marshal.PtrToStructure(new IntPtr(fmt.ToInt64() + 24), typeof(Guid));
                    isFloat = sub == MF.AudioFormat_Float;
                }
                pos = 0;
                prevL = prevR = 0;
            }

            unsafe float Sample(byte* p)
            {
                if (isFloat) return bits == 64 ? (float)*(double*)p : *(float*)p;
                switch (bits)
                {
                    case 16: return *(short*)p / 32768f;
                    case 24: return ((p[0] << 8 | p[1] << 16 | p[2] << 24) >> 8) / 8388608f;
                    case 32: return *(int*)p / 2147483648f;
                    case 8: return (p[0] - 128) / 128f;
                    default: return 0;
                }
            }

            unsafe void Convert(IntPtr data, int frames, bool silent)
            {
                if (frames <= 0) return;
                var l = new float[frames];
                var r = new float[frames];
                if (!silent && channels > 0)
                {
                    byte* p = (byte*)data;
                    int bps = bits / 8;
                    for (int i = 0; i < frames; i++)
                    {
                        byte* f = p + i * blockAlign;
                        float a = Sample(f);
                        float b = channels > 1 ? Sample(f + bps) : a;
                        if (channels >= 6)
                        {
                            // 5.1 / 7.1: FL FR FC LFE BL BR ...
                            float c = Sample(f + 2 * bps) * 0.707f;
                            a += c + Sample(f + 4 * bps) * 0.707f;
                            b += c + Sample(f + 5 * bps) * 0.707f;
                        }
                        l[i] = a;
                        r[i] = b;
                    }
                }
                lock (qLock)
                {
                    if (rate == Rate)
                    {
                        for (int i = 0; i < frames; i++)
                        {
                            Push(l[i]);
                            Push(r[i]);
                        }
                        return;
                    }
                    // Linear resampling to 48 kHz; index -1 is the last frame of the previous packet.
                    double step = rate / (double)Rate;
                    while (pos <= frames - 1)
                    {
                        int i = (int)Math.Floor(pos);
                        double t = pos - i;
                        float al = i < 0 ? prevL : l[i], ar = i < 0 ? prevR : r[i];
                        float bl = i + 1 < frames ? l[i + 1] : al, br = i + 1 < frames ? r[i + 1] : ar;
                        Push((float)(al + (bl - al) * t));
                        Push((float)(ar + (br - ar) * t));
                        pos += step;
                    }
                    pos -= frames;
                    prevL = l[frames - 1];
                    prevR = r[frames - 1];
                }
            }
        }
    }
}
