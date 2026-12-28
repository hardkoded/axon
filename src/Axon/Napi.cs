using System.Buffers;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Axon;

/// <summary>One call from JavaScript: its arguments as a JSON array, and when it was made.</summary>
internal readonly struct Call(JsonElement args, long asked)
{
    public JsonElement Args { get; } = args;

    /// <summary>The <see cref="Stopwatch"/> timestamp of the call, taken on the JavaScript thread.</summary>
    public long Asked { get; } = asked;

    /// <summary>Argument <paramref name="index"/>, or an undefined element when the caller passed none.</summary>
    public JsonElement Arg(int index) => index < Args.GetArrayLength() ? Args[index] : default;

    public Deadline Deadline(double timeoutMs) => Axon.Deadline.After(Asked, timeoutMs);
}

/// <summary>A point in time a call must end by.</summary>
internal readonly struct Deadline(long ticks)
{
    public static Deadline After(long from, double timeoutMs) =>
        new(from + (long)((ulong)Math.Max(timeoutMs, 0.0) * (double)Stopwatch.Frequency / 1000.0));

    /// <summary>A deadline <paramref name="timeoutMs"/> from now.</summary>
    public static Deadline In(double timeoutMs) => After(Stopwatch.GetTimestamp(), timeoutMs);

    /// <summary>The one of two deadlines that comes first.</summary>
    public static Deadline Earlier(Deadline a, Deadline b) => a.Ticks <= b.Ticks ? a : b;

    /// <summary>The deadline that comes <paramref name="milliseconds"/> before this one.</summary>
    public Deadline Minus(double milliseconds) => new(ticks - (long)(milliseconds * Stopwatch.Frequency / 1000.0));

    private long Ticks => ticks;

    public bool Expired => Stopwatch.GetTimestamp() >= ticks;

    /// <summary>How long is left, never negative.</summary>
    public TimeSpan Left => Expired ? TimeSpan.Zero : Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), ticks);
}

/// <summary>Writes the <c>data</c> of a call's envelope; throws <see cref="Failure"/> to answer an error.</summary>
internal delegate void Handler(in Call call, Utf8JsonWriter data);

/// <summary>The slice of Node-API this addon uses. Node exports these symbols from its own executable.</summary>
internal static unsafe partial class Napi
{
    private const string Host = "node-host";

    /// <summary>How many calls may block at once before a new one waits for a thread.</summary>
    private const int BlockingThreads = 64;

    private static int bound;

    /// <summary>Points the Node-API imports at the host, once: Node loads the addon again for every worker thread.</summary>
    internal static void BindToHost()
    {
        if (Interlocked.Exchange(ref bound, 1) != 0) return;
        // Calls block while they wait on an app (a launch, a typed text, a pressed key), and their deadlines count from
        // when they were asked. The pool adds a thread only about twice a second once every core has one, so many test
        // workers waiting at once would hold up the next call; with these threads on hand it starts at once.
        ThreadPool.GetMinThreads(out var workers, out var completions);
        ThreadPool.SetMinThreads(Math.Max(workers, BlockingThreads), completions);
        NativeLibrary.SetDllImportResolver(Assembly.GetExecutingAssembly(), static (name, _, _) => name == Host ? NativeLibrary.GetMainProgramHandle() : 0);
    }

