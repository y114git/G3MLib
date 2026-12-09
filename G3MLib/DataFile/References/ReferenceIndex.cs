using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using G3MLib.Analyzer;
using G3MLib.DataFile.Models;
using G3MLib.Modding.Logging;

namespace G3MLib.DataFile.References;

/// <summary>
/// One place that uses a target.
/// </summary>
/// <param name="Target">The used object: a resource, string, variable, function or code entry.</param>
/// <param name="Owner">The top-level item that contains the use: a resource from one of the data file lists, or a data file section such as the general info.</param>
/// <param name="Holder">The object that holds the reference. For code this is the instruction.</param>
/// <param name="Member">Name of the property on <paramref name="Holder"/> that holds the reference. For code: <c>Variable</c>, <c>Function</c>, <c>String</c> or <c>AssetReference</c>.</param>
/// <param name="InstructionOffset">Byte offset of the instruction in the owner's code, or -1 when the use is not in code.</param>
public readonly record struct Reference(object Target, object Owner, object Holder, string Member, int InstructionOffset = -1)
{
    /// <summary>Name of the owner when it has one, otherwise the type name.</summary>
    public string OwnerName => ReferenceIndex.NameOf(Owner) ?? Owner.GetType().Name;

    public override string ToString()
    {
        var where = InstructionOffset >= 0 ? $"{Member} at {InstructionOffset}" : Member;
        return $"{Owner.GetType().Name} {OwnerName}: {where}";
    }
}

/// <summary>
/// Reverse reference index: for every resource, string, variable, function and code entry, where it is used.
/// </summary>
/// <remarks>
/// Uses are found by walking the data model, so every property that holds another resource counts, and new
/// model properties are covered without changes here. Code is scanned instruction by instruction for variables,
/// functions, string literals and typed asset references. References that exist only as numbers (an object index
/// in a constant, a name inside a string) are not found. The index reflects the model at the time of
/// <see cref="Build(GameMakerData, CancellationToken)"/> or the last <see cref="Update"/>.
/// </remarks>
public sealed class ReferenceIndex
{
    private static readonly IReadOnlyList<Reference> NoReferences = [];

    // Uses per target. The target is the key, so the stored edges leave it out; Reference values are made on read.
    private readonly Dictionary<object, EdgeList> _usages = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, object[]> _ownerTargets = new(ReferenceEqualityComparer.Instance);
    private HashSet<object> _registry = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<object> _pending = new(ReferenceEqualityComparer.Instance);

    // Per data file list: the list version and the owners seen at that version, so Update only looks at lists that changed.
    private readonly Dictionary<IList, (int Version, IReadOnlyList<object> Owners)> _lists = new(ReferenceEqualityComparer.Instance);

