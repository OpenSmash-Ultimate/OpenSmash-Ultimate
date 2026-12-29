"""tools/hlsl_spirv.h, the small compiler of gpu_shader.c's HLSL in ssbu_glslang.dll, against glslang: the same module but
for the numbers of its ids. On two programs written here (every construct gpu_shader.c writes), and with a game folder on a
sample of Prepare Shaders' pack. Windows with deps/glslang only."""
import collections
import ctypes
import itertools
import os
import struct
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
if os.name == 'nt':
    import cc  # noqa: E402
    import glslang_lib  # noqa: E402
    HAVE = glslang_lib.have() and os.path.exists(cc.CLANG)
else:
    HAVE = False
PACK = ROOT / 'dump' / 'aot' / 'programs.pack'
GLSLANG, OWN = 1, 2   # glslang_shim.c's BY_*

CASTS = '\n'.join(f'{t}{n} {f}({s}{n} x) {{ return {e.format(n=n)}; }}' for n in ('', '2', '3', '4') for t, f, s, e in (
    ('int', 'asi_', 'int', 'x'), ('int', 'asi_', 'uint', 'int{n}(x)'), ('int', 'asi_', 'float', 'int{n}(asuint (x))'),
    ('uint', 'asu_', 'uint', 'x'), ('uint', 'asu_', 'int', 'uint{n}(x)'), ('uint', 'asu_', 'float', 'asuint (x)')))
