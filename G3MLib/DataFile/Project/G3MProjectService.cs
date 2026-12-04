using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using G3MLib.DataFile.Compiler;
using G3MLib.Modding.Internal;

namespace G3MLib.DataFile.Project;

/// <summary>
/// Settings for <see cref="G3MProjectService.Export"/>.
/// </summary>
public sealed class G3MProjectOptions
{
    /// <summary>
    /// Project name; also the name of the <c>.g3mproj</c> file.
    /// </summary>
    public string Name { get; init; } = "Project";

    /// <summary>
    /// Full writes every resource. Delta writes only the resources named in <see cref="Only"/>.
    /// </summary>
    public ProjectExportMode Mode { get; init; } = ProjectExportMode.Full;

    /// <summary>
    /// Resource names to write per modding resource type (for example "Sprites"), used by delta mode.
    /// A type without an entry is skipped.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>> Only { get; init; }

    /// <summary>
    /// Resource names removed from the game, per modding resource type. They are recorded in the project file and
    /// removed from the data file on build. Null keeps the deletions already recorded in the project file.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>> Deleted { get; init; }
}

/// <summary>
/// Outcome of an export or a build.
/// </summary>
public sealed class G3MProjectResult
{
    /// <summary>Path of the project file (export) or of the written data file (build).</summary>
    public string Path { get; init; }

    /// <summary>Resources written (export) or imported (build).</summary>
    public int Resources { get; init; }

    /// <summary>Resources a build left untouched because their files match the export.</summary>
    public int Unchanged { get; init; }

    /// <summary>Non-fatal problems.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>
/// The native project format: a <c>.g3mproj</c> file plus one folder per resource, laid out like a GameMaker project.
/// </summary>
/// <remarks>
/// Resource files are produced and read by <see cref="ResourceExportService"/> and <see cref="ResourceImportService"/>,
/// so one serializer per resource type serves projects, the modding export and patches.
/// </remarks>
public static class G3MProjectService
{
    /// <summary>
    /// Newest project format version this library reads and the only one it writes.
    /// </summary>
    public const int FormatVersion = 1;

    /// <summary>
    /// File extension of the project file.
    /// </summary>
    public const string FileExtension = ".g3mproj";

    // Modding resource type, project folder. Texture page items are left out: they are derived from sprites and fonts.
    // Strings, variables, functions and UI layers come from ProjectDataTypes.
    private static readonly (string Type, string Folder)[] ResourceFolders =
    [
        ("Sprites", "sprites"), ("Backgrounds", "backgrounds"), ("Fonts", "fonts"), ("Sounds", "sounds"),
        ("Paths", "paths"), ("Tilesets", "tilesets"), ("Shaders", "shaders"), ("Timelines", "timelines"),
        ("GameObjects", "objects"), ("AnimationCurves", "animcurves"), ("ParticleSystemEmitters", "emitters"),
        ("ParticleSystems", "particles"), ("Sequences", "sequences"), ("Rooms", "rooms"), ("Extensions", "extensions"),
        ("Scripts", "scripts"), ("CodeEntries", "code"),
        ("EmbeddedTextures", "textures"), ("EmbeddedAudio", "audio"), ("EmbeddedImages", "images"),
        ("Strings", "strings"), ("Variables", "variables"), ("Functions", "functions"), ("UILayers", "uilayers"),
        ("GeneralInfo", "options/GeneralInfo"), ("Options", "options/Options"), ("GlobalScripts", "options/GlobalScripts"),
        ("Language", "options/Language"), ("FeatureFlags", "options/FeatureFlags"), ("Tags", "options/Tags"),
        ("FilterEffects", "options/FilterEffects"), ("AudioGroups", "options/AudioGroups"),
        ("TextureGroupInfo", "options/TextureGroupInfo")
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private static readonly string[] TextExtensions = [".json", ".gml", ".asm"];

    /// <summary>
    /// Writes <paramref name="data"/> as a project into <paramref name="projectDirectory"/>.
    /// </summary>
    /// <remarks>
    /// Resources are written into a staging folder and moved into place once all of them are done, so cancelling
    /// leaves the project folder exactly as it was (a folder this call created is removed again).
    /// Cancellation is honoured until the resources are written; moving them into place and writing the
    /// project file are not interrupted. A resource that cannot be exported is left out and reported in
    /// <see cref="G3MProjectResult.Warnings"/>.
    /// </remarks>
    /// <param name="data">Game data to write.</param>
    /// <param name="projectDirectory">Project folder; managed resource folders in it are replaced.</param>
    /// <param name="baseDataFilePath">Data file the data was read from, recorded as the project's base file (may be null).</param>
    /// <param name="options">Project name and mode.</param>
    /// <param name="progress">Receives the number of resources done, the total (complete once every type has started) and the name of the resource just written; may be null.</param>
    /// <param name="cancellationToken">Cancels the export.</param>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static G3MProjectResult Export(GameMakerData data, string projectDirectory, string? baseDataFilePath, G3MProjectOptions options,
        IProgress<BatchProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(options);
        if (options.Mode == ProjectExportMode.Delta && options.Only is null)
        {
            throw new ArgumentException("Delta mode needs the resources to write in Only", nameof(options));
        }
        return Write(data, new WriteRequest(projectDirectory, baseDataFilePath, options, false), progress, cancellationToken);
    }

