using System.IO;
using VCDiff.Decoders;
using VCDiff.Encoders;
using VCDiff.Includes;
using VCDiff.Shared;

namespace G3MLib.Modding.XDelta;

// An app cannot ship and start the xdelta program on a phone, so without one patches are made and applied in process.
public partial class XDeltaService
{
    private static async Task<XDeltaResult> RunInProcessAsync(string mode, string original, string input, string output)
    {
        var cancellation = ModdingCancellation.Token;
        return await Task.Run(() => RunFiles(mode, original, input, output, cancellation), cancellation).ConfigureAwait(false);
    }

    private static XDeltaResult RunFiles(string mode, string original, string input, string output, CancellationToken cancellation)
    {
        string? created = null;
        var success = false;
        try
        {
            output = Path.GetFullPath(output);
            if (Path.GetDirectoryName(output) is { } folder) Directory.CreateDirectory(folder);
            using var originalStream = File.OpenRead(original);
            using var inputStream = new CancellableStream(File.OpenRead(input), cancellation);
            // Like xdelta, never over an existing file
            using var outputStream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            created = output;

            var error = mode == "-e" ? Encode(originalStream, inputStream, outputStream) : Decode(originalStream, inputStream, outputStream, cancellation);
            outputStream.Flush();
            success = error == null;
            return new XDeltaResult { Success = success, Error = error, Output = string.Empty };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new XDeltaResult { Success = false, Error = ex is EndOfStreamException ? "Unexpected end of patch file." : ex.Message };
        }
        finally
        {
            if (created != null && !success)
            {
                try { File.Delete(created); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { LogService.Warning(ex.Message); }
            }
        }
    }

    private static string? Encode(Stream original, Stream modified, Stream output)
    {
        using var encoder = new VcEncoder(original, modified, output);
        // The checksum format that xdelta checks when it applies the patch
        return encoder.Encode(interleaved: false, checksumFormat: ChecksumFormat.Xdelta3) == VCDiffResult.SUCCESS ? null : "Failed to create the patch.";
    }

    private static string? Decode(Stream original, Stream patch, Stream output, CancellationToken cancellation)
    {
        PackedPatch.CheckLzmaSizes(patch);
        using var unpacked = PackedPatch.IsDjw(patch)
            ? new FileStream(Path.Combine(TempRoot.Path, "g3mlib-xdelta-" + Guid.NewGuid().ToString("N")), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose)
            : null;
        if (unpacked != null)
        {
            PackedPatch.Unpack(patch, unpacked);
            unpacked.Position = 0;
        }
        using var source = new CancellableStream(unpacked ?? patch, cancellation);
        using var decoder = new VcDecoder(original, source, output);
        return decoder.Decode(out _) switch
        {
            VCDiffResult.SUCCESS => null,
            VCDiffResult.EOD => "Failed to apply patch: unexpected end of patch file.",
            _ => "Failed to apply patch: corrupt patch or mismatched source file."
        };
    }

    /// <summary>Stops a patch operation at its next read once it is cancelled: the codec itself takes no token.</summary>
    private sealed class CancellableStream(Stream inner, CancellationToken cancellation) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            cancellation.ThrowIfCancellationRequested();
            return inner.Read(buffer);
        }
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
