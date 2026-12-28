using System.Globalization;
using System.Text;

namespace Makomatic.Cli;

/// <summary>A snapshot as indented text, one node a line: far shorter than the JSON for a reader that pays by the token.</summary>
internal static class Outline
{
    private const int LongestValue = 200;

    public static string Of(RawSnapshot snapshot, bool bounds)
    {
        var text = new StringBuilder();
        text.Append("window");
        if (snapshot.WindowTitle is { } title) text.Append(' ').Append(Quote(title));
        if (snapshot.WindowId is { } id) text.Append(" id ").Append(id);
        if (snapshot.TimedOut) text.Append(" (incomplete: ran out of time)");
        else if (snapshot.RootUnread) text.Append(" (incomplete: the app did not answer for the window)");
        else if (snapshot.Truncated) text.Append(" (incomplete: the window has more nodes than one snapshot reads)");
        else if (!snapshot.Complete) text.Append(" (incomplete)");
        text.Append('\n');
        Node(text, snapshot.Tree, 0, bounds);
        return text.ToString();
    }

    /// <summary>A node as a command names it back: its role and its name.</summary>
    internal static string Describe(RawNode node)
    {
        var text = node.Name is { } name ? $"{node.Role} {Quote(name)}" : node.Role;
        return node.NativeId is { } native && !native.StartsWith("_NS:", StringComparison.Ordinal) ? $"{text} #{Flat(native)}" : text;
    }

    private static void Node(StringBuilder text, RawNode node, int depth, bool bounds)
    {
        text.Append(' ', depth * 2).Append(node.Role);
        if (node.Name is { } name) text.Append(' ').Append(Quote(name));
        if (node.Value is { } value && value != node.Name) text.Append(" = ").Append(Quote(value));
        if (node.Description is { } description && description != node.Name) text.Append(" (").Append(Flat(description)).Append(')');
        if (node.Placeholder is { } placeholder) text.Append(" placeholder ").Append(Quote(placeholder));
        if (node.Level is { } level) text.Append(" level ").Append(level);
        // AppKit numbers the views nobody named (_NS:41): such an id says nothing and changes between builds.
        if (node.NativeId is { } native && !native.StartsWith("_NS:", StringComparison.Ordinal)) text.Append(" #").Append(Flat(native));
        if (node.States.Count > 0) text.Append(" [").AppendJoin(", ", node.States).Append(']');
        if (bounds && node.Bounds is { } box)
        {
            text.Append(CultureInfo.InvariantCulture, $" @{Math.Round(box.X)},{Math.Round(box.Y)} {Math.Round(box.Width)}x{Math.Round(box.Height)}");
        }

        if (node.Elided != 0) text.Append(CultureInfo.InvariantCulture, $" (+{node.Elided} out of view)");
        if (node.ChildrenCount is { } unread && node.Children.Count == 0) text.Append(CultureInfo.InvariantCulture, $" ({unread} children not read)");
        else if (node.SubtreeTruncated) text.Append(" (children not read)");
        text.Append('\n');
        foreach (var child in node.Children) Node(text, child, depth + 1, bounds);
    }

    /// <summary>A value in quotes, on one line.</summary>
    internal static string Quote(string value) => $"\"{Flat(value).Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";

    /// <summary>A value on one line, cut when it is long.</summary>
    internal static string Flat(string value)
    {
        var flat = value.ReplaceLineEndings(" ");
        return flat.Length <= LongestValue ? flat : string.Concat(flat.AsSpan(0, LongestValue), "…");
    }
}
