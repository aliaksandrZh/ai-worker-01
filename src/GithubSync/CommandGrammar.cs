using System.Text.RegularExpressions;

namespace PiAgent.GithubSync;

/// <summary>
/// The command grammar (the worker loop's three commands — start, stop, resume; ADR-0007,
/// GLOSSARY "Command"): directives inside blockquotes, fenced/indented code blocks and inline code
/// are not usable; every directive LINE carries the bot login (case-sensitive, word-bounded,
/// only whitespace before it) and ≥1 space before the slash token. A comment may hold
/// several directives — one per line; each becomes its own command, and a directive's
/// trailing text rides with it (the /resume reply text).
/// </summary>
public static partial class CommandGrammar
{
    public sealed record Parsed(string Command, string TrailingContext);

    [GeneratedRegex(@"^ {0,3}(?:```+|~~~+)")]
    private static partial Regex FenceMarkerRegex();

    [GeneratedRegex("`[^`]*`")]
    private static partial Regex InlineCodeSpanRegex();

    [GeneratedRegex(@"^(?<prefix>.*?)(?<mention>\S+)\s+/(?<command>\S+)(?<trailing>.*)$")]
    private static partial Regex DirectiveRegex();

    /// <summary>Every directive line of the comment, in order. A directive line is any
    /// non-empty line outside code fences and blockquotes that carries the bot login
    /// (word-bounded) and matches the directive regex — text may precede the mention, but
    /// the command token must follow it; lines without the login are context.</summary>
    public static IReadOnlyList<Parsed> ParseAll(string body, string botLogin)
    {
        var masked = InlineCodeSpanRegex().Replace(body, m => new string(' ', m.Length));
        var lines = masked.Split('\n');

        var inFence = false;
        var commands = new List<Parsed>();

        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r');
            if (FenceMarkerRegex().IsMatch(line))
            {
                inFence = !inFence;
                continue;
            }

            if (inFence)
                continue;

            if (string.IsNullOrWhiteSpace(line))
                continue;

            if (line.TrimStart().StartsWith('>'))
                continue; // blockquote is not a directive

            if (!ContainsLogin(line, botLogin))
                continue; // a non-directive line (e.g. a paragraph under /plan) — not a command

            var match = DirectiveRegex().Match(line);
            if (!match.Success || !match.Groups["mention"].Value.Contains(botLogin, StringComparison.Ordinal))
                continue;

            commands.Add(new Parsed(
                match.Groups["command"].Value.ToLowerInvariant(),
                match.Groups["trailing"].Value.Trim()));
        }

        return commands;
    }

    /// <summary>The first directive (the historical single-command shape).</summary>
    public static Parsed? Parse(string body, string botLogin) =>
        ParseAll(body, botLogin).FirstOrDefault();

    private static bool ContainsLogin(string line, string botLogin) =>
        !string.IsNullOrEmpty(botLogin) &&
        Regex.IsMatch(line, $@"(?<!\w){Regex.Escape(botLogin)}(?!\w)");
}
