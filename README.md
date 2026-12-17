# SE2BuildPlannerMP

Space Engineers 2 prototype plugin: Space Engineers 1's build planner. Queue the components that unfinished or projected blocks still need, then pull them from your conveyor network into your inventory with one click at a conveyor port.

## Before you run it

This is a prototype plugin, not part of the game. A plugin is code that runs inside Space
Engineers 2 with the same access to your PC as any program you start, and it is not signed or
checked by anyone. Only run it if you trust where you got it from, and back up any
save you care about first.

**Playtests:** plugins should ideally not be used in Keen's playtests, because they can interfere
with the data Keen collects there. If you use them in a playtest anyway, that is at your own discretion.

## Download and install (no building needed)

**Needs greensutil:** this plugin requires `GreensUtil.dll` (greensutil, GreenDAS's shared helper plugin). GreensUtil is a **separate plugin and is not in this zip**: download it from **[GreensUtil releases](https://github.com/GreenDAS/GreensUtil/releases/latest)** and put `GreensUtil.dll` **first** in `-plugins:`, ahead of this plugin.

**This build is untested in game.**

This copy is for the Space Engineers 2 **multiplayer playtest**, which is its own app in your
Steam library.

You only need the plugin zip below. The source code is separate: get it from the green **Code**
button if you want it (see [Build it yourself](#build-it-yourself)).

1. Download **[SE2BuildPlannerMP.zip](https://github.com/GreenDAS/SE2BuildPlannerMP/releases/latest/download/SE2BuildPlannerMP.zip)**. It holds only the plugin, no source code.
   (It's also on this repo's [Releases](https://github.com/GreenDAS/SE2BuildPlannerMP/releases) page, on the right.)
2. Unzip it anywhere. Keep `SE2BuildPlannerMP.dll` and `0Harmony.dll` together in the same folder.
   The plugin needs Harmony next to it, and it is built on **greensutil** (`GreensUtil.dll`), a small
   shared helper plugin used by all GreenDAS plugins. greensutil is not in this zip: download it
   separately from [GreensUtil releases](https://github.com/GreenDAS/GreensUtil/releases/latest) (once, for all GreenDAS plugins).
3. In your Steam library, right-click the Space Engineers 2 playtest, choose **Properties**, and in
   **Launch Options** add the full paths to both DLLs, **GreensUtil.dll first**:
   `-plugins:"C:\full\path\to\GreensUtil.dll;C:\full\path\to\SE2BuildPlannerMP.dll"`
   To run several plugins at once, list every DLL inside one `-plugins:"..."`, separated by
   semicolons, with GreensUtil.dll listed once, first. If greensutil is missing, Build Planner stays
   off and its log says "put GreensUtil.dll first".
4. Start the playtest from Steam.
5. Load a world (use a COPY of a save while testing). Aim at an unfinished block or a projected (hologram) block with your hand welder and press Right Mouse. Then walk to a conveyor port or a cargo container on the same network and press Middle Mouse.

## What it does

- **Queue** (Right Mouse, holding a hand welder): aimed at an unfinished block, queues the components it is still missing (full cost minus what is already installed, and minus the parts a welder already put into the block when your welder's own display shows them; otherwise a close estimate that may ask for a few parts too many). Aimed at a projected/hologram block, queues its full cost. Max 16 blocks (`QueueLimit` in planner.json). Like SE1, every click adds another entry, so right-click the same block (or hologram) 5 times to queue 5 of it. **Ctrl + Right Mouse** on a block (or hologram) removes the most recent queued entry of that block type ("Removed X").
- **Not saved**: the queue lives only while you play. It is emptied when you leave the world, and nothing is written to disk or into your save.
- **Withdraw** (Middle Mouse at a conveyor port or any block with a conveyor-connected inventory): pulls the queued components from every inventory connected to that port over conveyors into your inventory, until it is full. It uses the same request as dragging items in the game's inventory screen, so the game checks it the same way. By default it only pulls what you don't already carry. Queue entries that are fully covered by what you now carry are removed.
- **Withdraw, keep queue** (Ctrl + Middle Mouse): pulls one full set of everything queued every time, ignoring what you already carry, and the queue stays - press it repeatedly to keep pulling more.
- **Send to assembler** (Shift + Middle Mouse at a port, like SE1): queues one set of everything in the planner into production on that grid (the aimed block first if it is an assembler; another is tried if one's queue is full), using the same request as the game's production screen. What you already carry is taken off first. **Shift + Ctrl + Middle Mouse** queues 10 sets. The planner queue is unchanged. Components no assembler there can make are listed.
- **Clear queue** (Numpad -). **Remove last queued block** (Numpad 0). **Show/hide the panel** (Numpad +).
- A small panel on the right lists the queued blocks and each component as carried/needed, plus short messages ("Queued X", "Queue full", "Pulled N items. Missing: ..."). It hides itself in the Esc menu, on loading screens and in the main menu.
- Depositing: SE2 already has its own "deposit non-essential items" action at conveyor ports, so the plugin doesn't add one.
- The game's own right/middle-mouse action is only blocked when the planner handled that press.

## Keys

- Right Mouse - queue the aimed block's missing components - `queue`
- Middle Mouse - withdraw queued components at a port - `withdraw`
- Ctrl + Right Mouse - remove one queued entry for the aimed block; Ctrl + Middle Mouse - withdraw but keep the queue - `modifier` (default `Keyboard::Control`)
- Shift + Middle Mouse - send the queue to an assembler (with Ctrl: 10 sets) - `produceModifier` (default `Keyboard::Shift`)
- Numpad - - clear the whole queue - `clearQueue`
- Numpad 0 - remove the most recently queued block - `removeLast`
- Numpad + - show/hide the planner panel - `toggleHud`

To rebind, create `keys.json` next to `SE2BuildPlannerMP.dll`, e.g. `{"withdraw": "Mouse::Middle", "modifier": "Keyboard::Alt"}`. Key names use the game's format (`Keyboard::X`, `Mouse::Right`, `Mouse::Middle`). If you rebind queue/withdraw away from the mouse, set `SwallowOnQueue` / `SwallowOnWithdraw` in planner.json to `[]` so no game action is blocked.

## Settings (planner.json, next to the DLL; written with defaults on first run)

- `QueueLimit` (16) - max queued blocks.
- `QueueTools` ("welder") - what you must hold to queue: "welder" (any hand welder, SE1 behaviour), "welderOrEmptyHands", or "any".
- `SubtractCarried` (true) - plain withdraw only pulls what you don't already carry (Ctrl + withdraw always pulls a full set).
- `AnyInventoryBlockIsPort` (true) - any block with a conveyor-connected inventory counts as an access point, not only conveyor ports.
- `SpreadProduction` (true) - Send to assembler splits each component evenly across every conveyor-connected production block on the grid that can make it (all assembler types, refineries...); a block with a full queue passes its share to the others. false = fill the first one that accepts.
- `ShowHud`, `HudRight`, `HudTop`, `HudFontSize`, `NotificationSeconds` - the panel.

## Playing together

- **No host plugin needed.** Only the players who want the planner run it; the host and the other players don't need it.
- It works the same for a guest, for the host and in single player: everything happens in your own game, through the same requests the game's own terminal sends (pulling items, queueing production). The game checks each one exactly as if you had clicked it in the terminal.
- Each player has their own queue, kept only in their own game while they play.
- Pulling and sending to assemblers wait for the game to answer, so a short delay (about your ping, a little more on big grids) is normal. Press once and wait for the message.

## Turn it off

Start the game normally from Steam (without the `-plugins:` argument, and remove it from Launch Options if you added it). Nothing is saved into your world, and the plugin keeps no queue files.

## Known limits

- Prototype for the peer-hosted playtest (one host, up to 3 guests). Not tested on dedicated servers.
- Projected blocks are queued at full cost.
- Pulling and production follow the game's own terminal rules: whatever the game would let you take or queue from that port, the planner can; whatever it refuses, the planner can't either.
- The parts a welder already put into a block are only known while your welder is aimed at that block. Queueing without that (for example right after equipping the welder) uses an estimate from the block's build progress.
- Aiming at a block with an inventory but no conveyor port uses that block's first conveyor connection; if a pull from other containers is refused there, use a real conveyor port.
- Built against the multiplayer playtest 4.2 and kept compatible with retail 4.1. A game update can break it.

## Logs

- Plugin: `%APPDATA%\SpaceEngineers2\BuildPlannerMP\BuildPlannerMP.log` (one file, started fresh each launch)
- greensutil: `%APPDATA%\SpaceEngineers2\GreensUtil\GreensUtil.log`
- Game: `%APPDATA%\SpaceEngineers2\Temp\Logs\` (search for "Plugin NOT loaded" if nothing happens)

## Third-party

Uses [Harmony](https://github.com/pardeike/Harmony) (`0Harmony.dll`), MIT licence - see
`0Harmony-LICENSE.txt`. Needs greensutil (`GreensUtil.dll`, by GreenDAS), MIT licence, installed
separately from its [releases](https://github.com/GreenDAS/GreensUtil/releases/latest).

## Build it yourself

You only need this if you want to change the code: the plugin zip above already has a built copy.

1. Install the Space Engineers 2 multiplayer playtest from Steam. The build uses the game's DLLs
   from your own install; none are included in this repo.
2. Install the [.NET SDK](https://dotnet.microsoft.com/download), version 9 or newer
   (the game runs on .NET 9).
3. Download this repo (green **Code** button, then **Download ZIP**, or `git clone`), open
   PowerShell in its folder and run this, with your own Steam library path:

   ```powershell
   dotnet build -c Release -p:Game2Dir="C:\Program Files (x86)\Steam\steamapps\common\SpaceEngineers2Playtest\Game2"
   ```

   Give the playtest's path: without it, the build finds the regular game instead, and a DLL
   built against the regular game may not load in the playtest. The build also needs greensutil's
   DLL: by default `..\GreensUtil\bin\Deploy\GreensUtil.dll` (build greensutil first, or take it from
   its [releases](https://github.com/GreenDAS/GreensUtil/releases/latest)), or pass
   `-p:GreensUtilDll="C:\path\to\GreensUtil.dll"`. `SE2BuildPlannerMP.dll` and
   `0Harmony.dll` appear in `bin\Release\`. Use them like the files in the plugin zip.

Handy scripts in the repo:

- `run-game.ps1` builds, deploys a copy to `bin\Deploy` and launches the game.
- `publish-release.ps1 -Version <x.y.z>` builds the plugin zip and publishes it as a GitHub release.
- `package.ps1` makes a shareable zip in `dist\`.

## Unofficial plugin and credits

This is an unofficial, fan-made plugin for Space Engineers 2. It is not made, endorsed or
supported by Keen Software House. Space Engineers 2 and its game code, assets and trademarks
belong to [Keen Software House](https://www.keenswh.com/).

The project was started from Keen's SE2 prototype plugin scaffold (the PrototypeEngineers
skill in [Se2PrototypeHubandSkill](https://github.com/KeenSoftwareHouse/Se2PrototypeHubandSkill)),
including the vendored `SE2Core\` folder (MIT licence, (c) Keen Software House s.r.o.; see
THIRD-PARTY-NOTICES.txt), and has been modified. This repository contains no
game files, game assets or decompiled game code: the game's DLLs are referenced from your own
Steam install at build time.

## Licence

The plugin's own code is MIT-licensed: see `LICENSE`. Keen's `SE2Core\` and template scripts keep their own MIT licence (`THIRD-PARTY-NOTICES.txt`).
