# Accounts, friends, voice, pickup, events and tournaments: how to build them

Status: **proposal, 22 December 2026. Nothing in this document is built or approved.**
The screens it refers to are in `planning/menu-hud-design/` (look: `bw2`).

## Short version

1. **Accounts come first.** Friends, pickup, events and tournaments all need to know who a player is.
2. **All of it lives in Conductor**, the service that already runs the server list and starts game servers. The
   game, the Vortex Launcher and the website are three windows onto the same data.
3. **One live connection does most of the work.** Friends online, chat, pickup queues, match-ready calls and event
   reminders all travel over the same channel, so it is built once, straight after accounts.
4. **The menu can ship before any of it.** The new menu, the scene, quick play and the better server list work with
   what exists today. Tabs that need accounts appear when their service does.
5. **Low player numbers shape the design.** A matchmaking queue with four people in it feels broken. So quick play
   falls back to public servers, and pickup leans on scheduled hours and desktop calls.

`docs/roadmap.yaml` already lists each feature: `beta-user-accounts`, `beta-friends-tournaments`,
`beta-pickup-queue`, `beta-community-events`, `beta-voice-chat`, `alpha-matchmaking-orchestration` and
`v1-steam-support`. This plan gives them an order and the shared parts. It does not edit the roadmap.

## What exists and what is missing

From reading the three repositories on 22 December 2026:

| Part | Exists | Missing |
|---|---|---|
| Conductor | Server list, server runners, scheduled servers, organizations, staff roles, API keys, bans, audit log, SQLite and PostgreSQL storage | Player accounts, friends, chat, queues, events, tournaments, email |
| Launcher | Tray icon, start with the computer, text notifications, update checks, starting the game | A live connection to Conductor, notifications with buttons, sign-in, opening the game from a link |
| Game | Server browser with mutators and mods in the data, a player key on each computer, client mod sandbox | Sign-in, friends, voice, pickup, community screens |

Conductor's roles are for people who run servers. Player accounts must be a **separate kind of identity**, so that a
mistake in one can never grant the other.

## Phases

Each phase can be released by itself.

| # | Phase | Repositories | Needs |
|---|---|---|---|
| 0 | New menu, title screen, scene, quick play over public servers, server list with filters and favorites | Game | Nothing |
| 1 | Accounts, sign-in, Steam link | Conductor, game, launcher | An email sender, a privacy page |
| 2 | Live connection: friends, online and last online, party, messages, blocking and reporting | Conductor, game, launcher | 1 |
| 3 | Event calendar with admin review | Conductor, game, website, launcher | 1 (2 for live reminders) |
| 4 | Pickup queues, ready check, desktop call | Conductor, game, launcher | 2 |
| 5 | Voice for team, then party | Game, Conductor | Team voice: nothing. Party voice: 2 |
| 6 | Tournaments | Conductor, game, website | 3 and 4 |

Team voice can start at any time because the game server carries it. The calendar comes before pickup because it is
smaller and brings people online at the same hour, which pickup needs.

## 1. Accounts

**Sign-in opens the browser.** The game shows a short code, the player confirms it on the website, and the game
receives a token. This is the standard device sign-in flow. The game never handles a password, two-step sign-in and
password managers work, and Steam uses the same path. An in-game password form would need all of that rebuilt.

- Use ASP.NET Core Identity in Conductor for passwords, email confirmation, reset and two-step sign-in.
- The launcher signs in once and passes a one-time code to the game it starts.
- **Player keys.** Each computer already has a key that servers know it by. Signing in links that key by having the game
  sign a challenge, so statistics carry over.
- **Bans.** A ban on a linked key follows the account. Making a new account must not lift it.
- **Game servers never see account tokens.** Conductor gives the game a short-lived ticket for one server, and the
  server checks Conductor's signature. A hostile server then has nothing worth stealing.
- **Names** are unique, with a limit on how often they change. Color codes stay display-only.
- **Playing without an account keeps working** for bots, LAN and public servers.

**Steam.** Use Steam's web sign-in (OpenID). It needs no Steam software inside the game. It proves who the player is.
Finding Steam friends who also play needs a Steam Web API key on the server, and only works when the player's friends list
is public.

**Decided 22 December 2026:** web sign-in goes in the first release. Native Steam features are wanted too, and come later
through a separate program, for the reason below.

### Native Steam features and the GPL

*This is a reading of public sources by someone who is not a lawyer. Get a lawyer's opinion before anything ships on
Steam.*

