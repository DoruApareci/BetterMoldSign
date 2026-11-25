using BetterMoldSign.Core;

namespace BetterMoldSign.Server;

public sealed record SignDataInput
{
    public string? Data { get; init; }
    public string? ContentType { get; init; }
    public string? Algorithm { get; init; }
    public string? SignFormat { get; init; }
    public string? SignatureReference { get; init; }
    public string? SignatureType { get; init; }
    public CertificateModel? Certificate { get; init; }
    public bool SelectCertificateInReview { get; init; }
    public PdfSignatureAppearanceOptions? PdfAppearance { get; init; }
    public string? HttpCallBackURL { get; init; }
    public string? HttpCallBackID { get; init; }
}

public sealed record SignHashInput
{
    public string? Digest { get; init; }
    public string? Algorithm { get; init; }
    public string Padding { get; init; } = "PKCS1";
    public CertificateModel? Certificate { get; init; }
}
