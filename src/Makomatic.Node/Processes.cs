using System.Runtime.InteropServices;
using System.Text;

namespace Makomatic.Internal;

/// <summary>
/// Processes: whether one runs, when it started (which tells it from a later process the OS gives the same id), and
/// whether its environment carries a launch token. macOS hides the environment of its own apps and of builds signed
/// with the <c>restrict</c> flag: that answers <c>null</c>, no evidence either way. Their arguments stay readable.
/// </summary>
internal static unsafe partial class Processes
{
    /// <summary><c>PROC_PIDTBSDINFO</c>.</summary>
    private const int BsdInfoFlavor = 3;

    /// <summary>The size of <c>struct proc_bsdinfo</c>, and where the fields read here are in it.</summary>
    private const int BsdInfoSize = 136, ParentOffset = 16, RealUserOffset = 28, SavedUserOffset = 36, StartSecondsOffset = 120, StartMicrosOffset = 128;

    /// <summary><c>CTL_KERN</c> and <c>KERN_PROCARGS2</c>.</summary>
    private const int Kernel = 1, ProcessArguments = 49;

    [LibraryImport("/usr/lib/libproc.dylib")] private static partial int proc_pidinfo(int pid, int flavor, ulong argument, void* buffer, int size);
    [LibraryImport("/usr/lib/libproc.dylib")] private static partial int proc_listallpids(void* buffer, int size);
    [LibraryImport("libc")] private static partial int sysctl(int* name, uint length, void* old, nuint* oldLength, void* @new, nuint newLength);
    [LibraryImport("libc")] private static partial uint getuid();
    [LibraryImport("libc")] private static partial uint geteuid();

    /// <summary>What a process's BSD info says of it.</summary>
    private readonly record struct BsdInfo(int Parent, uint RealUser, uint SavedUser, ulong StartSeconds, ulong StartMicros);

    /// <summary>Whether a process with this id exists, this user's or another's.</summary>
    internal static bool Alive(int pid) => Windows.Alive(pid);

    /// <summary>A process's BSD info; <c>null</c> when it is not running.</summary>
    private static BsdInfo? Info(int pid)
    {
        if (pid <= 0) return null;
        var info = stackalloc byte[BsdInfoSize];
        new Span<byte>(info, BsdInfoSize).Clear();
        if (proc_pidinfo(pid, BsdInfoFlavor, 0, info, BsdInfoSize) != BsdInfoSize) return null;
        return new BsdInfo(
            (int)*(uint*)(info + ParentOffset),
            *(uint*)(info + RealUserOffset),
            *(uint*)(info + SavedUserOffset),
            *(ulong*)(info + StartSecondsOffset),
            *(ulong*)(info + StartMicrosOffset));
    }

    /// <summary>When a process started, in microseconds since the epoch; <c>null</c> when it is not running.</summary>
    internal static ulong? Started(int pid) => Info(pid) is { } info ? (info.StartSeconds * 1_000_000) + info.StartMicros : null;

    /// <summary>
    /// A process's arguments (after the executable path) and its environment; the environment is <c>null</c> when
    /// macOS hides it, and the whole answer <c>null</c> when the process cannot be read.
    /// </summary>
    private static (List<string> Arguments, List<string>? Environment)? ProcArgs(int pid)
    {
        var name = stackalloc int[3] { Kernel, ProcessArguments, pid };
        nuint size = 0;
        if (sysctl(name, 3, null, &size, null, 0) != 0 || size < 4) return null;
        var buffer = new byte[size];
        fixed (byte* bytes = buffer)
        {
            if (sysctl(name, 3, bytes, &size, null, 0) != 0) return null;
        }

        return ParseProcArgs(buffer.AsSpan(0, (int)Math.Min(size, (nuint)buffer.Length)));
    }

    /// <summary>
    /// Reads a <c>KERN_PROCARGS2</c> buffer: <c>argc</c>, the executable path, the NUL padding after it, exactly
    /// <c>argc</c> argument strings (an empty argument included), then the environment up to the first empty string.
    /// </summary>
    private static (List<string> Arguments, List<string>? Environment)? ParseProcArgs(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < 4) return null;
        var argc = Math.Max(MemoryMarshal.Read<int>(buffer), 0);
        var at = 4;
        // The executable path, then its padding.
        var end = buffer[at..].IndexOf((byte)0);
        if (end < 0) return null;
        at += end;
        while (at < buffer.Length && buffer[at] == 0) at++;
        var arguments = new List<string>(Math.Min(argc, 64));
        for (var index = 0; index < argc; index++)
        {
            if (Next(buffer, ref at) is not { } argument) return null;
            // argv[0] names the program again.
            if (index > 0) arguments.Add(argument);
        }

