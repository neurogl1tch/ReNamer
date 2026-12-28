using System.Runtime.InteropServices;
using System.Diagnostics;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Chat;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.Gui.Toast;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Group;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Arrays;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Component.GUI;
using InteropGenerator.Runtime;
using Lumina.Excel.Sheets;

namespace ReNamer;

internal sealed unsafe class PartyListMask : IDisposable
{
    private static readonly string[] AddonNames = ["_PartyList", "_AllianceList1", "_AllianceList2", "PartyMemberList", "SelectYesno"];
    private static readonly uint[] InviteTextIds = [120, 121];
    private const uint PromoteTextId = 173;
    private const uint InviteNoticeId = 3;
    private static readonly uint[] PartyNoticeIds = [InviteNoticeId, 64, 65, 66];
    private readonly IAddonLifecycle lifecycle;
    private readonly IGameGui gameGui;
    private readonly IObjectTable objects;
    private readonly IPartyList party;
    private readonly IDataManager data;
    private readonly ISeStringEvaluator evaluator;
    private readonly IClientState clientState;
    private readonly IChatGui chat;
    private readonly IToastGui toast;
    private readonly IPluginLog log;
    private readonly UiTextHook text;
    private readonly Dictionary<nint, Row> rows = [];
    private readonly Dictionary<uint, string> worlds = [];
    private readonly Dictionary<uint, (long Until, List<Member> Members)> partyEvents = [];
    private PlayerMessageTemplate[]? inviteTemplates;
    private PlayerMessageTemplate? promoteTemplate;
    private Dictionary<uint, PlayerMessageTemplate>? partyTemplates;
    private TextMask? mask;
    private bool reportedError;

    private sealed record Row(nint Addon, TextMask Mask, nint Original, nint Replacement, uint EntityId);
    private readonly record struct Member(ulong ContentId, uint EntityId, string Name, string Home, string? Current = null);

    public PartyListMask(IAddonLifecycle lifecycle, IGameGui gameGui, IObjectTable objects, IPartyList party,
        IDataManager data, ISeStringEvaluator evaluator, IClientState clientState, IChatGui chat, IToastGui toast,
        IPluginLog log, UiTextHook text)
    {
        this.lifecycle = lifecycle;
        this.gameGui = gameGui;
        this.objects = objects;
        this.party = party;
        this.data = data;
        this.evaluator = evaluator;
        this.clientState = clientState;
        this.chat = chat;
        this.toast = toast;
        this.log = log;
        this.text = text;
        lifecycle.RegisterListener(AddonEvent.PreDraw, AddonNames, OnDraw);
        lifecycle.RegisterListener(AddonEvent.PreFinalize, AddonNames, OnFinalize);
        chat.LogMessage += OnPartyLog;
        toast.Toast += OnToast;
    }

    public void SetMask(TextMask? value)
    {
        mask = value is { Config.Party: true } ? value : null;
        if (value == null)
            partyEvents.Clear();
    }

    private void OnPartyLog(ILogMessage message)
    {
        if (!PartyNoticeIds.Contains(message.LogMessageId))
            return;

        var members = new List<Member>(2);
        Add(message.SourceEntity);
        Add(message.TargetEntity);
        partyEvents[message.LogMessageId] = (Stopwatch.GetTimestamp() + Stopwatch.Frequency * 3, members);

        void Add(ILogMessageEntity? actor)
        {
            if (actor?.IsPlayer != true || actor.Name.IsEmpty)
                return;
            var home = WorldName(actor.HomeWorldId);
            if (home.Length == 0)
                return;
            var name = actor.Name.ExtractText();
            if (!members.Exists(member => member.Name == name && member.Home == home))
                members.Add(new Member(0, 0, name, home));
        }
    }

    private void OnToast(ref SeString message, ref ToastOptions options, ref bool isHandled)
    {
        if (!isHandled && mask is { } current && RewritePartyNotice(message, current) is { } replacement)
            message = replacement;
    }

