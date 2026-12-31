using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using ICSharpCode.SharpZipLib.Checksum;
using SharpCompress.Common;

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

    public sealed record Entry
    {
        public required string Name { get; init; }
        public required ushort Method { get; init; }
        public required ushort Time { get; init; }
        public required ushort Date { get; init; }
        public uint Crc { get; init; }
        public long CompressedSize { get; init; }
        public required long Size { get; init; }
        public long HeaderOffset { get; init; }
        internal long DataLimit { get; set; } = long.MaxValue;

        // What the central directory says besides, kept for a copied or replaced file: the system it came from, its mode and its comment.
        internal ushort VersionMadeBy { get; init; } = 20;
        internal ushort InternalAttributes { get; init; }
        internal uint ExternalAttributes { get; init; }
        internal byte[] Extra { get; init; } = [];
        internal byte[] Comment { get; init; } = [];
        internal byte[]? OldName { get; init; } // the name as stored, when it is not UTF-8

        internal byte[] NameBytes => OldName ?? Encoding.UTF8.GetBytes(Name);
        internal ushort Flags { get; init; } = 0x800; // UTF-8 names and comments
    }

    public static List<Entry> Read(Stream zip) => Read(zip, out _);

    internal static string DirectoryHash(Stream zip) =>
        Convert.ToHexString(SHA256.HashData(ReadDirectory(zip, out _, out _, out _)));

    private static byte[] ReadDirectory(Stream zip, out ushort count, out uint offset, out byte[] comment)
    {
        var tail = new byte[(int)Math.Min(zip.Length, 22 + ushort.MaxValue)];
        zip.Seek(-tail.Length, SeekOrigin.End);
        zip.ReadExactly(tail);
        var end = tail.Length - 22;
        while (end >= 0 && BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end)) != 0x06054b50) end--;
        if (end < 0) throw new InvalidDataException("Not a ZIP file.");
        count = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(end + 10));
        var size = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end + 12));
        offset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end + 16));
        if (count == ushort.MaxValue || offset == uint.MaxValue) throw new InvalidDataException("Cannot rewrite ZIP64 archives.");
        if ((long)offset + size != zip.Length - tail.Length + end || end + 22 + BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(end + 20)) != tail.Length) throw new InvalidDataException("Damaged ZIP directory.");
        comment = tail[(end + 22)..];
        var directory = new byte[size];
        zip.Seek(offset, SeekOrigin.Begin);
        zip.ReadExactly(directory);
        return directory;
    }

    internal static List<Entry> Read(Stream zip, out byte[] comment)
    {
        var directory = ReadDirectory(zip, out var count, out var offset, out comment);
        var entries = new List<Entry>(count);
        var at = 0;
        while (entries.Count < count)
        {
            var d = directory.AsSpan(Math.Min(at, directory.Length));
            if (d.Length < 46 || d.Length < 46 + BinaryPrimitives.ReadUInt16LittleEndian(d[28..]) || BinaryPrimitives.ReadUInt32LittleEndian(d) != 0x02014b50)
                throw new InvalidDataException("Damaged ZIP directory.");
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(d[8..]);
            var method = BinaryPrimitives.ReadUInt16LittleEndian(d[10..]);
            if ((flags & 1) != 0 || method == 99)
                throw new InvalidDataException("Cannot update encrypted ZIP files.");
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(d[28..]);
            var headerOffset = BinaryPrimitives.ReadUInt32LittleEndian(d[42..]);
            var compressedSize = BinaryPrimitives.ReadUInt32LittleEndian(d[20..]);
            var fileSize = BinaryPrimitives.ReadUInt32LittleEndian(d[24..]);
            // These stand for a number kept in the ZIP64 field, which a copy would drop.
            if (compressedSize == uint.MaxValue || fileSize == uint.MaxValue || headerOffset == uint.MaxValue)
                throw new InvalidDataException("Cannot rewrite ZIP64 archives.");
            if (headerOffset + 30L > offset) throw new InvalidDataException("Damaged ZIP directory.");
            var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(d[30..]);
            var commentLength = BinaryPrimitives.ReadUInt16LittleEndian(d[32..]);
            if (d.Length < 46 + nameLength + extraLength + commentLength) throw new InvalidDataException("Damaged ZIP directory.");
            var name = d.Slice(46, nameLength).ToArray();
            var utf8 = System.Text.Unicode.Utf8.IsValid(name);
            entries.Add(new Entry
            {
                Name = (utf8 ? Encoding.UTF8 : new ArchiveEncoding().Default).GetString(name),
                OldName = (flags & 0x800) == 0 || !utf8 ? name : null,
                Flags = (ushort)(flags & ~8), // sizes go in the header instead of a descriptor
                Method = method,
                Time = BinaryPrimitives.ReadUInt16LittleEndian(d[12..]),
                Date = BinaryPrimitives.ReadUInt16LittleEndian(d[14..]),
                Crc = BinaryPrimitives.ReadUInt32LittleEndian(d[16..]),
                CompressedSize = compressedSize,
                Size = fileSize,
                HeaderOffset = headerOffset,
                VersionMadeBy = BinaryPrimitives.ReadUInt16LittleEndian(d[4..]),
                InternalAttributes = BinaryPrimitives.ReadUInt16LittleEndian(d[36..]),
                ExternalAttributes = BinaryPrimitives.ReadUInt32LittleEndian(d[38..]),
                Extra = KeptExtra(d.Slice(46 + nameLength, extraLength)),
                Comment = d.Slice(46 + nameLength + extraLength, commentLength).ToArray()
            });
            at += 46 + nameLength + extraLength + commentLength;
        }

        if (at != directory.Length) throw new InvalidDataException("Damaged ZIP entry count.");
        long limit = offset;
        foreach (var entry in entries.OrderByDescending(e => e.HeaderOffset))
        {
            entry.DataLimit = limit;
            limit = entry.HeaderOffset;
        }
        return entries;
    }

    /// <summary>Copies an entry of <paramref name="source"/> as it is stored there, without unpacking it.</summary>
    public void Copy(Stream source, Entry entry, CancellationToken cancellationToken = default)
        => Copy(source, entry, cancellationToken, null);

    internal static Entry Renamed(Entry entry, string name) => entry with
    {
        Name = name,
        OldName = null,
        Flags = (ushort)(entry.Flags | 0x800),
        Extra = KeptExtra(entry.Extra, renamed: true),
        Comment = (entry.Flags & 0x800) == 0
            ? Encoding.UTF8.GetBytes(new ArchiveEncoding().Default.GetString(entry.Comment))
            : entry.Comment
    };

    internal void Copy(Stream source, Entry entry, CancellationToken cancellationToken, string? nameOverride)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Checked(entry.Size);
        Checked(entry.CompressedSize);
        var header = new byte[30];
        source.Seek(entry.HeaderOffset, SeekOrigin.Begin);
        source.ReadExactly(header);
        var name = entry.NameBytes;
        var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(28));
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6));
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != 0x04034b50
            || (flags & 1) != 0 || BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(8)) != entry.Method
            || BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(26)) != name.Length
            || source.Position + name.Length + extraLength + entry.CompressedSize > entry.DataLimit
            || (flags & 8) == 0 && (BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(14)) != entry.Crc
                || BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(18)) != entry.CompressedSize
                || BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(22)) != entry.Size))
            throw new InvalidDataException("Damaged ZIP local header.");
        var localName = new byte[name.Length];
        source.ReadExactly(localName);
        if (!localName.AsSpan().SequenceEqual(name)) throw new InvalidDataException("Damaged ZIP local header.");
        var extra = new byte[extraLength];
        source.ReadExactly(extra);
        if (nameOverride is not null) entry = Renamed(entry, nameOverride);
        var offset = WriteHeader(entry, KeptExtra(extra, nameOverride is not null));
        CopyBytes(source, _output, entry.CompressedSize, cancellationToken);
        _written.Add((entry, offset));
    }

    /// <summary>Writes a file from disk, uncompressed when <paramref name="stored"/>. <paramref name="replaced"/> gives it the mode and comment of the entry it takes the place of.</summary>
    public void Add(string name, string path, bool stored, CancellationToken cancellationToken = default, Entry? replaced = null)
    {
        using var file = File.OpenRead(path);
        Add(name, file, stored, cancellationToken, replaced);
    }

    internal void Add(string name, Stream content, bool stored, CancellationToken cancellationToken = default, Entry? replaced = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        stored |= content.Length == 0; // compressing nothing writes no data at all, which other readers call damaged
        var entry = new Entry
        {
            Name = name,
            Method = stored ? (ushort)0 : (ushort)8,
            Time = 0,
            Date = 33, // 1980-01-01, as the Android build tools write it
            Size = content.Length,
            VersionMadeBy = replaced?.VersionMadeBy ?? 20,
            ExternalAttributes = replaced?.ExternalAttributes ?? 0,
            Comment = replaced?.Comment ?? [],
            Flags = (ushort)((replaced?.Flags ?? 0x800) & 0x800),
            OldName = replaced?.OldName
        };
        var offset = WriteHeader(entry, []);
        var start = _output.Position;
        uint crc;
        if (stored) crc = CopyWithCrc(content, _output, cancellationToken);
        else
        {
            using var deflate = new DeflateStream(_output, CompressionLevel.Optimal, leaveOpen: true);
            crc = CopyWithCrc(content, deflate, cancellationToken);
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
    public void Finish() => Finish([]);

    internal void Finish(byte[] comment)
    {
        var start = _output.Position;
        foreach (var (entry, offset) in _written)
        {
            var name = entry.NameBytes;
            var d = new byte[46];
            BinaryPrimitives.WriteUInt32LittleEndian(d, 0x02014b50);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4), entry.VersionMadeBy);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6), 20);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8), entry.Flags);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(10), entry.Method);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(12), entry.Time);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(14), entry.Date);
            WriteSizes(d.AsSpan(16), entry);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(28), checked((ushort)name.Length));
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(30), (ushort)entry.Extra.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(32), checked((ushort)entry.Comment.Length));
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(36), entry.InternalAttributes);
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(38), entry.ExternalAttributes);
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(42), Checked(offset));
            _output.Write(d);
            _output.Write(name);
            _output.Write(entry.Extra);
            _output.Write(entry.Comment);
        }

        if (_written.Count >= ushort.MaxValue) throw new IOException("Too many ZIP entries.");
        var e = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(e, 0x06054b50);
        BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(8), (ushort)_written.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(10), (ushort)_written.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(12), Checked(_output.Position - start));
        BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(16), Checked(start));
        BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(20), (ushort)comment.Length);
        _output.Write(e);
        _output.Write(comment);
    }

    private long WriteHeader(Entry entry, byte[] extra)
    {
        var offset = _output.Position;
        var name = entry.NameBytes;
        // Uncompressed data is padded to its alignment with an Android alignment field (0xD935: id, size, the alignment, zeros).
        var align = !_alignStored || entry.Method != 0 ? 0 : entry.Name.EndsWith(".so", StringComparison.Ordinal) ? 16384 : 4;
        var padding = align == 0 ? 0 : 6 + (int)((align - (offset + 30 + name.Length + extra.Length + 6) % align) % align);
        var h = new byte[30 + padding];
        BinaryPrimitives.WriteUInt32LittleEndian(h, 0x04034b50);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(4), 20);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(6), entry.Flags);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(8), entry.Method);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(10), entry.Time);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(12), entry.Date);
        WriteSizes(h.AsSpan(14), entry);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(26), checked((ushort)name.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(28), checked((ushort)(extra.Length + padding)));
        _output.Write(h.AsSpan(0, 30));
        _output.Write(name);
        _output.Write(extra);
        if (padding > 0)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(30), 0xD935);
            BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(32), (ushort)(padding - 4));
            BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(34), (ushort)align);
            _output.Write(h.AsSpan(30));
        }

        return offset;
    }

    // Extra fields without the alignment padding, which is made anew, and without what is not a field at all.
    private static byte[] KeptExtra(ReadOnlySpan<byte> extra, bool renamed = false)
    {
        var kept = new List<byte>(extra.Length);
        while (extra.Length >= 4)
        {
            var id = BinaryPrimitives.ReadUInt16LittleEndian(extra);
            var length = 4 + BinaryPrimitives.ReadUInt16LittleEndian(extra[2..]);
            if (length > extra.Length) break;
            if (id is not (0 or 1 or 0xD935) && (!renamed || id is not (0x7075 or 0x6375))) kept.AddRange(extra[..length]);
            extra = extra[length..];
        }

        return [.. kept];
    }

    private static uint CopyWithCrc(Stream from, Stream to, CancellationToken cancellationToken)
    {
        var crc = new Crc32();
        var buffer = new byte[81920];
        int read;
        while ((read = from.Read(buffer)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            crc.Update(new ArraySegment<byte>(buffer, 0, read));
            to.Write(buffer, 0, read);
        }

        return (uint)crc.Value;
    }

    private static void WriteSizes(Span<byte> span, Entry entry)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(span, entry.Crc);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..], Checked(entry.CompressedSize));
        BinaryPrimitives.WriteUInt32LittleEndian(span[8..], Checked(entry.Size));
    }

    private static uint Checked(long value) => value < uint.MaxValue ? (uint)value : throw new IOException("Entry too large for ZIP.");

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
