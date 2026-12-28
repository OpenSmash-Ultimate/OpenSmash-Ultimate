/* Controllers for nn::hid: every pad SDL3 can see, on eight player slots (pad.h).
 *
 * SDL3.dll is loaded at run time from the exe's own folder; without it (or with
 * SSBU_PAD_BACKEND=xinput) XInput pads 0-3 are players 1-4. An input thread owns the devices:
 * every SDL call is made on it (it is SDL's "main thread": SDL's video is never started), and
 * every millisecond it reads each pad into its slot's copy. Guest threads only read the copies.
 *
 * Slots: a new pad takes the lowest free player; a pad that comes back gets its player back
 * (same GUID and serial number, else the same device path, else the first free player such a
 * pad had); [players] in controllers.ini keeps a player for one pad.
 *
 * controllers.ini (SSBU_CONTROLLERS=<file>, else config/controllers.ini: config_folder.h) says how pads
 * become players; it is written with the defaults and their documentation when it does not exist.
 * ssbu-recomp's controllers.ini reads as one too (see below).
 *
 * GameCube controllers (on Nintendo's adapter or one in its "Wii U" mode, which SDL3 reads with its
 * own driver, or any pad SDL names a GameCube controller) play as the console's GameCube controllers:
 * the game then uses its GameCube controls, as with a GameCube adapter on a Switch. Their buttons go
 * by their letters; Z is the console's ZR, and L and R are the analog triggers, which the game reads
 * itself (a GameCube npad's state carries both). style = gamecube makes any pad play as one.
 *
 * Linux: the program links SDL2 (SSBU_HAVE_SDL2), started by the window (linux/window.c), and
 * the input thread reads its game controllers the same way; there is no XInput.
 *
 * macOS: the program links SDL3 (SDL3.framework, in the app's Frameworks). The window starts
 * SDL's video on the main thread (macos/window.m); the input thread here starts its gamepads and
 * makes every call to them, as on Windows - it must: SDL's IOKit pads hang on the run loop of the
 * thread that started them, which only that thread runs (in SDL_UpdateGamepads). The pads of
 * GameController.framework (Xbox and MFi pads over Bluetooth) come and go through notifications
 * on the main thread, whose event loop runs for good. No XInput either.
 *
 * Switch 2 controllers over Bluetooth (the Pro Controller 2 and Joy-Con 2s, which SDL reads over USB only) come from
 * hle_padble.c on Windows, as ports like the USB GameCube ones (ble_poll), with HD rumble from the game's own values
 * (pad_vibration). [general] switch2_bluetooth = 1 turns it on (0, the default, leaves Bluetooth alone). */
#define _CRT_SECURE_NO_WARNINGS
#include <ctype.h>
#include <math.h>
#include <stdio.h>

#include "config_folder.h"
#include "pad.h"
#include "padusb.h"
#include "padble.h"
#include "settings.h"
#ifdef SSBU_HAVE_SDL3
#include <SDL3/SDL_init.h>
#include <SDL3/SDL_gamepad.h>
#include <SDL3/SDL_hints.h>
#include <SDL3/SDL_guid.h>
#include <SDL3/SDL_error.h>
#include <SDL3/SDL_version.h>
#include <SDL3/SDL_hidapi.h>
#elif defined SSBU_HAVE_SDL2
#include <SDL.h>
#include <dlfcn.h>
#endif

/* The pad's own controls, numbered as SDL3 numbers its gamepad buttons (a stable ABI). */
enum {
    RB_SOUTH, RB_EAST, RB_WEST, RB_NORTH, RB_BACK, RB_GUIDE, RB_START, RB_LEFT_STICK, RB_RIGHT_STICK,
    RB_LEFT_SHOULDER, RB_RIGHT_SHOULDER, RB_DPAD_UP, RB_DPAD_DOWN, RB_DPAD_LEFT, RB_DPAD_RIGHT, RB_MISC1,
    RB_RIGHT_PADDLE1, RB_LEFT_PADDLE1, RB_RIGHT_PADDLE2, RB_LEFT_PADDLE2, RB_TOUCHPAD, RB_MISC2, RB_MISC3, RB_MISC4, RB_COUNT = 26
};
enum { RA_LEFTX, RA_LEFTY, RA_RIGHTX, RA_RIGHTY, RA_LEFT_TRIGGER, RA_RIGHT_TRIGGER, RA_COUNT };
#ifdef SSBU_HAVE_SDL3
_Static_assert(RB_SOUTH == SDL_GAMEPAD_BUTTON_SOUTH && RB_TOUCHPAD == SDL_GAMEPAD_BUTTON_TOUCHPAD &&
               RB_MISC3 == SDL_GAMEPAD_BUTTON_MISC3 && RB_MISC4 == SDL_GAMEPAD_BUTTON_MISC4 &&
               RB_COUNT == SDL_GAMEPAD_BUTTON_COUNT && RA_RIGHT_TRIGGER == SDL_GAMEPAD_AXIS_RIGHT_TRIGGER, "SDL numbering");
#elif defined SSBU_HAVE_SDL2   /* (SDL2's numbering is SDL3's up to the touchpad; A is the bottom button) */
_Static_assert(RB_SOUTH == SDL_CONTROLLER_BUTTON_A && RB_RIGHT_PADDLE1 == SDL_CONTROLLER_BUTTON_PADDLE1 &&
               RB_TOUCHPAD == SDL_CONTROLLER_BUTTON_TOUCHPAD && RA_RIGHT_TRIGGER == SDL_CONTROLLER_AXIS_TRIGGERRIGHT, "SDL numbering");
#endif
static const char *const RAW_BUTTON_NAMES[RB_COUNT] = {
    "south", "east", "west", "north", "back", "guide", "start", "leftstick", "rightstick", "leftshoulder",
    "rightshoulder", "dpup", "dpdown", "dpleft", "dpright", "misc1", "rightpaddle1", "leftpaddle1", "rightpaddle2",
    "leftpaddle2", "touchpad", "misc2", "misc3", "misc4", "misc5", "misc6"};
/* The console's buttons, as nn::hid::NpadButton bits 0-15. */
static const char *const NPAD_BUTTON_NAMES[16] = {"A", "B", "X", "Y", "LSTICK", "RSTICK", "L", "R", "ZL", "ZR",
                                                   "PLUS", "MINUS", "LEFT", "UP", "RIGHT", "DOWN"};
enum { N_A, N_B, N_X, N_Y, N_LSTICK, N_RSTICK, N_L, N_R, N_ZL, N_ZR, N_PLUS, N_MINUS, N_LEFT, N_UP, N_RIGHT, N_DOWN };

/* What one pad reports: buttons by RB_* bit; axes as SDL gives them (sticks -32768..32767 with +y
 * DOWN, triggers 0..32767). */
typedef struct Raw { u32 buttons; i32 axis[RA_COUNT]; } Raw;

enum { SRC_NONE, SRC_BUTTON, SRC_TRIGGER };
typedef struct Source { u8 kind, index; } Source;
enum { MAXSRC = 4 };
typedef struct Mapping { Source src[16][MAXSRC]; u8 n[16]; } Mapping;

/* ---- configuration ----------------------------------------------------------------- */
typedef struct DevCfg {
    char match[96];               /* GUID, name or type of the pad ("" = [device default]) */
    int layout;                   /* -1 unset, 0 positional, 1 labels */
    int style;                    /* -1 unset, 0 auto, 1 pro, 2 gamecube */
    int deadzone, rumble, trigger;   /* percent; -1 unset */
    int outer;                    /* percent of the stick's travel that already counts as fully pushed; -1 unset */
    int deadzone_r, outer_r;      /* the right stick's own (deadzone_right / outer_zone_right); -1 unset: as the left's */
    int invert;                   /* the stick axes turned round: 1 LX, 2 LY, 4 RX, 8 RY; -1 unset */
    int stick_taunts;             /* the left stick's four directions press the D-pad buttons (taunts); -1 unset */
    int dpad_moves;               /* the D-pad drives the left stick (and no longer presses its own buttons); -1 unset */
    Source map[16][MAXSRC]; u8 nmap[16], has_map[16];
    i32 cal[2][PAD_CAL_N];        /* left_calibration, right_calibration (cal_apply) */
    signed char has_cal[2];       /* 0 unset, 1 set, -1 none */
} DevCfg;
enum { CAL_OFF_CENTRE = 12000, CAL_REACH_LEAST = 9000, CAL_STILL = 3000 };   /* (a calibration's limits, of 32767) */

enum { KB_KEYBOARD, KB_LEVERLESS, KB_SETS };   /* the keyboard's sets of keys: KB_SECTIONS */

static struct {
    int keyboard_slot;            /* -1: no keyboard */
    int background;
    int rumble;                   /* 0: no pad rumbles ([general] rumble) */
    int gc_switch;                /* 1: the GameCube adapter's sticks as the console scales them ([general] gc_switch) */
    int switch1;                  /* Switch 1 controllers paired over Bluetooth by the game: 0 off, 1 on, 2 on and every device found logged ([general] switch1_bluetooth) */
    int switch2;                  /* Switch 2 controllers over Bluetooth: 0 off, 1 on, 2 on and every advertising device logged ([general] switch2_bluetooth) */
    char pin[PAD_SLOTS][96];
    char ignore[16][96];          /* [general] ignore = <GUID, name or type>: pads never used */
    int nignore;
    DevCfg def, dev[32];
    int ndev;
    int kb[KB_SETS][PAD_KEYS][PAD_KEY_MAX], nkb[KB_SETS][PAD_KEYS];   /* [keyboard], [leverless]: each binding's keys (virtual-key codes) */
    int kb_movement;              /* [keyboard] movement: PAD_MOVE_* (pad_keyboard_state) */
    int kb_moved;                 /* the file has that line (config_set) */
    char path[MAX_PATH];
} cfg = {.keyboard_slot = 0, .background = 1, .rumble = 1, .gc_switch = 1, .switch2 = 0, .def = {"", -1, -1, -1, -1, -1, -1, -1}};

static void kb_defaults(void);

static void config_defaults(void) {
    char path[MAX_PATH];
    memcpy(path, cfg.path, sizeof path);
    memset(&cfg, 0, sizeof cfg);
    cfg.keyboard_slot = 0;
    cfg.background = 1;
    cfg.rumble = 1;
    cfg.gc_switch = 1;
    cfg.switch1 = 0;   /* (opt-in: its inquiries take the radio's time for a few seconds, outside fights) */
    cfg.switch2 = 0;   /* (opt-in: its active Bluetooth scan runs for good, a cost with no such controller) */
    cfg.def.layout = cfg.def.style = cfg.def.deadzone = cfg.def.rumble = cfg.def.trigger = cfg.def.outer = cfg.def.deadzone_r = cfg.def.outer_r = cfg.def.invert = cfg.def.dpad_moves = cfg.def.stick_taunts = -1;
    memcpy(cfg.path, path, sizeof path);
    kb_defaults();
}

static const char DEFAULT_INI[] =
    "; controllers.ini: how pads become players. Read when the game starts; the settings menu (Esc,\n"
    "; or the pad's Home / PS / Xbox button in the game) changes it too.\n"
    "; Delete this file to get it written again with the defaults. A line starting with ';' is a comment.\n"
    ";\n"
    "; Any controller SDL3 knows works: Xbox, PlayStation, Switch Pro, GameCube (on Nintendo's adapter), and\n"
    "; most others. Each new pad takes the lowest free player; a pad unplugged and plugged back in gets its\n"
    "; player back. The game's log names every pad as it connects, e.g.\n"
    ";   [input] player 2: \"DualSense Wireless Controller\" (ps5, GUID 050000004c050000e60c000000810000)\n"
    "\n"
    "[general]\n"
    "; keyboard_player = 1-8, or 0 for no keyboard. The keyboard adds to that player's pad.\n"
    "keyboard_player = 1\n"
    "; background = 1: pads work while the game's window is not focused. 0: only while it is.\n"
    "background = 1\n"
    "; rumble = 1: controllers rumble (each as strong as its own rumble below). 0: no controller rumbles.\n"
    "rumble = 1\n"
    "; gc_switch = 1: a GameCube adapter's sticks and triggers are scaled as a Switch console does (the same numbers, no dead\n"
    "; zone). 0: the earlier scaling, with a dead zone and a reach that grows to fit the stick. An adapter in PC mode\n"
    "; (Mayflash 0079:1844 and clones) scales each stick itself, so there the sticks are an estimate of the console's.\n"
    "gc_switch = 1\n"
    "; switch2_bluetooth = 1: Switch 2 controllers (Pro Controller 2, Joy-Con 2) over Bluetooth, read by the game itself (Windows):\n"
    ";   hold the controller's Sync button until its lights sweep - no pairing in Windows' settings - and from then on a\n"
    ";   press of any button connects it. Two Joy-Con 2s play as one controller; SL + SR held 3 s on one of them makes\n"
    ";   each its own player (held sideways); L on the left one and R on the right one held 3 s join them again.\n"
    ";   HD rumble plays the game's own vibration. 0 (the default): Bluetooth left alone. 2: also logs every Bluetooth device it sees.\n"
    "switch2_bluetooth = 0\n"
    "; switch1_bluetooth = 1: Switch 1 controllers (Pro Controller, Joy-Con) paired over Bluetooth by the game (Windows): press\n"
    ";   the controller's Sync button outside a fight (the small button on its top, or on a Joy-Con's rail) - no pairing in\n"
    ";   Windows' settings - and from then on a press of any button connects it. While on, the game looks for controllers\n"
    ";   in pairing mode every few seconds outside fights, which can make Bluetooth headphones stutter there.\n"
    ";   0 (the default): Bluetooth left alone. 2: also logs every Bluetooth device it finds.\n"
    ";   Switch 1 Joy-Cons, paired by the game or not, play as Joy-Con 2s do above: two as one controller; SL + SR held\n"
    ";   3 s on one splits them (each held sideways); L on the left one and R on the right one held 3 s join them again.\n"
    "switch1_bluetooth = 0\n"
    "; ignore = <GUID, name or type>: a pad that is never used (one line each), e.g. a wheel or a second driver\n"
    ";          of the same controller.\n"
    "; ignore = 03000000efbe00006d04000000000000\n"
    "\n"
    "[players]\n"
    "; Keep a player for one pad: <player> = <GUID, name or type of the pad>. Other pads leave it free.\n"
    "; 2 = DualSense Wireless Controller\n"
    "; Two pads of one model share a GUID: the Switch player page then writes serial:<serial number> or path:<hash of the USB port>\n"
    "; (the game's log line for each player shows both).\n"
    "\n"
    "[keyboard]\n"
    "; The keyboard's keys (it plays as keyboard_player above, while the game's window is focused; the settings\n"
    "; menu's Controllers > Keyboard keys... changes them too): <console button> = <key>[, <key> ...]\n"
    ";   console buttons: A B X Y L R ZL ZR PLUS MINUS LSTICK RSTICK (the sticks' clicks) UP DOWN LEFT RIGHT (the d-pad)\n"
    ";                    LSTICK_LEFT LSTICK_UP LSTICK_RIGHT LSTICK_DOWN RSTICK_LEFT RSTICK_UP RSTICK_RIGHT RSTICK_DOWN\n"
    ";   keys: a letter or digit, Left Up Right Down Enter Backspace Space Tab Shift Ctrl Alt Esc F1..F12 Num0..Num9,\n"
    ";         0x<Windows virtual-key code>, or none. (Esc opens the settings menu, F1..F8 are the debug and\n"
    ";         rollback keys, Alt+Enter switches full screen: better left alone.)\n"
    "A = Z\n"
    "B = X\n"
    "X = C\n"
    "Y = V\n"
    "L = A\n"
    "R = S\n"
    "ZL = Q\n"
    "ZR = W\n"
    "PLUS = Enter\n"
    "MINUS = Backspace\n"
    "LSTICK = none\n"
    "RSTICK = none\n"
    "UP = none\n"
    "DOWN = none\n"
    "LEFT = none\n"
    "RIGHT = none\n"
    "LSTICK_LEFT = Left\n"
    "LSTICK_UP = Up\n"
    "LSTICK_RIGHT = Right\n"
    "LSTICK_DOWN = Down\n"
    "RSTICK_LEFT = J\n"
    "RSTICK_UP = I\n"
    "RSTICK_RIGHT = L\n"
    "RSTICK_DOWN = K\n"
    "; movement = full (the default): a key on the left stick pushes it fully (a dash, a drop through a platform;\n"
    ";   WALK for part way).\n"
    ";   leverless: plays as a leverless (box) controller, after HayBox's Ultimate mode, on the keys of [leverless]\n"
    ";   below: WASD and one modifier. The other two use the keys above.\n"
    ";   ssf2: the keys move as in Super Smash Flash 2 - a key walks, again quickly dashes, down crouches, again\n"
    ";   quickly drops, A soon after a key is a smash attack, up is a full or short hop.\n"
    "movement = full\n"
    "\n"
    "[leverless]\n"
    "; The keys with movement = leverless; the ones in [keyboard] are not used then. Same names as there, with\n"
    "; MODX and MODY (the modifiers) in place of WALK. More key names: Comma Period Slash Semicolon Quote LBracket\n"
    "; RBracket Backslash Minus Equals Grave.\n"
    ";   Opposite directions: the one pressed last wins, and the first is back when it is let go.\n"
    ";   MODX held: walk, tilts (with A), shield tilt, a crouch that stays on a platform, and angles for an up special\n"
    ";   (with two directions; the right stick's keys change the angle).\n"
    ";   MODY = <key>: HayBox's second modifier too, with a slower walk and steeper angles. MODX's down is then\n"
    ";   HayBox's own (shorter; MODY's down crouches), and both held turn the right stick's keys into the d-pad.\n"
    "A = U\n"
    "B = O\n"
    "X = Space\n"
    "Y = N\n"
    "L = Q\n"
    "R = P\n"
    "ZL = E\n"
    "ZR = Semicolon\n"
    "PLUS = Enter\n"
    "MINUS = Backspace\n"
    "LSTICK = none\n"
    "RSTICK = none\n"
    "UP = Up\n"
    "DOWN = Down\n"
    "LEFT = Left\n"
    "RIGHT = Right\n"
    "LSTICK_LEFT = A\n"
    "LSTICK_UP = W\n"
    "LSTICK_RIGHT = D\n"
    "LSTICK_DOWN = S\n"
    "RSTICK_LEFT = J\n"
    "RSTICK_UP = I\n"
    "RSTICK_RIGHT = L\n"
    "RSTICK_DOWN = K\n"
    "MODX = Shift\n"
    "MODY = none\n"
    "\n"
    "[device default]\n"
    "; layout = positional: buttons by position, as on a Switch pad (the bottom face button is B).\n"
    ";          labels: by the letter printed on the pad (an Xbox pad's A is A). PlayStation pads stay positional.\n"
    "layout = positional\n"
    "; style = auto: GameCube controllers play as GameCube controllers (the game's GameCube controls; buttons\n"
    ";        by their letters, analog L and R), every other pad as a Pro Controller.\n"
    ";        gamecube: play as a GameCube controller (the triggers are L and R, the bumpers Z). pro: Pro Controller.\n"
    "style = auto\n"
    "; deadzone = 0-50, percent of the stick's travel ignored around the centre. 0: only the game's own.\n"
    "deadzone = 0\n"
    "; outer_zone = 50-100, percent of the stick's travel that already counts as fully pushed (worn or small\n"
    ";              sticks that never reach the edge). 100: only the very edge.\n"
    "outer_zone = 100\n"
    "; deadzone_right, outer_zone_right = the same for the right stick alone (left out: as deadzone and outer_zone).\n"
    "; left_calibration, right_calibration = a stick's centre and reach, in a pad's own section: Esc > Controllers >\n"
    ";          Customize controller > Sticks > Calibrate sticks measures and writes them. none: as the pad reports it.\n"
    "; invert = the stick axes turned round, any of lx ly rx ry (or leftx lefty rightx righty; e.g. invert = ry).\n"
    ";          none: as the pad reports them.\n"
    "invert = none\n"
    "; dpad_moves = on: the D-pad drives the left stick (full tilt, tap to walk, double-tap to dash; the stick and\n"
    ";              the D-pad together: the larger wins) and no longer presses the D-pad's own buttons (the taunts).\n"
    ";              off: the D-pad is the D-pad.\n"
    "dpad_moves = off\n"
    "; stick_taunts = on: the left stick's four directions (pushed past half way) press the D-pad's buttons, the taunts,\n"
    ";              and the stick no longer moves; best with dpad_moves = on. off: the stick is the stick.\n"
    "stick_taunts = off\n"
    "; rumble = 0-100, percent strength. 0: off.\n"
    "rumble = 100\n"
    "; trigger_threshold = 1-99, percent: how far a trigger is pulled to press ZL / ZR. (As a GameCube controller,\n"
    ";                     the game itself decides how far L and R are pulled.)\n"
    "trigger_threshold = 25\n"
    "; Remap: <console button> = <pad control>[, <pad control> ...]\n"
    ";   console buttons: A B X Y L R ZL ZR PLUS MINUS LSTICK RSTICK UP DOWN LEFT RIGHT\n"
    ";   pad controls:    south east west north leftshoulder rightshoulder lefttrigger righttrigger start back\n"
    ";                    guide leftstick rightstick dpup dpdown dpleft dpright misc1 leftpaddle1 rightpaddle1\n"
    ";                    leftpaddle2 rightpaddle2 touchpad misc3 misc4 none\n"
    ";   (a GameCube controller's Z is rightshoulder; misc3 and misc4 are the clicks at the bottom of L and R)\n"
    "; ZR = rightshoulder\n"
    "; R = righttrigger\n"
    "\n"
    "; Settings for one kind of pad, or one pad: [device <type, name or GUID>], with the keys above.\n"
    "; Types: xbox360 xboxone ps3 ps4 ps5 switchpro joyconpair gamecube ...\n"
    "; A pad takes [device default], then its type's section, its name's, its GUID's: each later one\n"
    "; changes only the keys it has. The GUID's is that one model of pad on any port (the launcher's\n"
    "; Settings > Controllers > Remap writes it).\n"
    "; [device ps5]\n"
    "; rumble = 60\n"
    "\n"
    "; GameCube adapters in PC mode (Mayflash USB 0079:1844, DragonRise-chip clones such\n"
    "; as 0079:1846) need nothing here as of SDL 3.4 (their sticks follow gc_switch above): SDL reads them with its own GameCube\n"
    "; driver and already hands the C-stick over the right way up. With an older SDL (or a\n"
    "; Linux build without its HIDAPI GameCube driver) the C-stick comes up inverted; then\n"
    "; match the pad and flip it back, e.g.:\n"
    "; [device 03004271790000004418000000016800]\n"
    "; invert = rightx, righty\n"
    "; (the game's log line for each player names the pad with its GUID, as does padtest)\n"
    "; Nintendo's own adapter (USB 057e:0337) never needs a section: SDL reads it with its\n"
    "; GameCube driver and the C-stick is already the right way up.\n"
    "; A worn stick that never reaches the edge (a dash or a smash needs about 80%): in Wii U\n"
    "; mode the adapter is recalibrated from Esc > Controllers > Sticks..., with nothing to set\n"
    "; here. In PC mode, if the driver does not already scale the stick to the edge, read how\n"
    "; far it goes on that page and set outer_zone to a little under it, e.g.:\n"
    "; [device gamecube]\n"
    "; outer_zone = 88\n";

