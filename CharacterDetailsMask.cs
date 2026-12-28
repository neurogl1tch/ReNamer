using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;

namespace ReNamer;

internal sealed unsafe class CharacterDetailsMask : IDisposable
{
    private static readonly uint[] PlateCompanyNodes = [8, 9]; // CharacterCard.uld: Grand Company and Free Company rows.
    private static readonly (uint LabelId, CharacterDetails Field)[] Headings =
    [
        (790, CharacterDetails.None), // Title
        (791, CharacterDetails.GrandCompany),
        (792, CharacterDetails.None), // Free Company
        (793, CharacterDetails.RaceClanGender),
        (794, CharacterDetails.CityState),
        (795, CharacterDetails.Nameday),
        (796, CharacterDetails.Guardian),
    ];

    private readonly IAddonLifecycle lifecycle;
    private readonly IGameGui gameGui;
    private readonly IPluginLog log;
    private readonly Dictionary<string, CharacterDetails> labels = new(StringComparer.Ordinal);
    private readonly Dictionary<nint, HiddenAddon> hidden = [];
    private readonly List<LayoutNode> nodes = [];
    private readonly List<SectionHeading> headings = [];
    private readonly HashSet<nint> seen = [];
    private CharacterDetails fields;
    private bool reportedError;

    private sealed record HiddenAddon(ushort Id)
    {
        public Dictionary<nint, uint> Nodes { get; } = [];
    }

    private readonly record struct LayoutNode(nint Address, float X, float Y, float Width);
    private readonly record struct SectionHeading(LayoutNode Node, CharacterDetails Field);

    public CharacterDetailsMask(IAddonLifecycle lifecycle, IGameGui gameGui, IDataManager data, IPluginLog log)
    {
        this.lifecycle = lifecycle;
        this.gameGui = gameGui;
        this.log = log;

        var strings = data.GetExcelSheet<Addon>();
        foreach (var (id, field) in Headings)
        {
            if (strings.TryGetRow(id, out var row) && row.Text.ExtractText().Trim() is { Length: > 0 } label)
                labels[label] = field;
        }

        lifecycle.RegisterListener(AddonEvent.PreDraw, OnDraw);
        lifecycle.RegisterListener(AddonEvent.PreFinalize, OnFinalize);
    }

    public void SetFields(CharacterDetails value) => fields = value;

    private void OnDraw(AddonEvent type, AddonArgs args)
    {
        var address = args.Addon.Address;
        if (address == 0 || (fields == CharacterDetails.None && !hidden.ContainsKey(address)))
            return;

        try
        {
            var addon = (AtkUnitBase*)address;
            if (!addon->IsReady)
                return;
            if (args.AddonName == "CharaCard")
                RefreshPlate(addon);
            else if (fields != CharacterDetails.None && IsCharacterWindow(addon))
                Refresh(addon);
            else if (hidden.TryGetValue(address, out var state))
                Restore(addon, state);
        }
        catch (Exception exception)
        {
            if (!reportedError)
            {
                reportedError = true;
                log.Error(exception, "ReNamer: could not hide the character details.");
            }
        }
    }

    private void RefreshPlate(AtkUnitBase* addon)
    {
        var address = (nint)addon;
        hidden.TryGetValue(address, out var state);
        if ((fields & CharacterDetails.All) != CharacterDetails.All)
        {
            if (state != null)
                RestorePlate(addon, state);
            return;
        }

        foreach (var id in PlateCompanyNodes)
        {
            var node = addon->GetNodeById(id);
            if (node == null || (int)node->Type < 1000 || (node->NodeFlags & NodeFlags.Visible) == 0)
                continue;

            if (state == null)
                hidden[address] = state = new HiddenAddon(addon->Id);
            state.Nodes[(nint)node] = id;
            node->ToggleVisibility(false);
        }
    }

    private void RestorePlate(AtkUnitBase* addon, HiddenAddon state)
    {
        foreach (var id in PlateCompanyNodes)
        {
            var node = addon->GetNodeById(id);
            if (node != null && state.Nodes.TryGetValue((nint)node, out var previousId) && previousId == id)
                node->ToggleVisibility(true);
        }
        hidden.Remove((nint)addon);
    }

    private bool IsCharacterWindow(AtkUnitBase* addon)
    {
        var character = gameGui.GetAddonByName<AtkUnitBase>("Character");
        if (character == null || !character->IsVisible)
            return false;
        if (addon == character)
            return true;

        // The profile is a separate addon attached to the local Character window.
        return addon->HostId == character->Id || addon->ParentId == character->Id;
    }

