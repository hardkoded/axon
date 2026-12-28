using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Makomatic.Internal;

/// <summary>What <see cref="Launch.Start"/> was asked to start.</summary>
/// <param name="Path">A <c>.app</c> bundle path, launched as it is.</param>
/// <param name="BundleId">A bundle id or an app name, looked up among the installed apps.</param>
/// <param name="Arguments">The arguments the app is started with.</param>
/// <param name="Environment">The whole environment <c>open</c> runs with, which the app inherits.</param>
/// <param name="Token">Marks the process the launch starts.</param>
/// <param name="Activate">Whether the app comes to the front.</param>
/// <param name="Deadline">
/// The whole launch's budget, counted from when the caller asked: the lookup and the signature check before
/// <c>open</c>, <c>open</c> itself, then the search for the process it started.
/// </param>
/// <param name="ClaimMs">
/// How long the search for the process may take once <c>open</c> has exited, within the budget: a slow <c>open</c> (a
/// cold start, Gatekeeper checking a new build) does not eat into it.
/// </param>
/// <param name="InputId">Names the launch, so <see cref="Runs.Cancel"/> can stop it before <c>open</c> runs.</param>
internal sealed record LaunchRequest(
    string? Path,
    string? BundleId,
    IReadOnlyList<string> Arguments,
    IReadOnlyList<(string Name, string Value)> Environment,
    string Token,
    bool Activate,
    Deadline Deadline,
    double ClaimMs,
    uint? InputId);

/// <summary>The process a launch started.</summary>
/// <param name="Pid">The process.</param>
/// <param name="App">The app's name.</param>
/// <param name="BundleId">The app's bundle id.</param>
/// <param name="Started">
/// When the process started, in microseconds since the epoch, read as it was claimed: it tells the process from a
/// later one the OS gives the same id.
/// </param>
/// <param name="RunningBefore">
/// The copies of the app that ran before the launch. An app that runs one copy at a time hands the launch to one of
/// them and exits, which the caller can then say.
/// </param>
internal sealed record Launched(int Pid, string App, string? BundleId, double? Started, List<int> RunningBefore)
{
    public void Write(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteNumber("pid"u8, Pid);
        writer.WriteString("app"u8, App);
        if (BundleId is not null) writer.WriteString("bundle_id"u8, BundleId);
        if (Started is { } started) writer.WriteNumber("started"u8, started);
        writer.WriteStartArray("running_before"u8);
        foreach (var pid in RunningBefore) writer.WriteNumberValue(pid);
        writer.WriteEndArray();
        writer.WriteEndObject();
    }
}

/// <summary>A copy of an app that runs now, which a session may attach to.</summary>
/// <param name="Pid">The process.</param>
/// <param name="App">The app's name.</param>
/// <param name="BundleId">The app's bundle id.</param>
/// <param name="Started">
/// When the process started, in microseconds since the epoch: it tells the process from a later one the OS gives the
/// same id.
/// </param>
/// <param name="Active">The app is the active one, in front of every other.</param>
internal sealed record RunningCopy(int Pid, string App, string BundleId, double? Started, bool Active)
{
    public void Write(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteNumber("pid"u8, Pid);
        writer.WriteString("app"u8, App);
        writer.WriteString("bundle_id"u8, BundleId);
        if (Started is { } started) writer.WriteNumber("started"u8, started);
        writer.WriteBoolean("active"u8, Active);
        writer.WriteEndObject();
    }
}

/// <summary>What <see cref="Launch.Reopen"/> came to.</summary>
/// <param name="Sent">Whether the reopen event was sent: not when the app had a window already.</param>
/// <param name="Window">Whether the app shows a window now, within the time the call had.</param>
internal readonly record struct Reopened(bool Sent, bool Window)
{
    public void Write(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteBoolean("sent"u8, Sent);
        writer.WriteBoolean("window"u8, Window);
        writer.WriteEndObject();
    }
}

/// <summary>
/// Launching an app: always a new instance, through LaunchServices (<c>open -n</c>). The app gets launchd's
/// environment plus the variables the caller names, and never this process's environment, so the run's secrets stay
/// behind. Everything here that talks to AppKit autoreleases, so it runs inside an autorelease pool.
/// </summary>
internal static unsafe partial class Launch
{
    /// <summary>The variable that carries a launch's token into the process it starts.</summary>
    internal const string TokenVariable = "E2E_DESKTOP_LAUNCH";

