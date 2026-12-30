"""How a recorded session ran: when it began to lag, how badly, and what the time went on (Core.Recording's PerformanceSource).

    python perf.py [REC] [--parts N] [--against REC2] [--stutters N]

REC: a recording folder, its name or part of one (default: the newest). Sections:
  YEAR BY YEAR   a row a game year: frames a second, frame times, stutters a minute, what an hour costs, speed reached,
                 memory, collections, the game's counts
  MONTH, DAY, HOUR  the hours that change the month, those that change the day and the ordinary ones, and the first frame
                 after each: how long, year by year; then what the month's and the day's work is made of
  WHAT GREW      each part's cost in the first and last fifth of the session, largest growth first: per game hour for the
                 simulation, per frame for the rest
  WHAT COSTS     the dearest parts at the end
  STUTTERS       what the frames over 50 ms spent their time on, grouped by their largest part; the worst ones
  SLOW HOURS     what the simulation's longest hours spent theirs on
--against REC2 compares two recordings part by part (before and after a change).
"""
import argparse
import collections
import re
import sys

import rec

# Unity markers that only hold others, or wait: they never name a cause
HOLDERS = ("BehaviourUpdate", "LateBehaviourUpdate", "FixedBehaviourUpdate", "Update.ScriptRunBehaviourUpdate", "PreLateUpdate.ScriptRunBehaviourLateUpdate",
           "PostLateUpdate.FinishFrameRendering", "Inl_UniversalRenderTotal")
WAITS = ("Gfx.WaitForPresentOnGfxThread", "TimeUpdate.WaitForLastPresentationAndUpdateTime", "WaitForJobGroupID", "Gfx.WaitForGfxCommandsFromMainThread", "Gfx.WaitForRenderThread")


def f(row, col):
    try:
        return float(row.get(col) or 0)
    except ValueError:
        return 0.0


def year(row):
    m = re.match(r"(-?\d+)-", row["date"])
    return int(m.group(1)) if m else 0


def table(head, rows, out):
    wide = [max(len(str(r[i])) for r in [head] + rows) for i in range(len(head))]
    for r in [head] + rows:
        out.append("  " + "  ".join(str(v).rjust(w) if i else str(v).ljust(w) for i, (v, w) in enumerate(zip(r, wide))))


def years(perf, out, counts):
    groups = collections.OrderedDict()
    for r in perf:
        groups.setdefault(year(r), []).append(r)
    first = next(iter(groups), 0)
    rows = []
    for y, g in groups.items():
        frames, secs = sum(f(r, "frames") for r in g), sum(f(r, "real_s") for r in g)
        hours, run = sum(f(r, "hours") for r in g), sum(f(r, "real_s") - f(r, "paused_s") for r in g)
        mean = lambda c, w: sum(f(r, c) * f(r, w) for r in g) / max(1, sum(f(r, w) for r in g))
        last = g[-1]
        rows.append([f"y{y - first + 1}", f"{secs:.0f}", f"{frames / max(secs, .001):.0f}", f"{mean('p50', 'frames'):.1f}", f"{max(f(r, 'p99') for r in g):.0f}",
                     f"{max(f(r, 'max') for r in g):.0f}", f"{60 * sum(f(r, 'over50') for r in g) / max(secs, .001):.1f}", f"{sum(f(r, 'over100') for r in g):.0f}",
                     f"{mean('hour_ms', 'hours'):.2f}", f"{max(f(r, 'hour_max') for r in g):.0f}", f"{hours / max(run, .001):.0f}", f"{sum(f(r, 'wait_ms') for r in g):.0f}",
                     f"{sum(f(r, 'gc_count') for r in g):.0f}", f"{sum(f(r, 'alloc_mb') for r in g):.0f}", f"{f(last, 'gc_used_mb'):.0f}", f"{f(last, 'native_mb'):.0f}",
                     f"{f(last, 'gfx_mb'):.0f}", f"{f(last, 'objects'):.0f}", f"{f(last, 'meshes'):.0f}"] + [f"{f(last, c):.0f}" for c in counts])
    table(["year", "real s", "fps", "median", "1in100", "worst", ">50/min", ">100", "hour ms", "longest", "hours/s", "waited", "GCs", "alloc MB", "heap", "native",
           "gfx", "objects", "meshes"] + list(counts), rows, out)


