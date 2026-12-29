using System.Globalization;
using System.Buffers;
using System.IO;
using System.Reflection;
using G3MLib.DataFile.Compiler;
using G3MLib.DataFile.Models;
using G3MLib.DataFile.Util;
using G3MLib.Modding.Internal;

namespace G3MLib.DataFile;

public interface GameMakerResourceRef : GameMakerObject
{
    object Resource { get; set; }
    void PostUnserialize(GameMakerReader reader);
    int SerializeById(GameMakerWriter writer);
}

public class GameMakerResourceById<T, ChunkT> : GameMakerResourceRef, IStaticChildObjectsSize, IDisposable where T : GameMakerResource, new() where ChunkT : GameMakerListChunk<T>
{
    /// <inheritdoc cref="IStaticChildObjectsSize.ChildObjectsSize" />
    public static readonly uint ChildObjectsSize = 4;

    public int CachedId { get; set; }
    public T Resource { get; set; }

    object GameMakerResourceRef.Resource { get => Resource; set => Resource = (T)value; }

    public GameMakerResourceById()
    {
        CachedId = -1;
    }

    public GameMakerResourceById(int id)
    {
        CachedId = id;
    }

    public GameMakerResourceById(T res) : this(res, -1)
    {
    }

    public GameMakerResourceById(T res, int id = -1)
    {
        Resource = res;
        CachedId = id;
    }

    private static ChunkT FindListChunk(GameMakerData data)
    {
        if (data.FORM.ChunksTypeDict.TryGetValue(typeof(ChunkT), out var chunk))
        {
            return (ChunkT)chunk;
        }
        return null;
    }

    public int SerializeById(GameMakerWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var chunk = FindListChunk(writer.gameMakerData);
        if (chunk != null)
        {
            if (!EqualityComparer<T>.Default.Equals(Resource, default))
            {
                CachedId = chunk.IndexDict[Resource];
                if (CachedId < 0)
                    throw new IOException("Unregistered object");
            }
            else
            {
                int newCachedId;
                if (typeof(ChunkT) == typeof(GameMakerChunkAGRP))
                    newCachedId = 0;
                else
                    newCachedId = -1;
                if (CachedId > 0 || typeof(ChunkT) != typeof(GameMakerChunkAGRP) && CachedId == 0)
                {
                    if (chunk.List.Count > CachedId && chunk.List[CachedId] is not null)
                    {
                        var firstNullOccurrence = chunk.List.IndexOf(default);
                        if (firstNullOccurrence != -1)
                            newCachedId = firstNullOccurrence;
                    }
                    else
                    {
                        newCachedId = CachedId;
                    }
                }
                CachedId = newCachedId;
            }
        }
        return CachedId;
    }

    public void UnserializeById(GameMakerReader reader, int id)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (id < -1)
            throw new IOException("Invalid value for resource ID (" + typeof(ChunkT).Name + "): " + id);
        CachedId = id;
        Resource = default;
        reader.RequestResourceUpdate(this);
    }

    public void PostUnserialize(GameMakerReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var list = FindListChunk(reader.gameMakerData)?.List;
        if (list != null)
        {
            if (typeof(ChunkT) == typeof(GameMakerChunkAGRP) && CachedId == reader.gameMakerData.GetBuiltinSoundGroupID() && list.Count == 0) // I won't even ask why this works like that
            {
                Resource = default;
                return;
            }
            if (CachedId >= list.Count)
            {
                // The runtime loads references to assets the build left out, so the id is kept and written back.
                reader.SubmitWarning("Invalid value for resource ID of type " + typeof(ChunkT).Name + ": " + CachedId + " (there are only " + list.Count + ")",
                                     isImportant: false);
                return;
            }
            Resource = CachedId >= 0 ? list[CachedId] : default;
            if (EqualityComparer<T>.Default.Equals(Resource, default) && CachedId >= 0)
            {
                // Null slots were introduced for resources removed by GMAC in 2024.11.
                if (reader.gameMakerData.IsGameMaker2())
                {
                    if (!reader.gameMakerData.IsVersionAtLeast(2024, 11))
                        reader.gameMakerData.SetGMS2Version(2024, 11);
                }
                else
                {
                    reader.SubmitWarning("ID reference to null object found on file built with GMS pre-2!");
                }
            }
        }
    }

    /// <inheritdoc/>
    public override string ToString()
    {
        return (Resource?.ToString() ?? "(null)") + GetMarkerSuffix();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        GC.SuppressFinalize(this);

        Resource = default;
    }

    public string GetMarkerSuffix()
    {
        return "@" + CachedId;
    }

    public void Serialize(GameMakerWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.Write(SerializeById(writer));
    }

    public void Unserialize(GameMakerReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        UnserializeById(reader, reader.ReadInt32());
    }
}

public class GameMakerReader : AdaptiveBinaryReader
{
    /// <summary>
    /// Function to delegate warning messages to.
    /// </summary>
    /// <param name="warning">Warning message.</param>
    /// <param name="isImportant">Whether the warning is deemed important (that is, may risk data loss when re-saving).</param>
    public delegate void WarningHandlerDelegate(string warning, bool isImportant);

    /// <summary>
    /// Function to delegate informational messages to.
    /// </summary>
    /// <param name="message">Informational message.</param>
    public delegate void MessageHandlerDelegate(string message);

    private readonly WarningHandlerDelegate _warningHandler;
    private readonly MessageHandlerDelegate _messageHandler;

    public bool ReadOnlyGEN8 { get; set; }

    /// <summary>
    /// Checked between chunks and inside list loops; cancelling aborts the read with <see cref="OperationCanceledException"/>.
    /// </summary>
    public CancellationToken CancellationToken { get; set; }

