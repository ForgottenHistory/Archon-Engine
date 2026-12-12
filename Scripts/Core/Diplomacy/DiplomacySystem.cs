using System.Collections.Generic;
using Core.Data;
using Core.SaveLoad;
using Core.Systems;
using Unity.Collections;

namespace Core.Diplomacy
{
    /// <summary>
    /// ENGINE LAYER - Facade for diplomatic relations between countries
    ///
    /// PATTERN 6: Facade Pattern
    /// - Owns all NativeCollections (data ownership)
    /// - Delegates operations to specialized managers (stateless processors)
    /// - Provides unified API for external systems
    ///
    /// ARCHITECTURE:
    /// - DiplomacyRelationManager: Opinion calculations and modifiers
    /// - DiplomacyWarManager: War state and declarations
    /// - DiplomacyTreatyManager: Treaties (Alliance, NAP, Guarantee, Military Access)
    /// - DiplomacyModifierProcessor: Burst-optimized modifier decay
    /// - DiplomacySaveLoadHandler: Serialization/deserialization
    ///
    /// Performance Targets (Paradox Scale):
    /// - 1000 countries, 30k active relationships
    /// - GetOpinion() &lt;0.1ms (O(1) cache + O(m) modifiers)
    /// - IsAtWar() &lt;0.01ms (HashSet O(1))
    /// - DecayOpinionModifiers() &lt;5ms for 610k modifiers (Burst parallel)
    ///
    /// Pattern Compliance:
    /// - Pattern 6: Facade (delegates to specialized managers)
    /// - Pattern 8: Sparse Collections (store active only)
    /// - Pattern 4: Hot/Cold Separation (RelationData hot, modifiers cold)
    /// - Pattern 5: Fixed-Point Determinism (FixedPoint64 opinions)
    /// - Pattern 17: Single Source of Truth (owns all diplomatic state)
    /// </summary>
    public class DiplomacySystem : GameSystem
    {
        public override string SystemName => "Diplomacy";

        // Reference to GameState (for EventBus access)
        private GameState gameState;

        // ========== DATA OWNERSHIP (Facade owns NativeCollections) ==========

        private NativeParallelHashMap<ulong, RelationData> relations;
        private NativeParallelHashSet<ulong> activeWars;
        private NativeParallelMultiHashMap<ushort, ushort> warsByCountry;
        private NativeList<ModifierWithKey> allModifiers;
        private NativeParallelHashMap<ulong, int> modifierCache;

        // ========== LIFECYCLE ==========

        protected override void OnInitialize()
        {
            ArchonLogger.Log("DiplomacySystem: Initializing...", "core_diplomacy");

            // Get GameState reference for EventBus access
            gameState = GetComponent<GameState>();

            // Allocate NativeCollections with Persistent allocator
            // Pre-allocate for realistic worst case: 350 countries, ~60k relationships max
            relations = new NativeParallelHashMap<ulong, RelationData>(65536, Allocator.Persistent);
            activeWars = new NativeParallelHashSet<ulong>(2048, Allocator.Persistent);
            warsByCountry = new NativeParallelMultiHashMap<ushort, ushort>(2048, Allocator.Persistent);

            // FLAT STORAGE: Pre-allocate for worst case (610k modifiers with keys)
            allModifiers = new NativeList<ModifierWithKey>(655360, Allocator.Persistent);  // 610k + headroom
            modifierCache = new NativeParallelHashMap<ulong, int>(65536, Allocator.Persistent);

            ArchonLogger.Log("DiplomacySystem: Initialized (facade pattern with specialized managers)", "core_diplomacy");
        }

        protected override void OnShutdown()
        {
            ArchonLogger.Log("DiplomacySystem: Shutting down...", "core_diplomacy");

            // Dispose all NativeCollections
            if (relations.IsCreated) relations.Dispose();
            if (activeWars.IsCreated) activeWars.Dispose();
            if (warsByCountry.IsCreated) warsByCountry.Dispose();
            if (allModifiers.IsCreated) allModifiers.Dispose();
            if (modifierCache.IsCreated) modifierCache.Dispose();

            ArchonLogger.Log("DiplomacySystem: Disposed all NativeCollections", "core_diplomacy");
        }

        // ========== OPINION QUERIES (Delegate to DiplomacyRelationManager) ==========

        public FixedPoint64 GetOpinion(ushort country1, ushort country2, int currentTick)
        {
            return DiplomacyRelationManager.GetOpinion(country1, country2, currentTick, relations, allModifiers, modifierCache);
        }

        public FixedPoint64 GetBaseOpinion(ushort country1, ushort country2)
        {
            return DiplomacyRelationManager.GetBaseOpinion(country1, country2, relations);
        }

        public void SetBaseOpinion(ushort country1, ushort country2, FixedPoint64 baseOpinion)
        {
            DiplomacyRelationManager.SetBaseOpinion(country1, country2, baseOpinion, relations);
        }

