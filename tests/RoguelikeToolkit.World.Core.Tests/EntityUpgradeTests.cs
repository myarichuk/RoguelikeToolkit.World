using RoguelikeToolkit.World.Core.Entities;

namespace RoguelikeToolkit.World.Core.Tests;

/// <summary>Snapshots and deltas written with yesterday's columns load into today's, keeping every entity id.</summary>
public class EntityUpgradeTests
{
    // Yesterday's structs and today's live in separate classes so that they can share a name, as they would across releases.
    private static class V1
    {
        public struct Health { public short Points; }
        public struct Tile { public int Index; }
        public struct Smell { public long Strength; }
    }

    private static class V2
    {
        public struct Health { public float Points; public float Max; }
        public struct Place { public int Index; }
        public struct Mood { public int Value; }
    }

    private const string Prefix = "EntityUpgradeTests+V1+";

    private static ColumnUpgrades Upgrades() => new ColumnUpgrades()
        .Convert<V1.Health, V2.Health>(Prefix + "Health", h => new V2.Health { Points = h.Points, Max = 100 })
        .Rename<V2.Place>(Prefix + "Tile")
        .Drop(Prefix + "Smell")
        .Added<V2.Mood>();

    private static EntityStore Old()
    {
        var store = new EntityStore();
        store.AddColumn<V1.Smell>();
        store.AddColumn<V1.Health>();
        store.AddColumn<V1.Tile>();
        return store;
    }

    private static EntityStore Today()
    {
        var store = new EntityStore();
        store.AddColumn<V2.Place>();
        store.AddColumn<V2.Mood>();
        store.AddColumn<V2.Health>();
        return store;
    }

    private static EntityId Spawn(EntityStore store, int n)
    {
        var id = store.Create();
        store.GetColumn<V1.Health>()[id].Points = (short)n;
        store.GetColumn<V1.Tile>()[id].Index = n * 3;
        store.GetColumn<V1.Smell>()[id].Strength = -n;
        return id;
    }

    private static MemoryStream Written(Action<Stream> write)
    {
        var stream = new MemoryStream();
        write(stream);
        stream.Position = 0;
        return stream;
    }

    private static void AssertUpgraded(EntityStore old, EntityStore today, IEnumerable<EntityId> ids)
    {
        Assert.Equal((old.Count, old.HighWater), (today.Count, today.HighWater));
        foreach (var id in ids)
        {
            Assert.Equal(old.IsAlive(id), today.IsAlive(id));
            if (!old.IsAlive(id)) continue;
            var health = today.GetColumn<V2.Health>()[id];
            Assert.Equal((old.GetColumn<V1.Health>()[id].Points, 100f), (health.Points, health.Max));
            Assert.Equal(old.GetColumn<V1.Tile>()[id].Index, today.GetColumn<V2.Place>()[id].Index);
            Assert.Equal(0, today.GetColumn<V2.Mood>()[id].Value);
        }
    }

    [Fact]
    public void SnapshotAndItsDeltas_UpgradeTogether()
    {
        var old = Old();
        var ids = Enumerable.Range(0, 3000).Select(n => Spawn(old, n)).ToList();
        for (int n = 0; n < 3000; n += 7) old.Destroy(ids[n]);
        using var full = Written(old.Save);

        var today = Today();
        today.Load(full, Upgrades());
        AssertUpgraded(old, today, ids);

        // A slot freed in one delta and reused with the same values in the next must come back too.
        old.Destroy(ids[1]);
        using var first = Written(old.SaveDelta);
        ids.Add(Spawn(old, 1));
        for (int n = 0; n < 2500; n++) ids.Add(Spawn(old, n)); // grows into new chunks
        using var second = Written(old.SaveDelta);
        today.LoadDelta(first);
        today.LoadDelta(second);
        AssertUpgraded(old, today, ids);

        // A delta in the new layout would follow a snapshot in the old one, so a full save comes first.
        Assert.False(today.CanSaveDelta);
        Assert.Throws<InvalidOperationException>(() => today.SaveDelta(new MemoryStream()));
        using var upgraded = Written(today.Save);
        Assert.True(today.CanSaveDelta);
        var plain = Today();
        plain.Load(upgraded); // no upgrades needed any more
        AssertUpgraded(old, plain, ids);
    }

    [Fact]
    public void Rule_WinsOverAColumnThatStillMatches()
    {
        var old = Old();
        var id = Spawn(old, 5);
        using var full = Written(old.Save);
        var same = Old();
        // Same name and size, new meaning (metres became centimetres): only the rule can tell.
        same.Load(full, new ColumnUpgrades().Convert<V1.Tile, V1.Tile>(Prefix + "Tile", t => new V1.Tile { Index = t.Index * 100 }));
        Assert.Equal(1500, same.GetColumn<V1.Tile>()[id].Index);
    }

    public static TheoryData<string> BrokenUpgrades => new() { "unknown", "added", "stride", "unregistered", "twice" };

    [Theory]
    [MemberData(nameof(BrokenUpgrades))]
    public void Load_RefusesAnUpgradeThatDoesNotAddUp_AndLeavesTheStoreAlone(string problem)
    {
        var old = Old();
        Spawn(old, 1);
        using var full = Written(old.Save);
        var today = Today();
        var kept = today.Create();
        today.GetColumn<V2.Mood>()[kept].Value = 42;

        var upgrades = new ColumnUpgrades();
        if (problem == "stride") upgrades.Convert<V1.Smell, V2.Health>(Prefix + "Health", _ => default);
        else upgrades.Convert<V1.Health, V2.Health>(Prefix + "Health", _ => default);
        if (problem == "unregistered") upgrades.Convert<V1.Tile, V1.Tile>(Prefix + "Tile", t => t);
        else upgrades.Rename<V2.Place>(Prefix + "Tile");
        if (problem == "twice") upgrades.Convert<V1.Smell, V2.Place>(Prefix + "Smell", _ => default);
        else if (problem != "unknown") upgrades.Drop(Prefix + "Smell");
        if (problem != "added") upgrades.Added<V2.Mood>();

        Assert.Throws<InvalidDataException>(() => today.Load(full, upgrades));
        Assert.Equal(1, today.Count);
        Assert.Equal(42, today.GetColumn<V2.Mood>()[kept].Value);
    }

    [Fact]
    public void Load_NamesANewerSnapshot()
    {
        var old = Old();
        using var full = Written(old.Save);
        BitConverter.TryWriteBytes(full.GetBuffer().AsSpan(4), 99);
        Assert.Contains("newer release", Assert.Throws<InvalidDataException>(() => Old().Load(full)).Message);
    }

    [Fact]
    public void AColumnHasOneRule()
    {
        var upgrades = new ColumnUpgrades().Drop("Smell");
        Assert.Throws<ArgumentException>(() => upgrades.Rename<V2.Place>("Smell"));
        Assert.Throws<ArgumentException>(() => upgrades.Drop(""));
    }
}
