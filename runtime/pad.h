/* Controllers for nn::hid (hle_pad.c): up to eight players' pads, read on an input thread.
 *
 * Slot n is npad id n (player n + 1). A slot's state is in the console's terms: NpadButton bits
 * A..DOWN (0-15) and sticks with +y up, inside a circle of radius 32767. A GameCube-style slot
 * (gc) also has its analog L and R triggers, 0..32767; the game makes L and R out of those. */
#pragma once
#include "host.h"

enum { PAD_SLOTS = 8 };

typedef struct PadState {
    u32 connected;            /* a device drives this slot */
    u32 gc;                   /* plays as a GameCube controller, not a Pro Controller */
    u64 buttons;
    i32 lx, ly, rx, ry;
    i32 lt, rt;               /* (gc) the analog L and R triggers */
} PadState;

void pad_start(void);                                     /* once; the first hid call does it */
void pad_power_off(void);                                 /* the game closing: Switch 1 controllers on Bluetooth disconnect and sleep */
int pad_get(u32 slot, PadState *out);                     /* returns out->connected */
int pad_keyboard_slot(void);                              /* the keyboard's slot, or -1 */
/* The keyboard's keys (controllers.ini [keyboard]): binding i is console button i (0-15, NpadButton
 * bits), a stick direction (16-23: LSTICK_LEFT, _UP, _RIGHT, _DOWN, then RSTICK's) or a modifier (24 WALK; with
 * movement = leverless 24 MODX and 25 MODY), each with up to PAD_KEY_MAX keys as Windows virtual-key codes.
 * Leverless has keys of its own ([leverless]); the pad_key_* functions are about the set in use.
 * pad_keyboard_state reads them with down(vk). */
enum { PAD_KEYS = 26, PAD_KEY_MAX = 4 };   /* (24: WALK, held to push the left stick part way, or MODX; 25: MODY) */
enum { PAD_MOVE_FULL, PAD_MOVE_SSF2, PAD_MOVE_LEVERLESS, PAD_MOVES };
int pad_keyboard_movement(void);                          /* PAD_MOVE_*: [keyboard] movement, or SSBU_KEYBOARD_MOVEMENT */
const char *pad_movement_name(int movement);              /* "full", "ssf2", "leverless": as controllers.ini has it */
const char *pad_key_section(void);                        /* the section the keys in use are in: "keyboard" or "leverless" */
int pad_key_count(void);                                  /* how many bindings that set has */
u64 pad_keyboard_state(int (*down)(int vk), i32 *lx, i32 *ly, i32 *rx, i32 *ry);
u64 pad_keyboard_buttons(int (*down)(int vk));            /* bit i: binding i held; no movement state (menus) */
const char *pad_key_label(int i);                         /* "A", ..., "RSTICK_DOWN", "WALK": the key in that section */
int pad_key_index(const char *label);                     /* the other way round, -1 none */
int pad_key_vks(int i, int vk[PAD_KEY_MAX]);              /* binding i's keys, how many */
void pad_key_names(int i, char *out, int size);           /* "Z", "Left, Num4", "none" */
int pad_key_parse(const char *name);                      /* a key's name: its code, 0 none, -1 no such key */
void pad_key_name(int vk, char *out, int size);
int pad_background(void);                                 /* pads work while the window is not focused */
int pad_rumble_on(void);                                  /* 0: controllers.ini turns every pad's rumble off */
int pad_gc_switch(void);                                  /* 1: GameCube adapter sticks scaled as the console does (controllers.ini gc_switch) */
/* Rumble on one side (1 left, 2 right) of a slot's pad, amplitude 0..1. */
void pad_rumble(u32 slot, int side, float amplitude);
float pad_rumble_value(u32 slot, int side);               /* what was last sent */
/* The game's whole vibration value for one side (0 left, 1 right) of a slot's pad: amplitude low, frequency low,
 * amplitude high, frequency high (nn::hid::VibrationValue). Pads that play HD rumble take it (padble.h). */
void pad_vibration(u32 slot, int side, const float v[4]);
int pad_describe(char *buf, int size);                    /* "1 DualSense, 2 Xbox" for the F2 panel */

