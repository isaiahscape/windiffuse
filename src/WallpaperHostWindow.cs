using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.UI.Dispatching;

namespace DiffuseWindows
{
    internal sealed class WallpaperHostWindow : IDisposable
    {
        private static readonly object ClassLock = new object();
        private static string _registeredClassName;
        private static Win32Interop.WndProcDelegate _staticWndProc;
        // The window procedure is shared by every host, so it looks the host up by handle.
        private static readonly Dictionary<IntPtr, WallpaperHostWindow> Instances = new Dictionary<IntPtr, WallpaperHostWindow>();
        private static Icon _previewIconBig;
        private static Icon _previewIconSmall;

        private readonly DisplayMonitorInfo _monitor;
        private readonly DispatcherQueue _uiDispatcher;
        private readonly Action _onAttached;
        private readonly Action _onPreviewClosed;
        private AppSettings _settings;
        private IntPtr _hwnd;
        private IntPtr _hostParent;
        private bool _attachedToDesktop;
        private bool _previewWindow;

        private Bitmap _pendingAlbumBitmap;
        private bool _hasPendingBitmap;
        private bool _pendingPlaying;
        private double[] _pendingBands;
        private bool _hasPendingBands;
        private float _pendingBpm;
        private float _pendingBpmConfidence;
        private bool _hasPendingBpm;
        private List<LyricsLine> _pendingLyrics;
        private bool _hasPendingLyrics;
        private WallpaperLyricsStyle _pendingLyricsStyle;
        private MediaTimelineSnapshot _pendingTimeline;
        private bool _pendingSettingsDirty = true;
        private volatile bool _globallyPaused;
        private readonly object _stateLock = new object();

        private Thread _renderThread;
        private volatile bool _stopRenderThread;
        private readonly int _currentProcessId;
        private bool _disposed;

        public string AttachmentModeDescription { get; private set; }

        public WallpaperHostWindow(DisplayMonitorInfo monitor, AppSettings settings, DispatcherQueue uiDispatcher, Action onAttached, Action onPreviewClosed)
        {
            _monitor = monitor;
            _settings = settings.Clone();
            _uiDispatcher = uiDispatcher;
            _onAttached = onAttached;
            _onPreviewClosed = onPreviewClosed;
            _currentProcessId = Process.GetCurrentProcess().Id;
            AttachmentModeDescription = "Initializing...";

            EnsureWindowClassRegistered();
            CreateHostHwnd();
            AttachOrConfigureWindow();
            StartRenderThread();
        }

        private static void EnsureWindowClassRegistered()
        {
            lock (ClassLock)
            {
                if (_registeredClassName != null) return;

                _staticWndProc = delegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
                {
                    if (msg == Win32Interop.WM_ERASEBKGND)
                    {
                        return new IntPtr(1);
                    }
                    if (msg == Win32Interop.WM_PAINT)
                    {
                        Win32Interop.ValidateRect(hWnd, IntPtr.Zero);
                        return IntPtr.Zero;
                    }
                    if (msg == Win32Interop.WM_CLOSE)
                    {
                        WallpaperHostWindow host;
                        lock (ClassLock)
                        {
                            Instances.TryGetValue(hWnd, out host);
                        }
                        if (host != null && host.OnCloseRequested())
                        {
                            return IntPtr.Zero;
                        }
                    }
                    return Win32Interop.DefWindowProc(hWnd, msg, wParam, lParam);
                };

                string clsName = "DiffuseWallpaperHost_" + Guid.NewGuid().ToString("N");
                var wc = new Win32Interop.WNDCLASSEX
                {
                    cbSize = (uint)Marshal.SizeOf(typeof(Win32Interop.WNDCLASSEX)),
                    style = 0,
                    lpfnWndProc = _staticWndProc,
                    hInstance = Win32Interop.GetModuleHandle(null),
                    lpszClassName = clsName
                };
                Win32Interop.RegisterClassEx(ref wc);
                _registeredClassName = clsName;
            }
        }