    internal SeString? RewritePartyNotice(SeString caption, TextMask current)
    {
        if (!current.HasPlayerAliases)
            return null;

        var label = TextMask.SocialText(caption);
        if (label.Length == 0)
            return null;

        partyTemplates ??= ReadPartyTemplates();
        foreach (var (id, template) in partyTemplates)
        {
            if (template.FindPlayer(label) is not { } slot)
                continue;
            var playerLabel = label.Substring(slot.Start, slot.Length);
            Member? participant = null;
            if (id == InviteNoticeId && ReadInviter() is { } inviter && Match(playerLabel, inviter) != null)
                participant = inviter;
            if (participant == null && partyEvents.TryGetValue(id, out var pending) && Stopwatch.GetTimestamp() <= pending.Until)
                participant = Resolve(playerLabel, pending.Members, 0);
            if (id != InviteNoticeId)
                participant ??= Resolve(playerLabel, ReadRoster(), 0);
            if (participant is { } member && current.FindPlayerAlias(member.Name, member.Home) is { } alias &&
                TextMask.FindPartyName(playerLabel, member.Name, Match(playerLabel, member) ?? member.Home) is { } range)
                return TextMask.ReplaceSocialName(caption, slot.Start + range.Start, slot.Start + range.End, alias);
        }

        return null;
    }

    private Dictionary<uint, PlayerMessageTemplate> ReadPartyTemplates()
    {
        var templates = new Dictionary<uint, PlayerMessageTemplate>();
        var sheet = data.GetExcelSheet<LogMessage>(clientState.ClientLanguage);
        foreach (var id in PartyNoticeIds)
        {
            if (!sheet.TryGetRow(id, out var row))
                continue;

            // In these LogMessage rows the first macro formats the named player.
            if (PlayerMessageTemplate.CreateFromFirstPlayerMacro(row.Text) is { } template)
                templates.Add(id, template);
        }
        return templates;
    }

    private void OnDraw(AddonEvent type, AddonArgs args)
    {
        try
        {
            Refresh((AtkUnitBase*)args.Addon.Address, args.AddonName);
        }
        catch (Exception exception)
        {
            if (reportedError)
                return;
            reportedError = true;
            log.Error(exception, "ReNamer: could not refresh party, alliance or invitation names.");
        }
    }

    private void Refresh(AtkUnitBase* addon, string name)
    {
        if (addon == null || !addon->IsReady || (mask == null && rows.Count == 0))
            return;

        if (name == "SelectYesno")
        {
            RefreshPartyDialog((AddonSelectYesno*)addon);
            return;
        }

        var roster = mask == null ? [] : ReadRoster();
        if (name == "_PartyList")
            RefreshParty((AddonPartyList*)addon, roster);
        else if (name == "PartyMemberList")
            RefreshMemberWindow(addon, &addon->UldManager, roster, depth: 0);
        else
            RefreshAlliance((AddonAllianceListX*)addon, roster);
    }

    private void RefreshParty(AddonPartyList* addon, List<Member> roster)
    {
        var strings = PartyListStringArray.Instance();
        var numbers = PartyListNumberArray.Instance();
        for (var index = 0; index < addon->PartyMembers.Length; index++)
        {
            var node = addon->PartyMembers[index].Name;
            if (node == null)
                continue;
            var count = numbers == null ? addon->MemberCount : numbers->PartyListCount;
            if (index >= count)
            {
                Restore((AtkUnitBase*)addon, node);
                continue;
            }

            var entityId = numbers == null ? 0u : numbers->PartyMembers[index].EntityId;
            var original = strings == null ? null : (byte*)strings->Members[index].Name;
            RefreshName((AtkUnitBase*)addon, node, roster, entityId, original);
        }
    }

    private void RefreshAlliance(AddonAllianceListX* addon, List<Member> roster)
    {
        var strings = AllianceListStringArray.Instance();
        var numbers = AllianceListNumberArray.Instance();
        var groupIndex = addon->AllianceListIndex;
        var hasNumbers = numbers != null && groupIndex < numbers->Groups.Length;
        var memberCount = hasNumbers ? numbers->Groups[groupIndex].MemberCount : 0;
        var count = Math.Clamp(Math.Max(addon->SlotsFilled, memberCount), 0, addon->AllianceMembers.Length);
        for (var index = 0; index < addon->AllianceMembers.Length; index++)
        {
            var component = addon->AllianceMembers[index].ComponentBase;
            if (component == null)
                continue;

            var entityId = hasNumbers && index < numbers->Groups[groupIndex].MemberCount
                ? numbers->Groups[groupIndex].Members[index].EntityId : 0u;
            var rawName = strings != null && groupIndex < strings->Groups.Length
                ? (byte*)strings->Groups[groupIndex].MemberNames[index] : null;
            foreach (var pointer in component->UldManager.Nodes)
            {
                var node = pointer.Value;
                if (node == null || node->Type != NodeType.Text)
                    continue;
                if (index >= count)
                    Restore((AtkUnitBase*)addon, (AtkTextNode*)node);
                else
                    RefreshName((AtkUnitBase*)addon, (AtkTextNode*)node, roster, entityId, expected: rawName);
            }
        }
    }

