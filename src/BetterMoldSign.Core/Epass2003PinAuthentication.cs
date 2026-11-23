using System.Buffers.Binary;
using System.Security.Cryptography;

namespace BetterMoldSign.Core;

public static class Epass2003PinAuthentication
{
    /// <summary>One on-card user login, after local signing consent. The caller owns and clears the supplied PIN.</summary>
    public static void Login(Func<byte[], byte[]> protectedExchange, ReadOnlySpan<byte> pin)
    {
        ArgumentNullException.ThrowIfNull(protectedExchange);
        if (pin.Length is < 1 or > 128) throw new ArgumentException("Enter a nonempty PIN of at most 128 UTF-8 bytes.");
        byte[] derivation = new byte[24];
        byte[] command = new byte[13];
        bool authenticationSent = false;
        try
        {
            byte[] challenge = protectedExchange([0, 0x84, 0, 0, 8]);
            if (challenge.Length != 8) throw new CryptographicException("Unexpected token challenge length; PIN authentication was not sent.");
            // Fixed by this device's user-authentication protocol; document digest policy is unchanged.
            SHA1.HashData(pin, derivation.AsSpan(0, 20));
            BinaryPrimitives.WriteUInt32BigEndian(derivation.AsSpan(20), (uint)pin.Length);
            using var des = TripleDES.Create(); des.Key = derivation;
            byte[] proof = des.EncryptCbc(challenge, new byte[8], PaddingMode.None);
            try
            {
                command[1] = 0x82; command[2] = 1; command[3] = 0x81; command[4] = 8;
                proof.CopyTo(command, 5);
                authenticationSent = true;
                byte[] response = protectedExchange(command);
                if (response.Length != 0) throw new CryptographicException("Unexpected user authentication response.");
            }
            finally { CryptographicOperations.ZeroMemory(proof); }
        }
        catch (Epass2003CardStatusException error) when (authenticationSent)
        {
            throw new Epass2003PinException(error.StatusWord, error);
        }
        finally { CryptographicOperations.ZeroMemory(derivation); CryptographicOperations.ZeroMemory(command); }
    }
}

public sealed class Epass2003PinException : CryptographicException
{
    public ushort StatusWord { get; }
    public Epass2003PinException(ushort statusWord, Exception? inner = null) : base(
        statusWord is 0x6983 or 0x63C0 ? "The token user PIN is blocked."
        : (statusWord & 0xFFF0) == 0x63C0 ? $"Incorrect PIN. The card reports {statusWord & 15} attempt(s) remaining. No retry was made."
        : $"User PIN authentication failed (authenticated status {statusWord:X4}). No retry was made.", inner)
        => StatusWord = statusWord;
}