    // The properties of the data file that hold a list of model objects or a single section; found once per process.
    private static readonly Lazy<PropertyInfo[]> DataProperties = new(() => [.. typeof(GameMakerData).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0)]);

    /// <summary>Game file the index was built from.</summary>
    public GameMakerData Data { get; }

    /// <summary>Total number of recorded uses.</summary>
    public int ReferenceCount { get; private set; }

    private ReferenceIndex(GameMakerData data)
    {
        Data = data;
    }

    /// <summary>
    /// Builds the index for a data file.
    /// </summary>
    public static ReferenceIndex Build(GameMakerData data, CancellationToken cancellationToken = default) => Build(data, null, cancellationToken);

    /// <summary>
    /// Builds the index and reports how many owners were scanned.
    /// </summary>
    public static ReferenceIndex Build(GameMakerData data, IProgress<BatchProgress>? progress, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        ReferenceIndex index = new(data);
        var owners = index.CollectOwners();
        index.ScanAndCommit(owners, progress, cancellationToken);
        return index;
    }

    /// <summary>
    /// Rescans the given owners after edits. An owner is a resource from a data file list (or a section such as
    /// the general info). Owners added to or removed from a list since the last build or update are found here and need not be given:
    /// removed ones lose all their uses and added ones are scanned. Owners changed in place must be given.
    /// </summary>
    public void Update(IEnumerable<object> changedOwners, CancellationToken cancellationToken = default) => TryUpdate(changedOwners, cancellationToken);

    /// <summary>
    /// Same as <see cref="Update"/>, and false when one of <paramref name="changedOwners"/> is not an owner, before or after the edits
    /// (a nested object such as a room instance). Its changes are then not seen: build the index again.
    /// </summary>
    public bool TryUpdate(IEnumerable<object> changedOwners, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(changedOwners);
        var given = changedOwners.Distinct(ReferenceEqualityComparer.Instance).ToList();
        var unknownBefore = given.FindAll(owner => !_registry.Contains(owner));
        // Owners wait in _pending until their scan is committed, so a cancelled update leaves them for the next one
        _pending.UnionWith(given);
        SyncRegistry(_pending);
        List<object> toScan = [];
        foreach (var owner in _pending)
        {
            RemoveOwner(owner);
            if (_registry.Contains(owner))
            {
                toScan.Add(owner);
            }
        }
        ScanAndCommit(toScan, null, cancellationToken);
        _pending.Clear();
        return unknownBefore.TrueForAll(_registry.Contains);
    }

    /// <summary>
    /// Returns the places that use the target, only those whose owner is of <paramref name="ownerType"/> and, when given, that hold the reference in <paramref name="member"/>.
    /// Nothing is copied: the uses are produced one by one.
    /// </summary>
    public IEnumerable<Reference> FindUsages(object target, Type? ownerType, string? member = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        foreach (var use in EnumerateUsages(target))
        {
            if ((ownerType is null || ownerType.IsInstanceOfType(use.Owner)) && (member is null || use.Member == member))
            {
                yield return use;
            }
        }
    }

    /// <summary>
    /// Returns the places that use the target. A script also reports the calls of its function entry
    /// (named like the script or <c>gml_Script_name</c>) because code calls scripts through that entry; uses from the script's own code are left out.
    /// </summary>
    public IReadOnlyList<Reference> FindUsages(object target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target is not GameMakerScript)
        {
            return _usages.TryGetValue(target, out var direct) && direct.Count > 0 ? new UsageView(target, direct.Items, direct.Count) : NoReferences;
        }
        return [.. EnumerateUsages(target)];
    }

    /// <summary>
    /// Takes every use of the target that is not in code out of the data model: a property that points at it is set to none, and a list that holds it (a texture group, the room order) loses the entry.
    /// That makes the target safe to remove from its own list. Uses in code are left alone and returned in <see cref="ClearedReferences.Skipped"/>.
    /// If a use cannot be cleared, the ones already cleared are put back and <see cref="InvalidOperationException"/> is thrown. The index is updated for the changed owners.
    /// </summary>
    public ClearedReferences ClearUsages(object target)
    {
        ArgumentNullException.ThrowIfNull(target);
        using var gate = Data.Gate.BeginWrite();
        return ClearedReferences.Clear(this, target);
    }

    private IEnumerable<Reference> EnumerateUsages(object target)
    {
        if (_usages.TryGetValue(target, out var direct))
        {
            foreach (var edge in direct.Used)
            {
                yield return edge.ToReference(target);
            }
        }
        if (target is not GameMakerScript script || script.Name?.Content is not string name)
        {
            yield break;
        }

        var prefixedName = "gml_Script_" + name;
        HashSet<object> own = new(ReferenceEqualityComparer.Instance);
        if (script.Code is { } code)
        {
            own.Add(code);
            foreach (var child in code.ChildEntries)
            {
                own.Add(child);
            }
        }
        foreach (var function in Data.Functions ?? [])
        {
            if ((function?.Name?.Content == name || function?.Name?.Content == prefixedName) && _usages.TryGetValue(function, out var calls))
            {
                foreach (var call in calls.Used)
                {
                    if (!own.Contains(call.Owner))
                    {
                        yield return call.ToReference(function);
                    }
                }
            }
        }
    }

    /// <summary>Returns the uses of every variable entry with this name, whatever its instance type.</summary>
    public IReadOnlyList<Reference> FindVariableUsages(string name)
    {
        return [.. (Data.Variables ?? []).Where(v => v?.Name?.Content == name).SelectMany(FindUsages)];
    }

    /// <summary>Returns the uses of every function entry with this name.</summary>
    public IReadOnlyList<Reference> FindFunctionUsages(string name)
    {
        return [.. (Data.Functions ?? []).Where(f => f?.Name?.Content == name).SelectMany(FindUsages)];
    }

    private const uint TileIndexMask = 0x7FFFFu;

    /// <summary>
    /// Returns every tile-layer cell in <paramref name="data"/> that uses <paramref name="tileIndex"/> from <paramref name="tileSet"/>.
    /// </summary>
    public static IReadOnlyList<TileUse> FindTileUses(GameMakerData data, GameMakerBackground tileSet, int tileIndex)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(tileSet);
        if (tileIndex is < 0 or > (int)TileIndexMask)
        {
            return [];
        }

        var target = (uint)tileIndex;
        List<TileUse> uses = [];
        foreach (var room in data.Rooms ?? [])
        {
            if (room?.Layers is not { Count: > 0 })
            {
                continue;
            }
            foreach (var layer in room.Layers)
            {
                if (layer?.TilesData is not { } tiles || !ReferenceEquals(tiles.Background, tileSet) || tiles.TileData is not { } grid)
                {
                    continue;
                }
                for (var y = 0; y < grid.Length; y++)
                {
                    var row = grid[y];
                    if (row is null)
                    {
                        continue;
                    }
                    for (var x = 0; x < row.Length; x++)
                    {
                        if ((row[x] & TileIndexMask) == target)
                        {
                            uses.Add(new TileUse(room, layer, x, y));
                        }
                    }
                }
            }
        }
        return uses;
    }

    /// <summary>
    /// Returns assets that nothing uses. A use by the asset itself does not count. Without arguments it checks
    /// objects, sprites, sounds, rooms, backgrounds, paths, scripts, fonts, timelines, shaders, sequences,
    /// animation curves and particle systems. Assets used only by name at run time, or by a plain number, are
    /// reported as unreferenced.
    /// </summary>
    public IReadOnlyList<GameMakerNamedResource> FindUnreferenced(params Type[] assetTypes)
    {
        ArgumentNullException.ThrowIfNull(assetTypes);
        var candidates = AssetLists().SelectMany(l => l.OfType<GameMakerNamedResource>());
        if (assetTypes.Length > 0)
        {
            candidates = candidates.Where(c => assetTypes.Any(t => t.IsInstanceOfType(c)));
        }
        return [.. candidates.Where(c => !FindUsages(c).Any(r => !ReferenceEquals(r.Owner, c)))];
    }

    /// <summary>
    /// Returns the objects of the chosen kinds that nothing uses. A use by the object itself does not count.
    /// With <paramref name="transitive"/> an object that is used only by objects found unused is found too, and so on.
    /// </summary>
    /// <remarks>
    /// Texture pages count as empty when no texture page item sits on them (the texture group still lists them).
    /// Embedded audio is checked by its reference from a sound; audio addressed by group and id is checked by <see cref="AudioIndex"/>.
    /// Transitive search recounts the remaining uses of a target once per removed owner (quadratic for a target with very many uses).
    /// </remarks>
    public IReadOnlyList<object> FindUnreferenced(UnreferencedKind kinds, bool transitive = false)
    {
        List<object> candidates = [];
        if (kinds.HasFlag(UnreferencedKind.Assets))
        {
            candidates.AddRange(AssetLists().SelectMany(l => l.Cast<object>()).Where(c => c is not null));
        }
        AddIf(candidates, kinds, UnreferencedKind.Strings, Data.Strings);
        AddIf(candidates, kinds, UnreferencedKind.Variables, Data.Variables);
        AddIf(candidates, kinds, UnreferencedKind.Functions, Data.Functions);
        AddIf(candidates, kinds, UnreferencedKind.EmbeddedAudio, Data.EmbeddedAudio);
        AddIf(candidates, kinds, UnreferencedKind.TexturePageItems, Data.TexturePageItems);
        AddIf(candidates, kinds, UnreferencedKind.EmptyPages, Data.EmbeddedTextures);

        if (!transitive)
        {
            return [.. candidates.Where(c => !EnumerateLive(c, null).Any())];
        }

        HashSet<object> removed = new(ReferenceEqualityComparer.Instance);
        bool IsUnused(object candidate) => !EnumerateLive(candidate, removed).Any();
        List<object> result = [];
        Queue<object> work = new();
        foreach (var candidate in candidates)
        {
            if (IsUnused(candidate) && removed.Add(candidate))
            {
                result.Add(candidate);
                work.Enqueue(candidate);
            }
        }

        HashSet<object> candidateSet = new(candidates, ReferenceEqualityComparer.Instance);
        while (work.Count > 0)
        {
            var owner = work.Dequeue();
            if (!_ownerTargets.TryGetValue(owner, out var targets))
            {
                continue;
            }
            foreach (var target in targets)
            {
                if (candidateSet.Contains(target) && !removed.Contains(target) && IsUnused(target))
                {
                    removed.Add(target);
                    result.Add(target);
                    work.Enqueue(target);
                }
            }
        }
        return result;
    }

    private static void AddIf(List<object> candidates, UnreferencedKind kinds, UnreferencedKind kind, IEnumerable? list)
    {
        if (kinds.HasFlag(kind) && list is not null)
        {
            candidates.AddRange(list.Cast<object>().Where(c => c is not null));
        }
    }

    // Uses of the candidate that count: not by itself, not by removed owners, and for an empty page only from texture page items.
    private IEnumerable<Reference> EnumerateLive(object candidate, HashSet<object>? removed)
    {
        foreach (var use in EnumerateUsages(candidate))
        {
            if (ReferenceEquals(use.Owner, candidate) || removed is not null && removed.Contains(use.Owner))
            {
                continue;
            }
            if (candidate is GameMakerEmbeddedTexture && use.Owner is not GameMakerTexturePageItem)
            {
                continue;
            }
            yield return use;
        }
    }

    /// <summary>
    /// Classifies how <paramref name="s"/> is used in the indexed data file from its recorded reverse references.
    /// </summary>
    /// <remarks>
    /// Each kind is decided from <see cref="FindUsages(object)"/> for <paramref name="s"/> in the following priority order:
    /// <list type="bullet">
    /// <item><description><see cref="StringUse.Unused"/> when the index holds no references to <paramref name="s"/>.</description></item>
    /// <item><description><see cref="StringUse.ResourceName"/> when any reference is the <c>Name</c> property of a <see cref="GameMakerNamedResource"/> other than <see cref="GameMakerVariable"/> or <see cref="GameMakerFunction"/>.</description></item>
    /// <item><description><see cref="StringUse.CodeLiteral"/> when any reference is a string operand of a <see cref="GameMakerInstruction"/> (<see cref="Reference.Member"/> is <c>String</c>).</description></item>
    /// <item><description><see cref="StringUse.VariableName"/> when any reference is the <c>Name</c> property of a <see cref="GameMakerVariable"/> or <see cref="GameMakerCodeLocals.LocalVar"/>.</description></item>
    /// <item><description><see cref="StringUse.FunctionName"/> when any reference is the <c>Name</c> or <c>ExtName</c> property of a <see cref="GameMakerFunction"/> or <see cref="GameMakerExtensionFunction"/>.</description></item>
    /// <item><description><see cref="StringUse.Other"/> when <paramref name="s"/> has at least one reference that does not match the kinds above (such as room captions, general info strings, shader sources or option constants).</description></item>
    /// </list>
    /// </remarks>
    public StringUse ClassifyString(GameMakerString s)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (!_usages.TryGetValue(s, out var uses) || uses.Count == 0)
        {
            return StringUse.Unused;
        }

        var hasCodeLiteral = false;
        var hasVariableName = false;
        var hasFunctionName = false;
        foreach (var edge in uses.Used)
        {
            var use = edge.ToReference(s);
            if (use.Holder is GameMakerNamedResource and not (GameMakerVariable or GameMakerFunction) &&
                use.Member == nameof(GameMakerNamedResource.Name))
            {
                return StringUse.ResourceName;
            }
            if (use.Holder is GameMakerInstruction && use.Member == "String")
            {
                hasCodeLiteral = true;
            }
            else if (use.Holder is GameMakerVariable or GameMakerCodeLocals.LocalVar &&
                     use.Member == nameof(GameMakerVariable.Name))
            {
                hasVariableName = true;
            }
            else if ((use.Holder is GameMakerFunction && use.Member == nameof(GameMakerFunction.Name)) ||
                     (use.Holder is GameMakerExtensionFunction && use.Member is nameof(GameMakerExtensionFunction.Name) or nameof(GameMakerExtensionFunction.ExtName)))
            {
                hasFunctionName = true;
            }
        }

        if (hasCodeLiteral)
        {
            return StringUse.CodeLiteral;
        }
        if (hasVariableName)
        {
            return StringUse.VariableName;
        }
        if (hasFunctionName)
        {
            return StringUse.FunctionName;
        }
        return StringUse.Other;
    }

    /// <summary>Name of a named resource or string, otherwise <see langword="null"/>.</summary>
    public static string? NameOf(object item) => item switch
    {
        GameMakerString s => s.Content,
        GameMakerNamedResource n => n.Name?.Content,
        _ => null
    };

    private IEnumerable<IList> AssetLists()
    {
        yield return (IList?)Data.GameObjects ?? Array.Empty<object>();
        yield return (IList?)Data.Sprites ?? Array.Empty<object>();
        yield return (IList?)Data.Sounds ?? Array.Empty<object>();
        yield return (IList?)Data.Rooms ?? Array.Empty<object>();
        yield return (IList?)Data.Backgrounds ?? Array.Empty<object>();
        yield return (IList?)Data.Paths ?? Array.Empty<object>();
        yield return (IList?)Data.Scripts ?? Array.Empty<object>();
        yield return (IList?)Data.Fonts ?? Array.Empty<object>();
        yield return (IList?)Data.Timelines ?? Array.Empty<object>();
        yield return (IList?)Data.Shaders ?? Array.Empty<object>();
        yield return (IList?)Data.Sequences ?? Array.Empty<object>();
        yield return (IList?)Data.AnimationCurves ?? Array.Empty<object>();
        yield return (IList?)Data.ParticleSystems ?? Array.Empty<object>();
    }

    // Owners are all items of the data file lists plus the single sections of the file.
    private List<object> CollectOwners()
    {
        List<object> owners = [];
        HashSet<object> registry = new(ReferenceEqualityComparer.Instance);
        _lists.Clear();
        foreach (var property in DataProperties.Value)
        {
            var value = ReadProperty(property);
            if (value is IList list && IsModelList(property.PropertyType))
            {
                var start = owners.Count;
                foreach (var item in list)
                {
                    if (item is not null && registry.Add(item))
                    {
                        owners.Add(item);
                    }
                }
                _lists[list] = (list is IVersionedList versioned ? versioned.Version : -1, owners.GetRange(start, owners.Count - start));
            }
            else if (IsSection(property, value) && registry.Add(value))
            {
                owners.Add(value);
            }
        }
        _registry = registry;
        return owners;
    }

    private object? ReadProperty(PropertyInfo property) => ReadProperty(Data, property);

    private static object? ReadProperty(GameMakerData data, PropertyInfo property)
    {
        try
        {
            return property.GetValue(data);
        }
        catch (Exception e) when (!ModdingCancellation.IsCancellation(e))
        {
            return null;
        }
    }

    // Every item of the data file lists and every single section: the objects a copy of one resource must share, not duplicate.
    internal static HashSet<object> CollectRegistry(GameMakerData data)
    {
        HashSet<object> registry = new(ReferenceEqualityComparer.Instance);
        foreach (var property in DataProperties.Value)
        {
            var value = ReadProperty(data, property);
            if (value is IList list && IsModelList(property.PropertyType))
            {
                foreach (var item in list)
                {
                    if (item is not null)
                    {
                        registry.Add(item);
                    }
                }
            }
            else if (value is not null && IsSection(property, value))
            {
                registry.Add(value);
            }
        }
        return registry;
    }

    private static bool IsSection(PropertyInfo property, object? value) =>
        value is GameMakerObject section && section is not GameMakerResourceRef && property.PropertyType.Namespace == typeof(GameMakerString).Namespace;

    // Brings the registry up to date after edits: only lists whose version changed are read again. Owners that joined or left a list go to moved.
    private void SyncRegistry(HashSet<object> moved)
    {
        // Removals go first: an owner moved from one list to another stays registered whichever list is read first
        List<object> removed = [];
        List<object> added = [];
        foreach (var property in DataProperties.Value)
        {
            var value = ReadProperty(property);
            if (value is IList list && IsModelList(property.PropertyType))
            {
                var version = list is IVersionedList versioned ? versioned.Version : -1;
                if (_lists.TryGetValue(list, out var known) && version != -1 && known.Version == version)
                {
                    continue;
                }
                HashSet<object> now = new(ReferenceEqualityComparer.Instance);
                foreach (var item in list)
                {
                    if (item is not null)
                    {
                        now.Add(item);
                    }
                }
                if (known.Owners is not null)
                {
                    foreach (var old in known.Owners)
                    {
                        if (!now.Contains(old))
                        {
                            removed.Add(old);
                        }
                    }
                }
                List<object> owners = new(now.Count);
                foreach (var item in now)
                {
                    added.Add(item);
                    owners.Add(item);
                }
                _lists[list] = (version, owners);
            }
            else if (IsSection(property, value))
            {
                added.Add(value);
            }
        }
        foreach (var old in removed)
        {
            _registry.Remove(old);
        }
        foreach (var item in added)
        {
            if (_registry.Add(item))
            {
                moved.Add(item);
            }
        }
        foreach (var old in removed)
        {
            if (!_registry.Contains(old))
            {
                moved.Add(old);
            }
        }
    }

    private static bool IsModelList(Type type)
    {
        var element = ModelWalker.ElementTypeOf(type);
        return element is not null && typeof(GameMakerObject).IsAssignableFrom(element);
    }

    private void ScanAndCommit(List<object> owners, IProgress<BatchProgress>? progress, CancellationToken cancellationToken)
    {
        if (owners.Count == 0)
        {
            return;
        }
        var scanned = 0;
        // Workers scan into private buffers; the buffers are merged afterwards on this thread
        ConcurrentBag<(List<(object Target, Edge Edge)> Edges, List<(object Owner, object[] Targets)> Targets)> buffers = [];
        Parallel.ForEach(
            Partitioner.Create(0, owners.Count, Math.Max(256, owners.Count / (Environment.ProcessorCount * 8) + 1)),
            new ParallelOptions { CancellationToken = cancellationToken },
            () => new ModelWalker(Data, _registry),
            (range, _, walker) =>
            {
                List<(object, Edge)> edges = new(1024);
                List<(object, object[])> targets = new(256);
                for (var i = range.Item1; i < range.Item2; i++)
                {
                    var start = edges.Count;
                    walker.Scan(owners[i], edges);
                    if (edges.Count > start)
                    {
                        targets.Add((owners[i], [.. edges.Skip(start).Select(e => e.Item1).Distinct(ReferenceEqualityComparer.Instance)]));
                    }
                }
                buffers.Add((edges, targets));
                progress?.Report(new BatchProgress(Interlocked.Add(ref scanned, range.Item2 - range.Item1), owners.Count, string.Empty));
                return walker;
            },
            _ => { });

        // Count first so every target's array is grown once to its exact size
        foreach ((var edges, _) in buffers)
        {
            foreach ((var target, _) in edges)
            {
                CollectionsMarshal.GetValueRefOrAddDefault(_usages, target, out _).Pending++;
            }
        }
        foreach ((var edges, var targets) in buffers)
        {
            foreach ((var target, var edge) in edges)
            {
                ref var list = ref CollectionsMarshal.GetValueRefOrNullRef(_usages, target);
                if (list.Pending > 0)
                {
                    var grown = new Edge[list.Count + list.Pending];
                    if (list.Count > 0)
                    {
                        Array.Copy(list.Items, grown, list.Count);
                    }
                    list.Items = grown;
                    list.Pending = 0;
                }
                list.Items[list.Count++] = edge;
            }
            ReferenceCount += edges.Count;

            // Remember each owner's targets so an owner can be removed without scanning every list
            foreach ((var owner, var ownerTargets) in targets)
            {
                _ownerTargets[owner] = ownerTargets;
            }
        }
    }

    private void RemoveOwner(object owner)
    {
        if (!_ownerTargets.Remove(owner, out var targets))
        {
            return;
        }
        foreach (var target in targets)
        {
            ref var list = ref CollectionsMarshal.GetValueRefOrNullRef(_usages, target);
            if (Unsafe.IsNullRef(ref list))
            {
                continue;
            }
            var kept = 0;
            foreach (var edge in list.Used)
            {
                if (!ReferenceEquals(edge.Owner, owner))
                {
                    kept++;
                }
            }
            ReferenceCount -= list.Count - kept;
            if (kept == 0)
            {
                _usages.Remove(target);
                continue;
            }
            // A new array, so lists returned by FindUsages earlier keep what they showed
            var remaining = new Edge[kept];
            var next = 0;
            foreach (var edge in list.Used)
            {
                if (!ReferenceEquals(edge.Owner, owner))
                {
                    remaining[next++] = edge;
                }
            }
            list.Items = remaining;
            list.Count = kept;
        }
    }
}

