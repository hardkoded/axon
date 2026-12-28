using System.Text.Json;

namespace Makomatic.Internal;

/// <summary>The export that reads an app's status items in the menu bar.</summary>
internal static unsafe partial class Module
{
    internal static void RegisterStatusItems(nint env, nint exports, nint state) =>
        Napi.Async(env, exports, state, "statusItems", TakeStatusItems);

    /// <summary>
    /// The app's status items in the menu bar, as a snapshot of their own: an <c>application</c> holding a
    /// <c>menubar</c> of one node per item, with its open menu or the popover it shows. <c>null</c> when the app
    /// shows none.
    /// </summary>
    private static void TakeStatusItems(in Call call, Utf8JsonWriter data)
    {
        // The budget counts from the call, not from when a pool thread picks the work up.
        var asked = call.Asked;
        var request = Arguments(call.Arg(0), options => new SnapshotRequest(
            options.GetProperty("pid"u8).GetInt32(),
            (int)Math.Min(options.GetProperty("maxDepth"u8).GetUInt32(), int.MaxValue),
            options.GetProperty("interactive"u8).GetBoolean(),
            options.GetProperty("offscreenItems"u8).GetBoolean(),
            Deadline.After(asked, options.GetProperty("timeoutMs"u8).GetDouble())));
        if (StatusItems.Take(request) is { } snapshot) snapshot.Write(data);
        else data.WriteNullValue();
    }
}
