# Hegemon: the strata interests rework and innovations

**Date:** 2026-12-13
**Area:** Game (`Assets/Game/Scripts/Innovations/`, Works, Politics, Military, AI, UI). Design: `Assets/Docs/Game/innovations.md`

## What

- **Interests rework:**
  - `patronage`: outlays name it negatively.
  - `thrift` now reacts to the levy (`HegemonWorks.LevyShare`): all spending past `levy_free` (60%) of income.
  - `tradition` is a new interest.
  - Policy options can be `locked: true`, unlocked by the effect `{ policy, unlock }`.
- **Innovations** (`HegemonInnovations`, `InnovationDefinitions`, `InnovationCommands`, `InnovationScripting`, `InnovationBridge`):
  - Familiarity is kept per [country × innovation]. It grows monthly from: neighbours and enemies who have adopted it; our people of its culture groups (`peoples`, full at a tenth of us); provinces making its goods; `base`; and events.
  - Adoption is a bit mask per country.
  - The start state comes from each country's primary culture group or tag (`start`, `known_by`).
  - Adoption cost: capital + resistance × Σ max(0, −appeal) × weight share. On adoption, Influence moves for 10 years through `strata.Modifiers`.
  - Pressure: Expectation a year for champions while an innovation is known and not adopted (`IStrataEffects`).
  - Hooks: `IEconomyEffects` (country tax and production), `SiegeFactor` (`ArmySieges`), `AttackFactor` (`HegemonArmies.Power`, by unit key), `WorksCostFactor` (`HegemonWorks.Cost`).
  - Gates: works `requires.innovation` (`Allowed`) and policy options `requires.innovation` (`CanSetPolicy`), both explained with `NeedText`.
- **AI:** `AIInnovations` runs monthly. It scores by income, the armies, and the strata (weight share × Discontent), less capital, and keeps a reserve.
- **UI:**
  - `HegemonInnovationsPanel` (top bar INNOVATIONS) with `InnovationsStyle.uss`; prototype in `Tools/prototypes/innovations_panel/`.
  - `InnovationAlerts` (`alert_innovation.png`, an oil lamp, in `Tools/ui`). The top bar tab turns red while one can be adopted.
- **Data:** `Tools/hegemon_innovations.json5` (11 innovations), plus a Basilica work and a Gladiatorial Games option.

## Decisions

- Two steps (known, adopted), because adoption is where the politics lives. There is no research points screen.
- Gate only what is historically new for Rome (stone theatre, basilica, grain tithe, the dole, scenic and gladiatorial games); Rome starts with roads, aqueducts and walls.
- Strata initiatives and demands about innovations, bans, and navies wait.
