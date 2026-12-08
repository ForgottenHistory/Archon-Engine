using System;
using System.Collections.Generic;
using Unity.Collections;

namespace Core.Systems
{
    /// <summary>
    /// ENGINE: province id -> index in the province state arrays, as a dense array over the whole id range (65,536
    /// ints, 256 KB), -1 where no province. Every owner, controller and state lookup goes through it, so it is an
    /// array read rather than a hash lookup (a war-game hour looked provinces up hundreds of thousands of times).
    /// A struct over a NativeArray: Burst jobs read it (NativeProvinceData), copies share the same memory.
    /// Enumeration is in id order.
    /// </summary>
    public struct ProvinceIndexMap : IDisposable
    {
        const int Size = ushort.MaxValue + 1;
        [ReadOnly] NativeArray<int> index;
        NativeArray<int> count; // one element, shared by copies

        public ProvinceIndexMap(Allocator allocator)
        {
            index = new NativeArray<int>(Size, allocator, NativeArrayOptions.UninitializedMemory);
            for (int i = 0; i < Size; i++) index[i] = -1;
            count = new NativeArray<int>(1, allocator);
        }

        public bool IsCreated => index.IsCreated;
        public int Count => count[0];

        public bool TryGetValue(ushort provinceId, out int arrayIndex)
        {
            arrayIndex = index[provinceId];
            return arrayIndex >= 0;
        }

        public bool ContainsKey(ushort provinceId) => index[provinceId] >= 0;

        public int this[ushort provinceId]
        {
            get
            {
                int i = index[provinceId];
                if (i < 0) throw new KeyNotFoundException($"province {provinceId}");
                return i;
            }
            set
            {
                if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
                if (index[provinceId] < 0) count[0] = count[0] + 1;
                index[provinceId] = value;
            }
        }

        public bool TryAdd(ushort provinceId, int arrayIndex)
        {
            if (index[provinceId] >= 0) return false;
            this[provinceId] = arrayIndex;
            return true;
        }

        public void Clear()
        {
            for (int i = 0; i < Size; i++) index[i] = -1;
            count[0] = 0;
        }

        public Enumerator GetEnumerator() => new Enumerator(index);

        /// <summary>The (id, index) pairs in id order.</summary>
        public struct Enumerator
        {
            readonly NativeArray<int> index;
            int id;

            internal Enumerator(NativeArray<int> index) { this.index = index; id = -1; }

            public KeyValuePair<ushort, int> Current => new KeyValuePair<ushort, int>((ushort)id, index[id]);

            public bool MoveNext()
            {
                while (++id < index.Length)
                    if (index[id] >= 0) return true;
                return false;
            }
        }

        public void Dispose()
        {
            if (index.IsCreated) index.Dispose();
            if (count.IsCreated) count.Dispose();
        }
    }
}
