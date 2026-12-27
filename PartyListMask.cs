using System.Runtime.InteropServices;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Arrays;
using InteropGenerator.Runtime;

namespace ReNamer;

internal sealed unsafe class PartyListMask : IDisposable
{
    private const string AddonName = "_PartyList";
    private readonly IAddonLifecycle lifecycle;
    private readonly IGameGui gameGui;
    private readonly IObjectTable objects;
    private readonly IPartyList party;
    private readonly IPluginLog log;
    private readonly UiTextHook text;
    private readonly Row?[] rows = new Row?[8];
    private TextMask? mask;
    private bool reportedError;

    private sealed record Row(nint Node, uint EntityId, byte[] Source, TextMask Mask, nint Replacement);

    public PartyListMask(IAddonLifecycle lifecycle, IGameGui gameGui, IObjectTable objects, IPartyList party,
        IPluginLog log, UiTextHook text)
    {
        this.lifecycle = lifecycle;
        this.gameGui = gameGui;
        this.objects = objects;
        this.party = party;
        this.log = log;
        this.text = text;
        lifecycle.RegisterListener(AddonEvent.PreDraw, AddonName, OnDraw);
        lifecycle.RegisterListener(AddonEvent.PreFinalize, AddonName, OnFinalize);
    }

    public void SetMask(TextMask? value) => mask = value is { Config.Party: true } ? value : null;

    private void OnDraw(AddonEvent type, AddonArgs args)
    {
        try
        {
            Refresh((AddonPartyList*)args.Addon.Address);
        }
        catch (Exception exception)
        {
            if (reportedError)
                return;
            reportedError = true;
            log.Error(exception, "ReNamer: could not refresh party list names.");
        }
    }

    private void Refresh(AddonPartyList* addon)
    {
        if (addon == null || !addon->IsReady || (mask == null && Array.TrueForAll(rows, row => row == null)))
            return;

        var strings = PartyListStringArray.Instance();
        var numbers = PartyListNumberArray.Instance();
        if (strings == null || numbers == null)
            return;

        var count = Math.Clamp(numbers->PartyListCount, 0, rows.Length);
        for (var index = 0; index < count; index++)
        {
            var node = addon->PartyMembers[index].Name;
            var original = strings->Members[index].Name;
            if (node == null || (byte*)original == null)
                continue;

            var source = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)original);
            var entityId = numbers->PartyMembers[index].EntityId;
            var cached = rows[index];
            var wasReplaced = cached != null && cached.Node == (nint)node &&
                (nint)(byte*)node->OriginalTextPointer == cached.Replacement;
            if (mask != null && cached != null && ReferenceEquals(cached.Mask, mask) &&
                cached.Node == (nint)node && cached.EntityId == entityId && source.SequenceEqual(cached.Source))
            {
                if (!wasReplaced)
                    text.SetPartyLabel(node, (CStringPointer)(byte*)cached.Replacement);
                continue;
            }

            var current = mask;
            var alias = current == null ? null : Resolve(entityId, current);
            var replacement = current != null && (alias != null || current.MightMatch(source))
                ? TextMask.RewritePartyLabel(SeString.Parse(source), alias, current) : null;
            var pointer = replacement == null ? 0 : text.CachePartyLabel(replacement.Encode());
            if (current != null && pointer != 0)
            {
                text.SetPartyLabel(node, (CStringPointer)(byte*)pointer);
                rows[index] = new Row((nint)node, entityId, source.ToArray(), current, pointer);
            }
            else
            {
                if (wasReplaced)
                    text.SetPartyLabel(node, original);
                rows[index] = null;
            }
        }
    }

    private PlayerAlias? Resolve(uint entityId, TextMask current)
    {
        if (entityId is 0 or 0xE0000000)
            return null;

        if (objects.SearchByEntityId(entityId) is IPlayerCharacter player)
        {
            if (player.GameObjectId == current.ObjectId)
                return new PlayerAlias(current.Name, current.World, current.DisplayName);
            if (current.HasPlayerAliases && player.HomeWorld.IsValid)
                return FindAlias(player.Name.TextValue, player.HomeWorld.Value.Name.ExtractText());
        }

        if (current.HasPlayerAliases)
        {
            foreach (var member in party)
            {
                if (member.EntityId == entityId && member.World.IsValid)
                    return FindAlias(member.Name.TextValue, member.World.Value.Name.ExtractText());
            }
        }

        return null;

        PlayerAlias? FindAlias(string name, string world) =>
            current.FindPlayerAlias(name, world) is { } alias ? new PlayerAlias(name, world, alias) : null;
    }

    private void OnFinalize(AddonEvent type, AddonArgs args) => Array.Clear(rows);

    public void Dispose()
    {
        lifecycle.UnregisterListener(AddonEvent.PreDraw, AddonName, OnDraw);
        lifecycle.UnregisterListener(AddonEvent.PreFinalize, AddonName, OnFinalize);
        mask = null;
        Refresh(gameGui.GetAddonByName<AddonPartyList>(AddonName));
    }
}
