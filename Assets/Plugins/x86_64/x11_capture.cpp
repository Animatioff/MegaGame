#include <X11/Xlib.h>
#include <X11/Xutil.h>
#include <X11/Xatom.h>
#include <X11/extensions/Xcomposite.h>
#include <X11/extensions/XShm.h>
#include <X11/extensions/XTest.h>
#include <sys/ipc.h>
#include <sys/shm.h>
#include <cstdio>
#include <cstdint>
#include <cstring>
#include <atomic>
#include <mutex>

static const int MAX_SESSIONS = 16;

struct CaptureSession {
    Display* dpy = nullptr;
    char display_name[128] = {0};
    Window target = 0;
    XImage* ximg = nullptr;
    XShmSegmentInfo shminfo;
    bool shm_attached = false;
    int width = 640;
    int height = 480;
    std::atomic<bool> composite_ok{false};
};

static CaptureSession* g_sessions[MAX_SESSIONS] = {nullptr};
static std::mutex g_sessions_mtx;
static std::atomic<int> g_last_error{0};

static int x11_error_handler(Display*, XErrorEvent* ev) {
    g_last_error.store(ev->error_code);
    return 0;
}

static CaptureSession* get_session(int handle) {
    if (handle < 0 || handle >= MAX_SESSIONS) return nullptr;
    return g_sessions[handle];
}

static Window find_window_by_pid_rec(Display* dpy, Window w, pid_t pid, Atom pid_atom) {
    if (pid_atom != None) {
        Atom actual_type; int actual_format; unsigned long nitems, bytes_after;
        unsigned char* prop = nullptr;
        if (XGetWindowProperty(dpy, w, pid_atom, 0, 1, False, XA_CARDINAL,
                               &actual_type, &actual_format, &nitems, &bytes_after, &prop) == Success && prop) {
            pid_t wpid = (nitems > 0) ? (pid_t)(*(unsigned long*)prop) : 0;
            XFree(prop);
            if (wpid == pid) return w;
        }
    }
    Window root_ret, parent_ret, *children = nullptr;
    unsigned int nchildren = 0;
    if (XQueryTree(dpy, w, &root_ret, &parent_ret, &children, &nchildren)) {
        for (unsigned int i = 0; i < nchildren; ++i) {
            Window res = find_window_by_pid_rec(dpy, children[i], pid, pid_atom);
            if (res) { if (children) XFree(children); return res; }
        }
        if (children) XFree(children);
    }
    return 0;
}

static void free_shm_image(CaptureSession* s) {
    if (s->ximg) {
        if (s->shm_attached && s->dpy) {
            XShmDetach(s->dpy, &s->shminfo);
            s->shm_attached = false;
        }
        if (s->shminfo.shmaddr && s->shminfo.shmaddr != (char*)-1) {
            shmdt(s->shminfo.shmaddr);
            s->shminfo.shmaddr = nullptr;
        }
        if (s->shminfo.shmid >= 0) {
            shmctl(s->shminfo.shmid, IPC_RMID, nullptr);
            s->shminfo.shmid = -1;
        }
        s->ximg->data = nullptr;
        XDestroyImage(s->ximg);
        s->ximg = nullptr;
    }
}

static bool create_shm_image(CaptureSession* s, int w, int h) {
    free_shm_image(s);
    Visual* vis = DefaultVisual(s->dpy, DefaultScreen(s->dpy));
    int depth = DefaultDepth(s->dpy, DefaultScreen(s->dpy));
    memset(&s->shminfo, 0, sizeof(s->shminfo));
    s->shminfo.shmid = -1;
    s->ximg = XShmCreateImage(s->dpy, vis, depth, ZPixmap, nullptr, &s->shminfo, w, h);
    if (!s->ximg) return false;
    s->shminfo.shmid = shmget(IPC_PRIVATE, (size_t)s->ximg->bytes_per_line * h, IPC_CREAT | 0777);
    if (s->shminfo.shmid < 0) { XDestroyImage(s->ximg); s->ximg = nullptr; return false; }
    s->shminfo.shmaddr = s->ximg->data = (char*)shmat(s->shminfo.shmid, nullptr, 0);
    if (s->shminfo.shmaddr == (char*)-1) {
        shmctl(s->shminfo.shmid, IPC_RMID, nullptr);
        XDestroyImage(s->ximg); s->ximg = nullptr; return false;
    }
    s->shminfo.readOnly = False;
    if (!XShmAttach(s->dpy, &s->shminfo)) {
        shmdt(s->shminfo.shmaddr);
        shmctl(s->shminfo.shmid, IPC_RMID, nullptr);
        XDestroyImage(s->ximg); s->ximg = nullptr; return false;
    }
    s->shm_attached = true;
    return true;
}