    /// <summary>
    /// Receives one report after each chunk is read.
    /// </summary>
    public IProgress<GameMakerProgress> Progress { get; set; }

    /// <summary>
    /// The detected absolute path of the data file, if a FileStream is passed in, or null otherwise (by default).
    /// Can also be manually changed.
    /// </summary>
    public string FilePath { get; set; }

    /// <summary>
    /// The detected absolute path of the directory containing the data file, if a FileStream is passed in, or null otherwise (by default).
    /// Can also be manually changed.
    /// </summary>
    public string Directory { get; set; }

    internal readonly record struct BytecodeInformation(uint InstructionCount, GameMakerCode RootEntry);

    internal Dictionary<uint, BytecodeInformation> BytecodeAddresses;
    internal ArrayPool<uint> ListPtrsPool = ArrayPool<uint>.Create(100000, 17);
    internal string LastChunkName;
    /// <summary>The names of all chunks of the file being read, in file order.</summary>
    public List<string> AllChunkNames;
    internal bool Bytecode14OrLower;

    public GameMakerReader(Stream input,
                           WarningHandlerDelegate? warningHandler = null, MessageHandlerDelegate? messageHandler = null,
                           bool onlyGeneralInfo = false) : base(input)
    {
        _warningHandler = warningHandler;
        _messageHandler = messageHandler;
        ReadOnlyGEN8 = onlyGeneralInfo;
        if (input is FileStream fs)
        {
            FilePath = fs.Name;
            Directory = Path.GetDirectoryName(FilePath);
        }

        var metadata = ReaderMetadataCache.Value;
        countUnserializeExc = metadata.Exception;
        unserializeFuncDict = new(metadata.UnserializeFunctions);
        staticObjCountDict = new(metadata.StaticObjectCounts);
        staticObjSizeDict = new(metadata.StaticObjectSizes);
    }

    public void SubmitWarning(string warning, bool isImportant = true) => SubmitWarning(warning, isImportant, isImportant);

    /// <summary>
    /// Submits a warning, and records it in the <see cref="GameMakerData.LoadWarnings"/> of the data being read.
    /// </summary>
    /// <param name="warning">Warning message.</param>
    /// <param name="isImportant">Whether the warning is passed to the handler as important. Without a handler, an important warning throws.</param>
    /// <param name="mayLoseData">Whether the reader skipped or could not model data, so that <see cref="GameMakerData.MayLoseDataOnSave"/> is set.</param>
    internal void SubmitWarning(string warning, bool isImportant, bool mayLoseData)
    {
        gameMakerData?.AddLoadWarning(new LoadWarning(gameMakerData.ReadingChunkName ?? string.Empty, warning, isImportant, AbsPosition), mayLoseData);
        warning += "\nat " + AbsPosition.ToString("X8", CultureInfo.InvariantCulture);
        if (_warningHandler != null)
            _warningHandler.Invoke(warning, isImportant);
        else if (isImportant)
            throw new IOException(warning);
    }

    public void SubmitMessage(string message)
    {
        if (_messageHandler != null)
            _messageHandler.Invoke(message);
        else
            LogService.Log(message);
    }

    public GameMakerChunk ReadGameMakerChunk()
    {
        return GameMakerChunk.Unserialize(this);
    }
    public (uint, GameMakerChunk) CountChunkChildObjects()
    {
        return GameMakerChunk.CountChunkChildObjects(this);
    }

    private readonly List<GameMakerResourceRef> _resourceRefsToResolve = new(256);
    internal GameMakerData gameMakerData;

    public GameMakerData ReadGameMakerData()
    {
        try
        {
            return ReadGameMakerDataCore();
        }
        catch
        {
            // A read that fails returns no data to dispose: its spilled audio file is closed here instead of waiting for the finalizer
            gameMakerData?.AudioSpill?.Dispose();
            gameMakerData?.AudioSpill = null;
            throw;
        }
    }

    private void ThrowIfNotFormHeader()
    {
        var available = (int)Math.Clamp(Length - Position, 0, 8);
        var head = ReadBytes(available);
        Position -= available;
        if (available < 8 || !head.AsSpan(0, 4).SequenceEqual("FORM"u8))
            throw new IOException(DataFileErrors.NotADataFile(head));
    }

    private GameMakerData ReadGameMakerDataCore()
    {
        // Create new data context
        GameMakerData data = new();
        gameMakerData = data;

        // Ensure root chunk is called "FORM"
        var formOffset = AbsPosition;
        ThrowIfNotFormHeader();
        var name = ReadChars(4);
        var length = ReadUInt32();
        if (length > Length - Position)
            throw new IOException(DataFileErrors.Truncated);
        data.FORM = new GameMakerChunkFORM
        {
            Length = length,
            Offset = formOffset
        };
        DebugUtil.Assert(data.FORM.Name == name);

        // Perform object counting pass on file
        var startPos = Position;
        uint poolSize = 0;
        if (!ProcessObjectCountingErrors()) // process an exception from "FillUnserializeCountDictionaries()"
        {
            try
            {
                if (!ReadOnlyGEN8)
                {
                    poolSize = data.FORM.UnserializeObjectCount(this);
                }
            }
            catch (Exception e)
            {
                countUnserializeExc = e;
                LogService.Log(e.ToString());

                ResetToFilePosition(startPos);
            }
        }
        ListPtrsPool = null;

        // Initialize object pools
        InitializePools(poolSize);

        // Read all of the main data
        Position = startPos;
        var lenReader = EnsureLengthFromHere(data.FORM.Length);
        var countError = countUnserializeExc;
        try
        {
            data.FORM.UnserializeChunk(this);
        }
        catch (Exception e) when (countError is not null && e is not OperationCanceledException and not OutOfMemoryException)
        {
            // A read that fails after a failed counting pass may fail further away from the damage, which the counting pass saw first.
            var message = e.Message + "\nThe object counting pass failed before: " + countError.Message;
            throw e is IOException ? new IOException(message, e) : new GameMakerSerializationException(message, e);
        }
        lenReader.ToHere();
        if (!ReadOnlyGEN8 && Position < Length)
            data.FORM.TrailingBytes = ReadBytes((int)(Length - Position));

        // Resolve resource IDs
        SubmitMessage("Resolving resource IDs...");
        foreach (var res in _resourceRefsToResolve)
        {
            res.PostUnserialize(this);
        }
        _resourceRefsToResolve.Clear();

        // Skip extra processing if it's not a regular data file (e.g., audio group files)
        if (data.FORM.GEN8 is not null)
        {
            FinishGameData(data);
        }

        // Process any errors that may have occurred during object counting
        ProcessObjectCountingErrors(poolSize);

        return data;
    }

