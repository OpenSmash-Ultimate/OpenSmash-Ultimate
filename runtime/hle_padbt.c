/* Switch 1 controllers over Bluetooth, paired by the game (Windows): the Pro Controller and the Joy-Cons.
 *
 * Unlike the Switch 2 controllers (hle_padble.c), these speak classic Bluetooth HID, which Windows' own driver reads
 * and SDL's HIDAPI Switch driver plays (hle_pad.c) once Windows has them paired. What this file adds is the pairing:
 * no visit to Windows' Bluetooth settings. While no fight is on, a thread here asks the Bluetooth radio every few
 * seconds which devices are in pairing mode near it (an inquiry); one named as Nintendo names these - "Joy-Con (L)",
 * "Joy-Con (R)", "Pro Controller" - is a controller whose Sync button was just pressed. It is paired with no PIN
 * (Secure Simple Pairing's "just works", as Windows' settings pair it) and its HID service turned on; Windows then
 * installs it and SDL finds it like any other pad. One Windows has paired but cannot connect any more is paired afresh
 * when its Sync is pressed (its "last seen" time moves: below). From
 * then on, as on the console, a press of any button wakes the controller toward this PC: the controller
 * remembers the last host it was paired with and connects to it itself.
 *
 * No inquiry runs during a fight: an inquiry takes much of the radio's time for a few seconds, and Bluetooth pads and
 * headphones already connected could stutter. Bluetooth's API (bthprops.cpl) is loaded at run time and its structures
 * declared here, as the Windows SDK's bluetoothapis.h lays them out.
 *
 * controllers.ini [general] switch1_bluetooth = 1 (or SSBU_SWITCH1=1) turns it on; 0 (the default) leaves Bluetooth
 * alone; 2 also logs every device an inquiry finds. */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>

#include "host.h"

int padbt_start(int trace);

#ifndef _WIN32
int padbt_start(int trace) { (void)trace; return 0; }
#else

typedef struct BtAddr { union { u64 ull; u8 b[6]; }; } BtAddr;
typedef struct BtFindRadioParams { DWORD dwSize; } BtFindRadioParams;
typedef struct BtDeviceInfo {
    DWORD dwSize;
    BtAddr Address;
    ULONG ulClassofDevice;
    BOOL fConnected, fRemembered, fAuthenticated;
    SYSTEMTIME stLastSeen, stLastUsed;
    WCHAR szName[248];
} BtDeviceInfo;
typedef struct BtSearchParams {
    DWORD dwSize;
    BOOL fReturnAuthenticated, fReturnRemembered, fReturnUnknown, fReturnConnected, fIssueInquiry;
    UCHAR cTimeoutMultiplier;   /* (1.28 s each) */
    HANDLE hRadio;
} BtSearchParams;
enum { MITM_NOT_REQUIRED_GENERAL_BONDING = 4, BT_SERVICE_ENABLE = 1 };
/* (pairing's questions: Windows asks a registered callback, with no window to ask the player in) */
enum { AUTH_LEGACY = 1, AUTH_OOB, AUTH_NUMERIC_COMPARISON, AUTH_PASSKEY_NOTIFICATION, AUTH_PASSKEY };
typedef struct BtAuthParams {
    BtDeviceInfo deviceInfo;
    int authenticationMethod, ioCapability, authenticationRequirements;
    ULONG value;   /* (the number to compare, or the passkey) */
} BtAuthParams;
typedef struct BtAuthResponse {
    BtAddr bthAddressRemote;
    int authMethod;
    union { struct { UCHAR pin[16]; UCHAR pinLength; } pinInfo; struct { UCHAR C[16], R[16]; } oobInfo; ULONG numeric; ULONG passkey; };
    UCHAR negativeResponse;
} BtAuthResponse;
static const GUID HID_SERVICE = {0x00001124, 0x0000, 0x1000, {0x80, 0x00, 0x00, 0x80, 0x5F, 0x9B, 0x34, 0xFB}};

