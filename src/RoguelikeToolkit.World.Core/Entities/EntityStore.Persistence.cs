using System.Runtime.InteropServices;

namespace RoguelikeToolkit.World.Core.Entities;

public sealed partial class EntityStore
{
    private const uint SnapshotMagic = 0x32544E45u; // "ENT2"
    private const int SnapshotVersion = 4;
    private const uint DeltaMagic = 0x44544E45u; // "ENTD"
    private const int DeltaVersion = 2;

    // Change-tracking checkpoint: per-chunk hashes as of the last Save/Load/SaveDelta/LoadDelta.
    private bool _hasCheckpoint;
    private ulong _chainId;
    private ulong _sequence;
    private ulong[] _genBaseline = Array.Empty<ulong>();
    // Set while the store's chain on disk still has older columns than the store; null otherwise.
    private ColumnUpgrades? _chainUpgrades;

    private int UsedChunks => (_highWater + ChunkSize - 1) >> ChunkShift;

    private static int UsedInChunk(int chunk, int highWater) => Math.Min(ChunkSize, highWater - (chunk << ChunkShift));

    /// <summary>
    /// Writes a snapshot: header, generations, free list, then each column's raw bytes
    /// (type hash and stride are recorded so a mismatched column set fails loudly on load).
    /// Little-endian only.
    /// </summary>
    public void Save(Stream stream)
    {
        // A full save starts a fresh delta chain; deltas written later apply only to this snapshot.
#if NET6_0_OR_GREATER
        _chainId = (ulong)Random.Shared.NextInt64() | 1ul;
#else
        _chainId = (ulong)RandomCompat.NextInt64() | 1ul;
#endif
        _sequence = 0;
        Span<byte> head = stackalloc byte[40];
        BitConverter.TryWriteBytes(head.Slice(0, 4), SnapshotMagic);
        BitConverter.TryWriteBytes(head.Slice(4, 4), SnapshotVersion);
        BitConverter.TryWriteBytes(head.Slice(8, 4), _highWater);
        BitConverter.TryWriteBytes(head.Slice(12, 4), _freeCount);
        BitConverter.TryWriteBytes(head.Slice(16, 4), _alive);
        BitConverter.TryWriteBytes(head.Slice(20, 4), _columns.Count);
        BitConverter.TryWriteBytes(head.Slice(24, 8), _chainId);
        BitConverter.TryWriteBytes(head.Slice(32, 8), _sequence);
        stream.Write(head);
        for (int k = 0; k < UsedChunks; k++)
            stream.Write(MemoryMarshal.AsBytes(_generations[k].AsSpan(0, UsedInChunk(k, _highWater))));
        stream.Write(MemoryMarshal.AsBytes(_free.AsSpan(0, _freeCount)));
        Span<byte> ch = stackalloc byte[12];
        foreach (var c in _columns)
        {
            BitConverter.TryWriteBytes(ch.Slice(0, 8), c.TypeHash);
            BitConverter.TryWriteBytes(ch.Slice(8, 4), c.Stride);
            stream.Write(ch);
            for (int k = 0; k < UsedChunks; k++) c.WriteChunk(stream, k, UsedInChunk(k, _highWater));
        }
        Checkpoint();
        _chainUpgrades = null;
    }

    /// <summary>
    /// Replaces the contents with a snapshot. The same columns must already be registered
    /// (in the same order); a mismatch throws <see cref="InvalidDataException"/> and leaves the store unchanged.
    /// </summary>
    public void Load(Stream stream) => LoadSnapshot(stream, null);

    /// <summary>
    /// Replaces the contents with a snapshot whose columns differ from the registered ones, as <paramref name="upgrades"/>
    /// describes; columns without a rule must match a registered column by type name and size, in any order. Every saved
    /// column must end up somewhere and every registered column must come from somewhere, otherwise this throws
    /// <see cref="InvalidDataException"/> and leaves the store unchanged. Deltas of the same chain can still be applied with
    /// <see cref="LoadDelta"/>, but writing a new one needs a <see cref="Save"/> first.
    /// </summary>
    public void Load(Stream stream, ColumnUpgrades upgrades)
    {
        ArgumentNullException.ThrowIfNull(upgrades);
        LoadSnapshot(stream, upgrades);
    }

