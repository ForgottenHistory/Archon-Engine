using System;
using System.Collections.Generic;
using System.IO;
using Core.SaveLoad;

namespace Core.Characters
{
    /// <summary>Whether a character is still in play.</summary>
    public enum CharacterStatus : byte
    {
        Alive = 0,     // in play: recruited by a country (Country != 0) or not yet
        Retired = 1,   // out of play by choice; the record stays (scripts and history may still name them)
        Dead = 2,      // out of play by death
    }

    /// <summary>
    /// ENGINE: the people of a game: rulers, generals, advisors, governors (Docs/Engine/character-system.md).
    ///
    /// A character has a stable string key (the data's id), an int id (1..; 0 is none) handed out in creation order,
    /// the country that has recruited them (0: none), a status, and three sets of interned names:
    /// - roles: what they can be (ruler, general, advisor slot...), each held or not (Active: rules now, is hired,
    ///   commands). A character may have several roles, active at once or not;
    /// - traits: what they are, each under a role or under none (0: the character's own);
    /// - flags: script state.
    /// Role, trait and flag names are the GAME's: the engine only interns them (<see cref="Intern"/>). What a role
    /// does, what a trait grants and who may be hired is GAME policy, kept by the game beside the id.
    ///
    /// Determinism: ids are given in creation order and never reused, lists are in id order, so every machine
    /// that creates the same characters in the same order agrees. Change state only from commands or the
    /// simulation tick. Every change emits a <see cref="CharacterChangedEvent"/>.
    /// </summary>
    public sealed class CharacterSystem
    {
        sealed class Character
        {
            public string Key;
            public ushort Country;
            public CharacterStatus Status;
            public readonly List<(int role, bool active)> Roles = new List<(int, bool)>(2);
            public readonly List<(int role, int trait)> Traits = new List<(int, int)>(4);
            public HashSet<int> Flags;
        }

        readonly List<Character> characters = new List<Character> { null };   // [0]: none
        readonly Dictionary<string, int> byKey = new Dictionary<string, int>(StringComparer.Ordinal);
        readonly Dictionary<ushort, List<int>> byCountry = new Dictionary<ushort, List<int>>();
        readonly List<string> names = new List<string> { null };              // interned names, [0]: none
        readonly Dictionary<string, int> nameIds = new Dictionary<string, int>(StringComparer.Ordinal);
        readonly EventBus eventBus;

        public CharacterSystem(EventBus eventBus = null) { this.eventBus = eventBus; }

        /// <summary>Characters created so far (ids run 1..Count).</summary>
        public int Count => characters.Count - 1;

        // ---- names --------------------------------------------------------------------------------------------

        /// <summary>A role, trait or flag name's id (1..), made on first use.</summary>
        public int Intern(string name)
        {
            if (string.IsNullOrEmpty(name)) return 0;
            if (nameIds.TryGetValue(name, out int id)) return id;
            id = names.Count;
            names.Add(name);
            nameIds[name] = id;
            return id;
        }

        /// <summary>A name's id, 0 when it was never interned (so nobody has it).</summary>
        public int NameId(string name) => name != null && nameIds.TryGetValue(name, out int id) ? id : 0;

        public string Name(int id) => id > 0 && id < names.Count ? names[id] : null;

        // ---- characters ---------------------------------------------------------------------------------------

        /// <summary>Create a character (alive, recruited by country, 0: nobody). A key already in use returns
        /// the existing character unchanged.</summary>
        public int Create(string key, ushort country = 0)
        {
            if (string.IsNullOrEmpty(key)) throw new ArgumentException("a character needs a key", nameof(key));
            if (byKey.TryGetValue(key, out int existing)) return existing;
            int id = characters.Count;
            characters.Add(new Character { Key = key, Country = country });
            byKey[key] = id;
            if (country != 0) Index(country).Add(id);
            Emit(id, CharacterChange.Created);
            return id;
        }

        /// <summary>A character's id by key, 0 when there is none.</summary>
        public int Find(string key) => key != null && byKey.TryGetValue(key, out int id) ? id : 0;

        public bool Exists(int id) => id > 0 && id < characters.Count;
        public string Key(int id) => Exists(id) ? characters[id].Key : null;
        public ushort Country(int id) => Exists(id) ? characters[id].Country : (ushort)0;
        public CharacterStatus Status(int id) => Exists(id) ? characters[id].Status : CharacterStatus.Dead;
        public bool IsAlive(int id) => Exists(id) && characters[id].Status == CharacterStatus.Alive;

        /// <summary>The characters a country has recruited, alive or not, in id order (don't change the list).</summary>
        public IReadOnlyList<int> Of(ushort country) =>
            byCountry.TryGetValue(country, out var list) ? list : (IReadOnlyList<int>)Array.Empty<int>();

