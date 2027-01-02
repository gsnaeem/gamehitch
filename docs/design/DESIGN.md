# GameHitch UI design guide

GameHitch is a calm, precise Windows 11 instrument for gamers who press one hotkey, play normally, and read in plain words what slows their frame rate down. Hierarchy comes from type scale, weight, alignment, whitespace, and 1px hairlines rather than a wall of equal boxes.

## Principles

1. **One glance first.** Home answers whether recording is ready and which keys to press. Report answers three questions in the first viewport: Is it good? What is holding it back? What should I try next?
2. **No boxes inside boxes.** Step surfaces (`--bg` to `--surface`) only for focal interactive panels, inputs, and floating menus. Group lists with horizontal hairlines.
3. **One accent, two fixed hardware colors.** Focus rings and active chrome use one teal accent. GPU (amber) and CPU (steel blue) keep a fixed color-blind-safe pairing backed by shapes and labels everywhere.
4. **Never color alone.** Good, warn, bad, and bottleneck indicators always combine color, icon or shape, and words.
5. **Respect the game.** No RGB tropes, purple-blue gradients, backdrop blur, blend modes, emoji icons, or uppercase micro-labels.

## Color tokens

Dark and light themes are designed independently (not inverted). All text tokens meet WCAG AA contrast (>= 4.5:1) on their backgrounds.

|Token|Dark|Light|Role|
|---|---|---|---|
|`--bg`|`#101215`|`#F5F6F4`|Window canvas|
|`--rail`|`#14171B`|`#FFFFFF`|Left rail and taskbar preview|
|`--surface`|`#181C21`|`#FFFFFF`|Raised panels, inputs, menus|
|`--surface-2`|`#20252C`|`#EBEDE9`|Hover, segmented wells, game tiles|
|`--border`|`#2A303A`|`#D7DCE2`|Hairlines and borders|
|`--border-strong`|`#3E4654`|`#B4BDC8`|Hover borders, group dividers|
|`--text`|`#ECEEF2`|`#14171B`|Primary text, numbers|
|`--text-2`|`#B6BDC9`|`#414954`|Secondary text, labels|
|`--text-3`|`#8F99A8`|`#596270`|Metadata, axis labels, hints|
|`--btn-pri-bg/fg`|`#ECEEF2`/`#101215`|`#14171B`/`#FFFFFF`|Primary neutral button|
|`--accent/text`|`#32C7A8`/`#4DD8BA`|`#0B755F`/`#0A6854`|Focus, active bar, main chart line|
|`--accent-soft`|`#142B27`|`#E1F2ED`|Hotkey listening background|
|`--gpu/soft`|`#F09C42`/`#2E2114`|`#9A4D04`/`#FAECDD`|GPU identity (filled square)|
|`--cpu/soft`|`#5EA8FA`/`#152538`|`#185FB8`/`#E6F0FB`|CPU identity (hollow circle)|
|`--other`|`#7E8898`|`#626C7A`|Capped, balanced, or unclear|
|`--good/soft`|`#4FD18B`/`#142A1F`|`#167647`/`#E3F4EB`|Ready, smooth, saved|
|`--warn/soft`|`#EAB348`/`#2C2312`|`#925B00`/`#FBF1DB`|Stutters, medium confidence|
|`--bad/soft`|`#F26D6D`/`#2F1718`|`#B92525`/`#FBE6E6`|Recording pip, stop button, errors|
|`--key-bg/edge`|`#20252C`/`#0B0D10`|`#FFFFFF`/`#C4CCD6`|Tactile keycaps|
|`--grid/hatch`|`#222730`/`#2E3542`|`#E2E6EC`/`#CFD5DE`|Chart grid, excluded hatch|

## Type scale

Use `Segoe UI Variable Text` (UI) and `Segoe UI Variable Display` (headings), falling back to `Segoe UI` (native on Windows 11). If an open-licensed bundle is ever preferred, use **Inter Variable** (SIL OFL). Use `Cascadia Mono` or `Consolas` only for hotkey caps, paths and logs. Always apply `tabular-nums` to metrics, timers, deltas, and table numbers.

