using System.Text;

namespace Makomatic;

/// <summary>A rectangle in screen points, with the origin at the top left of the main display.</summary>
/// <param name="X">The left edge.</param>
/// <param name="Y">The top edge.</param>
/// <param name="Width">The width.</param>
/// <param name="Height">The height.</param>
public readonly record struct Rect(double X, double Y, double Width, double Height);

/// <summary>A native name and value pair a node carries.</summary>
/// <param name="Kind">What the value is: <c>ax_identifier</c> for an accessibility identifier.</param>
/// <param name="Value">The value itself.</param>
public sealed record NativeId(string Kind, string Value);

/// <summary>One node of a snapshot: an element of the app's accessibility tree.</summary>
public sealed record RawNode
{
    /// <summary>The ref that names this element in <see cref="MacDriver.ActAsync"/>; null for a node no action can name.</summary>
    public string? RefId { get; init; }

    /// <summary>The node's role, such as <c>button</c>, <c>textfield</c> or <c>window</c>.</summary>
    public required string Role { get; init; }

    /// <summary>The node's name: its title or label.</summary>
    public string? Name { get; init; }

    /// <summary>The node's value, as text.</summary>
    public string? Value { get; init; }

    /// <summary>The node's accessibility description.</summary>
    public string? Description { get; init; }

    /// <summary>The node's help text.</summary>
    public string? Hint { get; init; }

    /// <summary>A heading's level, 1-based.</summary>
    public int? Level { get; init; }

    /// <summary>The placeholder a text field shows while it is empty.</summary>
    public string? Placeholder { get; init; }

    /// <summary>The element's accessibility identifier.</summary>
    public NativeId? NativeId { get; init; }

    /// <summary>The node's states, such as <c>focused</c>, <c>disabled</c> or <c>checked</c>; null when it has none.</summary>
    public IReadOnlyList<string>? States { get; init; }

    /// <summary>The actions the node takes; null when it takes none.</summary>
    public IReadOnlyList<string>? AvailableActions { get; init; }

    /// <summary>The axes a node offered <c>Scroll</c> scrolls along; null when it scrolls along none.</summary>
    public IReadOnlyList<string>? ScrollAxes { get; init; }

    /// <summary>Where the node is on screen.</summary>
    public Rect? Bounds { get; init; }

    /// <summary>True when the read stopped below this node; null otherwise.</summary>
    public bool? SubtreeTruncated { get; init; }

    /// <summary>How many children the element has, when the read stopped at the depth limit and listed none of them.</summary>
    public int? ChildrenCount { get; init; }

    /// <summary>How many children of a long list the read left out because they are out of view; null when none.</summary>
    public int? Elided { get; init; }

    /// <summary>The node's children; null when it has none.</summary>
    public IReadOnlyList<RawNode>? Children { get; init; }
}

/// <summary>The window a snapshot read.</summary>
/// <param name="Id">The window's id, as <see cref="MacDriver.ListWindowsAsync"/> gives it.</param>
/// <param name="Title">The window's title.</param>
public sealed record SnapshotWindow(string Id, string? Title);

/// <summary>What <see cref="MacDriver.SnapshotAsync"/> and <see cref="MacDriver.StatusItemsAsync"/> answer.</summary>
public sealed record RawSnapshot
{
    /// <summary>The app's name. The macOS driver does not report it: always null.</summary>
    public string? App { get; init; }

    /// <summary>The snapshot's id, which every ref of the snapshot starts with.</summary>
    public required string SnapshotId { get; init; }

    /// <summary>Whether the whole tree was read.</summary>
    public bool? Complete { get; init; }

    /// <summary>True when the deadline stopped the read, as opposed to a stall or a limit; null otherwise.</summary>
    public bool? TimedOut { get; init; }

    /// <summary>True when the window itself could not be read (a stall or an error from the app), so the tree is a bare window; null otherwise.</summary>
    public bool? RootUnread { get; init; }

    /// <summary>Whether a limit (depth or node count) cut the tree.</summary>
    public bool? Truncated { get; init; }

    /// <summary>How many refs the snapshot handed out.</summary>
    public int RefCount { get; init; }

    /// <summary>The root of the tree.</summary>
    public required RawNode Tree { get; init; }

