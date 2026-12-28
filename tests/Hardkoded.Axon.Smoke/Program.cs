using System.Globalization;
using System.Text;
using Hardkoded.Axon;

// A smoke test of the public API against a running app. It drives one app only: the .app bundle given as the first
// argument, which it attaches to when a copy runs, and launches otherwise. The second argument is a folder for the
// files it writes: a screenshot, and an outline of the last snapshot to compare with another driver's.
//
//   dotnet run --project tests/Hardkoded.Axon.Smoke -- /path/to/SignInForm.app /tmp/out

if (args.Length < 2)
{
    Console.Error.WriteLine("usage: Hardkoded.Axon.Smoke <SignInForm.app> <output folder>");
    return 2;
}

if (!OperatingSystem.IsMacOS())
{
    try
    {
        _ = new MacDriver();
        Console.Error.WriteLine("FAIL the driver was created off macOS");
        return 1;
    }
    catch (PlatformNotSupportedException error)
    {
        Console.WriteLine($"ok   not macOS: {error.Message}");
        return 0;
    }
}

var (bundle, output) = (Path.GetFullPath(args[0]), Path.GetFullPath(args[1]));
Directory.CreateDirectory(output);
var failures = 0;
var driver = new MacDriver();
const int Timeout = 15_000;

void Check(bool passed, string what)
{
    if (!passed) failures++;
    Console.WriteLine($"{(passed ? "ok  " : "FAIL")} {what}");
}

T? Data<T>(Envelope<T> envelope, string what)
{
    var text = envelope.Ok ? "ok" : $"{envelope.Error!.Code}: {envelope.Error.Message}";
    Check(envelope.Ok, $"{what} -> {text}");
    return envelope.Data;
}

void Refused<T>(Envelope<T> envelope, string code, string what)
{
    var error = envelope.Error;
    var details = error?.Details is { } given ? string.Join(", ", given.Select(pair => $"{pair.Key}={pair.Value}")) : "none";
    Check(
        !envelope.Ok && error?.Code == code && error.Disposition?.Delivery == "not_delivered",
        $"{what} -> ok={envelope.Ok} code={error?.Code} delivery={error?.Disposition?.Delivery} details={details} message=\"{error?.Message}\"");
}

static RawNode? Find(RawNode node, string identifier)
{
    if (node.NativeId?.Value == identifier) return node;
    foreach (var child in node.Children ?? [])
    {
        if (Find(child, identifier) is { } found) return found;
    }

    return null;
}

static void Outline(RawNode node, int depth, StringBuilder lines, ref int count)
{
    count++;
    lines.Append(' ', depth * 2).Append(node.Role);
    if (node.Name is not null) lines.Append(" \"").Append(node.Name).Append('"');
    if (node.NativeId is not null) lines.Append(" #").Append(node.NativeId.Value);
    lines.Append('\n');
    foreach (var child in node.Children ?? []) Outline(child, depth + 1, lines, ref count);
}

Console.WriteLine($"version {driver.Version}");
Check(driver.Version.Split('.').Length == 3, "Version has three parts");

var status = driver.Status();
Console.WriteLine($"status accessibility={status.Accessibility} screenRecording={status.ScreenRecording}");
Check(status.Accessibility, "Status: accessibility is granted");
Console.WriteLine($"screenLocked {driver.ScreenLocked()?.ToString() ?? "null"}");

// Attach to a running copy, or launch one.
var copies = Data(await driver.RunningCopiesAsync(bundle, null), "RunningCopies") ?? [];
int pid;
if (copies.Count > 0)
{
    pid = copies[0].Pid;
    Console.WriteLine($"attached to {copies[0].App} pid {pid} ({copies[0].BundleId}), started {copies[0].Started}");
    Check(driver.ProcessStarted(pid) == copies[0].Started, "ProcessStarted agrees with RunningCopies");
}
else
{
    var token = Guid.NewGuid().ToString("N");
    var launched = Data(
        await driver.LaunchAsync(new LaunchRequest
        {
            Path = bundle,
            Token = token,
            Activate = false,
            TimeoutMs = 30_000,
            ClaimMs = 10_000,
        }),
        "Launch");
    if (launched is null) return 1;
    pid = launched.Pid;
    Console.WriteLine($"launched {launched.App} pid {pid} ({launched.BundleId}), started {launched.Started}");
    var carrying = await driver.ProcessesCarryingAsync(token);
    Check(carrying?.Contains(pid) == true, $"ProcessesCarrying lists the launched process ({carrying?.Count ?? -1} found)");
}

