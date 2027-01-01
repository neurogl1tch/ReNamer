using System.Runtime.InteropServices;
using System.Text;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using InteropGenerator.Runtime;

namespace ReNamer;

internal sealed unsafe class UiTextHook : IDisposable
{
    private const int MaxBuffers = 8192;
    private const int MaxBufferBytes = 8 * 1024 * 1024;
    private const string CacheKey = "ReNamer.AtkTextNode.SetText.Utf8.v1";
    private static readonly string[] TargetAddons = ["_TargetInfo", "_TargetInfoMainTarget", "_FocusTargetInfo"];
    private readonly Dictionary<string, nint> buffers;
    private readonly Dictionary<string, nint> inputs = new(StringComparer.Ordinal);
    private readonly Hook<AtkTextNode.Delegates.SetText> hook;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly CompanyContext companyContext;
    private readonly IObjectTable objects;
    private readonly ITargetManager targets;
    private readonly IAddonLifecycle lifecycle;
    private readonly IGameGui gameGui;
    private readonly Dictionary<(nint Addon, uint Node), TargetLabel> targetLabels = [];
    private sealed record TargetLabel(nint Node, ulong TargetId, TextMask Mask, nint Original, nint Replacement);
    private TextMask? mask;
    internal SocialListMask? SocialLists { private get; set; }
    private bool reportedError;
    private bool reportedTargetError;
    private bool reportedLimit;

    public UiTextHook(IGameInteropProvider interop, IFramework framework, IPluginLog log,
        CompanyContext companyContext, IObjectTable objects, ITargetManager targets, IAddonLifecycle lifecycle, IGameGui gameGui)
    {
        this.framework = framework;
        this.log = log;
        this.companyContext = companyContext;
        this.objects = objects;
        this.targets = targets;
        this.lifecycle = lifecycle;
        this.gameGui = gameGui;

        // Игра хранит указатель после вызова SetText и после выгрузки плагина.
        // AppDomain удерживает ограниченный кэш между перезагрузками ReNamer.
        var domain = AppDomain.CurrentDomain;
        lock (domain)
        {
            buffers = domain.GetData(CacheKey) as Dictionary<string, nint> ?? new(StringComparer.Ordinal);
            domain.SetData(CacheKey, buffers);
        }

        hook = interop.HookFromAddress<AtkTextNode.Delegates.SetText>(
            (nint)AtkTextNode.MemberFunctionPointers.SetText, Detour);
        try
        {
            hook.Enable();
            lifecycle.RegisterListener(AddonEvent.PreDraw, TargetAddons, OnTargetDraw);
            lifecycle.RegisterListener(AddonEvent.PreFinalize, TargetAddons, OnTargetFinalize);
        }
        catch
        {
            hook.Dispose();
            throw;
        }
    }

    private static uint TargetNameNodeId(ReadOnlySpan<byte> addonName)
    {
        // Текстовые узлы имени в TargetInfo.uld, TargetInfoMainTarget.uld и FocusTargetInfo.uld.
        if (addonName.SequenceEqual("_TargetInfo"u8))
            return 16;
        if (addonName.SequenceEqual("_TargetInfoMainTarget"u8) || addonName.SequenceEqual("_FocusTargetInfo"u8))
            return 10;
        return 0;
    }

    private static uint TargetDetailsNodeId(ReadOnlySpan<byte> addonName)
    {
        if (addonName.SequenceEqual("_TargetInfo"u8))
            return 22;
        if (addonName.SequenceEqual("_TargetInfoMainTarget"u8))
            return 16;
        return 0;
    }

    private void OnTargetDraw(AddonEvent type, AddonArgs args)
    {
        try
        {
            RefreshTargetLabels((AtkUnitBase*)args.Addon.Address, args.AddonName);
        }
        catch (Exception exception)
        {
            if (!reportedTargetError)
            {
                reportedTargetError = true;
                log.Error(exception, "ReNamer: could not refresh the target name.");
            }
        }
    }

