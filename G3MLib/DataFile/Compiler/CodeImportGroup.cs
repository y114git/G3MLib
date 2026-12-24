using G3MLib.Analyzer.Decompiler;
using G3MLib.DataFile.Decompiler;
using G3MLib.DataFile.Models;

namespace G3MLib.DataFile.Compiler;

/// <summary>
/// Context for managing groups of GML code import operations. Higher level than <see cref="Compiler.CompileGroup"/>.
/// </summary>
/// <remarks>
/// This is mainly provided for basic scripting convenience. More complex operations may require more manual work.
/// </remarks>
public sealed class CodeImportGroup
{
    /// <summary>
    /// Associated game data for this import code context.
    /// </summary>
    public GameMakerData Data { get; }

    // Created on first use so a group over data without a string table still constructs.
    private DataLookup Lookup => field ??= DataLookup.Build(Data);

    /// <summary>
    /// Associated global decompile context for this import code context.
    /// </summary>
    public GlobalDecompileContext GlobalContext { get; }

    /// <summary>
    /// Decompile settings to be used for any operations requiring decompilation.
    /// </summary>
    public IDecompileSettings DecompileSettings { get; }

    /// <summary>
    /// Whether this group will automatically create assets based on new code entry names, when necessary.
    /// </summary>
    /// <remarks>
    /// If a new code entry is created, and assets fail to be created due to ambiguity (particularly for
    /// object collision events), then an exception may be thrown. In those cases, code entries should
    /// be manually resolved first, instead.
    /// </remarks>
    public bool AutoCreateAssets { get; set; } = true;

    /// <summary>
    /// Whether a new global-script code entry should be registered as a global-init script.
    /// </summary>
    public bool AutoCreateGlobalInitScripts { get; set; } = true;

    /// <summary>
    /// Whether an exception will be thrown if a find and replace operation is a no-op.
    /// </summary>
    /// <remarks>
    /// <see langword="false"/> by default.
    /// </remarks>
    public bool ThrowOnNoOpFindReplace { get; set; }

    /// <summary>
    /// Whether code compiled before a global script declared a function follows it: such a call is linked to the script asset
    /// of the same name, which runs the declarations again and returns 0. After a successful compile it is linked to the function.
    /// </summary>
    /// <remarks>
    /// <see langword="true"/> by default. This changes instructions of code entries that are not queued, so turn it off when
    /// an import is undone by restoring only the queued entries.
    /// </remarks>
    public bool RelinkScriptCalls { get; set; } = true;

    /// <summary>
    /// Whether new object event actions are written the way GameMaker writes them, with an empty action name.
    /// </summary>
    /// <remarks>
    /// <see langword="false"/> by default, which names the action after its code entry.
    /// </remarks>
    public bool GameMakerEventActions { get; set; }

    /// <summary>
    /// This action will be called when main-thread operations should occur, and can be changed.
    /// </summary>
    /// <remarks>
    /// When the action is called, supplied action argument *must* be executed synchronously.
    /// That is, the action must return only after the argument callback has completed execution.
    /// </remarks>
    public Action<Action> MainThreadAction { get; set; } = static (f) => f();