Check(driver.InDock(pid) == true, "InDock");

// Windows: wait for the app's window, which a fresh launch takes a moment to show.
RawWindow? window = null;
for (var attempt = 0; attempt < 50 && window is null; attempt++)
{
    var listed = await driver.ListWindowsAsync(pid);
    window = listed.Data?.FirstOrDefault(candidate => candidate.Accessible == true);
    if (window is null) await Task.Delay(100);
}

Check(window is not null, "ListWindows: the app has an accessible window");
if (window is null) return 1;
Console.WriteLine($"window id={window.Id} title=\"{window.Title}\" focused={window.IsFocused} main={window.IsMain} visible={window.Visible} bounds={window.Bounds}");
Check(window.Title == "Sign In" && window.Pid == pid, "ListWindows: the window is \"Sign In\" of the process");

async Task<RawSnapshot?> Snapshot(string what)
{
    var snapshot = Data(await driver.SnapshotAsync(new SnapshotRequest(pid, window.Id, 64, false, false, Timeout)), what);
    if (snapshot is not null) Check(snapshot.Complete == true && snapshot.Window?.Id == window.Id, $"{what}: complete, of window {snapshot.Window?.Id}, {snapshot.RefCount} refs");
    return snapshot;
}

var first = await Snapshot("Snapshot");
if (first is null) return 1;
var username = Find(first.Tree, "username");
var remember = Find(first.Tree, "remember");
Check(username is { Role: "textfield", RefId: not null }, $"Snapshot: #username is a textfield with a ref ({username?.RefId})");
Check(remember is { Role: "checkbox", RefId: not null }, $"Snapshot: #remember is a checkbox with a ref ({remember?.RefId})");
if (username?.RefId is null || remember?.RefId is null) return 1;

// Act.
Data(await driver.ActAsync(new ActRequest { Ref = username.RefId, Action = "setValue", Value = "ada", TimeoutMs = Timeout }), "Act setValue #username");
var wanted = remember.Value == "1" ? "uncheck" : "check";
Data(await driver.ActAsync(new ActRequest { Ref = remember.RefId, Action = wanted, TimeoutMs = Timeout }), $"Act {wanted} #remember");
var second = await Snapshot("Snapshot after the actions");
if (second is null) return 1;
Check(Find(second.Tree, "username")?.Value == "ada", $"#username reads \"{Find(second.Tree, "username")?.Value}\"");
var box = Find(second.Tree, "remember");
Check(box?.Value == (wanted == "check" ? "1" : "0"), $"#remember reads \"{box?.Value}\" [{string.Join(", ", box?.States ?? [])}]");

// Menus.
var menuBar = Data(await driver.MenuBarAsync(pid, Timeout), "MenuBar") ?? [];
Console.WriteLine($"menu bar: {string.Join(", ", menuBar.Select(item => item.Title))}");
var format = menuBar.FirstOrDefault(item => item.Title == "Format");
var stamp = format?.Submenu?.FirstOrDefault(item => item.Title == "Stamp");
Check(stamp is { Enabled: true, Shortcut: not null }, $"MenuBar: Format > Stamp is enabled, shortcut {stamp?.Shortcut}");
var level = Data(await driver.MenuLevelAsync(new MenuLevelRequest(pid, ["Format"], Timeout)), "MenuLevel Format") ?? [];
Console.WriteLine($"Format: {string.Join(", ", level.Select(item => $"{item.Title}{(item.Enabled ? "" : " [disabled]")}"))}");
Check(
    format?.Submenu is { } submenu && level.Select(item => item.Title).SequenceEqual(submenu.Select(item => item.Title)),
    "MenuLevel lists the same titles as MenuBar's submenu");

// Keys: with the username field focused, Tab moves the focus to the password field.
Data(await driver.CheckComboAsync("cmd+a"), "CheckCombo cmd+a");
Refused(await driver.CheckComboAsync("cmd+nosuchkey"), "ACTION_NOT_SUPPORTED", "CheckCombo cmd+nosuchkey");
var field = Find(second.Tree, "username")!.RefId!;
Data(await driver.ActAsync(new ActRequest { Ref = field, Action = "focus", TimeoutMs = Timeout }), "Act focus #username");
var pressed = Data(await driver.PressAsync(new PressRequest { Pid = pid, WindowId = window.Id, Combo = "tab", FocusedRef = field, TimeoutMs = Timeout }), "Press tab");
Check(pressed is { Copied: null }, "Press: nothing copied");
// The app takes the key on its own time: the read waits for the focus to move.
RawSnapshot? third = null;
for (var attempt = 0; attempt < 30; attempt++)
{
    third = (await driver.SnapshotAsync(new SnapshotRequest(pid, window.Id, 64, false, false, Timeout))).Data;
    if (third is null || Find(third.Tree, "password")?.States?.Contains("focused") == true) break;
    await Task.Delay(100);
}

