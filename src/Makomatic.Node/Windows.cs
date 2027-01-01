using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Makomatic.Internal;

/// <summary>One window of the app, as <c>listWindows</c> answers.</summary>
internal sealed class WindowInfo
{
    public required string Id;
    public string? Title;
    public bool IsFocused;
    public bool SheetFocused;
    public string? SheetId;
    public bool IsMain;
    public bool Visible;
    public bool Accessible;
    public bool Minimized;
    public int Pid;
    public Rect? Bounds;
    public bool System;

    public void Write(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("id"u8, Id);
        if (Title is not null) writer.WriteString("title"u8, Title);
        writer.WriteBoolean("is_focused"u8, IsFocused);
        if (SheetFocused) writer.WriteBoolean("sheet_focused"u8, true);
        if (SheetId is not null) writer.WriteString("sheet_id"u8, SheetId);
        writer.WriteBoolean("is_main"u8, IsMain);
        writer.WriteBoolean("visible"u8, Visible);
        writer.WriteBoolean("accessible"u8, Accessible);
        writer.WriteBoolean("minimized"u8, Minimized);
        writer.WriteNumber("pid"u8, Pid);
        if (Bounds is { } bounds)
        {
            writer.WritePropertyName("bounds"u8);
            Json.Write(writer, bounds);
        }

        if (System) writer.WriteBoolean("system"u8, true);
        writer.WriteEndObject();
    }
}

internal static class Json
{
    public static void Write(Utf8JsonWriter writer, Rect rect)
    {
        writer.WriteStartObject();
        Number(writer, "x"u8, rect.X);
        Number(writer, "y"u8, rect.Y);
        Number(writer, "width"u8, rect.Width);
        Number(writer, "height"u8, rect.Height);
        writer.WriteEndObject();
    }

    /// <summary>A number, or null for one JSON cannot carry.</summary>
    public static void Number(Utf8JsonWriter writer, ReadOnlySpan<byte> name, double value)
    {
        if (double.IsFinite(value)) writer.WriteNumber(name, value);
        else writer.WriteNull(name);
    }
}

/// <summary>
/// The windows of one process: the window server's list (ids, bounds, whether on screen, layer) joined with the
/// app's accessibility windows (title, focus, minimized), matched by the window server id.
/// </summary>
internal static unsafe partial class Windows
{
    /// <summary>The window level menus open at (<c>kCGPopUpMenuWindowLevel</c>).</summary>
    private const long MenuLayer = 101;

    /// <summary>How far below a window's top edge its title bar and a toolbar unified with it reach, in points.</summary>
    private const double TitleBarPoints = 60.0;

    private const string Graphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    [LibraryImport(Graphics)] private static partial nint CGWindowListCopyWindowInfo(uint option, uint relativeTo);
    [LibraryImport(Graphics)] private static partial byte CGRectMakeWithDictionaryRepresentation(nint dictionary, CGRect* rect);
    [LibraryImport("libc", SetLastError = true)] private static partial int kill(int pid, int signal);

    private static readonly nint Library = NativeLibrary.Load(Graphics);
    private static readonly nint NumberKey = CF.Constant(Library, "kCGWindowNumber");
    private static readonly nint OwnerKey = CF.Constant(Library, "kCGWindowOwnerPID");
    private static readonly nint LayerKey = CF.Constant(Library, "kCGWindowLayer");
    private static readonly nint BoundsKey = CF.Constant(Library, "kCGWindowBounds");
    private static readonly nint OnscreenKey = CF.Constant(Library, "kCGWindowIsOnscreen");
    private static readonly nint NameKey = CF.Constant(Library, "kCGWindowName");

    /// <summary>One entry of the window server's list.</summary>
    internal readonly record struct ServerWindow(uint Id, int Pid, long Layer, Rect? Bounds, bool Onscreen, string? Title);

