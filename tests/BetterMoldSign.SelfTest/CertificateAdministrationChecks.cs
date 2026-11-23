using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BetterMoldSign.Core;
using Net.Pkcs11Interop.Common;
using Net.Pkcs11Interop.HighLevelAPI;

internal static class CertificateAdministrationChecks
{
    public static void Run()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Synthetic administration test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var selection = WindowsCertificates.Describe(certificate, "MSCSP", certificate.GetCertHashString(HashAlgorithmName.SHA256), false, false);
        int approvals = 0, removes = 0;
        void Attempt(CertificateModel selected, bool approved, int copies = 1, CancellationToken token = default)
        {
            var installed = new X509Certificate2Collection();
            for (int i = 0; i < copies; i++) installed.Add(X509CertificateLoader.LoadCertificate(certificate.RawData));
            WindowsCertificateManagement.Remove(selected, installed, found =>
            {
                Check(found.RawDataMemory.Span.SequenceEqual(certificate.RawData), "Wrong certificate in confirmation.");
                approvals++; return approved;
            }, _ => removes++, token);
        }
        Attempt(selection with { Label = "forged", SubjectDN = "forged" }, true);
        Reject<OperationCanceledException>(() => Attempt(selection, false));
        Reject<ArgumentException>(() => Attempt(selection with { ProviderId = "PKCS11:test" }, true));
        Reject<ArgumentException>(() => Attempt(selection with { CertificateId = "00" }, true));
        Reject<CryptographicException>(() => Attempt(selection, true, 0));
        Reject<CryptographicException>(() => Attempt(selection, true, 2));
        Reject<OperationCanceledException>(() => Attempt(selection, true, token: new CancellationToken(true)));
        Check(approvals == 2 && removes == 1, "Removal bypassed consent or identity binding.");

        using var provider = new Pkcs11Certificates([], _ => throw new InvalidOperationException("Unexpected signing PIN request."));
        Reject<NotSupportedException>(() => provider.ChangePin(selection, (_, _) => throw new InvalidOperationException("Unexpected PIN change prompt."), default));
        byte[] der = certificate.RawData;
        var factories = new Pkcs11InteropFactories();
        CKS state = CKS.CKS_RW_PUBLIC_SESSION;
        var sessionInfo = Proxy<ISessionInfo>(m => m == "get_State" ? state : throw new InvalidOperationException(m));
        var handle = Proxy<IObjectHandle>(m => throw new InvalidOperationException(m));
        byte[] objectId = [1, 2], actual = der;
        int copiesOnToken = 1, writes = 0;
        var session = DispatchProxy.Create<ISession, Stub>();
        ((Stub)(object)session).Call = (method, args) =>
        {
            switch (method.Name)
            {
                case "get_Factories": return factories;
                case "FindAllObjects":
                    var filter = (List<IObjectAttribute>)args[0]!;
                    Check(filter.Count == 4 && filter.Single(a => a.Type == (ulong)CKA.CKA_ID).GetValueAsByteArray().SequenceEqual(objectId),
                        "Object search lost the selected certificate ID.");
                    return Enumerable.Repeat(handle, copiesOnToken).ToList();
                case "GetAttributeValue":
                    Check(((List<CKA>)args[1]!).SequenceEqual([CKA.CKA_VALUE]), "Requested more than public certificate DER.");
                    return new List<IObjectAttribute> { factories.ObjectAttributeFactory.Create(CKA.CKA_VALUE, actual) };
                case "GetSessionInfo": return sessionInfo;
                case "SetPin":
                    Check(((byte[])args[0]!).AsSpan().SequenceEqual("1234"u8) && ((byte[])args[1]!).AsSpan().SequenceEqual("5678"u8),
                        "Old and new PIN arguments differed.");
                    writes++; return null;
                default: throw new InvalidOperationException("Unexpected token operation " + method.Name);
            }
        };
        void Set(CancellationToken token = default) => Pkcs11Certificates.SetUserPin(session, objectId, der, "1234"u8.ToArray(), "5678"u8.ToArray(), token);
        Set();
        state = CKS.CKS_RW_SO_FUNCTIONS; Reject<TokenPinChangeException>(() => Set());
        state = CKS.CKS_RW_PUBLIC_SESSION; actual = [123]; Reject<TokenPinChangeException>(() => Set());
        actual = der; copiesOnToken = 2; Reject<TokenPinChangeException>(() => Set());
        copiesOnToken = 1; Reject<OperationCanceledException>(() => Set(new CancellationToken(true)));
        Check(writes == 1, "PIN change bypassed session, DER, or cancellation checks.");
        Console.WriteLine("Certificate administration checks passed with synthetic certificates and a simulated PKCS#11 session.");
    }

    private static T Proxy<T>(Func<string, object?> get) where T : class
    {
        var result = DispatchProxy.Create<T, Stub>();
        ((Stub)(object)result).Call = (m, _) => get(m.Name);
        return result;
    }

    public class Stub : DispatchProxy
    {
        public Func<MethodInfo, object?[], object?> Call { get; set; } = null!;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Call(targetMethod!, args ?? []);
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }
}
