using System;
using System.Collections.Generic;
using Unity.Collections;
using Core.Data.SparseData;
using Core.SaveLoad;
using Core.Systems;

namespace Core.Units
{
    /// <summary>
    /// Central manager for all units in the game.
    ///
    /// ARCHITECTURE:
    /// - Hot data: NativeArray of UnitState (8 bytes each)
    /// - Sparse mapping: Province → Unit IDs (scales with actual units, not possible units)
    /// - Cold data: Dictionary for rare data (custom names, history, etc.)
    /// - Movement data: Separate NativeArray for movement points (2 bytes per unit)
    ///
    /// PERFORMANCE:
    /// - 10k units × 8 bytes = 80KB hot data
    /// - 10k units × 2 bytes = 20KB movement data
    /// - Sparse collections scale with usage (not possibility)
    /// - GetUnitsInProvince() is O(m) where m = units in province (typically 1-10)
    ///
    /// PERSISTENCE:
    /// - SaveState/LoadState for all data
    /// - Atomic unit ID assignment (deterministic)
    /// - Command pattern ensures multiplayer safety
    /// </summary>
    public class UnitSystem : IDisposable
    {
        /// <summary>
        /// A unit was destroyed: unit, province, country. Called at once, inside DisbandUnit, after the unit is gone
        /// (HasUnit is false). Game rules use this: UnitDestroyedEvent is queued and delivered once per frame, so it
        /// is for presentation only.
        /// </summary>
        public event System.Action<ushort, ushort, ushort> Destroyed;

        /// <summary>
        /// A unit changed country: unit, old country, new country. Called at once, inside TransferUnit;
        /// UnitOwnerChangedEvent is the queued one, for presentation.
        /// </summary>
        public event System.Action<ushort, ushort, ushort> OwnerChanged;

        /// <summary>
        /// A unit was created: unit, province, country. Called at once, inside CreateUnit and CreateUnitWithStats
        /// (not while a save loads); UnitCreatedEvent is the queued one, for presentation.
        /// </summary>
        public event System.Action<ushort, ushort, ushort> Created;

        /// <summary>
        /// A unit changed province: unit, old province, new province. Called at once, inside MoveUnit, for every
        /// change of place (a march's step and a direct move alike); UnitMovedEvent is the queued one, for
        /// presentation.
        /// </summary>
        public event System.Action<ushort, ushort, ushort> Moved;

        // === Hot Data (Fast Access) ===

        private NativeArray<UnitState> units;
        private int unitCount;
        private int capacity;

        // === Movement Queue (Time-Based Movement) ===

        private UnitMovementQueue movementQueue;

        // === Sparse Mappings (Scale with Usage) ===

        /// <summary>Province → Unit IDs mapping (scales with actual units)</summary>
        private SparseCollectionManager<ushort, ushort> provinceUnits;

        /// <summary>Country → Unit IDs mapping (for "list all my units" queries)</summary>
        private SparseCollectionManager<ushort, ushort> countryUnits;

        // === Cold Data (Rare Access) ===

        private Dictionary<ushort, UnitColdData> unitColdData;

        // === ID Management ===

        // IDs of disbanded units, handed out again only once fresh IDs run out (lowest first: deterministic), so a
        // reference a system still holds to a destroyed unit doesn't silently point at a new one
        private SortedSet<ushort> availableIDs;
        private ushort nextID;

        // === Events ===

        private EventBus eventBus;

        // === Initialization ===

        /// <summary>
        /// Which unit layer this is. A game may keep kinds of units apart in layers of their own (fleets beside
        /// armies: GameState.CreateUnitLayer), each a UnitSystem with its own IDs, province and country mappings,
        /// movement queue and save section. Layer 0 is GameState.Units. Every unit and movement event carries
        /// its layer, so a system that follows one kind of unit skips the others' events (their IDs overlap).
        /// </summary>
        public byte Layer { get; }

        /// <summary>The layer's name ("units" for layer 0): its save section is "UnitSystem:" + Name.</summary>
        public string Name { get; }

