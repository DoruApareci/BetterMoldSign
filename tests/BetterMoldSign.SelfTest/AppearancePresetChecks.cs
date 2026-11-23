using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BetterMoldSign.Core;

internal static class AppearancePresetChecks
{
    public static void Run()
    {
        string root = Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "appearance-preset-" + Guid.NewGuid().ToString("N"));
        var database = new ProfileDatabase(Path.Combine(root, "profile.db"), "preset-test");
        string original = database.GetSignatureProfiles().Single(value => value.IsActive).Id;
        database.EnsureBuiltInSignatureProfiles();
        var preset = database.GetSignatureProfiles().Single(value => value.Id == SignatureAppearancePresets.MoldSignStyleId);
        Check(database.GetSignatureProfiles().Single(value => value.IsActive).Id == original, "Existing default was replaced.");
        Check(preset.Appearance.LogoPosition == "Right" && preset.Appearance.FontFamily == "Times New Roman"
            && preset.Appearance.FontSize == 10 && preset.Appearance.WidthMillimetres == 58.8 && preset.Appearance.HeightMillimetres == 20.79
            && !preset.Appearance.ShowBorder && preset.Appearance.FooterBox && File.Exists(preset.Appearance.LogoImagePath), "Built-in preset or artwork is missing.");
        preset.Appearance.Validate(); database.EnsureBuiltInSignatureProfiles(true);
        Check(database.GetSignatureProfiles().Count == 2 && database.GetSignatureProfiles().Single(value => value.IsActive).Id == original,
            "Repeated seeding changed existing preferences.");
        string migratedDirectory = Path.Combine(root, "migrated"); Directory.CreateDirectory(migratedDirectory);
        File.Copy(Path.Combine(root, "profile.db"), Path.Combine(migratedDirectory, "profile.db"));
        var migrated = new ProfileDatabase(Path.Combine(migratedDirectory, "profile.db"), "different-machine");
        var migratedPreset = migrated.GetSignatureProfiles().Single(value => value.Id == preset.Id);
        Check(SHA256.HashData(File.ReadAllBytes(preset.Appearance.LogoImagePath!)).SequenceEqual(SHA256.HashData(File.ReadAllBytes(migratedPreset.Appearance.LogoImagePath!)))
            && migratedPreset.Appearance.LogoImagePath!.StartsWith(migratedDirectory, StringComparison.OrdinalIgnoreCase), "Artwork did not transfer with the database.");
        database.DeleteSignatureProfile(preset.Id); database.EnsureBuiltInSignatureProfiles();
        Check(database.GetSignatureProfiles().Count == 1, "A deleted preset was unexpectedly recreated.");
        var firstRun = new ProfileDatabase(Path.Combine(root, "first-run", "profile.db")); firstRun.EnsureBuiltInSignatureProfiles(true);
        Check(firstRun.GetSignatureProfiles().Single(value => value.IsActive).Id == preset.Id, "Fresh profiles did not select the preset.");

        var invalid = preset.Appearance.Copy(); invalid.LogoPosition = "Unknown"; Reject(invalid.Validate);
        invalid = preset.Appearance.Copy(); invalid.FontFamily = "Unknown"; Reject(invalid.Validate);
        invalid = preset.Appearance.Copy(); invalid.Reason = "invalid\nreason"; Reject(invalid.Validate);
        using var key = RSA.Create(2048);
        using var cert = new CertificateRequest("CN=Synthetic appearance signer", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        byte[] document = DocumentTemplate.CreateLoremPdf();
        foreach (string position in new[] { "Left", "Right", "Top", "Bottom" })
        {
            var appearance = migratedPreset.Appearance.Copy(); appearance.LogoPosition = position;
            byte[] signed = PdfSigning.Sign(document, cert, appearance: appearance);
            Check(signed.AsSpan(0, document.Length).SequenceEqual(document) && DocumentVerification.VerifyPdf(signed).IsValid,
                "The preset damaged the PDF or its signature at " + position + ".");
            File.WriteAllBytes(Path.Combine(root, position + ".pdf"), signed);
        }
        Console.WriteLine("Appearance preset checks passed: non-destructive seeding, DB artwork transfer, deleted-profile preservation and signed PDF image positions.");
    }
    private static void Reject(Action action) { try { action(); } catch (ArgumentException) { return; } throw new InvalidOperationException("Invalid appearance accepted."); }
    private static void Check(bool result, string message) { if (!result) throw new InvalidOperationException(message); }
}
