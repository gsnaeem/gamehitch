# Next update: from diagnosis to a tested change

The goal: record a run you can repeat, see what held the frame rate back, change something that eases it, and measure
whether it helped. Everything below is plain rules and arithmetic; no AI is needed.

Build in this order. Each step ships on its own.

| Step | What | Done when |
|---|---|---|
| 1 | Timed test | Two runs of the same length can be recorded with a shortcut and compared |
| 2 | Evidence and settings list | The report shows why it names a limit, and which settings ease it |
| 3 | Live overlay | Off, simple and full levels, with the difference from the last timed test |
| 4 | Target FPS | An estimate of which changes reach a chosen frame rate, corrected by measured runs |
| 5 | Changes through MCP | An AI app proposes one change, the player approves it in GameHitch, with backup and undo |

## 1. Timed test

- A second global shortcut, default **Ctrl+Shift+F10**, changeable in Settings next to the existing one.
- Length 30, **60 (default)** or 120 seconds, chosen in Settings.
- A 5 second lead-in with a countdown in the notice, then the capture starts. The length counts from when recording
  actually starts. A sound marks the start and the end.
- While it runs, the notice stays up and shows a recording dot and the time left, changing once a second. Manual
  recording can show the time elapsed the same way. One setting turns the timer off.
- Pressing either shortcut during the lead-in cancels. Pressing either during the run stops it: the data is kept and
  labelled **incomplete**.
- The recording stores the test length (none for a manual recording), whether it completed, and whether the timer was
  shown.
- The notice afterwards shows average FPS, 1% low, the stutter count and, when there is an earlier completed test of the
  same game and length, the difference from it. The wording must not claim a change helped when the play may differ.
- Compare suggests the previous completed test of the same game and length, and warns when the lengths differ or a run is
  incomplete. The lists and the MCP tools say which recordings are timed tests.
- Manual recording works as before.

## 2. Evidence and settings list

- Verdict, confidence and the numbers behind it: how much of each frame the graphics card was busy, its usage, processor
  load including the busiest core, graphics memory, and the share of time each limit held.
- A table we write, keyed by engine and then by game: setting name, allowed values, what it usually affects (processor,
  graphics card, graphics memory) and a rough high/medium/low cost. Each entry has a source. Unknown settings get no tag.
- List only settings that ease the current limit and are not already at their lowest. A frame cap gets no list, only
  "raise or remove the cap". A mixed or unknown verdict shows the numbers and recommends nothing.
- The same tags go into the MCP `get_settings` result.

## Keep true

No injection or hooking, no driver, no writing to game files before step 5, and step 5 is off by default. The
downloaded settings-location list is never bundled.
