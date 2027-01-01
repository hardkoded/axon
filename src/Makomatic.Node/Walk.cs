namespace Makomatic.Internal;

/// <summary>
/// The walk that builds a snapshot's tree, one node at a time and in reading order, so refs, names taken from
/// content, the node budget, and the deadline all fall where a walk with no read-ahead puts them. The requests behind
/// it are sent ahead by pool threads (<see cref="ReadAhead"/>); the walk reads their answers, or asks itself.
/// </summary>
internal sealed class Walk(SnapshotRequest request, Home home)
{
    private readonly int pid = request.Pid;
    private readonly string snapshot = Refs.SnapshotId();
    private readonly int maxDepth = Math.Max(request.MaxDepth, 1);
    private readonly bool interactive = request.Interactive;
    private readonly bool offscreenItems = request.OffscreenItems;
    private readonly Deadline deadline = request.Deadline;

    /// <summary>Elements the walk does not go into, as if their parent did not list them.</summary>
    private readonly List<Element> leftOut = [];
    private readonly List<(string Reference, RefEntry Entry)> refs = [];

    /// <summary>The text of every text node read so far, in reading order, pruned ones too.</summary>
    private readonly List<string> content = [];

    /// <summary>The children of long lists left for the end of the read, in the order the walk met the lists.</summary>
    private readonly List<DeferredList> deferred = [];
    private Element? focused;

    /// <summary>The app did not answer which element holds its focus in time: no node reads as focused, and the read is incomplete.</summary>
    private bool focusUnknown;
    private List<Rect>? drawn;
    private int nodes;
    private bool complete = true;
    private bool timedOut;
    private bool rootUnread;

    /// <summary>How many reads of an element that still exists failed; a parent whose subtree lost one is truncated.</summary>
    private int lost;
    private bool truncated;
    private volatile bool stopped;
    private int scheduled;

    /// <summary>The window's own title-bar buttons, as it names them; null when it names none.</summary>
    public List<Element>? Chrome { get; init; }

    /// <summary>A test's stand-in for the error a node's read answers with, so a walk can take a failed read without an app.</summary>
    internal int? Failed { get; set; }

    /// <summary>Whether everything read so far was read whole.</summary>
    internal bool Complete => complete;

    /// <summary>Whether the window itself could not be read.</summary>
    internal bool RootUnread => rootUnread;

    /// <summary>The band of the screen, top to bottom, the window's title-bar buttons sit in.</summary>
    public (double Top, double Bottom)? TitleBar { get; init; }

    private sealed record DeferredList(int Level, Rect? Clip)
    {
        /// <summary>Where each child the walk listed sits among the list's children, in order.</summary>
        public List<int> Listed = [];

        /// <summary>The children out of view, each with its place among the list's children, in order.</summary>
        public List<(int Index, AxNode Node)> Pending = [];
    }

    private readonly record struct Mark(int Refs, int Content, int Deferred, bool Complete, bool TimedOut, bool Truncated, int Lost);

    /// <summary>Says which element holds the app's focus, or that the app did not say.</summary>
    public void Focus(Element? element, bool unknown)
    {
        focused = element;
        focusUnknown = unknown;
        complete &= !unknown;
    }

    /// <summary>A walk already stopped by the deadline.</summary>
    public void MarkTimedOut()
    {
        timedOut = true;
        complete = false;
    }

    /// <summary>Keeps the walk out of an element: its parent reads as if it did not list it.</summary>
    public void LeaveOut(Element element) => leftOut.Add(element);

    /// <summary>Notes a read of an element that still exists and did not answer: the snapshot is no longer complete.</summary>
    public void Lose(int reads = 1)
    {
        if (reads <= 0) return;
        complete = false;
        lost += reads;
    }

    /// <summary>The element that holds the app's focus.</summary>
    internal Element? Focused => focused;

    /// <summary>Whether the deadline stopped the read.</summary>
    internal bool TimedOut => timedOut;

    /// <summary>
    /// Records any stall or deadline expiry encountered while discovering detached open popup menus, even when
    /// discovery returns no menus to walk.
    /// </summary>
    internal void RecordDetachedDiscovery(bool stalled, bool expired, RawNode tree)
    {
        if (stalled)
        {
            Lose();
            tree.SubtreeTruncated = true;
        }

        if (expired || OutOfTime())
        {
            timedOut = true;
            complete = false;
            tree.SubtreeTruncated = true;
        }
    }

    /// <summary>The ref id recorded for <paramref name="target"/> during this walk, if it was emitted as a node with a ref.</summary>
    internal string? RefIdOf(Element target)
    {
        foreach (var (reference, entry) in refs)
        {
            if (entry.Element.Equals(target)) return reference;
        }

        return null;
    }

