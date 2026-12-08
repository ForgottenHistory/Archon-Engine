using System;
using System.Collections.Generic;
using Core.Data;

namespace Core.Systems
{
    /// <summary>
    /// ENGINE: an A* heuristic for any province graph, by landmarks (ALT: A*, landmarks, triangle inequality).
    ///
    /// A straight-line heuristic needs a cost per distance that no step undercuts, and on a real map one long,
    /// cheap step (a huge province, a sea lane, a railway) makes that bound near zero: the search spreads like
    /// Dijkstra's. Landmarks need no geometry. A few provinces far apart are picked, and the exact cheapest cost
    /// from each to every province and back is computed once on a relaxed graph: every province the game may ever
    /// enter, each step at a cost no unit, owner or moment can undercut (EdgeLowerBound). For a search towards
    /// goal g, a province n is then at least max over the landmarks L of d(L,g) - d(L,n) and d(n,L) - d(g,L) away
    /// (the triangle inequality). The bound is consistent, so A* with a closed set still finds a cheapest path; it
    /// only looks at far fewer provinces. Costs may be directed (d(a,b) != d(b,a)).
    ///
    /// The game owns the bound: what may change (borders, wars, access, weather) only makes real steps dearer or
    /// forbids them, never cheaper than the bound, so the tables stay valid. A change that can make a step cheaper
    /// than its bound (the graph itself, a faster kind of movement) needs a new heuristic.
    ///
    /// Integer (FixedPoint64 raw) arithmetic only, so every client builds the same tables and the same paths.
    /// </summary>
    public sealed class LandmarkHeuristic
    {
        /// <summary>The cheapest a step from one province into an adjacent one can ever cost, as FixedPoint64 raw;
        /// long.MaxValue when no unit may ever take it.</summary>
        public delegate long EdgeLowerBound(ushort from, ushort to);

        const long Unreached = long.MaxValue;
        readonly long[][] toLandmark;   // [landmark][province]: d(province -> landmark)
        readonly long[][] fromLandmark; // [landmark][province]: d(landmark -> province)

        public int LandmarkCount => fromLandmark.Length;

        LandmarkHeuristic(long[][] from, long[][] to) { fromLandmark = from; toLandmark = to; }

        /// <summary>
        /// Build from a compact graph (AdjacencySystem.GetCompactGraph: neighbours of p at offsets[p]..offsets[p+1],
        /// symmetric), the steps' lower bounds and the provinces any unit may ever enter. Landmarks are chosen far
        /// apart: the first the province farthest from the lowest usable id, each next the one farthest from those
        /// chosen (ties: the lowest id).
        /// </summary>
        public static LandmarkHeuristic Build(int[] offsets, ushort[] neighbors, EdgeLowerBound cost, Func<ushort, bool> usable, int landmarks = 8)
        {
            int size = offsets.Length - 1;
            var ok = new bool[size];
            int firstUsable = -1;
            for (int p = 1; p < size; p++)
            {
                ok[p] = usable((ushort)p);
                if (ok[p] && firstUsable < 0) firstUsable = p;
            }
            var from = new List<long[]>();
            var to = new List<long[]>();
            if (firstUsable < 0) return new LandmarkHeuristic(from.ToArray(), to.ToArray());

            var heap = new Heap(size);
            var seed = Dijkstra(offsets, neighbors, cost, ok, (ushort)firstUsable, forward: true, heap);
            var nearest = new long[size]; // to the closest landmark chosen so far (forward)
            for (int p = 0; p < size; p++) nearest[p] = Unreached;
            long[] pickFrom = seed;
            for (int k = 0; k < landmarks; k++)
            {
                // the usable province farthest (forward) from what is chosen: from the seed first, then from the landmarks
                int best = -1;
                long bestD = -1;
                for (int p = 1; p < size; p++)
                {
                    if (!ok[p]) continue;
                    long d = k == 0 ? pickFrom[p] : nearest[p];
                    if (d == Unreached) continue;
                    if (d > bestD) { bestD = d; best = p; }
                }
                if (best < 0 || (k > 0 && bestD == 0)) break;
                var f = Dijkstra(offsets, neighbors, cost, ok, (ushort)best, forward: true, heap);
                var b = Dijkstra(offsets, neighbors, cost, ok, (ushort)best, forward: false, heap);
                from.Add(f);
                to.Add(b);
                for (int p = 0; p < size; p++)
                    if (f[p] < nearest[p]) nearest[p] = f[p];
            }
            return new LandmarkHeuristic(from.ToArray(), to.ToArray());
        }