    /// <summary>
    /// Writes only the resources named in <see cref="G3MProjectOptions.Only"/> into an existing project folder.
    /// </summary>
    /// <remarks>
    /// The files written for a resource are the ones <see cref="Export"/> writes for it, and the project file
    /// ends up identical to a full export of the same data, so a rename needs only the renamed resource and the
    /// resources that refer to it. Folders of other resources are not touched and their recorded hashes are kept,
    /// so a file edited by hand since the export still counts as changed on build. An existing resource whose
    /// folder name is in <c>Only</c> (the old name of a renamed resource, or a deleted one) is removed when the data
    /// no longer has it. Types whose files hold the whole list (strings, variables, functions) are rewritten
    /// when named in <c>Only</c>, whatever names are listed. A name that has several resources
    /// (<c>name__idxNNNN</c>) matches all of them. The project keeps its mode; <see cref="G3MProjectOptions.Mode"/> is ignored.
    /// Progress and cancellation work as in <see cref="Export"/>; a cancelled update leaves the folder as it was.
    /// </remarks>
    /// <returns>The result with <see cref="G3MProjectResult.Resources"/> set to the number of resources written.</returns>
    /// <exception cref="ProjectException">There is no project file named <see cref="G3MProjectOptions.Name"/> in the folder.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static G3MProjectResult Update(GameMakerData data, string projectDirectory, string? baseDataFilePath, G3MProjectOptions options,
        IProgress<BatchProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(options);
        if (options.Only is null)
        {
            throw new ArgumentException("Update needs the resources to write in Only", nameof(options));
        }
        return Write(data, new WriteRequest(projectDirectory, baseDataFilePath, options, true), progress, cancellationToken);
    }

    private sealed record WriteRequest(string ProjectDirectory, string? BaseDataFilePath, G3MProjectOptions Options, bool Update);

    private static G3MProjectResult Write(GameMakerData data, WriteRequest request, IProgress<BatchProgress> progress, CancellationToken cancellationToken)
    {
        var (projectDirectory, baseDataFilePath, options, update) = request;
        using var gate = data.Gate.BeginRead(cancellationToken: cancellationToken);
        projectDirectory = Path.GetFullPath(projectDirectory);
        var projectPath = Path.Join(projectDirectory, options.Name + FileExtension);
        var existing = ReadExisting(projectPath);
        if (update && existing is null)
        {
            throw new ProjectException($"There is no project file \"{projectPath}\" to update");
        }
        var filtered = update || options.Mode == ProjectExportMode.Delta;
        var createdDirectory = !Directory.Exists(projectDirectory);
        Directory.CreateDirectory(projectDirectory);
        List<string> warnings = [];
        HashSet<string> touched = [];
        var written = 0;
        var committed = false;

        var previousCulture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var staging = Path.Join(projectDirectory, ".staging-" + Guid.NewGuid().ToString("N"));
        var previousMinWorkers = 0;
        try
        {
            Directory.CreateDirectory(staging);
            // Types only read the model and write to their own staging folder, so they run side by side;
            // warnings are collected per type and added in type order to keep the output deterministic.
            var typeWarnings = new string[ResourceFolders.Length];
            // Most of the time goes into file writes that block on the file system, so the pool is allowed more threads than cores.
            ExportText.NormalizeForProject = true;
            ThreadPool.GetMinThreads(out previousMinWorkers, out var minIo);
            ThreadPool.SetMinThreads(Math.Max(previousMinWorkers, Environment.ProcessorCount * 6), minIo);
            // Inside a batch run an item that fails is reported as a Failed result and the rest of its type goes on.
            var items = BatchRun.Run(staging, progress, cancellationToken, () =>
                Parallel.For(0, ResourceFolders.Length, new ParallelOptions { CancellationToken = cancellationToken }, i =>
                {
                    var type = ResourceFolders[i].Type;
                    HashSet<string>? filter = null;
                    if (filtered)
                    {
                        if (!options.Only.TryGetValue(type, out var names))
                        {
                            return;
                        }
                        filter = [.. names];
                    }
                    var threadCulture = CultureInfo.CurrentCulture;
                    CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
                    try
                    {
                        ExportType(data, staging, baseDataFilePath ?? "", type, filter);
                    }
                    catch (Exception e) when (!ModdingCancellation.IsCancellation(e))
                    {
                        var partial = Path.Join(staging, TypeDirectoryName(type));
                        if (Directory.Exists(partial))
                        {
                            Directory.Delete(partial, true);
                        }
                        typeWarnings[i] = $"{type} was not exported: {e.Message}";
                    }
                    finally
                    {
                        CultureInfo.CurrentCulture = threadCulture;
                    }
                }));
            warnings.AddRange(typeWarnings.Where(w => w is not null));
            warnings.AddRange(items.Where(r => r.Kind == ResultKind.Failed).Select(r => $"{r.Name} was not exported: {r.Message}"));

            List<(string Target, string? Aside)> replaced = [];
            List<string> createdTargets = [];
            List<string> mergedTargets = [];
            try
            {
                foreach (var i in Enumerable.Range(0, ResourceFolders.Length))
                {
                    (var type, var folder) = ResourceFolders[i];
                    var target = Path.Join(projectDirectory, folder);
                    var exported = Path.Join(staging, TypeDirectoryName(type));
                    if (update)
                    {
                        if (typeWarnings[i] is null && options.Only.TryGetValue(type, out var names))
                        {
                            if (!Directory.Exists(target) && Directory.Exists(exported))
                            {
                                createdTargets.Add(target);
                            }
                            written += MergeUnits(exported, target, folder, names, touched, replaced);
                            mergedTargets.Add(target);
                        }
                        continue;
                    }
                    // A failed type keeps its old folder, and a delta export leaves types it did not export alone.
                    if (typeWarnings[i] is not null || (filtered && !options.Only.ContainsKey(type)))
                    {
                        continue;
                    }
                    // The old folder is renamed aside, not deleted, so a failed move can put it back.
                    string? aside = null;
                    if (Directory.Exists(target))
                    {
                        aside = target + ".old-" + Guid.NewGuid().ToString("N");
                    }
                    // Recorded before the move, so a failure inside it is rolled back too.
                    replaced.Add((target, aside));
                    if (aside is not null && !DirectoryMover.Move(target, aside))
                    {
                        // The old folder was copied whole but could not be removed. The new one cannot go in beside it, so remove it or abort.
                        DirectoryMover.Delete(target);
                    }
                    if (Directory.Exists(exported))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                        // False means the target is complete and a copy of it is left in the staging folder, which is removed at the end.
                        DirectoryMover.Move(exported, target);
                    }
                }
            }
            catch
            {
                RestoreReplaced(replaced);
                for (var i = createdTargets.Count - 1; i >= 0; i--)
                {
                    if (Directory.Exists(createdTargets[i]) && !Directory.EnumerateFileSystemEntries(createdTargets[i]).Any())
                    {
                        RemoveQuietly(createdTargets[i]);
                    }
                }
                throw;
            }
            committed = true;
            foreach (var (_, aside) in replaced)
            {
                if (aside is not null)
                {
                    RemoveQuietly(aside);
                }
            }
            // A full export has no folder for a type without resources; remove emptied folders only after asides are gone.
            foreach (var target in mergedTargets)
            {
                if (Directory.Exists(target) && !Directory.EnumerateFileSystemEntries(target).Any())
                {
                    RemoveQuietly(target);
                }
            }
        }
        finally
        {
            ExportText.NormalizeForProject = false;
            if (previousMinWorkers > 0)
            {
                ThreadPool.GetMinThreads(out _, out var restoreIo);
                ThreadPool.SetMinThreads(previousMinWorkers, restoreIo);
            }
            CultureInfo.CurrentCulture = previousCulture;
            if (Directory.Exists(staging))
            {
                try
                {
                    DirectoryMover.Delete(staging);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // a staging folder a scanner still holds must neither turn a finished export into a failure nor hide the error of a failed one
                }
            }
            if (createdDirectory && !committed && !Directory.EnumerateFileSystemEntries(projectDirectory).Any())
            {
                Directory.Delete(projectDirectory);
            }
        }

