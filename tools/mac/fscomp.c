/* fscomp: stores files compressed by macOS (tools/compact.py; what compact.exe does on Windows).
 *
 *   fscomp lzfse|lzvn [--flush] <file>...
 *
 * APFS and HFS+ read a file whose content lies compressed in its resource fork (decmpfs, as the system's own files are
 * stored) like any other: same content, size, dates and mode for every program, the kernel decompresses what is read, and
 * a program that writes to it gets a plain file again. (ditto --hfsCompression made plain copies of files that are not the
 * system's on macOS 27.) Each file is written compressed beside itself, read back and compared, and only then put in its
 * own place; one that cannot be, or that would save less than an eighth, stays as it was. Exit code 1: some could not be.
 *
 * --flush: the new file is on the disk itself before it takes the old one's place (F_FULLFSYNC): for files that no build makes
 * again when a power cut leaves half of one.
 *
 * The format: 64 KB blocks, each compressed by itself, after a table of their offsets (one more than there are blocks);
 * a block that does not shrink is stored whole after a byte that says so. */
#include <compression.h>
#include <errno.h>
#include <fcntl.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <sys/time.h>
#include <sys/xattr.h>
#include <unistd.h>
#define BLK 65536
#define LZVN ((compression_algorithm)0x900)   /* (libcompression has it, its header does not name it) */
#define MIN_SIZE 8192
#define MAX_SIZE 0xF0000000ll   /* (the offsets are 32-bit) */
static int fail(const char *p, const char *w) { fprintf(stderr, "%s: %s: %s\n", p, w, strerror(errno)); return -1; }
static int flush;
static int one(const char *path, int type, compression_algorithm alg, uint8_t raw_mark) {
    int fd = open(path, O_RDONLY); struct stat st;
    if (fd < 0 || fstat(fd, &st)) return fail(path, "open");
    /* (one with other names beside this one would be stored twice) */
    if (!S_ISREG(st.st_mode) || st.st_flags & UF_COMPRESSED || st.st_nlink > 1 || st.st_size < MIN_SIZE || st.st_size > MAX_SIZE) { close(fd); return 0; }
    uint64_t n = st.st_size, nb = (n + BLK - 1) / BLK;
    uint8_t *in = mmap(0, n, PROT_READ, MAP_PRIVATE, fd, 0);
    if (in == MAP_FAILED) { close(fd); return fail(path, "mmap"); }
    uint8_t *out = malloc((nb + 1) * 4 + nb * (BLK + 1)), *scr = malloc(compression_encode_scratch_buffer_size(alg));
    if (!out || !scr) { fprintf(stderr, "%s: out of memory\n", path); exit(1); }
    uint32_t *tab = (uint32_t *)out, at = (uint32_t)(nb + 1) * 4;
    for (uint64_t b = 0; b < nb; b++) {
        size_t k = b + 1 < nb ? BLK : n - b * BLK;
        tab[b] = at;
        size_t c = compression_encode_buffer(out + at, k, in + b * BLK, k, scr, alg);
        if (!c || c >= k) { out[at] = raw_mark; memcpy(out + at + 1, in + b * BLK, k); c = k + 1; }
        at += (uint32_t)c;
    }
    tab[nb] = at;
    int r = -1; char tmp[4096]; snprintf(tmp, sizeof tmp, "%s.fsc~", path);
    if (at < n - n / 8) {
        int o = open(tmp, O_RDWR | O_CREAT | O_TRUNC, st.st_mode & 0777);
        struct { uint32_t magic, type; uint64_t size; } h = {0x636d7066, (uint32_t)type, n};
        if (o < 0) r = fail(tmp, "create");
        else if (fsetxattr(o, "com.apple.ResourceFork", out, at, 0, 0)) r = fail(tmp, "resource fork");
        else if (fsetxattr(o, "com.apple.decmpfs", &h, sizeof h, 0, XATTR_SHOWCOMPRESSION)) r = fail(tmp, "decmpfs");
        else if (fchflags(o, UF_COMPRESSED)) r = fail(tmp, "flags");
        else if (flush && fcntl(o, F_FULLFSYNC) == -1) r = fail(tmp, "flush");
        else {
            close(o); o = open(tmp, O_RDONLY); struct stat s2;
            uint8_t *back = fstat(o, &s2) || (uint64_t)s2.st_size != n ? MAP_FAILED : mmap(0, n, PROT_READ, MAP_PRIVATE, o, 0);
            if (back == MAP_FAILED || memcmp(back, in, n)) { fprintf(stderr, "%s: reads back wrong\n", path); r = -1; }
            else {
                struct timespec t[2] = {st.st_atimespec, st.st_mtimespec};
                fchmod(o, st.st_mode & 07777);
                futimens(o, t);
                /* (written again meanwhile: what is there now stays) */
                r = stat(path, &s2) || s2.st_ino != st.st_ino || s2.st_size != st.st_size || memcmp(&s2.st_mtimespec, &st.st_mtimespec, sizeof t[0]) ? -1 : rename(tmp, path) ? fail(path, "rename") : 0;
            }
            if (back != MAP_FAILED) munmap(back, n);
        }
        if (o >= 0) close(o);
        if (r) unlink(tmp);
    } else r = 0;
    free(out); free(scr); munmap(in, n); close(fd);
    return r;
}
#ifndef FSCOMP_PART   /* (runtime/macos/gpu_metal_ready.h takes the above) */
int main(int c, char **v) {
    if (c < 2 || (strcmp(v[1], "lzfse") && strcmp(v[1], "lzvn"))) { fprintf(stderr, "usage: fscomp lzfse|lzvn [--flush] <file>...\n"); return 2; }
    int lz = !strcmp(v[1], "lzfse"), bad = 0;
    flush = c > 2 && !strcmp(v[2], "--flush");
    for (int i = 2 + flush; i < c; i++) bad |= one(v[i], lz ? 12 : 8, lz ? COMPRESSION_LZFSE : LZVN, lz ? 0xFF : 0x06) != 0;
    return bad;
}
#endif
