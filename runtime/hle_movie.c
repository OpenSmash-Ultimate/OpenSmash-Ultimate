/* The game's movie player (its own code in main, around the SDK's movie library): a race that
 * the Switch's scheduling hides.
 *
 * The player's audio renderer takes the audio decoder's outputs from the player's
 * "MovieDecoderEventHandler" thread, copies them into PCM buffers and hands those to the audio
 * out callback. Its Close frees `pending` (the decoder output it is part-way through) and zeroes
 * that pointer, under the renderer's lock; the lists of PCM buffers are emptied by the call
 * after it (main+0x36f6080), without the lock. The renderer's output step
 * (main+0x36f5720) returns at once while it has no free buffer, and otherwise reads `pending`.
 *
 * Stop ends the event thread before those two calls. Starting a movie over (the player's Start
 * with the movie at its end, main+0x36f26f0) makes them while the event thread keeps running,
 * so a decoder output that arrives between them meets free buffers and no `pending`: the event
 * thread reads through the null pointer ("reading address 0x28", or 0x4, in the output step).
 * It shows a few seconds after the game starts, as the title screen's movie begins. On
 * the Switch the two calls follow each other within a microsecond; here Windows can preempt the
 * player's thread between them for a whole time slice, which happens often on a busy PC.
 *
 * The fix: Close first empties those lists itself, under the lock - what the next call does
 * anyway. Then no free buffer is listed while `pending` is gone: only Open lists buffers again,
 * after it has made a new `pending`.
 *
 * And the renderer's Flush (main+0x36f6620, which the player's Seek calls among others): it empties the
 * lists and fills the free one again from the pool, whether there is a `pending` or not. Between Close
 * and Open that brings the race back, with buffers over a pool that Close has freed (the same null read on
 * the event thread was still reported from 0.6.3 and 0.6.4-rc.3). So a Flush of a closed renderer
 * only empties the lists, as Close leaves them; Open always makes `pending` first and lists the
 * buffers itself. */
#include <stdio.h>

#include "host.h"

#define RENDERER_FREE 0x70   /* std::vector<movie::Buffer>: PCM buffers to fill */
#define RENDERER_FULL 0x88   /* std::vector<movie::Buffer>: PCM buffers filled, for the audio out callback */
#define RENDERER_INPUT 0x58  /* the decoder's outputs waiting, begin and end */
#define RENDERER_PENDING 0xA0   /* movie::Buffer *: from Open to Close */
#define RENDERER_LOCK 0xB8   /* std::mutex */
#define BUFFER_SIZE 0x40     /* sizeof(movie::Buffer) */

static void empty_buffers(Cpu *c, u64 vector) {
    u64 begin = ld64(vector), end = ld64(vector + 8);
    while (end != begin) {
        end -= BUFFER_SIZE;
        rt_callsym(c, "_ZN5movie6BufferD1Ev", 1, end);
        st64(vector + 8, end);
    }
}

/* The audio renderer's Close. */
/* signature: 16 words, sha256 86bd7e6ce224f325 */
HLE_WRAP(71036f6400) {
    u64 renderer = c->x[0], lr = c->x[30];
    rt_callsym(c, "_ZNSt3__15mutex4lockEv", 1, renderer + RENDERER_LOCK);
    empty_buffers(c, renderer + RENDERER_FREE);
    empty_buffers(c, renderer + RENDERER_FULL);
    rt_callsym(c, "_ZNSt3__15mutex6unlockEv", 1, renderer + RENDERER_LOCK);
    c->x[0] = renderer;
    c->x[30] = lr;
    f_71036f6400_orig(c);
}

/* The audio renderer's Flush. */
/* signature: 16 words, sha256 6dc7bed1914778a4 */
HLE_WRAP(71036f6620) {
    u64 renderer = c->x[0], lr = c->x[30];
    rt_callsym(c, "_ZNSt3__15mutex4lockEv", 1, renderer + RENDERER_LOCK);
    int closed = !ld64(renderer + RENDERER_PENDING);
    if (closed) {
        st64(renderer + RENDERER_INPUT + 8, ld64(renderer + RENDERER_INPUT));   /* (as Flush does) */
        empty_buffers(c, renderer + RENDERER_FREE);
        empty_buffers(c, renderer + RENDERER_FULL);
    }
    rt_callsym(c, "_ZNSt3__15mutex6unlockEv", 1, renderer + RENDERER_LOCK);
    c->x[0] = renderer;
    c->x[30] = lr;
    if (closed) {
        static int said;
        if (said++ < 4) fprintf(stderr, "[movie] a flush of a closed audio renderer: no buffer listed\n");
        return;
    }
    f_71036f6620_orig(c);
}

/* ---- the video decoder closed twice --------------------------------------------------------
 * The movie library's decoders are components with a thread of their own. When the player stops, its
 * thread tells the decoder to go to the state "loaded", then frees the buffers it had given it. The
 * decoder's thread takes the order (subsdk0+0x2741a0), closes the decoder and only then looks whether every
 * buffer is back (+0x275000): with one still out the answer is "not ready", the order stays in the
 * queue and all of it is done once more 100 ms later, the closing included. The library has eight such
 * closings; seven ask first whether the decoder is open, the one of the game's movies (+0x2a27a0) does
 * not: it closes the closed one, whose lock is gone, and the SDK writes through the null pointer
 * ("writing address 0x10" under subsdk0+0x2acc00, as the title screen's movie stops; from 0.6.2 on).
 *
 * The fix: that one asks too. With its lock gone it skips what is closed and does the rest (+0x273f60),
 * as the other seven do. Nothing that worked goes another way: without the lock it always ended in
 * that write. Its address is only ever called through a pointer, so its entry in the dispatch
 * table is taken at the start (no HLE_WRAP: the game's own C and library stay as they are). */
