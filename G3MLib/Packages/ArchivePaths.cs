using System.IO;
using System.Text;

namespace G3MLib.Packages;

/// <summary>
/// Resolves archive and APK paths for one operation: extracts only the needed files and side files to a temporary folder,
/// writes modified archives atomically on <see cref="CommitAsync()"/>, and removes temporary files on <see cref="Dispose"/>.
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
    private readonly List<Staged> _outputs = [];
    private readonly Dictionary<string, string> _knownPasswords = new(StringComparer.Ordinal);
    private DirectoryInfo? _temp;

    public ArchivePaths(CancellationToken cancellationToken = default) => _cancellationToken = cancellationToken;

    public static IReadOnlyList<string> Extensions => SupportedExtensions;

    public Func<string, string?>? Password { get; init; }
    public Func<IReadOnlyList<string>, string>? Choose { get; init; }
    public Func<string>? SigningKey { get; init; }
    internal Func<string, long>? FreeSpaceProvider { get; init; }

    public bool HasApkOutput => _outputs.Any(o => o.Apk);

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
        !string.IsNullOrEmpty(path) && (IsZipFamily(path) || IsWritableTar(path) || IsSevenZip(path));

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

    /// <summary>The outer archive on disk, without its password or entry path.</summary>
    public static string? OuterArchive(string path, bool output = false) => Split(path, output)?.File;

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
    private static (string File, string? Password, string Entry)? Split(string path, bool output, bool nested = false, IReadOnlyCollection<string>? entries = null)
    {
        if (string.IsNullOrEmpty(path) || !path.Contains('.')) return null;
        bool FolderExists(string name)
        {
            if (!nested) return Directory.Exists(name);
            var prefix = Normal(name) + "/";
            return entries is not null && entries.Any(n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }

        if (!nested)
        {
            if (Directory.Exists(path)) return null;
            if (File.Exists(path)) return IsArchive(path) ? (path, null, "") : null;
        }
        for (var i = 0; i <= path.Length; i++)
        {
            if (i < path.Length && path[i] is not ('/' or '\\' or '(')) continue;
            var file = path[..i];
            if (!IsArchive(file) || FolderExists(file)) continue;
            // An existing folder such as a.zip(1), or a file such as a.zip(b).zip, is not a.zip with a password.
            string? password = null;
            if (i < path.Length && path[i] == '(')
            {
                var next = path.IndexOfAny(['/', '\\'], i);
                var whole = next < 0 ? path : path[..next];
                if (FolderExists(whole) || (nested ? entries?.Contains(Normal(whole)) == true : IsArchive(whole) && File.Exists(whole))) continue;
                var close = PasswordEnd(path, i, list: false);
                if (close < 0)
                {
                    // A new name such as file.zip(2).txt has no end of a password, so it is just a name.
                    if (output || nested || whole.IndexOf(')', i) >= 0) continue;
                    throw new InvalidDataException("Missing closing parenthesis after archive password.");
                }

                password = path[(i + 1)..close];
                i = close + 1;
            }
            if (!nested && !output && !File.Exists(file))
            {
                if (password is not null) throw new FileNotFoundException($"Archive not found: {Mask(file)}");
                continue;
            }
            return (file, password, i < path.Length ? path[(i + 1)..] : "");
        }
        return null;
    }

    // The ')' that ends the password opened at <paramref name="open"/>, or -1.
    private static int PasswordEnd(string path, int open, bool list)
    {
        for (var i = open + 1; i < path.Length; i++)
        {
            if (path[i] != ')') continue;
            var next = i + 1;
            if (next < path.Length && path[next] is '/' or '\\') return i;
            while (list && next < path.Length && char.IsWhiteSpace(path[next])) next++;
            if (next == path.Length || list && path[next] == ',') return i;
        }
        return -1;
    }

    /// <summary>Splits a comma-separated list of paths. A comma inside an archive password is part of it.</summary>
    public static IReadOnlyList<string> SplitList(string list)
    {
        var items = new List<string>();
        var start = 0;
        for (var i = 0; i < list.Length; i++)
        {
            if (list[i] == '(' && IsArchive(list[start..i].TrimEnd()) && PasswordEnd(list, i, list: true) is var close and >= 0) i = close;
            else if (list[i] == ',')
            {
                items.Add(list[start..i].Trim());
                start = i + 1;
            }
        }

        items.Add(list[start..].Trim());
        return items;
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
            var close = PasswordEnd(path, open, list: false);
            if (!IsArchive(segment) || close < 0 && path.IndexOf(").", open, StringComparison.Ordinal) >= 0 && Path.GetExtension(path) is { Length: > 1 } extension && !extension.Any(char.IsWhiteSpace))
            {
                result.Append(path, pos, open - pos + 1);
                pos = open + 1;
                continue;
            }
            result.Append(path, pos, open - pos);
            result.Append("(***)");
            if (close < 0) break;
            pos = close + 1;
        }
        return result.ToString();
    }

    private static string Normal(string name)
    {
        name = name.Replace('\\', '/').TrimEnd('/');
        while (name.StartsWith("./", StringComparison.Ordinal)) name = name[2..];
        return name;
    }

    // For a name about to be written or asked for. Other entries of an archive may be called anything.
    private static string Safe(string name)
    {
        if (name.Contains('\0')) throw new InvalidDataException("Unsafe archive path.");
        name = Normal(name);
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
            var names = ListArchiveEntries(file, password);
            var next = Split(entry, false, nested: true, names);
            if (next is null)
            {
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

    /// <summary>
    /// The file or folder that <paramref name="path"/> leads to, extracted when it is inside an archive. An archive named alone stands for
    /// the data file inside it, unless <paramref name="asFile"/> takes the archive itself.
    /// </summary>
    public string Input(string path, bool directory = false, Func<string, bool>? filter = null, bool asFile = false)
        => ResolveInput(path, directory, filter, asFile, null);

    /// <summary>Extracts the data file and, when it is in an APK, the rest of that package. Returns its extracted root separately.</summary>
    public (string File, string? PackageRoot) InputWithPackageRoot(string path)
    {
        string? root = null;
        var file = ResolveInput(path, false, null, false, folder => root = folder);
        return (file, root);
    }

    private string ResolveInput(string path, bool directory, Func<string, bool>? filter, bool asFile, Action<string>? packageRoot)
    {
        if (Split(path, false) is not { } part || asFile && part.File == path) return path;
        var (file, password, entry) = part;
        while (true)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var next = Split(entry, false, nested: true);
            if (next is not null) next = Split(entry, false, nested: true, ListArchiveEntries(file, password));
            if (asFile && next?.File == entry) next = null;
            var wanted = next?.File ?? entry;
            var extracted = ExtractWithPassword(file, password, wanted, directory && next is null, next is null ? filter : null,
                next is null && IsApkFile(file) ? packageRoot : null);
            if (next is null) return extracted;
            (file, password, entry) = (extracted, next.Value.Password, next.Value.Entry);
        }
    }
}
