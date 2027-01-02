#include <windows.h>
#include <d3d11.h>
#include <dxgi1_6.h>
#include <mutex>
#include <cstdio>
#include <wrl/client.h>
#include <mpv/client.h>
#include <mpv/render.h>
#include <atomic>
#include <thread>
#include <memory>
#include <cmath>

#ifdef _M_IX86
#include <filesystem>

extern "C" IMAGE_DOS_HEADER __ImageBase;
static std::string scRgbShaderPath() {
    // Resolve relative to the bridge, never the caller's working directory.
    std::wstring path(32768, L'\0');
    auto n = GetModuleFileNameW(reinterpret_cast<HMODULE>(&__ImageBase),path.data(),DWORD(path.size()));
    if (!n || n>=path.size()) return {};
    path.resize(n);
    auto shader = std::filesystem::path(path).replace_filename(L"DouyinScRGB.glsl");
    std::error_code error;
    return std::filesystem::is_regular_file(shader,error) ? shader.u8string() : std::string{};
}
#endif

using Microsoft::WRL::ComPtr;

// Windows App SDK ISwapChainPanelNative (not the UWP interface).
struct __declspec(uuid("63aad0b8-7c24-40ff-85a8-640d944cc325")) Panel : IUnknown {
    virtual HRESULT STDMETHODCALLTYPE SetSwapChain(IDXGISwapChain*) = 0;
};

// Values are shared with MpvBridge.HdrRenderer. Keep the snapshot ABI at 32 bits.
enum class HdrRenderer : int { None, GpuNext, GpuScaled };

struct Snapshot {
    double position, duration, cache, avsync;
    int width, height, loaded, buffering, ended, error, frames, hardware;
    long long firstMs, lastFrameMs;
    int transfer, bt2020, dolbyProfile, seeking, cacheKnown;
    int outputPeak, outputError;
    HdrRenderer hdrRenderer;
};

// Query the desktop containing this window, including on hybrid GPU systems.
// Do not infer HDR from bit depth, the EDID alone, or a different monitor.
struct DisplayInfo { int hdr, bits; float maxNits, fullFrameNits, minNits; };
extern "C" __declspec(dllexport) int engine_display(HWND window, DisplayInfo* info) {
    *info = {};
    HMONITOR monitor = MonitorFromWindow(window, MONITOR_DEFAULTTONEAREST);
    ComPtr<IDXGIFactory1> factory;
    HRESULT hr = CreateDXGIFactory1(IID_PPV_ARGS(&factory));
    if (FAILED(hr)) return hr;
    ComPtr<IDXGIAdapter1> adapter;
    for (UINT i=0; factory->EnumAdapters1(i,&adapter)==S_OK; ++i) {
        ComPtr<IDXGIOutput> out;
        for (UINT j=0; adapter->EnumOutputs(j,&out)==S_OK; ++j) {
            ComPtr<IDXGIOutput6> advanced;
            DXGI_OUTPUT_DESC1 desc{};
            if (FAILED(out.As(&advanced)) || FAILED(advanced->GetDesc1(&desc)) ||
                !desc.AttachedToDesktop || desc.Monitor!=monitor) continue;
            *info = {desc.ColorSpace==DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020,
                     int(desc.BitsPerColor),desc.MaxLuminance,desc.MaxFullFrameLuminance,desc.MinLuminance};
            return 0;
        }
    }
    return DXGI_ERROR_NOT_FOUND;
}

struct Engine {
    ComPtr<ID3D11Device> device;
    ComPtr<IDXGISwapChain1> chain, pendingChain;
    std::mutex surfaceLock;
    std::atomic<bool> changing{false}, redraw{false};
    std::atomic<int> presentedPeak{0};
    int targetPeak=0, pendingPeak=0, replies=0;
    bool optionFailed=false;
    mpv_handle* core = nullptr;
    mpv_render_context* context = nullptr;
    HANDLE wake = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    std::atomic<bool> stopping{false};
    std::atomic<int> frames{0}, renderError{0};
    std::atomic<long long> firstMs{0}, lastFrameMs{0};
    std::thread renderer;
    Snapshot state{};
    std::atomic<ULONGLONG> started{0};

    ~Engine() {
        stopping = true;
        SetEvent(wake);
        if (renderer.joinable()) renderer.join();
        if (context) {
            mpv_render_context_set_update_callback(context, nullptr, nullptr);
            mpv_render_context_free(context);
        }
        if (core) mpv_terminate_destroy(core);
        CloseHandle(wake);
    }

