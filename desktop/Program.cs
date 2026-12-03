using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.Themes.Fluent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DvdStore.Desktop;
static class Program
{
    public static string[] Arguments = Array.Empty<string>();
    [STAThread] public static void Main(string[] args)
    {
        Arguments = args;
        AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace().StartWithClassicDesktopLifetime(args);
    }
}
sealed class App : Application
{
    public override void Initialize() { Styles.Add(new FluentTheme()); RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark; }
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.MainWindow = new DriverWindow();
        base.OnFrameworkInitializationCompleted();
    }
}
sealed class DriverWindow : Window
{
    readonly Dictionary<string, TextBox> fields = new();
    readonly TextBox driver = new() { Watermark = "Path to a published driver .dll or executable" };
    readonly ComboBox mode = new() { ItemsSource = new[] { "Fixed users", "Maximum users", "Full workload test" }, SelectedIndex = 0 };
    readonly TextBox advanced = new() { Watermark = "One additional --name=value option per line", AcceptsReturn = true, MinHeight = 70 };
    readonly TextBox log = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 150 };
    readonly TextBox results = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 170 };
    readonly TextBlock status = new() { Text = "Ready", FontSize = 17 };
    readonly TextBlock operationView = new() { Text = "Operation statistics appear during a run.", FontFamily = new FontFamily("monospace") };
    readonly MetricChart chart = new();
    readonly Button start = new() { Content = "Start run" }, stop = new() { Content = "Stop", IsEnabled = false };
    readonly List<string> eventLines = new();
    Process? process;
    string? sessionDirectory;
    bool closing;
    public DriverWindow()
    {
        Title = "DVD Store Driver"; Width = 1220; Height = 880; MinWidth = 900; MinHeight = 650;
        var header = new StackPanel { Spacing = 10, Margin = new Thickness(20) };
        header.Children.Add(new TextBlock { Text = "DVD Store", FontSize = 28, FontWeight = FontWeight.Bold });
        header.Children.Add(status);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        buttons.Children.Add(start); buttons.Children.Add(stop);
        var save = new Button { Content = "Save configuration" }; var load = new Button { Content = "Load configuration" }; var export = new Button { Content = "Export results" };
        buttons.Children.Add(save); buttons.Children.Add(load); buttons.Children.Add(export); header.Children.Add(buttons);
        var config = new StackPanel { Spacing = 7, Margin = new Thickness(16), Width = 325 };
        Add(config, "Driver (.dll or executable)", driver); Add(config, "Run mode", mode);
        Field(config, "target", "Target (semicolon separates servers)", "10.163.182.219");
        Field(config, "db_size", "Database size", "3GB"); Field(config, "n_stores", "Stores", "5");
        Field(config, "n_threads", "Fixed users per target", "5"); Field(config, "warmup_time", "Warmup (minutes)", "3");
        Field(config, "run_time", "Fixed run duration (minutes)", "5"); Field(config, "ramp_rate", "Fixed startup rate (users/second)", "10");
        Field(config, "initial_users", "MAX initial users (total)", "8"); Field(config, "growth_rate", "MAX growth (users/minute)", "1");
        Field(config, "threshold_ms", "MAX response-time threshold (ms)", "150"); Field(config, "window_seconds", "MAX measurement window (seconds)", "180");
        Field(config, "max_users", "MAX user ceiling (total)", "100"); Field(config, "max_duration", "MAX duration including warmup (minutes)", "60");
        Add(config, "Additional workload options", advanced);
        config.Children.Add(new TextBlock { Text = "Full workload tests leave normal database changes. Each run uses a fresh driver process.", TextWrapping = TextWrapping.Wrap });
        var tabs = new TabControl { Margin = new Thickness(12), ItemsSource = new[] {
            new TabItem { Header = "Performance", Content = chart },
            new TabItem { Header = "Operations", Content = new ScrollViewer { Content = operationView } },
            new TabItem { Header = "Full results", Content = new ScrollViewer { Content = results } },
            new TabItem { Header = "Driver log", Content = new ScrollViewer { Content = log } } } };
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("360,*") };
        body.Children.Add(new ScrollViewer { Content = config }); Grid.SetColumn(tabs, 1); body.Children.Add(tabs);
        var root = new DockPanel(); DockPanel.SetDock(header, Dock.Top); root.Children.Add(header); root.Children.Add(body); Content = root;
        foreach (var arg in Program.Arguments)
        {
            var p = arg.StartsWith("--") ? arg[2..].Split('=', 2) : Array.Empty<string>();
            if (p.Length == 0) continue;
            if (p[0] == "driver" && p.Length == 2) driver.Text = p[1];
            else if (p[0].Equals("dvdstoreMAXusers", StringComparison.OrdinalIgnoreCase)) mode.SelectedIndex = 1;
            else if (p[0].Equals("test", StringComparison.OrdinalIgnoreCase)) mode.SelectedIndex = 2;
            else if (p.Length == 2 && fields.TryGetValue(p[0], out var field)) field.Text = p[1];
            else advanced.Text += arg + Environment.NewLine;
        }
        start.Click += async (_, _) => await Run(); stop.Click += (_, _) => RequestStop();
        save.Click += async (_, _) => await SaveConfiguration(); load.Click += async (_, _) => await LoadConfiguration(); export.Click += async (_, _) => await Export();
        Opened += (_, _) =>
        {
            // Keep the window inside the usable screen area (high-DPI laptops can have < 880 logical pixels of height).
            var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
            if (screen == null) return;
            double scale = screen.Scaling > 0 ? screen.Scaling : 1;
            double maxWidth = screen.WorkingArea.Width / scale - 20, maxHeight = screen.WorkingArea.Height / scale - 20;
            if (Width > maxWidth || Height > maxHeight)
            {
                Width = Math.Max(MinWidth, Math.Min(Width, maxWidth)); Height = Math.Max(MinHeight, Math.Min(Height, maxHeight));
                Position = new PixelPoint(screen.WorkingArea.X + 10, screen.WorkingArea.Y + 10);
            }
        };
        Closing += (_, e) =>
        {
            if (process is { HasExited: false }) { e.Cancel = true; closing = true; RequestStop(); }
        };
    }
    static void Add(StackPanel panel, string title, Control control)
    { panel.Children.Add(new TextBlock { Text = title }); panel.Children.Add(control); }
    void Field(StackPanel panel, string key, string title, string value)
    { var text = new TextBox { Text = value }; fields.Add(key, text); Add(panel, title, text); }
    List<string> Arguments()
    {
        var args = new List<string>();
        foreach (var (key, value) in fields)
        {
            bool maxSetting = new[] { "initial_users", "growth_rate", "threshold_ms", "window_seconds", "max_users", "max_duration" }.Contains(key);
            if (maxSetting && mode.SelectedIndex != 1) continue;
            if (string.IsNullOrWhiteSpace(value.Text)) throw new ArgumentException($"{key} is required.");
            args.Add($"--{key}={value.Text.Trim()}");
        }
        if (mode.SelectedIndex == 1) args.Add("--dvdstoreMAXusers");
        if (mode.SelectedIndex == 2) args.Add("--test");
        foreach (string line in (advanced.Text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string option = line.Trim();
            if (!option.StartsWith("--") || !option.Contains('=')) throw new ArgumentException("Additional options require one --name=value per line.");
            string key = option[2..].Split('=', 2)[0];
            if (fields.ContainsKey(key) || new[] { "GUI", "test", "dvdstoreMAXusers", "events_file", "stop_file" }.Contains(key, StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException($"Use the main controls for {key}.");
            args.Add(option);
        }
        return args;
    }
    async Task Run()
    {
        try
        {
            var args = Arguments(); string path = Path.GetFullPath(driver.Text ?? "");
            if (!File.Exists(path)) throw new FileNotFoundException("Choose an existing driver .dll or executable.", path);
            sessionDirectory = Path.Combine(Path.GetTempPath(), "dvdstore-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(sessionDirectory);
            string events = Path.Combine(sessionDirectory, "events.jsonl");
            args.Add("--events_file=" + events); args.Add("--stop_file=" + Path.Combine(sessionDirectory, "stop"));
            var info = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(path)! };
            bool dll = Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase);
            info.FileName = dll ? Environment.GetEnvironmentVariable("DVDSTORE_DOTNET") ?? "dotnet" : path;
            if (dll) info.ArgumentList.Add(path); foreach (var arg in args) info.ArgumentList.Add(arg);
            eventLines.Clear(); chart.Clear(); log.Text = ""; results.Text = ""; operationView.Text = "Waiting for operations...";
            process = new Process { StartInfo = info };
            if (!process.Start()) throw new InvalidOperationException("Could not start driver.");
            start.IsEnabled = false; stop.IsEnabled = true; status.Text = "Running";
            Task stdout = ReadLog(process.StandardOutput), stderr = ReadLog(process.StandardError);
            int linesRead = 0;
            while (!process.HasExited)
            {
                await Task.Delay(250); linesRead = ReadEvents(events, linesRead);
            }
            await Task.WhenAll(stdout, stderr); ReadEvents(events, linesRead);
            status.Text = $"Finished (exit {process.ExitCode})";
            if (string.IsNullOrWhiteSpace(results.Text)) results.Text = "The driver exited without structured results. See the driver log for validation or startup errors.";
        }
        catch (Exception e) { status.Text = "Unable to run"; results.Text = e.Message; }
        finally { process?.Dispose(); process = null; start.IsEnabled = true; stop.IsEnabled = false; if (closing) Close(); }
    }
    async Task ReadLog(StreamReader reader)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                string text = log.Text ?? "";
                if (text.Length > 150000) text = text[^100000..];
                log.Text = text + line + Environment.NewLine;
            });
        }
    }
    int ReadEvents(string path, int read)
    {
        if (!File.Exists(path)) return read;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(file);
        int index = 0;
        while (reader.ReadLine() is { } line)
        {
            if (index++ < read) continue;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); } catch (JsonException) { break; }
            using (doc)
            {
                var root = doc.RootElement; var value = root.GetProperty("value");
                eventLines.Add(line); read++;
                if (root.GetProperty("type").GetString() == "result") results.Text = JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true });
                else
                {
                    double? response = value.GetProperty("WindowMilliseconds").ValueKind == JsonValueKind.Null ? null : value.GetProperty("WindowMilliseconds").GetDouble();
                    int users = value.GetProperty("ActiveUsers").GetInt32(); double opm = value.GetProperty("OrdersPerMinute").GetDouble();
                    chart.Add(new(value.GetProperty("Seconds").GetDouble(), users, response, opm));
                    status.Text = $"{value.GetProperty("Phase").GetString()} | {users} active users | {opm:F0} orders/min | window {response?.ToString("F2") ?? "pending"} ms";
                    var text = new StringBuilder("Operation                  Count        Average ms\n");
                    foreach (var op in value.GetProperty("Operations").EnumerateObject())
                    {
                        long count = op.Value.GetProperty("Count").GetInt64(); double total = op.Value.GetProperty("TotalMilliseconds").GetDouble();
                        text.AppendLine($"{op.Name,-25} {count,8} {total / Math.Max(1, count),17:F3}");
                    }
                    operationView.Text = text.ToString();
                }
            }
        }
        return read;
    }
    void RequestStop()
    {
        if (sessionDirectory == null || process == null) return;
        File.WriteAllText(Path.Combine(sessionDirectory, "stop"), "stop"); status.Text = "Stopping and closing connections..."; stop.IsEnabled = false;
    }
    async Task SaveConfiguration()
    {
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new() { Title = "Save configuration", SuggestedFileName = "dvdstore-config.json" });
            if (file == null) return;
            var config = fields.ToDictionary(f => f.Key, f => f.Value.Text ?? ""); config["driver"] = driver.Text ?? ""; config["mode"] = mode.SelectedIndex.ToString(); config["advanced"] = advanced.Text ?? "";
            await using var stream = await file.OpenWriteAsync(); stream.SetLength(0); await JsonSerializer.SerializeAsync(stream, config, new JsonSerializerOptions { WriteIndented = true });
        }
        catch (Exception e) { status.Text = e.Message; }
    }
    async Task LoadConfiguration()
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new() { Title = "Load configuration", AllowMultiple = false }); if (files.Count == 0) return;
            await using var stream = await files[0].OpenReadAsync(); var config = await JsonSerializer.DeserializeAsync<Dictionary<string, string>>(stream) ?? new();
            foreach (var (key, value) in config) if (fields.TryGetValue(key, out var field)) field.Text = value;
            driver.Text = config.GetValueOrDefault("driver", driver.Text ?? ""); advanced.Text = config.GetValueOrDefault("advanced", "");
            if (int.TryParse(config.GetValueOrDefault("mode"), out int selected) && selected >= 0 && selected <= 2) mode.SelectedIndex = selected;
        }
        catch (Exception e) { status.Text = e.Message; }
    }
    async Task Export()
    {
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new() { Title = "Export complete results", SuggestedFileName = "dvdstore-results.jsonl" }); if (file == null) return;
            await using var stream = await file.OpenWriteAsync(); stream.SetLength(0); await using var writer = new StreamWriter(stream);
            foreach (var line in eventLines) await writer.WriteLineAsync(line);
        }
        catch (Exception e) { status.Text = e.Message; }
    }
}

