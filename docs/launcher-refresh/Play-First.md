# OpenSmash Ultimate • Implement the Play page

Work in the existing launcher repository. Implement a working visual refresh for Play only. Use Ranked.png as the visual target and OpenSmash-Motion.mp4 for pacing and depth. The still wins for typography, artwork, spacing and detail. The other screens illustrate future work. Leave them unchanged. Treat all sample data and controls as illustrative. Never use screenshots as runtime UI.

## Inspect first, then implement

Read project instructions and locate the actual UI framework, build and test commands, theme and icon system, Play view, mode state, launch handlers, server selection, profiles, leaderboard, mod compatibility rules and any existing artwork importer. Briefly summarize the relevant files and constraints, then proceed with implementation in the same run. Reuse components and dependencies. Preserve unrelated changes. Keep launch logic, networking, persistence, game files, window chrome and routing intact.

## Layout and hierarchy

- At 1440 × 810 preserve the current black top navigation and bottom status strip. Place four compact angled mode selectors just below the header. Use trophy, controller, layers and bolt icons. Give the selected control a filled accent, distinct shape and programmatic selected state. Maintain visible focus and generous hit areas.
- Left align the hero at about 5% of the viewport. Use a large bold condensed italic white heading, one short description, real contextual stats, mode-specific options and a prominent angled launch button alongside secondary actions. Keep text upright inside skewed containers. Reserve display type for headings and actions. Use the existing readable sans for data.
- Keep the launch target stationary across modes. On Ranked, reserve roughly the right 31% for the existing dark leaderboard with filters, current player row and full leaderboard link. Keep other modes' actual controls and content. Never invent a private room or launch path. Preserve real loading, offline, unavailable, update and error states.
- Confirm what happens to mods for each mode. Only say incompatible mods are skipped if the launch path actually skips them. Distinguish enabled in a preset from active for this launch. Preserve actionable errors. Do not change compatibility behavior.
- Define local theme tokens for Ranked #FF502E, Vanilla #FFBD45, Modded #469BFF and HDR #46DD99. Use charcoal surfaces, restrained highlights and contrast-tested foregrounds. Retain the user's existing theme preferences.

## Background and motion

Create a reusable decorative layer clipped to the Play content area, excluded from hit testing, focus and accessibility reading order. Use a near-black base, faint diagonal streaks and sparse halftone detail. Compose two to four flat fighter silhouettes at different sizes over a low glowing horizon. Mirror each at its feet with a vertical opacity fade to zero. Mask all artwork under text and controls. Scale down or hide decoration before sacrificing controls.

Check whether the existing install process already exposes usable transparent full-body artwork locally. If available, reuse its alpha masks and tint at render time. Cache bounded resources by asset identity and revision. Never block startup or launch on artwork. If unavailable, use original local placeholders and a simple replacement interface. Do not add a game extraction pipeline, download assets or commit game art. Fall back gracefully to gradients if loading fails.

- Drift continuously across the screen, about 6–10 px/s in back and 14–20 px/s in front at reference size. Wrap offscreen. Keep reflections locked to the fighters and preserve positions across mode changes.
- Crossfade background colors over 300–320 ms. Update action bindings immediately and avoid overlapping readable labels. Use 120 ms hover feedback and a subtle press response. Rapid switching must interrupt transitions cleanly. Launch must never wait for animation.
- Prefer compositor transforms and opacity or the existing native equivalent. Avoid per-frame layout, decoding and application state updates. Pause when minimized, hidden, off Play or in game. Respect reduced motion with static art and immediate state changes. Clean up timers and listeners.

## Verify before finishing

Run relevant build, lint and tests. Exercise all four modes, rapid switching, keyboard and existing controller navigation, leaderboard filters, offline and missing artwork cases, reduced motion and return from launch. Verify the selected mode reaches the existing handler exactly once using a test double where appropriate. Check the supported minimum window size, 1280 × 720, 1440 × 810 and 1920 × 1080 with display scaling and long labels. Inspect screenshots for clipping, contrast and blocked controls. Compare Ranked with the reference and refine. Report changed files, commands and results, screenshots where possible, actual artwork source, remaining placeholders and anything unverified. Stop after Play.
