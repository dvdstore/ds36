using ds2xdriver;
using System.Diagnostics;
using System.Text.Json;
namespace DriverTests
{
    static class Program
    {
        static int assertions;
        static void Check(bool value, string message) { assertions++; if (!value) throw new Exception(message); }
        public static int Main(string[] args)
        {
            if (args.Length > 0) { try { return DriverHost.Run(args); } catch (Exception e) { Console.Error.WriteLine(e.Message); return 2; } }
            var window = new ResponseWindow(180);
            window.Add(new(0, 8, 100, 100));
            window.Add(new(60, 9, 101, 100.01));
            Check(window.AverageMilliseconds == null, "Incomplete window must not pass.");
            window.Add(new(180, 11, 110, 101.81));
            Check(Math.Abs(window.AverageMilliseconds!.Value - 181) < 0.0001, "Weight by iteration count, excluding baseline history.");
            Check(window.MinUsers == 8 && window.MaxUsers == 11, "Window must describe user range.");
            window.Add(new(240, 12, 120, 102.81));
            Check(Math.Abs(window.AverageMilliseconds!.Value - 147.3684210526) < 0.001, "Discard earlier low-load buckets as the window advances.");
            var empty = new ResponseWindow(3); empty.Add(new(0, 8, 0, 0)); empty.Add(new(3, 8, 0, 0));
            Check(empty.AverageMilliseconds == null, "No completed operations is not a zero-ms pass.");
            Child(new[] { "--dvdstoreMAXusers", "--initial_users=9", "--max_users=8" }, 2, null);
            Child(new[] { "--dvdstoreMAXusers", "--growth_rate=NaN" }, 2, null);
            Child(new[] { "--test", "--dvdstoreMAXusers" }, 2, null);
            Child(new[] { "--dvdstoreMAXusers", "--warmup_time=0", "--initial_users=1", "--max_users=2", "--growth_rate=60", "--window_seconds=1", "--threshold_ms=10", "--max_duration=0.2" }, 0, "threshold_exceeded");
            Child(new[] { "--dvdstoreMAXusers", "--warmup_time=0", "--initial_users=1", "--max_users=2", "--growth_rate=60", "--window_seconds=1", "--threshold_ms=100", "--max_duration=0.2" }, 0, "user_limit");
            Child(new[] { "--dvdstoreMAXusers", "--warmup_time=0", "--initial_users=1", "--max_users=2", "--growth_rate=0.1", "--window_seconds=1", "--threshold_ms=100", "--max_duration=0.05" }, 0, "duration_limit");
            Child(new[] { "--test", "--n_stores=2", "--test_timeout=3" }, 0, "test_passed");
            Child(new[] { "--test", "--target=incomplete", "--test_timeout=3" }, 1, "incomplete_test");
            Child(new[] { "--test", "--target=denied", "--test_timeout=3" }, 1, "workload_error");
            Child(new[] { "--test", "--target=hung", "--test_timeout=2" }, 1, "workload_error"); // blocked connect must keep its real reason, not shutdown_timeout
            Child(new[] { "--dvdstoreMAXusers", "--target=stalled", "--window_seconds=1", "--max_duration=0.05" }, 1, "stalled");
            Child(new[] { "--dvdstoreMAXusers", "--target=partialstall", "--window_seconds=1", "--max_duration=0.05" }, 1, "stalled");
            string stopFile = Path.Combine(Path.GetTempPath(), "dvdstore-stop-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(stopFile, "stop");
            try { Child(new[] { "--dvdstoreMAXusers", "--stop_file=" + stopFile }, 130, "cancelled"); }
            finally { File.Delete(stopFile); }
            string configFile = Path.Combine(Path.GetTempPath(), "dvdstore-config-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(configFile, "dvdstoreMAXusers=true\ninitial_users=8\nmax_users=2\n");
            try { Child(new[] { "--config_file=" + configFile, "--initial_users=1", "--window_seconds=1", "--threshold_ms=100", "--growth_rate=60", "--max_duration=0.2" }, 0, "user_limit"); }
            finally { File.Delete(configFile); }
            Console.WriteLine($"Passed {assertions} assertions."); return 0;
        }
        static void Child(string[] args, int expectedExit, string? expectedReason)
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            if (Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) start.ArgumentList.Add(typeof(Program).Assembly.Location);
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var child = Process.Start(start)!;
            var stdout = child.StandardOutput.ReadToEndAsync(); var stderr = child.StandardError.ReadToEndAsync();
            if (!child.WaitForExit(60000)) { child.Kill(true); throw new Exception("Child timed out."); }
            string output = stdout.GetAwaiter().GetResult(); string error = stderr.GetAwaiter().GetResult();
            Check(child.ExitCode == expectedExit, $"Expected exit {expectedExit}, got {child.ExitCode}: {output} {error}");
            if (expectedReason != null)
            {
                string result = output.Split('\n').Last(s => s.StartsWith("{\"type\":\"result\""));
                using var json = JsonDocument.Parse(result);
                Check(json.RootElement.GetProperty("value").GetProperty("Reason").GetString() == expectedReason, result);
                if (expectedReason == "user_limit") Check(json.RootElement.GetProperty("value").GetProperty("ObservedMaxUsers").GetInt32() == 2, "Connected cap must be observed passing.");
            }
        }
    }
}
// Deterministic workload adapter exercises the actual controller without a database.
namespace ds2xdriver
{
    public static class GlobalConstants { public const int MAX_USERS = 1000; }
    public sealed class Controller
    {
        public bool Ready { get; } = true;
        public static int n_threads = 1, n_stores = 1, ramp_rate = 10, log_freq = 1, warmup_time, run_time = 1, search_batch_size = 5, n_searches = 3, n_reviews = 3, n_line_items = 5, n_target_servers = 1;
        public static int pct_newmember, pct_newreviews, pct_newhelpfulness;
        public static double think_time;
        public static string[] target_servers = { "fake" };
        public static string target = "fake";
        public static bool ds2_mode;
        public static volatile bool Start, End;
        public Controller(string[] args)
        {
            foreach (var arg in args)
            {
                var pair = arg[2..].Split('=', 2); if (pair.Length < 2) continue;
                if (pair[0] == "target") target = pair[1];
                if (pair[0] == "n_stores") n_stores = int.Parse(pair[1]);
                if (pair[0] == "warmup_time") warmup_time = int.Parse(pair[1]);
            }
            target_servers = new[] { target };
        }
        public void do_work() { }
    }
    public sealed class User
    {
        readonly int id;
        public User(int user, int server, int store) { id = user; }
        public void Emulate()
        {
            if (Controller.target == "denied") throw new UnauthorizedAccessException("Authentication rejected.");
            if (Controller.target == "hung") { Thread.Sleep(60000); return; }
            DriverHost.Connected(id);
            while (!Controller.Start && !Controller.End) Thread.Sleep(5);
            int iterations = 0;
            while (!Controller.End)
            {
                if (Controller.target == "stalled" || Controller.target == "partialstall" && id == 0) { Thread.Sleep(10); continue; }
                if (DriverHost.IsTest)
                {
                    foreach (string op in new[] { "login", "new_customer", "membership", "browse_category", "browse_actor", "browse_title", "review_actor", "review_title", "review_noorder", "review_star", "review_date", "new_review", "helpfulness", "purchase" })
                        if (Controller.target != "incomplete" || op != "membership") DriverHost.OperationCompleted(op, 0.01);
                }
                DriverHost.IterationCompleted(0.05); Thread.Sleep(10);
                if (DriverHost.IsTest && ++iterations == 2) return;
            }
        }
    }
}