PARAMS = '''
// a comment
cbuffer Params : register(b0) { struct { uint4 attr[32]; float4 fix; float4 frag; uint4 base; uint4 swz[16]; uint4 sb[32]; } params; };
Buffer<uint> cb1 : register(t1);
Buffer<uint> cb9 : register(t9);
struct VSOut {
  float4 pos : SV_Position;
  [[vk::location(1)]] float clipw : CLIPW;
  [[vk::location(2)]] float4 a0 : ATTR0;
  [[vk::location(3)]] float4 a1 : ATTR1;%s
};
'''
VERTEX = CASTS + PARAMS % '\n  [[vk::builtin("PointSize")]] float psize_ : PSIZE;' + '''
int f2i_(float x) { return isnan(x) ? 0 : x >= 2147483648.0f ? 2147483647 : x <= -2147483648.0f ? (-2147483647 - 1) : (int)x; }
uint pick(uint lo, uint hi) {
  { uint4 s = params.sb[0]; uint d = lo - s.x; if (hi - s.y - (lo < s.x ? 1u : 0u) == 0u && d < s.z) return cb9[d >> 2u]; }
  return 0u;
}
uint4 fetch0(uint vid, uint iid) {
  uint4 a = params.attr[1], o = uint4(0u, 0u, 0u, 0x3F800000u);
  bool low = a.x < 32u;
  bool4 has = bool4(true, (((low ? 0x40Au : 0x90000u) >> a.y) & 1u) != 0u, low, !low);
  if ((a.x & 0x40u) == 0u && a.w != 0u) {
    uint index = a.z != 0u ? params.base.y + iid / max(a.z, 1u) : vid, sh = (index & 3u) * 8u;
    uint4 v = (a >> sh) | ((uint4(a.yzw, index) << 1u) << (31u - sh));
    v = (v >> (uint4(0u, 5u, 10u, 31u) & 31u)) & 0xFFFFu;
    float4 one = float4(1.0f, 1.0f, 1.0f, 1.0f), scale = low ? float4(255.0f, 255.0f, 255.0f, 3.0f) : one;
    float4 f = (low ? float4(asi_(v)) : float4(v)) / (low ? scale * 0.5f - 0.5f : one);
    if (low) f = max(f, -one);
    uint4 r = low ? asu_(f) : a.y == 7u && a.x < 9u ? asu_(f16tof32(v)) : v;
    o = has ? r : uint4(0u, 0u, 0u, low || a.y == 7u ? 0x3F800000u : 1u);
    o = (a.x >> 31u) != 0u ? o.zyxw : o;
  }
  return low ? o : uint4(0u, 0u, 0u, 0x3F800000u);
}
VSOut finish(VSOut o) {
  o.clipw = o.pos.w;
  o.pos = float4(o.pos.x * params.fix.x, o.pos.y * params.fix.y, o.pos.z * params.fix.z + o.pos.w * params.fix.w, o.pos.w);
  o.psize_ = 1.0f;
  return o;
}
VSOut main(uint vid : SV_VertexID, uint iid : SV_InstanceID) {
  VSOut o = (VSOut)0; o.pos.w = 1.0f;
  uint4 va0 = fetch0(vid, iid);
  uint r0 = 0u;
  uint r1 = 0u;
  bool p0 = false;
  uint cc_c = 0u; bool cc_z = false, cc_s = false;
  uint pc_ = 0x58u;
  bool exit_ = false;
  [loop] for (uint guard_ = 0u; guard_ < 1000000u; guard_++) {
    uint npc_ = pc_;
    switch (pc_) {
    case 0x58u: {
      r0 = va0.w; r1 = vid;
      { bool cmp_ = (asfloat(r0) > asfloat(cb1[8u]));
        p0 = (cmp_ || p0); }
      r1 = asu_(f2i_(trunc(asfloat(r0))));
      r1 = asu_((float)(asi_(r1)));
      { uint a_ = r0, b_ = r1, s_ = a_ + b_, t_ = s_ + 1u;
        cc_c = (s_ < a_ || t_ < s_) ? 1u : 0u; cc_z = t_ == 0u; cc_s = (int)t_ < 0; r0 = t_; }
      npc_ = !p0 ? 0xe8u : 0x98u; break;
    }
    case 0x98u: {
      if (!p0) {
        exit_ = true; break;
      }
      r0 = pick(r1 + 4u, r0 + (r1 + 4u < r1 ? 1u : 0u));
      { uint addr_ = r1 + -8; r1 = cb1[addr_ >> 2u]; }
      r1 = asu_(-asi_(asu_(abs(asi_(r1)))));
      r0 = ((asi_(r0) > asi_(5u)) ? 0xFFFFFFFFu : 0u);
      r0 = (((r0 & 0xFFFFu) * (r1 >> 16)) + ((~r1) | (r0 << 16))) ^ r1;
      npc_ = 0xe8u; break;
    }
    case 0xe8u: {
      o.a0.x = asfloat(r0); o.a1.y = asfloat(0x40a00000u);
      if ((0x5u >> 0) & 1) p0 = ((r0 >> 3) & 1) != 0;
      if (cc_z) { r0 += r1; } else { r0 = cc_c; cc_s = !cc_z; }
      p0 = cc_s;
      exit_ = true; break;
    }
    default: {
      exit_ = true; break;
    }
    }
    if (exit_) break;
    pc_ = npc_;
  }
  o.pos.x = asfloat(r0);
  return finish(o);
}
'''
FETCH = VERTEX[VERTEX.index('uint4 fetch0('):VERTEX.index('VSOut finish(')]   # (a second one: two functions of one type)
VERTEX = VERTEX.replace(FETCH, FETCH + FETCH.replace('fetch0', 'fetch1').replace('attr[1]', 'attr[2]')) \
    .replace('uint4 va0 = fetch0(vid, iid);', 'uint4 va0 = fetch0(vid, iid);\n  uint4 va1 = fetch1(vid, iid);').replace('r1 = vid;', 'r1 = va1.x;')