    /// <summary>How long <see cref="Reopen"/> waits for the window the event opens, at most, in milliseconds.</summary>
    private const double ReopenWindowWaitMs = 3000;

    /// <summary><c>NSApplicationActivationPolicyRegular</c>.</summary>
    private const nint RegularPolicy = 0;

    [LibraryImport("libc")] private static partial byte* getenv(byte* name);
    [LibraryImport("libc")] private static partial byte* realpath(byte* path, byte* resolved);
    [LibraryImport("libc")] private static partial void free(void* memory);

    // The classes below live in AppKit, which nothing else loads.
    private static readonly nint AppKit = NativeLibrary.Load("/System/Library/Frameworks/AppKit.framework/AppKit");
    private static readonly nint Workspace = ObjC.objc_getClass("NSWorkspace");
    private static readonly nint RunningApplication = ObjC.objc_getClass("NSRunningApplication");
    private static readonly nint Url = ObjC.objc_getClass("NSURL");
    private static readonly nint Dictionary = ObjC.objc_getClass("NSDictionary");
    private static readonly nint SharedWorkspace = ObjC.sel_registerName("sharedWorkspace");
    private static readonly nint UrlForApplicationWithBundleIdentifier = ObjC.sel_registerName("URLForApplicationWithBundleIdentifier:");
    private static readonly nint FullPathForApplication = ObjC.sel_registerName("fullPathForApplication:");
    private static readonly nint FileUrlWithPath = ObjC.sel_registerName("fileURLWithPath:");
    private static readonly nint PathSelector = ObjC.sel_registerName("path");
    private static readonly nint DictionaryWithContentsOfFile = ObjC.sel_registerName("dictionaryWithContentsOfFile:");
    private static readonly nint ObjectForKey = ObjC.sel_registerName("objectForKey:");
    private static readonly nint RunningApplicationsWithBundleIdentifier = ObjC.sel_registerName("runningApplicationsWithBundleIdentifier:");
    private static readonly nint RunningApplicationWithProcessIdentifier = ObjC.sel_registerName("runningApplicationWithProcessIdentifier:");
    private static readonly nint IsTerminated = ObjC.sel_registerName("isTerminated");
    private static readonly nint IsActive = ObjC.sel_registerName("isActive");
    private static readonly nint BundleUrl = ObjC.sel_registerName("bundleURL");
    private static readonly nint BundleIdentifier = ObjC.sel_registerName("bundleIdentifier");
    private static readonly nint ProcessIdentifier = ObjC.sel_registerName("processIdentifier");
    private static readonly nint LocalizedName = ObjC.sel_registerName("localizedName");
    private static readonly nint ActivationPolicy = ObjC.sel_registerName("activationPolicy");

    /// <summary>The environment entry of a launch's token.</summary>
    internal static string TokenMarker(string token) => $"{TokenVariable}={token}";

    /// <summary>
    /// The argument that carries a launch's token into an app whose environment macOS hides:
    /// <c>-E2EDesktopLaunch=&lt;token&gt;</c>, one entry, so no app reads the token as a file or a URL to open.
    /// </summary>
    internal static string TokenArgument(string token) => $"-E2EDesktopLaunch={token}";

    /// <summary>Sends a message that takes one string, which is a CoreFoundation string for as long as the call lasts.</summary>
    private static nint Send(nint receiver, nint selector, string argument)
    {
        var text = CF.NewString(argument);
        try
        {
            return ObjC.Send(receiver, selector, text);
        }
        finally
        {
            CF.CFRelease(text);
        }
    }

    /// <summary>An <c>NSString</c> a message answered, or <c>null</c> for <c>nil</c>.</summary>
    private static string? Text(nint text) => text == 0 ? null : CF.ToString(text);

    /// <summary>The app running as <paramref name="pid"/>, or 0.</summary>
    private static nint RunningApp(int pid) => ObjC.Send(RunningApplication, RunningApplicationWithProcessIdentifier, pid);

