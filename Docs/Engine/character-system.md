# Character System

**Status:** Implemented (`Core.Characters.CharacterSystem`, `GameState.Characters`)
**Layer:** ENGINE mechanism; the GAME defines roles, traits and what they do

## Purpose

Grand strategy games are full of people: rulers, heirs, generals, admirals, advisors, governors. They share a
shape. Each person has a stable id the data and scripts name them by, belongs to a country (or nobody yet), comes
into and goes out of play, holds posts, has traits, and carries script state. The engine keeps that shape. Each game
decides what the posts and traits mean.

## Model

A character has:

- **Key:** the data's id (`"GER_erwin_rommel"`), unique. `Find(key)` gives the int id.
- **Id:** an int, 1 and up in creation order, never reused. 0 means none.
- **Country:** the country that has recruited them, 0 when nobody has. `Of(country)` lists a country's
  characters in id order.
- **Status:** `Alive`, `Retired` or `Dead`. Leaving play ends every role they hold, and a character out of play
  can't take one. The record stays, because history and scripts still name them.
- **Roles:** interned names the game picks (`"country_leader"`, `"army_chief"`, `"general"`). Each role is either
  only held in reserve or **active**, meaning the character holds the post now: rules, is hired, commands.
  Several roles may be active at once. `FirstActive(country, role)` gives the ruler, for example, and
  `WithRole(country, role, activeOnly, list)` gives the candidates.
- **Traits:** interned names, each under a role or under none (0, the person's own). Removing a role removes
  its traits.
- **Flags:** interned names, the person's script state.

`Intern(name)` turns a role, trait or flag name into an id, and `Name(id)` gives the name back. `NameId(name)`
looks a name up without adding it.

## What stays in the game

- What each role means and who may take it (an ideology for a ruler, a slot and a cost for an advisor). The game
  keeps this beside the character id.
- What a trait grants (modifiers, skills). The game sums active characters' traits into its own modifier
  totals.
- Portraits, names and localisation.
- When characters are created: from data at the start, or from scripts during play.

## Determinism and events

Ids come in creation order, and lists are kept in id order. Every machine that creates the same characters in the
same order therefore agrees on them. State changes only from commands or the simulation tick, like other game
state. Every change emits `CharacterChangedEvent` (character, country, kind of change, and the role, trait or flag
it was about), so the UI and the game's modifier totals can follow.

## Save and load

`SaveState` / `LoadState` write the name table and every character (key, country, status, roles, traits,
flags). `SaveManager` saves them as the `CharacterSystem` section. The game's own data per character (role
details, skills) is the game's to save.

## Files

- `Scripts/Core/Characters/CharacterSystem.cs`: the system and `CharacterChangedEvent`.
- `Scripts/Tests/EditMode/CharacterSystemTests.cs`.
