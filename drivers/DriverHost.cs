using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
namespace ds2xdriver;

public static class DriverHost
{
    public static bool Enabled, IsTest, FixedMode;
    public static volatile bool Cancelled;
    public static string? Failure;
    [ThreadStatic] static string? workerContext;
    [ThreadStatic] static string? currentOperation;
    static readonly Dictionary<string, Dictionary<string, Operation>> TargetStores = new();
    static readonly Dictionary<string, int> TargetCompletions = new();
    static readonly Dictionary<int, double> WorkerProgress = new();
    [ThreadStatic] static int workerId;
    public static void Stage(string name) { currentOperation = name; }
    static readonly object Gate = new();
    static readonly Stopwatch Clock = new();
    static readonly Dictionary<string, Operation> Operations = new();
    static readonly HashSet<int> ConnectedUsers = new();
    static long completed;
    static double responseSeconds, lastProgress;
    static StreamWriter? events;
    public sealed record Operation(long Count, double TotalMilliseconds);
    public sealed record Snapshot(double Seconds, int Users, long Count, double ResponseSeconds);
    public static void ProviderError(Exception e)
    {
        if (Enabled) lock (Gate) Failure ??= workerContext + " operation=" + currentOperation + ": " + e.GetType().Name + ": " + e.GetBaseException().Message;
    }
    public static void OperationCompleted(string name, double seconds)
    {
        if (!Enabled) return;
        lock (Gate)
        {
            Operations.TryGetValue(name, out var old);
            Operations[name] = new((old?.Count ?? 0) + 1, (old?.TotalMilliseconds ?? 0) + 1000 * seconds);
            if (workerContext != null)
            {
                if (!TargetStores.TryGetValue(workerContext, out var scoped)) TargetStores[workerContext] = scoped = new();
                scoped.TryGetValue(name, out var previous);
                scoped[name] = new((previous?.Count ?? 0) + 1, (previous?.TotalMilliseconds ?? 0) + 1000 * seconds);
            }
        }
    }
    public static void IterationCompleted(double seconds)
    {
        if (Enabled) lock (Gate) { completed++; responseSeconds += seconds; lastProgress = Clock.Elapsed.TotalSeconds; WorkerProgress[workerId] = lastProgress; if (workerContext != null) TargetCompletions[workerContext] = TargetCompletions.GetValueOrDefault(workerContext) + 1; }
    }
    public static void Connected(int id) { if (Enabled) lock (Gate) { ConnectedUsers.Add(id); WorkerProgress[id] = Clock.Elapsed.TotalSeconds; } }
    static int Active { get { lock (Gate) return ConnectedUsers.Count; } }
    static void Worker(User user, int id, int server, int store)
    {
        workerId = id; workerContext = $"{Controller.target_servers[server]} store={store} worker={id}"; currentOperation = "connect";
        try { user.Emulate(); }
        catch (Exception e) { ProviderError(e); Console.Error.WriteLine($"Worker {id}: {e}"); }
        finally
        {
            lock (Gate)
            {
                ConnectedUsers.Remove(id); WorkerProgress.Remove(id);
                if (!Controller.End && !IsTest) Failure ??= $"Worker {id} stopped unexpectedly.";
            }
        }
    }
    static void Emit(string type, object value)
    {
        string json = JsonSerializer.Serialize(new { type, value });
        events?.WriteLine(json); events?.Flush();
        if (type == "result") Console.WriteLine(json);
    }
    public static readonly (string Name, string Description, string Default)[] HelpOptions =
    {
        ("GUI", "launch native desktop UI with live charts", "N"),
        ("test", "run full workload validation (2 iterations)", "N"),
        ("test_timeout", "overall --test time limit (sec)", "120"),
        ("dvdstoreMAXusers", "find max users under response time threshold", "N"),
        ("initial_users", "MAX mode: total starting users", "8"),
        ("growth_rate", "MAX mode: new users added per minute", "1"),
        ("threshold_ms", "MAX mode: avg iteration response limit (ms)", "150"),
        ("window_seconds", "MAX mode: rolling measurement window (sec)", "180"),
        ("max_users", "MAX mode: total user ceiling", "100"),
        ("max_duration", "MAX mode: overall limit (min, incl. warmup)", "60"),
        ("events_file", "write JSON Lines samples/results to file", "none"),
        ("stop_file", "stop run gracefully when this file exists", "none"),
    };

