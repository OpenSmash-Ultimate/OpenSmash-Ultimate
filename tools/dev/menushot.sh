#!/bin/sh
# Pictures of the settings menu as the renderers draw it, off Windows (lobbymenutest.c with the real gpu_overlay.c):
#   tools/dev/menushot.sh <folder with dump/fonts, or any> < commands ("open", "key RIGHT 2", "shot 1920 1080 a.ppm", "quit")
# FAKE_CSS=90 FAKE_WIDE=2: over a character select of that many fighters, on a picture that much wider than 16:9 (selectscreens_host.c).
# FAKE_NAMES=4 FAKE_NAMES_KEYS=RIGHT,A: a panel's list of names open, and what its player presses (tagcontrols_host.c).
# DXH: the folder of DXVK's native headers (d3d11.h, windows.h's types beside runtime/linux/include).
set -e
root=$(cd "$(dirname "$0")/../.." && pwd)
out=${TMPDIR:-/tmp}/menushot; mkdir -p "$out"
cat > "$out/stubs.c" <<'C'
int display_net_ping(void) { return 0; }
int rb_net_ping_view(void *v) { (void)v; return 0; }
int D3DCompile(void) { return -1; }
C
grep -q overlay_font "$out/overlay_font.h" 2>/dev/null || echo 'static const unsigned char overlay_font[1] = {0};' > "$out/overlay_font.h"
clang -O1 -w -DMENU_PICTURE -D_GNU_SOURCE -I "$out" -I "$root/runtime" -I "$root/runtime/linux/include" -idirafter "$DXH/windows" -idirafter "$DXH/directx" \
  "$root/tools/dev/lobbymenutest.c" "$root/runtime/gpu_overlay.c" "$root/runtime/net_relay.c" "$root/runtime/net_region.c" \
  "$root/runtime/hle_settings.c" "$root/runtime/hle_select_screens.c" "$root/tools/dev/selectscreens_host.c" "$root/tools/dev/tagcontrols_host.c" "$root/runtime/linux/win32.c" "$out/stubs.c" -lpthread -lm -o "$out/menushot"
cd "$1" && SSBU_NET_UPNP=0 SSBU_UI_LANGUAGE=${UILANG:-en} "$out/menushot"