        public UnitSystem(int initialCapacity = 10000, EventBus eventBus = null, byte layer = 0, string name = "units")
        {
            this.Layer = layer;
            this.Name = name;
            this.capacity = initialCapacity;
            this.unitCount = 0;
            this.eventBus = eventBus;

            // Allocate hot data
            units = new NativeArray<UnitState>(capacity, Allocator.Persistent);

            // Initialize movement queue
            movementQueue = new UnitMovementQueue(this, eventBus);

            // Initialize sparse collections
            provinceUnits = new SparseCollectionManager<ushort, ushort>();
            provinceUnits.Initialize("ProvinceUnits", initialCapacity * 2); // Province can have multiple units

            countryUnits = new SparseCollectionManager<ushort, ushort>();
            countryUnits.Initialize("CountryUnits", initialCapacity * 2); // Country can have multiple units

            // Initialize cold data
            unitColdData = new Dictionary<ushort, UnitColdData>();

            // Initialize ID management
            availableIDs = new SortedSet<ushort>();
            nextID = 1;  // Start at 1 (0 reserved for "no unit")

            ArchonLogger.Log($"[UnitSystem] Initialized with capacity {capacity}", "core_simulation");
        }

        // === Unit Creation ===

        /// <summary>
        /// Create a new unit with specified troop count (RISK-style).
        /// Returns the assigned unit ID (1-65535).
        /// </summary>
        public ushort CreateUnit(ushort provinceID, ushort countryID, ushort unitTypeID, ushort troopCount = 1)
        {
            // Get next available ID
            ushort unitID = AllocateUnitID();

            if (unitID == 0)
            {
                ArchonLogger.LogError("[UnitSystem] Failed to allocate unit ID - capacity exhausted!", "core_simulation");
                return 0;
            }

            // Create unit state
            UnitState unitState = UnitState.Create(provinceID, countryID, unitTypeID, troopCount);
            units[unitID] = unitState;
            unitCount++;

            // Update sparse mappings
            provinceUnits.Add(provinceID, unitID);
            countryUnits.Add(countryID, unitID);

            Created?.Invoke(unitID, provinceID, countryID);

            // Emit event
            if (eventBus != null)
            {
                eventBus.Emit(new UnitCreatedEvent
                {
                    Layer = this.Layer,
                    UnitID = unitID,
                    ProvinceID = provinceID,
                    CountryID = countryID,
                    UnitTypeID = unitTypeID,
                    UnitCount = troopCount
                });
            }

            ArchonLogger.LogDebug($"UnitSystem: Created unit {unitID} (Type={unitTypeID}, Count={troopCount}) in province {provinceID} for country {countryID}", "core_simulation");
            return unitID;
        }

        /// <summary>
        /// Create a unit with custom stats (for loading saves, reinforcements, etc.)
        /// </summary>
        public ushort CreateUnitWithStats(ushort provinceID, ushort countryID, ushort unitTypeID, ushort unitCount)
        {
            ushort unitID = AllocateUnitID();
            if (unitID == 0) return 0;

            UnitState unitState = UnitState.CreateWithStats(provinceID, countryID, unitTypeID, unitCount);
            units[unitID] = unitState;
            this.unitCount++;

            provinceUnits.Add(provinceID, unitID);
            countryUnits.Add(countryID, unitID);

            // No queued event (used for loading saves too); the synchronous hook still runs
            Created?.Invoke(unitID, provinceID, countryID);

            return unitID;
        }

        // === Unit Destruction ===

        /// <summary>
        /// Disband a unit; its ID is recycled once fresh IDs run out.
        /// </summary>
        public void DisbandUnit(ushort unitID, DestructionReason reason = DestructionReason.Disbanded)
        {
            if (unitID == 0 || unitID >= capacity)
            {
                ArchonLogger.LogWarning($"[UnitSystem] Invalid unit ID {unitID}", "core_simulation");
                return;
            }

            UnitState unit = units[unitID];

            // A destroyed unit's march goes with it (it would otherwise stay queued under its ID)
            movementQueue?.CancelMovement(unitID);

            // Remove from sparse mappings
            provinceUnits.Remove(unit.provinceID, unitID);
            countryUnits.Remove(unit.countryID, unitID);

            // Remove cold data if exists
            unitColdData.Remove(unitID);

            // Clear unit state
            units[unitID] = default;
            unitCount--;

            // Recycle ID
            availableIDs.Add(unitID);

            Destroyed?.Invoke(unitID, unit.provinceID, unit.countryID);

            // Emit event (queued: presentation)
            if (eventBus != null)
            {
                eventBus.Emit(new UnitDestroyedEvent
                {
                    Layer = this.Layer,
                    UnitID = unitID,
                    ProvinceID = unit.provinceID,
                    CountryID = unit.countryID,
                    UnitTypeID = unit.unitTypeID,
                    Reason = reason
                });
            }

            ArchonLogger.LogDebug($"UnitSystem: Disbanded unit {unitID} (Reason={reason})", "core_simulation");
        }

