# Axon

A macOS desktop automation driver written in .NET and compiled ahead of time to a native Node.js addon. It reads an
app's windows and accessibility tree through the macOS accessibility API.

Axon is a port of part of the Rust desktop driver of [e2e](https://github.com/e2e-inc/e2e). It exports the same
function names and returns the same answers, so the two can be compared call for call.

## Status

Version 0.1.0 ports the read side of the driver. Six of the Rust driver's 26 functions exist:

| Function | What it does |
| --- | --- |
| `status()` | Whether this process has Accessibility and Screen Recording permission |
| `listWindows(pid)` | The windows of a process |
| `snapshot(request)` | The accessibility tree of one window |
| `inputId()` | An id for a run of input |
| `cancelInput(id)` | Cancels that run |
| `forgetProcess(pid)` | Drops the element references kept for a process |

Actions, typing, key presses, launching apps, menus, the clipboard, status items and screenshots are not ported.

## Install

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
./build.sh          # both architectures, into dist/
./build.sh arm64    # one
```

## Settings

| Variable | Effect |
| --- | --- |
| `AXON_THREADS` | Threads that read ahead of the walk, 0 to 8. 0 turns read-ahead off. Default: the core count, at most 8 |
| `AXON_PROFILE=1` | Exports `profile()` and `attributeCosts()`, which report where snapshot time goes |

## License

Apache 2.0. See [NOTICE](NOTICE) for the projects Axon is derived from.
