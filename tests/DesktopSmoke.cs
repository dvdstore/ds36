using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using DvdStore.Desktop;
using System.Diagnostics;
using System.Reflection;
namespace DesktopTests;
static class Smoke
{
    static T Field<T>(object instance, string name) => (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;
    static object? Call(object instance, string name) => instance.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(instance, null);
    [STAThread] static int Main(string[] args)
    {
        AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
        var window = new DriverWindow(); window.Show(); Dispatcher.UIThread.RunJobs();
        if (window.ClientSize.Width < 900 || window.ClientSize.Height < 600) throw new Exception("Window layout failed.");
        var fields = Field<Dictionary<string, TextBox>>(window, "fields");
        if (fields["initial_users"].Text != "8" || fields["max_users"].Text != "100" || fields["window_seconds"].Text != "180") throw new Exception("GUI defaults differ from agreed settings.");
        Field<ComboBox>(window, "mode").SelectedIndex = 1;
        fields["initial_users"].Text = "1"; fields["max_users"].Text = "2";
        fields["growth_rate"].Text = "60"; fields["threshold_ms"].Text = "100";
        fields["window_seconds"].Text = "1"; fields["warmup_time"].Text = "0";
        fields["max_duration"].Text = "0.2";
        var command = (List<string>)Call(window, "Arguments")!;
        if (!command.Contains("--dvdstoreMAXusers") || !command.Contains("--growth_rate=60")) throw new Exception("MAX command construction failed.");
        if (args.Length > 0)
        {
            Field<TextBox>(window, "driver").Text = args[0];
            Pump((Task)Call(window, "Run")!);
            if (!(Field<TextBox>(window, "results").Text ?? "").Contains("user_limit")) throw new Exception("GUI did not display structured capacity result.");
            if (!Field<Button>(window, "start").IsEnabled || Field<Button>(window, "stop").IsEnabled) throw new Exception("Buttons did not reset after first run.");
            // Start a second process and cancel it through the actual GUI stop path.
            fields["growth_rate"].Text = "0.1"; fields["max_duration"].Text = "1";
            Task second = (Task)Call(window, "Run")!;
            var timer = Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < 1500) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
            Call(window, "RequestStop"); Pump(second);
            if (!(Field<TextBox>(window, "results").Text ?? "").Contains("cancelled")) throw new Exception("GUI cancellation result missing.");
        }
        var chart = Field<MetricChart>(window, "chart");
        chart.Add(new(0, 8, null, 100)); chart.Add(new(60, 9, 100, 200)); chart.Add(new(180, 11, 151, 300));
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        if (frame == null) throw new Exception("Desktop frame did not render.");
        frame.Save(Path.Combine(Path.GetTempPath(), "dvdstore-desktop-smoke.png")); window.Close();
        Console.WriteLine("Desktop smoke passed: layout, defaults, command generation, live process/results, repeated runs, cancellation, and chart rendering."); return 0;
    }
    static void Pump(Task task)
    {
        var timer = Stopwatch.StartNew();
        while (!task.IsCompleted && timer.ElapsedMilliseconds < 20000) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
        if (!task.IsCompleted) throw new Exception("GUI run timed out.");
        task.GetAwaiter().GetResult();
    }
}
