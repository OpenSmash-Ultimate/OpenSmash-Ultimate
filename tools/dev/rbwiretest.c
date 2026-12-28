/* Rollback netplay's wire format pinned (runtime/hle_rb_net.c, hle_rb_net.h): every message's
 * sizes and field offsets, its exact little-endian bytes, and the round trips through them. The
 * encoders here are an independent spelling of the netcode's, so a change on one side that the
 * other has not seen fails here rather than desyncing two PCs. What pins for: the rollback build
 * must send the same bytes as the Windows build it plays with, whatever this PC's long is (the
 * Windows x86-64's 4 bytes, the Linux port's 8) - no long, pointer or enum field may reach the
 * wire, and no struct may be memcpy'd onto it with padding.
 * Built and run by tests/test_rb_net.py (clang-cl on Windows, clang elsewhere; no game):
 *   clang-cl /nologo /O2 tools\dev\rbwiretest.c runtime\hle_rb_net.c /Febuild\rbwiretest.exe
 *   clang -O2 tools/dev/rbwiretest.c runtime/hle_rb_net.c -o build/rbwiretest                  */
#include <stdio.h>
#include <string.h>
#include "../../runtime/hle_rb_net.h"

/* ---- the sizes the two builds must agree on, whatever their ABIs ---- */
_Static_assert(RBN_PLAYERS == 8, "RBN_PLAYERS");
_Static_assert(RBN_HEAD == 84, "RBN_HEAD: type/player/count/runs 4, first/frame/check_frame/check 16, ack 32, heard 32");
_Static_assert(RBN_PAD_BYTES == 20, "RBN_PAD_BYTES");
_Static_assert(RBN_RUN_BYTES == 21, "RBN_RUN_BYTES: the run count plus a pad");
_Static_assert(RBN_MAX_PADS == 64, "RBN_MAX_PADS");
_Static_assert(RBN_MSG_MAX == 1428, "RBN_MSG_MAX: RBN_HEAD + 64 runs (no two pads in a row alike)");
_Static_assert(RBN_HELLO_BYTES == 40, "RBN_HELLO_BYTES");
_Static_assert(RBN_CHOICE_BYTES == 144, "RBN_CHOICE_BYTES: 48 + the 0x60 tag");
_Static_assert(RBN_TAG_BYTES == 0x60, "RBN_TAG_BYTES");
_Static_assert(RBN_RULES_HEAD == 16 && RBN_RULES_CHUNK == 0x300 && RBN_RULES_MAX == 0x1000, "RULES sizes");
_Static_assert(RBN_READY_BYTES == 4 && RBN_MENU_BYTES == 4 && RBN_LEFT_BYTES == 8 && RBN_PRE_BYTES == 8 && RBN_GEN_HEAD == 8 && RBN_GEN_MAX == 32, "the small messages");
_Static_assert(RBN_VERSION == 17, "RBN_VERSION: a peer on another version is refused (hle_rb_core.c net_hello_heard)");
/* (the staging struct's layout: the wire is written field by field, so the struct's 4 bytes of tail
 * padding (8 + 6 x 2, then to an 8-byte size) never reach the wire - but a field moving would,
 * silently on some ABI, so every offset is pinned too) */
_Static_assert(sizeof(RbnPad) == RBN_PAD_BYTES + 4, "RbnPad: u64 + six i16s + 4 bytes of tail padding");
_Static_assert(offsetof(RbnPad, buttons) == 0 && offsetof(RbnPad, lx) == 8 && offsetof(RbnPad, ly) == 10 &&
              offsetof(RbnPad, rx) == 12 && offsetof(RbnPad, ry) == 14 && offsetof(RbnPad, lt) == 16 &&
              offsetof(RbnPad, rt) == 18, "RbnPad: buttons u64 then the six i16s at 8..18");

static int fails;   /* (every check adds its line to the log; failures make the test fail) */
#define CHECK(cond, ...) do { if (!(cond)) { fails++; printf("FAIL: "); printf(__VA_ARGS__); printf("\n"); } } while (0)

