using System;
using System.Collections.Generic;

namespace Core.Graph
{
    /// <summary>
    /// ENGINE: maximum flow and minimum cut on a small directed graph with integer capacities (ISAP: shortest
    /// augmenting paths by distance labels, with the gap rule).
    /// Deterministic: integer capacities, edges searched in the order they were added.
    ///
    /// Build the graph once (AddEdge), then run it as often as needed with different capacities on some edges
    /// (SetCapacity, then Solve: the flow is reset each time). After Solve, SourceSide tells which nodes are still
    /// reachable from the source in the residual graph: the source side of a minimum cut.
    ///
    /// Use cases: where to draw a line through a province graph (a cut between what is kept and what an enemy
    /// reaches, each crossing costing what holding it takes), separating regions, bottlenecks.
    /// Cost: O(V^2 E) worst case; a few hundred nodes solve in well under a millisecond, a country-sized cut
    /// (~1700 provinces, 10000 edges) in a few milliseconds. A sweep that only raises
    /// capacities (a price stepped up) solves warm: Solve(source, sink, warm: true) goes on from the last flow.
    /// </summary>
    public sealed class MinCut
    {
        public const long Infinite = long.MaxValue / 4;

        readonly int nodes;
        // Edges in the order added, each followed by its reverse (e ^ 1): head, capacity as set
        int[] to = new int[16];
        long[] cap = new long[16];
        int m;                                        // edges and reverses
        int[] adjStart, adjEdge;                      // each node's edges in the order added (built at a solve)
        long[] flowCap;                               // residual capacity during a solve (kept for a warm solve)
        long[] solvedCap;                             // the capacities the residual graph was built from
        long lastTotal;
        int lastSource = -1, lastSink = -1;
        int[] level, next, queue, path, count;
        bool[] side;

        public MinCut(int nodeCount)
        {
            nodes = nodeCount;
        }

        public int NodeCount => nodes;
        public int EdgeCount => m / 2;

        /// <summary>Totals over every solve (cost diagnostics): searches of the whole graph (one a solve) and augmenting paths.</summary>
        public long Phases { get; private set; }
        public long Augments { get; private set; }

        /// <summary>A directed edge with a capacity (0 or more; Infinite for one that can't be cut). Returns its index
        /// for SetCapacity. Its reverse residual edge is added with it.</summary>
        public int AddEdge(int from, int toNode, long capacity)
        {
            if (capacity < 0) throw new ArgumentOutOfRangeException(nameof(capacity));
            if ((uint)from >= (uint)nodes || (uint)toNode >= (uint)nodes) throw new ArgumentOutOfRangeException(nameof(from));
            if (m + 2 > to.Length) { Array.Resize(ref to, to.Length * 2); Array.Resize(ref cap, cap.Length * 2); }
            int e = m;
            to[e] = toNode; cap[e] = capacity;
            to[e + 1] = from; cap[e + 1] = 0;
            m += 2;
            adjStart = null; // the adjacency is built again at the next solve
            return e;
        }

        public void SetCapacity(int edge, long capacity)
        {
            if (capacity < 0) throw new ArgumentOutOfRangeException(nameof(capacity));
            if ((uint)edge >= (uint)m) throw new ArgumentOutOfRangeException(nameof(edge));
            cap[edge] = capacity;
        }

        /// <summary>Each node's edges, in the order they were added, as flat arrays (the search's inner loops).</summary>
        void BuildAdjacency()
        {
            adjStart = new int[nodes + 1];
            for (int e = 0; e < m; e++) adjStart[to[e ^ 1] + 1]++;
            for (int i = 0; i < nodes; i++) adjStart[i + 1] += adjStart[i];
            adjEdge = new int[m];
            var fill = new int[nodes];
            for (int e = 0; e < m; e++) { int x = to[e ^ 1]; adjEdge[adjStart[x] + fill[x]++] = e; }
        }

        /// <summary>A solve's flow, kept to go on from later (SaveFlow, RestoreFlow).</summary>
        public sealed class Flow
        {
            internal long[] Residual, Caps;
            internal long Total;
            internal int Source, Sink;
        }

        /// <summary>After Solve: a copy of its flow. RestoreFlow then a warm Solve goes on from it, as long as no
        /// capacity is below what it was at that solve (a sweep that visits prices out of order: solve the ends,
        /// then the middle from the lower end's flow).</summary>
        /// INTO: a flow saved before, whose arrays are reused (none made per save in a sweep).
        public Flow SaveFlow(Flow into = null)
        {
            if (solvedCap == null) throw new InvalidOperationException("MinCut.SaveFlow before any Solve");
            into ??= new Flow();
            if (into.Residual == null || into.Residual.Length != flowCap.Length) { into.Residual = new long[flowCap.Length]; into.Caps = new long[flowCap.Length]; }
            Array.Copy(flowCap, into.Residual, flowCap.Length);
            Array.Copy(solvedCap, into.Caps, solvedCap.Length);
            into.Total = lastTotal; into.Source = lastSource; into.Sink = lastSink;
            return into;
        }

        /// <summary>Make a saved flow the last solve's, for the next Solve(warm: true). Changes no capacity.</summary>
        public void RestoreFlow(Flow flow)
        {
            if (flowCap == null || flow.Residual.Length != flowCap.Length) throw new InvalidOperationException("MinCut.RestoreFlow: edges added since the flow was saved");
            Array.Copy(flow.Residual, flowCap, flowCap.Length);
            Array.Copy(flow.Caps, solvedCap, solvedCap.Length);
            lastTotal = flow.Total; lastSource = flow.Source; lastSink = flow.Sink;
        }

