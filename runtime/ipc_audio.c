/* Audio output (audout:u), natively: WASAPI on Windows (waveOut where WASAPI cannot start), SDL
 * on Linux and macOS.
 *
 * The game mixes its own sound and streams 48 kHz stereo 16-bit PCM through the SDK's
 * AudioOut interface: it keeps a few short buffers appended and mixes the next one when one is
 * reported played. Reporting a buffer only once the sound card had really played it left too
 * little queued: whenever the report came late (waveOut reports late and in bunches, worse with
 * USB audio interfaces) the card ran dry, and players heard holes of ~17 ms several times a
 * second. So each buffer's sound is copied into a queue of our own, the output device takes from
 * it at its own pace (feed), and a buffer is reported played once the device is within the lead
 * of its end: the game stays that far ahead, its pace still set by the device's clock, as on the
 * console. When the queue runs dry anyway (the game's mixer fell behind), the device plays
 * silence until half the lead is back: one longer gap instead of a stutter.
 *
 * SSBU_AUDIO_LATENCY_MS sets the lead (default 20), SSBU_AUDIO=waveout picks the older Windows
 * output, SSBU_AUDIO_LOG=1 logs every buffer the game appends.
 *
 * No output device at all (a PC with nothing plugged in, a monitor's HDMI audio asleep): the sound
 * is still taken, and dropped, at the device's pace (the null clock below), and a device that
 * turns up later starts playing (Windows: WASAPI's thread looks twice a second; Linux and macOS:
 * late_thread, every 3 s). Handing every buffer straight back instead - what
 * this did before - left the game's sound thread mixing flat out: one core busy for nothing, and
 * the thread never waited, so it never parked for a rollback savestate: no state was saved and
 * every wrong guess online ended in "ROLLBACK IMPOSSIBLE". SSBU_AUDIO_NULLCLOCK=0: as before.
 * TEST ONLY: SSBU_AUDIO=none plays as a PC with no device; SSBU_AUDIO_TEST_DROP=<from>,<to> makes
 * the WASAPI device vanish between those seconds of the game's run and come back after; on Linux and
 * macOS there is no device to open between them (<from> 0: none at the start). */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "ipc.h"
#include "audio.h"
#include "display.h"    /* (display_ini_path) */
#include "settings.h"
#include "swap.h"
#include "gpu_menu.h"   /* (menu_toast_for) */
#ifdef _WIN32
#define COBJMACROS
#include <mmsystem.h>   /* after windows.h */
#include <mmdeviceapi.h>
#include <audioclient.h>
#elif defined __APPLE__
#include <SDL3/SDL.h>
#else
#include <SDL.h>
#endif

#define RATE 48000
#define CHANNELS 2
#define FRAME (2 * CHANNELS)   /* bytes per sample frame */
#define MAX_BUFFERS 64
#define RING (1u << 20)        /* bytes: 5.4 s */
#define DEFAULT_LEAD_MS 20

static struct {
    u8 ring[RING];
    u64 wpos, rpos;                               /* the queue's end / bytes taken by the device, ever */
    u64 mix;                                      /* where the next append goes: wpos, but behind it after a rollback (audio_rb_load) */
    struct { u64 tag, end; } held[MAX_BUFFERS];   /* appended, not reported played yet; oldest first */
    u32 head, count;
    u64 released[MAX_BUFFERS * 2];
    u32 nreleased;
    u32 event;
    int started;
    int output;      /* a device takes the sound (else buffers go straight back) */
    int dry;         /* playing silence until the queue has half the lead again */
    u32 lead;        /* bytes */
    u64 dry_count;
    f32 volume;
    CRITICAL_SECTION lock;
} audio = {.volume = 1.0f};
static volatile LONG master = -1;   /* the master volume, % (-1: not read yet) */

int audio_master_volume(void) {
    LONG m = master;
    if (m >= 0) return (int)m;
    char v[16] = "";
    const char *env = getenv("SSBU_VOLUME");
    if (env && *env) snprintf(v, sizeof v, "%s", env);
    else settings_ini_get(display_ini_path(), NULL, "volume", v, sizeof v);
    m = v[0] && strspn(v, "0123456789") == strlen(v) ? atoi(v) : 100;
    m = m > 100 ? 100 : m;
    InterlockedCompareExchange(&master, m, -1);
    if (m != 100) fprintf(stderr, "[audio] master volume %ld%%\n", (long)m);
    return (int)m;
}

void audio_set_master_volume(int percent) { InterlockedExchange(&master, percent < 0 ? 0 : percent > 100 ? 100 : percent); }

static HANDLE played_event;   /* feed released buffers: the reaper tells the game */
static int audio_log;

/* Moves the held buffers that end within the lead of the device's position to the released list
 * (audio.lock held). Returns how many. */
static int release_due(void) {
    int n = 0;
    while (audio.count && audio.held[audio.head].end <= audio.rpos + audio.lead && audio.nreleased < MAX_BUFFERS * 2) {
        audio.released[audio.nreleased++] = audio.held[audio.head].tag;
        audio.head = (audio.head + 1) % MAX_BUFFERS;
        audio.count--;
        n++;
    }
    return n;
}

