using System.IO;
using ICSharpCode.SharpZipLib.Checksum;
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
    private readonly record struct ExtractPlan(string File, string? Password, string Root, string RootFull, string Wanted, bool Directory, string Prefix, bool IsData, HashSet<string> Duplicates, bool WholeApk);

    private List<string> ListArchiveEntries(string file, string? password) =>
        RunWithPassword(file, password, pw => ReadNames(file, pw));

    private string ExtractWithPassword(string file, string? password, string wanted, bool directory, Func<string, bool>? filter, Action<string>? packageRoot = null) =>
        RunWithPassword(file, password, pw => Extract(file, pw, wanted, directory, filter, packageRoot));

    private T RunWithPassword<T>(string file, string? password, Func<string?, T> action)
    {
        var key = ActualPath(file);
        var effectivePassword = password ?? _knownPasswords.GetValueOrDefault(key);
        var fromPath = password is not null;
        while (true)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var result = action(effectivePassword);
                if (effectivePassword is not null) _knownPasswords[key] = effectivePassword;
                return result;
            }
            // 7z with encrypted names fails in the reader itself when the password is wrong, without saying why.
            catch (Exception e) when (IsPasswordError(e) || effectivePassword is not null && e is ArchiveOperationException)
            {
                if (effectivePassword is not null)
                {
                    if (!fromPath) _knownPasswords.Remove(key);
                    throw new InvalidDataException("Incorrect archive password.");
                }
                effectivePassword = Password?.Invoke(Path.GetFileName(file))
                    ?? throw new InvalidDataException(PasswordRequired);
            }
        }
    }

    private const string PasswordRequired = "Archive password required.";

    // Only what the archive readers throw: a message of our own may name a file such as password.win.
    private static bool IsPasswordError(Exception e) =>
        e is InvalidDataException { Message: PasswordRequired }
        || e is not (IOException or InvalidDataException or OperationCanceledException)
            && (e is CryptographicException
                || e.Message.Contains("password", StringComparison.OrdinalIgnoreCase)
                || e.Message.Contains("encrypted", StringComparison.OrdinalIgnoreCase)
                || e.Message.Contains("crypt", StringComparison.OrdinalIgnoreCase));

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

    private static bool IsLink(int attributes) => ((uint)attributes & 0xf0000000u) == 0xa0000000u;

    private string? EntryName(string file, IEntry entry)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        if (entry.IsDirectory) return null;
        var key = entry.Key;
        if (string.IsNullOrEmpty(key) && IsSingleGzip(file)) key = Path.GetFileNameWithoutExtension(file);
        return Normal(key ?? "");
    }

    private List<string> ReadNames(string file, string? password)
    {
        var options = new ReaderOptions { Password = password };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>();
        var warned = false;
        void Index(IEntry entry)
        {
            if (EntryName(file, entry) is not { } name) return;
            if (seen.Add(name)) list.Add(name);
            else if (!warned && IsApkFile(file))
            {
                ApkPackage.WarnDuplicate(name);
                warned = true;
            }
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
        // The folder itself, not its root: on Unix it may be on another file system.
        return new DriveInfo(Path.GetFullPath(root)).AvailableFreeSpace;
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

    private string Extract(string file, string? password, string wanted, bool directory, Func<string, bool>? filter, Action<string>? packageRoot = null)
    {
        var root = Folder();
        var rootFull = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
        var options = new ReaderOptions { Password = password };
        var names = new HashSet<string>(StringComparer.Ordinal);
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        void Index(IEntry entry)
        {
            if (EntryName(file, entry) is { } name && !names.Add(name)) duplicates.Add(name);
        }

        var compressedTar = IsCompressedTar(file);
        using var source = compressedTar ? null : File.OpenRead(file);
        using var archive = source is null ? null : OpenTypedArchive(file, source, options);

        if (archive is not null)
        {
            foreach (var entry in archive.Entries) Index(entry);
        }
        else
        {
            using var reader = ReaderFactory.OpenReader(file, options);
            while (reader.MoveToNextEntry()) Index(reader.Entry);
        }

        if (IsApkFile(file) && duplicates.Count > 0) ApkPackage.WarnDuplicate(duplicates.First());
        wanted = ResolveWanted(names, file, wanted, directory, filter);
        if (wanted.Length > 0) Safe(wanted); // it becomes a path on disk, also when an entry is never written
        var prefix = directory ? (wanted.Length == 0 ? "" : wanted + "/") : wanted[..(wanted.LastIndexOf('/') + 1)];
        var wholeApk = packageRoot is not null && IsDataFileName(wanted);
        if (wholeApk) packageRoot!(root);
        var plan = new ExtractPlan(file, password, root, rootFull, wanted, directory, prefix, IsDataFileName(wanted), duplicates, wholeApk);

        if (archive is not null)
        {
            if (IsZipFamily(file) && password is not null && archive.Entries.Any(e => e.IsEncrypted))
            {
                ExtractZipWithSharpZipLib(plan, password);
                return Path.Join(root, wanted);
            }
            if (archive.IsSolid)
            {
                // One pass: opening entries one by one unpacks the solid block again for each.
                using var reader = archive.ExtractAllEntries();
                while (reader.MoveToNextEntry()) SaveEntry(plan, reader.Entry, reader.OpenEntryStream);
            }
            else
            {
                foreach (var entry in archive.Entries) SaveEntry(plan, entry, entry.OpenEntryStream);
            }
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
        if (EntryName(plan.File, entry) is not { } name || !ShouldExtract(plan, name)) return;
        CheckEntry(plan, name, entry.LinkTarget != null || IsLink(TryGetAttrib(entry) ?? 0));
        if (entry.IsEncrypted && plan.Password is null) throw new InvalidDataException(PasswordRequired);
        var target = PrepareTarget(plan, name);
        var available = AvailableFreeSpace(plan.Root);
        if (entry.Size > 0 && entry.Size > available)
            throw new IOException("Not enough disk space to extract the archive.");
        try
        {
            using var input = open();
            CopyBounded(input, target, available, IsSingleGzip(plan.File) ? -1 : entry.Size, Checksum(plan.File, entry));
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
            if (entry.IsDirectory) continue;
            var name = Normal(entry.Name);
            if (!ShouldExtract(plan, name)) continue;
            CheckEntry(plan, name, IsLink(entry.ExternalFileAttributes));
            var target = PrepareTarget(plan, name);
            var available = AvailableFreeSpace(plan.Root);
            if (entry.Size > 0 && entry.Size > available)
                throw new IOException("Not enough disk space to extract the archive.");
            try
            {
                using var input = zip.GetInputStream(entry);
                CopyBounded(input, target, available, entry.Size, entry.AESKeySize > 0 && entry.Crc == 0 ? null : entry.Crc);
            }
            catch (Exception e) when (e is not OperationCanceledException and not IOException)
            {
                throw new InvalidDataException("Incorrect archive password.", e);
            }
        }
    }

    private static bool ShouldExtract(ExtractPlan plan, string name) =>
        plan.WholeApk ? name == plan.Wanted || (!IsDataFileName(name) && !ApkPackage.IsSignature(name) && (name.StartsWith(plan.Prefix, StringComparison.Ordinal) || FitsOnDisk(plan, name))) :
        name.StartsWith(plan.Prefix, StringComparison.Ordinal)
        && (plan.Directory || name == plan.Wanted || (plan.IsData && !IsDataFileName(name) && !IsArchive(name)));

    // Android build tools give resources names that differ only by case, and the game opens without those files: they stay in the package only.
    private static bool FitsOnDisk(ExtractPlan plan, string name)
    {
        try
        {
            return !plan.Duplicates.Contains(name) && !File.Exists(Path.Join(plan.Root, Safe(name)));
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    // Only what is about to be written is refused: an archive may hold entries nobody needs that could not be.
    private static void CheckEntry(ExtractPlan plan, string name, bool link)
    {
        if (link) throw new InvalidDataException("Archive links are not supported.");
        if (plan.Duplicates.Contains(name)) throw new InvalidDataException("Duplicate archive entry.");
        Safe(name);
    }

    private static string PrepareTarget(ExtractPlan plan, string name)
    {
        var target = Path.GetFullPath(Path.Join(plan.Root, name));
        if (!target.StartsWith(plan.RootFull, StringComparison.Ordinal))
            throw new InvalidDataException("Unsafe archive path.");
        // The names in an archive are unique, so a file already there is one that differs only by case.
        if (File.Exists(target)) throw new InvalidDataException($"The archive holds names that differ only by case, which this folder cannot keep: {name}");
        if (Path.GetDirectoryName(target) is { } parent) Directory.CreateDirectory(parent);
        return target;
    }

    private static long? Checksum(string file, IEntry entry)
    {
        if (IsZipFamily(file)) return entry.Crc;
        // A 7z entry can omit the checksum, tar has none for the data, and the number of a RAR entry can be a keyed or another kind of hash.
        return file.EndsWith(".7z", StringComparison.OrdinalIgnoreCase) && entry.Crc is > 0 and var crc ? crc : null;
    }

    private void CopyBounded(Stream input, string target, long available, long expectedSize, long? expectedCrc)
    {
        using var output = File.Open(target, FileMode.CreateNew, FileAccess.Write);
        var crc = expectedCrc is null ? null : new Crc32();
        var buffer = new byte[81920];
        int read;
        while ((read = input.Read(buffer)) > 0)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (expectedSize >= 0 && output.Length + read > expectedSize)
                throw new InvalidDataException("Archive entry exceeds its declared size.");
            if ((available -= read) < 0)
                throw new IOException("Not enough disk space to extract the archive.");
            crc?.Update(new ArraySegment<byte>(buffer, 0, read));
            output.Write(buffer, 0, read);
        }
        if (expectedSize >= 0 && output.Length != expectedSize)
            throw new InvalidDataException("Incomplete archive entry.");
        if (crc is not null && crc.Value != expectedCrc)
            throw new InvalidDataException("Incorrect archive entry checksum.");
    }
}
