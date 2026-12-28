using System.Runtime.InteropServices;
using System.Text;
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
    private readonly Dictionary<string, nint> buffers;
    private readonly Dictionary<string, nint> inputs = new(StringComparer.Ordinal);
    private readonly Hook<AtkTextNode.Delegates.SetText> hook;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly CompanyContext companyContext;
    private readonly IObjectTable objects;
    private readonly ITargetManager targets;
    private TextMask? mask;
    internal SocialListMask? SocialLists { private get; set; }
    private bool reportedError;
    private bool reportedLimit;

    public UiTextHook(IGameInteropProvider interop, IFramework framework, IPluginLog log,
        CompanyContext companyContext, IObjectTable objects, ITargetManager targets)
    {
        this.framework = framework;
        this.log = log;
        this.companyContext = companyContext;
        this.objects = objects;
        this.targets = targets;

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
        }
        catch
        {
            hook.Dispose();
            throw;
        }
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
        hook.Disable();
        hook.Dispose();
        SetMask(null);
    }
}