        /// <summary>A lower bound on the cost from one province to another (0 when no landmark tells).</summary>
        public FixedPoint64 Estimate(ushort from, ushort goal)
        {
            long best = 0;
            for (int k = 0; k < fromLandmark.Length; k++)
            {
                var f = fromLandmark[k];
                var t = toLandmark[k];
                if (from >= f.Length || goal >= f.Length) return FixedPoint64.Zero;
                long lg = f[goal], ln = f[from];
                if (lg != Unreached && ln != Unreached && lg - ln > best) best = lg - ln;
                long nl = t[from], gl = t[goal];
                if (nl != Unreached && gl != Unreached && nl - gl > best) best = nl - gl;
            }
            return FixedPoint64.FromRaw(best);
        }

        // Cheapest costs from (forward) or to (backward) a source over the usable provinces
        static long[] Dijkstra(int[] offsets, ushort[] neighbors, EdgeLowerBound cost, bool[] ok, ushort source, bool forward, Heap heap)
        {
            int size = offsets.Length - 1;
            var dist = new long[size];
            for (int p = 0; p < size; p++) dist[p] = Unreached;
            var done = new bool[size];
            heap.Clear();
            dist[source] = 0;
            heap.Push(0, source);
            while (heap.Count > 0)
            {
                ushort u = heap.Pop(out long du);
                if (done[u]) continue;
                done[u] = true;
                for (int i = offsets[u], end = offsets[u + 1]; i < end; i++)
                {
                    ushort v = neighbors[i];
                    if (v >= size || !ok[v] || done[v]) continue;
                    // forward: the step u -> v; backward (distances to the source): the step v -> u
                    long c = forward ? cost(u, v) : cost(v, u);
                    if (c == long.MaxValue || c < 0) continue;
                    long dv = du + c;
                    if (dv < dist[v]) { dist[v] = dv; heap.Push(dv, v); }
                }
            }
            return dist;
        }

        // Binary min-heap on (distance, province id): ties go to the lower id
        sealed class Heap
        {
            long[] key;
            ushort[] id;
            public int Count;
            public Heap(int capacity) { key = new long[Math.Max(16, capacity)]; id = new ushort[key.Length]; }
            public void Clear() => Count = 0;

            static bool Less(long ka, ushort ia, long kb, ushort ib) => ka < kb || (ka == kb && ia < ib);

            public void Push(long k, ushort v)
            {
                if (Count == key.Length) { Array.Resize(ref key, Count * 2); Array.Resize(ref id, Count * 2); }
                int i = Count++;
                while (i > 0)
                {
                    int parent = (i - 1) / 2;
                    if (!Less(k, v, key[parent], id[parent])) break;
                    key[i] = key[parent]; id[i] = id[parent];
                    i = parent;
                }
                key[i] = k; id[i] = v;
            }

            public ushort Pop(out long k)
            {
                ushort top = id[0];
                k = key[0];
                long lk = key[--Count];
                ushort lv = id[Count];
                int i = 0;
                while (true)
                {
                    int c = 2 * i + 1;
                    if (c >= Count) break;
                    if (c + 1 < Count && Less(key[c + 1], id[c + 1], key[c], id[c])) c++;
                    if (!Less(key[c], id[c], lk, lv)) break;
                    key[i] = key[c]; id[i] = id[c];
                    i = c;
                }
                if (Count > 0) { key[i] = lk; id[i] = lv; }
                return top;
            }
        }
    }
}