        public List<ushort> GetCountriesWithOpinionAbove(ushort countryID, FixedPoint64 threshold, int currentTick)
        {
            return DiplomacyRelationManager.GetCountriesWithOpinionAbove(countryID, threshold, currentTick, relations, allModifiers, modifierCache);
        }

        public List<ushort> GetCountriesWithOpinionBelow(ushort countryID, FixedPoint64 threshold, int currentTick)
        {
            return DiplomacyRelationManager.GetCountriesWithOpinionBelow(countryID, threshold, currentTick, relations, allModifiers, modifierCache);
        }

        // ========== MODIFIER MANAGEMENT (Delegate to DiplomacyRelationManager) ==========

        public void AddOpinionModifier(ushort country1, ushort country2, OpinionModifier modifier, int currentTick)
        {
            DiplomacyRelationManager.AddOpinionModifier(country1, country2, modifier, relations, allModifiers, modifierCache);
        }

        public void RemoveOpinionModifier(ushort country1, ushort country2, ushort modifierTypeID)
        {
            DiplomacyRelationManager.RemoveOpinionModifier(country1, country2, modifierTypeID, allModifiers, modifierCache);
        }

        public void DecayOpinionModifiers(int currentTick)
        {
            DiplomacyModifierProcessor.DecayOpinionModifiers(currentTick, allModifiers, modifierCache);
        }

        // ========== WAR QUERIES (Delegate to DiplomacyWarManager) ==========

        public bool IsAtWar(ushort country1, ushort country2)
        {
            return DiplomacyWarManager.IsAtWar(country1, country2, activeWars);
        }

        /// <summary>
        /// Check if a country is at war with anyone.
        /// </summary>
        public bool IsAtWar(ushort countryID)
        {
            return DiplomacyWarManager.HasAnyWar(countryID, warsByCountry);
        }

        public List<ushort> GetEnemies(ushort countryID)
        {
            return DiplomacyWarManager.GetEnemies(countryID, warsByCountry);
        }

        public List<(ushort, ushort)> GetAllWars()
        {
            return DiplomacyWarManager.GetAllWars(activeWars);
        }

        public int GetWarCount()
        {
            return DiplomacyWarManager.GetWarCount(activeWars);
        }

        /// <summary>
        /// Goes up on every war, peace, alliance, pact, guarantee or military-access change (and on load). A system
        /// that caches something derived from relations (who may enter whose land) compares it with the value it
        /// cached at. Not saved: only compare within a run.
        /// </summary>
        public int RelationsVersion { get; private set; }

        // ========== WAR STATE CHANGES (Delegate to DiplomacyWarManager) ==========

        public void DeclareWar(ushort attackerID, ushort defenderID, int currentTick)
        {
            DiplomacyWarManager.DeclareWar(attackerID, defenderID, currentTick, relations, activeWars, warsByCountry, gameState);
            RelationsVersion++;
        }

        public void MakePeace(ushort country1, ushort country2, int currentTick)
        {
            DiplomacyWarManager.MakePeace(country1, country2, currentTick, relations, activeWars, warsByCountry, gameState);
            RelationsVersion++;
        }

        // ========== TREATY QUERIES (Delegate to DiplomacyTreatyManager) ==========

        public bool AreAllied(ushort country1, ushort country2)
        {
            return DiplomacyTreatyManager.AreAllied(country1, country2, relations);
        }

        public bool HasNonAggressionPact(ushort country1, ushort country2)
        {
            return DiplomacyTreatyManager.HasNonAggressionPact(country1, country2, relations);
        }

        public bool IsGuaranteeing(ushort guarantor, ushort guaranteed)
        {
            return DiplomacyTreatyManager.IsGuaranteeing(guarantor, guaranteed, relations);
        }

        public bool HasMilitaryAccess(ushort granter, ushort recipient)
        {
            return DiplomacyTreatyManager.HasMilitaryAccess(granter, recipient, relations);
        }

        public List<ushort> GetAllies(ushort countryID)
        {
            return DiplomacyTreatyManager.GetAllies(countryID, relations);
        }

        public HashSet<ushort> GetAlliesRecursive(ushort countryID)
        {
            return DiplomacyTreatyManager.GetAlliesRecursive(countryID, relations);
        }

        /// <summary>Whether overlord holds subject as its subject (what that means is game policy).</summary>
        public bool IsOverlordOf(ushort overlord, ushort subject) =>
            DiplomacyTreatyManager.IsOverlordOf(overlord, subject, relations);

        /// <summary>Whether either holds the other as its subject.</summary>
        public bool AreOverlordAndSubject(ushort a, ushort b) => IsOverlordOf(a, b) || IsOverlordOf(b, a);