def costs(perf, parts):
    """{(side, part): ms per game hour (sim) or per frame (the rest)} over these rows, with the longest call."""
    hours, frames = max(1, sum(f(r, "hours") for r in perf)), max(1, sum(f(r, "frames") for r in perf))
    ticks = {r["tick"] for r in perf}
    ms, longest = collections.Counter(), collections.Counter()
    for r in parts:
        if r["tick"] not in ticks:
            continue
        k = (r["side"], r["part"])
        ms[k] += f(r, "ms")
        longest[k] = max(longest[k], f(r, "max"))
    return {k: (v / (hours if k[0] == "sim" else frames), longest[k]) for k, v in ms.items()}


KINDS = ("hour: month change", "hour: day change", "hour: ordinary", "frame: after a month change", "frame: after a day change", "frame: the rest")


def kinds(perf, parts, out, n):
    of = {r["tick"]: year(r) for r in perf}
    first = min(of.values())
    sums = collections.defaultdict(lambda: [0, 0.0, 0.0])
    work = collections.defaultdict(lambda: [0, 0.0, 0.0])
    last = max(of.values()) - 1        # the last two years: what the work costs now
    for r in parts:
        if r["tick"] not in of:
            continue
        y = of[r["tick"]]
        into = [sums[y, r["part"]]] if r["part"] in KINDS else [work[r["part"]]] if r["side"] == "sim" and y >= last else []
        for g in into:
            g[0] += int(f(r, "calls"))
            g[1] += f(r, "ms")
            g[2] = max(g[2], f(r, "max"))
    cell = lambda g: f"{g[1] / g[0]:.1f} / {g[2]:.0f}" if g[0] else "-"
    table(["year"] + [k.replace("hour: ", "").replace("frame: ", "frame ") for k in KINDS],
          [[f"y{y - first + 1}"] + [cell(sums[y, k]) for k in KINDS] for y in sorted(set(of.values()))], out)
    for cadence in ("monthly", "yearly", "daily", "hourly"):
        rows = sorted(((k, v) for k, v in work.items() if k.startswith(cadence + " ")), key=lambda kv: -kv[1][1] / max(1, kv[1][0]))[:n]
        if rows:
            out.append(f"\n  the {cadence} work, last two years: ms a time")
            table(["system", "ms", "longest"], [[k.split(" ", 1)[1], f"{v[1] / max(1, v[0]):.2f}", f"{v[2]:.1f}"] for k, v in rows], out)


def compare(a, b, names, out, n):
    rows = []
    for k in sorted(set(a) | set(b), key=lambda k: -abs(b.get(k, (0, 0))[0] - a.get(k, (0, 0))[0])):
        (x, xl), (y, yl) = a.get(k, (0, 0)), b.get(k, (0, 0))
        if k[1] in WAITS or k[1] in KINDS or max(x, y) < 0.005:
            continue
        rows.append([k[1], k[0], f"{x:.3f}", f"{y:.3f}", f"{y - x:+.3f}", f"x{y / x:.1f}" if x > 0.0005 else "new", f"{xl:.0f}", f"{yl:.0f}"])
    table(["part", "side", names[0], names[1], "change", "", "longest", "longest"], rows[:n], out)


def top_parts(text):
    out = []
    for p in (text or "").split("; "):
        m = re.match(r"(.*) (-?[\d.]+)$", p)
        if m:
            out.append((m.group(1), float(m.group(2))))
    return out


