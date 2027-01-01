namespace Makomatic.Tests;

/// <summary>Ported from the <c>tests</c> module of <c>crates/e2e-desktop-napi/src/actions/mod.rs</c>.</summary>
public sealed class ActionsTests
{
    private sealed record Fake(string Role, string? Label, params Fake[] Children);

    private static (int Error, string? Text) Gathered(Fake node, Func<string, bool> include)
    {
        var texts = new List<string>();
        var error = Actions.GatherTexts(node, 0, texts, item => (Ax.Success, item.Children), item => (Ax.Success, item.Role), item => (Ax.Success, item.Label), include);
        return (error, Snapshot.ContentName(texts, 0));
    }

    [Fact]
    public void Opens_menu_buttons_via_press_or_show_menu_and_never_falls_back_on_plain_or_web_buttons()
    {
        // Menu / pop-up buttons that only expose AXShowMenu still click via AXShowMenu.
        Assert.Equal("AXShowMenu", Actions.ClickAction("AXMenuButton", ["AXShowMenu"]));
        Assert.Equal("AXShowMenu", Actions.ClickAction("AXPopUpButton", ["AXShowMenu"]));
        // Plain buttons exposing only AXShowMenu do not open a context menu on a primary click.
        Assert.Null(Actions.ClickAction("AXButton", ["AXShowMenu"]));

        // When both AXPress and AXShowMenu exist, AXPress runs first; native menu buttons fall back only if closed.
        string[] both = ["AXShowMenu", "AXPress"];
        Assert.Equal("AXPress", Actions.ClickAction("AXMenuButton", both));
        Assert.True(Actions.ShouldFallbackToShowMenu("AXMenuButton", "AXPress", both, false, false));
        Assert.True(Actions.ShouldFallbackToShowMenu("AXPopUpButton", "AXPress", both, false, false));
        Assert.False(Actions.ShouldFallbackToShowMenu("AXMenuButton", "AXPress", both, true, false), "already open menu should not re-open");
        Assert.False(Actions.ShouldFallbackToShowMenu("AXMenuButton", "AXShowMenu", both, false, false));
        // Web aria-haspopup buttons inside AXWebArea expose AXShowMenu for context menus, never primary click fallback.
        Assert.False(Actions.ShouldFallbackToShowMenu("AXMenuButton", "AXPress", both, false, true));
        Assert.False(Actions.ShouldFallbackToShowMenu("AXPopUpButton", "AXPress", both, false, true));
        // Ordinary toolbar AXButtons expose AXShowMenu for toolbar customization, never for a primary click.
        Assert.False(Actions.ShouldFallbackToShowMenu("AXButton", "AXPress", both, false, false));

        // Ancestor walk identifies AXWebArea and stops at AXWindow / AXApplication.
        static bool Walk(params string[] roles)
        {
            var queue = new Queue<string>(roles);
            return Actions.HasWebAreaAncestor(() => queue.TryDequeue(out var role) ? role : null);
        }

        Assert.True(Walk("AXGroup", "AXWebArea", "AXScrollArea", "AXWindow"));
        Assert.False(Walk("AXGroup", "AXToolbar", "AXWindow", "AXWebArea"));
        Assert.False(Walk("AXGroup", "AXToolbar", "AXApplication"));
        Assert.False(Walk());
    }

    [Fact]
    public void Formats_combo_box_missing_option_with_fill_guidance_only_when_editable()
    {
        string[] options = ["9", "12", "18", "24"];
        Assert.Equal(
            "the list has no option \"15\" (available: \"9\", \"12\", \"18\", \"24\"); use fill() to enter a custom value",
            Actions.ComboMissingMessage("15", options, true));
        Assert.Equal("the list has no option \"15\" (available: \"9\", \"12\", \"18\", \"24\")", Actions.ComboMissingMessage("15", options, false));
    }

    [Fact]
    public void Gathers_textfield_values_for_combo_box_dropdown_rows()
    {
        var row = new Fake("group", null, new Fake("textfield", "24"));
        // Standard row text gathering ignores textfield children.
        Assert.Equal((Ax.Success, null), Gathered(row, Roles.Text));
        // Combo box row gathering includes textfield children (AppKit NSComboBox wraps each option in AXGroup -> AXTextField).
        Assert.Equal((Ax.Success, "24"), Gathered(row, kind => Roles.Text(kind) || kind == "textfield"));
    }

    [Fact]
    public void Reports_unconfirmed_failure_when_show_menu_fallback_fails_without_opening_menu()
    {
        Action failing = () => throw Failure.Refused(Codes.ActionFailed, "show menu failed");

        Actions.FallbackShowMenuOutcome(() => { }, () => false);
        Actions.FallbackShowMenuOutcome(failing, () => true);
        var failure = Assert.Throws<Failure>(() => Actions.FallbackShowMenuOutcome(failing, () => false));
        Assert.Equal(Codes.ActionFailed, failure.Code);
        Assert.True(failure.Delivered);
    }

