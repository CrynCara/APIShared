using APIShared.Economy;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using L = APIShared.Economy.FoodRationsLayout;
namespace APIShared.Core.Tests;
[TestClass]
public class FoodRationsStateTests
{
    private static readonly FoodRationIdentity Fish = new("mod.naval", "fish"), Honey = new("mod.honey", "honey"),
        Jam = new("mod.jam", "jam");

    private static int[][] Flags(int foods) => Enumerable.Range(0, foods).Select(_ => new int[L.Players + 1]).ToArray();
    private static int[] Block() => new int[L.DataSize / 4];

    [TestMethod]
    public void EncodingRoundTripsAndStaysWithinItsBound()
    {
        var foods = Enumerable.Range(0, L.MaximumFoods)
            .Select(index => new FoodRationIdentity(new string((char)('a' + index), 128), new string('z', 64))).ToArray();
        var state = FoodRationsState.Empty(foods);
        for (int food = 0; food < foods.Length; food++)
            for (int player = 1; player <= L.Players; player++)
            {
                state.Debt[food][player] = int.MaxValue - food - player;
                state.Forbidden[food][player] = (food + player) % 3 == 0;
            }
        for (int player = 1; player <= L.Players; player++) { state.VarietyEaten[player] = 12; state.Position[player] = player; }
        byte[] bytes = state.Encode();
        Assert.AreEqual(FoodRationsState.MaximumBytes, bytes.Length);
        CollectionAssert.AreEqual(bytes, FoodRationsState.Decode(bytes).Encode());
        Assert.AreEqual(5 + L.Players * 2, FoodRationsState.Empty(Array.Empty<FoodRationIdentity>()).Encode().Length);
    }

    [TestMethod]
    public void DamagedRecordsAreRejected()
    {
        var state = FoodRationsState.Empty(new[] { Honey, Fish }.OrderBy(food => food.Owner, StringComparer.Ordinal).ToArray());
        byte[] good = state.Encode();
        void Rejects(Action<byte[]> damage, int length = -1)
        {
            byte[] bytes = (byte[])good.Clone();
            damage(bytes);
            if (length >= 0) Array.Resize(ref bytes, length);
            Assert.ThrowsExactly<InvalidDataException>(() => FoodRationsState.Decode(bytes));
        }
        Rejects(bytes => bytes[0] ^= 1);                                   // schema
        Rejects(bytes => bytes[4] = 9);                                    // food count
        Rejects(_ => { }, good.Length - 1);                                // short
        Rejects(_ => { }, good.Length + 1);                                // trailing byte
        Rejects(bytes => bytes[good.Length - 1] = 3);                      // position names a food the record lacks
        Rejects(bytes => bytes[good.Length - 2] = 13);                     // variety above twelve
        Rejects(bytes => bytes[good.Length - L.Players * 2 - 2] = 0x80);   // negative debt (high byte of the last debt)
        var unordered = FoodRationsState.Empty(new[] { Fish, Honey });     // "mod.naval" sorts after "mod.honey"
        Assert.ThrowsExactly<InvalidDataException>(() => FoodRationsState.Decode(unordered.Encode()));
        var repeated = FoodRationsState.Empty(new[] { Honey, Honey });
        Assert.ThrowsExactly<InvalidDataException>(() => FoodRationsState.Decode(repeated.Encode()));
    }