        private void CreateHostHwnd()
        {
            Rectangle bounds = _monitor.Bounds;
            // A preview window starts hidden and is shown once it has its frame and size, so it
            // does not flash up as a bare full-screen rectangle first.
            bool startVisible = _settings.AttachToDesktop;
            uint style = Win32Interop.WS_POPUP | Win32Interop.WS_CLIPSIBLINGS | Win32Interop.WS_CLIPCHILDREN;
            if (startVisible) style |= Win32Interop.WS_VISIBLE;
            int exStyle = Win32Interop.WS_EX_TOOLWINDOW | Win32Interop.WS_EX_NOACTIVATE;

            _hwnd = Win32Interop.CreateWindowEx(
                exStyle,
                _registeredClassName,
                "Diffuse Wallpaper",
                style,
                bounds.Left,
                bounds.Top,
                Math.Max(1, bounds.Width),
                Math.Max(1, bounds.Height),
                IntPtr.Zero,
                IntPtr.Zero,
                Win32Interop.GetModuleHandle(null),
                IntPtr.Zero
            );

            if (_hwnd == IntPtr.Zero)
            {
                throw new InvalidOperationException("CreateWindowEx failed for WallpaperHostWindow.");
            }

            lock (ClassLock)
            {
                Instances[_hwnd] = this;
            }

            if (startVisible)
            {
                // Ensure DWM creates the window surface before SetParent moves it into Progman/WorkerW.
                Win32Interop.ShowWindow(_hwnd, 8);
            }
        }

        public void AttachOrConfigureWindow()
        {
            if (_hwnd == IntPtr.Zero) return;

            byte opacity = (byte)_settings.WallpaperOpacity;
            if (_settings.AttachToDesktop)
            {
                if (_previewWindow)
                {
                    // Take the preview window's frame and taskbar button off again before it
                    // becomes a child of the desktop.
                    long style = Win32Interop.GetWindowLongPtr(_hwnd, Win32Interop.GWL_STYLE).ToInt64();
                    style = (style & ~((long)Win32Interop.WS_OVERLAPPEDWINDOW)) | Win32Interop.WS_POPUP;
                    Win32Interop.SetWindowLongPtr(_hwnd, Win32Interop.GWL_STYLE, new IntPtr(style));

                    long exStyle = Win32Interop.GetWindowLongPtr(_hwnd, Win32Interop.GWL_EXSTYLE).ToInt64();
                    exStyle = (exStyle & ~((long)Win32Interop.WS_EX_APPWINDOW)) | Win32Interop.WS_EX_TOOLWINDOW | Win32Interop.WS_EX_NOACTIVATE;
                    Win32Interop.SetWindowLongPtr(_hwnd, Win32Interop.GWL_EXSTYLE, new IntPtr(exStyle));
                }

                DesktopWallpaperHost.AttachResult res = DesktopWallpaperHost.Attach(_hwnd, _monitor.Bounds, opacity);
                _attachedToDesktop = res.Attached;
                _hostParent = res.HostParent;
                _previewWindow = false;
                AttachmentModeDescription = res.ModeDescription;
            }
            else
            {
                DesktopWallpaperHost.Detach(_hwnd, _hostParent);
                _attachedToDesktop = false;
                _hostParent = IntPtr.Zero;

                ConfigurePreviewWindow();
                DesktopWallpaperHost.ApplyOpacity(_hwnd, opacity, IntPtr.Zero);
                AttachmentModeDescription = "Preview Window";
            }
        }