    [LibraryImport(Host)] internal static partial int napi_create_function(nint env, byte* name, nuint length, delegate* unmanaged<nint, nint, nint> callback, nint data, out nint result);
    [LibraryImport(Host)] internal static partial int napi_set_named_property(nint env, nint target, byte* name, nint value);
    [LibraryImport(Host)] internal static partial int napi_get_named_property(nint env, nint target, byte* name, out nint value);
    [LibraryImport(Host)] internal static partial int napi_get_cb_info(nint env, nint info, nuint* argc, nint* argv, nint* thisArg, nint* data);
    [LibraryImport(Host)] internal static partial int napi_get_global(nint env, out nint result);
    [LibraryImport(Host)] internal static partial int napi_call_function(nint env, nint receiver, nint function, nuint argc, nint* argv, out nint result);
    [LibraryImport(Host)] internal static partial int napi_create_reference(nint env, nint value, uint initial, out nint result);
    [LibraryImport(Host)] internal static partial int napi_get_reference_value(nint env, nint reference, out nint result);
    [LibraryImport(Host)] internal static partial int napi_create_string_utf8(nint env, byte* text, nuint length, out nint result);
    [LibraryImport(Host)] internal static partial int napi_get_value_string_utf8(nint env, nint value, byte* buffer, nuint size, out nuint length);
    [LibraryImport(Host)] internal static partial int napi_create_promise(nint env, out nint deferred, out nint promise);
    [LibraryImport(Host)] internal static partial int napi_resolve_deferred(nint env, nint deferred, nint value);
    [LibraryImport(Host)] internal static partial int napi_create_threadsafe_function(nint env, nint function, nint resource, nint resourceName, nuint maxQueue, nuint threads, nint finalizeData, nint finalize, nint context, delegate* unmanaged<nint, nint, nint, nint, void> callJs, out nint result);
    [LibraryImport(Host)] internal static partial int napi_call_threadsafe_function(nint function, nint data, int blocking);
    [LibraryImport(Host)] internal static partial int napi_acquire_threadsafe_function(nint function);
    [LibraryImport(Host)] internal static partial int napi_release_threadsafe_function(nint function, int mode);
    [LibraryImport(Host)] internal static partial int napi_ref_threadsafe_function(nint env, nint function);
    [LibraryImport(Host)] internal static partial int napi_unref_threadsafe_function(nint env, nint function);
    [LibraryImport(Host)] internal static partial int napi_create_array_with_length(nint env, nuint length, out nint result);
    [LibraryImport(Host)] internal static partial int napi_set_element(nint env, nint array, uint index, nint value);
    [LibraryImport(Host)] internal static partial int napi_create_object(nint env, out nint result);
    [LibraryImport(Host)] internal static partial int napi_get_boolean(nint env, [MarshalAs(UnmanagedType.U1)] bool value, out nint result);
    [LibraryImport(Host)] internal static partial int napi_get_null(nint env, out nint result);
    [LibraryImport(Host)] internal static partial int napi_get_undefined(nint env, out nint result);
    [LibraryImport(Host)] internal static partial int napi_create_uint32(nint env, uint value, out nint result);
    [LibraryImport(Host)] internal static partial int napi_create_double(nint env, double value, out nint result);
    [LibraryImport(Host)] internal static partial int napi_get_value_double(nint env, nint value, out double result);

    /// <summary>What one JavaScript environment (the main thread, or a worker) holds of this addon.</summary>
    private sealed class EnvState
    {
        public nint Completions;
        public nint Json;
        public nint Parse;
        public nint Stringify;
        public int Pending;
    }

    private sealed class Export(EnvState state, Handler? handler, delegate* managed<nint, nint*, int, nint> direct, bool bare = false)
    {
        public readonly EnvState State = state;
        public readonly Handler? Handler = handler;

        /// <summary>The call resolves with the handler's value itself, not an envelope.</summary>
        public readonly bool Bare = bare;
        public readonly delegate* managed<nint, nint*, int, nint> Direct = direct;
    }

    private sealed class Completion(EnvState state, nint deferred, byte[] buffer, int length)
    {
        public readonly EnvState State = state;
        public readonly nint Deferred = deferred;
        public readonly byte[] Buffer = buffer;
        public readonly int Length = length;
    }

    /// <summary>Starts registering exports for one environment.</summary>
    internal static nint Begin(nint env)
    {
        BindToHost();
        var state = new EnvState();
        napi_get_global(env, out var global);
        nint json, parse, stringify, name;
        fixed (byte* key = "JSON\0"u8) napi_get_named_property(env, global, key, out json);
        fixed (byte* key = "parse\0"u8) napi_get_named_property(env, json, key, out parse);
        fixed (byte* key = "stringify\0"u8) napi_get_named_property(env, json, key, out stringify);
        napi_create_reference(env, json, 1, out state.Json);
        napi_create_reference(env, parse, 1, out state.Parse);
        napi_create_reference(env, stringify, 1, out state.Stringify);
        fixed (byte* text = "axon"u8) napi_create_string_utf8(env, text, 4, out name);
        var handle = GCHandle.ToIntPtr(GCHandle.Alloc(state));
        napi_create_threadsafe_function(env, 0, 0, name, 0, 1, 0, 0, handle, &Complete, out state.Completions);
        napi_unref_threadsafe_function(env, state.Completions);
        return handle;
    }

