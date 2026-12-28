namespace Makomatic.Internal;

/// <summary>Choosing an option: a pop-up's menu, and a list's or table's rows, matched by the name the snapshot gives them.</summary>
internal static partial class Actions
{
    /// <summary>
    /// How deep <see cref="RowLabel"/> reads into a row for its text: as deep as a snapshot may read
    /// (<c>desktop({ maxDepth })</c> allows up to 50), so a row a locator names by its whole text is selected by that
    /// text too. A row deeper than this has a label it cannot read whole, which counts as a read the app did not
    /// answer: never a match, and never proof the option is missing.
    /// </summary>
    private const int RowTextDepth = 50;

    /// <summary>
    /// How long each way of closing a menu nothing was chosen from waits for it, past the action's deadline too: an
    /// open menu covers the window.
    /// </summary>
    private const double MenuCloseWait = 500;

    /// <summary>How long a menu that refused <c>AXCancel</c> is watched before Escape: the refusal may still have closed it.</summary>
    private const double MenuCloseGlance = 100;

    private static readonly string[] LabelAttributes = ["AXRole", "AXTitle", "AXDescription", "AXValue", "AXTitleUIElement"];

    /// <summary>
    /// The first of <paramref name="options"/> (the items of one title) that is enabled, waited for within the
    /// action's budget, as <see cref="Enabled"/> waits for one control; refused, naming the option, when none is
    /// enabled in time.
    /// </summary>
    private static Element EnabledOf(List<Element> options, Deadline deadline, string label)
    {
        var refuseAt = deadline.Minus(AnswerMargin);
        while (true)
        {
            // An option the menu dropped since the scan is skipped: a live one of the title may still be enabled. With
            // every one gone, the menu changed under the select.
            var live = 0;
            foreach (var option in options)
            {
                var error = option.Attribute("AXEnabled", out var value);
                if (error == Ax.Success && value.AsBool == false) live++;
                else if (error == Ax.InvalidElement) continue;
                else if (error is Ax.CannotComplete or Ax.ApiDisabled) throw Unread(error, "select");
                else return option;
            }

            if (live == 0) throw Unread(Ax.InvalidElement, "select");
            if (refuseAt.Left <= Poll) throw Failure.Refused(Codes.ActionFailed, $"the option \"{label}\" is disabled");
            Go("select");
            Thread.Sleep(Poll);
        }
    }

    /// <summary>
    /// The name a list's row shows, as the snapshot names it: its own title or description (a text item's value),
    /// else, with none, every text inside it in reading order, joined by spaces. Fails for a read the app did not
    /// answer in time.
    /// </summary>
    private static int RowLabel(Element element, out string? label)
    {
        var error = OwnLabel(element, out label);
        if (error != Ax.Success || label is not null) return error;
        var texts = new List<string>();
        error = GatherTexts(element, 0, texts);
        if (error != Ax.Success) return error;
        label = Snapshot.ContentName(texts, 0);
        return Ax.Success;
    }

    /// <summary>
    /// An element's own name, as the snapshot gives it: its title, else the text of the element that labels it
    /// (<c>AXTitleUIElement</c>), else its description, else, for a text, its value.
    /// </summary>
    private static int OwnLabel(Element element, out string? label)
    {
        label = null;
        var error = element.Attributes(LabelAttributes, out var values);
        if (error == Ax.CannotComplete) return error;
        if (error != Ax.Success) return Ax.Success;
        var role = values[0].AsText ?? "";
        string? labelled = null;
        if (values[4].AsElement is { } title)
        {
            var labelError = Snapshot.LabelOf(title, out labelled);
            if (labelError != Ax.Success) return labelError;
        }

        label = Snapshot.Label(values[1].AsText)
            ?? labelled
            ?? Snapshot.Label(values[2].AsText)
            ?? (Roles.Text(Roles.Role(role, null)) ? Snapshot.Label(values[3].AsText) : null);
        return Ax.Success;
    }