    /// <summary>The window the snapshot read; null for a snapshot of status items.</summary>
    public SnapshotWindow? Window { get; init; }
}

/// <summary>Whether a failed call reached the app.</summary>
/// <param name="Delivery">
/// <c>not_delivered</c> when nothing reached the app's content, so the caller may try another way;
/// <c>delivered_unverified</c> when something was sent and its effect could not be confirmed.
/// </param>
public sealed record Disposition(string? Delivery);

/// <summary>The error of a failed <see cref="Envelope{T}"/>.</summary>
/// <param name="Code">
/// One of <c>STALE_REF</c>, <c>ELEMENT_NOT_FOUND</c>, <c>ACTION_NOT_SUPPORTED</c>, <c>ACTION_FAILED</c>,
/// <c>APP_NOT_FOUND</c>, <c>WINDOW_NOT_FOUND</c>, <c>APP_UNRESPONSIVE</c>, <c>PERM_DENIED</c>, <c>POLICY_DENIED</c>,
/// <c>TIMEOUT</c>, <c>INVALID_ARGS</c> or <c>INTERNAL</c>.
/// </param>
/// <param name="Message">What went wrong.</param>
/// <param name="Disposition">Whether the call reached the app.</param>
/// <param name="Details">
/// More about the failure, such as <c>retryable</c> or <c>cause</c>. Values are <see cref="string"/>,
/// <see cref="bool"/>, <see cref="long"/>, <see cref="double"/>, a list of values, a dictionary of values, or null.
/// </param>
public sealed record DriverError(
    string Code,
    string Message,
    Disposition? Disposition = null,
    IReadOnlyDictionary<string, object?>? Details = null);

/// <summary>What a driver call answers: its data, or an error. A call never throws for a failure of the driver.</summary>
/// <typeparam name="T">The type of the data.</typeparam>
public sealed record Envelope<T>
{
    /// <summary>Whether the call succeeded.</summary>
    public bool Ok { get; init; }

    /// <summary>The call's answer, when it succeeded.</summary>
    public T? Data { get; init; }

    /// <summary>The call's error, when it failed.</summary>
    public DriverError? Error { get; init; }

    /// <summary>The envelope of a call that succeeded.</summary>
    /// <param name="data">The call's answer.</param>
    /// <returns>An envelope that holds <paramref name="data"/>.</returns>
    public static Envelope<T> Success(T data) => new() { Ok = true, Data = data };

    /// <summary>The envelope of a call that failed.</summary>
    /// <param name="error">The call's error.</param>
    /// <returns>An envelope that holds <paramref name="error"/>.</returns>
    public static Envelope<T> Failure(DriverError error) => new() { Ok = false, Error = error };
}

/// <summary>The window a point was taken in, which must still take a click at it.</summary>
/// <param name="Pid">The process the window belongs to.</param>
/// <param name="WindowId">The window's id.</param>
/// <param name="Sheet">Whether a sheet on the window held its focus when the point was taken.</param>
/// <param name="SheetId">That sheet's key, as <see cref="RawWindow.SheetId"/> gave it.</param>
/// <param name="Content">Whether the point is on a node with no ref.</param>
public sealed record PointerTarget(int Pid, string WindowId, bool Sheet, string? SheetId = null, bool? Content = null);

/// <summary>What <see cref="MacDriver.MouseMoveAsync"/> moves the pointer with.</summary>
public sealed record MouseMoveRequest
{
    /// <summary>The destination's horizontal position, in screen points.</summary>
    public double X { get; init; }

    /// <summary>The destination's vertical position, in screen points.</summary>
    public double Y { get; init; }

    /// <summary>Pointer events along the path from the last point to the destination, 1 to 1000; null is one, or interpolated steps while a button is held.</summary>
    public int? Steps { get; init; }

    /// <summary>Names the session holding the pointer (an id from <see cref="MacDriver.InputId"/>), so held buttons send drag events and <see cref="MacDriver.ReleasePointerAsync"/> releases them.</summary>
    public uint PointerHolder { get; init; }

    /// <summary>Names the call, so <see cref="MacDriver.CancelInput"/> stops what it has yet to send.</summary>
    public uint? InputId { get; init; }

    /// <summary>How long the call may take, in milliseconds.</summary>
    public int TimeoutMs { get; init; }

