using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Makomatic.Cli;

/// <summary>
/// The command line tool: the driver's read side for a shell. A command prints its answer to standard output and
/// exits 0; a failure prints <c>makomatic: CODE: message</c> to standard error and exits 1; a command line it cannot read exits 2.
/// </summary>
internal static partial class Program
{
    private const string Usage = """
        makomatic: read and operate macOS apps through the accessibility API

        Read:
          makomatic status                        Whether this process may read and operate other apps
          makomatic apps                          Running apps that have windows
          makomatic windows <app>                 The windows of an app
          makomatic snapshot <app> [options]      The accessibility tree of one window
          makomatic menu <app>                    The app's menu bar, with every submenu
          makomatic screenshot <app> <file.png>   A picture of one window

        Operate:
          makomatic click <app> <target>          Click an element (--right; --double uses the real pointer)
          makomatic type <app> <text>             Type text where the keyboard is; --into <target> types into an element
          makomatic set <app> <target> <value>    Set the value of a field, slider or stepper
          makomatic clear <app> <target>          Empty a text field
          makomatic check <app> <target>          Turn a checkbox, switch or radio button on (uncheck turns it off)
          makomatic select <app> <target> <opt>   Choose an option of a pop-up, a list row or a tab by its label
          makomatic focus <app> <target>          Give an element the keyboard
          makomatic scroll <app> <target>         Scroll an element (--direction up|down|left|right, --pages <n>)
          makomatic press <app> <combo>           Press a key or shortcut: return, tab, cmd+a, shift+cmd+z
          makomatic menu <app> "File > Save"      Choose a menu item by its path, in any letter case
          makomatic activate <app>                Bring the app's window to the front

        <app> is a process id or an app's name, whole or in part ("Safari", "safari", "saf").

        <target> names an element the way `makomatic snapshot` prints it:
          #save-button        its identifier
          button "Save"       its role and its name
          "Save"  or  Save    its name, description or placeholder, in any letter case
          textfield           its role alone, when nothing is named so
        When several elements match, the command says so: add --nth <n> (counted from 1) or be more specific.
        Put -- before a text or value that starts with a dash: makomatic type Notes -- -5

        Options:
          --window <id>    The window to use, by an id from `makomatic windows`. Default: the focused window
          --timeout <ms>   When to give up. Default: 30000
          --interactive    snapshot: only the controls a user can act on, and what contains them
          --offscreen      Also the items of long lists that are scrolled out of view
          --depth <n>      snapshot: how many levels to read. Default: 64
          --bounds         snapshot: add each node's place on screen: @x,y widthxheight
          --json           Print JSON, not text (status, apps, windows, snapshot, menu)
          -h, --help       This text
          --version        The version

        An app that makomatic operates stays in the background: the pointer and the app in front are left alone,
        except by activate and click --double.
        The app that runs makomatic (your terminal or agent) needs Accessibility permission, and Screen Recording
        for screenshots: System Settings > Privacy & Security.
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
            Console.Error.WriteLine($"makomatic: {error.Message}\nRun `makomatic --help` for the commands.");
            return 2;
        }
        catch (Failure failure)
        {
            var hint = failure.Code == Codes.PermDenied
                ? "\nGrant Accessibility to the app that runs makomatic (your terminal or agent) in System Settings > Privacy & Security > Accessibility, then run it again."
                : "";
            // Input that may have reached the app must not be sent again blind.
            var sent = failure.Delivered ? "\nThe input may have reached the app: read its state before you try again." : "";
            Console.Error.WriteLine($"makomatic: {failure.Code}: {failure.Message}{sent}{hint}");
            return 1;
        }

        catch (Exception error)
        {
            Console.Error.WriteLine($"makomatic: {Codes.Internal}: {error.GetType().Name}: {error.Message}");
            return 1;
        }

        try
        {
            using var stdout = Console.OpenStandardOutput();
            stdout.Write(Encoding.UTF8.GetBytes(output.ToString()));
        }
        catch (IOException)
        {
            // The reader closed the pipe (`makomatic snapshot app | head`): it has what it wanted.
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
                arguments.Takes(0, "--json");
                Status(json, output);
                break;
            case "apps":
                arguments.Takes(0, "--json");
                ListApps(json, output);
                break;
            case "windows":
                arguments.Takes(1, "--json");
                ListWindows(Apps.Resolve(arguments.Operand(0, "an app")), json, output);
                break;
            case "snapshot":
                arguments.Takes(1, "--json", "--window", "--interactive", "--offscreen", "--depth", "--timeout", "--bounds");
                TakeSnapshot(arguments, json, output);
                break;
            default:
                if (!Operate(arguments, output)) throw new UsageError($"\"{arguments.Command}\" is not a command");
                break;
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

        output.Append("accessibility: ").Append(accessibility ? "granted" : "not granted (needed to read and operate apps)").Append('\n');
        output.Append("screen recording: ").Append(recording ? "granted" : "not granted (needed for screenshots, and for the titles of windows an app hides from accessibility)").Append('\n');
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
        var pid = Apps.Resolve(arguments.Operand(0, "an app"));
        window ??= Front(pid);
        var request = new SnapshotRequest(pid, depth, interactive, offscreen, Deadline.After(asked, timeout));
        var snapshot = Snapshot.Take(request, Windows.ParseId(window));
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
    private static readonly string[] Valued = ["--window", "--depth", "--timeout", "--nth", "--into", "--direction", "--pages"];
    private static readonly string[] Flags = ["--json", "--interactive", "--offscreen", "--bounds", "--right", "--double", "--help", "-h", "--version"];

    private readonly List<string> operands = [];
    private readonly Dictionary<string, string> options = [];
    private readonly HashSet<string> flags = [];

    public Arguments(string[] args)
    {
        var literal = false;
        for (var index = 0; index < args.Length; index++)
        {
            var arg = args[index];
            // After a lone --, every word is an operand, so a text may start with a dash.
            if (literal) operands.Add(arg);
            else if (arg == "--" && Command is not null) literal = true;
            else if (Array.IndexOf(Flags, arg) >= 0) flags.Add(arg);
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

    /// <summary>How many operands follow the command.</summary>
    public int Operands => operands.Count;

    public bool Flag(string name) => flags.Contains(name);

    public string? Option(string name) => options.GetValueOrDefault(name);

    public int Number(string name, int fallback)
    {
        if (Option(name) is not { } text) return fallback;
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : throw new UsageError($"{name} needs a whole number, not \"{text}\"");
    }

    public double Decimal(string name, double fallback)
    {
        if (Option(name) is not { } text) return fallback;
        return double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
            ? number
            : throw new UsageError($"{name} needs a number, not \"{text}\"");
    }

    public string Operand(int index, string what) => index < operands.Count ? operands[index] : throw new UsageError($"{Command} needs {what}");

    /// <summary>Refuses operands past the <paramref name="most"/> a command takes, and options it has no use for.</summary>
    public void Takes(int most, params string[] allowed)
    {
        if (operands.Count > most) throw new UsageError($"{Command} does not take \"{operands[most]}\"");
        foreach (var given in options.Keys.Concat(flags))
        {
            if (Array.IndexOf(allowed, given) < 0) throw new UsageError($"{Command} takes no {given}");
        }
    }
}
