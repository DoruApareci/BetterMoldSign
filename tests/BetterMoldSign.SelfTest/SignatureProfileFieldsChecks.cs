using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using BetterMoldSign.Core;
using Microsoft.Data.Sqlite;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

internal static class SignatureProfileFieldsChecks
{
    public static void Run()
    {
        string directory = Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "signature-fields-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "profile.db");
            var database = new ProfileDatabase(path);
            var appearance = SignatureAppearancePresets.MoldSignStyle();
            appearance.TextFields = [new() { Position = 3, Value = "Footer", Boxed = true },
                new() { Position = 1, Key = "Purpose", Value = "Technical sample" }, new() { Position = 2, Key = "Location", Value = "Moldova" }];
            var copied = appearance.Copy(); copied.TextFields![0].Value = "Unsaved change";
            Check(appearance.TextFields[0].Value == "Footer", "A draft changed its source profile rows.");
            var lines = appearance.FormatLines("Synthetic signer", "Synthetic issuer", DateTimeOffset.UnixEpoch);
            Check(lines.Count == 5 && lines[2].Text == "Purpose: Technical sample" && lines[3].Text == "Location: Moldova"
                && lines[4] == new SignatureTextLine("Footer", true), "Custom rows were duplicated, reordered or lost their boxes.");
            var a4 = appearance.SizeOnPage(210 * 72 / 25.4, 297 * 72 / 25.4);
            var letter = appearance.SizeOnPage(612, 792);
            Check(Math.Abs(a4.Width - 0.28) < 1e-10 && Math.Abs(a4.Height - 0.07) < 1e-10
                && Math.Abs(letter.Width * 612 * 25.4 / 72 - 58.8) < 1e-10
                && Math.Abs(letter.Height * 792 * 25.4 / 72 - 20.79) < 1e-10, "Physical dimensions changed with the paper size.");
            copied = appearance.Copy(); copied.X = 0.99; copied.Y = 0.99;
            var clamped = copied.ForPage(612, 792);
            Check(clamped.X + clamped.Width <= 1 && clamped.Y + clamped.Height <= 1 && copied.X == 0.99,
                "Physical page fitting mutated the profile or left the stamp outside the page.");
            copied = appearance.Copy(); copied.TextFields![1].Position = 3; Reject(copied.Validate);
            copied = appearance.Copy(); copied.TextFields![1].Value = "invalid\nrow"; Reject(copied.Validate);
            copied = appearance.Copy(); copied.HeightMillimetres = null; Reject(copied.Validate);
            copied = appearance.Copy(); copied.FontFamily = "BetterMoldSign nonexistent font 12345"; Reject(copied.Validate);

            string image = Path.Combine(directory, "import.png");
            byte[] first = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");
            File.WriteAllBytes(image, first); appearance.LogoImagePath = image;
            string id = database.SaveSignatureProfile(null, "Custom rows", appearance);
            File.Delete(image);
            var saved = database.GetSignatureProfiles().Single(profile => profile.Id == id).Appearance;
            Check(saved.TextFields!.SequenceEqual(appearance.TextFields) && saved.WidthMillimetres == 58.8
                && File.ReadAllBytes(saved.LogoImagePath!).SequenceEqual(first), "The profile did not preserve rows, millimetres and imported image data.");
            byte[] replacement = File.ReadAllBytes(Path.Combine(Directory.GetCurrentDirectory(), "assets", "branding", "BetterMoldSign.png"));
            File.WriteAllBytes(image, replacement); saved.LogoImagePath = image;
            database.SaveSignatureProfile(id, "Custom rows", saved);
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            connection.Open(); using var command = connection.CreateCommand(); command.Parameters.AddWithValue("$id", id);
            command.CommandText = "SELECT logo FROM signature_profiles WHERE id=$id";
            Check(((byte[])command.ExecuteScalar()!).SequenceEqual(replacement), "Replacing an image did not replace its profile BLOB.");
            saved.LogoImagePath = null; database.SaveSignatureProfile(id, "Custom rows", saved);
            Check(command.ExecuteScalar() is DBNull && database.GetSignatureProfiles().Single(profile => profile.Id == id).Appearance.LogoImagePath is null,
                "Removing an image left its BLOB in the profile.");
            command.CommandText = "SELECT appearance FROM signature_profiles WHERE id=$id";
            Check(!((string)command.ExecuteScalar()!).Contains(directory, StringComparison.Ordinal), "An imported image depends on its source path.");
            database.DeleteSignatureProfile(id);
            command.CommandText = "SELECT COUNT(*) FROM signature_profiles WHERE id=$id";
            Check(Convert.ToInt64(command.ExecuteScalar()) == 0, "Deleting a profile left its rows or image record behind.");

            database.EnsureBuiltInSignatureProfiles();
            var preset = database.GetSignatureProfiles().Single(profile => profile.Id == SignatureAppearancePresets.MoldSignStyleId);
            var old = preset.Appearance.Copy(); old.LogoImagePath = null; old.Width = 0.70; old.Height = 0.16;
            old.WidthMillimetres = old.HeightMillimetres = null; old.Reason = "Keep edited text";
            command.Parameters.Clear(); command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(old));
            command.CommandText = "DELETE FROM settings WHERE section='builtin-moldsign-style-v2'; UPDATE signature_profiles SET appearance=$json WHERE id='builtin-moldsign-style'";
            command.ExecuteNonQuery(); database.EnsureBuiltInSignatureProfiles();
            var upgraded = database.GetSignatureProfiles().Single(profile => profile.Id == preset.Id).Appearance;
            Check(upgraded.WidthMillimetres == 58.8 && upgraded.Reason == "Keep edited text" && File.Exists(upgraded.LogoImagePath),
                "Updating factory dimensions lost custom text or artwork.");
            old.Width = 0.5; command.Parameters["$json"].Value = JsonSerializer.Serialize(old); command.ExecuteNonQuery();
            database.EnsureBuiltInSignatureProfiles();
            Check(database.GetSignatureProfiles().Single(profile => profile.Id == preset.Id).Appearance.Width == 0.5
                && database.GetSignatureProfiles().Single(profile => profile.Id == preset.Id).Appearance.WidthMillimetres is null,
                "Updating defaults overwrote a custom size.");

