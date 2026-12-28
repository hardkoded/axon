using System.Globalization;
using System.Text.Json;
using Driver = global::Makomatic.Internal;

namespace Makomatic;

/// <summary>Turns what the driver answers into the public records, field by field.</summary>
internal static class Mapping
{
    public static Rect? Of(Driver.Rect? rect) => rect is { } given ? new Rect(given.X, given.Y, given.Width, given.Height) : null;

    public static RawNode Of(Driver.RawNode node)
    {
        List<RawNode>? children = null;
        if (node.Children.Count > 0)
        {
            children = new List<RawNode>(node.Children.Count);
            foreach (var child in node.Children) children.Add(Of(child));
        }

        return new RawNode
        {
            RefId = node.RefId,
            Role = node.Role,
            Name = node.Name,
            Value = node.Value,
            Description = node.Description,
            Hint = node.Hint,
            Level = node.Level is { } level ? (int)Math.Min(level, int.MaxValue) : null,
            Placeholder = node.Placeholder,
            NativeId = node.NativeId is { } identifier ? new NativeId("ax_identifier", identifier) : null,
            States = node.States.Count == 0 ? null : node.States.ToArray(),
            AvailableActions = node.Actions.Length == 0 ? null : node.Actions,
            ScrollAxes = node.ScrollAxes.Length == 0 ? null : node.ScrollAxes,
            Bounds = Of(node.Bounds),
            SubtreeTruncated = node.SubtreeTruncated ? true : null,
            ChildrenCount = node.ChildrenCount,
            Elided = node.Elided == 0 ? null : node.Elided,
            Children = children,
        };
    }

    public static RawSnapshot Of(Driver.RawSnapshot snapshot) => new()
    {
        SnapshotId = snapshot.SnapshotId,
        Complete = snapshot.Complete,
        TimedOut = snapshot.TimedOut ? true : null,
        RootUnread = snapshot.RootUnread ? true : null,
        Truncated = snapshot.Truncated,
        RefCount = snapshot.RefCount,
        Tree = Of(snapshot.Tree),
        Window = snapshot.WindowId is { } id ? new SnapshotWindow(id, snapshot.WindowTitle) : null,
    };

    public static IReadOnlyList<RawWindow> Of(List<Driver.WindowInfo> windows)
    {
        var mapped = new RawWindow[windows.Count];
        for (var index = 0; index < mapped.Length; index++)
        {
            var window = windows[index];
            mapped[index] = new RawWindow
            {
                Id = window.Id,
                Title = window.Title,
                IsFocused = window.IsFocused,
                SheetFocused = window.SheetFocused ? true : null,
                SheetId = window.SheetId,
                IsMain = window.IsMain,
                Visible = window.Visible,
                Accessible = window.Accessible,
                Minimized = window.Minimized,
                Pid = window.Pid,
                Bounds = Of(window.Bounds),
                System = window.System ? true : null,
            };
        }

        return mapped;
    }

    public static Launched Of(Driver.Launched launched) =>
        new(launched.Pid, launched.App, launched.BundleId, Microseconds(launched.Started), launched.RunningBefore);

    public static IReadOnlyList<RunningCopy> Of(List<Driver.RunningCopy> copies)
    {
        var mapped = new RunningCopy[copies.Count];
        for (var index = 0; index < mapped.Length; index++)
        {
            var copy = copies[index];
            mapped[index] = new RunningCopy(copy.Pid, copy.App, copy.BundleId, Microseconds(copy.Started), copy.Active);
        }

        return mapped;
    }

    public static IReadOnlyList<RawMenuItem> Of(List<Driver.AppMenu.Item> items)
    {
        var mapped = new RawMenuItem[items.Count];
        for (var index = 0; index < mapped.Length; index++)
        {
            var item = items[index];
            mapped[index] = new RawMenuItem(item.Title, item.Enabled, item.Checked, item.Shortcut, item.Submenu is { } submenu ? Of(submenu) : null);
        }

        return mapped;
    }

    public static IReadOnlyList<RawMenuLevelItem> Of(List<Driver.AppMenu.LevelItem> items)
    {
        var mapped = new RawMenuLevelItem[items.Count];
        for (var index = 0; index < mapped.Length; index++) mapped[index] = new RawMenuLevelItem(items[index].Title, items[index].Enabled, items[index].HasSubmenu);
        return mapped;
    }

    public static DriverError Of(Driver.Failure failure) => new(
        failure.Code,
        failure.Message,
        new Disposition(failure.Delivered ? "delivered_unverified" : "not_delivered"),
        Details(failure.Details));

    /// <summary>A start time the driver holds as a number, as whole microseconds.</summary>
    private static long? Microseconds(double? started) => started is { } value && double.IsFinite(value) ? (long)value : null;

    /// <summary>A failure's details, which the driver holds as the text of a JSON object, as a dictionary.</summary>
    private static IReadOnlyDictionary<string, object?>? Details(string? json)
    {
        if (json is null) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            return Value(document.RootElement) as IReadOnlyDictionary<string, object?>;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static object? Value(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var members = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var member in element.EnumerateObject()) members[member.Name] = Value(member.Value);
                return members;
            case JsonValueKind.Array:
                var items = new List<object?>(element.GetArrayLength());
                foreach (var item in element.EnumerateArray()) items.Add(Value(item));
                return items;
            case JsonValueKind.String:
                return element.GetString();
            case JsonValueKind.Number:
                return element.TryGetInt64(out var whole) ? whole : element.GetDouble();
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            default:
                return null;
        }
    }
}
