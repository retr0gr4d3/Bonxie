using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Messaging;
using Skua.App.Avalonia.Services;
using Skua.Core;
using Skua.Core.AppStartup;
using Skua.Core.Interfaces;
using Skua.Core.Models;
using Skua.Core.Scripts;
using Skua.Core.Services;
using Skua.Manager.Avalonia.ViewModels;
using System.ComponentModel;
using System.Diagnostics;

namespace Skua.Tests;

/// <summary>Issues users reported against Beta 8.</summary>
public class ReportedIssuesTests : IDisposable
{
    private readonly string _tabs = Path.Combine(TestEnvironment.Root, "tabs-" + Guid.NewGuid().ToString("N"));

    public ReportedIssuesTests() => Directory.CreateDirectory(_tabs);

    public void Dispose()
    {
        TestEnvironment.RequireInsideRoot(_tabs);
        Directory.Delete(_tabs, true);
    }

    private string TabFile(string suffix) => Path.Combine(_tabs, Environment.ProcessId + suffix);

    // Lag Killer

    [Fact]
    public void Lag_killer_is_accepted_and_never_reaches_the_game()
    {
        List<string> calls = [];
        IFlashUtil flash = Stub.Of<IFlashUtil>(s => s
            .Set("Call", args => { calls.Add($"{args![0]}"); return null; })
            .Set("SetGameObject", args => { calls.Add($"{args![0]}"); return null; }));
        IScriptOption options = new ScriptOption(new Lazy<IFlashUtil>(() => flash), Stub.Of<ISettingsService>());

        options.LagKiller = true;
        Assert.True(options.LagKiller);
        options.LagKiller = false;
        Assert.False(options.LagKiller);
        StrongReferenceMessenger.Default.UnregisterAll(options);
        Assert.Empty(calls);
    }

    [Fact]
    public void A_script_that_turns_lag_killer_on_still_compiles_and_runs()
    {
        _ = TestClient.Instance;
        Compiler compiler = Ioc.Default.GetRequiredService<Compiler>();
        Type? type = compiler.CompileClassToType(
            "using Skua.Core.Interfaces; public class LagScript { public bool Run(IScriptOption o) { o.LagKiller = true; o.LagKiller = !o.LagKiller; return o.LagKiller; } } // " + Guid.NewGuid(),
            Random.Shared.Next(), scriptName: "LagScript");
        Assert.True(type is not null, compiler.ErrorMessage);
        IScriptOption options = new ScriptOption(new Lazy<IFlashUtil>(() => throw new InvalidOperationException("The game was called.")), Stub.Of<ISettingsService>());
        try
        {
            Assert.Equal(false, type!.GetMethod("Run")!.Invoke(Activator.CreateInstance(type), [options]));
        }
        finally
        {
            // It listens for script stops, also those of later tests.
            StrongReferenceMessenger.Default.UnregisterAll(options);
        }
    }

    [Fact]
    public void Lag_killer_has_no_hotkey_left()
        => Assert.DoesNotContain(HotKeys.GetRegistry().Keys, key => key.Contains("LagKiller", StringComparison.OrdinalIgnoreCase));

    // Edit Script

