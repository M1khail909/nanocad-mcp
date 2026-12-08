// Standalone prototype. Not registered as an MCP tool and never injected into CAD.
#include <windows.h>
#include <d3d11.h>
#include <dwmapi.h>
#include <dxgi.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <winrt/Windows.Graphics.Imaging.h>
#include <winrt/Windows.Storage.h>
#include <winrt/Windows.Storage.Streams.h>
#include <filesystem>
#include <iostream>
#include <cstring>
#include <string>
#include <string_view>
#include <chrono>
#include <algorithm>
#include <utility>

using namespace winrt;
using namespace winrt::Windows::Graphics::Capture;
using namespace winrt::Windows::Graphics::DirectX;
using namespace winrt::Windows::Graphics::DirectX::Direct3D11;
using namespace winrt::Windows::Graphics::Imaging;
using namespace winrt::Windows::Storage;
using namespace winrt::Windows::Storage::Streams;

namespace {
constexpr int64_t MaxFramePixels = 16'000'000;

struct CaptureDiagnostics {
    const char* stage = "arguments";
    const char* backend = "wgc_hardware";
    std::string wgcFailure;
    std::string fallbackFailure;
    int32_t wgcHresult = 0;
    int32_t fallbackHresult = 0;
    UINT windowDpi = 0;
    int itemWidth = 0, itemHeight = 0;
    int contentWidth = 0, contentHeight = 0;
    int surfaceWidth = 0, surfaceHeight = 0;
    int poolResizes = 0;
};

struct CaptureFailure : std::runtime_error {
    explicit CaptureFailure(const char* reason) : std::runtime_error(reason) { }
};

bool BoundedSize(int width, int height) {
    return width > 0 && height > 0 && static_cast<int64_t>(width) * height <= MaxFramePixels;
}

int64_t CaptureClock() {
    LARGE_INTEGER frequency{}, counter{};
    if (!QueryPerformanceFrequency(&frequency) || !QueryPerformanceCounter(&counter))
        throw CaptureFailure("capture_clock_unavailable");
    return static_cast<int64_t>(static_cast<long double>(counter.QuadPart) * 10'000'000 / frequency.QuadPart);
}

void WriteDiagnostics(const CaptureDiagnostics& diagnostics) {
    std::cout << "\"diagnostics\":{\"stage\":\"" << diagnostics.stage
              << "\",\"backend\":\"" << diagnostics.backend << "\",\"window_dpi\":" << diagnostics.windowDpi
              << ",\"item_width\":" << diagnostics.itemWidth << ",\"item_height\":" << diagnostics.itemHeight
              << ",\"content_width\":" << diagnostics.contentWidth << ",\"content_height\":" << diagnostics.contentHeight
              << ",\"surface_width\":" << diagnostics.surfaceWidth << ",\"surface_height\":" << diagnostics.surfaceHeight
              << ",\"pool_resizes\":" << diagnostics.poolResizes
              << ",\"wgc_failure\":\"" << diagnostics.wgcFailure << "\",\"wgc_hresult\":" << diagnostics.wgcHresult
              << ",\"fallback_failure\":\"" << diagnostics.fallbackFailure << "\",\"fallback_hresult\":" << diagnostics.fallbackHresult << '}';
}
}

uint64_t Number(const wchar_t* value) {
    std::wstring text(value);size_t count=0;
    if(text.empty()||text.find_first_not_of(L"0123456789")!=std::wstring::npos)throw std::invalid_argument("integer");
    const auto result=std::stoull(text,&count);
    if(count!=text.size())throw std::invalid_argument("integer");
    return result;
}
void CheckTarget(HWND window,DWORD pid,uint64_t ticks) {
    DWORD owner=0;GetWindowThreadProcessId(window,&owner);
    DWORD cloaked = 0;
    if(!IsWindow(window)||GetAncestor(window,GA_ROOT)!=window||owner!=pid||!IsWindowVisible(window)||IsIconic(window)||!MonitorFromWindow(window,MONITOR_DEFAULTTONULL)||
        (SUCCEEDED(DwmGetWindowAttribute(window,DWMWA_CLOAKED,&cloaked,sizeof(cloaked)))&&cloaked))throw CaptureFailure("window_unavailable");
    handle process(OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION,FALSE,pid));
    if(!process)throw CaptureFailure("process_unavailable");
    FILETIME start{},end{},kernel{},user{};
    check_bool(GetProcessTimes(process.get(),&start,&end,&kernel,&user));
    const uint64_t actual=(static_cast<uint64_t>(start.dwHighDateTime)<<32)|start.dwLowDateTime;
    if(actual+504911232000000000ULL!=ticks)throw CaptureFailure("process_identity_changed");
}