    /// <summary>The running copies of a bundle id, as <c>NSRunningApplication</c>s.</summary>
    private static List<nint> RunningApps(string bundleId)
    {
        var apps = new List<nint>();
        var array = Send(RunningApplication, RunningApplicationsWithBundleIdentifier, bundleId);
        if (array == 0) return apps;
        var count = CF.CFArrayGetCount(array);
        for (nint index = 0; index < count; index++) apps.Add(CF.CFArrayGetValueAtIndex(array, index));
        return apps;
    }

    private static bool Terminated(nint app) => ObjC.SendBool(app, IsTerminated) != 0;

    private static int Pid(nint app) => ObjC.SendInt(app, ProcessIdentifier);

    /// <summary>A variable of this process's environment as it is now, which Node may have changed since the process started.</summary>
    private static string? EnvironmentVariable(string name)
    {
        fixed (byte* bytes = Encoding.UTF8.GetBytes(name + "\0"))
        {
            var value = getenv(bytes);
            return value == null ? null : Marshal.PtrToStringUTF8((nint)value);
        }
    }

    /// <summary>The folders an app named by its name is looked for in, in order.</summary>
    private static List<string> AppFolders()
    {
        var folders = new List<string> { "/Applications", "/Applications/Utilities", "/System/Applications", "/System/Applications/Utilities" };
        if (EnvironmentVariable("HOME") is { } home) folders.Add($"{home}/Applications");
        return folders;
    }

    /// <summary>
    /// The bundle of an installed app: by bundle id first, then by name in the usual folders, in any case, then by
    /// name through LaunchServices. 0 when there is none.
    /// </summary>
    private static nint Installed(string target)
    {
        var workspace = ObjC.Send(Workspace, SharedWorkspace);
        var url = Send(workspace, UrlForApplicationWithBundleIdentifier, target);
        if (url != 0) return url;
        var trimmed = target;
        while (trimmed.EndsWith(".app", StringComparison.Ordinal)) trimmed = trimmed[..^4];
        var wanted = $"{trimmed}.app".ToLowerInvariant();
        foreach (var folder in AppFolders())
        {
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
                {
                    if (System.IO.Path.GetFileName(entry).ToLowerInvariant() == wanted) return Send(Url, FileUrlWithPath, entry);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A folder that cannot be read holds no app to find.
            }
        }

        // An app LaunchServices knows by name anywhere else, such as a build in a project's directory or a subfolder
        // of Applications. Deprecated for `URLForApplicationWithBundleIdentifier`, which takes no name.
        var path = Text(Send(workspace, FullPathForApplication, target));
        return path is null ? 0 : Send(Url, FileUrlWithPath, path);
    }

    /// <summary>
    /// The bundle a launch or a look for running copies means, and its bundle id: a <c>.app</c> path as it is, else
    /// an installed app by bundle id or name.
    /// </summary>
    private static (string Bundle, string BundleId) Resolve(string? path, string? target)
    {
        nint url;
        if (path is not null)
        {
            var plist = System.IO.Path.Combine(path, "Contents/Info.plist");
            if (!File.Exists(plist) && !Directory.Exists(plist)) throw Failure.Refused(Codes.AppNotFound, $"{path} is not an app bundle");
            url = Send(Url, FileUrlWithPath, path);
        }
        else if (target is not null)
        {
            url = Installed(target);
            if (url == 0) throw Failure.Refused(Codes.AppNotFound, $"no installed app has the name or bundle id \"{target}\"");
        }
        else
        {
            throw Failure.Refused(Codes.InvalidArgs, "a launch needs a bundle path or a bundle id");
        }

        var bundle = (url == 0 ? null : Text(ObjC.Send(url, PathSelector))) ?? throw Failure.Refused(Codes.AppNotFound, "the app has no path on disk");
        var bundleId = BundleIdOf(bundle) ?? throw Failure.Refused(Codes.AppNotFound, $"{bundle} declares no CFBundleIdentifier");
        return (bundle, bundleId);
    }

    /// <summary>A path with its links resolved, or the path itself when it cannot be.</summary>
    private static string Canonical(string path)
    {
        fixed (byte* bytes = Encoding.UTF8.GetBytes(path + "\0"))
        {
            var resolved = realpath(bytes, null);
            if (resolved == null) return path.Length > 1 ? path.TrimEnd('/') : path;
            var text = Marshal.PtrToStringUTF8((nint)resolved)!;
            free(resolved);
            return text;
        }
    }

