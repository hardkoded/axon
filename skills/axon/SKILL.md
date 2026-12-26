---
name: axon
description: Read what is on screen in a native macOS app, as text, with the axon command line tool. Use when you need to see or check the windows, controls, labels or values of a Mac app (Finder, Settings, Xcode, any AppKit, SwiftUI or Electron app), find where a control is on screen, or confirm that a desktop app shows what it should. Reads only; it does not click or type. macOS only.
---

# axon

`axon` prints the windows and the accessibility tree of a running macOS app. It is one native program: it needs no
Node.js, no .NET and no other runtime. It only reads. To click or type, use another tool, with the positions axon
reports.

## Before the first use

1. Check that it is installed: `axon --version`. If the command is missing, ask the user whether you may install
   it, and only after they agree run:

   ```sh
   curl -fsSL https://raw.githubusercontent.com/hardkoded/axon/main/install.sh | sh
   ```

   This puts `axon` in `~/.local/bin` after checking the download against the release's checksum. If that folder
   is not on `PATH`, call `~/.local/bin/axon`.

2. Run `axon status`. If it says accessibility is not granted, stop and ask the user to turn it on for the app that
   runs you (their terminal, editor or agent app) in System Settings > Privacy & Security > Accessibility, then to
   start that app again. You cannot grant it yourself.

## Commands

```sh
axon apps                          # process id and name of each app that has windows, the frontmost first
axon windows <app>                 # id, title, state and place of each window of the app
axon snapshot <app>                # the tree of the app's focused window
axon snapshot <app> --interactive  # only what a user can act on: the short version
```

`<app>` is a process id or a name, whole or in part, in any letter case: `Safari`, `safari`, `saf`. A name that
matches two apps is refused; pass the process id from `axon apps`.

Snapshot options:

| Option | Effect |
| --- | --- |
| `--window <id>` | Read this window (an id from `axon windows`), not the focused one |
| `--interactive` | Only controls, and what contains them |
| `--bounds` | Add each node's place on screen: `@x,y widthxheight`, in points from the top left of the main display |
| `--offscreen` | Also the rows of long lists that are scrolled out of view |
| `--depth <n>` | Levels to read (default 64) |
| `--timeout <ms>` | Stop and print what was read so far (default 30000) |
| `--json` | The full answer as JSON, for a script. Several times longer than the text |

## Reading a snapshot

One node a line, indented under its parent:

```
window "Form" id 4721
window "Form" @120,80 640x480
  group
    textfield "Name" = "Ada" [focused] @140,120 300x22
    checkbox "Subscribe" = "1" @140,160 120x18
    button "Save" [disabled] #save-button @140,200 80x24
```

In order: the role, the name in quotes, `= "value"`, a description in parentheses, `#identifier` (the id the app's
developer gave the control), states in square brackets, and with `--bounds` the place on screen. `(+12 out of view)`
counts list rows that were left out. `(children not read)` on a node means it has children the snapshot did not
read: raise `--depth`, or do not conclude that the node is empty. `(incomplete: …)` on the first line means the whole
read stopped early, so a control missing from the text may still exist.

## How to work with it

- Start with `axon snapshot <app> --interactive`. Read the full tree only when you need static text too.
- To click a control with another tool, read it with `--bounds` and aim at the middle: `x + width / 2`,
  `y + height / 2`.
- After anything changes the app, take a new snapshot. Nothing is kept between runs.
- A snapshot may hold the user's private data (messages, documents). Read only the app the task is about, and quote
  only what the task needs.

## Failures

A failure prints `axon: CODE: message` to standard error and exits 1. A command line it cannot read exits 2.

| Code | What to do |
| --- | --- |
| `PERM_DENIED` | Ask the user for Accessibility permission, as above |
| `APP_NOT_FOUND` | Run `axon apps` and use a name or process id from it. An app must be running and have a window |
| `WINDOW_NOT_FOUND` | Run `axon windows <app>` again. Apps list no windows while the Mac is locked or while another app is full screen in front of them: ask the user |
| `APP_UNRESPONSIVE` | The app was busy. Run the command again once |
| `ACTION_NOT_SUPPORTED` | The app does not expose its windows to accessibility. axon cannot read it |