    /// <summary>Exports a call that runs off the JavaScript thread and resolves with an envelope.</summary>
    internal static void Async(nint env, nint exports, nint state, string name, Handler handler) =>
        Define(env, exports, name, new Export((EnvState)GCHandle.FromIntPtr(state).Target!, handler, null));

    /// <summary>
    /// Exports a call that runs off the JavaScript thread and resolves with the value the handler writes, with no
    /// envelope around it, and with <c>null</c> when the handler fails.
    /// </summary>
    internal static void AsyncBare(nint env, nint exports, nint state, string name, Handler handler) =>
        Define(env, exports, name, new Export((EnvState)GCHandle.FromIntPtr(state).Target!, handler, null, bare: true));

    /// <summary>Exports a call that answers on the JavaScript thread.</summary>
    internal static void Sync(nint env, nint exports, nint state, string name, delegate* managed<nint, nint*, int, nint> direct) =>
        Define(env, exports, name, new Export((EnvState)GCHandle.FromIntPtr(state).Target!, null, direct));

    private static void Define(nint env, nint exports, string name, Export export)
    {
        var utf8 = Encoding.UTF8.GetBytes(name + "\0");
        fixed (byte* pointer = utf8)
        {
            napi_create_function(env, pointer, (nuint)(utf8.Length - 1), &Dispatch, GCHandle.ToIntPtr(GCHandle.Alloc(export)), out var function);
            napi_set_named_property(env, exports, pointer, function);
        }
    }

    [UnmanagedCallersOnly]
    private static nint Dispatch(nint env, nint info)
    {
        nuint argc = 8;
        var argv = stackalloc nint[8];
        nint data;
        napi_get_cb_info(env, info, &argc, argv, null, &data);
        var export = (Export)GCHandle.FromIntPtr(data).Target!;
        var count = (int)Math.Min(argc, 8);
        return export.Handler is null ? export.Direct(env, argv, count) : Start(env, export, argv, count);
    }

    private static nint Start(nint env, Export export, nint* argv, int argc)
    {
        var asked = Stopwatch.GetTimestamp();
        var state = export.State;
        napi_create_array_with_length(env, (nuint)argc, out var array);
        for (var index = 0; index < argc; index++) napi_set_element(env, array, (uint)index, argv[index]);
        napi_get_reference_value(env, state.Json, out var json);
        napi_get_reference_value(env, state.Stringify, out var stringify);
        napi_call_function(env, json, stringify, 1, &array, out var text);
        napi_get_value_string_utf8(env, text, null, 0, out var length);
        var arguments = new byte[(int)length + 1];
        fixed (byte* buffer = arguments) napi_get_value_string_utf8(env, text, buffer, length + 1, out _);
        napi_create_promise(env, out var deferred, out var promise);
        if (state.Pending++ == 0) napi_ref_threadsafe_function(env, state.Completions);
        // The work holds the function until it has posted its answer, so an environment torn down meanwhile (a
        // terminated worker) closes the function instead of freeing it under the pool thread.
        napi_acquire_threadsafe_function(state.Completions);
        var handler = export.Handler!;
        var bare = export.Bare;
        ThreadPool.UnsafeQueueUserWorkItem(_ =>
        {
            var output = new ArrayBufferWriter<byte>(4096);
            Run(handler, arguments.AsMemory(0, (int)length), asked, bare, output);
            var written = output.WrittenSpan;
            var bytes = ArrayPool<byte>.Shared.Rent(written.Length);
            written.CopyTo(bytes);
            var completion = GCHandle.ToIntPtr(GCHandle.Alloc(new Completion(state, deferred, bytes, written.Length)));
            if (napi_call_threadsafe_function(state.Completions, completion, 1) != 0)
            {
                // The environment is closing: nobody is left to resolve the promise.
                GCHandle.FromIntPtr(completion).Free();
                ArrayPool<byte>.Shared.Return(bytes);
            }

            napi_release_threadsafe_function(state.Completions, 0);
        }, null);
        return promise;
    }