/* (the output's thread) the next `len` bytes the device plays */
static void feed(u8 *out, u32 len) {
    EnterCriticalSection(&audio.lock);
    u64 queued = audio.wpos - audio.rpos;
    if (audio.dry && queued >= audio.lead / 2) audio.dry = 0;
    u32 n = audio.dry ? 0 : (u32)(queued < len ? queued : len) & ~(u32)(FRAME - 1);
    for (u32 done = 0; done < n;) {
        u32 at = (u32)((audio.rpos + done) % RING), k = n - done;
        if (k > RING - at) k = RING - at;
        memcpy(out + done, audio.ring + at, k);
        done += k;
    }
    audio.rpos += n;
    u64 dry = 0;
    if (n < len) {
        memset(out + n, 0, len - n);
        if (!audio.dry && audio.wpos) { audio.dry = 1; dry = ++audio.dry_count; }
    }
    int any = release_due();
    LeaveCriticalSection(&audio.lock);
    if (any) SetEvent(played_event);
    if (dry && (dry <= 10 || dry % 100 == 0 || audio_log))
        fprintf(stderr, "[audio] the game's sound ran out at %.3f s (%llu times so far): waiting for %u ms of it\n",
                rt_now_ns() / 1e9, (unsigned long long)dry, audio.lead / (RATE / 1000 * FRAME) / 2);
}

/* TEST ONLY, SSBU_AUDIO_TEST_DROP=<from>,<to>: whether the device is "unplugged" now */
static int test_dropped(void) {
    static double from = -1, to;
    if (from < 0) {
        const char *e = getenv("SSBU_AUDIO_TEST_DROP");
        double a = 0, b = 0;
        if (e && *e) sscanf(e, "%lf,%lf", &a, &b);
        to = b; from = a;
    }
    if (to <= from) return 0;
    double s = rt_now_ns() / 1e9;
    return s >= from && s < to;
}

/* ---- the null clock: no device, the sound taken in real time and dropped */
static volatile LONG null_end;   /* (a device turned up: the null clock's thread ends) */
static DWORD WINAPI null_thread(void *arg) {
    (void)arg;
    SetThreadDescription(GetCurrentThread(), L"audio output (no device)");
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_ABOVE_NORMAL);
    static u8 scratch[RATE / 50 * FRAME];   /* 20 ms */
    u64 last = rt_now_ns();
    while (!null_end) {
        Sleep(5);
        u64 now = rt_now_ns(), frames = (now - last) * RATE / 1000000000ull;
        if (frames > RATE / 50) { frames = RATE / 50; last = now - frames * 1000000000ull / RATE; }   /* (held up: no burst after) */
        if (frames) { feed(scratch, (u32)frames * FRAME); last += frames * 1000000000ull / RATE; }
    }
    return 0;
}

static int null_clock_wanted(void) {
    const char *e = getenv("SSBU_AUDIO_NULLCLOCK");
    return !(e && *e == '0');
}

static DWORD WINAPI reaper(void *arg) {
    (void)arg;
    SetThreadDescription(GetCurrentThread(), L"audio reaper");
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_ABOVE_NORMAL);
    for (;;) {
        WaitForSingleObject(played_event, INFINITE);
        kernel_signal_event(audio.event);
    }
}

#ifdef _WIN32
/* ---- WASAPI: shared mode, the device's event asks for more; Windows converts 48 kHz to the
 * device's own rate. Follows Windows' default output device; while there is none, the sound is
 * taken (and dropped) in real time so the game keeps going. */
static const GUID CLSID_MMDeviceEnumerator_ = {0xBCDE0395, 0xE52F, 0x467C, {0x8E, 0x3D, 0xC4, 0x57, 0x92, 0x91, 0x69, 0x2E}};
static const GUID IID_IMMDeviceEnumerator_ = {0xA95664D2, 0x9614, 0x4F35, {0xA7, 0x46, 0xDE, 0x8D, 0xB6, 0x36, 0x17, 0xE6}};
static const GUID IID_IAudioClient_ = {0x1CB9AD4C, 0xDBFA, 0x4C32, {0xB1, 0x78, 0xC2, 0xF5, 0x68, 0xA7, 0x03, 0xB2}};
static const GUID IID_IAudioRenderClient_ = {0xF294ACFC, 0x3146, 0x4483, {0xA7, 0xBF, 0xAD, 0xDC, 0xA7, 0xC2, 0x60, 0xE2}};

typedef struct {
    IMMDeviceEnumerator *devices;
    IMMDevice *dev;
    IAudioClient *client;
    IAudioRenderClient *render;
    WCHAR *id;
    HANDLE ready;
    UINT32 frames;
    HRESULT failed;   /* the last error reported (said once, not twice a second while there is no device) */
} Wasapi;

static void wasapi_close(Wasapi *w) {
    if (w->client) IAudioClient_Stop(w->client);
    if (w->render) IAudioRenderClient_Release(w->render);
    if (w->client) IAudioClient_Release(w->client);
    if (w->dev) IMMDevice_Release(w->dev);
    if (w->id) CoTaskMemFree(w->id);
    w->render = NULL; w->client = NULL; w->dev = NULL; w->id = NULL;
}

