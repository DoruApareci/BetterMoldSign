namespace BetterMoldSign.Core;

public sealed record CertificateDiscoveryResult(
    List<CertificateModel> Certificates,
    string ProcessArchitecture,
    int ConfiguredPkcs11Modules,
    IReadOnlyList<string> DiscoveryErrors);
