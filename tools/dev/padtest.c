/* Offline checks of the controller layer (runtime/hle_pad.c) without a pad, SDL or the game:
 * configuration, button mapping, GameCube controllers, sticks, player slots and rumble pacing.
 *
 *   python -c "import sys; sys.path.insert(0,'tools'); import cc, subprocess; subprocess.run([cc.CLANG, '/nologo', '/O1', *cc.CFLAGS, 'tools/dev/padtest.c', '/Febuild/padtest.exe'], check=True)"
 *   build\padtest.exe
 *
 * Exit code 0 when every check passes. */
#include <stdarg.h>
#include "../../runtime/hle_pad.c"
#include "../../runtime/hle_padusb.c"

/* (what hle_pad.c reaches outside itself; the file is not read here, and nothing is converted) */
const char *config_path(enum ConfigFile file) { (void)file; return "controllers.ini"; }
int settings_ini_set(const char *path, const char *section, const char *key, const char *value) { (void)path; (void)section; (void)key; (void)value; return 0; }
/* (hle_padble.c's, not built here: no Switch 2 controller over Bluetooth in a test) */
int padble_start(int trace) { (void)trace; return 0; }
int padbt_start(int trace) { (void)trace; return 0; }   /* (hle_padbt.c's, not built here) */
void padble_poll(PadBleState out[PADBLE_PORTS]) { memset(out, 0, sizeof(PadBleState) * PADBLE_PORTS); }
void padble_player(int port, int slot) { (void)port; (void)slot; }
void padble_vibrate(int port, const float motors[2][4]) { (void)port; (void)motors; }

static int failures, checks;
#define CHECK(cond, ...) do { checks++; if (!(cond)) { failures++; printf("FAIL %s:%d: ", __FILE__, __LINE__); printf(__VA_ARGS__); printf("\n"); } } while (0)

static void load_text(const char *text) {
    memset(&cfg, 0, sizeof cfg);
    cfg.keyboard_slot = 0; cfg.background = 1; cfg.rumble = 1;
    cfg.def.layout = cfg.def.style = cfg.def.deadzone = cfg.def.rumble = cfg.def.trigger = cfg.def.invert = cfg.def.dpad_moves = cfg.def.stick_taunts = -1;
    cfg.def.outer = cfg.def.deadzone_r = cfg.def.outer_r = -1;   /* (unset, as config_defaults; the right stick's own: as the left's) */
    kb_defaults();
    char path[MAX_PATH], dir[MAX_PATH];
    GetTempPathA(sizeof dir, dir);
    GetTempFileNameA(dir, "pad", 0, path);
    FILE *f = fopen(path, "w");
    fputs(text, f);
    fclose(f);
    f = fopen(path, "r");
    config_parse(f);
    fclose(f);
    DeleteFileA(path);
}

static Dev make_dev(const char *guid, const char *serial, const char *path, const char *name, const char *type) {
    Dev d = {0};
    d.used = 1; d.xinput = -1; d.slot = -1;
    snprintf(d.guid, sizeof d.guid, "%s", guid);
    snprintf(d.serial, sizeof d.serial, "%s", serial);
    snprintf(d.path, sizeof d.path, "%s", path);
    snprintf(d.name, sizeof d.name, "%s", name);
    snprintf(d.type, sizeof d.type, "%s", type);
    return d;
}

static PadState state(Dev *d, u32 raw_buttons, i32 lt, i32 rt) {
    Raw raw = {raw_buttons, {0, 0, 0, 0, lt, rt}};
    PadState o;
    dev_state(d, &raw, &o);
    return o;
}

static u64 press(Dev *d, u32 raw_buttons, i32 lt, i32 rt) {
    Raw raw = {raw_buttons, {0, 0, 0, 0, lt, rt}};
    PadState o;
    dev_state(d, &raw, &o);
    return o.buttons;
}

/* Connect a device into devs[i] the way sdl_open does. */
static int plug(int i, Dev d) {
    devs[i] = d;
    devs[i].slot = dev_assign(&devs[i]);
    if (devs[i].slot >= 0) dev_remember(&devs[i]);
    return devs[i].slot;
}

static void test_config(void) {
    load_text("[general]\nkeyboard_player = 3\nbackground = 0\n[players]\n2 = DualSense Wireless Controller ; mine\n9 = x\n"
              "[device default]\nlayout = labels\ndeadzone = 80\nrumble = 40\ntrigger_threshold = 50\ninvert = rightx, lefty\nZR = rightshoulder, misc1\n"
              "[device ps5]\nrumble = 70\nA = south\n[device 0300abcd]\nlayout = positional\n");
    CHECK(cfg.keyboard_slot == 2, "keyboard slot %d", cfg.keyboard_slot);
    CHECK(cfg.background == 0, "background");
    CHECK(!strcmp(cfg.pin[1], "DualSense Wireless Controller"), "pin '%s' (comment after a value)", cfg.pin[1]);
    CHECK(cfg.def.layout == 1 && cfg.def.deadzone == 50 && cfg.def.rumble == 40 && cfg.def.trigger == 50, "defaults (deadzone clamped)");
    CHECK(cfg.def.invert == (4 | 2), "invert mask from a list");
    CHECK(cfg.def.has_map[N_ZR] && cfg.def.nmap[N_ZR] == 2, "ZR remap with two controls");
    CHECK(cfg.ndev == 2 && !strcmp(cfg.dev[0].match, "ps5") && cfg.dev[0].rumble == 70 && cfg.dev[0].has_map[N_A], "[device ps5]");
    load_text("keyboard_player = 0\n[general]\nkeyboard_player = 0\n");
    CHECK(cfg.keyboard_slot == -1, "no keyboard");
}

static void test_mapping(void) {
    load_text("");
    Dev d = make_dev("g", "", "", "Xbox", "xboxone");
    int xbox_labels[4] = {N_A, N_B, N_X, N_Y};
    dev_configure(&d, xbox_labels);
    CHECK(press(&d, 1u << RB_SOUTH, 0, 0) == 1ull << N_B, "positional: bottom face button is B");
    CHECK(press(&d, 1u << RB_EAST, 0, 0) == 1ull << N_A, "positional: right is A");
    CHECK(press(&d, 1u << RB_NORTH, 0, 0) == 1ull << N_X, "positional: top is X");
    CHECK(press(&d, 1u << RB_WEST, 0, 0) == 1ull << N_Y, "positional: left is Y");
    CHECK(press(&d, 1u << RB_START | 1u << RB_BACK, 0, 0) == (1ull << N_PLUS | 1ull << N_MINUS), "start/back");
    CHECK(press(&d, 1u << RB_DPAD_UP | 1u << RB_DPAD_LEFT, 0, 0) == (1ull << N_UP | 1ull << N_LEFT), "d-pad");
    CHECK(press(&d, 0, 8000, 0) == 0 && press(&d, 0, 8200, 32767) == (1ull << N_ZL | 1ull << N_ZR), "triggers at 25%%");
    CHECK(press(&d, 1u << RB_GUIDE | 1u << RB_MISC1, 0, 0) == 0, "guide and misc1 unmapped");

    load_text("[device default]\nlayout = labels\n");
    dev_configure(&d, xbox_labels);
    CHECK(press(&d, 1u << RB_SOUTH, 0, 0) == 1ull << N_A, "labels: Xbox A is A");
    CHECK(press(&d, 1u << RB_NORTH, 0, 0) == 1ull << N_Y, "labels: Xbox Y is Y");
    int ps_labels[4] = {-1, -1, -1, -1};
    dev_configure(&d, ps_labels);
    CHECK(press(&d, 1u << RB_SOUTH, 0, 0) == 1ull << N_B, "labels on a PlayStation pad stay positional");
    int nintendo_labels[4] = {N_B, N_A, N_Y, N_X};
    dev_configure(&d, nintendo_labels);
    CHECK(press(&d, 1u << RB_SOUTH, 0, 0) == 1ull << N_B, "labels on a Nintendo pad = positional");

    load_text("[device default]\nZR = rightshoulder\n[device xboxone]\nA = south\nB = none\ntrigger_threshold = 90\n");
    dev_configure(&d, xbox_labels);
    CHECK(press(&d, 1u << RB_RIGHT_SHOULDER, 0, 0) == (1ull << N_R | 1ull << N_ZR), "ZR = rightshoulder (R keeps it too)");
    CHECK(press(&d, 1u << RB_SOUTH, 0, 0) == 1ull << N_A, "per-type remap A = south");
    CHECK(press(&d, 0, 0, 32767) == 0, "ZR remapped away from the trigger");
    CHECK(press(&d, 0, 26000, 0) == 0 && press(&d, 0, 30000, 0) == 1ull << N_ZL, "type's trigger threshold 90%%");
    Dev other = make_dev("g2", "", "", "Other", "ps4");
    dev_configure(&other, ps_labels);
    CHECK(press(&other, 1u << RB_SOUTH, 0, 0) == 1ull << N_B, "another type keeps positional");
}

