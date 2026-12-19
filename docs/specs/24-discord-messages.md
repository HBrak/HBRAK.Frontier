# 24 Discord messages and choices

**Purpose.** Send the user a Discord direct message for anything important, and let them answer choices with buttons. **User request, 2026-12-17.** **Project:** App, folder `Discord`, behind interfaces in Automation `Orchestration`.
**Depends on:** 11, 13, 15, 22, 23. The app works exactly the same without Discord.

## Set-up and secrets
1. Two user environment variables: `HBRAK_DISCORD_TOKEN` (bot token) and `HBRAK_DISCORD_USER` (the user's numeric id). Missing: Discord is off, with one line at the start.
2. The token is **never** in a config file, command line, log, run log, exception text or message. Remove it from every error text of the library. No option to pass it as an argument.
3. Config `discord: { enabled: true, quiet_hours: null }`. `quiet_hours: "23:00-08:00"` (local time) holds back everything except attacks, death and choices.
4. Command `discord test`: sends one test message with one button and reports whether the click came back. It needs no game.
5. Library: Discord.Net (gateway, for the button clicks). Intents: direct messages only; no message content, no privileged intents. The bot needs no server permissions; it only has to share a server with the user.

## Only this user
1. Messages go only to a DM with `HBRAK_DISCORD_USER`. Never to a channel.
2. A click counts only when the user id is the configured one **and** it comes from the DM and from a message with an open question. Anything else: ignored and logged without names.
3. Text typed by this user in the DM is read as one of the fixed commands under "Typed commands" (user, 2026-12-19). Nothing else is ever done with it.

## What is sent
| Event | Text (example) | Once per |
|---|---|---|
| Start and end of a run | "Started. Tier 5, ore and fuel." / "Run ended: you stopped it." | run |
| **Idle** | "Idle, main power off. Waiting for: Inkstone, next search at 14:20." With the reason, always | going into Rest |
| **Active again** | "Working again: searching for Inkstone." | leaving Rest |
| **Under attack** | "UNDER ATTACK by 6 Caird (NPC), hull 71 %. Leaping away." Then one follow-up: "Escaped, hull 64 %, 70 km away" or "Could not escape" | attack |
| **Milestone** | "Milestone: tier 5 done (ore and fuel). Next: more room." Also falling back a tier, with why | tier change |
| Ship lost, respawned, back at the base | what, where, what is next | event |
| A tribe member became a stranger | "<name> of your tribe attacked: no friend any more." | pilot |
| A search found something, or used all leads | "Found Inkstone, 1,200 km from home." | search |
| Base built or missing, ship section or module finished | | event |
| Something blocks the app for more than 10 minutes | the one action needed | problem, repeated after 1 h |
| The connection to the game is lost, server shutdown announced, baseline changed | | event |

**Never sent**: single jobs, beams, flights, casts, refuels, heat and shade, growing rings, routine status.
1. Attackers: NPC type and number, or the pilot name and "player". Names go into the message only, never into our logs or files. Attackers in the first 5 s are put together. An unknown source: "unknown attacker".
2. At most 1 message per 10 s, except attack, death and choices. What waits is put into one message. More than 20 in an hour: only attack, death, choices and milestones until the hour is over, and one line says so.
3. Names from the game are data: escape Markdown, no mentions (`AllowedMentions.None`), at most 100 characters, no links.

## Choices
1. `IApprovalBroker.AskAsync` and every other question of the app (15 step 6 and 7, 13, 22) also goes to Discord, with a button per answer; yes/no has "Yes" and "No". New: `IChoiceBroker.ChooseAsync(string question, IReadOnlyList<string> options, TimeSpan timeout, CancellationToken ct)` returns the index or null; 2 to 5 options.
2. Console, in-game `ask_player` and Discord are asked together. **The first answer counts**; the others are closed. The Discord message then shows the answer and where it came from, and its buttons disappear.
3. No answer in the time of the question: the same as "no" or the safe option, as before; the message says "No answer, did nothing". For Discord the time is at least 15 minutes. Work that does not depend on the answer goes on meanwhile.
4. Each question has a random id in the button; after a restart old buttons do nothing but say "This question is closed".
5. A question that gives something away for good (jettison, detach, merge, trade) shows exactly what and how much, and has a second step "Sure?" in Discord. Money and trading stay impossible.
6. Attack messages have the buttons "Take over" (as key `T`) and "Stop" (as key `S`). Start and idle messages have "Park and stop" (as key `P`). These are the only commands; `R` resume only appears after a take over.

## Robust
Discord may never slow down or stop the app: all sending runs on its own queue (100 messages, oldest routine one dropped first), and safety never waits for it. Library errors are logged once and tried again with growing pauses up to 5 minutes. At the end wait at most 5 s for the queue.
`--dry-run` sends nothing to Discord, but prints "DISCORD: ..." lines.

## Structure
`IUserEvents` (Automation): typed records for the table above; orchestrator and safety raise them, `ConsoleFeed` and Discord receive them. `IDiscordLink` (App): send, edit, click event; the only class that touches the library, so that all other rules are tested with a fake.

## Acceptance criteria (fake link, fake clock)
1. Into Rest and out again: one idle message with a reason, one message when work starts. Ten jobs in between: no message.
2. Six Caird attack within 3 s: one message naming "6 Caird (NPC)", one follow-up. The escape does not wait, even when the link hangs for ever.
3. A click of another user id, from a channel, or on an old message: nothing happens.
4. Console "no" before the click: the answer is no, the buttons disappear, a later click does nothing.
5. A jettison question needs two clicks. One click and then silence: nothing is thrown away.
6. The token appears nowhere in logs or output, also when the library throws an error that contains it.
7. Without the variables or without network the run is the same as before.
8. Flood: 50 events in a minute give at most 6 routine messages; an attack in the middle comes at once.
9. `@everyone` or Markdown in a pilot name is shown as plain text and mentions nobody.
10. Tier change: one milestone message, also after a restart only when the tier really changed.

## Typed commands (2026-12-19, `ui` only)
`help status inventory next jobs auto on|off run stop park skip dock undock go get search home rest take over resume logout`. Only `HBRAK_DISCORD_USER`, only in the DM. `dock`, `go`, `get` and `search` answer with choice buttons: one choice per message, closed after 10 minutes or a restart. A chosen job goes first in the queue and starts it. `logout` only explains: the game has no such command.
