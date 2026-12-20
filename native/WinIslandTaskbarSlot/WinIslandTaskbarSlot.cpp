// WinIsland Taskbar Slot - self-contained explorer helper (no Windhawk).
//
// Loads into explorer.exe (WinIsland injects it with SetWindowsHookEx), attaches
// through XAML Diagnostics (InitializeXamlDiagnosticsEx, the same vector
// TranslucentTB/ExplorerTAP uses), watches the taskbar visual tree and sets a
// horizontal Margin on Taskbar.TaskbarFrame so the Start button + app icons are
// pushed aside, leaving a clear slot for the embedded island.
//
// Only XAML Diagnostics COM (xamlom.h) is used - no function hooks, no PDB
// symbols, no WinRT projection. All element access goes through
// IVisualTreeService::CreateInstance / SetProperty, guarded so a failure can
// never crash explorer.

#include <windows.h>
#include <initguid.h>
#include <xamlom.h>
#include <ocidl.h>
#include <ole2.h>
#include <shlobj.h>
#include <strsafe.h>
#include <stdio.h>
#include <string>

// {7B4E9A21-3C6D-4F8A-9E15-2A8C4D6F0B31}
DEFINE_GUID(CLSID_TAPSite,
    0x7b4e9a21, 0x3c6d, 0x4f8a, 0x9e, 0x15, 0x2a, 0x8c, 0x4d, 0x6f, 0x0b, 0x31);

typedef HRESULT(WINAPI* PFN_InitializeXamlDiagnosticsEx)(
    LPCWSTR connectionName, DWORD processId, LPCWSTR reserved1,
    LPCWSTR tapDllPath, REFCLSID tapClsid, LPCWSTR reserved2);

static HMODULE g_module = nullptr;
static volatile LONG g_lockCount = 0;
static HWND g_timerWnd = nullptr;
static class TAPSite* g_instance = nullptr;

// ---------------------------------------------------------------------------
// Config: %LocalAppData%\WinIsland\taskbar-slot.ini
//   enabled=1
//   width=240
//   side=left
// ---------------------------------------------------------------------------
struct SlotConfig {
    bool enabled = false;
    int width = 0;
    bool right = false;
};

static SlotConfig ReadConfig() {
    SlotConfig cfg;
    wchar_t path[MAX_PATH];
    if (FAILED(SHGetFolderPathW(nullptr, CSIDL_LOCAL_APPDATA, nullptr, 0, path))) {
        return cfg;
    }
    StringCchCatW(path, MAX_PATH, L"\\WinIsland\\taskbar-slot.ini");
    FILE* f = nullptr;
    if (_wfopen_s(&f, path, L"r") != 0 || !f) return cfg;
    wchar_t line[256];
    while (fgetws(line, 256, f)) {
        int v = 0;
        wchar_t side[32] = {0};
        if (swscanf_s(line, L"enabled=%d", &v) == 1) cfg.enabled = (v != 0);
        else if (swscanf_s(line, L"width=%d", &v) == 1) cfg.width = v;
        else if (swscanf_s(line, L"side=%31ls", side, (unsigned)_countof(side)) == 1)
            cfg.right = (_wcsicmp(side, L"right") == 0);
    }
    fclose(f);
    if (cfg.width < 0) cfg.width = 0;
    return cfg;
}

static void Log(const wchar_t* fmt, ...) {
    wchar_t buf[512];
    va_list ap;
    va_start(ap, fmt);
    StringCchVPrintfW(buf, 512, fmt, ap);
    va_end(ap);
    OutputDebugStringW(L"[WinIslandSlot] ");
    OutputDebugStringW(buf);
    OutputDebugStringW(L"\n");
}

// ---------------------------------------------------------------------------
// The TAP site: IObjectWithSite (receives IXamlDiagnostics) + visual tree callback.
// ---------------------------------------------------------------------------
static void EnsureTimer();
static LRESULT CALLBACK SlotWndProc(HWND, UINT, WPARAM, LPARAM);

