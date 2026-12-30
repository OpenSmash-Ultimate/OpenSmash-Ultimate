/* H.264 for the video decode engine: the parameter sets written back from a job's picture setup,
 * and the decoder the frames go to (gpu_h264.h). gpu_host1x.c drives it. */
#define _CRT_SECURE_NO_WARNINGS
#include <stdlib.h>
#include <string.h>

#include "gpu_h264.h"

/* ---- the parameter sets ----------------------------------------------------------------- */
typedef struct Bits { uint8_t *out; uint32_t cap, n, bit, zeros; int over; uint8_t acc; } Bits;   /* n bytes written, emulation prevention included */

static void put_byte(Bits *b, uint8_t v) {
    if (b->zeros >= 2 && v <= 3) {   /* (00 00 0x in the payload: 00 00 03 0x) */
        if (b->n >= b->cap) { b->over = 1; return; }
        b->out[b->n++] = 3;
        b->zeros = 0;
    }
    if (b->n >= b->cap) { b->over = 1; return; }
    b->out[b->n++] = v;
    b->zeros = v ? 0 : b->zeros + 1;
}
static void put_bits(Bits *b, uint32_t count, uint32_t v) {
    while (count--) {
        b->acc = (uint8_t)(b->acc << 1 | ((v >> count) & 1));
        if (++b->bit == 8) { put_byte(b, b->acc); b->bit = 0; b->acc = 0; }
    }
}
static void put_ue(Bits *b, uint32_t v) {
    uint64_t x = (uint64_t)v + 1;
    uint32_t len = 0;
    while ((x >> len) > 1) len++;
    put_bits(b, len, 0);
    put_bits(b, len + 1, (uint32_t)x);
}
static void put_se(Bits *b, int32_t v) { put_ue(b, v > 0 ? 2u * (uint32_t)v - 1 : 2u * (uint32_t)-v); }
static void start(Bits *b, uint8_t nal) {   /* a start code and the NAL header, outside emulation prevention */
    static const uint8_t code[4] = {0, 0, 0, 1};
    for (int i = 0; i < 4; i++) {
        if (b->n >= b->cap) { b->over = 1; return; }
        b->out[b->n++] = code[i];
    }
    if (b->n >= b->cap) { b->over = 1; return; }
    b->out[b->n++] = nal;
    b->zeros = 0;
    b->bit = 0;
    b->acc = 0;
}
static void trailing(Bits *b) {   /* rbsp_trailing_bits */
    put_bits(b, 1, 1);
    if (b->bit) put_bits(b, 8 - b->bit, 0);
}

static uint32_t rd32(const uint8_t *p) { return (uint32_t)p[0] | (uint32_t)p[1] << 8 | (uint32_t)p[2] << 16 | (uint32_t)p[3] << 24; }
static int32_t sext(uint32_t v, int bits) { return (int32_t)(v << (32 - bits)) >> (32 - bits); }

