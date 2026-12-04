using System.IO;
using G3MLib.DataFile.Models;
using G3MLib.DataFile.Project.SerializableAssets;
using G3MLib.DataFile.Util;
using G3MLib.Modding.Internal;

namespace G3MLib.DataFile.Project;

public partial class ProjectContext
{
    /// <summary>
    /// Helper method to copy a directory to another directory, ignoring hidden folders and files.
    /// </summary>
    private void CopyDirectory(DirectoryInfo sourceInfo, string destPath)
    {
        // Sanity check the source directory's existence
        if (!sourceInfo.Exists)
        {
            throw new DirectoryNotFoundException(sourceInfo.FullName);
        }

        // Make sure destination directory is created
        if (!Directory.Exists(destPath))
        {
            FileBackup.BackupDirectory(destPath, true);
            Directory.CreateDirectory(destPath);
        }

        // Copy over files from this directory
        foreach (var sourceFileInfo in sourceInfo.EnumerateFiles("*", SearchOption.TopDirectoryOnly))
        {
            if (sourceFileInfo.Attributes.HasFlag(FileAttributes.Hidden) || sourceFileInfo.Attributes.HasFlag(FileAttributes.System))
            {
                continue;
            }
            var destFilePath = Path.Join(destPath, sourceFileInfo.Name);
            FileBackup.BackupFile(destFilePath);
            sourceFileInfo.CopyTo(destFilePath, true);
        }

        // Recursively copy sub-directories
        foreach (var sourceDirInfo in sourceInfo.EnumerateDirectories("*", SearchOption.TopDirectoryOnly))
        {
            if (sourceDirInfo.Attributes.HasFlag(FileAttributes.Hidden) || sourceDirInfo.Attributes.HasFlag(FileAttributes.System))
            {
                continue;
            }
            var destDirPath = Path.Join(destPath, sourceDirInfo.Name);
            CopyDirectory(sourceDirInfo, destDirPath);
        }
    }

    /// <summary>
    /// Attempts to find a valid file from the given path list, outputting the first valid path pair found, or <see langword="null"/> if none are valid.
    /// </summary>
    /// <remarks>
    /// This method will search relative to <see cref="LoadDirectory"/>, and will also verify path destinations relative to <see cref="SaveDirectory"/>.
    /// </remarks>
    /// <returns><see langword="true"/> if a valid path pair was found; <see langword="false"/> otherwise.</returns>
    private bool TryFindFileFromPathList(ProjectMainOptions.PathList list, out string sourcePath, out string destPath)
    {
        foreach (var pair in list.Paths)
        {
            // Attempt next path
            var attemptPath = Paths.JoinVerifyWithinDirectory(LoadDirectory, pair.Source);
            if (!File.Exists(attemptPath))
            {
                continue;
            }

            // Successfully found a path!
            sourcePath = attemptPath;
            destPath = Paths.JoinVerifyWithinDirectory(SaveDirectory, pair.Destination);
            return true;
        }

        // No valid path found
        sourcePath = null;
        destPath = null;
        return false;
    }