        /// <summary>The country's overlord, 0 if none.</summary>
        public ushort GetOverlord(ushort subject) => DiplomacyTreatyManager.GetOverlord(subject, relations);

        /// <summary>The country's subjects, sorted.</summary>
        public List<ushort> GetSubjects(ushort overlord) => DiplomacyTreatyManager.GetSubjects(overlord, relations);

        /// <summary>Every (overlord, subject) pair, sorted: one pass, for recounts over all countries.</summary>
        public List<(ushort overlord, ushort subject)> GetSubjectPairs() => DiplomacyTreatyManager.GetSubjectPairs(relations);

        public List<ushort> GetGuaranteeing(ushort guarantorID)
        {
            return DiplomacyTreatyManager.GetGuaranteeing(guarantorID, relations);
        }

        public List<ushort> GetGuaranteedBy(ushort guaranteedID)
        {
            return DiplomacyTreatyManager.GetGuaranteedBy(guaranteedID, relations);
        }

        // ========== TREATY STATE CHANGES (Delegate to DiplomacyTreatyManager) ==========

        public void FormAlliance(ushort country1, ushort country2, int currentTick)
        {
            DiplomacyTreatyManager.FormAlliance(country1, country2, relations);
            RelationsVersion++;
        }

        public void BreakAlliance(ushort country1, ushort country2, int currentTick)
        {
            DiplomacyTreatyManager.BreakAlliance(country1, country2, relations);
            RelationsVersion++;
        }

        public void FormNonAggressionPact(ushort country1, ushort country2, int currentTick)
        {
            DiplomacyTreatyManager.FormNonAggressionPact(country1, country2, relations);
            RelationsVersion++;
        }

        public void BreakNonAggressionPact(ushort country1, ushort country2, int currentTick)
        {
            DiplomacyTreatyManager.BreakNonAggressionPact(country1, country2, relations);
            RelationsVersion++;
        }

        /// <summary>Makes subject the overlord's subject, releasing it from any overlord it had. Emits SubjectCreatedEvent.</summary>
        public void MakeSubject(ushort overlord, ushort subject, int currentTick)
        {
            if (overlord == subject) return;
            ushort old = GetOverlord(subject);
            if (old == overlord) return;
            if (old != 0) ReleaseSubject(old, subject, currentTick);
            DiplomacyTreatyManager.MakeSubject(overlord, subject, relations);
            RelationsVersion++;
            gameState.EventBus.Emit(new SubjectCreatedEvent(overlord, subject, currentTick));
        }

        /// <summary>Ends the overlord's hold on subject. Emits SubjectReleasedEvent.</summary>
        public void ReleaseSubject(ushort overlord, ushort subject, int currentTick)
        {
            if (!IsOverlordOf(overlord, subject)) return;
            DiplomacyTreatyManager.ReleaseSubject(overlord, subject, relations);
            RelationsVersion++;
            gameState.EventBus.Emit(new SubjectReleasedEvent(overlord, subject, currentTick));
        }

        public void GuaranteeIndependence(ushort guarantor, ushort guaranteed, int currentTick)
        {
            DiplomacyTreatyManager.GuaranteeIndependence(guarantor, guaranteed, relations);
            RelationsVersion++;
        }

        public void RevokeGuarantee(ushort guarantor, ushort guaranteed, int currentTick)
        {
            DiplomacyTreatyManager.RevokeGuarantee(guarantor, guaranteed, relations);
            RelationsVersion++;
        }

        public void GrantMilitaryAccess(ushort granter, ushort recipient, int currentTick)
        {
            DiplomacyTreatyManager.GrantMilitaryAccess(granter, recipient, relations);
            RelationsVersion++;
        }

        public void RevokeMilitaryAccess(ushort granter, ushort recipient, int currentTick)
        {
            DiplomacyTreatyManager.RevokeMilitaryAccess(granter, recipient, relations);
            RelationsVersion++;
        }

        // ========== SAVE/LOAD (Delegate to DiplomacySaveLoadHandler) ==========

        protected override void OnSave(SaveGameData saveData)
        {
            DiplomacySaveLoadHandler.OnSave(saveData, relations, allModifiers, activeWars);
        }

        protected override void OnLoad(SaveGameData saveData)
        {
            DiplomacySaveLoadHandler.OnLoad(saveData, relations, activeWars, warsByCountry, allModifiers, modifierCache);
            RelationsVersion++;
        }

        // ========== STATISTICS ==========

        public DiplomacyStats GetStats()
        {
            return new DiplomacyStats
            {
                relationshipCount = relations.Count(),
                warCount = activeWars.Count(),
                totalModifiers = allModifiers.Length
            };
        }
    }

    /// <summary>
    /// Statistics for debugging and validation
    /// </summary>
    public struct DiplomacyStats
    {
        public int relationshipCount;
        public int warCount;
        public int totalModifiers;
    }
}