PIXEL = CASTS + PARAMS % '' + '''
float comp_(float4 v, uint s) { return s == 2u ? v.x : s == 3u ? v.y : s == 4u ? v.z : s == 5u ? v.w : s >= 6u ? 1.0f : 0.0f; }
float4 swz(float4 v, uint k) { uint s = params.swz[0 + (k >> 2)][k & 3u];
  return float4(comp_(v, s & 7u), comp_(v, (s >> 3) & 7u), comp_(v, (s >> 6) & 7u), comp_(v, (s >> 9) & 7u)); }
Texture2D<float4> tex0 : register(t64);
SamplerState smp0 : register(s0);
TextureCube<float4> tex1 : register(t65);
SamplerState smp1 : register(s1);
Texture2DArray<float4> tex2 : register(t66);
SamplerState smp2 : register(s2);
uint f2u_(float x) { return !(x > 0.0f) ? 0u : x >= 4294967296.0f ? 0xFFFFFFFFu : (uint)x; }
uint f2h_(float f) {
  uint x = asu_(f), s = (x >> 16) & 0x8000u, a = x & 0x7FFFFFFFu;
  if (a > 0x7F800000u) return s | 0x7E00u;
  uint e = a >> 23, m = a & 0x7FFFFFu, r, rem, mid;
  if (e < 113u) { uint sh = 126u - e; m |= 0x800000u; r = m >> sh; rem = m & ((1u << sh) - 1u); mid = 1u << (sh - 1u); }
  else { r = ((e - 112u) << 10) | (m >> 13); rem = m & 0x1FFFu; mid = 0x1000u; }
  if (rem > mid || (rem == mid && (r & 1u) != 0u)) r++;
  return s | r;
}
#define f32tof16 f2h_
struct PSOut {
  float4 c0 : SV_Target0;
  float4 c1 : SV_Target1;
};
PSOut main(VSOut i, bool front : SV_IsFrontFace) {
  uint r0 = 0u;
  uint r1 = 0u;
  bool p0 = false;
  r0 = asu_((1.0f / i.clipw));
  r1 = asu_(((i.a0.w * (1.0f / i.clipw)) * asfloat(r0)));
  { float4 t1 = swz(tex0.Sample(smp0, float2(asfloat(r0), asfloat(r1))), 0u);
    r0 = asu_(t1.x);
    r1 = f32tof16(t1.z) | (0u << 16);
  }
  { bool lo_ = (asfloat(r0) < f16tof32(0x38003800u)), hi_ = (asfloat(r0) < f16tof32(0x38003800u >> 16));
  p0 = lo_;
  }
  if (p0) {
    discard;
  }
  { float4 t2 = swz(tex1.SampleLevel(smp1, float3(asfloat(r0), asfloat(r1), asfloat(r0)), asfloat(r1)), 1u);
    r1 = asu_(t2.w); }
  { float4 t3 = swz(tex2.SampleLevel(smp2, float3(asfloat(r0), asfloat(r1), (float)(r0 & 0xFFFFu)), 0), 2u);
    r1 = asu_(mad(asfloat(r1), (-t3.w), (-f16tof32(r1 >> 16)))); }
  { float lw_, lh_, ll_; tex0.GetDimensions(0, lw_, lh_, ll_); float2 lc_ = (float2(asfloat(r0), asfloat(r1))) * float2(lw_, lh_);
    float2 lx_ = ddx(lc_), ly_ = ddy(lc_); float lr_ = max(dot(lx_, lx_), dot(ly_, ly_));
    float lu_ = 0.5f * log2(max(lr_, 1e-20f));
    float4 t4 = float4(clamp(lu_, 0.0f, max(ll_ - 1.0f, 0.0f)), lu_, 0, 0);
    r0 = (uint)(t4.y * 256.0f);
  }
  r0 = asu_((false ? min(asfloat(r0), asfloat(r1)) : max(abs(asfloat(r0)), asfloat(0x3f000000u))));
  r0 = asu_(saturate((asfloat(r0) + (-asfloat(cb9[3u])))));
  r1 = asu_(rsqrt(sqrt(exp2(sin(cos(floor(asfloat(r1))))))));
  { bool cmp_ = !(asfloat(r0) >= asfloat(r1)), l_ = (asfloat(r0) != asfloat(0u));
    p0 = (cmp_ && l_); }
  r1 = f2u_(clamp(round(asfloat(r1)), 0.0f, 255.0f));
  r1 = (p0 ? r1 : 0xFFFFFFFFu);
  r1 = (front ? r1 : r0);
  { PSOut o = (PSOut)0;
    o.c0.x = asfloat(r0);
    o.c1 = i.a1;
    o.c1.w = asfloat(r1);
  return o; }
}
'''