class TAPSite : public IObjectWithSite, public IVisualTreeServiceCallback2 {
    LONG m_ref = 1;
    IUnknown* m_site = nullptr;
    IXamlDiagnostics* m_diag = nullptr;
    IVisualTreeService* m_vts = nullptr;
    InstanceHandle m_frame = 0;
    InstanceHandle m_bgFill = 0;
    InstanceHandle m_bgStroke = 0;

public:
    // IUnknown
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (riid == IID_IUnknown || riid == __uuidof(IObjectWithSite)) {
            *ppv = static_cast<IObjectWithSite*>(this);
        } else if (riid == __uuidof(IVisualTreeServiceCallback) ||
                   riid == __uuidof(IVisualTreeServiceCallback2)) {
            *ppv = static_cast<IVisualTreeServiceCallback2*>(this);
        } else {
            return E_NOINTERFACE;
        }
        AddRef();
        return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return InterlockedIncrement(&m_ref); }
    ULONG STDMETHODCALLTYPE Release() override {
        ULONG r = InterlockedDecrement(&m_ref);
        if (r == 0) delete this;
        return r;
    }

    // IObjectWithSite
    HRESULT STDMETHODCALLTYPE SetSite(IUnknown* pUnkSite) override {
        if (m_site) { m_site->Release(); m_site = nullptr; }
        if (!pUnkSite) return S_OK;
        m_site = pUnkSite;
        m_site->AddRef();
        if (FAILED(m_site->QueryInterface(IID_PPV_ARGS(&m_diag)))) return E_FAIL;
        if (FAILED(m_diag->QueryInterface(IID_PPV_ARGS(&m_vts)))) return E_FAIL;
        // AdviseVisualTreeChange marshals the callback onto the XAML UI thread.
        // Do it from a separate thread to avoid loader-lock / hang issues.
        AddRef();
        HANDLE t = CreateThread(nullptr, 0, AdviseThread, this, 0, nullptr);
        if (t) CloseHandle(t);
        else Release();
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetSite(REFIID riid, void** ppv) override {
        if (!m_site) return E_FAIL;
        return m_site->QueryInterface(riid, ppv);
    }

    static DWORD WINAPI AdviseThread(LPVOID p) {
        TAPSite* self = static_cast<TAPSite*>(p);
        HRESULT hr = self->m_vts->AdviseVisualTreeChange(self);
        Log(L"AdviseVisualTreeChange hr=0x%08X", hr);
        self->Release();
        return 0;
    }

    // IVisualTreeServiceCallback2 (runs on the XAML UI thread)
    HRESULT STDMETHODCALLTYPE OnVisualTreeChange(
        ParentChildRelation relation, VisualElement element,
        VisualMutationType mutationType) override {
        // The BSTRs in element/relation are owned by us; free them.
        struct Free {
            VisualElement& e;
            ~Free() {
                SysFreeString(e.Type); SysFreeString(e.Name);
                SysFreeString(e.SrcInfo.FileName); SysFreeString(e.SrcInfo.Hash);
            }
        } free{element};

        if (mutationType == Add) {
            if (element.Type && wcscmp(element.Type, L"Taskbar.TaskbarFrame") == 0) {
                m_frame = element.Handle;
                g_instance = this;
                Log(L"TaskbarFrame added handle=%llu", (unsigned long long)m_frame);
                EnsureTimer();
                ApplySlot();
            } else if (element.Type && element.Name &&
                       wcscmp(element.Type, L"Windows.UI.Xaml.Shapes.Rectangle") == 0) {
                if (wcscmp(element.Name, L"BackgroundFill") == 0) {
                    m_bgFill = element.Handle; ApplySlot();
                } else if (wcscmp(element.Name, L"BackgroundStroke") == 0) {
                    m_bgStroke = element.Handle; ApplySlot();
                } else if (m_frame) {
                    ApplySlot();
                }
            } else if (m_frame) {
                ApplySlot();  // re-assert after any layout mutation
            }
        } else if (mutationType == Remove) {
            if (element.Handle == m_frame) m_frame = 0;
            if (element.Handle == m_bgFill) m_bgFill = 0;
            if (element.Handle == m_bgStroke) m_bgStroke = 0;
        }
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnElementStateChanged(
        InstanceHandle, VisualElementState, LPCWSTR) override {
        return S_OK;
    }

    // Called on the XAML UI thread by the refresh timer.
    void Tick() { ApplySlot(); }

private:
    void SetMargin(InstanceHandle h, const wchar_t* desired) {
        if (!h || !m_vts) return;
        unsigned int srcCount = 0, propCount = 0;
        PropertyChainSource* srcs = nullptr;
        PropertyChainValue* vals = nullptr;
        if (FAILED(m_vts->GetPropertyValuesChain(h, &srcCount, &srcs,
                                                 &propCount, &vals))) {
            return;
        }
        unsigned int idx = UINT_MAX;
        std::wstring current;
        for (unsigned int i = 0; i < propCount; ++i) {
            if (vals[i].PropertyName &&
                wcscmp(vals[i].PropertyName, L"Margin") == 0) {
                idx = vals[i].Index;
                if (vals[i].Value) current = vals[i].Value;
                break;
            }
        }
        for (unsigned int i = 0; i < srcCount; ++i) {
            SysFreeString(srcs[i].TargetType); SysFreeString(srcs[i].Name);
        }
        for (unsigned int i = 0; i < propCount; ++i) {
            SysFreeString(vals[i].Type); SysFreeString(vals[i].DeclaringType);
            SysFreeString(vals[i].ValueType); SysFreeString(vals[i].ItemType);
            SysFreeString(vals[i].Value); SysFreeString(vals[i].PropertyName);
        }
        CoTaskMemFree(srcs); CoTaskMemFree(vals);
        if (idx == UINT_MAX || current == desired) return;

        InstanceHandle thickness = 0;
        BSTR tn = SysAllocString(L"Windows.UI.Xaml.Thickness");
        BSTR vs = SysAllocString(desired);
        HRESULT hr = m_vts->CreateInstance(tn, vs, &thickness);
        SysFreeString(tn); SysFreeString(vs);
        if (SUCCEEDED(hr) && thickness) {
            hr = m_vts->SetProperty(h, thickness, idx);
            Log(L"SetProperty Margin=%s hr=0x%08X", desired, hr);
        }
    }

    void ApplySlot() {
        if (!m_frame || !m_vts) return;
        SlotConfig cfg = ReadConfig();
        if (!cfg.enabled || cfg.width <= 0) {
            SetMargin(m_frame, L"0,0,0,0");
            if (m_bgFill) SetMargin(m_bgFill, L"0,0,0,0");
            if (m_bgStroke) SetMargin(m_bgStroke, L"0,0,0,0");
            return;
        }
        wchar_t pos[64], neg[64];
        if (cfg.right) {
            StringCchPrintfW(pos, 64, L"0,0,%d,0", cfg.width);
            StringCchPrintfW(neg, 64, L"0,0,-%d,0", cfg.width);
        } else {
            StringCchPrintfW(pos, 64, L"%d,0,0,0", cfg.width);
            StringCchPrintfW(neg, 64, L"-%d,0,0,0", cfg.width);
        }
        SetMargin(m_frame, pos);
        // Pull the background back to full width so the island sits on the
        // taskbar material instead of bare desktop.
        if (m_bgFill) SetMargin(m_bgFill, neg);
        if (m_bgStroke) SetMargin(m_bgStroke, neg);
    }
};

// ---------------------------------------------------------------------------
// Refresh timer: a message-only window created on the XAML UI thread; WM_TIMER
// fires on that same thread, so config changes / margin resets are re-applied
// safely without touching any dispatcher ABI.
// ---------------------------------------------------------------------------
static LRESULT CALLBACK SlotWndProc(HWND h, UINT m, WPARAM w, LPARAM l) {
    if (m == WM_TIMER && g_instance) {
        g_instance->Tick();
        return 0;
    }
    return DefWindowProcW(h, m, w, l);
}

static void EnsureTimer() {
    if (g_timerWnd) return;
    WNDCLASSW wc = {0};
    wc.lpfnWndProc = SlotWndProc;
    wc.hInstance = g_module;
    wc.lpszClassName = L"WinIslandSlotTimer";
    RegisterClassW(&wc);
    g_timerWnd = CreateWindowExW(0, L"WinIslandSlotTimer", nullptr, 0,
                                 0, 0, 0, 0, HWND_MESSAGE, nullptr, g_module, nullptr);
    if (g_timerWnd) SetTimer(g_timerWnd, 1, 500, nullptr);
}

// ---------------------------------------------------------------------------
// Class factory
// ---------------------------------------------------------------------------
class ClassFactory : public IClassFactory {
    LONG m_ref = 1;
public:
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == __uuidof(IClassFactory)) {
            *ppv = static_cast<IClassFactory*>(this); AddRef(); return S_OK;
        }
        *ppv = nullptr; return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return InterlockedIncrement(&m_ref); }
    ULONG STDMETHODCALLTYPE Release() override {
        ULONG r = InterlockedDecrement(&m_ref);
        if (r == 0) delete this;
        return r;
    }
    HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* outer, REFIID riid, void** ppv) override {
        if (outer) return CLASS_E_NOAGGREGATION;
        TAPSite* site = new (std::nothrow) TAPSite();
        if (!site) return E_OUTOFMEMORY;
        HRESULT hr = site->QueryInterface(riid, ppv);
        site->Release();
        return hr;
    }
    HRESULT STDMETHODCALLTYPE LockServer(BOOL lock) override {
        if (lock) InterlockedIncrement(&g_lockCount);
        else InterlockedDecrement(&g_lockCount);
        return S_OK;
    }
};