    private void LoadSnapshot(Stream stream, ColumnUpgrades? upgrades)
    {
        Span<byte> head = stackalloc byte[40];
        stream.ReadExactly(head);
        CheckVersion(head, SnapshotMagic, SnapshotVersion, "snapshot");
        int highWater = BitConverter.ToInt32(head.Slice(8, 4));
        int freeCount = BitConverter.ToInt32(head.Slice(12, 4));
        int alive = BitConverter.ToInt32(head.Slice(16, 4));
        int columnCount = BitConverter.ToInt32(head.Slice(20, 4));
        ulong chainId = BitConverter.ToUInt64(head.Slice(24, 8));
        ulong sequence = BitConverter.ToUInt64(head.Slice(32, 8));
        if (highWater < 0 || freeCount < 0 || freeCount > highWater || alive < 0 || alive > highWater
            || (long)alive + freeCount != highWater)
            throw new InvalidDataException("Corrupt entity snapshot header.");
        CheckColumnCount(columnCount, upgrades, "Snapshot");

        // Read into temporaries first so a bad snapshot cannot half-overwrite the store.
        // Nothing is sized from the header alone: every allocation below is followed by a read that
        // fails on a short stream, so a forged header cannot cost more than the bytes actually supplied.
        int chunks = (highWater + ChunkSize - 1) >> ChunkShift;
        var gens = new List<uint[]>();
        for (int k = 0; k < chunks; k++)
        {
            var g = new uint[ChunkSize];
            stream.ReadExactly(MemoryMarshal.AsBytes(g.AsSpan(0, UsedInChunk(k, highWater))));
            gens.Add(g);
        }
        var free = ReadFreeList(stream, freeCount);
        ValidateSlots(free, freeCount, highWater, alive, gens.ToArray(), "snapshot");
        var staged = new Array?[_columns.Count];
        for (int i = 0; i < columnCount; i++)
        {
            var (target, read, stride) = ReadColumnHeader(stream, i, upgrades, "Snapshot");
            if (target < 0)
            {
                for (int k = 0; k < chunks; k++) Skip(stream, (long)stride * UsedInChunk(k, highWater));
                continue;
            }
            if (staged[target] != null) throw new InvalidDataException($"Two snapshot columns feed column {_columns[target].Name}.");
            staged[target] = _columns[target].ReadChunks(stream, chunks, highWater, read);
        }
        for (int i = 0; i < staged.Length; i++)
        {
            if (staged[i] != null) continue;
            RequireAdded(_columns[i], upgrades, "Snapshot");
            staged[i] = _columns[i].ZeroChunks(chunks);
        }

        _generations.Clear();
        _generations.AddRange(gens);
        _free = free;
        _freeCount = freeCount;
        _highWater = highWater;
        _alive = alive;
        for (int i = 0; i < _columns.Count; i++) _columns[i].Adopt(staged[i]!);
        _chainId = chainId;
        _sequence = sequence;
        _chainUpgrades = upgrades;
        Checkpoint();
    }

    private static void CheckVersion(ReadOnlySpan<byte> head, uint magic, int supported, string what)
    {
        if (BitConverter.ToUInt32(head) != magic) throw new InvalidDataException($"Not an entity {what}.");
        int version = BitConverter.ToInt32(head.Slice(4));
        if (version > supported)
            throw new InvalidDataException($"The entity {what} has version {version}; this library reads version {supported}. It was written by a newer release.");
        if (version != supported)
            throw new InvalidDataException($"Unsupported entity {what} version {version}; this library reads version {supported}.");
    }

    private const int MaxSavedColumns = 4096;

    private void CheckColumnCount(int saved, ColumnUpgrades? upgrades, string what)
    {
        if (upgrades == null ? saved != _columns.Count : (uint)saved > MaxSavedColumns)
            throw new InvalidDataException($"{what} has {saved} columns but {_columns.Count} are registered.");
    }

