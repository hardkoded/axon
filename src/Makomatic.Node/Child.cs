using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace Makomatic.Internal;

/// <summary>
/// A program the driver runs (<c>open</c>, <c>codesign</c>, <c>screencapture</c>): started with <c>posix_spawn</c>
/// with no standard input or output, and its standard error on a pipe, read once it has exited. The driver runs
/// inside Node, so it never goes through a child-process layer that installs signal handlers of its own.
/// </summary>
internal sealed unsafe partial class Child : IDisposable
{
    private const int ReadOnly = 0, WriteOnly = 1;
    private const int NoHang = 1;
    private const int Interrupted = 4;
    private const int Kill = 9;

    [LibraryImport("libc")] private static partial int posix_spawn(int* pid, byte* path, nint* actions, nint attributes, byte** arguments, byte** environment);
    [LibraryImport("libc")] private static partial int posix_spawn_file_actions_init(nint* actions);
    [LibraryImport("libc")] private static partial int posix_spawn_file_actions_destroy(nint* actions);
    [LibraryImport("libc")] private static partial int posix_spawn_file_actions_addopen(nint* actions, int descriptor, byte* path, int flags, ushort mode);
    [LibraryImport("libc")] private static partial int posix_spawn_file_actions_adddup2(nint* actions, int descriptor, int target);
    [LibraryImport("libc")] private static partial int posix_spawnattr_init(nint* attributes);
    [LibraryImport("libc")] private static partial int posix_spawnattr_destroy(nint* attributes);
    [LibraryImport("libc")] private static partial int posix_spawnattr_setsigmask(nint* attributes, uint* mask);
    [LibraryImport("libc")] private static partial int posix_spawnattr_setsigdefault(nint* attributes, uint* signals);
    [LibraryImport("libc")] private static partial int posix_spawnattr_setflags(nint* attributes, short flags);
    [LibraryImport("libc", SetLastError = true)] private static partial int waitpid(int pid, int* status, int options);
    [LibraryImport("libc")] private static partial int kill(int pid, int signal);
    [LibraryImport("libc")] private static partial byte*** _NSGetEnviron();

    private readonly int pid;
    private readonly AnonymousPipeServerStream errors;
    private bool reaped;

    private Child(int pid, AnonymousPipeServerStream errors)
    {
        this.pid = pid;
        this.errors = errors;
    }

    /// <summary>
    /// Starts <paramref name="path"/> with <paramref name="arguments"/>. It runs with exactly
    /// <paramref name="environment"/>, or with this process's environment as it is now when none is given. A program
    /// that could not be started throws an <see cref="IOException"/> that says why.
    /// </summary>
    internal static Child Spawn(string path, IReadOnlyList<string> arguments, IReadOnlyList<(string Name, string Value)>? environment)
    {
        var argv = new List<string>(arguments.Count + 1) { path };
        argv.AddRange(arguments);
        var envp = environment?.Select(entry => $"{entry.Name}={entry.Value}").ToList();
        // Neither end of the pipe goes to any other program this process starts: both close on exec, and the program
        // gets the writing end as its standard error alone. (Made through the framework: `fcntl` takes its flag as a
        // variadic argument, which a P/Invoke cannot pass on Apple silicon.)
        var errors = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
        var writing = (int)errors.ClientSafePipeHandle.DangerousGetHandle();
        nint actions = 0;
        posix_spawn_file_actions_init(&actions);
        // The program starts with no signal blocked and with SIGPIPE at its default, as Rust's standard library starts
        // one: Node ignores SIGPIPE, an ignored signal stays ignored across exec, and a pool thread's mask would follow.
        const short SetSignalDefaults = 0x04, SetSignalMask = 0x08;
        const int Sigpipe = 13;
        nint attributes = 0;
        posix_spawnattr_init(&attributes);
        uint unblocked = 0, defaults = 1u << (Sigpipe - 1);
        posix_spawnattr_setsigmask(&attributes, &unblocked);
        posix_spawnattr_setsigdefault(&attributes, &defaults);
        posix_spawnattr_setflags(&attributes, SetSignalDefaults | SetSignalMask);
        var program = Utf8(path);
        var nothing = Utf8("/dev/null");
        var argumentStrings = Strings(argv);
        var environmentStrings = envp is null ? null : Strings(envp);
        try
        {
            fixed (byte* device = nothing)
            {
                posix_spawn_file_actions_addopen(&actions, 0, device, ReadOnly, 0);
                posix_spawn_file_actions_addopen(&actions, 1, device, WriteOnly, 0);
            }

            posix_spawn_file_actions_adddup2(&actions, writing, 2);
            int child;
            int error;
            fixed (byte* file = program)
            {
                error = posix_spawn(&child, file, &actions, (nint)(&attributes), argumentStrings, environmentStrings is null ? *_NSGetEnviron() : environmentStrings);
            }

            errors.DisposeLocalCopyOfClientHandle();
            if (error != 0)
            {
                errors.Dispose();
                throw Failed(error);
            }

            return new Child(child, errors);
        }
        finally
        {
            posix_spawn_file_actions_destroy(&actions);
            posix_spawnattr_destroy(&attributes);
            Free(argumentStrings);
            if (environmentStrings is not null) Free(environmentStrings);
        }
    }

