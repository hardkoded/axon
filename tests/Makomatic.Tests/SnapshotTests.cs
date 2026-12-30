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
}