    /// <summary>Reads the header of saved column <paramref name="i"/> and decides which registered column it feeds (-1 = none, skip it).</summary>
    private (int Target, ColumnUpgrades.ChunkReader? Read, int Stride) ReadColumnHeader(Stream stream, int i, ColumnUpgrades? upgrades, string what)
    {
        Span<byte> ch = stackalloc byte[12];
        stream.ReadExactly(ch);
        ulong hash = BitConverter.ToUInt64(ch);
        int stride = BitConverter.ToInt32(ch.Slice(8));
        if (upgrades == null)
        {
            var c = _columns[i];
            if (hash != c.TypeHash || stride != c.Stride)
                throw new InvalidDataException($"{what} column {i} does not match registered column {c.Name}.");
            return (i, null, stride);
        }

        if (stride <= 0) throw new InvalidDataException($"{what} column {i} has an invalid size.");
        // A rule wins over a matching name: the struct may have kept its name and size and still mean something else.
        if (upgrades.Find(hash) is { } rule)
        {
            if (rule.Target == null) return (-1, null, stride);
            if (stride != rule.Stride)
                throw new InvalidDataException($"{what} column {rule.SavedName} has {stride} bytes per entity but its upgrade reads {rule.Stride}.");
            int target = _columns.FindIndex(c => c.ElementType == rule.Target);
            if (target < 0) throw new InvalidDataException($"{what} column {rule.SavedName} upgrades to {rule.Target.Name}, which is not registered.");
            return (target, rule.Read, stride);
        }
        int same = _columns.FindIndex(c => c.TypeHash == hash);
        if (same < 0) throw new InvalidDataException($"{what} column {i} matches no registered column and no upgrade names it.");
        if (stride != _columns[same].Stride)
            throw new InvalidDataException($"{what} column {_columns[same].Name} has {stride} bytes per entity but the registered one has {_columns[same].Stride}, and no upgrade converts it.");
        return (same, null, stride);
    }

    private static void RequireAdded(ColumnBase column, ColumnUpgrades? upgrades, string what)
    {
        if (upgrades == null || !upgrades.IsAdded(column.ElementType))
            throw new InvalidDataException($"{what} has no column for {column.Name}, and no upgrade says it was added.");
    }

    private static void Skip(Stream stream, long bytes)
    {
        Span<byte> block = stackalloc byte[1024];
        while (bytes > 0)
        {
            int n = (int)Math.Min(bytes, block.Length);
            stream.ReadExactly(block.Slice(0, n));
            bytes -= n;
        }
    }

    /// <summary>
    /// True once a <see cref="Save"/> or <see cref="Load(Stream)"/> has established a baseline, which
    /// <see cref="SaveDelta"/> needs. False after <see cref="Load(Stream, ColumnUpgrades)"/> until the next
    /// <see cref="Save"/>: a delta in today's columns cannot follow a snapshot in yesterday's.
    /// </summary>
    public bool CanSaveDelta => _hasCheckpoint && _chainUpgrades == null;

