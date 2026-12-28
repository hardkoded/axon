# Axon

A macOS desktop automation driver written in .NET and compiled ahead of time to native code. It reads an app's
windows and accessibility tree, and clicks, types and drives its menus, through the macOS accessibility API. It
ships as a command line tool, as a skill that teaches an AI agent to use that tool, as a Node.js addon, and as a
.NET library. Only the library needs .NET installed.

## Command line tool

```sh
curl -fsSL https://raw.githubusercontent.com/hardkoded/axon/main/install.sh | sh
```

This installs `axon` to `~/.local/bin` after checking the download against the release's checksum. You can also
download `axon-darwin-arm64` (Apple silicon) or `axon-darwin-x64` (Intel) from the
[releases](https://github.com/hardkoded/axon/releases) yourself. It needs macOS 14 or later and nothing else.

```sh
axon status                        # whether this process may read other apps
axon apps                          # running apps that have windows
axon windows Finder                # the windows of an app
axon snapshot Finder               # the accessibility tree of its focused window
axon snapshot Finder --interactive --bounds
```

An app is named by its process id or its name, whole or in part. A snapshot prints one node a line:

```
window "Form" id 4721
window "Form" @120,80 640x480
  group
    textfield "Name" = "Ada" [focused] @140,120 300x22
    button "Save" [disabled] #save-button @140,200 80x24
```

It operates apps too. A command names its target the way the snapshot prints it: by `#identifier`, by role and
name, or by name alone.

```sh
axon set Form "#name" "Ada Lovelace"       # set a field's value
axon type Form "hello" --into "textfield \"Notes\""
axon check Form "Subscribe"                # or uncheck
axon select Form "Plan" "Pro"              # choose an option of a pop-up, a list or a tab bar
axon select Form "Plan" "?"                # fails, and lists the options there are
axon click Form 'button "Save"'            # --right, --double
axon press Form cmd+z                      # a key or a shortcut
axon menu Form                             # the menu bar, with every submenu
axon menu Form "File > Export > PDF"       # choose a menu item
axon screenshot Form form.png
axon activate Form                         # bring its window to the front
```

The app stays in the background: axon does not move the pointer or take the keyboard from the app in front, except
for `activate` and `click --double`. When several
elements match a target, the command lists them and takes `--nth <n>`.

Add `--json` to a reading command for the full answer as JSON. `axon --help` lists every command and option. A
failure prints `axon: CODE: message` to standard error and exits 1.

The app that runs `axon` (your terminal, editor or agent) needs Accessibility permission, and Screen Recording for
screenshots: System Settings, Privacy & Security.

## Skill for AI agents

[`skills/axon/SKILL.md`](skills/axon/SKILL.md) teaches an agent when and how to use the command line tool, so it can
read and operate Mac apps without screenshots or pointer control.

The quickest way to add it is to ask your agent. Paste this prompt:

```text
Install the axon skill. Download
https://raw.githubusercontent.com/hardkoded/axon/main/skills/axon/SKILL.md
and save it in your skills folder as axon/SKILL.md (for Claude Code: ~/.claude/skills/axon/SKILL.md).
Then read it, follow its "Before the first use" steps, and tell me which apps you can see with `axon apps`.
```

Or add it to Claude Code yourself:

```sh
mkdir -p ~/.claude/skills/axon
curl -fsSL https://raw.githubusercontent.com/hardkoded/axon/main/skills/axon/SKILL.md -o ~/.claude/skills/axon/SKILL.md
```

Other agents that read skills in this format take the same file. The skill installs the tool on first use, after
the user agrees.

## Node.js addon

Axon is a port of part of the Rust desktop driver of [e2e](https://github.com/e2e-inc/e2e). The addon exports the
same function names and returns the same answers, so the two can be compared call for call.

It ports the whole macOS driver: all 26 functions, under the same names.

| Area | Functions |
| --- | --- |
| Reading | `status`, `listWindows`, `snapshot`, `statusItems`, `menuBar`, `menuLevel`, `screenshot`, `screenLocked` |
| Acting | `act` (click, focus, check, select, scroll, set a value and more), `typeText`, `press`, `pointer`, `menuClick`, `focusWindow`, `closeWindow` |
| Apps and processes | `launch`, `reopen`, `runningCopies`, `inDock`, `processStarted`, `processesCarrying`, `forgetProcess` |
| Input runs | `inputId`, `cancelInput`, `checkCombo`, `releaseClipboard` |

With the addon in place of the Rust one, e2e's desktop testbed suites pass: AppKit (33 tests), SwiftUI (16), menu bar
(7) and physical input (5).

Download the addon for your Mac from the [releases](https://github.com/hardkoded/axon/releases):

| File | Mac |
| --- | --- |
| `axon.darwin-arm64.node` | Apple silicon |
| `axon.darwin-x64.node` | Intel |

Both need macOS 14 or later. Neither needs .NET installed. The Intel build has not been run on an Intel Mac yet.

```js
const axon = require(`./axon.darwin-${process.arch}.node`);

console.log(axon.status()); // { accessibility: true, screenRecording: true }

const windows = await axon.listWindows(pid);
if (!windows.ok) throw new Error(windows.error.message);

const tree = await axon.snapshot({
  pid,
  windowId: windows.data[0].id,
  maxDepth: 64,
  interactive: false,
  offscreenItems: false,
  timeoutMs: 30000,
});
```

Asynchronous calls resolve with `{ ok: true, data }` or `{ ok: false, error: { code, message, disposition } }`. The
process that loads Axon needs Accessibility permission (System Settings, Privacy & Security, Accessibility).

## .NET library

```sh
dotnet add package Hardkoded.Axon
```

[`Hardkoded.Axon`](https://www.nuget.org/packages/Hardkoded.Axon) is the same driver as a .NET library, for .NET 10
and .NET 11. It calls macOS directly from your process, with no native file to ship. `MacDriver` has one method for
each function of the addon, with typed requests and answers.

```csharp
using Hardkoded.Axon;

var driver = new MacDriver();
Console.WriteLine(driver.Status()); // DriverStatus { Accessibility = True, ScreenRecording = True }

var windows = await driver.ListWindowsAsync(pid);
if (!windows.Ok) throw new InvalidOperationException(windows.Error!.Message);

var snapshot = await driver.SnapshotAsync(new SnapshotRequest(
    pid, windows.Data![0].Id, MaxDepth: 64, Interactive: false, OffscreenItems: false, TimeoutMs: 30_000));

// Act on an element by the ref the snapshot gave it.
var field = snapshot.Data!.Tree.Children!.First(node => node.Role == "textfield");
var set = await driver.ActAsync(new ActRequest { Ref = field.RefId!, Action = "setValue", Value = "Ada", TimeoutMs = 10_000 });
if (!set.Ok) Console.WriteLine($"{set.Error!.Code}: {set.Error.Message}");
```

Asynchronous calls answer an `Envelope<T>`: `Ok` with `Data`, or an `Error` with a code, a message and whether the
call reached the app. They do not throw when the driver fails. Each call runs on its own thread, and its `TimeoutMs`
counts from when you called it.

It needs macOS 14 or later: creating a `MacDriver` on another system throws `PlatformNotSupportedException`. The
app that runs it needs Accessibility permission, and Screen Recording for screenshots: System Settings, Privacy &
Security. The package builds on any system, so a project that also targets Windows or Linux can reference it.

## Speed

Measured against the Rust driver on the e2e desktop testbed apps, 300 runs each, both drivers in one Node process
reading the same window in alternating order. Every answer was identical.

| Call | Rust median | Axon median | Axon vs Rust |
| --- | --- | --- | --- |
| AppKit form snapshot, 10 nodes | 2.73 ms | 2.20 ms | 1.24x |
| AppKit form `listWindows` | 5.37 ms | 3.78 ms | 1.42x |
| SwiftUI board snapshot, 48 nodes | 15.40 ms | 10.64 ms | 1.45x |
| SwiftUI board snapshot, interactive only | 14.30 ms | 10.79 ms | 1.32x |
| SwiftUI board `listWindows` | 3.64 ms | 2.88 ms | 1.26x |

The calls that act on an app take the same time from both drivers: a click, a key press or typed text is mostly
waiting for the app, and a menu read is already under a millisecond. `bench/actions.cjs` times them.

The gain comes from asking the app fewer questions, not from the language: Axon reads a node's children in the same
request as its attributes, and reads the window's frame, title, role and title-bar buttons in one request. Most of a
snapshot is the app computing its own accessibility values, which costs the same from any driver.

To run the comparison, build e2e's Rust driver and testbed apps, then:

```sh
./build.sh
E2E_REPO=/path/to/e2e node bench/compare.cjs --runs 300
```

## Build

Needs the .NET 11 SDK and Xcode command line tools.

```sh
./build.sh          # the tool and the addon for both architectures, into dist/
./build.sh arm64    # one
```

The .NET library also needs the .NET 10 SDK, and builds on any system:

```sh
dotnet pack src/Hardkoded.Axon/Hardkoded.Axon.csproj -c Release -o artifacts
```

`tests/Hardkoded.Axon.Smoke` runs the library against the SignInForm app of e2e's desktop testbed. Give it the path of
the app bundle and a folder for its output.

## Settings

| Variable | Effect |
| --- | --- |
| `AXON_THREADS` | Threads that read ahead of the walk, 0 to 8. 0 turns read-ahead off. Default: the core count, at most 8 |
| `AXON_PROFILE=1` | Exports `profile()` and `attributeCosts()`, which report where snapshot time goes |

## License

Apache 2.0. See [NOTICE](NOTICE) for the projects Axon is derived from.