/* (a pad with values whose sign and width matter: -12345 in an i16 is 0xCFC7 little-endian) */
static RbnPad test_pad(int n) {
    RbnPad p;
    p.buttons = 0x0123456789abcdefull + (uint64_t)n;
    p.lx = (int16_t)(-12345 + n); p.ly = (int16_t)(300 - n); p.rx = (int16_t)(-1 + n * 2);
    p.ry = (int16_t)(1000 + n); p.lt = (int16_t)(32767 - n); p.rt = (int16_t)(-32768 + n);
    return p;
}
/* ---- PADS (type 1) --------------------------------------------------------------------------- */
static void test_pads(void) {
    uint8_t buf[RBN_MSG_MAX + 8];
    RbnMsg m, back;
    /* (64 pads, all alike: one run of 64) */
    RbnPad one = test_pad(0);
    m.type = RBN_MSG_PADS; m.player = 3; m.count = 64; m.behind = 0;
    m.first = 100; m.frame = 164; m.check_frame = 163; m.check = 0xdeadbeef;
    for (int p = 0; p < RBN_PLAYERS; p++) { m.ack[p] = (uint32_t)p * 7 + 1; m.heard[p] = (uint32_t)p * 11; }
    for (int i = 0; i < RBN_MAX_PADS; i++) m.pads[i] = one;
    size_t k = rbn_build(buf, sizeof buf, &m);
    CHECK(k == RBN_HEAD + RBN_RUN_BYTES, "one run of 64: %zu bytes, expected %d", k, RBN_HEAD + RBN_RUN_BYTES);
    CHECK(buf[0] == RBN_MSG_PADS && buf[1] == 3 && buf[2] == 64 && buf[3] == 1, "PADS head bytes 0-3");
    CHECK(buf[4] == 100 && buf[8] == 164 && buf[12] == 163, "PADS first/frame/check_frame at 4/8/12");
    CHECK(buf[16] == 0xef && buf[17] == 0xbe && buf[18] == 0xad && buf[19] == 0xde, "PADS check little-endian at 16");
    CHECK(buf[20] == 1 && buf[24] == 8, "PADS ack[] at 20");
    CHECK(buf[52] == 0 && buf[56] == 11, "PADS heard[] at 52");
    CHECK(buf[84] == 64 && buf[85] == (uint8_t)one.buttons && buf[86] == (uint8_t)(one.buttons >> 8), "run at 84: count, buttons low");
    CHECK(buf[93] == 0xc7 && buf[94] == 0xcf, "run's lx at 93-94: -12345 little-endian");
    CHECK(rbn_parse(buf, k, &back), "PADS parse");
    CHECK(back.type == m.type && back.player == m.player && back.count == m.count && back.behind == m.behind, "PADS head back");
    CHECK(back.first == m.first && back.frame == m.frame && back.check_frame == m.check_frame && back.check == m.check, "PADS fields back");
    for (int p = 0; p < RBN_PLAYERS; p++) CHECK(back.ack[p] == m.ack[p] && back.heard[p] == m.heard[p], "PADS ack/heard back");
    for (int i = 0; i < m.count; i++) CHECK(rbn_same(&back.pads[i], &m.pads[i]), "PADS pad %d back", i);

    /* (the longest message: 64 pads, none in a run with the next) */
    for (int i = 0; i < RBN_MAX_PADS; i++) m.pads[i] = test_pad(i + 1);
    m.count = RBN_MAX_PADS; m.behind = 1;
    k = rbn_build(buf, sizeof buf, &m);
    CHECK(k == RBN_MSG_MAX, "the longest PADS: %zu bytes, expected %d", k, RBN_MSG_MAX);
    CHECK(buf[3] == 0xc0, "the behind bit (0x80) with 64 runs: 0xc0, expected");
    CHECK(rbn_parse(buf, k, &back) && back.behind == 1 && back.count == RBN_MAX_PADS, "the behind bit reads back");
    for (int i = 0; i < RBN_MAX_PADS; i++) CHECK(rbn_same(&back.pads[i], &m.pads[i]), "the longest PADS pad %d back", i);

    /* (strictness: exact lengths, counts that add up, players in range) */
    one = test_pad(2);
    m.player = 0; m.count = 3; m.behind = 0; m.pads[0] = one; m.pads[1] = one; m.pads[2] = test_pad(3);
    k = rbn_build(buf, sizeof buf, &m);
    CHECK(k == RBN_HEAD + 2 * RBN_RUN_BYTES, "two runs (two alike pads and a different one): %zu bytes, expected %d", k, RBN_HEAD + 2 * RBN_RUN_BYTES);
    CHECK(!rbn_parse(buf, k - 1, &back), "a PADS one byte short is dropped");
    CHECK(!rbn_parse(buf, k + 1, &back), "a PADS with a trailing byte is dropped");
    buf[2] = 4;   /* (the count byte says four pads; the runs add up to three) */
    CHECK(!rbn_parse(buf, k, &back), "a PADS whose runs do not add up to the count is dropped");
    buf[2] = 3;
    buf[1] = RBN_PLAYERS;   /* (a player past the eighth) */
    CHECK(!rbn_parse(buf, k, &back), "a PADS of a player past the eighth is dropped");
    buf[1] = 0;
    buf[3] |= 0x80;   /* (the behind bit on the same three runs) */
    CHECK(rbn_parse(buf, k, &back) && back.behind == 1 && back.count == 3 && rbn_same(&back.pads[2], &m.pads[2]),
          "the behind bit never changes the run count");
}