static char *trim(char *s) {
    while (*s == ' ' || *s == '\t') s++;
    char *e = s + strlen(s);
    while (e > s && (e[-1] == ' ' || e[-1] == '\t' || e[-1] == '\r' || e[-1] == '\n')) *--e = 0;
    return s;
}

static int parse_source(const char *name, Source *out) {
    if (!_stricmp(name, "none")) { out->kind = SRC_NONE; return 1; }
    if (!_stricmp(name, "lefttrigger")) { out->kind = SRC_TRIGGER; out->index = RA_LEFT_TRIGGER; return 1; }
    if (!_stricmp(name, "righttrigger")) { out->kind = SRC_TRIGGER; out->index = RA_RIGHT_TRIGGER; return 1; }
    for (int b = 0; b < RB_COUNT; b++)
        if (!_stricmp(name, RAW_BUTTON_NAMES[b])) { out->kind = SRC_BUTTON; out->index = (u8)b; return 1; }
    return 0;
}

static int npad_button(const char *name) {
    for (int b = 0; b < 16; b++) if (!_stricmp(name, NPAD_BUTTON_NAMES[b])) return b;
    return -1;
}

static void config_line(DevCfg *dc, const char *key, char *value, int line) {
    int b;
    if (!_stricmp(key, "layout")) {
        if (!_stricmp(value, "positional")) dc->layout = 0;
        else if (!_stricmp(value, "labels")) dc->layout = 1;
        else fprintf(stderr, "[input] controllers.ini line %d: layout is positional or labels, not '%s'\n", line, value);
    } else if (!_stricmp(key, "style")) {
        if (!_stricmp(value, "auto")) dc->style = 0;
        else if (!_stricmp(value, "pro")) dc->style = 1;
        else if (!_stricmp(value, "gamecube")) dc->style = 2;
        else fprintf(stderr, "[input] controllers.ini line %d: style is auto, pro or gamecube, not '%s'\n", line, value);
    } else if (!_stricmp(key, "deadzone")) dc->deadzone = atoi(value) < 0 ? 0 : atoi(value) > 50 ? 50 : atoi(value);
    else if (!_stricmp(key, "outer_zone")) dc->outer = atoi(value) < 50 ? 50 : atoi(value) > 100 ? 100 : atoi(value);
    else if (!_stricmp(key, "deadzone_right")) dc->deadzone_r = atoi(value) < 0 ? 0 : atoi(value) > 50 ? 50 : atoi(value);
    else if (!_stricmp(key, "outer_zone_right")) dc->outer_r = atoi(value) < 50 ? 50 : atoi(value) > 100 ? 100 : atoi(value);
    else if (!_stricmp(key, "stick_taunts")) {
        if (!_stricmp(value, "on") || !_stricmp(value, "yes") || !_stricmp(value, "true") || !strcmp(value, "1")) dc->stick_taunts = 1;
        else if (!_stricmp(value, "off") || !_stricmp(value, "no") || !_stricmp(value, "false") || !strcmp(value, "0")) dc->stick_taunts = 0;
        else fprintf(stderr, "[input] controllers.ini line %d: stick_taunts is on or off, not '%s'\n", line, value);
    }
    else if (!_stricmp(key, "dpad_moves")) {
        if (!_stricmp(value, "on") || !_stricmp(value, "yes") || !_stricmp(value, "true") || !strcmp(value, "1")) dc->dpad_moves = 1;
        else if (!_stricmp(value, "off") || !_stricmp(value, "no") || !_stricmp(value, "false") || !strcmp(value, "0")) dc->dpad_moves = 0;
        else fprintf(stderr, "[input] controllers.ini line %d: dpad_moves is on or off, not '%s'\n", line, value);
    }
    else if (!_stricmp(key, "invert")) {
        dc->invert = 0;
        static const char *const AXES[4] = {"lx", "ly", "rx", "ry"};
        static const char *const LONG[4] = {"leftx", "lefty", "rightx", "righty"};   /* (the same, spelled out) */
        for (char *t = strtok(value, ", \t"); t; t = strtok(NULL, ", \t")) {
            int known = !_stricmp(t, "none");
            for (int a = 0; a < 4; a++) if (!_stricmp(t, AXES[a]) || !_stricmp(t, LONG[a])) { dc->invert |= 1 << a; known = 1; }
            if (!known) fprintf(stderr, "[input] controllers.ini line %d: invert takes lx, ly, rx, ry or none, not '%s'\n", line, t);
        }
    }
    else if (!_stricmp(key, "left_calibration") || !_stricmp(key, "right_calibration")) {
        int k = !_stricmp(key, "right_calibration"), v[PAD_CAL_N], ok;
        dc->has_cal[k] = !_stricmp(value, "none") ? -1 : 0;   /* (none: not a less exact section's either) */
        if (dc->has_cal[k]) return;
        ok = sscanf(value, "%d , %d , %d , %d , %d , %d", &v[0], &v[1], &v[2], &v[3], &v[4], &v[5]) == PAD_CAL_N;
        for (int i = 0; i < PAD_CAL_N && ok; i++) ok = i < 2 ? abs(v[i]) <= CAL_OFF_CENTRE : v[i] >= CAL_REACH_LEAST && v[i] <= 65535;
        if (ok) { memcpy(dc->cal[k], v, sizeof v); dc->has_cal[k] = 1; }
        else fprintf(stderr, "[input] controllers.ini line %d: %s is the centre's x and y, then the reach left, right, up and down, not '%s'\n", line, key, value);
    }
    else if (!_stricmp(key, "rumble")) dc->rumble = atoi(value) < 0 ? 0 : atoi(value) > 100 ? 100 : atoi(value);
    else if (!_stricmp(key, "trigger_threshold")) dc->trigger = atoi(value) < 1 ? 1 : atoi(value) > 99 ? 99 : atoi(value);
    else if ((b = npad_button(key)) >= 0) {
        dc->has_map[b] = 1;
        dc->nmap[b] = 0;
        for (char *t = strtok(value, ", \t"); t; t = strtok(NULL, ", \t")) {
            Source s = {0};
            if (!parse_source(t, &s)) fprintf(stderr, "[input] controllers.ini line %d: no pad control '%s'\n", line, t);
            else if (s.kind != SRC_NONE && dc->nmap[b] < MAXSRC) dc->map[b][dc->nmap[b]++] = s;
        }
    } else fprintf(stderr, "[input] controllers.ini line %d: unknown setting '%s'\n", line, key);
}

/* ---- ssbu-recomp's controllers.ini -----------------------------------------------------------
 * The other port's file (config_folder.h carries it over from an ssbu-recomp install) has these sections
 * with keys of its own:
 *   [general]   layout = positional | labels | auto, deadzone and trigger_threshold as fractions
 *               (0.10), rumble = on | off, rumble_strength (0-2), gamecube_style = native | pro,
 *               outer_zone, ignore = <GUID>
 *   [players]   player1 ... player8 = auto | none | <GUID>
 *   [keyboard]  player = auto | none | 1-8, and the key of each button (this file's [keyboard] keys too)
 *   [device <GUID>], [type xbox | playstation | switch | gamecube | generic | joystick]: [general]'s
 *               pad keys, name, map.<button> = <controls>, axis.<stick axis>, invert.<stick axis>
 * They read as this file's: [general]'s pad keys are [device default]'s, a [type] is the
 * [device <type>] of each kind of pad SDL names, map.A is A (STICK_L is LSTICK), playerN is N, the
 * keyboard's player is keyboard_player, a fraction is a percent, a strength the rumble's percent.
 * A file can have both: this file's own keys win. What has nothing to stand for here is passed over
 * quietly: a joystick's own numbers among a button's controls (button3, axis1+, hat0up) and the
 * sticks' halves, the stick directions, the keyboard's movement, name, axis., invert. (outer_zone is carried over
 * as [device default]'s, in percent; ignore is this file's key too.) */
enum { LINE_OURS, LINE_CARRIED, LINE_PART, LINE_KEPT };   /* this file's; ssbu-recomp's, carried over, in part, not at all */
enum { SR_MAX = 4 };
typedef struct SrSet { char section[104], key[24], value[160]; int late; } SrSet;   /* late: after the others (rumble = off) */

static const char *const SR_BUTTONS[16] = {"A", "B", "X", "Y", "STICK_L", "STICK_R", "L", "R", "ZL", "ZR", "PLUS", "MINUS",
                                           "LEFT", "UP", "RIGHT", "DOWN"};   /* (NPAD_BUTTON_NAMES' order) */
static const struct { const char *kind, *types[SR_MAX]; } SR_TYPES[] = {
    {"xbox", {"xbox360", "xboxone"}}, {"playstation", {"ps3", "ps4", "ps5"}},
    {"switch", {"switchpro", "joyconleft", "joyconright", "joyconpair"}}, {"gamecube", {"gamecube"}}, {"generic", {"standard"}}};

static int is_number(const char *v) {
    char *end;
    strtod(v, &end);
    while (*end == ' ' || *end == '\t') end++;
    return end != v && !*end;
}

static int sr_on(const char *v) { return !(_stricmp(v, "off") && _stricmp(v, "0") && _stricmp(v, "no") && _stricmp(v, "false")) ? 0 : 1; }

static void sr_put(SrSet *out, int *n, const char *section, const char *key, const char *value, int late) {
    if (*n >= SR_MAX) return;
    snprintf(out[*n].section, sizeof out->section, "%s", section);
    snprintf(out[*n].key, sizeof out->key, "%s", key);
    snprintf(out[*n].value, sizeof out->value, "%s", value);
    out[*n].late = late;
    (*n)++;
}

/* What a line of [section] means in this file's terms: up to SR_MAX settings in out (*n). */
static int kb_index(int set, const char *label);
static int sr_line(const char *section, const char *key, const char *value, SrSet out[SR_MAX], int *n) {
    char dev[SR_MAX][104], v[160];
    int ndev = 0, sr_values = 0;   /* sr_values: its values are ssbu-recomp's whatever their form */
    *n = 0;
    if (!_stricmp(section, "general")) {
        if (!_stricmp(key, "rumble") && !is_number(value)) { sr_put(out, n, "general", "rumble", sr_on(value) ? "1" : "0", 0); return LINE_CARRIED; }
        if (!_stricmp(key, "gamecube_style")) { sr_put(out, n, "device default", "style", !_stricmp(value, "pro") ? "pro" : "auto", 0); return LINE_CARRIED; }
        if (!_stricmp(key, "ignore")) return LINE_KEPT;   /* (kept as it is: the same key here, every line of it read) */
        if (!_stricmp(key, "outer_zone")) {
            char pct[16];
            snprintf(pct, sizeof pct, "%d", (int)lround(atof(value) * 100));
            sr_put(out, n, "device default", "outer_zone", pct, 0);
            return LINE_CARRIED;
        }
        if (_stricmp(key, "layout") && _stricmp(key, "deadzone") && _stricmp(key, "trigger_threshold") && _stricmp(key, "rumble_strength"))
            return LINE_OURS;
        snprintf(dev[ndev++], sizeof dev[0], "device default");
        sr_values = 1;
    } else if (!_stricmp(section, "players")) {
        if (_strnicmp(key, "player", 6) || key[6] < '1' || key[6] > '8' || key[7]) return LINE_OURS;
        char k[2] = {key[6], 0};
        if (*value && _stricmp(value, "auto")) sr_put(out, n, "players", k, value, 0);   /* (none: a player kept for no pad, as here) */
        return LINE_CARRIED;
    } else if (!_stricmp(section, "keyboard")) {
        if (!_stricmp(key, "STICK_L") || !_stricmp(key, "STICK_R")) {   /* (a stick's click: this file's LSTICK / RSTICK) */
            sr_put(out, n, "keyboard", !_stricmp(key, "STICK_L") ? "LSTICK" : "RSTICK", value, 0);
            return LINE_CARRIED;
        }
        if (kb_index(KB_KEYBOARD, key) >= 0) return LINE_OURS;   /* (the same keys, spelled the same way) */
        if (!_stricmp(key, "movement")) return LINE_OURS;   /* (the same setting here: ssf2 or full; leverless is only this file's) */
        if (_stricmp(key, "player")) return LINE_KEPT;
        if (!_stricmp(value, "none")) sr_put(out, n, "general", "keyboard_player", "0", 0);
        else if (atoi(value) >= 1 && atoi(value) <= PAD_SLOTS) sr_put(out, n, "general", "keyboard_player", value, 0);
        return LINE_CARRIED;   /* (auto: here the keyboard is player 1's) */
    } else if (!_strnicmp(section, "type ", 5)) {
        for (u32 t = 0; t < sizeof SR_TYPES / sizeof *SR_TYPES; t++)
            if (!_stricmp(section + 5, SR_TYPES[t].kind))
                for (int i = 0; i < SR_MAX && SR_TYPES[t].types[i]; i++) snprintf(dev[ndev++], sizeof dev[0], "device %s", SR_TYPES[t].types[i]);
        if (!ndev) return LINE_KEPT;   /* (joystick: pads SDL has no mapping for, which are not used here) */
        sr_values = 1;
    } else if (!_strnicmp(section, "device ", 7)) snprintf(dev[ndev++], sizeof dev[0], "%s", section);
    else return LINE_OURS;

    if (!_stricmp(key, "layout")) {
        if (!sr_values && (!_stricmp(value, "positional") || !_stricmp(value, "labels"))) return LINE_OURS;
        snprintf(v, sizeof v, "%s", !_stricmp(value, "labels") || !_stricmp(value, "label") ? "labels" : "positional");   /* (auto: GameCube controllers go by their letters here anyway) */
    } else if (!_stricmp(key, "deadzone") || !_stricmp(key, "trigger_threshold")) {
        if (!sr_values && !strchr(value, '.')) return LINE_OURS;
        snprintf(v, sizeof v, "%d", (int)lround(atof(value) * 100));
    } else if (!_stricmp(key, "rumble")) {
        if (!sr_values && is_number(value)) return LINE_OURS;
        if (sr_on(value)) return LINE_CARRIED;   /* (on: as strong as its rumble_strength, or the default, says) */
        for (int i = 0; i < ndev; i++) sr_put(out, n, dev[i], "rumble", "0", 1);
        return LINE_CARRIED;
    } else if (!_stricmp(key, "rumble_strength")) {
        int p = (int)lround(atof(value) * 100);
        snprintf(v, sizeof v, "%d", p > 100 ? 100 : p);
        key = "rumble";
    } else if (!_strnicmp(key, "map.", 4)) {
        int b = -1, dropped = 0;
        for (int i = 0; i < 16; i++) if (!_stricmp(key + 4, SR_BUTTONS[i])) b = i;
        if (b < 0) return LINE_KEPT;   /* (a stick direction) */
        char list[160], *t, *next;
        snprintf(list, sizeof list, "%s", value);
        v[0] = 0;
        for (t = list; t; t = next) {   /* (not strtok: config_line's) */
            if ((next = strchr(t, ',')) != NULL) *next++ = 0;
            char *c = trim(t);
            size_t len = strlen(c);
            Source s;
            if (len > 1 && c[len - 1] == '+') {   /* (a trigger's pull, as ssbu-recomp may write it) */
                c[len - 1] = 0;
                if (_stricmp(c, "lefttrigger") && _stricmp(c, "righttrigger")) c[len - 1] = '+';
            }
            if (!*c || !parse_source(c, &s)) { dropped = 1; continue; }
            snprintf(v + strlen(v), sizeof v - strlen(v), "%s%s", v[0] ? ", " : "", c);
        }
        if (!v[0] && dropped) return LINE_KEPT;
        if (!v[0]) snprintf(v, sizeof v, "none");
        for (int i = 0; i < ndev; i++) sr_put(out, n, dev[i], NPAD_BUTTON_NAMES[b], v, 0);
        return dropped ? LINE_PART : LINE_CARRIED;
    } else if (!_stricmp(key, "outer_zone")) {   /* (above 1: this file's percent; 1 or less: ssbu-recomp's fraction. Not by the dot: "1" there is the whole travel) */
        double z = atof(value);
        if (!sr_values && z > 1) return LINE_OURS;
        if (!(z > 0)) return LINE_KEPT;
        snprintf(v, sizeof v, "%d", (int)lround(z > 1 ? z : z * 100));
    } else if (!_stricmp(key, "name") || !_strnicmp(key, "axis.", 5) || !_strnicmp(key, "invert.", 7)) {
        return LINE_KEPT;
    } else if (sr_values && !_stricmp(section, "general")) return LINE_OURS;
    else if (sr_values) snprintf(v, sizeof v, "%s", value);   /* (a key of this file's in a [type]: for each kind) */
    else return LINE_OURS;
    for (int i = 0; i < ndev; i++) sr_put(out, n, dev[i], key, v, 0);
    return LINE_CARRIED;
}

/* The file's lines (each cut at 511 characters, as before). */
static char (*read_lines(FILE *f, int *n))[512] {
    char (*lines)[512] = NULL;
    int cap = 0;
    *n = 0;
    for (;;) {
        if (*n == cap) {
            void *more = realloc(lines, (size_t)(cap = cap ? cap * 2 : 128) * sizeof *lines);
            if (!more) break;
            lines = more;
        }
        if (!fgets(lines[*n], sizeof *lines, f)) break;
        (*n)++;
    }
    return lines;
}

/* One line's key and value (in buf), or its section's name (into section): 1 key, 2 section, 0 neither. */
static int split_line(char *buf, char **key, char **value, char *section, int size) {
    char *s = trim(buf);
    if (*s == ';' || *s == '#' || !*s) return 0;
    /* A section's name first, up to its ']': pads' names carry a '#' ("XInput Controller #1", issue #320), which the
     * comment rule below cut off, so the section never matched the pad and its settings were never used. */
    if (*s != '[')
        for (char *p = s; *p; p++)   /* a comment after a value: ';', or '#' with a space after it ("#1" is a name's) */
            if ((*p == ';' || (*p == '#' && (p[1] == ' ' || p[1] == '\t' || !p[1]))) && (p[-1] == ' ' || p[-1] == '\t')) { *p = 0; s = trim(s); break; }
    if (*s == '[') {
        char *end = strchr(s, ']'), *name;
        if (end) *end = 0;
        name = trim(s + 1);
        for (char *r = name, *w = name; ; r++) {   /* runs of spaces made one, as the settings writer does (hle_settings.c) */
            if ((*r == ' ' || *r == '\t') && (w == name || w[-1] == ' ')) continue;
            *w++ = *r == '\t' ? ' ' : *r;
            if (!*r) break;
        }
        if (!_strnicmp(name, "device", 6) && (name[6] == ' ' || name[6] == '\t')) snprintf(section, (size_t)size, "device %s", trim(name + 6));
        else if (!_strnicmp(name, "type", 4) && (name[4] == ' ' || name[4] == '\t')) snprintf(section, (size_t)size, "type %s", trim(name + 4));
        else snprintf(section, (size_t)size, "%s", name);
        return 2;
    }
    char *eq = strchr(s, '=');
    if (!eq) return 0;
    *eq = 0;
    *key = trim(s);
    *value = trim(eq + 1);
    return 1;
}

