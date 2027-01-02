/* Player performance benchmark (SSBU_BENCH_OUT=<file.json>) and public-online benchmark gate
 * (config/benchmark_pass.json) for OpenSmash Ultimate. Included at the end of gpu_display.c.
 *
 * Driven by the launcher with SSBU_BENCH="mario,fox" + SSBU_BENCH_SECONDS=60 + SSBU_BENCH_OUT=<path>:
 *   - hle_bench.c walks the menus, starts Mario vs Fox, plays moveset inputs, and calls pb_match_start()
 *     on the first fighter frame;
 *   - display_before_present() calls pb_present() to record present timestamps (after a 3s settle window);
 *   - hle_bench.c's watchdog calls pb_check_fail_fast() every 250ms: if >=15s of active measurement shows
 *     <55 FPS avg or >=8% late frames, writes JSON with fail_fast=true and exits cleanly so the launcher
 *     immediately steps down to the next fallback setting;
 *   - at normal completion (or error), hle_bench.c calls pb_finish() to write the JSON atomically.
 *
 * Runtime gate (net_relay.c): before connecting to official public matchmaking without a private room code,
 * pb_bench_gate_ok() verifies config/benchmark_pass.json covers the active render_scale and renderer. */

#define PB_MAXF 16384
#define PB_SETTLE_NS 3000000000ULL       /* 3s warm-up settle inside the fight before recording */
#define PB_FAIL_FAST_S 15.0              /* abort early after 15s of active measurement when clearly struggling */

static int g_pb_on = -1;
static char g_pb_out[600];
static volatile int g_pb_rec;            /* 0 idle, 1 settling, 2 recording, 3 finished */
static volatile unsigned long long g_pb_match_ns;
static volatile unsigned long long g_pb_rec_t0_ns;
static unsigned long long *g_pb_t;
static volatile int g_pb_n;
static int g_pb_fail_fast;

static inline int pb_load_i32(volatile int *p) {
#ifdef _WIN32
    return (int)InterlockedCompareExchange((volatile LONG *)p, 0, 0);
#else
    return __atomic_load_n(p, __ATOMIC_ACQUIRE);
#endif
}
static inline void pb_store_i32(volatile int *p, int v) {
#ifdef _WIN32
    InterlockedExchange((volatile LONG *)p, (LONG)v);
#else
    __atomic_store_n(p, v, __ATOMIC_RELEASE);
#endif
}
static inline int pb_cas_i32(volatile int *p, int expected, int desired) {
#ifdef _WIN32
    return InterlockedCompareExchange((volatile LONG *)p, (LONG)desired, (LONG)expected) == (LONG)expected;
#else
    return __atomic_compare_exchange_n(p, &expected, desired, 0, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE);
#endif
}
static inline unsigned long long pb_load_u64(volatile unsigned long long *p) {
#ifdef _WIN32
    return (unsigned long long)InterlockedCompareExchange64((volatile LONG64 *)p, 0, 0);
#else
    return __atomic_load_n(p, __ATOMIC_ACQUIRE);
#endif
}
static inline void pb_store_u64(volatile unsigned long long *p, unsigned long long v) {
#ifdef _WIN32
    InterlockedExchange64((volatile LONG64 *)p, (LONG64)v);
#else
    __atomic_store_n(p, v, __ATOMIC_RELEASE);
#endif
}

int pb_on(void) {
    if (g_pb_on < 0) {
        const char *e = getenv("SSBU_BENCH_OUT");
        g_pb_on = e && *e;
        if (g_pb_on) {
            snprintf(g_pb_out, sizeof g_pb_out, "%s", e);
            fprintf(stderr, "[pbench] player benchmark on: results to %s\n", g_pb_out);
            fflush(stderr);
        }
    }
    return g_pb_on;
}

void pb_match_start(void) {
    if (!pb_on() || pb_load_i32(&g_pb_rec) != 0) return;
    if (!g_pb_t) g_pb_t = calloc(PB_MAXF, sizeof *g_pb_t);
    pb_store_i32(&g_pb_n, 0);
    g_pb_fail_fast = 0;
    pb_store_u64(&g_pb_match_ns, rt_now_ns());
    pb_store_i32(&g_pb_rec, 1);
    fprintf(stderr, "[pbench] fight started: settling for 3s before measuring\n");
    fflush(stderr);
}

static void pb_present(void) {
    if (g_pb_on <= 0) { if (g_pb_on == 0 || !pb_on()) return; }
    int st = pb_load_i32(&g_pb_rec);
    if (st != 1 && st != 2) return;
    unsigned long long now = rt_now_ns();
    if (st == 1) {
        unsigned long long t0 = pb_load_u64(&g_pb_match_ns);
        if (now <= t0 || now - t0 < PB_SETTLE_NS) return;
        pb_store_u64(&g_pb_rec_t0_ns, now);
        pb_store_i32(&g_pb_rec, 2);
        fprintf(stderr, "[pbench] measuring match frame times\n");
        fflush(stderr);
    }
    if (!g_pb_t) return;
    int i = pb_load_i32(&g_pb_n);
    if (i < PB_MAXF) {
        g_pb_t[i] = now;
        pb_store_i32(&g_pb_n, i + 1);
    }
}