static int wasapi_open(Wasapi *w) {
    WAVEFORMATEX fmt = {WAVE_FORMAT_PCM, CHANNELS, RATE, RATE * FRAME, FRAME, 16, 0}, *mix = NULL;
    HRESULT hr = test_dropped() ? (HRESULT)0x80070490 : IMMDeviceEnumerator_GetDefaultAudioEndpoint(w->devices, eRender, eConsole, &w->dev);
    if (SUCCEEDED(hr)) hr = IMMDevice_GetId(w->dev, &w->id);
    if (SUCCEEDED(hr)) hr = IMMDevice_Activate(w->dev, &IID_IAudioClient_, CLSCTX_ALL, NULL, (void **)&w->client);
    if (SUCCEEDED(hr)) hr = IAudioClient_Initialize(w->client, AUDCLNT_SHAREMODE_SHARED,
                                                    AUDCLNT_STREAMFLAGS_EVENTCALLBACK | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM |
                                                    AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY, 200000 /* 20 ms */, 0, &fmt, NULL);
    if (SUCCEEDED(hr)) hr = IAudioClient_SetEventHandle(w->client, w->ready);
    if (SUCCEEDED(hr)) hr = IAudioClient_GetBufferSize(w->client, &w->frames);
    if (SUCCEEDED(hr)) hr = IAudioClient_GetService(w->client, &IID_IAudioRenderClient_, (void **)&w->render);
    if (SUCCEEDED(hr)) hr = IAudioClient_Start(w->client);
    if (FAILED(hr)) {
        if (hr != w->failed) fprintf(stderr, "[audio] WASAPI could not start (error %08lx)\n", (unsigned long)hr);
        w->failed = hr;
        wasapi_close(w);
        return 0;
    }
    w->failed = 0;
    if (FAILED(IAudioClient_GetMixFormat(w->client, &mix))) mix = NULL;
    fprintf(stderr, "[audio] WASAPI output: the device mixes at %lu Hz, %u-frame buffer, the game %u ms ahead\n",
            mix ? (unsigned long)mix->nSamplesPerSec : 0ul, w->frames, audio.lead / (RATE / 1000 * FRAME));
    CoTaskMemFree(mix);
    return 1;
}

/* whether Windows' default output is no longer the one playing */
static int wasapi_default_changed(Wasapi *w) {
    IMMDevice *d;
    WCHAR *id;
    int changed = 0;
    if (FAILED(IMMDeviceEnumerator_GetDefaultAudioEndpoint(w->devices, eRender, eConsole, &d))) return 0;
    if (SUCCEEDED(IMMDevice_GetId(d, &id))) { changed = !w->id || wcscmp(id, w->id) != 0; CoTaskMemFree(id); }
    IMMDevice_Release(d);
    return changed;
}

static volatile LONG wasapi_ok;
static volatile LONG wasapi_stay;   /* (the second try: no device anywhere - stay, on the null clock, until one turns up) */

static DWORD WINAPI wasapi_thread(void *arg) {
    HANDLE opened = arg;
    SetThreadDescription(GetCurrentThread(), L"audio output");
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_TIME_CRITICAL);
    CoInitializeEx(NULL, COINIT_MULTITHREADED);
    Wasapi w = {0};
    w.ready = CreateEventA(NULL, FALSE, FALSE, NULL);
    int ok = SUCCEEDED(CoCreateInstance(&CLSID_MMDeviceEnumerator_, NULL, CLSCTX_ALL, &IID_IMMDeviceEnumerator_, (void **)&w.devices)) &&
             (wasapi_open(&w) || wasapi_stay);
    InterlockedExchange(&wasapi_ok, ok);
    SetEvent(opened);
    if (!ok) {
        if (w.devices) IMMDeviceEnumerator_Release(w.devices);
        CloseHandle(w.ready);
        CoUninitialize();
        return 0;
    }
    static u8 scratch[RATE / 50 * FRAME];   /* 20 ms */
    u64 checked = rt_now_ns(), last = checked;
    for (;;) {
        u64 now = rt_now_ns();
        if (!w.client) {   /* no device: take the sound in real time; look for one twice a second */
            Sleep(5);
            now = rt_now_ns();
            u64 frames = (now - last) * RATE / 1000000000ull;
            if (frames > RATE / 50) { frames = RATE / 50; last = now - frames * 1000000000ull / RATE; }   /* (held up: no burst after) */
            if (frames) { feed(scratch, (u32)frames * FRAME); last += frames * 1000000000ull / RATE; }
            if (now - checked >= 500000000ull) {
                checked = now;
                if (wasapi_open(&w)) last = now;
            }
            continue;
        }
        WaitForSingleObject(w.ready, 100);
        UINT32 padding, n;
        BYTE *data;
        HRESULT hr = test_dropped() ? (HRESULT)0x88890004 /* AUDCLNT_E_DEVICE_INVALIDATED */ : IAudioClient_GetCurrentPadding(w.client, &padding);
        if (SUCCEEDED(hr) && (n = w.frames - padding) > 0) {
            hr = IAudioRenderClient_GetBuffer(w.render, n, &data);
            if (SUCCEEDED(hr)) {
                feed(data, n * FRAME);
                hr = IAudioRenderClient_ReleaseBuffer(w.render, n, 0);
            }
        }
        now = rt_now_ns();
        if (FAILED(hr)) {   /* unplugged, or taken over */
            fprintf(stderr, "[audio] the output device stopped (error %08lx): the sound is dropped until there is one again\n", (unsigned long)hr);
            wasapi_close(&w);
            checked = last = now;
        } else if (now - checked >= 1000000000ull) {   /* headphones plugged in, another output chosen */
            checked = now;
            if (wasapi_default_changed(&w)) {
                fprintf(stderr, "[audio] Windows' default output changed\n");
                wasapi_close(&w);
                if (!wasapi_open(&w)) last = now;
            }
        }
    }
}