    /// <summary>The app's name: the one it runs under, else its bundle's file name without the extension.</summary>
    private static string AppName(nint app, string bundle) =>
        (app == 0 ? null : Text(ObjC.Send(app, LocalizedName))) ?? System.IO.Path.GetFileNameWithoutExtension(bundle.TrimEnd('/'));

    /// <summary>
    /// The copies of an app that run now. For a <c>.app</c> path, only copies started from that bundle, so a copy of
    /// another build with the same bundle id is not taken; for a bundle id or a name, every copy of that bundle id. A
    /// copy that is quitting, or whose start time cannot be read, or that quit while it was read, is left out, and so
    /// is a copy an e2e run launched, or one that cannot be told from such a copy.
    /// </summary>
    internal static List<RunningCopy> Running(string? path, string? target)
    {
        var (bundle, bundleId) = Resolve(path, target);
        var wanted = path is null ? null : Canonical(bundle);
        var copies = new List<RunningCopy>();
        foreach (var app in RunningApps(bundleId))
        {
            if (Terminated(app)) continue;
            if (wanted is not null)
            {
                var location = ObjC.Send(app, BundleUrl);
                if ((location == 0 ? null : Text(ObjC.Send(location, PathSelector))) is not { } at) continue;
                if (Canonical(at) != wanted) continue;
            }

            var pid = Pid(app);
            if (Processes.Started(pid) is not { } started) continue;
            // A copy an e2e run launched is that run's, which its end or a later sweep quits; one that cannot be read may be.
            if (Processes.LaunchedByEngine(pid) != false) continue;
            // The copy may have quit between the listing and the read, and its process id gone to another process: the
            // start time is that copy's only while the id still names a live copy of the bundle.
            var now = RunningApp(pid);
            var still = now != 0 && !Terminated(now) && Text(ObjC.Send(now, BundleIdentifier)) == bundleId;
            if (!still) continue;
            copies.Add(new RunningCopy(pid, AppName(app, bundle), bundleId, started, ObjC.SendBool(app, IsActive) != 0));
        }

        return copies;
    }

    /// <summary>The process ids of an app's copies running now.</summary>
    internal static List<int> RunningCopies(string bundleId) => RunningApps(bundleId).ConvertAll(Pid);

    /// <summary>The bundle id of a bundle on disk.</summary>
    private static string? BundleIdOf(string bundle)
    {
        var dictionary = Send(Dictionary, DictionaryWithContentsOfFile, System.IO.Path.Combine(bundle, "Contents/Info.plist"));
        if (dictionary == 0) return null;
        var value = Send(dictionary, ObjectForKey, "CFBundleIdentifier");
        return value != 0 && CF.CFGetTypeID(value) == CF.StringType ? CF.ToString(value) : null;
    }

