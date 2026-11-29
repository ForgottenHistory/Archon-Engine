# Recording Cost Measured and Cut
**Date**: 2026-11-29
**Session**: 2
**Status**: ✅ Complete (compiles; not yet play-tested)
**Priority**: Medium

---

## Goal

Keep session recording on all the time. A game reads its sessions through recordings, so recording has to stay
cheap. Its cost should be visible in the recording itself, not guessed.

## Problems Found

### No breakdown of the recorder's cost
A game could time `SessionRecorder.Record` as a whole (about 8.5 ms per game day in peacetime on a 1,000-division
game, 17 ms in a large war), but nothing said which source, the flush or the built-in rows cost what.

### Work repeated every row or every tick
- `RecordingTable.Row` formatted the date string again for every timed row, so a war with thousands of battle rows
  an hour formatted the same date thousands of times.
- `ProvinceControlSource` compared every included province every tick, even in the hours when nothing changed hands.

## What Changed

- **Cost note.** `SessionRecorder` times each source's `Record` (by type name), the daily flush, and the built-in
  note and command rows. Once a game week it writes a `recording` / `cost` row to notes.tsv:
  `"12.3 ms this week: DivisionsSource 4.1 flush 2.0 notes 1.5 ..."`, most first.
- **Date once per tick.** `Date` is cached for the current tick.
- **ProvinceControlSource** returns early while `ProvinceSystem.OwnershipVersion` and `ControlVersion` are unchanged.

## Notes

- Game sources follow the same rule: check daily-changing values once a day, compare values (tuples) before
  formatting a row, and reuse collections across ticks.
- See `Docs/Engine/session-recording.md` (Design notes: Cost, Measured cost).
