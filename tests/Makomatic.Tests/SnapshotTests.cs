using Makomatic.Cli;

namespace Makomatic.Tests;

public sealed class SnapshotTests
{
    [MacOsFact]
    public void Leaves_the_window_bare_and_unread_for_a_failed_root_read_that_is_not_a_closed_window()
    {
        var pid = Environment.ProcessId;
        SnapshotRequest Request() => new(pid, 8, false, false, Deadline.In(60_000));
        var window = Element.Application(pid);
        window.SetTimeout(0.05f);
        int[] errors =
        [
            Ax.CannotComplete,
            -25200, // kAXErrorFailure
            Ax.NoValue,
            -25205, // kAXErrorAttributeUnsupported
            -25208, // kAXErrorNotImplemented
        ];
        foreach (var error in errors)
        {
            var walk = new Walk(Request(), Home.Of(1)) { Failed = error };
            var node = walk.Node(new AxNode(window, true), 1, true, null);
            Assert.True(node is not null, $"{error} left no window");
            Assert.Equal("window", node.Role);
            Assert.False(walk.Complete, $"{error}");
            Assert.True(walk.RootUnread, $"{error}");
        }

        var closed = new Walk(Request(), Home.Of(1)) { Failed = Ax.InvalidElement };
        Assert.Null(closed.Node(new AxNode(window, true), 1, true, null));
        Assert.False(closed.RootUnread);
    }

    [Fact]
    public void Outlines_a_window_that_was_not_read_as_incomplete_never_as_running_out_of_time()
    {
        var snapshot = new RawSnapshot
        {
            SnapshotId = "s",
            Complete = false,
            RootUnread = true,
            Tree = new RawNode { Role = "window" },
        };

        Assert.StartsWith("window (incomplete: the window could not be read)\n", Outline.Of(snapshot, false), StringComparison.Ordinal);
    }

    [Fact]
    public void Recognizes_menu_buttons_open_menus_and_menu_bar_parents()
    {
        Assert.True(Snapshot.OpensMenuOnClick("AXMenuButton"));
        Assert.True(Snapshot.OpensMenuOnClick("AXPopUpButton"));
        Assert.False(Snapshot.OpensMenuOnClick("AXButton"));

        var withoutMenu = new RawNode { Role = "window", Children = [new RawNode { Role = "toolbar" }] };
        Assert.False(Snapshot.HasMenu(withoutMenu));
        var withMenu = new RawNode
        {
            Role = "window",
            Children = [new RawNode { Role = "toolbar", Children = [new RawNode { Role = "menubutton", Children = [new RawNode { Role = "menu" }] }] }],
        };
        Assert.True(Snapshot.HasMenu(withMenu));

        Assert.True(Snapshot.IsMenuBarParentRole("AXMenuBarItem"));
        Assert.True(Snapshot.IsMenuBarParentRole("AXMenuBar"));
        Assert.True(Snapshot.IsMenuBarParentRole("AXExtrasMenuBar"));
        Assert.False(Snapshot.IsMenuBarParentRole("AXApplication"));
        Assert.False(Snapshot.IsMenuBarParentRole("AXWindow"));
        Assert.False(Snapshot.IsMenuBarParentRole("AXMenuButton"));
    }