/* The settings menu (gpu_menu.c). A pad as it is set up now: its settings in effect (from the
 * [device ...] named in `section`, "" = [device default] only), each console button's controls
 * as controllers.ini names them, and which of its controls are pressed now (bit n = SDL's
 * gamepad button n, and the triggers past half way). */
enum { PAD_RAW_LEFT_TRIGGER_BIT = 30, PAD_RAW_RIGHT_TRIGGER_BIT = 31, PAD_RAW_GUIDE_BIT = 5 };
#define PAD_RAW_LEFT_TRIGGER (1u << PAD_RAW_LEFT_TRIGGER_BIT)
#define PAD_RAW_RIGHT_TRIGGER (1u << PAD_RAW_RIGHT_TRIGGER_BIT)
enum { PAD_CAL_OFF, PAD_CAL_CENTRE, PAD_CAL_REACH, PAD_CAL_N = 6, PAD_CAL_TURNS = 16, PAD_CAL_FULL = (1 << PAD_CAL_TURNS) - 1 };
typedef struct PadInfo {
    int connected, slot, xinput;
    char name[96], type[24], guid[40], section[96];
    char unit[100];            /* its own unit (serial:/path:, else its GUID), the same whether a twin is plugged in or not */
    char pin[100];             /* what [players] names it: its GUID, or serial:<serial> / path:<hash> when another pad has the same GUID */
    int layout, deadzone, rumble, trigger;    /* layout 0 positional, 1 labels */
    int stick_taunts;                         /* the left stick's directions press the D-pad's buttons */
    int dpad_moves;                           /* the D-pad drives the left stick */
    char map[16][40];
    u32 raw;
    int dz_default;            /* its dead zone is the unchosen default (a GameCube adapter in 1:1 mode uses none then) */
    int pc_mode;               /* a GameCube adapter in PC mode (read by SDL): gc_switch estimates the console's sticks for it */
    int pc_scaled;             /* ... and it does so now (no dead zone or outer zone of the player's own) */
    int gc;                    /* it plays as a GameCube controller (its L / R press point is the game's own)*/
    int usb_port;              /* the GameCube-adapter port it is read over (0-3), -1 not one */
    i32 axis[6];               /* the device's own stick/trigger values, as last read (lx, ly, rx, ry, lt, rt) */
    i32 axis_lo[6], axis_hi[6];   /* the lowest and highest each has been since plugged in or reset */
    int calibrated;            /* bit 0 the left stick, bit 1 the right: a calibration of the player's is in effect */
    char cal_section[104];     /* the [device ...] name its calibration belongs in */
    int cal_phase;             /* PAD_CAL_*: a calibration being measured (pad_cal_start) */
    u32 cal_turn[2];           /* (PAD_CAL_REACH) the directions each stick has been pushed all the way in: bit 0 right, then clockwise */
    i32 cal[2][PAD_CAL_N];     /* (PAD_CAL_REACH) what is measured so far, as controllers.ini's left_calibration has it */
} PadInfo;
int pad_info(u32 slot, PadInfo *out);                     /* returns out->connected */
void pad_reset_axes(u32 slot);                            /* axis_lo/hi start over from the next read */
/* Measures a pad's sticks (not a GameCube adapter's in Wii U mode, padusb_recalibrate): their centre once both have been
 * still for a second, then how far each goes while it is rolled around its edge. PadInfo's cal_* follow it; nothing is
 * changed by it: whoever asked writes the result to controllers.ini. */
void pad_cal_start(u32 slot);
void pad_cal_stop(u32 slot);
const char *pad_raw_name(int bit);                        /* "south", ..., "lefttrigger" */
const char *pad_button_name(int npad);                    /* "A", ..., "DOWN" */
const char *pad_ini_path(void);
void pad_reload(void);                                    /* controllers.ini read again, pads set up again (soon) */
int menu_blocks_input(void);                              /* (gpu_menu.c) the menu is open: the game sees no input */
void pad_input_gate_set(int on);                          /* (hle_hid.c) hold the game's own input while shaders prepare */
