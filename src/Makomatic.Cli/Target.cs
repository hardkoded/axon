using System.Text.RegularExpressions;

namespace Makomatic.Cli;

/// <summary>
/// Finds the element a command acts on, in a snapshot taken by this run: the refs a snapshot hands out live in the
/// process that took it, so a target is named by what a snapshot prints, not by a ref from an earlier run.
/// </summary>
internal static partial class Target
{
    /// <summary>How many matches an ambiguous target lists.</summary>
    private const int Listed = 5;

    [GeneratedRegex("""^(?<role>[A-Za-z]+)\s+"(?<text>.*)"$""", RegexOptions.Singleline)]
    private static partial Regex RoleAndText();

    /// <summary>
    /// The node <paramref name="target"/> names: <c>#identifier</c>, <c>role "text"</c>, <c>"text"</c> or plain text
    /// (a node's name, description or placeholder as a snapshot prints it, in any letter case), or a role alone.
    /// <paramref name="nth"/> picks among several matches, counted from 1 in the order the snapshot prints them.
    /// Only an element with a ref can be acted on, so no other is a match.
    /// </summary>
    public static RawNode Find(RawSnapshot snapshot, string target, int? nth)
    {
        var matches = new List<RawNode>();
        var identified = target.StartsWith('#') && target.Length > 1;
        if (identified)
        {
            Collect(snapshot.Tree, node => node.NativeId == target[1..], matches);
        }
        else
        {
            if (RoleAndText().Match(target) is { Success: true } named)
            {
                var (role, text) = (named.Groups["role"].Value, Unescape(named.Groups["text"].Value));
                Collect(snapshot.Tree, node => node.Role.Equals(role, StringComparison.OrdinalIgnoreCase) && Says(node, text), matches);
            }

            // An element may itself be named `Open "Recent"`: what reads as a role and a text is tried as a text too.
            if (matches.Count == 0)
            {
                var text = target.Length >= 2 && target.StartsWith('"') && target.EndsWith('"') ? Unescape(target[1..^1]) : target;
                Collect(snapshot.Tree, node => Says(node, text), matches);
            }

            if (matches.Count == 0) Collect(snapshot.Tree, node => node.Role.Equals(target, StringComparison.OrdinalIgnoreCase), matches);
        }

        // A window read in part may hold the target, or a second match of it, in the part that was not read.
        var partial = snapshot.TimedOut || snapshot.RootUnread;
        if (matches.Count == 0)
        {
            if (snapshot.TimedOut) throw Failure.TimedOut($"reading the window to find {target}");
            if (snapshot.RootUnread) throw Failure.Refused(Codes.AppUnresponsive, $"the app did not answer while its window was read to find {target}");
            var cut = snapshot.Truncated ? " in the part of the window that was read (it is too large to read whole)" : "";
            throw Failure.Refused(Codes.ElementNotFound, $"no element matches {target}{cut}; run `makomatic snapshot` to see what the window shows");
        }

        if (partial && !identified)
        {
            throw Failure.Refused(Codes.Timeout, $"the window was read only in part, so {target} may match more than was seen; run it again, raise --timeout, or name the element by its #identifier");
        }

        if (nth is { } wanted)
        {
            return wanted <= matches.Count
                ? matches[wanted - 1]
                : throw Failure.Refused(Codes.ElementNotFound, $"--nth {wanted} is past the {matches.Count} elements that match {target}");
        }

        if (matches.Count == 1) return matches[0];
        var shown = string.Join("; ", matches.Take(Listed).Select((node, index) => $"{index + 1}: {Outline.Describe(node)}"));
        var more = matches.Count > Listed ? $", the first {Listed} are" : ":";
        throw Failure.Refused(Codes.InvalidArgs, $"{matches.Count} elements match {target}{more} {shown}. Name its role or #identifier, or pick one with --nth");
    }

    private static bool Says(RawNode node, string text) =>
        Same(node.Name, text) || Same(node.Description, text) || Same(node.Placeholder, text);

    /// <summary>
    /// Whether a text of a node is the text asked for, compared as a snapshot prints it: on one line, and cut with
    /// an ellipsis when long, so a text copied from a snapshot matches.
    /// </summary>
    private static bool Same(string? value, string text)
    {
        if (value is null) return false;
        var (printed, asked) = (Outline.Flat(value), Outline.Flat(text));
        return printed.Equals(asked, StringComparison.OrdinalIgnoreCase);
    }

    private static string Unescape(string text) => text.Replace("\\\"", "\"").Replace("\\\\", "\\");

    private static void Collect(RawNode node, Func<RawNode, bool> matches, List<RawNode> found)
    {
        if (node.RefId is not null && matches(node)) found.Add(node);
        foreach (var child in node.Children) Collect(child, matches, found);
    }
}
