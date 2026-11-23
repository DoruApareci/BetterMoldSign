using BetterMoldSign.Core;

namespace BetterMoldSign.WinUI;

public sealed partial class MainViewModel
{
    private TrayColors trayDraft = new();
    internal TrayColors SavedTrayColors { get; private set; } = new();

    public string TrayStoppedColor
    {
        get => trayDraft.Stopped;
        set { if (trayDraft.Stopped == value) return; trayDraft = trayDraft with { Stopped = value }; Changed(); }
    }

    public string TrayRunningColor
    {
        get => trayDraft.Running;
        set { if (trayDraft.Running == value) return; trayDraft = trayDraft with { Running = value }; Changed(); }
    }

    public string TrayTokenColor
    {
        get => trayDraft.Token;
        set { if (trayDraft.Token == value) return; trayDraft = trayDraft with { Token = value }; Changed(); }
    }

    private void LoadTraySettings() => trayDraft = SavedTrayColors = profile.LoadTrayColors();

    public Task SaveTraySettingsAsync() => RunAsync(() =>
    {
        var saved = profile.SaveTrayColors(trayDraft);
        TrayStoppedColor = saved.Stopped;
        TrayRunningColor = saved.Running;
        TrayTokenColor = saved.Token;
        if (SavedTrayColors != saved)
        {
            SavedTrayColors = saved;
            Changed(nameof(SavedTrayColors));
        }
        Status = "Tray colors saved";
        return Task.CompletedTask;
    });
}