    private void Refresh(AtkUnitBase* addon)
    {
        Collect(addon);
        headings.Clear();
        foreach (var item in nodes)
        {
            var node = (AtkResNode*)item.Address;
            if (node->Type != NodeType.Text || (node->NodeFlags & NodeFlags.Visible) == 0)
                continue;
            var text = ((AtkTextNode*)node)->NodeText.AsSpan();
            if (text.Length is > 0 and <= 160 && labels.TryGetValue(SeString.Parse(text).TextValue.Trim(), out var field))
                headings.Add(new SectionHeading(item, field));
        }

        // Require multiple neighboring bio headings before touching the layout.
        var scale = Math.Max(0.1f, addon->Scale);
        var profile = headings.Find(heading => heading.Field == CharacterDetails.RaceClanGender &&
            headings.Where(other => other.Field != CharacterDetails.None &&
                Math.Abs(heading.Node.X - other.Node.X) <= 16 * scale)
                .Select(other => other.Field).Distinct().Take(3).Count() == 3);
        var address = (nint)addon;
        hidden.TryGetValue(address, out var state);
        foreach (var item in nodes)
        {
            var node = (AtkResNode*)item.Address;
            var hide = profile.Field != CharacterDetails.None && ShouldHide(item, profile.Node.X, scale);
            if (hide && (node->NodeFlags & NodeFlags.Visible) != 0)
            {
                if (state == null)
                {
                    state = new HiddenAddon(addon->Id);
                    hidden[address] = state;
                }
                state.Nodes[item.Address] = node->NodeId;
                node->ToggleVisibility(false);
            }
            else if (!hide && state != null && state.Nodes.Remove(item.Address, out var id) && node->NodeId == id)
            {
                node->ToggleVisibility(true);
            }
        }

        if (state is { Nodes.Count: 0 })
            hidden.Remove(address);
    }

    private bool ShouldHide(LayoutNode item, float column, float scale)
    {
        if (headings.Exists(heading => heading.Node.Address == item.Address))
            return false;

        foreach (var heading in headings)
        {
            if ((fields & heading.Field) == 0 || Math.Abs(heading.Node.X - column) > 16 * scale)
                continue;

            var left = heading.Node.X;
            var top = heading.Node.Y;
            var right = left + Math.Clamp(heading.Node.Width, 310 * scale, 355 * scale);
            if (item.X < left - 3 * scale || item.X >= right || item.Y <= top + 2 * scale)
                continue;

            var bottom = float.PositiveInfinity;
            foreach (var next in headings)
            {
                if (next.Node.Y > top && Math.Abs(next.Node.X - left) <= 16 * scale)
                    bottom = Math.Min(bottom, next.Node.Y);
            }
            if (float.IsPositiveInfinity(bottom))
                bottom = top + 44 * scale;
            if (item.Y < bottom - 2 * scale)
                return true;
        }

        return false;
    }

    private void Collect(AtkUnitBase* addon)
    {
        nodes.Clear();
        seen.Clear();
        Collect(&addon->UldManager, depth: 0);
    }

    private void Collect(AtkUldManager* manager, int depth)
    {
        foreach (var pointer in manager->Nodes)
        {
            var node = pointer.Value;
            if (node == null || !seen.Add((nint)node))
                continue;

            if (node->Type is NodeType.Text or NodeType.Image or NodeType.Counter)
                nodes.Add(GetPosition(node));
            else if (depth < 3 && (int)node->Type >= 1000 && node->GetComponent() is var component && component != null)
                Collect(&component->UldManager, depth + 1);
        }
    }

    private static LayoutNode GetPosition(AtkResNode* node)
    {
        var x = node->X;
        var y = node->Y;
        var width = node->Width * node->ScaleX;
        var parent = node->ParentNode;
        for (var depth = 0; parent != null && depth < 24; depth++, parent = parent->ParentNode)
        {
            x = x * parent->ScaleX + parent->X;
            y = y * parent->ScaleY + parent->Y;
            width *= parent->ScaleX;
        }

        return new LayoutNode((nint)node, x, y, width);
    }

    private void Restore(AtkUnitBase* addon, HiddenAddon state)
    {
        if (addon->Name.StartsWith("CharaCard\0"u8))
        {
            RestorePlate(addon, state);
            return;
        }

        Collect(addon);
        foreach (var item in nodes)
        {
            var node = (AtkResNode*)item.Address;
            if (state.Nodes.TryGetValue(item.Address, out var id) && node->NodeId == id)
                node->ToggleVisibility(true);
        }
        hidden.Remove((nint)addon);
    }

    private void OnFinalize(AddonEvent type, AddonArgs args) => hidden.Remove(args.Addon.Address);

    public void Dispose()
    {
        lifecycle.UnregisterListener(AddonEvent.PreDraw, OnDraw);
        lifecycle.UnregisterListener(AddonEvent.PreFinalize, OnFinalize);
        var manager = RaptureAtkUnitManager.Instance();
        if (manager != null)
        {
            foreach (var (address, state) in hidden.ToArray())
            {
                var addon = manager->GetAddonById(state.Id);
                if ((nint)addon == address && addon->IsReady)
                    Restore(addon, state);
            }
        }
        hidden.Clear();
    }
}
