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
    // В обычном PreUpdate позиции должны сохраниться, чтобы игра перенесла их в экранные координаты.
    private static readonly AddonEvent[] BeforeLayoutEvents = [AddonEvent.PreRequestedUpdate, AddonEvent.PreRefresh];
    private static readonly AddonEvent[] AfterLayoutEvents = [AddonEvent.PostRequestedUpdate, AddonEvent.PostRefresh];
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
    private ServerBarLayout? serverBarLayout;
    private readonly Dictionary<nint, (float Original, float Applied)> shiftedNeighbors = [];
    private bool hiddenForDraw;
    private int serverBarUpdateDepth;
    private sealed record Row(nint Addon, TextMask Mask, nint Original, nint Replacement);
    private readonly record struct BarPositions(float ContainerX, ushort ContainerWidth,
        float LabelX, ushort LabelWidth, float IconX)
    {
        public static BarPositions Read(AtkResNode* container, AtkTextNode* label, AtkImageNode* icon) =>
            new(container->X, container->Width, label->X, label->Width, icon->X);
    }

    private readonly record struct ServerBarLayout(nint Addon, nint Container, nint Label, nint Icon,
        float LabelScale, float IconWidth, float TextInset, BarPositions Original, BarPositions Applied);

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
        lifecycle.RegisterListener(AddonEvent.PostDraw, AddonName, AfterServerBarDraw);
        lifecycle.RegisterListener(AddonEvent.PreFinalize, AddonNames, OnFinalize);
        lifecycle.RegisterListener(AddonEvent.PostUpdate, AddonName, RefreshAfterUpdate);
        foreach (var updateEvent in BeforeLayoutEvents)
            lifecycle.RegisterListener(updateEvent, AddonName, BeforeServerBarUpdate);
        foreach (var updateEvent in AfterLayoutEvents)
            lifecycle.RegisterListener(updateEvent, AddonName, AfterServerBarUpdate);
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

    private void OnDraw(AddonEvent type, AddonArgs args)
    {
        var addon = (AtkUnitBase*)args.Addon.Address;
        var serverBar = args.AddonName == AddonName;
        Refresh(addon, serverBar);
        if (!serverBar || addon == null || serverBarLayout is not { } layout || layout.IconWidth <= 0 ||
            layout.Addon != (nint)addon)
            return;

        var label = (AtkTextNode*)layout.Label;
        var icon = (AtkImageNode*)layout.Icon;
        var textLeft = label->ScreenX + layout.TextInset * label->Transform.M11;
        var iconRight = icon->ScreenX + icon->Width * icon->Transform.M11;
        // При первом применении координаты экрана могут ещё относиться к предыдущему кадру.
        // Скрываем подпись на время отрисовки кадра, в котором она пересеклась бы со значком.
        if (textLeft < iconRight && !label->IsDrawDisabled)
        {
            label->IsDrawDisabled = true;
            hiddenForDraw = true;
        }
    }

    private void AfterServerBarDraw(AddonEvent type, AddonArgs args) =>
        RestoreLabelVisibility((AddonDtr*)args.Addon.Address);

    private void RestoreLabelVisibility(AddonDtr* addon)
    {
        if (!hiddenForDraw || addon == null || serverBarLayout is not { } layout || layout.Addon != (nint)addon)
            return;

        hiddenForDraw = false;
        var label = addon->WorldText;
        if ((nint)label == layout.Label)
            label->IsDrawDisabled = false;
    }

    private void BeforeServerBarUpdate(AddonEvent type, AddonArgs args)
    {
        var addon = (AddonDtr*)args.Addon.Address;
        if (addon == null || serverBarUpdateDepth++ != 0)
            return;

        // Штатный расчёт ширины панели получает настоящее название мира.
        var label = addon->WorldText;
        RestoreServerBarLayout(addon);
        if (label != null && rows.TryGetValue((nint)label, out var row) && row.Addon == (nint)addon &&
            (nint)(byte*)label->OriginalTextPointer == row.Replacement)
            text.SetLabel(label, (CStringPointer)(byte*)row.Original);
    }

    private void AfterServerBarUpdate(AddonEvent type, AddonArgs args)
    {
        var addon = (AtkUnitBase*)args.Addon.Address;
        if (addon == null)
            return;

        if (serverBarUpdateDepth > 0)
            serverBarUpdateDepth--;
        RefreshAfterUpdate(type, args);
    }

    private void RefreshAfterUpdate(AddonEvent type, AddonArgs args)
    {
        if (serverBarUpdateDepth == 0)
            Refresh((AtkUnitBase*)args.Addon.Address, serverBar: true);
    }

    private void Refresh(AtkUnitBase* addon, bool serverBar)
    {
        if (addon == null || !addon->IsReady || mask == null && rows.Count == 0)
            return;

        if (serverBar)
        {
            RefreshServerBar((AddonDtr*)addon);
            return;
        }
        RefreshBanner(addon, &addon->UldManager, depth: 0);
    }

    private void RefreshServerBar(AddonDtr* addon)
    {
        var label = addon->WorldText;
        var icon = addon->WorldVisitImage;
        var container = addon->WorldInfoContainer;
        var canPosition = label != null && icon != null && container != null &&
            icon->ParentNode == container && label->ParentNode == container && container->ScaleX > 0 && label->ScaleX > 0;
        var iconWidth = canPosition && icon->IsVisible() ? icon->Width * icon->ScaleX : 0;
        if (canPosition && serverBarLayout is { } layout && layout.Addon == (nint)addon &&
            layout.Container == (nint)container && layout.Label == (nint)label && layout.Icon == (nint)icon &&
            layout.Applied == BarPositions.Read(container, label, icon) &&
            layout.LabelScale == label->ScaleX && layout.IconWidth == iconWidth && NeighborsArePositioned() &&
            rows.TryGetValue((nint)label, out var active) && ReferenceEquals(active.Mask, mask) &&
            (nint)(byte*)label->OriginalTextPointer == active.Replacement)
            return;

        RestoreServerBarLayout(addon);
        if (label == null)
            return;

        var native = canPosition ? BarPositions.Read(container, label, icon) : default;
        RefreshLabel((AtkUnitBase*)addon, label, serverBar: true);
        if (!canPosition || !rows.TryGetValue((nint)label, out var row))
            return;

        var originalWidth = GetTextWidth(label, (byte*)row.Original);
        var replacementWidth = GetTextWidth(label, (byte*)row.Replacement);
        if (originalWidth == 0 || replacementWidth == 0)
            return;

        var alignment = label->AlignmentType switch
        {
            AlignmentType.TopRight or AlignmentType.Right or AlignmentType.BottomRight => 1f,
            AlignmentType.Top or AlignmentType.Center or AlignmentType.Bottom => 0.5f,
            _ => 0f,
        };
        var gap = iconWidth > 0 ? 3f : 0f;
        var scale = label->ScaleX;
        var textWidth = replacementWidth * scale;
        var right = native.LabelX + (originalWidth + alignment * (native.LabelWidth - originalWidth)) * scale;
        var extra = Math.Clamp((int)MathF.Ceiling(iconWidth + gap + textWidth - right), 0,
            ushort.MaxValue - native.ContainerWidth);
        // Расширяем секцию мира влево, оставляя правый край и масштаб шрифта игры.
        // Штатные элементы слева освобождают место, а позиции записей Dalamud рассчитывает сам Dalamud.
        if (extra != 0)
        {
            var shift = extra * container->ScaleX;
            ShiftNeighbors(container, shift);
            container->SetXFloat(native.ContainerX - shift);
            container->SetWidth((ushort)(native.ContainerWidth + extra));
        }
        var width = Math.Max(native.LabelWidth, replacementWidth);
        var left = right + extra - textWidth;
        var x = left - alignment * (width - replacementWidth) * scale;
        if (label->Width != width)
        {
            label->SetWidth(width);
            // Обновляем обрезку текста после изменения ширины узла.
            label->ApplyTextFlow();
        }
        if (label->X != x)
            label->SetXFloat(x);
        var iconX = left - iconWidth - gap;
        if (iconWidth > 0 && icon->X != iconX)
            icon->SetXFloat(iconX);
        serverBarLayout = new((nint)addon, (nint)container, (nint)label, (nint)icon, scale, iconWidth,
            alignment * (width - replacementWidth),
            native, BarPositions.Read(container, label, icon));
    }

    private bool NeighborsArePositioned()
    {
        foreach (var (address, position) in shiftedNeighbors)
            if (((AtkResNode*)address)->X != position.Applied)
                return false;
        return true;
    }

    private void ShiftNeighbors(AtkResNode* container, float shift)
    {
        var root = container->ParentNode;
        if (root == null)
            return;

        for (var node = root->ChildNode; node != null; node = node->PrevSiblingNode)
        {
            if (node->NodeId is not (5 or 7 or 9 or 11 or 14 or 16) || node->X >= container->X)
                continue;
            var originalX = node->X;
            node->SetXFloat(originalX - shift);
            shiftedNeighbors[(nint)node] = (originalX, node->X);
        }
    }

    private void RestoreServerBarLayout(AddonDtr* addon)
    {
        if (serverBarLayout is not { } layout || layout.Addon != (nint)addon)
            return;

        RestoreLabelVisibility(addon);
        serverBarLayout = null;
        var label = addon->WorldText;
        if (label != null && (nint)label == layout.Label)
        {
            if (label->X == layout.Applied.LabelX && label->X != layout.Original.LabelX)
                label->SetXFloat(layout.Original.LabelX);
            if (label->Width == layout.Applied.LabelWidth && label->Width != layout.Original.LabelWidth)
                label->SetWidth(layout.Original.LabelWidth);
        }

        var icon = addon->WorldVisitImage;
        if (icon != null && (nint)icon == layout.Icon && icon->X == layout.Applied.IconX && icon->X != layout.Original.IconX)
            icon->SetXFloat(layout.Original.IconX);

        var container = addon->WorldInfoContainer;
        if (container != null && (nint)container == layout.Container)
        {
            if (container->X == layout.Applied.ContainerX && container->X != layout.Original.ContainerX)
                container->SetXFloat(layout.Original.ContainerX);
            if (container->Width == layout.Applied.ContainerWidth && container->Width != layout.Original.ContainerWidth)
                container->SetWidth(layout.Original.ContainerWidth);
        }

        foreach (var (address, position) in shiftedNeighbors)
        {
            var node = (AtkResNode*)address;
            if (node->X == position.Applied)
                node->SetXFloat(position.Original);
        }
        shiftedNeighbors.Clear();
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
        if (args.AddonName == AddonName)
            serverBarUpdateDepth = 0;
        if (serverBarLayout?.Addon == address)
        {
            RestoreLabelVisibility((AddonDtr*)address);
            serverBarLayout = null;
            shiftedNeighbors.Clear();
        }
        foreach (var item in rows.Where(row => row.Value.Addon == address).ToArray())
            rows.Remove(item.Key);
    }

    public void Dispose()
    {
        lifecycle.UnregisterListener(AddonEvent.PreDraw, AddonNames, OnDraw);
        lifecycle.UnregisterListener(AddonEvent.PostDraw, AddonName, AfterServerBarDraw);
        lifecycle.UnregisterListener(AddonEvent.PreFinalize, AddonNames, OnFinalize);
        lifecycle.UnregisterListener(AddonEvent.PostUpdate, AddonName, RefreshAfterUpdate);
        foreach (var updateEvent in BeforeLayoutEvents)
            lifecycle.UnregisterListener(updateEvent, AddonName, BeforeServerBarUpdate);
        foreach (var updateEvent in AfterLayoutEvents)
            lifecycle.UnregisterListener(updateEvent, AddonName, AfterServerBarUpdate);
        chat.LogMessage -= OnLogMessage;
        toast.Toast -= OnToast;
        mask = null;
        foreach (var name in AddonNames)
            Refresh(gameGui.GetAddonByName<AtkUnitBase>(name), name == AddonName);
        rows.Clear();
    }
}
