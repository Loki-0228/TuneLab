#include "controller.h"
#include "ipc_client.h"
#include "plugin_ids.h"

#include "base/source/fstreamer.h"
#include "pluginterfaces/base/ibstream.h"
#include "pluginterfaces/base/ustring.h"
#include "public.sdk/source/common/pluginview.h"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cwchar>

using namespace Steinberg;
using namespace Steinberg::Vst;

namespace tunelab::vst3 {

namespace {

constexpr int kViewWidth = 420;
constexpr int kViewHeight = 230;
constexpr UINT_PTR kRefreshTimerId = 1;
constexpr wchar_t kWndClassName[] = L"TuneLabBridgeEditorViewClass_v1";

class BridgeEditorView : public CPluginView {
public:
    explicit BridgeEditorView(TuneLabBridgeController* controller)
        : CPluginView(new ViewRect(0, 0, kViewWidth, kViewHeight))
        , controller_(controller)
    {}

    ~BridgeEditorView() override {
        destroyWindow();
    }

    tresult PLUGIN_API isPlatformTypeSupported(FIDString type) override {
        if (type && std::strcmp(type, kPlatformTypeHWND) == 0) {
            return kResultTrue;
        }
        return kInvalidArgument;
    }

    tresult PLUGIN_API attached(void* parent, FIDString type) override {
        if (!parent || !type || std::strcmp(type, kPlatformTypeHWND) != 0) {
            return kInvalidArgument;
        }

        ensureWindowClass();

        HINSTANCE hInst = GetModuleHandleW(nullptr);
        hwnd_ = CreateWindowExW(
            0,
            kWndClassName,
            L"TuneLab Bridge",
            WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN,
            0, 0, kViewWidth, kViewHeight,
            static_cast<HWND>(parent),
            nullptr,
            hInst,
            this);

        if (!hwnd_) {
            return kResultFalse;
        }

        SetTimer(hwnd_, kRefreshTimerId, 80, nullptr);
        return CPluginView::attached(parent, type);
    }

    tresult PLUGIN_API removed() override {
        destroyWindow();
        return CPluginView::removed();
    }

    tresult PLUGIN_API canResize() override {
        return kResultFalse;
    }

private:
    static void ensureWindowClass() {
        static bool registered = false;
        if (registered) return;

        WNDCLASSW wc{};
        wc.lpfnWndProc = &BridgeEditorView::wndProc;
        wc.hInstance = GetModuleHandleW(nullptr);
        wc.lpszClassName = kWndClassName;
        wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
        wc.hbrBackground = nullptr;
        RegisterClassW(&wc);
        registered = true;
    }

    void destroyWindow() {
        if (hwnd_) {
            KillTimer(hwnd_, kRefreshTimerId);
            DestroyWindow(hwnd_);
            hwnd_ = nullptr;
        }
        ipc_.disconnect();
    }

    void toggleParam(ParamID id) {
        if (!controller_) return;
        const double cur = controller_->getParamNormalized(id);
        const double next = (cur >= 0.5) ? 0.0 : 1.0;
        controller_->beginEdit(id);
        controller_->setParamNormalized(id, next);
        controller_->performEdit(id, next);
        controller_->endEdit(id);
        if (hwnd_) InvalidateRect(hwnd_, nullptr, FALSE);
    }

    void onLeftClick(int x, int y) {
        if (PtInRect(&btnSyncRect_, POINT{ x, y })) {
            toggleParam(kParamSyncMode);
        } else if (PtInRect(&btnMuteRect_, POINT{ x, y })) {
            toggleParam(kParamMuteLocal);
        }
    }

