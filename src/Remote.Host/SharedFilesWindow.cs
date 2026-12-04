using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;

namespace Remote.Host;

internal sealed class SharedFilesWindow : Window
{
    private readonly SharedDrive drive;
    private readonly TextBlock location = new(), status = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly ListBox list = new();
    private readonly ObservableCollection<SharedFile> items = [];
    private readonly Button up = new() { Content = "上一级" }, open = new() { Content = "打开目录" },
        refresh = new() { Content = "刷新" }, more = new() { Content = "加载更多" },
        download = new() { Content = "保存到被控机…" }, upload = new() { Content = "发送文件到此目录…" },
        cancel = new() { Content = "取消传输", IsVisible = false };
    private readonly CancellationTokenSource life = new();
    private CancellationTokenSource? transfer;
    private IAsyncEnumerator<SharedFile>? entries;
    private bool busy, closed;
    private string directory = "";

    internal SharedFilesWindow(SharedDrive drive)
    {
        this.drive = drive; Title = $"共享文件 · {drive}"; Width = 625; Height = 540; MinWidth = 450; MinHeight = 320;
        list.ItemsSource = items;
        var grid = new Grid { Margin = new Thickness(16), RowDefinitions = new("Auto,Auto,*,Auto,Auto"), RowSpacing = 8 };
        void Add(Control c, int row) { Grid.SetRow(c, row); grid.Children.Add(c); }
        static StackPanel Row(params Control[] controls)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            foreach (var control in controls) panel.Children.Add(control); return panel;
        }
        Add(location, 0); Add(Row(up, open, refresh, more), 1); Add(list, 2);
        Add(Row(download, upload, cancel), 3); Add(status, 4); Content = grid;
        list.SelectionChanged += (_, _) => Buttons();
        up.Click += async (_, _) => await Navigate(directory[..Math.Max(0, directory.LastIndexOf('\\'))]);
        open.Click += async (_, _) => await OpenDirectory();
        list.DoubleTapped += async (_, _) => await OpenDirectory();
        refresh.Click += async (_, _) => await Navigate(directory);
        more.Click += async (_, _) => await Run(Page);
        download.Click += async (_, _) => await Run(Download);
        upload.Click += async (_, _) => await Run(Upload);
        cancel.Click += (_, _) => transfer?.Cancel();
        Opened += async (_, _) => await Navigate("");
        Closed += async (_, _) => { closed = true; life.Cancel(); if (!busy) await Cleanup(); };
    }

    private void Buttons()
    {
        up.IsEnabled = !busy && directory.Length != 0;
        open.IsEnabled = !busy && list.SelectedItem is SharedFile { Directory: true };
        download.IsEnabled = !busy && list.SelectedItem is SharedFile { Directory: false };
        more.IsVisible = entries != null; more.IsEnabled = refresh.IsEnabled = list.IsEnabled = upload.IsEnabled = !busy;
    }
    private async Task Run(Func<Task> work)
    {
        if (busy || closed) return;
        busy = true; Buttons();
        try { await work(); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException
            or ArgumentException or OverflowException or NotSupportedException)
        { status.Text = e is OperationCanceledException ? "操作已取消。" : e.Message; }
        finally { busy = false; if (closed) await Cleanup(); else Buttons(); }
    }
    private async Task Cleanup()
    {
        try { await CloseDirectory(); } catch (IOException) { }
        life.Dispose();
    }
    private async Task CloseDirectory()
    {
        var previous = entries; entries = null;
        if (previous != null) await previous.DisposeAsync();
    }
    private Task OpenDirectory() => list.SelectedItem is SharedFile { Directory: true } folder
        ? Navigate(SharedDrive.Child(directory, folder.Name)) : Task.CompletedTask;
    private Task Navigate(string path) => Run(async () =>
    {
        await CloseDirectory(); directory = path; location.Text = drive + "　" + (path.Length == 0 ? "\\" : path);
        items.Clear(); entries = drive.Entries(directory, life.Token).GetAsyncEnumerator(); await Page();
    });
    private async Task Page()
    {
        status.Text = "正在读取目录…";
        for (int i = 0; i < 100 && entries != null; i++)
        {
            if (!await entries.MoveNextAsync()) { await CloseDirectory(); break; }
            items.Add(entries.Current);
        }
        status.Text = $"已列出 {items.Count} 项。";
    }
    private async Task Download()
    {
        if (list.SelectedItem is not SharedFile file || file.Directory) return;
        var target = await StorageProvider.SaveFilePickerAsync(new() { Title = "保存到被控机", SuggestedFileName = file.Name, ShowOverwritePrompt = true });
        if (target?.TryGetLocalPath() is not { } path) return;
        await Transfer(token => drive.Download(directory, file.Name, path, token), $"已保存 {file.Name}。");
    }
    private async Task Upload()
    {
        var chosen = await StorageProvider.OpenFilePickerAsync(new() { Title = "选择被控机上的文件", AllowMultiple = false });
        if (chosen.Count == 0) return;
        var file = chosen[0];
        await Transfer(async token =>
        {
            await using var input = await file.OpenReadAsync();
            await drive.Upload(directory, file.Name, input, token);
        }, $"已发送 {file.Name}。");
        await CloseDirectory(); items.Clear(); entries = drive.Entries(directory, life.Token).GetAsyncEnumerator();
        await Page(); status.Text = $"已发送 {file.Name}。";
    }
    private async Task Transfer(Func<CancellationToken, Task> operation, string complete)
    {
        using var token = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
        transfer = token; cancel.IsVisible = true; status.Text = "正在传输…";
        try { await Task.Run(() => operation(token.Token), token.Token); status.Text = complete; }
        finally { cancel.IsVisible = false; transfer = null; }
    }
}