    /// <summary>Whether macOS hides the environment of the bundle's process from other processes, from its signature (<c>codesign -dvv</c>).</summary>
    private static bool HidesEnvironment(string bundle)
    {
        try
        {
            using var child = Child.Spawn("/usr/bin/codesign", ["-dvv", bundle], []);
            var signature = Encoding.UTF8.GetString(child.ReadErrors());
            child.Wait();
            return HiddenBy(signature);
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether a signature, as <c>codesign -dvv</c> prints it, is one whose process macOS hides the environment of:
    /// Apple's own apps (a platform identifier), Apple's App Store apps (Numbers, Pages, Xcode: signed by Apple Mac OS
    /// Application Signing, with no platform identifier), and builds signed with the <c>restrict</c> flag. Every Mac
    /// App Store app carries that signature, so each gets the token as an argument too, which the claim reads only
    /// when the environment is hidden.
    /// </summary>
    private static bool HiddenBy(string signature)
    {
        foreach (var raw in signature.Split('\n'))
        {
            var line = raw.EndsWith('\r') ? raw[..^1] : raw;
            if (line.StartsWith("Platform identifier=", StringComparison.Ordinal)
                || line == "Authority=Apple Mac OS Application Signing"
                || (line.StartsWith("CodeDirectory ", StringComparison.Ordinal) && line.Contains("restrict", StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    private static string PidList(List<int> pids) => string.Join(',', pids.Select(pid => pid.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>
    /// Starts a new instance of the app with <c>open -n</c>, run with exactly the environment given (LaunchServices
    /// hands the app the environment of the process that asks), and finds the process it started: the new copy whose
    /// environment carries the launch token. An app whose environment macOS hides also gets the token as its last
    /// argument (<c>-E2EDesktopLaunch=&lt;token&gt;</c>, which AppKit ignores), which stays readable. A copy with
    /// neither is never taken: it may be one the user opened meanwhile.
    /// </summary>
    internal static Launched Start(LaunchRequest request)
    {
        using var run = Runs.Start(request.InputId);
        var (bundle, bundleId) = Resolve(request.Path, request.BundleId);
        var before = RunningCopies(bundleId);
        var token = request.Token;

        var arguments = new List<string> { "-n" };
        if (!request.Activate) arguments.Add("-g");
        arguments.Add("--env");
        arguments.Add(TokenMarker(token));
        arguments.Add(bundle);
        arguments.Add("--args");
        arguments.AddRange(request.Arguments);
        if (HidesEnvironment(bundle)) arguments.Add(TokenArgument(token));
        // The lookup and `codesign` above can take a while: an app the caller gave up on is never started.
        if (run.Cancelled || request.Deadline.Expired) throw Failure.Refused(Codes.Timeout, $"the launch of {bundle} was given up before open ran");
        Child child;
        try
        {
            child = Child.Spawn("/usr/bin/open", arguments, request.Environment);
        }
        catch (IOException error)
        {
            throw Failure.Refused(Codes.Internal, $"could not run open: {error.Message}");
        }

        using (child)
        {
            while (true)
            {
                bool exited, succeeded;
                try
                {
                    exited = child.TryWait(out succeeded);
                }
                catch (IOException error)
                {
                    throw Failure.Unconfirmed(Codes.Internal, $"open failed: {error.Message}");
                }

                if (exited && succeeded) break;
                if (exited)
                {
                    // The copies that ran before: an app that always runs, such as Finder, refuses a second copy, and the
                    // caller then says to attach to the one that runs.
                    throw Failure.Refused(Codes.ActionFailed, $"open could not start {bundle}: {child.ErrorText()}")
                        .WithDetails($"{{\"kind\":\"not_started\",\"running_before\":[{PidList(before)}]}}");
                }

                if (request.Deadline.Expired)
                {
                    child.KillAndWait();
                    throw Failure.Unconfirmed(Codes.Timeout, $"opening {bundle} did not finish in time");
                }

                Thread.Sleep(10);
            }
        }

        var marker = TokenMarker(token);
        var claimUntil = Deadline.Earlier(Deadline.In(request.ClaimMs), request.Deadline);
        while (true)
        {
            foreach (var pid in RunningCopies(bundleId))
            {
                if (before.Contains(pid)) continue;
                var ours = Processes.Carries(pid, marker) ?? Processes.HoldsArgument(pid, TokenArgument(token));
                if (ours) return Claimed(pid, bundle, bundleId, before);
            }

            if (claimUntil.Expired) throw Unclaimed(bundle, before);
            Thread.Sleep(50);
        }
    }

    /// <summary>Whether the app lists a window now.</summary>
    private static bool HasWindow(int pid) => Windows.List(pid).Count > 0;

    /// <summary>
    /// Sends a running app that shows no window the reopen event (<c>kAEReopenApplication</c>), as a click on its Dock
    /// icon does, and waits for the window it opens: Finder opens one, and so do most apps that run on with their last
    /// window closed. The event goes through LaunchServices with <c>open -g -b</c>, which leaves the app in the
    /// background and the user's front app in front, and which needs no Automation permission, as an Apple Event this
    /// process sent itself would. LaunchServices takes the app by bundle id, so the event is sent only while
    /// <paramref name="pid"/> is the one copy of its bundle that runs: with two it could reach the other. An app with a
    /// window already gets nothing. A menu bar app may open no window, which is no failure: <see cref="Reopened.Window"/>
    /// says what the app did. A call cancelled through <paramref name="inputId"/>, or past <paramref name="deadline"/>,
    /// before the event goes sends none.
    /// </summary>
    internal static Reopened Reopen(int pid, ulong? started, uint? inputId, Deadline deadline)
    {
        using var run = Runs.Start(inputId);
        // The id may now name a later process the OS gave it: that one, of whatever app, is never sent the event.
        void SameCopy()
        {
            if (started is { } first && Processes.Started(pid) != first)
            {
                throw Failure.Refused(Codes.AppNotFound, $"process {pid} is no longer the copy the session attached to");
            }
        }

        var app = RunningApp(pid);
        if (app == 0 || Terminated(app)) throw Failure.Refused(Codes.AppNotFound, $"no app runs as process {pid}");
        var bundleId = Text(ObjC.Send(app, BundleIdentifier))
            ?? throw Failure.Refused(Codes.ActionNotSupported, $"process {pid} has no bundle id to reopen it by");
        SameCopy();
        // A list that fails says nothing about the windows, and an app that has one needs no event.
        if (HasWindow(pid)) return new Reopened(false, true);
        var copies = RunningApps(bundleId).Where(copy => !Terminated(copy)).Select(Pid).ToList();
        if (copies.Count != 1 || copies[0] != pid)
        {
            throw Failure.Refused(
                Codes.ActionNotSupported,
                $"{copies.Count} copies of {bundleId} run, and the reopen event names the app by its bundle id, so it could reach another copy");
        }

        // The window read and the lookups above take time: an open the caller gave up on sends the app nothing.
        if (run.Cancelled || deadline.Expired) throw Failure.Refused(Codes.Timeout, $"the reopen of {bundleId} was given up before open ran");
        SameCopy();
        // With no environment of this process: should the app quit before the event goes, `open` starts it again, and
        // that copy must not get the run's variables.
        Child child;
        try
        {
            child = Child.Spawn("/usr/bin/open", ["-g", "-b", bundleId], []);
        }
        catch (IOException error)
        {
            throw Failure.Refused(Codes.Internal, $"could not run open: {error.Message}");
        }

        using (child)
        {
            while (true)
            {
                bool exited, succeeded;
                try
                {
                    exited = child.TryWait(out succeeded);
                }
                catch (IOException error)
                {
                    throw Failure.Unconfirmed(Codes.Internal, $"open failed: {error.Message}");
                }

                if (exited && succeeded) break;
                if (exited) throw Failure.Refused(Codes.ActionFailed, $"open could not reopen {bundleId}: {child.ErrorText()}");
                if (deadline.Expired)
                {
                    child.KillAndWait();
                    throw Failure.Unconfirmed(Codes.Timeout, $"reopening {bundleId} did not finish in time");
                }

                Thread.Sleep(10);
            }
        }

        var waitUntil = Deadline.Earlier(deadline, Deadline.In(ReopenWindowWaitMs));
        while (true)
        {
            // A list that fails while the app opens its window is read again.
            bool window;
            try
            {
                window = HasWindow(pid);
            }
            catch (Failure)
            {
                window = false;
            }

            if (window) return new Reopened(true, true);
            if (waitUntil.Expired) return new Reopened(true, false);
            Thread.Sleep(50);
        }
    }

    /// <summary>
    /// The failure of a launch none of whose new processes carries its token, with the copies that ran before it: the
    /// caller reads them from <c>running_before</c> to say a running copy may have taken the launch.
    /// </summary>
    private static Failure Unclaimed(string bundle, List<int> before) =>
        Failure.Unconfirmed(Codes.Timeout, $"{bundle} was opened, but no new process carries this launch's token")
            .WithDetails($"{{\"kind\":\"unclaimed\",\"running_before\":[{PidList(before)}]}}");

    /// <summary>
    /// Whether the app shows in the Dock; <c>null</c> when no app runs as <paramref name="pid"/>. One that does not is
    /// an accessory, such as a menu bar app, which may run with no window at all.
    /// </summary>
    internal static bool? InDock(int pid)
    {
        var app = RunningApp(pid);
        return app == 0 ? null : ObjC.Send(app, ActivationPolicy) == RegularPolicy;
    }

    /// <summary>The bundle id of the app running as <paramref name="pid"/>; <c>null</c> when no app runs as it or it declares none.</summary>
    internal static string? BundleId(int pid)
    {
        var app = RunningApp(pid);
        return app == 0 ? null : Text(ObjC.Send(app, BundleIdentifier));
    }

    private static Launched Claimed(int pid, string bundle, string bundleId, List<int> runningBefore) =>
        new(pid, AppName(RunningApp(pid), bundle), bundleId, Processes.Started(pid), runningBefore);
}