    /// <summary>
    /// The texts under <paramref name="node"/>, gathered as the snapshot's walk gathers them for a name from content:
    /// every level is read, a text's own children before the text itself, so a row holding "Invoice" and an untitled
    /// heading over "Paid" is "Invoice Paid" here as it is in the snapshot. A scroll bar's parts are not read, as the
    /// snapshot reads none. A node deeper than <see cref="RowTextDepth"/> with children counts as a read the app did
    /// not answer.
    /// </summary>
    private static int GatherTexts(Element node, int depth, List<string> texts)
    {
        // Every child is read, as the snapshot reads them: a label cut short could match a prefix of the one asked for.
        var error = node.Elements("AXChildren", Snapshot.MaxChildren, out var below);
        if (error == Ax.CannotComplete) return error;
        if (error != Ax.Success) below = [];
        if (below.Length != 0 && depth >= RowTextDepth) return Ax.CannotComplete;
        foreach (var child in below)
        {
            var roleError = child.Attribute("AXRole", out var role);
            if (roleError == Ax.CannotComplete) return roleError;
            var kind = Roles.Role(roleError == Ax.Success ? role.AsText ?? "" : "", null);
            if (kind != "scrollbar")
            {
                var gathered = GatherTexts(child, depth + 1, texts);
                if (gathered != Ax.Success) return gathered;
            }

            if (!Roles.Text(kind)) continue;
            var labelError = OwnLabel(child, out var text);
            if (labelError != Ax.Success) return labelError;
            if (text is not null) texts.Add(text);
        }

        return Ax.Success;
    }

    /// <summary>
    /// The pop-up button's menu, if it is already open. Fails when the app did not answer in time: a stall is no
    /// proof the menu is closed.
    /// </summary>
    private static int CurrentMenu(Element button, out Element? menu)
    {
        menu = null;
        var error = button.Elements("AXChildren", 4, out var children);
        if (error == Ax.CannotComplete) return error;
        if (error != Ax.Success) return Ax.Success;
        foreach (var child in children)
        {
            var roleError = child.Attribute("AXRole", out var role);
            if (roleError == Ax.CannotComplete) return roleError;
            if (roleError != Ax.Success || role.AsText != "AXMenu") continue;
            menu = child;
            return Ax.Success;
        }

        return Ax.Success;
    }

    /// <summary>The open menu of a pop-up button, once it shows.</summary>
    private static Element? OpenMenu(Element button, Deadline deadline)
    {
        Element? menu = null;
        Until(deadline, () =>
        {
            if (CurrentMenu(button, out menu) != Ax.Success) menu = null;
            return menu is not null;
        });
        return menu;
    }

    /// <summary>
    /// Closes a menu nothing was chosen from, and answers whether it closed. It runs after the action's deadline too:
    /// each way of closing gets a wait of its own, so an <c>AXCancel</c> that used its wait still leaves Escape time
    /// to be seen.
    /// </summary>
    private static bool CloseMenu(int pid, Element menu)
    {
        // A cancelled action's caller has moved on, and may be working with this menu or another: nothing more is
        // sent, and the menu may be open.
        if (Cancelled()) return Closed();
        // A menu that answered the action with an error gets only a glance: an Escape sent once the menu closed would
        // reach the window under it (a sheet it cancels), so even then the driver looks before it sends one.
        var wait = menu.Perform("AXCancel") == Ax.Success ? MenuCloseWait : MenuCloseGlance;
        if (Until(Deadline.In(wait), Closed)) return true;
        // A cancel that came while the menu was watched: an Escape now could close a menu the caller's next action opened.
        if (Cancelled()) return false;
        // Escape goes to the process, which may have closed this menu and opened another: it is sent only while this
        // menu is still there, and a menu left open then makes the failure delivered.
        // The read waits on the app, and the caller may cancel meanwhile: it is checked again just before the key.
        if (menu.Attribute("AXRole", out _) == Ax.Success && !Cancelled())
        {
            try
            {
                Input.Press(Input.ParseCombo("escape"), Route.Process(pid));
            }
            catch (Failure)
            {
                // A key that could not be sent leaves the menu as it is, which the wait below reports.
            }
        }

        return Until(Deadline.In(MenuCloseWait), Closed);

        bool Closed() => Windows.OpenMenus(pid) == 0;
    }

    /// <summary>
    /// The first <paramref name="limit"/> items <paramref name="matches"/> takes, and whether a read of one the app
    /// did not answer in time left an item unread: that item may be the one asked for. Each read waits on the app, and
    /// a list can hold thousands of items: the scan stops with the cut-off once the caller gave up or ran out of time.
    /// </summary>
    private static (List<Element> Found, bool Stalled) Scan(Element[] items, string what, int limit, Func<Element, (int Error, bool Matches)> matches)
    {
        var found = new List<Element>();
        var stalled = false;
        foreach (var item in items)
        {
            Go(what);
            var (error, matched) = matches(item);
            if (error != Ax.Success)
            {
                stalled |= error == Ax.CannotComplete;
                continue;
            }

            if (!matched) continue;
            found.Add(item);
            if (found.Count >= limit) break;
        }

        return (found, stalled);
    }