struct ViewportUnavailable : std::runtime_error {
    explicit ViewportUnavailable(const char* reason) : std::runtime_error(reason) { }
};

struct ViewportTarget {
    HWND window;
    int width, height;
};

RECT ViewportInFrame(HWND window, DWORD pid, ViewportTarget viewport, int width, int height, const RECT* region) {
    DWORD owner = 0;
    GetWindowThreadProcessId(viewport.window, &owner);
    RECT frame{}, client{};
    if (owner != pid || !IsChild(window, viewport.window) || !IsWindowVisible(viewport.window))
        throw ViewportUnavailable("native_window_not_visible_child");
    if (FAILED(DwmGetWindowAttribute(window, DWMWA_EXTENDED_FRAME_BOUNDS, &frame, sizeof(frame))) ||
        frame.right - frame.left != width || frame.bottom - frame.top != height)
        throw ViewportUnavailable("dwm_frame_size_mismatch");
    if (!GetClientRect(viewport.window, &client)) throw ViewportUnavailable("viewport_client_rect_unavailable");

    POINT corners[]{{client.left, client.top}, {client.right, client.bottom}};
    SetLastError(ERROR_SUCCESS);
    if (!MapWindowPoints(viewport.window, nullptr, corners, 2) && GetLastError() != ERROR_SUCCESS)
        throw ViewportUnavailable("viewport_pixel_origin_unavailable");
    // DWM bounds and WGC frame size must describe the same physical rectangle.
    RECT crop{corners[0].x - frame.left, corners[0].y - frame.top,
        corners[1].x - frame.left, corners[1].y - frame.top};
    if (crop.left < 0 || crop.top < 0 || crop.right > width || crop.bottom > height)
        throw ViewportUnavailable("viewport_outside_frame");
    // The bridge already mapped region coordinates to physical pixels.
    // Layout tabs may occupy space below the rendering canvas.
    if (crop.right - crop.left != viewport.width ||
        (!region && crop.bottom - crop.top != viewport.height) ||
        (region && crop.bottom - crop.top < viewport.height))
        throw ViewportUnavailable("viewport_client_size_mismatch");
    return crop;
}

com_ptr<ID3D11Texture2D> SurfaceTexture(const IDirect3DSurface& surface) {
    using Access = ::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess;
    com_ptr<ID3D11Texture2D> texture;
    check_hresult(surface.as<Access>()->GetInterface(__uuidof(ID3D11Texture2D), texture.put_void()));
    return texture;
}

IDirect3DSurface CropSurface(const com_ptr<ID3D11Texture2D>& source, const com_ptr<ID3D11Device>& device, const RECT& crop) {
    D3D11_TEXTURE2D_DESC description{};
    source->GetDesc(&description);
    if (static_cast<UINT>(crop.right) > description.Width || static_cast<UINT>(crop.bottom) > description.Height)
        throw ViewportUnavailable("crop_outside_surface");
    description.Width = static_cast<UINT>(crop.right - crop.left);
    description.Height = static_cast<UINT>(crop.bottom - crop.top);
    description.MipLevels = description.ArraySize = 1;
    description.Usage = D3D11_USAGE_DEFAULT;
    description.CPUAccessFlags = description.MiscFlags = 0;
    com_ptr<ID3D11Texture2D> cropped;
    check_hresult(device->CreateTexture2D(&description, nullptr, cropped.put()));
    com_ptr<ID3D11DeviceContext> context;
    device->GetImmediateContext(context.put());
    D3D11_BOX region{static_cast<UINT>(crop.left), static_cast<UINT>(crop.top), 0,
        static_cast<UINT>(crop.right), static_cast<UINT>(crop.bottom), 1};
    context->CopySubresourceRegion(cropped.get(), 0, 0, 0, 0, source.get(), 0, &region);
    winrt::Windows::Foundation::IInspectable result{nullptr};
    check_hresult(CreateDirect3D11SurfaceFromDXGISurface(cropped.as<IDXGISurface>().get(),
        reinterpret_cast<::IInspectable**>(put_abi(result))));
    return result.as<IDirect3DSurface>();
}