    void onPaint(HWND hwnd) {
        PAINTSTRUCT ps{};
        HDC hdc = BeginPaint(hwnd, &ps);

        RECT rc{};
        GetClientRect(hwnd, &rc);

        // Double buffer to avoid flicker
        HDC memDc = CreateCompatibleDC(hdc);
        HBITMAP bmp = CreateCompatibleBitmap(hdc, rc.right, rc.bottom);
        HGDIOBJ oldBmp = SelectObject(memDc, bmp);

        HBRUSH bgBrush = CreateSolidBrush(RGB(22, 24, 30));
        FillRect(memDc, &rc, bgBrush);
        DeleteObject(bgBrush);

        ipc_.ensureConnected();
        const BridgeStatusSnapshot snap = ipc_.readStatusSnapshot();

        SetBkMode(memDc, TRANSPARENT);

        HFONT titleFont = CreateFontW(20, 0, 0, 0, FW_SEMIBOLD, FALSE, FALSE, FALSE,
            DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY,
            DEFAULT_PITCH | FF_SWISS, L"Segoe UI");
        HFONT bodyFont = CreateFontW(15, 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE,
            DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY,
            DEFAULT_PITCH | FF_SWISS, L"Segoe UI");
        HFONT smallFont = CreateFontW(13, 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE,
            DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY,
            DEFAULT_PITCH | FF_SWISS, L"Segoe UI");

        // Header
        HGDIOBJ oldFont = SelectObject(memDc, titleFont);
        SetTextColor(memDc, RGB(238, 242, 248));
        TextOutW(memDc, 18, 14, L"TuneLab Bridge", 14);

        // Status pill
        RECT pill{ 260, 14, 402, 38 };
        HBRUSH pillBrush = CreateSolidBrush(snap.connected ? RGB(26, 98, 62) : RGB(110, 44, 44));
        HGDIOBJ oldPen = SelectObject(memDc, GetStockObject(NULL_PEN));
        HGDIOBJ oldBrush = SelectObject(memDc, pillBrush);
        RoundRect(memDc, pill.left, pill.top, pill.right, pill.bottom, 10, 10);
        SelectObject(memDc, oldBrush);
        SelectObject(memDc, oldPen);
        DeleteObject(pillBrush);

        SelectObject(memDc, smallFont);
        SetTextColor(memDc, RGB(240, 246, 242));
        const wchar_t* statusText = snap.connected ? L"Connected" : L"Waiting for TuneLab";
        DrawTextW(memDc, statusText, -1, &pill, DT_CENTER | DT_VCENTER | DT_SINGLELINE);

        // Info card
        RECT card{ 18, 52, 402, 134 };
        HBRUSH cardBrush = CreateSolidBrush(RGB(32, 35, 44));
        FillRect(memDc, &card, cardBrush);
        DeleteObject(cardBrush);

        SelectObject(memDc, bodyFont);
        SetTextColor(memDc, RGB(195, 203, 218));

        wchar_t line1[128];
        if (snap.connected) {
            const int mins = static_cast<int>(std::max(0.0, snap.projectTimeSec)) / 60;
            const double secs = std::max(0.0, snap.projectTimeSec) - mins * 60.0;
            std::swprintf(line1, 128, L"Transport: %s   Pos: %02d:%05.2f   %s",
                snap.dawPlaying ? L"Playing" : L"Idle",
                mins, secs,
                snap.offline ? L"[OFFLINE]" : L"[REALTIME]");
        } else {
            std::swprintf(line1, 128, L"Start TuneLab with DAW Bridge enabled in Audio settings.");
        }
        TextOutW(memDc, 30, 64, line1, static_cast<int>(std::wcslen(line1)));

        wchar_t line2[128];
        if (snap.connected) {
            std::swprintf(line2, 128, L"Sample Rate: DAW %d Hz  |  TuneLab %d Hz",
                snap.dawSampleRate > 0 ? snap.dawSampleRate : 0,
                snap.serverSampleRate > 0 ? snap.serverSampleRate : 0);
        } else {
            std::swprintf(line2, 128, L"Audio Output: Stereo (0-in / 2-out, 0-sample latency)");
        }
        TextOutW(memDc, 30, 88, line2, static_cast<int>(std::wcslen(line2)));

        const double gainDb = controller_ ? normToGainDb(controller_->getParamNormalized(kParamGain)) : 0.0;
        const double offsetMs = controller_ ? normToOffsetMs(controller_->getParamNormalized(kParamOffsetMs)) : 0.0;
        wchar_t line3[128];
        std::swprintf(line3, 128, L"Gain: %+.1f dB    Time Offset: %+.0f ms  (automatable in DAW)", gainDb, offsetMs);
        SelectObject(memDc, smallFont);
        SetTextColor(memDc, RGB(150, 160, 178));
        TextOutW(memDc, 30, 112, line3, static_cast<int>(std::wcslen(line3)));

        // Interactive toggle buttons
        const bool freeRun = controller_ && controller_->getParamNormalized(kParamSyncMode) >= 0.5;
        const bool muteLocal = !controller_ || controller_->getParamNormalized(kParamMuteLocal) >= 0.5;

        btnSyncRect_ = RECT{ 18, 150, 204, 186 };
        btnMuteRect_ = RECT{ 216, 150, 402, 186 };

        auto drawButton = [&](const RECT& r, const wchar_t* label, bool active) {
            HBRUSH b = CreateSolidBrush(active ? RGB(52, 92, 168) : RGB(44, 48, 60));
            HGDIOBJ op = SelectObject(memDc, GetStockObject(NULL_PEN));
            HGDIOBJ ob = SelectObject(memDc, b);
            RoundRect(memDc, r.left, r.top, r.right, r.bottom, 8, 8);
            SelectObject(memDc, ob);
            SelectObject(memDc, op);
            DeleteObject(b);

            SelectObject(memDc, smallFont);
            SetTextColor(memDc, RGB(236, 240, 248));
            RECT tr = r;
            DrawTextW(memDc, label, -1, &tr, DT_CENTER | DT_VCENTER | DT_SINGLELINE);
        };

        drawButton(btnSyncRect_, freeRun ? L"Sync: Free Run" : L"Sync: Follow DAW", !freeRun);
        drawButton(btnMuteRect_, muteLocal ? L"Mute TuneLab Local: ON" : L"Mute TuneLab Local: OFF", muteLocal);

        // Footer hint
        SelectObject(memDc, smallFont);
        SetTextColor(memDc, RGB(112, 120, 138));
        const wchar_t* footer = L"v1.0.0  |  Click toggles above or automate Gain/Offset from DAW";
        TextOutW(memDc, 18, 200, footer, static_cast<int>(std::wcslen(footer)));

        SelectObject(memDc, oldFont);
        DeleteObject(titleFont);
        DeleteObject(bodyFont);
        DeleteObject(smallFont);

        BitBlt(hdc, 0, 0, rc.right, rc.bottom, memDc, 0, 0, SRCCOPY);
        SelectObject(memDc, oldBmp);
        DeleteObject(bmp);
        DeleteDC(memDc);

        EndPaint(hwnd, &ps);
    }