    /// <summary>How many holes the read has so far.</summary>
    public int Holes => lost;

    /// <summary>Whether the deadline passed: the snapshot is then incomplete, and says it ran out of time.</summary>
    public bool OutOfTime()
    {
        var late = deadline.Expired;
        timedOut |= late;
        complete &= !late;
        return late;
    }

    /// <summary>Whether the walk can read nothing more: the deadline passed, or the node budget is spent.</summary>
    public bool Spent()
    {
        if (OutOfTime()) return true;
        var full = nodes >= Snapshot.MaxNodes;
        truncated |= full;
        return full;
    }

    /// <summary>What macOS draws over the title bar, read the first time it is asked for in this snapshot.</summary>
    private List<Rect> Drawn()
    {
        if (home.StatusItems) return [];
        lock (this) return drawn ??= Windows.DrawnOverTitleBar(pid, home.Window);
    }

    /// <summary>
    /// Whether an element is window chrome, never one of the app's controls: a title-bar button the window names as
    /// its own (or, when it names none, one by its subrole), or a control macOS put in the title bar.
    /// </summary>
    private bool IsChrome(AxNode node, NodeRead read, int level)
    {
        var named = Chrome is not null ? Chrome.Contains(node.Element) : Roles.WindowControlName(read.Subrole) is not null;
        return named || SystemTitleBarControl(level == 2, read.AxRole, read.Bounds);
    }

    /// <summary>
    /// Whether a direct child of the window is a control macOS put in its title bar: a menu button whose middle lies
    /// in the band the title-bar buttons sit in, under one of the windows macOS draws there. The window list is asked
    /// for only for a menu button in the band.
    /// </summary>
    private bool SystemTitleBarControl(bool directChild, string axRole, Rect? bounds)
    {
        if (bounds is not { } frame || TitleBar is not { } band) return false;
        var (centerX, middle) = (frame.X + frame.Width / 2.0, frame.Y + frame.Height / 2.0);
        if (!directChild || axRole != "AXMenuButton" || middle < band.Top || middle > band.Bottom) return false;
        return Drawn().Exists(window => centerX >= window.X && centerX <= window.X + window.Width && middle >= window.Y && middle <= window.Y + window.Height);
    }

    /// <summary>
    /// Whether a row is scrolled out of its list and the list draws none of it, so its content is not read. A SwiftUI
    /// list builds an undrawn row's cells only when they are read, at tens of milliseconds each.
    /// </summary>
    private static bool UndrawnRow(AxNode node, NodeRead read, bool offscreen) => read.AxRole == "AXRow" && offscreen && node.VisibleCount() is (Ax.Success, 0);

    private static bool Offscreen(bool root, string role, Rect? bounds, Rect? clip) =>
        !root && !Snapshot.Floats(role) && bounds is { } frame && clip is { } shown && Snapshot.Outside(frame, shown);

    /// <summary>A node's read. A test sets <see cref="Failed"/> to make it answer with an AX error without asking an app.</summary>
    private NodeRead ReadNode(AxNode element) => Failed is { } error ? new NodeRead { Error = error } : element.Read();

    /// <summary>
    /// Only a closed window has no tree. Any other error leaves the window unread, so it cannot prove absence: it is a
    /// bare window of an incomplete snapshot.
    /// </summary>
    private NodeRead? FailedRoot(int error)
    {
        // The window closed after it was found: no tree, rather than an empty one that reads as complete.
        if (error == Ax.InvalidElement) return null;
        Lose();
        rootUnread = true;
        return NodeRead.BareWindow();
    }

