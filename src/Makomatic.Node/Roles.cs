namespace Makomatic.Internal;

/// <summary>
/// The engine's raw role vocabulary, which <c>nodes.ts</c> maps onto ARIA names, and what each role does; the
/// accessibility roles each reads as. The vocabulary is agent-desktop's (Apache-2.0).
/// </summary>
internal static class Roles
{
    private static readonly Dictionary<string, string> Base = new()
    {
        ["AXApplication"] = "application",
        ["AXButton"] = "button",
        ["AXMenuButton"] = "menubutton",
        ["AXTextField"] = "textfield",
        ["AXTextArea"] = "textfield",
        ["AXSearchField"] = "textfield",
        ["AXSecureTextField"] = "textfield",
        ["AXCheckBox"] = "checkbox",
        ["AXSwitch"] = "switch",
        ["AXToggle"] = "switch",
        ["AXLink"] = "link",
        ["AXMenuItem"] = "menuitem",
        ["AXMenuBarItem"] = "menuitem",
        ["AXRadioButton"] = "radiobutton",
        ["AXTab"] = "tab",
        ["AXTabGroup"] = "tablist",
        ["AXSlider"] = "slider",
        ["AXValueIndicator"] = "handle",
        ["AXHandle"] = "handle",
        ["AXComboBox"] = "combobox",
        ["AXPopUpButton"] = "combobox",
        ["AXOutlineRow"] = "treeitem",
        ["AXRow"] = "row",
        ["AXCell"] = "cell",
        ["AXColumn"] = "column",
        ["AXWindow"] = "window",
        ["AXSheet"] = "sheet",
        ["AXDialog"] = "dialog",
        ["AXGroup"] = "group",
        ["AXGenericElement"] = "group",
        ["AXSplitGroup"] = "group",
        ["AXRadioGroup"] = "radiogroup",
        ["AXToolbar"] = "toolbar",
        ["AXStaticText"] = "statictext",
        ["AXImage"] = "image",
        ["AXTable"] = "table",
        ["AXList"] = "list",
        ["AXOutline"] = "outline",
        ["AXScrollArea"] = "scrollarea",
        ["AXScrollBar"] = "scrollbar",
        ["AXSplitter"] = "splitter",
        ["AXSeparator"] = "separator",
        ["AXMenu"] = "menu",
        ["AXMenuBar"] = "menu",
        ["AXIncrementor"] = "incrementor",
        ["AXStepper"] = "incrementor",
        ["AXDisclosureTriangle"] = "disclosure",
        ["AXProgressIndicator"] = "progressbar",
        ["AXBusyIndicator"] = "progressbar",
        ["AXColorWell"] = "colorwell",
        ["AXWebArea"] = "webarea",
        ["AXBrowser"] = "browser",
        ["AXGrid"] = "grid",
        ["AXPopover"] = "popover",
        ["AXTimeField"] = "timefield",
        ["AXDateField"] = "datefield",
        ["AXHelpTag"] = "helptag",
        ["AXMatte"] = "matte",
        ["AXDrawer"] = "drawer",
        ["AXLayoutArea"] = "layoutitem",
        ["AXLayoutItem"] = "layoutitem",
        ["AXLevelIndicator"] = "levelindicator",
        ["AXRelevanceIndicator"] = "relevanceindicator",
        ["AXDocument"] = "document",
        ["AXHeading"] = "heading",
        ["AXParagraph"] = "paragraph",
        ["AXStatus"] = "status",
        ["AXToolTip"] = "tooltip",
    };

    /// <summary>Whether an element is a secure text field whose <c>AXValue</c> must never be read into snapshots or option lists.</summary>
    public static bool IsSecureField(string axRole, string? subrole) => axRole == "AXSecureTextField" || subrole == "AXSecureTextField";