static void test_gamecube(void) {
    load_text("[device default]\nstyle = pro\n[device gamecube]\nstyle = gamecube\n[device x]\nstyle = sideways\n");
    CHECK(cfg.def.style == 1 && cfg.dev[0].style == 2 && cfg.dev[1].style == -1, "style values");

    load_text("");
    int sdl_labels[4] = {N_A, N_X, N_B, N_Y};   /* SDL3's labels on a GameCube pad: A bottom, X right, B left, Y top */
    Dev gc = make_dev("g", "", "", "Nintendo GameCube Controller", "gamecube");
    dev_configure(&gc, sdl_labels);
    CHECK(gc.gc, "a GameCube pad plays as one");
    CHECK(press(&gc, 1u << RB_SOUTH, 0, 0) == 1ull << N_A, "GameCube A");
    CHECK(press(&gc, 1u << RB_EAST, 0, 0) == 1ull << N_X, "GameCube X (right of A)");
    CHECK(press(&gc, 1u << RB_WEST, 0, 0) == 1ull << N_B, "GameCube B (left of A)");
    CHECK(press(&gc, 1u << RB_NORTH, 0, 0) == 1ull << N_Y, "GameCube Y");
    CHECK(press(&gc, 1u << RB_RIGHT_SHOULDER, 0, 0) == 1ull << N_ZR, "Z is ZR");
    CHECK(press(&gc, 1u << RB_START, 0, 0) == 1ull << N_PLUS, "Start is +");
    PadState o = state(&gc, 0, 12000, 32767);
    CHECK(o.gc && o.lt == 12000 && o.rt == 32767 && o.buttons == 0, "analog L/R, no L/R/ZL/ZR bits: %d %d %llx", o.lt, o.rt,
          (unsigned long long)o.buttons);
    o = state(&gc, 1u << RB_MISC3, 3000, 0);
    CHECK(o.lt == 32767 && o.rt == 0, "the click at the bottom of L pulls it fully: %d", o.lt);
    o = state(&gc, 1u << RB_MISC4, 0, 0);
    CHECK(o.rt == 32767, "and of R");
    dev_configure(&gc, NULL);
    CHECK(press(&gc, 1u << RB_EAST, 0, 0) == 1ull << N_X && press(&gc, 1u << RB_SOUTH, 0, 0) == 1ull << N_A, "letters without SDL's labels");

    Dev pcmode = make_dev("m", "", "", "Mayflash GameCube Controller Adapter", "standard");
    dev_configure(&pcmode, NULL);
    CHECK(pcmode.gc && press(&pcmode, 1u << RB_SOUTH, 0, 0) == 1ull << N_A, "a GameCube pad by name");

    Dev xbox = make_dev("x", "", "", "Xbox Controller", "xboxone");
    int xbox_labels[4] = {N_A, N_B, N_X, N_Y};
    dev_configure(&xbox, xbox_labels);
    CHECK(!xbox.gc && !state(&xbox, 0, 0, 0).gc, "an Xbox pad is a Pro Controller");

    load_text("[device xboxone]\nstyle = gamecube\n[device gamecube]\nstyle = pro\n");
    dev_configure(&xbox, xbox_labels);
    CHECK(xbox.gc, "style = gamecube");
    CHECK(press(&xbox, 1u << RB_SOUTH, 0, 0) == 1ull << N_B, "keeps its layout: bottom is B");
    CHECK(press(&xbox, 1u << RB_RIGHT_SHOULDER, 0, 0) == 1ull << N_ZR && press(&xbox, 1u << RB_LEFT_SHOULDER, 0, 0) == 1ull << N_ZR,
          "both bumpers are Z");
    o = state(&xbox, 0, 20000, 0);
    CHECK(o.lt == 20000 && o.buttons == 0, "its triggers are analog L and R");
    dev_configure(&gc, sdl_labels);
    CHECK(!gc.gc, "style = pro on a GameCube pad");
    CHECK(press(&gc, 1u << RB_EAST, 0, 0) == 1ull << N_X, "still by its letters");
    CHECK(press(&gc, 1u << RB_RIGHT_SHOULDER, 0, 0) == 1ull << N_R && press(&gc, 0, 0, 32767) == 1ull << N_ZR, "Z is R, triggers ZL/ZR");

    load_text("[device gamecube]\nL = leftshoulder\nZR = south\n");
    dev_configure(&gc, sdl_labels);
    o = state(&gc, 1u << RB_LEFT_SHOULDER | 1u << RB_SOUTH, 30000, 0);
    CHECK(o.lt == 32767 && o.buttons == (1ull << N_A | 1ull << N_ZR), "remaps: L on a button, ZR = south: %d %llx", o.lt,
          (unsigned long long)o.buttons);
    CHECK(state(&gc, 0, 30000, 0).lt == 0, "L remapped away from the trigger");

    load_text("[device default]\ninvert = rightx, righty\n");
    Dev inv = make_dev("i", "", "", "Pad", "ps5");
    dev_configure(&inv, NULL);
    Raw r = {0, {10000, -20000, 20000, -10000, 0, 0}};
    dev_state(&inv, &r, &o);
    CHECK(o.lx == 10000 && o.ly == 20000 && o.rx == -20000 && o.ry == -10000, "invert rightx/righty: %d %d %d %d", o.lx, o.ly,
          o.rx, o.ry);
    load_text("[device default]\ninvert = none\n");
    dev_configure(&inv, NULL);
    dev_state(&inv, &r, &o);
    CHECK(o.rx == 20000 && o.ry == 10000, "invert = none leaves the sticks alone");
}

static void test_sticks(void) {
    i32 x, y;
    stick(0, 100, 0, -32768, &x, &y);
    CHECK(x == 0 && y == 32767, "up is +y, clamped: %d %d", x, y);
    stick(0, 100, 0, 32767, &x, &y);
    CHECK(y == -32767, "down: %d", y);
    stick(0, 100, 32767, -32768, &x, &y);
    CHECK(x > 23000 && x < 23300 && y > 23000 && y < 23300 && (double)x * x + (double)y * y <= 32767.0 * 32767.0 + 70000,
          "corner inside the circle: %d %d", x, y);
    stick(0, 100, 1000, 0, &x, &y);
    CHECK(x == 1000 && y == 0, "no deadzone passes small values: %d", x);
    stick(10, 100, 3000, 0, &x, &y);
    CHECK(x == 0, "inside a 10%% deadzone: %d", x);
    stick(10, 100, 32767, 0, &x, &y);
    CHECK(x == 32767, "full travel with a deadzone: %d", x);
    stick(10, 100, 6554, 0, &x, &y);
    CHECK(x > 3600 && x < 3700, "rescaled past the deadzone: %d", x);
    stick(0, 90, 29490, 0, &x, &y);
    CHECK(x == 32767, "a 90%% outer zone: 90%% of the travel is full: %d", x);
    stick(0, 90, 14745, 0, &x, &y);
    CHECK(x > 16300 && x < 16500, "and half of it a bit more than half: %d", x);
    stick(10, 90, 3000, 0, &x, &y);
    CHECK(x == 0, "the deadzone still holds with an outer zone: %d", x);
    XPad xp = {0x1000 | 0x0008, 255, 0, -32768, -32768, 0, 32767};
    Raw raw;
    xinput_raw(&xp, &raw);
    CHECK(raw.buttons == (1u << RB_SOUTH | 1u << RB_DPAD_RIGHT) && raw.axis[RA_LEFTY] == 32767 && raw.axis[RA_RIGHTY] == -32767 &&
          raw.axis[RA_LEFT_TRIGGER] == 32767, "XInput report in SDL terms");
}

static void test_slots(void) {
    load_text("[players]\n4 = ps5\n");
    memset(devs, 0, sizeof devs);
    nknown = 0;
    CHECK(plug(0, make_dev("xbox", "", "\\\\?\\HID#1", "Xbox Controller", "xboxone")) == 0, "first pad: player 1");
    CHECK(plug(1, make_dev("xbox", "", "\\\\?\\HID#2", "Xbox Controller", "xboxone")) == 1, "second: player 2");
    CHECK(plug(2, make_dev("ds", "AA:BB", "\\\\?\\HID#3", "DualSense", "ps5")) == 3, "pinned type: player 4");
    CHECK(plug(3, make_dev("other", "", "\\\\?\\HID#4", "Pad", "ps4")) == 2, "next free skips the pinned player");
    devs[0].used = 0; devs[1].used = 0; devs[2].used = 0;   /* three unplugged */
    CHECK(plug(1, make_dev("xbox", "", "\\\\?\\HID#2", "Xbox Controller", "xboxone")) == 1, "same path: player 2 again");
    CHECK(plug(0, make_dev("xbox", "", "\\\\?\\HID#9", "Xbox Controller", "xboxone")) == 0, "same GUID, new path: the free one it had");
    CHECK(plug(2, make_dev("ds", "AA:BB", "\\\\?\\HID#7", "DualSense", "ps5")) == 3, "the pinned pad comes back to its player");
    CHECK(plug(4, make_dev("ds4", "S1", "\\\\?\\HID#10", "DS4", "ps4")) == 4, "player 5");
    CHECK(plug(5, make_dev("ds4", "S2", "\\\\?\\HID#11", "DS4", "ps4")) == 5, "player 6");
    devs[4].used = 0; devs[5].used = 0;
    CHECK(plug(5, make_dev("ds4", "S2", "\\\\?\\HID#12", "DS4", "ps4")) == 5, "same serial, new path: its own player, not the first free");
    CHECK(plug(4, make_dev("ds4", "S1", "\\\\?\\HID#13", "DS4", "ps4")) == 4, "and the other one");
    for (int i = 6; i < 9; i++) {
        char g[8]; snprintf(g, sizeof g, "n%d", i);
        plug(i, make_dev(g, "", "", "Pad", "ps4"));
    }
    CHECK(devs[6].slot == 6 && devs[7].slot == 7 && devs[8].slot == -1, "eight players, then none: %d %d %d", devs[6].slot, devs[7].slot, devs[8].slot);
}

static void test_unit_pins(void) {
    /* two pads that report one GUID (two PowerA GameCube controllers): each is claimed by its own unit */
    char tag[12], pin[64];
    Dev a = make_dev("pa", "", "\\\\?\\HID#A", "PowerA GC", "gamecube"), b = make_dev("pa", "", "\\\\?\\HID#B", "PowerA GC", "gamecube");
    dev_path_tag(b.path, tag);
    CHECK(strlen(tag) == 8, "a path tag is 8 hex digits: %s", tag);
    dev_path_tag(a.path, pin);
    CHECK(strcmp(tag, pin), "two paths, two tags");
    snprintf(pin, sizeof pin, "path:%s", tag);
    CHECK(dev_matches(&b, pin) && !dev_matches(&a, pin), "path:<tag> names one pad of two");
    CHECK(!dev_matches(&b, "path:00000000") && !dev_matches(&b, "serial:x"), "other tokens do not match (no serial)");
    Dev s1 = make_dev("pa", "SN1", "", "PowerA GC", "gamecube"), s2 = make_dev("pa", "SN2", "", "PowerA GC", "gamecube");
    CHECK(dev_matches(&s1, "serial:sn1") && !dev_matches(&s2, "serial:SN1"), "serial:<serial> names one pad of two");
    CHECK(!dev_matches(&a, "path:") && !dev_matches(&a, "serial:"), "empty tokens match nothing");
    load_text("[players]\n1 = path:ffffffff\n");
    CHECK(!dev_matches(&a, cfg.pin[0]), "a path nobody has");
    snprintf(pin, sizeof pin, "[players]\n2 = path:%s\n", tag);
    load_text(pin);
    memset(devs, 0, sizeof devs);
    nknown = 0;
    CHECK(plug(0, a) == 0, "the unpinned twin: first free player");
    CHECK(plug(1, b) == 1, "the pinned twin: its player");
    devs[0].used = devs[1].used = 0;
    CHECK(plug(0, b) == 1 && plug(1, a) == 0, "plugged in the other order: still each its own");
    PadInfo info;
    dev_info(&devs[0], &(Raw){0}, &info);
    CHECK(!strncmp(info.pin, "path:", 5), "twins: the menu writes the unit: %s", info.pin);
    devs[0].used = 0;
    dev_info(&devs[1], &(Raw){0}, &info);
    CHECK(!strcmp(info.pin, "pa"), "a lone pad: its GUID: %s", info.pin);
    devs[0] = s1; devs[1] = s2;
    dev_info(&devs[0], &(Raw){0}, &info);
    CHECK(!strcmp(info.pin, "serial:SN1"), "twins with serials: the serial: %s", info.pin);
    devs[0] = make_dev("pa", "0001", "\\\\?\\HID#A", "PowerA GC", "gamecube");
    devs[1] = make_dev("pa", "0001", "\\\\?\\HID#B", "PowerA GC", "gamecube");
    dev_info(&devs[0], &(Raw){0}, &info);
    CHECK(!strncmp(info.pin, "path:", 5), "twins with one serial between them: the path: %s", info.pin);
    { PadInfo i2; dev_info(&devs[1], &(Raw){0}, &i2);
      CHECK(strcmp(info.unit, i2.unit) != 0, "twins with one serial: different units: %s / %s", info.unit, i2.unit); }
    devs[0] = make_dev("pa", "A B;", "\\\\?\\HID#A", "PowerA GC", "gamecube");
    devs[1] = make_dev("pa", "XY", "\\\\?\\HID#B", "PowerA GC", "gamecube");
    dev_info(&devs[0], &(Raw){0}, &info);
    CHECK(!strncmp(info.pin, "path:", 5), "a serial the ini cannot hold: the path: %s", info.pin);
    /* a GUID pin for player 1 and a unit pin for player 2: the unit pin's pad is player 2 whichever is set up first */
    dev_path_tag(b.path, tag);
    snprintf(pin, sizeof pin, "[players]\n1 = pa\n2 = path:%s\n", tag);
    load_text(pin);
    memset(devs, 0, sizeof devs);
    nknown = 0;
    CHECK(plug(0, b) == 1, "the unit pin beats a GUID pin that also matches");
    CHECK(plug(1, a) == 0, "and the other twin gets the GUID pin's player");
}