    HRESULT makeSurface(int width, int height, bool hdr, ComPtr<IDXGISwapChain1>& surface) {
        ComPtr<IDXGIDevice> dx;
        ComPtr<IDXGIAdapter> adapter;
        ComPtr<IDXGIFactory2> factory;
        if (FAILED(device.As(&dx)) || FAILED(dx->GetAdapter(&adapter)) ||
            FAILED(adapter->GetParent(IID_PPV_ARGS(&factory)))) return E_FAIL;
        DXGI_SWAP_CHAIN_DESC1 desc{};
        desc.Width = width;
        desc.Height = height;
        desc.Format = hdr ? DXGI_FORMAT_R16G16B16A16_FLOAT : DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.SampleDesc.Count = 1;
        desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        desc.BufferCount = 2;
        desc.Scaling = DXGI_SCALING_STRETCH;
        desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL;
        desc.AlphaMode = DXGI_ALPHA_MODE_IGNORE;
        HRESULT hr = factory->CreateSwapChainForComposition(device.Get(), &desc, nullptr, &surface);
        if (FAILED(hr) || !hdr) return hr;
        ComPtr<IDXGISwapChain3> advanced;
        UINT flags=0;
        constexpr auto scRGB = DXGI_COLOR_SPACE_RGB_FULL_G10_NONE_P709;
        if (FAILED(surface.As(&advanced)) ||
            FAILED(advanced->CheckColorSpaceSupport(scRGB, &flags)) ||
            !(flags & DXGI_SWAP_CHAIN_COLOR_SPACE_SUPPORT_FLAG_PRESENT)) return DXGI_ERROR_UNSUPPORTED;
        return advanced->SetColorSpace1(scRGB);
    }

    // Options are queued, never set synchronously from the render thread.
    // Keep the previous image on screen until the replacement has presented.
    void setTarget(const char* key, const char* value) {
        if (mpv_set_property_async(core, 100, key, MPV_FORMAT_STRING, &value) >= 0) ++replies;
        else optionFailed=true;
    }

#ifdef _M_IX86
    std::string scRgbShader;
#endif
    void setOutputOptions(int peak) {
        char value[16];
        snprintf(value,sizeof(value),"%d",peak);
        setTarget("target-peak",peak ? value : "auto");
        setTarget("target-trc",peak ? "scrgb" : "auto");
#ifdef _M_IX86
        // The classic renderer normalizes linear output to 10,000 nits.
        // Apply the DXGI scale only to HDR; clear the hook on SDR and rollback.
        setTarget("target-prim",peak ? "bt.709" : "auto");
        mpv_node file{};
        file.format=MPV_FORMAT_STRING;
        file.u.string=scRgbShader.data();
        mpv_node_list files{peak ? 1 : 0,&file,nullptr};
        mpv_node shaders{};
        shaders.format=MPV_FORMAT_NODE_ARRAY;
        shaders.u.list=&files;
        if (mpv_set_property_async(core,100,"glsl-shaders",MPV_FORMAT_NODE,&shaders)>=0) ++replies;
        else optionFailed=true;
#endif
    }

    int requestOutput(int peak) {
        if (replies || peak==targetPeak) return 0;
        if (peak && (state.hdrRenderer==HdrRenderer::None || state.outputError)) return E_NOTIMPL;
        DXGI_SWAP_CHAIN_DESC1 desc{};
        HRESULT hr=chain->GetDesc1(&desc);
        if (SUCCEEDED(hr)) hr=makeSurface(desc.Width,desc.Height,peak>0,pendingChain);
        if (FAILED(hr)) {
            pendingChain.Reset();
            state.outputError=hr;
            if (!peak) renderError=hr;
            return hr;
        }
        pendingPeak=peak;
        {
            std::lock_guard lock(surfaceLock);
            changing=true;
            presentedPeak=-1;
        }
        optionFailed=false;
        setOutputOptions(peak);
        if (!replies) finishOutput();
        return 0;
    }

    void finishOutput() {
        if (optionFailed) {
            state.outputError=E_FAIL;
            pendingChain.Reset();
            if (!pendingPeak) { renderError=E_FAIL; return; }
            // A partial update must not feed linear values to a UNORM target.
            pendingPeak=0;
            pendingChain=chain;
            if (targetPeak) {
                DXGI_SWAP_CHAIN_DESC1 desc{};
                if (FAILED(chain->GetDesc1(&desc)) ||
                    FAILED(makeSurface(desc.Width,desc.Height,false,pendingChain))) { renderError=E_FAIL; return; }
            }
            optionFailed=false;
            setOutputOptions(0);
            if (!replies) renderError=E_FAIL;
            return;
        }
        {
            std::lock_guard lock(surfaceLock);
            chain=std::move(pendingChain);
            targetPeak=pendingPeak;
            changing=false;
            redraw=true;
        }
        SetEvent(wake);
    }