struct CaptureFrame {
    SoftwareBitmap bitmap;
    int64_t startedTicks;
    int64_t frameTicks;
    RECT crop;
};

void RequirePixels(const SoftwareBitmap& bitmap) {
    const int width = bitmap.PixelWidth(), height = bitmap.PixelHeight();
    if (!BoundedSize(width, height) || bitmap.BitmapPixelFormat() != BitmapPixelFormat::Bgra8)
        throw CaptureFailure("invalid_bitmap_layout");
    const uint32_t length = static_cast<uint32_t>(width * height * 4);
    Buffer pixels(length);
    bitmap.CopyToBuffer(pixels);
    const uint8_t* bytes = pixels.data();
    for (uint32_t i = 4; i < length; i += 4) {
        if (bytes[i] != bytes[0] || bytes[i + 1] != bytes[1] || bytes[i + 2] != bytes[2]) return;
    }
    throw CaptureFailure("blank_frame");
}

RECT CaptureCrop(HWND window, DWORD pid, const ViewportTarget& viewport, int width, int height, const RECT* region) {
    if (!viewport.window) return {0, 0, width, height};
    const auto viewportRect = ViewportInFrame(window, pid, viewport, width, height, region);
    if (!region) return viewportRect;
    return {viewportRect.left + region->left, viewportRect.top + region->top,
        viewportRect.left + region->right, viewportRect.top + region->bottom};
}

