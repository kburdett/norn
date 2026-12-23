# Touch audit: December 2026

Can Norn be used comfortably on a touchscreen tablet, such as a Surface, without getting worse for mouse and keyboard? Reviewed at f0fd970 (`feat/everyday-flow`), on made-up data. The tablet layouts come from a snapshot of `feat/small-windows`, taken before it was finished.

**Merged since:** the small-windows work, and a rearranged detail pane with subtasks and date headings. The findings haven't been retested against those, apart from the grip. Two additions to look at in the same way (*code*): the title's box now shows only on hover and focus, so touch gets no hint that it can be edited, and the "Part of …" link looks too short for a finger.

**Done since:** steps 1 to 4 of the [suggested order](#suggested-order), which is findings 1, 2 and 4 to 11. They were tried with simulated touch in the normal build, and most of them in the published one. Steps 5 and 6 (the on-screen keyboard, and swiping) wait for a real tablet. Below, "Size now" and "Problem" describe Norn as it was reviewed.

## Short answer

**Nearly.** Tapping, scrolling and press-and-hold already work in the task list, because Norn uses standard Windows controls. What's left is mostly small custom buttons, text fields hidden by the on-screen keyboard, and one real bug: the grip that resizes the detail pane didn't work at all, even with a mouse (now fixed).

No touch mode or density setting is needed. Fixing the few undersized controls for everyone is simpler, and helps mouse users too.

## How it was tested

Each finding says how it's known:

- **Touched**: tried in the running app with simulated touch. Windows can inject touch events that apps treat like a finger.
- **Measured**: size read from the running app at 100% scale, where 1 pixel is 1 effective pixel (px below).
- **Seen**: visible in the running app.
- **Code**: read, not tried.

**What a real touchscreen is still needed for:**

- how often a real finger misses. Simulated touch hits an exact point;
- how the on-screen keyboard behaves on a tablet, where it may dock differently than on this desktop PC;
- pen, handwriting, palm contact, and rotating the device while Norn is open;
- 150% to 200% scale. Layouts were tried at the equivalent window sizes, at 100%.

The audit used a normal build. In the published (Native AOT) build, only the grip's fix was tested.

## The sizes to aim for

| Source | Size | Meaning |
| --- | --- | --- |
| [Microsoft, touch interactions](https://learn.microsoft.com/en-us/windows/apps/develop/input/touch-interactions) | 40 × 40, or 32 high if at least 120 wide | Minimum for touch |
| Same page | 44 × 44, with 4 between targets | Better, for touch-first screens |
| [WCAG 2.2 AA, 2.5.8](https://www.w3.org/WAI/WCAG22/Understanding/target-size-minimum.html) | 24 × 24 | Accessibility minimum; smaller is allowed with enough space around it |

The area that reacts can be larger than what's drawn. Most fixes below keep the look and only enlarge that area.

---

## Findings, most important first

Work: **S** is under an hour or so, **M** is about half a day, **L** is more. These are rough guesses.

### Fix first

**1. The detail pane's grip doesn't work, by touch or mouse.** *Touched, and tried with a mouse.*
- **Fixed since the audit** (in `PaneSizer.cs`): it now drags by touch and mouse, in the normal and published builds, and keeps to its smallest and largest widths. The four extras below are still open.
- **Problem:** dragging the pane's left edge does nothing. The grip is also missing from the accessibility tree, so screen readers can't find it.
- **Evidence:** five touch drags and two mouse drags on the grip left the width unchanged. `PaneSizer` is a `ContentControl` with a transparent `Background`, but WinUI's template for that control never draws the background, so there's nothing to press. In a scratch copy with a transparent `Border` as its content, both touch and mouse resized the pane.
- **Fix:** give `PaneSizer` a transparent `Border` as content, stretched both ways. While there:
  - widen it from 8 to about 20 px, mostly on the pane's side, away from the list's scroll bar;
  - draw a small handle, since touch has no resize cursor to reveal it;
  - add an automation peer, so it's announced;
  - offer a way without dragging, such as a double-tap that switches between two widths. [WCAG 2.5.7](https://www.w3.org/WAI/WCAG22/Understanding/dragging-movements.html) asks for one, and arrow keys alone don't count.
- It doesn't fight with scrolling: once fixed, the drag was never interrupted. `ManipulationMode` needn't change.
- **Work:** S for the fix, M with the extras.

**2. Just missing a checkbox opens the task instead.** *Touched, measured.*
- **Fixed since the audit:** it's 44 px wide and the row's full height. A tap 11 px left of the box now completes the task. Subtasks in the pane got the same, 40 px high.
- **Problem:** this is the most used target in the app, and it's 32 × 32 px. A near miss does something else, which feels like the app misread you.
- **Evidence:** a tap 8 px left of the box, and one in the gap before the title, both opened the pane and left the task open.
- **Fix:** in `PriorityCheckBoxStyle` (`App.xaml:41`), make `Root` 44 px wide and the row's full height (48), keeping the 20 px box. Take the extra width from the row's left padding and the 8 px gap, so titles don't move.
- **Work:** S.

**3. The on-screen keyboard covers what you're typing in.** *Touched.*
- **Problem:** if a field is low on the screen, you type without seeing it.
- **Evidence:** with Norn low on the screen, tapping Notes brought up the keyboard on top of the box, and nothing moved. The same happened with the password field in Edit account, where Save was covered too. In a short window the pane scrolled 18 px, not enough.
- **Uncertain:** this keyboard sat in the middle of a large monitor. Docked across a tablet, Windows may move things by itself. Microsoft says the app should handle it and that the keyboard can take half of a small screen. Check on a real tablet before building much.
- **Not affected:** quick add and search, which are at the top.
- **Fix:** listen for the keyboard with `InputPane` (through `GetForWindow` in a desktop app). While it's open, add its overlap as bottom padding to the pane's `ScrollViewer`, then call `StartBringIntoView` on the focused field. Move dialogs up the same way.
- **Work:** M.

**4. In the narrow sidebar, you can't tell entries apart.** *Seen in the small-windows snapshot.*
- **Fixed since the audit**, as suggested below. While a category is showing, the Categories button looks selected.
- **A worse bug turned up on the way, also fixed:** when Norn *started* in a window narrower than 1000 px, the sidebar was completely empty.
- **Problem:** below 1000 px the sidebar is icons only. Every category has the same tag icon, and lists are only colored dots. A mouse user can hover for the name; a finger can't. This is the normal state on most Surfaces held upright. The ☰ button does open the full sidebar with names, but that's an extra step each time.
- **Evidence:** five identical tags at 960 px. Tooltips on press-and-hold aren't a safe substitute: holding the Undo button showed none that I could detect, and letting go pressed the button.
- **Fix:** in the narrow sidebar, replace the categories with one **Categories** button that opens the full sidebar, and show each list's first letter inside its colored dot.
- **Work:** M. The small-windows work it builds on is now merged.

### Small targets

**All of these are fixed since the audit**, at the sizes suggested. Repair and Ended on purpose also moved to a line of their own, because beside the open pane the second one was cut off.

**5. The small icon buttons.** *Measured, except where noted.* All are below 40 × 40. Those marked * are also below WCAG's 24 px in one direction, though the space around them may qualify them for its exception.

| Button | Size now | Fix |
| --- | --- | --- |
| Syntax help in quick add* | 26 × 18 | 40 × 40 |
| Edit notes (pencil) | 32 × 24 | 40 × 40. Double-tapping the notes also works (code) |
| Open map | 34 × 28 | 40 × 32 or more, and 8 px from Location instead of 4 |
| Remove a reminder | about 24 (code) | 40 × 40 |
| Close details | 32 × 32 | 40 × 40 |
| Edit, Rebuild and Remove account | 34 × 34, 8 apart | 40 × 40. Keep the gap, since Remove is next to Rebuild. Both ask first |

- **Fix:** one shared `IconButtonStyle` in `App.xaml` with `MinWidth` and `MinHeight` of 40, instead of a padding on each button.
- **Work:** S.

**6. Reminder choices are packed together.** *Measured.* "5 minutes before due", "15 minutes before due" and so on are 25 px high and 27 px apart, so it's easy to pick the wrong one, and a tap saves at once. *Fix:* full-width rows, 40 px high (`BuildReminderRows` in `MainWindow.xaml.cs`). The flyout grows by about 80 px, so let it scroll. **Work:** S.

**7. Undo and notifications are 25 × 24 px, in the bottom corner.** *Measured.* They meet WCAG's minimum but not Microsoft's. Without a keyboard there's no Ctrl+Z, so once the "Completed" notice closes after 8 seconds, this small button is the only way to undo. *Fix:* make the status bar 32 px high, with full-height buttons at least 40 px wide. That's short of 40 high, a compromise to keep the bar slim. **Work:** S.

**8. Undo, Repair and Ended on purpose.** *Measured.* Undo in the "Completed" notice is 56 × 29. In a row for a series ended early, Repair is 57 × 25, and Ended on purpose, which does the opposite, is 8 px away. *Fix:* 40 px high for Undo, 32 or more for the other two, with at least 80 px of width for Repair. **Work:** S.

### Hidden or missing without a mouse and keyboard

**All of these are fixed since the audit**, as suggested.

**9. Nothing hints at press-and-hold.** *Touched.*
- **Problem:** holding a task opens its menu, which works well, but nobody would know. Complete forever is only in that menu.
- **Fix:** add a **⋯** button beside Close at the top of the pane, opening the same `TaskMenu`. One entry point keeps the rows clean.
- **Work:** S.

**10. Quick add has no Add button.** *Seen.* Only Enter adds the task. The on-screen keyboard has Enter, but nothing on screen says so. *Fix:* an **Add** button to the right of the box, disabled while it's empty. It helps new mouse users too. **Work:** S.

**11. The Completed header reacts only on its text.** *Measured, code.* The row is 883 px wide, but only the 122 × 31 px button at its left opens it; a tap elsewhere does nothing (`OnTaskClick` ignores that row). *Fix:* toggle the section in `OnTaskClick` when the row is the header. **Work:** S.

### Later, if you use it on a tablet often

**12. Swipe to complete.** *Touched: a sideways swipe does nothing today, so it's free to use.* [Microsoft suggests swipe](https://learn.microsoft.com/en-us/windows/apps/design/controls/swipe) for long lists with one to three common actions. Swiping right could complete, and swiping left could show Due and Delete as buttons to tap. Keep it an extra, never the only way. Test it in the published build, since WinUI list items have behaved differently there. **Work:** M.

**13. Don't add a compact/touch setting.** Microsoft recommends either always being touch-friendly or switching by device. Norn's rows (49 px) and standard controls are already big enough, so a setting would add upkeep for little gain. **Work:** none.

---

## Surface screens

Effective size is the resolution divided by the scale. Resolutions are from Microsoft's specs; which scale a device starts at isn't in them, so all three are shown. The taskbar takes about 48 px of height.

| Model | Pixels | At 200% | At 175% | At 150% |
| --- | --- | --- | --- | --- |
| [Surface Pro 13-inch](https://learn.microsoft.com/en-us/surface/tech-specs/surface-pro-13inch-12thedition-intel) | 2880 × 1920 | 1440 × 960 | 1646 × 1097 | 1920 × 1280 |
| [Surface Pro 12-inch](https://learn.microsoft.com/en-us/surface/tech-specs/surface-pro-copilot-plus-pc-12inch-tech-specs) | 2196 × 1464 | 1098 × 732 | 1255 × 837 | 1464 × 976 |
| [Surface Go 4](https://news.microsoft.com/wp-content/uploads/prod/sites/664/2023/09/Surface-Go-4-for-Business-Fact-Sheet-1.pdf) (10.5-inch) | 1920 × 1280 | 960 × 640 | 1097 × 731 | 1280 × 853 |

**The small-windows thresholds suit these well:**

| Situation | Width | What you get |
| --- | --- | --- |
| Any Pro, landscape | 1098 or more | Full sidebar, list and pane together. *Seen at 1098, 1280 and 1440* |
| Pro 13-inch, upright, 200% | 960 | Icon sidebar, list and pane together. *Seen* |
| Pro 12-inch, upright, 200% | 732 | Icon sidebar, pane over the list. *Seen at 720* |
| Pro 13-inch, half the screen, 200% | 720 | The same. *Seen* |
| Go 4, upright, 200% | 640 | The same, with about 210 px of list showing. *Worked out* |

- **Height is the tighter limit.** On a 12-inch Pro in landscape at 200%, the pane has to scroll to reach Delete task, and the keyboard could leave about half the screen. That's why finding 3 matters most there.
- **The window used to open at 1200 × 780 real pixels,** which is only 600 × 390 effective px at 200%. The small-windows work fixed that.

## What already works well

- **Scrolling and tapping don't get mixed up.** Dragging the list scrolls without selecting or opening anything, even when the drag starts on a checkbox. *Touched.*
- **The pane scrolls from anywhere,** including drags that start on Due, Title or a priority circle, without opening or changing them. *Touched.*
- **Press-and-hold opens the task menu,** on the row or its checkbox, and selects the task. Its items are about 37 px high and 232 wide. *Touched.*
- **Quick add is at the top,** clear of the keyboard, and goes the width of the window. *Seen.*
- **These sizes are already good:** task rows (49 px high), calendar days (40 × 40), priority circles (44 × 48), sidebar entries (252 × 36) and the pane's pickers (261 × 32). *Measured.*
- **Deleting asks first,** with Cancel as the default, so a stray tap is harmless. *Code.*

**Not tested:** touch scrolling inside the categories, undo history and notifications flyouts, which each have a scrolling list of their own. The code has no sign of trouble.

## Suggested order

| Step | Findings | Why |
| --- | --- | --- |
| **1. The grip** | 1 | **Done**, apart from the extras |
| **2. Bigger targets** | 2, 5, 6, 7, 8 | **Done.** One pass over sizes, with the biggest gain for touch |
| **3. Visible actions** | 9, 10, 11 | **Done.** Small, and they help mouse users too |
| **4. Narrow sidebar** | 4 | **Done.** Builds on the small-windows work |
| **5. Keyboard** | 3 | Try it on a real tablet first |
| **6. Swipe** | 12 | Only if tablet use becomes regular |

Before step 5, 15 minutes with a real Surface would settle most of what's uncertain: complete ten tasks in a row, edit notes upright and in landscape, resize the pane, and rotate the device with a task open.