        /// <summary>
        /// With "Attach behind desktop icons" off the wallpaper runs in an ordinary window: title
        /// bar, resizable, on the taskbar, and closable. Closing it goes back to the desktop.
        /// </summary>
        private void ConfigurePreviewWindow()
        {
            bool firstTime = !_previewWindow;
            _previewWindow = true;

            long style = Win32Interop.GetWindowLongPtr(_hwnd, Win32Interop.GWL_STYLE).ToInt64();
            style = (style & ~((long)Win32Interop.WS_CHILD | (long)Win32Interop.WS_POPUP))
                | Win32Interop.WS_OVERLAPPEDWINDOW | Win32Interop.WS_CLIPSIBLINGS | Win32Interop.WS_CLIPCHILDREN;
            Win32Interop.SetWindowLongPtr(_hwnd, Win32Interop.GWL_STYLE, new IntPtr(style));

            long exStyle = Win32Interop.GetWindowLongPtr(_hwnd, Win32Interop.GWL_EXSTYLE).ToInt64();
            exStyle = (exStyle & ~((long)Win32Interop.WS_EX_TRANSPARENT | Win32Interop.WS_EX_TOOLWINDOW | Win32Interop.WS_EX_NOACTIVATE))
                | Win32Interop.WS_EX_APPWINDOW;
            Win32Interop.SetWindowLongPtr(_hwnd, Win32Interop.GWL_EXSTYLE, new IntPtr(exStyle));

            if (!firstTime)
            {
                // Already a preview window (the Re-attach button): bring it back into view where
                // the user left it instead of re-centering it.
                if (Win32Interop.IsIconic(_hwnd))
                {
                    Win32Interop.ShowWindow(_hwnd, Win32Interop.SW_SHOWNOACTIVATE);
                }
                Win32Interop.SetWindowPos(
                    _hwnd,
                    Win32Interop.HWND_TOP,
                    0, 0, 0, 0,
                    Win32Interop.SWP_NOMOVE | Win32Interop.SWP_NOSIZE | Win32Interop.SWP_NOACTIVATE | Win32Interop.SWP_FRAMECHANGED | Win32Interop.SWP_SHOWWINDOW
                );
                return;
            }

            Win32Interop.SetWindowText(_hwnd, "Diffuse Preview");

            EnsurePreviewIcons();
            if (_previewIconBig != null && _previewIconSmall != null)
            {
                Win32Interop.SendMessage(_hwnd, Win32Interop.WM_SETICON, new IntPtr(Win32Interop.ICON_BIG), _previewIconBig.Handle);
                Win32Interop.SendMessage(_hwnd, Win32Interop.WM_SETICON, new IntPtr(Win32Interop.ICON_SMALL), _previewIconSmall.Handle);
            }

            try
            {
                // Win32 title bars stay light unless asked, even when Windows is in dark mode.
                int dark = Microsoft.UI.Xaml.Application.Current.RequestedTheme == Microsoft.UI.Xaml.ApplicationTheme.Dark ? 1 : 0;
                Win32Interop.DwmSetWindowAttribute(_hwnd, Win32Interop.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            }
            catch
            {
            }

            uint dpi = Win32Interop.GetDpiForWindow(_hwnd);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;
            Rectangle work = _monitor.WorkingArea;
            int w = Math.Min((int)(960 * scale), Math.Max(320, work.Width - 120));
            int h = Math.Min((int)(600 * scale), Math.Max(240, work.Height - 100));
            int x = work.Left + (work.Width - w) / 2;
            int y = work.Top + (work.Height - h) / 2;

            // Not activated: taking focus would dismiss the settings flyout the switch lives in.
            Win32Interop.SetWindowPos(
                _hwnd,
                Win32Interop.HWND_TOP,
                x, y, w, h,
                Win32Interop.SWP_NOACTIVATE | Win32Interop.SWP_FRAMECHANGED | Win32Interop.SWP_SHOWWINDOW
            );
        }

        /// <summary>
        /// The exe carries no icon resource, so the title bar and taskbar icon come from the icon
        /// file shipped in assets. Kept for the life of the process: the window only borrows the handles.
        /// </summary>
        private static void EnsurePreviewIcons()
        {
            if (_previewIconBig != null) return;
            try
            {
                string path = System.IO.Path.Combine(AssetPaths.AssetsRoot, "diffuse.ico");
                if (System.IO.File.Exists(path))
                {
                    _previewIconSmall = new Icon(path, 16, 16);
                    _previewIconBig = new Icon(path, 32, 32);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("Loading the preview window icon failed", ex);
            }
        }

        /// <summary>
        /// Runs on the UI thread from the window procedure. Returns true when the close was
        /// handled, so the window is not destroyed under the render thread.
        /// </summary>
        private bool OnCloseRequested()
        {
            if (!_previewWindow) return false;

            // Deferred: the handler rebuilds the hosts, which destroys this window, and that
            // must not happen while its own WM_CLOSE is still being processed.
            if (_uiDispatcher != null && _onPreviewClosed != null)
            {
                _uiDispatcher.TryEnqueue(delegate
                {
                    if (!_disposed) _onPreviewClosed();
                });
            }
            return true;
        }

        public void SetGloballyPaused(bool paused)
        {
            _globallyPaused = paused;
        }

        public void UpdateSettings(AppSettings newSettings)
        {
            bool attachChanged;
            int oldOpacity;
            lock (_stateLock)
            {
                attachChanged = _settings.AttachToDesktop != newSettings.AttachToDesktop;
                oldOpacity = _settings.WallpaperOpacity;
                _settings = newSettings.Clone();
                _pendingSettingsDirty = true;
            }

            if (_hwnd != IntPtr.Zero)
            {
                if (attachChanged)
                {
                    AttachOrConfigureWindow();
                }
                else if (oldOpacity != newSettings.WallpaperOpacity)
                {
                    DesktopWallpaperHost.ApplyOpacity(_hwnd, (byte)newSettings.WallpaperOpacity, _hostParent);
                }
            }
        }

        public void QueueAlbumBitmap(Bitmap bitmap)
        {
            if (bitmap == null) return;
            Bitmap copy = new Bitmap(bitmap);
            lock (_stateLock)
            {
                if (_pendingAlbumBitmap != null) _pendingAlbumBitmap.Dispose();
                _pendingAlbumBitmap = copy;
                _hasPendingBitmap = true;
            }
        }

        public void QueuePlaybackState(bool playing)
        {
            lock (_stateLock)
            {
                _pendingPlaying = playing;
            }
        }

        public void QueueAudioBands(double[] bands)
        {
            if (bands == null) return;
            double[] copy = (double[])bands.Clone();
            lock (_stateLock)
            {
                _pendingBands = copy;
                _hasPendingBands = true;
            }
        }

        public void QueueBpm(float bpm, float confidence)
        {
            lock (_stateLock)
            {
                _pendingBpm = bpm;
                _pendingBpmConfidence = confidence;
                _hasPendingBpm = true;
            }
        }

        /// <summary>Lines are shared read-only with the render thread; callers must not mutate them afterwards.</summary>
        public void QueueLyrics(List<LyricsLine> lines)
        {
            lock (_stateLock)
            {
                _pendingLyrics = lines ?? new List<LyricsLine>();
                _hasPendingLyrics = true;
            }
        }

        public void QueueLyricsStyle(WallpaperLyricsStyle style)
        {
            lock (_stateLock)
            {
                _pendingLyricsStyle = style;
            }
        }

        public void QueueLyricsTimeline(MediaTimelineSnapshot timeline)
        {
            lock (_stateLock)
            {
                _pendingTimeline = timeline;
            }
        }

        private void StartRenderThread()
        {
            if (_renderThread != null || _hwnd == IntPtr.Zero) return;
            IntPtr hwnd = _hwnd;
            _stopRenderThread = false;
            _renderThread = new Thread(delegate() { RenderLoop(hwnd); });
            _renderThread.IsBackground = true;
            _renderThread.Name = "DiffuseDX-" + _monitor.DeviceName;
            _renderThread.Start();
        }

        private void StopRenderThread()
        {
            _stopRenderThread = true;
            if (_renderThread != null && _renderThread.IsAlive)
            {
                _renderThread.Join(1500);
            }
            _renderThread = null;
        }

        private void RenderLoop(IntPtr hwnd)
        {
            D3D11DiffuseRenderer renderer = null;
            bool timerPeriodSet = false;
            // Frame pacing must not depend on the system timer tick. Windows 11 does not
            // guarantee timeBeginPeriod to a process with no visible top-level window, and
            // with only the desktop in front Sleep() overslept by a whole tick: 45 fps with
            // 30 ms gaps at a 60 fps limit. A high-resolution waitable timer (Windows 10
            // 1803+) is exact either way.
            IntPtr frameTimer = IntPtr.Zero;

            try
            {
                Win32Interop.timeBeginPeriod(1);
                timerPeriodSet = true;
                try
                {
                    frameTimer = Win32Interop.CreateWaitableTimerExW(IntPtr.Zero, null,
                        Win32Interop.CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, Win32Interop.TIMER_ALL_ACCESS);
                }
                catch (EntryPointNotFoundException)
                {
                }
                if (frameTimer == IntPtr.Zero)
                {
                    AppLogger.Info("High-resolution frame timer unavailable; pacing frames with Sleep");
                }

                Win32Interop.RECT rect;
                Win32Interop.GetClientRect(hwnd, out rect);
                int lastW = Math.Max(1, rect.Width);
                int lastH = Math.Max(1, rect.Height);

                renderer = new D3D11DiffuseRenderer();
                renderer.Initialize(hwnd, lastW, lastH);
                AppLogger.Info(string.Format("DX11 render thread initialized ({0}x{1}) for {2}", lastW, lastH, _monitor.DeviceName));

                if (_uiDispatcher != null)
                {
                    _uiDispatcher.TryEnqueue(delegate
                    {
                        if (!_disposed && _onAttached != null)
                        {
                            _onAttached();
                        }
                    });
                }

                var clock = Stopwatch.StartNew();
                long lastFrameTicks = clock.ElapsedTicks;
                bool loggedFirstRender = false;

                while (!_stopRenderThread)
                {
                    Win32Interop.RECT curRect;
                    if (!Win32Interop.GetClientRect(hwnd, out curRect))
                    {
                        Thread.Sleep(50);
                        continue;
                    }

                    int curW = curRect.Width;
                    int curH = curRect.Height;
                    if (curW <= 0 || curH <= 0)
                    {
                        Thread.Sleep(50);
                        continue;
                    }

                    if (curW != lastW || curH != lastH)
                    {
                        lastW = curW;
                        lastH = curH;
                        renderer.Resize(curW, curH);
                    }

                    Bitmap bitmapToApply = null;
                    double[] bandsToApply = null;
                    float bpmToApply = 0f;
                    float bpmConfidenceToApply = 0f;
                    bool applyBpm = false;
                    List<LyricsLine> lyricsToApply = null;
                    WallpaperLyricsStyle lyricsStyleToApply;
                    MediaTimelineSnapshot timelineToApply;
                    bool playingNow;
                    AppSettings settingsSnapshot = null;
                    int targetFps;
                    bool useVsync;
                    bool pauseFullscreen;
                    bool attached;

                    lock (_stateLock)
                    {
                        if (_hasPendingBitmap)
                        {
                            bitmapToApply = _pendingAlbumBitmap;
                            _pendingAlbumBitmap = null;
                            _hasPendingBitmap = false;
                        }
                        if (_hasPendingBands)
                        {
                            bandsToApply = _pendingBands;
                            _pendingBands = null;
                            _hasPendingBands = false;
                        }
                        if (_hasPendingBpm)
                        {
                            bpmToApply = _pendingBpm;
                            bpmConfidenceToApply = _pendingBpmConfidence;
                            applyBpm = true;
                            _hasPendingBpm = false;
                        }
                        if (_hasPendingLyrics)
                        {
                            lyricsToApply = _pendingLyrics;
                            _pendingLyrics = null;
                            _hasPendingLyrics = false;
                        }
                        lyricsStyleToApply = _pendingLyricsStyle;
                        _pendingLyricsStyle = null;
                        timelineToApply = _pendingTimeline;
                        _pendingTimeline = null;
                        if (_pendingSettingsDirty)
                        {
                            settingsSnapshot = _settings.Clone();
                            _pendingSettingsDirty = false;
                        }
                        playingNow = _pendingPlaying;
                        targetFps = _settings.TargetFps;
                        useVsync = _settings.UseVSync;
                        pauseFullscreen = _settings.PauseOnFullscreen;
                        attached = _attachedToDesktop;
                    }

                    if (settingsSnapshot != null)
                    {
                        renderer.ApplySettings(settingsSnapshot);
                        if (!settingsSnapshot.EnableLiveBeats)
                        {
                            renderer.ResetAudioBeat();
                        }
                    }

                    renderer.SetPlaybackState(playingNow);
                    if (bandsToApply != null)
                    {
                        renderer.SetAudioBands(bandsToApply);
                    }
                    if (applyBpm)
                    {
                        renderer.SetBpm(bpmToApply, bpmConfidenceToApply);
                    }
                    if (lyricsStyleToApply != null)
                    {
                        renderer.SetLyricsStyle(lyricsStyleToApply);
                    }
                    if (lyricsToApply != null)
                    {
                        renderer.SetLyrics(lyricsToApply);
                    }
                    if (timelineToApply != null)
                    {
                        renderer.SetLyricsPlayback(timelineToApply);
                    }
                    if (bitmapToApply != null)
                    {
                        try
                        {
                            AppLogger.Info(string.Format("SetAlbumBitmap {0}x{1}", bitmapToApply.Width, bitmapToApply.Height));
                            renderer.SetAlbumBitmap(bitmapToApply);
                        }
                        finally
                        {
                            bitmapToApply.Dispose();
                        }
                    }

                    if (_globallyPaused || (attached && pauseFullscreen && DesktopWallpaperHost.IsFullscreenCoveringBounds(_monitor.Bounds, _currentProcessId)))
                    {
                        Thread.Sleep(100);
                        lastFrameTicks = clock.ElapsedTicks;
                        continue;
                    }

                    long frameStartTicks = clock.ElapsedTicks;
                    float delta = (float)(frameStartTicks - lastFrameTicks) / (float)Stopwatch.Frequency;
                    lastFrameTicks = frameStartTicks;
                    if (delta < 0f || delta > 0.25f) delta = 1f / Math.Max(1, targetFps);

                    renderer.Render(delta, useVsync);
                    if (!loggedFirstRender)
                    {
                        loggedFirstRender = true;
                        bool vis = Win32Interop.IsWindowVisible(hwnd);
                        Win32Interop.RECT wr;
                        Win32Interop.GetWindowRect(hwnd, out wr);
                        AppLogger.Info(string.Format(
                            "First DX11 frame rendered: visible={0} winRect=({1},{2},{3}x{4}) paused={5}",
                            vis, wr.Left, wr.Top, wr.Width, wr.Height, _globallyPaused
                        ));
                    }

                    if (!useVsync)
                    {
                        long targetFrameTicks = (long)(Stopwatch.Frequency / (double)Math.Max(10, targetFps));
                        long elapsedTicks = clock.ElapsedTicks - frameStartTicks;
                        long remainingTicks = targetFrameTicks - elapsedTicks;

                        if (remainingTicks > 0)
                        {
                            double remainingMs = remainingTicks * 1000.0 / Stopwatch.Frequency;
                            if (frameTimer != IntPtr.Zero)
                            {
                                // Wake a little early and spin the rest.
                                if (remainingMs > 1.0)
                                {
                                    long dueTime = -(long)((remainingMs - 0.6) * 10000.0); // relative, 100 ns units
                                    if (Win32Interop.SetWaitableTimer(frameTimer, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, false))
                                    {
                                        Win32Interop.WaitForSingleObject(frameTimer, 100);
                                    }
                                }
                            }
                            else if (remainingMs > 2.5)
                            {
                                Thread.Sleep((int)(remainingMs - 1.5));
                            }
                            while ((clock.ElapsedTicks - frameStartTicks) < targetFrameTicks && !_stopRenderThread)
                            {
                                Thread.SpinWait(64);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("RenderLoop crashed", ex);
                AttachmentModeDescription = "DX11 Error: " + ex.Message;
            }
            finally
            {
                if (renderer != null)
                {
                    try { renderer.Dispose(); } catch { }
                }
                if (frameTimer != IntPtr.Zero)
                {
                    Win32Interop.CloseHandle(frameTimer);
                }
                if (timerPeriodSet)
                {
                    Win32Interop.timeEndPeriod(1);
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            StopRenderThread();

            lock (_stateLock)
            {
                if (_pendingAlbumBitmap != null)
                {
                    _pendingAlbumBitmap.Dispose();
                    _pendingAlbumBitmap = null;
                }
            }

            if (_attachedToDesktop && _hwnd != IntPtr.Zero)
            {
                DesktopWallpaperHost.Detach(_hwnd, _hostParent);
                _attachedToDesktop = false;
            }

            if (_hwnd != IntPtr.Zero)
            {
                lock (ClassLock)
                {
                    Instances.Remove(_hwnd);
                }
                Win32Interop.DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }
        }
    }
}
