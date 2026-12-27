using Dalamud.Game.Chat;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.Command;
using Dalamud.Game.Gui.NamePlate;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace ReNamer;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] private static IDalamudPluginInterface PluginInterface { get; set; } = null!;
    [PluginService] private static IClientState ClientState { get; set; } = null!;
    [PluginService] private static IObjectTable Objects { get; set; } = null!;
    [PluginService] private static IChatGui Chat { get; set; } = null!;
    [PluginService] private static INamePlateGui NamePlates { get; set; } = null!;
    [PluginService] private static ICommandManager Commands { get; set; } = null!;
    [PluginService] private static IPluginLog Log { get; set; } = null!;
    [PluginService] private static IFramework Framework { get; set; } = null!;
    [PluginService] private static IGameInteropProvider Interop { get; set; } = null!;
    [PluginService] private static ITargetManager Targets { get; set; } = null!;
    [PluginService] private static IDataManager Data { get; set; } = null!;
    [PluginService] private static IAddonLifecycle Addons { get; set; } = null!;
    [PluginService] private static IGameGui GameGui { get; set; } = null!;
    [PluginService] private static IPartyList Party { get; set; } = null!;

    private static readonly string[] CommandNames = ["/renamer", "/namemask", "/nm"];
    private readonly Dictionary<string, CommandInfo> registeredCommands = new(StringComparer.Ordinal);
    private readonly WindowSystem windows = new("ReNamer");
    private readonly ConfigWindow configWindow;
    private readonly UiTextHook? uiHook;
    private readonly PartyListMask? partyListMask;
    private readonly SocialListMask? socialListMask;
    private readonly CompanyContext companyContext;
    private volatile TextMask? mask;
    private volatile Configuration config = new();
    private volatile bool disposed;

    internal Configuration Config => config;
    internal bool UiHookAvailable => uiHook != null;
    internal CompanyAlias? GetOwnCompany() => companyContext.ReadOwn();
    internal CompanyAlias? GetOpenCompanyProfile() => companyContext.ReadProfile();
    internal CompanyAlias? GetTargetCompany() => Targets.Target is IPlayerCharacter target
        ? CompanyContext.ReadCharacter(target) : null;

    internal PlayerAlias? GetLocalAliasTarget()
    {
        var player = Objects.LocalPlayer;
        if (player == null || !player.HomeWorld.IsValid)
            return null;

        return new PlayerAlias(player.Name.TextValue, player.HomeWorld.Value.Name.ExtractText(), "");
    }

    internal PlayerAlias? GetTargetForAlias()
    {
        if (Targets.Target is not IPlayerCharacter target ||
            target.GameObjectId == Objects.LocalPlayer?.GameObjectId || !target.HomeWorld.IsValid)
            return null;

        return new PlayerAlias(target.Name.TextValue, target.HomeWorld.Value.Name.ExtractText(), "");
    }

    public Plugin()
    {
        config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        companyContext = new CompanyContext(Objects, Data);
        configWindow = new ConfigWindow(this);
        windows.AddWindow(configWindow);

        try
        {
            uiHook = new UiTextHook(Interop, Framework, Log, companyContext, Objects, Targets);
            partyListMask = new PartyListMask(Addons, GameGui, Objects, Party, Log, uiHook);
            socialListMask = new SocialListMask(Addons, GameGui, Data, Objects, Log, uiHook);
        }
        catch (Exception exception)
        {
            Log.Error(exception, "ReNamer: the AtkTextNode.SetText hook is unavailable.");
        }

        foreach (var command in CommandNames)
        {
            var info = new CommandInfo((_, _) => OpenSettings())
            {
                HelpMessage = SettingsHelp(config.Language),
                ShowInHelp = command == "/renamer",
            };
            if (Commands.AddHandler(command, info))
                registeredCommands.Add(command, info);
            else
                Log.Warning($"ReNamer: the {command} command is already registered.");
        }

        PluginInterface.UiBuilder.Draw += windows.Draw;
        PluginInterface.UiBuilder.OpenMainUi += OpenSettings;
        PluginInterface.UiBuilder.OpenConfigUi += OpenSettings;
        Framework.Update += Synchronize;
        NamePlates.OnNamePlateUpdate += OnNamePlateUpdate;
        Chat.ChatMessage += OnChatMessage;
    }

    internal void Apply(Configuration value)
    {
        var languageChanged = value.Language != config.Language;
        config = value;
        if (languageChanged)
        {
            foreach (var command in registeredCommands.Values)
                command.HelpMessage = SettingsHelp(value.Language);
        }
        SaveConfig();
    }

    private static string SettingsHelp(UiLanguage language) => language == UiLanguage.Russian
        ? "Открыть настройки ReNamer."
        : "Open ReNamer settings.";

    private void Synchronize(IFramework framework)
    {
        if (disposed)
            return;

        var current = config;
        // В API 15 LocalPlayer находится в IObjectTable.
        var player = current.Enabled && ClientState.IsLoggedIn ? Objects.LocalPlayer : null;
        var previous = mask;
        if (player == null)
        {
            if (previous != null)
                SetMask(null);
            return;
        }

        var world = player.HomeWorld;
        if (previous != null && previous.ObjectId == player.GameObjectId &&
            previous.WorldId == world.RowId && ReferenceEquals(previous.Config, current))
            return;

        var name = player.Name.TextValue;
        var worldName = world.IsValid ? world.Value.Name.ExtractText() : "";
        var next = string.IsNullOrEmpty(name) ? null :
            new TextMask(name, worldName, world.RowId, player.GameObjectId, current);
        SetMask(next);
    }

    private void SetMask(TextMask? value)
    {
        mask = value;
        uiHook?.SetMask(value);
        partyListMask?.SetMask(value);
        socialListMask?.SetMask(value);
        NamePlates.RequestRedraw();
    }

    private void OnNamePlateUpdate(INamePlateUpdateContext context, IReadOnlyList<INamePlateUpdateHandler> handlers)
    {
        var current = mask;
        if (current == null || !current.Config.NamePlate)
            return;

        foreach (var handler in handlers)
        {
            if (handler.GameObjectId == current.ObjectId)
                handler.Name = new SeStringBuilder().AddText(current.DisplayName).Build();
            else if (current.HasPlayerAliases && handler.PlayerCharacter is { } player &&
                current.HasPlayerAlias(player.Name.TextValue) && player.HomeWorld.IsValid &&
                current.FindPlayerAlias(player.Name.TextValue, player.HomeWorld.Value.Name.ExtractText()) is { } alias)
                handler.Name = new SeStringBuilder().AddText(alias).Build();

            if (PetOwner.GetAlias(handler.GameObject, Objects, current) is { } owner)
            {
                if (TextMask.RewritePetOwner(handler.Name, owner) is { } petName)
                    handler.Name = petName;
                if (TextMask.RewritePetOwner(handler.Title, owner) is { } petTitle)
                    handler.Title = petTitle;
            }

            if (current.Companies.HasRules && handler.PlayerCharacter is { } member &&
                handler.InfoView.FreeCompanyTag.TextValue is { Length: > 0 } tag &&
                (current.Companies.HasPersonalRules || current.Companies.HasTag(tag)) && member.HomeWorld.IsValid &&
                current.Companies.FindTagForPlayer(tag, member.Name.TextValue,
                    member.HomeWorld.Value.Name.ExtractText()) is { Length: > 0 } displayTag)
                handler.FreeCompanyTagParts.Text = new SeStringBuilder().AddText(displayTag).Build();
        }
    }

    private void OnChatMessage(IHandleableChatMessage message)
    {
        var current = mask;
        if (current == null || !current.Config.Chat || message.IsHandled)
            return;

        var sender = current.Rewrite(message.Sender, chat: true);
        var body = current.Rewrite(message.Message, chat: true);
        if (sender != null)
            message.Sender = sender;
        if (body != null)
            message.Message = body;
    }

    private void OpenSettings() => configWindow.IsOpen = true;

    private void SaveConfig()
    {
        try
        {
            PluginInterface.SavePluginConfig(config);
        }
        catch (Exception exception)
        {
            Log.Error(exception, "ReNamer: could not save the configuration.");
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        PluginInterface.UiBuilder.Draw -= windows.Draw;
        PluginInterface.UiBuilder.OpenMainUi -= OpenSettings;
        PluginInterface.UiBuilder.OpenConfigUi -= OpenSettings;
        Framework.Update -= Synchronize;
        NamePlates.OnNamePlateUpdate -= OnNamePlateUpdate;
        Chat.ChatMessage -= OnChatMessage;
        foreach (var command in registeredCommands.Keys)
            Commands.RemoveHandler(command);
        windows.RemoveAllWindows();
        mask = null;
        try
        {
            try
            {
                try
                {
                    socialListMask?.Dispose();
                }
                finally
                {
                    partyListMask?.Dispose();
                }
            }
            finally
            {
                uiHook?.Dispose();
            }
            NamePlates.RequestRedraw();
        }
        finally
        {
            SaveConfig();
        }
    }
}
