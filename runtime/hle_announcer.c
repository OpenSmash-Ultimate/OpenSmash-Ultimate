/* The announcer says the name of a fighter that went into the open game (hle_open_add.c).
 *
 * All the names he says are in one sound bank, loaded as the game starts. The CSK collection makes it longer there and then:
 * a hook in the bank's loading adds each name the plugins asked for (add_narration_characall_entry) that has a file in
 * mods:/sound/bank/narration, and one in the playing of a label adds them to the game's list of labels, once. So for a name
 * asked for later the game's own bank is let go and loaded again through the same hook, with what the hook made the last
 * time forgotten, and the list of labels gets the new names.
 *
 * The game (main 13.0.5): f_71023f0400 loads the 33 banks it keeps; the sound manager is **(main+0x5329f40):
 *   +0x8, +0x8c, +0x110  each bank's three files (nus3bank, tonelabel, nus3audio), a u32 each;
 *   +0x198               each bank's handle (the bank, a number; 16 bytes);
 *   +0x3b8               what holds the list of labels: +8 its data ("SLI", 1, how many, then hash, bank, sound; by hash).
 * The CSK collection keeps its own as Rust vectors (room, data, length), found from its parse_nus3; another version of it
 * than the one they are known for is left alone, and the name is there from the next start on.
 * (Not an HLE of anything: named hle_ so every build's runtime file pattern takes it.) SSBU_ANNOUNCER_AGAIN=0: never. */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "host.h"
#include "swap.h"

#ifdef _WIN32
#define MAIN 0x7100000000ull
#define GUEST_ALLOC (MAIN + 0x392e290)   /* (align, size) */
#define SOUND (MAIN + 0x5329f40)
#define SOUND_BANKS (MAIN + 0x593b3d8)   /* (what the loading takes first) */
#define BANK_NAMES (MAIN + 0x4546070)    /* (0x28 each: the nus3bank's hash first) */
#define BANK_LOAD_CALL (MAIN + 0x23f11d8)
#define BANK_LOAD (MAIN + 0x373a140)     /* (handle out, SOUND_BANKS, the three files) */
#define BANK_LET_GO (MAIN + 0x3737e70)
#define NO_FILE 0xFFFFFFu
#define SAY(...) do { fprintf(stderr, "[announcer] " __VA_ARGS__); fputc('\n', stderr); fflush(stderr); } while (0)

int rt_inline_hooked(u64 at);
void rt_inline_hook(Cpu *c, u64 at);

static u64 r64(u64 a) { return *P(u64, a); }
static u32 r32(u64 a) { return *P(u32, a); }
static void w64(u64 a, u64 v) { *PW(u64, a) = v; }
static void w32(u64 a, u32 v) { *PW(u32, a) = v; }

/* The CSK collection's own, from the start of its code (6.0.2): vectors, at their room. */
#define PARSE_NUS3 0xeaa20
enum { ASKED = 0x19fa08, SAID = 0x19fa30, BANK = 0x19fa58, AUDIO = 0x19fa80, LABELS = 0x19fb20, TONES = 0x19fb48, GAMES_OWN = 0x1a11ac,
       LOADING = 0x1a1238 };   /* (the bank being loaded: every bank read while it is the names' is taken for theirs) */
#define CSK_BANK_ID 0x1196u
static u64 csk(void) {
    static const struct { u32 at, word; } KNOWN[] = {{0xeaaa8, 0xf9450ee8}, {0xeaae0, 0xf9454908}, {0xeab48, 0xb901ad28}, {0xeabf8, 0x9128a35a},
        {0xeb5c8, 0x912d4108}, {0xeb74c, 0xb94a6b56}, {0xedd6c, 0xf9453388}, {0xee438, 0xf9459908}, {0xef1f4, 0xf9459508}};
    u64 at = rt_symbol("parse_nus3");
    char where[128], known[24];
    snprintf(known, sizeof known, "+0x%x", PARSE_NUS3);
    if (!at || !strstr(rt_describe(at, where, sizeof where), known)) return 0;
    at -= PARSE_NUS3;
    for (size_t i = 0; i < sizeof KNOWN / sizeof *KNOWN; i++) if (r32(at + KNOWN[i].at) != KNOWN[i].word) return 0;
    return at;
}
static u64 count_of(u64 vector) { return r64(vector + 16); }
/* (the old data stays: something may still read it) */
static void forget(u64 vector) { w64(vector, 0); w64(vector + 8, 8); w64(vector + 16, 0); }

static u64 hash40(const char *s, u64 n) {
    u32 crc = ~0u;
    for (u64 i = 0; i < n; i++) {
        u8 ch = (u8)s[i];
        crc ^= ch >= 'A' && ch <= 'Z' ? ch | 0x20 : ch;
        for (int k = 0; k < 8; k++) crc = crc >> 1 ^ (0xEDB88320u & (0u - (crc & 1)));
    }
    return (u64)(u32)~crc | (n & 0xFF) << 32;
}