    /// <summary>Reads one node and the levels under it; null for a node an interactive read leaves out, or one that is gone.</summary>
    public RawNode? Node(AxNode element, int level, bool root, Rect? clip)
    {
        if (nodes >= Snapshot.MaxNodes)
        {
            truncated = true;
            return null;
        }

        nodes++;
        var read = ReadNode(element);
        var bare = false;
        if (read.Error != Ax.Success)
        {
            // Still there, but the app did not answer: the read has a hole. Gone since its parent listed it, or an
            // element that refuses reads: nothing a later read would find.
            if (!root)
            {
                if (read.Error == Ax.CannotComplete) Lose();
                return null;
            }

            if (FailedRoot(read.Error) is not { } window) return null;
            read = window;
            bare = true;
        }

        if (!root && IsChrome(element, read, level)) return null;
        var role = root && read.Role == "unknown" ? "window" : read.Role;
        var secure = read.Secure;
        var taken = bare ? element.ActionsNow(read) : element.Actions(read);
        Lose(taken.Lost);

        // The name a control takes from its label element: a stall reading it leaves the name unknown, a hole in the read.
        string? labelled = null;
        if (read.TitleElement is { } titleElement)
        {
            var (stalled, text) = element.Label(titleElement);
            if (stalled) Lose();
            else labelled = text;
        }

        var textValue = secure ? null : Snapshot.ShownValue(role, read.Value);
        var name = read.Title ?? labelled ?? read.Description ?? (Roles.Text(role) ? Snapshot.Label(textValue) : null) ?? (Roles.TakesText(role) ? read.Placeholder : null);
        var node = new RawNode
        {
            Role = role,
            Name = name,
            Value = textValue,
            Description = read.Description == name ? null : read.Description,
            Hint = read.Help,
            Level = role == "heading" ? read.HeadingLevel ?? Snapshot.LevelOf(read.Value) : null,
            Placeholder = read.Placeholder,
            NativeId = read.Identifier,
            Actions = taken.Actions,
            ScrollAxes = taken.Axes,
            Bounds = read.Bounds,
        };
        var states = node.States;
        // The app's focused element is the one source: a table's cells report the table's focus as their own.
        if (focused is not null ? focused.Equals(element.Element) : !focusUnknown && read.Focused == true) states.Add("focused");
        if (read.Enabled == false) states.Add("disabled");
        if (secure) states.Add("secure");
        var toggle = Snapshot.ParseToggle(read.Value);
        if (Snapshot.Expanded(role, read.Expanded, read.Disclosing, toggle)) states.Add("expanded");
        if (Roles.Toggleable(role))
        {
            if (toggle == 1) states.Add("checked");
            else if (toggle == 2) states.Add("indeterminate");
        }

        if (Snapshot.Selected(role, read.Selected, toggle)) states.Add("selected");
        if (role == "button" && toggle == 1 && read.Subrole == "AXToggleButton") states.Add("pressed");
        if (role is "textfield" or "combobox" && Array.IndexOf(taken.Actions, "SetValue") < 0) states.Add("readonly");
        // A menu or a popover floats above the window, so the window's frame does not hide it.
        var offscreen = Offscreen(root, role, read.Bounds, clip);
        if (offscreen) states.Add("offscreen");

        // A table's row gets a ref whatever it offers: an NSTableView selects it through the table's AXSelectedRows.
        // So does an element whose one action scrolls it into view.
        if (!root && (Roles.Interactive(role) || role == "row" || Array.Exists(taken.Actions, action => action is "Click" or "SetValue" or "Select" or "Scroll" or "RightClick" or "TypeText" or "Expand" or "ScrollTo")))
        {
            node.RefId = Refs.Id(snapshot, refs.Count + 1);
            refs.Add((node.RefId, new RefEntry(element.Element, pid, home)));
        }

        var inner = Snapshot.InnerClip(role, read.Bounds, clip);
        var contentFrom = content.Count;
        if (role == "scrollbar")
        {
            // A scroll bar's arrows and page areas are its parts, not controls of their own.
        }
        else if (UndrawnRow(element, read, offscreen))
        {
            // Its content is left out, whole, not a hole in the read. The row itself stays, hidden, so a scroll can
            // bring it into view; `unread` says its name, which a row takes from that content, is missing too.
            states.Add("unread");
        }
        else if (level >= maxDepth)
        {
            var (error, count) = element.ChildCount();
            if (error == Ax.CannotComplete)
            {
                // A stalled count could hide children past the depth limit: the read has a hole.
                Lose();
                node.SubtreeTruncated = true;
            }
            else if (error == Ax.Success && count > 0)
            {
                node.ChildrenCount = count;
            }
        }
        else if (OutOfTime())
        {
            node.SubtreeTruncated = element.ChildCount() is (Ax.Success, > 0);
        }
        else
        {
            var before = lost;
            var held = element.Children(read, role, level + 1 < maxDepth);
            Lose(held.Lost);
            var children = held.Nodes;
            var count = held.Count;
            if (leftOut.Count > 0)
            {
                var kept = Array.FindAll(children, child => !leftOut.Contains(child.Element));
                count -= children.Length - kept.Length;
                children = kept;
            }

            if (count > children.Length) node.SubtreeTruncated = true;
            var outOfView = OutOfView(role, children, inner);
            var job = new DeferredList(level + 1, inner);
            for (var index = 0; index < children.Length; index++)
            {
                if (outOfView is not null && outOfView[index])
                {
                    job.Pending.Add((index, children[index]));
                    continue;
                }

                if (OutOfTime())
                {
                    node.SubtreeTruncated = true;
                    break;
                }

                if (nodes >= Snapshot.MaxNodes)
                {
                    truncated = true;
                    node.SubtreeTruncated = true;
                    break;
                }

                if (Node(children[index], level + 1, false, inner) is { } child)
                {
                    node.Children.Add(child);
                    job.Listed.Add(index);
                }
            }

            if (lost > before) node.SubtreeTruncated = true;
            // A list's children out of view are left for the end of the read, or out of it: `elided` counts them.
            if (job.Pending.Count > 0)
            {
                node.Elided = job.Pending.Count;
                if (offscreenItems)
                {
                    node.Deferred = deferred.Count;
                    deferred.Add(job);
                }
            }
        }

        if (Snapshot.OpensMenuOnClick(read.AxRole) && !states.Contains("expanded") && node.Children.Exists(child => child.Role == "menu")) states.Add("expanded");
        if (node.Name is null && Roles.NamedByContent(role)) node.Name = Snapshot.ContentName(content, contentFrom);
        if (Roles.Text(role) && node.Name is not null) content.Add(node.Name);

        if (interactive
            && !root
            && node.RefId is null
            && node.Children.Count == 0
            && node.Elided == 0
            && !node.SubtreeTruncated
            && node.ChildrenCount is null
            && !states.Contains("secure")
            && !(states.Contains("focused") && states.Contains("disabled")))
        {
            return null;
        }

        return node;
    }

