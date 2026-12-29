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
using Skua.Core.Services;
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

// Commands the host broadcasts to every tab: scripts, login, jumps, options.
public partial class TabbedHostWindow
{
    private async void OnArmySchedulerStart(ScriptSchedulerViewModel.ArmySchedulerMessage m)
    {
        // Every host window gets this message; the first one starts all of them.
        if (m.Handled)
            return;
        m.Handled = true;
        try
        {
            var dialogService = Ioc.Default.GetRequiredService<IDialogService>();

            // Asked off the window thread and all at once, each with a limit: clients that stopped answering cost one
            // limit in all, and the window stays responsive meanwhile.
            TabInfo[] clients = ArmyTabs.Where(info => info.ChildHwnd != IntPtr.Zero).ToArray();
            bool[] loggedIn = await Task.WhenAll(clients.Select(info => Task.Run(() => SendToChild(info, WM_SKUA_CHECK_LOGIN, timeoutMs: 2000) != IntPtr.Zero)));
            int notLoggedInCount = loggedIn.Count(answer => !answer);

            if (notLoggedInCount > 0)
            {
                dialogService.ShowMessageBox($"Cannot start Army Scheduler! {notLoggedInCount} account(s) are not logged in or not responding. Please log them in first.", "Army Scheduler Error");
                return;
            }

            string tempFile = TabHostFiles.Playlist;
            var data = m.Queue.Select(x => new ScriptSchedulerViewModel.SavedScriptItem { Path = x.Path, Id = x.Id, Name = x.Name, OptionsProfile = x.OptionsProfile }).ToList();
            System.IO.File.WriteAllText(tempFile, System.Text.Json.JsonSerializer.Serialize(data));

            foreach (var info in ArmyTabs)
                if (info.ChildHwnd != IntPtr.Zero)
                    PostToChild(info, WM_SKUA_ARMY_SCHEDULER, IntPtr.Zero, IntPtr.Zero);

            dialogService.ShowMessageBox("Army Scheduler payload has been broadcasted. All active accounts will now seamlessly rebuild their queues and begin executing the playlist.", "Army Scheduler Started");
        }
        catch { }
    }

    private void OnArmySchedulerStop(ScriptSchedulerViewModel.ArmySchedulerStopMessage m)
    {
        if (m.Handled)
            return;
        m.Handled = true;
        try
        {
            foreach (var info in ArmyTabs)
                if (info.ChildHwnd != IntPtr.Zero)
                    PostToChild(info, WM_SKUA_ARMY_SCHEDULER_STOP, IntPtr.Zero, IntPtr.Zero);

            var dialogService = Ioc.Default.GetRequiredService<IDialogService>();
            dialogService.ShowMessageBox("Stop signal has been successfully broadcasted. All accounts are now halting their schedulers.", "Army Scheduler Stopped");
        }
        catch { }
    }

