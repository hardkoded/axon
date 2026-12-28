using System.Diagnostics;
using System.Text.Json;

namespace Makomatic.Internal;

/// <summary>Measurements of the app under test, exported only while profiling.</summary>
internal static class Diagnostics
{
    private static readonly string[] Attributes =
    [
        "AXRole", "AXSubrole", "AXTitle", "AXDescription", "AXValue", "AXIdentifier", "AXEnabled", "AXFocused", "AXSelected", "AXExpanded",
        "AXPosition", "AXSize", "AXPlaceholderValue", "AXHelp", "AXTitleUIElement", "AXVerticalScrollBar", "AXHorizontalScrollBar", "AXHeadingLevel",
        "AXDisclosing", "AXChildren",
    ];

    /// <summary>
    /// What each attribute a snapshot reads costs the app: every element of a window is asked for each attribute on
    /// its own, <c>rounds</c> times, and for all of them at once with each one left out in turn.
    /// </summary>
    public static void AttributeCosts(in Call call, Utf8JsonWriter data)
    {
        var (pid, window, rounds) = (call.Arg(0).GetInt32(), Windows.ParseId(call.Arg(1).GetString()), call.Arg(2).GetInt32());
        var elements = new List<Element>();
        Collect(Windows.Find(pid, window), elements, 0);
        data.WriteStartObject();
        data.WriteNumber("elements", elements.Count);
        double Each(Action<Element> read)
        {
            var from = Stopwatch.GetTimestamp();
            for (var round = 0; round < rounds; round++)
            {
                foreach (var element in elements) read(element);
            }

            return Stopwatch.GetElapsedTime(from).TotalMicroseconds / (rounds * elements.Count);
        }

        data.WriteNumber("empty batch (AXRole)", Each(element => element.Attributes(["AXRole"], out _)));
        data.WriteNumber("all 20", Each(element => element.Attributes(Attributes, out _)));
        data.WriteNumber("all 19 (no children)", Each(element => element.Attributes(Attributes.AsSpan(0, 19), out _)));
        data.WriteNumber("action names", Each(element => element.Actions(out _)));
        data.WriteNumber("settable AXValue", Each(element => element.Settable("AXValue", out _)));
        data.WriteNumber("settable AXFocused", Each(element => element.Settable("AXFocused", out _)));
        data.WriteNumber("AXChildren count", Each(element => element.Count("AXChildren", out _)));
        data.WriteStartObject("alone");
        foreach (var name in Attributes) data.WriteNumber(name, Each(element => element.Attribute(name, out _)));
        data.WriteEndObject();
        data.WriteStartObject("all 20 without");
        foreach (var name in Attributes)
        {
            var rest = Array.FindAll(Attributes, other => other != name);
            data.WriteNumber(name, Each(element => element.Attributes(rest, out _)));
        }

        data.WriteEndObject();
        data.WriteEndObject();
    }

    private static void Collect(Element element, List<Element> found, int depth)
    {
        found.Add(element);
        if (depth > 64 || found.Count > 4000) return;
        if (element.Attribute("AXChildren", out var children) != Ax.Success || children.Items is null) return;
        foreach (var child in children.Items)
        {
            if (child.AsElement is { } next) Collect(next, found, depth + 1);
        }
    }
}
