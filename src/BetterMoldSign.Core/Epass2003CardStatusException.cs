using System.Security.Cryptography;

namespace BetterMoldSign.Core;

/// <summary>The protected card response carried an authenticated failure status.</summary>
public sealed class Epass2003CardStatusException : CryptographicException
{
    public ushort StatusWord { get; }

    internal Epass2003CardStatusException(ushort statusWord)
        : base($"The card returned authenticated status {statusWord:X4}.") => StatusWord = statusWord;
}
