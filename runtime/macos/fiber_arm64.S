/* Fiber stack switching for macOS on arm64 (runtime/macos/fiber.c; Linux's x86-64 version is in
 * runtime/linux/win32.c).
 *
 * rt_fiber_switch(void **save_sp, void *load_sp): save the callee-saved registers (x19-x28, the
 * frame pointer and return address, d8-d15) and the floating-point control register in a frame
 * on this stack, store the stack pointer in *save_sp, take load_sp and restore that stack's
 * frame the same way, and return into it. 176 bytes: x19-x28 at 0, x29/x30 at 80, d8-d15 at 96,
 * FPCR at 160. x18 is the platform's and never touched.
 *
 * A new fiber's stack holds such a frame "returning" into rt_fiber_trampoline with the fiber
 * in x19 and x29 zero: it calls rt_fiber_entry(fiber), which never returns. Its frame-pointer
 * chain ends there (x29 = 0) and the unwinder's too (no return address), for backtrace(), the
 * profiler and C++ exceptions alike. */
    .text

    .globl _rt_fiber_switch
    .private_extern _rt_fiber_switch
    .p2align 2
_rt_fiber_switch:
    sub sp, sp, #176
    stp x19, x20, [sp, #0]
    stp x21, x22, [sp, #16]
    stp x23, x24, [sp, #32]
    stp x25, x26, [sp, #48]
    stp x27, x28, [sp, #64]
    stp x29, x30, [sp, #80]
    stp d8, d9, [sp, #96]
    stp d10, d11, [sp, #112]
    stp d12, d13, [sp, #128]
    stp d14, d15, [sp, #144]
    mrs x9, fpcr
    str x9, [sp, #160]
    mov x9, sp
    str x9, [x0]
    mov sp, x1
    ldr x9, [sp, #160]
    msr fpcr, x9
    ldp d14, d15, [sp, #144]
    ldp d12, d13, [sp, #128]
    ldp d10, d11, [sp, #112]
    ldp d8, d9, [sp, #96]
    ldp x29, x30, [sp, #80]
    ldp x27, x28, [sp, #64]
    ldp x25, x26, [sp, #48]
    ldp x23, x24, [sp, #32]
    ldp x21, x22, [sp, #16]
    ldp x19, x20, [sp, #0]
    add sp, sp, #176
    ret

    .globl _rt_fiber_trampoline
    .private_extern _rt_fiber_trampoline
    .p2align 2
_rt_fiber_trampoline:
    .cfi_startproc
    .cfi_undefined lr
    mov x29, #0
    mov x0, x19
    bl _rt_fiber_entry
    brk #0x1
    .cfi_endproc

/* Rollback netplay's registers (hle_rb_state.c): RtlCaptureContext(CONTEXT *) records the caller's,
 * as they will be when it returns; RtlRestoreContext(const CONTEXT *, NULL) resumes them, on the
 * stack they name, and never returns. The CONTEXT is runtime/linux/include/windows.h's with its
 * macOS part: the stack pointer at 0x98 (Rsp), x0 at 0xB0 (Rdi: a restored function's argument),
 * the address to go on at 0xF8 (Rip), then x19-x30 at 0x100, d8-d15 at 0x160, FPCR at 0x1A0, FPSR
 * at 0x1A8. A call keeps no other register of its caller's; x18 is the system's. */
    .globl _RtlCaptureContext
    .private_extern _RtlCaptureContext
    .p2align 2
_RtlCaptureContext:
    mov w9, #0x7
    movk w9, #0x10, lsl #16
    str w9, [x0, #0x30]
    mov x9, sp
    str x9, [x0, #0x98]
    str x0, [x0, #0xB0]
    str x30, [x0, #0xF8]
    stp x19, x20, [x0, #0x100]
    stp x21, x22, [x0, #0x110]
    stp x23, x24, [x0, #0x120]
    stp x25, x26, [x0, #0x130]
    stp x27, x28, [x0, #0x140]
    stp x29, x30, [x0, #0x150]
    stp d8, d9, [x0, #0x160]
    stp d10, d11, [x0, #0x170]
    stp d12, d13, [x0, #0x180]
    stp d14, d15, [x0, #0x190]
    mrs x9, fpcr
    mrs x10, fpsr
    stp x9, x10, [x0, #0x1A0]
    ret

    .globl _RtlRestoreContext
    .private_extern _RtlRestoreContext
    .p2align 2
_RtlRestoreContext:
    ldp x9, x10, [x0, #0x1A0]
    msr fpcr, x9
    msr fpsr, x10
    ldp x19, x20, [x0, #0x100]
    ldp x21, x22, [x0, #0x110]
    ldp x23, x24, [x0, #0x120]
    ldp x25, x26, [x0, #0x130]
    ldp x27, x28, [x0, #0x140]
    ldp x29, x30, [x0, #0x150]
    ldp d8, d9, [x0, #0x160]
    ldp d10, d11, [x0, #0x170]
    ldp d12, d13, [x0, #0x180]
    ldp d14, d15, [x0, #0x190]
    ldr x9, [x0, #0x98]
    ldr x16, [x0, #0xF8]
    ldr x0, [x0, #0xB0]
    mov sp, x9
    br x16