    // Builtins, the game-specific resolver, texture groups and the 2023.11 naming check of a full data file
    private void FinishGameData(GameMakerData data)
    {
        // Only new data files of older G3MLib versions have UILR with the layout of 2022 LTS or bytecode 16. GameMaker 2026 cannot read that, so the next save writes what it reads.
        if (data.FORM.UILR is not null)
        {
            if (data.IsLTSBranch())
            {
                data.SetLTS(false, "UILR");
                foreach (var assets in (data.Rooms ?? []).SelectMany(room => room?.Layers ?? []).Select(layer => layer?.AssetsData))
                    assets?.ParticleSystems ??= [];
            }
            if (data.GeneralInfo.BytecodeVersion == 16)
                data.GeneralInfo.BytecodeVersion = 17;
        }

        // Initialize GML builtins
        data.BuiltinList = new BuiltinList(data);

        // Initialize game-specific data resolver
        try
        {
            Decompiler.GameSpecificResolver.Initialize(data);
        }
        catch (Exception e)
        {
            SubmitWarning($"Error initializing game-specific data resolver:\n{e.GetType().FullName}: {e.Message}", false);
            data.GameSpecificRegistry = new(); // Use a blank registry...
        }

        // Link texture group information, if relevant
        GameMakerEmbeddedTexture.FindAllTextureInfo(data);

        // Iterate over function names to see if 2023.11+ naming process was used (if necessary)
        if (data.Functions is not null && data.IsVersionAtLeast(2023, 8) && !data.IsVersionAtLeast(2023, 11))
        {
            foreach (var function in data.Functions)
            {
                // If name starts with "gml_Script" and contains a @ character, it should be from 2023.11
                if (function?.Name?.Content is string functionName &&
                    functionName.StartsWith("gml_Script_", StringComparison.Ordinal) &&
                    functionName.Contains('@', StringComparison.Ordinal))
                {
                    data.SetGMS2Version(2023, 11);
                    break;
                }
            }
        }
    }

    public GameMakerDebugData ReadGameMakerDebugData()
    {
        gameMakerData = GameMakerData.CreateNew();
        gameMakerData.SetGMS2Version(2024, 11);

        var formOffset = AbsPosition;
        ThrowIfNotFormHeader();
        var name = ReadChars(4);
        var length = ReadUInt32();
        if (length > Length - Position)
            throw new IOException(DataFileErrors.Truncated);

        GameMakerDebugData data = new()
        {
            FORM = new GameMakerDebugFORM { Offset = formOffset, Length = length }
        };

        var startPos = Position;
        var poolSize = data.FORM.UnserializeObjectCount(this);
        InitializePools(poolSize);

        Position = startPos;
        var lengthReader = EnsureLengthFromHere(data.FORM.Length);
        data.FORM.UnserializeChunk(this);
        lengthReader.ToHere();
        return data;
    }

    internal void RequestResourceUpdate(GameMakerResourceRef res)
    {
        _resourceRefsToResolve.Add(res);
    }

    /// <summary>
    /// Reads a boolean as 32 bits (0 or 1), maintaining alignment.
    /// </summary>
    public override bool ReadBoolean()
    {
        var val = ReadUInt32();
        return val switch
        {
            0 => false,
            1 => true,
            _ => throw new IOException($"Invalid boolean value: {val}")
        };
    }

    private Dictionary<uint, GameMakerObject> objectPool;
    private Dictionary<GameMakerObject, uint> objectPoolRev;
    private readonly HashSet<uint> unreadObjects = [];

    private Exception countUnserializeExc;
    private readonly Dictionary<Type, Func<GameMakerReader, uint>> unserializeFuncDict;
    private readonly Dictionary<Type, uint> staticObjCountDict;
    private readonly Dictionary<Type, uint> staticObjSizeDict;

    private const BindingFlags PublicStaticFlags = BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy;
    private static readonly Type[] ReaderArgType = [typeof(GameMakerReader)];
    private static readonly Type DelegateType = typeof(Func<GameMakerReader, uint>);
    private static readonly Func<GameMakerReader, uint> BlankCountFunc = _ => 0;
    private static readonly Lazy<ReaderMetadata> ReaderMetadataCache = new(CreateReaderMetadata);

    private sealed class ReaderMetadata(
        Dictionary<Type, Func<GameMakerReader, uint>> unserializeFunctions,
        Dictionary<Type, uint> staticObjectCounts,
        Dictionary<Type, uint> staticObjectSizes,
        Exception exception)
    {
        public Dictionary<Type, Func<GameMakerReader, uint>> UnserializeFunctions { get; } = unserializeFunctions;
        public Dictionary<Type, uint> StaticObjectCounts { get; } = staticObjectCounts;
        public Dictionary<Type, uint> StaticObjectSizes { get; } = staticObjectSizes;
        public Exception Exception { get; } = exception;
    }

