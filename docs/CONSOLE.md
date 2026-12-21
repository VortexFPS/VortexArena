# Developer Console

Press **backtick (`` ` ``)** anywhere—main menu, loading screen, or mid-match—to toggle the drop-down console. Every line runs through the same `ConfigInterpreter` that parses `.cfg` files.

---

## Finding Cvars and Commands

- **`search <words>`** (alias `apropos`) — searches names **and** help descriptions across cvars, commands, and aliases (`search max fps`, `search crosshair color`). Wildcards work too (`search g_balance_blaster_*`). Results print worst-match first so the best matches stay directly above the prompt.
- **`help <name>`** — prints the description and usage for a single cvar, command, or alias. Bare `help` prints a quick console reference.
- **`cvar_changes`** (alias `diff`) — lists everything changed from shipped defaults in two groups: archived settings saved to `~/XonData/config.cfg`, and session-only overrides (console `set`, `--cvar`, or debug flags).
- **`lsmaps [gametype]`** (aliases `maps`, `listmaps`) — lists installed maps, even from the main menu with no server running. Pass a gametype to filter (e.g. `lsmaps ctf`).
- **`r_missingtextures [map]`** — audits the loaded map (or any installed map without loading it) for missing surface textures, shader stage images, and skybox faces. Pass `-v` to include resolved textures.

For the full cvar inventory and authority prefix conventions (`g_`, `sv_`, `cl_`, `hud_`, `r_`, etc.), see **[docs/reference/CVARS.md](reference/CVARS.md)**.

---

## Tab Completion & Keyboard Shortcuts

- **`Tab`** — completes commands, cvars, aliases, and first arguments (map names for `map`/`gotomap`, `.cfg` files for `exec`, key names for `bind`/`unbind`). Shows descriptions and current/default values when there are 12 or fewer matches.
- **`Ctrl+Tab`** — appends a cvar's current value after its name so you can edit it in place.

| Shortcut | Action |
|---|---|
| `Up` / `Down` or `Ctrl+P` / `Ctrl+N` | Walk command history (preserves half-typed line) |
| `Ctrl+R` / `Ctrl+Shift+R` | Search history backward / forward (`Up` selects match) |
| `Ctrl+F` | List all history lines matching current input |
| `Ctrl+,` / `Ctrl+.` | Jump to oldest / newest history entry |
| `PgUp` / `PgDn` (or `Ctrl+PgUp` / `PgDn`) | Scroll output half / quarter page (`Ctrl+Home` / `End` for top/bottom) |
| `Ctrl+U` / `Ctrl+Q` | Clear input line / park line in history without running |
| `Ctrl+L` | Clear console scrollback |
| `Ctrl+-` / `Ctrl+=` / `Ctrl+0` | Decrease / increase / reset `con_textsize` |
| `Ctrl+C` / `Ctrl+Insert` | Copy selected output or input text. Drag across the scrollback to select output. |
| `Ctrl+X` | Cut selected input text |
| `Ctrl+V` / `Shift+Insert` | Replace selected input or paste at the caret. Newlines fold into `; ` and the command waits for Enter. |

History persists to `~/XonData/console_history.txt` (`history [-c|<n>]` views or clears it). Run `condump [filename]` to save scrollback to `~/XonData/` (`condump_stripcolors 1` removes `^` color codes).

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
