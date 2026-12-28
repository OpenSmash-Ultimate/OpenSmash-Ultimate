/* The rendering back end: Vulkan, in development (docs/TECHNICAL.md, "A second back end: Vulkan").
 *
 * A second implementation of gpu_backend.h beside gpu_d3d11.c, chosen at the first GPU work when
 * display.ini's renderer = vulkan (gpu_backend.c); if it cannot start, Direct3D 11 draws. As in
 * gpu_d3d11.c the game's render targets live on the host GPU, each a Vulkan image keyed by the guest
 * address the console would have rendered into, made the render scale's times the game's size; when
 * the display shows one, it is drawn into the window (16:9, centred) and presented.
 *
 * What it draws (the plan's steps 4 to 6): the clears, the 2D engine's blits, the draws (see "draws":
 * the same shaders, parameters and state as gpu_d3d11.c's, in dynamic renderings), compute launches
 * (their results kept on the GPU: "resident regions"), and the frames shown - swap chain on the game's
 * window, pacing (clock: mailbox; vrr and SSBU_SPEED: immediate; display: the monitor's refreshes
 * through DXGI, as Direct3D 11 waits for them), the window's size and F11, frames queued as
 * display.ini's latency says, SSBU_CAPTURE and F3 pictures. The overlay and the settings menu are not
 * drawn (step 7); masked clears are counted, not drawn.
 *
 * Every image is kept in the GENERAL layout and every operation outside a rendering is followed by a
 * full memory barrier, as is the end of each rendering: simple and correct, to be narrowed later. The
 * work of a frame is one command buffer, submitted at the present. Every entry point takes the back
 * end's lock, as gpu_d3d11.c's do; shaders and pipelines are made by threads of their own (the makers). */
#define _CRT_SECURE_NO_WARNINGS
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "gpu_vk.h"

#if defined(SSBU_HAVE_VULKAN) && (defined(_WIN32) || defined(__linux__))
#define COBJMACROS
#ifdef _WIN32
#include <dxgi.h>
#define DIR_SEP '\\'
#define DIR_SEP_S "\\"
#else
#include "linux/include/vk_compat.h"
#include <errno.h>
#include <fcntl.h>
#ifdef __GLIBC__
#include <malloc.h>
#endif
#include <poll.h>
#include <signal.h>
#include <spawn.h>
#include <sys/file.h>
#include <sys/mman.h>
#ifdef __linux__
#include <sys/prctl.h>
#endif
#include <sys/stat.h>
#include <sys/wait.h>
#define DIR_SEP '/'
#define DIR_SEP_S "/"
#endif

#include "display.h"
#include "gpu_aspect.h"
#include "gpu_backend.h"
#include "gpu_nvcache.h"
#include "gpu_shader.h"
#include "gpu_shader_cache.h"
#include "gpu_shader_info.h"
#include "gpu_spirv.h"
#include "gpu_texture.h"
#include "gpu_texture_keep.h"
#include "gpu_vk_leftovers.h"
#include "gpu_vulkan.h"
#include "gpu_watch.h"
#include "gpu_window.h"
#include "cpu_count.h"
#include "debug_profile.h"
#include "gpu_menu.h"
#include "gpu_overlay.h"
#include "net.h"
#include "pad.h"
#include "perf_fight.h"

#define VK_NO_PROTOTYPES
#ifdef _WIN32
#define VK_USE_PLATFORM_WIN32_KHR
#endif
#include <vulkan/vulkan.h>

extern u64 gfx_stat_clears, gfx_stat_presented, gfx_stat_blits;   /* (gpu_d3d11.c's counters, printed by host.c: either back end counts) */

/* ---- the Vulkan functions used ------------------------------------------------------------ */
#ifdef _WIN32
#define X_WIN32(X) X(CreateWin32SurfaceKHR)
#else
#define X_WIN32(X)
#endif
#define VK_INSTANCE_FUNCS(X) X(DestroyInstance) X(EnumeratePhysicalDevices) X(GetPhysicalDeviceProperties) \
    X(GetPhysicalDeviceFeatures) X(GetPhysicalDeviceQueueFamilyProperties) X(GetPhysicalDeviceMemoryProperties) \
    X(GetPhysicalDeviceFormatProperties) X(EnumerateDeviceExtensionProperties) X(CreateDevice) X(GetDeviceProcAddr) \
    X_WIN32(X) X(DestroySurfaceKHR) X(GetPhysicalDeviceSurfaceSupportKHR) \
    X(GetPhysicalDeviceSurfaceCapabilitiesKHR) X(GetPhysicalDeviceSurfaceFormatsKHR) X(GetPhysicalDeviceSurfacePresentModesKHR) \
    X(GetPhysicalDeviceFeatures2)
#define VK_DEVICE_FUNCS(X) X(GetDeviceQueue) X(DeviceWaitIdle) X(QueueSubmit) X(QueueWaitIdle) \
    X(CreateCommandPool) X(AllocateCommandBuffers) X(BeginCommandBuffer) X(EndCommandBuffer) X(ResetCommandBuffer) \
    X(CreateFence) X(WaitForFences) X(ResetFences) X(CreateSemaphore) X(DestroySemaphore) \
    X(CreateImage) X(DestroyImage) X(GetImageMemoryRequirements) X(BindImageMemory) \
    X(CreateBuffer) X(DestroyBuffer) X(GetBufferMemoryRequirements) X(BindBufferMemory) \
    X(AllocateMemory) X(FreeMemory) X(MapMemory) X(UnmapMemory) \
    X(CmdPipelineBarrier) X(CmdClearColorImage) X(CmdClearDepthStencilImage) X(CmdBlitImage) X(CmdCopyImage) X(CmdCopyImageToBuffer) \
    X(CreateSwapchainKHR) X(DestroySwapchainKHR) X(GetSwapchainImagesKHR) X(AcquireNextImageKHR) X(QueuePresentKHR) \
    X(CreateImageView) X(DestroyImageView) X(CreateBufferView) X(DestroyBufferView) X(CreateSampler) X(CreateShaderModule) \
    X(DestroyShaderModule) X(CreateGraphicsPipelines) X(CreatePipelineCache) X(CreateDescriptorSetLayout) X(CreatePipelineLayout) \
    X(CreateDescriptorPool) X(ResetDescriptorPool) X(AllocateDescriptorSets) X(UpdateDescriptorSets) X(CmdBindPipeline) \
    X(CmdBindDescriptorSets) X(CmdBindIndexBuffer) X(CmdDraw) X(CmdDrawIndexed) X(CmdSetViewport) X(CmdSetScissor) \
    X(CmdSetBlendConstants) X(CmdSetStencilReference) X(CmdSetStencilCompareMask) X(CmdSetStencilWriteMask) \
    X(CmdCopyBufferToImage) X(CmdBeginRenderingKHR) X(CmdEndRenderingKHR) X(GetPipelineCacheData) X(MergePipelineCaches) \
    X(CreateComputePipelines) X(CmdDispatch) X(CmdCopyBuffer) X(CreateDescriptorUpdateTemplate) X(UpdateDescriptorSetWithTemplate) \
    X(DestroyDevice) X(DestroyCommandPool) X(DestroyFence) X(DestroySampler) X(DestroyPipelineCache) X(DestroyPipelineLayout) X(DestroyPipeline) \
    X(DestroyDescriptorSetLayout) X(CreateQueryPool) X(DestroyQueryPool) X(CmdResetQueryPool) X(CmdWriteTimestamp) X(GetQueryPoolResults)
#define DECLARE(name) static PFN_vk##name vk##name;
VK_INSTANCE_FUNCS(DECLARE)
VK_DEVICE_FUNCS(DECLARE)
#undef DECLARE
#ifdef __linux__
static PFN_vkCmdSetVertexInputEXT vkCmdSetVertexInputEXT;
static PFN_vkCmdBindVertexBuffers2EXT vkCmdBindVertexBuffers2EXT;
/* VERTEX INPUT (Linux with NVIDIA's driver; SSBU_VK_VERTEX_INPUT=0 / 1 decides by hand): the card fetches the vertices, not the programs. The fetch in the program's
 * own code (gpu_shader.c VERTEX_FETCH_WORDS, once for each attribute) is half of what NVIDIA's compiler spends on a vertex
 * program: the menus' 1,117 pipelines took 31.5 s on four cores with it, 15.7 without. The formats go with the draw
 * (VK_EXT_vertex_input_dynamic_state: no more pipelines than before), and the programs read an attribute's bits whatever
 * its format says they are (VK_EXT_legacy_vertex_attributes). */
static int vertex_input;
#define VERTEX_USAGE (vertex_input ? VK_BUFFER_USAGE_VERTEX_BUFFER_BIT : 0)
/* What each buffer view is of: the streams are found as views, and bound as buffers. */
typedef struct ViewOf { VkBufferView view; VkBuffer buf; VkDeviceSize off, size; u32 next; } ViewOf;
static ViewOf *view_ofs;   /* [0] unused; chains from view_heads, the free ones from view_free */
static u32 view_heads[1 << 14], view_free, nview_ofs, view_cap;
static u32 view_slot(VkBufferView v) { return (u32)((u64)(uintptr_t)v * 0x9E3779B97F4A7C15ull >> 50); }
static VkResult view_make(VkDevice d, const VkBufferViewCreateInfo *ci, const VkAllocationCallbacks *a, VkBufferView *v) {
    VkResult r = vkCreateBufferView(d, ci, a, v);
    if (!vertex_input || r != VK_SUCCESS) return r;
    u32 i = view_free;
    if (i) view_free = view_ofs[i].next;
    else {
        if (nview_ofs + 1 >= view_cap) {
            ViewOf *more = realloc(view_ofs, sizeof *more * (view_cap * 2 + 4096));
            if (!more) return r;   /* (not known: its stream reads as zeros) */
            view_ofs = more;
            view_cap = view_cap * 2 + 4096;
        }
        i = ++nview_ofs;
    }
    u32 h = view_slot(*v);
    view_ofs[i] = (ViewOf){*v, ci->buffer, ci->offset, ci->range, view_heads[h]};
    view_heads[h] = i;
    return r;
}
static void view_unmake(VkDevice d, VkBufferView v, const VkAllocationCallbacks *a) {
    if (vertex_input && v)
        for (u32 *at = &view_heads[view_slot(v)]; *at; at = &view_ofs[*at].next) {
            u32 i = *at;
            if (view_ofs[i].view != v) continue;
            *at = view_ofs[i].next;
            view_ofs[i].next = view_free;
            view_free = i;
            break;
        }
    vkDestroyBufferView(d, v, a);
}
static const ViewOf *view_of(VkBufferView v) {
    for (u32 i = v ? view_heads[view_slot(v)] : 0; i; i = view_ofs[i].next) if (view_ofs[i].view == v) return &view_ofs[i];
    return NULL;
}
#define vkCreateBufferView(d, ci, a, v) view_make(d, ci, a, v)
#define vkDestroyBufferView(d, v, a) view_unmake(d, v, a)
#else
#define VERTEX_USAGE 0
#endif
static PFN_vkCreateInstance vkCreateInstance_;

static VkInstance instance;
static VkPhysicalDevice physical;
static VkPhysicalDeviceMemoryProperties memory_props;
static VkDevice device;
static VkQueue queue;
static uint32_t queue_family;
static VkSurfaceKHR vk_surface;
static HWND window;
static CRITICAL_SECTION lock;
static volatile DWORD last_enter_thread;
static char card[300];

/* ---- device memory: images share big chunks of it (drivers allow few allocations: 4,096) ------- */
/* (never a protected type, nor AMD's device-coherent / uncached ones: those need features this device is not given,
 * and AMD's drivers list them beside the plain ones) */
#define MEMORY_TYPE_NEVER (VK_MEMORY_PROPERTY_PROTECTED_BIT | 0x40u /* DEVICE_COHERENT_BIT_AMD */ | 0x80u /* DEVICE_UNCACHED_BIT_AMD */)
static int memory_type_but(uint32_t bits, VkMemoryPropertyFlags want, VkMemoryPropertyFlags avoid) {
    for (uint32_t i = 0; i < memory_props.memoryTypeCount; i++) {
        VkMemoryPropertyFlags f = memory_props.memoryTypes[i].propertyFlags;
        if ((bits >> i & 1) && (f & want) == want && !(f & (avoid | MEMORY_TYPE_NEVER))) return (int)i;
    }
    return -1;
}
static int memory_type(uint32_t bits, VkMemoryPropertyFlags want) { return memory_type_but(bits, want, 0); }

#define CHUNK_SIZE (64ull << 20)
typedef struct Range { VkDeviceSize off, size; } Range;
typedef struct Chunk { VkDeviceMemory mem; uint32_t type; Range *free; u32 nfree, cap; u8 *map; } Chunk;   /* (free: sorted by offset) */
static Chunk chunks[512];
static u32 nchunks;
typedef struct Alloc { VkDeviceMemory mem; VkDeviceSize off, size; int chunk; u8 *ptr; } Alloc;   /* (chunk -1: memory of its own; ptr: where the CPU sees it, if it can) */
extern u64 gfx_stat_card_bytes;   /* (this renderer's allocations: debug_perf_session.c, the fight's line) */
static VkDeviceSize granularity = 1024;   /* (buffers and images share chunks: bufferImageGranularity) */

static int range_insert(Chunk *c, u32 at, Range r) {
    if (c->nfree == c->cap) {
        u32 cap = c->cap * 2 + 16;
        Range *n = realloc(c->free, sizeof *n * cap);
        if (!n) return 0;
        c->free = n;
        c->cap = cap;
    }
    memmove(&c->free[at + 1], &c->free[at], sizeof *c->free * (c->nfree - at));
    c->free[at] = r;
    c->nfree++;
    return 1;
}

static int chunk_take(Chunk *c, VkDeviceSize size, VkDeviceSize align, VkDeviceSize *off) {
    if (!align) align = 1;
    for (u32 i = 0; i < c->nfree; i++) {
        Range r = c->free[i];
        VkDeviceSize start = (r.off + align - 1) / align * align, end = start + size, rend = r.off + r.size;
        if (end > rend) continue;
        if (start > r.off) {   /* (the alignment's gap stays free) */
            if (end < rend && !range_insert(c, i + 1, (Range){end, rend - end})) return 0;
            c->free[i].size = start - r.off;
        } else if (end < rend) c->free[i] = (Range){end, rend - end};
        else { memmove(&c->free[i], &c->free[i + 1], sizeof *c->free * (c->nfree - i - 1)); c->nfree--; }
        *off = start;
        return 1;
    }
    return 0;
}

static void chunk_give(Chunk *c, VkDeviceSize off, VkDeviceSize size) {
    u32 i = 0;
    while (i < c->nfree && c->free[i].off < off) i++;
    if (i > 0 && c->free[i - 1].off + c->free[i - 1].size == off) {
        c->free[i - 1].size += size;
        if (i < c->nfree && c->free[i - 1].off + c->free[i - 1].size == c->free[i].off) {
            c->free[i - 1].size += c->free[i].size;
            memmove(&c->free[i], &c->free[i + 1], sizeof *c->free * (c->nfree - i - 1));
            c->nfree--;
        }
        return;
    }
    if (i < c->nfree && off + size == c->free[i].off) { c->free[i].off = off; c->free[i].size += size; return; }
    range_insert(c, i, (Range){off, size});
}

static u64 vk_allocs;   /* (vkAllocateMemory calls: SSBU_VK_GPU_TIME's lines) */
static int chunk_empty(const Chunk *c) { return c->mem && c->nfree == 1 && c->free[0].size == CHUNK_SIZE; }
/* One empty chunk is kept ready while a match is under way (each frame's end, the drawing thread): the driver takes 9-10 ms to give one
 * (RX 6800 XT), and the drawing thread asked for it in the middle of a fight's frame, twice in the first minute of a match. It is
 * asked for on a thread of its own, and put among the others here, or by dev_alloc_in when a frame needs it sooner. The driver has none
 * to give: no more are asked for ahead. SSBU_VK_SPARE=0: none is kept ready, as before. */
static volatile LONG spare_state;   /* (0: none; 1: being made; 2: made; 3: none to be had) */
static int spare_type = -1;         /* (the images' memory type) */
static Chunk spare;
static int spare_on(void) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_VK_SPARE"); on = !(e && *e == '0'); }
    return on;
}
static DWORD WINAPI chunk_spare_make(void *unused) {
    (void)unused;
    VkMemoryAllocateInfo mai = {VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, NULL, CHUNK_SIZE, spare.type};
    int got = vkAllocateMemory(device, &mai, NULL, &spare.mem) == VK_SUCCESS;
    if (got && (memory_props.memoryTypes[spare.type].propertyFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) &&
        vkMapMemory(device, spare.mem, 0, VK_WHOLE_SIZE, 0, (void **)&spare.map) != VK_SUCCESS) {
        vkFreeMemory(device, spare.mem, NULL);   /* (memory the CPU writes could be taken from it: kept_cb) */
        got = 0;
    }
    InterlockedExchange(&spare_state, got ? 2 : 3);
    return 0;
}
static Chunk *chunk_spare_take(void) {   /* (state 2, the drawing thread: the one made put among the others, or NULL) */
    u32 at = 0;
    while (at < nchunks && chunks[at].mem) at++;
    if (at == sizeof chunks / sizeof *chunks) return NULL;
    Chunk *c = &chunks[at];
    c->mem = spare.mem; c->type = spare.type; c->map = spare.map; c->nfree = 0;
    if (!range_insert(c, 0, (Range){0, CHUNK_SIZE})) { c->mem = VK_NULL_HANDLE; c->type = ~0u; c->map = NULL; return NULL; }
    if (at == nchunks) nchunks++;
    vk_allocs++;
    gfx_stat_card_bytes += CHUNK_SIZE;
    InterlockedExchange(&spare_state, 0);
    return c;
}
static void chunk_spare(void) {
    if (!spare_on() || spare_type < 0 || spare_state == 1 || spare_state == 3) return;
    if (spare_state == 2) { chunk_spare_take(); return; }
    for (u32 i = 0; i < nchunks; i++)
        if (chunks[i].type == (uint32_t)spare_type && chunk_empty(&chunks[i])) return;
    spare = (Chunk){.type = (uint32_t)spare_type};
    InterlockedExchange(&spare_state, 1);
    HANDLE t = CreateThread(NULL, 0, chunk_spare_make, NULL, 0, NULL);
    if (t) CloseHandle(t);
    else InterlockedExchange(&spare_state, 0);
}
/* Memory for an image or buffer: device local where there is some; host: memory the CPU writes (a->ptr). */
static int dev_alloc_type(const VkMemoryRequirements *mr, Alloc *a, int host, int type);
static int dev_alloc_in(const VkMemoryRequirements *mr, Alloc *a, int host) {
    VkMemoryPropertyFlags want = host ? VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT : VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT;
    int type = memory_type(mr->memoryTypeBits, want);
    if (type < 0 && !host) type = memory_type(mr->memoryTypeBits, 0);
    return dev_alloc_type(mr, a, host, type);
}
/* (the same in memory type `type`; host: the CPU must see it) */
static int dev_alloc_type(const VkMemoryRequirements *mr, Alloc *a, int host, int type) {
    memset(a, 0, sizeof *a);
    if (type < 0) return 0;
    int mappable = (memory_props.memoryTypes[type].propertyFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) != 0;
    VkDeviceSize align = mr->alignment > granularity ? mr->alignment : granularity;
    a->size = mr->size;
    if (mr->size > CHUNK_SIZE / 4) {   /* big ones: their own */
        VkMemoryAllocateInfo mai = {VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, NULL, mr->size, (uint32_t)type};
        vk_allocs++;
        if (vkAllocateMemory(device, &mai, NULL, &a->mem) != VK_SUCCESS) { a->mem = VK_NULL_HANDLE; return 0; }
        if (mappable && vkMapMemory(device, a->mem, 0, VK_WHOLE_SIZE, 0, (void **)&a->ptr) != VK_SUCCESS) a->ptr = NULL;
        if (host && !a->ptr) { vkFreeMemory(device, a->mem, NULL); a->mem = VK_NULL_HANDLE; return 0; }
        a->chunk = -1;
        gfx_stat_card_bytes += mr->size;
        return 1;
    }
    for (u32 i = 0; i < nchunks; i++)
        if (chunks[i].type == (uint32_t)type && chunk_take(&chunks[i], mr->size, align, &a->off)) {
            a->mem = chunks[i].mem;
            a->chunk = (int)i;
            a->ptr = chunks[i].map ? chunks[i].map + a->off : NULL;
            return 1;
        }
    if (!host) spare_type = type;
    if (spare_state == 2 && spare.type == (uint32_t)type) {   /* (one just made, not put in yet) */
        Chunk *s = chunk_spare_take();
        if (s && chunk_take(s, mr->size, align, &a->off)) {
            a->mem = s->mem;
            a->chunk = (int)(s - chunks);
            a->ptr = s->map ? s->map + a->off : NULL;
            return 1;
        }
    }
    u32 at = 0;
    while (at < nchunks && chunks[at].mem) at++;   /* (a place chunks_give_back emptied, else a new one) */
    if (at == sizeof chunks / sizeof *chunks) return 0;
    Chunk *c = &chunks[at];
    VkMemoryAllocateInfo mai = {VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, NULL, CHUNK_SIZE, (uint32_t)type};
    vk_allocs++;
    if (vkAllocateMemory(device, &mai, NULL, &c->mem) != VK_SUCCESS) { c->mem = VK_NULL_HANDLE; return 0; }
    c->type = (uint32_t)type;
    c->nfree = 0;
    c->map = NULL;
    if (mappable && vkMapMemory(device, c->mem, 0, VK_WHOLE_SIZE, 0, (void **)&c->map) != VK_SUCCESS) c->map = NULL;
    if ((host && !c->map) || !range_insert(c, 0, (Range){0, CHUNK_SIZE}) || !chunk_take(c, mr->size, align, &a->off)) {
        vkFreeMemory(device, c->mem, NULL);
        c->mem = VK_NULL_HANDLE; c->type = ~0u; c->nfree = 0; c->map = NULL;
        return 0;
    }
    gfx_stat_card_bytes += CHUNK_SIZE;
    a->mem = c->mem;
    a->chunk = (int)at;
    if (at == nchunks) nchunks++;
    a->ptr = c->map ? c->map + a->off : NULL;
    return 1;
}
static int dev_alloc(const VkMemoryRequirements *mr, Alloc *a) { return dev_alloc_in(mr, a, 0); }

static void dev_free(Alloc *a) {
    if (!a->mem) return;
    if (a->chunk < 0) { vkFreeMemory(device, a->mem, NULL); gfx_stat_card_bytes -= a->size; }
    else chunk_give(&chunks[a->chunk], a->off, a->size);
    memset(a, 0, sizeof *a);
}

/* A chunk with nothing left in it goes back to the driver: one a call, and one empty one stays for what comes next; while a match is
 * under way one of each memory type, as its fight takes from both (images: chunk_spare; constant buffers the CPU writes: kept_cb). Its
 * place in chunks[] stays too (an Alloc names its chunk by it). What was in it was let go of by the graves, so the GPU
 * is done with all of it. Called by textures_give_back alone: in menus and loading. */
static u64 vk_stat_chunks_back;
static int match_under_way(void);
static void chunks_give_back(void) {
    int empty = -1, each = spare_on() && match_under_way();
    u32 kept = 0;
    for (u32 i = 0; i < nchunks; i++)
        if (chunk_empty(&chunks[i])) {
            u32 bit = each ? 1u << chunks[i].type : 1;
            if (kept & bit) empty = (int)i;
            kept |= bit;
        }
    if (empty < 0) return;
    Chunk *c = &chunks[empty];
    vkFreeMemory(device, c->mem, NULL);
    c->mem = VK_NULL_HANDLE; c->type = ~0u; c->nfree = 0; c->map = NULL;
    gfx_stat_card_bytes -= CHUNK_SIZE;
    vk_stat_chunks_back++;
}

/* An image in device memory, in the GENERAL layout once the command buffer runs (from `c`). */
static VkImage make_image(const VkImageCreateInfo *ici, Alloc *a) {
    VkImage image;
    if (vkCreateImage(device, ici, NULL, &image) != VK_SUCCESS) return VK_NULL_HANDLE;
    VkMemoryRequirements mr;
    vkGetImageMemoryRequirements(device, image, &mr);
    if (!dev_alloc(&mr, a) || vkBindImageMemory(device, image, a->mem, a->off) != VK_SUCCESS) {
        dev_free(a);
        vkDestroyImage(device, image, NULL);
        return VK_NULL_HANDLE;
    }
    return image;
}

/* ---- frames: command buffers in flight ------------------------------------------------------ */
/* Each frame has its own upload memory (blocks the CPU writes: buffers, indices, texture data, per-draw
 * parameters), its buffer views and descriptor sets: all of it taken again once the GPU is done with
 * the frame. */
#define GPU_FRAMES 3            /* (the drawing's frames in flight at most: display.ini's latency) */
#define PRES0 GPU_FRAMES        /* (motion replay's present lane: frames of its own for the pictures shown, PRES0 on) */
#define NPRES 3
#define MAX_FRAMES (GPU_FRAMES + NPRES)
#define RP_MAX 7                /* (motion replay: pictures between two of the game's at most - 360 a second, 5) */
#define BLOCK_SIZE (32ull << 20)
#define MAX_BLOCKS 64
#define MAX_POOLS 64
typedef struct Grave { VkImage image; VkBuffer buffer; VkImageView view; Alloc alloc; VkBufferView bview; } Grave;
typedef struct Block { VkBuffer buf; VkDeviceMemory mem; u8 *map; VkDeviceSize size, used; u64 last; int fought; } Block;   /* (last, fought: blocks_give_back) */
typedef struct Frame {
    VkCommandBuffer cmd;
    VkFence done;
    VkSemaphore acquired;
    int recording, submitted;
    Grave *graves;   /* released once this frame's work is done */
    u32 ngraves, graves_cap;
    Block blocks[MAX_BLOCKS];
    u32 nblocks;
    VkBufferView *views;   /* (made for this frame's buffers) */
    u32 nviews, views_cap;
    VkDescriptorPool pools[MAX_POOLS];
    u32 npools, pool_at;
    u64 serial;   /* (frames begun before it, and it) */
    u64 submitted_ns;   /* (when it went to the driver: for a lost device's report) */
    /* (motion replay: the picture's work run again for the refreshes between - its moving buffers' bytes for each, and its
     * copies; gpu_vk.c's "motion replay" below) */
    struct RpPatch *patches;
    u32 npatches, patches_cap;
    VkCommandBuffer rp_cb[2 * RP_MAX + 1];   /* ([k] picture k copied, 0 the game's own; [RP_MAX + k] picture k's bytes put in) */
    int rp_n, rp_next, rp_m, rp_fence;       /* (pictures between ready; the next to run; refreshes a 60 Hz frame when begun; the
                                              * slot's fence still to go with the last of them) */
    u64 rp_mark;                             /* (the picture's: ipc_vi.c's mark of its submissions) */
} Frame;
static Frame frames[MAX_FRAMES];
static u32 nframes = 2, frame_at;
static u64 frame_serial;
/* Motion replay's two lanes (2026-12-22): while it is on, the drawing's frames (0 to nframes) hold one picture each - its
 * work submitted when it ends (vk_replay_end) and run again from there - and the pictures shown are drawn into frames of
 * their own (PRES0 on: vk_present_), which no longer end the drawing's. */
static int lanes;
static int in_present_lane;   /* (vk_present_ in the present lane now: frame_at is one of its frames) */
static u32 gpu_at_saved;      /* (the drawing's frame meanwhile) */
static u32 pres_at = PRES0;
static u64 pres_serial = 1ull << 62;   /* (the present lane's frames' serials: never one of the drawing's - launch_cb counts those) */
static int rp_cut;            /* (the picture being drawn was submitted in parts - flush_wait: not run again) */
extern volatile LONG rt_refresh_mult;   /* (kernel.c) */
static u32 slot_next(u32 at) { return at >= PRES0 ? PRES0 + (at - PRES0 + 1) % NPRES : (at + 1) % nframes; }
static void rp_flush(Frame *f);
static void rp_flush_older(const Frame *cur);
/* (motion replay's copies: RSETS sets of the game's picture and its pictures between, in turn - vk_replay_end, below) */
#define RSETS 5
#define RP_TOKEN(set, k) (0x7FF0000000000000ull + (u64)(set) * 16 + (u64)(k))   /* (a copy's surface: an address no guest memory has) */
static u64 rs_mark[RSETS];
static int rs_n[RSETS];
static u32 rs_slot[RSETS], rs_at, rs_showing = ~0u;
static VkCommandPool pool;

static u64 vk_stat_draws, vk_stat_drawn, vk_stat_skip_shader, vk_stat_skip_target, vk_stat_skip_topology, vk_stat_skip_other;
static u64 vk_stat_dispatches, vk_stat_dispatched, vk_stat_clears_skipped, vk_stat_blits_skipped, vk_stat_presents_skipped;
static u64 vk_stat_local_blocks, vk_ns_draw, vk_ns_dispatch, vk_ns_wait, vk_ns_present;
static u64 vk_stat_pipelines, vk_stat_shaders, vk_stat_shader_failures, vk_stat_textures, vk_stat_upload_bytes, vk_stat_reused, vk_stat_passes;

static void slabs_rewind(u32 frame);
static void blocks_give_back(Frame *f);
static VkCommandBuffer cmd(void);
/* Something the GPU may still use, destroyed once the frame recording now is done. The frame is begun first: a
 * slot not yet begun frees its graves as it begins, after waiting for its own last work only, while the frames
 * after it may still use what was buried (the validation layer: buffers destroyed in use by command buffers). */
/* (the frame a thing let go now goes with: the drawing's - with motion replay a present's lane holds none, as a picture the
 * drawing runs again may still use it) */
static Frame *grave_frame(void) {
    u32 at = in_present_lane ? gpu_at_saved : frame_at;
    if (!frames[at].recording) {
        u32 was = frame_at;
        int pl = in_present_lane;
        frame_at = at; in_present_lane = 0;
        cmd();
        frame_at = was; in_present_lane = pl;
    }
    return &frames[at];
}
static void bury_grave(Grave g) {
    Frame *f = grave_frame();
    if (f->ngraves == f->graves_cap) {
        u32 cap = f->graves_cap * 2 + 32;
        Grave *n = realloc(f->graves, sizeof *n * cap);
        if (!n) return;   /* (leaked rather than freed while the GPU may use it) */
        f->graves = n;
        f->graves_cap = cap;
    }
    f->graves[f->ngraves++] = g;
}
static void bury_view(VkImageView v) { if (v) bury_grave((Grave){VK_NULL_HANDLE, VK_NULL_HANDLE, v, {0}}); }

/* "<shader cache>/vulkan_<vendor>_<device>.lost": this card lost its device under renderer = auto (a GPU hang: an RTX 5080's
 * NVIDIA driver did, 38 s into a match, while the fight's first effects were drawn), or its driver's compiler crashed the
 * process with no warm start running (one still running takes #430's cap instead: warm_crash_note). The next auto start
 * draws with Direct3D 11 on this card while the same driver is installed (the file holds its version): a new driver,
 * renderer = vulkan, or deleting the file tries Vulkan again (start_backend).
 * (0.6.4) On Windows a lost device changes nothing by itself any more: auto stays with Vulkan, and the file counts the losses
 * with this driver ("times <n>") and those within LOST_EARLY_S of the start ("early <n>", from 0 again after a later one). The
 * message offers Direct3D 11; on Intel's cards, where it draws a fight wrong (#81: red light over the
 * fighters, no damage numbers, no timer), only from the second early one on, with what is wrong with it. */
#define LOST_EARLY_S 300
static int lost_keeps;             /* (auto stays with Vulkan after a loss; SSBU_VK_LOST_KEEPS=0, a test: Direct3D 11 at the next start, as before) */
static int lost_intel;             /* (Direct3D 11 draws wrong on this card) */
static unsigned lost_times, lost_early;   /* (the losses so far: the file's, and this one once noted) */
static u64 lost_t0;                /* (when Vulkan started) */
static char lost_path[1100];
static int lost_auto;              /* (renderer = auto started Vulkan: a loss is written down) */
static uint32_t lost_driver;       /* (the driver's version, VkPhysicalDeviceProperties.driverVersion) */
static volatile LONG lost_noted, lost_written;
/* Win32 file calls only: also called from the crash handler's thread (warm_crash_note). A file cut short (the process
 * ended while it was written) reads as no driver, which start_backend takes as another one: Vulkan is tried again. */
static void lost_note(const char *what, int device) {   /* (device: a lost one, not a crash in the driver's compiler) */
    if (!lost_auto || !lost_path[0] || InterlockedExchange(&lost_noted, 1)) return;
    char text[400];
    int n;
    if (device && lost_keeps) {
        lost_early = rt_clock_ns() - lost_t0 < LOST_EARLY_S * 1000000000ull ? lost_early + 1 : 0;
        lost_times++;
        n = snprintf(text, sizeof text, "driver %u\n%s.\nearly %u\ntimes %u\nrenderer = auto stays with Vulkan on this card.\n", lost_driver, what, lost_early, lost_times);
    } else n = snprintf(text, sizeof text, "driver %u\n%s.\nrenderer = auto draws with Direct3D 11 on this card until its driver changes. "
                     "Delete this file, or set Renderer = vulkan (Esc > Settings > Display), to try Vulkan again.\n", lost_driver, what);
    HANDLE f = CreateFileA(lost_path, GENERIC_WRITE, 0, NULL, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (f == INVALID_HANDLE_VALUE) return;
    DWORD put = 0, len = (DWORD)(n > 0 ? (n < (int)sizeof text ? n : (int)sizeof text - 1) : 0);
    if (WriteFile(f, text, len, &put, NULL) && put == len) InterlockedExchange(&lost_written, 1);
    CloseHandle(f);
}

static void lost_report(const char *doing);   /* (with the reports, below) */
static void check(VkResult r, const char *doing) {
    if (r == VK_SUCCESS || r == VK_SUBOPTIMAL_KHR || r == VK_ERROR_OUT_OF_DATE_KHR) return;
    if (r == VK_ERROR_DEVICE_LOST) {
        lost_report(doing);
        lost_note("The graphics device was lost (VK_ERROR_DEVICE_LOST)", 1);
        if (lost_keeps && !lost_intel && lost_times >= 2)
            rt_fatal("the graphics device was lost while %s (Vulkan, VK_ERROR_DEVICE_LOST), %u times by now with this graphics driver. "
                     "A newer driver may cure it. Until then the game can draw with Direct3D 11: Esc > Settings > Display > Renderer = "
                     "direct3d11.", doing, lost_times);
        if (lost_keeps && !lost_intel && lost_auto)
            rt_fatal("the graphics device was lost while %s (Vulkan, VK_ERROR_DEVICE_LOST). Nothing can be drawn after that: start the game "
                     "again. If it happens again, a newer graphics driver may cure it, or draw with Direct3D 11: Esc > Settings > Display > "
                     "Renderer = direct3d11.", doing);
        if (lost_keeps && lost_intel && lost_early >= 2)
            rt_fatal("the graphics device was lost while %s (Vulkan, VK_ERROR_DEVICE_LOST), again within minutes of the start. "
                     "A newer driver from Intel may cure it. Until then the game can draw with Direct3D 11 (Esc > Settings > Display > Renderer = "
                     "direct3d11), but on Intel's cards that picture is wrong in a fight: red light over the fighters, no damage numbers, no timer.", doing);
        if (lost_keeps && lost_intel)
            rt_fatal("the graphics device was lost while %s (Vulkan, VK_ERROR_DEVICE_LOST). Nothing can be drawn after that: start the game "
                     "again. If it happens again, a newer driver from Intel may cure it.", doing);
        if (lost_written)   /* (another thread may still be writing it: then the plain message below) */
            rt_fatal("the graphics device was lost while %s (Vulkan, VK_ERROR_DEVICE_LOST). Nothing can be drawn after that: start the game "
                     "again. The next start draws with Direct3D 11 on this card (Esc > Settings > Display > Renderer = vulkan tries "
                     "Vulkan again; %s).", doing, lost_path);
        rt_fatal("the graphics device was lost while %s (Vulkan, VK_ERROR_DEVICE_LOST). Nothing can be drawn after that: start the game "
                 "again. If it happens again, Esc > Settings > Display > Renderer = direct3d11 draws with Direct3D 11 instead.", doing);
    }
    fprintf(stderr, "[vulkan] %s failed (%d)\n", doing, (int)r);
}

/* SSBU_VK_GPU_TIME=<ms> (measuring): the GPU's time for each frame's work, from timestamps - its first command to its last,
 * and one after each rendering, launch, upload and draw - with a line for each frame whose work took longer, or whose
 * renderer waited longer for it, naming the stretch between two timestamps that took longest (a draw: its pixel and vertex
 * programs, its count, topology and viewport) and what the frame did besides (pipelines first drawn with, memory
 * allocated, textures made); every 512 frames, how many slow frames and others did those. Tells a GPU busy with our work
 * from one held back (the 2026-11-11 fight stalls: 35-45 ms between two small draws, at any draw). */
static VkQueryPool gpu_time_pool;
static double gpu_time_ms = -1, gpu_time_period;
static u32 gpu_time_frames[MAX_FRAMES];   /* (the slot's timestamps written: bits 0 begin, 1 end) */
#define GPU_POINTS 8192   /* (the timestamps between: a fight frame with effects has over 2048) */
#define GPU_QS (GPU_POINTS + 2)
static u64 vk_first_uses, gpu_first_at[MAX_FRAMES];   /* (pipelines drawn with for the first time: in the slot's work) */
static u64 gpu_allocs_at[MAX_FRAMES], gpu_tex_at[MAX_FRAMES], gpu_up_at[MAX_FRAMES];   /* (memory allocations, textures made, bytes uploaded: in it) */
static u32 gpu_npoints[MAX_FRAMES];
static const char *gpu_point_kind[MAX_FRAMES][GPU_POINTS];
static u64 gpu_point_id[MAX_FRAMES][GPU_POINTS], gpu_point_draws[MAX_FRAMES][GPU_POINTS], gpu_point_more[MAX_FRAMES][GPU_POINTS][2];
static u64 gpu_more[2];   /* (the next point's details: a draw's vertex program, count and viewport) */
/* (and what the draw drew to and read: its rendering and textures, for the slow point's line) */
#define GPU_DESC 240
static char (*gpu_point_desc)[GPU_POINTS][GPU_DESC], gpu_desc[GPU_DESC];
static int gpu_time_on(void) {
    if (gpu_time_ms < 0) { const char *v = getenv("SSBU_VK_GPU_TIME"); gpu_time_ms = v && *v ? atof(v) : 0; }
    return gpu_time_ms > 0 && gpu_time_pool;
}
static void gpu_time_mark(Frame *f, VkCommandBuffer c, u32 which) {
    if (!gpu_time_on()) return;
    u32 slot = (u32)(f - frames);
    vkCmdWriteTimestamp(c, which ? VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT : VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, gpu_time_pool, slot * GPU_QS + which);
    gpu_time_frames[slot] |= 1u << which;
    if (which == 1) {
        gpu_first_at[slot] = vk_first_uses - gpu_first_at[slot];
        gpu_allocs_at[slot] = vk_allocs - gpu_allocs_at[slot];
        gpu_tex_at[slot] = vk_stat_textures - gpu_tex_at[slot];
        gpu_up_at[slot] = vk_stat_upload_bytes - gpu_up_at[slot];
    }
}
static void gpu_time_begin(Frame *f) {
    if (!gpu_time_on()) return;
    u32 slot = (u32)(f - frames);
    vkCmdResetQueryPool(f->cmd, gpu_time_pool, slot * GPU_QS, GPU_QS);
    gpu_first_at[slot] = vk_first_uses;
    gpu_allocs_at[slot] = vk_allocs;
    gpu_tex_at[slot] = vk_stat_textures;
    gpu_up_at[slot] = vk_stat_upload_bytes;
    gpu_time_frames[slot] = 0;
    gpu_npoints[slot] = 0;
    gpu_time_mark(f, f->cmd, 0);
}

static void gpu_time_point(VkCommandBuffer c, const char *kind, u64 id) {
    if (!gpu_time_on()) return;
    u32 slot = frame_at, n = gpu_npoints[slot];
    if (n >= GPU_POINTS || c != frames[slot].cmd) return;
    vkCmdWriteTimestamp(c, VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT, gpu_time_pool, slot * GPU_QS + 2 + n);
    gpu_point_kind[slot][n] = kind;
    gpu_point_id[slot][n] = id;
    gpu_point_draws[slot][n] = vk_stat_draws;
    gpu_point_more[slot][n][0] = gpu_more[0];
    gpu_point_more[slot][n][1] = gpu_more[1];
    gpu_more[0] = gpu_more[1] = 0;
    if (!gpu_point_desc) gpu_point_desc = calloc(MAX_FRAMES, sizeof *gpu_point_desc);
    if (gpu_point_desc) memcpy(gpu_point_desc[slot][n], gpu_desc, GPU_DESC);
    gpu_desc[0] = 0;
    gpu_npoints[slot] = n + 1;
}
static void gpu_time_read(Frame *f, double waited_ms) {
    if (!gpu_time_on()) return;
    u32 slot = (u32)(f - frames);
    if ((gpu_time_frames[slot] & 3) != 3) return;
    static u64 t[GPU_QS];
    u32 np = gpu_npoints[slot];
    if (vkGetQueryPoolResults(device, gpu_time_pool, slot * GPU_QS, 2 + np, sizeof t, t, sizeof *t, VK_QUERY_RESULT_64_BIT) != VK_SUCCESS) return;
    double work = (double)(t[1] - t[0]) * gpu_time_period / 1e6;
    static u64 frames_timed, slow;
    static double sum_work;
    frames_timed++;
    sum_work += work;
    {
        static u64 fast_first, fast_n, slow_first, slow_n, fast_alloc, slow_alloc, fast_tex, slow_tex;
        int is_slow = work > gpu_time_ms || waited_ms > gpu_time_ms;
        if (is_slow) { slow_n++; slow_first += gpu_first_at[slot] != 0; slow_alloc += gpu_allocs_at[slot] != 0; slow_tex += gpu_tex_at[slot] != 0; }
        else { fast_n++; fast_first += gpu_first_at[slot] != 0; fast_alloc += gpu_allocs_at[slot] != 0; fast_tex += gpu_tex_at[slot] != 0; }
        if (((fast_n + slow_n) & 511) == 0)
            fprintf(stderr, "[gputime] slow frames %llu, others %llu; with a pipeline first drawn with: %llu / %llu; with a memory allocation: %llu / %llu; with a texture made: %llu / %llu\n",
                    slow_n, fast_n, slow_first, fast_first, slow_alloc, fast_alloc, slow_tex, fast_tex);
    }
    if (work > gpu_time_ms || waited_ms > gpu_time_ms) {
        slow++;
        double worst = 0;
        u32 at = 0;
        for (u32 i = 0; i < np; i++) {
            u64 from = i ? t[2 + i - 1] : t[0];
            double d = t[2 + i] > from ? (double)(t[2 + i] - from) * gpu_time_period / 1e6 : 0;
            if (d > worst) { worst = d; at = i; }
        }
        fprintf(stderr, "[gputime] frame %llu: work %.1f ms, the renderer waited %.1f ms for it (mean work %.2f ms, %llu slow of %llu); "
                        "slowest: %.1f ms to %s %llx (point %u of %u, %llu draws since the one before; %s %llx)\n",
                (unsigned long long)gfx_stat_presented, work, waited_ms, sum_work / frames_timed, slow, frames_timed, worst,
                np ? gpu_point_kind[slot][at] : "-", np ? (unsigned long long)gpu_point_id[slot][at] : 0ull, at, np,
                np ? (unsigned long long)(gpu_point_draws[slot][at] - (at ? gpu_point_draws[slot][at - 1] : 0)) : 0ull,
                np && gpu_point_more[slot][at][0] ? (const char *)(uintptr_t)gpu_point_more[slot][at][0] : "-", np ? (unsigned long long)gpu_point_more[slot][at][1] : 0ull);
        if (np && gpu_point_desc && gpu_point_desc[slot][at][0]) fprintf(stderr, "[gputime]   the draw: %s\n", gpu_point_desc[slot][at]);
        for (u32 b = at > 3 ? at - 3 : 0; np && b < at; b++)   /* (what came just before the slowest stretch) */
            fprintf(stderr, "[gputime]   before it: %s %llx, %.2f ms\n", gpu_point_kind[slot][b], (unsigned long long)gpu_point_id[slot][b],
                    (double)(t[2 + b] - (b ? t[2 + b - 1] : t[0])) * gpu_time_period / 1e6);
        { SYSTEMTIME st; GetLocalTime(&st); fprintf(stderr, "[gputime]   at %02u:%02u:%02u.%03u, %llu pipelines first drawn with, %llu memory allocations, %llu textures made, %llu KB uploaded\n", st.wHour, st.wMinute, st.wSecond, st.wMilliseconds, (unsigned long long)gpu_first_at[slot], (unsigned long long)gpu_allocs_at[slot], (unsigned long long)gpu_tex_at[slot], (unsigned long long)(gpu_up_at[slot] >> 10)); }
    }
}

#ifdef __linux__
extern volatile long long test_fight_frame;   /* (hle_fight_test.c) */
static double ft_fight_ms;                    /* (the status line: the card's time over the frames of the fights so far) */
static u64 ft_fight_n;
#endif
/* The GPU's time per frame shown (display.h: gpu_frame_time_push; SSBU_GPU_TIMESTAMPS=0: off). Two timestamps a slot - its
 * command buffer's first command and its last - in a pool of their own, on by default (SSBU_VK_GPU_TIME's is its
 * measuring with thousands a frame). Read where cmd() has waited for the slot's fence anyway: no wait of their own, and
 * not ready is skipped. A frame's work submitted in more than one part (flush_wait, a new swap chain) is summed, and
 * handed over with its present's part. With VK_EXT_calibrated_timestamps (Windows: the performance counter's domain)
 * its end is put on the CPU's clock too: how long after its submit, and after the refresh, the card finished. */
static VkQueryPool ft_pool;
static double ft_period;   /* (ns a tick) */
static u64 ft_mask = ~0ull;   /* (the queue's timestampValidBits) */
static u32 ft_bits = 64;
static u8 ft_written[MAX_FRAMES], ft_present[MAX_FRAMES];
static long long ft_submit_qpc[MAX_FRAMES];
static double ft_sum[MAX_FRAMES];   /* (the slot's frame's parts so far: flush_wait's stay in the slot) */
static PFN_vkGetCalibratedTimestampsEXT ft_calibrate;
#ifdef _WIN32
static u64 ft_cal_gpu;
static long long ft_cal_qpc, ft_qpc_freq;
static u32 ft_cal_age;
#endif
static void ft_begin(Frame *f) {
    if (!ft_pool) return;
    u32 slot = (u32)(f - frames);
    vkCmdResetQueryPool(f->cmd, ft_pool, slot * 2, 2);
    vkCmdWriteTimestamp(f->cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, ft_pool, slot * 2);
    ft_written[slot] = 1;
    ft_present[slot] = 0;
}
static void ft_end(Frame *f) {   /* (submit: its last command) */
    if (!ft_pool) return;
    u32 slot = (u32)(f - frames);
    if (ft_written[slot] != 1) return;
    vkCmdWriteTimestamp(f->cmd, VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT, ft_pool, slot * 2 + 1);
    ft_written[slot] = 2;
#ifdef _WIN32
    LARGE_INTEGER q; QueryPerformanceCounter(&q); ft_submit_qpc[slot] = q.QuadPart;
#endif
}
static long long ft_end_qpc(u64 end) {   /* (the GPU's tick on the performance counter's clock; 0: not known) */
#ifdef _WIN32
    if (!ft_calibrate) return 0;
    if (!ft_cal_qpc || ++ft_cal_age >= 60) {   /* (once a second or so: the two clocks drift apart slowly) */
        VkCalibratedTimestampInfoEXT ci[2] = {{VK_STRUCTURE_TYPE_CALIBRATED_TIMESTAMP_INFO_EXT, NULL, VK_TIME_DOMAIN_DEVICE_EXT},
                                              {VK_STRUCTURE_TYPE_CALIBRATED_TIMESTAMP_INFO_EXT, NULL, VK_TIME_DOMAIN_QUERY_PERFORMANCE_COUNTER_EXT}};
        u64 ts[2], dev = 0;
        if (ft_calibrate(device, 2, ci, ts, &dev) != VK_SUCCESS) { ft_calibrate = NULL; return 0; }
        ft_cal_gpu = ts[0] & ft_mask; ft_cal_qpc = (long long)ts[1]; ft_cal_age = 0;
        if (!ft_qpc_freq) { LARGE_INTEGER fq; QueryPerformanceFrequency(&fq); ft_qpc_freq = fq.QuadPart; }
    }
    long long d = (long long)(((end - ft_cal_gpu) & ft_mask) << (64 - ft_bits)) >> (64 - ft_bits);   /* (signed, in the valid bits) */
    return ft_cal_qpc + (long long)((double)d * ft_period * (double)ft_qpc_freq / 1e9);
#else
    (void)end;
    return 0;
#endif
}
static void ft_read(Frame *f) {   /* (cmd(), the slot's fence waited for) */
    if (!ft_pool) return;
    u32 slot = (u32)(f - frames);
    if (ft_written[slot] != 2) { ft_written[slot] = 0; return; }
    ft_written[slot] = 0;
    u64 r[4];   /* (begin, its availability, end, its availability) */
    if (vkGetQueryPoolResults(device, ft_pool, slot * 2, 2, sizeof r, r, 2 * sizeof *r, VK_QUERY_RESULT_64_BIT | VK_QUERY_RESULT_WITH_AVAILABILITY_BIT) != VK_SUCCESS ||
        !r[1] || !r[3]) { ft_sum[slot] = 0; return; }   /* (the frame untimed) */
    u64 t0 = r[0] & ft_mask, t1 = r[2] & ft_mask;
    ft_sum[slot] += (double)((t1 - t0) & ft_mask) * ft_period / 1e6;
    if (!ft_present[slot]) return;
    gpu_frame_time_push(ft_sum[slot], ft_submit_qpc[slot], ft_end_qpc(t1));
#ifdef __linux__
    if (test_fight_frame > 0) { ft_fight_ms += ft_sum[slot]; ft_fight_n++; }
#endif
    ft_sum[slot] = 0;
}
static void ft_forget(Frame *f) { u32 slot = (u32)(f - frames); ft_written[slot] = 0; ft_sum[slot] = 0; }   /* (a part left behind in a slot: a new swap chain) */

/* The frame's command buffer, begun the first time it is asked for (after the GPU is done with the
 * slot's previous work, whose graves, upload memory, views and descriptor sets are then taken back). */
static void rec_drain(void);
static VkCommandBuffer cmd(void) {
    Frame *f = &frames[frame_at];
    if (f->recording) return f->cmd;
    rec_drain();   /* (a frame begun: nothing of the one before left to record) */
    if (f->submitted && (f->rp_fence || (f->rp_next && f->rp_next <= f->rp_n))) rp_flush(f);   /* (motion replay: its pictures between run first) */
    /* (motion replay: what was let go in this frame - grave_frame - was let go after every present that may have used it
     * was submitted, so it is done once this frame's fence is: the queue runs in order, as arena_view's views count on) */
    if (f->submitted) {
        u64 t0 = rt_clock_ns();
        check(vkWaitForFences(device, 1, &f->done, VK_TRUE, UINT64_MAX), "waiting for a frame");
        vk_ns_wait += rt_clock_ns() - t0;
        f->submitted = 0;
        gpu_time_read(f, (rt_clock_ns() - t0) / 1e6);
        ft_read(f);
    }
    for (u32 i = 0; i < f->nviews; i++) vkDestroyBufferView(device, f->views[i], NULL);
    f->nviews = 0;
    for (u32 i = 0; i < f->ngraves; i++) {
        Grave *g = &f->graves[i];
        if (g->view) vkDestroyImageView(device, g->view, NULL);
        if (g->bview) vkDestroyBufferView(device, g->bview, NULL);
        if (g->image) vkDestroyImage(device, g->image, NULL);
        if (g->buffer) vkDestroyBuffer(device, g->buffer, NULL);
        dev_free(&g->alloc);
    }
    f->ngraves = 0;
    blocks_give_back(f);
    for (u32 i = 0; i < f->nblocks; i++) f->blocks[i].used = 0;
    slabs_rewind(frame_at);
    for (u32 i = 0; i < f->npools; i++) vkResetDescriptorPool(device, f->pools[i], 0);
    f->pool_at = 0;
    f->serial = frame_at >= PRES0 ? ++pres_serial : ++frame_serial;
    f->npatches = 0; f->rp_n = f->rp_next = f->rp_fence = 0; f->rp_mark = 0;
    f->rp_m = lanes && frame_at < PRES0 ? (int)rt_refresh_mult : 0;
    vkResetCommandBuffer(f->cmd, 0);
    /* (motion replay: a picture's commands are submitted again while they may still run: simultaneous use) */
    VkCommandBufferBeginInfo bi = {VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO, NULL, lanes && frame_at < PRES0 ? VK_COMMAND_BUFFER_USAGE_SIMULTANEOUS_USE_BIT
                                                                                                                 : VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT, NULL};
    check(vkBeginCommandBuffer(f->cmd, &bi), "starting a frame's commands");
    f->recording = 1;
    gpu_time_begin(f);
    ft_begin(f);
    return f->cmd;
}

/* `size` bytes of the frame's upload memory, aligned: where the CPU writes them, and where the GPU
 * finds them (buffer, offset). NULL if there is no more. */
static VkDeviceSize texel_align = 256, ubo_align = 256;
static u32 limits_vendor, limits_device;   /* (the card's PCI vendor and device: set at the start) */
static int limits_integrated;   /* (the processor's own graphics: it shares the processor's power and memory) */
static int block_make(Block *b, VkDeviceSize bs);
static u8 *arena(VkDeviceSize size, VkDeviceSize align, VkBuffer *buf, VkDeviceSize *off) {
    cmd();
    Frame *f = &frames[frame_at];
    if (!align) align = 16;
    for (u32 i = 0; i < f->nblocks; i++) {
        Block *b = &f->blocks[i];
        VkDeviceSize o = (b->used + align - 1) / align * align;
        if (o + size <= b->size) { b->used = o + size; *buf = b->buf; *off = o; return b->map + o; }
    }
    if (f->nblocks == MAX_BLOCKS) return NULL;
    Block *b = &f->blocks[f->nblocks];
    VkDeviceSize bs = BLOCK_SIZE;
    while (bs < size) bs *= 2;
    if (!block_make(b, bs)) return NULL;
    b->used = size;
    f->nblocks++;
    *buf = b->buf;
    *off = 0;
    return b->map;
}

/* An upload block of `bs` bytes the CPU writes (b->buf, b->map), in the card's CPU-visible memory where it has
 * some, else the system's (below). 0 if it could not be made. */
static int block_make(Block *b, VkDeviceSize bs) {
    VkBufferCreateInfo bci = {VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, NULL, 0, bs,
                              VK_BUFFER_USAGE_TRANSFER_SRC_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT /* (motion replay's bytes) */ |
                                  VK_BUFFER_USAGE_UNIFORM_TEXEL_BUFFER_BIT | VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT |
                                  VK_BUFFER_USAGE_INDEX_BUFFER_BIT | VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VERTEX_USAGE,
                              VK_SHARING_MODE_EXCLUSIVE, 0, NULL};
    if (vkCreateBuffer(device, &bci, NULL, &b->buf) != VK_SUCCESS) return 0;
    VkMemoryRequirements mr;
    vkGetBufferMemoryRequirements(device, b->buf, &mr);
    /* (the card's own memory the CPU can write, where it has some: the draws read it there rather than
     * across the bus; else the system's. SSBU_VK_SYSMEM=1: the system's, =0: the card's. AMD cards: the system's
     * by default - there the stages' vertex streams read from the card's CPU-visible memory came back empty, the
     * stage and its background black while the fighters, whose vertices stay on the card, drew (#353; the old
     * renderer's same fault and fix: ssbu-recomp#127, SSBU_VK_BUFMEM=0)) */
    static int sysmem = -1;
    const char *sysmem_env = getenv("SSBU_VK_SYSMEM");
    if (sysmem < 0) sysmem = sysmem_env && *sysmem_env ? atoi(sysmem_env) != 0 : limits_vendor == 0x1002;
    VkMemoryPropertyFlags host = VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT;
    int local = sysmem ? -1 : memory_type(mr.memoryTypeBits, host | VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
    /* (system memory: a type that is not the card's, though a card's host-visible type may be listed first) */
    int type = memory_type_but(mr.memoryTypeBits, host, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
    if (type < 0) type = memory_type(mr.memoryTypeBits, host);   /* (one memory for both: integrated graphics) */
    static int told;
    if (!told++) {
        int t = local >= 0 ? local : type;
        VkDeviceSize heap = t >= 0 ? memory_props.memoryHeaps[memory_props.memoryTypes[t].heapIndex].size : 0;
        if (local >= 0)
            fprintf(stderr, "[vulkan] upload memory (vertex streams, constant buffers, textures on their way): the card's CPU-visible memory "
                            "(type %d, heap of %llu MB; SSBU_VK_SYSMEM=1 for the system's if stages or backgrounds draw black)\n",
                    t, (unsigned long long)(heap >> 20));
        else
            fprintf(stderr, "[vulkan] upload memory (vertex streams, constant buffers, textures on their way): %s (type %d, heap of %llu MB)%s\n",
                    t >= 0 && (memory_props.memoryTypes[t].propertyFlags & VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT) ? "the card's (no other here)" : "the system's",
                    t, (unsigned long long)(heap >> 20),
                    !sysmem ? "" : sysmem_env && *sysmem_env ? ": SSBU_VK_SYSMEM=1"
                                 : ": AMD card, where draws read the stages' vertex data in the card's CPU-visible memory as nothing "
                                   "(black stages and backgrounds, #353); SSBU_VK_SYSMEM=0 puts it there");
    }
    VkMemoryAllocateInfo mai = {VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, NULL, mr.size, (uint32_t)local};
    if (local < 0 || vkAllocateMemory(device, &mai, NULL, &b->mem) != VK_SUCCESS) {
        mai.memoryTypeIndex = (uint32_t)type;
        if (type < 0 || vkAllocateMemory(device, &mai, NULL, &b->mem) != VK_SUCCESS) { vkDestroyBuffer(device, b->buf, NULL); b->buf = VK_NULL_HANDLE; return 0; }
    } else vk_stat_local_blocks++;
    vkBindBufferMemory(device, b->buf, b->mem, 0);
    if (vkMapMemory(device, b->mem, 0, VK_WHOLE_SIZE, 0, (void **)&b->map) != VK_SUCCESS) {
        vkDestroyBuffer(device, b->buf, NULL);
        vkFreeMemory(device, b->mem, NULL);
        b->buf = VK_NULL_HANDLE;
        return 0;
    }
    b->size = bs;
    b->used = 0;
    b->last = rt_clock_ns();
    b->fought = 0;
    return 1;
}

/* A view of upload memory as the shaders' raw buffers (ByteAddressBuffer: a uniform texel buffer of
 * 32-bit words in SPIR-V), destroyed with the frame. */
static VkBufferView texel_view(VkBuffer buf, VkDeviceSize off, VkDeviceSize size) {
    /* Start the slot before adding this view: cmd() retires its previous views. A resident
     * vertex stream may be the first resource of a frame, before any arena upload does this. */
    cmd();
    Frame *f = &frames[frame_at];
    if (f->nviews == f->views_cap) {
        u32 cap = f->views_cap * 2 + 1024;
        VkBufferView *n = realloc(f->views, sizeof *n * cap);
        if (!n) return VK_NULL_HANDLE;
        f->views = n;
        f->views_cap = cap;
    }
    VkBufferViewCreateInfo ci = {VK_STRUCTURE_TYPE_BUFFER_VIEW_CREATE_INFO, NULL, 0, buf, VK_FORMAT_R32_UINT, off, size};
    VkBufferView v;
    if (vkCreateBufferView(device, &ci, NULL, &v) != VK_SUCCESS) return VK_NULL_HANDLE;
    f->views[f->nviews++] = v;
    return v;
}

/* A view of upload memory, kept: the frames' upload blocks live on (until blocks_give_back), and the same
 * (block, offset, size) comes back frame after frame (the arena hands out the same places in the same
 * order), so a view made once is used again instead of made per draw. A view pushed out of its slot is
 * destroyed with this frame (frames before it that used it are done by then: the queue runs in order). */
#define ARENA_VIEWS (1u << 16)
#define ARENA_VIEW_WAYS 4
static struct { VkBuffer buf; VkDeviceSize off, size; VkBufferView view; u64 used; } arena_views[ARENA_VIEWS];
static u64 arena_view_use;
static u64 vk_stat_views_made, vk_stat_views_kept;
static VkBufferView arena_view(VkBuffer buf, VkDeviceSize off, VkDeviceSize size) {
    u64 h = ((u64)(uintptr_t)buf * 0x9E3779B97F4A7C15ull) ^ (off * 0xC2B2AE3D27D4EB4Full) ^ (size * 0x165667B19E3779F9ull);
    /* Four choices per bucket prevent two frequently used views from continually evicting
     * each other. Keep the same total capacity, and replace the least recently used choice. */
    u32 base = (u32)(h >> 48) & (ARENA_VIEWS - ARENA_VIEW_WAYS), k = base;
    for (u32 i = base; i < base + ARENA_VIEW_WAYS; i++) {
        if (arena_views[i].view && arena_views[i].buf == buf && arena_views[i].off == off && arena_views[i].size == size) {
            arena_views[i].used = ++arena_view_use;
            vk_stat_views_kept++;
            return arena_views[i].view;
        }
        if (arena_views[i].used < arena_views[k].used) k = i;
    }
    Frame *f = grave_frame();   /* (a view pushed out goes with the drawing's frame: a picture run again may use it) */
    if (arena_views[k].view && f->nviews == f->views_cap) {
        u32 cap = f->views_cap * 2 + 1024;
        VkBufferView *n = realloc(f->views, sizeof *n * cap);
        if (!n) return VK_NULL_HANDLE;   /* keep the old view; no untracked replacement to leak */
        f->views = n;
        f->views_cap = cap;
    }
    VkBufferViewCreateInfo ci = {VK_STRUCTURE_TYPE_BUFFER_VIEW_CREATE_INFO, NULL, 0, buf, VK_FORMAT_R32_UINT, off, size};
    VkBufferView v;
    if (vkCreateBufferView(device, &ci, NULL, &v) != VK_SUCCESS) return VK_NULL_HANDLE;
    vk_stat_views_made++;
    if (arena_views[k].view) f->views[f->nviews++] = arena_views[k].view;
    arena_views[k].buf = buf; arena_views[k].off = off; arena_views[k].size = size; arena_views[k].view = v;
    arena_views[k].used = ++arena_view_use;
    return v;
}

/* Upload blocks given back. A match's loading fills many more of them than its frames do (every texture passes through),
 * and they stayed for the rest of the run: 576 to 896 MB on the NVIDIA cards of 0.6.4-rc.3's testers. As a frame's slot is
 * taken back - the GPU is done with it, so with its blocks - the last block goes when no frame of this slot has used it for
 * SSBU_VK_BLOCK_IDLE seconds (5; 0: never, as before): the arena fills them in order, so the last are the ones not needed.
 *  - never while a fight is drawn or was two seconds ago (a rollback clears the fight's flag for a frame: nothing is freed
 *    in the middle of an online fight), and never a block a fight has used: no fight has to make one again in its middle;
 *  - one a frame at most, and two always stay.
 * The views kept of a block (arena_views) go with it: the driver may give a new buffer the old one's handle. */
#define BLOCKS_STAY 2
static u64 vk_stat_blocks_back, vk_stat_blocks_back_bytes;
static int game_fight_on_vk(void);
static void blocks_give_back(Frame *f) {
    static double idle = -1;
    if (idle < 0) { const char *e = getenv("SSBU_VK_BLOCK_IDLE"); idle = e && *e ? atof(e) : 5; }
    if (idle <= 0 || !f->nblocks) return;
    u64 now = rt_clock_ns();
    static u64 fight_at;   /* (0: none yet) */
    int fight = game_fight_on_vk();
    if (fight) fight_at = now;
    for (u32 i = 0; i < f->nblocks; i++)
        if (f->blocks[i].used) { f->blocks[i].last = now; f->blocks[i].fought |= fight; }
    Block *b = &f->blocks[f->nblocks - 1];
    if (fight || (fight_at && now - fight_at < 2000000000ull) || f->nblocks <= BLOCKS_STAY || b->fought || (double)(now - b->last) < idle * 1e9) return;
    for (u32 i = 0; i < ARENA_VIEWS; i++)
        if (arena_views[i].view && arena_views[i].buf == b->buf) {
            vkDestroyBufferView(device, arena_views[i].view, NULL);
            memset(&arena_views[i], 0, sizeof arena_views[i]);
        }
    vkUnmapMemory(device, b->mem);
    vkDestroyBuffer(device, b->buf, NULL);
    vkFreeMemory(device, b->mem, NULL);
    vk_stat_blocks_back++;
    vk_stat_blocks_back_bytes += b->size;
    memset(b, 0, sizeof *b);
    f->nblocks--;
}
/* (the status line) the blocks there are now, over all the frames */
static u32 blocks_now(u64 *bytes) {
    u32 n = 0;
    *bytes = 0;
    for (u32 i = 0; i < MAX_FRAMES; i++)
        for (u32 k = 0; k < frames[i].nblocks; k++) { n++; *bytes += frames[i].blocks[k].size; }
    return n;
}

/* Small uploads (constant buffers, short vertex streams: up to 4 KB) in fixed slots: each frame keeps chunks of
 * upload memory cut into slots of 256 B to 4 KB, each slot's view made the first time it is used and kept, and
 * hands them out in turn from the start each time the frame comes round. A busy stage copies a couple of
 * thousand small constant buffers a frame; in the arena their places drifted from frame to frame with the
 * draws, so a fifth of them needed a new view - vkCreateBufferView some 70,000 times a second on the drawing
 * thread. A slot's view covers the whole slot: the bytes after the data are zeros, as a read past a
 * smaller view gave. SSBU_VK_SLABS=0: the arena for these too, as before. */
#define SLAB_CLASSES 5
#define SLAB_SMALLEST 256u
#define SLAB_CHUNK (1u << 20)
#define SLAB_MAX_CHUNKS 64
typedef struct SlabChunk { Block b; VkBufferView *views; u32 nslots; } SlabChunk;
typedef struct Slab { SlabChunk chunks[SLAB_MAX_CHUNKS]; u32 nchunks, chunk_at, slot_at; } Slab;
static Slab (*slabs)[SLAB_CLASSES];   /* [MAX_FRAMES][class] */
static u64 vk_stat_slab_slots, vk_stat_slab_views;
static int slabs_on(void) {
    static int on = -1;
    if (on < 0) { const char *v = getenv("SSBU_VK_SLABS"); on = !(v && *v == '0'); }
    return on;
}
static void slabs_rewind(u32 frame) {   /* (the frame's slots free again: the GPU is done with them) */
    if (slabs)
        for (u32 c = 0; c < SLAB_CLASSES; c++) slabs[frame][c].chunk_at = slabs[frame][c].slot_at = 0;
}
/* A slot for `size` bytes this frame: where the CPU writes them, its view, and the slot's size (*cap); NULL
 * when the size has no slots (bigger than 4 KB) or none could be made - the arena then. */
static u8 *slab_take(u32 size, VkBufferView *view, u32 *cap, VkBuffer *buf_out, VkDeviceSize *off_out) {
    if (!slabs_on() || !size || size > (SLAB_SMALLEST << (SLAB_CLASSES - 1))) return NULL;
    u32 c = 0, cs = SLAB_SMALLEST;
    while (cs < size) { cs <<= 1; c++; }
    if (cs % texel_align) return NULL;
    cmd();
    if (!slabs && !(slabs = calloc(MAX_FRAMES, sizeof *slabs))) return NULL;
    Slab *sl = &slabs[frame_at][c];
    for (;;) {
        if (sl->chunk_at < sl->nchunks) {
            SlabChunk *ch = &sl->chunks[sl->chunk_at];
            if (sl->slot_at < ch->nslots) {
                u32 i = sl->slot_at;
                if (!ch->views[i]) {
                    VkBufferViewCreateInfo ci = {VK_STRUCTURE_TYPE_BUFFER_VIEW_CREATE_INFO, NULL, 0, ch->b.buf, VK_FORMAT_R32_UINT,
                                                 (VkDeviceSize)i * cs, cs};
                    if (vkCreateBufferView(device, &ci, NULL, &ch->views[i]) != VK_SUCCESS) { ch->views[i] = VK_NULL_HANDLE; return NULL; }
                    vk_stat_slab_views++;
                }
                sl->slot_at++;
                vk_stat_slab_slots++;
                *view = ch->views[i];
                *cap = cs;
                if (buf_out) { *buf_out = ch->b.buf; *off_out = (VkDeviceSize)i * cs; }
                return ch->b.map + (size_t)i * cs;
            }
            sl->chunk_at++;
            sl->slot_at = 0;
            continue;
        }
        if (sl->nchunks == SLAB_MAX_CHUNKS) return NULL;
        SlabChunk *ch = &sl->chunks[sl->nchunks];
        if (!ch->views) {
            if (!ch->b.buf && !block_make(&ch->b, SLAB_CHUNK)) return NULL;
            ch->nslots = SLAB_CHUNK / cs;
            if (!(ch->views = calloc(ch->nslots, sizeof *ch->views))) return NULL;   /* (the block kept: tried again next time) */
        }
        sl->nchunks++;
    }
}

/* A descriptor set of the frame's pools (more pools as it needs them). */
static VkDescriptorSet new_set(VkDescriptorSetLayout layout) {
    rec_drain();   /* (the frame's pools are the recording thread's while it has draws: a set made elsewhere waits) */
    cmd();
    Frame *f = &frames[frame_at];
    for (;;) {
        if (f->pool_at < f->npools) {
            VkDescriptorSetAllocateInfo ai = {VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO, NULL, f->pools[f->pool_at], 1, &layout};
            VkDescriptorSet s;
            if (vkAllocateDescriptorSets(device, &ai, &s) == VK_SUCCESS) return s;
            f->pool_at++;
            continue;
        }
        if (f->npools == MAX_POOLS) return VK_NULL_HANDLE;
        enum { SETS = 2048 };
        VkDescriptorPoolSize sizes[] = {{VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, SETS}, {VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC, SETS}, {VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER, SETS * 24},
                                        {VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, SETS * 8}, {VK_DESCRIPTOR_TYPE_SAMPLER, SETS * 8},
                                        {VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, SETS * 8}};
        VkDescriptorPoolCreateInfo pci = {VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO, NULL, 0, SETS, sizeof sizes / sizeof *sizes, sizes};
        if (vkCreateDescriptorPool(device, &pci, NULL, &f->pools[f->npools]) != VK_SUCCESS) return VK_NULL_HANDLE;
        f->npools++;
    }
}

/* Everything before is done and seen by everything after. */
static void sync_all(VkCommandBuffer c) {
    VkMemoryBarrier mb = {VK_STRUCTURE_TYPE_MEMORY_BARRIER, NULL, VK_ACCESS_MEMORY_READ_BIT | VK_ACCESS_MEMORY_WRITE_BIT,
                          VK_ACCESS_MEMORY_READ_BIT | VK_ACCESS_MEMORY_WRITE_BIT};
    vkCmdPipelineBarrier(c, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, 0, 1, &mb, 0, NULL, 0, NULL);
}

static void image_layout(VkCommandBuffer c, VkImage image, VkImageAspectFlags aspect, VkImageLayout from, VkImageLayout to) {
    VkImageMemoryBarrier b = {VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER, NULL, VK_ACCESS_MEMORY_READ_BIT | VK_ACCESS_MEMORY_WRITE_BIT,
                              VK_ACCESS_MEMORY_READ_BIT | VK_ACCESS_MEMORY_WRITE_BIT, from, to, VK_QUEUE_FAMILY_IGNORED,
                              VK_QUEUE_FAMILY_IGNORED, image, {aspect, 0, VK_REMAINING_MIP_LEVELS, 0, VK_REMAINING_ARRAY_LAYERS}};
    vkCmdPipelineBarrier(c, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, 0, 0, NULL, 0, NULL, 1, &b);
}

/* Draws go into a rendering (dynamic rendering) kept open while the draws after it use the same
 * attachments; anything else recorded (clears, copies, blits, uploads) ends it first: outside(). */
static struct { int active, depth_written, depth_sampled, depth_kept; u32 ncolor; VkImageView color[8], depth; VkImage images[9]; } rp;
static void end_rendering(void) {
    if (!rp.active) return;
    VkCommandBuffer c = frames[frame_at].cmd;
    vkCmdEndRenderingKHR(c);
    sync_all(c);
    gpu_time_point(c, "rendering", (u64)(uintptr_t)rp.images[0]);
    rp.active = 0;
}
static void rec_drain(void);
static VkCommandBuffer outside(void) {
    rec_drain();   /* (the recording thread's draws first: they come before this) */
    end_rendering();
    return cmd();
}

/* ---- formats ---------------------------------------------------------------------------------- */
enum { CLASS_FLOAT, CLASS_SINT, CLASS_UINT };
typedef struct ColorFormat { VkFormat view, storage; int klass, srgb; } ColorFormat;

/* Maxwell render target formats (colour), as gpu_d3d11.c's color_format: 8-bit colour is stored
 * plain (mutable: viewed as sRGB or plain by each use, the bytes kept across). */
static ColorFormat color_format(u32 f) {
    ColorFormat c = {VK_FORMAT_UNDEFINED, VK_FORMAT_UNDEFINED, CLASS_FLOAT, 0};
    switch (f) {
    case 0xC0: case 0xC3: c.view = VK_FORMAT_R32G32B32A32_SFLOAT; break;
    case 0xC1: case 0xC4: c.view = VK_FORMAT_R32G32B32A32_SINT; c.klass = CLASS_SINT; break;
    case 0xC2: case 0xC5: c.view = VK_FORMAT_R32G32B32A32_UINT; c.klass = CLASS_UINT; break;
    case 0xC6: c.view = VK_FORMAT_R16G16B16A16_UNORM; break;
    case 0xC7: c.view = VK_FORMAT_R16G16B16A16_SNORM; break;
    case 0xC8: c.view = VK_FORMAT_R16G16B16A16_SINT; c.klass = CLASS_SINT; break;
    case 0xC9: c.view = VK_FORMAT_R16G16B16A16_UINT; c.klass = CLASS_UINT; break;
    case 0xCA: case 0xCE: c.view = VK_FORMAT_R16G16B16A16_SFLOAT; break;
    case 0xCB: c.view = VK_FORMAT_R32G32_SFLOAT; break;
    case 0xCC: c.view = VK_FORMAT_R32G32_SINT; c.klass = CLASS_SINT; break;
    case 0xCD: c.view = VK_FORMAT_R32G32_UINT; c.klass = CLASS_UINT; break;
    case 0xCF: case 0xE6: c.view = c.storage = VK_FORMAT_B8G8R8A8_UNORM; break;
    case 0xD0: case 0xE7: c.view = VK_FORMAT_B8G8R8A8_SRGB; c.storage = VK_FORMAT_B8G8R8A8_UNORM; c.srgb = 1; break;
    case 0xD1: c.view = VK_FORMAT_A2B10G10R10_UNORM_PACK32; break;
    case 0xD2: c.view = VK_FORMAT_A2B10G10R10_UINT_PACK32; c.klass = CLASS_UINT; break;
    case 0xD5: case 0xF9: c.view = c.storage = VK_FORMAT_R8G8B8A8_UNORM; break;
    case 0xD6: case 0xFA: c.view = VK_FORMAT_R8G8B8A8_SRGB; c.storage = VK_FORMAT_R8G8B8A8_UNORM; c.srgb = 1; break;
    case 0xD7: c.view = VK_FORMAT_R8G8B8A8_SNORM; break;
    case 0xD8: c.view = VK_FORMAT_R8G8B8A8_SINT; c.klass = CLASS_SINT; break;
    case 0xD9: c.view = VK_FORMAT_R8G8B8A8_UINT; c.klass = CLASS_UINT; break;
    case 0xDA: c.view = VK_FORMAT_R16G16_UNORM; break;
    case 0xDB: c.view = VK_FORMAT_R16G16_SNORM; break;
    case 0xDC: c.view = VK_FORMAT_R16G16_SINT; c.klass = CLASS_SINT; break;
    case 0xDD: c.view = VK_FORMAT_R16G16_UINT; c.klass = CLASS_UINT; break;
    case 0xDE: c.view = VK_FORMAT_R16G16_SFLOAT; break;
    case 0xE0: c.view = VK_FORMAT_B10G11R11_UFLOAT_PACK32; break;
    case 0xE3: c.view = VK_FORMAT_R32_SINT; c.klass = CLASS_SINT; break;
    case 0xE4: c.view = VK_FORMAT_R32_UINT; c.klass = CLASS_UINT; break;
    case 0xE5: c.view = VK_FORMAT_R32_SFLOAT; break;
    case 0xE8: c.view = VK_FORMAT_R5G6B5_UNORM_PACK16; break;
    case 0xE9: case 0xF8: c.view = VK_FORMAT_A1R5G5B5_UNORM_PACK16; break;
    case 0xEA: c.view = VK_FORMAT_R8G8_UNORM; break;
    case 0xEB: c.view = VK_FORMAT_R8G8_SNORM; break;
    case 0xEC: c.view = VK_FORMAT_R8G8_SINT; c.klass = CLASS_SINT; break;
    case 0xED: c.view = VK_FORMAT_R8G8_UINT; c.klass = CLASS_UINT; break;
    case 0xEE: c.view = VK_FORMAT_R16_UNORM; break;
    case 0xEF: c.view = VK_FORMAT_R16_SNORM; break;
    case 0xF0: c.view = VK_FORMAT_R16_SINT; c.klass = CLASS_SINT; break;
    case 0xF1: c.view = VK_FORMAT_R16_UINT; c.klass = CLASS_UINT; break;
    case 0xF2: c.view = VK_FORMAT_R16_SFLOAT; break;
    case 0xF3: c.view = VK_FORMAT_R8_UNORM; break;
    case 0xF4: c.view = VK_FORMAT_R8_SNORM; break;
    case 0xF5: c.view = VK_FORMAT_R8_SINT; c.klass = CLASS_SINT; break;
    case 0xF6: c.view = VK_FORMAT_R8_UINT; c.klass = CLASS_UINT; break;
    }
    if (c.storage == VK_FORMAT_UNDEFINED) c.storage = c.view;
    return c;
}

static VkFormatFeatureFlags features_of(VkFormat f) {
    static VkFormat known[64];
    static VkFormatFeatureFlags have[64];
    static u32 n;
    for (u32 i = 0; i < n; i++) if (known[i] == f) return have[i];
    VkFormatProperties p;
    vkGetPhysicalDeviceFormatProperties(physical, f, &p);
    if (n < 64) { known[n] = f; have[n] = p.optimalTilingFeatures; n++; }
    return p.optimalTilingFeatures;
}

/* Maxwell depth formats; Z24S8 as D32S8 where the card has no D24S8 (AMD). */
static VkFormat depth_format(u32 f) {
    switch (f) {
    case 0x0A: return VK_FORMAT_D32_SFLOAT;
    case 0x13: return VK_FORMAT_D16_UNORM;
    case 0x14: case 0x15: case 0x16: {
        static int no_d24 = -1;   /* SSBU_VK_NO_D24=1 (a test): as on a card without D24S8 (AMD) */
        if (no_d24 < 0) { const char *e = getenv("SSBU_VK_NO_D24"); no_d24 = e && *e == '1'; }
        return !no_d24 && features_of(VK_FORMAT_D24_UNORM_S8_UINT) & VK_FORMAT_FEATURE_DEPTH_STENCIL_ATTACHMENT_BIT ? VK_FORMAT_D24_UNORM_S8_UINT
                                                                                                                   : VK_FORMAT_D32_SFLOAT_S8_UINT;
    }
    case 0x19: return VK_FORMAT_D32_SFLOAT_S8_UINT;
    }
    return VK_FORMAT_UNDEFINED;
}
static int has_stencil(VkFormat f) { return f == VK_FORMAT_D24_UNORM_S8_UINT || f == VK_FORMAT_D32_SFLOAT_S8_UINT; }

static void warn_format(const char *what, u32 f) {
    static u32 seen[64], n;
    for (u32 i = 0; i < n; i++) if (seen[i] == (f | (u32)(what[0] << 24))) return;
    if (n < 64) seen[n++] = f | (u32)(what[0] << 24);
    fprintf(stderr, "[vulkan] unsupported %s format %#x\n", what, f);
}

/* ---- surfaces: render targets on the host ---------------------------------------------------- */
static float render_scale = 1.0f;

typedef struct Surface {
    u64 guest;
    u32 width, height, format, depth;   /* the game's size and format: what it is known by */
    u32 hw, hh;                         /* the host image's size (scaled) */
    float wide;                         /* how much wider than the game's shape (gpu_aspect.c; 1: not widened) */
    VkFormat storage, view;
    int klass, srgb;
    VkImage image;
    Alloc alloc;
    u64 used;
    VkImageView att, smp[4];            /* (made when first asked for) the attachment's view (of format att_format); sampled:
                                         * plain, sRGB, and those as 2D arrays */
    VkFormat att_format;
} Surface;
static Surface surfaces[2048];
static u32 nsurfaces;
static u64 tick;
static u64 tex_gen;   /* (counts textures and surfaces made and let go, and memory taken away: tex_memo's entries hold while it is the same) */

static void release_surface(Surface *s) {
    tex_gen++;
    bury_view(s->att);
    for (int i = 0; i < 4; i++) bury_view(s->smp[i]);
    bury_grave((Grave){s->image, VK_NULL_HANDLE, VK_NULL_HANDLE, s->alloc});
    memset(s, 0, sizeof *s);
}

int game_fight_on(void);   /* (hle_fight_test.c) */
static void match_out_tick(void);  /* (the draws a match left out: with the match's wait) */
int net_match_now(void);   /* (host.c: an online match set up or under way) */
int game_fight_stale(void);   /* (hle_fight_test.c: the flag is still set, but its scene has been left) */
static int fight_now(void) { return game_fight_on() && !game_fight_stale(); }
/* The render scale display.ini asks for (auto: the picture's height in the window now over the game's
 * 1080), as gpu_d3d11.c's scale_wanted: taken at the start and, when it changes (the menu, the window's
 * size), at a present: the targets whose size changes are made again. */
static float scale_wanted(void) {
    float scale = display_render_scale();
    if (scale == 0 && display_window_sizing() && render_scale > 0) return render_scale;   /* (auto: once the drag ends) */
    if (scale == 0) {
        scale = 1;
        VkSurfaceCapabilitiesKHR caps;
        if (vk_surface && vkGetPhysicalDeviceSurfaceCapabilitiesKHR(physical, vk_surface, &caps) == VK_SUCCESS && caps.currentExtent.width != 0xFFFFFFFFu) {
            unsigned fx, fy, fw, fh;
            display_fit(caps.currentExtent.width, caps.currentExtent.height, &fx, &fy, &fw, &fh);
            scale = (float)fh / 1080.0f;
            if (scale < 1) scale = 1;
            if (scale > 4) scale = 4;
        }
    }
    if (scale < 0.5f || scale > 4) scale = 1;
    return display_scale_for(scale);
}

static float scaled_size(u32 w, u32 h, u32 *hw, u32 *hh) {   /* (returns the widening it applied, 1 for none) */
    *hw = w; *hh = h;
    float wide = aspect_widening(w, h);   /* (a picture wider than 16:9: the 16:9 targets as much wider) */
    if (render_scale == 1.0f && wide == 1.0f) return 1.0f;
    float x = (float)w * render_scale * wide + 0.5f, y = (float)h * render_scale + 0.5f;
    if (x < 1) x = 1;
    if (y < 1) y = 1;
    if (x > 16384 || y > 16384) return 1.0f;
    *hw = (u32)x; *hh = (u32)y;
    return wide;
}

static VkImageAspectFlags aspect_of(const Surface *s) {
    if (!s->depth) return VK_IMAGE_ASPECT_COLOR_BIT;
    return VK_IMAGE_ASPECT_DEPTH_BIT | (has_stencil(s->storage) ? VK_IMAGE_ASPECT_STENCIL_BIT : 0);
}

/* (motion replay: the copies' surfaces have their first commands - layout, clear - in a command buffer of their own, not
 * in the picture's, which runs again: NULL, the frame's as ever) */
static VkCommandBuffer surface_init_cb;
/* The host image standing for the render target at `guest`, made on first use. */
static Surface *surface(u64 guest, u32 width, u32 height, u32 format, int depth) {
    if (!guest || !width || !height || width > 16384 || height > 16384) return NULL;
    Surface *free_slot = NULL;
    ColorFormat cf = {VK_FORMAT_UNDEFINED, VK_FORMAT_UNDEFINED, CLASS_FLOAT, 0};
    if (depth) cf.view = cf.storage = depth_format(format);
    else cf = color_format(format);
    for (u32 i = 0; i < nsurfaces; i++) {
        Surface *s = &surfaces[i];
        if (!s->image) { if (!free_slot) free_slot = s; continue; }
        if (s->guest == guest && s->depth == depth) {
            if (s->width == width && s->height == height && (s->format == format || (cf.view && cf.storage == s->storage))) {
                s->format = format; s->view = cf.view ? cf.view : s->view; s->srgb = cf.srgb;   /* (the same bytes, now sRGB or plain) */
                s->used = ++tick;
                return s;
            }
            release_surface(s);   /* the memory now holds a different surface */
            if (!free_slot) free_slot = s;
        }
    }
    if (cf.view == VK_FORMAT_UNDEFINED) { warn_format(depth ? "depth" : "color", format); return NULL; }
    Surface *s = free_slot;
    if (!s) {
        if (nsurfaces < sizeof surfaces / sizeof *surfaces) s = &surfaces[nsurfaces++];
        else {   /* the least recently used goes */
            s = &surfaces[0];
            for (u32 i = 1; i < nsurfaces; i++) if (surfaces[i].used < s->used) s = &surfaces[i];
            release_surface(s);
        }
    }
    u32 hw, hh;
    float wide = scaled_size(width, height, &hw, &hh);
    VkFormatFeatureFlags have = features_of(cf.storage);
    VkImageUsageFlags usage = VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT | VK_IMAGE_USAGE_SAMPLED_BIT;
    if (depth && (have & VK_FORMAT_FEATURE_DEPTH_STENCIL_ATTACHMENT_BIT)) usage |= VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT;
    if (!depth && (have & VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BIT)) usage |= VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT;
    VkImageCreateInfo ici = {VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO, NULL, cf.storage != cf.view || cf.srgb || cf.storage == VK_FORMAT_R8G8B8A8_UNORM ||
                             cf.storage == VK_FORMAT_B8G8R8A8_UNORM ? VK_IMAGE_CREATE_MUTABLE_FORMAT_BIT : 0,
                             VK_IMAGE_TYPE_2D, cf.storage, {hw, hh, 1}, 1, 1, VK_SAMPLE_COUNT_1_BIT, VK_IMAGE_TILING_OPTIMAL, usage,
                             VK_SHARING_MODE_EXCLUSIVE, 0, NULL, VK_IMAGE_LAYOUT_UNDEFINED};
    Alloc mem;
    VkImage image = make_image(&ici, &mem);
    if (!image) return NULL;
    memset(s, 0, sizeof *s);
    s->guest = guest; s->width = width; s->height = height; s->format = format; s->depth = depth;
    s->hw = hw; s->hh = hh; s->wide = wide;
    s->storage = cf.storage; s->view = cf.view; s->klass = cf.klass; s->srgb = cf.srgb;
    s->image = image; s->alloc = mem;
    s->used = ++tick;
    tex_gen++;
    VkCommandBuffer c = surface_init_cb ? surface_init_cb : outside();
    image_layout(c, image, aspect_of(s), VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_GENERAL);
    /* (a new render target reads as zero, as Direct3D 11's do) */
    VkImageSubresourceRange range = {aspect_of(s), 0, 1, 0, 1};
    if (depth) { VkClearDepthStencilValue z = {0, 0}; vkCmdClearDepthStencilImage(c, image, VK_IMAGE_LAYOUT_GENERAL, &z, 1, &range); }
    else { VkClearColorValue zero; memset(&zero, 0, sizeof zero); vkCmdClearColorImage(c, image, VK_IMAGE_LAYOUT_GENERAL, &zero, 1, &range); }
    sync_all(c);
    return s;
}

static Surface *find_color(u64 guest) {
    Surface *found = NULL;
    for (u32 i = 0; i < nsurfaces; i++)
        if (surfaces[i].image && !surfaces[i].depth && surfaces[i].guest == guest) found = &surfaces[i];
    return found;
}

/* ---- the lock --------------------------------------------------------------------------------- */
static __declspec(thread) u64 pending_wrote_lo, pending_wrote_hi;
static __declspec(thread) u64 pending_wrote_ghi;   /* (the guest address the pending range ends at; 0: not known, no joining) */
static void note_wrote(u64 va, u64 bytes);
static void vk_flush_pending_writes(void) {
    if (!pending_wrote_hi) return;
    u64 lo = pending_wrote_lo, hi = pending_wrote_hi;
    pending_wrote_hi = 0;
    note_wrote(lo, hi - lo);
}
static void enter(void) {
    EnterCriticalSection(&lock);
    last_enter_thread = GetCurrentThreadId();
    vk_flush_pending_writes();
}
static void leave(void) { LeaveCriticalSection(&lock); }

static float f32_of(u32 bits) { float f; memcpy(&f, &bits, 4); return f; }
static float to_srgb(float x) {
    if (x <= 0) return 0;
    if (x >= 1) return 1;
    return x <= 0.0031308f ? x * 12.92f : 1.055f * powf(x, 1.0f / 2.4f) - 0.055f;
}

#define RT(i, field) regs[0x200 + (i) * 0x10 + (field)]

/* ---- the 3D engine's clears ------------------------------------------------------------------- */
static int clear_channels(Surface *s, const float color[4], u32 mask);   /* (below: it draws) */
static void vk_clear(const u32 *regs, u32 arg) {
    enter();
    gfx_stat_clears++;
    u32 rt = (arg >> 6) & 0xF;
    if (arg & 0x3C && rt < 8) {   /* any of R, G, B, A */
        u64 va = (u64)RT(rt, 0) << 32 | RT(rt, 1);
        Surface *s = surface(gpu_va_to_guest(va), RT(rt, 2), RT(rt, 3), RT(rt, 4), 0);
        static int drawn_clears = -1;   /* SSBU_VK_DRAWN_CLEARS=1 (testing): every colour clear drawn as the masked ones are */
        if (drawn_clears < 0) drawn_clears = getenv("SSBU_VK_DRAWN_CLEARS") && atoi(getenv("SSBU_VK_DRAWN_CLEARS")) != 0;
        if (s && ((arg >> 2) & 0xF) == 0xF && !(drawn_clears && s->klass == CLASS_FLOAT)) {
            float c[4] = {f32_of(regs[0x360]), f32_of(regs[0x361]), f32_of(regs[0x362]), f32_of(regs[0x363])};
            VkClearColorValue v;
            if (s->klass == CLASS_SINT) for (int i = 0; i < 4; i++) v.int32[i] = (int32_t)c[i];
            else if (s->klass == CLASS_UINT) for (int i = 0; i < 4; i++) v.uint32[i] = c[i] <= 0 ? 0 : (uint32_t)c[i];
            else for (int i = 0; i < 4; i++) v.float32[i] = s->srgb && i < 3 ? to_srgb(c[i]) : c[i];   /* (stored plain: written as an sRGB view would) */
            VkImageSubresourceRange range = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
            VkCommandBuffer cb = outside();
            vkCmdClearColorImage(cb, s->image, VK_IMAGE_LAYOUT_GENERAL, &v, 1, &range);
            sync_all(cb);
        } else if (s) {   /* only some channels: a masked draw */
            float c[4] = {f32_of(regs[0x360]), f32_of(regs[0x361]), f32_of(regs[0x362]), f32_of(regs[0x363])};
            if (!clear_channels(s, c, (arg >> 2) & 0xF)) vk_stat_clears_skipped++;
        }
    }
    if (arg & 3) {   /* depth, stencil */
        u64 va = (u64)regs[0x3F8] << 32 | regs[0x3F9];
        Surface *s = surface(gpu_va_to_guest(va), regs[0x48A], regs[0x48B], regs[0x3FA], 1);
        if (s) {
            VkImageAspectFlags a = (arg & 1 ? VK_IMAGE_ASPECT_DEPTH_BIT : 0) | (arg & 2 && has_stencil(s->storage) ? VK_IMAGE_ASPECT_STENCIL_BIT : 0);
            if (a) {
                VkClearDepthStencilValue z = {f32_of(regs[0x364]), regs[0x368] & 0xFF};
                VkImageSubresourceRange range = {a, 0, 1, 0, 1};
                VkCommandBuffer cb = outside();
                vkCmdClearDepthStencilImage(cb, s->image, VK_IMAGE_LAYOUT_GENERAL, &z, 1, &range);
                sync_all(cb);
            }
        }
    }
    leave();
}

/* ---- the 2D engine's blit: source rectangle scaled into the destination's -------------------- */
static void vk_blit2d(const u32 *regs) {
    enter();
    gfx_stat_blits++;
    u64 src_g = gpu_va_to_guest((u64)regs[0x94] << 32 | regs[0x95]), dst_g = gpu_va_to_guest((u64)regs[0x88] << 32 | regs[0x89]);
    Surface *src = find_color(src_g);
    Surface *dst = src ? surface(dst_g, regs[0x86], regs[0x87], regs[0x80], 0) : NULL;
    if (!src || !dst || src == dst) { leave(); return; }   /* (sources only in guest memory: not yet, as in gpu_d3d11.c) */
    double du = regs[0x231] + regs[0x230] / 4294967296.0, dv = regs[0x233] + regs[0x232] / 4294967296.0;
    double sx = regs[0x235] + regs[0x234] / 4294967296.0, sy = (i32)regs[0x237] + regs[0x236] / 4294967296.0;
    u32 dx = regs[0x22C], dy = regs[0x22D], dw = regs[0x22E], dh = regs[0x22F];
    int linear = (regs[0x223] >> 4) & 1;
    VkFormatFeatureFlags fs = features_of(src->storage), fd = features_of(dst->storage);
    if (!(fs & VK_FORMAT_FEATURE_BLIT_SRC_BIT) || !(fd & VK_FORMAT_FEATURE_BLIT_DST_BIT) || (src->klass != CLASS_FLOAT) != (dst->klass != CLASS_FLOAT)) {
        vk_stat_blits_skipped++;
        leave();
        return;
    }
    if (linear && !(fs & VK_FORMAT_FEATURE_SAMPLED_IMAGE_FILTER_LINEAR_BIT)) linear = 0;
    /* (in the game's pixels; each image's own are its scale times those) */
    float ssx = (float)src->hw / (float)src->width, ssy = (float)src->hh / (float)src->height;
    float dsx = (float)dst->hw / (float)dst->width, dsy = (float)dst->hh / (float)dst->height;
    VkImageBlit b;
    memset(&b, 0, sizeof b);
    b.srcSubresource = (VkImageSubresourceLayers){VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
    b.dstSubresource = b.srcSubresource;
    b.srcOffsets[0] = (VkOffset3D){(int32_t)lround(sx * ssx), (int32_t)lround(sy * ssy), 0};
    b.srcOffsets[1] = (VkOffset3D){(int32_t)lround((sx + dw * du) * ssx), (int32_t)lround((sy + dh * dv) * ssy), 1};
    b.dstOffsets[0] = (VkOffset3D){(int32_t)lround(dx * dsx), (int32_t)lround(dy * dsy), 0};
    b.dstOffsets[1] = (VkOffset3D){(int32_t)lround((dx + dw) * dsx), (int32_t)lround((dy + dh) * dsy), 1};
    for (int k = 0; k < 2; k++) {   /* (inside both images) */
        if (b.srcOffsets[k].x < 0) b.srcOffsets[k].x = 0;
        if (b.srcOffsets[k].y < 0) b.srcOffsets[k].y = 0;
        if (b.srcOffsets[k].x > (int32_t)src->hw) b.srcOffsets[k].x = (int32_t)src->hw;
        if (b.srcOffsets[k].y > (int32_t)src->hh) b.srcOffsets[k].y = (int32_t)src->hh;
        if (b.dstOffsets[k].x > (int32_t)dst->hw) b.dstOffsets[k].x = (int32_t)dst->hw;
        if (b.dstOffsets[k].y > (int32_t)dst->hh) b.dstOffsets[k].y = (int32_t)dst->hh;
    }
    if (b.srcOffsets[0].x == b.srcOffsets[1].x || b.srcOffsets[0].y == b.srcOffsets[1].y || b.dstOffsets[0].x == b.dstOffsets[1].x ||
        b.dstOffsets[0].y == b.dstOffsets[1].y) { leave(); return; }
    VkCommandBuffer c = outside();
    vkCmdBlitImage(c, src->image, VK_IMAGE_LAYOUT_GENERAL, dst->image, VK_IMAGE_LAYOUT_GENERAL, 1, &b, linear ? VK_FILTER_LINEAR : VK_FILTER_NEAREST);
    sync_all(c);
    leave();
}

/* ---- the swap chain ------------------------------------------------------------------------------ */
static VkSwapchainKHR swapchain;
static VkImage *swap_images;
static VkSemaphore *swap_ready;   /* (per image: its frame's work is done, it may be shown) */
static u32 nswap, swap_cap, swap_w, swap_h;   /* (swap_cap: what the two arrays hold, grown to the images listed) */
static VkPresentModeKHR present_mode;

/* ---- how evenly the frames reach the display ------------------------------------------------- */
/* Judder that no setting removes is usually frames handed over unevenly: the display can only follow what it is
 * given. Each present's distance from the one before is collected and the status line reports the range and the worst
 * miss from 16.67 ms, so a log says whether the game's delivery is even before the driver or the panel is blamed. */
static u64 pres_last, pres_n, pres_min, pres_max, pres_sum, pres_worst;
static void present_spacing(void) {
    LARGE_INTEGER t, f;
    QueryPerformanceCounter(&t);
    QueryPerformanceFrequency(&f);
    u64 at = (u64)t.QuadPart;
    if (pres_last) {
        u64 t10u = (at - pres_last) * 100000 / (u64)f.QuadPart;   /* (10-microsecond units: 1667 = one 60 Hz frame) */
        if (t10u >= 500 && t10u <= 20000) {                        /* (5 to 200 ms: a running game, not a loading screen) */
            if (!pres_n || t10u < pres_min) pres_min = t10u;
            if (t10u > pres_max) pres_max = t10u;
            u64 dev = t10u > 1667 ? t10u - 1667 : 1667 - t10u;
            if (dev > pres_worst) pres_worst = dev;
            pres_sum += t10u;
            pres_n++;
        }
    }
    pres_last = at;
}
static void present_spacing_report(void) {
    if (!pres_n) return;
    fprintf(stderr, "[status] vulkan presents: %.2f ms apart on average over %llu frames, %.2f..%.2f ms, worst %.2f ms off a 60 Hz frame\n",
            (double)pres_sum / pres_n / 100.0, (unsigned long long)pres_n, pres_min / 100.0, pres_max / 100.0, pres_worst / 100.0);
    pres_n = pres_sum = pres_min = pres_max = pres_worst = 0;
}
/* A PC whose present step blocks (an Arc B580 at 15 frames a second in 0.6.4-rc.3: 43-61 ms in here every frame, the card and
 * the processor idle, and the log could not say in which call). Once per game: when PS_WINDOW of play in a row has its frames
 * more than PS_APART apart on average and more than PS_STEP of each inside the present step, the parts of that step are said.
 * Left out: a frame that comes more than PS_BREAK after the one before, or late while the window has not the focus or a match
 * loads (the window starts again there); a frame less than 5 ms after the one before is not counted. Costs a few looks at
 * the clock a frame; the focus is looked at for late frames only. SSBU_VK_PRESENT_TEST_MS=<ms>: a wait in the present, to test it. */
#define PS_WINDOW 10000000000ull
#define PS_APART 30000000ull
#define PS_STEP 20000000ull
#define PS_BREAK 250000000ull
enum { PS_BEFORE, PS_ACQUIRE, PS_RECORD, PS_SUBMIT, PS_SHOW, PS_AFTER, PS_PARTS };
typedef struct PresentSlow { u64 at, n, apart, waited, sum[PS_PARTS], most[PS_PARTS]; } PresentSlow;
/* One frame shown: t[0] the step's begin, t[1 + part] each part's end; `away`: its time says nothing. 1: slow, the numbers in s. */
static int present_slow_add(PresentSlow *s, const u64 t[1 + PS_PARTS], u64 waited, int away) {
    u64 apart = s->at ? t[1 + PS_SHOW] - s->at : 0, step = 0;
    s->at = t[1 + PS_SHOW];
    if (!apart || apart > PS_BREAK || (away && apart > PS_APART)) { u64 at = s->at; memset(s, 0, sizeof *s); s->at = at; return 0; }
    if (apart < 5000000) return 0;
    s->n++; s->apart += apart; s->waited += waited;
    for (int i = 0; i < PS_PARTS; i++) {
        u64 d = t[1 + i] - t[i];
        s->sum[i] += d;
        if (d > s->most[i]) s->most[i] = d;
    }
    if (s->apart < PS_WINDOW) return 0;
    for (int i = 0; i < PS_PARTS; i++) step += s->sum[i];
    if (s->apart > PS_APART * s->n && step > PS_STEP * s->n) return 1;
    u64 at = s->at; memset(s, 0, sizeof *s); s->at = at;
    return 0;
}
static u64 ps_t[1 + PS_PARTS];   /* (this frame's; [0] 0: no frame shown in it) */
static u32 present_test_ms(void) {
    static int ms = -1;
    if (ms < 0) { const char *e = getenv("SSBU_VK_PRESENT_TEST_MS"); ms = e && atoi(e) > 0 ? atoi(e) : 0; if (ms > 200) ms = 200; }
    return (u32)ms;
}
static void present_slow(u64 waited);   /* (after vk_present_) */
static int have_immediate, have_mailbox, recreate = 1, shown;
static VkFormat swap_format = VK_FORMAT_B8G8R8A8_UNORM;

static VkPresentModeKHR wanted_mode(void) {
    if ((display_present_flags() & 0x200u) && have_immediate) return VK_PRESENT_MODE_IMMEDIATE_KHR;   /* vrr, SSBU_SPEED: at once */
    /* (`display` pacing cannot see this monitor's refreshes - its panel is another card's - or its rate is no multiple
     * of 60: the swap chain's own wait for the vblank, FIFO, paces the frames instead; tear-free either way) */
    if (display_present_sync()) return VK_PRESENT_MODE_FIFO_KHR;
    if (have_mailbox) return VK_PRESENT_MODE_MAILBOX_KHR;   /* clock / display pacing: the newest frame at the next refresh */
    if (display_present_odd_rate()) return VK_PRESENT_MODE_FIFO_KHR;   /* (tear-free at 144/165 Hz without mailbox: gpu_display.c) */
    /* (#691: no mailbox - AMD's and Intel's drivers - on a borderless / full-screen window and a monitor faster than the
     * frame rate: FIFO, tear-free; immediate tore there. gpu_display.c display_fifo_tearfree) */
    if (display_fifo_tearfree()) return VK_PRESENT_MODE_FIFO_KHR;
    return have_immediate ? VK_PRESENT_MODE_IMMEDIATE_KHR : VK_PRESENT_MODE_FIFO_KHR;
}

static const char *mode_name(VkPresentModeKHR m) {
    return m == VK_PRESENT_MODE_IMMEDIATE_KHR ? "immediate" : m == VK_PRESENT_MODE_MAILBOX_KHR ? "mailbox" : "fifo";
}

static void destroy_swapchain(void) {
    if (!swapchain) return;
    vkDeviceWaitIdle(device);
    for (u32 i = 0; i < nswap; i++) vkDestroySemaphore(device, swap_ready[i], NULL);
    vkDestroySwapchainKHR(device, swapchain, NULL);
    swapchain = VK_NULL_HANDLE;
    nswap = 0;
}

/* (Re)made for the window's size now; 0 when the window has no size (minimized). */
static int make_swapchain(void) {
    destroy_swapchain();
    recreate = 0;
    u64 t0 = rt_clock_ns();
    VkSurfaceCapabilitiesKHR caps;
    if (vkGetPhysicalDeviceSurfaceCapabilitiesKHR(physical, vk_surface, &caps) != VK_SUCCESS) return 0;
    VkExtent2D ext = caps.currentExtent;
    if (ext.width == 0xFFFFFFFFu) {
        RECT r;
        GetClientRect(window, &r);
        ext.width = (uint32_t)(r.right - r.left);
        ext.height = (uint32_t)(r.bottom - r.top);
    }
    if (!ext.width || !ext.height) return 0;
    uint32_t count = caps.minImageCount + 1;
    if (count < 3) count = 3;
    if (caps.maxImageCount && count > caps.maxImageCount) count = caps.maxImageCount;
    present_mode = wanted_mode();
    VkSwapchainCreateInfoKHR sci = {VK_STRUCTURE_TYPE_SWAPCHAIN_CREATE_INFO_KHR, NULL, 0, vk_surface, count, swap_format,
                                    VK_COLOR_SPACE_SRGB_NONLINEAR_KHR, ext, 1, VK_IMAGE_USAGE_TRANSFER_DST_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT,
                                    VK_SHARING_MODE_EXCLUSIVE, 0, NULL, caps.currentTransform, VK_COMPOSITE_ALPHA_OPAQUE_BIT_KHR,
                                    present_mode, VK_TRUE, VK_NULL_HANDLE};
    if (!(caps.supportedUsageFlags & VK_IMAGE_USAGE_TRANSFER_SRC_BIT)) sci.imageUsage = VK_IMAGE_USAGE_TRANSFER_DST_BIT;
    VkResult r = vkCreateSwapchainKHR(device, &sci, NULL, &swapchain);
    if (r != VK_SUCCESS) {
        fprintf(stderr, "[vulkan] cannot make the swap chain (%ux%u, %s): %d\n", ext.width, ext.height, mode_name(present_mode), (int)r);
        swapchain = VK_NULL_HANDLE;
        return 0;
    }
    /* (all of its images listed: the count asked for is a least, a driver may make more, and any of them can be
     * acquired; the arrays grow to hold them) */
    uint32_t n = 0;
    r = vkGetSwapchainImagesKHR(device, swapchain, &n, NULL);
    if (r == VK_SUCCESS && n > swap_cap) {
        VkImage *images = realloc(swap_images, sizeof *images * n);
        if (images) swap_images = images;
        VkSemaphore *ready = images ? realloc(swap_ready, sizeof *ready * n) : NULL;
        if (ready) { swap_ready = ready; swap_cap = n; }
    }
    if (r == VK_SUCCESS && n && n <= swap_cap) r = vkGetSwapchainImagesKHR(device, swapchain, &n, swap_images);
    if (r != VK_SUCCESS || !n || n > swap_cap) {
        static int told;
        if (!told++)
            fprintf(stderr, "[vulkan] the swap chain (%ux%u, %s): its %u images cannot be listed (%d): no frames shown\n", ext.width, ext.height,
                    mode_name(present_mode), n, (int)r);
        vkDestroySwapchainKHR(device, swapchain, NULL);
        swapchain = VK_NULL_HANDLE;
        nswap = 0;
        return 0;
    }
    nswap = n;
    double took = (rt_clock_ns() - t0) / 1e9;   /* (the driver's work alone, a few ms) */
    if (took >= 1) fprintf(stderr, "[vulkan] the driver took %.1f s to make the swap chain\n", took);
    VkSemaphoreCreateInfo sem = {VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO, NULL, 0};
    for (u32 i = 0; i < nswap; i++) vkCreateSemaphore(device, &sem, NULL, &swap_ready[i]);
    swap_w = ext.width;
    swap_h = ext.height;
    static u32 told_w, told_h;
    static VkPresentModeKHR told_mode = (VkPresentModeKHR)-1;
    if (told_w != swap_w || told_h != swap_h || told_mode != present_mode) {
        /* (#691: why a card without mailbox presents as it does - the support question "it tears in full screen") */
        const char *why = "";
        if (!have_mailbox && !(display_present_flags() & 0x200u) && !display_present_sync())
            why = present_mode == VK_PRESENT_MODE_FIFO_KHR && display_fifo_tearfree() ? " (no mailbox on this card: FIFO, tear-free, the monitor is faster than the frame rate)"
                : present_mode == VK_PRESENT_MODE_IMMEDIATE_KHR ? " (no mailbox on this card: immediate; tear-free in a window, may tear borderless or full screen at a monitor no faster than the frame rate)"
                : "";
        fprintf(stderr, "[vulkan] swap chain %ux%u, %u images, %s%s\n", swap_w, swap_h, nswap, mode_name(present_mode), why);
        told_w = swap_w; told_h = swap_h; told_mode = present_mode;
    }
    return 1;
}

/* ---- pictures to files: SSBU_CAPTURE, F3 --------------------------------------------------------- */
typedef struct Readback { VkBuffer buffer; VkDeviceMemory memory; u32 w, h; VkFormat format; char path[1024]; } Readback;

/* A copy of an image (8-bit RGBA or BGRA, in the general layout) into a buffer the CPU can read, recorded now. */
static int readback_image(VkImage image, VkFormat format, u32 w, u32 h, Readback *rb, const char *path) {
    if (format != VK_FORMAT_R8G8B8A8_UNORM && format != VK_FORMAT_B8G8R8A8_UNORM) return 0;
    VkBufferCreateInfo bci = {VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, NULL, 0, (VkDeviceSize)w * h * 4, VK_BUFFER_USAGE_TRANSFER_DST_BIT,
                              VK_SHARING_MODE_EXCLUSIVE, 0, NULL};
    if (vkCreateBuffer(device, &bci, NULL, &rb->buffer) != VK_SUCCESS) return 0;
    VkMemoryRequirements mr;
    vkGetBufferMemoryRequirements(device, rb->buffer, &mr);
    int type = memory_type(mr.memoryTypeBits, VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
    VkMemoryAllocateInfo mai = {VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, NULL, mr.size, (uint32_t)type};
    if (type < 0 || vkAllocateMemory(device, &mai, NULL, &rb->memory) != VK_SUCCESS) { vkDestroyBuffer(device, rb->buffer, NULL); return 0; }
    vkBindBufferMemory(device, rb->buffer, rb->memory, 0);
    VkBufferImageCopy region = {0, 0, 0, {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1}, {0, 0, 0}, {w, h, 1}};
    VkCommandBuffer c = outside();
    vkCmdCopyImageToBuffer(c, image, VK_IMAGE_LAYOUT_GENERAL, rb->buffer, 1, &region);
    sync_all(c);
    rb->w = w; rb->h = h; rb->format = format;
    snprintf(rb->path, sizeof rb->path, "%s", path);
    return 1;
}
static int readback(Surface *s, Readback *rb, const char *path) { return readback_image(s->image, s->storage, s->hw, s->hh, rb, path); }

/* (once the frame's work is done) the buffer as a 24-bit BMP, then let go. */
static void readback_save(Readback *rb) {
    const u8 *px = NULL;
    if (vkMapMemory(device, rb->memory, 0, VK_WHOLE_SIZE, 0, (void **)&px) == VK_SUCCESS) {
        FILE *f = fopen(rb->path, "wb");
        u32 row = (rb->w * 3 + 3) & ~3u, size = 54 + row * rb->h;
        if (f) {
            u8 h[54] = {'B', 'M'};
            memcpy(h + 2, &size, 4);
            h[10] = 54; h[14] = 40;
            memcpy(h + 18, &rb->w, 4);
            memcpy(h + 22, &rb->h, 4);
            h[26] = 1; h[28] = 24;
            fwrite(h, 1, 54, f);
            u8 *line = calloc(1, row);
            int bgra = rb->format == VK_FORMAT_B8G8R8A8_UNORM;
            for (u32 y = rb->h; line && y-- > 0;) {   /* (bottom up) */
                const u8 *p = px + (size_t)y * rb->w * 4;
                for (u32 x = 0; x < rb->w; x++) {
                    line[x * 3 + 0] = p[x * 4 + (bgra ? 0 : 2)];
                    line[x * 3 + 1] = p[x * 4 + 1];
                    line[x * 3 + 2] = p[x * 4 + (bgra ? 2 : 0)];
                }
                fwrite(line, 1, row, f);
            }
            free(line);
            fclose(f);
            fprintf(stderr, "[vulkan] picture %ux%u saved: %s\n", rb->w, rb->h, rb->path);
        }
        vkUnmapMemory(device, rb->memory);
    }
    vkDestroyBuffer(device, rb->buffer, NULL);
    vkFreeMemory(device, rb->memory, NULL);
}

/* SSBU_CAPTURE=<dir> (with SSBU_CAPTURE_MAX, SSBU_CAPTURE_EVERY, and SSBU_CAPTURE_FROM / SSBU_CAPTURE_TO, a span of
 * a test fight's frames), as gpu_d3d11.c: the path of this frame's picture, or NULL. The same fight frame captured
 * under both back ends compares their pictures. */
extern volatile long long test_fight_frame;
static const char *capture_path(char *path, size_t size) {
    static const char *dir;
    static int checked, count, most = 40;
    static u64 last, every = 3000000000ull;
    static long long from, to;
    if (!checked++) {
        dir = getenv("SSBU_CAPTURE");
        if (getenv("SSBU_CAPTURE_MAX")) most = atoi(getenv("SSBU_CAPTURE_MAX"));
        if (getenv("SSBU_CAPTURE_EVERY")) every = (u64)(atof(getenv("SSBU_CAPTURE_EVERY")) * 1e9);
        if (getenv("SSBU_CAPTURE_FROM")) from = atoll(getenv("SSBU_CAPTURE_FROM"));
        if (getenv("SSBU_CAPTURE_TO")) to = atoll(getenv("SSBU_CAPTURE_TO"));
    }
    if (!dir || !*dir || count >= most || rt_now_ns() - last < every) return NULL;
    static long long fought;   /* (the fight's last frame: the span goes on after it ends - TIME!, GAME!) */
    if (test_fight_frame) fought = test_fight_frame;
    if ((from && fought < from) || (to && fought > to)) return NULL;
    last = rt_now_ns();
    snprintf(path, size, "%s/vk_frame_%03d.bmp", dir, count);
    if (test_fight_frame) fprintf(stderr, "[capture] vk_frame_%03d.bmp at fight frame %lld\n", count, test_fight_frame);
    count++;
    return path;
}

/* ---- frames shown ------------------------------------------------------------------------------- */
static void submit(VkSemaphore wait, VkSemaphore signal) {
    Frame *f = &frames[frame_at];
    rec_drain();
    end_rendering();
    if (!f->recording) cmd();
    gpu_time_mark(f, f->cmd, 1);
    ft_end(f);
    check(vkEndCommandBuffer(f->cmd), "ending a frame's commands");
    f->recording = 0;
    vkResetFences(device, 1, &f->done);
    VkPipelineStageFlags stage = VK_PIPELINE_STAGE_TRANSFER_BIT;
    VkSubmitInfo si = {VK_STRUCTURE_TYPE_SUBMIT_INFO, NULL, wait ? 1u : 0u, &wait, &stage, 1, &f->cmd, signal ? 1u : 0u, &signal};
    VkResult r = vkQueueSubmit(queue, 1, &si, f->done);
    static long long lose = -1;
    if (lose < 0) { const char *e = getenv("SSBU_VK_TEST_LOST"); lose = e ? atoll(e) : 0; }
    if (lose > 0 && (long long)f->serial >= lose) r = VK_ERROR_DEVICE_LOST;   /* (a test: as if the device was lost here) */
    check(r, "submitting a frame");
    f->submitted = 1;
    f->submitted_ns = rt_clock_ns();
}

static void pipeline_cache_tick(void);
static void vk_warm_gate(void);   /* (the shader loading at the first present) */
static int vk_gated;   /* (the first present's shader loading done: what is made from here on is made during play) */
static void residents_retire(void);
static void vk_present_(u64 guest, u32 width, u32 height);
static void textures_give_back(void);   /* (with the texture cache) */
static void trial_passed(void), trial_closed(void);
static volatile u64 shown_last;   /* (rt_clock_ns at the last frame shown) */
static int compose(VkCommandBuffer c, Surface *src, int show_overlay, const char *detail);
static const char *vk_detail(int details);
static VkImage win_image;
static u32 win_w, win_h;
static int depth_sampling;
static volatile u64 vk_last_guest;   /* (vk_present_again) the frame shown last */
static volatile LONG vk_presented_once;
static void vk_present(u64 guest, u32 width, u32 height) {
    u64 t0 = rt_clock_ns(), w0 = vk_ns_wait;
    vk_last_guest = guest;
    vk_presented_once = 1;
    memset(ps_t, 0, sizeof ps_t);
    vk_present_(guest, width, height);
    u64 t1 = rt_clock_ns();
    InterlockedAdd64((volatile LONG64 *)&vk_ns_present, (LONG64)(t1 - t0));
    if (ps_t[1 + PS_SHOW]) { ps_t[0] = t0; ps_t[1 + PS_AFTER] = t1; present_slow(vk_ns_wait - w0); }
}
static void lost_guests(void);
static void present_slow(u64 waited) {
    static PresentSlow s;
    static int said;
    if (said) return;
    int late = s.at && ps_t[1 + PS_SHOW] - s.at > PS_APART;
    if (!present_slow_add(&s, ps_t, waited, late && (!gfx_window_focused() || perf_loading()))) return;
    said = 1;
    static const char *const modes[] = {"windowed", "borderless", "fullscreen"}, *const paces[] = {"clock", "vrr", "display"};
    DisplaySettings d;
    display_settings(&d);
    double n = (double)s.n * 1e6;
    u64 step = 0;
    for (int i = 0; i < PS_PARTS; i++) step += s.sum[i];
#define PS(p) s.sum[p] / n, s.most[p] / 1e6
    fprintf(stderr, "[vulkan] slow presents: %.1f ms apart over %llu frames, %.1f ms of it in the present step (average / longest ms: before %.1f / %.1f, "
                    "acquire %.1f / %.1f, recording %.1f / %.1f, submit %.1f / %.1f, vkQueuePresentKHR %.1f / %.1f, after %.1f / %.1f; waiting for the GPU %.1f); "
                    "swap chain %ux%u %s, %u images, %s, %d Hz monitor, %s pacing\n",
            s.apart / n, (unsigned long long)s.n, step / n, PS(PS_BEFORE), PS(PS_ACQUIRE), PS(PS_RECORD), PS(PS_SUBMIT), PS(PS_SHOW), PS(PS_AFTER), s.waited / n,
            swap_w, swap_h, mode_name(present_mode), nswap, (unsigned)d.mode < 3 ? modes[d.mode] : "?", display_fifo_tearfree_hz(),
            (unsigned)d.pacing < 3 ? paces[d.pacing] : "?");
#undef PS
    lost_guests();
}
void hitch_present(void);   /* debug_profile.c (SSBU_HITCH's frame accounting, as gpu_d3d11.c's present) */
void watchdog_frame(void);   /* debug_watchdog.c (the freeze watchdog's "a frame was shown", without starting it: once the rollback
                              * code had started it, a Vulkan game that kept drawing wrote freeze reports and minidumps 5, 30 and
                              * 120 s into every online match; offline it stays off on Vulkan, as before) */
static void vk_present_(u64 guest, u32 width, u32 height) {
    (void)width; (void)height;
    enter();
    /* (motion replay: the picture shown is drawn in a frame of the present lane - the drawing's frame holds the picture being
     * drawn, whose work is run again, and its open rendering stays open for it) */
    int lane = lanes;
    u32 lane_gpu_at = frame_at;
    char lane_rp[sizeof rp];
    if (lane) {
        rec_drain();
        memcpy(lane_rp, &rp, sizeof rp);
        rp.active = 0;
        gpu_at_saved = frame_at;
        in_present_lane = 1;
        frame_at = pres_at;
    }
    { void gpu_lat_shown_note(u64 g); gpu_lat_shown_note(guest); }   /* (SSBU_LAT_TRACE: the picture's logic frame, gpu.c) */
    watchdog_frame();
    hitch_present();
    gfx_stat_presented++;
    shown_last = rt_clock_ns();   /* (trial_closed) */
    if (gfx_stat_presented == 600) trial_passed();   /* (renderer = auto: past its first seconds) */
    unsigned bw, bh;
    if (display_take_size(&bw, &bh)) recreate = 1;   /* the window's new size (F11, a drag) */
    if (swapchain && wanted_mode() != present_mode) recreate = 1;
    if (recreate) {
        /* (the frame's work so far goes first: making a swap chain waits for the GPU) */
        if (frames[frame_at].recording) { submit(VK_NULL_HANDLE, VK_NULL_HANDLE); ft_forget(&frames[frame_at]); frame_at = slot_next(frame_at); }
        make_swapchain();
    }
    Frame *f = &frames[frame_at];
    VkCommandBuffer c = outside();
    uint32_t index = 0;
    ps_t[1 + PS_BEFORE] = rt_clock_ns();
    VkResult ar = swapchain ? vkAcquireNextImageKHR(device, swapchain, UINT64_MAX, f->acquired, VK_NULL_HANDLE, &index) : VK_ERROR_OUT_OF_DATE_KHR;
    ps_t[1 + PS_ACQUIRE] = rt_clock_ns();
    int showing = ar == VK_SUCCESS || ar == VK_SUBOPTIMAL_KHR;
    if (ar == VK_SUBOPTIMAL_KHR || ar == VK_ERROR_OUT_OF_DATE_KHR) recreate = 1;
    Surface *src = find_color(guest);
    Readback shot[4];
    int nshots = 0;
    char path[1024], window_path[1024] = "";
    LONG keys = (LONG)gfx_take_hotkeys();
    /* the overlay (F1, F2 its details) and the settings menu (Esc), as gpu_d3d11.c has them */
    static int overlay = -1, details;
    if (overlay < 0) {
        overlay = getenv("SSBU_OVERLAY") ? atoi(getenv("SSBU_OVERLAY")) != 0 : display_overlay();
        details = overlay == 2;
    }
    if (keys & 1) overlay = !overlay;
    if (keys & 2) { details = !details; overlay = 1; }
    menu_overlay_details(&details);
    int menu_shot = menu_frame(&overlay, (keys & 4) != 0) & MENU_SHOT;
    if (menu_shot) keys &= ~4;
    if (keys & 16) {   /* F5: depth buffers sampled as textures, or not */
        if (depth_sampling < 0) depth_sampling = !getenv("SSBU_NO_DEPTH_SAMPLING");
        depth_sampling = !depth_sampling;
        tex_gen++;
        fprintf(stderr, "[gfx] depth sampling %s (F5)\n", depth_sampling ? "on" : "off");
    }
    static double profile_at = -1;   /* SSBU_PROFILE_AT: the second to start one at (debug runs), as gpu_d3d11.c */
    if (profile_at == -1) profile_at = getenv("SSBU_PROFILE_AT") ? atof(getenv("SSBU_PROFILE_AT")) : -2;
    if (profile_at >= 0 && rt_now_ns() > (u64)(profile_at * 1e9)) { profile_at = -2; keys |= 32; }
    if (keys & 32) profile_start(10.0);   /* F6: the sampling profiler */
    match_out_tick();
    if (keys & 256) aspect_pick_next();   /* F9: the next kind of 2D draw left unsqueezed (gpu_aspect.c) */
    if (src && capture_path(path, sizeof path) && readback(src, &shot[nshots], path)) {
        nshots++;
        if (getenv("SSBU_CAPTURE_WINDOW")) {   /* (the window's picture too, overlay and menu included) */
            snprintf(window_path, sizeof window_path, "%s", path);
            char *f = strstr(window_path, "vk_frame_");
            if (f) memcpy(f, "vk_windw_", 9);
        }
    }
    {   /* F3 with motion replay on: the game's picture and its pictures between, one 60 Hz frame's - saved once the last of them
         * is shown (all of them run by then); 4 at most */
        static int shot_set = -1;
        int set = -1, kk = -1;
        if (lanes && guest >= RP_TOKEN(0, 0) && guest < RP_TOKEN(RSETS, 0)) { set = (int)((guest - RP_TOKEN(0, 0)) / 16); kk = (int)((guest - RP_TOKEN(0, 0)) % 16); }
        if (set >= 0 && (keys & 4)) { shot_set = set; keys &= ~4; }
        if (!lanes) shot_set = -1;
        if (shot_set >= 0 && set == shot_set && kk == rs_n[set]) {
            CreateDirectoryA("screenshots", NULL);
            SYSTEMTIME st;
            GetLocalTime(&st);
            int saved = 0;
            for (int k = 0; k <= rs_n[set] && nshots < 4; k++) {
                Surface *ss = find_color(RP_TOKEN(set, k));
                if (!ss) continue;
                snprintf(path, sizeof path, "screenshots/ssbu_%04u%02u%02u_%02u%02u%02u_%03u_replay%d.bmp", st.wYear, st.wMonth, st.wDay, st.wHour,
                         st.wMinute, st.wSecond, st.wMilliseconds, k);
                if (readback(ss, &shot[nshots], path)) { nshots++; saved++; }
            }
            fprintf(stderr, "[replay] F3: the game's picture and %d pictures between saved (screenshots, _replay0 the game's own)\n", saved - 1);
            shot_set = -1;
        }
    }
    if (src && (keys & 4)) {   /* F3: the picture as the game drew it */
        CreateDirectoryA("screenshots", NULL);
        SYSTEMTIME st;
        GetLocalTime(&st);
        snprintf(path, sizeof path, "screenshots/ssbu_%04u%02u%02u_%02u%02u%02u_%03u.bmp", st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute,
                 st.wSecond, st.wMilliseconds);
        if (readback(src, &shot[nshots], path)) nshots++;
    }
    if (showing) {
        VkImage img = swap_images[index];
        VkImageSubresourceRange range = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        int composed = compose(c, src, overlay, vk_detail(details));
        if (composed && window_path[0] && readback_image(win_image, swap_format, win_w, win_h, &shot[nshots], window_path)) nshots++;
        if (composed && menu_shot) {   /* F3 with the settings menu open: the window as it is, menu and all */
            CreateDirectoryA("screenshots", NULL);
            SYSTEMTIME st;
            GetLocalTime(&st);
            snprintf(path, sizeof path, "screenshots/ssbu_%04u%02u%02u_%02u%02u%02u_%03u_menu.bmp", st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute,
                     st.wSecond, st.wMilliseconds);
            if (readback_image(win_image, swap_format, win_w, win_h, &shot[nshots], path)) nshots++;
        }
        c = cmd();
        image_layout(c, img, VK_IMAGE_ASPECT_COLOR_BIT, VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL);
        VkClearColorValue black = {{0, 0, 0, 1}}, grey = {{0.1f, 0.1f, 0.12f, 1}};
        if (composed) {   /* the window's picture into the swap chain image */
            VkImageCopy ic = {{VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1}, {0, 0, 0}, {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1}, {0, 0, 0}, {win_w, win_h, 1}};
            vkCmdCopyImage(c, win_image, VK_IMAGE_LAYOUT_GENERAL, img, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &ic);
        } else vkCmdClearColorImage(c, img, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, src ? &black : &grey, 1, &range);
        if (!composed && src && (features_of(src->storage) & VK_FORMAT_FEATURE_BLIT_SRC_BIT) && src->klass == CLASS_FLOAT) {
            /* the picture into the window: 16:9, centred, black around it (bilinear) */
            unsigned fx, fy, fw, fh;
            display_fit(swap_w, swap_h, &fx, &fy, &fw, &fh);
            sync_all(c);
            VkImageBlit b;
            memset(&b, 0, sizeof b);
            b.srcSubresource = (VkImageSubresourceLayers){VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
            b.dstSubresource = b.srcSubresource;
            b.srcOffsets[1] = (VkOffset3D){(int32_t)src->hw, (int32_t)src->hh, 1};
            b.dstOffsets[0] = (VkOffset3D){(int32_t)fx, (int32_t)fy, 0};
            b.dstOffsets[1] = (VkOffset3D){(int32_t)(fx + fw), (int32_t)(fy + fh), 1};
            vkCmdBlitImage(c, src->image, VK_IMAGE_LAYOUT_GENERAL, img, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &b, VK_FILTER_LINEAR);
        }
        image_layout(c, img, VK_IMAGE_ASPECT_COLOR_BIT, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, VK_IMAGE_LAYOUT_PRESENT_SRC_KHR);
        ps_t[1 + PS_RECORD] = rt_clock_ns();
        submit(f->acquired, swap_ready[index]);
        if (ft_pool) ft_present[f - frames] = 1;
        VkPresentInfoKHR pi = {VK_STRUCTURE_TYPE_PRESENT_INFO_KHR, NULL, 1, &swap_ready[index], 1, &swapchain, &index, NULL};
        if (!vk_gated) { vk_warm_gate(); vk_gated = 1; }   /* (the first present: the warm start's pipelines made first) */
        display_before_present();   /* (gpu_display.c: the loading animation stops) */
        ps_t[1 + PS_SUBMIT] = rt_clock_ns();
        if (present_test_ms()) Sleep(present_test_ms());
        VkResult pr = vkQueuePresentKHR(queue, &pi);
        ps_t[1 + PS_SHOW] = rt_clock_ns();
        present_spacing();
        if (pr == VK_SUBOPTIMAL_KHR || pr == VK_ERROR_OUT_OF_DATE_KHR) recreate = 1;
        else check(pr, "showing a frame");
        if ((pr == VK_SUCCESS || pr == VK_SUBOPTIMAL_KHR) && !shown++) display_show_window();
    } else {
        vk_stat_presents_skipped++;
        /* (a first frame with no window to show it in - started minimized, a locked PC - too: until the gate every warm thread
         * works as if something waited for it, and that went on through the fights) */
        if (!vk_gated) { vk_warm_gate(); vk_gated = 1; }
        display_frame_unshown();   /* (gpu_display.c, SSBU_LOADING_ANIM_STOP: the loading animation stops here too) */
        submit(VK_NULL_HANDLE, VK_NULL_HANDLE);
        if (ft_pool) ft_present[f - frames] = 1;
        if (!shown) display_show_window();   /* (a window with no size yet: shown, so it gets one) */
    }
    if (nshots) {
        check(vkWaitForFences(device, 1, &f->done, VK_TRUE, UINT64_MAX), "waiting for a picture");
        for (int i = 0; i < nshots; i++) readback_save(&shot[i]);
    }
    if (lane) {   /* (motion replay: back to the drawing's frame, its open rendering as it was) */
        pres_at = slot_next(frame_at);
        frame_at = lane_gpu_at;
        memcpy(&rp, lane_rp, sizeof rp);
        in_present_lane = 0;
    } else frame_at = (frame_at + 1) % nframes;
    /* A new picture shape (gpu_display.c, display_aspect_take): the 16:9-shaped targets made again at its width.
     * A new render scale (menu, window size; never inside an online fight, where a hitch is both players'):
     * every target made again. Only those whose size changes: one the game drew once keeps its picture. */
    int new_shape = display_aspect_take();
    float scale = scale_wanted();
    int new_scale = scale != render_scale && !(game_fight_on() && net_match_now());
    if (new_scale) {
        fprintf(stderr, "[vulkan] render scale now %.3g%s (was %.3g)\n", scale, display_render_scale() == 0 ? " (auto)" : "", render_scale);
        render_scale = scale;
    }
    if (new_shape || new_scale)
        for (u32 i = 0; i < nsurfaces; i++) {
            u32 w, h;
            if (!surfaces[i].image) continue;
            scaled_size(surfaces[i].width, surfaces[i].height, &w, &h);
            if (w != surfaces[i].hw || h != surfaces[i].hh) release_surface(&surfaces[i]);
        }
    textures_give_back();
    if (match_under_way()) chunk_spare();
    residents_retire();
    pipeline_cache_tick();
    leave();
}

/* ---- draws (the plan's step 5) ---------------------------------------------------------------------
 * The same decisions as gpu_d3d11.c's d3d11_draw: the same shaders (gpu_shader.c's HLSL, compiled by fxc
 * to DXBC and kept in the same disk cache, then gpu_spirv.c's SPIR-V), the same per-draw parameters
 * (DrawParams: vertex pulling, the clip-space fix-up, the render scale), the same constant buffer,
 * vertex stream and storage buffer contents, the same textures and samplers and the same fixed-function
 * state. Where Direct3D 11 needs a trick Vulkan has the thing itself: two-sided stencil with references
 * and masks of its own (the dynamic state has front and back), block-compressed textures of any size.
 * Buffers go into each frame's upload memory, as few times as it can: the same range once a submission
 * (note_wrote's counts say whether the GPU's own commands wrote it since), a constant buffer slot's bytes
 * compared with what it had last, 64 KB constant buffers read in shared 128 KB windows, constant buffers
 * of the write-watched area kept in buffers of their own (gpu_d3d11.c's kept ones). Shaders and
 * pipelines are made by the makers, the draw skipped meanwhile as gpu_d3d11.c's are. 1D textures
 * get 1D images of their own, depth textures in guest memory 32-bit float depth images. */
extern u64 gpu_stat_batches;   /* (gpu.c: submissions so far) */

static VkPhysicalDeviceLimits limits;
static VkPhysicalDeviceFeatures enabled;
static int have_mirror_clamp;
static VkDescriptorSetLayout gfx_set_layout, cs_set_layout;
static VkPipelineLayout gfx_layout, cs_layout;
static VkPipelineCache pipeline_cache;
static char pipeline_cache_path[1024];
#define OLD_CACHE_MB 32
/* (SSBU_VK_CACHE_DROP: pipeline_cache_drop, below) Every use of pipeline_cache - the five pipeline makers, the saves - holds
 * pc_lock shared; the cache is swapped for another, and destroyed, only under it held exclusive. */
static SRWLOCK pc_lock = SRWLOCK_INIT;
static VkPipelineCache pc_use(void) { AcquireSRWLockShared(&pc_lock); return pipeline_cache; }
static void pc_done(void) { ReleaseSRWLockShared(&pc_lock); }
/* The cache is never taken out of the driver (vkGetPipelineCacheData, a save) while the driver makes a pipeline: on an RTX 3060
 * its compiler crashed within some 30 ms of a save's start (23/12). Every maker goes through pc_make_begin; a save first asks for
 * room (pc_hold 1: the warm threads take no new one), waits a moment for those being made (SAVE_WAIT_MS), and has the driver for
 * itself only while it copies the cache (pc_hold 2), not while it writes the file. A pipeline a draw asked for goes first: the
 * save gives way, and is tried again some seconds later. In a fight nobody waits, nor does the drawing thread ever.
 * SSBU_VK_SAVE_APART=0: as before. */
#define SAVE_WAIT_MS 1000
#define SAVE_AGAIN_MS 5000
#define SAVE_CLOSE_MS 10000   /* (at the close, where nothing plays any more) */
enum { MAKE_DRAWING, MAKE_DRAWN, MAKE_WARM };   /* (the drawing thread itself, a maker for a draw, the warm start) */
static volatile LONG pc_makes, pc_hold, pc_ending;   /* (pc_ending: the game is being closed) */
static volatile LONG64 pc_made;   /* (pipelines made into our cache, of any kind) */
static int save_apart(void) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_VK_SAVE_APART"); on = !(e && *e == '0'); }
    return on;
}
static VkPipelineCache pc_make_begin(int who) {
    for (;;) {
        InterlockedIncrement(&pc_makes);
        if (!pc_hold || who == MAKE_DRAWING || (fight_now() && !pc_ending)) break;
        if (who == MAKE_DRAWN && InterlockedCompareExchange(&pc_hold, 0, 1) == 1) break;   /* (the save gives way) */
        InterlockedDecrement(&pc_makes);
        while (pc_hold && !(fight_now() && !pc_ending)) Sleep(1);
    }
    return pc_use();
}
static void pc_make_end(int ours) {   /* (ours: one more is in our cache - counted before the cache can be swapped, pc_drop) */
    if (ours) InterlockedIncrement64(&pc_made);
    pc_done();
    InterlockedDecrement(&pc_makes);
}
static int match_no_save(void);
#define SAVE_FIRM 1
#define SAVE_ASK 2
/* (a save) Room in the driver, within ms: 1, then pc_save_end; 0: not now. firm: 0 gives way to a draw and to a match that is set up,
 * SAVE_FIRM does not, SAVE_ASK (pc_all_saved, in a match's loading) to a draw alone. */
static int pc_save_begin(u32 ms, int firm) {
    if (!save_apart()) return 1;
    u64 t0 = GetTickCount64();
    do {
        if (InterlockedCompareExchange(&pc_hold, 1, 0)) { Sleep(1); continue; }   /* (another save) */
        while (pc_hold == 1 && pc_makes && GetTickCount64() - t0 < ms && (firm || !match_no_save())) Sleep(1);
        if (!firm && match_no_save()) { InterlockedCompareExchange(&pc_hold, 0, 1); return 0; }
        if (InterlockedCompareExchange(&pc_hold, 2, 1) == 1) {
            for (int k = 0; k < 20 && pc_makes; k++) Sleep(1);   /* (one that saw it just before) */
            if (!pc_makes) return 1;
            InterlockedExchange(&pc_hold, 0);
        } else if (firm != SAVE_FIRM) return 0;
    } while (GetTickCount64() - t0 < ms);
    return 0;
}
static void pc_save_end(void) { if (save_apart()) InterlockedExchange(&pc_hold, 0); }
static VkBuffer dummy_buffer;
static VkBufferView dummy_texels;
static Alloc dummy_buffer_mem;
static VkImage dummy_images[3];      /* 1D, 2D (six layers), 3D */
static Alloc dummy_image_mem[3];
static VkImageView dummy_views[8];   /* by TEX_* (TEX_ARRAY_3D: none) */
static VkSampler default_sampler, default_compare;

/* Return guest address g if [va, va + size) maps contiguously from g; skip the second walk inside one 4 KB page. */
static inline u64 gpu_va_contig(u64 va, u64 size) {
    if (!size) return 0;
    u64 g = gpu_va_to_guest(va);
    if (!g) return 0;
    if ((va & 0xFFF) + size <= 0x1000) return g;
    return gpu_va_to_guest(va + size - 1) == g + size - 1 ? g : 0;
}

/* ---- guest memory that is gone ------------------------------------------------------------------------
 * A GPU address can still map guest memory the game has given back (svc UnmapPhysicalMemory decommits it;
 * hle_nv.c's gpu_memory_unmapping drains the queue only when the memory held a live nvmap allocation). NVN
 * binds 64 KB for a program's constants and a binding often runs past what the game still has there: the
 * shader never reads that part, but the copies below take all of it, and the read of a decommitted page
 * ended the game on the gpu thread (0.5.1's crash reports: memcpy from upload / read_gpu, "reading address
 * 0x60........", "the page is reserved, not committed"). So every read of guest memory for an upload is
 * guarded: a page that is gone reads as zeros, as an unmapped one does. A page found gone is remembered for
 * the rest of the submission (each thread its own list), so a binding drawn again and again faults once a
 * submission, not at every draw. */
extern __declspec(thread) int rt_probing;   /* (host.c: the crash handler leaves a fault to us) */
static __declspec(noinline) void guest_copy_raw(void *dst, const void *src, size_t n) { memcpy(dst, src, n); }
static __declspec(noinline) int guest_cmp_raw(const void *a, const void *b, size_t n) { return memcmp(a, b, n); }
static u64 vk_stat_gone_reads;   /* (reads that found guest memory gone: the status lines) */
static _Thread_local struct { u64 batch, fault; u32 n; uintptr_t page[32]; } gone;   /* (host pages found gone in submission `batch`) */

#ifdef _WIN32
static int gone_filter(EXCEPTION_POINTERS *e) {
    EXCEPTION_RECORD *r = e->ExceptionRecord;
    if (r->ExceptionCode != EXCEPTION_ACCESS_VIOLATION) return EXCEPTION_CONTINUE_SEARCH;
    gone.fault = r->NumberParameters >= 2 ? (u64)r->ExceptionInformation[1] : 0;
    return EXCEPTION_EXECUTE_HANDLER;
}
#endif
static void gone_fresh(void) {
    if (gone.batch != gpu_stat_batches) { gone.batch = gpu_stat_batches; gone.n = 0; }
}
static void gone_note(void) {
    if (++vk_stat_gone_reads <= 3)
        fprintf(stderr, "[vulkan] a GPU binding reaches guest memory the game gave back (host %#llx): read as zeros (%llu so far)\n",
                (unsigned long long)gone.fault, (unsigned long long)vk_stat_gone_reads);
    gone_fresh();
    if (gone.fault && gone.n < sizeof gone.page / sizeof *gone.page) gone.page[gone.n++] = (uintptr_t)gone.fault >> 12;
}
/* Whether host memory [p, p + n) holds a page found gone in this submission. */
static int gone_in(const void *p, size_t n) {
    if (gone.batch != gpu_stat_batches || !gone.n || !n) return 0;
    uintptr_t lo = (uintptr_t)p >> 12, hi = ((uintptr_t)p + n - 1) >> 12;
    for (u32 i = 0; i < gone.n; i++)
        if (gone.page[i] >= lo && gone.page[i] <= hi) return 1;
    return 0;
}
#ifndef _WIN32
#include "linux/include/read_guard.h"
#endif
/* n bytes of guest memory at host address src into dst: 0 (dst partly written) if any of it is gone. */
static int guest_read(void *dst, const void *src, size_t n) {
    volatile int ok = 1;
    int was = rt_probing;
    rt_probing = 1;
#ifndef _WIN32
    if (!(ok = rt_guarded(dst, src, n, 0, NULL))) gone.fault = rt_read_guard.fault;
#else
    __try {
        guest_copy_raw(dst, src, n);   /* (a call of its own: a fault inside __try is only caught reliably in a callee) */
    } __except (gone_filter(GetExceptionInformation())) {
        ok = 0;
    }
#endif
    rt_probing = was;
    if (!ok) gone_note();
    return ok;
}
/* Whether a (a host copy) holds the n bytes of guest memory at src: 0 if they differ or some are gone. */
static int guest_same(const void *a, const void *src, size_t n) {
    if (gone_in(src, n)) return 0;
    volatile int same = 0, ok = 1;
    int was = rt_probing;
    rt_probing = 1;
#ifndef _WIN32
    int eq = 0;
    if (!(ok = rt_guarded((void *)a, src, n, 1, &eq))) gone.fault = rt_read_guard.fault;
    same = eq;
#else
    __try {
        same = !guest_cmp_raw(a, src, n);
    } __except (gone_filter(GetExceptionInformation())) {
        ok = 0;
    }
#endif
    rt_probing = was;
    if (!ok) { gone_note(); return 0; }
    return same;
}

/* Copy guest GPU memory [va, va + size) into dst (zeros where unmapped or gone), as gpu_d3d11.c's read_gpu. */
static void read_gpu(u64 va, u32 size, void *dst) {
    if (!size) return;
    u64 g = gpu_va_contig(va, size);
    if (g && !gone_in(P(void, g), size) && guest_read(dst, P(void, g), size)) return;
    for (u32 done = 0; done < size;) {   /* (page by page: not one mapping, or some of it gone) */
        u32 n = 0x1000 - (u32)((va + done) & 0xFFF);
        if (n > size - done) n = size - done;
        u64 p = gpu_va_to_guest(va + done);
        if (!p || gone_in(P(void, p), n) || !guest_read((u8 *)dst + done, P(void, p), n)) memset((u8 *)dst + done, 0, n);
        done += n;
    }
}

static void kept_written(u64 lo, u64 hi);
/* Writes of the GPU's own commands counted by (hashed) 64 KB block of guest memory, and those of no known
 * place: an upload is the same while the counts over its blocks are (a log of the last writes, as
 * gpu_d3d11.c's, overflows: a frame's constant buffer loads are many thousands). */
static u32 block_gen[1 << 16];
static u64 any_gen;
#define WROTE_LOG 256
static struct { u64 lo, hi; } wrote_log[WROTE_LOG];
static u64 write_seq, any_wseq;
static u64 block_wseq[1 << 16];
#define KEPT_BLOCK(block) ((u32)((u64)(block) * 0x9E3779B97F4A7C15ull >> 48))
static u64 writes_over(u64 g, u64 size) {
    u64 h = any_gen;
    for (u64 b = g >> 16; b <= (g + size - 1) >> 16; b++) h = h * 0x100000001B3ull + block_gen[KEPT_BLOCK(b)];
    return h;
}
static int unwritten_since(u64 seq, u64 g, u64 size) {
    if (seq == write_seq) return 1;
    if (seq < any_wseq || !g || !size) return 0;
    if (write_seq - seq <= WROTE_LOG) {
        u64 end = g + size;
        for (u64 s = seq; s < write_seq; s++) {
            u64 lo = wrote_log[s & (WROTE_LOG - 1)].lo, hi = wrote_log[s & (WROTE_LOG - 1)].hi;
            if (lo < end && g < hi) return 0;
        }
        return 1;
    }
    for (u64 b = g >> 16; b <= (g + size - 1) >> 16; b++)
        if (block_wseq[KEPT_BLOCK(b)] > seq) return 0;
    return 1;
}
static int watched(u64 g, u64 size);
/* What the GPU's own commands wrote to guest memory (constant buffer loads, inline writes, copies,
 * semaphores), by guest address (gpu_d3d11.c keeps a log of them): within one submission nothing else
 * changes what its draws read, so the same bytes from the same place are uploaded once unless one of
 * these writes touched them since. */
static void note_wrote(u64 va, u64 bytes) {   /* bytes == 0: anywhere */
    u64 lo = 0, hi = ~0ull, g = bytes ? gpu_va_contig(va, bytes) : 0;
    if (g) { lo = g; hi = g + bytes; }
    kept_written(lo, hi);
    if (hi - lo > (16ull << 20)) {
        write_seq++;
        any_gen++;   /* (somewhere unknown, or much: everything) */
        any_wseq = write_seq;
    } else {
        wrote_log[write_seq & (WROTE_LOG - 1)].lo = lo;
        wrote_log[write_seq & (WROTE_LOG - 1)].hi = hi;
        write_seq++;
        for (u64 b = lo >> 16; b <= (hi - 1) >> 16; b++) {
            u32 idx = KEPT_BLOCK(b);
            block_gen[idx]++;
            block_wseq[idx] = write_seq;
        }
    }
}

/* Constant buffers of 4 KB or more stay on the GPU between draws (gpu_d3d11.c's "kept" buffers: NVN binds
 * 64 KB for each program's own constants, and copying them again for every submission was most of a
 * draw's time): a buffer of their own, holding guest memory as it was when made, for as long as nothing
 * writes it - the CPU (the write watch, asked at its first use in a submission) or the GPU's own commands
 * (note_wrote's writes, which mark the kept buffers they touch). A changed one is made again (the old
 * one buried: the GPU may be reading it); one that keeps changing (twice within KEPT_SETTLE frames) is
 * uploaded with the rest for a while instead. Only memory in the write-watched alias area is kept. */
#define KEPT_SETS 1024
#define KEPT_WAYS 4
#define KEPT_SETTLE 8
#define KEPT_PAUSE 60
typedef struct Kept { u64 va, guest, seen, used, checked, made, paused_to; u32 size; int stale; VkBuffer buf; Alloc mem; VkBufferView view; u8 *shadow; } Kept;
/* (shadow: a copy of what it holds, compared with guest memory when a write may have changed it - the write
 * watch's pages are shared with other data the CPU rewrites each frame) */
static Kept kept[KEPT_SETS * KEPT_WAYS];
static u16 kept_blocks[1 << 16];   /* kept buffers touching each (hashed) 64 KB block of guest memory */
static u64 vk_stat_kept_made, vk_stat_kept_hits, vk_stat_kept_stale;

static void kept_blocks_add(const Kept *e, int d) {
    for (u64 b = e->guest >> 16; b <= (e->guest + e->size - 1) >> 16; b++) kept_blocks[KEPT_BLOCK(b)] += (u16)d;
}
static void kept_drop(Kept *e) {
    if (!e->buf) return;
    kept_blocks_add(e, -1);
    bury_grave((Grave){VK_NULL_HANDLE, e->buf, VK_NULL_HANDLE, e->mem, e->view});
    free(e->shadow);
    e->shadow = NULL;
    e->buf = VK_NULL_HANDLE;
    e->view = VK_NULL_HANDLE;
    memset(&e->mem, 0, sizeof e->mem);
}
/* (note_wrote) guest memory [lo, hi) written by the GPU's commands: kept buffers over it are stale */
static void ks_written(u64 lo, u64 hi);
static void inputs_written(u64 lo, u64 hi);
static void kept_written(u64 lo, u64 hi) {
    ks_written(lo, hi);
    inputs_written(lo, hi);
    if (hi - lo > (1ull << 32)) return;   /* (somewhere unknown) */
    int any = 0;
    for (u64 b = lo >> 16; b <= (hi - 1) >> 16 && !any; b++) any = kept_blocks[KEPT_BLOCK(b)] != 0;
    if (!any) return;
    for (u32 i = 0; i < KEPT_SETS * KEPT_WAYS; i++)
        if (kept[i].buf && kept[i].guest < hi && lo < kept[i].guest + kept[i].size) kept[i].stale = 1;
}

/* The kept buffer for [va, va + size), or NULL (then uploaded with the rest). */
static VkBufferView kept_cb(u64 va, u32 size) {
    if (size < 0x1000) return VK_NULL_HANDLE;
    u64 g = gpu_va_contig(va, size);
    if (!g || !watched(g, size) || gone_in(P(void, g), size)) return VK_NULL_HANDLE;
    Kept *set = &kept[((va >> 4) * 0x9E3779B97F4A7C15ull >> 54) * KEPT_WAYS], *e = NULL, *lru = &set[0];
    for (u32 w = 0; w < KEPT_WAYS && !e; w++) {
        if (set[w].va == va && set[w].size == size && set[w].guest == g) e = &set[w];
        else if (set[w].used < lru->used) lru = &set[w];
    }
    if (e && e->buf && !e->stale && e->checked != gpu_stat_batches) {   /* first use in this submission: has the CPU written it? */
        e->checked = gpu_stat_batches;
        if (watch_written(g, size, &e->seen)) e->stale = 1;
    }
    if (e && e->buf && e->stale && e->shadow && guest_same(e->shadow, P(void, g), size)) e->stale = 0;   /* written, but the same bytes */
    if (e && e->buf && !e->stale) { e->used = ++tick; vk_stat_kept_hits++; return e->view; }
    if (e && e->buf) {   /* changed */
        vk_stat_kept_stale++;
        kept_drop(e);
        if (gfx_stat_presented - e->made < KEPT_SETTLE) e->paused_to = gfx_stat_presented + KEPT_PAUSE;
    }
    if (e && gfx_stat_presented < e->paused_to) { e->used = ++tick; return VK_NULL_HANDLE; }
    if (!e) { e = lru; kept_drop(e); memset(e, 0, sizeof *e); }
    u32 bytes = (size + 15) & ~15u;
    VkBufferCreateInfo bci = {VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, NULL, 0, bytes, VK_BUFFER_USAGE_UNIFORM_TEXEL_BUFFER_BIT, VK_SHARING_MODE_EXCLUSIVE, 0, NULL};
    VkBuffer buf;
    if (vkCreateBuffer(device, &bci, NULL, &buf) != VK_SUCCESS) return VK_NULL_HANDLE;
    VkMemoryRequirements mr;
    vkGetBufferMemoryRequirements(device, buf, &mr);
    Alloc mem;
    if (!dev_alloc_in(&mr, &mem, 1) || vkBindBufferMemory(device, buf, mem.mem, mem.off) != VK_SUCCESS) {
        dev_free(&mem);
        vkDestroyBuffer(device, buf, NULL);
        return VK_NULL_HANDLE;
    }
    e->va = va; e->guest = g; e->size = size; e->stale = 0; e->checked = gpu_stat_batches; e->made = gfx_stat_presented; e->used = ++tick;
    watch_written(g, size, &e->seen);   /* (before reading: a write meanwhile is news next time) */
    e->shadow = malloc(size);   /* (then the buffer from the copy: the same bytes) */
    if (!guest_read(e->shadow ? (void *)e->shadow : (void *)mem.ptr, P(void, g), size)) {
        /* (some of it is gone: not kept, and not tried again for a while - upload's copy reads zeros there) */
        free(e->shadow);
        e->shadow = NULL;
        dev_free(&mem);
        vkDestroyBuffer(device, buf, NULL);
        e->paused_to = gfx_stat_presented + KEPT_PAUSE;
        return VK_NULL_HANDLE;
    }
    if (e->shadow) memcpy(mem.ptr, e->shadow, size);
    if (bytes > size) memset(mem.ptr + size, 0, bytes - size);
    VkBufferViewCreateInfo vci = {VK_STRUCTURE_TYPE_BUFFER_VIEW_CREATE_INFO, NULL, 0, buf, VK_FORMAT_R32_UINT, 0, bytes};
    VkBufferView view;
    if (vkCreateBufferView(device, &vci, NULL, &view) != VK_SUCCESS) {
        bury_grave((Grave){VK_NULL_HANDLE, buf, VK_NULL_HANDLE, mem, VK_NULL_HANDLE});
        return VK_NULL_HANDLE;
    }
    e->buf = buf; e->mem = mem; e->view = view;
    kept_blocks_add(e, 1);
    vk_stat_kept_made++;
    vk_stat_upload_bytes += bytes;
    return view;
}

/* ---- kept vertex streams ------------------------------------------------------------------------------
 * A stage's geometry is the same bytes picture after picture, but each submission copied every stream it drew
 * into its upload memory again: some 10 MB a picture on a busy stage, 2 GB a second at 240 frames a second, the
 * drawing thread's largest single cost. Streams of 4 KB or more in the write-watched alias area now stay on the
 * card in buffers of their own, as the big constant buffers do (kept_cb), for as long as nothing writes them:
 * - the CPU: the write watch, asked at a stream's first use in each submission (the 2 MB chunks around it, once a
 *   submission for every stream there);
 * - the GPU's own commands: note_wrote's writes (ks_written, exact by 64 KB block);
 * - the system: files read straight into guest memory are stamped as written (watch_stamp, hle_fs.c);
 * - and a check of its own: every KS_SAMPLE_EVERY pictures, a few places of each stream compared with guest
 *   memory, so a write none of these saw is found within a fraction of a second (counted in the status line:
 *   what the watch missed).
 * A stream found written is compared with its copy first (the watch's pages are shared with data written each
 * frame): the same bytes stay; changed ones are made again, and one that changes within KEPT_SETTLE pictures of
 * being made (vertices the game writes each frame) is copied with the rest for a while instead. Kept in the
 * card's CPU-visible memory where there is some. Off on AMD cards by default (#353: vertex streams read there
 * came back empty); SSBU_VK_KEPT_STREAMS=0 turns it off, =1 on; SSBU_VK_KEPT_STREAMS_MB the room (default 384).
 * (An earlier try, before the write watch's stamps were shared by its users, drew Donkey Kong pale with stale
 * vertices at a fight's start: then a user taking the watch's news took it from the others.) */
#define KS_SETS 2048
#define KS_WAYS 4
#define KS_MIN 0x1000u
#define KS_MAX (64u << 20)
#define KS_SAMPLES 16
#define KS_SAMPLE_EVERY 16
typedef struct KStream { u64 va, guest, seen, used, checked, made, paused_to, sampled; u32 size, bytes; int stale; VkBuffer buf; Alloc mem; VkBufferView view; u8 *shadow; } KStream;
static KStream kstreams[KS_SETS * KS_WAYS];
static u16 *ks_blocks;   /* (kept streams over each 64 KB block of the alias area: exact, not hashed) */
static u64 ks_taken[ALIAS_SIZE >> 21];   /* (the submission each 2 MB chunk's write watch news was last taken in, +1) */
static u64 ks_bytes, ks_budget, ks_live, ks_evicted_at;
static u64 vk_stat_ks_made, vk_stat_ks_hits, vk_stat_ks_changed, vk_stat_ks_same, vk_stat_ks_sampled, vk_stat_ks_paused, vk_stat_ks_full,
    vk_stat_ks_gpu, vk_stat_ks_unknown, vk_stat_ks_takes;
static int ks_on(void) {
    static int on = -1;
    if (on < 0) {
        const char *v = getenv("SSBU_VK_KEPT_STREAMS");
        on = v && *v ? atoi(v) != 0 : limits_vendor != 0x1002;
        const char *mb = getenv("SSBU_VK_KEPT_STREAMS_MB");
        ks_budget = (u64)(mb && atoi(mb) > 0 ? atoi(mb) : 384) << 20;
        if (on && !(ks_blocks = calloc(ALIAS_SIZE >> 16, sizeof *ks_blocks))) on = 0;
        fprintf(stderr, "[vulkan] vertex streams: %s\n", on ? "kept on the card between pictures (SSBU_VK_KEPT_STREAMS=0: copied each submission)"
                                                            : "copied each submission (SSBU_VK_KEPT_STREAMS=1: kept on the card)");
    }
    return on;
}
static void ks_blocks_add(const KStream *e, int d) {
    for (u64 b = (e->guest - ALIAS_BASE) >> 16; b <= (e->guest + e->size - 1 - ALIAS_BASE) >> 16; b++) ks_blocks[b] += (u16)d;
}
static void ks_drop(KStream *e) {   /* (its key and history stay: the slot knows it was here) */
    if (!e->buf) return;
    ks_blocks_add(e, -1);
    bury_grave((Grave){VK_NULL_HANDLE, e->buf, VK_NULL_HANDLE, e->mem, e->view});
    free(e->shadow);
    e->shadow = NULL;
    e->buf = VK_NULL_HANDLE;
    e->view = VK_NULL_HANDLE;
    memset(&e->mem, 0, sizeof e->mem);
    ks_bytes -= e->bytes;
    ks_live--;
}
/* (note_wrote, through kept_written) guest memory [lo, hi) written by the GPU's commands; [0, ~0): somewhere */
static void ks_written(u64 lo, u64 hi) {
    if (!ks_live) return;
    if (hi - lo > (1ull << 32)) {   /* (somewhere not known: every stream compared with its copy at its next use) */
        vk_stat_ks_unknown++;
        for (u32 i = 0; i < KS_SETS * KS_WAYS; i++) if (kstreams[i].buf) kstreams[i].stale = 1;
        return;
    }
    if (hi <= ALIAS_BASE || lo >= ALIAS_BASE + ALIAS_SIZE) return;
    if (lo < ALIAS_BASE) lo = ALIAS_BASE;
    if (hi > ALIAS_BASE + ALIAS_SIZE) hi = ALIAS_BASE + ALIAS_SIZE;
    int any = 0;
    for (u64 b = (lo - ALIAS_BASE) >> 16; b <= (hi - 1 - ALIAS_BASE) >> 16 && !any; b++) any = ks_blocks[b] != 0;
    if (!any) return;
    for (u32 i = 0; i < KS_SETS * KS_WAYS; i++)
        if (kstreams[i].buf && kstreams[i].guest < hi && lo < kstreams[i].guest + kstreams[i].size) { kstreams[i].stale = 1; vk_stat_ks_gpu++; }
}
static void ks_unmapped(u64 lo, u64 hi, int by_va) {
    if (!ks_live) return;
    for (u32 i = 0; i < KS_SETS * KS_WAYS; i++) {
        KStream *e = &kstreams[i];
        u64 at = by_va ? e->va : e->guest;
        if (e->buf && at < hi && lo < at + e->size) ks_drop(e);
    }
}
/* Has the CPU written guest memory [g, g + size) since *seen? (as watch_written, the news taken a 2 MB chunk at a
 * time, once a submission: a stage's streams lie side by side, and each question is a call into the system) */
static int ks_cpu_wrote(u64 g, u32 size, u64 *seen) {
    u64 c0 = (g - ALIAS_BASE) >> 21, c1 = (g + size - 1 - ALIAS_BASE) >> 21;
    for (u64 c = c0; c <= c1;) {
        if (ks_taken[c] == gpu_stat_batches + 1) { c++; continue; }
        u64 e = c;
        while (e <= c1 && ks_taken[e] != gpu_stat_batches + 1) ks_taken[e++] = gpu_stat_batches + 1;
        watch_take(ALIAS_BASE + (c << 21), ALIAS_BASE + (e << 21));
        vk_stat_ks_takes++;
        c = e;
    }
    u64 now = watch_clock;   /* (read before looking: a stamp made meanwhile is newer, news next time) */
    u64 lo = g & ~0xFFFull, hi = (g + size + 0xFFF) & ~0xFFFull;
    int wrote = watch_next(lo, hi, *seen) < hi;
    *seen = now;
    return wrote;
}
/* KS_SAMPLES places of the stream, its copy against guest memory: 0 if one differs (or some is gone) */
static int ks_samples_same(const KStream *e) {
    for (u32 i = 0; i < KS_SAMPLES; i++) {
        u32 o = (u32)(((u64)(e->size - 8) * i / (KS_SAMPLES - 1)) & ~7ull);
        if (!guest_same(e->shadow + o, P(u8, e->guest) + o, 8)) return 0;
    }
    return 1;
}
/* Room for `bytes` more: streams not drawn for a second given up, oldest first (looked for once a picture) */
static int ks_room(u32 bytes) {
    if (ks_bytes + bytes <= ks_budget) return 1;
    if (ks_evicted_at == gfx_stat_presented) return 0;
    ks_evicted_at = gfx_stat_presented;
    while (ks_bytes + bytes > ks_budget) {
        KStream *old = NULL;
        for (u32 i = 0; i < KS_SETS * KS_WAYS; i++)
            if (kstreams[i].buf && gfx_stat_presented - kstreams[i].used > 240 && (!old || kstreams[i].used < old->used)) old = &kstreams[i];
        if (!old) return 0;
        ks_drop(old);
    }
    return 1;
}
/* The kept buffer for vertex stream [va, va + size), or NULL (then uploaded with the rest). */
static VkBufferView kept_stream(u64 va, u64 size64) {
    if (size64 < KS_MIN || size64 > KS_MAX || !ks_on()) return VK_NULL_HANDLE;
    u32 size = (u32)size64;
    u64 g = gpu_va_contig(va, size);
    if (!g || !watched(g, size) || gone_in(P(void, g), size)) return VK_NULL_HANDLE;
    KStream *set = &kstreams[((((va >> 4) * 0x9E3779B97F4A7C15ull) ^ size) >> 53 & (KS_SETS - 1)) * KS_WAYS], *e = NULL, *lru = &set[0];
    for (u32 w = 0; w < KS_WAYS && !e; w++) {
        if (set[w].va == va && set[w].size == size && set[w].guest == g) e = &set[w];
        else if (set[w].used < lru->used) lru = &set[w];
    }
    if (e && e->buf && !e->stale && e->checked != gpu_stat_batches) {   /* first use in this submission: written since? */
        e->checked = gpu_stat_batches;
        if (ks_cpu_wrote(g, size, &e->seen)) e->stale = 1;
        else if (gfx_stat_presented - e->sampled >= KS_SAMPLE_EVERY) {
            e->sampled = gfx_stat_presented;
            if (!ks_samples_same(e)) { e->stale = 1; vk_stat_ks_sampled++; }
        }
    }
    if (e && e->buf && e->stale && e->shadow && guest_same(e->shadow, P(void, g), size)) { e->stale = 0; vk_stat_ks_same++; }   /* (written, the same bytes) */
    if (e && e->buf && !e->stale) { e->used = gfx_stat_presented; vk_stat_ks_hits++; return e->view; }
    if (e && e->buf) {   /* changed */
        vk_stat_ks_changed++;
        ks_drop(e);
        if (gfx_stat_presented - e->made < KEPT_SETTLE) { e->paused_to = gfx_stat_presented + KEPT_PAUSE; vk_stat_ks_paused++; }
    }
    if (e && gfx_stat_presented < e->paused_to) { e->used = gfx_stat_presented; return VK_NULL_HANDLE; }
    if (!e) {
        if (lru->buf && lru->used == gfx_stat_presented) return VK_NULL_HANDLE;   /* (all four drawn in this picture: not pushed out) */
        e = lru;
        ks_drop(e);
        memset(e, 0, sizeof *e);
    }
    u32 bytes = (size + 15) & ~15u;
    if (bytes / 4 > limits.maxTexelBufferElements) return VK_NULL_HANDLE;
    if (!ks_room(bytes)) { vk_stat_ks_full++; e->va = va; e->guest = g; e->size = size; e->used = gfx_stat_presented; e->paused_to = gfx_stat_presented + KEPT_PAUSE; return VK_NULL_HANDLE; }
    VkBufferCreateInfo bci = {VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, NULL, 0, bytes, VK_BUFFER_USAGE_UNIFORM_TEXEL_BUFFER_BIT, VK_SHARING_MODE_EXCLUSIVE, 0, NULL};
    VkBuffer buf;
    if (vkCreateBuffer(device, &bci, NULL, &buf) != VK_SUCCESS) return VK_NULL_HANDLE;
    VkMemoryRequirements mr;
    vkGetBufferMemoryRequirements(device, buf, &mr);
    Alloc mem;
    /* (the card's memory the CPU can write, as the upload blocks use: the draws read it there, not across the bus) */
    static int sysmem = -1;
    if (sysmem < 0) { const char *v = getenv("SSBU_VK_SYSMEM"); sysmem = v && *v && atoi(v) != 0; }
    int local = sysmem ? -1 : memory_type(mr.memoryTypeBits, VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT | VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
    if (!((local >= 0 && dev_alloc_type(&mr, &mem, 1, local)) || dev_alloc_in(&mr, &mem, 1)) || vkBindBufferMemory(device, buf, mem.mem, mem.off) != VK_SUCCESS) {
        dev_free(&mem);
        vkDestroyBuffer(device, buf, NULL);
        return VK_NULL_HANDLE;
    }
    e->va = va; e->guest = g; e->size = size; e->bytes = bytes; e->stale = 0; e->checked = gpu_stat_batches;
    e->made = e->used = e->sampled = gfx_stat_presented;
    ks_cpu_wrote(g, size, &e->seen);   /* (before reading: a write meanwhile is news next time) */
    e->shadow = malloc(size);
    if (!e->shadow || !guest_read(e->shadow, P(void, g), size)) {
        free(e->shadow);
        e->shadow = NULL;
        dev_free(&mem);
        vkDestroyBuffer(device, buf, NULL);
        e->paused_to = gfx_stat_presented + KEPT_PAUSE;
        return VK_NULL_HANDLE;
    }
    memcpy(mem.ptr, e->shadow, size);
    if (bytes > size) memset(mem.ptr + size, 0, bytes - size);
    VkBufferViewCreateInfo vci = {VK_STRUCTURE_TYPE_BUFFER_VIEW_CREATE_INFO, NULL, 0, buf, VK_FORMAT_R32_UINT, 0, bytes};
    VkBufferView view;
    if (vkCreateBufferView(device, &vci, NULL, &view) != VK_SUCCESS) {
        free(e->shadow);
        e->shadow = NULL;
        bury_grave((Grave){VK_NULL_HANDLE, buf, VK_NULL_HANDLE, mem, VK_NULL_HANDLE});
        e->paused_to = gfx_stat_presented + KEPT_PAUSE;
        return VK_NULL_HANDLE;
    }
    e->buf = buf; e->mem = mem; e->view = view;
    ks_blocks_add(e, 1);
    ks_bytes += bytes;
    ks_live++;
    vk_stat_ks_made++;
    vk_stat_upload_bytes += bytes;
    return view;
}

/* Guest GPU memory [va, va + size) as a raw buffer for a shader: copied into the frame's upload memory
 * (the same range again in the same submission, unwritten since: the view made for it). */
static u64 vk_stat_cb_copies[2], vk_stat_cb_bytes[2];
typedef struct Upload { u64 va, g, serial, batch, wseq, gen; u32 size; VkBufferView view; } Upload;   /* (wseq/gen: unwritten_since/writes_over when made) */
static Upload uploads[8192];
/* Data a draw reads that upload() could not hand over (no upload memory left, no view): the draw reads zeros instead -
 * geometry gone or black. Said in the log the first times, with why: the cause of a black picture where it happens. */
static u64 vk_stat_upload_lost;
static VkBufferView upload_lost(u32 size, const char *why) {
    if (++vk_stat_upload_lost <= 5)
        fprintf(stderr, "[vulkan] BLACK OR MISSING GEOMETRY: %u bytes of vertex or constant data not uploaded (%s): the draw reads zeros "
                        "(%llu times so far)\n", size, why, vk_stat_upload_lost);
    return dummy_texels;
}
static VkBufferView upload(u64 va, u32 size);
/* Bytes of the host's (gpu_motion.c's blended constants) as a raw buffer for a shader, in the frame's upload memory. */
static VkBuffer uh_buf;          /* (where upload_host put its bytes last: motion replay's bytes for the pictures between go there) */
static VkDeviceSize uh_off;
static VkBufferView upload_host(const void *data, u32 size) {
    u32 padded = (size + 15) & ~15u;
    VkBuffer buf;
    VkDeviceSize off;
    cmd();
    VkBufferView sv = VK_NULL_HANDLE;
    u32 cap = padded;
    uh_buf = VK_NULL_HANDLE;
    u8 *dst = slab_take(padded, &sv, &cap, &uh_buf, &uh_off);
    if (!dst && (dst = arena(padded, texel_align, &buf, &off)) != NULL) { uh_buf = buf; uh_off = off; }
    if (!dst) return upload_lost(padded, "no upload memory left this frame");
    memcpy(dst, data, size);
    if (cap > size) memset(dst + size, 0, cap - size);
    vk_stat_upload_bytes += padded;
    VkBufferView v = sv ? sv : arena_view(buf, off, padded);
    return v ? v : upload_lost(padded, "vkCreateBufferView failed");
}
static VkBufferView upload(u64 va, u32 size) {
    if (!va || !size) return dummy_texels;
    u32 padded = (size + 15) & ~15u;
    if (padded > limits.maxTexelBufferElements * 4ull) padded = size = limits.maxTexelBufferElements * 4u;
    Upload *u = &uploads[((va >> 4) * 0x9E3779B97F4A7C15ull ^ size) >> 51 & 8191];
    cmd();
    if (u->view && u->va == va && u->size == size && u->serial == frames[frame_at].serial && u->batch == gpu_stat_batches &&
        (unwritten_since(u->wseq, u->g, size) || u->gen == writes_over(u->g, size))) {
        u->wseq = write_seq;
        vk_stat_reused++;
        return u->view;
    }
    u64 g = gpu_va_contig(va, size);
    const u8 *src = g ? P(const u8, g) : NULL;
    VkBuffer buf;
    VkDeviceSize off;
    VkBufferView sv = VK_NULL_HANDLE;
    u32 cap = padded;
    u8 *dst = slab_take(padded, &sv, &cap, NULL, NULL);
    if (!dst && !(dst = arena(padded, texel_align, &buf, &off))) return upload_lost(padded, "no upload memory left this frame");
    read_gpu(va, size, dst);   /* (one copy where it maps in one piece; page by page, zeros where gone, if not) */
    if (src && gone_in(src, size)) src = NULL;   /* (some of it gone: not reused) */
    if (cap > size) memset(dst + size, 0, cap - size);
    vk_stat_upload_bytes += padded;
    VkBufferView v = sv ? sv : arena_view(buf, off, padded);
    if (!v) return upload_lost(padded, "vkCreateBufferView failed");
    *u = (Upload){va, g, frames[frame_at].serial, gpu_stat_batches, write_seq, src ? writes_over(g, size) : 0, size, src ? v : VK_NULL_HANDLE};
    return v;
}

/* ---- launches' constant buffers, kept between pictures -------------------------------------------------
 * A skinning launch's constant buffers (its bones and matrices, some 35 KB) were copied into the frame's upload
 * memory at every launch of every picture: with eight fighters, 13,000 launches a second, a sixth of the drawing
 * thread - though a fighter's bones change once a logic frame, every fourth picture at 240. Each is now kept on the
 * card, LCB_VERS copies of it side by side: at each launch guest memory is compared with what the card has (exact,
 * byte for byte - the CPU writes these between launches of one submission, so the write watch, asked once a
 * submission, would not do); the same bytes are the card's copy as it is, changed ones go into the next copy no frame
 * still in flight reads (a frame that used it done: LCB_VERS covers a change at every picture), the copy before
 * left as it was for the frames that read it. SSBU_VK_LAUNCH_CBS=0: copied at every launch, as before. */
#define LCB_SETS 256
#define LCB_WAYS 4
#define LCB_VERS 4
#define LCB_MIN 1024u
typedef struct LCb { u64 va, guest, used, vser[LCB_VERS], batch, wseq; u32 size, stride, cur; VkBuffer buf; Alloc mem; VkBufferView view[LCB_VERS]; u8 *shadow; } LCb;
static LCb lcbs[LCB_SETS * LCB_WAYS];
static u64 vk_stat_lcb_same, vk_stat_lcb_changed, vk_stat_lcb_made, vk_stat_lcb_busy, vk_stat_lcb_bytes_saved;
static int lcb_on(void) {
    static int on = -1;
    if (on < 0) { const char *v = getenv("SSBU_VK_LAUNCH_CBS"); on = !(v && *v == '0'); }
    return on;
}
static void lcb_drop(LCb *e) {
    if (!e->buf) return;
    for (u32 v = 0; v < LCB_VERS; v++) if (e->view[v]) bury_grave((Grave){VK_NULL_HANDLE, VK_NULL_HANDLE, VK_NULL_HANDLE, {0}, e->view[v]});
    bury_grave((Grave){VK_NULL_HANDLE, e->buf, VK_NULL_HANDLE, e->mem, VK_NULL_HANDLE});
    free(e->shadow);
    memset(e, 0, sizeof *e);
}
static void lcb_unmapped(u64 lo, u64 hi, int by_va) {
    for (u32 i = 0; i < LCB_SETS * LCB_WAYS; i++) {
        LCb *e = &lcbs[i];
        u64 at = by_va ? e->va : e->guest;
        if (e->buf && at < hi && lo < at + e->size) lcb_drop(e);
    }
}
/* The card's copy of launch constant buffer [va, va + size) as it is in guest memory now, or NULL (then uploaded). */
static VkBufferView launch_cb(u64 va, u32 size) {
    if (size < LCB_MIN || !lcb_on()) return VK_NULL_HANDLE;
    u64 g = gpu_va_contig(va, size);
    if (!g || gone_in(P(void, g), size)) return VK_NULL_HANDLE;
    cmd();
    u64 serial = frames[frame_at].serial;
    LCb *set = &lcbs[((((va >> 4) * 0x9E3779B97F4A7C15ull) ^ size) >> 56 & (LCB_SETS - 1)) * LCB_WAYS], *e = NULL, *lru = &set[0];
    for (u32 w = 0; w < LCB_WAYS && !e; w++) {
        if (set[w].buf && set[w].va == va && set[w].size == size && set[w].guest == g) e = &set[w];
        else if (!set[w].buf || set[w].used < lru->used) lru = !lru->buf ? lru : &set[w];
    }
    if (e) {
        e->used = ++tick;
        /* (found as it is in this submission, unwritten by the GPU's commands since: not compared again - as upload() takes
         * the same range again in a submission) */
        if (e->batch == gpu_stat_batches && e->vser[e->cur] == serial && unwritten_since(e->wseq, g, size)) {
            e->wseq = write_seq;
            vk_stat_lcb_same++;
            vk_stat_lcb_bytes_saved += size;
            return e->view[e->cur];
        }
        e->batch = gpu_stat_batches; e->wseq = write_seq;
        if (guest_same(e->shadow, P(void, g), size)) {
            e->vser[e->cur] = serial;
            vk_stat_lcb_same++;
            vk_stat_lcb_bytes_saved += size;
            return e->view[e->cur];
        }
        /* changed: into a copy no frame in flight reads (the frames nframes back and before are done: cmd() waited) */
        u32 v = LCB_VERS;
        for (u32 k = 1; k < LCB_VERS && v == LCB_VERS; k++) {
            u32 c = (e->cur + k) % LCB_VERS;
            if (!e->vser[c] || e->vser[c] + nframes <= serial) v = c;
        }
        if (v == LCB_VERS) { vk_stat_lcb_busy++; return VK_NULL_HANDLE; }
        if (!guest_read(e->shadow, P(void, g), size)) { lcb_drop(e); return VK_NULL_HANDLE; }
        memcpy(e->mem.ptr + (VkDeviceSize)v * e->stride, e->shadow, size);
        e->cur = v;
        e->vser[v] = serial;
        vk_stat_lcb_changed++;
        vk_stat_upload_bytes += size;
        return e->view[v];
    }
    e = lru;
    lcb_drop(e);
    u32 bytes = (size + 15) & ~15u, stride = (u32)((bytes + texel_align - 1) / texel_align * texel_align);
    VkBufferCreateInfo bci = {VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, NULL, 0, (VkDeviceSize)stride * LCB_VERS, VK_BUFFER_USAGE_UNIFORM_TEXEL_BUFFER_BIT,
                              VK_SHARING_MODE_EXCLUSIVE, 0, NULL};
    VkBuffer buf;
    if (vkCreateBuffer(device, &bci, NULL, &buf) != VK_SUCCESS) return VK_NULL_HANDLE;
    VkMemoryRequirements mr;
    vkGetBufferMemoryRequirements(device, buf, &mr);
    Alloc mem;
    static int sysmem = -1;
    if (sysmem < 0) { const char *sv = getenv("SSBU_VK_SYSMEM"); sysmem = sv && *sv ? atoi(sv) != 0 : limits_vendor == 0x1002; }
    int local = sysmem ? -1 : memory_type(mr.memoryTypeBits, VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT | VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
    if (!((local >= 0 && dev_alloc_type(&mr, &mem, 1, local)) || dev_alloc_in(&mr, &mem, 1)) || vkBindBufferMemory(device, buf, mem.mem, mem.off) != VK_SUCCESS) {
        dev_free(&mem);
        vkDestroyBuffer(device, buf, NULL);
        return VK_NULL_HANDLE;
    }
    u8 *shadow = malloc(size);
    if (!shadow || !guest_read(shadow, P(void, g), size)) {
        free(shadow);
        dev_free(&mem);
        vkDestroyBuffer(device, buf, NULL);
        return VK_NULL_HANDLE;
    }
    memset(mem.ptr, 0, (size_t)stride * LCB_VERS);
    memcpy(mem.ptr, shadow, size);
    memset(e, 0, sizeof *e);
    e->buf = buf; e->mem = mem; e->shadow = shadow; e->va = va; e->guest = g; e->size = size; e->stride = stride; e->used = ++tick;
    for (u32 v = 0; v < LCB_VERS; v++) {
        VkBufferViewCreateInfo vci = {VK_STRUCTURE_TYPE_BUFFER_VIEW_CREATE_INFO, NULL, 0, buf, VK_FORMAT_R32_UINT, (VkDeviceSize)v * stride, bytes};
        if (vkCreateBufferView(device, &vci, NULL, &e->view[v]) != VK_SUCCESS) { lcb_drop(e); return VK_NULL_HANDLE; }
    }
    e->vser[0] = serial;
    e->batch = gpu_stat_batches; e->wseq = write_seq;
    vk_stat_lcb_made++;
    vk_stat_upload_bytes += size;
    return e->view[0];
}

/* ---- resident regions: what compute launches write stays on the GPU (step 6) ------------------------
 * As gpu_d3d11.c's resident regions, simpler: every storage buffer of a launch, in the write-watched alias
 * area, becomes (or is part of) a region - a device buffer holding the guest memory there, taken again
 * from guest memory when the CPU writes it (the write watch, asked once a submission), and written by the
 * launches; draws then read their vertex streams and storage buffers from it where it covers them (the
 * fighters' skinned vertices). gpu_d3d11.c learns which buffers a program writes (reading results back
 * for its first runs) and brings results back to guest memory when the copy engine reads them; not here
 * yet: results stay on the GPU, guest memory keeps what it had. Regions that overlap are merged. */
typedef struct Resident { u64 va, size, guest, seen, asked, used; VkDeviceSize bytes; VkBuffer buf; Alloc mem; u64 written; } Resident;   /* (written: the frame a launch last wrote it) */
#define MAX_RESIDENTS 512
static Resident residents[MAX_RESIDENTS];
static u32 nresidents;   /* (slots in use up to here; a free one has no buffer) */
static u64 vk_stat_residents_made, vk_stat_resident_refills, vk_stat_skip_compute, vk_stat_flushes, vk_stat_residents_retired,
    vk_stat_learned, vk_stat_resident_copies, vk_stat_resident_flushed;
static VkDeviceSize ssbo_align = 256;
/* where a launch's time goes (the status lines): finding its program, its constant buffers, its storage buffers
 * (and of them the compute inputs taken again: count, bytes), its descriptor set, recording, learning's read-back */
static u64 vk_ns_launch[6], vk_stat_input_refills, vk_stat_input_refill_bytes;

static VkBuffer make_buffer(VkDeviceSize size, VkBufferUsageFlags usage, Alloc *a) {
    VkBufferCreateInfo bci = {VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, NULL, 0, size, usage, VK_SHARING_MODE_EXCLUSIVE, 0, NULL};
    VkBuffer b;
    if (vkCreateBuffer(device, &bci, NULL, &b) != VK_SUCCESS) return VK_NULL_HANDLE;
    VkMemoryRequirements mr;
    vkGetBufferMemoryRequirements(device, b, &mr);
    if (!dev_alloc(&mr, a) || vkBindBufferMemory(device, b, a->mem, a->off) != VK_SUCCESS) {
        dev_free(a);
        vkDestroyBuffer(device, b, NULL);
        return VK_NULL_HANDLE;
    }
    return b;
}

static void resident_drop(Resident *r) {
    if (!r->buf) return;
    bury_grave((Grave){VK_NULL_HANDLE, r->buf, VK_NULL_HANDLE, r->mem});
    memset(r, 0, sizeof *r);
}

/* Guest memory [r->va + off, + n) into the region's buffer (recorded now, outside renderings). */
static void resident_fill(Resident *r, VkDeviceSize off, u64 n) {
    VkBuffer src;
    VkDeviceSize soff;
    u8 *p = arena(n, 16, &src, &soff);
    if (!p) return;
    read_gpu(r->va + off, (u32)n, p);
    VkCommandBuffer c = outside();
    VkBufferCopy bc = {soff, off, n};
    vkCmdCopyBuffer(c, src, r->buf, 1, &bc);
    sync_all(c);
    gpu_time_point(c, "region fill", n);
    vk_stat_upload_bytes += n;
}

/* Has the CPU written the region's memory since it was taken (asked once a submission)? A region the
 * launches keep writing is the GPU's (its pages are shared with data the CPU rewrites: taking them again
 * put the guest's stale vertices over the skinned ones - Donkey Kong drawn pale); one no launch wrote for
 * a few frames is the CPU's again, taken from guest memory. */
#define RESIDENT_OWNED 3
#define RESIDENT_IDLE 60
static void resident_check(Resident *r) {
    r->used = ++tick;
    if (r->asked == gpu_stat_batches) return;
    r->asked = gpu_stat_batches;
    if (watch_written(r->guest, r->size, &r->seen) && gfx_stat_presented - r->written > RESIDENT_OWNED) {
        resident_fill(r, 0, r->size);
        vk_stat_resident_refills++;
    }
}

static Resident *resident_covering(u64 va, u64 size) {
    for (u32 i = 0; i < nresidents; i++)
        if (residents[i].buf && residents[i].va <= va && va + size <= residents[i].va + residents[i].size) return &residents[i];
    return NULL;
}

/* The region holding [va, va + size), made (over any it overlaps, whose GPU data it keeps) if there is
 * none: NULL where memory is not one watched piece. */
static Resident *resident_acquire(u64 va, u64 size) {
    Resident *r = resident_covering(va, size);
    if (r) { resident_check(r); return r; }
    u64 lo = va, hi = va + size;
    for (int again = 1; again;) {   /* (the union of every region it touches) */
        again = 0;
        for (u32 i = 0; i < nresidents; i++) {
            Resident *o = &residents[i];
            if (!o->buf || o->va >= hi || o->va + o->size <= lo) continue;
            if (o->va < lo) { lo = o->va; again = 1; }
            if (o->va + o->size > hi) { hi = o->va + o->size; again = 1; }
        }
    }
    u64 g = gpu_va_to_guest(lo);
    if (!g || gpu_va_to_guest(hi - 1) != g + (hi - lo) - 1 || !watched(g, hi - lo) || hi - lo > (256ull << 20)) return NULL;
    Resident *n = NULL, *lru = NULL;
    for (u32 i = 0; i < MAX_RESIDENTS && !n; i++) {
        if (i == nresidents) { n = &residents[nresidents++]; break; }
        if (!residents[i].buf) n = &residents[i];
        else if (!lru || residents[i].used < lru->used) lru = &residents[i];
    }
    if (!n) { resident_drop(lru); n = lru; }
    Resident made = {lo, hi - lo, g, 0, gpu_stat_batches, ++tick, ((hi - lo + 15) & ~15ull) + 256, VK_NULL_HANDLE, {0}, gfx_stat_presented};
    made.buf = make_buffer(made.bytes, VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VK_BUFFER_USAGE_UNIFORM_TEXEL_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT |
                                           VK_BUFFER_USAGE_TRANSFER_SRC_BIT | VERTEX_USAGE, &made.mem);
    if (!made.buf) return NULL;
    *n = made;
    watch_written(g, hi - lo, &n->seen);   /* (before reading: a write meanwhile is news next time) */
    resident_fill(n, 0, hi - lo);
    VkCommandBuffer c = outside();
    for (u32 i = 0; i < nresidents; i++) {   /* the regions it replaces: their GPU data over the guest's */
        Resident *o = &residents[i];
        if (o == n || !o->buf || o->va < lo || o->va + o->size > hi) continue;
        VkBufferCopy bc = {0, o->va - lo, o->size};
        vkCmdCopyBuffer(c, o->buf, n->buf, 1, &bc);
        resident_drop(o);
    }
    sync_all(c);
    vk_stat_residents_made++;
    return n;
}

/* A view of a region's data from va, as a raw buffer: starting `skip` bytes before va where va is not
 * aligned as Vulkan wants views to start (the shader is told: offsets, or the buffer's address, move). */
static VkBufferView resident_texels(Resident *r, u64 va, u64 size, u32 *skip) {
    VkDeviceSize off = va - r->va, at = off / texel_align * texel_align, range = (off - at + size + 15) & ~15ull;
    if (at + range > r->bytes) range = (r->bytes - at) & ~3ull;
    *skip = (u32)(off - at);
    if (range / 4 > limits.maxTexelBufferElements) range = (VkDeviceSize)limits.maxTexelBufferElements * 4;
    return texel_view(r->buf, at, range);
}

/* Compute inputs (what a launch only reads: bind poses, skin weights): device buffers of guest memory, taken
 * again when the write watch says the CPU wrote them (gpu_d3d11.c's input buffers). */
#define MAX_INPUTS 128
#define INPUT_QUIET 60
static u64 vk_stat_input_asks_saved;
static Resident inputs[MAX_INPUTS];
/* (kept_written: the GPU's commands wrote guest memory [lo, hi), [0, ~0) somewhere: the inputs there asked again at their next launch) */
static void inputs_written(u64 lo, u64 hi) {
    for (u32 i = 0; i < MAX_INPUTS; i++)
        if (inputs[i].buf && inputs[i].guest < hi && lo < inputs[i].guest + inputs[i].size) inputs[i].asked = 0;
}
static Resident *input_buffer(u64 va, u64 size) {
    u64 g = gpu_va_to_guest(va);
    if (!g || !size || !watched(g, size) || gpu_va_to_guest(va + size - 1) != g + size - 1) return NULL;
    Resident *b = NULL, *lru = &inputs[0];
    for (u32 i = 0; i < MAX_INPUTS && !b; i++) {
        if (inputs[i].buf && inputs[i].va == va && inputs[i].size == size && inputs[i].guest == g) b = &inputs[i];
        else if (inputs[i].used < lru->used) lru = &inputs[i];
    }
    if (b) {
        b->used = ++tick;
        /* (asked every launch: asking once a submission, as resident_check does, drew the fighters pale again -
         * the CPU rewrites these inputs between launches of one submission. But only those it writes: the meshes
         * the skinning reads never change, and asking about them at every launch - a call into the system over
         * their pages, thousands a second - was a fifth of the drawing thread with Mr. Game & Watch on a busy stage.
         * An input the CPU has not written for INPUT_QUIET pictures is asked once a submission; one written since,
         * every launch again.) */
        int ask = gfx_stat_presented - b->written <= INPUT_QUIET || b->asked != gpu_stat_batches;
        if (!ask) vk_stat_input_asks_saved++;
        if (ask) b->asked = gpu_stat_batches;
        if (ask && watch_written(g, size, &b->seen)) {
            resident_fill(b, 0, size); vk_stat_input_refills++; vk_stat_input_refill_bytes += size;
            b->written = gfx_stat_presented;   /* (an input's: the picture the CPU last wrote it - motion blends those it writes) */
        }
        return b;
    }
    b = lru;
    resident_drop(b);
    Resident made = {va, size, g, 0, 0, ++tick, ((size + 15) & ~15ull) + 256, VK_NULL_HANDLE, {0}, gfx_stat_presented - 1000};
    made.buf = make_buffer(made.bytes, VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT, &made.mem);
    if (!made.buf) return NULL;
    *b = made;
    watch_written(g, size, &b->seen);
    resident_fill(b, 0, size);
    return b;
}

#ifdef __linux__
/* STILL streams: a stage's and the fighters' vertices that never change were copied into upload memory at every submission
 * (a fight on Battlefield: 5.6 of the 8.2 MB a frame, 1 ms of this thread, which a rollback's load waits for). One of
 * 16 KB or more, found the same bytes in STILL_FRAMES frames in a row, is kept on the card. Keeping them all on the write
 * watch's word drew Donkey Kong pale (a launch's results put in guest memory while its program is learned): what changes
 * never gets that far here, and a kept one is compared again when the watch or a command says it was written, and every
 * STILL_AGAIN frames whatever they say. One that did change is uploaded as before for STILL_PAUSE frames.
 * SSBU_VK_STILL=0: off; =2: every use compared too (a test: a kept one found old and not reported written is counted). */
#define STILL_SETS 256
#define STILL_WAYS 4
#define STILL_FRAMES 30
#define STILL_AGAIN 60
#define STILL_PAUSE 600
#define STILL_BYTES (96ull << 20)
typedef struct Still { u64 va, guest, seen, wseq, batch, frame, used, again, paused_to; u32 size, same; VkBuffer buf; Alloc mem; VkBufferView view; u8 *shadow; } Still;
static Still stills[STILL_SETS * STILL_WAYS];
static u64 still_bytes, still_bytes_most, vk_stat_still_hits, vk_stat_still_made, vk_stat_still_changed, vk_stat_still_saved, vk_stat_still_late, vk_stat_still_stale;
static void still_drop(Still *e) {
    if (e->buf) bury_grave((Grave){VK_NULL_HANDLE, e->buf, VK_NULL_HANDLE, e->mem, e->view});
    if (e->shadow) { free(e->shadow); still_bytes -= e->size; }
    memset(e, 0, sizeof *e);
}
static int still_make(Still *e) {   /* the bytes compared all along, onto the card */
    u32 bytes = (e->size + 15) & ~15u;
    VkBuffer from;
    VkDeviceSize off;
    u8 *p = arena(bytes, 16, &from, &off);
    if (!p) return 0;
    memcpy(p, e->shadow, e->size);
    memset(p + e->size, 0, bytes - e->size);
    if (!(e->buf = make_buffer(bytes, VK_BUFFER_USAGE_UNIFORM_TEXEL_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT | VERTEX_USAGE, &e->mem))) return 0;
    VkBufferViewCreateInfo vci = {VK_STRUCTURE_TYPE_BUFFER_VIEW_CREATE_INFO, NULL, 0, e->buf, VK_FORMAT_R32_UINT, 0, bytes};
    if (vkCreateBufferView(device, &vci, NULL, &e->view) != VK_SUCCESS) {
        bury_grave((Grave){VK_NULL_HANDLE, e->buf, VK_NULL_HANDLE, e->mem, VK_NULL_HANDLE});
        e->buf = VK_NULL_HANDLE; e->view = VK_NULL_HANDLE;
        return 0;
    }
    VkCommandBuffer c = outside();
    VkBufferCopy bc = {off, 0, bytes};
    vkCmdCopyBuffer(c, from, e->buf, 1, &bc);
    sync_all(c);
    vk_stat_still_made++;
    return 1;
}
/* The kept buffer of a vertex stream, or NULL: uploaded with the rest. */
static VkBufferView still_stream(u64 va, u32 size) {
    static int on = -1;
    if (on < 0) { const char *v = getenv("SSBU_VK_STILL"); on = v && *v ? atoi(v) : 1; }
    if (!on || size < 0x4000 || size > (8u << 20) || size / 4 > limits.maxTexelBufferElements) return VK_NULL_HANDLE;
    u64 g = gpu_va_contig(va, size), now = gfx_stat_presented;
    if (!g || !watched(g, size) || gone_in(P(void, g), size)) return VK_NULL_HANDLE;
    Still *set = &stills[(((va >> 2) ^ size) * 0x9E3779B97F4A7C15ull >> 56) * STILL_WAYS], *e = NULL, *old = &set[0];
    for (u32 w = 0; w < STILL_WAYS && !e; w++) {
        if (set[w].va == va && set[w].size == size && set[w].guest == g) e = &set[w];
        else if (set[w].used < old->used) old = &set[w];
    }
    if (!e) {
        if (old->va && now - old->used < 60) return VK_NULL_HANDLE;   /* (its place is in use) */
        still_drop(old);
        if (still_bytes + size > STILL_BYTES) {   /* (the last scene's go) */
            for (u32 i = 0; i < STILL_SETS * STILL_WAYS; i++) if (stills[i].va && now - stills[i].used > 120) still_drop(&stills[i]);
            if (still_bytes + size > STILL_BYTES) return VK_NULL_HANDLE;
        }
        e = old;
        e->va = va; e->guest = g; e->size = size; e->used = e->frame = now; e->batch = gpu_stat_batches; e->wseq = write_seq;
        watch_written(g, size, &e->seen);   /* (before reading: a write meanwhile is news next time) */
        if (!(e->shadow = malloc(size))) { memset(e, 0, sizeof *e); return VK_NULL_HANDLE; }
        still_bytes += size;
        if (still_bytes > still_bytes_most) still_bytes_most = still_bytes;
        if (!guest_read(e->shadow, P(void, g), size)) still_drop(e);
        return VK_NULL_HANDLE;
    }
    e->used = now;
    if (now < e->paused_to) return VK_NULL_HANDLE;
    if (!e->shadow) { still_drop(e); return VK_NULL_HANDLE; }   /* (tried again from its next use) */
    int look;
    if (e->buf) {
        look = now >= e->again;
        if (e->batch != gpu_stat_batches) { e->batch = gpu_stat_batches; look |= watch_written(g, size, &e->seen); }
        if (!unwritten_since(e->wseq, g, size)) look = 1;
    } else look = now != e->frame;
    e->wseq = write_seq;
    if (look) {
        if (!guest_same(e->shadow, P(void, g), size)) {
            if (e->buf) vk_stat_still_changed++;
            still_drop(e);   /* (its place kept, without a copy, until it is tried again) */
            e->va = va; e->guest = g; e->size = size; e->used = now; e->paused_to = now + STILL_PAUSE;
            return VK_NULL_HANDLE;
        }
        e->frame = now;
        e->same++;
        e->again = now + STILL_AGAIN + (va >> 4) % 32;   /* (not all of them in one frame) */
    }
    if (!e->buf && (e->same < STILL_FRAMES || !still_make(e))) return VK_NULL_HANDLE;
    if (on == 2 && !look && !guest_same(e->shadow, P(void, g), size)) {   /* (written since this submission's question, or missed) */
        u64 seen = e->seen;
        if (watch_written(g, size, &seen)) vk_stat_still_late++;
        else if (!vk_stat_still_stale++) printf("[gpu] a kept vertex stream was OLD: %llx, %u bytes, frame %llu\n", (unsigned long long)g, size, (unsigned long long)now);
    }
    vk_stat_still_hits++;
    vk_stat_still_saved += size;
    return e->view;
}
#endif

/* The frame's work so far submitted and waited for (results to read back: learning, flushes). The
 * frame's upload memory may be read until cmd() begins again. */
static void submit(VkSemaphore wait, VkSemaphore signal);
static void flush_wait(void) {
    Frame *f = &frames[frame_at];
    if (!f->recording) return;
    if (lanes && frame_at < PRES0) {   /* (motion replay: this picture's work is no longer one frame - not run again; and the
                                        * pictures between of the one before run first: every picture's work in order) */
        rp_cut = 1;
        rp_flush_older(f);
    }
    submit(VK_NULL_HANDLE, VK_NULL_HANDLE);
    u64 t0 = rt_clock_ns();
    check(vkWaitForFences(device, 1, &f->done, VK_TRUE, UINT64_MAX), "waiting for results");
    vk_ns_wait += rt_clock_ns() - t0;
    vk_stat_flushes++;
}

/* ---- motion replay (2026-12-22) ---------------------------------------------------------------------------------------
 * display.ini's motion_replay (ipc_vi.c says when): the game prepares one picture a 60 Hz frame, and the refreshes between
 * show that picture's work run again on the card, its moving buffers blended k / m of a game pass on (gpu_motion.c,
 * motion_replay_out; m the refreshes a 60 Hz frame). The game's thread does a quarter of its work at 240, and so does the
 * drawing thread: nothing of a picture between is prepared again - only its moving buffers' bytes, put in before the
 * picture's commands run again.
 *   - While it is on, each picture's work is a frame of its own (lanes): the pictures shown are drawn into frames of their
 *     own (vk_present_), and the drawing's frame ends with the picture (vk_replay_end, the GPU thread).
 *   - Each buffer the blending moves gets room of its own in the frame's upload memory, and its bytes for each picture
 *     between are kept beside it (rp_room): picture k's are copied over it - a command buffer of their own - before the
 *     picture's commands run again for it.
 *   - The game's picture and each picture between are copied into surfaces of their own (RSETS sets of copies, in turn);
 *     the vsync thread shows those (vk_replay_show's token). The game's buffer itself ends up holding the last.
 *   - The queue keeps every picture's work in the game's order: a picture's pictures between all run before the next
 *     picture's work (rp_flush_older). The vsync thread runs each one a refresh ahead of its showing (vk_replay_show).
 * A picture submitted in parts (flush_wait: a launch being learned, a region read back), or with no picture to copy, is
 * shown as it is, with no pictures between. */
typedef struct RpPatch { u32 k, size; VkBuffer src, dst; VkDeviceSize soff, doff; } RpPatch;
static u8 rp_tmp[0x10000];
int motion_replay_out(int k, int m, void *dst, u32 size);   /* (gpu_motion.c) */
const void *motion_replay_raw(u32 size);
static u64 rp_stat_pictures, rp_stat_plain, rp_stat_why[4], rp_stat_shown, rp_stat_flushed, rp_stat_patches, rp_stat_patch_bytes, rp_stat_ns;
static u64 rp_said;

/* (the drawing's frame being recorded is a picture motion replay runs again: its refreshes a 60 Hz frame; 0 not) */
static int rp_recording(void) {
    if (!lanes || in_present_lane) return 0;
    cmd();
    int m = frames[frame_at].rp_m;
    return m >= 2 && m <= RP_MAX + 1 ? m : 0;
}
/* Picture k's bytes for [dst + doff, + size): kept in the frame's upload memory, copied in before picture k runs. */
static void rp_patch(u32 k, const void *data, u32 size, VkBuffer dst, VkDeviceSize doff) {
    Frame *f = &frames[frame_at];
    if (f->npatches == f->patches_cap) {
        u32 cap = f->patches_cap * 2 + 1024;
        RpPatch *n = realloc(f->patches, sizeof *n * cap);
        if (!n) { f->rp_m = 0; return; }   /* (no room: this picture is not run again) */
        f->patches = n;
        f->patches_cap = cap;
    }
    u32 bytes = (size + 3) & ~3u;
    VkBuffer sb;
    VkDeviceSize so;
    u8 *p = arena(bytes, 16, &sb, &so);
    if (!p) { f->rp_m = 0; return; }
    memcpy(p, data, size);
    if (bytes > size) memset(p + size, 0, bytes - size);
    f->patches[f->npatches++] = (RpPatch){k, bytes, sb, dst, so, doff};
    rp_stat_patches++;
    rp_stat_patch_bytes += bytes;
}
/* After motion_block for a buffer of `size` bytes (its result m, or NULL: drawn as it is): with motion replay, a buffer that
 * moves at the pictures between gets room of its own - the picture's own bytes in it, each picture between's kept for it.
 * Its view; VK_NULL_HANDLE: it does not move between (or no motion replay) - the caller goes on as without it. */
static VkBufferView rp_room(const void *m, u32 size) {
    int mm = rp_recording();
    if (!mm || size > sizeof rp_tmp || !motion_replay_out(1, mm, rp_tmp, size)) return VK_NULL_HANDLE;
    const void *own = m ? m : motion_replay_raw(size);
    if (!own) return VK_NULL_HANDLE;
    VkBufferView v = upload_host(own, size);
    if (v == dummy_texels || !uh_buf) return v;
    VkBuffer dst = uh_buf;
    VkDeviceSize doff = uh_off;
    rp_patch(1, rp_tmp, size, dst, doff);
    for (int k = 2; k < mm; k++) {
        motion_replay_out(k, mm, rp_tmp, size);
        rp_patch((u32)k, rp_tmp, size, dst, doff);
    }
    return v;
}
static int rp_cbs(Frame *f) {
    if (f->rp_cb[0]) return 1;
    VkCommandBufferAllocateInfo cai = {VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, NULL, pool, VK_COMMAND_BUFFER_LEVEL_PRIMARY, 2 * RP_MAX + 1};
    if (vkAllocateCommandBuffers(device, &cai, f->rp_cb) != VK_SUCCESS) { memset(f->rp_cb, 0, sizeof f->rp_cb); return 0; }
    return 1;
}
static void rp_begin(VkCommandBuffer c) {
    vkResetCommandBuffer(c, 0);
    VkCommandBufferBeginInfo bi = {VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO, NULL, VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT, NULL};
    check(vkBeginCommandBuffer(c, &bi), "starting a picture between's commands");
}
static void rp_copy(VkCommandBuffer c, const Surface *src, const Surface *d) {
    sync_all(c);
    VkImageCopy ic = {{VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1}, {0, 0, 0}, {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1}, {0, 0, 0}, {src->hw, src->hh, 1}};
    vkCmdCopyImage(c, src->image, VK_IMAGE_LAYOUT_GENERAL, d->image, VK_IMAGE_LAYOUT_GENERAL, 1, &ic);
    sync_all(c);
}
static void rp_end_cmd(Frame *f) {   /* (the picture's commands ended, as submit() ends a frame's) */
    gpu_time_mark(f, f->cmd, 1);
    ft_end(f);
    check(vkEndCommandBuffer(f->cmd), "ending a picture's commands");
    f->recording = 0;
}
/* Picture k between of the frame's picture run: its bytes put in, its commands run again, the result copied (the slot's
 * fence with the last). */
static void rp_submit(Frame *f, int k) {
    VkCommandBuffer cbs[3] = {f->rp_cb[RP_MAX + k], f->cmd, f->rp_cb[k]};
    int last = k >= f->rp_n;
    VkSubmitInfo si = {VK_STRUCTURE_TYPE_SUBMIT_INFO, NULL, 0, NULL, NULL, 3, cbs, 0, NULL};
    check(vkQueueSubmit(queue, 1, &si, last && f->rp_fence ? f->done : VK_NULL_HANDLE), "running a picture again");
    if (last) f->rp_fence = 0;
    f->rp_next = k + 1;
}
/* Everything of the frame's picture not run yet, run now (and its fence). */
static void rp_flush(Frame *f) {
    while (f->rp_next && f->rp_next <= f->rp_n) { rp_submit(f, f->rp_next); rp_stat_flushed++; }
    if (f->rp_fence) {
        check(vkQueueSubmit(queue, 0, NULL, f->done), "ending a picture's work");
        f->rp_fence = 0;
    }
}
/* (before a picture's work: the earlier pictures' still to run, oldest first - every picture's work in the game's order) */
static void rp_flush_older(const Frame *cur) {
    for (;;) {
        Frame *o = NULL;
        for (u32 i = 0; i < nframes; i++) {
            Frame *f = &frames[i];
            if (f == cur || !f->submitted || !(f->rp_fence || (f->rp_next && f->rp_next <= f->rp_n))) continue;
            if (!o || f->rp_mark < o->rp_mark) o = f;
        }
        if (!o) return;
        rp_flush(o);
    }
}

/* (the GPU thread, gpu_queue.c: the submissions of the picture with `mark`, drawn at `guest`, have all run) Its work
 * submitted, its n pictures between ready to run: n, or 0 - shown as it is. */
static int vk_replay_end(u64 mark, u64 guest, int n) {
    extern volatile int gpu_replay_on;   /* (ipc_vi.c) */
    u64 t0 = rt_clock_ns();
    enter();
    rec_drain();
    if (!lanes) {
        if (!gpu_replay_on) { leave(); return 0; }
        /* on: the drawing's frame so far submitted as it is (a present may have cut this picture in two: nothing between
         * for it), and from the next picture on each is a frame of its own */
        if (frames[frame_at].recording) { submit(VK_NULL_HANDLE, VK_NULL_HANDLE); frame_at = (frame_at + 1) % nframes; }
        lanes = 1; pres_at = PRES0; rp_cut = 0; rs_showing = ~0u;
        for (int s = 0; s < RSETS; s++) rs_mark[s] = 0;
        fprintf(stderr, "[replay] on: the game prepares a picture every 60 Hz frame; the refreshes between show it run again on the card, "
                        "its moving parts blended\n");
        leave();
        return 0;
    }
    Frame *f = &frames[frame_at];
    if (!f->recording) { rp_cut = 0; leave(); return 0; }   /* (nothing drawn since the picture before) */
    end_rendering();
    Surface *src = guest ? find_color(guest) : NULL;
    int why = !gpu_replay_on ? 1 : rp_cut ? 2 : !src || !src->image || n < 1 || n > RP_MAX || f->rp_m != n + 1 ? 3 : 0;
    rp_cut = 0;
    if (!why && !rp_cbs(f)) why = 3;
    u32 set = 0;
    Surface *snap[RP_MAX + 1];
    memset(snap, 0, sizeof snap);
    int begun = 0;
    if (!why) {   /* the copies' surfaces: made with their first commands in copy 0's command buffer, not the picture's */
        set = (rs_at + 1) % RSETS;
        if (set == rs_showing) set = (set + 1) % RSETS;   /* (the set on screen now is not written over) */
        rs_at = set;
        rp_begin(f->rp_cb[0]);
        begun = 1;
        src->used = ++tick;
        u32 w = src->width, h = src->height, fmt = src->format;
        surface_init_cb = f->rp_cb[0];
        for (int k = 0; k <= n; k++) snap[k] = surface(RP_TOKEN(set, k), w, h, fmt, 0);
        surface_init_cb = VK_NULL_HANDLE;
        src = find_color(guest);   /* (still there: surface() lets go of the least recently used only) */
        for (int k = 0; k <= n && !why; k++) {
            Surface *d = snap[k];
            if (!src || !d || d->guest != RP_TOKEN(set, k) || d->hw != src->hw || d->hh != src->hh || d->storage != src->storage) why = 3;
            else { d->srgb = src->srgb; d->view = src->view; d->wide = src->wide; d->klass = src->klass; d->used = ++tick; }
        }
    }
    rp_stat_why[why]++;
    if (why) {   /* shown as it is: its work submitted, nothing between */
        rp_stat_plain++;
        rp_flush_older(f);
        if (begun) {
            check(vkEndCommandBuffer(f->rp_cb[0]), "ending a picture's copy");
            rp_end_cmd(f);
            vkResetFences(device, 1, &f->done);
            VkCommandBuffer cbs[2] = {f->cmd, f->rp_cb[0]};
            VkSubmitInfo si = {VK_STRUCTURE_TYPE_SUBMIT_INFO, NULL, 0, NULL, NULL, 2, cbs, 0, NULL};
            check(vkQueueSubmit(queue, 1, &si, f->done), "submitting a picture");
            f->submitted = 1;
        } else submit(VK_NULL_HANDLE, VK_NULL_HANDLE);
        frame_at = (frame_at + 1) % nframes;
        leave();
        return 0;
    }
    rp_copy(f->rp_cb[0], src, snap[0]);
    check(vkEndCommandBuffer(f->rp_cb[0]), "ending a picture's copy");
    for (int k = 1; k <= n; k++) {
        VkCommandBuffer pc = f->rp_cb[RP_MAX + k];
        rp_begin(pc);
        sync_all(pc);
        {   /* (one copy command for each run of them between the same two buffers) */
            VkBufferCopy bc[256];
            u32 nb = 0;
            VkBuffer bs = VK_NULL_HANDLE, bd = VK_NULL_HANDLE;
            for (u32 i = 0; i < f->npatches; i++) {
                const RpPatch *p = &f->patches[i];
                if (p->k != (u32)k) continue;
                if (nb && (p->src != bs || p->dst != bd || nb == 256)) { vkCmdCopyBuffer(pc, bs, bd, nb, bc); nb = 0; }
                bs = p->src; bd = p->dst;
                bc[nb++] = (VkBufferCopy){p->soff, p->doff, p->size};
            }
            if (nb) vkCmdCopyBuffer(pc, bs, bd, nb, bc);
        }
        sync_all(pc);
        check(vkEndCommandBuffer(pc), "ending a picture between's bytes");
        VkCommandBuffer cc = f->rp_cb[k];
        rp_begin(cc);
        rp_copy(cc, src, snap[k]);
        check(vkEndCommandBuffer(cc), "ending a picture between's copy");
    }
    rp_end_cmd(f);
    rp_flush_older(f);
    vkResetFences(device, 1, &f->done);
    VkCommandBuffer cbs[2] = {f->cmd, f->rp_cb[0]};
    VkSubmitInfo si = {VK_STRUCTURE_TYPE_SUBMIT_INFO, NULL, 0, NULL, NULL, 2, cbs, 0, NULL};
    check(vkQueueSubmit(queue, 1, &si, VK_NULL_HANDLE), "submitting a picture");
    f->submitted = 1; f->rp_fence = 1; f->rp_n = n; f->rp_next = 1; f->rp_mark = mark;
    rs_mark[set] = mark; rs_n[set] = n; rs_slot[set] = frame_at;
    frame_at = (frame_at + 1) % nframes;
    rp_stat_pictures++;
    rp_stat_ns += rt_clock_ns() - t0;
    u64 now = rt_now_ns();
    if (!rp_said) rp_said = now;
    if (now - rp_said >= 10000000000ull) {
        u64 pics = rp_stat_pictures ? rp_stat_pictures : 1;
        fprintf(stderr, "[replay] the last 10 s: %llu pictures run again (%d between each), %llu shown as they are (%llu replay going off, %llu submitted "
                        "in parts, %llu no picture to copy); pictures between run a refresh before their showing %llu, before the next picture %llu; "
                        "%.1f KB of moving bytes a picture (%.0f buffers); the drawing thread's picture end %.3f ms\n",
                (unsigned long long)rp_stat_pictures, n, (unsigned long long)rp_stat_plain, (unsigned long long)rp_stat_why[1],
                (unsigned long long)rp_stat_why[2], (unsigned long long)rp_stat_why[3], (unsigned long long)rp_stat_shown,
                (unsigned long long)rp_stat_flushed, rp_stat_patch_bytes / 1024.0 / pics / (n ? n : 1), (double)rp_stat_patches / pics / (n ? n : 1),
                rp_stat_ns / 1e6 / pics);
        rp_stat_pictures = rp_stat_plain = rp_stat_shown = rp_stat_flushed = rp_stat_patches = rp_stat_patch_bytes = rp_stat_ns = 0;
        memset(rp_stat_why, 0, sizeof rp_stat_why);
        rp_said = now;
    }
    leave();
    return n;
}
/* (the vsync thread) Picture k of the picture with `mark` - 0 its own, 1 to n the pictures between - run if it has not been
 * (the ones before it it skips are not run), and its copy's name in *token for gfx_present. 1, or 0: there is none. */
static int vk_replay_show(u64 mark, int k, u64 *token) {
    enter();
    int set = -1;
    for (int s = 0; s < RSETS; s++)
        if (mark && rs_mark[s] == mark) set = s;
    if (!lanes || set < 0 || k < 0 || k > rs_n[set]) { leave(); return 0; }
    if (token) { *token = RP_TOKEN(set, k); rs_showing = (u32)set; }
    Frame *f = &frames[rs_slot[set]];
    if (k > 0 && f->rp_mark == mark && f->submitted && f->rp_next && f->rp_next <= k && k <= f->rp_n) { rp_submit(f, k); rp_stat_shown++; }
    leave();
    return 1;
}
/* (the vsync thread) motion replay off: what is still to run, run; the drawing's frame the pictures' frame again */
static void vk_replay_stop(void) {
    enter();
    if (lanes) {
        rec_drain();
        rp_flush_older(NULL);
        lanes = 0; rp_cut = 0; rs_showing = ~0u;
        for (int s = 0; s < RSETS; s++) rs_mark[s] = 0;
        fprintf(stderr, "[replay] off: the game prepares every picture again\n");
    }
    leave();
}

/* Words to guest memory, through GPU addresses (as gpu_d3d11.c writes results back while learning). */
static void write_gpu(u64 va, const u8 *src, u64 n) {
    for (u64 done = 0; done < n;) {
        u64 k = 0x1000 - ((va + done) & 0xFFF);
        if (k > n - done) k = n - done;
        u64 g = gpu_va_to_guest(va + done);
        if (g) { memcpy(P(void, g), src + done, k); gpu_rb_wrote(g, k); }
        done += k;
    }
}

/* Once a frame: regions no launch wrote for a while are given up (memory a scene leaves is handed out
 * again; the guest's copy is the data then). */
static void residents_retire(void) {
    for (u32 i = 0; i < nresidents; i++)
        if (residents[i].buf && gfx_stat_presented - residents[i].written > RESIDENT_IDLE) { resident_drop(&residents[i]); vk_stat_residents_retired++; }
}

static void residents_unmapped(u64 lo, u64 hi, int guest) {
    for (u32 i = 0; i < nresidents; i++) {
        Resident *r = &residents[i];
        u64 a = guest ? r->guest : r->va;
        if (r->buf && a < hi && lo < a + r->size) resident_drop(r);
    }
    for (u32 i = 0; i < MAX_INPUTS; i++) {
        Resident *r = &inputs[i];
        u64 a = guest ? r->guest : r->va;
        if (r->buf && a < hi && lo < a + r->size) resident_drop(r);
    }
#ifdef __linux__
    for (u32 i = 0; i < STILL_SETS * STILL_WAYS; i++) {
        u64 a = guest ? stills[i].guest : stills[i].va;
        if (stills[i].va && a < hi && lo < a + stills[i].size) still_drop(&stills[i]);
    }
#endif
}

/* ---- the makers: threads that make shaders and pipelines (gpu_d3d11.c's compiler threads) ------------- */
/* A draw whose shaders or pipeline are not made yet is skipped, as Direct3D 11's are while its shaders
 * compile: the game's frame does not wait for a driver's compiler (vkd3d-shader's SPIR-V of the bigger
 * programs takes the driver a second or more). Big stacks: drivers' compilers recurse. */
typedef struct Job { struct Job *next; void (*run)(struct Job *job); } Job;
static SRWLOCK jobs_lock = SRWLOCK_INIT;
static CONDITION_VARIABLE jobs_cv = CONDITION_VARIABLE_INIT;
static Job *jobs_head, *jobs_tail;
static volatile LONG jobs_pending;
static u32 nmakers;

/* ---- the compiling threads: what they make (crash reports, SSBU_VK_SKIP_PIPE) and a landing past their stacks' top ----
 * NVIDIA's shader compiler on GeForce RTX 50 cards (nvgpucomp64.dll) reads past the top of the stack of the thread that
 * asked for the pipeline: each thread that makes pipelines (the makers, the warm threads, the preparation) is started
 * with readable memory past its stack's top, SSBU_VK_STACK_LANDING (gpu_vk_landing.c: what the reports showed, the
 * modes, the fill; 1 is #629's 64 KB of zeros, 2 the default since 0.5.5).
 *
 * The pipeline each such thread is making is noted too (two stores around the driver's call; no log line), and a
 * crash or freeze report lists them (vk_report_compiles): its record sum (the 8 hex digits the warm list's groups
 * and the "made in play" lines name) and its programs' hashes. SSBU_VK_SKIP_PIPE=<sum or program hash>[,...]: those
 * pipelines (and compute programs) are not given to the driver, in the warm start or in play; a draw that needs one
 * is skipped, as one whose pipeline the driver could not make. Unset: nothing skipped. */
HANDLE vk_landing_thread(SIZE_T stack, DWORD flags, LPTHREAD_START_ROUTINE fn, void *arg);   /* gpu_vk_landing.c */
void vk_landing_report(void (*line)(const char *text));
int vk_landing_status(char *text, size_t n);
/* CreateThread for a thread that makes pipelines: with SSBU_VK_STACK_LANDING its landing made before it is returned. */
static HANDLE compile_thread(SIZE_T stack, DWORD flags, LPTHREAD_START_ROUTINE fn, void *arg) {
    return vk_landing_thread(stack, flags, fn, arg);
}

/* (0.6.4) The arc of Zelda's down smash (effect P_ZeldaSmashLwArc, emitter arc1; pipeline 77f31e8d, vs 4ad57adbdfd50e81) is left out on
 * GeForce RTX 50 cards: neither made nor drawn. 3 of the 5 fights with her on such cards in the testers' data lost the device, each with
 * the arc in its last 4 frames; none of 299 without her did, nor any of 19 with her on older cards. Not proven: a device lost there all the same says it was
 * something else (lost_report says whether the arc was asked for). Its pixel program draws nothing else in the game, and is told by its
 * own hash, whatever the state it is drawn with. Only the picture lacks the arc: nothing the game computes reads it back.
 * The cards by their PCI device numbers, a block of 128 for each chip (the PCI ID Repository's list of 25/12/2026 and the README of
 * NVIDIA's open-gpu-kernel-modules 620.85.02 agree): GB202 2b80, GB203 2c00, GB206 2d00, GB207 2d80, GB205 2f00; laptops' and RTX PRO's
 * lie in the same blocks. Not GB20B, 2e00: RTX Spark and GB10, no RTX 50.
 * SSBU_VK_ZELDA_ARC=1: drawn on every card; 0: left out on every card (a test). */
#define ZELDA_ARC_PS 0x66030d9d1ae9eecbull
static int rtx50_card(u32 vendor, u32 id) {
    u32 block = id & ~0x7Fu;
    return vendor == 0x10de && (block == 0x2b80 || block == 0x2c00 || block == 0x2d00 || block == 0x2d80 || block == 0x2f00);
}
static int arc_out;                     /* (left out on this card: set at the start, before anything is made) */
static u64 arc_asked, arc_asked_at;     /* (the drawing thread's: the draws left out, and the last one's frame) */
static void arc_out_set(u32 vendor, u32 id) {
    const char *e = getenv("SSBU_VK_ZELDA_ARC");
    arc_out = e && *e ? *e == '0' : rtx50_card(vendor, id);
    if (arc_out)
        fprintf(stderr, "[vulkan] left out on this card (%04x:%04x): the arc of Zelda's down smash, pipeline 77f31e8d: %s (SSBU_VK_ZELDA_ARC=1 draws it)\n", vendor, id,
                e && *e ? "SSBU_VK_ZELDA_ARC=0" : "GeForce RTX 50 cards lost the graphics device as it was drawn");
    else if (rtx50_card(vendor, id)) fprintf(stderr, "[vulkan] SSBU_VK_ZELDA_ARC=1: the arc of Zelda's down smash is drawn on this GeForce RTX 50 card\n");
}

/* What each compiling thread is making: a slot per thread, set before the driver's call and cleared after. */
#define MAKING_SLOTS 128
static struct { volatile DWORD tid; volatile LONG busy; u32 sum; u8 kind; u64 vs, ps, since; } making[MAKING_SLOTS];
static volatile LONG making_n;
static _Thread_local int making_at = -1;
enum { MAKING_PIPE = 1, MAKING_WARM_PIPE, MAKING_COMPUTE, MAKING_WARM_COMPUTE };
/* "<list>.at-driver" (at_driver_open): the warm start's and the pass's pipelines that are at the driver right now, in a small file mapped
 * into memory. However the process ends - a crash no handler sees, killed - the system keeps what it says, and the next start reads it. */
#define AT_DRIVER_MAGIC 0x33445441u
#define DONE_WORDS 2048   /* (65,536 records, by their place in the list) */
typedef struct AtDriver {
    u32 magic, driver, list;
    volatile LONG alone, ended;    /* (one at a time: suspects_make; the process ended as it should: at_driver_over) */
    u32 idle, before;              /* (the pass: rounds in a row that added nothing, and how many were done as this one began) */
    u32 named, most;               /* (rounds in a row that at best found one to leave out, and the most records a round has seen really made) */
    u32 pad;
    u64 last_alone;                /* (what the process before this one ended with, alone at the driver) */
    volatile u64 sum[MAKING_SLOTS];
    volatile LONG done[DONE_WORDS];   /* (the pass: a bit for each record that has been through the driver, for good or not) */
} AtDriver;
static AtDriver *at_driver;
static void making_begin(int kind, u32 sum, u64 vs, u64 ps) {
    if (making_at < 0) {
        LONG i = InterlockedIncrement(&making_n) - 1;
        making_at = i < MAKING_SLOTS ? (int)i : MAKING_SLOTS;
        if (making_at < MAKING_SLOTS) making[making_at].tid = GetCurrentThreadId();
    }
    if (making_at >= MAKING_SLOTS) return;
    making[making_at].kind = (u8)kind; making[making_at].sum = sum; making[making_at].vs = vs; making[making_at].ps = ps;
    making[making_at].since = GetTickCount64();
    if (at_driver && (kind == MAKING_WARM_PIPE || kind == MAKING_WARM_COMPUTE)) at_driver->sum[making_at] = sum ? sum : vs;
    InterlockedExchange(&making[making_at].busy, 1);
}
static void making_end(void) {
    if (making_at < 0 || making_at >= MAKING_SLOTS) return;
    InterlockedExchange(&making[making_at].busy, 0);
    if (at_driver) at_driver->sum[making_at] = 0;
}

/* SSBU_VK_SKIP_PIPE: record sums (up to 8 hex digits) and program hashes (more), as the crash reports name them. */
static u64 skip_pipes[64];
static int nskip_pipes = -1;
/* (0.6.3) vulkan_skip_auto.txt in the shader cache's folder: the pipelines (record sums; a compute program's hash) the
 * graphics driver's own shader compiler crashed the game on, one a line, written by warm_crash_note when exactly one
 * was being made at the time. Later starts leave them out as SSBU_VK_SKIP_PIPE does: a draw that needs one is skipped
 * (an effect may not show) rather than the same crash at the same moment again - NVIDIA's nvgpucomp64.dll on Kirby's
 * flaming hammer, pipeline 831aa03d, every time on one PC. Deleting the file tries them again; SSBU_VK_AUTO_SKIP=0
 * neither reads nor writes it.
 * (0.6.4) That file is of no driver version, and stood for ever. With every shader loaded (SSBU_VK_LOAD_ALL, not 0) it is not read any
 * more, and left where it is: the preparation finds out by itself what this version stops at (pass_over_path). What a draw alone
 * needs, in no list, is noted in vulkan_skip_<driver version>.txt. */
static const char *cache_dir(void);
static char auto_skip_path[1100];
static int auto_skip_off = -1;
static volatile LONG64 vk_stat_skip_listed;
static int pipe_skip_listed(u32 sum, u64 vs, u64 ps) {
    if (nskip_pipes < 0) {
        int n = 0;
        const char *e = getenv("SSBU_VK_SKIP_PIPE");
        for (const char *p = e; p && *p && n < 64;) {
            char *end;
            if (*p == ',' || *p == ' ' || *p == ';') { p++; continue; }
            unsigned long long v = strtoull(p, &end, 16);
            if (end == p) break;
            if (v) skip_pipes[n++] = v;
            p = end;
        }
        if (n) fprintf(stderr, "[vulkan] SSBU_VK_SKIP_PIPE: %d pipelines or programs are not given to the driver (draws that need them are skipped)\n", n);
        const char *off = getenv("SSBU_VK_AUTO_SKIP");
        auto_skip_off = off && !strcmp(off, "0");
        if (!auto_skip_off) {
            const char *all = getenv("SSBU_VK_LOAD_ALL");   /* (not load_all(): the menus' own pass is one of its steps) */
            if (all && *all == '0') snprintf(auto_skip_path, sizeof auto_skip_path, "%s/vulkan_skip_auto.txt", cache_dir());
            else {
                static volatile LONG said;
                char old[1100];   /* (several threads may be here at once: auto_skip_path is never the old one's name) */
                snprintf(old, sizeof old, "%s/vulkan_skip_auto.txt", cache_dir());
                snprintf(auto_skip_path, sizeof auto_skip_path, "%s/vulkan_skip_%x.txt", cache_dir(), lost_driver);
                if (GetFileAttributesA(old) != INVALID_FILE_ATTRIBUTES && !InterlockedExchange(&said, 1))
                    fprintf(stderr, "[vulkan] %s, an earlier version's list, is not read any more: what it names is made again\n", old);
            }
            FILE *f = fopen(auto_skip_path, "r");
            int took = 0;
            if (f) {
                char ln[64];
                while (n < 64 && fgets(ln, sizeof ln, f)) {
                    unsigned long long v = strtoull(ln, NULL, 16);
                    if (v) { skip_pipes[n++] = v; took++; }
                }
                fclose(f);
            }
            if (took)
                fprintf(stderr, "[vulkan] %d pipelines the graphics driver crashed on before are left out (draws that need them are skipped; "
                                "delete %s to try them again, SSBU_VK_AUTO_SKIP=0 ignores it)\n", took, auto_skip_path);
        }
        nskip_pipes = n;
    }
    for (int i = 0; i < nskip_pipes; i++)
        if ((sum && skip_pipes[i] == sum) || (vs && skip_pipes[i] == vs) || (ps && skip_pipes[i] == ps)) {
            if (InterlockedIncrement64(&vk_stat_skip_listed) <= 10)
                fprintf(stderr, "[vulkan] SSBU_VK_SKIP_PIPE: pipeline %08x (vs %016llx ps %016llx) not made\n", sum, (unsigned long long)vs, (unsigned long long)ps);
            return 1;
        }
    return 0;
}

static DWORD WINAPI maker_main(void *unused) {
    (void)unused;
    for (;;) {
        AcquireSRWLockExclusive(&jobs_lock);
        while (!jobs_head) SleepConditionVariableSRW(&jobs_cv, &jobs_lock, INFINITE, 0);
        Job *j = jobs_head;
        jobs_head = j->next;
        if (!jobs_head) jobs_tail = NULL;
        ReleaseSRWLockExclusive(&jobs_lock);
        j->run(j);
        InterlockedDecrement(&jobs_pending);
    }
}

static void job_add(Job *j) {
    /* Thread creation can fail under memory pressure. Do not leave jobs queued forever. */
    if (!nmakers) { j->run(j); return; }
    j->next = NULL;
    InterlockedIncrement(&jobs_pending);
    AcquireSRWLockExclusive(&jobs_lock);
    if (jobs_tail) jobs_tail->next = j;
    else jobs_head = j;
    jobs_tail = j;
    ReleaseSRWLockExclusive(&jobs_lock);
    WakeConditionVariable(&jobs_cv);
}

static void makers_start(void) {
    u32 want = rt_cpu_count() / 2;
    if (want < 1) want = 1;
    if (want > 6) want = 6;
    nmakers = 0;
    for (u32 i = 0; i < want; i++) {
        HANDLE t = compile_thread(64ull << 20, STACK_SIZE_PARAM_IS_A_RESERVATION, maker_main, NULL);   /* (SSBU_VK_STACK_LANDING) */
        if (!t) continue;
        nmakers++;
        SetThreadPriority(t, THREAD_PRIORITY_BELOW_NORMAL);
        CloseHandle(t);
    }
    if (!nmakers) fprintf(stderr, "[vulkan] no compiler workers could start; compiling synchronously\n");
}

/* SSBU_VK_WAIT=1: draws wait for their shaders and pipelines instead (every draw drawn: pictures to
 * compare with Direct3D 11's, which waits the same way with SSBU_SHADER_WAIT... when it has it). */
static int wait_makes(void) {
    static int v = -1;
    if (v < 0) v = getenv("SSBU_VK_WAIT") && atoi(getenv("SSBU_VK_WAIT")) != 0;
    return v;
}
static void wait_for(volatile LONG *state) {
    while (!*state) SwitchToThread();
}
/* What each stage's constant buffer slot was given last in this frame, with a copy of the bytes (gpu_d3d11.c's
 * last_upload): the same bytes from the same place again - most of a frame's 64 KB program constants, outside
 * the write-watched area, so not kept - get the same view, compared rather than copied again. */
/* SSBU_VK_MEMO=0: what a submission's draws found once is looked at again each time (constant buffers compared,
 * shaders fingerprinted, textures looked up), as before: for measuring, and if a picture ever differs.
 * SSBU_VK_MEMO=check: both, every time, and the status lines count the answers that differed (the test). */
static u64 vk_stat_memo_checked, vk_stat_memo_wrong[3];   /* (constant buffers, shaders, textures) */
static int memo_on(void) {   /* 0 off, 1 on, 2 checked */
    static int on = -1;
    if (on < 0) {
        const char *v = getenv("SSBU_VK_MEMO");
        on = v && !strcmp(v, "check") ? 2 : !(v && *v == '0');
    }
    return on;
}
typedef struct LastCb { u64 va, serial, batch, wseq, gen, g; u32 size, cap, run; VkBufferView view; u8 *copy; } LastCb;   /* (run: the bytes mapped, the rest zeros;
 * batch, gen: the submission it was last found the same in, and writes_over then) */
static LastCb last_cb[2][18];
static u64 vk_stat_cb_compared, vk_stat_cb_same, vk_stat_cb_unchanged;
/* Big ones whose place changes from draw to draw (a ring of per-draw constants, each draw binding 64 KB
 * from its own start): GPU memory in 128 KB windows from 64 KB boundaries, read page by page as read_gpu
 * does (zeros where unmapped), copied once a submission - unless a page's mapping changed or the GPU's own
 * commands wrote it since (the window's signature: each page's guest address and write count) - and each
 * draw a view into the window holding its binding. */
#define WINDOWS 2048
#define WINDOW (128u << 10)
typedef struct Window { u64 base, serial, batch, sig; VkBuffer buf; VkDeviceSize off; } Window;
static Window windows[WINDOWS];
static u64 vk_stat_window_hits, vk_stat_window_copies;
static VkBufferView upload_window(u64 va, u32 size) {
    u64 base = va & ~0xFFFFull;
    if (size > 0x10000 || (va - base) % texel_align) return VK_NULL_HANDLE;
    u64 sig = any_gen;
    for (u64 o = 0; o < WINDOW; o += 0x1000) {
        u64 g = gpu_va_to_guest(base + o);
        sig = (sig ^ g) * 0x100000001B3ull + (g ? block_gen[KEPT_BLOCK(g >> 16)] : 0);
    }
    Window *w = &windows[(base >> 16) * 0x9E3779B97F4A7C15ull >> 53 & (WINDOWS - 1)];
    cmd();
    if (!(w->buf && w->base == base && w->serial == frames[frame_at].serial && w->batch == gpu_stat_batches && w->sig == sig)) {
        u8 *dst = arena(WINDOW, texel_align, &w->buf, &w->off);
        if (!dst) { w->buf = VK_NULL_HANDLE; return VK_NULL_HANDLE; }
        read_gpu(base, WINDOW, dst);
        w->base = base; w->serial = frames[frame_at].serial; w->batch = gpu_stat_batches; w->sig = sig;
        vk_stat_window_copies++;
        vk_stat_upload_bytes += WINDOW;
    } else vk_stat_window_hits++;
    return arena_view(w->buf, w->off + (va - base), (size + 15) & ~15u);
}

/* Big ones (4 KB or more) by their place, for the frame: a slot takes turns between several. */
#define BIG_CBS 1024
static LastCb big_cb[BIG_CBS];
static VkBufferView upload_slot(int stage, u32 slot, u64 va, u32 size) {
    /* The slot still has its previous serial until cmd() begins it. Do not reuse a view
     * against that old serial just before cmd() destroys the previous frame's views. */
    cmd();
    LastCb *l = size >= 0x1000 ? &big_cb[((va >> 4) * 0x9E3779B97F4A7C15ull ^ size) >> 54 & (BIG_CBS - 1)]
                               : &last_cb[stage == SHADER_VERTEX ? 0 : 1][slot];
    /* (found the same in this submission and unwritten since: as below, without looking through its pages first -
     * a mapping that changes meanwhile counts as a write: note_wrote(0, 0)) */
    if (l->view && l->run && l->va == va && l->size == size && l->batch == gpu_stat_batches && l->serial == frames[frame_at].serial && memo_on() == 1 &&
        (unwritten_since(l->wseq, l->g, l->run) || l->gen == writes_over(l->g, l->run))) {
        l->wseq = write_seq;
        vk_stat_cb_unchanged++;
        return l->view;
    }
    u64 g = size ? gpu_va_to_guest(va) : 0;
    /* the bytes mapped in one piece from va; a 64 KB binding often runs past what is mapped, which reads as
     * zeros: then the mapped part is compared */
    u32 run = 0;
    if (g) {
        run = 0x1000 - (u32)(va & 0xFFF);
        while (run < size && gpu_va_to_guest(va + run) == g + run) run += 0x1000;
        if (run > size) run = size;
        for (u32 o = run; o < size && run; o += 0x1000)
            if (gpu_va_to_guest(va + o)) run = 0;   /* (mapped elsewhere: not compared) */
    }
    const u8 *src = run ? P(const u8, g) : NULL;
    if (src && gone_in(src, run)) src = NULL;   /* (some of it gone this submission: uploaded, zeros there, not compared) */
    u64 gen = 0;
    int have_gen = 0;
    if (src && l->view && l->va == va && l->size == size && l->run == run && l->serial == frames[frame_at].serial) {
        /* (in the submission it was found the same in, unwritten by the GPU's commands since: the same bytes,
         * as upload() takes them - not compared again) */
        if (l->batch == gpu_stat_batches && memo_on() &&
            (unwritten_since(l->wseq, g, run) || ((have_gen = 1, gen = writes_over(g, run)) == l->gen))) {
            if (memo_on() == 2) { vk_stat_memo_checked++; if (!guest_same(l->copy, src, run)) vk_stat_memo_wrong[0]++; }
            l->wseq = write_seq;
            vk_stat_cb_unchanged++;
            return l->view;
        }
        vk_stat_cb_compared++;
        if (guest_same(l->copy, src, run)) {   /* (0 too when some of it is gone: copied again, zeros there) */
            vk_stat_cb_same++; l->batch = gpu_stat_batches; l->wseq = write_seq;
            l->gen = have_gen ? gen : writes_over(g, run); l->g = g;
            return l->view;
        }
    }
    VkBufferView v = size >= 0x1000 ? upload_window(va, size) : VK_NULL_HANDLE;
    if (!v) {
        u64 r0 = vk_stat_reused;
        v = upload(va, size);
        if (vk_stat_reused == r0) { vk_stat_cb_copies[size >= 0x1000]++; vk_stat_cb_bytes[size >= 0x1000] += size; }
    }
    if (!src || v == dummy_texels) { l->view = VK_NULL_HANDLE; return v; }
    if (l->cap < size) {
        free(l->copy);
        l->cap = size;
        if (!(l->copy = malloc(size))) { l->cap = 0; l->view = VK_NULL_HANDLE; return v; }
    }
    if (!have_gen) gen = writes_over(g, run);
    if (!guest_read(l->copy, src, run)) { l->view = VK_NULL_HANDLE; return v; }   /* (some of it gone: nothing to compare with) */
    l->va = va; l->size = size; l->run = run; l->serial = frames[frame_at].serial; l->view = v;
    l->batch = gpu_stat_batches; l->wseq = write_seq; l->gen = gen; l->g = g;
    return v;
}

typedef struct WarmKey { u64 hash, table_hash; u32 vs_outputs, stage; } WarmKey;   /* (no padding: hashed and compared as bytes) */
/* A program's shader module, there while something needs it (prog_take, prog_give, below). The program's address is its name in
 * the pipelines' keys: a module's own handle is given out again by the driver once the module is gone. */
typedef struct Prog { WarmKey k; VkShaderModule module; SRWLOCK lock; int use, keep; } Prog;   /* (keep: no file to make it from again) */
/* ---- shaders ---------------------------------------------------------------------------------------- */
typedef struct TranslationInput {
    u8 *program, *cb[18];
    u32 size, cb_size[18], local[3], shared;
    int alpha;
} TranslationInput;
static void translation_input_free(TranslationInput *in) {
    if (!in) return;
    free(in->program);
    for (u32 i = 0; i < 18; i++) free(in->cb[i]);
    free(in);
}
static u32 translation_input_read(void *user, u32 bank, u32 offset) {
    const TranslationInput *in = user;
    u32 v = 0;
    if (bank < 18 && in->cb_size[bank] >= 4 && offset <= in->cb_size[bank] - 4)
        memcpy(&v, in->cb[bank] + offset, 4);
    return v;
}
typedef struct VShader {
    Job job;            /* (first: the job is the shader) */
    TranslationInput *input;
    volatile LONG translated;
    u64 hash, table_hash;
    u32 vs_outputs;
    int stage;
    volatile LONG state;   /* 0 being made, 1 ready, 2 failed */
    VkPipeline compute;    /* (a compute program's pipeline, made with it) */
    u64 launched;          /* (the frame, its serial, of a compute program's last launch: lost_report) */
    u32 written_mask, learn_runs;   /* compute: storage buffers it was seen to write, over its first runs */
    Prog own, *prog;       /* (the warm list's when it has the program, so the pipelines made ahead are found) */
    VkDescriptorUpdateTemplate tmpl;   /* (stage_set's writes for this program, made at its first set; 0 with tmpl_failed: none) */
    int tmpl_failed;
    int glslang;        /* its SPIR-V is glslang's: SV_VertexID is the vertex index itself (see vk_draw) */
    struct WarmShader *publish;   /* our module given to the warm start */
    char name[64];
    ShaderInfo info;
    ShaderInfo *told;   /* (SSBU_VK_INFO_CHECK: the stored one, compared with the translation) */
} VShader;
static VShader **vshaders;
static u32 nvshaders, vshaders_cap;
typedef struct VSlot { u64 g, key, print; u32 size; VShader *s; u64 tables_at, batch, wseq, gen; } VSlot;   /* (batch, gen: the submission
 * its fingerprint was last found the same in, and writes_over then: not taken again in it) */
#define VSLOTS 16384
static VSlot vslots[VSLOTS];

typedef struct CbufSource { const CbBinding *cb; } CbufSource;
static u32 read_cbuf_word(void *user, u32 bank, u32 offset) {
    const CbufSource *src = user;
    u32 v = 0;
    if (bank < 18 && src->cb[bank].address && offset + 4 <= src->cb[bank].size) read_gpu(src->cb[bank].address + offset, 4, &v);
    return v;
}
static u64 table_hash(const ShaderInfo *info, CbufSource *src) {
    u64 h = 0;
    for (u32 t = 0; t < info->ntables; t++)
        for (u32 e = 0; e < info->table[t].count; e++)
            h = (h ^ read_cbuf_word(src, info->table[t].bank, info->table[t].offset + 4 * e)) * 1099511628211ull;
    return h || !info->ntables ? h : 1;   /* (a table of zeros: 0 is a program without tables) */
}
static u64 tables_place(const ShaderInfo *info, const CbBinding *cb) {
    if (!info->ntables) return 0;
    for (u32 t = 0; t < info->ntables; t++) if (info->table[t].bank != 1) return 0;
    return cb[1].address ? cb[1].address ^ (u64)cb[1].size << 48 : 0;
}
static u64 fingerprint(const u8 *p, u32 size) {
    u64 h = size;
    for (u32 i = 0; i < 32; i++) {
        u64 v;
        memcpy(&v, p + (((u64)size - 8) * i / 31 & ~7ull), 8);
        h = (h ^ v) * 1099511628211ull;
    }
    return h;
}

/* The SPIR-V's version in its names, markers and lists: the exact-f32tof16 translation's on AMD (#353). */
static unsigned spv_version(void) { return SHADER_CACHE_SPV_VERSION + (shader_exact_f16() ? SHADER_CACHE_SPV_EXACT_F16 : 0) + (shader_vertex_input() ? SHADER_CACHE_SPV_VERTEX_INPUT : 0); }

static const char *cache_dir(void) {
    static char dir[1024];
    if (!dir[0]) {   /* (gpu_d3d11.c's: SSBU_SHADER_CACHE, else beside the modules) */
        if (getenv("SSBU_SHADER_CACHE")) snprintf(dir, sizeof dir, "%s", getenv("SSBU_SHADER_CACHE"));
        else snprintf(dir, sizeof dir, "%s/../shadercache", rt_data_dir);
        CreateDirectoryA(dir, NULL);
    }
    return dir;
}

/* Which translator makes the SPIR-V (chosen once, at the first shader): glslang from the HLSL when its
 * library loads (no fxc, no DXBC: gpu_spirv.h), else vkd3d-shader from the DXBC when the build has it.
 * SSBU_VK_SPIRV=vkd3d or glslang asks for one; the other is taken if it is missing. */
static int use_glslang(void) {
    static int v = -1;
    if (v < 0) {
        const char *want = getenv("SSBU_VK_SPIRV");
        char why[300] = "";
        int glslang = spirv_have_glslang(why, sizeof why), vkd3d = spirv_have_vkd3d();
        v = glslang && (!vkd3d || !want || _stricmp(want, "vkd3d") != 0);
        fprintf(stderr, "[vulkan] shaders: %s%s%s\n", v ? "glslang (HLSL to SPIR-V, ssbu_glslang.dll)" : "vkd3d-shader (DXBC to SPIR-V)",
                !glslang ? "; no glslang: " : "", !glslang ? why : "");
    }
    return v;
}

/* glslang for a game program of this stage (SHADER_*): SSBU_VK_GLSLANG_STAGES=<mask> (bit 0 vertex, 1 pixel,
 * 2 compute; debugging, with both translators in the build) gives the others to vkd3d-shader. */
static int glslang_for(int stage) {
    static int mask = -1;
    if (mask < 0) mask = getenv("SSBU_VK_GLSLANG_STAGES") ? atoi(getenv("SSBU_VK_GLSLANG_STAGES")) & 7 : 7;
    return use_glslang() && (spirv_have_vkd3d() ? mask >> stage & 1 : 1);
}

/* A file's bytes (malloc'd; *size), or NULL. */
static void *read_file(const char *path, size_t *size) {
    void *data = NULL;
    *size = 0;
    FILE *f = fopen(path, "rb");
    if (!f) return NULL;
    fseek(f, 0, SEEK_END);
    long n = ftell(f);
    fseek(f, 0, SEEK_SET);
    if (n > 0 && (data = malloc((size_t)n)) && fread(data, 1, (size_t)n, f) == (size_t)n) *size = (size_t)n;
    else { free(data); data = NULL; }
    fclose(f);
    return data;
}

/* bytes written to `path` through a file of this process's, then renamed (another process may write it too) */
static void write_file(const char *path, const void *data, size_t size) {
    char tmp[1240];
    snprintf(tmp, sizeof tmp, "%s.vk%lu.tmp", path, GetCurrentProcessId());
    FILE *o = fopen(tmp, "wb");
    if (o) {
        int ok = fwrite(data, 1, size, o) == size;
        if (fclose(o) || !ok || !MoveFileExA(tmp, path, MOVEFILE_REPLACE_EXISTING)) DeleteFileA(tmp);
    }
}

/* ---- the warm start's programs ---------------------------------------------------------------------- */
/* The pipelines the game drew with are listed in a file (further down: the warm list), and made again at the
 * next start by threads of their own, before the game asks for them: a first draw then finds its pipeline
 * made, and waits for no compiler. A listed pipeline names its programs by the keys of their SPIR-V files
 * (shader_cache_file_spv); the warm threads load those into this table, and a draw's new program (find_shader)
 * takes its module from here instead of making its own - the same module a listed pipeline was made with,
 * which is what a pipeline is found by (PipeKey). glslang's programs only: vkd3d-shader's are not listed. */
enum { WARM_LISTED, WARM_LOADING, WARM_READY, WARM_NONE, WARM_GAME };   /* (GAME: a draw makes it, and gives it: READY or NONE after) */
typedef struct WarmShader { WarmKey k; u32 used; volatile LONG state; Prog prog; VkPipeline compute; u32 info, refused; } WarmShader;   /* (info: its record in infos, its place + 1; refused: it has a file, the driver did not take it) */
static WarmShader *warm_shaders;   /* by key, open addressing; not changed once the warm threads run (the states are) */
static u32 warm_shader_slots;
static u64 vk_stat_warm_taken;
static volatile LONG64 vk_stat_warm_loaded, vk_stat_warm_pipelines;
static u32 desc_hash(const void *d, size_t size);

static WarmShader *warm_find(const WarmKey *k) {
    if (!warm_shader_slots) return NULL;
    for (u32 h = desc_hash(k, sizeof *k) & (warm_shader_slots - 1);; h = (h + 1) & (warm_shader_slots - 1)) {
        WarmShader *w = &warm_shaders[h];
        if (!w->used) return NULL;
        if (!memcmp(&w->k, k, sizeof *k)) return w;
    }
}
static void warm_list_compute(const WarmKey *k);

/* ---- the programs' modules ---------------------------------------------------------------------------------------
 * A driver keeps a copy of a module's SPIR-V while the module lives (AMD's: 12,900 modules, 0.9 GB), and a pipeline
 * already made does not need it. So a module made from a file is held only while pipelines are made with it, and made again
 * from the file for a later one (0.1 ms). SSBU_VK_MOD_DROP=0: kept, once made. */
static VkShaderModule mod_remake(const WarmKey *k);   /* (below warm_load: the program's SPIR-V file) */
static volatile LONG mod_made, mod_given;
static int mods_kept(void) {
    static int v = -1;
    if (v < 0) { const char *e = getenv("SSBU_VK_MOD_DROP"); v = e && *e == '0'; }
    return v;
}
static VkShaderModule prog_take(Prog *p) {
    AcquireSRWLockExclusive(&p->lock);
    if (!p->module && (p->module = mod_remake(&p->k)) != VK_NULL_HANDLE) InterlockedIncrement(&mod_made);
    if (p->module) p->use++;
    VkShaderModule m = p->module;
    ReleaseSRWLockExclusive(&p->lock);
    return m;
}
static void prog_give(Prog *p, int taken) {   /* (taken 0: only looked at - given back when no one holds it) */
    AcquireSRWLockExclusive(&p->lock);
    if (taken && p->use > 0) p->use--;
    if (!p->use && p->module && !p->keep && !mods_kept()) {
        vkDestroyShaderModule(device, p->module, NULL);
        p->module = VK_NULL_HANDLE;
        InterlockedIncrement(&mod_given);
    }
    ReleaseSRWLockExclusive(&p->lock);
}
/* Does the driver keep every pipeline it makes in a cache of its own on the disk, whether or not ours is named? AMD's on Windows
 * does (measured: 300 made again without ours, in a new process, 0.1-0.2 ms each instead of 130). On any other card
 * those given back go into our cache as well, and it is read back after each fight, so they are found there. */
static int driver_keeps(void) {
#ifdef _WIN32
    static int ours = -1;   /* (SSBU_VK_TEST_OUR_CACHE=1, tests: as on another maker's card) */
    if (ours < 0) { const char *e = getenv("SSBU_VK_TEST_OUR_CACHE"); ours = e && *e == '1'; }
    return limits_vendor == 0x1002 && !ours;
#else
    return 0;
#endif
}
/* SSBU_VK_REST_OUTSIDE: which process makes the pipelines of no match of this game's. NVIDIA's compiler has crashed inside a
 * process that made many at once (nvgpucomp64 on RTX 50 cards, #430; nvoglv64 on an RTX 3060, 23/12), and a crash in the game
 * takes the game with it. So with NVIDIA's driver on Windows the game makes the menus', any fight's and its matches' own
 * (chosen on a select screen, or being set up), and all the others are left to the launcher's windowless pass (vk_warm_only_run).
 * That pass is made to live through a crash, on every card: it has a marker of its own, writes down what it was making
 * (pass_over_note) and is started again without it (tools/shader_aot.py pipeline_warm); the game makes those for its match.
 * =0: both as before; =1: the game leaves them to the pass on any card. */
static int vk_warm_only(void);   /* (SSBU_VK_WARM_ONLY: below, with the shader loading) */
static int warm_background(void);
static int rest_mode(void) {   /* (-1: by the card) */
    static int v = -2;
    if (v == -2) { const char *e = getenv("SSBU_VK_REST_OUTSIDE"); v = e && *e ? *e != '0' : -1; }
    return v;
}
/* Every listed pipeline and program is made ahead (tools/shader_aot.py, the windowless pass) and loaded at every start before the
 * menus, and all of them stay in memory: nothing is made, loaded or given back while a match is played (the owner's rule,
 * 24/12: made but not loaded, the first match still left out draws in 93 frames). What the list lacks is made at its first
 * draw as ever, named in the log, and listed from then on. SSBU_VK_LOAD_ALL=0: as before - the menus' and any fight's, then
 * each match's own, 6,000 at most in memory. */
static int load_safe;   /* (only the menus' are loaded: load_safe_path) */
static int load_all(void) {
    static int v = -1;
    if (v < 0) {
        const char *e = getenv("SSBU_VK_LOAD_ALL"), *first = getenv("SSBU_VK_WARM_FIRST");
        v = !(e && *e == '0') && !(vk_warm_only() && first && *first && *first != '0');
    }
    return v;
}
static int rest_outside(void) {
    if (load_all() || !rest_mode() || vk_warm_only() || !warm_background()) return 0;
    if (rest_mode() == 1) return 1;
#ifdef _WIN32
    return limits_vendor == 0x10de;
#else
    return 0;
#endif
}
static int pass_apart(void) { return vk_warm_only() && rest_mode() != 0; }   /* (this process is the pass) */
static volatile size_t pipeline_cache_kept;   /* (the file's size, loaded or last saved: vk_closing) */
static volatile size_t pc_covered;   /* (how big the driver says the cache is that the file has all of: at the load, the last save, the way back) */
static volatile LONG made_due, pc_saves;   /* (warm_note_made waits for a file that holds them; saves put in place) */
static void warm_note_made(void);
static size_t pc_size_of(VkPipelineCache pc) {
    size_t size = 0;
    return pc && vkGetPipelineCacheData(device, pc, &size, NULL) == VK_SUCCESS ? size : 0;
}
static __thread u64 pipe_make_ns;     /* (what the driver took for this thread's last one) */
static volatile LONG compiled_anew;    /* (pipelines that took the driver COMPILED_NS or more: not from a cache) */
#define COMPILED_NS 5000000
int game_fight_on(void);   /* (hle_fight_test.c) */
static int game_fight_on_vk(void) { return fight_now(); }

typedef struct TranslationHeader {
    u32 magic, version, info_size, bytes, checksum;
    ShaderInfo info;
} TranslationHeader;

static void translation_path(char *path, size_t size, const VShader *s) {
    snprintf(path, size, "%s/translation1_g%u.%08x_%d_%016llx_%08x.bin", cache_dir(), spv_version(),
             spirv_glslang_version(), s->stage, (unsigned long long)s->hash, s->vs_outputs);
}

static int translation_info_ok(const ShaderInfo *info, int stage) {
    if (info->stage != stage || info->ntables || info->ntex > 32 || info->sb_count > 16 ||
        info->cbuf_mask >> 18 || !memchr(info->unsupported, 0, sizeof info->unsupported)) return 0;
    for (u32 i = 0; i < info->ntex; i++)
        if (info->tex[i].type > TEX_ARRAY_CUBE || info->tex[i].shadow > 1) return 0;
    return 1;
}

static char *translation_load(VShader *s) {
    char path[1200];
    translation_path(path, sizeof path, s);
    FILE *f = fopen(path, "rb");
    if (!f) return NULL;
    TranslationHeader head;
    char *hlsl = NULL;
    if (fread(&head, 1, sizeof head, f) == sizeof head && head.magic == 0x54564b4f && head.version == 1 &&
        head.info_size == sizeof(ShaderInfo) && head.bytes > 1 && head.bytes <= 16 * 1024 * 1024 &&
        translation_info_ok(&head.info, s->stage)) {
        hlsl = malloc(head.bytes);
        if (hlsl && (fread(hlsl, 1, head.bytes, f) != head.bytes || fgetc(f) != EOF ||
                     hlsl[head.bytes - 1] || memchr(hlsl, 0, head.bytes - 1) ||
                     (desc_hash(&head.info, sizeof head.info) ^ desc_hash(hlsl, head.bytes)) != head.checksum)) {
            free(hlsl);
            hlsl = NULL;
        }
        if (hlsl) s->info = head.info;
    }
    fclose(f);
    return hlsl;
}

typedef struct TranslationSaveJob {
    Job job;
    char path[1200];
    size_t size;
    u8 data[];
} TranslationSaveJob;

static void translation_save_job(Job *job) {
    TranslationSaveJob *save = (TranslationSaveJob *)job;
    write_file(save->path, save->data, save->size);
    free(save);
}

static void translation_save(const VShader *s, const char *hlsl) {
    /* Jump-table translations depend on live constant buffers; never reuse those by program alone. */
    if (!hlsl || !translation_info_ok(&s->info, s->stage)) return;
    size_t bytes = strlen(hlsl) + 1;
    if (bytes <= 1 || bytes > 16 * 1024 * 1024) return;
    TranslationHeader head = {0};
    head.magic = 0x54564b4f; head.version = 1; head.info_size = sizeof(ShaderInfo); head.bytes = (u32)bytes;
    head.info = s->info;
    head.checksum = desc_hash(&head.info, sizeof head.info) ^ desc_hash(hlsl, bytes);
    TranslationSaveJob *save = malloc(sizeof *save + sizeof head + bytes);
    if (!save) return;
    save->job.run = translation_save_job;
    save->size = sizeof head + bytes;
    memcpy(save->data, &head, sizeof head);
    memcpy(save->data + sizeof head, hlsl, bytes);
    translation_path(save->path, sizeof save->path, s);
    job_add(&save->job);
}


/* The program's SPIR-V by glslang: the disk cache's (shader_cache_file_spv), else made from the HLSL and kept there. */
static int spirv_glslang(VShader *s, const char *hlsl, SpirvCode *spv) {
    char path[1200];
    shader_cache_file_spv_v(path, sizeof path, cache_dir(), spv_version(), s->stage, s->hash, s->vs_outputs, s->table_hash, spirv_glslang_version());
    size_t size;
    void *code = read_file(path, &size);
    if (code && size >= 20 && size % 4 == 0 && *(const u32 *)code == 0x07230203) {
        spv->code = code;
        spv->size = size;
        return 1;
    }
    free(code);
    char err[600];
    if (!spirv_from_hlsl(hlsl, s->stage, spv, err, sizeof err)) {
        fprintf(stderr, "[vulkan] %s: glslang failed: %.500s\n", s->name, err);
        return 0;
    }
    write_file(path, spv->code, spv->size);
    return 1;
}

/* The program's SPIR-V by vkd3d-shader: its DXBC (the disk cache's, else fxc's, then kept there as gpu_d3d11.c
 * keeps it) translated. */
static int spirv_vkd3d(VShader *s, const char *hlsl, SpirvCode *spv);

/* The program as SPIR-V (spirv_glslang or spirv_vkd3d), as a shader module (and a compute program's pipeline). */
static int compute_guilty(u64 hash);   /* (below, with the suspects) */
static void shader_make(VShader *s, const char *hlsl) {
    SpirvCode spv;
    if (!(glslang_for(s->stage) ? spirv_glslang(s, hlsl, &spv) : spirv_vkd3d(s, hlsl, &spv))) {
        InterlockedExchange(&s->state, 2);
        return;
    }
    VkShaderModuleCreateInfo ci = {VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO, NULL, 0, spv.size, spv.code};
    VkShaderModule module;
    int made = vkCreateShaderModule(device, &ci, NULL, &module) == VK_SUCCESS;
    spirv_free(&spv);
    if (made) { s->prog->module = module; s->prog->keep = 1; }   /* (its file may still be on its way to the disk) */
    if (made && s->stage == SHADER_COMPUTE) {
        VkComputePipelineCreateInfo cpi = {VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO, NULL, 0,
                                           {VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, NULL, 0, VK_SHADER_STAGE_COMPUTE_BIT, module, "main", NULL},
                                           cs_layout, VK_NULL_HANDLE, -1};
        if ((nskip_pipes && pipe_skip_listed(0, s->hash, 0)) || compute_guilty(s->hash)) made = 0;   /* (SSBU_VK_SKIP_PIPE; passed over) */
        else {
            VkPipelineCache cache = pc_make_begin(MAKE_DRAWN);
            making_begin(MAKING_COMPUTE, 0, s->hash, 0);   /* (for a crash report) */
            made = vkCreateComputePipelines(device, cache, 1, &cpi, NULL, &s->compute) == VK_SUCCESS;
            making_end();
            pc_make_end(made);
            if (!made) fprintf(stderr, "[vulkan] %s: cannot make its pipeline\n", s->name);
        }
    }
    InterlockedExchange(&s->state, made ? 1 : 2);   /* (the module written before: a full barrier) */
}

static int spirv_vkd3d(VShader *s, const char *hlsl, SpirvCode *spv) {
    char path[1200];
    shader_cache_file(path, sizeof path, cache_dir(), s->stage, s->hash, s->vs_outputs, s->table_hash);
    size_t size = 0;
    void *dxbc = read_file(path, &size);
    ID3DBlob *blob = NULL;
    if (!dxbc) {
        ID3DBlob *errors = NULL;
        HRESULT hr = shader_cache_compile(hlsl, s->name, s->stage, &blob, &errors);
        if (FAILED(hr) || !blob) {
            fprintf(stderr, "[vulkan] %s: fxc failed: %.300s\n", s->name, errors ? (const char *)ID3D10Blob_GetBufferPointer(errors) : "?");
            if (errors) ID3D10Blob_Release(errors);
            if (blob) ID3D10Blob_Release(blob);
            return 0;
        }
        if (errors) ID3D10Blob_Release(errors);
        dxbc = ID3D10Blob_GetBufferPointer(blob);
        size = ID3D10Blob_GetBufferSize(blob);
        write_file(path, dxbc, size);
    }
    char err[600];
    int ok = spirv_from_dxbc(dxbc, size, s->stage, spv, err, sizeof err);
    if (blob) ID3D10Blob_Release(blob);
    else free(dxbc);
    if (!ok) fprintf(stderr, "[vulkan] %s: no SPIR-V: %.400s\n", s->name, err);
    return ok;
}

/* ---- the stored descriptions (gpu_shader_info.h) ----------------------------------------------------------------------
 * A program first met in play was translated by a worker before anything was drawn with it, even with its shader module and
 * its pipelines ready: its draws were left out for a frame or more (some 300 programs, 280 frames in a match's first
 * minute, at each start of the game). For the programs of the warm list the preparation stores what the translation
 * says of them; the draw takes it from there and is made at once. No record, one that does not fit, or a program with
 * jump tables: translated by a worker, as before - which adds the record, for the next start.
 * SSBU_VK_INFOS=0: not used. SSBU_VK_INFO_CHECK=1: not used but compared with each translation. */
static void warm_load(WarmShader *w);
static u8 *infos;
static u32 infos_n;
static volatile LONG infos_taken;
static volatile LONG infos_same, infos_differ;
static int infos_check;
static char infos_path[1200];
static void info_here(const InfoRecord *r, const u8 *data, void *user) {
    (void)user;
    WarmShader *w = warm_find(&(WarmKey){r->hash, 0, r->vs_outputs, r->stage});
    if (w && !w->info) { w->info = (u32)(data - sizeof *r - infos) + 1; infos_n++; }
}
static void infos_open(void) {   /* (warm_start: the list is read, its threads not started) */
    const char *e = getenv("SSBU_VK_INFOS"), *k = getenv("SSBU_VK_INFO_CHECK");
    if ((e && *e == '0') || !glslang_for(SHADER_VERTEX)) return;
    u64 t0 = rt_clock_ns();
    size_t size = 0;
    infos_check = k && *k == '1';
    info_path(infos_path, sizeof infos_path, cache_dir(), spv_version(), spirv_glslang_version());
    infos = read_file(infos_path, &size);
    if (infos && size < 64u << 20) info_each(infos, size, spv_version(), spirv_glslang_version(), info_here, NULL);
    fprintf(stderr, "[vulkan] stored descriptions: %u programs, %.1f MB, read in %.1f ms%s\n", infos_n, size / 1048576.0, (rt_clock_ns() - t0) / 1e6,
            infos_check ? " (only compared)" : "");
}
/* 1: the program is ready. The drawing thread takes one whose file the warm start has read; a worker (shader_job) reads the
 * file itself, instead of translating. */
static int info_take(VShader *s, int worker) {
    if (!infos_n) return 0;
    WarmShader *w = warm_find(&(WarmKey){s->hash, 0, s->vs_outputs, (u32)s->stage});
    if (!w || !w->info) return 0;
    InfoRecord r;
    memcpy(&r, infos + w->info - 1, sizeof r);
    const u8 *data = infos + w->info - 1 + sizeof r;
    if (infos_check) {
        if (!s->told) s->told = calloc(1, sizeof *s->told);
        if (s->told) info_unpack(data, r.bytes, s->told);
        return 0;
    }
    if (worker && InterlockedCompareExchange(&w->state, WARM_LOADING, WARM_LISTED) == WARM_LISTED) { warm_load(w); prog_give(&w->prog, 0); }
    if (w->state != WARM_READY) return 0;
    if (!info_unpack(data, r.bytes, &s->info) || !info_fits(&s->info, s->stage)) { memset(&s->info, 0, sizeof s->info); return 0; }
    s->prog = &w->prog;
    s->compute = w->compute;
    InterlockedExchange(&s->translated, 1);
    InterlockedIncrement(&infos_taken);
    InterlockedIncrement64((volatile LONG64 *)&vk_stat_warm_taken);
    InterlockedIncrement64((volatile LONG64 *)&vk_stat_shaders);
    InterlockedExchange(&s->state, 1);
    return 1;
}
/* (a worker, the translation done) compared, or added for the next start */
static void info_note(VShader *s) {
    if (s->told) {
        int same = !memcmp(s->told, &s->info, sizeof s->info);
        LONG n = InterlockedIncrement(same ? &infos_same : &infos_differ);
        if (!same || n % 100 == 0) fprintf(stderr, "[vulkan] stored descriptions: %s %s; %ld the same, %ld different so far\n", s->name,
                                           same ? "the same" : "DIFFERENT", (long)infos_same, (long)infos_differ);
        free(s->told);
        s->told = NULL;
        return;
    }
    if (!infos_path[0] || s->info.ntables || s->table_hash) return;
    WarmShader *w = warm_find(&(WarmKey){s->hash, 0, s->vs_outputs, (u32)s->stage});
    if (w && !w->info) info_add(infos_path, spv_version(), spirv_glslang_version(), s->hash, s->vs_outputs, &s->info);
}

static void shader_job(Job *j) {
    VShader *s = (VShader *)j;
    TranslationInput *in = s->input;
    if (s->glslang && info_take(s, 1)) { translation_input_free(in); s->input = NULL; return; }
    char *hlsl = s->glslang ? translation_load(s) : NULL;
    int hit = hlsl != NULL;
    if (!hlsl && s->glslang) hlsl = in->alpha
        ? shader_translate_alpha_tested(SHADER_HLSL_GLSLANG, in->program, in->size, s->vs_outputs, &s->info, translation_input_read, in)
        : shader_translate(SHADER_HLSL_GLSLANG, in->program, in->size, s->stage, s->vs_outputs, in->local, in->shared, &s->info, translation_input_read, in);
    else if (!hlsl) hlsl = s->stage == SHADER_COMPUTE
        ? shader_hlsl_cs(in->program, in->size, in->local, in->shared, &s->info, translation_input_read, in)
        : in->alpha ? shader_hlsl_alpha_tested(in->program, in->size, s->vs_outputs, &s->info, translation_input_read, in)
                    : shader_hlsl_ex(in->program, in->size, s->stage, s->vs_outputs, &s->info, translation_input_read, in);
    u32 table_bytes = s->info.ntables ? in->cb_size[s->info.table[0].bank] : 0;
    int no_table_address = !table_bytes;
    for (u32 t = 0; t < s->info.ntables; t++)
        for (u32 e = 0; e < s->info.table[t].count; e++)
            s->table_hash = (s->table_hash ^ translation_input_read(in, s->info.table[t].bank, s->info.table[t].offset + 4 * e)) * 1099511628211ull;
    if (s->info.ntables && !s->table_hash) {
        s->table_hash = 1;   /* (as table_hash) */
        static volatile LONG found;
        fprintf(stderr, "[vulkan] jump table of zeros: program %016llx, buffer %s, %u bytes; %ld so far (picture %llu)\n", (unsigned long long)s->hash,
                no_table_address ? "without an address" : "with an address", table_bytes, (long)InterlockedIncrement(&found), (unsigned long long)gfx_stat_presented);
    }
    translation_input_free(in);
    s->input = NULL;
    InterlockedExchange(&s->translated, 1);
    if (s->info.unsupported[0]) fprintf(stderr, "[gfx] %s: %s\n", s->name, s->info.unsupported);
    if (!hlsl) {
        InterlockedExchange(&s->state, 2);
        InterlockedIncrement64((volatile LONG64 *)&vk_stat_shader_failures);
        return;
    }
    if (s->glslang && !hit) translation_save(s, hlsl);
    if (s->glslang) info_note(s);
    const char *dump = getenv("SSBU_DUMP_HLSL");
    if (dump) {
        char path[1024];
        snprintf(path, sizeof path, "%s/%s%s.hlsl", dump, s->name, s->glslang ? "_glslang" : "");
        FILE *f = fopen(path, "w");
        if (f) { fputs(hlsl, f); fclose(f); }
    }
    WarmShader *w = s->glslang ? warm_find(&(WarmKey){s->hash, s->table_hash, s->vs_outputs, (u32)s->stage}) : NULL;
    if (w && InterlockedCompareExchange(&w->state, WARM_GAME, WARM_LISTED) == WARM_LISTED) { s->publish = w; s->prog = &w->prog; }
    else if (w) {
        /* (a warm thread may hold WARM_LOADING for minutes while the prepare tool runs: never spin a maker on it,
         * make the module here instead) */
        if (w->state == WARM_READY) {
            s->prog = &w->prog;
            s->compute = w->compute;
            InterlockedIncrement64((volatile LONG64 *)&vk_stat_warm_taken);
            InterlockedExchange(&s->state, 1);
        }
    }
    if (!s->state) shader_make(s, hlsl);
    free(hlsl);
    InterlockedIncrement64((volatile LONG64 *)(s->state == 1 ? &vk_stat_shaders : &vk_stat_shader_failures));
    if (s->publish) {
        s->publish->compute = s->compute;
        InterlockedExchange(&s->publish->state, s->state == 1 ? WARM_READY : WARM_NONE);
    }
    if (s->state == 1 && s->stage == SHADER_COMPUTE && s->glslang)
        warm_list_compute(&(WarmKey){s->hash, s->table_hash, s->vs_outputs, SHADER_COMPUTE});
}

static int make_log_left(void);
static u64 vk_stat_play_shaders, vk_stat_play_shaders_listed;
static double vk_play_shader_ms;
static void make_note_shader(const VShader *s, int listed, double ms, double translate_ms, double setup_ms, double wait_ms, int warm_state) {   /* (a new program during play: make_note_pipe) */
    vk_stat_play_shaders++;
    vk_stat_play_shaders_listed += listed != 0;
    vk_play_shader_ms += ms;
    if ((listed && ms < 2.0) || !make_log_left()) return;
    fprintf(stderr, "[vulkan] made in play: program %s %016llx took %.1f ms (%s; %s) at %.2f s\n", s->name, (unsigned long long)s->hash, ms,
            !s->glslang ? "not listable" : listed ? "LISTED" : "not listed", s->state == 1 ? "ready" : s->state == 2 ? "failed" : "not ready", rt_now_ns() / 1e9);
    fprintf(stderr, "[vulkan] program cost: translate %.3f ms, setup %.3f ms, wait %.3f ms; warm state %d; frame %llu; clock %.3f ms\n",
            translate_ms, setup_ms, wait_ms, warm_state, (unsigned long long)gfx_stat_presented, rt_clock_ns() / 1e6);
}

/* The shader for the program at guest address g (as gpu_d3d11.c's find_shader_ex), made by a maker if it
 * is new. alpha_tested: the pixel shader's variant with the alpha test. A compute program has no header:
 * it is translated as if it had one (never read); local and shared: its workgroup and shared memory. */
static VShader *find_shader_new(u64 g, int stage, u32 vs_outputs, const CbBinding *stage_cb, int alpha_tested, const u32 *local, u32 shared) {
    const u8 *p = stage == SHADER_COMPUTE ? P(u8, g) - 0x50 : P(u8, g);
    u32 skip = stage == SHADER_COMPUTE ? 0x50 : 0;
    u64 key = (u64)stage | (u64)vs_outputs << 4 | (stage == SHADER_COMPUTE ? ((u64)local[0] ^ (u64)local[1] << 11 ^ (u64)local[2] << 22 ^ (u64)shared << 33) << 36 : 0)
            | (u64)(alpha_tested != 0) << 63;
    VSlot *slot = &vslots[((g >> 4) * 0x9E3779B97F4A7C15ull ^ key) >> 50 & (VSLOTS - 1)];
    u64 gen = 0;
    int have_gen = 0, same_batch = 0;
    if (slot->s && slot->g == g && slot->key == key && slot->batch == gpu_stat_batches && memo_on()) {
        if (unwritten_since(slot->wseq, g - skip, slot->size)) same_batch = 1;
        else { gen = writes_over(g - skip, slot->size); have_gen = 1; same_batch = slot->gen == gen; }
    }
    if (same_batch && memo_on() == 2) { vk_stat_memo_checked++; if (slot->print != fingerprint(p + skip, slot->size - skip)) vk_stat_memo_wrong[1]++; }
    if (slot->s && slot->g == g && slot->key == key && (same_batch || slot->print == fingerprint(p + skip, slot->size - skip))) {
        VShader *s = slot->s;
        slot->batch = gpu_stat_batches;
        slot->wseq = write_seq;
        if (!same_batch || have_gen) slot->gen = have_gen ? gen : writes_over(g - skip, slot->size);
        if (!s->translated || !s->info.ntables) return s;
        u64 place = tables_place(&s->info, stage_cb);
        if (place && slot->tables_at == place) return s;
        CbufSource src = {stage_cb};
        if (s->table_hash == table_hash(&s->info, &src)) { slot->tables_at = place; return s; }
    }
    u32 size = shader_size(p, 0x40000);
    u64 h = shader_program_hash(p + skip, size - skip);
    if (stage == SHADER_COMPUTE) h = (h ^ ((u64)local[0] | (u64)local[1] << 16 | (u64)local[2] << 32 | (u64)shared << 40)) * 1099511628211ull;
    u64 program_hash = h;
    h = shader_cache_hash(h, p, size, stage);
    if (alpha_tested) h = (h ^ 0x616C706861743032ull) * 1099511628211ull;
    CbufSource src = {stage_cb};
    for (u32 i = 0; i < nvshaders; i++) {
        VShader *s = vshaders[i];
        if (s->hash != h || s->stage != stage || (stage == SHADER_PIXEL && s->vs_outputs != vs_outputs)) continue;
        if (s->translated && s->info.ntables && s->table_hash != table_hash(&s->info, &src)) continue;
        *slot = (VSlot){g, key, fingerprint(p + skip, size - skip), size, s, 0};
        return s;
    }
    if (nvshaders == vshaders_cap) {
        VShader **n = realloc(vshaders, sizeof *n * (vshaders_cap * 2 + 64));
        if (!n) return NULL;
        vshaders = n;
        vshaders_cap = vshaders_cap * 2 + 64;
    }
    VShader *s = calloc(1, sizeof *s);
    if (!s) return NULL;
    vshaders[nvshaders++] = s;
    s->hash = h; s->stage = stage; s->vs_outputs = vs_outputs;
    s->prog = &s->own;
    *slot = (VSlot){g, key, fingerprint(p + skip, size - skip), size, s, 0};
    snprintf(s->name, sizeof s->name, "%s_%016llx%s", stage == SHADER_VERTEX ? "vs" : stage == SHADER_PIXEL ? "ps" : "cs", program_hash,
             alpha_tested ? "_alphatest" : "");
    u64 t_new = rt_clock_ns();
    int glslang = glslang_for(stage);   /* (its own dialect of the HLSL: gpu_shader.h) */
    s->glslang = glslang;
    if (glslang && info_take(s, 0)) return s;
    cache_dir();
    TranslationInput *in = calloc(1, sizeof *in);
    if (in) {
        in->size = size; in->alpha = alpha_tested; in->shared = shared;
        if (local) memcpy(in->local, local, sizeof in->local);
        in->program = malloc(size);
        if (!in->program) { translation_input_free(in); in = NULL; }
    }
    if (in) {
        /* Compute has no header: never read before its allocation. */
        memset(in->program, 0, skip);
        memcpy(in->program + skip, p + skip, size - skip);
        for (u32 i = 0; i < 18; i++) {
            if (!stage_cb[i].address || !stage_cb[i].size) continue;
            u32 cb_bytes = stage_cb[i].size > 0x10000 ? 0x10000 : stage_cb[i].size;   /* (a bank is 64 KB at most, as the draws upload) */
            in->cb[i] = malloc(cb_bytes);
            if (!in->cb[i]) { translation_input_free(in); in = NULL; break; }
            in->cb_size[i] = cb_bytes;
            read_gpu(stage_cb[i].address, cb_bytes, in->cb[i]);
        }
    }
    if (!in) { InterlockedExchange(&s->state, 2); vk_stat_shader_failures++; return s; }
    s->input = in;
    s->job.run = shader_job;
    job_add(&s->job);
    u64 t_translated = t_new, t_wait_start = rt_clock_ns();
    int warm_state = -1;
    if (wait_makes()) wait_for(&s->state);
    else if (stage == SHADER_COMPUTE) {
        /* (as before: a compute program is waited for up to 250 ms - a skipped launch leaves its outputs, skinned
         * vertices and learned stores, unwritten for a frame; draws are not waited for) */
        for (u64 until = rt_clock_ns() + 250000000ull; !s->state && pc_hold != 2 && rt_clock_ns() < until;) SwitchToThread();   /* (nor a save) */
    }
    if (vk_gated) {
        u64 t_done = rt_clock_ns();
        make_note_shader(s, 0, (t_done - t_new) / 1e6, (t_translated - t_new) / 1e6,
                         (t_wait_start - t_translated) / 1e6, (t_done - t_wait_start) / 1e6, warm_state);
    }
    return s;
}
static VShader *find_shader_ex(u64 g, int stage, u32 vs_outputs, const CbBinding *stage_cb, int alpha_tested, const u32 *local, u32 shared) {
    VShader *s = find_shader_new(g, stage, vs_outputs, stage_cb, alpha_tested, local, shared);
    return s;
}
static VShader *find_shader(u64 g, int stage, u32 vs_outputs, const CbBinding *stage_cb, int alpha_tested) {
    return find_shader_ex(g, stage, vs_outputs, stage_cb, alpha_tested, NULL, 0);
}

/* ---- textures ----------------------------------------------------------------------------------------- */
/* Texture formats (gpu_texture.c names them as DXGI formats), and how a view reads them. */
static VkFormat texture_format(DXGI_FORMAT f, VkComponentMapping *map) {
    *map = (VkComponentMapping){VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_IDENTITY};
    switch (f) {
    case DXGI_FORMAT_R8G8B8A8_UNORM: return VK_FORMAT_R8G8B8A8_UNORM;
    case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB: return VK_FORMAT_R8G8B8A8_SRGB;
    case DXGI_FORMAT_R8G8B8A8_SNORM: return VK_FORMAT_R8G8B8A8_SNORM;
    case DXGI_FORMAT_R8G8B8A8_SINT: return VK_FORMAT_R8G8B8A8_SINT;
    case DXGI_FORMAT_R8G8B8A8_UINT: return VK_FORMAT_R8G8B8A8_UINT;
    case DXGI_FORMAT_B5G6R5_UNORM: return VK_FORMAT_R5G6B5_UNORM_PACK16;        /* (the same bits: blue lowest) */
    case DXGI_FORMAT_B5G5R5A1_UNORM: return VK_FORMAT_A1R5G5B5_UNORM_PACK16;
    case DXGI_FORMAT_B4G4R4A4_UNORM:   /* blue in bits 0-3 .. alpha 12-15: read through R4G4B4A4 (red 12-15 .. alpha 0-3) */
        *map = (VkComponentMapping){VK_COMPONENT_SWIZZLE_G, VK_COMPONENT_SWIZZLE_B, VK_COMPONENT_SWIZZLE_A, VK_COMPONENT_SWIZZLE_R};
        return VK_FORMAT_R4G4B4A4_UNORM_PACK16;
    case DXGI_FORMAT_R10G10B10A2_UNORM: return VK_FORMAT_A2B10G10R10_UNORM_PACK32;
    case DXGI_FORMAT_R11G11B10_FLOAT: return VK_FORMAT_B10G11R11_UFLOAT_PACK32;
    case DXGI_FORMAT_R9G9B9E5_SHAREDEXP: return VK_FORMAT_E5B9G9R9_UFLOAT_PACK32;
    case DXGI_FORMAT_R16G16B16A16_FLOAT: return VK_FORMAT_R16G16B16A16_SFLOAT;
    case DXGI_FORMAT_R16G16B16A16_UNORM: return VK_FORMAT_R16G16B16A16_UNORM;
    case DXGI_FORMAT_R16G16B16A16_SNORM: return VK_FORMAT_R16G16B16A16_SNORM;
    case DXGI_FORMAT_R16G16_FLOAT: return VK_FORMAT_R16G16_SFLOAT;
    case DXGI_FORMAT_R16G16_UNORM: return VK_FORMAT_R16G16_UNORM;
    case DXGI_FORMAT_R16G16_SNORM: return VK_FORMAT_R16G16_SNORM;
    case DXGI_FORMAT_R16_FLOAT: return VK_FORMAT_R16_SFLOAT;
    case DXGI_FORMAT_R16_UNORM: return VK_FORMAT_R16_UNORM;
    case DXGI_FORMAT_R16_SNORM: return VK_FORMAT_R16_SNORM;
    case DXGI_FORMAT_R16_SINT: return VK_FORMAT_R16_SINT;
    case DXGI_FORMAT_R16_UINT: return VK_FORMAT_R16_UINT;
    case DXGI_FORMAT_R32G32B32A32_FLOAT: return VK_FORMAT_R32G32B32A32_SFLOAT;
    case DXGI_FORMAT_R32G32B32A32_SINT: return VK_FORMAT_R32G32B32A32_SINT;
    case DXGI_FORMAT_R32G32B32A32_UINT: return VK_FORMAT_R32G32B32A32_UINT;
    case DXGI_FORMAT_R32G32_FLOAT: return VK_FORMAT_R32G32_SFLOAT;
    case DXGI_FORMAT_R32G32_SINT: return VK_FORMAT_R32G32_SINT;
    case DXGI_FORMAT_R32G32_UINT: return VK_FORMAT_R32G32_UINT;
    case DXGI_FORMAT_R32_FLOAT: return VK_FORMAT_R32_SFLOAT;
    case DXGI_FORMAT_R32_SINT: return VK_FORMAT_R32_SINT;
    case DXGI_FORMAT_R32_UINT: return VK_FORMAT_R32_UINT;
    case DXGI_FORMAT_R8G8_UNORM: return VK_FORMAT_R8G8_UNORM;
    case DXGI_FORMAT_R8G8_SNORM: return VK_FORMAT_R8G8_SNORM;
    case DXGI_FORMAT_R8_UNORM: return VK_FORMAT_R8_UNORM;
    case DXGI_FORMAT_R8_SNORM: return VK_FORMAT_R8_SNORM;
    case DXGI_FORMAT_R8_SINT: return VK_FORMAT_R8_SINT;
    case DXGI_FORMAT_R8_UINT: return VK_FORMAT_R8_UINT;
    case DXGI_FORMAT_BC1_UNORM: return VK_FORMAT_BC1_RGBA_UNORM_BLOCK;
    case DXGI_FORMAT_BC1_UNORM_SRGB: return VK_FORMAT_BC1_RGBA_SRGB_BLOCK;
    case DXGI_FORMAT_BC2_UNORM: return VK_FORMAT_BC2_UNORM_BLOCK;
    case DXGI_FORMAT_BC2_UNORM_SRGB: return VK_FORMAT_BC2_SRGB_BLOCK;
    case DXGI_FORMAT_BC3_UNORM: return VK_FORMAT_BC3_UNORM_BLOCK;
    case DXGI_FORMAT_BC3_UNORM_SRGB: return VK_FORMAT_BC3_SRGB_BLOCK;
    case DXGI_FORMAT_BC4_UNORM: return VK_FORMAT_BC4_UNORM_BLOCK;
    case DXGI_FORMAT_BC4_SNORM: return VK_FORMAT_BC4_SNORM_BLOCK;
    case DXGI_FORMAT_BC5_UNORM: return VK_FORMAT_BC5_UNORM_BLOCK;
    case DXGI_FORMAT_BC5_SNORM: return VK_FORMAT_BC5_SNORM_BLOCK;
    case DXGI_FORMAT_BC6H_UF16: return VK_FORMAT_BC6H_UFLOAT_BLOCK;
    case DXGI_FORMAT_BC6H_SF16: return VK_FORMAT_BC6H_SFLOAT_BLOCK;
    case DXGI_FORMAT_BC7_UNORM: return VK_FORMAT_BC7_UNORM_BLOCK;
    case DXGI_FORMAT_BC7_UNORM_SRGB: return VK_FORMAT_BC7_SRGB_BLOCK;
    default: return VK_FORMAT_UNDEFINED;   /* (R24G8: depth in guest memory; not yet) */
    }
}

static VkImageView make_view(VkImage image, VkImageViewType type, VkFormat format, VkImageAspectFlags aspect, u32 levels, u32 layers,
                             const VkComponentMapping *map) {
    VkImageViewCreateInfo ci = {VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO, NULL, 0, image, type, format,
                                {VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_IDENTITY},
                                {aspect, 0, levels, 0, layers}};
    if (map) ci.components = *map;
    VkImageView v;
    return vkCreateImageView(device, &ci, NULL, &v) == VK_SUCCESS ? v : VK_NULL_HANDLE;
}

typedef struct Texture {
    u64 guest, size, sample_hash, seen, used, asked;
    u32 tic[8];
    int watched, stale, is3d, cube, is1d;
    u32 levels, layers;
    VkImageAspectFlags aspect;   /* (colour; depth for a depth texture read from guest memory) */
    VkImage image;
    Alloc alloc;
    VkFormat format;
    VkComponentMapping map;
    VkImageView views[8];   /* by TEX_* the shaders declare (made when first asked for) */
} Texture;
#define MAX_TEXTURES 4096
static Texture textures[MAX_TEXTURES];
static u32 ntextures;
#define TEXTURE_INDEX 16384
static u16 texture_index[TEXTURE_INDEX];
static u32 texture_index_adds;
static int depth_sampling = -1;

int tex_decode_rgba8(int nvn_format, const void *src, int w, int h, uint8_t *dst);   /* (ssbu-recomp/runtime/tex_decode.c) */
static u64 vk_stat_cpu_decoded, vk_stat_textures_1d, vk_stat_depth_textures;
/* BC7 often cannot store alpha 0: a clear texel is then (1,1,1,1), which the alpha test keeps (gpu_d3d11.c) */
static int punch_clear_texels(u8 *rgba, u32 n) {
    int punched = 0;
    for (u32 i = 0; i < n; i++) {
        u8 *p = rgba + (size_t)i * 4;
        if (p[3] && p[0] <= 1 && p[1] <= 1 && p[2] <= 1 && p[3] <= 1) { p[3] = 0; punched++; }
    }
    return punched;
}
int tex_decode_block_rgba8(int nvn_format, const uint8_t *blk, uint8_t *out, int pitch);   /* (tex_decode.c) */
/* (SSBU_TEX_SCAN, on unless 0) Would punch_clear_texels change a texel of these
 * blocks? It needs alpha 1 beside a black: BC1 (alpha 0 or 255) and BC2 (steps of 17) never hold one (not asked), a BC3 or BC7
 * block only when its alpha's endpoints reach down to 1 - a few bits to look at, and only such a block is decoded.
 * Decoding a whole 1024x1024 texture to find out held the renderer 26-36 ms in a fight (i5-7400). */
static int tex_scan(void) {
    static int on = -1;
    if (on < 0) {
        const char *e = getenv("SSBU_TEX_SCAN");
        on = !(e && *e == '0');
    }
    return on;
}
static u32 block_bits(const u8 *b, u32 at, u32 n) {   /* (n <= 8) */
    u32 v = b[at >> 3];
    if ((at >> 3) < 15) v |= (u32)b[(at >> 3) + 1] << 8;
    return (v >> (at & 7)) & ((1u << n) - 1);
}
static int blocks_need_punch(int nvn, const u8 *blk, u64 nblocks) {
    for (; nblocks--; blk += 16) {
        if (nvn == 0x48) {
            u32 lo = blk[0] < blk[1] ? blk[0] : blk[1], hi = blk[0] < blk[1] ? blk[1] : blk[0];
            if (lo > 1 || !hi) continue;
        } else {   /* BC7: modes 0-3 have no alpha (255), 4-7 have endpoints of 6, 8, 7+1 and 5+1 bits */
            u32 m = 0;
            while (m < 8 && !(blk[0] >> m & 1)) m++;
            if (m < 4 || m == 8) continue;
            u32 at = m == 4 ? 38 : m == 5 ? 50 : m == 6 ? 49 : 74, n = m == 4 ? 6 : m == 5 ? 8 : m == 6 ? 7 : 5, low = 0;
            for (u32 i = 0; i < (m == 7 ? 4u : 2u); i++) low |= block_bits(blk, at + i * n, n) == 0 || (m == 5 && block_bits(blk, at + i * n, n) == 1);
            if (!low) continue;   /* (every endpoint above 1, so every texel of it: whichever channel the rotation puts it in) */
            /* and so must every colour, or no texel is black (coloured texels fading to clear are common) */
            u32 cn = m == 4 || m == 7 ? 5 : 7, ca = m == 4 || m == 5 ? 8 : m == 6 ? 7 : 14, ne = m == 7 ? 4 : 2, dark = 1, any = 0;
            for (u32 c = 0; c < 3 && dark; c++) {
                dark = 0;
                for (u32 i = 0; i < ne; i++) dark |= !block_bits(blk, ca + (c * ne + i) * cn, cn);
            }
            if (!dark) continue;
            /* alpha 0 throughout (its endpoints and their p-bits 0, no rotation): nothing to mend */
            for (u32 i = 0; i < ne; i++) any |= block_bits(blk, at + i * n, n);
            if (m == 6) any |= block_bits(blk, 63, 2);
            if (m == 7) any |= block_bits(blk, 94, 4);
            if (!any && (m >= 6 || !(blk[0] >> (m == 4 ? 5 : 6) & 3))) continue;
        }
        u8 px[64];
        if (tex_decode_block_rgba8(nvn, blk, px, 16) || punch_clear_texels(px, 16)) return 1;
    }
    return 0;
}
static int watched(u64 g, u64 size) { return g >= ALIAS_BASE && g + size <= ALIAS_BASE + ALIAS_SIZE; }
static u64 sample_hash(u64 g, u64 size) {
    u64 h = 1469598103934665603ull;
    const u8 *p = P(u8, g);
    u64 step = size / 64 ? size / 64 : 1;
    for (u64 i = 0; i < size; i += step) { u64 v; memcpy(&v, p + (i & ~7ull), 8); h = (h ^ v) * 1099511628211ull; }
    return h;
}
static void warn_texture(const TextureDesc *d) {
    static u32 seen[64], n;
    u32 key = d->format | d->type << 8 | d->header_version << 12;
    for (u32 i = 0; i < n; i++) if (seen[i] == key) return;
    if (n < 64) seen[n++] = key;
    fprintf(stderr, "[vulkan] unsupported texture: format %#x, type %u, layout %u (%ux%u)\n", d->format, d->type, d->header_version, d->width, d->height);
}
static u32 texture_key(u64 g, const u32 *tic) {
    u64 h = g * 0x9E3779B97F4A7C15ull;
    for (u32 i = 0; i < 8; i++) h = (h ^ tic[i]) * 0x100000001B3ull;
    return (u32)(h >> 40) & (TEXTURE_INDEX - 1);
}
static Texture *texture_find(u64 g, const u32 *tic) {
    for (u32 k = texture_key(g, tic), n = 0; texture_index[k] && n < TEXTURE_INDEX; k = (k + 1) & (TEXTURE_INDEX - 1), n++) {
        Texture *t = &textures[texture_index[k] - 1];
        if (t->image && t->guest == g && !memcmp(t->tic, tic, 32)) return t;
    }
    return NULL;
}
static void texture_index_put(Texture *t) {
    u32 k = texture_key(t->guest, t->tic);
    while (texture_index[k]) k = (k + 1) & (TEXTURE_INDEX - 1);
    texture_index[k] = (u16)(t - textures + 1);
}
static void texture_index_add(Texture *t) {
    if (++texture_index_adds >= TEXTURE_INDEX / 2) {
        memset(texture_index, 0, sizeof texture_index);
        texture_index_adds = 0;
        for (u32 i = 0; i < ntextures; i++)
            if (textures[i].image && &textures[i] != t) { texture_index_put(&textures[i]); texture_index_adds++; }
    }
    texture_index_put(t);
}
static void texture_drop(Texture *t) {
    tex_gen++;
    for (int i = 0; i < 8; i++) bury_view(t->views[i]);
    if (t->image) bury_grave((Grave){t->image, VK_NULL_HANDLE, VK_NULL_HANDLE, t->alloc});
    memset(t->views, 0, sizeof t->views);
    t->image = VK_NULL_HANDLE;
    memset(&t->alloc, 0, sizeof t->alloc);
}

/* Old textures given back, a few a frame shown (gpu_texture_keep.h says which and when), and the memory chunks they
 * leave empty. Between frames: no draw is being put together, and the graves keep an image until the GPU is done with it. */
static TexKeep tex_keep;
static void textures_give_back(void) {
    if (!tex_keep.on) {
        u64 card = 0;
        for (u32 i = 0; i < memory_props.memoryHeapCount; i++)
            if ((memory_props.memoryHeaps[i].flags & VK_MEMORY_HEAP_DEVICE_LOCAL_BIT) && memory_props.memoryHeaps[i].size > card) card = memory_props.memoryHeaps[i].size;
        tex_keep_start(&tex_keep, card);
    }
    if (!tex_keep_frame(&tex_keep, tick)) return;
    for (int looks = 0, drops = 0; looks < TEX_KEEP_LOOKS && drops < TEX_KEEP_DROPS; looks++) {
        int i = tex_keep_next(&tex_keep, ntextures);
        if (i < 0) break;
        Texture *t = &textures[i];
        if (!t->image) continue;
        if (!tex_keep_old(&tex_keep, t->used)) { tex_keep.pass_bytes += t->alloc.size; continue; }
        tex_keep_dropped(&tex_keep, t->guest, t->tic, t->alloc.size);
        texture_drop(t);
        drops++;
    }
    chunks_give_back();
}

/* The view a shader declaring a texture of type `type` (TEX_*) reads it through, or NULL. */
static VkImageView texture_view(Texture *t, u32 type) {
    type &= 7;
    if (t->views[type]) return t->views[type];
    VkImageViewType vt;
    u32 layers = t->layers;
    if (t->is1d != (type == TEX_1D || type == TEX_ARRAY_1D)) return VK_NULL_HANDLE;
    switch (type) {
    case TEX_1D: vt = VK_IMAGE_VIEW_TYPE_1D; layers = 1; break;
    case TEX_ARRAY_1D: vt = VK_IMAGE_VIEW_TYPE_1D_ARRAY; break;
    case TEX_2D: if (t->is3d) return VK_NULL_HANDLE; vt = VK_IMAGE_VIEW_TYPE_2D; layers = 1; break;
    case TEX_ARRAY_2D: if (t->is3d) return VK_NULL_HANDLE; vt = VK_IMAGE_VIEW_TYPE_2D_ARRAY; break;
    case TEX_3D: if (!t->is3d) return VK_NULL_HANDLE; vt = VK_IMAGE_VIEW_TYPE_3D; break;
    case TEX_CUBE: if (!t->cube) return VK_NULL_HANDLE; vt = VK_IMAGE_VIEW_TYPE_CUBE; layers = 6; break;
    case TEX_ARRAY_CUBE: if (!t->cube || !enabled.imageCubeArray) return VK_NULL_HANDLE; vt = VK_IMAGE_VIEW_TYPE_CUBE_ARRAY; layers = t->layers / 6 * 6; break;
    default: return VK_NULL_HANDLE;
    }
    return t->views[type] = make_view(t->image, vt, t->format, t->aspect, t->levels, layers, &t->map);
}

/* A render target's view for sampling: plain or sRGB (the texture header says), as a 2D image or an
 * array of one. Depth: its depth alone. */
static VkFormat other_gamma(VkFormat f, int srgb) {
    switch (f) {
    case VK_FORMAT_R8G8B8A8_UNORM: case VK_FORMAT_R8G8B8A8_SRGB: return srgb ? VK_FORMAT_R8G8B8A8_SRGB : VK_FORMAT_R8G8B8A8_UNORM;
    case VK_FORMAT_B8G8R8A8_UNORM: case VK_FORMAT_B8G8R8A8_SRGB: return srgb ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM;
    default: return f;
    }
}
static VkImageView surface_sampled(Surface *s, int srgb, u32 type) {
    int k = (srgb ? 1 : 0) | (type == TEX_ARRAY_2D ? 2 : 0);
    if (type != TEX_2D && type != TEX_ARRAY_2D) return VK_NULL_HANDLE;
    if (!s->smp[k])
        s->smp[k] = make_view(s->image, type == TEX_ARRAY_2D ? VK_IMAGE_VIEW_TYPE_2D_ARRAY : VK_IMAGE_VIEW_TYPE_2D,
                              s->depth ? s->storage : other_gamma(s->storage, srgb), s->depth ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT,
                              1, 1, NULL);
    return s->smp[k];
}
static VkImageView surface_attachment(Surface *s) {
    if (s->att && s->att_format == s->view) return s->att;
    bury_view(s->att);
    s->att_format = s->view;
    return s->att = make_view(s->image, VK_IMAGE_VIEW_TYPE_2D, s->view, aspect_of(s), 1, 1, NULL);
}

/* A render target read through a header smaller than it (M73: the team outline's mask is written as 512x270 and read
 * through a 480x270 header; Direct3D 11 reads the header's top-left part, Vulkan's view of the whole image stretched
 * it): the header's part copied into an image of its own, taken again at each lookup (the target is written between
 * draws; render targets are not kept in tex_memo). SSBU_VK_NO_CROP=1: as before (a test). */
typedef struct Crop { u64 guest; u32 w, h, srgb; VkFormat storage; VkImage src, image; Alloc alloc; VkImageView view; } Crop;
static Crop crops[8];
static VkImageView crop_view(Surface *rt, const TextureDesc *d, int srgb) {
    static int off = -1;
    if (off < 0) off = getenv("SSBU_VK_NO_CROP") && atoi(getenv("SSBU_VK_NO_CROP"));
    if (off || rt->depth || !d->width || !d->height || d->width > rt->width || d->height > rt->height) return VK_NULL_HANDLE;
    if (d->width == rt->width && d->height == rt->height) return VK_NULL_HANDLE;
    u32 w = (u32)((u64)d->width * rt->hw / rt->width), h = (u32)((u64)d->height * rt->hh / rt->height);
    if (!w) w = 1;
    if (!h) h = 1;
    if (w > rt->hw) w = rt->hw;
    if (h > rt->hh) h = rt->hh;
    Crop *c = NULL, *free_c = NULL;
    for (u32 i = 0; i < 8; i++) {
        if (crops[i].image && crops[i].guest == rt->guest && crops[i].w == w && crops[i].h == h && crops[i].srgb == (u32)srgb && crops[i].storage == rt->storage) { c = &crops[i]; break; }
        if (!crops[i].image && !free_c) free_c = &crops[i];
    }
    static u32 next_victim;
    if (c && c->src != rt->image) {   /* (the target was made again) */
        bury_view(c->view);
        bury_grave((Grave){c->image, VK_NULL_HANDLE, VK_NULL_HANDLE, c->alloc});
        memset(c, 0, sizeof *c);
        free_c = c; c = NULL;
    }
    if (!c) {
        if (!free_c) {
            free_c = &crops[next_victim++ & 7];
            bury_view(free_c->view);
            bury_grave((Grave){free_c->image, VK_NULL_HANDLE, VK_NULL_HANDLE, free_c->alloc});
            memset(free_c, 0, sizeof *free_c);
        }
        VkImageCreateInfo ici = {VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO, NULL, VK_IMAGE_CREATE_MUTABLE_FORMAT_BIT, VK_IMAGE_TYPE_2D, rt->storage, {w, h, 1}, 1, 1,
                                 VK_SAMPLE_COUNT_1_BIT, VK_IMAGE_TILING_OPTIMAL, VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT,
                                 VK_SHARING_MODE_EXCLUSIVE, 0, NULL, VK_IMAGE_LAYOUT_UNDEFINED};
        Alloc a;
        VkImage img = make_image(&ici, &a);
        if (!img) return VK_NULL_HANDLE;
        VkImageView v = make_view(img, VK_IMAGE_VIEW_TYPE_2D, other_gamma(rt->storage, srgb), VK_IMAGE_ASPECT_COLOR_BIT, 1, 1, NULL);
        if (!v) { bury_grave((Grave){img, VK_NULL_HANDLE, VK_NULL_HANDLE, a}); return VK_NULL_HANDLE; }
        VkCommandBuffer cb = outside();
        image_layout(cb, img, VK_IMAGE_ASPECT_COLOR_BIT, VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_GENERAL);
        *free_c = (Crop){rt->guest, w, h, (u32)srgb, rt->storage, rt->image, img, a, v};
        c = free_c;
        tex_gen++;
        fprintf(stderr, "[vulkan] a render target (%ux%u) read through a smaller header (%ux%u): its top-left part is copied (%ux%u)\n",
                rt->width, rt->height, d->width, d->height, w, h);
    }
    VkCommandBuffer cb = outside();
    sync_all(cb);
    VkImageCopy ic = {{VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1}, {0, 0, 0}, {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1}, {0, 0, 0}, {w, h, 1}};
    vkCmdCopyImage(cb, rt->image, VK_IMAGE_LAYOUT_GENERAL, c->image, VK_IMAGE_LAYOUT_GENERAL, 1, &ic);
    sync_all(cb);
    return c->view;
}

/* The texture a header describes, as a draw reads it (gpu_d3d11.c's get_texture): a render target at
 * its address, else the texture cache's (made from guest memory, again when the write watch or a
 * sample of its bytes says it changed). *rt: the render target it is, if one. */
static Texture *got_texture;   /* (get_texture: the cache's texture it gave a view of, else NULL) */
static VkImageView get_texture(const u32 *tic, u32 shader_type, float *scale, Surface **rt_out) {
    TextureDesc d;
    *scale = 1.0f;
    *rt_out = NULL;
    got_texture = NULL;
    int ok = tic_decode(tic, &d);
    u64 g = gpu_va_to_guest(d.address);
    if (!g) return VK_NULL_HANDLE;
    if (depth_sampling < 0) depth_sampling = !getenv("SSBU_NO_DEPTH_SAMPLING");
    int depth_tic = d.format == 0x29 || d.format == 0x2A || d.format == 0x2B || d.format == 0x2F || d.format == 0x30 || d.format == 0x3A;
    Surface *rt = NULL;
    for (u32 i = 0; i < nsurfaces; i++) {
        Surface *s = &surfaces[i];
        if (!s->image || s->guest != g) continue;
        if (s->depth && (!depth_sampling || !depth_tic || !ok || s->width != d.width || s->height != d.height)) continue;
        if (!rt || s->used > rt->used) rt = s;
    }
    if (rt) {
        *scale = (float)rt->hw / (float)rt->width;
        *rt_out = rt;
        if (ok && (shader_type & 7) == TEX_2D) { VkImageView cv = crop_view(rt, &d, (int)d.srgb); if (cv) return cv; }
        return surface_sampled(rt, (int)d.srgb, shader_type & 7);
    }
    if (!ok || d.type == TIC_1D_BUFFER || d.bytes == 0) { warn_texture(&d); return VK_NULL_HANDLE; }
    VkComponentMapping map;
    VkFormat format = texture_format(d.dxgi, &map);
    /* Depth in guest memory (24-bit depth, 8 stencil): a 32-bit float depth image, the words converted on the
     * CPU - read as Direct3D 11 reads it through R24_UNORM_X8 (depth, 0, 0, 1), compares included */
    int depth24 = d.dxgi == DXGI_FORMAT_R24G8_TYPELESS;
    VkImageAspectFlags aspect = VK_IMAGE_ASPECT_COLOR_BIT;
    if (depth24) {
        format = VK_FORMAT_D32_SFLOAT;
        aspect = VK_IMAGE_ASPECT_DEPTH_BIT;
        map = (VkComponentMapping){VK_COMPONENT_SWIZZLE_R, VK_COMPONENT_SWIZZLE_ZERO, VK_COMPONENT_SWIZZLE_ZERO, VK_COMPONENT_SWIZZLE_ONE};
    }
    if (!format || !(features_of(format) & VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT)) { warn_texture(&d); return VK_NULL_HANDLE; }
    /* A program declaring a 1D texture reads a 1D image (Vulkan's views of a 2D one cannot be 1D): one of its
     * own, the texels' first row, kept beside any 2D one of the same header (its key marked). */
    u32 type7 = shader_type & 7;
    int want1d = type7 == TEX_1D || type7 == TEX_ARRAY_1D;
    u32 tk[8];
    memcpy(tk, tic, 32);
    if (want1d) {
        if (d.type == TIC_3D || d.bw > 1 || depth24) { warn_texture(&d); return VK_NULL_HANDLE; }
        tk[7] ^= 0x31443144u;
        tic = tk;
    }
    u32 layers = d.type == TIC_CUBE ? 6 : d.type == TIC_CUBE_ARRAY ? 6 * d.depth : d.type == TIC_2D_ARRAY || d.type == TIC_1D_ARRAY ? d.depth : 1;
    int is3d = d.type == TIC_3D;
    if (is3d) layers = 1;
    if (!layers) layers = 1;
    u64 size = is3d ? texture_3d_size(&d) : texture_layer_size(&d) * layers;
    int watch = watched(g, size);
    u64 sh = watch ? 0 : sample_hash(g, size);
    Texture *free_slot = NULL, *lru = NULL, *hit = texture_find(g, tic);
    if (hit) {
        if (watch && !hit->stale && hit->asked != gfx_stat_presented) {   /* (asked once a frame) */
            hit->asked = gfx_stat_presented;
            if (watch_written(hit->guest, hit->size, &hit->seen)) hit->stale = 1;
        }
        if (watch ? !hit->stale : hit->sample_hash == sh) { hit->used = ++tick; got_texture = hit; return texture_view(hit, shader_type); }
        free_slot = hit;
    } else
        for (u32 i = 0; i < ntextures; i++) {
            Texture *t = &textures[i];
            if (!t->image) { if (!free_slot) free_slot = t; continue; }
            if (!lru || t->used < lru->used) lru = t;
        }
    Texture *t = free_slot;
    if (!t) t = ntextures < MAX_TEXTURES ? &textures[ntextures++] : lru;
    texture_drop(t);
    if (t != hit) { t->guest = g; memcpy(t->tic, tic, 32); texture_index_add(t); }
    if (watch) watch_written(g, size, &t->seen);   /* (before reading: a write meanwhile is news next frame) */
    u32 levels = is3d ? 1 : d.levels, max_levels = 1;
    while ((d.width >> max_levels) || (!want1d && (d.height >> max_levels))) max_levels++;
    if (levels > max_levels) levels = max_levels;
    if (!levels) levels = 1;
    int cube = (d.type == TIC_CUBE || d.type == TIC_CUBE_ARRAY) && layers % 6 == 0 && d.width == d.height;
    /* A stock icon is BC7 sRGB with a clear margin (black, alpha 0), which the GPU samples with alpha 1 (a
     * black square): small sRGB block textures are decoded on the CPU (tex_decode.c) and the clear texels
     * mended, as gpu_d3d11.c does - kept above 512 only when a texel needed mending. */
    u8 **rgba = NULL;
    int nvn = want1d ? 0 : d.dxgi == DXGI_FORMAT_BC1_UNORM_SRGB ? 0x46 : d.dxgi == DXGI_FORMAT_BC2_UNORM_SRGB ? 0x47
            : d.dxgi == DXGI_FORMAT_BC3_UNORM_SRGB ? 0x48 : d.dxgi == DXGI_FORMAT_BC7_UNORM_SRGB ? 0x4E : 0;
    /* ASTC (Mii eyes, eyebrows, mouths): no format on a PC GPU, always decoded here, never punched */
    if (d.astc && !is3d && !want1d) nvn = (int)d.astc;
    if (nvn && !is3d && (d.astc || (d.width <= 1024 && d.height <= 1024)) && (rgba = calloc(levels * layers, sizeof *rgba)) != NULL) {
        int ok = 1, punched = 0;
        if (!d.astc && (d.width > 512 || d.height > 512) && tex_scan()) {   /* (kept only when punched: asked of the blocks first) */
            int need = 0;
            for (u32 i = 0; i < levels * layers && !need && nvn != 0x46 && nvn != 0x47; i++) {
                u32 l = i % levels, w = (d.width >> l) ? d.width >> l : 1, h = (d.height >> l) ? d.height >> l : 1;
                u64 n = (u64)((w + d.bw - 1) / d.bw) * ((h + d.bh - 1) / d.bh);
                u8 *blk = malloc((size_t)n * d.bytes + 64);
                if (!blk) { need = 1; break; }
                texture_read(&d, g, i / levels, l, blk);
                need = blocks_need_punch(nvn, blk, n);
                free(blk);
            }
            if (!need) ok = 0;
        }
        for (u32 i = 0; i < levels * layers && ok; i++) {
            u32 l = i % levels, w = (d.width >> l) ? d.width >> l : 1, h = (d.height >> l) ? d.height >> l : 1;
            u8 *blk = malloc((size_t)((w + d.bw - 1) / d.bw) * ((h + d.bh - 1) / d.bh) * d.bytes + 64);
            rgba[i] = malloc((size_t)w * h * 4);
            if (!blk || !rgba[i]) ok = 0;
            else {
                texture_read(&d, g, i / levels, l, blk);
                if (tex_decode_rgba8(nvn, blk, (int)w, (int)h, rgba[i])) ok = 0;
                else if (!d.astc) punched += punch_clear_texels(rgba[i], w * h);
            }
            free(blk);
        }
        if (!ok || (!d.astc && (d.width > 512 || d.height > 512) && !punched)) {
            for (u32 i = 0; i < levels * layers; i++) free(rgba[i]);
            free(rgba);
            rgba = NULL;
        } else {
            format = d.astc && !d.srgb ? VK_FORMAT_R8G8B8A8_UNORM : VK_FORMAT_R8G8B8A8_SRGB;
            map = (VkComponentMapping){VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_IDENTITY};
            vk_stat_cpu_decoded++;
        }
    }
    if (d.astc && !rgba) {   /* (the blocks are no RGBA8 image: nothing to show) */
        t->image = VK_NULL_HANDLE;
        t->guest = 0;
        warn_texture(&d);
        return VK_NULL_HANDLE;
    }
    if (want1d) cube = 0;
    VkImageCreateInfo ici = {VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO, NULL, cube ? VK_IMAGE_CREATE_CUBE_COMPATIBLE_BIT : 0,
                             is3d ? VK_IMAGE_TYPE_3D : want1d ? VK_IMAGE_TYPE_1D : VK_IMAGE_TYPE_2D, format,
                             {d.width, want1d ? 1 : d.height, is3d ? d.depth : 1}, levels, layers,
                             VK_SAMPLE_COUNT_1_BIT, VK_IMAGE_TILING_OPTIMAL, VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT,
                             VK_SHARING_MODE_EXCLUSIVE, 0, NULL, VK_IMAGE_LAYOUT_UNDEFINED};
    /* the texels, in the frame's upload memory: level after level of each layer (whole blocks a row) */
    u32 nregions = is3d ? 1 : levels * layers;
    VkBufferImageCopy *regions = calloc(nregions, sizeof *regions);
    VkDeviceSize total = 0;
    for (u32 i = 0; i < nregions; i++) {
        u32 l = i % levels;
        u32 w = (d.width >> l) ? d.width >> l : 1, h = (d.height >> l) ? d.height >> l : 1;
        u64 bytes = is3d ? texture_3d_size(&d) : rgba ? (u64)w * h * 4 : (u64)((w + d.bw - 1) / d.bw) * ((h + d.bh - 1) / d.bh) * d.bytes;
        regions[i].bufferOffset = total;
        regions[i].imageSubresource = (VkImageSubresourceLayers){aspect, l, is3d ? 0 : i / levels, 1};
        regions[i].imageExtent = (VkExtent3D){w, want1d ? 1 : h, is3d ? d.depth : 1};   /* (1D: the first row) */
        total += (bytes + 64 + 15) & ~15ull;   /* (texture_read may write a little past the end) */
    }
    VkBuffer buf;
    VkDeviceSize off;
    u8 *data = regions && total < (1ull << 31) ? arena(total, 16, &buf, &off) : NULL;
    if (data) t->image = make_image(&ici, &t->alloc);
    if (!data || !t->image) {
        for (u32 i = 0; rgba && i < nregions; i++) free(rgba[i]);
        free(rgba);
        free(regions);
        t->image = VK_NULL_HANDLE;
        t->guest = 0;
        warn_texture(&d);
        return VK_NULL_HANDLE;
    }
    for (u32 i = 0; i < nregions; i++) {
        if (is3d) texture_read_3d(&d, g, data + regions[i].bufferOffset);
        else if (rgba) { memcpy(data + regions[i].bufferOffset, rgba[i], (size_t)regions[i].imageExtent.width * regions[i].imageExtent.height * 4); free(rgba[i]); }
        else texture_read(&d, g, i / levels, i % levels, data + regions[i].bufferOffset);
        if (depth24) {   /* 24-bit depth words (stencil above) to floats */
            u32 *wd = (u32 *)(data + regions[i].bufferOffset);
            for (u64 j = 0, nw = (u64)regions[i].imageExtent.width * regions[i].imageExtent.height; j < nw; j++) {
                float f = (float)(wd[j] & 0xFFFFFF) / 16777215.0f;
                memcpy(&wd[j], &f, 4);
            }
        }
        regions[i].bufferOffset += off;
    }
    free(rgba);
    vk_stat_upload_bytes += total;
    VkCommandBuffer c = outside();
    image_layout(c, t->image, aspect, VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_GENERAL);
    vkCmdCopyBufferToImage(c, buf, t->image, VK_IMAGE_LAYOUT_GENERAL, nregions, regions);
    sync_all(c);
    gpu_time_point(c, "texture upload", total);
    free(regions);
    t->guest = g; t->size = size; t->watched = watch; t->stale = 0; t->asked = gfx_stat_presented;
    memcpy(t->tic, tic, 32); t->sample_hash = sh; t->used = ++tick;
    t->is1d = want1d; t->aspect = aspect;
    if (depth24) vk_stat_depth_textures++;
    if (want1d) vk_stat_textures_1d++;
    t->is3d = is3d; t->cube = cube; t->levels = levels; t->layers = layers; t->format = format; t->map = map;
    vk_stat_textures++;
    tex_keep_made(g, tic);
    tex_gen++;
    got_texture = t;
    return texture_view(t, shader_type);
}

/* get_texture's answers within a submission, by header and the program's texture type: a frame's draws ask for
 * the same few hundred textures thousands of times, and each answer decoded the header, looked through the
 * render targets, sized the texels and hashed a sample of them. Within one submission nothing but the GPU's own
 * commands writes the memory its draws read (upload() relies on it too), so a texture of the cache found there
 * stays the answer while no texture or render target is made or let go (tex_gen) and no command wrote its bytes
 * (writes_over). Render targets are not kept here: which one an address names follows their use. */
#define TEX_MEMO 4096
typedef struct TexMemo { u32 tic[8], type; u64 batch, gen, wseq, wgen; Texture *t; VkImageView view; } TexMemo;
static TexMemo tex_memo[TEX_MEMO];
static u64 vk_stat_tex_memo;
static VkImageView texture_of(const u32 *tic, u32 type, float *scale, Surface **rt_out) {
    u64 h = 1469598103934665603ull ^ type;
    for (u32 i = 0; i < 8; i++) h = (h ^ tic[i]) * 0x100000001B3ull;
    TexMemo *m = &tex_memo[(h >> 40) & (TEX_MEMO - 1)];
    if (!memo_on()) return get_texture(tic, type, scale, rt_out);
    if (m->batch == gpu_stat_batches && m->gen == tex_gen && m->type == type && !memcmp(m->tic, tic, 32) && m->t->image &&
        (unwritten_since(m->wseq, m->t->guest, m->t->size) || m->wgen == writes_over(m->t->guest, m->t->size))) {
        m->wseq = write_seq;
        *scale = 1.0f;
        *rt_out = NULL;
        m->t->used = ++tick;
        got_texture = m->t;
        vk_stat_tex_memo++;
        if (memo_on() == 2) {
            vk_stat_memo_checked++;
            VkImageView v = get_texture(tic, type, scale, rt_out);
            if (v != m->view || *rt_out || *scale != 1.0f) vk_stat_memo_wrong[2]++;
            return v;
        }
        return m->view;
    }
    VkImageView v = get_texture(tic, type, scale, rt_out);
    if (v && got_texture && !*rt_out && got_texture->size <= (4u << 20)) {   /* (a bigger one: its sample hashed instead, as before) */
        memcpy(m->tic, tic, 32);
        m->type = type; m->batch = gpu_stat_batches; m->gen = tex_gen; m->t = got_texture; m->view = v;
        m->wseq = write_seq;
        m->wgen = writes_over(got_texture->guest, got_texture->size);
    } else m->batch = 0;
    return v;
}

/* ---- samplers, by their 32-byte descriptors (TSC), as gpu_d3d11.c's get_sampler ----------------------- */
#define SAMPLER_SLOTS 4096
static struct { u32 tsc[8]; VkSampler sampler; } samplers[SAMPLER_SLOTS];
static u32 nsamplers;
static u32 desc_hash(const void *d, size_t size) {   /* (of whole 32-bit words) */
    const u8 *p = d;
    u64 h = 1469598103934665603ull;
    for (size_t i = 0; i + 4 <= size; i += 4) { u32 w; memcpy(&w, p + i, 4); h = (h ^ w) * 0x100000001B3ull; }
    return (u32)(h >> 32 ^ h);
}
static VkSamplerAddressMode wrap_mode(u32 m) {
    switch (m) {
    case 0: return VK_SAMPLER_ADDRESS_MODE_REPEAT;
    case 1: return VK_SAMPLER_ADDRESS_MODE_MIRRORED_REPEAT;
    case 3: case 6: return VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_BORDER;
    case 5: case 7: return have_mirror_clamp ? VK_SAMPLER_ADDRESS_MODE_MIRROR_CLAMP_TO_EDGE : VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
    }
    return VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
}
static VkSampler get_sampler(const u32 *tsc) {
    u32 k = desc_hash(tsc, 32) & (SAMPLER_SLOTS - 1);
    for (u32 n = 0; n < SAMPLER_SLOTS && samplers[k].sampler; n++, k = (k + 1) & (SAMPLER_SLOTS - 1))
        if (!memcmp(samplers[k].tsc, tsc, 32)) return samplers[k].sampler;
    u32 mag = tsc[1] & 3, min = (tsc[1] >> 4) & 3, mip = (tsc[1] >> 6) & 3, aniso = (tsc[0] >> 20) & 7, cmp = (tsc[0] >> 9) & 1;
    VkSamplerCreateInfo ci = {VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO};
    ci.magFilter = mag == 2 ? VK_FILTER_LINEAR : VK_FILTER_NEAREST;
    ci.minFilter = min == 2 ? VK_FILTER_LINEAR : VK_FILTER_NEAREST;
    ci.mipmapMode = mip == 3 ? VK_SAMPLER_MIPMAP_MODE_LINEAR : VK_SAMPLER_MIPMAP_MODE_NEAREST;
    if (aniso && enabled.samplerAnisotropy) {   /* (Direct3D's anisotropic filter: linear in every way) */
        ci.anisotropyEnable = VK_TRUE;
        ci.maxAnisotropy = (float)(1u << aniso);
        if (ci.maxAnisotropy > limits.maxSamplerAnisotropy) ci.maxAnisotropy = limits.maxSamplerAnisotropy;
        ci.magFilter = ci.minFilter = VK_FILTER_LINEAR;
        ci.mipmapMode = VK_SAMPLER_MIPMAP_MODE_LINEAR;
    }
    ci.addressModeU = wrap_mode(tsc[0] & 7);
    ci.addressModeV = wrap_mode((tsc[0] >> 3) & 7);
    ci.addressModeW = wrap_mode((tsc[0] >> 6) & 7);
    ci.compareEnable = cmp ? VK_TRUE : VK_FALSE;
    ci.compareOp = (VkCompareOp)((tsc[0] >> 10) & 7);   /* (Direct3D's function less one) */
    i32 bias = (i32)(tsc[1] << 7) >> 19;
    ci.mipLodBias = bias / 256.0f;
    if (ci.mipLodBias > limits.maxSamplerLodBias) ci.mipLodBias = limits.maxSamplerLodBias;
    if (ci.mipLodBias < -limits.maxSamplerLodBias) ci.mipLodBias = -limits.maxSamplerLodBias;
    ci.minLod = (tsc[2] & 0xFFF) / 256.0f;
    ci.maxLod = mip == 1 ? 0.0f : ((tsc[2] >> 12) & 0xFFF) / 256.0f;
    if (ci.maxLod < ci.minLod) ci.maxLod = ci.minLod;
    /* the border: Vulkan's three fixed colours, the nearest */
    float b[4];
    memcpy(b, &tsc[4], 16);
    ci.borderColor = b[3] < 0.5f ? VK_BORDER_COLOR_FLOAT_TRANSPARENT_BLACK
                   : b[0] + b[1] + b[2] >= 1.5f ? VK_BORDER_COLOR_FLOAT_OPAQUE_WHITE : VK_BORDER_COLOR_FLOAT_OPAQUE_BLACK;
    VkSampler s;
    if (vkCreateSampler(device, &ci, NULL, &s) != VK_SUCCESS) return default_sampler;
    if (nsamplers < SAMPLER_SLOTS * 3 / 4) {
        memcpy(samplers[k].tsc, tsc, 32);
        samplers[k].sampler = s;
        nsamplers++;
    }
    return s;
}

/* ---- fixed-function state, as gpu_d3d11.c translates it -------------------------------------------- */
static u32 compare_func(u32 f) {   /* Direct3D's (NEVER 1 .. ALWAYS 8) */
    if (f >= 0x200 && f <= 0x207) return f - 0x200 + 1;
    if (f >= 1 && f <= 8) return f;
    return 8;
}
static VkStencilOp stencil_op(u32 op) {
    switch (op) {
    case 1: case 0x1E00: return VK_STENCIL_OP_KEEP;
    case 2: case 0: return VK_STENCIL_OP_ZERO;
    case 3: case 0x1E01: return VK_STENCIL_OP_REPLACE;
    case 4: case 0x1E02: return VK_STENCIL_OP_INCREMENT_AND_CLAMP;
    case 5: case 0x1E03: return VK_STENCIL_OP_DECREMENT_AND_CLAMP;
    case 6: case 0x150A: return VK_STENCIL_OP_INVERT;
    case 7: case 0x8507: return VK_STENCIL_OP_INCREMENT_AND_WRAP;
    case 8: case 0x8508: return VK_STENCIL_OP_DECREMENT_AND_WRAP;
    }
    return VK_STENCIL_OP_KEEP;
}
static VkBlendFactor blend_factor(u32 f) {
    switch (f) {
    case 0x1: case 0x4000: return VK_BLEND_FACTOR_ZERO;
    case 0x2: case 0x4001: return VK_BLEND_FACTOR_ONE;
    case 0x3: case 0x4300: return VK_BLEND_FACTOR_SRC_COLOR;
    case 0x4: case 0x4301: return VK_BLEND_FACTOR_ONE_MINUS_SRC_COLOR;
    case 0x5: case 0x4302: return VK_BLEND_FACTOR_SRC_ALPHA;
    case 0x6: case 0x4303: return VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA;
    case 0x7: case 0x4304: return VK_BLEND_FACTOR_DST_ALPHA;
    case 0x8: case 0x4305: return VK_BLEND_FACTOR_ONE_MINUS_DST_ALPHA;
    case 0x9: case 0x4306: return VK_BLEND_FACTOR_DST_COLOR;
    case 0xA: case 0x4307: return VK_BLEND_FACTOR_ONE_MINUS_DST_COLOR;
    case 0xB: case 0x4308: return VK_BLEND_FACTOR_SRC_ALPHA_SATURATE;
    case 0xE: case 0xC001: case 0xC003: return VK_BLEND_FACTOR_CONSTANT_COLOR;   /* (Direct3D's blend factor: all four) */
    case 0xF: case 0xC002: case 0xC004: return VK_BLEND_FACTOR_ONE_MINUS_CONSTANT_COLOR;
    case 0x10: case 0xC900: return VK_BLEND_FACTOR_SRC1_COLOR;
    case 0x11: case 0xC901: return VK_BLEND_FACTOR_ONE_MINUS_SRC1_COLOR;
    case 0x12: case 0xC902: return VK_BLEND_FACTOR_SRC1_ALPHA;
    case 0x13: case 0xC903: return VK_BLEND_FACTOR_ONE_MINUS_SRC1_ALPHA;
    }
    return VK_BLEND_FACTOR_ONE;
}
static VkBlendFactor alpha_factor(VkBlendFactor b) {   /* (as Direct3D has them for alpha: the same results) */
    switch (b) {
    case VK_BLEND_FACTOR_SRC_COLOR: return VK_BLEND_FACTOR_SRC_ALPHA;
    case VK_BLEND_FACTOR_ONE_MINUS_SRC_COLOR: return VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA;
    case VK_BLEND_FACTOR_DST_COLOR: return VK_BLEND_FACTOR_DST_ALPHA;
    case VK_BLEND_FACTOR_ONE_MINUS_DST_COLOR: return VK_BLEND_FACTOR_ONE_MINUS_DST_ALPHA;
    case VK_BLEND_FACTOR_SRC1_COLOR: return VK_BLEND_FACTOR_SRC1_ALPHA;
    case VK_BLEND_FACTOR_ONE_MINUS_SRC1_COLOR: return VK_BLEND_FACTOR_ONE_MINUS_SRC1_ALPHA;
    default: return b;
    }
}
static int dual_source(VkBlendFactor b) { return b >= VK_BLEND_FACTOR_SRC1_COLOR && b <= VK_BLEND_FACTOR_ONE_MINUS_SRC1_ALPHA; }
static VkBlendOp blend_op(u32 op) {
    switch (op) {
    case 2: case 0x800A: return VK_BLEND_OP_SUBTRACT;
    case 3: case 0x800B: return VK_BLEND_OP_REVERSE_SUBTRACT;
    case 4: case 0x8007: return VK_BLEND_OP_MIN;
    case 5: case 0x8008: return VK_BLEND_OP_MAX;
    }
    return VK_BLEND_OP_ADD;
}
/* Maxwell topologies Direct3D 11 draws (gpu_d3d11.c's topology: the same ones), -1 for the rest. */
static int topology(u32 t, int *restart) {
    *restart = 0;
    switch (t) {
    case 0: return VK_PRIMITIVE_TOPOLOGY_POINT_LIST;
    case 1: return VK_PRIMITIVE_TOPOLOGY_LINE_LIST;
    case 3: *restart = 1; return VK_PRIMITIVE_TOPOLOGY_LINE_STRIP;
    case 4: return VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
    case 5: *restart = 1; return VK_PRIMITIVE_TOPOLOGY_TRIANGLE_STRIP;
    case 10: return enabled.geometryShader ? VK_PRIMITIVE_TOPOLOGY_LINE_LIST_WITH_ADJACENCY : -1;
    case 11: *restart = 1; return enabled.geometryShader ? VK_PRIMITIVE_TOPOLOGY_LINE_STRIP_WITH_ADJACENCY : -1;
    case 12: return enabled.geometryShader ? VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST_WITH_ADJACENCY : -1;
    case 13: *restart = 1; return enabled.geometryShader ? VK_PRIMITIVE_TOPOLOGY_TRIANGLE_STRIP_WITH_ADJACENCY : -1;
    }
    return -1;
}

/* ---- pipelines, by shaders and state ----------------------------------------------------------------- */
typedef struct PipeKey {
    VkShaderModule vs, ps;
    u32 topo, restart, fill, cull, front;
    u32 depth_test, depth_write, depth_func, stencil_test;
    u32 sfront[4], sback[4];   /* fail, depth fail, pass, function */
    u32 ncolor;
    VkFormat color[8], depth;
    u32 blend[8][8];           /* enable, colour op, src, dst, alpha op, src, dst; write mask */
} PipeKey;
#define PIPE_SLOTS 131072   /* (the warm start fills half at most, the draws three quarters: WARM_RECORDS' pipelines and the game's own) */
typedef struct Pipe {
    Job job;
    PipeKey key;
    VkPipeline pipe;
    volatile LONG state;    /* (as a shader's; 3: given back, made again when it is drawn with or its match comes) */
    WarmKey wvs, wps;       /* its programs, for the warm list (listable) */
    u8 listable, warm;      /* made by a draw from glslang's programs: listed once made; made by the warm start */
    u8 given;               /* (made for the driver's own cache alone) */
    u32 mark;               /* (warm_evict: in use by a group that stays) */
    u8 waited, used;        /* (the drawing thread's: it was waited for once; a warm one was drawn with) */
    u32 out;                /* (the drawing thread's: the draws left out for it) */
} Pipe;
static Pipe *pipes[PIPE_SLOTS];   /* (pipes_lock: the drawing thread and the warm threads put pipelines in) */
static SRWLOCK pipes_lock = SRWLOCK_INIT;
static u32 npipes;
extern u32 perf_stat_pipelines;   /* (npipes, for the fight's line) */
static void warm_list_pipe(const Pipe *e);
static u64 vk_stat_pipeline_failures, vk_stat_skip_pipeline;
static volatile LONG64 pipeline_ns;   /* (the makers' time making pipelines) */

static u32 pipe_sum(const Pipe *e);   /* (below, with the warm list's records) */
static void warm_crash_note(const char *module);
/* SSBU_VK_TEST_CRASH=<record sum>, tests: the windowless pass, or the game's own warm start, ends at that pipeline as if NVIDIA's compiler had crashed there. */
static void pass_test_crash(u32 sum) {   /* (tests: SSBU_VK_TEST_CRASH, SSBU_VK_TEST_HANG=<sum> or all) */
    static LONG64 at = -1, hang;
    if (at < 0) {
        const char *e = getenv("SSBU_VK_TEST_CRASH"), *h = getenv("SSBU_VK_TEST_HANG");
        hang = !e && h && *h;
        if (hang) e = h;
        at = !e || !*e ? 0 : !strcmp(e, "all") ? 1ll << 32 : (LONG64)strtoull(e, NULL, 16);
    }
    if (!at || (at != (LONG64)sum && at >> 32 == 0)) return;
    if (hang) for (;;) Sleep(1000);
    warm_crash_note("nvoglv64.dll");
    ExitProcess(0xC0000005u);
}
static int draw_guilty(const Pipe *e, u32 sum);   /* (below, with the suspects) */
static void pipe_make(Pipe *e) {
    const PipeKey *k = &e->key;
    VkPipelineShaderStageCreateInfo st[2] = {
        {VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, NULL, 0, VK_SHADER_STAGE_VERTEX_BIT, VK_NULL_HANDLE, "main", NULL},
        {VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, NULL, 0, VK_SHADER_STAGE_FRAGMENT_BIT, VK_NULL_HANDLE, "main", NULL}};
    VkPipelineVertexInputStateCreateInfo vi = {VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO};   /* (vertex pulling: none) */
    VkPipelineInputAssemblyStateCreateInfo ia = {VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO, NULL, 0, (VkPrimitiveTopology)k->topo,
                                                 k->restart ? VK_TRUE : VK_FALSE};
    VkPipelineViewportStateCreateInfo vp = {VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO, NULL, 0, 1, NULL, 1, NULL};
    VkPipelineRasterizationStateCreateInfo rs = {VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO};
    rs.polygonMode = k->fill ? VK_POLYGON_MODE_LINE : VK_POLYGON_MODE_FILL;
    rs.cullMode = k->cull;
    rs.frontFace = k->front ? VK_FRONT_FACE_COUNTER_CLOCKWISE : VK_FRONT_FACE_CLOCKWISE;
    rs.lineWidth = 1.0f;
    VkPipelineMultisampleStateCreateInfo ms = {VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO, NULL, 0, VK_SAMPLE_COUNT_1_BIT};
    VkPipelineDepthStencilStateCreateInfo ds = {VK_STRUCTURE_TYPE_PIPELINE_DEPTH_STENCIL_STATE_CREATE_INFO};
    ds.depthTestEnable = k->depth_test;
    ds.depthWriteEnable = k->depth_write;
    ds.depthCompareOp = (VkCompareOp)(k->depth_func - 1);
    ds.stencilTestEnable = k->stencil_test;
    ds.front = (VkStencilOpState){(VkStencilOp)k->sfront[0], (VkStencilOp)k->sfront[2], (VkStencilOp)k->sfront[1], (VkCompareOp)(k->sfront[3] - 1), 0xFF, 0xFF, 0};
    ds.back = (VkStencilOpState){(VkStencilOp)k->sback[0], (VkStencilOp)k->sback[2], (VkStencilOp)k->sback[1], (VkCompareOp)(k->sback[3] - 1), 0xFF, 0xFF, 0};
    ds.maxDepthBounds = 1.0f;
    VkPipelineColorBlendAttachmentState at[8];
    memset(at, 0, sizeof at);
    for (u32 i = 0; i < k->ncolor; i++) {
        const u32 *b = k->blend[i];
        at[i] = (VkPipelineColorBlendAttachmentState){b[0], (VkBlendFactor)b[2], (VkBlendFactor)b[3], (VkBlendOp)b[1],
                                                      (VkBlendFactor)b[5], (VkBlendFactor)b[6], (VkBlendOp)b[4], b[7]};
    }
    VkPipelineColorBlendStateCreateInfo cb = {VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO, NULL, 0, VK_FALSE, VK_LOGIC_OP_COPY, k->ncolor, at};
    VkDynamicState dyn[] = {VK_DYNAMIC_STATE_VIEWPORT, VK_DYNAMIC_STATE_SCISSOR, VK_DYNAMIC_STATE_BLEND_CONSTANTS, VK_DYNAMIC_STATE_STENCIL_COMPARE_MASK,
                            VK_DYNAMIC_STATE_STENCIL_WRITE_MASK, VK_DYNAMIC_STATE_STENCIL_REFERENCE,
#ifdef __linux__
                            VK_DYNAMIC_STATE_VERTEX_INPUT_EXT   /* (the last: left out below unless vertex_input) */
#endif
    };
    VkPipelineDynamicStateCreateInfo dy = {VK_STRUCTURE_TYPE_PIPELINE_DYNAMIC_STATE_CREATE_INFO, NULL, 0, sizeof dyn / sizeof *dyn, dyn};
#ifdef __linux__
    if (!vertex_input) dy.dynamicStateCount--;
#endif
    VkPipelineRenderingCreateInfoKHR ri = {VK_STRUCTURE_TYPE_PIPELINE_RENDERING_CREATE_INFO_KHR, NULL, 0, k->ncolor, k->color, k->depth,
                                           has_stencil(k->depth) ? k->depth : VK_FORMAT_UNDEFINED};
    VkGraphicsPipelineCreateInfo pci = {VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO, &ri, 0, k->ps ? 2u : 1u, st, &vi, &ia, NULL, &vp, &rs, &ms,
                                        &ds, &cb, &dy, gfx_layout, VK_NULL_HANDLE, 0, VK_NULL_HANDLE, -1};
    VkPipeline p;
    u32 sum = pipe_sum(e);
    if ((nskip_pipes && pipe_skip_listed(sum, e->wvs.hash, e->wps.hash)) || (!e->warm && draw_guilty(e, sum))) {   /* (SSBU_VK_SKIP_PIPE; passed over: as one the driver could not make) */
        InterlockedExchange(&e->state, 2);
        return;
    }
    u64 t0 = rt_clock_ns();
    Prog *vs = (Prog *)(uintptr_t)k->vs, *ps = (Prog *)(uintptr_t)k->ps;
    st[0].module = prog_take(vs);
    if (ps) st[1].module = prog_take(ps);
    VkResult r = VK_ERROR_INITIALIZATION_FAILED;
    if (st[0].module && (!ps || st[1].module)) {
        VkPipelineCache cache = pc_make_begin(e->warm ? MAKE_WARM : MAKE_DRAWN);   /* (one given back at once is not put into ours where the driver has its own: driver_keeps) */
        making_begin(e->warm ? MAKING_WARM_PIPE : MAKING_PIPE, sum, e->wvs.hash, e->wps.hash);   /* (for a crash report) */
        if (pass_apart() || e->warm) pass_test_crash(sum);
        int alone = (e->given || load_all()) && driver_keeps();   /* (all loaded at each start: ours would be a second copy of the driver's, read and held for nothing) */
        u64 t1 = rt_clock_ns();
        r = vkCreateGraphicsPipelines(device, alone ? VK_NULL_HANDLE : cache, 1, &pci, NULL, &p);
        pipe_make_ns = rt_clock_ns() - t1;
        if (pipe_make_ns >= COMPILED_NS) InterlockedIncrement(&compiled_anew);
        making_end();
        pc_make_end(!alone && r == VK_SUCCESS);
    }
    prog_give(vs, st[0].module != VK_NULL_HANDLE);
    if (ps) prog_give(ps, st[1].module != VK_NULL_HANDLE);
    InterlockedAdd64(&pipeline_ns, (LONG64)(rt_clock_ns() - t0));
    if (r != VK_SUCCESS) {
        static volatile LONG told;
        if (InterlockedIncrement(&told) <= 20) fprintf(stderr, "[vulkan] cannot make a pipeline (%d)\n", (int)r);
        InterlockedIncrement64((volatile LONG64 *)&vk_stat_pipeline_failures);
        InterlockedExchange(&e->state, 2);
        return;
    }
    e->pipe = p;
    InterlockedIncrement64(e->warm ? &vk_stat_warm_pipelines : (volatile LONG64 *)&vk_stat_pipelines);
    InterlockedExchange(&e->state, 1);
    if (e->listable) warm_list_pipe(e);
}
static void pipe_job(Job *j) { pipe_make((Pipe *)j); }

/* What is made during play (after the shader loading), one line each: the hitches a warm start should have spared.
 * "[vulkan] made in play: pipeline <key> waited <ms> ms (<listed>)": listed - the record is in the warm list read at
 * the start (it should have been made there: a key or module that differs, or the warm start left it out); not
 * listed - new to the list (added now); warm, being made - a warm thread had not finished it. Programs likewise (a listed
 * one only when it took 2 ms or more: the others are the warm start's, taken in microseconds). The status lines count them
 * all. SSBU_VK_MAKE_LOG=0: no lines; =<n>: the first n; the first 300 otherwise. */
static int make_log_left(void) {
    static volatile LONG left = -1;
    if (left == -1) { const char *v = getenv("SSBU_VK_MAKE_LOG"); InterlockedExchange(&left, v && *v ? atoi(v) > 1 ? atoi(v) : *v == '0' ? 0 : 300 : 300); }
    if (left <= 0) return 0;
    return InterlockedDecrement(&left) >= 0;
}
static u64 vk_stat_play_pipes, vk_stat_play_pipes_listed;
static double vk_play_wait_ms;
static void make_note_pipe(const Pipe *e, int made, double ms);

/* The pipeline for these shaders and this state, or NULL while a maker makes it (or if it cannot be made). */
static u64 vk_stat_warm_used;
static int warm_list_on(void);
static VkPipeline get_pipeline(const PipeKey *k, const VShader *vs, const VShader *ps) {
    u32 h0 = desc_hash(k, sizeof *k) & (PIPE_SLOTS - 1), h = h0;
    Pipe *e = NULL;
    int made = 0;
    AcquireSRWLockShared(&pipes_lock);
    for (u32 n = 0; n < PIPE_SLOTS && pipes[h]; n++, h = (h + 1) & (PIPE_SLOTS - 1))
        if (!memcmp(&pipes[h]->key, k, sizeof *k)) { e = pipes[h]; break; }
    ReleaseSRWLockShared(&pipes_lock);
    if (!e) {
        h = h0;
        AcquireSRWLockExclusive(&pipes_lock);
        for (u32 n = 0; n < PIPE_SLOTS && pipes[h]; n++, h = (h + 1) & (PIPE_SLOTS - 1))
            if (!memcmp(&pipes[h]->key, k, sizeof *k)) { e = pipes[h]; break; }
        if (!e && npipes < PIPE_SLOTS * 3 / 4 && (e = calloc(1, sizeof *e)) != NULL) {   /* (full: 98,304 pipelines) */
            e->key = *k;
            e->job.run = pipe_job;
            e->waited = 1;
            if (vs->glslang && (!ps || ps->glslang) && warm_list_on()) {
                e->listable = 1;
                e->wvs = (WarmKey){vs->hash, vs->table_hash, vs->vs_outputs, SHADER_VERTEX};
                e->wps = ps ? (WarmKey){ps->hash, ps->table_hash, ps->vs_outputs, SHADER_PIXEL} : (WarmKey){0, 0, 0, ~0u};
            }
            pipes[h] = e;
            perf_stat_pipelines = ++npipes;
            made = 1;
        }
        ReleaseSRWLockExclusive(&pipes_lock);
    }
    if (!e) return VK_NULL_HANDLE;
    if (!made && e->state == 3 && InterlockedCompareExchange(&e->state, 0, 3) == 3) {   /* (warm_evict gave it back: an old match's, or a menu's of the game) */
        e->job.run = pipe_job;
        job_add(&e->job);
    }
    if (made) { job_add(&e->job); vk_first_uses++; }
    else if (e->warm && !e->used) { e->used = 1; vk_stat_warm_used++; vk_first_uses++; }
    u64 t_wait = rt_clock_ns();
    int first_wait = e->state == 0 && (made || !e->waited);
    if (e->state == 0 && wait_makes()) wait_for(&e->state);
    if (vk_gated && (made || first_wait)) make_note_pipe(e, made, (rt_clock_ns() - t_wait) / 1e6);
    if (e->state == 1) return e->pipe;
    e->out++;
    return VK_NULL_HANDLE;
}

/* ---- the warm list ------------------------------------------------------------------------------------ */
/* "<shader cache>/vulkan_<vendor>_<device>.warm": a header, then a record for each pipeline the game drew
 * with whose programs are glslang's, and each of its compute programs, in the order of their first use.
 * The header says which translator and ssbu_glslang.dll wrote it last; another one keeps the records
 * (warm_head_fits) and writes its own there. Records are added as pipelines are made, each
 * with a checksum: a torn or doubled one is left out when the list is read, and the file written again
 * without it. The list holds WARM_RECORDS at most (the shipped records and the card's own; the shipped one
 * may fill nine tenths: tools/dev/pipeline_sweep.py stops there), and a record there is no room for is said, never dropped in silence; SSBU_VK_WARM=0 makes nothing from it at the start (it is
 * still kept). */
#define WARM_LIST_VERSION 1   /* (bump when PipeKey's fields change their meaning) */
#define WARM_RECORDS 65536   /* (a power of two: warm_seen's slots; PIPE_SLOTS / 2 at most) */
typedef struct WarmHeader { char magic[8]; u32 record_size, key_size, spv_version, library, list_version, zero; } WarmHeader;
typedef struct WarmRecord { u32 kind, sum; WarmKey vs, ps; PipeKey key; } WarmRecord;   /* kind 1: a pipeline (key's modules zero); 2: a compute program (vs) */
static SRWLOCK warm_list_lock = SRWLOCK_INIT;
static FILE *warm_file;
static u64 warm_seen[WARM_RECORDS * 4];   /* (the records listed, by their hashes: none twice) */
static u32 warm_nseen, warm_dropped;     /* (dropped: there was no room for them) */
static WarmRecord *warm_records;          /* (the list as read at the start) */
static u32 warm_nrecords;
static u32 ship_sum;   /* (the shipped list's: ready_head) */
static int warm_listing = -1;

static int warm_list_on(void) { return warm_listing > 0; }

/* (1: the record is new, and now seen; warm_list_lock held, or no other thread yet) */
static int warm_see(const WarmRecord *r) {
    const u8 *p = (const u8 *)r;
    u64 h = 1469598103934665603ull;
    for (size_t i = 0; i < sizeof *r; i++) h = (h ^ p[i]) * 1099511628211ull;
    if (!h) h = 1;
    u32 slots = sizeof warm_seen / sizeof *warm_seen;
    for (u32 at = (u32)(h >> 20) & (slots - 1);; at = (at + 1) & (slots - 1)) {
        if (warm_seen[at] == h) return 0;
        if (!warm_seen[at]) {
            if (warm_nseen >= WARM_RECORDS) {   /* (the list is full) */
                if (warm_dropped++ < 64)
                    fprintf(stderr, "[vulkan] load all: THE LIST IS FULL (%u), dropped and made in play: %s vs %016llx ps %016llx (sum %08x)\n", WARM_RECORDS,
                            r->kind == 1 ? "pipeline" : "compute program", (unsigned long long)r->vs.hash,
                            (unsigned long long)(r->kind == 1 && r->ps.stage != ~0u ? r->ps.hash : 0), r->sum);
                return 0;
            }
            warm_seen[at] = h;
            warm_nseen++;
            return 1;
        }
    }
}

/* (1: the record was listed - read at the start, or added since; the hash as warm_see's) */
static int warm_listed(const WarmRecord *r) {
    const u8 *p = (const u8 *)r;
    u64 h = 1469598103934665603ull;
    for (size_t i = 0; i < sizeof *r; i++) h = (h ^ p[i]) * 1099511628211ull;
    if (!h) h = 1;
    u32 slots = sizeof warm_seen / sizeof *warm_seen;
    int found = 0;
    AcquireSRWLockShared(&warm_list_lock);
    for (u32 at = (u32)(h >> 20) & (slots - 1); warm_seen[at]; at = (at + 1) & (slots - 1))
        if (warm_seen[at] == h) { found = 1; break; }
    ReleaseSRWLockShared(&warm_list_lock);
    return found;
}
/* The draw state in short, for a tester's list of what was missing (perf_pipe_made): numbers in hex, groups split by commas:
 * topology.restart.fill.cull.front , depth test.write.compare , stencil (0, or 1 and both faces' four) , depth format.colour formats ,
 * then each colour target's blend state (as PipeKey has it; nothing: the same as the target's before). */
static void pipe_state_text(const PipeKey *k, char *out, size_t cap) {
    char g[96];
    size_t n = (size_t)snprintf(out, cap, "%x.%x.%x.%x.%x,%x.%x.%x,%x", k->topo, k->restart, k->fill, k->cull, k->front, k->depth_test, k->depth_write, k->depth_func, k->stencil_test);
    if (k->stencil_test) for (int i = 0; i < 8; i++) n += (size_t)snprintf(out + n, cap - n, ".%x", (i < 4 ? k->sfront : k->sback - 4)[i]);
    if (n >= cap) n = cap - 1;
    n += (size_t)snprintf(out + n, cap - n, ",%x", (u32)k->depth);
    for (u32 i = 0; i < k->ncolor && i < 8; i++) n += (size_t)snprintf(out + n, cap - n, ".%x", (u32)k->color[i]), n = n < cap ? n : cap - 1;
    for (u32 i = 0; i < k->ncolor && i < 8; i++) {
        const u32 *b = k->blend[i];
        int m = i && !memcmp(b, k->blend[i - 1], sizeof k->blend[i]) ? snprintf(g, sizeof g, ",")
                : snprintf(g, sizeof g, ",%x.%x.%x.%x.%x.%x.%x.%x", b[0], b[1], b[2], b[3], b[4], b[5], b[6], b[7]);
        if (n + (size_t)m >= cap) break;   /* (whole groups alone) */
        memcpy(out + n, g, (size_t)m + 1);
        n += (size_t)m;
    }
}
static void make_note_pipe(const Pipe *e, int made, double ms) {
    vk_play_wait_ms += ms;
    { void perf_shader_wait(double ms); perf_shader_wait(ms); }   /* (debug_perf_session.c) */
    int listed = -1;
    u32 sum = 0;
    if (made) {
        vk_stat_play_pipes++;
        if (e->listable) {
            WarmRecord r;
            memset(&r, 0, sizeof r);
            r.kind = 1; r.vs = e->wvs; r.ps = e->wps;
            memcpy(&r.key, &e->key, sizeof r.key);
            r.key.vs = r.key.ps = VK_NULL_HANDLE;
            r.sum = sum = desc_hash(&r.vs, sizeof r - offsetof(WarmRecord, vs));
            listed = warm_listed(&r);
            if (listed) vk_stat_play_pipes_listed++;
        }
    }
    if (perf_pipes_on()) {   /* (a pre-release's: the fight's line names it) */
        char state[161];
        pipe_state_text(&e->key, state, sizeof state);
        perf_pipe_made(&(PerfPipe){made && e->listable ? sum : pipe_sum(e), e->wvs.vs_outputs, e->wvs.hash, e->wps.hash, !made || listed > 0, ms, state});
    }
    if (!make_log_left()) return;
    /* (sum: the record's checksum, as the groups file names it, so a log says which group the pipeline was in) */
    fprintf(stderr, "[vulkan] made in play: pipeline %08x vs %016llx ps %016llx waited %.1f ms (%s; %s) sum %08x at %.2f s\n",
            desc_hash(&e->key, sizeof e->key), (unsigned long long)e->wvs.hash, (unsigned long long)e->wps.hash, ms,
            !made ? "warm, being made" : listed < 0 ? "not listable" : listed ? "LISTED" : "not listed",
            e->state == 1 ? "ready" : e->state == 2 ? "failed" : "not ready: draw skipped", sum, rt_now_ns() / 1e9);
}

/* The pipeline's record sum, as make_note_pipe prints it (the warm list's checksum: the groups file names records by it):
 * its programs' keys and its state, the per-process module handles left out. Only a pipeline whose programs are known
 * (glslang's, or the warm list's) has one that is the same from one start to the next. */
static u32 pipe_sum(const Pipe *e) {
    WarmRecord r;
    memset(&r, 0, sizeof r);
    r.kind = 1; r.vs = e->wvs; r.ps = e->wps;
    memcpy(&r.key, &e->key, sizeof r.key);
    r.key.vs = r.key.ps = VK_NULL_HANDLE;
    return desc_hash(&r.vs, sizeof r - offsetof(WarmRecord, vs));
}

static void warm_list_add(WarmRecord *r) {
    r->sum = desc_hash(&r->vs, sizeof *r - offsetof(WarmRecord, vs));
    AcquireSRWLockExclusive(&warm_list_lock);
    if (warm_file && warm_see(r)) {
        fwrite(r, sizeof *r, 1, warm_file);
        fflush(warm_file);
    }
    ReleaseSRWLockExclusive(&warm_list_lock);
}
static void warm_list_pipe(const Pipe *e) {
    WarmRecord r;
    memset(&r, 0, sizeof r);
    r.kind = 1;
    r.vs = e->wvs;
    r.ps = e->wps;
    memcpy(&r.key, &e->key, sizeof r.key);
    r.key.vs = r.key.ps = VK_NULL_HANDLE;
    warm_list_add(&r);
}
static void warm_list_compute(const WarmKey *k) {
    if (!warm_list_on()) return;
    WarmRecord r;
    memset(&r, 0, sizeof r);
    r.kind = 2;
    r.vs = *k;
    r.ps.stage = ~0u;
    warm_list_add(&r);
}

static int warm_record_ok(const WarmRecord *r) {
    if (r->sum != desc_hash(&r->vs, sizeof *r - offsetof(WarmRecord, vs))) return 0;
    if (r->kind == 2) return r->vs.stage == SHADER_COMPUTE;
    return r->kind == 1 && r->vs.stage == SHADER_VERTEX && (r->ps.stage == SHADER_PIXEL || r->ps.stage == ~0u) && r->key.ncolor <= 8;
}

static void warm_shader_put(const WarmKey *k) {
    for (u32 h = desc_hash(k, sizeof *k) & (warm_shader_slots - 1);; h = (h + 1) & (warm_shader_slots - 1)) {
        WarmShader *w = &warm_shaders[h];
        if (w->used && !memcmp(&w->k, k, sizeof *k)) return;
        if (!w->used) { w->k = *k; w->used = 1; return; }
    }
}

/* Whether a list's records are this build's: their layout alone. They name the game's own programs and pipeline states, not
 * SPIR-V, so another translator or ssbu_glslang.dll makes its files again but keeps the lists, the card's and the shipped one
 * (before, a new library left every pipeline to its first draw until new lists were played together). */
static int warm_head_fits(const void *list, const WarmHeader *head) {
    WarmHeader h;
    memcpy(&h, list, sizeof h);
    h.spv_version = head->spv_version;
    h.library = head->library;
    return !memcmp(&h, head, sizeof h);
}

/* The list read (its good records, once each: warm_records, and the table of their programs), the file put
 * right if it was not, and opened for more. */
static void warm_list_open(void) {
    warm_listing = 0;
    if (!use_glslang()) return;
    char path[1100];
    snprintf(path, sizeof path, "%s/vulkan_%04x_%04x.warm", cache_dir(), limits_vendor, limits_device);
    WarmHeader head = {"OSVKWRM", sizeof(WarmRecord), sizeof(PipeKey), spv_version(), spirv_glslang_version(), WARM_LIST_VERSION, 0};
    size_t size = 0;
    u8 *data = read_file(path, &size);
    int recovered_header = 0;
    /* Older builds appended records without a header: recover only complete, checksummed lists. */
    if (data && size && size % sizeof(WarmRecord) == 0 && memcmp(data, head.magic, sizeof head.magic)) {
        size_t count = size / sizeof(WarmRecord), valid = 0;
        WarmRecord *records = (WarmRecord *)(void *)data;
        while (valid < count && warm_record_ok(&records[valid])) valid++;
        if (valid == count) {
            char backup[1200];
            snprintf(backup, sizeof backup, "%s.headerless.bak", path);
            FILE *saved = fopen(backup, "wbx");
            int backed_up = saved && fwrite(data, 1, size, saved) == size;
            if (saved && fclose(saved)) backed_up = 0;
            if (!saved) {   /* (a backup from an earlier start whose rewrite failed: the original is kept there already) */
                FILE *old = fopen(backup, "rb");
                if (old) { backed_up = 1; fclose(old); }
            }
            if (!backed_up) {
                fprintf(stderr, "[vulkan] warm list: cannot back up headerless list; left unchanged\n");
                free(data);
                return;
            }
            u8 *recovered = malloc(sizeof head + size);
            if (!recovered) { free(data); return; }
            memcpy(recovered, &head, sizeof head);
            memcpy(recovered + sizeof head, data, size);
            free(data);
            data = recovered;
            size += sizeof head;
            recovered_header = 1;
            fprintf(stderr, "[vulkan] warm list: recovered %zu headerless records (backup: %s)\n", count, backup);
        }
    }
    /* The shipped list (beside the exe or media/: the pipelines of normal play, from runs over every stage and fighter)
     * is read every start and joined to this card's list: a card's list that was started again or cut short (a start
     * closed during the shader loading, tests) left most pipelines to their first draw - the owner's play.log 2026-11-11:
     * 643 listed, every other pipeline made during play. Records both lists have are warmed once (warm_see). */
    char shipped[MAX_PATH + 64] = "";
    DWORD k = GetModuleFileNameA(NULL, shipped, MAX_PATH);
    char *slash = k && k < MAX_PATH ? strrchr(shipped, DIR_SEP) : NULL;
    size_t ship_size = 0;
    u8 *ship = NULL;
    if (slash) { strcpy(slash + 1, "vulkan_pipelines.warm"); ship = read_file(shipped, &ship_size); }
    if (!ship) ship = read_file("media/vulkan_pipelines.warm", &ship_size);
    /* (made on NVIDIA under one translator: its records serve every card and translator, #353 - taken with this start's header) */
    if (ship && (ship_size < sizeof head || !warm_head_fits(ship, &head))) { free(ship); ship = NULL; }
    if (ship) { ship_sum = desc_hash(ship + sizeof head, ship_size - sizeof head); memcpy(ship, &head, sizeof head); }
    perf_pipe_list(ship_sum);   /* (the fights' lines say how many pipelines each made) */
    int renamed = 0;
    if (data && size >= sizeof head && memcmp(data, &head, sizeof head) && warm_head_fits(data, &head)) {
        memcpy(data, &head, sizeof head);   /* (another translator's: written again below, under this one's header) */
        renamed = 1;
    }
    int joined = 0, fresh = 0;
    if (ship) {
        if (data && size >= sizeof head && !memcmp(data, &head, sizeof head)) {
            size_t extra = (ship_size - sizeof head) / sizeof(WarmRecord) * sizeof(WarmRecord);
            size_t mine = (size - sizeof head) / sizeof(WarmRecord) * sizeof(WarmRecord);
            u8 *both = malloc(sizeof head + mine + extra);
            if (both) {
                memcpy(both, data, sizeof head + mine);
                memcpy(both + sizeof head + mine, ship + sizeof head, extra);
                free(data);
                data = both;
                size = sizeof head + mine + extra;
                joined = 1;
            }
            free(ship);
        } else {
            free(data);
            data = ship;
            size = ship_size;
            joined = 1;
            fresh = 1;   /* (no list of this card's yet, or not one of this translator: written below, header first) */
            fprintf(stderr, "[vulkan] warm start: the shipped list of pipelines, %u records (none for this card yet)\n", (u32)((size - sizeof head) / sizeof(WarmRecord)));
        }
    }
    int rewrite = !data || joined || recovered_header || renamed;
    u32 n = 0;
    if (data && (size < sizeof head || memcmp(data, &head, sizeof head))) { size = 0; rewrite = 1; }
    else if (data) {
        u32 listed = (u32)((size - sizeof head) / sizeof(WarmRecord));
        rewrite |= (size - sizeof head) % sizeof(WarmRecord) != 0;
        WarmRecord *rec = (WarmRecord *)(void *)(data + sizeof head);   /* (malloc's alignment, and a header of 32 bytes) */
        for (u32 i = 0; i < listed; i++)
            if (warm_record_ok(&rec[i]) && warm_see(&rec[i])) rec[n++] = rec[i];
            else rewrite = 1;
        if (joined && n != listed) rewrite = 1;   /* (the card's list written again with the shipped records it lacked) */
        warm_records = rec;
        warm_nrecords = n;
    }
    if (rewrite) {
        size_t bytes = sizeof head + (size_t)n * sizeof(WarmRecord);
        u8 *out = malloc(bytes);
        if (out) {
            memcpy(out, &head, sizeof head);
            if (n) memcpy(out + sizeof head, warm_records, (size_t)n * sizeof(WarmRecord));
            write_file(path, out, bytes);
            free(out);
        }
    }
    if (!n) { free(data); warm_records = NULL; }
    warm_file = fopen(path, "ab");
    /* (an empty file - the write above failed: disk full, the file held - gets its header before any record) */
    if (warm_file && !fseek(warm_file, 0, SEEK_END) && ftell(warm_file) == 0) { fwrite(&head, sizeof head, 1, warm_file); fflush(warm_file); }
    warm_listing = warm_file != NULL;
    if (!n) return;
    /* the programs the records name */
    u32 slots = 64;
    while (slots < n * 4) slots *= 2;   /* (two programs a record at most) */
    warm_shaders = calloc(slots, sizeof *warm_shaders);
    if (!warm_shaders) { warm_nrecords = 0; return; }
    warm_shader_slots = slots;
    for (u32 i = 0; i < n; i++) {
        warm_shader_put(&warm_records[i].vs);
        if (warm_records[i].ps.stage != ~0u) warm_shader_put(&warm_records[i].ps);
    }
}

/* ---- the warm start's groups --------------------------------------------------------------------------
 * "vulkan_pipelines.groups" (beside the exe, or media/; written by tools/dev/pipeline_sweep.py groups and assign) says
 * what each shipped record is first needed for, by its checksum (WarmRecord.sum), a line per group (lines may repeat,
 * and a record may be in several groups: a costume's pipeline found in a four-fighter match is in each of their groups):
 *   boot <sum> ...                        the title screen and the menus: made before the game's first frame
 *   common <sum> ...                      any fight (its interface, items, the effects every fighter has)
 *   fighter <ui_chara hash40> <sum> ...   that fighter's
 *   stage <ui_stage hash40> <sum> ...     that stage's
 *   maybe <ui_chara hash40> <sum> ...     perhaps that fighter's (a sweep's four-fighter match drew it first): made right
 *                                         after a match's groups and common, and not waited for (the match would wait for
 *                                         the other three fighters' too)
 *   pair <ui_stage hash40> <ui_chara hash40, or 0> <sum> ...   made only when that stage (with that fighter) is played
 *                                         or picked: Fountain of Dreams' water draws each fighter again, 3,348
 *                                         pipelines no other stage needs (#395), not made behind the menus for everyone.
 *                                         (with a fighter: probable, not waited for, as a maybe group)
 *   any <sum> ...                         any match may draw it (items, assists: seen without the fighter or stage whose
 *                                         group has it): made before the records in no group
 * Records in no group (a card's own, what the runs that wrote the file did not draw: 5,662 of the 13,663 in the first
 * file, many of them drawn in the four-player matches of the sweep) are the rest: any match may need them.
 * Compute programs (kind 2): the driver takes up to 5 s of a processor for one, and a launch of one that is not ready is
 * waited for by the drawing thread, up to 250 ms, and then left out until it is (find_shader_new). So those in any group are
 * in the common one too, whoever they were first seen with; a match does not wait long for them alone (vk_match_wait). Those
 * in no group (the bosses', Togepi's: the sweeps drew none of them) are made last of all, and no match waits for
 * them. The first frame
 * waits for the boot group alone; the other groups are made behind the menus, in this order: a match being set up first
 * (the player records' fighters and the stage, and their pairs: gfx_match_want, hle_fight_test.c), then common, then the
 * likely ones (the fighters and stages this PC's players picked most, warm_picks; a stage as the stage screen picks it:
 * gfx_warm_hint; those picked before come after the rest), then the rest, then every other fighter's and stage's. The match,
 * before it loads, waits for its groups and common (gfx_match_wait; for the rest MATCH_WAIT_ANY_S at most: #428). So the first start shows its title in seconds and still makes
 * no pipeline of its fighters or stage during a fight. While a fight is on, only a match's groups are made (no CPU
 * taken from the game). Without the file every record is in the boot group: the first frame waits for them all, as before. */
#define WARM_HINT 0x1000000   /* (likely: a select screen's choice, above any count of picks) */
enum { WG_BOOT, WG_COMMON, WG_FIGHTER, WG_STAGE, WG_REST, WG_PAIR, WG_MAYBE, WG_LAST };
typedef struct WarmGroup {
    u64 key, key2;   /* (the fighter's or stage's hash40; a pair's stage and fighter, 0 for the stage alone) */
    u32 kind, n, cap;
    u32 ncompute;    /* (how many of its records are compute programs: the first ones) */
    u32 *idx;
    volatile LONG next, done;
    volatile LONG wanted;           /* (the want sequence number of the match that wants it; 0: none) */
    volatile LONG likely;           /* (> 0: made after common, the highest first: picks, the stage screen's choice) */
    volatile LONG want_a, want_b;   /* (a pair's: the sequence numbers its stage and its fighter were wanted with) */
} WarmGroup;
static WarmGroup *warm_groups;   /* [0] boot, [1] common, the fighters', the stages' and the pairs in the file's order, the rest */
static u32 warm_ngroups, warm_grouped;
static volatile LONG warm_want_seq, warm_match_seq;   /* (the newest match's groups have wanted >= warm_match_seq) */
static volatile LONG *warm_taken;   /* (per record: one in several groups is made by the first thread that takes it) */
/* ... 0 not made yet, 1 being made, 2 made and kept, 3 made and given back (in the driver's cache on the disk), 4 asked for
 * again (warm_again), 5 as 3, by what an earlier start noted (warm_noted), 6 passed over (suspects_open), 7 left out (no
 * room), 8 the same as a program's file is missing: made when a draw asks for it, and not noted as made; 9 the driver refused it (one that
 * would have been given back); SUSPECT: made last, alone (suspects_make). */
#define SUSPECT 10
#define LEFT_OUT 11   /* (not for this card, arc_out: not made, and nothing is missing) */
static Pipe **warm_pipe;            /* (per record: its pipeline, while one is kept) */
static volatile LONG warm_match_prev;   /* (as warm_match_seq, the match before) */
static int warm_first_only;   /* (SSBU_VK_WARM_FIRST: [0] and [1] alone) */
static void warm_picks_read(void);

/* The records asked for again: given back once, and now a match's or under a select screen's cursor. Each is in the ring once at
 * most (its warm_taken is 4). */
#define AGAIN_KEEP 0x80000000u
static u32 *again_buf, again_head, again_n;
static SRWLOCK again_lock = SRWLOCK_INIT;
static volatile LONG again_left;   /* (asked for and not made yet) */
static void again_put(u32 i) {
    AcquireSRWLockExclusive(&again_lock);
    again_buf[(again_head + again_n++) % warm_nrecords] = i;
    ReleaseSRWLockExclusive(&again_lock);
}
static int again_take(u32 *i) {
    if (!again_left) return 0;
    int got = 0;
    AcquireSRWLockExclusive(&again_lock);
    if (again_n) { *i = again_buf[again_head]; again_head = (again_head + 1) % warm_nrecords; again_n--; got = 1; }
    ReleaseSRWLockExclusive(&again_lock);
    return got;
}
/* keep: the group is a match's, all that was given back is made again and kept. Else only what this start has not seen
 * in the driver's cache itself (a cache emptied since: made now, not while the match waits). */
static u32 warm_again(const WarmGroup *g, int keep) {
    u32 n = 0;
    for (u32 k = 0; k < g->n; k++) {
        u32 i = g->idx[k];
        LONG t = warm_taken[i];
        if ((t != 5 && !(keep && t == 3)) || InterlockedCompareExchange(&warm_taken[i], 4, t) != t) continue;
        InterlockedIncrement(&again_left);
        again_put(i | (keep ? AGAIN_KEEP : 0));
        n++;
    }
    return n;
}

/* (warm_noted) A few of the noted ones are made at the start: the driver's cache may have been emptied since. Most of them
 * compiled anew: the note is wrong, and every noted one is made again behind the menus. */
#define PROBES 8
static volatile LONG probe_left, probe_slow, redo_next = 0x40000000;
#define REST_LACK_MAX 100
static volatile LONG rest_known;      /* (rest_outside: the pass has been through - its note was read, and the probe agrees) */
static volatile LONG match_waiting;   /* (match_pipelines_wait is at it) */
static void noted_probe(void) {
    if (pipe_make_ns > 20000000) InterlockedIncrement(&probe_slow);
    if (InterlockedDecrement(&probe_left) || probe_slow * 2 < PROBES) return;
    if (rest_outside()) {
        InterlockedExchange(&rest_known, 0);
        fprintf(stderr, "[vulkan] warm start: the driver's cache does not have them any more: each made again for its match\n");
        return;
    }
    u32 n = 0;
    for (u32 i = 0; i < warm_nrecords; i++) n += InterlockedCompareExchange(&warm_taken[i], 0, 5) == 5;
    fprintf(stderr, "[vulkan] warm start: the driver's cache does not have them any more: %u made again behind the menus\n", n);
    InterlockedExchange(&redo_next, 0);
}
static u32 warm_group_add(u32 kind, u64 key, u64 key2) {
    for (u32 g = 0; g < warm_ngroups; g++)
        if (warm_groups[g].kind == kind && warm_groups[g].key == key && warm_groups[g].key2 == key2) return g;
    WarmGroup *n = realloc(warm_groups, sizeof *n * (warm_ngroups + 1));
    if (!n) return WG_COMMON;
    warm_groups = n;
    memset(&warm_groups[warm_ngroups], 0, sizeof *warm_groups);
    warm_groups[warm_ngroups].kind = kind;
    warm_groups[warm_ngroups].key = key;
    warm_groups[warm_ngroups].key2 = key2;
    return warm_ngroups++;
}

/* A group the warm threads take records from: one with records left; a pair only once its stage is played or picked. */
/* A group the match does not wait for: a fighter's "maybe" one, and a stage pair's with a fighter (Fountain of Dreams' water
 * drawing each fighter again: 474 records for Mario alone, attributed by the sweep's four-fighter matches; waited for, a
 * first Fountain match waited 18.0 s instead of 8.4 s on a 32-thread PC and reached the 30 s limit on a slower start).
 * Made right after the match's groups and common, not during a fight; the stage's own pair (fighter 0) is waited for. */
static int warm_group_probable(const WarmGroup *g) {
    return g->kind == WG_MAYBE || (g->kind == WG_PAIR && g->key2);
}

static int warm_group_open(const WarmGroup *g) {
    return g->next < (LONG)g->n && (g->kind != WG_PAIR || g->wanted || g->likely);
}

/* May this process make this group's now? (rest_outside: the menus', any fight's, a choice's and this match's; those in no
 * group, which any match may draw, while a match waits, or when the driver has them already) */
static int warm_group_here(const WarmGroup *g) {
    if (!rest_outside() || g->kind == WG_BOOT || g->kind == WG_COMMON || g->likely >= WARM_HINT) return 1;
    if (g->kind == WG_REST) return rest_known || match_waiting;
    return g->wanted && g->wanted >= warm_match_seq;
}

typedef struct SumGroup { u32 sum, group; } SumGroup;
static int sum_group_order(const void *a, const void *b) {
    const SumGroup *x = a, *y = b;
    if (x->sum != y->sum) return x->sum < y->sum ? -1 : 1;
    return x->group < y->group ? -1 : x->group > y->group;
}

static void warm_groups_open(void) {
    warm_groups = calloc(2, sizeof *warm_groups);
    if (!warm_groups) return;
    warm_ngroups = 2;
    warm_groups[WG_BOOT].kind = WG_BOOT;
    warm_groups[WG_COMMON].kind = WG_COMMON;
    char path[MAX_PATH + 64] = "";
    size_t size = 0;
    char *text = NULL;
    DWORD k = GetModuleFileNameA(NULL, path, MAX_PATH);
    char *slash = k && k < MAX_PATH ? strrchr(path, DIR_SEP) : NULL;
    if (slash) { strcpy(slash + 1, "vulkan_pipelines.groups"); text = (char *)read_file(path, &size); }
    if (!text) { snprintf(path, sizeof path, "media/vulkan_pipelines.groups"); text = (char *)read_file(path, &size); }
    const char *off = getenv("SSBU_VK_WARM_GROUPS");
    if (text && ((load_all() && !load_safe) || (off && *off == '0'))) { free(text); text = NULL; }   /* (all in the one group the first frame waits for) */
    if (text) {   /* (a NUL after it: read_file's has none) */
        char *t = realloc(text, size + 1);
        if (t) { text = t; text[size] = 0; }
        else { free(text); text = NULL; }
    }
    /* the (sum, group) pairs, sorted by sum: a record's groups are a run of them */
    SumGroup *sg = NULL;
    size_t nsg = 0, capsg = 0;
    int have = text != NULL;
    if (text) {
        char *end = text + size, *p = text;
        u32 group = WG_BOOT;
        while (p < end && have) {
            char *line = p;
            while (p < end && *p != '\n') p++;
            char *eol = p;
            if (p < end) p++;
            if (eol > line && eol[-1] == '\r') eol--;
            *eol = 0;
            if (*line == '#' || !*line) continue;
            char *t = strtok(line, " \t");
            if (!t) continue;
            if (!strcmp(t, "boot")) group = WG_BOOT;
            else if (!strcmp(t, "common")) group = WG_COMMON;
            else if (!strcmp(t, "any")) group = warm_group_add(WG_REST, 1, 0);   /* (a group before that of the records in none: taken first) */
            else if (!strcmp(t, "fighter") || !strcmp(t, "stage") || !strcmp(t, "maybe")) {
                char *k2 = strtok(NULL, " \t");
                if (!k2) continue;
                group = warm_group_add(t[0] == 'f' ? WG_FIGHTER : t[0] == 's' ? WG_STAGE : WG_MAYBE, strtoull(k2, NULL, 16), 0);
            } else if (!strcmp(t, "pair")) {
                char *ks = strtok(NULL, " \t"), *kf = ks ? strtok(NULL, " \t") : NULL;
                if (!kf) continue;
                group = warm_group_add(WG_PAIR, strtoull(ks, NULL, 16), strtoull(kf, NULL, 16));
            } else continue;   /* (a kind of line this build does not know) */
            for (char *s; (s = strtok(NULL, " \t")) != NULL;) {
                u32 sum = (u32)strtoul(s, NULL, 16);
                if (!sum) continue;
                if (nsg == capsg) {
                    SumGroup *more = realloc(sg, sizeof *sg * (capsg = capsg * 2 + 4096));
                    if (!more) { have = 0; break; }
                    sg = more;
                }
                sg[nsg].sum = sum;
                sg[nsg++].group = group;
            }
        }
    }
    free(text);
    if (have && nsg) qsort(sg, nsg, sizeof *sg, sum_group_order);
    u32 rest = have ? warm_group_add(WG_REST, 0, 0) : WG_BOOT;   /* (no file: everything in the boot group) */
    u32 last = have ? warm_group_add(WG_LAST, 0, 0) : WG_BOOT;   /* (the newest group: warm_next comes to it after every other) */
    warm_taken = calloc(warm_nrecords ? warm_nrecords : 1, sizeof *warm_taken);
    warm_pipe = calloc(warm_nrecords ? warm_nrecords : 1, sizeof *warm_pipe);
    again_buf = calloc(warm_nrecords ? warm_nrecords : 1, sizeof *again_buf);
    if (!warm_taken || !warm_pipe || !again_buf) { warm_ngroups = 0; free(sg); free(warm_groups); warm_groups = NULL; return; }
    /* each record's run of pairs, twice: the groups' sizes, then their records */
    for (int pass = 0; pass < 2; pass++) {
        for (u32 i = 0; i < warm_nrecords; i++) {
            u32 sum = warm_records[i].sum;
            size_t lo = 0, hi = have ? nsg : 0;
            while (lo < hi) {   /* (the first pair of this sum) */
                size_t mid = lo + (hi - lo) / 2;
                if (sg[mid].sum < sum) lo = mid + 1;
                else hi = mid;
            }
            int any = 0;
            if (warm_records[i].kind == 2 && have && sum && lo < nsg && sg[lo].sum == sum) {   /* (a compute program: see above) */
                WarmGroup *g = &warm_groups[WG_COMMON];
                if (!pass) g->n++;
                else if (g->n < g->cap) g->idx[g->n++] = i;
                any = 1;
            }
            for (size_t j = lo; have && sum && j < nsg && sg[j].sum == sum; j++) {
                if (j > lo && sg[j].group == sg[j - 1].group) continue;   /* (a line repeated) */
                if (warm_records[i].kind == 2 && sg[j].group == WG_COMMON) continue;   /* (there already) */
                WarmGroup *g = &warm_groups[sg[j].group];
                if (!pass) g->n++;
                else if (g->n < g->cap) g->idx[g->n++] = i;
                any = 1;
            }
            if (!any) {
                WarmGroup *g = &warm_groups[warm_records[i].kind == 2 ? last : rest];
                if (!pass) g->n++;
                else if (g->n < g->cap) g->idx[g->n++] = i;
            } else if (!pass) warm_grouped++;
        }
        if (!pass)
            for (u32 g = 0; g < warm_ngroups; g++) {
                warm_groups[g].idx = malloc(sizeof(u32) * (warm_groups[g].n ? warm_groups[g].n : 1));
                warm_groups[g].cap = warm_groups[g].idx ? warm_groups[g].n : 0;   /* (no memory: an empty group) */
                warm_groups[g].n = 0;   /* (counted again as they are put in) */
            }
    }
    free(sg);
    if (load_safe && !have) warm_groups[WG_BOOT].n = 0;   /* (nothing says which are the menus': none, not all) */
    /* (each group's compute programs first, else its last seconds are one thread's: vk_match_wait counts them at the front) */
    for (u32 g = 0; g < warm_ngroups; g++) {
        WarmGroup *w = &warm_groups[g];
        for (u32 k = 0; k < w->n; k++) {
            u32 i = w->idx[k];
            if (warm_records[i].kind != 2) continue;
            memmove(w->idx + w->ncompute + 1, w->idx + w->ncompute, (k - w->ncompute) * sizeof *w->idx);
            w->idx[w->ncompute++] = i;
        }
    }
    const char *only = getenv("SSBU_VK_WARM_ONLY"), *first = getenv("SSBU_VK_WARM_FIRST");
    if (rest != WG_BOOT && only && *only == '1' && first && (*first == '1' || *first == '2')) {   /* (vk_warm_only_run: these two groups and no more) */
        warm_first_only = 1;
        for (u32 g = *first == '2' ? 1 : 2; g < warm_ngroups; g++)
            if (*first == '2' || warm_groups[g].kind != WG_REST) warm_groups[g].n = 0;   /* (2: the menus' alone) */
    }
    if (rest != WG_BOOT) {
        u32 nf = 0, ns = 0, np = 0, pr = 0, fr = 0, sr = 0, mr = 0;
        for (u32 g = 2; g < warm_ngroups; g++) {
            const WarmGroup *w = &warm_groups[g];
            if (w->kind == WG_FIGHTER) { nf++; fr += w->n; }
            if (w->kind == WG_STAGE) { ns++; sr += w->n; }
            if (w->kind == WG_MAYBE) mr += w->n;
            if (w->kind == WG_PAIR) { np++; pr += w->n; }
        }
        fprintf(stderr, "[vulkan] warm start: %u of %u records in groups (%s): %u for the menus first, %u for any fight, %u fighters' (%u, and %u "
                "perhaps theirs), %u stages' (%u), %u stage pairs (%u, made only when their stage is played or picked); %u in no group, made after them, and %u compute programs, last\n",
                warm_grouped, warm_nrecords, path, warm_groups[WG_BOOT].n, warm_groups[WG_COMMON].n, nf, fr, mr, ns, sr, np, pr, warm_groups[rest].n, warm_groups[last].n);
    }
    warm_picks_read();
}

/* ---- the warm start: the list's pipelines made before the game asks for them ------------------------------- */
/* The warm threads take the records group by group (above: the boot group first, a match's groups as soon as it is
 * set up, ...), each group in the order the game first used its records: each loads its programs' SPIR-V files into
 * the warm table (a program once), makes a compute program's pipeline with it, and makes the record's pipeline, put
 * among the game's (pipes) for the draw that asks for it. The driver has most of them in its pipeline cache; what it
 * has not, it compiles here instead of during play. One thread for each processor but two while something waits for
 * them (the first frame, a match being set up), a quarter of them behind the menus, none while a fight is on; below
 * the makers' priority, which the game waits for. Each pipeline holds driver memory in this process: the warm start
 * stops once the process has grown by SSBU_SHADER_PREWARM_MB (Direct3D 11's prewarm budget: a third of the PC's
 * memory by default; 0: no limit) - the rest are made at first use, as before. */
static volatile LONG warm_running, warm_stopped, warm_left, warm_ndone, warm_urgent;
static volatile LONG warm_left_file, warm_left_budget, warm_left_full, warm_left_busy, warm_found;
static u32 warm_threads_all, warm_threads_bg, warm_threads_pick;   /* (pick: while a fighter or stage under the cursor has pipelines left) */
static u32 warm_threads_wait;   /* those that work while something waits for the list: all, or (Linux) after the first frame every processor but two */
/* What stays in memory (100-140 KB a pipeline on AMD): the menus' and any fight's, and those of the match being set up and
 * the one before it, WARM_KEEP at most. Every other one is made, so the driver has it in its cache on the disk, and given
 * back: made again from there it takes a fraction of a millisecond (RX 6800 XT: 300 in 20 ms), so a match's are there
 * within its loading. As a match loads the threads finish the one they are at and park until it is over (warm_parked),
 * but for that match's own; at that point the older matches' go (warm_evict) and the pipeline cache is let go
 * (memory_cleanup_start). SSBU_VK_WARM_KEEP=<n>; all: every one is kept, up to the memory budget, as before. A card whose
 * driver's compiler crashed (warm_capped) keeps to that. */
#define WARM_KEEP 6000
/* The records in no group are kept too, while there is room left for a match's own: the sweep first drew each in two matches
 * with nothing in common, so any match draws one now and then (items, assists). Not kept and made last, a first match straight
 * after an install left out the draws of some 40 of them. */
#define WARM_KEEP_REST (warm_keep_max > 2400 ? warm_keep_max - 1200 : warm_keep_max / 2)
/* SSBU_SHADER_BACKGROUND=0: all of this off, as before - every pipeline kept, up to the memory budget; no thread more for a select
 * screen's choice (nor is it told, hle_fight_test.c), no wait for a match's "perhaps" ones. */
static int warm_background(void) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_SHADER_BACKGROUND"); on = !(e && *e == '0'); }
    return on;
}
static int warm_give_back;
static u32 warm_keep_max;
static volatile LONG warm_kept, warm_given;
static volatile LONG warm_busy;      /* (threads making one right now) */
static volatile LONG warm_parked;    /* (1: from a match's loading to its end; 2: a networked match is being set up, before that) */
static volatile LONG evict_asked;
static u64 warm_budget, warm_bytes0, warm_t0;
int game_fight_on(void);   /* hle_fight_test.c: a fight is on (its ready-go flag) */
/* A match under way: from its set-up (a networked one's from before the games agree on it: vk_match_setup) until a second after
 * its fight's scene has been left, or ten seconds after its fight when the scene stays (the results; a tie goes on with a sudden
 * death some 200 frames after its fight's end, in the same scene and with no new set-up: hle_rb_core.c), or, when no fight comes, three
 * minutes after its set-up or its loading: a slow PC's has taken more than one. However it ends - a connection lost, an error - it is
 * over by then. */
#define MATCH_NONE_MS 180000
#define MATCH_AFTER_FRAMES 600
static volatile LONG match_on, match_new, match_no_fight;
/* A networked match the games did not agree on (vk_match_refused) goes on with the game's own netcode, or never comes: the other game is
 * gone. Then this one has sent it nothing for 15 s (net_match_now: hle_net.c's peers are those it sends to; it stops once the game gives
 * the other up), and once that has lasted another 15 s the match is over. */
#define MATCH_GONE_MS 15000
static volatile LONG match_net, match_refused;
static volatile LONG64 match_since;
/* No save of the pipeline cache from a match's set-up until it is over, the close apart (pipeline_cache_tick, pipeline_cache_save): on
 * a slow disk one took 2-12 s, inside a match's loading. SSBU_VK_SAVE_MATCH=0: only not in its fight, as before. */
static int match_no_save(void) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_VK_SAVE_MATCH"); on = !(e && *e == '0'); }
    return on && match_on;
}
static int match_under_way(void) { return match_on; }   /* (from its set-up until it is over) */
static void match_begin(const char *what) {   /* (the game's thread) */
    InterlockedExchange64(&match_since, (LONG64)GetTickCount64());
    InterlockedExchange(&match_new, 1);
    if (!InterlockedExchange(&match_on, 1)) fprintf(stderr, "[vulkan] match under way: %s at %.1f s\n", what, rt_now_ns() / 1e9);
}
static void match_tick(void) {   /* (each frame's end, the drawing thread) */
    static u32 off;
    static int clear, fought;
    if (!match_on) return;
    if (match_new && InterlockedExchange(&match_new, 0)) off = clear = fought = 0;
    if (fight_now()) {   /* (clear: the flag may still be the last fight's as the match is set up: only one seen cleared since then can start this one's) */
        if (clear) fought = 1;
        off = 0;
        return;
    }
    if (!game_fight_on()) clear = 1;
    static u64 gone;
    u64 now = GetTickCount64(), none = now - (u64)match_since;
    if (!match_refused || fought || net_match_now()) gone = 0;
    else if (!gone) gone = now;
    if (gone && now - gone >= MATCH_GONE_MS) none = MATCH_NONE_MS;
    if (fought ? ++off < (game_fight_stale() ? 60 : MATCH_AFTER_FRAMES) : none < MATCH_NONE_MS) return;
    gone = 0;
    InterlockedExchange(&match_refused, 0);
    if (!fought) InterlockedExchange(&match_no_fight, 1);   /* (pipeline_cache_drop_tick) */
    InterlockedExchange(&match_on, 0);
    InterlockedExchange(&warm_parked, 0);
    fprintf(stderr, "[vulkan] match over: %s at %.1f s\n", fought ? "its fight has ended" : "no fight came", rt_now_ns() / 1e9);
}

static u64 private_bytes(void) {   /* (as gpu_d3d11.c's) */
#ifndef _WIN32
    unsigned long long all = 0, resident = 0, shared = 0;
    FILE *f = fopen("/proc/self/statm", "r");
    if (f) { if (fscanf(f, "%llu %llu %llu", &all, &resident, &shared) != 3) resident = shared = 0; fclose(f); }
    return (resident - shared) * (u64)sysconf(_SC_PAGESIZE);
#else
    typedef struct { DWORD cb, faults; SIZE_T peak_ws, ws, a, b, c, d, pagefile, peak_pagefile, private_usage; } Counters;
    static BOOL (WINAPI *get)(HANDLE, Counters *, DWORD);
    if (!get) get = (BOOL (WINAPI *)(HANDLE, Counters *, DWORD))(void *)GetProcAddress(GetModuleHandleA("kernel32.dll"), "K32GetProcessMemoryInfo");
    Counters c = {sizeof c};
    return get && get(GetCurrentProcess(), &c, sizeof c) ? c.private_usage : 0;
#endif
}

/* ---- preparing the shader cache at a start: the SPIR-V this back end draws from ----------------------- */
/* A cache with no SPIR-V for the game's programs (never prepared for Vulkan, or prepared for another version of
 * the translator) makes every program and pipeline at its first use, and skips the draws that need them until they
 * are ready: an effect or a fighter missing for a moment, in every mode, session after session. So a start like that
 * translates the whole cache before the game draws: tools/shader_aot.py reads the game's own files and compiles them,
 * exactly as the launcher's Prepare Shaders does, and its progress is shown beside the loading animation
 * ("Preparing shaders 42%"). The work is kept in the disk cache, so this is a first start only; a run cut short
 * leaves what it did and the next start goes on. SSBU_PREPARE_SHADERS=0: not done (as before: translated at first
 * use, those draws skipped); =1: done even when the cache says it is prepared. */
static volatile LONG prep_state;   /* 0 not started, 1 running, 2 done */
static char prep_note[96];
void watchdog_pause(int on);   /* (debug_watchdog.c) */

/* One preparation for the launcher and the game (SSBU_SHADER_SHARE=0: each by itself, as before). The launcher runs
 * the same tool in the background, and it wrote complete.txt only after Direct3D 11's shaders, an hour after the
 * SPIR-V this back end reads: a game started meanwhile began a second run of the tool on the same cache and waited
 * for all of it. Now (tools/shader_aot.py, "one preparation at a time"):
 * - vulkan_ready.txt is written as soon as the SPIR-V is made, and counts here as complete.txt's spirv line does;
 * - while a run of the tool holds prepare.lock and is still making the SPIR-V, this start waits for that run and
 *   shows its progress (the lock's "list N" / "vulkan N" line) instead of starting its own; it holds
 *   game_waits.lock meanwhile, which tells that run not to pause for this game;
 * - a run this game starts makes the SPIR-V only; the driver's pipelines and Direct3D 11's are the launcher's. */
static int prep_shared(void) {
    static int v = -1;
    if (v < 0) { const char *e = getenv("SSBU_SHADER_SHARE"); v = !(e && *e == '0'); }
    return v;
}

static int prep_marker_says(const char *name, const char *want) {
    char path[1200], line[256];
    snprintf(path, sizeof path, "%s/%s", cache_dir(), name);
    FILE *f = fopen(path, "rb");
    if (!f) return 0;
    int ok = 0;
    while (!ok && fgets(line, sizeof line, f)) ok = !strncmp(line, "spirv ", 6) && strstr(line + 6, want) != NULL;
    fclose(f);
    return ok;
}

/* The cache says SPIR-V for this translator is prepared (tools/shader_aot.py's "spirv g<version>.<library>" line,
 * in complete.txt, or in vulkan_ready.txt: the SPIR-V is all there, Direct3D 11's shaders may still be being made). */
static int shader_cache_prepared(void) {
    char want[48];
    snprintf(want, sizeof want, "g%u.%08x", spv_version(), spirv_glslang_version());
    if (prep_marker_says("complete.txt", want)) return 1;
    return prep_shared() && prep_marker_says("vulkan_ready.txt", want);
}

/* Another run of the tool holds prepare.lock (the launcher's background one, or another game's): 1 and its line.
 * The holder shares reading only, so the file can be removed exactly when nobody holds it (one left by a power cut). */
static int prep_other(char *rec, size_t size) {
    char path[1200];
    snprintf(path, sizeof path, "%s/prepare.lock", cache_dir());
    rec[0] = 0;
#ifndef _WIN32   /* (its second line is the holder's process: shader_aot.py PrepareLock) */
    FILE *f = fopen(path, "rb");
    if (!f) return 0;
    char pid[32] = "";
    if (!fgets(rec, (int)size, f) || !fgets(pid, sizeof pid, f)) pid[0] = 0;
    fclose(f);
    int who = atoi(pid);
    if (who <= 0) return pid[0] == 0 && rec[0] == 0;   /* (just made, not written yet: asked again) */
    return !kill(who, 0) || errno == EPERM;
#else
    HANDLE h = CreateFileA(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, NULL, OPEN_EXISTING, 0, NULL);
    if (h == INVALID_HANDLE_VALUE) return GetLastError() == ERROR_SHARING_VIOLATION;
    DWORD got = 0;
    if (!ReadFile(h, rec, (DWORD)size - 1, &got, NULL)) got = 0;
    rec[got] = 0;
    CloseHandle(h);
    return !DeleteFileA(path);
#endif
}

/* game_waits.lock, held while this start waits for the shaders (it goes with the handle, or with the process). */
static HANDLE prep_waits_open(void) {
    char path[1200];
    snprintf(path, sizeof path, "%s/game_waits.lock", cache_dir());
#ifndef _WIN32   /* (held with flock: shader_aot.py game_waits tries it) */
    int fd = open(path, O_RDWR | O_CREAT | O_CLOEXEC, 0600);
    if (fd >= 0 && flock(fd, LOCK_EX | LOCK_NB)) { close(fd); fd = -1; }
    return fd < 0 ? INVALID_HANDLE_VALUE : (HANDLE)(intptr_t)(fd + 1);
#else
    return CreateFileA(path, GENERIC_WRITE, 0, NULL, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL | FILE_FLAG_DELETE_ON_CLOSE, NULL);
#endif
}
static void prep_waits_close(HANDLE h) {
#ifndef _WIN32
    close((int)(intptr_t)h - 1);
#else
    CloseHandle(h);
#endif
}

static void prep_share(int pct);
/* Waits for the run that holds prepare.lock while it makes the SPIR-V, with its progress on the loading screen.
 * 1: the cache is prepared; 0: no run holds the lock (this start runs the tool itself); -1: a run holds it and makes
 * no SPIR-V (or has failed to): not waited for, and no second run beside it. */
static int prep_follow(HANDLE *waits) {
    char rec[80];
    int said = 0, pct;
    for (;;) {
        if (shader_cache_prepared()) return 1;
        if (!prep_other(rec, sizeof rec)) return shader_cache_prepared() ? 1 : 0;
        if (*waits == INVALID_HANDLE_VALUE) *waits = prep_waits_open();   /* (another waiting game may hold it: asked again) */
        if (!said) {
            said = 1;
            fprintf(stderr, "[vulkan] preparing shaders: a preparation is already running (the launcher's): waiting for its "
                            "Vulkan part instead of starting a second one\n");
        }
        if (sscanf(rec, "list %d", &pct) == 1) prep_share(pct / 10);
        else if (sscanf(rec, "vulkan %d", &pct) == 1) prep_share(10 + pct * 89 / 100);
        else if (!strncmp(rec, "rest", 4)) return shader_cache_prepared() ? 1 : -1;
        Sleep(250);
    }
}

/* "<root>\tools\shader_aot.py" for the folder the game runs in (the repository: the launcher and Play SSBU.bat
 * both start it there), else beside the program's folder. Returns 1 and that folder when the tool is there. */
static int prep_tool(char *root, size_t root_size) {
    char path[1200];
    snprintf(root, root_size, ".");
    snprintf(path, sizeof path, "tools" DIR_SEP_S "shader_aot.py");
    if (GetFileAttributesA(path) != INVALID_FILE_ATTRIBUTES) return 1;
    char exe[MAX_PATH] = "";
    DWORD n = GetModuleFileNameA(NULL, exe, MAX_PATH);
    if (!n || n >= MAX_PATH) return 0;
    char *slash = strrchr(exe, DIR_SEP);
    if (!slash) return 0;
    *slash = 0;                                   /* ("...\OpenSmash-Ultimate-main\build") */
    slash = strrchr(exe, DIR_SEP);
    if (slash) *slash = 0;                        /* ("...\OpenSmash-Ultimate-main") */
    snprintf(root, root_size, "%s", exe);
    snprintf(path, sizeof path, "%s" DIR_SEP_S "tools" DIR_SEP_S "shader_aot.py", root);
    return GetFileAttributesA(path) != INVALID_FILE_ATTRIBUTES;
}

/* The tool's output, as one 1..99 share: it lists the game's shader files first ("effect shader files: 30 of 726",
 * the first tenth), then compiles with a bar ("[#####-----]  42%  1,234 of 2,905 shaders", the rest). The note only
 * goes up, so a phase that ends below where the last one ended does not step back. */
static volatile LONG prep_shown = -1;

static void prep_share(int pct) {
    if (pct < 1) pct = 1;
    if (pct > 99) pct = 99;
    LONG was = prep_shown;
    if (was >= 0 && pct <= was) return;
    if (InterlockedCompareExchange(&prep_shown, pct, was) != was) return;   /* (another line got there first) */
    char note[96];
    snprintf(note, sizeof note, "Preparing shaders %d%%", pct);
    display_loading_note(note);
    fprintf(stderr, "[vulkan] preparing shaders %d%%\n", pct);
}

/* A number with thousands' commas ("1,234"), read from *at, which moves past it. */
static long long prep_count(const char **at) {
    long long v = 0;
    const char *p = *at;
    while (*p == ' ') p++;
    while ((*p >= '0' && *p <= '9') || *p == ',') {
        if (*p != ',') v = v * 10 + (*p - '0');
        p++;
    }
    *at = p;
    return v;
}

static void prep_note_from(const char *line) {
    const char *files = strstr(line, " shader files: ");
    if (files) {   /* (listing the game's files: the first tenth of the preparation) */
        const char *at = files + 15;
        long long done = prep_count(&at), of = 0;
        const char *sep = strstr(at, " of ");
        if (sep) { const char *q = sep + 4; of = prep_count(&q); }
        if (of > 0) prep_share((int)(done * 10 / of));
        return;
    }
    if (strstr(line, "getting ready")) { prep_share(1); return; }
    const char *pct = strchr(line, '%');
    if (!pct || pct == line) return;
    const char *d = pct;   /* (back to the first digit before the '%', then read forward: "42%" is 42) */
    while (d > line && d[-1] >= '0' && d[-1] <= '9' && pct - d < 3) d--;
    if (d == pct) return;
    int v = 0;
    for (const char *p = d; p < pct; p++) v = v * 10 + (*p - '0');
    if (v > 100) v = 100;
    prep_share(10 + v * 89 / 100);   /* (the compile: from the tenth on, to 99) */
}

#ifndef _WIN32
static volatile pid_t prep_child;   /* (the preparation this start runs: it ends with the game) */
static void prep_child_stop(void) { pid_t c = prep_child; if (c > 0) kill(-c, SIGTERM); }
#endif
/* Runs the tool with its output read line by line (the progress above), until it ends. 1 when the cache is
 * complete afterwards. */
static int prep_run(const char *root) {
#ifndef _WIN32
    char py[1300], tool[1300];
    snprintf(py, sizeof py, "%s/deps/venv/bin/python", root);   /* (the installer's own, with the packages the tool imports) */
    if (access(py, X_OK)) snprintf(py, sizeof py, "python3");
    snprintf(tool, sizeof tool, "tools/shader_aot.py");
    int out[2];
    if (pipe2(out, O_CLOEXEC)) return 0;
    /* (--by-game: the tool pauses while a game runs, and this one is the game, waiting for it; it ends when its parent does) */
    char *argv[] = {py, "-u", tool, "--priority", "low", "--no-warm", "--by-game", NULL};
    extern char **environ;
    char **env = environ;
#ifdef __linux__   /* (what this game reads, said to the tool alone (no setenv here: other threads may be in getenv): which vertex programs; which
                    * f32tof16, or an AMD card's game waits for files under the plain names and reads none; and Vulkan's, not DXVK's: this
                    * start's own strike in TRIAL_FILE, there until frame 600, is no reason for those) */
    size_t nenv = 0, k = 0;
    while (environ[nenv]) nenv++;
    if (!(env = malloc((nenv + 4) * sizeof *env))) { close(out[0]); close(out[1]); return 0; }
    for (size_t i = 0; i < nenv; i++)
        if (strncmp(environ[i], "SSBU_VK_VERTEX_INPUT=", 21) && strncmp(environ[i], "SSBU_EXACT_F16=", 15) && strncmp(environ[i], "SSBU_LINUX_DXVK=", 16))
            env[k++] = environ[i];
    env[k++] = vertex_input ? "SSBU_VK_VERTEX_INPUT=1" : "SSBU_VK_VERTEX_INPUT=0";
    env[k++] = shader_exact_f16() ? "SSBU_EXACT_F16=1" : "SSBU_EXACT_F16=0";
    env[k++] = "SSBU_LINUX_DXVK=0";
    env[k] = NULL;
#endif
    posix_spawn_file_actions_t fa;
    posix_spawnattr_t at;
    sigset_t none;
    pid_t child = 0;
    sigemptyset(&none);
    posix_spawn_file_actions_init(&fa);
    posix_spawn_file_actions_adddup2(&fa, out[1], 1);
    posix_spawn_file_actions_adddup2(&fa, out[1], 2);
    posix_spawn_file_actions_addchdir_np(&fa, root);
    posix_spawnattr_init(&at);
    posix_spawnattr_setflags(&at, POSIX_SPAWN_SETPGROUP | POSIX_SPAWN_SETSIGMASK);   /* (its own group, stopped as one) */
    posix_spawnattr_setsigmask(&at, &none);
    int failed = posix_spawnp(&child, py, &fa, &at, argv, env);
    if (env != environ) free(env);
    posix_spawn_file_actions_destroy(&fa);
    posix_spawnattr_destroy(&at);
    close(out[1]);
    if (failed) {
        fprintf(stderr, "[vulkan] preparing shaders: cannot run the tool (%s): the programs are translated at their first use\n", strerror(failed));
        close(out[0]);
        return 0;
    }
    prep_child = child;
    fprintf(stderr, "[vulkan] preparing shaders: %s %s (in %s)\n", py, tool, root);
    char chunk[4096], line[600];
    size_t used = 0;
    int status = 0, ended = 0;
    for (;;) {   /* (until it has ended and what it wrote is read: a worker may hold the pipe's end longer) */
        struct pollfd pf = {out[0], POLLIN, 0};
        int ready = poll(&pf, 1, 50);
        if (ready <= 0) {
            if (ended) break;
            ended = waitpid(child, &status, WNOHANG) == child;
            continue;
        }
        ssize_t got = read(out[0], chunk, sizeof chunk);
        if (got <= 0) break;
        for (ssize_t i = 0; i < got; i++) {
            char ch = chunk[i];
            if (ch == '\n' || used + 1 >= sizeof line) { line[used] = 0; if (used) prep_note_from(line); used = 0; }
            if (ch != '\n') line[used++] = ch;
        }
    }
    if (used) { line[used] = 0; prep_note_from(line); }
    close(out[0]);
    if (!ended) waitpid(child, &status, 0);
    prep_child = 0;
    int ready = shader_cache_prepared();
    fprintf(stderr, "[vulkan] preparing shaders: the tool ended with code %d: %s\n", WIFEXITED(status) ? WEXITSTATUS(status) : -1,
            ready ? "the cache is ready" : "the cache is still incomplete (the next start goes on, what is done stays done)");
    return ready;
#else
    char py[1200], cmd[2600], cwd[MAX_PATH * 2];
    /* SSBU_VK_PREP_VENV (1 = default, 0 = as before): the installer's own Python first, deps\venv\Scripts\python.exe, which
     * has the packages the tool imports (zstandard for arc.py). Before, only deps\python\python.exe was looked for, which a
     * player's install does not have, and then "python.exe" from the PATH: a PC's Python without those packages (or the
     * Store's stand-in) ended the tool at once with code 1, so on an AMD card - the one card whose game runs this
     * preparation itself, for the exact-f32tof16 SPIR-V (#353) the launcher's Prepare Shaders does not make - every
     * program was translated in play, match after match (#510: "the tool ended with code 1"). */
    int have_py = 0;
    {   const char *e = getenv("SSBU_VK_PREP_VENV");
        if (!(e && *e == '0')) {
            snprintf(py, sizeof py, "%s\\deps\\venv\\Scripts\\python.exe", root);
            have_py = GetFileAttributesA(py) != INVALID_FILE_ATTRIBUTES;
        }
    }
    if (!have_py) {
        snprintf(py, sizeof py, "%s\\deps\\python\\python.exe", root);
        have_py = GetFileAttributesA(py) != INVALID_FILE_ATTRIBUTES;
    }
    {   /* (SSBU_VK_PREP_VENV) then the Python the installer chose, build\python_path.txt, as hle_mod_switch.c (#173) */
        const char *e = getenv("SSBU_VK_PREP_VENV");
        char file[1300], line[1100];
        snprintf(file, sizeof file, "%s\\build\\python_path.txt", root);
        FILE *pf = !have_py && !(e && *e == '0') ? fopen(file, "rb") : NULL;
        if (pf) {
            if (fgets(line, sizeof line, pf)) {
                size_t k = strcspn(line, "\r\n");
                line[k] = 0;
                while (k && (line[k - 1] == ' ' || line[k - 1] == '"')) line[--k] = 0;
                const char *s = line;
                while (*s == ' ' || *s == '"') s++;
                if (*s && GetFileAttributesA(s) != INVALID_FILE_ATTRIBUTES) { snprintf(py, sizeof py, "%s", s); have_py = 1; }
            }
            fclose(pf);
        }
    }
    fprintf(stderr, "[vulkan] preparing shaders: Python %s\n", have_py ? py : "python.exe (from the PATH)");
    /* (--by-game: the tool pauses while a game runs, and this one is the game, waiting for it) */
    snprintf(cmd, sizeof cmd, "\"%s\" \"%s\\tools\\shader_aot.py\" --priority low --no-warm --by-game", have_py ? py : "python.exe", root);
    if (!GetFullPathNameA(root, sizeof cwd, cwd, NULL)) snprintf(cwd, sizeof cwd, "%s", root);
    SECURITY_ATTRIBUTES sa = {sizeof sa, NULL, TRUE};
    HANDLE rd = NULL, wr = NULL;
    if (!CreatePipe(&rd, &wr, &sa, 0)) return 0;
    SetHandleInformation(rd, HANDLE_FLAG_INHERIT, 0);   /* (only the tool gets the pipe's write end) */
    STARTUPINFOA si = {sizeof si};
    si.dwFlags = STARTF_USESTDHANDLES;
    si.hStdOutput = wr;
    si.hStdError = wr;
    si.hStdInput = GetStdHandle(STD_INPUT_HANDLE);
    PROCESS_INFORMATION pi;
    fprintf(stderr, "[vulkan] preparing shaders: %s (in %s)\n", cmd, cwd);
    /* (suspended until it is in the job: a worker it starts at once cannot get out of it) */
    if (!CreateProcessA(NULL, cmd, NULL, NULL, TRUE, CREATE_NO_WINDOW | CREATE_SUSPENDED, NULL, cwd, &si, &pi)) {
        fprintf(stderr, "[vulkan] preparing shaders: cannot run the tool (error %lu): the programs are translated at their first use\n",
                (unsigned long)GetLastError());
        CloseHandle(rd);
        CloseHandle(wr);
        return 0;
    }
    CloseHandle(wr);
    /* (its workers go with the game: a window closed during the preparation does not leave a compiler running unseen) */
    HANDLE job = CreateJobObjectA(NULL, NULL);
    if (job) {
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION li;
        memset(&li, 0, sizeof li);
        li.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, &li, sizeof li) || !AssignProcessToJobObject(job, pi.hProcess)) {
            CloseHandle(job);
            job = NULL;
        }
    }
    ResumeThread(pi.hThread);
    /* Its output until it has ended and what it wrote is read: not until the pipe closes, which a worker of its still
     * holding the write end would put off for ever (they go with the job, closed below). */
    char chunk[4096], line[600];
    size_t used = 0;
    for (int ended = 0;;) {
        DWORD avail = 0, got = 0;
        if (!PeekNamedPipe(rd, NULL, 0, NULL, &avail, NULL)) break;   /* (every writer gone) */
        if (!avail) {
            if (ended) break;
            ended = WaitForSingleObject(pi.hProcess, 50) == WAIT_OBJECT_0;
            continue;
        }
        if (!ReadFile(rd, chunk, avail < sizeof chunk ? avail : (DWORD)sizeof chunk, &got, NULL) || !got) break;
        for (DWORD i = 0; i < got; i++) {
            char ch = chunk[i];
            if (ch == '\n' || used + 1 >= sizeof line) {   /* (a line, or a longer one cut: then ch starts the next) */
                line[used] = 0;
                if (used && line[used - 1] == '\r') line[used - 1] = 0;
                if (used) prep_note_from(line);
                used = 0;
            }
            if (ch != '\n') line[used++] = ch;
        }
    }
    if (used) { line[used] = 0; prep_note_from(line); }
    WaitForSingleObject(pi.hProcess, INFINITE);
    DWORD code = 1;
    GetExitCodeProcess(pi.hProcess, &code);
    CloseHandle(rd);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    if (job) CloseHandle(job);
    int ready = shader_cache_prepared();
    fprintf(stderr, "[vulkan] preparing shaders: the tool ended with code %lu: %s\n", (unsigned long)code,
            ready ? "the cache is ready" : "the cache is still incomplete (the next start goes on, what is done stays done)");
    return ready;
#endif
}

/* ---- the pipelines of a driver that has not seen them (a first start, a new driver or list) --------------------------------------------
 * Not in the game's own process: NVIDIA's compiler has crashed in one that made a thousand and more (#430), and the game would go with it. The game
 * starts the pass (vk_warm_only_run) as a process of its own, waits behind its loading screen, and starts it again when it crashes, for as
 * long as each run gets further. Then the game loads them all from the cache. SSBU_VK_PASS_FIRST=0: it makes them itself; =1: test runs too. */
static volatile LONG prep_files;   /* (prepare_begin: SPIR-V files are to be made) */
static volatile LONG pass_failed;
static volatile LONG warm_stopped;
static int ready_read(void);
static void pc_restore(int closing);
static volatile LONG pass_running;   /* (our cache file is the pass's until it has ended and is read back) */
static void pass_over_again(void);
static volatile LONG pc_state, pc_lost;
static u64 pc_file_size(void);
static void load_safe_write(void);
static int pass_wanted(void) {
    const char *e = getenv("SSBU_VK_PASS_FIRST");
    return load_all() && !load_safe && !vk_warm_only() && !(e && *e == '0') && warm_nrecords && !ready_read();
}
#define PASS_LOST 3          /* (rounds in a row that ended before the pass could note anything: tools/shader_aot.py PASS_LOST) */
#define PASS_GAVE_UP 5       /* (its exit code: too much of the list would have to be given up) */
#define PASS_STUCK 0x7E57    /* (not one record done for PASS_STILL_MS: ended here) */
#define PASS_STILL_MS 120000
typedef struct PassRound { long at; u32 still; int noted; } PassRound;   /* (still: ms without a new one, asleep not counted) */
/* What a screen of the loading shows while this start prepares, and its two answers (gpu_backend.h). Without such a screen
 * (gfx_shader_prep_asks 0) a preparation that failed is not asked about: the game goes on with gaps, and says so. */
static ShaderPrep prep_told = {.left_s = -1};
static SRWLOCK prep_told_lock = SRWLOCK_INIT;
static volatile LONG prep_answer;   /* (1: again, 2: play anyway) */
volatile int gfx_shader_prep_asks;
void gfx_shader_prep(ShaderPrep *out) {
    AcquireSRWLockShared(&prep_told_lock);
    *out = prep_told;
    ReleaseSRWLockShared(&prep_told_lock);
}
void gfx_shader_prep_again(void) { InterlockedCompareExchange(&prep_answer, 1, 0); }
void gfx_shader_prep_anyway(void) { InterlockedCompareExchange(&prep_answer, 2, 0); }
static u64 prep_from;       /* (this run's first count, and when: left_s) */
static long prep_from_n;
static void prep_tell(int state, const char *code, const char *why) {
    AcquireSRWLockExclusive(&prep_told_lock);
    prep_told.state = state;
    snprintf(prep_told.code, sizeof prep_told.code, "%s", code);
    snprintf(prep_told.why, sizeof prep_told.why, "%s", why);
    if (state == SHADERS_FAILED) prep_told.tries++;
    prep_told.left_s = -1;
    prep_from = 0;
    ReleaseSRWLockExclusive(&prep_told_lock);
}
static void prep_tell_count(long done, long total) {
    u64 now = GetTickCount64();
    AcquireSRWLockExclusive(&prep_told_lock);
    prep_told.done = (int)done;
    prep_told.total = (int)total;
    if (!prep_from) { prep_from = now; prep_from_n = done; }
    else if (now - prep_from >= 5000 && done > prep_from_n) prep_told.left_s = (int)((double)(now - prep_from) / 1000.0 * (total - done) / (done - prep_from_n) + 0.5);
    ReleaseSRWLockExclusive(&prep_told_lock);
}
static void pass_line(const char *line, PassRound *round) {
    long a = 0;
    unsigned of = 0;
    static int last = -1;
    if (sscanf(line, "[vulkan] warm only: %ld of %u", &a, &of) == 2 && of) {
        int pct = (int)((long long)a * 100 / of);
        prep_tell_count(a, (long)of);
        if (a != round->at) { round->at = a; round->still = 0; }
        static int echo = -1;   /* (SSBU_VK_PASS_ECHO=1, tests) */
        if (echo < 0) { const char *e = getenv("SSBU_VK_PASS_ECHO"); echo = e && *e == '1'; }
        if (echo) { fprintf(stderr, "  (the preparation) %ld of %u\n", a, of); fflush(stderr); }
        if (pct == last) return;
        last = pct;
        char note[96];
        snprintf(note, sizeof note, "Preparing the shaders for this graphics driver %d%%", pct);
        display_loading_note(note);
    } else if (sscanf(line, "[vulkan] warm only, done before: %ld", &a) == 1) round->noted = 1;
    else if (!strncmp(line, "[vulkan] warm", 13) || !strncmp(line, "[vulkan] load all", 17) || !strncmp(line, "[vulkan] cannot make", 20)) fprintf(stderr, "  (the preparation) %s\n", line);
}
static const char *const pass_env[] = {"SSBU_VK_WARM_ONLY=1", "SSBU_VK_WARM_FOR_GAME=1", "SSBU_HEADLESS=1", "SSBU_ERROR_DIALOG=0", "SDL_AUDIO_DRIVER=dummy", "SSBU_VOLUME=0",
                                       "SSBU_SKIP_MOVIES=1", "SSBU_DATA_ROOT=dump/aot/warm_data", "SSBU_POWER_PROFILE=0", "SSBU_VK_WARM_FIRST=0", "SSBU_VK_PASS_DIED=0", "SSBU_VK_PASS_CLEAN=0"};
#define PASS_ENV (sizeof pass_env / sizeof *pass_env)
static int pass_env_ours(const char *v) {
    for (u32 i = 0; i < PASS_ENV; i++) if (!strncmp(v, pass_env[i], (size_t)(strchr(pass_env[i], '=') - pass_env[i]) + 1)) return 1;
    return 0;
}
static const char *pass_env_at(u32 i, int died, int clean) {
    return died && !strcmp(pass_env[i], "SSBU_VK_PASS_DIED=0") ? "SSBU_VK_PASS_DIED=1" : clean && !strcmp(pass_env[i], "SSBU_VK_PASS_CLEAN=0") ? "SSBU_VK_PASS_CLEAN=1" : pass_env[i];
}
/* (each look of pass_child, 50 ms apart; a long one is a PC that slept) */
static int pass_stuck(PassRound *round, u64 *last) {
    u64 now = GetTickCount64(), gone = now - *last;
    *last = now;
    round->still += (u32)(gone < 1000 ? gone : 1000);
    static u32 most;
    if (!most) { const char *e = getenv("SSBU_VK_TEST_STILL_MS"); most = e && atoi(e) > 0 ? (u32)atoi(e) : PASS_STILL_MS; }
    return round->still >= most;
}
typedef struct PassText { char line[600]; size_t used; } PassText;
static void pass_text(PassText *t, const char *p, size_t n, PassRound *round) {
    for (size_t i = 0; i < n; i++) {
        if (p[i] == '\n' || t->used + 1 >= sizeof t->line) {
            t->line[t->used] = 0;
            if (t->used && t->line[t->used - 1] == '\r') t->line[t->used - 1] = 0;
            if (t->line[0]) pass_line(t->line, round);
            t->used = 0;
        }
        if (p[i] != '\n') t->line[t->used++] = p[i];
    }
}
/* One round of it: its exit code (-1: it could not be started). died: the last one crashed or was ended as stuck; clean: nothing
 * an earlier one gave up counts. */
static int pass_child(PassRound *round, int died, int clean) {
    char chunk[4096];
    u64 last = GetTickCount64();
    PassText t = {{0}, 0};
#ifdef _WIN32
    char exe[1200], cmd[1300];
    CreateDirectoryA("dump\\aot", NULL);
    CreateDirectoryA("dump\\aot\\warm_data", NULL);
    if (!GetModuleFileNameA(NULL, exe, sizeof exe - 1)) return -1;
    snprintf(cmd, sizeof cmd, "\"%s\" dump\\modules", exe);
    char *now = GetEnvironmentStringsA();
    size_t size = 1;
    for (const char *p = now; p && *p; p += strlen(p) + 1) size += strlen(p) + 1;
    for (u32 i = 0; i < PASS_ENV; i++) size += strlen(pass_env[i]) + 1;
    char *env = malloc(size), *at = env;
    if (!env) { if (now) FreeEnvironmentStringsA(now); return -1; }
    for (const char *p = now; p && *p; p += strlen(p) + 1)
        if (!pass_env_ours(p)) { size_t n = strlen(p) + 1; memcpy(at, p, n); at += n; }
    for (u32 i = 0; i < PASS_ENV; i++) { const char *v = pass_env_at(i, died, clean); size_t n = strlen(v) + 1; memcpy(at, v, n); at += n; }
    *at = 0;
    if (now) FreeEnvironmentStringsA(now);
    SECURITY_ATTRIBUTES sa = {sizeof sa, NULL, TRUE};
    HANDLE rd = NULL, wr = NULL;
    if (!CreatePipe(&rd, &wr, &sa, 0)) { free(env); return -1; }
    SetHandleInformation(rd, HANDLE_FLAG_INHERIT, 0);
    STARTUPINFOA si = {sizeof si};
    si.dwFlags = STARTF_USESTDHANDLES;
    si.hStdOutput = si.hStdError = wr;
    PROCESS_INFORMATION pi;
    int ok = CreateProcessA(NULL, cmd, NULL, NULL, TRUE, CREATE_NO_WINDOW | CREATE_SUSPENDED, env, NULL, &si, &pi);
    DWORD error = GetLastError();
    free(env);
    CloseHandle(wr);
    if (!ok) {
        fprintf(stderr, "[vulkan] preparing pipelines: cannot start %s (error %lu)\n", exe, (unsigned long)error);
        CloseHandle(rd);
        return -1;
    }
    HANDLE job = CreateJobObjectA(NULL, NULL);   /* (it goes with the game: a window closed meanwhile) */
    if (job) {
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION li;
        memset(&li, 0, sizeof li);
        li.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, &li, sizeof li) || !AssignProcessToJobObject(job, pi.hProcess)) { CloseHandle(job); job = NULL; }
    }
    ResumeThread(pi.hThread);
    for (int ended = 0;;) {
        DWORD avail = 0, got = 0;
        if (pass_stuck(round, &last)) { TerminateProcess(pi.hProcess, PASS_STUCK); break; }
        if (!PeekNamedPipe(rd, NULL, 0, NULL, &avail, NULL)) break;
        if (!avail) {
            if (ended) break;
            ended = WaitForSingleObject(pi.hProcess, 50) == WAIT_OBJECT_0;
            continue;
        }
        if (!ReadFile(rd, chunk, avail < sizeof chunk ? avail : (DWORD)sizeof chunk, &got, NULL) || !got) break;
        pass_text(&t, chunk, got, round);
    }
    pass_text(&t, "\n", 1, round);
    WaitForSingleObject(pi.hProcess, INFINITE);
    DWORD code = 1;
    GetExitCodeProcess(pi.hProcess, &code);
    CloseHandle(rd);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    if (job) CloseHandle(job);
    return (int)(code & 0x7FFFFFFF);
#else
    char exe[1200] = "";
    mkdir("dump/aot", 0755);
    mkdir("dump/aot/warm_data", 0755);
    if (!GetModuleFileNameA(NULL, exe, sizeof exe - 1)) return -1;
    char arg[] = "dump/modules", *argv[] = {exe, arg, NULL};
    extern char **environ;
    size_t n = 0, k = 0;
    while (environ[n]) n++;
    char **env = malloc((n + PASS_ENV + 1) * sizeof *env);
    int out[2];
    if (!env) return -1;
    if (pipe2(out, O_CLOEXEC)) { free(env); return -1; }
    for (size_t i = 0; i < n; i++) if (!pass_env_ours(environ[i])) env[k++] = environ[i];
    for (u32 i = 0; i < PASS_ENV; i++) env[k++] = (char *)(uintptr_t)pass_env_at(i, died, clean);
    env[k] = NULL;
    posix_spawn_file_actions_t fa;
    posix_spawnattr_t at;
    sigset_t none;
    pid_t child = 0;
    sigemptyset(&none);
    posix_spawn_file_actions_init(&fa);
    posix_spawn_file_actions_adddup2(&fa, out[1], 1);
    posix_spawn_file_actions_adddup2(&fa, out[1], 2);
    posix_spawnattr_init(&at);
    posix_spawnattr_setflags(&at, POSIX_SPAWN_SETPGROUP | POSIX_SPAWN_SETSIGMASK);
    posix_spawnattr_setsigmask(&at, &none);
    int failed = posix_spawn(&child, exe, &fa, &at, argv, env);
    free(env);
    posix_spawn_file_actions_destroy(&fa);
    posix_spawnattr_destroy(&at);
    close(out[1]);
    if (failed) {
        fprintf(stderr, "[vulkan] preparing pipelines: cannot start %s (%s)\n", exe, strerror(failed));
        close(out[0]);
        return -1;
    }
    prep_child = child;   /* (stopped with the game: prep_child_stop) */
    int status = 0, ended = 0, stuck = 0;
    for (;;) {
        struct pollfd pf = {out[0], POLLIN, 0};
        if (pass_stuck(round, &last)) { stuck = 1; kill(child, SIGKILL); break; }
        if (poll(&pf, 1, 50) <= 0) {
            if (ended) break;
            ended = waitpid(child, &status, WNOHANG) == child;
            continue;
        }
        ssize_t got = read(out[0], chunk, sizeof chunk);
        if (got <= 0) break;
        pass_text(&t, chunk, (size_t)got, round);
    }
    pass_text(&t, "\n", 1, round);
    close(out[0]);
    if (!ended) waitpid(child, &status, 0);
    prep_child = 0;
    return stuck ? PASS_STUCK : WIFEXITED(status) ? WEXITSTATUS(status) : 0x100 + WTERMSIG(status);
#endif
}
/* The file the pass wrote, read into the cache in use. 0: it could not be read. */
static int pass_cache_read(void) {
    if (driver_keeps() || !pc_file_size() || pc_file_size() == pipeline_cache_kept) return 1;
    for (int k = 0; k < 3; k++) {
        pc_restore(1);
        if (!pc_state) return !pc_lost;
        Sleep(300);
    }
    return 0;
}
/* (The rounds end by themselves: each has done some of the list, or the pass gives up what is left - rounds_stuck.) */
static void pass_run(void) {
    u64 t0 = GetTickCount64();
    int code = -1, runs = 0, clean = 0;
    fprintf(stderr, "[vulkan] preparing pipelines: this driver has not been given this list yet: made now in a process of its own, before the menus\n");
    for (;; clean = 1) {
        prep_tell(SHADERS_RUNNING, "none", "");
        InterlockedExchange(&pass_running, 1);
        for (int lost = 0, died = 0; lost < PASS_LOST;) {
            PassRound round = {-1, 0, 0};
            code = pass_child(&round, died, clean && !runs);
            runs++;
            if (code <= 0 || code == PASS_GAVE_UP) break;
            fprintf(stderr, "[vulkan] preparing pipelines: round %d ended with code %#x%s: started again\n", runs, (unsigned)code, code == PASS_STUCK ? " (not one more in two minutes)" : "");
            died = code != 4;   /* (4: PASS_AGAIN) */
            lost = round.noted ? 0 : lost + 1;
        }
        if (!pass_cache_read() && !code) code = -2;
        InterlockedExchange(&pass_running, 0);
        if (!code) break;
        prep_tell(SHADERS_FAILED, code < 0 ? "other" : "driver", code == -2 ? "What was prepared could not be read back" : code < 0 ? "The preparation could not be started" :
                  "The graphics driver stopped the preparation several times");
        InterlockedExchange(&prep_answer, 0);
        while (gfx_shader_prep_asks && !prep_answer) Sleep(50);
        if (prep_answer != 1) break;
        runs = 0;
    }
    pass_over_again();
    if (!code) prep_tell(SHADERS_READY, "none", "");
    else {   /* (each is made when it is drawn, from what the caches have by now) */
        InterlockedExchange(&pass_failed, 1);
        InterlockedExchange(&warm_stopped, 1);
        load_safe_write();
    }
    fprintf(stderr, "[vulkan] preparing pipelines: %s in %.1f s, %d rounds\n", code ? "NOT done" : "done", (GetTickCount64() - t0) / 1000.0, runs);
}

/* The preparation, on a thread of its own: the loading animation keeps drawing (the vsync thread) while the warm
 * threads and the first frame wait for it (prepare_wait). */
static int prep_tries(int add);
static DWORD WINAPI prep_main(void *arg) {
    char root[1200];
    (void)arg;
    watchdog_pause(1);
    HANDLE waits = INVALID_HANDLE_VALUE;
    int other = prep_files && prep_shared() ? prep_follow(&waits) : 0;
    if (!prep_files) ;
    else if (other > 0) fprintf(stderr, "[vulkan] preparing shaders: the cache is ready (prepared by the run that was going on)\n");
    else if (other < 0) fprintf(stderr, "[vulkan] preparing shaders: the preparation that is running makes no Vulkan shaders; "
                                        "the game translates each program at its first use\n");
    else if (prep_tool(root, sizeof root)) {
        if (prep_shared() && waits == INVALID_HANDLE_VALUE) waits = prep_waits_open();
        prep_tries(1);
        if (prep_run(root)) prep_tries(-1);
    } else fprintf(stderr, "[vulkan] preparing shaders: tools\\shader_aot.py is not here, so the game translates each program at its first use\n");
    if (waits != INVALID_HANDLE_VALUE) prep_waits_close(waits);
    if (pass_wanted()) pass_run();
    display_loading_note(NULL);
    InterlockedExchange(&prep_state, 2);
    watchdog_pause(0);
    return 0;
}

/* The starts that began a preparation for this translator and did not see it through (a closed window, a tool that
 * fails each time: no clang to build shaderaot.exe, no Python): <cache>/prepare_tries.txt, "g<version>.<library> <n>".
 * After PREP_TRIES the game stops trying and says so; the launcher's Prepare Shaders (or SSBU_PREPARE_SHADERS=1) still
 * does it. n is written before the tool runs, and the file goes when the cache is ready. */
#define PREP_TRIES 2
static int prep_tries(int add) {
    char path[1200], want[48], have[48] = "";
    int n = 0;
    snprintf(path, sizeof path, "%s/prepare_tries.txt", cache_dir());
    snprintf(want, sizeof want, "g%u.%08x", spv_version(), spirv_glslang_version());
    FILE *f = fopen(path, "rb");
    if (f) {
        if (fscanf(f, "%47s %d", have, &n) != 2 || strcmp(have, want)) n = 0;   /* (another translator's: from 0 again) */
        fclose(f);
    }
    if (add > 0 && (f = fopen(path, "wb"))) { fprintf(f, "%s %d\n", want, n + add); fclose(f); }
    if (add < 0) remove(path);
    return n;
}

/* Starts the preparation (once), unless it is off or the cache says it is done. */
static void prepare_begin(void) {
    if (prep_state || InterlockedCompareExchange(&prep_state, 1, 0) != 0) return;   /* (already running or done) */
    const char *set = getenv("SSBU_PREPARE_SHADERS");
    int force = set && *set && atoi(set) != 0, off = set && *set && !atoi(set), pass = pass_wanted();
    prep_files = force || !shader_cache_prepared();
    if (off || (!prep_files && !pass)) {
        InterlockedExchange(&prep_state, 2);
        return;
    }
    /* (test runs, and a cache of its own: the tool prepares the repository's dump/shadercache, not that folder) */
    const char *headless = getenv("SSBU_HEADLESS");
    const char *first = getenv("SSBU_VK_PASS_FIRST");
    if (!force && !(first && *first == '1') && ((headless && !strcmp(headless, "1")) || getenv("SSBU_SHADER_CACHE"))) {
        InterlockedExchange(&prep_state, 2);
        return;
    }
    if (prep_files && !force && prep_tries(0) >= PREP_TRIES) {
        fprintf(stderr, "[vulkan] preparing shaders: not done, %d starts did not finish it; the launcher's Prepare Shaders "
                        "(or SSBU_PREPARE_SHADERS=1) does it, else each program is translated at its first use\n", PREP_TRIES);
        prep_files = 0;
    }
    if (prep_files && !spirv_available()) {   /* (no translator: nothing could be prepared, and the tool would fail at each start) */
        fprintf(stderr, "[vulkan] preparing shaders: not done, this build has no shader translator (ssbu_glslang.dll / vkd3d-shader)\n");
        prep_files = 0;
    }
    if (!prep_files && !pass) {
        InterlockedExchange(&prep_state, 2);
        return;
    }
    HANDLE t = compile_thread(0, 0, prep_main, NULL);   /* (it makes compute programs' pipelines: SSBU_VK_STACK_LANDING) */
    if (!t) InterlockedExchange(&prep_state, 2);
    else CloseHandle(t);
}

/* Waits for the preparation. Called by the warm threads before a program's file is looked for, and by the first
 * frame: a program whose file the preparation is about to write is not counted as one without. */
static void prepare_wait(void) {
    prepare_begin();
    while (prep_state == 1) Sleep(20);
}

static void warm_load(WarmShader *w) {
    char path[1200];
    prepare_wait();   /* (a cache that is not prepared for this translator is prepared now, before a file is missed) */
    if (w->k.stage == SHADER_COMPUTE && compute_guilty(w->k.hash)) { InterlockedExchange(&w->state, WARM_NONE); return; }   /* (the preparation just waited for found it) */
    shader_cache_file_spv_v(path, sizeof path, cache_dir(), spv_version(), (int)w->k.stage, w->k.hash, w->k.vs_outputs, w->k.table_hash, spirv_glslang_version());
    size_t size;
    void *code = read_file(path, &size);
    int made = 0;
    if (!code) InterlockedIncrement(&warm_left_file);   /* (a program no file holds yet: translated at its first use) */
    if (code && size >= 20 && size % 4 == 0 && *(const u32 *)code == 0x07230203) {
        VkShaderModuleCreateInfo ci = {VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO, NULL, 0, size, code};
        VkShaderModule module;
        made = vkCreateShaderModule(device, &ci, NULL, &module) == VK_SUCCESS;
        if (made && w->k.stage == SHADER_COMPUTE) {
            VkComputePipelineCreateInfo cpi = {VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO, NULL, 0,
                                               {VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, NULL, 0, VK_SHADER_STAGE_COMPUTE_BIT, module, "main", NULL},
                                               cs_layout, VK_NULL_HANDLE, -1};
            if (nskip_pipes && pipe_skip_listed(0, w->k.hash, 0)) made = 0;   /* (SSBU_VK_SKIP_PIPE) */
            else {
                VkPipelineCache cache = pc_make_begin(MAKE_WARM);
                making_begin(MAKING_WARM_COMPUTE, 0, w->k.hash, 0);   /* (for a crash report) */
                made = vkCreateComputePipelines(device, cache, 1, &cpi, NULL, &w->compute) == VK_SUCCESS;
                making_end();
                pc_make_end(made);
            }
            if (!made) { vkDestroyShaderModule(device, module, NULL); w->compute = VK_NULL_HANDLE; }
        }
        w->refused = !made;
        w->prog.k = w->k;
        if (made) { w->prog.module = module; w->prog.keep = w->k.stage == SHADER_COMPUTE; }
    }
    free(code);
    if (made) InterlockedIncrement64(&vk_stat_warm_loaded);
    InterlockedExchange(&w->state, made ? WARM_READY : WARM_NONE);   /* (the module written before: a full barrier) */
}

/* A module given back made again from its SPIR-V file. */
static VkShaderModule mod_remake(const WarmKey *k) {
    char path[1200];
    shader_cache_file_spv_v(path, sizeof path, cache_dir(), spv_version(), (int)k->stage, k->hash, k->vs_outputs, k->table_hash, spirv_glslang_version());
    size_t size;
    void *code = read_file(path, &size);
    VkShaderModule m = VK_NULL_HANDLE;
    if (code && size >= 20 && size % 4 == 0 && *(const u32 *)code == 0x07230203) {
        VkShaderModuleCreateInfo ci = {VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO, NULL, 0, size, code};
        if (vkCreateShaderModule(device, &ci, NULL, &m) != VK_SUCCESS) m = VK_NULL_HANDLE;
    }
    free(code);
    return m;
}

/* The record's program, loaded: by this thread, by another, or by the game (waited for, a little). */
static WarmShader *warm_ready(const WarmKey *k) {
    WarmShader *w = warm_find(k);
    if (!w) return NULL;
    if (InterlockedCompareExchange(&w->state, WARM_LOADING, WARM_LISTED) == WARM_LISTED) warm_load(w);
    /* (load_all: as long as it takes. A slow disk's two seconds were a pipeline left out, and the program counted as without a file) */
    for (u64 until = GetTickCount64() + 2000; (w->state == WARM_LOADING || w->state == WARM_GAME) && (GetTickCount64() < until || (load_all() && !warm_stopped));) Sleep(1);
    if (w->state == WARM_LOADING || w->state == WARM_GAME) InterlockedIncrement(&warm_left_busy);
    return w->state == WARM_READY ? w : NULL;
}

/* "<list>.warming": there while the warm threads work. One found at a start means the last warm start did not
 * finish - the driver crashed on a record, or the game was closed in those seconds - so the list is started
 * again rather than given to the driver once more: one start without warmed pipelines, not a crash at each. */
/* (the crash handler's report thread, from warm_crash_note: Win32 file calls and snprintf only) The one pipeline being
 * made when the driver's compiler crashed, added to the list pipe_skip_listed reads. With several being made the guilty one is not
 * known: nothing is written. */
static void auto_skip_note(void) {
    if (auto_skip_off != 0 || !auto_skip_path[0]) return;
    int busy = 0;
    u64 v = 0;
    LONG n = making_n < MAKING_SLOTS ? making_n : MAKING_SLOTS;
    for (LONG i = 0; i < n; i++)
        if (making[i].busy) {
            busy++; v = making[i].sum ? making[i].sum : making[i].vs;
            if ((load_all() || pass_apart()) && making[i].kind != MAKING_PIPE && making[i].kind != MAKING_COMPUTE) return;   /* (none drawn: suspects_open finds out which it was) */
        }
    if (busy != 1 || !v) return;
    char text[40];
    int len = snprintf(text, sizeof text, "%llx\n", (unsigned long long)v);
    HANDLE f = CreateFileA(auto_skip_path, FILE_APPEND_DATA, FILE_SHARE_READ, NULL, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (f == INVALID_HANDLE_VALUE) return;
    DWORD put;
    WriteFile(f, text, (DWORD)(len > 0 ? len : 0), &put, NULL);
    CloseHandle(f);
}

static char warm_marker[1200];
static SRWLOCK warm_marker_lock = SRWLOCK_INIT;   /* (the last thread out deletes the marker, a restart writes it: one at a time) */
/* The marker is there while pipelines are being made and MARKER_REST_MS after, not for as long as there are any left: where the game
 * leaves groups to the launcher's pass (rest_outside) some always are, and behind a match nothing is made for minutes. A crash of the
 * driver in a fight, or a game closed by force in one, is not the warm start's. SSBU_VK_WARM_MARKER=1: as before. */
#define MARKER_REST_MS 2000
static volatile LONG marker_on;
static volatile LONG64 warm_made_ms;   /* (when a warm thread last began or ended one) */
static int warm_tries;   /* (what the marker says while the warm threads run) */
static int marker_always(void) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_VK_WARM_MARKER"); on = e && *e == '1'; }
    return on;
}
static int warm_at_driver(void) {   /* (the crash handler too: no lock) */
    LONG n = making_n < MAKING_SLOTS ? making_n : MAKING_SLOTS;
    for (LONG i = 0; i < n; i++)
        if (making[i].busy && (making[i].kind == MAKING_WARM_PIPE || making[i].kind == MAKING_WARM_COMPUTE)) return 1;
    return GetTickCount64() - (u64)warm_made_ms < MARKER_REST_MS;
}
static int marker_write(void) {   /* (warm_marker_lock held) */
    FILE *mark = fopen(warm_marker, "wb");
    if (!mark) return 0;
    fprintf(mark, "%d", warm_tries + 1);
    fclose(mark);
    return 1;
}
static void marker_put(void) {   /* (a warm thread, before it makes one) */
    InterlockedExchange64(&warm_made_ms, (LONG64)GetTickCount64());
    if (InterlockedCompareExchange(&marker_on, 0, 0) || warm_stopped) return;
    AcquireSRWLockExclusive(&warm_marker_lock);
    if (!marker_on && !warm_stopped) { marker_write(); InterlockedExchange(&marker_on, 1); }
    ReleaseSRWLockExclusive(&warm_marker_lock);
}
static void marker_rest(void) {   /* (a warm thread that found nothing to make now) */
    if (!marker_on || vk_warm_only() || marker_always() || warm_at_driver()) return;
    AcquireSRWLockExclusive(&warm_marker_lock);
    InterlockedExchange(&marker_on, 0);
    if (warm_at_driver()) InterlockedExchange(&marker_on, 1);   /* (one has just begun, and may have seen it still there) */
    else DeleteFileA(warm_marker);
    ReleaseSRWLockExclusive(&warm_marker_lock);
}
#define WARM_RETRIES 3   /* (unfinished warm starts in a row before the list is started again) */
static char warm_capped[1200];   /* "<list>.capped": this card's driver crashed in a warm start; its budget is WARM_CAPPED_MB */
#define WARM_CAPPED_MB 320   /* (some four hundred pipelines, the menus' first) */
extern void (*rt_crash_module_hook)(const char *module);   /* host.c: called with the faulting module's name */

/* "<list>.passed-over": what is left out of the list on this version of the graphics driver, one a line (a record's sum, a compute program's
 * hash). "? <sum>": a suspect, at the driver as a process ended without a word (at_driver); with several threads that is some ten of them, all
 * but one innocent, and all of them if the process was only killed. Suspects are made after all the others, one at a time (suspects_make), and
 * are cleared when that goes well. Left out, and named in the log, is only what was alone at the driver, and only if whoever started the pass
 * saw it die or stop there (SSBU_VK_PASS_DIED), or if it was so twice in a row; and what is left when the pass gives up (suspects_open). */
static char pass_over_path[1200], at_driver_path[1200];
static void at_driver_over(void) { if (at_driver) at_driver->ended = 1; }   /* (closed as it should: what is still at the driver is no suspect) */

/* "<list>.load-safe": LOAD_SAFE_AFTER starts in a row ended while they loaded, whatever the reason (an overlay's layer, the memory), or the
 * game's own preparation failed. Until the driver changes or a preparation has been through (tools/shader_aot.py --state says "needed" for as
 * long) everything but the menus' is left out, so that the game can be played, and it says so on the screen. The launchers' PLAY ANYWAY does
 * the same (shaders_anyway). */
#define LOAD_SAFE_AFTER 5
static char load_safe_path[1200];
static int load_tries;
static int shaders_anyway(void) {
    const char *e = getenv("OPENSMASH_SHADERS_ANYWAY");
    return e && (!strcmp(e, "1") || !strcmp(e, "nostart"));
}
static void load_safe_write(void) {
    FILE *f = fopen(load_safe_path, "w");
    if (f) { fprintf(f, "driver %x\n", lost_driver); fclose(f); }
}
static int load_safe_read(void) {
    FILE *f = fopen(load_safe_path, "r");
    unsigned driver = 0;
    if (!f) return 0;
    int same = fscanf(f, "driver %x", &driver) == 1 && driver == lost_driver;
    fclose(f);
    if (!same) DeleteFileA(load_safe_path);
    return same;
}
static void load_safe_over(void) {   /* (a preparation, through to its end) */
    if (load_safe_path[0]) DeleteFileA(load_safe_path);
}
/* The crash handler's report thread, while the process dies: a crash inside a graphics driver's shader compiler during
 * the warm start is written into the marker ("<n> driver <dll>"), so the next start does not warm the same list into
 * the same crash (warm_start). The same driver crash with no warm start running is written down as a lost device
 * (lost_note: renderer = auto takes Direct3D 11 on this card next time). Anything else - a mod's or the game's own
 * crash - leaves both as they are. Only Win32 file calls: the faulting thread may hold the C runtime's locks. */
static void warm_crash_note(const char *module) {
    static const char *const compilers[] = {"nvgpucomp64.dll", "nvoglv64.dll", "amdvlk64.dll", "amdxc64.dll", "igvk64.dll", "igc64.dll"};
    if (!module) return;
    int match = 0;
    for (u32 i = 0; i < sizeof compilers / sizeof *compilers && !match; i++) match = !_stricmp(module, compilers[i]);
    if (!match) return;
    auto_skip_note();   /* (the pipeline it crashed on, if one alone was being made: left out from the next start) */
    if (pass_apart() || (load_all() && warm_running && warm_at_driver())) return;   /* (the next start reads what was at the driver: suspects_open) */
    if (!warm_running || !warm_marker[0] || !(marker_always() || warm_at_driver())) {   /* (outside the warm start: renderer = auto takes Direct3D 11 next time, lost_note) */
        char what[160];
        snprintf(what, sizeof what, "The graphics driver (%.60s) crashed the game outside the warm start", module);
        lost_note(what, 0);
        return;
    }
    char text[160];
    int n = snprintf(text, sizeof text, "%d driver %.60s", warm_tries + 1, module);
    HANDLE f = CreateFileA(warm_marker, GENERIC_WRITE, 0, NULL, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (f == INVALID_HANDLE_VALUE) return;
    DWORD put;
    WriteFile(f, text, (DWORD)(n > 0 ? n : 0), &put, NULL);
    CloseHandle(f);
}

static VkFormat warm_z24 = VK_FORMAT_D24_UNORM_S8_UINT;   /* (Z24S8 on this card: set by warm_start before its threads) */
/* (load_all) The PC is out of memory: the loading ends with a word on the screen and in the log, instead of the game with a crash.
 * No share of the memory, as the budget was: only what the system can still hand out, with LOAD_ROOM_MB left for the match itself.
 * SSBU_VK_LOAD_ROOM_MB, tests: that much must be left. */
static volatile LONG load_no_room;
#define LOAD_ROOM_MB 1536   /* (a match's own textures and buffers) */
static int load_room(void) {
    static u64 need;
    if (!need) { const char *e = getenv("SSBU_VK_LOAD_ROOM_MB"); need = (e && atoi(e) > 0 ? (u64)atoi(e) : LOAD_ROOM_MB) << 20; }
    u64 left = 0;
#ifdef _WIN32
    /* (The page file grows when it is asked for more than there is: so asked for, and given back untouched.) */
    static SRWLOCK one = SRWLOCK_INIT;
    MEMORYSTATUSEX m = {sizeof m};
    if (!GlobalMemoryStatusEx(&m) || m.ullAvailPageFile > need) return 1;
    AcquireSRWLockExclusive(&one);
    for (int k = 0; k < 4 && !load_no_room; k++) {
        void *p = VirtualAlloc(NULL, (SIZE_T)need, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
        if (p) { VirtualFree(p, 0, MEM_RELEASE); ReleaseSRWLockExclusive(&one); return 1; }
        Sleep(500);
    }
    ReleaseSRWLockExclusive(&one);
    left = m.ullAvailPageFile;
#elif defined(__linux__)
    /* (Nothing is refused there: the system ends the process instead. What is free, what it can take back, and the swap.) */
    FILE *f = fopen("/proc/meminfo", "r");
    char ln[128];
    unsigned long long kb, avail = 0, swap = 0;
    if (!f) return 1;
    while (fgets(ln, sizeof ln, f)) {
        if (sscanf(ln, "MemAvailable: %llu", &kb) == 1) avail = kb;
        else if (sscanf(ln, "SwapFree: %llu", &kb) == 1) swap = kb;
    }
    fclose(f);
    left = (avail + swap) << 10;
    if (!avail || left > need) return 1;
#else
    return 1;
#endif
    if (!InterlockedExchange(&load_no_room, 1))
        fprintf(stderr, "[vulkan] load all: STOPPED, this PC is out of memory (%llu MB left to hand out, %llu are kept for the match): the pipelines not loaded are made "
                "as they are drawn, with short gaps\n", (unsigned long long)(left >> 20), (unsigned long long)(need >> 20));
    return 0;
}
#define SUSPECTS 512
static u64 guilty_sums[SUSPECTS], suspect_sums[SUSPECTS];
static u32 nguilty, nsuspects, suspect_recs[SUSPECTS], nsuspect_recs;
static int rec_is(const WarmRecord *r, u64 v) {   /* (v: as making_begin has it) */
    if (r->kind == 2) return r->vs.hash == v;
    if (r->sum == v) return 1;
    if (r->kind != 1 || r->key.depth != VK_FORMAT_D24_UNORM_S8_UINT || warm_z24 == r->key.depth) return 0;
    WarmRecord z = *r;   /* (as warm_one makes it) */
    z.key.depth = warm_z24;
    return desc_hash(&z.vs, sizeof z - offsetof(WarmRecord, vs)) == v;
}
static int rec_guilty(const WarmRecord *r) {
    for (u32 i = 0; i < nguilty; i++) if (rec_is(r, guilty_sums[i])) return 1;
    return 0;
}
static int compute_guilty(u64 hash) {
    for (u32 i = 0; i < nguilty; i++) if (guilty_sums[i] == hash) return 1;
    return 0;
}
/* A draw's own pipeline is one that is passed over: not given to the driver either. What pass_give_up left out has its record's sum: as rec_is. */
static int draw_guilty(const Pipe *e, u32 sum) {
    if (!nguilty) return 0;
    int is = compute_guilty(sum);
    if (!is && e->key.depth == warm_z24 && warm_z24 != VK_FORMAT_D24_UNORM_S8_UINT) {
        Pipe z = *e;
        z.key.depth = VK_FORMAT_D24_UNORM_S8_UINT;
        is = compute_guilty(pipe_sum(&z));
    }
    static volatile LONG told;
    if (is && InterlockedIncrement(&told) <= 20)
        fprintf(stderr, "[vulkan] a draw needs a pipeline the graphics driver stops at: not made, the draw is skipped: vs %016llx ps %016llx (sum %08x)\n",
                (unsigned long long)e->wvs.hash, (unsigned long long)e->wps.hash, sum);
    return is;
}
/* One record made (or left out, and counted).
 * keep: it stays in memory, else it is given back at once. Returns warm_taken's 2 (kept, or one the driver can not make), 3, 6, 7, 8, 9 or LEFT_OUT. */
static LONG warm_one(u32 i, int keep) {
    if (!warm_stopped && !warm_give_back && warm_budget && (i & 15) == 0 && private_bytes() > warm_bytes0 + warm_budget) InterlockedExchange(&warm_stopped, 1);
    if (load_all() && !warm_stopped && !vk_warm_only() && (i & 15) == 0 && !load_room()) InterlockedExchange(&warm_stopped, 1);
    if (warm_stopped) { InterlockedIncrement(&warm_left); InterlockedIncrement(&warm_left_budget); return 7; }
    const WarmRecord *r = &warm_records[i];
    WarmShader *vs = warm_ready(&r->vs), *ps = r->ps.stage != ~0u ? warm_ready(&r->ps) : NULL;
    if (r->kind != 1) {
        if (!vs && nguilty && rec_guilty(r)) return 6;
        if (!vs) InterlockedIncrement(&warm_left);
        return vs ? 2 : 8;
    }
    LONG made = 2;
    if (!vs || (r->ps.stage != ~0u && !ps)) { InterlockedIncrement(&warm_left); made = 8; goto out; }
    if (nguilty && rec_guilty(r)) { made = 6; goto out; }   /* (taken before the pass, which this thread waited for, found it) */
    if (arc_out && ps && r->ps.hash == ZELDA_ARC_PS) { made = LEFT_OUT; goto out; }
    PipeKey key;
    memcpy(&key, &r->key, sizeof key);
    /* (Z24S8 is drawn as D32S8 on a card without D24S8, AMD's: depth_format. The shipped list was made on NVIDIA,
     * so its records name D24S8, and a pipeline warmed for that format was never the one a draw asked for - an
     * RX 9070 XT's play.log (#262): 13,433 pipelines warmed, 18 drawn with, ~350 made in play every session) */
    if (key.depth == VK_FORMAT_D24_UNORM_S8_UINT) key.depth = warm_z24;
    key.vs = (VkShaderModule)(uintptr_t)&vs->prog;
    key.ps = ps ? (VkShaderModule)(uintptr_t)&ps->prog : VK_NULL_HANDLE;
    u32 h0 = desc_hash(&key, sizeof key) & (PIPE_SLOTS - 1), h = h0;
    Pipe *e = NULL, *found = NULL;
    AcquireSRWLockShared(&pipes_lock);
    for (u32 n = 0; n < PIPE_SLOTS && pipes[h] && !found; n++, h = (h + 1) & (PIPE_SLOTS - 1))
        if (!memcmp(&pipes[h]->key, &key, sizeof key)) found = pipes[h];
    ReleaseSRWLockShared(&pipes_lock);
    if (keep && warm_give_back && !found && warm_kept >= (LONG)warm_keep_max) keep = 0;
    if (!found && (!keep || vk_warm_only())) {
        Pipe t = {0};
        t.key = key;
        t.warm = 1;
        t.given = !keep;
        t.wvs = r->vs; t.wps = r->ps;
        pipe_make(&t);
        if (t.state == 1 && t.pipe) vkDestroyPipeline(device, t.pipe, NULL);
        if (!keep) InterlockedIncrement(&warm_given);
        made = t.state == 1 ? 3 : 9;
        goto out;
    }
    if (!found && (e = calloc(1, sizeof *e)) != NULL) {   /* (made before the lock the draws take: this thread runs below them) */
        e->key = key;
        e->warm = 1;
        e->wvs = r->vs; e->wps = r->ps;   /* (its programs: pipe_sum, crash reports, SSBU_VK_SKIP_PIPE; listable stays 0) */
        int put = 0;
        AcquireSRWLockExclusive(&pipes_lock);
        for (h = h0; pipes[h] && !found; h = (h + 1) & (PIPE_SLOTS - 1))
            if (!memcmp(&pipes[h]->key, &key, sizeof key)) found = pipes[h];
        if (!found && npipes < PIPE_SLOTS / 2) {   /* (room left for the game's own) */
            pipes[h] = e;
            perf_stat_pipelines = ++npipes;
            put = 1;
        }
        ReleaseSRWLockExclusive(&pipes_lock);
        if (put) {
            pipe_make(e);
            warm_pipe[i] = e;
            InterlockedIncrement(&warm_kept);
            goto out;
        }
        free(e);
    }
    if (found) {
        if (!keep) { made = found->state == 3 ? 3 : 2; goto out; }
        warm_pipe[i] = found;
        InterlockedIncrement(&warm_kept);
        if (InterlockedCompareExchange(&found->state, 0, 3) == 3) pipe_make(found);
        else InterlockedIncrement(&warm_found);
        while (load_all() && !found->state && !warm_stopped) Sleep(1);   /* (the game drew with it first: made by a draw) */
    } else { InterlockedIncrement(&warm_left); InterlockedIncrement(&warm_left_full); made = 7; }
out:
    if (vs) prog_give(&vs->prog, 0);
    if (ps) prog_give(&ps->prog, 0);
    return made;
}

/* ---- the suspects (pass_over_path) ---- */
static volatile LONG suspects_left;   /* (still to be made: the first frame, and the pass's end, wait for them) */
static volatile LONG pass_again;      /* (the pass ends with PASS_AGAIN: started once more for the suspects) */
static volatile LONG done_new;        /* (the pass: records done by this process that none before it had done) */
#define PASS_AGAIN 4                  /* (tools/shader_aot.py PASS_AGAIN) */
#define PASS_FRESH 50                 /* (done anew at most in a process that then makes the suspects) */
#define PASS_ROUNDS_IDLE 2            /* (rounds in a row that died and added nothing: what is left of the list is given up) */
#define PASS_ROUNDS_NAMED 5           /* (and in a row that made nothing either, only found one more to leave out) */
#define GIVE_UP_MAX 200               /* (left out in all, found one by one or given up at the end: more, and the preparation has failed) */
static int done_has(u32 i) { return i / 32 < DONE_WORDS && (at_driver->done[i / 32] >> (i & 31) & 1); }
static void done_put(u32 i) {
    if (!at_driver || i / 32 >= DONE_WORDS || done_has(i)) return;
    for (LONG was = at_driver->done[i / 32], seen; (seen = InterlockedCompareExchange(&at_driver->done[i / 32], was | (LONG)(1u << (i & 31)), was)) != was; was = seen) {}
    InterlockedIncrement(&done_new);
}
/* warm_one, and in the pass its record noted as done */
static LONG warm_do(u32 i, int keep) {
    LONG got = warm_one(i, keep);
    if (got != 7 && vk_warm_only()) done_put(i);
    return got;
}
static int sum_known(const u64 *a, u32 n, u64 v) {
    for (u32 i = 0; i < n; i++) if (a[i] == v) return 1;
    return 0;
}
static void pass_over_write(void) {
    if (!nguilty && !nsuspects) { DeleteFileA(pass_over_path); return; }
    FILE *f = fopen(pass_over_path, "w");
    if (!f) { fprintf(stderr, "[vulkan] warm start: %s could not be written\n", pass_over_path); return; }
    fprintf(f, "# made alone, driver %x\n", lost_driver);
    for (u32 i = 0; i < nguilty; i++) fprintf(f, "%llx\n", (unsigned long long)guilty_sums[i]);
    for (u32 i = 0; i < nsuspects; i++) fprintf(f, "? %llx\n", (unsigned long long)suspect_sums[i]);
    fclose(f);
}
static void pass_over_read(void) {
    FILE *f = fopen(pass_over_path, "r");
    char ln[80];
    unsigned driver = 0;
    nguilty = nsuspects = 0;
    if (!f) return;
    int ours = fgets(ln, sizeof ln, f) && sscanf(ln, "# made alone, driver %x", &driver) == 1 && driver == lost_driver;   /* (another driver version may well make them) */
    while (ours && fgets(ln, sizeof ln, f)) {
        int maybe = ln[0] == '?';
        u64 v = strtoull(ln + maybe, NULL, 16);
        if (v && maybe && nsuspects < SUSPECTS) suspect_sums[nsuspects++] = v;
        else if (v && !maybe && nguilty < SUSPECTS) guilty_sums[nguilty++] = v;
    }
    fclose(f);
}
/* What the last process left (was), and the file mapped anew for this one. Held alone: a second game beside this one neither reads nor
 * writes it; the pass waits a little for one before it that is still ending. */
static AtDriver at_driver_was, at_driver_new;
static void at_driver_open(void) {
    AtDriver *was = &at_driver_was, *fresh = &at_driver_new;
    memset(was, 0, sizeof *was);
    memset(fresh, 0, sizeof *fresh);
    fresh->magic = AT_DRIVER_MAGIC;
    fresh->driver = lost_driver;
    fresh->list = warm_nrecords;
    for (u32 i = 0; i < warm_nrecords; i++) fresh->list = (fresh->list ^ warm_records[i].sum ^ (u32)warm_records[i].vs.hash) * 16777619u;
#ifdef _WIN32
    HANDLE f = INVALID_HANDLE_VALUE, m = NULL;
    for (int k = 0; f == INVALID_HANDLE_VALUE && k < (vk_warm_only() ? 100 : 1); k++) {
        if (k) Sleep(100);
        f = CreateFileA(at_driver_path, GENERIC_READ | GENERIC_WRITE, 0, NULL, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    }
    DWORD n = 0;
    if (f != INVALID_HANDLE_VALUE) {
        if (!ReadFile(f, was, sizeof *was, &n, NULL) || n != sizeof *was) memset(was, 0, sizeof *was);
        SetFilePointer(f, 0, NULL, FILE_BEGIN);
        if (WriteFile(f, fresh, sizeof *fresh, &n, NULL) && n == sizeof *fresh) m = CreateFileMappingA(f, NULL, PAGE_READWRITE, 0, sizeof *fresh, NULL);
    }
    if (m) at_driver = MapViewOfFile(m, FILE_MAP_WRITE, 0, 0, sizeof *fresh);
#else
    int f = open(at_driver_path, O_RDWR | O_CREAT | O_CLOEXEC, 0600), held = 0;
    for (int k = 0; f >= 0 && !held && k < (vk_warm_only() ? 100 : 1); k++) {
        if (k) Sleep(100);
        held = !flock(f, LOCK_EX | LOCK_NB);
    }
    if (held) {
        if (pread(f, was, sizeof *was, 0) != (ssize_t)sizeof *was) memset(was, 0, sizeof *was);
        if (pwrite(f, fresh, sizeof *fresh, 0) == (ssize_t)sizeof *fresh) {
            void *p = mmap(NULL, sizeof *fresh, PROT_READ | PROT_WRITE, MAP_SHARED, f, 0);
            if (p != MAP_FAILED) at_driver = p;
        }
    }
#endif
    if (!at_driver) fprintf(stderr, "[vulkan] warm start: %s could not be opened: a crash of the driver will not be known by name\n", at_driver_path);
    if (was->magic != AT_DRIVER_MAGIC || was->driver != lost_driver || was->list != fresh->list) memset(was, 0, sizeof *was);
}
static void suspect_mark(u64 v, LONG state) {
    for (u32 i = 0; i < warm_nrecords; i++) {
        const WarmRecord *r = &warm_records[i];
        if (!rec_is(r, v) || warm_taken[i] == 6 || warm_taken[i] == SUSPECT) continue;
        if (state == SUSPECT) {
            if (nsuspect_recs >= SUSPECTS) continue;
            suspect_recs[nsuspect_recs++] = i;
        }
        warm_taken[i] = state;
        if (state == 6 && vk_warm_only()) done_put(i);
        if (state == 6) fprintf(stderr, "[vulkan] warm start: passed over, the graphics driver stops at it: %s vs %016llx ps %016llx (sum %08x)\n",
                                r->kind == 1 ? "pipeline" : "compute program", (unsigned long long)r->vs.hash,
                                (unsigned long long)(r->kind == 1 && r->ps.stage != ~0u ? r->ps.hash : 0), r->sum);
    }
}
static void ready_write(void);
/* (the pass, as a round begins; before: records that stay done, made: those the last round left really made, also where nothing keeps them yet)
 * 1: the rounds before it got nowhere. */
static int rounds_stuck(int died, u32 before, u32 made) {
    const AtDriver *was = &at_driver_was;
    at_driver->before = before;
    at_driver->most = made > was->most ? made : was->most;
    at_driver->idle = !died || before > was->before || made > was->most ? 0 : was->idle + 1;
    at_driver->named = !died || made > was->most ? 0 : was->named + 1;
    return at_driver->idle >= PASS_ROUNDS_IDLE || at_driver->named >= PASS_ROUNDS_NAMED || nguilty > GIVE_UP_MAX;
}
/* (the pass) Its round is only for this: what no round has done is left out from now on, by name. More than GIVE_UP_MAX, and it has failed. */
static void pass_give_up(void) {
    u32 left = 0;
    for (u32 i = 0; i < warm_nrecords; i++) left += !done_has(i);
    int ready = nguilty + left <= GIVE_UP_MAX;
    if (ready) {
        nsuspects = 0;
        for (u32 i = 0; i < warm_nrecords; i++)
            if (!done_has(i)) {
                u64 v = warm_records[i].kind == 2 ? warm_records[i].vs.hash : warm_records[i].sum;
                if (!sum_known(guilty_sums, nguilty, v)) guilty_sums[nguilty++] = v;
                suspect_mark(v, 6);
            }
        pass_over_write();
        at_driver->magic = 0;
        ready_write();
        load_safe_over();
        fprintf(stderr, "[vulkan] warm only: ready, %u given up: the graphics driver stops at them each time\n", nguilty);
    } else fprintf(stderr, "[vulkan] warm only: the graphics driver stops each time, %u of the %u listed are not done, %u found to leave out\n", left, warm_nrecords, nguilty);
    fflush(stderr);
    ExitProcess(ready ? 0 : PASS_GAVE_UP);
}
/* (warm_start, before the threads) */
static void suspects_open(void) {
    const char *e = getenv("SSBU_VK_PASS_DIED"), *c = getenv("SSBU_VK_PASS_CLEAN");
    int pass = vk_warm_only(), died = pass && e && *e == '1', clean = pass && c && *c == '1';
    if (clean) { DeleteFileA(pass_over_path); load_safe_over(); }
    pass_over_read();
    at_driver_open();
    AtDriver *was = &at_driver_was;
    if (clean) memset(was, 0, sizeof *was);
    if (pass && !at_driver) {   /* (without it a crash would come again for ever) */
        fprintf(stderr, "[vulkan] warm only: nothing can be noted in the shader folder\n");
        ExitProcess(PASS_GAVE_UP);
    }
    u32 busy = 0;
    u64 last = 0;
    for (u32 i = 0; i < MAKING_SLOTS && !was->ended; i++) if (was->sum[i]) { busy++; last = was->sum[i]; }
    int alone = busy == 1 && was->alone;
    if (busy == 1 && (died || (alone && was->last_alone == last))) {
        if (nguilty < SUSPECTS && !sum_known(guilty_sums, nguilty, last)) guilty_sums[nguilty++] = last;
        u32 k = 0;
        for (u32 i = 0; i < nsuspects; i++) if (suspect_sums[i] != last) suspect_sums[k++] = suspect_sums[i];
        nsuspects = k;
    } else
        for (u32 i = 0; i < MAKING_SLOTS && busy; i++)
            if (was->sum[i] && nsuspects < SUSPECTS && !sum_known(suspect_sums, nsuspects, was->sum[i]) && !sum_known(guilty_sums, nguilty, was->sum[i]))
                suspect_sums[nsuspects++] = was->sum[i];
    if (busy) fprintf(stderr, "[vulkan] warm start: the last one ended with %u pipelines at the graphics driver%s\n", busy, load_safe ? "" : ": they are made last, one at a time");
    if (at_driver && alone) at_driver->last_alone = last;
    if (pass) {
        u32 before = 0, made = 0;
        if (driver_keeps() || pipeline_cache_kept)   /* (else they were in our file, and it is gone) */
            for (u32 i = 0; i < DONE_WORDS; i++) at_driver->done[i] = was->done[i];
        for (u32 i = 0; i < warm_nrecords; i++) {
            int guilty = nguilty && rec_guilty(&warm_records[i]);
            made += !guilty && i / 32 < DONE_WORDS && (was->done[i / 32] >> (i & 31) & 1);
            if (guilty) done_put(i);   /* (decided: that is getting further too, but not for ever: rounds_stuck) */
        }
        for (u32 i = 0; i < warm_nrecords; i++) before += done_has(i);
        int stuck = rounds_stuck(died, before, made);
        fprintf(stderr, "[vulkan] warm only, done before: %u\n", before);
        fflush(stderr);
        if (stuck) pass_give_up();
        InterlockedExchange(&done_new, 0);
    }
    pass_over_write();
    for (u32 i = 0; i < nguilty; i++) suspect_mark(guilty_sums[i], 6);
    for (u32 i = 0; i < nsuspects; i++) suspect_mark(suspect_sums[i], load_safe || (!load_all() && !pass) ? 7 : SUSPECT);   /* (not all loaded: left out, and nothing waits for them) */
    InterlockedExchange(&suspects_left, (LONG)nsuspect_recs);
}
/* (pass_run, the warm threads waiting) What the pass found is this process's too, and goes into the file it writes. */
static void pass_over_again(void) {
    if (!pass_over_path[0]) return;
    pass_over_read();
    for (u32 i = 0; i < nguilty; i++) suspect_mark(guilty_sums[i], 6);
}
/* (the last warm thread out: every other record is made) */
static void suspects_make(void) {
    if (vk_warm_only() && done_new > PASS_FRESH) {   /* (a driver that crashes after so many in one process would crash on an innocent one: a new process) */
        fprintf(stderr, "[vulkan] warm only: %u pipelines are left for a process of their own\n", nsuspect_recs);
        InterlockedExchange(&pass_again, 1);
        InterlockedExchange(&suspects_left, 0);
        return;
    }
    if (at_driver) InterlockedExchange(&at_driver->alone, 1);
    u32 made = 0;
    for (; made < nsuspect_recs && !warm_stopped; made++) {
        u32 i = suspect_recs[made];
        InterlockedExchange(&warm_taken[i], warm_do(i, !vk_warm_only()));
        InterlockedIncrement(&warm_ndone);
    }
    if (at_driver) InterlockedExchange(&at_driver->alone, 0);
    if (!warm_stopped) {
        nsuspects = 0;
        pass_over_write();
        fprintf(stderr, "[vulkan] warm start: the %u that were at the driver as an earlier one ended are made, one at a time: none of them is to blame\n", made);
    }
    InterlockedExchange(&suspects_left, 0);
}
/* (warm_start, load_all) The last starts in a row that ended while they loaded, *tries of them: too many, and from now on most is left out. */
static void load_ended(int *tries) {
    load_tries = *tries;
    if (*tries < LOAD_SAFE_AFTER || vk_warm_only()) return;
    load_safe_write();
    load_safe = 1;
    DeleteFileA(warm_marker);
    *tries = 0;
}
static void load_safe_mark(void) {
    for (u32 i = 0; i < warm_nrecords; i++) warm_taken[i] = 7;
    for (u32 k = 0; k < warm_groups[WG_BOOT].n; k++) warm_taken[warm_groups[WG_BOOT].idx[k]] = 0;
    fprintf(stderr, "[vulkan] load all: OFF, %s: only the menus' %u are loaded, until Prepare Shaders has been through\n",
            shaders_anyway() ? "played without the preparation" : load_tries ? "the last starts ended while they loaded" : "an earlier start or preparation failed", warm_groups[WG_BOOT].n);
}

static LONG warm_take(WarmGroup *g) {
    if (g->next >= (LONG)g->n) return -1;
    LONG k = InterlockedIncrement(&g->next) - 1;
    return k < (LONG)g->n ? (LONG)g->idx[k] : -1;
}
/* The next record to make, and its group: the boot group's, the newest match's groups', common's, then (no fight on) the
 * match's "maybe" ones', the likely ones', the rest's and the others'. -1: none now (a fight is on, and only other groups'
 * are left); -2: none left (a pair not played or picked is not left: it waits for its stage, vk_match_want, which starts
 * the threads again). (The maybe groups not during a fight either: a Captain Falcon - Mario match made Mario's 379 in its
 * first seconds, two frames of 27 and 37 ms.) */
static LONG warm_next(u32 *group) {
    LONG i;
    if (warm_parked == 2 && !warm_urgent) return -1;   /* (none at all while the games agree on a match) */
    if ((i = warm_take(&warm_groups[WG_BOOT])) >= 0) { *group = WG_BOOT; return i; }
    int fight = !warm_urgent && (fight_now() || warm_parked);   /* (parked: a match loads, or is on) */
    for (int maybe = 0; maybe < 2 - fight; maybe++) {   /* (the groups a match wants, the newest first; its "maybe" ones after common) */
        if (maybe && (i = warm_take(&warm_groups[WG_COMMON])) >= 0) { *group = WG_COMMON; return i; }
        for (;;) {
            u32 best = 0;
            LONG bw = 0;
            for (u32 g = 2; g < warm_ngroups; g++)
                if (warm_group_probable(&warm_groups[g]) == maybe && warm_groups[g].wanted > bw && warm_groups[g].next < (LONG)warm_groups[g].n && warm_group_here(&warm_groups[g])) {
                    best = g;
                    bw = warm_groups[g].wanted;
                }
            if (!bw) break;
            if ((i = warm_take(&warm_groups[best])) >= 0) { *group = best; return i; }
        }
    }
    if ((i = warm_take(&warm_groups[WG_COMMON])) >= 0) { *group = WG_COMMON; return i; }   /* (in a fight too, as before) */
    for (; !fight;) {   /* (the likely ones: a stage the stage screen picked, then the fighters and stages picked most) */
        u32 best = 0;
        LONG bl = 0;
        for (u32 g = 2; g < warm_ngroups; g++)
            if (warm_groups[g].likely > bl && warm_groups[g].next < (LONG)warm_groups[g].n && warm_group_here(&warm_groups[g])) { best = g; bl = warm_groups[g].likely; }
        if (bl < WARM_HINT || warm_urgent)   /* (before the fighters played before; while a match waits, before a fighter the cursor only went over) */
            for (u32 g = 2; g < warm_ngroups; g++)
                if (warm_groups[g].kind == WG_REST && warm_group_here(&warm_groups[g]) && (i = warm_take(&warm_groups[g])) >= 0) { *group = g; return i; }
        if (!bl) break;
        if ((i = warm_take(&warm_groups[best])) >= 0) { *group = best; return i; }
    }
    /* (The records in no group come next, with the other fighters' and stages': not while a fight is on, and no match
     * waits for them. A match used to: on a Radeon 760M with the whole SPIR-V cache prepared that was 5,509 pipelines,
     * the 120 s limit, the game frozen before the stage loaded - #428.) */
    for (u32 g = 2; g < warm_ngroups && !fight; g++)
        if (warm_groups[g].kind == WG_REST && warm_group_here(&warm_groups[g]) && (i = warm_take(&warm_groups[g])) >= 0) { *group = g; return i; }
    while (!fight && redo_next < (LONG)warm_nrecords) {   /* (noted_probe's) */
        if ((i = InterlockedIncrement(&redo_next) - 1) < (LONG)warm_nrecords && !warm_taken[i]) { *group = warm_ngroups; return i; }
    }
    int left = redo_next < (LONG)warm_nrecords;
    for (u32 g = 2; g < warm_ngroups && !left; g++) left = warm_group_open(&warm_groups[g]);
    if (!left) return -2;
    if (fight) return -1;
    for (u32 g = 2; g < warm_ngroups; g++)
        if (warm_group_open(&warm_groups[g]) && warm_group_here(&warm_groups[g]) && (i = warm_take(&warm_groups[g])) >= 0) { *group = g; return i; }
    return -1;
}

/* (any fight's, or those of a fighter or stage under a select screen's cursor, are left: a match would wait for them; not during a fight) */
static int warm_hinted(void) {
    if (again_left) return 1;
    if (fight_now() || warm_parked) return 0;
    if (warm_ngroups > WG_COMMON && warm_groups[WG_COMMON].next < (LONG)warm_groups[WG_COMMON].n) return 1;
    for (u32 g = 2; g < warm_ngroups; g++)
        if (warm_groups[g].kind == WG_REST && warm_groups[g].next < (LONG)warm_groups[g].n && warm_group_here(&warm_groups[g])) return 1;
    for (u32 g = 2; g < warm_ngroups; g++)
        if (warm_groups[g].likely >= WARM_HINT && warm_groups[g].next < (LONG)warm_groups[g].n) return 1;
    return 0;
}

static int warm_work_left(void) {
    if (again_left || redo_next < (LONG)warm_nrecords) return 1;
    for (u32 g = 0; g < warm_ngroups; g++)
        if (warm_group_open(&warm_groups[g])) return 1;
    return 0;
}

/* (the threads that work behind the menus too, not only while something waits for the list: an id below warm_threads_bg,
 * or a resting one that took over when none of those was left, so a pair wanted later is made without a wait) */
static volatile LONG warm_workers;
/* The shader loading's progress before the game's first present too (from there on vk_warm_gate shows it): the window and its
 * animation are there a second after the start, the first present only once the game has loaded its own things - 8 s, and 90 s
 * were seen on a busy PC - and until then nothing said what was going on. Only once the loading has taken WARM_NOTE_AFTER_MS:
 * a start whose pipelines the driver has is through in two seconds, and shows no number as before. */
#define WARM_NOTE_AFTER_MS 2000
static SRWLOCK warm_note_lock = SRWLOCK_INIT;
static int warm_note_over;   /* (under the lock: the first present has come, or every first needed record is made) */
static void warm_note_early(void) {
    static int last = -1;
    const WarmGroup *b = &warm_groups[WG_BOOT];
    if (warm_note_over || !warm_ngroups || !b->n || (rt_clock_ns() - warm_t0) / 1000000 < WARM_NOTE_AFTER_MS || !TryAcquireSRWLockExclusive(&warm_note_lock)) return;
    if (!warm_note_over) {
        int pct = (int)((long long)b->done * 100 / b->n);
        char note[64];
        if (pct >= 100) {
            warm_note_over = 1;
            if (last >= 0) display_loading_note(NULL);
        } else if (pct != last) {
            snprintf(note, sizeof note, "Shaders %d%%", pct);
            display_loading_note(note);
            last = pct;
        }
    }
    ReleaseSRWLockExclusive(&warm_note_lock);
}
static void warm_note_end(void) {   /* (vk_warm_gate: the note is its own from here) */
    AcquireSRWLockExclusive(&warm_note_lock);
    warm_note_over = 1;
    display_loading_note(NULL);
    ReleaseSRWLockExclusive(&warm_note_lock);
}

/* The versions before made a program that never ends for a jump table of zeros, and kept it under a file name of its own
 * (table hash 0): one found says that it has happened on this PC. The names are the vertex programs with a jump table. */
static void jump_table_old_files(void) {
    static const u64 programs[] = {0x02fe5c225f10059aull, 0x2c90ed408c991a3full, 0x3f35532e040f5b8dull, 0x9975cf71ebe9d910ull, 0xeb0793bfab6755c9ull, 0x4fefe7d7cd14ee76ull};
    for (u32 i = 0, found = 0; i < sizeof programs / sizeof *programs; i++) {
        char path[1200];
        shader_cache_file_spv_v(path, sizeof path, cache_dir(), spv_version(), SHADER_VERTEX, programs[i], 0, 0, spirv_glslang_version());
        if (GetFileAttributesA(path) != INVALID_FILE_ATTRIBUTES)
            fprintf(stderr, "[vulkan] jump table of zeros: program %016llx, a file from an earlier start; %u so far\n", (unsigned long long)programs[i], ++found);
    }
}

/* (load_all, the last thread out) Listed = ready + those named here, one line each: what a match may still lack. */
static void load_all_told(void) {
    u32 ready = 0, n[4] = {0}, said = 0, not_here = 0;
    const char *const why[4] = {"its program has no file", "the driver refused it", "the driver stops at it", pass_failed ? "the preparation failed" : load_safe ? "left out this time" : "no room for it"};
    for (u32 i = 0; i < warm_nrecords; i++) {
        const WarmRecord *r = &warm_records[i];
        LONG t = warm_taken[i];
        if (t == LEFT_OUT) { not_here++; continue; }   /* (no draw asks the driver for it: nothing is missing) */
        const WarmShader *p = t == 8 ? warm_find(&r->vs) : NULL, *q = t == 8 && r->ps.stage != ~0u ? warm_find(&r->ps) : NULL;
        int bad = t == 9 || (p && p->refused) || (q && q->refused) ? 1 : t == 8 ? 0 : t == 6 ? 2 : t == 3 || (t == 2 && (r->kind != 1 || (warm_pipe[i] && warm_pipe[i]->state == 1))) ? -1 : t == 2 ? 1 : 3;
        if (bad < 0) { ready++; continue; }
        n[bad]++;
        if (said++ < 400)
            fprintf(stderr, "[vulkan] load all: missing %s vs %016llx ps %016llx/%08x (sum %08x): %s\n", r->kind == 1 ? "pipeline" : "compute program",
                    (unsigned long long)r->vs.hash, (unsigned long long)(r->kind == 1 && r->ps.stage != ~0u ? r->ps.hash : 0), r->kind == 1 ? r->ps.vs_outputs : 0, r->sum, why[bad]);
    }
    fprintf(stderr, "[vulkan] load all: %u of %u listed are ready; %u without a file, %u refused, %u the driver stops at, %u not loaded; %ld compiled anew; private memory %llu MB more\n",
            ready, warm_nrecords - not_here + warm_dropped, n[0], n[1], n[2], n[3] + warm_dropped, (long)compiled_anew, (unsigned long long)((private_bytes() - warm_bytes0) >> 20));
}

/* (Prepare Shaders' pass) A record another thread is at: a compute program, up to 5 s. This thread goes on with the next one and
 * counts it in its group once it is made, at the latest as it ends, where it used to stand still: two of four processors for the
 * first 38 s. The game's own threads wait as ever, and Windows' pass too. */
#define WARM_PASSED 64
typedef struct WarmPassed { LONG i; u32 g; } WarmPassed;
static int warm_pass_by(void) {
#ifdef _WIN32
    return 0;
#else
    return vk_warm_only();
#endif
}
static u32 warm_passed_count(WarmPassed *p, u32 n, int all) {
    u32 k = 0;
    for (u32 j = 0; j < n; j++) {
        while (all && warm_taken[p[j].i] == 1) Sleep(1);
        if (warm_taken[p[j].i] == 1) p[k++] = p[j];
        else if (p[j].g < warm_ngroups) InterlockedIncrement(&warm_groups[p[j].g].done);
    }
    return k;
}

static DWORD WINAPI warm_main(void *arg) {
    u32 id = (u32)(uintptr_t)arg;
    int worker = id < warm_threads_bg;
    WarmPassed passed[WARM_PASSED];
    u32 npassed = 0;
    /* (Prepare Shaders' last pipelines: two threads begin with the compute programs, up to 5 s each, which would otherwise be what
     * the step ends on, a few threads busy and the others done. Their groups find them made.) */
    static volatile LONG compute_next;
    if (id < 2 && vk_warm_only() && !warm_first_only)
        for (LONG i; (i = InterlockedIncrement(&compute_next) - 1) < (LONG)warm_nrecords;)
            if (warm_records[i].kind == 2 && !InterlockedCompareExchange(&warm_taken[i], 1, 0)) {
                InterlockedExchange(&warm_taken[i], warm_do((u32)i, 0));
                InterlockedIncrement(&warm_ndone);
            }
again:
    for (;;) {
        if (!worker && id >= (warm_urgent ? warm_threads_wait : warm_threads_pick > warm_threads_bg && warm_hinted() ? warm_threads_pick : warm_threads_bg)) {   /* (this thread rests: nothing waits for the list) */
            Sleep(25);
            if (!warm_work_left()) break;
            if (!warm_workers && InterlockedCompareExchange(&warm_workers, 1, 0) == 0) worker = 1;   /* (no worker left: this one) */
            continue;
        }
        if (npassed) npassed = warm_passed_count(passed, npassed, 0);
        u32 g = 0, a;
        InterlockedIncrement(&warm_busy);   /* (before it takes one: memory_cleanup waits until no thread is at one) */
        if ((warm_parked != 2 || warm_urgent) && again_take(&a)) {
            pipe_make_ns = 0;
            marker_put();
            LONG got = warm_do(a & ~AGAIN_KEEP, (a & AGAIN_KEEP) != 0);
            if (probe_left > 0) noted_probe();
            InterlockedExchange(&warm_taken[a & ~AGAIN_KEEP], got);
            InterlockedDecrement(&again_left);
            InterlockedDecrement(&warm_busy);
            continue;
        }
        LONG i = warm_next(&g);
        if (i < 0) InterlockedDecrement(&warm_busy);
        if (i == -2) break;
        if (i == -1) { marker_rest(); Sleep(25); continue; }
        /* (A record in another group too, taken there first, counts as done here once it is made: a match does not stop
         * waiting while its pipeline is still being compiled; one given back meanwhile is asked for again, match_pipelines_wait) */
        int keep = !warm_give_back || g == WG_BOOT || g == WG_COMMON || (g < warm_ngroups && warm_groups[g].wanted && warm_groups[g].wanted >= warm_match_seq) ||
                   (g < warm_ngroups && warm_groups[g].kind == WG_REST && warm_kept < (LONG)WARM_KEEP_REST);
        LONG was = InterlockedCompareExchange(&warm_taken[i], 1, 0);
        if (was == 0 || (keep && was == 3 && !vk_warm_only() && InterlockedCompareExchange(&warm_taken[i], 1, 3) == 3)) {
            marker_put();
            LONG got = warm_do((u32)i, keep);
            InterlockedExchange64(&warm_made_ms, (LONG64)GetTickCount64());
            InterlockedExchange(&warm_taken[i], got);
            if (!was) InterlockedIncrement(&warm_ndone);   /* (records, once each) */
            InterlockedDecrement(&warm_busy);
        } else {
            InterlockedDecrement(&warm_busy);
            if (warm_taken[i] == 1 && npassed < WARM_PASSED && warm_pass_by()) { passed[npassed++] = (WarmPassed){i, g}; continue; }
            while (warm_taken[i] == 1) Sleep(1);
        }
        if (g < warm_ngroups) InterlockedIncrement(&warm_groups[g].done);   /* (not: one of no group, noted_probe's) */
        warm_note_early();
    }
    npassed = warm_passed_count(passed, npassed, 1);
    if (worker) { InterlockedDecrement(&warm_workers); worker = 0; }
    if (!InterlockedDecrement(&warm_running)) {
        /* (the last one out: a pair wanted since this thread found nothing left is made by it - vk_match_want saw threads
         * still running, so it started none; or warm_wake has just started others, which then own the marker) */
        if (warm_work_left()) {
            if (InterlockedCompareExchange(&warm_running, 1, 0) == 0) {
                InterlockedIncrement(&warm_workers);
                worker = 1;
                goto again;
            }
            return 0;
        }
        static volatile LONG suspects_on;
        if (suspects_left && !InterlockedExchange(&suspects_on, 1)) {
            InterlockedIncrement(&warm_running);
            suspects_make();
            if (InterlockedDecrement(&warm_running)) return 0;
        }
        AcquireSRWLockExclusive(&warm_marker_lock);   /* (not after warm_wake has written it again for its threads) */
        int restarted = warm_running != 0;
        if (!restarted) { DeleteFileA(warm_marker); InterlockedExchange(&marker_on, 0); }
        ReleaseSRWLockExclusive(&warm_marker_lock);
        if (restarted) return 0;
        jump_table_old_files();
        fprintf(stderr, "[vulkan] warm start: %lld programs loaded and %lld pipelines made of %u listed in %.1f s (%ld left out%s; at %.1f s)\n",
                (long long)vk_stat_warm_loaded, (long long)vk_stat_warm_pipelines, warm_nrecords, (rt_clock_ns() - warm_t0) / 1e9, (long)warm_left,
                warm_stopped ? ": the memory budget, SSBU_SHADER_PREWARM_MB" : "", rt_now_ns() / 1e9);
        fprintf(stderr, "[vulkan] warm start: %ld pipelines kept in memory, %ld in the driver's cache alone; %ld shader modules given back\n",
                (long)warm_kept, (long)warm_given, (long)mod_given);
        if (load_all()) load_all_told();
        if (driver_keeps() && !vk_warm_only()) warm_note_made();
        else InterlockedExchange(&made_due, !vk_warm_only());   /* (the game: with the next save; the pass: vk_warm_only_run) */
        fprintf(stderr, "[vulkan] warm start, the records left out: %ld whose programs had no SPIR-V file (%ld programs; translated at their first use "
                "instead), %ld over the memory budget, %ld with the pipeline table full, %ld whose program the game was still making; %ld the game "
                "drew with first; %lld pipelines the driver could not make\n", (long)(warm_left - warm_left_budget - warm_left_full), (long)warm_left_file,
                (long)warm_left_budget, (long)warm_left_full, (long)warm_left_busy, (long)warm_found, (long long)vk_stat_pipeline_failures);
    }
    return 0;
}

/* The warm threads started: warm_running set to n by the caller (from 0), the marker written (a driver crash in them is
 * noted there: warm_crash_note). Below the makers' priority. */
static void warm_threads_go(u32 n, int first) {
    AcquireSRWLockExclusive(&warm_marker_lock);
    InterlockedExchange64(&warm_made_ms, (LONG64)GetTickCount64());
    int mark = marker_write();
    InterlockedExchange(&marker_on, 1);
    ReleaseSRWLockExclusive(&warm_marker_lock);
    if (!mark) fprintf(stderr, "[vulkan] warm start: no marker file (%s): one that does not finish will not be noticed\n", warm_marker);
    for (u32 i = 0; i < n; i++) {
        if (i < warm_threads_bg) InterlockedIncrement(&warm_workers);
        HANDLE t = compile_thread(64ull << 20, STACK_SIZE_PARAM_IS_A_RESERVATION, warm_main, (void *)(uintptr_t)i);   /* (SSBU_VK_STACK_LANDING) */
        if (!t) {
            if (i < warm_threads_bg) InterlockedDecrement(&warm_workers);
            if (!InterlockedDecrement(&warm_running)) {   /* (no thread at all: at the start, nothing is loaded) */
                if (first) warm_shader_slots = 0;
                InterlockedExchange(&suspects_left, 0);
                DeleteFileA(warm_marker);
            }
            continue;
        }
        SetThreadPriority(t, THREAD_PRIORITY_BELOW_NORMAL);
        CloseHandle(t);
    }
}

/* "<list>.made": which records this card's driver has in its own cache, noted once every group has been through, for this
 * program's path, shader files and driver. The next start makes the menus' and any fight's as ever and the others only for
 * their match (or as a select screen's cursor is on them); anything else than it says, and all are made once more. Written after
 * the cache file that holds them (made_due), or at once where the driver keeps them itself. After those n, the nofile ones that could
 * not be made as one of their programs has no file here: they are no sign of a new list (rest_known). */
typedef struct MadeHead { char magic[8]; u32 spv, glslang, vendor, device, driver, path, n, nofile; } MadeHead;
static void made_head(MadeHead *h) {
    char exe[1200] = "";
    GetModuleFileNameA(NULL, exe, sizeof exe - 1);
    for (char *c = exe; *c; c++) if (*c >= 'A' && *c <= 'Z') *c += 32;
    memset(h, 0, sizeof *h);
    memcpy(h->magic, "OSMADE1", 8);
    h->spv = spv_version(); h->glslang = spirv_glslang_version(); h->vendor = limits_vendor; h->device = limits_device; h->driver = lost_driver;
    h->path = desc_hash(exe, strlen(exe) & ~3u);
}
static void made_path(char *path, size_t size) { snprintf(path, size, "%s/vulkan_%04x_%04x.warm.made", cache_dir(), limits_vendor, limits_device); }
/* "<list>.ready": every listed pipeline has been given to this card's driver once, by the pass or by a game that loaded them all: for this
 * program's path, shader files, driver and shipped list. Written when the file of ours that holds them is (made_due), or at once where the
 * driver keeps them itself. Without it the game has the pass made before it loads (pass_wanted). */
static void ready_head(MadeHead *h) {
    made_head(h);
    memcpy(h->magic, "OSREADY", 8);
    h->n = ship_sum;
}
static void ready_path(char *path, size_t size) { snprintf(path, size, "%s/vulkan_%04x_%04x.warm.ready", cache_dir(), limits_vendor, limits_device); }
static int ready_read(void) {
    char path[1200];
    size_t size = 0;
    MadeHead h;
    ready_path(path, sizeof path);
    ready_head(&h);
    u8 *have = read_file(path, &size);
    int same = have && size == sizeof h && !memcmp(have, &h, sizeof h);
    free(have);
    return same && (driver_keeps() || pipeline_cache_kept);   /* (else they were in our file, and it is gone) */
}
static void ready_write(void) {
    char path[1200];
    MadeHead h;
    if (warm_stopped || load_safe) return;
    ready_path(path, sizeof path);
    ready_head(&h);
    write_file(path, &h, sizeof h);
}
static int sum_order(const void *a, const void *b) { u32 x = *(const u32 *)a, y = *(const u32 *)b; return x < y ? -1 : x > y; }
static void warm_note_made(void) {
    if (load_all()) { ready_write(); return; }
    if (!warm_give_back || warm_stopped || warm_first_only) return;
    for (u32 g = 0; g < warm_ngroups; g++)
        if (warm_groups[g].next < (LONG)warm_groups[g].n && warm_groups[g].kind != WG_PAIR) return;
    u8 *out = malloc(sizeof(MadeHead) + 4 * (size_t)warm_nrecords);
    if (!out) return;
    MadeHead h;
    made_head(&h);
    u32 *sums = (u32 *)(out + sizeof h);
    for (u32 i = 0; i < warm_nrecords; i++)
        if (warm_records[i].kind == 1 && (warm_taken[i] == 2 || warm_taken[i] == 3 || warm_taken[i] == 5)) sums[h.n++] = warm_records[i].sum;
    for (u32 i = 0; i < warm_nrecords; i++)
        if (warm_records[i].kind == 1 && warm_taken[i] == 8) sums[h.n + h.nofile++] = warm_records[i].sum;
    memcpy(out, &h, sizeof h);
    char path[1200];
    made_path(path, sizeof path);
    write_file(path, out, sizeof h + 4 * ((size_t)h.n + h.nofile));
    free(out);
}
/* (warm_start, before the threads) careful: the last starts did not finish - the others are left to their matches this time. */
static void warm_noted(int careful) {
    char path[1200];
    size_t size = 0;
    made_path(path, sizeof path);
    u8 *file = read_file(path, &size);
    MadeHead want, have = {0};
    made_head(&want);
    if (file && size >= sizeof have) memcpy(&have, file, sizeof have);
    want.n = have.n; want.nofile = have.nofile;
    u32 *sums = NULL, *nofile = NULL, n = 0, told = 0;
    if (!driver_keeps() && !pipeline_cache_kept) want.n = ~have.n;   /* (they were in our file, and it is gone) */
    if (file && !memcmp(&want, &have, sizeof have) && size == sizeof have + 4 * ((size_t)have.n + have.nofile)) {
        sums = (u32 *)(file + sizeof have); n = have.n; nofile = sums + n;
        qsort(sums, n, 4, sum_order);
        qsort(nofile, have.nofile, 4, sum_order);
    }
    if (n) {   /* (those in no group that the note lacks: a few are ones added in play, which the driver has; a list with many new ones has not been through the pass) */
        u32 lack = 0;
        for (u32 g = WG_COMMON + 1; g < warm_ngroups; g++)
            for (u32 k = 0; warm_groups[g].kind == WG_REST && k < warm_groups[g].n; k++) {
                const WarmRecord *r = &warm_records[warm_groups[g].idx[k]];
                lack += r->kind == 1 && !bsearch(&r->sum, sums, n, 4, sum_order) && !bsearch(&r->sum, nofile, have.nofile, 4, sum_order);
            }
        rest_known = lack <= REST_LACK_MAX;
        if (!rest_known && rest_outside()) fprintf(stderr, "[vulkan] warm start: %u of the pipelines in no group are new since the launcher's pass: left to it, or to their match\n", lack);
    }
    if (n || careful) {
        for (u32 g = WG_COMMON + 1; g < warm_ngroups; g++) {
            WarmGroup *w = &warm_groups[g];
            u32 all = 1;
            if (w->kind == WG_REST && !careful) continue;   /* (kept: made at every start, as the menus') */
            for (u32 k = 0; k < w->n; k++) {
                u32 i = w->idx[k];
                if (warm_records[i].kind == 1 && (careful || bsearch(&warm_records[i].sum, sums, n, 4, sum_order))) warm_taken[i] = 5;
                else all = 0;
            }
            if (all) w->next = w->done = (LONG)w->n;
        }
        for (u32 g = WG_BOOT; g <= WG_COMMON; g++)   /* (these are made at every start) */
            for (u32 k = 0; k < warm_groups[g].n; k++) warm_taken[warm_groups[g].idx[k]] = 0;
        for (u32 i = 0; i < warm_nrecords; i++) told += warm_taken[i] == 5;
        if (!careful && told >= 4 * PROBES) {
            probe_left = PROBES;
            for (u32 i = 0, k = 0, seen = 0; i < warm_nrecords && k < PROBES; i++)
                if (warm_taken[i] == 5 && seen++ == k * (told / PROBES)) { warm_taken[i] = 4; InterlockedIncrement(&again_left); again_put(i); k++; }
        }
        fprintf(stderr, "[vulkan] warm start: %u pipelines %s: left to their match\n", told, careful ? "not looked at after starts that did not finish" : "are in the driver's cache already");
    }
    free(file);
}
/* A group wanted after the warm threads ended (a pair: Fountain of Dreams picked late in a session): they start again.
 * (Threads still running take it themselves: the workers, or a resting one when no worker is left.) */
static void warm_wake(void) {
    if (!warm_ngroups || warm_running || warm_stopped || !warm_work_left()) return;
    if (InterlockedCompareExchange(&warm_running, (LONG)warm_threads_all, 0) != 0) return;
    fprintf(stderr, "[vulkan] warm start: started again for a stage's pipelines\n");
    warm_threads_go(warm_threads_all, 0);
}

/* ---- the shader loading: the first present waits for the warm start ----------------------------------------
 * As a PC game compiles its pipelines behind a loading screen: the boot group's pipelines (the menus'; every record
 * without a groups file) are made before the game's first frame, with "Shaders N%" beside the loading animation,
 * by every warm thread; they go into our pipeline cache, so the next start has them in a second. A pipeline not made
 * yet when the game first draws with it is made then, and that draw waits (a hitch). SSBU_SHADER_PREWARM_WAIT=0: no
 * wait; N: N seconds at most (as Direct3D 11's). */
void watchdog_pause(int on);   /* debug_watchdog.c */
static int warm_group_left(const WarmGroup *g) { return g->done < (LONG)g->n; }
static int pipeline_cache_save(u32 wait_ms, int firm, int changed);
static int pass_save_left;   /* (the pass: a game started as it saved, its file was not put in place) */
/* SSBU_VK_WARM_ONLY=1 (tools/shader_aot.py, after Prepare Shaders has every SPIR-V file; with SSBU_HEADLESS=1): this
 * start only fills the graphics driver's own pipeline cache, then ends. The driver keeps its compiled pipelines by the
 * program's path (gpu_nvcache.c), so a new install's first starts compiled them while the player waited: 18 s before the
 * first frame, up to 120 s before each of the first matches, and whatever the memory budget left out at its first draw
 * (measured 2026-11-17, RTX 2080 SUPER: 7,900 pipelines in 150 s on 10 threads, 5,600 never made). Here every listed
 * pipeline is made once, no memory budget (each is given back at once: the driver's cache has it), all threads; a game
 * started meanwhile ends this at once (it holds GAME_RUNNING), and what was made stays made. The same exe at the same
 * path then finds them in milliseconds.
 * SSBU_VK_WARM_FIRST=1 with it: the menus', any fight's and those any match may draw (in no fighter's or stage's group) alone,
 * 4,900 of the shipped 19,278 records; a match's fighters' and stage's it waits for itself, a second or two (gfx_match_wait),
 * until the whole pass has been through behind the launcher. The game can be played ("the menus' made", which the tool reads)
 * once the menus' are there and SSBU_VK_WARM_FIRST_S seconds have gone by: what the player waits for has a length of its own
 * (tools/shader_aot.py FIRST_STEP_S), and a slower PC has made fewer by then. Without a groups file, every record. */
#define GAME_RUNNING "Local\\ssbu-game-running"   /* (gpu_d3d11.c's WARM_GAME; tools/shader_aot.py pauses for it) */
#ifndef _WIN32   /* (Linux: <cache>/game.lock, which every game holds shared while it runs: gpu_d3d11.c WARM_GAME_LOCK) */
static int game_lock_fd = -1;
static void game_lock_hold(void) {
    char path[1200];
    if (game_lock_fd >= 0) return;
    snprintf(path, sizeof path, "%s/game.lock", cache_dir());
    game_lock_fd = open(path, O_RDWR | O_CREAT | O_CLOEXEC, 0600);
    if (game_lock_fd >= 0 && flock(game_lock_fd, LOCK_SH | LOCK_NB)) { close(game_lock_fd); game_lock_fd = -1; }
}
static int game_locked(void) {   /* (a game runs now: it cannot be taken exclusively) */
    char path[1200];
    snprintf(path, sizeof path, "%s/game.lock", cache_dir());
    int fd = open(path, O_RDWR | O_CLOEXEC);
    if (fd < 0) return 0;
    int busy = flock(fd, LOCK_EX | LOCK_NB) && errno == EWOULDBLOCK;
    close(fd);
    return busy;
}
#endif
/* (the pass) A game runs now. */
static int game_started(void) {
    static int for_game = -1;   /* (the game that waits for this pass: pass_run) */
    if (for_game < 0) { const char *e = getenv("SSBU_VK_WARM_FOR_GAME"); for_game = e && *e == '1'; }
    if (for_game) return 0;
#ifndef _WIN32
    return game_locked();
#else
    HANDLE g = OpenMutexA(SYNCHRONIZE, FALSE, GAME_RUNNING);
    if (g) CloseHandle(g);
    return g != NULL;
#endif
}
static int vk_warm_only(void) {
    static int v = -1;
    if (v < 0) { const char *e = getenv("SSBU_VK_WARM_ONLY"); v = e && *e == '1'; }
    return v;
}
static void vk_warm_only_run(void) {
    u64 t0 = GetTickCount64();
    int stopped = 0, playable = 0;
    /* (the bar's end: with SSBU_VK_WARM_FIRST the menus' and any fight's alone) */
    u32 of = 0;
    for (u32 g = 0; g < warm_ngroups && warm_first_only; g++) of += warm_groups[g].n;
    if (!of) of = warm_nrecords;
    const char *fs = getenv("SSBU_VK_WARM_FIRST_S");
    double first_s = warm_first_only && fs && *fs ? atof(fs) : 0;
    watchdog_pause(1);
    LONG64 saved_made = pc_made;
    u64 saved_at = GetTickCount64(), save_ms = 0;
    while ((warm_running || suspects_left) && !stopped) {
        /* (Where our own file is the cache: written as it goes, so a crash or a PC switched off loses a minute, not all. A tenth of the time at most.) */
        if (!driver_keeps() && pc_made - saved_made >= 500 && GetTickCount64() - saved_at >= (save_ms * 10 > 20000 ? save_ms * 10 : 20000)) {
            u64 at = GetTickCount64();
            saved_made = pc_made;
            pipeline_cache_save(SAVE_CLOSE_MS, 1, 0);
            saved_at = GetTickCount64();
            save_ms = saved_at - at;
        }
        if (!playable && warm_ngroups > WG_COMMON && !warm_group_left(&warm_groups[WG_BOOT]) && (GetTickCount64() - t0) / 1000.0 >= first_s) {
            /* (from here on the game shows its first frame at once; any fight's are made behind its menus, and a match waits for them) */
            playable = 1;
            fprintf(stderr, "[vulkan] warm only, the menus' made: %u, with %ld of the %u any match may need, in %.1f s\n", warm_groups[WG_BOOT].n,
                    (long)warm_ndone - (long)warm_groups[WG_BOOT].n, of - warm_groups[WG_BOOT].n, (GetTickCount64() - t0) / 1000.0);
            fflush(stderr);
        }
        if (game_started()) { stopped = 1; break; }
#ifndef _WIN32
        static int menus;   /* (from here on a game that starts has its menus' pipelines) */
        if (!menus && warm_ngroups > 1 && warm_groups[WG_BOOT].n && warm_groups[WG_BOOT].done >= (LONG)warm_groups[WG_BOOT].n) {
            menus = 1;
            fprintf(stderr, "[vulkan] warm only: the menus' %u records are ready after %.1f s\n", warm_groups[WG_BOOT].n, (GetTickCount64() - t0) / 1000.0);
        }
#endif
        static u64 said;
        if (GetTickCount64() - said >= 2000) {   /* (tools/shader_aot.py's bar reads these) */
            said = GetTickCount64();
            fprintf(stderr, "[vulkan] warm only: %ld of %u\n[vulkan] warm only, new: %ld\n", (long)warm_ndone < (long)of ? (long)warm_ndone : (long)of, of, (long)done_new);
            fflush(stderr);
        }
        Sleep(100);
    }
    /* (A game that starts reads the cache file and writes it from then on: the pass writes it only while none runs, looked at once
     * more as its new file is about to take the old one's place, and is made again behind that game's back otherwise.) */
    LONG saves = pc_saves;
    if (!stopped) pipeline_cache_save(SAVE_CLOSE_MS, 1, 0);
    if (pass_apart() && pass_save_left) stopped = 1;
    if (!stopped && !pass_again && (driver_keeps() || pc_saves != saves)) { warm_note_made(); load_safe_over(); }   /* (only now: a pass cut short in its save has not kept them) */
    if (pass_apart() && stopped) {   /* (no new ones, and those at the driver ended if that is soon: none is cut short in its cache) */
        InterlockedExchange(&warm_stopped, 1);
        for (int k = 0; k < 50 && warm_busy; k++) Sleep(10);
    }
#ifndef _WIN32
    if (stopped) DeleteFileA(warm_marker);   /* (ended on purpose) */
#endif
    fprintf(stderr, "[vulkan] warm only: %lld pipelines made and %lld programs loaded of %u listed in %.1f s (%lld the driver could not make)%s\n",
            (long long)vk_stat_warm_pipelines, (long long)vk_stat_warm_loaded, warm_nrecords, (GetTickCount64() - t0) / 1000.0,
            (long long)vk_stat_pipeline_failures, stopped ? "; stopped: the game was started" : "");
    fflush(stderr);
    if (stopped) DeleteFileA(warm_marker);   /* (ended for the game, not by a crash) */
    at_driver_over();
    if (at_driver && !stopped && !pass_again) at_driver->magic = 0;   /* (all done: the next pass begins anew) */
    fprintf(stderr, "[vulkan] warm only, new: %ld\n", (long)done_new);
    fflush(stderr);
    ExitProcess(stopped ? 3 : pass_again ? PASS_AGAIN : 0);
}
/* (gpu_backend.c, the back end just started) The windowless pass needs the graphics card and the list, not the game: it is
 * run here and the process ends, without the game's start-up beside it. */
void vk_warm_only_go(void) { if (vk_warm_only()) vk_warm_only_run(); }
/* (0.6.4) One call into the graphics driver that never came back held the first frame for ever, at "Shaders 99%" and with nothing in the
 * log. The gate now looks at the progress, not at the time: a slow PC that finishes one now and then is never cut off. With nothing
 * finished for PASS_STILL_MS (SSBU_VK_TEST_STILL_MS) the log and a report name what is unfinished, with every thread's stack, and the game
 * goes on without it: draws that need it are left out until the driver is through with it. From GATE_STILL_MS on a close leaves the note of
 * what is at the driver (vk_closing), so the next start makes that one last and alone, and leaves it out if it stands still there again. */
#define GATE_STILL_MS 10000
static volatile LONG gate_still;     /* (1: nothing finished for GATE_STILL_MS; 2: not waited for any more) */
static void trial_lift(int on);      /* (below, with the start) */
static void vk_report_compiles(void (*line)(const char *text));
void watchdog_report(const char *what, unsigned long long ms), watchdog_present(void);
static void gate_line(const char *text) { fputs(text, stderr); }
static void gate_give_up(const WarmGroup *b, u32 still) {
    InterlockedExchange(&gate_still, 2);
    fprintf(stderr, "[vulkan] shader loading: STUCK, not one more finished in %.0f s (%ld of the %u first needed are ready): the game goes on without the rest\n",
            still / 1000.0, (long)b->done, b->n);
    vk_report_compiles(gate_line);
    display_loading_note("The graphics driver does not finish a shader: the game goes on without it.");
    for (u32 i = 0; i < MAKING_SLOTS && at_driver && at_driver->alone; i++) if (at_driver->sum[i]) at_driver->last_alone = at_driver->sum[i];   /* (its second time) */
    watchdog_report("The shader loading stands still: not one more finished", still);
    Sleep(4000);   /* (long enough to be read) */
}
static void vk_warm_gate(void) {
    if (vk_warm_only()) vk_warm_only_run();
    const char *set = getenv("SSBU_SHADER_PREWARM_WAIT");
    double limit_s = set && *set ? atof(set) : 0;
    prepare_wait();   /* (the loading screen shows "Preparing shaders N%" while a cold cache is made) */
    warm_note_end();
#ifndef _WIN32
    u32 after = rt_cpu_count() > 3 ? rt_cpu_count() - 2 : 1;
    if (getenv("SSBU_VK_WARM_THREADS") || after > warm_threads_all) after = warm_threads_all;
#else
    u32 after = warm_threads_all;
#endif
    if ((set && *set && limit_s <= 0) || !warm_running || !warm_nrecords || !warm_ngroups) {
        if (load_all() && warm_nrecords) fprintf(stderr, "[vulkan] shader loading: the first frame waited 0.0 s for the warm start\n");
        InterlockedExchange(&warm_urgent, 0);
        warm_threads_wait = after;
        return;
    }
    u64 t0 = GetTickCount64();
    watchdog_pause(1);
    const WarmGroup *b = &warm_groups[WG_BOOT];
    char note[96];
    int last = -1;
    PassRound round = {-1, 0, 0};
    u64 look = t0;
    while ((warm_running && warm_group_left(b)) || suspects_left) {
        if (limit_s > 0 && (GetTickCount64() - t0) / 1000.0 >= limit_s) break;
        long made = (long)warm_ndone + b->done;
        if (made != round.at) { round.at = made; round.still = 0; InterlockedExchange(&gate_still, 0); trial_lift(0); }
        if (pass_stuck(&round, &look)) { gate_give_up(b, round.still); break; }
        if (round.still >= GATE_STILL_MS && !gate_still) { InterlockedExchange(&gate_still, 1); trial_lift(1); }
        int pct = (int)((long long)b->done * 100 / (b->n ? b->n : 1));
        if (pct != last && (!load_all() || (rt_clock_ns() - warm_t0) / 1000000 >= WARM_NOTE_AFTER_MS)) {
            if (load_tries >= WARM_RETRIES) snprintf(note, sizeof note, "Shaders %d%% (the last %d starts ended here)", pct, load_tries);
            else snprintf(note, sizeof note, "Shaders %d%%", pct);
            display_loading_note(note);
            last = pct;
        }
        Sleep(20);
    }
    if (load_no_room || pass_failed || load_safe) {   /* (long enough to be read) */
        display_loading_note(load_no_room ? "Not enough memory for all shaders: expect short gaps. Close other programs."
                             : pass_failed ? "The shaders could not be prepared: expect short gaps. Prepare Shaders in OpenSmash tries again."
                             : "The last starts ended while the shaders loaded: not all are loaded now. Prepare Shaders in OpenSmash tries again.");
        Sleep(6000);
    }
    display_loading_note(NULL);
    trial_lift(0);
    watchdog_pause(0);
    if (gate_still == 2) watchdog_present();   /* (it runs from here on, offline too: should the game stop at the driver as well, that is reported) */
    else InterlockedExchange(&gate_still, 0);
    InterlockedExchange(&warm_urgent, 0);   /* (behind the menus from here: warm_threads_bg of the threads) */
    warm_threads_wait = after;
    fprintf(stderr, "[vulkan] shader loading: the first frame waited %.1f s for the warm start (%ld of the %u records first needed, "
            "%lld pipelines made of %u listed so far; %u threads, %u of them behind the menus)\n", (GetTickCount64() - t0) / 1000.0, (long)b->done, b->n,
            (long long)vk_stat_warm_pipelines, warm_nrecords, warm_threads_all, warm_threads_bg);
}

/* ---- a match's groups (gfx_match_want, gfx_match_wait, gfx_warm_hint: hle_fight_test.c) ---------------------- */
/* The likely groups. "<shader cache>/warm_picks.txt" counts the fighters (human players') and stages this PC's matches were
 * set up with (a line each, "<hash40> <count>", the most played first, WARM_PICKS at most): at the next start their groups
 * are made right after common, the most played first - a first start of a new build, or after a driver update, has the
 * player's own fighters ready by the time the menus are passed, not in the order of the file. And the stage screen's choice
 * (gfx_warm_hint: hle_fight_test.c reads it at each frame end) goes before them: a stage known some seconds before the match
 * is set up. */
#define WARM_PICKS 64
typedef struct WarmPick { u64 key; u32 count; } WarmPick;
static WarmPick warm_picks[WARM_PICKS];
static u32 warm_npicks;
static u64 warm_pending[9];   /* (this match's: its human players' fighters and its stage, counted as it is waited for) */
static u32 warm_npending;
static SRWLOCK warm_picks_lock = SRWLOCK_INIT;

static void warm_picks_path(char *path, size_t size) { snprintf(path, size, "%s/warm_picks.txt", cache_dir()); }

/* (warm_groups_open: the groups of the fighters and stages played before made after common, the most played first) */
static int warm_picks_on;   /* (the file read, or found missing: a match's picks are counted on top of it) */
static void warm_picks_read(void) {
    char path[1200], line[128];
    const char *headless = getenv("SSBU_HEADLESS");
    warm_picks_on = !(headless && !strcmp(headless, "1"));   /* (test runs read it, but count nothing: they share a player's cache) */
    warm_picks_path(path, sizeof path);
    FILE *f = fopen(path, "r");
    if (!f) return;
    u32 n = 0, groups = 0;
    while (n < WARM_PICKS && fgets(line, sizeof line, f)) {
        unsigned long long key;
        unsigned count;
        if (line[0] == '#' || sscanf(line, "%llx %u", &key, &count) != 2 || !key || !count) continue;
        warm_picks[n].key = key & 0xFFFFFFFFFFull;
        warm_picks[n++].count = count < (1u << 20) ? count : (1u << 20);
    }
    fclose(f);
    warm_npicks = n;
    for (u32 i = 0; i < n; i++)
        for (u32 g = 2; g < warm_ngroups; g++)
            if ((warm_groups[g].kind == WG_FIGHTER || warm_groups[g].kind == WG_STAGE || warm_groups[g].kind == WG_MAYBE) &&
                warm_groups[g].key == warm_picks[i].key) {
                InterlockedExchange(&warm_groups[g].likely, (LONG)warm_picks[i].count);
                groups++;
            }
    fprintf(stderr, "[vulkan] warm start: %u fighters and stages played on this PC before (%s): their %u groups made right after any fight's\n",
            n, path, groups);
}

static int warm_pick_order(const void *a, const void *b) {
    const WarmPick *x = a, *y = b;
    return x->count != y->count ? (x->count > y->count ? -1 : 1) : 0;
}

/* (vk_match_wait, the game's thread) this match's picks counted, and the file written again */
static void warm_picks_commit(void) {
    if (!warm_picks_on) return;
    AcquireSRWLockExclusive(&warm_picks_lock);
    u32 pending = warm_npending;
    warm_npending = 0;
    for (u32 p = 0; p < pending; p++) {
        u32 i = 0;
        while (i < warm_npicks && warm_picks[i].key != warm_pending[p]) i++;
        if (i == warm_npicks) {
            if (warm_npicks < WARM_PICKS) warm_npicks++;
            else i = WARM_PICKS - 1;   /* (full: the least played goes) */
            warm_picks[i].key = warm_pending[p];
            warm_picks[i].count = 0;
        }
        if (warm_picks[i].count < (1u << 20)) warm_picks[i].count++;
    }
    WarmPick copy[WARM_PICKS];
    u32 n = warm_npicks;
    if (pending) qsort(warm_picks, n, sizeof *warm_picks, warm_pick_order);
    memcpy(copy, warm_picks, sizeof *copy * n);
    ReleaseSRWLockExclusive(&warm_picks_lock);
    if (!pending) return;
    char text[WARM_PICKS * 32 + 160], path[1200];
    int at = snprintf(text, sizeof text, "# The fighters and stages played on this PC, and how often (gpu_vk.c, warm_picks): their pipelines are made first.\n");
    for (u32 i = 0; i < n && at > 0 && (size_t)at < sizeof text; i++)
        at += snprintf(text + at, sizeof text - at, "%010llx %u\n", (unsigned long long)copy[i].key, copy[i].count);
    warm_picks_path(path, sizeof path);
    if (at > 0 && (size_t)at < sizeof text) write_file(path, text, (size_t)at);
}

/* A pair's stage or fighter wanted (seq): the pair too, once both are this match's (mine). */
static void warm_pair_want(WarmGroup *g, u64 key, LONG seq, LONG mine) {
    if (key == g->key) InterlockedExchange(&g->want_a, seq);
    if (g->key2 && key == g->key2) InterlockedExchange(&g->want_b, seq);
    if (g->want_a >= mine && (!g->key2 || g->want_b >= mine) && g->wanted < mine) {
        InterlockedExchange(&g->wanted, seq);
        fprintf(stderr, "[vulkan] warm start: the match's stage %010llx with %s %010llx: %ld of its %u pipelines left, made %s\n",
                (unsigned long long)g->key, g->key2 ? "fighter" : "no fighter", (unsigned long long)g->key2, (long)(g->n - g->done), g->n,
                g->key2 ? "after any fight's, not waited for" : "first");
    }
}

/* A fighter (its ui_chara hash40) or the stage (its ui_stage hash40) of the match being set up: its group made before
 * the others'. first: the match's first one (the earlier match's groups are no longer its). Any thread. */
void vk_match_want(unsigned long long key, int first) {
    if (!warm_ngroups || !warm_nrecords) return;
    LONG seq = InterlockedIncrement(&warm_want_seq);
    if (first) { InterlockedExchange(&warm_match_prev, warm_match_seq); InterlockedExchange(&warm_match_seq, seq); }
    LONG mine = warm_match_seq;
    for (u32 g = 2; g < warm_ngroups; g++) {
        WarmGroup *w = &warm_groups[g];
        if (w->kind == WG_PAIR && (w->key == key || w->key2 == key)) warm_pair_want(w, key, seq, mine);
        else if ((w->kind == WG_FIGHTER || w->kind == WG_STAGE || w->kind == WG_MAYBE) && w->key == key) {
            InterlockedExchange(&w->wanted, seq);
            fprintf(stderr, "[vulkan] warm start: the match's %s %010llx: %ld of its %u pipelines left, made %s\n",
                    w->kind == WG_FIGHTER ? "fighter" : w->kind == WG_STAGE ? "stage" : "fighter (perhaps)", (unsigned long long)key,
                    (long)(w->n - w->done), w->n, w->kind == WG_MAYBE ? "after any fight's, not waited for" : "first");
        }
    }
    warm_wake();
}

/* (gfx_warm_hint) pick 1: a human player's fighter or the stage of the match being set up, counted in warm_picks.txt as the
 * match is waited for. pick 0: the stage the stage screen has chosen - its group, and its pairs with the fighters played
 * before - or the fighter under a select screen's cursor - its group, the "perhaps" one, its pairs with a stage chosen
 * already: made right after common, the newest first, before the match is set up. Any thread. */
void vk_warm_hint(unsigned long long key, int pick) {
    if (!key) return;
    if (pick) {
        AcquireSRWLockExclusive(&warm_picks_lock);
        u32 i = 0;
        while (i < warm_npending && warm_pending[i] != key) i++;
        if (i == warm_npending && warm_npending < sizeof warm_pending / sizeof *warm_pending) warm_pending[warm_npending++] = key;
        ReleaseSRWLockExclusive(&warm_picks_lock);
        return;
    }
    if (!warm_ngroups || !warm_nrecords) return;
    LONG at = WARM_HINT + InterlockedIncrement(&warm_want_seq);
    u32 made = 0, left = 0;
    for (u32 g = 2; g < warm_ngroups; g++) {
        WarmGroup *w = &warm_groups[g];
        int fighter_played = 0;
        if (((w->kind == WG_FIGHTER || w->kind == WG_MAYBE) && w->key == key) || (w->kind == WG_PAIR && w->key2 == key && w->wanted + w->likely > 0)) {
            InterlockedExchange(&w->likely, at);
            made += w->n;
            left += w->n - (u32)w->done + warm_again(w, 0);
            continue;
        }
        if (w->kind == WG_PAIR && w->key == key && w->key2)
            for (u32 f = 2; f < warm_ngroups && !fighter_played; f++)
                fighter_played = warm_groups[f].kind == WG_FIGHTER && warm_groups[f].key == w->key2 &&
                                 (warm_groups[f].likely > 0 || warm_groups[f].wanted > 0);
        if ((w->kind == WG_STAGE && w->key == key) || (w->kind == WG_PAIR && w->key == key && (!w->key2 || fighter_played))) {
            InterlockedExchange(&w->likely, at);
            made += w->n;
            left += w->n - (u32)w->done;
        }
    }
    if (left) fprintf(stderr, "[vulkan] warm start: a select screen's choice %010llx: %u of its %u pipelines left, made next\n",
                      (unsigned long long)key, left, made);
    if (left) warm_wake();
}

/* The frame end after the match was set up (the game's thread, before the match loads): the match's groups, the boot group
 * and common made first, every warm thread on them. SSBU_SHADER_MATCH_WAIT=<s>: at most that long (default 30; 0: no wait). The game's thread is held meanwhile, so
 * the window shows no new frame: on a slow card the limit is what a player sees as a frozen game (#428).
 * Once only compute programs are left (one can take the driver 5 s) it waits MATCH_WAIT_COMPUTE_S more: they are then made
 * during the match, as before they were listed (find_shader_new: 250 ms at the first launch, then left out until ready).
 * The match's "perhaps" ones (its stage's pairs with a fighter, and those in no group, which any match may draw) are waited for once the others are made, MATCH_WAIT_PERHAPS_S
 * more (SSBU_SHADER_MATCH_PERHAPS=<s>; 0: not at all, as before): most are drawn in the match, and one that is not ready is
 * a draw left out; for those in no group MATCH_WAIT_ANY_S of it. With the select screens' choices made ahead little is left by then. */
#define MATCH_WAIT_COMPUTE_S 3.0
#define MATCH_WAIT_PERHAPS_S 8.0
#define MATCH_WAIT_ANY_S 2.0    /* (of these, for those in no group: up to 2,200 of them, a few drawn) */
/* The draws a match left out because their program or pipeline was not ready, and in how many frames: from its set-up to
 * the fight's start, and to its end (or its first minute). The counters are there anyway: two of them compared a frame. */
static volatile LONG match_out_new;
/* Each frame's end, the drawing thread: the older matches' pipelines given back (nothing of this frame is being recorded; the
 * frames before may still be drawn by the card, so they are destroyed EVICT_FRAMES later, some at a time), and the parked
 * threads let go once the match is over (match_tick). */
#define EVICT_FRAMES 16
#define EVICT_AT_ONCE 64
static PipeKey draw_last_key;     /* (vk_draw_: the last draw's) */
static VkPipeline draw_last_pipe;
static volatile LONG evict_pending;   /* (asked for, or some still to be destroyed: heap_give_back waits for them) */
static void warm_evict_tick(void) {
    static VkPipeline *old;
    static u32 nold, at, mark;
    static u64 when;
    int fight = fight_now();
    match_tick();
    if (old && !fight && gfx_stat_presented - when >= EVICT_FRAMES) {
        for (u32 k = 0; k < EVICT_AT_ONCE && at < nold; k++) vkDestroyPipeline(device, old[at++], NULL);
        if (at == nold) { free(old); old = NULL; }
    }
    if (evict_pending != (evict_asked || old)) InterlockedExchange(&evict_pending, evict_asked || old);
    if (!evict_asked || fight || old || warm_busy || again_left) return;
    InterlockedExchange(&evict_asked, 0);
    if (!(old = malloc((warm_nrecords + 1) * sizeof *old))) return;
    nold = at = 0;
    mark++;
    LONG stay = warm_match_prev ? warm_match_prev : warm_match_seq;
    for (u32 g = 0; g < warm_ngroups; g++)
        if (g == WG_BOOT || g == WG_COMMON || warm_groups[g].kind == WG_REST || (warm_groups[g].wanted && warm_groups[g].wanted >= stay))
            for (u32 k = 0; k < warm_groups[g].n; k++)
                if (warm_pipe[warm_groups[g].idx[k]]) warm_pipe[warm_groups[g].idx[k]]->mark = mark;
    for (u32 i = 0; i < warm_nrecords; i++) {
        Pipe *e = warm_pipe[i];
        if (!e || e->mark == mark || warm_taken[i] != 2) continue;
        if (e->state == 1 && InterlockedCompareExchange(&e->state, 3, 1) == 1) { old[nold++] = e->pipe; e->pipe = VK_NULL_HANDLE; }
        warm_pipe[i] = NULL;
        InterlockedDecrement(&warm_kept);
        InterlockedExchange(&warm_taken[i], 3);
    }
    draw_last_pipe = VK_NULL_HANDLE;
    when = gfx_stat_presented;
    fprintf(stderr, "[vulkan] match pipelines: %ld kept in memory, %u of older matches given back; private memory %.0f MB\n", (long)warm_kept, nold,
            private_bytes() / 1048576.0);
    if (!nold) { free(old); old = NULL; }
}
static void match_out_tell(void) {   /* (SSBU_VK_MAKE_LOG: the pipelines with the most draws left out, since the game's start) */
    for (int k = 0; k < 40; k++) {
        Pipe *best = NULL;
        for (u32 h = 0; h < PIPE_SLOTS; h++) if (pipes[h] && pipes[h]->out && (!best || pipes[h]->out > best->out)) best = pipes[h];
        if (!best) break;
        fprintf(stderr, "[vulkan] draws left out: %u for vs %016llx ps %016llx\n", best->out, (unsigned long long)best->wvs.hash, (unsigned long long)best->wps.hash);
        best->out = 0;
    }
}
static void match_out_tick(void) {
    warm_evict_tick();
    static u64 programs, pipes, last;
    static u32 frames, n;
    static int on, fight;
    u64 now = vk_stat_skip_shader + vk_stat_skip_pipeline;
    if (match_out_new && InterlockedExchange(&match_out_new, 0)) {
        programs = vk_stat_skip_shader; pipes = vk_stat_skip_pipeline;
        last = now; frames = n = 0; on = 1; fight = 0;
        return;
    }
    if (!on) return;
    if (now != last) { frames++; last = now; }
    int f = fight_now(), start = f && !fight, over = fight && (!f || ++n == 3600);
    if (!start && !over) return;
    if (over && getenv("SSBU_VK_MAKE_LOG")) match_out_tell();
    fprintf(stderr, "[vulkan] match shaders: %llu draws left out for a pipeline not made yet and %llu for a program being translated, in %u frames, from the set-up to %s\n",
            (unsigned long long)(vk_stat_skip_pipeline - pipes), (unsigned long long)(vk_stat_skip_shader - programs), frames,
            start ? "the fight's start" : f ? "the fight's first minute" : "its end");
    if (start) fight = 1; else on = 0;
}
static u32 match_again(void) {   /* (what the match's groups have only in the driver's cache) */
    u32 n = 0;
    for (u32 g = 2; g < warm_ngroups && warm_match_seq; g++)
        if (warm_groups[g].wanted >= warm_match_seq) n += warm_again(&warm_groups[g], 1);
    return n;
}
static void match_pipelines_wait_(void);
static void match_pipelines_wait(void) {
    AcquireSRWLockShared(&warm_list_lock);
    u32 listed = warm_nseen;
    ReleaseSRWLockShared(&warm_list_lock);
    /* (tools/dev/pipeline_sweep.py groups: in its runs, from an empty list, what was listed before the match) */
    fprintf(stderr, "[vulkan] warm list: %u records listed as the match was set up\n", listed);
    if (!warm_ngroups) return;
    warm_picks_commit();
    match_again();
    InterlockedExchange(&match_waiting, 1);
    match_pipelines_wait_();
    InterlockedExchange(&match_waiting, 0);
}
static void match_pipelines_wait_(void) {
    warm_wake();
    const char *set = getenv("SSBU_SHADER_MATCH_WAIT"), *more = getenv("SSBU_SHADER_MATCH_PERHAPS");
    double limit_s = set && *set ? atof(set) : 30, perhaps_s = more && *more ? atof(more) : warm_background() ? MATCH_WAIT_PERHAPS_S : 0;
    if (limit_s <= 0 || !warm_running) return;
    if (gate_still == 2 && limit_s > 3) limit_s = 3;   /* (one never comes: not half a minute for it at each match) */
    LONG mine = warm_match_seq;
    u64 t0 = GetTickCount64();
    long before = 0, compute = 0, perhaps = 0, perhaps_before = 0;
    int waited = 0, popped = 0;
    long any = 0, any_before = 0;
    u64 sure = 0;    /* (since when only "perhaps" ones are left) */
    u64 alone = 0;   /* (since when only compute programs are left) */
    for (;;) {
        long left = again_left;   /* (read first: one asked for by a select screen and just made is asked for again below, to be kept) */
        left += (long)match_again();
        compute = perhaps = any = 0;
        for (u32 g = 0; g < warm_ngroups; g++) {
            const WarmGroup *w = &warm_groups[g];
            if (mine && w->wanted >= mine && warm_group_probable(w)) perhaps += (long)w->n - w->done;
            if (w->kind == WG_REST) any += (long)w->n - w->done;
            if (g == WG_BOOT || g == WG_COMMON || (mine && w->wanted >= mine && !warm_group_probable(w))) {   /* (those in no group are "perhaps" ones: #428) */
                left += (long)w->n - w->done;
                for (u32 k = 0; k < w->ncompute && k < w->n; k++) compute += warm_taken[w->idx[k]] != 2;
            }
        }
        if (!waited) { before = left; perhaps_before = perhaps; any_before = any; }
        if (left > compute) alone = 0;
        else if (!alone) alone = GetTickCount64();
        int sure_over = !left || (alone && (GetTickCount64() - alone) / 1000.0 >= MATCH_WAIT_COMPUTE_S);
        if (left > compute) sure = 0;
        else if (!sure) sure = GetTickCount64();
        double sure_s = (GetTickCount64() - sure) / 1000.0;
        if (sure_over && ((!perhaps && (!any || sure_s >= MATCH_WAIT_ANY_S)) || sure_s >= perhaps_s)) break;
        if (!warm_running || (GetTickCount64() - t0) / 1000.0 >= limit_s) break;
        if (!waited++) { watchdog_pause(1); InterlockedIncrement(&warm_urgent); }
        if (!popped && GetTickCount64() - t0 > 400) { void display_wait_popup(const char *note); popped = 1; display_wait_popup("Preparing the match"); }
        { extern void (*gfx_wait_hook)(void); if (gfx_wait_hook) gfx_wait_hook(); }   /* (online: the other games hear this one is still loading) */
        Sleep(10);
    }
    if (popped) { void display_wait_popup(const char *note); display_wait_popup(NULL); }
    if (waited) { InterlockedDecrement(&warm_urgent); watchdog_pause(0); }
    fprintf(stderr, "[vulkan] match shaders: the match waited %.1f s for %ld of its pipelines (the menus', any fight's, its fighters' "
            "and stage's) and %ld perhaps its, %ld compute programs and %ld perhaps ones not ready yet; of the %ld any match may draw %ld; %ld of %u listed made so far\n", (GetTickCount64() - t0) / 1000.0, before,
            perhaps_before, compute, perhaps, any_before, any, (long)warm_ndone, warm_nrecords);
}

static void memory_cleanup_start(void);   /* (below, with the pipeline cache's drop) */
/* (hle_rb_core.c, the game's thread) A networked match's set-up begins: the games still have to agree on it. The warm threads
 * finish the one they are at and take no other until the match waits for its own (vk_match_wait): on a slow PC their reading and
 * compiling held up the set-up, which the other game waits for. SSBU_VK_NET_PARK=0: they stop at the loading only, as before. */
void vk_match_setup(void) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_VK_NET_PARK"); on = !(e && *e == '0'); }
    InterlockedExchange(&match_net, 1);
    match_begin("a networked one is being set up");
    if (on && warm_background()) InterlockedExchange(&warm_parked, 2);
}
/* (hle_rb_core.c) The games did not agree on it: match_tick watches whether the other one is still there. (Called for every match that is
 * not rollback's, one of this game alone too: match_net.) */
void vk_match_refused(void) { InterlockedExchange(&match_refused, InterlockedExchange(&match_net, 0)); }
void vk_match_wait(void) {
    if (InterlockedExchange(&match_net, 0)) InterlockedExchange(&match_refused, 0);   /* (agreed) */
    match_begin("it is set up");
    InterlockedCompareExchange(&warm_parked, 1, 2);   /* (its own are made now) */
    match_pipelines_wait();
    match_begin("its loading begins");   /* (match_tick's minute from here) */
    if (warm_give_back) { InterlockedExchange(&evict_asked, 1); InterlockedExchange(&evict_pending, 1); }
    if (warm_background()) InterlockedExchange(&warm_parked, 1);
    InterlockedExchange(&match_out_new, 1);
    memory_cleanup_start();   /* (never waited for) */
}

/* The start's last step (the makers run): the list opened, and the warm threads started on it. */
static void warm_start(void) {
    char list[1100];
    int again = 0;
    snprintf(list, sizeof list, "%s/vulkan_%04x_%04x.warm", cache_dir(), limits_vendor, limits_device);
    snprintf(warm_marker, sizeof warm_marker, "%s.warming", list);
#ifndef _WIN32   /* (the pass before the game its own: a game that starts ends that pass, and would count it as one that did not finish) */
    if (vk_warm_only()) snprintf(warm_marker, sizeof warm_marker, "%s.warming-ahead", list);
#endif
#ifdef __linux__
    if (vk_warm_only()) {   /* (it goes with whoever started it, as Windows' job objects do) */
        prctl(PR_SET_PDEATHSIG, SIGKILL);
        if (getppid() == 1) ExitProcess(3);
    }
#endif
    if (pass_apart()) {   /* (its own on every system, and not counted: how often it is started again is the tool's to say) */
        snprintf(warm_marker, sizeof warm_marker, "%s.warming-ahead", list);
        DeleteFileA(warm_marker);
    }
    if (rest_mode() || load_all()) snprintf(pass_over_path, sizeof pass_over_path, "%s.passed-over", list);   /* (0: as before the pass was made to live through a crash) */
    snprintf(load_safe_path, sizeof load_safe_path, "%s.load-safe", list);
    if (!vk_warm_only() && load_all() && (load_safe_read() || shaders_anyway())) load_safe = 1;
    /* (A warm start that did not finish leaves its marker, holding how many in a row did not. Most are a game closed or
     * killed during the shader loading, not a bad record: the list is warmed again; only after WARM_RETRIES unfinished
     * ones in a row is it started again - 2026-11-11: a single killed start used to throw the whole list away, and the
     * next start then compiled every pipeline at its first draw.) */
    int tries = 0, skip = 0, careful = 0;
    snprintf(warm_capped, sizeof warm_capped, "%s.capped", list);
    if (GetFileAttributesA(warm_marker) != INVALID_FILE_ATTRIBUTES) {
        char driver[64] = "";
        FILE *mf = fopen(warm_marker, "rb");
        if (mf) { if (fscanf(mf, "%d driver %63s", &tries, driver) < 1) tries = 1; fclose(mf); }
        if (tries < 1) tries = 1;
        if (driver[0]) {
            /* (The crash handler wrote it: the last start died inside the graphics driver's shader compiler while this
             * warm start ran - NVIDIA's nvgpucomp64.dll did, after 1,000-1,250 pipelines in one start on an RTX 5070
             * laptop, #430. Warming again would crash again, so this start warms nothing (the list is kept), and from
             * now on this card's warm starts stop at WARM_CAPPED_MB: "<list>.capped". A crash anywhere else - a mod's,
             * the game's - is not this, and the list is warmed again as below.) */
            if (load_all()) {
                fprintf(stderr, "[vulkan] load all: the last start crashed inside the graphics driver's compiler (%s)\n", driver);
                load_ended(&tries);
            } else {
            fprintf(stderr, "[vulkan] warm start: the last one crashed inside the graphics driver's compiler (%s): not warmed this time; "
                    "from now on this card's warm start stops at %d MB (%s; SSBU_SHADER_PREWARM_MB sets another budget)\n",
                    driver, WARM_CAPPED_MB, warm_capped);
            FILE *cf = fopen(warm_capped, "wb");
            if (cf) { fprintf(cf, "%s\n", driver); fclose(cf); }
            DeleteFileA(warm_marker);
            skip = 1;   /* (the list opened and kept up to date below, as with SSBU_VK_WARM=0) */
            }
        } else if (load_all()) {
            fprintf(stderr, "[vulkan] load all: the last start ended while it loaded, not closed by the player (%d in a row)\n", tries);
            load_ended(&tries);
        } else if (tries < WARM_RETRIES)
            fprintf(stderr, "[vulkan] warm start: the last one did not finish (%s, %d in a row): warmed again\n", warm_marker, tries);
        else if (tries < 2 * WARM_RETRIES || rest_outside()) {   /* (long ones, in the background: most are a game closed by force, not a bad record) */
            fprintf(stderr, "[vulkan] warm start: %d in a row did not finish (%s): only the menus' and any fight's this time\n", tries, warm_marker);
            careful = 1;
        } else {
            fprintf(stderr, "[vulkan] warm start: %d in a row did not finish (%s): the list is started again, nothing is warmed this time\n", tries, warm_marker);
            /* (A list that can't be removed - read-only, held open - keeps its marker, and no start warms from it.) */
            if (DeleteFileA(list) || GetLastError() == ERROR_FILE_NOT_FOUND) { DeleteFileA(warm_marker); tries = 0; }
            else again = 1;
        }
    }
    warm_list_open();
    if (!warm_nrecords) return;
    if (again) {
        fprintf(stderr, "[vulkan] warm start: the list could not be removed (%s), %u records left unused\n", list, warm_nrecords);
        warm_shader_slots = 0;
        return;
    }
    if (skip) {
        warm_shader_slots = 0;   /* (no draw looks its programs up: each makes its own, as without a list) */
        return;
    }
    if (getenv("SSBU_VK_WARM") && !atoi(getenv("SSBU_VK_WARM"))) {
        fprintf(stderr, "[vulkan] warm start: off (SSBU_VK_WARM=0), %u pipelines and programs listed\n", warm_nrecords);
        warm_shader_slots = 0;   /* (no draw looks its programs up) */
        return;
    }
    warm_groups_open();
    if (!warm_ngroups) { warm_shader_slots = 0; return; }
    infos_open();
    warm_z24 = depth_format(0x14);
    if (warm_z24 != VK_FORMAT_D24_UNORM_S8_UINT) fprintf(stderr, "[vulkan] warm start: the list's D24S8 depth made as this card's D32S8\n");
    MEMORYSTATUSEX m = {sizeof m};
    /* A start warms from the list until the process has grown by this much: the pipelines hold driver memory that only
     * goes away with the process. A third of the PC's memory (1 GB at least); WARM_CAPPED_MB on a card whose driver's
     * compiler crashed during a warm start before ("<list>.capped", above): on a 16 GB RTX 5070 laptop one start made
     * 1,000-1,250 pipelines before nvgpucomp64.dll crashed the process (0xc0000005, from a driver thread; one pipeline
     * at a time did not help, and 239, 443, 600 and 621 pipelines were fine, #430), while an RX 9070 XT made 13,433 and
     * an RTX 5000 Ada 6,682 in one start. The rest are made at their first use. SSBU_SHADER_PREWARM_MB sets it. */
    int capped = !load_all() && GetFileAttributesA(warm_capped) != INVALID_FILE_ATTRIBUTES;
    warm_budget = 1024ull << 20;
    if (GlobalMemoryStatusEx(&m) && m.ullTotalPhys / 3 > warm_budget) warm_budget = m.ullTotalPhys / 3;
    if (capped) warm_budget = (u64)WARM_CAPPED_MB << 20;
    if (getenv("SSBU_SHADER_PREWARM_MB")) warm_budget = strtoull(getenv("SSBU_SHADER_PREWARM_MB"), NULL, 10) << 20;
    if (capped) fprintf(stderr, "[vulkan] warm start: this card's driver crashed in a warm start before (%s): at most %llu MB of pipelines\n",
                        warm_capped, (unsigned long long)(warm_budget >> 20));
    rt_crash_module_hook = warm_crash_note;
    if (rest_outside()) fprintf(stderr, "[vulkan] warm start: the game makes the menus', any fight's and its matches' pipelines, the launcher's pass the others (SSBU_VK_REST_OUTSIDE)\n");
    if (vk_warm_only() || load_all()) warm_budget = 0;   /* (its pipelines are given back as they are made: warm_one; load_all: none may be left out) */
    warm_bytes0 = private_bytes();
    warm_t0 = rt_clock_ns();
    /* every processor but two while the first frame (or a fight's) waits; a quarter of them behind the menus */
    u32 cpus = rt_cpu_count();
    warm_threads_all = cpus > 3 ? cpus - 2 : 1;
#ifndef _WIN32
    /* (Every processor until the first frame: nothing else has work then, and four processors made the menus' 1,032 pipelines
     * in 19 s where two took 40. After it, as on Windows: vk_warm_gate.) */
    warm_threads_all = cpus;
#endif
    if (getenv("SSBU_VK_WARM_THREADS") && atoi(getenv("SSBU_VK_WARM_THREADS")) > 0) warm_threads_all = (u32)atoi(getenv("SSBU_VK_WARM_THREADS"));
    if (warm_threads_all > 32) warm_threads_all = 32;
    warm_threads_bg = cpus / 4 ? cpus / 4 : 1;
    /* (Integrated graphics share the processor's power budget: the menus' compiles take the GPU's clocks with them. A
     * Radeon 760M's character select ran at 30 fps with the whole list warming behind it, #428 (the likeliest cause, not
     * yet confirmed): one thread there.) SSBU_VK_WARM_BG=<n>: that many threads behind the menus. */
    if (limits_integrated) warm_threads_bg = 1;
    if (getenv("SSBU_VK_WARM_BG") && atoi(getenv("SSBU_VK_WARM_BG")) > 0) warm_threads_bg = (u32)atoi(getenv("SSBU_VK_WARM_BG"));
    if (warm_threads_bg > warm_threads_all) warm_threads_bg = warm_threads_all;
    warm_threads_wait = warm_threads_all;
    warm_threads_pick = limits_integrated ? warm_threads_bg : warm_threads_bg + (warm_threads_all - warm_threads_bg + 1) / 2;
    if (warm_threads_pick > (cpus > 3 ? cpus - 2 : 1)) warm_threads_pick = cpus > 3 ? cpus - 2 : 1;   /* (Linux: warm_threads_all is every processor) */
    if (!warm_background()) warm_threads_pick = 0;
    if (getenv("SSBU_VK_WARM_PICK")) warm_threads_pick = (u32)atoi(getenv("SSBU_VK_WARM_PICK"));   /* (0: as behind the menus) */
    if (warm_threads_pick > warm_threads_all) warm_threads_pick = warm_threads_all;
    const char *keep = getenv("SSBU_VK_WARM_KEEP");
    warm_keep_max = keep && atoi(keep) > 0 ? (u32)atoi(keep) : WARM_KEEP;
    warm_give_back = !load_all() && !capped && warm_background() && !(keep && !strcmp(keep, "all"));
    if (warm_give_back && (careful || !vk_warm_only())) warm_noted(careful);
    if (load_safe) load_safe_mark();
    if (pass_over_path[0]) {   /* (after warm_noted, which says 0 or 5 of them) */
        snprintf(at_driver_path, sizeof at_driver_path, "%s.at-driver%s", list, vk_warm_only() ? "-ahead" : "");
        suspects_open();
    }
    InterlockedExchange(&warm_urgent, 1);   /* (until the first frame's shader loading: vk_warm_gate) */
    InterlockedExchange(&warm_running, (LONG)warm_threads_all);
    warm_tries = tries;
    warm_threads_go(warm_threads_all, 1);
}

/* ---- the draw -------------------------------------------------------------------------------------- */
static u32 vk_debug(void) {   /* (SSBU_GFX_DEBUG, as gpu_d3d11.c reads it) */
    static int checked;
    static u32 v;
    if (!checked++ && getenv("SSBU_GFX_DEBUG")) v = (u32)strtoul(getenv("SSBU_GFX_DEBUG"), NULL, 0);
    return v;
}
/* Two-sided stencil whose back faces have their own reference or masks, with WINDOW_ORIGIN.FLIP_Y:
 * the faces Vulkan (as Direct3D in gpu_d3d11.c) calls front take the hardware's back state, and the
 * other way round - the whole state: test and operations as well as reference and masks (the KO
 * zooms' effects, whose two faces have different tests, need the test to go with its reference). */
static int stencil_faces_swapped(const u32 *regs) {
    static int force_swap = -2;   /* debug: SSBU_STENCIL_SWAP=0/1 overrides */
    if (force_swap == -2) force_swap = getenv("SSBU_STENCIL_SWAP") ? atoi(getenv("SSBU_STENCIL_SWAP")) != 0 : -1;
    if (!(regs[M_TWO_SIDED_STENCIL] & 1)) return 0;
    if ((regs[M_BACK_STENCIL_REF] & 0xFF) == (regs[M_STENCIL_REF] & 0xFF) && (regs[M_BACK_STENCIL_MASK] & 0xFF) == (regs[M_STENCIL_MASK] & 0xFF) &&
        (regs[M_BACK_STENCIL_FUNC_MASK] & 0xFF) == (regs[M_STENCIL_FUNC_MASK] & 0xFF))
        return 0;
    return force_swap >= 0 ? force_swap : (int)((regs[M_WINDOW_ORIGIN] >> 4) & 1);
}
static u32 instance_counter;
static float f32_of(u32 bits);
static u32 f32_bits(float f) { u32 u; memcpy(&u, &f, 4); return u; }

typedef struct StageBinds {
    VkBufferView cb[18], vb[32], gm[16];
    VkImageView tex[32];
    VkSampler smp[32];
    Surface *sampled[32];   /* (render targets among the textures) */
} StageBinds;

/* A stage's constant buffers, storage buffers and textures (gpu_d3d11.c's bind_resources). */
static u64 vk_ns_res[3];   /* (constant buffers, storage buffers, textures) */
static const Texture *draw_tex[2][4];   /* (SSBU_VK_GPU_TIME: the draw's first textures of each stage, for its line) */
static u32 draw_tsc[2][4];
/* The parts of a draw are timed in one draw of every TIMING_EVERY (a clock read is some 25 ns, a draw's parts
 * take a dozen: timing every draw cost more than some of the parts), the times scaled up. */
#define TIMING_EVERY 32
static int vk_timing;
void motion_draw(u64 vs, u64 ps, u64 data, u32 count, u64 target, u64 vcb3, void (*read)(u64 va, u32 size, void *dst));   /* (gpu_motion.c: display.ini's motion) */
void motion_dispatch(u64 program);
int motion_active(void);
const void *motion_block(int compute, u32 bank, u32 tex_bank, u64 va, u32 size, void (*read)(u64, u32, void *));
static void stage_resources(const u32 *regs, const CbBinding cb[STAGES][18], int stage, const VShader *s, DrawParams *params, StageBinds *b) {
    int mstage = stage == SHADER_VERTEX ? STAGE_VERTEX : STAGE_FRAGMENT;
    u64 t0 = vk_timing ? rt_clock_ns() : 0, t1;
    int blend = stage == SHADER_VERTEX && motion_active();   /* (display.ini's motion: the vertex stage's buffers, blended) */
    for (u32 mask = s->info.cbuf_mask & 0x3FFFFu; mask; mask &= mask - 1) {
        u32 k = (u32)__builtin_ctz(mask);
        u32 size = cb[mstage][k].size;
        if (size > 0x10000) size = 0x10000;
        if (size > s->info.cbuf_extent[k]) size = s->info.cbuf_extent[k];   /* only what the program can read */
        if (blend) {
            const void *m = motion_block(0, k, regs[M_BINDLESS_TEXTURE] & 0x1F, cb[mstage][k].address, size, read_gpu);
            if (lanes && (b->cb[k] = rp_room(m, size)) != VK_NULL_HANDLE) continue;   /* (motion replay: moving between too) */
            if (m) { b->cb[k] = upload_host(m, size); continue; }
        }
        if (!(b->cb[k] = kept_cb(cb[mstage][k].address, size))) b->cb[k] = upload_slot(stage, k, cb[mstage][k].address, size);
    }
    if (vk_timing) { t1 = rt_clock_ns(); vk_ns_res[0] += (t1 - t0) * TIMING_EVERY; t0 = t1; }
    for (u32 k = 0; k < s->info.sb_count && k < 16; k++) {   /* storage buffers: their descriptors are in constant buffer 0 */
        u32 desc[4] = {0};
        if (cb[mstage][0].address) read_gpu(cb[mstage][0].address + s->info.sb_offset[k], 16, desc);
        u64 va = (u64)desc[1] << 32 | desc[0];
        u64 end = (va + desc[2] + 0xFFF) & ~0xFFFull;
        u32 size = desc[2] && end - va <= (16u << 20) ? (u32)(end - va) : desc[2] ? 16u << 20 : 0;
        params->sb[stage][k][0] = desc[0];
        params->sb[stage][k][1] = desc[1];
        params->sb[stage][k][2] = size;
        Resident *res = nresidents && va && size && (va & 3) == 0 ? resident_covering(va, size) : NULL;   /* written by compute: the GPU's copy */
        /* A region that ends inside the last page (a mesh's skinned vertices ending mid-page: Pikachu's) holds what the
         * descriptor records but not the rest of the page taken above: that region, up to its end, not guest memory, where
         * the skinned vertices are not (#342: Pikachu drawn glassy, his eyes and cheeks misplaced). Bytes past its end
         * read as 0, as anywhere outside a storage buffer. */
        u32 in_region = size;
        if (!res && nresidents && va && desc[2] && desc[2] < size && (va & 3) == 0 && (res = resident_covering(va, desc[2])) != NULL)
            in_region = (u32)(res->va + res->size - va);
        u32 skip;
        if (res) resident_check(res);
        if (res && (b->gm[k] = resident_texels(res, va, in_region, &skip))) {   /* (the view may start a little before va) */
            params->sb[stage][k][0] = (u32)(va - skip);
            params->sb[stage][k][1] = (u32)((va - skip) >> 32);
            params->sb[stage][k][2] = in_region + skip;
            continue;
        }
        b->gm[k] = upload(va, size);
    }
    if (vk_timing) { t1 = rt_clock_ns(); vk_ns_res[1] += (t1 - t0) * TIMING_EVERY; t0 = t1; }
    u32 tex_cb = regs[M_BINDLESS_TEXTURE] & 0x1F;
    u64 tic_pool = (u64)regs[M_TEX_HEADER_POOL] << 32 | regs[M_TEX_HEADER_POOL + 1];
    u64 tsc_pool = (u64)regs[M_TEX_SAMPLER_POOL] << 32 | regs[M_TEX_SAMPLER_POOL + 1];
    for (u32 k = 0; k < s->info.ntex && k < 32; k++) {
        u32 handle = 0, tic[8], tsc[8] = {0};
        if (tex_cb < 18 && cb[mstage][tex_cb].address) read_gpu(cb[mstage][tex_cb].address + s->info.tex[k].handle_offset, 4, &handle);
        u32 tic_index = handle & 0xFFFFF, tsc_index = regs[M_SAMPLER_BINDING] & 1 ? tic_index : (handle >> 20) & 0xFFF;
        read_gpu(tic_pool + tic_index * 32ull, 32, tic);
        if (k < 16 || gpu_time_ms > 0) read_gpu(tsc_pool + tsc_index * 32ull, 32, tsc);
        float scale;
        b->tex[k] = texture_of(tic, s->info.tex[k].type, &scale, &b->sampled[k]);
        if (gpu_time_ms > 0 && k < 4) { draw_tex[stage == SHADER_PIXEL][k] = b->sampled[k] ? NULL : got_texture; draw_tsc[stage == SHADER_PIXEL][k] = tsc[0] ^ tsc[1] << 3; }
        /* (Direct3D 11 binds 16 samplers: the rest are its default one) */
        b->smp[k] = k < 16 ? get_sampler(tsc) : s->info.tex[k].shadow ? default_compare : default_sampler;
        params->swz[stage][k] = (tic[0] >> 19) & 0xFFF;
        /* a 24-bit depth buffer: the hardware's depth is green (S8Z24), this view's red (gpu_d3d11.c) */
        const Surface *z = b->sampled[k];
        if (z && z->depth && (z->format == 0x14 || z->format == 0x15 || z->format == 0x16)) {
            u32 sw = params->swz[stage][k], out = 0;
            for (int i = 0; i < 4; i++) { u32 c = (sw >> (3 * i)) & 7; out |= (c == 3 ? 2u : c == 2 ? 3u : c) << (3 * i); }
            params->swz[stage][k] = out;
        }
        if (z && !z->depth && z->format == 0xE8) {   /* a B5G6R5 target read through a B5G6R5 header (gpu_texture.h) */
            TextureDesc td;
            if (tic_decode(tic, &td) && rt565_read_swaps(z->format, td.format)) params->swz[stage][k] = swz_swap_rb(params->swz[stage][k]);
        }
        if (scale != 1.0f) params->swz[stage][k] |= (u32)(scale * 4096.0f + 0.5f) << 16;
    }
    if (vk_timing) vk_ns_res[2] += (rt_clock_ns() - t0) * TIMING_EVERY;
}

/* The stage's descriptor set (binding map: gpu_spirv.h), with what its program declares. */
/* What the frame's command buffer has bound and set (graphics), so a draw sets only what changed; other
 * graphics recording (masked clears, the overlay) forgets it: bound.serial = 0. */
static struct {
    u64 serial;
    int have;
    VkPipeline pipe;
    VkViewport vp;
    VkRect2D scissor;
    u32 blend[4], stencil[6];
    VkBuffer ibuf;
    VkDeviceSize ioff;
    VkIndexType itype;
    VkDescriptorSet sets[2];   /* (the vertex and pixel programs' sets, bound with the parameters at poff) */
    u32 poff;
#ifdef __linux__
    u32 vi_set, vi_mask, vi_key[32];   /* (vertex_input: the attributes' formats and strides, and what they are fetched from) */
    VkBuffer vi_buf[32];
    VkDeviceSize vi_off[32], vi_size[32];
#endif
} bound;

#ifdef __linux__
/* A Maxwell attribute format (its word's size, type and swap bits) as Vulkan's; UNDEFINED: this card can't fetch it. */
static u64 vk_stat_vi_sets, vk_stat_vi_binds, vk_stat_vi_odd;
static VkFormat vertex_format_of(u32 fmt) {
    u32 size = (fmt >> 21) & 0x3F, type = (fmt >> 27) & 7, swap = fmt >> 31;
    /* (Vulkan's formats of a size are in this order: UNORM, SNORM, USCALED, SSCALED, UINT, SINT, then 16 bits' SFLOAT) */
    static const signed char nth[8] = {4, 1, 0, 5, 4, 2, 3, 6};
    VkFormat f = VK_FORMAT_UNDEFINED, first = VK_FORMAT_UNDEFINED;
    switch (size) {
    case 0x01: case 0x02: case 0x04: case 0x12:
        first = size == 0x01 ? VK_FORMAT_R32G32B32A32_UINT : size == 0x02 ? VK_FORMAT_R32G32B32_UINT : size == 0x04 ? VK_FORMAT_R32G32_UINT : VK_FORMAT_R32_UINT;
        if (type == 7) f = first + 2;
        else if (type == 3) f = first + 1;
        else if (type == 4 || !type) f = first;
        first = VK_FORMAT_UNDEFINED;
        break;
    case 0x03: first = VK_FORMAT_R16G16B16A16_UNORM; break;
    case 0x05: first = VK_FORMAT_R16G16B16_UNORM; break;
    case 0x0F: first = VK_FORMAT_R16G16_UNORM; break;
    case 0x1B: first = VK_FORMAT_R16_UNORM; break;
    case 0x0A: case 0x33: first = swap ? VK_FORMAT_B8G8R8A8_UNORM : VK_FORMAT_R8G8B8A8_UNORM; break;
    case 0x13: first = swap ? VK_FORMAT_B8G8R8_UNORM : VK_FORMAT_R8G8B8_UNORM; break;
    case 0x18: case 0x32: first = VK_FORMAT_R8G8_UNORM; break;
    case 0x1D: case 0x34: first = VK_FORMAT_R8_UNORM; break;
    case 0x30: first = swap ? VK_FORMAT_A2R10G10B10_UNORM_PACK32 : VK_FORMAT_A2B10G10R10_UNORM_PACK32; break;
    }
    int wide = size == 0x03 || size == 0x05 || size == 0x0F || size == 0x1B;
    if (first && (type != 7 || wide)) f = first + nth[type];
    return f;
}
static int vertex_format_fetched(VkFormat f) {
    VkFormatProperties fp;
    vkGetPhysicalDeviceFormatProperties(physical, f, &fp);
    return (fp.bufferFeatures & VK_FORMAT_FEATURE_VERTEX_BUFFER_BIT) != 0;
}
/* Every format a program of the game can ask for (vertex_format_of), asked of the card once at the start: 1 if it fetches them all. With one
 * missing the programs fetch the vertices, as on the other cards - the choice is in their code, so it can't change while the game runs. */
static int vertex_formats_all(void) {
    static const unsigned char sizes[] = {0x01, 0x02, 0x03, 0x04, 0x05, 0x0A, 0x0F, 0x12, 0x13, 0x18, 0x1B, 0x1D, 0x30, 0x32, 0x33, 0x34};
    const char *fake = getenv("SSBU_VK_VERTEX_INPUT_LACKS");   /* (a test: a Vulkan format's number, as if the card did not fetch it) */
    int lacks = fake && *fake ? atoi(fake) : 0;
    for (u32 i = 0; i < sizeof sizes; i++)
        for (u32 type = 0; type < 8; type++)
            for (u32 swap = 0; swap < 2; swap++) {
                VkFormat f = vertex_format_of((u32)sizes[i] << 21 | type << 27 | swap << 31);
                if (f && ((int)f == lacks || !vertex_format_fetched(f))) {
                    fprintf(stderr, "[vulkan] the card does not fetch vertices of Vulkan's format %d (size %02x type %u%s)\n", (int)f, sizes[i], type, swap ? ", swapped" : "");
                    return 0;
                }
            }
    return 1;
}
/* The version of NVIDIA's own driver (its first number), 0: another driver, or another card. VK_EXT_legacy_vertex_attributes came with 555.
 * tools/shader_aot.py vertices_by_card reads the same, so that the preparation makes the programs this start reads. */
#define VERTEX_INPUT_DRIVER 555
static int nvidia_driver(char *line, size_t size) {
    line[0] = 0;
    FILE *f = fopen("/sys/module/nvidia/version", "r");
    if (!f) return 0;
    if (!fgets(line, (int)size, f)) line[0] = 0;
    fclose(f);
    line[strcspn(line, "\r\n")] = 0;
    return atoi(line);
}
/* The card or its driver has not all of it: said in a file to the preparations to come (the driver's version, so that a newer one is
 * asked again), which then make the programs that fetch. */
static void vertex_input_refused(int refused, const char *driver) {
    char path[1200];
    snprintf(path, sizeof path, "%s/vertices_by_program.txt", cache_dir());
    if (!refused) { remove(path); return; }
    FILE *f = fopen(path, "w");
    if (f) { fprintf(f, "%s\n", driver); fclose(f); }
}
static VkFormat vertex_format(u32 fmt) {
    static struct { u32 fmt; VkFormat f; } memo[256];
    u32 slot = (fmt >> 21) * 0x9E3779B1u >> 24;
    if (memo[slot].fmt == (fmt | 1)) return memo[slot].f;
    u32 size = (fmt >> 21) & 0x3F, type = (fmt >> 27) & 7, swap = fmt >> 31;
    VkFormat f = vertex_format_of(fmt);
    if (f && !vertex_format_fetched(f)) f = VK_FORMAT_UNDEFINED;
    if (!f) fprintf(stderr, "[vulkan] a vertex format the card does not fetch: size %02x type %u%s\n", size, type, swap ? ", swapped" : "");
    memo[slot].fmt = fmt | 1;
    memo[slot].f = f;
    return f;
}

/* The draw's attributes for the card to fetch (params' words as the streams' loop leaves them, before shader_attr_words). */
static void vertex_inputs(VkCommandBuffer c, u32 mask, const u32 attr[32][4], const VkBufferView *views, u32 base_instance) {
    u32 key[32], lo = 32, hi = 0;
    VkFormat format[32];
    VkBuffer buf[32];
    VkDeviceSize off[32], size[32];
    for (u32 m = mask; m; m &= m - 1) {
        u32 n = (u32)__builtin_ctz(m), fmt = attr[n][0];
        const ViewOf *v = attr[n][3] && !(fmt & 0x40) ? view_of(views[n]) : NULL;
        buf[n] = dummy_buffer; off[n] = 0; size[n] = 256;
        u32 stride = 0;
        format[n] = VK_FORMAT_R32_SFLOAT;   /* (nothing there: 0, 0, 0, 1.0) */
        VkFormat f = v ? vertex_format(fmt & 0xFFE00000u) : VK_FORMAT_UNDEFINED;
        if (v && (!f || attr[n][1] > 2048)) vk_stat_vi_odd++;   /* (or a stride over the 2,048 bytes Vulkan promises) */
        if (f) {
            u64 at = ((fmt >> 7) & 0x3FFF) + (attr[n][2] ? (u64)base_instance * attr[n][1] : 0);   /* (each draw is one instance) */
            format[n] = f;
            if (at < v->size) {   /* (past the end: zeros, as the texel buffers read) */
                buf[n] = v->buf; off[n] = v->off + at; size[n] = v->size - at;
                stride = attr[n][2] ? 0 : attr[n][1];
            }
        }
        key[n] = (u32)format[n] << 12 | stride;
        if (buf[n] != bound.vi_buf[n] || off[n] != bound.vi_off[n] || size[n] != bound.vi_size[n]) { if (n < lo) lo = n; hi = n + 1; }
    }
    int same = bound.vi_set && bound.vi_mask == mask;
    for (u32 m = mask; m && same; m &= m - 1) { u32 n = (u32)__builtin_ctz(m); same = bound.vi_key[n] == key[n]; }
    if (!same) {
        VkVertexInputBindingDescription2EXT b[32];
        VkVertexInputAttributeDescription2EXT a[32];
        u32 k = 0;
        for (u32 m = mask; m; m &= m - 1, k++) {
            u32 n = (u32)__builtin_ctz(m);
            b[k] = (VkVertexInputBindingDescription2EXT){VK_STRUCTURE_TYPE_VERTEX_INPUT_BINDING_DESCRIPTION_2_EXT, NULL, n, key[n] & 0xFFF, VK_VERTEX_INPUT_RATE_VERTEX, 1};
            a[k] = (VkVertexInputAttributeDescription2EXT){VK_STRUCTURE_TYPE_VERTEX_INPUT_ATTRIBUTE_DESCRIPTION_2_EXT, NULL, n, n, format[n], 0};
            bound.vi_key[n] = key[n];
        }
        vkCmdSetVertexInputEXT(c, k, b, k, a);
        bound.vi_set = 1;
        bound.vi_mask = mask;
        vk_stat_vi_sets++;
    }
    for (u32 n = lo; n < hi;) {   /* (the runs of attributes that changed) */
        if (!(mask >> n & 1) || (buf[n] == bound.vi_buf[n] && off[n] == bound.vi_off[n] && size[n] == bound.vi_size[n])) { n++; continue; }
        u32 e = n;
        for (; e < hi && (mask >> e & 1) && !(buf[e] == bound.vi_buf[e] && off[e] == bound.vi_off[e] && size[e] == bound.vi_size[e]); e++) {
            bound.vi_buf[e] = buf[e]; bound.vi_off[e] = off[e]; bound.vi_size[e] = size[e];
        }
        vkCmdBindVertexBuffers2EXT(c, n, e - n, &buf[n], &off[n], &size[n], NULL);
        vk_stat_vi_binds++;
        n = e;
    }
}
#endif

/* Sets already written this frame, by what they hold (the program, the parameters' buffer - its offset is
 * the bind's - and every view, image and sampler): a draw binding the same as an earlier one (a material's
 * draws, the same constants compared equal) takes that set instead of a new one written. */
#define SET_SLOTS 2048
#define SET_KEY (2 + 18 + 32 + 16 + 64)
typedef struct SetSlot { u64 serial; u32 n; VkDescriptorSet set; u64 key[SET_KEY]; } SetSlot;
static SetSlot *set_slots;
typedef union TmplSlot { VkDescriptorBufferInfo b; VkBufferView v; VkDescriptorImageInfo i; } TmplSlot;   /* (an update template's data, one a descriptor) */
static u64 vk_stat_sets_made, vk_stat_sets_kept, vk_stat_index_reused, vk_stat_params_kept, vk_stat_binds_kept;
static VkDescriptorSet stage_set(VShader *s, const StageBinds *b, VkBuffer pbuf) {
    u64 key[SET_KEY];
    u32 nk = 0;
    u32 cmask = s->info.cbuf_mask & 0x3FFFFu;
    u32 imask = s->stage == SHADER_VERTEX ? s->info.inputs : 0;
#ifdef __linux__
    if (vertex_input) imask = 0;   /* (bound as vertex buffers) */
#endif
    key[nk++] = (u64)(uintptr_t)s;
    key[nk++] = (u64)(uintptr_t)pbuf;
    for (u32 m = cmask; m; m &= m - 1) key[nk++] = (u64)(uintptr_t)b->cb[(u32)__builtin_ctz(m)];
    for (u32 m = imask; m; m &= m - 1) key[nk++] = (u64)(uintptr_t)b->vb[(u32)__builtin_ctz(m)];
    for (u32 k = 0; k < s->info.sb_count && k < 16; k++) key[nk++] = (u64)(uintptr_t)b->gm[k];
    for (u32 k = 0; k < s->info.ntex && k < 32; k++) { key[nk++] = (u64)(uintptr_t)b->tex[k]; key[nk++] = (u64)(uintptr_t)b->smp[k]; }
    u64 h = 1469598103934665603ull;
    for (u32 i = 0; i < nk; i++) h = (h ^ key[i]) * 0x100000001B3ull;
    if (!set_slots) set_slots = calloc(SET_SLOTS, sizeof *set_slots);
    u64 serial = frames[frame_at].serial;
    SetSlot *slot = set_slots ? &set_slots[(h >> 40) & (SET_SLOTS - 1)] : NULL;
    if (slot && slot->serial == serial && slot->n == nk && !memcmp(slot->key, key, nk * sizeof *key)) {
        vk_stat_sets_kept++;
        return slot->set;
    }
    VkDescriptorSet set = new_set(gfx_set_layout);
    if (!set) return VK_NULL_HANDLE;
    vk_stat_sets_made++;
    if (slot) { slot->serial = serial; slot->n = nk; slot->set = set; memcpy(slot->key, key, nk * sizeof *key); }
    /* (through the program's update template: the same writes in one call the driver need not take apart,
     * measured some 10% of a draw's time in the character select screen's 3,200 draws a frame) */
    if (!s->tmpl && !s->tmpl_failed && memo_on()) {
        VkDescriptorUpdateTemplateEntry e[1 + 18 + 32 + 16 + 64];
        u32 ne = 0;
#define ENTRY(binding, type) (e[ne] = (VkDescriptorUpdateTemplateEntry){binding, 0, 1, type, ne * sizeof(TmplSlot), sizeof(TmplSlot)}, ne++)
        ENTRY(SPIRV_BINDING_CBV(0), VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC);
        for (u32 m = cmask; m; m &= m - 1) ENTRY(SPIRV_BINDING_SRV((u32)__builtin_ctz(m)), VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER);
        for (u32 m = imask; m; m &= m - 1) ENTRY(SPIRV_BINDING_SRV(18 + (u32)__builtin_ctz(m)), VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER);
        for (u32 k = 0; k < s->info.sb_count && k < 16; k++) ENTRY(SPIRV_BINDING_SRV(96 + k), VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER);
        for (u32 k = 0; k < s->info.ntex && k < 32; k++) {
            ENTRY(SPIRV_BINDING_SRV(64 + k), VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE);
            ENTRY(SPIRV_BINDING_SAMPLER(k), VK_DESCRIPTOR_TYPE_SAMPLER);
        }
#undef ENTRY
        VkDescriptorUpdateTemplateCreateInfo ti = {VK_STRUCTURE_TYPE_DESCRIPTOR_UPDATE_TEMPLATE_CREATE_INFO, NULL, 0, ne, e,
                                                   VK_DESCRIPTOR_UPDATE_TEMPLATE_TYPE_DESCRIPTOR_SET, gfx_set_layout, VK_PIPELINE_BIND_POINT_GRAPHICS, VK_NULL_HANDLE, 0};
        if (vkCreateDescriptorUpdateTemplate(device, &ti, NULL, &s->tmpl) != VK_SUCCESS) { s->tmpl = VK_NULL_HANDLE; s->tmpl_failed = 1; }
    }
    if (s->tmpl && memo_on()) {
        TmplSlot d[1 + 18 + 32 + 16 + 64];
        u32 nd = 0;
        d[nd++].b = (VkDescriptorBufferInfo){pbuf, 0, sizeof(DrawParams)};
        for (u32 m = cmask; m; m &= m - 1) { u32 k = (u32)__builtin_ctz(m); d[nd++].v = b->cb[k] ? b->cb[k] : dummy_texels; }
        for (u32 m = imask; m; m &= m - 1) { u32 k = (u32)__builtin_ctz(m); d[nd++].v = b->vb[k] ? b->vb[k] : dummy_texels; }
        for (u32 k = 0; k < s->info.sb_count && k < 16; k++) d[nd++].v = b->gm[k] ? b->gm[k] : dummy_texels;
        for (u32 k = 0; k < s->info.ntex && k < 32; k++) {
            VkImageView v = b->tex[k] ? b->tex[k] : dummy_views[s->info.tex[k].type & 7];
            if (!v) v = dummy_views[TEX_2D];
            d[nd++].i = (VkDescriptorImageInfo){VK_NULL_HANDLE, v, VK_IMAGE_LAYOUT_GENERAL};
            d[nd++].i = (VkDescriptorImageInfo){b->smp[k] ? b->smp[k] : default_sampler, VK_NULL_HANDLE, VK_IMAGE_LAYOUT_UNDEFINED};
        }
        vkUpdateDescriptorSetWithTemplate(device, set, s->tmpl, d);
        return set;
    }
    VkWriteDescriptorSet w[1 + 18 + 32 + 16 + 64];
    VkDescriptorImageInfo ii[64];
    u32 n = 0, ni = 0;
    VkDescriptorBufferInfo params = {pbuf, 0, sizeof(DrawParams)};
    w[n++] = (VkWriteDescriptorSet){VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET, NULL, set, SPIRV_BINDING_CBV(0), 0, 1, VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC, NULL, &params, NULL};
    for (u32 m = cmask; m; m &= m - 1) {
        u32 k = (u32)__builtin_ctz(m);
        w[n++] = (VkWriteDescriptorSet){VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET, NULL, set, SPIRV_BINDING_SRV(k), 0, 1,
                                        VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER, NULL, NULL, b->cb[k] ? &b->cb[k] : &dummy_texels};
    }
    for (u32 m = imask; m; m &= m - 1) {
        u32 k = (u32)__builtin_ctz(m);
        w[n++] = (VkWriteDescriptorSet){VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET, NULL, set, SPIRV_BINDING_SRV(18 + k), 0, 1,
                                        VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER, NULL, NULL, b->vb[k] ? &b->vb[k] : &dummy_texels};
    }
    for (u32 k = 0; k < s->info.sb_count && k < 16; k++)
        w[n++] = (VkWriteDescriptorSet){VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET, NULL, set, SPIRV_BINDING_SRV(96 + k), 0, 1,
                                        VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER, NULL, NULL, b->gm[k] ? &b->gm[k] : &dummy_texels};
    for (u32 k = 0; k < s->info.ntex && k < 32; k++) {
        VkImageView v = b->tex[k] ? b->tex[k] : dummy_views[s->info.tex[k].type & 7];
        if (!v) v = dummy_views[TEX_2D];
        ii[ni] = (VkDescriptorImageInfo){VK_NULL_HANDLE, v, VK_IMAGE_LAYOUT_GENERAL};
        w[n++] = (VkWriteDescriptorSet){VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET, NULL, set, SPIRV_BINDING_SRV(64 + k), 0, 1,
                                        VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, &ii[ni++], NULL, NULL};
        ii[ni] = (VkDescriptorImageInfo){b->smp[k] ? b->smp[k] : default_sampler, VK_NULL_HANDLE, VK_IMAGE_LAYOUT_UNDEFINED};
        w[n++] = (VkWriteDescriptorSet){VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET, NULL, set, SPIRV_BINDING_SAMPLER(k), 0, 1,
                                        VK_DESCRIPTOR_TYPE_SAMPLER, &ii[ni++], NULL, NULL};
    }
    vkUpdateDescriptorSets(device, n, w, 0, NULL);
    return set;
}

static u64 vk_ns_phase[8];   /* (time in a draw's parts: shaders, targets, state and pipeline, streams, resources, indices, sets, recording) */

/* ---- the recording thread ------------------------------------------------------------------------------
 * One thread did every part of every draw: what reads guest memory and the GPU's state (programs, targets, the
 * pipeline, the streams, the constant buffers, the textures, the indices), then the Vulkan side - the descriptor
 * sets written and the commands recorded - a quarter of its time on a busy stage at 240 frames a second, and the
 * thread was the frame rate's limit (the card itself 1-1.5 ms a picture). Now the drawing thread does the first
 * part and hands each draw to a thread of its own (a DrawRec, in a ring), which writes its sets and records it, in
 * order, while the drawing thread goes on with the next. The recording thread owns the command buffer's draws and
 * what they leave bound (rp, bound, the sets of a frame); everything else that records into the frame (clears,
 * copies, uploads, launches, blits, presents: outside(), submit(), a frame begun, a set made elsewhere) waits for
 * it to catch up first (rec_drain), so the commands stay in the order the game gave them. Nothing it does reads
 * guest memory. SSBU_VK_RECORD_THREAD=0: one thread, as before (also with SSBU_VK_GPU_TIME, or SSBU_VK_MEMO off). */
typedef struct DrawRec {
    int next;   /* (the draw before's next instance: only poff is its own, nothing else here is written - draw_instance) */
    VShader *vs, *ps;
    VkPipeline pipe;
    VkBuffer pbuf;
    u32 poff;
    StageBinds vb, pb;
    u32 ncolor, area_w, area_h, nsamp, count, first;
    int samp_many, own_depth_read, writes_depth, has_stencil, indexed;
    i32 voff;
    VkImageView colors[8], depth;
    VkImage images[9], samp[48];   /* (the attachments; the render targets it samples: the open rendering ends first if it has one) */
    VkFormat zfmt;
    VkViewport vp;
    VkRect2D scissor;
    u32 blend[4], stencil[6];
    VkBuffer ibuf;
    VkDeviceSize ioff;
    VkIndexType itype;
#ifdef __linux__   /* (vertex_inputs) */
    u32 vi_mask, base_instance, vi_attr[32][4];
#endif
} DrawRec;
#define RECS 1024
/* A draw that only asks for the next instance of the one before (2026-12-27). The driver's macros draw n instances as n draws,
 * and each was a draw from scratch here: its programs, targets, pipeline, streams, constant buffers and textures all looked
 * up again to find what the one before had found. A stage full of particle effects - the World of Light's last stage as HDR
 * has it: some 3,000 draws a picture as its effects build up, 1.6 us each - kept the drawing thread from 240 pictures a second
 * and the game waiting for it (its card had 1.4 ms of work a picture). With no method between them that changes anything
 * (gpu_regs_gen), in one submission, with nothing written or recorded meanwhile, the instance's number is all that differs:
 * its parameters are written and the draw is recorded again. SSBU_VK_INSTANCES=0: each looked up, as before. */
static struct {
    volatile int ok;
    int indexed;
    u32 topo, ninst, inst[32], at[32], stride[32];   /* (attributes whose place the instance moves: glslang's, shader_attr_words) */
    const u32 *regs;
    u64 gen, batch, serial, wseq, tex;
} again;
static struct { int ok, indexed; u32 count, first; i32 voff; } rec_last;   /* (the recording side's: the last whole draw) */
static DrawParams last_params;   /* (the last draw's, and where its copy in the frame's upload memory is) */
static u64 last_params_serial;
static VkBuffer last_pbuf;
static VkDeviceSize last_poff;
static u64 vk_stat_instances;
static DrawRec *recs;
static volatile u64 rec_head, rec_tail;   /* (draws handed over, and recorded) */
static u64 rec_next;   /* (the drawing side's: draws written into the ring - handed over a few at a time, rec_push) */
static volatile LONG rec_sleeping;
static HANDLE rec_event;
static volatile DWORD rec_tid;
static int rec_running;
static u64 vk_stat_recorded, vk_stat_rec_skipped, vk_ns_rec_busy, vk_ns_rec_full, vk_ns_rec_drain, vk_stat_rec_drains, vk_stat_rec_fulls;
static void draw_record(DrawRec *r);
static DWORD WINAPI rec_main(void *arg) {
    (void)arg;
    rec_tid = GetCurrentThreadId();
    u64 busy_from = 0;
    for (;;) {
        u64 t = rec_tail;
        if (t != __atomic_load_n(&rec_head, __ATOMIC_ACQUIRE)) {
            if (!busy_from) busy_from = rt_clock_ns();
            draw_record(&recs[t % RECS]);
            __atomic_store_n(&rec_tail, t + 1, __ATOMIC_RELEASE);
            continue;
        }
        if (busy_from) { vk_ns_rec_busy += rt_clock_ns() - busy_from; busy_from = 0; }
        /* (2026-12-06: 2000 pauses before it sleeps, not 20000 - a profile on Final Destination at 240 found this thread
         * 97% busy, 77% of it here, spinning with nothing to record: a core kept at full load beside the game's thread,
         * which shares its power and clock with it. SSBU_VK_REC_SPIN=<pauses> to try others) */
        static u32 spin;
        if (!spin) { const char *v = getenv("SSBU_VK_REC_SPIN"); spin = v && atoi(v) > 0 ? (u32)atoi(v) : 2000; }
        for (u32 i = 0; i < spin && t == __atomic_load_n(&rec_head, __ATOMIC_ACQUIRE); i++) YieldProcessor();
        if (t != __atomic_load_n(&rec_head, __ATOMIC_ACQUIRE)) continue;
        __atomic_store_n(&rec_sleeping, 1, __ATOMIC_SEQ_CST);
        if (t == __atomic_load_n(&rec_head, __ATOMIC_SEQ_CST)) WaitForSingleObject(rec_event, 2);
        __atomic_store_n(&rec_sleeping, 0, __ATOMIC_SEQ_CST);
    }
    return 0;
}
static int rec_on(void) {
    static int on = -1;
    if (on < 0) {
        const char *v = getenv("SSBU_VK_RECORD_THREAD");
        SYSTEM_INFO si;
        GetSystemInfo(&si);
        on = v && *v ? atoi(v) != 0 : si.dwNumberOfProcessors >= 4;
        if (gpu_time_on() || memo_on() != 1) on = 0;
        if (on) {
            recs = calloc(RECS, sizeof *recs);
            rec_event = CreateEventA(NULL, FALSE, FALSE, NULL);
            HANDLE h = recs && rec_event ? CreateThread(NULL, 1 << 20, rec_main, NULL, 0, NULL) : NULL;
            if (h) {
                SetThreadPriority(h, THREAD_PRIORITY_ABOVE_NORMAL);
                CloseHandle(h);
                while (!rec_tid) SwitchToThread();
                rec_running = 1;
            } else on = 0;
        }
        fprintf(stderr, "[vulkan] draws: %s\n", on ? "their commands recorded by a thread of their own (SSBU_VK_RECORD_THREAD=0: one thread)"
                                                  : "prepared and recorded on one thread (SSBU_VK_RECORD_THREAD=1: a recording thread)");
    }
    return on;
}
/* Every draw handed over recorded: before anything else records into the frame. (The recording thread itself never waits.) */
/* The draws written so far, handed over. (One at a time each cost the drawing thread a wait for the other's copy of the count:
 * a twelfth of its time on a busy stage, 2026-12-27.) What waits for the recording thread hands them over first. */
static void rec_publish(void) {
    if (rec_next == rec_head) return;
    __atomic_store_n(&rec_head, rec_next, __ATOMIC_SEQ_CST);
    if (__atomic_load_n(&rec_sleeping, __ATOMIC_SEQ_CST)) SetEvent(rec_event);
}
static void rec_drain(void) {
    if (!rec_running || GetCurrentThreadId() != rec_tid) again.ok = 0;   /* (something else records: the next draw is looked at whole) */
    if (rec_running && GetCurrentThreadId() != rec_tid) rec_publish();
    if (!rec_running || GetCurrentThreadId() == rec_tid || rec_tail == __atomic_load_n(&rec_head, __ATOMIC_ACQUIRE)) return;
    u64 t0 = rt_clock_ns();
    for (u32 n = 0; __atomic_load_n(&rec_tail, __ATOMIC_ACQUIRE) != rec_head; n++) {
        if (rec_sleeping) SetEvent(rec_event);
        if (n > 2000) SwitchToThread(); else YieldProcessor();
    }
    vk_ns_rec_drain += rt_clock_ns() - t0;
    vk_stat_rec_drains++;
}
/* The next draw's record, to fill (waiting while the ring is full) */
static DrawRec *rec_take(void) {
    if (rec_next - __atomic_load_n(&rec_tail, __ATOMIC_ACQUIRE) >= RECS) {
        rec_publish();
        u64 t0 = rt_clock_ns();
        while (rec_next - __atomic_load_n(&rec_tail, __ATOMIC_ACQUIRE) >= RECS) { if (rec_sleeping) SetEvent(rec_event); YieldProcessor(); }
        vk_ns_rec_full += rt_clock_ns() - t0;
        vk_stat_rec_fulls++;
    }
    return &recs[rec_next % RECS];
}
static void rec_push(void) {
    if (++rec_next - rec_head >= 16) rec_publish();
}
/* A draw's Vulkan side: its descriptor sets, the rendering it goes into, its state and the draw itself. */
static void draw_record(DrawRec *r) {
    static u32 n;
    if (r->next) {   /* (its sets, its rendering and its state are the one's before) */
        if (!rec_last.ok) { vk_stat_rec_skipped++; return; }
        VkCommandBuffer c = cmd();
        uint32_t off[2] = {r->poff, r->poff};
        u32 ns = bound.sets[1] ? 2 : 1;
        vkCmdBindDescriptorSets(c, VK_PIPELINE_BIND_POINT_GRAPHICS, gfx_layout, 0, ns, bound.sets, ns, off);
        bound.poff = r->poff;
        if (rec_last.indexed) vkCmdDrawIndexed(c, rec_last.count, 1, 0, rec_last.voff, 0);
        else vkCmdDraw(c, rec_last.count, 1, rec_last.first, 0);
        vk_stat_recorded++;
        return;
    }
    rec_last.ok = 0;
    int timing = (n++ & (TIMING_EVERY - 1)) == 0;
    u64 tp = timing ? rt_clock_ns() : 0;
    VkDescriptorSet sets[2] = {stage_set(r->vs, &r->vb, r->pbuf), r->ps ? stage_set(r->ps, &r->pb, r->pbuf) : VK_NULL_HANDLE};
    if (!sets[0] || (r->ps && !sets[1])) { vk_stat_rec_skipped++; return; }
    if (timing) { u64 tn = rt_clock_ns(); vk_ns_phase[6] += (tn - tp) * TIMING_EVERY; tp = tn; }
    /* the rendering: the open one if it has these attachments (and holds nothing this draw samples), else a new one */
    int ends = 0;
    if (rp.active) {
        ends = r->samp_many || (r->own_depth_read && rp.depth_written && rp.images[8] == r->images[8]);
        for (u32 j = 0; j < r->nsamp && !ends; j++)
            for (u32 i = 0; i < 9; i++) ends |= rp.images[i] == r->samp[j];
        /* (soft particles read the depth, then a draw writes it: the reads finish first, or they see the new depth. And the draws
         * that read it go into a rendering that never writes it - store op none, so nothing there is written while it is read, at
         * its end either; one that may write depth or stencil ends that one first) */
        ends |= (rp.depth_sampled || rp.depth_kept) && r->writes_depth;
        ends |= r->own_depth_read && !rp.depth_kept;
    }
    if (rp.active && (ends || rp.ncolor != r->ncolor || rp.depth != r->depth || memcmp(rp.color, r->colors, sizeof r->colors))) end_rendering();
    VkCommandBuffer c = cmd();
    if (!rp.active) {
        VkRenderingAttachmentInfoKHR ca[8], da;
        memset(ca, 0, sizeof ca);
        for (u32 i = 0; i < r->ncolor; i++)
            ca[i] = (VkRenderingAttachmentInfoKHR){VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO_KHR, NULL, r->colors[i], VK_IMAGE_LAYOUT_GENERAL,
                                                    VK_RESOLVE_MODE_NONE, VK_NULL_HANDLE, VK_IMAGE_LAYOUT_UNDEFINED,
                                                    VK_ATTACHMENT_LOAD_OP_LOAD, VK_ATTACHMENT_STORE_OP_STORE};
        da = (VkRenderingAttachmentInfoKHR){VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO_KHR, NULL, r->depth, VK_IMAGE_LAYOUT_GENERAL,
                                             VK_RESOLVE_MODE_NONE, VK_NULL_HANDLE, VK_IMAGE_LAYOUT_UNDEFINED,
                                             VK_ATTACHMENT_LOAD_OP_LOAD, r->own_depth_read ? VK_ATTACHMENT_STORE_OP_NONE_KHR : VK_ATTACHMENT_STORE_OP_STORE};
        VkRenderingInfoKHR ri = {VK_STRUCTURE_TYPE_RENDERING_INFO_KHR, NULL, 0, {{0, 0}, {r->area_w, r->area_h}}, 1, 0, r->ncolor, ca,
                                 r->depth ? &da : NULL, r->depth && r->has_stencil ? &da : NULL};
        vkCmdBeginRenderingKHR(c, &ri);
        rp.active = 1;
        rp.ncolor = r->ncolor;
        rp.depth = r->depth;
        memcpy(rp.color, r->colors, sizeof r->colors);
        memcpy(rp.images, r->images, sizeof rp.images);
        rp.depth_written = rp.depth_sampled = 0;
        rp.depth_kept = r->own_depth_read;
        vk_stat_passes++;
    }
    /* (state the command buffer already has is not set again: bound) */
    if (bound.serial != frames[frame_at].serial) { memset(&bound, 0, sizeof bound); bound.serial = frames[frame_at].serial; }
    if (bound.pipe != r->pipe) { vkCmdBindPipeline(c, VK_PIPELINE_BIND_POINT_GRAPHICS, r->pipe); bound.pipe = r->pipe; }
#ifdef __linux__
    if (vertex_input) vertex_inputs(c, r->vi_mask, r->vi_attr, r->vb.vb, r->base_instance);
#endif
    uint32_t dyn_off[2] = {r->poff, r->poff};
    if (!bound.have || !memo_on() || bound.sets[0] != sets[0] || bound.poff != r->poff || (r->ps && bound.sets[1] != sets[1])) {
        vkCmdBindDescriptorSets(c, VK_PIPELINE_BIND_POINT_GRAPHICS, gfx_layout, 0, r->ps ? 2 : 1, sets, r->ps ? 2 : 1, dyn_off);
        bound.sets[0] = sets[0];
        bound.sets[1] = r->ps ? sets[1] : VK_NULL_HANDLE;   /* (with no pixel program the one bound before stays: not known as bound) */
        bound.poff = r->poff;
    } else vk_stat_binds_kept++;
    if (!bound.have || memcmp(&bound.vp, &r->vp, sizeof r->vp)) { vkCmdSetViewport(c, 0, 1, &r->vp); bound.vp = r->vp; }
    if (!bound.have || memcmp(&bound.scissor, &r->scissor, sizeof r->scissor)) { vkCmdSetScissor(c, 0, 1, &r->scissor); bound.scissor = r->scissor; }
    if (!bound.have || memcmp(bound.blend, r->blend, sizeof r->blend)) {
        float blend_const[4] = {f32_of(r->blend[0]), f32_of(r->blend[1]), f32_of(r->blend[2]), f32_of(r->blend[3])};
        vkCmdSetBlendConstants(c, blend_const);
        memcpy(bound.blend, r->blend, sizeof r->blend);
    }
    if (!bound.have || memcmp(bound.stencil, r->stencil, sizeof r->stencil)) {
        vkCmdSetStencilReference(c, VK_STENCIL_FACE_FRONT_BIT, r->stencil[0]);
        vkCmdSetStencilReference(c, VK_STENCIL_FACE_BACK_BIT, r->stencil[1]);
        vkCmdSetStencilWriteMask(c, VK_STENCIL_FACE_FRONT_BIT, r->stencil[2]);
        vkCmdSetStencilWriteMask(c, VK_STENCIL_FACE_BACK_BIT, r->stencil[3]);
        vkCmdSetStencilCompareMask(c, VK_STENCIL_FACE_FRONT_BIT, r->stencil[4]);
        vkCmdSetStencilCompareMask(c, VK_STENCIL_FACE_BACK_BIT, r->stencil[5]);
        memcpy(bound.stencil, r->stencil, sizeof r->stencil);
    }
    bound.have = 1;
    if (r->indexed) {
        if (bound.ibuf != r->ibuf || bound.ioff != r->ioff || bound.itype != r->itype) {
            vkCmdBindIndexBuffer(c, r->ibuf, r->ioff, r->itype);
            bound.ibuf = r->ibuf; bound.ioff = r->ioff; bound.itype = r->itype;
        }
        vkCmdDrawIndexed(c, r->count, 1, 0, r->voff, 0);
    } else vkCmdDraw(c, r->count, 1, r->first, 0);
    if (r->writes_depth) rp.depth_written = 1;
    if (r->own_depth_read) rp.depth_sampled = 1;
    if (timing) vk_ns_phase[7] += (rt_clock_ns() - tp) * TIMING_EVERY;
    rec_last.ok = 1; rec_last.indexed = r->indexed; rec_last.count = r->count; rec_last.first = r->first; rec_last.voff = r->voff;
    vk_stat_recorded++;
}
#define PHASE(k) do { if (vk_timing) { u64 tn_ = rt_clock_ns(); vk_ns_phase[k] += (tn_ - tp) * TIMING_EVERY; tp = tn_; } } while (0)
static void vk_draw_(const u32 *regs, const CbBinding cb[STAGES][18], int indexed);
extern u64 gpu_regs_gen;   /* (gpu.c) */
static int instances_on(void) {
    static int on = -1;
    if (on < 0) { const char *v = getenv("SSBU_VK_INSTANCES"); on = !(v && *v == '0'); }
    return on && memo_on() == 1 && gpu_time_ms <= 0
#ifdef __linux__
           && !vertex_input   /* (the card fetches the attributes: their buffers are bound for each instance) */
#endif
        ;
}
/* The next instance of the last draw, if that is all this one is: 1 drawn, 0 not - nothing is touched then. */
static int draw_instance(const u32 *regs, int indexed) {
    u32 begin = regs[M_BEGIN];
    if (!again.ok || !(begin & (1u << 26)) || (begin & 0xFFFF) != again.topo || again.gen != gpu_regs_gen || again.regs != regs ||
        again.indexed != indexed || again.batch != gpu_stat_batches) return 0;
    enter();   /* (what this thread wrote and has not said yet is said here) */
    VkBuffer buf;
    VkDeviceSize off;
    u8 *dst;
    if (!again.ok || again.wseq != write_seq || again.tex != tex_gen || again.serial != frames[frame_at].serial || last_params_serial != again.serial ||
        !(dst = arena(sizeof last_params, ubo_align, &buf, &off)) || buf != last_pbuf || !again.ok) {   /* (another block: its sets are the other's) */
        leave();
        return 0;
    }
    vk_stat_draws++;
    instance_counter++;
    last_params.base[1] = regs[M_GLOBAL_BASE_INSTANCE] + instance_counter;
    for (u32 i = 0; i < again.ninst; i++) last_params.attr[again.inst[i]][1] = again.at[i] + last_params.base[1] * again.stride[i];
    memcpy(dst, &last_params, sizeof last_params);
    last_poff = off;
    if (rec_on()) {
        DrawRec *r = rec_take();
        r->next = 1;
        r->poff = (u32)off;
        rec_push();
    } else {
        static DrawRec one;
        one.next = 1;
        one.poff = (u32)off;
        draw_record(&one);
    }
    vk_stat_instances++;
    vk_stat_drawn++;
    leave();
    return 1;
}
static void vk_draw(const u32 *regs, const CbBinding cb[STAGES][18], int indexed) {
    if (draw_instance(regs, indexed)) return;
    u64 t0 = rt_clock_ns();
    vk_draw_(regs, cb, indexed);
    InterlockedAdd64((volatile LONG64 *)&vk_ns_draw, (LONG64)(rt_clock_ns() - t0));
}
static volatile DWORD draw_thread;   /* (the thread drawing: its run time in the status lines) */
/* An effect (the blending only effects have) drawn into an sRGB picture without depth: seen at three moments of 17 online
 * matches on Linux, several effects at once, and on no Mac. The effects' own picture is 10 bits a colour, with depth: were they
 * drawn into another one, and was a rollback near? A line for each such draw, 20 a match; what is drawn stays as it was. */
static __attribute__((noinline)) void odd_target_note(const Surface *t, const PipeKey *k, u64 vs, u64 ps) {
    static u64 last_picture;
    static long long last_frame;
    static int lines;
    extern u64 gpu_stat_draws;   /* (gpu.c) */
    const GpuJobNow *j = &gpu_job_now;
    if (j->frame < last_frame || gfx_stat_presented - last_picture > 7200) lines = 0;   /* (another match: its frames start again; or two minutes without one) */
    last_frame = j->frame; last_picture = gfx_stat_presented;
    if (lines >= 20) return;
    lines++;
    rec_drain();   /* (rp is the recording thread's) */
    const Surface *own = NULL, *z = NULL;   /* (the effects' picture, and the depth picture, last asked for) */
    for (u32 i = 0; i < nsurfaces; i++) {
        const Surface *s = &surfaces[i];
        if (!s->image) continue;
        if (s->depth) { if (!z || s->used > z->used) z = s; }
        else if (s->view == VK_FORMAT_A2B10G10R10_UNORM_PACK32 && (!own || s->used > own->used)) own = s;
    }
    fprintf(stderr, "[vulkan] effect into a picture without depth: vs %016llx ps %016llx into %ux%u at %#llx; the effects' last picture %ux%u at %#llx (%llu targets ago), "
            "depth %ux%u at %#llx (%llu ago); picture %llu, fight frame %lld, %s, %lld frames since the load of rollback %lld; draw %llu of its submission, %s\n",
            (unsigned long long)vs, (unsigned long long)ps, t->width, t->height, (unsigned long long)t->guest,
            own ? own->width : 0, own ? own->height : 0, own ? (unsigned long long)own->guest : 0ull, own ? (unsigned long long)(tick - own->used) : 0ull,
            z ? z->width : 0, z ? z->height : 0, z ? (unsigned long long)z->guest : 0ull, z ? (unsigned long long)(tick - z->used) : 0ull,
            (unsigned long long)gfx_stat_presented, j->frame, j->again == 0 ? "a frame of its own" : j->again == 1 ? "a rollback's last frame run again" : "a frame run again",
            j->since, j->rollbacks, (unsigned long long)(gpu_stat_draws - j->draws),
            !rp.active ? "no target open before it" : rp.ncolor == k->ncolor && !rp.depth && rp.color[0] == t->att ? "the draw before it had the same target" : "the target just changed");
}
static void vk_draw_(const u32 *regs, const CbBinding cb[STAGES][18], int indexed) {
    enter();
    again.ok = 0;
    if (!draw_thread) draw_thread = GetCurrentThreadId();
    vk_timing = (vk_stat_draws & (TIMING_EVERY - 1)) == 0;
    u64 tp = vk_timing ? rt_clock_ns() : 0;
    vk_stat_draws++;
    u32 begin = regs[M_BEGIN];
    if (begin & (1u << 26)) instance_counter++;
    else if (!(begin & (1u << 27))) instance_counter = 0;
    int restart, topo = topology(begin & 0xFFFF, &restart);
    u64 region = (u64)regs[M_PROGRAM_REGION] << 32 | regs[M_PROGRAM_REGION + 1];
    u64 vs_g = gpu_va_to_guest(region + regs[M_PIPELINE(1) + 1]);
    u64 ps_g = regs[M_PIPELINE(5)] & 1 ? gpu_va_to_guest(region + regs[M_PIPELINE(5) + 1]) : 0;
    VShader *vs = vs_g ? find_shader(vs_g, SHADER_VERTEX, 0, cb[STAGE_VERTEX], 0) : NULL;
    if (vs && vs->table_hash == 1) {   /* (its jump table reads as zeros: shader_job said so; how many draws, at 10, 100, 1000 ...) */
        static u64 draws, next = 10;
        if (++draws == next) { next *= 10; fprintf(stderr, "[vulkan] jump table of zeros: %llu draws so far (picture %llu)\n", (unsigned long long)draws, (unsigned long long)gfx_stat_presented); }
    }
    /* (the pixel shader asked for once the vertex shader is translated: both are made at the same time) */
    VShader *ps_e = vs && vs->state == 1 && ps_g ? find_shader(ps_g, SHADER_PIXEL, vs->info.outputs, cb[STAGE_FRAGMENT], 0) : NULL;
    /* alpha to coverage on targets of one sample: the alpha test >= 0.5 (gpu_d3d11.c) */
    int a2c = (regs[M_ANTI_ALIAS_ALPHA_CONTROL] & 1) && !(regs[M_ALPHA_TEST] & 1) && !(vk_debug() & 64);
    u32 alpha_func = regs[M_ALPHA_TEST] & 1 && !(vk_debug() & 64) ? compare_func(regs[M_ALPHA_FUNC]) : a2c ? 7 : 8;
    VShader *pa_e = alpha_func != 8 && ps_e && ps_e->state == 1 && (ps_e->info.color_mask & 1)
                  ? find_shader(ps_g, SHADER_PIXEL, vs->info.outputs, cb[STAGE_FRAGMENT], 1) : NULL;
    VShader *ps = pa_e && pa_e->state == 1 ? pa_e : ps_e && ps_e->state == 1 ? ps_e : NULL;
    if (!vs || vs->state != 1 || (ps_g && !ps) || topo < 0) {
        if (topo < 0) vk_stat_skip_topology++; else vk_stat_skip_shader++;
        leave();
        return;
    }

    PHASE(0);
    /* render targets */
    Surface *rts[8] = {0}, *zs = NULL;
    u32 sel = regs[M_CT_SELECT], count = sel & 15, rt_w = 0, rt_h = 0, area_w = 16384, area_h = 16384;
    float rt_sx = 1.0f, rt_sy = 1.0f, rt_wide = 1.0f;   /* (rt_wide: the first colour target's widening, gpu_aspect.c) */
    if (count > 8) count = 8;
    for (u32 i = 0; i < count; i++) {
        u32 ct = (sel >> (4 + 3 * i)) & 7;
        u64 va = (u64)regs[M_CT(ct)] << 32 | regs[M_CT(ct) + 1];
        if (!va || !regs[M_CT(ct) + 4]) continue;
        Surface *sf = surface(gpu_va_to_guest(va), regs[M_CT(ct) + 2], regs[M_CT(ct) + 3], regs[M_CT(ct) + 4], 0);
        if (sf && !(features_of(sf->view) & VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BIT)) {   /* (left out: nothing drawn into it - say so) */
            warn_format("render target (this card cannot draw into it: what is drawn there stays black)", sf->format);
            continue;
        }
        if (!sf) continue;
        rts[i] = sf;
        if (!rt_w) { rt_w = sf->width; rt_h = sf->height; rt_sx = (float)sf->hw / sf->width; rt_sy = (float)sf->hh / sf->height; rt_wide = sf->wide; }
    }
    if (regs[M_ZT_SELECT] & 1) {
        u64 va = (u64)regs[M_ZT_A] << 32 | regs[M_ZT_A + 1];
        Surface *sf = surface(gpu_va_to_guest(va), regs[M_ZT_SIZE], regs[M_ZT_SIZE + 1], regs[M_ZT_A + 2], 1);
        if (sf && (features_of(sf->storage) & VK_FORMAT_FEATURE_DEPTH_STENCIL_ATTACHMENT_BIT)) {
            zs = sf;
            if (!rt_w) { rt_w = sf->width; rt_h = sf->height; rt_sx = (float)sf->hw / sf->width; rt_sy = (float)sf->hh / sf->height; }
        }
    }
    if (!rt_w) { vk_stat_skip_target++; leave(); return; }
    for (u32 i = 0; i < count; i++)
        if (rts[i]) { if (rts[i]->hw < area_w) area_w = rts[i]->hw; if (rts[i]->hh < area_h) area_h = rts[i]->hh; }
    if (zs) { if (zs->hw < area_w) area_w = zs->hw; if (zs->hh < area_h) area_h = zs->hh; }

    /* viewport and the clip-space fix-up (as gpu_d3d11.c's; Vulkan's viewport upside down: Direct3D's y) */
    DrawParams params;
    memset(&params, 0, sizeof params);
    float sx = f32_of(regs[M_VIEWPORT_SCALE(0)]), sy = f32_of(regs[M_VIEWPORT_SCALE(0) + 1]), sz = f32_of(regs[M_VIEWPORT_SCALE(0) + 2]);
    float ox = f32_of(regs[M_VIEWPORT_SCALE(0) + 3]), oy = f32_of(regs[M_VIEWPORT_SCALE(0) + 4]), oz = f32_of(regs[M_VIEWPORT_SCALE(0) + 5]);
    int lower_left = regs[M_WINDOW_ORIGIN] & 1;
    if (lower_left) { oy = (float)rt_h - oy; sy = -sy; }
    int minus_one = !(regs[M_VIEWPORT_Z_CLIP] & 1);
    float zmin = minus_one ? oz - sz : oz, zmax = oz + sz;
    if (zmin < 0) zmin = 0;
    if (zmin > 1) zmin = 1;
    if (zmax < 0) zmax = 0;
    if (zmax > 1) zmax = 1;
    float vx = ox - fabsf(sx), vy = oy - fabsf(sy), vw = 2 * fabsf(sx), vh = 2 * fabsf(sy);
    if (vw < 1) { vx = 0; vw = (float)rt_w; }
    if (vh < 1) { vy = 0; vh = (float)rt_h; }
    vx *= rt_sx; vw *= rt_sx;
    vy *= rt_sy; vh *= rt_sy;
    params.fix[0] = sx < 0 ? -1.0f : 1.0f;
    params.fix[1] = sy < 0 ? 1.0f : -1.0f;
    params.fix[2] = minus_one ? 0.5f : 1.0f;
    params.fix[3] = minus_one ? 0.5f : 0.0f;
    params.frag[0] = lower_left ? 1.0f : 0.0f;
    params.frag[1] = (float)rt_h;
    params.base[2] = f32_bits(1.0f / rt_sx);
    params.base[3] = f32_bits(1.0f / rt_sy);
    if (pa_e && ps == pa_e) { params.frag[2] = f32_of(alpha_test_mask(alpha_func)); params.frag[3] = a2c ? 0.5f : f32_of(regs[M_ALPHA_REF]); }
    int flipped = (!lower_left) != ((regs[M_WINDOW_ORIGIN] >> 4) & 1);
    VkRect2D scissor = {{0, 0}, {area_w, area_h}};
    if (regs[M_SCISSOR(0)] & 1) {
        u32 h = regs[M_SCISSOR(0) + 1], v = regs[M_SCISSOR(0) + 2];
        i32 l = (i32)(h & 0xFFFF), t = (i32)(v & 0xFFFF), r = (i32)(h >> 16), bm = (i32)(v >> 16);
        if (lower_left) { i32 tt = (i32)rt_h - bm; bm = (i32)rt_h - t; t = tt; }
        l = (i32)floorf((float)l * rt_sx); t = (i32)floorf((float)t * rt_sy);
        r = (i32)ceilf((float)r * rt_sx); bm = (i32)ceilf((float)bm * rt_sy);
        if (l < 0) l = 0;
        if (t < 0) t = 0;
        if (r > (i32)area_w) r = (i32)area_w;
        if (bm > (i32)area_h) bm = (i32)area_h;
        scissor = (VkRect2D){{l, t}, {r > l ? (u32)(r - l) : 0, bm > t ? (u32)(bm - t) : 0}};
    }

    PHASE(1);
    /* the pipeline's state */
    PipeKey key;
    memset(&key, 0, sizeof key);
    key.vs = (VkShaderModule)(uintptr_t)vs->prog;
    key.ps = ps ? (VkShaderModule)(uintptr_t)ps->prog : VK_NULL_HANDLE;
    key.topo = (u32)topo;
    key.restart = (u32)restart;
    key.fill = regs[M_FILL_MODE] == 0x1B01 && enabled.fillModeNonSolid;
    if ((regs[M_CULL_ENABLE] & 1) && !(vk_debug() & 4)) {
        u32 face = regs[M_CULL_FACE];
        key.cull = face == 0x404 ? VK_CULL_MODE_FRONT_BIT : face == 0x405 ? VK_CULL_MODE_BACK_BIT : 0;
    }
    key.front = (regs[M_FRONT_FACE] == 0x901) != flipped;
    VkFormat zfmt = zs ? zs->storage : VK_FORMAT_UNDEFINED;
    key.depth = zfmt;
    key.depth_test = (regs[M_DEPTH_TEST] & 1) && zs && !(vk_debug() & 2);
    key.depth_write = key.depth_test && (regs[M_DEPTH_WRITE] & 1);
    key.depth_func = compare_func(regs[M_DEPTH_FUNC]);
    key.stencil_test = (regs[M_STENCIL_TEST] & 1) && zs && has_stencil(zfmt) && !(vk_debug() & 2);
    key.sfront[0] = stencil_op(regs[M_STENCIL_OP_FAIL]); key.sfront[1] = stencil_op(regs[M_STENCIL_OP_ZFAIL]);
    key.sfront[2] = stencil_op(regs[M_STENCIL_OP_ZPASS]); key.sfront[3] = compare_func(regs[M_STENCIL_FUNC]);
    memcpy(key.sback, key.sfront, sizeof key.sback);
    if (regs[M_TWO_SIDED_STENCIL] & 1) {
        key.sback[0] = stencil_op(regs[M_BACK_STENCIL_OP_FAIL]); key.sback[1] = stencil_op(regs[M_BACK_STENCIL_OP_ZFAIL]);
        key.sback[2] = stencil_op(regs[M_BACK_STENCIL_OP_ZPASS]); key.sback[3] = compare_func(regs[M_BACK_STENCIL_FUNC]);
    }
    if (key.stencil_test && stencil_faces_swapped(regs)) {   /* (the references and masks below swap with them) */
        u32 t[4];
        memcpy(t, key.sfront, sizeof t); memcpy(key.sfront, key.sback, sizeof t); memcpy(key.sback, t, sizeof t);
    }
    if (!key.depth_test) key.depth_func = 8;
    if (!key.stencil_test) { memset(key.sfront, 0, sizeof key.sfront); memset(key.sback, 0, sizeof key.sback); key.sfront[3] = key.sback[3] = 8; }
    u32 ncolor = 0;
    for (u32 i = 0; i < count; i++) if (rts[i]) ncolor = i + 1;
    key.ncolor = ncolor;
    for (u32 i = 0; i < ncolor; i++) {
        u32 *bl = key.blend[i];
        key.color[i] = rts[i] ? rts[i]->view : VK_FORMAT_UNDEFINED;
        u32 mask = regs[M_CT_WRITE(i)];
        bl[7] = (mask & 1 ? 1 : 0) | (mask & 0x10 ? 2 : 0) | (mask & 0x100 ? 4 : 0) | (mask & 0x1000 ? 8 : 0);
        if (vk_debug() & 1) bl[7] = 15;
        bl[0] = (regs[M_BLEND_ENABLE(i)] & 1) && rts[i] && (features_of(rts[i]->view) & VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BLEND_BIT) && !(vk_debug() & 8);
        if (!rts[i]) bl[7] = 0;
        if (!bl[0]) continue;
        u32 base = regs[M_BLEND_STATE_PER_TARGET] & 1 ? M_BLEND_PER_TARGET(i) + 1 : 0, cop, csrc, cdst, aop, asrc, adst;
        if (base) { cop = regs[base]; csrc = regs[base + 1]; cdst = regs[base + 2]; aop = regs[base + 3]; asrc = regs[base + 4]; adst = regs[base + 5]; }
        else {
            cop = regs[M_BLEND_COLOR_OP]; csrc = regs[M_BLEND_COLOR_SRC]; cdst = regs[M_BLEND_COLOR_DST];
            aop = regs[M_BLEND_ALPHA_OP]; asrc = regs[M_BLEND_ALPHA_SRC]; adst = regs[M_BLEND_ALPHA_DST];
        }
        bl[1] = blend_op(cop); bl[2] = blend_factor(csrc); bl[3] = blend_factor(cdst);
        bl[4] = blend_op(aop); bl[5] = alpha_factor(blend_factor(asrc)); bl[6] = alpha_factor(blend_factor(adst));
        if (!enabled.dualSrcBlend)   /* (no second source: as if it were zero) */
            for (int j = 2; j <= 6; j++)
                if (j != 4 && dual_source((VkBlendFactor)bl[j]))
                    bl[j] = bl[j] == VK_BLEND_FACTOR_SRC1_COLOR || bl[j] == VK_BLEND_FACTOR_SRC1_ALPHA ? VK_BLEND_FACTOR_ZERO : VK_BLEND_FACTOR_ONE;
    }

    if (key.depth == VK_FORMAT_UNDEFINED && ncolor == 1 && key.color[0] == VK_FORMAT_R8G8B8A8_SRGB && key.blend[0][0] &&
        rts[0]->width >= 1280 && key.blend[0][5] == VK_BLEND_FACTOR_ZERO &&   /* (the last factor: an effect's; or one of the two of a KO burst's) */
        (key.blend[0][6] == VK_BLEND_FACTOR_DST_ALPHA || key.blend[0][6] == VK_BLEND_FACTOR_ONE || key.blend[0][6] == VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA))
        odd_target_note(rts[0], &key, vs->hash, ps ? ps->hash : 0);

    if (arc_out && ps && ps->hash == ZELDA_ARC_PS) {   /* (before the lookup: no pipeline made in play, none that failed) */
        if (!arc_asked++) fprintf(stderr, "[vulkan] the arc of Zelda's down smash was asked for the first time, frame %llu: left out on this card\n", (unsigned long long)frame_serial);
        arc_asked_at = frame_serial;
        leave();
        return;
    }
    /* (draws after one another mostly have the same state: the last one's pipeline without the lookup) */
    VkPipeline pipe = draw_last_pipe && memo_on() && !memcmp(&draw_last_key, &key, sizeof key) ? draw_last_pipe : get_pipeline(&key, vs, ps);
    if (!pipe) { vk_stat_skip_pipeline++; leave(); return; }
    if (pipe != draw_last_pipe) { draw_last_key = key; draw_last_pipe = pipe; }

    PHASE(2);
    /* vertex streams: each attribute the shader reads gets its stream's data (t18 + n) */
    /* (the draw's record: in the recording thread's ring, or here if there is none; not cleared, 2.6 KB a draw: each
     * binding a program declares is written below before it is read) */
    DrawRec here, *r = rec_on() ? rec_take() : &here;
    r->next = 0;
    again.ninst = 0;
    AspectDecision extra = {0};   /* (gpu_aspect.c: a second piece of this draw, recorded after it) */
    VkBufferView stream_view[32] = {0};
    u32 stream_skip[32] = {0};   /* (how far before the stream its view starts: added to its attributes' offsets) */
    for (u32 mask = vs->info.inputs; mask; mask &= mask - 1) {
        u32 n = (u32)__builtin_ctz(mask);
        r->vb.vb[n] = VK_NULL_HANDLE;
        u32 fmt = regs[M_VERTEX_ATTRIBUTE(n)], j = fmt & 0x1F;
        u32 st = regs[M_VERTEX_STREAM(j)];
        u64 start = (u64)regs[M_VERTEX_STREAM(j) + 1] << 32 | regs[M_VERTEX_STREAM(j) + 2];
        u64 limit = (u64)regs[M_VERTEX_STREAM_LIMIT(j)] << 32 | regs[M_VERTEX_STREAM_LIMIT(j) + 1];
        params.attr[n][0] = fmt;
        params.attr[n][1] = st & 0xFFF;
        params.attr[n][2] = regs[M_VERTEX_STREAM_INSTANCED(j)] & 1 ? (regs[M_VERTEX_STREAM(j) + 3] ? regs[M_VERTEX_STREAM(j) + 3] : 1) : 0;
        params.attr[n][3] = (st >> 12) & 1 && start;
        if (!params.attr[n][3]) continue;
        u64 size = limit >= start ? limit - start + 1 : 0;
        if (size > (64u << 20)) size = 64u << 20;
        u32 off = (fmt >> 7) & 0x3FFF;
        if (stream_view[j] && off + stream_skip[j] <= 0x3FFF) {   /* another attribute of the same stream */
            r->vb.vb[n] = stream_view[j];
            params.attr[n][0] = fmt + (stream_skip[j] << 7);
            continue;
        }
        /* a stream in data the GPU keeps (compute results) is read from there */
        Resident *res = nresidents && (start & 3) == 0 ? resident_covering(start, size) : NULL;
        if (res) {
            u32 skip;
            resident_check(res);
            VkBufferView v = resident_texels(res, start, size, &skip);
            if (v && off + skip <= 0x3FFF) {
                r->vb.vb[n] = stream_view[j] = v;
                stream_skip[j] = skip;
                params.attr[n][0] = fmt + (skip << 7);
                continue;
            }
        }
        stream_skip[j] = 0;
        /* (NOT a kept buffer, as the big constant buffers are: tried, 174 -> 41 GB uploaded in a run, and Donkey Kong
         * was drawn pale again at the fight's start - stale vertices; copied once a submission instead) */
#ifdef __linux__   /* (but one that never changes is kept: still_stream) */
        if ((r->vb.vb[n] = stream_view[j] = still_stream(start, (u32)size))) continue;
#endif
        VkBufferView kv = kept_stream(start, size);
        r->vb.vb[n] = stream_view[j] = kv ? kv : upload(start, (u32)size);
    }
    params.base[0] = regs[M_GLOBAL_BASE_VERTEX];
    params.base[1] = regs[M_GLOBAL_BASE_INSTANCE] + instance_counter;
#ifdef __linux__
    u32 vi_attr[32][4], base_instance = 0;
    if (vertex_input) {   /* (the formats are not the program's: the parameters stay the last draw's more often) */
        for (u32 mask = vs->info.inputs; mask; mask &= mask - 1) { u32 n = (u32)__builtin_ctz(mask); memcpy(vi_attr[n], params.attr[n], sizeof vi_attr[n]); }
        memset(params.attr, 0, sizeof params.attr);
        base_instance = params.base[1];   /* (left in params too: a program may read its instance's number, the text's do) */
    } else
#endif
    if (vs->glslang)   /* (its text has them worked out: the others' reads them as they are) */
        for (u32 mask = vs->info.inputs; mask; mask &= mask - 1) {
            static AttrMemo memo[32];   /* (the drawing thread's) */
            static int told;
            u32 n = (u32)__builtin_ctz(mask), *a = params.attr[n], raw[4];
            memcpy(raw, a, sizeof raw);
            if (raw[2] && raw[3] && !(raw[0] & 0x40)) {   /* (moved on by the instance: draw_instance) */
                again.inst[again.ninst] = n; again.at[again.ninst] = (raw[0] >> 7) & 0x3FFF; again.stride[again.ninst++] = raw[1] & 0xFFF;
            }
            if (!shader_attr_words(a, raw, params.base[1], &memo[n]) && !told++) fprintf(stderr, "[vulkan] a vertex format drawn with red and blue as they are: %08x\n", raw[0]);
        }
    PHASE(3);
    if (gpu_time_ms > 0) memset(draw_tex, 0, sizeof draw_tex);
    if (motion_active()) {   /* (gpu_motion.c: the draw, known by what it draws) */
        u64 ib = ((u64)regs[M_INDEX_BUFFER] << 32 | regs[M_INDEX_BUFFER + 1]) + regs[M_INDEX_BUFFER + 5];
        u64 vb0 = ((u64)regs[M_VERTEX_STREAM(0) + 1] << 32 | regs[M_VERTEX_STREAM(0) + 2]) + regs[M_VERTEX_ARRAY_START];
        motion_draw(vs->hash, ps ? ps->hash : 0, indexed ? ib : vb0, indexed ? regs[M_DRAW_INDEX_COUNT] : regs[M_VERTEX_ARRAY_COUNT],
                    (u64)(uintptr_t)rts[0], cb[STAGE_VERTEX][3].address, read_gpu);
    }
    stage_resources(regs, cb, SHADER_VERTEX, vs, &params, &r->vb);
    if (ps) stage_resources(regs, cb, SHADER_PIXEL, ps, &params, &r->pb);

    /* a render target this draw also samples reads as nothing (Direct3D unbinds it); one an open rendering
     * wrote reads what it wrote (the rendering ends first). Except its own depth target, for a draw that
     * writes neither depth nor stencil (soft particles, the KO zooms' backgrounds: they fade by the scene
     * depth): it stays the attachment, read-only for the draw, in the GENERAL layout it always has here,
     * and is sampled too - after a rendering that wrote it has ended, so the writes are seen. */
    int depth_read_only = !key.depth_write && !key.stencil_test, samples_own_depth = 0, samples_surface = 0, reads_wide = 0;
    r->nsamp = 0;
    r->samp_many = r->own_depth_read = 0;
    for (int st = 0; st < 2; st++) {
        StageBinds *b = st ? &r->pb : &r->vb;
        u32 ntex = st ? (ps ? ps->info.ntex : 0) : vs->info.ntex;
        for (u32 k = 0; k < ntex && k < 32; k++) {
            Surface *s = b->sampled[k];
            if (!s) continue;
            if (s->wide > 1.0f) reads_wide = 1;
            int own = s == zs && !depth_read_only;
            for (u32 i = 0; i < ncolor; i++) own |= rts[i] == s;
            /* (#353, black stages on AMD) Two fixes were written for the one report. #390 found the cause in the upload
             * memory (the stages' vertex streams in the card's CPU-visible memory: SSBU_VK_SYSMEM, on by default on
             * AMD), with the same fault and fix known from ssbu-recomp#127. This one was a guess made before it, never
             * run on an AMD card: that the driver draws black when a draw samples the depth attachment it is bound to,
             * so there it read as nothing, as before #289 - which costs soft particles their fade by the scene's
             * depth. It is the same case, so it is off by default now and AMD samples its own depth as the other
             * GPUs do; SSBU_VK_AMD_DEPTH_SELF=0 puts the workaround back (to try if a stage is still black with
             * SSBU_VK_SYSMEM on). */
            static int amd_self = -1;
            if (amd_self < 0) amd_self = limits_vendor != 0x1002 || !(getenv("SSBU_VK_AMD_DEPTH_SELF") && !strcmp(getenv("SSBU_VK_AMD_DEPTH_SELF"), "0"));
            if (s == zs && !own && !amd_self) {
                static int told_amd;
                if (!told_amd++) fprintf(stderr, "[gfx] vulkan: AMD: a draw's own depth target reads as nothing (SSBU_VK_AMD_DEPTH_SELF=0)\n");
                b->tex[k] = VK_NULL_HANDLE;
                continue;
            }
            if (s == zs && !own) {
                static int told;
                if (!told++) fprintf(stderr, "[gfx] vulkan: a draw samples its own depth target, read-only (soft particles)\n");
                samples_own_depth = 1;
                r->own_depth_read = 1;   /* (the open rendering ends first if it wrote this depth: draw_record) */
                continue;
            }
            if (own) { b->tex[k] = VK_NULL_HANDLE; continue; }
            samples_surface |= s->depth ? 2 : 1;
            if (r->nsamp < sizeof r->samp / sizeof *r->samp) r->samp[r->nsamp++] = s->image; else r->samp_many = 1;
        }
    }
    {   /* A wider picture (gpu_aspect.c, as gpu_d3d11.c applies it): the squeeze, the 2D clip, a bubble's shift */
        AspectDraw ad = {rt_wide, rt_w, rt_sx, (regs[M_DEPTH_TEST] & 1) && zs, compare_func(regs[M_DEPTH_FUNC]) == 8, reads_wide,
                         regs[M_SCISSOR(0)], regs[M_SCISSOR(0) + 1], vs, ps, vs->name, ps ? ps->name : NULL,
                         cb[STAGE_VERTEX][3].address, cb[STAGE_VERTEX][3].size, read_gpu};
        AspectDecision ao;
        aspect_draw(&ad, &ao);
        params.fix[0] *= ao.fix0;
        extra = ao;
        if (ao.clip) {
            i32 l = ao.clip_l < 0 ? 0 : ao.clip_l, r = ao.clip_r > (i32)area_w ? (i32)area_w : ao.clip_r;
            scissor.offset.x = l;
            scissor.extent.width = r > l ? (u32)(r - l) : 0;
        }
        if (ao.shift) {
            vx += ao.shift_by * vw / 2;
            scissor = (VkRect2D){{0, 0}, {area_w, area_h}};
        }
    }


    PHASE(4);
    /* the indices: copied after one another into the frame's upload memory (8-bit ones widened to 16) */
    VkBuffer ibuf = VK_NULL_HANDLE;
    VkDeviceSize ioff = 0;
    u32 isz = 0;
    if (indexed) {
        u32 fmt = regs[M_INDEX_BUFFER + 4], first = regs[M_INDEX_BUFFER + 5], n = regs[M_DRAW_INDEX_COUNT];
        isz = fmt == 0 ? 1 : fmt == 1 ? 2 : 4;
        u64 va = ((u64)regs[M_INDEX_BUFFER] << 32 | regs[M_INDEX_BUFFER + 1]) + (u64)first * isz;
        if (!n || n > (16u << 20)) { vk_stat_skip_other++; leave(); return; }
        u32 bytes = n * (isz == 1 ? 2 : isz);
        /* the same indices from the same place in one submission (nothing but the GPU's own commands writes
         * memory meanwhile, and writes_over counts those): the copy made for an earlier draw */
        static struct { u64 va, g, serial, batch, wseq, gen; u32 bytes, isz; VkBuffer buf; VkDeviceSize off; } ix[4096];
        u64 raw = (u64)n * isz;
        cmd();
        u32 slot_i = (u32)(((va >> 1) * 0x9E3779B97F4A7C15ull ^ bytes) >> 52) & 4095;
        if (ix[slot_i].buf && ix[slot_i].va == va && ix[slot_i].bytes == bytes && ix[slot_i].isz == isz &&
            ix[slot_i].serial == frames[frame_at].serial && ix[slot_i].batch == gpu_stat_batches &&
            (unwritten_since(ix[slot_i].wseq, ix[slot_i].g, raw) || ix[slot_i].gen == writes_over(ix[slot_i].g, raw))) {
            ix[slot_i].wseq = write_seq;
            ibuf = ix[slot_i].buf;
            ioff = ix[slot_i].off;
            vk_stat_index_reused++;
            goto indices_done;
        }
        u64 ig = gpu_va_contig(va, raw);
        int whole = ig != 0;
        u8 *dst = arena(bytes, 4, &ibuf, &ioff);
        if (!dst) { vk_stat_skip_other++; leave(); return; }
        if (whole) {
            ix[slot_i].va = va; ix[slot_i].g = ig; ix[slot_i].bytes = bytes; ix[slot_i].isz = isz; ix[slot_i].serial = frames[frame_at].serial;
            ix[slot_i].batch = gpu_stat_batches; ix[slot_i].wseq = write_seq; ix[slot_i].gen = writes_over(ig, raw); ix[slot_i].buf = ibuf; ix[slot_i].off = ioff;
        }
        if (isz == 1) {
            static u8 tmp8[1 << 16];
            for (u32 done = 0; done < n;) {
                u32 k = n - done > sizeof tmp8 ? (u32)sizeof tmp8 : n - done;
                read_gpu(va + done, k, tmp8);
                for (u32 i = 0; i < k; i++) ((u16 *)dst)[done + i] = tmp8[i];
                done += k;
            }
        } else read_gpu(va, n * isz, dst);
        vk_stat_upload_bytes += bytes;
    indices_done:;
    }
    /* The parameters (1.3 KB) into the frame's upload memory - unless they are the last draw's in this frame:
     * then its copy, and its offset (its descriptor sets and their binding may then stay as they are) */
    VkBuffer pbuf;
    VkDeviceSize poff;
    cmd();
    if (last_params_serial == frames[frame_at].serial && memo_on() && !memcmp(&last_params, &params, sizeof params)) {
        pbuf = last_pbuf;
        poff = last_poff;
        vk_stat_params_kept++;
    } else {
        u8 *pdst = arena(sizeof params, ubo_align, &pbuf, &poff);
        if (!pdst) { vk_stat_skip_other++; leave(); return; }
        memcpy(pdst, &params, sizeof params);
        last_params = params;
        last_params_serial = frames[frame_at].serial;
        last_pbuf = pbuf;
        last_poff = poff;
    }
    PHASE(5);
    /* (the draw's Vulkan side: draw_record, on the recording thread or here) */
    r->vs = vs; r->ps = ps; r->pipe = pipe; r->pbuf = pbuf; r->poff = (u32)poff;
    memset(r->colors, 0, sizeof r->colors);
    memset(r->images, 0, sizeof r->images);
    r->depth = zs ? surface_attachment(zs) : VK_NULL_HANDLE;
    r->ncolor = ncolor;
    for (u32 i = 0; i < ncolor; i++) {
        r->colors[i] = rts[i] ? surface_attachment(rts[i]) : VK_NULL_HANDLE;
        r->images[i] = rts[i] ? rts[i]->image : VK_NULL_HANDLE;
    }
    r->images[8] = zs ? zs->image : VK_NULL_HANDLE;
#ifdef __linux__
    if (vertex_input) {
        r->vi_mask = vs->info.inputs;
        r->base_instance = base_instance;
        for (u32 m = r->vi_mask; m; m &= m - 1) { u32 n = (u32)__builtin_ctz(m); memcpy(r->vi_attr[n], vi_attr[n], sizeof r->vi_attr[n]); }
    }
#endif
    r->zfmt = zfmt;
    r->has_stencil = zs && has_stencil(zfmt);
    r->area_w = area_w; r->area_h = area_h;
    r->vp = (VkViewport){vx, vy + vh, vw, -vh, zmin, zmax};
    r->scissor = scissor;
    for (u32 i = 0; i < 4; i++) r->blend[i] = regs[M_BLEND_CONST(i)];
    u32 fref = regs[M_STENCIL_REF] & 0xFF, fwrite = regs[M_STENCIL_MASK] & 0xFF, fread = regs[M_STENCIL_FUNC_MASK] & 0xFF;
    u32 bref = regs[M_BACK_STENCIL_REF] & 0xFF, bwrite = regs[M_BACK_STENCIL_MASK] & 0xFF, bread = regs[M_BACK_STENCIL_FUNC_MASK] & 0xFF;
    int split = key.stencil_test && (regs[M_TWO_SIDED_STENCIL] & 1) && (bref != fref || bwrite != fwrite || bread != fread);
    if (!split) { bref = fref; bwrite = fwrite; bread = fread; }
    int swap_faces = key.stencil_test && stencil_faces_swapped(regs);
    u32 stencil[6] = {swap_faces ? bref : fref, swap_faces ? fref : bref, swap_faces ? bwrite : fwrite, swap_faces ? fwrite : bwrite,
                      swap_faces ? bread : fread, swap_faces ? fread : bread};
    memcpy(r->stencil, stencil, sizeof stencil);
    r->writes_depth = key.depth_write || key.stencil_test;
    r->indexed = indexed;
    r->ibuf = ibuf; r->ioff = ioff; r->itype = isz == 4 ? VK_INDEX_TYPE_UINT32 : VK_INDEX_TYPE_UINT16;
    r->count = indexed ? regs[M_DRAW_INDEX_COUNT] : regs[M_VERTEX_ARRAY_COUNT];
    r->voff = vs->glslang ? 0 : (int32_t)regs[M_GLOBAL_BASE_VERTEX];
    r->first = vs->glslang ? 0 : regs[M_VERTEX_ARRAY_START];
    DrawRec again2;   /* (gpu_aspect.c: a menu tile's outer part, drawn again out to the picture's edge) */
    VkBuffer pbuf2 = VK_NULL_HANDLE;
    VkDeviceSize poff2 = 0;
    if (extra.extra) {
        DrawParams p2 = params;
        p2.fix[0] *= extra.extra_k;
        u8 *d2 = arena(sizeof p2, ubo_align, &pbuf2, &poff2);
        if (d2) {
            memcpy(d2, &p2, sizeof p2);
            again2 = *r;
            again2.pbuf = pbuf2;
            again2.poff = (u32)poff2;
            again2.vp.x += extra.extra_t * vw / 2;
            i32 l = extra.extra_l < 0 ? 0 : extra.extra_l, rr = extra.extra_r > (i32)area_w ? (i32)area_w : extra.extra_r;
            again2.scissor.offset.x = l;
            again2.scissor.extent.width = rr > l ? (u32)(rr - l) : 0;
        } else extra.extra = 0;
    }
    if (r == &here) {
        u64 r0 = vk_stat_recorded;
        draw_record(r);
        if (vk_stat_recorded == r0) { vk_stat_skip_other++; leave(); return; }
        if (gpu_time_ms > 0) {
            int n = snprintf(gpu_desc, GPU_DESC, "rendering %ux%u, %u colour (%d %ux%u) depth %d; blend %u/%u/%u depth test %u write %u;",
                             area_w, area_h, ncolor, ncolor && rts[0] ? (int)rts[0]->storage : -1,
                             ncolor && rts[0] ? rts[0]->hw : 0, ncolor && rts[0] ? rts[0]->hh : 0, zs ? (int)zs->storage : -1,
                             key.blend[0][0], key.blend[0][2], key.blend[0][3], key.depth_test, key.depth_write);
            for (int st = 0; st < 2; st++)
                for (int k = 0; k < 4 && n > 0 && n < GPU_DESC; k++) {
                    const Texture *t = draw_tex[st][k];
                    if (t) n += snprintf(gpu_desc + n, GPU_DESC - n, " %s%d fmt %d %llu B %ux%u%s%s smp %x;", st ? "ps" : "vs", k, (int)t->format,
                                         (unsigned long long)t->size, t->levels, t->layers, t->is3d ? " 3d" : "", t->cube ? " cube" : "", draw_tsc[st][k]);
                }
            gpu_more[0] = (u64)(uintptr_t)vs->name;
            gpu_more[1] = (u64)r->count << 32 | (u64)(u32)topo << 24 | (u64)((u32)vw & 0xFFF) << 12 | ((u32)(vh < 0 ? -vh : vh) & 0xFFF);
            gpu_time_point(cmd(), samples_own_depth ? "draw sampling its depth target, pixel program" : samples_surface & 2 ? "draw sampling a depth target, pixel program"
                           : samples_surface ? "draw sampling a render target, pixel program" : ps ? "draw, pixel program" : "draw, vertex program",
                           ps ? ps->hash : vs->hash);
        }
    } else rec_push();
    if (extra.extra) {
        if (rec_on()) { DrawRec *r2 = rec_take(); *r2 = again2; rec_push(); }
        else draw_record(&again2);
    } else if (instances_on()) {
        again.regs = regs; again.indexed = indexed; again.topo = begin & 0xFFFF;
        again.gen = gpu_regs_gen; again.batch = gpu_stat_batches; again.serial = last_params_serial; again.wseq = write_seq; again.tex = tex_gen;
        again.ok = 1;
    }
    vk_stat_drawn++;
    leave();
}

/* The rest of the runtime's notices: writes of the GPU's own commands (note_wrote, above). */
static void vk_wrote(u64 va, u64 bytes) {
    enter();
    note_wrote(va, bytes);
    leave();
}
/* Coalesce consecutive command-stream writes per thread and flush them under enter() before draws or dispatches. */
static void vk_stream_wrote(u64 va, u64 bytes) {
    if (!bytes) { enter(); note_wrote(va, 0); leave(); return; }
    /* (joined only when the guest side continues too: a range noted at once must map contiguously, as
     * note_wrote only checks its two ends) */
    u64 g = gpu_va_contig(va, bytes), gend = g ? g + bytes : 0;
    if (pending_wrote_hi && pending_wrote_hi == va && g && g == pending_wrote_ghi) { pending_wrote_hi += bytes; pending_wrote_ghi = gend; return; }
    if (pending_wrote_hi) { enter(); leave(); }
    pending_wrote_lo = va;
    pending_wrote_hi = va + bytes;
    pending_wrote_ghi = gend;
}
static void vk_stream_end(void) {
    if (pending_wrote_hi) { enter(); leave(); }
}
/* Memory taken away: textures made from it are made again at their next use (if any). */
static void vk_guest_unmapped(u64 addr, u64 size) {
    enter();
    tex_gen++;
    residents_unmapped(addr, addr + size, 1);
    ks_unmapped(addr, addr + size, 0);
    lcb_unmapped(addr, addr + size, 0);
    for (u32 i = 0; i < KEPT_SETS * KEPT_WAYS; i++)
        if (kept[i].buf && kept[i].guest < addr + size && addr < kept[i].guest + kept[i].size) kept_drop(&kept[i]);
    for (u32 i = 0; i < ntextures; i++)
        if (textures[i].image && textures[i].guest < addr + size && addr < textures[i].guest + textures[i].size) textures[i].stale = 1, textures[i].sample_hash = ~0ull;
    note_wrote(0, 0);
    leave();
}
static void vk_gpu_unmapped(u64 va, u64 size) {
    enter();
    tex_gen++;
    note_wrote(0, 0);   /* (what was uploaded by GPU address may have moved: nothing taken again unlooked) */
    residents_unmapped(va, va + size, 0);
    ks_unmapped(va, va + size, 1);
    lcb_unmapped(va, va + size, 1);
    for (u32 i = 0; i < KEPT_SETS * KEPT_WAYS; i++)
        if (kept[i].buf && kept[i].va < va + size && va < kept[i].va + kept[i].size) kept_drop(&kept[i]);
    note_wrote(0, 0);
    leave();
}

/* ---- compute launches (the plan's step 6), as gpu_d3d11.c's d3d11_dispatch -------------------------- */
/* Learning's read-back (a program's first 8 launches, below): what it wrote is copied on the GPU into memory the
 * CPU reads through its caches, and compared there. The frame's upload memory, where the launch's buffers are, is
 * the card's own memory where the CPU can map it (resizable BAR): fast to write, but read by the CPU across the bus
 * uncached - the skinning programs' buffers, read back so for each of their first launches, held the fight's first
 * frame 3.4 s (RTX 5000 laptop: learning's read-back 3.05 s of 4.7 s in launches) and a player's RTX 4070 Ti 5.4 s.
 * One buffer, grown as needed; each use is waited for before the next. NULL if there is no such memory: the upload
 * memory is read as before. */
static VkBuffer rb_buf;
static VkDeviceMemory rb_mem;
static u8 *rb_map;
static VkDeviceSize rb_size;
static int rb_failed;
static u8 *readback_space(VkDeviceSize need) {
    if (need <= rb_size) return rb_map;
    if (rb_failed) return NULL;
    if (rb_buf) { vkDestroyBuffer(device, rb_buf, NULL); vkFreeMemory(device, rb_mem, NULL); rb_buf = VK_NULL_HANDLE; rb_mem = VK_NULL_HANDLE; rb_map = NULL; rb_size = 0; }
    VkDeviceSize size = 1u << 20;
    while (size < need) size *= 2;
    VkBufferCreateInfo bci = {VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, NULL, 0, size, VK_BUFFER_USAGE_TRANSFER_DST_BIT, VK_SHARING_MODE_EXCLUSIVE, 0, NULL};
    if (vkCreateBuffer(device, &bci, NULL, &rb_buf) != VK_SUCCESS) { rb_buf = VK_NULL_HANDLE; rb_failed = 1; return NULL; }
    VkMemoryRequirements mr;
    vkGetBufferMemoryRequirements(device, rb_buf, &mr);
    int type = memory_type(mr.memoryTypeBits, VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT | VK_MEMORY_PROPERTY_HOST_CACHED_BIT);
    VkMemoryAllocateInfo mai = {VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, NULL, mr.size, (uint32_t)type};
    if (type < 0 || vkAllocateMemory(device, &mai, NULL, &rb_mem) != VK_SUCCESS || vkBindBufferMemory(device, rb_buf, rb_mem, 0) != VK_SUCCESS ||
        vkMapMemory(device, rb_mem, 0, VK_WHOLE_SIZE, 0, (void **)&rb_map) != VK_SUCCESS) {
        if (rb_mem) vkFreeMemory(device, rb_mem, NULL);
        vkDestroyBuffer(device, rb_buf, NULL);
        rb_buf = VK_NULL_HANDLE; rb_mem = VK_NULL_HANDLE; rb_map = NULL; rb_failed = 1;
        fprintf(stderr, "[vulkan] no memory the CPU reads through its caches: learning's read-back reads the upload memory\n");
        return NULL;
    }
    rb_size = size;
    return rb_map;
}

static void vk_dispatch_(const u32 *regs, const u32 *q);
static void vk_dispatch(const u32 *regs, const u32 *q) {
    u64 t0 = rt_clock_ns();
    vk_dispatch_(regs, q);
    InterlockedAdd64((volatile LONG64 *)&vk_ns_dispatch, (LONG64)(rt_clock_ns() - t0));
}
static void vk_dispatch_(const u32 *regs, const u32 *q) {
    enter();
    vk_stat_dispatches++;
    u64 region = (u64)regs[M_PROGRAM_REGION] << 32 | regs[M_PROGRAM_REGION + 1];
    u64 g = gpu_va_to_guest(region + q[8]);
    u32 local[3] = {q[18] >> 16, q[19] & 0xFFFF, q[19] >> 16};
    u32 grid[3] = {q[12] & 0x7FFFFFFF, q[13] & 0xFFFF, q[13] >> 16};
    u32 shared = q[17] & 0x3FFFF;
    CbBinding cb[18];
    memset(cb, 0, sizeof cb);
    for (u32 i = 0; i < 8; i++)
        if (q[20] >> i & 1) { cb[i].address = (u64)(q[30 + 2 * i] & 0xFF) << 32 | q[29 + 2 * i]; cb[i].size = q[30 + 2 * i] >> 15; }
    if (!g || !grid[0] || !grid[1] || !grid[2] || !local[0]) { leave(); return; }
    u64 tp = rt_clock_ns(), tn;
#define LAUNCH_PART(i) (tn = rt_clock_ns(), vk_ns_launch[i] += tn - tp, tp = tn)
    VShader *cs = find_shader_ex(g, SHADER_COMPUTE, 0, cb, 0, local, shared);
    LAUNCH_PART(0);
    if (!cs || cs->state != 1 || !cs->compute) { vk_stat_skip_compute++; leave(); return; }

    VkBufferView cbv[18] = {0};
    int blend = motion_active();   /* (display.ini's motion: a skinning launch's bones, blended) */
    if (blend) motion_dispatch(cs->hash);
    for (u32 mask = cs->info.cbuf_mask & 0x3FFFFu; mask; mask &= mask - 1) {
        u32 b = (u32)__builtin_ctz(mask);
        u32 size = cb[b].size > 0x10000 ? 0x10000 : cb[b].size;
        if (size > cs->info.cbuf_extent[b]) size = cs->info.cbuf_extent[b];
        const void *m = blend ? motion_block(1, b, 0xFF, cb[b].address, size, read_gpu) : NULL;
        cbv[b] = blend && lanes ? rp_room(m, size) : VK_NULL_HANDLE;   /* (motion replay: moving between too) */
        if (!cbv[b]) cbv[b] = m ? upload_host(m, size) : VK_NULL_HANDLE;
        if (!cbv[b]) cbv[b] = launch_cb(cb[b].address, size);   /* (kept on the card between pictures) */
        if (!cbv[b]) cbv[b] = upload(cb[b].address, size);
    }
    LAUNCH_PART(1);
    DrawParams params;
    memset(&params, 0, sizeof params);
    VkDescriptorBufferInfo sb[16];
    for (u32 k = 0; k < 16; k++) sb[k] = (VkDescriptorBufferInfo){dummy_buffer, 0, 256};
    /* As gpu_d3d11.c: a program that stores is learned over its first 8 launches - every buffer from guest
     * memory, the results read back, written to guest memory, and the buffers that changed noted; from then
     * on what it writes is a resident region, what it only reads an input buffer (or the region's data) */
    static int no_resident = -1;
    if (no_resident < 0) no_resident = getenv("SSBU_NO_RESIDENT") != NULL;
    int learned = (cs->learn_runs >= 8 || !cs->info.stores) && !no_resident;
    u8 *learn_at[16] = {0}, *before[16] = {0};
    u64 learn_va[16] = {0};
    u32 learn_size[16] = {0};
    VkBuffer learn_buf[16] = {0};
    VkDeviceSize learn_off[16] = {0};
    for (u32 k = 0; k < cs->info.sb_count && k < 16; k++) {
        u32 desc[4] = {0};
        if (cb[0].address) read_gpu(cb[0].address + cs->info.sb_offset[k], 16, desc);
        u64 va = (u64)desc[1] << 32 | desc[0];
        u32 size = desc[2] > (64u << 20) ? 64u << 20 : desc[2];
        params.sb[0][k][0] = desc[0];
        params.sb[0][k][1] = desc[1];
        params.sb[0][k][2] = size;
        if (!va || !size) continue;
        int writes = learned && (cs->written_mask >> k & 1);
        Resident *r = !learned ? NULL : writes ? resident_acquire(va, size) : resident_covering(va, size);
        if (r && writes) r->written = gfx_stat_presented;
        if (r) resident_check(r);
        if (!r && learned && !writes && (r = input_buffer(va, size)) != NULL) {   /* only read: cached */
            /* (motion: an input the CPU writes every logic frame - the fighters' bones, 2026-11-29: the draws read the
             * skinning done for their own picture, yet fighters moved at 60 with every constant buffer blended - is
             * blended as the constant buffers are; one it has not written lately - the meshes - stays the cached one) */
            if (blend && size <= 0x10000 && gfx_stat_presented - r->written <= 8) {
                const void *m = motion_block(1, 32 + k, 0xFF, va, (u32)size, read_gpu);
                /* (motion replay: an input that moves between gets room of its own too, its bytes as the game wrote them
                 * where this picture draws it as it is) */
                int mm = lanes ? rp_recording() : 0;
                int moving = mm && size <= sizeof rp_tmp && motion_replay_out(1, mm, rp_tmp, (u32)size);
                const void *own = m ? m : moving ? motion_replay_raw((u32)size) : NULL;
                VkBuffer mb;
                VkDeviceSize moff;
                u32 mbytes = (size + 15) & ~15u;
                u8 *mp = own ? arena(mbytes, ssbo_align, &mb, &moff) : NULL;
                if (mp) {
                    memcpy(mp, own, size);
                    if (mbytes > size) memset(mp + size, 0, mbytes - size);
                    sb[k] = (VkDescriptorBufferInfo){mb, moff, mbytes};
                    if (moving) {
                        rp_patch(1, rp_tmp, (u32)size, mb, moff);
                        for (int kk = 2; kk < mm; kk++) { motion_replay_out(kk, mm, rp_tmp, (u32)size); rp_patch((u32)kk, rp_tmp, (u32)size, mb, moff); }
                    }
                    continue;
                }
            }
            sb[k] = (VkDescriptorBufferInfo){r->buf, 0, (size + 3) & ~3ull};
            continue;
        }
        if (r) {   /* (the view may start a little before va) */
            VkDeviceSize off = va - r->va, at = off / ssbo_align * ssbo_align;
            u32 skip = (u32)(off - at);
            params.sb[0][k][0] = (u32)(va - skip);
            params.sb[0][k][1] = (u32)((va - skip) >> 32);
            params.sb[0][k][2] = size + skip;
            VkDeviceSize range = (skip + size + 3) & ~3ull;
            if (at + range > r->bytes) range = r->bytes - at;
            sb[k] = (VkDescriptorBufferInfo){r->buf, at, range};
            continue;
        }
        /* outside the watched area: guest memory for this launch alone (its results are lost) */
        VkBuffer buf;
        VkDeviceSize boff;
        u32 bytes = (size + 15) & ~15u;
        u8 *p = arena(bytes, ssbo_align, &buf, &boff);
        if (!p) continue;
        /* (learning: guest memory into a copy of the CPU's first, the upload memory from it - never read back from there) */
        if (!learned && cs->info.stores && (before[k] = malloc(size)) != NULL) {
            read_gpu(va, size, before[k]);
            memcpy(p, before[k], size);
            learn_at[k] = p; learn_va[k] = va; learn_size[k] = size; learn_buf[k] = buf; learn_off[k] = boff;
        } else read_gpu(va, size, p);
        if (bytes > size) memset(p + size, 0, bytes - size);
        sb[k] = (VkDescriptorBufferInfo){buf, boff, bytes};
    }
    LAUNCH_PART(2);
    VkBuffer pbuf;
    VkDeviceSize poff;
    u8 *pdst = arena(sizeof params, ubo_align, &pbuf, &poff);
    VkDescriptorSet set = pdst ? new_set(cs_set_layout) : VK_NULL_HANDLE;
    if (!set) { vk_stat_skip_compute++; leave(); return; }
    memcpy(pdst, &params, sizeof params);
    VkWriteDescriptorSet w[1 + 18 + 16 + 64];
    VkDescriptorImageInfo ii[64];
    VkDescriptorBufferInfo pinfo = {pbuf, poff, sizeof(DrawParams)};
    u32 n = 0, ni = 0;
    w[n++] = (VkWriteDescriptorSet){VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET, NULL, set, SPIRV_BINDING_CBV(0), 0, 1, VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, NULL, &pinfo, NULL};
    for (u32 b = 0; b < 18; b++)
        if (cs->info.cbuf_mask >> b & 1)
            w[n++] = (VkWriteDescriptorSet){VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET, NULL, set, SPIRV_BINDING_SRV(b), 0, 1,
                                            VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER, NULL, NULL, cbv[b] ? &cbv[b] : &dummy_texels};
    for (u32 k = 0; k < cs->info.sb_count && k < 16; k++)
        w[n++] = (VkWriteDescriptorSet){VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET, NULL, set, SPIRV_BINDING_UAV(k), 0, 1,
                                        VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, NULL, &sb[k], NULL};
    for (u32 k = 0; k < cs->info.ntex && k < 32; k++) {   /* (gpu_d3d11.c binds no textures for compute: none here either) */
        VkImageView v = dummy_views[cs->info.tex[k].type & 7] ? dummy_views[cs->info.tex[k].type & 7] : dummy_views[TEX_2D];
        ii[ni] = (VkDescriptorImageInfo){VK_NULL_HANDLE, v, VK_IMAGE_LAYOUT_GENERAL};
        w[n++] = (VkWriteDescriptorSet){VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET, NULL, set, SPIRV_BINDING_SRV(64 + k), 0, 1,
                                        VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, &ii[ni++], NULL, NULL};
        ii[ni] = (VkDescriptorImageInfo){cs->info.tex[k].shadow ? default_compare : default_sampler, VK_NULL_HANDLE, VK_IMAGE_LAYOUT_UNDEFINED};
        w[n++] = (VkWriteDescriptorSet){VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET, NULL, set, SPIRV_BINDING_SAMPLER(k), 0, 1,
                                        VK_DESCRIPTOR_TYPE_SAMPLER, &ii[ni++], NULL, NULL};
    }
    vkUpdateDescriptorSets(device, n, w, 0, NULL);
    LAUNCH_PART(3);
    VkCommandBuffer c = outside();
    vkCmdBindPipeline(c, VK_PIPELINE_BIND_POINT_COMPUTE, cs->compute);
    vkCmdBindDescriptorSets(c, VK_PIPELINE_BIND_POINT_COMPUTE, cs_layout, 0, 1, &set, 0, NULL);
    vkCmdDispatch(c, grid[0], grid[1], grid[2]);
    cs->launched = frames[frame_at].serial;
    sync_all(c);
    gpu_time_point(c, "launch", cs->hash);
    vk_stat_dispatched++;
    LAUNCH_PART(4);
    if (!learned && cs->info.stores) {   /* learning: the results, read back */
        VkDeviceSize at[16] = {0}, need = 0;
        for (u32 k = 0; k < 16; k++)
            if (before[k]) { at[k] = need; need += (learn_size[k] + 15) & ~15ull; }
        u8 *rb = need ? readback_space(need) : NULL;
        if (rb) {   /* (copied where the CPU reads them fast: readback_space) */
            for (u32 k = 0; k < 16; k++) {
                if (!before[k]) continue;
                VkBufferCopy bc = {learn_off[k], at[k], (learn_size[k] + 15) & ~15ull};
                vkCmdCopyBuffer(c, learn_buf[k], rb_buf, 1, &bc);
                learn_at[k] = rb + at[k];
            }
            VkMemoryBarrier hb = {VK_STRUCTURE_TYPE_MEMORY_BARRIER, NULL, VK_ACCESS_TRANSFER_WRITE_BIT, VK_ACCESS_HOST_READ_BIT};
            vkCmdPipelineBarrier(c, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_HOST_BIT, 0, 1, &hb, 0, NULL, 0, NULL);
        }
        flush_wait();
        for (u32 k = 0; k < 16; k++) {
            if (!before[k]) continue;
            const u32 *now = (const u32 *)learn_at[k], *was = (const u32 *)before[k];
            int changed = 0;
            for (u32 i = 0; i < learn_size[k] / 4; i++) {
                if (now[i] == was[i]) continue;
                changed = 1;
                write_gpu(learn_va[k] + 4ull * i, (const u8 *)&now[i], 4);
            }
            if (changed) cs->written_mask |= 1u << k;
            free(before[k]);
        }
        if (++cs->learn_runs == 8) vk_stat_learned++;
        LAUNCH_PART(5);
    }
#undef LAUNCH_PART
    leave();
}

/* ---- masked clears: a full-target triangle of the clear colour through the channel mask (gpu_d3d11.c's
 * clear_channels), its two small programs compiled at the first one (glslang; or fxc, then vkd3d-shader) ---- */
static VkShaderModule clear_vs, clear_ps;
static int clear_ready;   /* 0 not tried, 1 ready, -1 failed */
static struct { VkFormat format; u32 mask; VkPipeline pipe; } clear_pipes[64];
static u32 nclear_pipes;
static u64 vk_stat_masked_clears;

static VkShaderModule small_module(const char *hlsl, const char *target, int stage) {
    ID3DBlob *code = NULL, *errors = NULL;
    VkShaderModule m = VK_NULL_HANDLE;
    if (use_glslang()) {   /* (glslang: from the HLSL itself) */
        SpirvCode spv;
        char err[600];
        if (spirv_from_hlsl(hlsl, stage, &spv, err, sizeof err)) {
            VkShaderModuleCreateInfo ci = {VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO, NULL, 0, spv.size, spv.code};
            if (vkCreateShaderModule(device, &ci, NULL, &m) != VK_SUCCESS) m = VK_NULL_HANDLE;
            spirv_free(&spv);
        } else fprintf(stderr, "[vulkan] a %s program of the back end's own: glslang failed: %.500s\n", target, err);
        return m;
    }
    if (SUCCEEDED(D3DCompile(hlsl, strlen(hlsl), "clear", NULL, NULL, "main", target, 0, 0, &code, &errors)) && code) {
        SpirvCode spv;
        char err[300];
        if (spirv_from_dxbc(ID3D10Blob_GetBufferPointer(code), ID3D10Blob_GetBufferSize(code), stage, &spv, err, sizeof err)) {
            VkShaderModuleCreateInfo ci = {VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO, NULL, 0, spv.size, spv.code};
            if (vkCreateShaderModule(device, &ci, NULL, &m) != VK_SUCCESS) m = VK_NULL_HANDLE;
            spirv_free(&spv);
        }
    }
    if (code) ID3D10Blob_Release(code);
    if (errors) ID3D10Blob_Release(errors);
    return m;
}

static VkPipeline clear_pipeline(VkFormat format, u32 mask) {
    for (u32 i = 0; i < nclear_pipes; i++)
        if (clear_pipes[i].format == format && clear_pipes[i].mask == mask) return clear_pipes[i].pipe;
    if (!clear_ready) {
        clear_vs = small_module("float4 main(uint id : SV_VertexID) : SV_Position {\n"
                                "  return float4(id == 1 ? 3.0f : -1.0f, id == 2 ? 3.0f : -1.0f, 0.0f, 1.0f); }\n", "vs_5_0", SHADER_VERTEX);
        clear_ps = small_module("cbuffer Clear : register(b0) { float4 color; };\n"
                                "float4 main(float4 p : SV_Position) : SV_Target { return color; }\n", "ps_5_0", SHADER_PIXEL);
        clear_ready = clear_vs && clear_ps ? 1 : -1;
        if (clear_ready < 0) fprintf(stderr, "[vulkan] masked clears: their programs could not be made\n");
    }
    if (clear_ready < 0 || nclear_pipes == 64) return VK_NULL_HANDLE;
    VkPipelineShaderStageCreateInfo st[2] = {
        {VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, NULL, 0, VK_SHADER_STAGE_VERTEX_BIT, clear_vs, "main", NULL},
        {VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, NULL, 0, VK_SHADER_STAGE_FRAGMENT_BIT, clear_ps, "main", NULL}};
    VkPipelineVertexInputStateCreateInfo vi = {VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO};
    VkPipelineInputAssemblyStateCreateInfo ia = {VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO, NULL, 0, VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST, VK_FALSE};
    VkPipelineViewportStateCreateInfo vp = {VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO, NULL, 0, 1, NULL, 1, NULL};
    VkPipelineRasterizationStateCreateInfo rs = {VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO};
    rs.lineWidth = 1.0f;
    VkPipelineMultisampleStateCreateInfo ms = {VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO, NULL, 0, VK_SAMPLE_COUNT_1_BIT};
    VkPipelineDepthStencilStateCreateInfo ds = {VK_STRUCTURE_TYPE_PIPELINE_DEPTH_STENCIL_STATE_CREATE_INFO};
    VkPipelineColorBlendAttachmentState at = {VK_FALSE, 0, 0, 0, 0, 0, 0, mask};
    VkPipelineColorBlendStateCreateInfo cb = {VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO, NULL, 0, VK_FALSE, VK_LOGIC_OP_COPY, 1, &at};
    VkDynamicState dyn[] = {VK_DYNAMIC_STATE_VIEWPORT, VK_DYNAMIC_STATE_SCISSOR};
    VkPipelineDynamicStateCreateInfo dy = {VK_STRUCTURE_TYPE_PIPELINE_DYNAMIC_STATE_CREATE_INFO, NULL, 0, 2, dyn};
    VkPipelineRenderingCreateInfoKHR ri = {VK_STRUCTURE_TYPE_PIPELINE_RENDERING_CREATE_INFO_KHR, NULL, 0, 1, &format, VK_FORMAT_UNDEFINED, VK_FORMAT_UNDEFINED};
    VkGraphicsPipelineCreateInfo pci = {VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO, &ri, 0, 2, st, &vi, &ia, NULL, &vp, &rs, &ms,
                                        &ds, &cb, &dy, gfx_layout, VK_NULL_HANDLE, 0, VK_NULL_HANDLE, -1};
    VkPipeline p;
    VkResult made = vkCreateGraphicsPipelines(device, pc_make_begin(MAKE_DRAWING), 1, &pci, NULL, &p);
    pc_make_end(made == VK_SUCCESS);
    if (made != VK_SUCCESS) return VK_NULL_HANDLE;
    clear_pipes[nclear_pipes].format = format;
    clear_pipes[nclear_pipes].mask = mask;
    clear_pipes[nclear_pipes++].pipe = p;
    return p;
}

/* Only some of a colour target's channels cleared (mask: R 1, G 2, B 4, A 8, as Vulkan's write mask). */
static int clear_channels(Surface *s, const float color[4], u32 mask) {
    if (s->klass != CLASS_FLOAT || !(features_of(s->view) & VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BIT)) return 0;
    VkPipeline pipe = clear_pipeline(s->view, mask);
    VkBuffer buf;
    VkDeviceSize off;
    float *c4 = pipe ? (float *)arena(256, ubo_align, &buf, &off) : NULL;
    VkDescriptorSet set = c4 ? new_set(gfx_set_layout) : VK_NULL_HANDLE;
    if (!set) return 0;
    memcpy(c4, color, 16);   /* (an sRGB target's view encodes it, as Direct3D's clear does) */
    VkDescriptorBufferInfo bi = {buf, 0, 256};
    VkWriteDescriptorSet w = {VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET, NULL, set, SPIRV_BINDING_CBV(0), 0, 1, VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC, NULL, &bi, NULL};
    uint32_t dyn_off = (uint32_t)off;
    bound.serial = 0;
    vkUpdateDescriptorSets(device, 1, &w, 0, NULL);
    VkImageView view = surface_attachment(s);
    VkCommandBuffer c = outside();
    VkRenderingAttachmentInfoKHR ca = {VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO_KHR, NULL, view, VK_IMAGE_LAYOUT_GENERAL, VK_RESOLVE_MODE_NONE,
                                       VK_NULL_HANDLE, VK_IMAGE_LAYOUT_UNDEFINED, VK_ATTACHMENT_LOAD_OP_LOAD, VK_ATTACHMENT_STORE_OP_STORE};
    VkRenderingInfoKHR ri = {VK_STRUCTURE_TYPE_RENDERING_INFO_KHR, NULL, 0, {{0, 0}, {s->hw, s->hh}}, 1, 0, 1, &ca, NULL, NULL};
    vkCmdBeginRenderingKHR(c, &ri);
    vkCmdBindPipeline(c, VK_PIPELINE_BIND_POINT_GRAPHICS, pipe);
    vkCmdBindDescriptorSets(c, VK_PIPELINE_BIND_POINT_GRAPHICS, gfx_layout, SPIRV_SET_PIXEL, 1, &set, 1, &dyn_off);
    VkViewport v = {0, 0, (float)s->hw, (float)s->hh, 0, 1};
    VkRect2D r = {{0, 0}, {s->hw, s->hh}};
    vkCmdSetViewport(c, 0, 1, &v);
    vkCmdSetScissor(c, 0, 1, &r);
    vkCmdDraw(c, 3, 1, 0, 0);
    vkCmdEndRenderingKHR(c);
    sync_all(c);
    vk_stat_masked_clears++;
    return 1;
}


/* ---- the window's picture (the plan's step 7): the game's picture fitted into it - shrunk through the
 * same filter as gpu_d3d11.c's psdown when it is bigger than its place (render scale), else bilinear -
 * then the overlay and the settings menu (gpu_overlay.c's quads, gpu_menu.c's drawing) over it, in an
 * image of the swap chain's format and size, copied into the swap chain image shown. ------------------ */
static Alloc win_alloc;
static VkImageView win_unorm, win_srgb;
static VkImage atlas_image;
static Alloc atlas_alloc;
static VkImageView atlas_view;
static int compose_state;   /* 0 not tried, 1 ready, -1 failed (then the plain blit, as before) */
static VkShaderModule full_vs, down_ps, ovl_vs, ovl_ps, img_ps;
static VkPipeline down_pipe, ovl_pipe, img_pipe;
static int img_state;   /* ovl_image's picture: 0 not tried, 1 ready, -1 failed */
static VkImage img_image;
static Alloc img_alloc;
static VkImageView img_view;
static unsigned img_made;   /* the picture's version img_image holds */
static VkFormat win_srgb_format;

static const char FULL_VS[] =
    "struct V { float4 pos : SV_Position; float2 uv : TEXCOORD0; };\n"
    "V main(uint id : SV_VertexID) { V o; o.uv = float2((id << 1) & 2, id & 2);\n"
    "  o.pos = float4(o.uv * float2(2, -2) + float2(-1, 1), 0, 1); return o; }\n";
static const char DOWN_PS[] =   /* (gpu_d3d11.c's psdown; the texture at t64, the binding map's first) */
    "Texture2D t : register(t64); SamplerState s : register(s0);\n"
    "struct V { float4 pos : SV_Position; float2 uv : TEXCOORD0; };\n"
    "cbuffer D : register(b0) { float4 dsize; float4 dtaps; };\n"
    "float4 main(V i) : SV_Target { float2 c = i.uv * dsize.xy - dtaps.zw * 0.5f; float3 sum = 0;\n"
    "  [loop] for (int y = 0; y < (int)dtaps.y; y++) [loop] for (int x = 0; x < (int)dtaps.x; x++)\n"
    "    sum += t.SampleLevel(s, (c + dtaps.zw * (float2(x, y) + 0.5f) / dtaps.xy) * dsize.zw, 0).rgb;\n"
    "  return float4(sum / (dtaps.x * dtaps.y), 1); }\n";
static const char OVL_VS[] =   /* (gpu_overlay.c's, its vertices read from a raw buffer: 20 bytes each) */
    "cbuffer C : register(b0) { float4 inv_size; };\n"
    "ByteAddressBuffer vtx : register(t18);\n"
    "struct O { float4 p : SV_Position; float2 uv : TEXCOORD0; float4 c : COLOR0; };\n"
    "O main(uint id : SV_VertexID) { uint4 w = vtx.Load4(id * 20); uint col = vtx.Load(id * 20 + 16); O o;\n"
    "  o.p = float4(asfloat(w.xy) * inv_size.xy * float2(2, -2) + float2(-1, 1), 0, 1); o.uv = asfloat(w.zw);\n"
    "  o.c = float4(col & 255, (col >> 8) & 255, (col >> 16) & 255, col >> 24) / 255.0f; return o; }\n";
static const char OVL_VS_WORDS[] =   /* (the same for glslang: the raw buffer as Buffer<uint>, a uniform texel buffer as above) */
    "cbuffer C : register(b0) { float4 inv_size; };\n"
    "Buffer<uint> vtx : register(t18);\n"
    "struct O { float4 p : SV_Position; float2 uv : TEXCOORD0; float4 c : COLOR0; };\n"
    "O main(uint id : SV_VertexID) { uint i = id * 5u; uint4 w = uint4(vtx[i], vtx[i + 1u], vtx[i + 2u], vtx[i + 3u]); uint col = vtx[i + 4u]; O o;\n"
    "  o.p = float4(asfloat(w.xy) * inv_size.xy * float2(2, -2) + float2(-1, 1), 0, 1); o.uv = asfloat(w.zw);\n"
    "  o.c = float4(col & 255, (col >> 8) & 255, (col >> 16) & 255, col >> 24) / 255.0f; return o; }\n";
static const char OVL_PS[] =   /* (gpu_overlay.c's ps, its dots too) */
    "Texture2D t : register(t64); SamplerState s : register(s0);\n"
    "struct O { float4 p : SV_Position; float2 uv : TEXCOORD0; float4 c : COLOR0; };\n"
    "float dots2(float2 a) { a = floor(a); return frac(a.x * 0.5f + a.y * a.y * 0.75f); }\n"
    "float dots(float2 p, float level) { float2 a = floor(p * 0.5f);\n"   /* (dots of 2 x 2 pixels; ordered, 8 x 8) */
    "  float o = (dots2(a * 0.25f) * 0.25f + dots2(a * 0.5f)) * 0.25f + dots2(a);\n"
    "  return level < 0.5f ? 1.0f : step(o + 0.0078125f, level / 64.0f); }\n"
    "float4 main(O i) : SV_Target { float level = floor(i.uv.x * 0.5f);\n"
    "  return float4(i.c.rgb, i.c.a * t.Sample(s, float2(i.uv.x - 2.0f * level, i.uv.y)).r * dots(i.p.xy, level)); }\n";
static const char IMG_PS[] =   /* (gpu_overlay.c's ips: ovl_image's picture) */
    "Texture2D t : register(t64); SamplerState s : register(s0);\n"
    "struct O { float4 p : SV_Position; float2 uv : TEXCOORD0; float4 c : COLOR0; };\n"
    "float4 main(O i) : SV_Target { return t.Sample(s, i.uv) * i.c; }\n";

static VkPipeline small_pipeline(VkShaderModule vs, VkShaderModule ps, VkFormat format, int blend) {
    VkPipelineShaderStageCreateInfo st[2] = {
        {VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, NULL, 0, VK_SHADER_STAGE_VERTEX_BIT, vs, "main", NULL},
        {VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, NULL, 0, VK_SHADER_STAGE_FRAGMENT_BIT, ps, "main", NULL}};
    VkPipelineVertexInputStateCreateInfo vi = {VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO};
    VkPipelineInputAssemblyStateCreateInfo ia = {VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO, NULL, 0, VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST, VK_FALSE};
    VkPipelineViewportStateCreateInfo vp = {VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO, NULL, 0, 1, NULL, 1, NULL};
    VkPipelineRasterizationStateCreateInfo rs = {VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO};
    rs.lineWidth = 1.0f;
    VkPipelineMultisampleStateCreateInfo ms = {VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO, NULL, 0, VK_SAMPLE_COUNT_1_BIT};
    VkPipelineDepthStencilStateCreateInfo ds = {VK_STRUCTURE_TYPE_PIPELINE_DEPTH_STENCIL_STATE_CREATE_INFO};
    VkPipelineColorBlendAttachmentState at = {VK_FALSE, 0, 0, 0, 0, 0, 0, 15};
    if (blend)   /* (gpu_overlay.c's blend state) */
        at = (VkPipelineColorBlendAttachmentState){VK_TRUE, VK_BLEND_FACTOR_SRC_ALPHA, VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA, VK_BLEND_OP_ADD,
                                                   VK_BLEND_FACTOR_ONE, VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA, VK_BLEND_OP_ADD, 15};
    VkPipelineColorBlendStateCreateInfo cb = {VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO, NULL, 0, VK_FALSE, VK_LOGIC_OP_COPY, 1, &at};
    VkDynamicState dyn[] = {VK_DYNAMIC_STATE_VIEWPORT, VK_DYNAMIC_STATE_SCISSOR};
    VkPipelineDynamicStateCreateInfo dy = {VK_STRUCTURE_TYPE_PIPELINE_DYNAMIC_STATE_CREATE_INFO, NULL, 0, 2, dyn};
    VkPipelineRenderingCreateInfoKHR ri = {VK_STRUCTURE_TYPE_PIPELINE_RENDERING_CREATE_INFO_KHR, NULL, 0, 1, &format, VK_FORMAT_UNDEFINED, VK_FORMAT_UNDEFINED};
    VkGraphicsPipelineCreateInfo pci = {VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO, &ri, 0, 2, st, &vi, &ia, NULL, &vp, &rs, &ms,
                                        &ds, &cb, &dy, gfx_layout, VK_NULL_HANDLE, 0, VK_NULL_HANDLE, -1};
    VkPipeline p;
    VkResult made = vkCreateGraphicsPipelines(device, pc_make_begin(MAKE_DRAWING), 1, &pci, NULL, &p);
    pc_make_end(made == VK_SUCCESS);
    return made == VK_SUCCESS ? p : VK_NULL_HANDLE;
}

/* The programs, pipelines and glyph atlas, once (recorded into the frame's commands: the atlas upload). */
static int compose_ready(VkCommandBuffer c) {
    if (compose_state) return compose_state > 0;
    compose_state = -1;
    win_srgb_format = other_gamma(swap_format, 1);
    full_vs = small_module(FULL_VS, "vs_5_0", SHADER_VERTEX);
    down_ps = small_module(DOWN_PS, "ps_5_0", SHADER_PIXEL);
    ovl_vs = small_module(use_glslang() ? OVL_VS_WORDS : OVL_VS, "vs_5_0", SHADER_VERTEX);
    ovl_ps = small_module(OVL_PS, "ps_5_0", SHADER_PIXEL);
    if (!full_vs || !down_ps || !ovl_vs || !ovl_ps) { fprintf(stderr, "[vulkan] the window's programs could not be made: no overlay or menu\n"); return 0; }
    if (win_srgb_format != swap_format) down_pipe = small_pipeline(full_vs, down_ps, win_srgb_format, 0);
    ovl_pipe = small_pipeline(ovl_vs, ovl_ps, swap_format, 1);
    unsigned aw, ah;
    const unsigned char *cov = overlay_coverage(&aw, &ah);
    if (!ovl_pipe || !cov) { fprintf(stderr, "[vulkan] the overlay's pipeline or glyphs could not be made\n"); return 0; }
    VkImageCreateInfo ici = {VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO, NULL, 0, VK_IMAGE_TYPE_2D, VK_FORMAT_R8_UNORM, {aw, ah, 1}, 1, 1,
                             VK_SAMPLE_COUNT_1_BIT, VK_IMAGE_TILING_OPTIMAL, VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT,
                             VK_SHARING_MODE_EXCLUSIVE, 0, NULL, VK_IMAGE_LAYOUT_UNDEFINED};
    VkBuffer buf;
    VkDeviceSize off;
    u8 *p = arena((VkDeviceSize)aw * ah, 16, &buf, &off);
    if (!p || !(atlas_image = make_image(&ici, &atlas_alloc))) return 0;
    memcpy(p, cov, (size_t)aw * ah);
    image_layout(c, atlas_image, VK_IMAGE_ASPECT_COLOR_BIT, VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_GENERAL);
    VkBufferImageCopy r = {off, 0, 0, {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1}, {0, 0, 0}, {aw, ah, 1}};
    vkCmdCopyBufferToImage(c, buf, atlas_image, VK_IMAGE_LAYOUT_GENERAL, 1, &r);
    sync_all(c);
    if (!(atlas_view = make_view(atlas_image, VK_IMAGE_VIEW_TYPE_2D, VK_FORMAT_R8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, 1, 1, NULL))) return 0;
    compose_state = 1;
    return 1;
}

/* ovl_image's picture as an image (recorded into c: its upload), made again when its version changes; 0 when it cannot be. */
static int img_ready(VkCommandBuffer c, const unsigned char *rgba, unsigned w, unsigned h, unsigned version) {
    if (img_state < 0) return 0;
    if (!img_state) {
        img_state = -1;
        if (!(img_ps = small_module(IMG_PS, "ps_5_0", SHADER_PIXEL)) || !(img_pipe = small_pipeline(ovl_vs, img_ps, swap_format, 1))) {
            fprintf(stderr, "[vulkan] the news picture's pipeline could not be made: no picture\n");
            return 0;
        }
        img_state = 1;
    }
    if (img_image && img_made == version) return 1;
    if (img_image) {
        bury_view(img_view);
        bury_grave((Grave){img_image, VK_NULL_HANDLE, VK_NULL_HANDLE, img_alloc});
        img_image = VK_NULL_HANDLE; img_view = VK_NULL_HANDLE;
    }
    VkImageCreateInfo ici = {VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO, NULL, 0, VK_IMAGE_TYPE_2D, VK_FORMAT_R8G8B8A8_UNORM, {w, h, 1}, 1, 1,
                             VK_SAMPLE_COUNT_1_BIT, VK_IMAGE_TILING_OPTIMAL, VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT,
                             VK_SHARING_MODE_EXCLUSIVE, 0, NULL, VK_IMAGE_LAYOUT_UNDEFINED};
    VkBuffer buf;
    VkDeviceSize off;
    u8 *p = arena((VkDeviceSize)w * h * 4, 16, &buf, &off);
    if (!p || !(img_image = make_image(&ici, &img_alloc))) return 0;
    memcpy(p, rgba, (size_t)w * h * 4);
    image_layout(c, img_image, VK_IMAGE_ASPECT_COLOR_BIT, VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_GENERAL);
    VkBufferImageCopy r = {off, 0, 0, {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1}, {0, 0, 0}, {w, h, 1}};
    vkCmdCopyBufferToImage(c, buf, img_image, VK_IMAGE_LAYOUT_GENERAL, 1, &r);
    sync_all(c);
    if (!(img_view = make_view(img_image, VK_IMAGE_VIEW_TYPE_2D, VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, 1, 1, NULL))) {
        bury_grave((Grave){img_image, VK_NULL_HANDLE, VK_NULL_HANDLE, img_alloc});
        img_image = VK_NULL_HANDLE;
        return 0;
    }
    img_made = version;
    return 1;
}

/* The window's image at the swap chain's size (made again when that changes). */
static int win_picture(VkCommandBuffer c) {
    if (win_image && win_w == swap_w && win_h == swap_h) return 1;
    if (win_image) {
        bury_view(win_unorm);
        bury_view(win_srgb);
        bury_grave((Grave){win_image, VK_NULL_HANDLE, VK_NULL_HANDLE, win_alloc});
        win_image = VK_NULL_HANDLE; win_unorm = win_srgb = VK_NULL_HANDLE;
    }
    VkImageCreateInfo ici = {VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO, NULL, VK_IMAGE_CREATE_MUTABLE_FORMAT_BIT, VK_IMAGE_TYPE_2D, swap_format,
                             {swap_w, swap_h, 1}, 1, 1, VK_SAMPLE_COUNT_1_BIT, VK_IMAGE_TILING_OPTIMAL,
                             VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT,
                             VK_SHARING_MODE_EXCLUSIVE, 0, NULL, VK_IMAGE_LAYOUT_UNDEFINED};
    if (!(win_image = make_image(&ici, &win_alloc))) return 0;
    win_unorm = make_view(win_image, VK_IMAGE_VIEW_TYPE_2D, swap_format, VK_IMAGE_ASPECT_COLOR_BIT, 1, 1, NULL);
    if (win_srgb_format != swap_format) win_srgb = make_view(win_image, VK_IMAGE_VIEW_TYPE_2D, win_srgb_format, VK_IMAGE_ASPECT_COLOR_BIT, 1, 1, NULL);
    image_layout(c, win_image, VK_IMAGE_ASPECT_COLOR_BIT, VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_GENERAL);
    win_w = swap_w; win_h = swap_h;
    return win_unorm != VK_NULL_HANDLE;
}

/* One pass into the window's image through `view`, drawing `count` vertices with `pipe`, the vertex
 * program's set (or none) and the pixel program's; viewport (x, y, w, h). */
static void win_pass(VkCommandBuffer c, VkImageView view, VkPipeline pipe, VkDescriptorSet vset, VkDescriptorSet pset, const uint32_t *offs,
                     float x, float y, float w, float h, u32 count) {
    VkRenderingAttachmentInfoKHR ca = {VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO_KHR, NULL, view, VK_IMAGE_LAYOUT_GENERAL, VK_RESOLVE_MODE_NONE,
                                       VK_NULL_HANDLE, VK_IMAGE_LAYOUT_UNDEFINED, VK_ATTACHMENT_LOAD_OP_LOAD, VK_ATTACHMENT_STORE_OP_STORE};
    VkRenderingInfoKHR ri = {VK_STRUCTURE_TYPE_RENDERING_INFO_KHR, NULL, 0, {{0, 0}, {win_w, win_h}}, 1, 0, 1, &ca, NULL, NULL};
    vkCmdBeginRenderingKHR(c, &ri);
    vkCmdBindPipeline(c, VK_PIPELINE_BIND_POINT_GRAPHICS, pipe);
    if (vset) vkCmdBindDescriptorSets(c, VK_PIPELINE_BIND_POINT_GRAPHICS, gfx_layout, SPIRV_SET_VERTEX, 1, &vset, 1, &offs[0]);
    vkCmdBindDescriptorSets(c, VK_PIPELINE_BIND_POINT_GRAPHICS, gfx_layout, SPIRV_SET_PIXEL, 1, &pset, 1, &offs[1]);
    VkViewport v = {x, y + h, w, -h, 0, 1};   /* (upside down: Direct3D's y, as the draws') */
    VkRect2D r = {{0, 0}, {win_w, win_h}};
    vkCmdSetViewport(c, 0, 1, &v);
    vkCmdSetScissor(c, 0, 1, &r);
    vkCmdDraw(c, count, 1, 0, 0);
    vkCmdEndRenderingKHR(c);
    sync_all(c);
    bound.serial = 0;   /* (the draws' state is no longer bound) */
}

/* A set with the parameters' buffer (bytes at its dynamic offset), and optionally a raw buffer at t18 and
 * a texture at t64 with the default (linear, clamped) sampler. */
static VkDescriptorSet win_set(VkBuffer pbuf, VkBufferView raw, VkImageView tex) {
    VkDescriptorSet set = new_set(gfx_set_layout);
    if (!set) return VK_NULL_HANDLE;
    VkWriteDescriptorSet w[4];
    u32 n = 0;
    VkDescriptorBufferInfo bi = {pbuf, 0, 256};
    w[n++] = (VkWriteDescriptorSet){VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET, NULL, set, SPIRV_BINDING_CBV(0), 0, 1, VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC, NULL, &bi, NULL};
    if (raw) w[n++] = (VkWriteDescriptorSet){VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET, NULL, set, SPIRV_BINDING_SRV(18), 0, 1, VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER, NULL, NULL, &raw};
    VkDescriptorImageInfo ti = {VK_NULL_HANDLE, tex, VK_IMAGE_LAYOUT_GENERAL}, si = {default_sampler, VK_NULL_HANDLE, VK_IMAGE_LAYOUT_UNDEFINED};
    if (tex) {
        w[n++] = (VkWriteDescriptorSet){VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET, NULL, set, SPIRV_BINDING_SRV(64), 0, 1, VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, &ti, NULL, NULL};
        w[n++] = (VkWriteDescriptorSet){VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET, NULL, set, SPIRV_BINDING_SAMPLER(0), 0, 1, VK_DESCRIPTOR_TYPE_SAMPLER, &si, NULL, NULL};
    }
    vkUpdateDescriptorSets(device, n, w, 0, NULL);
    return set;
}

/* Parts of ovl_image's picture (img_ready done): n vertices, over the picture's place. */
static void img_pass(VkCommandBuffer c, VkBuffer pbuf, const uint32_t *offs, const OverlayVertex *iv, unsigned n, float x, float y, float w,
                     float h) {
    VkBuffer ibuf;
    VkDeviceSize ioff, ibytes = ((VkDeviceSize)n * sizeof *iv + 15) & ~15ull;
    u8 *ip = arena(ibytes, texel_align, &ibuf, &ioff);
    VkBufferView iraw = ip ? texel_view(ibuf, ioff, ibytes) : VK_NULL_HANDLE;
    VkDescriptorSet ivset = iraw ? win_set(pbuf, iraw, VK_NULL_HANDLE) : VK_NULL_HANDLE;
    VkDescriptorSet ipset = ivset ? win_set(pbuf, VK_NULL_HANDLE, img_view) : VK_NULL_HANDLE;
    if (!ipset) return;
    memcpy(ip, iv, (size_t)n * sizeof *iv);
    win_pass(c, win_unorm, img_pipe, ivset, ipset, offs, x, y, w, h, n);
}

static u64 vk_stat_downscaled;
/* The window's picture, recorded into c: 1 when the window's image holds it (to be copied into the swap
 * chain image), 0 when it cannot be made (then the plain blit). */
static int compose(VkCommandBuffer c, Surface *src, int show_overlay, const char *detail) {
    if (!compose_ready(c) || !win_picture(c)) return 0;
    VkClearColorValue black = {{0, 0, 0, 1}}, grey = {{0.1f, 0.1f, 0.12f, 1}};
    VkImageSubresourceRange range = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    vkCmdClearColorImage(c, win_image, VK_IMAGE_LAYOUT_GENERAL, src ? &black : &grey, 1, &range);
    sync_all(c);
    unsigned fx, fy, fw, fh;
    display_fit(win_w, win_h, &fx, &fy, &fw, &fh);
    if (src && src->klass == CLASS_FLOAT) {
        VkImageView srgb_src = (src->hw > fw || src->hh > fh) && down_pipe && win_srgb ? surface_sampled(src, 1, TEX_2D) : VK_NULL_HANDLE;
        VkBuffer pbuf;
        VkDeviceSize poff;
        float *k = srgb_src ? (float *)arena(256, ubo_align, &pbuf, &poff) : NULL;
        VkDescriptorSet set = k ? win_set(pbuf, VK_NULL_HANDLE, srgb_src) : VK_NULL_HANDLE;
        if (set) {   /* a picture bigger than its place: each window pixel the average of the picture's under it, in linear light */
            float rx = (float)src->hw / (float)fw, ry = (float)src->hh / (float)fh;
            float kk[8] = {(float)src->hw, (float)src->hh, 1.0f / (float)src->hw, 1.0f / (float)src->hh, ceilf(rx), ceilf(ry), rx, ry};
            memcpy(k, kk, sizeof kk);
            uint32_t offs[2] = {0, (uint32_t)poff};
            win_pass(c, win_srgb, down_pipe, VK_NULL_HANDLE, set, offs, (float)fx, (float)fy, (float)fw, (float)fh, 3);
            vk_stat_downscaled++;
        } else if (features_of(src->storage) & VK_FORMAT_FEATURE_BLIT_SRC_BIT) {   /* as big as its place or smaller: bilinear */
            VkImageBlit b;
            memset(&b, 0, sizeof b);
            b.srcSubresource = (VkImageSubresourceLayers){VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
            b.dstSubresource = b.srcSubresource;
            b.srcOffsets[1] = (VkOffset3D){(int32_t)src->hw, (int32_t)src->hh, 1};
            b.dstOffsets[0] = (VkOffset3D){(int32_t)fx, (int32_t)fy, 0};
            b.dstOffsets[1] = (VkOffset3D){(int32_t)(fx + fw), (int32_t)(fy + fh), 1};
            vkCmdBlitImage(c, src->image, VK_IMAGE_LAYOUT_GENERAL, win_image, VK_IMAGE_LAYOUT_GENERAL, 1, &b, VK_FILTER_LINEAR);
            sync_all(c);
        }
    }
    /* the overlay and the menu (gpu_overlay.c's quads), over the picture's place */
    const OverlayVertex *v;
    u32 nv = overlay_quads(fw, fh, show_overlay, detail, &v);
    /* ovl_image's picture (the news post's card): drawn even with no quads (a 16:9 window has no bars once the fade ends);
     * its parts under the quads, then the quads, then its parts over them (a button's words over its fill) */
    OverlayVertex iv[OVL_IMAGE_PARTS * 6];
    const unsigned char *rgba;
    unsigned iw, ih, iver, iunder = 0, in = overlay_image(iv, &iunder, &rgba, &iw, &ih, &iver);
    if (nv || in) {
        VkBuffer vbuf = VK_NULL_HANDLE, pbuf;
        VkDeviceSize voff, poff;
        VkDeviceSize vbytes = ((VkDeviceSize)nv * sizeof *v + 15) & ~15ull;
        u8 *vp = nv ? arena(vbytes, texel_align, &vbuf, &voff) : NULL;
        float *k = (vp || !nv) ? (float *)arena(256, ubo_align, &pbuf, &poff) : NULL;
        if (k) {
            float inv[4] = {1.0f / (float)fw, 1.0f / (float)fh, 0, 0};
            memcpy(k, inv, sizeof inv);
            uint32_t offs[2] = {(uint32_t)poff, (uint32_t)poff};
            int pic = in && img_ready(c, rgba, iw, ih, iver);
            if (pic && iunder)
                img_pass(c, pbuf, offs, iv, iunder, (float)fx, (float)fy, (float)fw, (float)fh);
            if (nv) {
                VkBufferView raw = texel_view(vbuf, voff, vbytes);
                VkDescriptorSet vset = raw ? win_set(pbuf, raw, VK_NULL_HANDLE) : VK_NULL_HANDLE;
                VkDescriptorSet pset = vset ? win_set(pbuf, VK_NULL_HANDLE, atlas_view) : VK_NULL_HANDLE;
                if (pset) {
                    memcpy(vp, v, (size_t)nv * sizeof *v);
                    win_pass(c, win_unorm, ovl_pipe, vset, pset, offs, (float)fx, (float)fy, (float)fw, (float)fh, nv);
                }
            }
            if (pic && in > iunder)
                img_pass(c, pbuf, offs, iv + iunder, in - iunder, (float)fx, (float)fy, (float)fw, (float)fh);
        }
    }
    return 1;
}

/* The overlay's details (F2), twice a second: this renderer's counters. */
static const char *vk_detail(int details) {
    static char detail[1400], hint[640];
    static u64 last_ns, last_presented, last_drawn, last_dispatched, last_upload, last_skipped, last_draw_ns, last_waits;
    u64 now = rt_now_ns();
    if (now - last_ns >= 500000000ull) {
        double secs = (now - last_ns) / 1e9;
        u64 frames = gfx_stat_presented - last_presented ? gfx_stat_presented - last_presented : 1;
        u64 skipped = vk_stat_skip_shader + vk_stat_skip_pipeline + vk_stat_skip_target + vk_stat_skip_topology + vk_stat_skip_other;
        snprintf(detail, sizeof detail,
                 "Vulkan: %s\n"
                 "renderer %.1f ms/frame  uploads %.1f MB/frame\n"
                 "draws %llu/frame  compute %llu/frame  GPU waits %llu  skipped %.0f/s\n"
                 "shaders %llu  pipelines %llu  textures %u  surfaces %u\n"
                 "GPU-resident buffers %u  depth sampling %s\n"
                 "Esc settings  F1 overlay  F2 details  F3 screenshot",
                 card, (vk_ns_draw + vk_ns_dispatch + vk_ns_present - last_draw_ns) / 1e6 / frames,
                 (vk_stat_upload_bytes - last_upload) / 1048576.0 / frames, (vk_stat_drawn - last_drawn) / frames,
                 (vk_stat_dispatched - last_dispatched) / frames, vk_stat_flushes - last_waits, (skipped - last_skipped) / secs,
                 vk_stat_shaders, vk_stat_pipelines, ntextures, nsurfaces, nresidents, depth_sampling != 0 ? "on" : "off");
        char net[512];
        net_status(net, sizeof net);
        snprintf(hint, sizeof hint, "F2 details  Esc settings%s%s%s", depth_sampling == 0 ? "  depth sampling OFF" : "", net[0] ? "\n" : "", net);
        if (net[0]) { size_t l = strlen(detail); snprintf(detail + l, sizeof detail - l, "\n%s", net); }
        char pads[256];
        pad_describe(pads, sizeof pads);
        { size_t l = strlen(detail); snprintf(detail + l, sizeof detail - l, "\npads: %s", pads[0] ? pads : "none (keyboard only)"); }
        last_ns = now; last_presented = gfx_stat_presented; last_drawn = vk_stat_drawn; last_dispatched = vk_stat_dispatched;
        last_upload = vk_stat_upload_bytes; last_skipped = skipped; last_draw_ns = vk_ns_draw + vk_ns_dispatch + vk_ns_present; last_waits = vk_stat_flushes;
    }
    return details ? detail : hint;
}

/* ---- the rest of the runtime's questions ------------------------ */
/* The copy engine: [src, src + bytes) to dst on the GPU when the source is a region's (1: done). */
static int vk_copy_resident(u64 dst, u64 src, u64 bytes) {
    enter();
    Resident *s = nresidents && bytes ? resident_covering(src, bytes) : NULL;
    Resident *d = s ? resident_acquire(dst, bytes) : NULL;
    s = d ? resident_covering(src, bytes) : NULL;   /* (acquiring may have merged it) */
    if (!s || !d || d == s) { leave(); return 0; }
    VkCommandBuffer c = outside();
    VkBufferCopy bc = {src - s->va, dst - d->va, bytes};
    vkCmdCopyBuffer(c, s->buf, d->buf, 1, &bc);
    sync_all(c);
    d->written = gfx_stat_presented;
    vk_stat_resident_copies++;
    leave();
    return 1;
}
/* Before the copy engine reads [va, va + bytes): regions' data there back to guest memory. */
static void vk_resident_flush(u64 va, u64 bytes) {
    enter();
    for (u32 i = 0; i < nresidents && bytes; i++) {
        Resident *r = &residents[i];
        if (!r->buf || r->va >= va + bytes || va >= r->va + r->size) continue;
        u64 lo = va > r->va ? va : r->va, hi = va + bytes < r->va + r->size ? va + bytes : r->va + r->size;
        VkBuffer buf;
        VkDeviceSize off;
        u8 *p = arena(hi - lo, 16, &buf, &off);
        if (!p) continue;
        VkCommandBuffer c = outside();
        VkBufferCopy bc = {lo - r->va, off, hi - lo};
        vkCmdCopyBuffer(c, r->buf, buf, 1, &bc);
        sync_all(c);
        flush_wait();
        write_gpu(lo, p, hi - lo);
        watch_written(r->guest, r->size, &r->seen);   /* (its own writes are no news) */
        vk_stat_resident_flushed++;
    }
    leave();
}
/* The copy engine wrote guest memory [va, va + bytes): regions there take it. */
static void vk_resident_written(u64 va, u64 bytes) {
    enter();
    note_wrote(va, bytes);
    for (u32 i = 0; i < nresidents && bytes; i++) {
        Resident *r = &residents[i];
        if (!r->buf || r->va >= va + bytes || va >= r->va + r->size) continue;
        u64 lo = va > r->va ? va : r->va, hi = va + bytes < r->va + r->size ? va + bytes : r->va + r->size;
        resident_fill(r, lo - r->va, hi - lo);
    }
    leave();
}
static int vk_draw_logging(void) { return 0; }
static DWORD vk_lock_owner(void) { return (DWORD)(uintptr_t)lock.OwningThread; }
static DWORD vk_last_enter_thread(void) { return last_enter_thread; }
/* For a crash or freeze report: the pipelines the compiling threads are giving the driver now (making_begin), and the
 * landings past their stacks (SSBU_VK_STACK_LANDING). Only snprintf and the line: the faulting thread may hold locks. */
static void vk_report_compiles(void (*line)(const char *text)) {
    static const char *const what[] = {"", "pipeline", "pipeline (warm start)", "compute program", "compute program (warm start)"};
    char text[300];
    u64 now = GetTickCount64();
    int busy = 0;
    LONG n = making_n < MAKING_SLOTS ? making_n : MAKING_SLOTS;
    for (LONG i = 0; i < n; i++) {
        if (!making[i].busy) continue;
        if (!busy++) line("pipelines the graphics driver was making at the time (SSBU_VK_SKIP_PIPE=<sum> leaves one out):\n");
        u32 k = making[i].kind < sizeof what / sizeof *what ? making[i].kind : 0;
        snprintf(text, sizeof text, "  thread %lu: %s sum %08x, vs %016llx ps %016llx, for %.1f s\n", (unsigned long)making[i].tid, what[k],
                 making[i].sum, (unsigned long long)making[i].vs, (unsigned long long)making[i].ps, (now - making[i].since) / 1000.0);
        line(text);
    }
    vk_landing_report(line);   /* (the landings past their stacks, and where a read past a top was: gpu_vk_landing.c) */
}

/* ---- a lost device: what the driver says of it ----------------------------------------------------------------
 * VK_EXT_device_fault, where the driver has it (turned on at the start, vk_fault_info set; SSBU_VK_FAULT=0: not): the
 * addresses the GPU faulted at or stood at, by kind, and the driver's own words. An address of an invalid read or write is a
 * memory fault; none at all, or only instruction pointers, rather a program that ran too long. Then the programs of the
 * frames the GPU may have been at, by their hashes (the names of their files in the shader cache). Nothing is written down for this while playing
 * but a launch's frame: the draws' programs are those of the descriptor sets the frames made (set_slots). */
static PFN_vkGetDeviceFaultInfoEXT vk_fault_info;
/* The driver's text for the log: printable characters only, and none of it if it holds a path or this PC's or user's name. */
static const char *fault_text(const char *in, char *out, size_t n) {
    size_t k = 0;
    for (; k + 1 < n && in[k]; k++) out[k] = in[k] >= 32 && in[k] < 127 ? in[k] : '?';
    out[k] = 0;
#ifdef _WIN32
    if (strchr(out, '\\') || strstr(out, ":/")) return "(left out: it holds a path)";
    static const char *const own[] = {"USERNAME", "COMPUTERNAME"};
#else
    if (strchr(out, '/')) return "(left out: it holds a path)";
    static const char *const own[] = {"USER", "HOSTNAME"};
#endif
    for (int i = 0; i < 2; i++) {
        const char *v = getenv(own[i]);
        size_t len = v ? strlen(v) : 0;
        for (size_t at = 0; len && at + len <= k; at++)
            if (!_strnicmp(out + at, v, len)) return "(left out: it holds a name)";
    }
    return out;
}
static void lost_driver_words(void) {
    static const char *const kinds[] = {"no address", "invalid read", "invalid write", "invalid execute", "instruction pointer (unknown)",
                                        "instruction pointer (invalid)", "instruction pointer (fault)"};
    enum { MOST = 32 };
    static VkDeviceFaultAddressInfoEXT addr[MOST];
    static VkDeviceFaultVendorInfoEXT vend[MOST];
    static VkDeviceFaultInfoEXT info;
    char text[VK_MAX_DESCRIPTION_SIZE + 1];
    if (!vk_fault_info) { fprintf(stderr, "[vulkan] device lost: this driver has no VK_EXT_device_fault (or SSBU_VK_FAULT=0): nothing more is known\n"); return; }
    VkDeviceFaultCountsEXT n = {VK_STRUCTURE_TYPE_DEVICE_FAULT_COUNTS_EXT, NULL, 0, 0, 0};
    VkResult r = vk_fault_info(device, &n, NULL);
    if (r != VK_SUCCESS && r != VK_INCOMPLETE) { fprintf(stderr, "[vulkan] device lost: the driver gave no fault report (%d)\n", (int)r); return; }
    u32 naddr = n.addressInfoCount, nvend = n.vendorInfoCount;
    if (n.addressInfoCount > MOST) n.addressInfoCount = MOST;
    if (n.vendorInfoCount > MOST) n.vendorInfoCount = MOST;
    n.vendorBinarySize = 0;   /* (never asked for: a dump may hold anything) */
    info = (VkDeviceFaultInfoEXT){VK_STRUCTURE_TYPE_DEVICE_FAULT_INFO_EXT, NULL, "", addr, vend, NULL};
    r = vk_fault_info(device, &n, &info);
    if (r != VK_SUCCESS && r != VK_INCOMPLETE) { fprintf(stderr, "[vulkan] device lost: the driver gave no fault report (%d)\n", (int)r); return; }
    info.description[sizeof info.description - 1] = 0;
    fprintf(stderr, "[vulkan] device lost, the driver says: \"%s\"; %u addresses, %u notes\n", fault_text(info.description, text, sizeof text), naddr, nvend);
    for (u32 i = 0; i < n.addressInfoCount && i < MOST; i++) {
        /* (the address is known to addressPrecision, a power of two: it lies in that block) */
        u64 p = addr[i].addressPrecision ? addr[i].addressPrecision : 1, lo = addr[i].reportedAddress & ~(p - 1);
        u32 t = (u32)addr[i].addressType;
        fprintf(stderr, "[vulkan]   %s at %016llx to %016llx\n", t < sizeof kinds / sizeof *kinds ? kinds[t] : "address of another kind",
                (unsigned long long)lo, (unsigned long long)(lo + p - 1));
    }
    for (u32 i = 0; i < n.vendorInfoCount && i < MOST; i++) {
        vend[i].description[sizeof vend[i].description - 1] = 0;
        fprintf(stderr, "[vulkan]   note: \"%s\" code %llx data %llx\n", fault_text(vend[i].description, text, sizeof text),
                (unsigned long long)vend[i].vendorFaultCode, (unsigned long long)vend[i].vendorFaultData);
    }
}
/* Whether one of these five, known to work inside games and touch their pictures, is loaded: a lost device may be theirs.
 * Yes or no for each, nothing else about the PC's programs. Smooth Motion: NVIDIA's frames between ours, a driver setting. */
static void lost_guests(void) {
#ifdef _WIN32
    static const char *const list[][2] = {{"Smooth Motion", "NvPresent64.dll"}, {"Steam overlay", "GameOverlayRenderer64.dll"},
                                          {"RivaTuner", "RTSSHooks64.dll"}, {"OBS", "graphics-hook64.dll"}, {"Discord overlay", "DiscordHook64.dll"}};
    int in[5];
    for (int i = 0; i < 5; i++) in[i] = GetModuleHandleA(list[i][1]) != NULL;
    fprintf(stderr, "[vulkan]   in the game: %s %s, %s %s, %s %s, %s %s, %s %s\n", list[0][0], in[0] ? "yes" : "no", list[1][0], in[1] ? "yes" : "no",
            list[2][0], in[2] ? "yes" : "no", list[3][0], in[3] ? "yes" : "no", list[4][0], in[4] ? "yes" : "no");
#endif   /* (elsewhere they are not looked for: no line rather than five times "no") */
}
static void lost_report(const char *doing) {
    static volatile LONG told;
    if (InterlockedExchange(&told, 1)) return;
    u64 now = frame_serial, from = now > nframes ? now - nframes : 0;   /* (the frames in flight, and the one recorded) */
    fprintf(stderr, "[vulkan] device lost while %s, frame %llu (%llu shown)\n", doing, (unsigned long long)now, (unsigned long long)gfx_stat_presented);
    for (u32 i = 0; i < nframes; i++)   /* (the scene: the last "[news] scene" line above) */
        if (frames[i].submitted) fprintf(stderr, "[vulkan]   frame %llu was with the driver for %.0f ms\n", (unsigned long long)frames[i].serial, (rt_clock_ns() - frames[i].submitted_ns) / 1e6);
    lost_guests();
    lost_driver_words();
    {   /* (counted anyway while playing; read here as they stand, from another thread) */
        int rb_fight_counts(long long *frame, long long *rollbacks);   /* (hle_rb_core.c) */
        long long at = 0, rolled = 0;
        char fight[96] = "no fight frames counted (no fight, or rollback off)";
        if (rb_fight_counts(&at, &rolled)) {
            if (rolled < 0) snprintf(fight, sizeof fight, "fight frame %lld, a fight without rollback", at);
            else snprintf(fight, sizeof fight, "fight frame %lld, rollbacks so far %lld", at, rolled);
        }
        fprintf(stderr, "[vulkan]   reads of guest memory the game gave back: %llu; %s\n", (unsigned long long)vk_stat_gone_reads, fight);
    }
    if (arc_out)   /* (where it is drawn, its programs are in the list below) */
        fprintf(stderr, "[vulkan]   pipeline 77f31e8d (the arc of Zelda's down smash) is left out on this card: asked for %llu times, the last in frame %llu\n",
                (unsigned long long)arc_asked, (unsigned long long)arc_asked_at);
    enum { PROGRAMS = 512 };
    static const VShader *seen[PROGRAMS];
    u32 n = 0;
    for (u32 i = 0; set_slots && i < SET_SLOTS && n < PROGRAMS; i++) {
        if (!set_slots[i].n || set_slots[i].serial < from) continue;
        const VShader *s = (const VShader *)(uintptr_t)set_slots[i].key[0];
        u32 k = 0;
        while (k < n && seen[k] != s) k++;
        if (k == n) seen[n++] = s;
    }
    for (u32 i = 0; i < nvshaders && n < PROGRAMS; i++)
        if (vshaders[i] && vshaders[i]->launched && vshaders[i]->launched >= from) seen[n++] = vshaders[i];
    fprintf(stderr, "[vulkan]   programs of the last %u frames (%u%s):", nframes + 1, n, n == PROGRAMS ? ", more left out" : "");
    for (u32 i = 0; i < n; i++)
        fprintf(stderr, "%s%s %016llx", i % 6 ? ", " : "\n[vulkan]     ", seen[i]->stage == SHADER_VERTEX ? "vs" : seen[i]->stage == SHADER_PIXEL ? "ps" : "cs",
                (unsigned long long)seen[i]->hash);
    fprintf(stderr, "\n");
    fflush(stderr);
}

static void vk_status_lines(void) {
    /* the drawing thread's own run time (preemption left out: a steadier measure than the times above on a busy
     * computer) per draw since the last status */
    static HANDLE dh;
    static ULONG64 last_cycles, last_draws;
    if (!dh && draw_thread) dh = OpenThread(THREAD_QUERY_LIMITED_INFORMATION, FALSE, draw_thread);
    ULONG64 cycles = 0;
    if (dh && QueryThreadCycleTime(dh, &cycles) && vk_stat_draws > last_draws)
        fprintf(stderr, "[status] vulkan drawing thread: %.0f cycles a draw (%.2f G cycles for %llu draws)\n", (double)(cycles - last_cycles) / (double)(vk_stat_draws - last_draws),
                (cycles - last_cycles) / 1e9, vk_stat_draws - last_draws);
    last_cycles = cycles;
    last_draws = vk_stat_draws;
    if (memo_on() == 2)
        fprintf(stderr, "[status] vulkan SSBU_VK_MEMO=check: %llu answers taken again checked, %llu differed (constant buffers %llu, shaders %llu, textures %llu)\n",
                vk_stat_memo_checked, vk_stat_memo_wrong[0] + vk_stat_memo_wrong[1] + vk_stat_memo_wrong[2], vk_stat_memo_wrong[0], vk_stat_memo_wrong[1], vk_stat_memo_wrong[2]);
#ifdef __linux__
    if (ft_fight_n) fprintf(stderr, "[status] vulkan: the card's time a frame in fights %.3f ms on average (%llu frames)\n", ft_fight_ms / (double)ft_fight_n, ft_fight_n);
    if (vertex_input)
        fprintf(stderr, "[status] vulkan vertex input: %llu draws, formats set %llu times, buffers bound %llu times, %llu attributes the card could not fetch\n",
                vk_stat_draws, vk_stat_vi_sets, vk_stat_vi_binds, vk_stat_vi_odd);
#endif
    if (vk_stat_gone_reads)
        fprintf(stderr, "[status] vulkan: %llu reads found guest memory the game gave back under a GPU binding (read as zeros)\n",
                (unsigned long long)vk_stat_gone_reads);
    fprintf(stderr, "[status] vulkan (%s): %llu frames shown (%llu with no window to show them in), %llu clears (%llu masked drawn, %llu masked not drawn), "
                    "%llu 2D blits (%llu between formats it cannot blit), %u surfaces, %u textures (%llu made, %llu decoded on the CPU), %llu MB device memory; "
                    "%llu draws: %llu drawn in %llu renderings, skipped %llu shader / %llu pipeline / %llu target / %llu topology / %llu other; "
                    "%llu shaders (%llu failed), %llu pipelines (%llu failed; %.1f s making them), %llu MB uploaded (%llu reused); %llu compute launches (%llu run, %llu skipped), %u resident regions (%llu made, %llu taken again, %llu given up, %llu copies, %llu flushed), %llu programs learned, %llu waits for results; "
                    "time in draws %.1f s, launches %.1f s, presents %.1f s (of it waiting for the GPU %.1f s), %llu upload blocks in the card's memory\n",
            card, gfx_stat_presented, vk_stat_presents_skipped, gfx_stat_clears, vk_stat_masked_clears, vk_stat_clears_skipped, gfx_stat_blits, vk_stat_blits_skipped,
            nsurfaces, ntextures, vk_stat_textures, vk_stat_cpu_decoded, gfx_stat_card_bytes >> 20, vk_stat_draws, vk_stat_drawn, vk_stat_passes, vk_stat_skip_shader, vk_stat_skip_pipeline,
            vk_stat_skip_target, vk_stat_skip_topology, vk_stat_skip_other, vk_stat_shaders, vk_stat_shader_failures, vk_stat_pipelines, vk_stat_pipeline_failures, pipeline_ns / 1e9,
            vk_stat_upload_bytes >> 20, vk_stat_reused, vk_stat_dispatches, vk_stat_dispatched, vk_stat_skip_compute, nresidents,
            vk_stat_residents_made, vk_stat_resident_refills, vk_stat_residents_retired, vk_stat_resident_copies, vk_stat_resident_flushed,
            vk_stat_learned, vk_stat_flushes, vk_ns_draw / 1e9, vk_ns_dispatch / 1e9, vk_ns_present / 1e9, vk_ns_wait / 1e9,
            vk_stat_local_blocks);
    {
        u64 bytes;
        u32 n = blocks_now(&bytes);
        fprintf(stderr, "[status] vulkan upload memory: %u blocks, %llu MB; %llu given back so far (%llu MB)\n", n,
                (unsigned long long)(bytes >> 20), (unsigned long long)vk_stat_blocks_back, (unsigned long long)(vk_stat_blocks_back_bytes >> 20));
        fprintf(stderr, "[status] textures kept: %llu MB of a budget of %llu; %llu given back so far (%llu MB), %llu of them made again; %llu memory chunks given back\n",
                (unsigned long long)(tex_keep.bytes >> 20), (unsigned long long)(tex_keep.budget >> 20), gfx_stat_tex_back, gfx_stat_tex_back_bytes >> 20,
                gfx_stat_tex_remade, (unsigned long long)vk_stat_chunks_back);
    }
    present_spacing_report();
    {
        char said[300];
        if (vk_landing_status(said, sizeof said)) fputs(said, stderr);   /* (a landing past a stack top grew: SSBU_VK_STACK_LANDING) */
    }
    fprintf(stderr, "[status] vulkan launches' parts (s): program %.2f, constant buffers %.2f, storage buffers %.2f, set %.2f, recording %.2f, "
                    "learning's read-back %.2f; compute inputs taken again %llu (%llu MB), asked about once a submission %llu times\n",
            vk_ns_launch[0] / 1e9, vk_ns_launch[1] / 1e9, vk_ns_launch[2] / 1e9, vk_ns_launch[3] / 1e9, vk_ns_launch[4] / 1e9, vk_ns_launch[5] / 1e9,
            vk_stat_input_refills, vk_stat_input_refill_bytes >> 20, vk_stat_input_asks_saved);
#ifdef __linux__
    fprintf(stderr, "[status] vulkan kept vertex streams: %llu made, %llu uses (%llu MB not uploaded), %llu found changed; %.1f MB of the card now, %.1f at most (limit %llu)%s",
            vk_stat_still_made, vk_stat_still_hits, vk_stat_still_saved >> 20, vk_stat_still_changed, still_bytes / 1048576.0, still_bytes_most / 1048576.0, STILL_BYTES >> 20, vk_stat_still_late || vk_stat_still_stale ? "" : "\n");
    if (vk_stat_still_late || vk_stat_still_stale) fprintf(stderr, "; compared at every use: %llu written meanwhile, %llu OLD\n", vk_stat_still_late, vk_stat_still_stale);
#endif
    if (warm_nrecords)
        fprintf(stderr, "[status] vulkan warm start: %u pipelines and programs listed, %lld programs loaded (%llu taken by draws), %lld pipelines made (%llu drawn with), %ld left out%s\n",
                warm_nrecords, (long long)vk_stat_warm_loaded, vk_stat_warm_taken, (long long)vk_stat_warm_pipelines, vk_stat_warm_used, (long)warm_left,
                warm_running ? ", running" : "");
    if (vk_gated)
        fprintf(stderr, "[status] vulkan made in play: %llu pipelines (%llu of them listed), %llu programs (%llu listed); waited %.0f ms for pipelines, %.0f ms on new programs\n",
                vk_stat_play_pipes, vk_stat_play_pipes_listed, vk_stat_play_shaders, vk_stat_play_shaders_listed, vk_play_wait_ms, vk_play_shader_ms);
    fprintf(stderr, "[status] vulkan draws' parts (s): shaders %.1f, targets %.1f, state %.1f, streams %.1f, resources %.1f, indices %.1f, sets %.1f, "
                    "recording %.1f (resources: constant buffers %.1f, storage buffers %.1f, textures %.1f); "
                    "kept constant buffers: %llu made, %llu used, %llu found changed; constant buffers copied: %llu small (%llu MB), %llu big (%llu MB), %llu the same as the slot's last (of %llu compared; %llu not compared, unchanged in their submission); windows: %llu copied, %llu used again; buffer views: %llu made, %llu used again; descriptor sets: %llu written, %llu used again; parameters: %llu the last draw's, sets left bound %llu; indices used again %llu; textures: %llu found again in their submission, %llu 1D, %llu depth from guest memory; %llu frames shrunk into the window\n", vk_ns_phase[0] / 1e9, vk_ns_phase[1] / 1e9, vk_ns_phase[2] / 1e9, vk_ns_phase[3] / 1e9, vk_ns_phase[4] / 1e9,
            vk_ns_phase[5] / 1e9, vk_ns_phase[6] / 1e9, vk_ns_phase[7] / 1e9, vk_ns_res[0] / 1e9, vk_ns_res[1] / 1e9, vk_ns_res[2] / 1e9, vk_stat_kept_made, vk_stat_kept_hits, vk_stat_kept_stale, vk_stat_cb_copies[0], vk_stat_cb_bytes[0] >> 20, vk_stat_cb_copies[1], vk_stat_cb_bytes[1] >> 20, vk_stat_cb_same, vk_stat_cb_compared, vk_stat_cb_unchanged, vk_stat_window_copies, vk_stat_window_hits,
            vk_stat_views_made, vk_stat_views_kept, vk_stat_sets_made, vk_stat_sets_kept, vk_stat_params_kept, vk_stat_binds_kept, vk_stat_index_reused,
            vk_stat_tex_memo, vk_stat_textures_1d, vk_stat_depth_textures, vk_stat_downscaled);
    if (lcb_on())
        fprintf(stderr, "[status] vulkan launches' constant buffers kept on the card: %llu made, %llu found the same (%llu MB not copied), "
                        "%llu changed (into another copy), %llu changed with no copy free (copied as before)\n",
                vk_stat_lcb_made, vk_stat_lcb_same, vk_stat_lcb_bytes_saved >> 20, vk_stat_lcb_changed, vk_stat_lcb_busy);
    if (rec_running)
        fprintf(stderr, "[status] vulkan recording thread: %llu draws recorded (%llu skipped), busy %.1f s; the drawing thread waited for it %.1f ms "
                        "with its ring full (%llu times), %.1f ms for it to catch up before other commands (%llu times)\n",
                vk_stat_recorded, vk_stat_rec_skipped, vk_ns_rec_busy / 1e9, vk_ns_rec_full / 1e6, vk_stat_rec_fulls, vk_ns_rec_drain / 1e6, vk_stat_rec_drains);
    fprintf(stderr, "[status] vulkan draws that were the next instance of the one before: %llu (not looked up again; SSBU_VK_INSTANCES=0: they are)\n", (unsigned long long)vk_stat_instances);
    if (ks_on())
        fprintf(stderr, "[status] vulkan kept vertex streams: %llu kept (%llu MB), %llu made, %llu used, %llu found changed (%llu written but the same), "
                        "%llu changing too often (copied a while), %llu no room; %llu found written by the GPU's commands, %llu writes somewhere unknown; "
                        "%llu missed by the write watch and found by the sample check; %llu write watch questions\n",
                ks_live, ks_bytes >> 20, vk_stat_ks_made, vk_stat_ks_hits, vk_stat_ks_changed, vk_stat_ks_same, vk_stat_ks_paused, vk_stat_ks_full,
                vk_stat_ks_gpu, vk_stat_ks_unknown, vk_stat_ks_sampled, vk_stat_ks_takes);
    if (slabs_on())
        fprintf(stderr, "[status] vulkan small uploads in fixed slots: %llu (their views: %llu made, kept since; SSBU_VK_SLABS=0 for the arena)\n",
                vk_stat_slab_slots, vk_stat_slab_views);
}

/* The output (monitor) the window is on, referenced, for display pacing (gpu_display.c waits for its
 * refreshes): DXGI's, which needs no Direct3D device; NULL if none matches. */
static void *vk_display_output(void) {
#ifndef _WIN32
    return NULL;   /* (no DXGI: gpu_display.c paces without it on Linux) */
#else
    if (!window) return NULL;
    HMONITOR mon = MonitorFromWindow(window, MONITOR_DEFAULTTONEAREST);
    IDXGIFactory1 *factory;
    if (FAILED(CreateDXGIFactory1(&IID_IDXGIFactory1, (void **)&factory))) return NULL;
    IDXGIOutput *found = NULL;
    IDXGIAdapter1 *a;
    for (UINT i = 0; !found && IDXGIFactory1_EnumAdapters1(factory, i, &a) == S_OK; i++) {
        IDXGIOutput *o;
        for (UINT j = 0; !found && IDXGIAdapter1_EnumOutputs(a, j, &o) == S_OK; j++) {
            DXGI_OUTPUT_DESC d;
            if (SUCCEEDED(IDXGIOutput_GetDesc(o, &d)) && d.Monitor == mon) found = o;
            else IDXGIOutput_Release(o);
        }
        IDXGIAdapter1_Release(a);
    }
    IDXGIFactory1_Release(factory);
    return found;
#endif
}

/* The pipeline cache to its file (written aside, then put in place): by a maker at most once a minute while
 * new pipelines are made, never during a fight (the driver's export of a 100 MB cache competes with the
 * fight's own pipeline making), and at the end. */
int game_fight_on(void);   /* (hle_fight_test.c) */

static volatile LONG pc_state, pc_lost;   /* (SSBU_VK_CACHE_DROP, below: 0 the file's cache in use, 1 dropping, 2 dropped, 3 restoring) */
/* Is there nothing in the cache (size: the driver's, asked with no pipeline being made) that the file has not? The same size as when the
 * file last had all of it (pc_covered: at the load, a save put in place, the way back after a drop) - a cache grows with what is new in it - and
 * the file still there, as long as it was (file: pc_file_size's, asked before the makers are held). Anything else is written. */
static u64 pc_file_size(void) {
    WIN32_FILE_ATTRIBUTE_DATA a;
    return GetFileAttributesExA(pipeline_cache_path, GetFileExInfoStandard, &a) ? ((u64)a.nFileSizeHigh << 32) | a.nFileSizeLow : 0;
}
static int pc_file_has(size_t size, u64 file) { return size && size == pc_covered && pipeline_cache_kept && file == pipeline_cache_kept; }
/* wait_ms, firm: pc_save_begin's. changed: only when it is not the file's (pc_file_has). 0: not saved, pipelines were being made all the time. */
static int pipeline_cache_save(u32 wait_ms, int firm, int changed) {
    u64 t0 = rt_clock_ns();
    size_t size = 0;
    if (!firm && match_no_save()) return 0;
    if (pass_running) return 1;   /* (what is loaded here is older than the file) */
    u64 file = changed ? pc_file_size() : 0;
    if (!pc_save_begin(wait_ms, firm)) {
        static volatile LONG told;
        if (firm || InterlockedIncrement(&told) <= 20)
            fprintf(stderr, "[vulkan] pipeline cache: not saved, pipelines are being made (waited %.0f ms, at %.1f s)%s\n", (rt_clock_ns() - t0) / 1e6,
                    rt_now_ns() / 1e9, firm ? "" : ": tried again later");
        return 0;
    }
    u64 t1 = rt_clock_ns();
    LONG due = made_due;   /* (every noted pipeline was made by now: this copy has them) */
    VkPipelineCache pc = pc_use();
    /* (the cache dropped, or one that could not be loaded again: the file is the whole cache, not this one) */
    if (pc_state || pc_lost || !pc || vkGetPipelineCacheData(device, pc, &size, NULL) != VK_SUCCESS || !size) { pc_done(); pc_save_end(); return 1; }
    if (changed && pc_file_has(size, file)) {
        pc_done(); pc_save_end();
        fprintf(stderr, "[vulkan] pipeline cache unchanged (%.1f MB): not saved again\n", size / 1048576.0);
        if (due && InterlockedExchange(&made_due, 0)) warm_note_made();
        return 1;
    }
    void *data = malloc(size);
    if (!data) { pc_done(); pc_save_end(); return 1; }
    VkResult got = vkGetPipelineCacheData(device, pc, &size, data);
    long beside = pc_makes;
    pc_done();
    pc_save_end();
    u64 t2 = rt_clock_ns();
    if (got == VK_SUCCESS) {
        char tmp[1100];
        snprintf(tmp, sizeof tmp, "%s.%lu.tmp", pipeline_cache_path, GetCurrentProcessId());
        FILE *f = fopen(tmp, "wb");
        if (f) {
            int ok = 1, left = 0;
            const char *slow = getenv("SSBU_VK_TEST_SLOW_SAVE");   /* (tests: ms a piece, a slow disk) */
            for (size_t at = 0; ok && !left && at < size;) {   /* (a match set up meanwhile: the rest is not written, the file stays as it was) */
                size_t n = size - at < (4u << 20) ? size - at : 4u << 20;
                ok = fwrite((char *)data + at, 1, n, f) == n;
                at += n;
                if (slow && *slow) Sleep((DWORD)atoi(slow));
                left = !firm && (match_no_save() || fight_now());
            }
            if (left) {
                fclose(f);
                DeleteFileA(tmp);
                free(data);
                fprintf(stderr, "[vulkan] pipeline cache: a match is set up, its save left after %.0f ms (at %.1f s): tried again after the match\n",
                        (rt_clock_ns() - t0) / 1e6, rt_now_ns() / 1e9);
                return 0;
            }
            if (pass_apart()) { ok = !fclose(f) && ok; f = NULL; pass_save_left = game_started(); ok = ok && !pass_save_left; }
            if ((f && fclose(f)) || !ok || !MoveFileExA(tmp, pipeline_cache_path, MOVEFILE_REPLACE_EXISTING)) DeleteFileA(tmp);
            else {
                pipeline_cache_kept = size; pc_covered = size;
                InterlockedIncrement(&pc_saves);
                if (due && InterlockedExchange(&made_due, 0)) warm_note_made();
            }
        }
    }
    free(data);
    fprintf(stderr, "[vulkan] pipeline cache saved: %.1f MB in %.0f ms (at %.1f s; waited %.0f ms for pipelines being made, copied in %.0f ms, %ld being made beside it)\n",
            size / 1048576.0, (rt_clock_ns() - t0) / 1e6, rt_now_ns() / 1e9, (t1 - t0) / 1e6, (t2 - t1) / 1e6, beside);
    return 1;
}
/* (gpu_vk_leftovers.h) On a thread of its own at the lowest priority, nothing waits for it: the folder holds some 27,000 files. */
static DWORD WINAPI leftovers_thread(void *arg) {
    (void)arg;
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_LOWEST);
    unsigned long long bytes;
    u64 t0 = rt_clock_ns();
    int n = leftovers_remove(cache_dir(), &bytes);
    if (n) fprintf(stderr, "[vulkan] %d half-written pipeline cache file%s of games cut short removed: %.1f MB (%.0f ms, on its own thread)\n", n, n > 1 ? "s" : "",
                   bytes / 1048576.0, (rt_clock_ns() - t0) / 1e6);
    return 0;
}
static void leftovers_start(void) {
    const char *e = getenv("SSBU_VK_TMP_CLEAN");
    if (e && *e == '0') return;
    HANDLE t = CreateThread(NULL, 0, leftovers_thread, NULL, 0, NULL);
    if (t) CloseHandle(t);
}
static volatile LONG saving, save_again;   /* (save_again: it gave way) */
/* Why the driver will not take a saved pipeline cache (the header every driver writes: VkPipelineCacheHeaderVersionOne), NULL
 * when it is this card's and this driver's. */
static const char *pipeline_cache_not_ours(const void *data, size_t size) {
    VkPhysicalDeviceProperties p;
    u32 h[4];
    if (size < 16 + VK_UUID_SIZE) return "too short to be one";
    memcpy(h, data, sizeof h);
    vkGetPhysicalDeviceProperties(physical, &p);
    if (h[0] < 16 + VK_UUID_SIZE || h[1] != VK_PIPELINE_CACHE_HEADER_VERSION_ONE) return "not a pipeline cache of a kind known here";
    if (h[2] != p.vendorID || h[3] != p.deviceID) return "made on another graphics card";
    if (memcmp((const u8 *)data + 16, p.pipelineCacheUUID, VK_UUID_SIZE)) return "made by another version of the graphics driver";
    return NULL;
}
/* (Its trigger counts pipelines made, those found in the cache too: with every pipeline of a match in it already, 345 MB were copied and
 * written again after each match. SSBU_VK_SAVE_SAME=1: written all the same, as before.) */
static void save_job(Job *j) {
    (void)j;
    const char *same = getenv("SSBU_VK_SAVE_SAME");
    if (!pipeline_cache_save(SAVE_WAIT_MS, 0, !(same && *same == '1'))) InterlockedExchange(&save_again, 1);
    InterlockedExchange(&saving, 0);
}
static void pipeline_cache_drop_tick(void);
static void pipeline_cache_tick(void) {
    static u64 saved, last;
    pipeline_cache_drop_tick();
    if (pc_state) return;   /* (SSBU_VK_CACHE_DROP: dropped, or on its way back) */
    static Job job = {NULL, save_job};
    u64 made = vk_stat_pipelines + (u64)vk_stat_warm_pipelines, now = rt_now_ns();   /* (the warm threads' too: a lost cache file made again) */
    if (match_no_save()) return;   /* (once the match is over) */
    if (save_again && !saving && now - last >= SAVE_AGAIN_MS * 1000000ull) { InterlockedExchange(&save_again, 0); saved = ~0ull; last = 0; }
    if (made == saved || now - last < 60000000000ull || saving) return;   /* (a minute apart: the file is 100 MB and more) */
    if (pc_lost || fight_now() || !nmakers) return;   /* (after the fight; with no maker thread the job would run here, on the renderer) */
    saved = made;
    last = now;
    InterlockedExchange(&saving, 1);
    job_add(&job);
}

/* SSBU_VK_CACHE_DROP (OpenSmash runtime round 3): the driver's copy of the pipeline cache out of memory for a fight. The cache
 * (vulkan_<vendor>_<device>.pipelines, ~300 MB here) stays in the process all game: AMD's driver keeps a copy of it in the
 * NT heap, needed only to make pipelines the warm start did not make and to save the file. A fight makes almost none
 * (the warm start made the match's: 0 in a normal fight on this PC). So while a match loads (memory_cleanup_start, below)
 * an empty cache is made, swapped in under pc_lock held exclusive (every maker holds it shared) and the big one destroyed
 * (40-70 ms on AMD: never on the drawing thread). Pipelines made meanwhile go into the small one. To bring it back, another
 * such thread reads the file again, makes the big cache from it, merges the small one in under the lock, swaps the big one
 * back and destroys the small one. No save while dropped or on its way back; a close meanwhile brings it back first, so
 * the file keeps every pipeline made. If the file cannot be read back, the cache in use is never saved (pc_lost): the file
 * stays as it was.
 * =2: brought back after a fight only when a pipeline has been made since the drop. =1: after every fight. =0: never dropped.
 * Unset: 2 where the driver has a cache of its own (driver_keeps), else 1. */
static VkPipelineCache pc_play;   /* (the small cache while dropped) */
static u64 pc_made_now(void) { return (u64)pc_made; }   /* (into our cache) */
static u64 pc_made_drop;          /* (pipelines made by then) */
static volatile LONG pc_matches, pc_drops, pc_still, pc_backs, pc_unread, pc_unmerged;   /* (pc_session_told) */
static double pc_drop_mb;         /* (one drop at a time) */
/* (memory_cleanup's thread) Has the file every pipeline that is in the cache? Those that are not would be lost with it: the match's own,
 * just made while it waited, and the menus' and a select screen's since the last save - and no save is begun in a match's loading. So a
 * match that brought something new leaves the cache in memory (it is saved after it), and the next one lets it go. *made: how many were
 * made by then. Asked like a save, with no pipeline being made; nobody waits for it but the warm threads, which are parked. */
static int pc_all_saved(u64 *made) {
    const char *e = getenv("SSBU_VK_DROP_UNSAVED");
    *made = ~0ull;
    if (e && *e == '1') return 1;
    int room = 0;
    u64 file = pc_file_size();
    for (int k = 0; k < 3 && !room; k++) room = pc_save_begin(SAVE_WAIT_MS, SAVE_ASK);
    if (!room) { fprintf(stderr, "[vulkan] memory clean-up before the fight: left out, pipelines are being made\n"); return 0; }
    *made = pc_made_now();
    size_t size = pc_size_of(pc_use());
    pc_done();
    pc_save_end();
    if (pc_file_has(size, file)) return 1;
    fprintf(stderr, "[vulkan] memory clean-up before the fight: left out, the file has not all of the pipeline cache (%.1f MB, the file's %.1f MB): saved after the match\n",
            size / 1048576.0, pc_covered / 1048576.0);
    return 0;
}
static void pc_drop(u64 made) {   /* (pc_state 1, set by the caller; made: pc_all_saved's) */
    u64 t0 = rt_clock_ns(), p0 = private_bytes();
    VkPipelineCacheCreateInfo pcci = {VK_STRUCTURE_TYPE_PIPELINE_CACHE_CREATE_INFO, NULL, 0, 0, NULL};
    VkPipelineCache fresh = VK_NULL_HANDLE;
    if (vkCreatePipelineCache(device, &pcci, NULL, &fresh) != VK_SUCCESS) { InterlockedExchange(&pc_state, 0); return; }
    /* (Tried, not waited for: a waiting exclusive lock holds up every maker after it until the one compiling now is done.) */
    int locked;
    while (!(locked = TryAcquireSRWLockExclusive(&pc_lock)) && !game_fight_on_vk() && (made == ~0ull || pc_made_now() == made)) Sleep(1);
    u64 tl = rt_clock_ns();
    if (!locked || (made != ~0ull && pc_made_now() != made)) {   /* (the fight is on, or one was made since: it is not in the file) */
        if (locked) ReleaseSRWLockExclusive(&pc_lock);
        vkDestroyPipelineCache(device, fresh, NULL);
        InterlockedExchange(&pc_state, 0);
        fprintf(stderr, "[vulkan] memory clean-up before the fight: left out, a pipeline was being made as it began\n");
        return;
    }
    VkPipelineCache old = pipeline_cache;
    pipeline_cache = pc_play = fresh;
    pc_made_drop = pc_made_now();
    ReleaseSRWLockExclusive(&pc_lock);
    tl = rt_clock_ns() - tl;
    u64 td = rt_clock_ns();
    if (old) vkDestroyPipelineCache(device, old, NULL);
    td = rt_clock_ns() - td;
    u64 p1 = private_bytes();
    pc_drop_mb += ((double)p0 - (double)p1) / 1048576.0;
    InterlockedIncrement(&pc_drops);
    InterlockedExchange(&pc_state, 2);
    fprintf(stderr, "[vulkan] SSBU_VK_CACHE_DROP: the pipeline cache dropped before the fight (%s): private %.0f -> %.0f MB, destroyed in %.1f ms "
            "(%.2f ms under the lock), %.1f ms in all, on its own thread\n", made == ~0ull ? "not asked whether the file has all of it" : "the file has all of it",
            p0 / 1048576.0, p1 / 1048576.0, td / 1e6, tl / 1e6, (rt_clock_ns() - t0) / 1e6);
}
/* (any thread; pc_state 3, this thread the one bringing it back) The file's cache made again, the small one merged in. A file that cannot
 * be read just now (another program holds it, too little memory) is tried again, PC_TRIES times in all; and a match that is set up
 * meanwhile ends the try: nothing is read or swapped in its loading or its fight. Until then the small one stays in use
 * (pc_state 2 again, pipeline_cache_drop_tick starts the next try). closing: no match is waited for, and the tries come one after the
 * other (pipeline_cache_back). */
#define PC_TRIES 12
#define PC_AGAIN_MS 5000
static volatile LONG64 pc_again_at;   /* (GetTickCount64: a way back that did not come through is tried again from then on; 0: none) */
static LONG pc_tries;
static int pc_restore_stops(void) { return game_fight_on_vk() || match_no_save(); }
static void pc_restore_later(u64 t0) {
    fprintf(stderr, "[vulkan] SSBU_VK_CACHE_DROP: a match began before the pipeline cache was back (%.0f ms): after it\n", (rt_clock_ns() - t0) / 1e6);
    InterlockedExchange64(&pc_again_at, (LONG64)GetTickCount64());
    InterlockedExchange(&pc_state, 2);
}
static void pc_restore(int closing) {
    u64 t0 = rt_clock_ns(), p0 = private_bytes();
    void *initial = NULL;
    size_t size = 0;
    FILE *f = fopen(pipeline_cache_path, "rb");
    if (f) {
        fseek(f, 0, SEEK_END);
        long n = ftell(f);
        fseek(f, 0, SEEK_SET);
        if (n > 0 && (initial = malloc((size_t)n))) {
            const char *slow = getenv("SSBU_VK_TEST_SLOW_READ");   /* (tests: ms a piece, a slow disk) */
            size_t at = 0, piece = 4u << 20;
            while (at < (size_t)n && (closing || !pc_restore_stops())) {
                size_t want = (size_t)n - at < piece ? (size_t)n - at : piece;
                if (fread((char *)initial + at, 1, want, f) != want) break;
                at += want;
                if (slow && *slow) Sleep((DWORD)atoi(slow));
            }
            if (at == (size_t)n) size = at;
        }
        fclose(f);
    }
    u64 tr = rt_clock_ns() - t0;
    if (!closing && pc_restore_stops()) { free(initial); pc_restore_later(t0); return; }
    VkPipelineCacheCreateInfo pcci = {VK_STRUCTURE_TYPE_PIPELINE_CACHE_CREATE_INFO, NULL, 0, size, initial};
    VkPipelineCache big = VK_NULL_HANDLE;
    int ok = size && vkCreatePipelineCache(device, &pcci, NULL, &big) == VK_SUCCESS;
    free(initial);
    if (!ok && ++pc_tries < PC_TRIES) {
        InterlockedIncrement(&pc_unread);
        fprintf(stderr, "[vulkan] SSBU_VK_CACHE_DROP: the pipeline cache file could not be read back (try %d of %d): tried again\n", (int)pc_tries, PC_TRIES);
        InterlockedExchange64(&pc_again_at, (LONG64)GetTickCount64() + PC_AGAIN_MS);
        InterlockedExchange(&pc_state, 2);
        return;
    }
    if (!ok) {   /* (the small one stays, and is never saved: the file stays as it was) */
        InterlockedIncrement(&pc_unread);
        InterlockedExchange(&pc_lost, 1);
        InterlockedExchange(&pc_state, 0);
        fprintf(stderr, "[vulkan] SSBU_VK_CACHE_DROP: the pipeline cache file could not be read back (%s): the cache in use is not saved this run\n", pipeline_cache_path);
        return;
    }
    pc_tries = 0;
    size_t covered = pc_size_of(big);   /* (before what was made meanwhile is merged in: that is not in the file) */
    /* (Tried, not waited for, as in pc_drop: a waiting exclusive lock holds up every maker after it, the drawing thread too.
     * The warm threads work now, and with several of them there may never be a moment without one: they are asked for room, as by a save.) */
    int locked = 0;
    u64 tw = rt_clock_ns();
    if (closing) { AcquireSRWLockExclusive(&pc_lock); locked = 1; }
    else while (!pc_restore_stops()) {
        if (pc_save_begin(SAVE_WAIT_MS, 0)) {
            for (int k = 0; k < 20 && !(locked = TryAcquireSRWLockExclusive(&pc_lock)); k++) Sleep(1);
            if (locked) break;
            pc_save_end();
        }
        Sleep(250);   /* (compiles longer than SAVE_WAIT_MS: the warm threads work in between) */
    }
    tw = rt_clock_ns() - tw;
    if (!locked) {
        vkDestroyPipelineCache(device, big, NULL);
        pc_restore_later(t0);
        return;
    }
    u64 tl = rt_clock_ns();
    VkPipelineCache play = pipeline_cache;
    size_t play_size = 0, big_size = 0;
    if (play) vkGetPipelineCacheData(device, play, &play_size, NULL);
    VkResult merged = play ? vkMergePipelineCaches(device, big, 1, &play) : VK_SUCCESS;
    vkGetPipelineCacheData(device, big, &big_size, NULL);
    pipeline_cache = big;
    pc_play = VK_NULL_HANDLE;
    ReleaseSRWLockExclusive(&pc_lock);
    if (!closing) pc_save_end();
    tl = rt_clock_ns() - tl;
    u64 made = pc_made_now() - pc_made_drop;
    if (play) vkDestroyPipelineCache(device, play, NULL);
    pipeline_cache_kept = size;   /* (the file's, as when it was loaded: a close with nothing made since does not save it again) */
    pc_covered = covered;
    InterlockedIncrement(&pc_backs);
    if (merged != VK_SUCCESS) InterlockedIncrement(&pc_unmerged);
    InterlockedExchange64(&pc_again_at, 0);
    InterlockedExchange(&pc_state, 0);
    fprintf(stderr, "[vulkan] SSBU_VK_CACHE_DROP: the pipeline cache back (%.1f MB read in %.0f ms, %llu pipelines made while dropped, their cache "
            "%.1f KB merged %s: %llu -> %llu bytes, waited %.0f ms for pipelines being made, %.2f ms under the lock): private %.0f -> %.0f MB, %.0f ms in all\n", size / 1048576.0, tr / 1e6,
            (unsigned long long)made, play_size / 1024.0, merged == VK_SUCCESS ? "in" : "NOT (they are made again next time)", (unsigned long long)size,
            (unsigned long long)big_size, tw / 1e6, tl / 1e6, p0 / 1048576.0, private_bytes() / 1048576.0, (rt_clock_ns() - t0) / 1e6);
}
static DWORD WINAPI pc_restore_thread(void *arg) {
    (void)arg;
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_LOWEST);
    pc_restore(0);
    return 0;
}
/* SSBU_VK_CACHE_DROP=2 (OpenSmash runtime round 4): as 1, but the file's cache is read back only when a
 * pipeline has been made since the drop. A fight that made none (the usual case: the warm start made the match's)
 * leaves the small cache in use through the menus and into the next fight - no 383 MB read, no ~0.9 s (1.7 s on 4
 * processors) of a thread making the big cache again, and the -0.4 GB stays. The first pipeline made out of a fight
 * (a stage's warm pairs, the after-fight groups) starts the way back at once; those made before it is back go into the
 * small cache and are merged in as with 1. A close with nothing made since the drop has nothing to save (the file is
 * the whole cache): the cache is not read back for it either. */
static int pc_drop_mode;   /* (SSBU_VK_CACHE_DROP: 1 or 2) */
/* (vk_closing) The file's cache back before the close saves: a drop or a way back under way is waited for, a minute at most, whenever it
 * is seen - the drawing thread may begin one just as the close comes (pipeline_cache_drop_tick). */
static int pipeline_cache_back(void) {   /* (1: nothing to save - dropped with nothing made since) */
    pc_tries = 0;
    for (int tries = 0, waits = 0; tries < PC_TRIES && waits < 1200;) {
        LONG state = pc_state;
        if (state == 1 || state == 3) { Sleep(50); waits++; continue; }
        if (state != 2) break;
        if (pc_made_now() == pc_made_drop) {
            fprintf(stderr, "[vulkan] SSBU_VK_CACHE_DROP: closing with the cache dropped and no pipeline made since: the file is the whole cache, not read back\n");
            if (InterlockedExchange(&made_due, 0)) warm_note_made();
            return 1;
        }
        if (InterlockedCompareExchange(&pc_state, 3, 2) != 2) continue;
        tries++;
        pc_restore(1);
        if (pc_state == 2) Sleep(500);
    }
    return 0;
}
static void pc_mode_read(void) {
    static int read;
    if (read) return;
    const char *e = getenv("SSBU_VK_CACHE_DROP");
    pc_drop_mode = e && *e ? (*e == '1' || *e == '2' ? *e - '0' : 0) : driver_keeps() || load_all() ? 2 : 1;   /* (1: a match's pipelines given back are made again from it) */
    read = 1;
}
/* The way back after a fight (each frame, the drawing thread). After a fight only: while the match loads the drop has just
 * been made. */
static volatile int pc_fought;   /* (a fight since the last match was set up) */
static volatile int pc_clear;    /* (the game's fight flag seen cleared since then: before that it is the last fight's, match_tick) */
static void pipeline_cache_drop_tick(void) {
    static u32 off_frames;
    pc_mode_read();
    if (!pc_drop_mode || pc_lost || pc_ending) return;
    if (!game_fight_on()) pc_clear = 1;
    if (match_no_fight && InterlockedExchange(&match_no_fight, 0)) pc_fought = pc_state == 2;   /* (dropped for a match whose fight never came: no save until it is back) */
    if (game_fight_on_vk()) { off_frames = 0; if (pc_clear) pc_fought = pc_state == 2; return; }
    LONG64 again = pc_again_at;
    if (++off_frames < 60 || pc_state != 2 || !(pc_fought || (again && (LONG64)GetTickCount64() >= again))) return;
    if (again && (LONG64)GetTickCount64() < again) return;
    if (pc_drop_mode == 2 && pc_made_now() == pc_made_drop) {   /* (nothing made since the drop: stays dropped) */
        if (off_frames == 60) fprintf(stderr, "[vulkan] SSBU_VK_CACHE_DROP=2: the fight made no pipeline: the cache stays dropped (not read back)\n");
        return;
    }
    if (net_match_now() || match_no_save()) return;   /* (an online match may be loading, a sudden death may follow: once it is over) */
    if (InterlockedCompareExchange(&pc_state, 3, 2) == 2) {
        pc_fought = 0;
        InterlockedExchange64(&pc_again_at, 0);
        HANDLE t = CreateThread(NULL, 0, pc_restore_thread, NULL, 0, NULL);
        if (t) CloseHandle(t);
        else { InterlockedExchange64(&pc_again_at, (LONG64)GetTickCount64() + PC_AGAIN_MS); InterlockedExchange(&pc_state, 2); }
    }
}

/* ---- the memory given back before a fight (SSBU_VK_CACHE_DROP) ------------------------------------------------
 * As a match starts to load, its pipelines made (vk_match_wait), on a thread of its own at the lowest priority that nothing
 * waits for: the pipeline cache. (The shader modules go as soon as they are not needed, prog_give; the older matches'
 * pipelines in warm_evict_tick.)
 *  - Never put off for pipelines still to be made: the warm threads park as the match loads (warm_parked), and go on after it.
 *  - Nothing of it starts in a fight.
 *  - A warm start stopped at its memory limit (warm_left_budget: a card whose driver's compiler crashed) left pipelines that are
 *    made at their first draw, from the cache: that one stays.
 *  - Not for a networked match: this PC's loading must not get longer for the other players (SSBU_VK_CLEAN_NET=1: there too). */
static volatile LONG memory_cleaning;
/* (Linux, glibc; memory_cleanup's thread, its last step) What was freed goes back to the system. NVIDIA's driver takes the pipeline
 * cache's memory in small pieces from malloc, which keeps them once freed, and each way back runs on a new thread, so in another of malloc's
 * arenas: the drop gave back nothing, and every match left ~350 MB more (GTX 1050 Ti: 5.2 GB at the seventh fight, 3.1 with
 * this). Once the older matches' pipelines are destroyed too (warm_evict_tick), and never in a fight. malloc_trim holds each arena's lock
 * while it works on it: 25-31 ms here, up to 200 with every core busy, and at a fight's start that shows (its first second's worst frame
 * 33-36 ms, else 23-26; every core busy 89-96, else 48-51). So it starts only in the loading's first HEAP_TRIM_WITHIN_MS (a fight starts 216 of the game's frames after
 * its loading began, or later; it starts after 0.1-2.1 s here), and not once an online match is set up. Left out: the next match's loading does it.
 * SSBU_HEAP_TRIM=0: never done. */
#define HEAP_TRIM_WITHIN_MS 3000
static u64 clean_began;   /* (memory_cleanup_start: when this match began to load) */
static void heap_give_back(int dropped) {   /* (dropped: the cache was let go just before; what comes back here is counted with it) */
    (void)dropped;
#ifdef __GLIBC__
    const char *e = getenv("SSBU_HEAP_TRIM");
    if (e && *e == '0') return;
    const char *why = NULL;
    for (;; Sleep(10)) {
        u64 since = (rt_clock_ns() - clean_began) / 1000000;
        if (game_fight_on_vk()) why = "the fight is on";
        else if (net_match_now() && !getenv("SSBU_VK_CLEAN_NET")) why = "a networked match";
        else if (since > HEAP_TRIM_WITHIN_MS) why = "the fight may start soon";
        if (why || !evict_pending || since > HEAP_TRIM_WITHIN_MS - 500) break;   /* (some pipelines still going: without them) */
    }
    if (why) { fprintf(stderr, "[vulkan] memory clean-up before the fight: the C library's free memory not given back: %s\n", why); return; }
    u64 t0 = rt_clock_ns(), p0 = private_bytes();
    malloc_trim(0);
    u64 p1 = private_bytes();
    if (dropped) pc_drop_mb += ((double)p0 - (double)p1) / 1048576.0;
    fprintf(stderr, "[vulkan] memory clean-up before the fight: the C library's free memory given back: private %.0f -> %.0f MB, %.1f ms, on its own thread\n",
            p0 / 1048576.0, p1 / 1048576.0, (rt_clock_ns() - t0) / 1e6);
#endif
}
static DWORD WINAPI memory_cleanup(LPVOID unused) {
    (void)unused;
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_LOWEST);
    for (int k = 0; k < 300 && warm_busy; k++) Sleep(10);   /* (the warm threads park: each finishes the one it is at) */
    LONG drops = pc_drops;
    if (pc_state == 1) {
        if (game_fight_on_vk()) InterlockedExchange(&pc_state, 0);   /* (this thread came to run only in the fight: the next match's loading) */
        else {
            u64 made;
            if (pc_all_saved(&made) && !game_fight_on_vk()) pc_drop(made); else InterlockedExchange(&pc_state, 0);
        }
    }
    heap_give_back(pc_drops != drops);
    InterlockedExchange(&memory_cleaning, 0);
    return 0;
}
static void memory_cleanup_start(void) {   /* (the game's thread, as the match starts to load) */
    pc_mode_read();
    if (!pc_drop_mode) return;
    InterlockedIncrement(&pc_matches);
    if (pc_state == 2) InterlockedIncrement(&pc_still);
    pc_fought = pc_clear = 0;
    if (net_match_now() && !getenv("SSBU_VK_CLEAN_NET")) { fprintf(stderr, "[vulkan] memory clean-up before the fight: left out, a networked match\n"); return; }
    /* (A first install's first match: no file yet, so nothing to read the cache back from. Dropped all the same, every pipeline in it
     * was lost, nothing was saved for the rest of the session, and the fight's new ones were made from an empty cache. A file that
     * has not all of it: pc_all_saved, on the thread. SSBU_VK_DROP_UNSAVED=1: dropped in both cases, as before.) */
    const char *unsaved = getenv("SSBU_VK_DROP_UNSAVED");
    if (!pipeline_cache_kept && !(unsaved && *unsaved == '1')) { fprintf(stderr, "[vulkan] memory clean-up before the fight: left out, the pipeline cache has no file yet\n"); return; }
    if (!warm_background() && warm_running) { fprintf(stderr, "[vulkan] memory clean-up before the fight: left out, the warm start still makes pipelines\n"); return; }
    if (InterlockedCompareExchange(&memory_cleaning, 1, 0)) return;   /* (the last match's still runs) */
    clean_began = rt_clock_ns();
    if (saving) fprintf(stderr, "[vulkan] memory clean-up before the fight: left out, a save of the pipeline cache is just ending\n");
    if (pc_drop_mode && !pc_lost && !saving && !warm_left_budget && pipeline_cache) InterlockedCompareExchange(&pc_state, 1, 0);
    HANDLE t = CreateThread(NULL, 0, memory_cleanup, NULL, 0, NULL);
    if (t) CloseHandle(t);
    else { InterlockedCompareExchange(&pc_state, 0, 1); InterlockedExchange(&memory_cleaning, 0); }
}

/* What the drops of this session came to, in one line at the close: a tester's long log is sent without its middle, its end is always
 * there. (A cache that could not be read back or merged says so at once as well.) */
static void pc_session_told(void) {
    if (!pc_matches) return;
    char other[32];
    snprintf(other, sizeof other, "vendor 0x%x", (unsigned)limits_vendor);
    const char *card = limits_vendor == 0x1002 ? "AMD" : limits_vendor == 0x10de ? "NVIDIA" : limits_vendor == 0x8086 ? "Intel" : other;
    fprintf(stderr, "[vulkan] pipeline cache in this session (%s, SSBU_VK_CACHE_DROP=%d): %ld matches loaded, let go before %ld (%.0f MB in all), "
            "still let go at %ld, read back %ld times, could not be read back %ld, not merged %ld\n", card, pc_drop_mode,
            (long)pc_matches, (long)pc_drops, pc_drop_mb, (long)pc_still, (long)pc_backs, (long)pc_unread, (long)pc_unmerged);
}

/* (v0.5.5) At the close the cache is saved once, and not when it is the file's already: the Quit (the renderer's
 * thread) and a WM_CLOSE meanwhile (the window's, a player clicking the window's X while the Quit saves) each saved it
 * before - two exports of a 400-1200 MB cache into the same .tmp at once - and a close with nothing new made since
 * the last save (vkGetPipelineCacheData's size the file's) wrote it all again (0.5.4: 1-27 s). A second close waits
 * for the first's save, which ExitProcess would otherwise cut: up to 90 s, as the first itself may wait 60 s for the cache to come back,
 * 15 s for a save under way and 10 s for a pipeline before it writes. The line it begins with tells the launcher to wait longer too. SSBU_VK_CACHE_QUIT=0: as before. */
static void vk_closing(void) {
    static volatile LONG stood = -1;   /* (read once, before warm_stopped lets the threads and the gate go on; a second close finds the first's) */
    InterlockedCompareExchange(&stood, gate_still, -1);
    trial_closed();   /* (first: a save may be cut off) */
    /* (Closed while it warms: the threads make no more, and the marker goes - a close is not a warm start that died.) */
    if (warm_running) { InterlockedExchange(&warm_stopped, 1); DeleteFileA(warm_marker); }
    if (!stood) at_driver_over();   /* (closed because the loading stood still: the next start is told at what) */
    const char *v = getenv("SSBU_VK_CACHE_QUIT");
    if (v && *v == '0') { if (!saving) pipeline_cache_save(SAVE_CLOSE_MS, 1, 0); return; }
    static volatile LONG closing;   /* (1: a close is saving, 2: done) */
    if (InterlockedCompareExchange(&closing, 1, 0)) { for (int i = 0; i < 1800 && closing != 2; i++) Sleep(50); return; }
    fprintf(stderr, "[vulkan] closing: saving the pipelines\n");   /* (OpenSmash.Launcher/Program.cs reads this line) */
    InterlockedExchange(&pc_ending, 1);   /* (closed in a fight: its makers wait for the copy now, as anywhere else) */
    int whole = pipeline_cache_back();
    pc_session_told();   /* (before the save: a slow one may be cut off) */
    if (whole) { InterlockedExchange(&closing, 2); return; }   /* (SSBU_VK_CACHE_DROP: the file's cache, with what this fight made merged in, before the save) */
    /* (A save under way is seen through - it would be cut off as the process ends, and what was made lost - and then this one writes only
     * what is new since. On a disk that needs longer than that, the file stays as it was, whole.) */
    for (int i = 0; i < 1500 && saving; i++) Sleep(10);
    if (!saving) pipeline_cache_save(SAVE_CLOSE_MS, 1, 1);
    InterlockedExchange(&closing, 2);
}

/* (gpu.c's copy engine) a 4-byte colour surface starting at `guest`, read back to the game's size (render scale's
 * larger image sampled down), as gpu_d3d11.c's d3d11_surface_pixels: a picture the GPU drew that the game then copies out
 * of memory (a Mii fighter's icon, saved with the fighter). Waits for the GPU. */
static int vk_surface_pixels(u64 guest, u32 *width, u32 *height, u8 **pixels) {
    enter();
    Surface *s = NULL;
    for (u32 i = 0; i < nsurfaces && !s; i++)
        if (surfaces[i].image && !surfaces[i].depth && surfaces[i].guest == guest) s = &surfaces[i];
    if (!s || (s->storage != VK_FORMAT_R8G8B8A8_UNORM && s->storage != VK_FORMAT_B8G8R8A8_UNORM)) { leave(); return 0; }
    u32 hw = s->hw, hh = s->hh, w = s->width, h = s->height;
    VkDeviceSize need = (VkDeviceSize)hw * hh * 4;
    u8 *rb = readback_space(need);
    u8 *out = rb ? malloc((size_t)w * h * 4) : NULL;
    if (!out) { leave(); return 0; }
    VkCommandBuffer c = outside();
    VkBufferImageCopy region = {0, 0, 0, {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1}, {0, 0, 0}, {hw, hh, 1}};
    vkCmdCopyImageToBuffer(c, s->image, VK_IMAGE_LAYOUT_GENERAL, rb_buf, 1, &region);
    VkMemoryBarrier hb = {VK_STRUCTURE_TYPE_MEMORY_BARRIER, NULL, VK_ACCESS_TRANSFER_WRITE_BIT, VK_ACCESS_HOST_READ_BIT};
    vkCmdPipelineBarrier(c, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_HOST_BIT, 0, 1, &hb, 0, NULL, 0, NULL);
    flush_wait();
    for (u32 y = 0; y < h; y++)
        for (u32 x = 0; x < w; x++) {   /* (the texel nearest each of the game's pixels) */
            u32 sx = (u32)(((u64)x * 2 + 1) * hw / (2ull * w)), sy = (u32)(((u64)y * 2 + 1) * hh / (2ull * h));
            memcpy(out + ((u64)y * w + x) * 4, rb + ((u64)sy * hw + sx) * 4, 4);
        }
    *width = w; *height = h; *pixels = out;
    leave();
    return 1;
}

static const GfxBackend VULKAN = {
    .clear = vk_clear,
    .draw = vk_draw,
    .present = vk_present,
    .blit2d = vk_blit2d,
    .dispatch = vk_dispatch,
    .copy_resident = vk_copy_resident,
    .resident_flush = vk_resident_flush,
    .resident_written = vk_resident_written,
    .stream_wrote = vk_stream_wrote,
    .guest_wrote = vk_wrote,
    .stream_end = vk_stream_end,
    .gpu_unmapped = vk_gpu_unmapped,
    .guest_unmapped = vk_guest_unmapped,
    .draw_logging = vk_draw_logging,
    .surface_pixels = vk_surface_pixels,
    .replay_end = vk_replay_end,
    .replay_show = vk_replay_show,
    .replay_stop = vk_replay_stop,
    .status_lines = vk_status_lines,
    .closing = vk_closing,
    .lock_owner = vk_lock_owner,
    .last_enter_thread = vk_last_enter_thread,
    .report_compiles = vk_report_compiles,
    .display_output = vk_display_output,
};

/* ---- the start ------------------------------------------------------------------------------------- */
/* What draws need made once: the descriptor set layout of the binding map (gpu_spirv.h: the same layout
 * for the vertex program's set 0 and the pixel program's set 1), the pipeline layout and cache, and
 * stand-ins for what a draw lacks (Direct3D reads zeros there): a raw buffer, an image of each type,
 * samplers. */
static int draw_objects(void) {
    VkDescriptorSetLayoutBinding b[1 + 18 + 32 + 32 + 16 + 32];
    u32 n = 0;
    b[n++] = (VkDescriptorSetLayoutBinding){SPIRV_BINDING_CBV(0), VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC, 1, VK_SHADER_STAGE_ALL_GRAPHICS, NULL};
    for (u32 k = 0; k < 18 + 32; k++)   /* constant buffers t0-17, vertex streams t18-49 */
        b[n++] = (VkDescriptorSetLayoutBinding){SPIRV_BINDING_SRV(k), VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER, 1, VK_SHADER_STAGE_ALL_GRAPHICS, NULL};
    for (u32 k = 0; k < 32; k++)        /* textures t64-95 */
        b[n++] = (VkDescriptorSetLayoutBinding){SPIRV_BINDING_SRV(64 + k), VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, 1, VK_SHADER_STAGE_ALL_GRAPHICS, NULL};
    for (u32 k = 0; k < 16; k++)        /* storage buffers t96-111 */
        b[n++] = (VkDescriptorSetLayoutBinding){SPIRV_BINDING_SRV(96 + k), VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER, 1, VK_SHADER_STAGE_ALL_GRAPHICS, NULL};
    for (u32 k = 0; k < 32; k++)        /* samplers s0-31 */
        b[n++] = (VkDescriptorSetLayoutBinding){SPIRV_BINDING_SAMPLER(k), VK_DESCRIPTOR_TYPE_SAMPLER, 1, VK_SHADER_STAGE_ALL_GRAPHICS, NULL};
    VkDescriptorSetLayoutCreateInfo lci = {VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, NULL, 0, n, b};
    if (vkCreateDescriptorSetLayout(device, &lci, NULL, &gfx_set_layout) != VK_SUCCESS) return 0;
    VkDescriptorSetLayout sets[2] = {gfx_set_layout, gfx_set_layout};
    VkPipelineLayoutCreateInfo pli = {VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO, NULL, 0, 2, sets, 0, NULL};
    if (vkCreatePipelineLayout(device, &pli, NULL, &gfx_layout) != VK_SUCCESS) return 0;
    /* the pipeline cache: the last run's, from the shader cache's folder (the driver checks it is its own) */
    snprintf(pipeline_cache_path, sizeof pipeline_cache_path, "%s/vulkan_%04x_%04x.pipelines", cache_dir(), limits_vendor, limits_device);
    void *initial = NULL;
    size_t initial_size = 0;
    FILE *f = fopen(pipeline_cache_path, "rb");
    if (f && driver_keeps() && load_all()) {   /* (an earlier version's, 400-1,200 MB: the driver has them all itself, and nothing of the list goes into ours any more) */
        fseek(f, 0, SEEK_END);
        long size = ftell(f);
        if (size > OLD_CACHE_MB << 20) {
            fclose(f);
            f = NULL;
            int gone = DeleteFileA(pipeline_cache_path);
            fprintf(stderr, "[vulkan] pipeline cache: an earlier version's (%.1f MB) is not needed any more, the driver keeps its own: %s\n", size / 1048576.0, gone ? "removed" : "not read");
        }
    }
    if (f) {
        fseek(f, 0, SEEK_END);
        long size = ftell(f);
        fseek(f, 0, SEEK_SET);
        if (size > 0 && (initial = malloc((size_t)size)) && fread(initial, 1, (size_t)size, f) == (size_t)size) initial_size = (size_t)size;
        fclose(f);
    }
    /* compute: set 0 - no vertex streams; storage buffers (u0-15) written */
    n = 0;
    b[n++] = (VkDescriptorSetLayoutBinding){SPIRV_BINDING_CBV(0), VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, 1, VK_SHADER_STAGE_COMPUTE_BIT, NULL};
    for (u32 k = 0; k < 18; k++)
        b[n++] = (VkDescriptorSetLayoutBinding){SPIRV_BINDING_SRV(k), VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER, 1, VK_SHADER_STAGE_COMPUTE_BIT, NULL};
    for (u32 k = 0; k < 32; k++)
        b[n++] = (VkDescriptorSetLayoutBinding){SPIRV_BINDING_SRV(64 + k), VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, 1, VK_SHADER_STAGE_COMPUTE_BIT, NULL};
    for (u32 k = 0; k < 32; k++)
        b[n++] = (VkDescriptorSetLayoutBinding){SPIRV_BINDING_SAMPLER(k), VK_DESCRIPTOR_TYPE_SAMPLER, 1, VK_SHADER_STAGE_COMPUTE_BIT, NULL};
    for (u32 k = 0; k < 16; k++)
        b[n++] = (VkDescriptorSetLayoutBinding){SPIRV_BINDING_UAV(k), VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, 1, VK_SHADER_STAGE_COMPUTE_BIT, NULL};
    lci.bindingCount = n;
    if (vkCreateDescriptorSetLayout(device, &lci, NULL, &cs_set_layout) != VK_SUCCESS) return 0;
    VkPipelineLayoutCreateInfo cli = {VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO, NULL, 0, 1, &cs_set_layout, 0, NULL};
    if (vkCreatePipelineLayout(device, &cli, NULL, &cs_layout) != VK_SUCCESS) return 0;

    VkPipelineCacheCreateInfo pcci = {VK_STRUCTURE_TYPE_PIPELINE_CACHE_CREATE_INFO, NULL, 0, initial_size, initial};
    if (vkCreatePipelineCache(device, &pcci, NULL, &pipeline_cache) != VK_SUCCESS) {
        pcci.initialDataSize = 0;
        if (vkCreatePipelineCache(device, &pcci, NULL, &pipeline_cache) != VK_SUCCESS) pipeline_cache = VK_NULL_HANDLE;
    }
    const char *why = NULL;
    if (initial_size) {
        /* (The driver says nothing when it does not take the file: it starts empty, and every pipeline is made again. Its header
         * names the card and the driver it is from - vkCreatePipelineCache checks the same - so the log can say why.) */
        why = pipeline_cache_not_ours(initial, initial_size);
        if (!why && !pcci.initialDataSize) why = "the driver returned an error for it";
        if (why)
            fprintf(stderr, "[vulkan] pipeline cache: %s (%.1f MB) refused: %s. Every pipeline is made again, this once\n", pipeline_cache_path,
                    initial_size / 1048576.0, why);
        else fprintf(stderr, "[vulkan] pipeline cache: %.1f MB from %s\n", initial_size / 1048576.0, pipeline_cache_path);
    }
    if (pipeline_cache && pcci.initialDataSize && !why) {   /* (one refused is no file: nothing in it can be read back) */
        u64 t0 = rt_clock_ns();
        pipeline_cache_kept = initial_size;
        pc_covered = pc_size_of(pipeline_cache);
        fprintf(stderr, "[vulkan] pipeline cache: %.1f MB in the driver (asked in %.1f ms)\n", pc_covered / 1048576.0, (rt_clock_ns() - t0) / 1e6);
    }
    free(initial);

    /* a raw buffer of zeros */
    VkBufferCreateInfo bci = {VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, NULL, 0, 256, VK_BUFFER_USAGE_UNIFORM_TEXEL_BUFFER_BIT | VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VERTEX_USAGE,
                              VK_SHARING_MODE_EXCLUSIVE, 0, NULL};
    if (vkCreateBuffer(device, &bci, NULL, &dummy_buffer) != VK_SUCCESS) return 0;
    VkMemoryRequirements mr;
    vkGetBufferMemoryRequirements(device, dummy_buffer, &mr);
    int type = memory_type(mr.memoryTypeBits, VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
    VkMemoryAllocateInfo mai = {VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, NULL, mr.size, (uint32_t)type};
    if (type < 0 || vkAllocateMemory(device, &mai, NULL, &dummy_buffer_mem.mem) != VK_SUCCESS) return 0;
    dummy_buffer_mem.chunk = -1;
    vkBindBufferMemory(device, dummy_buffer, dummy_buffer_mem.mem, 0);
    void *zeros;
    if (vkMapMemory(device, dummy_buffer_mem.mem, 0, VK_WHOLE_SIZE, 0, &zeros) != VK_SUCCESS) return 0;
    memset(zeros, 0, 256);
    vkUnmapMemory(device, dummy_buffer_mem.mem);
    VkBufferViewCreateInfo bvi = {VK_STRUCTURE_TYPE_BUFFER_VIEW_CREATE_INFO, NULL, 0, dummy_buffer, VK_FORMAT_R32_UINT, 0, 256};
    if (vkCreateBufferView(device, &bvi, NULL, &dummy_texels) != VK_SUCCESS) return 0;

    /* images of zeros: 1D, 2D (six layers, a cube too), 3D */
    static const VkImageType types[3] = {VK_IMAGE_TYPE_1D, VK_IMAGE_TYPE_2D, VK_IMAGE_TYPE_3D};
    VkImage *img = dummy_images;
    VkCommandBuffer c = cmd();
    for (int i = 0; i < 3; i++) {
        VkImageCreateInfo ici = {VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO, NULL, i == 1 ? VK_IMAGE_CREATE_CUBE_COMPATIBLE_BIT : 0, types[i],
                                 VK_FORMAT_R8G8B8A8_UNORM, {1, 1, 1}, 1, i == 1 ? 6u : 1u, VK_SAMPLE_COUNT_1_BIT, VK_IMAGE_TILING_OPTIMAL,
                                 VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT, VK_SHARING_MODE_EXCLUSIVE, 0, NULL, VK_IMAGE_LAYOUT_UNDEFINED};
        if (!(img[i] = make_image(&ici, &dummy_image_mem[i]))) return 0;
        image_layout(c, img[i], VK_IMAGE_ASPECT_COLOR_BIT, VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_GENERAL);
        VkClearColorValue zero;
        memset(&zero, 0, sizeof zero);
        VkImageSubresourceRange range = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, VK_REMAINING_ARRAY_LAYERS};
        vkCmdClearColorImage(c, img[i], VK_IMAGE_LAYOUT_GENERAL, &zero, 1, &range);
    }
    sync_all(c);
    dummy_views[TEX_1D] = make_view(img[0], VK_IMAGE_VIEW_TYPE_1D, VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, 1, 1, NULL);
    dummy_views[TEX_ARRAY_1D] = make_view(img[0], VK_IMAGE_VIEW_TYPE_1D_ARRAY, VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, 1, 1, NULL);
    dummy_views[TEX_2D] = make_view(img[1], VK_IMAGE_VIEW_TYPE_2D, VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, 1, 1, NULL);
    dummy_views[TEX_ARRAY_2D] = make_view(img[1], VK_IMAGE_VIEW_TYPE_2D_ARRAY, VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, 1, 6, NULL);
    dummy_views[TEX_CUBE] = make_view(img[1], VK_IMAGE_VIEW_TYPE_CUBE, VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, 1, 6, NULL);
    if (enabled.imageCubeArray)
        dummy_views[TEX_ARRAY_CUBE] = make_view(img[1], VK_IMAGE_VIEW_TYPE_CUBE_ARRAY, VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, 1, 6, NULL);
    dummy_views[TEX_3D] = make_view(img[2], VK_IMAGE_VIEW_TYPE_3D, VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, 1, 1, NULL);
    if (!dummy_views[TEX_2D]) return 0;

    /* Direct3D's default sampler: linear, clamped (and a comparing one: never) */
    VkSamplerCreateInfo sci = {VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO, NULL, 0, VK_FILTER_LINEAR, VK_FILTER_LINEAR, VK_SAMPLER_MIPMAP_MODE_LINEAR,
                               VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE, VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE, VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
                               0, VK_FALSE, 1, VK_FALSE, VK_COMPARE_OP_NEVER, 0, 1000, VK_BORDER_COLOR_FLOAT_TRANSPARENT_BLACK, VK_FALSE};
    if (vkCreateSampler(device, &sci, NULL, &default_sampler) != VK_SUCCESS) return 0;
    sci.compareEnable = VK_TRUE;
    if (vkCreateSampler(device, &sci, NULL, &default_compare) != VK_SUCCESS) return 0;
    return 1;
}

/* A start that failed after the instance was made, undone: what the device holds freed, the device, the
 * surface and the instance destroyed, so that the back end started in its place (gpu_backend.c: Direct3D 11)
 * does not share the card's memory and the window with a Vulkan device nothing draws with. Nothing was drawn
 * yet, and the makers and the warm threads are not started until the start is sure (its last step). NULL. */
static const GfxBackend *start_undo(void) {
    if (device) {
        vkDeviceWaitIdle(device);
        if (pool) vkDestroyCommandPool(device, pool, NULL);   /* (and the frames' command buffers with it) */
        if (gpu_time_pool) vkDestroyQueryPool(device, gpu_time_pool, NULL);
        gpu_time_pool = VK_NULL_HANDLE;
        if (ft_pool) vkDestroyQueryPool(device, ft_pool, NULL);
        ft_pool = VK_NULL_HANDLE;
        ft_calibrate = NULL;
        memset(ft_written, 0, sizeof ft_written); memset(ft_present, 0, sizeof ft_present); memset(ft_sum, 0, sizeof ft_sum);
#ifdef _WIN32
        ft_cal_qpc = 0;
#endif
        pool = VK_NULL_HANDLE;
        for (u32 i = 0; i < MAX_FRAMES; i++) {
            if (frames[i].done) vkDestroyFence(device, frames[i].done, NULL);
            if (frames[i].acquired) vkDestroySemaphore(device, frames[i].acquired, NULL);
        }
        memset(frames, 0, sizeof frames);
        frame_at = 0;
        frame_serial = 0;
        if (default_sampler) vkDestroySampler(device, default_sampler, NULL);
        if (default_compare) vkDestroySampler(device, default_compare, NULL);
        default_sampler = default_compare = VK_NULL_HANDLE;
        for (u32 i = 0; i < sizeof dummy_views / sizeof *dummy_views; i++)
            if (dummy_views[i]) vkDestroyImageView(device, dummy_views[i], NULL);
        memset(dummy_views, 0, sizeof dummy_views);
        for (u32 i = 0; i < 3; i++) {
            if (dummy_images[i]) vkDestroyImage(device, dummy_images[i], NULL);
            dummy_images[i] = VK_NULL_HANDLE;
            dev_free(&dummy_image_mem[i]);
        }
        if (dummy_texels) vkDestroyBufferView(device, dummy_texels, NULL);
        if (dummy_buffer) vkDestroyBuffer(device, dummy_buffer, NULL);
        if (dummy_buffer_mem.mem) vkFreeMemory(device, dummy_buffer_mem.mem, NULL);
        dummy_texels = VK_NULL_HANDLE;
        dummy_buffer = VK_NULL_HANDLE;
        memset(&dummy_buffer_mem, 0, sizeof dummy_buffer_mem);
        for (u32 i = 0; i < nchunks; i++) {
            vkFreeMemory(device, chunks[i].mem, NULL);
            free(chunks[i].free);
        }
        memset(chunks, 0, sizeof chunks);
        nchunks = 0;
        gfx_stat_card_bytes = 0;
        if (pipeline_cache) vkDestroyPipelineCache(device, pipeline_cache, NULL);
        if (cs_layout) vkDestroyPipelineLayout(device, cs_layout, NULL);
        if (gfx_layout) vkDestroyPipelineLayout(device, gfx_layout, NULL);
        if (cs_set_layout) vkDestroyDescriptorSetLayout(device, cs_set_layout, NULL);
        if (gfx_set_layout) vkDestroyDescriptorSetLayout(device, gfx_set_layout, NULL);
        pipeline_cache = VK_NULL_HANDLE;
        cs_layout = gfx_layout = VK_NULL_HANDLE;
        cs_set_layout = gfx_set_layout = VK_NULL_HANDLE;
        if (slabs) {   /* (the small uploads' slots: their views and blocks go with the device) */
            for (u32 fr = 0; fr < MAX_FRAMES; fr++)
                for (u32 c = 0; c < SLAB_CLASSES; c++)
                    for (u32 k = 0; k < SLAB_MAX_CHUNKS; k++) {
                        SlabChunk *ch = &slabs[fr][c].chunks[k];
                        for (u32 i = 0; ch->views && i < ch->nslots; i++)
                            if (ch->views[i]) vkDestroyBufferView(device, ch->views[i], NULL);
                        free(ch->views);
                        if (ch->b.buf) vkDestroyBuffer(device, ch->b.buf, NULL);
                        if (ch->b.mem) vkFreeMemory(device, ch->b.mem, NULL);
                    }
            free(slabs);
            slabs = NULL;
        }
        vkDestroyDevice(device, NULL);
        device = VK_NULL_HANDLE;
        queue = VK_NULL_HANDLE;
    }
    if (instance) {
        if (vk_surface && vkDestroySurfaceKHR) vkDestroySurfaceKHR(instance, vk_surface, NULL);
        vk_surface = VK_NULL_HANDLE;
        if (vkDestroyInstance) vkDestroyInstance(instance, NULL);
        instance = VK_NULL_HANDLE;
    }
    return NULL;
}

static int kind_rank(VkPhysicalDeviceType t) {
    switch (t) {
    case VK_PHYSICAL_DEVICE_TYPE_DISCRETE_GPU: return 4;
    case VK_PHYSICAL_DEVICE_TYPE_INTEGRATED_GPU: return 3;
    case VK_PHYSICAL_DEVICE_TYPE_VIRTUAL_GPU: return 2;
    case VK_PHYSICAL_DEVICE_TYPE_CPU: return 0;
    default: return 1;
    }
}

static int name_has(const char *hay, const char *needle) {
    for (; *hay; hay++) {
        size_t i = 0;
        while (needle[i] && hay[i] && (hay[i] | 32) == (needle[i] | 32)) i++;
        if (!needle[i]) return 1;
    }
    return 0;
}

static int has_ext(const VkExtensionProperties *e, uint32_t n, const char *name) {
    for (uint32_t i = 0; i < n; i++) if (!strcmp(e[i].extensionName, name)) return 1;
    return 0;
}

/* renderer = auto's trial (gpu_vk.h): vulkan_auto_trial2.txt in the shader cache's folder, holding the number of auto
 * starts in a row that did not reach their 600th frame ("strikes N"). Written before anything of Vulkan's is made
 * (a driver or a layer crashing in vkCreateInstance or vkCreateDevice counts too), put back as it was when the start
 * declines or fails (Direct3D 11 then draws, and that is no strike), taken away at the 600th frame shown. Two strikes:
 * auto takes Direct3D 11 until renderer = vulkan, which takes the file away, or a run of it reaches its 600th frame.
 * Prepare Shaders' windowless passes (vk_warm_only) are not counted: each left a strike until 0.6.4, so a player whose first
 * game closed early got Direct3D 11 from then on, and two passes in one preparation gave it to everybody. Nor is the
 * plugins' test start (tools/skyline.py, SSBU_SKYLINE_PROBE): it ends by itself after a few seconds, and two updates with no
 * game played between them gave Direct3D 11 the same way, with its 65,000 shaders to prepare (0.6.3 did it too).
 * Versions up to 0.6.4-rc.4 kept the count in vulkan_auto_trial.txt, wrong ones among it (a normal close counted too). So a
 * PC they gave Direct3D 11 to starts again from none, once: the first start counted here takes that file away. The launcher
 * and Prepare Shaders read the two files the same way (OpenSmash.Core/ShaderParts.cs, tools/shader_aot.py). Who chose
 * renderer = direct3d11 keeps it: nothing here is asked then. */
#define TRIAL_STRIKES 2
static char trial_path[1100], trial_old[1100];   /* (trial_old: the count of the versions up to 0.6.4-rc.4) */
static int trial_open, trial_before;   /* (a trial running; the strikes before it) */
static void trial_path_make(void) {
    snprintf(trial_path, sizeof trial_path, "%s/vulkan_auto_trial2.txt", cache_dir());
    snprintf(trial_old, sizeof trial_old, "%s/vulkan_auto_trial.txt", cache_dir());
}
static void trial_forget(void) { DeleteFileA(trial_path); DeleteFileA(trial_old); }
static int trial_count(const char *path) {   /* (-1: no such file) */
    FILE *f = fopen(path, "r");
    int n = 0;
    if (!f) return -1;
    if (fscanf(f, "strikes %d", &n) != 1 || n < 1) n = 1;   /* (an older or broken file: one) */
    fclose(f);
    return n;
}
static int trial_read(void) {
    int n = trial_count(trial_path);
    return n > 0 ? n : 0;
}
static int trial_write(int strikes) {
    FILE *f = fopen(trial_path, "w");
    if (!f) return 0;
    fprintf(f, "strikes %d\n"
               "renderer = auto started the Vulkan renderer this many times in a row without it showing 600 frames (a crash,\n"
               "or the game closed early). At %d, auto starts Direct3D 11 instead; renderer = vulkan (display.ini or the\n"
               "settings menu) tries Vulkan again. The file goes when Vulkan shows its 600th frame.\n", strikes, TRIAL_STRIKES);
    if (fclose(f)) return 0;
    DeleteFileA(trial_old);
    return 1;
}
static void trial_passed(void) {   /* (vk_present_, at the 600th frame shown) */
    if (!trial_open) return;
    trial_open = 0;
    trial_forget();
}
static void trial_undo(void) {   /* (the start declined or failed: no strike) */
    if (!trial_open) return;
    trial_open = 0;
    if (trial_before) trial_write(trial_before);
    else trial_forget();
}
/* (vk_warm_gate) While the loading stands still at the driver there is no strike: whoever ends the game then, by force too, has seen one call
 * that did not come back, and two such starts gave Direct3D 11 for good. It is there again as soon as the loading or the game goes on. */
static SRWLOCK trial_lock = SRWLOCK_INIT;
static int trial_shut;   /* (under the lock: the player has closed the game, whose gate may still go on while the pipelines are saved: no strike is put back) */
static void trial_lift(int on) {
    static int lifted;
    AcquireSRWLockExclusive(&trial_lock);
    if (on && trial_open && !trial_shut) { trial_undo(); lifted = 1; }
    else if (!on && lifted) { lifted = 0; if (!trial_shut) trial_open = trial_write(trial_before + 1); }
    ReleaseSRWLockExclusive(&trial_lock);
}
/* The player closed the game: the window's X, the menu's Quit, the launcher (vk_closing; linux/window.c). Before the first
 * frame there was only the shader loading to see: no word against Vulkan, so no strike - two of them and auto would draw
 * with Direct3D 11 (DXVK on Linux) from then on, whose shaders are not prepared. Nor is it one while the game draws (a
 * second's frames shown, the last of them less than two seconds ago): somebody who opened the game and closed it at once,
 * twice, played every later match that way, stopping for each new shader (on Windows until 0.6.4-rc.4). A game that shows
 * nothing any more, a crash and a killed one count as before. (<= !vk_gated: none yet, or the first one, which is counted before
 * vk_warm_gate waits; a close at "Shaders N%" was a strike until 0.6.4-rc.4, and two on a slow PC gave Direct3D 11.) */
static void trial_closed(void) {
    AcquireSRWLockExclusive(&trial_lock);
    trial_shut = 1;
    if (gfx_stat_presented <= !vk_gated || (gfx_stat_presented >= 60 && rt_clock_ns() - shown_last < 2000000000ull)) trial_undo();
    ReleaseSRWLockExclusive(&trial_lock);
}

#ifndef _WIN32
void vk_window_closed(void) {   /* (linux/window.c) */
    trial_closed();
    if (gfx_backend.closing == vk_closing) gfx_closing();   /* (as gpu_window.c's WM_CLOSE: the pipelines saved, and no warm start that seems to have died) */
}
static void exit_now(int code, void *unused) {
    (void)unused;
    prep_child_stop();
    fflush(NULL);
    _exit(code);
}
#endif
static const GfxBackend *start_backend(char *why, size_t size, int automatic);

const GfxBackend *vk_backend_start(char *why, size_t size, int automatic) {
    trial_path_make();
    if (!automatic) trial_forget();   /* (asked for by name: auto tries it again after this) */
    else {
        trial_before = trial_read();
        if (trial_before >= TRIAL_STRIKES) {
            snprintf(why, size, "the Vulkan renderer stopped before showing its first 600 frames the last %d times (%s; a crash, or the game "
                     "closed early): Direct3D 11. Settings > Display > Renderer = vulkan tries Vulkan again", trial_before, trial_path);
            return NULL;
        }
        if (trial_count(trial_path) < 0 && trial_count(trial_old) >= TRIAL_STRIKES)
            fprintf(stderr, "[vulkan] renderer = auto: an earlier version gave Vulkan up on this PC, and it counted starts that had not failed: its count is set to zero, Vulkan is tried again\n");
        if (vk_warm_only() || getenv("SSBU_SKYLINE_PROBE")) {}   /* (Prepare Shaders' pass, the plugins' test: no start that failed) */
        else if (trial_write(trial_before + 1)) trial_open = 1;
        else fprintf(stderr, "[vulkan] renderer = auto: %s could not be written: a crash of the Vulkan renderer will not be noticed next time\n", trial_path);
    }
    const GfxBackend *b = start_backend(why, size, automatic);
#ifndef _WIN32   /* (for tools/shader_aot.py dxvk_draws and the launcher: DXVK's shaders are the ones to prepare) */
    if (!vk_warm_only()) {
        char failed[1200];
        snprintf(failed, sizeof failed, "%s/vulkan_failed.txt", cache_dir());
        if (b) remove(failed);
        else {
            FILE *f = fopen(failed, "wb");
            if (f) { fprintf(f, "%s\n", why); fclose(f); }
        }
    }
#endif
    if (!b) {
        trial_undo();
        start_undo();   /* (whatever return left something: the device, the surface on the window Direct3D 11 now draws in, the instance) */
    }
    return b;
}

static const GfxBackend *start_backend(char *why, size_t size, int automatic) {
    nv_cache_vulkan_setup(cache_dir());   /* (NVIDIA's driver cache in the game's folder: before the driver loads, gpu_nvcache.c) */
    PFN_vkGetInstanceProcAddr gipa = (PFN_vkGetInstanceProcAddr)vk_loader(why, size);
    if (!gipa) return NULL;
    InitializeCriticalSection(&lock);
    window = (HWND)gfx_window_open();
    if (!window) { snprintf(why, size, "the game's window could not be made"); return NULL; }
#ifdef _WIN32
    /* (as Direct3D's start does, gpu_d3d11.c WARM_GAME: Prepare Shaders (tools/shader_aot.py) pauses its compile while a
     * game holds this. The Vulkan start never made it, so with Vulkan drawing - the default - the compile went on at
     * full pace on every core through the player's matches. Kept for the process's life. SSBU_VK_GAME_MUTEX=0: as before.
     * Not the warm-only pass: it is no game, and ends when one starts.) */
    { const char *off = getenv("SSBU_VK_GAME_MUTEX"); if (!(off && *off == '0') && !vk_warm_only()) CreateMutexA(NULL, FALSE, GAME_RUNNING); }
#else
    if (!vk_warm_only()) game_lock_hold();   /* (the same for Linux) */
#endif
    vkCreateInstance_ = (PFN_vkCreateInstance)gipa(NULL, "vkCreateInstance");
    if (!vkCreateInstance_) { snprintf(why, size, "the Vulkan loader lacks vkCreateInstance"); return NULL; }
#ifdef _WIN32
    const char *iext[] = {VK_KHR_SURFACE_EXTENSION_NAME, VK_KHR_WIN32_SURFACE_EXTENSION_NAME};
#else
    const char *iext[2] = {VK_KHR_SURFACE_EXTENSION_NAME, NULL};
    if (!rt_vulkan_surface_ext(&iext[1])) { snprintf(why, size, "SDL names no Vulkan surface extension"); return NULL; }
#endif
    VkApplicationInfo app = {VK_STRUCTURE_TYPE_APPLICATION_INFO, NULL, "OpenSmash", 1, "OpenSmash runtime", 1, VK_API_VERSION_1_1};
    VkInstanceCreateInfo ici = {VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO, NULL, 0, &app, 0, NULL, 2, iext};
    VkResult r = vkCreateInstance_(&ici, NULL, &instance);
    if (r != VK_SUCCESS) { snprintf(why, size, "vkCreateInstance failed (%d)", (int)r); return NULL; }
#define LOAD_I(name) vk##name = (PFN_vk##name)gipa(instance, "vk" #name);
    VK_INSTANCE_FUNCS(LOAD_I)
#undef LOAD_I
#ifdef _WIN32
    VkWin32SurfaceCreateInfoKHR wci = {VK_STRUCTURE_TYPE_WIN32_SURFACE_CREATE_INFO_KHR, NULL, 0, GetModuleHandleW(NULL), window};
    if (!vkCreateWin32SurfaceKHR || vkCreateWin32SurfaceKHR(instance, &wci, NULL, &vk_surface) != VK_SUCCESS) {
        snprintf(why, size, "no Vulkan surface on the game's window");
        return start_undo();
    }
#else
    if (!rt_vulkan_surface((void *)instance, &vk_surface)) { snprintf(why, size, "no Vulkan surface on the game's window"); return start_undo(); }
#endif

    /* the card: display.ini's gpu, else the fastest kind */
    VkPhysicalDevice devs[16];
    uint32_t ndev = 16;
    if (vkEnumeratePhysicalDevices(instance, &ndev, devs) < 0 || !ndev) { snprintf(why, size, "Vulkan lists no graphics card"); return start_undo(); }
    const char *want = display_gpu();
    int any = !want || !*want || !_stricmp(want, "auto") || !_stricmp(want, "warp"), best = -1, rank = -1, named = -1;
    for (uint32_t i = 0; i < ndev; i++) {
        VkPhysicalDeviceProperties p;
        vkGetPhysicalDeviceProperties(devs[i], &p);
        if (kind_rank(p.deviceType) > rank) { rank = kind_rank(p.deviceType); best = (int)i; }
        if (!any && named < 0 && p.deviceType != VK_PHYSICAL_DEVICE_TYPE_CPU && name_has(p.deviceName, want)) named = (int)i;
    }
    physical = devs[named >= 0 ? named : best];
    VkPhysicalDeviceProperties props;
    vkGetPhysicalDeviceProperties(physical, &props);
    snprintf(card, sizeof card, "%s", props.deviceName);
    /* (auto: Vulkan on AMD's, NVIDIA's and Intel's cards - gpu_backend.c asked Direct3D 11's choice of card first; this is Vulkan's;
     * SSBU_VK_AUTO_VENDOR=<hex PCI vendor> names another, to test auto elsewhere) */
    unsigned auto_vendor = getenv("SSBU_VK_AUTO_VENDOR") ? (unsigned)strtoul(getenv("SSBU_VK_AUTO_VENDOR"), NULL, 16) : 0x1002;
    if (automatic && props.vendorID != auto_vendor && props.vendorID != 0x10de && props.vendorID != 0x8086) {
        snprintf(why, size, "%s is not an AMD, NVIDIA or Intel card, Direct3D 11 is the default for it (renderer = vulkan to draw with Vulkan)", card);
        return start_undo();
    }
    /* (a device lost on this card under auto before, with this driver: Direct3D 11 - lost_note) */
    snprintf(lost_path, sizeof lost_path, "%s/vulkan_%04x_%04x.lost", cache_dir(), props.vendorID, props.deviceID);
    lost_driver = props.driverVersion;
    lost_auto = automatic;
    lost_t0 = rt_clock_ns();
#ifdef _WIN32
    {   const char *t = getenv("SSBU_VK_LOST_KEEPS");
        lost_keeps = !(t && *t == '0');
        lost_intel = props.vendorID == 0x8086 || (t && *t == '2'); }   /* (2, a test: this card taken for an Intel one) */
#endif
    if (GetFileAttributesA(lost_path) != INVALID_FILE_ATTRIBUTES) {
        unsigned was = 0;
        char note[400] = "";
        FILE *lf = fopen(lost_path, "rb");
        if (lf) { note[fread(note, 1, sizeof note - 1, lf)] = 0; fclose(lf); if (sscanf(note, "driver %u", &was) != 1) was = 0; }
        if (!automatic) {
            fprintf(stderr, "[vulkan] renderer = vulkan: %s taken away (Vulkan lost its device on this card before; asked for by name, it is tried again)\n", lost_path);
            DeleteFileA(lost_path);
        } else if (was != props.driverVersion) {   /* (a new driver; or a file cut short or unreadable: no driver, tried again) */
            fprintf(stderr, "[vulkan] renderer = auto: %s lost its device with another driver (%u, now %u): Vulkan is tried again\n", card, was, props.driverVersion);
            DeleteFileA(lost_path);
        } else if (lost_keeps && strstr(note, "VK_ERROR_DEVICE_LOST")) {   /* (a file of before 0.6.4 too: back from Direct3D 11) */
            const char *e = strstr(note, "\nearly "), *m = strstr(note, "\ntimes ");
            if (e) sscanf(e, "\nearly %u", &lost_early);
            lost_times = 1;   /* (an older file: written at the first loss, and Direct3D 11 since) */
            if (m) sscanf(m, "\ntimes %u", &lost_times);
            fprintf(stderr, "[vulkan] renderer = auto: %s lost its device before (%u times with this driver, %u in a row soon after a start): Vulkan all the same\n", card, lost_times, lost_early);
        } else {
            snprintf(why, size, "Vulkan lost its device on %s with this driver before: Direct3D 11. Esc > Settings > Display > "
                     "Renderer = vulkan, a new driver, or deleting %s tries Vulkan again", card, lost_path);
            lost_auto = 0;
            return start_undo();
        }
    }
    if (props.apiVersion < VK_API_VERSION_1_1) { snprintf(why, size, "%s has Vulkan %u.%u: 1.1 is needed", card, VK_API_VERSION_MAJOR(props.apiVersion), VK_API_VERSION_MINOR(props.apiVersion)); return start_undo(); }
    vkGetPhysicalDeviceMemoryProperties(physical, &memory_props);

    /* a queue that draws and shows pictures in the window */
    VkQueueFamilyProperties fams[32];
    uint32_t nfam = 32;
    vkGetPhysicalDeviceQueueFamilyProperties(physical, &nfam, fams);
    int family = -1;
    for (uint32_t i = 0; i < nfam && family < 0; i++) {
        VkBool32 shows = VK_FALSE;
        if ((fams[i].queueFlags & VK_QUEUE_GRAPHICS_BIT) && (fams[i].queueFlags & VK_QUEUE_COMPUTE_BIT) &&
            vkGetPhysicalDeviceSurfaceSupportKHR(physical, i, vk_surface, &shows) == VK_SUCCESS && shows)
            family = (int)i;
    }
    if (family < 0) { snprintf(why, size, "%s: no queue that draws and shows pictures in the game's window", card); return start_undo(); }
    queue_family = (uint32_t)family;

    /* the device: swap chains, and float controls for the shaders (gpu_spirv.h) when it has them */
    VkExtensionProperties dext[512];
    uint32_t ndext = 512;
    vkEnumerateDeviceExtensionProperties(physical, NULL, &ndext, dext);
    if (!has_ext(dext, ndext, VK_KHR_SWAPCHAIN_EXTENSION_NAME)) { snprintf(why, size, "%s: no swap chains", card); return start_undo(); }
    /* draws go into dynamic renderings (VK_KHR_dynamic_rendering: core in Vulkan 1.3; drivers of
     * Vulkan 1.1 cards have it too, as an extension) */
    /* (and the draw parameters: vkd3d-shader's SPIR-V reads BaseVertex and BaseInstance - Vulkan 1.1's feature,
     * which a device must be given to use them) */
    VkPhysicalDeviceShaderDrawParametersFeatures drawp = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SHADER_DRAW_PARAMETERS_FEATURES};
    VkPhysicalDeviceDynamicRenderingFeaturesKHR dynamic = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DYNAMIC_RENDERING_FEATURES_KHR, &drawp};
    /* (what the driver knows of a lost device: lost_report) */
    VkPhysicalDeviceFaultFeaturesEXT fault = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FAULT_FEATURES_EXT};
    const char *fault_env = getenv("SSBU_VK_FAULT");
    if (has_ext(dext, ndext, VK_EXT_DEVICE_FAULT_EXTENSION_NAME) && !(fault_env && *fault_env == '0')) drawp.pNext = &fault;
    VkPhysicalDeviceFeatures2 f2 = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, &dynamic};
    if (vkGetPhysicalDeviceFeatures2) vkGetPhysicalDeviceFeatures2(physical, &f2);
    if (!has_ext(dext, ndext, VK_KHR_DYNAMIC_RENDERING_EXTENSION_NAME) || !dynamic.dynamicRendering) {
        snprintf(why, size, "%s: no dynamic rendering (VK_KHR_dynamic_rendering), which the Vulkan renderer draws with", card);
        return start_undo();
    }
    if (!spirv_available()) {
        char g[300] = "";
        spirv_have_glslang(g, sizeof g);
        snprintf(why, size, "no shader translator for Vulkan: %s (and no vkd3d-shader in this build)", g);
        return start_undo();
    }
    const char *want_ext[13] = {VK_KHR_SWAPCHAIN_EXTENSION_NAME, VK_KHR_DYNAMIC_RENDERING_EXTENSION_NAME};
    uint32_t nwant = 2, timestamp_bits = 0;
    if (has_ext(dext, ndext, VK_KHR_DEPTH_STENCIL_RESOLVE_EXTENSION_NAME)) want_ext[nwant++] = VK_KHR_DEPTH_STENCIL_RESOLVE_EXTENSION_NAME;
    if (has_ext(dext, ndext, VK_KHR_CREATE_RENDERPASS_2_EXTENSION_NAME)) want_ext[nwant++] = VK_KHR_CREATE_RENDERPASS_2_EXTENSION_NAME;
    if ((have_mirror_clamp = has_ext(dext, ndext, VK_KHR_SAMPLER_MIRROR_CLAMP_TO_EDGE_EXTENSION_NAME)) != 0)
        want_ext[nwant++] = VK_KHR_SAMPLER_MIRROR_CLAMP_TO_EDGE_EXTENSION_NAME;
    int float_controls = has_ext(dext, ndext, "VK_KHR_shader_float_controls");
    if (float_controls) want_ext[nwant++] = "VK_KHR_shader_float_controls";
    /* (the GPU's time per frame: its end on the CPU's clock, ft_end_qpc) */
    timestamp_bits = fams[queue_family].timestampValidBits;
    const char *calibrated = NULL;
#ifdef _WIN32
    if (gpu_timestamps_on() && timestamp_bits) {
        if (has_ext(dext, ndext, VK_EXT_CALIBRATED_TIMESTAMPS_EXTENSION_NAME)) calibrated = VK_EXT_CALIBRATED_TIMESTAMPS_EXTENSION_NAME;
        else if (has_ext(dext, ndext, "VK_KHR_calibrated_timestamps")) calibrated = "VK_KHR_calibrated_timestamps";
    }
#endif
    if (calibrated) want_ext[nwant++] = calibrated;
    if (fault.deviceFault) want_ext[nwant++] = VK_EXT_DEVICE_FAULT_EXTENSION_NAME;
    VkPhysicalDeviceFeatures have, enable;
    vkGetPhysicalDeviceFeatures(physical, &have);
    memset(&enable, 0, sizeof enable);
    enable.robustBufferAccess = have.robustBufferAccess;   /* (raw buffers read past their end read zeros, as in Direct3D) */
    enable.fillModeNonSolid = have.fillModeNonSolid;
    enable.geometryShader = have.geometryShader;           /* (topologies with adjacency need it) */
    enable.independentBlend = have.independentBlend;
    enable.dualSrcBlend = have.dualSrcBlend;
    enable.depthClamp = have.depthClamp;
    enable.samplerAnisotropy = have.samplerAnisotropy;
    enable.shaderImageGatherExtended = have.shaderImageGatherExtended;   /* (gathers with offsets: the SPIR-V declares it) */
    enable.textureCompressionBC = have.textureCompressionBC;
    enable.fragmentStoresAndAtomics = have.fragmentStoresAndAtomics;
    enable.vertexPipelineStoresAndAtomics = have.vertexPipelineStoresAndAtomics;
    enable.imageCubeArray = have.imageCubeArray;
    enable.shaderClipDistance = have.shaderClipDistance;
    float priority = 1.0f;
    VkDeviceQueueCreateInfo qci = {VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO, NULL, 0, queue_family, 1, &priority};
    enabled = enable;
    VkPhysicalDeviceShaderDrawParametersFeatures drawp_on = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SHADER_DRAW_PARAMETERS_FEATURES, NULL, VK_TRUE};
    VkPhysicalDeviceDynamicRenderingFeaturesKHR dynamic_on = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DYNAMIC_RENDERING_FEATURES_KHR,
                                                              drawp.shaderDrawParameters ? &drawp_on : NULL, VK_TRUE};
#ifdef __linux__
    VkPhysicalDeviceVertexInputDynamicStateFeaturesEXT vid = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VERTEX_INPUT_DYNAMIC_STATE_FEATURES_EXT};
    VkPhysicalDeviceLegacyVertexAttributesFeaturesEXT lva = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_LEGACY_VERTEX_ATTRIBUTES_FEATURES_EXT, &vid};
    VkPhysicalDeviceExtendedDynamicStateFeaturesEXT eds = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTENDED_DYNAMIC_STATE_FEATURES_EXT, &lva};   /* (vkCmdBindVertexBuffers2EXT) */
    char nv_driver[64];
    const char *by_hand = getenv("SSBU_VK_VERTEX_INPUT");
    int by_itself = !(by_hand && *by_hand), new_enough = nvidia_driver(nv_driver, sizeof nv_driver) >= VERTEX_INPUT_DRIVER;
    if (by_itself) shader_set_vertex_input(props.vendorID == 0x10de && new_enough);
    if (shader_vertex_input() && !glslang_for(SHADER_VERTEX)) {   /* (only glslang's SPIR-V is turned to it, gpu_spirv.c: vkd3d-shader's fetches) */
        shader_set_vertex_input(0);   /* (nothing said to the preparations to come: the card is not why) */
        fprintf(stderr, "[vulkan] vkd3d-shader makes the vertex programs: they fetch the vertices\n");
    }
    if (shader_vertex_input()) {
        VkPhysicalDeviceFeatures2 q = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, &eds};
        int all = has_ext(dext, ndext, "VK_EXT_vertex_input_dynamic_state") && has_ext(dext, ndext, "VK_EXT_legacy_vertex_attributes") &&
                  has_ext(dext, ndext, "VK_EXT_extended_dynamic_state") && vkGetPhysicalDeviceFeatures2;
        if (all) vkGetPhysicalDeviceFeatures2(physical, &q);
        vertex_input = all && props.vendorID == 0x10de && vid.vertexInputDynamicState && lva.legacyVertexAttributes && eds.extendedDynamicState && props.limits.maxVertexInputBindings >= 32 &&
                       props.limits.maxVertexInputAttributes >= 32 && vertex_formats_all();
        shader_set_vertex_input(vertex_input);
        if (by_itself) vertex_input_refused(!vertex_input, nv_driver);
        fprintf(stderr, "[vulkan] %s\n", vertex_input ? "the card fetches the vertices" : "not on this card: the programs fetch the vertices");
        if (vertex_input) {
            want_ext[nwant++] = "VK_EXT_vertex_input_dynamic_state";
            want_ext[nwant++] = "VK_EXT_legacy_vertex_attributes";
            want_ext[nwant++] = "VK_EXT_extended_dynamic_state";
            vid.pNext = dynamic_on.pNext;
            dynamic_on.pNext = &eds;
        }
    }
#endif
    VkPhysicalDeviceFaultFeaturesEXT fault_on = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FAULT_FEATURES_EXT, &dynamic_on, VK_TRUE, VK_FALSE};
    VkDeviceCreateInfo dci = {VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO, fault.deviceFault ? (const void *)&fault_on : &dynamic_on, 0, 1, &qci, 0, NULL,
                              nwant, want_ext, &enable};
    if ((r = vkCreateDevice(physical, &dci, NULL, &device)) != VK_SUCCESS) { snprintf(why, size, "%s: vkCreateDevice failed (%d)", card, (int)r); return start_undo(); }
#define LOAD_D(name) vk##name = (PFN_vk##name)vkGetDeviceProcAddr(device, "vk" #name);
    VK_DEVICE_FUNCS(LOAD_D)
#ifdef __linux__
    LOAD_D(CmdSetVertexInputEXT)
    LOAD_D(CmdBindVertexBuffers2EXT)
#endif
#undef LOAD_D
    vk_fault_info = fault.deviceFault ? (PFN_vkGetDeviceFaultInfoEXT)vkGetDeviceProcAddr(device, "vkGetDeviceFaultInfoEXT") : NULL;
#ifdef _WIN32
    if (calibrated) {   /* (the GPU's time per frame: the performance counter's domain, if the driver can put its clock on it) */
        int ext = calibrated[3] == 'E';
        PFN_vkGetPhysicalDeviceCalibrateableTimeDomainsEXT domains = (PFN_vkGetPhysicalDeviceCalibrateableTimeDomainsEXT)gipa(instance,
            ext ? "vkGetPhysicalDeviceCalibrateableTimeDomainsEXT" : "vkGetPhysicalDeviceCalibrateableTimeDomainsKHR");
        VkTimeDomainEXT dom[8];
        uint32_t ndom = 8;
        int dev_dom = 0, qpc_dom = 0;
        if (domains && domains(physical, &ndom, dom) >= VK_SUCCESS)
            for (uint32_t i = 0; i < ndom && i < 8; i++) { dev_dom |= dom[i] == VK_TIME_DOMAIN_DEVICE_EXT; qpc_dom |= dom[i] == VK_TIME_DOMAIN_QUERY_PERFORMANCE_COUNTER_EXT; }
        if (dev_dom && qpc_dom)
            ft_calibrate = (PFN_vkGetCalibratedTimestampsEXT)vkGetDeviceProcAddr(device, ext ? "vkGetCalibratedTimestampsEXT" : "vkGetCalibratedTimestampsKHR");
    }
#endif
    if (!vkCmdBeginRenderingKHR || !vkCmdEndRenderingKHR) { snprintf(why, size, "%s: the driver lacks vkCmdBeginRenderingKHR", card); return start_undo(); }
    vkGetDeviceQueue(device, queue_family, 0, &queue);
    limits = props.limits;
    limits_vendor = props.vendorID;
    limits_device = props.deviceID;
    arc_out_set(limits_vendor, limits_device);
    /* AMD: Direct3D's f32tof16 written out in the SPIR-V (glslang's PackHalf2x16 gave NaNs there: stages black, #353),
     * under SPIR-V names of its own; SSBU_EXACT_F16=0 / 1 decides for any card. Said to the shader preparation this
     * start may run (shader_aot.py's shaderaot reads the same variable), so it makes the files this start reads. */
    shader_set_exact_f16(limits_vendor == 0x1002);
    if (shader_exact_f16() && use_glslang()) {
#ifdef _WIN32
        SetEnvironmentVariableA("SSBU_EXACT_F16", "1");   /* (Linux: prep_run says it) */
#endif
        fprintf(stderr, "[vulkan] f32tof16 written out exactly in the shaders (#353), their SPIR-V under g%u names\n", spv_version());
    }
    limits_integrated = props.deviceType == VK_PHYSICAL_DEVICE_TYPE_INTEGRATED_GPU;
    texel_align = limits.minTexelBufferOffsetAlignment > 16 ? limits.minTexelBufferOffsetAlignment : 16;
    ubo_align = limits.minUniformBufferOffsetAlignment > 16 ? limits.minUniformBufferOffsetAlignment : 16;
    ssbo_align = limits.minStorageBufferOffsetAlignment > 16 ? limits.minStorageBufferOffsetAlignment : 16;
    granularity = limits.bufferImageGranularity > 256 ? limits.bufferImageGranularity : 256;

    /* frames: as many in flight as display.ini's latency, two at least - with one the CPU waits for the GPU every frame
     * (it records the next frame only once the last is drawn, and the GPU waits for that recording): a player's RTX 2070
     * SUPER fought at 17-43 fps with latency = 1. latency = 1 still means the least delay through low_latency's pacing,
     * which starts each frame as late as it can. */
    nframes = (u32)display_latency();
    if (nframes < 2) {
        fprintf(stderr, "[vulkan] latency = %u in display.ini: 2 frames in flight (with 1 the CPU and the GPU would wait for each other every frame)\n", nframes);
        nframes = 2;
    }
    if (nframes > GPU_FRAMES) nframes = GPU_FRAMES;
    VkCommandPoolCreateInfo pci = {VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO, NULL, VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT, queue_family};
    if (vkCreateCommandPool(device, &pci, NULL, &pool) != VK_SUCCESS) { snprintf(why, size, "%s: no command pool", card); return start_undo(); }
    for (u32 i = 0; i < MAX_FRAMES; i++) {
        VkCommandBufferAllocateInfo cai = {VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, NULL, pool, VK_COMMAND_BUFFER_LEVEL_PRIMARY, 1};
        VkFenceCreateInfo fci = {VK_STRUCTURE_TYPE_FENCE_CREATE_INFO, NULL, 0};
        VkSemaphoreCreateInfo sem = {VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO, NULL, 0};
        if (vkAllocateCommandBuffers(device, &cai, &frames[i].cmd) != VK_SUCCESS || vkCreateFence(device, &fci, NULL, &frames[i].done) != VK_SUCCESS ||
            vkCreateSemaphore(device, &sem, NULL, &frames[i].acquired) != VK_SUCCESS) {
            snprintf(why, size, "%s: cannot make the frames' command buffers", card);
            return start_undo();
        }
    }
    if (gpu_timestamps_on() && timestamp_bits && limits.timestampPeriod > 0) {   /* (the GPU's time per frame, ft_begin) */
        VkQueryPoolCreateInfo qi = {VK_STRUCTURE_TYPE_QUERY_POOL_CREATE_INFO, NULL, 0, VK_QUERY_TYPE_TIMESTAMP, MAX_FRAMES * 2, 0};
        if (vkCreateQueryPool(device, &qi, NULL, &ft_pool) != VK_SUCCESS) ft_pool = VK_NULL_HANDLE;
        ft_period = limits.timestampPeriod;
        ft_bits = timestamp_bits;
        ft_mask = timestamp_bits >= 64 ? ~0ull : (1ull << timestamp_bits) - 1;
        fprintf(stderr, "[vulkan] GPU time per frame: %s (%.2f ns a tick, %u bits)%s\n", ft_pool ? "timestamps on" : "no query pool", ft_period,
                timestamp_bits, ft_calibrate ? ", its end on the performance counter's clock" : ", its end not on the CPU's clock");
    }
    if (gpu_time_ms != 0 && getenv("SSBU_VK_GPU_TIME") && limits.timestampPeriod > 0) {
        VkQueryPoolCreateInfo qi = {VK_STRUCTURE_TYPE_QUERY_POOL_CREATE_INFO, NULL, 0, VK_QUERY_TYPE_TIMESTAMP, MAX_FRAMES * GPU_QS, 0};
        if (vkCreateQueryPool(device, &qi, NULL, &gpu_time_pool) != VK_SUCCESS) gpu_time_pool = VK_NULL_HANDLE;
        gpu_time_period = limits.timestampPeriod;
        if (gpu_time_pool) fprintf(stderr, "[gputime] GPU timestamps on (SSBU_VK_GPU_TIME): %.2f ns a tick\n", gpu_time_period);
    }

    if (!draw_objects()) { snprintf(why, size, "%s: cannot make the drawing's descriptor layouts or stand-in resources", card); return start_undo(); }

    /* present modes: immediate is what vrr needs (tearing) */
    VkPresentModeKHR modes[16];
    uint32_t nmodes = 16;
    vkGetPhysicalDeviceSurfacePresentModesKHR(physical, vk_surface, &nmodes, modes);
    for (uint32_t i = 0; i < nmodes; i++) {
        have_immediate |= modes[i] == VK_PRESENT_MODE_IMMEDIATE_KHR;
        have_mailbox |= modes[i] == VK_PRESENT_MODE_MAILBOX_KHR;
    }
    display_set_tearing(have_immediate);
    VkSurfaceFormatKHR sf[64];
    uint32_t nsf = 64;
    vkGetPhysicalDeviceSurfaceFormatsKHR(physical, vk_surface, &nsf, sf);
    int bgra = 0;
    for (uint32_t i = 0; i < nsf; i++) bgra |= sf[i].format == VK_FORMAT_B8G8R8A8_UNORM;
    swap_format = bgra || !nsf ? VK_FORMAT_B8G8R8A8_UNORM : sf[0].format;
    render_scale = scale_wanted();
    char driver[48];   /* (NVIDIA's own numbering, 10 bits then 8: 610.88; the others' as Vulkan's) */
    if (props.vendorID == 0x10de) snprintf(driver, sizeof driver, "%u.%02u", props.driverVersion >> 22, (props.driverVersion >> 14) & 0xff);
#ifdef _WIN32
    else if (props.vendorID == 0x8086) snprintf(driver, sizeof driver, "%u.%u", props.driverVersion >> 14, props.driverVersion & 0x3fff);   /* (Intel's on Windows: 18.14 bits, 101.7095) */
#endif
    else snprintf(driver, sizeof driver, "%u.%u.%u", VK_API_VERSION_MAJOR(props.driverVersion), VK_API_VERSION_MINOR(props.driverVersion),
                  VK_API_VERSION_PATCH(props.driverVersion));
    fprintf(stderr, "[vulkan] drawing with %s (Vulkan %u.%u.%u, driver %s, %#x)%s: %u frames in flight, render scale %.3g, present modes%s%s\n",
            card, VK_API_VERSION_MAJOR(props.apiVersion), VK_API_VERSION_MINOR(props.apiVersion), VK_API_VERSION_PATCH(props.apiVersion),
            driver, props.driverVersion, float_controls ? ", float controls" : "", nframes, render_scale, have_immediate ? " immediate" : "",
            have_mailbox ? " mailbox" : "");
    rt_crash_module_hook = warm_crash_note;   /* (a driver crash: the warm start's marker, or lost_note outside it) */
#ifndef _WIN32
    static int registered;   /* (as gpu_d3d11.c's exit_now: no destructors under the driver's running threads) */
    if (!registered++) on_exit(exit_now, NULL);
#endif
    makers_start();
    warm_start();
    leftovers_start();
    if (limits_vendor == 0x10de) nv_cache_check(1);
#ifndef _WIN32
    if (vk_warm_only()) vk_warm_only_run();   /* (here, not at the first present: the game's own start took a core and five seconds for nothing) */
#endif
    return &VULKAN;
}

/* (gpu_menu.c's software keyboard, on the game's thread while it waits: gpu_backend.c) the last frame
 * once more, so the overlay and the menu over it keep being drawn; as Direct3D 11's d3d11_present_again. */
int vk_present_again(void) {
    if (!vk_presented_once) return 0;
    vk_present(vk_last_guest, 0, 0);
    return 1;
}

#else   /* (macOS, and a build without the Vulkan headers) */

#include "gpu_backend.h"   /* (ShaderPrep) */

int vk_present_again(void) { return 0; }
volatile int gfx_shader_prep_asks;
void gfx_shader_prep(ShaderPrep *out) { memset(out, 0, sizeof *out); out->left_s = -1; }
void gfx_shader_prep_again(void) {}
void gfx_shader_prep_anyway(void) {}
void vk_match_want(unsigned long long key, int first) { (void)key; (void)first; }
void vk_match_wait(void) {}
void vk_match_setup(void) {}
void vk_match_refused(void) {}
void vk_warm_only_go(void) {}
void vk_warm_hint(unsigned long long key, int pick) { (void)key; (void)pick; }

const struct GfxBackend *vk_backend_start(char *why, size_t size, int automatic) {
    (void)automatic;
    snprintf(why, size, "this program has no Vulkan back end (Windows builds with the Vulkan headers have it)");
    return NULL;
}

#endif
