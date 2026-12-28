/* The sound of a menu's scroll bar held with the mouse (2026-12-25): the game's own for a square
 * drawn in the stage editor (main+0x31d59f0) - se_stage_sp_edit_draw_start as the bar is taken, then one sound while the square
 * grows, here as the bar goes down, and another while it shrinks, as it goes up. Each begins at its beginning when the way
 * changes or the bar stood still (its rise is in the sound itself), and there is none while it stands still.
 *
 * The game has that editor's sounds in memory in the editor alone, so they are played here, over the game's own mix, at the
 * volume of its sound effects. They come out of the player's own game files, put in dump/menu_skin.bin by
 * tools/menu_skin.py as they are there (kind 3); nothing of them is in this project. Without them: no sound.
 *
 * What a sound can be there: "IDSP" (big-endian; the DSP's ADPCM, 14 samples in 8 bytes) or "OPUS" (a big-endian head, then
 * the SDK's Opus file: little-endian, packets of a big-endian size and final range before their data). */
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "host.h"
#include "audio.h"
#include "game_audio.h"
#include "ui_sound.h"

#ifdef SSBU_HAVE_OPUS
typedef struct OpusDecoder OpusDecoder;
OpusDecoder *opus_decoder_create(int rate, int channels, int *error);
int opus_decode(OpusDecoder *st, const unsigned char *data, int len, short *pcm, int frame_size, int decode_fec);
void opus_decoder_destroy(OpusDecoder *st);
#endif

typedef struct { short *pcm; u32 frames, channels, rate, loop0, loop1; float level; } Sound;
enum { SOUNDS = 3 };
static Sound snd[SOUNDS];             /* (the start; 1 the bar goes down, 2 it goes up) */
static volatile LONG ready, asked;    /* (snd read: the output's thread may look) */
static volatile LONG starts;
static volatile u64 moved_at;
static volatile int moved_way;

static u32 b32(const u8 *p) { return (u32)p[0] << 24 | (u32)p[1] << 16 | (u32)p[2] << 8 | p[3]; }
static int b16(const u8 *p) { return (short)(p[0] << 8 | p[1]); }
static u32 l32(const u8 *p) { return (u32)p[3] << 24 | (u32)p[2] << 16 | (u32)p[1] << 8 | p[0]; }
static int fits(u32 rate, u32 channels, u32 frames) { return rate >= 8000 && rate <= 96000 && channels >= 1 && channels <= 2 && frames > 0 && frames < rate * 30; }

