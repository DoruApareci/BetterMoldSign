using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BetterMoldSign.Core;

internal static class Epass2003ObjectChecks
{
    public static void Run()
    {
        using var rsa = RSA.Create(2048);
        using var source = new CertificateRequest("CN=Synthetic public object", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        byte[] der = source.RawData;
        byte[] Record(params (uint Type, byte[] Value)[] values)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            foreach (var (type, value) in values) { writer.Write(type); writer.Write((uint)value.Length); writer.Write(value); }
            return stream.ToArray();
        }
        var cls = (0u, BitConverter.GetBytes(1u));
        var type = (0x80u, BitConverter.GetBytes(0u));
        var value = (0x11u, der);
        var id = (0x102u, new byte[] { 0xA1, 0, 0xB2 });
        byte[] encoded = Record(value, (0x80001234u, new byte[] { 1, 2, 3 }), type, id, cls);
        var parsed = Epass2003Objects.ParseCertificate(encoded);
        using (parsed.Certificate)
            Check(parsed.Certificate.RawData.SequenceEqual(der) && parsed.Id!.SequenceEqual(id.Item2), "Reordered attributes changed DER or binary ID.");
        var missing = Epass2003Objects.ParseCertificate(Record(cls, type, value));
        using (missing.Certificate) Check(missing.Id is null, "Missing ID was invented.");
        var empty = Epass2003Objects.ParseCertificate(Record(cls, type, value, (0x102u, Array.Empty<byte>())));
        using (empty.Certificate) Check(empty.Id!.Length == 0, "Empty ID was changed.");
        foreach (byte[] bad in new[]
        {
            Array.Empty<byte>(), new byte[1_048_577], encoded[..^1], encoded.Concat(new byte[] { 0 }).ToArray(),
            Record(cls, type, value, cls), Record(cls, type, value, id, id), Record(cls, type, value, value),
            Record((0u, BitConverter.GetBytes(3u)), type, value), Record(cls, (0x80u, BitConverter.GetBytes(1u)), value),
            Record(cls, type, (0x11u, new byte[] { 0x30, 0 })), Record(cls, type, (0x11u, der.Concat(new byte[] { 0 }).ToArray())),
            Record(cls, type, value, (0x102u, new byte[257])), Record((0u, new byte[] { 1 }), type, value),
            Record(cls, type), Record(type, value), Record(cls, value),
            new byte[] { 0, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF },
            Record(Enumerable.Repeat((0x80001234u, Array.Empty<byte>()), 257).ToArray())
        }) Reject(bad);
        Console.WriteLine("Independent token object checks passed: public class, exact DER, binary IDs, attribute bounds, and duplicate rejection; no hardware accessed.");
    }
    private static void Reject(byte[] bytes)
    {
        try { var value = Epass2003Objects.ParseCertificate(bytes); value.Certificate.Dispose(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Malformed public token object was accepted.");
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
