using System.Text.Json;

namespace Makomatic.Internal;

/// <summary>The exports about the machine and its processes: the lock screen, process facts, and window captures.</summary>
internal static unsafe partial class Module
{
    internal static void RegisterSystem(nint env, nint exports, nint state)
    {
        Napi.Sync(env, exports, state, "screenLocked", &ScreenLocked);
        Napi.Sync(env, exports, state, "processStarted", &ProcessStarted);
        Napi.AsyncBare(env, exports, state, "processesCarrying", ProcessesCarrying);
        Napi.Async(env, exports, state, "screenshot", Screenshot);
    }

    /// <summary>Whether the screen is locked; <c>null</c> when that cannot be told.</summary>
    private static nint ScreenLocked(nint env, nint* argv, int argc) =>
        Machine.ScreenLocked() is { } locked ? Napi.Boolean(env, locked) : Napi.Null(env);

    /// <summary>When a process started, in microseconds since the epoch; <c>null</c> when it is not running.</summary>
    private static nint ProcessStarted(nint env, nint* argv, int argc) =>
        argc > 0 && Processes.Started((int)Napi.Double(env, argv[0])) is { } started ? Napi.Number(env, started) : Napi.Null(env);

    /// <summary>
    /// Every process the worker may signal that carries the launch token, and their descendants; <c>null</c> when the
    /// processes cannot be listed. It reads every process, which takes tens of milliseconds, so it runs off the
    /// JavaScript thread. The answer is the list itself, in no envelope.
    /// </summary>
    private static void ProcessesCarrying(in Call call, Utf8JsonWriter data)
    {
        var token = Arguments(call.Arg(0), static token => token.GetString() ?? throw new InvalidOperationException());
        if (Processes.Carrying(token) is not { } pids)
        {
            data.WriteNullValue();
            return;
        }

        data.WriteStartArray();
        foreach (var pid in pids) data.WriteNumberValue(pid);
        data.WriteEndArray();
    }

    /// <summary>Captures a window into a PNG file; answers the display's scale.</summary>
    private static void Screenshot(in Call call, Utf8JsonWriter data)
    {
        var asked = call.Asked;
        var (window, path, deadline) = Arguments(call.Arg(0), options => (
            Text(options.GetProperty("windowId"u8)),
            Text(options.GetProperty("path"u8)),
            Deadline.After(asked, options.GetProperty("timeoutMs"u8).GetDouble())));
        var scale = Machine.Screenshot(Windows.ParseId(window), path, deadline);
        data.WriteStartObject();
        data.WriteNumber("scale_factor"u8, scale);
        data.WriteEndObject();
    }
}
