using Freefall.Desktop;
using System.Text.Json;

int checkedCount = 0;
void Check(bool condition, string what)
{
    if (!condition) throw new InvalidOperationException(what);
    ++checkedCount;
}

var request = new RunRequest("private prompt", "guide", "notepad", "gemini:test", "private-key",
    15, true, false);
var pin = new ReviewedScope(41, 133798008123456789, null);
var screen = new ReviewedScope(0, 0, "synthetic-display");
Check(pin.Matches("sample") && !pin.Matches(null), "App identity cannot select a display");
Check(screen.Matches(null) && !screen.Matches("sample"), "Display identity cannot select an app");
Check(!new ReviewedScope(41, 0, null).Matches("sample"), "PID without start time");
Check(!new ReviewedScope(41, 10, "other").Matches("sample"), "Mixed scope");
Check(!new ReviewedScope(0, 0, "").Matches(null), "Missing display identity");
Check(JsonSerializer.Serialize(pin) == """{"Pid":41,"Created":133798008123456789,"Display":null}""",
    "Exact FILETIME in local Rust protocol");
var prefs = new Preferences { Vendor = "ollama", Model = "test", PrivateApp = "sample" };
while (prefs.Stage != Page.Complete) Check(prefs.Advance(accept: true), "Review setup");
var draft = prefs with { Review = pin };
Check(draft.Scope.Contains("PID 41") && draft.Request("show", null, true).Review == pin, "One reviewed instance");
Check(prefs.Review == null && !JsonSerializer.Serialize(draft).Contains("Review"), "Do not persist a task's identity");
Check(!screen.ToString().Contains("synthetic-display"), "No display identifier in diagnostics");
foreach (var unreviewed in new[] { request, request with { Review = screen } })
{
    try
    {
        await new DesktopSession(AppContext.BaseDirectory).RunAsync(unreviewed, (_, _) => { }, CancellationToken.None);
        throw new InvalidOperationException("Unreviewed scope reached the launcher");
    }
    catch (InvalidOperationException ex) when (ex.Message.StartsWith("Review the app")) { checkedCount++; }
}
var exe = Path.GetFullPath("python.exe");
Environment.SetEnvironmentVariable("FREEFALL_PROVIDER", "do-not-inherit");
Environment.SetEnvironmentVariable("OPENAI_API_KEY", "wrong-key");
var info = DesktopSession.BrainInfo(exe, "C:/Test Path/defaults.toml", "secret", request);
Check(!info.UseShellExecute && info.RedirectStandardInput && info.RedirectStandardOutput, "private pipe");
Check(!info.Environment.ContainsKey("FREEFALL_PROVIDER"), "config injection");
Check(!info.Environment.ContainsKey("OPENAI_API_KEY"), "ambient key");
Check(info.Environment["GEMINI_API_KEY"] == "private-key", "chosen provider key only");
Check(info.Environment["FREEFALL_OWNER_TOKEN"] == "secret", "owner key");
Check(!info.ArgumentList.Any(s => s.Contains("private") || s.Contains("secret") || s.Contains("notepad")), "argv leakage");
Check(info.ArgumentList.Last() == "C:/Test Path/defaults.toml", "spaces in paths");
var runner = DesktopSession.StartInfo(exe, "--desktop");
Check(!runner.Environment.ContainsKey("GEMINI_API_KEY") && !runner.Environment.ContainsKey("FREEFALL_OWNER_TOKEN"), "runner gets no key");
var demo = DesktopSession.BrainInfo(exe, "defaults.toml", "secret", request with { ModelSpec = "fake:demo" });
Check(!demo.Environment.ContainsKey("GEMINI_API_KEY"), "no keys for Demo");
Check(DesktopSession.Proof("token", "brain", "nonce") == "d94469da96190654556712504da68b108a24e6abbd08445e3329cd26e38137a3", "brain proof");
Check(DesktopSession.Proof("token", "app", "nonce") == "b65238f775bd87efef0395d4eb6499e28eadd2f57fd5b43cfa27dd89d765f235", "app proof");
var point = SessionEvent.Parse("""{"kind":"point","x":-800.5,"y":303}""");
Check(point.X == -800.5 && point.Y == 303, "multiple monitors");
var gate = SessionEvent.Parse("""{"kind":"confirm","id":"q1","text":"approve","seconds":500}""");
Check(gate.Id == "q1" && gate.Seconds == 60 && !gate.ToString().Contains("approve"), "gate bounded and private");
var result = SessionEvent.Parse("""{"kind":"answer","text":"Привет"}""");
Check(result.Text == "Привет" && !result.ToString().Contains("Привет"), "UTF-8");
Check(SessionEvent.Parse("""{"kind":"stopped","text":"Esc twice"}""").Kind == "stopped", "Esc is not a failure");
Check(info.Environment["FREEFALL_MAX_SECONDS"] == "15", "matching deadline");
if (args.Length == 1)
{
    // Optional installed-tree test. The real broker spawns both processes,
    // with a scripted planner and no capture, keys, network API or input.
    var service = new DesktopSession(Path.Combine(args[0], "desktop"));
    var events = new List<SessionEvent>();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    var fake = request with { Mode = "dry-run", PrivateApp = null, ApiKey = null, ModelSpec = "fake:demo" };
    await service.RunAsync(fake, (e, _) => events.Add(e), timeout.Token);
    Check(events.Any(e => e.Kind == "step"), "real runner submitted Demo");
    Check(events.Any(e => e.Kind == "answer"), "real brain answered");
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    try
    {
        await service.RunAsync(fake, (e, _) => stop.Cancel(), stop.Token);
        throw new InvalidOperationException("Stop ignored");
    }
    catch (OperationCanceledException) { Check(stop.IsCancellationRequested, "Stop cancels the session"); }
}
Console.WriteLine($"Desktop session: {checkedCount} checks passed.");
