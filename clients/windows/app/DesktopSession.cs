// An isolated brain for one task. The API key is visible only to the chosen
// provider process; prompts, private-app names and proofs use anonymous pipes.
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Freefall.Desktop;

internal sealed record SessionEvent(string Kind, string Text, string? Id = null,
    double X = 0, double Y = 0, double Seconds = 0)
{
    public override string ToString() => Kind;

    public static SessionEvent Parse(string line)
    {
        if (line.Length > 128 * 1024) throw new InvalidDataException();
        using var doc = JsonDocument.Parse(line);
        var data = doc.RootElement;
        var kind = data.GetProperty("kind").GetString();
        if (kind == "point")
            return new("point", "", X: data.GetProperty("x").GetDouble(), Y: data.GetProperty("y").GetDouble());
        var text = data.GetProperty("text").GetString() ?? "";
        return kind switch
        {
            "step" or "answer" or "status" or "stopped" => new(kind, text),
            "confirm" => new(kind, text, data.GetProperty("id").GetString(),
                Seconds: Math.Clamp(data.GetProperty("seconds").GetDouble(), 0, 60)),
            _ => throw new InvalidDataException()
        };
    }
}

internal sealed class DesktopSession(string directory)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string install = Path.GetFullPath(Path.Combine(directory, ".."));

    internal static ProcessStartInfo StartInfo(string exe, params string[] args)
    {
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Encoding.UTF8
        };
        info.Environment.Clear();
        // Never inherit another provider key, Freefall config override,
        // Python path, proxy URL, working-directory search path or dotfile.
        foreach (var key in new[] { "WINDIR", "SystemRoot", "TEMP", "TMP", "USERPROFILE",
                                    "APPDATA", "LOCALAPPDATA", "HOMEDRIVE", "HOMEPATH", "LANG" })
            if (Environment.GetEnvironmentVariable(key) is { } value)
                info.Environment[key] = value;
        info.Environment["PATH"] = Environment.SystemDirectory;
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return info;
    }

    internal static string Proof(string owner, string role, string nonce)
    {
        var bytes = HMACSHA256.HashData(Utf8.GetBytes(owner), Utf8.GetBytes($"freefall owner {role}\n{nonce}"));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    internal static ProcessStartInfo BrainInfo(string python, string config, string owner, RunRequest r)
    {
        var info = StartInfo(python, "-I", "-B", "-m", "freefall.desktop", "--provider", r.ModelSpec,
            "--config", config);
        string? key = r.ModelSpec.Split(':', 2)[0] switch
        {
            "openai" => "OPENAI_API_KEY",
            "anthropic" => "ANTHROPIC_API_KEY",
            "gemini" => "GEMINI_API_KEY",
            "openrouter" => "OPENROUTER_API_KEY",
            "deepseek" => "DEEPSEEK_API_KEY",
            "vercel" => "AI_GATEWAY_API_KEY",
            "fake" or "ollama" or "lmstudio" or "vllm" => null,
            _ => throw new InvalidOperationException("Choose an installed provider.")
        };
        if (key != null)
        {
            if (string.IsNullOrWhiteSpace(r.ApiKey)) throw new InvalidOperationException("Save the provider key first.");
            info.Environment[key] = r.ApiKey;
        }
        info.Environment["FREEFALL_OWNER_TOKEN"] = owner;
        info.Environment["FREEFALL_MAX_SECONDS"] = Math.Clamp(r.Seconds, 5, 600).ToString(CultureInfo.InvariantCulture);
        return info;
    }

    private static Process Start(ProcessStartInfo info)
    {
        var child = Process.Start(info) ?? throw new InvalidOperationException("Unable to launch Freefall.");
        // Do not retain logs: some providers include the request in their diagnostics.
        _ = Drain(child.StandardError.BaseStream);
        return child;
    }

    // The same bundled client resolves the topmost instance on both sides
    // of the consent dialog, including Store app hosts. This metadata-only
    // mode accepts a name (or null) on a private pipe and returns one small
    // record. Use no application settings, API keys, hooks or screen capture.
    internal static ReviewedScope? ResolveScope(string directory, string? app)
    {
        string exe = Path.GetFullPath(Path.Combine(directory, "..", "bin", "freefall-windows.exe"));
        if (!File.Exists(exe)) return null;
        try
        {
            using var client = Start(StartInfo(exe, "--desktop-scope"));
            client.StandardInput.WriteLine(JsonSerializer.Serialize(app));
            client.StandardInput.Close();
            if (!client.WaitForExit(3500))
            {
                client.Kill();
                return null;
            }
            if (client.ExitCode != 0) return null;
            var pin = JsonSerializer.Deserialize<ReviewedScope>(client.StandardOutput.ReadToEnd());
            return pin?.Matches(app) == true ? pin : null;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or
            JsonException or DecoderFallbackException or UnauthorizedAccessException) { return null; }
    }

    private static async Task Drain(Stream stream)
    {
        try { await stream.CopyToAsync(Stream.Null).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    private static async Task Stop(Process child)
    {
        try
        {
            try { child.StandardInput.Close(); }
            catch (IOException) { }
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await child.WaitForExitAsync(grace.Token); }
            catch (OperationCanceledException) { if (!child.HasExited) child.Kill(entireProcessTree: true); }
        }
        catch (InvalidOperationException) when (child.HasExited) { }
        finally { child.Dispose(); }
    }

    private static string Secret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private static async Task<ushort> ReadPort(Process brain, CancellationToken ct)
    {
        const string ready = "freefall-desktop:";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            var line = await brain.StandardOutput.ReadLineAsync(timeout.Token);
            if (line != null && line.StartsWith(ready, StringComparison.Ordinal)
                && ushort.TryParse(line.AsSpan(ready.Length), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var port) && port != 0) return port;
            throw new InvalidOperationException("The bundled brain did not start. Check your installation.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new InvalidOperationException("The bundled brain did not start within 40 seconds."); }
    }

    private static async Task Relay(Process client, string payload, Action<SessionEvent, Action<bool>> receive,
        CancellationToken ct)
    {
        client.StandardInput.AutoFlush = true;
        await client.StandardInput.WriteLineAsync(payload.AsMemory(), ct);
        bool receiving = true;
        try
        {
            while (await client.StandardOutput.ReadLineAsync(ct) is string line)
            {
                ct.ThrowIfCancellationRequested();
                var e = SessionEvent.Parse(line);
                if (e.Kind == "stopped") throw new OperationCanceledException("Stopped by Esc twice.");
                bool replied = false;
                // Receive and reply run on the same WPF Dispatcher. A closed
                // dialog, a Stop or a delayed callback never authorizes a later step.
                receive(e, approved =>
                {
                    if (!receiving || ct.IsCancellationRequested || replied || e.Id is null) return;
                    replied = true;
                    try { client.StandardInput.WriteLine(JsonSerializer.Serialize(new { id = e.Id, approved })); }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
                });
            }
        }
        finally { receiving = false; }
        await client.WaitForExitAsync(ct);
        if (client.ExitCode != 0)
            throw new InvalidOperationException("Task stopped. Check the app, capture permissions and provider settings.");
    }

    internal async Task RunAsync(RunRequest r, Action<SessionEvent, Action<bool>> receive, CancellationToken ct)
    {
        if (r.ModelSpec == "fake:demo" ? r.Review != null : r.Review?.Matches(r.PrivateApp) != true)
            throw new InvalidOperationException("Review the app or display for this task first.");
        var python = Path.Combine(install, "brain", "python", "python.exe");
        var client = Path.Combine(install, "bin", "freefall-windows.exe");
        var config = Path.Combine(install, "desktop", "defaults.toml");
        if (!File.Exists(python) || !File.Exists(client) || !File.Exists(config))
            throw new InvalidOperationException("Missing desktop components. Repair or reinstall Freefall.");
        var owner = Secret();
        var nonce = Secret();
        ct.ThrowIfCancellationRequested();
        try
        {
            var brain = Start(BrainInfo(python, config, owner, r));
            try
            {
                var port = await ReadPort(brain, ct);
                var payload = JsonSerializer.Serialize(new
                {
                    text = r.Text, mode = r.Mode, @private = r.PrivateApp, seconds = r.Seconds,
                    provider = r.ModelSpec, port, nonce, review = r.Review,
                    app_proof = Proof(owner, "app", nonce),
                    brain_proof = Proof(owner, "brain", nonce)
                });
                ct.ThrowIfCancellationRequested();
                var runner = Start(StartInfo(client, "--desktop"));
                try { await Relay(runner, payload, receive, ct); }
                finally { await Stop(runner); }
            }
            finally { await Stop(brain); }
        }
        catch (Win32Exception)
        { throw new InvalidOperationException("Windows could not start a Freefall component. Check your installation."); }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException)
        {
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Lost the connection to the local desktop session.");
        }
    }
}