def causes(rows, n, out, what):
    groups = collections.defaultdict(lambda: [0, 0.0, 0.0])
    for r in rows:
        named = [p for p in top_parts(r["parts"]) if p[0] not in HOLDERS and p[0] not in WAITS]
        g = groups[named[0][0] if named else "(nothing measured)"]
        g[0] += 1
        g[1] += f(r, "ms")
        g[2] = max(g[2], f(r, "ms"))
    table([f"largest part", what, "ms together", "worst"], [[k, v[0], f"{v[1]:.0f}", f"{v[2]:.0f}"] for k, v in sorted(groups.items(), key=lambda kv: -kv[1][1])[:n]], out)


def report(folder, n=15, worst=8):
    out = []
    head, perf = rec.load(folder, "perf")
    if not perf:
        return ["  no performance tables in this recording (made before they were added, or under a month long)"]
    _, parts = rec.load(folder, "perf_parts")
    counts = head[head.index("batches") + 1:] if "batches" in head else []
    out.append("YEAR BY YEAR (frame and hour times in ms; >50/min = stutters a minute; waited = ms frames waited for the simulation; memory in MB)")
    years(perf, out, counts)
    out.append("\nMONTH, DAY, HOUR (ms: average / longest)")
    kinds(perf, parts, out, n)
    played = [r for r in perf if f(r, "hours") > 0]
    fifth = max(1, len(played) // 5)
    if len(played) >= 5:
        out.append(f"\nWHAT GREW (first {fifth} months against the last {fifth}: ms a game hour for sim, ms a frame for the rest)")
        compare(costs(played[:fifth], parts), costs(played[-fifth:], parts), ("early", "late"), out, n)
    out.append("\nWHAT COSTS at the end (the same units)")
    end = costs(played[-fifth:], parts)
    for sim in (True, False):
        rows = [[k[1], k[0], f"{v[0]:.3f}", f"{v[1]:.1f}"] for k, v in sorted(end.items(), key=lambda kv: -kv[1][0]) if (k[0] == "sim") == sim and k[1] not in WAITS and k[1] not in KINDS][:n]
        table(["part", "side", "ms", "longest"], rows, out)
    _, st = rec.load(folder, "stutters")
    out.append(f"\nSTUTTERS: {len(st)} frames over 50 ms, {sum(1 for r in st if r['gc'] == '1')} with a garbage collection")
    if st:
        causes(st, n, out, "frames")
        for r in sorted(st, key=lambda r: -f(r, "ms"))[:worst]:
            out.append(f"  {r['date']}  {f(r, 'ms'):.0f} ms{' GC' if r['gc'] == '1' else ''}  {r['parts'][:230]}")
    _, sl = rec.load(folder, "slow_hours")
    out.append(f"\nSLOW HOURS: {len(sl)} over 30 ms")
    if sl:
        causes(sl, n, out, "hours")
        for r in sorted(sl, key=lambda r: -f(r, "ms"))[:worst]:
            out.append(f"  {r['date']}  {f(r, 'ms'):.0f} ms  {r['parts'][:230]}")
    return out


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("rec", nargs="?")
    ap.add_argument("--parts", type=int, default=15)
    ap.add_argument("--stutters", type=int, default=8)
    ap.add_argument("--against")
    a = ap.parse_args()
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    folder = rec.find(a.rec)
    print(folder)
    if a.against:
        other, out = rec.find(a.against), []
        both = []
        for d in (folder, other):
            perf = [r for r in rec.load(d, "perf")[1] if f(r, "hours") > 0]
            both.append((perf, costs(perf, rec.load(d, "perf_parts")[1])))
        for d, (perf, _) in zip((folder, other), both):
            out.append(d)
            years(perf, out, [])
        for d, (perf, _) in zip((folder, other), both):
            out.append("")
            kinds(perf, rec.load(d, "perf_parts")[1], out, 10)
        out.append("")
        compare(both[0][1], both[1][1], ("first", "second"), out, a.parts)
        print("\n".join(out))
        return
    print("\n".join(report(folder, a.parts, a.stutters)))


if __name__ == "__main__":
    main()
