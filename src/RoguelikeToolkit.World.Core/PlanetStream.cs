using RoguelikeToolkit.World.Core.Entities;
using RoguelikeToolkit.World.Core.Features;
using RoguelikeToolkit.World.Core.Lithosphere;
using RoguelikeToolkit.World.Core.Primitives;
using RoguelikeToolkit.World.Core.Storage;
using RoguelikeToolkit.World.Core.Tectonics;

namespace RoguelikeToolkit.World.Core;

/// <summary>
/// The saved form of a generated planet: a header (format version, generator version, seed, size, planet parameters), every
/// layer and table of the store as raw little-endian bytes, then the feature catalogs. The catalogs could be derived from
/// the layers, but the code that derives them changes between releases just as the generator does, and games keep river and
/// deposit ids. Every section carries a hash, so damaged bytes are refused instead of becoming terrain.
/// </summary>
internal static class PlanetStream
{
    private const uint Magic = 0x314E4C50u; // "PLN1" little-endian

    /// <summary>
    /// Version of this layout and of the layer structs in it. Raise it when either changes, and keep reading the older
    /// ones: a layer's bytes are only meaningful together with the struct that wrote them.
    /// </summary>
    internal const int FormatVersion = 1;

    private const int MaxLayers = 64;
    private const int MaxCatalogBytes = 1 << 28;

    internal readonly struct LayerEntry
    {
        public LayerEntry(ulong typeHash, int stride, int tableRows, ulong contentHash)
        {
            TypeHash = typeHash;
            Stride = stride;
            TableRows = tableRows;
            ContentHash = contentHash;
        }

        public ulong TypeHash { get; }
        public int Stride { get; }
        public int TableRows { get; }
        public ulong ContentHash { get; }
    }

    internal sealed class Header
    {
        public int GeneratorVersion;
        public int Seed;
        public int Size;
        public int PlateCount;
        public PlanetParameters Planet = new();
        public bool CustomInsolation;
        public LayerEntry[] Layers = Array.Empty<LayerEntry>();

        public bool Has<T>() where T : unmanaged
        {
            ulong hash = StableTypeId.Hash(typeof(T));
            return Array.Exists(Layers, l => l.TypeHash == hash);
        }
    }