    int init(int width, int height) {
        if (!wake) return -100;
        HRESULT hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT,
            nullptr, 0, D3D11_SDK_VERSION, &device, nullptr, nullptr);
        if (FAILED(hr)) return hr;
        hr = makeSurface(width,height,false,chain);
        if (FAILED(hr)) return hr;

        core = mpv_create();
        if (!core) return -102;
        const char* options[][2] = {
            {"config","no"}, {"load-scripts","no"}, {"ytdl","no"}, {"osc","no"},
            {"input-default-bindings","no"}, {"input-vo-keyboard","no"},
            {"sub-auto","no"}, {"audio-file-auto","no"},
            {"vo","libmpv"}, {"hwdec","d3d11va,auto-safe"}, {"pause","yes"},
            {"keep-open","yes"}, {"keepaspect","no"}, {"cache","yes"},
            {"cache-pause-initial","no"}, {"demuxer-readahead-secs","3"},
            {"demuxer-max-bytes","32MiB"}, {"network-timeout","7"},
            {"referrer","https://www.douyin.com/"}, {"terminal","no"}
        };
        for (auto& kv : options) mpv_set_option_string(core,kv[0],kv[1]);
        int rc = mpv_initialize(core);
        if (rc<0) return rc;
        // render_d3d11.h ABI: both init_params and fbo contain a single pointer.
        struct { ID3D11Device* device; } init{device.Get()};
        mpv_render_param params[] = {
            {MPV_RENDER_PARAM_API_TYPE, (void*)MPV_RENDER_API_TYPE_D3D11},
            {MPV_RENDER_PARAM_D3D11_INIT_PARAMS, &init},
            {MPV_RENDER_PARAM_RENDERER, (void*)MPV_RENDER_RENDERER_GPU_NEXT}, {}
        };
#ifdef _M_IX86
        // The pinned i686 libplacebo can fault on an 8-byte aligned D3D11
        // pass before returning an error (upstream libplacebo#388).
        params[2].data=(void*)MPV_RENDER_RENDERER_GPU;
        rc=mpv_render_context_create(&context,core,params);
        if (rc<0) return rc;
        scRgbShader=scRgbShaderPath();
        if (!scRgbShader.empty()) state.hdrRenderer=HdrRenderer::GpuScaled;
#else
        rc = mpv_render_context_create(&context,core,params);
        if (rc<0) {
            // Without the x86 scale hook, fall back to tone-mapped SDR.
            params[2].data=(void*)MPV_RENDER_RENDERER_GPU;
            rc=mpv_render_context_create(&context,core,params);
            if (rc<0) return rc;
        } else state.hdrRenderer=HdrRenderer::GpuNext;
#endif
        mpv_render_context_set_update_callback(context, [](void* p) {
            SetEvent(static_cast<Engine*>(p)->wake);
        }, this);
        const char* names[] = {"time-pos","duration","demuxer-cache-duration","avsync","dwidth","dheight",
            "paused-for-cache","eof-reached","hwdec-current"};
        for (int i=0;i<9;i++)
            mpv_observe_property(core,i+1,names[i],i<4?MPV_FORMAT_DOUBLE:i<6?MPV_FORMAT_INT64:i<8?MPV_FORMAT_FLAG:MPV_FORMAT_STRING);
        mpv_observe_property(core,10,"video-params/gamma",MPV_FORMAT_STRING);
        mpv_observe_property(core,11,"video-params/primaries",MPV_FORMAT_STRING);
        mpv_observe_property(core,12,"current-tracks/video/dolby-vision-profile",MPV_FORMAT_INT64);
        mpv_observe_property(core,13,"seeking",MPV_FORMAT_FLAG);
        renderer = std::thread([this]{ render(); });
        return 0;
    }

    void render() {
        // A frame submitted during a color switch is still awaiting its
        // first presentation. Count it once on the replacement surface.
        bool fresh=false;
        // Do not call blocking client APIs on the rendering thread.
        while (WaitForSingleObject(wake,INFINITE)==WAIT_OBJECT_0 && !stopping) {
            bool frame=(mpv_render_context_update(context)&MPV_RENDER_UPDATE_FRAME)!=0;
            ComPtr<IDXGISwapChain1> surface;
            int peak;
            {
                std::lock_guard lock(surfaceLock);
                if (!redraw.exchange(false) && !frame) continue;
                surface=chain;
                peak=targetPeak;
            }
            mpv_render_frame_info info{};
            mpv_render_context_get_info(context,{MPV_RENDER_PARAM_NEXT_FRAME_INFO,&info});
            ComPtr<ID3D11Texture2D> texture;
            HRESULT hr = surface->GetBuffer(0, IID_PPV_ARGS(&texture));
            if (FAILED(hr)) { renderError=hr; break; }
            struct { ID3D11Texture2D* tex; } target{texture.Get()};
            mpv_render_param params[] = {{MPV_RENDER_PARAM_D3D11_FBO,&target},{}};
            int rc = mpv_render_context_render(context,params);
            if (rc<0) { renderError=rc; break; }
            fresh |= frame && (info.flags&MPV_RENDER_FRAME_INFO_PRESENT) &&
                     !(info.flags&MPV_RENDER_FRAME_INFO_REDRAW);
            {
                std::lock_guard lock(surfaceLock);
                if (changing || surface.Get()!=chain.Get()) continue;
            }
            hr = surface->Present(1,0);
            if (FAILED(hr)) { renderError=hr; break; }
            {
                std::lock_guard lock(surfaceLock);
                if (!changing && surface.Get()==chain.Get()) presentedPeak=peak;
            }
            if (fresh) {
                fresh=false;
                auto now=GetTickCount64();
                lastFrameMs=now;
                if (!frames) firstMs=now-started;
                ++frames;
            }
        }
    }

    void poll() {
        while (auto e=mpv_wait_event(core,0)) {
            if (e->event_id==MPV_EVENT_NONE) break;
            if (e->event_id==MPV_EVENT_SET_PROPERTY_REPLY && e->reply_userdata==100 && replies) {
                optionFailed |= e->error<0;
                if (!--replies) finishOutput();
            }
            if (e->event_id==MPV_EVENT_COMMAND_REPLY && e->reply_userdata==101 && e->error<0)
                state.error=e->error;
            if (e->event_id==MPV_EVENT_FILE_LOADED) state.loaded=1;
            if (e->event_id==MPV_EVENT_END_FILE) {
                auto end=static_cast<mpv_event_end_file*>(e->data);
                if (end->reason==MPV_END_FILE_REASON_ERROR) state.error=end->error?end->error:-103;
                if (end->reason==MPV_END_FILE_REASON_EOF) state.ended=1;
            }
            if (e->event_id!=MPV_EVENT_PROPERTY_CHANGE) continue;
            auto prop=static_cast<mpv_event_property*>(e->data);
            if (e->reply_userdata==3) state.cacheKnown=prop->data && prop->format!=MPV_FORMAT_NONE;
            if (!prop->data || prop->format==MPV_FORMAT_NONE) continue;
            switch (e->reply_userdata) {
                case 1: state.position=*(double*)prop->data; break;
                case 2: state.duration=*(double*)prop->data; break;
                case 3: state.cache=*(double*)prop->data; break;
                case 4: state.avsync=*(double*)prop->data; break;
                case 5: state.width=(int)*(int64_t*)prop->data; break;
                case 6: state.height=(int)*(int64_t*)prop->data; break;
                case 7: state.buffering=*(int*)prop->data; break;
                case 8: state.ended=*(int*)prop->data; break;
                case 9: {
                    auto hw=*(char**)prop->data;
                    state.hardware=hw && strcmp(hw,"no") ? (!strcmp(hw,"d3d11va")?1:2) : 0;
                    break;
                }
                case 10: {
                    auto gamma=*(char**)prop->data;
                    if (gamma && *gamma && strcmp(gamma,"auto") && strcmp(gamma,"unknown"))
                        state.transfer=!strcmp(gamma,"pq") ? 2 : !strcmp(gamma,"hlg") ? 3 : 1;
                    break;
                }
                case 11: {
                    auto name=*(char**)prop->data;
                    state.bt2020=name && !strcmp(name,"bt.2020");
                    break;
                }
                case 12: state.dolbyProfile=int(*(int64_t*)prop->data); break;
                case 13: state.seeking=*(int*)prop->data; break;
            }
        }
        state.outputPeak=presentedPeak.load();
        state.frames=frames;
        state.firstMs=firstMs;
        state.lastFrameMs=lastFrameMs;
        if (renderError) state.error=renderError;
    }
};