static void convert_image_to_bgra(const XImage* img, uint8_t* dst, int w, int h) {
    for (int y = 0; y < h; ++y) {
        const uint8_t* src_row = (const uint8_t*)img->data + (h - 1 - y) * img->bytes_per_line;
        uint8_t* dst_row = dst + y * w * 4;
        if (img->bits_per_pixel == 32) {
            const uint32_t* src = (const uint32_t*)src_row;
            uint32_t* d = (uint32_t*)dst_row;
            for (int x = 0; x < w; ++x) d[x] = src[x] | 0xFF000000u;
        } else if (img->bits_per_pixel == 16) {
            const uint16_t* src = (const uint16_t*)src_row;
            for (int x = 0; x < w; ++x) {
                uint16_t p = src[x];
                uint8_t r = (uint8_t)(((p >> 11) & 0x1F) * 255 / 31);
                uint8_t g = (uint8_t)(((p >> 5) & 0x3F) * 255 / 63);
                uint8_t b = (uint8_t)((p & 0x1F) * 255 / 31);
                dst_row[x * 4 + 0] = b;
                dst_row[x * 4 + 1] = g;
                dst_row[x * 4 + 2] = r;
                dst_row[x * 4 + 3] = 255;
            }
        }
    }
}

extern "C" {

int x11_capture_create(const char* display_name) {
    std::lock_guard<std::mutex> lock(g_sessions_mtx);
    int slot = -1;
    for (int i = 0; i < MAX_SESSIONS; ++i) {
        if (g_sessions[i] == nullptr) { slot = i; break; }
    }
    if (slot < 0) return -1;

    auto* s = new CaptureSession();
    if (display_name && *display_name) {
        strncpy(s->display_name, display_name, sizeof(s->display_name) - 1);
        s->display_name[sizeof(s->display_name) - 1] = 0;
    }
    s->dpy = XOpenDisplay(s->display_name[0] ? s->display_name : nullptr);
    if (!s->dpy) { delete s; return -1; }
    XSetErrorHandler(x11_error_handler);
    g_sessions[slot] = s;
    fprintf(stderr, "[x11_capture] create handle=%d display='%s' dpy=%p\n",
            slot, s->display_name[0] ? s->display_name : "default", (void*)s->dpy);
    return slot;
}

void x11_capture_destroy(int handle) {
    CaptureSession* s = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_sessions_mtx);
        if (handle < 0 || handle >= MAX_SESSIONS) return;
        s = g_sessions[handle];
        g_sessions[handle] = nullptr;
    }
    if (!s) return;
    free_shm_image(s);
    if (s->dpy) {
        if (s->target && s->composite_ok.load()) {
            XCompositeUnredirectWindow(s->dpy, s->target, CompositeRedirectAutomatic);
        }
        XCloseDisplay(s->dpy);
    }
    delete s;
}

void x11_capture_set_display(int handle, const char* displayName) {
    CaptureSession* s = get_session(handle);
    if (!s) return;
    if (s->dpy) {
        const char* cur = DisplayString(s->dpy);
        if (displayName && cur && strcmp(displayName, cur) == 0) return;
        XCloseDisplay(s->dpy);
        s->dpy = nullptr;
    }
    if (displayName && *displayName) {
        strncpy(s->display_name, displayName, sizeof(s->display_name) - 1);
        s->display_name[sizeof(s->display_name) - 1] = 0;
    } else {
        s->display_name[0] = 0;
    }
    s->dpy = XOpenDisplay(s->display_name[0] ? s->display_name : nullptr);
    fprintf(stderr, "[x11_capture] set_display(%d, '%s') -> dpy=%p\n",
            handle, s->display_name[0] ? s->display_name : "default", (void*)s->dpy);
}

