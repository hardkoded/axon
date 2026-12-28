using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Makomatic.Cli;

/// <summary>
/// The commands that operate an app. Each takes its own snapshot of the window, finds its target there and acts on
/// the ref that snapshot gave it, all in this one run.
/// </summary>
internal static partial class Program
{
    private static readonly string[] Directions = ["up", "down", "left", "right"];

    /// <summary>Runs an operating command; false when <see cref="Arguments.Command"/> is none of them.</summary>
    private static bool Operate(Arguments arguments, StringBuilder output)
    {
        switch (arguments.Command)
        {
            case "click":
                arguments.Takes(2, "--window", "--timeout", "--nth", "--offscreen", "--right", "--double");
                if (arguments.Flag("--double") && arguments.Flag("--right")) throw new UsageError("click takes --right or --double, not both");
                var kind = arguments.Flag("--double") ? ActionKind.DoubleClick : arguments.Flag("--right") ? ActionKind.RightClick : ActionKind.Click;
                Act(arguments, new ActionRequest(kind), output, kind switch { ActionKind.DoubleClick => "double-clicked", ActionKind.RightClick => "right-clicked", _ => "clicked" });
                return true;
            case "focus":
                arguments.Takes(2, "--window", "--timeout", "--nth", "--offscreen");
                Act(arguments, new ActionRequest(ActionKind.Focus), output, "focused");
                return true;
            case "clear":
                arguments.Takes(2, "--window", "--timeout", "--nth", "--offscreen");
                Act(arguments, new ActionRequest(ActionKind.Clear), output, "cleared");
                return true;
            case "check" or "uncheck":
                arguments.Takes(2, "--window", "--timeout", "--nth", "--offscreen");
                var wanted = arguments.Command == "check";
                Act(arguments, new ActionRequest(ActionKind.Check, Wanted: wanted), output, wanted ? "checked" : "unchecked");
                return true;
            case "set":
                arguments.Takes(3, "--window", "--timeout", "--nth", "--offscreen");
                Act(arguments, new ActionRequest(ActionKind.SetValue, arguments.Operand(2, "an app, a target and a value")), output, "set");
                return true;
            case "select":
                arguments.Takes(3, "--window", "--timeout", "--nth", "--offscreen");
                Select(arguments, arguments.Operand(2, "an app, a target and an option"), output);
                return true;
            case "scroll":
                arguments.Takes(2, "--window", "--timeout", "--nth", "--offscreen", "--direction", "--pages");
                var direction = (arguments.Option("--direction") ?? "down").ToLowerInvariant();
                if (Array.IndexOf(Directions, direction) < 0) throw new UsageError($"--direction is up, down, left or right, not \"{direction}\"");
                var pages = arguments.Decimal("--pages", 0.5);
                if (!(pages > 0 && pages <= 100)) throw new UsageError("--pages is a number above 0 and up to 100");
                Act(arguments, new ActionRequest(ActionKind.Scroll, Direction: direction, Pages: pages), output, $"scrolled {direction}");
                return true;
            case "type":
                arguments.Takes(2, "--window", "--timeout", "--nth", "--offscreen", "--into");
                TypeText(arguments, output);
                return true;
            case "press":
                arguments.Takes(2, "--window", "--timeout");
                Press(arguments, arguments.Operand(1, "an app and a key combo"), output);
                return true;
            case "activate":
                arguments.Takes(1, "--window", "--timeout");
                var (frontPid, frontWindow) = Window(arguments);
                Actions.FocusWindow(frontPid, frontWindow, null, Budget(arguments));
                output.Append("activated\n");
                return true;
            case "screenshot":
                arguments.Takes(2, "--window", "--timeout");
                Screenshot(arguments, Path.GetFullPath(arguments.Operand(1, "an app and a file to write")), output);
                return true;
            case "menu":
                arguments.Takes(2, "--timeout", "--json");
                Menu(arguments, output);
                return true;
            default:
                return false;
        }
    }

