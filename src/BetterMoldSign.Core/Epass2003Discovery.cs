using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace BetterMoldSign.Core;

public sealed record Epass2003PublicCertificate(string Sha256, string CertificateBase64, string? ObjectIdHex);
public sealed record Epass2003BoundKey(string CertificateSha256, ushort KeyReference);
public sealed record Epass2003DiscoveryResult(bool SecureMessagingRequired, byte MessagingCipherIdentifier, bool? FipsMode, IReadOnlyList<Epass2003PublicCertificate> Certificates, bool TransportAuthenticated = false)
{
    public IReadOnlyList<string> Errors { get; init; } = [];
    public IReadOnlyList<Epass2003BoundKey> BoundKeys { get; init; } = [];
    public string? CardSerialHex { get; init; }
}

/// <summary>Explicit read-only investigation of the observed STISC token profile; not a signing provider.</summary>
public static class Epass2003Discovery
{
    public const string ObservedAtr = "3B9F958131FE9F006646530501001171DF000000000013";

    public static Epass2003DiscoveryResult Read(SmartCardReaderInfo reader) => ReadCard(reader, protectedTransport: false);
    public static Epass2003DiscoveryResult ReadProtected(SmartCardReaderInfo reader) => ReadCard(reader, protectedTransport: true);
    public static Epass2003DiscoveryResult ReadBinding(SmartCardReaderInfo reader) => ReadCard(reader, protectedTransport: true, includeKeyMetadata: true);
    private static Epass2003DiscoveryResult ReadCard(SmartCardReaderInfo reader, bool protectedTransport, bool includeKeyMetadata = false)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows PC/SC is required.");
        if (!reader.Present || !string.Equals(reader.AtrHex, ObservedAtr, StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("This read-only probe is restricted to the observed token ATR.");
        using var card = new ReadOnlyCard(reader.ReaderName, protectedTransport);
        return protectedTransport ? ReadProtected(card.Exchange, includeKeyMetadata) : Read(card.Exchange);
    }

    public static Epass2003DiscoveryResult ReadProtected(Func<byte[], byte[]> exchange, bool includeKeyMetadata = false)
    {
        var policy = Read(exchange);
        if (!policy.SecureMessagingRequired)
        {
            if (includeKeyMetadata) throw new NotSupportedException("Key metadata requires the verified protected token profile.");
            return policy;
        }
        if (policy.MessagingCipherIdentifier != 1 || policy.FipsMode == true)
            throw new NotSupportedException("Only the verified non-FIPS AES transport format is implemented.");
        using var session = OpenSession(exchange, policy);
        return ReadFiles(command => [.. session.Unprotect(exchange(session.ProtectReadOnly(command))), 0x90, 0],
            policy with { FipsMode = false, TransportAuthenticated = true }, 96, includeKeyMetadata);
    }

    internal static Epass2003AesSession OpenSession(Func<byte[], byte[]> exchange, Epass2003DiscoveryResult policy)
    {
        if (!policy.SecureMessagingRequired || policy.MessagingCipherIdentifier != 1 || policy.FipsMode == true)
            throw new NotSupportedException("The signing provider requires the verified protected AES profile.");
        byte[] challenge = RandomNumberGenerator.GetBytes(8);
        byte[] initialization = exchange(Epass2003AesSession.InitializeUpdateCommand(challenge));
        // Public Feitian/OpenSC defaults, statically matched against the copied vendor module; not user PINs.
        byte[] publicDefault = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];
        var session = Epass2003AesSession.Create(publicDefault, publicDefault, challenge, initialization);
        // An absent FIPS capability is not a downgrade: Create requires the exact 28-byte format and valid card proof.
        try { session.AcceptAuthentication(exchange(session.ExternalAuthenticateCommand())); return session; }
        catch { session.Dispose(); throw; }
    }