        var environment = new List<string>();
        while (Next(buffer, ref at) is { Length: > 0 } entry) environment.Add(entry);
        // A restricted process shows its arguments alone: no variable a real environment always has.
        // The launch token is in it, or a variable a real environment always has: a helper the app started with a
        // pared-down environment that kept the token still shows it.
        var token = $"{Launch.TokenVariable}=";
        var shown = environment.Exists(entry =>
            entry.StartsWith("HOME=", StringComparison.Ordinal)
            || entry.StartsWith("PATH=", StringComparison.Ordinal)
            || entry.StartsWith("USER=", StringComparison.Ordinal)
            || entry.StartsWith(token, StringComparison.Ordinal));
        return (arguments, shown ? environment : null);
    }

    /// <summary>The next NUL-ended string of a buffer; <c>null</c> at its end.</summary>
    private static string? Next(ReadOnlySpan<byte> buffer, ref int at)
    {
        if (at >= buffer.Length) return null;
        var rest = buffer[at..];
        var length = rest.IndexOf((byte)0);
        if (length < 0) length = rest.Length;
        at += length + 1;
        return Encoding.UTF8.GetString(rest[..length]);
    }

    /// <summary>A process's environment, <c>null</c> when it cannot be read.</summary>
    private static List<string>? Environment(int pid) => ProcArgs(pid)?.Environment;

    /// <summary>
    /// Whether a process carries a launch token of the engine's, from any run or worker, in its environment or its
    /// arguments; <c>null</c> when the process cannot be read. Such a copy is a run's own, which that run's end or a
    /// later sweep quits.
    /// </summary>
    internal static bool? LaunchedByEngine(int pid) => ProcArgs(pid) is { } read ? NamesLaunch(read.Arguments, read.Environment) : null;

    /// <summary>Whether arguments or an environment hold a launch token.</summary>
    private static bool NamesLaunch(List<string> arguments, List<string>? environment)
    {
        var variable = $"{Launch.TokenVariable}=";
        var argument = Launch.TokenArgument("");
        return arguments.Exists(entry => entry.StartsWith(argument, StringComparison.Ordinal))
            || (environment is not null && environment.Exists(entry => entry.StartsWith(variable, StringComparison.Ordinal)));
    }

    /// <summary>Whether one of a process's arguments is <paramref name="argument"/>, whole.</summary>
    internal static bool HoldsArgument(int pid, string argument) => ProcArgs(pid) is { } read && read.Arguments.Contains(argument);

    /// <summary>Whether a process's environment holds <paramref name="marker"/> (<c>NAME=value</c>); <c>null</c> when it cannot be read.</summary>
    internal static bool? Carries(int pid, string marker) => Environment(pid) is { } entries ? entries.Contains(marker) : null;

    /// <summary>
    /// Every process the worker may signal that carries the launch <paramref name="token"/>, in its environment or,
    /// where macOS hides that, in its arguments, and every live process those started that it may signal; <c>null</c>
    /// when the processes cannot be listed. A helper the app starts keeps its environment, but macOS hides that of its
    /// own tools (<c>/bin/sh</c>), and only the launch itself has the argument: its parent is what shows it is the app's.
    /// </summary>
    internal static List<int>? Carrying(string token)
    {
        var count = proc_listallpids(null, 0);
        if (count <= 0) return null;
        var pids = new int[count + 64];
        int filled;
        fixed (int* buffer = pids) filled = proc_listallpids(buffer, pids.Length * sizeof(int));
        if (filled <= 0) return null;
        var own = System.Environment.ProcessId;
        var marker = Launch.TokenMarker(token);
        var argument = Launch.TokenArgument(token);
        var (realUser, effectiveUser) = (getuid(), geteuid());
        var infos = new List<(int Pid, BsdInfo Info)>(filled);
        foreach (var pid in pids.AsSpan(0, Math.Min(filled, pids.Length)))
        {
            if (Info(pid) is { } info) infos.Add((pid, info));
        }

        var found = new List<int>();
        var parents = new List<(int Pid, int Parent)>(infos.Count);
        var killable = new HashSet<int>();
        foreach (var (pid, info) in infos)
        {
            if (pid > 0 && pid != own && (Carries(pid, marker) ?? HoldsArgument(pid, argument))) found.Add(pid);
            parents.Add((pid, info.Parent));
            if (Signallable(realUser, effectiveUser, info.RealUser, info.SavedUser)) killable.Add(pid);
        }

        return Only(WithDescendants(found, parents, own), killable);
    }

    /// <summary>
    /// The processes of <paramref name="tree"/> this worker may signal. The walk goes through every process, so a
    /// helper of this user that another user's process started is still found; only the kill leaves out the processes
    /// of another user (one <c>sudo</c> started), since a kill of one fails with EPERM and the quit would wait for a
    /// process that never exits.
    /// </summary>
    private static List<int> Only(List<int> tree, HashSet<int> killable)
    {
        tree.RemoveAll(pid => !killable.Contains(pid));
        return tree;
    }

    /// <summary>
    /// Whether a process of this real and effective uid may signal one of the target's real and saved uid, as macOS
    /// decides it: root may signal any process, another uid one whose real or saved uid is its real or effective uid.
    /// </summary>
    private static bool Signallable(uint realUser, uint effectiveUser, uint targetRealUser, uint targetSavedUser) =>
        effectiveUser == 0
        || realUser == targetRealUser || realUser == targetSavedUser
        || effectiveUser == targetRealUser || effectiveUser == targetSavedUser;

    /// <summary><paramref name="found"/> with every process whose parent is in it, transitively, from <c>(pid, parent)</c> pairs; never <paramref name="own"/>.</summary>
    private static List<int> WithDescendants(List<int> found, List<(int Pid, int Parent)> parents, int own)
    {
        var members = new HashSet<int>(found);
        while (true)
        {
            var before = found.Count;
            foreach (var (pid, parent) in parents)
            {
                if (pid > 0 && pid != own && members.Contains(parent) && members.Add(pid)) found.Add(pid);
            }

            if (found.Count == before) return found;
        }
    }
}
