using System.Runtime.InteropServices;
using System.Diagnostics;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Chat;
using Dalamud.Game.Gui.Toast;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Plugin.Services;
using Dalamud.Game.ClientState.Objects.SubKinds;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Arrays;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Component.GUI;
using InteropGenerator.Runtime;
using Lumina.Excel.Sheets;

namespace ReNamer;

internal sealed unsafe class SocialListMask : IDisposable
{
    private static readonly string[] AddonNames =
        ["FriendList", "FriendGroupEdit", "SelectYesno", "FreeCompany", "FreeCompanyMember", "TeleportHousingFriend", "HousingSelectHouse",
            "Trade", "CharaCard", "FreeCompanyProfile", "CharacterInspect", "HousingGuestBook", "MansionSelectRoom",
            "HousingSelectRoom", "_ScreenText", "ScreenText", "_WideText"];
    private static readonly string[] CompanyHeaderAddons = ["FreeCompany", "FreeCompanyProfile"];
    private const uint FriendGroupNameNode = 3; // FriendGroupEdit.uld, next to the Name label.
    private const uint FriendGroupAssignedLog = 317;
    private static readonly uint[] FriendConfirmationTexts = [126, 127, 128, 129, 149, 12742];
    private readonly Dictionary<nint, Row> rows = [];
    private readonly IAddonLifecycle lifecycle;
    private readonly IGameGui gameGui;
    private readonly IDataManager data;
    private readonly IObjectTable objects;
    private readonly IPlayerState playerState;
    private readonly IPluginLog log;
    private readonly UiTextHook text;
    private readonly IToastGui toast;
    private readonly ISeStringEvaluator evaluator;
    private readonly IClientState clientState;
    private readonly IChatGui chat;
    private readonly CompanyContext companyContext;
    private long friendDialogUntil;
    private Character? recentFriend;
    private long assignmentUntil;
    private (string Player, string Group)? assignmentParameters;
    private PlayerMessageTemplate? assignmentTemplate;
    private PlayerMessageTemplate[]? confirmations;
    private TextMask? mask;
    private (nint Addon, nint Icon, float OriginalX, float AppliedX)? cardWorldIcon;
    private bool cardIconHiddenForDraw;
    private readonly Dictionary<nint, CompanyHeaderLayout> companyHeaders = [];
    private bool reportedError;
    private sealed record Row(nint Addon, TextMask Mask, nint Original, nint Replacement, CompanyInfo? Company = null);
    private readonly record struct CompanyHeaderLayout(nint Name, nint Tag, float NativeTagX, float TagX,
        ushort NameWidth, ushort AppliedNameWidth, TextFlags NameFlags, TextFlags TagFlags,
        TextFlags AppliedNameFlags, TextFlags AppliedTagFlags, bool TagHidden);
    private readonly record struct Character(ulong ContentId, ushort WorldId, string Name, string World, string? DisplayWorld = null);
    private delegate Character? ResolveLabel(SeString caption);

    public SocialListMask(IAddonLifecycle lifecycle, IGameGui gameGui, IDataManager data, IObjectTable objects, IPlayerState playerState,
        IPluginLog log, UiTextHook text, IToastGui toast, ISeStringEvaluator evaluator, IClientState clientState, IChatGui chat,
        CompanyContext companyContext)
    {
        this.lifecycle = lifecycle;
        this.gameGui = gameGui;
        this.data = data;
        this.objects = objects;
        this.playerState = playerState;
        this.log = log;
        this.text = text;
        this.toast = toast;
        this.evaluator = evaluator;
        this.clientState = clientState;
        this.chat = chat;
        this.companyContext = companyContext;
        lifecycle.RegisterListener(AddonEvent.PostRequestedUpdate, OnDraw);
        lifecycle.RegisterListener(AddonEvent.PreDraw, OnDraw);
        lifecycle.RegisterListener(AddonEvent.PostDraw, "CharaCard", AfterCharaCardDraw);
        lifecycle.RegisterListener(AddonEvent.PostDraw, CompanyHeaderAddons, AfterCompanyHeaderDraw);
        lifecycle.RegisterListener(AddonEvent.PreFinalize, OnFinalize);
        toast.Toast += OnToast;
        toast.QuestToast += OnQuestToast;
        toast.ErrorToast += OnErrorToast;
        chat.LogMessage += OnFriendLog;
    }

    public void SetMask(TextMask? value)
    {
        mask = value is { Config.OtherUi: true } ? value : null;
        if (value == null)
        {
            recentFriend = null;
            assignmentParameters = null;
            friendDialogUntil = 0;
        }
    }

    public static bool IsSocialAddon(ReadOnlySpan<byte> name) =>
        IsRosterAddon(name) || name.SequenceEqual("FriendGroupEdit"u8) || name.SequenceEqual("Trade"u8) ||
        name.SequenceEqual("HousingGuestBook"u8) || IsApartmentAddon(name);

    internal static bool IsFriendBanner(ReadOnlySpan<byte> name) =>
        name.SequenceEqual("_ScreenText"u8) || name.SequenceEqual("ScreenText"u8) || name.SequenceEqual("_WideText"u8);

    internal static bool IsRosterAddon(ReadOnlySpan<byte> name) =>
        name.SequenceEqual("FriendList"u8) || name.SequenceEqual("FreeCompany"u8) ||
        name.SequenceEqual("FreeCompanyMember"u8) || IsEstateAddon(name);

    private static bool IsEstateAddon(ReadOnlySpan<byte> name) =>
        name.SequenceEqual("TeleportHousingFriend"u8) || name.SequenceEqual("HousingSelectHouse"u8);

    private static bool IsApartmentAddon(ReadOnlySpan<byte> name) =>
        name.SequenceEqual("MansionSelectRoom"u8) || name.SequenceEqual("HousingSelectRoom"u8);

    private void OnDraw(AddonEvent type, AddonArgs args)
    {
        try
        {
            Refresh((AtkUnitBase*)args.Addon.Address, drawing: type == AddonEvent.PreDraw);
        }
        catch (Exception exception)
        {
            if (reportedError)
                return;
            reportedError = true;
            log.Error(exception, "ReNamer: could not refresh social list names.");
        }
    }

