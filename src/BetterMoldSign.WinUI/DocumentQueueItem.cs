using BetterMoldSign.Core;
using Microsoft.UI.Xaml.Data;

namespace BetterMoldSign.WinUI;

public enum DocumentWorkState { Ready, Verifying, Signing, AwaitingSave, Signed, Stopped }

[Bindable]
public sealed class DocumentQueueItem(string path, long length) : ObservableModel
{
    public string OriginalPath { get; } = path;
    public long OriginalLength { get; } = length;
    public string? OutputPath { get; private set; }
    public string Path => OutputPath ?? OriginalPath;
    public string Name => System.IO.Path.GetFileName(Path);
    public long Length { get; private set; } = length;
    private int position;
    public int Position { get => position; internal set { position = value; Changed(); } }
    public DocumentWorkState State { get; private set; }
    private string message = "Ready";
    public string Message => Report is null ? AppText.Text(message) : VerificationSummary;
    public DocumentVerificationReport? Report { get; private set; }
    public string? VerifiedHash { get; private set; }
    public bool HasReport => Report is not null;
    public string VerificationSummary => Report switch
    {
        null => "",
        { Parsed: false } => AppText.Text("Document could not be verified"),
        { Signatures.Count: 0 } => AppText.Text("No electronic signatures found"),
        { ModifiedAfterSigning: true } => AppText.Text("Document contains changes after signing"),
        { IsValid: false } => AppText.Text("Signature integrity verification failed"),
        _ => AppText.Format("{0} electronic signature(s) — integrity verified", Report.Signatures.Count)
    };
    public string FileSize => FormatSize(Length);
    public static string FormatSize(long bytes) => bytes < 1_048_576 ? $"{bytes / 1024d:0.#} KiB" : $"{bytes / 1_048_576d:0.##} MiB";
    internal void Update(DocumentWorkState state, string message)
    {
        State = state; this.message = message; Changed(nameof(State)); Changed(nameof(Message));
    }
    internal void SetReport(DocumentVerificationReport report, string hash, long size)
    {
        Report = report; VerifiedHash = hash; Length = size;
        Changed(nameof(Report)); Changed(nameof(VerificationSummary)); Changed(nameof(HasReport)); Changed(nameof(FileSize));
    }
    internal void ClearReport()
    {
        Report = null; VerifiedHash = null;
        Changed(nameof(Report)); Changed(nameof(HasReport)); Changed(nameof(VerificationSummary));
    }
    internal void Saved(string path, long size)
    {
        OutputPath = path; Length = size; Report = null; VerifiedHash = null;
        Update(DocumentWorkState.Signed, "Signed and saved");
        Changed(nameof(Path)); Changed(nameof(Name)); Changed(nameof(FileSize)); Changed(nameof(OutputPath));
        Changed(nameof(Report)); Changed(nameof(HasReport)); Changed(nameof(VerificationSummary));
    }
}