    /// <summary>
    /// Macros available to every queued code entry, mapping a name to the GML expression it stands for.
    /// Macros declared with <c>#macro</c> in the queued code are added automatically and do not override these.
    /// </summary>
    /// <remarks>
    /// A macro is applied only where the name would otherwise be read as an instance variable, so a declared local
    /// of the same name wins. Use this for macros declared in code that is not part of the import.
    /// </remarks>
    public Dictionary<string, string> Macros { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Compile group being used by this context, if not null.
    /// </summary>
    internal CompileGroup CompileGroup { get; private set; }

    /// <summary>
    /// Set of code entries currently queued for compile on <see cref="CompileGroup"/>.
    /// </summary>
    internal HashSet<GameMakerCode> CompileQueuedCodeEntries { get; } = new(8);

    /// <summary>
    /// List of operations queued for import.
    /// </summary>
    private readonly List<ICodeImportOperation> _queuedOperations = new(8);

    /// <summary>
    /// Initializes a new code import context.
    /// </summary>
    /// <remarks>
    /// If <paramref name="globalContext"/> is not provided, a new global context will be created.
    /// If <paramref name="decompileSettings"/> is not provided, default settings will be used.
    /// </remarks>
    public CodeImportGroup(GameMakerData data, GlobalDecompileContext? globalContext = null, IDecompileSettings? decompileSettings = null)
    {
        ArgumentNullException.ThrowIfNull(data);

        Data = data;
        GlobalContext = globalContext ?? new(data);
        DecompileSettings = decompileSettings ?? new DecompileSettings();
        CompileGroup = new(Data, GlobalContext)
        {
            MainThreadAction = MainThreadAction
        };
    }

    /// <summary>
    /// Helper to link an existing code entry to a specific object event, creating event/action structures as necessary.
    /// </summary>
    /// <param name="obj">Object to link to.</param>
    /// <param name="code">Code entry to link.</param>
    /// <param name="type">Main event type to link to.</param>
    /// <param name="subtype">Event subtype to link to.</param>
    /// <param name="mainThreadAction">Action to call when creating new data, which may require being changed on the main thread.</param>
    /// <param name="emptyName">When set, new actions are written the way GameMaker writes code actions (library 1, id 603, kind 7, execute type 2, apply to self) with this empty name.</param>
    public static void LinkEvent(GameMakerGameObject obj, GameMakerCode code, EventType type, uint subtype, Action<Action> mainThreadAction, GameMakerString? emptyName = null)
    {
        GameMakerGameObject.EventAction NewAction() => emptyName is null
            ? new() { ActionName = code.Name, CodeId = code }
            : new() { LibID = 1, ID = 603, Kind = 7, ExeType = 2, Who = -1, ActionName = emptyName, CodeId = code };

        ArgumentNullException.ThrowIfNull(obj);
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(mainThreadAction);

        var eventType = checked((int)type);
        if ((uint)eventType >= obj.Events.Count)
            throw new ArgumentOutOfRangeException(nameof(type));

        var eventList = obj.Events[eventType] ??= [];
        var foundExisting = false;
        foreach (var @event in eventList)
        {
            if (@event?.EventSubtype != subtype)
            {
                // Not same subtype; skip
                continue;
            }

            @event.Actions ??= [];

            if (@event.Actions is [GameMakerGameObject.EventAction action])
            {
                // Event already exists; reroute action to the new code entry.
                action.ActionName = emptyName ?? code.Name;
                action.CodeId = code;
                foundExisting = true;
                break;
            }

            if (@event.Actions is [])
            {
                // Event already exists, but with no actions... create a new one.
                mainThreadAction(() => @event.Actions.Add(NewAction()));
                foundExisting = true;
                break;
            }

            // This shouldn't be possible, normally...
            throw new InvalidOperationException($"Multiple actions found for single event for \"{code.Name.Content}\"");
        }
        if (!foundExisting)
        {
            // Creating new event, as no existing one was found
            GameMakerGameObject.Event newEvent = new()
            {
                EventSubtype = subtype
            };
            mainThreadAction(() =>
            {
                newEvent.Actions.Add(NewAction());
                eventList.Add(newEvent);
            });
        }
    }

    // Separators used for event name parsing.
    private const string EventScriptPrefix = "gml_Script_";
    private const string EventGlobalScriptPrefix = "gml_GlobalScript_";
    private const string EventObjectPrefix = "gml_Object_";
    private const string EventCollisionSeparator = "_Collision_";

    /// <summary>
    /// Attempts to parse the collision event subtype for the given code entry name.
    /// </summary>
    /// <returns>True if succeeded, false otherwise.</returns>
    private bool TryParseCollisionEvent(string codeEntryName, int collisionSeparatorIndex, out ReadOnlySpan<char> objectName, out uint subtype)
    {
        objectName = default;
        subtype = 0;

        // Only supports parsing in 2.3+, where objects are easily distinguished.
        if (!Data.IsVersionAtLeast(2, 3))
        {
            return false;
        }

        // Make sure only one separator exists.
        if (codeEntryName.IndexOf(EventCollisionSeparator, collisionSeparatorIndex + EventCollisionSeparator.Length - 1, StringComparison.Ordinal) >= 0)
        {
            return false;
        }

        // Figure out object names, and make sure the one on the right-hand side already exists.
        objectName = codeEntryName.AsSpan(new Range(EventObjectPrefix.Length, collisionSeparatorIndex));
        if (objectName.Length <= 0)
        {
            return false;
        }
        var otherObjectName = codeEntryName.AsSpan(collisionSeparatorIndex + EventCollisionSeparator.Length);
        var otherObjectIndex = Data.GameObjects.IndexOfName(otherObjectName);
        if (otherObjectIndex < 0)
        {
            return false;
        }

        // Parsed successfully - use object index as the event subtype.
        subtype = (uint)otherObjectIndex;
        return true;
    }

    /// <summary>
    /// Finds or creates a code entry, given a code entry name.
    /// </summary>
    private GameMakerCode FindOrCreateCodeEntry(string codeEntryName)
    {
        // Try to find existing
        if (Data.Code.ByName(codeEntryName) is GameMakerCode existing)
        {
            if (existing.ParentEntry is not null)
            {
                throw new InvalidOperationException("Cannot import code into a child code entry");
            }
            return existing;
        }

        // Need to create a new entry!
        GameMakerString? newEntryName = null;
        GameMakerCode? newEntry = null;
        MainThreadAction(() =>
        {
            newEntryName = Lookup.GetOrAddString(codeEntryName);
            newEntry = GameMakerCode.CreateEmptyEntry(Data, newEntryName);
        });
        if (newEntryName is null || newEntry is null)
        {
            throw new InvalidOperationException($"{nameof(MainThreadAction)} did not execute synchronously!");
        }

        // If auto-creating assets is disabled, exit early
        if (!AutoCreateAssets)
        {
            return newEntry;
        }

        // Also create assets based on code entry name
        if (codeEntryName.StartsWith(EventScriptPrefix, StringComparison.Ordinal))
        {
            MainThreadAction(() =>
            {
                var scriptName = codeEntryName.AsSpan(EventScriptPrefix.Length);
                if (Data.Scripts.ByName(scriptName) is not GameMakerScript existingScript)
                {
                    // Create script, as one doesn't already exist
                    Data.Scripts.Add(new()
                    {
                        Name = Lookup.GetOrAddString(scriptName.ToString()),
                        Code = newEntry
                    });
                }
                else
                {
                    // Attach to existing script asset (in case of corruption)
                    existingScript.Code = newEntry;
                }
            });
        }
        else if (codeEntryName.StartsWith(EventGlobalScriptPrefix, StringComparison.Ordinal))
        {
            // Scan to see if there's a global init script with a matching (and presumably, invalid) code reference.
            GameMakerGlobalInit? existingGlobalInit = null;
            foreach (var globalInit in Data.GlobalInitScripts)
            {
                if (globalInit?.Code?.Name?.Content == codeEntryName)
                {
                    existingGlobalInit = globalInit;
                    break;
                }
            }
            if (existingGlobalInit is null && AutoCreateGlobalInitScripts)
            {
                MainThreadAction(() => Data.GlobalInitScripts.Add(new() { Code = newEntry }));
            }
            else
            {
                // Attach to existing global init entry (in case of corruption)
                existingGlobalInit?.Code = newEntry;
            }
        }
        else if (codeEntryName.StartsWith(EventObjectPrefix, StringComparison.Ordinal))
        {
            // Parse object event.
            // First, handle collision events, if applicable. (Only supported in GM 2.3+, when "_Collision_" is not in either object name.)
            var collisionSeparatorIndex = codeEntryName.IndexOf(EventCollisionSeparator, StringComparison.Ordinal);
            var containsCollisionSeparator = collisionSeparatorIndex >= 0;
            if (containsCollisionSeparator && TryParseCollisionEvent(codeEntryName, collisionSeparatorIndex, out var collisionObjectName, out var collisionSubtype))
            {
                // Create new object if necessary.
                var collisionObj = Data.GameObjects.ByName(collisionObjectName);
                if (collisionObj is null)
                {
                    var collisionObjectNameStr = collisionObjectName.ToString();
                    MainThreadAction(() =>
                    {
                        collisionObj = new()
                        {
                            Name = Lookup.GetOrAddString(collisionObjectNameStr)
                        };
                        Data.GameObjects.Add(collisionObj);
                    });
                }

                // Link code to object's event (and create one if necessary).
                LinkEvent(collisionObj, newEntry, EventType.Collision, collisionSubtype, MainThreadAction, GameMakerEventActions ? Lookup.GetOrAddString("") : null);

                // No more processing required.
                return newEntry;
            }

            // Not a collision event: Find positions of last two underscores in name.
            var lastUnderscore = codeEntryName.LastIndexOf('_');
            var secondLastUnderscore = codeEntryName.LastIndexOf('_', lastUnderscore - 1);
            if (lastUnderscore <= 0 || secondLastUnderscore <= 0)
            {
                if (containsCollisionSeparator)
                {
                    throw new InvalidOperationException($"Collision event cannot be automatically resolved; must attach to object manually ({codeEntryName})");
                }
                throw new InvalidOperationException($"Failed to parse object code entry name: \"{codeEntryName}\"");
            }

            // Extract object name, event type, and event subtype
            var eventType = codeEntryName.AsSpan(new Range(secondLastUnderscore + 1, lastUnderscore)) switch
            {
                "Create" => EventType.Create,
                "Destroy" => EventType.Destroy,
                "Alarm" => EventType.Alarm,
                "Step" => EventType.Step,
                "Collision" => throw new InvalidOperationException($"Collision event cannot be automatically resolved; must attach to object manually ({codeEntryName})"),
                "Keyboard" => EventType.Keyboard,
                "Mouse" => EventType.Mouse,
                "Other" => EventType.Other,
                "Draw" => EventType.Draw,
                "KeyPress" => EventType.KeyPress,
                "KeyRelease" => EventType.KeyRelease,
                "Trigger" => EventType.Trigger,
                "CleanUp" => EventType.CleanUp,
                "Gesture" => EventType.Gesture,
                "PreCreate" => EventType.PreCreate,
                _ => containsCollisionSeparator ?
                    throw new InvalidOperationException($"Collision event cannot be automatically resolved; must attach to object manually ({codeEntryName})") :
                    throw new InvalidOperationException($"Failed to parse object code entry name: \"{codeEntryName}\"")
            };
            if (!uint.TryParse(codeEntryName.AsSpan(lastUnderscore + 1), out var eventSubtype))
            {
                throw new InvalidOperationException($"Failed to parse object code entry name: \"{codeEntryName}\"");
            }

            // Create new object if necessary.
            var objectName = codeEntryName.AsSpan(new Range(EventObjectPrefix.Length, secondLastUnderscore));
            var obj = Data.GameObjects.ByName(objectName);
            if (obj is null)
            {
                var objectNameStr = objectName.ToString();
                MainThreadAction(() =>
                {
                    obj = new()
                    {
                        Name = Lookup.GetOrAddString(objectNameStr)
                    };
                    Data.GameObjects.Add(obj);
                });
            }

            // Link code to object's event (and create one if necessary).
            LinkEvent(obj, newEntry, eventType, eventSubtype, MainThreadAction, GameMakerEventActions ? Lookup.GetOrAddString("") : null);
        }

        return newEntry;
    }

    /// <summary>
    /// Decompiles an existing code entry to a string.
    /// </summary>
    internal string DecompileExistingCode(GameMakerCode code)
    {
        try
        {
            return new DecompileContext(GlobalContext, code, DecompileSettings).DecompileToString();
        }
        catch (DecompilerException ex)
        {
            throw new InvalidOperationException($"Failed to decompile {code.Name?.Content}", ex);
        }
    }

    /// <summary>
    /// Queues a code replace operation on this code import context.
    /// </summary>
    /// <param name="codeToModify">Existing (root) code entry to modify.</param>
    /// <param name="gmlCode">GML source code to compile as replacement code.</param>
    public void QueueReplace(GameMakerCode codeToModify, string gmlCode)
    {
        ArgumentNullException.ThrowIfNull(codeToModify);
        ArgumentNullException.ThrowIfNull(gmlCode);

        _queuedOperations.Add(new CodeReplaceOperation(codeToModify, gmlCode));
    }

    /// <summary>
    /// Queues a code append operation on this code import context.
    /// </summary>
    /// <remarks>
    /// Upon importing, the original code entry will first be decompiled,
    /// and then the code string will be appended (with a newline in between).
    /// </remarks>
    /// <param name="codeToModify">Existing (root) code entry to modify.</param>
    /// <param name="gmlCode">GML source code to append to a decompiled string of the original code.</param>
    public void QueueAppend(GameMakerCode codeToModify, string gmlCode)
    {
        ArgumentNullException.ThrowIfNull(codeToModify);
        ArgumentNullException.ThrowIfNull(gmlCode);

        _queuedOperations.Add(new CodeAppendOperation(codeToModify, gmlCode));
    }

    /// <summary>
    /// Queues a code prepend operation on this code import context.
    /// </summary>
    /// <remarks>
    /// Upon importing, the original code entry will first be decompiled,
    /// and then the code string will be prepended (with a newline in between).
    /// </remarks>
    /// <param name="codeToModify">Existing (root) code entry to modify.</param>
    /// <param name="gmlCode">GML source code to prepend to a decompiled string of the original code.</param>
    public void QueuePrepend(GameMakerCode codeToModify, string gmlCode)
    {
        ArgumentNullException.ThrowIfNull(codeToModify);
        ArgumentNullException.ThrowIfNull(gmlCode);

        _queuedOperations.Add(new CodePrependOperation(codeToModify, gmlCode));
    }

    /// <summary>
    /// Queues a find and replace operation on this code import context.
    /// </summary>
    /// <param name="codeToModify">Existing (root) code entry to modify.</param>
    /// <param name="search">Code to search for in decompilation.</param>
    /// <param name="replacement">String to replace all occurrences of <paramref name="search"/> with.</param>
    /// <param name="caseSensitive">Whether the search should be case sensitive or not.</param>
    public void QueueFindReplace(GameMakerCode codeToModify, string search, string replacement, bool caseSensitive = true)
    {
        ArgumentNullException.ThrowIfNull(codeToModify);
        ArgumentException.ThrowIfNullOrEmpty(search);
        ArgumentNullException.ThrowIfNull(replacement);

        _queuedOperations.Add(new CodeFindReplaceOperation(codeToModify, search.ReplaceLineEndings("\n"), replacement, false, caseSensitive, false));
    }

    /// <summary>
    /// Queues a find and replace operation on this code import context, where string contents are compared on a line-by-line basis,
    /// trimming whitespace at the beginning and end of each.
    /// </summary>
    /// <param name="codeToModify">Existing (root) code entry to modify.</param>
    /// <param name="search">Code to search for in decompilation.</param>
    /// <param name="replacement">String to replace all occurrences of <paramref name="search"/> with.</param>
    /// <param name="caseSensitive">Whether the search should be case sensitive or not.</param>
    public void QueueTrimmedLinesFindReplace(GameMakerCode codeToModify, string search, string replacement, bool caseSensitive = true)
    {
        ArgumentNullException.ThrowIfNull(codeToModify);
        ArgumentException.ThrowIfNullOrWhiteSpace(search);
        ArgumentNullException.ThrowIfNull(replacement);

        _queuedOperations.Add(new CodeFindReplaceOperation(codeToModify, search, replacement, false, caseSensitive, true));
    }

    /// <summary>
    /// Queues a regex find and replace operation on this code import context.
    /// </summary>
    /// <param name="codeToModify">Existing (root) code entry to modify.</param>
    /// <param name="search">Pattern to match against in decompilation.</param>
    /// <param name="replacement">String to replace all matches with.</param>
    /// <param name="caseSensitive">Whether the search should be case sensitive or not.</param>
    public void QueueRegexFindReplace(GameMakerCode codeToModify, string search, string replacement, bool caseSensitive = true)
    {
        ArgumentNullException.ThrowIfNull(codeToModify);
        ArgumentException.ThrowIfNullOrEmpty(search);
        ArgumentNullException.ThrowIfNull(replacement);

        _queuedOperations.Add(new CodeFindReplaceOperation(codeToModify, search, replacement, true, caseSensitive, false));
    }

    /// <summary>
    /// Queues a replace operation on this code import context.
    /// </summary>
    /// <param name="codeEntryName">Code entry that either already exists, or will be automatically created.</param>
    /// <param name="gmlCode">GML source code to compile as replacement code.</param>
    public void QueueReplace(string codeEntryName, string gmlCode)
    {
        ArgumentException.ThrowIfNullOrEmpty(codeEntryName);
        ArgumentNullException.ThrowIfNull(gmlCode);

        QueueReplace(FindOrCreateCodeEntry(codeEntryName), gmlCode);
    }

    /// <summary>
    /// Queues a code append operation on this code import context.
    /// </summary>
    /// <remarks>
    /// Upon importing, the original code entry will first be decompiled,
    /// and then the code string will be appended (with a newline in between).
    /// </remarks>
    /// <param name="codeEntryName">Code entry that either already exists, or will be automatically created.</param>
    /// <param name="gmlCode">GML source code to append to a decompiled string of the original code.</param>
    public void QueueAppend(string codeEntryName, string gmlCode)
    {
        ArgumentException.ThrowIfNullOrEmpty(codeEntryName);
        ArgumentNullException.ThrowIfNull(gmlCode);

        QueueAppend(FindOrCreateCodeEntry(codeEntryName), gmlCode);
    }

    /// <summary>
    /// Queues a code prepend operation on this code import context.
    /// </summary>
    /// <remarks>
    /// Upon importing, the original code entry will first be decompiled,
    /// and then the code string will be prepended (with a newline in between).
    /// </remarks>
    /// <param name="codeEntryName">Code entry that either already exists, or will be automatically created.</param>
    /// <param name="gmlCode">GML source code to prepend to a decompiled string of the original code.</param>
    public void QueuePrepend(string codeEntryName, string gmlCode)
    {
        ArgumentException.ThrowIfNullOrEmpty(codeEntryName);
        ArgumentNullException.ThrowIfNull(gmlCode);

        QueuePrepend(FindOrCreateCodeEntry(codeEntryName), gmlCode);
    }

    /// <summary>
    /// Queues a find and replace operation on this code import context.
    /// </summary>
    /// <param name="codeEntryName">Code entry that either already exists, or will be automatically created.</param>
    /// <param name="search">Code to search for in decompilation.</param>
    /// <param name="replacement">String to replace all occurrences of <paramref name="search"/> with.</param>
    /// <param name="caseSensitive">Whether the search should be case sensitive or not.</param>
    public void QueueFindReplace(string codeEntryName, string search, string replacement, bool caseSensitive = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(codeEntryName);
        ArgumentException.ThrowIfNullOrEmpty(search);
        ArgumentNullException.ThrowIfNull(replacement);

        QueueFindReplace(FindOrCreateCodeEntry(codeEntryName), search.ReplaceLineEndings("\n"), replacement, caseSensitive);
    }

    /// <summary>
    /// Queues a find and replace operation on this code import context, where string contents are compared on a line-by-line basis,
    /// trimming whitespace at the beginning and end of each.
    /// </summary>
    /// <param name="codeEntryName">Code entry that either already exists, or will be automatically created.</param>
    /// <param name="search">Code to search for in decompilation.</param>
    /// <param name="replacement">String to replace all occurrences of <paramref name="search"/> with.</param>
    /// <param name="caseSensitive">Whether the search should be case sensitive or not.</param>
    public void QueueTrimmedLinesFindReplace(string codeEntryName, string search, string replacement, bool caseSensitive = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(codeEntryName);
        ArgumentException.ThrowIfNullOrWhiteSpace(search);
        ArgumentNullException.ThrowIfNull(replacement);

        QueueTrimmedLinesFindReplace(FindOrCreateCodeEntry(codeEntryName), search, replacement, caseSensitive);
    }

    /// <summary>
    /// Queues a regex find and replace operation on this code import context.
    /// </summary>
    /// <param name="codeEntryName">Code entry that either already exists, or will be automatically created.</param>
    /// <param name="search">Pattern to match against in decompilation.</param>
    /// <param name="replacement">String to replace all matches with.</param>
    /// <param name="caseSensitive">Whether the search should be case sensitive or not.</param>
    public void QueueRegexFindReplace(string codeEntryName, string search, string replacement, bool caseSensitive = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(codeEntryName);
        ArgumentException.ThrowIfNullOrEmpty(search);
        ArgumentNullException.ThrowIfNull(replacement);

        QueueRegexFindReplace(FindOrCreateCodeEntry(codeEntryName), search, replacement, caseSensitive);
    }

    /// <summary>
    /// Performs all queued import operations, in order.
    /// </summary>
    /// <param name="throwOnFailedCompile">Whether to throw an exception on a failed compile.</param>
    /// <returns>Result from compilation.</returns>
    public CompileResult Import(bool throwOnFailedCompile = true)
    {
        var result = Run(CodeImportMode.Apply, null, default, true).Compile;

        // Handle errors
        if (!result.Successful && throwOnFailedCompile)
        {
            throw new InvalidOperationException("Compile errors occurred during code import:\n" + result.PrintAllErrors(true));
        }
        return result;
    }

    /// <summary>
    /// Performs all queued import operations and reports one result per operation. A failing operation does not stop the others.
    /// </summary>
    /// <remarks>
    /// <see cref="CodeImportMode.DryRun"/> compiles without linking, so nothing in <see cref="Data"/> changes, except entries and assets that queueing by name
    /// already created. A dry run checks every operation against the original code: an operation that follows another one on the same entry does not see its result.
    /// Cancelling throws <see cref="OperationCanceledException"/>; after a cancel in <see cref="CodeImportMode.Apply"/> the data may hold part of the operations, so discard it.
    /// </remarks>
    public CodeImportResult Import(CodeImportMode mode, IProgress<BatchProgress>? progress = null, CancellationToken cancellationToken = default) =>
        Run(mode, progress, cancellationToken, false);

    private CodeImportResult Run(CodeImportMode mode, IProgress<BatchProgress> progress, CancellationToken cancellationToken, bool strict)
    {
        List<ICodeImportOperation> operations = [.. _queuedOperations];
        _queuedOperations.Clear();
        if (mode == CodeImportMode.Stage)
        {
            var check = RunPass(operations, true, progress, cancellationToken, false);
            if (check.Operations.Any(operation => operation.Status == CodeOperationStatus.Failed))
            {
                return check with { Committed = false };
            }
        }
        return RunPass(operations, mode == CodeImportMode.DryRun, progress, cancellationToken, strict);
    }

    private CodeImportResult RunPass(List<ICodeImportOperation> operations, bool dryRun, IProgress<BatchProgress> progress, CancellationToken cancellationToken, bool strict)
    {
        var compile = CompileResult.SuccessfulResult;
        var results = new CodeOperationResult[operations.Count];
        List<int> pass = [];

        CodeOperationResult Make(int index, CodeOperationStatus status, string? message = null, int line = 0, int column = 0) =>
            new(operations[index].CodeEntry.Name?.Content, operations[index].Kind, status, message, line, column);

        // Compiles what is queued and assigns the compile errors to the operations of this pass.
        void Flush()
        {
            var passResult = dryRun ? CompileGroup.Check(cancellationToken) : CompileGroup.Compile(cancellationToken);
            Dictionary<string, CompileError> firstErrors = [];
            foreach (var error in passResult.Errors ?? [])
            {
                firstErrors.TryAdd(error.Code.Name?.Content ?? string.Empty, error);
            }
            foreach (var index in pass)
            {
                var entry = operations[index].CodeEntry.Name?.Content ?? string.Empty;
                results[index] = firstErrors.TryGetValue(entry, out var error)
                    ? Make(index, CodeOperationStatus.Failed, error.GenerateDetailedMessage(), error.Diagnostic.Span.StartLine, error.Diagnostic.Span.StartColumn)
                    : Make(index, CodeOperationStatus.Applied);
            }
            pass.Clear();
            CompileQueuedCodeEntries.Clear();
            compile = compile.CombineWith(passResult);
        }

        // Use a lower-level compile group with persisted linking lookups (as this may require multiple passes)
        try
        {
            CompileGroup = new(Data, GlobalContext)
            {
                PersistLinkingLookups = true,
                RelinkScriptCalls = RelinkScriptCalls,
                MainThreadAction = MainThreadAction
            };
            foreach (var macro in Macros)
            {
                CompileGroup.Macros[macro.Key] = macro.Value;
            }
            for (var i = 0; i < operations.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var operation = operations[i];

                // Force a compile pass if code entry is repeated (a dry run never links, so it cannot chain)
                if (!dryRun && CompileQueuedCodeEntries.Contains(operation.CodeEntry))
                {
                    Flush();
                }

                // Perform actual import
                CompileQueuedCodeEntries.Add(operation.CodeEntry);
                try
                {
                    if (operation.Import(this))
                    {
                        pass.Add(i);
                    }
                    else
                    {
                        results[i] = Make(i, CodeOperationStatus.NoMatch, "The text was not found");
                    }
                }
                catch (Exception ex) when (!strict && ex is not OperationCanceledException)
                {
                    results[i] = Make(i, CodeOperationStatus.Failed, ex.Message);
                }
                progress?.Report(new BatchProgress(i + 1, operations.Count, operation.CodeEntry.Name?.Content ?? string.Empty));
            }

            // Perform final compile if required
            if (CompileQueuedCodeEntries.Count > 0)
            {
                Flush();
            }
        }
        catch
        {
            // Clear queued code entries that were processed, when an exception is thrown
            CompileQueuedCodeEntries.Clear();
            throw;
        }
        finally
        {
            // The compile group only lives for one import
            CompileGroup = null;
        }

        var committed = !dryRun && compile.Successful;
        return new CodeImportResult(results, compile, committed);
    }
}

/// <summary>How queued import operations are run.</summary>
public enum CodeImportMode
{
    /// <summary>Compile and link every operation into the game data.</summary>
    Apply,

    /// <summary>Compile only. Nothing in the game data changes.</summary>
    DryRun,

    /// <summary>Dry run first, then apply only when no operation failed.</summary>
    Stage
}

/// <summary>Outcome of one queued import operation. In a dry run, Applied means the operation compiled and would apply.</summary>
public enum CodeOperationStatus
{
    Applied,
    NoMatch,
    Failed
}

/// <summary>Result of one queued operation. Line and column (one based) are set for compile errors.</summary>
public sealed record CodeOperationResult(string CodeEntry, string Operation, CodeOperationStatus Status, string Message, int Line, int Column);

/// <summary>Results of <see cref="CodeImportGroup.Import(CodeImportMode, IProgress{BatchProgress}, CancellationToken)"/>.</summary>
/// <param name="Operations">One entry per queued operation, in queue order.</param>
/// <param name="Compile">The combined compile result.</param>
/// <param name="Committed">True when the operations were written into the game data.</param>
public sealed record CodeImportResult(IReadOnlyList<CodeOperationResult> Operations, CompileResult Compile, bool Committed);
