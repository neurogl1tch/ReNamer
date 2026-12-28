using System.Diagnostics;
using System.Runtime.InteropServices;
using Dalamud.Game.Chat;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Gui.Toast;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using InteropGenerator.Runtime;

namespace ReNamer;

internal sealed unsafe class DtrWorldMask : IDisposable
{
    private const string AddonName = "_DTR";
    private const uint WorldVisitComplete = 9414;
    private static readonly string[] AddonNames = [AddonName, "_AreaText", "_LocationTitle", "_LocationTitleShort", "ScreenText", "_ScreenText"];
    private static readonly AddonEvent[] ServerBarUpdateEvents = [AddonEvent.PreUpdate, AddonEvent.PreRequestedUpdate, AddonEvent.PreRefresh];
    private readonly IAddonLifecycle lifecycle;
    private readonly IGameGui gameGui;
    private readonly IChatGui chat;
    private readonly IToastGui toast;
    private readonly ISeStringEvaluator evaluator;
    private readonly UiTextHook text;
    private readonly Dictionary<nint, Row> rows = [];
    private TextMask? mask;
    private HashSet<string>? arrivalTexts;
    private long arrivalUntil;
    private sealed record Row(nint Addon, TextMask Mask, nint Original, nint Replacement);

    public DtrWorldMask(IAddonLifecycle lifecycle, IGameGui gameGui, IChatGui chat, IToastGui toast,
        ISeStringEvaluator evaluator, UiTextHook text)
    {
        this.lifecycle = lifecycle;
        this.gameGui = gameGui;
        this.chat = chat;
        this.toast = toast;
        this.evaluator = evaluator;
        this.text = text;
        lifecycle.RegisterListener(AddonEvent.PreDraw, AddonNames, OnDraw);
        lifecycle.RegisterListener(AddonEvent.PreFinalize, AddonNames, OnFinalize);
        lifecycle.RegisterListener(AddonEvent.PostUpdate, AddonName, AfterServerBarUpdate);
        foreach (var updateEvent in ServerBarUpdateEvents)
            lifecycle.RegisterListener(updateEvent, AddonName, BeforeServerBarUpdate);
        chat.LogMessage += OnLogMessage;
        toast.Toast += OnToast;
    }

    public void SetMask(TextMask? value)
    {
        var next = value is { Config.OtherUi: true } ? value : null;
        var homeChanged = next?.WorldId != mask?.WorldId || next?.World != mask?.World;
        if (homeChanged)
            arrivalUntil = 0;
        if (homeChanged || next?.VisitedWorldId != mask?.VisitedWorldId || next?.VisitedWorld != mask?.VisitedWorld ||
            next?.Config.MaskHomeWorld != mask?.Config.MaskHomeWorld || next?.Config.MaskVisitedWorld != mask?.Config.MaskVisitedWorld)
            arrivalTexts = null;
        mask = next;
    }

    private void OnLogMessage(ILogMessage message)
    {
        if (mask != null && message.LogMessageId == WorldVisitComplete)
            arrivalUntil = Stopwatch.GetTimestamp() + 8 * Stopwatch.Frequency;
    }

    private void OnToast(ref SeString message, ref ToastOptions options, ref bool isHandled)
    {
        var current = mask;
        if (!isHandled && current != null && IsArrival(message, current) &&
            current.RewriteWorldHud(message) is { } replaced)
            message = replaced;
    }

    private bool IsArrival(SeString caption, TextMask current)
    {
        var visible = caption.TextValue.Trim();
        if (!current.ContainsMaskedWorld(visible))
            return false;
        if (Stopwatch.GetTimestamp() <= arrivalUntil)
            return true;

        if (arrivalTexts == null)
        {
            arrivalTexts = new HashSet<string>(StringComparer.Ordinal);
            if (current.Config.MaskHomeWorld)
                AddArrivalTexts(arrivalTexts, current.World, current.WorldId);
            if (current.Config.MaskVisitedWorld)
                AddArrivalTexts(arrivalTexts, current.VisitedWorld, current.VisitedWorldId);
        }
        return arrivalTexts.Contains(visible);
    }