/* ---- waveOut: four 10 ms buffers kept queued, each refilled from feed when it has played */
static DWORD WINAPI waveout_thread(void *arg) {
    HANDLE opened = arg;
    SetThreadDescription(GetCurrentThread(), L"audio output");
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_TIME_CRITICAL);
    HANDLE done = CreateEventA(NULL, FALSE, FALSE, NULL);
    HWAVEOUT out;
    WAVEFORMATEX fmt = {WAVE_FORMAT_PCM, CHANNELS, RATE, RATE * FRAME, FRAME, 16, 0};
    MMRESULT r = waveOutOpen(&out, WAVE_MAPPER, &fmt, (DWORD_PTR)done, 0, CALLBACK_EVENT);
    InterlockedExchange(&wasapi_ok, r == MMSYSERR_NOERROR);
    SetEvent(opened);
    if (r != MMSYSERR_NOERROR) { CloseHandle(done); return 0; }
    fprintf(stderr, "[audio] waveOut output, the game %u ms ahead\n", audio.lead / (RATE / 1000 * FRAME));
    static WAVEHDR hdr[4];
    static u8 data[4][RATE / 100 * FRAME];
    for (int i = 0; i < 4; i++) {
        hdr[i].lpData = (LPSTR)data[i];
        hdr[i].dwBufferLength = sizeof data[i];
        waveOutPrepareHeader(out, &hdr[i], sizeof hdr[i]);
        feed(data[i], sizeof data[i]);
        waveOutWrite(out, &hdr[i], sizeof hdr[i]);
    }
    for (;;) {
        WaitForSingleObject(done, 100);
        for (int i = 0; i < 4; i++)
            if (hdr[i].dwFlags & WHDR_DONE) {
                feed(data[i], sizeof data[i]);
                waveOutWrite(out, &hdr[i], sizeof hdr[i]);
            }
    }
}

static int start_output(void) {
    const char *want = getenv("SSBU_AUDIO");
    HANDLE opened = CreateEventA(NULL, FALSE, FALSE, NULL);
    if (!opened) return 0;
    int ok = 0, none = want && !_stricmp(want, "none");   /* (none: TEST ONLY, as a PC with no device) */
    for (int waveout = want && !_stricmp(want, "waveout"); waveout < 2 && !ok && !none; waveout++) {
        HANDLE thread = CreateThread(NULL, 0, waveout ? waveout_thread : wasapi_thread, opened, 0, NULL);
        if (!thread) continue;   /* nobody can signal opened: do not wait forever */
        CloseHandle(thread);
        WaitForSingleObject(opened, INFINITE);
        ok = (int)wasapi_ok;
    }
    if (!ok && null_clock_wanted()) {
        /* no device: the null clock. WASAPI's thread stays on it and starts the device that turns up
         * (headphones plugged in, the monitor awake again); where even that cannot start, the plain one. */
        if (!none) {
            InterlockedExchange(&wasapi_stay, 1);
            HANDLE thread = CreateThread(NULL, 0, wasapi_thread, opened, 0, NULL);
            if (thread) {
                CloseHandle(thread);
                WaitForSingleObject(opened, INFINITE);
                ok = (int)wasapi_ok;
            }
        }
        if (!ok) {
            HANDLE thread = CreateThread(NULL, 0, null_thread, NULL, 0, NULL);
            if (thread) { CloseHandle(thread); ok = 1; }
        }
        if (ok) fprintf(stderr, "[audio] no audio device: the sound is dropped at the device's pace%s\n", none ? "" : " until there is one");
    }
    CloseHandle(opened);
    return ok;
}

#else
/* ---- SDL: its audio thread asks for what the device is about to play */
static void SDLCALL sdl_feed(void *user, Uint8 *out, int len) {
    (void)user;
    feed(out, (u32)len);
}

#ifdef __APPLE__
static void SDLCALL pull(void *user, SDL_AudioStream *stream, int wanted, int total) {
    (void)user; (void)total;
    Uint8 buf[4096];
    for (wanted = (wanted + 3) & ~3; wanted > 0; wanted -= (int)sizeof buf) {   /* (whole frames) */
        int n = wanted < (int)sizeof buf ? wanted : (int)sizeof buf;
        feed(buf, (u32)n);
        SDL_PutAudioStreamData(stream, buf, n);
    }
}
#endif

#ifdef __APPLE__
static SDL_AudioStream *sdl_out;
#else
static SDL_AudioDeviceID sdl_out;
#endif

/* Opens the default output, not playing yet (sdl_play); quiet: a later try, a failure is not said again. */
static int sdl_open(int quiet) {
    if (test_dropped()) {
        if (!quiet) fprintf(stderr, "[audio] no audio device (SSBU_AUDIO_TEST_DROP); sound is dropped\n");
        return 0;
    }
#ifdef __APPLE__
    /* (SDL's audio started with the window, on the main thread) */
    SDL_SetHint(SDL_HINT_AUDIO_DEVICE_SAMPLE_FRAMES, "256");
    if (!SDL_WasInit(SDL_INIT_AUDIO)) SDL_InitSubSystem(SDL_INIT_AUDIO);
    SDL_AudioSpec want = {SDL_AUDIO_S16, CHANNELS, RATE}, got;
    int frames = 0;
    sdl_out = SDL_OpenAudioDeviceStream(SDL_AUDIO_DEVICE_DEFAULT_PLAYBACK, &want, pull, NULL);
    if (!sdl_out) {
        if (!quiet) fprintf(stderr, "[audio] no audio device (%s); sound is dropped\n", SDL_GetError());
        return 0;
    }
    if (!SDL_GetAudioDeviceFormat(SDL_GetAudioStreamDevice(sdl_out), &got, &frames)) got.freq = 0;
    fprintf(stderr, "[audio] SDL %s output, %d Hz, %d-sample periods\n", SDL_GetCurrentAudioDriver() ? SDL_GetCurrentAudioDriver() : "?", got.freq, frames);
#else
    SDL_AudioSpec want, got;
    memset(&want, 0, sizeof want);
    want.freq = RATE;
    want.format = AUDIO_S16SYS;
    want.channels = CHANNELS;
    want.samples = 256;
    want.callback = sdl_feed;
    if (!SDL_WasInit(SDL_INIT_AUDIO)) SDL_InitSubSystem(SDL_INIT_AUDIO);
    sdl_out = SDL_OpenAudioDevice(NULL, 0, &want, &got, 0);
    if (!sdl_out) {
        if (!quiet) fprintf(stderr, "[audio] no audio device (%s); sound is dropped\n", SDL_GetError());
        return 0;
    }
    fprintf(stderr, "[audio] SDL %s output, %d Hz, %d-sample periods\n", SDL_GetCurrentAudioDriver() ? SDL_GetCurrentAudioDriver() : "?", got.freq, got.samples);
#endif
    return 1;
}

