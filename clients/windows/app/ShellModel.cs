// The gates in FreefallCore/Onboarding.swift, with the Windows runner's
// stricter mode constraints. No WPF or native types: tested on every OS.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Freefall.Desktop;

// One review, one instance. Display is an opaque local identifier, not a
// screen index. Neither the identifier nor the PID goes into preferences.
internal sealed record ReviewedScope(uint Pid, ulong Created, string? Display)
{
    public bool Matches(string? app) => app is null
        ? Pid == 0 && Created == 0 && !string.IsNullOrWhiteSpace(Display) && Display.Length <= 512
        : Pid != 0 && Created != 0 && Display is null;
    public override string ToString() => "Reviewed scope";
}

internal sealed record RunRequest(string Text, string Mode, string? PrivateApp, string ModelSpec,
    string? ApiKey, int Seconds, bool ShowBuddy, bool SpeakAnswers)
{
    [JsonIgnore] public ReviewedScope? Review { get; init; }

    // Never include a prompt, app name or credential in diagnostic messages.
    public override string ToString() => $"Freefall task ({Mode})";
}

internal sealed record RunUpdate(string Kind, string Text);

internal sealed record Agent(string Id, string Name, string DefaultModel, string? Company = null)
{
    // Keep the shared choices aligned with FreefallCore/BrainLaunch.swift.
    public static readonly Agent[] Choices =
    [
        new("fake", "Demo", "demo"),
        new("openai", "OpenAI", "gpt-6-luna", "OpenAI"),
        new("anthropic", "Anthropic", "claude-haiku-5-5", "Anthropic"),
        new("gemini", "Gemini", "gemini-3.1-flash-lite", "Google"),
        new("openrouter", "OpenRouter", "google/gemini-3.1-flash-lite", "OpenRouter"),
        new("deepseek", "DeepSeek", "deepseek-flash", "DeepSeek"),
        new("vercel", "Vercel AI Gateway", "google/gemini-3.1-flash-lite", "Vercel"),
        new("ollama", "Ollama", "qwen2.5vl:7b"),
        new("lmstudio", "LM Studio", ""),
        new("vllm", "vLLM", "")
    ];

    public bool Demo => Id == "fake";
    public bool NeedsKey => Company != null;
    public string Recipient(string model) => Id switch
    {
        "fake" => "This PC only",
        "openrouter" or "vercel" => $"{Company} and the provider serving {model}",
        _ => Company ?? $"{Name} on this PC"
    };

    public override string ToString() => Name;
}

internal enum Page { Agent, Share, Permissions, Voice, Practice, Complete }

internal sealed record Preferences
{
    public string Vendor { get; set; } = "fake";
    public string Model { get; set; } = "demo";
    // null is intentionally distinct from an unfinished private selection.
    public string? PrivateApp { get; set; }
    public string Mode { get; set; } = "dry-run";
    public int Seconds { get; set; } = 60;
    public bool ShowBuddy { get; set; } = true;
    public bool SpeakAnswers { get; set; }
    public bool VoiceShortcut { get; set; }
    public bool OpenShortcut { get; set; } = true;
    public bool KeepRecent { get; set; } = true;
    public string? Accepted { get; set; }
    public Page Stage { get; set; }

    [JsonIgnore] public ReviewedScope? Review { get; set; }
    [JsonIgnore] public Agent Provider => Agent.Choices.FirstOrDefault(a => a.Id == Vendor)
        ?? throw new InvalidOperationException("Choose an agent.");
    [JsonIgnore] public string Recipient => Provider.Recipient(Model);
    [JsonIgnore] public string Scope => Provider.Demo ? "No screen capture"
        : PrivateApp is null ? "Whole screen (display 1)"
        : Review is { Pid: > 0 } pin ? $"Only {PrivateApp} (PID {pin.Pid})" : $"Only {PrivateApp}";
    [JsonIgnore] public string Disclosure => Provider.Demo
        ? "Demo uses a scripted example on this PC. No screen capture, cloud model, clicks or typing."
        : $"For each task Freefall sends your request, screenshots and accessible app text to {Recipient}. " +
          (PrivateApp is null ? "The primary display is visible, including notifications and other apps."
           : $"Only the windows of the topmost visible instance of {PrivateApp} are shared. Other windows are blacked out.") +
          " A dry run still shares this information.";

