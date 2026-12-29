using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SharpCompress.Archives;
using SharpCompress.Archives.GZip;
using SharpCompress.Archives.Rar;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Archives.Tar;
using SharpCompress.Archives.Zip;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace G3MLib.Packages;

public sealed partial class ArchivePaths
{
    private readonly record struct ExtractPlan(string File, string? Password, string Root, string RootFull, string Wanted, bool Directory, string Prefix, bool IsData);

    private List<string> ListArchiveEntries(string file, string? password) =>
        RunWithPassword(file, password, pw => ReadNames(file, pw));

    private string ExtractWithPassword(string file, string? password, string wanted, bool directory, Func<string, bool>? filter) =>
        RunWithPassword(file, password, pw => Extract(file, pw, wanted, directory, filter));

    private T RunWithPassword<T>(string file, string? password, Func<string?, T> action)
    {
        var effectivePassword = password ?? _knownPasswords.GetValueOrDefault(file);
        var fromPath = password is not null;
        while (true)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var result = action(effectivePassword);
                if (effectivePassword is not null) _knownPasswords[file] = effectivePassword;
                return result;
            }
            catch (Exception e) when (IsPasswordError(e))
            {
                if (effectivePassword is not null)
                {
                    if (!fromPath) _knownPasswords.Remove(file);
                    throw new InvalidDataException("Incorrect archive password.");
                }
                effectivePassword = Password?.Invoke(Path.GetFileName(file))
                    ?? throw new InvalidDataException("Archive password required.");
            }
        }
    }

    private static bool IsPasswordError(Exception e) =>
        e is CryptographicException
        || e is InvalidFormatException && e.Message.Contains("password", StringComparison.OrdinalIgnoreCase)
        || e.Message.Contains("password", StringComparison.OrdinalIgnoreCase)
        || e.Message.Contains("encrypted", StringComparison.OrdinalIgnoreCase)
        || e.Message.Contains("crypt", StringComparison.OrdinalIgnoreCase);

    private static IArchive OpenTypedArchive(string file, Stream source, ReaderOptions options)
    {
        if (IsZipFamily(file)) return ZipArchive.OpenArchive(source, options);
        if (file.EndsWith(".7z", StringComparison.OrdinalIgnoreCase)) return SevenZipArchive.OpenArchive(source, options);
        if (file.EndsWith(".rar", StringComparison.OrdinalIgnoreCase)) return RarArchive.OpenArchive(source, options);
        if (file.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)) return TarArchive.OpenArchive(source, options);
        if (IsSingleGzip(file)) return GZipArchive.OpenArchive(source, options);
        return ArchiveFactory.OpenArchive(source, options);
    }

    private static int? TryGetAttrib(IEntry entry)
    {
        try { return entry.Attrib; }
        catch (NotImplementedException) { return null; }
    }

    private string? SafeEntryName(string file, IEntry entry)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        if (entry.LinkTarget != null || ((uint)(TryGetAttrib(entry) ?? 0) & 0xf0000000u) == 0xa0000000u)
            throw new InvalidDataException("Archive links are not supported.");
        if (entry.IsDirectory) return null;
        var key = entry.Key;
        if (string.IsNullOrEmpty(key) && IsSingleGzip(file)) key = Path.GetFileNameWithoutExtension(file);
        return Safe(key ?? "");
    }

    private List<string> ReadNames(string file, string? password)
    {
        var options = new ReaderOptions { Password = password };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>();
        void Index(IEntry entry)
        {
            if (SafeEntryName(file, entry) is not { } name) return;
            if (!seen.Add(name)) throw new InvalidDataException("Duplicate archive entry.");
            list.Add(name);
        }

        if (IsCompressedTar(file))
        {
            using var reader = ReaderFactory.OpenReader(file, options);
            while (reader.MoveToNextEntry()) Index(reader.Entry);
        }
        else
        {
            using var source = File.OpenRead(file);
            using var archive = OpenTypedArchive(file, source, options);
            foreach (var entry in archive.Entries) Index(entry);
        }
        return list;
    }

    private long AvailableFreeSpace(string root)
    {
        if (FreeSpaceProvider is not null) return FreeSpaceProvider(root);
        var pathRoot = Path.GetPathRoot(Path.GetFullPath(root))
            ?? throw new IOException("Could not determine drive for temporary extraction folder.");
        return new DriveInfo(pathRoot).AvailableFreeSpace;
    }

    private string ResolveWanted(HashSet<string> names, string file, string wanted, bool directory, Func<string, bool>? filter)
    {
        if (wanted.Length > 0) wanted = Safe(wanted);
        if (directory && wanted.Length > 0)
        {
            var length = wanted.Length;
            return Match(names.Where(n => n.Length > length && n[length] == '/').Select(n => n[..length]), wanted)
                ?? throw new DirectoryNotFoundException("Archive folder not found.");
        }
        if (directory) return wanted;
        return wanted.Length == 0 ? SelectFile(names, file, filter) : Match(names, wanted) ?? throw new FileNotFoundException("Archive entry not found.");
    }

    private string Extract(string file, string? password, string wanted, bool directory, Func<string, bool>? filter)
    {
        var root = Folder();
        var rootFull = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
        var options = new ReaderOptions { Password = password };
        var names = new HashSet<string>(StringComparer.Ordinal);
        var compressedTar = IsCompressedTar(file);
        using var source = compressedTar ? null : File.OpenRead(file);
        using var archive = source is null ? null : OpenTypedArchive(file, source, options);

        if (archive is not null)
        {
            foreach (var entry in archive.Entries)
                if (SafeEntryName(file, entry) is { } name && !names.Add(name))
                    throw new InvalidDataException("Duplicate archive entry.");
        }
        else
        {
            using var reader = ReaderFactory.OpenReader(file, options);
            while (reader.MoveToNextEntry())
                if (SafeEntryName(file, reader.Entry) is { } name && !names.Add(name))
                    throw new InvalidDataException("Duplicate archive entry.");
        }

        wanted = ResolveWanted(names, file, wanted, directory, filter);
        var prefix = directory ? (wanted.Length == 0 ? "" : wanted + "/") : wanted[..(wanted.LastIndexOf('/') + 1)];
        var plan = new ExtractPlan(file, password, root, rootFull, wanted, directory, prefix, IsDataFileName(wanted));

        if (archive is not null)
        {
            if (IsZipFamily(file) && password is not null && archive.Entries.Any(e => e.IsEncrypted))
            {
                ExtractZipWithSharpZipLib(plan, password);
                return Path.Join(root, wanted);
            }
            foreach (var entry in archive.Entries) SaveEntry(plan, entry, entry.OpenEntryStream);
        }
        else
        {
            using var reader = ReaderFactory.OpenReader(file, options);
            while (reader.MoveToNextEntry()) SaveEntry(plan, reader.Entry, reader.OpenEntryStream);
        }
        return Path.Join(root, wanted);
    }

    private void SaveEntry(ExtractPlan plan, IEntry entry, Func<Stream> open)
    {
        if (SafeEntryName(plan.File, entry) is not { } name || !ShouldExtract(plan, name)) return;
        if (entry.IsEncrypted && plan.Password is null) throw new InvalidDataException("Archive password required.");
        if (!TryPrepareTarget(plan, name, out var target)) return;
        var available = AvailableFreeSpace(plan.Root);
        if (entry.Size > 0 && entry.Size > available)
            throw new IOException("Not enough disk space to extract the archive.");
        try
        {
            using var input = open();
            CopyBounded(input, target, available, IsSingleGzip(plan.File) ? 0 : entry.Size);
        }
        catch (Exception e) when (entry.IsEncrypted && plan.Password is not null && e is not OperationCanceledException && e is not IOException)
        {
            throw new InvalidDataException("Incorrect archive password.", e);
        }
    }

    private void ExtractZipWithSharpZipLib(ExtractPlan plan, string password)
    {
        using var zip = new ICSharpCode.SharpZipLib.Zip.ZipFile(plan.File) { Password = password };
        foreach (ICSharpCode.SharpZipLib.Zip.ZipEntry entry in zip)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (((uint)entry.ExternalFileAttributes & 0xf0000000u) == 0xa0000000u)
                throw new InvalidDataException("Archive links are not supported.");
            if (entry.IsDirectory) continue;
            var name = Safe(entry.Name);
            if (!ShouldExtract(plan, name) || !TryPrepareTarget(plan, name, out var target)) continue;
            var available = AvailableFreeSpace(plan.Root);
            if (entry.Size > 0 && entry.Size > available)
                throw new IOException("Not enough disk space to extract the archive.");
            try
            {
                using var input = zip.GetInputStream(entry);
                CopyBounded(input, target, available, entry.Size);
            }
            catch (Exception e) when (e is not OperationCanceledException && e is not IOException)
            {
                throw new InvalidDataException("Incorrect archive password.", e);
            }
        }
    }

    private static bool ShouldExtract(ExtractPlan plan, string name) =>
        name.StartsWith(plan.Prefix, StringComparison.Ordinal)
        && (plan.Directory || name == plan.Wanted || (plan.IsData && !IsDataFileName(name) && !IsArchive(name)));

    private static bool TryPrepareTarget(ExtractPlan plan, string name, out string target)
    {
        target = Path.GetFullPath(Path.Join(plan.Root, name));
        if (!target.StartsWith(plan.RootFull, StringComparison.Ordinal))
            throw new InvalidDataException("Unsafe archive path.");
        if (File.Exists(target) && name != plan.Wanted) return false;
        if (Path.GetDirectoryName(target) is { } parent) Directory.CreateDirectory(parent);
        return true;
    }

    private void CopyBounded(Stream input, string target, long available, long expectedSize)
    {
        using var output = File.Open(target, FileMode.CreateNew, FileAccess.Write);
        var buffer = new byte[81920];
        int read;
        while ((read = input.Read(buffer)) > 0)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (expectedSize > 0 && output.Length + read > expectedSize)
                throw new InvalidDataException("Archive entry exceeds its declared size.");
            if ((available -= read) < 0)
                throw new IOException("Not enough disk space to extract the archive.");
            output.Write(buffer, 0, read);
        }
        if (expectedSize > 0 && output.Length != expectedSize)
            throw new InvalidDataException("Incomplete archive entry.");
    }

    public string Output(string path, bool directory = false)
    {
        if (Split(path, true) is not { } part) return path;
        var (file, password, entry) = part;
        for (var check = (file, password, entry); ;)
        {
            if (check.password != null || !IsWritableArchive(check.file))
                throw new InvalidDataException("Only unencrypted ZIP and APK outputs are supported.");
            if (Split(check.entry, true, nested: true) is not { } nextCheck) break;
            check = nextCheck;
        }

        while (true)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var apk = IsApkFile(file);
            var root = _outputs.Find(o => o.Archive == file).Root;
            if (root == null)
            {
                root = Folder();
                _outputs.Add((file, root));
            }
            var next = Split(entry, true, nested: true);
            var name = next?.File ?? entry;
            if (name.Length > 0) name = Safe(name);
            HashSet<string>? existingNames = null;
            if (File.Exists(file))
            {
                using var stream = File.OpenRead(file);
                var names = ZipRewrite.Read(stream).Where(e => !e.Name.EndsWith('/')).Select(e => Safe(e.Name)).ToList();
                if (names.Count != names.Distinct().Count()) throw new InvalidDataException("Duplicate archive entry.");
                existingNames = new HashSet<string>(names, StringComparer.Ordinal);
                name = name.Length == 0 && !directory ? SelectFile(names, file, null) : Match(names, name) ?? name;
            }
            else if (apk) throw new FileNotFoundException("An APK output needs an existing APK.");
            else if (name.Length == 0 && !directory) throw new InvalidDataException("Specify a file inside the new ZIP.");
            var target = Path.Join(root, name);
            var createDir = directory && next is null ? target : Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(createDir)) Directory.CreateDirectory(createDir);
            if (next is null) return target;
            if (!File.Exists(target) && existingNames is not null && existingNames.Contains(name))
                File.Copy(Extract(file, null, name, false, null), target);
            (file, password, entry) = (target, next.Value.Password, next.Value.Entry);
        }
    }

    public async Task CommitAsync()
    {
        foreach (var (file, root) in _outputs.AsEnumerable().Reverse())
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var changes = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .ToDictionary(p => Safe(Path.GetRelativePath(root, p)), StringComparer.Ordinal);
            if (changes.Count == 0) continue;
            if (Path.GetDirectoryName(Path.GetFullPath(file)) is { } outDir) Directory.CreateDirectory(outDir);
            var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var apk = IsApkFile(file);
            try
            {
                using (var stream = File.Open(temp, FileMode.CreateNew, FileAccess.ReadWrite))
                {
                    var writer = new ZipRewrite(stream, alignStored: apk);
                    if (File.Exists(file))
                    {
                        using var original = File.OpenRead(file);
                        foreach (var entry in ZipRewrite.Read(original))
                        {
                            _cancellationToken.ThrowIfCancellationRequested();
                            if (apk && ApkPackage.IsSignature(entry.Name)) continue;
                            if (!entry.Name.EndsWith('/') && changes.Remove(Safe(entry.Name), out var replacement))
                                writer.Add(entry.Name, replacement, entry.Method == 0, _cancellationToken);
                            else
                                writer.Copy(original, entry, _cancellationToken);
                        }
                    }
                    foreach (var (name, source) in changes.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                        writer.Add(name, source, apk && ApkPackage.IsUncompressedExtension(name), _cancellationToken);
                    writer.Finish();
                }
                if (apk)
                {
                    var pem = SigningKey?.Invoke() ?? throw new InvalidOperationException("Choose an APK signing key.");
                    await ApkPackage.SignAsync(temp, pem, _cancellationToken).ConfigureAwait(false);
                }
                _cancellationToken.ThrowIfCancellationRequested();
                File.Move(temp, file, overwrite: true);
            }
            finally { File.Delete(temp); }
        }
    }
}
