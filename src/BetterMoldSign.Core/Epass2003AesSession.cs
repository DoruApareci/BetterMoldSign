using System.Security.Cryptography;

namespace BetterMoldSign.Core;

/// <summary>Non-FIPS AES transport codec. No native I/O or retained user PINs.</summary>
public sealed class Epass2003AesSession : IDisposable
{
    private readonly byte[] encryptionKey;
    private readonly byte[] macKey;
    private readonly byte[] counter;
    private readonly byte[] hostAuthentication;
    private readonly object sync = new();
    private bool authenticated, awaitingResponse, disposed;

    private Epass2003AesSession(byte[] encryption, byte[] mac, byte[] initialCounter, byte[] authentication)
        => (encryptionKey, macKey, counter, hostAuthentication) = (encryption, mac, initialCounter, authentication);

    public static byte[] InitializeUpdateCommand(ReadOnlySpan<byte> hostChallenge)
    {
        if (hostChallenge.Length != 8) throw new ArgumentException("An eight-byte fresh host challenge is required.");
        return [0x80, 0x50, 0, 0, 8, .. hostChallenge, 28];
    }

    public static Epass2003AesSession Create(ReadOnlySpan<byte> transportEncryptionKey, ReadOnlySpan<byte> transportMacKey, ReadOnlySpan<byte> hostChallenge, ReadOnlySpan<byte> initializeUpdateReply)
    {
        if (transportEncryptionKey.Length != 16 || transportMacKey.Length != 16 || hostChallenge.Length != 8)
            throw new ArgumentException("AES transport keys must be 16 bytes and the host challenge eight bytes.");
        if (initializeUpdateReply.Length != 30 || initializeUpdateReply[^2] != 0x90 || initializeUpdateReply[^1] != 0)
            throw new CryptographicException("A successful non-FIPS 28-byte initialization response is required.");
        ReadOnlySpan<byte> cardChallenge = initializeUpdateReply.Slice(12, 8);
        byte[] derivation = [.. cardChallenge[4..], .. hostChallenge[..4], .. cardChallenge[..4], .. hostChallenge[4..]];
        byte[] encryption = [], mac = [];
        bool transferred = false;
        try
        {
            encryption = Ecb(transportEncryptionKey, derivation);
            mac = Ecb(transportMacKey, derivation);
            byte[] expected = Cbc(encryption, Pad([.. hostChallenge, .. cardChallenge]), new byte[16]);
            bool valid = CryptographicOperations.FixedTimeEquals(expected.AsSpan(16, 8), initializeUpdateReply.Slice(20, 8));
            CryptographicOperations.ZeroMemory(expected);
            if (!valid) throw new CryptographicException("Token card proof failed. No host authentication may be sent.");
            byte[] proofBlocks = Cbc(encryption, Pad([.. cardChallenge, .. hostChallenge]), new byte[16]);
            byte[] hostProof = proofBlocks.AsSpan(16, 8).ToArray();
            CryptographicOperations.ZeroMemory(proofBlocks);
            byte[] authenticationMac = Cbc(mac, Pad([0x84, 0x82, 3, 0, 16, .. hostProof]), new byte[16]);
            byte[] initialCounter = new byte[16];
            authenticationMac.AsSpan(0, 8).CopyTo(initialCounter);
            byte[] authentication = [0x84, 0x82, 3, 0, 16, .. hostProof, .. authenticationMac.AsSpan(0, 8)];
            CryptographicOperations.ZeroMemory(authenticationMac);
            CryptographicOperations.ZeroMemory(hostProof);
            var result = new Epass2003AesSession(encryption, mac, initialCounter, authentication);
            transferred = true;
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derivation);
            if (!transferred) { CryptographicOperations.ZeroMemory(encryption); CryptographicOperations.ZeroMemory(mac); }
        }
    }

    public byte[] ExternalAuthenticateCommand()
    {
        lock (sync) { EnsureAlive(); if (authenticated) throw new InvalidOperationException("Transport is already authenticated."); return hostAuthentication.ToArray(); }
    }

    public void AcceptAuthentication(ReadOnlySpan<byte> reply)
    {
        lock (sync)
        {
            EnsureAlive();
            if (authenticated || !reply.SequenceEqual(new byte[] { 0x90, 0 }))
            {
                Dispose();
                throw new CryptographicException("Transport authentication failed; this session cannot be retried.");
            }
            authenticated = true;
            CryptographicOperations.ZeroMemory(hostAuthentication);
        }
    }

    public byte[] ProtectReadOnly(ReadOnlySpan<byte> command)
    {
        bool read = command.Length == 5 && command[0] == 0 && command[1] == 0xB0 && command[2] < 0x80 && command[4] is > 0 and <= 112;
        bool select = command.Length == 7 && command[..5].SequenceEqual(new byte[] { 0, 0xA4, 0, 0, 2 });
        bool serial = command.SequenceEqual(new byte[] { 0, 0xCA, 1, 0x80, 0 });
        if (!read && !select && !serial) throw new ArgumentException("Unsupported public token read command.");
        return Protect([0x0C, command[1], command[2], command[3]], select ? command[5..] : [], read ? command[4] : 0);
    }

    /// <summary>Caller must obtain local signing consent before using the user-authentication or signing operations.</summary>
    public byte[] ProtectOperation(byte instruction, byte p1, byte p2, ReadOnlySpan<byte> data, int? replyLength)
    {
        bool challenge = instruction == 0x84 && p1 == 0 && p2 == 0 && data.IsEmpty && replyLength == 8;
        bool login = instruction == 0x82 && p1 == 1 && p2 == 0x81 && data.Length == 8 && replyLength is null;
        bool environment = instruction == 0x22 && p1 == 0x41 && p2 == 0xB8 && data.Length == 7 && data[..5].SequenceEqual(new byte[] { 0x80, 1, 0x84, 0x81, 2 }) && replyLength is null;
        bool signature = instruction == 0x2A && p1 == 0x80 && p2 == 0x86 && data.Length == 256 && replyLength == 0;
        if (!challenge && !login && !environment && !signature) throw new ArgumentException("Operation is outside the supported token signing protocol.");
        return Protect([0x0C, instruction, p1, p2], data, replyLength);
    }

    private byte[] Protect(ReadOnlySpan<byte> header, ReadOnlySpan<byte> data, int? replyLength)
    {
        lock (sync)
        {
            EnsureAlive();
            if (!authenticated || awaitingResponse) throw new InvalidOperationException("Authenticate once and complete the pending response first.");
            IncrementCounter();
            byte[] objects = [];
            if (!data.IsEmpty)
            {
                byte[] padded = Pad(data);
                byte[] cipher;
                try { cipher = Cbc(encryptionKey, padded, new byte[16]); }
                finally { CryptographicOperations.ZeroMemory(padded); }
                int length = cipher.Length + 1;
                objects = length <= 127 ? [0x87, (byte)length, 1, .. cipher]
                    : [0x87, 0x82, (byte)(length >> 8), (byte)length, 1, .. cipher];
            }
            if (replyLength is not null) objects = [.. objects, 0x97, 1, (byte)replyLength.Value];
            byte[] macInput = [.. Pad(header), .. Pad(objects)];
            byte[] mac = Cbc(macKey, macInput, counter);
            byte[] body = [.. objects, 0x8E, 8, .. mac.AsSpan(mac.Length - 16, 8)];
            CryptographicOperations.ZeroMemory(mac);
            awaitingResponse = true;
            byte[] lengthBytes = body.Length <= 255 ? [(byte)body.Length] : [0, (byte)(body.Length >> 8), (byte)body.Length];
            return replyLength is null ? [.. header, .. lengthBytes, .. body] : [.. header, .. lengthBytes, .. body, (byte)replyLength.Value];
        }
    }

    public byte[] Unprotect(ReadOnlySpan<byte> response)
    {
        lock (sync)
        {
            EnsureAlive();
            if (!awaitingResponse) throw new InvalidOperationException("No protected response is pending.");
            try
            {
                if (response.Length is < 16 or > 4096)
                    throw new CryptographicException($"Invalid protected response size ({response.Length} bytes{(response.Length >= 2 ? $", outer SW {response[^2]:X2}{response[^1]:X2}" : "")}).");
                int offset = 0, cipherOffset = -1, cipherLength = 0;
                if (response[0] == 0x87)
                {
                    offset = 1;
                    int length = response[offset++];
                    if (length == 0x82)
                    {
                        if (response.Length < 4) throw new CryptographicException("Truncated encrypted response.");
                        length = response[offset++] * 256 + response[offset++];
                        if (length <= 127) throw new CryptographicException("Invalid encrypted response length encoding.");
                    }
                    else if (length >= 0x80) throw new CryptographicException("Unsupported encrypted response length encoding.");
                    if (length < 17 || length > response.Length - offset || response[offset++] != 1 || (length - 1) % 16 != 0)
                        throw new CryptographicException("Invalid encrypted response object.");
                    cipherOffset = offset; cipherLength = length - 1; offset += cipherLength;
                }
                if (response.Length - offset != 16 || response[offset] != 0x99 || response[offset + 1] != 2
                    || response[offset + 4] != 0x8E || response[offset + 5] != 8)
                    throw new CryptographicException("Protected status and MAC must occur exactly once and in order.");
                int macOffset = offset + 4;
                byte[] computed = Cbc(macKey, Pad(response[..macOffset]), counter);
                bool valid = CryptographicOperations.FixedTimeEquals(computed.AsSpan(computed.Length - 16, 8), response.Slice(macOffset + 2, 8));
                CryptographicOperations.ZeroMemory(computed);
                if (!valid || response[offset + 2] != response[^2] || response[offset + 3] != response[^1])
                    throw new CryptographicException("Protected response authentication failed.");
                ushort statusWord = (ushort)((response[offset + 2] << 8) | response[offset + 3]);
                if (statusWord != 0x9000)
                    throw new Epass2003CardStatusException(statusWord);
                byte[] plaintext = [];
                if (cipherOffset >= 0)
                {
                    using var aes = Aes.Create(); aes.Key = encryptionKey;
                    byte[] padded = aes.DecryptCbc(response.Slice(cipherOffset, cipherLength), new byte[16], PaddingMode.None);
                    try
                    {
                        int end = padded.Length - 1;
                        while (end >= 0 && padded[end] == 0) end--;
                        if (end < 0 || padded[end] != 0x80) throw new CryptographicException("Invalid protected response padding.");
                        plaintext = padded.AsSpan(0, end).ToArray();
                    }
                    finally { CryptographicOperations.ZeroMemory(padded); }
                }
                awaitingResponse = false;
                return plaintext;
            }
            catch { Dispose(); throw; }
        }
    }

    private void IncrementCounter()
    {
        for (int i = counter.Length - 1; i >= 0; i--)
            if (++counter[i] != 0) return;
        Dispose();
        throw new CryptographicException("Transport counter exhausted.");
    }
    private void EnsureAlive() => ObjectDisposedException.ThrowIf(disposed, this);
    private static byte[] Pad(ReadOnlySpan<byte> input)
    {
        byte[] padded = new byte[(input.Length / 16 + 1) * 16];
        input.CopyTo(padded); padded[input.Length] = 0x80; return padded;
    }
    private static byte[] Ecb(ReadOnlySpan<byte> key, ReadOnlySpan<byte> input)
    {
        using var aes = Aes.Create(); byte[] copy = key.ToArray();
        try { aes.Key = copy; return aes.EncryptEcb(input, PaddingMode.None); }
        finally { CryptographicOperations.ZeroMemory(copy); }
    }
    private static byte[] Cbc(ReadOnlySpan<byte> key, ReadOnlySpan<byte> input, ReadOnlySpan<byte> iv)
    {
        using var aes = Aes.Create(); byte[] copy = key.ToArray();
        try { aes.Key = copy; return aes.EncryptCbc(input, iv, PaddingMode.None); }
        finally { CryptographicOperations.ZeroMemory(copy); }
    }
    public void Dispose()
    {
        lock (sync)
        {
            CryptographicOperations.ZeroMemory(encryptionKey); CryptographicOperations.ZeroMemory(macKey);
            CryptographicOperations.ZeroMemory(counter); CryptographicOperations.ZeroMemory(hostAuthentication);
            disposed = true;
        }
    }
}