    // A save of a player whose only foods are registered ones: pending debt, a ban, variety 2 and a
    // position on the second food. It must arrive in the block before any step runs.
    [TestMethod]
    public void RegisteredFoodOnlySaveRestoresDebtBansVarietyAndPosition()
    {
        var catalog = new[] { Honey, Fish };
        var saved = FoodRationsState.Empty(catalog);
        saved.Debt[0][1] = 3; saved.Debt[1][1] = 1; saved.Forbidden[1][2] = true;
        saved.VarietyEaten[1] = 2; saved.Position[1] = 2;
        var loaded = FoodRationsState.Decode(saved.Encode());
        int[] block = Block();
        block[L.Food(L.Debt, 0, 1)] = 77; block[L.Player(L.VarietyEaten, 1)] = 9;   // stale values are replaced
        int[][] flags = Flags(2);
        loaded.Apply(block, catalog, flags, out int dropped);
        Assert.AreEqual(0, dropped);
        Assert.AreEqual(3, block[L.Food(L.Debt, 0, 1)]);
        Assert.AreEqual(1, block[L.Food(L.Debt, 1, 1)]);
        Assert.AreEqual(1, flags[1][2]);
        Assert.AreEqual(2, block[L.Player(L.VarietyEaten, 1)]);
        Assert.AreEqual(2, block[L.Player(L.Position, 1)]);
        Assert.AreEqual(0, block[L.Food(L.Edible, 0, 1)], "Edible is filled from the restored stock, not from the record.");
        CollectionAssert.AreEqual(saved.Encode(), FoodRationsState.Capture(block, catalog, flags).Encode());
    }

    [TestMethod]
    public void AddingOrRemovingAFoodKeepsTheMeaningOfASave()
    {
        var saved = FoodRationsState.Empty(new[] { Honey, Fish });
        saved.Debt[0][4] = 5; saved.Debt[1][4] = 7; saved.Forbidden[1][4] = true; saved.Position[4] = 2;   // position: fish

        // Jam is new and sorts between honey and fish: fish moves from slot 1 to slot 2.
        var grown = new[] { Honey, Jam, Fish };
        int[] block = Block(); int[][] flags = Flags(3);
        saved.Apply(block, grown, flags, out int dropped);
        Assert.AreEqual(0, dropped);
        Assert.AreEqual(5, block[L.Food(L.Debt, 0, 4)]);
        Assert.AreEqual(0, block[L.Food(L.Debt, 1, 4)]);
        Assert.AreEqual(7, block[L.Food(L.Debt, 2, 4)]);
        Assert.AreEqual(1, flags[2][4]);
        Assert.AreEqual(3, block[L.Player(L.Position, 4)], "The position follows the food identity to its new slot.");

        // Fish is gone: its state is dropped and reported, the position falls back to the native cursor.
        block = Block(); flags = Flags(1);
        saved.Apply(block, new[] { Honey }, flags, out dropped);
        Assert.AreEqual(1, dropped);
        Assert.AreEqual(5, block[L.Food(L.Debt, 0, 4)]);
        Assert.AreEqual(0, block[L.Player(L.Position, 4)]);
    }

    // Host and client diverged in debt and bans; the host's record makes the client equal.
    [TestMethod]
    public void RepairPublishesTheHostStateOnAPeerThatDiffers()
    {
        var catalog = new[] { Honey, Fish };
        int[] host = Block(), client = Block();
        int[][] hostFlags = Flags(2), clientFlags = Flags(2);
        host[L.Food(L.Debt, 0, 1)] = 1; hostFlags[1][2] = 1; host[L.Player(L.VarietyEaten, 1)] = 6; host[L.Player(L.Position, 1)] = 1;
        client[L.Food(L.Debt, 0, 1)] = 0; client[L.Food(L.Debt, 1, 3)] = 4; clientFlags[0][1] = 1;
        client[L.Player(L.VarietyEaten, 1)] = 5; client[L.Player(L.Position, 2)] = 2;
        client[L.Food(L.Eaten, 0, 1)] = 42;   // local diagnostics are not part of the record

        byte[] record = FoodRationsState.Capture(host, catalog, hostFlags).Encode();
        FoodRationsState prepared = FoodRationsState.DecodeForRepair(record, catalog, true);
        prepared.Apply(client, catalog, clientFlags, out _);

        CollectionAssert.AreEqual(record, FoodRationsState.Capture(client, catalog, clientFlags).Encode());
        Assert.AreEqual(1, client[L.Food(L.Debt, 0, 1)]);
        Assert.AreEqual(0, client[L.Food(L.Debt, 1, 3)]);
        Assert.AreEqual(0, clientFlags[0][1]);
        Assert.AreEqual(1, clientFlags[1][2]);
        Assert.AreEqual(42, client[L.Food(L.Eaten, 0, 1)]);
    }