#define API extern "C" __declspec(dllexport)
API int engine_create(int w,int h,Engine** output) noexcept {
    try {
        auto e=std::make_unique<Engine>();
        int rc=e->init(w,h);
        if (rc) return rc;
        *output=e.release();
        return 0;
    } catch (...) { return -104; }
}
API int engine_attach(Engine* e, IUnknown* panel) {
    ComPtr<Panel> native;
    HRESULT hr=panel->QueryInterface(IID_PPV_ARGS(&native));
    return FAILED(hr)?hr:native->SetSwapChain(e?e->chain.Get():nullptr);
}
API int engine_output(Engine* e,int peak) {
    return e->requestOutput(peak);
}
API int engine_load_at(Engine* e,const char* url,long long startMs) {
    e->started=GetTickCount64();
    // A file-local start avoids a second, post-first-frame seek (and another
    // round of HTTP range probes). It is not reapplied on manual loops.
    char start[64];
    snprintf(start,sizeof(start),"start=%lld.%03lld",startMs/1000,startMs%1000);
    const char* cmd[]={"loadfile",url,"replace","-1",startMs>0 ? start : nullptr,nullptr};
    return mpv_command_async(e->core,101,cmd);
}
API void engine_set(Engine* e,const char* name,double value) {
    mpv_set_property_async(e->core,0,name,MPV_FORMAT_DOUBLE,&value);
}
API void engine_pause(Engine* e,int paused) {
    mpv_set_property_async(e->core,0,"pause",MPV_FORMAT_FLAG,&paused);
}
API void engine_poll_v2(Engine* e,Snapshot* s) { e->poll(); *s=e->state; }
// The statistics reader owns its client until mpv_destroy, even if playback changes.
API mpv_handle* engine_info_client(Engine* e) { return mpv_create_client(e->core, nullptr); }
// Queue the shot at right-click, before the menu opens. A dedicated client
// keeps the result independent of playback polling and subsequent navigation.
API mpv_handle* engine_capture(Engine* e) {
    auto client = mpv_create_client(e->core, nullptr);
    if (!client) return nullptr;
    const char* args[] = {"screenshot-raw", "video", nullptr};
    if (mpv_command_async(client, 1, args) >= 0) return client;
    mpv_destroy(client);
    return nullptr;
}

