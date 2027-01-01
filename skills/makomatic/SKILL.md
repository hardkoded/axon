---
name: makomatic
description: Read and operate native macOS apps from the shell with the makomatic command line tool. Use when you need to see what a Mac app shows (windows, controls, labels, values, menus), check that a desktop app is in the state it should be, or act in it - click a button, fill a field, tick a checkbox, pick an option, press a shortcut, choose a menu item, take a screenshot of a window. Works with AppKit, SwiftUI and Electron apps, in the background, without moving the pointer. macOS only.
---

# makomatic

`makomatic` reads the windows, the accessibility tree and the menus of a running macOS app, and operates its controls. It
is one native program: it needs no Node.js, no .NET and no other runtime. It leaves the app in the background: it
does not move the pointer or take the keyboard from the app in front, so the user can keep working. The two
exceptions are `activate` and `click --double`.

## Before the first use

1. Check that it is installed: `makomatic --version`. If the command is missing, or the version is below 0.6.0, ask the
   user whether you may install it, and only after they agree run:

   ```sh
   curl -fsSL https://raw.githubusercontent.com/hardkoded/makomatic/main/install.sh | sh
   ```

   This puts `makomatic` in `~/.local/bin` after checking the download against the release's checksum. If that folder
   is not on `PATH`, call `~/.local/bin/makomatic`.

2. Run `makomatic status`. If it says accessibility is not granted, stop and ask the user to turn it on for the app that
   runs you (their terminal, editor or agent app) in System Settings > Privacy & Security > Accessibility, then to
   start that app again. You cannot grant it yourself. Screenshots also need Screen Recording, in the same place.

## Reading

```sh
makomatic apps                          # process id and name of each app that has windows, the frontmost first
makomatic windows <app>                 # id, title, state and place of each window of the app
makomatic snapshot <app>                # the tree of the app's focused window
makomatic snapshot <app> --interactive  # only what a user can act on: the short version
makomatic menu <app>                    # the menu bar with every submenu, shortcuts, [disabled] and [checked]
makomatic screenshot <app> <file.png>   # a picture of the window, when the tree is not enough
```

`<app>` is a process id or a name, whole or in part, in any letter case: `Safari`, `safari`, `saf`. A name that
matches two apps is refused; pass the process id from `makomatic apps`. To start an app that is not running, use
`open -g -a "App Name"` and wait a moment.

Snapshot options:

| Option | Effect |
| --- | --- |
| `--window <id>` | Use this window (an id from `makomatic windows`), not the focused one. Every command that works on a window takes it |
| `--interactive` | Only controls, and what contains them |
| `--bounds` | Add each node's place on screen: `@x,y widthxheight`, in points from the top left of the main display |
| `--offscreen` | Also the rows of long lists that are scrolled out of view |
| `--depth <n>` | Levels to read (default 64) |
| `--timeout <ms>` | When to give up (default 30000). Every command that talks to an app takes it |
| `--json` | The full answer as JSON, for a script. Several times longer than the text |

A snapshot prints one node a line, indented under its parent:

```
window "Form" id 4721
window "Form"
  group
    textfield "Name" = "Ada" placeholder "Your name" #name [focused]
    checkbox "Subscribe" = "1" #subscribe
    combobox "Plan" = "Pro" #plan
    button "Save" [disabled] #save-button
```