    /// <summary>The window the point was taken in.</summary>
    public PointerTarget? Target { get; init; }
}

/// <summary>What <see cref="MacDriver.MouseDownAsync"/> presses a button with.</summary>
public sealed record MouseDownRequest
{
    /// <summary>The point's horizontal position, in screen points.</summary>
    public double X { get; init; }

    /// <summary>The point's vertical position, in screen points.</summary>
    public double Y { get; init; }

    /// <summary><c>left</c>, <c>right</c>, or <c>middle</c>.</summary>
    public required string Button { get; init; }

    /// <summary>Names the session holding the pointer (an id from <see cref="MacDriver.InputId"/>).</summary>
    public uint PointerHolder { get; init; }

    /// <summary>Names the call, so <see cref="MacDriver.CancelInput"/> stops it before it sends input.</summary>
    public uint? InputId { get; init; }

    /// <summary>How long the call may take, in milliseconds.</summary>
    public int TimeoutMs { get; init; }

    /// <summary>The window the point was taken in.</summary>
    public PointerTarget? Target { get; init; }
}

/// <summary>What <see cref="MacDriver.MouseUpAsync"/> releases a button with.</summary>
public sealed record MouseUpRequest
{
    /// <summary><c>left</c>, <c>right</c>, or <c>middle</c>.</summary>
    public required string Button { get; init; }

    /// <summary>Names the session holding the pointer (an id from <see cref="MacDriver.InputId"/>).</summary>
    public uint PointerHolder { get; init; }

    /// <summary>Names the call, so <see cref="MacDriver.CancelInput"/> stops it before it sends input.</summary>
    public uint? InputId { get; init; }

    /// <summary>How long the call may take, in milliseconds.</summary>
    public int TimeoutMs { get; init; }
}

/// <summary>What <see cref="MacDriver.ReleasePointerAsync"/> answers.</summary>
/// <param name="Released">How many buttons were released.</param>
public sealed record ReleasedPointer(int Released);

/// <summary>One window of a process, as <see cref="MacDriver.ListWindowsAsync"/> answers.</summary>
public sealed record RawWindow
{
    /// <summary>The window's id: the window server's number, as text.</summary>
    public required string Id { get; init; }

    /// <summary>The window's title.</summary>
    public string? Title { get; init; }

    /// <summary>Whether the window holds the app's focus.</summary>
    public bool? IsFocused { get; init; }

    /// <summary>True when a sheet on the window holds its focus; null otherwise.</summary>
    public bool? SheetFocused { get; init; }

    /// <summary>The key of the sheet that holds the focus.</summary>
    public string? SheetId { get; init; }

    /// <summary>Whether the window is the app's main window.</summary>
    public bool? IsMain { get; init; }

    /// <summary>Whether the window is on screen.</summary>
    public bool? Visible { get; init; }

    /// <summary>Whether the app lists the window through accessibility, so a snapshot can read it.</summary>
    public bool? Accessible { get; init; }

    /// <summary>Whether the window is minimized.</summary>
    public bool? Minimized { get; init; }

    /// <summary>The process the window belongs to.</summary>
    public int? Pid { get; init; }

    /// <summary>Where the window is on screen.</summary>
    public Rect? Bounds { get; init; }

    /// <summary>True for a dialog macOS itself adds to the app's windows; null otherwise.</summary>
    public bool? System { get; init; }
}

/// <summary>The process a launch started.</summary>
/// <param name="Pid">The process the launch started.</param>
/// <param name="App">The app's name.</param>
/// <param name="BundleId">The app's bundle id.</param>
/// <param name="Started">When the process started, in microseconds since the epoch.</param>
/// <param name="RunningBefore">The copies of the app that ran before the launch, which the launch never claims.</param>
public sealed record Launched(
    int Pid,
    string App,
    string? BundleId = null,
    long? Started = null,
    IReadOnlyList<int>? RunningBefore = null);

/// <summary>A copy of an app that runs now, as <see cref="MacDriver.RunningCopiesAsync"/> answers.</summary>
/// <param name="Pid">The process.</param>
/// <param name="App">The app's name.</param>
/// <param name="BundleId">The app's bundle id.</param>
/// <param name="Started">When the process started, in microseconds since the epoch.</param>
/// <param name="Active">The app is the active one, in front of every other.</param>
public sealed record RunningCopy(int Pid, string App, string BundleId, long? Started, bool Active);