if (third is null) return 1;
Check(Find(third.Tree, "password")?.States?.Contains("focused") == true, "Press: the focus moved to #password");

// Typing into the window, with no control named: the username field is focused again first.
Data(await driver.ActAsync(new ActRequest { Ref = Find(third.Tree, "username")!.RefId!, Action = "focus", TimeoutMs = Timeout }), "Act focus #username");
Data(await driver.ActAsync(new ActRequest { Ref = Find(third.Tree, "username")!.RefId!, Action = "clear", TimeoutMs = Timeout }), "Act clear #username");
Data(await driver.TypeTextAsync(new TypeTextRequest { Pid = pid, WindowId = window.Id, Text = "grace", TimeoutMs = Timeout }), "TypeText");
var last = await Snapshot("Snapshot after the typing");
if (last is null) return 1;
Check(Find(last.Tree, "username")?.Value == "grace", $"#username reads \"{Find(last.Tree, "username")?.Value}\"");

// Screenshot.
var png = Path.Combine(output, "smoke-window.png");
File.Delete(png);
var shot = Data(await driver.ScreenshotAsync(new ScreenshotRequest(window.Id, png, Timeout)), "Screenshot");
var header = File.Exists(png) ? File.ReadAllBytes(png).AsSpan(0, 4).ToArray() : [];
Check(shot?.ScaleFactor > 0 && header.SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47 }), $"Screenshot: {png}, scale {shot?.ScaleFactor?.ToString(CultureInfo.InvariantCulture)}, {(File.Exists(png) ? new FileInfo(png).Length : 0)} bytes");

// Failures come back as envelopes.
Refused(await driver.ActAsync(new ActRequest { Ref = "@snosuchsnapshot:e1", Action = "click", TimeoutMs = Timeout }), "STALE_REF", "Act on an unknown ref");
Refused(await driver.SnapshotAsync(new SnapshotRequest(pid, "not-a-window", 64, false, false, Timeout)), "WINDOW_NOT_FOUND", "Snapshot of a window id that is no number");
Refused(await driver.ActAsync(new ActRequest { Ref = username.RefId, Action = "setValue", TimeoutMs = Timeout }), "INVALID_ARGS", "Act setValue with no value");
Refused(await driver.ActAsync(null!), "INVALID_ARGS", "Act with no request");

// A cancelled input id sends nothing.
var inputId = driver.InputId();
Check(inputId != 0 && driver.InputId() != inputId, "InputId answers fresh ids");
driver.CancelInput(inputId);
var cancelled = await driver.ActAsync(new ActRequest { Ref = Find(last.Tree, "remember")!.RefId!, Action = "click", InputId = inputId, TimeoutMs = Timeout });
Check(!cancelled.Ok && cancelled.Error?.Disposition?.Delivery == "not_delivered", $"Act with a cancelled input id -> ok={cancelled.Ok} code={cancelled.Error?.Code} message=\"{cancelled.Error?.Message}\"");

// The outline of the last snapshot, for a comparison with another driver's read of the same window.
var lines = new StringBuilder();
var count = 0;
Outline(last.Tree, 0, lines, ref count);
File.WriteAllText(Path.Combine(output, "smoke-outline.txt"), $"{count} nodes\n{lines}");
File.WriteAllText(Path.Combine(output, "smoke-target.txt"), $"{pid} {window.Id}\n");
Console.WriteLine($"last snapshot: {count} nodes, outline in {Path.Combine(output, "smoke-outline.txt")}");

// Forgetting the process drops its refs.
driver.ForgetProcess(pid);
Refused(await driver.ActAsync(new ActRequest { Ref = Find(last.Tree, "username")!.RefId!, Action = "focus", TimeoutMs = Timeout }), "STALE_REF", "Act on a ref of a forgotten process");

Console.WriteLine(failures == 0 ? "PASS" : $"FAILED: {failures} check(s)");
return failures == 0 ? 0 : 1;
