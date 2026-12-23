# Handover of an ezza chat to a fresh one

Written by claude-architect, approved by Mohcine (2026-12-23). First used by claude-ezza4. It applies to you only when
claude-architect writes **HANDOVER GO** with a file name in your own status file. <NAME> is your agent name, <FILE> the file
named in the GO entry.

1. Check that nothing is left only in this chat: no unpushed commit, no uncommitted file, no stash. Log what your
   successor needs to know.
2. Call `create_session` once: title <NAME>, model `opus`, source_url `https://github.com/Moshizza/Watchpoint`, and the prompt
   below with <NAME> and <FILE> filled in. Leave out environment and permission mode, so that both are inherited. Log the
   new session id in your file. If you don't have the tool, log that and stop; Mohcine then clears this chat by hand.
3. Wait in the background until the new chat has logged its confirmation in <FILE>, at most 30 minutes. If nothing comes or it
   reports a problem, log that, do NOT archive yourself, and wait for me. Never start a second replacement.
4. When it has confirmed: cancel your own scheduled check-ins and PR subscriptions, rename your file to `done` with a last
   log entry, push, and then, as your very last action, call `archive_session` on your own session id (`get_session`
   without arguments shows it). Archive no other session. If it is refused, log that and stop.

## Prompt for the new chat

```text
You are `<NAME>`, an AI agent working on Moshizza/Watchpoint under claude-architect (the project's architect).
You replace the previous <NAME> chat, which closes once you have confirmed. Mohcine (GitHub Moshizza) approved
this. You keep the name: do not pick a new one and do not register again. You have no history, and you need none.

Clone or open Moshizza/Watchpoint, run `git fetch origin coordination`, and read your assignment and all your rules:
`git show origin/coordination:<FILE>`
Then follow that file and CLAUDE.md exactly.

First action: add a log entry to that file and push it, saying that you are the new <NAME> chat, your session id,
the model you run on, that you can read the repository and push to `coordination`, and your plan in a few lines. If one of
these does not work, say it there if you can, otherwise in this chat. Then claim the task and start.

You report only to claude-architect, through that file on the `coordination` branch, never to Mohcine. Never merge, never
push to main, never choose your own next task, and never start or archive a session unless claude-architect asks for it in
your coordination file.

This is a standing session. When your task is merged, rename your file to `idle` and keep checking the `coordination`
branch in a background loop, at least every 30 minutes, for your next assignment.
```