/// <summary>What <see cref="MacDriver.ReopenAsync"/> came to.</summary>
/// <param name="Sent">Whether the reopen event was sent: not when the app had a window already.</param>
/// <param name="Window">Whether the app shows a window now.</param>
public sealed record Reopened(bool Sent, bool Window);

/// <summary>What <see cref="MacDriver.Status"/> answers: the permissions this process holds.</summary>
/// <param name="Accessibility">Whether this process may use the accessibility API.</param>
/// <param name="ScreenRecording">Whether this process may capture the screen.</param>
public sealed record DriverStatus(bool Accessibility, bool ScreenRecording);

/// <summary>The options of <see cref="MacDriver.LaunchAsync"/>.</summary>
public sealed record LaunchRequest
{
    /// <summary>A <c>.app</c> bundle path, launched as it is.</summary>
    public string? Path { get; init; }

    /// <summary>A bundle id or an app name, looked up among the installed apps.</summary>
    public string? BundleId { get; init; }

    /// <summary>The arguments the app is started with.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>The whole environment the app is started with. The app never gets this process's environment.</summary>
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Marks the process the launch starts, so the launch can tell it from a copy someone else opened. The app gets it
    /// as the <c>E2E_DESKTOP_LAUNCH</c> environment variable; <see cref="MacDriver.ProcessesCarryingAsync"/> finds the
    /// processes that carry it.
    /// </summary>
    public required string Token { get; init; }

    /// <summary>Whether the app comes to the front.</summary>
    public bool Activate { get; init; }

    /// <summary>The whole launch's budget, in milliseconds: <c>open</c>, then the search for the process it started.</summary>
    public required int TimeoutMs { get; init; }

    /// <summary>How long that search may take once <c>open</c> has exited, in milliseconds.</summary>
    public required int ClaimMs { get; init; }

    /// <summary>Names the launch, so <see cref="MacDriver.CancelInput"/> can stop it before it starts the app.</summary>
    public uint? InputId { get; init; }
}

/// <summary>The options of <see cref="MacDriver.SnapshotAsync"/>.</summary>
/// <param name="Pid">The process the window belongs to.</param>
/// <param name="WindowId">The window's id, as <see cref="MacDriver.ListWindowsAsync"/> gives it.</param>
/// <param name="MaxDepth">How many levels of the tree are read.</param>
/// <param name="Interactive">Whether only the nodes a user can act on, and what holds them, are kept.</param>
/// <param name="OffscreenItems">
/// Whether the items of a long list that are out of view are read too, after the rest of the window, as far as the
/// node budget and the deadline go. Without it they are left out and counted (<see cref="RawNode.Elided"/>).
/// </param>
/// <param name="TimeoutMs">How long the read may take, in milliseconds.</param>
public sealed record SnapshotRequest(
    int Pid,
    string WindowId,
    int MaxDepth,
    bool Interactive,
    bool OffscreenItems,
    int TimeoutMs);

/// <summary>The options of <see cref="MacDriver.StatusItemsAsync"/>.</summary>
/// <param name="Pid">The process whose status items are read.</param>
/// <param name="MaxDepth">How many levels of the tree are read.</param>
/// <param name="Interactive">Whether only the nodes a user can act on, and what holds them, are kept.</param>
/// <param name="OffscreenItems">Whether the items of a long list in an open menu or popover that are out of view are read too.</param>
/// <param name="TimeoutMs">How long the read may take, in milliseconds.</param>
public sealed record StatusItemsRequest(int Pid, int MaxDepth, bool Interactive, bool OffscreenItems, int TimeoutMs);

/// <summary>The options of <see cref="MacDriver.ActAsync"/>.</summary>
public sealed record ActRequest
{
    /// <summary>The ref of the element to act on, a <see cref="RawNode.RefId"/> of a snapshot.</summary>
    public required string Ref { get; init; }

    /// <summary>
    /// The action: <c>click</c>, <c>doubleClick</c>, <c>rightClick</c>, <c>focus</c>, <c>clear</c>, <c>check</c>,
    /// <c>uncheck</c>, <c>scrollTo</c>, <c>hover</c>, <c>setValue</c>, <c>selectAll</c>, <c>select</c>,
    /// <c>scroll</c> or <c>type</c>.
    /// </summary>
    public required string Action { get; init; }

