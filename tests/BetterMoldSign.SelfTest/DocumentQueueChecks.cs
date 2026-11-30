using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using BetterMoldSign.Core;
using BetterMoldSign.WinUI;

internal static class DocumentQueueChecks
{
    public static async Task Run()
    {
        string directory = Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "document-queue-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Synthetic queue signer,O=Queue checks", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        var identity = WindowsCertificates.Describe(certificate, "MSCSP", certificate.GetCertHashString(HashAlgorithmName.SHA256), true, false);
        byte[] sample = DocumentTemplate.CreateLoremPdf();
        byte[] signed = PdfSigning.Sign(sample, certificate);
        string[] sources = [Path.Combine(directory, "one.pdf"), Path.Combine(directory, "two.pdf"), Path.Combine(directory, "three.pdf")];
        for (int index = 0; index < sources.Length; index++)
            await File.WriteAllBytesAsync(sources[index], [.. sample, .. System.Text.Encoding.ASCII.GetBytes($"\n% queue {index}\n")]);
        byte[][] originals = await Task.WhenAll(sources.Select(path => File.ReadAllBytesAsync(path)));

        async Task<MainViewModel> Model(string name, Host host)
        {
            string path = Path.Combine(directory, name + ".db");
            new ProfileDatabase(path).SaveSettings(new ServerOptions { HttpPort = 19480, HttpsPort = 0, NativeApiKey = "queue-key", StartServerOnAppLaunch = false });
            var model = new MainViewModel(path, host); await model.InitializeAsync(); return model;
        }
        Task<string?> Destination(string prefix, DocumentQueueItem item) => Task.FromResult<string?>(Path.Combine(directory, prefix + Path.GetFileName(item.OriginalPath)));

        var orderedHost = new Host(identity, signed);
        using (var model = await Model("ordered", orderedHost))
        {
            await model.AddDocumentsAsync(sources.Take(2)); await model.AddDocumentsAsync([sources[0].ToUpperInvariant(), sources[2]]);
            Check(model.Documents.Count == 3, "append or deduplication failed");
            model.MoveDocument(model.Documents[2], -1);
            Check(model.Documents.Select(item => item.OriginalPath).SequenceEqual([sources[0], sources[2], sources[1]]), "order command failed");
            model.Documents.Move(2, 0);
            Check(model.Documents.Select(item => item.Position).SequenceEqual([1, 2, 3]), "native reorder did not renumber queue");
            var expected = model.Documents.Select(item => File.ReadAllBytes(item.OriginalPath)).ToArray();
            await model.SignDocumentsAsync(item => Destination("ordered-", item));
            Check(model.Error.Length == 0 && orderedHost.Inputs.Count == 3 && model.Documents.All(item => item.OutputPath is not null), "ordered signing failed");
            Check(orderedHost.Inputs.Zip(expected).All(pair => pair.First.SequenceEqual(pair.Second)), "HTTP signing order differs from displayed order");
            Check(model.Documents.All(item => File.ReadAllBytes(item.Path).SequenceEqual(signed)), "signed output differs from server result");
            await model.SignDocumentsAsync(item => Destination("repeat-", item));
            Check(orderedHost.Inputs.Count == 3, "completed files signed twice");
            model.RemoveDocument(model.Documents[0]); Check(model.Documents.Count == 2, "file removal failed");
        }

        var canceledHost = new Host(identity, signed) { CancelAt = 2 };
        using (var model = await Model("canceled", canceledHost))
        {
            await model.AddDocumentsAsync(sources);
            await model.SignDocumentsAsync(item => Destination("canceled-", item));
            Check(canceledHost.Inputs.Count == 2 && model.Documents[0].State == DocumentWorkState.Signed
                && model.Documents[1].State == DocumentWorkState.Stopped && model.Documents[2].State == DocumentWorkState.Ready,
                "canceled signature did not stop the remaining queue");
            Check(File.Exists(model.Documents[0].Path) && model.Documents[2].OutputPath is null, "cancellation lost earlier output or signed a later file");
        }

        var pendingHost = new Host(identity, signed);
        using (var model = await Model("pending", pendingHost))
        {
            await model.AddDocumentsAsync(sources);
            await model.SignDocumentsAsync(_ => Task.FromResult<string?>(null));
            var item = model.Documents[0];
            Check(model.IsPendingSave(item) && pendingHost.Inputs.Count == 1, "save cancellation lost result or submitted another file");
            var preview = await model.ReadDocumentPreviewAsync(item);
            Check(preview.SequenceEqual(signed) && item.Report is null && item.VerifiedHash is null && model.HasUnsavedSignedDocument,
                "pending preview discarded the signed buffer or performed unsolicited verification");
            await model.VerifyDocumentsAsync();
            Check(item.State == DocumentWorkState.AwaitingSave && item.Report is { IsValid: true }, "verification lost pending-save state");
            await model.SavePendingDocumentAsync(item, sources[1]);
            Check(model.Error.Length > 0 && model.IsPendingSave(item), "queued source overwrite was allowed or lost pending bytes");
            await model.LoadDocumentAsync(sources[2]);
            Check(model.Error.Length > 0 && model.IsPendingSave(item), "new input discarded pending bytes");
            await model.SignDocumentsAsync(document => Destination("blocked-", document));
            Check(pendingHost.Inputs.Count == 1, "signing bypassed the pending-save guard");
            string output = Path.Combine(directory, "pending-saved.pdf");
            await model.SavePendingDocumentAsync(item, output);
            Check(model.Error.Length == 0 && !model.HasUnsavedSignedDocument && pendingHost.Inputs.Count == 1
                && File.ReadAllBytes(output).SequenceEqual(signed), "pending save resigned or lost the output");
            await model.SignDocumentsAsync(_ => Task.FromResult<string?>(output));
            Check(model.Error.Length > 0 && model.IsPendingSave(model.Documents[1]) && pendingHost.Inputs.Count == 2,
                "earlier signed output overwrite was allowed");
            try { model.RemoveDocument(model.Documents[1]); throw new InvalidOperationException("pending removal accepted without discard"); }
            catch (InvalidOperationException error) when (error.Message.Contains("explicitly discard", StringComparison.Ordinal)) { }
            model.RemoveDocument(model.Documents[1], discardUnsaved: true);
            Check(!model.HasUnsavedSignedDocument && File.ReadAllBytes(output).SequenceEqual(signed), "explicit discard changed a saved output");
        }

        var verificationHost = new Host(identity, signed);
        using (var model = await Model("verification", verificationHost))
        {
            string changed = Path.Combine(directory, "changing.pdf"); await File.WriteAllBytesAsync(changed, signed);
            await model.AddDocumentsAsync([changed]);
            var item = model.Documents.Single();
            string beforePreview = item.Message;
            _ = await model.ReadDocumentPreviewAsync(item);
            Check(item.Report is null && item.VerifiedHash is null && item.Message == beforePreview && item.State == DocumentWorkState.Ready,
                "preview changed queue state or performed unsolicited verification");
            await model.VerifyDocumentsAsync();
            Check(item.Report is { IsValid: true }, "signed queue file did not verify");
            AppText.SetLanguage("ro");
            string romanian = item.Message;
            AppText.SetLanguage("ru");
            Check(item.Message == item.VerificationSummary && item.Message != romanian,
                "previous verification messages did not follow the selected language");
            AppText.SetLanguage("en");
            var verified = item.Report;
            _ = await model.ReadDocumentPreviewAsync(item);
            Check(ReferenceEquals(verified, item.Report), "unchanged preview replaced explicit verification results");
            await File.WriteAllBytesAsync(changed, sample);
            var preview = await model.ReadDocumentPreviewAsync(item);
            Check(preview.SequenceEqual(sample) && item.Report is null && item.VerifiedHash is null && item.State == DocumentWorkState.Ready,
                "preview retained stale verification or automatically reverified a replaced file");
            string malformed = Path.Combine(directory, "malformed.pdf"); await File.WriteAllTextAsync(malformed, "%PDF-broken");
            await model.AddDocumentsAsync([malformed]); await model.VerifyDocumentsAsync();
            Check(model.Documents[0].Report is { Parsed: true, Signatures.Count: 0 } && model.Documents[1].Report is { Parsed: false },
                "unsigned and unreadable files were confused");
            string valid = Path.Combine(directory, "valid.pdf"), bad = Path.Combine(directory, "not-a-pdf.txt");
            await File.WriteAllBytesAsync(valid, sample); await File.WriteAllTextAsync(bad, "not a PDF");
            await model.AddDocumentsAsync([valid, bad]);
            Check(model.Error.Length > 0 && model.Documents.Count == 2, "invalid file batch partially added documents");
            await model.AddDocumentsAsync(Enumerable.Repeat(valid, 101));
            Check(model.Error.Length > 0 && model.Documents.Count == 2, "input selection bound was bypassed");
        }
        for (int index = 0; index < sources.Length; index++)
            Check(File.ReadAllBytes(sources[index]).SequenceEqual(originals[index]), "an original PDF was overwritten");
        Check(Directory.GetFiles(directory, ".bettermoldsign-*.tmp").Length == 0, "partial output file leaked");
        Console.WriteLine("Document queue checks passed: order, cancellation, pending save/preview, originals and refreshed verification.");
    }

