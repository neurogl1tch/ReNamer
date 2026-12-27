using System.Runtime.InteropServices;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;
using Dalamud.Game.ClientState.Objects.SubKinds;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Arrays;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Component.GUI;
using InteropGenerator.Runtime;
using Lumina.Excel.Sheets;

namespace ReNamer;

internal sealed unsafe class SocialListMask : IDisposable
{
    private static readonly string[] AddonNames = ["FriendList", "FreeCompany", "FreeCompanyMember", "Trade"];
    private readonly Dictionary<nint, Row> rows = [];
    private readonly IAddonLifecycle lifecycle;
    private readonly IGameGui gameGui;
    private readonly IDataManager data;
    private readonly IObjectTable objects;
    private readonly IPluginLog log;
    private readonly UiTextHook text;
    private TextMask? mask;
    private bool reportedError;

    private sealed record Row(nint Addon, ulong ContentId, ushort WorldId, TextMask Mask, nint Original, nint Replacement);
    private readonly record struct Character(ulong ContentId, ushort WorldId, string Name, string World);

    public SocialListMask(IAddonLifecycle lifecycle, IGameGui gameGui, IDataManager data, IObjectTable objects,
        IPluginLog log, UiTextHook text)
    {
        this.lifecycle = lifecycle;
        this.gameGui = gameGui;
        this.data = data;
        this.objects = objects;
        this.log = log;
        this.text = text;
        lifecycle.RegisterListener(AddonEvent.PreDraw, OnDraw);
        lifecycle.RegisterListener(AddonEvent.PreFinalize, OnFinalize);
    }

    public void SetMask(TextMask? value) => mask = value is { Config.OtherUi: true } ? value : null;

    public static bool IsSocialAddon(ReadOnlySpan<byte> name) =>
        name.SequenceEqual("FriendList"u8) || name.SequenceEqual("FreeCompany"u8) ||
        name.SequenceEqual("FreeCompanyMember"u8) || name.SequenceEqual("Trade"u8);

    private void OnDraw(AddonEvent type, AddonArgs args)
    {
        try
        {
            Refresh((AtkUnitBase*)args.Addon.Address);
        }
        catch (Exception exception)
        {
            if (reportedError)
                return;
            reportedError = true;
            log.Error(exception, "ReNamer: could not refresh social list names.");
        }
    }

    private void Refresh(AtkUnitBase* addon)
    {
        if (addon == null || !addon->IsReady || (mask == null && rows.Count == 0))
            return;

        var name = addon->Name;
        var terminator = name.IndexOf((byte)0);
        ReadOnlySpan<byte> addonName = terminator < 0 ? name : name[..terminator];
        if (addonName.SequenceEqual("Trade"u8))
        {
            RefreshTrade(addon);
            return;
        }

        var friends = addonName.SequenceEqual("FriendList"u8);
        if (!friends && !IsSocialAddon(addonName) && !UsesCompanyMembers(addon))
            return;

        var proxy = friends ? (InfoProxyCommonList*)InfoProxyFriendList.Instance() :
            (InfoProxyCommonList*)InfoProxyFreeCompanyMember.Instance();
        if (proxy == null)
            return;

        if (friends)
        {
            var list = ((AddonFriendList*)addon)->FriendList;
            if (list == null)
                list = addon->GetComponentListById(14);
            RefreshList(addon, list, proxy, friends);
            return;
        }

        // The FC member list can sit inside a tab component or be hosted in a separate addon.
        RefreshCompanyLists(addon, &addon->UldManager, proxy, depth: 0);
    }

    private static bool UsesCompanyMembers(AtkUnitBase* addon)
    {
        var stage = AtkStage.Instance();
        if (stage == null || addon->Id == 0 || addon->Id > byte.MaxValue)
            return false;
        var array = stage->GetStringArrayData(StringArrayType.FreeCompanyMember);
        return array != null && array->SubscribedAddons[..Math.Min((int)array->SubscribedAddonsCount,
            array->SubscribedAddons.Length)].Contains((byte)addon->Id);
    }

