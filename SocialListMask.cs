using System.Runtime.InteropServices;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Arrays;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Component.GUI;
using InteropGenerator.Runtime;
using Lumina.Excel.Sheets;

namespace ReNamer;

internal sealed unsafe class SocialListMask : IDisposable
{
    private static readonly string[] AddonNames = ["FriendList", "FreeCompany", "FreeCompanyMember"];
    private readonly Dictionary<nint, Row> rows = [];
    private readonly IAddonLifecycle lifecycle;
    private readonly IGameGui gameGui;
    private readonly IDataManager data;
    private readonly IPluginLog log;
    private readonly UiTextHook text;
    private TextMask? mask;
    private bool reportedError;

    private sealed record Row(nint Addon, ulong ContentId, ushort WorldId, TextMask Mask, nint Original, nint Replacement);

    public SocialListMask(IAddonLifecycle lifecycle, IGameGui gameGui, IDataManager data, IPluginLog log, UiTextHook text)
    {
        this.lifecycle = lifecycle;
        this.gameGui = gameGui;
        this.data = data;
        this.log = log;
        this.text = text;
        lifecycle.RegisterListener(AddonEvent.PreDraw, AddonNames, OnDraw);
        lifecycle.RegisterListener(AddonEvent.PreFinalize, AddonNames, OnFinalize);
    }

    public void SetMask(TextMask? value) => mask = value is { Config.OtherUi: true } ? value : null;

    public static bool IsSocialAddon(ReadOnlySpan<byte> name) =>
        name.SequenceEqual("FriendList"u8) || name.SequenceEqual("FreeCompany"u8) ||
        name.SequenceEqual("FreeCompanyMember"u8);

    private void OnDraw(AddonEvent type, AddonArgs args)
    {
        try
        {
            Refresh((AtkUnitBase*)args.Addon.Address, args.AddonName == "FriendList");
        }
        catch (Exception exception)
        {
            if (reportedError)
                return;
            reportedError = true;
            log.Error(exception, "ReNamer: could not refresh social list names.");
        }
    }

    private void Refresh(AtkUnitBase* addon, bool friends)
    {
        if (addon == null || !addon->IsReady || (mask == null && rows.Count == 0))
            return;

        var proxy = friends ? (InfoProxyCommonList*)InfoProxyFriendList.Instance() :
            (InfoProxyCommonList*)InfoProxyFreeCompanyMember.Instance();
        if (proxy == null)
            return;

        if (friends)
        {
            RefreshList(addon, ((AddonFriendList*)addon)->FriendList, proxy, friends);
            return;
        }

        // The FC member list can sit inside a tab component or be hosted in a separate addon.
        RefreshCompanyLists(addon, &addon->UldManager, proxy, depth: 0);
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
        if (list == null || list->VisibleRowCount <= 0)
            return;

        var first = Math.Max(0, list->FirstVisibleItemIndex);
        var end = Math.Min(list->GetItemCount(), first + list->VisibleRowCount + 1);
        for (var index = first; index < end; index++)
        {
            var renderer = list->GetItemRenderer(index);
            if (renderer == null || renderer->ListItemIndex != index || index >= 200)
                continue;

            var entry = proxy->GetEntry((uint)index);
            if (entry == null || entry->ContentId == 0 || entry->HomeWorld == 0)
                continue;

            foreach (var pointer in renderer->UldManager.Nodes)
            {
                var resNode = pointer.Value;
                if (resNode == null || resNode->Type != NodeType.Text)
                    continue;

                if (RefreshLabel(addon, (AtkTextNode*)resNode, entry, index, friends))
                    break;
            }
        }
    }

    private bool RefreshLabel(AtkUnitBase* addon, AtkTextNode* node, InfoProxyCommonList.CharacterData* entry,
        int index, bool friends)
    {
        var key = (nint)node;
        ReadOnlySpan<byte> input = node->NodeText.AsSpan();
        var current = mask;
        var owned = rows.TryGetValue(key, out var saved) && saved.Addon == (nint)addon &&
            (nint)(byte*)node->OriginalTextPointer == saved.Replacement;
        if (owned)
        {
            var row = saved!;
            if (row.ContentId == entry->ContentId && row.WorldId == entry->HomeWorld)
            {
                if (ReferenceEquals(row.Mask, current))
                    return true;
                input = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)row.Original);
                text.SetLabel(node, (CStringPointer)(byte*)row.Original);
            }
            else
            {
                // A virtual row may move to another player as the list scrolls or is sorted.
                var refreshed = ReadArrayName(index, friends);
                if ((byte*)refreshed == null || !TryReadIdentity(entry, out var name, out var world) ||
                    !TextMask.IsSocialLabel(SeString.Parse((byte*)refreshed), name, world))
                    return true;
                input = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)refreshed);
                var original = text.CacheLabel(input.ToArray());
                if (original == 0)
                    return true;
                text.SetLabel(node, (CStringPointer)(byte*)original);
            }
        }
        rows.Remove(key);

        if (current == null || !current.MightMatch(input) || !TryReadIdentity(entry, out var actualName, out var homeWorld))
            return false;

        var alias = actualName == current.Name && entry->HomeWorld == current.WorldId
            ? current.DisplayName : current.FindPlayerAlias(actualName, homeWorld);
        if (alias == null || TextMask.RewriteSocialLabel(SeString.Parse(input), actualName, homeWorld, alias) is not { } replacement)
            return false;

        var sourcePointer = text.CacheLabel(input.ToArray());
        var replacementPointer = text.CacheLabel(replacement.Encode());
        if (sourcePointer == 0 || replacementPointer == 0)
            return false;

        text.SetLabel(node, (CStringPointer)(byte*)replacementPointer);
        rows[key] = new Row((nint)addon, entry->ContentId, entry->HomeWorld, current, sourcePointer, replacementPointer);
        return true;
    }

    private bool TryReadIdentity(InfoProxyCommonList.CharacterData* entry, out string name, out string world)
    {
        name = entry->NameString;
        world = data.GetExcelSheet<World>().TryGetRow(entry->HomeWorld, out var row) ? row.Name.ExtractText() : "";
        return name.Length != 0 && world.Length != 0;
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
        lifecycle.UnregisterListener(AddonEvent.PreDraw, AddonNames, OnDraw);
        lifecycle.UnregisterListener(AddonEvent.PreFinalize, AddonNames, OnFinalize);
        mask = null;
        foreach (var name in AddonNames)
            Refresh(gameGui.GetAddonByName<AtkUnitBase>(name), name == "FriendList");
        rows.Clear();
    }
}
