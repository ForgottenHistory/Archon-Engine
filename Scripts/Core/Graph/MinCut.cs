using System;
using System.Collections.Generic;

namespace Core.Graph
{
    /// <summary>
    /// ENGINE: maximum flow and minimum cut on a small directed graph with integer capacities (Dinic's algorithm).
    /// Deterministic: integer capacities, edges searched in the order they were added.
    ///
    /// Build the graph once (AddEdge), then run it as often as needed with different capacities on some edges
    /// (SetCapacity, then Solve: the flow is reset each time). After Solve, SourceSide tells which nodes are still
    /// reachable from the source in the residual graph: the source side of a minimum cut.
    ///
    /// Use cases: where to draw a line through a province graph (a cut between what is kept and what an enemy
    /// reaches, each crossing costing what holding it takes), separating regions, bottlenecks.
    /// Cost: O(V^2 E) worst case; a few hundred nodes solve in well under a millisecond.
    /// </summary>
    public sealed class MinCut
    {
        public const long Infinite = long.MaxValue / 4;

        readonly int nodes;
        readonly List<int> to = new List<int>();
        readonly List<long> cap = new List<long>();   // capacity as set
        long[] flowCap;                               // residual capacity during a solve
        readonly List<int>[] adj;
        int[] level, next;
        bool[] side;

        public MinCut(int nodeCount)
        {
            nodes = nodeCount;
            adj = new List<int>[nodeCount];
            for (int i = 0; i < nodeCount; i++) adj[i] = new List<int>();
        }

        public int NodeCount => nodes;

        /// <summary>A directed edge with a capacity (0 or more; Infinite for one that can't be cut). Returns its index
        /// for SetCapacity. Its reverse residual edge is added with it.</summary>
        public int AddEdge(int from, int toNode, long capacity)
        {
            if (capacity < 0) throw new ArgumentOutOfRangeException(nameof(capacity));
            int e = to.Count;
            to.Add(toNode); cap.Add(capacity); adj[from].Add(e);
            to.Add(from); cap.Add(0); adj[toNode].Add(e + 1);
            return e;
        }

        public void SetCapacity(int edge, long capacity)
        {
            if (capacity < 0) throw new ArgumentOutOfRangeException(nameof(capacity));
            cap[edge] = capacity;
        }

        /// <summary>The maximum flow from source to sink (the minimum cut's capacity, capped at Infinite).</summary>
        public long Solve(int source, int sink)
        {
            int m = to.Count;
            if (flowCap == null || flowCap.Length != m) flowCap = new long[m];
            for (int e = 0; e < m; e++) flowCap[e] = cap[e];
            level ??= new int[nodes];
            next ??= new int[nodes];
            long total = 0;
            var queue = new int[nodes];
            while (Bfs(source, sink, queue))
            {
                Array.Clear(next, 0, nodes);
                long f;
                while ((f = Dfs(source, sink, Infinite)) > 0)
                {
                    total += f;
                    if (total >= Infinite) { total = Infinite; break; }
                }
                if (total >= Infinite) break;
            }
            // the source side: reachable from the source through edges with room left
            side ??= new bool[nodes];
            Array.Clear(side, 0, nodes);
            int head = 0, tail = 0;
            queue[tail++] = source;
            side[source] = true;
            while (head < tail)
            {
                int x = queue[head++];
                foreach (int e in adj[x])
                    if (flowCap[e] > 0 && !side[to[e]]) { side[to[e]] = true; queue[tail++] = to[e]; }
            }
            return total;
        }

        /// <summary>After Solve: the node is on the source's side of the minimum cut.</summary>
        public bool SourceSide(int node) => side != null && side[node];

        bool Bfs(int source, int sink, int[] queue)
        {
            for (int i = 0; i < nodes; i++) level[i] = -1;
            int head = 0, tail = 0;
            queue[tail++] = source;
            level[source] = 0;
            while (head < tail)
            {
                int x = queue[head++];
                foreach (int e in adj[x])
                    if (flowCap[e] > 0 && level[to[e]] < 0) { level[to[e]] = level[x] + 1; queue[tail++] = to[e]; }
            }
            return level[sink] >= 0;
        }

        long Dfs(int x, int sink, long pushed)
        {
            if (x == sink) return pushed;
            var edges = adj[x];
            for (; next[x] < edges.Count; next[x]++)
            {
                int e = edges[next[x]];
                int y = to[e];
                if (flowCap[e] <= 0 || level[y] != level[x] + 1) continue;
                long f = Dfs(y, sink, Math.Min(pushed, flowCap[e]));
                if (f <= 0) continue;
                flowCap[e] -= f;
                flowCap[e ^ 1] += f;
                return f;
            }
            return 0;
        }
    }
}