        // === Queries ===

        /// <summary>Get unit state by ID</summary>
        public UnitState GetUnit(ushort unitID)
        {
            Core.Systems.SimulationThread.CheckRead();
            if (unitID == 0 || unitID >= capacity)
                return default;
            return units[unitID];
        }

        /// <summary>Does this unit exist?</summary>
        public bool HasUnit(ushort unitID)
        {
            if (unitID == 0 || unitID >= capacity)
                return false;
            return units[unitID].unitCount > 0;  // unitCount=0 means destroyed/empty slot
        }

        /// <summary>Get all unit IDs in a province, in id order (O(m log m) where m = units in province)</summary>
        public List<ushort> GetUnitsInProvince(ushort provinceID)
        {
            var result = new List<ushort>();
            provinceUnits.ProcessValues(provinceID, (unitID) => result.Add(unitID));
            result.Sort(); // id order: the index's order follows its history of moves (and is rebuilt on a load)
            return result;
        }

        /// <summary>Get count of units in a province</summary>
        public int GetUnitCountInProvince(ushort provinceID)
        {
            return provinceUnits.GetCount(provinceID);
        }

        /// <summary>Get all unit IDs owned by a country, in id order</summary>
        public List<ushort> GetCountryUnits(ushort countryID)
        {
            var result = new List<ushort>();
            countryUnits.ProcessValues(countryID, (unitID) => result.Add(unitID));
            result.Sort(); // id order: the index's order follows its history of moves (and is rebuilt on a load)
            return result;
        }

        /// <summary>Get count of units owned by a country</summary>
        public int GetCountryUnitCount(ushort countryID)
        {
            return countryUnits.GetCount(countryID);
        }

        /// <summary>Get total unit count in the game</summary>
        public int GetUnitCount() => unitCount;

        /// <summary>
        /// Get the IDs of all existing units (O(highest allocated ID)). For presentation code that
        /// starts after units were created, e.g. to seed its state before following unit events.
        /// </summary>
        public List<ushort> GetAllUnits()
        {
            Core.Systems.SimulationThread.CheckRead();
            var result = new List<ushort>(unitCount);
            for (int id = 1; id < nextID && id < capacity; id++)
            {
                if (units[id].unitCount > 0)
                    result.Add((ushort)id);
            }
            return result;
        }

        // === Movement Queue Access ===

        /// <summary>Get the movement queue for time-based movement</summary>
        public UnitMovementQueue MovementQueue => movementQueue;

        // === Modification ===

        /// <summary>Set unit count (RISK-style troop count)</summary>
        public void SetUnitCount(ushort unitID, ushort count)
        {
            if (!HasUnit(unitID)) return;

            ushort oldCount = units[unitID].unitCount;
            UnitState unit = units[unitID];
            unit.unitCount = count;
            units[unitID] = unit;

            // Emit event
            if (eventBus != null && oldCount != count)
            {
                eventBus.Emit(new UnitCountChangedEvent
                {
                    Layer = this.Layer,
                    UnitID = unitID,
                    OldCount = oldCount,
                    NewCount = count
                });
            }

            // Auto-disband if count reaches 0
            if (count == 0)
            {
                DisbandUnit(unitID, DestructionReason.Combat);
            }
        }

        /// <summary>Add troops to unit (reinforcement)</summary>
        public void AddTroops(ushort unitID, ushort amount)
        {
            if (!HasUnit(unitID)) return;
            ushort currentCount = units[unitID].unitCount;
            ushort newCount = (ushort)System.Math.Min(currentCount + amount, ushort.MaxValue);
            SetUnitCount(unitID, newCount);
        }

        /// <summary>Remove troops from unit (combat losses)</summary>
        public void RemoveTroops(ushort unitID, ushort amount)
        {
            if (!HasUnit(unitID)) return;
            ushort currentCount = units[unitID].unitCount;
            ushort newCount = amount >= currentCount ? (ushort)0 : (ushort)(currentCount - amount);
            SetUnitCount(unitID, newCount);
        }