    /// <summary>The time a command has, counted from here: its snapshot and its action share it.</summary>
    private static Deadline Budget(Arguments arguments) => Deadline.After(Stopwatch.GetTimestamp(), arguments.Number("--timeout", 30000));

    /// <summary>The process and window a command works on: the window named with <c>--window</c>, else the app's front one.</summary>
    private static (int Pid, uint Window) Window(Arguments arguments)
    {
        var pid = Apps.Resolve(arguments.Operand(0, "an app"));
        return (pid, Windows.ParseId(arguments.Option("--window") ?? Front(pid)));
    }

    /// <summary>Takes this run's snapshot of the window and finds the element <paramref name="target"/> names in it.</summary>
    private static RawNode Locate(Arguments arguments, string target, Deadline deadline)
    {
        int? nth = arguments.Option("--nth") is null ? null : arguments.Number("--nth", 1);
        if (nth < 1) throw new UsageError("--nth counts from 1");
        var (pid, window) = Window(arguments);
        var request = new SnapshotRequest(pid, 64, false, arguments.Flag("--offscreen"), deadline);
        return Target.Find(Snapshot.Take(request, window), target, nth);
    }

    private static void Act(Arguments arguments, ActionRequest action, StringBuilder output, string done)
    {
        var deadline = Budget(arguments);
        var node = Locate(arguments, arguments.Operand(1, "an app and a target"), deadline);
        // The driver waits out the whole budget for a disabled control to come alive, which suits a test, not one command.
        if (action.Kind is ActionKind.Click or ActionKind.DoubleClick or ActionKind.RightClick && node.States.Contains("disabled"))
        {
            throw Failure.Refused(Codes.ActionFailed, $"{Outline.Describe(node)} is disabled");
        }

        Actions.Act(node.RefId!, action, null, deadline);
        output.Append(done).Append(' ').Append(Outline.Describe(node)).Append('\n');
    }

    /// <summary>Chooses an option by its label; when there is none so labelled, the failure names the options there are.</summary>
    private static void Select(Arguments arguments, string option, StringBuilder output)
    {
        var deadline = Budget(arguments);
        var node = Locate(arguments, arguments.Operand(1, "an app and a target"), deadline);
        Actions.OptionsSeen = null;
        try
        {
            Actions.Act(node.RefId!, new ActionRequest(ActionKind.Select, option), null, deadline);
        }
        catch (Failure failure) when (failure.Code == Codes.ElementNotFound && Actions.OptionsSeen is { Count: > 0 } seen)
        {
            throw failure.WithMessage($"{failure.Message}; its options are: {string.Join(", ", seen.Select(Outline.Quote))}");
        }

        output.Append("selected ").Append(Outline.Quote(option)).Append(" in ").Append(Outline.Describe(node)).Append('\n');
    }

    private static void TypeText(Arguments arguments, StringBuilder output)
    {
        var deadline = Budget(arguments);
        var text = arguments.Operand(1, "an app and a text");
        if (arguments.Option("--into") is { } target)
        {
            var node = Locate(arguments, target, deadline);
            // Typing goes where the keyboard is, and refuses an element that does not hold it.
            Actions.Act(node.RefId!, new ActionRequest(ActionKind.Focus), null, deadline);
            Actions.Act(node.RefId!, new ActionRequest(ActionKind.Type, text), null, deadline);
            output.Append("typed into ").Append(Outline.Describe(node)).Append('\n');
            return;
        }

        if (arguments.Option("--nth") is not null) throw new UsageError("--nth goes with --into");
        var (pid, window) = Window(arguments);
        Actions.TypeWindow(pid, window, text, false, null, deadline);
        output.Append("typed\n");
    }

    /// <summary>
    /// Presses a key combo. Select All, Copy and Cut reach the focused text of an app in the background through
    /// accessibility, where the app would refuse the key; what a Copy or Cut took is printed, as it does not go to
    /// the clipboard.
    /// </summary>
    private static void Press(Arguments arguments, string combo, StringBuilder output)
    {
        var deadline = Budget(arguments);
        var (pid, window) = Window(arguments);
        var copied = Actions.Press(pid, window, combo, false, null, new BackgroundEdits(true, null), null, deadline, static () => { });
        output.Append("pressed ").Append(combo).Append('\n');
        if (copied is not null) output.Append("copied ").Append(Outline.Quote(copied)).Append('\n');
    }

