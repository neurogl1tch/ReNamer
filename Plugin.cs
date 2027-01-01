using Dalamud.Game.Chat;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.Command;
using Dalamud.Game.Gui.NamePlate;
using Dalamud.Game.Text;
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
    [PluginService] private static IPlayerState PlayerState { get; set; } = null!;
    [PluginService] private static IChatGui Chat { get; set; } = null!;
    [PluginService] private static IToastGui Toast { get; set; } = null!;
    [PluginService] private static ISeStringEvaluator SeEvaluator { get; set; } = null!;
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
    private readonly DtrWorldMask? dtrWorldMask;
    private readonly RetainerMask? retainerMask;
    private readonly CharacterDetailsMask characterDetailsMask;
    private readonly CompanyContext companyContext;
    private volatile TextMask? mask;
    private ulong maskContentId;
    private volatile Configuration config = new();
    private volatile bool disposed;

    internal Configuration Config => config;
    internal bool UiHookAvailable => uiHook != null;
    internal CompanyInfo? GetOwnCompany() => companyContext.ReadOwn();
    internal CompanyInfo? GetOpenCompanyProfile() => companyContext.ReadProfile();
    internal CompanyInfo? GetTargetCompany() => Targets.Target is IPlayerCharacter target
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
        config = config with
        {
            CompanyAliases = (config.CompanyAliases ?? []).OfType<CompanyAlias>().Where(CompanyMasks.IsValid).ToArray(),
            PlayerCompanyAliases = (config.PlayerCompanyAliases ?? []).OfType<PlayerCompanyAlias>()
                .Where(CompanyMasks.IsValid).ToArray(),
        };
        companyContext = new CompanyContext(Objects, Data);
        characterDetailsMask = new CharacterDetailsMask(Addons, GameGui, Data, Log);
        configWindow = new ConfigWindow(this);
        windows.AddWindow(configWindow);

        try
        {
            uiHook = new UiTextHook(Interop, Framework, Log, companyContext, Objects, Targets, Addons, GameGui);
            partyListMask = new PartyListMask(Addons, GameGui, Objects, Party, Data, SeEvaluator, ClientState, Chat, Toast, Log, uiHook);
            socialListMask = new SocialListMask(Addons, GameGui, Data, Objects, PlayerState, Log, uiHook, Toast, SeEvaluator,
                ClientState, Chat, companyContext);
            uiHook.SocialLists = socialListMask;
            dtrWorldMask = new DtrWorldMask(Addons, GameGui, Chat, Toast, SeEvaluator, uiHook);
            retainerMask = new RetainerMask(Addons, GameGui, Targets, uiHook);
            retainerMask.Register();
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
        var previous = mask;
        if (!current.Enabled)
        {
            if (previous != null)
                SetMask(null);
            else
                dtrWorldMask?.SetMask(null);
            maskContentId = 0;
            return;
        }

        var loggedIn = ClientState.IsLoggedIn;
        var player = loggedIn ? Objects.LocalPlayer : null;
        var stateLoaded = PlayerState.IsLoaded;
        var contentId = stateLoaded ? PlayerState.ContentId : 0;
        var sameCharacter = contentId == 0 || maskContentId == 0 || contentId == maskContentId;
        var home = stateLoaded ? PlayerState.HomeWorld : player?.HomeWorld;
        var activeWorld = stateLoaded ? PlayerState.CurrentWorld : player?.CurrentWorld;
        var objectId = player?.GameObjectId ?? 0;
        if (!loggedIn && !stateLoaded)
        {
            // The HUD may still draw while the game hands off to the destination world.
            if (previous != null)
                SetMask(null, retainWorldHud: current.OtherUi);
            else if (!current.OtherUi)
                dtrWorldMask?.SetMask(null);
            maskContentId = 0;
            return;
        }

        var homeId = home is { IsValid: true } homeRow ? homeRow.RowId : (sameCharacter ? previous?.WorldId ?? 0 : 0);
        var visitedId = activeWorld is { IsValid: true } destination
            ? (destination.RowId == homeId ? 0 : destination.RowId)
            : (sameCharacter ? previous?.VisitedWorldId ?? 0 : 0);
        if (previous != null && sameCharacter && previous.ObjectId == objectId && previous.VisitedWorldId == visitedId &&
            (home is not { IsValid: true } || previous.WorldId == home.Value.RowId) &&
            ReferenceEquals(previous.Config, current))
        {
            if (contentId != 0)
                maskContentId = contentId;
            return;
        }

        var name = stateLoaded ? PlayerState.CharacterName : player?.Name.TextValue;
        var visitedName = visitedId == 0 ? "" : activeWorld is { IsValid: true } visited
            ? visited.Value.Name.ExtractText() : previous?.VisitedWorld ?? "";
        if (contentId != 0)
            maskContentId = contentId;

        if (!string.IsNullOrEmpty(name) && home is { IsValid: true } world)
            SetMask(new TextMask(name, world.Value.Name.ExtractText(), world.RowId, objectId, current, visitedName, visitedId));
        else if (previous != null && sameCharacter)
            SetMask(new TextMask(previous.Name, previous.World, previous.WorldId, objectId, current, visitedName, visitedId));
        else if (previous != null || !sameCharacter)
            SetMask(null);
    }

    private void SetMask(TextMask? value, bool retainWorldHud = false)
    {
        mask = value;
        uiHook?.SetMask(value);
        partyListMask?.SetMask(value);
        socialListMask?.SetMask(value);
        retainerMask?.SetMask(value);
        if (!retainWorldHud)
            dtrWorldMask?.SetMask(value);
        characterDetailsMask.SetFields(value?.Config.HiddenCharacterDetails ?? CharacterDetails.None);
        NamePlates.RequestRedraw();
    }

    private void OnNamePlateUpdate(INamePlateUpdateContext context, IReadOnlyList<INamePlateUpdateHandler> handlers)
    {
        var current = mask;
        if (current == null || !current.Config.NamePlate)
            return;

        foreach (var handler in handlers)
        {
            if (current.Config.MaskRetainerNames && RetainerMask.IsOwnRetainer(handler.GameObject))
            {
                handler.Name = new SeStringBuilder().AddText(RetainerMask.HiddenName).Build();
                continue;
            }
            if (current.ObjectId != 0 && handler.GameObjectId == current.ObjectId)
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
        var notice = (XivChatType)message.LogKind is XivChatType.SystemMessage or XivChatType.Notice
            ? socialListMask?.RewriteFriendNotice(message.Message, current, maskWorld: false) ??
                partyListMask?.RewritePartyNotice(message.Message, current) : null;
        var body = current.Rewrite(notice ?? message.Message, chat: true) ?? notice;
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
                characterDetailsMask.Dispose();
            }
            finally
            {
                try
                {
                    try
                    {
                        try
                        {
                            dtrWorldMask?.Dispose();
                        }
                        finally
                        {
                            try
                            {
                                retainerMask?.Dispose();
                            }
                            finally
                            {
                                socialListMask?.Dispose();
                            }
                        }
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
            }
            NamePlates.RequestRedraw();
        }
        finally
        {
            SaveConfig();
        }
    }
}
