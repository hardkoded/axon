using System.Text.Json;

namespace Makomatic.Internal;

/// <summary>The exports that act on an app: an action on a ref's element, typing, a key press, the clipboard a press held, window focus and close, and the pointer.</summary>
internal static unsafe partial class Module
{
    /// <summary>The budget of a call that was given none, in milliseconds.</summary>
    private const double DefaultTimeoutMs = 60_000.0;

    internal static void RegisterActions(nint env, nint exports, nint state)
    {
        Napi.Async(env, exports, state, "act", Act);
        Napi.Async(env, exports, state, "typeText", TypeText);
        Napi.Async(env, exports, state, "press", Press);
        Napi.Async(env, exports, state, "releaseClipboard", ReleaseClipboard);
        Napi.Async(env, exports, state, "focusWindow", FocusWindow);
        Napi.Async(env, exports, state, "closeWindow", CloseWindow);
        Napi.Async(env, exports, state, "pointer", PointerAt);
    }

    private static void Empty(Utf8JsonWriter data)
    {
        data.WriteStartObject();
        data.WriteEndObject();
    }

    /// <summary>
    /// One action on the element a ref names: <c>click</c>, <c>doubleClick</c>, <c>rightClick</c>, <c>focus</c>,
    /// <c>clear</c>, <c>check</c>, <c>uncheck</c>, <c>scrollTo</c>, <c>hover</c>, <c>setValue</c>, <c>selectAll</c>,
    /// <c>select</c>, <c>scroll</c>, or <c>type</c>. <c>inputId</c> names the action's run, so <c>cancelInput</c> can
    /// stop it before it sends input.
    /// </summary>
    private static void Act(in Call call, Utf8JsonWriter data)
    {
        var asked = call.Asked;
        var (reference, name, value, direction, pages, physical, inputId, deadline) = Arguments(call.Arg(0), options => (
            Text(options.GetProperty("ref"u8)),
            Text(options.GetProperty("action"u8)),
            Optional(options, "value"u8) is { } text ? Text(text) : null,
            Optional(options, "direction"u8) is { } way ? Text(way) : null,
            Optional(options, "pages"u8)?.GetDouble(),
            Optional(options, "physical"u8)?.GetBoolean(),
            Optional(options, "inputId"u8)?.GetUInt32(),
            Deadline.After(asked, options.GetProperty("timeoutMs"u8).GetDouble())));
        string Value() => value ?? throw Failure.Refused(Codes.InvalidArgs, $"{name} needs a value");
        var action = name switch
        {
            "click" => new ActionRequest(ActionKind.Click),
            "doubleClick" => new ActionRequest(ActionKind.DoubleClick),
            "rightClick" => new ActionRequest(ActionKind.RightClick),
            "focus" => new ActionRequest(ActionKind.Focus),
            "clear" => new ActionRequest(ActionKind.Clear),
            "check" => new ActionRequest(ActionKind.Check, Wanted: true),
            "uncheck" => new ActionRequest(ActionKind.Check, Wanted: false),
            "scrollTo" => new ActionRequest(ActionKind.ScrollTo),
            "hover" => new ActionRequest(ActionKind.Hover),
            "setValue" => new ActionRequest(ActionKind.SetValue, Value()),
            "selectAll" => new ActionRequest(ActionKind.SelectAll),
            "select" => new ActionRequest(ActionKind.Select, Value()),
            "scroll" => new ActionRequest(ActionKind.Scroll, Direction: direction ?? "down", Pages: pages ?? 0.5),
            "type" => new ActionRequest(ActionKind.Type, Value(), Physical: physical ?? false),
            _ => throw Failure.Refused(Codes.InvalidArgs, $"no action \"{name}\""),
        };
        Actions.Act(reference, action, inputId, deadline);
        Empty(data);
    }

