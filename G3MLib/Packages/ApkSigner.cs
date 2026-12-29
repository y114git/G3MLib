using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.Cms;
using Org.BouncyCastle.Asn1.Nist;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Asn1.X9;
using Org.BouncyCastle.Cms;
using Org.BouncyCastle.Crypto.Operators;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Utilities.Collections;

namespace G3MLib.Packages;

// Signs an APK with the JAR signature (Android below 7) and APK Signature Scheme v2, replacing only the old signature files:
// everything else under META-INF, such as service registrations, is part of the app.
internal static class ApkSigner
{
    private const int Chunk = 1024 * 1024;
    private const uint RsaPkcs1Sha256 = 0x0103;
    private const uint EcdsaSha256 = 0x0201;
    private const uint EcdsaSha512 = 0x0202;
    private const uint SchemeV2 = 0x7109871a;

    public static void Sign(string file, string certificatePem, CancellationToken cancellationToken)
    {
        using var certificate = ApkPackage.ReadPem(certificatePem);
        using var key = ApkPackage.SigningKey(certificate);
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".sign";
        try
        {
            using (var output = File.Open(temp, FileMode.CreateNew, FileAccess.ReadWrite))
            {
                SignJar(file, output, certificate, key, cancellationToken);
                SignWholeFile(output, certificate, key, cancellationToken);
            }

            File.Move(temp, file, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static void SignJar(string file, Stream output, X509Certificate2 certificate, AsymmetricAlgorithm key, CancellationToken cancellationToken)
    {
        using var source = File.OpenRead(file);
        var entries = ZipRewrite.Read(source, out var comment);
        var writer = new ZipRewrite(output);
        var manifest = new MemoryStream();
        var sections = new List<(string Name, byte[] Section)>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var warned = false;
        Header(manifest, "Manifest-Version", "1.0");
        Header(manifest, "Created-By", "G3M");
        manifest.Write("\r\n"u8);

        using (var content = File.OpenRead(file))
        using (var zip = new ZipArchive(content, ZipArchiveMode.Read))
        {
            foreach (var (entry, packed) in entries.Zip(zip.Entries))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ApkPackage.IsSignature(entry.Name)) continue;
                writer.Copy(source, entry, cancellationToken);
                if (entry.Name.EndsWith('/')) continue;
                if (!warned && !names.Add(entry.Name))
                {
                    ApkPackage.WarnDuplicate(entry.Name);
                    warned = true;
                }
                var section = new MemoryStream();
                Header(section, "Name", entry.Name);
                using (var data = packed.Open()) Header(section, "SHA-256-Digest", Convert.ToBase64String(SHA256.HashData(data)));
                section.Write("\r\n"u8);
                var bytes = section.ToArray();
                sections.Add((entry.Name, bytes));
                manifest.Write(bytes);
            }
        }

        var signature = new MemoryStream();
        Header(signature, "Signature-Version", "1.0");
        Header(signature, "SHA-256-Digest-Manifest", Convert.ToBase64String(SHA256.HashData(manifest.ToArray())));
        Header(signature, "X-Android-APK-Signed", "2"); // refuses the file when the v2 signature was removed
        signature.Write("\r\n"u8);
        foreach (var (name, section) in sections)
        {
            Header(signature, "Name", name);
            Header(signature, "SHA-256-Digest", Convert.ToBase64String(SHA256.HashData(section)));
            signature.Write("\r\n"u8);
        }

        var sf = signature.ToArray();
        var block = key is RSA ? "META-INF/CERT.RSA" : "META-INF/CERT.EC";
        foreach (var (name, bytes) in new[] { ("META-INF/MANIFEST.MF", manifest.ToArray()), ("META-INF/CERT.SF", sf), (block, Pkcs7(sf, certificate, key)) })
        {
            using var stream = new MemoryStream(bytes);
            writer.Add(name, stream, stored: false, cancellationToken);
        }

        writer.Finish(comment);
    }

    // One "Key: value" header; a line holds at most 72 bytes and goes on after a space on the next one.
    private static void Header(Stream to, string key, string value)
    {
        if (value.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0) throw new InvalidDataException("Unsafe archive path.");
        var line = Encoding.UTF8.GetBytes(key + ": " + value).AsSpan();
        for (var first = true; first || line.Length > 0; first = false)
        {
            if (!first) to.WriteByte((byte)' ');
            var take = Math.Min(line.Length, first ? 70 : 69);
            to.Write(line[..take]);
            to.Write("\r\n"u8);
            line = line[take..];
        }
    }

    private static byte[] Pkcs7(byte[] content, X509Certificate2 certificate, AsymmetricAlgorithm privateKey)
    {
        var signer = new Org.BouncyCastle.X509.X509CertificateParser().ReadCertificate(certificate.RawData);
        if (privateKey is ECDsa ec)
        {
            // Android's JAR signer writes id-ecPublicKey here and names SHA-256 separately.
            var digest = new AlgorithmIdentifier(NistObjectIdentifiers.IdSha256, DerNull.Instance);
            var id = new SignerIdentifier(new IssuerAndSerialNumber(signer.IssuerDN, signer.SerialNumber));
            var signature = ec.SignData(content, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            var info = new SignerInfo(id, digest, (Asn1Set)null, new AlgorithmIdentifier(X9ObjectIdentifiers.IdECPublicKey, DerNull.Instance), new DerOctetString(signature), null);
            var data = new SignedData(new DerSet(digest), new ContentInfo(CmsObjectIdentifiers.Data, null), new DerSet(signer.CertificateStructure), null, new DerSet(info));
            return new ContentInfo(CmsObjectIdentifiers.SignedData, data).GetDerEncoded();
        }

        var key = PrivateKeyFactory.CreateKey(privateKey.ExportPkcs8PrivateKey());
        var generator = new CmsSignedDataGenerator();
        generator.AddSignerInfoGenerator(new SignerInfoGeneratorBuilder().SetDirectSignature(true).Build(new Asn1SignatureFactory("SHA256WITHRSA", key), signer));
        generator.AddCertificates(CollectionUtilities.CreateStore(new[] { signer }));
        return generator.Generate(new CmsProcessableByteArray(content), encapsulate: false).GetEncoded(Asn1Encodable.Der);
    }

    // https://source.android.com/docs/security/features/apksigning/v2: the block goes between the entries and the central directory.
    private static void SignWholeFile(Stream apk, X509Certificate2 certificate, AsymmetricAlgorithm key, CancellationToken cancellationToken)
    {
        var tail = new byte[(int)Math.Min(apk.Length, 22 + ushort.MaxValue)];
        apk.Seek(-tail.Length, SeekOrigin.End);
        apk.ReadExactly(tail);
        var end = tail.Length - 22;
        while (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end)) != 0x06054b50) end--;
        var record = tail[end..];
        long directoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(16));
        var directory = new byte[BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(12))];
        apk.Position = directoryOffset;
        apk.ReadExactly(directory);

        var algorithm = key is RSA ? RsaPkcs1Sha256 : key.KeySize > 256 ? EcdsaSha512 : EcdsaSha256;
        var hash = algorithm == EcdsaSha512 ? HashAlgorithmName.SHA512 : HashAlgorithmName.SHA256;
        var digests = new List<byte[]>();
        var buffer = new byte[5 + Chunk];
        void Digest(Stream from, long length)
        {
            for (; length > 0; length -= Chunk)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var size = (int)Math.Min(Chunk, length);
                buffer[0] = 0xa5;
                BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(1), size);
                from.ReadExactly(buffer, 5, size);
                digests.Add(CryptographicOperations.HashData(hash, buffer.AsSpan(0, 5 + size)));
            }
        }

        apk.Position = 0;
        Digest(apk, directoryOffset);
        using (var stream = new MemoryStream(directory)) Digest(stream, directory.Length);
        using (var stream = new MemoryStream(record)) Digest(stream, record.Length);
        var digestSize = digests[0].Length;
        var top = new byte[5 + digestSize * digests.Count];
        top[0] = 0x5a;
        BinaryPrimitives.WriteInt32LittleEndian(top.AsSpan(1), digests.Count);
        for (var i = 0; i < digests.Count; i++) digests[i].CopyTo(top, 5 + digestSize * i);

        var signedData = Join(
            Prefixed(Prefixed(Join(UInt32(algorithm), Prefixed(CryptographicOperations.HashData(hash, top))))),
            Prefixed(Prefixed(certificate.RawData)),
            Prefixed([]));
        var signature = key is RSA rsa ? rsa.SignData(signedData, hash, RSASignaturePadding.Pkcs1)
            : ((ECDsa)key).SignData(signedData, hash, DSASignatureFormat.Rfc3279DerSequence);
        var signer = Join(
            Prefixed(signedData),
            Prefixed(Prefixed(Join(UInt32(algorithm), Prefixed(signature)))),
            Prefixed(certificate.PublicKey.ExportSubjectPublicKeyInfo()));
        var value = Prefixed(Prefixed(signer));
        var pair = Join(UInt64(4 + value.Length), UInt32(SchemeV2), value);
        var blockSize = UInt64(pair.Length + 24); // the pairs, the second size and the magic
        var block = Join(blockSize, pair, blockSize, "APK Sig Block 42"u8.ToArray());

        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(16), checked((uint)(directoryOffset + block.Length)));
        apk.Position = directoryOffset;
        apk.Write(block);
        apk.Write(directory);
        apk.Write(record);
        apk.SetLength(apk.Position);
    }

    private static byte[] Join(params byte[][] parts) => [.. parts.SelectMany(part => part)];

    private static byte[] Prefixed(byte[] value) => Join(UInt32((uint)value.Length), value);

    private static byte[] UInt32(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        return bytes;
    }

    private static byte[] UInt64(long value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        return bytes;
    }
}
