/* ssbu_jit.dll: guest code run live, by dynarmic (ssbu_jit.h).
 *
 * The rest of the game is C functions `void f(Cpu *)` that call each other through rt_lookup. Here a module's own
 * arm64 code is one of them: JitEnter takes the context at a guest function's entry, runs its code translated as it is
 * reached, and gives the context back at its return.
 *
 * Only the ranges given with JitRange are translated. Everywhere else the code dynarmic reads is one word, a system
 * call of our own: the translated code stops there, JitEnter puts the registers into the context, has the native
 * function at that address run (a function of the game's, of the runtime's, another plugin's) and goes on at the
 * return address. dynarmic's own frames are never on the stack while a native function runs. So a guest C++ exception
 * (a host one here, runtime/hle_unwind.c), a longjmp and a change of fiber pass through JitEnter as through any
 * recompiled function, and a native function may enter again.
 *
 * Memory is the guest's own addresses, read and written directly; an access that faults comes to the callbacks below,
 * which ask the runtime (null_page.h: 0, as on an emulator). */
#include <windows.h>
#include <intrin.h>

#include <atomic>
#include <cstdlib>
#include <cstring>
#include <memory>
#include <mutex>
#include <optional>

#include <dynarmic/interface/A64/a64.h>
#include <dynarmic/interface/A64/config.h>
#include <dynarmic/interface/exclusive_monitor.h>
#include <dynarmic/interface/store_marks.h>   // (jit/dynarmic-store-marks.patch)

extern "C" {
#include "../runtime/ssbu_jit.h"
}

using namespace Dynarmic;

namespace {
constexpr std::uint32_t OUT_SVC = 0xD4000001u | (0xF00Du << 5);   // svc #0xf00d: the end of the translated code
constexpr std::uint32_t HOOK_SVC = 0xD4000001u | (0xF00Cu << 5);  // svc #0xf00c: hooks run before the instruction there
constexpr std::uint64_t RETURN_HERE = 0x00007EADBEEF0000ull;      // a return address no code has
constexpr std::size_t MAX_THREADS = 96, MAX_RANGES = 4608;

JitHost host;
struct Range { std::uint64_t start, end; };
struct Ranges { std::uint32_t n; Range r[1]; };        // (by address; a new one takes the old one's place, which stays: a reader may be in it)
std::atomic<const Ranges*> ranges{nullptr};
std::mutex ranges_lock;
std::atomic<std::uint64_t> enters{0}, calls_out{0}, svcs{0}, bad{0};
std::atomic<std::uint32_t> thread_n{0};
ExclusiveMonitor* monitor;
std::uint64_t enter_address;   // (JitEnter's)

const Range* range_of(std::uint64_t a) {
    const Ranges* all = ranges.load(std::memory_order_acquire);
    std::uint32_t lo = 0, hi = all ? all->n : 0;
    while (lo < hi) {
        const std::uint32_t mid = (lo + hi) / 2;
        if (all->r[mid].start <= a) lo = mid + 1; else hi = mid;
    }
    return lo && a < all->r[lo - 1].end ? &all->r[lo - 1] : nullptr;
}

/* A store made here, not by the translated code: its mark, after it (rt_marks.h). Stores of 16 bytes at most: one mark. */
void wrote(std::uint64_t a) {
    if (a - host.marks_low < host.marks_bytes) std::atomic_ref<std::uint8_t>(*reinterpret_cast<std::uint8_t*>((a >> 8) + host.marks_at)).store(1, std::memory_order_release);
}
bool wrote(std::uint64_t a, bool done) { if (done) wrote(a); return done; }

struct Core final : A64::UserCallbacks {
    std::unique_ptr<A64::Jit> jit;
    std::uint64_t tpidr = 0, tpidrro = 0;
    std::uint32_t svc = 0;
    bool running = false;
    std::uint64_t past = ~0ull;
    std::optional<A64::Exception> stopped;
    std::uint64_t stopped_at = 0;