static int pb_cmpd(const void *a, const void *b) {
    double x = *(const double *)a, y = *(const double *)b;
    return x < y ? -1 : x > y;
}

static void pb_compute_stats(int n, double *out_sec, double *out_fps, double *out_low1,
                             double *out_avg, double *out_p50, double *out_p95, double *out_p99,
                             double *out_max, double *out_late_pct, long long *out_stutters) {
    int m = n > 1 ? n - 1 : 0;
    double sum = 0;
    long long late = 0, stut = 0;
    double *d = m && g_pb_t ? malloc((size_t)m * sizeof *d) : NULL;
    for (int i = 0; d && i < m; i++) {
        d[i] = (double)(g_pb_t[i + 1] - g_pb_t[i]) / 1e6;
        sum += d[i];
        if (d[i] > 1000.0 / 60.0 * 1.25) late++;
        if (d[i] > 50.0) stut++;
    }
    double avg = m ? sum / m : 0, p50 = 0, p95 = 0, p99 = 0, mx = 0, low1 = 0;
    if (d && m) {
        qsort(d, (size_t)m, sizeof *d, pb_cmpd);
        p50 = d[m / 2];
        p95 = d[(m * 95) / 100 < m ? (m * 95) / 100 : m - 1];
        p99 = d[(m * 99) / 100 < m ? (m * 99) / 100 : m - 1];
        mx = d[m - 1];
        int k = m / 100; if (k < 1) k = 1;
        double s = 0; for (int i = m - k; i < m; i++) s += d[i];
        low1 = s > 0 ? 1000.0 * k / s : 0;
    }
    free(d);
    if (out_sec) *out_sec = sum / 1000.0;
    if (out_fps) *out_fps = sum > 0 ? 1000.0 * m / sum : 0;
    if (out_low1) *out_low1 = low1;
    if (out_avg) *out_avg = avg;
    if (out_p50) *out_p50 = p50;
    if (out_p95) *out_p95 = p95;
    if (out_p99) *out_p99 = p99;
    if (out_max) *out_max = mx;
    if (out_late_pct) *out_late_pct = m ? 100.0 * (double)late / (double)m : 0;
    if (out_stutters) *out_stutters = stut;
}

int pb_check_fail_fast(void) {
    if (!pb_on() || pb_load_i32(&g_pb_rec) != 2 || !g_pb_t) return 0;
    const char *ff = getenv("SSBU_BENCH_FAIL_FAST");
    if (ff && ff[0] == '0') return 0;
    unsigned long long now = rt_now_ns();
    unsigned long long t0 = pb_load_u64(&g_pb_rec_t0_ns);
    if (now <= t0) return 0;
    double elapsed = (double)(now - t0) / 1e9;
    if (elapsed < PB_FAIL_FAST_S) return 0;
    int n = pb_load_i32(&g_pb_n);
    if (n < 61) return 0;
    double fps = 0, late_pct = 0;
    pb_compute_stats(n, NULL, &fps, NULL, NULL, NULL, NULL, NULL, NULL, &late_pct, NULL);
    if (fps < 55.0 || late_pct >= 8.0) {
        g_pb_fail_fast = 1;
        fprintf(stderr, "[pbench] fail-fast triggered after %.1fs: %.2f fps avg, %.2f%% late\n", elapsed, fps, late_pct);
        fflush(stderr);
        return 1;
    }
    return 0;
}

void pb_finish(int ok, const char *err) {
    if (!pb_on()) return;
    int prev = pb_load_i32(&g_pb_rec);
    if (prev == 3) return;
    if (!pb_cas_i32(&g_pb_rec, prev, 3)) return;
    int n = pb_load_i32(&g_pb_n), m = n > 1 ? n - 1 : 0;
    double sec = 0, fps = 0, low1 = 0, avg = 0, p50 = 0, p95 = 0, p99 = 0, mx = 0, late = 0;
    long long stut = 0;
    pb_compute_stats(n, &sec, &fps, &low1, &avg, &p50, &p95, &p99, &mx, &late, &stut);
    float rs = display_render_scale();
    const char *ren = renderer_name(display_renderer());
    char o[2048];
    int at = 0;
    at += snprintf(o + at, sizeof o - at,
                   "{\"format\": 1, \"ok\": %s, \"fail_fast\": %s, \"renderer\": \"%s\", \"render_scale\": %.3f, \"render_scale_auto\": %s",
                   ok ? "true" : "false", g_pb_fail_fast ? "true" : "false", ren ? ren : "auto",
                   rs > 0 ? rs : 1.0f, rs <= 0 ? "true" : "false");
    if (err && *err) {
        at += snprintf(o + at, sizeof o - at, ", \"error\": \"");
        for (const char *p = err; *p && at < (int)sizeof o - 64; p++) {
            if (*p == '"' || *p == '\\') o[at++] = '\\';
            o[at++] = (*p >= 0x20 && *p <= 0x7e) ? *p : ' ';
        }
        at += snprintf(o + at, sizeof o - at, "\"");
    }
    if (m > 0) {
        at += snprintf(o + at, sizeof o - at,
                       ", \"match\": {\"frames\": %d, \"seconds\": %.3f, \"fps_avg\": %.2f, \"fps_low1\": %.2f, "
                       "\"ft_avg\": %.3f, \"ft_p50\": %.3f, \"ft_p95\": %.3f, \"ft_p99\": %.3f, \"ft_max\": %.3f, "
                       "\"late_pct\": %.2f, \"stutters\": %lld}",
                       m, sec, fps, low1, avg, p50, p95, p99, mx, late, stut);
    }
    at += snprintf(o + at, sizeof o - at, "}\n");
    char tmp[620];
    snprintf(tmp, sizeof tmp, "%s.tmp", g_pb_out);
    FILE *f = fopen(tmp, "wb");
    if (f) {
        fwrite(o, 1, (size_t)at, f);
        fclose(f);
#ifdef _WIN32
        MoveFileExA(tmp, g_pb_out, MOVEFILE_REPLACE_EXISTING);
#else
        rename(tmp, g_pb_out);
#endif
    }
    fprintf(stderr, "[pbench] results %s (%d bytes): %s", f ? "written" : "NOT written", at, o);
    fflush(stderr);
}

