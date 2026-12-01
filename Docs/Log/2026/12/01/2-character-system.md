# Character system

**Date:** 2026-12-01
**Area:** Core (`Core.Characters`)

## What

A registry of a game's people ([character-system.md](../../../../Engine/character-system.md)): key and id,
recruiting country, status, roles held or in reserve, traits under roles, flags. It lives on `GameState`, is saved
with the other systems, and emits `CharacterChangedEvent`.

## Why

A game built on the engine kept its people in three unconnected places: rulers as a name per ideology in political
data, advisors converted into plain modifier bundles, and generals in their own commander list. Scripts need one
person behind all three ("retire this character", "does the ruler have this trait", "promote this general to
advisor"). That shape (a person with posts, traits and script state) is common to grand strategy games. The
engine had no place for it.

## Decisions

- **Roles and traits are interned names, not engine enums.** The engine can't know a game's posts. Interning
  keeps the checks to integer comparisons.
- **A role is held or in reserve (`SetActive`).** "Who rules", "who is hired" and "who commands" are the same
  question: which of the country's characters holds this role now. One index answers all of them.
- **Traits sit under a role.** The same trait name can mean different things for a ruler and a general, and
  losing a post loses its traits.
- **Ids are never reused, and lists stay in id order.** This keeps the system deterministic for lockstep
  multiplayer, and keeps references in saves and scripts stable after a character dies.
- **Managed collections, not NativeCollections.** There are thousands of characters, not millions, and they are
  read by scripts and UI rather than Burst jobs.