    [Fact]
    public void Attributes_detached_menus_to_their_owner_window_only()
    {
        var winA = new Rect(100, 100, 320, 240);
        var winB = new Rect(500, 100, 320, 240);
        (uint, Rect)[] regular = [(1, winA), (2, winB)];
        static bool Belongs(uint target, uint? explicitOwner, uint? action, uint? active, Rect bounds, (uint, Rect)[] windows) =>
            Snapshot.DetachedMenuBelongsToWindow(target, explicitOwner, action, active, bounds, windows);

        // Explicit owner window wins regardless of action owner, bounds, or active window.
        var overB = new Rect(540, 140, 120, 80);
        Assert.True(Belongs(1, 1, 2, 2, overB, regular));
        Assert.False(Belongs(2, 1, 2, 2, overB, regular));

        // Driver action owner wins over overlapping geometry and key window (non-key window clicked while overlapping).
        (uint, Rect)[] overlapping = [(1, winA), (2, new Rect(150, 120, 320, 240))];
        var overA = new Rect(120, 140, 180, 120);
        Assert.False(Belongs(1, null, 2, 1, overA, overlapping));
        Assert.True(Belongs(2, null, 2, 1, overA, overlapping));

        // Adjacent neighbor: popup anchored at active Window A's right edge spilling over Window B stays with Window A.
        var neighborB = new Rect(421, 100, 320, 240);
        var spilling = new Rect(420, 150, 160, 100);
        Assert.True(Belongs(1, null, null, 1, spilling, [(1, winA), (2, neighborB)]));
        Assert.False(Belongs(2, null, null, 1, spilling, [(1, winA), (2, neighborB)]));

        // Detached popup positioned over Window A belongs only to Window A, not unrelated Window B.
        Assert.True(Belongs(1, null, null, 1, overA, regular));
        Assert.False(Belongs(2, null, null, 1, overA, regular));

        // Background click or keyboard-opened popup over disjoint Window B: an earlier action in Window A never steals it.
        Assert.False(Belongs(1, null, 1, 1, overB, regular));
        Assert.True(Belongs(2, null, 1, 1, overB, regular));

        // Overlapping windows break ties with active window; with no active/action/explicit owner, leave unresolved.
        Assert.True(Belongs(1, null, null, 1, overA, overlapping));
        Assert.False(Belongs(2, null, null, 1, overA, overlapping));
        Assert.False(Belongs(1, null, null, null, overA, overlapping));
        Assert.False(Belongs(2, null, null, null, overA, overlapping));

        // Detached panel outside all windows uses active owner, and never leaks when neither is attributable.
        var elsewhere = new Rect(950, 500, 150, 90);
        Assert.True(Belongs(1, null, null, 1, elsewhere, regular));
        Assert.False(Belongs(2, null, null, 1, elsewhere, regular));
        Assert.False(Belongs(1, null, null, null, elsewhere, regular));
        Assert.False(Belongs(2, null, null, null, elsewhere, regular));

        // Single-window app with no active window still attributes to that only window.
        Assert.True(Belongs(1, null, null, null, elsewhere, [(1, winA)]));
    }

    [Fact]
    public void Records_stalled_unread_candidates_and_deadline_expiry_from_detached_menu_discovery()
    {
        Assert.True(Snapshot.HasUnreadStalled([10, 20], [20]));
        Assert.False(Snapshot.HasUnreadStalled([10], [10, 20]));
        Assert.False(Snapshot.HasUnreadStalled([], [10]));

        static SnapshotRequest Request(Deadline deadline) => new(0, 8, false, false, deadline);

        var stalledWalk = new Walk(Request(Deadline.In(60_000)), Home.Of(1));
        var tree = new RawNode { Role = "window" };
        stalledWalk.RecordDetachedDiscovery(true, false, tree);
        Assert.False(stalledWalk.Complete);
        Assert.Equal(1, stalledWalk.Holes);
        Assert.False(stalledWalk.TimedOut);
        Assert.True(tree.SubtreeTruncated);

        // Expiry records timeout even when discovery returned no menus.
        var lateWalk = new Walk(Request(Deadline.In(0)), Home.Of(1));
        var lateTree = new RawNode { Role = "window" };
        lateWalk.RecordDetachedDiscovery(false, false, lateTree);
        Assert.False(lateWalk.Complete);
        Assert.True(lateWalk.TimedOut);
        Assert.True(lateTree.SubtreeTruncated);
    }

    [Fact]
    public void Marks_detached_popup_menu_originating_control_as_expanded_without_affecting_context_menu_targets()
    {
        var tree = new RawNode
        {
            Role = "window",
            Children =
            [
                new RawNode
                {
                    Role = "toolbar",
                    Children =
                    [
                        new RawNode { RefId = "@s1:e1", Role = "menubutton" },
                        new RawNode { RefId = "@s1:e2", Role = "combobox" },
                        new RawNode { RefId = "@s1:e3", Role = "button" },
                    ],
                },
                new RawNode { Role = "menu" },
            ],
        };

        // Detached popup menu's originating menubutton without AXExpanded or inline menu child becomes expanded once.
        Assert.True(Snapshot.MarkExpandedByRef(tree, "@s1:e1"));
        Assert.True(Snapshot.MarkExpandedByRef(tree, "@s1:e1"));
        Assert.Equal(["expanded"], tree.Children[0].Children[0].States);

        // Detached popup menu's originating combobox (AXPopUpButton) becomes expanded too.
        Assert.True(Snapshot.MarkExpandedByRef(tree, "@s1:e2"));
        Assert.Equal(["expanded"], tree.Children[0].Children[1].States);

        // Ordinary button right-clicked for a context menu is not marked expanded.
        Assert.True(Snapshot.MarkExpandedByRef(tree, "@s1:e3"));
        Assert.Empty(tree.Children[0].Children[2].States);

        // Unknown ref leaves tree unchanged.
        Assert.False(Snapshot.MarkExpandedByRef(tree, "@s1:e99"));
    }
}