/* ---- HELLO (type 2) --------------------------------------------------------------------------- */
static void test_hello(void) {
    uint8_t buf[RBN_HELLO_BYTES + 8];
    RbnHello h, back;
    memset(buf, 0, sizeof buf);
    h.player = 2; h.version = RBN_VERSION; h.agreed = 1; h.input_delay = 4; h.players = 3; h.assign = 4; h.delay_how = 2;
    h.seed = 0x123456789abcdefull; h.t = 1000000000000ull; h.echo = 999000000000ull; h.hold = 4000; h.cost = 0; h.runs = 0; h.high_fps = 0; h.want_delay = 0;
    size_t k = rbn_hello_build(buf, sizeof buf, &h);
    CHECK(k == RBN_HELLO_BYTES, "HELLO: %zu bytes, expected %d", k, RBN_HELLO_BYTES);
    CHECK(buf[0] == RBN_MSG_HELLO && buf[1] == 2 && buf[2] == RBN_VERSION, "HELLO type/player/version at 0-2");
    CHECK(buf[3] == 1 && buf[4] == 4 && buf[5] == 3 && buf[6] == 4 && buf[7] == 2, "HELLO agreed/delay/players/assign/how at 3-7");
    CHECK(buf[8] == 0xef && buf[15] == 0x01 && buf[16] == 0 && buf[17] == 0x10 && buf[32] == 0xa0 && buf[33] == 0x0f && buf[34] == 0 && buf[35] == 0, "HELLO seed at 8, t at 16, hold at 32");
    memset(&back, 0, sizeof back);
    CHECK(rbn_hello_parse(buf, k, &back) && back.player == 2 && back.version == RBN_VERSION && back.agreed == 1 && back.input_delay == 4 &&
          back.players == 3 && back.assign == 4 && back.delay_how == 2 && back.seed == h.seed && back.t == h.t && back.echo == h.echo && back.hold == h.hold,
          "HELLO every field back");
    CHECK(buf[36] == 0 && buf[37] == 0 && buf[38] == 0 && buf[39] == 0 && back.cost == 0, "HELLO bytes 36-39 zero with no Auto v5 cost (as 0.5.x)");
    h.cost = 3; k = rbn_hello_build(buf, sizeof buf, &h);   /* (0.6.0 Auto v5: the cost + 1 at byte 36; nothing else moves) */
    CHECK(k == RBN_HELLO_BYTES && buf[36] == 3 && buf[37] == 0 && buf[4] == 4 && buf[35] == 0, "HELLO Auto v5 cost at byte 36");
    CHECK(rbn_hello_parse(buf, k, &back) && back.cost == 3 && back.input_delay == 4, "HELLO Auto v5 cost back");
    buf[36] = 9; CHECK(rbn_hello_parse(buf, k, &back) && back.cost == 0, "HELLO a cost byte out of 1..3 reads as not said");
    h.cost = 0;
    CHECK(back.runs == 0, "HELLO what the game runs on: not said by an older game");
    h.high_fps = 1; h.want_delay = 9; k = rbn_hello_build(buf, sizeof buf, &h);   /* (byte 37: High frame rate online, a set delay + 1; nothing else moves) */
    CHECK(k == RBN_HELLO_BYTES && buf[37] == 0x13 && buf[36] == 0 && buf[38] == 0 && buf[39] == 0, "HELLO high fps and the wanted delay at byte 37");
    CHECK(rbn_hello_parse(buf, k, &back) && back.high_fps == 1 && back.want_delay == 9 && back.runs == 0, "HELLO high fps and the wanted delay back");
    h.high_fps = 0; h.want_delay = 0;
    h.runs = 0xd4e5; k = rbn_hello_build(buf, sizeof buf, &h);   /* (0.6.4: bytes 38-39, for the log alone; nothing else moves) */
    CHECK(k == RBN_HELLO_BYTES && buf[36] == 0 && buf[37] == 0 && buf[38] == 0xe5 && buf[39] == 0xd4 && buf[4] == 4 && buf[35] == 0, "HELLO what the game runs on at bytes 38-39");
    CHECK(rbn_hello_parse(buf, k, &back) && back.runs == 0xd4e5 && back.cost == 0 && back.input_delay == 4, "HELLO what the game runs on back");
    h.runs = 0;

    /* (a joiner with no number: player -1 goes out as 0xFF) */
    h.player = -1; h.seed = 7; h.t = h.echo = h.hold = 0; h.agreed = 0;
    k = rbn_hello_build(buf, sizeof buf, &h);
    CHECK(k == RBN_HELLO_BYTES && buf[1] == 0xFF, "a joiner's player byte is 0xFF");

    /* (an older game's 16-byte hello: read far enough to say which version it speaks; a 15-byte
     * one or a 41-byte one is dropped) */
    uint8_t v1[16] = {RBN_MSG_HELLO, 3, 13, 1, 0, 0, 0, 0, 0xde, 0xad, 0xbe, 0xef, 0, 0, 0, 0};
    RbnHello old;
    CHECK(rbn_hello_parse(v1, 16, &old) && old.version == 13 && old.player == 3 && old.seed == 0xefbeaddeull, "a version 1 hello reads its version and seed");
    CHECK(!rbn_hello_parse(v1, 15, &old), "a 15-byte hello is dropped");
    CHECK(!rbn_hello_parse(v1, 17, &old), "a 17-byte hello is dropped");
}