    private void AddArrivalTexts(HashSet<string> captions, string world, uint worldId)
    {
        if (world.Length == 0)
            return;

        captions.Add(evaluator.EvaluateFromLogMessage(WorldVisitComplete, [new(world)]).ExtractText().Trim());
        captions.Add(evaluator.EvaluateFromLogMessage(WorldVisitComplete, [new(worldId)]).ExtractText().Trim());
    }

    private void OnDraw(AddonEvent type, AddonArgs args) =>
        Refresh((AtkUnitBase*)args.Addon.Address, args.AddonName == AddonName);

    private void BeforeServerBarUpdate(AddonEvent type, AddonArgs args)
    {
        var addon = (AddonDtr*)args.Addon.Address;
        if (addon == null)
            return;

        // Штатный расчёт ширины панели получает настоящее название мира.
        var label = addon->WorldText;
        if (label != null && rows.TryGetValue((nint)label, out var row) && row.Addon == (nint)addon &&
            (nint)(byte*)label->OriginalTextPointer == row.Replacement)
            text.SetLabel(label, (CStringPointer)(byte*)row.Original);
    }

    private void AfterServerBarUpdate(AddonEvent type, AddonArgs args) =>
        Refresh((AtkUnitBase*)args.Addon.Address, serverBar: true);

    private void Refresh(AtkUnitBase* addon, bool serverBar)
    {
        if (addon == null || !addon->IsReady || mask == null && rows.Count == 0)
            return;

        if (serverBar)
        {
            if (((AddonDtr*)addon)->WorldText is var label && label != null)
                RefreshLabel(addon, label, serverBar: true);
            return;
        }
        RefreshBanner(addon, &addon->UldManager, depth: 0);
    }

    private static byte[] FitServerBarLabel(AddonDtr* addon, AtkTextNode* label, byte* original, byte[] replacement)
    {
        var icon = addon->WorldVisitImage;
        if (icon == null || icon->ParentNode != label->ParentNode || label->ScaleX <= 0 ||
            (icon->NodeFlags & NodeFlags.Visible) == 0 || replacement.Length is 0 or > 128 ||
            label->AlignmentType is not (AlignmentType.Right or AlignmentType.TopRight or AlignmentType.BottomRight))
            return replacement;

        const float gap = 2;
        var iconRight = icon->X + icon->Width * icon->ScaleX;
        var labelRight = label->X + label->Width * label->ScaleX;
        var availableWidth = (labelRight - iconRight - gap) / label->ScaleX;
        var maxWidth = Math.Min(availableWidth, Math.Min(label->Width, GetTextWidth(label, original)));
        if (maxWidth <= 0)
            return replacement;

        // Неразрывные пробелы приближают правовыровненный текст к иконке внутри штатной рамки.
        // Измеряем строку шрифтом игры, чтобы добавленный отступ не занял больше места, чем исходный мир.
        const int maxPadding = 12;
        ReadOnlySpan<byte> space = "\u00A0"u8;
        Span<byte> buffer = stackalloc byte[replacement.Length + space.Length * maxPadding + 1];
        replacement.CopyTo(buffer);
        buffer[replacement.Length] = 0;
        fixed (byte* candidate = buffer)
        {
            var startWidth = GetTextWidth(label, candidate);
            var acceptedLength = replacement.Length;
            if (startWidth == 0 || startWidth >= maxWidth)
                return replacement;

            for (var index = 0; index < maxPadding; index++)
            {
                var end = replacement.Length + index * space.Length;
                space.CopyTo(buffer[end..]);
                buffer[end + space.Length] = 0;
                var width = GetTextWidth(label, candidate);
                if (width > maxWidth || width <= startWidth)
                    break;
                acceptedLength = end + space.Length;
            }

            return acceptedLength == replacement.Length ? replacement : buffer[..acceptedLength].ToArray();
        }
    }