static HANDLE (WINAPI *p_FindFirstRadio)(const BtFindRadioParams *, HANDLE *);
static BOOL (WINAPI *p_FindRadioClose)(HANDLE);
static HANDLE (WINAPI *p_FindFirstDevice)(const BtSearchParams *, BtDeviceInfo *);
static BOOL (WINAPI *p_FindNextDevice)(HANDLE, BtDeviceInfo *);
static BOOL (WINAPI *p_FindDeviceClose)(HANDLE);
static DWORD (WINAPI *p_AuthenticateDeviceEx)(HWND, HANDLE, BtDeviceInfo *, void *, int);
static DWORD (WINAPI *p_SetServiceState)(HANDLE, const BtDeviceInfo *, const GUID *, DWORD);
static DWORD (WINAPI *p_RemoveDevice)(const BtAddr *);
typedef BOOL (CALLBACK *BtAuthCallback)(void *, BtAuthParams *);
static DWORD (WINAPI *p_RegisterForAuthenticationEx)(const BtDeviceInfo *, HANDLE *, BtAuthCallback, void *);
static BOOL (WINAPI *p_UnregisterAuthentication)(HANDLE);
static DWORD (WINAPI *p_SendAuthenticationResponseEx)(HANDLE, BtAuthResponse *);

static int trace_all;

/* "Joy-Con (L)", "Joy-Con (R)", "Pro Controller": what kind, or NULL for another device */
static const char *switch1_kind(const WCHAR *name) {
    if (!wcscmp(name, L"Joy-Con (L)")) return "Joy-Con (L)";
    if (!wcscmp(name, L"Joy-Con (R)")) return "Joy-Con (R)";
    if (!wcscmp(name, L"Pro Controller")) return "Pro Controller";
    return NULL;
}
static void addr_text(const BtAddr *a, char *out) {
    sprintf(out, "%02X:%02X:%02X:%02X:%02X:%02X", a->b[5], a->b[4], a->b[3], a->b[2], a->b[1], a->b[0]);
}

int game_fight_on(void);   /* (hle_fight_test.c) */
int padble_pair_classic(uint64_t addr, const char **step);   /* (hle_padble.c) */

/* (2026-12-13, the owner's log: a Joy-Con (R) found in pairing mode failed to pair with 1244, ERROR_NOT_AUTHENTICATED -
 * BluetoothAuthenticateDeviceEx with no window and no callback had no one to say yes to Secure Simple Pairing's question.
 * This callback says yes: to "just works" and a number to compare (these controllers have no screen; the number is not
 * shown anywhere), to a passkey shown to it, and for old PIN pairing answers with no PIN.) */
static BOOL CALLBACK auth_answer(void *radio, BtAuthParams *q) {
    BtAuthResponse r;
    memset(&r, 0, sizeof r);
    r.bthAddressRemote = q->deviceInfo.Address;
    r.authMethod = q->authenticationMethod;
    if (q->authenticationMethod == AUTH_NUMERIC_COMPARISON) r.numeric = q->value;
    else if (q->authenticationMethod == AUTH_PASSKEY || q->authenticationMethod == AUTH_PASSKEY_NOTIFICATION) r.passkey = q->value;
    DWORD e = p_SendAuthenticationResponseEx((HANDLE)radio, &r);
    fprintf(stderr, "[input] Bluetooth pairing asked by method %d (io %d, requirements %d): answered yes (%lu)\n",
            q->authenticationMethod, q->ioCapability, q->authenticationRequirements, (unsigned long)e);
    return TRUE;
}