/* ---- CHOICE (type 3) --------------------------------------------------------------------------- */
static void test_choice(void) {
    uint8_t buf[RBN_CHOICE_BYTES + 8];
    RbnChoice c, back;
    memset(buf, 0, sizeof buf);
    c.player = 1; c.colour = 5; c.has_stage = 1; c.ask = 0; c.has_tag = 1; c.gc = 1; c.hazards = 2;
    c.chara = 0xfeedfacecafe1234ull;
    for (int i = 0; i < 0x20; i++) c.stage[i] = (uint8_t)(0x10 + i);
    for (int i = 0; i < RBN_TAG_BYTES; i++) c.tag[i] = (uint8_t)(0xa0 + (i & 0x1f));
    size_t k = rbn_choice_build(buf, sizeof buf, &c);
    CHECK(k == RBN_CHOICE_BYTES, "CHOICE: %zu bytes, expected %d", k, RBN_CHOICE_BYTES);
    CHECK(buf[0] == RBN_MSG_CHOICE && buf[1] == 1 && buf[2] == 5, "CHOICE type/player/colour at 0-2");
    CHECK(buf[3] == 0x0d, "CHOICE flags: stage, tag and the GameCube controller (0x0d), ask off");
    CHECK(buf[4] == 2 && buf[5] == 0 && buf[6] == 0 && buf[7] == 0, "CHOICE hazards at 4, 5-7 zero");
    CHECK(buf[8] == 0x34 && buf[15] == 0xfe && buf[16] == 0x10 && buf[47] == 0x2f && buf[48] == 0xa0 && buf[143] == 0xbf, "CHOICE chara at 8, stage at 16, tag at 48");
    memset(&back, 0, sizeof back);
    CHECK(rbn_choice_parse(buf, k, &back) && back.player == c.player && back.colour == c.colour && back.has_stage == 1 && back.ask == 0 &&
          back.has_tag == 1 && back.gc == 1 && back.hazards == 2 && back.chara == c.chara &&
          !memcmp(back.stage, c.stage, sizeof c.stage) && !memcmp(back.tag, c.tag, sizeof c.tag), "CHOICE every field back");
    CHECK(!rbn_choice_parse(buf, k - 1, &back), "a CHOICE one byte short is dropped");
    CHECK(!rbn_choice_parse(buf, k + 1, &back), "a CHOICE with a trailing byte is dropped");
}

