using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using ICSharpCode.SharpZipLib.BZip2;
using SharpCompress.Archives;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Common;
using SharpCompress.Readers;
using SharpCompress.Writers.SevenZip;

namespace G3MLib.Packages;

// Writing into archives.
public sealed partial class ArchivePaths
{
    // An archive with changes waiting in Root, and what the file was when they began.
    private sealed record Staged(string Archive, string FormatPath, string Root, (long Length, DateTime Written, string Hash)? Stamp, bool Apk)
    {
        public HashSet<string> Targets { get; } = new(StringComparer.FromComparison(PathComparison));
        public Dictionary<string, string> Renamed { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Removed { get; } = new(StringComparer.Ordinal);

        public HashSet<string>? Names { get; set; }
        public (string Name, bool Link)[] Entries { get; set; } = [];

        public void CheckUnchanged()
        {
            if (ArchivePaths.Stamp(Archive, FormatPath) != Stamp)
                throw new IOException($"{Path.GetFileName(Archive)} changed while the operation ran, so nothing was written into it. Run the operation again.");
        }
    }

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static (long, DateTime, string)? Stamp(string file, string formatPath)
    {
        if (new FileInfo(file) is not { Exists: true } info) return null;
        using var stream = File.OpenRead(file);
        var hash = IsZipFamily(formatPath) ? ZipRewrite.DirectoryHash(stream) : Convert.ToHexString(SHA256.HashData(stream));
        return (info.Length, info.LastWriteTimeUtc, hash);
    }

    // The path as the disk spells it, so two spellings of one file count as one.
    private static string ActualPath(string path)
    {
        var full = Path.GetFullPath(path);
        var current = Path.GetPathRoot(full) ?? "";
        foreach (var part in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var next = Path.Join(current, part);
            if (Path.Exists(next))
            {
                try
                {
                    var names = Directory.EnumerateFileSystemEntries(current).Select(Path.GetFileName).ToList();
                    if (!names.Contains(part) && names.Find(n => string.Equals(n, part, StringComparison.OrdinalIgnoreCase)) is { } spelled)
                        next = Path.Join(current, spelled);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // the folder cannot be listed: the name stays as written
                }
            }

            current = next;
        }

        return File.Exists(current) && new FileInfo(current).ResolveLinkTarget(returnFinalTarget: true) is { } target ? target.FullName : current;
    }

    // An entry name with each part spelled as the archive already has it: the exact name first, then the only one that differs by case.
    private static string Spelled(IReadOnlyCollection<string> names, string wanted)
    {
        if (names.Contains(wanted)) return wanted;
        if (Match(names, wanted) is { } match) return match;
        var spelled = new List<string>();
        foreach (var part in wanted.Split('/'))
        {
            var prefix = string.Concat(spelled.Select(done => done + "/"));
            var children = names.Where(n => n.StartsWith(prefix, StringComparison.Ordinal)).Select(n => n[prefix.Length..].Split('/')[0]);
            spelled.Add(Match(children, part) ?? part);
        }

        return string.Join('/', spelled);
    }

    /// <summary>
    /// Where to write what <paramref name="path"/> names. Inside an archive that is a temporary place, which <see cref="CommitAsync()"/> puts
    /// into the archive. With <paramref name="asFile"/> an archive named alone is the file to write.
    /// </summary>
    public string Output(string path, bool directory = false, bool asFile = false)
        => ResolveOutput(path, directory, asFile, out _);

