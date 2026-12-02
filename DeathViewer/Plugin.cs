using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using DeathViewer.Capture;
using DeathViewer.Game;
using DeathViewer.UI;

namespace DeathViewer;

public sealed class Plugin : IDalamudPlugin {
    public Configuration Config { get; }

    internal CombatEventCapture CombatCapture { get; }
    internal CaptureEngine Engine { get; }
    internal DeathNotifier Notifier { get; }

    internal ConfigWindow ConfigWindow { get; }
    internal ReplayWindow ReplayWindow { get; }
    internal RecordingsWindow RecordingsWindow { get; }
    internal ToggleBar ToggleBar { get; }

    private readonly WindowSystem windowSystem = new("DeathViewer");

    public Plugin(IDalamudPluginInterface pluginInterface) {
        Service.Initialize(pluginInterface);

        Config = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        Notifier = new DeathNotifier(this);
        Notifier.Initialize();

        CombatCapture = new CombatEventCapture(this);
        CombatCapture.DeathDetected += Notifier.OnDeath;

        Engine = new CaptureEngine(this);

        ConfigWindow = new ConfigWindow(this);
        ReplayWindow = new ReplayWindow(this);
        RecordingsWindow = new RecordingsWindow(this);
        ToggleBar = new ToggleBar(this);
        windowSystem.AddWindow(ConfigWindow);
        windowSystem.AddWindow(ReplayWindow);
        windowSystem.AddWindow(RecordingsWindow);

        Service.CommandManager.AddHandler("/deathviewer", new CommandInfo(OnCommand) {
            HelpMessage = "Open DeathViewer settings. Subcommands: replay (last death), recordings, record on|off",
        });
        Service.CommandManager.AddHandler("/dv", new CommandInfo(OnCommand) {
            HelpMessage = "Alias for /deathviewer",
        });

        Service.PluginInterface.UiBuilder.Draw += windowSystem.Draw;
        Service.PluginInterface.UiBuilder.Draw += ToggleBar.Draw;
        Service.PluginInterface.UiBuilder.OpenConfigUi += ConfigWindow.Toggle;
        Service.PluginInterface.UiBuilder.OpenMainUi += ConfigWindow.Toggle;

        Service.ClientState.Login += OnLogin;
        Service.Framework.Update += OnFrameworkUpdate;
    }

    private void OnLogin() {
        if (Config.RecordingEnabled)
            _ = Engine.StartAsync();
    }

    private DateTime lastJanitorRun = DateTime.MinValue;

    private void OnFrameworkUpdate(IFramework framework) {
        if ((DateTime.UtcNow - lastJanitorRun).TotalSeconds < 2)
            return;
        lastJanitorRun = DateTime.UtcNow;
        Engine.Janitor();
        CombatCapture.Cleanup(TimeSpan.FromSeconds(Math.Max(30, Config.BufferSeconds) + 10));
    }

    private void OnCommand(string command, string arguments) {
        switch (arguments.Trim().ToLowerInvariant()) {
            case "replay":
                lock (Notifier.Deaths) {
                    if (Notifier.Deaths.Count > 0)
                        ReplayWindow.ShowDeath(Notifier.Deaths[0]);
                }

                break;
            case "recordings":
                RecordingsWindow.Toggle();
                break;
            case "record on":
                Config.RecordingEnabled = true;
                Config.Save();
                _ = Engine.StartAsync();
                break;
            case "record off":
                Config.RecordingEnabled = false;
                Config.Save();
                Engine.Stop();
                break;
            default:
                ConfigWindow.Toggle();
                break;
        }
    }

    public void Dispose() {
        Service.Framework.Update -= OnFrameworkUpdate;
        Service.ClientState.Login -= OnLogin;
        Service.PluginInterface.UiBuilder.Draw -= windowSystem.Draw;
        Service.PluginInterface.UiBuilder.Draw -= ToggleBar.Draw;
        Service.PluginInterface.UiBuilder.OpenConfigUi -= ConfigWindow.Toggle;
        Service.PluginInterface.UiBuilder.OpenMainUi -= ConfigWindow.Toggle;
        Service.CommandManager.RemoveHandler("/deathviewer");
        Service.CommandManager.RemoveHandler("/dv");
        windowSystem.RemoveAllWindows();
        CombatCapture.DeathDetected -= Notifier.OnDeath;
        CombatCapture.Dispose();
        Notifier.Dispose();
        Engine.Dispose();
    }
}