In order: the role, the name in quotes, `= "value"`, a description in parentheses, `placeholder`, `#identifier` (the
id the app's developer gave the control), states in square brackets such as `[focused]`, `[disabled]`, `[checked]`,
`[selected]`, `[readonly]` and `[secure]`. A `[secure]` field (a password) never prints its value, so a snapshot
cannot confirm what it holds. The options of a closed pop-up are not in the tree: see `select` below. `(+12 out of view)` counts list rows that were
left out. `(children not read)` on a node means it has children the snapshot did not read: raise `--depth`, or do not
conclude that the node is empty. `(incomplete: …)` on the first line means the whole read stopped early, so a control
missing from the text may still exist.

## Operating

```sh
makomatic click <app> <target>              # --right; --double moves the real pointer and brings the app forward
makomatic set <app> <target> <value>        # a text field, slider or stepper: the fastest way to fill a field
makomatic type <app> <text> --into <target> # gives the element the keyboard, then types key by key
makomatic type <app> <text>                 # types where the keyboard already is in that window
makomatic clear <app> <target>
makomatic check <app> <target>              # checkbox, switch or radio button on; `uncheck` for off
makomatic select <app> <target> <option>    # an option of a pop-up or combo box, a row of a list, a tab, by its label
makomatic focus <app> <target>
makomatic scroll <app> <target>             # --direction up|down|left|right (default down), --pages <n> (default 0.5)
makomatic press <app> <combo>               # return, tab, escape, down, cmd+a, shift+cmd+z, as `makomatic menu` prints them
makomatic menu <app> "File > Export > PDF"  # chooses a menu item by its path, with the menus closed
makomatic screenshot <app> <file.png>       # prints the scale: 2 means two pixels of the picture for each point of --bounds
makomatic activate <app>                    # brings the window to the front, taking the focus from the user's app
```

`<target>` names an element the way the snapshot prints it. From most to least exact:

| Target | Matches |
| --- | --- |
| `#save-button` | The element with that identifier. Use it whenever the snapshot shows one |
| `'button "Save"'` | That role with that name (quote the whole target for the shell) |
| `"Save"` or `Save` | Any element whose name, description or placeholder is that text, in any letter case |
| `textfield` | Elements of that role, when no element is named so |

When several elements match, the command fails, lists them, and sends nothing. Run it again with a more exact
target or with `--nth <n>` (counted from 1, in snapshot order). Put `--` before a text or value that starts with a
dash: `makomatic type Notes -- -5`.

A command that succeeds prints one line (`clicked button "Save"`) and exits 0. It does not print the new state.

To learn the options of a pop-up, ask for one that cannot exist: `makomatic select <app> <target> "?"` fails without
changing anything and lists them (`the list has no option "?" (available: "Free", "Pro", "Team")`). It lists the
first 20, each cut at 80 characters.

`select` on a combo box picks one of its preset options, also on one you can type in. It never writes other text:
for a value that is not in the list, use `set`.

## How to work with it

1. `makomatic snapshot <app> --interactive` to see what is there.
2. Act with the most exact target the snapshot gives you.
3. Snapshot again to confirm the result before the next step: a click can open a sheet, a new window or a menu, and
   the tree you read before is then out of date. Nothing is kept between runs.

- Prefer `set` to `type` for filling a field: it is one step and does not depend on the keyboard focus. Use `type`
  when the app must see keystrokes (search-as-you-type, validation on each key).
- A new window or sheet is a different window: find it with `makomatic windows <app>` and pass `--window <id>`.
- Prefer `menu` to `press` for commands the app has in its menus: it checks that the item exists and is enabled
  at that moment. The `[disabled]` marks of `makomatic menu <app>` are what the app last reported and can be out of date.
- A menu path takes titles in any letter case, and `...` for `…`: `"file > save as..."`.
- A disabled control is refused at once. Do not retry it: find what enables it.
- `set`, `type` and `focus` can move the keyboard focus inside the app. A password field may make macOS show a
  password autofill pop-up as an extra window of the app: leave it alone, it goes away.
- For a control the tree does not expose, read it with `--bounds` or a screenshot and use another tool to click the
  point: the middle is `x + width / 2`, `y + height / 2`.

## Care

- You are operating the user's real apps and data. Before anything that sends, deletes, buys, overwrites or cannot
  be undone, tell the user what you are about to do and wait for their go-ahead, unless they already asked for
  exactly that.
- A snapshot may hold the user's private data (messages, documents). Read only the app the task is about, and quote
  only what the task needs.
- `press` with a copy or cut shortcut can change the user's clipboard. When makomatic could take the text without the
  clipboard, it prints it as `copied "…"`.

## Failures

A failure prints `makomatic: CODE: message` to standard error and exits 1. A command line it cannot read exits 2. A
failed command sent nothing to the app, unless it adds "The input may have reached the app": then take a snapshot
and check before you run it again, or the input may land twice.

| Code | What to do |
| --- | --- |
| `PERM_DENIED` | Ask the user for Accessibility permission, as above |
| `APP_NOT_FOUND` | Run `makomatic apps` and use a name or process id from it. An app must be running and have a window |
| `WINDOW_NOT_FOUND` | Run `makomatic windows <app>` again. Apps list no windows while the Mac is locked or while another app is full screen in front of them: ask the user |
| `ELEMENT_NOT_FOUND` | Nothing matches the target or the menu path. Take a new snapshot (or `makomatic menu`) and copy the name from it |
| `INVALID_ARGS` | Often several elements matched: the message lists them. Be more exact or add `--nth` |
| `ACTION_FAILED` | The app refused: the message says why (disabled, lost focus, nothing scrolls). Fix the cause; do not just retry |
| `ACTION_NOT_SUPPORTED` | The element cannot do that (a button has no value to set), or the app exposes nothing to accessibility |
| `STALE_REF` | The window changed while the command ran. Run it again |
| `APP_UNRESPONSIVE`, `TIMEOUT` | The app was busy, or its window was read only in part. Run the command again once, raise `--timeout`, or name the element by `#identifier` |
