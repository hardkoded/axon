using System.Text.Json;

namespace Makomatic.Internal;

/// <summary>The exports that read an app's menu bar and press one of its items, with the menus closed.</summary>
internal static unsafe partial class Module
{
    internal static void RegisterMenu(nint env, nint exports, nint state)
    {
        Napi.Async(env, exports, state, "menuBar", MenuBar);
        Napi.Async(env, exports, state, "menuLevel", MenuLevel);
        Napi.Async(env, exports, state, "menuClick", MenuClick);
    }

    /// <summary>A list of titles: every one must be a string.</summary>
    private static List<string> Titles(JsonElement value)
    {
        var titles = new List<string>(value.GetArrayLength());
        foreach (var title in value.EnumerateArray()) titles.Add(Text(title));
        return titles;
    }

    /// <summary>Every item of an app's menu bar, with their submenus, read with the menus closed.</summary>
    private static void MenuBar(in Call call, Utf8JsonWriter data)
    {
        var arguments = call;
        var (pid, deadline) = Arguments(call.Args, _ => (arguments.Arg(0).GetInt32(), arguments.Deadline(arguments.Arg(1).GetDouble())));
        var items = AppMenu.Read(pid, deadline);
        data.WriteStartArray();
        foreach (var item in items) item.Write(data);
        data.WriteEndArray();
    }

    /// <summary>
    /// The items of one menu of an app's menu bar, the one a path of titles opens, read with the menus closed and
    /// without reading any other menu. <c>path</c> holds one title per level from the menu bar down, each matched
    /// exactly; empty for the menu bar's own items.
    /// </summary>
    private static void MenuLevel(in Call call, Utf8JsonWriter data)
    {
        var asked = call.Asked;
        var (pid, path, deadline) = Arguments(call.Arg(0), options => (
            options.GetProperty("pid"u8).GetInt32(),
            Titles(options.GetProperty("path"u8)),
            Deadline.After(asked, options.GetProperty("timeoutMs"u8).GetDouble())));
        var items = AppMenu.Level(pid, path, deadline);
        data.WriteStartArray();
        foreach (var item in items) item.Write(data);
        data.WriteEndArray();
    }

    /// <summary>
    /// Presses the menu item a path of titles names, as choosing it from the open menu does, with the menus closed.
    /// <c>path</c> holds one title per level from the menu bar down, each matched exactly (<c>["File", "Save"]</c>);
    /// <c>titles</c> holds, per level of <c>path</c>, the titles of every item the caller read there, and a level
    /// that reads otherwise now is refused. <c>inputId</c> names the press, so <c>cancelInput</c> can stop it before
    /// the item is pressed.
    /// </summary>
    private static void MenuClick(in Call call, Utf8JsonWriter data)
    {
        var asked = call.Asked;
        var (pid, path, titles, inputId, deadline) = Arguments(call.Arg(0), options =>
        {
            var levels = new List<List<string>>();
            foreach (var level in options.GetProperty("titles"u8).EnumerateArray()) levels.Add(Titles(level));
            return (
                options.GetProperty("pid"u8).GetInt32(),
                Titles(options.GetProperty("path"u8)),
                levels,
                Optional(options, "inputId"u8)?.GetUInt32(),
                Deadline.After(asked, options.GetProperty("timeoutMs"u8).GetDouble()));
        });
        AppMenu.Click(pid, path, titles, inputId, deadline);
        Empty(data);
    }
}
