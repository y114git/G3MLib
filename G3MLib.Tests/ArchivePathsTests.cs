using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using G3MLib.Packages;
using SharpCompress.Common;
using SharpCompress.Writers;

namespace G3MLib.Tests;

public sealed partial class ArchivePathsTests
{
    private sealed class TempDir : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("g3mlib-archive-");
        public string Root => _root.FullName;
        public string File(string name) => Path.Combine(_root.FullName, name);
        public void Dispose()
        {
            if (_root.Exists) _root.Delete(recursive: true);
        }
    }

    [Fact]
    public void AnOwnKeyIsReadFromAKeystoreAJavaKeystoreOrAPemFile()
    {
        using var dir = new TempDir();
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        using var certificate = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=Mine", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        File.WriteAllBytes(dir.File("mine.p12"), certificate.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pkcs12, "pw"));
        File.WriteAllText(dir.File("mine.pem"), certificate.ExportCertificatePem() + "\n" + rsa.ExportEncryptedPkcs8PrivateKeyPem("pw",
            new System.Security.Cryptography.PbeParameters(System.Security.Cryptography.PbeEncryptionAlgorithm.Aes256Cbc, System.Security.Cryptography.HashAlgorithmName.SHA256, 1000)));
        var jks = new Org.BouncyCastle.Security.JksStore();
        jks.SetKeyEntry("mine", Org.BouncyCastle.Security.PrivateKeyFactory.CreateKey(rsa.ExportPkcs8PrivateKey()), "pw".ToCharArray(), [new Org.BouncyCastle.X509.X509Certificate(certificate.RawData)]);
        using (var stream = File.Create(dir.File("mine.jks"))) jks.Save(stream, "pw".ToCharArray());

        foreach (var file in new[] { "mine.p12", "mine.jks", "mine.pem" })
        {
            var pem = ApkPackage.KeyPem(dir.File(file), "pw");
            using var loaded = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(pem, pem);
            Assert.Equal(certificate.Thumbprint, loaded.Thumbprint);
            Assert.True(loaded.HasPrivateKey, file);
        }

        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => ApkPackage.KeyPem(dir.File("mine.p12"), "wrong"));
        foreach (byte[] noKey in (byte[][])[[], [1, 2, 3, 4], [0x30, 3, 2, 1, 3], [0x30, 0x82, 1, 0, 2, 1, 3], File.ReadAllBytes(dir.File("mine.p12"))[..200], Encoding.UTF8.GetBytes("not a keystore at all")])
        {
            File.WriteAllBytes(dir.File("broken.p12"), noKey);
            Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => ApkPackage.KeyPem(dir.File("broken.p12"), "pw"));
        }
    }

    [Fact]
    public void ANewKeyOpensAgainAndAKeyIsFoundByItsNameAndOwnPassword()
    {
        using var dir = new TempDir();
        ApkPackage.CreateKey(dir.File("new.p12"), "pw");
        Assert.Equal(ApkPackage.KeyPem(dir.File("new.p12"), "pw"), ApkPackage.KeyPem(dir.File("new.p12"), "pw", "KEY0"));
        var missing = Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => ApkPackage.KeyPem(dir.File("new.p12"), "pw", "other"));
        Assert.Contains("key0", missing.Message, StringComparison.Ordinal);

        var jks = new Org.BouncyCastle.Security.JksStore();
        foreach (var name in new[] { "one", "two" })
        {
            ApkPackage.CreateKey(dir.File(name), "pw");
            var pem = ApkPackage.KeyPem(dir.File(name), "pw");
            using var rsa = System.Security.Cryptography.RSA.Create();
            rsa.ImportFromPem(pem);
            using var certificate = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(pem);
            jks.SetKeyEntry(name, Org.BouncyCastle.Security.PrivateKeyFactory.CreateKey(rsa.ExportPkcs8PrivateKey()), name.ToCharArray(), [new Org.BouncyCastle.X509.X509Certificate(certificate.RawData)]);
        }

        using (var stream = File.Create(dir.File("two.jks"))) jks.Save(stream, "store".ToCharArray());
        foreach (var wrong in (string?[])[null, "wrong"])
        {
            Assert.IsType<System.Security.Cryptography.CryptographicException>(Record.Exception(() => ApkPackage.KeyPem(dir.File("two.jks"), wrong)));
            Assert.IsType<System.Security.Cryptography.CryptographicException>(Record.Exception(() => ApkPackage.KeyPem(dir.File("new.p12"), wrong, "key0")));
        }

        Assert.Equal("two", Assert.Throws<KeyPasswordException>(() => ApkPackage.KeyPem(dir.File("two.jks"), "store", "two")).Alias);
        Assert.Equal(ApkPackage.KeyPem(dir.File("two"), "pw"), ApkPackage.KeyPem(dir.File("two.jks"), "store", "two", "two"));
    }

    [Fact]
    public void SigningPemPersistsOneLocalKey()
    {
        using var dir = new TempDir();
        var keyFile = dir.File("sub/apk-signing.pem");
        var first = ApkPackage.SigningPem(keyFile);
        var second = ApkPackage.SigningPem(keyFile);
        Assert.Equal(first, second);
        Assert.True(File.Exists(keyFile));
    }

    private static void Zip(string path, params string[] names)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var name in names)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write(name);
        }
    }

    private static void WriteTar(string path, CompressionType compression, params (string Name, string Text)[] entries)
    {
        using var stream = File.Create(path);
        using var writer = WriterFactory.OpenWriter(stream, ArchiveType.Tar, new WriterOptions(compression));
        foreach (var (name, text) in entries)
        {
            using var content = new MemoryStream(Encoding.UTF8.GetBytes(text));
            writer.Write(name, content);
        }
    }

    // Minimal valid XZ stream wrapping raw bytes using uncompressed LZMA2 chunks (no native encoder needed).
    private static byte[] WrapInXz(byte[] payload)
    {
        using var ms = new MemoryStream();
        // Stream Header: magic (6) + flags (2: CRC32 check = 0x01) + header CRC32 (4)
        byte[] headerMagic = [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00];
        byte[] flags = [0x00, 0x01];
        ms.Write(headerMagic);
        ms.Write(flags);
        WriteUInt32LE(ms, Crc32(flags));

        // Block: header (size=1 -> 8 bytes total), flags=0x00 (1 filter, no sizes), filter id=0x21 (LZMA2), props size=1, dict=0, pad=0, CRC32
        var blockStart = ms.Position;
        byte[] blockHeaderBody = [0x01, 0x00, 0x21, 0x01, 0x00, 0x00]; // 6 bytes + 4 bytes CRC = 10? Wait: encoded_size = (real_size/4) - 1 -> real_size = 8 -> body=4 bytes + 4 CRC
        // Real size 8 bytes: [0x01 (8 bytes), flags=0x00, filterId=0x21, propsLen=0x01, props=0x00, pad=0x00, pad=0x00, pad=0x00]? Wait: 1+1+1+1+1 = 5 bytes -> pad to 8 bytes (+3 pad) -> 8 + 4 CRC = 12 bytes -> encoded_size = (12/4)-1 = 2
        blockHeaderBody = [0x02, 0x00, 0x21, 0x01, 0x00, 0x00, 0x00, 0x00];
        ms.Write(blockHeaderBody);
        WriteUInt32LE(ms, Crc32(blockHeaderBody));

        // Uncompressed LZMA2 chunks (max 65536 bytes each)
        var offset = 0;
        var first = true;
        while (offset < payload.Length)
        {
            var chunk = Math.Min(65536, payload.Length - offset);
            ms.WriteByte(first ? (byte)0x01 : (byte)0x02); // 0x01 = uncompressed + reset dict, 0x02 = uncompressed
            first = false;
            var sizeMinus1 = chunk - 1;
            ms.WriteByte((byte)(sizeMinus1 >> 8));
            ms.WriteByte((byte)(sizeMinus1 & 0xFF));
            ms.Write(payload, offset, chunk);
            offset += chunk;
        }
        ms.WriteByte(0x00); // LZMA2 end marker
        while ((ms.Position - blockStart) % 4 != 0) ms.WriteByte(0x00);
        var unpaddedSize = (ulong)(ms.Position - blockStart + 4);
        WriteUInt32LE(ms, Crc32(payload));

        // Index: indicator=0x00, numRecords=1, record(unpaddedSize, uncompressedSize), pad to 4, CRC32
        using var indexBody = new MemoryStream();
        indexBody.WriteByte(0x00);
        WriteVli(indexBody, 1);
        WriteVli(indexBody, unpaddedSize);
        WriteVli(indexBody, (ulong)payload.Length);
        while (indexBody.Length % 4 != 0) indexBody.WriteByte(0x00);
        var indexBytes = indexBody.ToArray();
        ms.Write(indexBytes);
        WriteUInt32LE(ms, Crc32(indexBytes));
        var indexTotalSize = (uint)(indexBytes.Length + 4);

        // Stream Footer: CRC32(backwardSize + flags), backwardSize (4), flags (2), magic "YZ" (2)
        byte[] footerBody = new byte[6];
        BinaryPrimitives.WriteUInt32LittleEndian(footerBody, (indexTotalSize / 4) - 1);
        footerBody[4] = flags[0];
        footerBody[5] = flags[1];
        WriteUInt32LE(ms, Crc32(footerBody));
        ms.Write(footerBody);
        ms.Write("YZ"u8);
        return ms.ToArray();
    }

    // Minimal valid stored RAR4 archive in pure C# (signature + main header + file headers + end header).
    private static byte[] BuildRar4(params (string Name, byte[] Data)[] files)
    {
        using var ms = new MemoryStream();
        // RAR4 signature
        ms.Write([0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00]);
        // Main Archive Header (type 0x73, flags 0, size 13)
        byte[] mainBody = [0x73, 0x00, 0x00, 0x0D, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        WriteUInt16LE(ms, (ushort)(Crc32(mainBody) & 0xFFFF));
        ms.Write(mainBody);

        foreach (var (name, data) in files)
        {
            var nameBytes = Encoding.UTF8.GetBytes(name);
            var headerSize = (ushort)(32 + nameBytes.Length);
            var body = new byte[headerSize - 2];
            body[0] = 0x74; // FILE_HEAD
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(1), 0x8000); // LONG_BLOCK
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(3), headerSize);
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(5), (uint)data.Length); // PACK_SIZE
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(9), (uint)data.Length); // UNP_SIZE
            body[13] = 2; // HOST_OS = Win32
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(14), Crc32(data)); // FILE_CRC
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(18), 0x00210000); // FTIME
            body[22] = 20; // UNP_VER = 2.0
            body[23] = 0x30; // METHOD = Store
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(24), (ushort)nameBytes.Length); // NAME_SIZE
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(26), 0x20); // ATTR
            nameBytes.CopyTo(body, 30);
            WriteUInt16LE(ms, (ushort)(Crc32(body) & 0xFFFF));
            ms.Write(body);
            ms.Write(data);
        }

        // End of archive header (type 0x7B, flags 0x4000, size 7)
        byte[] endBody = [0x7B, 0x00, 0x40, 0x07, 0x00];
        WriteUInt16LE(ms, (ushort)(Crc32(endBody) & 0xFFFF));
        ms.Write(endBody);
        return ms.ToArray();
    }

    private static void WriteVli(Stream s, ulong value)
    {
        while (value >= 0x80)
        {
            s.WriteByte((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }
        s.WriteByte((byte)value);
    }

    private static void WriteUInt16LE(Stream s, ushort value)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, value);
        s.Write(b);
    }

    private static void WriteUInt32LE(Stream s, uint value)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, value);
        s.Write(b);
    }

    private static uint Crc32(byte[] data)
    {
        var crc = new ICSharpCode.SharpZipLib.Checksum.Crc32();
        crc.Update(data);
        return (uint)crc.Value;
    }

    [Theory]
    [InlineData("zip")]
    [InlineData("apk")]
    [InlineData("apks")]
    [InlineData("xapk")]
    [InlineData("apkm")]
    [InlineData("jar")]
    public void ResolvesNamesAndSideFilesAndCleansUp(string extension)
    {
        using var dir = new TempDir();
        var file = dir.File("game." + extension);
        Zip(file, "遊び/data.win", "遊び/audiogroup1.dat", "遊び/textures/a.png", "other.txt");
        string data;
        using (var paths = new ArchivePaths(TestContext.Current.CancellationToken))
        {
            data = paths.Input(file + "/");
            Assert.Equal("遊び/data.win", File.ReadAllText(data));
            Assert.True(File.Exists(Path.Join(Path.GetDirectoryName(data), "audiogroup1.dat")));
            Assert.True(File.Exists(Path.Join(Path.GetDirectoryName(data), "textures/a.png")));
            Assert.False(File.Exists(Path.Join(Path.GetDirectoryName(data), "../other.txt")));
            Assert.Equal("遊び/data.win", File.ReadAllText(paths.Input(file + @"\遊び\DATA.WIN")));
            Assert.True(File.Exists(Path.Join(paths.Input(file, true), "other.txt")));
            paths.Dispose(); // idempotent dispose
        }
        Assert.False(File.Exists(data));
    }

    [Fact]
    public void ReadsTarTarGzTarBz2TarXzGz7zAndRar()
    {
        using var dir = new TempDir();
        using var paths = new ArchivePaths(TestContext.Current.CancellationToken);

        // .tar
        var tar = dir.File("pack.tar");
        WriteTar(tar, CompressionType.None, ("sub/game.unx", "tar-data"), ("sub/audiogroup1.dat", "tar-audio"));
        var tarData = paths.Input(tar);
        Assert.Equal("tar-data", File.ReadAllText(tarData));
        Assert.Equal("tar-audio", File.ReadAllText(Path.Join(Path.GetDirectoryName(tarData), "audiogroup1.dat")));

        // .tar.gz
        var targz = dir.File("pack.tar.gz");
        WriteTar(targz, CompressionType.GZip, ("game.ios", "targz-data"), ("side.txt", "targz-side"));
        var targzData = paths.Input(targz + "/GAME.IOS");
        Assert.Equal("targz-data", File.ReadAllText(targzData));
        Assert.Equal("targz-side", File.ReadAllText(Path.Join(Path.GetDirectoryName(targzData), "side.txt")));

        // .tar.bz2
        var tarbz2 = dir.File("pack.tar.bz2");
        WriteTar(tarbz2, CompressionType.BZip2, ("folder/data.win", "tarbz2-data"));
        Assert.Equal("tarbz2-data", File.ReadAllText(paths.Input(tarbz2 + "/")));

        // .tar.xz
        var tarxz = dir.File("pack.tar.xz");
        File.WriteAllBytes(tarxz, WrapInXz(File.ReadAllBytes(tar)));
        Assert.Equal("tar-data", File.ReadAllText(paths.Input(tarxz + "/sub/game.unx")));

        // .gz (data file and non-data single file)
        var gz = dir.File("data.win.gz");
        using (var fs = File.Create(gz))
        using (var gzs = new GZipStream(fs, CompressionLevel.Optimal))
            gzs.Write("gz-data"u8);
        Assert.Equal("gz-data", File.ReadAllText(paths.Input(gz)));

        var patchGz = dir.File("mod.g3mpatch.gz");
        using (var fs = File.Create(patchGz))
        using (var gzs = new GZipStream(fs, CompressionLevel.Optimal))
            gzs.Write("gz-patch"u8);
        Assert.Equal("gz-patch", File.ReadAllText(paths.Input(patchGz)));

        // .7z
        var sevenZip = dir.File("pack.7z");
        using (var fs = File.Create(sevenZip))
        using (var writer = WriterFactory.OpenWriter(fs, ArchiveType.SevenZip, new WriterOptions(CompressionType.LZMA)))
        {
            using var s1 = new MemoryStream("7z-data"u8.ToArray());
            writer.Write("mods/data.win", s1);
            using var s2 = new MemoryStream("7z-audio"u8.ToArray());
            writer.Write("mods/audiogroup1.dat", s2);
        }
        var szData = paths.Input(sevenZip);
        Assert.Equal("7z-data", File.ReadAllText(szData));
        Assert.Equal("7z-audio", File.ReadAllText(Path.Join(Path.GetDirectoryName(szData), "audiogroup1.dat")));

        // .rar
        var rar = dir.File("pack.rar");
        File.WriteAllBytes(rar, BuildRar4(("dir/game.droid", "rar-data"u8.ToArray()), ("dir/audiogroup1.dat", "rar-audio"u8.ToArray())));
        var rarData = paths.Input(rar);
        Assert.Equal("rar-data", File.ReadAllText(rarData));
        Assert.Equal("rar-audio", File.ReadAllText(Path.Join(Path.GetDirectoryName(rarData), "audiogroup1.dat")));
    }

    [Fact]
    public async Task WritesNestedAndPreservesUnchangedEntriesAndTimestamps()
    {
        using var dir = new TempDir();
        var inner = dir.File("inner.zip");
        var file = dir.File("outer.zip");
        var fixedTime = new DateTimeOffset(2022, 6, 15, 10, 20, 30, TimeSpan.Zero);
        using (var zip = ZipFile.Open(inner, ZipArchiveMode.Create))
        {
            var e1 = zip.CreateEntry("keep_stored.bin", CompressionLevel.NoCompression);
            e1.LastWriteTime = fixedTime;
            using (var s = e1.Open()) s.Write("stored-content"u8);

            var e2 = zip.CreateEntry("data.win", CompressionLevel.Optimal);
            e2.LastWriteTime = fixedTime;
            using (var s = e2.Open()) s.Write("data.win"u8);

            var e3 = zip.CreateEntry("keep_deflated.txt", CompressionLevel.Optimal);
            e3.LastWriteTime = fixedTime;
            using (var s = e3.Open()) s.Write(Encoding.UTF8.GetBytes(new string('A', 2000)));
        }
        List<ZipRewrite.Entry> before;
        using (var s = File.OpenRead(inner)) before = ZipRewrite.Read(s);

        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create)) zip.CreateEntryFromFile(inner, "inner.zip");
        using var paths = new ArchivePaths(TestContext.Current.CancellationToken);
        Assert.Equal("data.win", File.ReadAllText(paths.Input(file + "/inner.zip")));
        var big = new byte[12 * 1024 * 1024];
        new Random(42).NextBytes(big);
        File.WriteAllBytes(paths.Output(file + "/inner.zip/DATA.WIN"), big);
        File.WriteAllText(paths.Output(file + "/new.txt"), "added");
        await paths.CommitAsync(TestContext.Current.CancellationToken);

        var extractedData = paths.Input(file + "/inner.zip");
        Assert.Equal(big.Length, new FileInfo(extractedData).Length);
        Assert.Equal("stored-content", File.ReadAllText(paths.Input(file + "/inner.zip/keep_stored.bin")));
        Assert.Equal("added", File.ReadAllText(paths.Input(file + "/new.txt")));

        // Verify order, compression method, CRC, compressed size and timestamp were preserved for unchanged entries
        var extractedInner = paths.Input(file + "/inner.zip", directory: false);
        // Extract inner.zip itself to inspect its central directory directly
        var innerOut = dir.File("inner_check.zip");
        using (var outerZip = ZipFile.OpenRead(file))
            outerZip.GetEntry("inner.zip").ExtractToFile(innerOut);
        List<ZipRewrite.Entry> after;
        using (var s = File.OpenRead(innerOut)) after = ZipRewrite.Read(s);
        Assert.Equal(["keep_stored.bin", "data.win", "keep_deflated.txt"], after.Select(e => e.Name));
        Assert.Equal(before[0].Method, after[0].Method);
        Assert.Equal(before[0].Time, after[0].Time);
        Assert.Equal(before[0].Date, after[0].Date);
        Assert.Equal(before[0].Crc, after[0].Crc);
        Assert.Equal(before[0].CompressedSize, after[0].CompressedSize);
        Assert.Equal(before[2].Method, after[2].Method);
        Assert.Equal(before[2].Time, after[2].Time);
        Assert.Equal(before[2].Date, after[2].Date);
        Assert.Equal(before[2].Crc, after[2].Crc);
        Assert.Equal(before[2].CompressedSize, after[2].CompressedSize);
    }

    [Fact]
    public async Task CreatesNewZipForNewOutputPathAndRefusesUnwritableFormatsBeforeWork()
    {
        using var dir = new TempDir();
        var newZip = dir.File("brand_new.zip");
        using (var paths = new ArchivePaths(TestContext.Current.CancellationToken))
        {
            var outData = paths.Output(newZip + "/sub/遊び.win");
            File.WriteAllText(outData, "created");
            await paths.CommitAsync(TestContext.Current.CancellationToken);
        }
        Assert.True(File.Exists(newZip));
        using (var paths = new ArchivePaths(TestContext.Current.CancellationToken))
            Assert.Equal("created", File.ReadAllText(paths.Input(newZip)));

        using var check = new ArchivePaths(TestContext.Current.CancellationToken);
        foreach (var ext in new[] { ".rar", ".tar.xz", ".gz" })
            Assert.Throws<InvalidDataException>(() => check.Output(dir.File("out" + ext) + "/data.win"));
        Assert.Throws<FileNotFoundException>(() => check.Output(dir.File("missing.apk") + "/assets/game.droid"));
        Assert.Throws<InvalidDataException>(() => check.Output(dir.File("missing.zip")));
        Assert.Throws<InvalidDataException>(() => check.Output(dir.File("out.zip(pw)/data.win")));
    }

    [Fact]
    public async Task RewritesAndSignsApkWithAlignmentAndVerifiesWithApksigner()
    {
        using var dir = new TempDir();
        var apk = dir.File("game.apk");
        using (var zip = ZipFile.Open(apk, ZipArchiveMode.Create))
        {
            AddEntry(zip, "AndroidManifest.xml", "manifest-bytes", CompressionLevel.Optimal);
            AddEntry(zip, "assets/game.droid", "old-droid", CompressionLevel.NoCompression);
            AddEntry(zip, "classes2.dex", "dex", CompressionLevel.Optimal);
            AddEntry(zip, "lib/arm64-v8a/libgame.so", "so-bytes", CompressionLevel.NoCompression);
            AddEntry(zip, "META-INF/MANIFEST.MF", "old-manifest", CompressionLevel.Optimal);
            AddEntry(zip, "META-INF/CERT.SF", "old-sf", CompressionLevel.Optimal);
            AddEntry(zip, "META-INF/CERT.RSA", "old-rsa", CompressionLevel.Optimal);
        }

        var keyFile = dir.File("local.pem");
        using (var paths = new ArchivePaths(TestContext.Current.CancellationToken)
        {
            SigningKey = () => ApkPackage.SigningPem(keyFile)
        })
        {
            var target = paths.Output(apk + "/assets/game.droid");
            Assert.True(paths.HasApkOutput);
            File.WriteAllText(target, "new-droid");
            File.WriteAllText(Path.Join(Path.GetDirectoryName(target), "new.ogg"), new string('z', 200));
            File.WriteAllText(Path.Join(Path.GetDirectoryName(target), "notes.txt"), new string('z', 200));
            paths.Remove(apk + "/classes2.dex");
            paths.Rename(apk + "/lib/arm64-v8a/libgame.so", "lib/arm64-v8a/libnew.so");
            await paths.CommitAsync(TestContext.Current.CancellationToken);
        }

        using (var built = ZipFile.OpenRead(apk))
        {
            Assert.Equal("new-droid", ReadEntry(built, "assets/game.droid"));
            Assert.Equal("so-bytes", ReadEntry(built, "lib/arm64-v8a/libnew.so"));
            Assert.Null(built.GetEntry("classes2.dex"));
            Assert.NotEqual("old-rsa", ReadEntry(built, "META-INF/CERT.RSA"));
            Assert.Contains(built.Entries, e => e.FullName.StartsWith("META-INF/", StringComparison.Ordinal) && e.FullName.EndsWith(".RSA", StringComparison.Ordinal));
            Assert.Equal(200, built.GetEntry("assets/new.ogg").CompressedLength);
            Assert.True(built.GetEntry("assets/notes.txt").CompressedLength < 200);
        }
        Assert.Equal(0, DataOffset(apk, "lib/arm64-v8a/libnew.so") % 16384);
        Assert.Equal(0, DataOffset(apk, "assets/game.droid") % 4);

        var apksigner = FindApksigner();
        if (apksigner is not null)
        {
            var psi = new ProcessStartInfo
            {
                FileName = apksigner,
                ArgumentList = { "verify", "--verbose", "--min-sdk-version", "26", apk },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };

            using var process = Process.Start(psi);
            var stdout = await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            var stderr = await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.True(process.ExitCode == 0, $"apksigner verify failed ({process.ExitCode}): {stdout}\n{stderr}");
        }
    }

    [Fact]
    public void PrefersLiteralPathsAndRejectsAmbiguousOrUnsafeNames()
    {
        using var dir = new TempDir();
        Directory.CreateDirectory(dir.File("dir.zip"));
        var literal = dir.File("dir.zip/a.zip(1)");
        File.WriteAllText(literal, "plain");
        var archive = dir.File("a.zip");
        Zip(archive, "data.win");
        var literalSamePrefix = dir.File("a.zip(b)");
        File.WriteAllText(literalSamePrefix, "literal-b");
        var literalZipWithParens = dir.File("a.zip(b).zip");
        Zip(literalZipWithParens, "data.win");

        using var paths = new ArchivePaths(TestContext.Current.CancellationToken);
        Assert.Equal(literal, paths.Input(literal));
        Assert.Equal(literalSamePrefix, paths.Input(literalSamePrefix));
        Assert.Equal("data.win", File.ReadAllText(paths.Input(literalZipWithParens)));
        Assert.Equal(literal, ArchivePaths.Mask(literal));
        Assert.Equal(literalSamePrefix, ArchivePaths.Mask(literalSamePrefix));

        var file = dir.File("files.zip");
        Zip(file, "A.win", "a.win");
        Assert.Contains("A.win", Assert.Throws<InvalidDataException>(() => paths.Input(file)).Message);
        Assert.Equal("A.win", File.ReadAllText(paths.Input(file + "/A.win")));
        Assert.Throws<InvalidDataException>(() => paths.Input(file + "/a.WIN"));

        foreach (var name in new[] { "../evil", "/evil", "C:/evil", "CON.txt", "sub/NUL", "data.win" })
        {
            File.Delete(file);
            Zip(file, "data.win", name);
            Assert.Throws<InvalidDataException>(() => paths.Input(file));
        }
    }

    [Fact]
    public void RejectsLinksAndBombsExceedingFreeSpace()
    {
        using var dir = new TempDir();
        // ZIP symlink (Unix mode 0120777 in upper 16 bits)
        var linkZip = dir.File("link.zip");
        using (var zip = ZipFile.Open(linkZip, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("evil");
            e.ExternalAttributes = unchecked((int)0xA1FF0000);
            using var w = new StreamWriter(e.Open());
            w.Write("/etc/passwd");
        }
        using (var paths = new ArchivePaths(TestContext.Current.CancellationToken))
            Assert.Throws<InvalidDataException>(() => paths.Input(linkZip));

        // TAR symlink (type flag '2')
        var linkTar = dir.File("link.tar");
        var tarHeader = new byte[1536];
        Encoding.ASCII.GetBytes("sym").CopyTo(tarHeader, 0);
        Encoding.ASCII.GetBytes("0000777\0").CopyTo(tarHeader, 100);
        Encoding.ASCII.GetBytes("0000000\0").CopyTo(tarHeader, 108);
        Encoding.ASCII.GetBytes("0000000\0").CopyTo(tarHeader, 116);
        Encoding.ASCII.GetBytes("00000000000\0").CopyTo(tarHeader, 124);
        Encoding.ASCII.GetBytes("00000000000\0").CopyTo(tarHeader, 136);
        Encoding.ASCII.GetBytes("        ").CopyTo(tarHeader, 148);
        tarHeader[156] = (byte)'2'; // SYMTYPE
        Encoding.ASCII.GetBytes("/etc/passwd").CopyTo(tarHeader, 157);
        Encoding.ASCII.GetBytes("ustar\0").CopyTo(tarHeader, 257);
        Encoding.ASCII.GetBytes("00").CopyTo(tarHeader, 263);
        var checksum = 0;
        for (var i = 0; i < 512; i++) checksum += tarHeader[i];
        Encoding.ASCII.GetBytes(Convert.ToString(checksum, 8).PadLeft(6, '0') + "\0 ").CopyTo(tarHeader, 148);
        File.WriteAllBytes(linkTar, tarHeader);
        using (var paths = new ArchivePaths(TestContext.Current.CancellationToken))
            Assert.Throws<InvalidDataException>(() => paths.Input(linkTar));

        // Bomb: declared size exceeds available space, and streaming gz exceeds available space
        var bombZip = dir.File("bomb.zip");
        using (var zip = ZipFile.Open(bombZip, ZipArchiveMode.Create))
        {
            using var s = zip.CreateEntry("data.win").Open();
            s.Write(new byte[4096]);
        }
        using (var paths = new ArchivePaths(TestContext.Current.CancellationToken) { FreeSpaceProvider = _ => 1024 })
            Assert.Throws<IOException>(() => paths.Input(bombZip));

        var bombGz = dir.File("data.win.gz");
        using (var fs = File.Create(bombGz))
        using (var gzs = new GZipStream(fs, CompressionLevel.Optimal))
            gzs.Write(new byte[4096]);
        using (var paths = new ArchivePaths(TestContext.Current.CancellationToken) { FreeSpaceProvider = _ => 1024 })
            Assert.Throws<IOException>(() => paths.Input(bombGz));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(256)]
    public void EncryptedZipRequiresTheRightPasswordAndNeverLeaksIt(int bits)
    {
        using var dir = new TempDir();
        var file = dir.File("private.zip");
        const string password = "a(b) c/d[e]";
        using (var zip = new ICSharpCode.SharpZipLib.Zip.ZipOutputStream(File.Create(file)) { Password = password })
        {
            zip.PutNextEntry(new ICSharpCode.SharpZipLib.Zip.ZipEntry("data.win") { AESKeySize = bits });
            zip.Write("data"u8);
        }
        using (var paths = new ArchivePaths(TestContext.Current.CancellationToken))
        {
            Assert.Throws<InvalidDataException>(() => paths.Input(file));
            Assert.Throws<InvalidDataException>(() => paths.Input(file + "(wrong)"));
            Assert.Equal("data", File.ReadAllText(paths.Input(file + "(" + password + ")/data.win")));
            Assert.Equal(file + "(***)/data.win", ArchivePaths.Mask(file + "(" + password + ")/data.win"));
            Assert.Equal(file + "(***)", ArchivePaths.Mask(file + "(" + password));
            Assert.DoesNotContain(password, ArchivePaths.Mask(file + "(" + password + ")"));
            Assert.Throws<InvalidDataException>(() => paths.Output(file + "/data.win"));
        }

        // Password callback supplies password and caches it within the same ArchivePaths instance
        var promptCount = 0;
        using (var paths = new ArchivePaths(TestContext.Current.CancellationToken)
        {
            Password = _ => { promptCount++; return password; }
        })
        {
            Assert.Equal("data", File.ReadAllText(paths.Input(file)));
            Assert.Equal("data", File.ReadAllText(paths.Input(file + "/data.win")));
            Assert.Equal(1, promptCount);
            Assert.Equal(["data.win"], paths.ListEntries(file, dataFilesOnly: true));
        }

        // Nested password masking preserves entry names and masks both passwords
        var nested = "outer.zip(first pw)/inner.7z(second/pw)/assets/game.droid";
        Assert.Equal("outer.zip(***)/inner.7z(***)/assets/game.droid", ArchivePaths.Mask(nested));
    }

    [Fact]
    public async Task DamagedDirectoryCannotDiscardOtherEntries()
    {
        using var dir = new TempDir();
        var file = dir.File("test.zip");
        Zip(file, "data.win", "other");
        using var paths = new ArchivePaths(TestContext.Current.CancellationToken);
        File.WriteAllText(paths.Output(file), "replacement");
        var written = File.GetLastWriteTimeUtc(file);
        var damaged = File.ReadAllBytes(file);
        damaged[^12] = 1;
        File.WriteAllBytes(file, damaged);
        File.SetLastWriteTimeUtc(file, written); // the damage, not the check for changes, must stop it
        await Assert.ThrowsAsync<InvalidDataException>(paths.CommitAsync);
        Assert.Equal(damaged, File.ReadAllBytes(file));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file), "*.tmp"));
    }

    [Fact]
    public async Task CancelLeavesOriginalInPlace()
    {
        using var dir = new TempDir();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var paths = new ArchivePaths(cancel.Token);
        var file = dir.File("test.zip");
        Zip(file, "data.win");
        var original = File.ReadAllBytes(file);
        File.WriteAllText(paths.Output(file), "replacement");
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(paths.CommitAsync);
        Assert.Equal(original, File.ReadAllBytes(file));
    }

    private static void AddEntry(ZipArchive zip, string name, string text, CompressionLevel level)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name, level).Open());
        writer.Write(text);
    }

    private static string ReadEntry(ZipArchive zip, string name)
    {
        using var reader = new StreamReader(zip.GetEntry(name).Open());
        return reader.ReadToEnd();
    }

    private static long DataOffset(string apk, string name)
    {
        using var file = File.OpenRead(apk);
        var entry = ZipRewrite.Read(file).Single(e => e.Name == name);
        var header = new byte[30];
        file.Seek(entry.HeaderOffset, SeekOrigin.Begin);
        file.ReadExactly(header);
        return entry.HeaderOffset + 30 + BitConverter.ToUInt16(header, 26) + BitConverter.ToUInt16(header, 28);
    }

    private static string? FindApksigner()
    {
        var sdk = Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT")
            ?? Environment.GetEnvironmentVariable("ANDROID_HOME")
            ?? "";
        var buildTools = Path.Combine(sdk, "build-tools");
        if (!Directory.Exists(buildTools)) return null;
        var name = OperatingSystem.IsWindows() ? "apksigner.bat" : "apksigner";
        return Directory.EnumerateDirectories(buildTools)
            .OrderByDescending(d => d, StringComparer.Ordinal)
            .Select(d => Path.Combine(d, name))
            .FirstOrDefault(File.Exists);
    }
}