    private void RefreshMemberWindow(AtkUnitBase* addon, AtkUldManager* manager, List<Member> roster, int depth)
    {
        foreach (var pointer in manager->Nodes)
        {
            var node = pointer.Value;
            if (node == null)
                continue;
            if (node->Type == NodeType.Text)
                RefreshName(addon, (AtkTextNode*)node, roster);
            else if (depth < 3 && (int)node->Type >= 1000 && node->GetComponent() is var component && component != null &&
                component->GetComponentType() is not (ComponentType.TextInput or ComponentType.NumericInput))
            {
                RefreshMemberWindow(addon, &component->UldManager, roster, depth + 1);
                var list = node->GetAsAtkComponentList();
                if (list == null)
                    continue;

                var first = Math.Max(0, list->FirstVisibleItemIndex);
                var end = Math.Min(list->GetItemCount(), first + Math.Max(0, (int)list->VisibleRowCount) + 1);
                for (var index = first; index < end; index++)
                {
                    var renderer = list->GetItemRenderer(index);
                    if (renderer != null)
                        RefreshMemberWindow(addon, &renderer->UldManager, roster, depth + 1);
                }
            }
        }
    }

    private void RefreshName(AtkUnitBase* addon, AtkTextNode* node, List<Member> roster, uint entityId = 0,
        byte* original = null, byte* expected = null)
    {
        var current = mask;
        var saved = OwnedRow(addon, node);
        if (current == null)
        {
            if (saved != null)
                Restore(addon, node);
            return;
        }

        if ((node->NodeFlags & NodeFlags.Visible) == 0)
            return;

        var input = original != null ? MemoryMarshal.CreateReadOnlySpanFromNullTerminated(original) :
            saved != null ? MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)saved.Original) : node->NodeText.AsSpan();
        if (input.Length is 0 or > 256)
            return;

        if (saved != null && HasEntity(entityId) && saved.EntityId == entityId && ReferenceEquals(saved.Mask, current) &&
            (original == null || input.SequenceEqual(MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)saved.Original))))
            return;

        var caption = SeString.Parse(input);
        var label = TextMask.SocialText(caption);
        Member? member = null;
        if (expected != null && *expected != 0)
        {
            var expectedLabel = TextMask.SocialText(SeString.Parse(expected));
            member = Resolve(expectedLabel, roster, entityId);
            if (member is { } expectedMember && Match(label, expectedMember) == null)
            {
                if (saved != null)
                    Restore(addon, node);
                return;
            }
        }

        member ??= Resolve(label, roster, entityId);
        PlayerAlias? rule = null;
        if (member is { } player)
        {
            var alias = player.Name == current.Name && player.Home == current.World ? current.DisplayName :
                current.FindPlayerAlias(player.Name, player.Home);
            if (alias != null && Match(label, player) is { } displayedWorld)
                rule = new PlayerAlias(player.Name, displayedWorld, alias);
        }

        if (TextMask.RewritePartyLabel(caption, rule, current) is { } replacement)
            Apply(addon, node, input, replacement, current, entityId);
        else if (saved != null)
            Restore(addon, node);
    }

    private void RefreshPartyDialog(AddonSelectYesno* addon)
    {
        var node = addon->PromptText;
        if (node == null)
            return;

        var current = mask;
        if (current?.HasPlayerAliases != true)
        {
            Restore((AtkUnitBase*)addon, node);
            return;
        }

        var saved = OwnedRow((AtkUnitBase*)addon, node);
        if (saved != null && ReferenceEquals(saved.Mask, current))
            return;

        var input = saved == null ? node->NodeText.AsSpan()
            : MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)saved.Original);
        if (input.Length is 0 or > 2048)
            return;

        var original = SeString.Parse(input);
        var label = TextMask.SocialText(original);
        promoteTemplate ??= ReadDialogTemplate(PromoteTextId);
        var replacement = promoteTemplate?.FindPlayer(label) is { } slot
            ? RewritePromotion(original, label, slot, current)
            : RewriteInvitation(addon, original, label, current);
        if (replacement != null)
            Apply((AtkUnitBase*)addon, node, input, replacement, current);
        else if (saved != null)
            Restore((AtkUnitBase*)addon, node);
    }

    private PlayerMessageTemplate? ReadDialogTemplate(uint id)
    {
        var value = evaluator.EvaluateFromAddon(id, [new(PlayerMessageTemplate.Player)], clientState.ClientLanguage);
        return PlayerMessageTemplate.Create(TextMask.SocialText(SeString.Parse(value.Data.Span)));
    }

    private SeString? RewritePromotion(SeString original, string label, (int Start, int Length) slot, TextMask current)
    {
        var playerLabel = label.Substring(slot.Start, slot.Length);
        if (Resolve(playerLabel, ReadRoster(partyOnly: true), 0) is not { } member ||
            current.FindPlayerAlias(member.Name, member.Home) is not { } alias ||
            Match(playerLabel, member) is not { } displayedWorld)
            return null;

        return current.RewritePlayerAndWorld(original, slot.Start, playerLabel, member.Name, displayedWorld, alias);
    }

    private SeString? RewriteInvitation(AddonSelectYesno* addon, SeString original, string label, TextMask current)
    {
        var agent = AgentPartyInvite.Instance();
        if (agent == null || agent->ConfirmAddonId != 0 && agent->ConfirmAddonId != addon->Id ||
            ReadInviter() is not { } inviter)
            return null;

        var alias = current.FindPlayerAlias(inviter.Name, inviter.Home);
        if (alias == null)
            return null;

        inviteTemplates ??= InviteTextIds.Select(ReadDialogTemplate).OfType<PlayerMessageTemplate>().ToArray();
        foreach (var template in inviteTemplates)
        {
            if (template.FindPlayer(label) is not { } slot)
                continue;

            return current.RewritePlayerAndWorld(original, slot.Start, label.Substring(slot.Start, slot.Length),
                inviter.Name, inviter.Home, alias);
        }

        return null;
    }

    private Member? ReadInviter()
    {
        var agent = AgentPartyInvite.Instance();
        if (agent == null || agent->InfoProxyPartyInvite == null)
            return null;
        var proxy = agent->InfoProxyPartyInvite;
        var name = proxy->InviterName.ToString();
        var home = WorldName(proxy->InviterWorldId);
        return name.Length == 0 || home.Length == 0 ? null : new Member(0, 0, name, home);
    }

    private List<Member> ReadRoster(bool partyOnly = false)
    {
        var roster = new List<Member>(24);
        var crossRealm = InfoProxyCrossRealm.Instance();
        if (crossRealm != null && (crossRealm->IsInCrossRealmParty || crossRealm->IsInAllianceRaid))
        {
            var groupCount = Math.Min((int)crossRealm->GroupCount, crossRealm->CrossRealmGroups.Length);
            for (var group = 0; group < groupCount; group++)
            {
                if (partyOnly && group != crossRealm->LocalPlayerGroupIndex)
                    continue;

                ref var nativeGroup = ref crossRealm->CrossRealmGroups[group];
                var memberCount = Math.Min((int)nativeGroup.GroupMemberCount, nativeGroup.GroupMembers.Length);
                foreach (ref readonly var member in nativeGroup.GroupMembers[..memberCount])
                    Add(member.ContentId, member.EntityId, member.NameString, unchecked((ushort)member.HomeWorld),
                        unchecked((ushort)member.CurrentWorld));
            }
        }

        foreach (var member in party)
        {
            if (member.World.IsValid)
                Add((ulong)member.ContentId, member.EntityId, member.Name.TextValue, member.World.RowId);
        }

        var manager = GroupManager.Instance();
        if (!partyOnly && manager != null && manager->MainGroup.IsAlliance)
        {
            foreach (ref readonly var member in manager->MainGroup.AllianceMembers)
                Add(member.ContentId, member.EntityId, member.NameString, member.HomeWorld);
        }
        return roster;

        void Add(ulong contentId, uint entityId, string name, uint homeId, uint currentId = 0)
        {
            if (contentId == 0 || name.Length == 0 || homeId == 0)
                return;

            var home = WorldName(homeId);
            if (home.Length == 0)
                return;
            var current = currentId == 0 || currentId == homeId ? null : WorldName(currentId);
            var index = roster.FindIndex(item => item.ContentId == contentId);
            if (index < 0)
                roster.Add(new Member(contentId, entityId, name, home, current));
            else if (!HasEntity(roster[index].EntityId) && HasEntity(entityId))
                roster[index] = roster[index] with { EntityId = entityId };
        }
    }

    private Member? Resolve(string caption, List<Member> roster, uint entityId)
    {
        if (HasEntity(entityId))
        {
            if (objects.SearchByEntityId(entityId) is IPlayerCharacter player && player.HomeWorld.IsValid)
            {
                var member = new Member(0, entityId, player.Name.TextValue, WorldName(player.HomeWorld.RowId),
                    player.CurrentWorld.IsValid ? WorldName(player.CurrentWorld.RowId) : null);
                if (Match(caption, member) != null)
                    return member;
            }

            foreach (var member in roster)
            {
                if (member.EntityId == entityId && Match(caption, member) != null)
                    return member;
            }
        }

        Member? match = null;
        foreach (var member in roster)
        {
            if (Match(caption, member) == null)
                continue;
            if (match != null)
                return null;
            match = member;
        }
        return match;
    }

    private static bool HasEntity(uint entityId) => entityId is not (0 or 0xE0000000);

    private static string? Match(string caption, Member member)
    {
        if (TextMask.FindPartyName(caption, member.Name, member.Home) != null)
            return member.Home;
        return !string.IsNullOrEmpty(member.Current) && TextMask.FindPartyName(caption, member.Name, member.Current) != null
            ? member.Current : null;
    }

    private string WorldName(uint id)
    {
        if (worlds.TryGetValue(id, out var name))
            return name;
        if (!data.GetExcelSheet<World>().TryGetRow(id, out var world))
            return "";
        return worlds[id] = world.Name.ExtractText();
    }

    private Row? OwnedRow(AtkUnitBase* addon, AtkTextNode* node) =>
        rows.TryGetValue((nint)node, out var row) && row.Addon == (nint)addon &&
        (nint)(byte*)node->OriginalTextPointer == row.Replacement ? row : null;

    private void Apply(AtkUnitBase* addon, AtkTextNode* node, ReadOnlySpan<byte> original, SeString replacement,
        TextMask current, uint entityId = 0)
    {
        var before = text.CacheLabel(original.ToArray());
        var after = text.CacheLabel(replacement.Encode());
        if (before == 0 || after == 0)
            return;
        if (OwnedRow(addon, node)?.Replacement != after)
            text.SetLabel(node, (CStringPointer)(byte*)after);
        rows[(nint)node] = new Row((nint)addon, current, before, after, entityId);
    }

    private void Restore(AtkUnitBase* addon, AtkTextNode* node)
    {
        if (OwnedRow(addon, node) is { } row)
            text.SetLabel(node, (CStringPointer)(byte*)row.Original);
        rows.Remove((nint)node);
    }

    private void OnFinalize(AddonEvent type, AddonArgs args)
    {
        foreach (var row in rows.Where(row => row.Value.Addon == args.Addon.Address).ToArray())
            rows.Remove(row.Key);
    }

    public void Dispose()
    {
        chat.LogMessage -= OnPartyLog;
        toast.Toast -= OnToast;
        lifecycle.UnregisterListener(AddonEvent.PreDraw, AddonNames, OnDraw);
        lifecycle.UnregisterListener(AddonEvent.PreFinalize, AddonNames, OnFinalize);
        mask = null;
        foreach (var addonName in AddonNames)
            Refresh(gameGui.GetAddonByName<AtkUnitBase>(addonName), addonName);
        rows.Clear();
    }
}
