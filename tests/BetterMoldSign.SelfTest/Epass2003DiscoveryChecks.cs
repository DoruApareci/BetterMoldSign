using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BetterMoldSign.Core;

internal static class Epass2003DiscoveryChecks
{
    public static void Run()
    {
        int calls = 0;
        var secured = Epass2003Discovery.Read(command => { calls++; Check(command.SequenceEqual(new byte[] { 0, 0xCA, 1, 0x86, 0 }), "Unexpected policy command."); return Reply(Policy(1)); });
        Check(secured.SecureMessagingRequired && secured.MessagingCipherIdentifier == 2 && secured.FipsMode is null && secured.Certificates.Count == 0 && calls == 1, "Secure policy attempted an unprotected file read or invented a mode.");
        byte[] fipsPolicy = [.. Policy(1), 0x85, 13, .. new byte[13], 0x87, 1, 1];
        fipsPolicy[2] = 1;
        var fips = Epass2003Discovery.Read(_ => Reply(fipsPolicy));
        Check(fips.SecureMessagingRequired && fips.FipsMode == true && fips.MessagingCipherIdentifier == 1, "FIPS capability was misclassified.");
        calls = 0;
        Reject(() => Epass2003Discovery.ReadProtected(_ => { calls++; return Reply(fipsPolicy); }));
        Check(calls == 1, "Unsupported FIPS profile reached transport authentication.");
        calls = 0;
        byte[] aesPolicy = Policy(1); aesPolicy[2] = 1;
        Reject(() => Epass2003Discovery.ReadProtected(command =>
        {
            calls++;
            if (calls == 1) return Reply(aesPolicy);
            Check(calls == 2 && command.Length == 14 && command[0] == 0x80 && command[1] == 0x50, "Failed card proof reached host authentication.");
            return Reply(new byte[28]);
        }));
        Check(calls == 2, "Failed card proof was retried.");
        foreach (var response in new[] { new byte[] { 0x69, 0x82 }, new byte[] { 0x90 }, new byte[259], Reply(new byte[] { 0x84, 1, 0 }), Reply(Policy(0).Concat(new byte[] { 0x84, 1, 0 }).ToArray()) })
        {
            calls = 0;
            Reject(() => Epass2003Discovery.Read(_ => { calls++; return response; }));
            Check(calls == 1, "Malformed policy or card failure caused a retry or authentication attempt.");
        }
        using var rsa = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=Synthetic independent token", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        byte[] record;
        using (var stream = new MemoryStream())
        {
            using var writer = new BinaryWriter(stream);
            Attribute(0, BitConverter.GetBytes(1u)); Attribute(0x80, BitConverter.GetBytes(0u));
            Attribute(0x102, [1, 2]); Attribute(0x11, certificate.RawData);
            record = stream.ToArray();
            void Attribute(uint type, byte[] value) { writer.Write(type); writer.Write((uint)value.Length); writer.Write(value); }
        }
        byte[] directory = new byte[90];
        Entry(directory.AsSpan(0, 30), 0x6001, "cert0001", record.Length);
        Entry(directory.AsSpan(30, 30), 0x6002, "prvk0001", 100);
        Entry(directory.AsSpan(60, 30), 0x6003, "cert0002", 16);
        ushort selected = 0;
        int chunks = 0;
        bool shortDirectoryRead = false;
        byte[] Exchange(byte[] command)
        {
            if (command.SequenceEqual(new byte[] { 0, 0xCA, 1, 0x86, 0 })) return Reply(Policy(0));
            if (command.Length == 7 && command[1] == 0xA4)
            {
                selected = BinaryPrimitives.ReadUInt16BigEndian(command.AsSpan(5));
                Check(selected is 0x2003 or 0x6F01 or 0x6001 or 0x6003, "Discovery selected a private/unknown object file.");
                return selected == 0x6F01 ? Reply([0x6F, 4, 0x80, 2, 0, (byte)directory.Length]) : Reply([]);
            }
            Check(command.Length == 5 && command[0] == 0 && command[1] == 0xB0 && command[4] is > 0 and <= 200, "Discovery issued a non-read command.");
            int offset = BinaryPrimitives.ReadUInt16BigEndian(command.AsSpan(2, 2));
            byte[] content = selected == 0x6F01 ? directory : selected == 0x6003 ? new byte[16] : record;
            if (selected == 0x6001) chunks++;
            int count = command[4] - (selected == 0x6F01 && shortDirectoryRead ? 1 : 0);
            return Reply(content.AsSpan(offset, count).ToArray());
        }
        var result = Epass2003Discovery.Read(Exchange);
        Check(!result.SecureMessagingRequired && result.Certificates.Count == 1 && result.Errors.Count == 1 && chunks > 1, "Public discovery failed bounded multi-chunk reads or malformed-slot isolation.");
        Check(result.Certificates.Single().Sha256 == certificate.GetCertHashString(HashAlgorithmName.SHA256)
            && result.Certificates.Single().CertificateBase64 == Convert.ToBase64String(certificate.RawData)
            && result.Certificates.Single().ObjectIdHex == "0102", "Public certificate or ID changed during discovery.");
        shortDirectoryRead = true; chunks = 0;
        Reject(() => Epass2003Discovery.Read(Exchange));
        Check(chunks == 0, "Truncated directory reached a certificate file.");
        shortDirectoryRead = false;
        Entry(directory.AsSpan(30, 30), 0x6001, "prvk0001", 100);
        chunks = 0;
        Reject(() => Epass2003Discovery.Read(Exchange));
        Check(chunks == 0, "Ambiguous file directory reached a certificate read.");
        Console.WriteLine("Independent token discovery checks passed: transcript-only policy gating, bounded public reads, and ambiguous file rejection; no native API called.");
    }

    private static byte[] Policy(byte secure)
    {
        byte[] value = new byte[17];
        value[0] = 0x80; value[1] = 1; value[2] = 2;
        value[3] = 0x81; value[4] = 9;
        value[14] = 0x84; value[15] = 1; value[16] = secure;
        return value;
    }
    private static byte[] Reply(byte[] payload) => [.. payload, 0x90, 0];
    private static void Entry(Span<byte> entry, ushort fid, string name, int length)
    {
        entry.Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(entry, fid);
        System.Text.Encoding.ASCII.GetBytes("pkcs11").CopyTo(entry.Slice(2));
        System.Text.Encoding.ASCII.GetBytes(name).CopyTo(entry.Slice(12));
        BinaryPrimitives.WriteUInt16LittleEndian(entry.Slice(26), (ushort)length);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.Slice(28), 1);
    }
    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is InvalidDataException or NotSupportedException or CryptographicException) { return; }
        throw new InvalidOperationException("Unsafe token response was accepted.");
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