    /// <summary>An error of the system's, said as Rust's standard library says it: the driver's messages carry it.</summary>
    private static IOException Failed(int error) => new($"{Marshal.GetPInvokeErrorMessage(error)} (os error {error})");

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text + "\0");

    /// <summary>A null-terminated array of C strings, freed with <see cref="Free"/>.</summary>
    private static byte** Strings(List<string> values)
    {
        var array = (byte**)NativeMemory.Alloc((nuint)(values.Count + 1), (nuint)sizeof(byte*));
        for (var index = 0; index < values.Count; index++)
        {
            var bytes = Utf8(values[index]);
            var copy = (byte*)NativeMemory.Alloc((nuint)bytes.Length);
            bytes.CopyTo(new Span<byte>(copy, bytes.Length));
            array[index] = copy;
        }

        array[values.Count] = null;
        return array;
    }

    private static void Free(byte** strings)
    {
        for (var at = strings; *at != null; at++) NativeMemory.Free(*at);
        NativeMemory.Free(strings);
    }

    /// <summary>
    /// Whether the program has exited, without waiting; <paramref name="succeeded"/> says whether it exited with
    /// status 0. A wait that fails throws an <see cref="IOException"/>.
    /// </summary>
    internal bool TryWait(out bool succeeded)
    {
        succeeded = false;
        int status;
        var waited = waitpid(pid, &status, NoHang);
        if (waited < 0) throw Failed(Marshal.GetLastPInvokeError());
        if (waited == 0) return false;
        reaped = true;
        succeeded = Succeeded(status);
        return true;
    }

    /// <summary>Waits for the program to exit; answers whether it exited with status 0.</summary>
    internal bool Wait()
    {
        if (reaped) return false;
        int status;
        while (waitpid(pid, &status, 0) < 0)
        {
            if (Marshal.GetLastPInvokeError() != Interrupted) return false;
        }

        reaped = true;
        return Succeeded(status);
    }

    /// <summary>Exited, not signalled, with status 0.</summary>
    private static bool Succeeded(int status) => (status & 0x7f) == 0 && ((status >> 8) & 0xff) == 0;

    /// <summary>Ends the program at once, and waits for it to be gone.</summary>
    internal void KillAndWait()
    {
        if (reaped) return;
        kill(pid, Kill);
        Wait();
    }

    /// <summary>Everything the program wrote to its standard error, read to its end.</summary>
    internal byte[] ReadErrors()
    {
        var all = new MemoryStream();
        try
        {
            errors.CopyTo(all);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            // What was read before the pipe broke is what there is.
        }

        return all.ToArray();
    }

    /// <summary>What the program wrote to its standard error, trimmed; nothing when it is not valid UTF-8.</summary>
    internal string ErrorText()
    {
        try
        {
            return new UTF8Encoding(false, true).GetString(ReadErrors()).Trim();
        }
        catch (ArgumentException)
        {
            return "";
        }
    }

    /// <summary>Closes the pipe. A program still running is left to run, and is collected by the system once this process ends.</summary>
    public void Dispose() => errors.Dispose();
}