        /// <summary>
        /// Move unit to a new province.
        /// Updates sparse mappings automatically.
        /// </summary>
        public void MoveUnit(ushort unitID, ushort newProvinceID)
        {
            if (!HasUnit(unitID)) return;

            UnitState unit = units[unitID];
            ushort oldProvinceID = unit.provinceID;

            if (oldProvinceID == newProvinceID)
                return;  // Already there

            // Update sparse mapping
            provinceUnits.Remove(oldProvinceID, unitID);
            provinceUnits.Add(newProvinceID, unitID);

            // Update unit state
            unit.provinceID = newProvinceID;
            units[unitID] = unit;

            // Update cold data (track provinces marched)
            if (unitColdData.TryGetValue(unitID, out var coldData))
            {
                coldData.ProvincesMarched++;
            }

            Moved?.Invoke(unitID, oldProvinceID, newProvinceID);

            // Emit event
            if (eventBus != null)
            {
                eventBus.Emit(new UnitMovedEvent
                {
                    Layer = this.Layer,
                    UnitID = unitID,
                    OldProvinceID = oldProvinceID,
                    NewProvinceID = newProvinceID
                });
            }
        }

        /// <summary>
        /// Give a unit to another country (a split country's army, a unit handed over). It stays where it is; its
        /// queued march is cancelled, since the new owner decides where it goes. Emits UnitOwnerChangedEvent.
        /// </summary>
        public void TransferUnit(ushort unitID, ushort newCountryID)
        {
            if (!HasUnit(unitID) || newCountryID == 0) return;

            UnitState unit = units[unitID];
            ushort oldCountryID = unit.countryID;
            if (oldCountryID == newCountryID) return;

            movementQueue?.CancelMovement(unitID);
            countryUnits.Remove(oldCountryID, unitID);
            countryUnits.Add(newCountryID, unitID);
            unit.countryID = newCountryID;
            units[unitID] = unit;

            OwnerChanged?.Invoke(unitID, oldCountryID, newCountryID);

            if (eventBus != null)
            {
                eventBus.Emit(new UnitOwnerChangedEvent
                {
                    Layer = this.Layer,
                    UnitID = unitID,
                    OldCountryID = oldCountryID,
                    NewCountryID = newCountryID
                });
            }
        }

        // === Cold Data Access ===

        /// <summary>Get or create cold data for a unit</summary>
        public UnitColdData GetColdData(ushort unitID)
        {
            if (!unitColdData.TryGetValue(unitID, out var coldData))
            {
                coldData = new UnitColdData();
                unitColdData[unitID] = coldData;
            }
            return coldData;
        }

        /// <summary>Check if unit has cold data</summary>
        public bool HasColdData(ushort unitID)
        {
            return unitColdData.ContainsKey(unitID);
        }

        // === ID Management ===

        private ushort AllocateUnitID()
        {
            // Fresh IDs first: a destroyed unit's ID isn't reused while others remain
            if (nextID < capacity)
                return nextID++;

            // Then recycled IDs, lowest first
            if (availableIDs.Count > 0)
            {
                ushort recycledID = availableIDs.Min;
                availableIDs.Remove(recycledID);
                return recycledID;
            }

            ArchonLogger.LogError($"[UnitSystem] Capacity exhausted! Max units: {capacity}", "core_simulation");
            return 0;
        }

        private void RestoreUnitCount(int count)
        {
            unitCount = count;
        }

        // === Save/Load ===

        public void SaveState(System.IO.BinaryWriter writer)
        {
            writer.Write(capacity);
            writer.Write(unitCount);
            writer.Write(nextID);

            // Write available IDs
            writer.Write(availableIDs.Count);
            foreach (var id in availableIDs)
            {
                writer.Write(id);
            }

            // Write unit states (only active units to save space)
            writer.Write(unitCount);
            for (ushort i = 1; i < nextID; i++)
            {
                if (HasUnit(i))
                {
                    writer.Write(i);  // Unit ID
                    byte[] stateBytes = units[i].ToBytes();
                    writer.Write(stateBytes);
                }
            }

            // Write cold data (only for units that have it)
            writer.Write(unitColdData.Count);
            var coldIds = new System.Collections.Generic.List<ushort>(unitColdData.Keys);
            coldIds.Sort(); // key order: the same state writes the same bytes before and after a load
            foreach (ushort coldId in coldIds)
            {
                var kvp = new System.Collections.Generic.KeyValuePair<ushort, UnitColdData>(coldId, unitColdData[coldId]);
                writer.Write(kvp.Key);  // Unit ID
                SaveUnitColdData(writer, kvp.Value);
            }

            // Write movement queue
            movementQueue.SaveState(writer);

            ArchonLogger.Log($"[UnitSystem] Saved {unitCount} units", "core_simulation");
        }

