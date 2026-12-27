using System.Text;
using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;

namespace ReNamer;

internal sealed class TextMask(string name, string world, uint worldId, ulong objectId, Configuration config)
{
    private static readonly byte[] LinkEnd = RawPayload.LinkTerminator.Encode();
    private readonly byte[] nameBytes = Encoding.UTF8.GetBytes(name);
    private readonly byte[] worldBytes = Encoding.UTF8.GetBytes(world);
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
    public string DisplayName { get; } = config.Hide ? "" :
        string.Join(" ", new[] { Part(config.FirstName), Part(config.LastName) }
            .Select(part => part.Replace(" ", "")).Where(part => part.Length != 0));
    private string DisplayWorld { get; } = config.Hide ? "" : Part(config.World);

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
        if (bytes.IndexOf(nameBytes) >= 0 || (worldBytes.Length != 0 && bytes.IndexOf(worldBytes) >= 0))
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

    internal static bool IsSocialLabel(SeString source, string name, string homeWorld)
    {
        var label = source.TextValue.AsSpan().Trim();
        if (!label.StartsWith(name, StringComparison.Ordinal))
            return false;
        var suffix = label[name.Length..].Trim();
        if (suffix.IsEmpty)
            return true;
        if (TryGetWorldSuffix(suffix, out var world))
            return world.Equals(homeWorld, StringComparison.OrdinalIgnoreCase);
        if (suffix.Length > 2 && suffix[0] == '(' && suffix[^1] == ')')
            return suffix[1..^1].Trim().Equals(homeWorld, StringComparison.OrdinalIgnoreCase);

        // A world icon may be represented as a separate payload with no text value.
        return suffix.Equals(homeWorld, StringComparison.OrdinalIgnoreCase) &&
            source.Payloads.Any(payload => payload is IconPayload);
    }

    internal static SeString? RewriteSocialLabel(SeString source, string name, string homeWorld, string alias)
    {
        if (name == alias || !IsSocialLabel(source, name, homeWorld))
            return null;

        var replaced = false;
        return RewriteTextPayloads(source, text =>
        {
            var start = text.Length - text.AsSpan().TrimStart().Length;
            if (replaced || !text.AsSpan(start).StartsWith(name, StringComparison.Ordinal))
                return null;
            replaced = true;
            return string.Concat(text.AsSpan(0, start), alias, text.AsSpan(start + name.Length));
        });
    }

    internal string? RewriteWorldOnly(string text) => RewritePlain(text, matchName: false, worldNeedsMarker: false,
        linkedAlias: null, allowQualifiedAliases: false);

    internal SeString? RewriteWorldOnly(SeString source) => RewriteTextPayloads(source, RewriteWorldOnly);

    internal static SeString? RewritePartyLabel(SeString source, PlayerAlias? member, TextMask current)
    {
        PlayerAlias[] names = [];
        if (member != null)
        {
            var split = member.Name.IndexOf(' ');
            if (split > 0 && split < member.Name.Length - 1)
            {
                var first = member.Name[..split];
                var last = member.Name[(split + 1)..];
                names =
                [
                    member,
                    member with { Name = $"{first} {last[0]}." },
                    member with { Name = $"{first[0]}. {last}" },
                    member with { Name = $"{first[0]}. {last[0]}." },
                ];
            }
            else
            {
                names = [member];
            }
        }

        return RewriteTextPayloads(source, text =>
        {
            var label = text;
            foreach (var name in names)
            {
                if (RewritePetOwner(text, name) is { } replaced)
                {
                    label = replaced;
                    break;
                }
            }

            return current.RewritePlain(label, matchName: false, worldNeedsMarker: false,
                linkedAlias: null, allowQualifiedAliases: false) ?? (label != text ? label : null);
        });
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
        PlayerAlias? linkedAlias, bool allowQualifiedAliases)
    {
        StringBuilder? result = null;
        var copied = 0;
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
            else if (DisplayWorld != World && Matches(tail, World) &&
                ((index > 0 && IsWorldMarker(text[index - 1])) ||
                    (!worldNeedsMarker && text.AsSpan().Trim().SequenceEqual(World))))
            {
                // В режиме скрытия убираем и разделитель перед названием мира.
                var removeMarker = DisplayWorld.Length == 0 && index > 0 && IsWorldMarker(text[index - 1]);
                Replace(index - (removeMarker ? 1 : 0), World.Length + (removeMarker ? 1 : 0), DisplayWorld);
                index += World.Length - 1;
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