    // The injected exchange permits transcript checks without a card or vendor library.
    public static Epass2003DiscoveryResult Read(Func<byte[], byte[]> exchange)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        byte[] capabilities = Send(exchange, [0, 0xCA, 1, 0x86, 0]);
        if (capabilities.Length < 17 || !capabilities.AsSpan(0, 2).SequenceEqual(new byte[] { 0x80, 1 }))
            throw new NotSupportedException("Token capability layout was not recognized.");
        bool? secure = null;
        for (int offset = 0; offset < capabilities.Length;)
        {
            if (capabilities.AsSpan(offset).IndexOfAnyExcept((byte)0) < 0) break;
            if (capabilities.Length - offset < 2) throw new InvalidDataException("Truncated token capability.");
            byte tag = capabilities[offset++];
            int length = capabilities[offset++];
            if (length > capabilities.Length - offset) throw new InvalidDataException("Truncated token capability value.");
            if (tag == 0x84)
            {
                if (secure is not null || offset != 16 || length != 1) throw new InvalidDataException("Ambiguous token messaging policy.");
                secure = capabilities[offset] != 0;
            }
            offset += length;
        }
        if (secure is null) throw new NotSupportedException("Token messaging policy was not recognized.");
        bool? fips = capabilities.Length < 35 ? null : capabilities[2] == 1 && capabilities.AsSpan(32, 3).SequenceEqual(new byte[] { 0x87, 1, 1 });
        // No secure-channel authentication or PIN experiment is permitted by this discovery path.
        if (secure.Value) return new(true, capabilities[2], fips, []);
        return ReadFiles(exchange, new(false, capabilities[2], fips, []), 200);
    }

    internal static Epass2003DiscoveryResult ReadFiles(Func<byte[], byte[]> exchange, Epass2003DiscoveryResult policy, int chunkSize, bool includeKeyMetadata = false)
    {
        _ = Select(0x2003);
        byte[] directoryInfo = Select(0x6F01);
        if (directoryInfo.Length < 6 || directoryInfo[0] != 0x6F || directoryInfo[1] != directoryInfo.Length - 2 || directoryInfo[2] != 0x80 || directoryInfo[3] != 2)
            throw new InvalidDataException("Unrecognized token directory file information.");
        int directoryLength = BinaryPrimitives.ReadUInt16BigEndian(directoryInfo.AsSpan(4));
        if (directoryLength is <= 0 or > 7680 || directoryLength % 30 != 0) throw new InvalidDataException("Unsupported token directory size.");
        byte[] directory = ReadFile(directoryLength);
        var files = new List<(ushort Fid, int Length)>();
        var keyFiles = new List<(ushort Fid, int Length)>();
        var identifiers = new HashSet<ushort>();
        for (int offset = 0; offset < directory.Length; offset += 30)
        {
            ReadOnlySpan<byte> entry = directory.AsSpan(offset, 30);
            ushort fid = BinaryPrimitives.ReadUInt16LittleEndian(entry);
            if (fid is 0 or 0xFFFF) continue;
            if (!identifiers.Add(fid)) throw new InvalidDataException("Ambiguous token file identifier.");
            if (!Name(entry.Slice(2, 10)).Equals("pkcs11", StringComparison.Ordinal)) continue;
            string name = Name(entry.Slice(12, 12));
            if (name.Length != 8 || name.AsSpan(4).IndexOfAnyExceptInRange('0', '9') >= 0) continue;
            bool certificateFile = name.StartsWith("cert", StringComparison.Ordinal);
            if (!certificateFile && (!includeKeyMetadata || !name.StartsWith("prvk", StringComparison.Ordinal))) continue;
            int length = BinaryPrimitives.ReadUInt16LittleEndian(entry.Slice(26));
            if (fid is 0x2003 or 0x3F00 or 0x6F01 || length is <= 0 or > 32768 || BinaryPrimitives.ReadUInt16LittleEndian(entry.Slice(28)) == 0)
                throw new InvalidDataException("Invalid token certificate file metadata.");
            if (certificateFile) files.Add((fid, length)); else keyFiles.Add((fid, length));
            if (files.Count > 32 || keyFiles.Count > 32) throw new InvalidDataException("Too many token object files.");
        }
        var certificates = new List<Epass2003PublicCertificate>();
        var errors = new List<string>();
        foreach (var file in files)
        {
            _ = Select(file.Fid);
            byte[] record = ReadFile(file.Length);
            try
            {
                var parsed = Epass2003Objects.ParseCertificate(record);
                using var certificate = parsed.Certificate;
                certificates.Add(new(certificate.GetCertHashString(HashAlgorithmName.SHA256), Convert.ToBase64String(certificate.RawData), parsed.Id is null ? null : Convert.ToHexString(parsed.Id)));
            }
            catch (InvalidDataException error) { errors.Add($"Certificate object 0x{file.Fid:X4}: {error.Message}"); }
        }
        var bindings = new List<Epass2003BoundKey>();
        if (includeKeyMetadata)
        {
            var keys = new List<Epass2003KeyMetadata>();
            bool invalidKey = false;
            foreach (var file in keyFiles)
            {
                _ = Select(file.Fid);
                try { keys.Add(Epass2003KeyBinding.ReadMetadata(file.Length, ReadRange)); }
                catch (Exception error) when (error is InvalidDataException or NotSupportedException)
                { invalidKey = true; errors.Add($"Key metadata 0x{file.Fid:X4}: {error.Message}"); }
            }
            if (!invalidKey)
                foreach (var item in certificates)
                {
                    using var certificate = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificate(Convert.FromBase64String(item.CertificateBase64));
                    try { bindings.Add(new(item.Sha256, Epass2003KeyBinding.Resolve(certificate, item.ObjectIdHex is null ? [] : Convert.FromHexString(item.ObjectIdHex), keys))); }
                    catch (CryptographicException error) { errors.Add(error.Message); }
                }
        }
        return policy with { Certificates = certificates, Errors = errors, BoundKeys = bindings };

        byte[] Select(ushort fid) => Send(exchange, [0, 0xA4, 0, 0, 2, (byte)(fid >> 8), (byte)fid]);
        byte[] ReadFile(int length) => ReadRange(0, length);
        byte[] ReadRange(int start, int length)
        {
            byte[] bytes = new byte[length];
            for (int offset = 0; offset < length;)
            {
                int count = Math.Min(chunkSize, length - offset);
                int position = start + offset;
                byte[] part = Send(exchange, [0, 0xB0, (byte)(position >> 8), (byte)position, (byte)count]);
                if (part.Length != count) throw new InvalidDataException("Token file read returned an unexpected length.");
                part.CopyTo(bytes, offset);
                offset += count;
            }
            return bytes;
        }
    }

    private static byte[] Send(Func<byte[], byte[]> exchange, byte[] command)
    {
        byte[] response = exchange(command) ?? throw new InvalidDataException("Missing card response.");
        if (response.Length is < 2 or > 258) throw new InvalidDataException("Invalid short card response length.");
        ushort status = BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(response.Length - 2));
        if (status != 0x9000) throw new CryptographicException($"Read-only token command failed (SW {status:X4}).");
        return response[..^2];
    }

    private static string Name(ReadOnlySpan<byte> bytes)
    {
        int end = bytes.IndexOf((byte)0);
        if (end >= 0) bytes = bytes[..end];
        if (bytes.IndexOfAnyExceptInRange((byte)0x20, (byte)0x7E) >= 0) throw new InvalidDataException("Invalid token file name.");
        return Encoding.ASCII.GetString(bytes);
    }

    internal sealed class ReadOnlyCard : IDisposable
    {
        private nint context;
        private nint handle;
        private bool transaction;
        private readonly uint protocol;
        private readonly bool protectedTransport;
        private readonly bool signing;
        private readonly byte[] response = new byte[4096];
        public ReadOnlyCard(string reader, bool protectedTransport, bool signing = false)
        {
            this.protectedTransport = protectedTransport;
            this.signing = signing;
            Check(SCardEstablishContext(0, 0, 0, out context));
            try
            {
                Check(SCardConnect(context, reader, 2, 3, out handle, out protocol));
                if (protocol is not (1 or 2)) throw new NotSupportedException("Unsupported card protocol.");
                // Serialize selection/read sequences without requiring other applications to disconnect.
                using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                using (deadline.Token.Register(() => _ = SCardCancel(context)))
                    Check(SCardBeginTransaction(handle));
                transaction = true;
                byte[] atr = new byte[36];
                uint count = (uint)atr.Length;
                Check(SCardGetAttrib(handle, 0x90303, atr, ref count));
                if (count > atr.Length || !atr.AsSpan(0, (int)count).SequenceEqual(Convert.FromHexString(ObservedAtr)))
                    throw new CryptographicException("The card changed before discovery.");
            }
            catch { Dispose(); throw; }
        }
        public byte[] Exchange(byte[] command)
        {
            // User PIN authentication, signing, writes and reset remain unavailable, including in protected mode.
            bool allowed = command.Length == 5 && (command.AsSpan(0, 4).SequenceEqual(new byte[] { 0, 0xCA, 1, 0x86 }) || command[0] == 0 && command[1] == 0xB0)
                || command.Length == 7 && command.AsSpan(0, 5).SequenceEqual(new byte[] { 0, 0xA4, 0, 0, 2 });
            if (protectedTransport)
                allowed |= command.Length == 14 && command.AsSpan(0, 5).SequenceEqual(new byte[] { 0x80, 0x50, 0, 0, 8 }) && command[^1] == 28
                    || command.Length == 21 && command.AsSpan(0, 5).SequenceEqual(new byte[] { 0x84, 0x82, 3, 0, 16 })
                    || command.Length == 19 && command[0] == 0x0C && command[1] == 0xB0
                    || command.Length == 19 && command[0] == 0x0C && command[1] == 0xCA && command[2] == 1 && command[3] == 0x80
                    || command.Length == 38 && command[0] == 0x0C && command[1] == 0xA4;
            if (signing)
                allowed |= command[0] == 0x0C && (
                    command.Length == 19 && command[1] == 0x84 && command[2] == 0 && command[3] == 0
                    || command.Length == 34 && command[1] == 0x82 && command[2] == 1 && command[3] == 0x81
                    || command.Length == 34 && command[1] == 0x22 && command[2] == 0x41 && command[3] == 0xB8
                    || command.Length == 298 && command[1] == 0x2A && command[2] == 0x80 && command[3] == 0x86);
            if (!allowed) throw new InvalidOperationException("Command is outside read-only discovery.");
            var request = new IoRequest { Protocol = protocol, Length = 8 };
            uint length = (uint)response.Length;
            Check(SCardTransmit(handle, ref request, command, (uint)command.Length, 0, response, ref length));
            if (length > response.Length) throw new InvalidDataException("Invalid card response length.");
            return response[..(int)length];
        }
        public void Dispose()
        {
            if (transaction) { _ = SCardEndTransaction(handle, 0); transaction = false; }
            if (handle != 0) { _ = SCardDisconnect(handle, 0); handle = 0; }
            if (context != 0) { _ = SCardReleaseContext(context); context = 0; }
        }
        private static void Check(int status)
        {
            if (status != 0) throw new CryptographicException($"Windows card operation failed (0x{unchecked((uint)status):X8}).");
        }
        [StructLayout(LayoutKind.Sequential)] private struct IoRequest { public uint Protocol; public uint Length; }
        [DllImport("winscard.dll", ExactSpelling = true)] private static extern int SCardEstablishContext(uint scope, nint reserved1, nint reserved2, out nint context);
        [DllImport("winscard.dll", ExactSpelling = true)] private static extern int SCardReleaseContext(nint context);
        [DllImport("winscard.dll", EntryPoint = "SCardConnectW", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int SCardConnect(nint context, string reader, uint share, uint protocols, out nint card, out uint protocol);
        [DllImport("winscard.dll", ExactSpelling = true)] private static extern int SCardGetAttrib(nint card, uint attribute, [Out] byte[] bytes, ref uint length);
        [DllImport("winscard.dll", ExactSpelling = true)] private static extern int SCardBeginTransaction(nint card);
        [DllImport("winscard.dll", ExactSpelling = true)] private static extern int SCardEndTransaction(nint card, uint disposition);
        [DllImport("winscard.dll", ExactSpelling = true)] private static extern int SCardCancel(nint context);
        [DllImport("winscard.dll", ExactSpelling = true)] private static extern int SCardTransmit(nint card, ref IoRequest request, byte[] command, uint commandLength, nint receiveRequest, [Out] byte[] response, ref uint length);
        [DllImport("winscard.dll", ExactSpelling = true)] private static extern int SCardDisconnect(nint card, uint disposition);
    }
}