    /// <summary>
    /// Writes only what changed since the last <see cref="Save"/>, <see cref="Load"/>, <see cref="SaveDelta"/>
    /// or <see cref="LoadDelta"/>: the free list plus every generation and column chunk whose bytes differ
    /// (a new chunk always counts). Writes go through spans and refs, so changes are found by hashing each
    /// chunk, not by hooks; you never mark anything dirty. Cost is one pass over memory (about a millisecond
    /// for 300k entities) and output proportional to the chunks touched. A delta applies only to the
    /// chain it was written from: restore with <see cref="Load"/> on the full snapshot, then
    /// <see cref="LoadDelta"/> each delta in order.
    /// </summary>
    public void SaveDelta(Stream stream)
    {
        if (!_hasCheckpoint) throw new InvalidOperationException("Call Save or Load first: a delta needs a baseline.");
        if (_chainUpgrades != null) throw new InvalidOperationException("The snapshot was loaded through column upgrades: call Save to start a chain in the current layout.");
        int chunks = UsedChunks;
        var genHash = HashGenerations(chunks);
        var genDirty = DirtyChunks(_genBaseline, genHash);
        var colHash = new ulong[_columns.Count][];
        var colDirty = new int[_columns.Count][];
        for (int i = 0; i < _columns.Count; i++)
        {
            colHash[i] = _columns[i].HashChunks(chunks, _highWater);
            colDirty[i] = DirtyChunks(_columns[i].Baseline, colHash[i]);
        }

        ulong next = _sequence + 1;
        Span<byte> head = stackalloc byte[48];
        BitConverter.TryWriteBytes(head.Slice(0, 4), DeltaMagic);
        BitConverter.TryWriteBytes(head.Slice(4, 4), DeltaVersion);
        BitConverter.TryWriteBytes(head.Slice(8, 8), _chainId);
        BitConverter.TryWriteBytes(head.Slice(16, 8), _sequence);
        BitConverter.TryWriteBytes(head.Slice(24, 8), next);
        BitConverter.TryWriteBytes(head.Slice(32, 4), _highWater);
        BitConverter.TryWriteBytes(head.Slice(36, 4), _freeCount);
        BitConverter.TryWriteBytes(head.Slice(40, 4), _alive);
        BitConverter.TryWriteBytes(head.Slice(44, 4), _columns.Count);
        stream.Write(head);
        stream.Write(MemoryMarshal.AsBytes(_free.AsSpan(0, _freeCount)));

        WriteInt(stream, genDirty.Length);
        foreach (int k in genDirty)
        {
            WriteInt(stream, k);
            stream.Write(MemoryMarshal.AsBytes(_generations[k].AsSpan(0, UsedInChunk(k, _highWater))));
        }
        Span<byte> ch = stackalloc byte[12];
        for (int i = 0; i < _columns.Count; i++)
        {
            var c = _columns[i];
            BitConverter.TryWriteBytes(ch.Slice(0, 8), c.TypeHash);
            BitConverter.TryWriteBytes(ch.Slice(8, 4), c.Stride);
            stream.Write(ch);
            WriteInt(stream, colDirty[i].Length);
            foreach (int k in colDirty[i])
            {
                WriteInt(stream, k);
                c.WriteChunk(stream, k, UsedInChunk(k, _highWater));
            }
        }

        _genBaseline = genHash;
        for (int i = 0; i < _columns.Count; i++) _columns[i].Baseline = colHash[i];
        _sequence = next;
    }