    private void Refresh(AtkUnitBase* addon, bool drawing = false)
    {
        if (addon == null || !addon->IsReady ||
            (mask == null && rows.Count == 0 && cardWorldIcon == null && companyHeaders.Count == 0))
            return;

        var name = addon->Name;
        var terminator = name.IndexOf((byte)0);
        ReadOnlySpan<byte> addonName = terminator < 0 ? name : name[..terminator];
        if (addonName.SequenceEqual("CharaCard"u8))
        {
            RefreshCharaCard(addon, drawing);
            return;
        }
        var companyNames = mask?.Companies.HasNameRules == true;
        // Текстовые поля с названием в FreeCompany.uld, FreeCompanyProfile.uld и CharacterInspect.uld.
        if (addonName.SequenceEqual("FreeCompanyProfile"u8))
        {
            RefreshCompanyHeader(addon, 7, 8, companyNames ? companyContext.ReadProfile() : null, drawing);
            return;
        }
        if (addonName.SequenceEqual("CharacterInspect"u8))
        {
            var company = companyNames ? companyContext.ReadInspect()?.Company : null;
            RefreshCompanyName(addon, addon->GetTextNodeById(35), company);
            RefreshCompanyName(addon, addon->GetTextNodeById(36), company);
            return;
        }
        if (addonName.SequenceEqual("FreeCompany"u8))
            RefreshCompanyHeader(addon, 8, 9, companyNames ? companyContext.ReadOwn() : null, drawing);

        if (addonName.SequenceEqual("FriendGroupEdit"u8) || addonName.SequenceEqual("SelectYesno"u8))
        {
            RefreshFriendDialog(addon, addonName.SequenceEqual("FriendGroupEdit"u8));
            return;
        }
        if (IsFriendBanner(addonName))
        {
            RefreshVisibleNames(addon, &addon->UldManager, static _ => null, depth: 0,
                rewrite: caption => RewriteFriendNotice(caption, mask));
            return;
        }
        if (addonName.SequenceEqual("Trade"u8))
        {
            RefreshTrade(addon);
            return;
        }
        if (addonName.SequenceEqual("HousingGuestBook"u8))
        {
            RefreshGuestBook(addon);
            return;
        }
        if (IsApartmentAddon(addonName))
        {
            RefreshApartments(addon);
            return;
        }

        var friendList = addonName.SequenceEqual("FriendList"u8);
        var estate = IsEstateAddon(addonName);
        if (!IsRosterAddon(addonName) && !UsesCompanyMembers(addon))
            return;

        Character? Resolve(SeString caption) => ResolveRoster(caption, friendList || estate, estate);
        bool? roster = estate ? null : friendList;
        if (friendList)
        {
            var list = addon->GetComponentListById(14);
            if (list == null)
                list = ((AddonFriendList*)addon)->FriendList;
            if (list != null)
            {
                RefreshVisibleNames(addon, &list->UldManager, Resolve, depth: 0, roster: roster);
                RefreshFriendRenderer(addon, list, Resolve, 4);
                for (uint id = 41001; id <= 41017; id++)
                    RefreshFriendRenderer(addon, list, Resolve, id);
            }
        }
        RefreshVisibleNames(addon, &addon->UldManager, Resolve, depth: 0, allowFormattedName: true, roster: roster);
    }

    private void RefreshCharaCard(AtkUnitBase* addon, bool drawing)
    {
        var agent = AgentCharaCard.Instance();
        var card = agent == null ? null : agent->Data;
        var current = mask;
        var name = card == null ? "" : card->Name.ToString();
        var world = card != null && data.GetExcelSheet<World>().TryGetRow(card->WorldId, out var home)
            ? home.Name.ExtractText() : "";

        // CharacterCard.uld keeps the identity header separate from the search comment.
        RefreshHeader(5);
        RefreshCardWorld(addon, current, name, world, drawing);
        RefreshHeader(7);

        var fcHeader = addon->GetNodeById(9);
        if (fcHeader != null && (int)fcHeader->Type >= 1000 && fcHeader->GetComponent() is var fc && fc != null)
        {
            CompanyInfo? company = null;
            if (current?.Companies.HasNameRules == true && card != null && world.Length != 0)
            {
                var member = card->ContentId == playerState.ContentId ? objects.LocalPlayer :
                    objects.SearchByEntityId(card->EntityId) as IPlayerCharacter;
                if (member != null && member.HomeWorld.RowId == card->WorldId && member.Name.TextValue == name)
                    company = CompanyContext.ReadCharacter(member, card->FreeCompany.ToString());
            }
            RefreshCompanyName(addon, fc->GetTextNodeById(2), company);
        }

        void RefreshHeader(uint nodeId)
        {
            var header = addon->GetNodeById(nodeId);
            if (header != null && (int)header->Type >= 1000 && header->GetComponent() is var component && component != null)
                RefreshVisibleNames(addon, &component->UldManager, static _ => null, depth: 0,
                    allowFormattedName: true, rewrite: caption => current?.RewriteCharaCardLabel(caption, name, world));
        }
    }

