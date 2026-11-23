using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BetterMoldSign.Core;

public sealed class Epass2003Certificates : IDisposable
{
    public const string ProviderPrefix = "PCSC:EPASS2003:";
    private readonly Func<string, byte[]> requestPin;
    private readonly Func<SmartCardDiscoveryResult> inventory;
    private readonly Func<SmartCardReaderInfo, Epass2003DiscoveryResult> discover;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, (Epass2003DiscoveryResult Snapshot, DateTimeOffset Expires)> cache = [];
    private readonly object cacheSync = new();
    private IReadOnlyList<string> errors = [];
    public IReadOnlyList<string> DiscoveryErrors => Volatile.Read(ref errors);

    public Epass2003Certificates(Func<string, byte[]> requestPin, Func<SmartCardDiscoveryResult>? inventory = null,
        Func<SmartCardReaderInfo, Epass2003DiscoveryResult>? discover = null)
    {
        this.requestPin = requestPin ?? throw new ArgumentNullException(nameof(requestPin));
        this.inventory = inventory ?? SmartCardDiscovery.Discover;
        this.discover = discover ?? (reader => { using var device = new Epass2003Device(reader, signing: false); return device.Discover(false); });
    }

    public List<CertificateModel> Enumerate(bool validated, CancellationToken token = default) => Enumerate(validated, token, passive: false);
    public List<CertificateModel> EnumerateCached(bool validated, CancellationToken token = default) => Enumerate(validated, token, passive: true);
    private List<CertificateModel> Enumerate(bool validated, CancellationToken token, bool passive)
    {
        var readers = inventory();
        var candidates = readers.Readers.Where(IsSupported).ToArray();
        var problems = new List<string>(readers.Errors);
        var result = new List<CertificateModel>();
        lock (cacheSync)
            foreach (string key in cache.Keys.Where(key => !candidates.Any(reader => CacheKey(reader) == key)).ToArray()) cache.Remove(key);
        foreach (var reader in candidates)
        {
            token.ThrowIfCancellationRequested();
            Epass2003DiscoveryResult? snapshot;
            bool stale;
            lock (cacheSync)
            {
                bool found = cache.TryGetValue(CacheKey(reader), out var item);
                snapshot = found ? item.Snapshot : null;
                stale = !found || item.Expires < DateTimeOffset.UtcNow;
            }
            if (stale && !passive)
            {
                gate.Wait(token);
                try
                {
                    lock (cacheSync)
                        if (cache.TryGetValue(CacheKey(reader), out var current) && current.Expires >= DateTimeOffset.UtcNow)
                        { snapshot = current.Snapshot; stale = false; }
                    if (stale)
                    {
                        snapshot = discover(reader);
                        _ = ProviderId(snapshot.CardSerialHex);
                        lock (cacheSync) cache[CacheKey(reader)] = (snapshot, DateTimeOffset.UtcNow.AddMinutes(2));
                    }
                }
                catch (Exception error) when (error is CryptographicException or InvalidDataException or NotSupportedException)
                {
                    snapshot = null;
                    lock (cacheSync) cache.Remove(CacheKey(reader));
                    problems.Add("Independent ePass discovery failed (" + error.GetType().Name + "). Reinsert the token or refresh explicitly.");
                }
                finally { gate.Release(); }
            }
            if (snapshot is null) continue;
            problems.AddRange(snapshot.Errors);
            string providerId = ProviderId(snapshot.CardSerialHex);
            foreach (var item in snapshot.Certificates)
            {
                using var certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(item.CertificateBase64));
                using var rsa = certificate.GetRSAPublicKey();
                if (rsa?.KeySize != 2048) continue;
                try { WindowsCertificates.EnsureSigningUsage(certificate); }
                catch (CryptographicException) { continue; }
                var model = WindowsCertificates.Describe(certificate, providerId, certificate.GetCertHashString(HashAlgorithmName.SHA256), false, validated)
                    with { KeyAvailability = "unconfirmed", CertificateName = WindowsCertificates.GetDisplayName(certificate, providerId, "independent ePass") };
                if (!validated || model.Verified == 0) result.Add(model);
            }
        }
        Volatile.Write(ref errors, problems.Distinct().ToArray());
        return result.DistinctBy(value => (value.ProviderId, value.CertificateBase64)).ToList();
    }

    // Caller obtains consent first; the PIN is requested lazily after document hashing, outside any card transaction.
    public SigningIdentity Open(CertificateModel selection, Action? beforePrivateUse = null, Func<string, byte[]>? operationPin = null)
    {
        if (selection.ProviderId?.StartsWith(ProviderPrefix, StringComparison.Ordinal) != true || selection.ProviderId.Length != ProviderPrefix.Length + 64
            || !selection.ProviderId[ProviderPrefix.Length..].All(char.IsAsciiHexDigit) || selection.CertificateBase64 is null)
            throw new ArgumentException("Select an independent token certificate returned by this server.");
        var certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(selection.CertificateBase64));
        try
        {
            WindowsCertificates.EnsureSigningUsage(certificate);
            using var publicKey = certificate.GetRSAPublicKey() ?? throw new NotSupportedException("The token provider requires RSA.");
            if (publicKey.KeySize != 2048) throw new NotSupportedException("The independent provider currently supports RSA-2048.");
            string hash = certificate.GetCertHashString(HashAlgorithmName.SHA256);
            if (selection.CertificateId is not null && !string.Equals(selection.CertificateId, hash, StringComparison.OrdinalIgnoreCase))
                throw new CryptographicException("Certificate identity mismatch.");
            byte[] der = certificate.RawData.ToArray();
            string providerId = ProviderPrefix + selection.ProviderId[ProviderPrefix.Length..].ToUpperInvariant();
            return new SigningIdentity(certificate, new Epass2003RsaKey(publicKey.ExportParameters(false),
                block => Sign(providerId, hash, der, block, beforePrivateUse, operationPin ?? requestPin)));
        }
        catch { certificate.Dispose(); throw; }
    }

    private byte[] Sign(string providerId, string certificateHash, byte[] der, byte[] block, Action? beforePrivateUse, Func<string, byte[]> operationPin)
    {
        beforePrivateUse?.Invoke();
        if (!inventory().Readers.Any(IsSupported)) throw new CryptographicException("The selected token is unavailable. No PIN was requested.");
        byte[] pin = operationPin("STISC USB token — independent provider");
        try
        {
            if (pin.Length == 0) throw new OperationCanceledException("PIN entry cancelled.");
            beforePrivateUse?.Invoke();
            gate.Wait();
            try
            {
                foreach (var reader in inventory().Readers.Where(IsSupported))
                {
                    using var device = new Epass2003Device(reader, signing: true);
                    if (ProviderId(device.ReadSerial()) != providerId) continue;
                    var snapshot = device.Discover(includeKeyMetadata: true);
                    var matches = snapshot.Certificates.Where(value => CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(value.CertificateBase64), der)).ToArray();
                    var handles = snapshot.BoundKeys.Where(value => value.CertificateSha256 == certificateHash).ToArray();
                    if (matches.Length != 1 || handles.Length != 1) throw new CryptographicException("The approved certificate has no unique signing handle on this card.");
                    device.Login(pin);
                    return device.Sign(handles[0].KeyReference, block);
                }
                throw new CryptographicException("The selected token was removed or replaced. No PIN authentication was sent.");
            }
            finally { gate.Release(); }
        }
        finally { CryptographicOperations.ZeroMemory(pin); }
    }

    private static bool IsSupported(SmartCardReaderInfo reader) => reader.Present && reader.AtrHex == Epass2003Discovery.ObservedAtr;
    private static string CacheKey(SmartCardReaderInfo reader) => reader.ReaderName + "|" + reader.AtrHex + "|" + reader.EventCounter;
    private static string ProviderId(string? serial)
    {
        if (serial is null || serial.Length != 16) throw new InvalidDataException("Missing token serial.");
        return ProviderPrefix + Convert.ToHexString(SHA256.HashData(Convert.FromHexString(serial)));
    }
    public void Dispose() => gate.Dispose();
}
