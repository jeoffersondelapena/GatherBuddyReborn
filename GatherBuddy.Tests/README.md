# Tests for the fork's own logic

```bash
dotnet test GatherBuddy.Tests/GatherBuddy.Tests.csproj
```

Runs on the Mac in under a second, outside the game: nothing here can touch a running game window.

The plugin itself cannot be loaded by a test. It targets Windows and reads the game's memory, so the fork keeps its
rules in `GatherBuddy/ForkLogic/`, in files that use no game or plugin types, and this project compiles those same
files. The plugin's code calls them with the game's data; the tests call them with made-up data.

What is covered:

- `ListStateRules`: which gather lists are on and which items are unticked, per character; a character's file is only
  written from the state that was loaded for that character; the list file both game windows share is written only when
  the lists changed or its last write failed.
- `QueueRules`: putting a recipe off to the end of a run (the loop that once froze the game), skipping within a bound,
  queueing every producer of a material before its consumer, and which class makes a shared material.
- `CharacterSettingsRules`: a character's own mount beside the shared setting.
- `RepairRules`: which gear categories an after-run repair covers, when a run counts as over, which mender when one is allowed, and
  whether the character can repair every worn piece by hand (dark matter grade and count, repair class level) with the pause line
  it gets when it cannot.
- `TextRules`: the chat lists, the solver's "no solution" against a real failure, the XIV Doctor note line, and the
  note for a settings or list file the plugin could not take or keep as saved, which only grows.
- `GatherLevelRules`: the level a stop line names is exactly the lowest the gathering filter lets through, and how the
  line reads for one item and for several.
- `KeepRules`: the two kinds of Keep mark (orange: what a paused run still needs; green: what a run crafted, gathered or bought):
  HQ and collectable ids, each run's own count on a shared item, a run marking again or ending changing only its own
  marks, marks shrinking with what leaves the bags (oldest run first), what a run made, and the tooltip and chat wording.
- `SafeFile`: a file shared by two game windows is swapped in whole, never read half-written, and one that the other
  window is putting in place at that moment is waited for.
- `SettingNodes`: each setting the fork adds still has its node in upstream's settings schema, read from
  `GatherBuddy/Config/Configuration.cs` as text. Without a node the plugin does not load, and the node is where the
  settings checker looks for the value in the settings file.

What is not covered: anything that needs the game (reading levels, the logs, inventory, driving the crafting window).
That is still checked by running it, and by the fork's per-character trace file.

A new fork rule goes into `ForkLogic` with a test beside it here. The upstream-sync workflow runs this suite after
each rebase and publishes nothing if it fails.