static int read_idsp(Sound *s, const u8 *d, u32 size) {
    if (size < 0x40) return 0;
    u32 ch = b32(d + 8), rate = b32(d + 0xc), n = b32(d + 0x10), l0 = b32(d + 0x14), l1 = b32(d + 0x18), inter = b32(d + 0x1c), head = b32(d + 0x20),
        apart = b32(d + 0x24), start = b32(d + 0x28), each = b32(d + 0x2c);
    if (!fits(rate, ch, n) || start >= size || head >= size || size - head < 0x60 || apart > size || (ch == 2 && size - head - 0x60 < apart)) return 0;
    if (!each) each = (size - start) / ch;
    if (!inter) inter = each;
    s->pcm = calloc(n, 2 * ch);
    if (!s->pcm) return 0;
    for (u32 c = 0; c < ch; c++) {
        const u8 *h = d + head + c * apart;
        int coef[16], h1 = b16(h + 0x40), h2 = b16(h + 0x42);
        for (int i = 0; i < 16; i++) coef[i] = b16(h + 0x1c + 2 * i);
        for (u32 at = 0, f = 0; at < n; at += 14, f++) {
            u64 in = (u64)f * 8, where = start + in / inter * inter * ch + c * (u64)inter + in % inter;
            if (where + 8 > size) break;
            const u8 *p = d + where;
            int k = p[0] >> 4 & 7, scale = 1 << (p[0] & 15);
            for (u32 i = 0; i < 14 && at + i < n; i++) {
                int v = i & 1 ? p[1 + i / 2] & 15 : p[1 + i / 2] >> 4;
                if (v > 7) v -= 16;
                v = (int)(((long long)v * scale * 2048 + 1024 + (long long)coef[2 * k] * h1 + (long long)coef[2 * k + 1] * h2) >> 11);
                v = v > 32767 ? 32767 : v < -32768 ? -32768 : v;
                h2 = h1; h1 = v;
                s->pcm[(at + i) * ch + c] = (short)v;
            }
        }
    }
    s->frames = n; s->channels = ch; s->rate = rate; s->loop0 = l0; s->loop1 = l1;
    return 1;
}
static int read_opus(Sound *s, const u8 *d, u32 size) {
#ifdef SSBU_HAVE_OPUS
    if (size < 0x60) return 0;
    u32 n = b32(d + 8), l0 = b32(d + 0x14), l1 = b32(d + 0x18), at = b32(d + 0x20);
    if (at > size - 0x28 || (at & 3) || l32(d + at) != 0x80000001u)
        for (at = 0x20; at < 0x60 && at < size - 0x28 && l32(d + at) != 0x80000001u; at += 4) {}
    if (at > size - 0x28 || l32(d + at) != 0x80000001u) return 0;
    u32 ch = d[at + 9], rate = l32(d + at + 0xc), data = l32(d + at + 0x10), skip = d[at + 0x1c] | (u32)d[at + 0x1d] << 8;
    if (!fits(rate, ch, n) || data > size - at - 8 || l32(d + at + data) != 0x80000004u) return 0;
    u32 p = at + data + 8, end = l32(d + at + data + 4), done = 0, cap = n + skip + 5760;
    end = end > size - p ? size : p + end;
    int err = 0;
    OpusDecoder *o = opus_decoder_create((int)rate, (int)ch, &err);
    short *pcm = calloc(cap, 2 * ch);
    while (o && pcm && p + 8 < end && done < n + skip) {
        u32 len = b32(d + p);
        if (!len || len > end - p - 8) break;
        int got = opus_decode(o, d + p + 8, (int)len, pcm + done * ch, (int)(cap - done), 0);
        if (got <= 0) break;
        done += (u32)got;
        p += 8 + len;
    }
    if (o) opus_decoder_destroy(o);
    if (!pcm || done <= skip) { free(pcm); return 0; }
    memmove(pcm, pcm + skip * ch, (size_t)(done - skip) * 2 * ch);
    s->pcm = pcm;
    s->frames = done - skip < n ? done - skip : n;
    s->channels = ch; s->rate = rate; s->loop0 = l0; s->loop1 = l1;
    return 1;
#else
    (void)s; (void)d; (void)size;
    return 0;
#endif
}
static int read_sound(Sound *s, const u8 *d, u32 size) {
    int ok = size > 4 && (!memcmp(d, "IDSP", 4) ? read_idsp(s, d, size) : !memcmp(d, "OPUS", 4) ? read_opus(s, d, size) : 0);
    if (ok && (s->loop1 <= s->loop0 || s->loop1 > s->frames || s->loop1 - s->loop0 < s->rate / 20)) { s->loop0 = 0; s->loop1 = s->frames; }
    return ok;
}

static void set_levels(void);
static DWORD WINAPI reader(void *arg) {
    static const char *const names[SOUNDS] = {"scroll_start", "scroll_grow", "scroll_shrink"};
    (void)arg;
    int got = 0;
    char what[SOUNDS][8] = {"none", "none", "none"};
    FILE *f = fopen("dump/menu_skin.bin", "rb");
    u8 head[12], e[44];
    if (f && fread(head, 1, 12, f) == 12 && !memcmp(head, "OSSKIN1", 8)) {
        u32 n = l32(head + 8);
        for (u32 i = 0; i < n && i < 256; i++) {
            if (fseek(f, 12 + 44 * (long)i, SEEK_SET) || fread(e, 1, 44, f) != 44) break;
            u32 kind = l32(e + 24), at = l32(e + 36), size = l32(e + 40);
            if (kind != 3 || e[23] || size < 16 || size > 8u << 20) continue;
            for (int k = 0; k < SOUNDS; k++) {
                if (strcmp((char *)e, names[k]) || snd[k].pcm) continue;
                u8 *d = malloc(size);
                if (d && !fseek(f, (long)at, SEEK_SET) && fread(d, 1, size, f) == size) {
                    memcpy(what[k], d, 4); what[k][4] = 0;
                    if (read_sound(&snd[k], d, size)) got |= 1 << k;
                }
                free(d);
            }
        }
    }
    if (f) fclose(f);
    set_levels();
    if (got) __atomic_store_n(&ready, 1, __ATOMIC_RELEASE);
    fprintf(stderr, "[mouse] the scroll bars' sound, the stage editor's: %s (its start %s, %.2f s; down %s, %.2f s; up %s, %.2f s)\n",
            got == 7 ? "read" : got ? "not all of the three read" : "not there (dump/menu_skin.bin is made from your game by a rebuild)",
            what[0], snd[0].rate ? snd[0].frames / (double)snd[0].rate : 0, what[1], snd[1].rate ? snd[1].frames / (double)snd[1].rate : 0,
            what[2], snd[2].rate ? snd[2].frames / (double)snd[2].rate : 0);
    return 0;
}
void ui_scroll_ready(void) {
    if (asked || InterlockedExchange(&asked, 1)) return;
    HANDLE t = CreateThread(NULL, 0, reader, NULL, 0, NULL);
    if (t) CloseHandle(t);
}
void ui_scroll_start(void) { InterlockedIncrement(&starts); }
void ui_scroll_moves(int down) { moved_way = down ? 1 : 2; moved_at = rt_now_ns(); }

