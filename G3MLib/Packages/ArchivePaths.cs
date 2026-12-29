using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using G3MLib.Modding.Logging;

namespace G3MLib.Packages;

/// <summary>
/// Resolves archive and APK paths for one operation: extracts only the needed files and side files to a temporary folder,
/// writes modified ZIP and APK outputs atomically on <see cref="CommitAsync"/>, and removes temporary files on <see cref="Dispose"/>.
/// <para>
/// Inline passwords follow the archive file in parentheses, e.g. <c>pack.zip(password)/data.win</c>.
/// The password ends at the first <c>)</c> at the end of the path or immediately followed by <c>/</c> or <c>\</c>,
/// so passwords may contain spaces, brackets, and slashes as long as they do not contain <c>)/</c> or <c>)\</c>.
/// </para>
/// </summary>
public sealed partial class ArchivePaths : IDisposable
{
    private static readonly string[] SupportedExtensions =
    [
        ".tar.gz", ".tar.bz2", ".tar.xz",
        ".zip", ".apk", ".apkm", ".apks", ".xapk", ".jar",
        ".7z", ".rar", ".tar", ".gz",
    ];

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private readonly CancellationToken _cancellationToken;
    private readonly List<(string Archive, string Root)> _outputs = [];
    private readonly Dictionary<string, string> _knownPasswords = new(StringComparer.OrdinalIgnoreCase);
    private DirectoryInfo? _temp;

    public ArchivePaths(CancellationToken cancellationToken = default) => _cancellationToken = cancellationToken;

    public static IReadOnlyList<string> Extensions => SupportedExtensions;

    public Func<string, string?>? Password { get; init; }
    public Func<IReadOnlyList<string>, string>? Choose { get; init; }
    public Func<string>? SigningKey { get; init; }
    internal Func<string, long>? FreeSpaceProvider { get; init; }

    public bool HasApkOutput => _outputs.Any(o => IsApkFile(o.Archive));

    private string Folder()
    {
        if (_temp is null)
        {
            Directory.CreateDirectory(TempRoot.Path);
            _temp = Directory.CreateDirectory(Path.Join(TempRoot.Path, "g3m-" + Guid.NewGuid().ToString("N")));
        }
        return _temp.CreateSubdirectory(Path.GetRandomFileName()).FullName;
    }

