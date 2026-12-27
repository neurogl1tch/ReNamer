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
    private TextMask? mask;
    private bool reportedError;
    private bool reportedLimit;

    public UiTextHook(IGameInteropProvider interop, IFramework framework, IPluginLog log)
    {
        this.framework = framework;
        this.log = log;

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
                if (current.MightMatch(span) && IsInScope(node, current.Config))
                    replacement = GetReplacement(span, current);
            }
            catch (Exception exception)
            {
                if (!reportedError)
                {
                    reportedError = true;
                    log.Error(exception, "Ошибка при подмене текста интерфейса ReNamer.");
                }
            }
        }

        hook.Original(node, replacement == 0 ? text : (CStringPointer)(byte*)replacement);
    }

    private static bool IsInScope(AtkTextNode* node, Configuration config)
    {
        var manager = RaptureAtkUnitManager.Instance();
        if (manager == null)
            return false;

        var addon = manager->GetAddonByNode((AtkResNode*)node);
        if (addon == null)
            return false;

        var name = addon->Name;
        var zero = name.IndexOf((byte)0);
        var addonName = zero < 0 ? name : name[..zero];
        if (addonName.SequenceEqual("_NamePlate"u8) || addonName.StartsWith("ChatLog"u8) ||
            addonName.StartsWith("ContextMenu"u8))
            return false;

        for (var parent = ((AtkResNode*)node)->ParentNode; parent != null; parent = parent->ParentNode)
        {
            if ((int)parent->Type >= 1000 && parent->GetAsAtkComponentTextInput() != null)
                return false;
        }

        var party = addonName.SequenceEqual("_PartyList"u8) || addonName.StartsWith("_AllianceList"u8) ||
            addonName.SequenceEqual("PartyMemberList"u8);
        return party ? config.Party : config.OtherUi;
    }

    private nint GetReplacement(ReadOnlySpan<byte> span, TextMask current)
    {
        var formatted = span.Contains((byte)2);
        var key = formatted ? Convert.ToBase64String(span) : Encoding.UTF8.GetString(span);
        // Один и тот же ключ не должен обозначать обычный текст и бинарную SeString.
        if (formatted)
            key = "\0" + key;
        if (inputs.TryGetValue(key, out var cached))
            return cached;

        byte[]? bytes;
        if (formatted)
        {
            bytes = current.Rewrite(SeString.Parse(span), chat: false)?.Encode();
        }
        else
        {
            var value = current.RewritePlain(key);
            bytes = value == null ? null : Encoding.UTF8.GetBytes(value);
        }

        var pointer = bytes == null ? 0 : GetPersistentPointer(bytes);
        if (inputs.Count >= 512)
            inputs.Clear();
        if (key.Length <= 4096)
            inputs[key] = pointer;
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
                    log.Warning("Кэш ReNamer заполнен. Для новых подписей потребуется перезапустить игру.");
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

    public void Dispose()
    {
        hook.Disable();
        hook.Dispose();
        SetMask(null);
    }
}
