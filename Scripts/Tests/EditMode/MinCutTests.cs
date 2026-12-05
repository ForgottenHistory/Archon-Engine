using System;
using NUnit.Framework;
using Core.Graph;

namespace Tests.EditMode
{
    /// <summary>MinCut: a known cut, and warm solves (capacities raised step by step) matching cold ones.</summary>
    public class MinCutTests
    {
        [Test]
        public void SmallGraphCut()
        {
            // S=0 -> 1 (3), S -> 2 (2), 1 -> 2 (1), 1 -> T=3 (2), 2 -> T (3)
            var g = new MinCut(4);
            g.AddEdge(0, 1, 3); g.AddEdge(0, 2, 2); g.AddEdge(1, 2, 1); g.AddEdge(1, 3, 2); g.AddEdge(2, 3, 3);
            Assert.AreEqual(5, g.Solve(0, 3));
            Assert.IsTrue(g.SourceSide(0));
            Assert.IsFalse(g.SourceSide(3));
        }

        static (MinCut g, int[] sEdges) Grid(int w, int h, Random rng, out int s, out int t)
        {
            int n = w * h;
            s = n; t = n + 1;
            var g = new MinCut(n + 2);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x;
                    if (x + 1 < w) { g.AddEdge(i, i + 1, rng.Next(1, 50)); g.AddEdge(i + 1, i, rng.Next(1, 50)); }
                    if (y + 1 < h) { g.AddEdge(i, i + w, rng.Next(1, 50)); g.AddEdge(i + w, i, rng.Next(1, 50)); }
                    if (x == w - 1) g.AddEdge(i, t, rng.Next(10, 80));
                }
            var sEdges = new int[n];
            for (int i = 0; i < n; i++) sEdges[i] = g.AddEdge(s, i, 0);
            return (g, sEdges);
        }

        [Test]
        public void WarmSweepMatchesCold()
        {
            for (int seed = 1; seed <= 20; seed++)
            {
                var (warm, we) = Grid(12, 9, new Random(seed), out int s, out int t);
                var (cold, ce) = Grid(12, 9, new Random(seed), out _, out _);
                var worth = new long[we.Length];
                var rng = new Random(seed * 31);
                for (int i = 0; i < worth.Length; i++) worth[i] = rng.Next(0, 20);
                for (int k = 0; k < 12; k++)
                {
                    long price = 1L << k;
                    for (int i = 0; i < we.Length; i++)
                    {
                        long c = i % 12 == 0 && k > 6 ? MinCut.Infinite : worth[i] * price;
                        warm.SetCapacity(we[i], c);
                        cold.SetCapacity(ce[i], c);
                    }
                    long fw = warm.Solve(s, t, warm: k > 0), fc = cold.Solve(s, t);
                    Assert.AreEqual(fc, fw, $"seed {seed} step {k}: flow");
                    for (int i = 0; i < we.Length + 2; i++)
                        Assert.AreEqual(cold.SourceSide(i), warm.SourceSide(i), $"seed {seed} step {k}: node {i}");
                }
            }
        }

        [Test]
        public void RestoredFlowMatchesColdAndCutsNest()
        {
            for (int seed = 1; seed <= 20; seed++)
            {
                var (warm, we) = Grid(12, 9, new Random(seed), out int s, out int t);
                var (cold, ce) = Grid(12, 9, new Random(seed), out _, out _);
                var worth = new long[we.Length];
                var rng = new Random(seed * 17);
                for (int i = 0; i < worth.Length; i++) worth[i] = rng.Next(0, 20);
                void Set(MinCut g, int[] e, int k) { for (int i = 0; i < e.Length; i++) g.SetCapacity(e[i], worth[i] << k); }
                // the ends, then the middle from the lower end's saved flow, out of order
                Set(warm, we, 0); warm.Solve(s, t); var low = warm.SaveFlow();
                Set(warm, we, 11); warm.Solve(s, t, warm: true);
                bool[] prev = null;
                foreach (int k in new[] { 5, 2, 8, 1 })
                {
                    Set(warm, we, k); warm.RestoreFlow(low);
                    long fw = warm.Solve(s, t, warm: true);
                    Set(cold, ce, k);
                    Assert.AreEqual(cold.Solve(s, t), fw, $"seed {seed} price {k}: flow");
                    for (int i = 0; i < we.Length + 2; i++)
                        Assert.AreEqual(cold.SourceSide(i), warm.SourceSide(i), $"seed {seed} price {k}: node {i}");
                }
                // nested: the source side at a higher price holds the one at a lower price
                for (int k = 0; k < 12; k++)
                {
                    Set(cold, ce, k); cold.Solve(s, t);
                    var side = new bool[we.Length];
                    for (int i = 0; i < side.Length; i++) side[i] = cold.SourceSide(i);
                    if (prev != null) for (int i = 0; i < side.Length; i++) Assert.IsTrue(!prev[i] || side[i], $"seed {seed} price {k}: node {i} left the source side");
                    prev = side;
                }
            }
        }

        [Test]
        public void WarmAfterLoweredCapacityThrows()
        {
            var g = new MinCut(3);
            int e = g.AddEdge(0, 1, 5);
            g.AddEdge(1, 2, 5);
            g.Solve(0, 2);
            g.SetCapacity(e, 2);
            Assert.Throws<InvalidOperationException>(() => g.Solve(0, 2, warm: true));
            Assert.AreEqual(2, g.Solve(0, 2));
        }
    }
}
