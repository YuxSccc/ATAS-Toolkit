// One request on inherited pipes, one cropped BGRA result. No desktop capture,
// enumeration, file access, foreground changes or synthetic input.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <dwmapi.h>
#include <d3d11.h>
#include <dxgi.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <cstdio>
#include <fcntl.h>
#include <io.h>

using namespace winrt;
using namespace winrt::Windows::Graphics::Capture;
using namespace winrt::Windows::Graphics::DirectX;

namespace {
    // Sent by the ATAS plugin, never by the review client.
    struct Request {
        uint64_t hwnd;
        uint32_t pid, dpi;
        RECT crop;
        int32_t markX, markY;
        uint32_t code;
    };
    static_assert(sizeof(Request) == 48);
    bool bounds(HWND window, Request const& r, int width, int height, RECT& out) {
        DWORD pid = 0;
        if (!window || !GetWindowThreadProcessId(window, &pid) || pid != r.pid ||
            GetAncestor(window, GA_ROOT) != window || !IsWindowVisible(window) || IsIconic(window) ||
            GetDpiForWindow(window) != r.dpi) return false;
        DWORD cloaked = 0;
        if (FAILED(DwmGetWindowAttribute(window, DWMWA_CLOAKED, &cloaked, sizeof(cloaked))) || cloaked)
            return false;
        RECT client{};
        POINT origin{};
        if (!GetClientRect(window, &client) || !ClientToScreen(window, &origin)) return false;
        OffsetRect(&client, origin.x, origin.y);
        RECT sub{};
        if (!IntersectRect(&sub, &client, &r.crop) || !EqualRect(&sub, &r.crop)) return false;
        auto matches = [&](RECT const& b) {
            return b.right - b.left == width && b.bottom - b.top == height;
        };
        if (FAILED(DwmGetWindowAttribute(window, DWMWA_EXTENDED_FRAME_BOUNDS, &out, sizeof(out))) ||
            !matches(out)) {
            if (!GetWindowRect(window, &out) || !matches(out)) {
                if (!matches(client)) return false;
                out = client;
            }
        }
        return IntersectRect(&sub, &out, &r.crop) && EqualRect(&sub, &r.crop);
    }

    // A small two-tone registration strip inside the plugin panel. A previous
    // tab, a stale swap chain, a blank window or an incorrect crop must fail.
    bool marked(D3D11_MAPPED_SUBRESOURCE const& map, Request const& r) {
        auto line = static_cast<BYTE const*>(map.pData) + (r.markY + 2) * map.RowPitch;
        for (unsigned i = 0; i < 24; ++i) {
            auto pixel = line + (r.markX + 3 * i + 1) * 4;
            int greenMinusRed = int(pixel[1]) - int(pixel[2]);
            if ((r.code >> i) & 1 ? greenMinusRed < 30 : greenMinusRed > -20) return false;
        }
        return true;
    }

