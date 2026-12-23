#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <cstdio>
#include <cstdint>
#include <cstring>

#ifndef PW_RENDERFULLCONTENT
#define PW_RENDERFULLCONTENT 0x00000002
#endif

static const int MAX_SESSIONS = 16;

struct WinSession {
    HWND hwnd = nullptr;
    HDC hdcMem = nullptr;
    HBITMAP hbmMem = nullptr;
    void* bits = nullptr;
    int width = 0;
    int height = 0;
    HDC hdcWindow = nullptr;
    bool initialized = false;
};

static WinSession* g_sessions[MAX_SESSIONS] = {nullptr};

static void release_session_resources(WinSession* s) {
    if (s->hbmMem)  { DeleteObject(s->hbmMem); s->hbmMem = nullptr; s->bits = nullptr; }
    if (s->hdcMem)  { DeleteDC(s->hdcMem); s->hdcMem = nullptr; }
    if (s->hdcWindow) { ReleaseDC(s->hwnd, s->hdcWindow); s->hdcWindow = nullptr; }
}

static bool setup_session_resources(WinSession* s, int w, int h) {
    release_session_resources(s);

    s->hdcWindow = GetDC(s->hwnd);
    if (!s->hdcWindow) return false;

    s->hdcMem = CreateCompatibleDC(s->hdcWindow);
    if (!s->hdcMem) return false;

    BITMAPINFO bmi = {};
    bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bmi.bmiHeader.biWidth = w;
    bmi.bmiHeader.biHeight = -h; // top-down DIB
    bmi.bmiHeader.biPlanes = 1;
    bmi.bmiHeader.biBitCount = 32;
    bmi.bmiHeader.biCompression = BI_RGB;

    s->hbmMem = CreateDIBSection(s->hdcMem, &bmi, DIB_RGB_COLORS, &s->bits, nullptr, 0);
    if (!s->hbmMem || !s->bits) return false;

    SelectObject(s->hdcMem, s->hbmMem);
    s->width = w;
    s->height = h;
    return true;
}

struct EnumData { DWORD pid; HWND result; };

static BOOL CALLBACK enum_windows_proc(HWND hwnd, LPARAM lParam) {
    EnumData* d = (EnumData*)lParam;
    DWORD pid = 0;
    GetWindowThreadProcessId(hwnd, &pid);
    if (pid != d->pid) return TRUE;

    RECT r;
    if (IsWindowVisible(hwnd) && GetWindowRect(hwnd, &r)) {
        if (r.right - r.left > 0 && r.bottom - r.top > 0) {
            d->result = hwnd;
            return FALSE;
        }
    }
    return TRUE;
}

extern "C" {

__declspec(dllexport) int win_capture_create() {
    for (int i = 0; i < MAX_SESSIONS; ++i) {
        if (!g_sessions[i]) {
            g_sessions[i] = new WinSession();
            fprintf(stderr, "[win_capture] create handle=%d\n", i);
            return i;
        }
    }
    return -1;
}

__declspec(dllexport) void win_capture_destroy(int handle) {
    if (handle < 0 || handle >= MAX_SESSIONS) return;
    WinSession* s = g_sessions[handle];
    if (!s) return;
    release_session_resources(s);
    delete s;
    g_sessions[handle] = nullptr;
}

__declspec(dllexport) bool win_capture_init(int handle, int pid, int reqW, int reqH) {
    if (handle < 0 || handle >= MAX_SESSIONS) return false;
    WinSession* s = g_sessions[handle];
    if (!s) return false;

    EnumData d = { (DWORD)pid, nullptr };
    EnumWindows(enum_windows_proc, (LPARAM)&d);
    if (!d.result) {
        fprintf(stderr, "[win_capture] window not found for pid %d\n", pid);
        return false;
    }
    s->hwnd = d.result;

    RECT r;
    GetWindowRect(s->hwnd, &r);
    int w = r.right - r.left;
    int h = r.bottom - r.top;
    if (w <= 0) w = reqW;
    if (h <= 0) h = reqH;

    if (!setup_session_resources(s, w, h)) {
        fprintf(stderr, "[win_capture] setup resources failed\n");
        return false;
    }

    s->initialized = true;
    fprintf(stderr, "[win_capture] init pid=%d hwnd=0x%llx size=%dx%d\n",
            pid, (unsigned long long)s->hwnd, w, h);
    return true;
}

__declspec(dllexport) int win_capture_get_width(int handle) {
    if (handle < 0 || handle >= MAX_SESSIONS) return 0;
    return g_sessions[handle] ? g_sessions[handle]->width : 0;
}

__declspec(dllexport) int win_capture_get_height(int handle) {
    if (handle < 0 || handle >= MAX_SESSIONS) return 0;
    return g_sessions[handle] ? g_sessions[handle]->height : 0;
}

__declspec(dllexport) void win_capture_frame(int handle, uint8_t* dst) {
    if (handle < 0 || handle >= MAX_SESSIONS) return;
    WinSession* s = g_sessions[handle];
    if (!s || !s->initialized || !dst) return;

    RECT r;
    if (GetWindowRect(s->hwnd, &r)) {
        int w = r.right - r.left;
        int h = r.bottom - r.top;
        if ((w != s->width || h != s->height) && w > 0 && h > 0)
            setup_session_resources(s, w, h);
    }

    BOOL ok = PrintWindow(s->hwnd, s->hdcMem, PW_RENDERFULLCONTENT);
    if (!ok)
        BitBlt(s->hdcMem, 0, 0, s->width, s->height, s->hdcWindow, 0, 0, SRCCOPY);

    memcpy(dst, s->bits, (size_t)s->width * s->height * 4);
}

__declspec(dllexport) void win_capture_send_vk(int handle, int vk, int down) {
    if (handle < 0 || handle >= MAX_SESSIONS) return;
    WinSession* s = g_sessions[handle];
    if (!s || !s->hwnd) return;

    LPARAM lp = 1;
    if (!down) lp |= 0xC0000000;
    PostMessage(s->hwnd, down ? WM_KEYDOWN : WM_KEYUP, (WPARAM)vk, lp);
}

__declspec(dllexport) void win_capture_shutdown(int handle) {
    if (handle < 0 || handle >= MAX_SESSIONS) return;
    WinSession* s = g_sessions[handle];
    if (!s) return;
    release_session_resources(s);
    s->initialized = false;
    s->hwnd = nullptr;
}

}