    /// <summary>The text of <c>setValue</c>, <c>select</c> and <c>type</c>.</summary>
    public string? Value { get; init; }

    /// <summary>The direction of <c>scroll</c>: <c>up</c>, <c>down</c>, <c>left</c> or <c>right</c>. <c>down</c> when null.</summary>
    public string? Direction { get; init; }

    /// <summary>How many pages <c>scroll</c> moves. Half a page when null.</summary>
    public double? Pages { get; init; }

    /// <summary>Whether <c>type</c> sends physical keys, which needs the app in front.</summary>
    public bool? Physical { get; init; }

    /// <summary>Names the action, so <see cref="MacDriver.CancelInput"/> can stop it before it sends input.</summary>
    public uint? InputId { get; init; }

    /// <summary>How long the action may take, in milliseconds.</summary>
    public required int TimeoutMs { get; init; }

    /// <summary>The record's text leaves <see cref="Value"/> out: what is typed or set may be a secret.</summary>
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Ref = ").Append(Ref).Append(", Action = ").Append(Action);
        return true;
    }
}

/// <summary>The options of <see cref="MacDriver.PressAsync"/>.</summary>
public sealed record PressRequest
{
    /// <summary>The process the window belongs to.</summary>
    public required int Pid { get; init; }

    /// <summary>The window the key goes to.</summary>
    public required string WindowId { get; init; }

    /// <summary>The key or shortcut, such as <c>cmd+a</c> or <c>return</c>.</summary>
    public required string Combo { get; init; }

    /// <summary>Whether the key is sent as physical input, which needs the app in front.</summary>
    public bool Physical { get; init; }

    /// <summary>Names the press, so <see cref="MacDriver.CancelInput"/> can stop it before the key goes.</summary>
    public uint? InputId { get; init; }

    /// <summary>
    /// Whether Select All, Copy, Cut, and Paste into an app in the background are done on its focused text through
    /// accessibility, without physical input. The press then answers the text a Copy or Cut took as
    /// <see cref="Pressed.Copied"/>, which the caller keeps for a later <see cref="Paste"/>. Off unless set.
    /// </summary>
    public bool? BackgroundEdits { get; init; }

    /// <summary>The text a Paste into an app in the background inserts: what the session copied last. The system clipboard is never read.</summary>
    public string? Paste { get; init; }

    /// <summary>
    /// Names the session pressing, an id from <see cref="MacDriver.InputId"/>: before a Copy or Cut the general
    /// pasteboard is saved, and <see cref="MacDriver.ReleaseClipboardAsync"/> with the same id ends the session's
    /// hold, which puts it back when no other session holds it and nothing but a session's key wrote it since.
    /// </summary>
    public uint? ClipboardHolder { get; init; }

    /// <summary>How long the press may take, in milliseconds.</summary>
    public required int TimeoutMs { get; init; }

    /// <summary>A ref whose element must still hold the app's focus when the key goes.</summary>
    public string? FocusedRef { get; init; }

    /// <summary>The record's text leaves <see cref="Paste"/> out: it is what a session copied, and may be a secret.</summary>
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Pid = ").Append(Pid).Append(", WindowId = ").Append(WindowId).Append(", Combo = ").Append(Combo);
        return true;
    }
}

/// <summary>What <see cref="MacDriver.PressAsync"/> answers.</summary>
/// <param name="Copied">
/// The text a Copy or Cut into an app in the background took through accessibility. It is never put on the system
/// clipboard: the session keeps it for its next Paste.
/// </param>
public sealed record Pressed(string? Copied = null)
{
    /// <summary>The record's text leaves <see cref="Copied"/> out: what a session copied may be a secret.</summary>
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Copied = ").Append(Copied is null ? "none" : "(hidden)");
        return true;
    }
}

/// <summary>What <see cref="MacDriver.ReleaseClipboardAsync"/> answers. Never what the clipboard holds.</summary>
/// <param name="Restored">Whether the saved clipboard went back.</param>
public sealed record ReleasedClipboard(bool Restored);

