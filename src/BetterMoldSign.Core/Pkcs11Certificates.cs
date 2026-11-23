using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Net.Pkcs11Interop.X509Store;
using Net.Pkcs11Interop.Common;
using Net.Pkcs11Interop.HighLevelAPI;

namespace BetterMoldSign.Core;

public sealed partial class Pkcs11Certificates : IDisposable
{
    private readonly (string Path, string Fingerprint)[] modules;
    private readonly Func<string, string> requestPin;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly IReadOnlyList<string> initialDiscoveryErrors;
    private IReadOnlyList<string> discoveryErrors = Array.Empty<string>();

    public IReadOnlyList<string> DiscoveryErrors => Volatile.Read(ref discoveryErrors);

    // The host disposes providers after in-flight requests and signing identities finish.
    public void Dispose() => gate.Dispose();

    public Pkcs11Certificates(IEnumerable<string> modulePaths, Func<string, string> requestPin)
    {
        ArgumentNullException.ThrowIfNull(modulePaths);
        this.requestPin = requestPin ?? throw new ArgumentNullException(nameof(requestPin));
        var availableModules = new List<(string Path, string Fingerprint)>();
        var errors = new List<string>();
        foreach (string path in modulePaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Path.IsPathFullyQualified(path))
                throw new ArgumentException("PKCS#11 modules must use administrator-configured absolute paths.", nameof(modulePaths));
            string fullPath = Path.GetFullPath(path);
            try
            {
                using var stream = File.OpenRead(fullPath);
                availableModules.Add((fullPath, Convert.ToHexString(SHA256.HashData(stream))));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                errors.Add(DescribeModuleError(fullPath, error));
            }
        }
        modules = availableModules.DistinctBy(module => module.Fingerprint).ToArray();
        initialDiscoveryErrors = errors.AsReadOnly();
        discoveryErrors = initialDiscoveryErrors;
    }

    public List<CertificateModel> Enumerate(bool privateOnly = true, bool validated = true, CancellationToken cancellationToken = default)
    {
        gate.Wait(cancellationToken);
        var errors = new List<string>(initialDiscoveryErrors);
        try
        {
            var result = new List<CertificateModel>();
            foreach (var module in modules)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var pins = new PinProvider(null);
                    using var store = Load(module.Path, pins);
                    foreach (var slot in store.Slots)
                    {
                        var token = slot.Token;
                        if (token is null || !token.Info.Initialized) continue;
                        string providerId = ProviderId(module.Fingerprint, token.Info);
                        // No login during discovery: a hidden private object remains unconfirmed.
                        foreach (var certificate in token.Certificates)
                        {
                            if (privateOnly && !certificate.HasPrivateKeyObject) continue;
                            using var parsed = X509CertificateLoader.LoadCertificate(certificate.Info.RawData);
                            var model = WindowsCertificates.Describe(parsed, providerId,
                                certificate.Info.Id.ToLowerInvariant(), certificate.HasPrivateKeyObject, validated)
                                with { Label = certificate.Info.Label, CertificateName = WindowsCertificates.GetDisplayName(parsed, providerId, token.Info.Label) };
                            if (!validated || model.Verified == 0) result.Add(model);
                        }
                    }
                }
                catch (CryptographicException error)
                {
                    errors.Add(DescribeModuleError(module.Path, error));
                }
            }
            return result;
        }
        finally
        {
            Volatile.Write(ref discoveryErrors, errors.AsReadOnly());
            gate.Release();
        }
    }

    private static string DescribeModuleError(string path, Exception error) =>
        $"{Path.GetFileName(path)} ({IntPtr.Size * 8}-bit process): {(error.InnerException ?? error).GetType().Name}";

    // Inspect public objects without logging in. Client-supplied labels cannot select a PIN input mode.
    public bool RequiresSigningPin(CertificateModel selection)
    {
        byte[] der = Convert.FromBase64String(selection.CertificateBase64 ?? throw new ArgumentException("Certificate required."));
        gate.Wait();
        try
        {
            var module = FindModule(selection);
            using var verifiedModule = VerifyModule(module);
            return InspectLogin(selection, module, der) is { Required: true, Protected: false };
        }
        finally { gate.Release(); }
    }

    private static (bool Required, bool Protected) InspectLogin(CertificateModel selection, (string Path, string Fingerprint) module, byte[] der)
    {
        var factories = new Pkcs11InteropFactories();
        using var library = factories.Pkcs11LibraryFactory.LoadPkcs11Library(factories, module.Path, AppType.MultiThreaded);
        var matches = library.GetSlotList(SlotsType.WithTokenPresent).Select(slot => (Slot: slot, Info: slot.GetTokenInfo()))
            .Where(entry => entry.Info.TokenFlags.TokenInitialized &&
                ProviderId(module.Fingerprint, entry.Info.ManufacturerId, entry.Info.Model, entry.Info.SerialNumber, entry.Info.Label) == selection.ProviderId)
            .ToArray();
        if (matches.Length != 1) throw new CryptographicException("The selected token is absent or ambiguous.");
        var (slot, info) = matches[0];
        using var session = slot.OpenSession(SessionType.ReadOnly);
        var factory = session.Factories.ObjectAttributeFactory;
        using var certClass = factory.Create(CKA.CKA_CLASS, CKO.CKO_CERTIFICATE);
        using var x509 = factory.Create(CKA.CKA_CERTIFICATE_TYPE, CKC.CKC_X_509);
        using var id = string.IsNullOrEmpty(selection.CertificateId) ? null : factory.Create(CKA.CKA_ID, Convert.FromHexString(selection.CertificateId));
        var certificates = session.FindAllObjects(id is null ? [certClass, x509] : [certClass, x509, id]);
        int count = 0;
        foreach (var handle in certificates)
        {
            using var value = session.GetAttributeValue(handle, [CKA.CKA_VALUE]).Single();
            if (!value.CannotBeRead && der.AsSpan().SequenceEqual(value.GetValueAsByteArray())) count++;
        }
        if (count != 1) throw new CryptographicException("The selected certificate is absent or ambiguous on this token.");
        return (info.TokenFlags.LoginRequired, info.TokenFlags.ProtectedAuthenticationPath);
    }

    private (string Path, string Fingerprint) FindModule(CertificateModel selection)
    {
        var module = modules.SingleOrDefault(m => selection.ProviderId?.StartsWith($"PKCS11:{m.Fingerprint}:", StringComparison.Ordinal) == true);
        return module.Path is null ? throw new CryptographicException("The selected PKCS#11 module is not configured. Refresh certificates.") : module;
    }

    private static FileStream VerifyModule((string Path, string Fingerprint) module)
    {
        var stream = File.OpenRead(module.Path);
        try
        {
            if (Convert.ToHexString(SHA256.HashData(stream)) != module.Fingerprint)
                throw new CryptographicException("The configured module has changed.");
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    public SigningIdentity Open(CertificateModel selection, Func<string, byte[]>? operationPin = null)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (selection.ProviderId is null || !selection.ProviderId.StartsWith("PKCS11:", StringComparison.Ordinal))
            throw new ArgumentException("Unknown PKCS#11 certificate provider.", nameof(selection));
        byte[]? encoded = selection.CertificateBase64 is null ? null : Convert.FromBase64String(selection.CertificateBase64);
        if (encoded is null && string.IsNullOrEmpty(selection.CertificateId))
            throw new ArgumentException("Select a certificate returned by this server.", nameof(selection));

        var module = FindModule(selection);
        gate.Wait();
        Pkcs11X509Store? store = null;
        var pins = new PinProvider(operationPin ?? (label => Encoding.UTF8.GetBytes(requestPin(label))),
            token => ProviderId(module.Fingerprint, token) == selection.ProviderId, encoded);
        bool transferred = false;
        try
        {
            using var verifiedModule = VerifyModule(module);
            // X509Store asks for a token login while loading even public certificates.
            // Recheck the live public selection after consent, and suppress login on no-login devices.
            if (operationPin is not null && encoded is not null)
                pins.LoginRequired = InspectLogin(selection, module, encoded).Required;
            store = Load(module.Path, pins);
            var tokens = store.Slots.Select(s => s.Token)
                .Where(t => t is not null && t.Info.Initialized && ProviderId(module.Fingerprint, t.Info) == selection.ProviderId)
                .ToArray();
            if (tokens.Length != 1) throw new CryptographicException("The selected token is absent or its identity is ambiguous. Reconnect it and refresh certificates.");
            var candidates = tokens[0]!.Certificates.Where(c =>
                (encoded is null || CryptographicOperations.FixedTimeEquals(c.Info.RawData, encoded)) &&
                (string.IsNullOrEmpty(selection.CertificateId) || string.Equals(c.Info.Id, selection.CertificateId, StringComparison.OrdinalIgnoreCase))).ToArray();
            pins.Clear();
            if (candidates.Length != 1) throw new CryptographicException("The selected token certificate is absent or ambiguous. Refresh certificates.");
            var selected = candidates[0];
            if (!selected.HasPrivateKeyObject) throw new CryptographicException("The token private key is unavailable. Login may have been cancelled or middleware may not expose this key.");
            var certificate = X509CertificateLoader.LoadCertificate(selected.Info.RawData);
            RSA? key = null;
            try
            {
                WindowsCertificates.EnsureSigningUsage(certificate);
                key = selected.GetRSAPrivateKey() ?? throw new NotSupportedException("This PKCS#11 signing adapter currently requires an RSA key.");
                var ownedStore = store;
                var identity = new SigningIdentity(certificate, key, () =>
                {
                    try { ownedStore.Dispose(); }
                    finally { pins.Dispose(); gate.Release(); }
                });
                transferred = true;
                return identity;
            }
            catch { key?.Dispose(); certificate.Dispose(); throw; }
        }
        finally
        {
            if (!transferred)
            {
                try { store?.Dispose(); }
                finally { pins.Dispose(); gate.Release(); }
            }
        }
    }

    private static string ProviderId(string moduleFingerprint, Pkcs11TokenInfo token) =>
        ProviderId(moduleFingerprint, token.Manufacturer, token.Model, token.SerialNumber, token.Label);

    private static string ProviderId(string moduleFingerprint, string manufacturer, string model, string serial, string label)
    {
        string metadata = string.Join('\0', manufacturer, model, serial, label);
        return $"PKCS11:{moduleFingerprint}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(metadata)))}";
    }

    private static Pkcs11X509Store Load(string path, IPinProvider pins)
    {
        try { return new Pkcs11X509Store(path, pins); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new CryptographicException($"Cannot load PKCS#11 module '{path}' in this {IntPtr.Size * 8}-bit process. Check DLL architecture, vendor dependencies, and middleware installation.", ex);
        }
    }

    private sealed class PinProvider(Func<string, byte[]>? requestPin, Func<Pkcs11TokenInfo, bool>? matchesToken = null, byte[]? expectedDer = null) : IPinProvider, IDisposable
    {
        private readonly List<byte[]> issuedPins = [];
        public bool LoginRequired { get; set; } = true;

        public GetPinResult GetTokenPin(Pkcs11X509StoreInfo store, Pkcs11SlotInfo slot, Pkcs11TokenInfo token) => Get(token);

        public GetPinResult GetKeyPin(Pkcs11X509StoreInfo store, Pkcs11SlotInfo slot, Pkcs11TokenInfo token, Pkcs11X509CertificateInfo certificate) =>
            expectedDer is not null && !certificate.RawData.AsSpan().SequenceEqual(expectedDer) ? new GetPinResult(true, null) : Get(token);

        private GetPinResult Get(Pkcs11TokenInfo token)
        {
            if (!LoginRequired || requestPin is null || matchesToken?.Invoke(token) != true) return new GetPinResult(cancel: true, pin: null);
            if (token.HasProtectedAuthenticationPath) return new GetPinResult(cancel: false, pin: null);
            byte[] bytes = requestPin(token.Label);
            if (bytes.Length == 0) return new GetPinResult(cancel: true, pin: null);
            issuedPins.Add(bytes);
            return new GetPinResult(cancel: false, pin: bytes);
        }

        public void Clear()
        {
            foreach (var pin in issuedPins) CryptographicOperations.ZeroMemory(pin);
            issuedPins.Clear();
        }

        public void Dispose() => Clear();
    }
}
