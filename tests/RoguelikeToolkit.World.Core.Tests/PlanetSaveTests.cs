using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using RoguelikeToolkit.World.Core.Biomes;
using RoguelikeToolkit.World.Core.Elevation;
using RoguelikeToolkit.World.Core.History;
using RoguelikeToolkit.World.Core.Lithosphere;
using RoguelikeToolkit.World.Core.Primitives;
using RoguelikeToolkit.World.Core.Settlement;
using RoguelikeToolkit.World.Core.Storage;

namespace RoguelikeToolkit.World.Core.Tests;

/// <summary>A saved planet comes back exactly as it was, whatever the generator would make of its seed today.</summary>
public class PlanetSaveTests
{
    private static byte[] Save(World world)
    {
        using var stream = new MemoryStream();
        world.SavePlanet(stream);
        return stream.ToArray();
    }

    private static World Load(byte[] bytes, WorldBuilder? builder = null, HistoryCatalog? history = null)
        => (builder ?? new WorldBuilder()).Load(new MemoryStream(bytes), history);

    private static HistoryCatalog Copy(HistoryCatalog history) => HistoryCatalog.Load(new MemoryStream(history.ToBytes()));

    [Theory]
    [InlineData(42, 3, false, false)]
    [InlineData(7, 4, true, false)]
    [InlineData(11, 3, true, true)]
    public void SavedPlanet_ComesBackIdentical(int seed, int size, bool edits, bool landUse)
    {
        var builder = new WorldBuilder().WithSize(size).WithSeed(seed).WithPlateCount(17);
        if (edits) builder.WithUserEdits();
        if (landUse) builder.WithLandUse();
        using var world = builder.Build();
        byte[] saved = Save(world);

        // A plain builder is enough: seed, size, plates and optional layers all come from the save.
        using var loaded = Load(saved, history: Copy(world.History));

        Assert.Equal((world.Seed, world.Size, world.GeneratorVersion), (loaded.Seed, loaded.Size, loaded.GeneratorVersion));
        foreach (var layer in world.Map.DataStore.Layers())
            Assert.True(world.Map.DataStore.LayerBytes(layer.Type).SequenceEqual(loaded.Map.DataStore.LayerBytes(layer.Type)), layer.Type.Name);
        Assert.Equal(world.Rivers.Rivers.Select((_, i) => world.RiverToWkt(i)), loaded.Rivers.Rivers.Select((_, i) => loaded.RiverToWkt(i)));
        Assert.Equal(world.Ranges.Features.Select(f => (f.Id, f.Kind, string.Join(",", f.Tiles))), loaded.Ranges.Features.Select(f => (f.Id, f.Kind, string.Join(",", f.Tiles))));
        Assert.Equal(world.Deposits.Deposits.Select(d => (d.Id, d.Type, d.TileIndex, d.Richness, d.Size)), loaded.Deposits.Deposits.Select(d => (d.Id, d.Type, d.TileIndex, d.Richness, d.Size)));
        Assert.Equal(world.History.ToBytes(), loaded.History.ToBytes());
        foreach (int tile in new[] { 0, world.TileCount / 2, world.TileCount - 1 })
        {
            Assert.Equal(world.GetRegion(tile).Cells, loaded.GetRegion(tile).Cells);
            Assert.Equal(world.Index.TilesOfKind(Queries.FeatureKind.River), loaded.Index.TilesOfKind(Queries.FeatureKind.River));
        }
        Assert.Equal(saved, Save(loaded)); // covers every remaining field, water bodies included
    }

    [Fact]
    public void Load_KeepsTheSavedTerrain_WhenTheGeneratorWouldMakeAnother()
    {
        using var world = new WorldBuilder().WithSeed(5).WithoutHistory().Build();
        var heights = world.Map.DataStore.GetSpan<ElevationInfo>();
        for (int i = 0; i < heights.Length; i++) heights[i].Height = i; // terrain no generator produces
        world.Deposits.Deposits.Clear();
        world.Deposits.Deposits.Add(new Deposit(900, DepositType.Gold, 3, 0.9f));

        byte[] saved = Save(world);
        BitConverter.TryWriteBytes(saved.AsSpan(8), 77); // the generator version of some other release
        using var loaded = Load(saved, new WorldBuilder().WithoutHistory());

        Assert.Equal(77, loaded.GeneratorVersion);
        Assert.Equal(100f, loaded.Map.DataStore.GetRef<ElevationInfo>(100).Height);
        Assert.Equal(900, Assert.Single(loaded.Deposits.Deposits).Id);
        Assert.Equal(saved, Save(loaded)); // still marked with the generator that made it
    }

    [Fact]
    public void LoadedWorld_RecomputesAndResimulates_LikeTheOriginal()
    {
        WorldBuilder Builder() => new WorldBuilder().WithSeed(9).WithUserEdits()
            .WithPlanet(new PlanetParameters { ObliquityDegrees = 40, StellarFlux = 1.1 });
        using var world = Builder().Build();
        // The planet parameters are deliberately left off this builder: they come from the save.
        using var loaded = Load(Save(world), new WorldBuilder(), Copy(world.History));
        Assert.Equal((40.0, 1.1), (loaded.Planet.ObliquityDegrees, loaded.Planet.StellarFlux));

        foreach (var w in new[] { world, loaded })
        {
            w.Edits[200].HeightDelta = 0.4f;
            w.Recompute();
        }
        Assert.Equal(Save(world), Save(loaded));
        Assert.Equal(world.History.ToBytes(), loaded.History.ToBytes());

        world.RegenerateHistory();
        loaded.RegenerateHistory();
        Assert.Equal(world.History.ToBytes(), loaded.History.ToBytes());
    }