uint32_t h264_write_headers(const uint8_t *s, uint8_t *out, uint32_t cap, const char **why) {
    uint64_t f = (uint64_t)rd32(s + 0xB0) | (uint64_t)rd32(s + 0xB4) << 32;
    uint32_t poc_type = (uint32_t)(f >> 14) & 3, chroma = (uint32_t)(f >> 12) & 3;
    uint32_t width = rd32(s + 0x64), height = rd32(s + 0x68), frames_only = rd32(s + 0x60) & 1;
    uint32_t l0 = rd32(s + 0x78), l1 = rd32(s + 0x7C);
    const char *no = NULL;
    for (uint32_t i = 0x1C0; i < 0x2A0; i++)
        if (s[i] != 16) no = "scaling lists that are not flat";
    if (poc_type == 1) no = "pic_order_cnt_type 1";
    if (chroma != 1) no = "a chroma format other than 4:2:0";
    if (!width || !height || width > 512 || height > 512 || l0 > 31 || l1 > 31) no = "a picture setup out of range";
    if (why) *why = no;
    if (no) return 0;
    /* The reference frames the sequence keeps (max_num_ref_frames) are not in the setup; the PPS's
     * default count of list 0 is the encoder's (x264 writes its --ref there), and too many would
     * change the default reference lists of B pictures (8.2.4.2.3). */
    uint32_t refs = (l0 > l1 ? l0 : l1) + 1;
    uint32_t mbs = width * height * (frames_only ? 1 : 2);
    /* the smallest level that takes the frame size and whose decoded picture buffer holds them
     * (A.3.1, table A-1), so that a decoder holds back as few pictures as it can */
    static const struct { uint8_t level; uint32_t frame_mbs, dpb_mbs; } levels[] = {
        {30, 1620, 8100}, {31, 3600, 18000}, {32, 5120, 20480}, {40, 8192, 32768}, {42, 8704, 34816}, {50, 22080, 110400}, {51, 36864, 184320}};
    uint32_t level = 52;
    for (uint32_t i = 0; i < sizeof levels / sizeof *levels; i++)
        if (levels[i].frame_mbs >= mbs && levels[i].dpb_mbs / mbs >= refs) { level = levels[i].level; break; }
    Bits b = {out, cap, 0, 0, 0, 0, 0};
    start(&b, 0x67);   /* SPS */
    put_bits(&b, 8, 100);   /* profile_idc: High */
    put_bits(&b, 8, 0);     /* constraint flags */
    put_bits(&b, 8, level);
    put_ue(&b, 0);          /* seq_parameter_set_id */
    put_ue(&b, chroma);
    put_ue(&b, 0);          /* bit_depth_luma_minus8 */
    put_ue(&b, 0);          /* bit_depth_chroma_minus8 */
    put_bits(&b, 1, 0);     /* qpprime_y_zero_transform_bypass_flag */
    put_bits(&b, 1, 0);     /* seq_scaling_matrix_present_flag */
    put_ue(&b, (uint32_t)(f >> 8) & 15);   /* log2_max_frame_num_minus4 */
    put_ue(&b, poc_type);
    if (poc_type == 0) put_ue(&b, rd32(s + 0x58) & 15);   /* log2_max_pic_order_cnt_lsb_minus4 */
    put_ue(&b, refs);       /* max_num_ref_frames */
    put_bits(&b, 1, 0);     /* gaps_in_frame_num_value_allowed_flag */
    put_ue(&b, width - 1);
    put_ue(&b, height - 1);
    put_bits(&b, 1, frames_only);
    if (!frames_only) put_bits(&b, 1, (uint32_t)f & 1);   /* mb_adaptive_frame_field_flag */
    put_bits(&b, 1, (uint32_t)(f >> 1) & 1);   /* direct_8x8_inference_flag */
    put_bits(&b, 1, 0);     /* frame_cropping_flag */
    put_bits(&b, 1, 1);     /* vui_parameters_present_flag: only for the bitstream restriction */
    for (int i = 0; i < 8; i++) put_bits(&b, 1, 0);   /* aspect ratio, overscan, video signal, chroma location, timing, NAL HRD, VCL HRD, pic_struct */
    put_bits(&b, 1, 1);     /* bitstream_restriction_flag */
    put_bits(&b, 1, 1);     /* motion_vectors_over_pic_boundaries_flag */
    put_ue(&b, 2);          /* max_bytes_per_pic_denom */
    put_ue(&b, 1);          /* max_bits_per_mb_denom */
    put_ue(&b, 16);         /* log2_max_mv_length_horizontal */
    put_ue(&b, 16);         /* log2_max_mv_length_vertical */
    /* No picture held back for display order: the engine puts each picture in its surface as it
     * is decoded, and the game shows them in display order itself. Media Foundation's decoder
     * (low latency mode) then gives every picture at once, B pictures too, in decoding order
     * (all 184 of Sephiroth's movie, each bit for bit as FFmpeg decodes it). With 2 here it held
     * pictures back up to 7 jobs, and the movie's last 2 were never given before VIC asked. */
    put_ue(&b, 0);          /* max_num_reorder_frames */
    put_ue(&b, refs);       /* max_dec_frame_buffering */
    trailing(&b);
    start(&b, 0x68);   /* PPS */
    put_ue(&b, 0);          /* pic_parameter_set_id */
    put_ue(&b, 0);          /* seq_parameter_set_id */
    put_bits(&b, 1, rd32(s + 0x70) & 1);   /* entropy_coding_mode_flag */
    put_bits(&b, 1, rd32(s + 0x74) & 1);   /* bottom_field_pic_order_in_frame_present_flag */
    put_ue(&b, 0);          /* num_slice_groups_minus1 */
    put_ue(&b, l0);
    put_ue(&b, l1);
    put_bits(&b, 1, (uint32_t)(f >> 2) & 1);   /* weighted_pred_flag */
    put_bits(&b, 2, (uint32_t)(f >> 32) & 3);  /* weighted_bipred_idc */
    put_se(&b, sext((uint32_t)(f >> 16) & 63, 6));   /* pic_init_qp_minus26 */
    put_se(&b, 0);          /* pic_init_qs_minus26 */
    put_se(&b, sext((uint32_t)(f >> 22) & 31, 5));   /* chroma_qp_index_offset */
    put_bits(&b, 1, rd32(s + 0x80) & 1);   /* deblocking_filter_control_present_flag */
    put_bits(&b, 1, (uint32_t)(f >> 3) & 1);   /* constrained_intra_pred_flag */
    put_bits(&b, 1, rd32(s + 0x84) & 1);   /* redundant_pic_cnt_present_flag */
    put_bits(&b, 1, rd32(s + 0x88) & 1);   /* transform_8x8_mode_flag */
    put_bits(&b, 1, 0);     /* pic_scaling_matrix_present_flag */
    put_se(&b, sext((uint32_t)(f >> 27) & 31, 5));   /* second_chroma_qp_index_offset */
    trailing(&b);
    return b.over ? 0 : b.n;
}

