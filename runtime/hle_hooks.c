/* Hook slots (tools/hooks.txt `hookable`; runtime/hookable.h): where they are, and putting a
 * hook in one. Each slot adds itself to the list from a constructor, before main runs. */
#include "hookable.h"
#include <stdlib.h>

static RtHook *hooks;

void rt_hook_add(RtHook *h) {
    RtHook *top = __atomic_load_n(&hooks, __ATOMIC_ACQUIRE);
    do h->next = top;
    while (!__atomic_compare_exchange_n(&hooks, &top, h, 1, __ATOMIC_RELEASE, __ATOMIC_ACQUIRE));
}

RtHook *rt_hook_list(void) { return __atomic_load_n(&hooks, __ATOMIC_ACQUIRE); }

static RtHook *find(u64 addr) {
    for (RtHook *h = rt_hook_list(); h; h = h->next)
        if (h->addr == addr) return h;
    return NULL;
}

GuestFn **rt_hook_slot(u64 guest_addr) { RtHook *h = find(guest_addr); return h ? &h->slot : NULL; }

GuestFn *rt_hook_body(u64 guest_addr) { RtHook *h = find(guest_addr); return h ? h->body : NULL; }

/* (*next written before the release that publishes hook: a caller that loads hook from the slot,
 * with acquire, finds it written) */
int rt_hook_install(GuestFn **slot, GuestFn *hook, GuestFn **next) {
    if (!slot) return 0;
    GuestFn *old = __atomic_load_n(slot, __ATOMIC_ACQUIRE);
    do __atomic_store_n(next, old, __ATOMIC_RELAXED);
    while (!__atomic_compare_exchange_n(slot, &old, hook, 0, __ATOMIC_RELEASE, __ATOMIC_ACQUIRE));
    return 1;
}

int rt_hook_remove(GuestFn **slot, GuestFn *hook, GuestFn *next) {
    return slot && __atomic_compare_exchange_n(slot, &hook, next, 0, __ATOMIC_RELEASE, __ATOMIC_RELAXED);
}

typedef struct HookRoute {
    u64 guest, replacement;
    GuestFn **entry, **slot;
    struct HookRoute *next;
} HookRoute;
static HookRoute *routes;

/* A host function pointer captured during install doesn't follow the guest
 * address if it gets hooked later. This matters when HDR hooks a callback
 * ARCropolis already installed, especially on hosts without inline detours. */
static void forward_route(u64 target, GuestFn *hook) {
    for (HookRoute *r = routes; r; r = r->next) {
        if (r->replacement != target || __atomic_load_n(r->entry, __ATOMIC_RELAXED) == hook) continue;
        if (r->slot) __atomic_store_n(r->slot, hook, __ATOMIC_RELEASE);
        __atomic_store_n(r->entry, hook, __ATOMIC_RELEASE);
        forward_route(r->guest, hook);
    }
}

int rt_hook_route(u64 target, u64 replacement, GuestFn **entry, GuestFn **slot, GuestFn *hook) {
    HookRoute *r = routes;
    while (r && r->guest != target) r = r->next;
    if (!r) {
        r = malloc(sizeof *r);
        if (!r) return 0;
        r->next = routes;
        routes = r;
    }
    r->guest = target;
    r->replacement = replacement;
    r->entry = entry;
    r->slot = slot;
    __atomic_store_n(entry, hook, __ATOMIC_RELEASE);
    forward_route(target, hook);
    return 1;
}