    private bool ProcessObjectCountingErrors(uint poolSize = 0)
    {
        if (countUnserializeExc is not null)
        {
            SubmitWarning("Warning - there was an error while trying to unserialize total object count.\n" +
                          "Please report that error to the G3MLib maintainers.");

            countUnserializeExc = null;

            return true;
        }

        if (poolSize != 0 && poolSize != objectPool.Count)
        {
            SubmitWarning("Warning - the estimated object pool size differs from the actual size.\n" +
                         $"Estimated: {poolSize}, Actual: {objectPool.Count}\n" +
                          "Please report this to the G3MLib maintainers.", false);
        }

        return false;
    }
    private static ReaderMetadata CreateReaderMetadata()
    {
        Dictionary<Type, Func<GameMakerReader, uint>> unserializeFunctions = [];
        Dictionary<Type, uint> staticObjectCounts = [];
        Dictionary<Type, uint> staticObjectSizes = [];
        try
        {
            var currAssem = Assembly.GetExecutingAssembly();
            var allTypes = currAssem.GetTypes();

            var utObjectType = typeof(GameMakerObject);
            var staticObjCountType = typeof(IStaticChildObjCount);
            var staticObjSizeType = typeof(IStaticChildObjectsSize);

            allTypes = [.. allTypes.Where(t => t.IsAssignableTo(utObjectType))];
            foreach (var t in allTypes)
            {
                // It's not possible to call a static method of generic classes without present type argument.
                if (t.ContainsGenericParameters)
                    continue;

                var mi = t.GetMethod("UnserializeChildObjectCount", PublicStaticFlags, ReaderArgType);
                if (mi is null)
                    continue;

                if (Delegate.CreateDelegate(DelegateType, mi) is not Func<GameMakerReader, uint> func)
                {
                    LogService.Log($"Can't create a delegate from MethodInfo of type \"{t.FullName}\"");
                    continue;
                }

                unserializeFunctions[t] = func;
            }

            foreach (var allType in allTypes)
            {
                var t = allType;
                FieldInfo fi;
                object res;

                // It's not supported to get a static field from generic classes without present type argument.
                if (t.ContainsGenericParameters)
                    continue;

                if (t.IsAssignableTo(staticObjCountType))
                {
                    fi = t.GetField("ChildObjectCount", PublicStaticFlags);
                    if (fi is null)
                    {
                        LogService.Log($"Can't get \"ChildObjectCount\" field of \"{t.FullName}\"");
                        continue;
                    }

                    res = fi.GetValue(null);
                    if (res is null)
                    {
                        LogService.Log($"Can't get value of \"ChildObjectCount\" of \"{t.FullName}\"");
                        continue;
                    }

                    staticObjectCounts[t] = (uint)res;
                }

                if (t.IsAssignableTo(staticObjSizeType))
                {
                    fi = t.GetField("ChildObjectsSize", PublicStaticFlags);
                    if (fi is null)
                    {
                        LogService.Log($"Can't get \"ChildObjectsSize\" field of \"{t.FullName}\"");
                        continue;
                    }

                    res = fi.GetValue(null);
                    if (res is null)
                    {
                        LogService.Log($"Can't get value of \"ChildObjectsSize\" of \"{t.FullName}\"");
                        continue;
                    }

                    staticObjectSizes[t] = (uint)res;
                }
            }
            return new ReaderMetadata(unserializeFunctions, staticObjectCounts, staticObjectSizes, null);
        }
        catch (Exception exception)
        {
            LogService.Log(exception.ToString());
            return new ReaderMetadata(unserializeFunctions, staticObjectCounts, staticObjectSizes, exception);
        }
    }
    public Func<GameMakerReader, uint> GetUnserializeCountFunc(Type objType)
    {
        ArgumentNullException.ThrowIfNull(objType);
        if (!unserializeFuncDict.TryGetValue(objType, out var res))
        {
            var mi = objType.GetMethod("UnserializeChildObjectCount", PublicStaticFlags, ReaderArgType);
            if (mi is null)
            {
                LogService.Log($"\"GameMakerReader.unserializeFuncDict\" doesn't contain a method for \"{objType.FullName}\".");
                return BlankCountFunc;
            }

            if (Delegate.CreateDelegate(DelegateType, mi) is not Func<GameMakerReader, uint> func)
            {
                LogService.Log($"Can't create a delegate from MethodInfo of type \"{objType.FullName}\"");
                return BlankCountFunc;
            }

            unserializeFuncDict[objType] = func;

            res = func;
        }

        return res;
    }
    public uint GetStaticChildCount(Type objType)
    {
        ArgumentNullException.ThrowIfNull(objType);
        if (!staticObjCountDict.TryGetValue(objType, out var res))
        {
            LogService.Log($"\"GameMakerReader.staticObjCountDict\" doesn't contain type \"{objType.FullName}\".");
            return 0;
        }

        return res;
    }
    public uint GetStaticChildObjectsSize(Type objType)
    {
        ArgumentNullException.ThrowIfNull(objType);
        if (!staticObjSizeDict.TryGetValue(objType, out var res))
        {
            LogService.Log($"\"GameMakerReader.staticObjSizeDict\" doesn't contain type \"{objType.FullName}\".");
            return 0;
        }

        return res;
    }
    /// <summary>
    /// The registered size of one object, or 1 while no chunk has set it: every object takes at least one byte, so a list count
    /// is still bounded by the input left. Bounds checks call it before sizes are known, so a missing size is not logged.
    /// </summary>
    internal uint GetStaticChildObjectsMinimumSize(Type objType) => Math.Max(staticObjSizeDict.GetValueOrDefault(objType), 1u);
    public void SetStaticChildCount(Type objType, uint count)
    {
        staticObjCountDict[objType] = count;
    }
    public void SetStaticChildObjectsSize(Type objType, uint size)
    {
        staticObjSizeDict[objType] = size;
    }