    /// <summary>
    /// Applies the next delta in the chain (see <see cref="SaveDelta"/>). Throws <see cref="InvalidDataException"/>,
    /// leaving the store unchanged, when the delta belongs to another chain, is out of order or does not match the
    /// registered columns.
    /// </summary>
    public void LoadDelta(Stream stream)
    {
        if (!_hasCheckpoint) throw new InvalidOperationException("Load the full snapshot first.");
        Span<byte> head = stackalloc byte[48];
        stream.ReadExactly(head);
        CheckVersion(head, DeltaMagic, DeltaVersion, "delta");
        ulong chainId = BitConverter.ToUInt64(head.Slice(8, 8));
        ulong baseSeq = BitConverter.ToUInt64(head.Slice(16, 8));
        ulong newSeq = BitConverter.ToUInt64(head.Slice(24, 8));
        int highWater = BitConverter.ToInt32(head.Slice(32, 4));
        int freeCount = BitConverter.ToInt32(head.Slice(36, 4));
        int alive = BitConverter.ToInt32(head.Slice(40, 4));
        int columnCount = BitConverter.ToInt32(head.Slice(44, 4));
        if (chainId != _chainId)
            throw new InvalidDataException("Delta belongs to a different snapshot chain.");
        if (baseSeq != _sequence)
            throw new InvalidDataException($"Delta applies after step {baseSeq} but the store is at step {_sequence}.");
        if (newSeq != unchecked(baseSeq + 1))
            throw new InvalidDataException($"Delta step {newSeq} does not follow step {baseSeq}.");
        if (highWater < _highWater || freeCount < 0 || freeCount > highWater || alive < 0 || alive > highWater
            || (long)alive + freeCount != highWater)
            throw new InvalidDataException("Corrupt entity delta header.");
        CheckColumnCount(columnCount, _chainUpgrades, "Delta");

        int chunks = (highWater + ChunkSize - 1) >> ChunkShift;
        int firstNewChunk = UsedChunks;
        var free = ReadFreeList(stream, freeCount);

        int genCount = ReadCount(stream, chunks);
        var genIdx = new int[genCount];
        var genData = new uint[genCount][];
        for (int j = 0; j < genCount; j++)
        {
            genIdx[j] = ReadChunkIndex(stream, chunks, j == 0 ? -1 : genIdx[j - 1]);
            genData[j] = new uint[ChunkSize];
            stream.ReadExactly(MemoryMarshal.AsBytes(genData[j].AsSpan(0, UsedInChunk(genIdx[j], highWater))));
        }
        var colIdx = new int[_columns.Count][];
        var colData = new Array?[_columns.Count];
        for (int i = 0; i < columnCount; i++)
        {
            var (target, read, stride) = ReadColumnHeader(stream, i, _chainUpgrades, "Delta");
            int n = ReadCount(stream, chunks);
            if (target < 0)
            {
                for (int j = 0, previous = -1; j < n; j++)
                {
                    previous = ReadChunkIndex(stream, chunks, previous);
                    Skip(stream, (long)stride * UsedInChunk(previous, highWater));
                }
                continue;
            }
            if (colData[target] != null) throw new InvalidDataException($"Two delta columns feed column {_columns[target].Name}.");
            var indices = new int[n];
            for (int j = 0; j < n; j++) indices[j] = -1;
            colData[target] = _columns[target].ReadDirty(stream, indices, chunks, highWater, read);
            colIdx[target] = indices;
            RequireNewChunks(indices, firstNewChunk, chunks);
        }
        for (int i = 0; i < colData.Length; i++)
            if (colData[i] == null) RequireAdded(_columns[i], _chainUpgrades, "Delta");
        RequireNewChunks(genIdx, firstNewChunk, chunks);

        // The free list must describe the generations as they will be after this delta applies.
        var view = new uint[chunks][];
        for (int k = 0; k < chunks; k++) view[k] = k < _generations.Count ? _generations[k] : ZeroChunk;
        for (int j = 0; j < genCount; j++) view[genIdx[j]] = genData[j];
        ValidateSlots(free, freeCount, highWater, alive, view, "delta");

        // Every new chunk is present in the payload (RequireNewChunks), so this allocates no more than the delta carried.
        while (_generations.Count < chunks) AddChunk();
        for (int j = 0; j < genCount; j++) _generations[genIdx[j]] = genData[j];
        for (int i = 0; i < _columns.Count; i++)
            if (colData[i] is { } data) _columns[i].ApplyDirty(colIdx[i], data);
        _free = free;
        _freeCount = freeCount;
        _highWater = highWater;
        _alive = alive;
        Checkpoint();
        _sequence = newSeq;
    }

    private void Checkpoint()
    {
        int chunks = UsedChunks;
        _genBaseline = HashGenerations(chunks);
        foreach (var c in _columns) c.Baseline = c.HashChunks(chunks, _highWater);
        _hasCheckpoint = true;
    }

    private ulong[] HashGenerations(int chunks)
    {
        var h = new ulong[chunks];
        for (int k = 0; k < chunks; k++)
            h[k] = Hash(MemoryMarshal.AsBytes(_generations[k].AsSpan(0, UsedInChunk(k, _highWater))));
        return h;
    }

    private static readonly uint[] ZeroChunk = new uint[ChunkSize];
    private const int FreeReadBlock = 1 << 14;

    /// <summary>
    /// Reads <paramref name="count"/> free-list entries, growing the array as bytes arrive instead of sizing it
    /// from the (untrusted) header. The result always has room for at least 256 entries so <see cref="Destroy"/> can double it.
    /// </summary>
    private static int[] ReadFreeList(Stream stream, int count)
    {
        int cap = Math.Max(count, 256);
        var free = new int[Math.Max(Math.Min(count, FreeReadBlock), 256)];
        int read = 0;
        while (read < count)
        {
            int n = Math.Min(count - read, FreeReadBlock);
            if (read + n > free.Length)
                Array.Resize(ref free, (int)Math.Min(Math.Max(free.Length * 2L, read + n), cap));
            stream.ReadExactly(MemoryMarshal.AsBytes(free.AsSpan(read, n)));
            read += n;
        }
        return free;
    }