/* The next start code at or after i: its position, and *len its length (3 or 4); size if none. */
static uint32_t next_unit(const uint8_t *d, uint32_t size, uint32_t i, uint32_t *len) {
    for (; i + 3 <= size; i++)
        if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 1) {
            if (i > 0 && d[i - 1] == 0) { *len = 4; return i - 1; }
            *len = 3;
            return i;
        }
    *len = 0;
    return size;
}

int h264_starts_idr(const uint8_t *d, uint32_t size) {
    uint32_t len, i = 0;
    while ((i = next_unit(d, size, i, &len)) < size) {
        if (i + len >= size) return 0;
        uint32_t type = d[i + len] & 31;
        if (type >= 1 && type <= 5) return type == 5;
        i += len;
    }
    return 0;
}

uint32_t h264_strip_end_units(const uint8_t *d, uint32_t size) {
    uint32_t len, i = 0;
    while ((i = next_unit(d, size, i, &len)) < size) {
        if (i + len < size && ((d[i + len] & 31) == 10 || (d[i + len] & 31) == 11)) return i;
        i += len;
    }
    return size;
}

/* ---- the decoder: Media Foundation's ----------------------------------------------------- */
#ifdef _WIN32
#define COBJMACROS
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <initguid.h>
#include <mfapi.h>
#include <mferror.h>
#include <mftransform.h>
#include <stdio.h>

/* (defined here: mfplat.dll is loaded at run time, and these come from no import library) */
DEFINE_GUID(H264_CLSID_DECODER, 0x62CE7E72, 0x4C71, 0x4D20, 0xB1, 0x5D, 0x45, 0x28, 0x31, 0xA8, 0x7D, 0x9D);   /* CLSID_CMSH264DecoderMFT */
DEFINE_GUID(H264_IID_TRANSFORM, 0xBF94C121, 0x5B05, 0x4E6F, 0x80, 0x00, 0xBA, 0x59, 0x89, 0x61, 0x41, 0x4D);   /* IID_IMFTransform */
DEFINE_GUID(H264_LOW_LATENCY, 0x9C27891A, 0xED7A, 0x40E1, 0x88, 0xE8, 0xB2, 0x27, 0x27, 0xA0, 0x24, 0xEE);     /* CODECAPI_AVLowLatencyMode */