static void test_rumble(void) {
    load_text("[device default]\nrumble = 50\n");
    Dev d = make_dev("g", "", "", "Pad", "ps5");
    dev_configure(&d, NULL);
    d.slot = 5;
    u16 lo, hi;
    ULONGLONG t = GetTickCount64();
    pad_rumble(5, 1, 1.0f);
    pad_rumble(5, 2, 0.25f);
    CHECK(rumble_due(&d, t, &lo, &hi) && lo == 32767 && hi == 8191, "half strength: %u %u", lo, hi);
    CHECK(!rumble_due(&d, t + 50, &lo, &hi), "no resend within 100 ms");
    CHECK(rumble_due(&d, t + 100, &lo, &hi), "refresh after 100 ms");
    pad_rumble(5, 1, 0.5f);
    CHECK(!rumble_due(&d, t + 105, &lo, &hi), "a change waits 10 ms");
    CHECK(rumble_due(&d, t + 110, &lo, &hi) && lo == 16383, "then goes out: %u", lo);
    pad_rumble(5, 1, 0); pad_rumble(5, 2, 0);
    CHECK(rumble_due(&d, t + 130, &lo, &hi) && !lo && !hi, "stop");
    CHECK(!rumble_due(&d, t + 400, &lo, &hi), "nothing while stopped");
    pad_rumble(5, 1, 1.0f);
    CHECK(rumble_due(&d, t + 500, &lo, &hi) && lo, "start again");
    CHECK(rumble_due(&d, t + 3600, &lo, &hi) && !lo, "stopped when the game goes quiet for 3 s");
    CHECK(pad_rumble_value(5, 1) == 1.0f && pad_rumble_value(9, 1) == 0, "last value kept");

    load_text("[general]\nrumble = 0\n[device default]\nrumble = 50\n");
    CHECK(!cfg.rumble, "[general] rumble = 0");
    d.sent_low = d.sent_high = 0; d.sent_at = 0;
    pad_rumble(5, 1, 1.0f); pad_rumble(5, 2, 1.0f);
    t = GetTickCount64();
    CHECK(!rumble_due(&d, t, &lo, &hi) && !lo && !hi, "no controller rumbles: %u %u", lo, hi);
    load_text("[general]\nrumble = 1\n");
    CHECK(rumble_due(&d, t + 20, &lo, &hi) && lo, "on again: %u", lo);
}

/* GameCube controllers straight from USB (hle_padusb.c): the adapter's and the Switch 2
 * controller's reports, as players see them. */
static PadState usb_player(int port) {
    static const int LETTERS[4] = {N_A, N_X, N_B, N_Y};
    Dev d = make_dev(usb_ports[port].id, "", usb_ports[port].path, usb_ports[port].name, "gamecube");
    d.usb = port + 1;
    dev_configure(&d, LETTERS);
    Raw raw;
    usb_raw(&usb_ports[port], &raw);
    PadState o;
    dev_state(&d, &raw, &o);
    return o;
}

static void test_usb(void) {
    load_text("");
    Device dev = {.kind = KIND_ADAPTER, .first = 4};
    UCHAR r[37] = {0x21};
    UCHAR *p1 = r + 1, *p3 = r + 1 + 18;
    p1[0] = 0x14;                          /* port 1: a cable, the rumble cable in */
    p1[3] = p1[4] = p1[5] = p1[6] = 128; p1[7] = 30; p1[8] = 32;
    p3[0] = 0x20;                          /* port 3: a WaveBird */
    p3[3] = 130; p3[4] = p3[5] = p3[6] = 128; p3[7] = p3[8] = 20;
    adapter_report(&dev, r, sizeof r);
    CHECK(usb_ports[4].connected && !usb_ports[5].connected && usb_ports[6].connected && !usb_ports[7].connected, "ports 1 and 3");
    p1[1] = 0x01 | 0x80; p1[2] = 0x02 | 0x01;   /* A, up; Z, Start */
    p1[3] = 208; p1[4] = 48;                   /* the stick right and down, 80 from the centre */
    p1[7] = 170; p1[8] = 32;                   /* L all the way, R at rest */
    adapter_report(&dev, r, sizeof r);
    PadState o = usb_player(4);
    CHECK(o.gc && o.buttons == (1ull << N_A | 1ull << N_UP | 1ull << N_ZR | 1ull << N_PLUS), "A, up, Z = ZR, Start = +: %llx",
          (unsigned long long)o.buttons);
    CHECK(o.lx > 23000 && o.ly < -23000, "stick right and down (+y up): %d %d", o.lx, o.ly);
    CHECK(o.lt == 32767 && o.rt == 0, "L analog, R at rest: %d %d", o.lt, o.rt);
    p1[1] = 0x02 | 0x04 | 0x08; p1[2] = 0x08; p1[7] = 30;   /* B, X, Y; the click at L's bottom */
    adapter_report(&dev, r, sizeof r);
    o = usb_player(4);
    CHECK(o.buttons == (1ull << N_B | 1ull << N_X | 1ull << N_Y) && o.lt == 32767, "B X Y, L's click: %llx %d",
          (unsigned long long)o.buttons, o.lt);
    r[0] = 0x22;
    p1[1] = 0;
    adapter_report(&dev, r, sizeof r);
    CHECK(usb_player(4).buttons, "another report id leaves the ports alone");
    r[0] = 0x21;
    p1[0] = 0;
    adapter_report(&dev, r, sizeof r);
    CHECK(!usb_ports[4].connected, "unplugged");

    Device sw = {.kind = KIND_SWITCH2, .first = 8, .trigger_zero = {30, 30}};
    UCHAR s[64] = {0x05};
    s[5] = 0x08 | 0x80; s[6] = 0x02; s[7] = 0x02 | 0x40;   /* A, Z; Start; up, L's click */
    int lx = 2048 + 1400, ly = 2048;
    s[11] = (UCHAR)lx; s[12] = (UCHAR)((lx >> 8) | (ly & 0x0F) << 4); s[13] = (UCHAR)(ly >> 4);
    s[14] = 0; s[15] = 0x08; s[16] = 0x80;               /* the C stick centred */
    s[61] = 30; s[62] = 232;
    switch2_report(&sw, s, sizeof s);
    o = usb_player(8);
    CHECK(o.buttons == (1ull << N_A | 1ull << N_ZR | 1ull << N_PLUS | 1ull << N_UP), "Switch 2: A, Z, Start, up: %llx",
          (unsigned long long)o.buttons);
    CHECK(o.lx > 32000 && o.ly == 0 && o.lt == 32767 && o.rt == 32767, "Switch 2: stick, L's click, R all the way: %d %d %d %d",
          o.lx, o.ly, o.lt, o.rt);
    s[5] = 0x01 | 0x02 | 0x04; s[6] = 0; s[7] = 0;
    switch2_report(&sw, s, sizeof s);
    CHECK(usb_player(8).buttons == (1ull << N_Y | 1ull << N_X | 1ull << N_B), "Switch 2: Y X B");
}

/* The adapter's stick calibration (hle_padusb.c's Axis): the centre measured from still reports
 * (a stick moving, or resting far off, as it is plugged in keeps the default), each direction's
 * reach grown only after a few reports in a row agree, and recalibration. */
static void test_axes(void) {
    Device dev = {.kind = KIND_ADAPTER, .first = 0};
    UCHAR r[37] = {0x21};
    UCHAR *p1 = r + 1, *p2 = r + 1 + 9;
    p1[0] = 0x10; p1[3] = p1[4] = p1[5] = p1[6] = 128; p1[7] = p1[8] = 30;
    for (int i = 0; i < 40; i++) adapter_report(&dev, r, sizeof r);   /* at rest: the centre is measured */
    PadUsbAxes ua;
    CHECK(padusb_axes(0, &ua) && ua.centre[0] == 128 && ua.lo[0] == 80 && ua.hi[0] == 80 && ua.raw[0] == 128,
          "rest: centre 128, reach 80: %d %d %d %d", ua.centre[0], ua.lo[0], ua.hi[0], ua.raw[0]);
    CHECK(usb_ports[0].lx == 0 && usb_ports[0].ly == 0, "rest: zeroed");

    p2[0] = 0x10; p2[3] = 150; p2[4] = p2[5] = p2[6] = 128; p2[7] = p2[8] = 30;
    for (int i = 0; i < 40; i++) adapter_report(&dev, r, sizeof r);
    CHECK(padusb_axes(1, &ua) && ua.centre[0] == 128, "plugged in 22 off: too far, the default centre stays: %d", ua.centre[0]);
    CHECK(usb_ports[1].lx > 8000 && usb_ports[1].lx < 10000, "and its offset shows: %d", usb_ports[1].lx);
    p2[0] = 0;

    /* each direction's own reach */
    p1[3] = 48;
    adapter_report(&dev, r, sizeof r);
    CHECK(usb_ports[0].lx == -32767, "80 left is all the way: %d", usb_ports[0].lx);
    p1[3] = 198;
    adapter_report(&dev, r, sizeof r);
    CHECK(usb_ports[0].lx == 28671, "70 right with 80 of reach: %d", usb_ports[0].lx);
    p1[3] = 128;
    adapter_report(&dev, r, sizeof r);
    CHECK(usb_ports[0].lx == 0, "back to rest");

    /* a corrupt report must not grow the reach: one spike, then four in a row */
    p1[3] = 255;
    adapter_report(&dev, r, sizeof r);
    CHECK(padusb_axes(0, &ua) && ua.hi[0] == 80 && usb_ports[0].lx == 32767, "one spike: saturated, the reach keeps 80: %d", ua.hi[0]);
    p1[3] = 128;
    adapter_report(&dev, r, sizeof r);
    p1[3] = 255;
    for (int i = 0; i < 4; i++) adapter_report(&dev, r, sizeof r);
    CHECK(padusb_axes(0, &ua) && ua.hi[0] == 100, "four spikes in a row: the reach grows, capped: %d", ua.hi[0]);

    /* Recalibrate sticks (the menu) starts it over */
    padusb_recalibrate(0);
    p1[3] = 128;
    adapter_report(&dev, r, sizeof r);
    CHECK(padusb_axes(0, &ua) && ua.centre[0] == 128 && ua.hi[0] == 80, "recalibrated: as new");

    /* a trigger's top is as careful */
    CHECK(dev.trigger_top[0][0] == 170, "trigger top rest + 140: %d", dev.trigger_top[0][0]);
    p1[7] = 255;
    adapter_report(&dev, r, sizeof r);
    CHECK(dev.trigger_top[0][0] == 170, "one trigger spike: the top keeps 170");
    for (int i = 0; i < 3; i++) adapter_report(&dev, r, sizeof r);
    CHECK(dev.trigger_top[0][0] == 255, "four in a row: the top is relearned: %d", dev.trigger_top[0][0]);
}

