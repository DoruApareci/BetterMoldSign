using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using PdfSharp.Drawing;
using PdfSharp.Drawing.Layout;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Annotations;
using PdfSharp.Pdf.IO;
using PdfSharp.Pdf.Signatures;

namespace BetterMoldSign.Core;

public static class PdfSigning
{
    public static byte[] Sign(byte[] document, X509Certificate2 certificate, RSA? signingKey = null,
        string format = "PDF-CMS", Func<byte[], byte[]>? timestamp = null, PdfSignatureAppearanceOptions? appearance = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentException.ThrowIfNullOrWhiteSpace(format);
        if (!certificate.HasPrivateKey && signingKey is null)
            throw new CryptographicException("The selected certificate has no private key.");
        bool pades = format.Equals("PAdES", StringComparison.OrdinalIgnoreCase) || format.Equals("PAdES-T", StringComparison.OrdinalIgnoreCase);
        bool withTimestamp = format.Equals("PAdES-T", StringComparison.OrdinalIgnoreCase);
        if (!pades && !format.Equals("PDF-CMS", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("The PDF signature format must be PDF-CMS, PAdES, or PAdES-T.");
        if (withTimestamp && timestamp is null)
            throw new NotSupportedException("PAdES-T requires a configured timestamp authority.");

        using var input = new MemoryStream(document, writable: false);
        using var pdf = PdfReader.Open(input, PdfDocumentOpenMode.Append);
        if (pdf.SecuritySettings.IsEncrypted)
            throw new NotSupportedException("Encrypted PDF signing is not supported.");
        if (pdf.PageCount == 0)
            throw new ArgumentException("The PDF must contain at least one page.", nameof(document));

        int? signaturePage = null;
        int signatureRotation = 0;
        XRect? signatureRectangle = null;
        if (appearance is { Enabled: true })
        {
            appearance.Validate();
            int pageIndex = appearance.PageNumber == -1 ? pdf.PageCount - 1 : appearance.PageNumber - 1;
            if (pageIndex < 0 || pageIndex >= pdf.PageCount)
                throw new ArgumentOutOfRangeException(nameof(appearance), "The selected signature page is outside this PDF.");
            var page = pdf.Pages[pageIndex];
            signaturePage = pageIndex;
            signatureRotation = ((page.Rotate % 360) + 360) % 360;
            var visible = VisiblePageBounds(page);
            appearance = appearance.ForPage(signatureRotation is 90 or 270 ? visible.Height : visible.Width,
                signatureRotation is 90 or 270 ? visible.Width : visible.Height);
            signatureRectangle = ToPdfRectangle(page, appearance);
        }
        var signatureOptions = new DigitalSignatureOptions
        {
            AppName = "BetterMoldSign",
            AppearanceHandler = appearance is { Enabled: true } ? new VisibleAppearance(certificate, appearance, signatureRotation) : new InvisibleAppearance(),
            PageIndex = signaturePage.GetValueOrDefault(),
            Rectangle = signatureRectangle.GetValueOrDefault()
        };
        DigitalSignatureHandler.ForDocument(pdf, new CmsDigitalSigner(certificate, signingKey, pades, withTimestamp ? timestamp : null), signatureOptions);
        using var output = new MemoryStream();
        pdf.Save(output, closeStream: false);
        return output.ToArray();
    }

    private sealed class InvisibleAppearance : IAnnotationAppearanceHandler
    {
        public void DrawAppearance(XGraphics gfx, XRect rect) { }
    }

    private sealed class VisibleAppearance(X509Certificate2 certificate, PdfSignatureAppearanceOptions options, int rotation) : IAnnotationAppearanceHandler
    {
        public void DrawAppearance(XGraphics gfx, XRect rect)
        {
            // FreePDF passes the page rectangle, but appearance graphics use the local form origin.
            rect = new XRect(0, 0, rect.Width, rect.Height);
            switch (rotation)
            {
                case 90:
                    gfx.MultiplyTransform(new XMatrix(0, -1, 1, 0, 0, rect.Height));
                    rect = new XRect(0, 0, rect.Height, rect.Width);
                    break;
                case 180: gfx.MultiplyTransform(new XMatrix(-1, 0, 0, -1, rect.Width, rect.Height)); break;
                case 270:
                    gfx.MultiplyTransform(new XMatrix(0, 1, -1, 0, rect.Width, 0));
                    rect = new XRect(0, 0, rect.Height, rect.Width);
                    break;
            }
            XColor background = ParseColor(options.BackgroundColor);
            XColor border = ParseColor(options.BorderColor);
            XColor text = ParseColor(options.TextColor);
            gfx.DrawRectangle(new XSolidBrush(background), rect);
            if (options.ShowBorder) gfx.DrawRectangle(new XPen(border, 0.8), rect);

            double padding = Math.Max(2, options.FontSize * 0.25);
            var lines = options.FormatLines(certificate.GetNameInfo(X509NameType.SimpleName, false), certificate.GetNameInfo(X509NameType.SimpleName, true), DateTimeOffset.Now);
            var content = new XRect(rect.X + padding, rect.Y + padding, Math.Max(1, rect.Width - 2 * padding), Math.Max(1, rect.Height - 2 * padding));
            if (!string.IsNullOrWhiteSpace(options.LogoImagePath))
            {
                using var logo = XImage.FromFile(options.LogoImagePath);
                bool side = options.LogoPosition is "Left" or "Right";
                var box = new XRect(content.X, content.Y, side ? content.Width * 0.28 : content.Width, side ? content.Height : content.Height * 0.28);
                if (options.LogoPosition == "Right") box.X = content.Right - box.Width;
                if (options.LogoPosition == "Bottom") box.Y = content.Bottom - box.Height;
                double scale = Math.Min(box.Width / logo.PointWidth, box.Height / logo.PointHeight);
                double logoWidth = logo.PointWidth * scale;
                double logoHeight = logo.PointHeight * scale;
                gfx.DrawImage(logo, new XRect(box.X + (box.Width - logoWidth) / 2, box.Y + (box.Height - logoHeight) / 2, logoWidth, logoHeight));
                if (options.LogoPosition == "Left") content.X += box.Width + padding;
                if (options.LogoPosition == "Top") content.Y += box.Height + padding;
                if (side) content.Width = Math.Max(1, content.Width - box.Width - padding);
                else content.Height = Math.Max(1, content.Height - box.Height - padding);
            }
            var ink = new XSolidBrush(text);
            double fontSize = options.FontSize;
            XFont font = new(options.FontFamily, fontSize, XFontStyleEx.Regular);
            for (int attempt = 0; attempt < 20 && lines.Count > 0; attempt++)
            {
                double totalHeight = lines.Sum(line => MeasureTextHeight(gfx, line.Text, font, Math.Max(1, content.Width - (line.Boxed ? 4 : 0))) + (line.Boxed ? 2 : 0));
                double widestWord = lines.SelectMany(line => line.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                    .Select(word => gfx.MeasureString(word, font).Width).DefaultIfEmpty(1).Max();
                double factor = Math.Min(content.Height / Math.Max(1, totalHeight), Math.Max(1, content.Width - 4) / Math.Max(1, widestWord));
                if (factor >= 1 || fontSize <= 1) break;
                fontSize = Math.Max(1, fontSize * Math.Min(0.95, factor));
                font = new XFont(options.FontFamily, fontSize, XFontStyleEx.Regular);
            }
            double top = content.Y;
            foreach (var line in lines)
            {
                double inset = line.Boxed ? 2 : 0;
                double height = MeasureTextHeight(gfx, line.Text, font, Math.Max(1, content.Width - 2 * inset)) + (line.Boxed ? 2 : 0);
                double width = line.Boxed ? Math.Min(content.Width, gfx.MeasureString(line.Text, font).Width + 2 * inset) : content.Width;
                var row = new XRect(content.X, top, width, height);
                if (line.Boxed) gfx.DrawRectangle(new XPen(text, 0.6), row);
                new XTextFormatter(gfx).DrawString(line.Text, font, ink,
                    new XRect(row.X + inset, row.Y + (line.Boxed ? 1 : 0), Math.Max(1, row.Width - 2 * inset), height), XStringFormats.TopLeft);
                top += height;
            }
        }

        private static double MeasureTextHeight(XGraphics gfx, string text, XFont font, double width)
        {
            if (string.IsNullOrWhiteSpace(text)) return 0;
            int lines = 0;
            double space = gfx.MeasureString(" ", font).Width;
            foreach (string paragraph in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                lines++;
                double used = 0;
                foreach (string word in paragraph.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                {
                    double wordWidth = gfx.MeasureString(word, font).Width;
                    if (used > 0 && used + space + wordWidth > width) { lines++; used = 0; }
                    used += (used > 0 ? space : 0) + wordWidth;
                }
            }
            return lines * font.GetHeight();
        }
    }

    private static XRect ToPdfRectangle(PdfPage page, PdfSignatureAppearanceOptions appearance)
    {
        double x = appearance.X, y = 1 - appearance.Y - appearance.Height;
        double width = appearance.Width, height = appearance.Height;
        switch (((page.Rotate % 360) + 360) % 360)
        {
            case 90: (x, y, width, height) = (1 - appearance.Y - appearance.Height, appearance.X, appearance.Height, appearance.Width); break;
            case 180: (x, y) = (1 - appearance.X - appearance.Width, appearance.Y); break;
            case 270: (x, y, width, height) = (appearance.Y, 1 - appearance.X - appearance.Width, appearance.Height, appearance.Width); break;
            case 0: break;
            default: throw new NotSupportedException("PDF page rotation must be a multiple of 90 degrees to place a visible signature.");
        }
        var visible = VisiblePageBounds(page);
        return new XRect(visible.X + visible.Width * x, visible.Y + visible.Height * y, visible.Width * width, visible.Height * height);
    }

    private static XRect VisiblePageBounds(PdfPage page)
    {
        var media = page.MediaBox;
        var crop = page.EffectiveCropBoxReadOnly;
        double left = Math.Max(media.X1, crop.X1), bottom = Math.Max(media.Y1, crop.Y1);
        double right = Math.Min(media.X2, crop.X2), top = Math.Min(media.Y2, crop.Y2);
        if (!double.IsFinite(left) || !double.IsFinite(bottom) || !double.IsFinite(right) || !double.IsFinite(top) || right <= left || top <= bottom)
            throw new ArgumentException("The PDF page has no valid visible crop area.");
        return new XRect(left, bottom, right - left, top - bottom);
    }

    private static XColor ParseColor(string value)
    {
        if (value is null || value.Length != 7 || value[0] != '#' || !uint.TryParse(value.AsSpan(1), System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out uint rgb))
            throw new ArgumentException("Signature colors must use #RRGGBB notation.", nameof(value));
        return XColor.FromArgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    }

    private sealed class CmsDigitalSigner(X509Certificate2 certificate, RSA? signingKey, bool pades, Func<byte[], byte[]>? timestamp)
        : IDigitalSigner, IDigitalSignerFormat
    {
        public string CertificateName => certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
        public PdfSignatureFormat Format => pades ? PdfSignatureFormat.Pades : PdfSignatureFormat.Pkcs7Detached;

        // Reserve CMS overhead without signing dummy data or prompting a hardware token twice.
        public Task<int> GetSignatureSizeAsync() => Task.FromResult(checked(certificate.RawData.Length + 16_384 + (timestamp is null ? 0 : 65_536)));

        public Task<byte[]> GetSignatureAsync(Stream stream)
        {
            var content = new byte[checked((int)stream.Length)];
            stream.ReadExactly(content);
            var cms = new SignedCms(new ContentInfo(content), detached: true);
            var signer = new CmsSigner(certificate)
            {
                DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1"),
                IncludeOption = X509IncludeOption.EndCertOnly
            };
            if (!pades)
                signer.SignedAttributes.Add(new Pkcs9SigningTime(DateTime.UtcNow));
            signer.SignedAttributes.Add(new AsnEncodedData(new Oid("1.2.840.113549.1.9.16.2.47"), SigningCertificateV2(certificate)));
            if (signingKey is not null)
                signer.PrivateKey = signingKey;
            cms.ComputeSignature(signer, silent: false);
            // Verify the returned provider signature against the bound public certificate before contacting the TSA.
            cms.CheckSignature(verifySignatureOnly: true);
            if (timestamp is not null)
            {
                var info = cms.SignerInfos[0];
                byte[] signature = info.GetSignature();
                byte[] token = timestamp(signature);
                // shortcut: timestamp tokens are limited to 64 KiB; raise the reserve if a deployed TSA needs larger tokens.
                if (token.Length > 65_536)
                    throw new CryptographicException("The timestamp token exceeds the PDF signature reserve.");
                Rfc3161TimestampClient.ValidateToken(token, signature);
                info.AddUnsignedAttribute(new AsnEncodedData(new Oid("1.2.840.113549.1.9.16.2.14"), token));
            }
            return Task.FromResult(cms.Encode());
        }

        private static byte[] SigningCertificateV2(X509Certificate2 certificate)
        {
            var writer = new AsnWriter(AsnEncodingRules.DER);
            writer.PushSequence();
            writer.PushSequence();
            writer.PushSequence();
            writer.WriteOctetString(SHA256.HashData(certificate.RawData));
            writer.PushSequence();
            writer.PushSequence();
            writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 4, isConstructed: true));
            writer.WriteEncodedValue(certificate.IssuerName.RawData);
            writer.PopSequence(new Asn1Tag(TagClass.ContextSpecific, 4, isConstructed: true));
            writer.PopSequence();
            writer.WriteInteger(new System.Numerics.BigInteger(certificate.GetSerialNumber(), isUnsigned: true));
            writer.PopSequence();
            writer.PopSequence();
            writer.PopSequence();
            writer.PopSequence();
            return writer.Encode();
        }
    }
}
