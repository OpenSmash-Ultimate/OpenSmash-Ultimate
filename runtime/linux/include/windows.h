/* The part of the Windows API the runtime uses, for Linux (runtime/linux/win32.c) and macOS.
 *
 * The runtime was written against Win32; rather than rewrite every lock, thread, file and
 * memory call, Linux builds get this header in place of <windows.h>: the same names, with
 * the same meaning, on POSIX threads, futexes, mmap and file descriptors. Types come from
 * DXVK's windows_base.h, which its Direct3D headers need anyway (DWORD and LONG are 32-bit,
 * as on Windows). Only what the runtime calls is here.
 *
 * macOS builds use it too, with the same win32.c; what differs there (memory with 16 KiB pages,
 * arm64 fibers, Mach thread ids, the profiler) is in runtime/macos/, whose include folder comes
 * first and has small stand-ins for DXVK's two headers. */
#pragma once
#ifndef _GNU_SOURCE
#define _GNU_SOURCE 1
#endif
#include <errno.h>
#include <pthread.h>
#include <setjmp.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <time.h>
#include <wchar.h>
#include <sys/types.h>

#include "windows_base.h"   /* (DXVK's; macOS: runtime/macos/include's) */
#include "unknwn.h"

#ifdef __cplusplus
extern "C" {
#endif

/* ---- types ---------------------------------------------------------------------------- */
typedef int64_t LONG64;
typedef uint64_t ULONG64, DWORD64, DWORD_PTR;
typedef LONG64 *PLONG64;
typedef DWORD *PDWORD;
typedef ULONG *PULONG;
typedef ULONG_PTR *PULONG_PTR;
typedef SIZE_T *PSIZE_T;
typedef BOOL *PBOOL, *LPBOOL;
typedef BYTE BOOLEAN;
typedef const WCHAR *PCWSTR;
typedef WCHAR *PWCHAR;
typedef UINT MMRESULT;
typedef LONG_PTR LRESULT, LPARAM;
typedef UINT_PTR WPARAM;
typedef int errno_t;

#define CALLBACK
#define APIENTRY
#define WINAPIV
#define WINBASEAPI
#define FORCEINLINE static inline __attribute__((always_inline))
#define DECLSPEC_NORETURN __attribute__((noreturn))
/* __declspec(thread), __declspec(noinline), __declspec(align(n)) ... */
#define __declspec(x) RT_DECLSPEC_##x
#define RT_DECLSPEC_thread __thread
#define RT_DECLSPEC_noinline __attribute__((noinline))
#define RT_DECLSPEC_noreturn __attribute__((noreturn))
#define RT_DECLSPEC_align(n) __attribute__((aligned(n)))
#define RT_DECLSPEC_selectany __attribute__((weak))
#define RT_DECLSPEC_dllexport __attribute__((visibility("default")))
#define RT_DECLSPEC_dllimport

#define INFINITE 0xFFFFFFFFu
#define STILL_ACTIVE 259

#define LOWORD(l) ((WORD)((DWORD_PTR)(l) & 0xffff))
#define HIWORD(l) ((WORD)(((DWORD_PTR)(l) >> 16) & 0xffff))
#define MAKEWORD(a, b) ((WORD)(((BYTE)(a)) | ((WORD)((BYTE)(b))) << 8))

/* ---- errors ---------------------------------------------------------------------------- */
#define ERROR_SUCCESS 0
#define ERROR_FILE_NOT_FOUND 2
#define ERROR_PATH_NOT_FOUND 3
#define ERROR_ACCESS_DENIED 5
#define ERROR_INVALID_HANDLE 6
#define ERROR_NOT_ENOUGH_MEMORY 8
#define ERROR_INVALID_PARAMETER 87
#define ERROR_NO_MORE_FILES 18
#define ERROR_SHARING_VIOLATION 32   /* (never on POSIX: nothing locks a file against others) */
#define ERROR_LOCK_VIOLATION 33
#define ERROR_HANDLE_EOF 38
#define ERROR_FILE_EXISTS 80
#define ERROR_DISK_FULL 112
#define ERROR_DIR_NOT_EMPTY 145
#define ERROR_ALREADY_EXISTS 183
#define ERROR_INVALID_ADDRESS 487
DWORD GetLastError(void);
void SetLastError(DWORD error);
DWORD rt_win32_error(int err);   /* errno -> the nearest Win32 error */

/* ---- atomics --------------------------------------------------------------------------- */
#define RT_SC __ATOMIC_SEQ_CST
static inline LONG InterlockedIncrement(volatile LONG *p) { return __atomic_add_fetch(p, 1, RT_SC); }
static inline LONG InterlockedDecrement(volatile LONG *p) { return __atomic_sub_fetch(p, 1, RT_SC); }
static inline LONG64 InterlockedIncrement64(volatile LONG64 *p) { return __atomic_add_fetch(p, 1, RT_SC); }
static inline LONG64 InterlockedDecrement64(volatile LONG64 *p) { return __atomic_sub_fetch(p, 1, RT_SC); }
static inline LONG InterlockedExchange(volatile LONG *p, LONG v) { return __atomic_exchange_n(p, v, RT_SC); }
static inline LONG64 InterlockedExchange64(volatile LONG64 *p, LONG64 v) { return __atomic_exchange_n(p, v, RT_SC); }
static inline LONG InterlockedExchangeAdd(volatile LONG *p, LONG v) { return __atomic_fetch_add(p, v, RT_SC); }
static inline LONG InterlockedAdd(volatile LONG *p, LONG v) { return __atomic_add_fetch(p, v, RT_SC); }
static inline LONG64 InterlockedExchangeAdd64(volatile LONG64 *p, LONG64 v) { return __atomic_fetch_add(p, v, RT_SC); }
static inline LONG64 InterlockedAdd64(volatile LONG64 *p, LONG64 v) { return __atomic_add_fetch(p, v, RT_SC); }
static inline LONG InterlockedOr(volatile LONG *p, LONG v) { return __atomic_fetch_or(p, v, RT_SC); }
static inline LONG InterlockedAnd(volatile LONG *p, LONG v) { return __atomic_fetch_and(p, v, RT_SC); }
static inline LONG64 InterlockedOr64(volatile LONG64 *p, LONG64 v) { return __atomic_fetch_or(p, v, RT_SC); }
static inline LONG InterlockedCompareExchange(volatile LONG *p, LONG exchange, LONG comparand) {
    __atomic_compare_exchange_n(p, &comparand, exchange, 0, RT_SC, RT_SC);
    return comparand;
}
static inline LONG64 InterlockedCompareExchange64(volatile LONG64 *p, LONG64 exchange, LONG64 comparand) {
    __atomic_compare_exchange_n(p, &comparand, exchange, 0, RT_SC, RT_SC);
    return comparand;
}
static inline PVOID InterlockedCompareExchangePointer(PVOID volatile *p, PVOID exchange, PVOID comparand) {
    __atomic_compare_exchange_n(p, &comparand, exchange, 0, RT_SC, RT_SC);
    return comparand;
}
static inline PVOID InterlockedExchangePointer(PVOID volatile *p, PVOID v) { return __atomic_exchange_n(p, v, RT_SC); }
#define MemoryBarrier() __atomic_thread_fence(__ATOMIC_SEQ_CST)
#if defined(__aarch64__)
#define YieldProcessor() __asm__ __volatile__("isb" ::: "memory")   /* (arm64's spin-wait pause: yield is a no-op on Apple's cores) */
#else
#define YieldProcessor() __builtin_ia32_pause()
#endif

/* ---- locks and condition variables ------------------------------------------------------- */
typedef struct SRWLOCK { pthread_rwlock_t l; } SRWLOCK, *PSRWLOCK;
#define SRWLOCK_INIT {PTHREAD_RWLOCK_INITIALIZER}
static inline void InitializeSRWLock(SRWLOCK *l) { pthread_rwlock_init(&l->l, NULL); }
static inline void AcquireSRWLockExclusive(SRWLOCK *l) { pthread_rwlock_wrlock(&l->l); }
static inline void ReleaseSRWLockExclusive(SRWLOCK *l) { pthread_rwlock_unlock(&l->l); }
static inline void AcquireSRWLockShared(SRWLOCK *l) { pthread_rwlock_rdlock(&l->l); }
static inline void ReleaseSRWLockShared(SRWLOCK *l) { pthread_rwlock_unlock(&l->l); }
static inline BOOLEAN TryAcquireSRWLockExclusive(SRWLOCK *l) { return pthread_rwlock_trywrlock(&l->l) == 0; }
static inline BOOLEAN TryAcquireSRWLockShared(SRWLOCK *l) { return pthread_rwlock_tryrdlock(&l->l) == 0; }

#ifdef __APPLE__
/* Recursive, as on Windows. Darwin's mutex keeps its owner to itself, so the holder's thread id
 * (GetCurrentThreadId's, 0 when free) is noted here, with the depth of its recursion: read
 * only, by other threads, for freeze reports. */
typedef struct CRITICAL_SECTION {
    pthread_mutex_t m;
    volatile DWORD OwningThread;
    int depth;
} CRITICAL_SECTION, *LPCRITICAL_SECTION;
void InitializeCriticalSection(CRITICAL_SECTION *cs);
static inline BOOL InitializeCriticalSectionAndSpinCount(CRITICAL_SECTION *cs, DWORD spin) { (void)spin; InitializeCriticalSection(cs); return TRUE; }
static inline void EnterCriticalSection(CRITICAL_SECTION *cs) {
    pthread_mutex_lock(&cs->m);
    if (!cs->depth++) cs->OwningThread = (DWORD)pthread_mach_thread_np(pthread_self());
}
static inline void LeaveCriticalSection(CRITICAL_SECTION *cs) {
    if (!--cs->depth) cs->OwningThread = 0;
    pthread_mutex_unlock(&cs->m);
}
static inline BOOL TryEnterCriticalSection(CRITICAL_SECTION *cs) {
    if (pthread_mutex_trylock(&cs->m)) return FALSE;
    if (!cs->depth++) cs->OwningThread = (DWORD)pthread_mach_thread_np(pthread_self());
    return TRUE;
}
static inline void DeleteCriticalSection(CRITICAL_SECTION *cs) { pthread_mutex_destroy(&cs->m); }
#else
/* Recursive, as on Windows. OwningThread is glibc's __owner field of the mutex (the holder's
 * thread id, 0 when free): read only, for freeze reports. */
typedef union CRITICAL_SECTION {
    pthread_mutex_t m;
    struct { int glibc_lock_, glibc_count_, OwningThread; };
} CRITICAL_SECTION, *LPCRITICAL_SECTION;
void InitializeCriticalSection(CRITICAL_SECTION *cs);
static inline BOOL InitializeCriticalSectionAndSpinCount(CRITICAL_SECTION *cs, DWORD spin) { (void)spin; InitializeCriticalSection(cs); return TRUE; }
static inline void EnterCriticalSection(CRITICAL_SECTION *cs) { pthread_mutex_lock(&cs->m); }
static inline void LeaveCriticalSection(CRITICAL_SECTION *cs) { pthread_mutex_unlock(&cs->m); }
static inline BOOL TryEnterCriticalSection(CRITICAL_SECTION *cs) { return pthread_mutex_trylock(&cs->m) == 0; }
static inline void DeleteCriticalSection(CRITICAL_SECTION *cs) { pthread_mutex_destroy(&cs->m); }
#endif

/* A condition variable is a futex sequence number: works with any lock, wakes spuriously at
 * worst - as Windows' may. */
typedef struct CONDITION_VARIABLE { volatile int seq; } CONDITION_VARIABLE, *PCONDITION_VARIABLE;
#define CONDITION_VARIABLE_INIT {0}
#define CONDITION_VARIABLE_LOCKMODE_SHARED 0x1
static inline void InitializeConditionVariable(CONDITION_VARIABLE *cv) { cv->seq = 0; }
void WakeConditionVariable(CONDITION_VARIABLE *cv);
void WakeAllConditionVariable(CONDITION_VARIABLE *cv);
BOOL SleepConditionVariableCS(CONDITION_VARIABLE *cv, CRITICAL_SECTION *cs, DWORD ms);
BOOL SleepConditionVariableSRW(CONDITION_VARIABLE *cv, SRWLOCK *l, DWORD ms, ULONG flags);

typedef struct INIT_ONCE { volatile int done; pthread_mutex_t m; } INIT_ONCE, *PINIT_ONCE, *LPINIT_ONCE;
#define INIT_ONCE_STATIC_INIT {0, PTHREAD_MUTEX_INITIALIZER}
typedef BOOL (CALLBACK *PINIT_ONCE_FN)(PINIT_ONCE once, PVOID param, PVOID *context);
BOOL InitOnceExecuteOnce(PINIT_ONCE once, PINIT_ONCE_FN fn, PVOID param, LPVOID *context);
BOOL InitOnceBeginInitialize(LPINIT_ONCE once, DWORD flags, PBOOL pending, LPVOID *context);
BOOL InitOnceComplete(LPINIT_ONCE once, DWORD flags, LPVOID context);

/* ---- handles: threads, events, files ----------------------------------------------------- */
typedef DWORD (WINAPI *LPTHREAD_START_ROUTINE)(LPVOID param);
typedef DWORD (WINAPI *PTHREAD_START_ROUTINE)(LPVOID param);
#define STACK_SIZE_PARAM_IS_A_RESERVATION 0x00010000
#define CREATE_SUSPENDED 0x4
#define THREAD_PRIORITY_LOWEST (-2)
#define THREAD_PRIORITY_BELOW_NORMAL (-1)
#define THREAD_PRIORITY_NORMAL 0
#define THREAD_PRIORITY_ABOVE_NORMAL 1
#define THREAD_PRIORITY_HIGHEST 2
#define THREAD_PRIORITY_TIME_CRITICAL 15
HANDLE CreateThread(void *security, SIZE_T stack, LPTHREAD_START_ROUTINE fn, LPVOID param, DWORD flags, DWORD *id);
__attribute__((noreturn)) void ExitThread(DWORD code);
HANDLE GetCurrentThread(void);
HANDLE GetCurrentProcess(void);
DWORD GetCurrentThreadId(void);
DWORD GetCurrentProcessId(void);
DWORD GetThreadId(HANDLE thread);
BOOL DuplicateHandle(HANDLE src_process, HANDLE src, HANDLE dst_process, HANDLE *dst, DWORD access, BOOL inherit, DWORD options);
HRESULT SetThreadDescription(HANDLE thread, PCWSTR description);
BOOL SetThreadPriority(HANDLE thread, int priority);
BOOL SetThreadStackGuarantee(PULONG size);
BOOL SwitchToThread(void);
void Sleep(DWORD ms);
DWORD WaitForSingleObject(HANDLE h, DWORD ms);
/* Wait for all (all: yes) or the first (all: no) of n handles to be signaled, for ms (INFINITE:
 * forever). The WAIT_* results are DXVK's (windows_base.h). */
DWORD WaitForMultipleObjects(DWORD n, const HANDLE *hs, BOOL all, DWORD ms);
BOOL CloseHandle(HANDLE h);
HANDLE CreateEventA(void *security, BOOL manual_reset, BOOL initial, const char *name);
HANDLE CreateEventW(void *security, BOOL manual_reset, BOOL initial, const WCHAR *name);
BOOL SetEvent(HANDLE h);
BOOL ResetEvent(HANDLE h);
/* Waitable timers: one-shot, reset by the wait that sees them due (one waiting thread at a time:
 * the one that sets it, as the runtime uses them). */
#define CREATE_WAITABLE_TIMER_HIGH_RESOLUTION 0x2
#define TIMER_ALL_ACCESS 0x1F0003
typedef void (CALLBACK *PTIMERAPCROUTINE)(LPVOID arg, DWORD low, DWORD high);
HANDLE CreateWaitableTimerExW(void *security, LPCWSTR name, DWORD flags, DWORD access);
BOOL SetWaitableTimer(HANDLE timer, const LARGE_INTEGER *due, LONG period, PTIMERAPCROUTINE fn, LPVOID arg, BOOL resume);
/* Linux: the thread behind a handle (0 if none), and a thread's full description (pthread names
 * are cut at 15 characters). A thread id is the kernel's (gettid), as GetCurrentThreadId's; on
 * macOS it is the thread's Mach port, which thread_suspend and task_threads use too. */
#ifdef __APPLE__
typedef unsigned int RtTid;   /* (mach_port_t) */
#else
typedef pid_t RtTid;
#endif
RtTid rt_thread_tid(HANDLE thread);
pthread_t rt_thread_pthread(HANDLE thread);
const char *rt_thread_description(RtTid tid);

/* ---- fibers ------------------------------------------------------------------------------- */
typedef void (WINAPI *LPFIBER_START_ROUTINE)(LPVOID param);
#define FIBER_FLAG_FLOAT_SWITCH 0x1
LPVOID ConvertThreadToFiber(LPVOID param);
LPVOID ConvertThreadToFiberEx(LPVOID param, DWORD flags);
LPVOID CreateFiber(SIZE_T stack, LPFIBER_START_ROUTINE fn, LPVOID param);
LPVOID CreateFiberEx(SIZE_T commit, SIZE_T reserve, DWORD flags, LPFIBER_START_ROUTINE fn, LPVOID param);
void SwitchToFiber(LPVOID fiber);
void DeleteFiber(LPVOID fiber);
BOOL IsThreadAFiber(void);
PVOID GetFiberData(void);
PVOID GetCurrentFiber(void);

/* ---- time --------------------------------------------------------------------------------- */
typedef struct SYSTEMTIME { WORD wYear, wMonth, wDayOfWeek, wDay, wHour, wMinute, wSecond, wMilliseconds; } SYSTEMTIME, *LPSYSTEMTIME;
typedef struct FILETIME { DWORD dwLowDateTime, dwHighDateTime; } FILETIME, *LPFILETIME;
BOOL QueryPerformanceCounter(LARGE_INTEGER *t);
BOOL QueryPerformanceFrequency(LARGE_INTEGER *f);
ULONGLONG GetTickCount64(void);
DWORD GetTickCount(void);
void GetLocalTime(SYSTEMTIME *t);
void GetSystemTime(SYSTEMTIME *t);
void GetSystemTimeAsFileTime(FILETIME *t);
static inline MMRESULT timeBeginPeriod(UINT ms) { (void)ms; return 0; }
static inline MMRESULT timeEndPeriod(UINT ms) { (void)ms; return 0; }
static inline errno_t localtime_s(struct tm *out, const time_t *t) { return localtime_r(t, out) ? 0 : errno; }
static inline errno_t gmtime_s(struct tm *out, const time_t *t) { return gmtime_r(t, out) ? 0 : errno; }
static inline errno_t _get_timezone(long *seconds_west) { tzset(); *seconds_west = timezone; return 0; }   /* (standard time, as MSVC's) */

/* ---- memory ------------------------------------------------------------------------------- */
#define MEM_COMMIT 0x00001000
#define MEM_RESERVE 0x00002000
#define MEM_DECOMMIT 0x00004000
#define MEM_RELEASE 0x00008000
#define MEM_FREE 0x00010000
#define MEM_PRIVATE 0x00020000
#define MEM_TOP_DOWN 0x00100000
#define MEM_WRITE_WATCH 0x00200000
#define PAGE_NOACCESS 0x01
#define PAGE_READONLY 0x02
#define PAGE_READWRITE 0x04
#define PAGE_WRITECOPY 0x08
#define PAGE_EXECUTE 0x10
#define PAGE_EXECUTE_READ 0x20
#define PAGE_EXECUTE_READWRITE 0x40
#define PAGE_EXECUTE_WRITECOPY 0x80
#define PAGE_GUARD 0x100
#define WRITE_WATCH_FLAG_RESET 0x01
typedef struct MEMORY_BASIC_INFORMATION {
    PVOID BaseAddress, AllocationBase;
    DWORD AllocationProtect;
    SIZE_T RegionSize;
    DWORD State, Protect, Type;
} MEMORY_BASIC_INFORMATION, *PMEMORY_BASIC_INFORMATION;
LPVOID VirtualAlloc(LPVOID address, SIZE_T size, DWORD type, DWORD protect);
BOOL VirtualFree(LPVOID address, SIZE_T size, DWORD type);
BOOL VirtualProtect(LPVOID address, SIZE_T size, DWORD protect, PDWORD old);
SIZE_T VirtualQuery(LPCVOID address, MEMORY_BASIC_INFORMATION *info, SIZE_T length);
UINT GetWriteWatch(DWORD flags, PVOID base, SIZE_T size, PVOID *addresses, ULONG_PTR *count, ULONG *granularity);
UINT ResetWriteWatch(LPVOID base, SIZE_T size);
/* Linux: let a system call write [p, p + n) of watched memory (only the fallback watch, which
 * protects pages, needs this; system calls fail rather than fault on protected pages). */
void rt_ww_prepare_write(void *p, size_t n);
const char *rt_ww_mode(void);
#ifdef __APPLE__
/* macOS (runtime/macos/memory.c): the guest's part of the address space, [RT_MEMBASE,
 * RT_MEMBASE + 2^39) with an inaccessible moat each side, reserved before anything else takes
 * any of it - first thing in main. 1 when done (or already), 0 (and the reason on stderr) if
 * the system holds some of it. */
int rt_guest_window(void);
#endif
typedef struct SYSTEM_INFO {
    WORD wProcessorArchitecture, wReserved;
    DWORD dwPageSize;
    LPVOID lpMinimumApplicationAddress, lpMaximumApplicationAddress;
    DWORD_PTR dwActiveProcessorMask;
    DWORD dwNumberOfProcessors, dwProcessorType, dwAllocationGranularity;
    WORD wProcessorLevel, wProcessorRevision;
} SYSTEM_INFO, *LPSYSTEM_INFO;
void GetSystemInfo(SYSTEM_INFO *info);
static inline void *_aligned_malloc(size_t size, size_t align) {
    void *p = NULL;
    return posix_memalign(&p, align < sizeof(void *) ? sizeof(void *) : align, size ? size : 1) ? NULL : p;
}
static inline void _aligned_free(void *p) { free(p); }

/* ---- files -------------------------------------------------------------------------------- */
#define GENERIC_READ 0x80000000u
#define GENERIC_WRITE 0x40000000u
#define FILE_SHARE_READ 0x1
#define FILE_SHARE_WRITE 0x2
#define FILE_SHARE_DELETE 0x4
#define FILE_READ_ATTRIBUTES 0x80
#define FILE_WRITE_ATTRIBUTES 0x100
#define CREATE_NEW 1
#define CREATE_ALWAYS 2
#define OPEN_EXISTING 3
#define OPEN_ALWAYS 4
#define TRUNCATE_EXISTING 5
#define FILE_ATTRIBUTE_READONLY 0x1
#define FILE_ATTRIBUTE_DIRECTORY 0x10
#define FILE_ATTRIBUTE_NORMAL 0x80
#define FILE_FLAG_RANDOM_ACCESS 0x10000000
#define FILE_FLAG_SEQUENTIAL_SCAN 0x08000000
#define INVALID_FILE_ATTRIBUTES ((DWORD)-1)
#define INVALID_FILE_SIZE ((DWORD)0xFFFFFFFF)
#define FILE_BEGIN 0
#define FILE_CURRENT 1
#define FILE_END 2
#define MOVEFILE_REPLACE_EXISTING 0x1   /* without it, a move onto an existing name fails (ERROR_ALREADY_EXISTS) */
#define MOVEFILE_WRITE_THROUGH 0x8      /* the move is on the disk when MoveFileExA returns */
typedef struct OVERLAPPED {
    ULONG_PTR Internal, InternalHigh;
    union { struct { DWORD Offset, OffsetHigh; }; PVOID Pointer; };
    HANDLE hEvent;
} OVERLAPPED, *LPOVERLAPPED;
typedef struct WIN32_FIND_DATAA {
    DWORD dwFileAttributes;
    FILETIME ftCreationTime, ftLastAccessTime, ftLastWriteTime;
    DWORD nFileSizeHigh, nFileSizeLow, dwReserved0, dwReserved1;
    CHAR cFileName[MAX_PATH];
    CHAR cAlternateFileName[14];
} WIN32_FIND_DATAA, *LPWIN32_FIND_DATAA;
HANDLE CreateFileA(LPCSTR path, DWORD access, DWORD share, void *security, DWORD disposition, DWORD flags, HANDLE template_file);
BOOL ReadFile(HANDLE h, LPVOID buffer, DWORD size, LPDWORD read, LPOVERLAPPED overlapped);
BOOL WriteFile(HANDLE h, LPCVOID buffer, DWORD size, LPDWORD written, LPOVERLAPPED overlapped);
BOOL GetFileSizeEx(HANDLE h, LARGE_INTEGER *size);
BOOL SetFilePointerEx(HANDLE h, LARGE_INTEGER distance, LARGE_INTEGER *new_position, DWORD method);
BOOL SetEndOfFile(HANDLE h);
BOOL FlushFileBuffers(HANDLE h);
BOOL GetFileTime(HANDLE h, FILETIME *created, FILETIME *accessed, FILETIME *written);
BOOL SetFileTime(HANDLE h, const FILETIME *created, const FILETIME *accessed, const FILETIME *written);
BOOL DeleteFileA(LPCSTR path);
BOOL CreateDirectoryA(LPCSTR path, void *security);
BOOL RemoveDirectoryA(LPCSTR path);
BOOL MoveFileExA(LPCSTR from, LPCSTR to, DWORD flags);
DWORD GetFileAttributesA(LPCSTR path);
typedef enum GET_FILEEX_INFO_LEVELS { GetFileExInfoStandard } GET_FILEEX_INFO_LEVELS;
typedef struct WIN32_FILE_ATTRIBUTE_DATA {
    DWORD dwFileAttributes;
    FILETIME ftCreationTime, ftLastAccessTime, ftLastWriteTime;
    DWORD nFileSizeHigh, nFileSizeLow;
} WIN32_FILE_ATTRIBUTE_DATA;
BOOL GetFileAttributesExA(LPCSTR path, GET_FILEEX_INFO_LEVELS level, void *out);
DWORD GetFullPathNameA(LPCSTR path, DWORD size, LPSTR buffer, LPSTR *file_part);
LONG CompareFileTime(const FILETIME *a, const FILETIME *b);
HANDLE FindFirstFileA(LPCSTR pattern, WIN32_FIND_DATAA *data);
BOOL FindNextFileA(HANDLE h, WIN32_FIND_DATAA *data);
BOOL FindClose(HANDLE h);
int rt_fd_of(HANDLE h);   /* Linux: the descriptor behind a file handle, or -1 */
/* A Windows path for Linux: backslashes become slashes (into buf, which it returns). */
const char *rt_unix_path(const char *path, char *buf, size_t n);

/* ---- the C library's Windows names -------------------------------------------------------- */
#define _strdup strdup
#define _stricmp strcasecmp
#define _strnicmp strncasecmp
#define _snprintf snprintf
#define _vsnprintf vsnprintf
#define _fseeki64 fseeko
#define _ftelli64 ftello
#define _byteswap_ushort __builtin_bswap16
#define _byteswap_ulong __builtin_bswap32
#define _byteswap_uint64 __builtin_bswap64
#define _rotl(v, n) ((unsigned)(((unsigned)(v) << ((n) & 31)) | ((unsigned)(v) >> ((32 - (n)) & 31))))
#define _rotr(v, n) ((unsigned)(((unsigned)(v) >> ((n) & 31)) | ((unsigned)(v) << ((32 - (n)) & 31))))
int _mkdir(const char *path);
errno_t rand_s(unsigned int *value);

/* ---- intrinsics the runtime's MSVC-flavoured sources use (rollback) ----------------------- */
#ifndef _WIN32
#if defined(__x86_64__)
static inline void rt_cpuid(int r[4], int leaf) {
    __asm__ __volatile__("cpuid" : "=a"(r[0]), "=b"(r[1]), "=c"(r[2]), "=d"(r[3]) : "a"(leaf));
}
#endif
#if defined(__APPLE__) && defined(__aarch64__)
/* (what the rollback asks an x86-64 processor before it uses AES instructions: every Apple silicon
 * Mac has them, and macos/include's headers give the x86-64 names) */
static inline void rt_cpuid(int r[4], int leaf) {
    r[0] = r[1] = r[3] = 0;
    r[2] = leaf == 1 ? 1 << 25 | 1 << 19 : 0;   /* (AES, SSE4.1) */
}
#endif
#ifndef __cpuid
#define __cpuid(regs, leaf) rt_cpuid((int *)(regs), (leaf))
#endif
static inline unsigned char _BitScanForward64(unsigned long *index, DWORD64 mask) {
    if (!mask) return 0;
    *index = (unsigned long)__builtin_ctzll(mask);
    return 1;
}
static inline DWORD64 __popcnt64(DWORD64 v) { return (DWORD64)__builtin_popcountll(v); }
static inline unsigned __popcnt(unsigned v) { return (unsigned)__builtin_popcount(v); }
#endif

/* ---- the process -------------------------------------------------------------------------- */
__attribute__((noreturn)) void ExitProcess(UINT code);
HMODULE GetModuleHandleW(LPCWSTR name);
HMODULE GetModuleHandleA(LPCSTR name);
USHORT CaptureStackBackTrace(ULONG skip, ULONG count, PVOID *frames, PULONG hash);
void OutputDebugStringA(LPCSTR text);
BOOL IsDebuggerPresent(void);   /* (a tracer is attached: /proc/self/status; macOS: P_TRACED) */
#ifdef __APPLE__
/* macOS (runtime/macos/platform.c): a thread's frame-pointer chain from its registers (pc
 * first, then each return address; lr when the innermost function has not saved it yet), read
 * without ever faulting - for a stopped thread, a fault's context or a fiber's stack alike;
 * another thread's, stopped for it (by its thread id; its pc and lr too, when asked; 0 frames
 * if it could not be stopped); and the program's own path (resolved). */
int rt_fiber_stack(void **base, void **limit);   /* (macos/fiber.c: the running fiber's stack; 0: no fiber) */
extern int (*rt_cold_fault)(void *address);      /* (macos/memory.c: a write to a watched area's read-only page; 1: let go) */
extern int rt_query_exact;                       /* (macos/memory.c: VirtualQuery as Windows answers for a watched area) */
int rt_futex_wait(volatile int *addr, int value, DWORD ms);
void rt_futex_wake(volatile int *addr, int all);
int rt_frame_walk(uint64_t pc, uint64_t lr, uint64_t fp, void **frames, int max);
int rt_thread_frames(unsigned thread_id, void **frames, int max, uint64_t *pc, uint64_t *lr);
const char *rt_exe_path(void);
#endif
/* ---- context, the TEB, and exceptions -------------------------------------------------------- */
/* The x64 CONTEXT the rollback (hle_rb_state.c) and the host's fault report use: the general-
 * purpose registers, the instruction pointer, the control registers and the floating-point control
 * word, with the segments. Only the fields the runtime touches, not the whole 0x480-byte Windows
 * structure. The offsets are the real ones (ReactOS's _AMD64_CONTEXT): P1Home..P6Home at 0x00,
 * ContextFlags 0x30, MxCsr 0x34, SegCs..SegSs 0x38-0x42, EFlags 0x44, six Dr fields 0x48-0x70
 * (Dr4/Dr5 skipped), Rax 0x78 .. R15 0xF0, Rip 0xF8. */
typedef struct CONTEXT {
    ULONGLONG P1Home, P2Home, P3Home, P4Home, P5Home, P6Home;   /* 0x00-0x28 */
    DWORD ContextFlags;                                          /* 0x30 */
    DWORD MxCsr;                                                 /* 0x34 */
    WORD SegCs, SegDs, SegEs, SegFs, SegGs, SegSs;               /* 0x38-0x42 */
    DWORD EFlags;                                                /* 0x44 */
    ULONGLONG Dr0, Dr1, Dr2, Dr3, Dr6, Dr7;                      /* 0x48-0x70 */
    ULONGLONG Rax, Rcx, Rdx, Rbx, Rsp, Rbp, Rsi, Rdi;            /* 0x78-0xB0 */
    ULONGLONG R8, R9, R10, R11, R12, R13, R14, R15;              /* 0xB8-0xF0 */
    ULONGLONG Rip;                                               /* 0xF8 */
#if defined(__APPLE__) && defined(__aarch64__)   /* (macos/fiber_arm64.S: Rsp is sp, Rip the pc, Rdi x0) */
    ULONGLONG X19to30[12];                                       /* 0x100: x19 .. x30 */
    double D8to15[8];                                            /* 0x160: d8 .. d15 */
    ULONGLONG Fpcr, Fpsr;                                        /* 0x1A0, 0x1A8 */
#endif
} CONTEXT, *PCONTEXT;

#define CONTEXT_CONTROL         0x00000001
#define CONTEXT_INTEGER         0x00000002
#define CONTEXT_SEGMENTS        0x00000004
#define CONTEXT_DEBUG_REGISTERS 0x00000008
#define CONTEXT_FPU_STATE       0x00000010
#define CONTEXT_ALL             0x0000003F
#define CONTEXT_FULL            0x00100007   /* (what the runtime asks RtlCaptureContext for) */

/* An exception's record and the pair a vectored handler gets. */
typedef struct _EXCEPTION_RECORD {
    DWORD ExceptionCode;
    DWORD ExceptionFlags;
    struct _EXCEPTION_RECORD *ExceptionRecord;
    LPVOID ExceptionAddress;
    DWORD NumberParameters;
    ULONG_PTR ExceptionInformation[15];
} EXCEPTION_RECORD, *PEXCEPTION_RECORD, *LPEXCEPTION_RECORD;

typedef struct _EXCEPTION_POINTERS {
    EXCEPTION_RECORD *ExceptionRecord;
    CONTEXT *ContextRecord;
} EXCEPTION_POINTERS, *PEXCEPTION_POINTERS;

#define EXCEPTION_ACCESS_VIOLATION      0xC0000005
#define EXCEPTION_IN_PAGE_ERROR         0xC0000006
#define EXCEPTION_ILLEGAL_INSTRUCTION   0xC000001D
#define EXCEPTION_INT_DIVIDE_BY_ZERO    0xC0000094
#define EXCEPTION_STACK_OVERFLOW        0xC00000FD
#define EXCEPTION_SINGLE_STEP           0x80000004
#define EXCEPTION_CONTINUE_SEARCH       0
#define EXCEPTION_CONTINUE_EXECUTION    -1
#define EXCEPTION_EXECUTE_HANDLER       1

/* The thread environment block: where this thread's stack starts (StackBase), as the rollback's
 * stack_base() and gpu_vk_landing.c read it. NtCurrentTeb() returns it for the calling thread. */
typedef struct _NT_TIB {
    struct _NT_TIB *ExceptionList;   /* 0x00 */
    LPVOID StackBase;                /* 0x08 */
    LPVOID StackLimit;               /* 0x10 */
    LPVOID SubSystemTib;             /* 0x18 */
    union { LPVOID FiberData; ULONG Version; } u;   /* 0x20 */
    LPVOID ArbitraryUserPointer;     /* 0x28 */
    struct _NT_TIB *Self;            /* 0x30 */
} NT_TIB, *PNT_TIB;
void *NtCurrentTeb(void);

/* A context's saved registers, as RtlCaptureContext fills them and RtlRestoreContext resumes
 * from. Every call site passes NULL for the record. */
void RtlCaptureContext(CONTEXT *ctx);
void RtlRestoreContext(CONTEXT *ctx, EXCEPTION_RECORD *record);
BOOL GetThreadContext(HANDLE thread, CONTEXT *ctx);

/* The processors a thread / the process is pinned to (hle_rb_core.c rb_pin). */
DWORD_PTR SetThreadAffinityMask(HANDLE thread, DWORD_PTR mask);
BOOL GetProcessAffinityMask(HANDLE process, DWORD_PTR *process_affinity_mask, DWORD_PTR *system_affinity_mask);

/* Vectored exception handlers (hle_rb_state.c sm_fault and gpu_vk.c gone_filter, for the
 * shared-memory alias and the gone-page reports). */
typedef LONG (CALLBACK *PVEH_FILTER)(EXCEPTION_POINTERS *);
PVOID AddVectoredExceptionHandler(ULONG first, PVEH_FILTER handler);
BOOL RemoveVectoredExceptionHandler(PVOID handle);

/* ---- message boxes ------------------------------------------------------------------------------ */
/* No window system here: they go to stderr (hle_rb_core.c's net_gone_box, hle_env.c's error
 * dialog) and answer OK. */
#define MB_OK                0x00000000
#define MB_ICONWARNING       0x00000030
#define MB_ICONERROR         0x00000010
#define MB_ICONINFORMATION   0x00000040
#define MB_ICONQUESTION      0x00000020
#define MB_SETFOREGROUND     0x00010000
#define MB_TOPMOST           0x00040000
#define IDOK                 1
#define IDCANCEL             2
int MessageBoxA(HWND owner, LPCSTR text, LPCSTR caption, UINT type);
int MessageBoxW(HWND owner, PCWSTR text, PCWSTR caption, UINT type);
/* The game window's keyboard and focus, from the window system (runtime/linux/window.c;
 * macOS: runtime/macos/window.m). */
#define VK_BACK 0x08
#define VK_TAB 0x09
#define VK_RETURN 0x0D
#define VK_SHIFT 0x10
#define VK_CONTROL 0x11
#define VK_MENU 0x12
#define VK_ESCAPE 0x1B
#define VK_SPACE 0x20
#define VK_LEFT 0x25
#define VK_UP 0x26
#define VK_RIGHT 0x27
#define VK_DOWN 0x28
#define VK_F1 0x70
#define VK_F6 0x75
#define VK_F7 0x76
#define VK_F8 0x77
SHORT GetAsyncKeyState(int vk);
HWND GetForegroundWindow(void);

#ifdef __cplusplus
}
#endif