    private sealed class Host(CertificateModel certificate, byte[] signed) : HttpMessageHandler
    {
        public List<byte[]> Inputs { get; } = [];
        public int CancelAt { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Check(request.Headers.Authorization?.Parameter == "queue-key" && !request.Headers.Contains("Origin"), "unexpected native credentials");
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/sign/data")
            {
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                Check(json.RootElement.GetProperty("selectCertificateInReview").GetBoolean()
                    && json.RootElement.GetProperty("certificate").ValueKind == JsonValueKind.Null
                    && json.RootElement.GetProperty("pdfAppearance").ValueKind == JsonValueKind.Null,
                    "main document queue selected a certificate or appearance before local review");
                Inputs.Add(Convert.FromBase64String(json.RootElement.GetProperty("data").GetString()!));
                if (Inputs.Count == CancelAt) throw new OperationCanceledException("Synthetic local approval cancellation");
                return new HttpResponseMessage(HttpStatusCode.Created) { Headers = { Location = new Uri("/sign/data/PKCS11/queue/PAdES", UriKind.Relative) } };
            }
            object body = path switch
            {
                "/v1/host/status" => new { status = "running" },
                "/v1/host/certificates" => new CertificateDiscoveryResult([certificate], "X64", 0, []),
                "/v1/host/cards" => new SmartCardDiscoveryResult([], []),
                "/sign/data/PKCS11/queue/PAdES" => new { base64File = Convert.ToBase64String(signed) },
                _ => throw new InvalidOperationException("Unexpected queue test request: " + path)
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
        }
    }

    private static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException("Document queue: " + message);
    }
}