        /// <summary>Recruit to a country, or move to another (0: release). Keeps roles, traits and status.</summary>
        public void SetCountry(int id, ushort country)
        {
            if (!Exists(id)) return;
            var c = characters[id];
            if (c.Country == country) return;
            if (c.Country != 0 && byCountry.TryGetValue(c.Country, out var old)) old.Remove(id);
            c.Country = country;
            if (country != 0)
            {
                var list = Index(country);
                int at = list.BinarySearch(id);
                list.Insert(at < 0 ? ~at : at, id);
            }
            Emit(id, CharacterChange.Country);
        }

        /// <summary>Retire or kill (out of play: every role stops being active), or bring back (Alive).</summary>
        public void SetStatus(int id, CharacterStatus status)
        {
            if (!Exists(id)) return;
            var c = characters[id];
            if (c.Status == status) return;
            c.Status = status;
            if (status != CharacterStatus.Alive)
                for (int i = 0; i < c.Roles.Count; i++) c.Roles[i] = (c.Roles[i].role, false);
            Emit(id, CharacterChange.Status);
        }

        // ---- roles --------------------------------------------------------------------------------------------

        public bool HasRole(int id, int role) => IndexOfRole(id, role) >= 0;

        public void AddRole(int id, int role)
        {
            if (!Exists(id) || role == 0 || IndexOfRole(id, role) >= 0) return;
            characters[id].Roles.Add((role, false));
            Emit(id, CharacterChange.Roles, role);
        }

        public void RemoveRole(int id, int role)
        {
            int i = IndexOfRole(id, role);
            if (i < 0) return;
            characters[id].Roles.RemoveAt(i);
            // the role's own traits go with it
            characters[id].Traits.RemoveAll(t => t.role == role);
            Emit(id, CharacterChange.Roles, role);
        }

        /// <summary>Whether the character holds the role now (rules, is hired, commands).</summary>
        public bool IsActive(int id, int role)
        {
            int i = IndexOfRole(id, role);
            return i >= 0 && characters[id].Roles[i].active;
        }

        /// <summary>Hold or leave a role (only an alive character holds one). Adds the role when missing.</summary>
        public void SetActive(int id, int role, bool active)
        {
            if (!Exists(id) || role == 0) return;
            if (active && characters[id].Status != CharacterStatus.Alive) return;
            int i = IndexOfRole(id, role);
            if (i < 0)
            {
                if (!active) return;
                characters[id].Roles.Add((role, true));
            }
            else
            {
                if (characters[id].Roles[i].active == active) return;
                characters[id].Roles[i] = (role, active);
            }
            Emit(id, CharacterChange.Roles, role);
        }

        /// <summary>The character's roles, with whether each is held.</summary>
        public IReadOnlyList<(int role, bool active)> Roles(int id) =>
            Exists(id) ? characters[id].Roles : (IReadOnlyList<(int, bool)>)Array.Empty<(int, bool)>();

        /// <summary>The country's characters with the role (active only, or all alive ones), in id order, into a
        /// list the caller owns (cleared first).</summary>
        public void WithRole(ushort country, int role, bool activeOnly, List<int> into)
        {
            into.Clear();
            if (role == 0 || !byCountry.TryGetValue(country, out var list)) return;
            foreach (int id in list)
            {
                var c = characters[id];
                if (c.Status != CharacterStatus.Alive) continue;
                foreach (var (r, active) in c.Roles)
                    if (r == role && (active || !activeOnly)) { into.Add(id); break; }
            }
        }

        /// <summary>The first (lowest id) of the country's characters holding the role, 0 when none does.</summary>
        public int FirstActive(ushort country, int role)
        {
            if (role == 0 || !byCountry.TryGetValue(country, out var list)) return 0;
            foreach (int id in list)
                if (IsActive(id, role)) return id;
            return 0;
        }

        // ---- traits -------------------------------------------------------------------------------------------

        /// <summary>Whether the character has the trait, under the role (0: under any role or none).</summary>
        public bool HasTrait(int id, int trait, int role = 0)
        {
            if (!Exists(id) || trait == 0) return false;
            foreach (var (r, t) in characters[id].Traits)
                if (t == trait && (role == 0 || r == role)) return true;
            return false;
        }

        /// <summary>Give a trait, under a role (0: the character's own).</summary>
        public void AddTrait(int id, int trait, int role = 0)
        {
            if (!Exists(id) || trait == 0) return;
            var traits = characters[id].Traits;
            if (traits.Contains((role, trait))) return;
            traits.Add((role, trait));
            Emit(id, CharacterChange.Traits, trait);
        }