    [TestMethod]
    public void RepairRefusesAnotherCatalogAndMissingState()
    {
        byte[] record = FoodRationsState.Empty(new[] { Honey, Fish }).Encode();
        Assert.ThrowsExactly<InvalidDataException>(() => FoodRationsState.DecodeForRepair(record, new[] { Honey }, true));
        Assert.ThrowsExactly<InvalidDataException>(() => FoodRationsState.DecodeForRepair(record, new[] { Honey, Jam }, true));
        Assert.ThrowsExactly<InvalidDataException>(() => FoodRationsState.DecodeForRepair(record, new[] { Honey, Fish }, false));
        Assert.ThrowsExactly<InvalidDataException>(() => FoodRationsState.DecodeForRepair(ReadOnlySpan<byte>.Empty, new[] { Honey, Fish }, true));
        Assert.IsNull(FoodRationsState.DecodeForRepair(ReadOnlySpan<byte>.Empty, Array.Empty<FoodRationIdentity>(), false));
    }

    private sealed class Food { public string Owner = "", Id = ""; }

    [TestMethod]
    public void AFailedFirstRegistrationLeavesTheNativeSitesUnclaimed()
    {
        var catalog = new FoodRationsCatalog<Food>(food => new FoodRationIdentity(food.Owner, food.Id));
        int published = 0, rolledBack = 0;

        // Preparation (tick source, save record, restore boundary, repair record, agreement) fails first.
        Assert.IsFalse(catalog.TryAdd(new Food { Owner = "mod.honey", Id = "honey" }, "APIShared_Serp",
            _ => "The simulation tick source is unavailable.", () => { published++; return null; }, _ => rolledBack++, out string reason));
        Assert.AreEqual("The simulation tick source is unavailable.", reason);
        Assert.AreEqual(0, published, "The sites must not be published before the service is prepared.");
        Assert.AreEqual(0, rolledBack);
        Assert.AreEqual(0, catalog.Foods.Length);

        // Publication fails: the preparation is rolled back to the previous catalog and nothing is registered.
        Food[] restored = null!;
        Assert.IsFalse(catalog.TryAdd(new Food { Owner = "mod.honey", Id = "honey" }, "APIShared_Serp",
            _ => null, () => "The live bytes differ.", previous => restored = previous, out reason));
        Assert.AreEqual("The live bytes differ.", reason);
        Assert.IsNotNull(restored);
        Assert.AreEqual(0, restored.Length);
        Assert.AreEqual(0, catalog.Foods.Length);

        // The retry succeeds, and later foods are ordered by owner and ID whatever the registration order.
        Food[] seen = null!;
        Assert.IsTrue(catalog.TryAdd(new Food { Owner = "mod.naval", Id = "fish" }, "APIShared_Serp",
            next => { seen = next; return null; }, () => { published++; return null; }, null, out reason));
        Assert.IsTrue(catalog.TryAdd(new Food { Owner = "mod.honey", Id = "honey" }, "APIShared_Serp",
            next => { seen = next; return null; }, () => { published++; return null; }, null, out reason));
        Assert.AreEqual(2, published);
        CollectionAssert.AreEqual(new[] { "honey", "fish" }, catalog.Foods.Select(food => food.Id).ToArray());
        CollectionAssert.AreEqual(new[] { "honey", "fish" }, seen.Select(food => food.Id).ToArray());

        Assert.IsFalse(catalog.TryAdd(new Food { Owner = "mod.honey", Id = "honey" }, "APIShared_Serp", _ => null, () => null, null, out _));
        Assert.IsFalse(catalog.TryAdd(new Food { Owner = "APIShared_Serp", Id = "own" }, "APIShared_Serp", _ => null, () => null, null, out _));
        Assert.IsFalse(catalog.TryAdd(new Food { Owner = "mod honey", Id = "x" }, "APIShared_Serp", _ => null, () => null, null, out _));
    }
}