    /// <summary>
    /// Types text as keystrokes into a window of <c>pid</c>, without naming a focused control. <c>inputId</c> names
    /// the typing run, so <c>cancelInput</c> can stop it before it sends more keys.
    /// </summary>
    private static void TypeText(in Call call, Utf8JsonWriter data)
    {
        var asked = call.Asked;
        var (pid, windowId, text, physical, inputId, deadline) = Arguments(call.Arg(0), options => (
            options.GetProperty("pid"u8).GetInt32(),
            Text(options.GetProperty("windowId"u8)),
            Text(options.GetProperty("text"u8)),
            options.GetProperty("physical"u8).GetBoolean(),
            Optional(options, "inputId"u8)?.GetUInt32(),
            Deadline.After(asked, options.GetProperty("timeoutMs"u8).GetDouble())));
        Actions.TypeWindow(pid, Windows.ParseId(windowId), text, physical, inputId, deadline);
        Empty(data);
    }

    /// <summary>
    /// Presses a key combo, such as <c>cmd+a</c> or <c>return</c>, into a window. <c>focusedRef</c> is a ref whose
    /// element must still hold the app's focus when the key goes: a locator's control. With <c>backgroundEdits</c>,
    /// Select All, Copy, Cut, and Paste into an app in the background are done on its focused text through
    /// accessibility; a Copy or Cut done so answers the text it took as <c>copied</c>, which is never put on the
    /// system clipboard, and a Paste inserts <c>paste</c>, what the session copied last. <c>clipboardHolder</c> names
    /// the session pressing, an id from <c>inputId</c>: before a Copy or Cut the general pasteboard is saved, and
    /// <c>releaseClipboard</c> with the same id puts it back.
    /// </summary>
    private static void Press(in Call call, Utf8JsonWriter data)
    {
        var asked = call.Asked;
        var (pid, windowId, combo, physical, focusedRef, backgroundEdits, paste, inputId, clipboardHolder, deadline) = Arguments(call.Arg(0), options => (
            options.GetProperty("pid"u8).GetInt32(),
            Text(options.GetProperty("windowId"u8)),
            Text(options.GetProperty("combo"u8)),
            options.GetProperty("physical"u8).GetBoolean(),
            Optional(options, "focusedRef"u8) is { } focused ? Text(focused) : null,
            Optional(options, "backgroundEdits"u8)?.GetBoolean(),
            Optional(options, "paste"u8) is { } pasted ? Text(pasted) : null,
            Optional(options, "inputId"u8)?.GetUInt32(),
            Optional(options, "clipboardHolder"u8)?.GetUInt32(),
            Deadline.After(asked, options.GetProperty("timeoutMs"u8).GetDouble())));
        var window = Windows.ParseId(windowId);
        var edits = backgroundEdits == true ? new BackgroundEdits(true, paste) : BackgroundEdits.Off;
        string? Send(Action beforeSend) => Actions.Press(pid, window, combo, physical, focusedRef, edits, inputId, deadline, beforeSend);
        var copied = clipboardHolder is { } holder && WritesClipboard(combo)
            ? Clipboard.AroundPress(holder, deadline, Send)
            : Send(static () => { });
        data.WriteStartObject();
        if (copied is not null) data.WriteString("copied"u8, copied);
        data.WriteEndObject();
    }

    /// <summary>Whether a combo parses as a Copy or Cut, which an app answers by writing the general pasteboard.</summary>
    private static bool WritesClipboard(string combo)
    {
        try
        {
            return Input.ParseCombo(combo).WritesClipboard;
        }
        catch (Failure)
        {
            return false;
        }
    }

    /// <summary>
    /// Ends the hold of <c>holder</c> (a <c>clipboardHolder</c> given to <c>press</c>) on the clipboard. Once no
    /// session holds it, the clipboard saved before the first Copy or Cut goes back, unless something other than a
    /// session's key wrote it since. Answers whether it went back. Never reports what the clipboard holds.
    /// </summary>
    private static void ReleaseClipboard(in Call call, Utf8JsonWriter data)
    {
        var holder = Arguments(call.Arg(0), static holder => holder.GetUInt32());
        var restored = Clipboard.Release(holder) == Released.Restored;
        data.WriteStartObject();
        data.WriteBoolean("restored"u8, restored);
        data.WriteEndObject();
    }

