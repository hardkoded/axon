using System.Text.Json;

namespace Makomatic.Internal;

/// <summary>The exports that launch an app, find its running copies, reopen it, and say whether it shows in the Dock.</summary>
internal static unsafe partial class Module
{
    internal static void RegisterLaunch(nint env, nint exports, nint state)
    {
        Napi.Sync(env, exports, state, "inDock", &InDock);
        Napi.Async(env, exports, state, "launch", StartApp);
        Napi.Async(env, exports, state, "runningCopies", RunningCopies);
        Napi.Async(env, exports, state, "reopen", Reopen);
    }

    /// <summary>Whether a value was given: JavaScript's <c>undefined</c> arrives as <c>null</c>, or as nothing at all.</summary>
    internal static bool Given(JsonElement value) => value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

    /// <summary>An optional property of an options object; <c>null</c> when it was not given.</summary>
    internal static JsonElement? Optional(JsonElement options, ReadOnlySpan<byte> name) =>
        options.TryGetProperty(name, out var value) && Given(value) ? value : null;

    /// <summary>A string that must be one: <c>null</c> in its place is an argument of the wrong type.</summary>
    internal static string Text(JsonElement value) => value.GetString() ?? throw new InvalidOperationException();

    /// <summary>
    /// Whether the app shows in the Dock; <c>null</c> when no app runs as the process. An app that does not, such as a
    /// menu bar app, may run with no window at all.
    /// </summary>
    private static nint InDock(nint env, nint* argv, int argc)
    {
        if (argc == 0) return Napi.Null(env);
        // The JavaScript thread has no autorelease pool of its own, and AppKit autoreleases what it answers.
        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            return Launch.InDock((int)Napi.Double(env, argv[0])) is { } shown ? Napi.Boolean(env, shown) : Napi.Null(env);
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
    }

    /// <summary>Starts a new instance of an app.</summary>
    private static void StartApp(in Call call, Utf8JsonWriter data)
    {
        // The budget counts from the call, not from when a pool thread picks the work up.
        var asked = call.Asked;
        var request = Arguments(call.Arg(0), options =>
        {
            var arguments = new List<string>();
            foreach (var argument in options.GetProperty("arguments"u8).EnumerateArray()) arguments.Add(Text(argument));
            var environment = new List<(string Name, string Value)>();
            foreach (var variable in options.GetProperty("environment"u8).EnumerateObject()) environment.Add((variable.Name, Text(variable.Value)));
            environment.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
            return new LaunchRequest(
                Optional(options, "path"u8)?.GetString(),
                Optional(options, "bundleId"u8)?.GetString(),
                arguments,
                environment,
                Text(options.GetProperty("token"u8)),
                options.GetProperty("activate"u8).GetBoolean(),
                Deadline.After(asked, options.GetProperty("timeoutMs"u8).GetDouble()),
                options.GetProperty("claimMs"u8).GetDouble(),
                Optional(options, "inputId"u8)?.GetUInt32());
        });
        Launch.Start(request).Write(data);
    }

    /// <summary>The copies of an app that run now, for a session that attaches to one rather than launching its own.</summary>
    private static void RunningCopies(in Call call, Utf8JsonWriter data)
    {
        var (path, bundleId) = Arguments(call.Arg(0), static options => (Optional(options, "path"u8)?.GetString(), Optional(options, "bundleId"u8)?.GetString()));
        var copies = Launch.Running(path, bundleId);
        data.WriteStartArray();
        foreach (var copy in copies) copy.Write(data);
        data.WriteEndArray();
    }

    /// <summary>
    /// Sends a running app that shows no window the reopen event, as a click on its Dock icon does, without bringing
    /// it forward, and waits a moment for the window it opens. <c>started</c> is when the attached copy started
    /// (microseconds since the epoch): a later process given the same id is refused. <c>inputId</c> names the call, so
    /// <c>cancelInput</c> stops it before the event goes.
    /// </summary>
    private static void Reopen(in Call call, Utf8JsonWriter data)
    {
        var arguments = call;
        var (pid, started, inputId, deadline) = Arguments(call.Args, _ => (
            arguments.Arg(0).GetInt32(),
            Given(arguments.Arg(1)) ? Microseconds(arguments.Arg(1).GetDouble()) : (ulong?)null,
            Given(arguments.Arg(2)) ? arguments.Arg(2).GetUInt32() : (uint?)null,
            arguments.Deadline(arguments.Arg(3).GetDouble())));
        Launch.Reopen(pid, started, inputId, deadline).Write(data);
    }

    /// <summary>A start time a caller gave as a number, as the whole microseconds it stands for: none below zero, and no fraction.</summary>
    private static ulong Microseconds(double started) =>
        double.IsNaN(started) || started <= 0 ? 0 : started >= ulong.MaxValue ? ulong.MaxValue : (ulong)started;
}
