using System.Collections.ObjectModel;
using System.Security.Cryptography;
using BetterMoldSign.Core;

namespace BetterMoldSign.WinUI;

public sealed partial class MainViewModel
{
    public ObservableCollection<DocumentQueueItem> Documents { get; } = [];
    private DocumentQueueItem? pendingDocument;
    private string documentProgress = "";
    private object?[] documentProgressArguments = [];
    public string DocumentProgress
    {
        get => documentProgressArguments.Length == 0 ? AppText.Text(documentProgress) : AppText.Format(documentProgress, documentProgressArguments);
        private set { documentProgress = value; documentProgressArguments = []; Changed(); }
    }
    private void SetDocumentProgress(string format, params object?[] arguments)
    {
        documentProgress = format; documentProgressArguments = arguments; Changed(nameof(DocumentProgress));
    }
    public bool IsPendingSave(DocumentQueueItem item) => pendingDocument == item && HasUnsavedSignedDocument;

    public Task AddDocumentsAsync(IEnumerable<string> paths) => RunAsync(async () =>
    {
        string[] requested = paths.Take(101).ToArray();
        if (requested.Length > 100) throw new ArgumentException("Choose up to 100 PDF documents at a time.");
        string[] unique = requested.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(path => Documents.All(item => !string.Equals(item.OriginalPath, path, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(item.OutputPath, path, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (unique.Length + Documents.Count > 100) throw new ArgumentException("Choose up to 100 PDF documents.");
        var added = new List<DocumentQueueItem>();
        foreach (string path in unique)
        {
            if (!Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Choose PDF documents only.");
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            if (file.Length is <= 0 or > ServerOptions.MaximumDocumentBytes) throw new ArgumentException("Choose non-empty PDFs no larger than 10 MiB each.");
            byte[] header = new byte[5];
            if (file.Length < 5) throw new ArgumentException("The selected file is not a PDF: " + Path.GetFileName(path));
            await file.ReadExactlyAsync(header);
            if (!header.AsSpan().SequenceEqual("%PDF-"u8)) throw new ArgumentException("The selected file is not a PDF: " + Path.GetFileName(path));
            added.Add(new DocumentQueueItem(path, file.Length));
        }
        foreach (var item in added) Documents.Add(item);
        SetDocumentProgress("{0} document(s) selected", Documents.Count);
    });

    public void RemoveDocument(DocumentQueueItem item, bool discardUnsaved = false)
    {
        if (IsBusy) return;
        if (IsPendingSave(item))
        {
            if (!discardUnsaved) throw new InvalidOperationException("Save or explicitly discard the signed result before removing this file.");
            signedDocument = null; signedDocumentSaved = false; pendingDocument = null;
            Changed(nameof(HasSignedDocument));
        }
        Documents.Remove(item);
        SetDocumentProgress("{0} document(s) selected", Documents.Count);
    }

    public void MoveDocument(DocumentQueueItem item, int delta)
    {
        if (IsBusy) return;
        int index = Documents.IndexOf(item), next = index + delta;
        if (index >= 0 && next >= 0 && next < Documents.Count) Documents.Move(index, next);
    }

    public Task VerifyDocumentsAsync() => RunAsync(async () =>
    {
        foreach (var item in Documents.ToArray())
        {
            item.ClearReport();
            item.Update(DocumentWorkState.Verifying, "Verifying…");
            SetDocumentProgress("Verifying {0}", item.Name);
            try
            {
                byte[] data = IsPendingSave(item) ? signedDocument!.ToArray() : await ReadPdfAsync(item.Path);
                var report = await Task.Run(() => DocumentVerification.VerifyPdf(data));
                item.SetReport(report, Convert.ToHexString(SHA256.HashData(data)), data.Length);
                item.Update(IsPendingSave(item) ? DocumentWorkState.AwaitingSave : item.OutputPath is null ? DocumentWorkState.Ready : DocumentWorkState.Signed, item.VerificationSummary);
            }
            catch (Exception failure) { item.Update(IsPendingSave(item) ? DocumentWorkState.AwaitingSave : DocumentWorkState.Stopped, failure.Message); }
        }
        DocumentProgress = "Verification complete";
    });

    public Task SignDocumentsAsync(Func<DocumentQueueItem, Task<string?>> chooseDestination) => RunAsync(async () =>
    {
        if (HasUnsavedSignedDocument) throw new InvalidOperationException("Save or discard the pending signed PDF first.");
        var queue = Documents.Where(item => item.OutputPath is null).ToArray();
        for (int index = 0; index < queue.Length; index++)
        {
            var item = queue[index];
            item.ClearReport();
            item.Update(DocumentWorkState.Signing, "Waiting for local approval");
            SetDocumentProgress("Signing {0} of {1}: {2}", index + 1, queue.Length, item.Name);
            try
            {
                await LoadDocumentCoreAsync(item.OriginalPath);
                await SignDocumentCoreAsync(selectCertificateInReview: true);
                pendingDocument = item;
                item.Update(DocumentWorkState.AwaitingSave, "Signed — choose a destination");
                string? target = await chooseDestination(item);
                if (target is null)
                {
                    DocumentProgress = "Signing paused. Save or discard the signed result; later files were not submitted.";
                    return;
                }
                await SaveSignedDocumentCoreAsync(target);
                item.Saved(Path.GetFullPath(target), signedDocument!.Length);
                pendingDocument = null;
            }
            catch (Exception failure)
            {
                item.Update(HasUnsavedSignedDocument ? DocumentWorkState.AwaitingSave : DocumentWorkState.Stopped, failure.Message);
                SetDocumentProgress("Signing stopped at {0}. Later files were not submitted.", item.Name);
                Error = failure.Message;
                return;
            }
        }
        DocumentProgress = queue.Length == 0 ? "All selected files have already been signed" : "All documents signed and saved";
    });

    public Task SavePendingDocumentAsync(DocumentQueueItem item, string target) => RunAsync(async () =>
    {
        if (!IsPendingSave(item)) throw new InvalidOperationException("This file has no pending signed result.");
        await SaveSignedDocumentCoreAsync(target);
        item.Saved(Path.GetFullPath(target), signedDocument!.Length); pendingDocument = null;
        DocumentProgress = "Signed result saved. You can continue with the remaining files.";
    });

    public async Task<byte[]> ReadDocumentPreviewAsync(DocumentQueueItem item)
    {
        byte[] data;
        try { data = IsPendingSave(item) ? signedDocument!.ToArray() : await ReadPdfAsync(item.Path); }
        catch
        {
            InvalidatePreviewReport(item);
            throw;
        }
        // Discard stale results without running verification or changing an untouched queue item.
        if (item.Report is not null && item.VerifiedHash != Convert.ToHexString(SHA256.HashData(data))) InvalidatePreviewReport(item);
        return data;
    }

    private void InvalidatePreviewReport(DocumentQueueItem item)
    {
        if (item.Report is null) return;
        item.ClearReport();
        item.Update(IsPendingSave(item) ? DocumentWorkState.AwaitingSave : item.OutputPath is null ? DocumentWorkState.Ready : DocumentWorkState.Signed,
            IsPendingSave(item) ? "Signed — choose a destination" : item.OutputPath is null ? "Ready" : "Signed and saved");
    }

    private static async Task<byte[]> ReadPdfAsync(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        if (file.Length is <= 0 or > ServerOptions.MaximumDocumentBytes) throw new ArgumentException("Choose a non-empty PDF no larger than 10 MiB.");
        byte[] data = new byte[checked((int)file.Length)]; await file.ReadExactlyAsync(data);
        if (data.Length < 5 || !data.AsSpan(0, 5).SequenceEqual("%PDF-"u8)) throw new ArgumentException("The selected file is not a PDF.");
        return data;
    }
}
