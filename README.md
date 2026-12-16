# ConquerorHelper

Tells you which troops to send into a Conquerors battle, and where to put them.

![ConquerorHelper marking up the army window](screenshots/hero.png)

> The repository is named ConquerorHelper-PoE2 to keep it apart from Path of Exile 1
> plugins. It works with Path of Exile 2 only.

## Picking your army

Open the army window with a mission selected. ConquerorHelper reads your army, the troops
waiting in reserve and the enemy you are about to face, works out the setup it would send,
and walks you through it one move at a time.

- The first move to make is lit orange: its destination slot, the stack it comes from, and a
  dashed line between the two.
- Every other move fades back. Its number tile keeps the same colour on the army slot and on
  the reserve portrait, so you can still trace it.
- A slot that already matches the plan fades back with a green tint.
- Reserves the plan does not use go dark. Reserves it does use stay bright.
- The line at the top names the current move, for example "Move 1 of 3: Ezomyte Sharpshooter
  (98) to Army slot 7".
- The bottom right tells you where you stand: below the required power, too weak, a thin
  margin, or stronger than the enemy.
- The Filter chip on the bottom strip cycles All, Melee, Ranged, Support and Daze. Portraits
  that do not match go dark while a filter is on.
- When you pick a squad up, a line runs from your cursor to its slot and follows the mouse.
  Click the slot to place it, or click the squad back down to leave it where it was.
- If the plan only wants part of a stack, steps appear under the window. They say which slot
  to shift-click, how many to split off, and where to put them.

![One move lit orange, the rest faded back with colour-coded numbers](screenshots/planner-detail.png)

You can plan with just the army window open. It remembers the last mission you looked at,
so the map can stay closed.

## During the battle

Each cell of the battlefield gets a badge with the squad standing there, what it will hit
and how much it expects to lose, for example "We Lose 12%". The next placement pulses.
While you carry a squad, the line runs to the cell it belongs in.

If you would rather not click every squad in yourself, press F3 or click Autoplace above
the panel. The hotkey is rebindable in settings. It picks each squad up and puts it in its
planned cell, checking that each placement landed before moving on. Grabbing the mouse and
holding it away, pressing F3 again, clicking the chip, or starting the fight stops it.

![The Autoplace chip over the army panel](screenshots/autoplace.png)

![Battle badges over the grid](screenshots/battle.png)

## How it picks a setup

There is no strategy to pick any more. The old five-strategy selector has been removed, and
a solver chooses the setup for you with a single slider to tune the trade-off. The five
strategies mostly picked the same boards, since the power gates below decided the hard
fights and easy fights tied under every strategy, so choosing one by hand was a redundant
step.

First come the gates. The plan must reach the mission's required power, then climb to 125%
of the enemy's power. Below those gates it fields as much power as it can.

Above the gates it looks for a wipe first. Among wipes, and in fights it cannot wipe, it
trades damage dealt against troops lost. The Loss weight setting on the General tab is the
knob: how much extra each expected troop lost counts, on top of its health. Higher keeps
more troops alive; lower trades them for damage and wipes. Worst-squad losses and fight
length only break near-ties after that.

Unneeded troops get stripped. If a small fielding wipes just as well, it sends the small one
and leaves the rest in reserve.

By default it then spends about eight seconds trying thousands of other setups and keeps
the best one it finds. The best setup so far shows on screen while it works, with a count of
how many it has tried. A new setup only replaces the old one if the full check scores it
better, or the same with fewer troops sent. With only a few possible setups it can finish
sooner. Set Deep planner search to 0 seconds in General settings to go back to the quick
search.

The planner looks two rounds ahead while it searches, so its trade-offs are coarser than
the battle solver's. In a battle the full rounds setting applies.

## How it predicts a fight

Every troop is fought as its own body of soldiers, with the life and damage it has in the
game files. The fight is played out over several rounds, taking traits, resistances and the
lane a squad stands in into account. Shield troops shrug off arrows, fire casters hit anyone
weak to fire, dazers stop the units across from them. Troops that come back after the battle
count for less, because losing them costs you nothing. Melee goes in front and ranged troops
stay in back. Supports sit in back too, and only spill forward when the back row is full. A
back row is never sent out on its own: while the stock has a front squad to field, something
stands in front of it. With nothing but ranged troops left, they go out alone instead of
staying home.

After a battle it writes down what it predicted next to what actually happened in the HUD
log, which is how the numbers get tuned.

## Settings

Press F12 and open ConquerorHelper. The settings use the same panel as the other squirrelrat
plugins, with tabs down the left and one page at a time.

General holds the on/off switch and the tuning options:

- Line-break penalty is how much it dislikes melee squads in the back row and ranged squads
  in the front.
- Loss weight is how heavily the plan counts a troop you lose, on top of its health. Higher
  keeps more troops alive; lower trades them for damage.
- Combat rounds is how long a fight is played out while it plans.
- Deep planner search is how long the army planner keeps trying setups (8 seconds by
  default, 0 for the quick search).
- Cap dealt at enemy strength stops overkill from looking like a better plan than it is.

Display holds animations, the move arrows, the breakdown panel, line thickness and the
Autoplace hotkey (F3 by default).

Colours holds the four overlay colours.

The breakdown panel is off by default. Turn it on when you want the working out: every
squad's target, damage and expected losses, plus the totals for the plan.

## Installation

1. Copy the `ConquerorHelper` folder into `ExileCore2/Plugins/Source/`.
2. Start or restart the HUD. It compiles the plugin itself.
3. Press F12, open ConquerorHelper and tick Enable.

Needs ExileCore2 and Path of Exile 2. It reads the game and draws on top. Autoplace is the
exception: it clicks for you, only when you arm it.

---
squirrelrat
