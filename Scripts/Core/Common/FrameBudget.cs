using System.Diagnostics;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;

namespace Core.Common
{
    /// <summary>
    /// ENGINE: a time budget for each frame, shared by work spread over frames (loading data files, building per-country
    /// caches). Work is split into units; after each unit the coroutine asks <see cref="Spent"/> and yields when it is
    /// true:
    /// <code>
    /// foreach (var file in files) { Load(file); if (FrameBudget.Spent) yield return null; }
    /// </code>
    /// The clock starts at the beginning of the frame (an EarlyUpdate step in the player loop), so it counts all of
    /// the frame's work before the coroutine too, and every loader running in the same frame shares it. A loader
    /// always does at least one unit a frame, so it moves on even when the frame is already over budget.
    ///
    /// Fixed unit counts ("6 files a frame") are wrong both ways: a frame of large files hitches, a frame of small
    /// ones wastes time. The budget adapts. The GAME sets <see cref="Milliseconds"/>: small while the game is
    /// playable, large behind a loading screen, where a frame rate of 20 is fine and loading finishes sooner.
    /// </summary>
    public static class FrameBudget
    {
        /// <summary>The budget when the game sets none: enough for a 60 fps frame with the rest of the game.</summary>
        public const double DefaultMilliseconds = 8;

        /// <summary>How long a frame may run before budgeted work yields, in milliseconds.</summary>
        public static double Milliseconds { get; set; } = DefaultMilliseconds;

        static readonly Stopwatch frame = Stopwatch.StartNew();

        /// <summary>Time since this frame began, in milliseconds.</summary>
        public static double Elapsed => frame.Elapsed.TotalMilliseconds;

        /// <summary>This frame has used its budget: yield and continue next frame.</summary>
        public static bool Spent => frame.Elapsed.TotalMilliseconds >= Milliseconds;

        struct FrameStart { }

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Install()
        {
            Milliseconds = DefaultMilliseconds;
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            for (int i = 0; i < loop.subSystemList.Length; i++)
            {
                if (loop.subSystemList[i].type != typeof(EarlyUpdate)) continue;
                var early = loop.subSystemList[i];
                var list = early.subSystemList;
                foreach (var s in list) if (s.type == typeof(FrameStart)) return; // already in (no domain reload)
                var grown = new PlayerLoopSystem[list.Length + 1];
                grown[0] = new PlayerLoopSystem { type = typeof(FrameStart), updateDelegate = () => frame.Restart() };
                System.Array.Copy(list, 0, grown, 1, list.Length);
                early.subSystemList = grown;
                loop.subSystemList[i] = early;
                PlayerLoop.SetPlayerLoop(loop);
                return;
            }
        }
    }
}