typedef struct Mf {
    int state;   /* 0 not yet, 1 ready, -1 none */
    IMFTransform *t;
    HRESULT (WINAPI *create_type)(IMFMediaType **);
    HRESULT (WINAPI *create_sample)(IMFSample **);
    HRESULT (WINAPI *create_buffer)(DWORD, IMFMediaBuffer **);
    HRESULT (WINAPI *shutdown)(void);
    uint32_t width, height;   /* the output's (aligned) frame size */
} Mf;
static Mf mf;   /* the movies' */

static double now_ms(void) {
    LARGE_INTEGER c, f;
    QueryPerformanceCounter(&c);
    QueryPerformanceFrequency(&f);
    return (double)c.QuadPart * 1000.0 / (double)f.QuadPart;
}

static int pick_output(Mf *m) {
    for (DWORD i = 0;; i++) {
        IMFMediaType *type = NULL;
        if (FAILED(IMFTransform_GetOutputAvailableType(m->t, 0, i, &type))) return 0;
        GUID sub;
        int ok = SUCCEEDED(IMFMediaType_GetGUID(type, &MF_MT_SUBTYPE, &sub)) && IsEqualGUID(&sub, &MFVideoFormat_NV12) &&
                 SUCCEEDED(IMFTransform_SetOutputType(m->t, 0, type, 0));
        if (ok) {
            UINT64 size = 0;
            if (FAILED(IMFMediaType_GetUINT64(type, &MF_MT_FRAME_SIZE, &size))) size = 0;   /* (0: pictures are skipped) */
            m->width = (uint32_t)(size >> 32);
            m->height = (uint32_t)size;
        }
        IMFMediaType_Release(type);
        if (ok) return 1;
    }
}

/* A decoder of its own in *m, ready for a movie. NULL, or what is missing (for the log) with nothing left open but Media
 * Foundation itself. The types before MFT_MESSAGE_NOTIFY_BEGIN_STREAMING: without them the decoder crashes there. */