    /// <summary>
    /// Which of a list's children are out of view, by index; null for a list read in order: a short one, one whose
    /// part of the screen is unknown, or one whose scan the deadline or the app stalling stopped. A child whose frame
    /// the app did not give is read in its place, and so is an open menu or a popover.
    /// </summary>
    private bool[]? OutOfView(string role, AxNode[] children, Rect? clip)
    {
        if (clip is not { } shown || !Roles.Large(role) || children.Length <= Snapshot.LongList) return null;
        var hidden = new bool[children.Length];
        for (var index = 0; index < children.Length; index++)
        {
            if (deadline.Expired) return null;
            var (error, frame, floats) = children[index].Place();
            if (error == Ax.CannotComplete) return null;
            hidden[index] = error == Ax.Success && !floats && frame is { } placed && Snapshot.Outside(placed, shown);
        }

        return hidden;
    }

    /// <summary>
    /// Reads the children left for the end, list by list, in the order the walk met them, while the node budget and
    /// the deadline allow. A child the budget, the deadline, or a stall cuts short is taken back whole and the rest
    /// stay out: they are out of view, so the read is still whole for what the window shows.
    /// </summary>
    public void Fill(RawNode tree)
    {
        for (var id = 0; id < deferred.Count; id++)
        {
            var job = deferred[id];
            var (listed, pending) = (job.Listed, job.Pending);
            job.Listed = [];
            job.Pending = [];
            var done = 0;
            var read = new List<(int Index, RawNode Node)>();
            foreach (var (index, element) in pending)
            {
                if (deadline.Expired || nodes >= Snapshot.MaxNodes) break;
                var mark = new Mark(refs.Count, content.Count, deferred.Count, complete, timedOut, truncated, lost);
                var child = Node(element, job.Level, false, job.Clip);
                if (truncated != mark.Truncated || timedOut != mark.TimedOut || complete != mark.Complete || lost != mark.Lost)
                {
                    // Takes back everything read since the mark: its refs, its text, the lists found in it, and what it cut.
                    refs.RemoveRange(mark.Refs, refs.Count - mark.Refs);
                    content.RemoveRange(mark.Content, content.Count - mark.Content);
                    deferred.RemoveRange(mark.Deferred, deferred.Count - mark.Deferred);
                    (complete, timedOut, truncated, lost) = (mark.Complete, mark.TimedOut, mark.Truncated, mark.Lost);
                    break;
                }

                done++;
                if (child is not null) read.Add((index, child));
            }

            if (Find(tree, id) is not { } list) continue;
            list.Elided = pending.Count - done;
            Merge(list.Children, listed, read);
        }
    }

    /// <summary>The node that holds the deferred children numbered <paramref name="id"/>; null when an interactive read left it out.</summary>
    private static RawNode? Find(RawNode node, int id)
    {
        if (node.Deferred == id) return node;
        foreach (var child in node.Children)
        {
            if (Find(child, id) is { } found) return found;
        }

        return null;
    }