        var known = update
            ? existing.Resources.Where(r => !touched.Contains(r.Id.Path)).ToDictionary(r => r.Id.Path, r => (r.Id.Name, r.Hash), StringComparer.Ordinal)
            : null;
        ProjectFile project = new()
        {
            Name = options.Name,
            FormatVersion = FormatVersion,
            Mode = update ? existing.Mode : options.Mode == ProjectExportMode.Full ? "full" : "delta",
            BaseFile = update && baseDataFilePath is null ? existing.BaseFile : DescribeBaseFile(baseDataFilePath),
            Resources = ListResources(projectDirectory, data, known),
            Folders = existing?.Folders ?? [],
            Deleted = options.Deleted is null
                ? existing?.Deleted ?? []
                : [.. options.Deleted.OrderBy(d => d.Key, StringComparer.Ordinal)
                    .SelectMany(d => d.Value.Order(StringComparer.Ordinal).Select(name => new DeletedEntry(d.Key, name)))],
            ResourceOrder = CaptureResourceOrder(data),
            AudioGroups = [.. (data.AudioGroups ?? []).Select(g => new NamedEntry(g?.Name?.Content))],
            TextureGroups = [.. (data.TextureGroupInfo ?? []).Select(g => new NamedEntry(g?.Name?.Content))]
        };
        WriteProjectFile(projectPath, project);
        return new() { Path = projectPath, Resources = update ? written : project.Resources.Count, Warnings = warnings };
    }

    // Puts the folders or files that a failed export or update replaced back, newest first. Best effort: the error that caused the rollback is the one reported.
    // An aside entry is never deleted here, so one that could not be put back stays on disk as the only copy.
    internal static void RestoreReplaced(IReadOnlyList<(string Target, string? Aside)> replaced)
    {
        for (var i = replaced.Count - 1; i >= 0; i--)
        {
            var (target, aside) = replaced[i];
            try
            {
                if (aside is not null && !Path.Exists(aside))
                {
                    continue; // the old entry never left its place, so what is at the target is the old entry
                }
                if (Directory.Exists(target))
                {
                    DirectoryMover.Delete(target);
                }
                else if (File.Exists(target))
                {
                    File.Delete(target);
                }
                if (aside is not null)
                {
                    if (Path.GetDirectoryName(target) is { Length: > 0 } parent)
                    {
                        Directory.CreateDirectory(parent);
                    }
                    if (Directory.Exists(aside))
                    {
                        DirectoryMover.Move(aside, target);
                    }
                    else if (File.Exists(aside))
                    {
                        File.Move(aside, target);
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                LogService.Warning(e.Message);
            }
        }
    }

    private static void RemoveQuietly(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                DirectoryMover.Delete(path);
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogService.Warning(e.Message);
        }
    }

    private static int MergeUnits(string exported, string target, string folder, IReadOnlySet<string> names, HashSet<string> touched,
        List<(string Target, string? Aside)> replaced)
    {
        HashSet<string> safeNames = new(names.Select(ResourceExportService.SafeName).Concat(names.Select(ResourceExportService.LegacySafeName)), StringComparer.Ordinal);
        bool Matches(string candidate) => names.Contains(candidate) || safeNames.Contains(candidate);
        HashSet<string> movedAside = new(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        string? asideFolder = null;

        foreach (var unit in ListUnits(target))
        {
            var name = Path.GetFileName(unit);
            var index = name.LastIndexOf("__idx", StringComparison.Ordinal);
            var stem = File.Exists(unit) ? Path.GetFileNameWithoutExtension(name) : null;
            if (!Matches(name)
                && !(index > 0 && Matches(name[..index]))
                && !(stem is not null && Matches(stem))
                && !Path.Exists(Path.Join(exported, name)))
            {
                continue;
            }
            // Move replaced units aside so a failure later in the update can restore them. They go to a folder beside
            // the type folder, so one left behind by a failed delete is never listed as a resource.
            if (asideFolder is null)
            {
                asideFolder = target + ".old-" + Guid.NewGuid().ToString("N");
                Directory.CreateDirectory(asideFolder);
                // Listed as its own aside: a rollback deletes it after the units are back, a commit removes it with them
                replaced.Add((asideFolder, asideFolder));
            }
            var aside = Path.Join(asideFolder, name);
            replaced.Add((unit, aside));
            movedAside.Add(unit);
            if (Directory.Exists(unit))
            {
                if (!DirectoryMover.Move(unit, aside))
                {
                    DirectoryMover.Delete(unit);
                }
            }
            else
            {
                File.Move(unit, aside);
            }
            touched.Add($"{folder}/{name}");
        }
        var moved = 0;
        foreach (var unit in ListUnits(exported))
        {
            var name = Path.GetFileName(unit);
            var destination = Path.Join(target, name);
            if (!movedAside.Contains(destination))
            {
                replaced.Add((destination, null));
            }
            Directory.CreateDirectory(target);
            if (Directory.Exists(unit))
            {
                DirectoryMover.Move(unit, destination);
            }
            else
            {
                File.Move(unit, destination);
            }
            touched.Add($"{folder}/{name}");
            moved++;
        }
        return moved;
    }

    /// <summary>
    /// Rebuilds a data file from a project.
    /// </summary>
    /// <remarks>
    /// In a full project opened against its recorded base file, resources whose files are unchanged since the export
    /// are left as they are, so an untouched project rebuilds the base file byte for byte.
    /// Every other resource is imported over the base data.
    /// </remarks>
    /// <param name="projectFile">Path to the <c>.g3mproj</c> file.</param>
    /// <param name="baseDataFilePath">Data file to build on.</param>
    /// <param name="outputDataFilePath">Where to write the result.</param>
    /// <exception cref="ProjectException">When the project cannot be read or is newer than this library.</exception>
    public static G3MProjectResult Build(string projectFile, string baseDataFilePath, string outputDataFilePath)
    {
        projectFile = Path.GetFullPath(projectFile);
        var root = Path.GetDirectoryName(projectFile);
        var project = ReadExisting(projectFile) ?? throw new ProjectException($"Could not read project file \"{projectFile}\"");
        List<string> warnings = [];
        var baseVerified = false;
        if (project.BaseFile is { Md5: not null } recorded)
        {
            FileInfo info = new(baseDataFilePath);
            baseVerified = info.Length == recorded.Size && HashFile(baseDataFilePath) == recorded.Md5;
            if (!baseVerified)
            {
                warnings.Add($"The base data file \"{info.Name}\" differs from the one this project was exported from; " +
                             "all resources are imported over it instead of being rebuilt from the project.");
            }
        }

        var previousCulture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var staging = Path.Join(TempRoot.Path, "g3mproj-" + Guid.NewGuid().ToString("N"));
        try
        {
            var recordedHashes = project.Resources.ToDictionary(r => r.Id.Path, r => r.Hash, StringComparer.Ordinal);
            var skipUnchanged = baseVerified && project.Mode == "full";
            var unchanged = 0;
            Dictionary<string, List<string>> changed = new(StringComparer.Ordinal);
            foreach ((var type, var folder) in ResourceFolders)
            {
                foreach (var unit in ListUnits(Path.Join(root, folder)))
                {
                    var relative = $"{folder}/{Path.GetFileName(unit)}";
                    if (skipUnchanged && recordedHashes.TryGetValue(relative, out var hash) && hash == HashUnit(unit))
                    {
                        unchanged++;
                        continue;
                    }
                    if (!changed.TryGetValue(type, out var units))
                    {
                        changed[type] = units = [];
                    }
                    units.Add(unit);
                }
            }
            HashSet<string> present = [.. ResourceFolders.SelectMany(f => ListUnits(Path.Join(root, f.Folder)).Select(u => $"{f.Folder}/{Path.GetFileName(u)}"))];
            foreach (var missing in recordedHashes.Keys.Where(k => !present.Contains(k)))
            {
                warnings.Add($"\"{missing}\" is in the project file but missing on disk; it stays in the data file.");
            }

            using var data = ReadData(baseDataFilePath);
            // One scope for the whole build; the importers below take the same gate again inside it
            using var gate = data.Gate.BeginWrite();
            var imported = 0;
            foreach (var deleted in project.Deleted)
            {
                if (PatchService.DeleteResource(data, deleted.Type, deleted.Name))
                {
                    imported++;
                }
                else
                {
                    warnings.Add($"{deleted.Type} \"{deleted.Name}\" is recorded as deleted but was not found in the data file.");
                }
            }
            // The room order still points at a deleted room, which the writer cannot resolve.
            if (data.GeneralInfo?.RoomOrder is { } roomOrder)
            {
                for (var i = roomOrder.Count - 1; i >= 0; i--)
                {
                    if (!data.Rooms.Contains(roomOrder[i].Resource))
                    {
                        roomOrder.RemoveAt(i);
                    }
                }
            }
            using var audioStaging = ResourceImportService.BeginAudioGroupStaging();
            ResourceImportService.SetPatchFileSystem(null);
            ResourceImportService.SetDataPaths(baseDataFilePath, outputDataFilePath);
            // Strings first so strings added by other imports land after the project's own.
            foreach (var type in (string[])["Strings", .. ResourceTypeRegistry.ImportOrder, "UILayers", "Variables", "Functions"])
            {
                if (!changed.TryGetValue(type, out var units))
                {
                    continue;
                }
                var typeDirectory = Path.Join(staging, type);
                Directory.CreateDirectory(typeDirectory);
                foreach (var unit in units)
                {
                    CopyUnit(unit, Path.Join(typeDirectory, Path.GetFileName(unit)));
                }
                if (ProjectDataTypes.Handles(type))
                {
                    ProjectDataTypes.Import(type, data, typeDirectory);
                    imported += units.Count;
                    continue;
                }
                if (type == "CodeEntries")
                {
                    imported += ImportCode(data, typeDirectory, warnings);
                    continue;
                }
                var supported = false;
                IReadOnlyList<ItemResult> results;
                try
                {
                    results = BatchRun.Collect(() => supported = ResourceImportService.Import(type, data, typeDirectory));
                }
                catch (Exception e) when (e is not ProjectException && !ModdingCancellation.IsCancellation(e))
                {
                    throw new ProjectException($"{type} failed to import: {e.Message}", e);
                }
                if (!supported)
                {
                    warnings.Add($"No importer for {type}.");
                    continue;
                }
                var failed = results.Where(r => r.Kind == ResultKind.Failed).ToList();
                if (failed.Count > 0)
                {
                    throw new ProjectException($"{type} failed to import:\n" + string.Join('\n', failed.Select(r => $"{r.Name}: {r.Message}")));
                }
                var writtenCount = 0;
                var skippedCount = 0;
                foreach (var item in results)
                {
                    switch (item.Kind)
                    {
                        case ResultKind.Written:
                            writtenCount++;
                            break;
                        case ResultKind.Warning:
                            writtenCount++;
                            warnings.Add($"{type} \"{item.Name}\": {item.Message}");
                            break;
                        case ResultKind.Skipped:
                            skippedCount++;
                            warnings.Add($"{type} \"{item.Name}\" was skipped: {item.Message}");
                            break;
                    }
                }
                if (writtenCount > 0)
                {
                    imported += Math.Max(0, units.Count - skippedCount);
                }
                else if (skippedCount == 0)
                {
                    imported += units.Count;
                }
            }

            // Code order is left to the integrity repair, which keeps child entries valid.
            ApplyResourceOrder(data, project.ResourceOrder);
            if (imported > 0)
            {
                var integrity = DataIntegrityService.RepairAndValidate(data);
                warnings.AddRange(integrity.Errors);
            }

            AtomicFile.Write(outputDataFilePath, output => GameMakerIO.Write(output, data), createDirectory: true);
            audioStaging.Commit();
            return new() { Path = outputDataFilePath, Resources = imported, Unchanged = unchanged, Warnings = warnings };
        }
        finally
        {
            ResourceImportService.SetDataPaths(null, null);
            CultureInfo.CurrentCulture = previousCulture;
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, true);
            }
        }
    }

    /// <summary>
    /// Opens a project for an editor: reads the project file and returns its resource index. Resource folders are not read,
    /// so the time depends on the size of the project file only. Progress ends with fraction 1.
    /// </summary>
    /// <param name="projectFile">Path to the <c>.g3mproj</c> file.</param>
    /// <param name="progress">Receives progress reports; may be null.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <exception cref="ProjectException">When the project cannot be read or is newer than this library.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static Task<G3MProject> OpenAsync(string projectFile, IProgress<GameMakerProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectFile);
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.GetFullPath(projectFile);
            progress?.Report(new GameMakerProgress(0.0, "Project file"));
            var file = ReadExisting(path) ?? throw new ProjectException($"Could not read project file \"{path}\"");
            if (file.FormatVersion > FormatVersion)
            {
                throw new ProjectException($"Project format version {file.FormatVersion} is newer than the supported version {FormatVersion}");
            }
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new GameMakerProgress(0.5, "Resource index"));
            G3MProject project = new(file.Name, file.FormatVersion, file.Mode, Path.GetDirectoryName(path),
                file.BaseFile is { } b ? new G3MProjectBaseFile(b.Name, b.Size, b.Md5) : null,
                [.. file.Resources.Select(r => new G3MProjectResource(r.Id.Name, r.Id.Path, r.Type, r.Hash))],
                file.Folders,
                file.ResourceOrder.ToDictionary(p => p.Key, p => (IReadOnlyList<string>)p.Value, StringComparer.Ordinal),
                [.. file.AudioGroups.Select(g => g.Name)],
                [.. file.TextureGroups.Select(g => g.Name)]);
            progress?.Report(new GameMakerProgress(1.0, "Done"));
            return project;
        }, cancellationToken);
    }

    private static GameMakerData ReadData(string path)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return GameMakerIO.Read(stream);
    }

    // Name of the folder ResourceExportService creates for a type.
    private static string TypeDirectoryName(string type) => type;

    private static void ExportType(GameMakerData data, string directory, string baseDataFilePath, string type, HashSet<string> filter)
    {
        if (ProjectDataTypes.Handles(type))
        {
            ProjectDataTypes.Export(type, data, Path.Join(directory, type), filter);
            return;
        }
        if (filter is null)
        {
            ResourceExportService.ExportTypes(data, directory, baseDataFilePath, [type]);
            return;
        }
        switch (type)
        {
            case "Sprites": ResourceExportService.ExportSprites(data, directory, filter); break;
            case "Backgrounds": ResourceExportService.ExportBackgrounds(data, directory, filter); break;
            case "Fonts": ResourceExportService.ExportFonts(data, directory, filter); break;
            case "Sounds": ResourceExportService.ExportSounds(data, directory, baseDataFilePath, filter); break;
            case "Paths": ResourceExportService.ExportPaths(data, directory, filter); break;
            case "Tilesets": ResourceExportService.ExportTilesets(data, directory, filter); break;
            case "Shaders": ResourceExportService.ExportShaders(data, directory, filter); break;
            case "Timelines": ResourceExportService.ExportTimelines(data, directory, filter); break;
            case "GameObjects": ResourceExportService.ExportGameObjects(data, directory, filter); break;
            case "AnimationCurves": ResourceExportService.ExportAnimationCurves(data, directory, filter); break;
            case "ParticleSystemEmitters": ResourceExportService.ExportParticleSystemEmitters(data, directory, filter); break;
            case "ParticleSystems": ResourceExportService.ExportParticleSystems(data, directory, filter); break;
            case "Sequences": ResourceExportService.ExportSequences(data, directory, filter); break;
            case "Rooms": ResourceExportService.ExportRooms(data, directory, filter); break;
            case "Scripts": ResourceExportService.ExportScripts(data, directory, filter); break;
            case "FilterEffects": ResourceExportService.ExportFilterEffects(data, directory, filter); break;
            case "AudioGroups": ResourceExportService.ExportAudioGroups(data, directory, filter); break;
            case "CodeEntries": ResourceExportService.ExportCodeEntriesSelective(data, directory, filter); break;
            default: ResourceExportService.ExportTypes(data, directory, baseDataFilePath, [type]); break;
        }
    }

    // Any failure, a compile error included, stops the build as a ProjectException, also inside a batch run that would only collect it
    private static int ImportCode(GameMakerData data, string typeDirectory, List<string> warnings)
    {
        try
        {
            var failures = ResourceImportService.ImportCodeEntriesForProject(data, typeDirectory, warnings, out var imported);
            if (failures.Count > 0)
            {
                throw new ProjectException("Code entries failed to import:\n" + string.Join('\n', failures));
            }
            return imported;
        }
        catch (Exception e) when (e is not ProjectException && !ModdingCancellation.IsCancellation(e))
        {
            throw new ProjectException(e.Message, e);
        }
    }

    // A unit is one entry of a resource folder: a resource directory, or a single file for project-wide settings.
    private static List<string> ListUnits(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return [];
        }
        return [.. Directory.EnumerateFileSystemEntries(folder).Order(StringComparer.Ordinal)];
    }

    // Normalizes the text files of every unit and hashes the result; units are processed in parallel, the list keeps its order.
    // A unit that has an entry in known keeps its name and hash.
    private static List<ResourceEntry> ListResources(string projectDirectory, GameMakerData data, Dictionary<string, (string Name, string Hash)>? known = null)
    {
        List<(string Type, string Folder, string Unit)> units = [];
        foreach ((var type, var folder) in ResourceFolders)
        {
            units.AddRange(ListUnits(Path.Join(projectDirectory, folder)).Select(unit => (type, folder, unit)));
        }
        var codeNames = CodeEntryArchiveIdentity.DescribeEntriesByKey(data);
        Dictionary<string, string> uiLayerNames = new(StringComparer.Ordinal);
        if (data.FORM.UILR?.List is { } uiLayers)
        {
            foreach (var layer in uiLayers)
            {
                if (layer?.Name?.Content is { Length: > 0 } layerName)
                {
                    uiLayerNames.TryAdd(ResourceExportService.SafeName(layerName), layerName);
                }
            }
        }
        var entries = new (string Name, string Hash)[units.Count];
        Parallel.For(0, units.Count, i =>
        {
            var (type, folder, unit) = units[i];
            var unitName = Path.GetFileName(unit);
            var relative = $"{folder}/{unitName}";
            if (known is not null && known.TryGetValue(relative, out var existingEntry))
            {
                entries[i] = existingEntry;
                return;
            }
            var hash = HashUnit(unit, writeNormalized: true, out var recoveredName);
            var displayName = type switch
            {
                "CodeEntries" when codeNames.TryGetValue(unitName, out var descriptor) => descriptor.LogicalName,
                "UILayers" when uiLayerNames.TryGetValue(unitName, out var layerName) => layerName,
                _ => recoveredName ?? unitName
            };
            entries[i] = (displayName, hash);
        });
        return [.. units.Select((u, i) =>
        {
            var unitName = Path.GetFileName(u.Unit);
            return new ResourceEntry { Id = new(entries[i].Name, $"{u.Folder}/{unitName}"), Type = u.Type, Hash = entries[i].Hash };
        })];
    }

    private static string HashUnit(string unit) => HashUnit(unit, writeNormalized: false, out _);

    private static string HashUnit(string unit, bool writeNormalized, out string? recoveredName)
    {
        recoveredName = null;
        var isDirectory = Directory.Exists(unit);
        var unitName = Path.GetFileName(unit);
        var root = isDirectory ? unit : Path.GetDirectoryName(unit);
        var files = isDirectory ? Directory.EnumerateFiles(unit, "*", SearchOption.AllDirectories) : [unit];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in files.OrderBy(f => Path.GetRelativePath(root, f).Replace(Path.DirectorySeparatorChar, '/'), StringComparer.Ordinal))
        {
            var relativePath = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
            var name = Encoding.UTF8.GetBytes(relativePath);
            var isText = TextExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase);
            // Hash normalized text without rewriting files during Build; Export/Update normalizes in place.
            var content = isText
                ? (writeNormalized ? ProjectContext.NormalizeTextFile(file) : ProjectContext.NormalizeTextBytes(File.ReadAllBytes(file)))
                : File.ReadAllBytes(file);
            if (isDirectory && recoveredName is null && IsMetadataJson(unitName, relativePath))
            {
                recoveredName = TryReadJsonName(content);
            }
            hash.AppendData(BitConverter.GetBytes(name.Length));
            hash.AppendData(name);
            hash.AppendData(BitConverter.GetBytes(content.LongLength));
            hash.AppendData(content);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static bool IsMetadataJson(string unitName, string relativePath) =>
        relativePath.Equals(unitName + ".json", StringComparison.OrdinalIgnoreCase)
        || relativePath.Equals("object.json", StringComparison.OrdinalIgnoreCase)
        || relativePath.Equals("room.json", StringComparison.OrdinalIgnoreCase)
        || relativePath.Equals("font.json", StringComparison.OrdinalIgnoreCase)
        || relativePath.Equals("sprite_meta.json", StringComparison.OrdinalIgnoreCase);

    private static string? TryReadJsonName(ReadOnlySpan<byte> utf8Json)
    {
        try
        {
            Utf8JsonReader reader = new(utf8Json, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }
                var isName = reader.ValueTextEquals("name"u8);
                if (!reader.Read())
                {
                    break;
                }
                if (isName && reader.TokenType == JsonTokenType.String)
                {
                    var value = reader.GetString();
                    return string.IsNullOrEmpty(value) ? null : value;
                }
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    reader.Skip();
                }
            }
        }
        catch (JsonException)
        {
            // Not valid JSON: no stored name, so the folder name is used
            return null;
        }
        return null;
    }

    private static void CopyUnit(string unit, string destination)
    {
        if (File.Exists(unit))
        {
            File.Copy(unit, destination, true);
            return;
        }
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(unit, "*", SearchOption.AllDirectories))
        {
            var target = Path.Join(destination, Path.GetRelativePath(unit, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            File.Copy(file, target, true);
        }
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(MD5.HashData(stream));
    }

    private static BaseFileInfo DescribeBaseFile(string path)
    {
        if (path is null || !File.Exists(path))
        {
            return null;
        }
        return new() { Name = Path.GetFileName(path), Size = new FileInfo(path).Length, Md5 = HashFile(path) };
    }

    private static ProjectFile ReadExisting(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path), null, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip }) as JsonObject
                ?? throw new ProjectException($"Project file \"{path}\" is not valid: the root is not an object");
            return Migrate(node, path).Deserialize<ProjectFile>(JsonOptions);
        }
        catch (JsonException e)
        {
            throw new ProjectException($"Project file \"{path}\" is not valid: {e.Message}", e);
        }
    }

    // Upgrades an older project file one version at a time. Add an entry keyed by the version it upgrades from
    // when FormatVersion is raised; version 1 is the first, so there is nothing to migrate yet.
    private static readonly Dictionary<int, Func<JsonObject, JsonObject>> Migrations = [];

    private static JsonObject Migrate(JsonObject project, string path)
    {
        var version = project["formatVersion"]?.GetValue<int>() ?? 0;
        if (version > FormatVersion)
        {
            throw new ProjectException($"Project \"{path}\" uses format version {version}, which is newer than the version {FormatVersion} this library supports. Update G3MLib to open it.");
        }
        while (version < FormatVersion)
        {
            if (!Migrations.TryGetValue(version, out var migrate))
            {
                throw new ProjectException($"Project \"{path}\" has an unknown format version {version}; versions before {FormatVersion} cannot be migrated.");
            }
            project = migrate(project);
            version++;
            project["formatVersion"] = version;
        }
        return project;
    }

    private static void WriteProjectFile(string path, ProjectFile project)
    {
        AtomicFile.Write(path, stream => stream.Write(Utf8NoBom.GetBytes(JsonSerializer.Serialize(project, JsonOptions) + "\n")));
    }

    private sealed record ResourceList(string Type, Func<List<string>> Names, Action<IReadOnlyList<string>> Apply);

    private static ResourceList Entry<T>(string type, IList<T> list) where T : GameMakerNamedResource
    {
        return new(type, () => [.. list.Select(x => x?.Name?.Content)], order => ApplyOrder(list, order));
    }

    private static IEnumerable<ResourceList> ResourceLists(GameMakerData data)
    {
        if (data.Sprites is { } sprites) yield return Entry("Sprites", sprites);
        if (data.Backgrounds is { } backgrounds) yield return Entry("Backgrounds", backgrounds);
        if (data.Paths is { } paths) yield return Entry("Paths", paths);
        if (data.Scripts is { } scripts) yield return Entry("Scripts", scripts);
        if (data.Fonts is { } fonts) yield return Entry("Fonts", fonts);
        if (data.GameObjects is { } objects) yield return Entry("GameObjects", objects);
        if (data.Timelines is { } timelines) yield return Entry("Timelines", timelines);
        if (data.Rooms is { } rooms) yield return Entry("Rooms", rooms);
        if (data.Shaders is { } shaders) yield return Entry("Shaders", shaders);
        if (data.Extensions is { } extensions) yield return Entry("Extensions", extensions);
        if (data.AudioGroups is { } audioGroups) yield return Entry("AudioGroups", audioGroups);
        if (data.Sounds is { } sounds) yield return Entry("Sounds", sounds);
        if (data.AnimationCurves is { } curves) yield return Entry("AnimationCurves", curves);
        if (data.Sequences is { } sequences) yield return Entry("Sequences", sequences);
        if (data.ParticleSystems is { } particles) yield return Entry("ParticleSystems", particles);
        if (data.FORM.UILR?.List is { } uiLayers) yield return Entry("UILayers", uiLayers);
    }

    private static Dictionary<string, List<string>> CaptureResourceOrder(GameMakerData data)
    {
        Dictionary<string, List<string>> order = new(StringComparer.Ordinal);
        foreach (var list in ResourceLists(data))
        {
            var names = list.Names();
            if (names.Count > 0)
            {
                order[list.Type] = names;
            }
        }
        return order;
    }

    private static void ApplyResourceOrder(GameMakerData data, Dictionary<string, List<string>> order)
    {
        foreach (var list in ResourceLists(data))
        {
            if (order.TryGetValue(list.Type, out var names))
            {
                list.Apply(names);
            }
        }
    }

    // Moves named entries into the recorded order; entries not in the record keep their relative order at the end.
    // Lists with unnamed or duplicate names are left alone because their entries cannot be matched.
    private static void ApplyOrder<T>(IList<T> list, IReadOnlyList<string> order) where T : GameMakerNamedResource
    {
        Dictionary<string, T> byName = new(StringComparer.Ordinal);
        foreach (var item in list)
        {
            var name = item?.Name?.Content;
            if (name is null || !byName.TryAdd(name, item))
            {
                return;
            }
        }
        HashSet<string> placed = new(StringComparer.Ordinal);
        List<T> sorted = [];
        foreach (var name in order)
        {
            if (name is not null && byName.TryGetValue(name, out var item) && placed.Add(name))
            {
                sorted.Add(item);
            }
        }
        sorted.AddRange(list.Where(item => !placed.Contains(item.Name.Content)));
        if (sorted.SequenceEqual(list))
        {
            return;
        }
        list.Clear();
        foreach (var item in sorted)
        {
            list.Add(item);
        }
    }

    private sealed class ProjectFile
    {
        public string ResourceType { get; set; } = "G3MProject";

        public string Name { get; set; }

        public int FormatVersion { get; set; }

        public string Mode { get; set; } = "full";

        public BaseFileInfo BaseFile { get; set; }

        public List<ResourceEntry> Resources { get; set; } = [];

        [JsonPropertyName("Folders")]
        public List<string> Folders { get; set; } = [];

        public List<DeletedEntry> Deleted { get; set; } = [];

        public Dictionary<string, List<string>> ResourceOrder { get; set; } = [];

        [JsonPropertyName("AudioGroups")]
        public List<NamedEntry> AudioGroups { get; set; } = [];

        [JsonPropertyName("TextureGroups")]
        public List<NamedEntry> TextureGroups { get; set; } = [];
    }

    private sealed class BaseFileInfo
    {
        public string Name { get; set; }

        public long Size { get; set; }

        public string Md5 { get; set; }
    }

    private sealed class ResourceEntry
    {
        public ResourceId Id { get; set; }

        public string Type { get; set; }

        public string Hash { get; set; }
    }

    private sealed record ResourceId(string Name, string Path);

    private sealed record NamedEntry(string Name);

    private sealed record DeletedEntry(string Type, string Name);
}