    template<typename T> T rd(std::uint64_t a) {
        T v{};
        if (host.bad_access(a, 0, jit->GetPC())) { bad.fetch_add(1, std::memory_order_relaxed); return v; }
        std::memcpy(&v, reinterpret_cast<const void*>(a), sizeof v);
        return v;
    }
    template<typename T> void wr(std::uint64_t a, T v) {
        if (host.bad_access(a, 1, jit->GetPC())) { bad.fetch_add(1, std::memory_order_relaxed); return; }
        std::memcpy(reinterpret_cast<void*>(a), &v, sizeof v);
        wrote(a);
    }
    std::optional<std::uint32_t> MemoryReadCode(A64::VAddr a) override {
        if (!range_of(a)) return OUT_SVC;
        std::uint32_t word = *reinterpret_cast<const std::uint32_t*>(a);
        const int is = host.code_at(a, &word);
        if (a == past) return word;   // (the instruction itself, after its hooks: JitEnter's step)
        return is & JIT_LEAVE ? OUT_SVC : is & JIT_INLINE ? HOOK_SVC : word;
    }
    std::uint8_t MemoryRead8(A64::VAddr a) override { return rd<std::uint8_t>(a); }
    std::uint16_t MemoryRead16(A64::VAddr a) override { return rd<std::uint16_t>(a); }
    std::uint32_t MemoryRead32(A64::VAddr a) override { return rd<std::uint32_t>(a); }
    std::uint64_t MemoryRead64(A64::VAddr a) override { return rd<std::uint64_t>(a); }
    A64::Vector MemoryRead128(A64::VAddr a) override { return rd<A64::Vector>(a); }
    void MemoryWrite8(A64::VAddr a, std::uint8_t v) override { wr(a, v); }
    void MemoryWrite16(A64::VAddr a, std::uint16_t v) override { wr(a, v); }
    void MemoryWrite32(A64::VAddr a, std::uint32_t v) override { wr(a, v); }
    void MemoryWrite64(A64::VAddr a, std::uint64_t v) override { wr(a, v); }
    void MemoryWrite128(A64::VAddr a, A64::Vector v) override { wr(a, v); }
    // (a compare-and-swap against what was read, as the recompiled code's stxr: the two work on the same locks)
    bool MemoryWriteExclusive8(A64::VAddr a, std::uint8_t v, std::uint8_t e) override {
        return host.bad_access(a, 1, jit->GetPC()) || wrote(a, _InterlockedCompareExchange8(reinterpret_cast<volatile char*>(a), (char)v, (char)e) == (char)e);
    }
    bool MemoryWriteExclusive16(A64::VAddr a, std::uint16_t v, std::uint16_t e) override {
        return host.bad_access(a, 1, jit->GetPC()) || wrote(a, _InterlockedCompareExchange16(reinterpret_cast<volatile short*>(a), (short)v, (short)e) == (short)e);
    }
    bool MemoryWriteExclusive32(A64::VAddr a, std::uint32_t v, std::uint32_t e) override {
        return host.bad_access(a, 1, jit->GetPC()) || wrote(a, _InterlockedCompareExchange(reinterpret_cast<volatile long*>(a), (long)v, (long)e) == (long)e);
    }
    bool MemoryWriteExclusive64(A64::VAddr a, std::uint64_t v, std::uint64_t e) override {
        return host.bad_access(a, 1, jit->GetPC()) || wrote(a, _InterlockedCompareExchange64(reinterpret_cast<volatile long long*>(a), (long long)v, (long long)e) == (long long)e);
    }
    bool MemoryWriteExclusive128(A64::VAddr a, A64::Vector v, A64::Vector e) override {
        if (host.bad_access(a, 1, jit->GetPC())) return true;
        return wrote(a, _InterlockedCompareExchange128(reinterpret_cast<volatile long long*>(a), (long long)v[1], (long long)v[0], reinterpret_cast<long long*>(e.data())) != 0);
    }