    public Dictionary<uint, GameMakerObject> GetOffsetMap()
    {
        return objectPool;
    }

    public Dictionary<GameMakerObject, uint> GetOffsetMapRev()
    {
        return objectPoolRev;
    }

    public void InitializePools(uint objCount = 0)
    {
        if (objCount == 0)
        {
            objectPool = [];
            objectPoolRev = [];
        }
        else
        {
            var objCountInt = checked((int)objCount);
            objectPool = new(objCountInt);
            // Instructions, most of the objects, are not in the reverse map, so it grows as needed
            objectPoolRev = [];
        }
    }

    public uint GetChildObjectCount(Type t)
    {
        ArgumentNullException.ThrowIfNull(t);
        if (!unserializeFuncDict.TryGetValue(t, out var func))
        {
            if (staticObjSizeDict.TryGetValue(t, out var size))
            {
                Position += size;

                staticObjCountDict.TryGetValue(t, out var subCount);

                return subCount;
            }

            throw new GameMakerSerializationException(
                $"\"GameMakerReader.unserializeFuncDict\" doesn't contain a method for \"{t.FullName}\".");
        }

        return func(this);
    }
    public uint GetChildObjectCount<T>() where T : GameMakerObject
    {
        var t = typeof(T);

        return GetChildObjectCount(t);
    }


    public T GetGameMakerObjectAtAddress<T>(uint address) where T : GameMakerObject, new()
    {
        if (address == 0)
            return default;
        if (!objectPool.TryGetValue(address, out var obj))
        {
            obj = new T();
            objectPool.Add(address, obj);
            objectPoolRev.Add(obj, address);
            unreadObjects.Add(address);
        }
        return (T)obj;
    }

    public uint GetAddressForGameMakerObject(GameMakerObject obj)
    {
        if (obj == null)
            return 0;
        return objectPoolRev[obj];
    }

    public void ReadGameMakerObject<T>(T obj) where T : GameMakerObject, new()
    {
        try
        {
            var expectedAddress = GetAddressForGameMakerObject(obj);
            if (expectedAddress == 0)
                return;
            if (expectedAddress != AbsPosition)
            {
                ThrowIfOutsideChunk(expectedAddress, upperBoundOnly: true);
                SubmitWarning($"Reading misaligned at {AbsPosition:X8}, realigning back to {expectedAddress:X8}\nHIGH RISK OF DATA LOSS! The file is probably corrupted, or uses unsupported features\nProceed at your own risk");
                AbsPosition = expectedAddress;
            }
            unreadObjects.Remove((uint)AbsPosition);
            obj.Unserialize(this);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new GameMakerSerializationException(e.Message + "\nat " + AbsPosition.ToString("X8", CultureInfo.InvariantCulture) + " while reading object " + typeof(T).FullName, e);
        }
    }

    /// <summary>
    /// Throws a clear error when an object that must lie in the chunk being read starts outside it.
    /// </summary>
    internal void ThrowIfOutsideChunk(long address, string what = "an object", bool upperBoundOnly = false)
    {
        if (!IsChunkBuffered)
            return;
        if ((!upperBoundOnly && address < ChunkStart) || address > ChunkEnd)
            throw new IOException($"The pointer to {what} leads to {address:X8}, outside chunk {gameMakerData.ReadingChunkName} ({ChunkStart:X8} to {ChunkEnd:X8}); the pointer table or the chunk layout is wrong");
    }

    public T ReadGameMakerObject<T>() where T : GameMakerObject, new()
    {
        var address = (uint)AbsPosition;

        T result;
        if (objectPool.TryGetValue(address, out var obj))
        {
            result = (T)obj;
            unreadObjects.Remove(address);
        }
        else
        {
            result = new T();
            objectPool.Add(address, result);
            objectPoolRev.Add(result, address);
        }

        result.Unserialize(this);
        return result;
    }

    /// <summary>
    /// Reads an instruction into the object pool. Instructions are only looked up by address (reference chains),
    /// never by object, so they stay out of the reverse map, which saves hashing millions of objects.
    /// </summary>
    internal GameMakerInstruction ReadGameMakerInstruction()
    {
        var address = (uint)AbsPosition;
        GameMakerInstruction result;
        if (objectPool.TryGetValue(address, out var obj))
        {
            result = (GameMakerInstruction)obj;
            unreadObjects.Remove(address);
        }
        else
        {
            result = new GameMakerInstruction();
            objectPool.Add(address, result);
        }

        result.Unserialize(this);
        return result;
    }

    public T ReadGameMakerObjectNoPool<T>() where T : GameMakerObject, new()
    {
        T o = new();
        o.Unserialize(this);
        return o;
    }

    public T ReadGameMakerObjectPointer<T>() where T : GameMakerObject, new()
    {
        return GetGameMakerObjectAtAddress<T>(ReadUInt32());
    }

    public GameMakerString ReadGameMakerString()
    {
        var addr = ReadUInt32();

        if (addr == 0)
            return null;

        // Normally, the strings point directly to the string content
        // This may be done that way because it's faster when the game accesses them, but for our purposes it's better to access the whole string resource object
        return GetGameMakerObjectAtAddress<GameMakerString>(addr - 4);
    }