    /// <summary>The arguments <c>focusWindow</c> and <c>closeWindow</c> share: the process, the window's id as text, the input id, and the budget.</summary>
    private static (int Pid, string WindowId, uint? InputId, Deadline Deadline) WindowArguments(in Call call)
    {
        var arguments = call;
        return Arguments(call.Args, _ => (
            arguments.Arg(0).GetInt32(),
            Text(arguments.Arg(1)),
            Given(arguments.Arg(2)) ? arguments.Arg(2).GetUInt32() : (uint?)null,
            arguments.Deadline(Given(arguments.Arg(3)) ? arguments.Arg(3).GetDouble() : DefaultTimeoutMs)));
    }

    /// <summary>Brings a window and its app forward. <c>inputId</c> names it, so <c>cancelInput</c> stops it before it changes the focus.</summary>
    private static void FocusWindow(in Call call, Utf8JsonWriter data)
    {
        var (pid, windowId, inputId, deadline) = WindowArguments(call);
        Actions.FocusWindow(pid, Windows.ParseId(windowId), inputId, deadline);
        Empty(data);
    }

    /// <summary>Closes a window as its close button does. <c>inputId</c> names it, so <c>cancelInput</c> stops it before the button is pressed.</summary>
    private static void CloseWindow(in Call call, Utf8JsonWriter data)
    {
        var (pid, windowId, inputId, deadline) = WindowArguments(call);
        Actions.CloseWindow(pid, Windows.ParseId(windowId), inputId, deadline);
        Empty(data);
    }

    /// <summary>
    /// Physical pointer input at a point on screen: <c>tap</c>, <c>doubleTap</c>, <c>secondaryTap</c>, or
    /// <c>hover</c>. <c>inputId</c> names it, so <c>cancelInput</c> stops what it has yet to send. With <c>target</c>
    /// (the window the point was taken in, whether a sheet on it held its focus then, that sheet's key as
    /// <c>listWindows</c> gave it, and whether the point is on a node with no ref), no click goes once another window,
    /// a new sheet, or another app took the focus from that window.
    /// </summary>
    private static void PointerAt(in Call call, Utf8JsonWriter data)
    {
        var arguments = call;
        var (x, y, kind, inputId, deadline, target) = Arguments(call.Args, _ => (
            arguments.Arg(0).GetDouble(),
            arguments.Arg(1).GetDouble(),
            Text(arguments.Arg(2)),
            Given(arguments.Arg(3)) ? arguments.Arg(3).GetUInt32() : (uint?)null,
            // No budget given: the call sends at once, as before `timeoutMs` was passed.
            arguments.Deadline(Given(arguments.Arg(4)) ? arguments.Arg(4).GetDouble() : DefaultTimeoutMs),
            Given(arguments.Arg(5))
                ? (
                    Pid: arguments.Arg(5).GetProperty("pid"u8).GetInt32(),
                    WindowId: Text(arguments.Arg(5).GetProperty("windowId"u8)),
                    Sheet: arguments.Arg(5).GetProperty("sheet"u8).GetBoolean(),
                    SheetId: Optional(arguments.Arg(5), "sheetId"u8) is { } key ? Text(key) : null,
                    Content: Optional(arguments.Arg(5), "content"u8)?.GetBoolean() ?? false)
                : ((int Pid, string WindowId, bool Sheet, string? SheetId, bool Content)?)null));
        PointTarget? point = null;
        if (target is { } given)
        {
            var sheet = !given.Sheet ? Sheet.None : given.SheetId is { } key ? Sheet.Named(key) : Sheet.Unnamed;
            point = new PointTarget(given.Pid, Windows.ParseId(given.WindowId), sheet, given.Content);
        }

        Actions.PointerAt(x, y, kind, inputId, deadline, point);
        Empty(data);
    }
}
