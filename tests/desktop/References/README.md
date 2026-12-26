# Launcher reference images

The first images here were captured from the original Windows Forms launcher and compared
pixel by pixel on Windows, to prove that the shared launcher drew the same screens.

In 2026-12 the shared launcher got a look of its own (a plain background, rounded cards and
buttons, a list of tabs in Settings), so every one of those images showed a screen that no
longer exists. They were removed, not regenerated. What the screens hold is checked by the
other files of this folder's parent (`Program.cs`, `SettingsChecks.cs`, `CommunityChecks.cs`,
`NewsChecks.cs` and so on), at several window sizes.

A new reference can be rendered on Windows (`OPENSMASH_TEST_SCREENSHOT` set) once a person has
looked the screen over: put it here as `<screen>.png` and name it in `ReferenceImages.cs`.
Keep a reference unchanged when editing the launcher; do not regenerate it from the code under
test. References are launcher artwork only, never game screenshots or game-derived content.