    /// <summary>
    /// Proves the free list and generations describe one consistent store: every slot below
    /// <paramref name="highWater"/> is either alive (odd generation) or on the free list exactly once (even generation),
    /// and the odd count equals <paramref name="alive"/>. Without this a forged list lets <see cref="Create"/> hand the
    /// same slot to two live entities, or index outside the generation table.
    /// </summary>
    private static void ValidateSlots(int[] free, int freeCount, int highWater, int alive, uint[][] view, string what)
    {
        var seen = new ulong[(highWater + 63) >> 6];
        for (int i = 0; i < freeCount; i++)
        {
            int slot = free[i];
            if ((uint)slot >= (uint)highWater)
                throw new InvalidDataException($"Corrupt entity {what}: free slot {slot} is outside 0..{highWater}.");
            if ((view[slot >> ChunkShift][slot & ChunkMask] & 1) != 0)
                throw new InvalidDataException($"Corrupt entity {what}: free slot {slot} is marked alive.");
            ref ulong word = ref seen[slot >> 6];
            ulong bit = 1ul << (slot & 63);
            if ((word & bit) != 0)
                throw new InvalidDataException($"Corrupt entity {what}: free slot {slot} is listed twice.");
            word |= bit;
        }
        long odd = 0;
        for (int k = 0; k < view.Length; k++)
        {
            var g = view[k];
            for (int i = 0, n = UsedInChunk(k, highWater); i < n; i++) odd += g[i] & 1;
        }
        if (odd != alive)
            throw new InvalidDataException($"Corrupt entity {what}: {odd} live generations but the header says {alive}.");
    }

    /// <summary>A valid delta carries every chunk past the store's current end (a grown chunk always hashes differently).</summary>
    private static void RequireNewChunks(int[] indices, int firstNew, int chunks)
    {
        int present = 0;
        foreach (int k in indices) if (k >= firstNew) present++;
        if (present != chunks - firstNew)
            throw new InvalidDataException("Corrupt entity delta: chunks beyond the current high water are missing.");
    }

    private static int[] DirtyChunks(ulong[] baseline, ulong[] current)
    {
        var list = new List<int>();
        for (int k = 0; k < current.Length; k++)
            if (k >= baseline.Length || baseline[k] != current[k]) list.Add(k);
        return list.ToArray();
    }

    /// <summary>64-bit multiply/xor-shift hash over the bytes; the length is mixed in so a grown chunk always differs.</summary>
    internal static ulong Hash(ReadOnlySpan<byte> data)
    {
        ulong h = 0x9E3779B97F4A7C15ul ^ (ulong)data.Length;
        var words = MemoryMarshal.Cast<byte, ulong>(data);
        foreach (ulong w in words)
        {
            h = (h ^ w) * 0xFF51AFD7ED558CCDul;
            h ^= h >> 32;
        }
        for (int i = words.Length * 8; i < data.Length; i++)
            h = (h ^ data[i]) * 0x100000001B3ul;
        h ^= h >> 29;
        return h;
    }

    private static void WriteInt(Stream stream, int value)
    {
        Span<byte> b = stackalloc byte[4];
        BitConverter.TryWriteBytes(b, value);
        stream.Write(b);
    }

    private static int ReadInt(Stream stream)
    {
        Span<byte> b = stackalloc byte[4];
        stream.ReadExactly(b);
        return BitConverter.ToInt32(b);
    }

    private static int ReadCount(Stream stream, int chunks)
    {
        int n = ReadInt(stream);
        if ((uint)n > (uint)chunks) throw new InvalidDataException("Corrupt entity delta chunk list.");
        return n;
    }

    internal static int ReadChunkIndex(Stream stream, int chunks, int previous)
    {
        int k = ReadInt(stream);
        if (k <= previous || k >= chunks) throw new InvalidDataException("Corrupt entity delta chunk index.");
        return k;
    }
}