static void sdl_play(void) {
#ifdef __APPLE__
    SDL_ResumeAudioStreamDevice(sdl_out);
#else
    SDL_PauseAudioDevice(sdl_out, 0);
#endif
}

static int start_output(void) {
    if (!sdl_open(0)) return 0;
    sdl_play();
    return 1;
}

/* No device at the start: one is looked for every 3 s, on a thread of its own (opening one can take a
 * while, and the null clock must go on meanwhile); then it takes over from the null clock (arg: its thread). */
static DWORD WINAPI late_thread(void *arg) {
    SetThreadDescription(GetCurrentThread(), L"audio output (looks for a device)");
    for (int look = 1, tries = 0;; look++) {
        Sleep(3000);
#ifndef __APPLE__
        /* (ALSA writes lines of its own to the log at every failed open: once a minute only while SDL lists no
         * output, or after ten tries that failed) */
        if (((SDL_WasInit(SDL_INIT_AUDIO) && !SDL_GetNumAudioDevices(0)) || tries >= 10) && look % 20) continue;
#endif
        if (sdl_open(1)) break;
        tries++;
    }
    InterlockedExchange(&null_end, 1);
    WaitForSingleObject(arg, INFINITE);   /* (one of the two at a time takes the sound) */
    CloseHandle(arg);
    sdl_play();
    fprintf(stderr, "[audio] an audio device turned up at %.1f s: the sound plays\n", rt_now_ns() / 1e9);
    return 0;
}
#endif

static void open_device(void) {
    static int opened;
    if (opened++) return;
    InitializeCriticalSection(&audio.lock);
    const char *v = getenv("SSBU_AUDIO_LATENCY_MS");
    int ms = v ? atoi(v) : DEFAULT_LEAD_MS;
    if (ms < 5) ms = 5;
    if (ms > 1000) ms = 1000;
    audio.lead = (u32)ms * (RATE / 1000) * FRAME;
    audio.dry = 1;   /* (the device starts once half the lead is there) */
    audio_log = (v = getenv("SSBU_AUDIO_LOG")) && *v && *v != '0';
    audio.event = kernel_create_event();
    /* Build plugins starts the game once, with no window, to read the select screen. That start
     * sets SSBU_SKYLINE_PROBE. Windows plays through WASAPI, so SDL_AUDIO_DRIVER=dummy never
     * reaches it: leave the device closed and the buffers go straight back. */
    if (getenv("SSBU_SKYLINE_PROBE")) {
        fprintf(stderr, "[audio] plugin probe: sound is off\n");
        return;
    }
    played_event = CreateEventA(NULL, FALSE, FALSE, NULL);
    HANDLE thread = played_event ? CreateThread(NULL, 0, reaper, NULL, 0, NULL) : NULL;
    if (!thread) {
        if (played_event) CloseHandle(played_event);
        played_event = NULL;
        fprintf(stderr, "[audio] could not start buffer notifications; sound is dropped\n");
        return;   /* without a reaper the game's mixer would never get its buffers back */
    }
    CloseHandle(thread);
    audio.output = start_output();
#ifndef _WIN32
    if (!audio.output && null_clock_wanted()) {
        HANDLE null_t = CreateThread(NULL, 0, null_thread, NULL, 0, NULL);
        if (null_t) {
            audio.output = 1;
            fprintf(stderr, "[audio] no audio device: the sound is dropped at the device's pace until there is one\n");
            HANDLE late = CreateThread(NULL, 0, late_thread, null_t, 0, NULL);
            if (late) {
                CloseHandle(late);
                menu_toast_for("No sound device found: the sound starts by itself once there is one", 8000);
            } else {
                CloseHandle(null_t);
            }
        }
    }
#endif
    if (!audio.output) fprintf(stderr, "[audio] no audio device; sound is dropped\n");
}

/* TEST ONLY (ported from ssbu-recomp's nnaudio.c), nothing without the variables; both see the game's
 * own samples as it appends them, before the volume and with or without a device (muted headless runs too):
 *   SSBU_WAV=<file>         30 s written to a 48 kHz stereo 16-bit WAV file: the first, or from SSBU_WAV_FROM=<s> on
 *   SSBU_AUDIO_HASH=<file>  one line per buffer: index, frames, peak, FNV-1a 64 of its bytes (two builds'
 *                           mixer output compared line by line). Rollback replays are recorded again. */