    void stop(std::uint64_t pc, A64::Exception e) { stopped = e; stopped_at = pc; jit->HaltExecution(HaltReason::UserDefined2); }
    void InterpreterFallback(A64::VAddr pc, std::size_t) override { stop(pc, A64::Exception::UnallocatedEncoding); }
    void CallSVC(std::uint32_t n) override { svc = n; jit->HaltExecution(HaltReason::UserDefined1); }
    void ExceptionRaised(A64::VAddr pc, A64::Exception e) override {
        switch (e) {   // (hints: nothing to do)
        case A64::Exception::WaitForInterrupt: case A64::Exception::WaitForEvent: case A64::Exception::SendEvent:
        case A64::Exception::SendEventLocal: case A64::Exception::Yield: return;
        default: stop(pc, e);
        }
    }
    void AddTicks(std::uint64_t) override {}
    std::uint64_t GetTicksRemaining() override { return ~0ull >> 1; }
    std::uint64_t GetCNTPCT() override { return host.ticks(); }

    explicit Core(std::size_t id) {
        A64::UserConfig c{};
        c.callbacks = this;
        c.processor_id = id;
        c.global_monitor = monitor;
        c.fastmem_pointer = 0;
        c.fastmem_address_space_bits = 64;
        c.recompile_on_fastmem_failure = false;
        c.tpidr_el0 = &tpidr;
        c.tpidrro_el0 = &tpidrro;
        c.cntfrq_el0 = 19200000;
        c.dczid_el0 = 4;
        c.define_unpredictable_behaviour = true;
        c.enable_cycle_counting = false;
        c.wall_clock_cntpct = true;
        c.code_cache_size = 32u << 20;
        jit = std::make_unique<A64::Jit>(c);
    }
};

thread_local Core* core_of_thread;
std::atomic<Core*> cores[MAX_THREADS];

// (never inlined, and asked again after every native call: a fiber may go on on another thread)
__declspec(noinline) Core* core() {
    if (!core_of_thread) {
        std::uint32_t id = thread_n.fetch_add(1);
        if (id >= MAX_THREADS) return nullptr;
        core_of_thread = new Core(id);
        cores[id].store(core_of_thread, std::memory_order_release);
    }
    return core_of_thread;
}

void load(A64::Jit& j, const JitCpu* c, std::uint64_t lr, std::uint64_t pc) {
    std::array<std::uint64_t, 31> x;
    std::memcpy(x.data(), c->x, sizeof x);
    x[30] = lr;
    j.SetRegisters(x);
    std::array<A64::Vector, 32> v;
    std::memcpy(v.data(), c->v, sizeof v);
    j.SetVectors(v);
    j.SetSP(c->sp);
    j.SetFpcr(c->fpcr);
    j.SetPC(pc);
}

void store(const A64::Jit& j, JitCpu* c) {
    auto x = j.GetRegisters();
    std::memcpy(c->x, x.data(), sizeof c->x);
    auto v = j.GetVectors();
    std::memcpy(c->v, v.data(), sizeof c->v);
    c->sp = j.GetSP();
    c->fpcr = j.GetFpcr();
}

/* Whether a function of this entry's frames has a call just before `pad` under way: its return address is the native
 * call's own, or saved on the stack. For a pad that sets its own stack pointer (Smashline's interpreter, called back by the
 * handler it gave: tools/recomp.py adr_landing_pads), whose resumed one says nothing where the runtime cannot tell the
 * right one (runtime/hle_unwind.c pad_own_sp). */
bool waits_before(std::uint64_t pad, std::uint64_t ret, std::uint64_t sp, std::uint64_t sp0) {
    constexpr std::uint64_t CLOSE_BY = 0x40;
    if (pad - ret <= CLOSE_BY) return true;
    for (std::uint64_t a = sp & ~7ull; a < sp0 && a - sp < 0x100000; a += 8)
        if (pad - *reinterpret_cast<const std::uint64_t*>(a) <= CLOSE_BY) return true;
    return false;
}

/* A native function called from this code. Its result: 0, or a guest C++ exception came out of it for a landing pad in
 * this code, in a frame of this entry (its stack pointer between the call's and the entry's), and that pad; the registers
 * are in the context, as the recompiled code has them there (recomp.h). Any other goes on to the frame that owns it. */
int lands_here(const EXCEPTION_RECORD* r, std::uint64_t ret, std::uint64_t sp, std::uint64_t sp0) {
    if (r->ExceptionCode != JIT_EH_CODE || r->NumberParameters < 2 || !range_of(r->ExceptionInformation[0])) return EXCEPTION_CONTINUE_SEARCH;
    const std::uint64_t pad = r->ExceptionInformation[0], at = r->ExceptionInformation[1];
    if (at > sp0) return EXCEPTION_CONTINUE_SEARCH;   // (an older frame than this entry's: what its stack still holds says nothing)
    return at >= sp || waits_before(pad, ret, sp, sp0) ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH;
}
__declspec(noinline) std::uint64_t call_native(void (*f)(void*), JitCpu* c, std::uint64_t sp0) {
    const std::uint64_t sp = c->sp, ret = c->x[30];
    __try { f(c); return 0; }
    __except (lands_here(GetExceptionInformation()->ExceptionRecord, ret, sp, sp0)) { return c->x[30]; }   // (the pad: rt_unwind_jumpto)
}

/* The guest address of a native function that is only an entry to this code (runtime/hle_live.c live_function), or 0. */
std::uint64_t entry_of(void (*f)(void*)) {
    const auto* p = reinterpret_cast<const std::uint8_t*>(f);
    std::uint64_t enter = 0, guest = 0;
    if (p[0] != 0x48 || p[1] != 0xBA || p[10] != 0x48 || p[11] != 0xB8 || p[20] != 0xFF || p[21] != 0xE0) return 0;
    std::memcpy(&guest, p + 2, 8);
    std::memcpy(&enter, p + 12, 8);
    return enter == enter_address ? guest : 0;
}

const char* words(A64::Exception e) {
    switch (e) {
    case A64::Exception::UnallocatedEncoding: return "an instruction there is none of";
    case A64::Exception::ReservedValue: return "an instruction with a reserved value";
    case A64::Exception::UnpredictableInstruction: return "an unpredictable instruction";
    case A64::Exception::Breakpoint: return "brk (the plugin stopped itself: a Rust panic, or an abort)";
    default: return "code that cannot be run";
    }
}
}  // namespace