def twice(words):
    """The types declared more than once (a module may repeat only arrays and structs); canonical() can't see them."""
    seen, out, i = set(), [], 5
    while i < len(words):
        n, op = words[i] >> 16, words[i] & 0xFFFF
        if 19 <= op <= 33 and op not in (28, 29, 30):
            key = (op, tuple(words[i + 2:i + n]))
            if key in seen:
                out.append(key)
            seen.add(key)
        i += n
    return out


def canonical(words):
    """The module with every id replaced by what it is: a type, constant or global by its own declaration and decorations,
    a function's values by their order. Two modules give the same list when only their ids' numbers, and the order of what
    is outside the functions, differ."""
    ops, i = [], 5
    while i < len(words):
        n = words[i] >> 16
        ops.append((words[i] & 0xFFFF, words[i + 1:i + n]))
        i += n
    deco, glob, fixed, funcs, body = collections.defaultdict(list), {}, [], {}, None
    results = {}
    for op, a in ops:
        if op == 54:
            body = funcs[a[1]] = []
        if body is not None:
            body.append((op, a))
            if op == 56:
                body = None
        elif op in (71, 72):
            deco[a[0]].append((op, *a[1:]))
        elif op == 15:
            entry, k = a[1], 2
            while all(x for x in struct.pack('<I', a[k])):
                k += 1
            interface = a[k + 1:]
        elif op == 16:
            fixed.append((op, *a[1:]))
        elif op in (17, 14):
            fixed.append((op, *a))
        elif op == 11:
            glob[a[0]] = ('import',)
        elif 19 <= op <= 33:   # types: literals but for the ids of other types
            literal = {21: (1, 2), 22: (1,), 23: (2,), 25: range(2, 9), 32: (1,)}.get(op, ())
            glob[a[0]] = hash((op, tuple(sorted(deco[a[0]])), tuple(x if k in literal else glob[x] for k, x in enumerate(a) if k)))
        elif op == 59:
            glob[a[1]] = hash((op, tuple(sorted(deco[a[1]])), glob[a[0]], a[2]))
        elif 41 <= op <= 46 or op == 1:
            glob[a[1]] = hash((op, glob[a[0]], tuple(a[2:]) if op == 43 else tuple(glob[x] for x in a[2:])))
    out = [sorted(fixed), sorted(glob[x] for x in interface)]
    queue, number = [entry], {entry: 'f0'}
    literal = {12: (3,), 61: (), 79: range(4, 99), 81: range(3, 99), 82: range(4, 99), 87: (4,), 88: (4,), 96: (5,), 247: (1,), 246: (2,), 54: (2,), 59: (2,)}
    for f in queue:
        for op, a in funcs[f]:
            row = [op]
            for k, x in enumerate(a):
                if k in literal.get(op, ()) or (op == 251 and k >= 2 and k % 2 == 0):
                    row.append(('literal', x))
                elif x in funcs:
                    if x not in number:
                        number[x] = f'f{len(queue)}'
                        queue.append(x)
                    row.append(number[x])
                elif x in glob:
                    row.append(glob[x])
                else:
                    row.append(results.setdefault(x, len(results)))
            out.append(row)
    return out


