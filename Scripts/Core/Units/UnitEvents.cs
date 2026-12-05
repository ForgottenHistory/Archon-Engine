namespace Core.Units
{
    /// <summary>
    /// Emitted when a new unit is created.
    /// UI can subscribe to show notifications, update displays, etc.
    /// </summary>
    public struct UnitCreatedEvent : IGameEvent
    {
        /// <summary>The unit layer (UnitSystem.Layer) the unit belongs to: 0 is GameState.Units</summary>
        public byte Layer;
        public ushort UnitID;
        public ushort ProvinceID;
        public ushort CountryID;
        public ushort UnitTypeID;
        public ushort UnitCount;
        public float TimeStamp { get; set; }
    }

    /// <summary>
    /// Emitted when a unit is destroyed (disbanded, killed in combat, etc.)
    /// </summary>
    public struct UnitDestroyedEvent : IGameEvent
    {
        /// <summary>The unit layer (UnitSystem.Layer) the unit belongs to: 0 is GameState.Units</summary>
        public byte Layer;
        public ushort UnitID;
        public ushort ProvinceID;
        public ushort CountryID;
        public ushort UnitTypeID;
        public DestructionReason Reason;
        public float TimeStamp { get; set; }
    }

    /// <summary>
    /// Emitted when a unit changes owner (UnitSystem.TransferUnit)
    /// </summary>
    public struct UnitOwnerChangedEvent : IGameEvent
    {
        /// <summary>The unit layer (UnitSystem.Layer) the unit belongs to: 0 is GameState.Units</summary>
        public byte Layer;
        public ushort UnitID;
        public ushort OldCountryID;
        public ushort NewCountryID;
        public float TimeStamp { get; set; }
    }

    /// <summary>
    /// Emitted when a unit moves to a new province
    /// </summary>
    public struct UnitMovedEvent : IGameEvent
    {
        /// <summary>The unit layer (UnitSystem.Layer) the unit belongs to: 0 is GameState.Units</summary>
        public byte Layer;
        public ushort UnitID;
        public ushort OldProvinceID;
        public ushort NewProvinceID;
        public float TimeStamp { get; set; }
    }

    /// <summary>
    /// Emitted when unit count changes (combat, reinforcement, etc.)
    /// RISK-style: Simple number changes instead of percentage-based strength/morale
    /// </summary>
    public struct UnitCountChangedEvent : IGameEvent
    {
        /// <summary>The unit layer (UnitSystem.Layer) the unit belongs to: 0 is GameState.Units</summary>
        public byte Layer;
        public ushort UnitID;
        public ushort OldCount;
        public ushort NewCount;
        public float TimeStamp { get; set; }
    }

    /// <summary>Reason for unit destruction (for statistics, events, etc.)</summary>
    public enum DestructionReason
    {
        Disbanded,      // Player manually disbanded
        Combat,         // Destroyed in battle
        Attrition,      // Starved/lost to terrain
        Merged,         // Merged into another unit
        Event           // Scripted event
    }
}