/* gc_switch = 1 (the default): the sticks as a Switch console scales them: counts from the centre over 56 (the C-stick 44),
 * no dead zone, no growing reach; the triggers over 150 counts from rest. */
static void test_axes_switch(void) {
    Device dev = {.kind = KIND_ADAPTER, .first = 0};
    UCHAR r[37] = {0x21};
    UCHAR *p1 = r + 1;
    p1[0] = 0;   /* unplugged first, so the next report is a plug-in (the triggers' rest is measured then) */
    adapter_report(&dev, r, sizeof r);
    p1[0] = 0x10; p1[3] = p1[4] = p1[5] = p1[6] = 128; p1[7] = p1[8] = 30;
    for (int i = 0; i < 40; i++) adapter_report(&dev, r, sizeof r);
    PadUsbAxes ua;
    CHECK(padusb_axes(0, &ua) && ua.lo[0] == 56 && ua.hi[0] == 56 && ua.lo[2] == 44, "reach 56 / 44: %d %d", ua.hi[0], ua.hi[2]);
    CHECK(usb_ports[0].lx == 0 && usb_ports[0].ly == 0, "rest: zeroed");
    CHECK(dev.trigger_rest[0][0] == 30 && usb_ports[0].lt == 0, "trigger rest 30 reads 0: %d %d", dev.trigger_rest[0][0], usb_ports[0].lt);
    p1[3] = 130;
    adapter_report(&dev, r, sizeof r);
    CHECK(usb_ports[0].lx > 1100 && usb_ports[0].lx < 1250, "2 counts: no dead zone: %d", usb_ports[0].lx);
    p1[3] = 128 + 28;
    adapter_report(&dev, r, sizeof r);
    CHECK(usb_ports[0].lx > 16000 && usb_ports[0].lx < 16800, "28 of 56: half: %d", usb_ports[0].lx);
    p1[3] = 255;
    for (int i = 0; i < 6; i++) adapter_report(&dev, r, sizeof r);
    CHECK(usb_ports[0].lx == 32767, "past the reach: saturated: %d", usb_ports[0].lx);
    p1[3] = 128 + 28;
    adapter_report(&dev, r, sizeof r);
    CHECK(usb_ports[0].lx > 16000 && usb_ports[0].lx < 16800, "and the reach did not grow: %d", usb_ports[0].lx);
    p1[3] = 128; p1[5] = 128 + 22;
    adapter_report(&dev, r, sizeof r);
    CHECK(usb_ports[0].rx > 16000 && usb_ports[0].rx < 16800, "C-stick 22 of 44: half: %d", usb_ports[0].rx);
    p1[5] = 128;
    p1[3] = 128 + 56; p1[4] = 128 - 56;   /* the corner: clamped to the circle */
    adapter_report(&dev, r, sizeof r);
    CHECK(usb_ports[0].lx > 23000 && usb_ports[0].lx < 23300 && usb_ports[0].ly > 23000 && usb_ports[0].ly < 23300,
          "corner on the circle, +y up: %d %d", usb_ports[0].lx, usb_ports[0].ly);
    p1[3] = p1[4] = 128; p1[7] = 30 + 75;
    adapter_report(&dev, r, sizeof r);
    CHECK(usb_ports[0].lt > 16000 && usb_ports[0].lt < 16800, "trigger 75 of 150 from rest: %d", usb_ports[0].lt);
}

/* A blank (all-zero) first report of a port just plugged in must not set the centres or the trigger rests. */
static void test_blank_first_report(void) {
    Device dev = {.kind = KIND_ADAPTER, .first = 0};
    UCHAR r[37] = {0x21};
    UCHAR *p4 = r + 1 + 27;   /* port 4 */
    p4[0] = 0x10;             /* connected, every axis 0: the blank report */
    adapter_report(&dev, r, sizeof r);
    CHECK(!usb_ports[3].connected, "blank first report: not connected yet");
    p4[3] = 133; p4[4] = 129; p4[5] = 134; p4[6] = 127; p4[7] = 34; p4[8] = 40;
    for (int i = 0; i < 40; i++) adapter_report(&dev, r, sizeof r);
    PadUsbAxes ua;
    CHECK(usb_ports[3].connected && padusb_axes(3, &ua) && ua.centre[0] == 133 && ua.centre[2] == 134,
          "centres measured from the real reports: %d %d", ua.centre[0], ua.centre[2]);
    CHECK(dev.trigger_rest[3][0] == 34 && dev.trigger_rest[3][1] == 40 && usb_ports[3].lt == 0 && usb_ports[3].rt == 0,
          "trigger rests 34 / 40 read 0: %d %d %d %d", dev.trigger_rest[3][0], dev.trigger_rest[3][1], usb_ports[3].lt, usb_ports[3].rt);
    p4[3] = p4[4] = p4[5] = p4[6] = 0;   /* an already connected port sending zeros stays connected (only a new connection waits) */
    adapter_report(&dev, r, sizeof r);
    CHECK(usb_ports[3].connected, "a connected port stays connected on an all-zero report");
}

/* The keyboard ([keyboard]): the defaults are the keys of before, rebinding, several keys, the
 * sticks' directions, Alt+Enter, ssbu-recomp's spellings and bad names. */
static int held_keys[8], nheld;
static int fake_down(int vk) { for (int i = 0; i < nheld; i++) if (held_keys[i] == vk) return 1; return 0; }
static u64 keys(i32 *lx, i32 *ly, i32 *rx, i32 *ry, int n, ...) {
    va_list ap;
    va_start(ap, n);
    for (nheld = 0; nheld < n && nheld < 8; nheld++) held_keys[nheld] = va_arg(ap, int);
    va_end(ap);
    *lx = *ly = *rx = *ry = 0;
    return pad_keyboard_state(fake_down, lx, ly, rx, ry);
}