    [Fact]
    public void Load_AddsAnEmptyEditLayer_WhenTheGameBecomesEditable()
    {
        using var world = new WorldBuilder().WithoutHistory().Build();
        using var loaded = Load(Save(world), new WorldBuilder().WithoutHistory().WithUserEdits());
        Assert.True(loaded.Editable);
        Assert.True(loaded.Edits.ToArray().All(e => e.Equals(default(UserEditInfo))));
    }

    [Fact]
    public void Load_LeavesTheStreamAfterThePlanet()
    {
        using var world = new WorldBuilder().WithSize(1).WithoutHistory().Build();
        var stream = new MemoryStream();
        world.SavePlanet(stream);
        long end = stream.Position;
        stream.Write(new byte[10]);
        stream.Position = 0;
        using var loaded = new WorldBuilder().WithoutHistory().Load(stream);
        Assert.Equal(end, stream.Position);
    }

    [Fact]
    public void Load_RefusesWhatItCannotHonour()
    {
        using var world = new WorldBuilder().WithSize(1).WithoutHistory().Build();
        byte[] saved = Save(world);

        Assert.Throws<InvalidDataException>(() => Load(saved, new WorldBuilder().WithLandUse()));
        Assert.Throws<ArgumentException>(() => Load(saved, history: new HistoryCatalog(world.Seed + 1)));
        Assert.Throws<InvalidOperationException>(() => Load(saved, new WorldBuilder().WithFilePath("planet.bin")));

        byte[] newer = (byte[])saved.Clone();
        BitConverter.TryWriteBytes(newer.AsSpan(4), PlanetStream.FormatVersion + 1);
        Assert.Contains("reads up to", Assert.Throws<InvalidDataException>(() => Load(newer)).Message);

        var locked = new PlanetParameters { Insolation = new TidallyLockedInsolation(new Vector3D(1, 0, 0)) };
        using var custom = new WorldBuilder().WithSize(1).WithoutHistory().WithPlanet(locked).Build();
        Assert.Throws<InvalidDataException>(() => Load(Save(custom)));
        using var again = Load(Save(custom), new WorldBuilder().WithoutHistory().WithPlanet(locked));
        Assert.Same(locked.Insolation, again.Planet.Insolation);
    }

    [Fact]
    public void Load_RefusesEveryTruncation_AndEveryDamagedByteOutsideTheHeader()
    {
        using var world = new WorldBuilder().WithSize(0).WithoutHistory().Build();
        byte[] saved = Save(world);
        for (int length = 0; length < saved.Length; length += length < 400 ? 1 : 97)
            Assert.Throws<InvalidDataException>(() => Load(saved.AsSpan(0, length).ToArray()));

        int header = 53 + 24 * world.Map.DataStore.Layers().Count;
        for (int at = header; at < saved.Length; at += 61)
        {
            byte[] damaged = (byte[])saved.Clone();
            damaged[at] ^= 0x10;
            Assert.Throws<InvalidDataException>(() => Load(damaged));
        }
    }

    // A planet written by format 1. This file is never regenerated: when the format or a layer struct changes, raise
    // PlanetStream.FormatVersion, keep this test passing by reading the old layout, and add a file for the new one.
    [Fact]
    public void Format1Fixture_StillLoads()
    {
        using var loaded = Load(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "planet-format1.bin")), new WorldBuilder().WithoutHistory());
        Assert.Equal((4, 1, 1), (loaded.Seed, loaded.Size, loaded.GeneratorVersion));
        Assert.Equal("8CEC3F972C1966078B5AD24585D1C060A7C39C5CE6A2FFC18E07596C0DFA718F", Digest(loaded));
    }

    private static string Digest(World world)
    {
        var text = new StringBuilder();
        foreach (var e in world.Map.DataStore.GetSpan<ElevationInfo>()) text.Append(BitConverter.SingleToInt32Bits(e.Height)).Append(' ');
        foreach (var b in world.Map.DataStore.GetSpan<BiomeInfo>()) text.Append(b.Biome).Append(' ');
        foreach (var d in world.Deposits.Deposits) text.Append(d.Id).Append(':').Append(d.Type).Append('@').Append(d.TileIndex).Append(' ');
        foreach (var r in world.Rivers.Rivers) text.Append(r.Id).Append(':').AppendJoin(',', r.Path).Append(' ');
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(text.ToString())));
    }

    // One row per generator version. Re-pinning GoldenWorldTests means the generator changed, so raise
    // WorldBuilder.GeneratorVersion and add a row; never edit a row that has shipped.
    [Fact]
    public void GeneratorVersion_IsRaisedWithTheGoldenHashes()
    {
        var goldenOfVersion = new Dictionary<int, string> { [1] = "9115FA0E15F6817856F1FE5AB4C86A075C3652613196581806113D0403BC78F1" };
        var pins = typeof(GoldenWorldTests).GetMethods()
            .Where(m => m.IsDefined(typeof(TheoryAttribute)))
            .OrderBy(m => m.Name, StringComparer.Ordinal)
            .SelectMany(m => m.GetCustomAttributesData().Where(a => a.AttributeType == typeof(InlineDataAttribute))
                .Select(a => string.Join("|", ((IEnumerable<CustomAttributeTypedArgument>)a.ConstructorArguments[0].Value!).Select(v => v.Value)))
                .OrderBy(s => s, StringComparer.Ordinal));
        using var sha = SHA256.Create();
        string actual = Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(string.Join("\n", pins))));
        Assert.True(goldenOfVersion.TryGetValue(WorldBuilder.GeneratorVersion, out var expected) && expected == actual,
            $"The golden worlds changed: raise WorldBuilder.GeneratorVersion and record {actual} for it.");
    }
}
