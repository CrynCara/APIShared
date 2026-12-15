using System;
using System.Collections.Generic;
using System.IO;

namespace APIShared.Economy
{
    // Layout of the ration data block (own read/write memory, never freed; Int32 fields). Per-food
    // tables hold sixteen Int32 per food slot, indexed by player ID; per-player tables are indexed by
    // player ID:
    //   Edible[slot][p]  units player p may eat in this step (stock minus debt; 0 = not a food now)
    //   Debt[slot][p]    units eaten but not yet withdrawn from the food's storage
    //   Eaten[slot][p]   units eaten since the mission started or loaded
    //   VarietyEaten[p]  food types at the last eat event, registered foods included (natively capped at 4)
    //   StoredTypes[p]   copy of 0x20A0 written by the tick callback
    //   LastBonus[p]     popularity last added for more than four types
    //   NativeEaten[p]   native units removed by the eat stub since the mission started or loaded
    //   Position[p]      0 = the native cursor decides; k = the last unit came from registered slot k-1
    // Only the simulation thread writes; other threads read single aligned Int32 values.
    internal static class FoodRationsLayout
    {
        internal const int MaximumFoods = 8;
        internal const int NativeFoods = 4;
        internal const int RotationSlots = NativeFoods + MaximumFoods;
        internal const int FoodStride = 0x40;
        internal const int Edible = 0x000, Debt = 0x200, Eaten = 0x400;
        internal const int VarietyEaten = 0x600, StoredTypes = 0x640, LastBonus = 0x680, NativeEaten = 0x6C0, Position = 0x700;
        internal const int DataSize = 0x740;
        internal const int Players = 8;

        internal static int Food(int table, int slot, int player) => (table + slot * FoodStride) / 4 + player;
        internal static int Player(int table, int player) => table / 4 + player;
    }

    // Stable identity of a registered food: what save and repair records refer to, never the slot.
    internal readonly struct FoodRationIdentity : IEquatable<FoodRationIdentity>
    {
        internal FoodRationIdentity(string owner, string id) { Owner = owner; Id = id; }
        internal readonly string Owner, Id;
        public bool Equals(FoodRationIdentity other) =>
            StringComparer.Ordinal.Equals(Owner, other.Owner) && StringComparer.Ordinal.Equals(Id, other.Id);
        public override bool Equals(object value) => value is FoodRationIdentity other && Equals(other);
        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Owner ?? "") * 397 ^ StringComparer.Ordinal.GetHashCode(Id ?? "");
        internal static int Compare(FoodRationIdentity x, FoodRationIdentity y)
        {
            int owner = StringComparer.Ordinal.Compare(x.Owner, y.Owner);
            return owner != 0 ? owner : StringComparer.Ordinal.Compare(x.Id, y.Id);
        }

        internal static bool IsValidOwner(string owner)
        {
            if (string.IsNullOrWhiteSpace(owner) || owner.Length > 128) return false;
            foreach (char c in owner) if (c < 0x21 || c > 0x7E) return false;
            return true;
        }

