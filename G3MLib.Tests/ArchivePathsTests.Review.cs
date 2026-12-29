using System.Buffers.Binary;
using G3MLib.Packages;

namespace G3MLib.Tests;

public sealed partial class ArchivePathsTests
{
    [Theory]
    [InlineData(20)]
    [InlineData(24)]
    [InlineData(42)]
    public void AZip64EntryIsRefusedAsSuch(int field)
    {
        using var dir = new TempDir();
        var file = dir.File("big.zip");
        WriteEntries(file, ("data.win", "x"));
        var bytes = File.ReadAllBytes(file);
        for (var i = 0; i < bytes.Length - 46; i++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i)) == 0x02014b50) bytes.AsSpan(i + field, 4).Fill(0xFF);
        }

        using var stream = new MemoryStream(bytes);
        Assert.Contains("ZIP64", Assert.Throws<InvalidDataException>(() => ZipRewrite.Read(stream)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SignatureNamesIgnoreCase()
    {
        foreach (var name in new[] { "META-INF/cert.sf", "META-INF/Cert.rsa", "meta-inf/manifest.mf" })
            Assert.True(ApkPackage.IsSignature(name), name);
    }
}