    int capture(Request const& r) {
        auto window = reinterpret_cast<HWND>(r.hwnd);
        auto w = int64_t(r.crop.right) - r.crop.left, h = int64_t(r.crop.bottom) - r.crop.top;
        if (!window || w < 80 || h < 32 || w > 16384 || h > 16384 || w * h > 24000000 ||
            r.markX < 0 || r.markY < 0 || r.markX > w - 72 || r.markY > h - 4) return 2;
        DWORD pid = 0;
        if (!GetWindowThreadProcessId(window, &pid) || pid != r.pid || IsIconic(window) ||
            !IsWindowVisible(window) || GetAncestor(window, GA_ROOT) != window) return 3;
        if (!GraphicsCaptureSession::IsSupported()) return 4;

        auto factory = get_activation_factory<GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
        GraphicsCaptureItem item{nullptr};
        check_hresult(factory->CreateForWindow(window, guid_of<GraphicsCaptureItem>(), put_abi(item)));
        auto size = item.Size();
        RECT rect{};
        if (!bounds(window, r, size.Width, size.Height, rect)) return 3;
        com_ptr<ID3D11Device> device;
        com_ptr<ID3D11DeviceContext> context;
        check_hresult(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0, D3D11_SDK_VERSION,
            device.put(), nullptr, context.put()));
        com_ptr<IInspectable> interop;
        check_hresult(CreateDirect3D11DeviceFromDXGIDevice(device.as<IDXGIDevice>().get(), interop.put()));
        auto d3d = interop.as<Direct3D11::IDirect3DDevice>();
        auto pool = Direct3D11CaptureFramePool::CreateFreeThreaded(d3d,
            DirectXPixelFormat::B8G8R8A8UIntNormalized, 2, size);
        auto session = pool.CreateCaptureSession(item);
        session.IsCursorCaptureEnabled(false);
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = UINT(w);
        desc.Height = UINT(h);
        desc.ArraySize = desc.MipLevels = desc.SampleDesc.Count = 1;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.Usage = D3D11_USAGE_STAGING;
        desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        com_ptr<ID3D11Texture2D> staging;
        check_hresult(device->CreateTexture2D(&desc, nullptr, staging.put()));
        D3D11_BOX box{UINT(r.crop.left - rect.left), UINT(r.crop.top - rect.top), 0,
                      UINT(r.crop.right - rect.left), UINT(r.crop.bottom - rect.top), 1};
        session.StartCapture();
        auto deadline = GetTickCount64() + 1800;
        bool seen = false;
        while (GetTickCount64() < deadline) {
            auto frame = pool.TryGetNextFrame();
            if (!frame) { Sleep(12); continue; }
            seen = true;
            RECT now{};
            if (frame.ContentSize() != size || !bounds(window, r, size.Width, size.Height, now) ||
                !EqualRect(&rect, &now)) return 3;
            auto access = frame.Surface().as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
            com_ptr<ID3D11Texture2D> source;
            check_hresult(access->GetInterface(__uuidof(ID3D11Texture2D), source.put_void()));
            D3D11_TEXTURE2D_DESC actual{};
            source->GetDesc(&actual);
            if (box.right > actual.Width || box.bottom > actual.Height || actual.Format != desc.Format) return 3;
            context->CopySubresourceRegion(staging.get(), 0, 0, 0, 0, source.get(), 0, &box);
            D3D11_MAPPED_SUBRESOURCE map{};
            check_hresult(context->Map(staging.get(), 0, D3D11_MAP_READ, 0, &map));
            if (!marked(map, r)) { context->Unmap(staging.get(), 0); continue; }
            auto stamp = frame.SystemRelativeTime().count();
            session.Close();
            if (fwrite(&stamp, sizeof(stamp), 1, stdout) != 1) return 7;
            for (int y = 0; y < h; ++y) {
                auto row = static_cast<BYTE const*>(map.pData) + y * map.RowPitch;
                if (fwrite(row, 4, size_t(w), stdout) != size_t(w)) return 7;
            }
            context->Unmap(staging.get(), 0);
            return fflush(stdout) ? 7 : 0;
        }
        return seen ? 6 : 5;
    }
}

int main() {
    try {
        SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        _setmode(_fileno(stdin), _O_BINARY);
        _setmode(_fileno(stdout), _O_BINARY);
        Request request{};
        DWORD owner = 0;
        if (fread(&request, sizeof(request), 1, stdin) != 1 ||
            !GetNamedPipeServerProcessId(GetStdHandle(STD_INPUT_HANDLE), &owner) || owner != request.pid ||
            !GetNamedPipeServerProcessId(GetStdHandle(STD_OUTPUT_HANDLE), &owner) || owner != request.pid) return 2;
        init_apartment(apartment_type::multi_threaded);
        return capture(request);
    } catch (hresult_error const& e) {
        fprintf(stderr, "WGC HRESULT 0x%08X\n", unsigned(e.code().value));
        return 8;
    } catch (...) { return 9; }
}
