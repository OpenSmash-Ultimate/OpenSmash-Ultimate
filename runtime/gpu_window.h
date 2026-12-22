/* The game's window (gpu_window.c), whichever back end draws into it: on Windows a Win32 window
 * on a thread of its own, on Linux SDL's (linux/window.c, made by the main thread). macOS has its
 * own (macos/window.m, macos/gpu_metal.m). */
#pragma once

/* (the back end's start) The window, made the first time: an HWND (Linux: the SDL_Window); NULL if
 * it cannot be made. */
void *gfx_window_open(void);
/* The debug keys pressed since the last call (bit n: F1 + n), taken at a present. */
long gfx_take_hotkeys(void);
/* (Linux: linux/window.c) F1 + n was pressed. */
void gfx_hotkey(int n);
/* (Linux: linux/window.c) Starts SDL's video system without making a window, for --warm-shaders
 * (DXVK's native build presents through SDL). 1: started. */
int rt_video_init(void);
/* (Linux: linux/window.c) The Vulkan back end's surface on SDL's window: the instance extensions it needs (their number,
 * at most `most`; 0: none known), the surface (a VkInstance, and a VkSurfaceKHR * to fill: 1 if made), and the window's
 * inside in pixels, for a window system that leaves the swap chain's size to the program. */
unsigned rt_vulkan_extensions(const char **names, unsigned most);
int rt_vulkan_surface(void *instance, void *surface);
void rt_window_pixels(unsigned *w, unsigned *h);
/* Whether the game's window has the keyboard. */
int gfx_window_focused(void);
/* (rollback netplay, hle_rb_core.c) what a match's set-up waits for, after the window's title. */
void gfx_set_status(const char *text);