/* ---- RULES (type 4), READY (5), MENU (6), LEFT (7), PRE (8) ------------------------------------ */
static void test_rest(void) {
    uint8_t buf[RBN_RULES_HEAD + RBN_RULES_CHUNK + 8];
    RbnRules r, back;
    memset(buf, 0, sizeof buf);
    r.player = 0; r.ask = 0; r.id = 0x12345678; r.total = RBN_RULES_CHUNK; r.off = 0; r.len = RBN_RULES_CHUNK;
    for (int i = 0; i < r.len; i++) r.data[i] = (uint8_t)(i * 7 + 3);
    size_t k = rbn_rules_build(buf, sizeof buf, &r);
    CHECK(k == RBN_RULES_HEAD + RBN_RULES_CHUNK, "a full RULES chunk: %zu bytes", k);
    CHECK(buf[0] == RBN_MSG_RULES && buf[1] == 0 && buf[2] == 0 && buf[3] == 0, "RULES type/player/ask at 0-3");
    CHECK(buf[4] == 0x78 && buf[5] == 0x56 && buf[6] == 0x34 && buf[7] == 0x12, "RULES id little-endian at 4");
    CHECK(buf[8] == 0 && buf[9] == 3 && buf[10] == 0 && buf[11] == 0 && buf[12] == 0 && buf[13] == 3, "RULES total/off/len at 8/10/12");
    CHECK(buf[14] == 0 && buf[15] == 0 && buf[16] == 3, "RULES data at 16");
    memset(&back, 0, sizeof back);
    CHECK(rbn_rules_parse(buf, k, &back) && back.id == r.id && back.total == r.total && back.off == r.off && back.len == r.len &&
          !memcmp(back.data, r.data, (size_t)r.len), "RULES back");
    r.off = RBN_RULES_CHUNK; r.len = 1;   /* (past the end of the blob) */
    CHECK(rbn_rules_build(buf, sizeof buf, &r) == 0, "a RULES chunk past its blob's end is refused");
    CHECK(!rbn_rules_parse(buf, k - 1, &back), "a RULES one byte short is dropped");

    RbnReady rd = {2, 1}, rb;
    k = rbn_ready_build(buf, sizeof buf, &rd);
    CHECK(k == RBN_READY_BYTES && buf[0] == RBN_MSG_READY && buf[1] == 2 && buf[2] == 1 && buf[3] == 0, "READY's four bytes");
    CHECK(rbn_ready_parse(buf, k, &rb) && rb.player == 2 && rb.all == 1, "READY back");

    RbnMenu mn = {3, 3, 1}, mb;
    k = rbn_menu_build(buf, sizeof buf, &mn);
    CHECK(k == RBN_MENU_BYTES && buf[0] == RBN_MSG_MENU && buf[1] == 3 && buf[2] == 3 && buf[3] == 1, "MENU's four bytes");
    CHECK(rbn_menu_parse(buf, k, &mb) && mb.player == 3 && mb.buttons == 3 && mb.done == 1, "MENU back");

    RbnLeft lf = {4, 0x1234abcd}, lb;
    k = rbn_left_build(buf, sizeof buf, &lf);
    CHECK(k == RBN_LEFT_BYTES && buf[0] == RBN_MSG_LEFT && buf[1] == 4 && buf[2] == 0 && buf[3] == 0, "LEFT's eight bytes");
    CHECK(rbn_left_parse(buf, k, &lb) && lb.player == 4 && lb.frame == 0x1234abcd, "LEFT back");

    RbnPre pr = {5, 0x89abcdef}, pb;
    k = rbn_pre_build(buf, sizeof buf, &pr);
    CHECK(k == RBN_PRE_BYTES && buf[0] == RBN_MSG_PRE && buf[1] == 5 && buf[2] == 0 && buf[3] == 0 && buf[4] == 0xef && buf[7] == 0x89, "PRE's eight bytes");
    CHECK(rbn_pre_parse(buf, k, &pb) && pb.player == 5 && pb.frames == 0x89abcdefu, "PRE back");

    /* GEN (0.6.4): the global generator's states, for the log alone. An older game knows no type 10 and drops it (test_unknown) */
    RbnGen gn = {6, 3, 0x01020304, {0x11223344, 0, 0xffeeddcc}}, gb;
    k = rbn_gen_build(buf, sizeof buf, &gn);
    CHECK(k == RBN_GEN_HEAD + 12 && buf[0] == RBN_MSG_GEN && RBN_MSG_GEN == 10 && buf[1] == 6 && buf[2] == 3 && buf[3] == 0 && buf[4] == 4 && buf[7] == 1 &&
          buf[8] == 0x44 && buf[11] == 0x11 && buf[12] == 0 && buf[16] == 0xcc && buf[19] == 0xff, "GEN's bytes");
    CHECK(rbn_gen_parse(buf, k, &gb) && gb.player == 6 && gb.count == 3 && gb.first == 0x01020304 && gb.h[0] == 0x11223344 && !gb.h[1] && gb.h[2] == 0xffeeddcc, "GEN back");
    CHECK(!rbn_gen_parse(buf, k - 1, &gb) && !rbn_gen_parse(buf, k + 1, &gb), "a GEN of another length is dropped");
    gn.which = 1;
    CHECK(rbn_gen_build(buf, sizeof buf, &gn) == k && buf[3] == 1 && rbn_gen_parse(buf, k, &gb) && gb.which == 1 && gb.h[2] == 0xffeeddcc, "GEN of script generator 1 and back");
    buf[3] = RBN_GENS;
    CHECK(!rbn_gen_parse(buf, k, &gb), "a GEN of no known generator is dropped");
    gn.which = RBN_GENS;
    CHECK(!rbn_gen_build(buf, sizeof buf, &gn), "no GEN of no known generator is built");
    gn.which = 0; rbn_gen_build(buf, sizeof buf, &gn);
    CHECK(rbn_gen_parse(buf, k, &gb) && gb.which == 0, "GEN of the global generator again");
    buf[2] = RBN_GEN_MAX + 1;
    CHECK(!rbn_gen_parse(buf, RBN_GEN_HEAD + 4 * (RBN_GEN_MAX + 1), &gb), "a GEN with too many frames is dropped");
    buf[2] = 3; buf[1] = RBN_PLAYERS;
    CHECK(!rbn_gen_parse(buf, k, &gb), "a GEN of no player is dropped");
    gn.count = RBN_GEN_MAX + 1;
    CHECK(!rbn_gen_build(buf, sizeof buf, &gn), "no GEN with too many frames is built");
    /* (the generator's step: the game's xorshift128, its first draws from 1, 2, 3, 4) */
    uint32_t g0[4] = {1, 2, 3, 4}, g1[4] = {2, 3, 4, 0x80d}, g2[4] = {3, 4, 0x80d, 0x181f};
    CHECK(rbn_gen_draws(g0, g0, 9) == 0 && rbn_gen_draws(g0, g1, 9) == 1 && rbn_gen_draws(g0, g2, 9) == 2 && rbn_gen_draws(g0, g2, 1) == -1 && rbn_gen_draws(g1, g0, 9) == -1,
          "the draws between two states are counted");
}

