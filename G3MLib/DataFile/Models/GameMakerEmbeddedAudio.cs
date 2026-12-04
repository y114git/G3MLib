using System.IO;
using G3MLib.DataFile.Util;

namespace G3MLib.DataFile.Models;

/// <summary>
/// An embedded audio entry in a data file.
/// </summary>
[PropertyChanged.AddINotifyPropertyChangedInterface]
public class GameMakerEmbeddedAudio : GameMakerNamedResource, PaddedObject, IDisposable
{
    /// <summary>
    /// The name of the embedded audio entry.
    /// </summary>
    /// <remarks>This is an editor-only attribute. GameMaker does not store names for them.</remarks>
    public GameMakerString Name { get; set; }

    private byte[] _data = [];
    private AudioSpill? _spill;
    private long _spillOffset;
    private int _spillLength;

    /// <summary>
    /// The audio data of the embedded audio entry.
    /// </summary>
    /// <remarks>Large entries read from a data file are kept in a temporary file and read into memory on first access.</remarks>
    [PropertyChanged.DoNotCheckEquality]
    public byte[] Data
    {
        get => Volatile.Read(ref _spill) is { } spill ? spill.Load(this) : _data;
        set
        {
            if (Volatile.Read(ref _spill) is { } spill)
                spill.Replace(this, value);
            else
                _data = value;
        }
    }

    /// <summary>The number of bytes in <see cref="Data"/>, without reading them into memory.</summary>
    public int DataLength => Volatile.Read(ref _spill) is not null ? _spillLength : _data?.Length ?? 0;

    /// <summary>The bytes, without keeping them in memory when they still wait in a temporary file (hashing or exporting every entry once).</summary>
    internal byte[] ReadDataWithoutKeeping() => Volatile.Read(ref _spill) is { } spill ? spill.Copy(this) ?? Data : Data;

    internal long SpillOffset => _spillOffset;

    internal int SpillLength => _spillLength;

    /// <summary>Whether the bytes still wait in a temporary file.</summary>
    internal bool IsSpilled => Volatile.Read(ref _spill) is not null;

    internal bool IsSpilledTo(AudioSpill spill) => ReferenceEquals(Volatile.Read(ref _spill), spill);

    internal void SetSpilled(AudioSpill spill, long offset, int length)
    {
        _spillOffset = offset;
        _spillLength = length;
        _data = [];
        Volatile.Write(ref _spill, spill);
    }

    internal void SetLoaded(byte[] data)
    {
        _data = data;
        Volatile.Write(ref _spill, null);
    }

    /// <inheritdoc />
    public void Serialize(GameMakerWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (Volatile.Read(ref _spill)?.TryWrite(this, writer) == true)
            return;
        var data = Data;
        writer.Write((uint)data.Length);
        writer.Write(data);
    }

    /// <inheritdoc />
    public void SerializePadding(GameMakerWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        while (writer.Position % 4 != 0)
            writer.Write((byte)0);
    }

    /// <inheritdoc />
    public void Unserialize(GameMakerReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var len = reader.ReadUInt32();
        if (len > int.MaxValue || len > reader.Length - reader.Position)
            throw new IOException("Embedded audio data exceeds the available input.");
        if (AudioSpill.TrySpill(reader, this, (int)len))
            return;
        Data = reader.ReadBytes((int)len);
        DebugUtil.Assert(Data.Length == len);
    }

    /// <inheritdoc />
    public void UnserializePadding(GameMakerReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        while (reader.AbsPosition % 4 != 0)
            if (reader.ReadByte() != 0)
                throw new IOException("Padding error!");
    }

    /// <inheritdoc />
    public override string ToString()
    {
        return $"{Name?.Content ?? "EmbeddedSound Unknown Index"} ({GetType().Name})";
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        GC.SuppressFinalize(this);

        Name = null;
        Data = [];
    }
}