        internal static bool IsValidId(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > 64) return false;
            foreach (char c in id) if (c < 0x21 || c > 0x7E) return false;
            return true;
        }
    }

    // The simulation state the ration service owns, detached from slots: pending withdrawals and
    // "do not eat" flags per food identity and player, the food types at the last eat event and the
    // rotation position per player. One canonical encoding serves the save record and the
    // multiplayer repair record.
    //
    // Encoding (little endian), version 1:
    //   u32 magic 'FRS1', u8 food count (0-8),
    //   per food, ordered ordinally by owner and ID: u8 owner length, ASCII owner, u8 ID length, ASCII ID,
    //   per food: 8 x i32 debt (players 1-8, >= 0), u8 forbidden bit mask (bit p-1),
    //   per player 1-8: u8 variety eaten (0-12), u8 position (0 = native cursor, k = food k-1 of this record).
    internal sealed class FoodRationsState
    {
        internal const uint Magic = 0x31535246;
        internal const int MaximumBytes = 4 + 1 + FoodRationsLayout.MaximumFoods * (2 + 128 + 64) +
            FoodRationsLayout.MaximumFoods * (FoodRationsLayout.Players * 4 + 1) + FoodRationsLayout.Players * 2;

        internal FoodRationIdentity[] Foods = Array.Empty<FoodRationIdentity>();
        internal int[][] Debt = Array.Empty<int[]>();          // [food][player 0-8]
        internal bool[][] Forbidden = Array.Empty<bool[]>();   // [food][player 0-8]
        internal readonly int[] VarietyEaten = new int[FoodRationsLayout.Players + 1];
        internal readonly int[] Position = new int[FoodRationsLayout.Players + 1];   // 0 or food index + 1

        internal static FoodRationsState Empty(IReadOnlyList<FoodRationIdentity> foods)
        {
            var state = new FoodRationsState { Foods = new FoodRationIdentity[foods.Count] };
            state.Debt = new int[foods.Count][];
            state.Forbidden = new bool[foods.Count][];
            for (int food = 0; food < foods.Count; food++)
            {
                state.Foods[food] = foods[food];
                state.Debt[food] = new int[FoodRationsLayout.Players + 1];
                state.Forbidden[food] = new bool[FoodRationsLayout.Players + 1];
            }
            return state;
        }

        // Reads the live block. <foods> and <forbidden> are in slot order.
        internal static FoodRationsState Capture(ReadOnlySpan<int> block, IReadOnlyList<FoodRationIdentity> foods, IReadOnlyList<int[]> forbidden)
        {
            FoodRationsState state = Empty(foods);
            for (int slot = 0; slot < foods.Count; slot++)
                for (int player = 1; player <= FoodRationsLayout.Players; player++)
                {
                    state.Debt[slot][player] = Math.Max(0, block[FoodRationsLayout.Food(FoodRationsLayout.Debt, slot, player)]);
                    state.Forbidden[slot][player] = forbidden[slot][player] != 0;
                }
            for (int player = 1; player <= FoodRationsLayout.Players; player++)
            {
                int variety = block[FoodRationsLayout.Player(FoodRationsLayout.VarietyEaten, player)];
                state.VarietyEaten[player] = variety < 0 || variety > FoodRationsLayout.RotationSlots ? 0 : variety;
                int position = block[FoodRationsLayout.Player(FoodRationsLayout.Position, player)];
                state.Position[player] = position < 1 || position > foods.Count ? 0 : position;
            }
            return state;
        }

        // Writes this state into the live block for the catalog in slot order. Foods are matched by
        // identity, so a catalog that gained or lost a food keeps the meaning of every other entry;
        // state of a food that is no longer registered is dropped and counted in <dropped>. Edible,
        // counters and diagnostics are not touched. Allocation-free and non-throwing for a state
        // that Decode or Capture produced.
        internal void Apply(Span<int> block, IReadOnlyList<FoodRationIdentity> foods, IReadOnlyList<int[]> forbidden, out int dropped)
        {
            dropped = 0;
            for (int slot = 0; slot < foods.Count; slot++)
            {
                int source = IndexOf(foods[slot]);
                for (int player = 1; player <= FoodRationsLayout.Players; player++)
                {
                    block[FoodRationsLayout.Food(FoodRationsLayout.Debt, slot, player)] = source < 0 ? 0 : Debt[source][player];
                    forbidden[slot][player] = source >= 0 && Forbidden[source][player] ? 1 : 0;
                }
            }
            for (int food = 0; food < Foods.Length; food++)
            {
                if (IndexIn(foods, Foods[food]) >= 0) continue;
                for (int player = 1; player <= FoodRationsLayout.Players; player++)
                    if (Debt[food][player] != 0 || Forbidden[food][player]) { dropped++; break; }
            }
            for (int player = 1; player <= FoodRationsLayout.Players; player++)
            {
                block[FoodRationsLayout.Player(FoodRationsLayout.VarietyEaten, player)] = VarietyEaten[player];
                int slot = Position[player] == 0 ? -1 : IndexIn(foods, Foods[Position[player] - 1]);
                block[FoodRationsLayout.Player(FoodRationsLayout.Position, player)] = slot + 1;
            }
        }

        internal bool HasSameFoods(IReadOnlyList<FoodRationIdentity> foods)
        {
            if (foods.Count != Foods.Length) return false;
            for (int index = 0; index < Foods.Length; index++) if (!Foods[index].Equals(foods[index])) return false;
            return true;
        }

        private int IndexOf(FoodRationIdentity identity)
        {
            for (int index = 0; index < Foods.Length; index++) if (Foods[index].Equals(identity)) return index;
            return -1;
        }

        private static int IndexIn(IReadOnlyList<FoodRationIdentity> foods, FoodRationIdentity identity)
        {
            for (int index = 0; index < foods.Count; index++) if (foods[index].Equals(identity)) return index;
            return -1;
        }

        internal byte[] Encode()
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(Magic);
                writer.Write((byte)Foods.Length);
                foreach (FoodRationIdentity food in Foods)
                {
                    WriteAscii(writer, food.Owner);
                    WriteAscii(writer, food.Id);
                }
                for (int food = 0; food < Foods.Length; food++)
                {
                    int mask = 0;
                    for (int player = 1; player <= FoodRationsLayout.Players; player++)
                    {
                        writer.Write(Debt[food][player]);
                        if (Forbidden[food][player]) mask |= 1 << (player - 1);
                    }
                    writer.Write((byte)mask);
                }
                for (int player = 1; player <= FoodRationsLayout.Players; player++)
                {
                    writer.Write((byte)VarietyEaten[player]);
                    writer.Write((byte)Position[player]);
                }
                writer.Flush();
                return stream.ToArray();
            }
        }

        private static void WriteAscii(BinaryWriter writer, string text)
        {
            writer.Write((byte)text.Length);
            foreach (char c in text) writer.Write((byte)c);
        }

        /// <summary>Decodes and validates completely; throws <see cref="InvalidDataException"/> for anything else.</summary>
        internal static FoodRationsState Decode(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length < 5 || bytes.Length > MaximumBytes) throw new InvalidDataException("Invalid ration state length.");
            if (BitConverter.ToUInt32(bytes.Slice(0, 4).ToArray(), 0) != Magic) throw new InvalidDataException("Unknown ration state schema.");
            int count = bytes[4], offset = 5;
            if (count > FoodRationsLayout.MaximumFoods) throw new InvalidDataException("Too many ration foods.");
            var foods = new FoodRationIdentity[count];
            for (int food = 0; food < count; food++)
            {
                string owner = ReadAscii(bytes, ref offset), id = ReadAscii(bytes, ref offset);
                if (!FoodRationIdentity.IsValidOwner(owner) || !FoodRationIdentity.IsValidId(id))
                    throw new InvalidDataException("Invalid ration food identity.");
                foods[food] = new FoodRationIdentity(owner, id);
                if (food > 0 && FoodRationIdentity.Compare(foods[food - 1], foods[food]) >= 0)
                    throw new InvalidDataException("Ration food identities are unordered or repeated.");
            }
            int rest = count * (FoodRationsLayout.Players * 4 + 1) + FoodRationsLayout.Players * 2;
            if (bytes.Length - offset != rest) throw new InvalidDataException("Invalid ration state size.");
            FoodRationsState state = Empty(foods);
            for (int food = 0; food < count; food++)
            {
                for (int player = 1; player <= FoodRationsLayout.Players; player++)
                {
                    int debt = bytes[offset] | bytes[offset + 1] << 8 | bytes[offset + 2] << 16 | bytes[offset + 3] << 24;
                    offset += 4;
                    if (debt < 0) throw new InvalidDataException("Negative ration debt.");
                    state.Debt[food][player] = debt;
                }
                int mask = bytes[offset++];
                for (int player = 1; player <= FoodRationsLayout.Players; player++)
                    state.Forbidden[food][player] = (mask & 1 << (player - 1)) != 0;
            }
            for (int player = 1; player <= FoodRationsLayout.Players; player++)
            {
                int variety = bytes[offset++], position = bytes[offset++];
                if (variety > FoodRationsLayout.RotationSlots || position > count)
                    throw new InvalidDataException("Invalid ration variety or position.");
                state.VarietyEaten[player] = variety;
                state.Position[player] = position;
            }
            return state;
        }

        // Multiplayer repair: the host's bytes against this peer's catalog. The catalog was agreed
        // before the world started, so different identities are a fault, never a mapping.
        internal static FoodRationsState DecodeForRepair(ReadOnlySpan<byte> bytes, IReadOnlyList<FoodRationIdentity> catalog, bool published)
        {
            if (bytes.IsEmpty)
            {
                if (published) throw new InvalidDataException("The host sent no ration state.");
                return null;
            }
            FoodRationsState state = Decode(bytes);
            if (!published || !state.HasSameFoods(catalog))
                throw new InvalidDataException("The host's ration foods differ from the agreed catalog.");
            return state;
        }

        private static string ReadAscii(ReadOnlySpan<byte> bytes, ref int offset)
        {
            if (offset >= bytes.Length) throw new InvalidDataException("Short ration state.");
            int length = bytes[offset++];
            if (length == 0 || offset + length > bytes.Length) throw new InvalidDataException("Short ration state.");
            var text = new char[length];
            for (int index = 0; index < length; index++) text[index] = (char)bytes[offset + index];
            offset += length;
            return new string(text);
        }
    }

    // The catalog of registered foods and the order in which a registration takes effect: the
    // candidate is validated, then everything that can fail without touching the game is prepared,
    // and only then the native sites are published. A failure at any step leaves the catalog and,
    // before publication, the native sites as they were.
    internal sealed class FoodRationsCatalog<TFood> where TFood : class
    {
        private readonly Func<TFood, FoodRationIdentity> identity;
        private TFood[] foods = Array.Empty<TFood>();

        internal FoodRationsCatalog(Func<TFood, FoodRationIdentity> identity) { this.identity = identity; }

        internal TFood[] Foods => System.Threading.Volatile.Read(ref foods);

        internal static FoodRationIdentity[] Identities(TFood[] foods, Func<TFood, FoodRationIdentity> identity)
        {
            var result = new FoodRationIdentity[foods.Length];
            for (int index = 0; index < foods.Length; index++) result[index] = identity(foods[index]);
            return result;
        }

        /// <param name="prepare">Receives the catalog as it would be; returns null or why it cannot be prepared. Must leave the native sites untouched.</param>
        /// <param name="publish">Publishes the native sites; returns null or why not. Runs only after <paramref name="prepare"/> succeeded.</param>
        /// <param name="rollback">Undoes <paramref name="prepare"/> for the previous catalog when publication fails; may be null.</param>
        internal bool TryAdd(TFood candidate, string ownOwner, Func<TFood[], string> prepare, Func<string> publish,
            Action<TFood[]> rollback, out string reason)
        {
            FoodRationIdentity key = identity(candidate);
            if (!FoodRationIdentity.IsValidOwner(key.Owner) || StringComparer.Ordinal.Equals(key.Owner, ownOwner) ||
                !FoodRationIdentity.IsValidId(key.Id))
            { reason = "A consumer GUID of 1-128 and a food ID of 1-64 printable ASCII characters are required."; return false; }
            TFood[] current = foods;
            foreach (TFood existing in current)
                if (identity(existing).Equals(key)) { reason = "This owner already registered that food ID."; return false; }
            if (current.Length >= FoodRationsLayout.MaximumFoods)
            { reason = "At most " + FoodRationsLayout.MaximumFoods + " ration foods can be registered."; return false; }

            var next = new TFood[current.Length + 1];
            Array.Copy(current, next, current.Length);
            next[current.Length] = candidate;
            Array.Sort(next, (x, y) => FoodRationIdentity.Compare(identity(x), identity(y)));

            reason = prepare(next);
            if (reason != null) return false;
            reason = publish();
            if (reason != null) { rollback?.Invoke(current); return false; }
            System.Threading.Volatile.Write(ref foods, next);
            reason = string.Empty;
            return true;
        }
    }
}