    static LRESULT CALLBACK wndProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam) {
        auto* self = reinterpret_cast<BridgeEditorView*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
        if (msg == WM_NCCREATE) {
            auto* cs = reinterpret_cast<CREATESTRUCTW*>(lParam);
            self = static_cast<BridgeEditorView*>(cs->lpCreateParams);
            SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(self));
            return TRUE;
        }
        if (!self) {
            return DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        switch (msg) {
            case WM_TIMER:
                if (wParam == kRefreshTimerId) {
                    InvalidateRect(hwnd, nullptr, FALSE);
                }
                return 0;
            case WM_LBUTTONDOWN:
                self->onLeftClick(static_cast<short>(LOWORD(lParam)), static_cast<short>(HIWORD(lParam)));
                return 0;
            case WM_PAINT:
                self->onPaint(hwnd);
                return 0;
            case WM_ERASEBKGND:
                return 1;
            default:
                return DefWindowProcW(hwnd, msg, wParam, lParam);
        }
    }

    TuneLabBridgeController* controller_ = nullptr;
    HWND hwnd_ = nullptr;
    IpcClient ipc_;
    RECT btnSyncRect_{};
    RECT btnMuteRect_{};
};

} // namespace

tresult PLUGIN_API TuneLabBridgeController::initialize(FUnknown* context) {
    tresult res = EditController::initialize(context);
    if (res != kResultOk) {
        return res;
    }

    parameters.addParameter(
        STR16("Output Gain"),
        STR16("dB"),
        0,
        kGainDefaultNorm,
        ParameterInfo::kCanAutomate,
        kParamGain);

    parameters.addParameter(
        STR16("Time Offset"),
        STR16("ms"),
        0,
        kOffsetDefaultNorm,
        ParameterInfo::kCanAutomate,
        kParamOffsetMs);

    parameters.addParameter(
        STR16("Sync Mode"),
        nullptr,
        1,
        0.0,
        ParameterInfo::kCanAutomate | ParameterInfo::kIsList,
        kParamSyncMode);

    parameters.addParameter(
        STR16("Mute TuneLab Local"),
        nullptr,
        1,
        1.0,
        ParameterInfo::kCanAutomate | ParameterInfo::kIsList,
        kParamMuteLocal);

    parameters.addParameter(
        STR16("Bypass"),
        nullptr,
        1,
        0.0,
        ParameterInfo::kCanAutomate | ParameterInfo::kIsBypass,
        kParamBypass);

    return kResultOk;
}