#define WAV_SECONDS 30
static void test_tap(const u8 *pcm, u64 size) {
    static int tried;
    static FILE *wav, *hash;
    static u64 wav_bytes, index, before;
    if (!tried) {
        tried = 1;
        const char *w = getenv("SSBU_WAV"), *h = getenv("SSBU_AUDIO_HASH");
        if (w && *w && (wav = fopen(w, "wb"))) {
            static const u8 header[44] = {'R','I','F','F', 0,0,0,0, 'W','A','V','E', 'f','m','t',' ', 16,0,0,0, 1,0, CHANNELS,0,
                                          RATE & 0xFF, (RATE >> 8) & 0xFF, RATE >> 16, 0, (RATE * FRAME) & 0xFF, ((RATE * FRAME) >> 8) & 0xFF,
                                          (RATE * FRAME) >> 16, 0, FRAME, 0, 16, 0, 'd','a','t','a', 0,0,0,0};
            fwrite(header, 1, sizeof header, wav);
        }
        if (h && *h) hash = fopen(h, "w");
        const char *from = getenv("SSBU_WAV_FROM");
        if (from) before = (u64)atoi(from) * RATE * FRAME;
    }
    if (hash) {
        u64 fnv = 0xcbf29ce484222325ull;
        int peak = 0;
        for (u64 i = 0; i < size; i++) { fnv ^= pcm[i]; fnv *= 0x100000001b3ull; }
        for (u64 i = 0; i + 1 < size; i += 2) { int v = (i16)(pcm[i] | pcm[i + 1] << 8); if (v < 0) v = -v; if (v > peak) peak = v; }
        fprintf(hash, "%llu %llu %d %016llx\n", (unsigned long long)index, (unsigned long long)(size / FRAME), peak, (unsigned long long)fnv);
        if (!(index & 63)) fflush(hash);
    }
    index++;
    if (before) { before -= size < before ? size : before; return; }
    if (wav && wav_bytes < (u64)WAV_SECONDS * RATE * FRAME) {
        u64 k = size < (u64)WAV_SECONDS * RATE * FRAME - wav_bytes ? size : (u64)WAV_SECONDS * RATE * FRAME - wav_bytes;
        fwrite(pcm, 1, (size_t)k, wav);
        wav_bytes += k;
        /* (the sizes written every 64 buffers and at the end, so a game that is killed leaves a playable file) */
        int last = wav_bytes >= (u64)WAV_SECONDS * RATE * FRAME;
        if (!(index & 63) || last) {
            u32 data = (u32)wav_bytes, riff = data + 36;
            u8 le[4];
            long at = ftell(wav);
            fseek(wav, 4, SEEK_SET); le[0] = riff & 0xFF; le[1] = riff >> 8 & 0xFF; le[2] = riff >> 16 & 0xFF; le[3] = riff >> 24; fwrite(le, 1, 4, wav);
            fseek(wav, 40, SEEK_SET); le[0] = data & 0xFF; le[1] = data >> 8 & 0xFF; le[2] = data >> 16 & 0xFF; le[3] = data >> 24; fwrite(le, 1, 4, wav);
            fseek(wav, at, SEEK_SET);
            fflush(wav);
        }
        if (last) { fclose(wav); wav = NULL; fprintf(stderr, "[audio] SSBU_WAV: %d s written\n", WAV_SECONDS); }
    }
}

/* Append { u64 next; u64 address; u64 capacity; u64 size; u64 offset } with a 64-bit tag. */
static void append(u64 desc, u64 tag) {
    u64 addr = ld64(desc + 8), size = ld64(desc + 24) & ~(u64)(FRAME - 1), offset = ld64(desc + 32);
    static DWORD raised;   /* (the game's sound thread keeps pace with the device: before other work) */
    if (raised != GetCurrentThreadId()) { raised = GetCurrentThreadId(); SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_ABOVE_NORMAL); }
    test_tap(P(u8, addr + offset), size);
    EnterCriticalSection(&audio.lock);
    int any;
    if (!audio.output || audio.count == MAX_BUFFERS || (audio.mix + size > audio.rpos && audio.mix + size - audio.rpos > RING)) {
        /* no device (or saturated): hand the buffer straight back */
        if (audio.nreleased < MAX_BUFFERS * 2) audio.released[audio.nreleased++] = tag;
        any = 1;
    } else {
        const u8 *src = P(u8, addr + offset);
        /* (rollback build, M6: after a load, the game mixes again what the device already played since the
         * save: that much is left out, so the sound neither repeats nor misses a beat; the rest goes over
         * what is still queued of the run before) */
        u64 end = audio.mix + size, drop = audio.rpos > audio.mix ? audio.rpos - audio.mix : 0;
        if (drop > size) drop = size;
        src += drop; size -= drop;
        for (u64 done = 0; done < size;) {
            u32 at = (u32)((audio.mix + drop + done) % RING), k = (u32)(size - done);
            if (k > RING - at) k = RING - at;
            memcpy(audio.ring + at, src + done, k);
            f32 gain = swap_waiting() || swap_covered() ? 0.0f : audio.volume * (f32)audio_master_volume() / 100.0f;
            if (gain != 1.0f) {
                i16 *s = (i16 *)(audio.ring + at);
                for (u32 i = 0; i < k / 2; i++) {
                    f32 v = s[i] * gain;
                    s[i] = (i16)(v > 32767.0f ? 32767.0f : v < -32768.0f ? -32768.0f : v);
                }
            }
            done += k;
        }
        audio.mix = end;
        if (end > audio.wpos) audio.wpos = end;
        audio.held[(audio.head + audio.count) % MAX_BUFFERS].tag = tag;
        audio.held[(audio.head + audio.count) % MAX_BUFFERS].end = end;
        audio.count++;
        any = release_due();
    }
    u64 queued = audio.wpos - audio.rpos;
    u32 held = audio.count;
    LeaveCriticalSection(&audio.lock);
    if (any) kernel_signal_event(audio.event);
    if (audio_log)
        fprintf(stderr, "[audio] %.4f s: appended %llu bytes (%.2f ms); queued %.2f ms, %u held\n", rt_now_ns() / 1e9,
                (unsigned long long)size, size / (double)(RATE / 1000 * FRAME), queued / (double)(RATE / 1000 * FRAME), held);
}

