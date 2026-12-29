using System.Diagnostics;
using System.Text.Json;

namespace Skua.Core.AppStartup;

/// <summary>A client running in a tab. <see cref="Username"/> is null while no account is logged in on it.</summary>
public sealed record TabClient(int ProcessId, int HostProcessId, string? Username);

/// <summary>
/// The files in the temp folder by which each tab's client tells the tab host and the manager that it runs
/// (<c>pid.client</c>) and which account is logged in on it (<c>pid.txt</c>, <c>pid.location.json</c>).
/// </summary>
public static class TabClients
{
    public static string DefaultDirectory { get; } = Path.Combine(Path.GetTempPath(), "BonxieTabs");

    /// <summary>Called by a tab's client as it starts, so it is known before anyone logs in on it.</summary>
    public static void Register(int hostProcessId, string? directory = null)
    {
        directory ??= DefaultDirectory;
        Directory.CreateDirectory(directory);
        using Process self = Process.GetCurrentProcess();
        File.WriteAllText(ClientFile(directory, self.Id), $"{hostProcessId}|{self.ProcessName}");
    }

    public static void Unregister(int processId, string? directory = null)
    {
        try { File.Delete(ClientFile(directory ?? DefaultDirectory, processId)); } catch { }
    }

    /// <summary>
    /// Records that no account is logged in on the client any more. Without it the account it had counts as running
    /// for as long as the tab is open, and can't be launched anywhere else.
    /// </summary>
    public static void ReportLoggedOut(int processId, string? directory = null)
    {
        directory ??= DefaultDirectory;
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, $"{processId}.txt"), string.Empty);
        string location = Path.Combine(directory, $"{processId}.location.json");
        string temporary = location + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(new { LoggedIn = false, Playing = false, UpdatedUtc = DateTime.UtcNow }));
        File.Move(temporary, location, true);
    }

    /// <summary>Every tab client that is running now, in any Bonxie window.</summary>
    public static List<TabClient> GetRunning(string? directory = null)
    {
        directory ??= DefaultDirectory;
        List<TabClient> clients = [];
        if (!Directory.Exists(directory))
            return clients;

        string[] files;
        try { files = Directory.GetFiles(directory, "*.client"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return clients; }

        foreach (string file in files)
        {
            if (!int.TryParse(Path.GetFileNameWithoutExtension(file), out int processId))
                continue;
            try
            {
                string[] parts = File.ReadAllText(file).Split('|', 2);
                if (parts.Length != 2 || !int.TryParse(parts[0], out int hostProcessId))
                    continue;

                using Process process = Process.GetProcessById(processId);
                // A file left by a client that was killed may name a process id that something else has now.
                if (process.HasExited
                    || !string.Equals(process.ProcessName, parts[1], StringComparison.OrdinalIgnoreCase)
                    || File.GetLastWriteTimeUtc(file) < process.StartTime.ToUniversalTime())
                    continue;

                clients.Add(new TabClient(processId, hostProcessId, ReadUsername(directory, processId, process.StartTime.ToUniversalTime())));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException
                or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                // It closed while it was being looked at.
            }
        }
        return clients;
    }

    private static string? ReadUsername(string directory, int processId, DateTime startedUtc)
    {
        try
        {
            string file = Path.Combine(directory, $"{processId}.txt");
            if (!File.Exists(file) || File.GetLastWriteTimeUtc(file) < startedUtc)
                return null;
            string username = File.ReadAllText(file).Trim();
            return username.Length > 0 ? username : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string ClientFile(string directory, int processId) => Path.Combine(directory, $"{processId}.client");
}
