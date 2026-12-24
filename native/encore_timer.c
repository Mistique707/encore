/* frei0r source plugin whose only job is to raise the Windows timer to 1 ms inside the ffmpeg process.
   Without it, frame pacing is limited by the default 15.6 ms timer and 60 fps capture drops frames.
   Build: gcc -O2 -s -shared -static-libgcc -o encore_timer.dll encore_timer.c -lwinmm */
#include <windows.h>
#include <mmsystem.h>
#include <stdint.h>

typedef struct { const char *name, *author; int type, color, frei0r, major, minor, params; const char *explanation; } info_t;
typedef struct { const char *name; int type; const char *explanation; } param_t;
#define API __declspec(dllexport)

API int  f0r_init(void) { timeBeginPeriod(1); return 1; } /* held until the process exits */
API void f0r_deinit(void) {}
API void f0r_get_plugin_info(info_t *i) { info_t v = { "encore_timer", "Encore", 1, 0, 1, 1, 0, 0, "1 ms timer" }; *i = v; }
API void f0r_get_param_info(param_t *p, int n) { (void)p; (void)n; }
API void *f0r_construct(unsigned w, unsigned h) { static int x; (void)w; (void)h; return &x; }
API void f0r_destruct(void *i) { (void)i; }
API void f0r_set_param_value(void *i, void *p, int n) { (void)i; (void)p; (void)n; }
API void f0r_get_param_value(void *i, void *p, int n) { (void)i; (void)p; (void)n; }
API void f0r_update(void *i, double t, const uint32_t *in, uint32_t *out) { (void)i; (void)t; (void)in; (void)out; }
