using System.Text;
using System.Text.RegularExpressions;
using Lumina.Text.ReadOnly;

namespace ReNamer;

internal sealed class PlayerMessageTemplate
{
    internal const string Player = "ReNamerPlayerSlot";
    internal const string Group = "ReNamerGroupSlot";
    private const string Grammar = "ReNamerGrammarSlot";
    private readonly Regex expression;

    private PlayerMessageTemplate(string pattern) =>
        expression = new Regex(pattern, RegexOptions.Singleline | RegexOptions.NonBacktracking);

    internal static PlayerMessageTemplate? Create(string template)
    {
        var playerPosition = template.IndexOf(Player, StringComparison.Ordinal);
        if (playerPosition < 0 || template.IndexOf(Player, playerPosition + Player.Length, StringComparison.Ordinal) >= 0)
            return null;

        var pattern = Regex.Escape(template)
            .Replace(Player, "(?<player>.+?)", StringComparison.Ordinal)
            .Replace(Group, ".*?", StringComparison.Ordinal)
            .Replace(Grammar, @"[^\s]*?", StringComparison.Ordinal);
        return new PlayerMessageTemplate($@"\A{pattern}\z");
    }

    internal static PlayerMessageTemplate? CreateFromFirstPlayerMacro(ReadOnlySeString value)
    {
        var template = new StringBuilder();
        var seenPlayer = false;
        foreach (var payload in value)
        {
            if (payload.Type == ReadOnlySePayloadType.Text)
                template.Append(Encoding.UTF8.GetString(payload.Body.Span));
            else if (payload.Type == ReadOnlySePayloadType.Macro)
            {
                template.Append(seenPlayer ? Grammar : Player);
                seenPlayer = true;
            }
        }
        return Create(template.ToString());
    }

    internal (int Start, int Length)? FindPlayer(string text)
    {
        if (text.Length is 0 or > 2048)
            return null;

        var player = expression.Match(text).Groups["player"];
        return player.Success ? (player.Index, player.Length) : null;
    }

    internal static (int Start, int Length)? FindUniquePlayer(string text, string player, string group)
    {
        if (player.Length == 0 || group.Length == 0 || text.Length > 2048)
            return null;

        var start = text.IndexOf(player, StringComparison.Ordinal);
        var groupStart = text.IndexOf(group, StringComparison.Ordinal);
        if (start < 0 || groupStart < 0 || text.IndexOf(player, start + 1, StringComparison.Ordinal) >= 0 ||
            start < groupStart + group.Length && groupStart < start + player.Length)
            return null;

        return (start, player.Length);
    }
}
