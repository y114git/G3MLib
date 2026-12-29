using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using QuestPatcher.Zip;

namespace G3MLib.Packages;

/// <summary>
/// Writes a ZIP or APK entry by entry: files that did not change are copied byte for byte from the original, changed and new ones are written
/// from disk, and when <c>alignStored</c> is set every uncompressed file starts aligned (4 bytes, 16 KB pages for native libraries) the way Android maps them.
/// </summary>
public sealed class ZipRewrite
{
    private readonly Stream _output;
    private readonly bool _alignStored;
    private readonly List<(Entry Entry, long Offset)> _written = [];

    public ZipRewrite(Stream output, bool alignStored = true)
    {
        _output = output;
        _alignStored = alignStored;
    }

    public sealed record Entry(string Name, ushort Method, ushort Time, ushort Date, uint Crc, long CompressedSize, long Size, long HeaderOffset);

    public static List<Entry> Read(Stream zip)
    {
        var tail = new byte[(int)Math.Min(zip.Length, 22 + ushort.MaxValue)];
        zip.Seek(-tail.Length, SeekOrigin.End);
        zip.ReadExactly(tail);
        var end = tail.Length - 22;
        while (end >= 0 && BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end)) != 0x06054b50) end--;
        if (end < 0) throw new InvalidDataException("Not a ZIP file.");
        var count = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(end + 10));
        var size = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end + 12));
        var offset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end + 16));
        if (count == ushort.MaxValue || offset == uint.MaxValue) throw new InvalidDataException("Cannot rewrite ZIP64 archives.");
        if ((long)offset + size != zip.Length - tail.Length + end || end + 22 + BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(end + 20)) != tail.Length) throw new InvalidDataException("Damaged ZIP directory.");
        var directory = new byte[size];
        zip.Seek(offset, SeekOrigin.Begin);
        zip.ReadExactly(directory);
        var entries = new List<Entry>(count);
        var at = 0;
        while (entries.Count < count)
        {
            var d = directory.AsSpan(Math.Min(at, directory.Length));
            if (d.Length < 46 || d.Length < 46 + BinaryPrimitives.ReadUInt16LittleEndian(d[28..]) || BinaryPrimitives.ReadUInt32LittleEndian(d) != 0x02014b50)
                throw new InvalidDataException("Damaged ZIP directory.");
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(d[8..]);
            var method = BinaryPrimitives.ReadUInt16LittleEndian(d[10..]);
            if ((BinaryPrimitives.ReadUInt32LittleEndian(d[38..]) & 0xf0000000u) == 0xa0000000u)
                throw new InvalidDataException("Archive links are not supported.");
            if ((flags & 1) != 0 || method == 99)
                throw new InvalidDataException("Cannot update encrypted ZIP files.");
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(d[28..]);
            var headerOffset = BinaryPrimitives.ReadUInt32LittleEndian(d[42..]);
            if (headerOffset + 30L > zip.Length) throw new InvalidDataException("Damaged ZIP directory.");
            entries.Add(new Entry(new UTF8Encoding(false, true).GetString(d.Slice(46, nameLength)), method, BinaryPrimitives.ReadUInt16LittleEndian(d[12..]),
                BinaryPrimitives.ReadUInt16LittleEndian(d[14..]), BinaryPrimitives.ReadUInt32LittleEndian(d[16..]), BinaryPrimitives.ReadUInt32LittleEndian(d[20..]),
                BinaryPrimitives.ReadUInt32LittleEndian(d[24..]), headerOffset));
            at += 46 + nameLength + BinaryPrimitives.ReadUInt16LittleEndian(d[30..]) + BinaryPrimitives.ReadUInt16LittleEndian(d[32..]);
        }

        if (at != directory.Length) throw new InvalidDataException("Damaged ZIP entry count.");
        return entries;
    }

    /// <summary>Copies an entry of <paramref name="source"/> as it is stored there, without unpacking it.</summary>
    public void Copy(Stream source, Entry entry, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var header = new byte[30];
        source.Seek(entry.HeaderOffset, SeekOrigin.Begin);
        source.ReadExactly(header);
        source.Seek(BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(26)) + BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(28)), SeekOrigin.Current);
        var offset = WriteHeader(entry);
        CopyBytes(source, _output, entry.CompressedSize, cancellationToken);
        _written.Add((entry, offset));
    }

    /// <summary>Writes a file from disk, uncompressed when <paramref name="stored"/>.</summary>
    public void Add(string name, string path, bool stored, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var file = File.OpenRead(path);
        var entry = new Entry(name, stored ? (ushort)0 : (ushort)8, 0, 33, 0, 0, file.Length, 0); // 1980-01-01, as the Android build tools write it
        var offset = WriteHeader(entry);
        var start = _output.Position;
        uint crc;
        if (stored) crc = file.CopyToCrc32(_output);
        else
        {
            using var deflate = new DeflateStream(_output, CompressionLevel.Optimal, leaveOpen: true);
            crc = file.CopyToCrc32(deflate);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var end = _output.Position;
        entry = entry with { Crc = crc, CompressedSize = end - start };
        _output.Seek(offset + 14, SeekOrigin.Begin); // the sizes are known only now
        Span<byte> sizes = stackalloc byte[12];
        WriteSizes(sizes, entry);
        _output.Write(sizes);
        _output.Seek(end, SeekOrigin.Begin);
        _written.Add((entry, offset));
    }

    /// <summary>Writes the central directory that ends the file.</summary>
    public void Finish()
    {
        var start = _output.Position;
        foreach (var (entry, offset) in _written)
        {
            var name = Encoding.UTF8.GetBytes(entry.Name);
            var d = new byte[46];
            BinaryPrimitives.WriteUInt32LittleEndian(d, 0x02014b50);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4), 20);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6), 20);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8), 0x800); // UTF-8 names
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(10), entry.Method);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(12), entry.Time);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(14), entry.Date);
            WriteSizes(d.AsSpan(16), entry);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(28), checked((ushort)name.Length));
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(42), Checked(offset));
            _output.Write(d);
            _output.Write(name);
        }

        if (_written.Count >= ushort.MaxValue) throw new IOException("Too many ZIP entries.");
        var e = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(e, 0x06054b50);
        BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(8), (ushort)_written.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(10), (ushort)_written.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(12), Checked(_output.Position - start));
        BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(16), Checked(start));
        _output.Write(e);
    }

    private long WriteHeader(Entry entry)
    {
        var offset = _output.Position;
        var name = Encoding.UTF8.GetBytes(entry.Name);
        // Uncompressed data is padded to its alignment with an Android alignment field (0xD935: id, size, the alignment, zeros).
        var align = !_alignStored || entry.Method != 0 ? 0 : entry.Name.EndsWith(".so", StringComparison.Ordinal) ? 16384 : 4;
        var padding = align == 0 ? 0 : 6 + (int)((align - (offset + 30 + name.Length + 6) % align) % align);
        var h = new byte[30 + padding];
        BinaryPrimitives.WriteUInt32LittleEndian(h, 0x04034b50);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(4), 20);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(6), 0x800);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(8), entry.Method);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(10), entry.Time);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(12), entry.Date);
        WriteSizes(h.AsSpan(14), entry);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(26), checked((ushort)name.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(28), (ushort)padding);
        _output.Write(h.AsSpan(0, 30));
        _output.Write(name);
        if (padding > 0)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(30), 0xD935);
            BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(32), (ushort)(padding - 4));
            BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(34), (ushort)align);
            _output.Write(h.AsSpan(30));
        }

        return offset;
    }

    private static void WriteSizes(Span<byte> span, Entry entry)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(span, entry.Crc);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..], Checked(entry.CompressedSize));
        BinaryPrimitives.WriteUInt32LittleEndian(span[8..], Checked(entry.Size));
    }

    private static uint Checked(long value) => value <= uint.MaxValue ? (uint)value : throw new IOException("Entry too large for ZIP.");

    private static void CopyBytes(Stream from, Stream to, long count, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        while (count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = from.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
            if (read == 0) throw new EndOfStreamException("Truncated ZIP file.");
            to.Write(buffer, 0, read);
            count -= read;
        }
    }
}
