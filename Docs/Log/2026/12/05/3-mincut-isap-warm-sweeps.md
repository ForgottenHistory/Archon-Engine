# MinCut: ISAP, flat arrays, warm solves for parametric sweeps
**Date**: 2026-12-05
**Session**: 3
**Status**: ✅ Complete
**Priority**: High

---

## Session Goal

**Primary Objective:**
- A game's defence-line search (a price sweep of min cuts over a large country's land) took half a second in one simulation hour. Make `MinCut` cheap enough for it, without changing any cut.

**Success Criteria:**
- The same flow and the same `SourceSide` as before for every solve.
- The sweep a fraction of its cost.

---

## What Was Slow

The sweep: 9 depths × 16 prices = 144 solves on ~1700 nodes and ~10000 edges, each from zero. Dinic ran ~16 phases a solve (one BFS of the whole graph each; paths from a source joined to every node are short but of many lengths), over `List<int>` adjacency with a recursive DFS.

---

## Changes

- **Flat arrays.** Edges in `int[]`/`long[]`, adjacency built as CSR at the first solve after `AddEdge` (edge order per node kept, so the search order and determinism are unchanged).
- **ISAP instead of Dinic.** One backward BFS a solve for distance labels, then local relabels with the gap rule. Iterative path stack; after a push it backs up to the first edge it filled.
- **Warm solves.** `Solve(s, t, warm: true)` goes on from the last solve's residual graph when no capacity went down since (it throws otherwise). `SaveFlow` / `RestoreFlow` keep a flow to go on from later.
- **Diagnostics.** `Phases` (whole-graph searches) and `Augments` (paths) totals, `EdgeCount`.

Why a warm solve gives the same cut: the max-flow value is unique, and the set of nodes reachable from the source in the residual graph of *any* maximum flow is the same (the minimal min cut). So `SourceSide` doesn't depend on which max flow was found.

A caller sweeping a source price can also skip solves: when source capacities rise, minimal source sides are nested, so two prices with the same cut have it at every price between (solve the ends, split only ranges whose ends differ, each from its lower end's saved flow). Independent sweeps (different fixed capacities) can run on threads with a `MinCut` each.

---

## Results

On the same ~1700-node sweep: 752 ms → ~100 ms. The cut itself went 5 ms → 2.7 ms a solve (cold Dinic → ISAP). The rest came from skipping equal ranges and running the 9 depths on threads. A synthetic 2100-node grid sweep: 1236 ms cold → 211 ms warm.

Tests: `Tests.EditMode.MinCutTests` (warm sweep against cold, restored flows out of order, nesting, lowered capacity throws).

---

## Learned

- Check a fixed-point bisection's bracket. `FixedPoint64.Pow(2000, 15)` overflows silently, so a bisection for `2000^(1/15)` that started its top at 2000 settled on 121.7. The caller's prices then wrapped into garbage. The new warm-solve guard (capacities may not go down) caught it.
