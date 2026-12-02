using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DirectX;
using static TerraFX.Interop.Windows.Windows;

namespace DeathViewer.Capture;

/// <summary>
/// Continuously captures a window (the game window by default, or any window the user
/// picks - e.g. a Mask of Kefka mirror window) using the Windows Graphics Capture API,
/// pipes raw frames into ffmpeg and keeps a rolling buffer of the last
/// <see cref="Configuration.BufferSeconds"/> seconds as segment files. On death the
/// last segments are assembled into the final mp4 in the configured output folder.
/// </summary>
public sealed class CaptureEngine : IDisposable {
    private const int SegmentSeconds = 2;

    private readonly Plugin plugin;
    private readonly object sync = new();

    private IDirect3DDevice? winrtDevice;
    private Direct3D11CaptureFramePool? framePool;

    // Own D3D11 device used to read captured frames back to CPU memory (staging texture),
    // bypassing the slower SoftwareBitmap path so frame delivery is not throttled.
    private unsafe ID3D11Device* captureDev;
    private unsafe ID3D11DeviceContext* captureCtx;
    private unsafe ID3D11Texture2D* stagingTex;
    private int stagingW;
    private int stagingH;
    private byte[]? frameBuf;

    // IDirect3DDxgiInterfaceAccess (not projected by CsWinRT) - gets the ID3D11Texture2D
    // behind a captured frame's IDirect3DSurface.
    [ComImport]
    [Guid("035f3ab4-482e-4e50-b41f-8a7f8bd8552b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess {
        IntPtr GetInterface(ref Guid iid);
    }

    private static readonly Guid IidD3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private GraphicsCaptureSession? session;
    private GraphicsCaptureItem? item;

    private Process? ffmpeg;
    private Stream? ffmpegStdin;
    private string segDir = string.Empty;
    private string? ffmpegPath;

    private int width;
    private int height;
    private int ffmpegW;
    private int ffmpegH;
    private int cropX;
    private int cropY;
    private bool running;
    private bool disposed;

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    // IGraphicsCaptureItemInterop (not projected by CsWinRT) - gives us window/monitor capture.
    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop {
        IntPtr CreateForWindow(IntPtr hwnd, ref Guid riid, out IntPtr result);
        IntPtr CreateForMonitor(IntPtr hmonitor, ref Guid riid, out IntPtr result);
    }

    private static readonly Guid IidGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");

    [DllImport("combase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WindowsCreateString(string sourceString, uint length, out IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    private static IGraphicsCaptureItemInterop GetCaptureItemInterop() {
        const string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
        var hr = WindowsCreateString(className, (uint)className.Length, out var hstring);
        if (hr < 0)
            throw new InvalidOperationException($"WindowsCreateString failed: 0x{(uint)hr:X8}");
        try {
            var riid = typeof(IGraphicsCaptureItemInterop).GUID;
            hr = RoGetActivationFactory(hstring, ref riid, out var factoryPtr);
            if (hr < 0 || factoryPtr == IntPtr.Zero)
                throw new InvalidOperationException($"RoGetActivationFactory failed: 0x{(uint)hr:X8}");
            var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factoryPtr);
            Marshal.Release(factoryPtr);
            return interop;
        } finally {
            WindowsDeleteString(hstring);
        }
    }

    public CaptureEngine(Plugin plugin) {
        this.plugin = plugin;
    }

    public bool IsRunning {
        get { lock (sync) return running; }
    }

    public string? LastError { get; private set; }
    public string? FfmpegPath => ffmpegPath;

    public async Task<bool> StartAsync() {
        lock (sync) {
            if (running)
                return true;
        }

        try {
            var cfg = plugin.Config;
            ffmpegPath = FfmpegLocator.Find(cfg.FfmpegPath);
            if (ffmpegPath == null && cfg.AutoDownloadFfmpeg) {
                var dir = Path.Combine(Service.PluginInterface.GetPluginConfigDirectory(), "bin");
                ffmpegPath = await FfmpegLocator.DownloadAsync(dir);
                if (ffmpegPath != null)
                    cfg.FfmpegPath = ffmpegPath;
            }

            if (ffmpegPath == null) {
                LastError = "ffmpeg not found. Install ffmpeg or enable auto-download in the config.";
                DvLog.Warn($"DeathViewer: {LastError}");
                return false;
            }

            segDir = Path.Combine(Path.GetTempPath(), "DeathViewer", "segments");
            Directory.CreateDirectory(segDir);
            foreach (var f in Directory.GetFiles(segDir, "seg*.mp4"))
                File.Delete(f);

            CreateDevice();
            await CreateCaptureItemAsync();

            if (item == null)
                throw new InvalidOperationException("Could not create a capture item for the game window.");

            width = item.Size.Width;
            height = item.Size.Height;

            // For window capture, let WGC scale frames down to the configured output size on
            // the GPU - the readback + ffmpeg pipe then work with far fewer pixels, which is
            // what actually limits the frame rate. Monitor capture keeps full size (cropping
            // happens in ffmpeg instead).
            var poolSize = ComputePoolSize();
            ffmpegW = poolSize.w;
            ffmpegH = poolSize.h;
            framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(winrtDevice!, DirectXPixelFormat.B8G8R8A8UIntNormalized, 4, poolSize.size);
            framePool.FrameArrived += OnFrameArrived;
            session = framePool.CreateCaptureSession(item);
            item.Closed += OnItemClosed;
            session.StartCapture();

            StartFfmpeg();

            lock (sync) running = true;
            LastError = null;
            DvLog.Info($"DeathViewer: recording started ({ffmpegW}x{ffmpegH} @ {cfg.Fps}fps, buffer {cfg.BufferSeconds}s) via {ffmpegPath}");
            return true;
        } catch (Exception e) {
            LastError = e.Message;
            DvLog.Error(e, "failed to start capture");
            Stop();
            return false;
        }
    }

    public void Stop() {
        lock (sync) {
            running = false;
            try { session?.Dispose(); } catch { }
            session = null;
            if (framePool != null) {
                framePool.FrameArrived -= OnFrameArrived;
                framePool.Dispose();
            }
            framePool = null;
            if (item != null) {
                item.Closed -= OnItemClosed;
                item = null;
            }
            try {
                if (ffmpeg is { HasExited: false }) {
                    ffmpegStdin?.Flush();
                    ffmpegStdin?.Close();
                    ffmpeg.WaitForExit(3000);
                    if (!ffmpeg.HasExited)
                        ffmpeg.Kill();
                }
            } catch { }
            ffmpeg?.Dispose();
            ffmpeg = null;
            ffmpegStdin = null;
        }
    }

    /// <summary>Switches the captured window (e.g. a user-picked window such as a Mask of Kefka mirror).</summary>
    public async Task<bool> PickWindowAsync() {
        try {
            var picker = new GraphicsCapturePicker();
            var hwnd = Process.GetCurrentProcess().MainWindowHandle;
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            var picked = await picker.PickSingleItemAsync();
            if (picked == null)
                return false;
            SwitchItem(picked);
            return true;
        } catch (Exception e) {
            DvLog.Error(e, "window picker failed");
            return false;
        }
    }

    private void SwitchItem(GraphicsCaptureItem newItem) {
        lock (sync) {
            if (!running || framePool == null || winrtDevice == null)
                return;
            try {
                if (item != null)
                    item.Closed -= OnItemClosed;
                item = newItem;
                cropX = 0;
                cropY = 0;
                width = newItem.Size.Width;
                height = newItem.Size.Height;
                var poolSize = ComputePoolSize();
                ffmpegW = poolSize.w;
                ffmpegH = poolSize.h;
                framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 4, poolSize.size);
                framePool.FrameArrived += OnFrameArrived;
                session?.Dispose();
                session = framePool.CreateCaptureSession(newItem);
                newItem.Closed += OnItemClosed;
                session.StartCapture();
                // restart ffmpeg so the new resolution is picked up
                RestartFfmpeg();
            } catch (Exception e) {
                DvLog.Error(e, "failed to switch capture item");
            }
        }
    }