            using var key = RSA.Create(2048);
            using var certificate = new CertificateRequest("CN=Synthetic field check", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            appearance.LogoImagePath = null; appearance.FontFamily = "Consolas"; appearance.Validate();
            byte[] signed = PdfSigning.Sign(DocumentTemplate.CreateLoremPdf(), certificate, appearance: appearance);
            Check(DocumentVerification.VerifyPdf(signed).IsValid && System.Text.Encoding.Latin1.GetString(signed).Contains("Consolas", StringComparison.OrdinalIgnoreCase),
                "Custom rows damaged the PDF signature or the selected font was not embedded.");
            foreach (int rotation in new[] { 0, 90, 180, 270 })
            {
                using var source = new PdfDocument();
                var page = source.AddPage(); page.MediaBox = new PdfRectangle(new XRect(50, 70, 600, 800));
                page.CropBox = new PdfRectangle(new XRect(100, 120, 400, 600)); page.Rotate = rotation;
                using var bytes = new MemoryStream(); source.Save(bytes, closeStream: false);
                using var input = new MemoryStream(PdfSigning.Sign(bytes.ToArray(), certificate, appearance: appearance));
                using var result = PdfReader.Open(input, PdfDocumentOpenMode.Import);
                var rectangle = result.Pages[0].Elements.GetArray("/Annots")!.Elements.GetDictionary(0)!.Elements.GetRectangle("/Rect")
                    ?? throw new InvalidOperationException("The signed PDF is missing its signature rectangle.");
                double widthMm = (rotation is 90 or 270 ? rectangle.Height : rectangle.Width) * 25.4 / 72;
                double heightMm = (rotation is 90 or 270 ? rectangle.Width : rectangle.Height) * 25.4 / 72;
                Check(Math.Abs(widthMm - 58.8) < 0.01 && Math.Abs(heightMm - 20.79) < 0.01,
                    "A cropped or rotated PDF changed the physical signature size.");
            }
            Console.WriteLine("Signature profile checks passed: ordered rows, physical sizing, font support, image replacement/removal and non-destructive preset migration.");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
    private static void Reject(Action action) { try { action(); } catch (ArgumentException) { return; } throw new InvalidOperationException("An invalid signature profile was accepted."); }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
