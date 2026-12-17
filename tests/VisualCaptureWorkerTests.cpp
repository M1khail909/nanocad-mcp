#define wmain VisualWorkerEntryPoint
#include "../src/NanoCAD.VisualWorker/VisualWorker.cpp"
#undef wmain

namespace {
LRESULT CALLBACK PaintFixture(HWND window, UINT message, WPARAM wParam, LPARAM lParam) {
    if (message != WM_PAINT) return DefWindowProcW(window, message, wParam, lParam);
    PAINTSTRUCT paint{};
    const auto dc = BeginPaint(window, &paint);
    RECT left{0, 0, 160, 200}, right{160, 0, 320, 200};
    FillRect(dc, &left, GetSysColorBrush(COLOR_WINDOW));
    FillRect(dc, &right, GetSysColorBrush(COLOR_HIGHLIGHT));
    EndPaint(window, &paint);
    return 0;
}

struct FixtureWindow {
    HWND handle = nullptr;
    ~FixtureWindow() { if (handle) DestroyWindow(handle); }
};

template <typename Action>
void RequireRefusal(const char* reason, Action capture) {
    try { capture(); }
    catch (const CaptureFailure& error) {
        if (std::string_view(error.what()) == reason) return;
        throw;
    }
    throw std::runtime_error("unsafe capture was accepted");
}
}

int wmain() {
    try {
        if (!SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2)) return 1;
        init_apartment(apartment_type::multi_threaded);
        SoftwareBitmap solid(BitmapPixelFormat::Bgra8, 320, 200, BitmapAlphaMode::Ignore);
        RequireRefusal("blank_frame", [&] { RequirePixels(solid); });
        WNDCLASSW fixture{};
        fixture.lpfnWndProc = PaintFixture;
        fixture.hInstance = GetModuleHandleW(nullptr);
        fixture.lpszClassName = L"NanoCADMcpVisibleCaptureTest";
        if (!RegisterClassW(&fixture)) return 1;
        FixtureWindow target{CreateWindowExW(WS_EX_TOOLWINDOW, fixture.lpszClassName, L"MCP capture test",
            WS_POPUP, 80, 80, 320, 200, nullptr, nullptr, fixture.hInstance, nullptr)};
        if (!target.handle) return 1;
        ShowWindow(target.handle, SW_SHOW);
        UpdateWindow(target.handle);
        SetForegroundWindow(target.handle);
        if (GetForegroundWindow() != target.handle) {
            std::cout << "SKIP foreground-dependent capture checks\n";
            return 0;
        }

        FILETIME creation{}, end{}, kernel{}, user{};
        check_bool(GetProcessTimes(GetCurrentProcess(), &creation, &end, &kernel, &user));
        const uint64_t ticks = ((static_cast<uint64_t>(creation.dwHighDateTime) << 32) | creation.dwLowDateTime) + 504911232000000000ULL;
        CaptureDiagnostics diagnostics;
        diagnostics.windowDpi = GetDpiForWindow(target.handle);
        const auto pid = GetCurrentProcessId();
        const auto read = [&] { return CaptureDesktop(target.handle, pid, ticks, {}, nullptr, diagnostics); };
        const auto frame = read();
        if (frame.bitmap.PixelWidth() != 320 || frame.bitmap.PixelHeight() != 200 || std::string_view(diagnostics.backend) != "desktop_bitblt") return 1;
        std::cout << "PASS visible target returns usable pixels\n";
        RequireRefusal("process_identity_changed", [&] { CheckTarget(target.handle, pid, ticks + 1); });
        {
            FixtureWindow overlay{CreateWindowExW(WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TOOLWINDOW, fixture.lpszClassName,
                L"MCP capture occlusion test", WS_POPUP, 96, 96, 112, 80, nullptr, nullptr, fixture.hInstance, nullptr)};
            if (!overlay.handle || !SetWindowPos(overlay.handle, HWND_TOPMOST, 96, 96, 112, 80, SWP_NOACTIVATE | SWP_SHOWWINDOW)) return 1;
            RequireRefusal("desktop_target_occluded", [&] { read(); });
            std::cout << "PASS overlapping window refuses desktop capture\n";
        }
        check_bool(SetWindowDisplayAffinity(target.handle, WDA_MONITOR));
        RequireRefusal("desktop_capture_affinity_unverified", [&] { read(); });
        std::cout << "PASS protected window refuses desktop capture\n";
        return 0;
    } catch (const std::exception& error) {
        std::cerr << error.what() << '\n';
    } catch (const hresult_error& error) {
        std::cerr << static_cast<int32_t>(error.code()) << '\n';
    }
    return 1;
}
