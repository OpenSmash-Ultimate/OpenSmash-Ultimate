/* What the landing pads of our own compiler's code (tools/mac/occ_arm.c) call: the catch of the lifted C's __except (recomp.h).
 * The C++ runtime brings every RtEhSignal that passes a call with a guest landing site here; it goes on unwinding unless it is
 * for this frame. sp is the frame's guest SP at the call (~0: the pad sets its own), lp the pad's address. */
#include "recomp.h"

extern "C" {
void *__cxa_begin_catch(void *) noexcept;
void __cxa_end_catch();
[[noreturn]] void __cxa_rethrow();

void occ_landed(void *exception, u64 sp, u64 lp) {
    struct End {
        ~End() { __cxa_end_catch(); }
    } end;
    if (!rt_eh_filter((const RtEhSignal *)__cxa_begin_catch(exception), sp, lp))
        __cxa_rethrow();
}
}

/* RtEhSignal's type_info, which the code's tables name, for a build where no lifted file defines it */
void occ_type(void (*call)()) {
    try { call(); } catch (const RtEhSignal &) { }
}