// The uses of one target. Pending counts edges about to be added, so the array grows once per commit.
internal struct EdgeList
{
    public Edge[] Items;
    public int Count;
    public int Pending;

    public readonly ArraySegment<Edge> Used => Items is null ? default : new(Items, 0, Count);
}

// One use without its target; the member name is kept as an index into a shared table to keep the edge at 24 bytes.
internal readonly struct Edge
{
    // Declared before the ids below: static fields are set in order.
    private static readonly ConcurrentDictionary<string, ushort> Ids = new(StringComparer.Ordinal);
    private static readonly Lock NamesLock = new();
    private static volatile string[] _names = [];

    public static readonly ushort Variable = MemberId("Variable");
    public static readonly ushort Function = MemberId("Function");
    public static readonly ushort String = MemberId("String");
    public static readonly ushort AssetReference = MemberId("AssetReference");

    public readonly object Owner;
    public readonly object Holder;
    private readonly int _offset;
    private readonly ushort _member;

    public Edge(object owner, object holder, string member, int offset = -1) : this(owner, holder, MemberId(member), offset)
    {
    }

    public Edge(object owner, object holder, ushort member, int offset = -1)
    {
        Owner = owner;
        Holder = holder;
        _member = member;
        _offset = offset;
    }

    public string Member => _names[_member];

    public Reference ToReference(object target) => new(target, Owner, Holder, Member, _offset);

    private static ushort MemberId(string name)
    {
        if (Ids.TryGetValue(name, out var id))
        {
            return id;
        }
        lock (NamesLock)
        {
            if (Ids.TryGetValue(name, out id))
            {
                return id;
            }
            var names = _names;
            if (names.Length > ushort.MaxValue)
            {
                throw new InvalidOperationException("Too many distinct member names.");
            }
            // Readers take the array without a lock, so it is replaced, never changed
            _names = [.. names, name];
            id = (ushort)names.Length;
            Ids[name] = id;
            return id;
        }
    }
}