    private string ResolveOutput(string path, bool directory, bool asFile, out Staged? staged, List<string>? editCopies = null)
    {
        staged = null;
        if (Split(path, true) is not { } part || asFile && part.File == path) return path;
        var (file, password, entry) = part;
        while (true)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (password != null || !IsWritableArchive(file))
                throw new InvalidDataException("This archive format or encryption does not support writing.");
            var formatPath = file;
            var apk = IsApkFile(file);
            file = ActualPath(file);
            var at = _outputs.FindIndex(o => o.Archive.Equals(file, PathComparison));
            if (at < 0)
            {
                at = _outputs.Count;
                _outputs.Add(new(file, formatPath, Folder(), Stamp(file, formatPath), apk));
            }
            else if (apk) _outputs[at] = _outputs[at] with { Apk = true };
            staged = _outputs[at];
            var root = staged.Root;
            var existingNames = staged.Names;
            if (existingNames is null && File.Exists(file))
            {
                try
                {
                    staged.Entries = ReadOutputEntries(file, formatPath).ToArray();
                    existingNames = staged.Names = staged.Entries.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
                }
                catch (Exception e) when (IsPasswordError(e) || e is ArchiveOperationException)
                {
                    throw new InvalidDataException("The archive cannot be updated.", e);
                }
            }
            var next = Split(entry, true, nested: true, existingNames);
            if (asFile && next?.File == entry) next = null;
            var name = next?.File ?? entry;
            if (editCopies is not null && name.Length == 0) throw new FileNotFoundException("Specify an existing archive entry.");
            if (name.Length > 0) name = Safe(name);
            if (existingNames is not null)
            {
                if (name.Length == 0 && !directory) name = Safe(SelectFile(existingNames.Where(n => !n.EndsWith('/')), file, null));
                else if (name.Length > 0) name = Spelled(existingNames, name);
            }
            else if (apk) throw new FileNotFoundException("An APK output needs an existing APK.");
            else if (name.Length == 0 && !directory) throw new InvalidDataException("Specify a file inside the new archive.");
            var target = Path.Join(root, name);
            var targets = staged.Targets;
            if ((editCopies is null || next is not null) && !targets.Add(name) && targets.TryGetValue(name, out var previous) && previous != name)
                throw new InvalidDataException($"The archive holds names that differ only by case, which this folder cannot keep: {name}");
            var createDir = directory && next is null ? target : Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(createDir)) Directory.CreateDirectory(createDir);
            if (next is null) return target;
            if (!File.Exists(target) && existingNames is not null && existingNames.Contains(name))
            {
                File.Copy(Extract(file, null, name, false, null), target);
                editCopies?.Add(target);
            }
            (file, password, entry) = (target, next.Value.Password, next.Value.Entry);
        }
    }

    private static string EntryPath(string name) => Normal(name) + (name.EndsWith('/') ? "/" : "");

    private static bool IsSevenZip(string path) => path.EndsWith(".7z", StringComparison.OrdinalIgnoreCase);

    private static bool IsWritableTar(string path) =>
        path.EndsWith(".tar", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".tar.bz2", StringComparison.OrdinalIgnoreCase);

    private static Stream TarStream(string path, Stream source, bool writing)
    {
        if (path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
            return new GZipStream(source, writing ? CompressionMode.Compress : CompressionMode.Decompress);
        if (path.EndsWith(".tar.bz2", StringComparison.OrdinalIgnoreCase))
            return writing ? new BZip2OutputStream(source) : new BZip2InputStream(source);
        return source;
    }

    private static bool TarFile(TarEntry entry) =>
        entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile;

    private IEnumerable<(string Name, bool Link)> ReadOutputEntries(string file, string formatPath)
    {
        using var stream = File.OpenRead(file);
        if (IsSevenZip(formatPath))
        {
            using var archive = SevenZipArchive.OpenArchive(stream, new ReaderOptions());
            foreach (var entry in archive.Entries)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                if (entry.IsEncrypted || entry.IsSplitAfter || entry is SevenZipArchiveEntry { IsAnti: true })
                    throw new InvalidDataException("Cannot update encrypted, split or differential 7z archives.");
                var name = Safe(entry.Key ?? "") + (entry.IsDirectory ? "/" : "");
                yield return (name, SevenZipLink(entry));
            }
            yield break;
        }

        if (!IsWritableTar(formatPath))
        {
            foreach (var entry in ZipRewrite.Read(stream)) yield return (EntryPath(entry.Name), IsLink((int)entry.ExternalAttributes));
            yield break;
        }

        using var content = TarStream(formatPath, stream, false);
        using var reader = new TarReader(content);
        while (reader.GetNextEntry() is { } entry)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var name = Normal(entry.Name) + (entry.EntryType == TarEntryType.Directory ? "/" : "");
            yield return (name, entry.EntryType is TarEntryType.HardLink or TarEntryType.SymbolicLink);
        }
    }

    /// <summary>Removes an existing entry or folder and its contents when the archive is committed.</summary>
    public void Remove(string path) => EditEntry(path, null);

    /// <summary>Moves an existing entry or folder on commit. The new name is relative to the root of its archive.</summary>
    public void Rename(string path, string newName) => EditEntry(path, Safe(newName));

    private void EditEntry(string path, string? destination)
    {
        var count = _outputs.Count;
        var copies = new List<string>();
        try
        {
            var target = ResolveOutput(path, false, true, out var staged, copies);
            if (staged?.Names is null) throw new FileNotFoundException("Specify an existing archive entry.");
            EditEntry(staged, Safe(Path.GetRelativePath(staged.Root, target)), destination);
        }
        catch
        {
            _outputs.RemoveRange(count, _outputs.Count - count);
            foreach (var copy in copies) File.Delete(copy);
            throw;
        }
    }

    private static void EditEntry(Staged staged, string source, string? destination)
    {
        if (staged.Names is not { } names)
            throw new FileNotFoundException("Specify an existing archive entry.");
        var prefix = source + "/";
        var selected = staged.Entries.Where(e =>
            e.Name.Equals(source, StringComparison.OrdinalIgnoreCase) || e.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (selected.Length == 0) throw new FileNotFoundException("The archive entry does not exist.");
        // A write to the old name that was asked for earlier would bring the entry back.
        if (staged.Targets.Any(name => name.Equals(source, StringComparison.OrdinalIgnoreCase) || name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException($"The archive entry is already being written: {source}");
        var selectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folder = selected.Any(e => e.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        var outside = names.Except(selected.Select(e => e.Name), StringComparer.Ordinal)
            .Where(name => !staged.Removed.Contains(name))
            .Select(name => staged.Renamed.GetValueOrDefault(name, name))
            .Concat(staged.Targets)
            .Concat(Directory.EnumerateFiles(staged.Root, "*", SearchOption.AllDirectories).Select(file => Safe(Path.GetRelativePath(staged.Root, file))))
            .ToArray();
        if (folder && destination is not null && destination.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Cannot move an archive folder inside itself.");

        var edits = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, link) in selected)
        {
            if (!selectedNames.Add(name) || folder && !name.StartsWith(prefix, StringComparison.Ordinal) ||
                staged.Removed.Contains(name) || staged.Renamed.ContainsKey(name))
                throw new InvalidDataException($"Ambiguous archive entry: {source}");
            if (link)
                throw new InvalidDataException("Archive links are not supported.");
            if (destination is null) continue;
            var moved = destination + name[source.Length..];
            var movedFile = moved.TrimEnd('/');
            if (outside.Any(existing => Conflicts(existing, movedFile) || folder && Conflicts(existing, destination)) ||
                staged.Apk && ApkPackage.IsSignature(moved))
                throw new InvalidDataException($"The archive already has an entry at {destination}, or that name is reserved.");
            edits.Add(name, moved);
        }

        if (destination is null) staged.Removed.UnionWith(selected.Select(entry => entry.Name));
        else foreach (var (name, moved) in edits) staged.Renamed.Add(name, moved);
    }

    private static bool Conflicts(string existing, string destination)
    {
        var name = existing.TrimEnd('/');
        return name.Equals(destination, StringComparison.OrdinalIgnoreCase) ||
            (!existing.EndsWith('/') && destination.StartsWith(name + "/", StringComparison.OrdinalIgnoreCase)) ||
            name.StartsWith(destination + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool SevenZipLink(IEntry entry) => entry.LinkTarget is not null || IsLink(TryGetAttrib(entry) ?? 0)
        || ((TryGetAttrib(entry) ?? 0) & 0x400) != 0;

    /// <summary>Puts the staged files into their archives. An archive that another program or operation changed meanwhile is left as it is.</summary>
    public Task CommitAsync() => CommitAsync(_cancellationToken);

    /// <summary>
    /// <see cref="CommitAsync()"/> with a token of its own, to keep what was finished before the operation was cancelled.
    /// </summary>
    public async Task CommitAsync(CancellationToken cancellationToken)
    {
        var locks = new List<FileStream>();
        try
        {
            // Every archive is checked under its lock before the first one is written. The order keeps two operations from waiting for each other.
            foreach (var staged in _outputs.OrderBy(o => o.Archive, StringComparer.OrdinalIgnoreCase))
            {
                locks.Add(await LockAsync(staged.Archive, cancellationToken).ConfigureAwait(false));
                staged.CheckUnchanged();
            }

            foreach (var staged in _outputs.AsEnumerable().Reverse()) await WriteAsync(staged, SigningKey, cancellationToken).ConfigureAwait(false);
            _outputs.Clear();
        }
        finally
        {
            foreach (var held in locks) await held.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Existing archive entries at their staging paths, for choosing unused output names.</summary>
    public IEnumerable<string> ExistingOutputs()
    {
        foreach (var staged in _outputs)
        {
            if (staged.Names is null) continue;
            foreach (var name in staged.Names)
                yield return Path.Join(staged.Root, name.Replace('/', Path.DirectorySeparatorChar));
        }
    }

    // A sharing violation on Windows; elsewhere the error number of a lock that another holds.
    internal static bool IsHeld(IOException e) =>
        e.HResult == (OperatingSystem.IsWindows() ? unchecked((int)0x80070020) : OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() ? 11 : 35);

    // Held while an archive is checked and replaced, also against other processes. The lock file stays: deleting it would let two hold it.
    private static async Task<FileStream> LockAsync(string archive, CancellationToken cancellationToken)
    {
        var key = PathComparison == StringComparison.OrdinalIgnoreCase ? archive.ToUpperInvariant() : archive;
        var file = Path.Join(TempRoot.Path, "g3m-lock-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
        while (true)
        {
            try
            {
                return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException e) when (IsHeld(e))
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task WriteAsync(Staged staged, Func<string>? signingKey, CancellationToken cancellationToken)
    {
        var (file, formatPath, root, _, apk) = staged;
        cancellationToken.ThrowIfCancellationRequested();
        var changes = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(p =>
            {
                var name = Safe(Path.GetRelativePath(root, p));
                return staged.Targets.TryGetValue(name, out var requested) ? requested : name;
            }, StringComparer.Ordinal);
        if (changes.Count == 0 && staged.Removed.Count == 0 && staged.Renamed.Count == 0) return;
        if (Path.GetDirectoryName(Path.GetFullPath(file)) is { } outDir) Directory.CreateDirectory(outDir);
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (IsWritableTar(formatPath)) await WriteTarAsync(staged, temp, changes, cancellationToken).ConfigureAwait(false);
            else if (IsSevenZip(formatPath)) await WriteSevenZipAsync(staged, temp, changes, cancellationToken).ConfigureAwait(false);
            else using (var stream = File.Open(temp, FileMode.CreateNew, FileAccess.ReadWrite))
            {
                var writer = new ZipRewrite(stream, alignStored: apk);
                byte[] comment = [];
                if (File.Exists(file))
                {
                    using var original = File.OpenRead(file);
                    var entries = ZipRewrite.Read(original, out comment);
                    MatchChanges(staged, changes, entries.Select(e => EntryPath(e.Name)));

                    foreach (var entry in entries)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var name = EntryPath(entry.Name);
                        if (staged.Removed.Contains(name) || apk && ApkPackage.IsSignature(name)) continue;
                        var moved = staged.Renamed.GetValueOrDefault(name);
                        if (entry.Name.EndsWith('/') || !changes.Remove(moved ?? name, out var replacement))
                            writer.Copy(original, entry, cancellationToken, moved);
                        else if (IsLink((int)entry.ExternalAttributes))
                            throw new InvalidDataException("Archive links are not supported.");
                        else
                            writer.Add(moved ?? entry.Name, replacement, entry.Method == 0, cancellationToken, moved is null ? entry : ZipRewrite.Renamed(entry, moved));
                    }
                }
                foreach (var (name, source) in changes.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                    if (!apk || !ApkPackage.IsSignature(name)) writer.Add(name, source, apk && ApkPackage.IsUncompressedExtension(name), cancellationToken);
                writer.Finish(comment);
            }
            if (apk)
            {
                var pem = signingKey?.Invoke() ?? throw new InvalidOperationException("Choose an APK signing key.");
                await ApkPackage.SignAsync(temp, pem, cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (!OperatingSystem.IsWindows() && File.Exists(file)) File.SetUnixFileMode(temp, File.GetUnixFileMode(file));
            staged.CheckUnchanged();
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, file, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private static void MatchChanges(Staged staged, Dictionary<string, string> changes, IEnumerable<string> entries)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var duplicates = entries
            .Where(name => !name.EndsWith('/') && !staged.Removed.Contains(name))
            .Select(name => staged.Renamed.GetValueOrDefault(name, name))
            .Where(name => !names.Add(name)).ToList();
        // A file written with another case takes the place of the entry already there.
        foreach (var written in changes.Keys.ToList())
            if (Spelled(names, written) is var spelled && spelled != written && changes.Remove(written, out var source)) changes[spelled] = source;
        if (duplicates.Exists(changes.ContainsKey)) throw new InvalidDataException("Duplicate archive entry.");
    }

    private static async Task WriteTarAsync(Staged staged, string temp, Dictionary<string, string> changes, CancellationToken cancellationToken)
    {
        var compressed = IsCompressedTar(staged.FormatPath);
        using var stream = new FileStream(compressed ? temp + ".tar" : temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            4096, compressed ? FileOptions.DeleteOnClose : FileOptions.None);
        using (var writer = new TarWriter(stream, leaveOpen: true)) WriteTarEntries(writer, staged, changes, cancellationToken);
        if (!compressed) return;
        stream.Position = 0;
        using var output = File.Open(temp, FileMode.CreateNew);
        using var content = TarStream(staged.FormatPath, output, true);
        await stream.CopyToAsync(content, cancellationToken).ConfigureAwait(false);
    }

    private static void WriteTarEntries(TarWriter writer, Staged staged, Dictionary<string, string> changes, CancellationToken cancellationToken)
    {
        if (File.Exists(staged.Archive))
        {
            using var input = File.OpenRead(staged.Archive);
            using var unpacked = TarStream(staged.FormatPath, input, false);
            using var reader = new TarReader(unpacked);
            MatchChanges(staged, changes, staged.Names ?? []);
            var replaced = new HashSet<string>(StringComparer.Ordinal);
            while (reader.GetNextEntry() is { } entry)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Normal(entry.Name) + (entry.EntryType == TarEntryType.Directory ? "/" : "");
                if (staged.Removed.Contains(name)) continue;
                if (staged.Renamed.TryGetValue(name, out var moved)) entry.Name = name = moved;
                if (replaced.Contains(name)) throw new InvalidDataException("Duplicate archive entry.");
                if (changes.Remove(name, out var replacement))
                {
                    if (!TarFile(entry)) throw new InvalidDataException("Only regular archive files can be replaced.");
                    replaced.Add(name);
                    using var file = File.OpenRead(replacement);
                    entry.DataStream = file;
                    writer.WriteEntry(entry);
                }
                else writer.WriteEntry(entry);
            }
        }

        foreach (var (name, source) in changes.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var file = File.OpenRead(source);
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = file });
        }
    }

    private static async Task WriteSevenZipAsync(Staged staged, string temp, Dictionary<string, string> changes, CancellationToken cancellationToken)
    {
        using var output = File.Open(temp, FileMode.CreateNew);
        await using var writer = new SevenZipWriter(output, new SevenZipWriterOptions(CompressionType.LZMA2));
        if (File.Exists(staged.Archive))
        {
            using var input = File.OpenRead(staged.Archive);
            using var archive = SevenZipArchive.OpenArchive(input, new ReaderOptions());
            MatchChanges(staged, changes, archive.Entries.Select(entry => Normal(entry.Key ?? "") + (entry.IsDirectory ? "/" : "")));
            using var reader = archive.ExtractAllEntries();
            while (reader.MoveToNextEntry())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = reader.Entry;
                var name = Normal(entry.Key ?? "") + (entry.IsDirectory ? "/" : "");
                if (staged.Removed.Contains(name)) continue;
                if (SevenZipLink(entry)) throw new InvalidDataException("Cannot rewrite a 7z archive with links.");
                name = staged.Renamed.GetValueOrDefault(name, name);
                if (entry.IsDirectory)
                    await writer.WriteDirectoryAsync(name, entry.LastModifiedTime, cancellationToken).ConfigureAwait(false);
                else
                {
                    using Stream content = changes.Remove(name, out var replacement) ? File.OpenRead(replacement) : reader.OpenEntryStream();
                    await writer.WriteAsync(name, content, entry.LastModifiedTime, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        foreach (var (name, source) in changes.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var content = File.OpenRead(source);
            await writer.WriteAsync(name, content, null, cancellationToken).ConfigureAwait(false);
        }
    }
}