static void test_keyboard(void) {
    i32 lx, ly, rx, ry;
    load_text("[general]\nkeyboard_player = 1\n[keyboard]\nmovement = full\n");
    CHECK(keys(&lx, &ly, &rx, &ry, 4, 'Z', 'X', 'C', 'V') == (1ull << N_A | 1ull << N_B | 1ull << N_X | 1ull << N_Y), "Z X C V are A B X Y");
    CHECK(keys(&lx, &ly, &rx, &ry, 4, 'A', 'S', 'Q', 'W') == (1ull << N_L | 1ull << N_R | 1ull << N_ZL | 1ull << N_ZR), "A S Q W are L R ZL ZR");
    CHECK(keys(&lx, &ly, &rx, &ry, 2, VK_RETURN, VK_BACK) == (1ull << N_PLUS | 1ull << N_MINUS), "Enter, Backspace");
    CHECK(keys(&lx, &ly, &rx, &ry, 2, VK_RETURN, VK_MENU) == 0, "Alt+Enter is not +");
    CHECK(keys(&lx, &ly, &rx, &ry, 2, VK_LEFT, VK_UP) == 0 && lx == -23170 && ly == 23170 && !rx && !ry, "arrows: the left stick, a diagonal on the circle (#527)");
    CHECK(keys(&lx, &ly, &rx, &ry, 2, 'L', 'K') == 0 && rx == 23170 && ry == -23170 && !lx && !ly, "L K: the right stick");
    CHECK(keys(&lx, &ly, &rx, &ry, 2, VK_LEFT, VK_RIGHT) == 0 && lx == 32767, "left and right: right, as before");
    CHECK(keys(&lx, &ly, &rx, &ry, 1, VK_DOWN) == 0 && ly == -32767 && !lx, "one direction: fully");
    CHECK(keys(&lx, &ly, &rx, &ry, 2, VK_DOWN, VK_RIGHT) == 0 && lx == 23170 && ly == -23170, "down + forward: x under a dash, a crawl (#527)");
    CHECK(keys(&lx, &ly, &rx, &ry, 1, 'E') == 0, "E: nothing");

    load_text("[keyboard]\nA = Space, j\nB = x ; a comment\nLSTICK_LEFT = a\nLSTICK_RIGHT = D\nLSTICK_UP = w\nLSTICK_DOWN = s\nL = none\n"
              "UP = Num8\nDOWN = 0x62\nZR = F5\nRSTICK = shift\nnot_a_button = Z\nX = Bogus, C\n");
    CHECK(keys(&lx, &ly, &rx, &ry, 1, VK_SPACE) == 1ull << N_A && keys(&lx, &ly, &rx, &ry, 1, 'J') == 1ull << N_A, "A = Space, J");
    CHECK(keys(&lx, &ly, &rx, &ry, 1, 'Z') == 0, "Z no longer A");
    CHECK(keys(&lx, &ly, &rx, &ry, 1, 'X') == 1ull << N_B, "B = x (any case, comment after)");
    CHECK(keys(&lx, &ly, &rx, &ry, 2, 'A', 'W') == 0 && lx == -23170 && ly == 23170, "WASD movement");
    CHECK(keys(&lx, &ly, &rx, &ry, 1, VK_LEFT) == 0 && lx == 0, "the arrows no longer move");
    CHECK(keys(&lx, &ly, &rx, &ry, 1, 'J') == 1ull << N_A && rx == -32767, "a key on two bindings: both (J is A and still the right stick's left)");
    CHECK(keys(&lx, &ly, &rx, &ry, 2, 0x68, 0x62) == (1ull << N_UP | 1ull << N_DOWN), "the d-pad on Num8, 0x62");
    CHECK(keys(&lx, &ly, &rx, &ry, 1, VK_F1 + 4) == 1ull << N_ZR && keys(&lx, &ly, &rx, &ry, 1, VK_SHIFT) == 1ull << N_RSTICK, "F5, Shift");
    CHECK(keys(&lx, &ly, &rx, &ry, 1, 'C') == 1ull << N_X, "a bad key name skipped, the rest kept");
    CHECK(cfg.nkb[KB_KEYBOARD][N_L] == 0, "L = none");
    char names[64];
    pad_key_names(N_A, names, sizeof names);
    CHECK(!strcmp(names, "Space, J"), "names '%s'", names);
    pad_key_names(N_L, names, sizeof names);
    CHECK(!strcmp(names, "none"), "none '%s'", names);
    pad_key_names(N_UP, names, sizeof names);
    CHECK(!strcmp(names, "Num8"), "Num8 '%s'", names);
    pad_key_names(N_ZR, names, sizeof names);
    CHECK(!strcmp(names, "F5"), "F5 '%s'", names);

    /* every name reads back as itself */
    for (int vk = 1; vk < 256; vk++) {
        char n[16];
        pad_key_name(vk, n, sizeof n);
        CHECK(pad_key_parse(n) == vk, "0x%02X -> %s -> %d", vk, n, pad_key_parse(n));
    }
    CHECK(pad_key_parse("ENTER") == VK_RETURN && pad_key_parse("BACKSPACE") == VK_BACK && pad_key_parse("NUM0") == 0x60 &&
          pad_key_parse("ESC") == VK_ESCAPE && pad_key_parse("CTRL") == VK_CONTROL && pad_key_parse("F12") == VK_F1 + 11,
          "ssbu-recomp's spellings");
    CHECK(pad_key_parse("F13") < 0 && pad_key_parse("?") < 0 && pad_key_parse("0x") < 0 && pad_key_parse("Num10") < 0, "no such keys");

    /* ssbu-recomp's [keyboard] (its own defaults): read as written, STICK_L as LSTICK */
    load_text("[keyboard]\nplayer = 2\nA = Z\nL = Q\nR = E\nZL = A\nZR = S\nSTICK_L = none\nSTICK_R = T\nLEFT = J\nUP = I\nRIGHT = L\nDOWN = K\n"
              "RSTICK_LEFT = none\nRSTICK_UP = none\nRSTICK_RIGHT = none\nRSTICK_DOWN = none\nmovement = ssf2\n");
    CHECK(cfg.keyboard_slot == 1, "player = 2");
    CHECK(keys(&lx, &ly, &rx, &ry, 2, 'Q', 'E') == (1ull << N_L | 1ull << N_R), "L R on Q E");
    CHECK(keys(&lx, &ly, &rx, &ry, 1, 'T') == 1ull << N_RSTICK && cfg.nkb[KB_KEYBOARD][N_LSTICK] == 0, "STICK_R = T, STICK_L none");
    CHECK(keys(&lx, &ly, &rx, &ry, 2, 'J', 'K') == (1ull << N_LEFT | 1ull << N_DOWN) && rx == 0 && ry == 0, "IJKL the d-pad");
    CHECK(cfg.kb_movement == PAD_MOVE_SSF2, "movement = ssf2 read");

    /* movement = ssf2 (kb_ssf2): one call a poll */
    load_text("[keyboard]\nmovement = ssf2\n");
    for (int i = 0; i < 20; i++) keys(&lx, &ly, &rx, &ry, 0);   /* (time passes, nothing held) */
    keys(&lx, &ly, &rx, &ry, 1, VK_RIGHT);
    CHECK(lx == (i32)(0.60f * 32767), "ssf2: a key walks (%d)", lx);
    for (int i = 0; i < 4; i++) keys(&lx, &ly, &rx, &ry, 1, VK_RIGHT);
    CHECK(lx == 32767, "ssf2: then fully (walking speed, no dash: %d)", lx);
    keys(&lx, &ly, &rx, &ry, 0);
    keys(&lx, &ly, &rx, &ry, 1, VK_RIGHT);
    CHECK(lx == 32767, "ssf2: the key again soon: a dash (%d)", lx);
    for (int i = 0; i < 20; i++) keys(&lx, &ly, &rx, &ry, 0);
    keys(&lx, &ly, &rx, &ry, 1, VK_DOWN);
    CHECK(ly == -(i32)(0.655f * 32767), "ssf2: down crouches (%d)", ly);
    for (int i = 0; i < 20; i++) keys(&lx, &ly, &rx, &ry, 0);
    u64 b = keys(&lx, &ly, &rx, &ry, 1, VK_UP);
    CHECK(ly == 0, "ssf2: up held back (a short hop or an up smash first: %d)", ly);
    b = keys(&lx, &ly, &rx, &ry, 2, VK_UP, 'Z');
    CHECK(ly == 32767 && (b & 1ull << N_A), "ssf2: up then A: up and A together (up smash)");
    for (int i = 0; i < 20; i++) keys(&lx, &ly, &rx, &ry, 0);
    load_text("[keyboard]\nmovement = full\n");
    keys(&lx, &ly, &rx, &ry, 1, VK_RIGHT);
    CHECK(lx == 32767 && cfg.kb_movement == PAD_MOVE_FULL, "movement = full: fully at once");
}

/* movement = leverless (kb_leverless) against HayBox's own numbers: stick counts over 80, on the circle. */
static int near_to(i32 v, double want) { return fabs(v - want * 32767) <= 2; }
#define STICK(what, x, y, ...) do { u64 got_ = keys(&lx, &ly, &rx, &ry, __VA_ARGS__); (void)got_; \
    CHECK(near_to(lx, (x) / 80.0) && near_to(ly, (y) / 80.0), "leverless %s: %d %d, want %.0f %.0f", what, lx, ly, (x) / 80.0 * 32767, (y) / 80.0 * 32767); } while (0)
#define CSTICK(what, x, y, ...) do { u64 got_ = keys(&lx, &ly, &rx, &ry, __VA_ARGS__); (void)got_; \
    CHECK(near_to(rx, (x) / 80.0) && near_to(ry, (y) / 80.0), "leverless %s: C %d %d, want %.0f %.0f", what, rx, ry, (x) / 80.0 * 32767, (y) / 80.0 * 32767); } while (0)