    private void RefreshCompanyLists(AtkUnitBase* addon, AtkUldManager* manager, InfoProxyCommonList* proxy, int depth)
    {
        foreach (var pointer in manager->Nodes)
        {
            var node = pointer.Value;
            if (node == null || (int)node->Type < 1000)
                continue;

            var list = node->GetAsAtkComponentList();
            if (list != null)
                RefreshList(addon, list, proxy, friends: false);
            else if (depth < 3 && node->GetComponent() is var component && component != null)
                RefreshCompanyLists(addon, &component->UldManager, proxy, depth + 1);
        }
    }

    private void RefreshList(AtkUnitBase* addon, AtkComponentList* list, InfoProxyCommonList* proxy, bool friends)
    {
        if (list == null)
            return;

        if (friends)
        {
            RefreshFriendRenderer(addon, list, proxy, 4);
            for (uint id = 41001; id <= 41017; id++)
                RefreshFriendRenderer(addon, list, proxy, id);
        }

        // The list recycles renderer nodes. Its own renderer index identifies the displayed entry.
        foreach (var pointer in list->UldManager.Nodes)
        {
            var resNode = pointer.Value;
            if (resNode == null || (int)resNode->Type < 1000)
                continue;
            RefreshRenderer(addon, resNode->GetAsAtkComponentListItemRenderer(), proxy, friends);
        }
    }

    private void RefreshFriendRenderer(AtkUnitBase* addon, AtkComponentList* list, InfoProxyCommonList* proxy, uint nodeId)
    {
        var item = list->UldManager.SearchNodeById(nodeId);
        if (item != null && (int)item->Type >= 1000)
            RefreshRenderer(addon, (AtkComponentListItemRenderer*)((AtkComponentNode*)item)->Component, proxy, friends: true);
    }

    private void RefreshRenderer(AtkUnitBase* addon, AtkComponentListItemRenderer* renderer,
        InfoProxyCommonList* proxy, bool friends)
    {
        if (renderer == null || (uint)renderer->ListItemIndex >= 200)
            return;
        var index = renderer->ListItemIndex;
        var entry = proxy->GetEntry((uint)index);
        if (entry == null || entry->ContentId == 0 || !TryReadIdentity(entry, out var identity))
            return;

        var originalName = ReadArrayName(index, friends);
        if (friends && (RefreshFriendName(addon, renderer->GetTextNodeById(10), identity, originalName) ||
            RefreshFriendName(addon, renderer->GetTextNodeById(8), identity, originalName)))
            return;
        RefreshLabels(addon, &renderer->UldManager, identity, originalName, depth: 0);
    }

    private bool RefreshFriendName(AtkUnitBase* addon, AtkTextNode* node, Character identity, CStringPointer originalName) =>
        node != null && (node->NodeFlags & NodeFlags.Visible) != 0 &&
        RefreshLabel(addon, node, identity, originalName, knownNameNode: true);

    private bool RefreshLabels(AtkUnitBase* addon, AtkUldManager* manager, Character identity, CStringPointer originalName,
        int depth, bool allowRecycle = true)
    {
        foreach (var pointer in manager->Nodes)
        {
            var node = pointer.Value;
            if (node == null)
                continue;
            if (node->Type == NodeType.Text && RefreshLabel(addon, (AtkTextNode*)node, identity, originalName, allowRecycle))
                return true;
            if (depth < 2 && (int)node->Type >= 1000 && node->GetComponent() is var component && component != null &&
                RefreshLabels(addon, &component->UldManager, identity, originalName, depth + 1, allowRecycle))
                return true;
        }
        return false;
    }

    private void RefreshTrade(AtkUnitBase* addon)
    {
        var inventory = InventoryManager.Instance();
        var trade = TradeStringArray.Instance();
        if (inventory == null || trade == null)
            return;

        if (objects.SearchByEntityId(inventory->TradePartnerEntityId) is IPlayerCharacter partner &&
            partner.HomeWorld.IsValid && (byte*)trade->TradePartnerName != null)
        {
            var identity = new Character(partner.GameObjectId, (ushort)partner.HomeWorld.RowId,
                partner.Name.TextValue, partner.HomeWorld.Value.Name.ExtractText());
            if (TextMask.IsSocialLabel(SeString.Parse((byte*)trade->TradePartnerName), identity.Name, identity.World))
                RefreshLabels(addon, &addon->UldManager, identity, trade->TradePartnerName, depth: 0, allowRecycle: false);
        }

        if (objects.LocalPlayer is { } own && own.HomeWorld.IsValid)
        {
            var identity = new Character(own.GameObjectId, (ushort)own.HomeWorld.RowId,
                own.Name.TextValue, own.HomeWorld.Value.Name.ExtractText());
            RefreshLabels(addon, &addon->UldManager, identity, trade->OwnName, depth: 0, allowRecycle: false);
        }
    }