static void audio_out(IpcObject *self, Ipc *ipc) {
    u64 size, b;
    switch (ipc->command) {
    case 0: IPC_PUSH(ipc, (u32)(audio.started ? 0 : 1)); return;   /* GetAudioOutState */
    case 1: audio.started = 1; return;                             /* Start */
    case 2: audio.started = 0; return;                             /* Stop */
    case 3: case 7:                                                /* AppendAudioOutBuffer(Auto)(tag) */
        b = ipc_in_buffer(ipc, 0, &size);
        if (rt_trace) {
            fprintf(stderr, "[audio] append: %u raw bytes:", ipc->in_size);
            for (u32 i = 0; i < ipc->in_size && i < 32; i += 4) fprintf(stderr, " %08x", ipc_u32(ipc, i));
            fprintf(stderr, "; buffer %#llx (%llu bytes):", b, size);
            for (u64 i = 0; b && i < size && i < 40; i += 8) fprintf(stderr, " %llx", ld64(b + i));
            fprintf(stderr, " (a %u, x %u)\n", ipc->na, ipc->nx);
        }
        if (b && size >= 40) append(b, ipc_u64(ipc, 0));
        return;
    case 4: ipc_copy_handle(ipc, audio.event); return;            /* RegisterBufferEvent */
    case 5: case 8: {                                              /* GetReleasedAudioOutBuffers(Auto) */
        b = ipc_out_buffer(ipc, 0, &size);
        if (b) memset(G2W(b, size), 0, size);   /* the client reads the first entry whatever the count */
        EnterCriticalSection(&audio.lock);
        u32 n = 0;
        while (n < audio.nreleased && (n + 1) * 8 <= size) { st64(b + 8ull * n, audio.released[n]); n++; }
        memmove(audio.released, audio.released + n, (audio.nreleased - n) * 8);
        audio.nreleased -= n;
        LeaveCriticalSection(&audio.lock);
        if (rt_trace)
            fprintf(stderr, "[audio] released %u (buffer %#llx, %llu bytes; b %u (%#llx), c %u (%#llx))\n", n, b, size,
                    ipc->nb, ipc->nb ? ipc->b[0].addr : 0, ipc->nc, ipc->nc ? ipc->c[0].addr : 0);
        ipc_wrote(ipc, 0, size);
        IPC_PUSH(ipc, n);
        return;
    }
    case 6: IPC_PUSH(ipc, (u32)0); return;                         /* ContainsAudioOutBuffer */
    case 9: {                                                      /* GetAudioOutBufferCount */
        EnterCriticalSection(&audio.lock);
        u32 n = audio.count;
        LeaveCriticalSection(&audio.lock);
        IPC_PUSH(ipc, n);
        return;
    }
    case 10: IPC_PUSH(ipc, audio.rpos / FRAME); return;            /* GetAudioOutPlayedSampleCount */
    case 11: IPC_PUSH(ipc, (u8)0); return;                         /* FlushAudioOutBuffers */
    case 12: memcpy(&audio.volume, ipc->in, 4); return;            /* SetAudioOutVolume */
    case 13: ipc_push(ipc, &audio.volume, 4); return;              /* GetAudioOutVolume */
    }
    ipc_unknown(ipc, self);
}

static void manager(IpcObject *self, Ipc *ipc) {
    u64 size, b;
    switch (ipc->command) {
    case 0: case 2:   /* ListAudioOuts(Auto): one device */
        b = ipc_out_buffer(ipc, 0, &size);
        if (b && size >= 0x100) { memset(G2W(b, 0x100), 0, 0x100); memcpy(G2W(b, 10), "DeviceOut", 10); ipc_wrote(ipc, 0, 0x100); }
        IPC_PUSH(ipc, (u32)1);
        return;
    case 1: case 3: { /* OpenAudioOut(Auto)(parameter, applet) -> rate, channels, format, state; IAudioOut */
        open_device();
        b = ipc_out_buffer(ipc, 0, &size);
        if (b && size >= 0x100) { memset(G2W(b, 0x100), 0, 0x100); memcpy(G2W(b, 10), "DeviceOut", 10); ipc_wrote(ipc, 0, 0x100); }
        u32 out[4] = {RATE, CHANNELS, 2 /* PCM int16 */, 1 /* stopped */};
        ipc_push(ipc, out, sizeof out);
        ipc_object(ipc, ipc_new_object("audout:IAudioOut", audio_out, NULL));
        return;
    }
    }
    ipc_unknown(ipc, self);
}

/* ---- audren:u: only its audio-device interface is used (device name, volume, events) -- */
#define DEVICE "AudioTvOutput"

static void put_name(Ipc *ipc, u32 index) {
    u64 size, b = ipc_out_buffer(ipc, index, &size);
    if (b && size >= 0x100) {
        memset(G2W(b, 0x100), 0, 0x100);
        memcpy(G2W(b, sizeof DEVICE), DEVICE, sizeof DEVICE);
        ipc_wrote(ipc, index, 0x100);
    }
}