/* [device <what>]'s settings: [device default]'s, or the one for what (made the first time). */
static DevCfg *dev_cfg(const char *what) {
    if (!*what || !_stricmp(what, "default")) return &cfg.def;
    for (int i = 0; i < cfg.ndev; i++)
        if (!_stricmp(cfg.dev[i].match, what)) return &cfg.dev[i];
    if (cfg.ndev == (int)(sizeof cfg.dev / sizeof *cfg.dev)) return NULL;
    DevCfg *dc = &cfg.dev[cfg.ndev++];
    memset(dc, 0, sizeof *dc);
    dc->layout = dc->style = dc->deadzone = dc->rumble = dc->trigger = dc->outer = dc->deadzone_r = dc->outer_r = dc->invert = dc->dpad_moves = dc->stick_taunts = -1;
    snprintf(dc->match, sizeof dc->match, "%s", what);
    return dc;
}

/* ---- the keyboard ([keyboard]) ------------------------------------------------------------
 * Each binding is a console button (NpadButton bits 0-15, NPAD_BUTTON_NAMES) or one of the sticks'
 * eight directions, and has up to PAD_KEY_MAX keys, as Windows' virtual-key codes (the Linux and
 * macOS windows read the same codes: their GetAsyncKeyState). ssbu-recomp's [keyboard] spells its
 * keys the same way (STICK_L and STICK_R are LSTICK and RSTICK). */
#ifndef VK_NUMPAD0
#define VK_NUMPAD0 0x60
#endif
static const char *const KB_NAMES[PAD_KEYS] = {"A", "B", "X", "Y", "LSTICK", "RSTICK", "L", "R", "ZL", "ZR", "PLUS", "MINUS",
                                              "LEFT", "UP", "RIGHT", "DOWN", "LSTICK_LEFT", "LSTICK_UP", "LSTICK_RIGHT",
                                              "LSTICK_DOWN", "RSTICK_LEFT", "RSTICK_UP", "RSTICK_RIGHT", "RSTICK_DOWN", "WALK", NULL};
/* (the punctuation keys: a US keyboard's, VK_OEM_*, which windows.h's shim off Windows doesn't name) */
enum { KEY_SEMICOLON = 0xBA, KEY_EQUALS, KEY_COMMA, KEY_MINUS, KEY_PERIOD, KEY_SLASH, KEY_GRAVE,
       KEY_LBRACKET = 0xDB, KEY_BACKSLASH, KEY_RBRACKET, KEY_QUOTE };
/* [leverless]'s defaults: WASD and one modifier (Shift), the right stick where [keyboard] has it, the other buttons
 * around the two hands, and the d-pad (taunts) on the arrows, as its layer needs both modifiers. */
static const char *const KB_SECTIONS[KB_SETS] = {"keyboard", "leverless"};
static const int KB_DEFAULT[KB_SETS][PAD_KEYS] = {
    {'Z', 'X', 'C', 'V', 0, 0, 'A', 'S', 'Q', 'W', VK_RETURN, VK_BACK, 0, 0, 0, 0,
     VK_LEFT, VK_UP, VK_RIGHT, VK_DOWN, 'J', 'I', 'L', 'K', VK_SHIFT, 0},
    {'U', 'O', VK_SPACE, 'N', 0, 0, 'Q', 'P', 'E', KEY_SEMICOLON, VK_RETURN, VK_BACK, VK_LEFT, VK_UP, VK_RIGHT, VK_DOWN,
     'A', 'W', 'D', 'S', 'J', 'I', 'L', 'K', VK_SHIFT, 0}};
static const struct { int vk; const char *name; } KEY_NAMES[] = {
    {VK_LEFT, "Left"}, {VK_UP, "Up"}, {VK_RIGHT, "Right"}, {VK_DOWN, "Down"}, {VK_RETURN, "Enter"}, {VK_BACK, "Backspace"},
    {VK_SPACE, "Space"}, {VK_TAB, "Tab"}, {VK_SHIFT, "Shift"}, {VK_CONTROL, "Ctrl"}, {VK_MENU, "Alt"}, {VK_ESCAPE, "Esc"},
    {KEY_SEMICOLON, "Semicolon"}, {KEY_EQUALS, "Equals"}, {KEY_COMMA, "Comma"}, {KEY_MINUS, "Minus"}, {KEY_PERIOD, "Period"}, {KEY_SLASH, "Slash"},
    {KEY_GRAVE, "Grave"}, {KEY_LBRACKET, "LBracket"}, {KEY_BACKSLASH, "Backslash"}, {KEY_RBRACKET, "RBracket"}, {KEY_QUOTE, "Quote"}};

static void kb_defaults(void) {
    cfg.kb_movement = PAD_MOVE_FULL;
    cfg.kb_moved = 0;
    for (int s = 0; s < KB_SETS; s++)
        for (int i = 0; i < PAD_KEYS; i++) {
            cfg.kb[s][i][0] = KB_DEFAULT[s][i];
            cfg.nkb[s][i] = KB_DEFAULT[s][i] != 0;
        }
}

static const char *const MOVE_NAMES[PAD_MOVES] = {"full", "ssf2", "leverless"};
static int movement_of(const char *name) {   /* (anything else: full, as before) */
    for (int m = 0; m < PAD_MOVES; m++) if (!_stricmp(name, MOVE_NAMES[m])) return m;
    return PAD_MOVE_FULL;
}
int pad_keyboard_movement(void) {
    const char *e = getenv("SSBU_KEYBOARD_MOVEMENT");
    return e && *e ? movement_of(e) : cfg.kb_movement;
}
const char *pad_movement_name(int m) { return MOVE_NAMES[m >= 0 && m < PAD_MOVES ? m : PAD_MOVE_FULL]; }
static int set_of(int movement) { return movement == PAD_MOVE_LEVERLESS ? KB_LEVERLESS : KB_KEYBOARD; }
static int kb_set(void) { return set_of(pad_keyboard_movement()); }
const char *pad_key_section(void) { return KB_SECTIONS[kb_set()]; }
static const char *kb_label(int set, int i) {
    if (i < 0 || i >= PAD_KEYS) return NULL;
    return set != KB_KEYBOARD && i >= 24 ? (i == 24 ? "MODX" : "MODY") : KB_NAMES[i];
}
int pad_key_count(void) { return kb_set() != KB_KEYBOARD ? PAD_KEYS : PAD_KEYS - 1; }   /* (no MODY in [keyboard]) */

static int kb_index(int set, const char *label) {
    if (!_stricmp(label, "STICK_L")) return 4;    /* (ssbu-recomp's spelling) */
    if (!_stricmp(label, "STICK_R")) return 5;
    for (int i = 0; i < PAD_KEYS; i++) {
        const char *name = kb_label(set, i);
        if (name && !_stricmp(label, name)) return i;
    }
    return -1;
}
int pad_key_index(const char *label) { return kb_index(kb_set(), label); }
const char *pad_key_label(int i) {
    const char *name = kb_label(kb_set(), i);
    return name ? name : "?";
}