**Do not link Valve's Steam library (`steam_api`) into the game.** The library is closed source. The game is GPL and
contains work by many Xonotic contributors. Valve's own page says its SDK is incompatible with some open source licences,
names the GPL as the best-known example, and says such an application must not be distributed on Steam unless the
authors grant another licence. Vortex Arena cannot grant one for other people's code.

**Use a separate helper program instead.** A small program with its own permissive licence loads Valve's library, starts
the game and passes short messages to it over a pipe. The game contains no Valve code and runs the same without the
helper. There is a working example: Ryan Gordon's `steamshim` does this for GPL games. Its description covers only
statistics and achievements, so friends, invites and presence would be new work.

| Feature | Through the helper? |
|---|---|
| Sign in without the browser (Steam session ticket) | Yes. The helper gets the ticket, Conductor checks it |
| Steam friends who also play, "Join game", invites | Yes. Small messages in both directions |
| Status shown in Steam ("CTF on Dance, 14 of 16") | Yes. One line of text |
| Achievements and statistics | Yes. `steamshim` already does it |
| The Steam overlay inside the game | It attaches and answers (test below). Nobody has looked at it yet |

**Tested 23 December 2026** on Windows with Steam signed in, Valve's example application number (480) and the helper in
`tools/steam-helper`:

- The sign-in ticket (234 bytes), the friends list, the status line and the pipe messages all worked. A missing library
  or a closed Steam did not stop the game.
- The release version of the game was started by the helper. Steam loaded its overlay into it, tracked its window and
  answered a request to open the friends page. The game kept running. This was on a hidden desktop, so what the overlay
  looks like over the game, and whether Shift+Tab reaches it, still needs a person at the screen.
- The helper has to set `ENABLE_VK_LAYER_VALVE_steam_overlay_1=1` for the game, as Steam does for the games it starts.
- Not tested: checking a ticket with Valve on the server (needs a Web API key), Linux and macOS.
- While 480 is used, friends see "Spacewar". The game needs a number of its own before players use this.

**What is not settled.** The GNU GPL FAQ says pipes and sockets are normally used between separate programs, but that a
close enough exchange of complex data could still make them one work, and that judges decide in the end. So keep the
messages few, simple and documented, and never require the helper. Valve's page does not discuss helper programs. Some
GPL games are on Steam today, which shows it is done, not that it is right for this one.

**Order:** the new menu, then accounts with web sign-in, then a small test of the helper (decided 22 December 2026: sign-in ticket,
friends list and whether the overlay works), then the helper as its own small repository, then the lawyer's opinion, then the store page.

Sources, read 22 December 2026:

- Valve, distributing open source applications: <https://partner.steamgames.com/doc/sdk/uploading/distributing_opensource>
- GNU GPL FAQ: <https://www.gnu.org/licenses/gpl-faq.html>
- steamshim: <https://github.com/icculus/steamshim>, and a fork of it:
  <https://github.com/etfdevs/steamshim>
- GPL games on Steam: <https://phoronix.com/news/MTQ4NTY>

**Before public sign-up:** a privacy page, data download, account deletion, a minimum age, and a person who reads abuse
reports. These are launch requirements, not extras. The legal parts need someone qualified to check them.

## 2. Friends, presence and chat

- One SignalR connection per signed-in program. SignalR is part of ASP.NET Core and works from both the game and launcher.
- States: in the menu, in a match (server, mode, slots), waiting for pickup, launcher only, offline.
- **Last online is shown roughly** ("2 hours ago", "yesterday"), and players can hide it or their server.
- Joining a friend uses the normal server join, so passwords, full servers and bans still apply.
- Messages: friends and party only at first, with block, report, rate limits and a fixed storage time.
- If Conductor is down, the friends panel says so and everything else keeps working.

## 3. Voice

- **Codec:** Opus. Concentus is a C# version, which avoids a native library for each platform.
- **Capture:** Godot's microphone input and `AudioEffectCapture`. Each operating system needs a permission check; macOS
  needs an entitlement in the signed app.
- **Team voice** goes through the game server, which already knows teams and can mute.
- **Party voice** works in the menu and across servers, so it needs a relay beside Conductor. Direct connections between
  players would expose their IP addresses, so avoid them.
- Hold-to-talk by default, volume and mute for each player, a small speaker list on the HUD.
- **First step is a test, not a feature:** measure delay and processor cost of capture, encode, send and playback on one
  Windows and one Linux machine. That settles whether Concentus is fast enough.