#define DEVICE_RATE 48000
#define LEVEL 0.7f     /* (over the game's effects volume) */
#define STILL 90000000ull
static float sample(const Sound *s, double at, u32 c, u32 end, u32 back) {   /* (between its two samples; back: where the end goes on) */
    u32 i = (u32)at, j = i + 1 >= end ? back : i + 1;
    if (s->channels == 1) c = 0;
    float t = (float)(at - i);
    return s->pcm[i * s->channels + c] * (1 - t) + s->pcm[j * s->channels + c] * t;
}
static double loudness(const Sound *s) {
    double sum = 0;
    u32 n = s->pcm ? s->frames * s->channels : 0;
    for (u32 i = 0; i < n; i++) sum += (double)s->pcm[i] * s->pcm[i];
    return n ? sqrt(sum / n) : 0;
}
/* (how loud the editor plays the two beside the start: measured in the clip he sent of it, 0.31 and 0.39 of the start's) */
static void set_levels(void) {
    static const double beside[SOUNDS] = {1, 0.31, 0.39};
    double a = loudness(&snd[0]);
    for (int k = 1; k < SOUNDS; k++) {
        double b = loudness(&snd[k]), g = a > 1 && b > 1 ? beside[k] * a / b : 1;
        snd[k].level = (float)(g > 3 ? 3 : g < 0.05 ? 0.05 : g);
    }
}
void ui_sound_mix(short *out, unsigned frames) {
    static LONG had;
    static double one = -1;   /* (where the start is; below 0: not playing) */
    static struct { double at; float gain; } run[SOUNDS];   /* (the two others) */
    if (!__atomic_load_n(&ready, __ATOMIC_ACQUIRE)) { had = starts; return; }
    if (starts != had) { had = starts; one = 0; }
    const Sound *a = &snd[0];
    u64 now = rt_now_ns(), at = moved_at;
    int way = at && now - at < STILL ? moved_way : 0, on = 0;
    if (!a->pcm) one = -1;
    for (int k = 1; k < SOUNDS; k++) {
        if (!snd[k].pcm) continue;
        if (way == k && run[k].gain <= 0) run[k].at = 0;
        on |= way == k || run[k].gain > 0;
    }
    if (one < 0 && !on) return;
    float level = LEVEL * (float)game_audio_get(GAME_AUDIO_EFFECTS) / 100 * (float)audio_master_volume() / 100;
    for (unsigned i = 0; i < frames; i++) {
        float l = 0, r = 0;
        if (one >= 0) {
            l += sample(a, one, 0, a->frames, a->frames - 1); r += sample(a, one, 1, a->frames, a->frames - 1);
            one += (double)a->rate / DEVICE_RATE;
            if (one >= a->frames) one = -1;
        }
        for (int k = 1; k < SOUNDS; k++) {
            const Sound *b = &snd[k];
            if (!b->pcm) continue;
            float gain = run[k].gain + (way == k ? 1.0f / (DEVICE_RATE / 200) : -1.0f / (DEVICE_RATE / 50));   /* (in over 5 ms, out over 20) */
            run[k].gain = gain = gain > 1 ? 1 : gain < 0 ? 0 : gain;
            if (gain <= 0) continue;
            l += b->level * gain * sample(b, run[k].at, 0, b->loop1, b->loop0); r += b->level * gain * sample(b, run[k].at, 1, b->loop1, b->loop0);
            run[k].at += (double)b->rate / DEVICE_RATE;
            if (run[k].at >= b->loop1) run[k].at -= b->loop1 - b->loop0;
        }
        for (int c = 0; c < 2; c++) {
            float v = out[2 * i + c] + level * (c ? r : l);
            out[2 * i + c] = (short)(v > 32767 ? 32767 : v < -32768 ? -32768 : v);
        }
    }
}
