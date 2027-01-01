/* The card the Vulkan renderer draws with (gpu_vk_card.h).
 *
 * The shader files, the driver's pipelines and "ready" are all one card's. The preparation used to look at every graphics
 * chip in the PC instead: with an AMD card and any other maker's chip it made the files of the wrong translation, and "ready"
 * was said over files the game never reads. So the choice stands here once, and both use it. */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#ifndef SSBU_HAVE_VULKAN
#include "gpu_vk_card.h"

int vk_drawing_card_main(void) {
    puts("{\"none\": \"this program was built without Vulkan\"}");
    return 3;
}
#else
#define VK_NO_PROTOTYPES
#include <vulkan/vulkan.h>

#include "display.h"
#include "gpu_vk_card.h"
#include "gpu_vulkan.h"
#ifndef _WIN32
#include <strings.h>
#define _stricmp strcasecmp
#endif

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

int vk_card_pick(const VkPhysicalDevice *devs, uint32_t n, PFN_vkGetPhysicalDeviceProperties properties) {
    const char *want = display_gpu();
    int any = !want || !*want || !_stricmp(want, "auto") || !_stricmp(want, "warp"), best = -1, rank = -1;
    for (uint32_t i = 0; i < n; i++) {
        VkPhysicalDeviceProperties p;
        properties(devs[i], &p);
        if (!any && p.deviceType != VK_PHYSICAL_DEVICE_TYPE_CPU && name_has(p.deviceName, want)) return (int)i;
        if (kind_rank(p.deviceType) > rank) { rank = kind_rank(p.deviceType); best = (int)i; }
    }
    return best;
}

/* ---- what the card makes of the programs --------------------------------------------------------------------------------
 * These two decide which translation of the game's programs is read, and so which files the preparation makes. */
static int by_hand(const char *name) {   /* (-1: not set) */
    const char *e = getenv(name);
    return e && *e ? atoi(e) != 0 : -1;
}

int vk_card_exact_f16(PFN_vkGetInstanceProcAddr gipa, VkInstance instance, VkPhysicalDevice card) {
    int hand = by_hand("SSBU_EXACT_F16");
    if (hand >= 0) return hand;
    PFN_vkGetPhysicalDeviceProperties properties = (PFN_vkGetPhysicalDeviceProperties)gipa(instance, "vkGetPhysicalDeviceProperties");
    VkPhysicalDeviceProperties p = {0};
    if (properties) properties(card, &p);
    if (p.vendorID != 0x1002) return 0;
#ifdef __linux__
    PFN_vkGetPhysicalDeviceProperties2 more = (PFN_vkGetPhysicalDeviceProperties2)gipa(instance, "vkGetPhysicalDeviceProperties2");
    if (more && p.apiVersion >= VK_API_VERSION_1_2) {   /* (Mesa's RADV gives no NaN there: the card's own instruction, faster) */
        VkPhysicalDeviceDriverProperties driver = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DRIVER_PROPERTIES};
        VkPhysicalDeviceProperties2 p2 = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2, &driver};
        more(card, &p2);
        return driver.driverID != VK_DRIVER_ID_MESA_RADV;
    }
#endif
    return 1;
}

/* A Maxwell attribute format (its word's size, type and swap bits) as Vulkan's; UNDEFINED: Vulkan has none. */
VkFormat vk_vertex_format(uint32_t fmt) {
    uint32_t size = (fmt >> 21) & 0x3F, type = (fmt >> 27) & 7, swap = fmt >> 31;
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

/* Every format a program of the game can ask for: the choice is in the programs' code, so it cannot change while the game runs. */
static int fetches_every_format(VkPhysicalDevice card, PFN_vkGetPhysicalDeviceFormatProperties of) {
    static const unsigned char sizes[] = {0x01, 0x02, 0x03, 0x04, 0x05, 0x0A, 0x0F, 0x12, 0x13, 0x18, 0x1B, 0x1D, 0x30, 0x32, 0x33, 0x34};
    const char *fake = getenv("SSBU_VK_VERTEX_INPUT_LACKS");   /* (a test: a Vulkan format's number, as if the card did not fetch it) */
    int lacks = fake && *fake ? atoi(fake) : 0;
    for (uint32_t i = 0; i < sizeof sizes; i++)
        for (uint32_t type = 0; type < 8; type++)
            for (uint32_t swap = 0; swap < 2; swap++) {
                VkFormat f = vk_vertex_format((uint32_t)sizes[i] << 21 | type << 27 | swap << 31);
                VkFormatProperties p = {0};
                if (f) of(card, f, &p);
                if (f && ((int)f == lacks || !(p.bufferFeatures & VK_FORMAT_FEATURE_VERTEX_BUFFER_BIT))) {
                    fprintf(stderr, "[vulkan] the card does not fetch vertices of Vulkan's format %d (size %02x type %u%s)\n", (int)f, sizes[i], type, swap ? ", swapped" : "");
                    return 0;
                }
            }
    return 1;
}

int vk_card_fetches_vertices(PFN_vkGetInstanceProcAddr gipa, VkInstance instance, VkPhysicalDevice card) {
    int hand = by_hand("SSBU_VK_VERTEX_INPUT");
    if (!hand) return 0;
#define ASK(name) PFN_##name name = (PFN_##name)gipa(instance, #name)
    ASK(vkGetPhysicalDeviceProperties);
    ASK(vkEnumerateDeviceExtensionProperties);
    ASK(vkGetPhysicalDeviceFeatures2);
    ASK(vkGetPhysicalDeviceFormatProperties);
#undef ASK
    if (!vkGetPhysicalDeviceProperties || !vkEnumerateDeviceExtensionProperties || !vkGetPhysicalDeviceFeatures2 || !vkGetPhysicalDeviceFormatProperties) return 0;
    VkPhysicalDeviceProperties p;
    vkGetPhysicalDeviceProperties(card, &p);
    if (hand < 0 && p.vendorID != 0x10de) return 0;   /* (measured on NVIDIA's alone: the others by hand until they are) */
#ifdef __linux__
    if (hand < 0) {   /* (and with its own driver, 555 or later: nobody has measured Mesa's for the same cards) */
        VkPhysicalDeviceDriverProperties driver = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DRIVER_PROPERTIES};
        VkPhysicalDeviceProperties2 p2 = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2, &driver};
        PFN_vkGetPhysicalDeviceProperties2 more = (PFN_vkGetPhysicalDeviceProperties2)gipa(instance, "vkGetPhysicalDeviceProperties2");
        if (!more || p.apiVersion < VK_API_VERSION_1_2) return 0;
        more(card, &p2);
        if (driver.driverID != VK_DRIVER_ID_NVIDIA_PROPRIETARY) return 0;
    }