// The returned pixels belong to the reply until the caller destroys client.
API const void* capture_pixels(mpv_handle* client, int* width, int* height, int* stride) {
    auto deadline = GetTickCount64() + 5000;
    for (;;) {
        auto now = GetTickCount64();
        if (now >= deadline) return nullptr;
        auto event = mpv_wait_event(client, (deadline - now) / 1000.0);
        if (event->event_id == MPV_EVENT_SHUTDOWN || event->event_id == MPV_EVENT_NONE) return nullptr;
        if (event->event_id != MPV_EVENT_COMMAND_REPLY || event->reply_userdata != 1) continue;
        if (event->error < 0 || !event->data) return nullptr;
        auto& result = static_cast<mpv_event_command*>(event->data)->result;
        if (result.format != MPV_FORMAT_NODE_MAP) return nullptr;
        auto map = result.u.list;
        mpv_byte_array* pixels = nullptr;
        const char* format = nullptr;
        int64_t w = 0, h = 0, pitch = 0;
        for (int i = 0; i < map->num; ++i) {
            auto key = map->keys[i];
            auto& value = map->values[i];
            if (value.format == MPV_FORMAT_INT64) {
                if (!strcmp(key,"w")) w = value.u.int64;
                if (!strcmp(key,"h")) h = value.u.int64;
                if (!strcmp(key,"stride")) pitch = value.u.int64;
            }
            if (!strcmp(key,"format") && value.format == MPV_FORMAT_STRING) format = value.u.string;
            if (!strcmp(key,"data") && value.format == MPV_FORMAT_BYTE_ARRAY) pixels = value.u.ba;
        }
        if (!pixels || !format || (strcmp(format,"bgr0") && strcmp(format,"bgra")) ||
            w <= 0 || w > 16384 || h <= 0 || h > 16384 || w*h > 40000000 ||
            pitch < w*4 || pitch > INT_MAX || pixels->size < size_t((h-1)*pitch+w*4)) return nullptr;
        *width = int(w);
        *height = int(h);
        *stride = int(pitch);
        return pixels->data;
    }
}
API void engine_destroy(Engine* e) { delete e; }
