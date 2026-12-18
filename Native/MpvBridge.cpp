#include <windows.h>
#include <d3d11.h>
#include <dxgi1_3.h>
#include <wrl/client.h>
#include <mpv/client.h>
#include <mpv/render.h>
#include <atomic>
#include <thread>
#include <memory>
#include <cmath>

using Microsoft::WRL::ComPtr;

// Windows App SDK ISwapChainPanelNative (not the UWP interface).
struct __declspec(uuid("63aad0b8-7c24-40ff-85a8-640d944cc325")) Panel : IUnknown {
    virtual HRESULT STDMETHODCALLTYPE SetSwapChain(IDXGISwapChain*) = 0;
};

struct Snapshot {
    double position, duration, cache, avsync;
    int width, height, loaded, buffering, ended, error, frames, hardware;
    long long firstMs, lastFrameMs;
};

struct Engine {
    ComPtr<ID3D11Device> device;
    ComPtr<IDXGISwapChain1> chain;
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

    int init(int width, int height) {
        if (!wake) return -100;
        HRESULT hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT,
            nullptr, 0, D3D11_SDK_VERSION, &device, nullptr, nullptr);
        if (FAILED(hr)) return hr;
        ComPtr<IDXGIDevice> dx;
        ComPtr<IDXGIAdapter> adapter;
        ComPtr<IDXGIFactory2> factory;
        if (FAILED(device.As(&dx)) || FAILED(dx->GetAdapter(&adapter)) ||
            FAILED(adapter->GetParent(IID_PPV_ARGS(&factory)))) return -101;
        DXGI_SWAP_CHAIN_DESC1 desc{};
        desc.Width = width;
        desc.Height = height;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.SampleDesc.Count = 1;
        desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        desc.BufferCount = 2;
        desc.Scaling = DXGI_SCALING_STRETCH;
        desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL;
        desc.AlphaMode = DXGI_ALPHA_MODE_IGNORE;
        hr = factory->CreateSwapChainForComposition(device.Get(), &desc, nullptr, &chain);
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
            {MPV_RENDER_PARAM_D3D11_INIT_PARAMS, &init}, {}
        };
        rc = mpv_render_context_create(&context,core,params);
        if (rc<0) return rc;
        mpv_render_context_set_update_callback(context, [](void* p) {
            SetEvent(static_cast<Engine*>(p)->wake);
        }, this);
        const char* names[] = {"time-pos","duration","demuxer-cache-duration","avsync","dwidth","dheight",
            "paused-for-cache","eof-reached","hwdec-current"};
        for (int i=0;i<9;i++)
            mpv_observe_property(core,i+1,names[i],i<4?MPV_FORMAT_DOUBLE:i<6?MPV_FORMAT_INT64:i<8?MPV_FORMAT_FLAG:MPV_FORMAT_STRING);
        renderer = std::thread([this]{ render(); });
        return 0;
    }

    void render() {
        // Do not call blocking client APIs on the rendering thread.
        while (WaitForSingleObject(wake,INFINITE)==WAIT_OBJECT_0 && !stopping) {
            if (!(mpv_render_context_update(context)&MPV_RENDER_UPDATE_FRAME)) continue;
            mpv_render_frame_info info{};
            mpv_render_context_get_info(context,{MPV_RENDER_PARAM_NEXT_FRAME_INFO,&info});
            ComPtr<ID3D11Texture2D> texture;
            HRESULT hr = chain->GetBuffer(0, IID_PPV_ARGS(&texture));
            if (FAILED(hr)) { renderError=hr; break; }
            struct { ID3D11Texture2D* tex; } target{texture.Get()};
            mpv_render_param params[] = {{MPV_RENDER_PARAM_D3D11_FBO,&target},{}};
            int rc = mpv_render_context_render(context,params);
            if (rc<0) { renderError=rc; break; }
            hr = chain->Present(1,0);
            if (FAILED(hr)) { renderError=hr; break; }
            if ((info.flags&MPV_RENDER_FRAME_INFO_PRESENT) && !(info.flags&MPV_RENDER_FRAME_INFO_REDRAW)) {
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
            if (e->event_id==MPV_EVENT_FILE_LOADED) state.loaded=1;
            if (e->event_id==MPV_EVENT_END_FILE) {
                auto end=static_cast<mpv_event_end_file*>(e->data);
                if (end->reason==MPV_END_FILE_REASON_ERROR) state.error=end->error?end->error:-103;
                if (end->reason==MPV_END_FILE_REASON_EOF) state.ended=1;
            }
            if (e->event_id!=MPV_EVENT_PROPERTY_CHANGE) continue;
            auto prop=static_cast<mpv_event_property*>(e->data);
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
            }
        }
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
API int engine_load(Engine* e,const char* url) {
    e->started=GetTickCount64();
    const char* cmd[]={"loadfile",url,"replace",nullptr};
    return mpv_command_async(e->core,0,cmd);
}
API void engine_set(Engine* e,const char* name,double value) {
    mpv_set_property_async(e->core,0,name,MPV_FORMAT_DOUBLE,&value);
}
API void engine_pause(Engine* e,int paused) {
    mpv_set_property_async(e->core,0,"pause",MPV_FORMAT_FLAG,&paused);
}
API void engine_poll(Engine* e,Snapshot* s) { e->poll(); *s=e->state; }
// The statistics reader owns its client until mpv_destroy, even if playback changes.
API mpv_handle* engine_info_client(Engine* e) { return mpv_create_client(e->core, nullptr); }
API void engine_destroy(Engine* e) { delete e; }
