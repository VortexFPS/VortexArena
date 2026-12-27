# Developer Console

Press **backtick (`` ` ``)** anywhere—main menu, loading screen, or mid-match—to toggle the drop-down console. Every line runs through the same `ConfigInterpreter` that parses `.cfg` files.

---

## Finding Cvars and Commands

- **`search <words>`** (alias `apropos`) — searches names **and** help descriptions across cvars, commands, and aliases (`search max fps`, `search crosshair color`). Wildcards work too (`search g_balance_blaster_*`). Results print worst-match first so the best matches stay directly above the prompt.
- **`help <name>`** — prints the description and usage for a single cvar, command, or alias. Bare `help` prints a quick console reference.
- **A cvar's name on its own** prints `name is "value" ["default"] (flags) description`. A value that differs from the default is green; the flags are `changed`, `saved`, `read-only`, `notify` and `private`. `cvarlist`, `search`, `help` and Tab completion use the same line. The value of a private cvar such as `rcon_password` is never printed, completed, echoed or kept in the history.
- **`cvarlist [filter]`** / **`cmdlist [filter]`** — list cvars or commands with descriptions. A plain filter matches anywhere in the name; one with `*` or `?` must match the whole name (`cvarlist g_balance_*`).
- **`which <name or path>`** — says whether a name is a command, an alias or a cvar, and which mounted pack provides a file.
- **`aliaslist [prefix]`** — lists aliases and what they run.
- **`cvar_changes`** (alias `diff`) — lists everything changed from shipped defaults in two groups: archived settings saved to `~/XonData/config.cfg`, and session-only overrides (console `set`, `--cvar`, or debug flags).
- **`lsmaps [gametype]`** (aliases `maps`, `listmaps`) — lists installed maps, even from the main menu with no server running. Pass a gametype to filter (e.g. `lsmaps ctf`).
- **`r_missingtextures [map]`** — audits the loaded map (or any installed map without loading it) for missing surface textures, shader stage images, and skybox faces. Pass `-v` to include resolved textures.

For the full cvar inventory and authority prefix conventions (`g_`, `sv_`, `cl_`, `hud_`, `r_`, etc.), see **[docs/reference/CVARS.md](reference/CVARS.md)**.

---

## Tab Completion & Keyboard Shortcuts

### The suggestion list

While you type, a list of what the word could become opens right above the input line. Each row shows what kind of thing it is (`cvar`, `cmd`, `alias`, `map`, `mode`, …), its name with the matching letters picked out, and for a cvar its current value and default; a value that was changed is green. The line under the list describes the highlighted row.

The best match comes first: the exact name, then names that start with what you typed, then names with a word that starts with it, then names that contain it. From three letters on, letters spread through a name in order match as well (`crcol` finds `crosshair_color`).

| Key while the list is open | What it does |
|---|---|
| `Up` / `Down` | Move the highlight |
| `Tab` / `Shift+Tab` | Put the highlighted name into the line; again for the next / previous one |
| `Enter` | Takes the highlighted name if you moved to it with the arrows. Otherwise it runs the line as typed |
| `Right` (at the end of the line) | Takes the ghost text, or the highlighted name |
| `Esc` | Closes the list until you begin another word. A second `Esc` closes the console |

A click takes a row. With the list closed, `Up` and `Down` walk the history as always, and `Tab` opens the list. After an accepted command the list goes on with its arguments (maps after `map`, values after a cvar).

`con_autocomplete_drawer 0` turns the list off; `Tab` then prints the matches into the console as described below.

### Tab without the list

- **`Tab`** — completes commands, cvars, aliases, and arguments: map names for `map`/`gotomap`/`vcall gotomap`, gametypes for `gametype`/`lsmaps`, `.cfg` files for `exec`, key names for `bind`/`unbind`, cvar names for `set`/`toggle`/`inc`, alias names for `unalias`. Shows descriptions and current/default values when there are 12 or fewer matches. The command after a `;` completes too.
- **`Tab` again / `Shift+Tab`** — steps forward / backward through the listed matches.
- **`<cvar> Tab`** — lists the values the cvar takes. They are read from its help string (`0 = off, 1 = on`); without such a list you get 0/1 for a switch, or the current and default value.

### Always

- **Ghost text** — the faint text after the caret is the newest history line, or the shortest name, that starts with what you typed. **`Right`**, **`End`** or **`Ctrl+E`** takes it.
- **`Ctrl+Tab`** — appends a cvar's current value after its name so you can edit it in place.

| Shortcut | Action |
|---|---|
| `Up` / `Down` or `Ctrl+P` / `Ctrl+N` | Walk command history (preserves half-typed line) |
| `Ctrl+R` / `Ctrl+Shift+R` | Search history backward / forward (`Up` selects match) |
| `Ctrl+Shift+F` | List all history lines matching current input (DarkPlaces has this on `Ctrl+F`) |
| `Ctrl+F` | Go to the filter box; `Esc` there clears it and returns to the input line |
| `Ctrl+I` | Show or hide the inspector |
| `Ctrl+,` / `Ctrl+.` | Jump to oldest / newest history entry |
| `PgUp` / `PgDn` (or `Ctrl+PgUp` / `PgDn`) | Scroll output half / quarter page (`Ctrl+Home` / `End` for top/bottom) |
| `Ctrl+A` / `Ctrl+E` | Caret to start / end of the line (`Ctrl+Shift+A` selects all) |
| `Ctrl+W` / `Ctrl+K` | Delete the word before the caret / everything after it |
| `Ctrl+U` / `Ctrl+Q` | Clear input line / park line in history without running |
| `Ctrl+L` | Clear console scrollback |
| `Ctrl+-` / `Ctrl+=` / `Ctrl+0` | Decrease / increase / reset `con_textsize` |
| `Ctrl+C` / `Ctrl+Insert` | Copy selected output or input text. Drag across the scrollback to select output. |
| `Ctrl+X` | Cut selected input text |
| `Ctrl+V` / `Shift+Insert` | Replace selected input or paste at the caret. Newlines fold into `; ` and the command waits for Enter. |

History persists to `~/XonData/console_history.txt` (`history [-c|<n>]` views or clears it). Run `condump [filename]` to save scrollback to `~/XonData/` (`condump_stripcolors 1` removes `^` color codes).

---

## Filters and Timestamps

The narrow column to the right of the text filters it. It takes no height: the text area is as tall as without it, and in a very low console the mouse wheel scrolls the column. In a very narrow window it is hidden.

- **`All`, `Chat`, `Net`, `Perf`, `Err`, `Leg`** — show one channel, or everything. A number on a button counts the lines of that channel you have not seen. Errors stay counted until you open `Err`, because they are easily missed in a busy log. `Leg` is the mode for joining stock Xonotic servers.
- **The filter box** (`Ctrl+F`) — show only lines that contain every word you type, with the words marked. It works together with the channel buttons and is emptied when the console closes.
- **`Time`** — show when each line arrived: off, `HH:mm:ss`, `HH:mm:ss.fff`. Saved as `con_timestamps` (`0`, `1`, `2`). `condump` and Copy Log never include the times.

Filtering only hides lines; `All` brings everything back (the last 8,192 lines are kept). If you had scrolled up, the view stays on the line you were reading. The reply to a command you run is always shown, whatever the filter.

A line's channel comes from the code that printed it, or else from its level (warnings and errors go to `Err`) and the `[Tag]` at its start (`[NetGame]` → `Net`, `[hitch]` → `Perf`). Everything else only shows under `All`. In code, name the channel with `Log.Info(text, ConsoleChannel.Net)`; new tags go in `src/VortexArena.Engine/Console/ConsoleChannels.cs`.

---

## Inspector

`Ctrl+I`, the **Inspector** button or `con_inspector 1` opens a pane between the text and the filter column. The choice is saved.

- **Perf** — frames per second, frame time, 1% low (the frame rate of the slowest hundredth of recent frames), a graph of recent frame times, and hitches counted this session. The frame history starts when the console opens.
- **Net** — ping, packet loss, traffic in and out in kbit/s, server, map and game mode. Traffic counts message contents, not packet headers. On a stock Xonotic server ping and loss show as unknown.
- **Cvars** — the common development cvars and everything changed from its default; type to search all cvars. Click a value to change it (a 0/1 switch flips at once), `×` resets it. Every change is printed as the command it ran. Private cvars such as `rcon_password` are not listed.

The numbers refresh about ten times a second. With the console or the pane closed the inspector does not run at all. Its cost while open is the `console.inspector` scope in the [profiler](PERF-DEBUGGING.md).

---

## Pinned Watches and Macros

A one-line strip above the input line shows values you pinned and buttons for commands you use often. With nothing pinned it takes no height. `con_watchbar 0` hides it.

- **`pin <cvar|fps|ping|pos|vel|map>`** — watch a value; it refreshes about ten times a second while the console is open. `pin slowmo` works like any other cvar. A cvar away from its default is green. At most 12.
- **`unpin <name|all>`** — stop watching one, or all.
- **`macro <name> <command...>`** — add a button that runs a command line. Quote it when it has several commands: `macro restart "sv_cmd restart; echo restarted"`. Without a command it prints the macro. At most 16.
- **`unmacro <name>`** — remove it.

Click a macro to run it; right-click puts its definition in the input line to edit. Right-clicking a watch unpins it. A `$cvar` in the command is filled in when you define the macro; write `$$cvar` to have it filled in each time it runs. A command containing a password is refused, because macros are saved as plain text.

Both are saved with the settings, in `con_watches` and `con_macros`. "Reset everything" in the settings clears them too.

---

## Scrolling and the Button Row

Scroll up and the view **freezes** there: new output no longer moves it, even when old lines are dropped from the top of the buffer. A button in the bottom-right corner shows how many lines have arrived (`↓ 14 new lines`). Click it, press `Ctrl+End`, or scroll back down to follow the output again. Running a command also returns to the bottom.

The console normally keeps the last 2,048 lines. While the view is frozen it keeps more, up to 16,384, rather than remove what you are reading.

The buttons below the input line:

- **Copy Log** — the whole log to the clipboard, without colour codes.
- **Open Data Dir** — opens the user data directory (`~/XonData`, or `$VORTEX_USERDIR`) in the file browser.
- **Clear** — same as `Ctrl+L`.

Errors are red, warnings amber, chat cyan, and the commands you typed grey.

---

## Running Console Commands at Boot (`+command`)

Like DarkPlaces, any `+<command> [args]` argument on the command line runs at the end of startup—after configs, `config.cfg`, and `--cvar` pins:

```bash
./vx run +toggleconsole "+search max fps"
./vx run +exec mytest.cfg +connect 10.0.0.4
```

Arguments containing `+` or `-` (such as button commands inside `defer`) must be quoted as a single argument: `"+defer 44 +forward"`.

---

## Command Dispatch & Appearance

### `commands.cfg` alias routing

Most player commands are aliases resolving through `commands.cfg` to one of four registered prefix verbs:

| Prefix | Meaning |
|---|---|
| `cmd <verb>` | Forwarded from client to server (`printmaplist`, `records`, `rankings`, `teamstatus`, `gotomap`, etc.) |
| `sv_cmd <verb>` | Local/dedicated server admin command (never forwarded over the network from a client) |
| `cl_cmd <verb>` | Client-side command |
| `menu_cmd <verb>` | Menu front-end command |

### Console styling cvars

- `scr_conheight` — drop-down height as a fraction of the screen
- `con_textsize` — font size in virtual `vid_conheight` units (consistent across resolutions)
- `scr_conalpha`, `scr_conalpha2factor`, `scr_conalpha3factor`, `scr_conbrightness`, `scr_conscroll*_x/y` — backdrop opacity, tint, and layer scroll speed
- `con_autocomplete_drawer`, `con_timestamps`, `con_inspector`, `con_watchbar` — the suggestion list, line times, inspector and watch strip (see above)
- `scr_conlogo_alpha` — opacity of the Vortex Arena emblem behind the text (default 0.12; 0 hides it). The emblem keeps its proportions at every window shape, unlike the `gfx/conback*` layers, which are stretched to the screen as in DarkPlaces