CaptureFrame CaptureWgc(HWND window, DWORD pid, uint64_t ticks, const ViewportTarget& viewport,
    const RECT* region, CaptureDiagnostics& diagnostics) {
    diagnostics.stage = "wgc_support";
    if (!GraphicsCaptureSession::IsSupported()) throw CaptureFailure("capture_unsupported");
    diagnostics.stage = "wgc_device";
    com_ptr<ID3D11Device> nativeDevice;
    const auto deviceFlags = D3D11_CREATE_DEVICE_BGRA_SUPPORT;
    auto result = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, deviceFlags,
        nullptr, 0, D3D11_SDK_VERSION, nativeDevice.put(), nullptr, nullptr);
    if (FAILED(result)) {
        diagnostics.wgcHresult = result;
        diagnostics.backend = "wgc_warp";
        nativeDevice = nullptr;
        check_hresult(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, deviceFlags,
            nullptr, 0, D3D11_SDK_VERSION, nativeDevice.put(), nullptr, nullptr));
    }
    auto dxgi = nativeDevice.as<IDXGIDevice>();
    winrt::Windows::Foundation::IInspectable inspectable{nullptr};
    check_hresult(CreateDirect3D11DeviceFromDXGIDevice(dxgi.get(), reinterpret_cast<::IInspectable**>(put_abi(inspectable))));
    const auto device = inspectable.as<IDirect3DDevice>();

    diagnostics.stage = "wgc_target";
    RECT initialWindow{};
    if (!GetWindowRect(window, &initialWindow)) throw CaptureFailure("window_rectangle_unavailable");
    GraphicsCaptureItem item{nullptr};
    const auto interop = get_activation_factory<GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
    check_hresult(interop->CreateForWindow(window, guid_of<GraphicsCaptureItem>(), put_abi(item)));
    auto poolSize = item.Size();
    diagnostics.itemWidth = poolSize.Width;
    diagnostics.itemHeight = poolSize.Height;
    if (!BoundedSize(poolSize.Width, poolSize.Height)) throw CaptureFailure("frame_size_limit");

    diagnostics.stage = "wgc_frame";
    handle signal(CreateEventW(nullptr, FALSE, FALSE, nullptr));
    check_bool(static_cast<bool>(signal));
    const auto format = DirectXPixelFormat::B8G8R8A8UIntNormalized;
    auto pool = Direct3D11CaptureFramePool::CreateFreeThreaded(device, format, 2, poolSize);
    auto arrived = pool.FrameArrived(auto_revoke, [event = signal.get()](auto const&, auto const&) { SetEvent(event); });
    auto session = pool.CreateCaptureSession(item);
    session.IsCursorCaptureEnabled(false);
    const auto startedTicks = CaptureClock();
    session.StartCapture();
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(4);
    while (std::chrono::steady_clock::now() < deadline) {
        if (WaitForSingleObject(signal.get(), 150) != WAIT_OBJECT_0) continue;
        auto frame = pool.TryGetNextFrame();
        if (!frame) continue;
        const auto frameTicks = frame.SystemRelativeTime().count();
        if (frameTicks < startedTicks) { frame.Close(); continue; }
        const auto content = frame.ContentSize();
        diagnostics.contentWidth = content.Width;
        diagnostics.contentHeight = content.Height;
        if (!BoundedSize(content.Width, content.Height)) throw CaptureFailure("frame_size_limit");
        auto surface = frame.Surface();
        auto texture = SurfaceTexture(surface);
        D3D11_TEXTURE2D_DESC storage{};
        texture->GetDesc(&storage);
        diagnostics.surfaceWidth = static_cast<int>(storage.Width);
        diagnostics.surfaceHeight = static_cast<int>(storage.Height);
        // ContentSize is authoritative. When it exceeds the backing texture,
        // the first frame is clipped and can only be replaced by a new frame.
        if (static_cast<UINT>(content.Width) > storage.Width || static_cast<UINT>(content.Height) > storage.Height) {
            if (content.Width == poolSize.Width && content.Height == poolSize.Height) {
                frame.Close();
                continue;
            }
            frame.Close();
            surface = nullptr;
            texture = nullptr;
            pool.Recreate(device, format, 2, content);
            poolSize = content;
            ++diagnostics.poolResizes;
            continue;
        }
        const auto crop = CaptureCrop(window, pid, viewport, content.Width, content.Height, region);
        // A smaller ContentSize leaves undefined pixels in the pooled texture.
        if (crop.left != 0 || crop.top != 0 || static_cast<UINT>(crop.right) != storage.Width || static_cast<UINT>(crop.bottom) != storage.Height)
            surface = CropSurface(texture, nativeDevice, crop);
        diagnostics.stage = "wgc_pixels";
        auto bitmap = SoftwareBitmap::CreateCopyFromSurfaceAsync(surface, BitmapAlphaMode::Ignore).get();
        frame.Close();
        session.Close();
        arrived.revoke();
        pool.Close();
        diagnostics.stage = "wgc_verify";
        CheckTarget(window, pid, ticks);
        RECT finalWindow{};
        if (!GetWindowRect(window, &finalWindow) || !EqualRect(&initialWindow, &finalWindow) || GetDpiForWindow(window) != diagnostics.windowDpi)
            throw CaptureFailure("window_moved_or_resized");
        const auto finalCrop = CaptureCrop(window, pid, viewport, content.Width, content.Height, region);
        if (!EqualRect(&crop, &finalCrop)) throw ViewportUnavailable("viewport_moved_during_capture");
        diagnostics.stage = "wgc_pixels";
        RequirePixels(bitmap);
        return {std::move(bitmap), startedTicks, frameTicks, crop};
    }
    throw CaptureFailure("no_complete_wgc_frame");
}

bool OnInputDesktop() {
    const auto input = OpenInputDesktop(0, FALSE, DESKTOP_READOBJECTS);
    if (!input) return false;
    wchar_t inputName[256]{}, currentName[256]{};
    const bool same = GetUserObjectInformationW(input, UOI_NAME, inputName, sizeof(inputName), nullptr) &&
        GetUserObjectInformationW(GetThreadDesktop(GetCurrentThreadId()), UOI_NAME, currentName, sizeof(currentName), nullptr) &&
        std::wstring_view(inputName) == currentName;
    CloseDesktop(input);
    return same;
}

