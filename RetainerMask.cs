using System.Runtime.InteropServices;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace ReNamer;

internal sealed unsafe class RetainerMask(
    IAddonLifecycle lifecycle, IGameGui gameGui, ITargetManager targets, UiTextHook text) : IDisposable
{
    internal const string HiddenName = "Hidden Retainer";
    private const string RetainerList = "RetainerList";
    private const string MarketResults = "ItemSearchResult";
    private static readonly string[] Addons =
        [RetainerList, MarketResults, "RetainerTask", "RetainerTaskList", "RetainerTaskAsk",
            "RetainerTaskResult", "RetainerTaskSupply", "RetainerSell", "RetainerSellList", "SelectString", "Talk"];

    private readonly Dictionary<nint, Label> labels = [];
    private Configuration? config;
    private sealed record Label(nint Addon, nint Original, nint Replacement, Configuration Config, string? Speaker);

    public void Register()
    {
        lifecycle.RegisterListener(AddonEvent.PreDraw, Addons, OnDraw);
        lifecycle.RegisterListener(AddonEvent.PreFinalize, Addons, OnFinalize);
    }

    public void SetMask(TextMask? value) => config = value is { Config.OtherUi: true } ? value.Config : null;

    internal static bool IsOwnRetainer(IGameObject? candidate)
    {
        if (candidate is not { ObjectKind: ObjectKind.Retainer })
            return false;
        var manager = RetainerManager.Instance();
        if (manager == null)
            return false;

        var name = candidate.Name.TextValue;
        if (name.Length == 0)
            return false;
        foreach (ref var retainer in manager->Retainers)
        {
            if (retainer.RetainerId != 0 && retainer.NameString == name)
                return true;
        }
        return false;
    }

    private static string[] GetOwnNames()
    {
        var manager = RetainerManager.Instance();
        if (manager == null)
            return [];

        var names = new List<string>();
        foreach (ref var retainer in manager->Retainers)
        {
            if (retainer.RetainerId != 0 && retainer.NameString is { Length: > 0 } name)
                names.Add(name);
        }
        return names.ToArray();
    }

    private void OnDraw(AddonEvent type, AddonArgs args) =>
        Refresh((AtkUnitBase*)args.Addon.Address, args.AddonName);

    private void Refresh(AtkUnitBase* addon, string name)
    {
        if (addon == null || !addon->IsReady)
            return;

        var current = config;
        var own = current?.MaskRetainerNames == true;
        var market = name == MarketResults;
        var allMarket = market && current?.MaskMarketRetainerNames == true;
        if (!own && !allMarket && labels.Count == 0)
            return;

        if (name is "Talk" or "SelectString")
        {
            // Подмена в общих окнах диалога действует только во время взаимодействия со своим слугой.
            var target = targets.Target;
            var speaker = own && IsOwnRetainer(target) ? target!.Name.TextValue : null;
            SetLabel(addon, addon->GetTextNodeById(2), speaker != null ? current : null,
                speaker == null ? [] : [speaker], allNames: false, embedded: name == "SelectString", speaker);
            return;
        }

        var roster = name == RetainerList;
        var names = own && !allMarket ? GetOwnNames() : [];
        if (market)
        {
            var list = ((AddonItemSearchResult*)addon)->Results;
            if (list != null)
                Walk(addon, &list->UldManager, own || allMarket ? current : null, names, 10, allMarket, 0);
            return;
        }
        // В окнах продажи оставляем названия предметов и заменяем только совпадающие подписи.
        var embedded = name is not ("RetainerSell" or "RetainerSellList");
        Walk(addon, &addon->UldManager, own ? current : null, names, roster ? 3u : 0u, false, 0, embedded);
    }

    private void Walk(AtkUnitBase* addon, AtkUldManager* manager, Configuration? current, string[] names,
        uint rowField, bool allNames, int depth, bool embedded = false)
    {
        foreach (var pointer in manager->Nodes)
        {
            var node = pointer.Value;
            if (node == null)
                continue;
            if (rowField == 0 && node->Type == NodeType.Text)
            {
                SetLabel(addon, (AtkTextNode*)node, current, names, allNames: false, embedded: embedded && depth == 0);
            }
            else if (depth < 4 && (int)node->Type >= 1000 && node->GetComponent() is var component && component != null)
            {
                if (node->GetAsAtkComponentListItemRenderer() is var renderer && renderer != null)
                {
                    if (rowField != 0)
                        SetLabel(addon, renderer->GetTextNodeById(rowField), current, names, allNames, embedded: false);
                }
                else if (node->GetAsAtkComponentTextInput() == null)
                {
                    Walk(addon, &component->UldManager, current, names, rowField, allNames, depth + 1, embedded);
                }
            }
        }
    }

    private void SetLabel(AtkUnitBase* addon, AtkTextNode* node, Configuration? current,
        string[] names, bool allNames, bool embedded, string? speaker = null)
    {
        if (node == null)
            return;

        var key = (nint)node;
        var owned = labels.TryGetValue(key, out var saved) && saved.Addon == (nint)addon &&
            (nint)(byte*)node->OriginalTextPointer == saved.Replacement;
        if (owned && ReferenceEquals(saved!.Config, current) && saved.Speaker == speaker)
            return;
        if (!owned && current == null)
        {
            labels.Remove(key);
            return;
        }

        var input = owned ? MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)saved!.Original) : node->NodeText.AsSpan();
        if (current != null && !input.IsEmpty)
        {
            var caption = SeString.Parse(input);
            var label = TextMask.SocialText(caption);
            var replacement = Rewrite(caption, label, names, allNames, embedded);
            if (replacement != null)
            {
                var original = owned ? saved!.Original : text.CacheLabel(input.ToArray());
                var renamed = text.CacheLabel(replacement.Encode());
                if (original != 0 && renamed != 0)
                {
                    text.SetLabel(node, (byte*)renamed);
                    labels[key] = new Label((nint)addon, original, renamed, current, speaker);
                    return;
                }
            }
        }

        if (owned)
            text.SetLabel(node, (byte*)saved!.Original);
        labels.Remove(key);
    }

    private static SeString? Rewrite(SeString caption, string label, string[] names, bool allNames, bool embedded)
    {
        var visible = label.AsSpan().Trim();
        if (visible.IsEmpty || visible.SequenceEqual(HiddenName) || visible.SequenceEqual("-") || visible.SequenceEqual("—"))
            return null;
        if (allNames)
        {
            var start = label.Length - label.AsSpan().TrimStart().Length;
            return TextMask.ReplaceSocialName(caption, start, start + visible.Length, HiddenName);
        }

        foreach (var name in names)
        {
            if (TextMask.FindBoundRosterName(label, name, "") is { } field)
                return TextMask.ReplaceSocialName(caption, field.Start, field.End, HiddenName);
            if (!embedded)
                continue;

            var start = label.IndexOf(name, StringComparison.Ordinal);
            if (start < 0)
                continue;
            var end = start + name.Length;
            if ((start == 0 || !char.IsLetterOrDigit(label[start - 1])) &&
                (end == label.Length || !char.IsLetterOrDigit(label[end])))
                return TextMask.ReplaceSocialName(caption, start, end, HiddenName);
        }
        return null;
    }

    private void OnFinalize(AddonEvent type, AddonArgs args)
    {
        var address = args.Addon.Address;
        foreach (var pair in labels.Where(pair => pair.Value.Addon == address).ToArray())
            labels.Remove(pair.Key);
    }

    public void Dispose()
    {
        lifecycle.UnregisterListener(AddonEvent.PreDraw, Addons, OnDraw);
        lifecycle.UnregisterListener(AddonEvent.PreFinalize, Addons, OnFinalize);
        config = null;
        foreach (var name in Addons)
            Refresh(gameGui.GetAddonByName<AtkUnitBase>(name), name);
        labels.Clear();
    }
}
