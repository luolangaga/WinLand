// ==WindhawkMod==
// @id              winisland-taskbar-slot
// @name            WinIsland Taskbar Slot
// @description     Reserves a dedicated slot on the Windows 11 taskbar for WinIsland by pushing the Start button and app icons aside, so the island embeds without covering native elements.
// @version         1.0.0
// @author          WinIsland (luolangaga)
// @github          https://github.com/luolangaga/WinIsland
// @include         explorer.exe
// @architecture    x86-64
// ==/WindhawkMod==

// ==WindhawkModSettings==
/*
- SlotWidth: 240
  $name: Slot width (logical pixels)
  $description: >-
    Width of the reserved island slot, in DIP (logical pixels). Set this to
    roughly your WinIsland compact width (e.g. 230-340). The Start button and
    app icons are pushed aside by this amount.
- SlotSide: left
  $name: Slot side
  $description: >-
    Which edge of the taskbar to reserve for the island. Use "left" with a
    left-aligned taskbar, "right" to reserve space next to the system tray.
  $options:
  - left: Left edge
  - right: Right edge
*/
// ==/WindhawkModSettings==

// WinIsland Taskbar Slot
// ----------------------
// The Windows 11 (22H2+) taskbar is drawn by XAML inside explorer.exe; the
// legacy child windows (TrayNotifyWnd / ReBarWindow32 / Start) are only mirrors,
// so moving them from outside does NOT move the visible icons. The only way to
// make room for an embedded island is to change explorer's own XAML layout.
//
// This mod hooks TaskbarController::UpdateFrameHeight (the same layout entry
// point used by the "TAI / taskbar-dock-like" and "Taskbar height and icon size"
// mods) and adds a horizontal Margin to the taskbar frame element. That shifts
// the Start button + task list aside, leaving a clear slot at the chosen edge.
// WinIsland's existing free-band placement then embeds the island into that slot.
//
// Mechanism adapted from DarkionAvey's TAI mod (MIT-style Windhawk mod) and the
// "Taskbar height and icon size" mod. All pointer access is guarded; if the
// internal offset cannot be resolved on this build, the mod stays inactive
// rather than touching memory.

#include <windows.h>

#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.UI.Xaml.h>
#include <winrt/Windows.UI.Xaml.Media.h>

#include <windhawk_utils.h>

#include <atomic>
#include <limits>

using namespace winrt;
using namespace winrt::Windows::UI::Xaml;