    /// <summary>
    /// A select's failure before anything was chosen, once its menu was closed or failed to close. A menu that stayed
    /// open changed the screen, and covers the window for the next action, so the failure is no longer "nothing sent".
    /// </summary>
    private static Failure Unclosed(Failure failure, bool closed) => closed ? failure : failure.AsDelivered().WithDetails("{\"menu\":\"open\"}");

    private delegate int LabelOf(Element element, out string? label);

    /// <summary>
    /// The labels a select that found no option read, for a caller that wants to say what the options are. Set on the
    /// thread that ran the select, just before it fails.
    /// </summary>
    [ThreadStatic]
    internal static List<string>? OptionsSeen;

    private static List<string> Labels(Element[] options, LabelOf read)
    {
        var labels = new List<string>(options.Length);
        foreach (var option in options)
        {
            if (read(option, out var text) == Ax.Success && !string.IsNullOrEmpty(text)) labels.Add(text);
        }

        return labels;
    }

    private static void Select(RefEntry entry, string label, Deadline deadline)
    {
        var element = entry.Element;
        var (axRole, role) = RoleOf(element, "select");
        // A pull-down keeps its own title, so a choice cannot be read back from it: tap it and the menu item instead.
        if (axRole == "AXMenuButton")
        {
            throw Failure.Refused(Codes.ActionNotSupported, "a pull-down menu shows no selected option; tap it, then tap the menu item");
        }

        // A disabled pop-up ignores the press that would open its list.
        Enabled(element, deadline, "select");
        if (axRole == "AXPopUpButton")
        {
            SelectFromPopUp(entry, label, deadline);
            return;
        }

        // An editable combo box is refused before this (a fill sets it); one that takes no typed value shows its list
        // only when opened.
        if (axRole == "AXComboBox")
        {
            throw Failure.Refused(Codes.ActionNotSupported, "a combo box that takes no typed value cannot be selected by label yet; tap it, then tap the option");
        }

        if (!Roles.Collection(role)) throw Failure.Refused(Codes.ActionNotSupported, $"a {role} has no options to select");
        // A tab view's children hold the active tab's content beside its tabs: only a tab is an option of it, or a
        // radio button inside the content could be pressed by its label, and a text there could make a tab look ambiguous.
        Element[] rows;
        if (axRole == "AXTabGroup")
        {
            rows = TabsOf(element);
        }
        else
        {
            rows = All(element, "AXRows", "read the list's rows");
            if (rows.Length == 0) rows = All(element, "AXChildren", "read the list's rows");
        }

        // A row the app did not answer in time may be the option asked for: that is no proof it is missing.
        // Two rows that show the label leave the choice open: neither is selected, as no handler of the wrong one may run.
        var (found, stalled) = Scan(rows, "read the list's rows", 2, candidate => (RowLabel(candidate, out var text), text == label));
        if (found.Count > 1) throw Failure.Refused(Codes.ActionFailed, $"more than one option of the list is \"{label}\"; select it another way");
        // A row whose label could not be read may show the label too: one match is no proof it is the only one.
        if (stalled) throw Unread(Ax.CannotComplete, "read the list's rows");
        if (found.Count == 0)
        {
            OptionsSeen = Labels(rows, RowLabel);
            throw Failure.Refused(Codes.ElementNotFound, $"the list has no option \"{label}\"");
        }

        var row = found[0];
        var (_, rowRole) = RoleOf(row, "select");
        if (rowRole is "radiobutton" or "tab")
        {
            // An app can refuse the choice (an NSTabViewDelegate's shouldSelect) while the press itself succeeds: the
            // option must show it is the selected one.
            if (Selected()) return;
            // A disabled option takes the press and ignores it.
            Enabled(row, deadline, "select");
            Perform(row, "AXPress", "choose the option");
            if (!Until(deadline, Selected)) throw Failure.Unconfirmed(Codes.ActionFailed, $"\"{label}\" did not become selected");
            return;

            bool Selected() => row.Boolean("AXSelected") == true || ToggleState(row) == 1;
        }

        if (ChooseRow(element, row, deadline, $"\"{label}\" did not become selected")) return;
        throw Failure.Refused(Codes.ActionNotSupported, "the list takes no selection through accessibility");
    }

