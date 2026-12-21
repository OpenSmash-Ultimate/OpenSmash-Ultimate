# Original launcher artwork baselines

These PNGs were captured from the original Windows Forms launcher at
1440×810 before that implementation was removed. They are launcher artwork,
not game screenshots or game-derived content. The original source was rendered
offscreen, with animation clocks and particle seed fixed; no game or installer
was started. The reference harness previously compared these states to the shared
launcher with zero differing pixels.

`ReferenceImages.cs` compares the shared launcher's current output against these
preserved images on Windows. Only live elapsed-clock text in the build view is
masked, with the same rectangles as the retired reference harness. The graphics
renderer caption and help text are also masked: upstream now enables Vulkan on
AMD, NVIDIA and Intel. Their updated wording has separate regression checks;
settings column geometry and all other original pixels remain compared. Since the settings rows show their help text as a tooltip and are shorter, the row lists of the settings pages are masked below the tabs; the header and tabs are still compared. Portable Skia
checks still render all states, but do not claim pixel equivalence to GDI+.

Keep the baselines unchanged when editing the launcher. Changes require deliberate
visual review; do not regenerate expected images from the implementation under test.

**Exception, 2026-12: the settings pages.** The settings tabs were regrouped into
five everyday tabs, with Theme and Manage install apart, which moves most of
every settings page. `settings`, `settings-graphics`, `settings-online`,
`settings-controllers`, `settings-update`, `settings-storage` and
`settings-dropdown` were therefore rendered again on Windows with GDI+ (the
`tests/desktop` run with `OPENSMASH_TEST_SCREENSHOT` set), looked over by a person
before they were committed, and are compared with no masks. They include the rows' wording
from the shared list in `OpenSmash.Launcher/SettingCatalog.cs` (also checked by
`tests/test_setting_catalog.py`), so the row masks that came with that list are not needed. `settings-audio` is
gone with the Audio tab (its Volume row is on Game). The other references are
still the original launcher's.
