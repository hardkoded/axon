using System.Runtime.InteropServices;
using System.Text.Json;

namespace Axon;

/// <summary>
/// The addon's entry: Node calls <c>napi_register_module_v1</c> when it loads the library. Every call that talks to
/// another process runs off the JavaScript thread and resolves with an envelope (<c>{ ok, data }</c> or
/// <c>{ ok, error }</c>), never a rejection, so the engine maps each failure onto its error contract.
/// </summary>
internal static unsafe partial class Module
{
    [UnmanagedCallersOnly(EntryPoint = "napi_register_module_v1")]
    private static nint Register(nint env, nint exports)
    {
        var state = Napi.Begin(env);
        Napi.Sync(env, exports, state, "status", &Status);
        Napi.Sync(env, exports, state, "inputId", &InputId);
        Napi.Sync(env, exports, state, "cancelInput", &CancelInput);
        Napi.Sync(env, exports, state, "forgetProcess", &ForgetProcess);
        if (Profile.On)
        {
            Napi.Sync(env, exports, state, "profile", &ProfileReport);
            Napi.Async(env, exports, state, "attributeCosts", Diagnostics.AttributeCosts);
        }
        Napi.Async(env, exports, state, "listWindows", ListWindows);
        Napi.Async(env, exports, state, "snapshot", TakeSnapshot);
        RegisterSystem(env, exports, state);
        RegisterLaunch(env, exports, state);
        RegisterInput(env, exports, state);
        RegisterActions(env, exports, state);
        RegisterStatusItems(env, exports, state);
        RegisterMenu(env, exports, state);
        return exports;
    }

    private static nint Status(nint env, nint* argv, int argc)
    {
        Ax.Init();
        Napi.napi_create_object(env, out var result);
        Napi.Set(env, result, "accessibility\0"u8, Napi.Boolean(env, Ax.Trusted));
        Napi.Set(env, result, "screenRecording\0"u8, Napi.Boolean(env, Machine.ScreenRecording));
        return result;
    }

    private static nint InputId(nint env, nint* argv, int argc) => Napi.UInt32(env, Runs.NextInputId());

    private static nint CancelInput(nint env, nint* argv, int argc)
    {
        if (argc > 0) Runs.Cancel((uint)Napi.Double(env, argv[0]));
        return Napi.Undefined(env);
    }

    private static nint ForgetProcess(nint env, nint* argv, int argc)
    {
        if (argc > 0) Refs.ForgetProcess((int)Napi.Double(env, argv[0]));
        return Napi.Undefined(env);
    }

    private static nint ProfileReport(nint env, nint* argv, int argc)
    {
        var text = System.Text.Encoding.UTF8.GetBytes(Profile.Report());
        nint result;
        fixed (byte* bytes = text) Napi.napi_create_string_utf8(env, bytes, (nuint)text.Length, out result);
        return result;
    }

    /// <summary>
    /// A window's id from the text the JavaScript side holds it as: decimal digits, with one <c>+</c> before them
    /// allowed (what Rust's <c>u32</c> parse takes), and nothing else.
    /// </summary>
    internal static uint WindowId(string? id)
    {
        var digits = id is { Length: > 1 } && id[0] == '+' ? id.AsSpan(1) : id.AsSpan();
        return uint.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var window)
            ? window
            : throw Failure.Refused(Codes.WindowNotFound, $"\"{id}\" is not a window id");
    }

    private static void ListWindows(in Call call, Utf8JsonWriter data)
    {
        var pid = Arguments(call.Arg(0), static pid => pid.GetInt32());
        var windows = Windows.List(pid);
        data.WriteStartArray();
        foreach (var window in windows) window.Write(data);
        data.WriteEndArray();
    }

    private static void TakeSnapshot(in Call call, Utf8JsonWriter data)
    {
        var asked = call.Asked;
        var (request, window) = Arguments(call.Arg(0), options => (
            new SnapshotRequest(
                options.GetProperty("pid"u8).GetInt32(),
                (int)Math.Min(options.GetProperty("maxDepth"u8).GetUInt32(), int.MaxValue),
                options.GetProperty("interactive"u8).GetBoolean(),
                options.GetProperty("offscreenItems"u8).GetBoolean(),
                Deadline.After(asked, options.GetProperty("timeoutMs"u8).GetDouble())),
            Text(options.GetProperty("windowId"u8))));
        Snapshot.Take(request, WindowId(window)).Write(data);
    }

    /// <summary>Reads a call's arguments; one that is missing or of the wrong type refuses the call before anything is sent.</summary>
    private static T Arguments<T>(JsonElement value, Func<JsonElement, T> read)
    {
        try
        {
            return read(value);
        }
        catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw Failure.Refused(Codes.InvalidArgs, "an argument of the call is missing or of the wrong type");
        }
    }
}
