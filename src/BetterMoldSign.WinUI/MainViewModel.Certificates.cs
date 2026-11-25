using BetterMoldSign.Core;

namespace BetterMoldSign.WinUI;

public sealed partial class MainViewModel
{
    public Task SetCertificateUseAsync(CertificateItem certificate, bool useForSigning) => RunAsync(() =>
    {
        if (!Certificates.Contains(certificate)) throw new InvalidOperationException("Refresh the certificate list before changing this certificate.");
        // Persist first. A failed write leaves every displayed provider and signing selection unchanged.
        profile.SetCertificatePreference(certificate.Sha256, useForSigning, useForSigning);
        foreach (var peer in Certificates.Where(item => string.Equals(item.Sha256, certificate.Sha256, StringComparison.OrdinalIgnoreCase)))
            peer.UseForSigning = useForSigning;
        CertificateItem? selected = SelectedCertificate;
        SigningCertificates.Clear();
        foreach (var item in Certificates.Where(item => item.UseForSigning && item.CanSign)) SigningCertificates.Add(item);
        SelectedCertificate = selected is not null && SigningCertificates.Contains(selected) ? selected : null;
        Status = "Certificate preference saved.";
        return Task.CompletedTask;
    });
}