static const char *mf_open(Mf *m) {
    HMODULE lib = LoadLibraryA("mfplat.dll");
    HRESULT (WINAPI *startup)(ULONG, DWORD) = lib ? (HRESULT (WINAPI *)(ULONG, DWORD))(void *)GetProcAddress(lib, "MFStartup") : NULL;
    m->create_type = lib ? (HRESULT (WINAPI *)(IMFMediaType **))(void *)GetProcAddress(lib, "MFCreateMediaType") : NULL;
    m->create_sample = lib ? (HRESULT (WINAPI *)(IMFSample **))(void *)GetProcAddress(lib, "MFCreateSample") : NULL;
    m->create_buffer = lib ? (HRESULT (WINAPI *)(DWORD, IMFMediaBuffer **))(void *)GetProcAddress(lib, "MFCreateMemoryBuffer") : NULL;
    if (!startup || !m->create_type || !m->create_sample || !m->create_buffer || FAILED(startup(MF_VERSION, MFSTARTUP_NOSOCKET)))
        return "Media Foundation is not there (a Windows N edition without its Media Feature Pack?)";
    m->shutdown = (HRESULT (WINAPI *)(void))(void *)GetProcAddress(lib, "MFShutdown");
    if (FAILED(CoCreateInstance(&H264_CLSID_DECODER, NULL, CLSCTX_INPROC_SERVER, &H264_IID_TRANSFORM, (void **)&m->t))) {
        m->t = NULL;
        return "Windows' H.264 decoder would not start";
    }
    IMFAttributes *attrs = NULL;
    if (SUCCEEDED(IMFTransform_GetAttributes(m->t, &attrs)) && attrs) {
        IMFAttributes_SetUINT32(attrs, &H264_LOW_LATENCY, TRUE);   /* (no holding back beyond what the stream says) */
        IMFAttributes_Release(attrs);
    }
    IMFMediaType *in = NULL;
    int ok = SUCCEEDED(m->create_type(&in)) && SUCCEEDED(IMFMediaType_SetGUID(in, &MF_MT_MAJOR_TYPE, &MFMediaType_Video)) &&
             SUCCEEDED(IMFMediaType_SetGUID(in, &MF_MT_SUBTYPE, &MFVideoFormat_H264)) && SUCCEEDED(IMFTransform_SetInputType(m->t, 0, in, 0)) &&
             pick_output(m);
    if (in) IMFMediaType_Release(in);
    if (!ok) {
        IMFTransform_Release(m->t);
        m->t = NULL;
        return "Windows' H.264 decoder takes no NV12 output";
    }
    IMFTransform_ProcessMessage(m->t, MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
    return NULL;
}

static int mf_start(void) {
    if (mf.state) return mf.state > 0;
    mf.state = -1;
    double t0 = now_ms();
    CoInitializeEx(NULL, COINIT_MULTITHREADED);   /* (this thread's: already set up either way is fine) */
    const char *no = mf_open(&mf);
    if (no) {
        fprintf(stderr, "[nvdec] H.264: %s: H.264 movies stay black\n", no);
        return 0;
    }
    IMFTransform_ProcessMessage(mf.t, MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
    fprintf(stderr, "[nvdec] H.264: decoded by Windows' H.264 decoder (Media Foundation), opened in %.0f ms\n", now_ms() - t0);
    mf.state = 1;
    return 1;
}

/* The first decoder a process opens takes 60 to 1,600 ms, nearly all of it in MFT_MESSAGE_NOTIFY_BEGIN_STREAMING; the next
 * one 2 to 3 ms (26/12/2026). It came at the first Final Smash movie, with the match standing still for both players. So one
 * is opened while the game starts, on a thread of its own, and closed again there: only what Windows keeps for the process is
 * wanted. The movies' own decoder is opened by mf_start as ever, whether this one is through, still at it, or failed.
 *
 * A crash in there must not end every start: ahead_note is written before and taken away after, or when the game is closed
 * meanwhile. A start that finds it opens nothing ahead, for good (one crash is then at most one strike against Vulkan,
 * gpu_vk.c's trial, which takes two). */
static char ahead_note[1100];   /* ("": none of this start's) */
void h264_ahead_closed(void) {
    if (ahead_note[0]) DeleteFileA(ahead_note);
}
static DWORD WINAPI open_ahead(void *arg) {
    (void)arg;
    double t0 = now_ms();
    HRESULT com = CoInitializeEx(NULL, COINIT_MULTITHREADED);
    Mf own;
    memset(&own, 0, sizeof own);
    const char *no = mf_open(&own);
    double t1 = now_ms();
    if (own.t) {
        /* (what Windows keeps is in these: they stay loaded) */
        HMODULE stays;
        GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_PIN, "msmpeg2vdec.dll", &stays);
        GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_PIN, "mfperfhelper.dll", &stays);
        IMFTransform_ProcessMessage(own.t, MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
        IMFTransform_Release(own.t);
    }
    if (own.shutdown) own.shutdown();   /* (set once MFStartup went well) */
    if (SUCCEEDED(com)) CoUninitialize();
    h264_ahead_closed();
    if (no) fprintf(stderr, "[nvdec] H.264: not opened ahead: %s\n", no);
    else fprintf(stderr, "[nvdec] H.264: Windows' decoder opened ahead in %.0f ms, closed in %.0f\n", t1 - t0, now_ms() - t1);
    return 0;
}
void h264_open_ahead(const char *folder) {
    const char *v = getenv("SSBU_H264_AHEAD");
    if (v && *v == '0') return;
    char path[sizeof ahead_note];
    CreateDirectoryA(folder, NULL);   /* (gpu_vk.c makes it too, later) */
    snprintf(path, sizeof path, "%s/h264_opening.txt", folder);
    if (GetFileAttributesA(path) != INVALID_FILE_ATTRIBUTES) {
        fprintf(stderr, "[nvdec] H.264: not opened ahead: a start before ended while it was (%s; without that file it is tried again)\n", path);
        return;
    }
    FILE *f = fopen(path, "w");
    int written = f && fputs("Windows' H.264 decoder is being opened while the game starts. If this file stays, the game ended there, and it is\n"
                             "not done any more: the first Final Smash movie may stop the game for up to a second or two. Delete it to try again.\n", f) >= 0;
    if (f && fclose(f)) written = 0;
    if (!written) {
        if (f) DeleteFileA(path);
        fprintf(stderr, "[nvdec] H.264: not opened ahead: no note could be written (%s)\n", path);
        return;
    }
    snprintf(ahead_note, sizeof ahead_note, "%s", path);
    HANDLE t = CreateThread(NULL, 0, open_ahead, NULL, 0, NULL);
    if (t) CloseHandle(t);
    else h264_ahead_closed();
}

/* Every picture the decoder has ready, to `got`. */
static void take_pictures(H264Picture got, void *user) {
    for (int changes = 0;;) {
        MFT_OUTPUT_STREAM_INFO info;
        memset(&info, 0, sizeof info);
        if (FAILED(IMFTransform_GetOutputStreamInfo(mf.t, 0, &info))) return;
        IMFSample *sample = NULL;
        IMFMediaBuffer *buf = NULL;
        if (!(info.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES)) {
            if (FAILED(mf.create_sample(&sample))) return;
            if (FAILED(mf.create_buffer(info.cbSize ? info.cbSize : 1920 * 1088 * 3 / 2, &buf))) { IMFSample_Release(sample); return; }
            IMFSample_AddBuffer(sample, buf);
            IMFMediaBuffer_Release(buf);
            buf = NULL;
        }
        MFT_OUTPUT_DATA_BUFFER ob;
        memset(&ob, 0, sizeof ob);
        ob.pSample = sample;
        DWORD status = 0;
        HRESULT hr = IMFTransform_ProcessOutput(mf.t, 0, 1, &ob, &status);
        if (ob.pEvents) IMFCollection_Release(ob.pEvents);
        if (hr == MF_E_TRANSFORM_STREAM_CHANGE) {   /* the first picture's size: the output type again */
            if (ob.pSample && ob.pSample != sample) IMFSample_Release(ob.pSample);
            if (sample) IMFSample_Release(sample);
            if (++changes > 3 || !pick_output(&mf)) return;
            continue;
        }
        if (FAILED(hr)) {   /* (MF_E_TRANSFORM_NEED_MORE_INPUT: nothing ready) */
            if (ob.pSample && ob.pSample != sample) IMFSample_Release(ob.pSample);
            if (sample) IMFSample_Release(sample);
            return;
        }
        IMFSample *out = ob.pSample;
        if (!out) {   /* (no picture after all) */
            if (sample) IMFSample_Release(sample);
            return;
        }
        LONGLONG tag = 0;
        IMFSample_GetSampleTime(out, &tag);
        if (SUCCEEDED(IMFSample_ConvertToContiguousBuffer(out, &buf))) {
            /* Locked whole, a frame is contiguous (a 2D buffer gives a packed copy): its rows' pitch is
             * what the length says, the chroma rows after the luma ones. */
            BYTE *data = NULL;
            DWORD length = 0;
            if (SUCCEEDED(IMFMediaBuffer_Lock(buf, &data, NULL, &length))) {
                uint32_t pitch = mf.height ? (uint32_t)((uint64_t)length * 2 / (3ull * mf.height)) : 0;
                if (data && mf.width && pitch >= mf.width)
                    got(user, (uint64_t)tag, mf.width, mf.height, data, data + (size_t)pitch * mf.height, pitch);
                IMFMediaBuffer_Unlock(buf);
            }
            IMFMediaBuffer_Release(buf);
        }
        IMFSample_Release(out);
        if (sample && sample != out) IMFSample_Release(sample);
    }
}

int h264_decode(const uint8_t *data, uint32_t size, uint64_t tag, H264Picture got, void *user) {
    if (!mf_start()) return -1;
    IMFSample *sample = NULL;
    IMFMediaBuffer *buf = NULL;
    BYTE *p = NULL;
    if (FAILED(mf.create_sample(&sample))) return 0;
    if (FAILED(mf.create_buffer(size, &buf)) || FAILED(IMFMediaBuffer_Lock(buf, &p, NULL, NULL))) {
        if (buf) IMFMediaBuffer_Release(buf);
        IMFSample_Release(sample);
        return 0;
    }
    memcpy(p, data, size);
    IMFMediaBuffer_Unlock(buf);
    IMFMediaBuffer_SetCurrentLength(buf, size);
    IMFSample_AddBuffer(sample, buf);
    IMFMediaBuffer_Release(buf);
    IMFSample_SetSampleTime(sample, (LONGLONG)tag);
    IMFSample_SetSampleDuration(sample, 1);
    HRESULT hr = IMFTransform_ProcessInput(mf.t, 0, sample, 0);
    if (hr == MF_E_NOTACCEPTING) {   /* pictures waiting to be taken first */
        take_pictures(got, user);
        hr = IMFTransform_ProcessInput(mf.t, 0, sample, 0);
    }
    IMFSample_Release(sample);
    take_pictures(got, user);
    return SUCCEEDED(hr);
}

void h264_drain(H264Picture got, void *user) {
    if (mf.state <= 0) return;
    IMFTransform_ProcessMessage(mf.t, MFT_MESSAGE_COMMAND_DRAIN, 0);
    take_pictures(got, user);
    IMFTransform_ProcessMessage(mf.t, MFT_MESSAGE_COMMAND_FLUSH, 0);
    IMFTransform_ProcessMessage(mf.t, MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
}
#elif defined(__linux__) && __has_include(<libavcodec/avcodec.h>)
/* ---- the decoder on Linux: FFmpeg's libavcodec, loaded when a movie first needs it (as ssbu-recomp's mf_ffmpeg.c
 * does), so the program starts without it. A build without its headers has no decoder (below). After #853's proposal. */
#include <dlfcn.h>
#include <stdio.h>
#include <stdlib.h>
#include <libavcodec/avcodec.h>

#define STR_HELPER(x) #x
#define STR(x) STR_HELPER(x)

static struct {
    int state;   /* 0 not yet, 1 ready, -1 none */
    AVCodecContext *ctx;
    AVPacket *pkt;
    AVFrame *frm;
    uint8_t *uv;      /* the chroma plane, interleaved */
    size_t uv_cap;
    H264Picture got;  /* where the picture being decoded goes */
    void *user;
    uint64_t tag;
    int (*send_packet)(AVCodecContext *, const AVPacket *);
    int (*receive_frame)(AVCodecContext *, AVFrame *);
    void (*flush_buffers)(AVCodecContext *);
} ff;

/* Part of the picture being decoded is done (libavcodec's draw_horiz_band, in decoding order). With its last
 * rows the picture is whole and goes to `got`: at once, B pictures too, as the engine and Media Foundation do.
 * libavcodec's own output would hold pictures back for display order, or drop B pictures with the SPS above.
 * (Its H.264 decoder calls this but does not list AV_CODEC_CAP_DRAW_HORIZ_BAND: checked with FFmpeg 4.4, 6.1, 7.1 and 9.1.) */
static void ff_band(AVCodecContext *ctx, const AVFrame *frm, int offset[AV_NUM_DATA_POINTERS], int y, int type, int height) {
    (void)offset; (void)type;
    uint32_t w = (uint32_t)ctx->width, h = (uint32_t)ctx->height, cw = (w + 1) / 2, ch = (h + 1) / 2;
    if (y + height < ctx->height || ctx->pix_fmt != AV_PIX_FMT_YUV420P || frm->linesize[0] < (int)(2 * cw)) return;
    uint32_t pitch = (uint32_t)frm->linesize[0];
    if ((size_t)pitch * ch > ff.uv_cap) {
        uint8_t *p = realloc(ff.uv, (size_t)pitch * ch);
        if (!p) return;
        ff.uv = p;
        ff.uv_cap = (size_t)pitch * ch;
    }
    for (uint32_t r = 0; r < ch; r++) {
        const uint8_t *u = frm->data[1] + (ptrdiff_t)r * frm->linesize[1], *v = frm->data[2] + (ptrdiff_t)r * frm->linesize[2];
        uint8_t *to = ff.uv + (size_t)r * pitch;
        for (uint32_t x = 0; x < cw; x++) { to[2 * x] = u[x]; to[2 * x + 1] = v[x]; }
    }
    ff.got(ff.user, ff.tag, w, h, frm->data[0], ff.uv, pitch);
}

static int ff_start(void) {
    if (ff.state) return ff.state > 0;
    ff.state = -1;
    void *lib = dlopen("libavcodec.so." STR(LIBAVCODEC_VERSION_MAJOR), RTLD_LAZY | RTLD_LOCAL);   /* (the headers' version: the structs are its) */
    const AVCodec *(*find_decoder)(const char *) = lib ? dlsym(lib, "avcodec_find_decoder_by_name") : NULL;
    AVCodecContext *(*alloc_ctx)(const AVCodec *) = lib ? dlsym(lib, "avcodec_alloc_context3") : NULL;
    int (*open2)(AVCodecContext *, const AVCodec *, AVDictionary **) = lib ? dlsym(lib, "avcodec_open2") : NULL;
    AVPacket *(*pkt_alloc)(void) = lib ? dlsym(lib, "av_packet_alloc") : NULL;
    AVFrame *(*frm_alloc)(void) = lib ? dlsym(lib, "av_frame_alloc") : NULL;   /* (libavutil's, found through libavcodec) */
    ff.send_packet = lib ? dlsym(lib, "avcodec_send_packet") : NULL;
    ff.receive_frame = lib ? dlsym(lib, "avcodec_receive_frame") : NULL;
    ff.flush_buffers = lib ? dlsym(lib, "avcodec_flush_buffers") : NULL;
    if (!find_decoder || !alloc_ctx || !open2 || !pkt_alloc || !frm_alloc || !ff.send_packet || !ff.receive_frame || !ff.flush_buffers) {
        fprintf(stderr, "[nvdec] H.264: libavcodec.so." STR(LIBAVCODEC_VERSION_MAJOR) " (FFmpeg) is not there: H.264 movies stay black\n");
        return 0;
    }
    const AVCodec *codec = find_decoder("h264");   /* (FFmpeg's own: another one, libopenh264 say, would not call ff_band) */
    if (!codec || !(ff.ctx = alloc_ctx(codec)) || !(ff.pkt = pkt_alloc()) || !(ff.frm = frm_alloc())) {
        fprintf(stderr, "[nvdec] H.264: this libavcodec comes without FFmpeg's own H.264 decoder: H.264 movies stay black\n");
        return 0;
    }
    ff.ctx->thread_count = 1;   /* (more would hold pictures back) */
    ff.ctx->slice_flags = SLICE_FLAG_CODED_ORDER;
    ff.ctx->draw_horiz_band = ff_band;
    if (open2(ff.ctx, codec, NULL) < 0) {
        fprintf(stderr, "[nvdec] H.264: libavcodec's H.264 decoder would not start: H.264 movies stay black\n");
        return 0;
    }
    fprintf(stderr, "[nvdec] H.264: decoded by libavcodec %d (FFmpeg), each picture at once\n", LIBAVCODEC_VERSION_MAJOR);
    ff.state = 1;
    return 1;
}

int h264_decode(const uint8_t *data, uint32_t size, uint64_t tag, H264Picture got, void *user) {
    if (!ff_start()) return -1;
    ff.got = got;
    ff.user = user;
    ff.tag = tag;
    ff.pkt->data = (uint8_t *)data;   /* (no buffer of its own: libavcodec copies it, with the padding it wants) */
    ff.pkt->size = (int)size;
    int r = ff.send_packet(ff.ctx, ff.pkt);
    while (ff.receive_frame(ff.ctx, ff.frm) == 0) {}   /* (ff_band had them) */
    return r == 0;
}

/* (ff_band leaves nothing held back) */
void h264_drain(H264Picture got, void *user) {
    (void)got; (void)user;
    if (ff.state > 0) ff.flush_buffers(ff.ctx);
}
void h264_open_ahead(const char *folder) { (void)folder; }   /* (opened when a movie needs it: nothing slow to do ahead) */
void h264_ahead_closed(void) {}
#else
#include <stdio.h>
int h264_decode(const uint8_t *data, uint32_t size, uint64_t tag, H264Picture got, void *user) {
    (void)data; (void)size; (void)tag; (void)got; (void)user;
    fprintf(stderr, "[nvdec] H.264: no decoder in this build (Windows, and Linux built with FFmpeg's headers): H.264 movies stay black\n");
    return -1;
}
void h264_drain(H264Picture got, void *user) { (void)got; (void)user; }
void h264_open_ahead(const char *folder) { (void)folder; }
void h264_ahead_closed(void) {}
#endif