    /// <summary>
    /// A window's id from the text the JavaScript side holds it as: decimal digits, with one <c>+</c> before them
    /// allowed (what Rust's <c>u32</c> parse takes), and nothing else.
    /// </summary>
    public static uint ParseId(string? id)
    {
        var digits = id is { Length: > 1 } && id[0] == '+' ? id.AsSpan(1) : id.AsSpan();
        return uint.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var window)
            ? window
            : throw Failure.Refused(Codes.WindowNotFound, $"\"{id}\" is not a window id");
    }

    /// <summary>Whether a process with this id exists, this user's or another's.</summary>
    public static bool Alive(int pid)
    {
        if (pid <= 0) return false;
        const int Eperm = 1;
        return kill(pid, 0) == 0 || Marshal.GetLastPInvokeError() == Eperm;
    }

    /// <summary>Every window the window server lists, front to back; only those of <paramref name="pid"/> when one is given.</summary>
    internal static List<ServerWindow> ServerWindows(int? pid = null)
    {
        const uint All = 0, ExcludeDesktop = 1 << 4;
        using var timing = Profile.Time("server windows");
        var found = new List<ServerWindow>();
        var list = CGWindowListCopyWindowInfo(All | ExcludeDesktop, 0);
        if (list == 0) return found;
        var count = CF.CFArrayGetCount(list);
        for (nint index = 0; index < count; index++)
        {
            var entry = CF.CFArrayGetValueAtIndex(list, index);
            if (Integer(entry, NumberKey) is not { } id || Integer(entry, OwnerKey) is not { } owner) continue;
            if (pid is { } wanted && owner != wanted) continue;
            Rect? bounds = null;
            var description = CF.CFDictionaryGetValue(entry, BoundsKey);
            CGRect rect = default;
            if (description != 0 && CGRectMakeWithDictionaryRepresentation(description, &rect) != 0)
            {
                bounds = new Rect(rect.Origin.X, rect.Origin.Y, rect.Size.Width, rect.Size.Height);
            }

            var onscreen = CF.CFDictionaryGetValue(entry, OnscreenKey);
            var title = CF.CFDictionaryGetValue(entry, NameKey);
            found.Add(new ServerWindow((uint)id, (int)owner, Integer(entry, LayerKey) ?? 0, bounds, onscreen != 0 && CF.CFBooleanGetValue(onscreen) != 0, title == 0 ? null : CF.ToString(title)));
        }

        CF.CFRelease(list);
        return found;
    }

    private static long? Integer(nint dictionary, nint key)
    {
        var value = CF.CFDictionaryGetValue(dictionary, key);
        return value != 0 && CF.TryInt64(value, out var number) ? number : null;
    }

    /// <summary>The app's accessibility windows, front to back, each with its window server id when it has one.</summary>
    public static List<(Element Element, uint? Id)> AxWindows(Element app)
    {
        // Every window, however many a document app restored: one past a fixed cap would list but never read.
        var count = app.Count("AXWindows", out var listed) == Ax.Success ? listed : 256;
        var windows = new List<(Element, uint?)>();
        // An app that runs with no window left: asking for one element of an empty list fails, which is no stall.
        if (count == 0) return windows;
        var error = app.Elements("AXWindows", count, out var elements);
        switch (error)
        {
            case Ax.Success:
                foreach (var element in elements) windows.Add((element, element.WindowId));
                return windows;
            case Ax.NoValue or Ax.AttributeUnsupported:
                return windows;
            case Ax.InvalidElement:
                throw Failure.Refused(Codes.AppNotFound, "the app is no longer running");
            case Ax.ApiDisabled:
                throw Failure.Refused(Codes.PermDenied, "this process has no Accessibility permission");
            case Ax.CannotComplete:
                throw Failure.Refused(Codes.AppUnresponsive, "the app did not answer its window list in time").WithDetails(Failure.Retryable);
            // An app that has no accessibility for its windows will not have it on a later read: say so, do not wait.
            case Ax.NotImplemented:
                throw Failure.Refused(Codes.ActionNotSupported, "the app does not expose its windows to accessibility");
            default:
                throw Failure.Refused(Codes.AppUnresponsive, $"reading the app's windows failed: {Ax.Describe(error)}").WithDetails(Failure.Retryable);
        }
    }

    /// <summary>The developer identifiers in a small subtree, <paramref name="levels"/> deep and at most 8 children a level.</summary>
    private static void Identifiers(Element element, int levels, List<string> found)
    {
        if (element.Text("AXIdentifier") is { } identifier) found.Add(identifier);
        if (levels <= 0 || element.Elements("AXChildren", 8, out var children) != Ax.Success) return;
        foreach (var child in children)
        {
            Identifiers(child, levels - 1, found);
            child.Dispose();
        }
    }

    /// <summary>
    /// Whether an untitled dialog with these identifiers inside is one macOS put among the app's windows: Siri's,
    /// which holds only its orb, identified <c>siri</c>.
    /// </summary>
    internal static bool SystemDialog(List<string> identifiers) => identifiers.Exists(identifier => identifier.Equals("siri", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether <paramref name="window"/> holds the app's focused window: is it, or carries it as a sheet or an alert.
    /// A parent the app did not answer for in time is no proof either way: it fails as <see cref="Ax.CannotComplete"/>.
    /// </summary>
    public static int HoldsFocus(Element focused, Element window, out bool holds)
    {
        holds = true;
        if (focused.Equals(window)) return Ax.Success;
        var error = focused.Attribute("AXParent", out var parent);
        holds = false;
        if (error == Ax.CannotComplete) return error;
        holds = error == Ax.Success && parent.AsElement is { } element && element.Equals(window);
        return Ax.Success;
    }

    /// <summary>The failure for a read that failed before anything was sent. A read the app did not answer in time is a stall, which a retry may get past.</summary>
    public static Failure Unread(int error, string what) => error switch
    {
        Ax.CannotComplete => Failure.Refused(Codes.AppUnresponsive, $"{what}: the app did not answer in time").WithDetails(Failure.Retryable),
        Ax.InvalidElement => Failure.Refused(Codes.StaleRef, $"{what}: the element no longer exists"),
        Ax.ApiDisabled => Failure.Refused(Codes.PermDenied, $"{what}: {Ax.Describe(error)}"),
        _ => Failure.Refused(Codes.ActionFailed, $"{what}: {Ax.Describe(error)}"),
    };

    /// <summary>The element an attribute names, such as the app's focused window. A stall fails; any other failure reads as none.</summary>
    public static Element? ElementAttribute(Element element, string name, string what)
    {
        var error = element.Attribute(name, out var value);
        if (error == Ax.CannotComplete) throw Unread(error, what);
        return error == Ax.Success ? value.AsElement : null;
    }

    /// <summary>The windows of one process: every accessibility window, and every normal-level window server window accessibility does not list.</summary>
    public static List<WindowInfo> List(int pid)
    {
        if (!Alive(pid)) throw Failure.Refused(Codes.AppNotFound, $"no process {pid} is running");
        var app = Element.Application(pid);
        // The window server's list needs no answer from the app: it is read while the app answers for its windows.
        var serverRead = Pool.Start(() => ServerWindows(pid));
        var focusedRead = Pool.Start(() => ElementAttribute(app, "AXFocusedWindow", "list windows"));
        var accessible = AxWindows(app);

        // Each window's own attributes are one request, and the requests of several windows go out together.
        var reads = new Pool.Pending<(int Error, AxValue[] Values)>?[accessible.Count];
        for (var index = 0; index < accessible.Count; index++)
        {
            var element = accessible[index].Element;
            if (accessible[index].Id is not null) reads[index] = Pool.Start(() => (element.Attributes(WindowAttributes, out var values), values));
        }

        // The app's focus decides which window is focused: a stall reading it fails the list, which a retry may get
        // past, rather than list every window as unfocused.
        var focused = focusedRead.Result;
        var server = serverRead.Result;
        var windows = new List<WindowInfo>();
        var listed = new List<uint>();
        var unresolved = 0;
        for (var index = 0; index < accessible.Count; index++)
        {
            var (element, named) = accessible[index];
            if (named is not { } id)
            {
                // Only a window counts: an app's AXWindows can hold other elements that never get an id.
                var roleError = element.Attribute("AXRole", out var role);
                if (roleError == Ax.Success ? role.AsText == "AXWindow" : roleError == Ax.CannotComplete) unresolved++;
                continue;
            }

            ServerWindow? entry = null;
            foreach (var candidate in server)
            {
                if (candidate.Id == id) { entry = candidate; break; }
            }

            var (error, values) = reads[index]!.Result;
            if (error != Ax.Success) values = new AxValue[WindowAttributes.Length];
            var title = values[0].AsText;
            var subrole = values[4].AsText;
            // Only an untitled dialog is read further: an app's own windows nearly all have titles.
            var system = false;
            if (subrole == "AXDialog" && string.IsNullOrWhiteSpace(title))
            {
                var identifiers = new List<string>();
                Identifiers(element, 3, identifiers);
                system = SystemDialog(identifiers);
            }

            Rect? axBounds = values[2].Kind == AxKind.Point && values[3].Kind == AxKind.Size ? new Rect(values[2].A, values[2].B, values[3].A, values[3].B) : null;
            var holds = false;
            if (focused is not null)
            {
                var holdError = HoldsFocus(focused, element, out holds);
                if (holdError != Ax.Success) throw Unread(holdError, "list windows");
            }

            var sheet = holds && !focused!.Equals(element);
            listed.Add(id);
            windows.Add(new WindowInfo
            {
                Id = id.ToString(CultureInfo.InvariantCulture),
                Title = title ?? entry?.Title,
                IsFocused = holds,
                SheetFocused = sheet,
                SheetId = sheet ? focused!.SheetKey : null,
                IsMain = values[5].AsBool ?? false,
                Visible = entry is { Onscreen: true },
                Accessible = true,
                Minimized = values[1].AsBool ?? false,
                Pid = pid,
                Bounds = axBounds ?? entry?.Bounds,
                System = system,
            });
        }

        foreach (var window in server)
        {
            // A window accessibility does not list counts only while it is on screen: AppKit keeps hidden helper windows.
            if (window.Layer != 0 || listed.Contains(window.Id) || !window.Onscreen) continue;
            // A window the window server lists with no size is a placeholder, not something on screen.
            if (window.Bounds is not { } bounds || bounds.Width < 1.0 || bounds.Height < 1.0) continue;
            if (DrawnInTitleBar(bounds, windows)) continue;
            windows.Add(new WindowInfo { Id = window.Id.ToString(CultureInfo.InvariantCulture), Title = window.Title, Visible = window.Onscreen, Pid = pid, Bounds = window.Bounds });
        }

        // A list that holds none of the app's accessibility windows while some had no window server id yet would read
        // as an app with none. A retryable stall: the id is there a moment later.
        if (listed.Count == 0 && unresolved > 0)
        {
            throw Failure.Refused(Codes.AppUnresponsive, $"{unresolved} window(s) of the app have no window server id yet").WithDetails(Failure.Retryable);
        }

        return windows;
    }

    private static readonly string[] WindowAttributes = ["AXTitle", "AXMinimized", "AXPosition", "AXSize", "AXSubrole", "AXMain"];

    /// <summary>
    /// Whether a window of <paramref name="pid"/> has left both lists <see cref="List"/> reads: the app's
    /// accessibility windows, and the window server's windows on screen.
    /// </summary>
    public static bool Closed(int pid, uint id)
    {
        if (!Alive(pid)) return true;
        bool listed;
        try
        {
            listed = AxWindows(Element.Application(pid)).Exists(window => window.Id == id);
        }
        catch (Failure failure)
        {
            listed = failure.Code != Codes.AppNotFound;
        }

        return !listed && !ServerWindows(pid).Exists(window => window.Id == id && window.Onscreen);
    }

    /// <summary>The accessibility element of a window of <paramref name="pid"/> by its window server id.</summary>
    public static Element Find(int pid, uint id)
    {
        var app = Element.Application(pid);
        foreach (var (element, window) in AxWindows(app))
        {
            if (window == id) return element;
        }

        if (ServerWindows(pid).Exists(window => window.Id == id))
        {
            throw Failure.Refused(Codes.WindowNotFound, $"window {id} has no accessibility element").WithDetails("{\"kind\":\"window_without_accessibility_element\"}");
        }

        throw Failure.Refused(Codes.WindowNotFound, $"the app has no window {id}");
    }

    /// <summary>
    /// The windows of <paramref name="pid"/> on screen that lie in the title bar of its window: what macOS draws
    /// there as a window of the app's own, such as the Window sharing button while the window is recorded.
    /// </summary>
    public static List<Rect> DrawnOverTitleBar(int pid, uint window)
    {
        // When the accessibility list cannot be read, nothing counts as drawn by macOS, and no control is left out on a guess.
        List<(Element Element, uint? Id)> listed;
        try
        {
            listed = AxWindows(Element.Application(pid));
        }
        catch (Failure)
        {
            return [];
        }

        // The window being read is one of them, so an empty list was not read, and a window whose id is unknown could be any.
        if (listed.Count == 0 || listed.Exists(entry => entry.Id is null)) return [];
        return DrawnOver(pid, window, ServerWindows(), listed.ConvertAll(entry => entry.Id!.Value));
    }

    internal static List<Rect> DrawnOver(int pid, uint window, List<ServerWindow> all, List<uint> listed)
    {
        var drawn = new List<Rect>();
        Rect? outer = null;
        foreach (var candidate in all)
        {
            if (candidate.Id == window && candidate.Onscreen) { outer = candidate.Bounds; break; }
        }

        if (outer is not { } frame) return drawn;
        foreach (var candidate in all)
        {
            if (candidate.Pid == pid && candidate.Id != window && candidate.Onscreen && candidate.Layer == 0 && !listed.Contains(candidate.Id)
                && candidate.Bounds is { } bounds && InTitleBar(bounds, frame))
            {
                drawn.Add(bounds);
            }
        }

        return drawn;
    }

    /// <summary>The window server's bounds of one window.</summary>
    public static Rect? ServerBounds(uint id)
    {
        foreach (var window in ServerWindows())
        {
            if (window.Id == id) return window.Bounds;
        }

        return null;
    }

    /// <summary>Whether a window accessibility does not list lies in the title bar of one it does list that is on screen.</summary>
    private static bool DrawnInTitleBar(Rect bounds, List<WindowInfo> listed) =>
        listed.Exists(outer => outer.Accessible && outer.Visible && outer.Bounds is { } frame && InTitleBar(bounds, frame));

    /// <summary>Whether <paramref name="inner"/> lies wholly in the title bar band of <paramref name="outer"/>.</summary>
    internal static bool InTitleBar(Rect inner, Rect outer) =>
        inner.X >= outer.X
        && inner.X + inner.Width <= outer.X + outer.Width
        && inner.Y >= outer.Y
        && inner.Y + inner.Height <= outer.Y + Math.Min(outer.Height, TitleBarPoints);

    /// <summary>One on-screen menu-layer window of a process: its window server id and bounds.</summary>
    internal readonly record struct MenuWindow(uint Id, Rect? Bounds);

    /// <summary>What the driver knows of who opened each process's menus. Guarded by itself.</summary>
    private static readonly Dictionary<int, PopupOwnership> PopupOwners = new();

    /// <summary>
    /// Records that the driver is about to send an input to window <paramref name="window"/> of <paramref name="pid"/>
    /// (optionally on <paramref name="control"/>), so any new menu-layer window that opens immediately after can be
    /// tied to them for the menu's lifetime.
    /// </summary>
    public static void RecordWindowAction(int pid, uint window, Element? control)
    {
        var open = MenuWindowsIn(pid, ServerWindows(pid)).ConvertAll(menu => menu.Id);
        lock (PopupOwners)
        {
            if (!PopupOwners.TryGetValue(pid, out var ownership)) PopupOwners[pid] = ownership = new PopupOwnership();
            ownership.RecordAction(window, control, open, Environment.TickCount64);
        }
    }

    /// <summary>
    /// Binds any newly opened on-screen menu-layer windows of <paramref name="pid"/> to the most recent recorded window
    /// action now, so the binding lasts for the menu's lifetime even if the first later snapshot arrives after
    /// <see cref="PopupOwnership.ActionWindow"/>.
    /// </summary>
    public static void BindOpenMenus(int pid)
    {
        var open = MenuWindowsIn(pid, ServerWindows(pid)).ConvertAll(menu => menu.Id);
        lock (PopupOwners)
        {
            if (PopupOwners.TryGetValue(pid, out var ownership)) ownership.Bind(open, Environment.TickCount64);
        }
    }

    /// <summary>Drops cached popup ownership state for a process that quit.</summary>
    public static void ForgetProcess(int pid)
    {
        lock (PopupOwners) PopupOwners.Remove(pid);
    }

    /// <summary>
    /// The driver-recorded owning regular window ids and originating controls for the on-screen menu-layer windows
    /// <paramref name="current"/> of <paramref name="pid"/>.
    /// </summary>
    public static Dictionary<uint, (uint Window, Element? Control)> ResolveMenuOwners(int pid, List<uint> current)
    {
        lock (PopupOwners)
        {
            if (current.Count == 0)
            {
                if (PopupOwners.TryGetValue(pid, out var known)) known.Clear();
                return new();
            }

            if (!PopupOwners.TryGetValue(pid, out var ownership)) PopupOwners[pid] = ownership = new PopupOwnership();
            return ownership.Resolve(current, Environment.TickCount64);
        }
    }

    /// <summary>How many menus <paramref name="pid"/> has open on screen: windows at the menu level.</summary>
    public static int OpenMenus(int pid) => MenuWindowsIn(pid, ServerWindows(pid)).Count;

    /// <summary>
    /// Every on-screen menu-layer window of <paramref name="pid"/> along with the bounds of its on-screen non-menu
    /// windows, read from one window server list so detached popup menus can be discovered and attributed to their
    /// owning window.
    /// </summary>
    public static (List<MenuWindow> Menus, List<(uint Id, Rect Bounds)> Regular) MenuWindowsAndRegular(int pid)
    {
        var all = ServerWindows(pid);
        return (MenuWindowsIn(pid, all), RegularWindowBoundsIn(pid, all));
    }

    internal static List<MenuWindow> MenuWindowsIn(int pid, List<ServerWindow> all)
    {
        var menus = new List<MenuWindow>();
        foreach (var window in all)
        {
            if (window.Pid == pid && window.Layer == MenuLayer && window.Onscreen) menus.Add(new MenuWindow(window.Id, window.Bounds));
        }

        return menus;
    }

    internal static List<(uint Id, Rect Bounds)> RegularWindowBoundsIn(int pid, List<ServerWindow> all)
    {
        var regular = new List<(uint, Rect)>();
        foreach (var window in all)
        {
            if (window.Pid == pid && window.Layer != MenuLayer && window.Onscreen && window.Bounds is { } bounds) regular.Add((window.Id, bounds));
        }

        return regular;
    }

    /// <summary>Whether <paramref name="pid"/> (or its optional <c>MenuBarAgent</c> host) has any menu open on screen.</summary>
    public static bool HasOpenMenu(int pid, int? hostPid) =>
        ServerWindows().Exists(window => (window.Pid == pid || hostPid == window.Pid) && window.Layer == MenuLayer && window.Onscreen);
}
