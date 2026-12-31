/* The few x86-64 vector operations rollback netplay's savestates use (hle_rb_state.c's page hashes
 * and copies), in Arm's: the same results bit for bit. emmintrin.h, smmintrin.h, wmmintrin.h and
 * xmmintrin.h all come here on macOS. */
#pragma once
#include <arm_neon.h>

typedef uint8x16_t __m128i;
#define RT_U64(v) vreinterpretq_u64_u8(v)
#define RT_U32(v) vreinterpretq_u32_u8(v)
#define RT_OF64(v) vreinterpretq_u8_u64(v)
#define RT_OF32(v) vreinterpretq_u8_u32(v)

static inline __m128i _mm_set_epi32(int d, int c, int b, int a) { const uint32_t v[4] = {(uint32_t)a, (uint32_t)b, (uint32_t)c, (uint32_t)d}; return RT_OF32(vld1q_u32(v)); }
static inline __m128i _mm_set_epi64x(long long b, long long a) { return RT_OF64(vcombine_u64(vcreate_u64((uint64_t)a), vcreate_u64((uint64_t)b))); }
static inline __m128i _mm_set1_epi32(int a) { return RT_OF32(vdupq_n_u32((uint32_t)a)); }
static inline __m128i _mm_setzero_si128(void) { return vdupq_n_u8(0); }
static inline __m128i _mm_loadu_si128(const __m128i *p) { return vld1q_u8((const uint8_t *)p); }
static inline void _mm_storeu_si128(__m128i *p, __m128i v) { vst1q_u8((uint8_t *)p, v); }
static inline __m128i _mm_xor_si128(__m128i a, __m128i b) { return veorq_u8(a, b); }
static inline __m128i _mm_or_si128(__m128i a, __m128i b) { return vorrq_u8(a, b); }
static inline __m128i _mm_and_si128(__m128i a, __m128i b) { return vandq_u8(a, b); }
static inline __m128i _mm_cmpeq_epi8(__m128i a, __m128i b) { return vceqq_u8(a, b); }
static inline int _mm_movemask_epi8(__m128i a) {
    static const uint8_t shift[16] = {1, 2, 4, 8, 16, 32, 64, 128, 1, 2, 4, 8, 16, 32, 64, 128};
    uint8x16_t b = vandq_u8(vcltq_s8(vreinterpretq_s8_u8(a), vdupq_n_s8(0)), vld1q_u8(shift));
    return (int)vaddv_u8(vget_low_u8(b)) | ((int)vaddv_u8(vget_high_u8(b)) << 8);
}
static inline __m128i _mm_add_epi64(__m128i a, __m128i b) { return RT_OF64(vaddq_u64(RT_U64(a), RT_U64(b))); }
static inline __m128i _mm_add_epi32(__m128i a, __m128i b) { return RT_OF32(vaddq_u32(RT_U32(a), RT_U32(b))); }
/* (each 64-bit lane's low 32 bits multiplied, to 64) */
static inline __m128i _mm_mul_epu32(__m128i a, __m128i b) { return RT_OF64(vmull_u32(vmovn_u64(RT_U64(a)), vmovn_u64(RT_U64(b)))); }
#define _mm_srli_epi64(a, n) RT_OF64(vshrq_n_u64(RT_U64(a), (n)))
#define _mm_slli_epi64(a, n) RT_OF64(vshlq_n_u64(RT_U64(a), (n)))
#define _mm_shuffle_epi32(a, imm) RT_OF32(__builtin_shufflevector(RT_U32(a), RT_U32(a), (imm) & 3, (imm) >> 2 & 3, ((imm) >> 4 & 3) + 4, ((imm) >> 6 & 3) + 4))
static inline long long _mm_cvtsi128_si64(__m128i a) { return (long long)vgetq_lane_u64(RT_U64(a), 0); }
#define _mm_extract_epi64(a, i) ((long long)vgetq_lane_u64(RT_U64(a), (i)))
/* One round: Arm's adds the key before the substitution, x86-64's after the mix. */
static inline __m128i _mm_aesenc_si128(__m128i a, __m128i k) { return veorq_u8(vaesmcq_u8(vaeseq_u8(a, vdupq_n_u8(0))), k); }
/* (a store that leaves the caches alone: Arm has no such vector store worth using - a plain one) */
static inline void _mm_stream_si128(__m128i *p, __m128i v) { vst1q_u8((uint8_t *)p, v); }
static inline void _mm_sfence(void) { __asm__ __volatile__("dmb ishst"); }
static inline unsigned _mm_getcsr(void) { uint64_t v; __asm__("mrs %0, fpcr" : "=r"(v)); return (unsigned)v; }   /* (the control register for floating point) */
