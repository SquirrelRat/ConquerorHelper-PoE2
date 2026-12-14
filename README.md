# ConquerorHelper

Tells you which troops to send into a Conquerors battle, and where to put them.

![ConquerorHelper marking up the army window](screenshots/hero.png)

> The repository is named ConquerorHelper-PoE2 to keep it apart from Path of Exile 1
> plugins. It works with Path of Exile 2 only.

## Picking your army

Open the army window with a mission selected. ConquerorHelper reads the army, the troops
waiting in reserve and the enemy you are about to face, works out the setup it would send,
and marks it on the portraits.

- A slot that already matches the plan fades back with a green tint.
- The move to make first is tinted orange.
- Every other move gets its own colour, with a curved line from the squad's portrait to the
  slot it wants. The line for the move in focus has dashes running toward the slot; the
  rest are plain lines.
- A small number on a portrait is the slot that squad belongs in.
- The letters R, M, S and D on a portrait mean ranged, melee, support and dazes.
- When you pick a squad up, a small tag follows the cursor and a line leads to where it
  should go. Click the slot to place it. Click the squad back down to leave it where it was.
- If the plan only wants part of a stack, the number to select in the split box is shown
  over it.

You can plan with just the army window open. It remembers the last mission you looked at,
so the map can stay closed.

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

Pick one in the panel next to the army, or in the settings. The plans for all five are
worked out together, so switching is instant.

## How it predicts a fight

Every troop is fought as its own body of soldiers, with the life and damage it has in the
game files. The fight is played out over several rounds, with traits, resistances and the
lane a squad stands in taken into account. Shield troops shrug off arrows, fire casters hit
anyone weak to fire, dazers stop the units across from them. Troops that come back after
the battle count for less, because losing them costs you nothing. Melee in front and ranged
behind is preferred, but the plan will break that preference when the trade is clearly
better.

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