RECT VisibleDesktopFrame(HWND window, DWORD pid, uint64_t ticks) {
    CheckTarget(window, pid, ticks);
    if (!OnInputDesktop() || GetAncestor(GetForegroundWindow(), GA_ROOT) != window)
        throw CaptureFailure("desktop_target_not_foreground");
    DWORD affinity = 0;
    if (!GetWindowDisplayAffinity(window, &affinity) || affinity != WDA_NONE)
        throw CaptureFailure("desktop_capture_affinity_unverified");
    RECT frame{};
    if (FAILED(DwmGetWindowAttribute(window, DWMWA_EXTENDED_FRAME_BOUNDS, &frame, sizeof(frame))) ||
        !BoundedSize(frame.right - frame.left, frame.bottom - frame.top))
        throw CaptureFailure("desktop_frame_unavailable");
    MONITORINFO display{};
    display.cbSize = sizeof(display);
    const auto monitor = MonitorFromRect(&frame, MONITOR_DEFAULTTONULL);
    if (!monitor || !GetMonitorInfoW(monitor, &display) || frame.left < display.rcMonitor.left || frame.top < display.rcMonitor.top ||
        frame.right > display.rcMonitor.right || frame.bottom > display.rcMonitor.bottom)
        throw CaptureFailure("desktop_target_not_fully_on_monitor");

    auto other = GetTopWindow(nullptr);
    int inspected = 0;
    for (; other && other != window && inspected < 2048; other = GetWindow(other, GW_HWNDNEXT), ++inspected) {
        if (!IsWindowVisible(other) || IsIconic(other)) continue;
        DWORD cloaked = 0;
        if (SUCCEEDED(DwmGetWindowAttribute(other, DWMWA_CLOAKED, &cloaked, sizeof(cloaked))) && cloaked) continue;
        RECT bounds{}, overlap{};
        // Use the entire rect for competing windows, including their borders.
        if (!GetWindowRect(other, &bounds) || IntersectRect(&overlap, &bounds, &frame))
            throw CaptureFailure("desktop_target_occluded");
    }
    if (other != window) throw CaptureFailure("desktop_z_order_unverified");
    return frame;
}

struct DesktopBitmap {
    HDC screen = GetDC(nullptr);
    HDC memory = nullptr;
    HBITMAP image = nullptr;
    HGDIOBJ previous = nullptr;
    ~DesktopBitmap() {
        if (previous && previous != HGDI_ERROR) SelectObject(memory, previous);
        if (image) DeleteObject(image);
        if (memory) DeleteDC(memory);
        if (screen) ReleaseDC(nullptr, screen);
    }
};

CaptureFrame CaptureDesktop(HWND window, DWORD pid, uint64_t ticks, const ViewportTarget& viewport,
    const RECT* region, CaptureDiagnostics& diagnostics) {
    diagnostics.stage = "desktop_visibility";
    check_hresult(DwmFlush());
    const auto before = VisibleDesktopFrame(window, pid, ticks);
    const auto crop = CaptureCrop(window, pid, viewport, before.right - before.left, before.bottom - before.top, region);
    const int width = crop.right - crop.left, height = crop.bottom - crop.top;
    diagnostics.stage = "desktop_pixels";
    DesktopBitmap dib;
    if (!dib.screen) throw CaptureFailure("desktop_dc_unavailable");
    dib.memory = CreateCompatibleDC(dib.screen);
    if (!dib.memory) throw CaptureFailure("desktop_memory_dc_unavailable");
    BITMAPINFO info{};
    info.bmiHeader.biSize = sizeof(info.bmiHeader);
    info.bmiHeader.biPlanes = 1;
    info.bmiHeader.biWidth = width;
    info.bmiHeader.biHeight = -height;
    info.bmiHeader.biBitCount = 32;
    info.bmiHeader.biCompression = BI_RGB;
    void* bits = nullptr;
    dib.image = CreateDIBSection(dib.memory, &info, DIB_RGB_COLORS, &bits, nullptr, 0);
    if (!dib.image || !bits) throw CaptureFailure("desktop_bitmap_unavailable");
    dib.previous = SelectObject(dib.memory, dib.image);
    if (!dib.previous || dib.previous == HGDI_ERROR) throw CaptureFailure("desktop_bitmap_selection_failed");

    const auto started = CaptureClock();
    // Recheck immediately around the screen read. Never encode or return the
    // bytes if focus, visibility, window identity or physical bounds changed.
    const auto start = VisibleDesktopFrame(window, pid, ticks);
    if (!EqualRect(&before, &start)) throw CaptureFailure("desktop_target_moved");
    if (!BitBlt(dib.memory, 0, 0, width, height, dib.screen, before.left + crop.left, before.top + crop.top, SRCCOPY | CAPTUREBLT) || !GdiFlush())
        throw CaptureFailure("desktop_bitblt_failed");
    const auto taken = CaptureClock();
    diagnostics.stage = "desktop_verify";
    const auto after = VisibleDesktopFrame(window, pid, ticks);
    if (!EqualRect(&before, &after) || GetDpiForWindow(window) != diagnostics.windowDpi)
        throw CaptureFailure("desktop_target_moved");
    const auto afterCrop = CaptureCrop(window, pid, viewport, after.right - after.left, after.bottom - after.top, region);
    if (!EqualRect(&crop, &afterCrop)) throw ViewportUnavailable("viewport_moved_during_capture");

    const auto length = static_cast<uint32_t>(width * height * 4);
    Buffer pixels(length);
    std::memcpy(pixels.data(), bits, length);
    pixels.Length(length);
    auto bitmap = SoftwareBitmap::CreateCopyFromBuffer(pixels, BitmapPixelFormat::Bgra8, width, height, BitmapAlphaMode::Ignore);
    diagnostics.stage = "desktop_pixels";
    RequirePixels(bitmap);
    diagnostics.backend = "desktop_bitblt";
    return {std::move(bitmap), started, taken, crop};
}