    private static void Screenshot(Arguments arguments, string file, StringBuilder output)
    {
        var deadline = Budget(arguments);
        var (pid, window) = Window(arguments);
        if (!Windows.List(pid).Exists(listed => Windows.ParseId(listed.Id) == window))
        {
            throw Failure.Refused(Codes.WindowNotFound, $"the app has no window {window}; run `makomatic windows` for its windows");
        }

        var scale = Machine.Screenshot(window, file, deadline);
        output.Append(CultureInfo.InvariantCulture, $"wrote {file} (scale {Ax.FormatNumber(scale)})\n");
    }

    /// <summary>Prints the app's menu bar, or chooses the item a path names (<c>File &gt; Export &gt; PDF</c>).</summary>
    private static void Menu(Arguments arguments, StringBuilder output)
    {
        var deadline = Budget(arguments);
        var pid = Apps.Resolve(arguments.Operand(0, "an app"));
        if (arguments.Operands < 2)
        {
            var items = AppMenu.Read(pid, deadline);
            if (arguments.Flag("--json"))
            {
                Json(output, writer =>
                {
                    writer.WriteStartArray();
                    foreach (var item in items) item.Write(writer);
                    writer.WriteEndArray();
                });
                return;
            }

            foreach (var item in items) MenuLine(output, item, 0);
            return;
        }

        if (arguments.Flag("--json")) throw new UsageError("--json goes with `makomatic menu <app>`, which reads the menus");
        var asked = arguments.Operand(1, "an app and a path").Split('>', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (asked.Length == 0) throw new UsageError("menu needs a path such as \"File > Save\"");
        // The click checks that each level still reads as it did when the path was chosen: here, a moment ago. A
        // title is taken as the menu spells it, so "save as..." finds "Save As…".
        var path = new List<string>();
        var titles = new List<List<string>>();
        foreach (var title in asked)
        {
            var level = AppMenu.Level(pid, path, deadline).ConvertAll(item => item.Title);
            titles.Add(level);
            path.Add(level.Find(item => item == title) ?? level.Find(item => Loosely(item) == Loosely(title)) ?? title);
        }

        AppMenu.Click(pid, path, titles, null, deadline);
        output.Append("chose ").Append(string.Join(" > ", path)).Append('\n');
    }

    private static string Loosely(string title) => title.Replace("...", "…").ToUpperInvariant();

    private static void MenuLine(StringBuilder output, AppMenu.Item item, int depth)
    {
        output.Append(' ', depth * 2).Append(item.Title);
        if (item.Shortcut is { } shortcut) output.Append("  (").Append(Combo(shortcut)).Append(')');
        if (!item.Enabled) output.Append(" [disabled]");
        if (item.Checked) output.Append(" [checked]");
        output.Append('\n');
        foreach (var child in item.Submenu ?? []) MenuLine(output, child, depth + 1);
    }

    /// <summary>A menu's shortcut (<c>Alt+Meta+ArrowLeft</c>) as <c>makomatic press</c> takes it (<c>alt+cmd+left</c>).</summary>
    private static string Combo(string shortcut)
    {
        var parts = shortcut.Split('+');
        // A shortcut on the plus key ends in an empty part.
        if (parts.Length > 1 && parts[^1].Length == 0) parts = [.. parts[..^2], "+"];
        return string.Join('+', parts.Select(part => part switch
        {
            "Meta" => "cmd",
            "Control" => "ctrl",
            "ArrowLeft" => "left",
            "ArrowRight" => "right",
            "ArrowUp" => "up",
            "ArrowDown" => "down",
            "Delete" => "forwarddelete",
            "Enter" => "return",
            _ => part.ToLowerInvariant(),
        }));
    }
}