static void audio_device(IpcObject *self, Ipc *ipc) {
    static u32 event;
    if (!event) event = kernel_create_event();
    switch (ipc->command) {
    case 0: case 6: put_name(ipc, 0); IPC_PUSH(ipc, (u32)1); return;   /* ListAudioDeviceName(Auto) */
    case 1: case 7: return;                                            /* SetAudioDeviceOutputVolume(Auto) */
    case 2: case 8: { f32 v = 1.0f; ipc_push(ipc, &v, 4); return; }   /* GetAudioDeviceOutputVolume(Auto) */
    case 3: case 10: case 13: put_name(ipc, 0); return;                /* GetActiveAudioDeviceName(Auto) */
    case 4: case 11: case 12: ipc_copy_handle(ipc, event); return;     /* device change / input / output events */
    case 5: IPC_PUSH(ipc, (u32)CHANNELS); return;                      /* GetActiveChannelCount */
    }
    ipc_unknown(ipc, self);
}

static void renderer_manager(IpcObject *self, Ipc *ipc) {
    switch (ipc->command) {
    case 1: IPC_PUSH(ipc, (u64)0x10000); return;                       /* GetWorkBufferSize */
    case 2: case 4:                                                    /* GetAudioDeviceService(WithRevisionInfo) */
        ipc_object(ipc, ipc_new_object("audren:IAudioDevice", audio_device, NULL));
        return;
    }
    if (ipc->command == 0) rt_fatal("the game opened an audio renderer, which is not implemented");
    ipc_unknown(ipc, self);
}

IpcObject *service_audio(const char *name) {
    if (!strcmp(name, "audout:u")) return ipc_new_object("audout:u", manager, NULL);
    if (!strcmp(name, "audren:u")) return ipc_new_object("audren:u", renderer_manager, NULL);
    return NULL;
}

/* (rollback build, M2) The audio output's bookkeeping for a savestate: the buffers the game has
 * appended and not had back, and those released and not yet collected. After a load the game
 * waits for the buffers its memory says are out; without this the ones it collected since the
 * save never came back, and each load left it fewer to mix into. The device's position runs on:
 * a held buffer whose end the device has passed is released at once.
 * M6, the sound itself: a load puts the game's mixer back to the save, and it mixes that stretch
 * again, while what it mixed the first time was still queued and partly played: every rollback
 * repeated a slice of sound (33-117 ms; 150-200 rollbacks a match on the PC ahead). Now the save
 * keeps how far the mixer was (mix); a load puts it back there. What was queued since and not yet
 * played stays until the run again writes over it, and what was played since is left out of the next
 * appends, so the sound goes on from where the device is, without a repeat or a gap.
 * (0.6.4: up to 0.6.3 the load threw the queued sound away at once. The queue is about 55 ms, so a
 * rollback of 4 frames or more left it empty while the frames ran again: a hole at about every second
 * one, on every system, 600 to 3,200 in a three minute fight on a bad line.)
 * SSBU_RB_AUDIO_SPLICE=1: that way; 0: no splice at all, every rollback repeats a slice. */
typedef struct AudioSave { struct { u64 tag, end; } held[MAX_BUFFERS]; u32 head, count; u64 released[MAX_BUFFERS * 2]; u32 nreleased; u64 wpos; } AudioSave;
static long long splice_loads;
static u64 splice_dropped, splice_skipped;
void *audio_rb_save(void) {
    AudioSave *s = calloc(1, sizeof *s);
    if (!audio.event) return s;   /* (no audio output opened yet: its lock isn't set up) */
    EnterCriticalSection(&audio.lock);
    memcpy(s->held, audio.held, sizeof s->held);
    s->head = audio.head; s->count = audio.count;
    memcpy(s->released, audio.released, sizeof s->released);
    s->nreleased = audio.nreleased;
    s->wpos = audio.mix;
    LeaveCriticalSection(&audio.lock);
    return s;
}

void audio_rb_load(const void *p) {
    const AudioSave *s = p;
    if (!audio.event) return;
    static int splice = -1;
    if (splice < 0) { const char *e = getenv("SSBU_RB_AUDIO_SPLICE"); splice = e && (*e == '0' || *e == '1') ? *e - '0' : 2; }
    EnterCriticalSection(&audio.lock);
    memcpy(audio.held, s->held, sizeof s->held);
    audio.head = s->head; audio.count = s->count;
    memcpy(audio.released, s->released, sizeof s->released);
    audio.nreleased = s->nreleased;
    u64 dropped = 0, skip = 0;
    if (splice && s->wpos && audio.mix >= s->wpos) {   /* (the mixer now at or past where it was at the save) */
        u64 cut = s->wpos > audio.rpos ? s->wpos : audio.rpos;   /* (from here on what is queued gets mixed again) */
        if (audio.wpos > cut) dropped = audio.wpos - cut;
        if (splice == 1) audio.wpos = cut;
        audio.mix = s->wpos;
        skip = audio.rpos > s->wpos ? audio.rpos - s->wpos : 0;   /* (played since the save) */
        splice_loads++; splice_dropped += dropped; splice_skipped += skip;
    }
    LeaveCriticalSection(&audio.lock);
    if (splice_loads && (splice_loads <= 3 || splice_loads % 200 == 0))
        fprintf(stderr, "[audio] rollback %lld: %.1f ms of sound queued since the save mixed again, %.1f ms already heard left out "
                "(so far: %.1f s mixed again, %.1f s left out)\n", splice_loads, dropped / (double)(RATE / 1000 * FRAME), skip / (double)(RATE / 1000 * FRAME),
                splice_dropped / (double)(RATE * FRAME), splice_skipped / (double)(RATE * FRAME));
    if (audio.event) kernel_signal_event(audio.event);
}