    private sealed class Editors(IDialogService dialogs, bool useLocal, params string[] installed)
        : ProcessStartService(Stub.Of<ISettingsService>(s => s.Set("Get", _ => useLocal)), dialogs)
    {
        public List<ProcessStartInfo> Tried { get; } = [];

        protected override void Start(ProcessStartInfo info)
        {
            Tried.Add(info);
            if (!installed.Contains(info.FileName))
                throw new Win32Exception(2);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Edit_script_without_vs_code_opens_notepad(bool useLocal)
    {
        if (!OperatingSystem.IsWindows())
            return;
        Editors editors = new(Stub.Of<IDialogService>(), useLocal, "notepad");
        editors.OpenVSC(@"C:\My Scripts\a b.cs");
        Assert.Equal(["code", "notepad"], editors.Tried.Select(info => info.FileName));
        Assert.Equal([@"C:\My Scripts\a b.cs"], editors.Tried[^1].ArgumentList);
    }

    [Fact]
    public void Edit_script_without_any_editor_says_so_instead_of_crashing()
    {
        if (!OperatingSystem.IsWindows())
            return;
        List<string> shown = [];
        IDialogService dialogs = Stub.Of<IDialogService>(s => s.Set("ShowMessageBox", args => { shown.Add((string)args![1]!); return null; }));
        Editors editors = new(dialogs, useLocal: true);
        editors.OpenVSC(@"C:\a.cs");
        editors.OpenVSC();
        editors.OpenVSC(string.Empty); // no script loaded
        Assert.Equal(["Editor Not Found", "VSCode not found"], shown);
    }

    [Fact]
    public void Edit_script_uses_an_installed_vs_code()
    {
        if (!OperatingSystem.IsWindows())
            return;
        Editors editors = new(Stub.Of<IDialogService>(), useLocal: true, "code");
        editors.OpenVSC(@"C:\My Scripts\a b.cs");
        Assert.Equal([ClientFileSources.SkuaScriptsDIR, @"C:\My Scripts\a b.cs"], Assert.Single(editors.Tried).ArgumentList);
    }

    // Username in the title bar

    [Theory]
    [InlineData("Hero", true, AppTitle.Name + " - Hero")]
    [InlineData("Hero", false, AppTitle.Name)]
    [InlineData(null, true, AppTitle.Name)]
    [InlineData(" ", true, AppTitle.Name)]
    public void The_title_shows_the_account_only_when_asked_to(string? username, bool show, string title)
        => Assert.Equal(title, AppTitle.For(username, show));

    [Fact]
    public void The_title_option_changed_in_a_tab_reaches_the_tab_window()
    {
        UnifiedSettingsService window = new(AppRole.Client), tab = new(AppRole.Client);
        foreach (bool show in new[] { false, true, false })
        {
            tab.Set("ShowUsernameInTitle", show);
            // Two saves can fall within one tick of the file system's clock.
            File.SetLastWriteTimeUtc(ClientFileSources.SkuaSettingsDIR, DateTime.UtcNow.AddSeconds(Random.Shared.Next(1, 100000)));
            Assert.Equal(show, AppTitle.ShowsUsername(window));
        }
        tab.Set("ShowUsernameInTitle", true);
    }

    // Quick launch and the manager's list

    [Fact]
    public void A_tab_is_known_before_during_and_after_a_login()
    {
        TabClients.Register(4242, _tabs);
        Assert.Equal(new TabClient(Environment.ProcessId, 4242, null), Assert.Single(TabClients.GetRunning(_tabs)));

        File.WriteAllText(TabFile(".txt"), "Hero");
        Assert.Equal("Hero", Assert.Single(TabClients.GetRunning(_tabs)).Username);

        TabClients.ReportLoggedOut(Environment.ProcessId, _tabs);
        Assert.Null(Assert.Single(TabClients.GetRunning(_tabs)).Username);
        Assert.Contains("\"LoggedIn\":false", File.ReadAllText(TabFile(".location.json")));

        TabClients.Unregister(Environment.ProcessId, _tabs);
        Assert.Empty(TabClients.GetRunning(_tabs));
    }

    [Fact]
    public void Files_of_clients_that_are_gone_are_ignored()
    {
        File.WriteAllText(Path.Combine(_tabs, "2147483646.client"), "1|Bonxie");
        File.WriteAllText(TabFile(".client"), "1|SomethingElse"); // the process id was used again
        File.WriteAllText(Path.Combine(_tabs, "notes.client"), "x");
        Assert.Empty(TabClients.GetRunning(_tabs));

        TabClients.Register(1, _tabs);
        File.SetLastWriteTimeUtc(TabFile(".client"), DateTime.UtcNow.AddDays(-30)); // from before this process started
        Assert.Empty(TabClients.GetRunning(_tabs));
    }

    [Fact]
    public void The_manager_counts_every_tab_and_not_the_window_around_them()
    {
        List<TabClient> clients = Enumerable.Range(1, 6).Select(i => new TabClient(100 + i, 10, i == 6 ? null : $"Hero{i}")).ToList();
        List<(int ProcessId, string Name)> listed = LauncherViewModel.ListInstances([(10, "Bonxie #10"), (20, "Bonxie #20")], clients);
        Assert.Equal(["Bonxie #20", "Hero1", "Hero2", "Hero3", "Hero4", "Hero5", "Bonxie #106"], listed.Select(entry => entry.Name));
        Assert.Equal([(10, "Bonxie #10")], LauncherViewModel.ListInstances([(10, "Bonxie #10")], []));
    }

    [Fact]
    public void The_manager_lists_a_client_it_did_not_start_and_leaves_it_running()
    {
        IDispatcherService dispatcher = Stub.Of<IDispatcherService>(s => s.Set("Invoke", args => { lock (_tabs) ((Action)args![0]!)(); return null; }));
        TabClients.Register(1);
        try
        {
            using (LauncherViewModel launcher = new(Stub.Of<ISettingsService>(), dispatcher))
            {
                bool Listed() { lock (_tabs) return launcher.RunningInstances.Any(info => info.ProcessId == Environment.ProcessId); }
                Assert.True(SpinWait.SpinUntil(Listed, 10000));
                Assert.Empty(launcher.SkuaProcesses);
                TabClients.Unregister(Environment.ProcessId);
                Assert.True(SpinWait.SpinUntil(() => !Listed(), 10000));
            }
        }
        finally
        {
            TabClients.Unregister(Environment.ProcessId);
        }
    }
}