    private void RefreshTargetLabels(AtkUnitBase* addon, string addonName)
    {
        if (addon == null || !addon->IsReady)
            return;

        var current = mask is { Config.OtherUi: true } active ? active : null;
        var target = addonName == "_FocusTargetInfo" ? targets.FocusTarget : targets.Target ?? targets.SoftTarget;
        var combined = addonName == "_TargetInfo";
        RefreshTargetLabel(addon, combined ? 16u : 10u, target, current, tagOnly: false);
        if (addonName != "_FocusTargetInfo" && (current?.Companies.HasRules == true || targetLabels.Count != 0))
            RefreshTargetLabel(addon, combined ? 22u : 16u, target, current, tagOnly: true);
    }

    private void RefreshTargetLabel(AtkUnitBase* addon, uint nodeId,
        IGameObject? target, TextMask? current, bool tagOnly)
    {
        var key = ((nint)addon, nodeId);
        if ((current == null || tagOnly && !current.Companies.HasRules) && !targetLabels.ContainsKey(key))
            return;

        var node = addon->GetTextNodeById(nodeId);
        if (node == null)
            return;
        var owned = targetLabels.TryGetValue(key, out var saved) && saved.Node == (nint)node &&
            (nint)(byte*)node->OriginalTextPointer == saved.Replacement;
        var targetId = target?.GameObjectId ?? 0;
        if (owned && ReferenceEquals(saved!.Mask, current) && saved.TargetId == targetId)
            return;

        var input = owned ? MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)saved!.Original)
            : node->NodeText.AsSpan();
        if (current != null && target != null && input.Length is > 0 and <= 256)
        {
            var caption = SeString.Parse(input);
            SeString? replacement = null;
            if (target is IPlayerCharacter player && player.HomeWorld.IsValid)
            {
                var name = player.Name.TextValue;
                var home = player.HomeWorld.Value.Name.ExtractText();
                var alias = player.GameObjectId == current.ObjectId ? current.DisplayName :
                    current.FindPlayerAlias(name, home);
                var displayedWorld = player.CurrentWorld.IsValid && player.CurrentWorld.RowId != player.HomeWorld.RowId
                    ? player.CurrentWorld.Value.Name.ExtractText() : home;
                replacement = current.RewriteTargetLabel(caption, name, home, displayedWorld, alias,
                    player.CompanyTag.TextValue, tagOnly);
            }
            else if (!tagOnly && current.Config.MaskRetainerNames && RetainerMask.IsOwnRetainer(target))
            {
                replacement = TextMask.RewritePartyLabel(caption,
                    new PlayerAlias(target.Name.TextValue, "", RetainerMask.HiddenName), current);
            }
            else if (!tagOnly && PetOwner.GetAlias(target, objects, current) is { } owner)
            {
                replacement = TextMask.RewritePetOwner(caption, owner);
            }

            if (replacement != null)
            {
                var original = owned ? saved!.Original : CacheLabel(input.ToArray());
                var pointer = CacheLabel(replacement.Encode());
                if (original != 0 && pointer != 0)
                {
                    SetLabel(node, (CStringPointer)(byte*)pointer);
                    targetLabels[key] = new TargetLabel((nint)node, targetId, current, original, pointer);
                    return;
                }
            }
        }

        if (owned)
            SetLabel(node, (CStringPointer)(byte*)saved!.Original);
        targetLabels.Remove(key);
    }

    private void OnTargetFinalize(AddonEvent type, AddonArgs args)
    {
        var addon = args.Addon.Address;
        var combined = args.AddonName == "_TargetInfo";
        targetLabels.Remove((addon, combined ? 16u : 10u));
        if (args.AddonName != "_FocusTargetInfo")
            targetLabels.Remove((addon, combined ? 22u : 16u));
    }

    public void SetMask(TextMask? value)
    {
        inputs.Clear();
        mask = value;
    }

    private void Detour(AtkTextNode* node, CStringPointer text)
    {
        var current = mask;
        var replacement = (nint)0;
        if (current != null && (current.Config.Party || current.Config.OtherUi) &&
            node != null && (byte*)text != null && framework.IsInFrameworkUpdateThread)
        {
            try
            {
                var span = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)text);
                var matchPlayer = current.MightMatch(span);
                var formattedPlayer = current.Config.OtherUi && current.HasPlayerAliases &&
                    span.Length is >= 5 and <= 240 && span.Contains((byte)2);
                var matchCompany = current.Config.OtherUi && (current.Companies.MightMatch(span) ||
                    (current.Companies.HasPersonalRules && CompanyContext.IsInspectActive()));
                if ((matchPlayer || matchCompany || formattedPlayer) &&
                    IsInScope(node, current.Config, out var addon, out var addonName))
                {
                    if (matchCompany)
                        replacement = GetCompanyReplacement(span, addonName, current.Companies);
                    if (replacement == 0 && (matchPlayer || formattedPlayer) && SocialListMask.IsRosterAddon(addonName))
                        replacement = SocialLists?.RewriteSetText(addon, node, addonName, span, current) ?? 0;
                    if (replacement == 0 && (matchPlayer || formattedPlayer) && SocialLists is { } friendLists &&
                        SocialListMask.IsFriendBanner(addonName))
                        replacement = friendLists.RewriteBannerSetText(addon, node, span, current);
                    if (replacement == 0 && matchPlayer)
                    {
                        replacement = GetPetReplacement(span, addonName, current);
                        if (replacement == 0)
                            replacement = GetReplacement(span, current, SocialListMask.IsSocialAddon(addonName));
                    }
                }
            }
            catch (Exception exception)
            {
                if (!reportedError)
                {
                    reportedError = true;
                    log.Error(exception, "ReNamer: could not replace interface text.");
                }
            }
        }

        hook.Original(node, replacement == 0 ? text : (CStringPointer)(byte*)replacement);
    }

    private static bool IsInScope(AtkTextNode* node, Configuration config, out AtkUnitBase* addon,
        out ReadOnlySpan<byte> addonName)
    {
        addon = null;
        addonName = default;
        var manager = RaptureAtkUnitManager.Instance();
        if (manager == null)
            return false;

        addon = manager->GetAddonByNode((AtkResNode*)node);
        if (addon == null)
            return false;

        var name = addon->Name;
        var zero = name.IndexOf((byte)0);
        addonName = zero < 0 ? name : name[..zero];
        if (addonName.SequenceEqual("_PartyList"u8) || addonName.SequenceEqual("_NamePlate"u8) ||
            addonName.SequenceEqual("CharaCard"u8) || addonName.StartsWith("ChatLog"u8) ||
            addonName.StartsWith("ContextMenu"u8))
            return false;
        if (addonName.SequenceEqual("_DTR"u8) && ((AddonDtr*)addon)->WorldText == node)
            return false;
        if (node->NodeId != 0 &&
            (node->NodeId == TargetNameNodeId(addonName) || node->NodeId == TargetDetailsNodeId(addonName)))
            return false;

        for (var parent = ((AtkResNode*)node)->ParentNode; parent != null; parent = parent->ParentNode)
        {
            if ((int)parent->Type >= 1000 && parent->GetAsAtkComponentTextInput() != null)
                return false;
        }

        var party = addonName.StartsWith("_AllianceList"u8) ||
            addonName.SequenceEqual("PartyMemberList"u8);
        return party ? config.Party : config.OtherUi;
    }

    private nint GetCompanyReplacement(ReadOnlySpan<byte> text, ReadOnlySpan<byte> addonName, CompanyMasks companies)
    {
        CompanyInfo? source;
        string? displayTag;
        if (addonName.SequenceEqual("CharacterInspect"u8))
        {
            var inspected = companyContext.ReadInspect();
            source = inspected?.Company;
            displayTag = inspected is { } player
                ? companies.FindTagForPlayer(player.Company.Tag, player.PlayerName, player.Company.HomeWorld) : null;
        }
        else
        {
            // Окна компании не привязаны к конкретному участнику.
            source = null;
            if (addonName.SequenceEqual("FreeCompanyProfile"u8))
                source = companyContext.ReadProfile();
            else if (addonName.SequenceEqual("FreeCompany"u8))
                source = companyContext.ReadOwn();

            displayTag = source == null ? null : companies.Find(source.HomeWorld, source.Tag)?.DisplayTag;
        }
        if (source == null || string.IsNullOrEmpty(displayTag))
            return 0;

        var bytes = CompanyMasks.Rewrite(text, source.Tag, displayTag, source.Name);
        return bytes == null ? 0 : GetPersistentPointer(bytes);
    }

    private nint GetPetReplacement(ReadOnlySpan<byte> text, ReadOnlySpan<byte> addonName, TextMask current)
    {
        var pet = addonName.SequenceEqual("_TargetCursor"u8) || addonName.SequenceEqual("_Tooltip"u8) ||
            addonName.SequenceEqual("Tooltip"u8) ? targets.MouseOverTarget :
            addonName.StartsWith("_TargetInfo"u8) ? targets.Target : null;
        if (PetOwner.GetAlias(pet, objects, current) is not { } owner)
            return 0;

        // Подпись зависит от владельца, поэтому общий кэш исходных строк здесь не используется.
        byte[]? bytes;
        if (text.Contains((byte)2))
            bytes = TextMask.RewritePetOwner(SeString.Parse(text), owner)?.Encode();
        else
            bytes = TextMask.RewritePetOwner(Encoding.UTF8.GetString(text), owner) is { } value
                ? Encoding.UTF8.GetBytes(value) : null;
        return bytes == null ? 0 : GetPersistentPointer(bytes);
    }

    private nint GetReplacement(ReadOnlySpan<byte> span, TextMask current, bool worldOnly)
    {
        var formatted = span.Contains((byte)2);
        var key = formatted ? Convert.ToBase64String(span) : Encoding.UTF8.GetString(span);
        // Different scopes and encodings must not share a cached replacement.
        var cacheKey = (worldOnly ? "W" : "A") + (formatted ? "F" : "T") + key;
        if (inputs.TryGetValue(cacheKey, out var cached))
            return cached;

        byte[]? bytes;
        if (formatted)
        {
            var parsed = SeString.Parse(span);
            bytes = (worldOnly ? current.RewriteSocialWorldField(parsed) : current.Rewrite(parsed, chat: false))?.Encode();
        }
        else
        {
            var value = worldOnly ? current.RewriteSocialWorldField(key) : current.RewritePlain(key);
            bytes = value == null ? null : Encoding.UTF8.GetBytes(value);
        }

        var pointer = bytes == null ? 0 : GetPersistentPointer(bytes);
        if (inputs.Count >= 512)
            inputs.Clear();
        if (key.Length <= 4096)
            inputs[cacheKey] = pointer;
        return pointer;
    }

    private nint GetPersistentPointer(byte[] bytes)
    {
        var key = Convert.ToBase64String(bytes);
        lock (buffers)
        {
            if (buffers.TryGetValue(key, out var pointer))
                return pointer;

            var domain = AppDomain.CurrentDomain;
            var usedBytes = (int?)domain.GetData(CacheKey + ".Bytes") ?? 0;
            if (buffers.Count >= MaxBuffers || bytes.Length >= MaxBufferBytes - usedBytes)
            {
                if (!reportedLimit)
                {
                    reportedLimit = true;
                    log.Warning("ReNamer's text cache is full. Restart the game to apply new aliases.");
                }
                return 0;
            }

            var buffer = (byte*)NativeMemory.Alloc((nuint)bytes.Length + 1);
            bytes.CopyTo(new Span<byte>(buffer, bytes.Length));
            buffer[bytes.Length] = 0;
            buffers.Add(key, (nint)buffer);
            domain.SetData(CacheKey + ".Bytes", usedBytes + bytes.Length + 1);
            return (nint)buffer;
        }
    }

    internal nint CacheLabel(byte[] bytes) => GetPersistentPointer(bytes);

    internal void SetLabel(AtkTextNode* node, CStringPointer text) => hook.Original(node, text);

    public void Dispose()
    {
        lifecycle.UnregisterListener(AddonEvent.PreDraw, TargetAddons, OnTargetDraw);
        lifecycle.UnregisterListener(AddonEvent.PreFinalize, TargetAddons, OnTargetFinalize);
        SetMask(null);
        foreach (var name in TargetAddons)
            RefreshTargetLabels(gameGui.GetAddonByName<AtkUnitBase>(name), name);
        targetLabels.Clear();
        hook.Disable();
        hook.Dispose();
    }
}