@unittest.skipUnless(HAVE, "Windows with deps/glslang (tools/glslang_lib.py) only")
class HlslSpirvTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.folder = tempfile.mkdtemp(prefix='hlslspirv ')
        cls.dll = os.path.join(cls.folder, glslang_lib.DLL_NAME)
        if not glslang_lib.build(cls.dll, log=lambda *_: None):
            raise AssertionError('ssbu_glslang.dll did not build')
        cls.lib = ctypes.CDLL(cls.dll)

    def translate(self, by, stage, text):
        words, count, log = ctypes.POINTER(ctypes.c_uint32)(), ctypes.c_size_t(), ctypes.create_string_buffer(2000)
        ok = self.lib.ssbu_hlsl_to_spirv_by(by, stage, text.encode(), ctypes.byref(words), ctypes.byref(count), log, ctypes.c_size_t(2000))
        if not ok:
            return None, log.value.decode()
        out = words[:count.value]
        self.lib.ssbu_spirv_free(words)
        return out, ''

    def same(self, stage, text):
        glslang, why = self.translate(GLSLANG, stage, text)
        self.assertIsNotNone(glslang, why)
        own, why = self.translate(OWN, stage, text)
        self.assertIsNotNone(own, why)
        self.assertEqual(twice(own), [])
        a, b = canonical(glslang), canonical(own)
        for k, (x, y) in enumerate(zip(a, b)):
            self.assertEqual(x, y, f'row {k}')
        self.assertEqual(len(a), len(b))

    def test_vertex(self):
        self.same(0, VERTEX)

    def test_pixel(self):
        self.same(1, PIXEL)

    def test_pixel_of_another_card(self):   # (f32tof16 itself: only an AMD card's text has f2h_ in its place, SSBU_EXACT_F16)
        text = PIXEL.replace('#define f32tof16 f2h_\n', '')
        self.assertIn('f32tof16(t1.z)', text)
        self.same(1, text)

    def test_a_scaled_picture(self):   # (gpu_shader.c's put_scale: functions of one name; a gather's offset)
        head, body = PIXEL.split('PSOut main(')
        head += '''float tsc_(uint k) { uint q = params.swz[8 + (k >> 2)][k & 3u] >> 16; return q != 0u ? float(q) / 4096.0f : 1.0f; }
int2 toff_(int2 o, uint k) { float s = tsc_(k); return s == 1.0f ? o : int2(round(float2(o) * s)); }
int tc_(int v, float s) { return s == 1.0f ? v : int(floor((float(v) + 0.5f) * s - 0.5f)); }
int2 tld_(int2 v, uint k) { float s = tsc_(k); return int2(tc_(v.x, s), v.y); }
int3 tld_(int3 v, uint k) { float s = tsc_(k); return int3(tc_(v.x, s), tc_(v.y, s), v.z); }
int4 tld_(int4 v, uint k) { float s = tsc_(k); return int4(tc_(v.x, s), tc_(v.y, s), v.z, v.w); }
'''
        body = body.replace('  if (p0) {\n    discard;', '''  r1 = asu_(tex0.GatherGreen(smp0, float2(asfloat(r0), asfloat(r1)), toff_(int2(asi_(r0) >> 26, asi_(r1) >> 3), 0u)).y);
  r0 = asu_(tex0.GatherRed(smp0, float2(asfloat(r0), asfloat(r1)), toff_(int2(1, -2), 3u)).x);
  r1 = asu_(tld_(int3(asi_(r0), asi_(r1), 0), 1u).y) + asu_(tld_(int2(asi_(r1), 0), 2u).x);
  r0 = asu_((params.frag[0] != 0 ? params.frag[1] - i.pos.y : i.pos.y));
  if (p0) {
    discard;''', 1)
        self.assertIn('params.frag[1]', body)
        self.same(1, head + 'PSOut main(' + body)

    def test_a_constant_is_read_once(self):   # (spirv_simplify.h: again only where nothing above it read it, or where the program writes memory)
        body = '''VSOut main(uint vid : SV_VertexID, uint iid : SV_InstanceID) {
  VSOut o = (VSOut)0; o.pos.w = 1.0f;
  uint r0 = cb1[5u], r1 = 0u;
  if (r0 > vid) { r1 = cb1[5u] + cb1[6u]; } else { r1 = cb1[5u] * cb1[6u]; }
  WRITE
  [loop] for (uint k = 0u; k < 9u; k++) { r1 = r1 * 3u + cb1[5u] + cb1[7u]; if (r1 > 70000u) break; }
  o.pos.x = asfloat(r1 + cb1[5u] + cb1[6u] + cb1[7u]);
  return o;
}
'''
        head = CASTS + PARAMS % ''

        def fetches(words):
            n, i = 0, 5
            while i < len(words):
                n, i = n + (words[i] & 0xFFFF == 95), i + (words[i] >> 16)   # OpImageFetch
            return n
        for by in (GLSLANG, OWN):
            words, why = self.translate(by, 0, head + body.replace('WRITE', ''))
            self.assertIsNotNone(words, why)
            self.assertEqual(fetches(words), 1 + 3 + 2)
        words, why = self.translate(GLSLANG, 0, head + 'RWByteAddressBuffer gm0 : register(u0);\n' + body.replace('WRITE', 'gm0.Store(r0, r1);'))
        self.assertIsNotNone(words, why)
        self.assertEqual(fetches(words), 5 + 3 + 2)

    def test_what_it_does_not_know_goes_to_glslang(self):
        for stage, text in ((1, PIXEL.replace('floor(', 'tan(')), (0, VERTEX.replace('uint r1 = 0u;', 'uint r1 = 7u % 4u;')),
                            (1, PIXEL.replace('r0 = asu_(t1.x);', 'r0 = asu_(asi_(t1.x) % 3);')), (0, VERTEX.replace('p0 = cc_s;', 'p0 = cc_s ? p0 : cc_z; while (p0) p0 = false;'))):
            own, why = self.translate(OWN, stage, text)
            self.assertIsNone(own)
            self.assertIn('hlsl_spirv.h: ', why)
            self.assertIsNotNone(self.translate(0, stage, text)[0])

    def test_a_remainder(self):   # (the compute programs' unsigned one; the signed one is glslang's, above)
        self.same(1, PIXEL.replace('r0 = asu_(t1.x);', 'r0 = asu_(t1.x) % 3u;'))

    def test_broken_text(self):   # (cut anywhere: a "no", never a crash)
        for stage, text in ((0, VERTEX), (1, PIXEL)):
            for at in range(0, len(text) - 3, 97):
                self.assertIsNone(self.translate(OWN, stage, text[:at])[0])
                self.translate(OWN, stage, text[:at] + text[at + 5:])

    @unittest.skipUnless(PACK.exists(), 'no dump/aot/programs.pack (tools/shader_aot.py --dry makes it)')
    def test_pack_sample(self):
        exe = os.path.join(self.folder, 'glslangtest.exe')
        r = subprocess.run([cc.CLANG, '/nologo', '/O1', *cc.LINK_FLAGS, *cc.CFLAGS, 'tools/dev/glslangtest.c', 'runtime/gpu_shader.c',
                            '/Fe' + exe, '/Fo' + self.folder + os.sep, '/link', *cc.LINK_OPTIONS, 'd3dcompiler.lib'], cwd=ROOT, capture_output=True, text=True)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        for exact, by in itertools.product('01', ('glslang', 'own')):   # (other cards' text, AMD's)
            os.mkdir(os.path.join(self.folder, by + exact))
            r = subprocess.run([exe, str(PACK), '-every', '1000', '-out', os.path.join(self.folder, by + exact)], capture_output=True, text=True,
                               timeout=1200, env=dict(os.environ, SSBU_HLSL=by, SSBU_EXACT_F16=exact))
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr[-3000:])
        names = [(exact, name) for exact in '01' for name in sorted(os.listdir(os.path.join(self.folder, 'own' + exact)))]
        self.assertTrue(names)
        for exact, name in names:
            a, b = (Path(self.folder, by + exact, name).read_bytes() for by in ('glslang', 'own'))
            self.assertEqual(twice(struct.unpack(f'<{len(b) // 4}I', b)), [], name)
            self.assertTrue(canonical(struct.unpack(f'<{len(a) // 4}I', a)) == canonical(struct.unpack(f'<{len(b) // 4}I', b)), name)


if __name__ == '__main__':
    unittest.main()
