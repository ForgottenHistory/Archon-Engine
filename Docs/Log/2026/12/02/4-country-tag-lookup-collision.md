# Country tag lookup by tag, not by its 16-bit hash
**Date**: 2026-12-02
**Status**: ✅ Complete
**Priority**: High

---

## Problem

`CountryDataManager.GetCountryIdFromTag` looked tags up through a 16-bit hash, `(t[0] << 10) + (t[1] << 5) + t[2]`, kept in `tagHashToId`. Different tags can pack to the same value: `D02` and `COR` both give 5682 (`COS`/`D03` and `CPS`/`D13` collide too). The map kept whichever country was added last, so asking for one country silently returned the other: a game creating a country from tag `D02` got Corsica's id and started a war with it.

Nothing warned: no error, no duplicate check, and the wrong id is a valid country.

## Fix

- `CountryDataManager` keeps `Dictionary<string, ushort> tagToId`, filled with `countryTags` in `AddCountry`, cleared in `Clear`.
- `GetCountryIdFromTag` reads it. When its count differs from `countryTags` (a save load fills `countryTags` directly) it is rebuilt from `countryTags` first.
- The tag hash stays in the hot data and the save format; nothing looks countries up by it any more.

## Lesson

A hash is fine for packing data, but not as the key of a lookup that has to be exact, unless collisions are checked when keys are added. Three letters need 15 bits only for A-Z; tags with digits (dynamic or generated tags) need more, and the shift-and-add packing overlaps them with letter tags.
