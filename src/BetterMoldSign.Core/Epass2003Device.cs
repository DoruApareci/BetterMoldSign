using System.Security.Cryptography;

namespace BetterMoldSign.Core;

internal sealed class Epass2003Device : IDisposable
{
    private readonly Epass2003Discovery.ReadOnlyCard card;
    private readonly Epass2003AesSession session;
    private readonly Epass2003DiscoveryResult policy;

    public Epass2003Device(SmartCardReaderInfo reader, bool signing)
    {
        if (!reader.Present || reader.AtrHex != Epass2003Discovery.ObservedAtr) throw new CryptographicException("The selected token is unavailable.");
        card = new(reader.ReaderName, protectedTransport: true, signing);
        try
        {
            policy = Epass2003Discovery.Read(card.Exchange);
            session = Epass2003Discovery.OpenSession(card.Exchange, policy);
        }
        catch { card.Dispose(); throw; }
    }

    public Epass2003DiscoveryResult Discover(bool includeKeyMetadata)
    {
        return Epass2003Discovery.ReadFiles(command => [.. Read(command), 0x90, 0],
            policy with { FipsMode = false, TransportAuthenticated = true, CardSerialHex = ReadSerial() }, 96, includeKeyMetadata);
    }

    public string ReadSerial()
    {
        byte[] serial = Read([0, 0xCA, 1, 0x80, 0]);
        if (serial.Length != 8 || serial.All(value => value == 0)) throw new CryptographicException("The token serial format was not recognized.");
        return Convert.ToHexString(serial);
    }

    private byte[] Read(byte[] command) => session.Unprotect(card.Exchange(session.ProtectReadOnly(command)));

    private byte[] Operation(byte instruction, byte p1, byte p2, byte[] data, int? replyLength)
        => session.Unprotect(card.Exchange(session.ProtectOperation(instruction, p1, p2, data, replyLength)));

    public void Login(ReadOnlySpan<byte> pin) => Epass2003PinAuthentication.Login(command =>
    {
        if (command.Length == 5) return Operation(0x84, 0, 0, [], 8);
        byte[] proof = command[5..];
        try { return Operation(0x82, 1, 0x81, proof, null); }
        finally { CryptographicOperations.ZeroMemory(proof); }
    }, pin);

    public byte[] Sign(ushort keyReference, byte[] encodedBlock)
    {
        if (encodedBlock.Length != 256) throw new NotSupportedException("This token provider supports RSA-2048 signing only.");
        _ = Operation(0x22, 0x41, 0xB8, [0x80, 1, 0x84, 0x81, 2, (byte)(keyReference >> 8), (byte)keyReference], null);
        return Operation(0x2A, 0x80, 0x86, encodedBlock, 0);
    }

    public void Dispose() { try { session.Dispose(); } finally { card.Dispose(); } }
}
