/* The test programs' stand-in for runtime/hle_swap.c: this game never gets ready behind another. */
#include "../../runtime/swap.h"
int swap_waiting(void) { return 0; }
void swap_wait_turn(void) {}
int swap_begin(const char *back) { (void)back; return 0; }
void swap_save_turn(void) {}
int swap_holds(void) { return 0; }
int swap_can(void) { return 0; }
int swap_on(void) { return 0; }
void swap_watch_start(const char *root) { (void)root; }
int swap_session(const char *back) { (void)back; return 0; }
void swap_failed(const char *why) { (void)why; }
int open_add_ready(void) { return 1; }