static void test_leverless(void) {
    enum { LEFT = '2', DOWN = '3', RIGHT = '4', UP = 0xDD, MX = 'V', MY = 'B', A = 'M', B = 'O', SHIELD = 'Q', CL = 'N', CU = 'K', CR = 0xBC, CD = ' ' };
    i32 lx, ly, rx, ry;
    const double half = 80 / sqrt(2);
    /* a box controller's layout with both modifiers: all HayBox's own numbers */
    load_text("[keyboard]\nmovement = leverless\n[leverless]\nA = M\nB = O\nX = P\nY = 0\nL = Minus\nR = LBracket, Equals\nZL = Q\nZR = 9\nPLUS = 7, Enter\n"
              "UP = none\nDOWN = none\nLEFT = none\nRIGHT = none\nLSTICK_LEFT = 2\nLSTICK_UP = RBracket\nLSTICK_RIGHT = 4\nLSTICK_DOWN = 3\n"
              "RSTICK_LEFT = N\nRSTICK_UP = K\nRSTICK_RIGHT = Comma\nRSTICK_DOWN = Space\nMODX = V\nMODY = B\n");
    CHECK(pad_keyboard_movement() == PAD_MOVE_LEVERLESS && !strcmp(pad_key_section(), "leverless") && pad_key_count() == PAD_KEYS, "movement = leverless read");
    CHECK(!strcmp(pad_key_label(24), "MODX") && !strcmp(pad_key_label(25), "MODY") && pad_key_index("MODY") == 25 && pad_key_index("WALK") < 0, "MODX, MODY");
    CHECK(keys(&lx, &ly, &rx, &ry, 4, A, B, 'P', '0') == (1ull << N_A | 1ull << N_B | 1ull << N_X | 1ull << N_Y), "M O P 0 are A B X Y");
    CHECK(keys(&lx, &ly, &rx, &ry, 4, 'Q', '9', 0xDB, 0xBD) == (1ull << N_ZL | 1ull << N_ZR | 1ull << N_R | 1ull << N_L), "Q 9 [ - are ZL ZR R L");
    CHECK(keys(&lx, &ly, &rx, &ry, 1, 0xBB) == 1ull << N_R && keys(&lx, &ly, &rx, &ry, 1, '7') == 1ull << N_PLUS, "= is R too, 7 is +");
    CHECK(keys(&lx, &ly, &rx, &ry, 2, 'Z', VK_LEFT) == 0 && !lx, "[keyboard]'s keys are not used");

    /* opposite directions: the last pressed wins, the first is back when it is let go */
    STICK("left", -80, 0, 1, LEFT);
    STICK("left, then right too", 80, 0, 2, LEFT, RIGHT);
    STICK("... held", 80, 0, 2, LEFT, RIGHT);
    STICK("... right let go: left again", -80, 0, 1, LEFT);
    STICK("nothing", 0, 0, 0);
    STICK("right", 80, 0, 1, RIGHT);
    STICK("right, then left too", -80, 0, 2, LEFT, RIGHT);
    STICK("down", 0, -80, 1, DOWN);
    STICK("down, then up too", 0, 80, 2, DOWN, UP);
    CSTICK("C-left", -80, 0, 1, CL);
    CSTICK("C-left, then C-right too", 80, 0, 2, CL, CR);
    CSTICK("C-down", 0, -80, 1, CD);
    CSTICK("C-down, then C-up too", 0, 80, 2, CD, CU);
    STICK("a diagonal, on the circle", half, half, 2, RIGHT, UP);

    /* the modifiers: walks, tilts, shield tilts */
    STICK("MODX walk", 53, 0, 2, MX, RIGHT);
    STICK("MODX tilt", -36, 0, 3, MX, LEFT, A);
    STICK("MODX shield", 51, 0, 3, MX, RIGHT, SHIELD);
    STICK("MODX up", 0, 44, 2, MX, UP);
    STICK("MODX down", 0, -44, 2, MX, DOWN);
    STICK("MODX shield down", 0, -51, 3, MX, DOWN, SHIELD);
    STICK("MODX shield diagonal", 51, -30, 4, MX, RIGHT, DOWN, SHIELD);
    STICK("MODX angled tilt", 36, 26, 4, MX, RIGHT, UP, A);
    STICK("MODY walk", 41, 0, 2, MY, RIGHT);
    STICK("MODY crouch", 0, -53, 2, MY, DOWN);
    CHECK(ly < -(i32)(0.65 * 32767) && ly > -(i32)(0.67 * 32767), "MODY down crouches and does not drop through a platform (0.65-0.67: %d)", ly);
    STICK("MODY up tilt", 0, 36, 3, MY, UP, A);
    STICK("MODY pivot tilt", -34, -38, 4, MY, LEFT, DOWN, A);
    STICK("MODY shield up", 38, 70, 4, MY, RIGHT, UP, SHIELD);
    STICK("MODY shield down right", 40, -68, 4, MY, RIGHT, DOWN, SHIELD);
    STICK("MODY shield down left", -40, -68, 4, MY, LEFT, DOWN, SHIELD);

    /* the up special angles: each C key's own; with B longer, still at its angle on the circle */
    static const struct { int key, near_, far_near; } ANGLE[] = {{0, 35, 44}, {CD, 43, 55}, {CL, 39, 49}, {CU, 31, 39}, {CR, 28, 35}};
    for (int i = 0; i < 5; i++) {
        double n = ANGLE[i].near_, e = ANGLE[i].far_near, r = sqrt(67 * 67 + e * e);
        r = r > 80 ? r / 80 : 1;
        STICK("MODX angle", 53, n, 4, MX, RIGHT, UP, ANGLE[i].key);
        STICK("MODY angle", -n, 53, 4, MY, LEFT, UP, ANGLE[i].key);
        STICK("MODX angle with B", 67 / r, e / r, 5, MX, RIGHT, UP, B, ANGLE[i].key);
        STICK("MODY angle with B", e / r, 67 / r, 5, MY, RIGHT, UP, B, ANGLE[i].key);
    }

    /* the C-stick: slide-off diagonal, angled smash; both modifiers: the d-pad */
    CSTICK("C diagonal", -42, 68, 2, CL, CU);
    double r = sqrt(127 * 127 + 59 * 59) / 80;
    CSTICK("angled smash", 127 / r, -59 / r, 4, MX, RIGHT, DOWN, CR);
    CHECK(keys(&lx, &ly, &rx, &ry, 3, MX, MY, CU) == 1ull << N_UP && !rx && !ry, "MODX + MODY + C-up: d-pad up");
    CHECK(keys(&lx, &ly, &rx, &ry, 3, MX, MY, CL) == 1ull << N_LEFT && !rx && !ry, "MODX + MODY + C-left: d-pad left");

    const double rb = sqrt(67 * 67 + 44 * 44) / 80;   /* (just past the circle) */
    /* the default keys: WASD, one modifier, whose down crouches as MODY's does */
    load_text("[keyboard]\nmovement = leverless\n");
    CHECK(keys(&lx, &ly, &rx, &ry, 4, 'U', 'O', VK_SPACE, 'N') == (1ull << N_A | 1ull << N_B | 1ull << N_X | 1ull << N_Y), "U O Space N are A B X Y");
    CHECK(keys(&lx, &ly, &rx, &ry, 4, 'Q', 'P', 'E', 0xBA) == (1ull << N_L | 1ull << N_R | 1ull << N_ZL | 1ull << N_ZR), "Q P E ; are L R ZL ZR");
    CHECK(keys(&lx, &ly, &rx, &ry, 2, VK_UP, VK_LEFT) == (1ull << N_UP | 1ull << N_LEFT) && !lx && !ly, "the arrows are the d-pad");
    STICK("W A", -half, half, 2, 'W', 'A');
    STICK("A, then D too", 80, 0, 2, 'A', 'D');
    STICK("Shift walk", 53, 0, 2, VK_SHIFT, 'D');
    STICK("Shift tilt", 48, 0, 3, VK_SHIFT, 'D', 'U');
    STICK("Shift down: a crouch", 0, -53, 2, VK_SHIFT, 'S');
    STICK("Shift down with A: still a crouch", 0, -53, 3, VK_SHIFT, 'S', 'U');
    STICK("Shift down right: still a crouch", 35, -53, 3, VK_SHIFT, 'S', 'D');
    STICK("Shift down left: still a crouch", -35, -53, 3, VK_SHIFT, 'S', 'A');
    STICK("Shift down right with B: HayBox's angle", 67 / rb, -44 / rb, 4, VK_SHIFT, 'S', 'D', 'O');
    STICK("Shift down right with a shield", 51, -30, 4, VK_SHIFT, 'S', 'D', 'E');
    STICK("Shift angled tilt", 48, 35, 4, VK_SHIFT, 'D', 'W', 'U');
    STICK("Shift angled tilt down", 48, -35, 4, VK_SHIFT, 'D', 'S', 'U');
    STICK("Shift up", 0, 44, 2, VK_SHIFT, 'W');
    STICK("Shift angle", 53, 35, 3, VK_SHIFT, 'D', 'W');
    CSTICK("I J K L", 0, -80, 1, 'K');

    /* its own keys and the other movements' stay apart */
    load_text("[leverless]\nMODX = Space, Quote\nA = Period\n[keyboard]\nmovement = leverless\nA = J\n");
    STICK("MODX on Quote", 53, 0, 2, 0xDE, 'D');
    CHECK(keys(&lx, &ly, &rx, &ry, 1, 0xBE) == 1ull << N_A && keys(&lx, &ly, &rx, &ry, 1, 'J') == 0, "[leverless] A");
    cfg.kb_movement = PAD_MOVE_FULL;
    CHECK(keys(&lx, &ly, &rx, &ry, 1, 'J') == 1ull << N_A && !strcmp(pad_key_section(), "keyboard") && pad_key_index("WALK") == 24 && pad_key_index("MODY") < 0, "[keyboard] A");
    /* which movement a file means: its line's; with none, the default (full) */
    static const struct { const char *text; int movement; } MEANS[] = {
        {"", PAD_MOVE_FULL}, {"[general]\nkeyboard_player = 1\n", PAD_MOVE_FULL}, {"[leverless]\nA = J\n", PAD_MOVE_FULL},
        {"[keyboard]\nA = Z\n", PAD_MOVE_FULL}, {"[keyboard]\nSTICK_L = T\n", PAD_MOVE_FULL}, {"[keyboard]\nmovement = full\n", PAD_MOVE_FULL},
        {"[keyboard]\nA = J\nmovement = leverless\nB = K\n", PAD_MOVE_LEVERLESS}, {"[keyboard]\nmovement = ssf2\nA = J\n", PAD_MOVE_SSF2}};
    for (int i = 0; i < (int)(sizeof MEANS / sizeof *MEANS); i++) {
        load_text(MEANS[i].text);
        CHECK(cfg.kb_movement == MEANS[i].movement, "file %d: movement %d", i, cfg.kb_movement);
    }
    /* the file as it is written: the defaults */
    load_text(DEFAULT_INI);
    CHECK(cfg.kb_movement == PAD_MOVE_FULL, "the default file's movement");
    for (int s = 0; s < KB_SETS; s++)
        for (int i = 0; i < PAD_KEYS; i++) {
            int d = KB_DEFAULT[s][i];
            CHECK(cfg.nkb[s][i] == (d != 0) && (!d || cfg.kb[s][i][0] == d), "the default file's key %d.%d", s, i);
        }
}

static void test_dpad_moves(void) {
    load_text("[device default]\ndpad_moves = on\n[device ps5]\ndpad_moves = off\n");
    CHECK(cfg.def.dpad_moves == 1 && cfg.dev[0].dpad_moves == 0, "dpad_moves parsed per section");
    load_text("");
    CHECK(cfg.def.stick_taunts == -1, "stick_taunts unset by default");
    CHECK(cfg.def.dpad_moves == -1, "dpad_moves unset by default");
    Dev d = make_dev("g", "", "", "Xbox", "xboxone");
    int labels[4] = {N_A, N_B, N_X, N_Y};
    dev_configure(&d, labels);
    CHECK(d.dpad_moves == 0, "dpad_moves off by default");
    Raw raw = {1u << RB_DPAD_RIGHT, {0, 0, 0, 0, 0, 0}};
    PadState o;
    dev_state(&d, &raw, &o);
    CHECK(o.lx == 0 && (o.buttons >> N_RIGHT & 1), "off: the D-pad is only buttons");
    load_text("[device default]\ndpad_moves = on\n");
    Dev e = make_dev("g", "", "", "Xbox", "xboxone");
    dev_configure(&e, labels);
    CHECK(e.dpad_moves == 1, "dpad_moves on");
    dev_state(&e, &raw, &o);
    CHECK(o.lx == 32767 && o.ly == 0 && !(o.buttons >> N_RIGHT & 1), "right: full tilt, no D-pad button");
    raw.buttons = 1u << RB_DPAD_UP | 1u << RB_DPAD_LEFT;
    dev_state(&e, &raw, &o);
    CHECK(o.lx == -23170 && o.ly == 23170 && !(o.buttons >> N_UP & 1), "diagonal on the circle");
    raw.buttons = 1u << RB_DPAD_DOWN;
    dev_state(&e, &raw, &o);
    CHECK(o.ly == -32767, "down is negative y");
    raw.buttons = 1u << RB_DPAD_RIGHT;
    raw.axis[RA_LEFTX] = -20000;   /* the stick pushed less far the other way: the D-pad wins */
    dev_state(&e, &raw, &o);
    CHECK(o.lx == 32767, "larger wins: D-pad over a small stick");
    raw.buttons = 0;
    raw.axis[RA_LEFTX] = 30000;
    dev_state(&e, &raw, &o);
    CHECK(o.lx > 29000 && o.lx <= 32767, "no D-pad: the stick as it is");
}

static void test_stick_taunts(void) {
    int labels[4] = {N_A, N_B, N_X, N_Y};
    load_text("[device default]\nstick_taunts = on\n[device ps5]\nstick_taunts = off\n");
    CHECK(cfg.def.stick_taunts == 1 && cfg.dev[0].stick_taunts == 0, "stick_taunts parsed per section");
    load_text("");
    Dev d = make_dev("g", "", "", "Xbox", "xboxone");
    dev_configure(&d, labels);
    Raw raw = {0, {32767, 0, 0, 0, 0, 0}};
    PadState o;
    dev_state(&d, &raw, &o);
    CHECK(d.stick_taunts == 0 && o.lx == 32767 && !(o.buttons >> N_RIGHT & 1), "off by default: the stick is the stick");
    load_text("[device default]\nstick_taunts = on\n");
    Dev e = make_dev("g", "", "", "Xbox", "xboxone");
    dev_configure(&e, labels);
    dev_state(&e, &raw, &o);
    CHECK(e.stick_taunts == 1 && (o.buttons >> N_RIGHT & 1) && o.lx == 0, "stick right: right taunt, stick still");
    raw.axis[RA_LEFTX] = 0; raw.axis[RA_LEFTY] = -32767;   /* (the raw y is down-positive: up is negative) */
    dev_state(&e, &raw, &o);
    CHECK((o.buttons >> N_UP & 1) && !(o.buttons >> N_DOWN & 1) && o.ly == 0, "stick up: up taunt");
    raw.axis[RA_LEFTY] = 32767;
    dev_state(&e, &raw, &o);
    CHECK((o.buttons >> N_DOWN & 1) && !(o.buttons >> N_UP & 1), "stick down: down taunt");
    raw.axis[RA_LEFTX] = -32767; raw.axis[RA_LEFTY] = 0;
    dev_state(&e, &raw, &o);
    CHECK((o.buttons >> N_LEFT & 1), "stick left: left taunt");
    raw.axis[RA_LEFTX] = 10000;
    dev_state(&e, &raw, &o);
    CHECK(!(o.buttons & (1ull << N_RIGHT | 1ull << N_LEFT | 1ull << N_UP | 1ull << N_DOWN)), "a light push is no taunt");
    load_text("[device default]\nstick_taunts = on\ndpad_moves = on\n");
    Dev f = make_dev("g", "", "", "Xbox", "xboxone");
    dev_configure(&f, labels);
    Raw both = {1u << RB_DPAD_LEFT, {0, -32767, 0, 0, 0, 0}};
    dev_state(&f, &both, &o);
    CHECK((o.buttons >> N_UP & 1) && o.lx == -32767 && o.ly == 0, "together: the stick taunts, the D-pad walks");
}

