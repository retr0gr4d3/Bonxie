using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Messaging;
using Material.Icons;
using Material.Icons.Avalonia;
using Skua.Core.Interfaces;
using Skua.Core.Messaging;
using Skua.Core.Models;
using Skua.Core.AppStartup;
using Skua.App.Avalonia.Services;
using static Skua.App.Avalonia.Services.TabHostMessages;
using Skua.Shared.Avalonia.ViewModels;
using Skua.Shared.Avalonia.ViewModels.ScriptRepo;
using Skua.Shared.Avalonia.ViewModels.Dialogs;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Skua.App.Avalonia.Views;

// The named pipe on which later launches hand their arguments to this host, and (off Windows) its tabs their messages.
public partial class TabbedHostWindow
{
    #region Pipe Server

    /// <summary>
    /// The host's pipe, one per process (shared by all its windows): new launches forwarded by a second Bonxie,
    /// the theme and artwork of the clients, and off Windows the clients' messages.
    /// </summary>
    private static void StartPipeServerOnce()
    {
        if (s_pipeServerStarted)
            return;
        s_pipeServerStarted = true;

        Task.Run(async () =>
        {
            while (!s_pipeCts.Token.IsCancellationRequested)
            {
                NamedPipeServerStream? pipeServer = null;
                try
                {
                    pipeServer = new NamedPipeServerStream(
                        App.HostPipeName,
                        PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    using var reg = s_pipeCts.Token.Register(() =>
                    {
                        try { pipeServer?.Dispose(); } catch { }
                    });

                    await pipeServer.WaitForConnectionAsync(s_pipeCts.Token);

                    using (pipeServer)
                    using (StreamReader sr = new(pipeServer))
                    {
                        string? line = await sr.ReadLineAsync();
                        if (!string.IsNullOrWhiteSpace(line))
                        {
                            if (line.StartsWith("ARTWORK|", StringComparison.Ordinal))
                            {
                                string encodedPath = line.Substring("ARTWORK|".Length);
                                Dispatcher.UIThread.Post(() =>
                                {
                                    try
                                    {
                                        string artworkPath = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encodedPath));
                                        Skua.Shared.Avalonia.Controls.Shell.WindowTitleBar.SetArtworkPath(
                                            string.IsNullOrWhiteSpace(artworkPath) ? null : artworkPath);
                                    }
                                    catch (Exception ex)
                                    {
                                        Trace.WriteLine($"Bonxie artwork sync failed: {ex.GetType().Name}: {ex.Message}");
                                    }
                                });
                            }
                            else if (line.StartsWith("THEME|", StringComparison.Ordinal))
                            {
                                string themePayload = line.Substring("THEME|".Length);
                                bool useAccentOnMainTitleBar = false;
                                string themeCsv = themePayload;
                                int separatorIndex = themePayload.IndexOf('|');
                                if (separatorIndex >= 0 &&
                                    bool.TryParse(themePayload[..separatorIndex], out bool parsedAccentSetting))
                                {
                                    useAccentOnMainTitleBar = parsedAccentSetting;
                                    themeCsv = themePayload[(separatorIndex + 1)..];
                                }

                                Dispatcher.UIThread.Post(() =>
                                {
                                    try
                                    {
                                        Skua.Shared.Avalonia.Services.ThemeItem? themeItem =
                                            Skua.Shared.Avalonia.Services.ThemeItem.FromString(themeCsv);
                                        if (themeItem is not null &&
                                            Ioc.Default.GetService<IThemeService>() is Skua.Shared.Avalonia.Services.AvaloniaThemeService themeService)
                                        {
                                            themeService.ApplyExternalThemeSnapshot(themeItem, useAccentOnMainTitleBar);
                                        }
                                    }
                                    catch (Exception ex)
                                    {
                                        Trace.WriteLine($"Bonxie theme sync failed: {ex.GetType().Name}: {ex.Message}");
                                    }
                                });
                            }
                            else if (TabChannel.TryParseHostLine(line, out bool relay, out int clientMsg, out nint clientW, out nint clientL))
                            {
                                Dispatcher.UIThread.Post(() => HandleClientMessage(relay, clientMsg, clientW, clientL));
                            }
                            else
                            {
                                // New tabs go to the host window used last.
                                bool launchRequest = line.StartsWith("LAUNCH|", StringComparison.Ordinal);
                                string requestPayload = launchRequest ? line["LAUNCH|".Length..] : line;
                                string[]? parsedArgs = null;
                                try
                                {
                                    if (launchRequest || requestPayload.TrimStart().StartsWith("["))
                                        parsedArgs = JsonSerializer.Deserialize<string[]>(requestPayload);
                                }
                                catch (JsonException) { }

                                if (launchRequest)
                                {
                                    bool queued = parsedArgs is not null
                                        && await Dispatcher.UIThread.InvokeAsync(() => ActiveWindow?.AddNewInstance(parsedArgs) ?? false);
                                    using StreamWriter writer = new(pipeServer, System.Text.Encoding.UTF8, 1024, leaveOpen: true);
                                    await writer.WriteLineAsync(queued ? "ACK" : "NACK");
                                    await writer.FlushAsync();
                                }
                                else
                                {
                                    parsedArgs ??= ParseRawCommandLine(line);
                                    Dispatcher.UIThread.Post(() => ActiveWindow?.AddNewInstance(parsedArgs));
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    try { pipeServer?.Dispose(); } catch { }
                    break;
                }
                catch
                {
                    try { pipeServer?.Dispose(); } catch { }
                    if (s_pipeCts.Token.IsCancellationRequested) break;
                    await Task.Delay(100);
                }
            }
        });
    }

    private static string[] ParseRawCommandLine(string? cmdLine)
    {
        if (string.IsNullOrWhiteSpace(cmdLine))
            return Array.Empty<string>();

        List<string> args = new();
        bool inQuotes = false;
        var current = new System.Text.StringBuilder();

        for (int i = 0; i < cmdLine.Length; i++)
        {
            char c = cmdLine[i];
            if (c == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    args.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0)
            args.Add(current.ToString());

        return args.ToArray();
    }

    #endregion Pipe Server
}
