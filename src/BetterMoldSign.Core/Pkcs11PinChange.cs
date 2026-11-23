using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Net.Pkcs11Interop.Common;
using Net.Pkcs11Interop.HighLevelAPI;

namespace BetterMoldSign.Core;

public sealed partial class Pkcs11Certificates
{
    public void ChangePin(CertificateModel selection, Func<X509Certificate2, string, (byte[] Current, byte[] Replacement)> prompt,
        CancellationToken cancellationToken)
    {
        var module = modules.SingleOrDefault(m => selection.ProviderId?.StartsWith($"PKCS11:{m.Fingerprint}:", StringComparison.Ordinal) == true);
        if (module.Path is null) throw new NotSupportedException("PIN changes require a token from an explicitly configured PKCS#11 module.");
        byte[] der = Convert.FromBase64String(selection.CertificateBase64 ?? throw new ArgumentException("Certificate required."));
        byte[] objectId = Convert.FromHexString(selection.CertificateId ?? throw new ArgumentException("Certificate ID required."));
        using var certificate = X509CertificateLoader.LoadCertificate(der);
        cancellationToken.ThrowIfCancellationRequested();
        var pins = prompt(certificate, Path.GetFileName(module.Path));
        try
        {
            gate.Wait(cancellationToken);
            try
            {
                using var moduleFile = File.OpenRead(module.Path);
                if (Convert.ToHexString(SHA256.HashData(moduleFile)) != module.Fingerprint)
                    throw new CryptographicException("The configured module has changed.");
                var factories = new Pkcs11InteropFactories();
                using var library = factories.Pkcs11LibraryFactory.LoadPkcs11Library(factories, module.Path, AppType.MultiThreaded);
                bool Matches(ITokenInfo info) => info.TokenFlags.TokenInitialized && !string.IsNullOrWhiteSpace(info.SerialNumber) &&
                    ProviderId(module.Fingerprint, info.ManufacturerId, info.Model, info.SerialNumber, info.Label) == selection.ProviderId;
                var slots = library.GetSlotList(SlotsType.WithTokenPresent).Where(slot => Matches(slot.GetTokenInfo())).ToArray();
                if (slots.Length != 1) throw new TokenPinChangeException("The selected token is absent or ambiguous.");
                using var session = slots[0].OpenSession(SessionType.ReadWrite);
                var info = slots[0].GetTokenInfo();
                if (!Matches(info)) throw new TokenPinChangeException("The selected token has changed.");
                if (info.TokenFlags.ProtectedAuthenticationPath)
                    throw new NotSupportedException("This token requires PIN entry on its protected reader.");
                if (!info.TokenFlags.UserPinInitialized || info.TokenFlags.UserPinLocked || info.TokenFlags.WriteProtected)
                    throw new TokenPinChangeException("The token reports an unavailable user PIN or write protection.");
                if (pins.Current.Length == 0 || pins.Replacement.Length == 0 || (ulong)pins.Replacement.Length < info.MinPinLen ||
                    (ulong)pins.Replacement.Length > info.MaxPinLen)
                    throw new TokenPinChangeException("The new PIN length is outside the token's allowed range.");
                SetUserPin(session, objectId, der, pins.Current, pins.Replacement, cancellationToken);
            }
            catch (Pkcs11Exception error)
            {
                throw new TokenPinChangeException(error.RV switch
                {
                    CKR.CKR_PIN_INCORRECT => "Incorrect current PIN. No retry was made.",
                    CKR.CKR_PIN_LOCKED => "The token user PIN is locked.",
                    CKR.CKR_PIN_INVALID or CKR.CKR_PIN_LEN_RANGE or CKR.CKR_PIN_TOO_WEAK => "The token rejected the new PIN.",
                    CKR.CKR_FUNCTION_NOT_SUPPORTED => "This PKCS#11 module does not support PIN changes.",
                    _ => "The token did not confirm a PIN change. No retry was made."
                });
            }
            finally { gate.Release(); }
        }
        finally { CryptographicOperations.ZeroMemory(pins.Current); CryptographicOperations.ZeroMemory(pins.Replacement); }
    }

    internal static void SetUserPin(ISession session, byte[] objectId, byte[] der, byte[] current, byte[] replacement, CancellationToken token)
    {
        var factory = session.Factories.ObjectAttributeFactory;
        using var certClass = factory.Create(CKA.CKA_CLASS, CKO.CKO_CERTIFICATE);
        using var x509 = factory.Create(CKA.CKA_CERTIFICATE_TYPE, CKC.CKC_X_509);
        using var persistent = factory.Create(CKA.CKA_TOKEN, true);
        using var id = factory.Create(CKA.CKA_ID, objectId);
        var certificates = session.FindAllObjects([certClass, x509, persistent, id]);
        int matches = 0;
        foreach (var handle in certificates)
        {
            using var value = session.GetAttributeValue(handle, [CKA.CKA_VALUE]).Single();
            if (!value.CannotBeRead && der.AsSpan().SequenceEqual(value.GetValueAsByteArray())) matches++;
        }
        if (matches != 1) throw new TokenPinChangeException("The selected certificate is absent or ambiguous on this token.");
        // In an SO session C_SetPIN changes the officer credential. Use only the public user-PIN path.
        if (session.GetSessionInfo().State != CKS.CKS_RW_PUBLIC_SESSION)
            throw new TokenPinChangeException("PIN change requires a public read/write token session.");
        token.ThrowIfCancellationRequested();
        session.SetPin(current, replacement);
    }
}

public sealed class TokenPinChangeException(string message) : CryptographicException(message);
