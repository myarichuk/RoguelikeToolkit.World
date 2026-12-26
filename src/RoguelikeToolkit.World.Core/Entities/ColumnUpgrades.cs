using System.Runtime.InteropServices;
using RoguelikeToolkit.World.Core.Primitives;

namespace RoguelikeToolkit.World.Core.Entities;

/// <summary>
/// How the columns of an older snapshot become the columns a store has today; pass it to
/// <see cref="EntityStore.Load(Stream, ColumnUpgrades)"/>. Entity ids are kept, so handles saved elsewhere stay valid.
/// </summary>
/// <remarks>
/// <para>A snapshot does not know which release wrote it, so register only the changes that apply to the save's version. A
/// column whose struct changed meaning but kept its name and size looks unchanged to the store: only the rule you add says otherwise.</para>
/// <para>A saved column is named by its struct's type name without the namespace, <c>Outer+Inner</c> for a nested one.</para>
/// </remarks>
public sealed class ColumnUpgrades
{
    internal delegate Array ChunkReader(Stream stream, int used);

    internal sealed class Rule
    {
        public Rule(string savedName, Type? target, int stride, ChunkReader? read)
        {
            SavedName = savedName;
            Target = target;
            Stride = stride;
            Read = read;
        }

        public string SavedName { get; }
        public Type? Target { get; }       // null = dropped
        public int Stride { get; }         // 0 = any (dropped columns)
        public ChunkReader? Read { get; }  // null = same layout as the target
    }

    private readonly Dictionary<ulong, Rule> _rules = new();
    private readonly HashSet<Type> _added = new();

    /// <summary>
    /// Turns the saved column <paramref name="savedName"/>, laid out as <typeparamref name="TOld"/>, into the column
    /// <typeparamref name="T"/>. <typeparamref name="TOld"/> is a frozen copy of the old struct and may have any name.
    /// <paramref name="convert"/> runs for every slot, destroyed entities included, so it must accept leftover values.
    /// </summary>
    public ColumnUpgrades Convert<TOld, T>(string savedName, Func<TOld, T> convert)
        where TOld : unmanaged
        where T : unmanaged
    {
        ArgumentNullException.ThrowIfNull(convert);
        int stride;
        unsafe { stride = sizeof(TOld); }
        return Add(new Rule(savedName, typeof(T), stride, (stream, used) =>
        {
            var old = new TOld[used];
            stream.ReadExactly(MemoryMarshal.AsBytes(old.AsSpan()));
            var chunk = new T[EntityStore.ChunkSize];
            for (int i = 0; i < used; i++) chunk[i] = convert(old[i]);
            return chunk;
        }));
    }

    /// <summary>Reads the saved column <paramref name="savedName"/> into <typeparamref name="T"/>, whose struct was renamed and is otherwise the same.</summary>
    public ColumnUpgrades Rename<T>(string savedName) where T : unmanaged
    {
        int stride;
        unsafe { stride = sizeof(T); }
        return Add(new Rule(savedName, typeof(T), stride, null));
    }

    /// <summary>Discards the saved column <paramref name="savedName"/>, which the game no longer has.</summary>
    public ColumnUpgrades Drop(string savedName) => Add(new Rule(savedName, null, 0, null));

    /// <summary>Accepts that the snapshot has no <typeparamref name="T"/> column: it starts zeroed for every entity.</summary>
    public ColumnUpgrades Added<T>() where T : unmanaged
    {
        _added.Add(typeof(T));
        return this;
    }

    internal Rule? Find(ulong savedHash) => _rules.TryGetValue(savedHash, out var rule) ? rule : null;

    internal bool IsAdded(Type type) => _added.Contains(type);

    private ColumnUpgrades Add(Rule rule)
    {
        if (string.IsNullOrEmpty(rule.SavedName)) throw new ArgumentException("A saved column needs a name.", "savedName");
        if (!_rules.TryAdd(StableTypeId.Hash(rule.SavedName), rule))
            throw new ArgumentException($"Saved column {rule.SavedName} already has a rule.", "savedName");
        return this;
    }
}
