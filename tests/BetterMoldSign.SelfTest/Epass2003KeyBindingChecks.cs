using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BetterMoldSign.Core;

internal static class Epass2003KeyBindingChecks
{
    public static void Run()
    {
        using var rsa = RSA.Create(2048);
        using var other = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=Synthetic binding", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        var publicKey = rsa.ExportParameters(false);
        var forbidden = new List<(int Offset, int Length)>();
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        Field(0, BitConverter.GetBytes(3u)); Field(0x100, BitConverter.GetBytes(0u)); Field(0x102, [1, 2]); Field(0x108, [1]);
        Field(0x123, Enumerable.Repeat((byte)0xA5, 128).ToArray(), secret: true);
        Field(0x11, Enumerable.Repeat((byte)0xB6, 200).ToArray(), secret: true);
        Field(0x120, publicKey.Modulus!); Field(0x122, publicKey.Exponent!); Field(0x80000100, BitConverter.GetBytes(0x4100u));
        Field(0x80009999, [0xCC, 0xDD, 0xEE], secret: true);
        byte[] record = stream.ToArray();
        int reads = 0;
        byte[] Read(int offset, int length)
        {
            reads++;
            Check(forbidden.All(value => offset + length <= value.Offset || offset >= value.Offset + value.Length), "Requested private or unknown attribute bytes.");
            return record.AsSpan(offset, length).ToArray();
        }
        var metadata = Epass2003KeyBinding.ReadMetadata(record.Length, Read);
        Check(reads > 0 && metadata.KeyReference == 0x4100 && metadata.PublicKey.Modulus!.SequenceEqual(publicKey.Modulus!), "Public key metadata changed.");
        Check(Epass2003KeyBinding.Resolve(certificate, [1, 2], [metadata]) == 0x4100, "Exact certificate/ID match did not bind.");
        Reject(() => Epass2003KeyBinding.Resolve(certificate, [9], [metadata]));
        Reject(() => Epass2003KeyBinding.Resolve(certificate, [1, 2], [metadata with { PublicKey = other.ExportParameters(false) }]));
        Reject(() => Epass2003KeyBinding.Resolve(certificate, [1, 2], [metadata, metadata with { KeyReference = 0x4200 }]));
        Reject(() => Epass2003KeyBinding.ReadMetadata(record.Length - 1, Read));
        Reject(() => Epass2003KeyBinding.ReadMetadata(32769, Read));
        Reject(() => Epass2003KeyBinding.ReadMetadata(record.Length, (_, _) => new byte[0]));
        Console.WriteLine("Independent key binding checks passed: exact RSA/ID match, ambiguous handle rejection, and no reads of private/unknown values. Synthetic data only.");
        void Field(uint type, byte[] bytes, bool secret = false)
        {
            writer.Write(type); writer.Write((uint)bytes.Length);
            if (secret) forbidden.Add(((int)stream.Position, bytes.Length));
            writer.Write(bytes);
        }
    }
    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is InvalidDataException or CryptographicException or NotSupportedException) { return; }
        throw new InvalidOperationException("Invalid token key binding was accepted.");
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