    public void ThrowIfUnreadObjects()
    {
        if (ReadOnlyGEN8)
            return;

        if (unreadObjects.Count > 0)
        {
            throw new IOException("Found pointer targets that were never read:\n" + string.Join("\n", unreadObjects.Take(10).Select((x) => "0x" + x.ToString("X8", CultureInfo.InvariantCulture) + " (" + objectPool[x].GetType().Name + ")")) + (unreadObjects.Count > 10 ? "\n(and more, " + unreadObjects.Count + " total)" : ""));
        }
    }

    public class EnsureLengthOperation
    {
        private readonly GameMakerReader reader;
        private readonly long startPos;
        private readonly uint expectedLength;
        internal EnsureLengthOperation(GameMakerReader reader, uint expectedLength)
        {
            this.reader = reader;
            startPos = reader.Position;
            this.expectedLength = expectedLength;
        }
        public void ToHere()
        {
            var length = reader.Position - startPos;
            if (length != expectedLength)
            {
                var diff = expectedLength - length;
                if (diff > 0)
                {
                    // Some platform ports pad known chunk payloads to the declared
                    // chunk length. Skip that padding without treating it as data loss.
                    reader.Position += (uint)diff;
                }
                else
                {
                    reader.SubmitWarning("WARNING: File specified length " + expectedLength + ", but read " + length + " bytes.");
                    throw new IOException("Read underflow");
                }
            }
        }
    }

    public void Align(int alignment)
    {
        while ((AbsPosition & (alignment - 1)) != 0)
        {
            if (ReadByte() != 0)
            {
                throw new IOException("Invalid alignment padding");
            }
        }
    }

    public EnsureLengthOperation EnsureLengthFromHere(uint expectedLength)
    {
        return new EnsureLengthOperation(this, expectedLength);
    }
}

public class GameMakerWriter : FileBinaryWriter
{
    internal GameMakerData gameMakerData;

    public string LastChunkName { get; set; }

    /// <summary>
    /// Checked between chunks and inside list loops; cancelling aborts the write with <see cref="OperationCanceledException"/>.
    /// </summary>
    public CancellationToken CancellationToken { get; set; }

    /// <summary>
    /// Receives one report after each chunk is written.
    /// </summary>
    public IProgress<GameMakerProgress> Progress { get; set; }

    internal bool IsDebugData;
    public uint LastBytecodeAddress { get; set; }
    public bool Bytecode14OrLower { get; set; }

    public delegate void MessageHandlerDelegate(string message);
    private readonly MessageHandlerDelegate MessageHandler;

    public GameMakerWriter(Stream output, MessageHandlerDelegate? messageHandler = null) : base(output)
    {
        MessageHandler = messageHandler;
    }

    public void SubmitMessage(string message)
    {
        if (MessageHandler != null)
            MessageHandler.Invoke(message);
        else
            LogService.Log(message);
    }

    public void Write(GameMakerChunk obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        obj.Serialize(this);
    }

    /// <summary>
    /// Writes a boolean using 32 bits (0 or 1), maintaining alignment.
    /// </summary>
    public override void Write(bool value)
    {
        Write(value ? 1 : (uint)0);
    }

    public void WriteGameMakerData(GameMakerData data)
    {
        gameMakerData = data;
        Bytecode14OrLower = data?.GeneralInfo?.BytecodeVersion <= 14;

        // Figure out the last chunk by iterating identically as it does when serializing,
        // and generate the object index dictionaries for acceleration of "GameMakerResourceById.SerializeById()"
        if (data.FORM.ChunkOrder.Count > 0)
        {
            LastChunkName = data.FORM.ChunkOrder[^1];
        }
        foreach (var chunk in data.FORM.Chunks)
        {
            if (chunk.Value is IGameMakerListChunk listChunk)
            {
                listChunk.GenerateIndexDict();
            }
        }

        Write(data.FORM);
        Write(data.FORM.TrailingBytes);
    }

    private readonly Dictionary<GameMakerObject, uint> objectPool = [];
    private readonly Dictionary<GameMakerObject, List<uint>> pendingWrites = [];
    private readonly Dictionary<GameMakerObject, List<uint>> pendingStringWrites = [];

    public void Flush(GameMakerData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        // The index dictionaries are only needed while writing
        foreach (var chunk in data.FORM.Chunks.Values)
        {
            if (chunk is IGameMakerListChunk listChunk)
            {
                listChunk.ClearIndexDict();
            }
        }

        SubmitMessage("Flushing remaining buffer data...");
        base.Flush();
    }

    public Dictionary<GameMakerObject, uint> GetObjectPool()
    {
        return objectPool;
    }

    public uint GetAddressForGameMakerObject(GameMakerObject obj)
    {
        if (obj == null)
            return 0;
        if (!objectPool.TryGetValue(obj, out var res))
            throw new KeyNotFoundException();
        return res;
    }