        /// <summary>Take a trait away, under the role (0: under every role and none).</summary>
        public void RemoveTrait(int id, int trait, int role = 0)
        {
            if (!Exists(id) || trait == 0) return;
            if (characters[id].Traits.RemoveAll(x => x.trait == trait && (role == 0 || x.role == role)) > 0)
                Emit(id, CharacterChange.Traits, trait);
        }

        /// <summary>The character's traits, each with the role it is under (0: none).</summary>
        public IReadOnlyList<(int role, int trait)> Traits(int id) =>
            Exists(id) ? characters[id].Traits : (IReadOnlyList<(int, int)>)Array.Empty<(int, int)>();

        // ---- flags --------------------------------------------------------------------------------------------

        public bool HasFlag(int id, int flag) => Exists(id) && flag != 0 && characters[id].Flags != null && characters[id].Flags.Contains(flag);

        public void SetFlag(int id, int flag, bool set)
        {
            if (!Exists(id) || flag == 0) return;
            var c = characters[id];
            bool changed = set ? (c.Flags ??= new HashSet<int>()).Add(flag) : c.Flags != null && c.Flags.Remove(flag);
            if (changed) Emit(id, CharacterChange.Flags, flag);
        }

        // ---- save and load ------------------------------------------------------------------------------------

        public void Clear()
        {
            characters.RemoveRange(1, characters.Count - 1);
            byKey.Clear();
            byCountry.Clear();
            names.RemoveRange(1, names.Count - 1);
            nameIds.Clear();
        }

        public void SaveState(BinaryWriter writer)
        {
            writer.Write(names.Count - 1);
            for (int i = 1; i < names.Count; i++) SerializationHelper.WriteString(writer, names[i]);
            writer.Write(characters.Count - 1);
            for (int id = 1; id < characters.Count; id++)
            {
                var c = characters[id];
                SerializationHelper.WriteString(writer, c.Key);
                writer.Write(c.Country);
                writer.Write((byte)c.Status);
                writer.Write(c.Roles.Count);
                foreach (var (role, active) in c.Roles) { writer.Write(role); writer.Write(active); }
                writer.Write(c.Traits.Count);
                foreach (var (role, trait) in c.Traits) { writer.Write(role); writer.Write(trait); }
                var flags = c.Flags == null ? new List<int>() : new List<int>(c.Flags);
                flags.Sort();
                writer.Write(flags.Count);
                foreach (int f in flags) writer.Write(f);
            }
        }

        public void LoadState(BinaryReader reader)
        {
            Clear();
            int nameCount = reader.ReadInt32();
            for (int i = 0; i < nameCount; i++) Intern(SerializationHelper.ReadString(reader));
            int count = reader.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                var c = new Character
                {
                    Key = SerializationHelper.ReadString(reader),
                    Country = reader.ReadUInt16(),
                    Status = (CharacterStatus)reader.ReadByte(),
                };
                int roles = reader.ReadInt32();
                for (int k = 0; k < roles; k++) c.Roles.Add((reader.ReadInt32(), reader.ReadBoolean()));
                int traits = reader.ReadInt32();
                for (int k = 0; k < traits; k++) c.Traits.Add((reader.ReadInt32(), reader.ReadInt32()));
                int flags = reader.ReadInt32();
                if (flags > 0) c.Flags = new HashSet<int>();
                for (int k = 0; k < flags; k++) c.Flags.Add(reader.ReadInt32());
                int id = characters.Count;
                characters.Add(c);
                byKey[c.Key] = id;
                if (c.Country != 0) Index(c.Country).Add(id);
            }
        }

        // ---- helpers ------------------------------------------------------------------------------------------

        List<int> Index(ushort country)
        {
            if (!byCountry.TryGetValue(country, out var list)) byCountry[country] = list = new List<int>();
            return list;
        }

        int IndexOfRole(int id, int role)
        {
            if (!Exists(id) || role == 0) return -1;
            var roles = characters[id].Roles;
            for (int i = 0; i < roles.Count; i++)
                if (roles[i].role == role) return i;
            return -1;
        }

        void Emit(int id, CharacterChange change, int what = 0) =>
            eventBus?.Emit(new CharacterChangedEvent { CharacterId = id, Country = characters[id].Country, Change = change, What = what });
    }

    public enum CharacterChange : byte { Created, Country, Status, Roles, Traits, Flags }

    /// <summary>A character changed. What: the role, trait or flag name id the change was about (0: none).</summary>
    public struct CharacterChangedEvent : IGameEvent
    {
        public int CharacterId;
        public ushort Country;
        public CharacterChange Change;
        public int What;
        public float TimeStamp { get; set; }
    }
}