    public static void Write(World world, Stream stream)
    {
        var store = world.Map.DataStore;
        var layers = store.Layers();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Magic);
            writer.Write(FormatVersion);
            writer.Write(world.GeneratorVersion);
            writer.Write(world.Seed);
            writer.Write(world.Size);
            writer.Write(world.PlateCount);
            writer.Write(world.Planet.ObliquityDegrees);
            writer.Write(world.Planet.StellarFlux);
            writer.Write(world.Planet.RotationRate);
            writer.Write(world.Planet.Insolation != null);
            writer.Write(layers.Count);
            foreach (var layer in layers)
            {
                writer.Write(layer.TypeHash);
                writer.Write(layer.Stride);
                writer.Write(layer.TableRows);
                writer.Write(EntityStore.Hash(store.LayerBytes(layer.Type)));
            }
        }

        foreach (var layer in layers) stream.Write(store.LayerBytes(layer.Type));

        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, System.Text.Encoding.UTF8, leaveOpen: true)) WriteCatalogs(world, writer);
        var catalogs = buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length));
        Span<byte> prefix = stackalloc byte[12];
        BitConverter.TryWriteBytes(prefix, catalogs.Length);
        BitConverter.TryWriteBytes(prefix.Slice(4), EntityStore.Hash(catalogs));
        stream.Write(prefix);
        stream.Write(catalogs);
    }

    public static Header ReadHeader(Stream stream)
    {
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        if (reader.ReadUInt32() != Magic) throw new InvalidDataException("Not a saved planet.");
        int version = reader.ReadInt32();
        if (version > FormatVersion)
            throw new InvalidDataException($"The planet was saved in format {version}; this library reads up to {FormatVersion}.");
        if (version < 1) throw new InvalidDataException($"Unsupported planet format {version}.");

        var header = new Header
        {
            GeneratorVersion = reader.ReadInt32(),
            Seed = reader.ReadInt32(),
            Size = reader.ReadInt32(),
            PlateCount = reader.ReadInt32(),
        };
        if (header.Size < 0 || header.Size > WorldBuilder.MaxSupportedSize)
            throw new InvalidDataException($"Corrupt planet header (size {header.Size}).");
        if ((uint)header.PlateCount > TectonicPlate.MaxPlates)
            throw new InvalidDataException($"Corrupt planet header (plate count {header.PlateCount}).");
        try
        {
            header.Planet = new PlanetParameters
            {
                ObliquityDegrees = reader.ReadDouble(),
                StellarFlux = reader.ReadDouble(),
                RotationRate = reader.ReadDouble(),
            };
        }
        catch (ArgumentOutOfRangeException e)
        {
            throw new InvalidDataException("Corrupt planet header (planet parameters).", e);
        }
        header.CustomInsolation = reader.ReadBoolean();
        int count = reader.ReadInt32();
        if ((uint)count > MaxLayers) throw new InvalidDataException($"Corrupt planet header ({count} layers).");
        header.Layers = new LayerEntry[count];
        for (int i = 0; i < count; i++)
            header.Layers[i] = new LayerEntry(reader.ReadUInt64(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadUInt64());
        return header;
    }

    /// <summary>Fills the allocated store. A registered layer the save does not hold is left zeroed when <paramref name="mayBeMissing"/> allows it.</summary>
    public static void ReadLayers(Header header, WorldDataStore store, Stream stream, Predicate<Type> mayBeMissing)
    {
        var pending = store.Layers();
        foreach (var saved in header.Layers)
        {
            int at = pending.FindIndex(l => l.TypeHash == saved.TypeHash);
            if (at < 0) throw new InvalidDataException($"The saved planet holds a layer this library does not know ({saved.TypeHash:x16}).");
            var layer = pending[at];
            if (layer.Stride != saved.Stride || layer.TableRows != saved.TableRows)
                throw new InvalidDataException($"Saved layer {layer.Type.Name} has a different shape.");
            pending.RemoveAt(at);
            var bytes = store.LayerBytes(layer.Type);
            stream.ReadExactly(bytes);
            if (EntityStore.Hash(bytes) != saved.ContentHash) throw new InvalidDataException($"Saved layer {layer.Type.Name} is damaged.");
        }
        foreach (var layer in pending)
            if (!mayBeMissing(layer.Type)) throw new InvalidDataException($"The saved planet has no {layer.Type.Name} layer.");
    }

    public static void ReadCatalogs(World world, Stream stream)
    {
        Span<byte> prefix = stackalloc byte[12];
        stream.ReadExactly(prefix);
        int length = BitConverter.ToInt32(prefix);
        if ((uint)length > MaxCatalogBytes) throw new InvalidDataException("Corrupt planet catalogs.");

        // Copied in blocks, so a forged length costs no more memory than the bytes actually supplied.
        using var buffer = new MemoryStream();
        var block = new byte[Math.Min(length, 1 << 16)];
        for (int left = length; left > 0;)
        {
            int n = Math.Min(left, block.Length);
            stream.ReadExactly(block, 0, n);
            buffer.Write(block, 0, n);
            left -= n;
        }
        if (EntityStore.Hash(buffer.GetBuffer().AsSpan(0, length)) != BitConverter.ToUInt64(prefix.Slice(4)))
            throw new InvalidDataException("The saved planet's feature catalogs are damaged.");
        buffer.Position = 0;
        using var reader = new BinaryReader(buffer);
        ReadCatalogs(world, reader);
    }

    private static void WriteCatalogs(World world, BinaryWriter writer)
    {
        writer.Write(world.Rivers.Rivers.Count);
        foreach (var river in world.Rivers.Rivers)
        {
            writer.Write(river.Id);
            writer.Write((byte)river.Terminal);
            writer.Write(river.TerminalBody);
            writer.Write(river.MouthFlow);
            WriteTiles(writer, river.Path);
        }
        writer.Write(world.WaterBodies.Bodies.Count);
        foreach (var body in world.WaterBodies.Bodies)
        {
            writer.Write(body.Id);
            writer.Write((byte)body.Kind);
            WriteTiles(writer, body.Tiles);
            WriteTiles(writer, body.Boundary);
        }
        writer.Write(world.Ranges.Features.Count);
        foreach (var range in world.Ranges.Features)
        {
            writer.Write(range.Id);
            writer.Write((byte)range.Kind);
            WriteTiles(writer, range.Tiles);
        }
        writer.Write(world.Deposits.Deposits.Count);
        foreach (var deposit in world.Deposits.Deposits)
        {
            writer.Write(deposit.Id);
            writer.Write((byte)deposit.Type);
            writer.Write(deposit.TileIndex);
            writer.Write(deposit.Richness);
        }
    }

    private static void ReadCatalogs(World world, BinaryReader reader)
    {
        int tileCount = world.TileCount;
        for (int i = ReadCount(reader); i > 0; i--)
        {
            var river = new River(reader.ReadInt32())
            {
                Terminal = (RiverTerminal)reader.ReadByte(),
                TerminalBody = reader.ReadInt32(),
                MouthFlow = reader.ReadSingle(),
            };
            ReadTiles(reader, river.Path, tileCount);
            world.Rivers.Rivers.Add(river);
        }
        for (int i = ReadCount(reader); i > 0; i--)
        {
            var body = new WaterBody(reader.ReadInt32(), (WaterBodyKind)reader.ReadByte());
            ReadTiles(reader, body.Tiles, tileCount);
            ReadTiles(reader, body.Boundary, tileCount);
            world.WaterBodies.Bodies.Add(body);
        }
        for (int i = ReadCount(reader); i > 0; i--)
        {
            var range = new RangeFeature(reader.ReadInt32(), (RangeKind)reader.ReadByte());
            ReadTiles(reader, range.Tiles, tileCount);
            world.Ranges.Features.Add(range);
        }
        for (int i = ReadCount(reader); i > 0; i--)
            world.Deposits.Deposits.Add(new Deposit(reader.ReadInt32(), (DepositType)reader.ReadByte(), ReadTile(reader, tileCount), reader.ReadSingle()));
    }

    private static void WriteTiles(BinaryWriter writer, List<int> tiles)
    {
        writer.Write(tiles.Count);
        foreach (int tile in tiles) writer.Write(tile);
    }

    private static void ReadTiles(BinaryReader reader, List<int> tiles, int tileCount)
    {
        for (int i = ReadCount(reader); i > 0; i--) tiles.Add(ReadTile(reader, tileCount));
    }

    private static int ReadTile(BinaryReader reader, int tileCount)
    {
        int tile = reader.ReadInt32();
        if ((uint)tile >= (uint)tileCount) throw new InvalidDataException($"Corrupt planet catalogs (tile {tile}).");
        return tile;
    }

    private static int ReadCount(BinaryReader reader)
    {
        int count = reader.ReadInt32();
        if (count < 0) throw new InvalidDataException("Corrupt planet catalogs (negative count).");
        return count;
    }
}