|Role|Size / Weight / LH|
|---|---|
|Live readout (`home-recording`)|56px / 650 / 1.0|
|Report hero metrics|30px / 650 / 1.05|
|Display titles (`home`, `first-run`)|30 to 32px / 650 / 1.15|
|Verdict / Compare headline|23px / 650 / 1.25|
|Page titles|22px / 650 / 1.25|
|Section headings|14.5px / 650 / 1.3|
|Body and list rows|13 to 14px / 400 to 600 / 1.45|
|Hints, ticks, metadata|11.5 to 12.5px / 400 to 500 / 1.4|

## Spacing, radii, and layout

- **Spacing (4px base):** `4, 8, 12, 16, 20, 24, 32, 44px`.
- **Radii:** `4px` segments/badges, `6px` buttons/inputs/nav, `8px` keycaps/cards, `12px` modals/latest-result bar, `999px` pills and overlay.
- **Shell:** `208px` left rail (`184px` below `1020px`; the window cannot be narrower than `900px`), fluid main pane with content capped at `1080px`. Centred content at `2560x1440`, zero horizontal scroll from `900x600` and at `150%` scaling.
- **Report:** a header on every tab (game and time, average, 1% low, stutters, what held it back with its confidence;
  actions Compare, Copy for AI and Delete) over five tabs: Overview, Limit, Stutters, Hardware and Settings.
  Limit shows the verdict and its numbers beside the settings that would ease it; Overview's "Next" links to it.
  A target frame rate picker above that list swaps it for an estimated plan, so only one list shows at a time.
  At `1280x800` Overview fits without scrolling. Below `760px` of tab width, side panels move under the main
  column. Charts grow with the window height.

## Motion

Very little, on purpose: the progress bar while starting and saving is the only moving part. The notice appears, stays
`1.5s` and is destroyed; it does not fade. If motion is added later, honour Windows' "show animations" setting
(`SystemParameters.ClientAreaAnimation`).

## Components and states

- **Rail nav item:** default, hover, active (`3px` teal left bar + `--surface-2`), focus ring, live recording dot on Home.
- **Button:** primary (neutral ink), secondary, ghost, danger (stop), large (`42px`), small (`28px`); hover, press, disabled, focus.
- **Keycap:** large (`50px`) on Home, small (`22px`) in Settings with press-to-set listening state (`Esc` cancels).
- **Badge:** pill with icon/shape + text (good, warn, bad, GPU, CPU, neutral).
- **Game tile:** neutral rounded square initial (replaced by game icon in production).
- **Toggle switch:** `40x22px`; high-contrast thumb (`#101215` dark, `#FFFFFF` light) on `--accent`.
- **Segmented control:** themes, overlay previews.
- **Home:** hotkey headline and large keycaps (`Start now` appears only when the hotkey could not be registered), latest result card with the large pace ruler, limiter badge and smoothness sentence, then other games as rows with small pace rulers sharing one scale.
- **Compare:** one scrolling report, with the Before and After pickers pinned above aligned values and signed changes.
  Overview previews the first 3 settings changes with `Show all`. Stutters has independently selectable spikes and
  equal-duration frame strips. Hardware pairs readings on matching scales. Settings includes the full saved values,
  recording details, notes and PC changes. Missing readings never count as zero or as a change.
