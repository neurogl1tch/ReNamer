using System.Text;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;

namespace ReNamer;

internal sealed class CompanyMasks
{
    private readonly CompanyAlias[] rules;
    private readonly byte[][] tokens;

    public CompanyMasks(CompanyAlias[]? entries)
    {
        rules = (entries ?? []).OfType<CompanyAlias>().Where(IsValid).ToArray();
        tokens = rules.SelectMany(rule => new[] { rule.Name, rule.Tag })
            .Where(value => value.Length != 0).Distinct(StringComparer.Ordinal)
            .Select(Encoding.UTF8.GetBytes).ToArray();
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
            if (rule.Tag == tag && rule.DisplayTag.Length != 0)
                return true;
        }

        return false;
    }

    public bool HasRules => rules.Length != 0;

    public CompanyAlias? Find(string homeWorld, string tag, string? name = null)
    {
        CompanyAlias? found = null;
        foreach (var rule in rules)
        {
            if (!string.Equals(rule.HomeWorld, homeWorld, StringComparison.OrdinalIgnoreCase) || rule.Tag != tag ||
                (name != null && rule.Name.Length != 0 && rule.Name != name))
                continue;

            if (found != null)
                return null;
            found = rule;
        }

        return found;
    }

    public static bool IsValid(CompanyAlias rule) =>
        IsField(rule.Name, allowEmpty: true) && IsField(rule.HomeWorld) && IsField(rule.Tag) &&
        IsField(rule.DisplayName, allowEmpty: true) && IsField(rule.DisplayTag, allowEmpty: true) &&
        (rule.DisplayName.Length != 0 || rule.DisplayTag.Length != 0) &&
        (rule.DisplayName.Length == 0 || rule.Name.Length != 0);

    private static bool IsField(string? value, bool allowEmpty = false) =>
        value != null && value.Length <= 128 && (allowEmpty || value.Length != 0) &&
        value.AsSpan().Trim().SequenceEqual(value) && !value.Any(char.IsControl);

    public static byte[]? Rewrite(ReadOnlySpan<byte> source, CompanyAlias rule)
    {
        if (!source.Contains((byte)2))
        {
            var value = RewriteLabel(Encoding.UTF8.GetString(source), rule);
            return value == null ? null : Encoding.UTF8.GetBytes(value);
        }

        var formatted = SeString.Parse(source);
        var changed = false;
        for (var index = 0; index < formatted.Payloads.Count; index++)
        {
            if (formatted.Payloads[index] is TextPayload { Text: { } text } &&
                RewriteLabel(text, rule) is { } value)
            {
                formatted.Payloads[index] = new TextPayload(value);
                changed = true;
            }
        }

        return changed ? formatted.Encode() : null;
    }

    public static string? RewriteLabel(string text, CompanyAlias rule)
    {
        var field = text.AsSpan().Trim();
        if (field.IsEmpty)
            return null;

        if (rule.DisplayName.Length != 0 && field.SequenceEqual(rule.Name))
            return Replace(rule.DisplayName, keepQuotes: false);
        if (rule.DisplayTag.Length == 0)
            return null;
        if (field.SequenceEqual(rule.Tag))
            return Replace(rule.DisplayTag, keepQuotes: false);

        return field.Length > 2 && ((field[0] == '«' && field[^1] == '»') ||
                (field[0] == '<' && field[^1] == '>') || (field[0] == '《' && field[^1] == '》')) &&
            field[1..^1].SequenceEqual(rule.Tag) ? Replace(rule.DisplayTag, keepQuotes: true) : null;

        string Replace(string value, bool keepQuotes)
        {
            var start = text.Length - text.AsSpan().TrimStart().Length;
            var end = text.AsSpan().TrimEnd().Length;
            var quoteCount = keepQuotes ? 1 : 0;
            return string.Concat(text.AsSpan(0, start + quoteCount), value, text.AsSpan(end - quoteCount));
        }
    }
}