extern "C" HRESULT WINAPI DllGetClassObject(REFCLSID rclsid, REFIID riid, void** ppv) {
    if (rclsid != CLSID_TAPSite) return CLASS_E_CLASSNOTAVAILABLE;
    ClassFactory* cf = new (std::nothrow) ClassFactory();
    if (!cf) return E_OUTOFMEMORY;
    HRESULT hr = cf->QueryInterface(riid, ppv);
    cf->Release();
    return hr;
}
extern "C" HRESULT WINAPI DllCanUnloadNow() {
    return (g_lockCount == 0) ? S_OK : S_FALSE;
}

// Hook proc used only to get the DLL loaded into explorer; never does work.
extern "C" LRESULT CALLBACK WinIslandHookProc(int code, WPARAM w, LPARAM l) {
    return CallNextHookEx(nullptr, code, w, l);
}

// ---------------------------------------------------------------------------
// Install: attach XAML Diagnostics inside explorer.
// ---------------------------------------------------------------------------
static DWORD WINAPI InstallThread(LPVOID) {
    wchar_t dllPath[MAX_PATH];
    GetModuleFileNameW(g_module, dllPath, MAX_PATH);

    HMODULE wux = LoadLibraryExW(L"Windows.UI.Xaml.dll", nullptr,
                                 LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!wux) { Log(L"Windows.UI.Xaml.dll load failed"); return 1; }
    auto ixde = reinterpret_cast<PFN_InitializeXamlDiagnosticsEx>(
        GetProcAddress(wux, "InitializeXamlDiagnosticsEx"));
    if (!ixde) { Log(L"InitializeXamlDiagnosticsEx not found"); return 1; }

    DWORD pid = GetCurrentProcessId();
    for (int attempt = 1; attempt <= 60; ++attempt) {
        wchar_t conn[64];
        StringCchPrintfW(conn, 64, L"VisualDiagConnection%d", attempt);
        HRESULT hr = E_FAIL;
        // XAML Diagnostics initializes once per thread -> fresh thread each try.
        struct Ctx { PFN_InitializeXamlDiagnosticsEx fn; LPCWSTR conn; DWORD pid;
                     LPCWSTR path; HRESULT hr; } ctx{ixde, conn, pid, dllPath, E_FAIL};
        HANDLE t = CreateThread(nullptr, 0, [](LPVOID p) -> DWORD {
            Ctx* c = static_cast<Ctx*>(p);
            c->hr = c->fn(c->conn, c->pid, nullptr, c->path, CLSID_TAPSite, nullptr);
            return 0;
        }, &ctx, 0, nullptr);
        if (t) { WaitForSingleObject(t, INFINITE); CloseHandle(t); hr = ctx.hr; }
        if (SUCCEEDED(hr)) { Log(L"XAML Diagnostics attached (attempt %d)", attempt); return 0; }
        Sleep(500);
    }
    Log(L"XAML Diagnostics attach failed");
    return 1;
}

static bool InExplorer() {
    wchar_t name[MAX_PATH];
    GetModuleFileNameW(nullptr, name, MAX_PATH);
    const wchar_t* base = wcsrchr(name, L'\\');
    base = base ? base + 1 : name;
    return _wcsicmp(base, L"explorer.exe") == 0;
}

BOOL WINAPI DllMain(HINSTANCE h, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) {
        g_module = h;
        DisableThreadLibraryCalls(h);
        if (InExplorer()) {
            HANDLE t = CreateThread(nullptr, 0, InstallThread, nullptr, 0, nullptr);
            if (t) CloseHandle(t);
        }
    }
    return TRUE;
}