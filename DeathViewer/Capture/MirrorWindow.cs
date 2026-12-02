using System.Runtime.InteropServices;
using System.Threading;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DirectX;
using static TerraFX.Interop.Windows.Windows;

namespace DeathViewer.Capture;

/// <summary>
/// A Mask-of-Kefka-style clean mirror window: a borderless, background (minimized) window
/// that shows the game's backbuffer WITHOUT Dalamud overlays, by sharing textures between
/// the game's D3D11 device and the mirror window's own device (same adapter).
/// The game render thread only does a CopyResource+Flush per frame (SharedFrameBridge);
/// presentation happens on the mirror window's own thread. The capture engine records
/// this window via Windows Graphics Capture, so recordings are overlay-free.
/// </summary>
public sealed unsafe class MirrorWindow : IDisposable {
    private const string ClassName = "DeathViewerMirror";
    private const string Title = "DeathViewer Mirror";

    private static MirrorWindow? current;

    private readonly SharedFrameBridge bridge = new();
    private Thread? thread;
    private volatile nint hwnd;
    private volatile bool ready;
    private volatile bool closed;
    private readonly bool startMinimized;

    // owned by the window thread
    private ID3D11Device* device;
    private ID3D11DeviceContext* context;
    private IDXGISwapChain1* swapChain;
    private ID3D11Texture2D* backBuffer;
    private ID3D11Texture2D* frameTexA;
    private ID3D11Texture2D* frameTexB;
    private int seenGeneration = -1;

    public MirrorWindow(bool startMinimized = true) {
        this.startMinimized = startMinimized;
    }

    public bool Ready => ready;
    public bool Closed => closed;
    public nint Hwnd => hwnd;

    private const uint SWP_NOOWNERZORDER = 0x200;

