using System.Text;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;

namespace ReNamer;

internal sealed class CompanyMasks
{
    private readonly CompanyAlias[] rules;
    private readonly PlayerCompanyAlias[] personalRules;
    private readonly byte[][] tokens;

    public CompanyMasks(CompanyAlias[]? entries, PlayerCompanyAlias[]? personalEntries = null)
    {
        rules = (entries ?? []).OfType<CompanyAlias>().Where(IsValid).ToArray();
        personalRules = (personalEntries ?? []).OfType<PlayerCompanyAlias>().Where(IsValid).ToArray();
        tokens = rules.Where(rule => !string.IsNullOrEmpty(rule.DisplayTag)).Select(rule => rule.Tag).Distinct(StringComparer.Ordinal)
            .Select(Encoding.UTF8.GetBytes).ToArray();
        HasNameRules = rules.Any(rule => !string.IsNullOrEmpty(rule.DisplayCompanyName));
    }

    public bool MightMatch(ReadOnlySpan<byte> text)
    {
        foreach (var token in tokens)
        {
            if (text.IndexOf(token) >= 0)
                return true;
        }

        return false;
    }

    public bool HasTag(string tag)
    {
        foreach (var rule in rules)
        {
            if (rule.Tag == tag && !string.IsNullOrEmpty(rule.DisplayTag))
                return true;
        }

        return false;
    }

    public bool HasPersonalRules => personalRules.Length != 0;
    public bool HasRules => rules.Length != 0 || HasPersonalRules;
    public bool HasNameRules { get; }

    public string? FindTagForPlayer(string tag, string playerName, string world)
    {
        var personal = FindPersonal(playerName, world);
        if (personal is { DisplayTag.Length: > 0 })
            return personal.DisplayTag;
        return Find(world, tag) is { DisplayTag.Length: > 0 } rule ? rule.DisplayTag : null;
    }

    private PlayerCompanyAlias? FindPersonal(string playerName, string world)
    {
        foreach (var rule in personalRules)
        {
            if (SamePlayer(rule, playerName, world))
                return rule;
        }

        return null;
    }

    public static bool SamePlayer(PlayerCompanyAlias rule, string name, string world) =>
        rule.PlayerName == name && string.Equals(rule.HomeWorld, world, StringComparison.OrdinalIgnoreCase);

    public CompanyAlias? Find(string homeWorld, string tag)
    {
        CompanyAlias? found = null;
        foreach (var rule in rules)
        {
            if (!string.Equals(rule.HomeWorld, homeWorld, StringComparison.OrdinalIgnoreCase) || rule.Tag != tag)
                continue;

            if (found != null)
                return null;
            found = rule;
        }

        return found;
    }

    public static bool IsValid(CompanyAlias rule) =>
        IsField(rule.HomeWorld) && IsField(rule.Tag) &&
        (string.IsNullOrEmpty(rule.DisplayTag) || IsField(rule.DisplayTag)) &&
        (string.IsNullOrEmpty(rule.DisplayCompanyName) || IsField(rule.DisplayCompanyName)) &&
        (!string.IsNullOrEmpty(rule.DisplayTag) || !string.IsNullOrEmpty(rule.DisplayCompanyName));

    public static bool IsValid(PlayerCompanyAlias rule) =>
        IsField(rule.PlayerName) && rule.PlayerName.IndexOf(' ') is > 0 &&
        rule.PlayerName.IndexOf(' ') < rule.PlayerName.Length - 1 &&
        rule.PlayerName.IndexOf(' ') == rule.PlayerName.LastIndexOf(' ') && IsField(rule.HomeWorld) &&
        IsField(rule.DisplayTag);

    private static bool IsField(string? value) =>
        value is { Length: > 0 and <= 128 } &&
        value.AsSpan().Trim().SequenceEqual(value) && !value.Any(char.IsControl);

    public static SeString? RewriteName(SeString caption, string companyName, string displayName)
    {
        if (companyName.Length == 0 || displayName.Length == 0 || companyName == displayName)
            return null;

        var label = TextMask.SocialText(caption);
        var field = label.AsSpan().Trim();
        if (field.SequenceEqual(companyName))
        {
            var start = label.Length - label.AsSpan().TrimStart().Length;
            return TextMask.ReplaceSocialName(caption, start, start + field.Length, displayName);
        }
        return null;
    }

    public static byte[]? Rewrite(ReadOnlySpan<byte> source, string originalTag, string displayTag, string companyName)
    {
        if (!source.Contains((byte)2))
        {
            var value = RewriteLabel(Encoding.UTF8.GetString(source), originalTag, displayTag, companyName);
            return value == null ? null : Encoding.UTF8.GetBytes(value);
        }

        var formatted = SeString.Parse(source);
        var changed = false;
        for (var index = 0; index < formatted.Payloads.Count; index++)
        {
            if (formatted.Payloads[index] is TextPayload { Text: { } text } &&
                RewriteLabel(text, originalTag, displayTag, companyName) is { } value)
            {
                formatted.Payloads[index] = new TextPayload(value);
                changed = true;
            }
        }

        return changed ? formatted.Encode() : null;
    }

    public static string? RewriteLabel(string text, string originalTag, string displayTag, string companyName)
    {
        var field = text.AsSpan().Trim();
        if (field.IsEmpty || displayTag.Length == 0 || field.SequenceEqual(companyName))
            return null;

        if (companyName.Length != 0 && field.SequenceEqual(originalTag))
            return Replace(displayTag, keepQuotes: false);

        return field.Length > 2 && ((field[0] == '«' && field[^1] == '»') ||
                (field[0] == '<' && field[^1] == '>') || (field[0] == '《' && field[^1] == '》')) &&
            field[1..^1].SequenceEqual(originalTag) ? Replace(displayTag, keepQuotes: true) : null;

        string Replace(string value, bool keepQuotes)
        {
            var start = text.Length - text.AsSpan().TrimStart().Length;
            var end = text.AsSpan().TrimEnd().Length;
            var quoteCount = keepQuotes ? 1 : 0;
            return string.Concat(text.AsSpan(0, start + quoteCount), value, text.AsSpan(end - quoteCount));
        }
    }
}