    public static int Run(string[] args)
    {
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var legacy = new List<string>();
        string[] names = { "test", "GUI", "dvdstoreMAXusers", "initial_users", "growth_rate", "threshold_ms", "window_seconds", "max_users", "max_duration", "events_file", "stop_file", "test_timeout" };
        var expanded = new List<string>();
        foreach (string input in args)
        {
            if (input.StartsWith("--config_file=", StringComparison.Ordinal))
            {
                foreach (string raw in File.ReadAllLines(input[14..]))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    if (!line.Contains('=')) throw new ArgumentException("Configuration entries require name=value.");
                    expanded.Add("--" + line);
                }
            }
            else expanded.Add(input);
        }
        foreach (string arg in expanded)
        {
            string[] pair = arg.StartsWith("--") ? arg[2..].Split('=', 2) : Array.Empty<string>();
            if (pair.Length > 0 && names.Contains(pair[0], StringComparer.OrdinalIgnoreCase))
            {
                options[pair[0]] = pair.Length == 1 ? "true" : pair[1];
            }
            else legacy.Add(arg);
        }
        bool Flag(string key)
        {
            if (!options.TryGetValue(key, out var text)) return false;
            if (!bool.TryParse(text, out bool flag)) throw new ArgumentException($"--{key} must be true or false.");
            return flag;
        }
        double Number(string key, double fallback, double min, double max, bool integer = false)
        {
            if (!options.TryGetValue(key, out var text)) return fallback;
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value) || value < min || value > max || integer && value != Math.Floor(value))
                throw new ArgumentException($"Invalid --{key}; expected {(integer ? "integer" : "number")} in [{min}, {max}].");
            return value;
        }
        if (Flag("GUI")) return LaunchGui(expanded.ToArray());
        if (args.Any(a => a.Equals("--help", StringComparison.OrdinalIgnoreCase)))
        {
            new Controller(Array.Empty<string>()); return 0;
        }
        IsTest = Flag("test"); bool maxMode = Flag("dvdstoreMAXusers");
        if (maxMode && IsTest) throw new ArgumentException("--test and --dvdstoreMAXusers cannot be combined.");
        Enabled = IsTest || maxMode || options.ContainsKey("events_file");
        FixedMode = Enabled && !IsTest && !maxMode;
        if (!Enabled && options.Keys.Any(k => !new[] { "test", "GUI", "dvdstoreMAXusers" }.Contains(k, StringComparer.OrdinalIgnoreCase))) throw new ArgumentException("Extra options require --test, --GUI, or --dvdstoreMAXusers.");
        int initial = (int)Number("initial_users", 8, 1, GlobalConstants.MAX_USERS, true);
        int ceiling = (int)Number("max_users", 100, 1, GlobalConstants.MAX_USERS, true);
        double growth = Number("growth_rate", 1, 0.001, 600);
        double threshold = Number("threshold_ms", 150, 0.001, 3600000);
        int window = (int)Number("window_seconds", 180, 1, 3600, true);
        double duration = Number("max_duration", 60, 0.01, 1440) * 60;
        double testTimeout = Number("test_timeout", 120, 1, 3600);
        if (maxMode && initial > ceiling) throw new ArgumentException("initial_users exceeds max_users.");
        if (IsTest || maxMode) legacy.Add("--n_threads=1");
        var controller = new Controller(legacy.ToArray());
        if (!controller.Ready) return args.Length == 0 ? 0 : 2;
        if (Controller.n_threads < 1 || Controller.n_threads > GlobalConstants.MAX_USERS || Controller.n_stores < 1 || Controller.ramp_rate < 1 || Controller.log_freq < 1 || Controller.warmup_time < 0 || Controller.run_time < 0 || Controller.think_time < 0 || Controller.search_batch_size < 1 || Controller.search_batch_size > 500 || Controller.n_searches < 1 || Controller.n_reviews < 1 || Controller.n_line_items < 1 || Controller.n_line_items > 500 || Controller.target_servers.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Invalid target, users, stores, timing, search, or cart settings.");
        if (!Enabled) { controller.do_work(); return 0; }
        if (maxMode && duration <= Controller.warmup_time * 60 + window) throw new ArgumentException("max_duration must allow warmup plus a full measurement window.");
        if (IsTest && Controller.ds2_mode) throw new ArgumentException("Full workload test requires ds2_mode=N.");
        if (IsTest)
        {
            Controller.pct_newmember = Controller.pct_newreviews = Controller.pct_newhelpfulness = 100;
            Controller.think_time = 0;
            Console.WriteLine("Testing two complete shopping iterations per target/store. Normal workload writes are retained.");
        }
        if (options.TryGetValue("events_file", out var path)) events = new StreamWriter(path, false);
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; Cancelled = true; };
        var workers = new List<Thread>();
        int requested = 0, lastPassing = 0, firstFailing = 0;
        double? lastAverage = null;
        int minUsers = 0, maxUsers = 0;
        string reason = "duration_limit"; int exit = 0;
        Clock.Start();
        bool StopRequested() => Cancelled || options.TryGetValue("stop_file", out var stop) && File.Exists(stop);
        void AddUser(int server, int store)
        {
            int id = requested++;
            var user = new User(id, server, store);
            var thread = new Thread(() => Worker(user, id, server, store)) { IsBackground = true };
            workers.Add(thread); thread.Start();
        }
        try
        {
            int start = maxMode ? initial : IsTest ? Controller.n_target_servers * Controller.n_stores : Controller.n_threads;
            if (start > GlobalConstants.MAX_USERS) throw new ArgumentException("Too many test target/store combinations.");
            for (int i = 0; i < start; i++) AddUser(i % Controller.n_target_servers, i / Controller.n_target_servers % Controller.n_stores + 1);
            while (Active < start && Clock.Elapsed.TotalSeconds < Math.Min(120, IsTest ? testTimeout : maxMode ? duration : 120))
            {
                if (Failure != null || StopRequested() || workers.Any(t => !t.IsAlive)) break;
                Thread.Sleep(100);
            }
            if (StopRequested()) throw new OperationCanceledException("Run cancelled during connection startup.");
            if (Active != start) throw new InvalidOperationException(Failure ?? $"Initial users could not connect to {Controller.target}. Connected {Active}/{start}; connection deadline reached. Check host, port, network/VPN, and provider diagnostics.");
            Controller.Start = true;
            double startWork = Clock.Elapsed.TotalSeconds;
            double measureAt = startWork + (IsTest ? 0 : Controller.warmup_time * 60);
            double deadline = IsTest ? testTimeout : maxMode ? duration : Controller.run_time == 0 ? double.MaxValue : measureAt + Controller.run_time * 60;
            bool measuring = false;
            double nextSample = startWork + 1, nextUser = measureAt + 60 / growth;
            double? capAt = null, pendingAt = null;
            var rolling = new ResponseWindow(window);
            while (Clock.Elapsed.TotalSeconds < deadline)
            {
                Thread.Sleep(100); double now = Clock.Elapsed.TotalSeconds;
                if (StopRequested()) { reason = "cancelled"; exit = 130; break; }
                if (Failure != null) { reason = "workload_error"; exit = 1; break; }
                if (IsTest && workers.All(t => !t.IsAlive)) { reason = "test_passed"; break; }
                if (!IsTest && workers.Any(t => !t.IsAlive)) { reason = "worker_stopped"; exit = 1; break; }
                if ((maxMode || IsTest) && now - Math.Max(lastProgress, startWork) >= (IsTest ? testTimeout : window))
                { reason = "stalled"; Failure = "No shopping iterations completed within the measurement window."; exit = 1; break; }
                if (maxMode)
                {
                    lock (Gate)
                    {
                        foreach (var (id, progress) in WorkerProgress)
                            if (now - Math.Max(progress, startWork) >= window) { Failure = $"Worker {id} completed no shopping iterations within the measurement window."; break; }
                    }
                    if (Failure != null) { reason = "stalled"; exit = 1; break; }
                }
                if (pendingAt.HasValue && Active < requested && now - pendingAt.Value >= 120) { reason = "connection_timeout"; exit = 1; break; }
                if (Active == requested) pendingAt = null;
                if (maxMode && now >= nextUser && requested < ceiling && Active == requested)
                {
                    AddUser(requested % Controller.n_target_servers, requested / Controller.n_target_servers % Controller.n_stores + 1);
                    pendingAt = now; nextUser += 60 / growth;
                }
                if (maxMode && Active == ceiling) capAt ??= Math.Max(now, measureAt);
                if (now < nextSample) continue;
                nextSample = now + 1;
                lock (Gate)
                {
                    if (now >= measureAt)
                    {
                        if (!measuring) { measuring = true; measureAt = now; }
                        rolling.Add(new Snapshot(now, Active, completed, responseSeconds));
                        lastAverage = rolling.AverageMilliseconds;
                        minUsers = rolling.MinUsers; maxUsers = rolling.MaxUsers;
                        if (maxMode && lastAverage.HasValue && Active == requested)
                        {
                            if (lastAverage > threshold) { firstFailing = Active; reason = "threshold_exceeded"; }
                            else lastPassing = Active;
                        }
                    }
                    Emit("sample", new { Seconds = now, Phase = now < measureAt ? "warmup" : "measurement", RequestedUsers = requested, ActiveUsers = Active, CompletedIterations = completed,
                        WindowMilliseconds = lastAverage, OrdersPerMinute = completed * 60 / Math.Max(1, now - startWork), Operations = new Dictionary<string, Operation>(Operations) });
                    Console.WriteLine($"{now:F0}s users={Active}/{requested} iterations={completed} window_ms={(lastAverage?.ToString("F3", CultureInfo.InvariantCulture) ?? "pending")}");
                }
                if (firstFailing > 0) break;
                if (maxMode && capAt.HasValue && now - capAt.Value >= window && lastAverage.HasValue) { reason = "user_limit"; break; }
            }
            if (IsTest && reason != "test_passed") { reason = Failure != null ? "workload_error" : StopRequested() ? "cancelled" : "test_timeout"; exit = StopRequested() ? 130 : 1; }
            if (IsTest && reason == "test_passed")
            {
                string[] required = { "login", "new_customer", "membership", "browse_category", "browse_actor", "browse_title", "review_actor", "review_title", "review_noorder", "review_star", "review_date", "new_review", "helpfulness", "purchase" };
                foreach (var (context, scoped) in TargetStores)
                    foreach (var op in required) if (!scoped.ContainsKey(op)) { Failure ??= $"{context}: missing test operation {op}"; exit = 1; reason = "incomplete_test"; }
                if (TargetCompletions.Count != requested || TargetCompletions.Values.Any(n => n != 2)) { Failure ??= "Not every target/store completed both iterations."; exit = 1; reason = "incomplete_test"; }
                if (completed != requested * 2) { Failure ??= "Not every target/store completed both shopping iterations."; exit = 1; reason = "incomplete_test"; }
            }
        }
        catch (OperationCanceledException) { reason = "cancelled"; exit = 130; }
        catch (Exception e) { Failure ??= e.Message; reason = "workload_error"; exit = 1; Console.Error.WriteLine(e.Message); }
        finally
        {
            Controller.End = true; Controller.Start = true;
            var drain = Stopwatch.StartNew();
            foreach (var worker in workers) worker.Join(Math.Max(0, 10000 - (int)drain.ElapsedMilliseconds));
            if (workers.Any(t => t.IsAlive))
            {
                // Keep the original cause (e.g. a connection failure); workers blocked in a connect attempt cannot drain.
                if (Failure == null) { Failure = "Workers did not stop within 10 seconds; process exit closes remaining connections."; reason = "shutdown_timeout"; }
                else if (reason != "cancelled") Failure += " (Some workers were still blocked and were abandoned at shutdown.)";
                if (exit == 0) exit = 1;
            }
            lock (Gate)
            {
                if (Failure != null && exit == 0) { exit = 1; reason = "workload_error"; }
                Emit("result", new { Reason = reason, ExitCode = exit, Error = Failure, ObservedMaxUsers = lastPassing, FirstFailingUsers = firstFailing, WindowMilliseconds = lastAverage,
                    MinWindowUsers = minUsers, MaxWindowUsers = maxUsers, RequestedUsers = requested, CompletedIterations = completed,
                    ElapsedSeconds = Clock.Elapsed.TotalSeconds, AverageIterationMilliseconds = completed > 0 ? (double?)(responseSeconds * 1000 / completed) : null,
                    Configuration = new { Target = Controller.target, Stores = Controller.n_stores, Mode = IsTest ? "test" : maxMode ? "MAXusers" : "fixed", InitialUsers = initial, GrowthUsersPerMinute = growth, ThresholdMilliseconds = threshold, WindowSeconds = window, MaximumUsers = ceiling, MaximumDurationMinutes = duration / 60 },
                    Operations = new Dictionary<string, Operation>(Operations), TargetStores, TargetCompletions });
            }
            events?.Dispose();
        }
        return exit;
    }
    static int LaunchGui(string[] args)
    {
        string gui = Path.Combine(AppContext.BaseDirectory, "dvdstore-gui" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        if (!File.Exists(gui)) gui = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "desktop", "dvdstore-gui" + (OperatingSystem.IsWindows() ? ".exe" : "")));
        if (!File.Exists(gui)) throw new FileNotFoundException("Publish the desktop app alongside the provider directories first. See docs/driver-features.md.", gui);
        var start = new ProcessStartInfo(gui) { UseShellExecute = false };
        // Single-file publishes report an empty Assembly.Location, so prefer the running executable itself.
        string self = Environment.ProcessPath ?? "";
        bool viaDotnetHost = Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        string assembly = System.Reflection.Assembly.GetExecutingAssembly().Location;
        string apphost = assembly.Length == 0 ? "" : Path.ChangeExtension(assembly, OperatingSystem.IsWindows() ? ".exe" : null);
        string driverPath = !viaDotnetHost && File.Exists(self) ? self : (File.Exists(apphost) ? apphost : assembly);
        start.ArgumentList.Add("--driver=" + driverPath);
        foreach (var arg in args.Where(a => !a.Equals("--GUI", StringComparison.OrdinalIgnoreCase) && !a.StartsWith("--GUI=", StringComparison.OrdinalIgnoreCase))) start.ArgumentList.Add(arg);
        Process.Start(start); return 0;
    }
}

// Cumulative snapshots keep memory bounded independently of workload throughput.
public sealed class ResponseWindow
{
    readonly double duration;
    readonly Queue<DriverHost.Snapshot> samples = new();
    public ResponseWindow(double seconds) { duration = seconds; }
    public double? AverageMilliseconds { get; private set; }
    public int MinUsers => samples.Count == 0 ? 0 : samples.Min(s => s.Users);
    public int MaxUsers => samples.Count == 0 ? 0 : samples.Max(s => s.Users);
    public void Add(DriverHost.Snapshot sample)
    {
        samples.Enqueue(sample);
        while (samples.Count > 1 && samples.ElementAt(1).Seconds <= sample.Seconds - duration) samples.Dequeue();
        var first = samples.Peek();
        long count = sample.Count - first.Count;
        AverageMilliseconds = sample.Seconds - first.Seconds >= duration && count > 0 ? 1000 * (sample.ResponseSeconds - first.ResponseSeconds) / count : null;
    }
}
