using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace BetterMoldSign.Desktop;

internal sealed class DesktopTray : IDisposable
{
    private readonly MainWindow window;
    private readonly MainViewModel viewModel;
    private readonly Forms.NotifyIcon tray;
    private readonly Forms.ToolStripMenuItem start;
    private readonly Forms.ToolStripMenuItem stop;
    private readonly Forms.ToolStripMenuItem refresh;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(10) };
    private readonly Icon stoppedIcon = CreateIcon(Color.SlateGray);
    private readonly Icon runningIcon = CreateIcon(Color.RoyalBlue);
    private readonly Icon tokenIcon = CreateIcon(Color.SeaGreen);
    private readonly Icon errorIcon = CreateIcon(Color.DarkOrange);

    public DesktopTray(MainWindow window, MainViewModel viewModel)
    {
        this.window = window;
        this.viewModel = viewModel;
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Show BetterMoldSign", null, (_, _) => Show());
        start = new Forms.ToolStripMenuItem("Start server", null, async (_, _) => await viewModel.StartAsync());
        stop = new Forms.ToolStripMenuItem("Stop server", null, async (_, _) => await viewModel.StopAsync());
        refresh = new Forms.ToolStripMenuItem("Refresh certificates", null, async (_, _) => await viewModel.RefreshCertificatesAsync());
        menu.Items.AddRange([start, stop, refresh, new Forms.ToolStripSeparator()]);
        menu.Items.Add("Exit desktop (leave server running)", null, (_, _) => window.ExitDesktop());
        tray = new Forms.NotifyIcon { Text = "BetterMoldSign — stopped", Icon = stoppedIcon, ContextMenuStrip = menu, Visible = true };
        tray.DoubleClick += (_, _) => Show();
        viewModel.PropertyChanged += ViewModelChanged;
        foreach (var command in new[] { viewModel.StartCommand, viewModel.StopCommand, viewModel.RefreshCommand })
            command.CanExecuteChanged += CommandChanged;
        timer.Tick += RefreshTick;
        timer.Start();
        Update();
    }

    private void Show()
    {
        window.Show();
        if (window.WindowState == System.Windows.WindowState.Minimized) window.WindowState = System.Windows.WindowState.Normal;
        window.Activate();
    }

    private async void RefreshTick(object? sender, EventArgs e)
    {
        // No concurrent scans and no timer backlog while vendor discovery is running.
        if (!viewModel.IsBusy) await viewModel.RefreshServerStateAsync();
    }

    private void ViewModelChanged(object? sender, PropertyChangedEventArgs e) => Update();
    private void CommandChanged(object? sender, EventArgs e) => Update();

    private void Update()
    {
        bool error = !string.IsNullOrEmpty(viewModel.Error) || !string.IsNullOrEmpty(viewModel.DiscoveryErrors);
        tray.Icon = error ? errorIcon : !viewModel.IsRunning ? stoppedIcon : viewModel.HasLiveToken ? tokenIcon : runningIcon;
        tray.Text = error ? "BetterMoldSign — check provider / connection errors"
            : !viewModel.IsRunning ? "BetterMoldSign — server stopped"
            : viewModel.HasLiveToken ? "BetterMoldSign — server running; USB token/card recognized"
            : "BetterMoldSign — server running; no direct token recognized";
        start.Enabled = viewModel.StartCommand.CanExecute(null);
        stop.Enabled = viewModel.StopCommand.CanExecute(null);
        refresh.Enabled = viewModel.RefreshCommand.CanExecute(null);
    }

    private static Icon CreateIcon(Color color)
    {
        using var bitmap = new Bitmap(16, 16);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var brush = new SolidBrush(color);
        graphics.FillEllipse(brush, 1, 1, 14, 14);
        using var pen = new Pen(Color.White, 2);
        graphics.DrawLines(pen, [new Point(4, 8), new Point(7, 11), new Point(12, 5)]);
        nint handle = bitmap.GetHicon();
        try { return (Icon)Icon.FromHandle(handle).Clone(); }
        finally { DestroyIcon(handle); }
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint icon);

    public void Dispose()
    {
        timer.Stop();
        timer.Tick -= RefreshTick;
        viewModel.PropertyChanged -= ViewModelChanged;
        foreach (var command in new[] { viewModel.StartCommand, viewModel.StopCommand, viewModel.RefreshCommand })
            command.CanExecuteChanged -= CommandChanged;
        tray.Visible = false;
        tray.ContextMenuStrip?.Dispose();
        tray.Dispose();
        stoppedIcon.Dispose(); runningIcon.Dispose(); tokenIcon.Dispose(); errorIcon.Dispose();
    }
}