/* The adapter's pipes found from its descriptors, not assumed (official 0x81/0x02, GC Pocket+ 0x82/0x01). */
static void test_pipes(void) {
    UCHAR in, out; USHORT len;
    { UCHAR id[] = {0x81, 0x02}, ty[] = {3, 3}; USHORT sz[] = {37, 6};
      padusb_pick_pipes(id, ty, sz, 2, &in, &out, &len);
      CHECK(in == 0x81 && out == 0x02 && len == 37, "official: in 0x%02x out 0x%02x len %u", in, out, len); }
    { UCHAR id[] = {0x01, 0x82}, ty[] = {3, 3}; USHORT sz[] = {64, 64};
      padusb_pick_pipes(id, ty, sz, 2, &in, &out, &len);
      CHECK(in == 0x82 && out == 0x01 && len == 64, "0x82/0x01 in either order: in 0x%02x out 0x%02x len %u", in, out, len); }
    { UCHAR id[] = {0x83}, ty[] = {3}; USHORT sz[] = {512};
      padusb_pick_pipes(id, ty, sz, 1, &in, &out, &len);
      CHECK(in == 0x83 && out == 0 && len == 37, "input only: in 0x%02x out 0x%02x len %u", in, out, len); }
    { UCHAR id[] = {0x84, 0x05, 0x81, 0x02}, ty[] = {2, 2, 3, 3}; USHORT sz[] = {64, 64, 37, 5};
      padusb_pick_pipes(id, ty, sz, 4, &in, &out, &len);
      CHECK(in == 0x81 && out == 0x02, "interrupt wins over bulk: in 0x%02x out 0x%02x", in, out); }
    padusb_pick_pipes(NULL, NULL, NULL, 0, &in, &out, &len);
    CHECK(!in && !out, "no pipes: nothing found");
}

/* Issue #320: a pad named with a '#' ("XInput Controller #1"), whose section the comment rule cut at the '#'; and the
 * sections that name a pad layered, type < name < GUID, each changing only what it has. */
static void test_device_sections(void) {
    load_text("[players]\n1 = XInput Controller #1\n"
              "[device default]\ndpad_moves = off\nstick_taunts = off\n"
              "[device XInput  Controller #1]   ; written by the menu\nstick_taunts = on\ndpad_moves = on\nA = leftshoulder\nB = leftshoulder\n");
    CHECK(!strcmp(cfg.pin[0], "XInput Controller #1"), "pin with a '#' kept whole: '%s'", cfg.pin[0]);
    CHECK(cfg.ndev == 1 && !strcmp(cfg.dev[0].match, "XInput Controller #1"), "section name with a '#': '%s'", cfg.ndev ? cfg.dev[0].match : "");
    Dev d = make_dev("0300fa67c82d00000631000014017801", "", "", "XInput Controller #1", "xboxone");
    int xbox_labels[4] = {N_A, N_B, N_X, N_Y};
    dev_configure(&d, xbox_labels);
    CHECK(!strcmp(d.section, "XInput Controller #1"), "the pad takes its section: '%s'", d.section);
    CHECK(d.dpad_moves == 1 && d.stick_taunts == 1, "dpad_moves and stick_taunts from the pad's section");
    CHECK(press(&d, 1u << RB_LEFT_SHOULDER, 0, 0) == (1ull << N_A | 1ull << N_B | 1ull << N_L), "A = leftshoulder, B = leftshoulder");
    CHECK(press(&d, 1u << RB_EAST, 0, 0) == 0, "the right face button no longer A");
    CHECK(dev_matches(&d, cfg.pin[0]), "[players] pin matches the pad");

    load_text("[device xboxone]\nA = south\nrumble = 50\n[device XInput Controller #1]\nrumble = 70\nB = north\n"
              "[device 0300fa67c82d00000631000014017801]\nX = west\ndeadzone = 20\n");
    dev_configure(&d, xbox_labels);
    CHECK(!strcmp(d.section, "0300fa67c82d00000631000014017801"), "the most exact section is the GUID's: '%s'", d.section);
    CHECK(press(&d, 1u << RB_SOUTH, 0, 0) == 1ull << N_A, "type's remap kept under the name's and GUID's");
    CHECK(press(&d, 1u << RB_NORTH, 0, 0) == 1ull << N_B, "name's remap kept under the GUID's");
    CHECK(press(&d, 1u << RB_WEST, 0, 0) & 1ull << N_X, "GUID's remap (west presses X too)");
    CHECK(d.rumble == 70 && d.deadzone == 20, "rumble from the name's, deadzone from the GUID's (%d, %d)", d.rumble, d.deadzone);
    Dev two = make_dev("0300fa67c82d00000631000014017801", "", "", "XInput Controller #2", "xboxone");
    dev_configure(&two, xbox_labels);
    CHECK((press(&two, 1u << RB_WEST, 0, 0) & 1ull << N_X) && two.rumble == 50, "the same model on another port: GUID's and type's");
    CHECK(d.deadzone_r == -1 && d.outer_r == -1, "no deadzone_right / outer_zone_right: the right stick as the left (%d, %d)", d.deadzone_r, d.outer_r);
    load_text("[device 0300fa67c82d00000631000014017801]\ndeadzone = 0\ndeadzone_right = 30\nouter_zone_right = 80\n");
    dev_configure(&d, xbox_labels);
    CHECK(d.deadzone == 0 && d.deadzone_r == 30 && d.outer_r == 80, "the right stick's own dead zone and outer zone (%d, %d, %d)", d.deadzone, d.deadzone_r, d.outer_r);
    /* outer_zone in a [device]: above 1 this file's percent, 1 or less ssbu-recomp's fraction (the stick page writes the first) */
    static const struct { const char *line; int outer; } ZONES[] = {{"80", 80}, {"100", 100}, {"0.95", 95}, {"1", 100}, {"1.0", 100}, {"0", 100}, {"x", 100}};
    for (int i = 0; i < (int)(sizeof ZONES / sizeof *ZONES); i++) {
        char ini[96];
        snprintf(ini, sizeof ini, "[device 0300fa67c82d00000631000014017801]\nouter_zone = %s\n", ZONES[i].line);
        load_text(ini);
        dev_configure(&d, xbox_labels);
        CHECK(d.outer == ZONES[i].outer && d.outer_r == -1, "outer_zone = %s of the pad's own: %d (%d expected)", ZONES[i].line, d.outer, ZONES[i].outer);
    }
    load_text("[device 0300fa67c82d00000631000014017801]\ndeadzone = 0\ndeadzone_right = 30\nouter_zone_right = 80\n");
    dev_configure(&d, xbox_labels);
    {
        Raw rr = {0, {0, 0, 0, 0, 0, 0}};
        PadState so;
        rr.axis[RA_LEFTX] = rr.axis[RA_RIGHTX] = 32767 / 5;   /* (both sticks a fifth of the way right) */
        dev_state(&d, &rr, &so);
        CHECK(so.lx > 0 && so.rx == 0, "a fifth of the way: the left stick moves, the right one is inside its 30%% dead zone (%d, %d)", so.lx, so.rx);
    }
}

