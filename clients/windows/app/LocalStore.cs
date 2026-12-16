using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Freefall.Desktop;

internal static class LocalStore
{
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Freefall");
    private static readonly string Settings = Path.Combine(Folder, "desktop.json");
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter<Page>() } };

    public static Preferences Read()
    {
        try
        {
            var p = JsonSerializer.Deserialize<Preferences>(File.ReadAllBytes(Settings), Json);
            if (p == null || p.ValidationError != null) return new();
            p.Resume();
            return p;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    private static void AtomicWrite(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Folder);
        string temp = Path.Combine(Folder, Path.GetRandomFileName());
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    public static bool Save(Preferences p)
    {
        try { AtomicWrite(Settings, JsonSerializer.SerializeToUtf8Bytes(p, Json)); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // Only allow predefined vendor IDs as filenames. Keys are never a
    // preferences property. Protect using this Windows login's DPAPI key.
    private static string KeyFile(Agent agent)
    {
        if (!agent.NeedsKey || Array.IndexOf(Agent.Choices, agent) < 0)
            throw new ArgumentException("Unknown key account.");
        return Path.Combine(Folder, agent.Id + ".dpapi");
    }

    public static bool HasKey(Agent agent) => agent.NeedsKey && File.Exists(KeyFile(agent));
    public static void EraseKey(Agent agent) => File.Delete(KeyFile(agent));

    public static void SaveKey(Agent agent, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        try
        {
            AtomicWrite(KeyFile(agent), ProtectedData.Protect(bytes, Encoding.UTF8.GetBytes(agent.Id),
                DataProtectionScope.CurrentUser));
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public static string? Key(Agent agent)
    {
        if (!HasKey(agent)) return null;
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(KeyFile(agent)), Encoding.UTF8.GetBytes(agent.Id),
            DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