bool x11_capture_init(int handle, int pid, int requested_width, int requested_height) {
    CaptureSession* s = get_session(handle);
    if (!s) return false;
    if (!s->dpy) {
        s->dpy = XOpenDisplay(s->display_name[0] ? s->display_name : nullptr);
        if (!s->dpy) { fprintf(stderr, "[x11_capture] XOpenDisplay failed (handle %d)\n", handle); return false; }
        XSetErrorHandler(x11_error_handler);
    }

    Window root = DefaultRootWindow(s->dpy);
    Atom pid_atom = XInternAtom(s->dpy, "_NET_WM_PID", False);
    s->target = find_window_by_pid_rec(s->dpy, root, (pid_t)pid, pid_atom);
    if (!s->target) { fprintf(stderr, "[x11_capture] window for pid %d not found (handle %d)\n", pid, handle); return false; }

    XWindowAttributes attr;
    if (!XGetWindowAttributes(s->dpy, s->target, &attr)) { fprintf(stderr, "[x11_capture] XGetWindowAttributes failed\n"); return false; }
    s->width = attr.width > 0 ? attr.width : requested_width;
    s->height = attr.height > 0 ? attr.height : requested_height;

    XSetInputFocus(s->dpy, s->target, RevertToParent, CurrentTime);

    if (XShmQueryExtension(s->dpy)) {
        if (!create_shm_image(s, s->width, s->height))
            fprintf(stderr, "[x11_capture] XShm create failed, fallback XGetImage\n");
    }

    g_last_error.store(0);
    XCompositeRedirectWindow(s->dpy, s->target, CompositeRedirectAutomatic);
    XSync(s->dpy, False);
    s->composite_ok.store(g_last_error.load() == 0);
    fprintf(stderr, "[x11_capture] init handle=%d pid=%d win=0x%lx size=%dx%d composite=%d shm=%d\n",
            handle, pid, (unsigned long)s->target, s->width, s->height,
            (int)s->composite_ok.load(), (int)(s->ximg != nullptr));
    return true;
}

int x11_capture_get_width(int handle) {
    CaptureSession* s = get_session(handle);
    return s ? s->width : 0;
}

int x11_capture_get_height(int handle) {
    CaptureSession* s = get_session(handle);
    return s ? s->height : 0;
}

void x11_capture_frame(int handle, uint8_t* out_bgra) {
    CaptureSession* s = get_session(handle);
    if (!s || !s->dpy || !s->target || !out_bgra) return;

    XWindowAttributes attr;
    if (XGetWindowAttributes(s->dpy, s->target, &attr)) {
        if (attr.width > 0 && attr.height > 0 && (attr.width != s->width || attr.height != s->height)) {
            s->width = attr.width; s->height = attr.height;
            if (s->ximg) { free_shm_image(s); create_shm_image(s, s->width, s->height); }
        }
    }

    bool captured = false;
    if (s->composite_ok.load()) {
        g_last_error.store(0);
        Pixmap pm = XCompositeNameWindowPixmap(s->dpy, s->target);
        XSync(s->dpy, False);
        if (pm && g_last_error.load() == 0) {
            if (s->ximg && s->shm_attached) {
                XShmGetImage(s->dpy, pm, s->ximg, 0, 0, AllPlanes);
                convert_image_to_bgra(s->ximg, out_bgra, s->width, s->height);
                captured = true;
            } else {
                XImage* img = XGetImage(s->dpy, pm, 0, 0, s->width, s->height, AllPlanes, ZPixmap);
                if (img) { convert_image_to_bgra(img, out_bgra, s->width, s->height); XDestroyImage(img); captured = true; }
            }
            XFreePixmap(s->dpy, pm);
        }
    }

    if (!captured) {
        XImage* img = XGetImage(s->dpy, s->target, 0, 0, s->width, s->height, AllPlanes, ZPixmap);
        if (img) { convert_image_to_bgra(img, out_bgra, s->width, s->height); XDestroyImage(img); }
    }
}

void x11_send_keysym(int handle, const char* keysym_name, int down) {
    CaptureSession* s = get_session(handle);
    if (!s || !s->dpy || !s->target || !keysym_name) return;
    KeySym ks = XStringToKeysym(keysym_name);
    if (ks == NoSymbol) return;
    KeyCode kc = XKeysymToKeycode(s->dpy, ks);
    if (!kc) return;

    XSetInputFocus(s->dpy, s->target, RevertToParent, CurrentTime);
    XTestFakeKeyEvent(s->dpy, kc, down ? True : False, 0);
    XFlush(s->dpy);
}

void x11_capture_shutdown(int handle) {
    CaptureSession* s = get_session(handle);
    if (!s) return;
    free_shm_image(s);
    if (s->dpy) {
        if (s->target && s->composite_ok.load())
            XCompositeUnredirectWindow(s->dpy, s->target, CompositeRedirectAutomatic);
        XCloseDisplay(s->dpy);
        s->dpy = nullptr;
    }
    s->target = 0;
    s->composite_ok.store(false);
}

} // extern "C"
