using Skua.Core.Interfaces;
using Skua.Core.Models;
using System;
using System.IO;

namespace Skua.App.Avalonia.Services;

/// <summary>The text of the main windows' title bars.</summary>
public static class AppTitle
{
    public const string Name = "Bonxie LTS Beta 9";

    private static DateTime s_settingsRead = DateTime.MinValue;

    /// <summary>The title for a window whose client has <paramref name="username"/> logged in (null or empty: nobody).</summary>
    public static string For(string? username, bool showUsername)
        => showUsername && !string.IsNullOrWhiteSpace(username) ? $"{Name} - {username.Trim()}" : Name;

    /// <summary>
    /// The "Show Username in Title" option as it is saved now. It is changed in a tab's client, which is another process
    /// than the window showing the title, so the settings are read again whenever their file has changed.
    /// </summary>
    public static bool ShowsUsername(ISettingsService settings)
    {
        try
        {
            DateTime written = File.GetLastWriteTimeUtc(ClientFileSources.SkuaSettingsDIR);
            if (written != s_settingsRead)
            {
                settings.ReloadSettings();
                s_settingsRead = written;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return settings.Get<bool>("ShowUsernameInTitle");
    }
}