    /// <summary>
    /// Runs a handler in an autorelease pool and writes its envelope: <c>{ ok, data }</c> or <c>{ ok, error }</c>. A
    /// <paramref name="bare"/> call writes the handler's value alone, or <c>null</c> when it failed.
    /// </summary>
    private static void Run(Handler handler, ReadOnlyMemory<byte> arguments, long asked, bool bare, ArrayBufferWriter<byte> output)
    {
        Ax.Init();
        var pool = ObjC.objc_autoreleasePoolPush();
        Failure? failure = null;
        try
        {
            using var document = JsonDocument.Parse(arguments);
            using var writer = new Utf8JsonWriter(output, new JsonWriterOptions { SkipValidation = true });
            if (!bare)
            {
                writer.WriteStartObject();
                writer.WriteBoolean("ok"u8, true);
                writer.WritePropertyName("data"u8);
            }

            handler(new Call(document.RootElement, asked), writer);
            if (!bare) writer.WriteEndObject();
        }
        catch (Failure refused)
        {
            failure = refused;
        }
        catch (Exception error)
        {
            failure = Failure.Unconfirmed(Codes.Internal, $"the native call failed: {error.GetType().Name}: {error.Message}");
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }

        if (failure is null) return;
        output.ResetWrittenCount();
        if (bare)
        {
            output.Write("null"u8);
            return;
        }

        using var errors = new Utf8JsonWriter(output);
        failure.WriteEnvelope(errors);
    }

    [UnmanagedCallersOnly]
    private static void Complete(nint env, nint callback, nint context, nint data)
    {
        var handle = GCHandle.FromIntPtr(data);
        var completion = (Completion)handle.Target!;
        handle.Free();
        try
        {
            if (env == 0) return;
            var state = completion.State;
            nint text;
            fixed (byte* bytes = completion.Buffer) napi_create_string_utf8(env, bytes, (nuint)completion.Length, out text);
            napi_get_reference_value(env, state.Json, out var json);
            napi_get_reference_value(env, state.Parse, out var parse);
            napi_call_function(env, json, parse, 1, &text, out var value);
            napi_resolve_deferred(env, completion.Deferred, value);
            if (--state.Pending == 0) napi_unref_threadsafe_function(env, state.Completions);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(completion.Buffer);
        }
    }

    internal static nint Boolean(nint env, bool value) { napi_get_boolean(env, value, out var result); return result; }
    internal static nint Null(nint env) { napi_get_null(env, out var result); return result; }
    internal static nint Undefined(nint env) { napi_get_undefined(env, out var result); return result; }
    internal static nint Number(nint env, double value) { napi_create_double(env, value, out var result); return result; }
    internal static nint UInt32(nint env, uint value) { napi_create_uint32(env, value, out var result); return result; }
    internal static double Double(nint env, nint value) { napi_get_value_double(env, value, out var result); return result; }

    internal static string String(nint env, nint value)
    {
        napi_get_value_string_utf8(env, value, null, 0, out var length);
        var bytes = new byte[(int)length + 1];
        fixed (byte* buffer = bytes) napi_get_value_string_utf8(env, value, buffer, length + 1, out _);
        return Encoding.UTF8.GetString(bytes, 0, (int)length);
    }

    internal static void Set(nint env, nint target, ReadOnlySpan<byte> nameWithNul, nint value)
    {
        fixed (byte* pointer = nameWithNul) napi_set_named_property(env, target, pointer, value);
    }
}

internal static partial class ObjC
{
    private const string Lib = "/usr/lib/libobjc.A.dylib";

    [LibraryImport(Lib)] internal static partial nint objc_autoreleasePoolPush();
    [LibraryImport(Lib)] internal static partial void objc_autoreleasePoolPop(nint pool);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint objc_getClass(string name);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint sel_registerName(string name);

    // objc_msgSend has no signature of its own: each import below is the one of the methods it is used for.
    [LibraryImport(Lib, EntryPoint = "objc_msgSend")] internal static partial nint Send(nint receiver, nint selector);
    [LibraryImport(Lib, EntryPoint = "objc_msgSend")] internal static partial nint Send(nint receiver, nint selector, nint argument);
    [LibraryImport(Lib, EntryPoint = "objc_msgSend")] internal static partial nint Send(nint receiver, nint selector, int argument);
    [LibraryImport(Lib, EntryPoint = "objc_msgSend")] internal static partial byte SendBool(nint receiver, nint selector);
    [LibraryImport(Lib, EntryPoint = "objc_msgSend")] internal static partial int SendInt(nint receiver, nint selector);
}