/* ---- what an unknown or malformed message does: dropped, not misread -------------------------- */
static void test_unknown(void) {
    uint8_t buf[RBN_HEAD + RBN_RUN_BYTES];
    RbnMsg m; RbnHello h; RbnChoice c; RbnRules r; RbnReady rd; RbnMenu mn; RbnLeft lf; RbnPre pr; RbnGen gn;
    memset(buf, 0, sizeof buf);
    buf[0] = 9; buf[1] = 1;   /* (the relay's HERE: not a rollback message) */
    CHECK(!rbn_parse(buf, 6, &m) && !rbn_hello_parse(buf, 6, &h) && !rbn_choice_parse(buf, 6, &c) && !rbn_rules_parse(buf, 6, &r) &&
          !rbn_ready_parse(buf, 6, &rd) && !rbn_menu_parse(buf, 6, &mn) && !rbn_left_parse(buf, 6, &lf) && !rbn_pre_parse(buf, 6, &pr) && !rbn_gen_parse(buf, 6, &gn),
          "an unknown type is dropped by every parser");
    buf[0] = RBN_MSG_GEN;   /* (what an older game does with it: none of the parsers it has takes it, at any length) */
    int took = 0;
    for (size_t n = 1; n <= sizeof buf; n++) took |= rbn_parse(buf, n, &m) || rbn_hello_parse(buf, n, &h) || rbn_choice_parse(buf, n, &c) || rbn_rules_parse(buf, n, &r) ||
        rbn_ready_parse(buf, n, &rd) || rbn_menu_parse(buf, n, &mn) || rbn_left_parse(buf, n, &lf) || rbn_pre_parse(buf, n, &pr);
    CHECK(!took, "an older game drops GEN");
    buf[0] = 0;
    CHECK(!rbn_parse(buf, sizeof buf, &m), "type 0 is dropped");
    /* (a valid HELLO with the version of an older build: parsed, and refused further on by the
     * game's own check (hle_rb_core.c): what this pins is only that the version is read) */
    memset(buf, 0, RBN_HELLO_BYTES);
    buf[0] = RBN_MSG_HELLO; buf[1] = 1; buf[2] = 13;
    CHECK(rbn_hello_parse(buf, RBN_HELLO_BYTES, &h) && h.version == 13, "an older version is read, for the game to refuse");
    /* (a PADS of player 0xFF: not a joiner here - only HELLO carries 0xFF) */
    memset(buf, 0, RBN_HEAD);
    buf[0] = RBN_MSG_PADS; buf[1] = 0xFF; buf[2] = 1; buf[3] = 1;
    CHECK(!rbn_parse(buf, RBN_HEAD + RBN_RUN_BYTES, &m), "a PADS of player 0xFF is dropped");
}

int main(void) {
    test_pads();
    test_hello();
    test_choice();
    test_rest();
    test_unknown();
    printf("%s\n", fails ? "wire test: FAIL" : "wire test: PASS");
    return fails != 0;
}
