using Unity.Collections;

namespace Core.Systems
{
    /// <summary>
    /// Scratch memory for simulation code: what Allocator.Temp is on the main thread, on whichever thread the
    /// simulation runs. Unity allows Allocator.Temp only on the main thread and its job workers, so code the
    /// simulation thread may run asks here instead:
    ///
    ///     var ids = provinces.GetAllProvinceIds(TempMemory.Allocator);
    ///     var seen = new NativeHashSet&lt;ushort&gt;(64, TempMemory.Allocator);
    ///     var costs = TempMemory.Array&lt;int&gt;(count);
    ///
    /// On the simulation thread the memory comes from that thread's own block, taken back when the work it was
    /// handed (the frame's hours) is done; elsewhere it is Allocator.Temp. Either way it does not outlive the
    /// frame and needs no Dispose (one is harmless). Read the property at each use, never keep its value: it
    /// changes every time the block is taken back.
    ///
    /// A method that takes an Allocator from its caller and returns a NativeArray must make it with
    /// CollectionHelper.CreateNativeArray: NativeArray's own constructor refuses this allocator.
    /// </summary>
    public static class TempMemory
    {
        public static Allocator Allocator =>
            SimulationThread.IsSimulationThread ? SimulationThread.ScratchAllocator : Unity.Collections.Allocator.Temp;

        /// <summary>A scratch NativeArray (see the class).</summary>
        public static NativeArray<T> Array<T>(int length, NativeArrayOptions options = NativeArrayOptions.ClearMemory)
            where T : unmanaged
            => CollectionHelper.CreateNativeArray<T>(length, Allocator, options);
    }
}