tresult PLUGIN_API TuneLabBridgeController::terminate() {
    return EditController::terminate();
}

tresult PLUGIN_API TuneLabBridgeController::setComponentState(IBStream* state) {
    if (!state) return kResultFalse;
    IBStreamer streamer(state, kLittleEndian);

    int32 version = 0;
    if (!streamer.readInt32(version) || version < 1) {
        return kResultFalse;
    }

    double gain = kGainDefaultNorm;
    double offset = kOffsetDefaultNorm;
    int32 freeRun = 0;
    int32 muteLocal = 1;
    int32 bypass = 0;

    if (!streamer.readDouble(gain)) return kResultFalse;
    if (!streamer.readDouble(offset)) return kResultFalse;
    if (!streamer.readInt32(freeRun)) return kResultFalse;
    if (!streamer.readInt32(muteLocal)) return kResultFalse;
    if (!streamer.readInt32(bypass)) return kResultFalse;

    setParamNormalized(kParamGain, std::clamp(gain, 0.0, 1.0));
    setParamNormalized(kParamOffsetMs, std::clamp(offset, 0.0, 1.0));
    setParamNormalized(kParamSyncMode, freeRun != 0 ? 1.0 : 0.0);
    setParamNormalized(kParamMuteLocal, muteLocal != 0 ? 1.0 : 0.0);
    setParamNormalized(kParamBypass, bypass != 0 ? 1.0 : 0.0);
    return kResultOk;
}

tresult PLUGIN_API TuneLabBridgeController::getParamStringByValue(
    ParamID id,
    ParamValue valueNormalized,
    String128 string)
{
    char buf[64]{};
    switch (id) {
        case kParamGain:
            std::snprintf(buf, sizeof(buf), "%+.1f dB", normToGainDb(valueNormalized));
            UString128(buf).copyTo(string, 128);
            return kResultOk;
        case kParamOffsetMs:
            std::snprintf(buf, sizeof(buf), "%+.0f ms", normToOffsetMs(valueNormalized));
            UString128(buf).copyTo(string, 128);
            return kResultOk;
        case kParamSyncMode:
            UString128(valueNormalized >= 0.5 ? "Free Run" : "Follow DAW").copyTo(string, 128);
            return kResultOk;
        case kParamMuteLocal:
            UString128(valueNormalized >= 0.5 ? "On" : "Off").copyTo(string, 128);
            return kResultOk;
        case kParamBypass:
            UString128(valueNormalized >= 0.5 ? "On" : "Off").copyTo(string, 128);
            return kResultOk;
        default:
            return EditController::getParamStringByValue(id, valueNormalized, string);
    }
}

IPlugView* PLUGIN_API TuneLabBridgeController::createView(FIDString name) {
    if (name && std::strcmp(name, ViewType::kEditor) == 0) {
        return new BridgeEditorView(this);
    }
    return nullptr;
}

} // namespace tunelab::vst3