    private void RefreshCompanyHeader(AtkUnitBase* addon, uint nameId, uint tagId, CompanyInfo? company, bool drawing)
    {
        var name = addon->GetTextNodeById(nameId);
        var tag = addon->GetTextNodeById(tagId);
        var key = (nint)addon;
        var hasLayout = companyHeaders.TryGetValue(key, out var layout);
        if (hasLayout && (layout.Name != (nint)name || layout.Tag != (nint)tag))
        {
            companyHeaders.Remove(key);
            hasLayout = false;
        }

        RefreshCompanyName(addon, name, company);
        if (name == null || tag == null || tag->ParentNode != name->ParentNode ||
            !tag->IsVisible() || tag->Y >= name->Y + name->Height || tag->Y + tag->Height <= name->Y ||
            name->ScaleX <= 0 || !rows.TryGetValue((nint)name, out var row) || row.Company == null ||
            (nint)(byte*)name->OriginalTextPointer != row.Replacement)
        {
            if (hasLayout)
                RestoreCompanyHeader(key, name, tag, layout);
            return;
        }

        const float gap = 4;
        var nativeWidth = hasLayout && name->Width == layout.AppliedNameWidth ? layout.NameWidth : name->Width;
        var nativeNameFlags = hasLayout && name->TextFlags == layout.AppliedNameFlags ? layout.NameFlags : name->TextFlags;
        var nativeTagFlags = hasLayout && tag->TextFlags == layout.AppliedTagFlags ? layout.TagFlags : tag->TextFlags;
        var maxNameWidth = (ushort)Math.Max(1, nativeWidth - MathF.Ceiling(gap / name->ScaleX));
        var nameWidth = MeasureCompanyText(name);
        var tagWidth = MeasureCompanyText(tag);
        var truncateName = nameWidth > maxNameWidth;
        var appliedNameWidth = truncateName ? maxNameWidth : nativeWidth;
        var nameFlags = truncateName ? nativeNameFlags | TextFlags.Ellipsis : nativeNameFlags;
        var tagFlags = tagWidth > tag->Width ? nativeTagFlags | TextFlags.Ellipsis : nativeTagFlags;
        if (name->Width != appliedNameWidth || name->TextFlags != nameFlags)
        {
            name->SetWidth(appliedNameWidth);
            name->TextFlags = nameFlags;
            name->ApplyTextFlow();
        }
        if (tag->TextFlags != tagFlags)
        {
            tag->TextFlags = tagFlags;
            tag->ApplyTextFlow();
        }

        var drawnNameWidth = Math.Min(nameWidth, appliedNameWidth);
        var nativeTagX = hasLayout && tag->X == layout.TagX ? layout.NativeTagX : tag->X;
        var tagX = name->X + drawnNameWidth * name->ScaleX + gap;
        if (tag->X != tagX)
            tag->SetXFloat(tagX);

        // Координаты экрана обновляются отдельно от X. Пропускаем тег на кадре, где они ещё пересекаются.
        var tagHidden = hasLayout && layout.TagHidden;
        var nameRight = name->ScreenX + drawnNameWidth * name->Transform.M11;
        if (drawing && tag->ScreenX < nameRight - 0.5f && !tag->IsDrawDisabled)
        {
            tag->IsDrawDisabled = true;
            tagHidden = true;
        }
        companyHeaders[key] = new((nint)name, (nint)tag, nativeTagX, tag->X, nativeWidth, appliedNameWidth,
            nativeNameFlags, nativeTagFlags, nameFlags, tagFlags, tagHidden);
    }

    private static ushort MeasureCompanyText(AtkTextNode* label)
    {
        ushort width = 0, height = 0;
        label->GetTextDrawSize(&width, &height, label->OriginalTextPointer);
        return width;
    }

    private void RestoreCompanyHeader(nint key, AtkTextNode* name, AtkTextNode* tag, CompanyHeaderLayout layout)
    {
        if (tag->X == layout.TagX && tag->X != layout.NativeTagX)
            tag->SetXFloat(layout.NativeTagX);
        var width = name->Width == layout.AppliedNameWidth ? layout.NameWidth : name->Width;
        var nameFlags = name->TextFlags == layout.AppliedNameFlags ? layout.NameFlags : name->TextFlags;
        if (name->Width != width || name->TextFlags != nameFlags)
        {
            name->SetWidth(width);
            name->TextFlags = nameFlags;
            name->ApplyTextFlow();
        }
        if (tag->TextFlags == layout.AppliedTagFlags && tag->TextFlags != layout.TagFlags)
        {
            tag->TextFlags = layout.TagFlags;
            tag->ApplyTextFlow();
        }
        if (layout.TagHidden)
            tag->IsDrawDisabled = false;
        companyHeaders.Remove(key);
    }

    private void AfterCompanyHeaderDraw(AddonEvent type, AddonArgs args)
    {
        var key = args.Addon.Address;
        if (!companyHeaders.TryGetValue(key, out var layout) || !layout.TagHidden)
            return;
        ((AtkTextNode*)layout.Tag)->IsDrawDisabled = false;
        companyHeaders[key] = layout with { TagHidden = false };
    }