    public void WriteGameMakerObject<T>(T obj) where T : GameMakerObject
    {
        if (obj is null)
        {
            // We simply shouldn't write anything.
            // Pointers to this "object" are simply written as 0, and we don't need to
            // put it in the pool
            return;
        }

        try
        {
            // Store object address before writing it
            var objectAddr = Position;

            if (typeof(T) == typeof(GameMakerString))
            {
                // Can skip adding strings to object pool (nothing later in the file references them).
                obj.Serialize(this);

                // Patch all pointers to this string, if applicable
                if (pendingStringWrites.TryGetValue(obj, out var patches))
                {
                    var returnTo = Position;
                    objectAddr += 4; // Destination is where the string starts, not its length
                    foreach (var pointerAddr in patches)
                    {
                        Position = pointerAddr;
                        Write(objectAddr);
                    }
                    Position = returnTo;

                    // Remove pending write
                    pendingStringWrites.Remove(obj);
                }
            }
            else
            {
                // Add object to pool
                objectPool.Add(obj, objectAddr);

                // Serialize object
                obj.Serialize(this);

                // Patch all pointers to this object, if applicable
                if (pendingWrites.TryGetValue(obj, out var patches))
                {
                    var returnTo = Position;
                    foreach (var pointerAddr in patches)
                    {
                        Position = pointerAddr;
                        Write(objectAddr);
                    }
                    Position = returnTo;

                    // Remove pending write
                    pendingWrites.Remove(obj);
                }
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new GameMakerSerializationException($"{e.Message}\nat {Position:X8} while writing object {typeof(T).FullName}", e);
        }
    }

    public void WriteGameMakerObjectPointer<T>(T obj) where T : GameMakerObject
    {
        if (EqualityComparer<T>.Default.Equals(obj, default))
        {
            Write(0x00000000u);
            return;
        }

        if (objectPool.TryGetValue(obj, out var objectAddress))
        {
            Write(objectAddress);
        }
        else
        {
            if (!pendingWrites.TryGetValue(obj, out var list))
            {
                list = [];
                pendingWrites.Add(obj, list);
            }
            list.Add(Position);
            Write(0xDEADC0DEu);
        }
    }

    public void WriteGameMakerString(GameMakerString obj)
    {
        if (obj == null)
        {
            Write(0x0000000u);
            return;
        }

        if (!pendingStringWrites.TryGetValue(obj, out var list))
        {
            list = [];
            pendingStringWrites.Add(obj, list);
        }
        list.Add(Position);
        Write(0xDEADC0DEu);
    }

    public void ThrowIfUnwrittenObjects()
    {
        if (pendingWrites.Count + pendingStringWrites.Count != 0)
        {
            var unwrittenObjects = pendingWrites.Concat(pendingStringWrites).ToList();
            throw new IOException("Found pointer targets that were never written:\n"
                                  + string.Join("\n", unwrittenObjects.Take(10).Select((x) => x.Key + " at " + string.Join(", ", x.Value.Select((y) => "0x" + y.ToString("X8", CultureInfo.InvariantCulture)))))
                                  + (unwrittenObjects.Count > 10
                                     ? "\n(and more, " + unwrittenObjects.Count + " total)"
                                     : ""));
        }
    }

    public void Align(int alignment)
    {
        while ((Position & (alignment - 1)) != 0)
        {
            Write((byte)0);
        }
    }

    public class WriteLengthOperation
    {
        private readonly GameMakerWriter writer;
        private readonly uint writePos;
        private uint? startPos;
        internal WriteLengthOperation(GameMakerWriter writer)
        {
            this.writer = writer;
            writePos = writer.Position;
            writer.Write(0xDEADC0DEu);
        }
        public void FromHere()
        {
            startPos = writer.Position;
        }
        public uint ToHere()
        {
            if (!startPos.HasValue)
                throw new InvalidOperationException("Forgot to call FromHere()");

            var endPos = writer.Position;
            writer.Position = writePos;
            var valueToWrite = endPos - startPos.Value;
            writer.Write(valueToWrite);
            writer.Position = endPos;
            return valueToWrite;
        }
    }

    public WriteLengthOperation WriteLengthHere()
    {
        return new WriteLengthOperation(this);
    }
}

public static class GameMakerIO
{
    public static GameMakerData Read(Stream stream, GameMakerReader.WarningHandlerDelegate? warningHandler = null,
                                                    GameMakerReader.MessageHandlerDelegate? messageHandler = null,
                                                    bool onlyGeneralInfo = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        GameMakerReader reader = new(stream, warningHandler, messageHandler, onlyGeneralInfo);
        var data = reader.ReadGameMakerData();
        reader.ThrowIfUnreadObjects();
        return data;
    }

    public static void Write(Stream stream, GameMakerData data, GameMakerWriter.MessageHandlerDelegate? messageHandler = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(data.FORM);
        WriteCore(stream, data, null, CancellationToken.None, messageHandler, reportDone: false);
    }

    /// <summary>
    /// Share of the progress range covered by the chunk loop; the rest is resolving references and flushing.
    /// </summary>
    internal const double ChunkPhaseShare = 0.95;

    /// <summary>
    /// Reads a data file on a thread pool thread. Progress is reported after each chunk and once more with fraction 1 when done.
    /// </summary>
    /// <exception cref="OperationCanceledException">The token was cancelled; checked between chunks and inside list loops.</exception>
    public static Task<GameMakerData> ReadAsync(Stream stream, IProgress<GameMakerProgress>? progress = null,
                                                CancellationToken cancellationToken = default,
                                                GameMakerReader.WarningHandlerDelegate? warningHandler = null,
                                                GameMakerReader.MessageHandlerDelegate? messageHandler = null,
                                                bool onlyGeneralInfo = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return Task.Run(() => ReadCore(stream, progress, cancellationToken, warningHandler, messageHandler, onlyGeneralInfo), cancellationToken);
    }

    /// <inheritdoc cref="ReadAsync(Stream, IProgress{GameMakerProgress}, CancellationToken, GameMakerReader.WarningHandlerDelegate, GameMakerReader.MessageHandlerDelegate, bool)"/>
    public static Task<GameMakerData> ReadAsync(string path, IProgress<GameMakerProgress>? progress = null,
                                                CancellationToken cancellationToken = default,
                                                GameMakerReader.WarningHandlerDelegate? warningHandler = null,
                                                GameMakerReader.MessageHandlerDelegate? messageHandler = null,
                                                bool onlyGeneralInfo = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return Task.Run(() =>
        {
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return ReadCore(stream, progress, cancellationToken, warningHandler, messageHandler, onlyGeneralInfo);
        }, cancellationToken);
    }

