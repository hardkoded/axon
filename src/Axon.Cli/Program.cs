using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Axon.Cli;

/// <summary>
/// The command line tool: the driver's read side for a shell. A command prints its answer to standard output and
/// exits 0; a failure prints <c>axon: CODE: message</c> to standard error and exits 1; a command line it cannot read exits 2.
/// </summary>
internal static partial class Program
{
    private const string Usage = """
        axon: read the windows and accessibility tree of macOS apps

        Usage:
          axon status                    Whether this process may read other apps
          axon apps                      Running apps that have windows
          axon windows <app>             The windows of an app
          axon snapshot <app> [options]  The accessibility tree of one window

        <app> is a process id or an app's name, whole or in part ("Safari", "safari", "saf").

        Snapshot options:
          --window <id>    The window to read, by an id from `axon windows`. Default: the focused window
          --interactive    Only the controls a user can act on, and what contains them
          --offscreen      Also the items of long lists that are scrolled out of view
          --depth <n>      How many levels to read. Default: 64
          --timeout <ms>   When to stop and print what was read. Default: 30000
          --bounds         Add each node's place on screen to the text: @x,y widthxheight

        Every command:
          --json           Print JSON, not text
          -h, --help       This text
          --version        The version

        The app that runs axon (your terminal or agent) needs Accessibility permission:
        System Settings > Privacy & Security > Accessibility.
        """;

    [LibraryImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static partial byte CGPreflightScreenCaptureAccess();

    private static int Main(string[] args)
    {
        var output = new StringBuilder();
        try
        {
            Ax.Init();
            var pool = ObjC.objc_autoreleasePoolPush();
            try
            {
                Run(new Arguments(args), output);
            }
            finally
            {
                ObjC.objc_autoreleasePoolPop(pool);
            }
        }
        catch (UsageError error)
        {
            Console.Error.WriteLine($"axon: {error.Message}\nRun `axon --help` for the commands.");
            return 2;
        }
        catch (Failure failure)
        {
            var hint = failure.Code == Codes.PermDenied
                ? "\nGrant Accessibility to the app that runs axon (your terminal or agent) in System Settings > Privacy & Security > Accessibility, then run it again."
                : "";
            Console.Error.WriteLine($"axon: {failure.Code}: {failure.Message}{hint}");
            return 1;
        }

        catch (Exception error)
        {
            Console.Error.WriteLine($"axon: {Codes.Internal}: {error.GetType().Name}: {error.Message}");
            return 1;
        }

        try
        {
            using var stdout = Console.OpenStandardOutput();
            stdout.Write(Encoding.UTF8.GetBytes(output.ToString()));
        }
        catch (IOException)
        {
            // The reader closed the pipe (`axon snapshot app | head`): it has what it wanted.
        }

        return 0;
    }

    private static void Run(Arguments arguments, StringBuilder output)
    {
        if (arguments.Flag("--version"))
        {
            output.Append(typeof(Program).Assembly.GetName().Version!.ToString(3)).Append('\n');
            return;
        }

        if (arguments.Flag("--help") || arguments.Flag("-h") || arguments.Command == "help")
        {
            output.Append(Usage).Append('\n');
            return;
        }

        if (arguments.Command is null) throw new UsageError("no command given");
        var json = arguments.Flag("--json");
        switch (arguments.Command)
        {
            case "status":
                arguments.Done(0);
                Status(json, output);
                break;
            case "apps":
                arguments.Done(0);
                ListApps(json, output);
                break;
            case "windows":
                arguments.Done(1);
                ListWindows(Apps.Resolve(arguments.Operand(0, "an app")), json, output);
                break;
            case "snapshot":
                TakeSnapshot(arguments, json, output);
                break;
            default:
                throw new UsageError($"\"{arguments.Command}\" is not a command");
        }
    }

    private static void Status(bool json, StringBuilder output)
    {
        var (accessibility, recording) = (Ax.Trusted, CGPreflightScreenCaptureAccess() != 0);
        if (json)
        {
            Json(output, writer =>
            {
                writer.WriteStartObject();
                writer.WriteBoolean("accessibility"u8, accessibility);
                writer.WriteBoolean("screenRecording"u8, recording);
                writer.WriteEndObject();
            });
            return;
        }

        output.Append("accessibility: ").Append(accessibility ? "granted" : "not granted (needed to read apps)").Append('\n');
        output.Append("screen recording: ").Append(recording ? "granted" : "not granted (only needed for the titles of windows an app hides from accessibility)").Append('\n');
    }

    private static void ListApps(bool json, StringBuilder output)
    {
        var apps = Apps.List();
        if (json)
        {
            Json(output, writer =>
            {
                writer.WriteStartArray();
                foreach (var app in apps)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("pid"u8, app.Pid);
                    writer.WriteString("name"u8, app.Name);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            });
            return;
        }

        foreach (var app in apps) output.Append(CultureInfo.InvariantCulture, $"{app.Pid}\t{app.Name}\n");
    }

    private static void ListWindows(int pid, bool json, StringBuilder output)
    {
        var windows = Windows.List(pid);
        if (json)
        {
            Json(output, writer =>
            {
                writer.WriteStartArray();
                foreach (var window in windows) window.Write(writer);
                writer.WriteEndArray();
            });
            return;
        }

        foreach (var window in windows)
        {
            output.Append(window.Id).Append('\t').Append(window.Title is { } title ? Outline.Quote(title) : "(untitled)");
            var marks = new List<string>();
            if (window.IsFocused) marks.Add("focused");
            if (window.IsMain) marks.Add("main");
            if (window.Minimized) marks.Add("minimized");
            if (!window.Visible) marks.Add("not on screen");
            if (!window.Accessible) marks.Add("not readable");
            if (window.System) marks.Add("system");
            if (marks.Count > 0) output.Append("\t[").AppendJoin(", ", marks).Append(']');
            if (window.Bounds is { } box) output.Append(CultureInfo.InvariantCulture, $"\t@{Math.Round(box.X)},{Math.Round(box.Y)} {Math.Round(box.Width)}x{Math.Round(box.Height)}");
            output.Append('\n');
        }
    }

    private static void TakeSnapshot(Arguments arguments, bool json, StringBuilder output)
    {
        var asked = Stopwatch.GetTimestamp();
        var window = arguments.Option("--window");
        var depth = arguments.Number("--depth", 64);
        var timeout = arguments.Number("--timeout", 30000);
        var interactive = arguments.Flag("--interactive");
        var offscreen = arguments.Flag("--offscreen");
        var bounds = arguments.Flag("--bounds");
        arguments.Done(1);
        var pid = Apps.Resolve(arguments.Operand(0, "an app"));
        window ??= Front(pid);
        var request = new SnapshotRequest(pid, depth, interactive, offscreen, Deadline.After(asked, timeout));
        var snapshot = Snapshot.Take(request, Module.WindowId(window));
        if (json) Json(output, snapshot.Write);
        else output.Append(Outline.Of(snapshot, bounds));
    }

    /// <summary>The window a snapshot reads when none is named: the focused one, else the main one, else the first that can be read.</summary>
    private static string Front(int pid)
    {
        var windows = Windows.List(pid).FindAll(window => window.Accessible);
        var front = windows.Find(window => window.IsFocused) ?? windows.Find(window => window.IsMain) ?? windows.FirstOrDefault();
        return front?.Id ?? throw Failure.Refused(
            Codes.WindowNotFound,
            "the app has no window that can be read; apps list none while the Mac is locked or another app is full screen in front of them");
    }

    private static void Json(StringBuilder output, Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { SkipValidation = true })) write(writer);
        output.Append(Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length)).Append('\n');
    }
}

