// Which C# methods .NET's interpreter takes long to translate, in the running page. Linked in only with -p:TranslateTimes=true.
//
// A page without AOT runs in the interpreter. It translates a method at its first call, and once more, optimized, at its 1,001st: that second
// translation grows faster than the method does and blocks the page (1.7 s for one method in the first answer of E2B, 12-31). Chrome's profiler
// shows only the interpreter's own C functions; this prints the C# method, once for each translation that took 10 ms or longer.
#include <stdio.h>
#include <emscripten.h>

typedef struct { void *method; } InterpMethod;   // its first field in .NET 8 to 10 (interp-internals.h: must stay first)
extern char *mono_method_full_name(void *method, int signature);
extern void __real_mono_interp_transform_method(InterpMethod *imethod, void *context, void *error);

void __wrap_mono_interp_transform_method(InterpMethod *imethod, void *context, void *error)
{
    double start = emscripten_get_now();
    __real_mono_interp_transform_method(imethod, context, error);
    double ms = emscripten_get_now() - start;
    if (ms >= 10) printf("[translate] %.0f ms at %.2f s: %s\n", ms, start / 1000, mono_method_full_name(imethod->method, 1));
}
