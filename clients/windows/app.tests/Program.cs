// No test framework packages, Windows DLLs, desktop or external services.
using Freefall.Desktop;
using System.Text.Json;

int checks = 0;
void Check(bool ok, string message)
{
    if (!ok) throw new InvalidOperationException(message);
    checks++;
}
void Refused(Action action, string message)
{
    try { action(); }
    catch (InvalidOperationException) { checks++; return; }
    throw new InvalidOperationException(message);
}
Preferences Complete(Preferences p)
{
    while (p.Stage != Page.Complete)
        Check(p.Advance(accept: true), $"Could not advance from {p.Stage}");
    return p;
}

// The Rust keyboard monitor starts after the local brain. Until then the
// command window must still honour two intentional Escape presses.
var stop = new StartupEscape();
Check(!stop.Press(10, false) && !stop.Press(11, true), "Auto-repeat does not stop");
Check(stop.Press(1010, false), "Double Esc includes the 1-second boundary");
Check(!stop.Press(1020, false), "Stop is consumed");
Check(!stop.Press(2021, false), "One late Escape starts a new pair");
stop.Reset();
Check(!stop.Press(2022, false), "A new task never inherits the first press");
Check(!stop.Press(2010, false), "A regressing clock is not a double press");

var demo = new Preferences();
Check(demo.Provider.Demo && demo.Mode == "dry-run", "Safe default");
Refused(() => demo.Request("test", null, false), "Not through onboarding yet");
Check(demo.Advance(skip: true) && demo.Stage == Page.Share, "Skip agent stops at disclosure");
Check(!demo.Advance(skip: true, accept: true) && !demo.Covered, "Cannot skip disclosure");
Check(!demo.Advance(), "Cannot continue without acceptance");
Check(demo.Advance(accept: true) && demo.Stage == Page.Permissions, "Explicit acceptance");
Check(!demo.Advance(skip: true), "Cannot skip permissions");
Check(demo.Advance() && demo.Stage == Page.Voice, "Microphone grant optional");
Check(demo.Advance(skip: true) && demo.Stage == Page.Practice, "Voice optional");
Refused(() => demo.Request("test", null, true), "No work before Done");
Check(demo.Advance() && !demo.Advance(), "Done once");
demo.Mode = "background";
var fake = demo.Request("one", "not-a-key", false);
Check(fake.Mode == "dry-run" && fake.PrivateApp == null && fake.ApiKey == null, "Demo must not act, share or get keys");
Refused(() => demo.Request("   ", null, true), "Blank task");
Refused(() => demo.Request("a\nb", null, true), "Multiline task");

var p = Complete(new() { Vendor = "openai", Model = "vision-1", PrivateApp = "notepad.exe" });
Check(p.Disclosure.Contains("OpenAI") && p.Disclosure.Contains("notepad.exe"), "Scope and recipient");
Refused(() => p.Request("act", null, true), "Missing key");
Refused(() => p.Request("act", "key", false), "Even dry-runs need fresh consent");
var real = p.Request("  a & b \"quoted\" | x  ", "secret", true);
Check(real.Text == "a & b \"quoted\" | x" && real.ModelSpec == "openai:vision-1", "Preserve task data");
Check(!real.ToString().Contains("secret") && !real.ToString().Contains("quoted"), "No logging of prompts or secrets");
Check(!JsonSerializer.Serialize(p).Contains("secret"), "Preferences never contain credentials");
foreach (var edited in new[] { p with { Vendor = "gemini" }, p with { Model = "vision-2" },
    p with { PrivateApp = null }, p with { PrivateApp = "other" }, p with { Accepted = null } })
{
    Check(!edited.Covered, "Consent invalidation");
    Refused(() => edited.Request("act", "key", true), "No stale consent");
    edited.Resume();
    Check(edited.Stage == Page.Share, "Cannot relaunch past changed disclosure");
}
foreach (var app in new[] { "", " ", " .exe", "../path", "WindowsTerminal.Exe",
    "Freefall.Desktop", "--fake", @"C:\App.exe", "t\u202EtxE" })
    Check((p with { PrivateApp = app }).ValidationError != null, "Unsafe private selection " + app);
foreach (var mode in new[] { "drive", "DRIVE", "bogus", "" })
    Refused(() => (p with { Mode = mode }).Request("act", "key", true), "Unsupported mode");
foreach (var model in new[] { "", " ", "a key", "--override", "name\nfake:demo" })
    Check((p with { Model = model }).ValidationError != null, "Unsafe model ID");
var invalid = new Preferences { Stage = (Page)90210, Vendor = "unknown" };
invalid.Resume();
Check(invalid.Stage == Page.Agent && !invalid.Covered, "Corrupt settings");
Check((p with { Mode = "background", PrivateApp = null }).ValidationError != null, "Background requires Private mode");
var restored = JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(p))!;
restored.Resume();
Check(restored.Covered && restored.Stage == Page.Complete, "Valid consent survives restart");
foreach (var mode in new[] { "dry-run", "background", "guide" })
{
    var local = Complete(new() { Vendor = "ollama", Model = "qwen2.5vl:7b", Mode = mode, PrivateApp = mode == "background" ? "notepad" : null });
    var request = local.Request("hello", "irrelevant", true);
    Check(request.ApiKey == null && request.Mode == mode && request.ModelSpec == "ollama:qwen2.5vl:7b", "Local run");
}
var rows = new[] { new TaskEntry("Search for Jev", "dry-run", DateTime.Today, TimeSpan.FromSeconds(72), "Done", []),
    new TaskEntry("Find receipts", "guide", DateTime.Today.AddDays(-1), TimeSpan.Zero, "Stopped", []) };
Check(TaskEntry.Search(rows, "  jEV ").Single() == rows[0], "Trimmed history search");
Check(!TaskEntry.Search(rows, "abc").Any(), "Empty search result");
Check(rows[0].Duration == "1:12" && rows[1].Group == "Yesterday", "History details");

Console.WriteLine($"Windows shell: {checks} checks passed.");
