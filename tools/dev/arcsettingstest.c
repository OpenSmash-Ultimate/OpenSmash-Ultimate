/* runtime/arc_settings.h on a folder of settings: arcsettingstest <config folder>. Prints how many files it mended; the log
 * lines go to stderr as in the game. (tests/test_arc_settings.py) */
#define _CRT_SECURE_NO_WARNINGS
#include "../../runtime/arc_settings.h"

int main(int argc, char **argv) {
    if (argc != 2) return 2;
    printf("%d\n", arc_settings_check(argv[1]));
    return 0;
}