        /// <summary>The maximum flow from source to sink (the minimum cut's capacity, capped at Infinite).
        ///
        /// WARM: go on from the last solve's flow instead of starting from zero. Valid only when no capacity went down
        /// since that solve, with the same source and sink (a parametric sweep: raise some capacities step by step);
        /// throws otherwise. The result is the same as a cold solve: the flow value, and SourceSide too (the source
        /// side of the residual graph is the same minimal cut for every maximum flow), at a fraction of the cost.</summary>
        public long Solve(int source, int sink, bool warm = false)
        {
            if (adjStart == null) BuildAdjacency();
            level ??= new int[nodes];
            next ??= new int[nodes];
            queue ??= new int[nodes];
            path ??= new int[nodes];
            long total;
            if (warm && solvedCap != null && solvedCap.Length == m && source == lastSource && sink == lastSink && lastTotal < Infinite)
            {
                for (int e = 0; e < m; e++)
                    if (cap[e] < solvedCap[e])
                        throw new InvalidOperationException($"MinCut warm solve: edge {e} ({to[e ^ 1]} -> {to[e]}) went down from {solvedCap[e]} to {cap[e]} since the last solve");
                for (int e = 0; e < m; e++)
                {
                    long d = cap[e] - solvedCap[e];
                    if (d > 0) { flowCap[e] = Math.Min(Infinite, flowCap[e] + d); solvedCap[e] = cap[e]; }
                }
                total = lastTotal;
            }
            else
            {
                if (flowCap == null || flowCap.Length != m) flowCap = new long[m];
                if (solvedCap == null || solvedCap.Length != m) solvedCap = new long[m];
                Array.Copy(cap, flowCap, m);
                Array.Copy(cap, solvedCap, m);
                total = 0;
            }
            lastSource = source; lastSink = sink;
            total = Isap(source, sink, total);
            if (total > Infinite) total = Infinite;
            lastTotal = total;
            // the source side: reachable from the source through edges with room left
            side ??= new bool[nodes];
            Array.Clear(side, 0, nodes);
            int head = 0, tail = 0;
            queue[tail++] = source;
            side[source] = true;
            while (head < tail)
            {
                int x = queue[head++];
                for (int k = adjStart[x], end = adjStart[x + 1]; k < end; k++)
                {
                    int e = adjEdge[k], y = to[e];
                    if (flowCap[e] > 0 && !side[y]) { side[y] = true; queue[tail++] = y; }
                }
            }
            return total;
        }

        /// <summary>After Solve: the node is on the source's side of the minimum cut.</summary>
        public bool SourceSide(int node) => side != null && side[node];

        /// <summary>
        /// The flow to the maximum (ISAP: shortest augmenting paths by distance labels). Labels start as each node's
        /// distance to the sink through edges with room (one search backwards, a phase); a node with no admissible edge
        /// is relabelled locally, and when no node is left at some distance (the gap) nothing more can reach the sink.
        /// Unlike Dinic it searches the graph once, not once per path length (~16 searches of every province a solve
        /// in a country-sized cut). The path is a stack of edges; after a push it backs up to the first edge it filled.
        /// </summary>
        long Isap(int source, int sink, long total)
        {
            int n = nodes;
            var dist = level;
            count ??= new int[n + 1];
            Array.Clear(count, 0, n + 1);
            for (int i = 0; i < n; i++) dist[i] = n;
            int head = 0, tail = 0;
            queue[tail++] = sink;
            dist[sink] = 0;
            while (head < tail)
            {
                int y = queue[head++];
                for (int k = adjStart[y], end = adjStart[y + 1]; k < end; k++)
                {
                    int e = adjEdge[k], x = to[e];
                    if (dist[x] == n && flowCap[e ^ 1] > 0) { dist[x] = dist[y] + 1; queue[tail++] = x; }
                }
            }
            Phases++;
            for (int i = 0; i < n; i++) { count[dist[i]]++; next[i] = adjStart[i]; }
            int depth = 0, at = source;
            while (dist[source] < n)
            {
                if (at == sink)
                {
                    long f = Infinite;
                    for (int i = 0; i < depth; i++) f = Math.Min(f, flowCap[path[i]]);
                    int back = depth;
                    for (int i = 0; i < depth; i++)
                    {
                        int e = path[i];
                        flowCap[e] -= f;
                        flowCap[e ^ 1] += f;
                        if (flowCap[e] == 0 && back == depth) back = i;
                    }
                    Augments++;
                    total += f;
                    if (total >= Infinite) return total;
                    depth = back;
                    at = depth == 0 ? source : to[path[depth - 1]];
                    continue;
                }
                bool advanced = false;
                int want = dist[at] - 1;
                for (int end = adjStart[at + 1]; next[at] < end; next[at]++)
                {
                    int e = adjEdge[next[at]];
                    if (flowCap[e] <= 0 || dist[to[e]] != want) continue;
                    path[depth++] = e;
                    at = to[e];
                    advanced = true;
                    break;
                }
                if (advanced) continue;
                // relabel: one more than the nearest neighbour with room; a gap ends the search
                int old = dist[at], low = n;
                for (int k = adjStart[at], end = adjStart[at + 1]; k < end; k++)
                {
                    int e = adjEdge[k];
                    if (flowCap[e] > 0 && dist[to[e]] + 1 < low) low = dist[to[e]] + 1;
                }
                if (--count[old] == 0) break;
                dist[at] = Math.Min(low, n);
                count[dist[at]]++;
                next[at] = adjStart[at];
                if (at != source) at = to[path[--depth] ^ 1];
            }
            return total;
        }
    }
}