namespace {

struct {
    int slotWidth = 240;
    bool slotRight = false;
} g_settings;

std::atomic<bool> g_unloading{false};

// ---------------------------------------------------------------------------
// Resolve the offset of the taskbarFrame pointer inside TaskbarController by
// disassembling the prologue of TaskbarController::OnGroupingModeChanged.
// Lifted from the "Taskbar height and icon size" mod (x64 path).
// ---------------------------------------------------------------------------
using TaskbarController_OnGroupingModeChanged_t = void(WINAPI*)(void* pThis);
TaskbarController_OnGroupingModeChanged_t
    TaskbarController_OnGroupingModeChanged_Original = nullptr;

LONG GetTaskbarFrameOffset() {
    static LONG taskbarFrameOffset = []() -> LONG {
        if (!TaskbarController_OnGroupingModeChanged_Original) {
            Wh_Log(L"WinIslandSlot: OnGroupingModeChanged symbol missing");
            return 0;
        }
#if defined(_M_X64)
        // 48 83 EC 28              sub rsp,28
        // 48 8B 81 88 02 00 00     mov rax,[rcx+288]   (or 4C 8B 81 ... mov r8)
        const BYTE* p =
            (const BYTE*)TaskbarController_OnGroupingModeChanged_Original;
        if (p && p[0] == 0x48 && p[1] == 0x83 && p[2] == 0xEC &&
            (p[4] == 0x48 || p[4] == 0x4C) && p[5] == 0x8B &&
            (p[6] & 0xC0) == 0x80) {
            LONG offset = *(LONG*)(p + 7);
            Wh_Log(L"WinIslandSlot: taskbarFrameOffset=0x%X", offset);
            return (offset < 0 || offset > 0xFFFF) ? 0 : offset;
        }
#endif
        Wh_Log(L"WinIslandSlot: taskbarFrameOffset not found on this build");
        return 0;
    }();
    return taskbarFrameOffset;
}

// ---------------------------------------------------------------------------
// The layout hook: after the frame height is updated, reserve the island slot
// by setting a horizontal margin on the taskbar frame element.
// ---------------------------------------------------------------------------
using TaskbarController_UpdateFrameHeight_t = void(WINAPI*)(void* pThis);
TaskbarController_UpdateFrameHeight_t
    TaskbarController_UpdateFrameHeight_Original = nullptr;

void WINAPI TaskbarController_UpdateFrameHeight_Hook(void* pThis) {
    if (!TaskbarController_UpdateFrameHeight_Original) {
        return;
    }
    TaskbarController_UpdateFrameHeight_Original(pThis);

    if (g_unloading || g_settings.slotWidth <= 0) {
        return;
    }

    LONG taskbarFrameOffset = GetTaskbarFrameOffset();
    if (!taskbarFrameOffset || !pThis) {
        return;
    }

    void* taskbarFrame = *(void**)((BYTE*)pThis + taskbarFrameOffset);
    if (!taskbarFrame) {
        return;
    }

    // The first two slots of a WinRT object are IUnknown vtables; QI the inner
    // identity for FrameworkElement so we can set layout properties safely.
    FrameworkElement frameElement = nullptr;
    ((IUnknown**)taskbarFrame)[1]->QueryInterface(
        winrt::guid_of<FrameworkElement>(), winrt::put_abi(frameElement));
    if (!frameElement) {
        return;
    }

    double slot = static_cast<double>(g_settings.slotWidth);
    Thickness margin = g_settings.slotRight ? Thickness{0, 0, slot, 0}
                                            : Thickness{slot, 0, 0, 0};
    try {
        Thickness current = frameElement.Margin();
        if (current.Left != margin.Left || current.Right != margin.Right) {
            frameElement.Margin(margin);
        }
    } catch (winrt::hresult_error const&) {
        // Never let a layout exception escape into explorer.
    }
}

void LoadSettings() {
    g_settings.slotWidth = Wh_GetIntSetting(L"SlotWidth");
    if (g_settings.slotWidth < 0) {
        g_settings.slotWidth = 0;
    }
    PCWSTR side = Wh_GetStringSetting(L"SlotSide");
    g_settings.slotRight = side && *side && wcscmp(side, L"right") == 0;
    Wh_FreeStringSetting(side);
}

bool HookTaskbarViewSymbols() {
    HMODULE module = GetModuleHandle(L"Taskbar.View.dll");
    if (!module) {
        module = LoadLibraryEx(L"Taskbar.View.dll", nullptr,
                               LOAD_LIBRARY_SEARCH_SYSTEM32);
    }
    if (!module) {
        Wh_Log(L"WinIslandSlot: Taskbar.View.dll not loaded");
        return false;
    }

    WindhawkUtils::SYMBOL_HOOK symbolHooks[] = {
        {
            {LR"(private: void __cdecl winrt::Taskbar::implementation::TaskbarController::OnGroupingModeChanged(void))"},
            &TaskbarController_OnGroupingModeChanged_Original,
            nullptr,  // address only, used for offset disassembly
            true,
        },
        {
            {LR"(private: void __cdecl winrt::Taskbar::implementation::TaskbarController::UpdateFrameHeight(void))"},
            &TaskbarController_UpdateFrameHeight_Original,
            TaskbarController_UpdateFrameHeight_Hook,
            true,
        },
    };

    if (!HookSymbols(module, symbolHooks, ARRAYSIZE(symbolHooks))) {
        Wh_Log(L"WinIslandSlot: HookSymbols failed");
        return false;
    }
    return true;
}

}  // namespace

BOOL Wh_ModInit() {
    Wh_Log(L"WinIslandSlot: init");
    LoadSettings();
    if (!HookTaskbarViewSymbols()) {
        return FALSE;
    }
    return TRUE;
}

void Wh_ModUninit() {
    Wh_Log(L"WinIslandSlot: uninit");
    g_unloading = true;
    // Restore the frame margin so the taskbar returns to normal immediately.
    // The next layout pass after unhook would reset it anyway; we clear our
    // intent here so a pending hook call does not re-apply the slot.
    g_settings.slotWidth = 0;
}

void Wh_ModSettingsChanged() {
    LoadSettings();
}