    /// <summary>Subroles that decide the role whatever the AX role is.</summary>
    private static readonly Dictionary<string, string> BySubrole = new()
    {
        ["AXTabButton"] = "tab",
        ["AXApplicationAlert"] = "alert",
        ["AXApplicationAlertDialog"] = "alertdialog",
        ["AXApplicationDialog"] = "dialog",
        ["AXDialog"] = "dialog",
        ["AXSystemDialog"] = "dialog",
        ["AXApplicationLog"] = "log",
        ["AXApplicationMarquee"] = "marquee",
        ["AXApplicationStatus"] = "status",
        ["AXApplicationTimer"] = "timer",
        ["AXDocumentArticle"] = "article",
        ["AXDocumentMath"] = "math",
        ["AXDocumentNote"] = "note",
        ["AXDocumentRegion"] = "region",
        ["AXLandmarkBanner"] = "banner",
        ["AXLandmarkComplementary"] = "complementary",
        ["AXLandmarkContentInfo"] = "contentinfo",
        ["AXLandmarkForm"] = "form",
        ["AXLandmarkMain"] = "main",
        ["AXLandmarkNavigation"] = "navigation",
        ["AXLandmarkSearch"] = "search",
        ["AXDefinition"] = "definition",
        ["AXTerm"] = "term",
        ["AXTabPanel"] = "tabpanel",
        ["AXUserInterfaceTooltip"] = "tooltip",
        ["AXOutlineRow"] = "treeitem",
        ["AXTableRow"] = "row",
        ["AXSecureTextField"] = "textfield",
        ["AXCloseButton"] = "button",
        ["AXMinimizeButton"] = "button",
        ["AXZoomButton"] = "button",
        ["AXToolbarButton"] = "button",
        ["AXFullScreenButton"] = "button",
        ["AXSortButton"] = "button",
        ["AXToggle"] = "switch",
        ["AXSwitch"] = "switch",
        ["AXContentList"] = "list",
        ["AXDefinitionList"] = "list",
        ["AXDescriptionList"] = "list",
    };

    /// <summary>The raw role of an element, from its AX role and subrole.</summary>
    public static string Role(string axRole, string? subrole)
    {
        switch (subrole)
        {
            case null:
                break;
            case "AXToggleButton":
                // A toggle button is a button unless its AX role already says what it toggles.
                var primary = Of(axRole);
                return primary is "checkbox" or "switch" or "radiobutton" ? primary : "button";
            // A toolbar search field too narrow to show collapses into a button that opens it: AXButton with the
            // field's subrole, which takes a press and no text.
            case "AXSearchField":
                return axRole == "AXButton" ? "button" : "textfield";
            default:
                if (BySubrole.TryGetValue(subrole, out var named)) return named;
                break;
        }

        return Of(axRole);
    }

    private static string Of(string axRole) => Base.GetValueOrDefault(axRole, "unknown");

    /// <summary>The name macOS draws for a window's title-bar button, which has no title of its own.</summary>
    public static string? WindowControlName(string? subrole) => subrole switch
    {
        "AXCloseButton" => "Close",
        "AXMinimizeButton" => "Minimize",
        "AXZoomButton" => "Zoom",
        "AXFullScreenButton" => "Full Screen",
        _ => null,
    };

    /// <summary>Roles that are controls, and so get a ref whatever actions they list.</summary>
    public static bool Interactive(string role) => role is "button" or "cell" or "checkbox" or "colorwell" or "combobox" or "incrementor" or "link" or "listbox" or "menubutton" or "menuitem" or "option" or "radiobutton" or "slider" or "switch" or "tab" or "textfield" or "treeitem" or "disclosure" or "datefield" or "timefield";

    /// <summary>Roles whose checked state their value carries.</summary>
    public static bool Toggleable(string role) => role is "checkbox" or "switch" or "radiobutton";

    /// <summary>Roles with an expanded or collapsed state.</summary>
    public static bool Expandable(string role) => role is "combobox" or "menubutton" or "treeitem" or "disclosure";

    /// <summary>Roles whose value a write can set.</summary>
    public static bool BearsValue(string role) => role is "textfield" or "combobox" or "slider" or "incrementor" or "checkbox" or "radiobutton" or "switch" or "colorwell" or "scrollbar" or "handle" or "datefield" or "timefield";

    /// <summary>Roles that take typed text.</summary>
    public static bool TakesText(string role) => role is "textfield" or "combobox" or "datefield" or "timefield";

    /// <summary>Roles that select one of their items.</summary>
    public static bool Collection(string role) => role is "list" or "listbox" or "table" or "outline" or "browser" or "radiogroup" or "tablist";

    /// <summary>Roles whose text is their value.</summary>
    public static bool Text(string role) => role is "statictext" or "heading";

    /// <summary>Roles that take their name from the text inside them when they have none of their own.</summary>
    public static bool NamedByContent(string role) => role is "row" or "cell" or "treeitem" or "option" or "listitem";

    /// <summary>Roles that never take an action, so no action names are read for them.</summary>
    public static bool Inert(string role) => role is "separator" or "splitter" or "layoutitem" or "matte" or "paragraph" or "progressbar" or "levelindicator" or "relevanceindicator" or "helptag" or "tooltip";

    /// <summary>Roles that can hold many children, read a page at a time.</summary>
    public static bool Large(string role) => role is "table" or "outline" or "list" or "browser" or "grid" or "column";
}