    private void MenuItem_ArmyScheduler_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var windowService = Ioc.Default.GetRequiredService<IWindowService>();
            windowService.RegisterManagedWindow("Scheduler", Ioc.Default.GetRequiredService<ScriptSchedulerViewModel>());
            windowService.RegisterManagedWindow("Script Repo", Ioc.Default.GetRequiredService<ScriptRepoViewModel>());
            windowService.ShowManagedWindow("Scheduler");
        }
        catch (Exception ex)
        {
            Ioc.Default.GetRequiredService<IDialogService>().ShowMessageBox(ex.ToString(), "Error Opening Scheduler");
        }
    }

    private bool _ignoreSelectionChange = false;

    private void Options_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        var options = sender as IScriptOption;
        if (options == null) return;

        int optionId = -1;
        bool val = false;

        switch (e.PropertyName)
        {
            case "LagKiller": optionId = 1; val = options.LagKiller; break;
            case "HeadlessMode": optionId = 2; val = options.HeadlessMode; break;
            case "HidePlayers": optionId = 3; val = options.HidePlayers; break;
            case "DisableFX": optionId = 4; val = options.DisableFX; break;
            case "InfiniteRange": optionId = 5; val = options.InfiniteRange; break;
            case "StreamerMode": optionId = 9; val = options.StreamerMode; break;
            case "AggroMonsters": optionId = 10; val = options.AggroMonsters; break;
        }

        if (optionId != -1)
            BroadcastOption(optionId, val);
    }

    // This window's tabs only: every host window hears the option change and tells its own.
    private void BroadcastOption(int optionId, bool val)
    {
        foreach (var info in _tabs.Values)
            if (info.ChildHwnd != IntPtr.Zero)
                PostToChild(info, WM_SKUA_SET_OPTION, new IntPtr(optionId), new IntPtr(val ? 1 : 0));
    }

    private async void MenuItem_StartAllScripts_Click(object? sender, RoutedEventArgs e)
    {
        if (MenuStartScripts != null) MenuStartScripts.IsEnabled = false;
        if (MenuStopScripts != null) MenuStopScripts.IsEnabled = false;

        foreach (var info in ArmyTabs)
            if (info.ChildHwnd != IntPtr.Zero)
                PostToChild(info, WM_SKUA_SET_OPTION, new IntPtr(99), new IntPtr(1));

        await Task.Delay(2000);

        if (MenuStartScripts != null) MenuStartScripts.IsEnabled = true;
        if (MenuStopScripts != null) MenuStopScripts.IsEnabled = true;
    }

    private async void MenuItem_StopAllScripts_Click(object? sender, RoutedEventArgs e)
    {
        if (MenuStartScripts != null) MenuStartScripts.IsEnabled = false;
        if (MenuStopScripts != null) MenuStopScripts.IsEnabled = false;

        foreach (var info in ArmyTabs)
            if (info.ChildHwnd != IntPtr.Zero)
                PostToChild(info, WM_SKUA_SET_OPTION, new IntPtr(99), new IntPtr(0));

        await Task.Delay(4000);

        if (MenuStartScripts != null) MenuStartScripts.IsEnabled = true;
        if (MenuStopScripts != null) MenuStopScripts.IsEnabled = true;
    }

    private async void MenuItem_StartAutoAttackAll_Click(object? sender, RoutedEventArgs e)
    {
        if (MenuStartAutoAttack != null) MenuStartAutoAttack.IsEnabled = false;
        if (MenuStopAutoAttack != null) MenuStopAutoAttack.IsEnabled = false;

        foreach (var info in ArmyTabs)
            if (info.ChildHwnd != IntPtr.Zero)
                PostToChild(info, WM_SKUA_AUTO_ATTACK, new IntPtr(1), IntPtr.Zero);

        await Task.Delay(2000);

        if (MenuStartAutoAttack != null) MenuStartAutoAttack.IsEnabled = true;
        if (MenuStopAutoAttack != null) MenuStopAutoAttack.IsEnabled = true;
    }

    private async void MenuItem_StopAutoAttackAll_Click(object? sender, RoutedEventArgs e)
    {
        if (MenuStartAutoAttack != null) MenuStartAutoAttack.IsEnabled = false;
        if (MenuStopAutoAttack != null) MenuStopAutoAttack.IsEnabled = false;

        foreach (var info in ArmyTabs)
            if (info.ChildHwnd != IntPtr.Zero)
                PostToChild(info, WM_SKUA_AUTO_ATTACK, new IntPtr(0), IntPtr.Zero);

        await Task.Delay(2000);

        if (MenuStartAutoAttack != null) MenuStartAutoAttack.IsEnabled = true;
        if (MenuStopAutoAttack != null) MenuStopAutoAttack.IsEnabled = true;
    }

    // This window's tabs only: every host window gets the LoadScriptMessage and tells its own.
    private void BroadcastScriptAction(string scriptPath, int msg)
    {
        try
        {
            string tempFile = TabHostFiles.Script;
            System.IO.File.WriteAllText(tempFile, scriptPath);

            foreach (var info in _tabs.Values)
            {
                if (info.ChildHwnd != IntPtr.Zero)
                {
                    PostToChild(info, msg, IntPtr.Zero, IntPtr.Zero);
                }
            }
        }
        catch { }
    }

    private void MenuItem_LoadScriptAll_Click(object? sender, RoutedEventArgs e)
    {
        var windowService = Ioc.Default.GetRequiredService<IWindowService>();
        windowService.RegisterManagedWindow("Script Repo", Ioc.Default.GetRequiredService<ScriptRepoViewModel>());
        windowService.ShowManagedWindow("Script Repo");
    }

    private async void MenuItem_LoginAll_Click(object? sender, RoutedEventArgs e)
    {
        var menuItem = sender as MenuItem;
        string originalHeader = menuItem?.Header?.ToString() ?? "Login All Clients";
        if (menuItem != null) menuItem.IsEnabled = false;

        int count = 1;
        int total = ArmyTabs.Count(i => i.ChildHwnd != IntPtr.Zero);

        foreach (var info in ArmyTabs)
        {
            if (info.ChildHwnd != IntPtr.Zero)
            {
                if (menuItem != null) menuItem.Header = $"Logging in... ({count}/{total})";
                PostToChild(info, WM_SKUA_LOGIN, IntPtr.Zero, IntPtr.Zero);
                await Task.Delay(2000);
                count++;
            }
        }

        if (menuItem != null)
        {
            menuItem.Header = originalHeader;
            menuItem.IsEnabled = true;
        }
    }

    private void MenuItem_LogoutAll_Click(object? sender, RoutedEventArgs e)
    {
        foreach (var info in ArmyTabs)
            if (info.ChildHwnd != IntPtr.Zero)
                PostToChild(info, WM_SKUA_LOGOUT, IntPtr.Zero, IntPtr.Zero);
    }

    private string _lastAcceptQuestId = "";

    private async void MenuItem_ChangeServerAll_Click(object? sender, RoutedEventArgs e)
    {
        List<string> serverNames;
        try
        {
            IScriptServers? scriptServers = Ioc.Default.GetService<IScriptServers>();
            if (scriptServers is null)
            {
                Ioc.Default.GetService<IDialogService>()?.ShowMessageBox("The server service is unavailable. Please restart Bonxie and try again.", "Change Server for All");
                return;
            }

            List<Skua.Core.Models.Servers.Server> servers = await scriptServers.GetServers(true);
            serverNames = servers
                .Where(server => server.Online && !string.IsNullOrWhiteSpace(server.Name) && !string.IsNullOrWhiteSpace(server.IP))
                .Select(server => server.Name.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Failed to load Army Control servers: {ex.GetType().Name}: {ex.Message}");
            Ioc.Default.GetService<IDialogService>()?.ShowMessageBox("Could not load the current server list. Check your connection and try again.", "Change Server for All");
            return;
        }

        if (serverNames.Count == 0)
        {
            Ioc.Default.GetService<IDialogService>()?.ShowMessageBox("The server API did not return any online servers.", "Change Server for All");
            return;
        }

        Window dialog = new Window
        {
            Title = "Change Server for All",
            Width = 360,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Background = this.Background
        };
        StackPanel panel = new StackPanel { Spacing = 12, Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = "Select the server for all open clients:", TextWrapping = TextWrapping.Wrap });

        string initialServer = serverNames.FirstOrDefault(name => name.Equals("Artix", StringComparison.OrdinalIgnoreCase)) ?? serverNames[0];
        ComboBox serverPicker = new ComboBox
        {
            ItemsSource = serverNames,
            SelectedItem = initialServer,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        panel.Children.Add(serverPicker);

        StackPanel buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        Button cancelButton = new Button { Content = "Cancel", MinWidth = 84 };
        Button changeButton = new Button { Content = "Change Server", MinWidth = 110, IsDefault = true };
        cancelButton.Click += (_, _) => dialog.Close(false);
        changeButton.Click += (_, _) => dialog.Close(true);
        buttons.Children.Add(cancelButton);
        buttons.Children.Add(changeButton);
        panel.Children.Add(buttons);
        dialog.Content = panel;

        bool? confirmed = await dialog.ShowDialog<bool?>(this);
        string targetServer = serverPicker.SelectedItem?.ToString()?.Trim() ?? string.Empty;
        if (confirmed != true || string.IsNullOrWhiteSpace(targetServer))
            return;

        try
        {
            string tempFile = TabHostFiles.ChangeServer;
            File.WriteAllText(tempFile, targetServer);
            int sentCount = 0;
            foreach (var info in ArmyTabs)
            {
                if (info.ChildHwnd != IntPtr.Zero && PostToChild(info, WM_SKUA_CHANGE_SERVER, IntPtr.Zero, IntPtr.Zero))
                    sentCount++;
            }

            if (sentCount == 0)
                Ioc.Default.GetService<IDialogService>()?.ShowMessageBox("No active client windows were available to receive the server change.", "Change Server for All");
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Failed to broadcast Army Control server change: {ex.GetType().Name}: {ex.Message}");
            Ioc.Default.GetService<IDialogService>()?.ShowMessageBox("Could not send the server change to the clients.", "Change Server for All");
        }
    }

    private void MenuItem_AcceptQuest_Click(object? sender, RoutedEventArgs e)
    {
        var vm = new InputDialogViewModel("Accept Quest (Army)", "Enter quest ID to accept/register on all accounts:", "e.g., 1907", false);
        vm.DialogTextInput = _lastAcceptQuestId;

        if (Ioc.Default.GetRequiredService<IDialogService>().ShowDialog(vm) == true)
        {
            string questId = vm.DialogTextInput?.Trim() ?? "";
            if (!string.IsNullOrWhiteSpace(questId))
            {
                _lastAcceptQuestId = questId;
                string tempFile = TabHostFiles.AcceptQuest;
                System.IO.File.WriteAllLines(tempFile, new[] { questId, "-1" });

                foreach (var info in ArmyTabs)
                    if (info.ChildHwnd != IntPtr.Zero)
                        PostToChild(info, WM_SKUA_ACCEPT_QUEST, IntPtr.Zero, IntPtr.Zero);
            }
        }
    }

    // Asks every client of this window (not other host windows) to write its Script log to one new folder. Each tab
    // is numbered by its position in this window's tab strip, which names its file ("<Script>-P<n>.txt").
    private async void MenuItem_SaveAllLogs_Click(object? sender, RoutedEventArgs e)
    {
        var dialogService = Ioc.Default.GetRequiredService<IDialogService>();

        // Clients and their tab positions; read again after the folder picker, since tabs can move while it is open.
        List<(TabInfo Info, int Position, Process Process)> CollectTargets()
        {
            List<(TabInfo Info, int Position, Process Process)> found = new();
            int position = 0;
            foreach (TabItem tab in InstancesTabControl.Items.OfType<TabItem>())
            {
                if (!_tabs.TryGetValue(tab, out TabInfo? info))
                    continue;
                position++;
                if (info.ChildHwnd != IntPtr.Zero && info.Process is { } process && IsRunning(process))
                    found.Add((info, position, process));
            }
            return found;
        }

        int? token = null;
        if (MenuSaveAllLogs != null) MenuSaveAllLogs.IsEnabled = false;
        try
        {
            if (CollectTargets().Count == 0)
            {
                dialogService.ShowMessageBox("There are no open clients in this window.", "Save All Logs");
                return;
            }

            var folders = await StorageProvider.OpenFolderPickerAsync(new global::Avalonia.Platform.Storage.FolderPickerOpenOptions
            {
                Title = "Choose where to save the logs",
                AllowMultiple = false
            });
            var pickedFolder = folders.FirstOrDefault();
            if (pickedFolder is null)
                return;
            string? baseFolder = global::Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(pickedFolder);
            if (string.IsNullOrWhiteSpace(baseFolder))
                return;

            var clients = CollectTargets();
            if (clients.Count == 0)
            {
                dialogService.ShowMessageBox("There are no open clients in this window.", "Save All Logs");
                return;
            }

            string exportFolder = ScriptLogExport.CreateExportFolder(baseFolder);
            token = ScriptLogExport.CreateRequest(exportFolder);

            List<ScriptLogExport.Target> targets = new();
            foreach (var (client, position, process) in clients)
            {
                // A client whose window is gone can't answer, so it isn't waited for.
                bool asked = PostToChild(client, WM_SKUA_SAVE_LOGS, new IntPtr(position), new IntPtr(token.Value));
                targets.Add(new ScriptLogExport.Target(position, () => asked && IsRunning(process)));
            }

            ScriptLogExport.Result export = await ScriptLogExport.WaitAsync(exportFolder, targets, TimeSpan.FromSeconds(10));
            // Before the message box, which stays open until the user answers: no client may start a log after this.
            ScriptLogExport.DeleteRequest(token.Value);
            token = null;

            string message = export.IsComplete
                ? $"Saved the Script logs of {export.Saved} client(s) to:\r\n{exportFolder}"
                : $"Saved {export.Saved} of {export.Total} Script logs to:\r\n{exportFolder}\r\n\r\nThe other clients were closed, failed to save or did not answer in time.";
            DialogResult result = dialogService.ShowMessageBox(message, "Save All Logs", "Open Folder", "OK");
            if (result.Text == "Open Folder")
                Process.Start(new ProcessStartInfo { FileName = exportFolder, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            dialogService.ShowMessageBox($"Could not save the logs:\r\n{ex.Message}", "Save All Logs");
        }
        finally
        {
            if (token is not null)
                ScriptLogExport.DeleteRequest(token.Value);
            if (MenuSaveAllLogs != null) MenuSaveAllLogs.IsEnabled = true;
        }
    }

    // A tab closed meanwhile disposes its Process, whose HasExited then throws.
    private static bool IsRunning(Process process)
    {
        try
        {
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
