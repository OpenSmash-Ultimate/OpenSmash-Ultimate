# Original launcher fonts

The shared canvas pins the open-source font files used by the reference Windows
launcher, so font discovery on another desktop cannot change the layout.

- `CascadiaMono.ttf`: Cascadia Mono 2102.025, Microsoft Corporation. See the
  accompanying `CascadiaMono-LICENSE.txt`, from upstream release `v2102.25`:
  https://github.com/microsoft/cascadia-code.
- `MPLUS1p-Medium.ttf`, `MPLUS1p-ExtraBold.ttf` and `MPLUS1p-Black.ttf`: M PLUS 1p 1.062,
  copyright 2016 The M+ Project Authors. SIL Open Font License 1.1; see
  `MPLUS1p-OFL.txt`. Text, bold text and names in the launcher's pages use them. Taken
  from the `@fontsource/m-plus-1p` 5.3.1 npm package: its Latin, Cyrillic, Greek and
  Vietnamese parts, unpacked from WOFF2 and joined, without hints and layout tables.
  Medium and ExtraBold have Inter's line height (969 and -242 of 1000).
- Anton and the emblem continue to come from `OpenSmash.Launcher/Assets`.

The other font binaries are unmodified. The copies were matched to their embedded font
version and licensing metadata. Skia draws them on every system.
