using System.Reflection;
using Driver = global::Makomatic.Internal;

namespace Makomatic;

/// <summary>
/// The macOS accessibility driver: it lists an app's windows, reads its accessibility tree, acts on its controls,
/// sends keys, drives its menus, launches apps and captures windows, in process, through the macOS frameworks.
/// </summary>
/// <remarks>
/// <para>
/// Every call that talks to another process is asynchronous. It runs on a thread of its own, and answers an
/// <see cref="Envelope{T}"/> with its data or its error: it does not throw for a failure of the driver. A call's
/// <c>TimeoutMs</c> counts from when the method was called.
/// </para>
/// <para>
/// The process that uses the driver needs the Accessibility permission, and Screen Recording for
/// <see cref="ScreenshotAsync"/>: System Settings, Privacy &amp; Security. <see cref="Status"/> says which it holds.
/// </para>
/// <para>The driver keeps its state (refs, input ids, clipboard holds) for the whole process: every instance shares it.</para>
/// </remarks>
[System.Runtime.Versioning.SupportedOSPlatform("macos")]
public sealed class MacDriver
{
    /// <summary>The budget of a call that was given none, in milliseconds.</summary>
    private const int DefaultTimeoutMs = 60_000;

    /// <summary>Creates the driver.</summary>
    /// <param name="version">What <see cref="Version"/> answers; the version of this library by default.</param>
    /// <exception cref="PlatformNotSupportedException">This is not macOS: the driver drives macOS apps only.</exception>
    public MacDriver(string? version = null)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException(
                $"Makomatic drives macOS apps only; this host is {System.Runtime.InteropServices.RuntimeInformation.OSDescription}");
        }

        Version = version ?? LibraryVersion();
    }

    /// <summary>The version of this library as its package carries it, with a prerelease label and without build metadata.</summary>
    private static string LibraryVersion()
    {
        var assembly = typeof(MacDriver).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (informational is null) return assembly.GetName().Version?.ToString(3) ?? "unknown";
        var metadata = informational.IndexOf('+');
        return metadata < 0 ? informational : informational[..metadata];
    }

    /// <summary>The version of the driver.</summary>
    public string Version { get; }

    /// <summary>The permissions this process holds. It asks no question of the user.</summary>
    /// <returns>Whether this process may use the accessibility API, and whether it may capture the screen.</returns>
    public DriverStatus Status()
    {
        Driver.Ax.Init();
        return new DriverStatus(Driver.Ax.Trusted, Driver.Machine.ScreenRecording);
    }

    /// <summary>Whether the screen is locked.</summary>
    /// <returns>Whether the screen is locked; null when that cannot be told.</returns>
    public bool? ScreenLocked() => Driver.Machine.ScreenLocked();

    /// <summary>When a process started.</summary>
    /// <param name="pid">The process.</param>
    /// <returns>The start time in microseconds since the epoch; null when the process is not running.</returns>
    public long? ProcessStarted(int pid) => Driver.Processes.Started(pid) is { } started ? (long)Math.Min(started, long.MaxValue) : null;

    /// <summary>
    /// Every process this user may signal that carries a launch token, in its environment or its arguments, and the
    /// processes those started.
    /// </summary>
    /// <param name="token">The <see cref="LaunchRequest.Token"/> of a launch.</param>
    /// <returns>The process ids; null when the processes cannot be listed.</returns>
    public Task<IReadOnlyList<int>?> ProcessesCarryingAsync(string token) =>
        OnOwnThread<IReadOnlyList<int>?>(() =>
        {
            try
            {
                return token is null ? null : Driver.Processes.Carrying(token);
            }
            catch (Exception)
            {
                return null;
            }
        });

    /// <summary>Drops the refs of a process that quit.</summary>
    /// <param name="pid">The process.</param>
    public void ForgetProcess(int pid)
    {
        Driver.Refs.ForgetProcess(pid);
        Driver.Windows.ForgetProcess(pid);
    }

    /// <summary>Starts a new instance of an app, and finds the process it started.</summary>
    /// <param name="request">What to launch, and how.</param>
    /// <returns>The process the launch started.</returns>
    public Task<Envelope<Launched>> LaunchAsync(LaunchRequest request)
    {
        if (request is null) return Missing<Launched>();
        var deadline = Driver.Deadline.In(request.TimeoutMs);
        return Blocking(() =>
        {
            var arguments = new List<string>();
            foreach (var argument in Required(request.Arguments)) arguments.Add(Required(argument));
            var environment = new List<(string Name, string Value)>();
            foreach (var variable in Required(request.Environment)) environment.Add((variable.Key, Required(variable.Value)));
            environment.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
            return Mapping.Of(Driver.Launch.Start(new Driver.LaunchRequest(
                request.Path,
                request.BundleId,
                arguments,
                environment,
                Required(request.Token),
                request.Activate,
                deadline,
                Math.Max(request.ClaimMs, 0),
                request.InputId)));
        });
    }

    /// <summary>The copies of an app that run now, for a caller that attaches to one instead of launching its own.</summary>
    /// <param name="path">A <c>.app</c> bundle.</param>
    /// <param name="bundleId">An installed app, by bundle id or name.</param>
    /// <returns>The running copies.</returns>
    public Task<Envelope<IReadOnlyList<RunningCopy>>> RunningCopiesAsync(string? path, string? bundleId) =>
        Blocking(() => Mapping.Of(Driver.Launch.Running(path, bundleId)));

    /// <summary>
    /// Sends a running app that shows no window the reopen event, as a click on its Dock icon does, without bringing
    /// it forward, and waits a moment for the window it opens.
    /// </summary>
    /// <param name="pid">The process.</param>
    /// <param name="started">When the process started, in microseconds since the epoch: a later process given the same id is refused.</param>
    /// <param name="inputId">Names the call, so <see cref="CancelInput"/> stops it before the event goes.</param>
    /// <param name="timeoutMs">How long the call may take, in milliseconds.</param>
    /// <returns>Whether the event was sent, and whether the app shows a window now.</returns>
    public Task<Envelope<Reopened>> ReopenAsync(int pid, long? started, uint? inputId, int timeoutMs)
    {
        var deadline = Driver.Deadline.In(timeoutMs);
        return Blocking(() =>
        {
            var reopened = Driver.Launch.Reopen(pid, started is { } given ? (ulong)Math.Max(given, 0) : null, inputId, deadline);
            return new Reopened(reopened.Sent, reopened.Window);
        });
    }

    /// <summary>The windows of a process.</summary>
    /// <param name="pid">The process.</param>
    /// <returns>The windows the app lists through accessibility, and the ones only the window server shows.</returns>
    public Task<Envelope<IReadOnlyList<RawWindow>>> ListWindowsAsync(int pid) =>
        Blocking(() => Mapping.Of(Driver.Windows.List(pid)));

    /// <summary>Reads the accessibility tree of one window.</summary>
    /// <param name="request">Which window, and how much of it.</param>
    /// <returns>The tree. Its refs name the elements in <see cref="ActAsync"/>.</returns>
    public Task<Envelope<RawSnapshot>> SnapshotAsync(SnapshotRequest request)
    {
        if (request is null) return Missing<RawSnapshot>();
        var deadline = Driver.Deadline.In(request.TimeoutMs);
        return Blocking(() => Mapping.Of(Driver.Snapshot.Take(
            new Driver.SnapshotRequest(request.Pid, Math.Max(request.MaxDepth, 0), request.Interactive, request.OffscreenItems, deadline),
            Driver.Windows.ParseId(request.WindowId))));
    }

    /// <summary>
    /// Reads the app's status items in the menu bar, as a snapshot of their own: an <c>application</c> holding a
    /// <c>menubar</c> of one node per item, with its open menu or the popover it shows.
    /// </summary>
    /// <param name="request">Which process, and how much to read.</param>
    /// <returns>The snapshot; null data when the app shows no status item.</returns>
    public Task<Envelope<RawSnapshot?>> StatusItemsAsync(StatusItemsRequest request)
    {
        if (request is null) return Missing<RawSnapshot?>();
        var deadline = Driver.Deadline.In(request.TimeoutMs);
        return Blocking(() => Driver.StatusItems.Take(
            new Driver.SnapshotRequest(request.Pid, Math.Max(request.MaxDepth, 0), request.Interactive, request.OffscreenItems, deadline)) is { } snapshot
            ? Mapping.Of(snapshot)
            : null);
    }

    /// <summary>Whether an app shows in the Dock. An app that does not, such as a menu bar app, may run with no window at all.</summary>
    /// <param name="pid">The process.</param>
    /// <returns>Whether the app shows in the Dock; null when no app runs as <paramref name="pid"/>.</returns>
    public bool? InDock(int pid)
    {
        // The calling thread may have no autorelease pool of its own, and AppKit autoreleases what it answers.
        var pool = Driver.ObjC.objc_autoreleasePoolPush();
        try
        {
            return Driver.Launch.InDock(pid);
        }
        finally
        {
            Driver.ObjC.objc_autoreleasePoolPop(pool);
        }
    }

    /// <summary>Does one action on the element a ref names.</summary>
    /// <param name="request">The ref, the action, and what the action needs.</param>
    /// <returns>Nothing, once the action is done.</returns>
    public Task<Envelope<Nothing>> ActAsync(ActRequest request)
    {
        if (request is null) return Missing<Nothing>();
        var deadline = Driver.Deadline.In(request.TimeoutMs);
        return Blocking(() =>
        {
            var reference = Required(request.Ref);
            var name = Required(request.Action);
            string Value() => request.Value ?? throw Driver.Failure.Refused(Driver.Codes.InvalidArgs, $"{name} needs a value");
            var action = name switch
            {
                "click" => new Driver.ActionRequest(Driver.ActionKind.Click),
                "doubleClick" => new Driver.ActionRequest(Driver.ActionKind.DoubleClick),
                "rightClick" => new Driver.ActionRequest(Driver.ActionKind.RightClick),
                "focus" => new Driver.ActionRequest(Driver.ActionKind.Focus),
                "clear" => new Driver.ActionRequest(Driver.ActionKind.Clear),
                "check" => new Driver.ActionRequest(Driver.ActionKind.Check, Wanted: true),
                "uncheck" => new Driver.ActionRequest(Driver.ActionKind.Check, Wanted: false),
                "scrollTo" => new Driver.ActionRequest(Driver.ActionKind.ScrollTo),
                "hover" => new Driver.ActionRequest(Driver.ActionKind.Hover),
                "setValue" => new Driver.ActionRequest(Driver.ActionKind.SetValue, Value()),
                "selectAll" => new Driver.ActionRequest(Driver.ActionKind.SelectAll),
                "select" => new Driver.ActionRequest(Driver.ActionKind.Select, Value()),
                "scroll" => new Driver.ActionRequest(Driver.ActionKind.Scroll, Direction: request.Direction ?? "down", Pages: request.Pages ?? 0.5),
                "type" => new Driver.ActionRequest(Driver.ActionKind.Type, Value(), Physical: request.Physical ?? false),
                _ => throw Driver.Failure.Refused(Driver.Codes.InvalidArgs, $"no action \"{name}\""),
            };
            Driver.Actions.Act(reference, action, request.InputId, deadline);
            return Nothing.Value;
        });
    }

    /// <summary>A fresh id for one call's input, unique in this process.</summary>
    /// <returns>The id, never 0.</returns>
    public uint InputId() => Driver.Runs.NextInputId();

    /// <summary>Stops the call given <paramref name="inputId"/>: it sends no input from then on.</summary>
    /// <param name="inputId">The id the call was given.</param>
    public void CancelInput(uint inputId) => Driver.Runs.Cancel(inputId);

    /// <summary>Types text as keystrokes into a window, without naming a control: the one that holds the focus gets it.</summary>
    /// <param name="request">The window, the text, and how it is sent.</param>
    /// <returns>Nothing, once the text is typed.</returns>
    public Task<Envelope<Nothing>> TypeTextAsync(TypeTextRequest request)
    {
        if (request is null) return Missing<Nothing>();
        var deadline = Driver.Deadline.In(request.TimeoutMs);
        return Blocking(() =>
        {
            Driver.Actions.TypeWindow(request.Pid, Driver.Windows.ParseId(request.WindowId), Required(request.Text), request.Physical, request.InputId, deadline);
            return Nothing.Value;
        });
    }

    /// <summary>Presses a key or a shortcut, such as <c>cmd+a</c> or <c>return</c>, into a window.</summary>
    /// <param name="request">The window, the key, and how it is sent.</param>
    /// <returns>The text a Copy or Cut took, when <see cref="PressRequest.BackgroundEdits"/> is on.</returns>
    public Task<Envelope<Pressed>> PressAsync(PressRequest request)
    {
        if (request is null) return Missing<Pressed>();
        var deadline = Driver.Deadline.In(request.TimeoutMs);
        return Blocking(() =>
        {
            var window = Driver.Windows.ParseId(request.WindowId);
            var combo = Required(request.Combo);
            var edits = request.BackgroundEdits == true ? new Driver.BackgroundEdits(true, request.Paste) : Driver.BackgroundEdits.Off;
            string? Send(Action beforeSend) =>
                Driver.Actions.Press(request.Pid, window, combo, request.Physical, request.FocusedRef, edits, request.InputId, deadline, beforeSend);
            var copied = request.ClipboardHolder is { } holder && WritesClipboard(combo)
                ? Driver.Clipboard.AroundPress(holder, deadline, Send)
                : Send(static () => { });
            return new Pressed(copied);
        });
    }

    /// <summary>
    /// Ends the hold of <paramref name="holder"/> (a <see cref="PressRequest.ClipboardHolder"/>) on the clipboard.
    /// Once no session holds it, the clipboard saved before the first Copy or Cut goes back, unless something other
    /// than a session's key wrote it since.
    /// </summary>
    /// <param name="holder">The id the presses were given.</param>
    /// <returns>Whether the clipboard went back. Never what it holds.</returns>
    public Task<Envelope<ReleasedClipboard>> ReleaseClipboardAsync(uint holder) =>
        Blocking(() => new ReleasedClipboard(Driver.Clipboard.Release(holder) == Driver.Released.Restored));

    /// <summary>
    /// Checks that a key combo can be pressed on this Mac's keyboard layout, the way <see cref="PressAsync"/> reads
    /// it, and sends nothing.
    /// </summary>
    /// <param name="combo">The key or shortcut.</param>
    /// <returns>Nothing when the combo can be pressed; the error <see cref="PressAsync"/> would answer otherwise.</returns>
    public Task<Envelope<Nothing>> CheckComboAsync(string combo) =>
        Blocking(() =>
        {
            Driver.Input.CheckCombo(Required(combo));
            return Nothing.Value;
        });

    /// <summary>Brings a window and its app forward.</summary>
    /// <param name="pid">The process the window belongs to.</param>
    /// <param name="windowId">The window's id.</param>
    /// <param name="inputId">Names the call, so <see cref="CancelInput"/> stops it before it changes the focus.</param>
    /// <param name="timeoutMs">How long the call may take, in milliseconds; 60 seconds when null.</param>
    /// <returns>Nothing, once the window is in front.</returns>
    public Task<Envelope<Nothing>> FocusWindowAsync(int pid, string windowId, uint? inputId = null, int? timeoutMs = null)
    {
        var deadline = Driver.Deadline.In(timeoutMs ?? DefaultTimeoutMs);
        return Blocking(() =>
        {
            Driver.Actions.FocusWindow(pid, Driver.Windows.ParseId(windowId), inputId, deadline);
            return Nothing.Value;
        });
    }

    /// <summary>Closes a window as its close button does, and answers once it left the app's windows.</summary>
    /// <param name="pid">The process the window belongs to.</param>
    /// <param name="windowId">The window's id.</param>
    /// <param name="inputId">Names the call, so <see cref="CancelInput"/> stops it before the button is pressed.</param>
    /// <param name="timeoutMs">How long the call may take, in milliseconds; 60 seconds when null.</param>
    /// <returns>Nothing, once the window is closed.</returns>
    public Task<Envelope<Nothing>> CloseWindowAsync(int pid, string windowId, uint? inputId = null, int? timeoutMs = null)
    {
        var deadline = Driver.Deadline.In(timeoutMs ?? DefaultTimeoutMs);
        return Blocking(() =>
        {
            Driver.Actions.CloseWindow(pid, Driver.Windows.ParseId(windowId), inputId, deadline);
            return Nothing.Value;
        });
    }

    /// <summary>
    /// Sends physical pointer input at a point on screen. It moves the user's pointer. With a
    /// <paramref name="target"/>, no click goes once another window, a new sheet, or another app took the focus from
    /// that window.
    /// </summary>
    /// <param name="x">The point's horizontal position, in screen points.</param>
    /// <param name="y">The point's vertical position, in screen points.</param>
    /// <param name="kind"><c>tap</c>, <c>doubleTap</c>, <c>secondaryTap</c> or <c>hover</c>.</param>
    /// <param name="inputId">Names the call, so <see cref="CancelInput"/> stops what it has yet to send.</param>
    /// <param name="timeoutMs">How long the call may take, in milliseconds; 60 seconds when null.</param>
    /// <param name="target">The window the point was taken in.</param>
    /// <returns>Nothing, once the input is sent.</returns>
    public Task<Envelope<Nothing>> PointerAsync(double x, double y, string kind, uint? inputId = null, int? timeoutMs = null, PointerTarget? target = null)
    {
        var deadline = Driver.Deadline.In(timeoutMs ?? DefaultTimeoutMs);
        return Blocking(() =>
        {
            Driver.Actions.PointerAt(x, y, Required(kind), inputId, deadline, ParsePointerTarget(target));
            return Nothing.Value;
        });
    }

    /// <summary>
    /// Moves the user's pointer to a point on screen, sending drag events while the request's
    /// <see cref="MouseMoveRequest.PointerHolder"/> has a button down. With a <see cref="MouseMoveRequest.Target"/>, it
    /// stops once another window or app is on top at the point; while dragging, once another app is.
    /// </summary>
    /// <param name="request">Where to, in how many steps, and for whom.</param>
    /// <returns>Nothing, once the pointer is there.</returns>
    public Task<Envelope<Nothing>> MouseMoveAsync(MouseMoveRequest request)
    {
        if (request is null) return Missing<Nothing>();
        var deadline = Driver.Deadline.In(request.TimeoutMs);
        return Blocking(() =>
        {
            Driver.Actions.MouseMove(request.X, request.Y, request.Steps, request.PointerHolder, request.InputId, deadline, ParsePointerTarget(request.Target));
            return Nothing.Value;
        });
    }

    /// <summary>
    /// Presses a mouse button down at a point on screen and leaves it down, until <see cref="MouseUpAsync"/> or
    /// <see cref="ReleasePointerAsync"/> releases it.
    /// </summary>
    /// <param name="request">Where, which button, and for whom.</param>
    /// <returns>Nothing, once the button is down.</returns>
    public Task<Envelope<Nothing>> MouseDownAsync(MouseDownRequest request)
    {
        if (request is null) return Missing<Nothing>();
        var deadline = Driver.Deadline.In(request.TimeoutMs);
        return Blocking(() =>
        {
            Driver.Actions.MouseDown(request.X, request.Y, Required(request.Button), request.PointerHolder, request.InputId, deadline, ParsePointerTarget(request.Target));
            return Nothing.Value;
        });
    }

    /// <summary>Releases a button the holder has down, at its last point. A button it does not hold sends nothing.</summary>
    /// <param name="request">Which button, and whose.</param>
    /// <returns>Nothing, once the button is up.</returns>
    public Task<Envelope<Nothing>> MouseUpAsync(MouseUpRequest request)
    {
        if (request is null) return Missing<Nothing>();
        var deadline = Driver.Deadline.In(request.TimeoutMs);
        return Blocking(() =>
        {
            Driver.Actions.MouseUp(Required(request.Button), request.PointerHolder, request.InputId, deadline);
            return Nothing.Value;
        });
    }

    /// <summary>Releases every button <paramref name="holder"/> still has down, so the user's mouse button never stays stuck.</summary>
    /// <param name="holder">The <see cref="MouseDownRequest.PointerHolder"/> the presses were given.</param>
    /// <returns>How many buttons were released.</returns>
    public Task<Envelope<ReleasedPointer>> ReleasePointerAsync(uint holder) =>
        Blocking(() => new ReleasedPointer(Driver.Actions.ReleasePointer(holder)));

    private static Driver.PointTarget? ParsePointerTarget(PointerTarget? target)
    {
        if (target is null) return null;
        var sheet = !target.Sheet ? Driver.Sheet.None : target.SheetId is { } key ? Driver.Sheet.Named(key) : Driver.Sheet.Unnamed;
        return new Driver.PointTarget(target.Pid, Driver.Windows.ParseId(target.WindowId), sheet, target.Content ?? false);
    }

    /// <summary>Captures a window into a PNG file. It needs the Screen Recording permission.</summary>
    /// <param name="request">The window, and where the file goes.</param>
    /// <returns>The scale of the display the window is on.</returns>
    public Task<Envelope<ScreenshotResult>> ScreenshotAsync(ScreenshotRequest request)
    {
        if (request is null) return Missing<ScreenshotResult>();
        var deadline = Driver.Deadline.In(request.TimeoutMs);
        return Blocking(() => new ScreenshotResult(Driver.Machine.Screenshot(Driver.Windows.ParseId(request.WindowId), Required(request.Path), deadline)));
    }

    /// <summary>Reads every item of an app's menu bar, with their submenus, with the menus closed.</summary>
    /// <param name="pid">The process.</param>
    /// <param name="timeoutMs">How long the read may take, in milliseconds.</param>
    /// <returns>The items of the menu bar.</returns>
    public Task<Envelope<IReadOnlyList<RawMenuItem>>> MenuBarAsync(int pid, int timeoutMs)
    {
        var deadline = Driver.Deadline.In(timeoutMs);
        return Blocking(() => Mapping.Of(Driver.AppMenu.Read(pid, deadline)));
    }

    /// <summary>
    /// Reads the items of one menu of an app's menu bar, the one a path of titles opens, with the menus closed and
    /// without reading any other menu.
    /// </summary>
    /// <param name="request">The process and the path.</param>
    /// <returns>The items of that menu.</returns>
    public Task<Envelope<IReadOnlyList<RawMenuLevelItem>>> MenuLevelAsync(MenuLevelRequest request)
    {
        if (request is null) return Missing<IReadOnlyList<RawMenuLevelItem>>();
        var deadline = Driver.Deadline.In(request.TimeoutMs);
        return Blocking(() => Mapping.Of(Driver.AppMenu.Level(request.Pid, Titles(request.Path), deadline)));
    }

    /// <summary>Presses the menu item a path of titles names, as choosing it from the open menu does, with the menus closed.</summary>
    /// <param name="request">The process, the path, and the titles the caller read at each level.</param>
    /// <returns>Nothing, once the item is pressed.</returns>
    public Task<Envelope<Nothing>> MenuClickAsync(MenuClickRequest request)
    {
        if (request is null) return Missing<Nothing>();
        var deadline = Driver.Deadline.In(request.TimeoutMs);
        return Blocking(() =>
        {
            var levels = new List<List<string>>();
            foreach (var level in Required(request.Titles)) levels.Add(Titles(level));
            Driver.AppMenu.Click(request.Pid, Titles(request.Path), levels, request.InputId, deadline);
            return Nothing.Value;
        });
    }

    /// <summary>Whether a combo parses as a Copy or Cut, which an app answers by writing the general pasteboard.</summary>
    private static bool WritesClipboard(string combo)
    {
        try
        {
            return Driver.Input.ParseCombo(combo).WritesClipboard;
        }
        catch (Driver.Failure)
        {
            return false;
        }
    }

    /// <summary>A list of titles: every one must be there.</summary>
    private static List<string> Titles(IReadOnlyList<string>? titles)
    {
        var list = new List<string>(Required(titles).Count);
        foreach (var title in titles!) list.Add(Required(title));
        return list;
    }

    /// <summary>An argument that must be given; null in its place refuses the call before anything is sent.</summary>
    private static T Required<T>(T? value)
        where T : class =>
        value ?? throw MissingArgument();

    private static Driver.Failure MissingArgument() =>
        Driver.Failure.Refused(Driver.Codes.InvalidArgs, "an argument of the call is missing or of the wrong type");

    /// <summary>The answer of a call whose request is null: nothing is sent.</summary>
    private static Task<Envelope<T>> Missing<T>() => Task.FromResult(Envelope<T>.Failure(Mapping.Of(MissingArgument())));

    /// <summary>Runs a call on a thread of its own and answers its envelope: its data, or the failure it threw.</summary>
    private static Task<Envelope<T>> Blocking<T>(Func<T> work) =>
        OnOwnThread(() =>
        {
            try
            {
                return Envelope<T>.Success(work());
            }
            catch (Driver.Failure failure)
            {
                return Envelope<T>.Failure(Mapping.Of(failure));
            }
            catch (Exception error)
            {
                return Envelope<T>.Failure(Mapping.Of(
                    Driver.Failure.Unconfirmed(Driver.Codes.Internal, $"the native call failed: {error.GetType().Name}: {error.Message}")));
            }
        });

    /// <summary>
    /// Runs work on a thread of its own, in an autorelease pool. A call sleeps and polls the app for a second or
    /// more, so a pool of few threads would hold up the calls that come meanwhile; and such a thread has no
    /// autorelease pool, so what AppKit and Foundation autorelease would otherwise stay for as long as it lives.
    /// <paramref name="work"/> must not throw.
    /// </summary>
    private static Task<T> OnOwnThread<T>(Func<T> work) =>
        Task.Factory.StartNew(
            () =>
            {
                Driver.Ax.Init();
                var pool = Driver.ObjC.objc_autoreleasePoolPush();
                try
                {
                    return work();
                }
                finally
                {
                    Driver.ObjC.objc_autoreleasePoolPop(pool);
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default);
}