- **Changes:** in the rail only once changes are turned on or there is history. One card for the waiting suggestion (old and
  new value large, full file path, why it can't apply) with `Apply` and `Dismiss`, then earlier changes as hairline rows.
- **Disclosure (`Advanced`):** full-width hairline toggle with chevron.
- **Settings:** one row per choice. Rarely changed choices sit under `Advanced`, closed to start with. The permission row
  appears only while permission is missing. One `Check what's wrong` button makes a test recording and a report, with
  one `Copy report` button; the report holds no account name and no personal paths. It never runs during a recording.
- **Recordings:** search, and a `More` button on each row (Rename, Show files, Delete).
- **Tray menu:** Start or Stop recording, Latest result, Open GameHitch, Quit.
- **Overlay pill:** compact `Recording`, `Saved`, `Couldn't record` capsule, always dark, `42px` high, `24px` from the chosen corner.
- **Live overlay:** the Simple level is the pill with only the recording dot and time. Full is a `236px` card with fixed columns: time, three large tabular numbers (FPS, 1% low, frame time), then the limit (shape, words, confidence) and the difference from the last test. It changes once a second, its rows appear once and never collapse, and it is only shown when the player chooses it.
- **Dialogs and toast:** questions are asked inside the window over a scrim. "Copy for AI" copies straight away and confirms
  with a toast. "Save as image" opens the Windows save dialog and writes a 1200x630 PNG (game name, numbers, verdict, PC parts only).
- **Stutter marks:** diamonds in their own lane above the plot, at the time they happened; marks closer than `16px`
  merge into one larger diamond. Faint full-height lines are drawn only when there are 12 marks or fewer.
- **Left out stretches:** hatched, labelled with the reason, and the lines break there.
- **PC readings:** graphics card use, processor use, video memory and memory, averages over the same part of the recording
  as the FPS. Neutral ink: higher use is neither good nor bad. A reading that wasn't taken says "Not read", never 0. On the
  Hardware tab, graphics card (amber) and processor (blue) use both run from 0 to 100.
- **Pace ruler:** 1% low to average on one FPS scale, with a dashed line at the screen's refresh rate.
- **Frame strip:** one block per frame, as wide as its time on screen; the stutter block is taller and labelled.
- **Zoom and trim:** one time range is shared by Overview, Stutters and Hardware (drag, or Shift+arrows then Enter,
  `+`/`-`; "Show all" resets) and never changes a number. Trim changes numbers everywhere and shows a marker beside the
  tabs. Compare shares zoom across both recordings in real minutes and respects their separate trims.

## Copy rules

- Plain, friendly English a 15-year-old understands. Sentence case. No em dashes or en dashes.
- Never show "arm", "ETW", "PresentMon", "swap chain", or standalone "process" in user UI. Say "permission", "ready", "processor", and "graphics card".
- Never invent FPS predictions or unsupported causes. Pair bottleneck labels with confidence ("high", "medium").
- One clear primary action per decision screen.

## WPF (.NET 10) notes

- Colours are `SolidColorBrush` resources in `Themes/Dark.xaml` and `Themes/Light.xaml`. `ThemeManager` swaps the first
  merged dictionary at runtime, follows the Windows setting when asked, and colours the title bar. Styles
  (`Themes/Controls.xaml`) use `DynamicResource` only for colours.
- No blur, drop shadow or opacity masks on scrolling content.
- Charts are small controls drawn in `OnRender` (`Controls/TimeChart.cs`, `Controls/SmallVisuals.cs`, `Controls/PaceRuler.cs`, `Controls/FrameStrip.cs`); there is no
  charting package. They redraw on theme change, are not redrawn while the window is hidden, and `TimeChart` reads
  values on hover or with the arrow keys.
- Notice: borderless topmost window with `WS_EX_TRANSPARENT | TOOLWINDOW | LAYERED | NOACTIVATE`, placed in physical
  pixels on the monitor of the foreground window (PerMonitorV2). It is closed before recording starts.
- Tray: `Shell_NotifyIcon` directly, with a themed `ContextMenu`.
- Accessibility: every icon button has `AutomationProperties.Name`, focus is visible, the window is at least `900x600`.
- Every screen can be rendered off-screen with invented data:
  `GameHitch.exe --screenshot <folder> [--screens a,b] [--theme dark,light] [--size 1280x800] [--scale 1.5]`.