/* One controller found in pairing mode: paired, its HID service on. */
static void pair(HANDLE radio, BtDeviceInfo *d, const char *kind) {
    char at[24];
    addr_text(&d->Address, at);
    /* (first as Windows' settings pair: WinRT's custom pairing, hle_padble.c; bthprops' way, below, if WinRT is missing) */
    const char *step = "";
    int st = padble_pair_classic(d->Address.ull, &step);
    if (st == 0 || st == 3) {
        fprintf(stderr, "[input] %s %s paired%s: from now on any button connects it\n", kind, at, st == 3 ? " (already)" : "");
        return;
    }
    if (st >= 0) {
        fprintf(stderr, "[input] %s %s: pairing failed (status %d) - press its Sync button again\n", kind, at, st);
        return;
    }
    fprintf(stderr, "[input] %s %s: WinRT pairing stopped at %s; trying the older pairing\n", kind, at, step);
    HANDLE reg = NULL;
    DWORD rr = p_RegisterForAuthenticationEx(d, &reg, auth_answer, radio);
    if (rr != ERROR_SUCCESS) fprintf(stderr, "[input] %s %s: pairing's answer not registered (%lu)\n", kind, at, (unsigned long)rr);
    DWORD r = p_AuthenticateDeviceEx(NULL, radio, d, NULL, MITM_NOT_REQUIRED_GENERAL_BONDING);
    if (reg) p_UnregisterAuthentication(reg);
    if (r != ERROR_SUCCESS) {
        fprintf(stderr, "[input] %s %s: pairing failed (%lu) - press its Sync button again, or pair it in Windows' Bluetooth settings\n",
                kind, at, (unsigned long)r);
        return;
    }
    DWORD s = p_SetServiceState(radio, d, &HID_SERVICE, BT_SERVICE_ENABLE);
    fprintf(stderr, "[input] %s %s paired (its controller service %s): from now on any button connects it\n", kind, at,
            s == ERROR_SUCCESS ? "on" : "not turned on - Windows may still be installing it");
}

static DWORD WINAPI bt_thread(LPVOID unused) {
    (void)unused;
    SetThreadDescription(GetCurrentThread(), L"switch1 pairing");
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL);
    for (;;) {
        if (game_fight_on()) { Sleep(1000); continue; }
        BtFindRadioParams rp = {sizeof rp};
        HANDLE radio = NULL, rf = p_FindFirstRadio(&rp, &radio);
        if (!rf) { Sleep(10000); continue; }   /* (no radio now: a dongle unplugged, Bluetooth off) */
        p_FindRadioClose(rf);
        BtSearchParams sp = {sizeof sp};
        sp.fReturnUnknown = sp.fReturnRemembered = TRUE;   /* (paired ones are left alone: see above; one a failed try left
                                                             * remembered but unpaired is tried again, at most every 20 s) */
        sp.fReturnConnected = FALSE;
        sp.fIssueInquiry = TRUE;
        sp.cTimeoutMultiplier = 3;   /* (3.84 s: a controller in Sync answers well within it) */
        sp.hRadio = radio;
        BtDeviceInfo d = {sizeof d};
        HANDLE df = p_FindFirstDevice(&sp, &d);
        if (df) {
            do {
                const char *kind = switch1_kind(d.szName);
                if (trace_all) {
                    char at[24]; addr_text(&d.Address, at);
                    fprintf(stderr, "[input] Bluetooth inquiry: %ls %s (class %#lx, %s%s)\n", d.szName, at, (unsigned long)d.ulClassofDevice,
                            d.fRemembered ? "known to Windows" : "new", d.fConnected ? ", connected" : "");
                }
                /* (2026-12-13, the owner's log: their Joy-Con (L), paired with Windows, never connected again at a button press -
                 * Windows' pairing of it no longer worked - and its Sync button did nothing, the game leaving paired ones alone.
                 * A paired one that is not connected is listed at every inquiry, answering or not, but Windows moves its "last
                 * seen" time only when it answers one: in pairing mode, its Sync just pressed. That one's old pairing is
                 * removed and it is paired again.) */
                if (kind && !d.fConnected && d.fAuthenticated) {
                    static struct { u64 addr; u64 seen; } last[8];
                    FILETIME ft; SystemTimeToFileTime(&d.stLastSeen, &ft);
                    u64 seen = (u64)ft.dwHighDateTime << 32 | ft.dwLowDateTime;
                    int k = -1;
                    for (int i = 0; i < 8; i++) if (last[i].addr == d.Address.ull) k = i;
                    char at[24]; addr_text(&d.Address, at);
                    if (k < 0) {
                        for (int i = 0; i < 8; i++) if (!last[i].addr) { k = i; break; }
                        if (k < 0) k = 0;
                        last[k].addr = d.Address.ull; last[k].seen = seen;
                        fprintf(stderr, "[input] %s %s is paired with Windows but not connected: a button press connects it; if it does "
                                        "not, press its Sync button and the game pairs it again\n", kind, at);
                    } else if (seen != last[k].seen) {
                        last[k].seen = seen;
                        DWORD r = p_RemoveDevice(&d.Address);
                        fprintf(stderr, "[input] %s %s answered in pairing mode: Windows' old pairing of it removed (%lu), paired again\n", kind, at,
                                (unsigned long)r);
                        if (r == ERROR_SUCCESS) {
                            d.fRemembered = d.fAuthenticated = FALSE;
                            pair(radio, &d, kind);
                        }
                    }
                }
                if (kind && !d.fConnected && !d.fAuthenticated) {
                    static struct { u64 addr; ULONGLONG at; } tried[8];
                    ULONGLONG now = GetTickCount64();
                    int slot = -1, oldest = 0;
                    for (int i = 0; i < 8; i++) { if (tried[i].addr == d.Address.ull) slot = i; if (tried[i].at < tried[oldest].at) oldest = i; }
                    if (slot < 0 || now - tried[slot].at >= 20000) {
                        if (slot < 0) slot = oldest;
                        tried[slot].addr = d.Address.ull; tried[slot].at = now;
                        pair(radio, &d, kind);
                    }
                }
                memset(&d, 0, sizeof d); d.dwSize = sizeof d;
            } while (p_FindNextDevice(df, &d));
            p_FindDeviceClose(df);
        }
        CloseHandle(radio);
        Sleep(3000);
    }
    return 0;
}