#endif
    static const char *const needs[] = {"VK_EXT_vertex_input_dynamic_state", "VK_EXT_legacy_vertex_attributes", "VK_EXT_extended_dynamic_state"};
    uint32_t n = 0, found = 0;
    if (vkEnumerateDeviceExtensionProperties(card, NULL, &n, NULL) != VK_SUCCESS || !n) return 0;
    VkExtensionProperties *has = calloc(n, sizeof *has);
    if (has && vkEnumerateDeviceExtensionProperties(card, NULL, &n, has) >= VK_SUCCESS)
        for (uint32_t i = 0; i < n; i++)
            for (uint32_t k = 0; k < 3; k++) if (!strcmp(has[i].extensionName, needs[k])) found |= 1u << k;
    free(has);
    if (found != 7) return 0;
    VkPhysicalDeviceVertexInputDynamicStateFeaturesEXT dynamic = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VERTEX_INPUT_DYNAMIC_STATE_FEATURES_EXT};
    VkPhysicalDeviceLegacyVertexAttributesFeaturesEXT legacy = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_LEGACY_VERTEX_ATTRIBUTES_FEATURES_EXT, &dynamic};
    VkPhysicalDeviceExtendedDynamicStateFeaturesEXT extended = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTENDED_DYNAMIC_STATE_FEATURES_EXT, &legacy};
    VkPhysicalDeviceFeatures2 q = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, &extended};
    vkGetPhysicalDeviceFeatures2(card, &q);
    return dynamic.vertexInputDynamicState && legacy.legacyVertexAttributes && extended.extendedDynamicState && p.limits.maxVertexInputBindings >= 32 &&
           p.limits.maxVertexInputAttributes >= 32 && fetches_every_format(card, vkGetPhysicalDeviceFormatProperties);
}

static int none(const char *why) {
    char text[600];
    size_t n = 0;
    for (; *why && n + 1 < sizeof text; why++) text[n++] = *why == '"' || *why == '\\' || (unsigned char)*why < ' ' ? ' ' : *why;
    text[n] = 0;
    printf("{\"none\": \"%s\"}\n", text);
    fflush(stdout);
    return 3;
}

int vk_drawing_card_main(void) {
    char why[500];
    PFN_vkGetInstanceProcAddr gipa = (PFN_vkGetInstanceProcAddr)vk_loader(why, sizeof why);
    if (!gipa) return none(why);
    PFN_vkCreateInstance create = (PFN_vkCreateInstance)gipa(NULL, "vkCreateInstance");
    if (!create) return none("the Vulkan loader lacks vkCreateInstance");
    VkApplicationInfo app = {VK_STRUCTURE_TYPE_APPLICATION_INFO, NULL, "OpenSmash", 1, "OpenSmash runtime", 1, VK_API_VERSION_1_1};
    VkInstanceCreateInfo ici = {VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO, NULL, 0, &app, 0, NULL, 0, NULL};
    VkInstance instance;
    if (create(&ici, NULL, &instance) != VK_SUCCESS) return none("vkCreateInstance failed");
    PFN_vkEnumeratePhysicalDevices list = (PFN_vkEnumeratePhysicalDevices)gipa(instance, "vkEnumeratePhysicalDevices");
    PFN_vkGetPhysicalDeviceProperties properties = (PFN_vkGetPhysicalDeviceProperties)gipa(instance, "vkGetPhysicalDeviceProperties");
    VkPhysicalDevice devs[16];
    uint32_t n = 16;
    if (!list || !properties || list(instance, &n, devs) < 0 || !n) return none("Vulkan lists no graphics card");
    VkPhysicalDeviceProperties p;
    VkPhysicalDevice card = devs[vk_card_pick(devs, n, properties)];
    properties(card, &p);
    /* (the name is a driver's text: letters a JSON string cannot have as they are become blanks) */
    for (char *c = p.deviceName; *c; c++) if (*c == '"' || *c == '\\' || (unsigned char)*c < ' ') *c = ' ';
    printf("{\"vendor\": \"%04x\", \"device\": \"%04x\", \"driver\": \"%#x\", \"exact_f16\": %d, \"vertex_input\": %d, \"cards\": %u, \"name\": \"%s\"}\n",
           p.vendorID, p.deviceID, p.driverVersion, vk_card_exact_f16(gipa, instance, card), vk_card_fetches_vertices(gipa, instance, card), n, p.deviceName);
    fflush(stdout);
    return 0;   /* (the instance goes with the process: a driver that is slow to let go of it holds nobody up) */
}
#endif
