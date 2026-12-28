"""Motion between frames = real, shown ahead (runtime/gpu_motion.c's lead, hle_motion_src.c's motion_game_skel_lead): a skeleton
moved as the game moves one with real - a part of a logic frame a picture, its joints on their curves - is drawn no later than
extrapolate draws it, more evenly, with a rigid part still on its bone and the camera left as the game has it."""
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tests'))
from test_select_screens import WINDOWS  # noqa: E402

CLANG = shutil.which('clang')
SETS_HOST = r"""#pragma once
#include <stdint.h>
#include <stddef.h>
#include <pthread.h>
#include <semaphore.h>
#include <time.h>
#include <unistd.h>
typedef uint8_t u8; typedef uint16_t u16; typedef uint32_t u32; typedef uint64_t u64; typedef int16_t i16; typedef int32_t i32; typedef int64_t i64; typedef float f32;
typedef long LONG; typedef long long LONG64; typedef unsigned long DWORD; typedef void *HANDLE, *LPVOID; typedef int BOOL; typedef size_t SIZE_T;
#define WINAPI
#define INFINITE 0
#define TRUE 1
#define FALSE 0
#define HEAP_BASE 0x7400000000ull
#define HEAP_LIMIT 0x4000000ull
#define ALIAS_BASE 0x6000000000ull
#define ALIAS_SIZE 0x100000ull
extern u8 *mem, *mem2;
#define G2H(a) ((void *)((u64)(a) >= HEAP_BASE ? mem + ((u64)(a) - HEAP_BASE) : mem2 + ((u64)(a) - ALIAS_BASE)))
typedef struct { void *BaseAddress; size_t RegionSize; DWORD State, Protect; } MEMORY_BASIC_INFORMATION;
#define MEM_COMMIT 1
#define PAGE_NOACCESS 1
#define PAGE_GUARD 2
#define PAGE_READONLY 4
#define PAGE_READWRITE 8
#define PAGE_WRITECOPY 16
#define PAGE_EXECUTE_READ 32
#define PAGE_EXECUTE_READWRITE 64
static inline size_t VirtualQuery(const void *p, MEMORY_BASIC_INFORMATION *m, size_t n) {
  const u8 *q = p; if (q >= mem && q < mem + HEAP_LIMIT) { m->BaseAddress = mem; m->RegionSize = HEAP_LIMIT; } else { m->BaseAddress = mem2; m->RegionSize = ALIAS_SIZE; }
  m->State = 1; m->Protect = 8; return n; }
typedef pthread_mutex_t SRWLOCK;
#define SRWLOCK_INIT PTHREAD_MUTEX_INITIALIZER
#define AcquireSRWLockExclusive pthread_mutex_lock
#define ReleaseSRWLockExclusive pthread_mutex_unlock
#define InterlockedExchange(p, v) __atomic_exchange_n(p, v, 5)
#define InterlockedIncrement(p) __atomic_add_fetch(p, 1, 5)
#define InterlockedIncrement64(p) __atomic_add_fetch(p, 1, 5)
#define InterlockedExchangeAdd64(p, v) __atomic_fetch_add(p, v, 5)
#define InterlockedExchangeAdd(p, v) __atomic_fetch_add(p, v, 5)
#define InterlockedExchange64(p, v) __atomic_exchange_n(p, v, 5)
#define InterlockedCompareExchange(p, v, c) __sync_val_compare_and_swap(p, c, v)
#define THREAD_PRIORITY_BELOW_NORMAL 0
#define SetThreadPriority(a, b) ((void)0)
#define CloseHandle(a) ((void)0)
#define Sleep(x) usleep((x) * 1000)
static inline HANDLE mkev(void) { sem_t *s = __builtin_malloc(sizeof *s); sem_init(s, 0, 0); return s; }
#define CreateEventW(a, b, c, d) mkev()
#define SetEvent(e) sem_post((sem_t *)(e))
#define WaitForSingleObject(e, t) sem_wait((sem_t *)(e))
static inline HANDLE mkth(DWORD (*f)(void *)) { pthread_t t; pthread_create(&t, 0, (void *(*)(void *))f, 0); return (HANDLE)1; }
#define CreateThread(a, b, f, c, d, e) mkth(f)
static inline u64 rt_now_ns(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return t.tv_sec * 1000000000ull + t.tv_nsec; }
#define _stricmp strcasecmp
#define __debugbreak()
"""
SETS = r"""#include "hle_motion_src.c"
void add_set(u32 n, const float *B, const i16 *par) { BSet *s = calloc(1, sizeof *s); s->count = n; s->b = malloc(n*64); s->bind = malloc(n*64); s->parent = malloc(n*2); memcpy(s->b, B, n*64); memcpy(s->parent, par, n*2);
  for (u32 i = 0; i < n; i++) inv_affine(B+16*i, s->bind+16*i); bsets[nbsets++] = s; }
void mm(const float *a, const float *b, float *m) { mat_mul(a,b,m); }
"""
SIM = r"""#define SRWLOCK_INIT {0}
#define AcquireSRWLockExclusive(x) ((void)(x))
#define ReleaseSRWLockExclusive(x) ((void)(x))
#include "gpu_motion.c"
volatile LONG rt_refresh_mult = 4, rt_refresh_hz = 240; volatile float rt_passes_per_logic = 4; volatile int rt_replay_game, rt_frame_native, rt_real_steps;
static int mode_, lead_ = 1; int display_motion(void){return mode_;} int display_motion_fighters(void){return 1;} int display_motion_lead(void){return lead_;}
u64 rt_clock_ns(void){return 0;} u64 gpu_va_to_guest(u64 v){return 0;} int sel_any_up(void){return 0;} u64 ui_draw_pane(u64 g){return 0;} int frame_rate_fighters_on(void){return 1;} int net_match_now(void){return 1;} int rb_net_fight_now(void){return 0;}
float floor_y=-1e9f; float real_floor_under(float x,float a,float b){ return floor_y<=a&&floor_y>b?floor_y:-1e9f; }
void add_set(u32, const float*, const i16*); void mm(const float*,const float*,float*);
static u8 mem[1<<22]; static void rd(u64 va,u32 n,void*to){memcpy(to,mem+va,n);}
enum { N = 24 }; static float B[N*16], Bi[N*16]; static i16 par[N];
static void rot(float *m, float ang, float x, float y, float z) { float c=cosf(ang), s=sinf(ang); float r[16]={c,s,0,0,-s,c,0,0,0,0,1,0,x,y,z,1}; memcpy(m,r,64); }
/* the scenes: pose at a time in logic frames; the root's x and each joint's angle */
static int scene;
static double XX(double f) { switch (scene) { case 0: return 1.6*f; case 1: return f<40?0:1.6*(f-40); case 2: return f<40?1.6*f:64; case 3: return f<40?1.6*f:64-1.6*(f-40); case 4: return 0; case 5: return f<40?1.6*f:64+9+1.6*(f-40); } return 0; }
static double A(int i, double f) { if (scene==4) return (i==0?0:0.10*sin(f*0.55+i*0.3)); if (scene==5&&f>=40) return i?0.25*sin(f*.3+i)+ .5:0; return i? 0.05*sin(f*0.3+i*0.3):0; }
static void pose(double f, int linear, float *W) { /* linear: the root moves in a line in a logic frame, the joints on their curve (as the game) */
  double fl=floor(f), x = linear? XX(fl)+(XX(fl+1)-XX(fl))*(f-fl) : XX(f); if (scene==5&&linear&&fl==39) x = XX(39)+ (f-fl)*1.6; 
  for (int i=0;i<N;i++) { float L[16]; rot(L, (float)A(i,f), i?1.2f:(float)x, i?.1f:10, 0); if (!i) memcpy(W,L,64); else mm(W+16*(i-1),L,W+16*i); } }
static void put(float *W, u64 va) { u32 *p=(u32*)(mem+va); memset(p,0,16); p[0]=N; for(int i=0;i<N;i++){ float m[16]; mm(W+16*i,B+16*i,m); memcpy(p+4+16*i,m,64); memcpy(p+4+16*(N+i),m,64);} }
static void row(const float *m16, float *o) { for(int r=0;r<3;r++)for(int c=0;c<4;c++)o[r*4+c]=m16[c*4+r]; }
int main(int argc,char**argv){ static const char *T[6]={"steady run","start from rest","sudden stop","turn back","arm swings on the spot","new pose + 9 units at once"};
  for(int i=0;i<N;i++){ rot(B+16*i, .3f*i, -1.f*i, .2f*i, .1f); par[i]=(i16)(i-1);} add_set(N,B,par);
  u32 size=(4+32*N)*4; int fail=0;
  for (int way=0; way<4; way++) for (scene=0;scene<6;scene++) { mode_= way==0?2:3; lead_= way==1?0:way==3?2:1; rt_frame_native=rt_real_steps= way>0; active=1; memset(table,0,sizeof table); entries=0; logic_phase=-1; logic_period=1; lead_was=0;
    double shw=0; int shn=0; double lagsum=0,worst=0,rig=0,camw=0,jit=0; int n=0,blends=0; float pv[3]={0},pp[3]={0}; double after[12]={0};
    for (int pic=0; pic<360; pic++) { pictures++; gen++; double k=pic; int fr=pic/4, sub=pic%4; float W[N*16], TW[N*16];
      /* extrapolate: the frame's end at its first picture; real: a quarter, a half... on the way to it */
      double f = way==0? fr+1 : fr+(sub+1)/4.0; pose(way==0?f:f-1e-9, way>0, W);
      if (scene==5 && way>0 && f>40) pose(f-1e-9,1,W);
      u64 va=0x1000+(pic%3)*0x4000; put(W,va); 
      motion_dispatch_mesh(5,6); const u32*o=motion_block(1,4,0xFF,va,size,rd); { static u32 keepo[0x4000/4]; if(o){memcpy(keepo,o,size);o=keepo;} int ss=scene; float IW[N*16]; for(int i=0;i<N;i++){ float L[16]; rot(L,i?.004f*sinf((float)f*.12f+i):0.f, i?1.2f:-60.f, i?.1f:10.f,0); if(!i) memcpy(IW,L,64); else mm(IW+16*(i-1),L,IW+16*i);} u64 v3=0x50000+(pic%3)*0x4000; put(IW,v3); motion_dispatch_mesh(5,7); motion_block(1,4,0xFF,v3,size,rd); } const u32*q=o?o:(u32*)(mem+va); if(o)blends++;
      float w[16],b4[16]; int bone=N-1; /* the hand as drawn */
      { extern int dummy_; float inv[12],m12[12],bm[12],r12[12]; float M[16]; memcpy(M,q+4+16*bone,64); row(M,m12); row(B+16*bone,bm); aff_inv(bm,inv); aff_mul(m12,inv,r12); memset(w,0,64); w[12]=r12[3]; w[13]=r12[7]; w[14]=r12[11]; }
      /* a rigid part on the hand (its matrix the bone's), one held off it, and the camera */
      float buf[64]={0}, off[16], held[16]; rot(off,.4f,0,2,.5f); mm(W+16*bone,off,held); float cam[16]; rot(cam,0.001f*pic,-.4f*pic,-9,-100); memcpy(buf,cam,64); row(W+16*bone,buf+16); row(held,buf+28);
      float shm[64]={0}; { float a=.7f+.00002f*pic, k=.005f; float sm[12]={k*cosf(a),0,-k*sinf(a),.5f+.0004f*pic, 0,k,0,.4f+.0002f*sinf(pic*.2f), k*sinf(a),0,k*cosf(a),.3f}; memcpy(shm,sm,48); shm[20]=.001f*pic; } u64 vs2=0x30000+(pic%3)*0x400; memcpy(mem+vs2,shm,sizeof shm);
      u64 vb=0x20000+(pic%3)*0x400; memcpy(mem+vb,buf,sizeof buf); motion_draw(77,88,0x99,4,0x55,0,rd); const float *d=motion_block(0,3,8,vb,sizeof buf,rd); if(!d)d=(float*)(mem+vb); static float dk[64]; memcpy(dk,d,sizeof dk); d=dk;
      motion_draw(78,89,0x9a,4,0x56,0,rd); { const float *g=motion_block(0,3,8,vs2,sizeof shm,rd); if(g) for(int i=0;i<12;i++) shw=fmax(shw,fabs(g[i]-shm[i])/(i%4==3?1:.005)); if(g) shn++; }
      /* the truth now: where the logic frame decided at this time is, carried on */
      double tf=way==0? fr+1+sub/4.0 : f+0.75; pose(tf,1,TW); if (fr<8) continue;
      double e=hypot(w[12]-TW[16*bone+12], w[13]-TW[16*bone+13]);
      if (fr>=38&&fr<44) { if (e>worst) worst=e; } else { lagsum+=e; n++; }
      double re=hypot(d[16+3]-w[12], d[16+7]-w[13]); if(re>rig)rig=re; 
      double ce=0; for(int i=0;i<16;i++) ce=fmax(ce,fabs(d[i]-buf[i])); if(way>0&&ce>camw)camw=ce;
      if ((fr>=12&&fr<36)||fr>46) { double a=hypot(w[12]-2*pv[0]+pp[0], w[13]-2*pv[1]+pp[1]); if(a>jit)jit=a; } pp[0]=pv[0];pp[1]=pv[1];pv[0]=w[12];pv[1]=w[13];
    }
    printf("%d|%d|%.4f|%.4f|%.4f|%.4f|%d\n", way, scene, lagsum/n, jit, rig, camw, shn);
  } }
"""
PLACE = SIM[:SIM.index("enum { N = 24 }")] + r"""
/* a fighter's place as the game moves it: evenly in a frame, its speed another at each */
static double pos[400][2]; static void path(int s) { double x=0,y=0,vx=0,vy=0; for (int f=0;f<400;f++) { pos[f][0]=x; pos[f][1]=y;
   if (s==0) { if (f==40) { vy=3.2; vx=1.1; } if (y>0||vy>0) vy-=.1; if (vy<-1.8) vy=-1.8; x+=vx; y+=vy; if (y<0) { y=0; vy=0; vx=0; } }   /* a jump and its landing */
   if (s==1) { vx = f<40?0: f<60? 2.0 : f<90? 1.6 : vx*.8; x+=vx; }                 /* dash, run, skid */
   if (s==2) { vx = f<40?0: (f/12&1)? 2.0:-2.0; x+=vx; }                            /* dash dance */
   if (s==3) { if (f==40) { vx=5; vy=3; } if (f>40) { vx*=.96; vy=vy*.96-.08; } x+=vx; y+=vy; if (f==100) {vx=vy=0;} } } }   /* launched */
int main(void) {
  for (int s=0;s<4;s++) for (int w=0;w<4;w++) { path(s); floor_y = s==0 ? 0 : -1e9; rt_refresh_mult=4; lead_=w==0?0:w-1; memset(ways,0,sizeof ways); float was[3]={0}; double p1[2]={0},p2[2]={0}, worst=0, ripple=0, lag=0, low=0; int n=0, rn=0; double first=0;
    static double rip[2000]; 
    for (int pic=0; pic<4*140; pic++) { pictures++; int f=pic/4, k=pic%4; float now[3]; double o[2];
      for (int c=0;c<2;c++) now[c]=(float)(pos[f][c]+(pos[f+1][c]-pos[f][c])*(k+1)/4); now[2]=0;
      float r[6]={0}; if (w>1) lead_way((void*)8, was, now, lead_amount(), r, NULL); memcpy(was,now,12);
      if (w==0) for (int c=0;c<2;c++) o[c]=pos[f+1][c]+(f?(pos[f+1][c]-pos[f][c])*k/4:0); else for (int c=0;c<2;c++) o[c]=now[c]+r[3+c];
      if (o[1]<low) low=o[1];
      if (f==40) first+=hypot(o[0]-pos[40][0],o[1]-pos[40][1])/4;
      double a=hypot(o[0]-2*p1[0]+p2[0], o[1]-2*p1[1]+p2[1]); int calm = s==0?f>44&&f<98: s==1? f>62&&f<88||f>94: s==2? 0 : f>44&&f<99;
      if (calm) { ripple+=a; rn++; } memcpy(p2,p1,16); memcpy(p1,o,16); }
    printf("%d|%d|%.4f|%.4f|%.4f\n", w, s, first, rn?ripple/rn:0, low); } }
"""
ONLINE = SIM[:SIM.index("int main(int argc")] + r"""
static double rec[6][3][720][2], recp[6][3][720][4];
int main(void){ rt_refresh_mult=PER; rt_refresh_hz=60*PER; rt_passes_per_logic=PER;
  for(int i=0;i<N;i++){ rot(B+16*i, .3f*i, -1.f*i, .2f*i, .1f); par[i]=(i16)(i-1);} add_set(N,B,par);
  u32 size=(4+32*N)*4;
  for (int ld=0; ld<3; ld++) for (scene=0;scene<6;scene++) for (int v=0; v<2; v++) {
    mode_=3; lead_=ld; rt_frame_native=rt_real_steps=!v; active=1; in_match=1; for(int i=0;i<ENTRIES;i++) if(table[i].used==1) free(table[i].last); memset(table,0,sizeof table); entries=0; logic_phase=-1; logic_period=PER==6?1:PER; memset(phase_hits,0,sizeof phase_hits); lead_was=0; memset(ways,0,sizeof ways); nleads=0; virt=v;
    double worst=0, sum=0, pw=0, cw=0; int n=0, wp=0; double jit=0; double p1[2]={0},p2[2]={0};
    for (int pic=0; pic<120*PER; pic++) { pictures++; gen++; if (pictures%32==0&&v&&logic_period>1) { u32 best=0,s2=0; for(u32 i=0;i<logic_period;i++){s2+=phase_hits[i]; if(phase_hits[i]>phase_hits[best])best=i;} logic_phase=s2>=16&&phase_hits[best]*4>=s2*3?(int)best:-1; for(int i=0;i<4;i++)phase_hits[i]/=2; }
      int fr=pic/PER, sub=pic%PER; float W[N*16];
      double f = v ? fr+1 : fr+(sub+1)/(double)PER; pose(v? f:f-1e-9, !v, W); if (scene==5 && !v && f>40) pose(f-1e-9,1,W);
      u64 va=0x1000+(pic%3)*0x4000; put(W,va); motion_dispatch_mesh(5,6); const u32*o=motion_block(1,4,0xFF,va,size,rd); const u32*q=o?o:(u32*)(mem+va);
      int bone=N-1; float w[3]; { float inv[12],m12[12],bm[12],r12[12],M[16]; memcpy(M,q+4+16*bone,64); row(M,m12); row(B+16*bone,bm); aff_inv(bm,inv); aff_mul(m12,inv,r12); w[0]=r12[3]; w[1]=r12[7]; }
      float buf[64]={0}, cam[16]; rot(cam,0.004f*(float)f,-1.6f*(float)f,-9,-100); memcpy(buf,cam,64); row(W+16*bone,buf+16); { float off[16],held[16]; rot(off,.4f,0,2,.5f); mm(W+16*bone,off,held); row(held,buf+28); }
      u64 vb=0x20000+(pic%3)*0x400; memcpy(mem+vb,buf,sizeof buf); motion_draw(77,88,0x99,4,0x55,0,rd); const float *d=motion_block(0,3,8,vb,sizeof buf,rd); if(!d)d=(float*)(mem+vb);
      if (!v) { rec[scene][ld][pic][0]=w[0]; rec[scene][ld][pic][1]=w[1]; for(int i=0;i<4;i++) recp[scene][ld][pic][i]=d[12+i]; }
      else if (pic>10*PER) { double e=hypot(w[0]-rec[scene][ld][pic][0], w[1]-rec[scene][ld][pic][1]); if(e>worst){worst=e;wp=pic;} sum+=e; n++; pw=fmax(pw,hypot(d[16+3]-w[0],d[16+7]-w[1])); for(int i=0;i<4;i++) cw=fmax(cw,fabs(d[12+i]-recp[scene][ld][pic][i]));
        double a=hypot(w[0]-2*p1[0]+p2[0],w[1]-2*p1[1]+p2[1]); if (pic>50*PER&&a>jit) jit=a;
        }
      memcpy(p2,p1,16); p1[0]=w[0]; p1[1]=w[1]; }
    if (v) printf("%d|%d|%.4f|%.4f|%.4f|%.4f\n", ld, scene, sum/n, jit, pw, cw); } }
"""
EXTRAPOLATE, OFF, LOW, LOWEST = range(4)
SWING, NEW_POSE = 4, 5