CaptureFrame Capture(HWND window, DWORD pid, uint64_t ticks, const ViewportTarget& viewport, const RECT* region,
    CaptureDiagnostics& diagnostics) {
    try { return CaptureWgc(window, pid, ticks, viewport, region, diagnostics); }
    catch (const CaptureFailure& error) {
        diagnostics.wgcFailure = error.what();
        const std::string_view stage(diagnostics.stage);
        if (stage == "wgc_target" || stage == "wgc_verify" || diagnostics.wgcFailure == "frame_size_limit") throw;
    }
    catch (const hresult_error& error) {
        diagnostics.wgcFailure = "windows_capture_error";
        diagnostics.wgcHresult = error.code();
        const std::string_view stage(diagnostics.stage);
        if (error.code() == E_ACCESSDENIED || stage == "wgc_target" || stage == "wgc_verify") throw;
    }
    try { return CaptureDesktop(window, pid, ticks, viewport, region, diagnostics); }
    catch (const CaptureFailure& error) { diagnostics.fallbackFailure = error.what(); throw; }
    catch (const hresult_error& error) {
        diagnostics.fallbackFailure = "windows_desktop_capture_error";
        diagnostics.fallbackHresult = error.code();
        throw;
    }
}

int wmain(int argc,wchar_t** argv) {
    SetErrorMode(SEM_FAILCRITICALERRORS|SEM_NOGPFAULTERRORBOX);
    if(argc==2&&std::wstring(argv[1])==L"--help") {
        std::cout<<"--capture <pid> <process_start_dotnet_ticks> <hwnd_decimal> <new_png_absolute_path> [--max-edge <pixels> [--viewport <hwnd> <width> <height> [--region <left> <top> <right> <bottom>]]]\n"
                    "One window frame via WGC, with a fully visible foreground window fallback. Caller authorizes the target and enforces the deadline.\n";
        return 0;
    }
    CaptureDiagnostics diagnostics;
    try {
        if((argc!=6&&argc!=8&&argc!=12&&argc!=17)||std::wstring(argv[1])!=L"--capture")throw std::invalid_argument("arguments");
        const auto maxEdge=argc>=8?Number(argv[7]):2048;
        if((argc>=8&&std::wstring(argv[6])!=L"--max-edge")||maxEdge<256||maxEdge>2048)throw std::invalid_argument("max_edge");
        const auto pid64=Number(argv[2]);if(pid64==0||pid64>MAXDWORD)throw std::invalid_argument("pid");
        const auto pid=static_cast<DWORD>(pid64);const auto ticks=Number(argv[3]);
        const auto window=reinterpret_cast<HWND>(static_cast<uintptr_t>(Number(argv[4])));
        ViewportTarget viewport{};
        RECT region{};
        const bool captureRegion = argc == 17;
        if (argc >= 12) {
            if (std::wstring(argv[8]) != L"--viewport") throw std::invalid_argument("viewport_argument");
            viewport.window = reinterpret_cast<HWND>(static_cast<uintptr_t>(Number(argv[9])));
            const auto width = Number(argv[10]);
            const auto height = Number(argv[11]);
            if (!viewport.window || width == 0 || height == 0 || width > INT_MAX || height > INT_MAX)
                throw ViewportUnavailable("invalid_viewport_dimensions");
            viewport.width = static_cast<int>(width);
            viewport.height = static_cast<int>(height);
        }
        if (captureRegion) {
            if (std::wstring(argv[12]) != L"--region") throw std::invalid_argument("region_argument");
            const auto left = Number(argv[13]), top = Number(argv[14]), right = Number(argv[15]), bottom = Number(argv[16]);
            if (left >= right || top >= bottom || right > static_cast<uint64_t>(viewport.width) || bottom > static_cast<uint64_t>(viewport.height))
                throw ViewportUnavailable("region_outside_viewport");
            region = RECT{static_cast<LONG>(left), static_cast<LONG>(top), static_cast<LONG>(right), static_cast<LONG>(bottom)};
        }
        const std::filesystem::path output(argv[5]);
        if(!output.is_absolute()||output.extension()!=L".png"||std::filesystem::exists(output)||!std::filesystem::is_directory(output.parent_path()))
            throw std::invalid_argument("new_png_path_required");
        diagnostics.stage = "target_identity";
        if (!SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2))
            throw CaptureFailure("physical_dpi_context_unavailable");
        CheckTarget(window, pid, ticks);
        diagnostics.windowDpi = GetDpiForWindow(window);
        if (!diagnostics.windowDpi) throw CaptureFailure("window_dpi_unavailable");
        init_apartment(apartment_type::multi_threaded);
        const auto frame = Capture(window, pid, ticks, viewport, captureRegion ? &region : nullptr, diagnostics);
        diagnostics.stage = "png_encode";
        auto folder=StorageFolder::GetFolderFromPathAsync(output.parent_path().wstring()).get();
        auto file=folder.CreateFileAsync(output.filename().wstring(),CreationCollisionOption::FailIfExists).get();
        auto stream=file.OpenAsync(FileAccessMode::ReadWrite).get();
        auto encoder=BitmapEncoder::CreateAsync(BitmapEncoder::PngEncoderId(),stream).get();
        const int sourceWidth = frame.crop.right - frame.crop.left;
        const int sourceHeight = frame.crop.bottom - frame.crop.top;
        const double scale=(std::min)(1.0,static_cast<double>(maxEdge)/(std::max)(sourceWidth,sourceHeight));
        const auto width=static_cast<uint32_t>((std::max)(1.0,sourceWidth*scale));
        const auto height=static_cast<uint32_t>((std::max)(1.0,sourceHeight*scale));
        encoder.BitmapTransform().ScaledWidth(width);encoder.BitmapTransform().ScaledHeight(height);
        encoder.SetSoftwareBitmap(frame.bitmap);encoder.FlushAsync().get();stream.Close();frame.bitmap.Close();
        diagnostics.stage = "result_verify";
        CheckTarget(window,pid,ticks);
        std::cout<<"{\"captured\":true,\"source\":\"windows_graphics_capture\",\"document_consistency\":\"unverified\",\"width\":"<<width
                 <<",\"height\":"<<height<<",\"source_width\":"<<sourceWidth<<",\"source_height\":"<<sourceHeight
                 <<",\"viewport_only\":"<<(viewport.window ? "true" : "false");
        if (captureRegion)
            std::cout<<",\"crop_pixels\":{\"left\":"<<region.left<<",\"top\":"<<region.top
                     <<",\"right\":"<<region.right<<",\"bottom\":"<<region.bottom<<"}";
        std::cout<<",\"capture_started_system_relative_ticks\":\""<<frame.startedTicks<<"\",\"frame_system_relative_ticks\":\""<<frame.frameTicks<<"\",\"pid\":"<<pid<<',';
        WriteDiagnostics(diagnostics);
        std::cout << "}\n";
        return 0;
    } catch (ViewportUnavailable const& error) {
        std::cout<<"{\"captured\":false,\"error\":\"viewport_unavailable\",\"reason\":\""<<error.what()<<"\",";
        WriteDiagnostics(diagnostics);
        std::cout << "}\n";
        return 4;
    } catch(hresult_error const& e) {
        std::cout<<"{\"captured\":false,\"error\":\"windows_capture_error\",\"hresult\":"<<static_cast<int32_t>(e.code())<<',';
    } catch (const CaptureFailure& error) {
        std::cout << "{\"captured\":false,\"error\":\"capture_failed\",\"reason\":\"" << error.what() << "\",";
    } catch (const std::exception&) {
        // Standard-library exceptions can include a private path.
        std::cout << "{\"captured\":false,\"error\":\"capture_failed\",";
    }
    WriteDiagnostics(diagnostics);
    std::cout << "}\n";
    return 3;
}