    [Fact]
    public void Rechecks_cancellation_after_combo_close_reads_and_reports_unclosed_selection()
    {
        // Cancellation arriving during AXExpanded settable check prevents set_bool and toggle press.
        var cancelled = false;
        var collapsed = false;
        var toggled = false;
        var closed = Actions.CloseComboWith<object>(
            () => cancelled,
            () => false,
            () => cancelled = true,
            () => collapsed = true,
            () => new object(),
            _ => toggled = true,
            _ => false);
        Assert.False(closed);
        Assert.False(collapsed);
        Assert.False(toggled);

        // Cancellation arriving during toggle button lookup prevents AXPress.
        cancelled = false;
        closed = Actions.CloseComboWith<object>(
            () => cancelled,
            () => false,
            () => false,
            () => { },
            () =>
            {
                cancelled = true;
                return new object();
            },
            _ => toggled = true,
            _ => false);
        Assert.False(closed);
        Assert.False(toggled);

        // Cancellation arriving during closed() right before collapse_expanded prevents collapse_expanded and press_toggle.
        cancelled = false;
        var checks = 0;
        closed = Actions.CloseComboWith<object>(
            () => cancelled,
            () =>
            {
                if (++checks == 2) cancelled = true;
                return false;
            },
            () => true,
            () => collapsed = true,
            () => new object(),
            _ => toggled = true,
            _ => false);
        Assert.False(closed);
        Assert.False(collapsed);
        Assert.False(toggled);

        // Cancellation arriving during closed() right before press_toggle prevents press_toggle.
        cancelled = false;
        checks = 0;
        closed = Actions.CloseComboWith<object>(
            () => cancelled,
            () =>
            {
                if (++checks == 3) cancelled = true;
                return false;
            },
            () => false,
            () => { },
            () => new object(),
            _ => toggled = true,
            _ => false);
        Assert.False(closed);
        Assert.False(toggled);

        // Unclosed dropdown after selection reports an unverified delivery with menu: "open".
        Actions.ConfirmComboClosed("12", true);
        var failure = Assert.Throws<Failure>(() => Actions.ConfirmComboClosed("12", false));
        Assert.Equal(Codes.ActionFailed, failure.Code);
        Assert.True(failure.Delivered);
        Assert.Equal("{\"menu\":\"open\"}", failure.Details);
    }

    [Fact]
    public void Never_reads_or_exposes_secure_field_values_in_option_labels()
    {
        static string? Label(string axRole, string? subrole, string? title, Func<(int, AxValue)> readValue)
        {
            Assert.Equal(Ax.Success, Actions.OwnLabelFrom(axRole, subrole, title, null, null, true, readValue, out var label));
            return label;
        }

        // Regular AXTextField exposes its value only when include_textfield is true (combo box dropdown rows).
        Assert.True(Actions.ValueTextAllowed("AXTextField", null, true));
        Assert.False(Actions.ValueTextAllowed("AXTextField", null, false));
        Assert.True(Actions.ValueTextAllowed("AXStaticText", null, false));
        Assert.Equal("24", Label("AXTextField", null, null, () => (Ax.Success, new AxValue { Kind = AxKind.Text, Text = "24" })));

        // Secure fields by raw AXRole or AXSubrole never read or expose AXValue, even with include_textfield = true.
        foreach (var (axRole, subrole) in new (string, string?)[] { ("AXSecureTextField", null), ("AXTextField", "AXSecureTextField") })
        {
            Assert.False(Actions.ValueTextAllowed(axRole, subrole, true));
            Assert.False(Actions.ValueTextAllowed(axRole, subrole, false));
            Func<(int, AxValue)> never = () => throw new InvalidOperationException($"must never read AXValue of a secure text field ({axRole}, {subrole})");
            Assert.Null(Label(axRole, subrole, null, never));
            // Public title is still usable without touching AXValue.
            Assert.Equal("Password", Label(axRole, subrole, "Password", never));
        }
    }

    [Fact]
    public void Sends_combo_return_only_when_combo_or_dropdown_window_is_key()
    {
        // Window 1 holds the combo box; Return is allowed only when Window 1 (or the dropdown's own window) is focused.
        Assert.True(Actions.FocusedMatchesComboWindow("1", "1", "1", "1"));
        Assert.True(Actions.FocusedMatchesComboWindow("1", "1", null, null));
        Assert.True(Actions.FocusedMatchesComboWindow("99", "1", "1", "99"), "dropdown popup window owns focus");

        // Another window or a sheet stacked over Window 1 does not match.
        Assert.False(Actions.FocusedMatchesComboWindow("2", "1", "1", "1"), "rival window is key");
        Assert.False(Actions.FocusedMatchesComboWindow("3", "1", "1", "1"), "sheet over window 1 is key");

        // A combo box inside a sheet matches only while that sheet is key.
        Assert.True(Actions.FocusedMatchesComboWindow("3", "1", "3", "3"));
        Assert.False(Actions.FocusedMatchesComboWindow("1", "1", "3", "3"));
    }
}
