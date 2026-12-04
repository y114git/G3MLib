using System.Buffers;
using System.IO;
using G3MLib.DataFile.Models;
using Microsoft.Win32.SafeHandles;

namespace G3MLib.DataFile.Util;

/// <summary>
/// A private temporary file that holds the embedded audio bytes of one data file while it is read, so they load into memory only when asked for.
/// The data file itself is not kept open: it can be replaced or rewritten while the model is open, and the bytes still match what was read.
/// </summary>
internal sealed class AudioSpill : IDisposable
{
    // Smaller entries cost less in memory than a file read each
    internal const int MinLength = 64 * 1024;

    private readonly SafeFileHandle _handle;
    private readonly Lock _gate = new();
    private readonly List<GameMakerEmbeddedAudio> _entries = [];
    private long _length;
    private bool _failed;
    private bool _disposed;

    private AudioSpill(SafeFileHandle handle) => _handle = handle;

    /// <summary>Moves the next <paramref name="length"/> bytes of the reader into the spill file of the data being read. False when the entry has to be read into memory.</summary>
    internal static bool TrySpill(GameMakerReader reader, GameMakerEmbeddedAudio entry, int length)
    {
        var data = reader.gameMakerData;
        if (data is null || length < MinLength || data.AudioSpillFailed)
            return false;
        data.AudioSpill ??= Create();
        // a temp folder that refuses one file refuses the next: the rest of the entries are read into memory without trying again
        data.AudioSpillFailed = data.AudioSpill is null;
        return data.AudioSpill is { } spill && spill.Append(reader, entry, length);
    }

    private static AudioSpill? Create()
    {
        var path = Path.Combine(Path.GetTempPath(), "g3mlib-audio-" + Guid.NewGuid().ToString("N") + ".tmp");
        SafeFileHandle? handle = null;
        try
        {
            handle = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileOptions.DeleteOnClose);
            // Windows deletes on close even after a crash; elsewhere the name goes now and the open handle keeps the bytes
            if (!OperatingSystem.IsWindows())
                File.Delete(path);
            return new AudioSpill(handle);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            handle?.Dispose();
            return null;
        }
    }

    private bool Append(GameMakerReader reader, GameMakerEmbeddedAudio entry, int length)
    {
        if (_failed)
            return false;
        var start = reader.AbsPosition;
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Min(length, 1 << 20));
        try
        {
            for (var done = 0; done < length;)
            {
                var part = buffer.AsSpan(0, Math.Min(buffer.Length, length - done));
                reader.ReadExactly(part);
                RandomAccess.Write(_handle, part, _length + done);
                done += part.Length;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A full or failing temp drive: this entry and the rest are read into memory as before
            _failed = true;
            reader.AbsPosition = start;
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        entry.SetSpilled(this, _length, length);
        _entries.Add(entry);
        _length += length;
        return true;
    }

    /// <summary>Reads the bytes of a spilled entry into memory once and hands them to the entry.</summary>
    internal byte[] Load(GameMakerEmbeddedAudio entry)
    {
        lock (_gate)
        {
            if (!entry.IsSpilledTo(this))
                return entry.Data;
            ObjectDisposedException.ThrowIf(_disposed, this);
            var bytes = GC.AllocateUninitializedArray<byte>(entry.SpillLength);
            ReadAt(bytes, entry.SpillOffset);
            entry.SetLoaded(bytes);
            return bytes;
        }
    }

    /// <summary>A copy of the bytes of a spilled entry that the entry does not keep, for a reader that passes over every entry once. Null when the entry is no longer spilled.</summary>
    internal byte[]? Copy(GameMakerEmbeddedAudio entry)
    {
        lock (_gate)
        {
            if (!entry.IsSpilledTo(this))
                return null;
            ObjectDisposedException.ThrowIf(_disposed, this);
            var bytes = GC.AllocateUninitializedArray<byte>(entry.SpillLength);
            ReadAt(bytes, entry.SpillOffset);
            return bytes;
        }
    }

    /// <summary>Writes a spilled entry without keeping its bytes in memory. False when the entry is no longer spilled.</summary>
    internal bool TryWrite(GameMakerEmbeddedAudio entry, GameMakerWriter writer)
    {
        lock (_gate)
        {
            if (!entry.IsSpilledTo(this))
                return false;
            ObjectDisposedException.ThrowIf(_disposed, this);
            writer.Write((uint)entry.SpillLength);
            var buffer = ArrayPool<byte>.Shared.Rent(Math.Min(entry.SpillLength, 1 << 20));
            try
            {
                for (var done = 0; done < entry.SpillLength;)
                {
                    var part = buffer.AsSpan(0, Math.Min(buffer.Length, entry.SpillLength - done));
                    ReadAt(part, entry.SpillOffset + done);
                    writer.Write(part);
                    done += part.Length;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
            return true;
        }
    }

    /// <summary>Changes an entry under the lock its loading takes, so a load running at the same time cannot overwrite the new bytes.</summary>
    internal void Replace(GameMakerEmbeddedAudio entry, byte[] value)
    {
        lock (_gate)
            entry.SetLoaded(value);
    }

    private void ReadAt(Span<byte> destination, long offset)
    {
        while (!destination.IsEmpty)
        {
            var read = RandomAccess.Read(_handle, destination, offset);
            if (read == 0)
                throw new EndOfStreamException("The temporary audio file ended early.");
            destination = destination[read..];
            offset += read;
        }
    }

    /// <summary>Entries still waiting here (moved to another data file, or removed but kept) get their bytes in memory before the file closes.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            foreach (var entry in _entries)
            {
                if (entry.IsSpilledTo(this))
                    Load(entry);
            }
            _entries.Clear();
            _disposed = true;
            _handle.Dispose();
        }
    }
}