        public void LoadState(System.IO.BinaryReader reader)
        {
            Clear();

            capacity = reader.ReadInt32();
            int savedUnitCount = reader.ReadInt32();
            nextID = reader.ReadUInt16();

            // Reallocate if needed
            if (units.Length < capacity)
            {
                units.Dispose();
                units = new NativeArray<UnitState>(capacity, Allocator.Persistent);
            }

            // Read available IDs
            int availableIDCount = reader.ReadInt32();
            availableIDs.Clear();
            for (int i = 0; i < availableIDCount; i++)
            {
                availableIDs.Add(reader.ReadUInt16());
            }

            // Read unit states
            int unitsToRead = reader.ReadInt32();
            for (int i = 0; i < unitsToRead; i++)
            {
                ushort unitID = reader.ReadUInt16();
                byte[] stateBytes = reader.ReadBytes(8);
                UnitState state = UnitState.FromBytes(stateBytes);

                units[unitID] = state;

                // Rebuild sparse mappings
                provinceUnits.Add(state.provinceID, unitID);
                countryUnits.Add(state.countryID, unitID);
            }

            // Read cold data
            int coldDataCount = reader.ReadInt32();
            unitColdData.Clear();
            for (int i = 0; i < coldDataCount; i++)
            {
                ushort unitID = reader.ReadUInt16();
                UnitColdData coldData = LoadUnitColdData(reader);
                unitColdData[unitID] = coldData;
            }

            // Read movement queue
            movementQueue.LoadState(reader);

            // Restore internal state
            RestoreUnitCount(savedUnitCount);

            ArchonLogger.Log($"[UnitSystem] Loaded {unitCount} units", "core_simulation");
        }

        private void SaveUnitColdData(System.IO.BinaryWriter writer, UnitColdData coldData)
        {
            SerializationHelper.WriteString(writer, coldData.CustomName ?? "");
            writer.Write(coldData.CreationTick);
            writer.Write(coldData.TotalKills);
            writer.Write(coldData.BattlesCount);
            writer.Write(coldData.ProvincesMarched);

            // Write recent combat history
            writer.Write(coldData.RecentCombatHistory.Count);
            foreach (var provinceID in coldData.RecentCombatHistory)
            {
                writer.Write(provinceID);
            }
        }

        private UnitColdData LoadUnitColdData(System.IO.BinaryReader reader)
        {
            var coldData = new UnitColdData();
            coldData.CustomName = SerializationHelper.ReadString(reader);
            if (string.IsNullOrEmpty(coldData.CustomName))
                coldData.CustomName = null;

            coldData.CreationTick = reader.ReadUInt64();
            coldData.TotalKills = reader.ReadInt32();
            coldData.BattlesCount = reader.ReadInt32();
            coldData.ProvincesMarched = reader.ReadInt32();

            // Read recent combat history
            int historyCount = reader.ReadInt32();
            coldData.RecentCombatHistory.Clear();
            for (int i = 0; i < historyCount; i++)
            {
                coldData.RecentCombatHistory.Add(reader.ReadUInt16());
            }

            return coldData;
        }

        private void Clear()
        {
            // Clear sparse collections
            provinceUnits.Clear();
            countryUnits.Clear();

            // Clear cold data
            unitColdData.Clear();

            // Clear ID tracking
            availableIDs.Clear();

            // Empty every slot: a unit is alive while its slot's unitCount > 0, and a load writes only the units the
            // save holds, so a slot it leaves alone kept the unit the game before the load had there (a 1942 save
            // loaded over a 1936 game kept 476 of its divisions, standing where they started)
            if (units.IsCreated)
                for (int i = 0; i < units.Length; i++) units[i] = default;

            // Reset counter
            unitCount = 0;
        }

        // === Movement Steps ===

        /// <summary>
        /// The end of a game hour (GameState wires it to TimeManager.AfterHour): movement steps once a day (when
        /// the hour started a new day), or hourly when the game sets MovementQueue.TicksPerDay to 24. Synchronous
        /// with the game's own hourly logic, never through the per-frame event queue, so that movement keeps its
        /// order with the simulation however many hours a frame runs.
        /// </summary>
        public void StepHour(bool newDay)
        {
            if (movementQueue == null) return;
            if (movementQueue.TicksPerDay > 1 || newDay) movementQueue.ProcessTick();
        }

        // === Disposal ===

        public void Dispose()
        {
            if (units.IsCreated)
            {
                units.Dispose();
            }

            provinceUnits?.Dispose();
            countryUnits?.Dispose();
        }
    }
}