@unittest.skipUnless(CLANG and sys.platform.startswith('linux'), 'clang on Linux')
class RealLead(unittest.TestCase):
    def run_sim(self, source):
        with tempfile.TemporaryDirectory() as t:
            d = Path(t)
            (d / 'sets').mkdir()
            (d / 'sets/host.h').write_text(SETS_HOST)
            (d / 'sets/a.c').write_text(SETS)
            shutil.copy(ROOT / 'runtime/hle_motion_src.c', d / 'sets')   # (its own folder's host.h, not the runtime's)
            (d / 'windows.h').write_text(WINDOWS)
            (d / 'b.c').write_text(source)
            flags = [CLANG, '-O1', '-w', '-D_GNU_SOURCE']
            for args in (['-I', str(d / 'sets'), '-c', str(d / 'sets/a.c'), '-o', str(d / 'a.o')],
                         ['-I', str(d), '-I', str(ROOT / 'runtime'), '-c', str(d / 'b.c'), '-o', str(d / 'b.o')],
                         [str(d / 'a.o'), str(d / 'b.o'), '-no-pie', '-lm', '-lpthread', '-Wl,--unresolved-symbols=ignore-all', '-o', str(d / 'sim')]):
                r = subprocess.run(flags + args, capture_output=True, text=True)
                self.assertEqual(r.returncode, 0, r.stderr[-3000:])
            r = subprocess.run([str(d / 'sim')], capture_output=True, text=True, timeout=60, cwd=d)
            self.assertEqual(r.returncode, 0, r.stderr[-2000:])
            got = {}
            for line in r.stdout.splitlines():
                way, scene, *v = line.split('|')
                got[int(way), int(scene)] = [float(x) for x in v]
            return got

    def test_no_later_than_extrapolate(self):
        got = self.run_sim(SIM)
        self.assertEqual(len(got), 24)
        for scene in range(6):
            with self.subTest(scene=scene):
                late, jerk, part, camera, shadow = got[LOW, scene]
                self.assertLess(late, got[OFF, scene][0] / 3)              # (most of real's delay gone)
                self.assertLess(late, got[EXTRAPOLATE, scene][0] + 0.25)   # (as extrapolate)
                self.assertLess(jerk, got[EXTRAPOLATE, scene][1] / 5)      # (and evener)
                for way in (LOW, LOWEST):
                    self.assertLess(got[way, scene][2], 0.05)              # (the rigid parts on their bone)
                    self.assertEqual(got[way, scene][3], 0)                # (the camera the game's)
                    self.assertEqual(got[way, scene][4], 0)                # (and a shadow's matrix, beside a body nearly still)

    def test_online_as_offline(self):
        """In an online match: real's pictures made from whole frames, against those the game itself would have posed."""
        for per in (2, 4, 6):
            got = self.run_sim(f'#define PER {per}\n' + ONLINE)   # (how far apart on average, evenness, the rigid part, the camera)
            self.assertEqual(len(got), 18)
            for (lead, scene), (apart, jerk, part, camera) in got.items():
                with self.subTest(per=per, lead=lead, scene=scene):
                    self.assertLess(apart, 1.0 if scene == SWING else 0.5)   # (arms swinging 3 units a frame at their ends)
                    self.assertLess(part, 0.01)
                    self.assertLess(camera, 0.001)

    def test_place(self):
        got = self.run_sim(PLACE)   # (how far the first frame of a press moves it, how uneven it goes after, how far under the floor)
        self.assertEqual(len(got), 16)
        for scene in range(4):
            with self.subTest(scene=scene):
                ext, off, low, lowest = (got[way, scene] for way in range(4))
                self.assertGreater(low[0], ext[0] * 0.9)       # (low: a press shows as soon as with extrapolate)
                self.assertGreater(lowest[0], ext[0] * 1.3)    # (lowest: sooner)
                for v in (low, lowest):
                    self.assertLess(v[1], off[1] * 1.2 + 1e-4)   # (as even as with none)
        for way in (LOW, LOWEST):
            self.assertEqual(got[way, 0][2], 0)                # (a landing: never through the floor)


if __name__ == '__main__':
    unittest.main()