    /// <summary>Puts the children read late back in their places among the ones listed in order. Both are in order.</summary>
    internal static void Merge<T>(List<T> children, List<int> listed, List<(int Index, T Node)> read)
    {
        if (read.Count == 0) return;
        var early = children.ToArray();
        children.Clear();
        var (a, b) = (0, 0);
        while (a < early.Length || b < read.Count)
        {
            if (b >= read.Count || (a < early.Length && listed[a] < read[b].Index)) children.Add(early[a++]);
            else children.Add(read[b++].Node);
        }
    }

    /// <summary>Ends the read-ahead: requests not yet sent are dropped.</summary>
    public void Stop() => stopped = true;

    /// <summary>The snapshot of a walk that read <paramref name="tree"/>, its refs kept for the actions that name them.</summary>
    public RawSnapshot Finish(RawNode tree, string? windowId, string? windowTitle)
    {
        Stop();
        Refs.InsertAll(refs);
        return new RawSnapshot
        {
            SnapshotId = snapshot,
            Complete = complete,
            TimedOut = timedOut,
            RootUnread = rootUnread,
            Truncated = truncated,
            RefCount = refs.Count,
            Tree = tree,
            WindowId = windowId,
            WindowTitle = windowTitle,
        };
    }

    /// <summary>
    /// Sends the requests of a subtree ahead of the walk, on pool threads: each node's attributes, then what its role
    /// asks for and its children, by the walk's own rules. It builds nothing: every answer stays with its
    /// <see cref="AxNode"/>, where the walk finds it.
    /// </summary>
    public void ReadAhead(AxNode node, Rect? clip)
    {
        if (!Pool.Enabled) return;
        Pool.Push(() => Ahead(node, 1, true, clip));
    }

    private void Ahead(AxNode node, int level, bool root, Rect? clip)
    {
        if (stopped || deadline.Expired || Interlocked.Increment(ref scheduled) > Snapshot.MaxNodes) return;
        var read = node.Read();
        if (read.Error != Ax.Success || stopped) return;
        if (!root && IsChrome(node, read, level)) return;
        var role = root && read.Role == "unknown" ? "window" : read.Role;
        Pool.Push(() =>
        {
            if (stopped) return;
            node.Actions(read);
            if (read.TitleElement is { } title) node.Label(title);
        });
        if (role == "scrollbar") return;
        if (UndrawnRow(node, read, Offscreen(root, role, read.Bounds, clip))) return;
        if (level >= maxDepth)
        {
            node.ChildCount();
            return;
        }

        var children = node.Children(read, role, level + 1 < maxDepth).Nodes;
        if (children.Length == 0 || stopped) return;
        var inner = Snapshot.InnerClip(role, read.Bounds, clip);
        bool[]? hidden = null;
        if (inner is { } shown && Roles.Large(role) && children.Length > Snapshot.LongList)
        {
            hidden = PlaceAhead(children, shown);
            if (stopped) return;
        }

        // The newest work runs first, so the first child is queued last: the pool then reads in the walk's order.
        if (hidden is not null && offscreenItems)
        {
            for (var index = children.Length - 1; index >= 0; index--)
            {
                if (hidden[index]) Queue(children[index], level + 1, inner);
            }
        }

        for (var index = children.Length - 1; index >= 0; index--)
        {
            if (hidden is null || !hidden[index]) Queue(children[index], level + 1, inner);
        }
    }

    private void Queue(AxNode child, int level, Rect? clip) => Pool.Push(() => Ahead(child, level, false, clip));

    /// <summary>Asks where each child of a long list is, a slice of the list per pool thread, and says which are out of view.</summary>
    private bool[] PlaceAhead(AxNode[] children, Rect shown)
    {
        var slices = Math.Min(Pool.Threads, Math.Max(children.Length / 16, 1));
        var size = (children.Length + slices - 1) / slices;
        using var left = new CountdownEvent(slices);
        for (var slice = 0; slice < slices; slice++)
        {
            var (from, to) = (slice * size, Math.Min((slice + 1) * size, children.Length));
            Action scan = () =>
            {
                try
                {
                    for (var index = from; index < to && !stopped; index++) children[index].Place();
                }
                finally
                {
                    left.Signal();
                }
            };
            if (slice == slices - 1) scan();
            else Pool.Push(scan);
        }

        // A pool thread that waits here runs queued work meanwhile, so lists inside lists never wait on each other.
        while (!left.IsSet)
        {
            if (!Pool.RunOne()) left.Wait(1);
        }

        var hidden = new bool[children.Length];
        for (var index = 0; index < children.Length && !stopped; index++)
        {
            var (error, frame, floats) = children[index].Place();
            hidden[index] = error == Ax.Success && !floats && frame is { } placed && Snapshot.Outside(placed, shown);
        }

        return hidden;
    }
}