static_assert(sizeof(JitCpu) == 256 + 512 + 8 + 16 + 8 && offsetof(JitCpu, v) == 256 && offsetof(JitCpu, tpidr) == 776);

extern "C" __declspec(dllexport) void JitEnter(JitCpu* c, std::uint64_t pc);

extern "C" __declspec(dllexport) int JitOpen(const JitHost* h) {
    if (h->api != SSBU_JIT_API || h->size != sizeof host) return 0;
    host = *h;
    if (host.marks_bytes) { StoreMarks::on = true; StoreMarks::at = static_cast<int>(host.marks_at); }
    enter_address = reinterpret_cast<std::uint64_t>(&JitEnter);
    monitor = new ExclusiveMonitor(MAX_THREADS);
    return 1;
}

extern "C" __declspec(dllexport) void JitForget(std::uint64_t start, std::uint64_t size) {
    for (auto& k : cores) if (Core* c = k.load(std::memory_order_acquire)) c->jit->InvalidateCacheRange(start, size);
}

extern "C" __declspec(dllexport) int JitRange(std::uint64_t start, std::uint64_t size) {
    std::lock_guard hold{ranges_lock};
    const Ranges* was = ranges.load();
    const std::uint32_t n = was ? was->n : 0;
    if (n == MAX_RANGES || !size) return 0;
    Ranges* now = static_cast<Ranges*>(std::malloc(sizeof(Ranges) + n * sizeof(Range)));
    if (!now) return 0;
    std::uint32_t i = 0;
    for (; i < n && was->r[i].start < start; i++) now->r[i] = was->r[i];
    now->r[i] = {start, start + size};
    for (; i < n; i++) now->r[i + 1] = was->r[i];
    now->n = n + 1;
    ranges.store(now, std::memory_order_release);
    JitForget(start, size);   // (a call there has left the live code until now)
    return 1;
}