// The uses of one target as Reference values, made on read. Edge arrays are never changed in place below the
// count, so a list returned earlier keeps showing the uses it had.
internal sealed class UsageView(object target, Edge[] items, int count) : IReadOnlyList<Reference>
{
    public int Count => count;

    public Reference this[int index] => (uint)index < (uint)count ? items[index].ToReference(target) : throw new ArgumentOutOfRangeException(nameof(index));

    public IEnumerator<Reference> GetEnumerator()
    {
        for (var i = 0; i < count; i++)
        {
            yield return items[i].ToReference(target);
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

// Walks the model graph of one owner at a time and reports every reference to another registered object.
internal sealed class ModelWalker(GameMakerData data, HashSet<object> registry)
{
    private sealed record Member(string Name, Func<object, object?> Get);

    private static readonly ConcurrentDictionary<Type, Member[]> MemberCache = new();
    private static readonly Type ModelBase = typeof(GameMakerObject);

    private readonly HashSet<object> _visited = new(ReferenceEqualityComparer.Instance);
    private readonly Stack<object> _pending = new();

    public static Type? ElementTypeOf(Type type)
    {
        if (type.IsArray)
        {
            return type.GetElementType();
        }
        foreach (var i in type.IsInterface ? type.GetInterfaces().Prepend(type) : type.GetInterfaces())
        {
            if (i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IList<>))
            {
                return i.GetGenericArguments()[0];
            }
        }
        return null;
    }

    public void Scan(object owner, List<(object Target, Edge Edge)> output)
    {
        if (owner is not GameMakerCode && MembersOf(owner.GetType()).Length == 0)
        {
            return;
        }
        _visited.Clear();
        _pending.Clear();
        _visited.Add(owner);
        _pending.Push(owner);
        while (_pending.Count > 0)
        {
            var holder = _pending.Pop();
            if (holder is GameMakerCode code)
            {
                ScanCode(owner, code, output);
            }
            foreach (var member in MembersOf(holder.GetType()))
            {
                object? value;
                try
                {
                    value = member.Get(holder);
                }
                catch (Exception e) when (!ModdingCancellation.IsCancellation(e))
                {
                    continue;
                }
                if (value is null)
                {
                    continue;
                }
                if (value is IEnumerable and not string and not GameMakerResourceRef)
                {
                    foreach (var element in (IEnumerable)value)
                    {
                        Visit(owner, holder, member.Name, element, output);
                    }
                }
                else
                {
                    Visit(owner, holder, member.Name, value, output);
                }
            }
        }
    }

    private void Visit(object owner, object holder, string member, object? value, List<(object Target, Edge Edge)> output)
    {
        if (value is GameMakerResourceRef reference)
        {
            if (reference.Resource is { } resolved && !ReferenceEquals(resolved, owner))
            {
                output.Add((resolved, new Edge(owner, holder, member)));
            }
        }
        else if (value is GameMakerObject child and not GameMakerInstruction)
        {
            if (registry.Contains(child))
            {
                if (!ReferenceEquals(child, owner))
                {
                    output.Add((child, new Edge(owner, holder, member)));
                }
            }
            else if (_visited.Add(child))
            {
                _pending.Push(child);
            }
        }
    }

    internal void ScanCode(object owner, GameMakerCode code, List<(object Target, Edge Edge)> output)
    {
        uint address = 0;
        foreach (var instr in code.Instructions)
        {
            var offset = (int)address * 4;
            address += instr.CalculateInstructionSize();
            if (instr.ValueVariable is { } variable)
            {
                output.Add((variable, new Edge(owner, instr, Edge.Variable, offset)));
            }
            else if (instr.ValueFunction is { } function)
            {
                output.Add((function, new Edge(owner, instr, Edge.Function, offset)));
            }
            else if (instr.ValueString?.Resource is { } text)
            {
                output.Add((text, new Edge(owner, instr, Edge.String, offset)));
            }
            if (instr.Kind == GameMakerInstruction.Opcode.Break && instr.ExtendedKind == (short)IGMInstruction.ExtendedOpcode.PushReference)
            {
                var asset = ResolveAsset(instr.IntArgument);
                if (asset is not null)
                {
                    output.Add((asset, new Edge(owner, instr, Edge.AssetReference, offset)));
                }
            }
        }
    }

    // A typed asset reference holds the asset type in its top byte and the index in the rest
    private object? ResolveAsset(int encoded)
    {
        var index = encoded & 0xFFFFFF;
        IList? list;
        try
        {
            list = GameMakerInstruction.AdaptAssetType(data, encoded >> 24) switch
            {
                AssetType.Object => (IList?)data.GameObjects,
                AssetType.Sprite => (IList?)data.Sprites,
                AssetType.Sound => (IList?)data.Sounds,
                AssetType.Room => (IList?)data.Rooms,
                AssetType.Background => (IList?)data.Backgrounds,
                AssetType.Path => (IList?)data.Paths,
                AssetType.Script => (IList?)data.Scripts,
                AssetType.Font => (IList?)data.Fonts,
                AssetType.Timeline => (IList?)data.Timelines,
                AssetType.Shader => (IList?)data.Shaders,
                AssetType.Sequence => (IList?)data.Sequences,
                AssetType.AnimCurve => (IList?)data.AnimationCurves,
                AssetType.ParticleSystem => (IList?)data.ParticleSystems,
                _ => null
            };
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
        return list is not null && index < list.Count ? list[index] : null;
    }

    private static Member[] MembersOf(Type type) => MemberCache.GetOrAdd(type, Discover);

    // Only members that can hold other model objects are read: no numbers, strings or byte buffers
    private static Member[] Discover(Type type)
    {
        List<Member> members = [];
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (type.IsValueType || property.GetIndexParameters().Length > 0 || property.GetMethod is null || type == typeof(GameMakerCode) && property.Name == "Instructions")
            {
                continue;
            }
            var declared = property.PropertyType;
            var isCollection = ElementTypeOf(declared) is not null;
            if (!isCollection && property.SetMethod is null)
            {
                continue;
            }
            if (!CanHoldModelObjects(declared))
            {
                continue;
            }
            var create = typeof(ModelWalker).GetMethod(nameof(CreateGetter), BindingFlags.NonPublic | BindingFlags.Static)
                .MakeGenericMethod(property.DeclaringType, property.PropertyType);
            members.Add(new Member(property.Name, (Func<object, object?>)create.Invoke(null, [property.GetMethod])));
        }
        return [.. members];
    }

    private static bool CanHoldModelObjects(Type declared)
    {
        var candidate = ElementTypeOf(declared) ?? declared;
        if (candidate == typeof(string) || candidate.IsPrimitive || candidate.IsEnum || candidate.IsValueType)
        {
            return false;
        }
        return candidate == typeof(object) || candidate.IsInterface || ModelBase.IsAssignableFrom(candidate);
    }

    private static Func<object, object?> CreateGetter<TOwner, TValue>(MethodInfo getter) where TOwner : class
    {
        var typed = (Func<TOwner, TValue>)Delegate.CreateDelegate(typeof(Func<TOwner, TValue>), getter);
        return owner => typed((TOwner)owner);
    }
}

/// <summary>
/// Primary kind of use a <see cref="GameMakerString"/> has in a <see cref="ReferenceIndex"/>.
/// </summary>
public enum StringUse
{
    /// <summary>The string is the <c>Name</c> of a <see cref="GameMakerNamedResource"/> other than a variable or function entry.</summary>
    ResourceName,

    /// <summary>The string is referenced as a string literal operand by a bytecode instruction (<c>String</c> member on <see cref="GameMakerInstruction"/>).</summary>
    CodeLiteral,

    /// <summary>The string is the <c>Name</c> of a <see cref="GameMakerVariable"/> or <see cref="GameMakerCodeLocals.LocalVar"/>.</summary>
    VariableName,

    /// <summary>The string is the <c>Name</c> or <c>ExtName</c> of a <see cref="GameMakerFunction"/> or <see cref="GameMakerExtensionFunction"/>.</summary>
    FunctionName,

    /// <summary>The string is referenced only by other model properties (such as general info strings, room captions, layer names or shader sources).</summary>
    Other,

    /// <summary>Nothing in the indexed data file references the string.</summary>
    Unused
}

/// <summary>Kinds of objects <see cref="ReferenceIndex.FindUnreferenced(UnreferencedKind, bool)"/> can look for.</summary>
[Flags]
public enum UnreferencedKind
{
    Assets = 1,
    Strings = 2,
    Variables = 4,
    Functions = 8,
    EmbeddedAudio = 16,
    TexturePageItems = 32,
    EmptyPages = 64
}

/// <summary>One cell in a room tile layer that uses a tile from a tileset.</summary>
/// <param name="Room">The room that contains the tile use.</param>
/// <param name="Layer">The room layer that contains the tile cell, when the use is on a layer.</param>
/// <param name="X">Column coordinate in the tile layer grid.</param>
/// <param name="Y">Row coordinate in the tile layer grid.</param>
public sealed record TileUse(GameMakerRoom Room, GameMakerRoom.Layer? Layer, int X, int Y);

/// <summary>What one code entry uses.</summary>
public sealed record CodeScanResult(IReadOnlyList<GameMakerVariable> Variables, IReadOnlyList<GameMakerFunction> Functions, IReadOnlyList<GameMakerString> Strings, IReadOnlyList<object> Assets);

/// <summary>Reads the variables, functions, string literals and typed asset references of one code entry.</summary>
public static class CodeScan
{
    public static CodeScanResult Scan(GameMakerData data, GameMakerCode code)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(code);
        List<(object Target, Edge Edge)> edges = [];
        new ModelWalker(data, new HashSet<object>(ReferenceEqualityComparer.Instance)).ScanCode(code, code, edges);
        IEnumerable<T> Of<T>(string member) => edges.Where(e => e.Edge.Member == member).Select(e => e.Target).OfType<T>().Distinct(ReferenceEqualityComparer.Instance as IEqualityComparer<T>);
        return new CodeScanResult(
            [.. Of<GameMakerVariable>("Variable")],
            [.. Of<GameMakerFunction>("Function")],
            [.. Of<GameMakerString>("String")],
            [.. Of<object>("AssetReference")]);
    }
}

/// <summary>Finds audio entries that no sound points at, by group id and audio id.</summary>
public static class AudioIndex
{
    /// <summary>Ids in 0 to <paramref name="entryCount"/> - 1 of the group's audio table that no sound uses.</summary>
    public static IReadOnlyList<int> Unreferenced(GameMakerData data, int groupId, int entryCount)
    {
        ArgumentNullException.ThrowIfNull(data);
        var used = new bool[entryCount];
        foreach (var sound in data.Sounds ?? [])
        {
            if (sound != null && sound.GroupID == groupId && sound.AudioID >= 0 && sound.AudioID < entryCount)
            {
                used[sound.AudioID] = true;
            }
        }
        return [.. Enumerable.Range(0, entryCount).Where(id => !used[id])];
    }
}
