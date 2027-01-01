namespace Makomatic.Tests;

/// <summary>Ported from the <c>tests</c> module of <c>crates/e2e-desktop-napi/src/windows.rs</c>.</summary>
public sealed class WindowsTests
{
    private const long MenuLayer = 101;

    // Windows loads CoreGraphics when first used.
    [MacOsFact]
    public void Lists_only_onscreen_menu_layer_windows_for_pid()
    {
        var rect = new Rect(10, 20, 100, 80);
        static Windows.ServerWindow Window(uint id, int pid, long layer, bool onscreen, Rect? bounds) => new(id, pid, layer, bounds, onscreen, null);
        List<Windows.ServerWindow> windows =
        [
            Window(1, 7, 0, true, rect),
            Window(2, 7, MenuLayer, true, rect),
            Window(3, 7, MenuLayer, false, rect),
            Window(4, 8, MenuLayer, true, rect),
            Window(5, 7, MenuLayer, true, null),
        ];
        Assert.Equal([new Windows.MenuWindow(2, rect), new Windows.MenuWindow(5, null)], Windows.MenuWindowsIn(7, windows));
        Assert.Equal([(1u, rect)], Windows.RegularWindowBoundsIn(7, windows));
        Assert.Empty(Windows.MenuWindowsIn(9, windows));
    }

    [Fact]
    public void Tracks_driver_opened_popup_window_ownership_for_its_lifetime()
    {
        var state = new PopupOwnership();
        var t0 = 1_000L;
        // Action on Window 20 with no open menus.
        state.RecordAction(20, null, [], t0);
        // New menu 101 appears -> attributed to Window 20.
        Assert.Equal(20u, state.Resolve([101], t0 + 50)[101].Window);
        // Even after the action window elapses, menu 101 keeps its owner while on screen.
        var later = t0 + PopupOwnership.ActionWindow + 1_000;
        Assert.Equal(20u, state.Resolve([101], later)[101].Window);
        // A later action on Window 10 while menu 101 is still open does not steal menu 101.
        state.RecordAction(10, null, [101], later);
        var both = state.Resolve([101, 102], later + 50);
        Assert.Equal(20u, both[101].Window);
        Assert.Equal(10u, both[102].Window);
        // Once menus close, their bindings are pruned.
        Assert.Empty(state.Resolve([], later + 100));
    }

    [Fact]
    public void Binds_opened_menu_at_action_so_late_first_snapshot_retains_owner()
    {
        var t0 = 1_000L;
        var afterWindow = t0 + PopupOwnership.ActionWindow + 5_000;

        // Without binding at the opening action, a first snapshot after the action window expires the recent action.
        var unbound = new PopupOwnership();
        unbound.RecordAction(20, null, [], t0);
        Assert.Empty(unbound.Resolve([101], afterWindow));

        // Binding right after the menu opens preserves ownership for the menu's lifetime, even when the first snapshot
        // comes well after the action window.
        var bound = new PopupOwnership();
        bound.RecordAction(20, null, [], t0);
        bound.Bind([101], t0 + 80);
        Assert.Equal(20u, bound.Resolve([101], afterWindow)[101].Window);

        // Binding while no menu is on screen yet does not discard a still-fresh recent action.
        var delayed = new PopupOwnership();
        delayed.RecordAction(30, null, [], t0);
        delayed.Bind([], t0 + 80);
        Assert.Equal(30u, delayed.Resolve([202], t0 + 500)[202].Window);
    }
}