    [JsonIgnore] public string? ValidationError
    {
        get
        {
            var agent = Agent.Choices.FirstOrDefault(a => a.Id == Vendor);
            if (agent == null) return "Choose an agent.";
            if (string.IsNullOrWhiteSpace(Model) || Model.Length > 180 || Model.StartsWith('-')
                || Model.Any(c => !char.IsAsciiLetterOrDigit(c) && !"._-/:@+".Contains(c))
                || (agent.Demo && Model != "demo"))
                return "Enter the model ID used by this provider.";
            if (PrivateApp is string app)
            {
                var stem = app.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? app[..^4] : app;
                if (string.IsNullOrWhiteSpace(stem) || stem.Length > 200 || stem.StartsWith('-')
                    || stem != stem.Trim() || stem.EndsWith('.') || stem.Any(c => !char.IsLetterOrDigit(c)
                        && !" ._()-+".Contains(c)))
                    return "Choose one running app, for example notepad. Do not enter a path.";
                if (new[] { "WindowsTerminal", "Freefall.Desktop", "freefall-windows" }
                    .Contains(stem, StringComparer.OrdinalIgnoreCase))
                    return "Choose an app other than Windows Terminal or Freefall.";
            }
            if (!agent.Demo && Mode == "background" && PrivateApp == null)
                return "Background needs one visible app. Choose Private mode in Settings > Privacy.";
            if (Mode is not ("dry-run" or "guide" or "background"))
                return "Choose Dry-run, Background or Guide.";
            if (Seconds is < 5 or > 600) return "Choose a timeout from 5 to 600 seconds.";
            return null;
        }
    }

    // Versioned and bound to every routing and capture choice. A saved
    // acknowledgement is NOT authorization to start a task.
    private string ConsentId => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"v1\n{Vendor}\n{Model}\n{PrivateApp ?? "<whole screen>"}")));
    [JsonIgnore] public bool Covered => ValidationError == null && Accepted == ConsentId;

    public void Resume()
    {
        if (!Enum.IsDefined(Stage) || ValidationError != null) Stage = Page.Agent;
        if (Stage > Page.Share && !Covered) Stage = Page.Share;
    }

    public bool Advance(bool skip = false, bool accept = false)
    {
        if (Stage == Page.Complete || !Enum.IsDefined(Stage)) return false;
        if (skip && Stage is not (Page.Agent or Page.Voice)) return false;
        if (ValidationError != null) return false;
        if (Stage == Page.Share && accept) Accepted = ConsentId;
        if (Stage >= Page.Share && !Covered) return false;
        Stage++;
        return true;
    }

    public RunRequest Request(string text, string? key, bool confirmed)
    {
        if (Stage != Page.Complete || !Covered)
            throw new InvalidOperationException("Review what is shared before running a task.");
        if (string.IsNullOrWhiteSpace(text) || text.Length > 4000 || text.Any(char.IsControl))
            throw new InvalidOperationException("Enter a single request of up to 4,000 characters.");
        if (!Provider.Demo && !confirmed)
            throw new InvalidOperationException("Confirm this task first.");
        if (Provider.NeedsKey && string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException($"Save your {Provider.Name} API key in Settings > Models.");
        return new RunRequest(text.Trim(), Provider.Demo ? "dry-run" : Mode, Provider.Demo ? null : PrivateApp,
            $"{Vendor}:{Model}", Provider.NeedsKey ? key : null, Seconds, ShowBuddy, SpeakAnswers)
            { Review = Provider.Demo ? null : Review };
    }
}

internal sealed record TaskEntry(string Title, string Mode, DateTime Started, TimeSpan Elapsed,
    string Outcome, string[] Lines)
{
    public string Group => Started.Date == DateTime.Today ? "Today"
        : Started.Date == DateTime.Today.AddDays(-1) ? "Yesterday" : "Earlier";
    public string Duration => $"{(int)Elapsed.TotalMinutes}:{Elapsed.Seconds:00}";
    public string Detail => $"{Outcome}  ·  {Mode}  ·  {Started:t}  ·  {Duration}";

    public static IEnumerable<TaskEntry> Search(IEnumerable<TaskEntry> tasks, string query) =>
        tasks.Where(t => t.Title.Contains(query.Trim(), StringComparison.CurrentCultureIgnoreCase));
}