    private static GameMakerData ReadCore(Stream stream, IProgress<GameMakerProgress> progress, CancellationToken cancellationToken,
                                          GameMakerReader.WarningHandlerDelegate warningHandler,
                                          GameMakerReader.MessageHandlerDelegate messageHandler, bool onlyGeneralInfo)
    {
        cancellationToken.ThrowIfCancellationRequested();
        GameMakerReader reader = new(stream, warningHandler, messageHandler, onlyGeneralInfo)
        {
            CancellationToken = cancellationToken,
            Progress = progress
        };
        var data = reader.ReadGameMakerData();
        reader.ThrowIfUnreadObjects();
        progress?.Report(new GameMakerProgress(1.0, "Done"));
        return data;
    }

    /// <summary>
    /// Writes a data file on a thread pool thread to <paramref name="stream"/>. A cancelled write leaves the stream partly written;
    /// use the path overload for an all-or-nothing result.
    /// </summary>
    /// <exception cref="OperationCanceledException">The token was cancelled; checked between chunks and inside list loops.</exception>
    public static Task WriteAsync(Stream stream, GameMakerData data, IProgress<GameMakerProgress>? progress = null,
                                  CancellationToken cancellationToken = default,
                                  GameMakerWriter.MessageHandlerDelegate? messageHandler = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(data);
        return Task.Run(() => WriteCore(stream, data, progress, cancellationToken, messageHandler), cancellationToken);
    }

    /// <summary>
    /// Writes a data file to a temporary file next to <paramref name="path"/> and moves it over the target on success.
    /// A cancelled or failed write leaves an existing target untouched and removes the temporary file.
    /// </summary>
    /// <exception cref="OperationCanceledException">The token was cancelled; checked between chunks and inside list loops.</exception>
    public static Task WriteAsync(string path, GameMakerData data, IProgress<GameMakerProgress>? progress = null,
                                  CancellationToken cancellationToken = default,
                                  GameMakerWriter.MessageHandlerDelegate? messageHandler = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(data);
        return Task.Run(async () =>
        {
            await AtomicFile.WriteAsync(path, stream =>
            {
                WriteCore(stream, data, progress, cancellationToken, messageHandler, reportDone: false);
                cancellationToken.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            }).ConfigureAwait(false);
            progress?.Report(new GameMakerProgress(1.0, "Done"));
        }, cancellationToken);
    }

    private static void WriteCore(Stream stream, GameMakerData data, IProgress<GameMakerProgress> progress, CancellationToken cancellationToken,
                                  GameMakerWriter.MessageHandlerDelegate messageHandler, bool reportDone = true)
    {
        ArgumentNullException.ThrowIfNull(data.FORM);
        using var gate = data.Gate.BeginRead(cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        // A write fills the chunks' index dictionaries and the resource ids of the data, so two writes of one data object take turns.
        while (!Monitor.TryEnter(data.WriteSync, 50))
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            WriteLocked(stream, data, progress, cancellationToken, messageHandler, reportDone);
        }
        finally
        {
            Monitor.Exit(data.WriteSync);
        }
    }

    private static void WriteLocked(Stream stream, GameMakerData data, IProgress<GameMakerProgress> progress, CancellationToken cancellationToken,
                                    GameMakerWriter.MessageHandlerDelegate messageHandler, bool reportDone)
    {
        if (stream is not MemoryStream && stream.CanSeek && stream.CanWrite && stream.Position == 0 && TryWriteBuffered(stream, data, progress, cancellationToken, messageHandler))
        {
            if (reportDone)
                progress?.Report(new GameMakerProgress(1.0, "Done"));
            return;
        }

        GameMakerWriter writer = new(stream, messageHandler)
        {
            CancellationToken = cancellationToken,
            Progress = progress
        };
        writer.WriteGameMakerData(data);
        writer.ThrowIfUnwrittenObjects();
        writer.Flush(data);
        if (reportDone)
            progress?.Report(new GameMakerProgress(1.0, "Done"));
    }

    // The writer seeks back to fill in lengths and pointers, and a file stream drops its buffer on every seek (about four times slower).
    // Building the file in memory first and copying it once avoids that; a file too big for one buffer, or for the memory left, is written directly instead.
    private static bool TryWriteBuffered(Stream stream, GameMakerData data, IProgress<GameMakerProgress> progress, CancellationToken cancellationToken,
                                         GameMakerWriter.MessageHandlerDelegate messageHandler)
    {
        using MemoryStream buffer = new();
        try
        {
            WriteCore(buffer, data, progress, cancellationToken, messageHandler, reportDone: false);
        }
        catch (Exception ex) when (IsOutOfMemory(ex) || buffer.Length > MinBufferLimit && IsBufferLimit(ex))
        {
            return false;
        }

        stream.Write(buffer.GetBuffer(), 0, (int)buffer.Length);
        stream.Flush();
        return true;
    }

    /// <summary>Whether memory ran out, also when the reader or writer wrapped that in its own error.</summary>
    internal static bool IsOutOfMemory(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is OutOfMemoryException)
                return true;
        }
        return false;
    }

    // Below this size any other failure is a real write error, not the buffer running out of room.
    private const long MinBufferLimit = 1L << 30;

    // The in-memory buffer ends with an IOException ("stream was too long") or an out-of-memory error, possibly wrapped by the writer.
    private static bool IsBufferLimit(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is IOException or OutOfMemoryException)
                return true;
        }
        return false;
    }

    public static Dictionary<uint, GameMakerObject> GenerateOffsetMap(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        GameMakerReader reader = new(stream);
        reader.ReadGameMakerData();
        reader.ThrowIfUnreadObjects();
        return reader.GetOffsetMap();
    }
}