    private bool RefreshLabel(AtkUnitBase* addon, AtkTextNode* node, Character identity, CStringPointer originalName,
        bool allowRecycle = true, bool knownNameNode = false)
    {
        var key = (nint)node;
        ReadOnlySpan<byte> input = node->NodeText.AsSpan();
        var current = mask;
        var owned = rows.TryGetValue(key, out var saved) && saved.Addon == (nint)addon &&
            (nint)(byte*)node->OriginalTextPointer == saved.Replacement;
        if (owned)
        {
            var row = saved!;
            if (row.ContentId == identity.ContentId && row.WorldId == identity.WorldId)
            {
                if (ReferenceEquals(row.Mask, current))
                    return true;
                input = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)row.Original);
                text.SetLabel(node, (CStringPointer)(byte*)row.Original);
            }
            else
            {
                if (!allowRecycle)
                    return false;
                // A virtual row may move to another player as the list scrolls or is sorted.
                if ((byte*)originalName == null ||
                    !TextMask.IsSocialLabel(SeString.Parse((byte*)originalName), identity.Name, identity.World))
                    return true;
                input = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)originalName);
                var original = text.CacheLabel(input.ToArray());
                if (original == 0)
                    return true;
                text.SetLabel(node, (CStringPointer)(byte*)original);
            }
        }
        rows.Remove(key);

        if (current == null || !current.MightMatch(input))
            return false;

        var alias = identity.Name == current.Name && identity.WorldId == current.WorldId
            ? current.DisplayName : current.FindPlayerAlias(identity.Name, identity.World);
        if (alias == null)
            return false;
        var parsed = SeString.Parse(input);
        var replacement = TextMask.RewriteSocialLabel(parsed, identity.Name, identity.World, alias);
        if (replacement == null && knownNameNode && (byte*)originalName != null &&
            TextMask.IsSocialLabel(SeString.Parse((byte*)originalName), identity.Name, identity.World))
            replacement = TextMask.RewritePetOwner(parsed, new PlayerAlias(identity.Name, identity.World, alias));
        if (replacement == null)
            return false;

        var sourcePointer = text.CacheLabel(input.ToArray());
        var replacementPointer = text.CacheLabel(replacement.Encode());
        if (sourcePointer == 0 || replacementPointer == 0)
            return false;

        text.SetLabel(node, (CStringPointer)(byte*)replacementPointer);
        rows[key] = new Row((nint)addon, identity.ContentId, identity.WorldId, current, sourcePointer, replacementPointer);
        return true;
    }

    private bool TryReadIdentity(InfoProxyCommonList.CharacterData* entry, out Character identity)
    {
        var name = entry->NameString;
        if (entry->HomeWorld == 0 || name.Length == 0 || !data.GetExcelSheet<World>().TryGetRow(entry->HomeWorld, out var row))
        {
            identity = default;
            return false;
        }
        identity = new Character(entry->ContentId, entry->HomeWorld, name, row.Name.ExtractText());
        return true;
    }

    private static CStringPointer ReadArrayName(int index, bool friends)
    {
        if (friends)
        {
            var list = FriendListStringArray.Instance();
            return list == null ? default : list->Friends[index].PlayerName;
        }

        var members = FreeCompanyMemberStringArray.Instance();
        return members == null ? default : members->Members[index].PlayerName;
    }

    private void OnFinalize(AddonEvent type, AddonArgs args)
    {
        var addon = args.Addon.Address;
        foreach (var item in rows.Where(row => row.Value.Addon == addon).ToArray())
            rows.Remove(item.Key);
    }

    public void Dispose()
    {
        lifecycle.UnregisterListener(AddonEvent.PreDraw, OnDraw);
        lifecycle.UnregisterListener(AddonEvent.PreFinalize, OnFinalize);
        mask = null;
        foreach (var name in AddonNames)
            Refresh(gameGui.GetAddonByName<AtkUnitBase>(name));
        rows.Clear();
    }
}