static u64 call(Cpu *c, u64 fn, u64 a, u64 b, u64 x2, u64 x3, u64 x4) {
    Cpu was = *c;
    c->x[0] = a; c->x[1] = b; c->x[2] = x2; c->x[3] = x3; c->x[4] = x4;
    rt_call(c, fn);
    u64 r = c->x[0];
    *c = was;
    return r;
}

/* All the names put in the list of labels the hook made: the ones it has too, for a name whose file came only now moves the
 * ones after it. (None made yet: it makes it with all of them.) */
static int add_labels(Cpu *c, u64 csk_at, u64 holder) {
    u64 all = count_of(csk_at + SAID), old = r64(csk_at + LABELS + 8);
    if (!count_of(csk_at + LABELS)) return 1;
    u32 n = r32(old + 8), more = (u32)all;
    u64 to = call(c, GUEST_ALLOC, 0x10, 12 + 16ull * (n + more), 0, 0, 0);
    if (!to) return 0;
    memcpy(G2W(to, 12 + 16ull * (n + more)), G2H(old), 12 + 16ull * n);
    for (u64 i = 0; i < all; i++) {
        u64 name = r64(csk_at + SAID + 8) + 24 * i, hash = hash40(P(const char, r64(name + 8)), r64(name + 16));
        u32 at = 0;
        while (at < n && r64(to + 12 + 16ull * at) < hash) at++;
        u64 entry = to + 12 + 16ull * at;
        if (at == n || r64(entry) != hash) { memmove(G2W(entry + 16, 16ull * (n - at) + 1), G2H(entry), 16ull * (n - at)); n++; }
        w64(entry, hash);
        w32(entry + 8, CSK_BANK_ID);
        w32(entry + 12, r32(csk_at + GAMES_OWN) + (u32)i);
    }
    w32(to + 8, n);
    w64(csk_at + LABELS, 0);   /* (no room of its own: never given back) */
    w64(csk_at + LABELS + 8, to);
    w64(csk_at + LABELS + 16, 12 + 16ull * n);
    w64(holder + 8, to);
    return 1;
}

/* How many names were asked for (before the new mods' code runs), then: the ones asked for since. On the game's thread. */
u64 announcer_names(void) {
    u64 at = csk();
    return at ? count_of(at + ASKED) : 0;
}
void announcer_again(Cpu *c, u64 before) {
    const char *off = getenv("SSBU_ANNOUNCER_AGAIN");
    static const char NAME[] = "sound/bank/narration/vc_narration_characall.nus3bank";
    u64 at = csk(), sound = r64(SOUND) ? r64(r64(SOUND)) : 0;
    if (off && *off == '0') return;
    if (!at || !sound || !rt_inline_hooked(BANK_LOAD_CALL)) { SAY("another CSK collection than the one known here: new names from the next start on"); return; }
    if (count_of(at + ASKED) <= before) return;
    ULONGLONG t0 = GetTickCount64();
    u32 n = 0;
    while (n < 33 && (r64(BANK_NAMES + 0x28ull * n) & 0xFFFFFFFFFFull) != hash40(NAME, sizeof NAME - 1)) n++;
    u64 files = sound + 4ull * n, bank = sound + 0x198 + 16ull * n;
    if (n == 33 || r32(files + 8) == NO_FILE || r32(files + 0x8c) == NO_FILE || r32(files + 0x110) == NO_FILE || !r64(bank)) {
        SAY("the bank of the names is not there");
        return;
    }
    u64 said = count_of(at + SAID);
    static const u32 MADE[] = {SAID, BANK, AUDIO, TONES};
    for (int i = 0; i < 4; i++) if ((i64)r64(at + MADE[i]) >= 0) forget(at + MADE[i]);   /* (below 0: never made) */
    call(c, BANK_LET_GO, bank, 0, 0, 0, 0);
    w64(bank, 0);
    w32(bank + 8, ~0u);
    u64 loading = r64(at + LOADING);
    Cpu was = *c;
    c->sp = (c->sp - 0x100) & ~15ull;
    u64 out = c->sp + 0x40;
    memset(G2W(out, 0x40), 0, 0x40);
    w32(out + 8, ~0u);
    c->x[22] = n;   /* (the hook reads which bank it is there) */
    rt_inline_hook(c, BANK_LOAD_CALL);
    call(c, BANK_LOAD, out, r64(r64(SOUND_BANKS)), files + 8, files + 0x8c, files + 0x110);
    w64(bank, r64(out));   /* (it was let go of above: nothing to give back) */
    w32(bank + 8, r32(out + 8));
    *c = was;
    w64(at + LOADING, loading);
    u64 now = count_of(at + SAID);
    if (!r64(bank) || r32(bank + 8) == ~0u) { SAY("the names could not be loaded again: he says none until the next start"); return; }
    if (now && !add_labels(c, at, r64(sound + 0x3b8))) { SAY("no room for the new names"); return; }
    SAY("%llu -> %llu names of new fighters, bank %u, %llu ms", (unsigned long long)said, (unsigned long long)now, n, GetTickCount64() - t0);
}
#endif