/* A key's name as written here: its virtual-key code, 0 for none, -1 for no such key. */
int pad_key_parse(const char *name) {
    char *end;
    if (!_stricmp(name, "none")) return 0;
    if (name[0] && !name[1]) {
        int c = (unsigned char)name[0];
        if (c >= 'a' && c <= 'z') c -= 32;
        return (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ? c : -1;
    }
    for (u32 k = 0; k < sizeof KEY_NAMES / sizeof *KEY_NAMES; k++) if (!_stricmp(name, KEY_NAMES[k].name)) return KEY_NAMES[k].vk;
    if (!_stricmp(name, "Return")) return VK_RETURN;
    if (!_stricmp(name, "Escape")) return VK_ESCAPE;
    if (!_stricmp(name, "Control")) return VK_CONTROL;
    if ((name[0] == 'F' || name[0] == 'f') && name[1] >= '1' && name[1] <= '9') {
        long n = strtol(name + 1, &end, 10);
        if (!*end && n >= 1 && n <= 12) return VK_F1 + (int)n - 1;
    }
    if (!_strnicmp(name, "Num", 3) && name[3] >= '0' && name[3] <= '9' && !name[4]) return VK_NUMPAD0 + name[3] - '0';
    if (name[0] == '0' && (name[1] == 'x' || name[1] == 'X') && name[2]) {
        long v = strtol(name + 2, &end, 16);
        if (!*end && v > 0 && v < 256) return (int)v;
    }
    return -1;
}

void pad_key_name(int vk, char *out, int size) {
    if (!vk) { snprintf(out, (size_t)size, "none"); return; }
    if ((vk >= 'A' && vk <= 'Z') || (vk >= '0' && vk <= '9')) { snprintf(out, (size_t)size, "%c", vk); return; }
    for (u32 k = 0; k < sizeof KEY_NAMES / sizeof *KEY_NAMES; k++)
        if (KEY_NAMES[k].vk == vk) { snprintf(out, (size_t)size, "%s", KEY_NAMES[k].name); return; }
    if (vk >= VK_F1 && vk < VK_F1 + 12) { snprintf(out, (size_t)size, "F%d", vk - VK_F1 + 1); return; }
    if (vk >= VK_NUMPAD0 && vk < VK_NUMPAD0 + 10) { snprintf(out, (size_t)size, "Num%d", vk - VK_NUMPAD0); return; }
    snprintf(out, (size_t)size, "0x%02X", vk);
}

int pad_key_vks(int i, int vk[PAD_KEY_MAX]) {
    if (i < 0 || i >= PAD_KEYS) return 0;
    int s = kb_set(), n = cfg.nkb[s][i];
    for (int k = 0; k < n; k++) vk[k] = cfg.kb[s][i][k];
    return n;
}

/* The binding's keys as the file writes them ("Z", "Left, Num4", "none"). */
void pad_key_names(int i, char *out, int size) {
    int vk[PAD_KEY_MAX], n = pad_key_vks(i, vk), o = 0;
    out[0] = 0;
    if (!n) { snprintf(out, (size_t)size, "none"); return; }
    for (int k = 0; k < n && o < size; k++) {
        char one[16];
        pad_key_name(vk[k], one, sizeof one);
        o += snprintf(out + o, (size_t)(size - o), "%s%s", k ? ", " : "", one);
    }
}

static void kb_line(int set, int i, char *value, int line) {
    cfg.nkb[set][i] = 0;
    char list[160], *t, *next;
    snprintf(list, sizeof list, "%s", value);
    for (t = list; t; t = next) {   /* (not strtok: a caller of this may be in the middle of one) */
        if ((next = strchr(t, ',')) != NULL) *next++ = 0;
        char *k = trim(t);
        if (!*k) continue;
        int vk = pad_key_parse(k);
        if (vk < 0) fprintf(stderr, "[input] controllers.ini line %d: no key '%s' (a letter or digit, Left, Enter, F5, Num4, 0x..)\n", line, k);
        else if (vk && cfg.nkb[set][i] < PAD_KEY_MAX) cfg.kb[set][i][cfg.nkb[set][i]++] = vk;
    }
}

/* [keyboard] movement = ssf2 (SSBU_KEYBOARD_MOVEMENT=ssf2 or full overrides it): the left stick's keys
 * read the way Super Smash Flash 2 (McLeodGaming, a keyboard game) reads its direction keys, ported
 * from ssbu-recomp's nnhid.c kb_ssf2 (commit cd366ea), whose thresholds were measured in fights there
 * (Mario on Battlefield): a horizontal key walks (0.60 for 4 polls, then fully: walking speed, no
 * dash); the same key again within 12 polls of letting it go pushes fully (a dash), and while one
 * pushes fully or within 12 polls after, the other does too (dash dance); down crouches (0.655: no
 * drop through a platform), again quickly drops; a key while ZL / ZR is held pushes fully (roll,
 * spot dodge); A within 9 polls of a horizontal key (7 of down) is a smash attack, the key pushed
 * fully in its first 3 polls, later the stick back to the middle for a poll and A in the next; up is
 * held back 4 polls (A / B in them: up smash / up special; let go in them: a short hop; held: the
 * jump, kept 3 polls for a full hop); the d-pad's up key is a taunt in the direction held. One
 * call per poll of the keyboard's player (hle_hid.c npad_state). */
enum { KB_N_A = 0, KB_N_B = 1, KB_N_ZL = 8, KB_N_ZR = 9, KB_N_LEFT = 12, KB_N_UP = 13, KB_N_RIGHT = 14, KB_N_DOWN = 15 };
static const struct { float walk, crouch; int walk_full, dtap, dance, smash_x, smash_y, flick, up_wait, up_keep; } KBT =
    {0.60f, 0.655f, 4, 12, 12, 9, 7, 3, 4, 3};
static struct {
    long long t, x_at, y_at, x_up[2], y_up[2], run_up, up_keep;
    int kx, ky, x_full, y_full, smash_a, up_pend;
    u64 prev;
} kbm;

static void kb_ssf2(u64 *buttons, i32 *lx, i32 *ly) {
    long long t = ++kbm.t;
    if (t == 1) kbm.x_up[0] = kbm.x_up[1] = kbm.y_up[0] = kbm.y_up[1] = kbm.run_up = -1000;
    int kx = (*lx > 0) - (*lx < 0), ky = (*ly > 0) - (*ly < 0);
    u64 pressed = *buttons & ~kbm.prev;
    int shield = (*buttons & (1ull << KB_N_ZL | 1ull << KB_N_ZR)) != 0, attack = pressed >> KB_N_A & 1, special = pressed >> KB_N_B & 1;
    kbm.prev = *buttons;
    if (kbm.smash_a) { *buttons |= 1ull << KB_N_A; kbm.smash_a = 0; }
    if (kx != kbm.kx) {
        if (kbm.kx) { kbm.x_up[kbm.kx > 0] = t; if (kbm.x_full) kbm.run_up = t; }
        kbm.x_full = kx && (t - kbm.x_up[kx > 0] <= KBT.dtap || t - kbm.run_up <= KBT.dance || shield);
        kbm.x_at = t;
        kbm.kx = kx;
    }
    if (ky != kbm.ky) {
        if (kbm.ky) kbm.y_up[kbm.ky > 0] = t;
        kbm.y_full = ky < 0 && (t - kbm.y_up[0] <= KBT.dtap || shield);
        if (ky > 0) kbm.up_pend = KBT.up_wait > 0;
        kbm.y_at = t;
        kbm.ky = ky;
    }
    int ramped = KBT.walk_full && t - kbm.x_at >= KBT.walk_full, back = 0;   /* back: 1 x, 2 y to the middle this poll */
    if (attack && kx && t - kbm.x_at < KBT.smash_x) {
        if (!kbm.x_full && (ramped || t - kbm.x_at > KBT.flick)) back |= 1;
        kbm.x_full = 1;
    }
    if (attack && ky < 0 && t - kbm.y_at < KBT.smash_y) {
        if (!kbm.y_full && t - kbm.y_at > KBT.flick) back |= 2;
        kbm.y_full = 1;
    }
    if (back) { *buttons &= ~(1ull << KB_N_A); kbm.smash_a = 1; }
    if (back & 1) *lx = 0;
    else if (kx && !kbm.x_full && !ramped) *lx = (i32)(kx * KBT.walk * 32767);
    if (back & 2) *ly = 0;
    else if (ky < 0 && !kbm.y_full) *ly = -(i32)(KBT.crouch * 32767);
    int up = ky > 0;
    if (kbm.up_pend) {
        if (attack || special || ky <= 0) up = 1, kbm.up_pend = 0;
        else if (t - kbm.y_at >= KBT.up_wait) up = 1, kbm.up_pend = 0, kbm.up_keep = t + KBT.up_keep;
        else up = 0;
    } else if (t < kbm.up_keep) up = 1;
    if (up) *ly = 32767; else if (ky > 0) *ly = 0;
    if (*buttons & 1ull << KB_N_UP) {   /* the taunt key: the d-pad direction of the key held with it */
        *buttons &= ~(1ull << KB_N_UP);
        *buttons |= 1ull << (ky < 0 ? KB_N_DOWN : kx < 0 ? KB_N_LEFT : kx > 0 ? KB_N_RIGHT : KB_N_UP);
        *lx = *ly = 0;
        kbm.up_pend = 0;
        kbm.up_keep = 0;
    }
}

/* [keyboard] movement = leverless: the keyboard as a leverless (box) controller, a port of HayBox's Ultimate mode
 * (github.com/JonnyHaystack/HayBox, commit 58c1488, GPL-3.0: src/modes/Ultimate.cpp, "Ultimate profile by Taker", and
 * src/core/socd.cpp's second_input_priority, which its default configuration gives that mode's four pairs). Its
 * buttons are the bindings it sends them as: LF4 / RF5 (its shields) ZL / ZR, RF3 and RF8 R, RF7 L, RT1 A, RF1 B.
 *
 * Its stick values are counts from the centre of a GameCube controller's 8-bit axis, kept here as they are there.
 * LV_REACH counts are a fully pushed stick: 80, a GameCube stick's own reach, by which HayBox's comments name them
 * ("6625 = 53" is 53 / 80). That puts them where ssbu-recomp measured the game's thresholds in fights (its nnhid.c
 * kb_ssf2): 53 is 0.6625, down in the 0.65-0.66 that crouches without dropping through a platform (0.67 drops) and
 * sideways under the 0.85 that dashes. Over the adapter's console scaling (56 counts, hle_padusb.c) it would be 0.95:
 * a dash and a drop, on the Pro Controller the keyboard plays as.
 *
 * Two values follow HayBox's comments where its code has a slip: MODY + C-left is 39 53 (the code has 49 53, out of
 * order with its neighbours and with MODX's mirrored 53 39), and MODY + shield's 40 68 is for the two downward
 * diagonals (the code asks for left, so left and right would differ).
 *
 * With no key on MODY (the default) MODX stands in for both, and differs from HayBox's own:
 *  - down is MODY's 53, the crouch that stays on a platform, with A too, where MODX's 44 (0.55) does nothing standing
 *    still; and so are the downward diagonals (35 53), until A, B or a shield is held: HayBox's shallow downward angles
 *    need B then;
 *  - A's tilts are 48 sideways (48 35 on a diagonal), not 36 (36 26): 0.60, the push WALK makes tilts with here; what
 *    0.45 gives has not been measured. */
enum { LV_REACH = 80, LV_FULL = 100, LV_LEFT = 16, LV_UP, LV_RIGHT, LV_DOWN, LV_CLEFT, LV_CUP, LV_CRIGHT, LV_CDOWN, LV_MODX, LV_MODY };
/* MODX's up special angles, x then y (MODY's: y then x), without and with B: no C key, C-down, C-left, C-up, C-right */
static const struct { int along, across; } LV_ANGLE[2][5] = {{{53, 35}, {53, 43}, {53, 39}, {53, 31}, {53, 28}},
                                                         {{67, 44}, {67, 55}, {67, 49}, {67, 39}, {67, 35}}};

/* Second input priority: of two opposite directions the one pressed last, and the other again when it is let go.
 * *last: the one held alone last, -1 or 1. (Both in one poll with neither before: none, as in HayBox.) */
static int lv_socd(int neg, int pos, int *last) {
    if (neg && pos) return -*last;
    if (neg || pos) *last = pos ? 1 : -1;
    return pos - neg;
}

/* counts to the console's units, on the stick's circle (a longer push keeps its angle) */
static void lv_stick(int x, int y, i32 *ox, i32 *oy) {
    double r = sqrt((double)(x * x + y * y)), full = r > LV_REACH ? r : LV_REACH;
    *ox = (i32)(x * 32767.0 / full);
    *oy = (i32)(y * 32767.0 / full);
}

static void kb_leverless(const int held[PAD_KEYS], int one_mod, u64 *buttons, i32 *lx, i32 *ly, i32 *rx, i32 *ry) {
    static int last[4];   /* (the game's pad polls only: pad_keyboard_state) */
    int dx = lv_socd(held[LV_LEFT], held[LV_RIGHT], &last[0]), dy = lv_socd(held[LV_DOWN], held[LV_UP], &last[1]);
    int cx = lv_socd(held[LV_CLEFT], held[LV_CRIGHT], &last[2]), cy = lv_socd(held[LV_CDOWN], held[LV_CUP], &last[3]);
    int modx = held[LV_MODX], mody = held[LV_MODY], a = held[KB_N_A], shield = held[KB_N_ZL] || held[KB_N_ZR];
    int x = LV_FULL, y = LV_FULL, sx = cx * LV_FULL, sy = cy * LV_FULL;   /* x, y: how far the held directions push */
    int c = cx > 0 ? 4 : cy > 0 ? 3 : cx < 0 ? 2 : cy < 0 ? 1 : 0, b = held[KB_N_B] != 0;
    if (modx) {
        x = a ? (one_mod ? 48 : 36) : shield ? 51 : 53;
        y = shield ? 51 : one_mod && dy < 0 ? 53 : 44;
        if (dx && dy) {
            if (shield) { x = 51; y = 30; }
            else {
                x = LV_ANGLE[b][c].along; y = LV_ANGLE[b][c].across;
                if (cx) { sx = cx * 127; sy = dy * 59; }   /* (an angled forward smash or tilt) */
                if (one_mod && dy < 0 && !b) { x = 35; y = 53; }
                if (a) { x = one_mod ? 48 : 36; y = one_mod ? 35 : 26; }
            }
        }
    }
    if (mody) {   /* (over MODX's when both are held) */
        x = a ? 36 : 41;
        y = a ? 36 : 53;
        if (dx && dy) {
            if (shield) { x = dy < 0 ? 40 : 38; y = dy < 0 ? 68 : 70; }
            else if (a) { x = 34; y = 38; }
            else { x = LV_ANGLE[b][c].across; y = LV_ANGLE[b][c].along; }
        }
    }
    if (cx && cy) { sx = cx * 42; sy = cy * 68; }   /* (the C-stick's slide-off angle, over the modifiers') */
    if (modx && mody) {   /* the d-pad layer */
        if (cx) *buttons |= 1ull << (cx < 0 ? KB_N_LEFT : KB_N_RIGHT);
        if (cy) *buttons |= 1ull << (cy < 0 ? KB_N_DOWN : KB_N_UP);
        sx = sy = 0;
    }
    if (dx || dy) lv_stick(dx * x, dy * y, lx, ly);   /* (nothing held: the player's pad keeps its stick, as with the other movements) */
    if (sx || sy) lv_stick(sx, sy, rx, ry);
}

/* The keyboard as the console's buttons and sticks, with down(vk) saying whether a key is held. A
 * key on a stick direction pushes that stick fully, two keys a diagonal to the circle's edge (both of a
 * pair held: right and down win, as before), which the game takes as a flick: a dash, a drop through a platform. While WALK (Shift)
 * is held, the left stick goes part way instead: 0.60 sideways walks without dashing and makes tilts,
 * 0.655 down crouches on a platform without dropping through (measured in fights: ssbu-recomp's
 * keyboard ssf2, commit cd366ea). movement = leverless reads the sticks' keys its own way (kb_leverless).
 * Enter does nothing while Alt is held (Alt+Enter is full screen). */
u64 pad_keyboard_state(int (*down)(int vk), i32 *lx, i32 *ly, i32 *rx, i32 *ry) {
    u64 buttons = 0;
    int alt = down(VK_MENU);
    int held[PAD_KEYS], movement = pad_keyboard_movement(), set = set_of(movement);
    for (int i = 0; i < PAD_KEYS; i++) {
        held[i] = 0;
        for (int k = 0; k < cfg.nkb[set][i] && k < PAD_KEY_MAX; k++) {
            int vk = cfg.kb[set][i][k];
            if (vk && down(vk) && !(alt && vk == VK_RETURN)) held[i] = 1;
        }
        if (i < 16 && held[i]) buttons |= 1ull << i;
    }
    if (set != KB_KEYBOARD) { kb_leverless(held, !cfg.nkb[set][LV_MODY], &buttons, lx, ly, rx, ry); return buttons; }
    i32 x = held[24] ? 19660 : 32767, y = held[24] ? 21463 : 32767;   /* (WALK: 0.60 and 0.655 of 32767) */
    if (held[16]) *lx = -x;
    if (held[18]) *lx = x;
    if (held[17]) *ly = y;
    if (held[19]) *ly = -y;
    if (held[20]) *rx = -32767;
    if (held[22]) *rx = 32767;
    if (held[21]) *ry = 32767;
    if (held[23]) *ry = -32767;
    /* (a diagonal: the stick at full reach on the circle, 23170 = 32767 / sqrt 2 each way, as a real stick and yuzu
     * give it - not the square's corner, whose full x made down+forward a dash, so no crawl and no crouch-cancel: #527;
     * WALK's part-way push is already inside the circle; ssf2 movement sets its own part-way pushes) */
    if (!held[24] && movement != PAD_MOVE_SSF2 && (held[16] || held[18]) && (held[17] || held[19])) { *lx = *lx < 0 ? -23170 : 23170; *ly = *ly < 0 ? -23170 : 23170; }
    if ((held[20] || held[22]) && (held[21] || held[23])) { *rx = *rx < 0 ? -23170 : 23170; *ry = *ry < 0 ? -23170 : 23170; }
    if (movement == PAD_MOVE_SSF2 && !held[24]) kb_ssf2(&buttons, lx, ly);   /* (WALK held: its own part-way push) */
    return buttons;
}

/* The keyboard's keys as held, for the overlay menus on the present thread: bit i = binding i (0-15 the console's
 * buttons, 16-23 the stick directions, 24 and 25 the modifiers). No stick values and no ssf2 or leverless step, whose
 * state belongs to the game's pad polls. */
u64 pad_keyboard_buttons(int (*down)(int vk)) {
    u64 buttons = 0;
    int alt = down(VK_MENU), set = kb_set();
    for (int i = 0; i < PAD_KEYS; i++)
        for (int k = 0; k < cfg.nkb[set][i] && k < PAD_KEY_MAX; k++) {
            int vk = cfg.kb[set][i][k];
            if (vk && down(vk) && !(alt && vk == VK_RETURN)) { buttons |= 1ull << i; break; }
        }
    return buttons;
}

/* key = value of [section] (general, players, device ...), this file's own. */
static void config_set(const char *section, const char *key, char *value, int line) {
    if (!_stricmp(section, "general") && !_stricmp(key, "keyboard_player")) {
        int n = atoi(value);
        cfg.keyboard_slot = n >= 1 && n <= PAD_SLOTS ? n - 1 : -1;
    } else if (!_stricmp(section, "general") && !_stricmp(key, "background")) cfg.background = atoi(value) != 0;
    else if (!_stricmp(section, "general") && !_stricmp(key, "rumble")) cfg.rumble = atoi(value) != 0;
    else if (!_stricmp(section, "general") && !_stricmp(key, "gc_switch")) cfg.gc_switch = atoi(value) != 0;
    else if (!_stricmp(section, "general") && !_stricmp(key, "switch1_bluetooth")) cfg.switch1 = atoi(value) < 0 ? 0 : atoi(value) > 2 ? 2 : atoi(value);
    else if (!_stricmp(section, "general") && !_stricmp(key, "switch2_bluetooth")) cfg.switch2 = atoi(value) < 0 ? 0 : atoi(value) > 2 ? 2 : atoi(value);
    else if (!_stricmp(section, "general") && !_stricmp(key, "ignore")) {
        if (cfg.nignore < (int)(sizeof cfg.ignore / sizeof *cfg.ignore)) snprintf(cfg.ignore[cfg.nignore++], sizeof cfg.ignore[0], "%s", value);
    }
    else if (!_stricmp(section, "players")) {
        int n = atoi(key);
        if (n >= 1 && n <= PAD_SLOTS) snprintf(cfg.pin[n - 1], sizeof cfg.pin[n - 1], "%s", value);
        else fprintf(stderr, "[input] controllers.ini line %d: players are 1-8, not '%s'\n", line, key);
    } else if (!_strnicmp(section, "device", 6) && (section[6] == ' ' || !section[6])) {
        DevCfg *dc = dev_cfg(section[6] ? section + 7 : "");
        if (dc) config_line(dc, key, value, line);
    } else if (!_stricmp(section, "keyboard") && !_stricmp(key, "movement")) {
        cfg.kb_movement = movement_of(value);
        cfg.kb_moved = 1;
    } else if (!_stricmp(section, "keyboard") && kb_index(KB_KEYBOARD, key) >= 0) {
        if (!cfg.kb_moved) cfg.kb_movement = PAD_MOVE_FULL;   /* (a file with keys here and no movement line: from when full was the default, so it stays) */
        kb_line(KB_KEYBOARD, kb_index(KB_KEYBOARD, key), value, line);
    }
    else if (!_stricmp(section, "leverless") && kb_index(KB_LEVERLESS, key) >= 0) kb_line(KB_LEVERLESS, kb_index(KB_LEVERLESS, key), value, line);
    else if (section[0]) fprintf(stderr, "[input] controllers.ini line %d: unknown setting '%s'\n", line, key);
}

static int known_section(const char *s) {
    return !_stricmp(s, "general") || !_stricmp(s, "players") || (!_strnicmp(s, "device", 6) && (s[6] == ' ' || !s[6])) ||
           !_stricmp(s, "leverless") || !_stricmp(s, "keyboard") || !_strnicmp(s, "type ", 5);   /* (the last two ssbu-recomp's) */
}

/* Three passes: ssbu-recomp's lines, their rumble = off, then this file's own, which win. */
static void config_parse(FILE *f) {
    int n;
    char (*lines)[512] = read_lines(f, &n);
    for (int pass = 0; pass < 3; pass++) {
        char section[104] = "";
        for (int i = 0; i < n; i++) {
            char buf[512], *key, *value;
            memcpy(buf, lines[i], sizeof buf);
            int kind = split_line(buf, &key, &value, section, sizeof section);
            if (kind == 2 && pass == 2 && !known_section(section))
                fprintf(stderr, "[input] controllers.ini line %d: unknown section [%s]\n", i + 1, section);
            if (kind != 1 || (pass == 2 && !known_section(section) && section[0])) continue;
            SrSet set[SR_MAX];
            int nset;
            if (sr_line(section, key, value, set, &nset) == LINE_OURS) {
                if (pass == 2 && known_section(section)) config_set(section, key, value, i + 1);
                continue;
            }
            for (int k = 0; k < nset; k++)
                if (pass < 2 && set[k].late == pass) config_set(set[k].section, set[k].key, set[k].value, i + 1);
        }
    }
    free(lines);
}

const char *pad_default_ini(void) { return DEFAULT_INI; }

int pad_ini_convert(const char *from, const char *to) {
    FILE *f = fopen(from, "r");
    if (!f) return 0;
    int n, carried = 0, kept = 0, kb_keys = 0, kb_moved = 0;   /* kb_*: what its [keyboard] has */
    char (*lines)[512] = read_lines(f, &n);
    fclose(f);
    char tmp[MAX_PATH + 8];
    snprintf(tmp, sizeof tmp, "%s.new", to);
    FILE *w = fopen(tmp, "w");
    int ok = w && fputs(DEFAULT_INI, w) >= 0;
    if (w) ok = fclose(w) == 0 && ok;
    size_t cap = 4096, len = 0;
    char *rest = malloc(cap), last[104] = "\x01";   /* what is kept as it was, by section */
    for (int pass = 0; pass < 2 && ok && rest; pass++) {
        char section[104] = "";
        for (int i = 0; i < n && ok; i++) {
            char buf[512], *key, *value;
            memcpy(buf, lines[i], sizeof buf);
            if (split_line(buf, &key, &value, section, sizeof section) != 1) continue;
            SrSet set[SR_MAX];
            int nset, kind = sr_line(section, key, value, set, &nset);
            if (!_stricmp(section, "keyboard")) {
                if (!_stricmp(key, "movement")) kb_moved = 1;
                else if (kb_index(KB_KEYBOARD, key) >= 0 || !_strnicmp(key, "STICK_", 6)) kb_keys = 1;
            }
            if (kind == LINE_OURS && pass == 0 && known_section(section) && _strnicmp(section, "type ", 5)) {
                ok = settings_ini_set(tmp, section, key, value);   /* (one of this file's keys there already) */
                carried++;
                continue;
            }
            for (int k = 0; k < nset && ok; k++)
                if (set[k].late == pass) { ok = settings_ini_set(tmp, set[k].section, set[k].key, set[k].value); carried++; }
            if (pass == 0 && section[0] && (kind == LINE_KEPT || kind == LINE_PART || kind == LINE_OURS)) {
                if (len + strlen(section) + strlen(key) + strlen(value) + 16 > cap) {
                    char *more = realloc(rest, cap *= 2);
                    if (!more) { ok = 0; break; }
                    rest = more;
                }
                if (strcmp(section, last)) len += (size_t)sprintf(rest + len, "[%s]\n", section);
                snprintf(last, sizeof last, "%s", section);
                len += (size_t)sprintf(rest + len, "%s%s = %s\n", kind == LINE_PART ? "; " : "", key, value);
                kept++;
            }
        }
    }
    if (ok && kb_keys && !kb_moved) ok = settings_ini_set(tmp, "keyboard", "movement", "full");   /* (as config_set has it) */
    if (ok && rest && len && (w = fopen(tmp, "a")) != NULL) {
        ok = fprintf(w, "\n; ---- ssbu-recomp's settings this port has none for yet, as they were in %s\n"
                        "; (a line it reads only in part: as a comment). That file is kept as it was.\n%.*s", from, (int)len, rest) > 0;
        ok = fclose(w) == 0 && ok;
    } else if (len) ok = 0;
    free(rest);
    free(lines);
    ok = ok && MoveFileExA(tmp, to, MOVEFILE_WRITE_THROUGH);
    if (!ok) { fprintf(stderr, "[input] cannot write %s from %s\n", to, from); remove(tmp); return 0; }
    fprintf(stderr, "[input] %s: ssbu-recomp's %s in this port's terms (%d setting%s; %d line%s kept as written)\n", to, from, carried,
            carried == 1 ? "" : "s", kept, kept == 1 ? "" : "s");
    return 1;
}

static void config_load(void) {
    kb_defaults();
    const char *env = getenv("SSBU_CONTROLLERS");
    snprintf(cfg.path, sizeof cfg.path, "%s", env && *env ? env : config_path(CONFIG_CONTROLLERS));
    FILE *f = fopen(cfg.path, "r");
    if (!f && !(env && *env)) {
        FILE *w = fopen(cfg.path, "w");
        if (w) { fputs(DEFAULT_INI, w); fclose(w); fprintf(stderr, "[input] wrote the default %s\n", cfg.path); }
        f = fopen(cfg.path, "r");
    }
    if (f) { config_parse(f); fclose(f); }
}

/* ---- devices ------------------------------------------------------------------------- */
typedef struct Dev {
    int used, slot;               /* slot -1: no free player */
    int xinput;                   /* XInput user index, or -1 for an SDL pad */
    int usb;                      /* hle_padusb.c's port + 1, or 0 */
    int ble;                      /* hle_padble.c's port + 1, or 0 */
    unsigned ble_gen;             /* (ble) the port's pad this is (a Joy-Con pair split or joined is another) */
    LONG vib_seen;                /* (ble) the slot's vibration last sent (pad_vibration's count) */
    int vib_live;                 /* (ble) what was last sent rumbles */
    int exact;                    /* (usb) the sticks are already the console's (gc_switch): the #153 defaults below don't apply */
    int dz_default, outer_default;  /* the dead zone / outer zone are the GameCube defaults (10 / 98), not a choice */
#ifdef SSBU_HAVE_SDL3
    SDL_JoystickID id;
    SDL_Gamepad *gp;
#elif defined SSBU_HAVE_SDL2
    SDL_JoystickID id;
    SDL_GameController *gp;
#endif
    char guid[40], name[96], type[24], serial[64], path[192];
    int deadzone, rumble, trigger, layout;
    int outer, invert, dpad_moves, stick_taunts;   /* (DevCfg's) */
    int deadzone_r, outer_r;      /* the right stick's own; -1: as the left's */
    int gc;                       /* plays as a GameCube controller */
    int labels[4], has_labels;    /* the letters on its face buttons (dev_configure) */
    char section[96];             /* the [device ...] it takes settings from ("" = only default) */
    Mapping map;
    u16 sent_low, sent_high;      /* rumble last sent, and when */
    ULONGLONG sent_at;
    i32 axis_lo[RA_COUNT], axis_hi[RA_COUNT];   /* the least and most each raw axis has read */
    int axes_seen;                /* axis_lo/hi hold a first read */
    volatile LONG axes_reset;     /* pad_reset_axes asked: they start over from the next read */
    i32 cal[2][PAD_CAL_N]; u8 has_cal[2];   /* each stick's calibration (dev_configure) */
    char cal_unit[96];            /* the serial: or path: section that has one for this very unit, or "" */
    volatile LONG cal_ask;        /* pad_cal_start 1, pad_cal_stop -1 */
    struct Cal { int phase, n; ULONGLONG since; i32 lo[4], hi[4]; long long sum[4]; i32 cal[2][PAD_CAL_N]; u32 turn[2]; float far_[2][PAD_CAL_TURNS]; } cal_run;
    int jc;                       /* (SDL) a Switch 1 Joy-Con read on its own (jc_split_on): 1 left, 2 right, else 0 */
    int jc_mate;                  /* (jc) the other Joy-Con of its pair: its devs[] index + 1, or 0 alone */
    int jc_solo;                  /* (jc) split by its player: it does not join the next Joy-Con that comes */
    int jc_hold, jc_hold_done;    /* (jc) the gesture held now (JC_SPLIT, JC_JOIN), and whether it acted */
    ULONGLONG jc_since;           /* (jc) since when */
} Dev;

static Dev devs[16];
static struct Known { char guid[40], serial[64], path[192]; int slot; } known[32];
static int nknown;

/* Two names alike but for case and runs of spaces (a section's name has its spaces made one). */
static int name_eq(const char *a, const char *b) {
    for (;;) {
        int sa = 0, sb = 0;
        while (*a == ' ' || *a == '	') { a++; sa = 1; }
        while (*b == ' ' || *b == '	') { b++; sb = 1; }
        if (!*a || !*b) return !*a && !*b;
        if (sa != sb) return 0;
        if (tolower((unsigned char)*a) != tolower((unsigned char)*b)) return 0;
        a++; b++;
    }
}

/* A pad's own unit, for two that report the same GUID: `serial:<its serial number>`, else `path:<8 hex digits>`,
 * a hash of its device path (the USB port it is plugged into). The settings menu writes one into [players] only when
 * GUIDs repeat; dev_matches takes them too (also in [general] ignore). */
static void dev_path_tag(const char *path, char out[12]) {
    unsigned h = 2166136261u;   /* FNV-1a */
    for (const unsigned char *c = (const unsigned char *)path; *c; c++) h = (h ^ *c) * 16777619u;
    snprintf(out, 12, "%08x", h);
}

static int dev_matches(const Dev *d, const char *what) {
    if (!*what) return 0;
    if (!_strnicmp(what, "serial:", 7)) return *d->serial && !_stricmp(what + 7, d->serial);
    if (!_strnicmp(what, "path:", 5)) {
        char tag[12];
        if (!*d->path) return 0;
        dev_path_tag(d->path, tag);
        return !_stricmp(what + 5, tag);
    }
    return !_stricmp(what, d->guid) || name_eq(what, d->name) || !_stricmp(what, d->type);
}

/* controllers.ini's [general] ignore names this pad: it stays open as no player (so it is not opened
 * again at every scan), and the log says so once. */
static int dev_ignored(Dev *d) {
    for (int i = 0; i < cfg.nignore; i++)
        if (dev_matches(d, cfg.ignore[i])) {
            d->slot = -1;
            fprintf(stderr, "[input] \"%s\" (%s, GUID %s) ignored (controllers.ini: ignore = %s)\n", d->name, d->type, d->guid, cfg.ignore[i]);
            return 1;
        }
    return 0;
}

/* A GameCube controller: SDL's type for one, or (SDL2, adapters in PC mode) a name that says so. */
static int dev_is_gamecube(const Dev *d) {
    if (!_stricmp(d->type, "gamecube")) return 1;
    for (const char *s = d->name; *s; s++)
        if (!_strnicmp(s, "gamecube", 8)) return 1;
    return 0;
}

/* The settings of one pad: built-in defaults, then [device default], then each [device ...] that names it, from the
 * least exact to the most: its type's, its name's, its GUID's. Each sets only what it names, so a remap made for every
 * Xbox pad ([device xboxone]) stays when the menu gives this one pad a setting of its own (issue #320). `labels`
 * gives the console button each face button is printed with (N_A..N_Y), or -1 each when the pad has no such letters. */
static void dev_configure(Dev *d, const int labels[4]) {
    if (labels && labels != d->labels) { memcpy(d->labels, labels, sizeof d->labels); d->has_labels = 1; }
    else if (!labels) d->has_labels = 0;
    const DevCfg *layers[4] = {&cfg.def, NULL, NULL, NULL}, *best = NULL;
    for (int i = 0; i < cfg.ndev; i++) {
        const char *m = cfg.dev[i].match;
        if (!layers[1] && !_stricmp(m, d->type)) layers[1] = &cfg.dev[i];
        if (!layers[2] && name_eq(m, d->name)) layers[2] = &cfg.dev[i];
        if (!layers[3] && !_stricmp(m, d->guid)) layers[3] = &cfg.dev[i];
    }
    for (int l = 3; l >= 1 && !best; l--) best = layers[l];
    int own_dz = 0, own_outer = 0;   /* (a pad's own section, not [device default], chose them) */
    for (int l = 1; l < 4; l++) if (layers[l]) { own_dz |= layers[l]->deadzone >= 0; own_outer |= layers[l]->outer >= 0; }
    snprintf(d->section, sizeof d->section, "%s", best ? best->match : "");
    int layout = 0, style = 0, gamecube = dev_is_gamecube(d);
    d->deadzone = 0; d->rumble = 100; d->trigger = 25; d->outer = 100; d->invert = 0; d->dpad_moves = 0; d->stick_taunts = 0;
    d->deadzone_r = d->outer_r = -1;
    for (int l = 0; l < 4; l++) {
        if (!layers[l]) continue;
        if (layers[l]->outer >= 0) d->outer = layers[l]->outer;
        if (layers[l]->deadzone_r >= 0) d->deadzone_r = layers[l]->deadzone_r;
        if (layers[l]->outer_r >= 0) d->outer_r = layers[l]->outer_r;
        if (layers[l]->invert >= 0) d->invert = layers[l]->invert;
        if (layers[l]->stick_taunts >= 0) d->stick_taunts = layers[l]->stick_taunts;
        if (layers[l]->dpad_moves >= 0) d->dpad_moves = layers[l]->dpad_moves;
        if (layers[l]->layout >= 0) layout = layers[l]->layout;
        if (layers[l]->style >= 0) style = layers[l]->style;
        if (layers[l]->deadzone >= 0) d->deadzone = layers[l]->deadzone;
        if (layers[l]->rumble >= 0) d->rumble = layers[l]->rumble;
        if (layers[l]->trigger >= 0) d->trigger = layers[l]->trigger;
    }
    /* (a calibration is one unit's: where two pads share a GUID, the menu keeps it under the pad's serial number or port,
     * as [players] names such a pad, and that one is the most exact) */
    const DevCfg *unit = NULL;
    for (int i = 0; i < cfg.ndev; i++) {
        const DevCfg *c = &cfg.dev[i];
        if ((!_strnicmp(c->match, "serial:", 7) || !_strnicmp(c->match, "path:", 5)) && (c->has_cal[0] || c->has_cal[1]) && dev_matches(d, c->match)) unit = c;
    }
    snprintf(d->cal_unit, sizeof d->cal_unit, "%s", unit ? unit->match : "");
    d->has_cal[0] = d->has_cal[1] = 0;
    for (int l = 0; l < 5; l++) {
        const DevCfg *c = l < 4 ? layers[l] : unit;
        for (int k = 0; k < 2 && c; k++)
            if (c->has_cal[k]) { d->has_cal[k] = c->has_cal[k] > 0; memcpy(d->cal[k], c->cal[k], sizeof d->cal[k]); }
    }
    /* (issue #153: a GameCube stick's dashes came out uneven with no dead zone and the whole travel; testers measured
     * missed dashes 12 % -> 1 % with ssbu-recomp's 10 / 98. A GameCube pad gets those unless its own section sets them;
     * [general]'s 0 / 100 - the file's defaults - don't count as a choice for it) */
    if (gamecube) {
        d->dz_default = d->outer_default = 0;
        if (!own_dz && d->deadzone == 0) { d->deadzone = 10; d->dz_default = 1; }
        if (!own_outer && d->outer == 100) { d->outer = 98; d->outer_default = 1; }
    }
    /* positional: the console's A is the right face button, B the bottom, X the top, Y the left */
    static const struct { int npad; Source src; } POSITIONAL[16] = {
        {N_A, {SRC_BUTTON, RB_EAST}}, {N_B, {SRC_BUTTON, RB_SOUTH}}, {N_X, {SRC_BUTTON, RB_NORTH}}, {N_Y, {SRC_BUTTON, RB_WEST}},
        {N_LSTICK, {SRC_BUTTON, RB_LEFT_STICK}}, {N_RSTICK, {SRC_BUTTON, RB_RIGHT_STICK}},
        {N_L, {SRC_BUTTON, RB_LEFT_SHOULDER}}, {N_R, {SRC_BUTTON, RB_RIGHT_SHOULDER}},
        {N_ZL, {SRC_TRIGGER, RA_LEFT_TRIGGER}}, {N_ZR, {SRC_TRIGGER, RA_RIGHT_TRIGGER}},
        {N_PLUS, {SRC_BUTTON, RB_START}}, {N_MINUS, {SRC_BUTTON, RB_BACK}},
        {N_LEFT, {SRC_BUTTON, RB_DPAD_LEFT}}, {N_UP, {SRC_BUTTON, RB_DPAD_UP}},
        {N_RIGHT, {SRC_BUTTON, RB_DPAD_RIGHT}}, {N_DOWN, {SRC_BUTTON, RB_DPAD_DOWN}},
    };
    d->layout = layout;
    memset(&d->map, 0, sizeof d->map);
    for (int i = 0; i < 16; i++) { d->map.src[POSITIONAL[i].npad][0] = POSITIONAL[i].src; d->map.n[POSITIONAL[i].npad] = 1; }
    /* A GameCube controller goes by its letters: SDL puts A at the bottom, X right, B left, Y on top. */
    static const int GAMECUBE_LABELS[4] = {N_A, N_X, N_B, N_Y};
    int lettered = labels && labels[0] >= 0 && labels[1] >= 0 && labels[2] >= 0 && labels[3] >= 0;
    if (gamecube && !lettered) { labels = GAMECUBE_LABELS; lettered = 1; }
    if ((layout == 1 || gamecube) && lettered)
        for (int f = 0; f < 4; f++) {   /* faces in RB_SOUTH..RB_NORTH order */
            d->map.src[labels[f]][0] = (Source){SRC_BUTTON, (u8)(RB_SOUTH + f)};
            d->map.n[labels[f]] = 1;
        }
    /* As a GameCube controller, L and R are the triggers (with the clicks at their bottoms), and Z
     * is the console's ZR, as a GameCube npad reports it: the right bumper (a GameCube controller's
     * only one), or the left one on other pads. There is no ZL. */
    d->gc = style == 2 || (style == 0 && gamecube);
    /* (a GameCube controller's L and R are counted pressed by the game itself, past 0x27FF: 31 %, the default here; the
     * file's 25 is every pad's default and does not count as a choice for it) */
    if (d->gc && d->trigger == 25) d->trigger = 31;   /* (25 was every pad's default, and the menu once wrote it into pad sections: not a choice) */
    if (d->gc) {
        d->map.src[N_L][0] = (Source){SRC_TRIGGER, RA_LEFT_TRIGGER}; d->map.src[N_L][1] = (Source){SRC_BUTTON, RB_MISC3};
        d->map.src[N_R][0] = (Source){SRC_TRIGGER, RA_RIGHT_TRIGGER}; d->map.src[N_R][1] = (Source){SRC_BUTTON, RB_MISC4};
        d->map.src[N_ZR][0] = (Source){SRC_BUTTON, RB_RIGHT_SHOULDER}; d->map.src[N_ZR][1] = (Source){SRC_BUTTON, RB_LEFT_SHOULDER};
        d->map.n[N_L] = d->map.n[N_R] = d->map.n[N_ZR] = 2;
        d->map.n[N_ZL] = 0;
    }
    for (int l = 0; l < 4; l++)
        for (int b = 0; layers[l] && b < 16; b++)
            if (layers[l]->has_map[b]) {
                memcpy(d->map.src[b], layers[l]->map[b], sizeof d->map.src[b]);
                d->map.n[b] = layers[l]->nmap[b];
            }
}

/* Which player a newly connected pad becomes; -1 when all are taken. */
static int dev_assign(const Dev *d) {
    int taken[PAD_SLOTS] = {0};
    for (int i = 0; i < (int)(sizeof devs / sizeof *devs); i++)
        if (devs[i].used && &devs[i] != d && devs[i].slot >= 0) taken[devs[i].slot] = 1;
    /* (a pin naming this very unit wins over a GUID, name or type one that happens to match it too) */
    for (int s = 0; s < PAD_SLOTS; s++)
        if (!taken[s] && (!_strnicmp(cfg.pin[s], "serial:", 7) || !_strnicmp(cfg.pin[s], "path:", 5)) && dev_matches(d, cfg.pin[s])) return s;
    for (int s = 0; s < PAD_SLOTS; s++)
        if (!taken[s] && dev_matches(d, cfg.pin[s])) return s;
    for (int pass = 0; pass < 3; pass++)
        for (int k = 0; k < nknown; k++) {
            const struct Known *e = &known[k];
            if (strcmp(e->guid, d->guid) || taken[e->slot]) continue;
            if ((pass == 0 && *d->serial && !strcmp(e->serial, d->serial)) || (pass == 1 && *d->path && !strcmp(e->path, d->path)) ||
                (pass == 2 && !*cfg.pin[e->slot]))
                return e->slot;
        }
    for (int s = 0; s < PAD_SLOTS; s++)
        if (!taken[s] && !*cfg.pin[s]) return s;
    return -1;
}

static void dev_remember(const Dev *d) {
    for (int k = 0; k < nknown; k++)
        if (!strcmp(known[k].guid, d->guid) && known[k].slot == d->slot) {
            snprintf(known[k].serial, sizeof known[k].serial, "%s", d->serial);
            snprintf(known[k].path, sizeof known[k].path, "%s", d->path);
            return;
        }
    struct Known *e = &known[nknown < (int)(sizeof known / sizeof *known) ? nknown++ : (int)(sizeof known / sizeof *known) - 1];
    snprintf(e->guid, sizeof e->guid, "%s", d->guid);
    snprintf(e->serial, sizeof e->serial, "%s", d->serial);
    snprintf(e->path, sizeof e->path, "%s", d->path);
    e->slot = d->slot;
}

/* A pad's raw report in the console's terms. */
static void stick(int deadzone, int outer, i32 x, i32 y_down, i32 *ox, i32 *oy) {
    double fx = x, fy = -(double)y_down, r = sqrt(fx * fx + fy * fy), max = 32767.0, dz = deadzone / 100.0 * max;
    double edge = (outer > 0 && outer < 100 ? outer : 100) / 100.0 * max;   /* (from here on: fully pushed) */
    if (edge <= dz) edge = max;
    if (r <= dz || r == 0) { *ox = *oy = 0; return; }
    double scale = dz > 0 || edge < max ? (r - dz) / (edge - dz) * max / r : 1.0;
    if (r * scale > max) scale = max / r;   /* inside the circle, as the console reports */
    *ox = (i32)lround(fx * scale);
    *oy = (i32)lround(fy * scale);
}

/* GameCube adapters in PC mode (Mayflash 0079:1844 and clones, read by SDL as an ordinary joystick): the adapter scales each
 * stick so that its own rim is the whole 0-255 range (notch test 11-16: about 1.3 times the Wii U mode's counts on the left
 * stick, about 1.5 times on the C-stick, clipped at both ends), so the console's counts cannot be read back exactly. An
 * estimate: the typical rim of a GameCube stick, 100 counts left and 87 for the C-stick, turned into counts and then
 * scaled as the console does (56 and 44, see padusb_set_switch). The Wii U mode stays the exact one. */
static int gc_switch_on(void) {
    static int env = -2;
    if (env == -2) { const char *e = getenv("SSBU_GC_SWITCH"); env = e && !strcmp(e, "0") ? 0 : e && !strcmp(e, "1") ? 1 : -1; }
    return env >= 0 ? env : cfg.gc_switch;
}
static int dev_gc_pcmode(const Dev *d) {
    /* (GUID bytes 4-5: vendor 0x0079, 6-7 reserved, 8-9 product, little endian: 0x1844 / 0x1846 are the Mayflash-style adapters) */
    return !d->usb && d->gc && strlen(d->guid) >= 20 && !_strnicmp(d->guid + 8, "7900", 4) && (!_strnicmp(d->guid + 16, "4418", 4) || !_strnicmp(d->guid + 16, "4618", 4));
}
static void pcmode_stick(i32 x, i32 y_down, int rim, int n, i32 *ox, i32 *oy) {
    long cx = lround(x * (double)rim / 32767.0), cy = lround(-(double)y_down * rim / 32767.0), r2 = cx * cx + cy * cy, v, w;
    if (r2 <= (long)n * n) { v = cx * 32767L / n; w = cy * 32767L / n; }
    else { double r = sqrt((double)r2); v = (long)(cx * 32767.0 / r); w = (long)(cy * 32767.0 / r); }
    *ox = (i32)(v > 32767 ? 32767 : v < -32767 ? -32767 : v);
    *oy = (i32)(w > 32767 ? 32767 : w < -32767 ? -32767 : w);
}

/* As a GameCube controller, L and R are analog: the furthest-pulled of their controls (a button
 * counts as fully pulled). The game makes the buttons out of them itself. */
static i32 dev_trigger(const Dev *d, const Raw *raw, int b) {
    i32 v = 0;
    for (int j = 0; j < d->map.n[b]; j++) {
        Source s = d->map.src[b][j];
        i32 t = s.kind == SRC_TRIGGER ? raw->axis[s.index] : s.kind == SRC_BUTTON && raw->buttons >> s.index & 1 ? 32767 : 0;
        if (t > v) v = t > 32767 ? 32767 : t;
    }
    return v;
}

/* A GameCube controller's analog L / R with its press point moved: at pct % the game counts it pressed (31: as it is). */
static i32 gc_press(i32 v, int pct) {
    if (pct == 31) return v;
    i32 thr = pct * 32767 / 100;
    return v >= thr ? (v > 0x27FF ? v : 0x2800) : (v > 0x27FF ? 0x27FF : v);
}

/* ---- a pad's own calibration (Esc > Controllers > Customize controller > Sticks) -------------------
 * [device ...] left_calibration / right_calibration = centre x, centre y, reach left, right, up, down, in the pad's own
 * numbers (+y down). Each half of an axis is scaled by its own reach, so a stick that rests off centre or stops short on one side
 * still gives 0 let go and 32767 pushed all the way. What goes past the edge is cut to the circle by stick(). */
static void cal_apply(const i32 c[PAD_CAL_N], i32 *x, i32 *y) {
    double dx = *x - c[0], dy = *y - c[1];
    *x = (i32)lround(dx * 32767.0 / c[dx < 0 ? 2 : 3]);
    *y = (i32)lround(dy * 32767.0 / c[dy < 0 ? 4 : 5]);
}

/* One read while a calibration is measured, at time now (ms). */
static void cal_measure(Dev *d, const Raw *raw, ULONGLONG now) {
    struct Cal *c = &d->cal_run;
    LONG ask = InterlockedExchange(&d->cal_ask, 0);
    if (ask) { memset(c, 0, sizeof *c); c->phase = ask > 0 ? PAD_CAL_CENTRE : PAD_CAL_OFF; }
    if (c->phase == PAD_CAL_CENTRE) {
        int still = c->n > 0;
        for (int a = 0; a < 4; a++) {
            i32 v = raw->axis[a];
            if (still && v < c->lo[a]) c->lo[a] = v;
            if (still && v > c->hi[a]) c->hi[a] = v;
            if (abs(v) > CAL_OFF_CENTRE || c->hi[a] - c->lo[a] > CAL_STILL) still = 0;
        }
        if (!still) {   /* (the first read, or a stick is held or moved: the second starts over) */
            for (int a = 0; a < 4; a++) { c->lo[a] = c->hi[a] = raw->axis[a]; c->sum[a] = 0; }
            c->n = 0;
            c->since = now;
        }
        for (int a = 0; a < 4; a++) c->sum[a] += raw->axis[a];
        c->n++;
        if (now - c->since < 1000 || c->n < 20) return;
        for (int k = 0; k < 2; k++)
            for (int i = 0; i < 2; i++) c->cal[k][i] = (i32)lround((double)c->sum[k * 2 + i] / c->n);
        c->phase = PAD_CAL_REACH;
    } else if (c->phase == PAD_CAL_REACH)
        for (int k = 0; k < 2; k++) {
            i32 x = raw->axis[k * 2] - c->cal[k][0], y = raw->axis[k * 2 + 1] - c->cal[k][1], *reach = &c->cal[k][2];
            if (-x > reach[0]) reach[0] = -x;
            if (x > reach[1]) reach[1] = x;
            if (-y > reach[2]) reach[2] = -y;
            if (y > reach[3]) reach[3] = y;
            double r = hypot(x, y), most = 0;
            int t = (int)lround(atan2(y, x) * PAD_CAL_TURNS / 6.283185307179586) & (PAD_CAL_TURNS - 1);
            if (r > c->far_[k][t]) c->far_[k][t] = (float)r;
            for (int i = 0; i < PAD_CAL_TURNS; i++) if (c->far_[k][i] > most) most = c->far_[k][i];
            c->turn[k] = 0;   /* (pushed all the way: about as far as it ever went, so half pushes do not count once it has been to the edge) */
            for (int i = 0; i < PAD_CAL_TURNS; i++)
                if (c->far_[k][i] >= CAL_REACH_LEAST * 1.1 && c->far_[k][i] >= most * 0.7) c->turn[k] |= 1u << i;
        }
}

static void dev_state(Dev *d, const Raw *raw, PadState *o) {
    cal_measure(d, raw, GetTickCount64());
    if (!d->axes_seen || InterlockedExchange(&d->axes_reset, 0)) {
        memcpy(d->axis_lo, raw->axis, sizeof d->axis_lo);
        memcpy(d->axis_hi, raw->axis, sizeof d->axis_hi);
        d->axes_seen = 1;
    } else
        for (int a = 0; a < RA_COUNT; a++) {
            if (raw->axis[a] < d->axis_lo[a]) d->axis_lo[a] = raw->axis[a];
            if (raw->axis[a] > d->axis_hi[a]) d->axis_hi[a] = raw->axis[a];
        }
    i32 threshold = d->trigger * 32767 / 100;
    o->connected = 1;
    o->gc = (u32)d->gc;
    o->buttons = 0;
    o->lt = d->gc ? gc_press(dev_trigger(d, raw, N_L), d->trigger) : 0;
    o->rt = d->gc ? gc_press(dev_trigger(d, raw, N_R), d->trigger) : 0;
    for (int b = 0; b < 16; b++)
        for (int j = 0; j < d->map.n[b] && !(d->gc && (b == N_L || b == N_R)); j++) {
            Source s = d->map.src[b][j];
            if ((s.kind == SRC_BUTTON && raw->buttons >> s.index & 1) || (s.kind == SRC_TRIGGER && raw->axis[s.index] >= threshold)) {
                o->buttons |= 1ull << b;
                break;
            }
        }
    i32 ax[4] = {raw->axis[RA_LEFTX], raw->axis[RA_LEFTY], raw->axis[RA_RIGHTX], raw->axis[RA_RIGHTY]};
    for (int k = 0; k < 2; k++)
        if (d->has_cal[k] && !d->usb) cal_apply(d->cal[k], &ax[k * 2], &ax[k * 2 + 1]);   /* (usb: hle_padusb.c measures its own) */
    for (int a = 0; a < 4; a++)
        if (d->invert >> a & 1) ax[a] = ax[a] <= -32768 ? 32767 : -ax[a];
    /* (the console's own numbers need no zone of ours: the defaults of #153 stand aside for them, a zone the player set stays) */
    /* (a dead zone or outer zone the player set stays, as for the Wii U mode: then the stick goes the earlier way) */
    int pc = gc_switch_on() && dev_gc_pcmode(d) && d->dz_default && d->outer_default && d->deadzone_r < 0 && d->outer_r < 0;
    int dz = d->exact && d->dz_default ? 0 : d->deadzone, outer = d->exact && d->outer_default ? 100 : d->outer;
    int dz_r = d->deadzone_r >= 0 ? d->deadzone_r : dz, outer_r = d->outer_r >= 0 ? d->outer_r : outer;   /* (the right stick's own, if set) */
    /* (a calibrated stick's own reach is the whole way already: the range that the launcher's Calibrate measured for the
     * same short reach would shorten it a second time) */
    if (!d->usb && d->has_cal[0]) outer = 100;
    if (!d->usb && d->has_cal[1]) outer_r = 100;
    if (pc) {
        pcmode_stick(ax[0], ax[1], 100, 56, &o->lx, &o->ly);
        pcmode_stick(ax[2], ax[3], 87, 44, &o->rx, &o->ry);
    } else {
        stick(dz, outer, ax[0], ax[1], &o->lx, &o->ly);
        stick(dz_r, outer_r, ax[2], ax[3], &o->rx, &o->ry);
    }
    u64 taunts = 0;
    if (d->stick_taunts) {   /* the left stick's directions as the D-pad's buttons (the taunts); past half way, the stick itself goes still */
        if (o->ly > 16383) taunts |= 1ull << N_UP;
        if (o->ly < -16383) taunts |= 1ull << N_DOWN;
        if (o->lx < -16383) taunts |= 1ull << N_LEFT;
        if (o->lx > 16383) taunts |= 1ull << N_RIGHT;
        o->lx = o->ly = 0;
    }
    if (d->dpad_moves) {   /* the D-pad as the left stick: full tilt (diagonals on the circle), the larger of it and the stick wins */
        int dx = (int)(o->buttons >> N_RIGHT & 1) - (int)(o->buttons >> N_LEFT & 1), dy = (int)(o->buttons >> N_UP & 1) - (int)(o->buttons >> N_DOWN & 1);
        i32 mag = dx && dy ? 23170 : 32767, vx = dx * mag, vy = dy * mag;
        if (abs(vx) > abs(o->lx)) o->lx = vx;
        if (abs(vy) > abs(o->ly)) o->ly = vy;
        o->buttons &= ~(1ull << N_UP | 1ull << N_DOWN | 1ull << N_LEFT | 1ull << N_RIGHT);
    }
    o->buttons |= taunts;
}

/* ---- the slot table, shared with guest threads ------------------------------------- */
static SRWLOCK lock = SRWLOCK_INIT;
static PadState slots[PAD_SLOTS];
static char slot_names[PAD_SLOTS][48];
static PadInfo slot_info[PAD_SLOTS];
static float rumble_amp[PAD_SLOTS][2];
static ULONGLONG rumble_at[PAD_SLOTS];
static float vib_values[PAD_SLOTS][2][4];   /* (pad_vibration) the game's last VibrationValue of each side, as it sent it */
static LONG vib_count[PAD_SLOTS];
static ULONGLONG vib_at[PAD_SLOTS];

/* What the settings menu shows of a pad, and its controls as pressed now (PAD_RAW_*). */
static void dev_info(const Dev *d, const Raw *raw, PadInfo *o) {
    o->connected = 1;
    o->slot = d->slot;
    snprintf(o->name, sizeof o->name, "%s", d->name);
    snprintf(o->type, sizeof o->type, "%s", d->type);
    snprintf(o->guid, sizeof o->guid, "%s", d->guid);
    {   /* what [players] should name it: its GUID, or its own unit when another pad reports the same GUID */
        int twin = 0, same_serial = 0;
        for (int i = 0; i < (int)(sizeof devs / sizeof *devs); i++) {
            int t = devs[i].used && &devs[i] != d && devs[i].xinput < 0 && d->xinput < 0 && !strcmp(devs[i].guid, d->guid);
            twin |= t;
            same_serial |= t && !_stricmp(devs[i].serial, d->serial);   /* (cheap pads all report one serial) */
        }
        /* (a serial the ini cannot hold back as it was - spaces at its ends, ; or # - is no use either) */
        size_t sl = strlen(d->serial);
        int plain = sl && !strchr(" \t\r\n", d->serial[0]) && !strchr(" \t\r\n", d->serial[sl - 1]) && !strpbrk(d->serial, ";#");
        for (const unsigned char *c = (const unsigned char *)d->serial; *c; c++) if (*c < 0x20) plain = 0;   /* (a control character would break the line) */
        int serial_ok = plain && !same_serial;
        char tag[12];
        if (twin && serial_ok) snprintf(o->pin, sizeof o->pin, "serial:%s", d->serial);
        else if (twin && *d->path) { dev_path_tag(d->path, tag); snprintf(o->pin, sizeof o->pin, "path:%s", tag); }
        else snprintf(o->pin, sizeof o->pin, "%s", d->guid);
        /* (its own unit whether or not a twin is connected now: the Switch player page counts a claim by it) */
        if (*d->path) { dev_path_tag(d->path, tag); snprintf(o->unit, sizeof o->unit, "path:%s", tag); }   /* (unique, and the same with or without a twin) */
        else if (plain) snprintf(o->unit, sizeof o->unit, "serial:%s", d->serial);
        else snprintf(o->unit, sizeof o->unit, "%s", d->guid);
    }
    snprintf(o->section, sizeof o->section, "%s", d->section);
    o->layout = d->layout; o->deadzone = d->deadzone; o->rumble = d->rumble; o->trigger = d->trigger; o->dpad_moves = d->dpad_moves; o->stick_taunts = d->stick_taunts;
    o->xinput = d->xinput >= 0;
    for (int b = 0; b < 16; b++) {
        int n = 0;
        o->map[b][0] = 0;
        for (int j = 0; j < d->map.n[b]; j++) {
            Source src = d->map.src[b][j];
            const char *name = src.kind == SRC_TRIGGER ? (src.index == RA_LEFT_TRIGGER ? "lefttrigger" : "righttrigger") : RAW_BUTTON_NAMES[src.index];
            n += snprintf(o->map[b] + n, sizeof o->map[b] - (size_t)n, "%s%s", n ? ", " : "", name);
            if (n >= (int)sizeof o->map[b]) break;
        }
        if (!o->map[b][0]) snprintf(o->map[b], sizeof o->map[b], "none");
    }
    o->raw = raw->buttons & ((1u << RB_COUNT) - 1);
    if (raw->axis[RA_LEFT_TRIGGER] > 16384) o->raw |= PAD_RAW_LEFT_TRIGGER;
    if (raw->axis[RA_RIGHT_TRIGGER] > 16384) o->raw |= PAD_RAW_RIGHT_TRIGGER;
    o->gc = d->gc;
    o->dz_default = d->dz_default;
    o->pc_mode = dev_gc_pcmode(d);
    o->pc_scaled = o->pc_mode && gc_switch_on() && d->dz_default && d->outer_default && d->deadzone_r < 0 && d->outer_r < 0;   /* (as dev_state) */
    o->usb_port = d->usb - 1;
    memcpy(o->axis, raw->axis, sizeof o->axis);
    memcpy(o->axis_lo, d->axis_lo, sizeof o->axis_lo);
    memcpy(o->axis_hi, d->axis_hi, sizeof o->axis_hi);
    o->calibrated = d->usb ? 0 : d->has_cal[0] | d->has_cal[1] << 1;
    snprintf(o->cal_section, sizeof o->cal_section, "%s", *d->cal_unit ? d->cal_unit : *o->pin ? o->pin : d->name);
    o->cal_phase = d->cal_run.phase;
    memcpy(o->cal_turn, d->cal_run.turn, sizeof o->cal_turn);
    memcpy(o->cal, d->cal_run.cal, sizeof o->cal);
}

static void publish(const PadState fresh[PAD_SLOTS], const char names[PAD_SLOTS][48], const PadInfo info[PAD_SLOTS]) {
    AcquireSRWLockExclusive(&lock);
    memcpy(slots, fresh, sizeof slots);
    memcpy(slot_names, names, sizeof slot_names);
    memcpy(slot_info, info, sizeof slot_info);
    ReleaseSRWLockExclusive(&lock);
}

/* What a pad's motors should do now: the game's amplitude per side (left = the low-frequency,
 * heavy motor of an Xbox-style pad), scaled by the pad's strength; nothing when the game has not
 * sent a value for 3 s. Returns whether it should be sent now: on a change (at most every 10 ms)
 * and every 100 ms while running, as each send lasts 200 ms. */
static int rumble_due(Dev *d, ULONGLONG now, u16 *low, u16 *high) {
    float l, r;
    ULONGLONG at;
    AcquireSRWLockShared(&lock);
    l = rumble_amp[d->slot][0]; r = rumble_amp[d->slot][1]; at = rumble_at[d->slot];
    ReleaseSRWLockShared(&lock);
    if (now - at > 3000 || !cfg.rumble) l = r = 0;
    l = l < 0 ? 0 : l > 1 ? 1 : l;
    r = r < 0 ? 0 : r > 1 ? 1 : r;
    *low = (u16)(l * 65535.0f * d->rumble / 100);
    *high = (u16)(r * 65535.0f * d->rumble / 100);
    int changed = *low != d->sent_low || *high != d->sent_high;
    if ((changed && now - d->sent_at >= 10) || ((*low || *high) && now - d->sent_at >= 100)) {
        d->sent_low = *low; d->sent_high = *high; d->sent_at = now;
        return 1;
    }
    return 0;
}

static void log_connect(const Dev *d) {
    if (d->slot >= 0) {
        char tag[12] = "";
        if (*d->path) dev_path_tag(d->path, tag);
        fprintf(stderr, "[input] player %d: \"%s\" (%s, GUID %s%s%s%s%s)%s\n", d->slot + 1, d->name, d->type, d->guid,
                *d->serial ? ", serial " : "", d->serial, *tag ? ", path " : "", tag, d->gc ? ", as a GameCube controller" : "");
    }
    else fprintf(stderr, "[input] \"%s\" (%s) connected, but all 8 players are taken\n", d->name, d->type);
}

/* ---- XInput, when SDL3 is missing ------------------------------------------------------ */
typedef struct { WORD buttons; BYTE lt, rt; SHORT lx, ly, rx, ry; } XPad;
typedef struct { DWORD packet; XPad pad; } XState;
typedef struct { WORD left, right; } XVibration;
static DWORD (WINAPI *xinput_get_state)(DWORD, XState *);
static DWORD (WINAPI *xinput_set_state)(DWORD, XVibration *);

static void xinput_raw(const XPad *p, Raw *raw) {
    static const struct { WORD x; int rb; } MAP[] = {
        {0x1000, RB_SOUTH}, {0x2000, RB_EAST}, {0x4000, RB_WEST}, {0x8000, RB_NORTH}, {0x0020, RB_BACK}, {0x0010, RB_START},
        {0x0040, RB_LEFT_STICK}, {0x0080, RB_RIGHT_STICK}, {0x0100, RB_LEFT_SHOULDER}, {0x0200, RB_RIGHT_SHOULDER},
        {0x0001, RB_DPAD_UP}, {0x0002, RB_DPAD_DOWN}, {0x0004, RB_DPAD_LEFT}, {0x0008, RB_DPAD_RIGHT},
    };
    memset(raw, 0, sizeof *raw);
    for (u32 i = 0; i < sizeof MAP / sizeof *MAP; i++)
        if (p->buttons & MAP[i].x) raw->buttons |= 1u << MAP[i].rb;
    raw->axis[RA_LEFTX] = p->lx;
    raw->axis[RA_LEFTY] = p->ly == -32768 ? 32767 : -p->ly;   /* XInput's +y is up */
    raw->axis[RA_RIGHTX] = p->rx;
    raw->axis[RA_RIGHTY] = p->ry == -32768 ? 32767 : -p->ry;
    raw->axis[RA_LEFT_TRIGGER] = p->lt * 32767 / 255;
    raw->axis[RA_RIGHT_TRIGGER] = p->rt * 32767 / 255;
}

static int xinput_start(void) {
#ifdef _WIN32
    HMODULE m = LoadLibraryA("xinput1_4.dll");
    if (!m) m = LoadLibraryA("xinput9_1_0.dll");
    if (m) {
        xinput_get_state = (DWORD (WINAPI *)(DWORD, XState *))(void *)GetProcAddress(m, "XInputGetState");
        xinput_set_state = (DWORD (WINAPI *)(DWORD, XVibration *))(void *)GetProcAddress(m, "XInputSetState");
    }
#endif
    return xinput_get_state != NULL;
}

/* Pads 0-3 are players 1-4. A missing pad is asked for again every half second only: XInput is
 * slow to answer for an empty user index. */
static void xinput_poll(PadState fresh[PAD_SLOTS], char names[PAD_SLOTS][48], PadInfo info[PAD_SLOTS]) {
    static ULONGLONG retry[4];
    ULONGLONG now = GetTickCount64();
    for (int i = 0; i < 4; i++) {
        Dev *d = &devs[i];
        XState s;
        if (!d->used && now < retry[i]) continue;
        if (xinput_get_state((DWORD)i, &s)) {
            if (d->used) { fprintf(stderr, "[input] player %d: \"%s\" disconnected\n", d->slot + 1, d->name); d->used = 0; }
            retry[i] = now + 500;
            continue;
        }
        if (!d->used) {
            memset(d, 0, sizeof *d);
            d->used = 1; d->xinput = i; d->slot = i;
            snprintf(d->name, sizeof d->name, "XInput pad %d", i + 1);
            snprintf(d->type, sizeof d->type, "xinput");
            snprintf(d->guid, sizeof d->guid, "xinput%d", i);
            dev_configure(d, NULL);
            log_connect(d);
        }
        Raw raw;
        xinput_raw(&s.pad, &raw);
        dev_state(d, &raw, &fresh[i]);
        dev_info(d, &raw, &info[i]);
        snprintf(names[i], sizeof names[i], "%s", d->name);
        u16 low, high;
        if (xinput_set_state && rumble_due(d, now, &low, &high)) { XVibration v = {low, high}; xinput_set_state((DWORD)i, &v); }
    }
}

/* ---- GameCube controllers straight from USB (hle_padusb.c) ---------------------------------
 * Its ports become pads as SDL's do; they go by their letters (A at the bottom, X right, B left,
 * Y on top, as SDL puts a GameCube controller's) and play as GameCube controllers (style = auto). */
static const char *usb_ignore;   /* what SDL leaves to it (padusb_start), or NULL */

static void usb_raw(const PadUsbState *s, Raw *raw) {
    static const struct { u32 pu; int rb; } MAP[] = {
        {PU_A, RB_SOUTH}, {PU_B, RB_WEST}, {PU_X, RB_EAST}, {PU_Y, RB_NORTH}, {PU_START, RB_START}, {PU_Z, RB_RIGHT_SHOULDER},
        {PU_ZL, RB_LEFT_SHOULDER}, {PU_L, RB_MISC3}, {PU_R, RB_MISC4}, {PU_UP, RB_DPAD_UP}, {PU_DOWN, RB_DPAD_DOWN},
        {PU_LEFT, RB_DPAD_LEFT}, {PU_RIGHT, RB_DPAD_RIGHT}, {PU_HOME, RB_GUIDE}, {PU_CAPTURE, RB_MISC1}, {PU_C, RB_MISC2},
    };
    memset(raw, 0, sizeof *raw);
    for (u32 i = 0; i < sizeof MAP / sizeof *MAP; i++)
        if (s->buttons & MAP[i].pu) raw->buttons |= 1u << MAP[i].rb;
    raw->axis[RA_LEFTX] = s->lx; raw->axis[RA_LEFTY] = s->ly;
    raw->axis[RA_RIGHTX] = s->rx; raw->axis[RA_RIGHTY] = s->ry;
    raw->axis[RA_LEFT_TRIGGER] = s->lt; raw->axis[RA_RIGHT_TRIGGER] = s->rt;
}

static void usb_poll(PadState fresh[PAD_SLOTS], char names[PAD_SLOTS][48], PadInfo info[PAD_SLOTS]) {
    static PadUsbState ports[PADUSB_PORTS];
    static const int LETTERS[4] = {N_A, N_X, N_B, N_Y};
    ULONGLONG now = GetTickCount64();
    padusb_set_switch(cfg.gc_switch);
    padusb_poll(ports);
    for (int i = 0; i < (int)(sizeof devs / sizeof *devs); i++) {   /* gone */
        Dev *d = &devs[i];
        if (!d->used || !d->usb || ports[d->usb - 1].connected) continue;
        if (d->slot >= 0) fprintf(stderr, "[input] player %d: \"%s\" disconnected\n", d->slot + 1, d->name);
        d->used = 0;
    }
    for (int p = 0; p < PADUSB_PORTS; p++) {   /* came (devs 0-3 are XInput's when there is no SDL) */
        int open = !ports[p].connected;
        for (int i = 0; i < (int)(sizeof devs / sizeof *devs) && !open; i++) open = devs[i].used && devs[i].usb == p + 1;
        Dev *d = NULL;
        for (int i = 4; i < (int)(sizeof devs / sizeof *devs) && !open && !d; i++) if (!devs[i].used) d = &devs[i];
        if (!d) continue;
        memset(d, 0, sizeof *d);
        d->used = 1; d->xinput = -1; d->usb = p + 1;
        snprintf(d->name, sizeof d->name, "%s", ports[p].name);
        snprintf(d->type, sizeof d->type, "gamecube");
        snprintf(d->guid, sizeof d->guid, "%s", ports[p].id);
        snprintf(d->path, sizeof d->path, "%s", ports[p].path);
        dev_configure(d, LETTERS);
        d->slot = dev_assign(d);
        if (d->slot >= 0) dev_remember(d);
        log_connect(d);
    }
    for (int i = 0; i < (int)(sizeof devs / sizeof *devs); i++) {
        Dev *d = &devs[i];
        if (!d->used || !d->usb) continue;
        if (d->slot < 0 && (d->slot = dev_assign(d)) >= 0) { dev_remember(d); log_connect(d); }   /* a player became free */
        if (d->slot < 0) continue;
        Raw raw;
        usb_raw(&ports[d->usb - 1], &raw);
        d->exact = ports[d->usb - 1].exact;
        dev_state(d, &raw, &fresh[d->slot]);
        dev_info(d, &raw, &info[d->slot]);
        snprintf(names[d->slot], sizeof names[d->slot], "%s", d->name);
        u16 low, high;
        if (rumble_due(d, now, &low, &high)) padusb_rumble(d->usb - 1, low || high);
    }
}

/* ---- Switch 2 controllers over Bluetooth LE (hle_padble.c) --------------------------------
 * Its ports become pads as the USB ports do. Their buttons are already by place (A the right face button: a Nintendo
 * pad's letters are where the console's are), a sideways Joy-Con's turned to how it is held; ZL and ZR are buttons.
 * Rumble: the game's whole vibration values (pad_vibration), scaled by the pad's strength; nothing after 3 s without one. */
static int ble_on;   /* (hle_padble.c's thread started) */

static void ble_raw(const PadBleState *s, Raw *raw) {
    static const struct { u32 pb; int rb; } MAP[] = {
        {PB_A, RB_EAST}, {PB_B, RB_SOUTH}, {PB_X, RB_NORTH}, {PB_Y, RB_WEST}, {PB_LSTICK, RB_LEFT_STICK}, {PB_RSTICK, RB_RIGHT_STICK},
        {PB_L, RB_LEFT_SHOULDER}, {PB_R, RB_RIGHT_SHOULDER}, {PB_PLUS, RB_START}, {PB_MINUS, RB_BACK}, {PB_LEFT, RB_DPAD_LEFT},
        {PB_UP, RB_DPAD_UP}, {PB_RIGHT, RB_DPAD_RIGHT}, {PB_DOWN, RB_DPAD_DOWN}, {PB_HOME, RB_GUIDE}, {PB_CAPTURE, RB_MISC1},
        {PB_C, RB_MISC2}, {PB_GR, RB_RIGHT_PADDLE1}, {PB_GL, RB_LEFT_PADDLE1},
    };
    memset(raw, 0, sizeof *raw);
    for (u32 i = 0; i < sizeof MAP / sizeof *MAP; i++)
        if (s->buttons & MAP[i].pb) raw->buttons |= 1u << MAP[i].rb;
    raw->axis[RA_LEFTX] = s->lx; raw->axis[RA_LEFTY] = s->ly;
    raw->axis[RA_RIGHTX] = s->rx; raw->axis[RA_RIGHTY] = s->ry;
    raw->axis[RA_LEFT_TRIGGER] = s->buttons & PB_ZL ? 32767 : 0;
    raw->axis[RA_RIGHT_TRIGGER] = s->buttons & PB_ZR ? 32767 : 0;
}

static void ble_poll(PadState fresh[PAD_SLOTS], char names[PAD_SLOTS][48], PadInfo info[PAD_SLOTS]) {
    static PadBleState ports[PADBLE_PORTS];
    static const int LABELS[4] = {N_B, N_A, N_Y, N_X};   /* (south, east, west, north: the letters where the console has them) */
    ULONGLONG now = GetTickCount64();
    padble_poll(ports);
    for (int i = 0; i < (int)(sizeof devs / sizeof *devs); i++) {   /* gone, or its port another pad now */
        Dev *d = &devs[i];
        if (!d->used || !d->ble || (ports[d->ble - 1].connected && ports[d->ble - 1].gen == d->ble_gen)) continue;
        if (d->slot >= 0) fprintf(stderr, "[input] player %d: \"%s\" disconnected\n", d->slot + 1, d->name);
        d->used = 0;
    }
    for (int p = 0; p < PADBLE_PORTS; p++) {   /* came (devs 0-3 are XInput's when there is no SDL) */
        int open = !ports[p].connected;
        for (int i = 0; i < (int)(sizeof devs / sizeof *devs) && !open; i++) open = devs[i].used && devs[i].ble == p + 1;
        Dev *d = NULL;
        for (int i = 4; i < (int)(sizeof devs / sizeof *devs) && !open && !d; i++) if (!devs[i].used) d = &devs[i];
        if (!d) continue;
        memset(d, 0, sizeof *d);
        d->used = 1; d->xinput = -1; d->ble = p + 1; d->ble_gen = ports[p].gen;
        snprintf(d->name, sizeof d->name, "%s", ports[p].name);
        snprintf(d->type, sizeof d->type, "%s", ports[p].id);
        snprintf(d->guid, sizeof d->guid, "%s", ports[p].id);
        snprintf(d->serial, sizeof d->serial, "%s", ports[p].serial);
        snprintf(d->path, sizeof d->path, "%s", ports[p].path);
        dev_configure(d, LABELS);
        d->slot = dev_assign(d);
        if (d->slot >= 0) dev_remember(d);
        log_connect(d);
    }
    for (int i = 0; i < (int)(sizeof devs / sizeof *devs); i++) {
        Dev *d = &devs[i];
        if (!d->used || !d->ble) continue;
        if (d->slot < 0 && (d->slot = dev_assign(d)) >= 0) { dev_remember(d); log_connect(d); }   /* a player became free */
        padble_player(d->ble - 1, d->slot);   /* (its player lights: also after controllers.ini is read again) */
        if (d->slot < 0) continue;
        Raw raw;
        ble_raw(&ports[d->ble - 1], &raw);
        dev_state(d, &raw, &fresh[d->slot]);
        dev_info(d, &raw, &info[d->slot]);
        snprintf(names[d->slot], sizeof names[d->slot], "%s", d->name);
        float v[2][4];
        LONG count;
        ULONGLONG at;
        AcquireSRWLockShared(&lock);
        memcpy(v, vib_values[d->slot], sizeof v);
        count = vib_count[d->slot];
        at = vib_at[d->slot];
        ReleaseSRWLockShared(&lock);
        if (now - at > 3000 || !cfg.rumble || d->rumble <= 0) {   /* (the game stopped sending, or rumble is off: still) */
            if (d->vib_live) {
                static const float still[2][4] = {{0, 160, 0, 320}, {0, 160, 0, 320}};
                padble_vibrate(d->ble - 1, still);
                d->vib_live = 0;
            }
            d->vib_seen = count;
        } else if (count != d->vib_seen) {
            d->vib_seen = count;
            float k = d->rumble / 100.0f;
            for (int m = 0; m < 2; m++) { v[m][0] *= k; v[m][2] *= k; }
            padble_vibrate(d->ble - 1, (const float (*)[4])v);
            d->vib_live = v[0][0] > 0 || v[0][2] > 0 || v[1][0] > 0 || v[1][2] > 0;
        }
    }
}

/* ---- SDL3 ---------------------------------------------------------------------------- */
#ifdef SSBU_HAVE_SDL3
#define SDL_FUNCS(X) X(SDL_SetHint) X(SDL_Init) X(SDL_GetError) X(SDL_free) X(SDL_GetVersion) \
    X(SDL_AddGamepadMappingsFromFile) X(SDL_SetGamepadEventsEnabled) X(SDL_SetJoystickEventsEnabled) X(SDL_UpdateGamepads) \
    X(SDL_GetGamepads) X(SDL_OpenGamepad) X(SDL_CloseGamepad) X(SDL_GamepadConnected) X(SDL_GetGamepadGUIDForID) \
    X(SDL_GUIDToString) X(SDL_GetGamepadSerial) X(SDL_GetGamepadPath) X(SDL_GetGamepadName) X(SDL_GetGamepadType) \
    X(SDL_GetGamepadStringForType) X(SDL_GetGamepadButton) X(SDL_GetGamepadAxis) X(SDL_GetGamepadButtonLabel) \
    X(SDL_RumbleGamepad) X(SDL_SetGamepadPlayerIndex) X(SDL_hid_open_path) X(SDL_hid_write) X(SDL_hid_close)
#define SDL_DECLARE(f) static __typeof__(f) *p_##f;
SDL_FUNCS(SDL_DECLARE)

/* ---- Switch 1 Joy-Cons, split and joined as Switch 2 ones are here (hle_padble.c's gestures) -----------------------
 * SDL would join a left and a right Joy-Con into one pad for good (SDL_JOYSTICK_HIDAPI_COMBINE_JOY_CONS) and turn a lone
 * one sideways itself. Here SDL reads each Joy-Con on its own and upright (combining off, ..._VERTICAL_JOY_CONS on), and
 * this file pairs them: a Joy-Con that comes while the other side's one is alone (and not split by its player) joins
 * it, one player; SL and SR held 3 s on a Joy-Con of a pair split it, each a player of its own held sideways; L on a
 * lone left one and R on a lone right one, both held 3 s, join them again. A pair plays as one pad (the left half's
 * stick, D-pad, L, ZL, minus, capture; the right half's buttons, stick, R, ZR, plus, home), as the player the first
 * Joy-Con had. SSBU_JOYCON_SPLIT=0 leaves the Joy-Cons to SDL, as before. (Not on macOS: SDL's Switch driver is off.) */
enum { JC_NONE, JC_SPLIT, JC_JOIN };
#define JC_HOLD_MS 3000
static int jc_split_on(void) {
#ifdef __APPLE__
    return 0;
#else
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_JOYCON_SPLIT"); on = !(e && *e == '0'); }
    return on;
#endif
}
static void sdl_raw(Dev *d, Raw *raw) {
    memset(raw, 0, sizeof *raw);
    for (int b = 0; b < RB_COUNT; b++)
        if (p_SDL_GetGamepadButton(d->gp, (SDL_GamepadButton)b)) raw->buttons |= 1u << b;
    for (int a = 0; a < RA_COUNT; a++) raw->axis[a] = p_SDL_GetGamepadAxis(d->gp, (SDL_GamepadAxis)a);
}
/* SDL's upright Joy-Cons (SDL_hidapi_switch.c): each half reports its controls where a Pro Controller has them, SL and SR
 * as its side's two paddles. A pair is the two halves together, each side's controls from its own half. */
#define RBB(b) (1u << (b))
static const u32 JC_LEFT_BUTTONS = RBB(RB_DPAD_UP) | RBB(RB_DPAD_DOWN) | RBB(RB_DPAD_LEFT) | RBB(RB_DPAD_RIGHT) | RBB(RB_BACK) |
                                   RBB(RB_LEFT_STICK) | RBB(RB_LEFT_SHOULDER) | RBB(RB_MISC1);
static const u32 JC_RIGHT_BUTTONS = RBB(RB_SOUTH) | RBB(RB_EAST) | RBB(RB_WEST) | RBB(RB_NORTH) | RBB(RB_START) | RBB(RB_RIGHT_STICK) |
                                    RBB(RB_GUIDE) | RBB(RB_RIGHT_SHOULDER);
static void jc_pair_raw(const Raw *l, const Raw *r, Raw *out) {
    Raw o = {0};
    o.buttons = (l->buttons & JC_LEFT_BUTTONS) | (r->buttons & JC_RIGHT_BUTTONS);
    o.axis[RA_LEFTX] = l->axis[RA_LEFTX]; o.axis[RA_LEFTY] = l->axis[RA_LEFTY]; o.axis[RA_LEFT_TRIGGER] = l->axis[RA_LEFT_TRIGGER];
    o.axis[RA_RIGHTX] = r->axis[RA_RIGHTX]; o.axis[RA_RIGHTY] = r->axis[RA_RIGHTY]; o.axis[RA_RIGHT_TRIGGER] = r->axis[RA_RIGHT_TRIGGER];
    *out = o;
}
/* A lone Joy-Con held sideways, its stick on the player's left (hle_padble.c's sideways(), in SDL's terms: +y down). The
 * left one: its D-pad's down, left, right, up are A, B, X, Y; SL is L and SR is R; minus is plus; L and ZL are ZL. The
 * right one: X, A, Y, B are A, B, X, Y; SL is L and SR is R; R and ZR are ZR; its stick is the left stick. SL is the
 * paddle SDL lists second on the left Joy-Con and first on the right (report bits 0x20 and 0x10, SDL_hidapi_switch.c). */
static void jc_sideways(int right, Raw *raw) {
    Raw o = {0};
    u32 b = raw->buttons;
    int32_t x = right ? raw->axis[RA_RIGHTX] : raw->axis[RA_LEFTX], y = right ? raw->axis[RA_RIGHTY] : raw->axis[RA_LEFTY];
    int32_t ox = right ? -y : y, oy = right ? x : -x;
    o.axis[RA_LEFTX] = ox < -32768 ? -32768 : ox > 32767 ? 32767 : ox;
    o.axis[RA_LEFTY] = oy < -32768 ? -32768 : oy > 32767 ? 32767 : oy;
    if (!right) {
        if (b & RBB(RB_DPAD_DOWN)) o.buttons |= RBB(RB_EAST);
        if (b & RBB(RB_DPAD_LEFT)) o.buttons |= RBB(RB_SOUTH);
        if (b & RBB(RB_DPAD_RIGHT)) o.buttons |= RBB(RB_NORTH);
        if (b & RBB(RB_DPAD_UP)) o.buttons |= RBB(RB_WEST);
        if (b & RBB(RB_LEFT_PADDLE2)) o.buttons |= RBB(RB_LEFT_SHOULDER);
        if (b & RBB(RB_LEFT_PADDLE1)) o.buttons |= RBB(RB_RIGHT_SHOULDER);
        if (b & RBB(RB_BACK)) o.buttons |= RBB(RB_START);
        if (b & RBB(RB_LEFT_STICK)) o.buttons |= RBB(RB_LEFT_STICK);
        if (b & RBB(RB_MISC1)) o.buttons |= RBB(RB_MISC1);
        if ((b & RBB(RB_LEFT_SHOULDER)) || raw->axis[RA_LEFT_TRIGGER] > 16384) o.axis[RA_LEFT_TRIGGER] = 32767;
    } else {
        if (b & RBB(RB_NORTH)) o.buttons |= RBB(RB_EAST);
        if (b & RBB(RB_EAST)) o.buttons |= RBB(RB_SOUTH);
        if (b & RBB(RB_WEST)) o.buttons |= RBB(RB_NORTH);
        if (b & RBB(RB_SOUTH)) o.buttons |= RBB(RB_WEST);
        if (b & RBB(RB_RIGHT_PADDLE1)) o.buttons |= RBB(RB_LEFT_SHOULDER);
        if (b & RBB(RB_RIGHT_PADDLE2)) o.buttons |= RBB(RB_RIGHT_SHOULDER);
        if (b & RBB(RB_START)) o.buttons |= RBB(RB_START);
        if (b & RBB(RB_RIGHT_STICK)) o.buttons |= RBB(RB_LEFT_STICK);
        if (b & RBB(RB_GUIDE)) o.buttons |= RBB(RB_GUIDE);
        if ((b & RBB(RB_RIGHT_SHOULDER)) || raw->axis[RA_RIGHT_TRIGGER] > 16384) o.axis[RA_RIGHT_TRIGGER] = 32767;
    }
    *raw = o;
}
/* Its half's gesture now: both paddles (SL and SR) in a pair; its L (left) or R (right), no paddle, when alone. */
static int jc_gesture(Dev *d) {
    Raw r;
    sdl_raw(d, &r);
    u32 rails = d->jc == 1 ? RBB(RB_LEFT_PADDLE1) | RBB(RB_LEFT_PADDLE2) : RBB(RB_RIGHT_PADDLE1) | RBB(RB_RIGHT_PADDLE2);
    if (d->jc_mate) return (r.buttons & rails) == rails ? JC_SPLIT : JC_NONE;
    u32 shoulder = d->jc == 1 ? RBB(RB_LEFT_SHOULDER) : RBB(RB_RIGHT_SHOULDER);
    return (r.buttons & shoulder) && !(r.buttons & rails) ? JC_JOIN : JC_NONE;
}
/* 1 while gesture g has been held JC_HOLD_MS without a break */
static int jc_held(Dev *d, int g, ULONGLONG now) {
    if (g != d->jc_hold) { d->jc_hold = g; d->jc_since = now; d->jc_hold_done = 0; }
    return g != JC_NONE && now - d->jc_since >= JC_HOLD_MS;
}
/* host (with a player) and guest (none from now on): one pair */
static void jc_link(Dev *host, Dev *guest) {
    host->jc_mate = (int)(guest - devs) + 1; guest->jc_mate = (int)(host - devs) + 1;
    host->jc_solo = guest->jc_solo = 0;
    guest->slot = -1;
}
/* A Joy-Con that came joins the other side's lone one that its player did not split: 1 when it did. */
static int jc_join_lone(Dev *d) {
    for (int i = 0; i < (int)(sizeof devs / sizeof *devs); i++) {
        Dev *o = &devs[i];
        if (o == d || !o->used || o->jc != 3 - d->jc || o->jc_mate || o->jc_solo || o->slot < 0) continue;
        jc_link(o, d);
        fprintf(stderr, "[input] player %d: Joy-Con (%c) joined its Joy-Con (%c): one player\n", o->slot + 1, d->jc == 1 ? 'L' : 'R',
                o->jc == 1 ? 'L' : 'R');
        return 1;
    }
    return 0;
}
/* d going: its pair's other half alone, with the pair's player */
static void jc_leave(Dev *d) {
    if (!d->jc || !d->jc_mate) return;
    Dev *o = &devs[d->jc_mate - 1];
    o->jc_mate = d->jc_mate = 0;
    if (o->slot < 0 && d->slot >= 0) { o->slot = d->slot; d->slot = -1; p_SDL_SetGamepadPlayerIndex(o->gp, o->slot); }
    fprintf(stderr, "[input] Joy-Con (%c) alone now: held sideways\n", o->jc == 1 ? 'L' : 'R');
}
static void jc_gestures(ULONGLONG now) {
    if (!jc_split_on()) return;
    for (int i = 0; i < (int)(sizeof devs / sizeof *devs); i++) {
        Dev *d = &devs[i];
        if (!d->used || !d->jc) continue;
        int g = jc_gesture(d);
        if (!jc_held(d, g, now) || d->jc_hold_done) continue;
        if (g == JC_SPLIT && d->jc_mate) {
            Dev *o = &devs[d->jc_mate - 1];
            Dev *guest = d->slot < 0 ? d : o, *host = guest == d ? o : d;
            d->jc_mate = o->jc_mate = 0;
            d->jc_solo = o->jc_solo = 1;
            d->jc_hold_done = 1;
            if ((guest->slot = dev_assign(guest)) >= 0) { dev_remember(guest); p_SDL_SetGamepadPlayerIndex(guest->gp, guest->slot); }
            fprintf(stderr, "[input] Joy-Con pair split: each is a player of its own, held sideways (players %d and %d)\n", host->slot + 1,
                    guest->slot + 1);
        } else if (g == JC_JOIN && !d->jc_mate) {
            for (int k = 0; k < (int)(sizeof devs / sizeof *devs); k++) {
                Dev *o = &devs[k];
                if (o == d || !o->used || o->jc != 3 - d->jc || o->jc_mate || o->jc_hold != JC_JOIN || now - o->jc_since < JC_HOLD_MS) continue;
                Dev *host = o->slot < 0 || (d->slot >= 0 && d->slot < o->slot) ? d : o, *guest = host == d ? o : d;
                d->jc_hold_done = o->jc_hold_done = 1;
                jc_link(host, guest);
                fprintf(stderr, "[input] Joy-Cons joined: one player again (player %d)\n", host->slot + 1);
                break;
            }
        }
    }
}

static int sdl_start(void) {
    const char *backend = getenv("SSBU_PAD_BACKEND");
    if (backend && !_stricmp(backend, "xinput")) return 0;
#ifdef __APPLE__
#define SDL_LINK(f) p_##f = f;   /* (linked: the app's own SDL3.framework) */
    SDL_FUNCS(SDL_LINK)
#else
    wchar_t path[MAX_PATH];
    DWORD n = GetModuleFileNameW(NULL, path, MAX_PATH);
    while (n && path[n - 1] != L'\\') n--;
    if (!n || n + 9 >= MAX_PATH) return 0;
    wcscpy(path + n, L"SDL3.dll");
    HMODULE m = LoadLibraryExW(path, NULL, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
    if (!m) { fprintf(stderr, "[input] no SDL3.dll beside the exe: XInput pads only\n"); return 0; }
    const char *missing = NULL;
#define SDL_LOAD(f) if (!(p_##f = (__typeof__(f) *)(void *)GetProcAddress(m, #f)) && !missing) missing = #f;
    SDL_FUNCS(SDL_LOAD)
    if (missing) { fprintf(stderr, "[input] SDL3.dll has no %s: XInput pads only\n", missing); return 0; }
#endif
    p_SDL_SetHint(SDL_HINT_NO_SIGNAL_HANDLERS, "1");
    if (usb_ignore) p_SDL_SetHint(SDL_HINT_HIDAPI_IGNORE_DEVICES, usb_ignore);       /* hle_padusb.c reads those */
    if (usb_ignore) p_SDL_SetHint(SDL_HINT_GAMECONTROLLER_IGNORE_DEVICES, usb_ignore);
    p_SDL_SetHint(SDL_HINT_JOYSTICK_ALLOW_BACKGROUND_EVENTS, "1");   /* we decide (background = ...) */
    p_SDL_SetHint(SDL_HINT_JOYSTICK_ENHANCED_REPORTS, "auto");       /* PlayStation pads change mode only for rumble */
    if (jc_split_on()) {   /* (each Joy-Con on its own and upright: paired, split and turned here - jc_*) */
        p_SDL_SetHint("SDL_JOYSTICK_HIDAPI_COMBINE_JOY_CONS", "0");
        p_SDL_SetHint("SDL_JOYSTICK_HIDAPI_VERTICAL_JOY_CONS", "1");
    }
#ifdef __APPLE__
    p_SDL_SetHint("SDL_JOYSTICK_HIDAPI_SWITCH", "0");   /* SDL 3.4: its HIDAPI Switch driver stalls under rumble over Bluetooth (libsdl-org/SDL#9441); Apple's GameController backend reads Pro Controllers fine. An SDL_JOYSTICK_HIDAPI_SWITCH set by the player still wins (#364) */
#endif
    if (!p_SDL_Init(SDL_INIT_GAMEPAD)) {
        fprintf(stderr, "[input] SDL_Init failed (%s): XInput pads only\n", p_SDL_GetError());
        return 0;
    }
    p_SDL_SetGamepadEventsEnabled(false);   /* nothing reads SDL's event queue: read the state instead */
    p_SDL_SetJoystickEventsEnabled(false);
    int mapped = p_SDL_AddGamepadMappingsFromFile("gamecontrollerdb.txt");
    int v = p_SDL_GetVersion();
    fprintf(stderr, "[input] SDL %d.%d.%d%s\n", SDL_VERSIONNUM_MAJOR(v), SDL_VERSIONNUM_MINOR(v), SDL_VERSIONNUM_MICRO(v),
            mapped > 0 ? ", with gamecontrollerdb.txt" : "");
    return 1;
}

static void sdl_open(SDL_JoystickID id) {
    Dev *d = NULL;
    for (int i = 0; i < (int)(sizeof devs / sizeof *devs) && !d; i++) if (!devs[i].used) d = &devs[i];
    if (!d) return;
    SDL_Gamepad *gp = p_SDL_OpenGamepad(id);
    if (!gp) return;
    memset(d, 0, sizeof *d);
    d->used = 1; d->xinput = -1; d->id = id; d->gp = gp;
    p_SDL_GUIDToString(p_SDL_GetGamepadGUIDForID(id), d->guid, sizeof d->guid);
    const char *s;
    snprintf(d->name, sizeof d->name, "%s", (s = p_SDL_GetGamepadName(gp)) ? s : "gamepad");
    snprintf(d->type, sizeof d->type, "%s", (s = p_SDL_GetGamepadStringForType(p_SDL_GetGamepadType(gp))) ? s : "gamepad");
    snprintf(d->serial, sizeof d->serial, "%s", (s = p_SDL_GetGamepadSerial(gp)) ? s : "");
    snprintf(d->path, sizeof d->path, "%s", (s = p_SDL_GetGamepadPath(gp)) ? s : "");
    int labels[4];
    for (int f = 0; f < 4; f++) {
        switch (p_SDL_GetGamepadButtonLabel(gp, (SDL_GamepadButton)(SDL_GAMEPAD_BUTTON_SOUTH + f))) {
        case SDL_GAMEPAD_BUTTON_LABEL_A: labels[f] = N_A; break;
        case SDL_GAMEPAD_BUTTON_LABEL_B: labels[f] = N_B; break;
        case SDL_GAMEPAD_BUTTON_LABEL_X: labels[f] = N_X; break;
        case SDL_GAMEPAD_BUTTON_LABEL_Y: labels[f] = N_Y; break;
        default: labels[f] = -1;
        }
    }
    dev_configure(d, labels);
    if (dev_ignored(d)) return;
    d->jc = !jc_split_on() ? 0 : !strcmp(d->type, "joyconleft") ? 1 : !strcmp(d->type, "joyconright") ? 2 : 0;
    if (d->jc && jc_join_lone(d)) return;
    d->slot = dev_assign(d);
    if (d->slot >= 0) { dev_remember(d); p_SDL_SetGamepadPlayerIndex(gp, d->slot); }
    log_connect(d);
    if (d->jc) fprintf(stderr, "[input] Joy-Con (%c) alone: held sideways (connect the other Joy-Con to make a pair)\n", d->jc == 1 ? 'L' : 'R');
}

/* Pads that came and went (every 100 ms), then every pad's state. */
static void sdl_poll(PadState fresh[PAD_SLOTS], char names[PAD_SLOTS][48], PadInfo info[PAD_SLOTS]) {
    static ULONGLONG scanned;
    ULONGLONG now = GetTickCount64();
    p_SDL_UpdateGamepads();
    jc_gestures(now);
    if (now - scanned >= 100) {
        scanned = now;
        int n = 0;
        SDL_JoystickID *ids = p_SDL_GetGamepads(&n);
        for (int i = 0; i < (int)(sizeof devs / sizeof *devs); i++) {
            Dev *d = &devs[i];
            if (!d->used || d->usb || d->ble) continue;
            int present = 0;
            for (int k = 0; k < n && !present; k++) present = ids[k] == d->id;
            if (present && p_SDL_GamepadConnected(d->gp)) continue;
            if (d->slot >= 0) fprintf(stderr, "[input] player %d: \"%s\" disconnected\n", d->slot + 1, d->name);
            jc_leave(d);
            p_SDL_CloseGamepad(d->gp);
            d->used = 0;
        }
        for (int k = 0; k < n; k++) {
            int open = 0;
            for (int i = 0; i < (int)(sizeof devs / sizeof *devs) && !open; i++) open = devs[i].used && devs[i].id == ids[k];
            if (!open) sdl_open(ids[k]);
        }
        for (int i = 0; i < (int)(sizeof devs / sizeof *devs); i++)   /* a player became free */
            if (devs[i].used && !devs[i].usb && !devs[i].ble && devs[i].slot < 0 && !devs[i].jc_mate && (devs[i].slot = dev_assign(&devs[i])) >= 0) {
                dev_remember(&devs[i]);   /* (not for a Joy-Con its pair's other half plays for: jc_mate) */
                p_SDL_SetGamepadPlayerIndex(devs[i].gp, devs[i].slot);
                log_connect(&devs[i]);
            }
        if (ids) p_SDL_free(ids);
    }
    for (int i = 0; i < (int)(sizeof devs / sizeof *devs); i++) {
        Dev *d = &devs[i];
        if (!d->used || d->usb || d->ble || d->slot < 0) continue;
        Raw raw = {0};
        sdl_raw(d, &raw);
        Dev *mate = d->jc && d->jc_mate ? &devs[d->jc_mate - 1] : NULL;
        if (mate) { Raw other; sdl_raw(mate, &other); if (d->jc == 1) jc_pair_raw(&raw, &other, &raw); else jc_pair_raw(&other, &raw, &raw); }
        else if (d->jc) jc_sideways(d->jc == 2, &raw);
        dev_state(d, &raw, &fresh[d->slot]);
        dev_info(d, &raw, &info[d->slot]);
        snprintf(names[d->slot], sizeof names[d->slot], "%s", !d->jc ? d->name : mate ? "Joy-Con pair" : d->jc == 1 ? "Joy-Con (L), sideways" : "Joy-Con (R), sideways");
        u16 low, high;
        if (rumble_due(d, now, &low, &high)) {
            p_SDL_RumbleGamepad(d->gp, low, high, low || high ? 200 : 0);
            if (mate) p_SDL_RumbleGamepad(mate->gp, low, high, low || high ? 200 : 0);
        }
    }
}
#elif defined SSBU_HAVE_SDL2
/* ---- SDL2 (Linux) ----------------------------------------------------------------------
 * The main thread starts SDL with the window and runs its event loop (linux/window.c), with
 * controller and joystick events off and SDL_AUTO_UPDATE_JOYSTICKS=0: that loop leaves the pads
 * alone, and SDL_GameControllerUpdate here reads them and finds the ones that came and went.
 * SDL2's joystick calls take its joystick lock, so this thread may make them. Face buttons are
 * positional (SDL_GAMECONTROLLER_USE_BUTTON_LABELS=0): A is the bottom one, as SDL3's SOUTH. */
static const char *(*p_SDL_GameControllerPath)(SDL_GameController *);   /* (SDL 2.24 and later) */

static int sdl_start(void) {
    if (!SDL_WasInit(SDL_INIT_GAMECONTROLLER) && SDL_InitSubSystem(SDL_INIT_GAMECONTROLLER)) {
        fprintf(stderr, "[input] SDL could not start its game controllers (%s): keyboard only\n", SDL_GetError());
        return 0;
    }
    SDL_GameControllerEventState(SDL_IGNORE);   /* (window.c says so too; this is in case it has no window) */
    SDL_JoystickEventState(SDL_IGNORE);
    p_SDL_GameControllerPath = (const char *(*)(SDL_GameController *))dlsym(RTLD_DEFAULT, "SDL_GameControllerPath");
    int mapped = SDL_GameControllerAddMappingsFromFile("gamecontrollerdb.txt");
    SDL_version v;
    SDL_GetVersion(&v);
    fprintf(stderr, "[input] SDL %d.%d.%d%s\n", v.major, v.minor, v.patch, mapped > 0 ? ", with gamecontrollerdb.txt" : "");
    return 1;
}

/* A pad type as SDL3 names it (controllers.ini's [device <type>]). */
static const char *sdl2_type(int type) {
    switch (type) {
    case SDL_CONTROLLER_TYPE_XBOX360: return "xbox360";
    case SDL_CONTROLLER_TYPE_XBOXONE: return "xboxone";
    case SDL_CONTROLLER_TYPE_PS3: return "ps3";
    case SDL_CONTROLLER_TYPE_PS4: return "ps4";
    case SDL_CONTROLLER_TYPE_PS5: return "ps5";
    case SDL_CONTROLLER_TYPE_NINTENDO_SWITCH_PRO: return "switchpro";
    case 11: return "joyconleft";   /* (SDL 2.24's NINTENDO_SWITCH_JOYCON_LEFT, _RIGHT, _PAIR) */
    case 12: return "joyconright";
    case 13: return "joyconpair";
    default: return "standard";
    }
}

static void sdl_open(int index) {
    Dev *d = NULL;
    for (int i = 0; i < (int)(sizeof devs / sizeof *devs) && !d; i++) if (!devs[i].used) d = &devs[i];
    if (!d) return;
    SDL_GameController *gp = SDL_GameControllerOpen(index);
    if (!gp) return;
    memset(d, 0, sizeof *d);
    d->used = 1; d->xinput = -1; d->gp = gp;
    d->id = SDL_JoystickInstanceID(SDL_GameControllerGetJoystick(gp));
    SDL_JoystickGetGUIDString(SDL_JoystickGetDeviceGUID(index), d->guid, sizeof d->guid);
    const char *s;
    int type = SDL_GameControllerGetType(gp);
    snprintf(d->name, sizeof d->name, "%s", (s = SDL_GameControllerName(gp)) ? s : "gamepad");
    snprintf(d->type, sizeof d->type, "%s", sdl2_type(type));
    snprintf(d->serial, sizeof d->serial, "%s", (s = SDL_GameControllerGetSerial(gp)) ? s : "");
    snprintf(d->path, sizeof d->path, "%s", p_SDL_GameControllerPath && (s = p_SDL_GameControllerPath(gp)) ? s : "");
    /* the letters on the face buttons (south, east, west, north), as SDL3 gives them by type (SDL2's
     * GameCube driver, positional, puts X right and B left of A) */
    static const int XBOX[4] = {N_A, N_B, N_X, N_Y}, NINTENDO[4] = {N_B, N_A, N_Y, N_X}, NONE[4] = {-1, -1, -1, -1},
                     GAMECUBE[4] = {N_A, N_X, N_B, N_Y};
    const int *labels = dev_is_gamecube(d) ? GAMECUBE :
                        type == SDL_CONTROLLER_TYPE_PS3 || type == SDL_CONTROLLER_TYPE_PS4 || type == SDL_CONTROLLER_TYPE_PS5 ? NONE :
                        type == SDL_CONTROLLER_TYPE_NINTENDO_SWITCH_PRO || (type >= 11 && type <= 13) ? NINTENDO : XBOX;
    dev_configure(d, labels);
    if (dev_ignored(d)) return;
    d->slot = dev_assign(d);
    if (d->slot >= 0) { dev_remember(d); SDL_GameControllerSetPlayerIndex(gp, d->slot); }
    log_connect(d);
}

/* Pads that came and went (every 100 ms), then every pad's state. */
static void sdl_poll(PadState fresh[PAD_SLOTS], char names[PAD_SLOTS][48], PadInfo info[PAD_SLOTS]) {
    static ULONGLONG scanned;
    ULONGLONG now = GetTickCount64();
    SDL_GameControllerUpdate();
    if (now - scanned >= 100) {
        scanned = now;
        int n = SDL_NumJoysticks();
        for (int i = 0; i < (int)(sizeof devs / sizeof *devs); i++) {
            Dev *d = &devs[i];
            if (!d->used || d->usb || d->ble || SDL_GameControllerGetAttached(d->gp)) continue;
            if (d->slot >= 0) fprintf(stderr, "[input] player %d: \"%s\" disconnected\n", d->slot + 1, d->name);
            SDL_GameControllerClose(d->gp);
            d->used = 0;
        }
        for (int k = 0; k < n; k++) {
            if (!SDL_IsGameController(k)) continue;
            SDL_JoystickID id = SDL_JoystickGetDeviceInstanceID(k);
            int open = 0;
            for (int i = 0; i < (int)(sizeof devs / sizeof *devs) && !open; i++) open = devs[i].used && devs[i].id == id;
            if (!open) sdl_open(k);
        }
        for (int i = 0; i < (int)(sizeof devs / sizeof *devs); i++)   /* a player became free */
            if (devs[i].used && !devs[i].usb && !devs[i].ble && devs[i].slot < 0 && (devs[i].slot = dev_assign(&devs[i])) >= 0) {
                dev_remember(&devs[i]);
                SDL_GameControllerSetPlayerIndex(devs[i].gp, devs[i].slot);
                log_connect(&devs[i]);
            }
    }
    for (int i = 0; i < (int)(sizeof devs / sizeof *devs); i++) {
        Dev *d = &devs[i];
        if (!d->used || d->usb || d->ble || d->slot < 0) continue;
        Raw raw = {0};
        for (int b = 0; b < SDL_CONTROLLER_BUTTON_MAX && b < RB_COUNT; b++)
            if (SDL_GameControllerGetButton(d->gp, (SDL_GameControllerButton)b)) raw.buttons |= 1u << b;
        for (int a = 0; a < RA_COUNT; a++) raw.axis[a] = SDL_GameControllerGetAxis(d->gp, (SDL_GameControllerAxis)a);
        dev_state(d, &raw, &fresh[d->slot]);
        dev_info(d, &raw, &info[d->slot]);
        snprintf(names[d->slot], sizeof names[d->slot], "%s", d->name);
        u16 low, high;
        if (rumble_due(d, now, &low, &high)) SDL_GameControllerRumble(d->gp, low, high, low || high ? 200 : 0);
    }
}
#else
static int sdl_start(void) { return 0; }
static void sdl_poll(PadState fresh[PAD_SLOTS], char names[PAD_SLOTS][48], PadInfo info[PAD_SLOTS]) { (void)fresh; (void)names; (void)info; }
#endif

/* ---- controllers.ini again (the settings menu) ---------------------------------------- */
static volatile LONG reload_asked;

/* On the input thread: the file read again, every pad set up again and given its player again
 * (pinned pads first, then the others in their players' order, so nobody moves without a reason). */
static void config_reload(int sdl) {
    config_defaults();
    config_load();
    Dev *order[sizeof devs / sizeof *devs];
    int n = 0;
    for (int pinned = 1; pinned >= 0; pinned--)
        for (int s = -1; s < PAD_SLOTS; s++)
            for (int i = 0; i < (int)(sizeof devs / sizeof *devs); i++) {
                Dev *d = &devs[i];
                if (!d->used || d->slot != s) continue;
                int is_pinned = 0;
                for (int k = 0; k < PAD_SLOTS && !is_pinned; k++) is_pinned = dev_matches(d, cfg.pin[k]);
                if (is_pinned == pinned) order[n++] = d;
            }
    int was[sizeof devs / sizeof *devs];
    for (int i = 0; i < n; i++) {
        was[i] = order[i]->slot;
        dev_configure(order[i], order[i]->has_labels ? order[i]->labels : NULL);
        if (order[i]->xinput < 0) order[i]->slot = -1;   /* (XInput pads keep theirs: pad n is player n) */
    }
    for (int i = 0; i < n; i++) {
        Dev *d = order[i];
        if (d->xinput >= 0 || (d->jc_mate && was[i] < 0)) continue;   /* (a Joy-Con its pair's other half plays for: still none) */
        d->slot = dev_assign(d);
        if (d->slot >= 0) dev_remember(d);
#ifdef SSBU_HAVE_SDL3
        if (sdl && d->gp && d->slot >= 0) p_SDL_SetGamepadPlayerIndex(d->gp, d->slot);
#elif defined SSBU_HAVE_SDL2
        if (sdl && d->gp && d->slot >= 0) SDL_GameControllerSetPlayerIndex(d->gp, d->slot);
#endif
        if (d->slot != was[i]) log_connect(d);
    }
    (void)sdl;
    fprintf(stderr, "[input] %s read again: %d pad%s set up again\n", cfg.path, n, n == 1 ? "" : "s");
}

void pad_reload(void) { pad_start(); InterlockedExchange(&reload_asked, 1); }
const char *pad_ini_path(void) { pad_start(); return cfg.path; }

int pad_info(u32 slot, PadInfo *out) {
    memset(out, 0, sizeof *out);
    if (slot >= PAD_SLOTS) return 0;
    pad_start();
    AcquireSRWLockShared(&lock);
    *out = slot_info[slot];
    ReleaseSRWLockShared(&lock);
    return out->connected;
}

void pad_reset_axes(u32 slot) {
    for (int i = 0; i < (int)(sizeof devs / sizeof *devs); i++)
        if (devs[i].used && devs[i].slot == (int)slot) InterlockedExchange(&devs[i].axes_reset, 1);
}

static void cal_ask(u32 slot, LONG what) {
    for (int i = 0; i < (int)(sizeof devs / sizeof *devs); i++)
        if (devs[i].used && !devs[i].usb && devs[i].slot == (int)slot) InterlockedExchange(&devs[i].cal_ask, what);
}
void pad_cal_start(u32 slot) { cal_ask(slot, 1); }
void pad_cal_stop(u32 slot) { cal_ask(slot, -1); }

const char *pad_raw_name(int bit) {
    if (bit == PAD_RAW_LEFT_TRIGGER_BIT) return "lefttrigger";
    if (bit == PAD_RAW_RIGHT_TRIGGER_BIT) return "righttrigger";
    return bit >= 0 && bit < RB_COUNT ? RAW_BUTTON_NAMES[bit] : "none";
}

const char *pad_button_name(int npad) { return npad >= 0 && npad < 16 ? NPAD_BUTTON_NAMES[npad] : "?"; }

/* ---- the input thread ---------------------------------------------------------------- */
static DWORD WINAPI input_thread(LPVOID unused) {
    (void)unused;
    SetThreadDescription(GetCurrentThread(), L"input");
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_ABOVE_NORMAL);
    HANDLE timer = CreateWaitableTimerExW(NULL, NULL, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
    if (!timer) timer = CreateWaitableTimerExW(NULL, NULL, 0, TIMER_ALL_ACCESS);
    usb_ignore = padusb_start();
    {   const char *e = getenv("SSBU_SWITCH2");   /* (over controllers.ini's switch2_bluetooth) */
        int want = e && *e ? atoi(e) : cfg.switch2;
        ble_on = want > 0 && padble_start(want >= 2);
        if (want <= 0) fprintf(stderr, "[input] Switch 2 controllers over Bluetooth: off (controllers.ini switch2_bluetooth = 0)\n"); }
    {   const char *e = getenv("SSBU_SWITCH1");   /* (over controllers.ini's switch1_bluetooth) */
        int want = e && *e ? atoi(e) : cfg.switch1;
        int padbt_start(int trace);   /* (hle_padbt.c) */
        if (want > 0) padbt_start(want >= 2);
        else fprintf(stderr, "[input] Switch 1 controllers paired over Bluetooth by the game: off (controllers.ini switch1_bluetooth = 0)\n"); }
    int sdl = sdl_start(), xinput = !sdl && xinput_start();
    if (!sdl && !xinput && !usb_ignore && !ble_on) { fprintf(stderr, "[input] no SDL and no XInput: keyboard only\n"); return 0; }
    for (;;) {
        PadState fresh[PAD_SLOTS] = {0};
        char names[PAD_SLOTS][48] = {{0}};
        static PadInfo info[PAD_SLOTS];
        memset(info, 0, sizeof info);
        if (InterlockedExchange(&reload_asked, 0)) config_reload(sdl);
        if (sdl) sdl_poll(fresh, names, info);
        else if (xinput) xinput_poll(fresh, names, info);
        if (usb_ignore) usb_poll(fresh, names, info);
        if (ble_on) ble_poll(fresh, names, info);
        publish(fresh, names, info);
        LARGE_INTEGER due = {.QuadPart = -10000};   /* 1 ms */
        if (timer && SetWaitableTimer(timer, &due, 0, NULL, NULL, FALSE)) WaitForSingleObject(timer, 50);
        else Sleep(1);
    }
}

static BOOL CALLBACK start_once(PINIT_ONCE once, PVOID param, PVOID *ctx) {
    (void)once; (void)param; (void)ctx;
    config_defaults();   /* (as config_reload: a setting the file lacks is unset, -1, also one added after cfg's own start values were written) */
    config_load();
    /* (#665) SSBU_VK_WARM_ONLY=1, tools/shader_aot.py's windowless start that only fills the driver's pipeline cache: no
     * controller is opened. A GameCube adapter over WinUSB is one process's at a time, so the player's game found it
     * taken ("can't open it (error 5)") while that start ran. SSBU_WARM_STRICT=0: opened as before. */
    {   const char *w = getenv("SSBU_VK_WARM_ONLY"), *strict = getenv("SSBU_WARM_STRICT");
        if (w && *w == '1' && !(strict && *strict == '0')) {
            fprintf(stderr, "[input] warm-only start: no controller opened\n");
            return TRUE;
        } }
    atexit(pad_power_off);   /* (the game's own end, exit(): kernel.c's svcExitProcess) */
    CloseHandle(CreateThread(NULL, 0, input_thread, NULL, 0, NULL));
    return TRUE;
}

void pad_start(void) {
    static INIT_ONCE once = INIT_ONCE_STATIC_INIT;
    InitOnceExecuteOnce(&once, start_once, NULL, NULL);
}

/* The game closing (the window's X, the menu's Quit, the game's own end - not a restart): a Switch 1 Pro Controller or
 * Joy-Con connected over Bluetooth is told to disconnect, as the console does when it sleeps - subcommand 0x06, Set HCI
 * state 0x00: "disconnect, page scan" - and it goes to sleep until a button wakes it. (A Switch 2 controller's Bluetooth
 * link is the game's own and ends with it; Windows keeps a Switch 1 one's, and the controller stays on, draining its
 * battery, until Windows' idle timeout - if ever.) Through a second handle on its HID device (SDL_hid), which Windows
 * shares with SDL's. Over USB nothing is sent. SSBU_PAD_SLEEP_ON_EXIT=0: left connected, as before. */
void pad_power_off(void) {
#if defined SSBU_HAVE_SDL3 && !defined __APPLE__
    static volatile LONG done;
    if (InterlockedExchange(&done, 1) || !p_SDL_hid_open_path) return;
    const char *e = getenv("SSBU_PAD_SLEEP_ON_EXIT");
    if (e && *e == '0') return;
    for (int i = 0; i < (int)(sizeof devs / sizeof *devs); i++) {
        Dev *d = &devs[i];
        if (!d->used || d->usb || d->ble || d->xinput >= 0 || !*d->path) continue;
        if (strcmp(d->type, "switchpro") && strcmp(d->type, "joyconleft") && strcmp(d->type, "joyconright") && strcmp(d->type, "joyconpair")) continue;
        char low[sizeof d->path];
        for (size_t k = 0; k < sizeof low; k++) low[k] = (char)tolower((unsigned char)d->path[k]);
        if (!strstr(low, "00001124-0000-1000-8000-00805f9b34fb")) continue;   /* (Bluetooth HID's service: a USB one has none) */
        SDL_hid_device *h = p_SDL_hid_open_path(d->path);
        if (!h) { fprintf(stderr, "[input] \"%s\": could not be told to sleep (its HID device did not open)\n", d->name); continue; }
        unsigned char r[49] = {0x01, 0x00, 0x00, 0x01, 0x40, 0x40, 0x00, 0x01, 0x40, 0x40, 0x06, 0x00};   /* (rumble neutral, then 0x06 0x00) */
        int n = p_SDL_hid_write(h, r, sizeof r);
        p_SDL_hid_close(h);
        fprintf(stderr, "[input] \"%s\" told to disconnect and sleep%s\n", d->name, n < 0 ? " - the write failed" : "");
    }
    fflush(stderr);
#endif
}

int pad_get(u32 slot, PadState *out) {
    memset(out, 0, sizeof *out);
    if (slot >= PAD_SLOTS) return 0;
    pad_start();
    AcquireSRWLockShared(&lock);
    *out = slots[slot];
    ReleaseSRWLockShared(&lock);
    return (int)out->connected;
}

int pad_keyboard_slot(void) { pad_start(); return cfg.keyboard_slot; }
int pad_background(void) { pad_start(); return cfg.background; }
int pad_rumble_on(void) { pad_start(); return cfg.rumble; }
int pad_gc_switch(void) { pad_start(); return gc_switch_on(); }   /* (SSBU_GC_SWITCH wins over the file, as for the sticks) */

void pad_rumble(u32 slot, int side, float amplitude) {
    if (slot >= PAD_SLOTS || side < 1 || side > 2) return;
    AcquireSRWLockExclusive(&lock);
    rumble_amp[slot][side - 1] = amplitude;
    rumble_at[slot] = GetTickCount64();
    ReleaseSRWLockExclusive(&lock);
}

void pad_vibration(u32 slot, int side, const float v[4]) {
    if (slot >= PAD_SLOTS || side < 0 || side > 1) return;
    AcquireSRWLockExclusive(&lock);
    memcpy(vib_values[slot][side], v, sizeof vib_values[slot][side]);
    vib_count[slot]++;
    vib_at[slot] = GetTickCount64();
    ReleaseSRWLockExclusive(&lock);
}

float pad_rumble_value(u32 slot, int side) {
    if (slot >= PAD_SLOTS || side < 1 || side > 2) return 0;
    AcquireSRWLockShared(&lock);
    float v = rumble_amp[slot][side - 1];
    ReleaseSRWLockShared(&lock);
    return v;
}

int pad_describe(char *buf, int size) {
    int n = 0;
    buf[0] = 0;
    AcquireSRWLockShared(&lock);
    for (int s = 0; s < PAD_SLOTS && n < size; s++)
        if (slots[s].connected) n += snprintf(buf + n, (size_t)(size - n), "%s%d %s", n ? ", " : "", s + 1, slot_names[s]);
    ReleaseSRWLockShared(&lock);
    return n < size ? n : size - 1;
}
