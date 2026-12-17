# Log reports

[Documentation](README.md)

Yaparr sends its logs to the developer, so that a problem with a call or a shared screen can be looked into without asking them to copy anything. It is **on until the person turns it off**: **Settings > Diagnostics > Send logs to the developer automatically** (computer), **Settings > Diagnostics > Send logs to the developer** (phone). The setting is only there in a build that has somewhere to send them (`logServer` in `yaparr.release.json`).

## When a report is sent

| Trigger | When |
|---|---|
| `call-ended` | You leave a voice call. |
| `call-failed` | Joining voice failed (the microphone or speakers could not be opened). |
| `connection-dropped` | A connection dropped during a call. Goes with the call's report. |
| `connection-failed` | A connection to someone could not be made. At most once an hour. |
| `share-ended`, `share-failed` | Your screen share ended, or could not start, or stopped with an error. |
| `watch-ended`, `watch-failed` | You stop watching a screen, or it could not be shown. |
| `app-closed` | You close the app. On a phone, when it is swiped away with nothing keeping it connected. |
| `crash` | At the start after a crash. On a phone, a crash in native code is not noticed. |
| `user-report` | You press **Something was wrong** in the bar that appears after a call or a share, with a line about what happened. |
| `manual` | You press **Send logs now**. |

What happens within a few seconds goes in one report, with several triggers. A report that cannot be sent waits on the device and is tried again every ten minutes and at the next start, for up to 14 days (at most 30 wait). Turning the setting off throws away what is waiting.

## What is in it

The app, its version and the system; the name the person typed for their reports, if any; the triggers; a short summary (how long the call was, packets lost and how each person was reached, how the people connected then are reached (directly, through members or through the shared server) and how connections were made since the app started, what a share or a watch did, and on a computer how it shares a screen); what the person said was wrong; and the last 2000 lines of the log.

Messages, pictures, voice and shared screens are never in it. Before it is written, keys and passwords are removed, ids and IP addresses are shortened (`LogScrubber`), the user's folder name is hidden, and the names of the people and rooms the app knows are replaced by `<name>`. Names shorter than three letters, and names the app does not know, can be left in.

A report is **not anonymous** when the person typed their name, and the server sees the address it came from.

## What the server has to do

The app posts to `<logServer>/v1/logs`, with no account and no token:

```
POST /v1/logs
Content-Type: application/json
Content-Encoding: gzip
```

```json
{
  "format": 1,
  "id": "9f0c…32 hex digits",
  "created": "2026-12-09T20:15:00+00:00",
  "app": "desktop",
  "version": "1.80.0",
  "system": "Microsoft Windows 10.0.26100 (X64)",
  "name": "Sam",
  "triggers": ["call-ended", "app-closed"],
  "comment": null,
  "summary": ["call: 12.5 minutes, heard 2 others"],
  "log": "2026-12-09 20:02:11.031 …"
}
```

| Answer | What the app does |
|---|---|
| 2xx | Deletes its copy. |
| 400, 413 | Deletes its copy: it would never be taken. |
| Anything else, or no answer | Keeps it and tries later. |

Since anyone can post to it, the server should limit the size of a body (1 MB compressed is plenty) and of what it unpacks to (5 MB), limit how often one address may post (429 is fine), treat every field as untrusted text when showing it, let only the developer read the reports, and delete them after 14 days. The same `id` twice is the same report.
