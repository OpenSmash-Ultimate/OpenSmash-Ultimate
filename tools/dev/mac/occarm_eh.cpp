/* occarm.c's C++ side: a guest exception thrown through the functions compared, and caught when nobody takes it. */
#include "recomp.h"
extern "C" {
int call_checked(GuestFn *f, Cpu *c, u64 at);
void throw_signal(u64 lp, u64 sp) { throw RtEhSignal{lp, sp}; }
int try_call(GuestFn *f, Cpu *c, u64 at) {
    try { return call_checked(f, c, at); } catch (const RtEhSignal &) { return 2; }
}
}