int padbt_start(int trace) {
    HMODULE m = LoadLibraryA("bthprops.cpl");
    if (!m) { fprintf(stderr, "[input] Switch 1 controllers over Bluetooth: no Bluetooth API on this system (bthprops.cpl)\n"); return 0; }
    p_FindFirstRadio = (void *)GetProcAddress(m, "BluetoothFindFirstRadio");
    p_FindRadioClose = (void *)GetProcAddress(m, "BluetoothFindRadioClose");
    p_FindFirstDevice = (void *)GetProcAddress(m, "BluetoothFindFirstDevice");
    p_FindNextDevice = (void *)GetProcAddress(m, "BluetoothFindNextDevice");
    p_FindDeviceClose = (void *)GetProcAddress(m, "BluetoothFindDeviceClose");
    p_AuthenticateDeviceEx = (void *)GetProcAddress(m, "BluetoothAuthenticateDeviceEx");
    p_SetServiceState = (void *)GetProcAddress(m, "BluetoothSetServiceState");
    p_RemoveDevice = (void *)GetProcAddress(m, "BluetoothRemoveDevice");
    p_RegisterForAuthenticationEx = (void *)GetProcAddress(m, "BluetoothRegisterForAuthenticationEx");
    p_UnregisterAuthentication = (void *)GetProcAddress(m, "BluetoothUnregisterAuthentication");
    p_SendAuthenticationResponseEx = (void *)GetProcAddress(m, "BluetoothSendAuthenticationResponseEx");
    if (!p_FindFirstRadio || !p_FindRadioClose || !p_FindFirstDevice || !p_FindNextDevice || !p_FindDeviceClose ||
        !p_AuthenticateDeviceEx || !p_SetServiceState || !p_RemoveDevice || !p_RegisterForAuthenticationEx ||
        !p_UnregisterAuthentication || !p_SendAuthenticationResponseEx) {
        fprintf(stderr, "[input] Switch 1 controllers over Bluetooth: Bluetooth API incomplete\n");
        return 0;
    }
    trace_all = trace;
    HANDLE t = CreateThread(NULL, 0, bt_thread, NULL, 0, NULL);
    if (!t) return 0;
    CloseHandle(t);
    fprintf(stderr, "[input] Switch 1 controllers over Bluetooth: on - press a Joy-Con's or Pro Controller's Sync button outside a fight to pair it\n");
    return 1;
}
#endif