    private static ushort GetTextWidth(AtkTextNode* label, byte* value)
    {
        ushort width = 0, height = 0;
        label->GetTextDrawSize(&width, &height, value);
        return width;
    }

    private void RefreshBanner(AtkUnitBase* addon, AtkUldManager* manager, int depth)
    {
        foreach (var pointer in manager->Nodes)
        {
            var node = pointer.Value;
            if (node == null)
                continue;
            if (node->Type == NodeType.Text)
                RefreshLabel(addon, (AtkTextNode*)node, serverBar: false);
            else if (depth < 2 && (int)node->Type >= 1000 && node->GetComponent() is var component && component != null)
                RefreshBanner(addon, &component->UldManager, depth + 1);
        }
    }

    private void RefreshLabel(AtkUnitBase* addon, AtkTextNode* node, bool serverBar)
    {
        var key = (nint)node;
        var current = mask;
        var owned = rows.TryGetValue(key, out var previous) && previous.Addon == (nint)addon &&
            (nint)(byte*)node->OriginalTextPointer == previous.Replacement;
        if (owned && ReferenceEquals(previous!.Mask, current))
            return;
        if (serverBar && previous != null && previous.Addon == (nint)addon && ReferenceEquals(previous.Mask, current) &&
            (nint)(byte*)node->OriginalTextPointer == previous.Original)
        {
            text.SetLabel(node, (CStringPointer)(byte*)previous.Replacement);
            return;
        }

        var original = owned
            ? MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)previous!.Original)
            : node->NodeText.AsSpan();
        SeString? replacement = null;
        if (current != null && current.MightMatch(original))
        {
            var parsed = SeString.Parse(original);
            var bareWorld = current.IsMaskedWorld(parsed.TextValue.AsSpan().Trim());
            if (serverBar || bareWorld || IsArrival(parsed, current))
                replacement = current.RewriteWorldHud(parsed);
        }
        if (replacement != null && current != null)
        {
            var originalPointer = owned ? previous!.Original : text.CacheLabel(original.ToArray());
            var bytes = replacement.Encode();
            if (serverBar && originalPointer != 0)
                bytes = FitServerBarLabel((AddonDtr*)addon, node, (byte*)originalPointer, bytes);
            var replacementPointer = text.CacheLabel(bytes);
            if (originalPointer != 0 && replacementPointer != 0)
            {
                text.SetLabel(node, (CStringPointer)(byte*)replacementPointer);
                rows[key] = new Row((nint)addon, current, originalPointer, replacementPointer);
                return;
            }
        }

        if (owned)
            text.SetLabel(node, (CStringPointer)(byte*)previous!.Original);
        rows.Remove(key);
    }

    private void OnFinalize(AddonEvent type, AddonArgs args)
    {
        var address = args.Addon.Address;
        foreach (var item in rows.Where(row => row.Value.Addon == address).ToArray())
            rows.Remove(item.Key);
    }

    public void Dispose()
    {
        lifecycle.UnregisterListener(AddonEvent.PreDraw, AddonNames, OnDraw);
        lifecycle.UnregisterListener(AddonEvent.PreFinalize, AddonNames, OnFinalize);
        lifecycle.UnregisterListener(AddonEvent.PostUpdate, AddonName, AfterServerBarUpdate);
        foreach (var updateEvent in ServerBarUpdateEvents)
            lifecycle.UnregisterListener(updateEvent, AddonName, BeforeServerBarUpdate);
        chat.LogMessage -= OnLogMessage;
        toast.Toast -= OnToast;
        mask = null;
        foreach (var name in AddonNames)
            Refresh(gameGui.GetAddonByName<AtkUnitBase>(name), name == AddonName);
        rows.Clear();
    }
}
