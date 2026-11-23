using System.ComponentModel;
using System.Drawing;
using Forms = System.Windows.Forms;

namespace BetterMoldSign.WinUI;

internal sealed partial class TrayIcon : IDisposable
{
    private readonly MainViewModel viewModel;
    private readonly Forms.NotifyIcon icon;
    private readonly Forms.ToolStripMenuItem start;
    private readonly Forms.ToolStripMenuItem stop;
    private Icon? currentIcon;
    private Color currentColor;

    public TrayIcon(MainWindow window, MainViewModel viewModel)
    {
        this.viewModel = viewModel;
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Show BetterMoldSign", null, (_, _) => window.ShowWindow());
        start = new Forms.ToolStripMenuItem("Start server", null, async (_, _) => await viewModel.SetServerEnabledAsync(true));
        stop = new Forms.ToolStripMenuItem("Stop server", null, async (_, _) => await viewModel.SetServerEnabledAsync(false));
        menu.Items.Add(start); menu.Items.Add(stop);
        menu.Items.Add("Refresh certificates", null, async (_, _) => await viewModel.RefreshAsync());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit desktop (leave server running)", null, (_, _) => window.ExitDesktop());
        icon = new Forms.NotifyIcon { ContextMenuStrip = menu };
        icon.DoubleClick += (_, _) => window.ShowWindow();
        Update();
        icon.Visible = true;
        viewModel.PropertyChanged += Changed;
    }

    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or "" or nameof(MainViewModel.SavedTrayColors) or nameof(MainViewModel.Error)
            or nameof(MainViewModel.IsRunning) or nameof(MainViewModel.HasLiveToken) or nameof(MainViewModel.HasPresentCard)
            or nameof(MainViewModel.IsBusy)) Update();
    }

    private void Update()
    {
        var colors = viewModel.SavedTrayColors;
        (Color color, string message) = viewModel switch
        {
            { Error.Length: > 0 } => (Color.DarkOrange, "check provider / connection errors"),
            { IsRunning: false } => (ColorTranslator.FromHtml(colors.Stopped), "server stopped"),
            { HasLiveToken: true } => (ColorTranslator.FromHtml(colors.Token), "running; USB token/card recognized"),
            { HasPresentCard: true } => (Color.DarkOrange, "card present; signing support unconfirmed"),
            _ => (ColorTranslator.FromHtml(colors.Running), "running; no direct token recognized")
        };
        if (currentIcon is null || currentColor.ToArgb() != color.ToArgb())
        {
            var next = CreateImage(color);
            try { icon.Icon = next; }
            catch { next.Dispose(); throw; }
            currentIcon?.Dispose();
            currentIcon = next;
            currentColor = color;
        }
        icon.Text = "BetterMoldSign — " + message;
        start.Enabled = !viewModel.IsBusy && !viewModel.IsRunning;
        stop.Enabled = !viewModel.IsBusy && viewModel.IsRunning;
    }

    public void Dispose()
    {
        viewModel.PropertyChanged -= Changed;
        icon.Visible = false;
        icon.ContextMenuStrip?.Dispose();
        icon.Dispose();
        currentIcon?.Dispose();
    }
}