/* net_relay.c: verify config/benchmark_pass.json covers the active display.ini settings before public matchmaking */
static int pb_json_num(const char *s, const char *key, double *out) {
    const char *p = strstr(s, key);
    if (!p) return 0;
    p += strlen(key);
    while (*p == ' ' || *p == '\t' || *p == ':') p++;
    char *end = NULL;
    double v = strtod(p, &end);
    if (end == p) return 0;
    *out = v;
    return 1;
}

static int pb_json_str(const char *s, const char *key, char *out, size_t cap) {
    const char *p = strstr(s, key);
    if (!p) return 0;
    p += strlen(key);
    while (*p == ' ' || *p == '\t' || *p == ':') p++;
    if (*p != '"') return 0;
    p++;
    size_t i = 0;
    while (*p && *p != '"' && i + 1 < cap) out[i++] = *p++;
    out[i] = 0;
    return 1;
}

int pb_bench_gate_ok(char *why, size_t cap) {
    const char *ge = getenv("SSBU_BENCH_GATE");
    if (ge && ge[0] == '0') return 1;
    if (pb_on() || getenv("SSBU_BENCH") || getenv("SSBU_SEQ") || getenv("SSBU_DEBUG_MATCH")) return 1;
    const char *disp = display_ini_path();
    if (!disp || !*disp) return 1;
    char path[600];
    snprintf(path, sizeof path, "%s", disp);
    char *slash = strrchr(path, '\\');
    char *fslash = strrchr(path, '/');
    if (fslash && (!slash || fslash > slash)) slash = fslash;
    if (!slash) return 1;
    snprintf(slash + 1, sizeof path - (size_t)(slash + 1 - path), "benchmark_pass.json");
    FILE *f = fopen(path, "rb");
    if (!f) { snprintf(why, cap, "no 60 FPS benchmark pass found"); return 0; }
    char buf[4096];
    size_t n = fread(buf, 1, sizeof buf - 1, f);
    fclose(f);
    buf[n] = 0;
    if (!strstr(buf, "\"eligible\":true") && !strstr(buf, "\"eligible\": true")) {
        snprintf(why, cap, "stored benchmark did not pass");
        return 0;
    }
    double pass_scale = 1.0;
    int pass_auto = strstr(buf, "\"render_scale_auto\":true") || strstr(buf, "\"render_scale_auto\": true");
    if (!pb_json_num(buf, "\"render_scale\"", &pass_scale)) {
        snprintf(why, cap, "benchmark pass missing render_scale");
        return 0;
    }
    if (pass_scale < 0.25) pass_scale = 0.25;
    float cur_rs = display_render_scale();
    if (cur_rs <= 0) {
        if (!pass_auto) {
            snprintf(why, cap, "render_scale auto can exceed benchmark pass %.2fx", pass_scale);
            return 0;
        }
    } else if ((double)cur_rs > pass_scale + 0.001) {
        snprintf(why, cap, "render_scale %.2fx exceeds benchmark pass %.2fx", (double)cur_rs, pass_scale);
        return 0;
    }
    char pass_ren[32] = "";
    if (pb_json_str(buf, "\"renderer\"", pass_ren, sizeof pass_ren) && pass_ren[0] && _stricmp(pass_ren, "auto")) {
        const char *cur_ren = renderer_name(display_renderer());
        if (!cur_ren || !*cur_ren || _stricmp(cur_ren, pass_ren)) {
            snprintf(why, cap, "renderer %s differs from benchmark pass (%s)", cur_ren && *cur_ren ? cur_ren : "auto", pass_ren);
            return 0;
        }
    }
    return 1;
}
