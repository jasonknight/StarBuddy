# StarBuddy — Quick Guide

StarBuddy reads your Star Citizen contract screens and plans efficient
hauling routes. It is a transparent overlay — leave it open while you play.

## Hotkeys

- **Ctrl+Shift+G** — Grab + read whatever is on screen
- **Ctrl+Shift+O** — Show / hide the overlay

## Workflow

### 1. Set your location

Open the in-game **Starmap**, then press **Ctrl+Shift+G**. StarBuddy reads
where you are — used by the "From here" route filter.

### 2. Scan contracts

Open the **Contract Manager** (Hauling). Click each contract in turn and
press **Ctrl+Shift+G** on each one. Every grab is stored once; re-grabbing
the same contract just updates it.

### 3. Pick your ship

Tap a ship button (Railen, Iron, Assault, C2) to set your cargo capacity.
Routes are capped to fit what you can carry.

### 4. Find routes

Click **Find Routes**, then **Regen** to compute. Optionally toggle first:

- **Loading Docks only** — keep routes whose stops all have a cargo dock
- **From here only** — keep routes that start at your current location

Routes rank by crossover (loops first). Click a card to pin it as your
**Route Chain** on the HUD.

### 5. Accept & track

Travel to a pinned pickup location, open the contract in-game, and grab the
**Accept** screen (the one showing Name / Reward / Pickup). 

The system is designed to treat Name + Reward + First Collect Location as a kind of "ID".

#### How to do it fast

1. Just scroll the list and look at only the reward amount, they are fairly unique.
2. Once you find one with the right reward, check the name on the contract
3. If all of those match, double check the start location

Be sure to wait for the full contract details to load. If you try to screen grab and there is an error
the screen will flash red. Sometimes you have to click another contract, then click back
onto the one you want to grab 2-3 times if there are bugs. These are problems with
Star Citizen, not the app.

The contract moves into **Accepted** and is ticked in the chain. Mark stops or
contracts **Done** as you clear them.

### 6. Plan cargo stowage

With contracts accepted, open the **Cargo Stowage** planner (the grid
button). 

1. Orient yourself to look at your ship or cargo grid
2. Press F1 so your mouse doesn't move around.
3. Open the planner
4. Click capture, you have four seconds to orient yourself to be looking at your grid
5. It's kinda janky, so keep trying, you'll get the hang of it


## Tips

- **A+ / A-** resize the whole HUD; **▲** rolls a section up or down.
- **Clear Stored / Active / All** wipe the contract stores.
- The **screenshots** link (bottom) opens your grab folder.
- **DBG** shows the raw parse output when a grab looks wrong.