    private static bool comWrappersReady;

    /// <summary>
    /// MarshalInspectable.FromAbi goes through the global ComWrappersSupport.ComWrappers
    /// getter, which throws "Attempt to update previously set global instance" when tracker
    /// support was already registered without the field being set (host-dependent ordering).
    /// Force-initialize the backing field via reflection so the getter returns a cached instance.
    /// </summary>
    private static void EnsureComWrappers() {
        if (comWrappersReady)
            return;
        var t = typeof(WinRT.ComWrappersSupport);
        try {
            var prop = t.GetProperty("ComWrappers", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            _ = prop?.GetValue(null);
        } catch {
            // getter threw - set the private backing field directly
        }

        try {
            var field = t.GetField("_comWrappers", BindingFlags.NonPublic | BindingFlags.Static);
            if (field != null && field.GetValue(null) == null) {
                var dcw = t.Assembly.GetType("WinRT.DefaultComWrappers");
                if (dcw != null)
                    field.SetValue(null, Activator.CreateInstance(dcw, nonPublic: true));
            }
        } catch (Exception e) {
            DvLog.Warn($"EnsureComWrappers failed: {e.Message}");
        }

        comWrappersReady = true;
    }

    private unsafe void CreateDevice() {
        EnsureComWrappers();
        // Use our OWN D3D11 device for the capture frame pool. Wrapping the game's device
        // makes frame surfaces live on the game's device, and touching them from the
        // capture thread while the game renders crashes with access violations.
        ID3D11Device* dev;
        ID3D11DeviceContext* ctx;
        var levels = new[] { D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0 };
        HRESULT hr;
        fixed (D3D_FEATURE_LEVEL* lv = levels) {
            hr = D3D11CreateDevice(null, D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE, HMODULE.NULL,
                (uint)D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT, lv, (uint)levels.Length,
                D3D11.D3D11_SDK_VERSION, &dev, null, &ctx);
        }

        if (FAILED(hr) || dev == null)
            throw new InvalidOperationException($"D3D11CreateDevice failed: 0x{(uint)hr:X8}");

        // Keep the device + immediate context alive for staging readbacks.
        captureDev = dev;
        captureCtx = ctx;

        IDXGIDevice* dxgi = null;
        dev->QueryInterface(__uuidof<IDXGIDevice>(), (void**)&dxgi);
        try {
            if (dxgi == null)
                throw new InvalidOperationException("QueryInterface(IDXGIDevice) failed");
            var hr2 = CreateDirect3D11DeviceFromDXGIDevice((IntPtr)dxgi, out var ptr);
            if (hr2 < 0 || ptr == IntPtr.Zero)
                throw new InvalidOperationException($"CreateDirect3D11DeviceFromDXGIDevice failed: 0x{hr2:X8}");
            // Wrap via CsWinRT (after EnsureComWrappers seeded the global instance) so the
            // object can be passed back into projected WinRT methods. A plain RCW cast
            // produces a __ComObject that fails CCW creation when passed to WinRT APIs.
            try {
                winrtDevice = WinRT.MarshalInspectable<IDirect3DDevice>.FromAbi(ptr);
            } catch {
                winrtDevice = (IDirect3DDevice)Marshal.GetObjectForIUnknown(ptr);
            }

            Marshal.Release(ptr);
        } finally {
            if (dxgi != null)
                dxgi->Release();
            // note: dev/ctx stay alive in captureDev/captureCtx - released in Dispose
        }
    }

    private async Task CreateCaptureItemAsync() {
        EnsureComWrappers();
        var cfg = plugin.Config;
        var hwnd = Process.GetCurrentProcess().MainWindowHandle;
        cropX = 0;
        cropY = 0;

        // Default: record our own MoK-style clean mirror window (no Dalamud overlays).
        bool mirrorMode = false;
        if (cfg.CaptureSource == CaptureSourceMode.MirrorWindow) {
            plugin.Mirror ??= new MirrorWindow(cfg.MirrorStartMinimized);
            if (plugin.Mirror.Start() && plugin.Mirror.Hwnd != 0) {
                hwnd = plugin.Mirror.Hwnd;
                mirrorMode = true;
                DvLog.Info("capturing mirror window (clean, no overlays)");
            } else {
                DvLog.Warn("mirror window unavailable - falling back to the game window (overlays will be visible)");
            }
        }

        var interop = GetCaptureItemInterop();
        var iid = IidGraphicsCaptureItem;

        if (cfg.CaptureSource != CaptureSourceMode.Display) {
            // WGC can reject a fully off-screen window (ArgumentException / error HRESULT) -
            // retry once with the mirror brought on-screen behind everything.
            for (var attempt = 0; attempt < 2; attempt++) {
                if (attempt == 1 && mirrorMode) {
                    DvLog.Warn("CreateForWindow rejected the off-screen mirror - bringing it on-screen (bottom-most) and retrying");
                    plugin.Mirror!.BringOnScreen();
                    await Task.Delay(250); // let the move/show settle before retrying
                }

                nint ptr = IntPtr.Zero;
                long hr;
                try {
                    hr = interop.CreateForWindow(hwnd, ref iid, out ptr);
                } catch (Exception e) {
                    DvLog.Warn($"CreateForWindow threw: {e.Message}");
                    hr = -1;
                    ptr = IntPtr.Zero;
                }

                if (hr >= 0 && ptr != IntPtr.Zero) {
                    item = WinRT.MarshalInspectable<GraphicsCaptureItem>.FromAbi(ptr);
                    Marshal.Release(ptr);
                    return;
                }

                if (attempt == 0 && mirrorMode)
                    continue;

                DvLog.Warn($"DeathViewer: CreateForWindow failed (0x{(uint)hr:X8}), falling back to monitor capture");
                break;
            }
        }

        // Fallback / display mode: capture the monitor containing the game window, crop to the window rect.
        GetWindowRect(hwnd, out var winRect);
        var hmon = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
        var mi = new MonitorInfo { cbSize = (uint)Marshal.SizeOf<MonitorInfo>() };
        GetMonitorInfoW(hmon, ref mi);
        var hr2 = interop.CreateForMonitor(hmon, ref iid, out var ptr2);
        if (hr2 < 0 || ptr2 == IntPtr.Zero)
            throw new InvalidOperationException($"Could not create a capture item: 0x{(uint)hr2:X8}");
        item = WinRT.MarshalInspectable<GraphicsCaptureItem>.FromAbi(ptr2);
        Marshal.Release(ptr2);
        cropX = Math.Max(0, winRect.left - mi.rcMonitor.left);
        cropY = Math.Max(0, winRect.top - mi.rcMonitor.top);
        return;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect {
        public int left, top, right, bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo {
        public uint cbSize;
        public WinRect rcMonitor;
        public WinRect rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out WinRect rect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hmon, ref MonitorInfo mi);

    private void StartFfmpeg() {
        var cfg = plugin.Config;
        var vf = string.Empty;
        if (cropX != 0 || cropY != 0) {
            // monitor capture: full-size frames come in, crop to the window and scale in ffmpeg
            var scale = Math.Clamp(cfg.ScalePercent, 10, 100) / 100.0;
            vf = $"crop={Math.Max(1, width - cropX)}:{Math.Max(1, height - cropY)}:{cropX}:{cropY},";
            // libx264 needs even dimensions - round down to even after scaling.
            vf += $"scale=trunc(iw*{scale}/2)*2:trunc(ih*{scale}/2)*2:flags=lanczos";
        }
        // window capture: the frame pool already delivers frames at ffmpegW x ffmpegH
        // (GPU-side scaling), so no video filter is needed.
        var vfArg = vf.Length > 0 ? $"-vf \"{vf}\" " : string.Empty;
        var segPattern = Path.Combine(segDir, "seg%05d.mp4").Replace('\\', '/');
        // -use_wallclock_as_timestamps: rawvideo pipe input has no timestamps, so without
        // this ffmpeg assumes a constant -r rate. If WGC delivers frames slower than that
        // (e.g. the bottom-most mirror window is throttled), the video would play back
        // shorter than the real elapsed time ("ended too early"). Wall-clock PTS fixes it.
        // -force_key_frames: guarantee a keyframe every SegmentSeconds so the segment muxer
        // actually splits every SegmentSeconds (libx264's default keyint is much longer).
        var args = $"-hide_banner -loglevel error " +
                   $"-f rawvideo -use_wallclock_as_timestamps 1 -pix_fmt bgra -s {ffmpegW}x{ffmpegH} -i pipe:0 " +
                   $"{vfArg}-c:v libx264 -preset veryfast -crf {Math.Clamp(cfg.Crf, 0, 51)} -pix_fmt yuv420p -an " +
                   $"-force_key_frames \"expr:gte(t,n_forced*{SegmentSeconds})\" " +
                   $"-f segment -segment_time {SegmentSeconds} -reset_timestamps 1 " +
                   $"-segment_format_options movflags=+frag_keyframe+empty_moov+default_base_moof \"{segPattern}\"";
        StartFfmpegProcess(args);
    }

    private void RestartFfmpeg() {
        lock (sync) {
            try {
                if (ffmpeg is { HasExited: false }) {
                    ffmpegStdin?.Close();
                    ffmpeg.WaitForExit(3000);
                    if (!ffmpeg.HasExited)
                        ffmpeg.Kill();
                }
            } catch { }
            ffmpeg?.Dispose();
            ffmpeg = null;
            ffmpegStdin = null;
            foreach (var f in Directory.GetFiles(segDir, "seg*.mp4"))
                File.Delete(f);
            StartFfmpeg();
        }
    }

    private void StartFfmpegProcess(string args) {
        var psi = new ProcessStartInfo {
            FileName = ffmpegPath!,
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        ffmpeg = Process.Start(psi);
        ffmpegStdin = ffmpeg?.StandardInput.BaseStream;
        if (ffmpeg != null) {
            _ = Task.Run(async () => {
                try {
                    var err = await ffmpeg.StandardError.ReadToEndAsync();
                    if (!string.IsNullOrWhiteSpace(err))
                        DvLog.Warn($"DeathViewer ffmpeg: {err}");
                } catch { }
            });
        }
    }

    private void OnItemClosed(GraphicsCaptureItem sender, object args) {
        DvLog.Warn("capture item closed");
        lock (sync) running = false;
    }

    private long frameCount;
    private DateTime lastFrameLog = DateTime.MinValue;
    // Allow several frames in flight - dropping only happens when ALL slots are busy,
    // which keeps the delivered fps close to the display rate instead of halving it.
    private readonly SemaphoreSlim frameGate = new(4, 4);

    private (int w, int h, Windows.Graphics.SizeInt32 size) ComputePoolSize() {
        var cfg = plugin.Config;
        if (cfg.CaptureSource == CaptureSourceMode.Display || cropX != 0 || cropY != 0)
            return (width, height, new Windows.Graphics.SizeInt32 { Width = width, Height = height });
        var scale = Math.Clamp(cfg.ScalePercent, 10, 100) / 100.0;
        var w = Math.Max(2, (int)(width * scale) / 2 * 2);
        var h = Math.Max(2, (int)(height * scale) / 2 * 2);
        return (w, h, new Windows.Graphics.SizeInt32 { Width = w, Height = h });
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args) {
        if (disposed)
            return;
        try {
            frameCount++;
            if ((DateTime.UtcNow - lastFrameLog).TotalSeconds >= 10) {
                lastFrameLog = DateTime.UtcNow;
                DvLog.Debug($"capture: {frameCount / 10.0:N1} frames/s delivered by WGC ({width}x{height})");
                frameCount = 0;
            }

            // No software frame-rate throttle: every frame WGC delivers is forwarded.
            // Never block the capture callback thread (blocking it in Task.Wait crashed
            // the game with an access violation inside the awaited WinRT call).
            // Drop the frame only if the previous one is still being processed.
            if (!frameGate.Wait(0))
                return;
            _ = ProcessFrameAsync(sender);
        } catch (Exception e) {
            DvLog.Error(e, "frame dispatch failed");
        }
    }

    // Frame readback via SoftwareBitmap (the direct ID3D11Texture2D/QI path is unreliable
    // across WinRT projections - it failed with InvalidCastException / missing
    // IDirect3DDxgiInterfaceAccess on real systems). Wall-clock PTS in ffmpeg keeps the
    // duration correct even if the frame gate drops frames under load.
    private async Task ProcessFrameAsync(Direct3D11CaptureFramePool sender) {
        try {
            using var frame = sender.TryGetNextFrame();
            if (frame == null)
                return;
            using var bitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface, BitmapAlphaMode.Ignore);
            var size = frame.ContentSize;
            var buffer = new Windows.Storage.Streams.Buffer((uint)(size.Width * size.Height * 4));
            bitmap.CopyToBuffer(buffer);
            using var reader = DataReader.FromBuffer(buffer);
            var bytes = new byte[buffer.Length];
            reader.ReadBytes(bytes);
            lock (sync) {
                if (!running || ffmpegStdin == null || ffmpeg is not { HasExited: false })
                    return;
                ffmpegStdin.Write(bytes, 0, bytes.Length);
                ffmpegStdin.Flush();
            }
        } catch (Exception e) {
            DvLog.Error(e, "frame copy failed");
        } finally {
            frameGate.Release();
        }
    }

    /// <summary>Assembles the last BufferSeconds of segments into the final mp4. Returns the output path or null.</summary>
    public async Task<string?> FinalizeRecordingAsync(string playerName, DateTime deathTime, CancellationToken ct = default) {
        if (ffmpegPath == null) {
            DvLog.Warn("finalize: ffmpeg path is null - no recording was running");
            return null;
        }
        try {
            var cfg = plugin.Config;
            Directory.CreateDirectory(cfg.OutputDirectory);
            // Keep enough segments to cover the full buffer PLUS the post-death tail,
            // otherwise a large PostDeathSeconds would be trimmed off the end.
            var keepCount = (int)Math.Ceiling((Math.Max(1, cfg.BufferSeconds) + Math.Clamp(cfg.PostDeathSeconds, 0, 30)) / (double)SegmentSeconds) + 1;
            string[] files;
            lock (sync)
                files = Directory.GetFiles(segDir, "seg*.mp4").OrderBy(f => f, StringComparer.Ordinal).ToArray();
            DvLog.Info($"finalize: assembling last {keepCount} segments for {playerName} ({files.Length} segment files in buffer, capture {width}x{height})");
            // Segments are fragmented mp4 (empty_moov), so even the segment currently
            // open in ffmpeg is readable - the video can end right at the death.
            if (files.Length == 0) {
                DvLog.Warn("finalize: no segment files captured - ffmpeg received no frames (window minimized/hidden?)");
                return null;
            }
            var keep = files.Skip(Math.Max(0, files.Length - keepCount)).ToArray();

            var name = $"Death_{Sanitize(playerName)}_{deathTime:yyyyMMdd-HHmmss}.mp4";
            var outPath = Path.Combine(cfg.OutputDirectory, name);
            var listPath = Path.Combine(segDir, "concat.txt");
            File.WriteAllLines(listPath, keep.Select(f => $"file '{f.Replace('\\', '/').Replace("'", "'\\\\''")}'"));

            var outArg = outPath.Replace('\\', '/');
            var listArg = listPath.Replace('\\', '/');
            // First try stream copy (fast), fall back to re-encode if the cut is not clean.
            var ok = await RunFfmpegAsync($"-y -hide_banner -loglevel error -f concat -safe 0 -i \"{listArg}\" -c copy -movflags +faststart \"{outArg}\"", ct);
            if (!ok || !File.Exists(outPath) || new FileInfo(outPath).Length == 0) {
                File.Delete(outPath);
                ok = await RunFfmpegAsync($"-y -hide_banner -loglevel error -f concat -safe 0 -i \"{listArg}\" -c:v libx264 -preset veryfast -crf 20 -pix_fmt yuv420p -an -movflags +faststart \"{outArg}\"", ct);
            }

            if (ok && File.Exists(outPath)) {
                DvLog.Info($"DeathViewer: saved recording {outPath}");
                return outPath;
            }

            DvLog.Warn("failed to assemble recording");
            return null;
        } catch (Exception e) {
            DvLog.Error(e, "finalize recording failed");
            return null;
        }
    }

    private async Task<bool> RunFfmpegAsync(string args, CancellationToken ct) {
        try {
            var psi = new ProcessStartInfo {
                FileName = ffmpegPath!,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p == null)
                return false;
            await p.WaitForExitAsync(ct);
            if (p.ExitCode != 0) {
                var err = await p.StandardError.ReadToEndAsync(ct);
                DvLog.Warn($"DeathViewer ffmpeg: {err}");
            }
            return p.ExitCode == 0;
        } catch {
            return false;
        }
    }

    /// <summary>Deletes segments beyond the rolling buffer window.</summary>
    public void Janitor() {
        try {
            if (segDir.Length == 0 || !Directory.Exists(segDir))
                return;
            var cfg = plugin.Config;
            // Keep enough segments to cover the full buffer PLUS the post-death tail,
            // otherwise a large PostDeathSeconds would be trimmed off the end.
            var keepCount = (int)Math.Ceiling((Math.Max(1, cfg.BufferSeconds) + Math.Clamp(cfg.PostDeathSeconds, 0, 30)) / (double)SegmentSeconds) + 1;
            string[] files;
            lock (sync)
                files = Directory.GetFiles(segDir, "seg*.mp4").OrderBy(f => f, StringComparer.Ordinal).ToArray();
            foreach (var f in files.Take(Math.Max(0, files.Length - keepCount)))
                File.Delete(f);

            // Purge old recordings
            if (cfg.KeepRecordingsDays > 0 && Directory.Exists(cfg.OutputDirectory)) {
                var cutoff = DateTime.Now - TimeSpan.FromDays(cfg.KeepRecordingsDays);
                foreach (var f in Directory.GetFiles(cfg.OutputDirectory, "*.mp4")) {
                    if (File.GetLastWriteTime(f) < cutoff) {
                        File.Delete(f);
                        var sidecar = Path.ChangeExtension(f, ".death.json");
                        if (File.Exists(sidecar))
                            File.Delete(sidecar);
                    }
                }
            }
        } catch (Exception e) {
            DvLog.Error(e, "janitor failed");
        }
    }

    private static string Sanitize(string name) {
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return string.IsNullOrWhiteSpace(name) ? "player" : name;
    }

    public unsafe void Dispose() {
        disposed = true;
        Stop();
        if (stagingTex != null) { stagingTex->Release(); stagingTex = null; }
        if (captureCtx != null) { captureCtx->Release(); captureCtx = null; }
        if (captureDev != null) { captureDev->Release(); captureDev = null; }
    }
}
