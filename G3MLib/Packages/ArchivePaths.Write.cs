using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace G3MLib.Packages;

// Writing into ZIP and APK files.
public sealed partial class ArchivePaths
{
    // An archive with changes waiting in Root, and what the file was when they began.
    private sealed record Staged(string Archive, string Root, (long Length, DateTime Written, string Hash)? Stamp, bool Apk)
    {
        public HashSet<string> Targets { get; } = new(StringComparer.FromComparison(PathComparison));

        public HashSet<string>? Names { get; set; }

        public void CheckUnchanged()
        {
            if (ArchivePaths.Stamp(Archive) != Stamp)
                throw new IOException($"{Path.GetFileName(Archive)} changed while the operation ran, so nothing was written into it. Run the operation again.");
        }
    }

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static (long, DateTime, string)? Stamp(string file)
    {
        if (new FileInfo(file) is not { Exists: true } info) return null;
        using var stream = File.OpenRead(file);
        return (info.Length, info.LastWriteTimeUtc, ZipRewrite.DirectoryHash(stream));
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
    {
        if (Split(path, true) is not { } part || asFile && part.File == path) return path;
        var (file, password, entry) = part;
        while (true)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (password != null || !IsWritableArchive(file))
                throw new InvalidDataException("Only unencrypted ZIP and APK outputs are supported.");
            var apk = IsApkFile(file);
            file = ActualPath(file);
            var at = _outputs.FindIndex(o => o.Archive.Equals(file, PathComparison));
            if (at < 0)
            {
                at = _outputs.Count;
                _outputs.Add(new(file, Folder(), Stamp(file), apk));
            }
            else if (apk) _outputs[at] = _outputs[at] with { Apk = true };
            var root = _outputs[at].Root;
            var existingNames = _outputs[at].Names;
            if (existingNames is null && File.Exists(file))
            {
                using var stream = File.OpenRead(file);
                existingNames = _outputs[at].Names = ZipRewrite.Read(stream).Select(e => Normal(e.Name) + (e.Name.EndsWith('/') ? "/" : "")).ToHashSet(StringComparer.Ordinal);
            }
            var next = Split(entry, true, nested: true, existingNames);
            if (asFile && next?.File == entry) next = null;
            var name = next?.File ?? entry;
            if (name.Length > 0) name = Safe(name);
            if (existingNames is not null)
            {
                if (name.Length == 0 && !directory) name = Safe(SelectFile(existingNames.Where(n => !n.EndsWith('/')), file, null));
                else if (name.Length > 0) name = Spelled(existingNames, name);
            }
            else if (apk) throw new FileNotFoundException("An APK output needs an existing APK.");
            else if (name.Length == 0 && !directory) throw new InvalidDataException("Specify a file inside the new ZIP.");
            var target = Path.Join(root, name);
            var targets = _outputs[at].Targets;
            if (!targets.Add(name) && targets.TryGetValue(name, out var previous) && previous != name)
                throw new InvalidDataException($"The archive holds names that differ only by case, which this folder cannot keep: {name}");
            var createDir = directory && next is null ? target : Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(createDir)) Directory.CreateDirectory(createDir);
            if (next is null) return target;
            if (!File.Exists(target) && existingNames is not null && existingNames.Contains(name))
                File.Copy(Extract(file, null, name, false, null), target);
            (file, password, entry) = (target, next.Value.Password, next.Value.Entry);
        }
    }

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
        var (file, root, _, apk) = staged;
        cancellationToken.ThrowIfCancellationRequested();
        var changes = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(p =>
            {
                var name = Safe(Path.GetRelativePath(root, p));
                return staged.Targets.TryGetValue(name, out var requested) ? requested : name;
            }, StringComparer.Ordinal);
        if (changes.Count == 0) return;
        if (Path.GetDirectoryName(Path.GetFullPath(file)) is { } outDir) Directory.CreateDirectory(outDir);
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Open(temp, FileMode.CreateNew, FileAccess.ReadWrite))
            {
                var writer = new ZipRewrite(stream, alignStored: apk);
                byte[] comment = [];
                if (File.Exists(file))
                {
                    using var original = File.OpenRead(file);
                    var entries = ZipRewrite.Read(original, out comment);
                    var names = new HashSet<string>(StringComparer.Ordinal);
                    var duplicates = entries.Where(e => !e.Name.EndsWith('/') && !names.Add(Normal(e.Name))).Select(e => Normal(e.Name)).ToList();
                    // A file a program or script wrote with another case takes the place of the entry, not a second name beside it.
                    foreach (var written in changes.Keys.ToList())
                    {
                        if (Spelled(names, written) is var spelled && spelled != written && changes.Remove(written, out var source)) changes[spelled] = source;
                    }

                    if (duplicates.Exists(changes.ContainsKey)) throw new InvalidDataException("Duplicate archive entry.");

                    foreach (var entry in entries)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (apk && ApkPackage.IsSignature(entry.Name)) continue;
                        if (entry.Name.EndsWith('/') || !changes.Remove(Normal(entry.Name), out var replacement))
                            writer.Copy(original, entry, cancellationToken);
                        else if (IsLink((int)entry.ExternalAttributes))
                            throw new InvalidDataException("Archive links are not supported.");
                        else
                            writer.Add(entry.Name, replacement, entry.Method == 0, cancellationToken, entry);
                    }
                }
                foreach (var (name, source) in changes.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                    writer.Add(name, source, apk && ApkPackage.IsUncompressedExtension(name), cancellationToken);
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
}