    /// <summary>Chooses the option <paramref name="label"/> names from a pop-up button's menu.</summary>
    private static void SelectFromPopUp(RefEntry entry, string label, Deadline deadline)
    {
        var element = entry.Element;
        // A menu the user or a tap already opened on this button is the list: a press would close it. With it open,
        // the option shown is chosen from it too, so the menu does not stay open over the window.
        var error = CurrentMenu(element, out var alreadyOpen);
        if (error != Ax.Success) throw Unread(error, "read the list's menu");
        if (alreadyOpen is null && ValueText(element) == label) return;
        Element menu;
        if (alreadyOpen is not null)
        {
            menu = alreadyOpen;
        }
        else
        {
            // A menu still closing (the last select's) would take the press.
            Until(deadline, () => Windows.OpenMenus(entry.Pid) == 0);
            Perform(element, "AXPress", "open the list");
            menu = OpenMenu(element, deadline) ?? throw Failure.Unconfirmed(Codes.ActionFailed, "the list's menu did not open");
        }

        // Until the item is pressed nothing is chosen: a failure closes the menu again, and says when it stayed open,
        // since an open menu covers the window for the next action.
        Failure Unchosen(Failure failure) => Unclosed(failure, CloseMenu(entry.Pid, menu));
        Element item;
        try
        {
            var items = All(menu, "AXChildren", "read the list's options");
            // A title the app did not answer in time may be the option asked for: that is no proof it is missing.
            var (found, stalled) = Scan(items, "read the list's options", int.MaxValue, candidate =>
            {
                var read = candidate.Attribute("AXTitle", out var title);
                return (read, read == Ax.Success && title.AsText == label);
            });
            if (found.Count == 0)
            {
                if (!stalled) OptionsSeen = Labels(items, static (Element option, out string? text) => { var read = option.Attribute("AXTitle", out var title); text = title.AsText; return read; });
                throw stalled
                    ? Unread(Ax.CannotComplete, "read the list's options")
                    : Failure.Refused(Codes.ElementNotFound, $"the list has no option \"{label}\"");
            }

            // An enabled option of that title is the one; a disabled one that comes first must not hide it. A disabled
            // option takes the press and ignores it: every one of that title is waited for, and the select refused as
            // disabled, not as missing, only when none is enabled in time.
            item = EnabledOf(found, deadline, label);
        }
        catch (Failure failure)
        {
            throw Unchosen(failure);
        }

        try
        {
            Perform(item, "AXPress", "choose the option");
        }
        catch (Failure failure) when (!failure.Delivered)
        {
            // Refused before the press (out of time, cancelled, the item gone): nothing was chosen.
            throw Unchosen(failure);
        }

        if (Until(deadline, () => ValueText(element) == label))
        {
            // The menu fades out after the choice; the next action must not land on it.
            Until(deadline, () => Windows.OpenMenus(entry.Pid) == 0);
            return;
        }

        throw Failure.Unconfirmed(Codes.ActionFailed, $"the list does not show \"{label}\" after it was chosen");
    }

    /// <summary>
    /// The tabs of a tab view: its <c>AXTabs</c>, else those of its children that read as tabs. A plain radio button
    /// among the children is the page's, not a tab: AppKit's tab buttons carry the <c>AXTabButton</c> subrole, which
    /// reads as <c>tab</c>.
    /// </summary>
    private static Element[] TabsOf(Element group)
    {
        var tabs = All(group, "AXTabs", "read the tabs");
        if (tabs.Length != 0) return tabs;
        var found = new List<Element>();
        foreach (var child in All(group, "AXChildren", "read the tabs"))
        {
            if (RoleOf(child, "read the tabs").Role == "tab") found.Add(child);
        }

        return found.ToArray();
    }

    /// <summary>
    /// Selects <paramref name="row"/>, through <paramref name="list"/>'s <c>AXSelectedRows</c> when the list takes it,
    /// else through the row's own <c>AXSelected</c>, and waits for the row to show it is selected
    /// (<paramref name="unselected"/> when it does not). <c>false</c> when neither can be written: nothing was sent.
    /// </summary>
    private static bool ChooseRow(Element? list, Element row, Deadline deadline, string unselected)
    {
        var byRows = list is not null && Settable(list, "AXSelectedRows", "select");
        if (!byRows && !Settable(row, "AXSelected", "select")) return false;
        // The reads before can take long on a slow app; the caller may have given up since.
        Go("select");
        var written = list is not null && byRows ? list.SetElements("AXSelectedRows", [row]) : row.SetBool("AXSelected", true);
        if (written != Ax.Success) throw WriteFailed(written, "select the row");
        if (Until(deadline, () => row.Boolean("AXSelected") == true)) return true;
        throw Failure.Unconfirmed(Codes.ActionFailed, unselected);
    }
}
