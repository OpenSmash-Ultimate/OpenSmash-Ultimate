/* Which graphics card the Vulkan renderer draws with (gpu_vk_card.c): one choice, for the game's start and for the shader
 * preparation, which asks it of the game (ssbu --drawing-card, tools/shaders/card.py) and never works it out itself. */
#pragma once
#include <stdint.h>

#ifdef VK_VERSION_1_0   /* (after the Vulkan headers, which each back end includes in its own way) */
/* display.ini's gpu when a card's name has it, else the fastest kind: its place in devs, -1 for no card. */
int vk_card_pick(const VkPhysicalDevice *devs, uint32_t n, PFN_vkGetPhysicalDeviceProperties properties);
/* Whether the card fetches the vertices itself, and the programs are the translation without the fetch (gpu_shader.h
 * shader_set_vertex_input): an NVIDIA card with all it needs, or any such card with SSBU_VK_VERTEX_INPUT=1; =0: no card.
 * The fetch written out in a program is half of what NVIDIA's compiler spends on it. */
int vk_card_fetches_vertices(PFN_vkGetInstanceProcAddr gipa, VkInstance instance, VkPhysicalDevice card);
/* Whether the programs are the translation with Direct3D's f32tof16 written out (gpu_shader.h shader_set_exact_f16; #353):
 * an AMD card, but not with Mesa's RADV, whose own instruction gives no NaN; SSBU_EXACT_F16=0 / 1 over that. */
int vk_card_exact_f16(PFN_vkGetInstanceProcAddr gipa, VkInstance instance, VkPhysicalDevice card);
/* A vertex attribute's format (its Maxwell word) as Vulkan's; every one of them is fetched where the above says yes. */
VkFormat vk_vertex_format(uint32_t word);
#endif

/* ssbu --drawing-card: the card as one line of JSON on stdout, then the process ends. 0, or 3 with {"none": "<why>"}.
 * It makes no window and no device, and does not load the game. */
int vk_drawing_card_main(void);