    public void Dispose()
    {
        var temp = _temp;
        _temp = null;
        if (temp is null) return;
        try
        {
            if (temp.Exists) temp.Delete(recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogService.Warning($"Could not delete temporary archive folder {temp.FullName}: {exception.Message}");
        }
    }

    public static bool IsArchive(string path) =>
        !string.IsNullOrEmpty(path) && SupportedExtensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    public static bool IsWritableArchive(string path) =>
        !string.IsNullOrEmpty(path) && (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || IsApkFile(path));

    /// <summary>True when <paramref name="path"/> is an existing <c>.zip</c> file on disk containing a root <c>g3mpatch.json</c> manifest.</summary>
    public static bool IsG3MPatchZip(string path)
    {
        if (string.IsNullOrEmpty(path) || !path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            return false;
        try
        {
            using var stream = File.OpenRead(path);
            return ZipRewrite.Read(stream).Any(e => e.Name.Equals("g3mpatch.json", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool IsArchivePath(string path, bool output = false) => Split(path, output) is not null;

    public static bool IsApkPath(string path, bool output = false)
    {
        if (Split(path, output) is not { } part) return false;
        while (true)
        {
            if (IsApkFile(part.File)) return true;
            if (Split(part.Entry, output, nested: true) is not { } next) return false;
            part = next;
        }
    }

    public static bool IsDataFileName(string name) =>
        Path.GetExtension(name).Equals(".win", StringComparison.OrdinalIgnoreCase)
        || Path.GetFileName(name).Equals("game.unx", StringComparison.OrdinalIgnoreCase)
        || Path.GetFileName(name).Equals("game.ios", StringComparison.OrdinalIgnoreCase)
        || Path.GetFileName(name).Equals("game.droid", StringComparison.OrdinalIgnoreCase);

    private static bool IsApkFile(string path) => path.EndsWith(".apk", StringComparison.OrdinalIgnoreCase);

    private static bool IsZipFamily(string path) =>
        path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".apkm", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".apks", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".xapk", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase);

    private static bool IsCompressedTar(string path) =>
        path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".tar.bz2", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase);

    private static bool IsSingleGzip(string path) =>
        path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) && !IsCompressedTar(path);

    // A path that exists on disk as written always wins. Otherwise find the first archive boundary.
    // A password ends at the first ')' followed by a separator or the end of the path.
    private static (string File, string? Password, string Entry)? Split(string path, bool output, bool nested = false)
    {
        if (string.IsNullOrEmpty(path) || !path.Contains('.')) return null;
        if (!nested)
        {
            if (Directory.Exists(path)) return null;
            if (File.Exists(path)) return IsArchive(path) ? (path, null, "") : null;
        }
        for (var i = 0; i <= path.Length; i++)
        {
            if (i < path.Length && path[i] is not ('/' or '\\' or '(')) continue;
            var file = path[..i];
            if (!IsArchive(file) || !nested && Directory.Exists(file)) continue;
            if (!nested && !File.Exists(file) && !output)
            {
                if (i < path.Length && path[i] == '(') throw new FileNotFoundException($"Archive not found: {Mask(file)}");
                continue;
            }
            string? password = null;
            if (i < path.Length && path[i] == '(')
            {
                var start = ++i;
                while (i < path.Length && (path[i] != ')' || i + 1 < path.Length && path[i + 1] is not ('/' or '\\'))) i++;
                if (i == path.Length) throw new InvalidDataException("Missing closing parenthesis after archive password.");
                password = path[start..i++];
            }
            return (file, password, i < path.Length ? path[(i + 1)..] : "");
        }
        return null;
    }

    public static string Mask(string path)
    {
        if (string.IsNullOrEmpty(path) || !path.Contains('(')) return path;
        if (Directory.Exists(path) || File.Exists(path)) return path;
        var result = new StringBuilder(path.Length);
        var pos = 0;
        while (pos < path.Length)
        {
            var open = path.IndexOf('(', pos);
            if (open < 0)
            {
                result.Append(path, pos, path.Length - pos);
                break;
            }
            var segment = path[pos..open];
            if (!IsArchive(segment))
            {
                result.Append(path, pos, open - pos + 1);
                pos = open + 1;
                continue;
            }
            result.Append(path, pos, open - pos);
            result.Append("(***)");
            var close = open + 1;
            while (close < path.Length && (path[close] != ')' || close + 1 < path.Length && path[close + 1] is not ('/' or '\\')))
                close++;
            if (close >= path.Length) break;
            pos = close + 1;
        }
        return result.ToString();
    }

    private static string Safe(string name)
    {
        if (name.Contains('\0')) throw new InvalidDataException("Unsafe archive path.");
        name = name.Replace('\\', '/').TrimEnd('/');
        while (name.StartsWith("./", StringComparison.Ordinal)) name = name[2..];
        if (name.Length == 0 || name.Contains(':')) throw new InvalidDataException("Unsafe archive path.");
        foreach (var part in name.Split('/'))
        {
            if (part is "" or "." or ".." || part.EndsWith(' ') || part.EndsWith('.'))
                throw new InvalidDataException("Unsafe archive path.");
            var dot = part.IndexOf('.');
            var stem = dot >= 0 ? part[..dot] : part;
            if (ReservedNames.Contains(stem))
                throw new InvalidDataException("Unsafe archive path.");
        }
        return name;
    }

    private static string? Match(IEnumerable<string> names, string wanted)
    {
        var matches = names.Where(n => n.Equals(wanted, StringComparison.OrdinalIgnoreCase)).Distinct().ToList();
        if (matches.Contains(wanted)) return wanted;
        if (matches.Count > 1) throw new InvalidDataException($"Ambiguous archive entry: {wanted}");
        return matches.FirstOrDefault();
    }

    private string SelectFile(IEnumerable<string> names, string file, Func<string, bool>? filter)
    {
        var all = names.ToList();
        if (IsSingleGzip(file) && all.Count == 1 && filter is null) return all[0];
        var predicate = filter ?? IsDataFileName;
        var files = all.Where(predicate).ToList();
        if (files.Count == 0)
            throw new InvalidDataException(filter is null ? "No GameMaker data file in the archive." : "No matching file in the archive.");
        if (files.Count == 1) return files[0];
        if (Choose is null)
            throw new InvalidDataException("Multiple matching files in the archive: " + string.Join(", ", files));
        var choice = Choose(files);
        return files.Contains(choice) ? choice : throw new OperationCanceledException();
    }

    /// <summary>Lists entries inside an archive path (asking for a password if needed). When <paramref name="dataFilesOnly"/> is true, returns only GameMaker data files.</summary>
    public IReadOnlyList<string> ListEntries(string path, bool dataFilesOnly = false)
    {
        if (Split(path, false) is not { } part) return [];
        var (file, password, entry) = part;
        while (true)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var next = Split(entry, false, nested: true);
            if (next is null)
            {
                var names = ListArchiveEntries(file, password);
                if (entry.Length > 0)
                {
                    var prefix = Safe(entry) + "/";
                    names = names.Where(n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
                }
                return dataFilesOnly ? names.Where(IsDataFileName).ToList() : names;
            }
            var extracted = ExtractWithPassword(file, password, next.Value.File, directory: false, filter: null);
            (file, password, entry) = (extracted, next.Value.Password, next.Value.Entry);
        }
    }

    public string Input(string path, bool directory = false, Func<string, bool>? filter = null)
    {
        if (Split(path, false) is not { } part) return path;
        var (file, password, entry) = part;
        while (true)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var next = Split(entry, false, nested: true);
            var wanted = next?.File ?? entry;
            var extracted = ExtractWithPassword(file, password, wanted, directory && next is null, next is null ? filter : null);
            if (next is null) return extracted;
            (file, password, entry) = (extracted, next.Value.Password, next.Value.Entry);
        }
    }
}