/// <summary>A command line the tool cannot read.</summary>
internal sealed class UsageError(string message) : Exception(message);

/// <summary>The command line: a command, its operands, and options that may stand anywhere.</summary>
internal sealed class Arguments
{
    private static readonly string[] Valued = ["--window", "--depth", "--timeout"];
    private static readonly string[] Flags = ["--json", "--interactive", "--offscreen", "--bounds", "--help", "-h", "--version"];

    private readonly List<string> operands = [];
    private readonly Dictionary<string, string> options = [];
    private readonly HashSet<string> flags = [];

    public Arguments(string[] args)
    {
        for (var index = 0; index < args.Length; index++)
        {
            var arg = args[index];
            if (Array.IndexOf(Flags, arg) >= 0) flags.Add(arg);
            else if (Array.IndexOf(Valued, arg) >= 0)
            {
                if (index + 1 >= args.Length) throw new UsageError($"{arg} needs a value");
                options[arg] = args[++index];
            }
            else if (arg.StartsWith('-') && arg.Length > 1) throw new UsageError($"\"{arg}\" is not an option");
            else if (Command is null) Command = arg;
            else operands.Add(arg);
        }
    }

    public string? Command { get; }

    public bool Flag(string name) => flags.Contains(name);

    public string? Option(string name) => options.GetValueOrDefault(name);

    public int Number(string name, int fallback)
    {
        if (Option(name) is not { } text) return fallback;
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : throw new UsageError($"{name} needs a whole number, not \"{text}\"");
    }

    public string Operand(int index, string what) => index < operands.Count ? operands[index] : throw new UsageError($"{Command} needs {what}");

    /// <summary>Refuses operands past the <paramref name="most"/> a command takes.</summary>
    public void Done(int most)
    {
        if (operands.Count > most) throw new UsageError($"{Command} does not take \"{operands[most]}\"");
    }
}