    private void RefreshCompanyName(AtkUnitBase* addon, AtkTextNode* node, CompanyInfo? company)
    {
        if (node == null)
            return;

        var current = mask;
        var key = (nint)node;
        var owned = rows.TryGetValue(key, out var saved) && saved.Company != null && saved.Addon == (nint)addon &&
            (nint)(byte*)node->OriginalTextPointer == saved.Replacement;
        var alias = company is { Name.Length: > 0 }
            ? current?.Companies.Find(company.HomeWorld, company.Tag)?.DisplayCompanyName : null;

        if (owned && ReferenceEquals(saved!.Mask, current) && saved.Company == company && !string.IsNullOrEmpty(alias))
            return;
        if (current != null && company != null && !string.IsNullOrEmpty(alias))
        {
            var input = owned
                ? MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)saved!.Original)
                : node->NodeText.AsSpan();
            if (!input.IsEmpty && CompanyMasks.RewriteName(SeString.Parse(input), company.Name, alias) is { } replacement)
            {
                ApplyLabel(addon, node, input, replacement, current, company);
                return;
            }
        }

        if (owned)
            text.SetLabel(node, (CStringPointer)(byte*)saved!.Original);
        if (saved?.Company != null)
            rows.Remove(key);
    }

    private void RefreshCardWorld(AtkUnitBase* addon, TextMask? current, string name, string world, bool drawing)
    {
        // В компоненте 6 файла CharacterCard.uld узел 2 — значок, а узел 3 — подпись мира.
        var header = addon->GetNodeById(6);
        var component = header == null || (int)header->Type < 1000 ? null : header->GetComponent();
        if (component == null)
            return;

        RefreshVisibleNames(addon, &component->UldManager, static _ => null, depth: 0,
            allowFormattedName: true, rewrite: caption => current?.RewriteCharaCardWorld(caption, name, world));

        var label = component->GetTextNodeById(3);
        var image = component->GetNodeById(2);
        if (image == null || image->Type != NodeType.Image)
            return;

        var previous = cardWorldIcon;
        var positionOwned = previous is { } saved && saved.Addon == (nint)addon &&
            saved.Icon == (nint)image && image->X == saved.AppliedX;
        var textOwned = label != null && rows.TryGetValue((nint)label, out var row) && row.Addon == (nint)addon &&
            (nint)(byte*)label->OriginalTextPointer == row.Replacement;
        if (!textOwned || !image->IsVisible() || image->ParentNode != label->ParentNode ||
            label->AlignmentType is not (AlignmentType.Right or AlignmentType.TopRight or AlignmentType.BottomRight))
        {
            if (positionOwned)
                image->SetXFloat(previous!.Value.OriginalX);
            cardWorldIcon = null;
            return;
        }

        ushort width = 0, height = 0;
        label->GetTextDrawSize(&width, &height);
        if (width == 0 || label->ScaleX <= 0 || image->ScaleX <= 0)
            return;

        var inset = label->Width - width;
        const float gap = 2;
        var x = Math.Max(0, label->X + inset * label->ScaleX - image->Width * image->ScaleX - gap);
        var originalX = positionOwned ? previous!.Value.OriginalX : image->X;
        if (image->X != x)
            image->SetXFloat(x);
        cardWorldIcon = ((nint)addon, (nint)image, originalX, image->X);

        // Игра может пересчитать экранные координаты только на следующем кадре.
        var iconRight = image->ScreenX + image->Width * image->Transform.M11;
        var textLeft = label->ScreenX + inset * label->Transform.M11;
        if (drawing && iconRight > textLeft && !image->IsDrawDisabled)
        {
            image->IsDrawDisabled = true;
            cardIconHiddenForDraw = true;
        }
    }

    private void AfterCharaCardDraw(AddonEvent type, AddonArgs args)
    {
        if (cardIconHiddenForDraw && cardWorldIcon is { } state && state.Addon == args.Addon.Address)
        {
            ((AtkResNode*)state.Icon)->IsDrawDisabled = false;
            cardIconHiddenForDraw = false;
        }
    }

    private Character? GetSelectedFriend()
    {
        var agent = AgentFriendlist.Instance();
        if (agent == null || agent->InfoProxy == null || agent->SelectedContentId == 0)
            return null;

        var entry = agent->InfoProxy->GetEntryByContentId(agent->SelectedContentId);
        return entry != null && TryReadIdentity(entry->ContentId, entry->HomeWorld, entry->NameString, out var identity)
            ? identity : null;
    }

    private void RefreshFriendDialog(AtkUnitBase* addon, bool group)
    {
        var agent = AgentFriendlist.Instance();
        var friendDialog = group || agent != null && agent->SelectYesNoAddonId != 0 && agent->SelectYesNoAddonId == addon->Id;
        if (!friendDialog && !rows.Values.Any(row => row.Addon == (nint)addon))
            return;

        var selected = friendDialog ? GetSelectedFriend() : null;
        var current = mask;
        if (group && addon->IsVisible && current != null)
        {
            recentFriend = selected;
            friendDialogUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 12;
        }
        var node = group ? addon->GetTextNodeById(FriendGroupNameNode) : ((AddonSelectYesno*)addon)->PromptText;
        if (node == null)
            return;
        var owned = rows.TryGetValue((nint)node, out var saved) && saved.Addon == (nint)addon &&
            (nint)(byte*)node->OriginalTextPointer == saved.Replacement;
        if (owned && ReferenceEquals(saved!.Mask, current))
            return;
        var input = owned
            ? MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)saved!.Original)
            : node->NodeText.AsSpan();
        if (current != null && !input.IsEmpty && Rewrite(SeString.Parse(input)) is { } replacement)
            ApplyLabel(addon, node, input, replacement, current);
        else if (owned)
        {
            text.SetLabel(node, (CStringPointer)(byte*)saved!.Original);
            rows.Remove((nint)node);
        }

        SeString? Rewrite(SeString caption)
        {
            if (current == null || !friendDialog)
                return null;

            if (group)
            {
                var identity = selected ?? ResolveRoster(caption, friends: true, estate: false);
                var alias = identity is { } friend ? current.FindPlayerAlias(friend.Name, friend.World) : null;
                return identity is { } member && alias != null
                    ? TextMask.RewriteBoundRosterLabel(caption, member.Name, member.World, alias) : null;
            }

            confirmations ??= FriendConfirmationTexts.Select(id =>
                    MakeTemplate(evaluator.EvaluateFromAddon(id, [new(PlayerMessageTemplate.Player)], clientState.ClientLanguage)))
                .OfType<PlayerMessageTemplate>().ToArray();
            return RewriteFriendMessage(caption, confirmations, current, selected);
        }
    }

    private void OnToast(ref SeString message, ref ToastOptions options, ref bool isHandled)
    {
        if (!isHandled && RewriteFriendNotice(message, mask) is { } replacement)
            message = replacement;
    }

    private void OnQuestToast(ref SeString message, ref QuestToastOptions options, ref bool isHandled)
    {
        if (!isHandled && RewriteFriendNotice(message, mask) is { } replacement)
            message = replacement;
    }

    private void OnErrorToast(ref SeString message, ref bool isHandled)
    {
        if (!isHandled && RewriteFriendNotice(message, mask) is { } replacement)
            message = replacement;
    }

    private bool IsFriendNoticePending => Stopwatch.GetTimestamp() < friendDialogUntil;

    private void OnFriendLog(ILogMessage message)
    {

        if (mask == null || message.LogMessageId != FriendGroupAssignedLog)
            return;

        assignmentParameters = null;
        if (!message.TryGetStringParameter(0, out var player) || !message.TryGetStringParameter(1, out var group))
            return;

        var playerLabel = TextMask.SocialText(SeString.Parse(player.Data.Span));
        var groupLabel = TextMask.SocialText(SeString.Parse(group.Data.Span));
        if (playerLabel.Length == 0 || groupLabel.Length == 0)
            return;

        assignmentParameters = (playerLabel, groupLabel);
        assignmentUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2;
    }

    internal SeString? RewriteFriendNotice(SeString caption, TextMask? current, bool maskWorld = true)
    {
        if (current?.HasPlayerAliases != true)
            return null;

        assignmentTemplate ??= MakeTemplate(evaluator.EvaluateFromLogMessage(FriendGroupAssignedLog,
            [new(PlayerMessageTemplate.Player), new(PlayerMessageTemplate.Group)], clientState.ClientLanguage));
        var friend = IsFriendNoticePending ? recentFriend : null;
        var replacement = assignmentTemplate == null ? null : RewriteFriendMessage(caption, [assignmentTemplate], current, friend, maskWorld);
        if (replacement != null || assignmentParameters is not { } parameters || Stopwatch.GetTimestamp() > assignmentUntil)
            return replacement;

        var display = TextMask.SocialText(caption);
        var slot = PlayerMessageTemplate.FindUniquePlayer(display, parameters.Player, parameters.Group);
        return slot is { } range ? RewriteFriendSlot(caption, display, range, current, friend, maskWorld) : null;
    }

    private static PlayerMessageTemplate? MakeTemplate(Lumina.Text.ReadOnly.ReadOnlySeString value) =>
        PlayerMessageTemplate.Create(TextMask.SocialText(SeString.Parse(value.Data.Span)));

    private SeString? RewriteFriendMessage(SeString caption, ReadOnlySpan<PlayerMessageTemplate> templates,
        TextMask current, Character? selected, bool maskWorld = false)
    {
        var display = TextMask.SocialText(caption);
        foreach (var template in templates)
        {
            if (template.FindPlayer(display) is not { } slot)
                continue;

            if (RewriteFriendSlot(caption, display, slot, current, selected, maskWorld) is { } replacement)
                return replacement;
        }
        return null;
    }

    private SeString? RewriteFriendSlot(SeString caption, string display, (int Start, int Length) slot,
        TextMask current, Character? selected, bool maskWorld)
    {
        var label = display.Substring(slot.Start, slot.Length);
        var friend = selected ?? GetSelectedFriend();
        if (friend is { } member && RewritePlayer(member) is { } replacement)
            return replacement;
        return ResolveRoster(new SeString(new TextPayload(label)), friends: true, estate: false,
            applicableMask: current) is { } identity ? RewritePlayer(identity) : null;

        SeString? RewritePlayer(Character member)
        {
            if (current.FindPlayerAlias(member.Name, member.World) is not { } alias)
                return null;

            var world = member.DisplayWorld ?? member.World;
            if (maskWorld)
                return current.RewritePlayerAndWorld(caption, slot.Start, label, member.Name, world, alias);

            return TextMask.FindBoundRosterName(label, member.Name, world) is { } range
                ? TextMask.ReplaceSocialName(caption, slot.Start + range.Start, slot.Start + range.End, alias) : null;
        }
    }

    private Character? ResolveRoster(SeString caption, bool friends, bool estate, TextMask? applicableMask = null)
    {
        var displayed = TextMask.SocialText(caption);
        if ((applicableMask ?? mask)?.MightMatchSocialLabel(displayed) != true)
            return null;

        // A character link in a list label can supply the home world independently of the roster.
        if (caption.Payloads.OfType<PlayerPayload>().FirstOrDefault() is { } link && link.World.IsValid &&
            TryReadIdentity(0, (ushort)link.World.RowId, link.PlayerName, out var linked) &&
            TextMask.IsSocialLabel(caption, linked.Name, linked.World))
            return linked;

        var company = AgentFreeCompany.Instance();
        var proxy = friends
            ? (InfoProxyCommonList*)GetFriendProxy()
            : GetCompanyMemberProxy(company);

        Character? match = null;
        var ambiguous = false;
        if (proxy != null)
        {
            if (proxy->CharData != null)
            {
                foreach (ref readonly var member in proxy->CharDataSpan)
                    Consider(member);
            }
            if (match == null)
            {
                var count = Math.Min(200u, proxy->EntryCount);
                for (uint index = 0; index < count; index++)
                {
                    if (proxy->GetEntry(index) is var entry && entry != null)
                        Consider(*entry);
                }
            }
        }

        if (ambiguous || match != null)
            return ambiguous ? null : match;

        // Estate destinations and FC membership are local to the relevant world.
        if (estate && playerState.IsLoaded && playerState.CurrentWorld.IsValid)
        {
            var world = playerState.CurrentWorld;
            if (mask?.FindResidentAlias(caption, world.Value.Name.ExtractText()) is { } estateOwner)
                return new Character(0, (ushort)world.RowId, estateOwner.Name, estateOwner.HomeWorld);
        }
        else if (!friends)
        {
            var fcWorld = company != null && company->InfoProxyFreeCompany != null
                ? company->InfoProxyFreeCompany->HomeWorldId : (ushort)0;
            if (fcWorld == 0 && objects.LocalPlayer is { } local && local.CompanyTag.TextValue.Length != 0)
                fcWorld = (ushort)local.HomeWorld.RowId;
            if (fcWorld != 0 && data.GetExcelSheet<World>().TryGetRow(fcWorld, out var companyWorld) &&
                mask?.FindResidentAlias(caption, companyWorld.Name.ExtractText()) is { } memberAlias)
                return new Character(0, fcWorld, memberAlias.Name, memberAlias.HomeWorld);
        }

        return null;

        void Consider(InfoProxyCommonList.CharacterData member)
        {
            var name = member.NameString;
            if (member.ContentId == 0 || !TextMask.TryReadSocialName(displayed, name, out _, out _) ||
                !TryReadIdentity(member.ContentId, member.HomeWorld, name, out var identity))
                return;
            if (!TextMask.IsSocialLabel(caption, name, identity.World))
            {
                if (member.CurrentWorld == 0 || member.CurrentWorld == identity.WorldId ||
                    !data.GetExcelSheet<World>().TryGetRow(member.CurrentWorld, out var currentWorld))
                    return;
                var displayedWorld = currentWorld.Name.ExtractText();
                if (!TextMask.IsSocialLabel(caption, name, displayedWorld))
                    return;
                identity = identity with { DisplayWorld = displayedWorld };
            }
            if (match is { } previous && previous.ContentId != identity.ContentId)
                ambiguous = true;
            match = identity;
        }
    }

    private void RefreshFriendRenderer(AtkUnitBase* addon, AtkComponentList* list, ResolveLabel resolve, uint id)
    {
        var item = list->UldManager.SearchNodeById(id);
        if (item != null && (int)item->Type >= 1000)
        {
            var renderer = (AtkComponentListItemRenderer*)((AtkComponentNode*)item)->Component;
            if (renderer != null)
            {
                RefreshRosterRenderer(addon, renderer, resolve, friends: true);
                RefreshVisibleNames(addon, &renderer->UldManager, resolve, depth: 0, allowFormattedName: true);
            }
        }
    }

    private static InfoProxyFriendList* GetFriendProxy()
    {
        var agent = AgentFriendlist.Instance();
        return agent != null && agent->InfoProxy != null ? agent->InfoProxy : InfoProxyFriendList.Instance();
    }

    private void RefreshRosterRenderer(AtkUnitBase* addon, AtkComponentListItemRenderer* renderer, ResolveLabel resolve, bool friends)
    {
        var current = mask;
        var index = renderer->ListItemIndex;
        if (current == null || index < 0 || AtkStage.Instance() == null)
            return;

        RefreshBoundNameNodes(addon, renderer, current, index, friends);

        var friendNames = friends ? FriendListStringArray.Instance() : null;
        var memberNames = friends ? null : FreeCompanyMemberStringArray.Instance();
        byte* source = null;
        if (friendNames != null && index < friendNames->Friends.Length)
            source = (byte*)friendNames->Friends[index].PlayerName;
        if (memberNames != null && index < memberNames->Members.Length)
            source = (byte*)memberNames->Members[index].PlayerName;
        if (source == null || *source == 0)
            return;

        var fullName = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(source);
        if (fullName.Length > 256 || !current.MightMatch(fullName) && !fullName.Contains((byte)2))
            return;

        var caption = SeString.Parse(fullName);
        Character? identity = null;
        if (friends && GetFriendProxy() is var proxy && proxy != null && (uint)index < proxy->EntryCount &&
            proxy->GetEntry((uint)index) is var entry && entry != null && entry->ContentId != 0 &&
            TryReadIdentity(entry->ContentId, entry->HomeWorld, entry->NameString, out var friend) &&
            TextMask.IsSocialLabel(caption, friend.Name, friend.World))
            identity = friend;
        identity ??= resolve(caption);
        if (identity is not { } character || RewriteCaption(current, caption, character) is not { } replacement)
            return;

        foreach (var pointer in renderer->UldManager.Nodes)
        {
            var node = pointer.Value;
            if (node == null || node->Type != NodeType.Text || (node->NodeFlags & NodeFlags.Visible) == 0)
                continue;
            var label = (AtkTextNode*)node;
            var rendered = label->NodeText.AsSpan();
            var isNameNode = label == renderer->ButtonTextNode || (friends && node->NodeId is 8 or 10);
            if ((byte*)label->OriginalTextPointer == source || rendered.SequenceEqual(fullName) ||
                isNameNode && !rendered.IsEmpty && TextMask.IsRosterDisplayOf(SeString.Parse(rendered), caption))
                ApplyLabel(addon, label, fullName, replacement, current);
        }
    }

    private static InfoProxyCommonList* GetCompanyMemberProxy(AgentFreeCompany* agent) =>
        (InfoProxyCommonList*)(agent != null && agent->InfoProxyFreeCompanyMember != null
            ? agent->InfoProxyFreeCompanyMember : InfoProxyFreeCompanyMember.Instance());

    private void RefreshBoundNameNodes(AtkUnitBase* addon, AtkComponentListItemRenderer* renderer, TextMask current,
        int index, bool friends)
    {
        var proxy = friends ? (InfoProxyCommonList*)GetFriendProxy() : GetCompanyMemberProxy(AgentFreeCompany.Instance());
        if (proxy == null || (uint)index >= proxy->EntryCount)
            return;

        var entry = proxy->GetEntry((uint)index);
        if (entry == null || entry->ContentId == 0)
            return;

        var name = entry->NameString;
        if (name != current.Name && !current.HasPlayerAlias(name) ||
            !TryReadIdentity(entry->ContentId, entry->HomeWorld, name, out var identity))
            return;

        var alias = identity.Name == current.Name && identity.WorldId == current.WorldId
            ? current.DisplayName : current.FindPlayerAlias(identity.Name, identity.World);
        if (alias == null)
            return;
        if (friends)
        {
            RefreshBoundNameNode(addon, renderer->GetTextNodeById(8), identity, entry->CurrentWorld, alias, current, true);
            RefreshBoundNameNode(addon, renderer->GetTextNodeById(10), identity, entry->CurrentWorld, alias, current, true);
            return;
        }

        foreach (var pointer in renderer->UldManager.Nodes)
        {
            if (pointer.Value is var node && node != null && node->Type == NodeType.Text)
            {
                var nameNode = (AtkTextNode*)node;
                RefreshBoundNameNode(addon, nameNode, identity, entry->CurrentWorld, alias, current,
                    node->NodeId == 8 || nameNode == renderer->ButtonTextNode);
            }
        }
    }

    private void RefreshBoundNameNode(AtkUnitBase* addon, AtkTextNode* label, Character identity, ushort currentWorld,
        string alias, TextMask current, bool allowInitials)
    {
        if (label == null || (label->NodeFlags & NodeFlags.Visible) == 0)
            return;

        var owned = rows.TryGetValue((nint)label, out var row) && row.Addon == (nint)addon &&
            (nint)(byte*)label->OriginalTextPointer == row.Replacement;
        if (owned && ReferenceEquals(row!.Mask, current))
            return;

        var input = owned
            ? MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)row!.Original)
            : label->NodeText.AsSpan();
        if (input.Length is 0 or > 256)
            return;

        var caption = SeString.Parse(input);
        var replacement = Rewrite(identity.World);
        if (replacement == null && currentWorld != 0 && currentWorld != identity.WorldId &&
            data.GetExcelSheet<World>().TryGetRow(currentWorld, out var displayedWorld))
            replacement = Rewrite(displayedWorld.Name.ExtractText());
        if (replacement != null)
        {
            ApplyLabel(addon, label, input, replacement, current);
        }

        SeString? Rewrite(string world) => allowInitials
            ? TextMask.RewriteBoundRosterLabel(caption, identity.Name, world, alias)
            : TextMask.RewriteSocialLabel(caption, identity.Name, world, alias);
    }

    private void RefreshGuestBook(AtkUnitBase* addon)
    {
        var housing = HousingManager.Instance();
        if (housing == null || housing->CurrentTerritory == null)
            return;
        HousingGuestBookData* book = null;
        if (housing->IndoorTerritory != null && housing->CurrentTerritory == (HousingTerritory*)housing->IndoorTerritory)
            book = &housing->IndoorTerritory->GuestBook;
        else if (housing->OutdoorTerritory != null && housing->CurrentTerritory == (HousingTerritory*)housing->OutdoorTerritory)
            book = &housing->OutdoorTerritory->GuestBook;
        if (book == null)
            return;

        var bookAddress = (nint)book;
        RefreshVisibleNames(addon, &addon->UldManager,
            caption => ResolveGuestBook(caption, (HousingGuestBookData*)bookAddress), depth: 0);
    }

    private Character? ResolveGuestBook(SeString caption, HousingGuestBookData* book)
    {
        var displayed = caption.TextValue.Trim();
        Character? match = null;
        foreach (ref readonly var entry in book->Entries)
        {
            if (!entry.HasData || entry.WasDelete)
                continue;
            // Leave message bodies intact, including a message that happens to be just a name.
            if (entry.MessageString.Trim() == displayed)
                return null;
            var name = entry.CharacterNameString;
            if (entry.ContentId == 0 || name.Length == 0 || !displayed.StartsWith(name, StringComparison.Ordinal) ||
                !TryReadIdentity(entry.ContentId, entry.HomeWorld, name, out var author) ||
                !TextMask.IsSocialLabel(caption, author.Name, author.World))
                continue;
            if (match is { } previous && previous.ContentId != author.ContentId)
                return null;
            match = author;
        }
        return match;
    }

    private void RefreshApartments(AtkUnitBase* addon)
    {
        var world = playerState.CurrentWorld;
        if (!playerState.IsLoaded || !world.IsValid || mask == null && rows.Count == 0)
            return;
        var worldName = world.Value.Name.ExtractText();
        var current = mask;
        RefreshVisibleNames(addon, &addon->UldManager, caption =>
        {
            var rule = current?.FindResidentAlias(caption, worldName);
            return rule == null ? null : new Character(0, (ushort)world.RowId, rule.Name, worldName);
        }, depth: 0);
    }

    private void RefreshVisibleNames(AtkUnitBase* addon, AtkUldManager* manager, ResolveLabel resolve,
        int depth, bool allowFormattedName = false, bool? roster = null, Func<SeString, SeString?>? rewrite = null)
    {
        foreach (var pointer in manager->Nodes)
        {
            var node = pointer.Value;
            if (node == null)
                continue;
            if (node->Type == NodeType.Text)
            {
                var nameNode = (AtkTextNode*)node;
                var current = mask;
                var ownsText = rows.TryGetValue((nint)node, out var saved) && saved.Addon == (nint)addon &&
                    (nint)(byte*)nameNode->OriginalTextPointer == saved.Replacement;
                if (ownsText && ReferenceEquals(saved!.Mask, current))
                    continue;
                var input = ownsText
                    ? MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)saved!.Original)
                    : nameNode->NodeText.AsSpan();
                if (!ownsText && (current == null || (node->NodeFlags & NodeFlags.Visible) == 0 ||
                    !current.MightMatch(input) && (!allowFormattedName || input.Length is 0 or > 256)))
                    continue;

                var caption = current != null ? SeString.Parse(input) : null;
                var replacement = caption == null ? null : rewrite?.Invoke(caption);
                if (current != null && replacement != null)
                    ApplyLabel(addon, nameNode, input, replacement, current);
                else if (caption != null && rewrite == null && resolve(caption) is { } character)
                {
                    RefreshLabel(addon, nameNode, character);
                }
                else if (ownsText)
                {
                    text.SetLabel(nameNode, (CStringPointer)(byte*)saved!.Original);
                    rows.Remove((nint)node);
                }
            }
            else if (depth < 4 && (int)node->Type >= 1000 && node->GetComponent() is var component && component != null &&
                component->GetComponentType() is not (ComponentType.TextInput or ComponentType.NumericInput))
            {
                if (roster is { } friends && node->GetAsAtkComponentListItemRenderer() is var item && item != null)
                    RefreshRosterRenderer(addon, item, resolve, friends);
                RefreshVisibleNames(addon, &component->UldManager, resolve, depth + 1, allowFormattedName, roster, rewrite);
                if (node->GetAsAtkComponentList() is var list && list != null)
                {
                    var first = Math.Max(0, list->FirstVisibleItemIndex);
                    var end = Math.Min(list->GetItemCount(), first + Math.Max(0, (int)list->VisibleRowCount) + 1);
                    for (var index = first; index < end; index++)
                    {
                        var renderer = list->GetItemRenderer(index);
                        if (renderer != null)
                        {
                            if (roster is { } friendRoster)
                                RefreshRosterRenderer(addon, renderer, resolve, friendRoster);
                            RefreshVisibleNames(addon, &renderer->UldManager, resolve, depth + 1, allowFormattedName, rewrite: rewrite);
                        }
                    }
                }
            }
        }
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

    private void RefreshTrade(AtkUnitBase* addon)
    {
        var inventory = InventoryManager.Instance();
        var trade = TradeStringArray.Instance();
        if (inventory == null || trade == null)
            return;

        Character? partnerIdentity = null;
        Character? ownIdentity = null;
        if (objects.SearchByEntityId(inventory->TradePartnerEntityId) is IPlayerCharacter partner &&
            partner.HomeWorld.IsValid && (byte*)trade->TradePartnerName != null)
        {
            var identity = new Character(partner.GameObjectId, (ushort)partner.HomeWorld.RowId,
                partner.Name.TextValue, partner.HomeWorld.Value.Name.ExtractText());
            if (TextMask.IsSocialLabel(SeString.Parse((byte*)trade->TradePartnerName), identity.Name, identity.World))
                partnerIdentity = identity;
        }

        if (objects.LocalPlayer is { } own && own.HomeWorld.IsValid)
        {
            ownIdentity = new Character(own.GameObjectId, (ushort)own.HomeWorld.RowId,
                own.Name.TextValue, own.HomeWorld.Value.Name.ExtractText());
        }

        RefreshVisibleNames(addon, &addon->UldManager, caption =>
        {
            if (partnerIdentity is { } remote && TextMask.IsSocialLabel(caption, remote.Name, remote.World))
                return remote;
            return ownIdentity is { } local && TextMask.IsSocialLabel(caption, local.Name, local.World) ? local : null;
        }, depth: 0);
    }

    private void RefreshLabel(AtkUnitBase* addon, AtkTextNode* node, Character identity)
    {
        var key = (nint)node;
        ReadOnlySpan<byte> input = node->NodeText.AsSpan();
        var current = mask;
        var owned = rows.TryGetValue(key, out var saved) && saved.Addon == (nint)addon &&
            (nint)(byte*)node->OriginalTextPointer == saved.Replacement;
        if (owned)
        {
            var row = saved!;
            if (ReferenceEquals(row.Mask, current))
                return;
            input = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)row.Original);
            text.SetLabel(node, (CStringPointer)(byte*)row.Original);
        }
        rows.Remove(key);

        if (current == null)
            return;

        var parsed = SeString.Parse(input);
        var replacement = RewriteCaption(current, parsed, identity);
        if (replacement == null)
            return;

        ApplyLabel(addon, node, input, replacement, current);
    }

    private void ApplyLabel(AtkUnitBase* addon, AtkTextNode* node, ReadOnlySpan<byte> input,
        SeString replacement, TextMask current, CompanyInfo? company = null)
    {
        var sourcePointer = text.CacheLabel(input.ToArray());
        var replacementPointer = text.CacheLabel(replacement.Encode());
        if (sourcePointer == 0 || replacementPointer == 0)
            return;

        text.SetLabel(node, (CStringPointer)(byte*)replacementPointer);
        rows[(nint)node] = new Row((nint)addon, current, sourcePointer, replacementPointer, company);
    }

    internal nint RewriteSetText(AtkUnitBase* addon, AtkTextNode* node, ReadOnlySpan<byte> addonName,
        ReadOnlySpan<byte> input, TextMask current)
    {
        var estate = IsEstateAddon(addonName);
        var caption = SeString.Parse(input);
        if (ResolveRoster(caption, estate || addonName.SequenceEqual("FriendList"u8), estate) is not { } identity ||
            RewriteCaption(current, caption, identity) is not { } replacement)
            return 0;

        return TrackReplacement(addon, node, input, current, replacement);
    }

    internal nint RewriteBannerSetText(AtkUnitBase* addon, AtkTextNode* node, ReadOnlySpan<byte> input, TextMask current) =>
        RewriteFriendNotice(SeString.Parse(input), current) is { } replacement
            ? TrackReplacement(addon, node, input, current, replacement) : 0;

    private nint TrackReplacement(AtkUnitBase* addon, AtkTextNode* node, ReadOnlySpan<byte> input,
        TextMask current, SeString replacement)
    {
        var original = text.CacheLabel(input.ToArray());
        var pointer = text.CacheLabel(replacement.Encode());
        if (original == 0 || pointer == 0)
            return 0;
        rows[(nint)node] = new Row((nint)addon, current, original, pointer);
        return pointer;
    }

    private static SeString? RewriteCaption(TextMask current, SeString parsed, Character identity)
    {
        var alias = identity.Name == current.Name && identity.WorldId == current.WorldId
            ? current.DisplayName : current.FindPlayerAlias(identity.Name, identity.World);
        var displayWorld = identity.DisplayWorld ?? identity.World;
        var replacement = alias == null ? null : TextMask.RewriteSocialLabel(parsed, identity.Name, displayWorld, alias);
        if (current.HasSocialWorldSuffix(parsed, identity.Name))
            replacement = current.RewriteWorldHud(replacement ?? parsed) ?? replacement;
        return replacement;
    }

    private bool TryReadIdentity(ulong contentId, ushort homeWorld, string name, out Character identity)
    {
        if (homeWorld == 0 || name.Length == 0 || !data.GetExcelSheet<World>().TryGetRow(homeWorld, out var row))
        {
            identity = default;
            return false;
        }
        identity = new Character(contentId, homeWorld, name, row.Name.ExtractText());
        return true;
    }

    private void OnFinalize(AddonEvent type, AddonArgs args)
    {
        var addon = args.Addon.Address;
        companyHeaders.Remove(addon);
        if (cardWorldIcon?.Addon == addon)
        {
            cardWorldIcon = null;
            cardIconHiddenForDraw = false;
        }
        foreach (var item in rows.Where(row => row.Value.Addon == addon).ToArray())
            rows.Remove(item.Key);
    }

    public void Dispose()
    {
        toast.Toast -= OnToast;
        toast.QuestToast -= OnQuestToast;
        toast.ErrorToast -= OnErrorToast;
        chat.LogMessage -= OnFriendLog;
        lifecycle.UnregisterListener(AddonEvent.PostRequestedUpdate, OnDraw);
        lifecycle.UnregisterListener(AddonEvent.PreDraw, OnDraw);
        lifecycle.UnregisterListener(AddonEvent.PostDraw, "CharaCard", AfterCharaCardDraw);
        lifecycle.UnregisterListener(AddonEvent.PostDraw, CompanyHeaderAddons, AfterCompanyHeaderDraw);
        lifecycle.UnregisterListener(AddonEvent.PreFinalize, OnFinalize);
        mask = null;
        foreach (var name in AddonNames)
            Refresh(gameGui.GetAddonByName<AtkUnitBase>(name));
        companyHeaders.Clear();
        rows.Clear();
    }
}
