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

    private static readonly string[] LabelAttributes = ["AXRole", "AXSubrole", "AXTitle", "AXDescription", "AXTitleUIElement"];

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
    /// Whether an element's <c>AXValue</c> may contribute to its option label. Secure text fields are always excluded,
    /// as in the snapshot, so secrets never leak into option matching or <c>available:</c> error messages.
    /// </summary>
    internal static bool ValueTextAllowed(string axRole, string? subrole, bool includeTextfield)
    {
        if (Roles.IsSecureField(axRole, subrole)) return false;
        var role = Roles.Role(axRole, subrole);
        return Roles.Text(role) || (includeTextfield && role == "textfield");
    }

    /// <summary>
    /// Resolves an element's own name from its AX role, subrole, title, label element text, and description, calling
    /// <paramref name="readValue"/> only when no explicit label exists and <see cref="ValueTextAllowed"/> permits
    /// reading <c>AXValue</c>.
    /// </summary>
    internal static int OwnLabelFrom(
        string axRole, string? subrole, string? title, string? labelled, string? description, bool includeTextfield,
        Func<(int Error, AxValue Value)> readValue, out string? label)
    {
        label = Snapshot.Label(title) ?? labelled ?? Snapshot.Label(description);
        if (label is not null || !ValueTextAllowed(axRole, subrole, includeTextfield)) return Ax.Success;
        var (error, value) = readValue();
        if (error == Ax.Success) label = Snapshot.Label(value.Display);
        return error;
    }

    /// <summary>
    /// An element's own name, as the snapshot gives it: its title, else the text of the element that labels it
    /// (<c>AXTitleUIElement</c>), else its description, else, for a text (or a non-secure text field when
    /// <paramref name="includeTextfield"/>, as in a combo box's dropdown rows), its value.
    /// </summary>
    private static int OwnLabelWith(Element element, bool includeTextfield, out string? label)
    {
        label = null;
        var error = element.Attributes(LabelAttributes, out var values);
        if (error == Ax.CannotComplete) return error;
        if (error != Ax.Success) return Ax.Success;
        string? labelled = null;
        if (values[4].AsElement is { } title)
        {
            var labelError = Snapshot.LabelOf(title, out labelled);
            if (labelError != Ax.Success) return labelError;
        }

        return OwnLabelFrom(values[0].AsText ?? "", values[1].AsText, values[2].AsText, labelled, values[3].AsText, includeTextfield, () =>
        {
            var read = element.Attribute("AXValue", out var value);
            if (read == Ax.CannotComplete) return (read, default);
            return (Ax.Success, read == Ax.Success ? value : default);
        }, out label);
    }

    private static int OwnLabel(Element element, out string? label) => OwnLabelWith(element, false, out label);

    /// <summary>
    /// The name a combo box's dropdown row shows: AppKit wraps each preset item in an <c>AXGroup</c> holding an
    /// <c>AXTextField</c> whose <c>AXValue</c> is the option label.
    /// </summary>
    private static int ComboItemLabel(Element element, out string? label)
    {
        var error = OwnLabelWith(element, true, out label);
        if (error != Ax.Success || label is not null) return error;
        var texts = new List<string>();
        error = GatherTexts(element, 0, texts, Below, KindOf, node => (OwnLabelWith(node, true, out var text), text), static kind => Roles.Text(kind) || kind == "textfield");
        if (error != Ax.Success) return error;
        label = Snapshot.ContentName(texts, 0);
        return Ax.Success;
    }

    /// <summary>The texts under <paramref name="node"/>, gathered as the snapshot's walk gathers them for a name from content.</summary>
    private static int GatherTexts(Element node, int depth, List<string> texts) =>
        GatherTexts(node, depth, texts, Below, KindOf, static child => (OwnLabel(child, out var text), text), Roles.Text);

    private static (int Error, Element[] Children) Below(Element node)
    {
        // Every child is read, as the snapshot reads them: a label cut short could match a prefix of the one asked for.
        var error = node.Elements("AXChildren", Snapshot.MaxChildren, out var below);
        if (error == Ax.CannotComplete) return (error, []);
        return (Ax.Success, error == Ax.Success ? below : []);
    }

    private static (int Error, string Kind) KindOf(Element node)
    {
        var error = node.Attribute("AXRole", out var role);
        if (error == Ax.CannotComplete) return (error, "");
        return (Ax.Success, Roles.Role(error == Ax.Success ? role.AsText ?? "" : "", null));
    }

    /// <summary>
    /// The texts under <paramref name="node"/> of the roles <paramref name="includeRole"/> takes: every level is read, a
    /// text's own children before the text itself, so a row holding "Invoice" and an untitled heading over "Paid" is
    /// "Invoice Paid" here as it is in the snapshot. A scroll bar's parts are not read, as the snapshot reads none. A
    /// node deeper than <see cref="RowTextDepth"/> with children counts as a read the app did not answer.
    /// </summary>
    internal static int GatherTexts<T>(
        T node, int depth, List<string> texts, Func<T, (int Error, T[] Children)> children, Func<T, (int Error, string Kind)> role,
        Func<T, (int Error, string? Text)> label, Func<string, bool> includeRole)
    {
        var (error, below) = children(node);
        if (error != Ax.Success) return error;
        if (below.Length != 0 && depth >= RowTextDepth) return Ax.CannotComplete;
        foreach (var child in below)
        {
            var (roleError, kind) = role(child);
            if (roleError != Ax.Success) return roleError;
            if (kind != "scrollbar")
            {
                var gathered = GatherTexts(child, depth + 1, texts, children, role, label, includeRole);
                if (gathered != Ax.Success) return gathered;
            }

            if (!includeRole(kind)) continue;
            var (labelError, text) = label(child);
            if (labelError != Ax.Success) return labelError;
            if (text is not null) texts.Add(text);
        }

        return Ax.Success;
    }

    /// <summary>
    /// The pop-up or menu button's menu, if it is already open. Fails when the app did not answer in time: a stall is no
    /// proof the menu is closed.
    /// </summary>
    private static int CurrentMenu(Element button, out Element? menu)
    {
        menu = null;
        var error = button.Elements("AXChildren", 32, out var children);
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

    /// <summary>A missing-option message for a combo box, with <c>fill()</c> guidance when it is editable.</summary>
    internal static string ComboMissingMessage(string wanted, IReadOnlyList<string> available, bool editable)
    {
        var message = Failure.MissingOptionMessage("the list", wanted, available);
        return editable ? $"{message}; use fill() to enter a custom value" : message;
    }

    /// <summary>The open menu of a pop-up button, as its <c>AXMenu</c> child or as a newly opened detached popup menu of its window.</summary>
    private static Element? OpenedPopupMenu(RefEntry entry, int before, Deadline deadline)
    {
        if (CurrentMenu(entry.Element, out var menu) == Ax.Success && menu is not null) return menu;
        if (!entry.Home.StatusItems && Windows.OpenMenus(entry.Pid) > before) return Snapshot.OpenPopupMenu(entry.Pid, entry.Home.Window, deadline);
        return null;
    }

    /// <summary>Waits until <paramref name="entry"/>'s pop-up menu shows.</summary>
    private static Element? WaitPopupMenu(RefEntry entry, int before, Deadline deadline)
    {
        Element? menu = null;
        Until(deadline, () =>
        {
            menu = OpenedPopupMenu(entry, before, deadline);
            return menu is not null;
        });
        return menu;
    }

    /// <summary>
    /// Opens a pop-up button's menu with <c>AXPress</c> (falling back to <c>AXShowMenu</c> if offered and the press
    /// opened no menu), or with <c>AXShowMenu</c> when <c>AXPress</c> is absent.
    /// </summary>
    private static Element OpenPopup(RefEntry entry, Deadline deadline)
    {
        var element = entry.Element;
        var names = ActionNames(element, "open the list");
        var primary = !names.Contains("AXPress") && names.Contains("AXShowMenu") ? "AXShowMenu" : "AXPress";
        var hasFallback = ShouldFallbackToShowMenu("AXPopUpButton", primary, names, false, false) && !InWebArea(element);
        var before = Windows.OpenMenus(entry.Pid);
        int? beforeRegular = hasFallback ? Windows.MenuWindowsAndRegular(entry.Pid).Regular.Count : null;
        Go("open the list");
        RecordEntryAction(entry, element);
        Perform(element, primary, "open the list");
        var firstWait = hasFallback ? Deadline.Earlier(deadline, Deadline.In(MenuFallbackWait)) : deadline;
        if (WaitPopupMenu(entry, before, firstWait) is { } menu) return menu;

        bool OpenedOther() => ShowsPopupChild(element) || Windows.MenuWindowsAndRegular(entry.Pid).Regular.Count > beforeRegular;

        if (hasFallback && !OpenedOther() && MayGo("open the list"))
        {
            if (OpenedPopupMenu(entry, before, deadline) is { } late) return late;
            if (!OpenedOther())
            {
                var sent = true;
                try
                {
                    Perform(element, "AXShowMenu", "open the list");
                }
                catch (Failure)
                {
                    sent = false;
                }

                if (sent && WaitPopupMenu(entry, before, deadline) is { } shown) return shown;
            }
        }

        throw Failure.Unconfirmed(Codes.ActionFailed, "the list's menu did not open");
    }

    /// <summary>The open dropdown list (<c>AXList</c>, <c>AXTable</c>, or <c>AXMenu</c>) inside a combo box, if expanded.</summary>
    private static int ComboList(Element combo, out (Element List, string Role)? found)
    {
        found = null;
        var error = combo.Elements("AXChildren", 32, out var children);
        if (error == Ax.CannotComplete) return error;
        if (error != Ax.Success) return Ax.Success;
        foreach (var child in children)
        {
            error = child.Attribute("AXRole", out var value);
            if (error == Ax.CannotComplete) return error;
            if (error != Ax.Success) continue;
            var role = value.AsText;
            if (role is "AXList" or "AXTable" or "AXMenu")
            {
                found = (child, role);
                return Ax.Success;
            }

            if (role != "AXScrollArea") continue;
            error = child.Elements("AXChildren", 16, out var inner);
            if (error == Ax.CannotComplete) return error;
            if (error != Ax.Success) continue;
            foreach (var nested in inner)
            {
                error = nested.Attribute("AXRole", out var nestedValue);
                if (error == Ax.CannotComplete) return error;
                if (error != Ax.Success || nestedValue.AsText is not ("AXList" or "AXTable")) continue;
                found = (nested, nestedValue.AsText);
                return Ax.Success;
            }
        }

        return Ax.Success;
    }

    /// <summary>The combo box's open dropdown list, reading none for a stall.</summary>
    private static (Element List, string Role)? ShownComboList(Element combo) => ComboList(combo, out var list) == Ax.Success ? list : null;

    /// <summary>The disclosure button inside a combo box, used to open and close its dropdown when <c>AXExpanded</c> is not settable.</summary>
    private static Element? ComboToggleButton(Element combo) =>
        combo.Elements("AXChildren", 16, out var children) == Ax.Success ? Array.Find(children, child => child.Text("AXRole") == "AXButton") : null;

    /// <summary>Whether a combo box's dropdown is confirmed closed: not expanded and holding no list, each read answered.</summary>
    private static bool ComboClosed(Element combo)
    {
        var error = combo.Attribute("AXExpanded", out var expanded);
        if (error == Ax.CannotComplete || (error == Ax.Success && expanded.Kind == AxKind.Bool && expanded.A != 0)) return false;
        return ComboList(combo, out var list) == Ax.Success && list is null;
    }

    /// <summary>Closes an open combo box dropdown and answers whether it closed.</summary>
    private static bool CloseCombo(Element combo) => CloseComboWith(
        Cancelled,
        () => ComboClosed(combo),
        () => combo.Settable("AXExpanded", out var settable) == Ax.Success && settable,
        () => combo.SetBool("AXExpanded", false),
        () => ComboToggleButton(combo),
        button => button.Perform("AXPress"),
        check => Until(Deadline.In(MenuCloseWait), check));

    /// <summary>
    /// <see cref="CloseCombo"/>'s steps, rechecking <paramref name="stopped"/> after each read before the control is
    /// changed, so a cancelled action sends no late cleanup input, while one that only ran out of time still closes.
    /// </summary>
    internal static bool CloseComboWith<TButton>(
        Func<bool> stopped, Func<bool> closed, Func<bool> expandedSettable, Action collapseExpanded, Func<TButton?> findToggle,
        Action<TButton> pressToggle, Func<Func<bool>, bool> waitUntil)
        where TButton : class
    {
        if (closed()) return true;
        if (stopped()) return false;
        if (expandedSettable())
        {
            if (closed()) return true;
            if (stopped()) return false;
            collapseExpanded();
            if (waitUntil(closed)) return true;
        }

        if (closed()) return true;
        if (stopped()) return false;
        if (findToggle() is { } button)
        {
            if (closed()) return true;
            if (stopped()) return false;
            pressToggle(button);
            if (waitUntil(closed)) return true;
        }

        return closed();
    }

    /// <summary>Fails unconfirmed when the dropdown did not close after <paramref name="label"/> was chosen: the choice may have landed.</summary>
    internal static void ConfirmComboClosed(string label, bool closed)
    {
        if (closed) return;
        throw Unclosed(Failure.Unconfirmed(Codes.ActionFailed, $"chose \"{label}\", but the combo box's dropdown did not close"), false);
    }

    /// <summary>
    /// Whether <paramref name="focused"/> (the app's focused window) is the combo box's own window or its dropdown
    /// list's. Unlike <see cref="Windows.HoldsFocus"/>, a sheet stacked over the combo box's window does not match, so a
    /// Return sent to the process cannot activate a sheet's default button or another window's control.
    /// </summary>
    internal static bool FocusedMatchesComboWindow<T>(T focused, T entryWindow, T? comboWindow, T? listWindow)
        where T : class => focused.Equals(comboWindow ?? entryWindow) || (listWindow is not null && focused.Equals(listWindow));

    /// <summary>Whether the combo box's window (or its open list's own window) is the app's exact <c>AXFocusedWindow</c>.</summary>
    private static bool ComboOwnsKeyboardWindow(RefEntry entry, Element element, Element list)
    {
        var window = WindowOf(entry, "choose the option");
        if (ElementAttribute(Element.Application(entry.Pid), "AXFocusedWindow", "read the app's key window") is not { } focused) return false;
        var comboWindow = ElementAttribute(element, "AXWindow", "read the combo box's window");
        var listWindow = ElementAttribute(list, "AXWindow", "read the combo box's dropdown window");
        return FocusedMatchesComboWindow(focused, window, comboWindow, listWindow);
    }

    /// <summary>
    /// Selects a preset option of a combo box, editable or not, by opening its dropdown list and matching its preset
    /// options. Free text is never written into an editable one.
    /// </summary>
    private static void SelectComboBox(RefEntry entry, string label, Deadline deadline)
    {
        var element = entry.Element;
        var editable = Settable(element, "AXValue", "select");
        var error = ComboList(element, out var opened);
        if (error != Ax.Success) throw Unread(error, "read the combo box's list");
        opened ??= OpenComboList(entry, editable, deadline);
        var (list, listRole) = opened.Value;

        Failure Unchosen(Failure failure) => Unclosed(failure, CloseCombo(element));
        if (listRole == "AXMenu")
        {
            ChooseFromComboMenu(entry, list, label, editable, deadline);
            return;
        }

        var available = new List<string>();
        Element item;
        bool bySelection;
        try
        {
            var items = All(list, "AXRows", "read the list's options");
            if (items.Length == 0) items = All(list, "AXChildren", "read the list's options");
            if (items.Length == 0)
            {
                throw editable
                    ? Failure.Refused(Codes.ActionFailed, "this combo box has no preset options in its dropdown list; use fill() to set its value")
                    : Failure.Refused(Codes.ElementNotFound, Failure.MissingOptionMessage("the list", label, []));
            }

            var (found, stalled) = Scan(items, "read the list's options", 2, candidate =>
            {
                var read = ComboItemLabel(candidate, out var text);
                if (read == Ax.Success && text is not null) available.Add(text);
                return (read, text == label);
            });
            if (found.Count > 1) throw Failure.Refused(Codes.ActionFailed, $"more than one option of the list is \"{label}\"; select it another way");
            if (stalled) throw Unread(Ax.CannotComplete, "read the list's options");
            if (found.Count == 0) throw Failure.Refused(Codes.ElementNotFound, ComboMissingMessage(label, available, editable));
            item = EnabledOf(found, deadline, label);
            bySelection = Settable(list, "AXSelectedChildren", "select");
            if (bySelection) Go("select");
        }
        catch (Failure failure)
        {
            throw Unchosen(failure);
        }

        if (bySelection)
        {
            RecordEntryAction(entry, element);
            var written = list.SetElements("AXSelectedChildren", [item]);
            if (written != Ax.Success) throw Refuses(written) ? Unchosen(Refused(written, "select")) : WriteFailed(written, "select");
            CommitComboSelection(entry, label, editable, deadline);
        }
        else
        {
            try
            {
                if (!ChooseRow(entry, list, item, deadline, $"\"{label}\" did not become selected"))
                {
                    Go("choose the option");
                    RecordEntryAction(entry, element);
                    Perform(item, "AXPress", "choose the option");
                }
            }
            catch (Failure failure) when (!failure.Delivered)
            {
                throw Unchosen(failure);
            }

            CloseCombo(element);
        }

        if (Until(deadline, () => ValueText(element) == label))
        {
            ConfirmComboClosed(label, Until(deadline, () => ComboClosed(element)) || CloseCombo(element));
            return;
        }

        throw Unclosed(Failure.Unconfirmed(Codes.ActionFailed, $"the list does not show \"{label}\" after it was chosen"), CloseCombo(element));
    }

    /// <summary>Opens a combo box's dropdown list, by <c>AXExpanded</c> or its disclosure button, and waits for it.</summary>
    private static (Element List, string Role) OpenComboList(RefEntry entry, bool editable, Deadline deadline)
    {
        var element = entry.Element;
        if (Settable(element, "AXExpanded", "open the combo box"))
        {
            Go("open the combo box");
            RecordEntryAction(entry, element);
            var written = element.SetBool("AXExpanded", true);
            if (written != Ax.Success) throw WriteFailed(written, "open the combo box");
        }
        else if (ComboToggleButton(element) is { } button)
        {
            Go("open the combo box");
            RecordEntryAction(entry, element);
            Perform(button, "AXPress", "open the combo box");
        }
        else
        {
            throw Failure.Refused(
                Codes.ActionFailed,
                editable
                    ? "this combo box has no dropdown list of options to select; use fill() to set its value"
                    : "this combo box has no dropdown list of options to select");
        }

        (Element List, string Role)? opened = null;
        Until(deadline, () =>
        {
            opened = ShownComboList(element);
            return opened is not null;
        });
        if (opened is { } list) return list;
        var closed = CloseCombo(element);
        throw Unclosed(
            editable
                ? Failure.Refused(Codes.ActionFailed, "this combo box did not show a dropdown list of options; use fill() to set its value")
                : Failure.Unconfirmed(Codes.ActionFailed, "the combo box's dropdown list did not open"),
            closed);
    }

    /// <summary>Chooses <paramref name="label"/> from a combo box whose dropdown is a menu.</summary>
    private static void ChooseFromComboMenu(RefEntry entry, Element list, string label, bool editable, Deadline deadline)
    {
        var element = entry.Element;
        Failure Unchosen(Failure failure) => Unclosed(failure, CloseCombo(element));
        Element item;
        try
        {
            var items = All(list, "AXChildren", "read the list's options");
            var available = new List<string>();
            var (found, stalled) = Scan(items, "read the list's options", int.MaxValue, candidate =>
            {
                var read = candidate.Attribute("AXTitle", out var title);
                if (read == Ax.Success && title.AsText is { } text) available.Add(text);
                return (read, read == Ax.Success && title.AsText == label);
            });
            if (found.Count == 0)
            {
                throw stalled
                    ? Unread(Ax.CannotComplete, "read the list's options")
                    : Failure.Refused(Codes.ElementNotFound, ComboMissingMessage(label, available, editable));
            }

            item = EnabledOf(found, deadline, label);
            Go("choose the option");
        }
        catch (Failure failure)
        {
            throw Unchosen(failure);
        }

        RecordEntryAction(entry, element);
        try
        {
            Perform(item, "AXPress", "choose the option");
        }
        catch (Failure failure) when (!failure.Delivered)
        {
            throw Unchosen(failure);
        }

        if (Until(deadline, () => ValueText(element) == label))
        {
            var closed = Until(deadline, () => Windows.OpenMenus(entry.Pid) == 0 && ComboClosed(element))
                || ((Windows.OpenMenus(entry.Pid) == 0 || CloseMenu(entry.Pid, list)) && CloseCombo(element));
            ConfirmComboClosed(label, closed);
            return;
        }

        throw Unclosed(
            Failure.Unconfirmed(Codes.ActionFailed, $"the list does not show \"{label}\" after it was chosen"),
            CloseMenu(entry.Pid, list) && CloseCombo(element));
    }

    /// <summary>Commits an option selected through the list's <c>AXSelectedChildren</c>, and closes the dropdown.</summary>
    private static void CommitComboSelection(RefEntry entry, string label, bool editable, Deadline deadline)
    {
        var element = entry.Element;
        // AXConfirm is sent only when the combo box itself advertises it: AppKit forwards AXConfirm on a non-editable
        // NSComboBox that lacks it to the window's first responder.
        var hasConfirm = element.Actions(out var names) == Ax.Success && names.Contains("AXConfirm");

        void SendAfterSelection(string what)
        {
            try
            {
                Go(what);
            }
            catch (Failure failure)
            {
                throw failure.AsDelivered();
            }
        }

        void TryConfirm(string what)
        {
            try
            {
                Perform(element, "AXConfirm", what);
            }
            catch (Failure)
            {
                // The value read after tells whether the option was taken.
            }
        }

        if (editable)
        {
            // Collapsed before committing, so the target/action fires once on the closed control with the verified preset.
            CloseCombo(element);
            if (ValueText(element) != label)
            {
                SendAfterSelection("choose the option");
                var written = element.SetText("AXValue", label);
                if (written != Ax.Success) throw WriteFailed(written, "choose the option").AsDelivered();
            }

            if (hasConfirm)
            {
                SendAfterSelection("commit the option");
                TryConfirm("commit the option");
            }

            return;
        }

        if (ValueText(element) != label)
        {
            if (hasConfirm)
            {
                SendAfterSelection("choose the option");
                TryConfirm("choose the option");
            }
            else if (ShownComboList(element) is { } open)
            {
                CommitWithReturn(entry, label, open.List, deadline);
            }
        }

        CloseCombo(element);
    }

    /// <summary>
    /// A non-editable NSComboBox exposes neither a settable <c>AXValue</c> nor <c>AXConfirm</c>. While its popup window
    /// is open and key, AppKit intercepts Return to copy the highlighted row into <c>AXValue</c>, and a second Return
    /// while still expanded dismisses the popup's tracking loop cleanly (closing only through <c>AXExpanded</c> can leave
    /// the next open's first Return closing the stale tracking state).
    /// </summary>
    private static void CommitWithReturn(RefEntry entry, string label, Element list, Deadline deadline)
    {
        var element = entry.Element;
        bool owns;
        try
        {
            owns = ComboOwnsKeyboardWindow(entry, element, list);
        }
        catch (Failure failure)
        {
            throw Unclosed(failure.AsDelivered(), CloseCombo(element));
        }

        if (!owns)
        {
            throw Unclosed(
                Failure.Unconfirmed(Codes.ActionFailed, "the combo box's window is not the app's key window, so Return was not sent to commit the option")
                    .WithDetails("{\"cause\":\"exact_window_focus_unconfirmed\"}"),
                CloseCombo(element));
        }

        if (ShownComboList(element) is null) return;
        try
        {
            Go("choose the option");
        }
        catch (Failure failure)
        {
            throw Unclosed(failure.AsDelivered(), CloseCombo(element));
        }

        void Return()
        {
            try
            {
                Input.Press(Input.ParseCombo("enter"), Route.Process(entry.Pid));
            }
            catch (Failure)
            {
                // The value read after tells whether the option was taken.
            }
        }

        Return();
        Until(Deadline.Earlier(deadline, Deadline.In(MenuCloseWait)), () => ValueText(element) == label);
        if (element.Boolean("AXExpanded") != true || ShownComboList(element) is not { } still) return;
        try
        {
            if (!ComboOwnsKeyboardWindow(entry, element, still.List)) return;
        }
        catch (Failure)
        {
            return;
        }

        if (ShownComboList(element) is null || !MayGo("close the combo box")) return;
        Return();
        Until(Deadline.Earlier(deadline, Deadline.In(MenuCloseWait)), () => element.Boolean("AXExpanded") != true && ShownComboList(element) is null);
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

        if (axRole == "AXComboBox")
        {
            SelectComboBox(entry, label, deadline);
            return;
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
        var available = new List<string>();
        var (found, stalled) = Scan(rows, "read the list's rows", 2, candidate =>
        {
            var read = RowLabel(candidate, out var text);
            if (read == Ax.Success && text is not null) available.Add(text);
            return (read, text == label);
        });
        if (found.Count > 1) throw Failure.Refused(Codes.ActionFailed, $"more than one option of the list is \"{label}\"; select it another way");
        // A row whose label could not be read may show the label too: one match is no proof it is the only one.
        if (stalled) throw Unread(Ax.CannotComplete, "read the list's rows");
        if (found.Count == 0) throw Failure.Refused(Codes.ElementNotFound, Failure.MissingOptionMessage("the list", label, available));

        var row = found[0];
        var (_, rowRole) = RoleOf(row, "select");
        if (rowRole is "radiobutton" or "tab")
        {
            // An app can refuse the choice (an NSTabViewDelegate's shouldSelect) while the press itself succeeds: the
            // option must show it is the selected one.
            if (Selected()) return;
            // A disabled option takes the press and ignores it.
            Enabled(row, deadline, "select");
            Go("choose the option");
            RecordEntryAction(entry, element);
            Perform(row, "AXPress", "choose the option");
            if (!Until(deadline, Selected)) throw Failure.Unconfirmed(Codes.ActionFailed, $"\"{label}\" did not become selected");
            return;

            bool Selected() => row.Boolean("AXSelected") == true || ToggleState(row) == 1;
        }

        if (ChooseRow(entry, element, row, deadline, $"\"{label}\" did not become selected")) return;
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
        if (alreadyOpen is null && !entry.Home.StatusItems) alreadyOpen = Snapshot.OpenPopupMenuForControl(entry.Pid, entry.Home.Window, element, deadline);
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
            menu = OpenPopup(entry, deadline);
        }

        // Until the item is pressed nothing is chosen: a failure closes the menu again, and says when it stayed open,
        // since an open menu covers the window for the next action.
        Failure Unchosen(Failure failure) => Unclosed(failure, CloseMenu(entry.Pid, menu));
        Element item;
        try
        {
            var items = All(menu, "AXChildren", "read the list's options");
            // A title the app did not answer in time may be the option asked for: that is no proof it is missing.
            var available = new List<string>();
            var (found, stalled) = Scan(items, "read the list's options", int.MaxValue, candidate =>
            {
                var read = candidate.Attribute("AXTitle", out var title);
                if (read == Ax.Success && title.AsText is { } text) available.Add(text);
                return (read, read == Ax.Success && title.AsText == label);
            });
            if (found.Count == 0)
            {
                throw stalled
                    ? Unread(Ax.CannotComplete, "read the list's options")
                    : Failure.Refused(Codes.ElementNotFound, Failure.MissingOptionMessage("the list", label, available));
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
            Go("choose the option");
            RecordEntryAction(entry, element);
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
    private static bool ChooseRow(RefEntry entry, Element? list, Element row, Deadline deadline, string unselected)
    {
        var byRows = list is not null && Settable(list, "AXSelectedRows", "select");
        if (!byRows && !Settable(row, "AXSelected", "select")) return false;
        // The reads before can take long on a slow app; the caller may have given up since.
        Go("select");
        RecordEntryAction(entry, entry.Element);
        var written = list is not null && byRows ? list.SetElements("AXSelectedRows", [row]) : row.SetBool("AXSelected", true);
        if (written != Ax.Success) throw WriteFailed(written, "select the row");
        if (Until(deadline, () => row.Boolean("AXSelected") == true)) return true;
        throw Failure.Unconfirmed(Codes.ActionFailed, unselected);
    }
}
