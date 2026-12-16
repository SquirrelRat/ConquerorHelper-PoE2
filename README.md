# ConquerorHelper

Tells you which troops to send into a Conquerors battle, and where to put them.

![ConquerorHelper marking up the army window](screenshots/hero.png)

> The repository is named ConquerorHelper-PoE2 to keep it apart from Path of Exile 1
> plugins. It works with Path of Exile 2 only.

## Picking your army

Open the army window with a mission selected. ConquerorHelper reads your army, the troops
waiting in reserve and the enemy you are about to face, works out the setup it would send,
and walks you through it one move at a time.

- The move to make first is lit orange: its destination slot, the stack it comes from, and a
  dashed line between the two.
- Every other move fades back. You can still trace it by colour: its number tile keeps the
  same colour on the army slot and on the reserve portrait.
- A slot that already matches the plan fades back with a green tint.
- Reserves the plan does not use go dark. Reserves it does use stay bright.
- The line at the top names the current move, for example "Move 1 of 3: Ezomyte Sharpshooter
  (98) to Army slot 7".
- The bottom right tells you where you stand: below the required power, too weak, a thin
  margin, or stronger than the enemy.
- Click the Filter chip (bottom strip, right of the strategies) to cycle All, Melee, Ranged,
  Support and Daze. Non-matching portraits go dark while a filter is on.
- When you pick a squad up, a line runs from your cursor to its slot and follows the mouse.
  Click the slot to place it. Click the squad back down to leave it where it was.
- If the plan only wants part of a stack, steps appear under the window. They say which slot
  to shift-click, how many to split off, and where to put them.

![One move lit orange, the rest faded back with colour-coded numbers](screenshots/planner-detail.png)

You can plan with just the army window open. It remembers the last mission you looked at,
so the map can stay closed.

## Althea's army

After the quest that unlocks her, Althea gets eight slots of her own in the army window.
Troops you put there leave your reserves. She runs waystones on the atlas by herself over
time and slowly loses troops as she goes.

Click the Althea button at the top right to turn her loadout guidance on. It only ever
suggests troops your current battle plan does not want. Your army gets first pick and hers
gets what is left. Suggested stacks carry the number and colour of the slot they belong in,
9 to 16 after your own 1 to 8.

![Althea toggle showing troops lost since the baseline](screenshots/althea-toggle.png)

![Althea slots numbered 9 to 16](screenshots/althea-slots.png)

Her strength is the usual sum of troop power times count. The tracker remembers her troops
from the first time it sees them and shows losses after that, so you can see what her runs
have cost.

## During the battle

Each cell of the battlefield gets a badge with the squad standing there, what it will hit
and how much it expects to lose, for example "We Lose 12%". The next placement pulses.
While you carry a squad, the line runs to the cell it belongs in.

![Battle badges over the grid](screenshots/battle.png)

![Carrying a squad, with the line leading to its cell](screenshots/carry.png)

## The five strategies

| Strategy | What it goes for |
|---|---|
| Balanced | Wipes the enemy at a fair trade. |
| Minimise Losses | The cheapest wipe in troops. |
| Maximum Damage | The most damage dealt, whatever it costs. |
| Fastest Kill | The quickest wipe. |
| Protect Squads | Wipes without wiping out any squad of yours. |

Pick one from the row along the bottom of the army panel, or in the settings. The plans for
all five are worked out together, so switching is instant.

## How it predicts a fight

Every troop is fought as its own body of soldiers, with the life and damage it has in the
game files. The fight is played out over several rounds, with traits, resistances and the
lane a squad stands in taken into account. Shield troops shrug off arrows, fire casters hit
anyone weak to fire, dazers stop the units across from them. Troops that come back after
the battle count for less, because losing them costs you nothing. Melee goes in front and
ranged troops stay in back. Supports sit in back too, and only spill forward when the back
row is full.

After a battle it writes down what it predicted next to what actually happened in the HUD
log, which is how the numbers get tuned.

## Settings

Press F12 and open ConquerorHelper. The settings use the same panel as the other squirrelrat
plugins, with tabs down the left and one page at a time.

General holds the on/off switch, the five strategies, and a few tuning options:

- Line-break penalty is how much it dislikes melee squads in the back row and ranged squads
  in the front.
- Loss weight is how heavily Balanced counts a troop you lose.
- Combat rounds is how long a fight is played out while it plans.
- Cap dealt at enemy strength stops overkill from looking like a better plan than it is.

Display holds animations, the move arrows, the breakdown panel and line thickness.

Colours holds the four overlay colours.

The breakdown panel is off by default. Turn it on when you want the working out: every
squad's target, damage and expected losses, plus the totals for the plan.

## Installation

1. Copy the `ConquerorHelper` folder into `ExileCore2/Plugins/Source/`.
2. Start or restart the HUD. It compiles the plugin itself.
3. Press F12, open ConquerorHelper and tick Enable.

Needs ExileCore2 and Path of Exile 2. It reads the game and draws on top; it never clicks
for you.

---
squirrelrat
