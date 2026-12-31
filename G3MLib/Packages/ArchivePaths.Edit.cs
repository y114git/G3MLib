using System.IO;

namespace G3MLib.Packages;

public sealed partial class ArchivePaths
{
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
}