/* A GameCube adapter in PC mode (GUID vendor 0x0079): the stick's travel taken as 100 counts (C-stick 87), then the console's 56 / 44. */
static void test_gc_pcmode(void) {
    load_text("");
    cfg.gc_switch = 1;   /* (load_text starts from zeros; the file's default is 1) */
    Dev pc = make_dev("03004271790000004418000000016800", "", "", "Nintendo GameCube Controller", "gamecube");
    dev_configure(&pc, NULL);
    CHECK(dev_gc_pcmode(&pc), "the Mayflash GUID is a PC mode adapter");
    Raw raw = {0, {0, 0, 0, 0, 0, 0}};
    PadState o;
    dev_state(&pc, &raw, &o);
    CHECK(o.lx == 0 && o.ly == 0 && o.rx == 0 && o.ry == 0, "rest: no dead zone needed");
    raw.axis[RA_LEFTX] = 129;   /* (byte 128 at rest, in SDL's terms) */
    dev_state(&pc, &raw, &o);
    CHECK(o.lx == 0, "half a count is no count: %d", o.lx);
    raw.axis[RA_LEFTX] = 32767; raw.axis[RA_LEFTY] = 0;
    dev_state(&pc, &raw, &o);
    CHECK(o.lx == 32767 && o.ly == 0, "full tilt right: %d %d", o.lx, o.ly);
    raw.axis[RA_LEFTX] = 32767 * 56 / 100;   /* 56 counts of 100: the console's full scale */
    dev_state(&pc, &raw, &o);
    CHECK(o.lx >= 32700 && o.lx <= 32767, "56 of 100 counts is full: %d", o.lx);
    raw.axis[RA_LEFTX] = 32767 * 28 / 100;   /* 28 counts: half way, on the console's grid */
    dev_state(&pc, &raw, &o);
    CHECK(o.lx == 28 * 32767L / 56, "28 counts: %d", o.lx);
    raw.axis[RA_LEFTX] = 0; raw.axis[RA_RIGHTX] = 32767 * 44 / 87;
    dev_state(&pc, &raw, &o);
    CHECK(o.rx >= 32700 && o.rx <= 32767 && o.lx == 0, "the C-stick: 44 of 87 counts is full: %d", o.rx);
    raw.axis[RA_RIGHTX] = 32767; raw.axis[RA_RIGHTY] = -32767;
    dev_state(&pc, &raw, &o);
    CHECK(o.rx * (long)o.rx + o.ry * (long)o.ry <= 32767L * 32767L + 40000, "inside the circle: %d %d", o.rx, o.ry);
    raw.axis[RA_LEFTX] = -32768; raw.axis[RA_LEFTY] = 0; raw.axis[RA_RIGHTX] = 0; raw.axis[RA_RIGHTY] = 0;
    dev_state(&pc, &raw, &o);
    CHECK(o.lx == -32767 && o.ly == 0, "full tilt left (SDL's -32768): %d %d", o.lx, o.ly);
    raw.axis[RA_LEFTX] = 0; raw.axis[RA_LEFTY] = 32767 * 28 / 100;   /* SDL's y grows downwards: the game's grows upwards */
    dev_state(&pc, &raw, &o);
    CHECK(o.ly == -(28 * 32767L / 56) && o.lx == 0, "left stick down: %d", o.ly);
    raw.axis[RA_LEFTY] = 0; raw.axis[RA_RIGHTY] = -32767 * 22 / 87;
    dev_state(&pc, &raw, &o);
    CHECK(o.ry == (long)(22 * 32767L / 44) && o.rx == 0, "C-stick up, 22 counts of 44: %d", o.ry);
    Dev other = make_dev("03004271790000000600000000016800", "", "", "Generic pad", "gamecube");   /* (0079:0006, not an adapter) */
    CHECK(!dev_gc_pcmode(&other), "another 0079 pad is not taken for the adapter");
    PadInfo info;
    dev_info(&pc, &raw, &info);
    CHECK(info.pc_mode && info.pc_scaled, "the menu knows: %d %d", info.pc_mode, info.pc_scaled);
    pc.invert = 1;   /* (leftx) */
    raw.axis[RA_LEFTX] = 32767 * 28 / 100; raw.axis[RA_RIGHTY] = 0;
    dev_state(&pc, &raw, &o);
    CHECK(o.lx == -(28 * 32767L / 56), "invert applies before the scaling: %d", o.lx);
    pc.invert = 0;
    load_text("[device default]\ndeadzone = 10\nouter_zone = 98\n");
    cfg.gc_switch = 1;
    dev_configure(&pc, NULL);
    dev_state(&pc, &raw, &o);
    CHECK(o.lx != 28 * 32767L / 56, "a zone set in [device default] is the player's choice: %d", o.lx);
    dev_info(&pc, &raw, &info);
    CHECK(info.pc_mode && !info.pc_scaled, "and the menu knows it is not scaled");
    load_text("[device default]\nouter_zone = 90\n");
    cfg.gc_switch = 1;
    dev_configure(&pc, NULL);
    dev_state(&pc, &raw, &o);
    CHECK(o.lx != 28 * 32767L / 56, "an outer zone alone is a choice too: %d", o.lx);
    load_text("[general]\ngc_switch = 0\n");
    cfg.def.outer = -1;
    dev_configure(&pc, NULL);
    raw.axis[RA_LEFTX] = 32767 * 28 / 100; raw.axis[RA_RIGHTX] = raw.axis[RA_RIGHTY] = 0;
    dev_state(&pc, &raw, &o);
    CHECK(o.lx != 28 * 32767L / 56, "gc_switch = 0: the earlier scaling: %d", o.lx);
    load_text("[device default]\ndeadzone_right = 12\n");
    cfg.gc_switch = 1; cfg.def.outer = -1;
    dev_configure(&pc, NULL);
    raw.axis[RA_LEFTX] = 32767 * 28 / 100; raw.axis[RA_RIGHTX] = raw.axis[RA_RIGHTY] = 0;
    dev_state(&pc, &raw, &o);
    CHECK(o.lx != 28 * 32767L / 56, "a right stick zone the player set: the earlier way too: %d", o.lx);
    dev_info(&pc, &raw, &info);
    CHECK(info.pc_mode && !info.pc_scaled, "and the menu knows it is not scaled");
    load_text("[device gamecube]\ndeadzone = 5\n");
    cfg.gc_switch = 1; cfg.def.outer = -1;
    dev_configure(&pc, NULL);
    dev_state(&pc, &raw, &o);
    CHECK(o.lx != 28 * 32767L / 56, "a dead zone the player set: the earlier way: %d", o.lx);
    Dev nin = make_dev("030000007e0500003703000000016800", "", "", "Nintendo GameCube Controller", "gamecube");
    CHECK(!dev_gc_pcmode(&nin), "Nintendo's own adapter is not a PC mode adapter");
}

/* One stick rolled around its edge: reach left, right, up, down from a centre, read every 10 ms. */
static void roll(Dev *d, ULONGLONG *t, int k, int cx, int cy, int l, int r, int u, int dn, double part) {
    for (int i = 0; i <= 128 * part; i++) {
        double a = i * 6.283185307179586 / 128, x = cos(a), y = sin(a);
        Raw raw = {0};
        raw.axis[k * 2] = cx + (i32)(x * (x < 0 ? l : r));
        raw.axis[k * 2 + 1] = cy + (i32)(y * (y < 0 ? u : dn));
        cal_measure(d, &raw, *t += 10);
    }
}

static void test_calibration(void) {
    int labels[4] = {N_A, N_B, N_X, N_Y};
    PadState o;
    load_text("[device g]\nleft_calibration = 2000, -1000, 24000, 28000, 26000, 30000\nright_calibration = 1, 2, 3\n");
    Dev d = make_dev("g", "", "", "Xbox", "xboxone");
    dev_configure(&d, labels);
    CHECK(d.has_cal[0] && !d.has_cal[1], "a whole line is taken, half a one is not");
    static const struct { i32 x, y, lx, ly; } AT[] = {{2000, -1000, 0, 0}, {30000, -1000, 32767, 0}, {-22000, -1000, -32767, 0},
        {2000, -27000, 0, 32767}, {2000, 29000, 0, -32767}, {16000, -1000, 16384, 0}};
    for (u32 i = 0; i < sizeof AT / sizeof *AT; i++) {
        Raw raw = {0, {AT[i].x, AT[i].y, 5000, 0, 0, 0}};
        dev_state(&d, &raw, &o);
        CHECK(abs(o.lx - AT[i].lx) < 2 && abs(o.ly - AT[i].ly) < 2, "calibrated %d / %d: %d / %d", AT[i].x, AT[i].y, o.lx, o.ly);
        CHECK(o.rx == 5000, "the other stick is as it was: %d", o.rx);
    }
    Raw corner = {0, {32767, -32768, 0, 0, 0, 0}};
    dev_state(&d, &corner, &o);
    CHECK(hypot(o.lx, o.ly) < 32769, "past the edge stays in the circle");
    /* measured: a stick that rests off centre and stops short, then written back gives the whole range */
    Dev m = make_dev("g", "", "", "Xbox", "xboxone");
    ULONGLONG t = 1000;
    Raw held = {0, {30000, 0, 0, 0, 0, 0}}, rest = {0, {1500, -900, 300, 200, 0, 0}};
    m.cal_ask = 1;
    for (int i = 0; i < 300; i++) cal_measure(&m, &held, t += 10);
    CHECK(m.cal_run.phase == PAD_CAL_CENTRE, "a held stick is not a centre");
    for (int i = 0; i < 99; i++) cal_measure(&m, &rest, t += 10);
    CHECK(m.cal_run.phase == PAD_CAL_CENTRE, "not yet a second");
    for (int i = 0; i < 5; i++) cal_measure(&m, &rest, t += 10);
    CHECK(m.cal_run.phase == PAD_CAL_REACH && m.cal_run.cal[0][0] == 1500 && m.cal_run.cal[0][1] == -900 && m.cal_run.cal[1][0] == 300, "the centre");
    roll(&m, &t, 0, 1500, -900, 12000, 13000, 12000, 13000, 0.5);
    CHECK(m.cal_run.turn[0] != PAD_CAL_FULL, "half a turn is not all of it");
    roll(&m, &t, 0, 1500, -900, 25000, 27000, 24000, 29000, 1);
    CHECK(m.cal_run.turn[0] == PAD_CAL_FULL && !m.cal_run.turn[1], "the left stick all the way around, the right not touched: %x %x", m.cal_run.turn[0], m.cal_run.turn[1]);
    const i32 *c = m.cal_run.cal[0];
    CHECK(abs(c[2] - 25000) < 2 && abs(c[3] - 27000) < 2 && abs(c[4] - 24000) < 2 && abs(c[5] - 29000) < 2, "the reach: %d %d %d %d", c[2], c[3], c[4], c[5]);
    m.cal_ask = -1;
    cal_measure(&m, &rest, t += 10);
    CHECK(m.cal_run.phase == PAD_CAL_OFF, "stopped");
    /* two pads with one GUID: the one named by its serial number has its own, "none" included */
    load_text("[device g]\nleft_calibration = 0, 0, 20000, 20000, 20000, 20000\n[device serial:B]\nleft_calibration = none\n[device serial:C]\nleft_calibration = 0, 0, 10000, 10000, 10000, 10000\n");
    Dev a = make_dev("g", "A", "", "Xbox", "xboxone"), b = make_dev("g", "B", "", "Xbox", "xboxone"), e = make_dev("g", "C", "", "Xbox", "xboxone");
    dev_configure(&a, labels); dev_configure(&b, labels); dev_configure(&e, labels);
    CHECK(a.has_cal[0] && a.cal[0][2] == 20000 && !b.has_cal[0] && e.has_cal[0] && e.cal[0][2] == 10000, "each unit its own calibration");
    CHECK(!*a.cal_unit && !strcmp(b.cal_unit, "serial:B") && !strcmp(b.section, "g"), "other settings stay in the GUID's section");
    /* a GameCube adapter in Wii U mode measures itself */
    load_text("[device g]\nleft_calibration = 0, 0, 10000, 10000, 10000, 10000\n");
    Dev u = make_dev("g", "", "", "Adapter", "gamecube");
    u.usb = 1;
    dev_configure(&u, labels);
    Raw five = {0, {5000, 0, 0, 0, 0, 0}};
    u.deadzone = 0; u.outer = 100;
    dev_state(&u, &five, &o);
    CHECK(o.lx == 5000, "no calibration of ours on it: %d", o.lx);
    /* the launcher's own Calibrate had measured the same short stick as a range: it is not shortened twice */
    load_text("[device g]\ndeadzone = 0\nouter_zone = 80\nleft_calibration = 0, 0, 26000, 26000, 26000, 26000\n");
    Dev w = make_dev("g", "", "", "Xbox", "xboxone");
    dev_configure(&w, labels);
    Raw half = {0, {13000, 0, 13000, 0, 0, 0}};
    dev_state(&w, &half, &o);
    CHECK(abs(o.lx - 16384) < 2, "half of a calibrated stick is half: %d", o.lx);
    CHECK(o.rx > 16000 && o.rx < 16500, "the range still holds for the stick without a calibration: %d", o.rx);
}

int main(void) {
    _putenv("SSBU_GC_SWITCH=");   /* (the file decides here, not an environment this was started in) */
    test_keyboard();
    test_leverless();
    test_config();
    test_mapping();
    test_gamecube();
    test_gc_pcmode();
    padusb_set_switch(0);   /* the two below test the earlier (calibrating) scaling; test_axes_switch the console's */
    test_usb();
    test_pipes();
    test_axes();
    padusb_set_switch(1);
    test_axes_switch();
    test_blank_first_report();
    test_sticks();
    test_slots();
    test_unit_pins();
    test_rumble();
    test_dpad_moves();
    test_stick_taunts();
    test_calibration();
    test_device_sections();
    printf("%d of %d checks passed\n", checks - failures, checks);
    return failures != 0;
}