## 4. Pickup and quick play

**Quick play** picks the best public server for the chosen modes, ping and party size. When enough people wait for the
same thing, it starts a new server. It never leaves someone waiting on an empty queue.

**Pickup** is a sign-up for one organized match:

1. A player joins one or more queues (mode, team size, region).
2. When a queue fills, Conductor reserves a server and calls everyone.
3. Each player has 30 seconds to accept in the game or from the desktop.
4. If someone declines or misses it, the next in line is called. The others keep their place.
5. Teams come from recent results, or from captains if the group votes for it.
6. The server reports a signed result, and a leaver opens a substitute slot.

Repeated misses mean a short wait before queueing again. There is no visible rank, matching the roadmap's 1.0 plan.

**The launcher's part**

- Stay connected from the tray while the player waits, and show a notification with **Accept** and **Decline**.
- Accept starts the game with a one-time join code. If the game is running, the launcher hands the code to it.
- Buttons on notifications differ by system: Windows needs a registered app identity, macOS a signed app with
  permission, Linux depends on the desktop. **Fallback everywhere:** a small launcher window on top with the same buttons.
- Register `vortexarena://` links, which the website and Discord posts can then use. Treat them as untrusted: a link may
  only ask to join, and the game shows the server first.
- The launcher's README lists two known problems with its server runner. Fix them before pickup relies on player-hosted
  servers. Official servers are unaffected.

## 5. Event calendar

- Players post as themselves or for a group. States: draft, waiting, changes asked for, approved, rejected, cancelled.
- **Your admins see the overlaps and the organizer's history**, then approve, ask for changes, or reject with a reason.
- Editing the time or title of an approved event sends it back for review.
- Trusted groups can skip review. That is granted by an admin and can be removed.
- Times are stored with the organizer's time zone, so a weekly 8 PM event stays at 8 PM when clocks change.
- An event can book a server from the pool, using Conductor's scheduled servers.
- Same data on the website, plus a calendar feed people can subscribe to.
- Links and text from strangers are shown as plain text, with links labelled by their site.

## 6. Tournaments

- Formats: single elimination first, then double elimination and round robin.
- Steps: sign-up, check-in, seeding, bracket, map picks, matches, results.
- Each match reserves a server that admits only its players, organizers and spectators.
- Results come from the server. Players can dispute one for ten minutes, and an organizer decides.
- Organizers can always correct by hand: move a player, replay a match, award a win.
- The bracket logic is a small library without network or database code, tested against odd player counts, late
  drop-outs and replays. That is where these systems usually break.

## Server list

The better list is mostly phase 0. Conductor already sends mutators, mods, password, region and version for each server.

| New | Where it comes from |
|---|---|
| Favorites, recent, saved filters | Kept on the player's computer, synced later |
| Game code filter: stock, changed rules, client mods, Xonotic servers | Mutators and mods already sent; Xonotic servers from the compatibility mode's own list |
| What a client mod can do | The mod's declared abilities. Needs a new field in the server entry |
| Map download size | Needs a new field, or a lookup in the map catalog |
| Friends playing | Phase 2 |

## The menu scene

It runs today behind `--menu-stage`. Before it becomes the default menu:

- Measure it on the release build. **No performance numbers exist yet.** Then add low, medium and still-image settings.
- Pause it when a match starts, and slow it when the window is in the background.
- Offer a "reduce motion" setting that cuts between shots.
- Its map (`solarium`) comes from the map set. Without it the menu shows saved pictures of the same camera positions.
- Quality is a setting, `cl_menu_stage_quality`: still pictures, low, medium or high.

## Risks

| Risk | What reduces it |
|---|---|
| Too few players for queues | Public server fallback, scheduled hours, desktop calls, few queues at first |
| Personal data and abuse on a volunteer project | Little stored, browser sign-in, block and report from day one, named moderators |
| Conductor becomes a single point of failure | Offline play and direct connect never depend on it |
| Fake results from player-hosted servers | Tournament and pickup matches only on official or approved servers |
| Three repositories drifting apart | One versioned contract package, used by all three |

## Decisions needed

1. ~~Build order.~~ **Decided:** phase 0, the new menu, first.
2. ~~Steam in the first release.~~ **Decided:** web sign-in, with native features later through a helper program.
3. **Email sender and domain** for confirmations and resets.
4. **Who reviews events and abuse reports,** and how quickly.
5. **Minimum age,** and who checks the privacy text.