sealed record ChartPoint(double Seconds, int Users, double? Response, double Opm);
sealed class MetricChart : Control
{
    readonly List<ChartPoint> points = new();
    double zoom = 1, pointerX = -1;
    public MetricChart()
    {
        ClipToBounds = true; MinHeight = 350;
        PointerWheelChanged += (_, e) => { zoom = Math.Clamp(zoom * (e.Delta.Y > 0 ? 1.25 : 0.8), 1, 50); InvalidateVisual(); e.Handled = true; };
        PointerMoved += (_, e) => { pointerX = e.GetPosition(this).X; InvalidateVisual(); };
        PointerExited += (_, _) => { pointerX = -1; InvalidateVisual(); };
        DoubleTapped += (_, _) => { zoom = 1; InvalidateVisual(); };
    }
    public void Clear() { points.Clear(); InvalidateVisual(); }
    public void Add(ChartPoint point) { points.Add(point); InvalidateVisual(); }
    static void Label(DrawingContext context, string value, double x, double y, IBrush? brush = null)
    {
        context.DrawText(new FormattedText(value, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 13, brush ?? Brushes.LightGray), new Point(x, y));
    }
    public override void Render(DrawingContext context)
    {
        base.Render(context); context.FillRectangle(new SolidColorBrush(Color.Parse("#141c29")), Bounds.WithX(0).WithY(0));
        Label(context, "Scroll to zoom - Hover for values - Double-click to reset", 12, 10);
        if (points.Count < 2) { Label(context, "Performance data appears after the run starts.", 20, 60); return; }
        double end = points[^1].Seconds, begin = Math.Max(points[0].Seconds, end - (end - points[0].Seconds) / zoom);
        var visible = points.Where(p => p.Seconds >= begin).ToArray();
        double left = 65, width = Math.Max(1, Bounds.Width - 85), height = Math.Max(60, (Bounds.Height - 60) / 3);
        double X(ChartPoint p) => left + (p.Seconds - begin) / Math.Max(1, end - begin) * width;
        void Series(string title, Func<ChartPoint, double?> get, IBrush color, int row)
        {
            double top = 40 + row * height; double max = Math.Max(1, visible.Select(p => get(p) ?? 0).Max() * 1.1);
            Label(context, title + $" (0-{max:F0})", 8, top, color);
            context.DrawLine(new Pen(Brushes.Gray), new Point(left, top + height - 25), new Point(left + width, top + height - 25));
            Point? previous = null;
            foreach (var point in visible)
            {
                double? value = get(point); if (!value.HasValue) { previous = null; continue; }
                var current = new Point(X(point), top + 22 + (1 - value.Value / max) * (height - 50));
                if (previous.HasValue) context.DrawLine(new Pen(color, 2), previous.Value, current); previous = current;
            }
        }
        Series("Response ms", p => p.Response, Brushes.Turquoise, 0); Series("Active users", p => p.Users, Brushes.Orange, 1); Series("Orders / min", p => p.Opm, Brushes.LightGreen, 2);
        Label(context, $"{begin:F0}s", left, Bounds.Height - 18); Label(context, $"{end:F0}s", left + width - 50, Bounds.Height - 18);
        if (pointerX >= left && pointerX <= left + width)
        {
            var nearest = visible.MinBy(p => Math.Abs(X(p) - pointerX)); if (nearest == null) return;
            context.DrawLine(new Pen(Brushes.Gray), new Point(X(nearest), 35), new Point(X(nearest), Bounds.Height - 22));
            Label(context, $"{nearest.Seconds:F0}s | {nearest.Users} users | {nearest.Response?.ToString("F2") ?? "pending"} ms | {nearest.Opm:F0} orders/min", 12, 27);
        }
    }
}
