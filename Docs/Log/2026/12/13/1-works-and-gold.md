# Hegemon: public works, outlays and the strata's interests

**Date:** 2026-12-13
**Area:** Game (`Assets/Game/Scripts/Works/`, Economy, Strata, Politics, AI, UI). Design: `Assets/Docs/Game/works_and_gold.md`

## What

- **Interests:** `interests` in `Tools/hegemon_strata.json5`: a list of interests, plus each template's weights.
  - `StrataDefinitions.Interests` holds the list; each template's weights are `StratumTemplate.Interests`.
  - `StratumTemplate.Appeal` gives a thing's appeal to a template: the sum of interest × weight.
  - `ReadInterests` parses an `{ INTEREST: WEIGHT }` block for any system.
  - Content speaks to interests and never to strata by name, so every country's strata react.
- **`HegemonStrata.MembersIn(country, province, into)`:** each template's members in one province, for effects that are local.
- **Economy:**
  - `IEconomyEffects.ProvinceProductionFactor` is new; Policies and Settlement return 0.
  - `SpendingLedger` keeps 12 monthly slots per country and kind, each stamped with its absolute month, so recording needs no reset and the order systems record in doesn't matter.
  - `HegemonEconomy.Spend(c, gold, Spending)`, `Refund`, `SpentYear`, `CivilYear`.
  - Army upkeep is now recorded under `Spending.Army`.
- **Works** (`HegemonWorks`, `WorksDefinitions`, `WorksCommands`, `WorksScripting`, `WorksBridge`):
  - A province's finished works are a 64-bit mask; at most one work is under construction there.
  - Upkeep is paid monthly. When it goes unpaid the country's works are neglected and give no effects or Influence.
  - Effects: tax, production and manpower factors. Walls levels add to `ArmySieges.Walls`, capped at the top level; Stone Walls are refused where the walls are already at the top.
  - Influence per stratum: appeal × the share of the stratum's members in the province × 0.5, summed over works and capped at ±15. On completion, 30% of a gain becomes Expectation.
  - Spending moves strata as well: the `works` interest × building spending over income, minus the `thrift` interest × civil spending over income, × 8.
- **Outlays:**
  - A policy option's `upkeep` is a share of income a year, paid monthly. When unpaid, the option lapses and gives nothing.
  - An option's `interests` add Influence: appeal × `rules.interest_influence` (0.6).
  - New policies Public Grain and Public Games. They have no `when`, so every country with strata has them.
- **Content:** condition `has_work` (count), effect `work` (most populous province that allows the work), condition `gold`. HegemonEvents waits for `HegemonWorks.ScriptingRegistered`.
- **UI:** `ProvincePanelWorks` adds the WORKS section, a Build/Cancel button, and the works list beside the panel. The list sits inside the works section, positioned absolutely at `left: 100%`. Each row's tooltip shows its cost, upkeep, effects and the Influence per stratum.
- **AI:** `AIWorks` runs monthly, at peace. It keeps a reserve of its armies' and works' upkeep, builds at most 2 at a time, and picks by readable reasons: gold return, and Influence weighted by Discontent.
- **Prototype:** `Tools/prototypes/works_sim/sim_works.py`, about 10 s for 100 years.
- **Economy panel** (`UI/HegemonEconomyPanel.cs`, `EconomyStyle.uss`, designed by a subagent in `Tools/prototypes/economy_panel/`):
  - A top bar ECONOMY tab. It turns red on a negative balance, neglected works or a lapsed outlay (`Pressed`, allocation-free because the top bar asks every frame).
  - Treasury and balance (standing costs only: new works come from the treasury), the strip, income with the factors (province factors folded in through `SourceGains`), costs, the strata gold moves, and the provinces richest first.
  - The panel is rebuilt only when a stamp built from the systems' versions changes; the treasury figure refreshes every frame.
  - New APIs: `HegemonWorks.WorksInfluence/BuildInfluence/ThriftInfluence/ProvinceUpkeep`, `HegemonPolicies.OutlayInfluence`, `HegemonArmyMap.LookAtProvince`. Every left-side panel now closes the Economy panel when it opens.

## Decisions

- **Where interests live:** on templates, not agendas. Policies, works and the economy already depend on strata definitions; agendas load later and are Rome content.
- **Works as political:** economic works barely pay in gold. Upkeep is 2–6% of cost a year, so a work's worth is the Influence and the effects.
- **A work's Influence follows where the stratum's members live**, so where a work is built matters, and urban works serve the urban strata.
- **Outlays as a share of income,** so they scale for every country without per-country numbers.
- **Not built yet:** the `country` requirement on works (it needs conditions parsed after every system registers); capital per year from works.

## Next

- Spoils from war.