#define DECODER_CLOSE 0x2a27a0   /* in subsdk0: x0 the component */
#define DECODER_REST 0x273f60    /* what each closing ends with: what the component had taken, given back */
#define DECODER_SESSION 0x110    /* in the component: its decoder's own data */
#define DECODER_LOCK 0x4038      /* in there: the lock, from the opening to the closing */

static u64 decoder_close;   /* the library's own */

static void close_decoder(Cpu *c) {
    u64 own = ld64(c->x[0] + DECODER_SESSION);
    if (own && !ld64(own + DECODER_LOCK)) {
        static int said;
        if (said++ < 4) fprintf(stderr, "[movie] the video decoder was closed already: not closed again\n");
        rt_lookup(rt_module_subsdk0.base + DECODER_REST)(c);
        return;
    }
    rt_lookup(decoder_close)(c);
}

/* Once the modules are loaded, before the game's threads start. */
void movie_start(void) {
    static const u32 CODE[] = {0xa9be4ff4, 0xa9017bfd, 0x910043fd, 0xf9408814, 0xaa0003f3, 0x91004280};
    u64 at = rt_module_subsdk0.base + DECODER_CLOSE;
    if (rt_module_subsdk0.text_size <= DECODER_CLOSE) return;   /* (another game: tools/mac/boottest) */
    for (u32 i = 0; i < sizeof CODE / sizeof *CODE; i++)
        if (ld32(at + i * 4) != CODE[i]) { fprintf(stderr, "[movie] the decoder's closing is not as expected: left alone\n"); return; }
    decoder_close = rt_hook_function(at, rt_native(close_decoder, "a movie decoder's closing"));
}

/* ---- the player's pre-roll ---------------------------------------------------------------
 * The player's Start (main+0x36f26f0) waits, before it starts the audio and video renderers,
 * until both have something to show: the video renderer more than one picture ([[player+0x58]]
 * +0xB0), the audio one more than 8 PCM buffers, 16 when it cuts the decoder's output into
 * fixed-size frames ([[player+0x68]]+0x110, +0x50) - as the SDK's movie sample does. It polls
 * that every 10 ms (nn::os::SleepThread), at most 50 times, 125 for Vorbis audio, then starts
 * anyway, holding the player's lock all the while (the game's main thread waits on it).
 *
 * The opening movie never gets there: its input is read in the file's order (the extractor
 * hands each sample to the track it belongs to), and the next sample after the first video
 * pictures is one more picture, which the video decoder has no room for until the renderer
 * shows one; the audio behind it is not read. So no audio buffer comes, and Start waits its
 * full 1.25 s, then starts the renderers with no audio, as it would after any timeout; the audio
 * comes within a few ms of the first picture shown. Measured headless (2026-11-11): the video
 * renderer had 3 pictures and the audio one 0 buffers at each of the 125 polls, then 16 buffers
 * 5 ms after the first picture.
 *
 * The fix: once the video is ready, a poll that finds the audio buffers no more than three polls
 * (30 ms) ago does not sleep. Start then goes through the polls left at once and starts as its
 * timeout would have it start, without the wait. Audio that is still coming in keeps the
 * polls sleeping, and Start waits for it as the game means it to. */
#define PLAYER_VIDEO 0x58           /* the video renderer's holder: its first word the renderer */
#define PLAYER_AUDIO 0x68           /* the audio renderer's holder */
#define VIDEO_PICTURES 0xB0         /* i64: pictures the video renderer has received */
#define AUDIO_FIXED_FRAMES 0x50     /* u8: the decoder's output cut into fixed-size frames */
#define AUDIO_BUFFERS 0x110         /* i64: PCM buffers the audio renderer has filled */
#define PREROLL_POLL 10000000ull    /* ns: Start's sleep between two polls */
#define PREROLL_STILL 3             /* polls without a new audio buffer that end the wait */

typedef struct Preroll { u64 player; i64 audio; u32 polls, still; u64 since; } Preroll;
static _Thread_local Preroll preroll;

/* signature: 16 words, sha256 653ad22cdc9a960a */
HLE_WRAP(71036f26f0) {
    Preroll outer = preroll;   /* (Start does not call itself; kept all the same) */
    preroll = (Preroll){c->x[0], -1, 0, 0, rt_now_ns()};
    f_71036f26f0_orig(c);
    preroll = outer;
}

/* From SleepThread (kernel.c): 1 if this sleep is a poll of Start's pre-roll that has nothing
 * left to wait for, and is not slept. */
int movie_preroll_skip(u64 ns) {
    Preroll *p = &preroll;
    if (!p->player || ns != PREROLL_POLL) return 0;
    u64 video = ld64(p->player + PLAYER_VIDEO), audio = ld64(p->player + PLAYER_AUDIO);
    if (video && (video = ld64(video)) && (i64)ld64(video + VIDEO_PICTURES) <= 1) { p->still = 0; return 0; }
    if (!audio || !(audio = ld64(audio))) return 0;
    i64 buffers = (i64)ld64(audio + AUDIO_BUFFERS);
    p->polls++;
    if (buffers != p->audio) { p->audio = buffers; p->still = 0; return 0; }
    if (++p->still < PREROLL_STILL) return 0;
    if (p->still == PREROLL_STILL) {
        static int said;
        if (said++ < 4)
            fprintf(stderr, "[movie] pre-roll: no new audio for %d polls with the video ready (%lld audio buffers, %s needed): "
                    "started %.0f ms into it, not after its timeout\n", PREROLL_STILL, (long long)buffers,
                    *P(u8, audio + AUDIO_FIXED_FRAMES) ? "over 16" : "over 8", (rt_now_ns() - p->since) / 1e6);
    }
    return 1;
}
