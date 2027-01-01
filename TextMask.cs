using System.Text;
using System.Globalization;
using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;

namespace ReNamer;

internal sealed class TextMask(string name, string world, uint worldId, ulong objectId, Configuration config,
    string visitedWorld = "", uint visitedWorldId = 0)
{
    private static readonly byte[] LinkEnd = RawPayload.LinkTerminator.Encode();
    private readonly byte[] nameBytes = Encoding.UTF8.GetBytes(name);
    private readonly byte[] worldBytes = Encoding.UTF8.GetBytes(config.MaskHomeWorld ? world : "");
    private readonly byte[] visitedWorldBytes = Encoding.UTF8.GetBytes(config.MaskVisitedWorld ? visitedWorld : "");
    private readonly PlayerAlias[] playerAliases = (config.PlayerAliases ?? [])
        .OfType<PlayerAlias>().Where(IsValidAlias).ToArray();
    private readonly byte[][] aliasNameBytes = (config.PlayerAliases ?? [])
        .OfType<PlayerAlias>().Where(IsValidAlias).Select(item => item.Name)
        .Distinct(StringComparer.Ordinal).Select(Encoding.UTF8.GetBytes).ToArray();

    public Configuration Config { get; } = config;
    public CompanyMasks Companies { get; } = new(config.CompanyAliases, config.PlayerCompanyAliases);
    public ulong ObjectId { get; } = objectId;
    public string Name { get; } = name;
    public string World { get; } = world;
    public uint WorldId { get; } = worldId;
    public string VisitedWorld { get; } = visitedWorld;
    public uint VisitedWorldId { get; } = visitedWorldId;
    public string DisplayName { get; } = config.Hide ? "" :
        string.Join(" ", new[] { Part(config.FirstName), Part(config.LastName) }
            .Select(part => part.Replace(" ", "")).Where(part => part.Length != 0));
    private const string DisplayWorld = "Hidden World";

    private bool ShouldMaskPlayerWorld(string homeWorld) => VisitedWorld.Length != 0 &&
        homeWorld.Equals(VisitedWorld, StringComparison.OrdinalIgnoreCase) ? Config.MaskVisitedWorld : Config.MaskHomeWorld;

    public bool HasPlayerAliases => playerAliases.Length != 0;

    public bool HasPlayerAlias(string playerName) =>
        Array.Exists(playerAliases, item => item.Name == playerName);

    public string? FindPlayerAlias(string playerName, string homeWorld) =>
        FindRule(playerName, homeWorld)?.Alias;

    private PlayerAlias? FindRule(string playerName, string homeWorld) =>
        Array.Find(playerAliases, item => item.Name == playerName &&
            string.Equals(item.HomeWorld, homeWorld, StringComparison.OrdinalIgnoreCase));

    public bool MightMatch(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IndexOf(nameBytes) >= 0 || (worldBytes.Length != 0 && bytes.IndexOf(worldBytes) >= 0) ||
            (visitedWorldBytes.Length != 0 && bytes.IndexOf(visitedWorldBytes) >= 0))
            return true;

        foreach (var aliasName in aliasNameBytes)
        {
            if (bytes.IndexOf(aliasName) >= 0)
                return true;
        }

        return false;
    }

    public SeString? Rewrite(SeString source, bool chat)
    {
        List<Payload>? output = null;
        PlayerPayload? player = null;
        PlayerAlias? linkedAlias = null;
        var linkIsLocal = false;
        for (var index = 0; index < source.Payloads.Count; index++)
        {
            var payload = source.Payloads[index];
            if (payload is PlayerPayload link)
            {
                player = link;
                linkIsLocal = link.PlayerName == Name && link.World.RowId == WorldId;
                linkedAlias = !linkIsLocal && HasPlayerAlias(link.PlayerName) && link.World.IsValid
                    ? FindRule(link.PlayerName, link.World.Value.Name.ExtractText())
                    : null;
            }
            else if (player != null && payload is RawPayload raw && raw.Encode().AsSpan().SequenceEqual(LinkEnd))
            {
                player = null;
                linkedAlias = null;
                linkIsLocal = false;
            }

            var result = payload;
            if (payload is TextPayload { Text: { } text })
            {
                // Ссылка хранит адрес игрока. Меняем только соседнюю видимую подпись.
                var replacement = RewritePlain(text, player == null || linkIsLocal, chat && player == null,
                    linkedAlias, allowQualifiedAliases: player == null);
                if (replacement != null)
                {
                    if (output == null)
                        output = source.Payloads.Take(index).ToList();
                    result = new TextPayload(replacement);
                }
            }

            output?.Add(result);
        }

        return output == null ? null : new SeString(output);
    }

    public static SeString? RewritePetOwner(SeString source, PlayerAlias owner)
        => RewriteTextPayloads(source, text => RewritePetOwner(text, owner));

    internal static bool IsSocialLabel(SeString source, string name, string homeWorld) =>
        IsSocialLabel(SocialText(source), name, homeWorld);

    private static bool IsSocialLabel(string label, string name, string homeWorld)
    {
        if (!TryReadSocialName(label, name, out _, out var end))
            return false;
        var suffix = TrimSocialDecoration(label.AsSpan(end));
        if (suffix.IsEmpty)
            return true;
        if (TryGetWorldSuffix(suffix, out var world))
            return world.Equals(homeWorld, StringComparison.OrdinalIgnoreCase);
        if (suffix.Length > 2 && ((suffix[0] == '(' && suffix[^1] == ')') ||
                (suffix[0] == '[' && suffix[^1] == ']') || (suffix[0] == '〈' && suffix[^1] == '〉') ||
                (suffix[0] == '<' && suffix[^1] == '>') || (suffix[0] == '«' && suffix[^1] == '»')))
            suffix = TrimSocialDecoration(suffix[1..^1]);

        // The game can insert the world icon as a payload or private-use glyph.
        return suffix.Equals(homeWorld, StringComparison.OrdinalIgnoreCase);
    }

    internal bool HasSocialWorldSuffix(SeString caption, string name)
    {
        var display = SocialText(caption);
        return TryReadSocialName(display, name, out _, out var end) && !TrimSocialDecoration(display.AsSpan(end)).IsEmpty &&
            (Config.MaskHomeWorld && World.Length != 0 && IsSocialLabel(caption, name, World) ||
                Config.MaskVisitedWorld && VisitedWorld.Length != 0 && IsSocialLabel(caption, name, VisitedWorld));
    }

    internal bool MightMatchSocialLabel(string label)
    {
        if (TryReadSocialName(label, Name, out _, out _) || ContainsMaskedWorld(label))
            return true;

        foreach (var rule in playerAliases)
        {
            if (TryReadSocialName(label, rule.Name, out _, out _))
                return true;
        }
        return false;
    }

    internal bool ContainsMaskedWorld(string label) =>
        (Config.MaskHomeWorld && World.Length != 0 && label.Contains(World, StringComparison.Ordinal)) ||
        (Config.MaskVisitedWorld && VisitedWorld.Length != 0 && label.Contains(VisitedWorld, StringComparison.Ordinal));

    internal bool IsMaskedWorld(ReadOnlySpan<char> label) =>
        (Config.MaskHomeWorld && World.Length != 0 && label.SequenceEqual(World)) ||
        (Config.MaskVisitedWorld && VisitedWorld.Length != 0 && label.SequenceEqual(VisitedWorld));

    internal static string SocialText(SeString source) =>
        string.Concat(source.Payloads.OfType<TextPayload>().Select(payload => payload.Text));

    internal static bool IsRosterDisplayOf(SeString visible, SeString original)
    {
        var prefix = TrimSocialDecoration(SocialText(visible).AsSpan());
        var fullName = TrimSocialDecoration(SocialText(original).AsSpan());
        if (!prefix.IsEmpty && prefix.SequenceEqual(fullName))
            return true;

        if (prefix.EndsWith("...", StringComparison.Ordinal))
            prefix = prefix[..^3];
        else if (prefix.EndsWith("…", StringComparison.Ordinal))
            prefix = prefix[..^1];
        else
            return false;

        prefix = prefix.TrimEnd();
        return prefix.Length >= 3 && fullName.StartsWith(prefix, StringComparison.Ordinal);
    }

    internal static bool TryReadSocialName(string label, string name, out int start, out int end)
    {
        start = 0;
        end = 0;
        if (name.Length == 0)
            return false;
        while (start < label.Length && IsSocialDecoration(label[start]))
            start++;

        var offset = start;
        foreach (var character in name)
        {
            while (offset < label.Length && char.GetUnicodeCategory(label[offset]) == UnicodeCategory.Format)
                offset++;
            if (offset >= label.Length)
                return false;
            if (character == ' ' && char.IsWhiteSpace(label[offset]))
            {
                do { offset++; } while (offset < label.Length && char.IsWhiteSpace(label[offset]));
            }
            else if (label[offset++] != character)
            {
                return false;
            }
        }

        end = offset;
        return offset == label.Length || !IsWord(label[offset]);
    }

    private static bool IsSocialDecoration(char c) => char.IsWhiteSpace(c) ||
        char.GetUnicodeCategory(c) is UnicodeCategory.PrivateUse or UnicodeCategory.Format;

    private static ReadOnlySpan<char> TrimSocialDecoration(ReadOnlySpan<char> text)
    {
        while (!text.IsEmpty && IsSocialDecoration(text[0]))
            text = text[1..];
        while (!text.IsEmpty && IsSocialDecoration(text[^1]))
            text = text[..^1];
        return text;
    }

    internal PlayerAlias? FindResidentAlias(SeString caption, string buildingWorld)
    {
        if (string.Equals(buildingWorld, World, StringComparison.OrdinalIgnoreCase) && IsSocialLabel(caption, Name, World))
            return new PlayerAlias(Name, World, DisplayName);

        foreach (var rule in playerAliases)
        {
            if (string.Equals(buildingWorld, rule.HomeWorld, StringComparison.OrdinalIgnoreCase) &&
                IsSocialLabel(caption, rule.Name, rule.HomeWorld))
                return rule;
        }
        return null;
    }

    internal static SeString? RewriteSocialLabel(SeString source, string name, string homeWorld, string alias)
    {
        if (name == alias || !IsSocialLabel(source, name, homeWorld) ||
            !TryReadSocialName(SocialText(source), name, out var start, out var end))
            return null;

        return ReplaceSocialName(source, start, end, alias);
    }

    internal static SeString? ReplaceSocialName(SeString source, int start, int end, string alias)
    {
        var position = 0;
        return RewriteTextPayloads(source, text =>
        {
            var segmentStart = position;
            position += text.Length;
            if (position <= start || segmentStart >= end)
                return null;
            var first = Math.Max(0, start - segmentStart);
            var last = Math.Min(text.Length, end - segmentStart);
            return string.Concat(text.AsSpan(0, first), segmentStart <= start ? alias : "",
                text.AsSpan(last));
        });
    }

    internal static SeString? RewriteBoundRosterLabel(SeString source, string name, string world, string alias)
    {
        var label = SocialText(source);
        if (FindBoundRosterName(label, name, world) is not { } range)
            return null;
        return label.AsSpan(range.Start, range.End - range.Start).SequenceEqual(alias)
            ? null : ReplaceSocialName(source, range.Start, range.End, alias);
    }

    internal SeString? RewritePlayerAndWorld(SeString caption, int slotStart, string label,
        string name, string world, string alias)
    {
        if (FindBoundRosterName(label, name, world) is not { } range)
            return null;

        var worldOffset = world.Length == 0 ? -1 : label.AsSpan(range.End).IndexOf(world, StringComparison.OrdinalIgnoreCase);
        if (worldOffset >= 0 && ShouldMaskPlayerWorld(world))
        {
            var worldStart = slotStart + range.End + worldOffset;
            caption = ReplaceSocialName(caption, worldStart, worldStart + world.Length, DisplayWorld) ?? caption;
        }

        return ReplaceSocialName(caption, slotStart + range.Start, slotStart + range.End, alias);
    }

    internal SeString? RewriteCharaCardLabel(SeString caption, string name, string world)
    {
        if (name.Length == 0 || world.Length == 0)
            return null;

        var alias = name == Name && world == World ? DisplayName : FindPlayerAlias(name, world);
        var label = SocialText(caption);
        var worldStart = label.IndexOf(world, StringComparison.OrdinalIgnoreCase);
        if ((IsMaskedWorld(world) || alias != null && ShouldMaskPlayerWorld(world)) && worldStart >= 0 &&
            HasOnlyRosterDecorations(label.AsSpan(0, worldStart)) &&
            HasOnlyRosterDecorations(label.AsSpan(worldStart + world.Length)))
        {
            return ReplaceSocialName(caption, worldStart, worldStart + world.Length, DisplayWorld);
        }

        return alias == null ? null :
            RewritePlayerAndWorld(caption, 0, label, name, world, alias);
    }

    internal SeString? RewriteCharaCardWorld(SeString caption, string name, string world)
    {
        if (world.Length == 0 || !IsMaskedWorld(world) &&
            (FindPlayerAlias(name, world) == null || !ShouldMaskPlayerWorld(world)))
            return null;

        var label = SocialText(caption);
        var offset = 0;
        while (label.AsSpan(offset).IndexOf(world, StringComparison.OrdinalIgnoreCase) is var match && match >= 0)
        {
            var start = offset + match;
            var end = start + world.Length;
            if ((start == 0 || !IsWord(label[start - 1])) && (end == label.Length || !IsWord(label[end])))
                // В отдельной строке карточки скрываем подпись целиком, включая дата-центр.
                return ReplaceSocialName(caption, 0, label.Length, DisplayWorld);
            offset = end;
        }

        return null;
    }

    internal static (int Start, int End)? FindBoundRosterName(string label, string name, string world)
    {
        var full = Find(name);
        var space = name.IndexOf(' ');
        if (full != null || space <= 0 || space >= name.Length - 1)
            return full;

        var first = name[..space];
        var last = name[(space + 1)..];
        return Find($"{first} {last[0]}.") ?? Find($"{first[0]}. {last}") ?? Find($"{first[0]}. {last[0]}.");

        (int Start, int End)? Find(string candidate)
        {
            if (TryReadSocialName(label, candidate, out var start, out var end) &&
                IsSocialLabel(label, candidate, world))
                return (start, end);

            start = label.IndexOf(candidate, StringComparison.OrdinalIgnoreCase);
            if (start < 0 || !HasOnlyRosterDecorations(label.AsSpan(0, start)))
                return null;

            // These labels are bound to a verified roster entry and may include a status glyph.
            end = start + candidate.Length;
            if (HasOnlyRosterDecorations(label.AsSpan(end)))
                return (start, end);
            // A cross-world icon may be a separate payload and absent from the plain text.
            if (world.Length != 0 && TrimSocialDecoration(label.AsSpan(end)).Equals(world, StringComparison.OrdinalIgnoreCase))
                return (start, end);
            var qualified = string.Concat(candidate, label.AsSpan(end));
            return IsSocialLabel(qualified, candidate, world) ? (start, end) : null;
        }
    }

    private static bool HasOnlyRosterDecorations(ReadOnlySpan<char> text)
    {
        foreach (var character in text)
        {
            if (!IsSocialDecoration(character) && char.GetUnicodeCategory(character) is not
                (UnicodeCategory.Control or UnicodeCategory.OtherSymbol or UnicodeCategory.MathSymbol or
                UnicodeCategory.OpenPunctuation or UnicodeCategory.ClosePunctuation or UnicodeCategory.OtherPunctuation))
                return false;
        }
        return true;
    }

    internal string? RewriteWorldOnly(string text) => RewritePlain(text, matchName: false, worldNeedsMarker: false,
        linkedAlias: null, allowQualifiedAliases: false);

    internal SeString? RewriteWorldOnly(SeString source) => RewriteTextPayloads(source, RewriteWorldOnly);

    internal string? RewriteSocialWorldField(string text) => IsMaskedWorld(text.AsSpan().Trim())
        ? RewriteWorldOnly(text) : null;

    internal SeString? RewriteSocialWorldField(SeString source) => IsMaskedWorld(source.TextValue.AsSpan().Trim())
        ? RewriteWorldOnly(source) : null;

    internal SeString? RewriteWorldHud(SeString source) => RewriteTextPayloads(source, text =>
        RewritePlain(text, matchName: false, worldNeedsMarker: false,
            linkedAlias: null, allowQualifiedAliases: false, embeddedWorld: true));

    internal static SeString? RewritePartyLabel(SeString source, PlayerAlias? member, TextMask current)
    {
        var label = SocialText(source);
        var renamed = member != null && member.Name != member.Alias &&
            FindPartyName(label, member.Name, member.HomeWorld) is { } range
            ? ReplaceSocialName(source, range.Start, range.End, member.Alias) : null;
        return current.RewriteWorldOnly(renamed ?? source) ?? renamed;
    }

    internal SeString? RewriteTargetLabel(SeString source, string name, string home, string displayedWorld,
        string? alias, string companyTag, bool tagOnly)
    {
        var label = SocialText(source);
        var tag = FindTargetTag(label, companyTag);
        var displayTag = tag != null ? Companies.FindTagForPlayer(companyTag, name, home) : null;
        if (tagOnly)
        {
            return tag is { } field && displayTag != null && displayTag != companyTag &&
                label.AsSpan().Trim().SequenceEqual(label.AsSpan(field.Start - 1, field.End - field.Start + 2))
                ? ReplaceSocialName(source, field.Start, field.End, displayTag) : null;
        }

        // В обычном таргете имя и тег FC могут находиться в одной строке.
        // Убираем тег только из строки для поиска, сохраняя исходные позиции имени и форматирование HUD.
        var nameLabel = tag is { } suffix ? label.Remove(suffix.Start - 1, suffix.End - suffix.Start + 2) : label;
        var range = FindPartyName(nameLabel, name, home) ??
            (displayedWorld != home ? FindPartyName(nameLabel, name, displayedWorld) : null);
        if (range == null || tag is { } trailing && range.Value.End >= trailing.Start)
            return null;

        SeString? renamed = null;
        if (tag is { } company && displayTag != null && displayTag != companyTag)
            renamed = ReplaceSocialName(source, company.Start, company.End, displayTag);
        if (alias != null && alias != name)
            renamed = ReplaceSocialName(renamed ?? source, range.Value.Start, range.Value.End, alias) ?? renamed;
        return RewriteWorldOnly(renamed ?? source) ?? renamed;
    }

    private static (int Start, int End)? FindTargetTag(string label, string tag)
    {
        if (tag.Length == 0)
            return null;

        for (var start = 1; start < label.Length - tag.Length; start++)
        {
            var closing = label[start - 1] switch { '<' => '>', '«' => '»', '《' => '》', '‹' => '›', '〈' => '〉', _ => '\0' };
            if (closing != '\0' && label[start + tag.Length] == closing &&
                label.AsSpan(start, tag.Length).SequenceEqual(tag))
                return (start, start + tag.Length);
        }
        return null;
    }

    internal static (int Start, int End)? FindPartyName(string label, string name, string world)
    {
        var trimmed = TrimSocialDecoration(label.AsSpan());
        var offset = label.AsSpan().IndexOf(trimmed, StringComparison.Ordinal);
        if (trimmed.StartsWith("Lv", StringComparison.Ordinal) && trimmed.Length > 2 && char.IsAsciiDigit(trimmed[2]))
        {
            var levelEnd = 3;
            while (levelEnd < trimmed.Length && char.IsAsciiDigit(trimmed[levelEnd]))
                levelEnd++;

            var rest = trimmed[levelEnd..].TrimStart();
            offset += trimmed.Length - rest.Length;
            trimmed = rest;
        }

        return FindBoundRosterName(trimmed.ToString(), name, world) is { } range
            ? (offset + range.Start, offset + range.End) : null;
    }

    private static SeString? RewriteTextPayloads(SeString source, Func<string, string?> rewrite)
    {
        List<Payload>? output = null;
        for (var index = 0; index < source.Payloads.Count; index++)
        {
            var payload = source.Payloads[index];
            if (payload is TextPayload { Text: { } text } && rewrite(text) is { } replacement)
            {
                output ??= source.Payloads.Take(index).ToList();
                payload = new TextPayload(replacement);
            }
            output?.Add(payload);
        }

        return output == null ? null : new SeString(output);
    }

    public static string? RewritePetOwner(string text, PlayerAlias owner)
    {
        if (owner.Name == owner.Alias || owner.Name.Length == 0)
            return null;

        var offset = 0;
        while (offset < text.Length)
        {
            var index = text.IndexOf(owner.Name, offset, StringComparison.Ordinal);
            if (index < 0)
                return null;

            var end = index + owner.Name.Length;
            var tail = text.AsSpan(end);
            var possessive = tail.Length >= 2 && tail[0] is '\'' or '’' && tail[1] == 's' &&
                (tail.Length == 2 || !IsWord(tail[2]));
            if ((index == 0 || !IsWord(text[index - 1])) &&
                (tail.IsEmpty || !IsWord(tail[0]) || possessive) &&
                (!TryGetWorldSuffix(tail, out var world) ||
                    Matches(world, owner.HomeWorld, StringComparison.OrdinalIgnoreCase)))
                return string.Concat(text.AsSpan(0, index), owner.Alias, tail);

            offset = end;
        }

        return null;
    }

    public string? RewritePlain(string text, bool matchName = true, bool worldNeedsMarker = false) =>
        RewritePlain(text, matchName, worldNeedsMarker, linkedAlias: null, allowQualifiedAliases: true);

    private string? RewritePlain(string text, bool matchName, bool worldNeedsMarker,
        PlayerAlias? linkedAlias, bool allowQualifiedAliases, bool embeddedWorld = false)
    {
        StringBuilder? result = null;
        var copied = 0;
        var replaceBareWorld = !worldNeedsMarker && IsMaskedWorld(text.AsSpan().Trim());
        for (var index = 0; index < text.Length; index++)
        {
            var tail = text.AsSpan(index);
            if (index > 0 && IsWord(text[index - 1]))
                continue;

            if (matchName && DisplayName != Name && Matches(tail, Name) &&
                (!TryGetWorldSuffix(tail[Name.Length..], out var localWorld) ||
                    Matches(localWorld, World, StringComparison.OrdinalIgnoreCase)))
            {
                Replace(index, Name.Length, DisplayName);
                index += Name.Length - 1;
            }
            else if (GetAliasForText(tail, linkedAlias, allowQualifiedAliases) is { } entry)
            {
                Replace(index, entry.Name.Length, entry.Alias);
                index += entry.Name.Length - 1;
            }
            else if ((embeddedWorld || replaceBareWorld || (index > 0 && IsWorldMarker(text[index - 1]))) &&
                MatchWorld(tail) is { } matchedWorld)
            {
                Replace(index, matchedWorld.Length, DisplayWorld);
                index += matchedWorld.Length - 1;
            }
        }

        return result?.Append(text.AsSpan(copied)).ToString();

        void Replace(int start, int count, string value)
        {
            result ??= new StringBuilder(text.Length);
            result.Append(text.AsSpan(copied, start - copied)).Append(value);
            copied = start + count;
        }
    }

    private string? MatchWorld(ReadOnlySpan<char> tail)
    {
        if (Config.MaskHomeWorld && DisplayWorld != World && Matches(tail, World))
            return World;
        if (Config.MaskVisitedWorld && DisplayWorld != VisitedWorld && Matches(tail, VisitedWorld))
            return VisitedWorld;
        return null;
    }

    private PlayerAlias? GetAliasForText(ReadOnlySpan<char> tail, PlayerAlias? linkedAlias, bool allowQualified)
    {
        if (linkedAlias != null && Matches(tail, linkedAlias.Name) &&
            (!TryGetWorldSuffix(tail[linkedAlias.Name.Length..], out var linkedWorld) ||
                Matches(linkedWorld, linkedAlias.HomeWorld, StringComparison.OrdinalIgnoreCase)))
            return linkedAlias;

        // Без ссылки на игрока нужно явное имя мира: простое имя может принадлежать тёзке.
        if (allowQualified)
        {
            foreach (var entry in playerAliases)
            {
                if (Matches(tail, entry.Name) && TryGetWorldSuffix(tail[entry.Name.Length..], out var suffix) &&
                    Matches(suffix, entry.HomeWorld, StringComparison.OrdinalIgnoreCase))
                    return entry;
            }
        }

        return null;
    }

    private static bool TryGetWorldSuffix(ReadOnlySpan<char> tail, out ReadOnlySpan<char> world)
    {
        tail = tail.TrimStart();
        if (!tail.IsEmpty && IsWorldMarker(tail[0]))
        {
            world = tail[1..].TrimStart();
            return true;
        }

        world = default;
        return false;
    }

    private static bool Matches(ReadOnlySpan<char> tail, string value, StringComparison comparison = StringComparison.Ordinal) =>
        value.Length != 0 && tail.StartsWith(value, comparison) &&
        (tail.Length == value.Length || !IsWord(tail[value.Length]));

    private static bool IsWord(char value) =>
        char.IsLetterOrDigit(value) || char.IsSurrogate(value) || value is '\'' or '’' or '-' or '_';

    private static bool IsWorldMarker(char value) => value is '@' or (char)SeIconChar.CrossWorld;

    public static bool IsValidAlias(PlayerAlias entry)
    {
        var separator = entry.Name?.IndexOf(' ') ?? -1;
        return separator > 0 && separator < entry.Name!.Length - 1 &&
            separator == entry.Name.LastIndexOf(' ') && IsValidPart(entry.Name, 64) &&
            IsValidPart(entry.HomeWorld, 64) && IsValidPart(entry.Alias, 128);
    }

    private static bool IsValidPart(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength &&
        !value.Any(char.IsControl) && value.AsSpan().Trim().SequenceEqual(value);

    // Управляющие символы могут стать разделителями SeString или завершить буфер.
    private static string Part(string? value) =>
        new string((value ?? "").Where(character => !char.IsControl(character)).Take(128).ToArray()).Trim();
}
