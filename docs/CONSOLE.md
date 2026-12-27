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

- **`Tab`** — completes commands, cvars, aliases, and arguments: map names for `map`/`gotomap`/`vcall gotomap`, gametypes for `gametype`/`lsmaps`, `.cfg` files for `exec`, key names for `bind`/`unbind`, cvar names for `set`/`toggle`/`inc`, alias names for `unalias`. Shows descriptions and current/default values when there are 12 or fewer matches. The command after a `;` completes too.
- **`Tab` again / `Shift+Tab`** — steps forward / backward through the listed matches.
- **`<cvar> Tab`** — lists the values the cvar takes. They are read from its help string (`0 = off, 1 = on`); without such a list you get 0/1 for a switch, or the current and default value.
- **Ghost text** — the faint text after the caret is the newest history line, or the shortest name, that starts with what you typed. **`Right`**, **`End`** or **`Ctrl+E`** takes it.
- **`Ctrl+Tab`** — appends a cvar's current value after its name so you can edit it in place.

| Shortcut | Action |
|---|---|
| `Up` / `Down` or `Ctrl+P` / `Ctrl+N` | Walk command history (preserves half-typed line) |
| `Ctrl+R` / `Ctrl+Shift+R` | Search history backward / forward (`Up` selects match) |
| `Ctrl+F` | List all history lines matching current input |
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
- `scr_conlogo_alpha` — opacity of the Vortex Arena emblem behind the text (default 0.12; 0 hides it). The emblem keeps its proportions at every window shape, unlike the `gfx/conback*` layers, which are stretched to the screen as in DarkPlaces