    /// <summary>
    /// Returns a version of given string as a valid identifier to be used in a filename.
    /// </summary>
    private static string MakeValidFilenameIdentifier(SerializableAssetType assetType, string text)
    {
        // Ensure not empty/whitespace
        if (string.IsNullOrWhiteSpace(text))
        {
            return $"unknown_{assetType.ToFilesystemNameSingular()}_name";
        }

        // If length is way too long, it needs to be shortened
        const int lengthLimit = 100;
        if (text.Length >= lengthLimit)
        {
            text = text[..lengthLimit];
        }

        // Replace every invalid character in place, so no separators or dots survive and the length is kept
        var chars = text.ToCharArray();
        foreach (ref var c in chars.AsSpan())
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '_')
            {
                c = '_';
            }
        }

        // First character must be an ASCII letter or an underscore
        if (!char.IsAsciiLetter(chars[0]))
        {
            chars[0] = '_';
        }
        return new string(chars);
    }

    // Each audio group read keeps its large audio in a temporary file until it is disposed
    private void ReleaseAudioGroups()
    {
        foreach (var group in _audioGroups?.Values ?? Enumerable.Empty<GameMakerData>())
        {
            group.Dispose();
        }
        _audioGroups = null;
    }

    /// <summary>
    /// Requests the <see cref="GameMakerData"/> for an audiogroup, from the loaded or saving data file's directory. Only works during loading a project.
    /// </summary>
    internal GameMakerData RequestAudiogroup(int index, bool fromLoadedDirectory, ISerializableProjectAsset forAsset)
    {
        // Check if cached, and return if so
        if (_audioGroups.TryGetValue(index, out var cached))
        {
            return cached;
        }

        // Not cached - perform full load
        string relativeAudioGroupPath;
        if (index < Data.AudioGroups.Count && Data.AudioGroups[index] is GameMakerAudioGroup { Path.Content: string customRelativePath })
        {
            relativeAudioGroupPath = customRelativePath;
        }
        else
        {
            relativeAudioGroupPath = $"audiogroup{index}.dat";
        }
        var baseDirectory = fromLoadedDirectory ? LoadDirectory : SaveDirectory;
        var path = Paths.JoinVerifyWithinDirectory(baseDirectory, relativeAudioGroupPath);
        if (File.Exists(path))
        {
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                // Read and cache data
                return _audioGroups[index] = GameMakerIO.Read(stream, (warning, _) =>
                {
                    throw new ProjectException($"Warning occurred when loading audio group {index}: {warning}");
                });
            }
            catch (Exception e) when (e is not ProjectException)
            {
                // Wrap all other exceptions
                throw new ProjectException($"Error occurred when loading audio group {index}: {e}", e);
            }
        }
        else
        {
            throw new ProjectException($"Failed to find file \"{relativeAudioGroupPath}\" for \"{forAsset.DataName}\"");
        }
    }

    /// <summary>
    /// Copies an audio file from the source path, to the destination filename (relative to <see cref="SaveDataPath"/>'s directory).
    /// </summary>
    /// <remarks>
    /// Only should be used during project loading.
    /// </remarks>
    internal void CopyStreamedSoundToSaveDirectory(string destinationFilename, string sourcePath, SerializableSound forSound)
    {
        // Perform duplicate destination filename check
        if (!_streamedSoundFilenames.Add(destinationFilename))
        {
            throw new ProjectException($"Found duplicate Filename in JSON for streamed sound asset \"{forSound.DataName}\"");
        }

        // Perform copy (and overwrite)
        try
        {
            var destPath = Paths.JoinVerifyWithinDirectory(SaveDirectory, destinationFilename);

            // Backup original destination file status
            var destFullPath = Path.GetFullPath(destPath);
            FileBackup.BackupFile(destFullPath);

            // Create directories if needed
            var destDirectory = Path.GetDirectoryName(destFullPath);
            if (!Directory.Exists(destDirectory))
            {
                FileBackup.BackupDirectory(destDirectory, true);
                Directory.CreateDirectory(destDirectory);
            }

            // Actually copy the file
            File.Copy(sourcePath, destPath, true);
        }
        catch (Exception e)
        {
            throw new ProjectException($"Failed to copy streamed audio file for \"{forSound.DataName}\": {e}", e);
        }
    }

    /// <summary>
    /// Loads the main assets data file from <see cref="LoadDataPath"/>.
    /// </summary>
    private void LoadAssetsDataFile()
    {
        try
        {
            using FileStream fs = new(LoadDataPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            Data = GameMakerIO.Read(fs, (warning, isImportant) =>
            {
                if (_mainOptions.ErrorOnWarnings)
                {
                    throw new ProjectException($"Warning occurred when loading data file: {warning}");
                }
            }, (_) => { });
        }
        catch (Exception e) when (e is not ProjectException)
        {
            throw new ProjectException($"Error occurred when loading data file: {e}", e);
        }
    }

    /// <summary>
    /// Saves the main assets data file to <see cref="SaveDataPath"/>.
    /// </summary>
    private void SaveAssetsDataFile()
    {
        try
        {
            AtomicFile.Write(SaveDataPath, fs => GameMakerIO.Write(fs, Data, (_) => { }));
        }
        catch (Exception e) when (e is not ProjectException)
        {
            throw new ProjectException($"Error occurred when saving data file: {e}", e);
        }
    }

    /// <summary>
    /// Creates a new backup using the default implementation, and restores game files to an unmodded state.
    /// </summary>
    private void CreateNewBackup()
    {
        try
        {
            FileBackup = new GameFileBackup(SaveDirectory);
            FileBackup.RestoreFiles();
        }
        catch (GameFileBackupException ex)
        {
            throw new ProjectException($"Restoring game files using backup failed: {ex}", ex);
        }
        catch (Exception ex)
        {
            throw new ProjectException($"Fatal error restoring game files using backup: {ex}", ex);
        }
    }

    /// <summary>
    /// Finishes the backup process, assuming that the backup was created by this project context, for this project context.
    /// </summary>
    private void FinishNewBackup()
    {
        try
        {
            FileBackup.SaveManifest();
        }
        catch (Exception ex)
        {
            throw new ProjectException($"Fatal error backing up original game files: {ex}", ex);
        }
    }
}