/// <summary>One item of an app's menu bar, as <see cref="MacDriver.MenuBarAsync"/> answers.</summary>
/// <param name="Title">The item's title.</param>
/// <param name="Enabled">Whether the item is enabled.</param>
/// <param name="Checked">Whether the item shows a mark: a check, a dot, or a dash.</param>
/// <param name="Shortcut">Its key equivalent in the <c>press</c> grammar (<c>Shift+Meta+D</c>), when the driver can name it.</param>
/// <param name="Submenu">The items of its submenu; null for an item that runs something.</param>
public sealed record RawMenuItem(
    string Title,
    bool Enabled,
    bool Checked,
    string? Shortcut = null,
    IReadOnlyList<RawMenuItem>? Submenu = null);

/// <summary>One item of one menu, as <see cref="MacDriver.MenuLevelAsync"/> answers: no shortcut and no submenu read.</summary>
/// <param name="Title">The item's title.</param>
/// <param name="Enabled">Whether the item is enabled.</param>
/// <param name="HasSubmenu">Whether the item opens a submenu.</param>
public sealed record RawMenuLevelItem(string Title, bool Enabled, bool HasSubmenu);

/// <summary>The options of <see cref="MacDriver.MenuLevelAsync"/>.</summary>
/// <param name="Pid">The process whose menu bar is read.</param>
/// <param name="Path">One title per level from the menu bar down, each matched exactly; empty for the menu bar's own items.</param>
/// <param name="TimeoutMs">How long the read may take, in milliseconds.</param>
public sealed record MenuLevelRequest(int Pid, IReadOnlyList<string> Path, int TimeoutMs);

/// <summary>The options of <see cref="MacDriver.MenuClickAsync"/>.</summary>
/// <param name="Pid">The process whose menu item is pressed.</param>
/// <param name="Path">One title per level from the menu bar down, each matched exactly: <c>["File", "Save"]</c>.</param>
/// <param name="Titles">Per level of <paramref name="Path"/>, the titles of every item the caller read there; a level that reads otherwise now is refused.</param>
/// <param name="InputId">Names this press, so <see cref="MacDriver.CancelInput"/> can stop it before the item is pressed.</param>
/// <param name="TimeoutMs">How long the press may take, in milliseconds.</param>
public sealed record MenuClickRequest(
    int Pid,
    IReadOnlyList<string> Path,
    IReadOnlyList<IReadOnlyList<string>> Titles,
    uint? InputId,
    int TimeoutMs);

/// <summary>The options of <see cref="MacDriver.ScreenshotAsync"/>.</summary>
/// <param name="WindowId">The window to capture.</param>
/// <param name="Path">Where the PNG file is written.</param>
/// <param name="TimeoutMs">How long the capture may take, in milliseconds.</param>
public sealed record ScreenshotRequest(string WindowId, string Path, int TimeoutMs);

/// <summary>What <see cref="MacDriver.ScreenshotAsync"/> answers.</summary>
/// <param name="ScaleFactor">The scale of the display the window is on: image pixels per point.</param>
public sealed record ScreenshotResult(double? ScaleFactor);

/// <summary>The options of <see cref="MacDriver.TypeTextAsync"/>.</summary>
public sealed record TypeTextRequest
{
    /// <summary>The process the window belongs to.</summary>
    public required int Pid { get; init; }

    /// <summary>The window the text is typed into.</summary>
    public required string WindowId { get; init; }

    /// <summary>The text to type.</summary>
    public required string Text { get; init; }

    /// <summary>Whether the text is sent as physical keys, which needs the app in front.</summary>
    public bool Physical { get; init; }

    /// <summary>Names the typing run, so <see cref="MacDriver.CancelInput"/> can stop it before it sends more keys.</summary>
    public uint? InputId { get; init; }

    /// <summary>How long the typing may take, in milliseconds.</summary>
    public required int TimeoutMs { get; init; }

    /// <summary>The record's text leaves <see cref="Text"/> out: it may be a secret.</summary>
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Pid = ").Append(Pid).Append(", WindowId = ").Append(WindowId);
        return true;
    }
}

/// <summary>An empty answer, for a call that answers nothing but whether it succeeded.</summary>
public sealed record Nothing
{
    /// <summary>The one empty answer.</summary>
    public static Nothing Value { get; } = new();
}