extern "C" __declspec(dllexport) int JitRunning(void) { return core_of_thread && core_of_thread->running; }

extern "C" __declspec(dllexport) void JitStatsGet(JitStats* s) {
    *s = {enters.load(), calls_out.load(), svcs.load(), bad.load(), thread_n.load()};
}

static void run(JitCpu* c, std::uint64_t pc, bool original) {
    enters.fetch_add(1, std::memory_order_relaxed);
    /* The caller's return address stays the real one where it can (the guest's unwinder reads it off the stack); one in
     * translated code, or none, would not stop there. */
    const std::uint64_t lr0 = c->x[30], sp0 = c->sp;
    const std::uint64_t back = !lr0 || range_of(lr0) ? RETURN_HERE : lr0;
    std::uint64_t lr = back, past = ~0ull;
    std::uint32_t flags = 0;
    if (original) {   // (past the hook in its place, not past those before its first instruction)
        std::uint32_t word = 0;
        if (host.code_at(pc, &word) & JIT_INLINE) host.inline_hook(c, pc);
        past = pc;
    }
    for (;;) {
        Core* k = core();
        if (!k) { host.trap(c, pc, "more threads in plugins' code than there is room for"); return; }
        A64::Jit& j = *k->jit;
        load(j, c, lr, pc);
        k->tpidr = c->tpidr; k->tpidrro = c->tpidrro;
        k->svc = ~0u; k->stopped.reset();
        HaltReason why{};
        const auto halted = [&] { return Has(why, HaltReason::UserDefined1) || Has(why, HaltReason::UserDefined2); };
        k->running = true;
        if (past != ~0ull) {   // (one instruction, its hooks done)
            j.SetPstate(flags);
            k->past = past;
            do why = j.Step(); while (!halted() && !Has(why, HaltReason::Step));
            k->past = past = ~0ull;
        }
        while (!halted()) why = j.Run();
        k->running = false;
        store(j, c);
        c->tpidr = k->tpidr;
        pc = j.GetPC();
        if (k->stopped) { host.trap(c, k->stopped_at, words(*k->stopped)); return; }
        if (k->svc == 0xF00C) {   // hooks before the instruction there
            past = pc -= 4;
            flags = j.GetPstate();
            if (lr0 != back && c->x[30] == back) { c->x[30] = lr0; host.inline_hook(c, pc); if (c->x[30] == lr0) c->x[30] = back; }
            else host.inline_hook(c, pc);
            lr = c->x[30];
            continue;
        }
        if (k->svc != 0xF00D) {   // the plugin's own system call: on after it
            svcs.fetch_add(1, std::memory_order_relaxed);
            lr = c->x[30];
            host.svc(c, k->svc);
            continue;
        }
        const std::uint64_t to = pc - 4;   // (the word that stopped it is at the address jumped to)
        if (to == back && c->sp == sp0) { c->x[30] = lr0; return; }
        const std::uint64_t ret = c->x[30];
        calls_out.fetch_add(1, std::memory_order_relaxed);
        void (*f)(void*) = host.lookup(to);
        if (std::uint64_t in = entry_of(f); in && (range_of(ret) || ret == back)) { pc = in; lr = ret; continue; }   // (another plugin's: no way out and in)
        if (std::uint64_t pad = call_native(f, c, sp0)) { pc = pad; lr = c->x[30]; continue; }
        /* The native function has returned to its caller: this code, or - a jump, not a call - this function's own caller. */
        if (ret == back && c->sp == sp0) { c->x[30] = lr0; return; }
        pc = lr = ret;
    }
}

extern "C" __declspec(dllexport) void JitEnter(JitCpu* c, std::uint64_t pc) { run(c, pc, false); }
extern "C" __declspec(dllexport) void JitEnterOriginal(JitCpu* c, std::uint64_t pc) { run(c, pc, true); }