    /// <summary>Moves the mirror window on-screen, behind all other windows (HWND_BOTTOM).</summary>
    public void BringOnScreen() {
        var h = hwnd;
        if (h == 0)
            return;
        SetWindowPos(h, (IntPtr)1 /* HWND_BOTTOM */, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        ShowWindow((HWND)(void*)h, SW.SW_SHOWNOACTIVATE);
    }

    public bool Start() {
        if (thread != null)
            return ready;
        current = this;
        thread = new Thread(ThreadMain) { IsBackground = true, Name = "DeathViewer.MirrorWindow" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!ready && !closed && DateTime.UtcNow < deadline)
            Thread.Sleep(20);
        return ready;
    }

    /// <summary>Called on the game render thread (UiBuilder.Draw) once per frame.</summary>
    public void PublishGameFrame() {
        if (!ready)
            return;
        var dev = Device.Instance();
        if (dev == null || dev->SwapChain == null || dev->D3D11Forwarder == null || dev->D3D11DeviceContext == null)
            return;
        var bb = dev->SwapChain->BackBuffer;
        if (bb == null)
            return;
        var tex = (ID3D11Texture2D*)bb->D3D11Texture2D;
        var ctx = (ID3D11DeviceContext*)dev->D3D11DeviceContext;
        bridge.Publish(ctx, tex);
    }

    private void ThreadMain() {
        try {
            RunWindow();
        } catch (Exception e) {
            DvLog.Error(e, "mirror window thread failed");
        } finally {
            ready = false;
            closed = true;
            hwnd = 0;
        }
    }

    private void RunWindow() {
        var hInstance = (HINSTANCE)(void*)GetModuleHandleW(null);
        char* ClassNamePtr = null;
        char* TitlePtr = null;
        fixed (char* c = ClassName, t = Title) {
            ClassNamePtr = c;
            TitlePtr = t;
        UnregisterClassW(ClassNamePtr, hInstance);
        var wc = new WNDCLASSEXW {
            cbSize = (uint)sizeof(WNDCLASSEXW),
            style = CS.CS_HREDRAW | CS.CS_VREDRAW,
            lpfnWndProc = &WndProc,
            hInstance = hInstance,
            hCursor = LoadCursorW(HINSTANCE.NULL, IDC.IDC_ARROW),
            lpszClassName = ClassNamePtr,
        };
        if (RegisterClassExW(&wc) == 0)
            return;

        try {
            var dev = Device.Instance();
            if (dev == null || dev->D3D11Forwarder == null || dev->SwapChain == null) {
                DvLog.Warn("mirror: game D3D device not ready yet");
                return;
            }

            var width = (int)dev->SwapChain->Width;
            var height = (int)dev->SwapChain->Height;

            // Hidden mode = on-screen but bottom-most behind everything (NOT minimized and
            // NOT off-screen): a minimized window captures at 160x28 with no frames, and a
            // fully off-screen window captures BLACK (DWM never updates its surface).
            // NOTE: no WS_EX_TOOLWINDOW - WGC's CreateForWindow rejects tool windows
            // with ArgumentException.
            const uint exStyle = 0;

            var window = CreateWindowExW(exStyle, ClassNamePtr, TitlePtr, WS.WS_POPUP,
                0, 0, width, height, HWND.NULL, HMENU.NULL, hInstance, null);
            if (window == HWND.NULL)
                return;
            hwnd = (nint)window.Value;
            ShowWindow(window, SW.SW_SHOWNOACTIVATE);
            if (startMinimized)
                HideBehind(window);

            try {
                InitD3D(window, (ID3D11Device*)dev->D3D11Forwarder);
                bridge.Initialize((ID3D11Device*)dev->D3D11Forwarder);
                ready = true;
                DvLog.Info($"mirror window ready ({width}x{height}, hiddenBehind={startMinimized})");
                MainLoop(window);
            } finally {
                ReleaseD3D();
            }
        } finally {
            UnregisterClassW(ClassNamePtr, hInstance);
        }
        }
    }

    private void MainLoop(HWND window) {
        MSG msg;
        while (true) {
            while (PeekMessageW(&msg, HWND.NULL, 0, 0, PM.PM_REMOVE)) {
                if (msg.message == WM.WM_QUIT)
                    return;
                TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
            RenderOnce();
        }
    }

    private void RenderOnce() {
        if (swapChain == null || context == null)
            return;
        var gen = bridge.Snapshot(out var h0, out var h1);
        if (gen != seenGeneration) {
            ReleaseFrameTextures();
            if (h0 != 0) OpenFrameTexture(h0, ref frameTexA);
            if (h1 != 0) OpenFrameTexture(h1, ref frameTexB);
            seenGeneration = gen;
        }

        var published = bridge.PublishedIndex;
        var src = published == 0 ? frameTexA : published == 1 ? frameTexB : null;
        if (src == null || backBuffer == null) {
            Thread.Sleep(8);
            return;
        }

        // If the game changed resolution, the shared frame texture no longer matches our
        // backbuffer and CopyResource silently does nothing (black capture) - resize.
        D3D11_TEXTURE2D_DESC sDesc, bDesc;
        src->GetDesc(&sDesc);
        backBuffer->GetDesc(&bDesc);
        if (sDesc.Width != bDesc.Width || sDesc.Height != bDesc.Height || sDesc.Format != bDesc.Format) {
            if (backBuffer != null) { backBuffer->Release(); backBuffer = null; }
            var hr = swapChain->ResizeBuffers(2, sDesc.Width, sDesc.Height, sDesc.Format, 0);
            if (SUCCEEDED(hr))
                ResizeBackBuffer();
            if (SUCCEEDED(hr))
                DvLog.Info($"mirror: swapchain resized to game frame {sDesc.Width}x{sDesc.Height} fmt={sDesc.Format}");
            else
                DvLog.Warn($"mirror: ResizeBuffers failed 0x{(uint)hr:X8}");
            return;
        }

        context->CopyResource((ID3D11Resource*)backBuffer, (ID3D11Resource*)src);
        swapChain->Present(0, 0);
    }

    private void OpenFrameTexture(nint handle, ref ID3D11Texture2D* tex) {
        if (tex != null)
            return;
        ID3D11Texture2D* t = null;
        var hr = device->OpenSharedResource((HANDLE)(void*)handle, __uuidof<ID3D11Texture2D>(), (void**)&t);
        if (FAILED(hr)) {
            DvLog.Warn($"mirror: OpenSharedResource failed 0x{(uint)hr:X8}");
            tex = null;
        } else {
            tex = t;
        }
    }

    private void ReleaseFrameTextures() {
        if (frameTexA != null) { frameTexA->Release(); frameTexA = null; }
        if (frameTexB != null) { frameTexB->Release(); frameTexB = null; }
    }

    private void InitD3D(HWND window, ID3D11Device* gameDevice) {
        if (gameDevice == null)
            throw new InvalidOperationException("mirror: game device is null");
        // Mirror device must live on the game's adapter for shared textures to work.
        IDXGIDevice* dxgi = null;
        gameDevice->QueryInterface(__uuidof<IDXGIDevice>(), (void**)&dxgi);
        if (dxgi == null)
            throw new InvalidOperationException("mirror: QueryInterface(IDXGIDevice) failed");
        IDXGIAdapter* adapter = null;
        dxgi->GetAdapter(&adapter);
        dxgi->Release();
        if (adapter == null)
            throw new InvalidOperationException("mirror: GetAdapter failed");

        ID3D11Device* dev;
        ID3D11DeviceContext* ctx;
        var levels = new[] { D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0 };
        HRESULT hr;
        fixed (D3D_FEATURE_LEVEL* lv = levels) {
            hr = D3D11CreateDevice(adapter, D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_UNKNOWN, HMODULE.NULL,
                (uint)D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT, lv, (uint)levels.Length, D3D11.D3D11_SDK_VERSION, &dev, null, &ctx);
        }
        adapter->Release();
        if (FAILED(hr))
            throw new InvalidOperationException($"mirror D3D11CreateDevice failed 0x{(uint)hr:X8}");
        device = dev;
        context = ctx;

        RECT rc;
        GetClientRect(window, &rc);
        var desc = new DXGI_SWAP_CHAIN_DESC1 {
            Width = (uint)Math.Max(1, rc.right - rc.left),
            Height = (uint)Math.Max(1, rc.bottom - rc.top),
            Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC(1, 0),
            BufferUsage = DXGI.DXGI_USAGE_RENDER_TARGET_OUTPUT,
            BufferCount = 2,
            SwapEffect = DXGI_SWAP_EFFECT.DXGI_SWAP_EFFECT_FLIP_DISCARD,
            Scaling = DXGI_SCALING.DXGI_SCALING_STRETCH,
        };
        IDXGIFactory2* factory = null;
        IDXGIDevice* devDxgi = null;
        device->QueryInterface(__uuidof<IDXGIDevice>(), (void**)&devDxgi);
        if (devDxgi != null) {
            devDxgi->GetAdapter(&adapter);
            devDxgi->Release();
        }

        if (adapter == null)
            throw new InvalidOperationException("mirror: no adapter for swapchain factory");
        // Adapters don't implement IDXGIFactory2 - get it from the adapter's parent.
        var hrFactory = adapter->GetParent(__uuidof<IDXGIFactory2>(), (void**)&factory);
        adapter->Release();
        if (FAILED(hrFactory) || factory == null)
            throw new InvalidOperationException($"mirror: GetParent(IDXGIFactory2) failed 0x{(uint)hrFactory:X8}");
        IDXGISwapChain1* sc;
        hr = factory->CreateSwapChainForHwnd((IUnknown*)device, window, &desc, null, null, &sc);
        factory->Release();
        if (FAILED(hr))
            throw new InvalidOperationException($"mirror CreateSwapChainForHwnd failed 0x{(uint)hr:X8}");
        swapChain = sc;
        ResizeBackBuffer();
    }

    private void ResizeBackBuffer() {
        if (backBuffer != null) { backBuffer->Release(); backBuffer = null; }
        ID3D11Texture2D* bb = null;
        var hr = swapChain->GetBuffer(0, __uuidof<ID3D11Texture2D>(), (void**)&bb);
        if (FAILED(hr))
            throw new InvalidOperationException($"mirror GetBuffer failed 0x{(uint)hr:X8}");
        backBuffer = bb;
    }

    private void ReleaseD3D() {
        ReleaseFrameTextures();
        if (backBuffer != null) { backBuffer->Release(); backBuffer = null; }
        if (swapChain != null) { swapChain->Release(); swapChain = null; }
        if (context != null) { context->Release(); context = null; }
        if (device != null) { device->Release(); device = null; }
    }

    private const uint SWP_NOSIZE = 0x1, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10;
    private const uint SC_MINIMIZE = 0xF020;
    private const uint SIZE_MINIMIZED = 1;

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    private static void HideBehind(HWND w) {
        // keep the window on-screen (WGC needs that) but behind all other windows
        SetWindowPos((IntPtr)w.Value, (IntPtr)1 /* HWND_BOTTOM */, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
    }

    [UnmanagedCallersOnly]
    private static LRESULT WndProc(HWND hWnd, uint msg, WPARAM wParam, LPARAM lParam) {
        switch (msg) {
            case WM.WM_SYSCOMMAND:
                // never allow minimizing - a minimized window captures at 160x28 with no frames
                if ((uint)(wParam.Value & 0xFFF0) == SC_MINIMIZE)
                    return 0;
                break;
            case WM.WM_SIZE:
                if ((uint)wParam.Value == SIZE_MINIMIZED) {
                    ShowWindow(hWnd, SW.SW_RESTORE);
                    HideBehind(hWnd);
                }
                return 0;
            case WM.WM_CLOSE:
                DestroyWindow(hWnd);
                return 0;
            case WM.WM_DESTROY:
                PostQuitMessage(0);
                return 0;
            default:
                return DefWindowProcW(hWnd, msg, wParam, lParam);
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    public void Dispose() {
        if (ready && hwnd != 0)
            PostMessageW((HWND)(void*)hwnd, WM.WM_CLOSE, 0u, 0);
        thread?.Join(3000);
        bridge.Dispose();
        closed = true;
    }

    /// <summary>Double-buffered shared textures between the game device and the mirror device (port of MoK's bridge).</summary>
    private sealed class SharedFrameBridge : IDisposable {
        private ID3D11Device* device;
        private ID3D11Texture2D* texA;
        private ID3D11Texture2D* texB;
        private D3D11_TEXTURE2D_DESC desc;
        private nint handleA;
        private nint handleB;
        private int generation;
        private int publishedIndex = -1;
        private int writeIndex;
        private int recreateCooldown;

        public int PublishedIndex => Volatile.Read(ref publishedIndex);

        public void Initialize(ID3D11Device* gameDevice) => device = gameDevice;

        public int Snapshot(out nint h0, out nint h1) {
            var gen = Volatile.Read(ref generation);
            h0 = Volatile.Read(ref handleA);
            h1 = Volatile.Read(ref handleB);
            return gen;
        }

        public bool Publish(ID3D11DeviceContext* context, ID3D11Texture2D* source) {
            if (device == null || source == null)
                return false;
            D3D11_TEXTURE2D_DESC srcDesc;
            source->GetDesc(&srcDesc);
            if (srcDesc.SampleDesc.Count != 1)
                return false;
            if (texA == null || srcDesc.Width != desc.Width || srcDesc.Height != desc.Height || srcDesc.Format != desc.Format) {
                if (recreateCooldown > 0) {
                    recreateCooldown--;
                    return false;
                }
                Recreate(&srcDesc);
                if (texA == null) {
                    recreateCooldown = 300;
                    return false;
                }
            }

            var target = writeIndex == 0 ? texA : texB;
            context->CopyResource((ID3D11Resource*)target, (ID3D11Resource*)source);
            context->Flush();
            Volatile.Write(ref publishedIndex, writeIndex);
            writeIndex = 1 - writeIndex;
            return true;
        }

        private void Recreate(D3D11_TEXTURE2D_DESC* sourceDesc) {
            ReleaseTextures();
            var d = *sourceDesc;
            d.MipLevels = 1;
            d.ArraySize = 1;
            d.Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT;
            d.BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET);
            d.CPUAccessFlags = 0;
            d.MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_SHARED;
            if (!TryCreate(&d, ref texA, out var hA) || !TryCreate(&d, ref texB, out var hB)) {
                ReleaseTextures();
                DvLog.Warn("mirror: shared texture pair creation failed");
                return;
            }

            desc = d;
            Volatile.Write(ref handleA, hA);
            Volatile.Write(ref handleB, hB);
            Volatile.Write(ref publishedIndex, -1);
            writeIndex = 0;
            Volatile.Write(ref generation, generation + 1);
        }

        private bool TryCreate(D3D11_TEXTURE2D_DESC* d, ref ID3D11Texture2D* texture, out nint handle) {
            handle = 0;
            fixed (ID3D11Texture2D** tex = &texture) {
                var hr = device->CreateTexture2D(d, null, tex);
                if (FAILED(hr)) {
                    texture = null;
                    return false;
                }
            }

            IDXGIResource* resource = null;
            if (FAILED(texture->QueryInterface(__uuidof<IDXGIResource>(), (void**)&resource)))
                return false;
            HANDLE h = default;
            var hrHandle = resource->GetSharedHandle(&h);
            resource->Release();
            if (FAILED(hrHandle))
                return false;
            handle = (nint)h.Value;
            return true;
        }

        private void ReleaseTextures() {
            if (texA != null) { texA->Release(); texA = null; }
            if (texB != null) { texB->Release(); texB = null; }
            Volatile.Write(ref handleA, 0);
            Volatile.Write(ref handleB, 0);
            Volatile.Write(ref publishedIndex, -1);
            Volatile.Write(ref generation, generation + 1);
            desc = default;
        }

        public void Dispose() {
            ReleaseTextures();
            device = null;
        }
    }
}
